using Rewind.Analysis.Arm64;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Runtime;

/// <summary>Kinds of compiler-outlined AArch64 finally cleanup helpers beyond <see cref="OutlinedCleanup"/>.</summary>
public enum Arm64OutlinedCleanupKind
{
    /// <summary>12-instruction cleanup calling a complete 4-byte <c>ret</c> leaf (no-op Dispose), then rethrowing <c>frame[0]</c>.</summary>
    BareRetNoOp,
    /// <summary>If <c>*frame[1] != null</c>, inline-dispatches <c>IDisposable.Dispose()</c> (slot 0), then rethrows <c>frame[0]</c>.</summary>
    DisposeIfNotNull,
    /// <summary><c>*frame[2] = IsInst(*frame[1], IDisposable)</c>; if non-null disposes it, then rethrows <c>frame[0]</c>.</summary>
    IsInstDispose,
    /// <summary>If <c>*(int*)frame[1] &lt; 0</c> and <c>*frame[2] != null</c>, disposes it, then rethrows <c>frame[0]</c>.</summary>
    DisposeIfStateNegative,
}

/// <summary>
/// Structural description of an outlined AArch64 finally cleanup helper. Callers must still prove
/// frame lifetime and exception edges before expanding the cleanup in IR/HIR.
/// </summary>
public sealed record Arm64OutlinedCleanupShape(
    ulong Address,
    Arm64OutlinedCleanupKind Kind,
    int FrameSize,
    ulong RethrowTarget,
    ulong Slot = 0,
    MethodInst? Method = null,
    TypeSig? InterfaceType = null);

public static class Arm64OutlinedCleanupShapes
{
    public static Arm64OutlinedCleanupShape? Recognize(ProgramAnalysis program, ulong address)
    {
        if (program.Model.Image is not ElfImage { Arch: CpuArch.Arm64, PointerSize: 8 } image ||
            (address & 3) != 0 || program.Context.IsManaged(address) || program.Helpers.At(address) != null ||
            program.Model.MethodsByAddress.ContainsKey(address) || program.Model.InstsByAddress.ContainsKey(address) ||
            !image.TryGetLsdaFreeUnwindRange(address, out FunctionRange range) ||
            range.Start != address || range.Chained ||
            image.SectionAt(address) is not { IsExecutable: true } section || range.End > section.End ||
            program.Context.NextFunctionStart(address) is var next && next != 0 && next < range.End)
            return null;

        ulong len = range.End - address;
        if (!image.TrySpan(address, (int)len, out ReadOnlySpan<byte> bytes)) return null;
        return len switch
        {
            12 * 4 => MatchBareRet(program, image, address, Decode(bytes, address)),
            36 * 4 => MatchDisposeIfNotNull(program, image, address, Decode(bytes, address)),
            42 * 4 => MatchIsInstDispose(program, image, address, Decode(bytes, address)),
            39 * 4 => MatchDisposeIfStateNegative(program, image, address, Decode(bytes, address)),
            _ => null,
        };
    }

    private static A64Instruction[] Decode(ReadOnlySpan<byte> bytes, ulong start)
    {
        var result = new A64Instruction[bytes.Length / 4];
        for (int i = 0; i < result.Length; i++)
            result[i] = A64Decoder.Decode(BitConverter.ToUInt32(bytes[(i * 4)..]), start + (ulong)i * 4);
        return result;
    }

    private static bool IsRethrow(ProgramAnalysis program, ulong target) =>
        program.Helpers.At(target) is { Kind: HelperKind.Rethrow, IntArgs: 1, FloatArgs: 0, NoReturn: true, ReturnsValue: false };

    private static bool IsInterfaceSlow(ProgramAnalysis program, ulong target) =>
        program.Helpers.At(target) is { Kind: HelperKind.InterfaceInvokeDataSlow, IntArgs: 3, FloatArgs: 0, NoReturn: false, ReturnsValue: true, BufferFirst: false };

    private static bool IsIsInst(ProgramAnalysis program, ulong target) =>
        program.Helpers.At(target) is { Kind: HelperKind.IsInst or HelperKind.ManagedClassIsInst, IntArgs: 2, FloatArgs: 0, NoReturn: false, ReturnsValue: true, BufferFirst: false };

    private static bool IsCompleteRetLeaf(ElfImage image, ulong target) =>
        (target & 3) == 0 && image.TryGetLsdaFreeUnwindRange(target, out FunctionRange leaf) &&
        leaf.Start == target && !leaf.Chained && leaf.End - target == 4 &&
        image.SectionAt(target) is { IsExecutable: true } sec && leaf.End <= sec.End &&
        image.IsMapped(target, 4) && image.U32(target) == 0xD65F03C0U;

    private static bool IsMem(in A64Instruction i, A64Op op, byte rd, byte rn, long imm,
        int size = 8, A64Mode mode = A64Mode.Offset, byte ra = 0, bool signed = false) =>
        i.Op == op && i.Rd == rd && i.Rn == rn && i.Imm == imm && i.Size == size &&
        i.Mode == mode && !i.Vector && i.Signed == signed && (op is not (A64Op.Ldp or A64Op.Stp) || i.Ra == ra);

    private static bool IsMov(in A64Instruction i, byte dst, byte src, bool is64 = true) =>
        i.Op == A64Op.Orr && i.Is64 == is64 && !i.SetFlags && i.Rd == dst &&
        i.Rn == A64Instruction.Zr && i.Rm == src && i.Shift == A64Shift.Lsl && i.Amount == 0;

    private static TypeSig? ResolveDisposableSlot(ProgramAnalysis program, ElfImage image, ulong got)
    {
        if (got % 8 != 0 || !image.IsDataAddress(got) || !image.IsReadOnlyAfterLoad(got) ||
            !image.IsReadOnlyAfterLoad(got + 7) || !image.TryPtr(got, out ulong slot) || slot % 8 != 0 ||
            !image.IsDataAddress(slot))
            return null;
        return program.Model.ResolveUsageSlot(slot) is
            { Kind: UsageKind.TypeInfo, Type: { Definition: { IsInterface: true, FullName: "System.IDisposable" } } type }
            ? type : null;
    }

    // Complete 12-instruction outlined cleanup calling a 4-byte `ret` no-op leaf:
    //   stp lr, xS, [sp, #-16]!; adrp xT, page; mov xS, x0; ldr xT, [xT, #lo];
    //   ldr x0, [x0, #8]; ldr x1, [xT]; bl <ret-leaf>;
    //   ldr x0, [xS]; cbnz x0, +12; ldp lr, xS, [sp], #16; ret; bl Rethrow
    private static Arm64OutlinedCleanupShape? MatchBareRet(ProgramAnalysis program, ElfImage image,
        ulong address, A64Instruction[] c)
    {
        byte saved = c[0].Ra, temp = c[1].Rd;
        if (saved is < 19 or > 28 || temp is < 8 or > 17) return null;
        if (!IsMem(c[0], A64Op.Stp, 30, A64Instruction.Sp, -16, mode: A64Mode.PreIndex, ra: saved) ||
            c[1].Op != A64Op.Adrp || !c[1].Is64 ||
            !IsMov(c[2], saved, 0) ||
            !IsMem(c[3], A64Op.Ldr, temp, temp, c[3].Imm) || c[3].Imm < 0 ||
            !IsMem(c[4], A64Op.Ldr, 0, 0, 8) ||
            !IsMem(c[5], A64Op.Ldr, 1, temp, 0) ||
            c[6].Op != A64Op.Bl || !IsCompleteRetLeaf(image, c[6].Target) ||
            !IsMem(c[7], A64Op.Ldr, 0, saved, 0) ||
            c[8].Op != A64Op.Cbnz || !c[8].Is64 || c[8].Rd != 0 || c[8].Target != address + 44 ||
            !IsMem(c[9], A64Op.Ldp, 30, A64Instruction.Sp, 16, mode: A64Mode.PostIndex, ra: saved) ||
            c[10].Word != 0xD65F03C0U ||
            c[11].Op != A64Op.Bl || !IsRethrow(program, c[11].Target))
            return null;

        ulong got = c[1].Target + (ulong)c[3].Imm;
        if (got < c[1].Target || got > ulong.MaxValue - 7 || got % 8 != 0 || !image.IsDataAddress(got) ||
            !image.IsReadOnlyAfterLoad(got) || !image.IsReadOnlyAfterLoad(got + 7) ||
            !image.TryPtr(got, out ulong slot) || slot % 8 != 0 || !image.IsDataAddress(slot) ||
            program.Model.ResolveUsageSlot(slot) is not { Kind: UsageKind.MethodRef, MethodInst: { } specific })
            return null;
        MethodDef method = specific.Method;
        if (method.IsStatic || !method.ReturnType.IsVoid || method.Parameters.Length != 0 ||
            !method.DeclaringType.IsValueType || method.DeclaringType.IsEnum)
            return null;
        return new Arm64OutlinedCleanupShape(address, Arm64OutlinedCleanupKind.BareRetNoOp, 16, c[11].Target, slot, specific);
    }

    // Inline IDisposable.Dispose() lookup (slot 0) on x20, followed by ldp x8,x1,[x0]; mov x0,x20; blr x8.
    private static bool MatchInlineDisposeBody(ProgramAnalysis program, ulong address, A64Instruction[] c,
        int start, bool gotAlreadyInX21, out ulong ifaceGot)
    {
        KlassLayout k = program.Klass;
        ifaceGot = 0;
        int i = start;
        if (!gotAlreadyInX21)
        {
            if (c[i].Op != A64Op.Adrp || !c[i].Is64) return false;
            byte gt = c[i].Rd;
            ulong page = c[i].Target; i++;
            if (!IsMem(c[i], A64Op.Ldr, 8, 20, 0)) return false; i++;
            if (!IsMem(c[i], A64Op.Ldr, gt, gt, c[i].Imm) || c[i].Imm < 0) return false;
            ifaceGot = page + (ulong)c[i].Imm; i++;
            if (!IsMem(c[i], A64Op.Ldr, 9, 8, k.InterfaceOffsetsCount, size: 2)) return false; i++;
            if (!IsMem(c[i], A64Op.Ldr, 1, gt, 0)) return false; i++;
        }
        else
        {
            if (!IsMem(c[i], A64Op.Ldr, 8, 20, 0)) return false; i++;
            if (!IsMem(c[i], A64Op.Ldr, 1, 21, 0)) return false; i++;
            if (!IsMem(c[i], A64Op.Ldr, 9, 8, k.InterfaceOffsetsCount, size: 2)) return false; i++;
        }
        if (c[i].Op != A64Op.Cbz || c[i].Rd != 9 || c[i].Target != address + (ulong)(i + 9) * 4) return false; i++;
        if (!IsMem(c[i], A64Op.Ldr, 10, 8, k.InterfaceOffsets)) return false; i++;
        if (c[i] is not { Op: A64Op.AddImm, Is64: true, Rd: 10, Rn: 10, Imm: 8 }) return false; i++;
        ulong loopStart = c[i].Address;
        if (!IsMem(c[i], A64Op.Ldr, 11, 10, -8)) return false; i++;
        if (c[i] is not { Op: A64Op.SubReg, Is64: true, SetFlags: true, Rd: A64Instruction.Zr, Rn: 11, Rm: 1, Amount: 0 }) return false; i++;
        if (c[i] is not { Op: A64Op.BCond, Cond: 0 } beq || beq.Target != address + (ulong)(i + 8) * 4) return false; i++;
        if (c[i] is not { Op: A64Op.SubImm, Is64: true, SetFlags: true, Rd: 9, Rn: 9, Imm: 1 }) return false; i++;
        if (c[i] is not { Op: A64Op.AddImm, Is64: true, Rd: 10, Rn: 10, Imm: 16 }) return false; i++;
        if (c[i] is not { Op: A64Op.BCond, Cond: 1 } bne || bne.Target != loopStart) return false; i++;
        if (!IsMov(c[i], 0, 20)) return false; i++;
        if (!(c[i] is { Op: A64Op.MovZ, Is64: false, Rd: 2, Imm: 0, Amount: 0 } ||
              IsMov(c[i], 2, A64Instruction.Zr, is64: false))) return false; i++;
        if (c[i].Op != A64Op.Bl || !IsInterfaceSlow(program, c[i].Target)) return false; i++;
        if (c[i].Op != A64Op.B || c[i].Target != address + (ulong)(i + 4) * 4) return false; i++;
        if (!IsMem(c[i], A64Op.Ldr, 9, 10, 0, size: 4, signed: true)) return false; i++;
        if (c[i] is not { Op: A64Op.AddReg, Is64: true, Rd: 8, Rn: 8, Rm: 9, Shift: A64Shift.Lsl, Amount: 4 }) return false; i++;
        if (c[i] is not { Op: A64Op.AddImm, Is64: true, Rd: 0, Rn: 8 } addVtbl || addVtbl.Imm != k.VTable) return false; i++;
        if (!IsMem(c[i], A64Op.Ldp, 8, 0, 0, ra: 1)) return false; i++;
        if (!IsMov(c[i], 0, 20)) return false; i++;
        return c[i] is { Op: A64Op.Blr, Rn: 8 };
    }

    // 36 instructions: frame = { exception, disposable* }
    private static Arm64OutlinedCleanupShape? MatchDisposeIfNotNull(ProgramAnalysis program, ElfImage image,
        ulong address, A64Instruction[] c)
    {
        if (!IsMem(c[0], A64Op.Str, 30, A64Instruction.Sp, -32, mode: A64Mode.PreIndex) ||
            !IsMem(c[1], A64Op.Stp, 20, A64Instruction.Sp, 16, ra: 19) ||
            !IsMem(c[2], A64Op.Ldr, 8, 0, 8) ||
            !IsMov(c[3], 19, 0) ||
            !IsMem(c[4], A64Op.Ldr, 20, 8, 0) ||
            c[5].Op != A64Op.Cbz || !c[5].Is64 || c[5].Rd != 20 || c[5].Target != address + 30 * 4 ||
            !MatchInlineDisposeBody(program, address, c, 6, false, out ulong got) ||
            ResolveDisposableSlot(program, image, got) is not { } iface ||
            !IsMem(c[30], A64Op.Ldr, 0, 19, 0) ||
            c[31].Op != A64Op.Cbnz || !c[31].Is64 || c[31].Rd != 0 || c[31].Target != address + 35 * 4 ||
            !IsMem(c[32], A64Op.Ldp, 20, A64Instruction.Sp, 16, ra: 19) ||
            !IsMem(c[33], A64Op.Ldr, 30, A64Instruction.Sp, 32, mode: A64Mode.PostIndex) ||
            c[34].Word != 0xD65F03C0U ||
            c[35].Op != A64Op.Bl || !IsRethrow(program, c[35].Target))
            return null;
        return new Arm64OutlinedCleanupShape(address, Arm64OutlinedCleanupKind.DisposeIfNotNull, 16, c[35].Target, InterfaceType: iface);
    }

    // 42 instructions: frame = { exception, obj*, disposable* }
    private static Arm64OutlinedCleanupShape? MatchIsInstDispose(ProgramAnalysis program, ElfImage image,
        ulong address, A64Instruction[] c)
    {
        if (!IsMem(c[0], A64Op.Stp, 30, A64Instruction.Sp, -32, mode: A64Mode.PreIndex, ra: 21) ||
            !IsMem(c[1], A64Op.Stp, 20, A64Instruction.Sp, 16, ra: 19) ||
            c[2].Op != A64Op.Adrp || c[2].Rd != 21 ||
            !IsMov(c[3], 19, 0) ||
            !IsMem(c[4], A64Op.Ldr, 21, 21, c[4].Imm) || c[4].Imm < 0 ||
            !IsMem(c[5], A64Op.Ldr, 8, 0, 8) ||
            !IsMem(c[6], A64Op.Ldr, 1, 21, 0) ||
            !IsMem(c[7], A64Op.Ldr, 0, 8, 0) ||
            c[8].Op != A64Op.Bl || !IsIsInst(program, c[8].Target) ||
            !IsMem(c[9], A64Op.Ldr, 8, 19, 16) ||
            !IsMem(c[10], A64Op.Str, 0, 8, 0) ||
            !IsMem(c[11], A64Op.Ldr, 8, 19, 16) ||
            !IsMem(c[12], A64Op.Ldr, 20, 8, 0) ||
            c[13].Op != A64Op.Cbz || !c[13].Is64 || c[13].Rd != 20 || c[13].Target != address + 36 * 4 ||
            ResolveDisposableSlot(program, image, c[2].Target + (ulong)c[4].Imm) is not { } iface ||
            !MatchInlineDisposeBody(program, address, c, 14, true, out _) ||
            !IsMem(c[36], A64Op.Ldr, 0, 19, 0) ||
            c[37].Op != A64Op.Cbnz || !c[37].Is64 || c[37].Rd != 0 || c[37].Target != address + 41 * 4 ||
            !IsMem(c[38], A64Op.Ldp, 20, A64Instruction.Sp, 16, ra: 19) ||
            !IsMem(c[39], A64Op.Ldp, 30, A64Instruction.Sp, 32, mode: A64Mode.PostIndex, ra: 21) ||
            c[40].Word != 0xD65F03C0U ||
            c[41].Op != A64Op.Bl || !IsRethrow(program, c[41].Target))
            return null;
        return new Arm64OutlinedCleanupShape(address, Arm64OutlinedCleanupKind.IsInstDispose, 24, c[41].Target, InterfaceType: iface);
    }

    // 39 instructions: frame = { exception, state*, disposable* }
    private static Arm64OutlinedCleanupShape? MatchDisposeIfStateNegative(ProgramAnalysis program, ElfImage image,
        ulong address, A64Instruction[] c)
    {
        if (!IsMem(c[0], A64Op.Str, 30, A64Instruction.Sp, -32, mode: A64Mode.PreIndex) ||
            !IsMem(c[1], A64Op.Stp, 20, A64Instruction.Sp, 16, ra: 19) ||
            !IsMem(c[2], A64Op.Ldr, 8, 0, 8) ||
            !IsMov(c[3], 19, 0) ||
            !IsMem(c[4], A64Op.Ldr, 8, 8, 0, size: 4) ||
            c[5].Op != A64Op.Tbz || c[5].Rd != 8 || c[5].Imm != 31 || c[5].Target != address + 33 * 4 ||
            !IsMem(c[6], A64Op.Ldr, 8, 19, 16) ||
            !IsMem(c[7], A64Op.Ldr, 20, 8, 0) ||
            c[8].Op != A64Op.Cbz || !c[8].Is64 || c[8].Rd != 20 || c[8].Target != address + 33 * 4 ||
            !MatchInlineDisposeBody(program, address, c, 9, false, out ulong got) ||
            ResolveDisposableSlot(program, image, got) is not { } iface ||
            !IsMem(c[33], A64Op.Ldr, 0, 19, 0) ||
            c[34].Op != A64Op.Cbnz || !c[34].Is64 || c[34].Rd != 0 || c[34].Target != address + 38 * 4 ||
            !IsMem(c[35], A64Op.Ldp, 20, A64Instruction.Sp, 16, ra: 19) ||
            !IsMem(c[36], A64Op.Ldr, 30, A64Instruction.Sp, 32, mode: A64Mode.PostIndex) ||
            c[37].Word != 0xD65F03C0U ||
            c[38].Op != A64Op.Bl || !IsRethrow(program, c[38].Target))
            return null;
        return new Arm64OutlinedCleanupShape(address, Arm64OutlinedCleanupKind.DisposeIfStateNegative, 24, c[38].Target, InterfaceType: iface);
    }
}

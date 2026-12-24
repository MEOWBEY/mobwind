using Rewind.Analysis.Arm64;
using Rewind.Binary;

namespace Rewind.Analysis.Runtime;

/// <summary>Return convention of a shared-generic field-value getter.</summary>
public enum Arm64GenericFieldReturn
{
    Byte,
    UInt16,
    Int32,
    Int64,
    Float32,
    FloatPair,
    FloatTriple,
    IntPair,
    IndirectBuffer,
}

/// <summary>
/// A complete ARM64 shared-generic field-value getter that initializes its declaring class's RGCTX,
/// reads the field type's <c>stack_slot_size</c> and the declaring class's <c>FieldInfo</c>, computes
/// the field address via <see cref="HelperKind.GetInstanceFieldDataPointer"/>, copies <c>stack_slot_size</c>
/// bytes with <see cref="HelperKind.Memcpy"/> into either a stack slot or incoming <c>x8</c>, and returns it.
/// </summary>
public sealed record Arm64GenericFieldGetter(
    ulong Address,
    int SizeRgctxSlot,
    int OwnerRgctxSlot,
    int FieldIndex,
    Arm64GenericFieldReturn Return);

public static class Arm64GenericFieldGetterShape
{
    public static Arm64GenericFieldGetter? Recognize(ProgramAnalysis program, ulong start)
    {
        if (program.Model.Version < Rewind.Metadata.MetaVersion.V29_0 ||
            program.Model.Image is not ElfImage { Arch: CpuArch.Arm64, PointerSize: 8 } image ||
            (start & 3) != 0 || program.Context.IsManaged(start) || program.Helpers.At(start) != null ||
            !image.TryGetLsdaFreeUnwindRange(start, out FunctionRange range) ||
            range.Start != start || range.Chained ||
            range.End - start is < 32 * 4 or > 48 * 4 || ((range.End - start) & 3) != 0 ||
            image.SectionAt(start) is not { IsExecutable: true } section || range.End > section.End ||
            program.Context.NextFunctionStart(start) is var next && next != 0 && next < range.End ||
            !image.TrySpan(start, (int)(range.End - start), out ReadOnlySpan<byte> bytes))
            return null;

        KlassLayout klass = program.Klass;
        if (klass.RgctxData <= 0 || klass.Bitflags <= 0 || klass.StackSlotSize <= 0 ||
            klass.Fields <= 0 || klass.FieldInfoSize <= 0)
            return null;

        int n = (int)((range.End - start) / 4);
        var ins = new A64Instruction[n];
        for (int idx = 0; idx < n; idx++)
        {
            ins[idx] = A64Decoder.Decode(BitConverter.ToUInt32(bytes[(idx * 4)..]), start + (ulong)idx * 4);
            if (ins[idx].Op is A64Op.Invalid or A64Op.Unknown) return null;
        }

        // MethodInfo->klass sits at offset 0x20 on 64-bit IL2CPP runtimes.
        const long methodInfoKlassOffset = 0x20;
        static bool IsMov(A64Instruction i, out byte dst, out byte src)
        {
            dst = src = 0;
            if (i.Op == A64Op.Orr && i.Is64 && !i.SetFlags && i.Rn == A64Instruction.Zr &&
                i.Shift == A64Shift.Lsl && i.Amount == 0 && i.Rd < 31 && i.Rm < 31)
            { dst = i.Rd; src = i.Rm; return true; }
            return false;
        }
        static bool IsLdr(A64Instruction i, byte size, out byte rd, out byte rn, out long imm, bool vector = false)
        {
            rd = rn = 0; imm = 0;
            if (i.Op == A64Op.Ldr && !i.Signed && i.Vector == vector && i.Size == size &&
                i.Mode == A64Mode.Offset && i.Rd < 31 && i.Rn < 31)
            { rd = i.Rd; rn = i.Rn; imm = i.Imm; return true; }
            return false;
        }
        bool IsRgctxInit(ulong target) =>
            program.Helpers.At(target) is { Kind: HelperKind.RgctxInitSlow or HelperKind.ClassInitSlow,
                IntArgs: 1, FloatArgs: 0, NoReturn: false, ReturnsValue: true, BufferFirst: false };
        bool IsFieldAddr(ulong target) =>
            program.Helpers.At(target) is { Kind: HelperKind.GetInstanceFieldDataPointer,
                IntArgs: 2, FloatArgs: 0, NoReturn: false, ReturnsValue: true, BufferFirst: false };
        bool IsMemcpy(ulong target) =>
            program.Helpers.At(target) is { Kind: HelperKind.Memcpy, IntArgs: 3, NoReturn: false, BufferFirst: false };

        // Parse prologue: allocate frame, save LR + x19 + x20 (+ x21 for sret).
        long frameSize = 0;
        int i = 0;
        if (i < n && ins[i] is { Op: A64Op.SubImm, Is64: true, SetFlags: false, Rd: A64Instruction.Sp, Rn: A64Instruction.Sp })
        { frameSize = ins[i].Imm; i++; }
        if (i >= n || ins[i].Rn != A64Instruction.Sp) return null;

        var gpSlots = new Dictionary<long, byte>();
        bool SaveSp(A64Instruction cur)
        {
            long off = cur.Imm;
            if (cur.Mode == A64Mode.PreIndex)
            {
                if (frameSize != 0 || off >= 0 || (-off & 15) != 0) return false;
                frameSize = -off; off = 0;
            }
            else if (cur.Mode != A64Mode.Offset || off < 0) return false;
            if (cur.Vector || cur.Size != 8) return false;
            if (cur.Op == A64Op.Str && cur.Rn == A64Instruction.Sp && off + 8 <= frameSize &&
                (cur.Rd == 30 || cur.Rd is >= 19 and <= 28))
                return gpSlots.TryAdd(off, cur.Rd);
            if (cur.Op == A64Op.Stp && cur.Rn == A64Instruction.Sp && off + 16 <= frameSize &&
                (cur.Rd == 30 || cur.Rd is >= 19 and <= 28) && (cur.Ra == 30 || cur.Ra is >= 19 and <= 28))
                return gpSlots.TryAdd(off, cur.Rd) && gpSlots.TryAdd(off + 8, cur.Ra);
            return false;
        }
        while (i < n && ins[i].Op is A64Op.Str or A64Op.Stp && ins[i].Rn == A64Instruction.Sp)
        {
            if (!SaveSp(ins[i])) return null;
            i++;
        }
        if (frameSize <= 0 || (frameSize & 15) != 0 || !gpSlots.ContainsValue(30) ||
            !gpSlots.ContainsValue(19) || !gpSlots.ContainsValue(20)) return null;

        // First load: klassReg = *(x1 + 0x20), save receiver x0 -> savedObj (x19), optionally save x8 -> savedSret.
        byte klassReg = 255, savedObj = 255, savedSret = 255;
        while (i < n)
        {
            if (IsLdr(ins[i], 8, out byte rd, out byte rn, out long imm) && rn == 1 && imm == methodInfoKlassOffset && klassReg == 255)
            { klassReg = rd; i++; continue; }
            if (IsMov(ins[i], out byte dst, out byte src))
            {
                if (src == 0 && dst is >= 19 and <= 28 && savedObj == 255) { savedObj = dst; i++; continue; }
                if (src == 8 && dst is >= 19 and <= 28 && savedSret == 255) { savedSret = dst; i++; continue; }
            }
            break;
        }
        if (klassReg == 255 || savedObj == 255 || savedSret != 255 && !gpSlots.ContainsValue(savedSret))
            return null;

        // Check klass bitflags initialized bit (ldrh wFlags, [klass + klass.Bitflags]; tbnz bit 0, ready).
        if (i + 3 >= n || ins[i] is not { Op: A64Op.AddImm, Is64: true, SetFlags: false } addFlags ||
            addFlags.Rn != klassReg || addFlags.Imm != klass.Bitflags) return null;
        byte flagsPtr = addFlags.Rd; i++;
        if (!IsLdr(ins[i], 2, out byte flagsReg, out byte flagsRn, out long flagsOff) ||
            flagsRn != flagsPtr || flagsOff != 0) return null;
        i++;
        if (ins[i] is not { Op: A64Op.Tbnz, Imm: 0 } tbnz1 || tbnz1.Rd != flagsReg) return null;
        ulong ready1 = tbnz1.Target; i++;

        // Cold path 1: save MethodInfo x1 into savedMi, call RgctxInitSlow(klass), reload klass + flags, branch to merge1.
        if (i + 7 >= n || !IsMov(ins[i], out byte m0Dst, out byte m0Src) || m0Dst != 0 || m0Src != klassReg) return null;
        i++;
        if (!IsMov(ins[i], out byte savedMi, out byte miSrc) || miSrc != 1 || savedMi is < 19 or > 28 ||
            savedMi == savedObj || savedMi == savedSret || !gpSlots.ContainsValue(savedMi)) return null;
        i++;
        if (ins[i] is not { Op: A64Op.Bl } init1 || !IsRgctxInit(init1.Target)) return null;
        i++;
        if (!IsLdr(ins[i], 8, out byte k1, out byte k1Rn, out long k1Off) || k1 != klassReg ||
            k1Rn != savedMi || k1Off != methodInfoKlassOffset) return null;
        i++;
        if (ins[i] is not { Op: A64Op.AddImm, Is64: true, SetFlags: false } addFlags2 ||
            addFlags2.Rn != klassReg || addFlags2.Imm != klass.Bitflags) return null;
        byte flagsPtr2 = addFlags2.Rd; i++;
        if (!IsLdr(ins[i], 2, out byte flagsReg2, out byte flagsRn2, out long flagsOff2) ||
            flagsRn2 != flagsPtr2 || flagsOff2 != 0 || flagsReg2 != flagsReg) return null;
        i++;
        if (ins[i] is not { Op: A64Op.B } jmpMerge1) return null;
        ulong merge1 = jmpMerge1.Target; i++;

        if (i >= n || ins[i].Address != ready1 || !IsMov(ins[i], out byte r1Dst, out byte r1Src) ||
            r1Dst != 0 || r1Src != klassReg) return null;
        i++;
        if (i + 5 >= n || ins[i].Address != merge1) return null;

        // Read stack_slot_size from rgctx[sizeSlot].
        if (!IsLdr(ins[i], 8, out byte rgctx1, out byte r1Rn, out long r1Off) || r1Rn != 0 || r1Off != klass.RgctxData) return null;
        i++;
        if (!IsLdr(ins[i], 8, out byte sizeKlass, out byte skRn, out long skOff) || skRn != rgctx1 ||
            skOff < 0 || (skOff & 7) != 0) return null;
        int sizeSlot = (int)(skOff / 8); i++;
        if (!IsLdr(ins[i], 4, out byte sizeReg, out byte szRn, out long szOff) || szRn != sizeKlass ||
            szOff != klass.StackSlotSize || sizeReg != savedMi) return null;
        i++;

        // Second guard for owner class RGCTX access (same flagsReg bit 0).
        if (ins[i] is not { Op: A64Op.Tbnz, Imm: 0 } tbnz2 || tbnz2.Rd != flagsReg) return null;
        ulong ready2 = tbnz2.Target; i++;
        if (i + 3 >= n || !IsMov(ins[i], out byte m2Dst, out byte m2Src) || m2Dst != 0 || m2Src != klassReg) return null;
        i++;
        if (ins[i] is not { Op: A64Op.Bl } init2 || !IsRgctxInit(init2.Target)) return null;
        i++;
        if (!IsMov(ins[i], out byte k2Dst, out byte k2Src) || k2Dst != klassReg || k2Src != 0) return null;
        i++;
        if (i + 6 >= n || ins[i].Address != ready2) return null;

        if (!IsLdr(ins[i], 8, out byte rgctx2, out byte r2Rn, out long r2Off) || r2Rn != klassReg || r2Off != klass.RgctxData) return null;
        i++;
        if (!IsMov(ins[i], out byte a0Dst, out byte a0Src) || a0Dst != 0 || a0Src != savedObj) return null;
        i++;
        if (!IsLdr(ins[i], 8, out byte ownerKlass, out byte okRn, out long okOff) || okRn != rgctx2 ||
            okOff < 0 || (okOff & 7) != 0) return null;
        int ownerSlot = (int)(okOff / 8); i++;

        // Compute FieldInfo* = ownerKlass->fields + fieldIndex * FieldInfoSize.
        long fieldOffset;
        if (IsLdr(ins[i], 8, out byte fieldsReg, out byte fRn, out long fOff) && fRn == ownerKlass && fOff == klass.Fields)
        {
            if (fieldsReg == 1)
            {
                fieldOffset = 0;
                i++;
            }
            else if (i + 1 < n && ins[i + 1] is { Op: A64Op.AddImm, Is64: true, SetFlags: false, Rd: 1 } addField &&
                     addField.Rn == fieldsReg && addField.Imm >= 0 && addField.Imm % klass.FieldInfoSize == 0)
            {
                fieldOffset = addField.Imm;
                i += 2;
            }
            else return null;
        }
        else return null;
        int fieldIndex = (int)(fieldOffset / klass.FieldInfoSize);

        if (i >= n || ins[i] is not { Op: A64Op.Bl } fieldCall || !IsFieldAddr(fieldCall.Target)) return null;
        i++;
        if (i + 2 >= n || !IsMov(ins[i], out byte srcDst, out byte srcSrc) || srcDst != 1 || srcSrc != 0) return null;
        i++;

        // Tail-call memcpy(x8, ptr, size) for indirect struct return.
        if (savedSret != 255)
        {
            if (!IsMov(ins[i], out byte dDst, out byte dSrc) || dDst != 0 || dSrc != savedSret) return null;
            i++;
            if (!IsMov(ins[i], out byte sDst, out byte sSrc) || sDst != 2 || sSrc != sizeReg) return null;
            i++;
            var restored = new HashSet<long>();
            bool spRestored = false;
            if (!ConsumeEpilogue(ins, ref i, n - 1, frameSize, gpSlots, restored, ref spRestored) ||
                !spRestored || restored.Count != gpSlots.Count ||
                i != n - 1 || ins[i] is not { Op: A64Op.B } tailCopy || !IsMemcpy(tailCopy.Target))
                return null;
            return new Arm64GenericFieldGetter(start, sizeSlot, ownerSlot, fieldIndex, Arm64GenericFieldReturn.IndirectBuffer);
        }

        // Otherwise copy into a local stack buffer at [sp + bufOff], then load the return register(s) and return.
        long bufOff;
        if (ins[i] is { Op: A64Op.AddImm, Is64: true, SetFlags: false, Rd: 0, Rn: A64Instruction.Sp } addBuf &&
            addBuf.Imm >= 0 && addBuf.Imm < frameSize)
        { bufOff = addBuf.Imm; i++; }
        else return null;
        if (i + 2 >= n || !IsMov(ins[i], out byte lenDst, out byte lenSrc) || lenDst != 2 || lenSrc != sizeReg) return null;
        i++;
        if (ins[i] is not { Op: A64Op.Bl } copyCall || !IsMemcpy(copyCall.Target)) return null;
        i++;

        Arm64GenericFieldReturn? retKind = null;
        var restoredGp = new HashSet<long>();
        bool spDone = false;
        for (; i < n - 1; i++)
        {
            A64Instruction cur = ins[i];
            if (cur.Op == A64Op.Ldr && cur.Rn == A64Instruction.Sp && cur.Mode == A64Mode.Offset &&
                !cur.Vector && cur.Size == 8 && gpSlots.TryGetValue(cur.Imm, out byte s1) && s1 == cur.Rd &&
                restoredGp.Add(cur.Imm))
                continue;
            if (cur.Op == A64Op.Ldp && cur.Rn == A64Instruction.Sp && cur.Mode == A64Mode.Offset &&
                !cur.Vector && cur.Size == 8 && gpSlots.TryGetValue(cur.Imm, out byte p1) && p1 == cur.Rd &&
                gpSlots.TryGetValue(cur.Imm + 8, out byte p2) && p2 == cur.Ra &&
                restoredGp.Add(cur.Imm) && restoredGp.Add(cur.Imm + 8))
                continue;
            if (cur.Op == A64Op.Ldr && cur.Rn == A64Instruction.Sp && cur.Mode == A64Mode.PostIndex &&
                !spDone && cur.Imm == frameSize && !cur.Vector && cur.Size == 8 &&
                gpSlots.TryGetValue(0, out byte s0) && s0 == cur.Rd && restoredGp.Add(0))
            { spDone = true; continue; }
            if (cur.Op == A64Op.Ldp && cur.Rn == A64Instruction.Sp && cur.Mode == A64Mode.PostIndex &&
                !spDone && cur.Imm == frameSize && !cur.Vector && cur.Size == 8 &&
                gpSlots.TryGetValue(0, out byte q0) && q0 == cur.Rd &&
                gpSlots.TryGetValue(8, out byte q1) && q1 == cur.Ra &&
                restoredGp.Add(0) && restoredGp.Add(8))
            { spDone = true; continue; }
            if (cur.Op == A64Op.AddImm && cur.Is64 && !cur.SetFlags && cur.Rd == A64Instruction.Sp &&
                cur.Rn == A64Instruction.Sp && !spDone && cur.Imm == frameSize)
            { spDone = true; continue; }
            if (spDone) return null;
            if (cur.Op == A64Op.Ldr && cur.Rn == A64Instruction.Sp && cur.Mode == A64Mode.Offset &&
                !cur.Signed && cur.Imm == bufOff && cur.Rd == 0 && retKind == null &&
                bufOff + cur.Size <= frameSize)
            {
                retKind = (cur.Vector, cur.Size) switch
                {
                    (false, 1) => Arm64GenericFieldReturn.Byte,
                    (false, 2) => Arm64GenericFieldReturn.UInt16,
                    (false, 4) => Arm64GenericFieldReturn.Int32,
                    (false, 8) => Arm64GenericFieldReturn.Int64,
                    (true, 4) => Arm64GenericFieldReturn.Float32,
                    _ => null,
                };
                if (retKind == null) return null;
                continue;
            }
            if (cur.Op == A64Op.Ldp && cur.Rn == A64Instruction.Sp && cur.Mode == A64Mode.Offset &&
                cur.Imm == bufOff && cur.Rd == 0 && cur.Ra == 1 && retKind == null &&
                bufOff + 2L * cur.Size <= frameSize)
            {
                retKind = (cur.Vector, cur.Size) switch
                {
                    (false, 8) => Arm64GenericFieldReturn.IntPair,
                    (true, 4) => Arm64GenericFieldReturn.FloatPair,
                    _ => null,
                };
                if (retKind == null) return null;
                continue;
            }
            if (cur.Op == A64Op.Ldr && cur.Rn == A64Instruction.Sp && cur.Mode == A64Mode.Offset &&
                cur.Vector && cur.Size == 4 && cur.Rd == 2 && cur.Imm == bufOff + 8 &&
                retKind == Arm64GenericFieldReturn.FloatPair && bufOff + 12 <= frameSize)
            {
                retKind = Arm64GenericFieldReturn.FloatTriple;
                continue;
            }
            return null;
        }
        if (retKind == null || !spDone || restoredGp.Count != gpSlots.Count ||
            ins[n - 1].Word != 0xD65F03C0U) return null;
        return new Arm64GenericFieldGetter(start, sizeSlot, ownerSlot, fieldIndex, retKind.Value);
    }

    private static bool ConsumeEpilogue(A64Instruction[] ins, ref int i, int end, long frameSize,
        Dictionary<long, byte> gpSlots, HashSet<long> restored, ref bool spRestored)
    {
        for (; i < end; i++)
        {
            A64Instruction cur = ins[i];
            if (cur.Op == A64Op.Ldr && cur.Rn == A64Instruction.Sp && !cur.Vector && cur.Size == 8)
            {
                long off = cur.Mode == A64Mode.PostIndex ? 0 : cur.Imm;
                if (cur.Mode == A64Mode.PostIndex)
                {
                    if (spRestored || cur.Imm != frameSize) return false;
                    spRestored = true;
                }
                else if (cur.Mode != A64Mode.Offset) return false;
                if (!gpSlots.TryGetValue(off, out byte s) || s != cur.Rd || !restored.Add(off)) return false;
                continue;
            }
            if (cur.Op == A64Op.Ldp && cur.Rn == A64Instruction.Sp && !cur.Vector && cur.Size == 8)
            {
                long off = cur.Mode == A64Mode.PostIndex ? 0 : cur.Imm;
                if (cur.Mode == A64Mode.PostIndex)
                {
                    if (spRestored || cur.Imm != frameSize) return false;
                    spRestored = true;
                }
                else if (cur.Mode != A64Mode.Offset) return false;
                if (!gpSlots.TryGetValue(off, out byte s1) || s1 != cur.Rd ||
                    !gpSlots.TryGetValue(off + 8, out byte s2) || s2 != cur.Ra ||
                    !restored.Add(off) || !restored.Add(off + 8)) return false;
                continue;
            }
            if (cur.Op == A64Op.AddImm && cur.Is64 && !cur.SetFlags && cur.Rd == A64Instruction.Sp &&
                cur.Rn == A64Instruction.Sp && !spRestored && cur.Imm == frameSize)
            { spRestored = true; continue; }
            return false;
        }
        return true;
    }
}

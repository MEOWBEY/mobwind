using Rewind.Analysis.Arm64;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Runtime;

/// <summary>
/// Semantic, register-allocation-independent ARM64 runtime helper recognizers.
/// Runs as a fallback after exact byte-schedule matchers in <see cref="HelperShapes"/>,
/// so existing exact contracts remain unchanged while differing NDK/compiler schedules
/// (scratch registers, BTI/NOP padding, frame-save styles) are still recognized soundly.
/// </summary>
public static class Arm64SemanticHelpers
{
    public static int Identify(Il2CppModel model, ModelCodeContext context, RuntimeHelpers helpers)
    {
        if (model.Image.Arch != CpuArch.Arm64 || model.Image.PointerSize != 8) return 0;
        var bodies = new Arm64CompleteHelperBodies(model.Image, context.IsManaged, context.FunctionStarts);

        bool IsMarkOnlyBarrier(ulong target) =>
            helpers.At(target) is { Kind: HelperKind.WriteBarrier, IntArgs: 1, NoReturn: false, ReturnsValue: false, ManagedStoreBarrierOnly: true };

        int added = 0;
        bool fieldContractChecked = false;
        bool fieldContractOk = false;

        foreach (var (start, size) in bodies.Sizes)
        {
            if (size is < 16 or > 112 || context.IsManaged(start) || helpers.At(start) != null) continue;
            A64Instruction[] body = bodies.Body(start);
            if (body.Length is < 4 or > 28) continue;

            if (MatchesCompareExchange(body, IsMarkOnlyBarrier, out bool hasBarrier))
            {
                helpers.Add(start, new HelperInfo(HelperKind.InterlockedCompareExchange, 3, false, true,
                    hasBarrier
                        ? "ARM64 semantic compare-exchange with mark-only barrier"
                        : "ARM64 semantic LL/SC compare-exchange")
                {
                    ReferenceAtomicCallerProof = hasBarrier,
                });
                added++;
            }
            else if (MatchesExchange(body, IsMarkOnlyBarrier, out hasBarrier))
            {
                helpers.Add(start, new HelperInfo(HelperKind.InterlockedExchange, 2, false, true,
                    hasBarrier
                        ? "ARM64 semantic exchange with mark-only barrier"
                        : "ARM64 semantic LL/SC exchange")
                {
                    ReferenceAtomicCallerProof = hasBarrier,
                });
                added++;
            }
            else if (body.Length <= 12 && MatchesFieldDataPointer(body))
            {
                if (!fieldContractChecked)
                {
                    fieldContractChecked = true;
                    fieldContractOk = Arm64MetadataFieldHelperShape.MetadataContract(
                        model.Image.Exports, bodies.Body, bodies.ResolveBranch);
                }
                if (fieldContractOk)
                {
                    helpers.Add(start, new HelperInfo(HelperKind.GetInstanceFieldDataPointer, 2, false, true,
                        "ARM64 semantic metadata field address (typed caller proof required)")
                    {
                        MetadataFieldCallerProof = true,
                        Arm64Clobbers = Arm64MetadataFieldHelperShape.AddressClobbers,
                    });
                    added++;
                }
            }
        }
        return added;
    }

    public static bool MatchesCompareExchange(A64Instruction[] body, Func<ulong, bool> isMarkOnlyBarrier, out bool hasBarrier)
    {
        hasBarrier = false;
        if (body.Length is < 10 or > 28 || body[^1].Op != A64Op.Ret) return false;

        int ldaxrIdx = -1, stlxrIdx = -1, cbnzIdx = -1, cmpIdx = -1, bneIdx = -1;
        bool hasClrex = false, hasDmb = false, hasCsel = false;
        byte oldReg = 0, statusReg = 0;

        for (int i = 0; i < body.Length - 1; i++)
        {
            A64Instruction ins = body[i];
            switch (ins.Op)
            {
                case A64Op.Ldaxr:
                    if (ldaxrIdx >= 0 || !ins.Is64 || ins.Size != 8 || ins.Rn != 0 || ins.Rd >= 31) return false;
                    ldaxrIdx = i;
                    oldReg = ins.Rd;
                    break;
                case A64Op.Stlxr:
                    if (stlxrIdx >= 0 || ldaxrIdx < 0 || !ins.Is64 || ins.Size != 8 || ins.Rn != 0 || ins.Rd != 1) return false;
                    stlxrIdx = i;
                    statusReg = ins.Ra;
                    break;
                case A64Op.Cbnz:
                    if (stlxrIdx >= 0 && i == stlxrIdx + 1 && !ins.Is64 && ins.Rd == statusReg && ins.Target == body[ldaxrIdx].Address)
                        cbnzIdx = i;
                    else
                        return false;
                    break;
                case A64Op.SubReg when ins.SetFlags && ins.Rd == A64Instruction.Zr && ins.Is64:
                    if (ldaxrIdx >= 0 && stlxrIdx < 0 &&
                        ((ins.Rn == oldReg && ins.Rm == 2) || (ins.Rn == 2 && ins.Rm == oldReg)))
                        cmpIdx = i;
                    break;
                case A64Op.BCond:
                    // A64 condition code 1 is NE.
                    if (cmpIdx >= 0 && i == cmpIdx + 1 && ins.Cond == 1)
                        bneIdx = i;
                    else
                        return false;
                    break;
                case A64Op.Clrex:
                    hasClrex = true;
                    break;
                case A64Op.Barrier:
                    hasDmb = true;
                    break;
                case A64Op.Csel:
                    if ((ins.Rn == 2 && ins.Rm == oldReg) || (ins.Rn == oldReg && ins.Rm == 2))
                        hasCsel = true;
                    break;
                case A64Op.Stp or A64Op.Ldp:
                    if (ins.Rn != A64Instruction.Sp) return false;
                    break;
                case A64Op.Bl:
                    if (hasBarrier || !isMarkOnlyBarrier(ins.Target)) return false;
                    hasBarrier = true;
                    break;
                case A64Op.B:
                    if (ins.Target < body[0].Address || ins.Target >= body[^1].Address) return false;
                    break;
                case A64Op.Br or A64Op.Blr or A64Op.Svc or A64Op.Str or A64Op.Ldr or A64Op.Invalid or A64Op.Unknown:
                    return false;
            }
        }

        return ldaxrIdx >= 0 && cmpIdx > ldaxrIdx && bneIdx == cmpIdx + 1 &&
               stlxrIdx > bneIdx && cbnzIdx == stlxrIdx + 1 &&
               hasClrex && hasDmb && hasCsel;
    }

    public static bool MatchesExchange(A64Instruction[] body, Func<ulong, bool> isMarkOnlyBarrier, out bool hasBarrier)
    {
        hasBarrier = false;
        if (body.Length is < 5 or > 16 || body[^1].Op != A64Op.Ret) return false;

        int ldaxrIdx = -1, stlxrIdx = -1, cbnzIdx = -1;
        byte statusReg = 0;

        for (int i = 0; i < body.Length - 1; i++)
        {
            A64Instruction ins = body[i];
            switch (ins.Op)
            {
                case A64Op.Ldaxr:
                    if (ldaxrIdx >= 0 || !ins.Is64 || ins.Size != 8 || ins.Rn != 0 || ins.Rd >= 31) return false;
                    ldaxrIdx = i;
                    break;
                case A64Op.Stlxr:
                    if (stlxrIdx >= 0 || i != ldaxrIdx + 1 || !ins.Is64 || ins.Size != 8 || ins.Rn != 0 || ins.Rd != 1) return false;
                    stlxrIdx = i;
                    statusReg = ins.Ra;
                    break;
                case A64Op.Cbnz:
                    if (i != stlxrIdx + 1 || ins.Is64 || ins.Rd != statusReg || ins.Target != body[ldaxrIdx].Address) return false;
                    cbnzIdx = i;
                    break;
                case A64Op.SubReg when ins.SetFlags:
                    // Compare-and-swap belongs in MatchesCompareExchange, not Exchange.
                    return false;
                case A64Op.Stp or A64Op.Ldp:
                    if (ins.Rn != A64Instruction.Sp) return false;
                    break;
                case A64Op.Bl:
                    if (hasBarrier || !isMarkOnlyBarrier(ins.Target)) return false;
                    hasBarrier = true;
                    break;
                case A64Op.B or A64Op.Br or A64Op.Blr or A64Op.BCond or A64Op.Svc or A64Op.Str or A64Op.Ldr or A64Op.Invalid or A64Op.Unknown:
                    return false;
            }
        }

        return ldaxrIdx >= 0 && stlxrIdx == ldaxrIdx + 1 && cbnzIdx == stlxrIdx + 1;
    }

    public static bool MatchesFieldDataPointer(A64Instruction[] body)
    {
        if (body.Length is < 8 or > 12 || body[^1].Op != A64Op.Ret) return false;

        byte parentReg = 255, offsetReg = 255, flagsReg = 255, ptrReg = 255, unboxedReg = 255;
        bool hasCmp = false, hasCsel = false;

        for (int i = 0; i < body.Length - 1; i++)
        {
            A64Instruction ins = body[i];
            switch (ins.Op)
            {
                case A64Op.Nop:
                    break;
                case A64Op.Sys:
                    // Allow BTI hints only.
                    if (ins.Word != 0xD503245Fu) return false;
                    break;
                case A64Op.Ldr when !ins.Vector && ins.Mode == A64Mode.Offset:
                    if (ins.Rn == 1 && ins.Size == 8 && !ins.Signed && ins.Imm == 0x10 && ins.Rd < 31)
                        parentReg = ins.Rd;
                    else if (ins.Rn == 1 && ins.Size == 4 && ins.Signed && ins.Imm == 0x18 && ins.Rd < 31)
                        offsetReg = ins.Rd;
                    else if (ins.Rn == parentReg && ins.Size == 4 && !ins.Signed && ins.Imm == 0x28 && ins.Rd < 31)
                        flagsReg = ins.Rd;
                    else
                        return false;
                    break;
                case A64Op.AddReg or A64Op.AddExt:
                    if (offsetReg == 255) return false;
                    if ((ins.Rn == 0 && ins.Rm == offsetReg) || (ins.Rn == offsetReg && ins.Rm == 0))
                        ptrReg = ins.Rd;
                    else
                        return false;
                    break;
                case A64Op.SubImm:
                    if (ins.SetFlags && ins.Rd == A64Instruction.Zr && ins.Rn == flagsReg && ins.Imm == 0)
                        hasCmp = true;
                    else if (!ins.SetFlags && ins.Rn == ptrReg && ins.Imm == 0x10 && ins.Rd < 31)
                        unboxedReg = ins.Rd;
                    else
                        return false;
                    break;
                case A64Op.Csel:
                    // Accept GE (10): (ptr, unboxed) or LT (11): (unboxed, ptr).
                    if (ins.Rd == 0 &&
                        ((ins.Cond == 10 && ins.Rn == ptrReg && ins.Rm == unboxedReg) ||
                         (ins.Cond == 11 && ins.Rn == unboxedReg && ins.Rm == ptrReg)))
                        hasCsel = true;
                    else
                        return false;
                    break;
                default:
                    return false;
            }
        }

        return parentReg != 255 && offsetReg != 255 && flagsReg != 255 &&
               ptrReg != 255 && unboxedReg != 255 && hasCmp && hasCsel;
    }
}

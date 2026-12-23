using Rewind.Analysis.Arm64;
using Rewind.Binary;

namespace Rewind.Analysis.Runtime;

/// <summary>Array-class allocation, anchored by the complete public NewSpecific tail wrapper.</summary>
internal static class Arm64ArrayAllocationShapes
{
    internal static int Add(NativeImage image, Func<ulong, bool> isManaged, RuntimeHelpers helpers, IEnumerable<ulong>? knownEntries = null)
    {
        if (image.Arch != CpuArch.Arm64 || !image.Exports.TryGetValue("il2cpp_array_new_specific", out ulong api)) return 0;
        var native = new Arm64CompleteHelperBodies(image, isManaged, knownEntries);
        A64Instruction[] exported = native.Body(api);
        if (Arm64CompleteHelperBodies.BranchAlias(exported) == null) return 0;
        ulong target = native.ResolveBranch(api);
        if (target == 0 || target == api) return 0;
        // NewSpecific takes an array class. New takes an element class, and NewFull takes dimensions;
        // neither contract is inferred from the similar public name or from a call to the same runtime.
        var found = new Dictionary<ulong, bool> { [target] = false };
        for (int pass = 0; pass < 8; pass++)
        {
            int before = found.Count;
            foreach (var (at, size) in native.Sizes)
            {
                if (found.ContainsKey(at) || size is not (4 or 8 or 12)) continue;
                A64Instruction[] body = native.Body(at);
                if (Arm64CompleteHelperBodies.BranchAlias(body) is { } targetAlias && found.TryGetValue(targetAlias, out bool narrow))
                    found.Add(at, narrow);
                // This write zeroes the upper half of x1. It is not a transparent branch alias.
                else
                {
                    int offset = body.Length == 3 && body[0].Word == 0xD503245FU ? 1 : 0;
                    if (body.Length == offset + 2 && body[offset].Word == 0x2A0103E1U &&
                        Arm64CompleteHelperBodies.TailBranch(body[offset + 1]) &&
                        found.ContainsKey(body[offset + 1].Target)) found.Add(at, true);
                }
            }
            if (found.Count == before) break;
        }
        int added = 0;
        foreach (var (at, narrow) in found)
        {
            bool needsRangeProof = !narrow || !ThrowsOverflowOnNegativeInt32(image, target);
            var info = new HelperInfo(HelperKind.SzArrayNew, 2, false, true,
                "array-class allocation (complete il2cpp_array_new_specific tail contract)") { ArrayLengthUInt32 = narrow, ArrayLengthNeedsRangeProof = needsRangeProof };
            HelperInfo? existing = helpers.At(at);
            if (existing == null) { helpers.Add(at, info); added++; }
            else if (existing is { Kind: HelperKind.SzArrayNew, IntArgs: 2, NoReturn: false, ReturnsValue: true } &&
                (existing.ArrayLengthUInt32 != narrow || existing.ArrayLengthNeedsRangeProof != needsRangeProof))
            { helpers.Add(at, existing with { ArrayLengthUInt32 = narrow, ArrayLengthNeedsRangeProof = needsRangeProof }); added++; }
        }
        return added;
    }

    // Proves that il2cpp_array_new_specific(klass, (uint32)len) rejects len >= 0x80000000
    // (i.e. (int32)len < 0) by throwing System.OverflowException("Arithmetic operation resulted
    // in an overflow."), which matches CLR newarr semantics on (int32)len for all uint32 values.
    private static bool ThrowsOverflowOnNegativeInt32(NativeImage image, ulong target)
    {
        if (!image.TrySpan(target, 64, out ReadOnlySpan<byte> bytes)) return false;
        byte lenReg = 1;
        int checkIdx = -1;
        for (int i = 0; i < 12; i++)
        {
            A64Instruction ins = A64Decoder.Decode(BitConverter.ToUInt32(bytes[(i * 4)..]), target + (ulong)i * 4);
            if (ins.Op is A64Op.Invalid or A64Op.Unknown) return false;
            if (ins.Op == A64Op.Orr && ins.Is64 && ins.Rn == A64Instruction.Zr && ins.Amount == 0)
            {
                if (ins.Rm == lenReg) lenReg = ins.Rd;
                else if (ins.Rd == lenReg) return false;
                continue;
            }
            if (ins.Op == A64Op.Ubfm && ins.Is64 && ins.Rn == lenReg && ins.Imm == 31 && ins.Imm2 == 63)
            {
                A64Instruction branch = A64Decoder.Decode(BitConverter.ToUInt32(bytes[((i + 1) * 4)..]), target + (ulong)(i + 1) * 4);
                if (branch.Op == A64Op.Cbnz && branch.Is64 && branch.Rd == ins.Rd && branch.Target > target)
                    return IsOverflowThrowStub(image, branch.Target);
                return false;
            }
            if (ins.Op is A64Op.Str or A64Op.Stp or A64Op.Bl or A64Op.Nop) { checkIdx = i; continue; }
            return false;
        }
        return checkIdx >= 0 && false;
    }

    private static bool IsOverflowThrowStub(NativeImage image, ulong addr)
    {
        if (!image.TrySpan(addr, 20, out ReadOnlySpan<byte> bytes)) return false;
        A64Instruction i0 = A64Decoder.Decode(BitConverter.ToUInt32(bytes), addr);
        A64Instruction i1 = A64Decoder.Decode(BitConverter.ToUInt32(bytes[4..]), addr + 4);
        A64Instruction i2 = A64Decoder.Decode(BitConverter.ToUInt32(bytes[8..]), addr + 8);
        A64Instruction i3 = A64Decoder.Decode(BitConverter.ToUInt32(bytes[12..]), addr + 12);
        A64Instruction i4 = A64Decoder.Decode(BitConverter.ToUInt32(bytes[16..]), addr + 16);
        if (i0.Op != A64Op.Adrp || i0.Rd != 0 ||
            i1.Op != A64Op.AddImm || i1.Rd != 0 || i1.Rn != 0 ||
            i2.Op != A64Op.Bl ||
            i3.Op != A64Op.Orr || !i3.Is64 || i3.Rd != 1 || i3.Rn != A64Instruction.Zr || i3.Rm != A64Instruction.Zr ||
            i4.Op != A64Op.Bl) return false;
        ulong msgVa = i0.Target + (ulong)i1.Imm;
        if (image.TryCString(msgVa, 64) != "Arithmetic operation resulted in an overflow.") return false;
        if (!image.TrySpan(i2.Target, 48, out ReadOnlySpan<byte> make)) return false;
        bool sawSystem = false, sawOverflow = false;
        ulong p1 = 0, p2 = 0;
        for (int k = 0; k < 10; k++)
        {
            A64Instruction m = A64Decoder.Decode(BitConverter.ToUInt32(make[(k * 4)..]), i2.Target + (ulong)k * 4);
            if (m.Op == A64Op.Adrp && m.Rd == 1) p1 = m.Target;
            else if (m.Op == A64Op.AddImm && m.Rd == 1 && m.Rn == 1 && p1 != 0)
                sawSystem |= image.TryCString(p1 + (ulong)m.Imm, 32) == "System";
            else if (m.Op == A64Op.Adrp && m.Rd == 2) p2 = m.Target;
            else if (m.Op == A64Op.AddImm && m.Rd == 2 && m.Rn == 2 && p2 != 0)
                sawOverflow |= image.TryCString(p2 + (ulong)m.Imm, 32) == "OverflowException";
        }
        return sawSystem && sawOverflow;
    }
}

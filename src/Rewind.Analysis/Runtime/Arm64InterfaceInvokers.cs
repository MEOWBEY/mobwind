using Rewind.Analysis.Arm64;
using Rewind.Binary;

namespace Rewind.Analysis.Runtime;

/// <summary>A complete AAPCS64 interface adapter carrying GP and optional single/double FP argument registers.</summary>
public sealed record Arm64InterfaceInvoker(int IntegerArguments, int SingleArguments)
{
    /// <summary>Bitmask of forwarded extra GP args (0-based from original x3 -> x1) moved as 32-bit W registers.</summary>
    public uint Int32Mask { get; init; }
    /// <summary>Count of leading double-precision FP registers saved/restored verbatim.</summary>
    public int DoubleArguments { get; init; }
    /// <summary>True when AAPCS64 indirect return buffer pointer x8 is preserved and forwarded unchanged.</summary>
    public bool HasReturnBuffer { get; init; }

    // Every instruction is checked, including the failed-search edge, loop bound, all callee-saved
    // registers and LR. Only the layout-dependent operands and the independently identified slow
    // helper's relocation vary. This is not an entry-address or partial fingerprint alias.
    private static readonly uint[] Body =
    [
        0x6DBA33EDu, 0x6D012BEBu, 0x6D0223E9u, 0xF9001BFEu, 0xA90457F6u, 0xA9054FF4u,
        0x1E2040A8u, 0x1E204089u, 0xF9400048u, 0x1E20406Au, 0x1E20404Bu, 0xAA0503F3u,
        0x1E20402Cu, 0x1E20400Du, 0, 0xAA0403F4u, 0xAA0303F5u, 0xAA0203F6u,
        0x2A0003E2u, 0xB4000129u, 0, 0x9100214Au, 0xF85F814Bu, 0xEB01017Fu,
        0x540000E0u, 0xF1000529u, 0x9100414Au, 0x54FFFF61u, 0xAA1603E0u, 0,
        0x14000005u, 0xB9400149u, 0x0B222129u, 0x8B29D108u, 0, 0xA9401005u,
        0xAA1603E0u, 0x1E204162u, 0x1E204143u, 0x1E204124u, 0x1E204105u, 0xAA1503E1u,
        0xAA1403E2u, 0xAA1303E3u, 0xA9454FF4u, 0xA94457F6u, 0xF9401BFEu, 0x6D4223E9u,
        0x1E2041A0u, 0x6D412BEBu, 0x1E204181u, 0x6CC633EDu, 0xD61F00A0u,
    ];

    public static Arm64InterfaceInvoker? Recognize(ProgramAnalysis program, ulong start)
    {
        if (program.Model.Image is not ElfImage { Arch: CpuArch.Arm64, PointerSize: 8 } image ||
            (start & 3) != 0 || program.Context.IsManaged(start) || program.Helpers.At(start) != null ||
            !image.TryGetLsdaFreeUnwindRange(start, out FunctionRange range) ||
            image.SectionAt(start) is not { IsExecutable: true } section || range.End > section.End ||
            program.Context.NextFunctionStart(start) is var next && next != 0 && next < range.End) return null;
        KlassLayout klass = program.Klass;
        if (klass.InterfaceOffsetsCount is < 0 or > 8190 || (klass.InterfaceOffsetsCount & 1) != 0 ||
            klass.InterfaceOffsets is < 0 or > 32760 || (klass.InterfaceOffsets & 7) != 0 ||
            klass.VTable is < 0 or > 4095) return null;
        if (range.End - range.Start == (ulong)Body.Length * 4 &&
            image.TrySpan(start, Body.Length * 4, out ReadOnlySpan<byte> bytes) &&
            MatchesExactBody(program, start, range, bytes, klass))
            return new Arm64InterfaceInvoker(3, 6);
        return RecognizeGeneral(program, image, start, range, klass);
    }

    private static bool MatchesExactBody(ProgramAnalysis program, ulong start, FunctionRange range,
        ReadOnlySpan<byte> bytes, KlassLayout klass)
    {
        for (int index = 0; index < Body.Length; index++)
        {
            if (index == 29) continue;
            uint expected = index switch
            {
                14 => 0x79400109u | (uint)(klass.InterfaceOffsetsCount / 2) << 10,
                20 => 0xF940010Au | (uint)(klass.InterfaceOffsets / 8) << 10,
                34 => 0x91000100u | (uint)klass.VTable << 10,
                _ => Body[index],
            };
            if (BitConverter.ToUInt32(bytes[(index * 4)..]) != expected) return false;
        }
        A64Instruction slow = A64Decoder.Decode(BitConverter.ToUInt32(bytes[(29 * 4)..]), start + 29 * 4);
        if (slow.Op != A64Op.Bl || slow.Target >= start && slow.Target < range.End ||
            program.Helpers.At(slow.Target) is not { Kind: HelperKind.InterfaceInvokeDataSlow,
                IntArgs: 3, FloatArgs: 0, NoReturn: false, ReturnsValue: true, BufferFirst: false }) return false;

        // x0=slot, x1=interface, x2=object. Both entry paths yield {code, MethodInfo}; the tail
        // presents object in x0, original x3..x5 in x1..x3, and its own MethodInfo in x4.
        // s0..s5 retain exactly their original 32 bits. There is no x8 result-buffer forwarding.
        return true;
    }

    private static bool IsMovReg(A64Instruction ins, out byte dst, out byte src, out bool is64)
    {
        dst = src = 0; is64 = false;
        if (ins.Op == A64Op.Orr && ins.Rn == A64Instruction.Zr && ins.Amount == 0 && ins.Shift == A64Shift.Lsl)
        { dst = ins.Rd; src = ins.Rm; is64 = ins.Is64; return dst < 31 && src < 31; }
        return false;
    }

    private static bool IsCalleeSavedGp(byte reg) => reg is >= 19 and <= 28;
    private static bool IsCalleeSavedFp(byte reg) => reg is >= 8 and <= 15;

    // General structural verifier for clang-generated InterfaceActionInvoker*/InterfaceFuncInvoker*
    // adapters on ARM64: verifies balanced callee-saved GP/FP/LR saves & restores, exact
    // interfaceOffsets linear search + slow helper call, exact vtable entry read, exact
    // argument forwarding, and direct tail `br xCode`.
    private static Arm64InterfaceInvoker? RecognizeGeneral(ProgramAnalysis program, ElfImage image,
        ulong start, FunctionRange range, KlassLayout klass)
    {
        ulong len = range.End - range.Start;
        if (len < 20 * 4 || len > 128 * 4 || (len & 3) != 0 ||
            !image.TrySpan(start, (int)len, out ReadOnlySpan<byte> bytes)) return null;
        int n = (int)(len / 4);
        var ins = new A64Instruction[n];
        for (int idx = 0; idx < n; idx++)
        {
            ins[idx] = A64Decoder.Decode(BitConverter.ToUInt32(bytes[(idx * 4)..]), start + (ulong)idx * 4);
            if (ins[idx].Op is A64Op.Invalid or A64Op.Unknown) return null;
        }
        if (ins[n - 1] is not { Op: A64Op.Br } br || br.Rn >= 19) return null;
        byte codeReg = br.Rn;

        long frameSize = 0;
        var gpSlots = new Dictionary<long, byte>();
        var fpSlots = new Dictionary<long, (byte Reg, byte Size)>();
        var gpMap = new Dictionary<byte, (string Kind, int Idx, bool Is64)>();
        var fpMap = new Dictionary<byte, (int Idx, byte Size)>();
        byte? objReg = null;
        byte sretReg = 255;
        byte classReg = 255, countReg = 255, ptrReg = 255, slotReg = 255;
        bool slotMoved = false;
        int loopCheckIdx = -1;
        for (int i0 = 0; i0 < n; i0++)
        {
            A64Instruction cur = ins[i0];
            if (cur.Op == A64Op.Ldr && !cur.Signed && !cur.Vector && cur.Size == 2 &&
                cur.Mode == A64Mode.Offset && cur.Imm == klass.InterfaceOffsetsCount && cur.Rn == classReg && classReg < 31)
            {
                countReg = cur.Rd;
                loopCheckIdx = i0;
                break;
            }
            if (cur.Op == A64Op.SubImm && cur.Is64 && cur.Rd == A64Instruction.Sp && cur.Rn == A64Instruction.Sp && frameSize == 0)
            { frameSize = cur.Imm; continue; }
            if (cur.Op == A64Op.Str && cur.Rn == A64Instruction.Sp && cur.Mode is A64Mode.PreIndex or A64Mode.Offset)
            {
                long off = cur.Imm;
                if (cur.Mode == A64Mode.PreIndex)
                {
                    if (frameSize != 0 || off >= 0 || (-off & 15) != 0) return null;
                    frameSize = -off; off = 0;
                }
                if (off < 0 || off >= frameSize) return null;
                if (cur.Vector)
                {
                    if (cur.Size is not (4 or 8) || !IsCalleeSavedFp(cur.Rd) || !fpSlots.TryAdd(off, (cur.Rd, cur.Size))) return null;
                }
                else
                {
                    if (cur.Size != 8 || (cur.Rd != 30 && !IsCalleeSavedGp(cur.Rd)) || !gpSlots.TryAdd(off, cur.Rd)) return null;
                }
                continue;
            }
            if (cur.Op == A64Op.Stp && cur.Rn == A64Instruction.Sp && cur.Mode is A64Mode.PreIndex or A64Mode.Offset)
            {
                long off = cur.Imm;
                if (cur.Mode == A64Mode.PreIndex)
                {
                    if (frameSize != 0 || off >= 0 || (-off & 15) != 0) return null;
                    frameSize = -off; off = 0;
                }
                if (off < 0 || off + cur.Size * 2 > frameSize) return null;
                if (cur.Vector)
                {
                    if (cur.Size is not (4 or 8) || !IsCalleeSavedFp(cur.Rd) || !IsCalleeSavedFp(cur.Ra) ||
                        !fpSlots.TryAdd(off, (cur.Rd, cur.Size)) || !fpSlots.TryAdd(off + cur.Size, (cur.Ra, cur.Size))) return null;
                }
                else
                {
                    if (cur.Size != 8 || (cur.Rd != 30 && !IsCalleeSavedGp(cur.Rd)) || (cur.Ra != 30 && !IsCalleeSavedGp(cur.Ra)) ||
                        !gpSlots.TryAdd(off, cur.Rd) || !gpSlots.TryAdd(off + 8, cur.Ra)) return null;
                }
                continue;
            }
            if (cur.Op == A64Op.Ldr && !cur.Signed && !cur.Vector && cur.Size == 8 &&
                cur.Mode == A64Mode.Offset && cur.Imm == 0 && (cur.Rn == 2 || objReg is { } savedRec && cur.Rn == savedRec) && classReg == 255)
            {
                classReg = cur.Rd;
                continue;
            }
            if (IsMovReg(cur, out byte dst, out byte src, out bool is64))
            {
                if (dst == 2 && src == 0 && !is64 && !slotMoved)
                { slotMoved = true; slotReg = 2; continue; }
                if (IsCalleeSavedGp(dst) && !gpMap.ContainsKey(dst) && dst != sretReg)
                {
                    if (src == 2 && is64 && objReg == null)
                    { objReg = dst; gpMap[dst] = ("obj", 0, true); continue; }
                    if (src == 8 && is64 && sretReg == 255)
                    { sretReg = dst; continue; }
                    if (src is >= 3 and <= 7)
                    { gpMap[dst] = ("arg", src - 3, is64); continue; }
                }
                return null;
            }
            if (cur.Op == A64Op.FMov && cur.FpSize is 4 or 8 && cur.Rn <= 7 && IsCalleeSavedFp(cur.Rd) && !fpMap.ContainsKey(cur.Rd))
            {
                fpMap[cur.Rd] = (cur.Rn, cur.FpSize);
                continue;
            }
            return null;
        }
        if (loopCheckIdx < 0 || frameSize == 0 || !gpSlots.ContainsValue(30) || classReg == 255) return null;
        foreach (byte r in gpMap.Keys) if (!gpSlots.ContainsValue(r)) return null;
        if (sretReg != 255 && !gpSlots.ContainsValue(sretReg)) return null;
        foreach (byte r in fpMap.Keys) if (!fpSlots.Values.Any(v => v.Reg == r)) return null;
        if (objReg is not { } savedObj) return null;
        int i = loopCheckIdx + 1;
        if (i + 12 >= n) return null;
        // Clang may schedule `mov w2, w0` immediately after `ldrh wCount, [xKlass, #interfaceOffsetsCount]`.
        if (!slotMoved && IsMovReg(ins[i], out byte earlyDst, out byte earlySrc, out bool early64) &&
            earlyDst == 2 && earlySrc == 0 && !early64)
        {
            slotMoved = true; slotReg = 2; i++;
        }
        if (!slotMoved) return null;

        if (ins[i] is not { Op: A64Op.Cbz } cbz || cbz.Rd != countReg) return null;
        ulong slowAddr = cbz.Target;
        i++;
        if (ins[i] is not { Op: A64Op.Ldr, Signed: false, Vector: false, Size: 8, Mode: A64Mode.Offset } ldrOff ||
            ldrOff.Rn != classReg || ldrOff.Imm != klass.InterfaceOffsets) return null;
        ptrReg = ldrOff.Rd;
        i++;
        if (ins[i] is not { Op: A64Op.AddImm, Is64: true, Imm: 8 } add8 || add8.Rd != ptrReg || add8.Rn != ptrReg) return null;
        i++;
        ulong loopStart = ins[i].Address;
        if (ins[i] is not { Op: A64Op.Ldr, Signed: false, Vector: false, Size: 8, Mode: A64Mode.Offset, Imm: -8 } ldur ||
            ldur.Rn != ptrReg) return null;
        byte ifaceCmpReg = ldur.Rd;
        i++;
        if (ins[i] is not { Op: A64Op.SubReg, Is64: true, SetFlags: true, Rd: A64Instruction.Zr, Shift: A64Shift.Lsl, Amount: 0 } cmp ||
            cmp.Rn != ifaceCmpReg || cmp.Rm != 1) return null;
        i++;
        if (ins[i] is not { Op: A64Op.BCond, Cond: 0 } beq) return null;
        ulong fastAddr = beq.Target;
        i++;
        if (ins[i] is not { Op: A64Op.SubImm, Is64: true, SetFlags: true, Imm: 1 } subs ||
            subs.Rd != countReg || subs.Rn != countReg) return null;
        i++;
        if (ins[i] is not { Op: A64Op.AddImm, Is64: true, Imm: 16 } add16 ||
            add16.Rd != ptrReg || add16.Rn != ptrReg) return null;
        i++;
        if (ins[i] is not { Op: A64Op.BCond, Cond: 1 } bne || bne.Target != loopStart) return null;
        i++;
        if (ins[i].Address != slowAddr) return null;
        if (ins[i] is not { Op: A64Op.Orr } || !IsMovReg(ins[i], out byte sDst, out byte sSrc, out bool s64) ||
            sDst != 0 || sSrc != savedObj || !s64) return null;
        i++;
        if (ins[i] is not { Op: A64Op.Bl } slowCall || slowCall.Target >= start && slowCall.Target < range.End ||
            program.Helpers.At(slowCall.Target) is not { Kind: HelperKind.InterfaceInvokeDataSlow,
                IntArgs: 3, FloatArgs: 0, NoReturn: false, ReturnsValue: true, BufferFirst: false }) return null;
        i++;
        if (ins[i] is not { Op: A64Op.B } jumpTail) return null;
        ulong tailAddr = jumpTail.Target;
        i++;
        if (ins[i].Address != fastAddr) return null;
        if (ins[i] is not { Op: A64Op.Ldr, Signed: false, Vector: false, Size: 4, Mode: A64Mode.Offset, Imm: 0 } ldrSlotOff ||
            ldrSlotOff.Rn != ptrReg) return null;
        byte vIdxReg = ldrSlotOff.Rd;
        i++;
        if (ins[i] is not { Op: A64Op.AddExt, Is64: false, Extend: A64Extend.Uxth, Amount: 0 } addSlot ||
            addSlot.Rd != vIdxReg || addSlot.Rn != vIdxReg || addSlot.Rm != slotReg) return null;
        i++;
        if (ins[i] is not { Op: A64Op.AddExt, Is64: true, Extend: A64Extend.Sxtw, Amount: 4 } addVtbl ||
            addVtbl.Rn != classReg || addVtbl.Rm != vIdxReg) return null;
        byte vtblReg = addVtbl.Rd;
        i++;
        if (ins[i] is not { Op: A64Op.AddImm, Is64: true, Rd: 0 } addVBase ||
            addVBase.Rn != vtblReg || addVBase.Imm != klass.VTable) return null;
        i++;
        if (ins[i].Address != tailAddr) return null;
        if (ins[i] is not { Op: A64Op.Ldp, Vector: false, Size: 8, Mode: A64Mode.Offset, Imm: 0, Rn: 0 } ldpEntry ||
            ldpEntry.Rd != codeReg) return null;
        byte methodReg = ldpEntry.Ra;
        i++;

        var fwdGp = new Dictionary<int, (int OrigIdx, bool Is64)>();
        bool fwdObj = false, fwdSret = false;
        var fwdFp = new Dictionary<int, byte>();
        var restoredGp = new HashSet<long>();
        var restoredFp = new HashSet<long>();
        bool spRestored = false;
        for (; i < n - 1; i++)
        {
            A64Instruction cur = ins[i];
            if (IsMovReg(cur, out byte dst, out byte src, out bool is64))
            {
                if (sretReg != 255 && src == sretReg)
                {
                    if (dst != 8 || !is64 || fwdSret) return null;
                    fwdSret = true;
                    continue;
                }
                if (!gpMap.TryGetValue(src, out var origin)) return null;
                if (origin.Kind == "obj")
                {
                    if (dst != 0 || !is64 || fwdObj) return null;
                    fwdObj = true;
                }
                else
                {
                    if (dst < 1 || dst > 7 || !fwdGp.TryAdd(dst - 1, (origin.Idx, is64))) return null;
                    if (is64 && !origin.Is64) return null;
                }
                continue;
            }
            if (cur.Op == A64Op.FMov && cur.FpSize is 4 or 8 && fpMap.TryGetValue(cur.Rn, out var fpOrig))
            {
                if (cur.FpSize != fpOrig.Size || cur.Rd != fpOrig.Idx || !fwdFp.TryAdd(cur.Rd, cur.FpSize)) return null;
                continue;
            }
            if (cur.Op == A64Op.Ldr && cur.Rn == A64Instruction.Sp && cur.Mode is A64Mode.Offset or A64Mode.PostIndex)
            {
                long off = cur.Mode == A64Mode.PostIndex ? 0 : cur.Imm;
                if (cur.Mode == A64Mode.PostIndex)
                {
                    if (spRestored || cur.Imm != frameSize) return null;
                    spRestored = true;
                }
                if (cur.Vector)
                {
                    if (!fpSlots.TryGetValue(off, out var saved) || saved.Reg != cur.Rd || saved.Size != cur.Size || !restoredFp.Add(off)) return null;
                }
                else
                {
                    if (!gpSlots.TryGetValue(off, out byte saved) || saved != cur.Rd || cur.Size != 8 || !restoredGp.Add(off)) return null;
                }
                continue;
            }
            if (cur.Op == A64Op.Ldp && cur.Rn == A64Instruction.Sp && cur.Mode is A64Mode.Offset or A64Mode.PostIndex)
            {
                long off = cur.Mode == A64Mode.PostIndex ? 0 : cur.Imm;
                if (cur.Mode == A64Mode.PostIndex)
                {
                    if (spRestored || cur.Imm != frameSize) return null;
                    spRestored = true;
                }
                if (cur.Vector)
                {
                    if (!fpSlots.TryGetValue(off, out var s1) || s1.Reg != cur.Rd || s1.Size != cur.Size ||
                        !fpSlots.TryGetValue(off + cur.Size, out var s2) || s2.Reg != cur.Ra || s2.Size != cur.Size ||
                        !restoredFp.Add(off) || !restoredFp.Add(off + cur.Size)) return null;
                }
                else
                {
                    if (cur.Size != 8 || !gpSlots.TryGetValue(off, out byte s1) || s1 != cur.Rd ||
                        !gpSlots.TryGetValue(off + 8, out byte s2) || s2 != cur.Ra ||
                        !restoredGp.Add(off) || !restoredGp.Add(off + 8)) return null;
                }
                continue;
            }
            if (cur.Op == A64Op.AddImm && cur.Is64 && cur.Rd == A64Instruction.Sp && cur.Rn == A64Instruction.Sp &&
                !spRestored && cur.Imm == frameSize)
            { spRestored = true; continue; }
            return null;
        }
        if (!fwdObj || (sretReg != 255) != fwdSret || !spRestored || restoredGp.Count != gpSlots.Count || restoredFp.Count != fpSlots.Count) return null;
        int intCount = gpMap.Values.Count(v => v.Kind == "arg");
        if (fwdGp.Count != intCount || methodReg != intCount + 1 || codeReg <= methodReg) return null;
        uint int32Mask = 0;
        for (int k = 0; k < intCount; k++)
        {
            if (!fwdGp.TryGetValue(k, out var f) || f.OrigIdx != k) return null;
            if (!f.Is64) int32Mask |= 1u << k;
        }
        int singles = fpMap.Values.Count(v => v.Size == 4);
        int doubles = fpMap.Values.Count(v => v.Size == 8);
        if (singles != 0 && doubles != 0) return null;
        int fpCount = singles != 0 ? singles : doubles;
        byte fpWidth = singles != 0 ? (byte)4 : (byte)8;
        if (fwdFp.Count != fpCount) return null;
        for (int k = 0; k < fpCount; k++)
            if (!fwdFp.TryGetValue(k, out byte sz) || sz != fpWidth) return null;

        return new Arm64InterfaceInvoker(intCount, singles) { Int32Mask = int32Mask, DoubleArguments = doubles, HasReturnBuffer = fwdSret };
    }
}

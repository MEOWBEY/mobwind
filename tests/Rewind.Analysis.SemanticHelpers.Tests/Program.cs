using Rewind.Analysis.Arm64;
using Rewind.Analysis.Runtime;

namespace Rewind.Analysis.SemanticHelpers.Tests;

internal static class Program
{
    private static int _passed;

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERT FAILED: " + msg);
        _passed++;
    }

    private static A64Instruction Ins(ulong addr, A64Op op, byte rd = 0, byte rn = 0, byte rm = 0, byte ra = 0,
        bool is64 = true, bool setFlags = false, byte size = 8, byte cond = 0, long imm = 0, ulong target = 0,
        bool signed = false, A64Mode mode = A64Mode.Offset, uint word = 0) =>
        new()
        {
            Address = addr, Op = op, Rd = rd, Rn = rn, Rm = rm, Ra = ra,
            Is64 = is64, SetFlags = setFlags, Size = size, Cond = cond, Imm = imm,
            Target = target, Signed = signed, Mode = mode, Word = word,
        };

    private static void Main()
    {
        // 1. Positive CAS with non-standard scratch registers (x12, x13) + BTI-style nop prefix
        {
            A64Instruction[] body =
            [
                Ins(0x1000, A64Op.Ldaxr, rd: 12, rn: 0, is64: true, size: 8),
                Ins(0x1004, A64Op.SubReg, rd: A64Instruction.Zr, rn: 12, rm: 2, is64: true, setFlags: true),
                Ins(0x1008, A64Op.BCond, cond: 1, target: 0x101C),
                Ins(0x100C, A64Op.Stlxr, rd: 1, rn: 0, ra: 13, is64: true, size: 8),
                Ins(0x1010, A64Op.Cbnz, rd: 13, is64: false, target: 0x1000),
                Ins(0x1014, A64Op.MovZ, rd: 13, imm: 1),
                Ins(0x1018, A64Op.B, target: 0x1024),
                Ins(0x101C, A64Op.Clrex),
                Ins(0x1020, A64Op.MovZ, rd: 13, imm: 0),
                Ins(0x1024, A64Op.Barrier),
                Ins(0x1028, A64Op.Csel, rd: 0, rn: 2, rm: 12, cond: 1),
                Ins(0x102C, A64Op.Ret),
            ];
            bool ok = Arm64SemanticHelpers.MatchesCompareExchange(body, _ => false, out bool hasBarrier);
            Assert(ok && !hasBarrier, "semantic CAS should match non-standard scratch registers");
        }

        // 2. Negative CAS: missing Clrex
        {
            A64Instruction[] body =
            [
                Ins(0x1000, A64Op.Ldaxr, rd: 12, rn: 0, is64: true, size: 8),
                Ins(0x1004, A64Op.SubReg, rd: A64Instruction.Zr, rn: 12, rm: 2, is64: true, setFlags: true),
                Ins(0x1008, A64Op.BCond, cond: 1, target: 0x1018),
                Ins(0x100C, A64Op.Stlxr, rd: 1, rn: 0, ra: 13, is64: true, size: 8),
                Ins(0x1010, A64Op.Cbnz, rd: 13, is64: false, target: 0x1000),
                Ins(0x1014, A64Op.Barrier),
                Ins(0x1018, A64Op.Csel, rd: 0, rn: 2, rm: 12, cond: 1),
                Ins(0x101C, A64Op.Ret),
                Ins(0x1020, A64Op.Nop),
                Ins(0x1024, A64Op.Ret),
            ];
            Assert(!Arm64SemanticHelpers.MatchesCompareExchange(body, _ => false, out _), "CAS missing Clrex must be rejected");
        }

        // 3. Negative CAS: unknown BL call
        {
            A64Instruction[] body =
            [
                Ins(0x1000, A64Op.Ldaxr, rd: 8, rn: 0, is64: true, size: 8),
                Ins(0x1004, A64Op.SubReg, rd: A64Instruction.Zr, rn: 8, rm: 2, is64: true, setFlags: true),
                Ins(0x1008, A64Op.BCond, cond: 1, target: 0x1018),
                Ins(0x100C, A64Op.Stlxr, rd: 1, rn: 0, ra: 9, is64: true, size: 8),
                Ins(0x1010, A64Op.Cbnz, rd: 9, is64: false, target: 0x1000),
                Ins(0x1014, A64Op.Clrex),
                Ins(0x1018, A64Op.Barrier),
                Ins(0x101C, A64Op.Csel, rd: 0, rn: 2, rm: 8, cond: 1),
                Ins(0x1020, A64Op.Bl, target: 0x9999),
                Ins(0x1024, A64Op.Ret),
            ];
            Assert(!Arm64SemanticHelpers.MatchesCompareExchange(body, _ => false, out _), "CAS with unknown call must be rejected");
        }

        // 4. Positive Exchange with arbitrary scratch reg x14
        {
            A64Instruction[] body =
            [
                Ins(0x2000, A64Op.Ldaxr, rd: 14, rn: 0, is64: true, size: 8),
                Ins(0x2004, A64Op.Stlxr, rd: 1, rn: 0, ra: 15, is64: true, size: 8),
                Ins(0x2008, A64Op.Cbnz, rd: 15, is64: false, target: 0x2000),
                Ins(0x200C, A64Op.Barrier),
                Ins(0x2010, A64Op.Ret),
            ];
            Assert(Arm64SemanticHelpers.MatchesExchange(body, _ => false, out bool hasBarrier) && !hasBarrier,
                "semantic Exchange should match");
        }

        // 5. Positive FieldDataPointer with non-standard regs + BTI
        {
            A64Instruction[] body =
            [
                Ins(0x3000, A64Op.Sys, word: 0xD503245Fu),
                Ins(0x3004, A64Op.Ldr, rd: 11, rn: 1, size: 8, imm: 0x10),
                Ins(0x3008, A64Op.Ldr, rd: 12, rn: 1, size: 4, signed: true, imm: 0x18),
                Ins(0x300C, A64Op.Ldr, rd: 13, rn: 11, size: 4, imm: 0x28),
                Ins(0x3010, A64Op.AddReg, rd: 14, rn: 0, rm: 12),
                Ins(0x3014, A64Op.SubImm, rd: 15, rn: 14, imm: 0x10),
                Ins(0x3018, A64Op.SubImm, rd: A64Instruction.Zr, rn: 13, imm: 0, setFlags: true),
                Ins(0x301C, A64Op.Csel, rd: 0, rn: 14, rm: 15, cond: 10),
                Ins(0x3020, A64Op.Ret),
            ];
            Assert(Arm64SemanticHelpers.MatchesFieldDataPointer(body), "semantic field pointer helper should match");
        }

        // 6. Negative FieldDataPointer: wrong offset 0x20
        {
            A64Instruction[] body =
            [
                Ins(0x3000, A64Op.Ldr, rd: 11, rn: 1, size: 8, imm: 0x10),
                Ins(0x3004, A64Op.Ldr, rd: 12, rn: 1, size: 4, signed: true, imm: 0x20),
                Ins(0x3008, A64Op.Ldr, rd: 13, rn: 11, size: 4, imm: 0x28),
                Ins(0x300C, A64Op.AddReg, rd: 14, rn: 0, rm: 12),
                Ins(0x3010, A64Op.SubImm, rd: 15, rn: 14, imm: 0x10),
                Ins(0x3014, A64Op.SubImm, rd: A64Instruction.Zr, rn: 13, imm: 0, setFlags: true),
                Ins(0x3018, A64Op.Csel, rd: 0, rn: 14, rm: 15, cond: 10),
                Ins(0x301C, A64Op.Ret),
            ];
            Assert(!Arm64SemanticHelpers.MatchesFieldDataPointer(body), "wrong field offset must be rejected");
        }

        Console.WriteLine($"PASS: SemanticHelpers tests ({_passed} assertions)");
    }
}

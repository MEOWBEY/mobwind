using System.Buffers.Binary;
using Rewind.Analysis.Arm64;
using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Runtime;

/// <summary>
/// A complete ARM64 object-array store wrapper: unsigned bounds check, one eight-byte
/// store and return, with its sole failing edge calling the proved index thrower.
/// The caller must separately prove an exact fresh object[] and a canonical index.
/// </summary>
internal static class Arm64ArrayAccessShape
{
    internal static HelperInfo? Match(ReadOnlySpan<byte> body, ulong start, Func<ulong, bool> isIndexThrower) =>
        Match(body, start, isIndexThrower, _ => false);

    internal static HelperInfo? Match(ReadOnlySpan<byte> body, ulong start, Func<ulong, bool> isIndexThrower,
        Func<ulong, bool> isWriteBarrier)
    {
        if ((start & 3) != 0) return null;
        if (body.Length == 32)
        {
            ReadOnlySpan<uint> fixedWords = [0xB9401808, 0x6B08003F, 0x54000082,
                0x8B010C08, 0xF9001102, 0xD65F03C0, 0xF81F0FFE];
            for (int i = 0; i < fixedWords.Length; i++)
                if (BinaryPrimitives.ReadUInt32LittleEndian(body[(i * 4)..]) != fixedWords[i]) return null;
            A64Instruction call = A64Decoder.Decode(BinaryPrimitives.ReadUInt32LittleEndian(body[28..]), start + 28);
            if (call.Op != A64Op.Bl || !isIndexThrower(call.Target)) return null;
            return new HelperInfo(HelperKind.ArraySetAt, 3, false, false,
                "ARM64 checked object-array store (complete native shape)") { ArrayAccessFreshObjectStore = true };
        }
        // Complete 36-byte reference-array store ending with a tail branch to a proved write barrier:
        //   ldr w8, [x0, #0x18]; cmp w1, w8; b.hs +20; add x0, x0, x1, lsl #3;
        //   mov x1, xzr; str x2, [x0, #0x20]!; b WriteBarrier;
        //   str x30, [sp, #-16]!; bl ThrowIndexOutOfRange
        if (body.Length == 36)
        {
            ReadOnlySpan<uint> barrierWords = [0xB9401808, 0x6B08003F, 0x540000A2,
                0x8B010C00, 0xAA1F03E1, 0xF8020C02];
            for (int i = 0; i < barrierWords.Length; i++)
                if (BinaryPrimitives.ReadUInt32LittleEndian(body[(i * 4)..]) != barrierWords[i]) return null;
            if (BinaryPrimitives.ReadUInt32LittleEndian(body[28..]) != 0xF81F0FFE) return null;
            A64Instruction barrier = A64Decoder.Decode(BinaryPrimitives.ReadUInt32LittleEndian(body[24..]), start + 24);
            A64Instruction call = A64Decoder.Decode(BinaryPrimitives.ReadUInt32LittleEndian(body[32..]), start + 32);
            if (barrier.Op != A64Op.B || !isWriteBarrier(barrier.Target) ||
                call.Op != A64Op.Bl || !isIndexThrower(call.Target)) return null;
            return new HelperInfo(HelperKind.ArraySetAt, 3, false, false,
                "ARM64 checked object-array store with write barrier (complete native shape)") { ArrayAccessFreshObjectStore = true };
        }
        return null;
    }

    /// <summary>The guard consumes w1, but the address uses x1; their successful values must agree.</summary>
    internal static bool CanonicalIndex(Node index)
    {
        if (index.Dead) return false;
        if (index.Type == VT.I32) return true;
        if (index.Type != VT.I64) return false;
        if (index.Op is Op.ZExt or Op.SExt)
            return index.In is [{ Type: VT.I32, Dead: false }];
        return index.Op == Op.Const && index.In.Length == 0 && index.Aux == null &&
            (index.UImm <= uint.MaxValue || index.Imm >= int.MinValue && index.Imm < 0);
    }

    internal static bool FreshAllocation(Node value, Func<ulong, HelperKind> kindAt) =>
        value is { Dead: false, Op: Op.Proj, Imm: 0, Type: VT.I64,
            In: [{ Dead: false, Op: Op.Call, Aux: CallInfo { Indirect: false } call }] } &&
        kindAt(call.Target) == HelperKind.SzArrayNew;
}

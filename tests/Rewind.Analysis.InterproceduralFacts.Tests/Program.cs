using Facts = Rewind.Analysis.Recover.InterproceduralFacts;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Recover;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.InterproceduralFacts.Tests;

internal static class Program
{
    private static int _passed;

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException("ASSERT FAILED: " + msg);
        _passed++;
    }

    private static void Main()
    {
        var intSig = new PrimitiveSig(Il2CppTypeEnum.I4, null);
        var byteSig = new PrimitiveSig(Il2CppTypeEnum.U1, null);
        var host = new TypeDef { Namespace = "Game", Name = "Holder" };
        host.Sig = new TypeDefSig(host);
        var getter = new MethodDef { DeclaringType = host, Name = "get_Count", ReturnType = intSig };

        // 1. Positive: returns array length
        {
            var arrType = new TypeDef { Namespace = "System", Name = "Array" };
            var b = new HBlock { Id = 0 };
            b.Statements.Add(new HReturn(new HArrayLength(new HArg(0) { Type = new TypeDefSig(arrType) }) { Type = intSig }));
            Assert(Facts.IsBodyProvenNonNegativeInt32(new HMethod { Method = getter, Blocks = [b] }),
                "array length return should be proved non-negative");
        }

        // 2. Positive: returns constant 42 via local
        {
            var v = new HVar { Index = 0, Name = "n", Type = intSig };
            var b = new HBlock { Id = 0 };
            b.Statements.Add(new HAssign(new HLocal(v) { Type = intSig }, new HConst(42, intSig)));
            b.Statements.Add(new HReturn(new HLocal(v) { Type = intSig }));
            Assert(Facts.IsBodyProvenNonNegativeInt32(new HMethod { Method = getter, Blocks = [b] }),
                "non-negative constant local should be proved non-negative");
        }

        // 3. Positive: returns masked int (x & 0x7F)
        {
            var b = new HBlock { Id = 0 };
            b.Statements.Add(new HReturn(new HBinary(HBinaryOp.And, new HArg(0) { Type = intSig }, new HConst(0x7F, intSig)) { Type = intSig }));
            Assert(Facts.IsBodyProvenNonNegativeInt32(new HMethod { Method = getter, Blocks = [b] }),
                "non-negative bitmask should be proved non-negative");
        }

        // 4. Positive: returns widened byte
        {
            var b = new HBlock { Id = 0 };
            b.Statements.Add(new HReturn(new HConv(HConvKind.I4, new HArg(0) { Type = byteSig }) { Type = intSig }));
            Assert(Facts.IsBodyProvenNonNegativeInt32(new HMethod { Method = getter, Blocks = [b] }),
                "widened byte should be proved non-negative");
        }

        // 5. Negative: returns negative constant -1
        {
            var b = new HBlock { Id = 0 };
            b.Statements.Add(new HReturn(new HConst(-1, intSig)));
            Assert(!Facts.IsBodyProvenNonNegativeInt32(new HMethod { Method = getter, Blocks = [b] }),
                "negative constant must be rejected");
        }

        // 6. Negative: multiply-assigned local (ambiguous)
        {
            var v = new HVar { Index = 0, Name = "n", Type = intSig };
            var b = new HBlock { Id = 0 };
            b.Statements.Add(new HAssign(new HLocal(v) { Type = intSig }, new HConst(5, intSig)));
            b.Statements.Add(new HAssign(new HLocal(v) { Type = intSig }, new HConst(-2, intSig)));
            b.Statements.Add(new HReturn(new HLocal(v) { Type = intSig }));
            Assert(!Facts.IsBodyProvenNonNegativeInt32(new HMethod { Method = getter, Blocks = [b] }),
                "multiply-assigned local must be rejected");
        }

        // 7. Negative: raw parameter passthrough (could be negative)
        {
            var b = new HBlock { Id = 0 };
            b.Statements.Add(new HReturn(new HArg(0) { Type = intSig }));
            Assert(!Facts.IsBodyProvenNonNegativeInt32(new HMethod { Method = getter, Blocks = [b] }),
                "arbitrary parameter must be rejected");
        }

        Console.WriteLine($"PASS: InterproceduralFacts tests ({_passed} assertions)");
    }
}

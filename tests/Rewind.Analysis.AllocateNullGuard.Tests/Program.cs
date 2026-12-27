using Rewind.Analysis.Hir;
using Rewind.Analysis.Recover;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.AllocateNullGuard.Tests;

internal static class Program
{
    private static int _passed;

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException("ASSERT FAILED: " + message);
        _passed++;
    }

    private static (TypeDef NreType, MethodDef NreCtor, TypeDef TargetType, MethodDef TargetCtor) MakeTypes()
    {
        var voidSig = new PrimitiveSig(Il2CppTypeEnum.Void, null);
        var nre = new TypeDef { Namespace = "System", Name = "NullReferenceException", IsValueType = false };
        nre.Sig = new TypeDefSig(nre);
        var nreCtor = new MethodDef { DeclaringType = nre, Name = ".ctor", ReturnType = voidSig };
        nre.Methods = [nreCtor];

        var target = new TypeDef { Namespace = "Game", Name = "Widget", IsValueType = false };
        target.Sig = new TypeDefSig(target);
        var targetCtor = new MethodDef { DeclaringType = target, Name = ".ctor", ReturnType = voidSig };
        target.Methods = [targetCtor];

        return (nre, nreCtor, target, targetCtor);
    }

    private static void Main()
    {
        var (nre, nreCtor, target, targetCtor) = MakeTypes();
        var voidSig = new PrimitiveSig(Il2CppTypeEnum.Void, null);
        var boolSig = new PrimitiveSig(Il2CppTypeEnum.Boolean, null);
        var objSig = new TypeDefSig(new TypeDef { Namespace = "System", Name = "Object" });

        // Case 1: Positive — alloc; if (obj == null) throw new NRE(); cont(obj..ctor())
        {
            var v = new HVar { Index = 0, Name = "obj", Type = target.Sig };
            var entry = new HBlock { Id = 0 };
            var throwBlk = new HBlock { Id = 1 };
            var contBlk = new HBlock { Id = 2 };

            entry.Statements.Add(new HAssign(new HLocal(v) { Type = target.Sig }, new HTypeExpr(HTypeOp.Allocate, target.Sig, null) { Type = target.Sig }));
            entry.Statements.Add(new HBranch(new HCompare(HCompareOp.Eq, new HLocal(v) { Type = target.Sig }, new HConst(null, objSig)) { Type = boolSig }, throwBlk, contBlk));

            throwBlk.Statements.Add(new HThrow(new HNewObject { Constructor = nreCtor, Type = nre.Sig }));

            contBlk.Statements.Add(new HEval(new HCall { Method = targetCtor, This = new HLocal(v) { Type = target.Sig }, Type = voidSig }));
            contBlk.Statements.Add(new HReturn(null));

            var method = new HMethod { Method = targetCtor, Blocks = [entry, throwBlk, contBlk] };
            ConstructorFolding.EliminateAllocateNullGuards(method);

            Assert(method.Blocks.Count == 1, "positive Eq null guard should merge cont and drop dead throw block");
            Assert(entry.Statements.Count == 3, "merged block should contain alloc + ctor + return");
            Assert(entry.Statements[1] is HEval { Expression: HCall { Method.Name: ".ctor" } }, "ctor call should immediately follow alloc");
        }

        // Case 2: Positive — negated (!(obj != null)) with local exception temp in throw block
        {
            var v = new HVar { Index = 0, Name = "obj", Type = target.Sig };
            var exVar = new HVar { Index = 1, Name = "ex", Type = nre.Sig };
            var entry = new HBlock { Id = 0 };
            var contBlk = new HBlock { Id = 1 };
            var throwBlk = new HBlock { Id = 2 };

            entry.Statements.Add(new HAssign(new HLocal(v) { Type = target.Sig }, new HTypeExpr(HTypeOp.Allocate, target.Sig, null) { Type = target.Sig }));
            var notEq = new HUnary(HUnaryOp.LogicalNot, new HCompare(HCompareOp.Ne, new HLocal(v) { Type = target.Sig }, new HConst(null, objSig)) { Type = boolSig }) { Type = boolSig };
            entry.Statements.Add(new HBranch(notEq, throwBlk, contBlk));

            throwBlk.Statements.Add(new HAssign(new HLocal(exVar) { Type = nre.Sig }, new HNewObject { Constructor = nreCtor, Type = nre.Sig }));
            throwBlk.Statements.Add(new HThrow(new HLocal(exVar) { Type = nre.Sig }));

            contBlk.Statements.Add(new HReturn(new HLocal(v) { Type = target.Sig }));

            var method = new HMethod { Method = targetCtor, Blocks = [entry, contBlk, throwBlk] };
            ConstructorFolding.EliminateAllocateNullGuards(method);

            Assert(method.Blocks.Count == 1, "negated Ne null guard with ex temp should collapse to 1 block");
        }

        // Case 3: Negative — local reassigned to null before branch must NOT be eliminated
        {
            var v = new HVar { Index = 0, Name = "obj", Type = target.Sig };
            var entry = new HBlock { Id = 0 };
            var throwBlk = new HBlock { Id = 1 };
            var contBlk = new HBlock { Id = 2 };

            entry.Statements.Add(new HAssign(new HLocal(v) { Type = target.Sig }, new HTypeExpr(HTypeOp.Allocate, target.Sig, null) { Type = target.Sig }));
            entry.Statements.Add(new HAssign(new HLocal(v) { Type = target.Sig }, new HConst(null, target.Sig)));
            entry.Statements.Add(new HBranch(new HCompare(HCompareOp.Eq, new HLocal(v) { Type = target.Sig }, new HConst(null, objSig)) { Type = boolSig }, throwBlk, contBlk));
            throwBlk.Statements.Add(new HThrow(new HNewObject { Constructor = nreCtor, Type = nre.Sig }));
            contBlk.Statements.Add(new HReturn(null));

            var method = new HMethod { Method = targetCtor, Blocks = [entry, throwBlk, contBlk] };
            ConstructorFolding.EliminateAllocateNullGuards(method);

            Assert(method.Blocks.Count == 3, "reassigned local must keep its null guard");
        }

        // Case 4: Negative — non-NRE throw block must NOT be eliminated
        {
            var argEx = new TypeDef { Namespace = "System", Name = "ArgumentException", IsValueType = false };
            argEx.Sig = new TypeDefSig(argEx);
            var argCtor = new MethodDef { DeclaringType = argEx, Name = ".ctor", ReturnType = voidSig };

            var v = new HVar { Index = 0, Name = "obj", Type = target.Sig };
            var entry = new HBlock { Id = 0 };
            var throwBlk = new HBlock { Id = 1 };
            var contBlk = new HBlock { Id = 2 };

            entry.Statements.Add(new HAssign(new HLocal(v) { Type = target.Sig }, new HTypeExpr(HTypeOp.Allocate, target.Sig, null) { Type = target.Sig }));
            entry.Statements.Add(new HBranch(new HCompare(HCompareOp.Eq, new HLocal(v) { Type = target.Sig }, new HConst(null, objSig)) { Type = boolSig }, throwBlk, contBlk));
            throwBlk.Statements.Add(new HThrow(new HNewObject { Constructor = argCtor, Type = argEx.Sig }));
            contBlk.Statements.Add(new HReturn(null));

            var method = new HMethod { Method = targetCtor, Blocks = [entry, throwBlk, contBlk] };
            ConstructorFolding.EliminateAllocateNullGuards(method);

            Assert(method.Blocks.Count == 3, "non-NRE throw block must be preserved");
        }

        // Case 5: Negative — continuation with multiple predecessors must NOT be merged
        {
            var v = new HVar { Index = 0, Name = "obj", Type = target.Sig };
            var entry = new HBlock { Id = 0 };
            var throwBlk = new HBlock { Id = 1 };
            var contBlk = new HBlock { Id = 2 };
            var other = new HBlock { Id = 3 };

            entry.Statements.Add(new HAssign(new HLocal(v) { Type = target.Sig }, new HTypeExpr(HTypeOp.Allocate, target.Sig, null) { Type = target.Sig }));
            entry.Statements.Add(new HBranch(new HCompare(HCompareOp.Eq, new HLocal(v) { Type = target.Sig }, new HConst(null, objSig)) { Type = boolSig }, throwBlk, contBlk));
            throwBlk.Statements.Add(new HThrow(new HNewObject { Constructor = nreCtor, Type = nre.Sig }));
            contBlk.Statements.Add(new HReturn(null));
            other.Statements.Add(new HJump(contBlk));

            var method = new HMethod { Method = targetCtor, Blocks = [entry, throwBlk, contBlk, other] };
            ConstructorFolding.EliminateAllocateNullGuards(method);

            Assert(method.Blocks.Count == 4, "multi-predecessor continuation must not be merged");
        }

        // Case 6: Negative — cross-scope continuation must NOT be merged
        {
            var v = new HVar { Index = 0, Name = "obj", Type = target.Sig };
            var entry = new HBlock { Id = 0, Scope = -1 };
            var throwBlk = new HBlock { Id = 1, Scope = -1 };
            var contBlk = new HBlock { Id = 2, Scope = 0 };

            entry.Statements.Add(new HAssign(new HLocal(v) { Type = target.Sig }, new HTypeExpr(HTypeOp.Allocate, target.Sig, null) { Type = target.Sig }));
            entry.Statements.Add(new HBranch(new HCompare(HCompareOp.Eq, new HLocal(v) { Type = target.Sig }, new HConst(null, objSig)) { Type = boolSig }, throwBlk, contBlk));
            throwBlk.Statements.Add(new HThrow(new HNewObject { Constructor = nreCtor, Type = nre.Sig }));
            contBlk.Statements.Add(new HReturn(null));

            var method = new HMethod { Method = targetCtor, Blocks = [entry, throwBlk, contBlk] };
            ConstructorFolding.EliminateAllocateNullGuards(method);

            Assert(method.Blocks.Count == 3, "cross-scope continuation must not be merged");
        }

        Console.WriteLine($"PASS: AllocateNullGuard tests ({_passed} assertions)");
    }
}

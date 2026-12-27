using Rewind.Analysis.Hir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

internal static partial class ConstructorFolding
{
    /// <summary>
    /// Eliminates provably dead null-reference checks on freshly allocated objects (`HTypeOp.Allocate`).
    ///
    /// On IL2CPP targets where explicit null guards are retained (for example ARM64 v29 methods that
    /// call an unrecognized native helper, triggering `Normalizer.KeepCopyNullGuards`), the null check
    /// emitted right after `il2cpp_object_new` before `.ctor` splits the `HBlock`:
    ///
    ///   obj = Allocate(T);
    ///   if (obj == null) throw new NullReferenceException();
    ///   obj..ctor(...);
    ///
    /// Because `newobj` / `il2cpp_object_new` cannot return null in .NET IL, the throwing branch is
    /// unreachable. Merging the unique non-null continuation back into the allocating block keeps the
    /// exact semantics while allowing `TryFoldDirectConstructor`, `TryFoldDirectOriginalCall`, and
    /// inlined constructor folding to reconstruct `new T(...)` cleanly.
    /// </summary>
    internal static void EliminateAllocateNullGuards(HMethod method)
    {
        if (method.Blocks.Count < 2) return;

        bool changed = true;
        int rounds = 0;
        while (changed && rounds++ < 64)
        {
            changed = false;
            var protectedEntries = CollectProtectedEntries(method);
            var incoming = CountIncomingEdges(method);

            for (int bi = 0; bi < method.Blocks.Count; bi++)
            {
                HBlock block = method.Blocks[bi];
                if (block.Statements.Count < 2 || block.Statements[^1] is not HBranch branch)
                    continue;

                HBlock whenTrue = branch.WhenTrue;
                HBlock whenFalse = branch.WhenFalse;
                if (ReferenceEquals(whenTrue, whenFalse)) continue;

                // Collect local variables guaranteed non-null by HTypeOp.Allocate in this block
                // (invalidated if reassigned or address-taken before the branch).
                HashSet<HVar> nonNull = CollectNonNullAllocLocals(block);
                if (nonNull.Count == 0) continue;

                if (!TryClassifyNullCheck(branch.Condition, nonNull, out bool throwsWhenTrue))
                    continue;

                HBlock throwBlock = throwsWhenTrue ? whenTrue : whenFalse;
                HBlock contBlock = throwsWhenTrue ? whenFalse : whenTrue;

                if (ReferenceEquals(contBlock, block) || ReferenceEquals(contBlock, throwBlock))
                    continue;
                if (contBlock.Scope != block.Scope)
                    continue;
                if (ReferenceEquals(contBlock, method.Blocks[0]) || protectedEntries.Contains(contBlock))
                    continue;
                if (incoming.GetValueOrDefault(contBlock) != 1)
                    continue;
                if (!IsPureNullRefThrowBlock(throwBlock, method.Blocks[0], protectedEntries))
                    continue;

                // Merge the unique non-null continuation straight into the allocating block.
                block.Statements.RemoveAt(block.Statements.Count - 1);
                block.Statements.AddRange(contBlock.Statements);
                method.Blocks.Remove(contBlock);

                // Drop the dead NullReferenceException block if nothing else can reach it.
                if (incoming.GetValueOrDefault(throwBlock) == 1 &&
                    !ReferenceEquals(throwBlock, method.Blocks[0]) &&
                    !protectedEntries.Contains(throwBlock))
                {
                    method.Blocks.Remove(throwBlock);
                }

                changed = true;
                break;
            }
        }
    }

    private static HashSet<HBlock> CollectProtectedEntries(HMethod method)
    {
        var entries = new HashSet<HBlock>();
        foreach (HTryRegion region in method.TryRegions.Values)
        {
            if (region.Entry != null) entries.Add(region.Entry);
            if (region.HandlerEntry != null) entries.Add(region.HandlerEntry);
        }
        return entries;
    }

    private static Dictionary<HBlock, int> CountIncomingEdges(HMethod method)
    {
        var counts = new Dictionary<HBlock, int>();
        void Add(HBlock target) => counts[target] = counts.GetValueOrDefault(target) + 1;
        foreach (HBlock block in method.Blocks)
        {
            if (block.Statements.Count == 0) continue;
            switch (block.Statements[^1])
            {
                case HJump jump:
                    Add(jump.Target);
                    break;
                case HBranch branch:
                    Add(branch.WhenTrue);
                    Add(branch.WhenFalse);
                    break;
                case HSwitch sw:
                    Add(sw.Default);
                    foreach (HBlock target in sw.Targets) Add(target);
                    break;
            }
        }
        return counts;
    }

    private static HashSet<HVar> CollectNonNullAllocLocals(HBlock block)
    {
        var nonNull = new HashSet<HVar>();
        int limit = block.Statements.Count - 1;
        for (int i = 0; i < limit; i++)
        {
            HStmt stmt = block.Statements[i];
            if (stmt is HAssign { Target: HLocal dst, Value: var value })
            {
                if (value is HTypeExpr { Op: HTypeOp.Allocate } && !dst.Variable.AddressTaken)
                    nonNull.Add(dst.Variable);
                else if (value is HLocal src && nonNull.Contains(src.Variable) && !dst.Variable.AddressTaken)
                    nonNull.Add(dst.Variable);
                else
                    nonNull.Remove(dst.Variable);
            }
            else
            {
                // If an address is taken of any non-null local, stop trusting it.
                if (nonNull.Count != 0)
                {
                    FinallyFolding.Visit(stmt, e =>
                    {
                        if (e is HAddressOf { Target: HLocal local })
                            nonNull.Remove(local.Variable);
                    });
                }
            }
        }
        return nonNull;
    }

    private static bool TryClassifyNullCheck(HExpr condition, HashSet<HVar> nonNull, out bool throwsWhenTrue)
    {
        throwsWhenTrue = false;
        HExpr current = condition;
        bool negate = false;

        for (int depth = 0; depth < 6; depth++)
        {
            if (current is HUnary { Op: HUnaryOp.LogicalNot } not)
            {
                negate = !negate;
                current = not.Operand;
                continue;
            }
            if (current is HConv { Kind: HConvKind.I4 or HConvKind.U4 or HConvKind.I8 or HConvKind.U8 or HConvKind.I or HConvKind.U } conv)
            {
                current = conv.Operand;
                continue;
            }
            break;
        }

        if (current is HCompare { Op: HCompareOp.Eq or HCompareOp.Ne } cmp)
        {
            HExpr? checkedExpr = IsNullOrZero(cmp.Right) ? cmp.Left
                : IsNullOrZero(cmp.Left) ? cmp.Right
                : null;
            if (checkedExpr == null) return false;
            checkedExpr = UnwrapIdentityConv(checkedExpr);
            if (checkedExpr is not HLocal local || !nonNull.Contains(local.Variable))
                return false;
            bool isEq = cmp.Op == HCompareOp.Eq;
            throwsWhenTrue = negate ? !isEq : isEq;
            return true;
        }

        if (current is HLocal truthy && nonNull.Contains(truthy.Variable))
        {
            // Non-null object is truthy: if (obj) cont else throw;
            throwsWhenTrue = negate;
            return true;
        }

        return false;
    }

    private static HExpr UnwrapIdentityConv(HExpr expr)
    {
        HExpr current = expr;
        for (int i = 0; i < 4; i++)
        {
            if (current is HConv { Kind: HConvKind.I8 or HConvKind.U8 or HConvKind.I or HConvKind.U } conv)
                current = conv.Operand;
            else
                break;
        }
        return current;
    }

    private static bool IsNullOrZero(HExpr expr) => expr switch
    {
        HConst { Value: null } => true,
        HConst { Value: int i } => i == 0,
        HConst { Value: uint u } => u == 0,
        HConst { Value: long l } => l == 0,
        HConst { Value: ulong ul } => ul == 0,
        _ => false,
    };

    private static bool IsPureNullRefThrowBlock(HBlock block, HBlock entry, HashSet<HBlock> protectedEntries)
    {
        if (ReferenceEquals(block, entry) || protectedEntries.Contains(block))
            return false;

        if (block.Statements.Count == 1)
            return IsNewNullRefThrow(block.Statements[0]);

        if (block.Statements.Count == 2 &&
            block.Statements[0] is HAssign { Target: HLocal exLocal, Value: HNewObject exNew } &&
            IsNullRefCtor(exNew) &&
            block.Statements[1] is HThrow { Exception: HLocal thrownLocal } &&
            ReferenceEquals(exLocal.Variable, thrownLocal.Variable))
            return true;

        return false;
    }

    private static bool IsNewNullRefThrow(HStmt stmt) =>
        stmt is HThrow { Exception: HNewObject created } && IsNullRefCtor(created);

    private static bool IsNullRefCtor(HNewObject created) =>
        created.Arguments.Length == 0 &&
        created.Constructor.DeclaringType.FullName == "System.NullReferenceException";
}

using Rewind.Analysis.Arm64;
using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{


    // A guard may be separated from a readonly lookup by several blocks or by joins inside its
    // successful arm. The arm's unique entrance proves the edge, not just the guard block, dominates.
    private long? DominatingTableBound(Block block, Node index, Node compared, Cfg cfg)
    {
        if (_fn.TryRegions.Count != 0 || !_fn.Blocks.Contains(block) || !cfg.IsReachable(block)) return null;
        bool SameIndex(Node value)
        {
            value = Resolve(value);
            for (int strip = 0; strip < 4; strip++)
            {
                if (SameValue(value, compared) || SameValue(value, index)) return true;
                if (value.Op != Op.ZExt || value.In.Length != 1) break;
                value = Resolve(value.In[0]);
            }
            return false;
        }
        long? found = null;
        foreach (Block guard in cfg.ReversePostOrder)
        {
            if (guard.Scope != -1 || ReferenceEquals(guard, block) || !cfg.Dominates(guard, block) ||
                guard.Terminator is not { Op: Op.Branch, In.Length: 1 } branch ||
                guard.Succs.Count != 2 || ReferenceEquals(guard.Succs[0], guard.Succs[1])) continue;
            Node condition = Resolve(branch.In[0]);
            if (condition.In.Length != 2) continue;
            for (int side = 0; side < 2; side++)
            {
                Block arm = guard.Succs[side];
                if (arm.Preds.Count != 1 || !ReferenceEquals(arm.Preds[0], guard) ||
                    !cfg.Dominates(arm, block)) continue;
                bool taken = side == 0;
                Node left = Resolve(condition.In[0]), right = Resolve(condition.In[1]);
                ulong? limit = condition.Op switch
                {
                    Op.CmpLtU when !taken && left.IsConst && SameIndex(right) => left.UImm,
                    Op.CmpLtU when taken && right.IsConst && right.UImm > 0 && SameIndex(left) => right.UImm - 1,
                    Op.CmpLeU when taken && right.IsConst && SameIndex(left) => right.UImm,
                    Op.CmpLeU when !taken && left.IsConst && left.UImm > 0 && SameIndex(right) => left.UImm - 1,
                    _ => null,
                };
                if (limit is < MaxTableEntries && (found == null || limit.Value < (ulong)found.Value))
                    found = (long)limit.Value;
            }
        }
        return found;
    }
    internal static long? InductionTableBound(Function fn, Block use, Node index)
    {
        if (fn.TryRegions.Count != 0 || index is not { Op: Op.Phi, Type: VT.I64, In.Length: 2, Block: {} head } ||
            !head.Phis.Contains(index) || head.Preds.Count != 2) return null;
        var cfg = new Cfg(fn);
        if (!cfg.Dominates(head, use)) return null;
        for (int back = 0; back < 2; back++)
        {
            Block tail = head.Preds[back]; Node next = index.In[back];
            if (!index.In[1-back].IsConstValue(0) || tail == head || !cfg.Dominates(head, tail) ||
                next is not { Op: Op.Add, Type: VT.I64, In.Length: 2 } || next.Block != tail ||
                !(next.In[0] == index && next.In[1].IsConstValue(1) || next.In[1] == index && next.In[0].IsConstValue(1)) ||
                tail.Succs.Count != 2 || tail.Succs[0] != head || tail.Succs[1] == head ||
                tail.Terminator is not { Op: Op.Branch, In.Length: 1 } branch ||
                branch.In[0] is not { Op: Op.CmpNe, In.Length: 2 } cmp) continue;
            Node? end = cmp.In[0] == next && cmp.In[1].IsConst ? cmp.In[1] : cmp.In[1] == next && cmp.In[0].IsConst ? cmp.In[0] : null;
            if (end is { Type: VT.I64 } && end.Imm is > 0 and <= MaxTableEntries) return end.Imm - 1;
            // Also match pre-increment loop exits comparing index (or Trunc(index)) against the final valid index.
            static bool MatchesIndex(Node candidate, Node phi) =>
                ReferenceEquals(candidate, phi) ||
                candidate is { Op: Op.Trunc, Type: VT.I32, In.Length: 1 } && ReferenceEquals(candidate.In[0], phi);
            Node? lastConst = MatchesIndex(cmp.In[0], index) && cmp.In[1].IsConst ? cmp.In[1]
                : MatchesIndex(cmp.In[1], index) && cmp.In[0].IsConst ? cmp.In[0] : null;
            if (lastConst is { Type: VT.I32 or VT.I64 } && lastConst.Imm is >= 0 and < MaxTableEntries)
                return lastConst.Imm;
        }
        return null;
    }

}

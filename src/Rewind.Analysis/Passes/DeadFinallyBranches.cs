using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Passes;

/// <summary>
/// Eliminates unreachable branch arms when a small constant-valued <see cref="Op.Phi"/>
/// (commonly a compiler-generated <c>finally</c> exit-state variable such as <c>{0, 3}</c>)
/// is tested by chained equality/inequality guards along single-predecessor arms.
///
/// Soundness: a narrowed set is propagated to a successor ONLY when that successor has a single
/// predecessor (no loop headers or multi-entry joins are narrowed), and try-entry / handler-gate
/// edges are never modified.
/// </summary>
public static class DeadFinallyBranches
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_DEAD_FINALLY_BRANCHES") != null;

    private const int MaxSetSize = 8;

    public static bool Run(Function fn)
    {
        if (Disabled || fn.Blocks.Count < 3) return false;

        // 1. Collect integer Phis whose incoming values (ignoring self-loops) form a small constant set.
        var phiSets = new Dictionary<Node, HashSet<long>>();
        var handlerBlocks = new HashSet<Block>();
        foreach (var (gate, _) in fn.TryGates())
        {
            handlerBlocks.Add(gate);
            foreach (Block s in gate.Succs)
                handlerBlocks.Add(s);
        }

        foreach (Block b in fn.Blocks)
        {
            foreach (Node phi in b.Phis)
            {
                if (phi.Dead || phi.Type is not (VT.I1 or VT.I8 or VT.I16 or VT.I32 or VT.I64)) continue;
                if (phi.In.Length == 0 || phi.In.Length != b.Preds.Count) continue;
                var set = new HashSet<long>();
                bool ok = true;
                for (int i = 0; i < phi.In.Length; i++)
                {
                    Node input = phi.In[i];
                    if (ReferenceEquals(input, phi)) continue;
                    if (!TryConstInt(input, out long val)) { ok = false; break; }
                    set.Add(val);
                    if (set.Count > MaxSetSize) { ok = false; break; }
                }
                if (ok && set.Count > 0) phiSets[phi] = set;
            }
        }
        if (phiSets.Count == 0) return false;

        // 2. Walk forward along single-predecessor chains, narrowing sets at CmpEq/CmpNe branches.
        var deadEdges = new List<(Block From, Block DeadTo, Block LiveTo)>();
        var visited = new HashSet<Block>();
        var cfg = new Cfg(fn);

        void Walk(Block b, Dictionary<Node, HashSet<long>> known)
        {
            if (!visited.Add(b)) return;
            Node? term = b.Terminator;
            // Also guard against folding a branch inside a block that precedes a multi-exit Phi edge.
            if (term is { Op: Op.Branch, In.Length: 1 } &&
                b.Succs.Count == 2 &&
                !handlerBlocks.Contains(b) &&
                !Function.IsTryEntry(term.In[0]) &&
                !ReferenceEquals(b.Succs[0], b.Succs[1]) &&
                TryMatchEquality(term.In[0], phiSets, out Node? phi, out long targetConst, out bool isNe))
            {
                HashSet<long> cur = known.TryGetValue(phi!, out HashSet<long>? narrowed) ? narrowed : phiSets[phi!];
                bool hasConst = cur.Contains(targetConst);
                bool eqAlwaysTrue = cur.Count == 1 && hasConst;
                bool eqAlwaysFalse = !hasConst;

                bool branchAlwaysTrue = isNe ? eqAlwaysFalse : eqAlwaysTrue;
                bool branchAlwaysFalse = isNe ? eqAlwaysTrue : eqAlwaysFalse;

                Block trueArm = b.Succs[0];
                Block falseArm = b.Succs[1];

                if (branchAlwaysTrue && !handlerBlocks.Contains(falseArm))
                {
                    deadEdges.Add((b, falseArm, trueArm));
                    if (trueArm.Preds.Count == 1) Walk(trueArm, known);
                    return;
                }
                if (branchAlwaysFalse && !handlerBlocks.Contains(trueArm))
                {
                    deadEdges.Add((b, trueArm, falseArm));
                    if (falseArm.Preds.Count == 1) Walk(falseArm, known);
                    return;
                }

                // Both arms are still feasible; propagate narrowed sets ONLY to single-predecessor arms.
                if (trueArm.Preds.Count == 1 && cfg.Dominates(b, trueArm))
                {
                    var nextTrue = new Dictionary<Node, HashSet<long>>(known);
                    nextTrue[phi!] = isNe
                        ? cur.Where(v => v != targetConst).ToHashSet()
                        : [targetConst];
                    Walk(trueArm, nextTrue);
                }
                if (falseArm.Preds.Count == 1 && cfg.Dominates(b, falseArm))
                {
                    var nextFalse = new Dictionary<Node, HashSet<long>>(known);
                    nextFalse[phi!] = isNe
                        ? [targetConst]
                        : cur.Where(v => v != targetConst).ToHashSet();
                    Walk(falseArm, nextFalse);
                }
                return;
            }

            foreach (Block s in b.Succs)
            {
                if (s.Preds.Count == 1 && cfg.Dominates(b, s))
                    Walk(s, known);
            }
        }

        // Seed walks from every block whose branch directly tests a tracked constant Phi,
        // because phiSets[phi] holds globally wherever phi dominates the branch.
        foreach (Block b in fn.Blocks)
        {
            if (b.Terminator is { Op: Op.Branch, In.Length: 1 } term &&
                !handlerBlocks.Contains(b) &&
                !Function.IsTryEntry(term.In[0]) &&
                TryMatchEquality(term.In[0], phiSets, out _, out _, out _))
            {
                Walk(b, new Dictionary<Node, HashSet<long>>());
            }
        }
        if (deadEdges.Count == 0) return false;

        // 3. Fold the proved-dead edges into unconditional jumps and clean up Phi inputs.
        // Only apply when the branch's live/dead successors are not duplicated edges.
        var applied = new HashSet<Block>();
        foreach (var (from, deadTo, liveTo) in deadEdges)
        {
            if (!applied.Add(from)) continue;
            if (from.Terminator is not { Op: Op.Branch } term || from.Succs.Count != 2) continue;
            if (!ReferenceEquals(from.Succs[0], deadTo) && !ReferenceEquals(from.Succs[1], deadTo)) continue;
            if (ReferenceEquals(deadTo, liveTo)) continue;

            int edge = deadTo.Preds.IndexOf(from);
            if (edge >= 0 && deadTo.Preds.Count(p => ReferenceEquals(p, from)) == 1)
            {
                foreach (Node phi in deadTo.Phis)
                    if (phi.In.Length == deadTo.Preds.Count)
                        phi.In = phi.In.Where((_, i) => i != edge).ToArray();
                deadTo.Preds.RemoveAt(edge);
            }
            term.Op = Op.Jump;
            term.In = [];
            from.Succs.Clear();
            from.Succs.Add(liveTo);
        }

        // 4. Drop blocks that became unreachable (never drop entry or handler blocks).
        var reachable = new HashSet<Block>();
        var queue = new Queue<Block>();
        if (reachable.Add(fn.Entry)) queue.Enqueue(fn.Entry);
        foreach (Block h in handlerBlocks)
            if (reachable.Add(h)) queue.Enqueue(h);
        while (queue.Count > 0)
        {
            Block cur = queue.Dequeue();
            foreach (Block s in cur.Succs)
                if (reachable.Add(s)) queue.Enqueue(s);
        }

        if (reachable.Count < fn.Blocks.Count)
        {
            foreach (Block b in fn.Blocks)
            {
                if (!reachable.Contains(b)) continue;
                for (int i = b.Preds.Count - 1; i >= 0; i--)
                {
                    if (reachable.Contains(b.Preds[i])) continue;
                    foreach (Node phi in b.Phis)
                        if (phi.In.Length == b.Preds.Count)
                            phi.In = phi.In.Where((_, j) => j != i).ToArray();
                    b.Preds.RemoveAt(i);
                }
            }
            fn.Blocks.RemoveAll(b => !reachable.Contains(b));
            for (int i = 0; i < fn.Blocks.Count; i++) fn.Blocks[i].Id = i;
        }

        // Simplify any single-predecessor Phis left behind.
        var forwarded = new Dictionary<Node, Node>();
        foreach (Block b in fn.Blocks)
        {
            if (b.Preds.Count != 1) continue;
            foreach (Node phi in b.Phis)
            {
                if (phi.In.Length == 1 && !ReferenceEquals(phi.In[0], phi))
                {
                    forwarded[phi] = phi.In[0];
                    phi.Dead = true;
                }
            }
            b.Phis.RemoveAll(p => p.Dead);
        }
        if (forwarded.Count != 0)
        {
            Node Final(Node n)
            {
                for (int g = 0; g < 64 && forwarded.TryGetValue(n, out Node? next); g++) n = next;
                return n;
            }
            foreach (Block b in fn.Blocks)
            {
                foreach (Node n in b.Phis)
                    for (int i = 0; i < n.In.Length; i++) n.In[i] = Final(n.In[i]);
                foreach (Node n in b.Nodes)
                    for (int i = 0; i < n.In.Length; i++) n.In[i] = Final(n.In[i]);
            }
        }

        return true;
    }

    private static bool TryConstInt(Node n, out long value)
    {
        for (int depth = 0; depth < 4; depth++)
        {
            if (n.Op == Op.Const && n.Type is VT.I1 or VT.I8 or VT.I16 or VT.I32 or VT.I64)
            {
                value = n.Type switch
                {
                    VT.I1 => n.Imm & 1,
                    VT.I8 => (sbyte)n.Imm,
                    VT.I16 => (short)n.Imm,
                    VT.I32 => (int)n.Imm,
                    _ => n.Imm,
                };
                return true;
            }
            if (n.Op is Op.ZExt or Op.SExt or Op.Trunc && n.In.Length == 1)
            {
                n = n.In[0];
                continue;
            }
            break;
        }
        value = 0;
        return false;
    }

    private static bool TryMatchEquality(Node cond, Dictionary<Node, HashSet<long>> phiSets,
        out Node? phi, out long constant, out bool isNe)
    {
        phi = null;
        constant = 0;
        isNe = false;
        if (cond.Op is not (Op.CmpEq or Op.CmpNe) || cond.In.Length != 2) return false;
        isNe = cond.Op == Op.CmpNe;
        Node a = cond.In[0], b = cond.In[1];
        if (!TryConstInt(b, out constant))
        {
            if (!TryConstInt(a, out constant)) return false;
            (a, b) = (b, a);
        }
        // Unwrap widening conversions that preserve the integer value.
        for (int depth = 0; depth < 4 && a.Op is Op.ZExt or Op.SExt && a.In.Length == 1; depth++)
            a = a.In[0];
        if (phiSets.ContainsKey(a))
        {
            phi = a;
            return true;
        }
        return false;
    }
}

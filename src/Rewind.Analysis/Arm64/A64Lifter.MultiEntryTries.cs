using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Arm64;

public sealed partial class A64Lifter
{
    private static readonly bool NoMultiEntryTries = Environment.GetEnvironmentVariable("REWIND_NO_MULTI_ENTRY_TRIES") != null;

    /// <summary>Synthetic dispatch block at the head of a multi-entry try region.</summary>
    private readonly Dictionary<Block, int> _entryDispatches = [];
    /// <summary>Edge trampoline block writing the entry index before jumping to the region's gate.</summary>
    private readonly Dictionary<Block, (int Region, int Entry)> _entryStores = [];

    private static long EntryStateOffset(int region) => -0x2000000L - 0x1000L * region;

    /// <summary>
    /// When the compiler jump-threads an outer branch directly into an inner try (common in async MoveNext
    /// state machines), the inner region's single dominator sits above outer-try calls, so walking backwards
    /// swallows those outer calls and later fails with "a protected call outside its try region".
    ///
    /// Carve out only the blocks that cannot reach any outer/disjoint region's protected calls before
    /// reaching this region's own calls. If that leaves multiple entry blocks in the same enclosing scope,
    /// introduce a private entry-index slot, one tiny trampoline per outside entry edge, and a single
    /// dispatch block as the region's unique dominated entry.
    /// </summary>
    private bool ResolveMultiEntryRegion(
        int region,
        ref Block entry,
        ref HashSet<Block> body,
        int outer,
        HashSet<Block> ownMust,
        HashSet<Block>[] requiredCalls,
        Dictionary<Block, HashSet<int>> callRegions,
        Dictionary<Block, int> handlerOf,
        HashSet<Block> dropped,
        List<(int Region, Block Entry, HashSet<Block> Body)> found,
        List<(int Region, Block Entry, HashSet<Block> Body)> made,
        bool forceTrim = false)
    {
        if (NoMultiEntryTries || ownMust.Count == 0) return false;

        // Collect calls inside `body` owned by a region that is NOT nested inside `region`.
        var forbidden = new HashSet<Block>();
        foreach (Block b in body)
        {
            if (!callRegions.TryGetValue(b, out HashSet<int>? regions)) continue;
            foreach (int r in regions)
            {
                if (r < 0 || r == region) continue;
                bool ancestor = IsAncestorRegion(outer, r);
                bool contained = !ancestor && requiredCalls[r].IsSubsetOf(body);
                if (ancestor || !contained) forbidden.Add(b);
            }
        }
        if (forbidden.Count == 0 && !forceTrim) return false;

        // Close backward inside `body` (stopping at `ownMust`) so any branch block that can reach a
        // forbidden outer call (whether inside `body` or directly outside in an enclosing scope) stays
        // in the outer scope instead of being dragged into this inner try.
        HashSet<Block> origBody = body;
        var bad = new HashSet<Block>(forbidden);
        var back = new Stack<Block>(forbidden);
        foreach (Block b in origBody)
        {
            if (ownMust.Contains(b) || bad.Contains(b)) continue;
            if (b.Succs.Any(s => !dropped.Contains(s) && !origBody.Contains(s) &&
                callRegions.TryGetValue(s, out var rs) && rs.Any(r => r >= 0 && r != region && IsAncestorRegion(outer, r))))
            {
                bad.Add(b);
                back.Push(b);
            }
        }
        while (back.Count > 0)
        {
            Block b = back.Pop();
            foreach (Block p in b.Preds)
                if (origBody.Contains(p) && !ownMust.Contains(p) && bad.Add(p))
                    back.Push(p);
        }

        // Every required call of this region must survive outside `bad`.
        if (!ownMust.IsSubsetOf(origBody.Except(bad))) return false;
        var trimmed = new HashSet<Block>(origBody);
        trimmed.ExceptWith(bad);

        // Drop blocks in `trimmed` that cannot reach any `ownMust` block while staying inside `trimmed`.
        var canReachMust = new HashSet<Block>(ownMust);
        var rw = new Stack<Block>(ownMust);
        while (rw.Count > 0)
        {
            Block b = rw.Pop();
            foreach (Block p in b.Preds)
                if (trimmed.Contains(p) && canReachMust.Add(p))
                    rw.Push(p);
        }
        trimmed = canReachMust;
        if (trimmed.Count == 0 || trimmed.Any(b => b.Scope != outer)) return false;

        bool IsNestedHandler(Block p) => !NoNestedHandlerEntries && handlerOf.TryGetValue(p, out int u) && u != region &&
            requiredCalls[u].Count > 0 && requiredCalls[u].IsSubsetOf(trimmed) &&
            found.Any(f => f.Region == u && f.Body.IsSubsetOf(origBody));

        var entries = new List<Block>();
        foreach (Block b in trimmed.OrderBy(b => b.Start))
            if (b.Preds.Any(p => !trimmed.Contains(p) && !dropped.Contains(p) && !IsNestedHandler(p)))
                entries.Add(b);

        if (entries.Count == 0 || entries.Count > 64) return false;
        if (entries.Count == 1)
        {
            entry = entries[0];
            body = trimmed;
            return true;
        }

        // All outside predecessors of every entry must sit in the exact same enclosing scope, and none
        // of the entry blocks may already serve as another carved region's entry.
        foreach (Block e in entries)
        {
            if (made.Any(m => ReferenceEquals(m.Entry, e))) return false;
            foreach (Block p in e.Preds)
            {
                if (trimmed.Contains(p) || dropped.Contains(p) || IsNestedHandler(p)) continue;
                if (p.Scope != outer) return false;
            }
        }

        var dispatch = new Block { Id = _fn.Blocks.Count, Start = entries[0].Start, End = entries[0].Start, Scope = outer };
        _fn.Blocks.Add(dispatch);
        _entryDispatches[dispatch] = region;

        for (int k = 0; k < entries.Count; k++)
        {
            Block e = entries[k];
            var outside = e.Preds.Where(p => !trimmed.Contains(p) && !dropped.Contains(p) && !IsNestedHandler(p)).Distinct().ToList();
            var tramp = new Block { Id = _fn.Blocks.Count, Start = e.Start, End = e.Start, Scope = outer };
            _fn.Blocks.Add(tramp);
            _entryStores[tramp] = (region, k);
            foreach (Block p in outside)
                for (int i = 0; i < p.Succs.Count; i++)
                    if (ReferenceEquals(p.Succs[i], e))
                    {
                        p.Succs[i] = tramp;
                        tramp.Preds.Add(p);
                    }
            e.Preds.RemoveAll(outside.Contains);
            tramp.Succs.Add(dispatch);
            dispatch.Preds.Add(tramp);
            dispatch.Succs.Add(e);
            e.Preds.Add(dispatch);
        }

        trimmed.Add(dispatch);
        entry = dispatch;
        body = trimmed;
        return true;
    }

    private bool IsAncestorRegion(int outerScope, int candidateRegion)
    {
        for (int s = outerScope, guard = 0; s >= 0 && guard < 64; guard++)
        {
            int r = s >> 1;
            if (r == candidateRegion) return (s & 1) == 0;
            if (r >= _fn.TryRegions.Count) return false;
            s = _fn.TryRegions[r].Outer;
        }
        return false;
    }

    private void LiftEntryStore(Block block, (int Region, int Entry) info)
    {
        _b.CurrentAddr = block.Start;
        _b.Store(_b.Add(Var(VarSp), C(VT.I64, EntryStateOffset(info.Region))), C(VT.I32, info.Entry));
        _b.Raw(Op.Jump, VT.None);
    }

    private void LiftEntryDispatch(Block block, int region)
    {
        _b.CurrentAddr = block.Start;
        Node which = _b.Load(_b.Add(Var(VarSp), C(VT.I64, EntryStateOffset(region))), VT.I32);
        Node sw = _b.Raw(Op.Switch, VT.None, which);
        sw.Aux = new List<Block>(block.Succs);
    }
}

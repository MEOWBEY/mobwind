using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    private int _interfaceBridgeBudget;

    // Separate one metadata search from other searches which share its exit. This preparation
    // preserves every instruction and phi value; it does not itself accept or erase a lookup.
    private bool PrepareInterfaceSearch(Block slow, Node call, Node result, Node idiom)
    {
        if (_interfaceBridgeBudget == 0 || _fn.Blocks.Count > 2048 ||
            idiom.Aux is not TypeSig { Definition.IsInterface: true } ||
            slow.Terminator?.Op != Op.Jump || slow.Succs.Count != 1) return false;
        int scope = slow.Scope;
        // Once the runtime helper has its exact metadata meaning, a shared slow block can
        // be separated along its original incoming edges. Each copy executes the same lookup
        // once after the same predecessor effects, with that edge's original object/arguments.
        if (ReferenceEquals(call, result) && call.Op == Op.Idiom && slow.Preds.Count > 1 &&
            CloneInterfaceBridge(slow, call)) return true;
        Block join = slow.Succs[0];
        int incoming = join.Preds.IndexOf(slow);
        if (join.Scope != scope || incoming < 0 || join.Preds.Distinct().Count() != join.Preds.Count ||
            !join.Phis.Any(phi => phi.In.Length == join.Preds.Count &&
                ReferenceEquals(Resolve(phi.In[incoming]), result))) return false;
        Cfg cfg = _initializationCfg ??= new Cfg(_fn);
        Block? start = cfg.ImmediateDominator(slow);
        for (int depth = 0; start != null && depth < 12; depth++, start = cfg.ImmediateDominator(start))
        {
            if (ReferenceEquals(start, join) || start.Scope != scope ||
                !InterfaceCountGuard(start, idiom.In[0])) continue;
            var region = new HashSet<Block>();
            var work = new Stack<Block>(start.Succs);
            bool valid = true;
            while (work.TryPop(out Block? block))
            {
                if (ReferenceEquals(block, join) || !region.Add(block)) continue;
                if (ReferenceEquals(block, start) || region.Count > 24 || block.Scope != scope ||
                    block.Terminator?.Op is not (Op.Jump or Op.Branch) ||
                    block.Nodes.Any(node => !node.Dead &&
                        (node.Op is Op.Store or Op.Return or Op.TailCall or Op.Switch or Op.Unreachable ||
                         node.Op == Op.Call && !ReferenceEquals(node, call) ||
                         node.Op == Op.Idiom && node.Imm == (long)IdiomKind.TryEntry)))
                { valid = false; break; }
                foreach (Block next in block.Succs) work.Push(next);
            }
            if (!valid || !region.Contains(slow)) continue;
            Block? shared = region.FirstOrDefault(block => block.Preds.Any(pred =>
                !region.Contains(pred) && !ReferenceEquals(pred, start)));
            if (shared != null)
            {
                // A shared straight-line bridge is duplicated on its existing incoming edges.
                // Loads stay after the same predecessor effects and execute exactly once.
                if (shared.Succs.Count == 1 && ReferenceEquals(shared.Succs[0], join) && CloneInterfaceBridge(shared))
                    return true;
                continue;
            }
            int[] take = Enumerable.Range(0, join.Preds.Count).Where(index =>
                region.Contains(join.Preds[index]) || ReferenceEquals(join.Preds[index], start)).ToArray();
            if (take.Length < 2 || take.Length == join.Preds.Count || !take.Contains(incoming) ||
                take.Any(index => join.Preds[index].Succs.Count(next => ReferenceEquals(next, join)) != 1) ||
                join.Phis.Any(phi => phi.Dead || phi.Op != Op.Phi || phi.Aux != null ||
                    phi.In.Length != join.Preds.Count || phi.In.Any(value => value.Type != phi.Type))) continue;
            int[] keep = Enumerable.Range(0, join.Preds.Count).Except(take).ToArray();
            Block partition = new() { Start = join.Start, End = join.Start, Scope = join.Scope };
            foreach (int index in take) partition.Preds.Add(join.Preds[index]);
            partition.Succs.Add(join);
            foreach (Node phi in join.Phis)
            {
                Node part = _fn.NewNode(Op.Phi, phi.Type, partition, take.Select(index => phi.In[index]).ToArray());
                part.Imm = phi.Imm;
                partition.Phis.Add(part);
                phi.In = keep.Select(index => phi.In[index]).Append(part).ToArray();
            }
            partition.Nodes.Add(_fn.NewNode(Op.Jump, VT.None, partition));
            foreach (Block predecessor in partition.Preds)
                predecessor.Succs[predecessor.Succs.IndexOf(join)] = partition;
            Block[] survivors = keep.Select(index => join.Preds[index]).ToArray();
            join.Preds.Clear();
            join.Preds.AddRange(survivors);
            join.Preds.Add(partition);
            _fn.Blocks.Add(partition);
            ReindexInterfaceBlocks();
            _interfaceBridgeBudget--;
            return true;
        }
        return false;
    }

    private bool InterfaceCountGuard(Block block, Node obj)
    {
        if (block.Terminator is not { Op: Op.Branch, In.Length: 1 } branch ||
            block.Succs.Count != 2 || ReferenceEquals(block.Succs[0], block.Succs[1])) return false;
        Node test = Resolve(branch.In[0]);
        if (test.Op is not (Op.CmpEq or Op.CmpNe) || test.In.Length != 2) return false;
        Node value;
        if (test.In[0].IsConstValue(0)) value = Resolve(test.In[1]);
        else if (test.In[1].IsConstValue(0)) value = Resolve(test.In[0]);
        else return false;
        for (int depth = 0; value.Op is Op.ZExt or Op.SExt or Op.Trunc; depth++)
        {
            if (depth == 8 || value.In.Length != 1 || value.Type.Bits() < 16 ||
                value.In[0].Type.Bits() < 16) return false;
            value = Resolve(value.In[0]);
        }
        if (value is not { Op: Op.Load, Type: VT.I16, In.Length: 1 } ||
            !OrdinaryTableRead(value) || Resolve(value.In[0]) is not { Op: Op.Add, In.Length: 2 } address ||
            !InvariantInteger(address.In[1], out ulong offset) ||
            offset != (ulong)program.Klass.InterfaceOffsetsCount ||
            Resolve(address.In[0]) is not { Op: Op.Load, Type: VT.I64, In.Length: 1 } klass ||
            !OrdinaryMetadataSlotRead(klass)) return false;
        return ReferenceEquals(Resolve(klass.In[0]), Resolve(obj));
    }

    private bool CloneInterfaceBridge(Block original, Node? lookup = null)
    {
        if (_interfaceBridgeBudget < original.Preds.Count || _result.Casts.Count != 0 ||
            _result.CheckedArithmetic.Count != 0 ||
            _fn.TryRegions.Any(region => region.Funclet == original.Start) ||
            original.Preds.Count is < 2 or > 4 || original.Phis.Count > 64 ||
            original.Nodes.Count is < 1 or > 24 || original.Terminator?.Op != Op.Jump ||
            original.Succs.Count != 1 || original.Preds.Distinct().Count() != original.Preds.Count ||
            original.Preds.Any(pred => pred.Scope != original.Scope || ReferenceEquals(pred, original) ||
                pred.Succs.Count(next => ReferenceEquals(next, original)) != 1)) return false;
        if (lookup != null && (lookup is not { Op: Op.Idiom, Type: VT.I64, In.Length: 3,
                Imm: (long)IdiomKind.InterfaceEntry, Aux: TypeSig { Definition.IsInterface: true } } ||
            !ReferenceEquals(lookup.Block, original) || !original.Nodes.Contains(lookup) ||
            !Resolve(lookup.In[2]).IsConst || Resolve(lookup.In[2]).UImm > ushort.MaxValue)) return false;
        if (_result.CopyInitializations.Keys.Any(node => ReferenceEquals(node.Block, original))) return false;
        Block successor = original.Succs[0];
        int edge = successor.Preds.IndexOf(original);
        if (ReferenceEquals(successor, original) || successor.Scope != original.Scope || edge < 0 ||
            successor.Phis.Any(phi => phi.In.Length != successor.Preds.Count) ||
            original.Phis.Any(phi => phi.Dead || phi.Op != Op.Phi || phi.Aux != null ||
                phi.In.Length != original.Preds.Count || phi.In.Any(input => input.Type != phi.Type))) return false;
        var definitions = original.Phis.Concat(original.Nodes).ToHashSet();
        foreach (Node node in original.Nodes)
        {
            if (node.Dead || node.Aux != null && !ReferenceEquals(node, lookup)) return false;
            if (ReferenceEquals(node, lookup)) continue;
            if (node.Op == Op.Load)
            {
                if (!OrdinaryTableRead(node)) return false;
            }
            else if (node.Op is not (Op.Const or Op.Add or Op.Sub or Op.Mul or Op.And or Op.Or or Op.Xor or
                Op.Shl or Op.ShrS or Op.ShrU or Op.Trunc or Op.ZExt or Op.SExt or Op.Jump)) return false;
        }
        if (original.Phis.Any(phi => phi.In.Any(input => definitions.Contains(Resolve(input))))) return false;
        // No original definition may escape except through this exact outgoing phi edge.
        foreach (Block block in _fn.Blocks)
        {
            if (ReferenceEquals(block, original)) continue;
            foreach (Node node in block.Nodes)
                if (!node.Dead && node.In.Any(input => definitions.Contains(Resolve(input)))) return false;
            foreach (Node phi in block.Phis)
            for (int index = 0; index < phi.In.Length; index++)
                if (!phi.Dead && definitions.Contains(Resolve(phi.In[index])) &&
                    (!ReferenceEquals(block, successor) || index != edge)) return false;
        }
        // Validate dependency order before creating any nodes or changing an edge.
        var available = original.Phis.ToHashSet();
        foreach (Node node in original.Nodes)
        {
            if (node.In.Any(input => definitions.Contains(Resolve(input)) && !available.Contains(Resolve(input)))) return false;
            available.Add(node);
        }
        var copies = new List<Block>();
        var maps = new List<Dictionary<Node, Node>>();
        for (int index = 0; index < original.Preds.Count; index++)
        {
            Block copy = new() { Start = original.Start, End = original.End, Scope = original.Scope };
            copy.Preds.Add(original.Preds[index]);
            copy.Succs.Add(successor);
            var map = original.Phis.ToDictionary(phi => phi, phi => Resolve(phi.In[index]));
            foreach (Node node in original.Nodes)
            {
                Node duplicate = _fn.NewNode(node.Op, node.Type, copy,
                    node.In.Select(input => map.GetValueOrDefault(Resolve(input), Resolve(input))).ToArray());
                duplicate.Imm = node.Imm;
                duplicate.Addr = node.Addr;
                // The only admitted Aux is this immutable, exact interface declaration.
                duplicate.Aux = node.Aux;
                copy.Nodes.Add(duplicate);
                map[node] = duplicate;
            }
            copies.Add(copy);
            maps.Add(map);
        }
        foreach (Node phi in successor.Phis)
        {
            Node source = Resolve(phi.In[edge]);
            phi.In = phi.In.Take(edge).Concat(maps.Select(map => map.GetValueOrDefault(source, source)))
                .Concat(phi.In.Skip(edge + 1)).ToArray();
        }
        successor.Preds.RemoveAt(edge);
        successor.Preds.InsertRange(edge, copies);
        foreach (Block copy in copies)
        {
            Block predecessor = copy.Preds[0];
            predecessor.Succs[predecessor.Succs.IndexOf(original)] = copy;
        }
        foreach (Node node in definitions) node.Dead = true;
        _fn.Blocks.Remove(original);
        _fn.Blocks.AddRange(copies);
        _interfaceBridgeBudget -= copies.Count;
        ReindexInterfaceBlocks();
        return true;
    }

    private bool InterfaceRegionValues(Block start, Block join, Node entry, Node idiom,
        HashSet<Node> removed, List<int> incoming, out Dictionary<Node, Node> values)
    {
        values = [];
        PhiUseProof proof = PhiProof().Value;
        if (!AvailableBefore(Resolve(idiom.In[0]), start, start.Nodes.Count - 1, proof) ||
            !AvailableBefore(Resolve(idiom.In[2]), start, start.Nodes.Count - 1, proof)) return false;
        bool named = idiom.Aux is TypeSig { Definition.IsInterface: true };
        if (!named && !AvailableBefore(Resolve(idiom.In[1]), start, start.Nodes.Count - 1, proof)) return false;
        foreach (Node phi in join.Phis)
        {
            if (phi.Dead || phi.In.Length != join.Preds.Count || phi.In.Any(input => input.Type != phi.Type)) return false;
            if (ReferenceEquals(phi, entry)) { values[phi] = idiom; continue; }
            Node? common = null;
            foreach (int index in incoming)
            {
                Node value = Resolve(phi.In[index]);
                if (removed.Contains(value) || common != null &&
                    !ReferenceEquals(common, value) &&
                    !(common.IsConst && value.IsConst && common.Type == value.Type && common.Imm == value.Imm &&
                      ReferenceEquals(common.Aux, value.Aux))) return false;
                common ??= value;
            }
            if (common == null || !AvailableBefore(common, start, start.Nodes.Count - 1, proof)) return false;
            values[phi] = common;
        }
        // The exact interface declaration in Aux is the metadata operand of this idiom. Do not
        // leave a dependency on a scratch-register value defined in the removed native search.
        if (named) idiom.In[1] = _fn.NewNode(Op.Const, VT.I64, null);
        return true;
    }

    private void ReindexInterfaceBlocks()
    {
        for (int index = 0; index < _fn.Blocks.Count; index++) _fn.Blocks[index].Id = index;
        _initializationCfg = null;
    }
}

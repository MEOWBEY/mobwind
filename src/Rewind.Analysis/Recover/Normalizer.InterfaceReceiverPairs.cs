using Rewind.Analysis.Abi;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    // A slow runtime lookup can park an FP argument in a private stack slot. The first pass
    // correctly refuses to erase its store. Retry the same full proof only after promotion has
    // actually removed the spill; no remaining memory effect gets a new exception here.
    internal bool CompleteDeferredInterfaceSearches(Function fn, NormalizeResult normalization)
    {
        if (fn.TryRegions.Count != 0 || !fn.Blocks.Any(block => block.Nodes.Any(node =>
            !node.Dead && node is { Op: Op.Idiom, Imm: (long)IdiomKind.InterfaceEntry,
                Aux: TypeSig { Definition.IsInterface: true } }))) return false;
        _fn = fn;
        _result = normalization;
        _b = new IrBuilder(fn);
        _replace.Clear();
        _initializationCfg = null;
        bool changed = false;
        for (int round = 0; round < 4 && CollapseInterfaceLookups(); round++)
        {
            changed = true;
            ApplyReplacements();
            Cleanup(fn);
        }
        return changed;
    }

    // Two searches can join both their entries and their different receivers. A common interface
    // name alone cannot move an implementation between objects: prove every correlated phi edge,
    // including the original bounded fast search, before trimming that call's physical inputs.
    private bool MergeInterfaceEntryReceivers()
    {
        if (_fn.Blocks.Count > 2048 || _result.CheckedArithmetic.Count != 0) return false;
        bool changed = false, replaced = false;
        var cfg = new Cfg(_fn);
        foreach (Node call in _fn.Blocks.SelectMany(block => block.Nodes).ToArray())
        {
            if (call.Dead || call.Op is not (Op.Call or Op.TailCall) ||
                call.Aux is not CallInfo { Indirect: true, Intrinsic: null } info ||
                info.Slots.Count != call.In.Length || call.In.Length == 0 ||
                info.Slots.Distinct().Count() != info.Slots.Count || info.Slots[0].Kind != ArgSlotKind.Target ||
                info.Slots.Count(s => s.Kind == ArgSlotKind.Target) != 1 ||
                !InterfacePointerRead(Resolve(call.In[0])) ||
                Resolve(Resolve(call.In[0]).In[0]) is not { Op: Op.Phi, Type: VT.I64, Block: { } join } entry ||
                entry.Aux != null || !join.Phis.Contains(entry) ||
                IntArg(call, 0) is not { } rawObject ||
                Resolve(rawObject) is not { Type: VT.I64 } obj ||
                join.Preds.Count is < 2 or > 16 || entry.In.Length != join.Preds.Count)
                continue;
            bool pairedObject = obj.Op == Op.Phi && ReferenceEquals(obj.Block, join) &&
                obj.Aux == null && join.Phis.Contains(obj) && obj.In.Length == join.Preds.Count;
            if (obj.Op == Op.Phi && ReferenceEquals(obj.Block, join) && !pairedObject) continue;
            if (!pairedObject && obj.Block is { } objBlock && (ReferenceEquals(objBlock, join) || !cfg.Dominates(objBlock, join))) continue;

            // A real, already named slow lookup nominates the interface/slot. Fast leaves still
            // have to prove their own original class, interface equality and bounded table walk.
            TypeSig? face = null;
            Node? slot = null;
            var pending = new Stack<Node>();
            var seen = new HashSet<Node>();
            bool valid = true;
            pending.Push(entry);
            while (pending.TryPop(out Node? raw))
            {
                Node node = Resolve(raw);
                if (!seen.Add(node)) continue;
                if (seen.Count > 256 || node.Dead) { valid = false; break; }
                if (node.Op == Op.Phi)
                {
                    foreach (Node input in node.In) pending.Push(input);
                    continue;
                }
                if (node is not { Op: Op.Idiom, In.Length: 3, Imm: (long)IdiomKind.InterfaceEntry,
                        Aux: TypeSig { Definition.IsInterface: true } type }) continue;
                Node selected = Resolve(node.In[2]);
                if (!selected.IsConst || selected.UImm > ushort.MaxValue ||
                    face != null && face.Key != type.Key || slot != null && slot.UImm != selected.UImm)
                { valid = false; break; }
                face ??= type;
                slot ??= selected;
            }
            if (!valid || face == null || slot == null ||
                !TryInterfaceInputContract(obj, face, slot, out InterfaceInputContract contract)) continue;
            HashSet<ArgSlot> required = ProgramAnalysis.SlotsFrom(contract.Abi, _fn.Regs).Slots!.ToHashSet();
            if (required.Any(s => info.Slots.Count(present => present == s) != 1)) continue;
            int hidden = info.Slots.IndexOf(InterfaceMethodSlot(contract.Abi));
            if (hidden < 0 || !InterfacePointerRead(Resolve(call.In[hidden]))) continue;
            Node address = Resolve(Resolve(call.In[hidden]).In[0]);
            if (address.Op != Op.Add || address.In.Length != 2 ||
                !(Resolve(address.In[0]).IsConstValue(8) && ReferenceEquals(Resolve(address.In[1]), entry) ||
                  Resolve(address.In[1]).IsConstValue(8) && ReferenceEquals(Resolve(address.In[0]), entry))) continue;

            int budget = 256;
            bool allEntries = true;
            var active = new HashSet<(Node, Node)>();
            bool SameWay(Node rawEntry, Node rawReceiver)
            {
                Node selected = Resolve(rawEntry), receiver = Resolve(rawReceiver);
                if (--budget < 0 || selected.Dead || receiver.Dead || selected.Type != VT.I64 ||
                    receiver.Type != VT.I64 || !active.Add((selected, receiver))) return false;
                try
                {
                    if (selected.Op == Op.Phi)
                    {
                        if (selected.Aux != null || selected.Block is not { } block || !block.Phis.Contains(selected) ||
                            selected.In.Length == 0 || selected.In.Length != block.Preds.Count) return false;
                        bool paired = receiver.Op == Op.Phi && ReferenceEquals(receiver.Block, block);
                        if (paired && (receiver.Aux != null || !block.Phis.Contains(receiver) ||
                            receiver.In.Length != selected.In.Length)) return false;
                        for (int edge = 0; edge < selected.In.Length; edge++)
                            if (!SameWay(selected.In[edge], paired ? receiver.In[edge] : receiver)) return false;
                        return true;
                    }
                    if (selected is { Op: Op.Idiom, In.Length: 3, Imm: (long)IdiomKind.InterfaceEntry,
                            Aux: TypeSig type })
                        return type.Key == face.Key && ReferenceEquals(Resolve(selected.In[0]), receiver) &&
                            Resolve(selected.In[2]).IsConstValue(contract.Slot);
                    if (!FastInterfaceEntry(selected, contract with { Object = receiver }, cfg)) return false;
                    allEntries = false;
                    return true;
                }
                finally { active.Remove((selected, receiver)); }
            }
            if (!SameWay(entry, obj)) continue;
            int[] keep = Enumerable.Range(0, call.In.Length).Where(index =>
                info.Slots[index].Kind is ArgSlotKind.Target or ArgSlotKind.CheckedReceiver ||
                required.Contains(info.Slots[index])).ToArray();
            if (keep.Length != call.In.Length)
            {
                call.In = keep.Select(index => call.In[index]).ToArray();
                info.Slots = keep.Select(index => info.Slots[index]).ToList();
                changed = true;
            }
            // Leave raw fast entries in place until each search region passes its independent
            // closure/ordinary-value proof. Replacing them early would strand the original loop.
            if (!allEntries) continue;
            Node slotConst = _fn.NewNode(Op.Const, VT.I64, null);
            slotConst.Imm = slot.Imm;
            Node idiom = _fn.NewNode(Op.Idiom, VT.I64, join, obj, _fn.NewNode(Op.Const, VT.I64, null), slotConst);
            idiom.Imm = (long)IdiomKind.InterfaceEntry;
            idiom.Aux = face;
            join.Nodes.Insert(0, idiom);
            _replace[entry] = idiom;
            entry.Dead = true;
            replaced = changed = true;
        }
        if (replaced) ApplyReplacements();
        if (changed) DeadCode.Run(_fn);
        return changed;
    }
}

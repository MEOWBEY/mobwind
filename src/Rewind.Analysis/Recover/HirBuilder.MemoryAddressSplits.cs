using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // A read block shared between a fixed frame address and an exact static field cannot carry
    // their storage identity in an integer local. Give the unchanged block back to each incoming
    // edge instead. ClassMerges.SplitAt supplies the complete SSA/separability proof and clones
    // only the existing operations; this does not introduce ldsflda, infer a frame type, or move
    // a class initializer. Ordinary frame lifetime refinement still runs afterwards.
    private void PlanMemoryAddressSplits()
    {
        if (_ptr != 8 || _fn.TryRegions.Count != 0 || _fn.Blocks.Any(b => b.Scope != -1) ||
            _l.Normalization.Casts.Count != 0 || _cfg == null) return;
        foreach (Block block in _cfg.ReversePostOrder)
        {
            if (block.Preds.Count is < 2 or > 4 || block.Nodes.Count > 64 ||
                block.Preds.Distinct().Count() != block.Preds.Count) continue;
            foreach (Node phi in block.Phis)
            {
                if (phi.Dead || phi.Type != VT.I64 || phi.In.Length != block.Preds.Count) continue;
                bool frame = false, statics = false, known = true;
                TypeSig? type = null;
                int extent = 0;
                foreach (Node input in phi.In)
                {
                    if (IsFrameAddress(input, out _)) { frame = true; continue; }
                    if (!StaticReadMergeExtent(input, out TypeSig? fieldType, out int bytes) ||
                        type != null && (type.Key != fieldType!.Key || extent != bytes))
                    { known = false; break; }
                    type = fieldType;
                    extent = bytes;
                    statics = true;
                }
                if (known && frame && statics && MemoryReadsWithin(phi, extent)) MergedObjects.Add(phi);
            }
        }
    }

    private bool StaticReadMergeExtent(Node value, out TypeSig? type, out int extent)
    {
        type = null;
        extent = 0;
        long offset = 0;
        Node data = value;
        for (int depth = 0; depth < 8 && data.In.Length == 2 && data.Op is Op.Add or Op.Sub; depth++)
        {
            Node basis;
            long step;
            if (data.In[1].IsConst) { basis = data.In[0]; step = IrBuilder.SImm(data.In[1]); }
            else if (data.Op == Op.Add && data.In[0].IsConst) { basis = data.In[1]; step = IrBuilder.SImm(data.In[0]); }
            else return false;
            if (step is < -4096 or > 4096) return false;
            offset += data.Op == Op.Sub ? -step : step;
            data = basis;
        }
        if (offset is < 0 or > 4096) return false;
        TypeSig? owner = _sem.GetValueOrDefault(data) is SStatics statics ? statics.Type : null;
        if (owner == null && OrdinaryMetadataPointerLoad(data) && data.In is [{ } address] &&
            ManagedFieldOffset(address, out Node klass, out long member) && member == _p.Klass.StaticFields &&
            ResolveMetadata(klass) is SKlass known) owner = known.Type;
        if (owner == null || !Nameable(owner) || Open(owner) || !RuntimeIndependentStorage(owner)) return false;
        FieldSlot[] fields = _p.Layouts.Statics(owner).Where(field => field.Offset == offset &&
            field.Field.IsStatic && !field.Field.IsLiteral && field.Size is > 0 and <= 4096).ToArray();
        if (fields.Length != 1 || !Nameable(fields[0].Type) || Open(fields[0].Type) ||
            !RuntimeIndependentStorage(fields[0].Type) ||
            _p.Layouts.SizeOf(fields[0].Type) is not { Known: true, Size: > 0 } size ||
            size.Size != fields[0].Size) return false;
        type = fields[0].Type;
        extent = size.Size;
        return true;
    }

    private bool MemoryReadsWithin(Node root, int extent)
    {
        if (extent is <= 0 or > 4096) return false;
        var offsets = new Dictionary<Node, long> { [root] = 0 };
        var pending = new Queue<Node>(); pending.Enqueue(root);
        int budget = 128, reads = 0;
        while (pending.TryDequeue(out Node? address))
        {
            if (--budget < 0) return false;
            long offset = offsets[address];
            if (!_uses.TryGetValue(address, out List<Node>? users)) continue;
            foreach (Node user in users)
            {
                if (user.Dead) continue;
                if (user.Op == Op.Load && user.In.Length == 1 && ReferenceEquals(user.In[0], address))
                {
                    int width = user.Type.Bytes();
                    if (width is not (1 or 2 or 4 or 8) || offset < 0 || offset > extent - width ||
                        !PlainMemoryPartOperation(user, width)) return false;
                    reads++;
                    continue;
                }
                if (user.Type != VT.I64 || user.In.Length != 2) return false;
                long delta;
                if (user.Op == Op.Add && ReferenceEquals(user.In[0], address) && user.In[1].IsConst)
                    delta = IrBuilder.SImm(user.In[1]);
                else if (user.Op == Op.Add && ReferenceEquals(user.In[1], address) && user.In[0].IsConst)
                    delta = IrBuilder.SImm(user.In[0]);
                else if (user.Op == Op.Sub && ReferenceEquals(user.In[0], address) && user.In[1].IsConst &&
                         IrBuilder.SImm(user.In[1]) != long.MinValue) delta = -IrBuilder.SImm(user.In[1]);
                else return false; // no address export, write, further merge, or numerical observation
                if (delta < -extent || delta > extent || offset + delta < 0 || offset + delta >= extent) return false;
                long next = offset + delta;
                if (offsets.TryGetValue(user, out long prior))
                { if (prior != next) return false; }
                else { offsets[user] = next; pending.Enqueue(user); }
            }
        }
        return reads != 0;
    }
}

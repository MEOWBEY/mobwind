using Rewind.Analysis.Ir;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private TypeSig? BoundFakeBoxClass(Node value)
    {
        // Only meanings already established by the normal metadata/call translator are
        // used here. In particular a call with a metadata-looking argument proves no return type.
        Sem? meaning = value.Op == Op.SlotValue ? SlotSem(value) : _sem.GetValueOrDefault(value);
        return meaning is SKlass { Type.IsValueType: true } klass && !klass.Type.ContainsGenericParameter &&
            !Open(klass.Type) && Nameable(klass.Type) ? klass.Type : null;
    }

    private bool OrdinaryBoxPointerStore(Node store)
    {
        NativeImage image = _m.Image;
        if (store.Op != Op.Store || store.In.Length != 2 || store.In[1].Type != VT.I64 ||
            image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 || _ptr != 8 ||
            !_fn.OwnsCodeAddress(store.Addr) ||
            (store.Addr & 3) != 0 || !image.TrySpan(store.Addr, 4, out _)) return false;
        return (image.U32(store.Addr) & 0xFFC00000u) is 0xF9000000u or 0xA9000000u;
    }

    private void BindLateFakeBox(Node header)
    {
        if (!OrdinaryBoxPointerStore(header) || BoundFakeBoxClass(header.In[1]) is not { } type ||
            !IsFrameAddress(header.In[0], out int at) || at >= 0 || header.Block is not { } block ||
            !_position.TryGetValue(header, out int position) ||
            _p.Layouts.SizeOf(type) is not { Known: true, Size: > 0 and <= 4096 }) return;
        if (_fakeBoxes.TryGetValue(at, out TypeSig? existing))
        {
            if (existing.Key != type.Key) FrameConflicts.Add(at);
            return;
        }
        // A newly resolved header is paired with its actual full-width fake-object mark,
        // in the same block and with no intervening observation or overwrite of either word.
        Node? mark = null;
        int marked = -1;
        int first = Math.Max(0, position - 48), last = Math.Min(block.Nodes.Count, position + 49);
        for (int i = first; i < last; i++)
        {
            Node node = block.Nodes[i];
            if (!node.Dead && OrdinaryBoxPointerStore(node) && node.In[1].IsConstValue(-1) &&
                IsFrameAddress(node.In[0], out int offset) && offset == at + _ptr)
            { if (mark != null) return; mark = node; marked = i; }
        }
        if (mark == null) return;
        for (int i = Math.Min(position, marked); i <= Math.Max(position, marked); i++)
        {
            Node node = block.Nodes[i];
            if (node.Dead || ReferenceEquals(node, header) || ReferenceEquals(node, mark)) continue;
            if (node.Op is Op.Call or Op.TailCall) return;
            if (node.Op is not (Op.Load or Op.Store)) continue;
            if (!IsFrameAddress(node.In[0], out int offset)) return;
            int bytes = node.Op == Op.Load ? node.Type.Bytes() : node.In[1].Type.Bytes();
            if ((long)offset < (long)at + _header && (long)at < (long)offset + bytes) return;
        }
        if (FrameObjectAt(at) is int reused)
        {
            FrameConflicts.Add(reused);
            return;
        }
        int payload = at + _header;
        if (_frameTypes.TryGetValue(payload, out TypeSig? previous) && previous.Key != type.Key &&
            (previous is not PrimitiveSig && previous.Definition is not { IsEnum: true } ||
             _p.Layouts.SizeOf(previous).Size != _p.Layouts.SizeOf(type).Size))
        {
            FrameConflicts.Add(payload);
            return;
        }
        _fakeBoxes[at] = type;
        if (previous?.Key != type.Key)
        {
            _frameTypes[payload] = type;
            RefinedFrameTypes[payload] = type;
            // Earlier payload stores may have been emitted before the metadata call returned.
            // The existing convergence pass rebuilds them with the enum/value type known.
            FrameTypesRefined = true;
        }
    }

    private TypeSig? SelfCheckedUnboxType(Node obj, Node descriptor)
    {
        if (descriptor.Op != Op.Load || !OrdinaryMetadataPointerLoad(descriptor) ||
            Eval(descriptor) is not SObjKlass actual || !ReferenceEquals(actual.Object, obj)) return null;
        TypeSig? type = TestedType(obj) ?? ProvenClass(obj, _block);
        return type is { IsValueType: true, IsVoid: false } && !Open(type) && Nameable(type) ? type : null;
    }
}

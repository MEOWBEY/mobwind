using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // An immutable stack address is safe to park even before its independent managed type is known.
    private readonly HashSet<Node> _genericFrameAddresses = [];

    /// <summary>
    /// A fully shared generic local is allocated below the fixed frame by subtracting align16(sizeof(T)).
    /// Its address is not a constant frame offset. Give it storage only when a typed use independently
    /// identifies the same T; capacity alone must not turn arbitrary stack bytes into a managed value.
    /// </summary>
    private void PlanDynamicGenericFrames()
    {
        if (_ptr != 8 || _m.Image.Arch != CpuArch.Arm64 || _m.Image.Format != ImageFormat.Elf ||
            !_fn.Params.ContainsKey(_fn.Regs.StackPointer)) return;
        Node[] nodes = _fn.Blocks.SelectMany(b => b.Nodes).Where(n => !n.Dead).ToArray();
        // The same native chain can alternate ordinary values with constrained-call fake-box
        // buffers. One geometry proof must see both, otherwise a box at the chain head prevents every
        // later ordinary T from getting storage. A box region still has a separate object header: its
        // allocation size alone never makes the header address an SRef<T> or a managed object.
        PlanInvokerDynamicRegions();
        if (_invokerRegions.Count == 0) return;
        _genericFrameAddresses.UnionWith(_invokerRegions.Keys);
        var candidates = _invokerRegions.Where(pair => !pair.Value.Box)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Type);
        // Reuse the normal spill proof before looking for typed uses. It checks every reaching write,
        // partial overlap, call that can reach the slot, and exceptional predecessor. This associates
        // parked loads with an immutable address; it does not assign that address a managed type.
        var parked = new HashSet<int>();
        foreach (Node n in nodes)
            if (n.Op == Op.Store && n.In.Length == 2 && _genericFrameAddresses.Contains(n.In[1]) &&
                StackOffsetOf(n.In[0], 0) is int at)
                parked.Add(at);
        foreach (int slot in parked) PlanSlot(slot);

        var anchored = new HashSet<Node>();
        void Anchor(Node? address, TypeSig? type)
        {
            if (address != null && type != null && !type.IsVoid && Nameable(type) && !Open(type) &&
                candidates.TryGetValue(UnparkedMemoryAddress(address), out TypeSig? allocated) && allocated.Key == type.Key)
                anchored.Add(UnparkedMemoryAddress(address));
        }
        var copies = new List<(Node To, Node From)>();
        foreach (Node n in nodes)
        {
            if (n.Op is not (Op.Call or Op.TailCall)) continue;
            // An exact metadata-bound invoker signature is another independent storage anchor.
            // Its receiver/result/packed value arguments describe actual T values, never the x2
            // fake-box scratch. Call lowering still requires the complete vector and lifetime proof.
            if ((MethodInfoInvoker(n) ?? RuntimeConstrainedInvoker(n)) is { } protocol)
                AnchorInvokerFrameUses(n, protocol, Anchor);
            AnchorDirectManagedFrameUses(n, Anchor);
            if (BlockCopies.Of(n, _p.Helpers, tail: true) is { IsCopy: true } copy && RuntimeSizeOf(copy.Size) is { } copied)
            {
                Node destination = UnparkedMemoryAddress(copy.Destination), operand = UnparkedMemoryAddress(copy.Operand);
                bool to = candidates.TryGetValue(destination, out TypeSig? target) && target.Key == copied.Key;
                bool from = candidates.TryGetValue(operand, out TypeSig? source) && source.Key == copied.Key;
                if (to && from) copies.Add((destination, operand));
                else if (to && ProvenMemoryType(operand)?.Key == copied.Key) anchored.Add(destination);
                else if (from && ProvenMemoryType(destination)?.Key == copied.Key) anchored.Add(operand);
            }
            if (n.Aux is not CallInfo { Indirect: false, Intrinsic: null } call ||
                _p.Helpers.At(call.Target) is not { } helper ||
                helper.Kind is not (HelperKind.GetInstanceFieldDataPointer or HelperKind.WriteInstanceFieldData) ||
                IntAt(n, 1) is not { } descriptor || GenericMemoryFieldInfo(descriptor) is not { } field)
                continue;
            TypeSig owner = field.DeclaringType ?? field.Field.DeclaringType.Sig;
            Node? receiver = IntAt(n, 0) is { } given ? UnparkedMemoryAddress(given) : null;
            if (receiver != null && owner.IsValueType && candidates.TryGetValue(receiver, out TypeSig? held) && owner.Key == held.Key)
                anchored.Add(receiver);
            // The non-template writer's source is a buffer, not the scalar value of the template overload.
            if (helper.Name == "_Z40il2cpp_codegen_write_instance_field_dataPvP9FieldInfoS_j" && helper.IntArgs == 4 &&
                IntAt(n, 2) is { } rawData && UnparkedMemoryAddress(rawData) is { } data &&
                candidates.TryGetValue(data, out TypeSig? payload) &&
                IntAt(n, 3) is { } width && RuntimeFieldType(field).Key == payload.Key && SizeMatchesWholeType(width, payload))
                anchored.Add(data);
        }
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var (to, from) in copies)
            {
                if (anchored.Contains(to)) changed |= anchored.Add(from);
                if (anchored.Contains(from)) changed |= anchored.Add(to);
            }
        }
        foreach (Node address in anchored)
        {
            TypeSig type = candidates[address];
            // A fixed-width raw access cannot mean a whole T whose value layout is runtime-dependent.
            // Whole-size block operations and metadata field accesses do not take this unsafe shortcut.
            if (type.ContainsGenericParameter && (type is GenericParamSig || type.IsValueType) &&
                nodes.Any(n => n.Op is Op.Load or Op.Store && n.In.Length > 0 &&
                    MetadataAddress(n.In[0], out Node? basis, out _) && ReferenceEquals(UnparkedMemoryAddress(basis!), address) &&
                    !SharedAnyInvokerRead(n, address, type)))
                continue;
            HVar variable = _h.NewLocal(type, "generic");
            variable.AddressTaken = true;
            _sem[address] = new SRef(new HLocal(variable) { Type = type }, type);
        }
        // PlanAddressSpills runs afterwards. Its existing reaching-definition and call-alias checks then
        // preserve any of these addresses parked in fixed stack slots, exactly as for an incoming ref T.
    }

    private void AnchorInvokerFrameUses(Node call, InvokerProtocol protocol, Action<Node?, TypeSig?> anchor)
    {
        SMethod target = protocol.Method;
        TypeSig[] classes = target.Inst?.ClassArguments ?? [], methods = target.Inst?.MethodArguments ?? [];
        TypeSig owner = classes.Length == 0 ? target.Method.DeclaringType.Sig
            : _m.Sigs.GenericInst(target.Method.DeclaringType, classes);
        if (!target.Method.IsStatic && (protocol.Constraint != null || InvokerValueType(owner)))
            anchor(IntAt(call, protocol.ReceiverPosition), protocol.Constraint ?? owner);
        TypeSig result = _m.Sigs.Substitute(target.Method.ReturnType, classes, methods);
        if (!result.IsVoid && result is not (ByRefSig or PointerSig)) anchor(IntAt(call, protocol.ResultPosition), result);

        int count = target.Method.Parameters.Length;
        if (call.Block == null || count is <= 0 or > 64 || IntAt(call, protocol.ArgumentPosition) is not { } arguments ||
            !InvokerFrame(arguments, out int table) || (table & 7) != 0) return;
        var stores = new Node?[count];
        int missing = count, position = call.Block.Nodes.IndexOf(call);
        for (int i = position - 1; i >= 0 && missing > 0; i--)
        {
            Node node = call.Block.Nodes[i];
            if (node.Dead) continue;
            if (node.Op is Op.Call or Op.TailCall) return;
            if (node.Op != Op.Store || node.In.Length != 2) continue;
            if (!InvokerFrame(node.In[0], out int at)) return;
            long offset = (long)at - table, end = offset + node.In[1].Type.Bytes();
            if (offset >= count * _ptr || end <= 0) continue;
            if (offset < 0 || offset % _ptr != 0 || !InvokerWordStore(node)) return;
            int slot = (int)(offset / _ptr);
            if (stores[slot] == null) { stores[slot] = node; missing--; }
        }
        if (missing != 0) return;
        for (int i = 0; i < count; i++)
        {
            TypeSig type = _m.Sigs.Substitute(target.Method.Parameters[i].Type, classes, methods);
            TypeSig? held = type is ByRefSig reference ? reference.ElementType : InvokerValueType(type) ? type : null;
            if (held != null) anchor(stores[i]!.In[1], held);
            else if (SharedAnyInvokerSource(call, stores[i]!, type) is { } any) anchor(any, type);
        }
    }

    /// <summary>Exact 64-bit round-up of the proved uint32 sizeof value, without 32-bit overflow.</summary>
    private TypeSig? AlignedRuntimeSize(Node aligned)
    {
        if (aligned.Type != VT.I64 || aligned.Op != Op.And || aligned.In.Length != 2) return null;
        Node sum = aligned.In[0], mask = aligned.In[1];
        if (!mask.IsConst && sum.IsConst) (sum, mask) = (mask, sum);
        if (!mask.IsConst || mask.Type != VT.I64 || mask.UImm is not (0x1FFFFFFF0UL or 0xFFFFFFFFFFFFFFF0UL) ||
            sum.Op != Op.Add || sum.Type != VT.I64 || sum.In.Length != 2) return null;
        Node size = sum.In[0], padding = sum.In[1];
        if (!padding.IsConst && size.IsConst) (size, padding) = (padding, size);
        if (!padding.IsConstValue(15) || padding.Type != VT.I64) return null;
        return RuntimeSizeOf(size);
    }

    private Node UnparkedMemoryAddress(Node address)
    {
        var seen = new HashSet<Node>();
        while (seen.Add(address) && _refLoads.TryGetValue(address, out Node? source)) address = source;
        return address;
    }

    /// <summary>Metadata names a buffer's storage type without evaluating a call or reading program data.</summary>
    private TypeSig? ProvenMemoryType(Node address)
    {
        address = UnparkedMemoryAddress(address);
        if (RuntimeStaticFieldProjection(address) is { Type: { } staticType }) return staticType;
        if (_sem.TryGetValue(address, out Sem? bound))
        {
            if (bound is SArrayAddress array && DeferredArrayPlace(array, -1) is PLocation element) return element.Type;
            if (bound is SRef reference) return reference.Type;
            if (bound is SVal { Type: ByRefSig byRef }) return byRef.ElementType;
            if (bound is SVal { Type: PointerSig pointer }) return pointer.ElementType;
        }
        if (address.Op == Op.Proj && address.Imm == 0 && address.In.Length == 1 &&
            address.In[0] is { Op: Op.Call, Aux: CallInfo { Indirect: false, Intrinsic: null } call } operation &&
            _p.Helpers.KindAt(call.Target) == HelperKind.GetInstanceFieldDataPointer &&
            IntAt(operation, 1) is { } descriptor && GenericMemoryFieldInfo(descriptor) is { } field)
            return RuntimeFieldType(field);
        return null;
    }

    private TypeSig RuntimeFieldType(SFieldInfo field) => field.DeclaringType is GenericInstSig owner
        ? _m.Sigs.Substitute(field.Field.Type, owner.Arguments, []) : field.Field.Type;

    /// <summary>Only an exact FieldInfo metadata slot or entry in the known class's immutable fields table.</summary>
    private SFieldInfo? GenericMemoryFieldInfo(Node address)
    {
        if (ResolveMetadata(address) is SFieldInfo direct) return direct;
        if (!MetadataAddress(address, out Node? basis, out long offset)) return null;
        if (ResolveMetadata(basis!) is SFieldInfo first)
        {
            TypeSig owner = first.DeclaringType ?? first.Field.DeclaringType.Sig;
            if (owner.Definition is not { } definition) return null;
            int index = Array.IndexOf(definition.Fields, first.Field);
            if (index < 0) return null;
            try { return RuntimeFieldInfo(owner, checked((long)index * _p.Klass.FieldInfoSize + offset)); }
            catch (OverflowException) { return null; }
        }
        if (basis is not { Op: Op.Load } load || !OrdinaryMetadataPointerLoad(load) ||
            !MetadataAddress(load.In[0], out Node? klass, out long member) || member != _p.Klass.Fields ||
            ResolveMetadata(klass!) is not SKlass type)
            return null;
        return RuntimeFieldInfo(type.Type, offset);
    }
}

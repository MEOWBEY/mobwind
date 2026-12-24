using Rewind.Analysis.Abi;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // GenericMethod::GetGenericVirtualMethod takes the actual vtable MethodInfo and a
    // generic prototype. It keeps virtual dispatch and borrows only the prototype's
    // method instantiation. Its result is not an ordinary, directly callable SMethod.
    private bool BindGenericVirtualMethod(Node call, HelperInfo helper, bool tail)
    {
        if (tail || helper.Kind != HelperKind.GetGenericVirtualMethod ||
            helper.IntArgs != 2 || !helper.ReturnsValue ||
            _m.Version < Rewind.Metadata.MetaVersion.V29_0 ||
            IntAt(call, 0) is not { Op: Op.Load } slot || !OrdinaryMetadataPointerLoad(slot) ||
            IntAt(call, 1) is not { } prototype ||
            ResolveMetadata(prototype) is not SMethod named ||
            Eval(slot) is not SVTable { MethodInfo: true } entry ||
            !GenericVirtualContract(entry, named, call)) return false;
        var projections = Projections(call);
        if (!projections.TryGetValue(CallResult.IntReturn, out Node? result) || !IsUsed(result) ||
            projections.Any(p => p.Key != CallResult.IntReturn && IsUsed(p.Value))) return false;
        _sem[result] = new SGenericVirtual(entry, named);
        return true;
    }

    private bool GenericVirtualContract(SVTable entry, SMethod named, Node at)
    {
        MethodDef method = named.Method;
        TypeSig[] classes = named.Inst?.ClassArguments ?? [], methods = named.Inst?.MethodArguments ?? [];
        bool allowSharedOpen = !_abi.UsesFullySharedRuntime &&
            (_method.GenericParameters.Length != 0 || _method.DeclaringType.GenericParameters.Length != 0);
        if (method.IsStatic || !method.IsVirtual || !method.HasSlot || method.Slot != entry.Slot ||
            method.DeclaringType.IsValueType || methods.Length == 0 ||
            methods.Length != method.GenericParameters.Length ||
            classes.Length != method.DeclaringType.GenericParameters.Length ||
            (!allowSharedOpen && (classes.Any(Open) || methods.Any(Open))) ||
            classes.Any(t => !Nameable(t)) ||
            methods.Any(t => !Nameable(t)) || named.Inst != null && !ReferenceEquals(named.Inst.Method, method) ||
            (method.Flags & MethodDef.PInvokeImpl) != 0) return false;
        TypeSig? receiver = Peek(entry.Object) switch
        {
            SVal value => value.Type,
            SNewObject allocated => allocated.Type,
            _ => null,
        };
        receiver = VirtualReceiverType(entry.Object, receiver, at);
        if (receiver == null || !IsReference(receiver) || receiver.Definition is not { IsValueType: false })
            return false;
        TypeSig owner = classes.Length == 0 ? method.DeclaringType.Sig
            : _m.Sigs.GenericInst(method.DeclaringType, classes);
        if (entry.Interface != null)
        {
            if (!method.DeclaringType.IsInterface || entry.Interface.Key != owner.Key) return false;
        }
        else
        {
            if (method.DeclaringType.IsInterface || !ReferenceEquals(FindVirtual(receiver, entry.Slot), method))
                return false;
            bool found = false;
            for (int depth = 0; receiver?.Definition is { } definition && depth < 64; depth++)
            {
                if (receiver.Key == owner.Key) { found = true; break; }
                receiver = definition.BaseType == null ? null : _m.Sigs.Substitute(definition.BaseType,
                    receiver is GenericInstSig generic ? generic.Arguments : [], []);
            }
            if (!found) return false;
        }
        // MethodInfo's callable pointer has the managed wrapper ABI. Do not forward a
        // raw fully-shared body's provenance from a registration-table instantiation.
        return _p.Abi.For(method, classes, methods).Known;
    }

    private Sem? GenericVirtualLoad(Node load)
    {
        if (_m.Version < Rewind.Metadata.MetaVersion.V29_0 || load.Op != Op.Load ||
            !OrdinaryMetadataPointerLoad(load)) return null;
        if (MetadataAddress(load.In[0], out Node? record, out long offset) &&
            (offset == 0 || offset == _ptr) && _sem.TryGetValue(record!, out Sem? held) &&
            held is SGenericVirtual method)
            return new SGenericVirtualCode(method);

        // Generated generic calls load the slot from the prototype itself rather than
        // embedding its number: obj->klass->vtable[prototype->slot].method. Prove both
        // ordinary loads and the full-width index; arbitrary runtime integer indices
        // and signed/ordered/partial MethodInfo reads are not vtable identities.
        var terms = new List<Node>();
        var pending = new Stack<Node>();
        pending.Push(load.In[0]);
        long displacement = 0;
        int budget = 48;
        while (pending.TryPop(out Node? part))
        {
            if (--budget < 0 || part.Dead || part.Type != VT.I64) return null;
            if (part.IsConst)
            {
                try { displacement = checked(displacement + IrBuilder.SImm(part)); }
                catch (OverflowException) { return null; }
            }
            else if (part.Op == Op.Add && part.In.Length == 2)
            { pending.Push(part.In[0]); pending.Push(part.In[1]); }
            else terms.Add(part);
        }
        if (terms.Count != 2 || _p.Klass.VTableEntrySize != 16 ||
            displacement != _p.Klass.VTable + _ptr) return null;
        Node? index = null, klass = null;
        foreach (Node term in terms)
            if (term is { Op: Op.Shl, In.Length: 2 } && term.In[1].IsConstValue(4)) index = term.In[0];
            else klass = term;
        if (index is not { Op: Op.ZExt, In.Length: 1, Type: VT.I64 } || klass == null ||
            MethodSlotRead(index.In[0]) is not SMethod prototype ||
            ObjectClassOrigin(klass) is not { } obj) return null;
        var entry = new SVTable(obj, prototype.Method.Slot, methodInfo: true);
        return GenericVirtualContract(entry, prototype, load) ? entry : null;
    }

    private SMethod? MethodSlotRead(Node load)
    {
        NativeImage image = _m.Image;
        if (load is not { Op: Op.Load, In.Length: 1, Type: VT.I16 } ||
            image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 || _ptr != 8 ||
            !_fn.OwnsCodeAddress(load.Addr) ||
            (load.Addr & 3) != 0 || !image.TrySpan(load.Addr, 4, out _) ||
            (image.U32(load.Addr) & 0xFFC00000u) != 0x79400000u ||
            !MetadataAddress(load.In[0], out Node? descriptor, out long offset) ||
            offset != 9 * _ptr + 8 ||
            ResolveMetadata(descriptor!) is not SMethod method ||
            !method.Method.HasSlot) return null;
        return method;
    }

    private Node? ObjectClassOrigin(Node klass)
    {
        if (_sem.TryGetValue(klass, out Sem? known) && known is SObjKlass obj) return obj.Object;
        if (klass.Op != Op.Load || !OrdinaryMetadataPointerLoad(klass) ||
            !MetadataAddress(klass.In[0], out Node? receiver, out long offset) || offset != 0 ||
            !_sem.TryGetValue(receiver!, out Sem? value)) return null;
        TypeSig? type = value switch { SVal v => v.Type, SNewObject n => n.Type, _ => null };
        return type != null && IsReference(type) && type.Definition is { IsValueType: false } ? receiver : null;
    }

    private bool EmitGenericVirtualCall(Node call, SGenericVirtualCode code, bool tail)
    {
        SGenericVirtual descriptor = code.Descriptor;
        SMethod named = descriptor.Prototype;
        if (!GenericVirtualContract(descriptor.Entry, named, call)) return false;
        TypeSig[] classes = named.Inst?.ClassArguments ?? [], methods = named.Inst?.MethodArguments ?? [];
        MethodAbi abi = _p.Abi.For(named.Method, classes, methods);
        AbiParam? hidden = abi.Params.SingleOrDefault(p => p.Role == ParamRole.MethodInfo);
        if (!abi.Known || abi.This is not { } receiver ||
            !ReferenceEquals(IntAt(call, receiver.Position), descriptor.Entry.Object) || hidden == null ||
            IntAt(call, hidden.Position) is not { } passed ||
            !ReferenceEquals(Eval(passed), descriptor)) return false;
        BuildCall(call, named.Method, classes, methods, isVirtual: true, tail, null,
            skipFirst: false, receiverOverride: descriptor.Entry.Object);
        KeepIndirectAbi(call, descriptor.Entry.Object, named.Method);
        return true;
    }
}

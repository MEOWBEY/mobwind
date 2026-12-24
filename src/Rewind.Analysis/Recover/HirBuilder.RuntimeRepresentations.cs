using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // Unity 6000.3 / metadata 39: Il2CppType has a data pointer followed by
    // attrs:16,type:8,num_mods:5,byref:1,pinned:1,valuetype:1. The sign
    // test of the 32-bit flags word tests valuetype, not its type enum.
    private TypeSig? RuntimeValueTypeTest(Node test)
    {
        if (_m.Version != Rewind.Metadata.MetaVersion.V39 || test.Op != Op.CmpLtS ||
            test.In.Length != 2 || !test.In[1].IsConstValue(0) ||
            test.In[0] is not { Op: Op.Load, Type: VT.I32, In.Length: 1 } flags) return null;
        AddressParts address = Decompose(flags.In[0]);
        if (address.Index != null || address.Offset != _p.Klass.ByvalArg + _ptr || address.Base == null ||
            MetadataInput(address.Base, new HashSet<Node>()) is not SKlass klass ||
            !HasRuntimeValueParameter(klass.Type)) return null;
        return klass.Type;
    }

    // Closed counterpart of RuntimeValueTypeTest: in Unity 6000.3 / metadata 39,
    // Il2CppClass::byval_arg's flags word has valuetype at bit 31 (sign bit of int32).
    // For a proved closed SKlass (e.g. from an outlined generic body), the signed < 0
    // test against 0 is the exact compile-time constant closed.IsValueType.
    private Sem? ClosedValueTypeFlagTest(Node test)
    {
        if (_m.Version != Rewind.Metadata.MetaVersion.V39 || _ptr != 8 ||
            test.Op != Op.CmpLtS || test.In.Length != 2 || !test.In[1].IsConstValue(0) ||
            test.In[0] is not { Op: Op.Load, Type: VT.I32, In.Length: 1 } flags ||
            !_fn.OwnsCodeAddress(flags.Addr) || (flags.Addr & 3) != 0 ||
            !_m.Image.TrySpan(flags.Addr, 4, out _) ||
            (_m.Image.U32(flags.Addr) & 0xFFC00000u) != 0xB9400000u)
            return null;
        if (!MetadataAddress(flags.In[0], out Node? klassNode, out long offset) ||
            offset != _p.Klass.ByvalArg + _ptr ||
            ResolveMetadata(klassNode!) is not SKlass { Type: { } closed } ||
            Open(closed) || closed.IsVoid ||
            closed is not (PrimitiveSig or TypeDefSig or GenericInstSig or SzArraySig or ArraySig))
            return null;
        if (closed is PrimitiveSig { Element: Rewind.Runtime.Il2CppTypeEnum.TypedByRef }) return null;
        return new SVal(new HConst(closed.IsValueType, _bool));
    }

    private Sem? RuntimeRepresentationSem(Node node)
    {
        if (node.Op == Op.CmpLtS && RuntimeValueTypeTest(node) is { } type)
        {
            TypeDef? systemType = _m.FindType("System.Type");
            MethodDef? getter = systemType?.Methods.SingleOrDefault(m => !m.IsStatic &&
                m.Name == "get_IsValueType" && m.Parameters.Length == 0 && m.ReturnType.Key == _bool.Key);
            TypeDef? handleType = _m.FindType("System.RuntimeTypeHandle");
            MethodDef? fromHandle = _p.TypeFromHandle;
            if (systemType == null || getter == null || handleType is not { IsValueType: true } || fromHandle == null ||
                !fromHandle.IsStatic || fromHandle.Name != "GetTypeFromHandle" ||
                !ReferenceEquals(fromHandle.DeclaringType, systemType) || fromHandle.GenericParameters.Length != 0 ||
                fromHandle.Parameters.Length != 1 || fromHandle.Parameters[0].Type.Key != handleType.Sig.Key ||
                fromHandle.ReturnType.Key != systemType.Sig.Key) return null;
            // LDTOKEN pushes RuntimeTypeHandle, not a System.Type reference.
            // Preserve the original value-type test through the class library's
            // exact handle-to-Type conversion before invoking IsValueType.
            var reflectedType = new HCall
            {
                Method = fromHandle,
                Arguments = [new HTypeExpr(HTypeOp.TypeToken, type, null) { Type = handleType.Sig }],
                Type = systemType.Sig,
            };
            return new SVal(new HCall
            {
                Method = getter,
                This = reflectedType,
                Arguments = [], Type = _bool,
            });
        }
        // Fully-shared T is passed as its address for values and as the object
        // for references. The native reference branch parks that object in a
        // pointer-sized slot, making both copy sources the representation of T.
        if (node.Op == Op.Select && node.In.Length == 3 && RuntimeValueTypeTest(node.In[0]) is { } selected &&
            Eval(node.In[1]) is SRef original && original.Type.Key == selected.Key &&
            original.Location is HArg && RuntimeArgumentSpill(node, node.In[2], node.In[1]))
            return original;
        return null;
    }

    private bool RuntimeArgumentSpill(Node select, Node address, Node argument)
    {
        if (select.Block == null || !IsFrameAddress(address, out int offset)) return false;
        var nodes = select.Block.Nodes;
        int end = nodes.IndexOf(select);
        if (end < 0) return false;
        for (int at = end - 1; at >= 0; at--)
        {
            Node previous = nodes[at];
            if (previous.Dead) continue;
            if (previous.Op is Op.Call or Op.TailCall) return false;
            if (previous.Op != Op.Store) continue;
            if (!IsFrameAddress(previous.In[0], out int written)) return false;
            int width = previous.In[1].Type.Bytes();
            if (written >= (long)offset + _ptr || offset >= (long)written + width) continue;
            return written == offset && width == _ptr && ReferenceEquals(previous.In[1], argument);
        }
        return false;
    }

    // In an original invoker's argument array a value T is its temporary's
    // address, while a reference T is the object loaded from that temporary.
    // Only the exact type-test diamond is representation-equivalent; ordinary
    // phis of a pointer and its first word must never be collapsed.
    private Sem? MergedRuntimeRepresentation(Node phi)
    {
        if (RuntimeSizedParameters is not { Count: > 0 } || phi.Op != Op.Phi || phi.In.Length != 2 ||
            phi.Block is not { Preds.Count: 2 } merge) return null;
        for (int direct = 0; direct < 2; direct++)
        {
            Node address = phi.In[direct], other = phi.In[1 - direct];
            Block guard = merge.Preds[direct], loaded = merge.Preds[1 - direct];
            if (other.Op != Op.Load || other.Type != VT.I64 || other.In.Length != 1 ||
                !ReferenceEquals(other.In[0], address) || !ReferenceEquals(other.Block, loaded) ||
                guard.Succs.Count != 2 || !ReferenceEquals(guard.Succs[0], merge) ||
                !ReferenceEquals(guard.Succs[1], loaded) || loaded.Preds.Count != 1 ||
                !ReferenceEquals(loaded.Preds[0], guard) || loaded.Succs.Count != 1 ||
                !ReferenceEquals(loaded.Succs[0], merge) ||
                guard.Nodes.LastOrDefault(n => !n.Dead) is not { Op: Op.Branch, In.Length: 1 } branch ||
                RuntimeValueTypeTest(branch.In[0]) is not { } type ||
                Eval(address) is not SRef location || location.Type.Key != type.Key) continue;
            // No original write/call may change the temporary on the load arm.
            if (loaded.Nodes.Any(n => !n.Dead && n.Op is Op.Store or Op.Call or Op.TailCall)) continue;
            return location;
        }
        return null;
    }
}

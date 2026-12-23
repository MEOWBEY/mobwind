using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

// The element class belongs to this exact saved array, not to its static element bound.
// Keep the original reads so another consumer cannot mistake it for a fixed SKlass.
internal sealed class SRuntimeArrayElementClass(Node array, Node classRead, Node elementRead) : Sem
{
    public readonly Node Array = array, ClassRead = classRead, ElementRead = elementRead;
}

public sealed partial class HirBuilder
{
    private (MethodDef GetType, MethodDef GetElementType, MethodDef IsInstanceOfType)? _runtimeArrayTypeMethods;
    private bool _lookedForRuntimeArrayTypeMethods;

    private (MethodDef GetType, MethodDef GetElementType, MethodDef IsInstanceOfType)? RuntimeArrayTypeMethods()
    {
        if (_lookedForRuntimeArrayTypeMethods) return _runtimeArrayTypeMethods;
        _lookedForRuntimeArrayTypeMethods = true;
        TypeDef? obj = _m.FindType("System.Object"), type = _m.FindType("System.Type");
        if (obj == null || type == null || !ReferenceEquals(obj.Assembly, type.Assembly) ||
            obj.IsInterface || type.IsInterface || obj.IsValueType || type.IsValueType) return null;
        static bool PublicInstance(MethodDef method, TypeDef owner) =>
            ReferenceEquals(method.DeclaringType, owner) && (method.Flags & MethodDef.AccessMask) == 6 &&
            !method.IsStatic && method.GenericParameters.Length == 0;
        MethodDef[] get = obj.Methods.Where(method => method.Name == "GetType" &&
            PublicInstance(method, obj) && !method.IsVirtual && method.Parameters.Length == 0 &&
            ReferenceEquals(method.ReturnType, type.Sig)).ToArray();
        MethodDef[] element = type.Methods.Where(method => method.Name == "GetElementType" &&
            PublicInstance(method, type) && method.IsVirtual && method.HasSlot && method.Parameters.Length == 0 &&
            ReferenceEquals(method.ReturnType, type.Sig)).ToArray();
        MethodDef[] test = type.Methods.Where(method => method.Name == "IsInstanceOfType" &&
            PublicInstance(method, type) && method.IsVirtual && method.HasSlot && method.Parameters.Length == 1 &&
            (method.Parameters[0].Type is PrimitiveSig { Element: Il2CppTypeEnum.Object } ||
             ReferenceEquals(method.Parameters[0].Type, obj.Sig)) &&
            method.ReturnType is PrimitiveSig { Element: Il2CppTypeEnum.Boolean }).ToArray();
        if (get.Length != 1 || element.Length != 1 || test.Length != 1) return null;
        return _runtimeArrayTypeMethods = (get[0], element[0], test[0]);
    }

    private SRuntimeArrayElementClass? RuntimeArrayElementClass(Node node, AddressParts address, SObjKlass klass)
    {
        if (node.Dead || node.Op != Op.Load || node.In.Length != 1 ||
            !OrdinaryMetadataPointerLoad(node) || address.Index != null ||
            address.Offset != _p.Klass.ElementClass ||
            address.Base is not { Op: Op.Load, In.Length: 1, Dead: false } classRead ||
            !OrdinaryMetadataPointerLoad(classRead) ||
            !MetadataAddress(classRead.In[0], out Node? array, out long offset) || offset != 0 ||
            !ReferenceEquals(array, klass.Object) || !ReferenceEquals(classRead.Block, node.Block) ||
            !ReferenceDefinitionDominates(classRead, node) || !ArrayObservedNonNull(klass.Object, classRead) ||
            CapturedRuntimeArrayOperand(klass.Object, classRead, allowCallResult: true) is not HLocal { Type: SzArraySig arrayType } ||
            arrayType.ContainsGenericParameter || !IsReference(arrayType.ElementType) ||
            RuntimeArrayTypeMethods() == null)
            return null;
        return new SRuntimeArrayElementClass(klass.Object, classRead, node);
    }

    // Do not recreate a field read at the later helper. Materialize has already saved this exact
    // ordinary load (or an explicitly allowed call result) at its native definition. Phi locals, address-taken locals and aliases to
    // another load are not a stable capture. Both the meaning and capture table must still agree.
    private HLocal? CapturedRuntimeArrayOperand(Node node, Node use, bool allowCallResult = false)
    {
        bool ordinaryLoad = node.Op == Op.Load && node.In.Length == 1 && OrdinaryMetadataPointerLoad(node);
        bool savedCallResult = allowCallResult && node is
            { Op: Op.Proj, Imm: CallResult.IntReturn, In: [{ Op: Op.Call, Dead: false } producer] } &&
            ReferenceDefinitionDominates(producer, use);
        if (node.Dead || (!ordinaryLoad && !savedCallResult) || node.Type.Bytes() != _ptr ||
            Held(node) || !ReferenceDefinitionDominates(node, use))
            return null;
        if (savedCallResult && _sem.TryGetValue(node, out Sem? freshSem) &&
            freshSem is SNewObject { Constructed: true, Variable: var nv, Type: var nt } &&
            !nv.AddressTaken && !_phiOfVar.ContainsKey(nv) && ReferenceEquals(nt, nv.Type) && IsReference(nt))
            return new HLocal(nv) { Type = nt };
        if (!_capturedValues.TryGetValue(node, out var capture) ||
            capture.Saved is not HLocal saved || saved.Variable.AddressTaken ||
            _phiOfVar.ContainsKey(saved.Variable) ||
            !_sem.TryGetValue(node, out Sem? meaning) || meaning is not SVal { Expr: HLocal current } ||
            !ReferenceEquals(current.Variable, saved.Variable) || !ReferenceEquals(current.Type, saved.Type) ||
            !ReferenceEquals(saved.Type, saved.Variable.Type) || !IsReference(saved.Type) ||
            capture.Before.Type == null || capture.Before.Type.Key != saved.Type!.Key)
            return null;
        // The one native definition owns the saved local. A second assignment or a changed origin
        // invalidates it even if a stale semantic cache still mentions the same HVar.
        HAssign[] definitions = _h.Blocks.SelectMany(block => block.Statements).OfType<HAssign>()
            .Where(statement => statement.Target is HLocal local && ReferenceEquals(local.Variable, saved.Variable))
            .ToArray();
        if (definitions.Length != 1 || definitions[0].Address != (savedCallResult ? node.In[0].Addr : node.Addr) ||
            !ReferenceEquals(definitions[0].Value, capture.Before))
            return null;
        return saved;
    }

    private HExpr? RuntimeArrayInstanceTest(Node call, Node subject, Node elementClass)
    {
        if (call.Dead || Eval(elementClass) is not SRuntimeArrayElementClass runtime ||
            !ReferenceEquals(elementClass, runtime.ElementRead) || elementClass.In.Length != 1 ||
            RuntimeArrayElementClass(elementClass, Decompose(elementClass.In[0]), new SObjKlass(runtime.Array)) is not { } current ||
            !ReferenceEquals(current.ClassRead, runtime.ClassRead) ||
            !ReferenceEquals(runtime.ClassRead.Block, call.Block) ||
            !ReferenceEquals(runtime.ElementRead.Block, call.Block) ||
            !ReferenceDefinitionDominates(runtime.ElementRead, call) ||
            CapturedRuntimeArrayOperand(runtime.Array, runtime.ClassRead, allowCallResult: true) is not HLocal array ||
            CapturedRuntimeArrayOperand(subject, runtime.ClassRead, allowCallResult: true) is not HLocal value ||
            RuntimeArrayTypeMethods() is not { } methods ||
            !RuntimeArrayTypeReadWindow(runtime, call))
            return null;

        // These are the same genuine runtime Type APIs already used by ExactRuntimeTypes.
        // Type metadata may be cached/materialized by the destination runtime; it is not a business
        // object copy, an array store, a subclass list, or a replacement of the original guard.
        // Ordinary SZ arrays always have an element type. GetType is nonvirtual; the two Type calls
        // dispatch to the runtime Type returned by it, never to a user-supplied Type subclass.
        var actual = new HCall { Method = methods.GetType, This = array, Type = methods.GetType.ReturnType };
        var element = new HCall
        {
            Method = methods.GetElementType, This = actual, Virtual = true,
            Type = methods.GetElementType.ReturnType,
        };
        var test = new HCall
        {
            Method = methods.IsInstanceOfType, This = element, Virtual = true,
            Arguments = [value], Type = _bool,
        };
        // IsInst returns the same subject or null, including when the subject itself is null.
        // Only saved locals are repeated. FinishCall emits this expression at the native helper;
        // existing object-null bypass, mismatch branch and later bounds/store stay where they were.
        return new HSelect(test, value, new HConst(null, value.Type)) { Type = value.Type };
    }

    private bool RuntimeArrayTypeReadWindow(SRuntimeArrayElementClass runtime, Node call)
    {
        Block? block = call.Block;
        if (block == null) return false;
        int first = block.Nodes.IndexOf(runtime.ClassRead), last = block.Nodes.IndexOf(call);
        if (first < 0 || last <= first) return false;
        for (int i = first + 1; i < last; i++)
        {
            Node between = block.Nodes[i];
            if (between.Dead || ReferenceEquals(between, runtime.ElementRead)) continue;
            // Moving the immutable descriptor observation to the original IsInst call must not cross
            // any other read, call, store, guard, exception, or control transfer.
            if (between.Op is Op.Const or Op.Add or Op.Sub or Op.And or Op.Or or Op.Xor or
                Op.Shl or Op.ShrU or Op.ShrS or Op.ZExt or Op.SExt or Op.Trunc) continue;
            return false;
        }
        return true;
    }
}

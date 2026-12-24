using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private sealed record InvokerRegion(TypeSig Type, bool Box);
    private readonly Dictionary<Node, InvokerRegion> _invokerRegions = [];
    private int? _invokerRegionCeiling;
    private readonly Dictionary<Node, bool> _privateInvokerScratch = [];

    private InvokerProtocol? RuntimeConstrainedInvoker(Node call)
    {
        if (_ptr != 8 || _m.Version < Rewind.Metadata.MetaVersion.V29_0 ||
            _m.Image.Format != ImageFormat.Elf || _m.Image.Arch != CpuArch.Arm64 ||
            call.Op != Op.Call || call.Aux is not CallInfo { Indirect: false, Intrinsic: null, NoReturn: false } info ||
            _p.Helpers.At(info.Target) is not { Kind: HelperKind.RuntimeConstrainedCall, IntArgs: 6 } ||
            info.Slots.Count != call.In.Length || Enumerable.Range(0, 6).Any(r =>
                info.Slots.Count(s => s.Kind == ArgSlotKind.IntReg && s.Index == r) != 1) ||
            IntAt(call, 0) is not { } typeNode || ResolveMetadata(typeNode) is not SKlass klass ||
            IntAt(call, 1) is not { } methodNode ||
            ResolveMetadata(methodNode) is not SConstrained { Target: { } target } constrained ||
            !ReferenceEquals(klass.Type, constrained.On) || Open(klass.Type) || !Nameable(klass.Type) ||
            IntAt(call, 2) is not { Type: VT.I64 } scratch || target.Method.IsStatic ||
            target.Method.Name is ".ctor" or ".cctor" || (target.Method.Flags & MethodDef.PInvokeImpl) != 0)
            return null;
        TypeSig[] classes = target.Inst?.ClassArguments ?? [], methods = target.Inst?.MethodArguments ?? [];
        if (classes.Length != target.Method.DeclaringType.GenericParameters.Length ||
            methods.Length != target.Method.GenericParameters.Length || classes.Any(Open) || methods.Any(Open)) return null;
        // The token names the original virtual/interface method. CLR constrained.callvirt performs
        // reference dispatch, value overrides and observable default-interface boxing itself.
        if (!target.Method.IsVirtual && !target.Method.DeclaringType.IsInterface) return null;
        return new(target, 3, 4, 5, klass.Type, scratch);
    }

    private bool ConstrainedScratchUnused(InvokerProtocol protocol)
    {
        if (protocol.Constraint is not { } on) return false;
        if (InvokerReferenceType(on)) return true;
        SMethod target = protocol.Method;
        TypeSig[] classes = target.Inst?.ClassArguments ?? [];
        TypeSig owner = classes.Length == 0 ? target.Method.DeclaringType.Sig
            : _m.Sigs.GenericInst(target.Method.DeclaringType, classes);
        return InvokerValueType(on) && ReferenceEquals(on, owner);
    }

    private TypeSig? AlignedInvokerScratch(Node aligned)
    {
        if (aligned.Op != Op.And || aligned.Type != VT.I64 || aligned.In.Length != 2) return null;
        Node sum = aligned.In[0], mask = aligned.In[1];
        if (!mask.IsConst && sum.IsConst) (sum, mask) = (mask, sum);
        if (!mask.IsConst || mask.Type != VT.I64 || mask.UImm is not (0x1FFFFFFF0UL or 0xFFFFFFFFFFFFFFF0UL)) return null;
        static Node? Without(Node node, long value)
        {
            if (node.Op != Op.Add || node.In.Length != 2) return null;
            Node left = node.In[0], right = node.In[1];
            if (!right.IsConst && left.IsConst) (left, right) = (right, left);
            return right.IsConstValue(value) && right.Type == node.Type && left.Type == node.Type ? left : null;
        }
        // sizeof(Il2CppFakeBoxBuffer) == two pointers. Codegen may add the header in uint32
        // before widening, or combine both additions after widening. Keep the exact size identity.
        if (sum.Type == VT.I64 && Without(sum, 2 * _ptr + 15) is { } together) return RuntimeSizeOf(together);
        if (sum.Type != VT.I64 || Without(sum, 15) is not { } withHeader) return null;
        if (withHeader.Op == Op.ZExt && withHeader.Type == VT.I64 && withHeader.In.Length == 1 && withHeader.In[0].Type == VT.I32)
            withHeader = withHeader.In[0];
        return Without(withHeader, 2 * _ptr) is { } size ? RuntimeSizeOf(size) : null;
    }

    private void PlanInvokerDynamicRegions()
    {
        Node[] nodes = _fn.Blocks.SelectMany(b => b.Nodes).Where(n => !n.Dead).ToArray();
        int bottom = 0;
        foreach (Node node in nodes) if (InvokerFrame(node, out int at)) bottom = Math.Min(bottom, at);
        foreach (var frame in _l.Frame) bottom = Math.Min(bottom, frame.Offset);
        var shapes = new Dictionary<Node, InvokerRegion?>();
        InvokerRegion? Shape(Node node, int depth = 0)
        {
            if (depth > 64 || node.Dead || node.Op != Op.Sub || node.Type != VT.I64 || node.In.Length != 2) return null;
            if (shapes.TryGetValue(node, out InvokerRegion? held)) return held;
            shapes[node] = null;
            TypeSig? type = AlignedRuntimeSize(node.In[1]);
            bool box = type == null;
            type ??= AlignedInvokerScratch(node.In[1]);
            if (type == null) return null;
            Node parent = UnparkedMemoryAddress(node.In[0]);
            bool fixedParent = InvokerFrame(parent, out int offset);
            if (fixedParent ? offset != bottom || offset > 0 || (offset & 15) != 0 : Shape(parent, depth + 1) == null) return null;
            // A single monotonic allocation chain gives adjacent, disjoint regions. Competing children
            // can reuse bytes with different lifetimes, so they need a separate lifetime proof.
            foreach (Node other in nodes)
            {
                if (ReferenceEquals(other, node) || other.Op != Op.Sub || other.Type != VT.I64 ||
                    other.In.Length != 2 || other.In[1].IsConst) continue;
                Node otherParent = UnparkedMemoryAddress(other.In[0]);
                if (ReferenceEquals(parent, otherParent) || fixedParent && InvokerFrame(otherParent, out int otherAt) && otherAt == offset)
                    return null;
            }
            return shapes[node] = new(type, box);
        }
        foreach (Node node in nodes)
            if (Shape(node) is { } shape) _invokerRegions[node] = shape;
        if (_invokerRegions.Count != 0) _invokerRegionCeiling = bottom;
    }

    private bool InvokerRegionAddress(Node pointer, out Node? allocation, out long offset)
    {
        pointer = UnparkedMemoryAddress(pointer);
        if (MetadataAddress(pointer, out Node? basis, out offset))
        {
            basis = UnparkedMemoryAddress(basis!);
            if (_invokerRegions.ContainsKey(basis)) { allocation = basis; return true; }
        }
        allocation = null; offset = 0; return false;
    }

    private bool InvokerCarriesFrame(Node value, Dictionary<Node, bool> cache, HashSet<Node> active)
    {
        if (cache.TryGetValue(value, out bool known)) return known;
        if (active.Count > 128 || !active.Add(value)) return true;
        bool frame = InvokerFrame(value, out _);
        if (!frame && value.Op == Op.Load)
        {
            Node unparked = UnparkedMemoryAddress(value);
            if (!ReferenceEquals(unparked, value)) frame = InvokerCarriesFrame(unparked, cache, active);
            else if (value.In.Length == 1 && InvokerFrame(value.In[0], out int slot))
                frame = _fn.Blocks.SelectMany(b => b.Nodes).Any(store => !store.Dead && store.Op == Op.Store && store.In.Length == 2 &&
                    InvokerFrame(store.In[0], out int written) && (long)written < (long)slot + value.Type.Bytes() &&
                    (long)slot < (long)written + store.In[1].Type.Bytes() && InvokerCarriesFrame(store.In[1], cache, active));
        }
        else if (!frame && value.Op is not (Op.Param or Op.Const or Op.SlotValue or Op.Proj or Op.Idiom))
            frame = value.In.Any(input => InvokerCarriesFrame(input, cache, active));
        active.Remove(value); cache[value] = frame; return frame;
    }

    private bool PrivateConstrainedScratch(InvokerProtocol protocol, IReadOnlyDictionary<Node, InvokerProtocol> protocols)
    {
        if (ConstrainedScratchUnused(protocol)) return true;
        Node scratch = UnparkedMemoryAddress(protocol.Scratch!);
        if (!_invokerRegions.TryGetValue(scratch, out InvokerRegion? region) || !region.Box ||
            !ReferenceEquals(region.Type, protocol.Constraint)) return false;
        if (_privateInvokerScratch.TryGetValue(scratch, out bool proved)) return proved;
        bool safe = Prove();
        _privateInvokerScratch[scratch] = safe;
        return safe;

        bool Prove()
        {
            var frameCache = new Dictionary<Node, bool>();
            var scratchCache = new Dictionary<Node, bool>();
            bool Carries(Node value, HashSet<Node> active)
            {
                if (ReferenceEquals(value, scratch)) return true;
                if (_invokerRegions.ContainsKey(value)) return false; // a different disjoint allocation
                if (scratchCache.TryGetValue(value, out bool known)) return known;
                if (active.Count > 128 || !active.Add(value)) return true;
                bool found = false;
                if (value.Op == Op.Load)
                {
                    Node unparked = UnparkedMemoryAddress(value);
                    if (!ReferenceEquals(unparked, value)) found = Carries(unparked, active);
                    else if (value.In.Length == 1 && InvokerFrame(value.In[0], out int slot))
                        found = _fn.Blocks.SelectMany(b => b.Nodes).Any(store => !store.Dead && store.Op == Op.Store && store.In.Length == 2 &&
                            InvokerFrame(store.In[0], out int written) && (long)written < (long)slot + value.Type.Bytes() &&
                            (long)slot < (long)written + store.In[1].Type.Bytes() && Carries(store.In[1], active));
                }
                else if (value.Op is not (Op.Param or Op.Const or Op.SlotValue or Op.Proj or Op.Idiom))
                    found = value.In.Any(input => Carries(input, active));
                active.Remove(value); scratchCache[value] = found; return found;
            }
            foreach (Node node in _fn.Blocks.SelectMany(b => b.Nodes.Concat(b.Phis)))
            {
                if (node.Dead) continue;
                if (node.Op is Op.Call or Op.TailCall)
                {
                    if (node.Aux is not CallInfo info || info.Slots.Count != node.In.Length) return false;
                    for (int i = 0; i < node.In.Length; i++)
                    {
                        if (InvokerInputReach(node, i, protocols) == 0) continue;
                        Node input = node.In[i];
                        if (InvokerFrame(input, out _)) continue; // every fixed-frame byte is above these regions
                        if (InvokerRegionAddress(input, out Node? allocation, out long offset))
                        {
                            if (ReferenceEquals(allocation, scratch))
                            {
                                if (offset != 0 || info.Slots[i] is not { Kind: ArgSlotKind.IntReg, Index: 2 } ||
                                    !protocols.TryGetValue(node, out InvokerProtocol? consumer) ||
                                    !ReferenceEquals(consumer.Constraint, region.Type)) return false;
                            }
                            else if (offset != 0 || !InvokerDynamicRangeIsDisjoint(node, i, protocols)) return false;
                        }
                        else if (InvokerCarriesFrame(input, frameCache, [])) return false;
                    }
                    continue;
                }
                if (node.Op is Op.Load or Op.Store && node.In.Length != 0 && !InvokerFrame(node.In[0], out _))
                {
                    if (InvokerRegionAddress(node.In[0], out Node? allocation, out long offset))
                    {
                        if (ReferenceEquals(allocation, scratch)) return false; // native scratch writes must have no reader
                        InvokerRegion other = _invokerRegions[allocation!];
                        var size = _p.Layouts.SizeOf(other.Type);
                        int width = node.Op == Op.Load ? node.Type.Bytes() : node.In[1].Type.Bytes();
                        long capacity = size.Known && size.Size > 0 ? (long)size.Size + (other.Box ? 2 * _ptr : 0) : other.Box ? 2 * _ptr : 0;
                        if (width <= 0 || offset < 0 || offset > capacity - width) return false;
                    }
                    else if (InvokerCarriesFrame(node.In[0], frameCache, [])) return false;
                }
                if (node.Op == Op.Store && node.In.Length == 2 && InvokerCarriesFrame(node.In[1], frameCache, []) &&
                    !InvokerFrame(node.In[0], out _)) return false;
                for (int i = 0; i < node.In.Length; i++)
                {
                    if (!Carries(node.In[i], [])) continue;
                    if (node.Op == Op.Add && node.In.Length == 2 && node.In[1 - i].IsConst) continue;
                    if (node.Op == Op.Sub && i == 0 && _invokerRegions.ContainsKey(node)) continue;
                    if (node.Op == Op.Store && i == 1 && InvokerFrame(node.In[0], out _)) continue;
                    if (node.Op == Op.Phi && InvokerRegionAddress(node, out Node? merged, out long offset) &&
                        node.In.All(n => InvokerRegionAddress(n, out Node? next, out long nextOffset) &&
                            ReferenceEquals(merged, next) && offset == nextOffset)) continue;
                    return false;
                }
            }
            return true;
        }
    }
}

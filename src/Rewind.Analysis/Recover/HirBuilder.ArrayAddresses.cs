using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    internal sealed record ArrayAddressPhiPlan(SzArraySig ArrayType, int ElementSize, long Offset);
    internal IReadOnlyDictionary<Node, ArrayAddressPhiPlan>? KnownArrayAddressPhis { get; init; }
    internal Dictionary<Node, ArrayAddressPhiPlan> ArrayAddressPhis { get; } = [];
    internal bool ArrayAddressPhisRefined { get; private set; }
    private readonly Dictionary<Node, HVar> _arrayPhiOwners = [];
    private readonly Dictionary<Node, Dictionary<int, SArrayAddress>> _arrayPhiInputs = [];

    private int FixedArrayElementSize(SzArraySig type)
    {
        TypeSig element = type.ElementType;
        return Nameable(element) && !Open(element) &&
            (!element.ContainsGenericParameter || RuntimeIndependentStorage(element)) &&
            _p.Layouts.SizeOf(element) is { Known: true, Size: > 0 } size ? size.Size : 0;
    }

    private HExpr AddArrayIndex(HExpr index, long constant)
    {
        if (constant == 0) return index;
        if (index is HConst { Value: long value }) return new HConst(unchecked(value + constant), _long);
        return new HBinary(HBinaryOp.Add, new HConv(HConvKind.I8, index) { Type = _long },
            new HConst(constant, _long)) { Type = _long };
    }

    private HExpr AddArrayIndex(HExpr first, HExpr second)
    {
        if (first is HConst { Value: 0L }) return second;
        if (second is HConst { Value: 0L }) return first;
        return new HBinary(HBinaryOp.Add, new HConv(HConvKind.I8, first) { Type = _long },
            new HConv(HConvKind.I8, second) { Type = _long }) { Type = _long };
    }

    private SArrayAddress? DeferredArrayAddress(AddressParts parts)
    {
        SArrayAddress? prior = parts.BaseSem as SArrayAddress;
        HExpr? array = prior?.Array;
        SzArraySig? type = prior?.ArrayType;
        if (parts.BaseSem is SVal { Type: SzArraySig direct } value) (array, type) = (value.Expr, direct);
        else if (parts.BaseSem is SNewObject { Type: SzArraySig created } made)
            (array, type) = (new HLocal(made.Variable) { Type = created }, created);
        if (array == null || type == null || parts.Scale < 0 || !Nameable(type) || Open(type)) return null;
        HExpr index = prior?.Index ?? new HConst(0L, _long);
        if (parts.Index != null)
        {
            int elementSize = FixedArrayElementSize(type);
            HExpr? added;
            if (elementSize > 0)
            {
                if (parts.Scale == elementSize) added = WideIndexValue(parts.Index);
                else if (parts.Scale == 1 && UnwrapScaledByteOffset(parts.Index, elementSize, out Node? elemIndex, out long extraOffset))
                {
                    parts = parts with { Offset = unchecked(parts.Offset + extraOffset) };
                    added = WideIndexValue(elemIndex);
                }
                else added = ScaledIndex(parts.Index, parts.Scale, elementSize);
            }
            else if (parts.Scale == 1 && RuntimeSizeOf(parts.Index) is { } stride && stride.Key == type.ElementType.Key)
                added = new HConst(1L, _long);
            else added = RuntimeArrayElementPlace(array, type.ElementType,
                parts with { Offset = _header + 2 * _ptr }, -1, prior == null ? parts.Base : prior.OwnerNode)
                is PLocation { Location: HElement runtime } ? runtime.Index : null;
            if (added == null) return null;
            index = AddArrayIndex(index, added);
        }
        return new SArrayAddress(array, type, index, unchecked((prior?.Offset ?? 0) + parts.Offset),
            prior?.OwnerNode ?? (prior == null ? parts.Base : null), prior?.OwnerIdentity ?? parts.Base);
    }

    // Handles a materialized pure byte displacement such as `t = (long)i * 44 + 32` added to
    // an array reference (common for RaycastHit[] loops where the offset is shared across accesses).
    private bool UnwrapScaledByteOffset(Node node, int elementSize, out Node index, out long constantOffset)
    {
        index = null!;
        constantOffset = 0;
        if (elementSize <= 0 || node.Dead || node.Type != VT.I64) return false;
        long total = 0;
        Node? found = null;
        var pending = new Stack<(Node Node, long Scale)>();
        pending.Push((node, 1));
        int budget = 32;
        while (pending.Count > 0)
        {
            if (--budget < 0) return false;
            var (cur, k) = pending.Pop();
            if (cur.Dead || cur.Type != VT.I64) return false;
            if (cur.IsConst)
            {
                try { total = checked(total + checked(IrBuilder.SImm(cur) * k)); }
                catch (OverflowException) { return false; }
                continue;
            }
            if (cur.Op == Op.Add && cur.In.Length == 2)
            { pending.Push((cur.In[0], k)); pending.Push((cur.In[1], k)); continue; }
            if (cur.Op == Op.Sub && cur.In.Length == 2)
            { pending.Push((cur.In[0], k)); pending.Push((cur.In[1], unchecked(-k))); continue; }
            if (cur.Op == Op.Mul && cur.In.Length == 2 && (cur.In[0].IsConst || cur.In[1].IsConst))
            {
                int ci = cur.In[1].IsConst ? 1 : 0;
                try { pending.Push((cur.In[1 - ci], checked(k * IrBuilder.SImm(cur.In[ci])))); }
                catch (OverflowException) { return false; }
                continue;
            }
            if (cur.Op == Op.Shl && cur.In.Length == 2 && cur.In[1].IsConst && cur.In[1].UImm < 32)
            {
                try { pending.Push((cur.In[0], checked(k << (int)cur.In[1].UImm))); }
                catch (OverflowException) { return false; }
                continue;
            }
            if (k != elementSize || found != null) return false;
            if (cur.Op is not (Op.ZExt or Op.SExt or Op.Phi or Op.Param or Op.Trunc)) return false;
            found = cur;
        }
        if (found == null) return false;
        index = found;
        constantOffset = total;
        return true;
    }

    // The object header is accounted for only at a real memory access. In particular, an intermediate
    // array + i*stride is not &array[i - header/stride], which might throw before a later +header.
    private Place DeferredArrayPlace(SArrayAddress address, int size)
    {
        int dataOffset = _header + 2 * _ptr;
        if (address.Index is HConst { Value: 0L })
        {
            if (address.Offset == _header + _ptr) return new PArrayLength(address.Array);
            if (address.Offset == 0 && address.OwnerNode is { } owner) return new PObjKlass(owner);
            if (address.Offset >= 0 && address.Offset < dataOffset) return new PInternal("array header");
        }
        TypeSig elementType = address.ArrayType.ElementType;
        int elementSize = FixedArrayElementSize(address.ArrayType);
        long inside = 0, whole = 0;
        if (elementSize == 0)
        {
            if (address.Offset != dataOffset || size >= 0)
                return new PUnknown("fixed-width or partial access to a runtime-sized array element");
        }
        else
        {
            whole = Math.DivRem(unchecked(address.Offset - dataOffset), elementSize, out inside);
            if (inside < 0) { inside += elementSize; whole--; }
        }
        var element = new HElement { Array = address.Array, Index = AddArrayIndex(address.Index, whole), Type = elementType };
        if (inside == 0 && (size < 0 || size == elementSize || !IsStructType(elementType))) return new PLocation(element, elementType);
        if (elementSize > 0 && IsStructType(elementType))
        {
            if (size > 0 && size > elementSize - inside)
                return new PUnknown("array memory access crosses the proved element extent");
            return FieldPlace(element, elementType, (int)inside, size);
        }
        // Wide scalar array loads/stores already have their own exact-width snapshot/parts machinery.
        if (inside == 0 && size > elementSize && elementSize > 0) return new PLocation(element, elementType);
        return new PUnknown("partial array element access");
    }

    private SArrayAddress SnapshotArrayAddress(Node node, SArrayAddress address, bool looked)
    {
        var location = new HElement { Array = address.Array, Index = address.Index, Type = address.ArrayType.ElementType };
        if (!SnapshotReferenceAddress(node, new SRef(location, address.ArrayType.ElementType), looked, out SRef frozen) ||
            frozen.Location is not HElement captured)
        {
            HoldReferenceSnapshotProblem(node);
            return address;
        }
        if (!ReferenceEquals(address.Array, captured.Array)) RebindCapturedValue(node, address.Array, captured.Array);
        if (!ReferenceEquals(address.Index, captured.Index)) RebindCapturedValue(node, address.Index, captured.Index);
        return new SArrayAddress(captured.Array, address.ArrayType, captured.Index, address.Offset, address.OwnerNode, address.OwnerIdentity);
    }

    private bool DeclareArrayAddressPhi(Node phi)
    {
        if (KnownArrayAddressPhis == null || !KnownArrayAddressPhis.TryGetValue(phi, out ArrayAddressPhiPlan? plan)) return false;
        HVar owner = _h.NewLocal(plan.ArrayType, "array"), index = _h.NewLocal(_long, "index");
        _arrayPhiOwners[phi] = owner;
        _phiVar[phi] = index;
        _phiOfVar[owner] = phi;
        _phiOfVar[index] = phi;
        _sem[phi] = new SArrayAddress(new HLocal(owner) { Type = plan.ArrayType }, plan.ArrayType,
            new HLocal(index) { Type = _long }, plan.Offset, ownerIdentity: phi);
        return true;
    }

    private void RememberArrayAddressInput(Node phi, int way, Sem meaning)
    {
        if (meaning is not SArrayAddress address)
        {
            if (_arrayPhiInputs.TryGetValue(phi, out Dictionary<int, SArrayAddress>? previous)) previous.Remove(way);
            return;
        }
        if (!_arrayPhiInputs.TryGetValue(phi, out Dictionary<int, SArrayAddress>? inputs))
            _arrayPhiInputs[phi] = inputs = [];
        inputs[way] = address;
    }

    private bool ArrayAddressPhiIndex(SArrayAddress address, ArrayAddressPhiPlan plan, out HExpr index)
    {
        index = address.Index;
        if (address.ArrayType.Key != plan.ArrayType.Key || FixedArrayElementSize(address.ArrayType) != plan.ElementSize) return false;
        if (plan.ElementSize == 0) return address.Offset == plan.Offset;
        long whole = Math.DivRem(address.Offset, plan.ElementSize, out long inside);
        if (inside < 0) { inside += plan.ElementSize; whole--; }
        if (inside != plan.Offset) return false;
        index = AddArrayIndex(index, whole);
        return true;
    }

    private bool CopyArrayAddressPhi(Node phi, Node input, int way, List<HAssign> copies)
    {
        if (!_arrayPhiOwners.TryGetValue(phi, out HVar? owner) || KnownArrayAddressPhis == null ||
            !KnownArrayAddressPhis.TryGetValue(phi, out ArrayAddressPhiPlan? plan)) return false;
        if (!_phiInputs.TryGetValue(phi, out List<Node>? given)) _phiInputs[phi] = given = [];
        given.Add(input);
        Node? subject = _peekSubject;
        _peeking++;
        _peekSubject = input;
        try
        {
            Sem meaning = Eval(input);
            RememberArrayAddressInput(phi, way, meaning);
            HExpr array, index;
            if (meaning is SArrayAddress address && ArrayAddressPhiIndex(address, plan, out index) &&
                AddressIngredient(address.Array, 0) && AddressIngredient(index, 0)) array = address.Array;
            else
            {
                _peekSubject = phi;
                const string problem = "array address merge lacks a captured owner/index or exact byte alignment";
                Problem(problem);
                array = new HConst(null, plan.ArrayType);
                index = Site(new HOpaque("array_address") { Type = _long }, problem);
            }
            // Ordinary value copies only. No ldelema, field access, native pointer or array check is added.
            copies.Add(new HAssign(new HLocal(owner) { Type = plan.ArrayType }, array));
            copies.Add(new HAssign(new HLocal(_phiVar[phi]) { Type = _long }, new HConv(HConvKind.I8, index) { Type = _long }));
        }
        finally { _peekSubject = subject; _peeking--; }
        return true;
    }

    private void RefineArrayAddressPhis()
    {
        foreach (var (phi, inputs) in _arrayPhiInputs)
        {
            if (!_phiRead.Contains(phi) || phi.Dead || phi.Type != VT.I64 || phi.Block is not { } block ||
                !block.Phis.Contains(phi) || !_cfg.IsReachable(block) || phi.In.Length == 0 ||
                phi.In.Length != block.Preds.Count || block.Preds.Distinct().Count() != block.Preds.Count ||
                block.Preds.Any(pred => !_cfg.IsReachable(pred) || !pred.Succs.Contains(block)) ||
                phi.In.Any(input => input.Dead || input.Type != VT.I64) || !GroundedIndexGraph(phi)) continue;
            ArrayAddressPhiPlan? candidate = null;
            bool complete = true;
            for (int way = 0; way < phi.In.Length; way++)
            {
                if (ReferenceEquals(phi.In[way], phi)) continue;
                if (!inputs.TryGetValue(way, out SArrayAddress? address)) { complete = false; break; }
                int size = FixedArrayElementSize(address.ArrayType);
                long offset = address.Offset;
                if (size > 0) { offset %= size; if (offset < 0) offset += size; }
                var plan = new ArrayAddressPhiPlan(address.ArrayType, size, offset);
                if (candidate != null && candidate != plan) { complete = false; break; }
                candidate = plan;
            }
            if (complete && candidate != null) ArrayAddressPhis[phi] = candidate;
        }
        ArrayAddressPhisRefined = ArrayAddressPhis.Count != (KnownArrayAddressPhis?.Count ?? 0) ||
            ArrayAddressPhis.Any(pair => KnownArrayAddressPhis == null ||
                !KnownArrayAddressPhis.TryGetValue(pair.Key, out ArrayAddressPhiPlan? prior) || prior != pair.Value);
    }
    private SArrayAddress? ArrayAddressOperand(Node node) => Eval(node) switch
    {
        SArrayAddress address => address,
        SVal { Type: SzArraySig type } value => new SArrayAddress(value.Expr, type, new HConst(0L, _long), 0, node),
        _ => null,
    };

    private static bool SameArrayOwner(SArrayAddress left, SArrayAddress right) =>
        left.ArrayType.Key == right.ArrayType.Key && left.OwnerIdentity != null &&
        ReferenceEquals(left.OwnerIdentity, right.OwnerIdentity);

    private HExpr ArrayByteDisplacement(SArrayAddress address)
    {
        if (address.Index is HConst { Value: 0L }) return new HConst(address.Offset, _long);
        int fixedSize = FixedArrayElementSize(address.ArrayType);
        HExpr size = fixedSize > 0 ? new HConst((long)fixedSize, _long)
            : new HConv(HConvKind.U8, new HTypeExpr(HTypeOp.SizeOf, address.ArrayType.ElementType, null) { Type = _uint }) { Type = _ulong };
        HExpr bytes = new HBinary(HBinaryOp.Mul, new HConv(HConvKind.I8, address.Index) { Type = _long }, size) { Type = _long };
        return address.Offset == 0 ? bytes : new HBinary(HBinaryOp.Add, bytes, new HConst(address.Offset, _long)) { Type = _long };
    }

    private Sem? ArrayAddressArithmetic(Node node)
    {
        if (node.Op != Op.Sub || node.Type != VT.I64 || node.In.Length != 2 ||
            _l.Normalization.CheckedArithmetic.Contains((Op.SubOvfS, node.In[0], node.In[1])) ||
            _l.Normalization.CheckedArithmetic.Contains((Op.SubOvfU, node.In[0], node.In[1]))) return null;
        SArrayAddress? left = ArrayAddressOperand(node.In[0]), right = ArrayAddressOperand(node.In[1]);
        if (left == null) return null;
        if (right != null)
            return SameArrayOwner(left, right) && left.OwnerIdentity is { Op: Op.Param } &&
                AddressIngredient(left.Array, 0) && AddressIngredient(right.Array, 0)
                ? new SVal(new HBinary(HBinaryOp.Sub,
                    ArrayByteDisplacement(left), ArrayByteDisplacement(right)) { Type = _long }) : null;
        return DeferredArrayAddress(Decompose(node));
    }

    private Sem? ArrayAddressComparison(Node node)
    {
        if (node.Op is not (Op.CmpEq or Op.CmpNe) || node.In.Length != 2 ||
            ArrayAddressOperand(node.In[0]) is not { } left || ArrayAddressOperand(node.In[1]) is not { } right ||
            !SameArrayOwner(left, right) || left.OwnerIdentity is not { Op: Op.Param } ||
            !AddressIngredient(left.Array, 0) || !AddressIngredient(right.Array, 0)) return null;
        // A native parameter owner is a plain value: cancelling it cannot discard an observable memory
        // read. Equality/subtraction cancel that base modulo native width. Ordering still needs bounds.
        return new SVal(new HCompare(node.Op == Op.CmpEq ? HCompareOp.Eq : HCompareOp.Ne,
            ArrayByteDisplacement(left), ArrayByteDisplacement(right)) { Type = _bool });
    }

}

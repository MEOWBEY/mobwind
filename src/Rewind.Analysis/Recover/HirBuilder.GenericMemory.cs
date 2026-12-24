using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    /// <summary>
    /// The exact managed value whose size this node denotes. The metadata word and lossless widening
    /// qualify; signed widening additionally needs an independent positive int32 range proof.
    /// </summary>
    private TypeSig? RuntimeSizeOf(Node size)
    {
        if (size.Dead) return null;
        Node original = size;
        bool signed = original.Op == Op.SExt;
        if (original.Op is Op.ZExt or Op.SExt && original.Type == VT.I64 && original.In.Length == 1 && original.In[0].Type == VT.I32)
            original = original.In[0];
        if (original.Op != Op.Load || original.Type != VT.I32 || original.In.Length != 1) return null;
        TypeSig? Proved(TypeSig type) => !signed || RuntimeSignedSizeIsPositive(original, size, type) ? type : null;
        // The same immutable descriptor proof is available before block translation. Do not Eval an
        // arbitrary load just to ask what its size means: planning must not read mutable program state.
        if (original.Dead || !MetadataAddress(original.In[0], out Node? basis, out long offset)) return null;
        Sem? meaning = ResolveMetadata(basis!) ?? _sem.GetValueOrDefault(basis!);
        var address = new AddressParts(basis, meaning, offset, null, 0);
        if (meaning is SKlass klass)
        {
            if (RuntimeStackSize(original, address, klass.Type) != null) return Proved(klass.Type);
            if (klass.Type is SzArraySig array &&
                RuntimeTypeSizeRead(original, address, array.ElementType, _p.Klass.ElementSize) != null) return Proved(array.ElementType);
        }
        if (meaning is SObjKlass arrayClass && RuntimeArrayElementSize(original, address, arrayClass) is
            SVal { Expr: HTypeExpr { Op: HTypeOp.SizeOf } elementSize })
            return Proved(elementSize.Target);
        return null;
    }

    // LDRSW reads an int32 bit pattern, not a uint32 value. A valid small closed layout or a proved
    // reference slot has its high bit clear. For an unknown generic value layout, require a native
    // strictly-positive signed test of this very metadata read before the widening definition. Do not
    // erase the sign extension merely because the descriptor names some T.
    private bool RuntimeSignedSizeIsPositive(Node read, Node widened, TypeSig type)
    {
        if (_p.Layouts.SizeOf(type) is { Known: true, Size: > 0 } || RuntimeSizeReferenceType(type)) return true;
        if (_cfg == null || widened.Block == null || !_cfg.IsReachable(widened.Block)) return false;
        bool SignedWord(Node node) => !node.Dead && (ReferenceEquals(node, read) ||
            node is { Op: Op.SExt, Type: VT.I64, In.Length: 1 } && ReferenceEquals(node.In[0], read));
        foreach (Block block in _fn.Blocks)
        {
            if (ReferenceEquals(block, widened.Block) || !_cfg.IsReachable(block) ||
                block.Terminator is not { Op: Op.Branch, Dead: false, In.Length: 1 } branch || block.Succs.Count != 2 ||
                ReferenceEquals(block.Succs[0], block.Succs[1]) ||
                branch.In[0] is not { Dead: false, In.Length: 2 } comparison) continue;
            int way;
            if (comparison.Op == Op.CmpLtS && comparison.In[0].IsConstValue(0) && SignedWord(comparison.In[1])) way = 0;
            else if (comparison.Op == Op.CmpLeS && SignedWord(comparison.In[0]) && comparison.In[1].IsConstValue(0)) way = 1;
            else continue;
            Block positive = block.Succs[way];
            if (positive.Preds.Count == 1 && ReferenceEquals(positive.Preds[0], block) &&
                _cfg.Dominates(positive, widened.Block)) return true;
        }
        return false;
    }

    private static bool RuntimeSizeReferenceType(TypeSig type) => type switch
    {
        GenericParamSig parameter => (parameter.Parameter.Flags & GenericParam.ReferenceTypeConstraint) != 0,
        PrimitiveSig p => p.Element is Rewind.Runtime.Il2CppTypeEnum.Object or Rewind.Runtime.Il2CppTypeEnum.String,
        TypeDefSig or GenericInstSig => !type.IsValueType,
        SzArraySig or ArraySig => true,
        _ => false,
    };

    /// <summary>Either an exact closed layout size, or sizeof of this very type, including an owned T.</summary>
    private bool SizeMatchesWholeType(Node size, TypeSig type)
    {
        if (size.Dead || size.Type is not (VT.I32 or VT.I64)) return false;
        if (size.IsConst)
            return !Open(type) && _p.Layouts.SizeOf(type) is { Known: true, Size: > 0 } layout &&
                IrBuilder.SImm(size) == layout.Size;
        return RuntimeSizeType(type) && RuntimeSizeOf(size) is { } sized && sized.Key == type.Key;
    }

    /// <summary>
    /// An already typed complete storage location. The requested copy type must never manufacture a type
    /// for raw frame bytes, a numeric address, a partial field, or an unrelated typed pointer.
    /// </summary>
    private HExpr? WholeMemoryLocation(Node address, TypeSig type)
    {
        if (address.Dead || address.Type.Bytes() != _ptr || !RuntimeSizeType(type)) return null;
        switch (Eval(address))
        {
            case SArrayAddress array when DeferredArrayPlace(array, -1) is PLocation location && location.Type.Key == type.Key:
                return location.Location;
            case SRef reference when reference.Type.Key == type.Key && reference.Location.Type?.Key == type.Key:
                return reference.Location;
            case SVal { Type: ByRefSig byRef } value when byRef.ElementType.Key == type.Key:
                return new HDeref(value.Expr) { Type = type };
            case SVal { Type: PointerSig pointer } value when pointer.ElementType.Key == type.Key:
                return new HDeref(value.Expr) { Type = type };
            case SRuntimeBuffer buffer when buffer.Type.Key == type.Key:
                return new HLocal(buffer.Variable) { Type = type };
            case SFrame frame when !FrameConflicts.Contains(frame.Offset) && _frameTypes.TryGetValue(frame.Offset, out TypeSig? held) && held.Key == type.Key &&
                FramePlace(frame.Offset, -1) is PLocation whole && whole.Type.Key == type.Key:
                return whole.Location;
            default:
                return null;
        }
    }

    /// <summary>
    /// Shared generic code copies or clears one T with the runtime size of that T. The bytes need not be
    /// known at recovery time: typed assignment/default is exact for every valid instantiation, provided
    /// both storage identities are independently known and the size belongs to the same type.
    /// </summary>
    private bool TryEmitRuntimeSizedBlockOp(BlockOp op, ulong address)
    {
        if (!op.IsCopy && !op.Operand.IsConstValue(0)) return false;
        if (RuntimeSizeOf(op.Size) is not { } type) return false;
        if (WholeMemoryLocation(op.Destination, type) is { } target)
        {
            HExpr value;
            if (op.IsCopy)
            {
                if (WholeMemoryLocation(op.Operand, type) is not { } source) return false;
                value = source;
            }
            else value = DefaultOf(type);
            // One complete managed value is loaded before it is stored, so identical/overlapping storage does
            // not turn into a sequence of field writes that can overwrite a later source read.
            Emit(new HAssign(target, value), address);
            return true;
        }
        if (Open(type)) return false;
        if (IsReference(type))
        {
            if (op.IsCopy && WholeMemoryLocation(op.Operand, type) is { } refSrc &&
                IsFrameAddress(op.Destination, out int refFrame))
            {
                if (TryRefineZeroedReferenceFrameSlot(refFrame, type))
                    return false;
                if (_frameTypes.TryGetValue(refFrame, out TypeSig? heldRef) && heldRef.Key != type.Key)
                    FrameConflicts.Add(refFrame);
            }
            return false;
        }
        if (_p.Layouts.SizeOf(type) is { Known: true, Size: > 0 and <= BlockCopies.Largest } layout)
        {
            if (op.IsCopy && WholeMemoryLocation(op.Operand, type) is not null &&
                IsFrameAddress(op.Destination, out int valFrame))
            {
                if (TryRefineTypedFrameSlot(valFrame, type, layout.Size))
                    return false;
                if (_frameTypes.TryGetValue(valFrame, out TypeSig? heldVal) && heldVal.Key != type.Key)
                    FrameConflicts.Add(valFrame);
            }
            return op.IsCopy
                ? TryEmitCopy(op.Destination, op.Operand, layout.Size, address, quiet: false)
                : TryEmitFill(op.Destination, layout.Size, address, quiet: false);
        }
        return false;
    }

    // Exact byte extent of a runtime-sized Memcpy/Memset whose size descriptor resolves to a closed T.
    // Lets StackSplitting separate reused stack slots across Enumerator.Current copies.
    internal int RuntimeBlockExtent(Node call, int inputIndex)
    {
        if (call.Op is not (Op.Call or Op.TailCall)) return -1;
        if (BlockCopies.Of(call, _p.Helpers, tail: true) is not { } op) return -1;
        if (inputIndex != 0 && (!op.IsCopy || inputIndex != 1)) return -1;
        if (RuntimeSizeOf(op.Size) is not { } type || Open(type)) return -1;
        return _p.Layouts.SizeOf(type) is { Known: true, Size: > 0 and <= BlockCopies.Largest } layout
            ? layout.Size
            : -1;
    }

    internal bool RuntimeBlockWritesOnly(Node call, int inputIndex) =>
        inputIndex == 0 && RuntimeBlockExtent(call, inputIndex) > 0;

    internal bool RuntimeBlockReadsOnly(Node call, int inputIndex) =>
        inputIndex == 1 && RuntimeBlockExtent(call, inputIndex) > 0;

    private bool TryRefineTypedFrameSlot(int frameOffset, TypeSig type, int size, bool allowFirstFieldMatch = false)
    {
        if (FrameConflicts.Contains(frameOffset) || !Nameable(type) || Open(type)) return false;
        if (_frameTypes.TryGetValue(frameOffset, out TypeSig? held))
        {
            if (held.Key == type.Key) return false;
            bool sameSizePrimitive = held is PrimitiveSig { Element: Rewind.Runtime.Il2CppTypeEnum.I1 or Rewind.Runtime.Il2CppTypeEnum.U1 or Rewind.Runtime.Il2CppTypeEnum.I2 or Rewind.Runtime.Il2CppTypeEnum.U2 or Rewind.Runtime.Il2CppTypeEnum.I4 or Rewind.Runtime.Il2CppTypeEnum.U4 or Rewind.Runtime.Il2CppTypeEnum.I8 or Rewind.Runtime.Il2CppTypeEnum.U8 } &&
                _p.Layouts.SizeOf(held).Size == size;
            bool firstFieldMatch = allowFirstFieldMatch && MatchesFirstInstanceField(type, held);
            if (!sameSizePrimitive && !firstFieldMatch)
                return false;
        }
        if (_frameTypes.Any(p => p.Key != frameOffset && p.Key < (long)frameOffset + size &&
                frameOffset < (long)p.Key + Math.Max(1, _p.Layouts.SizeOf(p.Value).Size)))
            return false;
        if (RefinedFrameTypes.TryGetValue(frameOffset, out TypeSig? prior) && prior.Key == type.Key)
            return false;
        if (RefinedFrameTypes.Any(p => p.Key != frameOffset && p.Key < (long)frameOffset + size &&
                frameOffset < (long)p.Key + Math.Max(1, _p.Layouts.SizeOf(p.Value).Size)))
            return false;
        RefinedFrameTypes[frameOffset] = type;
        FrameTypesRefined = true;
        return true;
    }

    /// <summary>
    /// True when <paramref name="held"/> matches the unique instance field at offset 0 of closed value
    /// type <paramref name="owner"/> (e.g. a spilled KeyValuePair&lt;string, int&gt; whose slot was
    /// initially typed as its offset-0 string field).
    /// </summary>
    private bool MatchesFirstInstanceField(TypeSig owner, TypeSig held)
    {
        if (!owner.IsValueType || Open(owner) || owner.Definition is not { } def) return false;
        var lay = _p.Layouts.Of(owner);
        if (!lay.Known) return false;
        var atZero = lay.Fields.Where(f => !f.Field.IsStatic && !f.Field.IsLiteral && f.Offset == 0).ToArray();
        if (atZero.Length != 1) return false;
        TypeSig fieldType = atZero[0].Type ?? (owner is GenericInstSig inst && ReferenceEquals(inst.Definition, def)
            ? _m.Sigs.Substitute(atZero[0].Field.Type, inst.Arguments, [])
            : atZero[0].Field.Type);
        return fieldType.Key == held.Key;
    }

    // Shared generic code (e.g. List<T>.Enumerator.Current) copies a closed reference T via
    // memcpy(frame, &field, sizeof(T)) into a stack temporary that was only zero-initialized
    // (or had no prior frame type at all). Refine that temporary to T for the next build when
    // no conflicting frame type overlaps and no integer arithmetic uses loads from that slot.
    private bool TryRefineZeroedReferenceFrameSlot(int frameOffset, TypeSig refType)
    {
        if (FrameConflicts.Contains(frameOffset)) return false;
        if (_frameTypes.TryGetValue(frameOffset, out TypeSig? held) &&
            held is not PrimitiveSig { Element: Rewind.Runtime.Il2CppTypeEnum.I8 or Rewind.Runtime.Il2CppTypeEnum.U8 })
            return false;
        if (_frameTypes.Any(p => p.Key != frameOffset && p.Key < (long)frameOffset + _ptr &&
                frameOffset < (long)p.Key + Math.Max(1, _p.Layouts.SizeOf(p.Value).Size)))
            return false;
        if (RefinedFrameTypes.TryGetValue(frameOffset, out TypeSig? prior) && prior.Key == refType.Key)
            return false;
        if (RefinedFrameTypes.Any(p => p.Key != frameOffset && p.Key < (long)frameOffset + _ptr &&
                frameOffset < (long)p.Key + Math.Max(1, _p.Layouts.SizeOf(p.Value).Size)))
            return false;
        // Require every store to this slot to be zero (or an adjacent wide zero store).
        foreach (Block block in _fn.Blocks)
        foreach (Node node in block.Nodes)
        {
            if (node.Dead || node.Op != Op.Store || !IsFrameAddress(node.In[0], out int at)) continue;
            int w = node.In[1].Type.Bytes();
            if (at >= (long)frameOffset + _ptr || (long)at + w <= frameOffset) continue;
            if (!node.In[1].IsConstValue(0)) return false;
        }
        // Require no integer arithmetic on loads from this slot. Positive constant offsets
        // covering an actual field of refType used strictly as memory addresses are normal
        // instance field accesses (e.g. brain._c, node.x) rather than integer arithmetic.
        var layout = _p.Layouts.Of(refType);
        foreach (Block block in _fn.Blocks)
        foreach (Node node in block.Nodes)
        {
            if (node.Dead || node.Op != Op.Load || node.Type != VT.I64 ||
                !IsFrameAddress(node.In[0], out int at) || at != frameOffset) continue;
            if (_uses.TryGetValue(node, out List<Node>? users))
                foreach (Node user in users)
                {
                    if (user.Dead) continue;
                    if (user.Op == Op.Add && IsManagedFieldAddressAdd(user, node, layout)) continue;
                    if (user.Op is Op.Add or Op.Sub or Op.Mul or Op.DivS or Op.DivU or Op.RemS or Op.RemU
                        or Op.And or Op.Or or Op.Xor or Op.Shl or Op.ShrS or Op.ShrU or Op.Neg or Op.Not)
                        return false;
                }
        }
        RefinedFrameTypes[frameOffset] = refType;
        FrameTypesRefined = true;
        return true;
    }

    private bool IsManagedFieldAddressAdd(Node add, Node baseLoad, TypeLayout layout)
    {
        if (add.Op != Op.Add || add.In.Length != 2 || !layout.Known) return false;
        Node other;
        if (ReferenceEquals(add.In[0], baseLoad)) other = add.In[1];
        else if (ReferenceEquals(add.In[1], baseLoad)) other = add.In[0];
        else return false;
        if (!other.IsConst) return false;
        long off = IrBuilder.SImm(other);
        if (off < 0 || off >= layout.Size) return false;
        if (off != 0 && !layout.Fields.Any(f => f.Offset <= off && off < (long)f.Offset + Math.Max(1, f.Size)))
            return false;
        if (!_uses.TryGetValue(add, out List<Node>? consumers)) return true;
        foreach (Node consumer in consumers)
        {
            if (consumer.Dead) continue;
            if (consumer.Op is Op.Load or Op.Store && ReferenceEquals(consumer.In[0], add) &&
                (consumer.Op != Op.Store || !ReferenceEquals(consumer.In[1], add))) continue;
            if (consumer.Op is Op.Call or Op.TailCall or Op.CmpEq or Op.CmpNe) continue;
            return false;
        }
        return true;
    }

    private readonly Dictionary<Node, TypeSig> _runtimeSizeTypes = [];
}

using Rewind.Analysis.Abi;
using Rewind.Analysis.Arm64;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private NativeReadonlyFieldOffsets? _readonlyFieldOffsets;

    private bool OrdinaryFieldOffsetMemory(Node node, int size, bool load)
    {
        if (_ptr != 8 || _m.Image.Arch != Rewind.Binary.CpuArch.Arm64 || !_fn.OwnsCodeAddress(node.Addr) ||
            (node.Addr & 3) != 0 ||
            !_m.Image.TrySpan(node.Addr, 4, out _)) return false;
        A64Instruction instruction = A64Decoder.Decode(_m.Image.U32(node.Addr), node.Addr);
        return !instruction.Vector && instruction.Size == size &&
            instruction.Mode is A64Mode.Offset or A64Mode.RegOffset &&
            (load ? instruction.Op is A64Op.Ldr or A64Op.Ldp : instruction.Op is A64Op.Str or A64Op.Stp);
    }

    private NativeReadonlyFieldOffsets.FieldOffset? ReadonlyFieldOffset(Node index)
    {
        Node source = index;
        if (source.Op is Op.SExt or Op.ZExt && source.Type == VT.I64 && source.In.Length == 1 && source.In[0].Type == VT.I32)
            source = source.In[0];
        if (source.Op != Op.Load || source.Type != VT.I32 || source.In.Length != 1 ||
            !OrdinaryFieldOffsetMemory(source, 4, load: true)) return null;
        AddressParts fieldAddress = Decompose(source.In[0]);
        if (fieldAddress.Index != null || fieldAddress.BaseSem is not SStatics { Type: { } type } ||
            type is GenericInstSig || type.ContainsGenericParameter) return null;
        FieldSlot[] fields = _p.Layouts.Statics(type).Where(slot => slot.Offset == fieldAddress.Offset && slot.Size == 4).ToArray();
        if (fields.Length != 1) return null;
        return (_readonlyFieldOffsets ??= new NativeReadonlyFieldOffsets(_p)).For(fields[0].Field);
    }

    // The index stays the actual captured readonly-field value. Only its independently proved
    // field identity supplies a typed, contained view; neither the load nor the cctor is folded away.
    private Place? ReadonlyFieldOffsetPlace(Node address, AddressParts parts, int size, Node? memoryOperation)
    {
        if (parts.Index == null || parts.Scale != 1 || parts.Offset != 0 || parts.Base == null ||
            size >= 0 && size is not (1 or 2 or 4 or 8) ||
            ReadonlyFieldOffset(parts.Index) is not { } reflected ||
            _p.Layouts.Of(reflected.Owner) is not { Known: true, Size: > 0 } declared) return null;
        FieldSlot[] originalFields = declared.Fields.Where(slot => ReferenceEquals(slot.Field, reflected.Field)).ToArray();
        if (originalFields.Length != 1) return null;
        FieldSlot original = originalFields[0];
        if (size >= 0 && size != original.Size || original.Size is not (1 or 2 or 4 or 8)) return null;
        Node at = memoryOperation ?? address;
        if (memoryOperation != null && (memoryOperation.Op != Op.Load ||
            !OrdinaryFieldOffsetMemory(memoryOperation, original.Size, load: true))) return null;
        if (memoryOperation == null && (!_uses.TryGetValue(address, out List<Node>? uses) || uses.Count == 0 ||
            uses.Any(use => use.Op != Op.Load || use.In.Length != 1 || !ReferenceEquals(use.In[0], address) ||
                use.Type.Bytes() != original.Size || !OrdinaryFieldOffsetMemory(use, original.Size, load: true)))) return null;

        HExpr? location = null;
        int? frameAt = null;
        bool learnFrame = false;
        TypeSig held;
        if (parts.BaseSem is SRef reference)
        {
            location = reference.Location; held = reference.Type;
            if (!StableStorageAddress(location, 0)) return null;
        }
        else if (parts.BaseSem is SFrame frame)
        {
            if (FrameConflicts.Contains(frame.Offset)) return null;
            if (!_frameTypes.TryGetValue(frame.Offset, out TypeSig? known))
            {
                known = ReadonlyOffsetParameterCopy(frame.Offset, address, at, reflected.Owner.Definition!);
                if (known == null) return null;
                learnFrame = true;
            }
            held = known;
            frameAt = frame.Offset;
        }
        else return null;
        if (!held.IsValueType || !ReferenceEquals(held.Definition, reflected.Owner.Definition) ||
            !RuntimeIndependentStorage(held, unmanaged: true) || !RuntimeIndependentStorage(reflected.Owner, unmanaged: true) ||
            _p.Layouts.Of(held) is not { Known: true, Size: > 0 } actual || actual.Size != declared.Size ||
            actual.Fields.Length != declared.Fields.Length) return null;
        // A lookup on one closed instantiation may describe another only when every field's
        // extent is unchanged. An inline T or canonical-placeholder layout cannot pass this gate.
        foreach (FieldSlot slot in declared.Fields)
            if (actual.Fields.Count(other => ReferenceEquals(other.Field, slot.Field) &&
                other.Offset == slot.Offset && other.Size == slot.Size) != 1) return null;
        FieldSlot[] selected = actual.Fields.Where(slot => ReferenceEquals(slot.Field, reflected.Field)).ToArray();
        if (selected.Length != 1 || selected[0].Offset < 0 || selected[0].Size != original.Size ||
            selected[0].Offset > actual.Size - original.Size || !RuntimeIndependentStorage(selected[0].Type, unmanaged: true)) return null;
        if (frameAt is int offset)
        {
            if (learnFrame)
            {
                _frameTypes[offset] = held;
                RefinedFrameTypes[offset] = held;
                FrameTypesRefined = true;
            }
            location = new HLocal(FrameVar(offset, held)) { Type = held };
        }
        if (location == null) return null;
        TypeSig fieldType = selected[0].Type;
        HExpr origin = new HAddressOf(location) { Type = _m.Sigs.ByRef(held) };
        HExpr displacement = new HConv(HConvKind.I, IntValue(parts.Index)) { Type = _nint };
        HExpr pointer = new HBinary(HBinaryOp.Add, origin, displacement) { Type = _m.Sigs.ByRef(fieldType) };
        return new PLocation(new HDeref(pointer) { Type = fieldType, Unaligned = true }, fieldType);
    }

    // A by-value aggregate may only be in its incoming registers and the private copy made at
    // entry. Prove that complete copy independently of the later field access; the field's width
    // never establishes the surrounding object. All original stores remain for normal HIR recovery.
    private TypeSig? ReadonlyOffsetParameterCopy(int start, Node address, Node at, TypeDef expected)
    {
        if (_fn.TryRegions.Count != 0 || at.Block == null || !_position.TryGetValue(at, out int usePosition) ||
            !_fn.Params.TryGetValue(_fn.Regs.StackPointer, out Node? stackPointer)) return null;
        foreach (AbiParam parameter in _abi.Params)
        {
            if (parameter.Role != ParamRole.Argument || parameter.Type is not { } type ||
                !ReferenceEquals(type.Definition, expected) || !type.IsValueType ||
                !RuntimeIndependentStorage(type, unmanaged: true) ||
                _p.Layouts.SizeOf(type) is not { Known: true, Size: 8 or 16 } size ||
                parameter.Size != size.Size || parameter.Count != size.Size / 8 ||
                parameter.Pass is not (PassKind.Integer or PassKind.IntegerPair) ||
                start >= 0 || (long)start + size.Size > 0) continue;
            var stores = new HashSet<Node>();
            bool complete = true;
            for (int part = 0; part < size.Size / 8; part++)
            {
                int register = _fn.Regs.IntRegisterOf(parameter.Position + part);
                if (register < 0 || register >= _fn.Regs.IntArgs.Length ||
                    !_fn.Params.TryGetValue(_fn.Regs.IntArgs[register], out Node? input)) { complete = false; break; }
                Node[] writes = _fn.Blocks.SelectMany(block => block.Nodes).Where(node => !node.Dead &&
                    node.Op == Op.Store && node.In.Length == 2 && node.In[1].Type == VT.I64 &&
                    ReferenceEquals(node.In[1], input) && IsFrameAddress(node.In[0], out int offset) &&
                    offset == start + part * 8).ToArray();
                if (writes.Length != 1 || writes[0].Block is not { } block || !_cfg.Dominates(block, at.Block) ||
                    !_position.TryGetValue(writes[0], out int defined) || ReferenceEquals(block, at.Block) && defined >= usePosition ||
                    !OrdinaryFieldOffsetMemory(writes[0], 8, load: false)) { complete = false; break; }
                stores.Add(writes[0]);
            }
            if (!complete) continue;
            var frameValues = new HashSet<Node> { stackPointer };
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (Node node in _fn.Blocks.SelectMany(block => block.Phis.Concat(block.Nodes)))
                    if (!node.Dead && node.Op is not (Op.Load or Op.Call or Op.Proj) && node.Type == VT.I64 &&
                        node.In.Any(frameValues.Contains)) grew |= frameValues.Add(node);
            }
            bool privateCopy = true;
            foreach (Node node in _fn.Blocks.SelectMany(block => block.Phis.Concat(block.Nodes)))
            {
                if (node.Dead) continue;
                if (node.Op == Op.Store && node.In.Length == 2 && frameValues.Contains(node.In[1]) ||
                    node.Op is Op.Call or Op.TailCall or Op.Return && node.In.Any(frameValues.Contains)) { privateCopy = false; break; }
                if (node.Op is not (Op.Load or Op.Store) || node.In.Length == 0 || !frameValues.Contains(node.In[0])) continue;
                if (ReferenceEquals(node.In[0], address) && node.Op == Op.Load) continue;
                int width = node.Op == Op.Load ? node.Type.Bytes() : node.In[1].Type.Bytes();
                if (!IsFrameAddress(node.In[0], out int offset) || width <= 0) { privateCopy = false; break; }
                if (node.Op == Op.Store && offset < (long)start + size.Size && start < (long)offset + width && !stores.Contains(node))
                { privateCopy = false; break; }
            }
            if (privateCopy && !_frameTypes.Any(pair => pair.Key < (long)start + size.Size &&
                start < (long)pair.Key + Math.Max(1, _p.Layouts.SizeOf(pair.Value).Size) &&
                !(pair.Key >= start && (long)pair.Key + Math.Max(1, _p.Layouts.SizeOf(pair.Value).Size) <= (long)start + size.Size &&
                    IsNumber(pair.Value)))) return type;
        }
        return null;
    }
}

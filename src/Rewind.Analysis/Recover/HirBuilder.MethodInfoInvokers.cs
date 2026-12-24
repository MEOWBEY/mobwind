using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // Modern IL2CPP InvokerMethod is void(code, MethodInfo*, this, void** args, void* result).
    // It is not the native ABI of the managed callee. Value arguments are payload pointers;
    // reference arguments are object values; byrefs are addresses. See Runtime::InvokeConvertArgs.
    private sealed record InvokerProtocol(SMethod Method, int ReceiverPosition, int ArgumentPosition, int ResultPosition,
        TypeSig? Constraint = null, Node? Scratch = null);
    private sealed record InvokerStorage(TypeSig Type, HExpr? Location, int? Frame);
    private sealed record InvokerArgument(Node Store, TypeSig Type, InvokerStorage? Storage, HExpr? Value, bool ByRef);
    private sealed record InvokerPlan(Node Call, InvokerProtocol Protocol, int Table, InvokerArgument[] Arguments,
        InvokerStorage? ReceiverStorage, HExpr? ReceiverValue, InvokerStorage? Result);
    private sealed record InvokerCapture(HVar Variable, HExpr? Expression, Node? Value);
    private readonly Dictionary<Node, HCall> _methodInfoInvokers = [];
    private readonly Dictionary<Node, HExpr> _methodInfoInvokerResults = [];
    private readonly Dictionary<Node, InvokerCapture> _methodInfoInvokerStores = [];

    private InvokerProtocol? MethodInfoInvoker(Node call)
    {
        if (_ptr != 8 || _m.Version < Rewind.Metadata.MetaVersion.V29_0 ||
            _m.Image.Format != ImageFormat.Elf || _m.Image.Arch != CpuArch.Arm64 ||
            call.Op != Op.Call || call.Aux is not CallInfo { Indirect: true, Intrinsic: null, NoReturn: false } || call.In.Length == 0 ||
            call.In[0] is not { Op: Op.Load } target || !OrdinaryMetadataPointerLoad(target) ||
            !MetadataAddress(target.In[0], out Node? record, out long offset) || offset != 2 * _ptr ||
            ResolveMetadata(record!) is not SMethod method || IntAt(call, 0) is not { } code ||
            IntAt(call, 1) is not { } passedRecord || ResolveMetadata(passedRecord) is not SMethod passed ||
            !SameMetadata(method, passed) || code is not { Op: Op.Load, In.Length: 1 } ||
            !OrdinaryMetadataPointerLoad(code) || !MetadataAddress(code.In[0], out Node? codeRecord, out long codeOffset) ||
            codeOffset != 0 || ResolveMetadata(codeRecord!) is not SMethod direct || !SameMetadata(method, direct))
            return null;
        var info = (CallInfo)call.Aux;
        if (info.Slots.Count != call.In.Length || Enumerable.Range(0, 5).Any(r =>
            info.Slots.Count(s => s.Kind == ArgSlotKind.IntReg && s.Index == r) != 1)) return null;
        TypeSig[] classes = method.Inst?.ClassArguments ?? [], methods = method.Inst?.MethodArguments ?? [];
        if (classes.Length != method.Method.DeclaringType.GenericParameters.Length ||
            methods.Length != method.Method.GenericParameters.Length || classes.Any(Open) || methods.Any(Open) ||
            method.Method.IsAbstract || (method.Method.Flags & MethodDef.PInvokeImpl) != 0)
            return null;
        return new(method, 2, 3, 4);
    }

    private bool InvokerFrame(Node node, out int at)
    {
        at = 0;
        if (node.Type == VT.I64 && _sem.TryGetValue(node, out Sem? held) && held is SFrame known)
        { at = known.Offset; return true; }
        if (node.Type == VT.I64 && StackOffsetOf(node, 0) is int proved) { at = proved; return true; }
        if (node.Type != VT.I64 || !_fn.Params.TryGetValue(_fn.Regs.StackPointer, out Node? sp)) return false;
        var pending = new Stack<Node>(); pending.Push(node);
        long offset = 0; int bases = 0, budget = 64;
        while (pending.TryPop(out Node? part))
        {
            if (--budget < 0 || part.Dead || part.Type != VT.I64) return false;
            if (ReferenceEquals(part, sp)) bases++;
            else if (part.IsConst)
            {
                try { offset = checked(offset + IrBuilder.SImm(part)); } catch (OverflowException) { return false; }
            }
            else if (part.Op == Op.Add && part.In.Length == 2)
            { pending.Push(part.In[0]); pending.Push(part.In[1]); }
            else return false;
        }
        if (bases != 1 || offset is < int.MinValue or > int.MaxValue) return false;
        at = (int)offset; return true;
    }

    private bool InvokerWordStore(Node node)
    {
        if (node.Op != Op.Store || node.In.Length != 2 || node.In[0].Type != VT.I64 ||
            node.In[1].Type != VT.I64 || !_fn.OwnsCodeAddress(node.Addr) ||
            (node.Addr & 3) != 0 || !_m.Image.TrySpan(node.Addr, 4, out _)) return false;
        uint word = _m.Image.U32(node.Addr) & 0xFFC00000u;
        return word is 0xF9000000u or 0xA9000000u; // STR X / ordinary offset STP X, never atomic/writeback.
    }

    private InvokerStorage? InvokerStorageOf(Node pointer, TypeSig type)
    {
        if (pointer.Type != VT.I64 || Open(type) || !Nameable(type)) return null;
        pointer = UnparkedMemoryAddress(pointer);
        if (KnownInvokerField(pointer, type) is { } field) return new(type, field, null);
        if (_sem.TryGetValue(pointer, out Sem? known))
        {
            HExpr? place = known switch
            {
                SRef r => AtStart(r.Location, r.Type, type),
                SVal { Expr: var value, Type: ByRefSig byRef } => AtStart(new HDeref(value) { Type = byRef.ElementType }, byRef.ElementType, type),
                _ => null,
            };
            if (place != null && ReferenceEquals(place.Type, type)) return new(type, place, null);
        }
        if (!InvokerFrame(pointer, out int at) || _p.Layouts.SizeOf(type) is not { Known: true, Size: > 0 } size ||
            BufferAddress(at) != null) return null;
        if (_frameTypes.TryGetValue(at, out TypeSig? held))
        {
            if (!ReferenceEquals(held, type)) return null;
        }
        else if (FrameObjectAt(at) != null) return null;
        // A real fixed-frame address plus the exact invoker signature proves the storage type.
        // Materialize it only after the entire call and private argument-vector lifetime are proved.
        foreach (var (otherAt, otherType) in _frameTypes)
        {
            if (otherAt == at && ReferenceEquals(otherType, type)) continue;
            var otherSize = _p.Layouts.SizeOf(otherType);
            if (otherAt >= (long)at + size.Size) continue;
            if (!otherSize.Known || otherSize.Size <= 0) return null;
            if ((long)otherAt < (long)at + size.Size && (long)at < (long)otherAt + otherSize.Size) return null;
        }
        return new(type, null, at);
    }

    private HField? KnownInvokerField(Node pointer, TypeSig wanted)
    {
        if (RuntimeStaticFieldProjection(pointer) is { } staticField && ReferenceEquals(staticField.Type, wanted)) return staticField;
        if (pointer is not { Op: Op.Proj, Imm: CallResult.IntReturn, In.Length: 1 } ||
            pointer.In[0] is not { Op: Op.Call, Aux: CallInfo { Indirect: false, Intrinsic: null } info } call ||
            _p.Helpers.At(info.Target) is not { Kind: HelperKind.GetInstanceFieldDataPointer, IntArgs: 2 } ||
            IntAt(call, 0) is not { } obj || IntAt(call, 1) is not { } descriptor ||
            GenericMemoryFieldInfo(descriptor) is not SFieldInfo field || field.Field.IsStatic || field.Field.IsLiteral)
            return null;
        TypeSig owner = field.DeclaringType ?? field.Field.DeclaringType.Sig;
        TypeSig type = owner is GenericInstSig generic
            ? _m.Sigs.Substitute(field.Field.Type, generic.Arguments, []) : field.Field.Type;
        if (!ReferenceEquals(type, wanted) || !_sem.TryGetValue(obj, out Sem? receiver)) return null;
        // Same receiver guard as the ordinary field helper: identity of the field never creates a
        // struct receiver from a number or untyped/dynamic stack address.
        HExpr? target = receiver switch
        {
            SRef r when InvokerValueType(owner) && ReferenceEquals(r.Type, owner) => r.Location,
            SVal v when InvokerReferenceType(owner) && ReferenceEquals(v.Type, owner) => v.Expr,
            SVal { Type: ByRefSig byRef } v when InvokerValueType(owner) && ReferenceEquals(byRef.ElementType, owner) => new HDeref(v.Expr) { Type = owner },
            _ => null,
        };
        return target == null ? null : new HField { Object = target, Field = field.Field, DeclaringType = owner, Type = type };
    }

    private static bool InvokerValueType(TypeSig type) => type is GenericParamSig parameter
        ? (parameter.Parameter.Flags & GenericParam.NotNullableValueTypeConstraint) != 0
        : type.IsValueType;
    private static bool InvokerReferenceType(TypeSig type) => type switch
    {
        GenericParamSig parameter => (parameter.Parameter.Flags & GenericParam.ReferenceTypeConstraint) != 0,
        PrimitiveSig p => p.Element is Rewind.Runtime.Il2CppTypeEnum.Object or Rewind.Runtime.Il2CppTypeEnum.String,
        TypeDefSig or GenericInstSig => !type.IsValueType,
        SzArraySig or ArraySig => true,
        _ => false,
    };
    private HExpr? InvokerReferenceValue(Node node, TypeSig type)
    {
        if (node.Type != VT.I64) return null;
        if (node.IsConstValue(0)) return new HConst(null, type);
        return _sem.TryGetValue(node, out Sem? known) && known is SVal { Expr: var value, Type: { } actual } &&
            ReferenceEquals(actual, type) && value is HArg or HLocal or HConst ? value : null;
    }

    private InvokerPlan? PrepareMethodInfoInvoker(Node call, InvokerProtocol protocol)
    {
        if (call.Block == null || Projections(call).Values.Any(n => !n.Dead && IsUsed(n))) return null;
        SMethod method = protocol.Method;
        TypeSig[] classes = method.Inst?.ClassArguments ?? [], methods = method.Inst?.MethodArguments ?? [];
        TypeSig owner = classes.Length == 0 ? method.Method.DeclaringType.Sig : _m.Sigs.GenericInst(method.Method.DeclaringType, classes);
        InvokerStorage? receiverStorage = null, result = null; HExpr? receiverValue = null;
        if (!method.Method.IsStatic)
        {
            if (IntAt(call, protocol.ReceiverPosition) is not { } receiver) return null;
            if (protocol.Constraint != null) receiverStorage = InvokerStorageOf(receiver, protocol.Constraint);
            else if (InvokerValueType(owner)) receiverStorage = InvokerStorageOf(receiver, owner);
            else if (InvokerReferenceType(owner)) receiverValue = InvokerReferenceValue(receiver, owner);
            if (receiverStorage == null && receiverValue == null) return null;
        }
        TypeSig resultType = _m.Sigs.Substitute(method.Method.ReturnType, classes, methods);
        if (Open(resultType) || !Nameable(resultType) || resultType is ByRefSig or PointerSig) return null;
        if (!resultType.IsVoid)
        {
            if (IntAt(call, protocol.ResultPosition) is not { } buffer || (result = InvokerStorageOf(buffer, resultType)) == null) return null;
        }
        int count = method.Method.Parameters.Length, table = 0;
        if (count > 64 || count != 0 && (IntAt(call, protocol.ArgumentPosition) is not { } args || !InvokerFrame(args, out table) ||
            (table & 7) != 0 || (long)table + count * _ptr > int.MaxValue)) return null;
        var stores = new Node?[count]; int missing = count;
        int position = call.Block.Nodes.IndexOf(call);
        for (int i = position - 1; i >= 0 && missing > 0; i--)
        {
            Node n = call.Block.Nodes[i];
            if (n.Dead) continue;
            if (n.Op == Op.Call) return null; // no unproved writer between the packing and this invocation
            if (n.Op != Op.Store || n.In.Length != 2) continue;
            if (!InvokerFrame(n.In[0], out int at)) return null;
            long rel = (long)at - table, end = rel + n.In[1].Type.Bytes();
            if (rel >= count * _ptr || end <= 0) continue;
            if (rel < 0 || rel % _ptr != 0 || !InvokerWordStore(n)) return null;
            int slot = (int)(rel / _ptr);
            if (stores[slot] == null) { stores[slot] = n; missing--; }
        }
        if (missing != 0) return null;
        var arguments = new InvokerArgument[count];
        for (int i = 0; i < count; i++)
        {
            Node store = stores[i]!; Node value = store.In[1];
            if (_pieceMembers.Contains(store) || _fillMembers.Contains(store)) return null;
            TypeSig type = _m.Sigs.Substitute(method.Method.Parameters[i].Type, classes, methods);
            if (Open(type) || !Nameable(type) || type.IsVoid || type is PointerSig) return null;
            bool byRef = type is ByRefSig;
            InvokerStorage? storage = byRef ? InvokerStorageOf(value, ((ByRefSig)type).ElementType)
                : InvokerValueType(type) ? InvokerStorageOf(value, type) : null;
            HExpr? reference = !byRef && InvokerReferenceType(type) ? InvokerReferenceValue(value, type) : null;
            bool referenceNode = reference != null || !byRef && InvokerReferenceType(type) &&
                ProvedInvokerReferenceArgument(value, type);
            if (!byRef && storage == null && !referenceNode && SharedAnyInvokerSource(call, store, type) is { } any)
                storage = InvokerStorageOf(any, type);
            if (storage == null && !referenceNode) return null;
            // The callee may write through a byref or to the result. It must not overwrite its own vector.
            if (storage?.Frame is int frame && _p.Layouts.SizeOf(storage.Type) is { Known: true, Size: > 0 } size &&
                (long)frame < (long)table + count * _ptr && (long)frame + size.Size > table) return null;
            arguments[i] = new(store, type, storage, reference, byRef);
        }
        foreach (InvokerStorage? storage in new[] { receiverStorage, result })
            if (storage?.Frame is int frame && _p.Layouts.SizeOf(storage.Type) is { Known: true, Size: > 0 } size &&
                count != 0 && (long)frame < (long)table + count * _ptr && (long)frame + size.Size > table) return null;
        return new(call, protocol, table, arguments, receiverStorage, receiverValue, result);
    }

    private int InvokerInputReach(Node call, int index, IReadOnlyDictionary<Node, InvokerProtocol> protocols)
    {
        if (call.Aux is not CallInfo info || info.Slots.Count != call.In.Length) return -1;
        if (index < 0 || index >= call.In.Length || info.Slots.Distinct().Count() != info.Slots.Count) return -1;
        if (BlockCopies.Access(call, index, _p.Helpers, out int bytes, out _, out _)) return bytes;
        int position = _fn.Regs.IntPositionOfSlot(info.Slots[index]);
        int Size(TypeSig type)
        {
            if (type.ContainsGenericParameter || FullySharedAbi.RuntimeSized(_m, type) ||
                !RuntimeIndependentStorage(type)) return -1;
            var size = _p.Layouts.SizeOf(type);
            return size.Known && size.Size > 0 ? size.Size : -1;
        }
        if (protocols.TryGetValue(call, out InvokerProtocol? protocol))
        {
            if (position < 0 || position > protocol.ResultPosition) return 0;
            SMethod method = protocol.Method;
            TypeSig[] classes = method.Inst?.ClassArguments ?? [], methods = method.Inst?.MethodArguments ?? [];
            if (position == protocol.ArgumentPosition) return checked(method.Method.Parameters.Length * _ptr);
            if (position == protocol.ResultPosition) return method.Method.ReturnType.IsVoid ? 0 : Size(_m.Sigs.Substitute(method.Method.ReturnType, classes, methods));
            if (protocol.Constraint != null && position == 2)
            {
                int boxSize = Size(protocol.Constraint);
                return ConstrainedScratchUnused(protocol) ? 0 : boxSize > 0 && boxSize <= int.MaxValue - 2 * _ptr ? boxSize + 2 * _ptr : -1;
            }
            if (position == protocol.ReceiverPosition && protocol.Constraint != null) return Size(protocol.Constraint);
            if (position == protocol.ReceiverPosition && method.Method.IsStatic) return 0;
            if (position == protocol.ReceiverPosition && method.Method.DeclaringType.IsValueType)
                return Size(classes.Length == 0 ? method.Method.DeclaringType.Sig : _m.Sigs.GenericInst(method.Method.DeclaringType, classes));
            return -1;
        }
        var abis = new List<MethodAbi>();
        if (ChosenCalls.TryGetValue(call, out var chosen) && chosen.Shift == 0 && chosen.Abi.Known)
            abis.Add(chosen.Abi);
        else if (info.Indirect)
        {
            // A neighboring ordinary MethodInfo.methodPointer call has its managed wrapper ABI.
            // The +8 virtual/adjustor entry and every unproved target retain unknown extent.
            if (call.In.Length == 0 || call.In[0] is not { Op: Op.Load } target ||
                !OrdinaryMetadataPointerLoad(target) || !MetadataAddress(target.In[0], out _, out long offset) || offset != 0 ||
                ResolveMetadata(target) is not SMethodCode code) return -1;
            TypeSig[] classes = code.Inst?.ClassArguments ?? [], methods = code.Inst?.MethodArguments ?? [];
            if (classes.Length != code.Method.DeclaringType.GenericParameters.Length ||
                methods.Length != code.Method.GenericParameters.Length || classes.Any(Open) || methods.Any(Open)) return -1;
            abis.Add(_p.Abi.For(code.Method, classes, methods));
        }
        else
        {
            CallTarget target = _p.Resolve(info.Target);
            if (target.Helper is { IntArgs: >= 0 } helper && (position < 0 || position >= helper.IntArgs)) return 0;
            if (target.Methods.Any(m => m.GenericParameters.Length != 0 || m.DeclaringType.GenericParameters.Length != 0)) return -1;
            abis.AddRange(target.Insts.Select(i => _p.Abi.For(i)));
            abis.AddRange(target.Methods.Select(m => _p.Abi.For(m, [], [])));
        }
        if (abis.Count == 0 || abis.Any(a => !a.Known) || position < 0) return -1;
        int extent = 0;
        foreach (MethodAbi abi in abis)
        {
            AbiParam? parameter = abi.Params.FirstOrDefault(p => position >= p.Position &&
                position < p.Position + (p.Pass == PassKind.IntegerPair ? Math.Max(1, p.Count) : 1));
            if (parameter == null) continue;
            int reach = parameter.Role == ParamRole.ReturnBuffer ? (abi.ReturnSize > 0 ? abi.ReturnSize : Size(abi.ReturnType))
                : parameter.Pass == PassKind.Indirect ? (parameter.Size > 0 ? parameter.Size : parameter.Type is { } indirect ? Size(indirect) : -1)
                : parameter.Type is ByRefSig byRef ? Size(byRef.ElementType)
                : parameter.Role == ParamRole.This && parameter.Type?.IsValueType == true ? Size(parameter.Type) : -1;
            if (reach <= 0) return -1;
            extent = Math.Max(extent, reach);
        }
        return extent;
    }

    private bool InvokerDynamicRangeIsDisjoint(Node call, int inputIndex, IReadOnlyDictionary<Node, InvokerProtocol> protocols,
        Node? provenSource = null)
    {
        Node original = UnparkedMemoryAddress(call.In[inputIndex]);
        Node address = UnparkedMemoryAddress(provenSource ?? original);
        // A constrained-call fake box is private scratch in the same monotonic allocation chain.
        // Only its actual x2 role accesses that region; another role of the same SSA is independent.
        if (_invokerRegions.TryGetValue(address, out InvokerRegion? region) && region.Box)
            return call.Aux is CallInfo scratchInfo && inputIndex < scratchInfo.Slots.Count &&
                scratchInfo.Slots[inputIndex] is { Kind: ArgSlotKind.IntReg, Index: 2 } &&
                protocols.TryGetValue(call, out InvokerProtocol? scratchProtocol) &&
                ReferenceEquals(scratchProtocol.Constraint, region.Type);
        // The allocator proof places this entire sizeof(T) object strictly below the lowest
        // fixed-frame address. Use its capacity only when this particular access is exactly that T.
        TypeSig? allocated = region?.Type;
        if (allocated == null && _genericFrameAddresses.Contains(address) && address.In.Length == 2)
            allocated = AlignedRuntimeSize(address.In[1]);
        if (allocated == null) return false;
        if (BlockCopies.Of(call, _p.Helpers, tail: true) is { } copy && SizeMatchesWholeType(copy.Size, allocated) &&
            (inputIndex == copy.DestinationInput && ReferenceEquals(UnparkedMemoryAddress(copy.Destination), original) ||
             copy.IsCopy && inputIndex == copy.OperandInput && ReferenceEquals(UnparkedMemoryAddress(copy.Operand), original))) return true;
        if (call.Aux is not CallInfo info || inputIndex >= info.Slots.Count) return false;
        int position = _fn.Regs.IntPositionOfSlot(info.Slots[inputIndex]);
        if (protocols.TryGetValue(call, out InvokerProtocol? protocol))
        {
            SMethod method = protocol.Method;
            TypeSig[] classes = method.Inst?.ClassArguments ?? [], methods = method.Inst?.MethodArguments ?? [];
            TypeSig? accessed = position == protocol.ResultPosition ? _m.Sigs.Substitute(method.Method.ReturnType, classes, methods)
                : position == protocol.ReceiverPosition && protocol.Constraint != null ? protocol.Constraint
                : position == protocol.ReceiverPosition && !method.Method.IsStatic && method.Method.DeclaringType.IsValueType
                    ? classes.Length == 0 ? method.Method.DeclaringType.Sig : _m.Sigs.GenericInst(method.Method.DeclaringType, classes) : null;
            return accessed != null && ReferenceEquals(accessed, allocated);
        }
        // A selected direct/shared managed call can also consume this whole T. Keep the actual
        // physical slot and its declared pointee; an open/ambiguous resolve candidate is insufficient.
        if (ChosenCalls.TryGetValue(call, out var chosen) && chosen.Shift == 0 && chosen.Abi.Known &&
            info.Slots.Count == call.In.Length && info.Slots.Count(slot => slot == info.Slots[inputIndex]) == 1)
        {
            AbiParam[] parameters = chosen.Abi.Params.Where(parameter => parameter.Position == position && parameter.Count == 1).ToArray();
            if (parameters.Length == 1)
            {
                AbiParam parameter = parameters[0];
                TypeSig? storage = parameter.Role == ParamRole.ReturnBuffer ? chosen.Abi.ReturnType
                    : parameter.Role == ParamRole.Argument && parameter.Pass == PassKind.Indirect ? parameter.Type
                    : parameter.Role == ParamRole.Argument && parameter.Type is ByRefSig reference ? reference.ElementType
                    : parameter.Role == ParamRole.This && parameter.Type?.IsValueType == true ? parameter.Type : null;
                if (storage != null && ReferenceEquals(storage, allocated)) return true;
            }
        }
        if (!info.Indirect && _p.Helpers.At(info.Target) is { Kind: HelperKind.GetInstanceFieldDataPointer or HelperKind.WriteInstanceFieldData } &&
            IntAt(call, 1) is { } descriptor && GenericMemoryFieldInfo(descriptor) is { } field &&
            !field.Field.IsStatic && !field.Field.IsLiteral && position == 0)
            return ReferenceEquals(field.DeclaringType ?? field.Field.DeclaringType.Sig, allocated);
        return false;
    }

    private bool PrivateInvokerVector(InvokerPlan plan, IReadOnlyDictionary<Node, InvokerProtocol> protocols)
    {
        if (plan.Arguments.Length == 0) return true;
        long start = plan.Table, end = start + plan.Arguments.Length * _ptr;
        // Follow provenance even after a constant adjustment leaves the vector's immediate interval.
        // This is the same conservative frame-range rule used by stack promotion: an unknown extent
        // can reach every byte above the passed address, never just the address's first byte.
        var derived = new Dictionary<Node, bool>();
        bool Derived(Node n, HashSet<Node> active)
        {
            if (derived.TryGetValue(n, out bool known)) return known;
            if (active.Count > 128 || !active.Add(n)) return true;
            bool found = InvokerFrame(n, out int at) && at >= start && at < end;
            if (!found && n.Op is not (Op.Param or Op.Const or Op.SlotValue or Op.Load or Op.Proj or Op.Idiom))
                found = n.In.Any(i => Derived(i, active));
            active.Remove(n); derived[n] = found; return found;
        }
        var frameValues = new Dictionary<Node, bool>();
        bool CarriesFrame(Node value, HashSet<Node> active) => InvokerCarriesFrame(value, frameValues, active);
        foreach (Block block in _fn.Blocks)
            foreach (Node node in block.Nodes.Concat(block.Phis))
            {
                if (node.Dead) continue;
                if (node.Op is Op.Call or Op.TailCall)
                {
                    if (node.Aux is not CallInfo callInfo || callInfo.Slots.Count != node.In.Length) return false;
                    for (int inputIndex = 0; inputIndex < node.In.Length; inputIndex++)
                    {
                        Node input = node.In[inputIndex];
                        int extent = InvokerInputReach(node, inputIndex, protocols);
                        if (extent == 0) continue;
                        if (!InvokerFrame(input, out int at))
                        {
                            if ((Derived(input, []) || CarriesFrame(input, [])) &&
                                !InvokerDynamicRangeIsDisjoint(node, inputIndex, protocols)) return false;
                            continue;
                        }
                        bool overlaps = extent < 0 ? at < end : (long)at < end && (long)at + extent > start;
                        // The same SSA node may also be this or the result buffer. Only this particular
                        // x3 role is the vector contract; its other roles are checked independently.
                        bool argvRole = protocols.TryGetValue(node, out InvokerProtocol? protocol) &&
                            callInfo.Slots[inputIndex].Kind == ArgSlotKind.IntReg &&
                            callInfo.Slots[inputIndex].Index == protocol.ArgumentPosition;
                        if (overlaps && !argvRole) return false;
                        if (argvRole && extent < 0) return false;
                    }
                    continue;
                }
                // Unknown arithmetic over any frame address may reach the vector even when its
                // syntactic base starts outside it. Parked addresses are followed by CarriesFrame.
                if (node.Op is Op.Load or Op.Store && node.In.Length != 0 &&
                    !InvokerFrame(node.In[0], out _) && CarriesFrame(node.In[0], [])) return false;
                if (node.Op == Op.Store && node.In.Length == 2 && CarriesFrame(node.In[1], []) &&
                    !InvokerFrame(node.In[0], out _)) return false; // a private address escapes into non-frame storage
                if (node.Op == Op.Return && node.In.Any(input => CarriesFrame(input, []))) return false;
                for (int i = 0; i < node.In.Length; i++)
                {
                    if (!Derived(node.In[i], [])) continue;
                    if (node.Op is Op.Load or Op.Store && i == 0)
                    {
                        if (!InvokerFrame(node.In[i], out _)) return false;
                        continue; // each packed store's complete later read/write lifetime is checked below
                    }
                    if (node.Op == Op.Add && node.In.Length == 2 && node.In[1 - i].IsConst) continue;
                    if (node.Op == Op.Phi && InvokerFrame(node, out int merged) &&
                        node.In.All(n => InvokerFrame(n, out int inputAt) && inputAt == merged)) continue;
                    return false; // a derived address is stored as data, returned, or ambiguously merged
                }
            }
        return true;
    }

    private bool InvokerStoreLifetime(Node store, IReadOnlyDictionary<Node, InvokerPlan> plans,
        IReadOnlyDictionary<Node, InvokerProtocol> protocols, InvokerExceptionFlow flow)
    {
        if (store.Block == null || !InvokerFrame(store.In[0], out int slot)) return false;
        var pending = new Stack<(Block Block, int At)>();
        var seen = new HashSet<(Block Block, int At)>();
        pending.Push((store.Block, store.Block.Nodes.IndexOf(store) + 1));
        while (pending.TryPop(out var point))
        {
            if (!seen.Add(point)) continue;
            bool overwritten = false;
            void PossibleHandlerObservation()
            {
                if (flow.Handlers.TryGetValue(point.Block, out Block[]? handlers))
                    foreach (Block handler in handlers) pending.Push((handler, 0));
            }
            for (int i = point.At; i < point.Block.Nodes.Count; i++)
            {
                Node node = point.Block.Nodes[i];
                if (node.Dead) continue;
                if (flow.UnlocatedProjections || InvokerProjectionMayThrow(node)) PossibleHandlerObservation();
                if (_fn.TryRegions.Count != 0 && (node.Op is Op.Call or Op.TailCall) &&
                    node.Aux is not CallInfo { Intrinsic: not null })
                {
                    // Unknown/rewritten native calls do not borrow a neighbor's handler. This store
                    // remains native unless its whole lifetime has an exact exceptional successor.
                    if (!flow.Calls.TryGetValue(node, out int region)) return false;
                    if (region >= 0)
                    {
                        // A typed catch may decline this exception. Keep every protecting outer
                        // handler reachable too; the exact native nearest handler is still checked
                        // independently before replacing the invocation itself.
                        Block first = flow.Regions[region];
                        bool reached = false;
                        if (!flow.Handlers.TryGetValue(point.Block, out Block[]? handlers)) return false;
                        foreach (Block handler in handlers)
                        {
                            reached |= ReferenceEquals(handler, first);
                            if (reached) pending.Push((handler, 0));
                        }
                        if (!reached) return false;
                    }
                }
                if (node.Op is Op.Load or Op.Store && node.In.Length != 0 && InvokerFrame(node.In[0], out int at))
                {
                    int bytes = node.Op == Op.Load ? node.Type.Bytes() : node.In[1].Type.Bytes();
                    if ((long)at < (long)slot + _ptr && (long)at + bytes > slot)
                    {
                        if (node.Op == Op.Store && at <= slot && (long)at + bytes >= (long)slot + _ptr)
                        { overwritten = true; break; }
                        return false; // an explicit read or partial overwrite still observes the native slot
                    }
                }
                if (node.Op is Op.Call or Op.TailCall && protocols.TryGetValue(node, out InvokerProtocol? protocol) &&
                    IntAt(node, protocol.ArgumentPosition) is { } argv && InvokerFrame(argv, out int baseAt) && baseAt <= slot &&
                    slot < (long)baseAt + protocol.Method.Method.Parameters.Length * _ptr)
                {
                    if (!plans.TryGetValue(node, out InvokerPlan? consumer) ||
                        !consumer.Arguments.Any(a => ReferenceEquals(a.Store, store))) return false;
                }
            }
            if (!overwritten)
            {
                if (flow.UnlocatedProjections) PossibleHandlerObservation();
                if (flow.TryBodies.TryGetValue(point.Block, out Block? body)) pending.Push((body, 0));
                else foreach (Block next in point.Block.Succs) pending.Push((next, 0));
            }
        }
        return true;
    }

    private void PlanMethodInfoInvokers()
    {
        if (InvokerFlow() is not { } flow) return;
        var protocols = new Dictionary<Node, InvokerProtocol>();
        foreach (Block block in _fn.Blocks)
            foreach (Node call in block.Nodes)
                if (!call.Dead && (MethodInfoInvoker(call) ?? RuntimeConstrainedInvoker(call)) is { } protocol)
                {
                    protocols[call] = protocol;
                    RememberInvokerVectorExtent(call, protocol);
                }
        if (protocols.Count == 0) return;
        PlanInvokerDynamicRegions();
        var plans = new Dictionary<Node, InvokerPlan>();
        var vectors = new Dictionary<(int Start, int Count), bool>();
        foreach (var (call, protocol) in protocols)
        {
            if (PrepareMethodInfoInvoker(call, protocol) is not { } plan ||
                !InvokerCapturesKeepExceptionPoint(plan, flow) ||
                protocol.Constraint != null && !PrivateConstrainedScratch(protocol, protocols)) continue;
            var key = (plan.Table, plan.Arguments.Length);
            if (!vectors.TryGetValue(key, out bool safe)) vectors[key] = safe = PrivateInvokerVector(plan, protocols);
            if (safe) plans[call] = plan;
        }
        // Two invocations must not silently give reused or overlapping frame bytes different types.
        // Reject their lowering together; the native stores/calls and existing conflict diagnostics remain.
        static IEnumerable<InvokerStorage> Storage(InvokerPlan plan) =>
            plan.Arguments.Select(a => a.Storage).Concat([plan.ReceiverStorage, plan.Result]).OfType<InvokerStorage>();
        var framed = plans.Values.SelectMany(p => Storage(p).Where(s => s.Frame != null).Select(s => (Plan: p, Storage: s))).ToArray();
        var conflicts = new HashSet<Node>();
        for (int i = 0; i < framed.Length; i++)
            for (int j = i + 1; j < framed.Length; j++)
            {
                var a = framed[i]; var b = framed[j];
                int x = a.Storage.Frame!.Value, y = b.Storage.Frame!.Value;
                if (x == y && ReferenceEquals(a.Storage.Type, b.Storage.Type)) continue;
                var xs = _p.Layouts.SizeOf(a.Storage.Type); var ys = _p.Layouts.SizeOf(b.Storage.Type);
                if (!xs.Known || !ys.Known || (long)x < (long)y + ys.Size && (long)y < (long)x + xs.Size)
                { conflicts.Add(a.Plan.Call); conflicts.Add(b.Plan.Call); }
            }
        foreach (Node call in conflicts) plans.Remove(call);
        bool changed;
        do
        {
            changed = false;
            foreach (var (call, plan) in plans.ToArray())
                if (plan.Arguments.Any(a => !InvokerStoreLifetime(a.Store, plans, protocols, flow)))
                { plans.Remove(call); changed = true; }
        } while (changed);
        var captures = new Dictionary<Node, (TypeSig Type, InvokerStorage? Storage, HExpr? Value)>();
        var conflicting = new HashSet<Node>();
        foreach (InvokerPlan plan in plans.Values)
            foreach (InvokerArgument arg in plan.Arguments)
            {
                TypeSig type = arg.Storage != null ? _m.Sigs.ByRef(arg.Storage.Type) : arg.Type;
                if (captures.TryGetValue(arg.Store, out var prior) && !ReferenceEquals(type, prior.Type)) conflicting.Add(arg.Store);
                else captures[arg.Store] = (type, arg.Storage, arg.Value);
            }
        if (conflicting.Count != 0)
        {
            // Keep all calls sharing an ambiguous slot in their original representation.
            foreach (var (call, plan) in plans.ToArray())
                if (plan.Arguments.Any(a => conflicting.Contains(a.Store))) plans.Remove(call);
            // Removing one consumer invalidates any earlier packed value it would still read.
            do
            {
                changed = false;
                foreach (var (call, plan) in plans.ToArray())
                    if (plan.Arguments.Any(a => !InvokerStoreLifetime(a.Store, plans, protocols, flow)))
                    { plans.Remove(call); changed = true; }
            } while (changed);
        }
        HExpr Place(InvokerStorage storage)
        {
            if (storage.Location != null) return storage.Location;
            int at = storage.Frame!.Value;
            if (!_frameTypes.ContainsKey(at))
            {
                _frameTypes[at] = storage.Type;
                RefinedFrameTypes[at] = storage.Type;
                FrameTypesRefined = true;
            }
            if (!_frameVotes.TryGetValue(at, out HashSet<TypeSig>? votes)) _frameVotes[at] = votes = [];
            votes.Add(storage.Type);
            return new HLocal(FrameVar(at, storage.Type)) { Type = storage.Type };
        }
        foreach (InvokerPlan plan in plans.Values)
        {
            var arguments = new HExpr[plan.Arguments.Length];
            for (int i = 0; i < arguments.Length; i++)
            {
                InvokerArgument arg = plan.Arguments[i];
                if (!_methodInfoInvokerStores.TryGetValue(arg.Store, out InvokerCapture? capture))
                {
                    TypeSig kept = arg.Storage != null ? _m.Sigs.ByRef(arg.Storage.Type) : arg.Type;
                    HExpr? expression = arg.Storage != null ? new HAddressOf(Place(arg.Storage)) { Type = kept }
                        : arg.Store.In[1].IsConstValue(0) ? arg.Value : null;
                    capture = new(_h.NewLocal(kept, "invokeArg"), expression, expression == null ? arg.Store.In[1] : null);
                    _methodInfoInvokerStores[arg.Store] = capture;
                }
                HExpr held = new HLocal(capture.Variable) { Type = capture.Variable.Type };
                arguments[i] = arg.Storage != null && !arg.ByRef ? new HDeref(held) { Type = arg.Type } : held;
            }
            SMethod named = plan.Protocol.Method;
            TypeSig[] classes = named.Inst?.ClassArguments ?? [], methods = named.Inst?.MethodArguments ?? [];
            TypeSig type = _m.Sigs.Substitute(named.Method.ReturnType, classes, methods);
            _methodInfoInvokers[plan.Call] = new HCall { Method = named.Method,
                DeclaringType = classes.Length == 0 ? null : _m.Sigs.GenericInst(named.Method.DeclaringType, classes),
                MethodArguments = methods, This = plan.ReceiverStorage != null ? Place(plan.ReceiverStorage) : plan.ReceiverValue,
                Arguments = arguments, Virtual = plan.Protocol.Constraint != null, Constrained = plan.Protocol.Constraint, Type = type };
            if (plan.Result != null) _methodInfoInvokerResults[plan.Call] = Place(plan.Result);
            ConsumeSharedAnyPacking(plan);
            RememberInvokerOutputWrite(plan);
            RememberPrivateInvokerPointers(plan);
        }
    }

    private bool EmitMethodInfoInvokerStore(Node store)
    {
        if (!_methodInfoInvokerStores.TryGetValue(store, out InvokerCapture? capture)) return false;
        Emit(new HAssign(new HLocal(capture.Variable) { Type = capture.Variable.Type }, capture.Expression ?? Value(capture.Value!)), store.Addr);
        return true;
    }
    private bool EmitMethodInfoInvoker(Node call)
    {
        if (!_methodInfoInvokers.TryGetValue(call, out HCall? managed)) return false;
        if (_methodInfoInvokerResults.TryGetValue(call, out HExpr? result)) Emit(new HAssign(result, managed), call.Addr);
        else Emit(new HEval(managed), call.Addr);
        // Both protocols return native void. The managed result goes only to the explicit result buffer.
        return true;
    }
}

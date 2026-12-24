using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private sealed record SharedAnyPacking(Node Call, Node Store, Node Word, Node Address, Node Read,
        Node Flags, Node Condition, bool ValueWhenTrue, TypeSig Type);
    private readonly Dictionary<(Node Call, Node Store), SharedAnyPacking> _sharedAnyPacking = [];

    // An unconstrained shared argument is packed as either the address of its value or the object
    // reference read from that same storage. The compiler's exact valuetype diamond establishes one
    // managed T argument without deciding whether T is a value type. Merely seeing a pointer phi is
    // insufficient: this proof owns the complete small diamond and its sole private argv consumer.
    private Node? SharedAnyInvokerSource(Node call, Node store, TypeSig type)
    {
        if (type is not GenericParamSig parameter || Open(type) || !Nameable(type) ||
            (parameter.Parameter.Flags & (GenericParam.ReferenceTypeConstraint | GenericParam.NotNullableValueTypeConstraint)) != 0 ||
            _cfg == null || _fn.TryRegions.Count != 0 ||
            call.Block is not { Scope: -1 } join || store.Block != join || !InvokerWordStore(store) ||
            store.In[1] is not { Op: Op.Phi, Type: VT.I64, In.Length: 2, Aux: null } word ||
            word.Block != join || join.Preds.Count != 2 || !OnlyLiveUser(word, store))
            return null;
        int readWay = word.In[0].Op == Op.Load ? 0 : word.In[1].Op == Op.Load ? 1 : -1;
        if (readWay < 0 || word.In[readWay] is not { Op: Op.Load, Type: VT.I64, In.Length: 1 } read ||
            !OrdinaryMetadataPointerLoad(read) || !OnlyLiveUser(read, word)) return null;
        Node address = UnparkedMemoryAddress(word.In[1 - readWay]);
        if (!ReferenceEquals(address, UnparkedMemoryAddress(read.In[0])) ||
            !_invokerRegions.TryGetValue(address, out InvokerRegion? region) || region.Box || region.Type.Key != type.Key)
            return null;
        Block reference = join.Preds[readWay], guard = join.Preds[1 - readWay];
        if (read.Block != reference || reference.Scope != -1 || guard.Scope != -1 ||
            reference.Preds.Count != 1 || reference.Preds[0] != guard ||
            reference.Succs.Count != 1 || reference.Succs[0] != join ||
            reference.Terminator is not { Op: Op.Jump } || reference.Phis.Any(p => !p.Dead) ||
            reference.Nodes.Any(n => !n.Dead && !ReferenceEquals(n, read) && !ReferenceEquals(n, reference.Terminator)) ||
            guard.Succs.Count != 2 || guard.Succs[0] == guard.Succs[1] ||
            guard.Terminator is not { Op: Op.Branch, In.Length: 1 } branch ||
            branch.In[0] is not { In.Length: 2, Type: VT.I1, Aux: null } condition ||
            condition.Op != Op.CmpLtS || !condition.In[1].IsConstValue(0) ||
            condition.In[0] is not { Op: Op.Load, Type: VT.I32, In.Length: 1 } flags ||
            flags.Block != guard || condition.Block != guard || !SharedAnyOrdinaryRead(flags) ||
            !OnlyLiveUser(flags, condition) || !OnlyLiveUser(condition, branch) ||
            !MetadataAddress(flags.In[0], out Node? klass, out long offset) ||
            offset != _p.Klass.ByvalArg + _ptr || ResolveMetadata(klass!) is not SKlass descriptor ||
            descriptor.Type.Key != type.Key) return null;
        bool valueWhenTrue = condition.Op == Op.CmpLtS;
        if (guard.Succs[valueWhenTrue ? 0 : 1] != join || guard.Succs[valueWhenTrue ? 1 : 0] != reference ||
            !_cfg.Dominates(guard, join) || address.Block == null || !_cfg.Dominates(address.Block, guard) ||
            address.Block == guard && guard.Nodes.IndexOf(address) >= guard.Nodes.IndexOf(flags) ||
            join.Phis.Any(p => !p.Dead && !ReferenceEquals(p, word) &&
                (p.In.Length != 2 || !ReferenceEquals(p.In[0], p.In[1])))) return null;
        if ((MethodInfoInvoker(call) ?? RuntimeConstrainedInvoker(call)) is not { } protocol ||
            IntAt(call, protocol.ArgumentPosition) is not { } argv || !InvokerFrame(argv, out int table)) return null;
        long end = (long)table + protocol.Method.Method.Parameters.Length * _ptr;
        int position = join.Nodes.IndexOf(call), packed = join.Nodes.IndexOf(store);
        if (position < 0 || packed < 0 || packed >= position) return null;
        // The value/reference read and the call see exactly the same private T. No call, unknown
        // operation or write to that dynamic region may intervene. Fixed argv writes are disjoint
        // because the independently proved dynamic allocation lies below the complete fixed frame.
        for (int i = 0; i < position; i++)
        {
            Node node = join.Nodes[i];
            if (node.Dead) continue;
            if (node.Op == Op.Store)
            {
                if (!InvokerWordStore(node) || !InvokerFrame(node.In[0], out int at) ||
                    at < table || (long)at + _ptr > end) return null;
                continue;
            }
            if (node.Op == Op.Load && OrdinaryMetadataPointerLoad(node)) continue;
            if (node.IsConst || node.Op is Op.Add or Op.Sub or Op.And or Op.Or or Op.Xor or
                Op.Shl or Op.ShrU or Op.ShrS or Op.Trunc or Op.ZExt or Op.SExt or Op.SlotValue) continue;
            return null;
        }
        _sharedAnyPacking[(call, store)] = new(call, store, word, address, read, flags, condition, valueWhenTrue, type);
        return address;
    }

    // The only fixed-width read allowed while anchoring this runtime-sized local is the reference
    // arm of the proved Any protocol. It never represents a partial read of value-type T.
    private bool SharedAnyInvokerRead(Node read, Node address, TypeSig type) =>
        _sharedAnyPacking.Values.Any(p => ReferenceEquals(p.Read, read) &&
            ReferenceEquals(p.Address, address) && p.Type.Key == type.Key);

    private void ConsumeSharedAnyPacking(InvokerPlan plan)
    {
        foreach (InvokerArgument argument in plan.Arguments)
        {
            if (!_sharedAnyPacking.TryGetValue((plan.Call, argument.Store), out SharedAnyPacking? proof) ||
                argument.Storage == null || argument.ByRef || argument.Storage.Type.Key != proof.Type.Key) continue;
            // Activation is deliberately after the complete vector/exception/lifetime fixed point.
            // A rejected call retains its original load, phi, stores and diagnostics.
            _sem[proof.Read] = SJunk.Instance;
            _sem[proof.Flags] = SJunk.Instance;
            _sem[proof.Condition] = new SVal(new HConst(proof.ValueWhenTrue, _bool));
            _sem[proof.Word] = SJunk.Instance;
            if (_phiVar.Remove(proof.Word, out HVar? variable)) _phiOfVar.Remove(variable);
            _mergedAddresses.Remove(proof.Word);
            PhiTypes.Remove(proof.Word);
        }
    }

    // Reference arguments may be produced by an earlier array read, rather than a parameter already
    // bound before block emission. Prove that read's complete element type without evaluating it.
    // Its real SSA value is captured at the original load, never re-read while packing the vector.
    private bool ProvedInvokerReferenceArgument(Node value, TypeSig wanted)
    {
        if (value.Op != Op.Load || value.Type != VT.I64 || !OrdinaryMetadataPointerLoad(value) ||
            !InvokerReferenceType(wanted)) return false;
        SzArraySig? ArrayType(Node node)
        {
            if (_sem.TryGetValue(node, out Sem? known) && known is SVal { Type: SzArraySig array }) return array;
            // The runtime IsInst helper returns precisely this array type or null. Its actual
            // call and possible exception stay at the original instruction.
            if (node is { Op: Op.Proj, Imm: CallResult.IntReturn, In.Length: 1 } &&
                node.In[0] is { Op: Op.Call, Aux: CallInfo { Indirect: false, Intrinsic: null } info } cast &&
                _p.Helpers.KindAt(info.Target) == HelperKind.IsInst && IntAt(cast, 1) is { } klass &&
                ResolveMetadata(klass) is SKlass { Type: SzArraySig tested }) return tested;
            return null;
        }
        var pending = new Stack<Node>(); pending.Push(value.In[0]);
        int budget = 32, bases = 0; long offset = 0;
        while (pending.TryPop(out Node? node))
        {
            if (--budget < 0 || node.Dead || node.Type != VT.I64) return false;
            if (ArrayType(node) is { } array)
            {
                if (array.ElementType.Key != wanted.Key || ++bases != 1) return false;
                continue;
            }
            if (node.IsConst)
            {
                try { offset = checked(offset + IrBuilder.SImm(node)); }
                catch (OverflowException) { return false; }
                continue;
            }
            if (node.Op == Op.Add && node.In.Length == 2)
            { pending.Push(node.In[0]); pending.Push(node.In[1]); continue; }
            if (node.In.Length == 2 &&
                (node.Op == Op.Shl && node.In[1].IsConstValue(3) ||
                 node.Op == Op.Mul && (node.In[0].IsConstValue(8) || node.In[1].IsConstValue(8)))) continue;
            return false;
        }
        int header = _header + 2 * _ptr;
        if (bases != 1 || offset < header || (offset - header) % _ptr != 0) return false;
        _materialize.Add(value);
        return true;
    }

    private sealed record InvokerOutputWrite(CallInfo Info, Node[] Inputs, ArgSlot[] Slots,
        Node Result, Block Block);
    private readonly Dictionary<Node, InvokerOutputWrite> _invokerOutputWrites = [];

    // A compiler result buffer is an output even if the full-sharing callee physically receives that
    // buffer. This says nothing about retention. Keep the separate register-result proof for that.
    // Require an accepted managed plan and explicitly disjoint packed/receiver storage so hidden
    // reads through argv cannot turn an overlapping input into an apparent write-only result.
    private void RememberInvokerOutputWrite(InvokerPlan plan)
    {
        if (plan.Call.Aux is not CallInfo info || plan.Call.Block is not { } block ||
            IntAt(plan.Call, plan.Protocol.ResultPosition) is not { } output ||
            plan.Result is not { Frame: int at } result || result.Type.ContainsGenericParameter ||
            !RuntimeIndependentStorage(result.Type, unmanaged: true) ||
            _p.Layouts.SizeOf(result.Type) is not { Known: true, Size: > 0 } size) return;
        bool Disjoint(Node pointer, TypeSig type)
        {
            pointer = UnparkedMemoryAddress(pointer);
            if (InvokerFrame(pointer, out int start))
                return RuntimeIndependentStorage(type) && !type.ContainsGenericParameter &&
                    _p.Layouts.SizeOf(type) is { Known: true, Size: > 0 } input &&
                    ((long)start >= (long)at + size.Size || (long)start + input.Size <= at);
            return _invokerRegionCeiling is int ceiling && ceiling <= at &&
                InvokerRegionAddress(pointer, out Node? allocation, out long displacement) &&
                _invokerRegions.TryGetValue(allocation!, out InvokerRegion? region) &&
                !region.Box && displacement == 0 && region.Type.Key == type.Key;
        }
        foreach (InvokerArgument argument in plan.Arguments)
        {
            if (argument.Storage == null) continue;
            Node pointer = _sharedAnyPacking.TryGetValue((plan.Call, argument.Store), out SharedAnyPacking? packing)
                ? packing.Address : argument.Store.In[1];
            if (!Disjoint(pointer, argument.Storage.Type)) return;
        }
        if (plan.ReceiverStorage != null &&
            (IntAt(plan.Call, plan.Protocol.ReceiverPosition) is not { } receiver ||
                !Disjoint(receiver, plan.ReceiverStorage.Type))) return;
        _invokerOutputWrites[plan.Call] = new(info, plan.Call.In.ToArray(), info.Slots.ToArray(), output, block);
    }

    internal bool TryInvokerOutputWrite(Node call, int input)
    {
        if (call.Dead || call.Op != Op.Call || !_invokerOutputWrites.TryGetValue(call, out InvokerOutputWrite? proof) ||
            !ReferenceEquals(call.Aux, proof.Info) || !ReferenceEquals(call.Block, proof.Block) ||
            !proof.Block.Nodes.Contains(call) || !call.In.SequenceEqual(proof.Inputs) ||
            !proof.Info.Slots.SequenceEqual(proof.Slots) || !TryInvokerVectorExtent(call, input, out int bytes) ||
            (MethodInfoInvoker(call) ?? RuntimeConstrainedInvoker(call)) is not { } protocol ||
            !ReferenceEquals(IntAt(call, protocol.ResultPosition), proof.Result) ||
            call.Aux is not CallInfo info || info.Slots[input] != new ArgSlot(ArgSlotKind.IntReg, protocol.ResultPosition) ||
            !_methodInfoInvokers.TryGetValue(call, out HCall? managed) ||
            !_methodInfoInvokerResults.TryGetValue(call, out HExpr? result) ||
            managed.Method != protocol.Method.Method || managed.Type?.Key != result.Type?.Key ||
            result.Type == null || _p.Layouts.SizeOf(result.Type) is not { Known: true, Size: > 0 } size ||
            size.Size != bytes) return false;
        return true;
    }
}

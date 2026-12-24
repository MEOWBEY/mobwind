using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private sealed record InterfaceInvokerMatch(
        Node Dispatch,
        Node Receiver,
        Node Interface,
        int Slot,
        Node Entry,
        Node MethodInfo,
        Node Code,
        Node Invoker,
        Node? Argv,
        Node? Result,
        Block Start,
        Block Join,
        HashSet<Block> SkippedBlocks,
        HashSet<Node> IgnoredStores,
        HashSet<Node> IgnoredLoads);

    private readonly Dictionary<Block, InterfaceInvokerMatch> _interfaceInvokerStarts = [];
    private readonly Dictionary<Node, InterfaceInvokerMatch> _interfaceInvokerCalls = [];
    private readonly HashSet<Block> _interfaceInvokerSkippedBlocks = [];
    private readonly HashSet<Node> _interfaceInvokerIgnoredStores = [];
    private readonly HashSet<Node> _interfaceInvokerIgnoredLoads = [];
    private readonly HashSet<Block> _activeInterfaceInvokers = [];
    private readonly Dictionary<Block, Block> _closedValueTypeGuards = [];
    private readonly HashSet<Block> _closedDeadBlocks = [];
    private readonly Dictionary<Node, Node> _closedPhiForward = [];

    /// <summary>
    /// Eliminates the impossible arm of a proved closed metadata-v39 valuetype flag branch
    /// (e.g. UniTask.FromResult&lt;T&gt; choosing between &amp;T for value types and *(T*)&amp;local for
    /// reference types). Skipping the dead arm prevents its incompatible value/ref type from
    /// polluting the join phi.
    /// </summary>
    private void PlanClosedValueTypeBranches()
    {
        if (_m.Version != Rewind.Metadata.MetaVersion.V39 || _ptr != 8 ||
            _m.Image.Format != ImageFormat.Elf || _m.Image.Arch != CpuArch.Arm64)
            return;
        foreach (Block guard in _fn.Blocks)
        {
            if (guard.Succs.Count != 2 || ReferenceEquals(guard.Succs[0], guard.Succs[1]) ||
                guard.Terminator is not { Op: Op.Branch, Dead: false, In.Length: 1 } branch ||
                ClosedValueTypeFlagTest(branch.In[0]) is not SVal { Expr: HConst { Value: bool known } })
                continue;
            Block live = guard.Succs[known ? 0 : 1];
            Block dead = guard.Succs[known ? 1 : 0];
            if (dead.Scope != guard.Scope || live.Scope != guard.Scope ||
                dead.Preds.Count != 1 || !ReferenceEquals(dead.Preds[0], guard) ||
                dead.Succs.Count != 1 || live.Succs.Count != 1 ||
                !ReferenceEquals(dead.Succs[0], live.Succs[0]) ||
                dead.Terminator?.Op != Op.Jump || dead.Phis.Any(p => !p.Dead))
                continue;
            Block join = dead.Succs[0];
            if (join.Preds.Count != 2 || join.Scope != guard.Scope) continue;
            // Ensure the dead arm contains only pure value reads or local block copies.
            if (dead.Nodes.Any(n => !n.Dead && !n.IsTerminator &&
                n.Op is not (Op.Load or Op.Const or Op.Add or Op.Sub or Op.ZExt or Op.SExt or Op.Trunc or Op.Proj) &&
                !(n.Op == Op.Call && BlockCopies.Of(n, _p.Helpers, tail: true) != null)))
                continue;
            // Ensure nothing inside the dead arm is consumed outside it except join's phis.
            bool escapes = false;
            foreach (Node dn in dead.Nodes)
            {
                if (dn.Dead || dn.IsTerminator || !_uses.TryGetValue(dn, out List<Node>? dUses)) continue;
                foreach (Node u in dUses)
                {
                    if (u.Dead || ReferenceEquals(u.Block, dead)) continue;
                    if (u.Op == Op.Phi && ReferenceEquals(u.Block, join)) continue;
                    escapes = true;
                    break;
                }
                if (escapes) break;
            }
            if (escapes) continue;
            int liveIdx = join.Preds.IndexOf(live);
            if (liveIdx < 0) continue;
            // Only forward phis that don't already have special frame/array/ref bindings.
            if (join.Phis.Any(p => !p.Dead && (p.In.Length != 2 ||
                _framePhis.ContainsKey(p) || _refPhis.ContainsKey(p))))
                continue;
            _closedValueTypeGuards[guard] = live;
            _closedDeadBlocks.Add(dead);
            foreach (Node phi in join.Phis)
            {
                if (phi.Dead) continue;
                _closedPhiForward[phi] = phi.In[liveIdx];
                if (_phiVar.Remove(phi, out HVar? removed))
                    _phiOfVar.Remove(removed);
            }
        }
    }

    /// <summary>
    /// Recognizes IL2CPP's exact retained interface-search loop feeding a RuntimeInvoker call:
    ///   methodInfo = *(entry + ptr)
    ///   code       = *(methodInfo + ptr)      (metadata v29+ virtualMethodPointer)
    ///   invoker    = *(methodInfo + 2 * ptr)  (invoker_method)
    ///   invoker(code, methodInfo, receiver, argv, result)
    /// Shared generic code (e.g. AsyncUniTaskMethodBuilder&lt;T&gt;.get_Task calling
    /// IStateMachineRunnerPromise&lt;T&gt;.get_Task) emits this pattern instead of calling
    /// entry-&gt;methodPtr directly.
    /// </summary>
    private void PlanInterfaceInvokerDispatches()
    {
        if (_ptr != 8 || _m.Version < Rewind.Metadata.MetaVersion.V29_0 ||
            _m.Image.Format != ImageFormat.Elf || _m.Image.Arch != CpuArch.Arm64)
            return;
        foreach (Block block in _fn.Blocks)
        {
            foreach (Node node in block.Nodes)
            {
                if (node.Dead || node.Op != Op.Call) continue;
                if (FindInterfaceInvokerMatch(node) is not { } match) continue;
                if (_interfaceInvokerStarts.ContainsKey(match.Start) ||
                    _interfaceInvokerCalls.ContainsKey(match.Dispatch)) continue;
                _interfaceInvokerStarts[match.Start] = match;
                _interfaceInvokerCalls[match.Dispatch] = match;
            }
        }
    }

    private InterfaceInvokerMatch? FindInterfaceInvokerMatch(Node dispatch)
    {
        if (dispatch is not { Dead: false, Op: Op.Call, Block: { } join, Aux: CallInfo { Indirect: true, Intrinsic: null, NoReturn: false } ci } ||
            dispatch.In.Length == 0 || ci.Slots.Count != dispatch.In.Length ||
            ci.Slots.Count(s => s.Kind == ArgSlotKind.Target) != 1 ||
            ci.Slots[0].Kind != ArgSlotKind.Target ||
            _p.Klass.InterfaceOffsets != 0xB0 || _p.Klass.InterfaceOffsetsCount != 0x12E ||
            _p.Klass.VTable != 0x138 || _p.Klass.VTableEntrySize != 16)
            return null;

        // Match invoker(code, methodInfo, receiver, argv, result).
        if (dispatch.In[0] is not { Dead: false, Op: Op.Load, Type: VT.I64, In.Length: 1, Aux: null } invoker ||
            !OrdinaryMetadataPointerLoad(invoker) ||
            !MetadataAddress(invoker.In[0], out Node? invMethodNode, out long invOffset) || invOffset != 2 * _ptr ||
            invMethodNode is not { Dead: false, Op: Op.Load, Type: VT.I64, In.Length: 1, Aux: null } methodInfo ||
            !OrdinaryMetadataPointerLoad(methodInfo) ||
            !MetadataAddress(methodInfo.In[0], out Node? entryNode, out long miOffset) || miOffset != _ptr ||
            entryNode is not { Dead: false, Op: Op.Phi, Type: VT.I64, In.Length: 2 or 3, Block: { } owner } entry ||
            !ReferenceEquals(owner, join) || !join.Phis.Contains(entry) || join.Preds.Count != entry.In.Length)
            return null;

        if (IntAt(dispatch, 0) is not { Dead: false, Op: Op.Load, Type: VT.I64, In.Length: 1, Aux: null } code ||
            !OrdinaryMetadataPointerLoad(code) ||
            !MetadataAddress(code.In[0], out Node? codeMethodNode, out long codeOffset) || codeOffset != _ptr ||
            !ReferenceEquals(codeMethodNode, methodInfo) ||
            !ReferenceEquals(IntAt(dispatch, 1), methodInfo) ||
            IntAt(dispatch, 2) is not { Dead: false, Type: VT.I64 } receiver)
            return null;

        // Ensure no other live instruction consumes the call's projections.
        if (_uses.TryGetValue(dispatch, out List<Node>? callUsers) &&
            callUsers.Any(u => !u.Dead && (u.Op != Op.Proj || IsUsed(u))))
            return null;

        Node? argv = IntAt(dispatch, 3);
        Node? result = IntAt(dispatch, 4);

        bool TryMatchMiss(Node missResult, Block slow, out Node? lookup, out Node? iface, out int slot)
        {
            lookup = null;
            iface = null;
            slot = -1;
            if (missResult is { Dead: false, Op: Op.Proj, Imm: CallResult.IntReturn, In.Length: 1 } &&
                missResult.In[0] is { Dead: false, Op: Op.Call, Block: { } missBlock, Aux: CallInfo { Indirect: false, Intrinsic: null, NoReturn: false } lookupInfo } missCall &&
                ReferenceEquals(missBlock, slow) &&
                _p.Helpers.KindAt(lookupInfo.Target) == HelperKind.InterfaceInvokeDataSlow &&
                lookupInfo.Slots.Count == 3 && missCall.In.Length == 3 &&
                lookupInfo.Slots.Distinct().Count() == 3 &&
                ReferenceEquals(RetainedInterfaceSearchProof.Argument(missCall, 0), receiver) &&
                RetainedInterfaceSearchProof.Argument(missCall, 1) is { Type: VT.I64 } missIface &&
                RetainedInterfaceSearchProof.Argument(missCall, 2) is { IsConst: true } missSlot &&
                missSlot.Type is VT.I32 or VT.I64 && missSlot.UImm <= ushort.MaxValue)
            {
                lookup = missCall;
                iface = missIface;
                slot = (int)missSlot.UImm;
                return true;
            }
            if (missResult is { Dead: false, Op: Op.Idiom, Imm: (long)IdiomKind.InterfaceEntry, In.Length: 3, Block: { } idiomBlock } idiom &&
                ReferenceEquals(idiomBlock, slow) &&
                ReferenceEquals(idiom.In[0], receiver) &&
                idiom.In[1] is { Type: VT.I64 } idiomIface &&
                idiom.In[2] is { IsConst: true } idiomSlot &&
                idiomSlot.Type is VT.I32 or VT.I64 && idiomSlot.UImm <= ushort.MaxValue)
            {
                lookup = idiom;
                iface = idiomIface;
                slot = (int)idiomSlot.UImm;
                return true;
            }
            return false;
        }

        for (int fastArm = 0; fastArm < entry.In.Length; fastArm++)
        {
            var slowArms = new List<(Block Block, Node Result, Node Lookup)>();
            Node? iface = null;
            int slot = -1;
            bool missOk = true;
            for (int arm = 0; arm < entry.In.Length; arm++)
            {
                if (arm == fastArm) continue;
                Block slow = join.Preds[arm];
                Node missResult = entry.In[arm];
                if (!TryMatchMiss(missResult, slow, out Node? armLookup, out Node? armIface, out int armSlot))
                { missOk = false; break; }
                if (iface == null)
                {
                    iface = armIface;
                    slot = armSlot;
                }
                else if (slot != armSlot || !ReferenceEquals(iface, armIface) &&
                         !(ResolveMetadata(iface) is SKlass { Type: { } firstType } &&
                           ResolveMetadata(armIface!) is SKlass { Type: { } secondType } &&
                           firstType.Key == secondType.Key))
                { missOk = false; break; }
                slowArms.Add((slow, missResult, armLookup!));
            }
            if (!missOk || slowArms.Count == 0 || iface == null || slot < 0) continue;
            if (ResolveMetadata(iface) is not SKlass { Type: { } ifaceType } ||
                Open(ifaceType) || ifaceType.Definition is not { IsInterface: true })
                continue;
            MethodDef[] slotMethods = ifaceType.Definition.Methods
                .Where(m => m.HasSlot && m.Slot == slot && !m.IsStatic && m.GenericParameters.Length == 0)
                .Take(2).ToArray();
            if (slotMethods is not [var targetMethod] || targetMethod.Parameters.Length != 0)
                continue;

            Block fast = join.Preds[fastArm];
            if (slowArms.Any(s => !JumpTo(s.Block, join) || ReferenceEquals(s.Block, fast)) ||
                !JumpTo(fast, join) || fast.Preds.Count != 1)
                continue;
            if (!FastInterfaceAddress(entry.In[fastArm], _p.Klass.VTable, slot, out Node klass, out Node offset) ||
                klass is not { Op: Op.Load, Type: VT.I64, In.Length: 1, Aux: null } ||
                !ReferenceEquals(klass.In[0], receiver) ||
                offset is not { Op: Op.Load, Type: VT.I32, In.Length: 1, Aux: null } ||
                !ReferenceEquals(offset.Block, fast))
                continue;

            Node cursor = offset.In[0];
            Block header = fast.Preds[0];
            if (header.Preds.Count != 2 || header.Preds.Distinct().Count() != 2 || header.Succs.Count != 2 ||
                !EqualBranch(header, out Node left, out Node right, out Block equal, out Block unequal) ||
                !ReferenceEquals(equal, fast))
                continue;
            Node? key = ReferenceEquals(left, iface) ? right : ReferenceEquals(right, iface) ? left : null;
            if (key is not { Op: Op.Load, Type: VT.I64, In.Length: 1, Aux: null } ||
                !ReferenceEquals(key.Block, header) || !OffsetFrom(key.In[0], cursor, -8))
                continue;

            Block latch = unequal;
            if (latch.Preds.Count != 1 || !ReferenceEquals(latch.Preds[0], header) ||
                !LoopRemaining(latch, header, slowArms.Select(s => s.Block).ToHashSet(), out Node remaining) ||
                !ReferenceEquals(remaining.Block, header) || !header.Phis.Contains(remaining) ||
                !header.Preds.Contains(latch))
                continue;
            Block preheader = header.Preds.Single(p => !ReferenceEquals(p, latch));
            Node? count = PhiInput(remaining, preheader), step = PhiInput(remaining, latch);
            if (count == null || step == null || count.Type != remaining.Type ||
                count.Type is not (VT.I32 or VT.I64) || !ReferenceEquals(step.Block, latch) ||
                !IncrementBy(step, remaining, -1))
                continue;

            Block start = preheader;
            var slowSet = slowArms.Select(s => s.Block).ToHashSet();
            if (!NotEqualBranch(start, count, 0, header, slowSet))
            {
                if (preheader.Preds.Count != 1 || !JumpTo(preheader, header)) continue;
                start = preheader.Preds[0];
                if (!NotEqualBranch(start, count, 0, preheader, slowSet)) continue;
            }
            bool split = !ReferenceEquals(start, preheader);
            bool slowPredsOk = slowArms.Count == 1
                ? SameBlocks(slowArms[0].Block.Preds, [start, latch])
                : slowArms.All(s => s.Block.Preds.Count == 1) &&
                  SameBlocks(slowArms.SelectMany(s => s.Block.Preds).ToList(), [start, latch]);
            if (!slowPredsOk ||
                !UnsignedCountRead(count, klass, _p.Klass.InterfaceOffsetsCount, out Node countLoad) ||
                !ReferenceEquals(countLoad.Block, start) || !ReferenceEquals(klass.Block, start) ||
                !LoopCursor(cursor, header, preheader, latch, klass, _p.Klass.InterfaceOffsets, out Node table) ||
                !ReferenceEquals(table.Block, preheader))
                continue;

            Block[] inner = split
                ? [preheader, header, latch, fast, .. slowArms.Select(s => s.Block)]
                : [header, latch, fast, .. slowArms.Select(s => s.Block)];
            if (inner.Distinct().Count() != inner.Length || inner.Contains(start) || inner.Contains(join) ||
                ReferenceEquals(start, join) || inner.Any(b => b.Scope != join.Scope) || start.Scope != join.Scope)
                continue;

            // Every inner block must have predecessors strictly inside {start} U inner.
            var allowed = new HashSet<Block>(inner) { start };
            if (inner.Any(b => b.Preds.Any(p => !allowed.Contains(p)))) continue;
            // Pure search check on start and inner blocks (only miss lookup permitted in slow).
            if (!OnlySearchOps(start) || !OnlySearchOps(header) || !OnlySearchOps(latch) || !OnlySearchOps(fast) ||
                slowArms.Any(s => !OnlySearchOps(s.Block, s.Lookup)) || (split && !OnlySearchOps(preheader)))
                continue;

            // Ensure no node in start/inner is consumed outside {start} U inner U {entry, dispatch}.
            var regionBlocks = new HashSet<Block>(inner) { start };
            var missResults = slowArms.Select(s => s.Result).ToHashSet();
            bool escapes = false;
            foreach (Block rb in regionBlocks)
            foreach (Node rn in rb.Phis.Concat(rb.Nodes))
            {
                if (rn.Dead || rn.IsTerminator || !_uses.TryGetValue(rn, out List<Node>? rnUses)) continue;
                foreach (Node u in rnUses)
                {
                    if (u.Dead || (u.Block != null && regionBlocks.Contains(u.Block))) continue;
                    if (ReferenceEquals(u, entry) && missResults.Contains(rn)) continue;
                    if (ReferenceEquals(u, entry) && ReferenceEquals(rn, entry.In[fastArm])) continue;
                    // Speculative register snapshots or iface metadata consumed only by dispatch.
                    if (ReferenceEquals(u, dispatch)) continue;
                    escapes = true;
                    break;
                }
                if (escapes) break;
            }
            if (escapes) continue;

            // Verify join prefix before dispatch contains only metadata reads, private dead argv
            // stores (for 0-param invoker), and speculative unused snapshot loads into dispatch.
            var ignoredStores = new HashSet<Node>();
            var ignoredLoads = new HashSet<Node>();
            int dispatchIdx = join.Nodes.IndexOf(dispatch);
            if (dispatchIdx < 0) continue;
            int? argvFrame = argv != null && IsFrameAddress(argv, out int af) ? af : null;
            bool joinOk = true;
            for (int i = 0; i < dispatchIdx && joinOk; i++)
            {
                Node jn = join.Nodes[i];
                if (jn.Dead) continue;
                if (ReferenceEquals(jn, methodInfo) || ReferenceEquals(jn, code) || ReferenceEquals(jn, invoker)) continue;
                if (jn.Op == Op.Store)
                {
                    // For 0-param invoker, allow dead store into the private argv slot if nothing reads it.
                    if (argvFrame is int afOff && IsFrameAddress(jn.In[0], out int stOff) && stOff == afOff &&
                        jn.In[1].Type.Bytes() == _ptr && IsDeadFrameSlot(afOff, _ptr, dispatch))
                    {
                        ignoredStores.Add(jn);
                        continue;
                    }
                    joinOk = false;
                }
                else if (jn.Op == Op.Load)
                {
                    // Allow speculative stack snapshot loads consumed exclusively by dispatch's extra slots.
                    if (OnlyConsumedByDispatchSnapshot(jn, dispatch))
                    {
                        ignoredLoads.Add(jn);
                        continue;
                    }
                    joinOk = false;
                }
                else if (!SearchOp(jn))
                {
                    joinOk = false;
                }
            }
            if (!joinOk) continue;

            // Verify every extra phi in join is consumed exclusively by dispatch's unused snapshot slots.
            if (join.Phis.Any(p => !p.Dead && !ReferenceEquals(p, entry) && !OnlyConsumedByDispatchSnapshot(p, dispatch)))
                continue;

            return new InterfaceInvokerMatch(dispatch, receiver, iface, slot, entry, methodInfo, code, invoker,
                argv, result, start, join, new HashSet<Block>(inner), ignoredStores, ignoredLoads);
        }
        return null;
    }

    private bool IsDeadFrameSlot(int offset, int bytes, Node dispatch)
    {
        foreach (Block b in _fn.Blocks)
        foreach (Node n in b.Nodes)
        {
            if (n.Dead || ReferenceEquals(n, dispatch)) continue;
            if (n.Op == Op.Load && IsFrameAddress(n.In[0], out int at) &&
                at < (long)offset + bytes && offset < (long)at + n.Type.Bytes())
                return false;
        }
        return true;
    }

    private bool OnlyConsumedByDispatchSnapshot(Node node, Node dispatch)
    {
        if (!_uses.TryGetValue(node, out List<Node>? users) || users.Count == 0) return true;
        var info = (CallInfo)dispatch.Aux!;
        foreach (Node u in users)
        {
            if (u.Dead) continue;
            if (ReferenceEquals(u, dispatch))
            {
                for (int i = 0; i < dispatch.In.Length && i < info.Slots.Count; i++)
                {
                    if (!ReferenceEquals(dispatch.In[i], node)) continue;
                    ArgSlot slot = info.Slots[i];
                    if (slot.Kind == ArgSlotKind.Target) return false;
                    if (slot.Kind == ArgSlotKind.IntReg && slot.Index is >= 0 and <= 4) return false;
                }
                continue;
            }
            if (u.Op is Op.ZExt or Op.SExt or Op.Trunc && OnlyConsumedByDispatchSnapshot(u, dispatch)) continue;
            return false;
        }
        return true;
    }

    private bool TryActivateInterfaceInvoker(Block block)
    {
        if (!_interfaceInvokerStarts.TryGetValue(block, out InterfaceInvokerMatch? match)) return false;
        if (ResolveMetadata(match.Interface) is not SKlass { Type: { } ifaceType } ||
            Open(ifaceType) || ifaceType.Definition is not { IsInterface: true })
            return false;
        MethodDef[] slotMethods = ifaceType.Definition.Methods
            .Where(m => m.HasSlot && m.Slot == match.Slot && !m.IsStatic && m.GenericParameters.Length == 0)
            .Take(2).ToArray();
        if (slotMethods is not [var method] || method.Parameters.Length != 0) return false;
        TypeSig[] classArgs = ifaceType is GenericInstSig gi ? gi.Arguments : [];
        if (classArgs.Length != method.DeclaringType.GenericParameters.Length) return false;
        TypeSig returnType = _m.Sigs.Substitute(method.ReturnType, classArgs, []);
        if (Open(returnType)) return false;

        // Validate receiver is already known and assignable to ifaceType.
        if (Peek(match.Receiver) is not SVal { Type: { } receiverType } || !IsAssignable(receiverType, ifaceType))
            return false;

        // Validate result destination if non-void.
        if (!returnType.IsVoid)
        {
            if (match.Result == null) return false;
            HExpr? dest = LocationOf(match.Result, returnType);
            if (dest?.Type == null || dest.Type.Key != returnType.Key) return false;
        }

        _activeInterfaceInvokers.Add(match.Start);
        _interfaceInvokerSkippedBlocks.UnionWith(match.SkippedBlocks);
        _interfaceInvokerIgnoredStores.UnionWith(match.IgnoredStores);
        _interfaceInvokerIgnoredLoads.UnionWith(match.IgnoredLoads);
        // Mark the join entry phi and metadata loads inert so SettlePhis / unused refs don't flag them.
        _sem[match.Entry] = SJunk.Instance;
        _sem[match.MethodInfo] = SJunk.Instance;
        _sem[match.Code] = SJunk.Instance;
        _sem[match.Invoker] = SJunk.Instance;
        if (_phiVar.Remove(match.Entry, out HVar? entryVar)) _phiOfVar.Remove(entryVar);
        Emit(new HJump(_hblock[match.Join]), block.Terminator?.Addr ?? block.Start);
        return true;
    }

    private bool TryEmitInterfaceInvokerDispatch(Node call, bool tail)
    {
        if (tail || !_interfaceInvokerCalls.TryGetValue(call, out InterfaceInvokerMatch? match) ||
            !_activeInterfaceInvokers.Contains(match.Start))
            return false;
        var ifaceType = ((SKlass)ResolveMetadata(match.Interface)!).Type;
        MethodDef method = ifaceType.Definition!.Methods.Single(m => m.HasSlot && m.Slot == match.Slot && !m.IsStatic);
        TypeSig[] classArgs = ifaceType is GenericInstSig gi ? gi.Arguments : [];
        TypeSig returnType = _m.Sigs.Substitute(method.ReturnType, classArgs, []);
        HExpr receiverExpr = Value(match.Receiver);
        var invoke = new HCall
        {
            Method = method,
            DeclaringType = classArgs.Length != 0 ? ifaceType : null,
            This = receiverExpr,
            Arguments = [],
            Virtual = true,
            Type = returnType,
        };
        if (returnType.IsVoid)
            Emit(new HEval(invoke), call.Addr);
        else
        {
            HExpr dest = LocationOf(match.Result!, returnType)!;
            Emit(new HAssign(dest, invoke), call.Addr);
        }
        _h.Notes.Add($"interface invoker dispatch recovered at 0x{call.Addr:X}: {ifaceType.DisplayName}.{method.Name}");
        return true;
    }

    private static bool FastInterfaceAddress(Node value, int vtable, int slot, out Node klass, out Node offset)
    {
        klass = offset = null!;
        foreach (long baseOffset in new[] { (long)vtable, vtable + 16L * slot }.Distinct())
        {
            if (!WithoutConst(value, baseOffset, out Node sum) || sum is not { Op: Op.Add, Type: VT.I64, In.Length: 2 }) continue;
            for (int side = 0; side < 2; side++)
            {
                Node candidate = sum.In[side], scaled = sum.In[1 - side];
                if (!IsScaled16(scaled, out Node index) || index is not { Op: Op.SExt, Type: VT.I64, In.Length: 1 } ||
                    index.In[0].Type != VT.I32) continue;
                Node word = index.In[0];
                int addedSlot = baseOffset == vtable ? slot : 0;
                if (addedSlot != 0 && !WithoutConst(word, addedSlot, out word)) continue;
                if (word is not { Op: Op.Load, Type: VT.I32, In.Length: 1, Aux: null }) continue;
                klass = candidate; offset = word; return true;
            }
        }
        return false;
    }

    private static bool LoopCursor(Node cursor, Block header, Block start, Block latch,
        Node klass, int tableOffset, out Node table)
    {
        table = null!;
        if (cursor is { Op: Op.Phi, Type: VT.I64 } && ReferenceEquals(cursor.Block, header) &&
            PhiInput(cursor, start) is { } initial && PhiInput(cursor, latch) is { } advanced &&
            ReferenceEquals(advanced.Block, latch) && IncrementBy(advanced, cursor, 16) && WithoutConst(initial, 8, out Node pointer) &&
            IsLoadAt(pointer, klass, tableOffset, VT.I64))
        { table = pointer; return true; }
        if (!IsIndexedCursor(cursor, out Node loopPointer, out Node index) ||
            !IsLoadAt(loopPointer, klass, tableOffset, VT.I64)) return false;
        if (index is { Op: Op.ZExt, Type: VT.I64, In.Length: 1 } && index.In[0].Type == VT.I32)
            index = index.In[0];
        else if (index.Type != VT.I64) return false;
        if (index.Op != Op.Phi || index.Type is not (VT.I32 or VT.I64) ||
            !ReferenceEquals(index.Block, header) || PhiInput(index, start) is not { IsConst: true, UImm: 0 } initialIndex ||
            initialIndex.Type != index.Type || PhiInput(index, latch) is not { } advancedIndex ||
            !ReferenceEquals(advancedIndex.Block, latch) || !IncrementBy(advancedIndex, index, 1)) return false;
        table = loopPointer; return true;
    }

    private static bool IsIndexedCursor(Node cursor, out Node table, out Node index)
    {
        table = index = null!;
        if (cursor is not { Op: Op.Add, Type: VT.I64, In.Length: 2 }) return false;
        if (WithoutConst(cursor, 8, out Node sum) && sum is { Op: Op.Add, Type: VT.I64, In.Length: 2 })
        {
            for (int side = 0; side < 2; side++)
                if (sum.In[side] is { Op: Op.Load, Type: VT.I64 } pointer && IsScaled16(sum.In[1 - side], out index))
                { table = pointer; return true; }
        }
        for (int side = 0; side < 2; side++)
            if (cursor.In[side] is { Op: Op.Add, Type: VT.I64 } baseWithBias &&
                WithoutConst(baseWithBias, 8, out Node pointer) && IsScaled16(cursor.In[1 - side], out index))
            { table = pointer; return true; }
        return false;
    }

    private static bool LoopRemaining(Block latch, Block header, HashSet<Block> slowSet, out Node remaining)
    {
        remaining = null!;
        if (!EqualBranch(latch, out Node a, out Node b, out Block equal, out Block unequal) ||
            !slowSet.Contains(equal) || !ReferenceEquals(unequal, header)) return false;
        if (!b.IsConst) (a, b) = (b, a);
        if (!b.IsConst) return false;
        if (b.UImm == 1 && a.Op == Op.Phi) { remaining = a; return true; }
        if (b.UImm != 0) return false;
        if (a is { Op: Op.Sub, In.Length: 2 } && a.In[1].IsConstValue(1)) remaining = a.In[0];
        else if (WithoutConst(a, -1, out Node r)) remaining = r;
        return remaining is { Op: Op.Phi, In.Length: 2 } && remaining.Type is (VT.I32 or VT.I64);
    }

    private static bool UnsignedCountRead(Node count, Node klass, int offset, out Node load)
    {
        load = count;
        if (count is { Op: Op.ZExt, Type: VT.I32 or VT.I64, In.Length: 1 }) load = count.In[0];
        return IsLoadAt(load, klass, offset, VT.I16);
    }

    private static bool IsLoadAt(Node n, Node pointer, long offset, VT type) =>
        n.Op == Op.Load && n.Type == type && n.In.Length == 1 && n.Aux == null && OffsetFrom(n.In[0], pointer, offset);

    private static bool OffsetFrom(Node value, Node pointer, long offset) =>
        offset == 0 ? ReferenceEquals(value, pointer) :
        WithoutConst(value, offset, out Node root) && ReferenceEquals(root, pointer);

    private static bool WithoutConst(Node value, long offset, out Node root)
    {
        root = null!;
        if (offset == 0) { root = value; return true; }
        if (value is not { Op: Op.Add, In.Length: 2 }) return false;
        if (value.In[1].IsConst && IrBuilder.SImm(value.In[1]) == offset) { root = value.In[0]; return true; }
        if (value.In[0].IsConst && IrBuilder.SImm(value.In[0]) == offset) { root = value.In[1]; return true; }
        return false;
    }

    private static bool IsScaled16(Node value, out Node index)
    {
        index = null!;
        if (value is { Op: Op.Shl, Type: VT.I64, In.Length: 2 } && value.In[1].IsConstValue(4))
        { index = value.In[0]; return true; }
        return value.Type == VT.I64 && value.Op == Op.Mul &&
            value.In.Length == 2 &&
            ((value.In[1].IsConstValue(16) && (index = value.In[0]) != null) ||
             (value.In[0].IsConstValue(16) && (index = value.In[1]) != null));
    }

    private static bool IncrementBy(Node value, Node previous, long increment) =>
        value.Type == previous.Type &&
        (WithoutConst(value, increment, out Node root) && ReferenceEquals(root, previous) ||
         increment < 0 && value is { Op: Op.Sub, In.Length: 2 } && ReferenceEquals(value.In[0], previous) &&
         value.In[1].IsConstValue(-increment));

    private static Node? PhiInput(Node phi, Block predecessor)
    {
        if (phi.Op != Op.Phi || phi.Block is not { } block || phi.In.Length != block.Preds.Count) return null;
        int at = block.Preds.IndexOf(predecessor);
        return at >= 0 ? phi.In[at] : null;
    }

    private static bool EqualBranch(Block block, out Node a, out Node b, out Block equal, out Block unequal)
    {
        a = b = null!; equal = unequal = null!;
        if (block.Succs.Count != 2 || block.Terminator is not { Op: Op.Branch, In.Length: 1 } branch ||
            branch.In[0] is not { Op: Op.CmpEq or Op.CmpNe, In.Length: 2 } condition) return false;
        a = condition.In[0]; b = condition.In[1];
        equal = block.Succs[condition.Op == Op.CmpEq ? 0 : 1];
        unequal = block.Succs[condition.Op == Op.CmpEq ? 1 : 0];
        return true;
    }

    private static bool NotEqualBranch(Block block, Node value, long constant, Block unequal, HashSet<Block> slowSet) =>
        EqualBranch(block, out Node a, out Node b, out Block yes, out Block no) &&
        slowSet.Contains(yes) && ReferenceEquals(no, unequal) &&
        (ReferenceEquals(a, value) && b.IsConstValue(constant) || ReferenceEquals(b, value) && a.IsConstValue(constant));

    private static bool JumpTo(Block from, Block to) =>
        from.Succs.Count == 1 && ReferenceEquals(from.Succs[0], to) && from.Terminator?.Op == Op.Jump;

    private static bool SameBlocks(IReadOnlyCollection<Block> actual, Block[] wanted) =>
        actual.Count == wanted.Length && wanted.All(actual.Contains);

    private static bool OnlySearchOps(Block block, Node? permitted = null) =>
        block.Nodes.Where(n => !n.Dead).All(n => ReferenceEquals(n, permitted) || SearchOp(n));

    private static bool SearchOp(Node n) => n.Aux == null &&
        n.Op is Op.Const or Op.Undef or Op.Param or Op.SlotValue or Op.Load or Op.Proj or Op.Phi or
        Op.Add or Op.Sub or Op.Mul or Op.Shl or Op.ZExt or Op.SExt or Op.Trunc or
        Op.CmpEq or Op.CmpNe or Op.Branch or Op.Jump;
}

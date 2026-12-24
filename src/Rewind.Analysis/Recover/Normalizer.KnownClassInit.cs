using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    private readonly HashSet<Node> _pendingKnownClassInitProof = [];

    private TypeSig? KnownClassForInit(Node value)
    {
        value = Resolve(value);
        if (value.Op == Op.SlotValue)
        {
            if (program.Defaults.Slots.TryGetValue(value.UImm, out TypeDef? type)) return type.Sig;
            return program.Model.ResolveUsageSlot(value.UImm) is { Kind: UsageKind.TypeInfo, Type: { } direct } ? direct : null;
        }
        if (value is not { Op: Op.Load, Type: VT.I64, In: [{ Op: Op.Add, In.Length: 2 } address] }) return null;
        Node descriptor, offset;
        if (address.In[0].IsConst) (descriptor, offset) = (Resolve(address.In[1]), address.In[0]);
        else (descriptor, offset) = (Resolve(address.In[0]), address.In[1]);
        if (!offset.IsConstValue(32) || descriptor.Op != Op.SlotValue ||
            program.Model.ResolveUsageSlot(descriptor.UImm) is not { Kind: UsageKind.MethodDef or UsageKind.MethodRef, Method: { } method } usage) return null;
        TypeSig[] arguments = usage.MethodInst?.ClassArguments ?? [];
        return arguments.Length == 0 ? method.DeclaringType.Sig : program.Model.Sigs.GenericInst(method.DeclaringType, arguments);
    }

    // This is metadata setup, not the managed .cctor. The independently
    // identified original service and its exact SSA argument establish the
    // class identity even when it comes from an rgctx rather than a type slot.
    // Managed type resolution owns metadata validity; .cctor triggers and
    // explicit exceptional/other cold-path actions are outside this matcher.
    private void FoldKnownClassInitFlags()
    {
        if (program.Model.Image.Arch != CpuArch.Arm64 || program.Model.Version != Rewind.Metadata.MetaVersion.V39) return;
        var image = program.Model.Image;
        _fn.Params.TryGetValue(_fn.Regs.StackPointer, out Node? stackPointer);
        int frameSize = ClassInitAllocatedFrameSize();
        HashSet<Node> entryReferences = ClassInitIncomingManagedReferences();
        // Collect facts before replacements can hide an earlier original
        // guard. Facts are local to this unchanged CFG and metadata identity.
        var completedMetadata = KnownDominatingClassInitCompletions();
        foreach (Block block in _fn.Blocks)
        {
            if (block.Terminator is not { Op: Op.Branch } branch ||
                !image.TrySpan(branch.Addr, 4, out _) ||
                !TryClassInitBranch(image.U32(branch.Addr), branch.Addr, out _)) continue;
            if (completedMetadata.TryGetValue(block, out Node? completedCondition))
            {
                _replace[completedCondition] = _b.Const(VT.I1, completedCondition.Op == Op.CmpNe ? 1 : 0);
                _result.ReceiverNotes.Add($"dominating original completion of same metadata class at 0x{branch.Addr:X}; original hot values retained");
                continue;
            }
            if (ClassInitTryGateProof(_fn, block, program.Klass.Bitflags, Resolve, OriginalSlowCall,
                n => IntArg(n, 0), stackPointer, frameSize, true, out Node? tryCondition, out Node? tryCall, out Node? tryKlass))
            {
                // Keep the original gate, handler and all cold reloads. Only
                // the native metadata service itself has no managed effect.
                Node metadataCall = tryCall!;
                _replace[tryCondition!] = _b.Const(VT.I1, tryCondition!.Op == Op.CmpNe ? 0 : 1);
                foreach (Node node in ClassInitReferencedNodes(_fn))
                    if (node.Op == Op.Proj && node.Type == VT.I64 && node.Imm == CallResult.IntReturn &&
                        node.In.Length == 1 && ReferenceEquals(node.In[0], metadataCall))
                        _replace[node] = tryKlass!;
                metadataCall.Block!.Nodes.Remove(metadataCall);
                metadataCall.Dead = true;
                _pendingKnownClassInitProof.Remove(metadataCall);
                _result.HelpersRemoved++;
                _result.ReceiverNotes.Add($"metadata-only class initialization at 0x{branch.Addr:X}; original try/handler retained");
                continue;
            }
            if (ClassInitTryGateProof(_fn, block, program.Klass.Bitflags, Resolve, OriginalSlowCall,
                n => IntArg(n, 0), stackPointer, frameSize, false, out _, out tryCall, out _) && tryCall != null)
                _pendingKnownClassInitProof.Add(tryCall);
            bool EntryStore(Node read, Node write) => ClassInitIncomingStorageDisjoint(read, write,
                entryReferences, stackPointer, Resolve, frameSize);
            Node? condition = ClassInitDiamondProofWithFrameCore(block, program.Klass.Bitflags, Resolve, OriginalSlowCall,
                n => IntArg(n, 0), true, out Node? plainCall, stackPointer, frameSize, EntryStore);
            if (condition == null && ClassInitDiamondProofWithFrameCore(block, program.Klass.Bitflags, Resolve, OriginalSlowCall,
                n => IntArg(n, 0), false, out plainCall, stackPointer, frameSize, EntryStore) != null && plainCall != null)
                _pendingKnownClassInitProof.Add(plainCall);
            if (condition == null)
            {
                condition = JoinedClassInitDiamond(block, program.Klass.Bitflags, Resolve, OriginalSlowCall,
                    n => IntArg(n, 0), true, out Node? joinedCall);
                if (condition == null && JoinedClassInitDiamond(block, program.Klass.Bitflags, Resolve, OriginalSlowCall,
                    n => IntArg(n, 0), false, out joinedCall) != null && joinedCall != null)
                    _pendingKnownClassInitProof.Add(joinedCall);
            }
            if (condition == null) continue;
            _replace[condition] = _b.Const(VT.I1, condition.Op == Op.CmpNe ? 1 : 0);
            _result.ReceiverNotes.Add($"original metadata-only class initialization diamond at 0x{branch.Addr:X}");
        }

        bool OriginalSlowCall(Node call)
        {
            if (HelperOf(call) != HelperKind.ClassInitSlow || !image.TrySpan(call.Addr, 4, out _)) return false;
            uint word = image.U32(call.Addr);
            if ((word & 0xfc000000u) != 0x94000000u) return false;
            long relative = ((long)(int)(word << 6) >> 6) * 4;
            return program.Helpers.KindAt(unchecked((ulong)((long)call.Addr + relative))) == HelperKind.ClassInitSlow;
        }
    }

    internal static Node? ClassInitDiamond(Block head, int bitflags, Func<Node, Node> resolve,
        Func<Node, bool> isOriginalSlowCall, Func<Node, Node?> argument)
        => ClassInitDiamondProof(head, bitflags, resolve, isOriginalSlowCall, argument, true, out _);

    // Before argument trimming, ABI clobbers can still feed live phis. Retain
    // the exact original helper while cleanup resolves them; this structural
    // proof never folds a guard or equates different output values.
    internal static Node? ClassInitDiamondProof(Block head, int bitflags, Func<Node, Node> resolve,
        Func<Node, bool> isOriginalSlowCall, Func<Node, Node?> argument, bool checkOutputs, out Node? slowCall)
        => ClassInitDiamondProofWithFrame(head, bitflags, resolve, isOriginalSlowCall, argument, checkOutputs, out slowCall, null);

    internal static Node? ClassInitDiamondProofWithFrame(Block head, int bitflags, Func<Node, Node> resolve,
        Func<Node, bool> isOriginalSlowCall, Func<Node, Node?> argument, bool checkOutputs, out Node? slowCall,
        Node? stackPointer, int frameSize = 0)
        => ClassInitDiamondProofWithFrameCore(head, bitflags, resolve, isOriginalSlowCall, argument,
            checkOutputs, out slowCall, stackPointer, frameSize, null);

    private static Node? ClassInitDiamondProofWithFrameCore(Block head, int bitflags, Func<Node, Node> resolve,
        Func<Node, bool> isOriginalSlowCall, Func<Node, Node?> argument, bool checkOutputs, out Node? slowCall,
        Node? stackPointer, int frameSize, Func<Node, Node, bool>? entryStore)
    {
        slowCall = null;
        if (head.Terminator is not { Op: Op.Branch, In.Length: 1 } branch || head.Succs.Count != 2) return null;
        Node condition = resolve(branch.In[0]);
        if (condition.Op is not (Op.CmpEq or Op.CmpNe) || condition.In.Length != 2 ||
            !resolve(condition.In[1]).IsConstValue(0)) return null;
        Node and = resolve(condition.In[0]);
        if (and.Op != Op.And || and.In.Length != 2 || !resolve(and.In[1]).IsConstValue(1)) return null;
        Node bits = resolve(and.In[0]);
        if (bits.Op is Op.ZExt or Op.SExt && bits.In.Length == 1) bits = resolve(bits.In[0]);
        if (bits.Op != Op.Load || bits.Type is not (VT.I8 or VT.I16) || bits.In.Length != 1) return null;
        Node address = resolve(bits.In[0]);
        if (address.Op != Op.Add || address.In.Length != 2 || !resolve(address.In[1]).IsConstValue(bitflags)) return null;
        Node klass = resolve(address.In[0]);
        int hotIndex = condition.Op == Op.CmpNe ? 0 : 1;
        Block hot = head.Succs[hotIndex], cold = head.Succs[1 - hotIndex];
        Block hotPred = head;
        // Skip a single empty register-copy trampoline (e.g. "mov x8, x0") on the fast path.
        if (hot.Preds.Count == 1 && ReferenceEquals(hot.Preds[0], head) &&
            hot.Scope == head.Scope && !hot.Phis.Any(p => !p.Dead) &&
            hot.Succs.Count == 1 && cold.Succs.Count == 1 && ReferenceEquals(hot.Succs[0], cold.Succs[0]) &&
            hot.Nodes.All(n => n.Dead || n.Op == Op.Jump))
        {
            hotPred = hot;
            hot = hot.Succs[0];
        }
        if (head.Scope != cold.Scope || head.Scope != hot.Scope || cold.Preds.Count != 1 ||
            !ReferenceEquals(cold.Preds[0], head) || cold.Succs.Count != 1 || !ReferenceEquals(cold.Succs[0], hot) ||
            cold.Terminator is not { Op: Op.Jump } || cold.Phis.Any(p => !p.Dead)) return null;
        Node[] nodes = cold.Nodes.Where(n => !n.Dead).ToArray();
        Node[] calls = nodes.Where(n => n.Op is Op.Call or Op.TailCall).ToArray();
        if (calls.Length != 1 || calls[0].Op != Op.Call ||
            calls[0].Aux is not CallInfo { NoReturn: false } || !isOriginalSlowCall(calls[0]) ||
            argument(calls[0]) is not { } arg || !ReferenceEquals(resolve(arg), klass)) return null;
        Node call = calls[0];
        if (nodes.Any(n => n.Op switch
        {
            Op.Call => !ReferenceEquals(n, call),
            Op.Proj => n.In.Length != 1 || !ReferenceEquals(n.In[0], call) || n.Imm != CallResult.IntReturn,
            Op.Store => n.Addr != call.Addr || !Rewind.Analysis.Arm64.A64Lifter.IsPadStateStore(n, stackPointer),
            Op.Load or Op.Add or Op.Const or Op.Param or Op.Jump or Op.ZExt or Op.SExt or Op.Trunc => false,
            _ => true
        })) return null;
        slowCall = call;
        if (!checkOutputs) return condition; // Evidence retention only; no replacement.
        int hi = hot.Preds.IndexOf(hotPred), ci = hot.Preds.IndexOf(cold);
        if (hi < 0 || ci < 0) return null;
        var matchedLoads = new HashSet<Node>();
        foreach (Node phi in hot.Phis.Where(p => !p.Dead))
            if (phi.In.Length != hot.Preds.Count || !Same(phi.In[hi], phi.In[ci], 0)) return null;
        // A cold load is accepted only when it repeats the same load already
        // supplying the bypass edge. No arbitrary load or user effect vanishes.
        if (nodes.Any(n => n.Op switch
        {
            Op.Call => !ReferenceEquals(n, call),
            Op.Proj => n.In.Length != 1 || !ReferenceEquals(n.In[0], call) || n.Imm != CallResult.IntReturn,
            Op.Store => n.Addr != call.Addr || !Rewind.Analysis.Arm64.A64Lifter.IsPadStateStore(n, stackPointer),
            Op.Load => !matchedLoads.Contains(n),
            Op.Add or Op.Const or Op.Param or Op.Jump or Op.ZExt or Op.SExt or Op.Trunc => false,
            _ => true
        })) return null;
        return condition;

        bool Same(Node left, Node right, int depth)
        {
            left = resolve(left); right = resolve(right);
            if (ReferenceEquals(left, right)) return true;
            if (depth >= 16 || left.Type != right.Type) return false;
            if (right.Op == Op.Proj && right.Imm == CallResult.IntReturn && right.In.Length == 1 &&
                ReferenceEquals(right.In[0], call)) return ReferenceEquals(left, klass);
            if (left.IsConst && right.IsConst) return left.UImm == right.UImm;
            if (ClassInitSpillReload(left, right, stackPointer, resolve, n => ReferenceEquals(n, call)))
            {
                matchedLoads.Add(right);
                return true;
            }
            if (left.Op == Op.Phi && MergedMetadataReloadUnchanged(left, right, resolve,
                (a, b) => Same(a, b, depth + 1), n => ReferenceEquals(n, call), out Node? mergedRead))
            {
                matchedLoads.Add(mergedRead!);
                return true;
            }
            if (left.Op != right.Op || left.In.Length != right.In.Length || left.Op is not (Op.Add or Op.Load or Op.ZExt or Op.SExt or Op.Trunc)) return false;
            for (int i = 0; i < left.In.Length; i++) if (!Same(left.In[i], right.In[i], depth + 1)) return false;
            if (right.Op == Op.Load)
            {
                if (!MetadataReloadUnchanged(left, right, n => ReferenceEquals(n, call),
                    n => ClassInitMetadataStackDisjoint(left, n, stackPointer, resolve, frameSize) ||
                        ClassInitSameBaseStoreDisjoint(left, n, resolve) ||
                        Rewind.Analysis.Arm64.A64Lifter.IsPadStateStore(n, stackPointer) ||
                        entryStore?.Invoke(left, n) == true)) return false;
                matchedLoads.Add(right);
            }
            return true;
        }
    }

    // Several native guards can share one metadata-only slow block. Prove one
    // incoming edge at a time: its phi inputs select the exact guarded klass.
    // The other predecessors, their guards and their effects remain untouched.
    internal static Node? JoinedClassInitDiamond(Block head, int bitflags, Func<Node, Node> resolve,
        Func<Node, bool> isOriginalSlowCall, Func<Node, Node?> argument, bool checkOutputs, out Node? slowCall)
    {
        slowCall = null;
        if (head.Terminator is not { Op: Op.Branch, In.Length: 1 } branch || head.Succs.Count != 2) return null;
        Node condition = resolve(branch.In[0]);
        if (condition.Op is not (Op.CmpEq or Op.CmpNe) || condition.In.Length != 2 || !resolve(condition.In[1]).IsConstValue(0)) return null;
        Node mask = resolve(condition.In[0]);
        if (mask.Op != Op.And || mask.In.Length != 2 || !resolve(mask.In[1]).IsConstValue(1)) return null;
        Node bits = resolve(mask.In[0]);
        if (bits.Op is Op.ZExt or Op.SExt && bits.In.Length == 1) bits = resolve(bits.In[0]);
        if (bits.Op != Op.Load || bits.Type is not (VT.I8 or VT.I16) || bits.In.Length != 1) return null;
        Node address = resolve(bits.In[0]);
        if (address.Op != Op.Add || address.In.Length != 2 || !resolve(address.In[1]).IsConstValue(bitflags)) return null;
        Node klass = resolve(address.In[0]);
        int hotIndex = condition.Op == Op.CmpNe ? 0 : 1;
        Block hot = head.Succs[hotIndex], cold = head.Succs[1 - hotIndex], hotPredecessor = head;
        int edge = cold.Preds.IndexOf(head);
        if (edge < 0 || cold.Scope != head.Scope || cold.Succs.Count != 1 || cold.Terminator is not { Op: Op.Jump }) return null;
        var seen = new HashSet<Block>();
        while (!ReferenceEquals(hot, cold.Succs[0]))
        {
            if (seen.Count >= 8 || !seen.Add(hot) || hot.Scope != head.Scope || hot.Preds.Count != 1 ||
                !ReferenceEquals(hot.Preds[0], hotPredecessor) || hot.Phis.Any(p => !p.Dead) ||
                hot.Succs.Count != 1 || hot.Terminator is not { Op: Op.Jump } ||
                hot.Nodes.Any(n => !n.Dead && n.Op != Op.Jump)) return null;
            hotPredecessor = hot; hot = hot.Succs[0];
        }
        if (hot.Scope != head.Scope || ReferenceEquals(hot, cold) || ReferenceEquals(hot, head)) return null;
        Node[] nodes = cold.Nodes.Where(n => !n.Dead).ToArray();
        Node[] calls = nodes.Where(n => n.Op is Op.Call or Op.TailCall).ToArray();
        if (calls.Length != 1 || calls[0].Op != Op.Call || calls[0].Aux is not CallInfo { NoReturn: false } ||
            !isOriginalSlowCall(calls[0]) || argument(calls[0]) is not { } arg || !ReferenceEquals(Edge(arg), klass)) return null;
        Node call = calls[0];
        if (nodes.Any(n => n.Op switch
        {
            Op.Call => !ReferenceEquals(n, call),
            Op.Proj => n.In.Length != 1 || !ReferenceEquals(n.In[0], call),
            Op.Add or Op.Const or Op.Param or Op.Jump or Op.ZExt or Op.SExt or Op.Trunc => false,
            _ => true
        })) return null;
        slowCall = call;
        if (!checkOutputs) return condition; // Retain proof only; never fold here.
        int hi = hot.Preds.IndexOf(hotPredecessor), ci = hot.Preds.IndexOf(cold);
        if (hi < 0 || ci < 0) return null;
        foreach (Node phi in hot.Phis.Where(p => !p.Dead))
            if (phi.In.Length != hot.Preds.Count || !Same(phi.In[hi], phi.In[ci], 0)) return null;
        return condition;

        Node Edge(Node node)
        {
            for (int depth = 0; depth < 16; depth++)
            {
                node = resolve(node);
                if (node.Op != Op.Phi || !ReferenceEquals(node.Block, cold)) return node;
                if (node.In.Length != cold.Preds.Count || ReferenceEquals(node.In[edge], node)) return node;
                node = node.In[edge];
            }
            return node;
        }
        bool Same(Node left, Node right, int depth)
        {
            left = resolve(left); right = Edge(right);
            if (ReferenceEquals(left, right)) return true;
            if (depth >= 16 || left.Type != right.Type) return false;
            if (right.Op == Op.Proj && right.In.Length == 1 && ReferenceEquals(right.In[0], call) && right.Imm == CallResult.IntReturn)
                return ReferenceEquals(left, klass);
            if (left.IsConst && right.IsConst) return left.UImm == right.UImm;
            if (left.Op != right.Op || left.In.Length != right.In.Length || left.Op is not (Op.Add or Op.ZExt or Op.SExt or Op.Trunc)) return false;
            for (int i = 0; i < left.In.Length; i++) if (!Same(left.In[i], right.In[i], depth + 1)) return false;
            return true;
        }
    }

    // Same-address reloads may bridge a runtime-only helper, but never a game
    // write/call. Every predecessor path must reach the original successful
    // read; cycles, scope transitions and an unproven entry path reject.
    internal static bool MetadataReloadUnchanged(Node original, Node reload, Func<Node, bool> runtimeOnly,
        Func<Node, bool>? nonAliasingStore = null, Func<Block, bool>? transparentTryBody = null)
    {
        if (original.Op != Op.Load || reload.Op != Op.Load || original.Type != reload.Type ||
            original.Block is not { } origin || reload.Block is not { } target || origin.Scope != target.Scope)
            return false;
        int originalIndex = origin.Nodes.IndexOf(original), reloadIndex = target.Nodes.IndexOf(reload);
        if (originalIndex < 0 || reloadIndex < 0) return false;
        var active = new HashSet<Block>();
        var done = new HashSet<Block>();
        int budget = 128;
        return Visit(target, reloadIndex);

        bool Visit(Block block, int end)
        {
            if (--budget < 0 || block.Scope != origin.Scope && transparentTryBody?.Invoke(block) != true || !active.Add(block)) return false;
            int start = ReferenceEquals(block, origin) ? originalIndex + 1 : 0;
            if (start > end) return false;
            for (int i = start; i < end; i++)
            {
                Node n = block.Nodes[i];
                if (!n.Dead && n.IsEffect && n.Op is not (Op.Load or Op.Jump or Op.Branch) && !runtimeOnly(n) &&
                    !(n.Op == Op.Store && nonAliasingStore?.Invoke(n) == true))
                    return false;
            }
            if (!ReferenceEquals(block, origin))
            {
                if (block.Preds.Count == 0) return false;
                foreach (Block predecessor in block.Preds)
                    if (!done.Contains(predecessor) && !Visit(predecessor, predecessor.Nodes.Count)) return false;
            }
            active.Remove(block);
            done.Add(block);
            return true;
        }
    }

}

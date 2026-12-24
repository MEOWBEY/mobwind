using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private sealed record Arm64OutlinedCleanupPlan(
        Arm64OutlinedCleanupShape Shape,
        int FrameOffset,
        int ResourceOffset,
        TypeSig? ResourceType,
        MethodDef? DisposeMethod,
        TypeSig ExceptionType);

    private readonly Dictionary<Node, Arm64OutlinedCleanupPlan> _arm64OutlinedCleanupPlans = [];

    /// <summary>
    /// Plans safe HIR expansion for extended ARM64 outlined cleanup helpers
    /// (<see cref="Arm64OutlinedCleanupShapes"/>): currently <c>DisposeIfNotNull</c> and <c>BareRetNoOp</c>.
    /// The 16-byte <c>{ pendingException, &amp;resource }</c> carrier's pointer-packing write is only
    /// suppressed once every consumer of that slot is proved to be an accepted cleanup call.
    /// </summary>
    private void PlanArm64OutlinedCleanups()
    {
        if (_ptr != 8 || InvokerFlow() is not { } flow) return;
        TypeDef? exceptionDef = _m.FindType("System.Exception");
        TypeDef? disposableDef = _m.FindType("System.IDisposable");
        if (exceptionDef is not { IsValueType: false, IsInterface: false }) return;
        MethodDef? disposeMethod = disposableDef?.Methods.FirstOrDefault(m =>
            m.Name == "Dispose" && !m.IsStatic && m.ReturnType.IsVoid && m.Parameters.Length == 0 && m.GenericParameters.Length == 0);

        Node[] nodes = _fn.Blocks.SelectMany(block => block.Phis.Concat(block.Nodes)).Where(node => !node.Dead).ToArray();
        var groups = new Dictionary<int, List<(Node Call, Arm64OutlinedCleanupShape Shape)>>();
        foreach (Node call in nodes)
        {
            if (call.Op != Op.Call || call.Block == null ||
                call.Aux is not CallInfo { Indirect: false, Intrinsic: null, NoReturn: false } info ||
                info.Slots.Count != call.In.Length || info.Slots.Distinct().Count() != info.Slots.Count ||
                IntAt(call, 0) is not { } context || !InvokerFrame(context, out int at) ||
                at >= 0 || (at & 7) != 0 || (long)at + 16 > 0 ||
                _p.Arm64OutlinedCleanupAt(info.Target) is not { } shape ||
                shape.Kind is not (Arm64OutlinedCleanupKind.DisposeIfNotNull or Arm64OutlinedCleanupKind.BareRetNoOp))
                continue;
            if (!groups.TryGetValue(at, out var group)) groups[at] = group = [];
            group.Add((call, shape));
        }
        if (groups.Count == 0) return;

        foreach (var (at, group) in groups)
        {
            if (group.Select(g => g.Shape.Kind).Distinct().Count() != 1) continue;
            Arm64OutlinedCleanupKind kind = group[0].Shape.Kind;
            if (kind == Arm64OutlinedCleanupKind.DisposeIfNotNull && (disposableDef == null || disposeMethod == null))
                continue;
            if (group.Any(g => Projections(g.Call).Values.Any(IsUsed))) continue;

            var calls = group.Select(g => g.Call).ToHashSet();
            Node? pendingInitial = null;
            Node? resourcePack = null;
            var pendingReads = new HashSet<Node>();
            bool valid = true;
            foreach (Node node in nodes)
            {
                if (node.Op is not (Op.Load or Op.Store) || node.In.Length == 0 ||
                    !InvokerFrame(node.In[0], out int offset)) continue;
                int bytes = node.Op == Op.Load ? node.Type.Bytes() : node.In[1].Type.Bytes();
                if ((long)offset >= (long)at + 16 || (long)offset + bytes <= at) continue;
                if (node.Op == Op.Load)
                {
                    if (offset == at) pendingReads.Add(node);
                    continue;
                }
                if (bytes != 8 || offset < at || (offset - at) % 8 != 0 || node.Aux != null)
                { valid = false; break; }
                if (offset == at)
                {
                    if (node.In[1].IsConstValue(0))
                    {
                        if (pendingInitial != null) { valid = false; break; }
                        pendingInitial = node;
                    }
                    continue;
                }
                if (node.Op != Op.Store || resourcePack != null || !InvokerWordStore(node) ||
                    !InvokerFrame(node.In[1], out int cell) ||
                    cell >= 0 || (cell & 7) != 0 || (long)cell + 8 > 0 ||
                    ((long)cell < (long)at + 16 && (long)at < (long)cell + 8))
                { valid = false; break; }
                resourcePack = node;
            }
            if (!valid || pendingInitial == null || resourcePack == null) continue;
            InvokerFrame(resourcePack.In[1], out int resourceAt);

            TypeSig? resourceType = null;
            if (kind == Arm64OutlinedCleanupKind.DisposeIfNotNull)
            {
                if (!_frameTypes.TryGetValue(resourceAt, out resourceType) || resourceType.IsValueType || Open(resourceType))
                    continue;
                if (resourceType.Key != disposableDef!.Sig.Key &&
                    !ImplementsInterface(resourceType, disposableDef!))
                    continue;
            }

            if (!PrivateArm64CleanupCarrier(nodes, at, resourcePack, pendingInitial, calls)) continue;
            if (!StructuredCleanupInitialized([resourcePack, pendingInitial], calls, pendingReads, flow)) continue;

            if (!_frameTypes.ContainsKey(at))
            {
                _frameTypes[at] = exceptionDef.Sig;
                RefinedFrameTypes[at] = exceptionDef.Sig;
                FrameTypesRefined = true;
            }
            if (!_frameVotes.TryGetValue(at, out HashSet<TypeSig>? votes)) _frameVotes[at] = votes = [];
            votes.Add(exceptionDef.Sig);

            foreach (var (call, shape) in group)
                _arm64OutlinedCleanupPlans[call] = new(shape, at, resourceAt, resourceType, disposeMethod, exceptionDef.Sig);
            _spillStores.Add(resourcePack);
        }
    }

    private bool ImplementsInterface(TypeSig type, TypeDef iface)
    {
        var seen = new HashSet<TypeDef>();
        var stack = new Stack<TypeDef>();
        if (type.Definition is { } def) stack.Push(def);
        while (stack.TryPop(out TypeDef? cur))
        {
            if (!seen.Add(cur)) continue;
            if (ReferenceEquals(cur, iface)) return true;
            foreach (TypeSig impl in cur.Interfaces)
                if (impl.Definition is { } implDef) stack.Push(implDef);
            if (cur.BaseType?.Definition is { } parent) stack.Push(parent);
        }
        return false;
    }

    private bool PrivateArm64CleanupCarrier(Node[] nodes, int start, Node packing, Node pendingInitial, HashSet<Node> consumers)
    {
        long end = (long)start + 16;
        var frameCache = new Dictionary<Node, bool>();
        var derivedCache = new Dictionary<Node, bool>();
        var afterLifetime = new HashSet<Block>();
        void CollectReachable(Node origin)
        {
            if (origin.Block == null) return;
            var stack = new Stack<Block>(origin.Block.Succs);
            while (stack.TryPop(out Block? b))
                if (afterLifetime.Add(b))
                    foreach (Block s in b.Succs) stack.Push(s);
        }
        CollectReachable(packing);
        CollectReachable(pendingInitial);
        bool AfterInit(Node n)
        {
            if (n.Block == null) return true;
            if (afterLifetime.Contains(n.Block)) return true;
            if (ReferenceEquals(n.Block, packing.Block) && n.Block.Nodes.IndexOf(n) > n.Block.Nodes.IndexOf(packing)) return true;
            if (ReferenceEquals(n.Block, pendingInitial.Block) && n.Block.Nodes.IndexOf(n) > n.Block.Nodes.IndexOf(pendingInitial)) return true;
            return false;
        }
        bool Frame(Node value) => InvokerCarriesFrame(value, frameCache, []);
        bool Derived(Node value, HashSet<Node> active)
        {
            if (derivedCache.TryGetValue(value, out bool known)) return known;
            if (active.Count >= 128 || !active.Add(value)) return true;
            bool found = InvokerFrame(value, out int at) && at >= start && at < end;
            if (!found && value.Op is not (Op.Param or Op.Const or Op.SlotValue or Op.Load or Op.Proj or Op.Idiom))
                found = value.In.Any(input => Derived(input, active));
            active.Remove(value);
            derivedCache[value] = found;
            return found;
        }
        foreach (Node node in nodes)
        {
            if (node.Op is Op.Call or Op.TailCall)
            {
                if (node.Aux is not CallInfo info || info.Slots.Count != node.In.Length ||
                    info.Slots.Distinct().Count() != info.Slots.Count) return false;
                for (int input = 0; input < node.In.Length; input++)
                {
                    Node value = node.In[input];
                    if (consumers.Contains(node) && info.Slots[input] != new ArgSlot(ArgSlotKind.IntReg, 0)) continue;
                    if (!Frame(value) && !Derived(value, [])) continue;
                    if (consumers.Contains(node) && info.Slots[input] == new ArgSlot(ArgSlotKind.IntReg, 0) &&
                        InvokerFrame(value, out int table) && table == start) continue;
                    if (Derived(value, [])) return false;
                    if (!AfterInit(node)) continue;
                    if (!InvokerFrame(value, out int at) || at < end) return false;
                }
                continue;
            }
            if (node.Op is Op.Load or Op.Store && node.In.Length > 0 && Frame(node.In[0]) &&
                !InvokerFrame(node.In[0], out _)) return false;
            if (node.Op == Op.Store && node.In.Length == 2 && Frame(node.In[1]) && !ReferenceEquals(node, packing)) return false;
            if (node.Op == Op.Return && node.In.Any(Frame)) return false;
            for (int input = 0; input < node.In.Length; input++)
            {
                if (!Derived(node.In[input], [])) continue;
                if (node.Op is Op.Load or Op.Store && input == 0 && InvokerFrame(node.In[0], out _)) continue;
                if (node.Op is Op.Add or Op.Sub && node.In.Length == 2 && input == 0 && node.In[1].IsConst) continue;
                if (node.Op == Op.Add && node.In.Length == 2 && input == 1 && node.In[0].IsConst) continue;
                if (node.Op == Op.Phi && InvokerFrame(node, out int at) &&
                    node.In.All(value => InvokerFrame(value, out int from) && from == at)) continue;
                return false;
            }
        }
        return true;
    }

    private bool EmitArm64OutlinedCleanup(Node call, bool tail)
    {
        if (!_arm64OutlinedCleanupPlans.TryGetValue(call, out Arm64OutlinedCleanupPlan? plan)) return false;
        HExpr NonZero(HExpr value) => new HCompare(HCompareOp.Ne, value, new HConst(null, value.Type)) { Type = _bool };
        HExpr Local(HVar variable) => new HLocal(variable) { Type = variable.Type };
        int scope = _cur.Scope;
        HBlock Block()
        {
            var block = new HBlock { Id = _h.Blocks.Count, Scope = scope };
            _h.Blocks.Add(block);
            return block;
        }

        if (plan.Shape.Kind == Arm64OutlinedCleanupKind.DisposeIfNotNull)
        {
            TypeSig ifaceSig = plan.DisposeMethod!.DeclaringType.Sig;
            HVar resource = _h.NewLocal(plan.ResourceType!, "disposeTarget");
            HBlock doDispose = Block(), checkPending = Block();
            Emit(new HAssign(Local(resource), new HLocal(FrameVar(plan.ResourceOffset, plan.ResourceType!)) { Type = plan.ResourceType }), call.Addr);
            Emit(new HBranch(NonZero(Local(resource)), doDispose, checkPending), call.Addr);
            _cur = doDispose;
            Emit(new HEval(new HCall
            {
                Method = plan.DisposeMethod!,
                DeclaringType = ifaceSig,
                This = Local(resource),
                Virtual = true,
                Type = _void,
            }), call.Addr);
            Emit(new HJump(checkPending), call.Addr);
            _cur = checkPending;
        }

        HVar pending = _h.NewLocal(plan.ExceptionType, "cleanupPending");
        HBlock rethrow = Block(), onward = Block();
        Emit(new HAssign(Local(pending), new HLocal(FrameVar(plan.FrameOffset, plan.ExceptionType)) { Type = plan.ExceptionType }), call.Addr);
        Emit(new HBranch(NonZero(Local(pending)), rethrow, onward), call.Addr);
        _cur = rethrow;
        Emit(new HThrow(Local(pending)), call.Addr);
        _cur = onward;
        if (tail) Emit(new HReturn(null), call.Addr);
        return true;
    }
}

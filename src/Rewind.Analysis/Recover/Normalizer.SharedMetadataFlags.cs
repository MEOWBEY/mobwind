using Rewind.Analysis.Arm64;
using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    private sealed record MetadataFlagGuard(Block Guard, Block Ready, Node Branch, bool Nonzero,
        ulong Flag, HashSet<Node> Values, List<Block> Slow, HashSet<Node> Stores);

    // A compiler can hoist several flag reads into different predecessors and share one slow
    // initializer. Prove the whole closed group while its real metadata calls still exist.
    // Only the control uses change; ordinary class initialization and unrelated flag uses remain.
    private void NormalizeSharedMetadataFlags(IReadOnlyDictionary<Node, ulong>? deferredStores = null)
    {
        if (_fn.TryRegions.Count != 0) return;
        var cfg = new Cfg(_fn);
        var candidates = new List<MetadataFlagGuard>();
        foreach (Block guard in cfg.ReversePostOrder)
        {
            if (guard.Scope != -1 || guard.Terminator is not { Op: Op.Branch, In.Length: 1 } branch ||
                guard.Succs.Count != 2 || ReferenceEquals(guard.Succs[0], guard.Succs[1]) ||
                !MergedMetadataFlag(branch.In[0], cfg, out ulong flag, out bool nonzero, out HashSet<Node> values))
                continue;
            Block ready = guard.Succs[nonzero ? 0 : 1], slow = guard.Succs[nonzero ? 1 : 0];
            if (ready.Scope != -1 || !SharedMetadataPath(guard, slow, ready, flag, out List<Block> path, out HashSet<Node> stores, deferredStores: deferredStores))
                continue;
            candidates.Add(new(guard, ready, branch, nonzero, flag, values, path, stores));
        }
        if (candidates.Count == 0) return;

        Node[] nodes = _fn.Blocks.SelectMany(b => b.Phis.Concat(b.Nodes)).Where(n => !n.Dead).ToArray();
        var users = new Dictionary<Node, HashSet<Node>>();
        foreach (Node node in nodes)
        foreach (Node raw in node.In)
        {
            Node input = Resolve(raw);
            if (!users.TryGetValue(input, out HashSet<Node>? uses)) users[input] = uses = [];
            uses.Add(node);
        }
        // Ignore dead scalar bookkeeping, but every memory access/call/control use is observable
        // for this proof. In particular an otherwise unused flag load is not silently discarded.
        var live = new HashSet<Node>();
        var pending = new Stack<Node>(nodes.Where(n => n.IsEffect));
        while (pending.Count != 0)
        {
            Node node = Resolve(pending.Pop());
            if (!live.Add(node)) continue;
            foreach (Node input in node.In) pending.Push(input);
        }

        // Several original diamonds may guard the same private byte at different joins. They
        // must be proved together: treating one diamond alone would leave the others' real
        // reads/stores outside the closed protocol. Each join still keeps its own edge proof.
        foreach (var group in candidates.GroupBy(c => c.Flag))
        {
            MetadataFlagGuard[] guards = group.ToArray();
            var region = guards.SelectMany(c => c.Slow).ToHashSet();
            var stores = guards.SelectMany(c => c.Stores).ToHashSet();
            var values = guards.SelectMany(c => c.Values).ToHashSet();
            var branches = guards.Select(c => c.Branch).ToHashSet();
            if (guards.Any(c => region.Contains(c.Guard) || region.Contains(c.Ready))) continue;

            // Every incoming edge must be one of these original flag tests or remain inside the
            // proved slow region. An independent entry could still execute/read the flag store.
            bool closed = true;
            foreach (Block block in region)
            foreach (Block predecessor in block.Preds)
                if (!region.Contains(predecessor) &&
                    !guards.Any(c => ReferenceEquals(c.Guard, predecessor) && ReferenceEquals(c.Slow[0], block)))
                    closed = false;
            if (!closed || guards.Any(c => !SameSharedMetadataJoin(c, values))) continue;

            // Values defined on a removed path may leave only through the matching ready-phi edge.
            // A helper result or a slow-only definition used directly after the join blocks removal.
            foreach (Node node in nodes)
            {
                if (!live.Contains(node)) continue;
                for (int i = 0; i < node.In.Length; i++)
                {
                    Node input = Resolve(node.In[i]);
                    if (input.Block == null || !region.Contains(input.Block) ||
                        node.Block != null && region.Contains(node.Block)) continue;
                    if (node.Op != Op.Phi || !guards.Any(candidate =>
                        ReferenceEquals(node.Block, candidate.Ready) && node.In.Length == candidate.Ready.Preds.Count &&
                        candidate.Slow.Contains(candidate.Ready.Preds[i]) && candidate.Slow.Contains(input.Block)))
                        closed = false;
                }
            }
            if (!closed) continue;

            // The byte belongs to this compiler protocol only when all its actual reads/stores and
            // all consumers of the tested values belong to this group. Also reject a derived flag
            // address escaping through a call, another memory access or a scalar result.
            foreach (Node node in nodes)
            {
                if (!live.Contains(node)) continue;
                if (node.Op is Op.Load or Op.Store && node.In.Length != 0 &&
                    InvariantInteger(node.In[0], out ulong address))
                {
                    int width = node.Op == Op.Load ? node.Type.Bytes() :
                        node.In.Length == 2 ? node.In[1].Type.Bytes() : 0;
                    if (width > 0 && address <= group.Key && group.Key - address < (ulong)width &&
                        !(node.Op == Op.Load && values.Contains(node) || node.Op == Op.Store && stores.Contains(node)))
                        closed = false;
                }
                if (values.Contains(node) && users.TryGetValue(node, out HashSet<Node>? uses) &&
                    uses.Any(use => live.Contains(use) && !values.Contains(use) && !branches.Contains(use)))
                    closed = false;
            }
            if (!closed || !PrivateMetadataFlagAddress(group.Key, values, stores, live, users)) continue;

            foreach (MetadataFlagGuard candidate in guards)
            {
                candidate.Branch.In[0] = _b.Const(VT.I1, candidate.Nonzero ? 1 : 0);
                _result.GuardsRemoved++;
            }
            // Each ordinary byte read is now used only by these replaced tests or dead scalar
            // bookkeeping. Loads are effects in the IR, so leaving one alive would still emit an
            // opaque native flag read even after its whole closed protocol was proved. Rewrite only
            // these proved original reads in place; the deferred completion path uses no replacement
            // pass. Keep all stores/calls until unreachable-block cleanup removes the slow region.
            foreach (Node value in values)
            {
                if (value.Op != Op.Load) continue;
                value.Op = Op.Const;
                value.In = [];
                value.Imm = 1;
                value.Aux = null;
            }
        }
    }

    private bool MergedMetadataFlag(Node condition, Cfg cfg, out ulong flag, out bool nonzero, out HashSet<Node> values)
    {
        flag = 0; nonzero = false; values = [];
        condition = Resolve(condition);
        if (condition.Op is not (Op.CmpEq or Op.CmpNe) || condition.In.Length != 2) return false;
        Node left = Resolve(condition.In[0]), right = Resolve(condition.In[1]);
        Node value;
        if (right.IsConstValue(0)) value = left;
        else if (left.IsConstValue(0)) value = right;
        else return false;
        nonzero = condition.Op == Op.CmpNe;
        var found = new HashSet<Node> { condition };
        var open = new HashSet<Node>();
        var flagGraph = new HashSet<Node>();
        var grounded = new HashSet<Node>();
        ulong? address = null;
        bool Visit(Node raw, int depth)
        {
            Node node = Resolve(raw);
            if (depth > 32 || found.Count > 128 || !node.Type.IsInt() || node.Type.Bits() < 8 || node.Dead) return false;
            // A completed slow path may carry its literal one around a loop. Cyclic phis
            // are grounded only by this literal and real reads of one identical private byte;
            // address.HasValue below still requires an actual flag load, and every other leaf
            // is rejected. Keep shared literal nodes out of the private protocol's use set.
            flagGraph.Add(node);
            if (node.IsConstValue(1)) { grounded.Add(node); return true; }
            found.Add(node);
            if (!open.Add(node)) return node.Op == Op.Phi;
            try
            {
                if (node.Op is Op.ZExt or Op.SExt or Op.Trunc && node.In.Length == 1 &&
                    node.In[0].Type.IsInt() && node.In[0].Type.Bits() >= 8 &&
                    (node.Op == Op.Trunc ? node.Type.Bits() <= node.In[0].Type.Bits() : node.Type.Bits() >= node.In[0].Type.Bits()))
                    return Visit(node.In[0], depth + 1);
                if (node.Op == Op.Phi && node.Block is { } block && block.Phis.Contains(node) &&
                    cfg.IsReachable(block) && node.In.Length == block.Preds.Count && node.In.Length is >= 2 and <= 16 &&
                    block.Preds.All(cfg.IsReachable))
                    return node.In.All(input => input.Type == node.Type && Visit(input, depth + 1));
                if (node.Op != Op.Load || node.Type != VT.I8 || node.In.Length != 1 ||
                    !OrdinaryMetadataFlagAccess(node, store: false) || !InvariantInteger(node.In[0], out ulong slot) ||
                    address.HasValue && address.Value != slot) return false;
                address = slot;
                grounded.Add(node);
                return true;
            }
            finally { open.Remove(node); }
        }
        // TBZ/TBNZ can test the low bit of the byte instead of comparing it as a whole. The
        // only permitted writes below are byte stores of one to an initially zero private flag.
        value = Resolve(value);
        if (value.Op == Op.And && value.In.Length == 2)
        {
            Node a = Resolve(value.In[0]), b = Resolve(value.In[1]);
            if (!a.IsConstValue(1) && !b.IsConstValue(1)) return false;
            found.Add(value);
            value = a.IsConstValue(1) ? b : a;
        }
        if (!Visit(value, 0) || !address.HasValue) return false;
        // Every cyclic component needs its own reachable real flag/one leaf. One unrelated
        // grounded branch must not give an otherwise seedless Phi cycle a concrete value.
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (Node node in flagGraph)
                if (!grounded.Contains(node) && node.In.Any(input => grounded.Contains(Resolve(input))))
                    grew |= grounded.Add(node);
        }
        if (flagGraph.Any(node => !grounded.Contains(node))) return false;
        flag = address.Value;
        NativeImage image = program.Model.Image;
        if (image.SectionAt(flag) is not { IsWritable: true, IsExecutable: false } section ||
            (section.Flags & SectionFlags.ZeroFill) == 0 || !image.IsMapped(flag, 1) ||
            image.U8(flag) != 0 || program.Model.ResolveUsageSlot(flag) != null) return false;
        values = found;
        return true;
    }

    private bool OrdinaryMetadataFlagAccess(Node node, bool store)
    {
        NativeImage image = program.Model.Image;
        if (image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 ||
            !_fn.OwnsCodeAddress(node.Addr) ||
            (node.Addr & 3) != 0 || !image.TrySpan(node.Addr, 4, out _)) return false;
        A64Instruction instruction = A64Decoder.Decode(image.U32(node.Addr), node.Addr);
        return instruction.Op == (store ? A64Op.Str : A64Op.Ldr) && !instruction.Vector &&
            instruction.Size == 1 && instruction.Mode is A64Mode.Offset or A64Mode.RegOffset;
    }

    private bool SharedMetadataPath(Block guard, Block first, Block ready, ulong flag,
        out List<Block> path, out HashSet<Node> stores, bool allowPrivateSpills = false,
        IReadOnlyDictionary<Node, ulong>? deferredStores = null)
    {
        path = []; stores = [];
        bool initialized = false;
        var seen = new HashSet<Block> { guard, ready };
        for (Block block = first; !ReferenceEquals(block, ready); block = block.Succs[0])
        {
            if (path.Count == 16 || !seen.Add(block) || block.Scope != -1 ||
                block.Terminator is not { Op: Op.Jump } || block.Succs.Count != 1) return false;
            path.Add(block);
            foreach (Node node in block.Nodes)
            {
                if (node.Dead || node.IsTerminator || !node.IsEffect) continue;
                if (node.Op == Op.Load && OrdinaryTableRead(node) && InvariantInteger(node, out _)) continue;
                if (allowPrivateSpills && OrdinaryPrivateInitializationSpill(node)) continue;
                if (node.Op == Op.Store && node.In.Length == 2 && node.In[1].Type == VT.I8 &&
                    OrdinaryMetadataFlagAccess(node, store: true) &&
                    InvariantInteger(node.In[0], out ulong destination) && destination == flag &&
                    InvariantInteger(node.In[1], out ulong one) && one == 1 &&
                    (deferredStores == null ? initialized :
                        deferredStores.TryGetValue(node, out ulong observed) && observed == flag))
                {
                    initialized = true;
                    stores.Add(node);
                    continue;
                }
                if (deferredStores == null && stores.Count == 0 && IsMetadataInitializer(node)) { initialized = true; continue; }
                return false;
            }
        }
        return initialized && stores.Count != 0;
    }

    private bool SameSharedMetadataJoin(MetadataFlagGuard candidate, HashSet<Node> protocolValues)
    {
        Block ready = candidate.Ready;
        int fast = ready.Preds.IndexOf(candidate.Guard), slow = ready.Preds.IndexOf(candidate.Slow[^1]);
        if (fast < 0 || slow < 0 || ready.Preds.LastIndexOf(candidate.Guard) != fast ||
            ready.Preds.LastIndexOf(candidate.Slow[^1]) != slow) return false;
        var incoming = new Dictionary<Block, Block>();
        Block from = candidate.Guard;
        foreach (Block block in candidate.Slow) { incoming[block] = from; from = block; }

        Node? Project(Node raw)
        {
            Node node = Resolve(raw);
            var seen = new HashSet<Node>();
            while (node.Op == Op.Phi && node.Block is { } block && incoming.TryGetValue(block, out Block? predecessor))
            {
                int index = block.Preds.IndexOf(predecessor);
                if (!seen.Add(node) || index < 0 || block.Preds.LastIndexOf(predecessor) != index ||
                    !block.Phis.Contains(node) || node.In.Length != block.Preds.Count ||
                    node.In.Any(input => input.Type != node.Type)) return null;
                node = Resolve(node.In[index]);
            }
            return node;
        }
        bool Equal(Node a, Node b, int depth)
        {
            Node? x = Project(a), y = Project(b);
            if (x == null || y == null || x.Dead || y.Dead || depth > 32) return false;
            if (ReferenceEquals(x, y)) return true;
            // On the ready edge this protocol's byte is one: either the original test was
            // nonzero or its slow path wrote one. Only values in the fully closed flag proof
            // may compare equal to that literal; comparisons and arbitrary data stay distinct.
            bool ReadyByte(Node value) => value.IsConstValue(1) ||
                protocolValues.Contains(value) && value.Type.IsInt() && value.Type.Bits() >= 8 &&
                value.Op is Op.Load or Op.Phi or Op.ZExt or Op.SExt or Op.Trunc or Op.And;
            if (x.Type == y.Type && ReadyByte(x) && ReadyByte(y)) return true;
            if (x.Op != y.Op || x.Type != y.Type || x.Imm != y.Imm || !ReferenceEquals(x.Aux, y.Aux) ||
                x.In.Length != y.In.Length || x.IsEffect || y.IsEffect ||
                x.Op is Op.Phi or Op.Proj or Op.Param or Op.Undef) return false;
            for (int i = 0; i < x.In.Length; i++)
                if (!Equal(x.In[i], y.In[i], depth + 1)) return false;
            return true;
        }
        return ready.Phis.All(phi => phi.Dead || phi.Op == Op.Phi && phi.In.Length == ready.Preds.Count &&
            phi.In.All(input => input.Type == phi.Type) && Equal(phi.In[fast], phi.In[slow], 0));
    }

    private bool PrivateMetadataFlagAddress(ulong flag, HashSet<Node> loads, HashSet<Node> stores,
        HashSet<Node> live, Dictionary<Node, HashSet<Node>> users)
    {
        var seen = new HashSet<Node>();
        var pending = new Stack<Node>(users.Keys.Where(node => live.Contains(node) &&
            node.Type == VT.I64 && InvariantInteger(node, out ulong address) && address == flag));
        while (pending.Count != 0)
        {
            Node address = pending.Pop();
            if (!seen.Add(address) || !users.TryGetValue(address, out HashSet<Node>? uses)) continue;
            foreach (Node user in uses)
            {
                if (!live.Contains(user)) continue;
                if (user.Op == Op.Load && loads.Contains(user) && user.In.Length == 1 &&
                    ReferenceEquals(Resolve(user.In[0]), address)) continue;
                if (user.Op == Op.Store && stores.Contains(user) && user.In.Length == 2 &&
                    ReferenceEquals(Resolve(user.In[0]), address) && !ReferenceEquals(Resolve(user.In[1]), address)) continue;
                if (user.IsEffect) return false;
                pending.Push(user);
            }
        }
        return true;
    }
}

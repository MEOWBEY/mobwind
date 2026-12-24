using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    // Register allocation carries a slot address through several loop phis. The address is still
    // one metadata slot, but a recursive proof which accepts only direct self inputs cannot see it.
    // Prove the closed value graph without substituting any address/phi or inventing a descriptor.
    private bool ProvenMetadataSlotAddress(Node address, out ulong slot)
    {
        // Preserve the existing scalar proof (including other pointer widths). The additional
        // cyclic case below is deliberately restricted to complete 64-bit metadata addresses.
        if (InvariantInteger(address, out slot) && IsMetadataSlot(slot) &&
            (program.Model.Image.PointerSize != 8 || (slot & 7) == 0 && program.Model.Image.IsMapped(slot, 8))) return true;
        slot = 0;
        if (program.Model.Image.PointerSize != 8) return false;
        HashSet<Block>? reachable = null;
        bool IsReachable(Block block) => (reachable ??= ReachableBlocks()).Contains(block);
        var seen = new HashSet<Node>();
        var grounded = new HashSet<Node>();
        var users = new Dictionary<Node, List<Node>>();
        var pending = new Stack<Node>();
        pending.Push(Resolve(address));
        bool hasSlot = false;
        while (pending.TryPop(out Node? node))
        {
            node = Resolve(node);
            if (!seen.Add(node)) continue;
            if (seen.Count > 512 || node.Dead || node.Type != VT.I64) return false;
            Node[] inputs;
            if (node.Op == Op.Phi)
            {
                if (node.Block is not { } block || !block.Phis.Contains(node) || node.In.Length == 0 ||
                    node.In.Length != block.Preds.Count || !_fn.Blocks.Contains(block) || !IsReachable(block) ||
                    block.Preds.Distinct().Count() != block.Preds.Count ||
                    block.Preds.Any(predecessor => !IsReachable(predecessor) || !predecessor.Succs.Contains(block))) return false;
                inputs = node.In;
            }
            else if (node.Op == Op.Select)
            {
                if (node.Aux != null || node.In.Length != 3 || node.In[0].Dead || node.In[0].Type != VT.I1 || node.Block is not { } block ||
                    !block.Nodes.Contains(node) || !_fn.Blocks.Contains(block)) return false;
                inputs = [node.In[1], node.In[2]];
            }
            else
            {
                // The existing constant/readonly-address proof handles literal arithmetic and exact
                // width conversions. Arithmetic through a cycle is not a slot-preserving operation.
                if (!InvariantInteger(node, out ulong incoming) || (incoming & 7) != 0 ||
                    !program.Model.Image.IsMapped(incoming, 8) || !IsMetadataSlot(incoming) ||
                    hasSlot && incoming != slot) return false;
                slot = incoming;
                hasSlot = true;
                grounded.Add(node);
                continue;
            }
            foreach (Node raw in inputs)
            {
                Node input = Resolve(raw);
                if (input.Type != VT.I64) return false;
                if (!users.TryGetValue(input, out List<Node>? uses)) users[input] = uses = [];
                uses.Add(node);
                pending.Push(input);
            }
        }
        if (!hasSlot) return false;
        // Every component must reach a real slot leaf. A different seeded branch cannot justify a
        // disconnected self/phi cycle, even when all of its currently visible constants agree.
        var ready = new Queue<Node>(grounded);
        while (ready.TryDequeue(out Node? node))
            if (users.TryGetValue(node, out List<Node>? uses))
                foreach (Node user in uses)
                    if (grounded.Add(user)) ready.Enqueue(user);
        return grounded.Count == seen.Count;
    }

    private bool OrdinaryMetadataSlotRead(Node load)
    {
        NativeImage image = program.Model.Image;
        if (image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 ||
            load.Op != Op.Load || load.Type != VT.I64 || load.In.Length != 1 ||
            !_fn.OwnsCodeAddress(load.Addr) ||
            (load.Addr & 3) != 0 || !image.TrySpan(load.Addr, 4, out _)) return false;
        // Full ordinary LDR X or offset LDP X, excluding acquire, atomic, writeback and LDNP.
        uint opcode = image.U32(load.Addr) & 0xFFC00000u;
        return opcode is 0xF9400000u or 0xA9400000u;
    }

    private bool MetadataSlotAddress(Node address, out ulong slot)
    {
        // Preserve the existing scalar proof (including other pointer widths). The additional
        // cyclic case below is deliberately restricted to complete 64-bit metadata addresses.
        if (InvariantInteger(address, out slot) && IsMetadataSlot(slot)) return true;
        slot = 0;
        if (program.Model.Image.PointerSize != 8) return false;
        var seen = new HashSet<Node>();
        var grounded = new HashSet<Node>();
        var users = new Dictionary<Node, List<Node>>();
        var pending = new Stack<Node>();
        pending.Push(Resolve(address));
        bool hasSlot = false;
        while (pending.TryPop(out Node? node))
        {
            node = Resolve(node);
            if (!seen.Add(node)) continue;
            if (seen.Count > 512 || node.Dead || node.Type != VT.I64) return false;
            Node[] inputs;
            if (node.Op == Op.Phi)
            {
                if (node.Block is not { } block || !block.Phis.Contains(node) || node.In.Length == 0 ||
                    node.In.Length != block.Preds.Count || !_fn.Blocks.Contains(block)) return false;
                inputs = node.In;
            }
            else if (node.Op == Op.Select)
            {
                if (node.In.Length != 3 || node.In[0].Type != VT.I1 || node.Block is not { } block ||
                    !block.Nodes.Contains(node) || !_fn.Blocks.Contains(block)) return false;
                inputs = [node.In[1], node.In[2]];
            }
            else
            {
                // The existing constant/readonly-address proof handles literal arithmetic and exact
                // width conversions. Arithmetic through a cycle is not a slot-preserving operation.
                if (!InvariantInteger(node, out ulong incoming) || (incoming & 7) != 0 ||
                    !program.Model.Image.IsMapped(incoming, 8) || !IsMetadataSlot(incoming) ||
                    hasSlot && incoming != slot) return false;
                slot = incoming;
                hasSlot = true;
                grounded.Add(node);
                continue;
            }
            foreach (Node raw in inputs)
            {
                Node input = Resolve(raw);
                if (input.Type != VT.I64) return false;
                if (!users.TryGetValue(input, out List<Node>? uses)) users[input] = uses = [];
                uses.Add(node);
                pending.Push(input);
            }
        }
        if (!hasSlot) return false;
        // Every component must reach a real slot leaf. A different seeded branch cannot justify a
        // disconnected self/phi cycle, even when all of its currently visible constants agree.
        var ready = new Queue<Node>(grounded);
        while (ready.TryDequeue(out Node? node))
            if (users.TryGetValue(node, out List<Node>? uses))
                foreach (Node user in uses)
                    if (grounded.Add(user)) ready.Enqueue(user);
        return grounded.Count == seen.Count;
    }
}

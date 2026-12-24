using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Passes;
using Rewind.Binary;
using Rewind.Metadata;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // A fully shared "Any" word is an object reference for reference T, but a pointer for value T.
    // IL2CPP obtains a uniform source address by testing Il2CppType::valuetype and selecting either
    // that word or the address of its private spill. Only this complete, read-only protocol is a ref T.
    // The incoming word itself deliberately keeps its existing meaning.
    private void PlanSharedAnyArguments()
    {
        if (!_abi.UsesFullySharedRuntime || _ptr != 8 || _m.Version < MetaVersion.V27_2 ||
            _m.Image.Arch != CpuArch.Arm64 || _m.Image.Format != ImageFormat.Elf || _cfg == null ||
            _fn.TryRegions.Count != 0 || _fn.Blocks.Any(b => b.Scope != -1)) return;
        var arguments = new Dictionary<Node, (TypeSig Type, HArg Argument)>();
        foreach (AbiParam parameter in _abi.Params)
        {
            if (parameter.Role != ParamRole.Argument || parameter.Pass != PassKind.Integer || parameter.Size != 0 ||
                parameter.Type is not GenericParamSig type || _fn.Regs.IsStackPosition(parameter.Position)) continue;
            int register = _fn.Regs.IntRegisterOf(parameter.Position);
            if (register < 0 || !_fn.Params.TryGetValue(_fn.Regs.IntArgs[register], out Node? input) ||
                !_sem.TryGetValue(input, out Sem? meaning) || meaning is not SVal { Expr: HArg argument }) continue;
            arguments[input] = (type, argument);
        }
        if (arguments.Count == 0) return;
        Node[] nodes = _fn.Blocks.SelectMany(b => b.Phis.Concat(b.Nodes)).Concat(_fn.Params.Values).Distinct().Where(n => !n.Dead).ToArray();
        // Geometry is independent of a storage type anchor. These regions lie below the complete
        // fixed frame; proving them here does not yet create a managed local or consume any copy.
        PlanInvokerDynamicRegions();
        foreach (Node select in nodes)
        {
            if (select.Op != Op.Select || select.Type != VT.I64 || select.In.Length != 3 ||
                select.In[0] is not { Op: Op.CmpLtS, In.Length: 2 } condition ||
                !condition.In[1].IsConstValue(0) ||
                !arguments.TryGetValue(select.In[1], out var parameter) ||
                StackOffsetOf(select.In[2], 0) is not int slot || slot >= 0 || slot > -_ptr ||
                condition.In[0] is not { Op: Op.Load, Type: VT.I32, In.Length: 1 } flags ||
                !SharedAnyOrdinaryRead(flags) ||
                !MetadataAddress(flags.In[0], out Node? klass, out long offset) ||
                offset != _p.Klass.ByvalArg + _ptr ||
                ResolveMetadata(klass!) is not SKlass descriptor || descriptor.Type.Key != parameter.Type.Key ||
                !OnlyLiveUser(flags, condition) || !OnlyLiveUser(condition, select) ||
                !_uses.TryGetValue(select, out List<Node>? uses) || uses.Count == 0) continue;
            bool copiesOnly = true;
            foreach (Node use in uses)
            {
                if (use.Dead) continue;
                if (BlockCopies.Of(use, _p.Helpers, tail: true) is not { IsCopy: true } copy ||
                    !ReferenceEquals(copy.Operand, select) || ReferenceEquals(copy.Destination, select) ||
                    RuntimeSizeOf(copy.Size)?.Key != parameter.Type.Key)
                { copiesOnly = false; break; }
            }
            if (!copiesOnly || !SharedAnyPrivateSpill(nodes, select, slot, select.In[1], out Node? spill)) continue;
            _sem[select] = new SRef(parameter.Argument, parameter.Type);
            // These two exact immutable metadata operations have no remaining numeric consumer.
            _sem[flags] = SJunk.Instance;
            _sem[condition] = SJunk.Instance;
            _spillStores.Add(spill!);
        }
    }

    private bool OnlyLiveUser(Node node, Node expected) =>
        _uses.TryGetValue(node, out List<Node>? users) && users.Any(u => !u.Dead) &&
        users.All(u => u.Dead || ReferenceEquals(u, expected));

    private bool SharedAnyOrdinaryRead(Node node) =>
        _fn.OwnsCodeAddress(node.Addr) &&
        (node.Addr & 3) == 0 && _m.Image.IsMapped(node.Addr, 4) &&
        (_m.Image.U32(node.Addr) & 0xFFC00000u) == 0xB9400000u; // ordinary LDR W

    private bool SharedAnyOrdinarySpill(Node node)
    {
        if (!_fn.OwnsCodeAddress(node.Addr) ||
            (node.Addr & 3) != 0 || !_m.Image.IsMapped(node.Addr, 4)) return false;
        uint word = _m.Image.U32(node.Addr);
        return (word & 0xFFC00000u) is 0xF9000000u or 0xA9000000u ||
               (word & 0xFFE00C00u) == 0xF8000000u; // STR/STP X or non-writeback STUR X
    }

    private bool SharedAnyPrivateSpill(Node[] nodes, Node select, int slot, Node input, out Node? spill)
    {
        spill = null;
        bool Overlaps(int at, int bytes) => bytes > 0 && (long)at < (long)slot + _ptr && (long)slot < (long)at + bytes;
        foreach (Node node in nodes)
        {
            if (node.Op is not (Op.Load or Op.Store) || node.In.Length == 0 ||
                StackOffsetOf(node.In[0], 0) is not int at) continue;
            int bytes = node.Op == Op.Load ? node.Type.Bytes() : node.In[1].Type.Bytes();
            if (!Overlaps(at, bytes)) continue;
            if (spill != null || node.Op != Op.Store || node.In.Length != 2 || at != slot || bytes != _ptr ||
                !ReferenceEquals(node.In[1], input) || !SharedAnyOrdinarySpill(node)) return false;
            spill = node;
        }
        if (spill == null || spill.Block == null || select.Block == null || _cfg == null ||
            !_cfg.IsReachable(spill.Block) || !_cfg.Dominates(spill.Block, select.Block) ||
            ReferenceEquals(spill.Block, select.Block) && _position[spill] >= _position[select]) return false;
        var protocols = new Dictionary<Node, InvokerProtocol>();
        foreach (Node call in nodes)
            if (!call.Dead && (MethodInfoInvoker(call) ?? RuntimeConstrainedInvoker(call)) is { } protocol)
                protocols[call] = protocol;
        // Follow every fixed-frame address, including bases below this word. A derived address,
        // stored pointer, phi or unknown call cannot silently become an alias to the parked value.
        foreach (Node address in nodes)
        {
            if (StackOffsetOf(address, 0) is not int at || !_uses.TryGetValue(address, out List<Node>? uses)) continue;
            foreach (Node use in uses)
            {
                if (use.Dead) continue;
                if (ReferenceEquals(use, select) && ReferenceEquals(select.In[2], address)) continue;
                if (use.Op is Op.Add or Op.Sub or Op.Or && StackOffsetOf(use, 0) != null) continue;
                if (_invokerRegions.ContainsKey(use) && use.Op == Op.Sub && ReferenceEquals(use.In[0], address))
                    continue; // independently proved monotonic region below the fixed frame
                if (use.Op == Op.Load && use.In.Length == 1 && ReferenceEquals(use.In[0], address))
                {
                    if (Overlaps(at, use.Type.Bytes())) return false;
                    continue;
                }
                if (use.Op == Op.Store && use.In.Length == 2 && ReferenceEquals(use.In[0], address) &&
                    !ReferenceEquals(use.In[1], address))
                {
                    if (Overlaps(at, use.In[1].Type.Bytes()) && !ReferenceEquals(use, spill)) return false;
                    continue;
                }
                if (use.Op is Op.Call or Op.TailCall)
                {
                    for (int index = 0; index < use.In.Length; index++)
                    {
                        if (!ReferenceEquals(use.In[index], address)) continue;
                        int reach = InvokerInputReach(use, index, protocols);
                        if (reach < 0 || Overlaps(at, reach)) return false;
                    }
                    continue;
                }
                return false;
            }
        }
        return true;
    }
}

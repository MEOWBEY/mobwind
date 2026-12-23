using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    private readonly Dictionary<Node, TypeSig> _interfaceDispatchTypes = [];

    // The native slow lookup carries the interface's own metadata pointer. Keep that declaration
    // before structural folding changes the scratch-register phis around its search. Neither the
    // receiver nor an interface slot is inferred from the static type of the object being called.
    private void RememberInterfaceDispatchTypes()
    {
        _interfaceDispatchTypes.Clear();
        foreach (Block block in _fn.Blocks)
        foreach (Node call in block.Nodes)
        {
            if (call.Dead || HelperOf(call) != HelperKind.InterfaceInvokeDataSlow ||
                IntArg(call, 1) is not { } metadata ||
                KnownDispatchInterface(metadata) is not { } type) continue;
            _interfaceDispatchTypes[call] = type;
        }
    }

    private TypeSig? DispatchInterface(Node call, Node metadata) =>
        _interfaceDispatchTypes.GetValueOrDefault(call) ?? KnownDispatchInterface(metadata);

    private TypeSig? KnownDispatchInterface(Node metadata) =>
        MetadataClassType(metadata, 0, []) is { Definition.IsInterface: true } type &&
        LoadedMetadataType(type, 0) ? type : null;

    // For generic virtual interface calls, IL2CPP loads MethodInfo->slot (ushort at +0x50 on V29+
    // ARM64) instead of embedding an immediate. Verify the unsigned halfword load and exact
    // metadata MethodDef slot before treating it as a constant slot number.
    private bool KnownInterfaceSlot(Node slot, out int slotNumber)
    {
        slot = Resolve(slot);
        if (slot.IsConst && slot.UImm <= ushort.MaxValue) { slotNumber = (int)slot.UImm; return true; }
        slotNumber = -1;
        if (program.Model.Version < Rewind.Metadata.MetaVersion.V29_0 ||
            program.Model.Image.Format != Rewind.Binary.ImageFormat.Elf ||
            program.Model.Image.Arch != Rewind.Binary.CpuArch.Arm64 ||
            program.Model.Image.PointerSize != 8) return false;
        Node load = slot;
        if (load is { Op: Op.ZExt, In.Length: 1, Type: VT.I32 or VT.I64 }) load = Resolve(load.In[0]);
        if (load is not { Op: Op.Load, In.Length: 1, Type: VT.I16 } || !OrdinaryTableRead(load) ||
            load.Addr == 0 || (load.Addr & 3) != 0 || !program.Model.Image.IsMapped(load.Addr, 4) ||
            (program.Model.Image.U32(load.Addr) & 0xFFC00000u) != 0x79400000u) return false;
        if (Resolve(load.In[0]) is not { Op: Op.Add, In.Length: 2 } addr ||
            !InvariantInteger(addr.In[1], out ulong offset) || offset != 9UL * 8UL + 8UL ||
            MethodMetadataOf(addr.In[0], 0, []) is not { Method: { HasSlot: true } method }) return false;
        slotNumber = method.Slot;
        return true;
    }
}

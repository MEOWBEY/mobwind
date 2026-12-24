using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private readonly HashSet<Node> _refinedTypeMetadataPhis = [];

    // At initial declaration the object loads on incoming paths have not been translated yet.
    // Revisit only exact, immutable class components after those reads have acquired their meaning.
    // No ordinary expression is evaluated here and no object/type is selected from one arm.
    private void RefineTypeMetadataPhis(Block block)
    {
        foreach (Node phi in block.Phis)
        {
            if (phi.Dead || !_phiVar.ContainsKey(phi)) continue;
            Sem? meaning = MergedMetadata(phi);
            if (meaning is not (SObjKlass or SDepth or SHierarchy or SHierarchyEntry or SInterfaceEntry or SVTable)) continue;
            _sem[phi] = meaning;
            _refinedTypeMetadataPhis.Add(phi);
        }
    }

    private bool OrdinaryMetadataDepthLoad(Node node)
    {
        NativeImage image = _m.Image;
        if (node.Op != Op.Load || node.In.Length != 1 || node.Type != VT.I8 ||
            image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 || _ptr != 8 ||
            !_fn.OwnsCodeAddress(node.Addr) ||
            (node.Addr & 3) != 0 || !image.TrySpan(node.Addr, 4, out _)) return false;
        // Il2CppClass.typeHierarchyDepth is uint8_t. Only an ordinary unsigned LDRB of
        // that exact metadata member supplies a depth; wider/atomic/signed reads do not.
        return (image.U32(node.Addr) & 0xFFC00000u) == 0x39400000u;
    }

    private static bool DepthWidthPreserved(Node node)
    {
        if (node.In.Length != 1 || !node.Type.IsInt() || !node.In[0].Type.IsInt()) return false;
        int from = node.In[0].Type.Bits(), to = node.Type.Bits();
        return from >= 8 && to >= 8 && (node.Op switch
        {
            Op.ZExt => to >= from,
            Op.SExt => to >= from && from > 8, // the byte's high bit is data, not a sign
            Op.Trunc => to <= from,
            _ => false,
        });
    }
}

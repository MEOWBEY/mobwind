using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private bool OrdinaryMetadataPointerLoad(Node node)
    {
        NativeImage image = _m.Image;
        if (node.In.Length != 1 || image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 ||
            _ptr != 8 || node.Type != VT.I64 || !_fn.OwnsCodeAddress(node.Addr) ||
            (node.Addr & 3) != 0 || !image.TrySpan(node.Addr, 4, out _))
            return false;
        // Ordinary LDR X or either full-width result of an offset-mode LDP X. Both pair results
        // remain independent IR reads; only the one proved to name metadata receives this meaning.
        // Exclude non-temporal, writeback and acquire/atomic forms: IR Load alone does not say which.
        uint opcode = image.U32(node.Addr) & 0xFFC00000u;
        return opcode is 0xF9400000u or 0xA9400000u;
    }

    private bool MetadataAddress(Node address, out Node? basis, out long offset)
    {
        basis = null; offset = 0;
        VT pointer = _ptr == 8 ? VT.I64 : VT.I32;
        var pending = new Stack<Node>();
        pending.Push(address);
        int budget = 64;
        while (pending.TryPop(out Node? part))
        {
            if (--budget < 0 || part.Type != pointer || part.Dead) return false;
            if (part.IsConst)
            {
                try { offset = checked(offset + IrBuilder.SImm(part)); }
                catch (OverflowException) { return false; }
            }
            else if (part.Op == Op.Add && part.In.Length == 2)
            {
                pending.Push(part.In[0]); pending.Push(part.In[1]);
            }
            else if (basis == null) basis = part;
            else return false;
        }
        return basis != null && offset >= 0;
    }

}

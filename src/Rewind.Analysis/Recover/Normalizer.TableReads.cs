using Rewind.Analysis.Arm64;
using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    private bool OrdinaryTableRead(Node load)
    {
        NativeImage image = program.Model.Image;
        if (image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 || load.In.Length != 1 ||
            !_fn.OwnsCodeAddress(load.Addr) ||
            (load.Addr & 3) != 0 || !image.TrySpan(load.Addr, 4, out _)) return false;
        A64Instruction instruction = A64Decoder.Decode(image.U32(load.Addr), load.Addr);
        return instruction.Op == A64Op.Ldr && !instruction.Vector &&
            instruction.Size == load.Type.Bytes() && instruction.Mode is A64Mode.Offset or A64Mode.RegOffset;
    }

}

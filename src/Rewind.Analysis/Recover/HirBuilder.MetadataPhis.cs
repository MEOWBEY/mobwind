using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    /// <summary>
    /// Class-initialization paths can reload one MethodInfo's class/context before joining. Those are the
    /// same metadata identity on both paths, not integer variables. Describe only known immutable metadata;
    /// do not call Eval/Peek here, which could cache an unknown call result before its block is translated.
    /// </summary>
    private Sem? MergedMetadata(Node phi) => MetadataPhiJoin.Resolve(phi, _ptr, MetadataProjection);

    private Sem? ResolveMetadata(Node node) => MetadataPhiJoin.Resolve(node, _ptr, MetadataProjection, allowNonPhi: true);

    private Sem? MetadataProjection(Node node, Func<Node, Sem?> resolve)
    {
        // ARM64 loads need their native opcode even when translation already assigned
        // a descriptor: acquire/writeback reads cannot become ordinary metadata here.
        if (node.Op == Op.Load && _m.Image.Arch == Rewind.Binary.CpuArch.Arm64 &&
            !OrdinaryMetadataPointerLoad(node)) return null;
        if (_sem.TryGetValue(node, out Sem? bound) && MetadataPhiJoin.Known(bound)) return bound;
        if (node.Op == Op.SlotValue)
        {
            Sem slot = SlotSem(node);
            return MetadataPhiJoin.Known(slot) ? slot : null;
        }
        if (node.Op != Op.Load || node.In.Length != 1 || node.Type.Bytes() != _ptr) return null;
        if (!MetadataAddress(node.In[0], out Node? address, out long offset) || offset % _ptr != 0) return null;
        switch (resolve(address!))
        {
            case SKlass { Type: GenericInstSig { Definition: { } generic } instance } when offset == _p.Klass.RgctxData &&
                instance.Arguments.Length == generic.GenericParameters.Length:
                return new SRgctx(_m.RgctxOf(generic.Assembly.ImageName, generic.Token), instance.Arguments, []);
            case SMethod method:
            {
                bool twoPointers = _m.Version >= Rewind.Metadata.MetaVersion.V29_0;
                if (offset == 0 || twoPointers && offset == _ptr)
                    return new SMethodCode(method.Method, method.Inst);
                int klassAt = (twoPointers ? 4 : 3) * _ptr;
                TypeSig[] classes = method.Inst?.ClassArguments ?? [];
                if (offset == klassAt && classes.Length == method.Method.DeclaringType.GenericParameters.Length)
                    return new SKlass(classes.Length != 0 ? _m.Sigs.GenericInst(method.Method.DeclaringType, classes) : method.Method.DeclaringType.Sig);
                if (offset == klassAt + 3 * _ptr && method.Inst is { MethodArguments.Length: > 0 } instance &&
                    classes.Length == method.Method.DeclaringType.GenericParameters.Length &&
                    instance.MethodArguments.Length == method.Method.GenericParameters.Length)
                    return new SRgctx(_m.RgctxOf(method.Method.DeclaringType.Assembly.ImageName, method.Method.Token), instance.ClassArguments, instance.MethodArguments);
                return null;
            }
            case SRgctx context when offset / _ptr < context.Items.Count:
            {
                Sem value = RgctxValue(context, (int)(offset / _ptr));
                return MetadataPhiJoin.Known(value) ? value : null;
            }
            default:
                return null;
        }
    }
}

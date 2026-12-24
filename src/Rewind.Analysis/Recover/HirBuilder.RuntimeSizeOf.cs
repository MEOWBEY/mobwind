using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Binary;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    /// <summary>
    /// il2cpp_codegen_sizeof reads the initialized class's uint32 stack_slot_size: the unboxed value size,
    /// or one pointer for a reference type. Keep sizeof(T) symbolic, including a method's own parameters.
    /// This recognizes the metadata read only; it does not remove class initialization or type lookup calls.
    /// </summary>
    private SVal? RuntimeStackSize(Node node, AddressParts address, TypeSig type) =>
        RuntimeTypeSizeRead(node, address, type, _p.Klass.StackSlotSize);

    private SVal? RuntimeTypeSizeRead(Node node, AddressParts address, TypeSig type, int metadataOffset)
    {
        VT pointer = _ptr == 8 ? VT.I64 : VT.I32;
        if (_ptr is not (4 or 8) || metadataOffset < 0 || node.Dead || node.Op != Op.Load || node.Type != VT.I32 ||
            node.In.Length != 1 || address.Base == null || address.Index != null || address.Scale < 0 ||
            address.Offset != metadataOffset || !RuntimeSizeType(type))
            return null;
        // The IR does not distinguish acquire/atomic loads. Only an ordinary ARM64 LDR W or LDRSW
        // may lose its metadata location here. Both read these same 32 bits; LDRSW's separate SExt
        // remains in the IR and emits conv.i8, preserving signed int32 interpretation of the size bits.
        // Barriers and initialization calls remain independent IR.
        NativeImage image = _m.Image;
        if (image.Format != ImageFormat.Elf || image.Arch != CpuArch.Arm64 ||
            !_fn.OwnsCodeAddress(node.Addr) ||
            (node.Addr & 3) != 0 || !image.TrySpan(node.Addr, 4, out _) ||
            (image.U32(node.Addr) & 0xFFC00000u) is not (0xB9400000u or 0xB9800000u))
            return null;
        long offset = 0;
        int bases = 0, budget = 64;
        bool Exact(Node part)
        {
            if (--budget < 0 || part.Dead || part.Type != pointer) return false;
            if (ReferenceEquals(part, address.Base)) return ++bases == 1;
            if (part.IsConst)
            {
                try { offset = checked(offset + IrBuilder.SImm(part)); }
                catch (OverflowException) { return false; }
                return true;
            }
            return part.Op == Op.Add && part.In.Length == 2 && Exact(part.In[0]) && Exact(part.In[1]);
        }
        if (!Exact(node.In[0]) || bases != 1 || offset != address.Offset) return null;
        return new SVal(new HTypeExpr(HTypeOp.SizeOf, type, null) { Type = _uint });
    }

    private bool RuntimeSizeType(TypeSig type, int depth = 0)
    {
        if (depth > 32 || !Nameable(type)) return false;
        return type switch
        {
            PrimitiveSig p => p.Element is Il2CppTypeEnum.Boolean or Il2CppTypeEnum.Char or
                Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 or Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 or
                Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 or
                Il2CppTypeEnum.R4 or Il2CppTypeEnum.R8 or Il2CppTypeEnum.I or Il2CppTypeEnum.U or
                Il2CppTypeEnum.String or Il2CppTypeEnum.Object,
            TypeDefSig d => d.Definition.GenericParameters.Length == 0,
            GenericInstSig g => g.Arguments.Length == g.Definition.GenericParameters.Length &&
                g.Arguments.All(a => RuntimeSizeType(a, depth + 1)),
            GenericParamSig p => Array.IndexOf(_method.DeclaringType.GenericParameters, p.Parameter) >= 0 ||
                Array.IndexOf(_method.GenericParameters, p.Parameter) >= 0,
            SzArraySig a => RuntimeSizeType(a.ElementType, depth + 1),
            ArraySig a => a.Rank > 0 && RuntimeSizeType(a.ElementType, depth + 1),
            _ => false,
        };
    }
}

using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

/// <summary>
/// The sign of a complete little-endian struct register is the sign of the signed integral field
/// ending at that register's top byte. This recognizes only a signed less-than-zero observation,
/// not a conversion of the struct to a number or an ordering of arbitrary aggregate values.
/// </summary>
internal static class ScalarSignView
{
    private static int IntegralBytes(TypeSig type) => type is PrimitiveSig p ? p.Element switch
    {
        Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 => 1,
        Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 => 2,
        Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 => 4,
        Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 => 8,
        _ => 0,
    } : 0;

    internal static HExpr? Compare(Op op, VT register, Node zero, HExpr value, TypeLayout layout, SigFactory sigs)
    {
        if (op != Op.CmpLtS || register is not (VT.I32 or VT.I64) ||
            zero.Dead || zero.Op != Op.Const || zero.Type != register || zero.Imm != 0 ||
            zero.Aux != null || zero.In.Length != 0 || value is not HLocal local || local.Variable.AddressTaken ||
            local.Variable.Type is not TypeDefSig { Definition: { IsValueType: true, IsEnum: false } definition } type ||
            type.ContainsGenericParameter || value.Type != null && value.Type.Key != type.Key ||
            !layout.Known || layout.Size != register.Bytes() || layout.DataSize != layout.Size ||
            layout.Fields.Length < 2) return null;
        // Validate every interval before adding offsets, including malformed/overflowing layouts.
        // Overlays are rejected so a top field cannot conceal a different native representation.
        foreach (FieldSlot slot in layout.Fields)
            if (slot.Size <= 0 || slot.Size > layout.Size || slot.Offset < 0 || slot.Offset > layout.Size - slot.Size ||
                slot.Field.IsStatic || !ReferenceEquals(slot.Field.DeclaringType, definition) ||
                slot.Field.Type.Key != slot.Type.Key || IntegralBytes(slot.Type) != slot.Size) return null;
        for (int i = 0; i < layout.Fields.Length; i++)
            for (int j = i + 1; j < layout.Fields.Length; j++)
                if (layout.Fields[i].Offset < layout.Fields[j].Offset + layout.Fields[j].Size &&
                    layout.Fields[j].Offset < layout.Fields[i].Offset + layout.Fields[i].Size) return null;
        FieldSlot[] tops = layout.Fields.Where(slot => slot.Offset + slot.Size == layout.Size &&
            slot.Type is PrimitiveSig { Element: Il2CppTypeEnum.I1 or Il2CppTypeEnum.I2 or Il2CppTypeEnum.I4 or Il2CppTypeEnum.I8 } &&
            (slot.Field.Attrs & FieldDef.AccessMask) == 6).ToArray();
        if (tops.Length != 1) return null;
        FieldSlot top = tops[0];
        var field = new HField
        {
            Object = new HLocal(local.Variable) { Type = type }, Field = top.Field,
            DeclaringType = type, Type = top.Type,
        };
        return new HCompare(HCompareOp.Lt, field, new HConst(0, top.Type))
        {
            Type = sigs.Primitive(Il2CppTypeEnum.Boolean),
        };
    }

    private static int ScalarBytes(TypeSig type)
    {
        if (type.Definition is { IsEnum: true, EnumUnderlyingType: { } underlying }) type = underlying;
        return type is PrimitiveSig p ? p.Element switch
        {
            Il2CppTypeEnum.Boolean or Il2CppTypeEnum.I1 or Il2CppTypeEnum.U1 => 1,
            Il2CppTypeEnum.Char or Il2CppTypeEnum.I2 or Il2CppTypeEnum.U2 => 2,
            Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 => 4,
            Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8 => 8,
            _ => 0,
        } : 0;
    }

    /// <summary>
    /// On a little-endian complete struct of size 2..8 whose highest field starts at byte k &gt; 0
    /// and covers the remaining bytes with no overlap, comparing the packed register against
    /// (1 &lt;&lt; 8k) - 1 or (1 &lt;&lt; 8k) tests exactly whether that top field is zero or nonzero.
    /// </summary>
    internal static HExpr? CompareHighFieldThreshold(
        Op op, Node leftNode, Node rightNode, HExpr? leftValue, HExpr? rightValue,
        Func<TypeSig, TypeLayout> layouts, SigFactory sigs, Func<FieldDef, MethodDef?> getterOf)
    {
        if (op is not (Op.CmpLtU or Op.CmpLeU)) return null;
        bool constLeft;
        Node constNode, structNode;
        HExpr? structValue;
        if (leftNode is { Dead: false, Op: Op.Const, Aux: null, In.Length: 0 })
        {
            constLeft = true;
            constNode = leftNode;
            structNode = rightNode;
            structValue = rightValue;
        }
        else if (rightNode is { Dead: false, Op: Op.Const, Aux: null, In.Length: 0 })
        {
            constLeft = false;
            constNode = rightNode;
            structNode = leftNode;
            structValue = leftValue;
        }
        else return null;

        if (structNode.Type is not (VT.I32 or VT.I64) || constNode.Type != structNode.Type)
            return null;

        TypeSig? type = structValue switch
        {
            HLocal local => local.Variable.Type,
            HField { Object: HArg or HLocal or null } field => field.Type,
            _ => null,
        };
        if (type == null || structValue!.Type != null && structValue.Type.Key != type.Key)
            return null;

        bool isNullableBool = type is GenericInstSig
        {
            Definition: { Namespace: "System", Name: "Nullable`1", IsValueType: true },
            Arguments: [PrimitiveSig { Element: Il2CppTypeEnum.Boolean }],
        };
        if (!isNullableBool && (type is not TypeDefSig { Definition: { IsValueType: true, IsEnum: false } } || type.ContainsGenericParameter))
            return null;
        if (type.Definition is not { IsValueType: true, IsEnum: false } definition)
            return null;

        TypeLayout layout = layouts(type);
        if (!layout.Known || layout.Size is < 2 or > 8 || layout.Size > structNode.Type.Bytes() ||
            layout.DataSize != layout.Size || layout.Fields.Length < 2)
            return null;

        foreach (FieldSlot slot in layout.Fields)
            if (slot.Size <= 0 || slot.Size > layout.Size || slot.Offset < 0 || slot.Offset > layout.Size - slot.Size ||
                slot.Field.IsStatic || !ReferenceEquals(slot.Field.DeclaringType, definition) ||
                (!isNullableBool && slot.Field.Type.Key != slot.Type.Key) || ScalarBytes(slot.Type) != slot.Size) return null;
        for (int i = 0; i < layout.Fields.Length; i++)
            for (int j = i + 1; j < layout.Fields.Length; j++)
                if (layout.Fields[i].Offset < layout.Fields[j].Offset + layout.Fields[j].Size &&
                    layout.Fields[j].Offset < layout.Fields[i].Offset + layout.Fields[i].Size) return null;

        FieldSlot[] tops = layout.Fields.Where(slot => slot.Offset > 0 && slot.Offset + slot.Size == layout.Size).ToArray();
        if (tops.Length != 1) return null;
        FieldSlot top = tops[0];
        if (layout.Fields.Any(slot => !ReferenceEquals(slot.Field, top.Field) && slot.Offset + slot.Size > top.Offset))
            return null;

        ulong mask = (1UL << (top.Offset * 8)) - 1;
        ulong threshold = structNode.Type == VT.I32 ? (uint)constNode.UImm : constNode.UImm;
        bool wantNonZero;
        if (constLeft && op == Op.CmpLtU && threshold == mask) wantNonZero = true;        // mask <u s
        else if (constLeft && op == Op.CmpLeU && threshold == mask + 1) wantNonZero = true; // mask+1 <=u s
        else if (!constLeft && op == Op.CmpLeU && threshold == mask) wantNonZero = false;   // s <=u mask
        else if (!constLeft && op == Op.CmpLtU && threshold == mask + 1) wantNonZero = false; // s <u mask+1
        else return null;

        HExpr receiver = structValue is HLocal loc
            ? new HLocal(loc.Variable) { Type = type }
            : structValue;
        TypeSig boolType = sigs.Primitive(Il2CppTypeEnum.Boolean);
        HExpr read;
        if (isNullableBool)
        {
            if (top.Offset != 1 || top.Size != 1 || top.Type is not PrimitiveSig { Element: Il2CppTypeEnum.Boolean })
                return null;
            MethodDef? getOrDefault = definition.Methods.FirstOrDefault(m =>
                m.Name == "GetValueOrDefault" && !m.IsStatic && !m.IsVirtual && !m.IsAbstract &&
                m.Parameters.Length == 0 && m.GenericParameters.Length == 0 &&
                (m.Flags & MethodDef.AccessMask) == 6);
            if (getOrDefault == null) return null;
            read = new HCall { Method = getOrDefault, DeclaringType = type, This = receiver, Arguments = [], Type = boolType };
            return wantNonZero ? read : new HUnary(HUnaryOp.LogicalNot, read) { Type = boolType };
        }
        if ((top.Field.Attrs & FieldDef.AccessMask) == 6)
        {
            read = new HField { Object = receiver, Field = top.Field, DeclaringType = type, Type = top.Type };
        }
        else if (getterOf(top.Field) is { IsStatic: false, IsVirtual: false, IsAbstract: false, Parameters.Length: 0, GenericParameters.Length: 0 } getter &&
                 (getter.Flags & MethodDef.AccessMask) == 6 &&
                 ReferenceEquals(getter.DeclaringType, definition) &&
                 getter.ReturnType.Key == top.Type.Key)
        {
            read = new HCall { Method = getter, DeclaringType = type, This = receiver, Arguments = [], Type = top.Type };
        }
        else return null;

        if (top.Type is PrimitiveSig { Element: Il2CppTypeEnum.Boolean })
            return wantNonZero ? read : new HUnary(HUnaryOp.LogicalNot, read) { Type = boolType };
        return new HCompare(wantNonZero ? HCompareOp.Ne : HCompareOp.Eq, read, new HConst(top.Size == 8 ? 0L : 0, top.Type))
        {
            Type = boolType,
        };
    }
}

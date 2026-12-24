using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    /// <summary>
    /// Lowers a call to a proved ARM64 shared-generic instance field-value getter
    /// (<see cref="Arm64GenericFieldGetterShape"/>) by resolving its closed <c>MethodInfo</c>
    /// RGCTX slots to the exact field read on the caller's typed receiver.
    /// </summary>
    private bool TryEmitArm64GenericFieldGetter(Node call, Arm64GenericFieldGetter getter, bool tail)
    {
        if (tail && getter.Return == Arm64GenericFieldReturn.IndirectBuffer) return false;
        if (IntAt(call, 0) is not { } rawReceiver || IntAt(call, 1) is not { } rawMethod) return false;

        // Resolve MethodInfo* -> exact closed MethodInst.
        MethodInst? specific = ResolveClosedMethodInst(rawMethod);
        if (specific == null) return false;
        TypeDef declaring = specific.Method.DeclaringType;
        if (declaring.GenericParameters.Length == 0 ||
            specific.ClassArguments.Length != declaring.GenericParameters.Length ||
            specific.ClassArguments.Any(t => t.ContainsGenericParameter) ||
            specific.MethodArguments.Any(t => t.ContainsGenericParameter))
            return false;

        IReadOnlyList<RgctxItem> rgctx = _m.RgctxOf(declaring.Assembly.ImageName, declaring.Token);
        if (getter.SizeRgctxSlot < 0 || getter.SizeRgctxSlot >= rgctx.Count ||
            getter.OwnerRgctxSlot < 0 || getter.OwnerRgctxSlot >= rgctx.Count)
            return false;

        RgctxItem sizeItem = rgctx[getter.SizeRgctxSlot];
        RgctxItem ownerItem = rgctx[getter.OwnerRgctxSlot];
        if (sizeItem.Kind is not (RgctxKind.Class or RgctxKind.Type) || sizeItem.Type == null ||
            ownerItem.Kind != RgctxKind.Class || ownerItem.Type == null)
            return false;

        TypeSig sizeType = _m.Sigs.Substitute(sizeItem.Type, specific.ClassArguments, specific.MethodArguments);
        TypeSig ownerType = _m.Sigs.Substitute(ownerItem.Type, specific.ClassArguments, specific.MethodArguments);
        if (Open(sizeType) || Open(ownerType) || !Nameable(ownerType) || ownerType.Definition is not { } ownerDef)
            return false;
        if (getter.FieldIndex < 0 || getter.FieldIndex >= ownerDef.Fields.Length) return false;

        FieldDef fieldDef = ownerDef.Fields[getter.FieldIndex];
        if (fieldDef.IsStatic || fieldDef.IsLiteral || !ReferenceEquals(fieldDef.DeclaringType, ownerDef))
            return false;

        TypeSig fieldType = _m.Sigs.Substitute(fieldDef.Type, (ownerType as GenericInstSig)?.Arguments ?? [], []);
        if (Open(fieldType) || !Nameable(fieldType) || fieldType.Key != sizeType.Key) return false;

        // Verify the helper's return register layout matches the resolved field type size.
        var sizeLayout = _p.Layouts.SizeOf(fieldType);
        if (!sizeLayout.Known || sizeLayout.Size <= 0) return false;
        bool isFloat = fieldType is PrimitiveSig { Element: Il2CppTypeEnum.R4 or Il2CppTypeEnum.R8 };
        bool compatibleReturn = getter.Return switch
        {
            Arm64GenericFieldReturn.Byte => sizeLayout.Size == 1 && !isFloat,
            Arm64GenericFieldReturn.UInt16 => sizeLayout.Size == 2 && !isFloat,
            Arm64GenericFieldReturn.Int32 => sizeLayout.Size == 4 && !isFloat,
            Arm64GenericFieldReturn.Int64 => sizeLayout.Size == 8 && !isFloat,
            Arm64GenericFieldReturn.Float32 => sizeLayout.Size == 4 && isFloat,
            Arm64GenericFieldReturn.IndirectBuffer => true,
            _ => false,
        };
        if (!compatibleReturn) return false;

        // Resolve the caller's receiver storage and verify/refine its type to ownerType.
        HExpr? receiver = null;
        Sem recvSem = Peek(rawReceiver);
        if (ownerType.IsValueType)
        {
            if (recvSem is SRef sref && sref.Type.Key == ownerType.Key)
                receiver = sref.Location;
            else if (recvSem is SFrame frame)
            {
                if (_frameTypes.TryGetValue(frame.Offset, out TypeSig? known) && known.Key == ownerType.Key &&
                    FramePlace(frame.Offset, -1) is PLocation loc && loc.Type.Key == ownerType.Key)
                    receiver = loc.Location;
                else if (!_frameTypes.ContainsKey(frame.Offset))
                {
                    _frameTypes[frame.Offset] = ownerType;
                    RefinedFrameTypes[frame.Offset] = ownerType;
                    FrameTypesRefined = true;
                    return true;
                }
            }
        }
        else
        {
            if (recvSem is SVal sval && sval.Type?.Key == ownerType.Key)
                receiver = sval.Expr;
            else if (recvSem is SNewObject fresh && fresh.Type.Key == ownerType.Key)
                receiver = new HLocal(fresh.Variable) { Type = fresh.Type };
        }
        if (receiver == null) return false;

        var fieldExpr = new HField
        {
            Object = receiver,
            Field = fieldDef,
            DeclaringType = ownerType,
            Type = fieldType,
        };

        if (getter.Return == Arm64GenericFieldReturn.IndirectBuffer)
        {
            if (IntAt(call, 8) is not { } bufNode ||
                Peek(bufNode) is not (SFrame or SRef)) return false;
            if (Peek(bufNode) is SRef dstRef && dstRef.Type.Key == fieldType.Key)
            {
                Emit(new HAssign(dstRef.Location, fieldExpr), call.Addr);
                return true;
            }
            if (Peek(bufNode) is SFrame dstFrame && FramePlace(dstFrame.Offset, sizeLayout.Size) is PLocation dstLoc &&
                dstLoc.Type.Key == fieldType.Key)
            {
                Emit(new HAssign(dstLoc.Location, fieldExpr), call.Addr);
                return true;
            }
            return false;
        }

        if (tail)
        {
            Emit(new HReturn(fieldExpr), call.Addr);
            return true;
        }

        var projs = Projections(call);
        if (projs.TryGetValue(CallResult.IntReturn, out Node? intRes) && IsUsed(intRes))
            _sem[intRes] = new SVal(fieldExpr);
        if (getter.Return == Arm64GenericFieldReturn.Float32 &&
            projs.TryGetValue(CallResult.FloatLane0, out Node? fltRes) && IsUsed(fltRes))
            _sem[fltRes] = new SVal(fieldExpr);
        return true;
    }

    private MethodInst? ResolveClosedMethodInst(Node node)
    {
        if (node.Op == Op.SlotValue && _m.ResolveUsageSlot((ulong)node.Imm) is { Kind: UsageKind.MethodRef, MethodInst: { } sv })
            return sv;
        if (node.Op == Op.Load && node.In.Length == 1 && node.In[0].IsConst &&
            _m.ResolveUsageSlot(node.In[0].UImm) is { Kind: UsageKind.MethodRef, MethodInst: { } ld })
            return ld;
        if (Peek(node) is SMethod { Inst: { } inst }) return inst;
        return null;
    }
}

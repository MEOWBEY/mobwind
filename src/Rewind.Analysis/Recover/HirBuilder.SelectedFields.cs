using System.Runtime.CompilerServices;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;
using Rewind.Runtime;

[assembly: InternalsVisibleTo("SelectedObjectFieldSmoke")]

namespace Rewind.Analysis.Recover;

/// <summary>
/// A native conditional move can choose unrelated objects whose fields occupy the
/// same bytes. Keep each field attached to its own managed receiver; the selected
/// reference itself has no single class through which that access is valid.
/// </summary>
internal static class SelectedObjectFields
{
    internal static bool TryAddress(Node load, IReadOnlyDictionary<Node, List<Node>> uses,
        out Node choice, out int offset)
    {
        choice = null!;
        offset = 0;
        if (load.Op != Op.Load || load.In.Length != 1 || load.Block is not { Scope: -1 } block) return false;
        Node current = load.In[0], consumer = load;
        long displacement = 0;
        for (int depth = 0; depth < 8; depth++)
        {
            if (current.Dead || current.Type != VT.I64 || !ReferenceEquals(current.Block, block) ||
                !uses.TryGetValue(current, out List<Node>? readers) || readers.Count != 1 ||
                !ReferenceEquals(readers[0], consumer)) return false;
            if (current.Op == Op.Select)
            {
                if (current.In.Length != 3 || current.In[0].Type != VT.I1 ||
                    current.In[1].Type != VT.I64 || current.In[2].Type != VT.I64 ||
                    displacement is < 16 or > int.MaxValue) return false;
                int start = block.Nodes.IndexOf(current), end = block.Nodes.IndexOf(load);
                if (start < 0 || end <= start) return false;
                // Recreate the choice at its read only when no intervening operation
                // can observe state or change the operands' meaning.
                for (int i = start + 1; i < end; i++)
                    if (!block.Nodes[i].Dead && block.Nodes[i].IsEffect) return false;
                choice = current;
                offset = (int)displacement;
                return true;
            }
            Node next;
            long step;
            if (current.Op == Op.Add && current.In.Length == 2 && current.In[1].IsConst)
                (next, step) = (current.In[0], IrBuilder.SImm(current.In[1]));
            else if (current.Op == Op.Add && current.In.Length == 2 && current.In[0].IsConst)
                (next, step) = (current.In[1], IrBuilder.SImm(current.In[0]));
            else if (current.Op == Op.Sub && current.In.Length == 2 && current.In[1].IsConst)
            {
                if (IrBuilder.SImm(current.In[1]) == long.MinValue) return false;
                (next, step) = (current.In[0], -IrBuilder.SImm(current.In[1]));
            }
            else return false;
            try { displacement = checked(displacement + step); }
            catch (OverflowException) { return false; }
            consumer = current;
            current = next;
        }
        return false;
    }

    internal static bool StableReceiver(HExpr value) =>
        value is HArg || value is HLocal { Variable.AddressTaken: false } local &&
        local.Variable.Type.Key == local.Type?.Key;

    internal static HSelect? TryRead(HExpr condition, HExpr whenTrue, HExpr whenFalse,
        int offset, int size, Func<TypeSig, TypeLayout> layoutOf)
    {
        if (condition.Type is not PrimitiveSig { Element: Il2CppTypeEnum.Boolean } ||
            !StableReceiver(whenTrue) || !StableReceiver(whenFalse) ||
            whenTrue.Type is not TypeDefSig { Definition: { IsValueType: false, IsInterface: false, GenericParameters.Length: 0 } } firstType ||
            whenFalse.Type is not TypeDefSig { Definition: { IsValueType: false, IsInterface: false, GenericParameters.Length: 0 } } secondType ||
            firstType.Key == secondType.Key || size is not (1 or 2 or 4 or 8) || offset < 16) return null;

        HField? Field(HExpr receiver, TypeDefSig owner)
        {
            TypeLayout layout = layoutOf(owner);
            if (!layout.Known) return null;
            FieldSlot[] touching = layout.Fields.Where(f =>
                (long)f.Offset < (long)offset + size && (long)offset < (long)f.Offset + f.Size).ToArray();
            if (touching.Length != 1) return null;
            FieldSlot slot = touching[0];
            if (slot.Offset != offset || slot.Size != size || slot.Field.IsStatic ||
                slot.Field.Offset != offset || !ReferenceEquals(slot.Field.DeclaringType, owner.Definition) ||
                slot.Type.Key != slot.Field.Type.Key || slot.Type.ContainsGenericParameter) return null;
            // A single native load is a whole scalar or reference, never an
            // inferred struct, raw pointer, open generic, or overlapping union.
            bool wholeScalar = slot.Type is PrimitiveSig primitive &&
                primitive.Element is not (Il2CppTypeEnum.Void or Il2CppTypeEnum.TypedByRef) &&
                primitive.SizeOf(8) == size;
            bool wholeReference = slot.Type is TypeDefSig { Definition: { IsValueType: false, GenericParameters.Length: 0 } } && size == 8;
            if (!wholeScalar && !wholeReference) return null;
            return new HField { Object = receiver, Field = slot.Field, DeclaringType = owner, Type = slot.Type };
        }

        HField? first = Field(whenTrue, firstType), second = Field(whenFalse, secondType);
        if (first == null || second == null || first.Type!.Key != second.Type!.Key) return null;
        // HSelect evaluates only its selected arm. In particular, no speculative
        // read of a null receiver is introduced.
        return new HSelect(condition, first, second) { Type = first.Type };
    }
}

public sealed partial class HirBuilder
{
    private static readonly bool NoSelectedObjectFields =
        Environment.GetEnvironmentVariable("REWIND_NO_SELECTED_OBJECT_FIELDS") != null;

    private Place? SelectedObjectFieldLoad(Node load)
    {
        if (NoSelectedObjectFields || _m.Image.Arch != Rewind.Binary.CpuArch.Arm64 || _ptr != 8 ||
            !SelectedObjectFields.TryAddress(load, _uses, out Node choice, out int offset) ||
            _materialize.Contains(choice)) return null;
        // Do not move, duplicate, or conditionally suppress the evaluation of
        // either native operand. Only arguments or already captured SSA locals
        // may become the receiver of a conditional field read.
        if (Eval(choice.In[1]) is not SVal first || !SelectedObjectFields.StableReceiver(first.Expr) ||
            Eval(choice.In[2]) is not SVal second || !SelectedObjectFields.StableReceiver(second.Expr)) return null;
        HSelect? selected = SelectedObjectFields.TryRead(Condition(choice.In[0]), first.Expr, second.Expr,
            offset, load.Type.Bytes(), _p.Layouts.Of);
        return selected == null ? null : new PChosenValue(selected);
    }

    private static readonly bool NoSelectedLiteralLoads =
        Environment.GetEnvironmentVariable("REWIND_NO_SELECTED_LITERAL_LOADS") != null;

    // A native conditional select (Op.Select / csel) OR a single-use Op.Phi merging branches can pick
    // between a managed string storage address (field/local/element) and a read-only StringLiteral
    // metadata usage slot before dereferencing the chosen address with a single load. Evaluating the
    // choice as a typed pointer mixes ByRef<string> with an integer slot address (causing invalid
    // `ref *(string*)<addr>` C# and Clang C++ `uintptr_t -> String_t*` compile errors in IL2CPP).
    // Instead, turn the dereferenced choice into a managed HSelect (or HPhi) of the string values.
    private Place? SelectedLiteralAddressLoad(Node load)
    {
        if (NoSelectedLiteralLoads || _ptr != 8 || load.Op != Op.Load || load.Type != VT.I64 ||
            load.In.Length != 1 || load.Dead || load.Block is not { } block) return null;
        Node choice = load.In[0];
        if (choice.Dead || choice.Type != VT.I64 || _materialize.Contains(choice) ||
            !_uses.TryGetValue(choice, out List<Node>? users) ||
            !users.All(u => u.Dead || ReferenceEquals(u, load))) return null;

        HExpr? ResolveArm(Node arm, out bool isLiteral)
        {
            isLiteral = false;
            Node cur = arm;
            while (cur.Op is Op.ZExt or Op.SExt && cur.In.Length == 1) cur = cur.In[0];
            if (cur.IsConst && cur.UImm != 0 &&
                _m.ResolveUsageSlot(cur.UImm) is { Kind: UsageKind.StringLiteral } usage)
            {
                isLiteral = true;
                return new HConst(usage.String ?? "", _string);
            }
            if (ResolveMemoryPlace(arm, _ptr, load) is PLocation { Location: { } loc, Type: { } locType } &&
                (locType.Key == _string.Key || locType is PrimitiveSig { Element: Il2CppTypeEnum.Object }))
                return loc;
            return null;
        }

        // Case 1: Op.Select (csel) in the same block.
        if (choice.Op == Op.Select && choice.In.Length == 3 &&
            ReferenceEquals(choice.Block, block) && choice.In[0].Type == VT.I1)
        {
            int start = block.Nodes.IndexOf(choice), end = block.Nodes.IndexOf(load);
            if (start < 0 || end <= start) return null;
            for (int i = start + 1; i < end; i++)
                if (!block.Nodes[i].Dead && block.Nodes[i].IsEffect) return null;

            if (ResolveArm(choice.In[1], out bool firstLit) is not { Type: { } firstType } first ||
                ResolveArm(choice.In[2], out bool secondLit) is not { Type: { } secondType } second ||
                (!firstLit && !secondLit)) return null;
            TypeSig resultType = firstType.Key == secondType.Key ? firstType
                : firstType is PrimitiveSig { Element: Il2CppTypeEnum.Object } ? firstType : secondType;
            return new PChosenValue(new HSelect(Condition(choice.In[0]), first, second) { Type = resultType });
        }

        // Case 2: Op.Phi merging 2+ incoming string storage addresses / StringLiteral usage slots.
        if (choice.Op == Op.Phi && choice.In.Length >= 2 && ReferenceEquals(choice.Block, block))
        {
            int end = block.Nodes.IndexOf(load);
            if (end < 0) return null;
            for (int i = 0; i < end; i++)
                if (!block.Nodes[i].Dead && block.Nodes[i].IsEffect) return null;

            var arms = new List<(Block Pred, HExpr Expr)>(choice.In.Length);
            bool anyLiteral = false;
            TypeSig? resultType = null;
            for (int i = 0; i < choice.In.Length; i++)
            {
                if (i >= block.Preds.Count) return null;
                if (ResolveArm(choice.In[i], out bool isLit) is not { Type: { } armType } armExpr) return null;
                if (isLit) anyLiteral = true;
                if (resultType == null) resultType = armType;
                else if (resultType.Key != armType.Key)
                    resultType = resultType is PrimitiveSig { Element: Il2CppTypeEnum.Object } ? resultType : armType;
                arms.Add((block.Preds[i], armExpr));
            }
            if (!anyLiteral || resultType == null) return null;
            // Only replace when every non-literal arm is a local/field/arg (safe at predecessor exit).
            var phiVar = _h.NewLocal(resultType, "strPhi");
            var phiLocal = new HLocal(phiVar) { Type = resultType };
            foreach (var (pred, expr) in arms)
            {
                if (!_hblock.TryGetValue(pred, out var hpred)) return null;
                var assign = new HAssign(phiLocal, expr);
                int idx = hpred.Statements.Count;
                if (idx > 0 && hpred.Statements[idx - 1] is HJump or HBranch or HSwitch or HReturn or HThrow)
                    hpred.Statements.Insert(idx - 1, assign);
                else
                    hpred.Statements.Add(assign);
            }
            return new PChosenValue(phiLocal);
        }

        return null;
    }
}

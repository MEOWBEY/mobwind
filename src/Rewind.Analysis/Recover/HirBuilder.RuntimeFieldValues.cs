using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Binary;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // This exact template writes an int value, not a pointer to a payload. The current helper
    // catalog conservatively captures x3 as well; the full C++ signature has only three arguments.
    // Keep that distinction local to this proved specialization. In particular, a four-argument
    // helper kind or a matching field size alone cannot turn a buffer or aggregate into a value.
    private bool TryEmitRuntimeFieldIntValue(Node call, HelperInfo helper, HField field)
    {
        const string intWriter =
            "_Z40il2cpp_codegen_write_instance_field_dataIiEvPvP9FieldInfoNSt6__ndk111common_typeIJT_EE4typeE";
        if (_ptr != 8 || _m.Image.Arch != CpuArch.Arm64 || _m.Image.Format != ImageFormat.Elf ||
            helper.Kind != HelperKind.WriteInstanceFieldData || helper.Name != intWriter ||
            helper.IntArgs is not (3 or 4) || helper.FloatArgs != 0 || helper.IsDouble ||
            helper.NoReturn || helper.ReturnsValue || helper.BufferFirst ||
            call.Dead || call.Op is not (Op.Call or Op.TailCall) || call.Type != VT.None ||
            call.Block is not { } block || !_fn.Blocks.Contains(block) || !block.Nodes.Contains(call) ||
            !_fn.OwnsCodeAddress(call.Addr) ||
            call.Aux is not CallInfo { Indirect: false, Intrinsic: null, NoReturn: false } info ||
            _p.Helpers.At(info.Target) != helper ||
            info.Slots.Count != call.In.Length || info.Slots.Count != helper.IntArgs ||
            !RuntimeFieldWriteTarget(field) ||
            field.Type is not PrimitiveSig { Element: Il2CppTypeEnum.I4 } type ||
            _p.Layouts.SizeOf(type) is not { Known: true, Size: 4 } ||
            field.Object?.Type?.Key != (field.DeclaringType ?? field.Field.DeclaringType.Sig).Key ||
            _uses.TryGetValue(call, out List<Node>? direct) && direct.Any(n => !n.Dead && n.Op != Op.Proj) ||
            Projections(call).Values.Any(n => !n.Dead && IsUsed(n)))
            return false;
        if (call.Op == Op.TailCall &&
            (!_abi.Known || _abi.Return != ReturnKind.Void || !_abi.ReturnType.IsVoid ||
             _abi.ReturnBuffer != null || !_method.ReturnType.IsVoid ||
             _fn.TryRegions.Count != 0 || block.Scope != -1 || block.Succs.Count != 0 ||
             !ReferenceEquals(block.Terminator, call) ||
             !ReferenceEquals(block.Nodes.LastOrDefault(n => !n.Dead), call)))
            return false;

        var inputs = new Node?[helper.IntArgs];
        for (int i = 0; i < info.Slots.Count; i++)
        {
            ArgSlot slot = info.Slots[i];
            if (call.In[i].Dead || slot.Kind != ArgSlotKind.IntReg || slot.Index < 0 || slot.Index >= inputs.Length ||
                inputs[slot.Index] != null) return false;
            inputs[slot.Index] = call.In[i];
        }
        if (inputs.Any(n => n == null) || inputs[0]!.Type != VT.I64 || inputs[1]!.Type != VT.I64 ||
            inputs[2] is not { Type: VT.I32 or VT.I64 } value ||
            inputs.Length == 4 && inputs[3]!.Type != VT.I64)
            return false;

        // Obtain the value without supplying the wanted field type. An address, reference,
        // floating payload, opaque expression or untyped register cannot acquire integer meaning
        // just because this writer expects one. Value() below retains the ordinary capture and
        // effect ordering, including a value computed before a null receiver's field store.
        if (Peek(value) is not SVal { Type: PrimitiveSig scalar } preview ||
            scalar.Element is not (Il2CppTypeEnum.I4 or Il2CppTypeEnum.U4 or
                Il2CppTypeEnum.I8 or Il2CppTypeEnum.U8))
            return false;
        bool unresolved = false;
        FinallyFolding.Visit(preview.Expr, expression => unresolved |= expression is HOpaque);
        FinallyFolding.Visit(field.Object, expression => unresolved |= expression is HOpaque);
        if (unresolved) return false;

        // The original size assertion succeeds for this exact I4 field. The original helper still
        // invokes its native write barrier after the store; the target managed runtime supplies GC
        // field semantics for this proven I4 field. The assignment retains the field-store null
        // behavior. No native node or extra capture is deleted here, and no aggregate/reference
        // overload shares this proof.
        HExpr bits = Value(value);
        Emit(new HAssign(field, ValueFromBits(bits, type, 4)), call.Addr);
        return true;
    }
}

using Rewind.Analysis.Abi;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private bool TryEmitArm64InterfaceInvoker(Node call, ulong target, bool tail)
    {
        if (NoInvokerShapes || _fn.Regs.SharedPositions ||
            _p.Arm64InterfaceInvokerAt(target) is not { } invoker ||
            call.Aux is not CallInfo { Indirect: false, Intrinsic: null } info ||
            info.Slots.Count != call.In.Length ||
            IntAt(call, 0) is not { IsConst: true } slot || slot.UImm > ushort.MaxValue ||
            IntAt(call, 1) is not { } metadata || IntAt(call, 2) is not { } receiver ||
            EvalKlass(metadata) is not { Definition.IsInterface: true } iface) return false;
        MethodDef[] methods = iface.Definition!.Methods.Where(method => method.HasSlot &&
            method.Slot == (int)slot.UImm && !method.IsStatic && method.GenericParameters.Length == 0).Take(2).ToArray();
        if (methods is not [var method]) return false;
        TypeSig[] arguments = iface is GenericInstSig generic ? generic.Arguments : [];
        if (arguments.Length != method.DeclaringType.GenericParameters.Length) return false;
        MethodAbi abi = _p.Abi.For(method, arguments, []);
        if (!abi.Known || abi.UsesFullySharedRuntime ||
            (invoker.HasReturnBuffer
                ? abi.Return != ReturnKind.Buffer || abi.ReturnBuffer is not { Position: 8 }
                : abi.Return == ReturnKind.Buffer || abi.ReturnBuffer != null) ||
            abi.This is not { Position: 0 } ||
            abi.Params.Count(parameter => parameter.Role == ParamRole.MethodInfo) != 1 ||
            abi.Params.Single(parameter => parameter.Role == ParamRole.MethodInfo).Position != invoker.IntegerArguments + 1)
            return false;
        var expected = new HashSet<ArgSlot>();
        for (int index = 0; index <= invoker.IntegerArguments + 1; index++)
            expected.Add(new(ArgSlotKind.IntReg, index));
        if (invoker.HasReturnBuffer) expected.Add(new(ArgSlotKind.IntReg, 8));
        for (int index = 0; index < invoker.SingleArguments; index++)
            expected.Add(new(ArgSlotKind.FloatReg, index * 4));
        for (int index = 0; index < invoker.DoubleArguments; index++)
            expected.Add(new(ArgSlotKind.FloatReg, index * 8));
        // Whole ABI equality excludes stack parameters, mismatched FP lanes, unexpected x8, and extra GP/HFA words.
        if (!expected.SetEquals(ProgramAnalysis.SlotsFrom(abi, _fn.Regs).Slots!)) return false;
        if (invoker.Int32Mask != 0)
        {
            for (int k = 0; k < invoker.IntegerArguments; k++)
            {
                if ((invoker.Int32Mask & (1u << k)) == 0) continue;
                AbiParam? param = abi.Params.FirstOrDefault(p => p.Position == k + 1 && p.Pass == PassKind.Integer && p.Count == 1);
                if (param?.Type == null || IsReference(param.Type) || param.Type is PointerSig ||
                    _p.Layouts.SizeOf(param.Type) is not { Known: true, Size: > 0 and <= 4 }) return false;
            }
        }
        for (int index = 0; index < invoker.IntegerArguments + 3; index++)
            if (info.Slots.Count(present => present == new ArgSlot(ArgSlotKind.IntReg, index)) != 1) return false;
        if (invoker.HasReturnBuffer && info.Slots.Count(present => present == new ArgSlot(ArgSlotKind.IntReg, 8)) != 1)
            return false;
        for (int index = 0; index < invoker.SingleArguments; index++)
            if (info.Slots.Count(present => present == new ArgSlot(ArgSlotKind.FloatReg, index * 4)) != 1) return false;
        for (int index = 0; index < invoker.DoubleArguments; index++)
            if (info.Slots.Count(present => present == new ArgSlot(ArgSlotKind.FloatReg, index * 8)) != 1) return false;

        // The adapter obtains the target descriptor itself. A value captured in the caller's x6
        // is not that descriptor and cannot change the exact interface's generic arguments.
        BuildCall(call, method, arguments, [], isVirtual: true, tail, null, skipFirst: false,
            receiverOverride: receiver, shift: 2, callerMethodInfo: false);
        return true;
    }
}

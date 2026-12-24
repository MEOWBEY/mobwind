using Rewind.Analysis.Abi;
using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // A raw registered body and a MethodInfo.methodPointer wrapper have different signatures under
    // full sharing. Only the actual direct entry below supplies native ABI evidence. An RGCTX spec,
    // an own descriptor, or a placeholder's nominal layout cannot supply that evidence by itself.
    private static bool NativeSharingArgument(TypeSig type, int depth = 0)
    {
        if (depth > 32 || FullySharedAbi.IsPlaceholder(type)) return true;
        return type switch
        {
            GenericInstSig generic => generic.Arguments.Any(argument => NativeSharingArgument(argument, depth + 1)),
            PointerSig pointer => NativeSharingArgument(pointer.ElementType, depth + 1),
            ByRefSig reference => NativeSharingArgument(reference.ElementType, depth + 1),
            SzArraySig array => NativeSharingArgument(array.ElementType, depth + 1),
            ArraySig array => NativeSharingArgument(array.ElementType, depth + 1),
            _ => false,
        };
    }

    private MethodAbi? DirectStorageAbi(Node call, MethodDef method, MethodInst? instance)
    {
        if (call.Aux is not CallInfo { Indirect: false, Intrinsic: null } direct) return null;
        MethodInst? body = instance?.BodyInstantiation ?? instance;
        if (body != null ? body.Address != direct.Target : method.Address != direct.Target) return null;
        TypeSig[] classes = instance?.ClassArguments ?? [], methods = instance?.MethodArguments ?? [];
        bool Counts(TypeSig[] ofClass, TypeSig[] ofMethod) =>
            ofClass.Length == method.DeclaringType.GenericParameters.Length &&
            ofMethod.Length == method.GenericParameters.Length;
        if (!Counts(classes, methods)) return null;
        MethodAbi abi = _p.Abi.ForBody(method, classes, methods, body);
        if (!abi.Known) return null;

        // The physical hidden slot belongs to this registered body. A matching immutable descriptor
        // can name its logical arguments without changing the body's indirect parameters/sret slots.
        bool descriptorTold = false;
        AbiParam? hidden = abi.Params.SingleOrDefault(parameter => parameter.Role == ParamRole.MethodInfo);
        if (hidden != null && IntAt(call, hidden.Position) is { } descriptor &&
            ResolveMetadata(descriptor) is SMethod named && ReferenceEquals(named.Method, method))
        {
            TypeSig[] exactClasses = named.Inst?.ClassArguments ?? [], exactMethods = named.Inst?.MethodArguments ?? [];
            if (!Counts(exactClasses, exactMethods) || exactClasses.Any(Open) || exactMethods.Any(Open)) return null;
            classes = exactClasses; methods = exactMethods; descriptorTold = true;
        }
        if (!method.IsStatic && abi.This is { } receiver && IntAt(call, receiver.Position) is { } pointer &&
            ProvenMemoryType(pointer) is { } receiverType &&
            DeclaringArguments(receiverType, method.DeclaringType) is { } receiverClasses)
        {
            if (descriptorTold && !SameArguments(classes, receiverClasses)) return null;
            classes = receiverClasses;
        }
        if (!Counts(classes, methods) || classes.Any(Open) || methods.Any(Open) ||
            classes.Any(type => !Nameable(type) || NativeSharingArgument(type)) ||
            methods.Any(type => !Nameable(type) || NativeSharingArgument(type))) return null;
        MethodAbi logical = _p.Abi.ForBody(method, classes, methods, body);
        // A descriptor can refine the managed type, not relocate the raw body's parameters. This
        // also prevents a reference-shared registration from silently borrowing a value-type ABI.
        if (!logical.Known || logical.Return != abi.Return || logical.ReturnSize != abi.ReturnSize ||
            logical.ReturnCount != abi.ReturnCount || logical.ReturnIsDouble != abi.ReturnIsDouble ||
            logical.UsesFullySharedReturnBuffer != abi.UsesFullySharedReturnBuffer || logical.Params.Count != abi.Params.Count ||
            !logical.Params.Zip(abi.Params).All(pair =>
                pair.First.Role == pair.Second.Role && pair.First.ArgumentIndex == pair.Second.ArgumentIndex &&
                pair.First.Position == pair.Second.Position && pair.First.Pass == pair.Second.Pass &&
                pair.First.Size == pair.Second.Size && pair.First.Count == pair.Second.Count &&
                pair.First.IsDouble == pair.Second.IsDouble)) return null;
        return logical;

        static bool SameArguments(TypeSig[] first, TypeSig[] second) => first.Length == second.Length &&
            first.Zip(second).All(pair => pair.First.Key == pair.Second.Key);
    }

    /// <summary>
    /// Storage contracts shared by every registered candidate at the actual native call target.
    /// This is a pure query: no Eval/Peek, call selection, generated local, or inferred frame type.
    /// </summary>
    private void AnchorDirectManagedFrameUses(Node call, Action<Node?, TypeSig?> anchor)
    {
        if (call.Aux is not CallInfo { Indirect: false, Intrinsic: null } direct) return;
        var signatures = new List<MethodAbi>();
        if (_m.MethodsByAddress.TryGetValue(direct.Target, out List<MethodDef>? definitions))
            foreach (MethodDef method in definitions)
            {
                if (signatures.Count >= 64 || DirectStorageAbi(call, method, null) is not { } abi) return;
                signatures.Add(abi);
            }
        if (_m.InstsByAddress.TryGetValue(direct.Target, out List<MethodInst>? instances))
            foreach (MethodInst instance in instances)
            {
                if (signatures.Count >= 64 || DirectStorageAbi(call, instance.Method, instance) is not { } abi) return;
                signatures.Add(abi);
            }
        if (signatures.Count == 0) return;
        TypeSig? Storage(AbiParam parameter) => parameter.Role switch
        {
            ParamRole.ReturnBuffer => parameter.Type,
            ParamRole.This when parameter.Type?.IsValueType == true => parameter.Type,
            ParamRole.Argument when parameter.Pass == PassKind.Indirect => parameter.Type,
            ParamRole.Argument when parameter.Type is ByRefSig byRef => byRef.ElementType,
            _ => null,
        };
        foreach (AbiParam parameter in signatures[0].Params)
        {
            TypeSig? held = Storage(parameter);
            if (held == null || Open(held) || !Nameable(held) || NativeSharingArgument(held) || FullySharedAbi.RuntimeSized(_m, held)) continue;
            bool common = true;
            foreach (MethodAbi signature in signatures.Skip(1))
            {
                AbiParam? same = signature.Params.SingleOrDefault(other => other.Position == parameter.Position &&
                    other.Role == parameter.Role && other.ArgumentIndex == parameter.ArgumentIndex);
                if (same == null || Storage(same)?.Key != held.Key) { common = false; break; }
            }
            if (common) anchor(IntAt(call, parameter.Position), held);
        }
    }
}

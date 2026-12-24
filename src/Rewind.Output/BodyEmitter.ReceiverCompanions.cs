using Mono.Cecil;
using Rewind.Analysis.Arm64;
using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Output;

public sealed partial class BodyEmitter
{
    private readonly Dictionary<MethodDef, HMethod> _recoveredReceiverBodies = [];
    private readonly Dictionary<MethodDef, MethodDefinition> _receiverCompanions = [];
    private readonly Dictionary<TypeDefinition, TypeDefinition> _receiverCompanionTypes = [];
    private readonly Dictionary<TypeDefinition, TypeDefinition> _privateReceiverCompanionTypes = [];
    private CallingConvention? _receiverCompanionAbi;
    private Func<MethodDef, HMethod?>? _recoverOriginalBody;

    /// <summary>Resolve an original body on demand without retaining the full recovery batch.</summary>
    public void RegisterRecoveredBodyProvider(Func<MethodDef, HMethod?> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (_recoverOriginalBody != null) throw new InvalidDataException("Original body provider registered twice");
        _recoverOriginalBody = provider;
    }


    /// <summary>Register the batch's recovered original bodies before emission; this performs no recovery.</summary>
    public void RegisterRecoveredBody(MethodDef method, HMethod body)
    {
        if (!ReferenceEquals(body.Method, method)) throw new InvalidDataException("Recovered companion body method identity differs");
        if (_recoveredReceiverBodies.TryGetValue(method, out HMethod? existing) && !ReferenceEquals(existing, body))
            throw new InvalidDataException("Recovered companion body registered twice with different identities");
        _recoveredReceiverBodies[method] = body;
    }

    private HMethod? OriginalRecoveredBody(MethodDef method)
    {
        if (!_recoveredReceiverBodies.TryGetValue(method, out HMethod? body))
            body = _recoverOriginalBody?.Invoke(method);
        if (body != null && !ReferenceEquals(body.Method, method))
            throw new InvalidDataException("Original body provider returned a different method: " + method.FullName);
        return body;
    }

    private MethodReference ReceiverCompanion(MethodDef method, ModuleDefinition from, bool transitiveOriginalReceiverProof = false)
    {
        if (_receiverCompanions.TryGetValue(method, out MethodDefinition? known)) return from.ImportReference(known);
        if (method.IsStatic || method.IsConstructor || method.IsVirtual || method.IsAbstract || method.IsGenericDefinition ||
            method.DeclaringType.IsGenericDefinition || _model.Image is not ElfImage image || image.Arch != CpuArch.Arm64)
            throw new CannotEmit("receiver-elided call requires an original ARM64 nonvirtual instance body: " + method.FullName);
        HMethod? body = OriginalRecoveredBody(method);
        if (body == null || !ReferenceEquals(body.Method, method))
            throw new CannotEmit("receiver-elided call requires the independently recovered original nonvirtual body: " + method.FullName);
        bool bodyHasGaps = body.Problems.Count != 0;
        var ranges = image.FunctionTable.Where(r => r.Start == method.Address).ToArray();
        _receiverCompanionAbi ??= CallingConvention.Of(_model, new LayoutCalculator(_model));
        if (ranges.Length != 1 || ranges[0].Chained)
            throw new CannotEmit("original receiver function range is not unique and unchained: " + method.FullName);
        // The static copy of a ReceiverIndependent HIR call must use the same
        // bounded direct-callee proof that created that exact original flag.
        // ElidedNativeReceiver repeats the analysis entry proof, including bounded
        // child calls whose native entries physically overwrite incoming x0.
        bool receiverUnused = transitiveOriginalReceiverProof
            ? _originalArgumentAnalysis is { } analysis &&
                Arm64DirectReceiverProof.IsUnused(analysis, ranges[0].Start, ranges[0].End, allowArglessThrow: true)
            : _originalArgumentAnalysis is { } originalAnalysis &&
                Arm64ReceiverProof.IsUnusedThroughCalls(originalAnalysis.Context, ranges[0].Start, ranges[0].End,
                    originalAnalysis.RangeOf,
                    arglessThrow: target => Arm64ReceiverProof.IsArgumentlessThrow(originalAnalysis.Helpers, target),
                    allowVoidReturn: Arm64DirectReceiverProof.NonGeneralReturn(_receiverCompanionAbi.For(method, [], [])));
        if (!receiverUnused)
            throw new CannotEmit("original receiver independence proof failed: " + method.FullName);
        MethodDefinition original = _emitter[method];
        TypeDefinition owner = original.DeclaringType;
        bool needsPrivateHolder = HasLessAccessibleType(original.ReturnType) ||
            original.Parameters.Any(p => HasLessAccessibleType(p.ParameterType));
        var holderMap = needsPrivateHolder ? _privateReceiverCompanionTypes : _receiverCompanionTypes;
        if (!holderMap.TryGetValue(owner, out TypeDefinition? holder))
        {
            string name = needsPrivateHolder ? "RewindNativePrivateReceiverCompanions" : "RewindNativeReceiverCompanions";
            if (owner.NestedTypes.Any(t => t.Name == name)) throw new CannotEmit("receiver companion type name collision");
            TypeDef objectType = _model.FindType("System.Object") ?? throw new CannotEmit("receiver companion requires original System.Object");
            // A new nested utility type avoids triggering an unrelated outer
            // type initializer. Its body can still access the original private
            // members. No original field, method or type contract is changed.
            // Methods exposing a private nested type live in a NestedPrivate holder
            // so C# accessibility matches the enclosing owner (no CS0050/CS0051).
            TypeAttributes holderAccess = needsPrivateHolder ? TypeAttributes.NestedPrivate : TypeAttributes.NestedAssembly;
            holder = new TypeDefinition("", name,
                holderAccess | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                _emitter.Import(owner.Module, objectType));
            owner.NestedTypes.Add(holder);
            holderMap.Add(owner, holder);
        }
        string methodName = "Invoke_" + method.Token.ToString("X8");
        if (holder.Methods.Any(m => m.Name == methodName)) throw new CannotEmit("receiver companion method name collision");
        var companion = new MethodDefinition(methodName, MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            _emitter.Import(owner.Module, method.ReturnType));
        foreach (ParameterDefinition parameter in original.Parameters)
            companion.Parameters.Add(new ParameterDefinition(parameter.Name,
                parameter.Attributes & (ParameterAttributes.In | ParameterAttributes.Out), parameter.ParameterType));
        holder.Methods.Add(companion);
        // Reserve before writing so proven recursive calls retain their cycle.
        _receiverCompanions.Add(method, companion);
        try
        {
            string? error = EmitTo(method, body, companion);
            if (error != null) throw new CannotEmit("receiver-elided original body cannot be emitted: " + method.FullName + ": " + error);
            if (!bodyHasGaps && companion.Body.Instructions.Any(i => i.Operand is MethodReference called && called.DeclaringType.Name == "__Rewind"))
                throw new CannotEmit("receiver-elided original body still contains a recovery marker: " + method.FullName);
            return from.ImportReference(companion);
        }
        catch
        {
            holder.Methods.Remove(companion);
            _receiverCompanions.Remove(method);
            throw;
        }
    }

    private static bool HasLessAccessibleType(TypeReference type)
    {
        if (type is TypeSpecification spec && spec is not GenericInstanceType)
            return HasLessAccessibleType(spec.ElementType);
        if (type is GenericInstanceType gi)
            return HasLessAccessibleType(gi.ElementType) || gi.GenericArguments.Any(HasLessAccessibleType);
        try
        {
            TypeDefinition? def = type.Resolve();
            if (def is { IsNested: true } && (def.IsNestedPrivate || def.IsNestedFamily || def.IsNestedFamilyAndAssembly))
                return true;
        }
        catch { }
        return false;
    }
}

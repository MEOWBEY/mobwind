using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Binary;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // Nomination alone never enters this map. The complete dependency has already been proved,
    // and the pipeline also checks the final builder actually selected this exact declaration.
    internal Dictionary<Node, (ulong Target, MethodDef Method)> ProvenCopyCalls { get; } = [];
    internal Dictionary<Node, (ulong Target, MethodInst Instance)> ProvenInstantiatedCopyCalls { get; } = [];
    internal Dictionary<Node, (TypeSig[] Classes, TypeSig[] Methods)> ChosenCallGenericArguments { get; } = [];

    // A receiver, the lexical caller and already typed arguments can nominate declarations;
    // none identifies a target. Every survivor must match the complete registered body, with
    // initialization/null-check gates and all ambiguous matches rejected by the same proof.
    private CallTarget? NominalBodyCopy(Node call, ulong address)
    {
        bool permitted = (_p.OwnTranslation && _p.Translations == 1 && !_p.CheckingCopies) ||
            _p.VerifyingCopyDependencies;
        if (_m.Image.Arch != CpuArch.Arm64 || !permitted || _p.NamedVerifier == null) return null;
        ulong size = _p.SizeBound(address);
        if (size is 0 or > 32768) return null;
        // Reuse any unique unconditional complete-body proof already established elsewhere in the
        // program (O(1) cross-function propagation; still verified for input/initializer safety).
        if (!_p.VerifyingCopyDependencies && _p.TryGetUnconditionalCopy(address, out MethodDef? knownCopy) &&
            CompleteBodyIdentity.Eligible(knownCopy, initializersEstablished: false))
        {
            MethodAbi knownAbi = _p.Abi.For(knownCopy, [], []);
            if (knownAbi.Known && !knownAbi.UsesFullySharedRuntime &&
                (knownCopy.IsStatic || knownAbi.This is { Position: 0 }) &&
                CopyInputsPresent(call, knownAbi) &&
                CopyInitializersEstablished(call, knownCopy, out _))
            {
                ProvenCopyCalls[call] = (address, knownCopy);
                _h.Notes.Add($"call target 0x{address:X} has the complete ordered body of {knownCopy.FullName}");
                return new CallTarget { Methods = [knownCopy] };
            }
        }
        var receiverTypes = new HashSet<TypeDef>();
        var staticOwners = new HashSet<TypeDef>();
        bool Chain(TypeDef? first, HashSet<TypeDef> into)
        {
            var seen = new HashSet<TypeDef>();
            for (TypeDef? type = first; type != null; type = type.BaseType?.Definition)
            {
                if (!seen.Add(type) || seen.Count > 16 || type.GenericParameters.Length != 0) return false;
                into.Add(type);
            }
            return true;
        }
        TypeDef? firstParamExtension = null;
        if (IntAt(call, 0) is { } first)
        {
            TypeSig? receiver = Peek(first) switch
            {
                SVal { Type: { } type } when IsReference(type) => type,
                SRef { Type: { IsValueType: true } type } => type,
                SVal { Type: ByRefSig { ElementType: { IsValueType: true } type } } => type,
                // Only an already established whole frame object nominates an owner. Do not
                // create a local, vote from this unknown call, or infer a struct from its bytes.
                SFrame frame when _frameTypes.TryGetValue(frame.Offset, out TypeSig? held) &&
                    held.IsValueType && !FrameConflicts.Contains(frame.Offset) &&
                    _p.Layouts.Of(held) is { Known: true, Size: > 0 } => held,
                _ => null,
            };
            if (receiver is { ContainsGenericParameter: false, Definition: { } declaration } &&
                declaration.GenericParameters.Length == 0 && !Chain(declaration, receiverTypes)) return null;
            // Remember the exact first-argument type so we can nominate *only* matching static
            // extension-style methods (not every unrelated method on those static classes).
            if (receiver is { ContainsGenericParameter: false, Definition: { IsInterface: true, GenericParameters.Length: 0 } extParam })
                firstParamExtension = extParam;
            // A static helper declared on a container can take ref container.field. Its first
            // argument names the field's type (possibly a closed generic), not that declaration.
            // The exact managed storage supplies another owner to nominate; it supplies no alias.
            if (Peek(first) is SRef { Location: HField field } &&
                (field.DeclaringType ?? field.Field.DeclaringType.Sig) is
                    { ContainsGenericParameter: false, Definition: { GenericParameters.Length: 0 } container } &&
                !Chain(container, staticOwners)) return null;
        }
        staticOwners.UnionWith(receiverTypes);
        // A copied static helper has no receiver. In particular its first argument can be another
        // class or the first word of a struct: looking only at r0's instance methods loses it entirely.
        var lexical = new HashSet<TypeDef>();
        for (TypeDef? type = _method.DeclaringType; type != null; type = type.DeclaringType)
        {
            if (!lexical.Add(type) || lexical.Count > 8) return null;
            if (type.GenericParameters.Length == 0 && !Chain(type, staticOwners)) return null;
        }
        foreach (TypeDef initialized in CopyInitializedOwners(call))
            if (!Chain(initialized, staticOwners) || staticOwners.Count > 32) return null;
        for (int position = 0; position < _fn.Regs.IntArgs.Length; position++)
        {
            if (IntAt(call, position) is not { } input) continue;
            TypeSig? type = Peek(input) switch { SVal value => value.Type, SRef reference => reference.Type, _ => null };
            if (type is ByRefSig referenceType) type = referenceType.ElementType;
            if (type is PointerSig pointer) type = pointer.ElementType;
            if (type is PrimitiveSig || type is not { ContainsGenericParameter: false, Definition: { } definition } ||
                definition.GenericParameters.Length != 0) continue;
            if (!Chain(definition, staticOwners) || staticOwners.Count > 32) return null;
        }

        var candidates = new Dictionary<MethodDef, Node[]>();
        // Nominate direct first-argument extension matches and receiver methods BEFORE unrelated
        // static owners (e.g. System.Type from arg1) so budget is spent on the closest matches first.
        if (firstParamExtension != null)
        {
            foreach (MethodDef method in _p.StaticMethodsForFirstParam(firstParamExtension))
            {
                if (candidates.ContainsKey(method) || !CompleteBodyIdentity.Eligible(method, initializersEstablished: true)) continue;
                ulong listed = _p.SizeBound(method.Address);
                if (listed is 0 or > 32768 || size > 2 * listed + 32 || listed > 2 * size + 32) continue;
                MethodAbi abi = _p.Abi.For(method, [], []);
                if (!abi.Known || abi.UsesFullySharedRuntime || !CopyInputsPresent(call, abi)) continue;
                if (!CopyInitializersEstablished(call, method, out Node[] boundaries)) continue;
                candidates.Add(method, boundaries);
                if (candidates.Count > 256) return null;
            }
        }
        // When a value-type field address lost its static type (e.g. `&this.__t__builder` inside
        // an async state-machine catch handler collapsed to untyped or to the enclosing struct `this`),
        // nominate non-generic, non-primitive value-type instance fields of the declaring type;
        // complete ordered body identity still decides every candidate.
        if (receiverTypes.Count == 0 ||
            (receiverTypes.Count == 1 && receiverTypes.Contains(_method.DeclaringType) && _method.DeclaringType.IsValueType))
        {
            var fieldStructs = _method.DeclaringType.Fields
                .Where(f => !f.IsStatic && f.Type is { IsValueType: true, ContainsGenericParameter: false } and not PrimitiveSig &&
                    f.Type.Definition is { IsEnum: false, GenericParameters.Length: 0 })
                .Select(f => f.Type.Definition!)
                .Distinct()
                .Take(16);
            foreach (TypeDef fieldStruct in fieldStructs)
                receiverTypes.Add(fieldStruct);
        }
        // An outlined vector library function can receive only FP registers, so neither r0 nor
        // the caller's lexical owner names its declaration. A library owner is only a nomination:
        // the complete body proof below, including initialization and ambiguity, still decides.
        TypeDef? floatingOwner = FloatingAggregateCopyOwner(call);
        IEnumerable<TypeDef> owners = receiverTypes.Concat(staticOwners);
        if (floatingOwner != null) owners = owners.Append(floatingOwner);
        foreach (TypeDef owner in owners.Distinct())
        foreach (MethodDef method in owner.Methods)
        {
            if (candidates.ContainsKey(method)) continue;
            bool floatingCandidate = ReferenceEquals(owner, floatingOwner) && !staticOwners.Contains(owner);
            if (!(method.IsStatic ? staticOwners.Contains(owner) || floatingCandidate : receiverTypes.Contains(owner)) ||
                !CompleteBodyIdentity.Eligible(method, initializersEstablished: true)) continue;
            ulong listed = _p.SizeBound(method.Address);
            // The verifier has the same absolute bound. A cheap necessary size condition avoids
            // scheduling whole-body questions for large unrelated methods in a nominated owner.
            if (listed is 0 or > 32768 || size > 2 * listed + 32 || listed > 2 * size + 32) continue;
            MethodAbi abi = _p.Abi.For(method, [], []);
            if (!abi.Known || abi.UsesFullySharedRuntime ||
                floatingCandidate && !FloatingAggregateCopyContract(call, abi) ||
                (!method.IsStatic && abi.This is not { Position: 0 }) || !CopyInputsPresent(call, abi)) continue;
            if (!CopyInitializersEstablished(call, method, out Node[] boundaries)) continue;
            candidates.Add(method, boundaries);
            // Never accept from a truncated set: another eligible declaration may be ambiguous.
            if (candidates.Count > 256) return null;
        }
        bool receiverObserved = CopyReceiverObserved(call, out int receiverArgument);
        MethodDef? found = null;
        bool directSite = DirectCopySite(call), foundDirect = false;
        long budgetVersion = _p.CopyProofBudgetVersion;
        foreach ((MethodDef method, Node[] boundaries) in candidates)
        {
            bool direct = directSite && CompleteBodyIdentity.DirectContract(method);
            bool same = _p.IsCopyOf(address, method, null, initializersEstablished: boundaries.Length != 0,
                receiverObserved: !direct && receiverObserved && !method.IsStatic && !method.DeclaringType.IsValueType,
                directCall: direct);
            // Exhaustion is not a negative match; never choose from a partially checked set.
            if (_p.CopyProofBudgetVersion != budgetVersion) return null;
            if (!same) continue;
            if (found != null && !ReferenceEquals(found, method)) return null;
            found = method;
            foundDirect = direct;
        }
        if (found == null) return null;
        ProvenCopyCalls[call] = (address, found);
        if (foundDirect) _directCopyTargets[call] = found;
        else if (receiverObserved && !found.IsStatic && !found.DeclaringType.IsValueType)
            _copyObservedArguments[call] = receiverArgument;
        _h.Notes.Add($"call target 0x{address:X} has the complete ordered body of {found.FullName}");
        return new CallTarget { Methods = [found] };
    }

    private bool CopyInputsPresent(Node call, MethodAbi abi)
    {
        foreach (AbiParam parameter in abi.Params)
        {
            if (parameter.Role == ParamRole.MethodInfo) continue;
            if (parameter.Pass is PassKind.Float or PassKind.FloatAggregate)
            {
                int count = parameter.Pass == PassKind.FloatAggregate ? parameter.Count : 1;
                for (int i = 0; i < count; i++)
                {
                    int register = _fn.Regs.FloatRegisterOf(parameter.Position + i);
                    if (register < 0 || Input(call, ArgSlotKind.FloatReg, register * 4) is not { } low ||
                        low.Op == Op.Undef) return false;
                    if (parameter.IsDouble && (Input(call, ArgSlotKind.FloatReg, register * 4 + 1) is not { } high ||
                        high.Op == Op.Undef)) return false;
                }
            }
            else
            {
                int count = parameter.Pass == PassKind.IntegerPair ? parameter.Count : 1;
                for (int i = 0; i < count; i++)
                    if (IntAt(call, parameter.Position + i) is not { } input || input.Op == Op.Undef ||
                        Peek(input) is SJunk) return false;
            }
        }
        return true;
    }
}

using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class MethodPipeline
{
    private sealed record CompleteCopyBody(string Hir, string NativeCalls, string OriginalCalls);
    private readonly record struct CompleteNativeCall(ulong Site, ulong Target, bool Indirect, bool NoReturn, string? Intrinsic, bool ClassInitialization = false)
    {
        public static CompleteNativeCall? Of(Node node) => node.Aux is CallInfo call
            ? new CompleteNativeCall(node.Addr, call.Target, call.Indirect, call.NoReturn, call.Intrinsic) : null;

        public string Key(Dictionary<(ulong Site, ulong Target), ulong> proven) =>
            $"{(!Indirect && Intrinsic == null ? proven.GetValueOrDefault((Site, Target), Target) : Target):X16}|{Indirect}|{NoReturn}|{Intrinsic}";
    }

    // Only completed bodies are retained. A failure while another body is visiting cannot poison
    // a later independent proof after that dependency has been established.
    private readonly Dictionary<(ulong Address, MethodDef Method, string Binding, bool ReceiverObserved, bool DirectCall), CompleteCopyBody> _completeCopyBodies = [];
    private readonly Dictionary<(ulong Address, MethodDef Method, bool Initialized), int> _registeredDirectFailures = [];
    private readonly HashSet<MethodDef> _completeReceiverChecks = [];
    private readonly HashSet<(ulong Address, MethodDef Method)> _completeCopyReading = [];
    private readonly HashSet<(ulong Address, MethodDef Method)> _completeCopyVisiting = [];
    private readonly HashSet<ulong> _completeCopyActiveAddresses = [];
    private readonly Dictionary<object, int> _completeCopyMembers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ulong, CompleteNativeCall[]?> _completeRawCalls = [];
    private int _completeCopyDepth, _completeCopyBodyCount;
    private ulong _completeCopyBytes;
    private bool _completeCopyLimited;

    private void LimitCompleteCopyProof()
    {
        if (!_completeCopyLimited) _program.CopyProofBudgetVersion++;
        _completeCopyLimited = true;
    }

    private bool VerifyCompleteCopy(ulong address, MethodDef method, MethodInst? named, ulong[] originals, bool initializersEstablished = false, bool receiverObserved = false, bool directCall = false, bool registeredDirect = false)
    {
        // A closed static MethodRef may nominate an exact ordinary registered instantiation. Raw
        // full-sharing bodies and wrappers still need independent physical provenance, never a guess.
        if (named == null ? !CompleteBodyIdentity.Eligible(method, initializersEstablished) :
            !ReferenceEquals(named.Method, method) || directCall || receiverObserved || registeredDirect ||
            !ClosedStaticCopy(named, initializersEstablished)) return false;
        if (directCall && (receiverObserved || !CompleteBodyIdentity.DirectContract(method))) return false;
        if (registeredDirect && (!directCall || address != method.Address ||
            !_program.Model.MethodsByAddress.TryGetValue(address, out List<MethodDef>? exact) ||
            exact.Count != 1 || !ReferenceEquals(exact[0], method))) return false;
        bool outermost = _completeCopyDepth == 0;
        if (outermost)
        {
            _completeCopyBodyCount = 0;
            _completeCopyBytes = 0;
            _completeCopyLimited = false;
        }
        if (_completeCopyLimited || _completeCopyDepth >= 8)
        {
            LimitCompleteCopyProof();
            return false;
        }
        // A function cannot prove its own identity by assuming another candidate identity for itself
        // inside a recursive dependency call (prevents exponential blowup on mutually-calling helpers).
        if (!_completeCopyActiveAddresses.Add(address)) return false;
        var query = (address, method);
        if (!_completeCopyVisiting.Add(query)) { _completeCopyActiveAddresses.Remove(address); return false; }
        _completeCopyDepth++;
        var verifier = _program.NamedVerifier;
        var initializedVerifier = _program.InitializedNamedVerifier;
        var nonNullVerifier = _program.NonNullNamedVerifier;
        var directCopyVerifier = _program.DirectCopyVerifier;
        var registeredDirectVerifier = _program.RegisteredDirectVerifier;
        // These callbacks retain the same visiting set and work budget for every dependency.
        _program.NamedVerifier = VerifyNamed;
        _program.InitializedNamedVerifier = VerifyInitializedCopy;
        _program.NonNullNamedVerifier = VerifyNonNullCopy;
        _program.DirectCopyVerifier = VerifyDirectCopy;
        _program.RegisteredDirectVerifier = VerifyRegisteredDirect;
        (HashSet<GenericParam>? own, HashSet<GenericParam>? references, HashSet<GenericParam>? values) =
            (HirBuilder.OwnParameters, _program.Layouts.ReferenceParameters, HirBuilder.RuntimeValueParameters);
        (HirBuilder.OwnParameters, _program.Layouts.ReferenceParameters, HirBuilder.RuntimeValueParameters) = (null, null, null);
        ForgetOpen();
        try
        {
            // Identity here comes from one exact original registration, not a body compared to itself.
            // Its entire body must still recover independently with original null guards, no gaps and
            // every nested direct call discharged under these same budgets and visiting guards.
            if (registeredDirect) return CompleteBody(address, method, false, directCall: true) != null;
            foreach (ulong original in originals)
            {
                if (original == 0 || original == address) continue;
                if (named == null)
                {
                    if (!_program.Model.MethodsByAddress.TryGetValue(original, out List<MethodDef>? registered) ||
                        !registered.Contains(method)) continue;
                }
                else if (original != named.Address || !OrdinaryClosedCopyRegistration(original, named)) continue;
                CompleteCopyBody? ownBody = CompleteBody(original, method, receiverObserved, directCall, named);
                if (ownBody == null) continue;
                CompleteCopyBody? copyBody = CompleteBody(address, method, receiverObserved, directCall, named);
                if (!_completeCopyLimited && copyBody != null && copyBody == ownBody)
                {
                    // Only unconditional complete proofs can teach another body's first-effect check
                    // that a call of this declaration observes its receiver before doing anything else.
                    if (!directCall && !receiverObserved && !initializersEstablished && !method.IsStatic &&
                        !method.IsVirtual && !method.DeclaringType.IsValueType)
                        _completeReceiverChecks.Add(method);
                    return true;
                }
            }
            return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            // An unsupported recovery is no proof. The caller retains its ordinary unknown-call path.
            return false;
        }
        finally
        {
            (HirBuilder.OwnParameters, _program.Layouts.ReferenceParameters, HirBuilder.RuntimeValueParameters) = (own, references, values);
            ForgetOpen();
            _program.NamedVerifier = verifier;
            _program.InitializedNamedVerifier = initializedVerifier;
            _program.NonNullNamedVerifier = nonNullVerifier;
            _program.DirectCopyVerifier = directCopyVerifier;
            _program.RegisteredDirectVerifier = registeredDirectVerifier;
            _completeCopyDepth--;
            _completeCopyVisiting.Remove(query);
            _completeCopyActiveAddresses.Remove(address);
            if (outermost) _completeRawCalls.Clear();
        }
    }

    private CompleteCopyBody? CompleteBody(ulong address, MethodDef method, bool receiverObserved, bool directCall, MethodInst? binding = null)
    {
        if (_completeCopyLimited) return null;
        var key = (address, method, CompleteCopyBinding(binding), receiverObserved, directCall);
        if (_completeCopyBodies.TryGetValue(key, out CompleteCopyBody? kept)) return kept;
        if (!_completeCopyReading.Add((address, method))) return null;
        try
        {
            ulong bound = _program.SizeBound(address);
            if (bound is 0 or > 32768 || _program.Model.Image.SectionAt(address) is not { IsExecutable: true })
                return null;
            if (_completeCopyBodyCount >= 128 || _completeCopyBytes + bound > 1048576)
            {
                LimitCompleteCopyProof();
                return null;
            }
            _completeCopyBodyCount++;
            _completeCopyBytes += bound;
            LiftedMethod lifted = Lift(method, binding?.ClassArguments ?? [], binding?.MethodArguments ?? [], address);
            if (!lifted.Abi.Known || lifted.Abi.UsesFullySharedRuntime || lifted.Function.Problems.Count != 0 ||
                lifted.Function.TryRegions.Count != 0 || !_completeRawCalls.Remove(address, out CompleteNativeCall[]? originalCalls) ||
                originalCalls == null) return null;
            if (directCall && (!lifted.Normalization.ExplicitNullGuardsKept || lifted.Normalization.NullCheckRemoved))
                return null;
            // BuildCore retains actual field accesses instead of rewriting them to accessor calls.
            // Only this explicit comparison's builder can nominate further dependencies. An auxiliary
            // recovery at a different translation depth does not receive that permission.
            int dependencyTranslation = _program.CompleteCopyTranslation;
            var proven = new Dictionary<(ulong Site, ulong Target), ulong>();
            bool validDependencies = true;
            HirBuilder? finalBuilder = null;
            List<CopyValueConstruction> valueConstructions = [];
            List<CompleteLinearCall> linearCalls = [];
            HMethod body;
            try
            {
                _program.CompleteCopyTranslation = _program.Translations + 1;
                body = BuildCore(lifted, builder =>
                {
                    finalBuilder = builder;
                    foreach (var (node, proof) in builder.ProvenCopyCalls)
                    {
                        if (node.Dead) continue;
                        if (node.Aux is not CallInfo { Indirect: false, Intrinsic: null } call || call.Target != proof.Target ||
                            !builder.ChosenCalls.TryGetValue(node, out var chosen) || !ReferenceEquals(chosen.Method, proof.Method) ||
                            chosen.Shift != 0 || !chosen.Abi.Known || chosen.Abi.UsesFullySharedRuntime ||
                            proof.Method.Address == 0 ||
                            !_program.Model.MethodsByAddress.TryGetValue(proof.Method.Address, out List<MethodDef>? methods) ||
                            !methods.Contains(proof.Method) ||
                            !proven.TryAdd((node.Addr, call.Target), proof.Method.Address))
                        {
                            validDependencies = false;
                            break;
                        }
                    }
                    foreach (var (node, proof) in builder.ProvenInstantiatedCopyCalls)
                    {
                        if (node.Dead) continue;
                        if (!SelectedClosedCopy(builder, node, proof.Target, proof.Instance, out ulong original) ||
                            !proven.TryAdd((node.Addr, proof.Target), original))
                        {
                            validDependencies = false;
                            break;
                        }
                    }
                }, beforeFolding: (builder, original) =>
                {
                    valueConstructions = CaptureCopyValueConstructions(builder, original, lifted.Function, originalCalls);
                    linearCalls = CaptureCompleteLinearCalls(builder, original, lifted.Function, originalCalls);
                });
            }
            finally
            {
                _program.CompleteCopyTranslation = dependencyTranslation;
            }
            if (_completeCopyLimited || !validDependencies || finalBuilder == null ||
                lifted.Function.Problems.Count != 0 || body.Problems.Count != 0) return null;
            // Every raw user-cctor call must be represented by its exact guard's ordered HIR action.
            // Unconditional calls, unknown types, EH paths and lost/moved markers remain rejected.
            foreach (CompleteNativeCall call in originalCalls)
                if (call.ClassInitialization && !finalBuilder.PreservesCopyInitialization(body, call.Site, call.Target))
                    return null;
            // A normalized synthetic call or an ambiguous instruction cannot retroactively rename a
            // different raw call. Every accepted dependency must have exactly its original call site.
            foreach (var dependency in proven.Keys)
                if (originalCalls.Count(c => c.Site == dependency.Site && c.Target == dependency.Target &&
                    !c.Indirect && c.Intrinsic == null) != 1) return null;
            var linearExpansions = ExpandCompleteLinearCalls(body, linearCalls, finalBuilder);
            if (_completeCopyLimited) return null;
            var ctorExpansions = ExpandSmallClassConstructorCalls(body, originalCalls, proven);
            if (_completeCopyLimited) return null;
            // This comparison-only normalization keeps the first ordinary field observation.
            // A second read can reuse it only on every incoming path, without a write/call or
            // receiver redefinition. The original-call keys below still need full equality.
            if (OrdinaryNativeCopyReads(address))
                CompleteCopyReadSnapshots.Run(body, originalCalls
                    .Where(call => !linearExpansions.TryGetValue((call.Site, call.Target), out var expanded) ||
                        expanded.NativeCalls.Length != 0 || expanded.OriginalCalls.Length != 0)
                    .Select(call => call.Site).ToArray());
            FlagMarkers(body);
            string? hir = CompleteBodyIdentity.Key(body, _completeCopyMembers, receiverObserved, _completeReceiverChecks, directCall);
            if (hir == null) return null;
            // Equal HIR cannot hide different native callees behind a broad alias or helper name.
            // Only complete, already proved dependencies selected by this very builder are mapped to
            // their exact registered entry. Every other target remains an address rejection gate.
            // A complete leaf value constructor may be a call on one side and inline stores on
            // the other. Its exact HIR construction remains in the ordered key; only the redundant
            // raw call count is omitted after original-site, final-builder and retained-value proof.
            HashSet<(ulong Site, ulong Target)> valueCalls = RetainedCopyValueConstructions(body, valueConstructions);
            var calls = new List<string>();
            foreach (Node node in lifted.Function.Blocks.SelectMany(b => b.Nodes))
            {
                if (node.Dead || node.Op is not (Op.Call or Op.TailCall)) continue;
                if (CompleteNativeCall.Of(node) is not { } call) return null;
                if (linearExpansions.TryGetValue((call.Site, call.Target), out CompleteCopyBody? expansion))
                    calls.AddRange(expansion.NativeCalls.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                else if (ctorExpansions.TryGetValue((call.Site, call.Target), out var ctorExpanded))
                    calls.AddRange(ctorExpanded.NativeCalls);
                else if (!valueCalls.Contains((call.Site, call.Target))) calls.Add(call.Key(proven));
            }
            calls.Sort(StringComparer.Ordinal);
            string originalKey = string.Join("\n", originalCalls.Where(c => !valueCalls.Contains((c.Site, c.Target)))
                .SelectMany(c => linearExpansions.TryGetValue((c.Site, c.Target), out CompleteCopyBody? expansion)
                    ? expansion.OriginalCalls.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    : ctorExpansions.TryGetValue((c.Site, c.Target), out var ctorExpanded)
                        ? ctorExpanded.OriginalCalls
                        : new[] { c.Key(proven) })
                .OrderBy(s => s, StringComparer.Ordinal));
            var completed = new CompleteCopyBody(hir, string.Join("\n", calls), originalKey);
            RememberCompleteLinearBody(address, method, binding, body, completed, originalCalls);
            return _completeCopyBodies[key] = completed;
        }
        finally
        {
            _completeCopyReading.Remove((address, method));
        }
    }

    private void ObserveCompleteCopyLift(Function function)
    {
        if (_completeCopyDepth == 0) return;
        var calls = new List<CompleteNativeCall>();
        foreach (Node node in function.Blocks.SelectMany(b => b.Nodes))
        {
            if (node.Dead || node.Op is not (Op.Call or Op.TailCall)) continue;
            if (CompleteNativeCall.Of(node) is not { } call)
            {
                _completeRawCalls[function.Address] = null;
                return;
            }
            calls.Add(call with { ClassInitialization = !call.Indirect && call.Intrinsic == null &&
                _program.Resolve(call.Target).Helper?.Kind == HelperKind.ClassInit });
        }
        _completeRawCalls[function.Address] = calls.ToArray();
    }

    // When one copy of a method inlines a small straight-line reference-type constructor and the
    // other calls it directly, CompleteBodyIdentity.Key (HIR) already proves the exact same
    // HNewObject(ctor, ...) construction and ordered effects. Expanding that single-block
    // LSDA-free ctor's own proven callees lets the call-multiset check match symmetrically.
    private Dictionary<(ulong Site, ulong Target), (string[] NativeCalls, string[] OriginalCalls)> ExpandSmallClassConstructorCalls(
        HMethod body, CompleteNativeCall[] originalCalls, Dictionary<(ulong Site, ulong Target), ulong> proven)
    {
        var result = new Dictionary<(ulong Site, ulong Target), (string[] NativeCalls, string[] OriginalCalls)>();
        if (_completeLinearDepth >= 4 || _program.Model.Image is not Rewind.Binary.ElfImage image) return result;
        foreach (CompleteNativeCall call in originalCalls)
        {
            if (call.Indirect || call.NoReturn || call.Intrinsic != null || call.ClassInitialization ||
                proven.ContainsKey((call.Site, call.Target))) continue;
            if (!_program.Model.MethodsByAddress.TryGetValue(call.Target, out List<MethodDef>? registered) ||
                registered.Count != 1) continue;
            MethodDef ctor = registered[0];
            if (!ctor.IsConstructor || ctor.Name != ".ctor" || ctor.IsStatic || ctor.IsVirtual ||
                ctor.DeclaringType.IsValueType || ctor.DeclaringType.IsInterface || ctor.DeclaringType.HasStaticConstructor ||
                ctor.GenericParameters.Length != 0 || ctor.DeclaringType.GenericParameters.Length != 0) continue;
            if (!image.TryGetLsdaFreeUnwindRange(ctor.Address, out Rewind.Binary.FunctionRange range) ||
                range.Chained || range.Start != ctor.Address || range.End <= range.Start ||
                range.End - range.Start > 128) continue;
            // Require the exact constructor to survive in the recovered HIR.
            bool inHir = body.Blocks.SelectMany(b => b.Statements).Any(st =>
            {
                bool found = false;
                FinallyFolding.Visit(st, expr =>
                {
                    if (expr is HNewObject nw && ReferenceEquals(nw.Constructor, ctor)) found = true;
                });
                return found;
            });
            if (!inHir) continue;
            if (!_completeCopyReading.Add((ctor.Address, ctor))) continue;
            _completeLinearDepth++;
            try
            {
                LiftedMethod lifted = Lift(ctor, [], [], ctor.Address);
                if (!lifted.Abi.Known || lifted.Abi.UsesFullySharedRuntime ||
                    lifted.Function.Problems.Count != 0 || lifted.Function.TryRegions.Count != 0 ||
                    lifted.Function.Blocks.Count != 1 ||
                    !_completeRawCalls.Remove(ctor.Address, out CompleteNativeCall[]? ctorRaw) || ctorRaw == null ||
                    ctorRaw.Any(c => c.Indirect || c.NoReturn || c.Intrinsic != null || c.ClassInitialization))
                    continue;
                HMethod ctorBody = BuildCore(lifted);
                if (ctorBody.Problems.Count != 0 || ctorBody.TryRegions.Count != 0 || ctorBody.Blocks.Count != 1)
                    continue;
                var nat = new List<string>();
                bool ok = true;
                foreach (Node node in lifted.Function.Blocks.SelectMany(b => b.Nodes))
                {
                    if (node.Dead || node.Op is not (Op.Call or Op.TailCall)) continue;
                    if (CompleteNativeCall.Of(node) is not { } inner || inner.Indirect || inner.NoReturn || inner.Intrinsic != null)
                    { ok = false; break; }
                    nat.Add(inner.Key(proven));
                }
                if (!ok) continue;
                string[] orig = ctorRaw.Select(c => c.Key(proven)).ToArray();
                result[(call.Site, call.Target)] = (nat.ToArray(), orig);
            }
            catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
            {
                continue;
            }
            finally
            {
                _completeLinearDepth--;
                _completeCopyReading.Remove((ctor.Address, ctor));
            }
        }
        return result;
    }
}

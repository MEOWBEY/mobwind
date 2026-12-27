using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Text;
using System.Text.Json;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using Rewind.Analysis;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Recover;
using Rewind.Model;

namespace Rewind.Output;

public sealed class DecompileOptions
{
    public string OutputDirectory = "out";
    /// <summary>Assemblies whose method bodies are recovered; null means all of them.</summary>
    public Func<AssemblyModel, bool>? Assemblies;
    /// <summary>Also turn the rebuilt assemblies into C# source files.</summary>
    public bool WriteSource = true;
    /// <summary>
    /// The C# version the source is written in. A game's source compiled with the compiler of its Unity version
    /// (C# 9 for Unity 2021.2 and later), and source that is to go back into such a project must not use anything
    /// newer (the unsigned shift operator, file-scoped namespaces, ...).
    /// </summary>
    public LanguageVersion Language = LanguageVersion.Latest;
    /// <summary>
    /// Write iterators and async methods as the state machine classes the compiler made of them, instead of
    /// turning them back into "yield return" and "await". That turning back succeeds only where the recovered
    /// code has exactly the shape the C# compiler gives such a class; the class itself is always what ran.
    /// </summary>
    public bool StateMachines;
    /// <summary>Keep compiler-generated local methods and closures as members.</summary>
    public bool RawClosures;
    /// <summary>Preserve explicit single-precision rounding in C# output.</summary>
    public bool PreserveFloatBoundaries = true;
    /// <summary>Apply opt-in semantics-preserving AST normalizations for real Unity/netstandard2.1/UniTask builds.</summary>
    public bool UnityCompat;
    /// <summary>Optional exact top-level type filter for source-only export.</summary>
    public HashSet<string>? SourceTypes;
    /// <summary>
    /// Optional path to a previous recovery-evidence.jsonl (or output folder containing it).
    /// Skips methods previously marked "clean" whose native function bytes match by SHA-256.
    /// Intended for fast development iteration; omit for a complete release export.
    /// </summary>
    public string? RetryIncomplete;
    /// <summary>
    /// Optional case-insensitive substring filter applied to method full names during recovery.
    /// When set and SourceTypes is null, C# source export also narrows to the matched top-level types.
    /// </summary>
    public string? MethodFilter;
    /// <summary>
    /// Write every name that is no C# identifier (what the compiler makes up for generated members, what a
    /// renaming tool left) as a legal one in the source, and list them in name-map.tsv (see NameSanitizer). The
    /// rebuilt assemblies keep the metadata's names.
    /// </summary>
    public bool SanitizeNames;
    /// <summary>
    /// How many threads recover method bodies; zero for the default (REWIND_THREADS, else one per processor).
    /// What comes out is the same for any number.
    /// </summary>
    public int Threads;
    public Action<string> Log = _ => { };
}

public sealed class DecompileResult
{
    public int Methods, Recovered, Clean, WithGaps, NotEmitted, Crashed;
    /// <summary>Methods of generic types and generic methods: with a body their reference-type instantiations share, and how many of those were recovered completely.</summary>
    public int GenericShared, GenericClean, GenericWithGaps;
    public int Types, TypesWithErrors;
    /// <summary>Advisory source diagnostics, separate from native recovery and ILSpy rejection counts.</summary>
    public int SourceTypesWithDiagnostics, SourceDiagnostics;
    public Dictionary<string, int> EmitFailures = [];
    public List<string> AssembliesWritten = [];
    /// <summary>All assembly emission warnings, in emission order; never truncated.</summary>
    public List<string> AssemblyWarnings = [];
}

/// <summary>Runs the whole pipeline: recover method bodies, rebuild the assemblies with them, write C# source.</summary>
public static partial class Decompiler
{
    public static DecompileResult Run(Il2CppModel model, ProgramAnalysis? program, DecompileOptions options)
    {
        var result = new DecompileResult();
        var sw = Stopwatch.StartNew();
        var emitter = new AssemblyEmitter(model);
        emitter.Build();
        options.Log($"rebuilt {model.Assemblies.Length} assemblies ({sw.ElapsedMilliseconds} ms)");

        var selected = new HashSet<AssemblyModel>(model.Assemblies.Where(a => options.Assemblies?.Invoke(a) ?? true));
        var report = new StringBuilder();
        var evidence = new RecoveryEvidence(model, program, selected);
        // A row names the method in full: the assembly and the parameter types tell overloads and same-named types
        // in different assemblies apart, which "Type::Method" alone does not.
        static string Row(string kind, MethodDef method, string reason) =>
            $"{kind}\t{method.FullName}\t{reason}\t{method.DeclaringType.Assembly.Name}\t{method.FullName}({string.Join(", ", method.Parameters.Select(p => p.Type.DisplayName))})";

        if (program != null)
        {
            sw.Restart();
            foreach (Rewind.Analysis.Runtime.PInvokeImport import in program.PInvokeDeclarations) emitter.SetImport(import);
            var bodies = new BodyEmitter(emitter, model) { RawAllocator = program.RawAllocator, TypeFromHandle = program.TypeFromHandle };
            bool genericBodies = Environment.GetEnvironmentVariable("REWIND_NO_GENERIC_BODIES") == null;
            bool genericGaps = Environment.GetEnvironmentVariable("REWIND_NO_GENERIC_GAPS") == null;
            // What is to be recovered, in the order of the methods: a method's own code, or - for a generic
            // definition, which has no single compiled body, only its instantiations have - the one that its
            // instantiations over reference types share. That one does the same whatever those types are:
            // recovered with the definition's own type parameters as the arguments, it is the definition's body.
            // Where parts of it are left open they are marked as in any other method (the placeholder said
            // nothing of what the method does; what was recovered around a gap does).
            var work = new List<(MethodDef Method, MethodInst? Shared)>();
            var originalWork = new HashSet<MethodDef>();
            var sharedGaps = new HashSet<MethodDef>();
            Dictionary<IncrementalRecovery.MethodKey, IncrementalRecovery.PriorEntry>? priorEvidence =
                options.RetryIncomplete != null ? IncrementalRecovery.Load(options.RetryIncomplete) : null;
            int skippedClean = 0;
            HashSet<string>? filteredTopLevelTypes = options.MethodFilter != null && options.SourceTypes == null
                ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (MethodDef method in model.Methods)
            {
                if (!selected.Contains(method.DeclaringType.Assembly)) continue;
                if (!AssemblyEmitter.HasIlBody(method)) continue;
                bool isGeneric = method.DeclaringType.GenericParameters.Length != 0 || method.GenericParameters.Length != 0;
                MethodInst? open = null;
                if (isGeneric)
                {
                    if (!genericBodies || SharedBody(model, program, method) is not { } found) continue;
                    open = found;
                }
                else
                {
                    if (method.Address == 0) continue;
                    originalWork.Add(method);
                }

                if (options.MethodFilter != null &&
                    !method.FullName.Contains(options.MethodFilter, StringComparison.OrdinalIgnoreCase))
                    continue;

                ulong bodyAddress = open?.Address ?? method.Address;
                if (priorEvidence != null && IncrementalRecovery.CanSkipClean(priorEvidence, model, program, method, bodyAddress))
                {
                    evidence.RecordSkippedClean(method, bodyAddress);
                    skippedClean++;
                    continue;
                }

                work.Add((method, open));
                if (filteredTopLevelTypes != null)
                {
                    TypeDef top = method.DeclaringType;
                    while (top.DeclaringType != null) top = top.DeclaringType;
                    filteredTopLevelTypes.Add(top.Namespace.Length == 0 ? top.Name : top.Namespace + "." + top.Name);
                }
            }
            if (priorEvidence != null)
                options.Log($"incremental: skipped {skippedClean} previously clean method(s) (SHA-256 verified), queued {work.Count} method(s) (re-run without --retry-incomplete for a full export)");
            if (options.MethodFilter != null)
            {
                options.Log($"method filter: matched {work.Count} method(s) for '{options.MethodFilter}'");
                if (filteredTopLevelTypes != null) options.SourceTypes = filteredTopLevelTypes;
            }
            Directory.CreateDirectory(options.OutputDirectory);
            string workPlanPath = Path.Combine(options.OutputDirectory, "recovery-work-plan.jsonl");
            using (var plan = new StreamWriter(workPlanPath, false, new UTF8Encoding(false)))
            {
                for (int i = 0; i < work.Count; i++)
                {
                    var item = work[i];
                    ulong address = item.Shared?.Address ?? item.Method.Address;
                    var range = program.RangeOf(address);
                    plan.WriteLine(JsonSerializer.Serialize(new {
                        workIndex = i, metadataIndex = item.Method.Index,
                        assembly = item.Method.DeclaringType.Assembly.Name,
                        method = item.Method.FullName,
                        parameters = item.Method.Parameters.Select(p => p.Type.DisplayName).ToArray(),
                        shared = item.Shared != null, address,
                        nativeStart = range?.Start, nativeEnd = range?.End
                    }));
                }
            }
            options.Log($"work plan: {work.Count} method bodies recorded in {workPlanPath}");
            bodies.RegisterOriginalArgumentAnalysis(program);
            var companionPipeline = new Lazy<MethodPipeline>(() => new MethodPipeline(program.Fork()));
            bodies.RegisterRecoveredBodyProvider(method =>
            {
                if (!originalWork.Contains(method)) return null;
                try { return companionPipeline.Value.Recover(method); }
                catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                {
                    options.Log($"original companion recovery failed: metadata={method.Index}; method={method.FullName}; address=0x{method.Address:X}; {error}");
                    throw;
                }
            });

            if (Environment.GetEnvironmentVariable("REWIND_DIAGNOSTIC_WORK_PLAN_ONLY") == "1")
                throw new IOException("Diagnostic work plan completed; method recovery intentionally not started. This is not a recovered game export.");
            if (Environment.GetEnvironmentVariable("REWIND_DIAGNOSTIC_PROBE_WORK") is { } probeWork)
            {
                int active = -1;
                int diagnosticFailures = 0;
                try
                {
                    var pipeline = new MethodPipeline(program);
                    using var diagnostics = new StreamWriter(Path.Combine(options.OutputDirectory, "diagnostic-method-results.jsonl"), false, new UTF8Encoding(false)) { AutoFlush = true };
                    foreach (int index in probeWork.Split(',').Select(int.Parse).Distinct())
                    {
                        if (index < 0 || index >= work.Count) throw new ArgumentOutOfRangeException(nameof(probeWork), index, "Diagnostic work index is outside the complete work plan.");
                        active = index;
                        var item = work[index];
                        try
                        {
                            options.Log($"diagnostic start: work={index}; method={item.Method.FullName}; managedBytes={GC.GetTotalMemory(false)}; residentBytes={Process.GetCurrentProcess().WorkingSet64}");
                            HMethod recovered = item.Shared is { } open ? pipeline.Recover(open) : pipeline.Recover(item.Method);
                            options.Log($"diagnostic recovered: work={index}; problems={recovered.Problems.Count}; managedBytes={GC.GetTotalMemory(false)}; residentBytes={Process.GetCurrentProcess().WorkingSet64}");
                            string? refusal = bodies.Emit(item.Method, recovered);
                            diagnostics.WriteLine(JsonSerializer.Serialize(new {
                                workIndex = index, metadataIndex = item.Method.Index, assembly = item.Method.DeclaringType.Assembly.Name,
                                method = item.Method.FullName, recovered.Notes, recovered.Problems, refusal,
                                hir = HirPrinter.Print(recovered),
                                instructions = emitter[item.Method].Body?.Instructions.Select(instruction => new {
                                    instruction.Offset, opcode = instruction.OpCode.ToString(),
                                    operand = instruction.Operand?.ToString(),
                                    scope = instruction.Operand switch {
                                        Mono.Cecil.MethodReference method => method.DeclaringType.Scope?.ToString(),
                                        Mono.Cecil.FieldReference field => field.DeclaringType.Scope?.ToString(),
                                        Mono.Cecil.TypeReference type => type.Scope?.ToString(),
                                        _ => null
                                    }
                                }).ToArray()
                            }));
                            options.Log($"diagnostic emitted: work={index}; refusal={refusal ?? "none"}; managedBytes={GC.GetTotalMemory(false)}; residentBytes={Process.GetCurrentProcess().WorkingSet64}");
                        }
                        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                        {
                            diagnosticFailures++;
                            options.Log($"diagnostic failure: work={index}; {error}");
                            diagnostics.WriteLine(JsonSerializer.Serialize(new {
                                workIndex = index, metadataIndex = item.Method.Index,
                                assembly = item.Method.DeclaringType.Assembly.Name,
                                method = item.Method.FullName, failure = error.ToString()
                            }));
                        }
                    }
                }
                catch (Exception error)
                {
                    options.Log($"diagnostic failure: work={active}; {error}");
                    throw new IOException($"Diagnostic method work={active} failed; this is not a recovered game export.", error);
                }
                throw new IOException($"Diagnostic methods completed with {diagnosticFailures} failures; full game export intentionally not performed.");
            }
            // Recovered on several threads; written into the assemblies, counted and reported here, one after
            // the other in the order of the methods, so that the output does not depend on the threads.
            var reportRows = new Dictionary<int, string>();
            var methodStates = new Dictionary<int, (string Status, int Problems, string? Why, ulong[] UnknownTargets)>();
            int slowMethodMs = int.TryParse(Environment.GetEnvironmentVariable("REWIND_SLOW_METHOD_MS"), out int sm) ? sm : 0;
            int methodTimeoutMs = int.TryParse(Environment.GetEnvironmentVariable("REWIND_METHOD_TIMEOUT_MS"), out int mt) ? mt : 0;
            object forkGate = new();
            var timedRunners = methodTimeoutMs > 0
                ? new System.Collections.Concurrent.ConcurrentDictionary<MethodPipeline, TimedMethodRunner>()
                : null;
            try
            {
            RecoveryThreads.Run(program, work.Count, options.Threads,
                (pipeline, i) =>
                {
                    Stopwatch? sw = slowMethodMs > 0 ? Stopwatch.StartNew() : null;
                    try
                    {
                        HMethod recovered;
                        if (timedRunners != null)
                        {
                            var runner = timedRunners.GetOrAdd(pipeline, _ => new TimedMethodRunner(() =>
                            {
                                lock (forkGate) return new MethodPipeline(program.Fork());
                            }));
                            var outcome = runner.Run(work[i].Shared, work[i].Method, methodTimeoutMs);
                            if (outcome.TimedOut)
                            {
                                options.Log($"timeout: work={i}; limitMs={methodTimeoutMs}; method={work[i].Method.FullName}; addr=0x{(work[i].Shared?.Address ?? work[i].Method.Address):X}");
                                return (Recovered: (HMethod?)null, Failure: (Exception?)new TimeoutException($"Method recovery exceeded {methodTimeoutMs} ms"),
                                    NativeCache: i % 256 == 0 ? pipeline.NativeProofCacheStatistics : null);
                            }
                            if (outcome.Error != null) throw outcome.Error;
                            recovered = outcome.Result!;
                        }
                        else
                        {
                            recovered = work[i].Shared is { } open ? pipeline.Recover(open) : pipeline.Recover(work[i].Method);
                        }
                        if (sw != null && sw.ElapsedMilliseconds >= slowMethodMs)
                            options.Log($"slow: work={i}; ms={sw.ElapsedMilliseconds}; method={work[i].Method.FullName}; addr=0x{(work[i].Shared?.Address ?? work[i].Method.Address):X}");
                        return (Recovered: recovered, Failure: (Exception?)null,
                            NativeCache: i % 256 == 0 ? pipeline.NativeProofCacheStatistics : null);
                    }
                    catch (OutOfMemoryException)
                    {
                        options.Log($"fatal resource: work={i}; method={work[i].Method.FullName}; address=0x{(work[i].Shared?.Address ?? work[i].Method.Address):X}; nativeCache={pipeline.NativeProofCacheStatistics}");
                        throw;
                    }
                    catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                    {
                        return (Recovered: (HMethod?)null, Failure: e, NativeCache: pipeline.NativeProofCacheStatistics);
                    }
                },
                (i, recovered) =>
                {
                    if (i % 256 == 0)
                        options.Log($"progress: consumed={i}/{work.Count}; method={work[i].Method.FullName}; managedBytes={GC.GetTotalMemory(false)}; residentBytes={Process.GetCurrentProcess().WorkingSet64}; cache={program.RecoveryCacheCounts}; nativeCache={recovered.NativeCache}");
                    MethodDef method = work[i].Method;
                    if (work[i].Shared != null)
                    {
                        result.GenericShared++;
                        try
                        {
                            if (recovered.Failure != null) throw recovered.Failure;
                            HMethod generic = recovered.Recovered!;
                            if (generic.Problems.Count != 0)
                            {
                                sharedGaps.Add(method);
                                reportRows[i] = Row("generic, gaps", method, string.Join(" | ", generic.Problems.Distinct().Take(6)));
                                if (!genericGaps)
                                {
                                    evidence.Record(method, work[i].Shared!.Address, "generic_gaps_not_emitted", generic);
                                    return;
                                }
                            }
                            string? refused = bodies.Emit(method, generic);
                            evidence.Record(method, work[i].Shared!.Address, refused != null ? "not_emitted" : generic.Problems.Count == 0 ? "clean" : "gaps", generic, refused);
                            if (refused != null) reportRows[i] = Row("generic, not emitted", method, refused);
                            else if (generic.Problems.Count == 0) result.GenericClean++;
                            else result.GenericWithGaps++;
                        }
                        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                        {
                            reportRows[i] = Row("generic, failed", method, $"{e.GetType().Name}: {e.Message}");
                            evidence.Record(method, work[i].Shared!.Address, "failed", recovered.Recovered, $"{e.GetType().Name}: {e.Message}");
                        }
                        return;
                    }
                    result.Methods++;
                    try
                    {
                        if (recovered.Failure != null) throw recovered.Failure;
                        HMethod h = recovered.Recovered!;
                        result.Recovered++;
                        string? why = bodies.Emit(method, h);
                        evidence.Record(method, method.Address, why != null ? "not_emitted" : h.Problems.Count == 0 ? "clean" : "gaps", h, why);
                        if (why != null)
                        {
                            result.NotEmitted++;
                            result.EmitFailures[why] = result.EmitFailures.GetValueOrDefault(why) + 1;
                            reportRows[i] = Row("not emitted", method, why);
                            methodStates[i] = ("not_emitted", h.Problems.Count, why, []);
                        }
                        else if (h.Problems.Count == 0)
                        {
                            result.Clean++;
                            methodStates[i] = ("clean", 0, null, []);
                        }
                        else
                        {
                            result.WithGaps++;
                            reportRows[i] = Row("gaps", method, string.Join(" | ", h.Problems.Distinct().Take(6)));
                            ulong[] unknowns = h.UnidentifiedNativeCalls.Select(c => c.TargetAddress).Distinct().ToArray();
                            methodStates[i] = ("gaps", h.Problems.Count, null, unknowns);
                        }
                    }
                    catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                    {
                        result.Crashed++;
                        reportRows[i] = Row("failed", method, $"{e.GetType().Name}: {e.Message}");
                        evidence.Record(method, method.Address, "failed", recovered.Recovered, $"{e.GetType().Name}: {e.Message}");
                    }
                });
            }
            finally
            {
                if (timedRunners != null)
                {
                    foreach (var r in timedRunners.Values) r.Dispose();
                }
            }
            // Deterministic global fixed-point retry: re-run any method whose Pass 1 body still called
            // an unidentified native target that another thread/method subsequently proved unconditionally.
            // Keeps parallel recovery 100% order-independent with near-zero cost.
            if (Environment.GetEnvironmentVariable("REWIND_NO_GLOBAL_COPY_RETRY") == null)
            {
                for (int retryRound = 0; retryRound < 2; retryRound++)
                {
                    int[] retryIndices = methodStates
                        .Where(kv => kv.Value.Status == "gaps" && kv.Value.UnknownTargets.Any(t => program.TryGetUnconditionalCopy(t, out _)))
                        .Select(kv => kv.Key)
                        .OrderBy(k => k)
                        .ToArray();
                    if (retryIndices.Length == 0) break;
                    int improved = 0;
                    RecoveryThreads.Run(program, retryIndices.Length, options.Threads,
                        (pipeline, slot) =>
                        {
                            int wi = retryIndices[slot];
                            try
                            {
                                HMethod h2 = pipeline.Recover(work[wi].Method);
                                return (Recovered: h2, Failure: (Exception?)null);
                            }
                            catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                            {
                                return (Recovered: (HMethod?)null, Failure: e);
                            }
                        },
                        (slot, res) =>
                        {
                            if (res.Failure != null || res.Recovered == null) return;
                            int wi = retryIndices[slot];
                            MethodDef method = work[wi].Method;
                            var prev = methodStates[wi];
                            HMethod h2 = res.Recovered;
                            if (h2.Problems.Count >= prev.Problems) return;
                            string? why = bodies.Emit(method, h2);
                            if (why != null) return;
                            improved++;
                            evidence.Replace(method, method.Address, h2.Problems.Count == 0 ? "clean" : "gaps", h2, null);
                            if (h2.Problems.Count == 0)
                            {
                                result.WithGaps--;
                                result.Clean++;
                                reportRows.Remove(wi);
                                methodStates[wi] = ("clean", 0, null, []);
                            }
                            else
                            {
                                reportRows[wi] = Row("gaps", method, string.Join(" | ", h2.Problems.Distinct().Take(6)));
                                methodStates[wi] = ("gaps", h2.Problems.Count, null,
                                    h2.UnidentifiedNativeCalls.Select(c => c.TargetAddress).Distinct().ToArray());
                            }
                        });
                    options.Log($"global copy retry round {retryRound + 1}: checked {retryIndices.Length}, improved {improved}");
                    if (improved == 0) break;
                }
            }
            foreach (var (_, line) in reportRows.OrderBy(kv => kv.Key))
                report.AppendLine(line);
            ClosedArraySpecializations.Run(model,program,emitter,bodies,work.Select(w=>w.Method),sharedGaps,options);
            options.Log($"method bodies: {result.Methods} with native code, {result.Clean} recovered completely, {result.WithGaps} with gaps marked in the output, " +
                        $"{result.NotEmitted + result.Crashed} left as stubs ({sw.ElapsedMilliseconds} ms)");
            if (result.GenericShared != 0)
                options.Log($"generic definitions: {result.GenericShared} with a body shared by their reference-type instantiations, {result.GenericClean} of them recovered completely, " +
                            $"{result.GenericWithGaps} with gaps marked in the output");
        }

        sw.Restart();
        string assemblyDirectory = Path.Combine(options.OutputDirectory, "assemblies");
        result.AssembliesWritten = emitter.Write(assemblyDirectory);
        result.AssemblyWarnings.AddRange(emitter.Warnings);
        foreach (string warning in result.AssemblyWarnings) options.Log("warning: " + warning);
        options.Log($"wrote {result.AssembliesWritten.Count} assemblies to {assemblyDirectory} ({sw.ElapsedMilliseconds} ms)");

        Directory.CreateDirectory(options.OutputDirectory);
        File.WriteAllText(Path.Combine(options.OutputDirectory, "recovery-warnings.json"), JsonSerializer.Serialize(new
        {
            schema_version = 1,
            source = "AssemblyEmitter",
            warning_count = result.AssemblyWarnings.Count,
            warnings = result.AssemblyWarnings,
        }, new JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.WriteAllText(Path.Combine(options.OutputDirectory, "recovery-report.tsv"), report.ToString());
        evidence.Write(options.OutputDirectory);

        if (options.WriteSource)
        {
            sw.Restart();
            string sourceDirectory = Path.Combine(options.OutputDirectory, "src");
            NameSanitizer? sanitizer = options.SanitizeNames ? new NameSanitizer(model) : null;
            foreach (AssemblyModel asm in model.Assemblies)
            {
                if (!selected.Contains(asm)) continue;
                string path = result.AssembliesWritten.FirstOrDefault(p =>
                    string.Equals(Path.GetFileNameWithoutExtension(p), Path.GetFileNameWithoutExtension(asm.ImageName), StringComparison.OrdinalIgnoreCase)) ?? "";
                if (path.Length == 0) continue;
                WriteSource(path, assemblyDirectory, Path.Combine(sourceDirectory, asm.Name), result, options, sanitizer);
            }
            if (sanitizer != null)
            {
                string map = Path.Combine(options.OutputDirectory, "name-map.tsv");
                sanitizer.WriteMap(map);
                options.Log($"names:    {sanitizer.Written} names that are no C# identifiers written as legal ones in the source; the list is {map}");
            }
            options.Log($"C# source: {result.Types} types written to {sourceDirectory}, {result.TypesWithErrors} with parts the C# decompiler rejected, {result.SourceTypesWithDiagnostics} with retained source diagnostics ({sw.ElapsedMilliseconds} ms)");
        }
        return result;
    }


    /// <summary>
    /// The compiled body that a generic definition's instantiations share, as an instantiation over the
    /// definition's own type parameters; null when there is none (the definition is not used at all).
    /// Instantiations over reference types share one body. With full generic sharing (Unity 2022 and later)
    /// those over value types share another, compiled for IL2CPP's placeholder types
    /// (Unity.IL2CPP.Metadata.__Il2CppFullySharedGenericType / __Il2CppFullySharedGenericStructType): a
    /// definition only ever used with value types still has that one, and what it does with its type
    /// parameters (typeof(T) and the like) reads back the same way. The reference-type body comes first.
    /// </summary>
    private static MethodInst? SharedBody(Il2CppModel model, ProgramAnalysis program, MethodDef method)
    {
        static bool IsObject(TypeSig t) => t is PrimitiveSig { Element: Rewind.Runtime.Il2CppTypeEnum.Object };
        static bool IsFullyShared(TypeSig t) => Rewind.Analysis.Abi.CallingConvention.IsFullySharedPlaceholder(t);
        MethodInst? fullyShared = null;
        foreach (MethodInst inst in program.InstsOf(method))
        {
            if (inst.Address == 0 || inst.ClassArguments.Length != method.DeclaringType.GenericParameters.Length ||
                inst.MethodArguments.Length != method.GenericParameters.Length) continue;
            if (inst.ClassArguments.All(IsObject) && inst.MethodArguments.All(IsObject)) return Open(inst);
            if (fullyShared == null && Environment.GetEnvironmentVariable("REWIND_NO_FULLY_SHARED_BODIES") == null
                && inst.ClassArguments.Concat(inst.MethodArguments).All(a => IsObject(a) || IsFullyShared(a)))
                fullyShared = inst;
        }
        return fullyShared == null ? null : Open(fullyShared);

        MethodInst Open(MethodInst body) => new MethodInst
        {
            Method = method,
            ClassArguments = method.DeclaringType.GenericParameters.Select(p => (TypeSig)model.Sigs.GenericParam(p)).ToArray(),
            MethodArguments = method.GenericParameters.Select(p => (TypeSig)model.Sigs.GenericParam(p)).ToArray(),
            Address = body.Address,
            BodyInstantiation = body,
        };
    }

    private static string SafeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '_');
        string s = sb.ToString();
        return s.Length > 120 ? s[..120] : s.Length == 0 ? "_" : s;
    }

    /// <param name="keptIterators">
    /// Iterators are turned back into "yield return" but for the methods with these metadata tokens, which stay
    /// the statements that create their state machine, with that class written (see IteratorCheck).
    /// </param>
    private static CSharpDecompiler NewDecompiler(string assemblyPath, string assemblyDirectory, LanguageVersion language, bool stateMachines, bool iteratorsOnly = false,
        bool closures = false, HashSet<int>? keptIterators = null, bool usings = true)
    {
        var module = new PEFile(assemblyPath);
        var resolver = new UniversalAssemblyResolver(assemblyPath, false, module.Metadata.DetectTargetFrameworkId());
        resolver.AddSearchDirectory(assemblyDirectory);
        var settings = new DecompilerSettings(language)
        {
            ThrowOnAssemblyResolveErrors = false,
            // Compiler-generated members are part of what was compiled; keep the names as they are.
            ShowXmlDocumentation = false,
            // Keep explicit delegate constructions; a method-group cast can
            // be ill-typed on C# 9 and may introduce caching on newer compilers.
            UseImplicitMethodGroupConversion = false,
        };
        if (stateMachines)
        {
            settings.YieldReturn = false;
            if (!iteratorsOnly) settings.AsyncAwait = false;
        }
        // Every name written out in full: for a type that is put into another type's file (see HiddenTypes), where
        // the file's own "using" lines are not the ones it was written for.
        if (!usings) settings.UsingDeclarations = false;
        // Lambdas and local functions as the closure classes the compiler made (see ClosureCheck).
        if (closures)
        {
            settings.AnonymousMethods = false;
            settings.LocalFunctions = false;
            settings.ExpressionTrees = false;
        }
        var decompiler = new CSharpDecompiler(module, resolver, settings);
        if (keptIterators != null)
        {
            for (int i = 0; i < decompiler.ILTransforms.Count; i++)
                if (decompiler.ILTransforms[i] is ICSharpCode.Decompiler.IL.ControlFlow.YieldReturnDecompiler yields)
                    decompiler.ILTransforms[i] = new SelectiveYield(yields, keptIterators);
        }
        return decompiler;
    }

    /// <summary>
    /// The C# source of one assembly that was rebuilt before (a "decompile" output's assemblies folder), written
    /// again: what the source step alone makes of it, without recovering anything. Names stay as they are.
    /// </summary>
    public static DecompileResult WriteSourceAgain(string assemblyPath, string targetDirectory, DecompileOptions options)
    {
        var result = new DecompileResult();
        WriteSource(assemblyPath, Path.GetDirectoryName(Path.GetFullPath(assemblyPath))!, targetDirectory, result, options, null);
        return result;
    }

    private static bool IsSameOrNestedInside(Mono.Cecil.TypeDefinition caller, Mono.Cecil.TypeDefinition owner)
    {
        for (var cur = caller; cur != null; cur = cur.DeclaringType)
        {
            if (cur == owner) return true;
        }
        return false;
    }

    private static bool IsSubclassOf(Mono.Cecil.TypeDefinition sub, Mono.Cecil.TypeDefinition baseType)
    {
        var cur = sub;
        for (int depth = 0; depth < 32 && cur?.BaseType != null; depth++)
        {
            Mono.Cecil.TypeDefinition? resolved;
            try { resolved = cur.BaseType.Resolve(); }
            catch { return false; }
            if (resolved == null) return false;
            if (resolved == baseType) return true;
            cur = resolved;
        }
        return false;
    }

    /// <summary>
    /// Widens in-module <c>private</c> (and non-subclass <c>protected</c>) fields/non-virtual methods
    /// referenced across distinct types in the same assembly (caused by IL2CPP inlining) to
    /// <c>internal</c>/<c>protected internal</c> so Unity compiles without <c>CS0122</c>.
    /// </summary>
    private static int PromoteCrossTypeInlinedPrivates(Mono.Cecil.ModuleDefinition module)
    {
        int promoted = 0;
        foreach (var callerType in module.GetTypes())
        {
            foreach (var method in callerType.Methods)
            {
                if (!method.HasBody) continue;
                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.Operand is Mono.Cecil.FieldReference fr)
                    {
                        Mono.Cecil.FieldDefinition? fd;
                        try { fd = fr.Resolve(); }
                        catch { continue; }
                        if (fd == null || fd.Module != module || fd.DeclaringType == null) continue;
                        if (fd.IsPrivate && !IsSameOrNestedInside(callerType, fd.DeclaringType))
                        {
                            fd.IsPrivate = false;
                            fd.IsAssembly = true;
                            promoted++;
                        }
                        else if (fd.IsFamily && !IsSameOrNestedInside(callerType, fd.DeclaringType) && !IsSubclassOf(callerType, fd.DeclaringType))
                        {
                            fd.IsFamily = false;
                            fd.IsFamilyOrAssembly = true;
                            promoted++;
                        }
                        if (fd.DeclaringType.IsNestedPrivate && fd.DeclaringType.DeclaringType != null &&
                            !IsSameOrNestedInside(callerType, fd.DeclaringType.DeclaringType))
                        {
                            fd.DeclaringType.IsNestedPrivate = false;
                            fd.DeclaringType.IsNestedAssembly = true;
                            promoted++;
                        }
                    }
                    else if (instr.Operand is Mono.Cecil.MethodReference mr)
                    {
                        Mono.Cecil.MethodDefinition? md;
                        try { md = mr.Resolve(); }
                        catch { continue; }
                        if (md == null || md.Module != module || md.DeclaringType == null) continue;
                        if (md.IsVirtual || md.IsAbstract) continue;
                        if (md.IsPrivate && !IsSameOrNestedInside(callerType, md.DeclaringType))
                        {
                            md.IsPrivate = false;
                            md.IsAssembly = true;
                            promoted++;
                        }
                        else if (md.IsFamily && !IsSameOrNestedInside(callerType, md.DeclaringType) && !IsSubclassOf(callerType, md.DeclaringType))
                        {
                            md.IsFamily = false;
                            md.IsFamilyOrAssembly = true;
                            promoted++;
                        }
                    }
                }
            }
        }
        return promoted;
    }

    private static string? ApplyUnityCompatIlFolding(string assemblyPath, string assemblyDirectory, Action<string> log, out string? tempDir, out int folded, out int promoted, out int apiBefore, out int apiAfter)
    {
        tempDir = null;
        folded = 0;
        promoted = 0;
        apiBefore = 0;
        apiAfter = 0;
        try
        {
            var resolver = new Mono.Cecil.DefaultAssemblyResolver();
            resolver.AddSearchDirectory(assemblyDirectory);
            using var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(assemblyPath, new Mono.Cecil.ReaderParameters { AssemblyResolver = resolver });
            foreach (var type in asm.MainModule.GetTypes())
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody) continue;
                    apiBefore += PublicApiContracts.FindViolations(method.Body).Sum(v => v.Count);
                    folded += UniTaskIlFolding.Run(method.Body);
                    apiAfter += PublicApiContracts.FindViolations(method.Body).Sum(v => v.Count);
                }
            }
            promoted = PromoteCrossTypeInlinedPrivates(asm.MainModule);
            if (folded == 0 && promoted == 0) return null;
            tempDir = Path.Combine(Path.GetTempPath(), "rewind-uc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string outDll = Path.Combine(tempDir, Path.GetFileName(assemblyPath));
            asm.Write(outDll);
            return outDll;
        }
        catch (Exception e)
        {
            log($"warning: unity-compat IL folding skipped: {e.GetType().Name}: {e.Message}");
            if (tempDir != null) { try { Directory.Delete(tempDir, true); } catch { } tempDir = null; }
            return null;
        }
    }

    /// <summary>Export an already recovered assembly without rerunning native analysis.</summary>
    public static DecompileResult ExportSource(string assemblyPath, string targetDirectory, DecompileOptions options)
    {
        var result = new DecompileResult();
        string fullPath = Path.GetFullPath(assemblyPath);
        string directory = Path.GetDirectoryName(fullPath)!;
        NameSanitizer? sanitizer = null;
        if (options.SanitizeNames)
        {
            var opened = new List<PEFile>();
            try
            {
                var main = new PEFile(fullPath);
                opened.Add(main);
                var readers = new List<MetadataReader> { main.Metadata };
                foreach (string sibling in Directory.EnumerateFiles(directory, "*.dll"))
                {
                    if (string.Equals(Path.GetFullPath(sibling), fullPath, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var pe = new PEFile(sibling);
                        opened.Add(pe);
                        readers.Add(pe.Metadata);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                    {
                        // Skip non-managed or unreadable sibling files.
                    }
                }
                sanitizer = new NameSanitizer(readers.ToArray());
            }
            finally
            {
                foreach (PEFile pe in opened) pe.Dispose();
            }
        }
        WriteSource(fullPath, directory, targetDirectory, result, options, sanitizer);
        if (sanitizer != null)
        {
            string map = Path.Combine(targetDirectory, "name-map.tsv");
            sanitizer.WriteMap(map);
            options.Log($"names:    {sanitizer.Written} names sanitized; map written to {map}");
        }
        return result;
    }

    /// <summary>Decompiles one rebuilt assembly into one C# file per top-level type.</summary>
    private static void WriteSource(string assemblyPath, string assemblyDirectory, string targetDirectory, DecompileResult result, DecompileOptions options,
        NameSanitizer? sanitizer)
    {
        Action<string> log = options.Log;
        using var sourceImage = new SourceFloatBoundaries(assemblyPath, options.PreserveFloatBoundaries);
        assemblyPath = sourceImage.AssemblyPath;
        if (sourceImage.Calls != 0)
            log($"source precision: {sourceImage.Calls} explicit rounding boundaries, {sourceImage.Negations} typed negations in temporary {Path.GetFileName(assemblyPath)}");
        string? unityCompatTempDir = null;
        if (options.UnityCompat)
        {
            string? patched = ApplyUnityCompatIlFolding(assemblyPath, assemblyDirectory, log, out unityCompatTempDir, out int utFolded, out int promotedPrivates, out int apiBefore, out int apiAfter);
            if (patched != null)
            {
                assemblyPath = patched;
                log($"unity-compat IL: folded {utFolded} UniTask sequence(s), promoted {promotedPrivates} cross-type private member(s); PublicApiContracts private-field refs {apiBefore} -> {apiAfter}");
            }
            else if (apiBefore > 0)
            {
                log($"unity-compat IL: folded 0 UniTask sequence(s); PublicApiContracts private-field refs {apiBefore}");
            }
        }
        try
        {
        List<(string File, FullTypeName Name)> types = [];
        // Whether the assembly has the markers' class with "Unset<T>" in it (see RefLocals).
        bool hasMarkers = false;
        int requestedTypesFound = 0;
        try
        {
            using var probe = new PEFile(assemblyPath);
            MetadataReader reader = probe.Metadata;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
            {
                TypeDefinition definition = reader.GetTypeDefinition(handle);
                if (!definition.GetDeclaringType().IsNil) continue; // nested types come with their parent
                string name = reader.GetString(definition.Name), ns = reader.GetString(definition.Namespace);
                // (The markers' own class is written too: source that names "__Rewind.Opaque" compiles with it.)
                if (name == "<Module>" || name == SourceFloatBoundaries.HelperName && ns.Length == 0) continue;
                if (name == "__Rewind" && ns.Length == 0)
                    hasMarkers = definition.GetNestedTypes().Any(n => reader.GetString(reader.GetTypeDefinition(n).Name) == "Unset`1");
                if (options.SourceTypes != null)
                {
                    bool requested = options.SourceTypes.Contains(ns.Length == 0 ? name : ns + "." + name);
                    if (requested) requestedTypesFound++;
                    else if (name != "__Rewind" || ns.Length != 0) continue;
                }
                // (Files are named as the source names the type: with legal names where those are asked for.)
                string Written(string part)
                {
                    if (sanitizer == null) return part;
                    int arity = part.IndexOf('`');
                    return arity > 0 ? sanitizer.Map(part[..arity]) + part[arity..] : sanitizer.Map(part);
                }
                string relative = Path.Combine(ns.Length == 0 ? "" : Path.Combine(ns.Split('.').Select(part => SafeName(Written(part))).ToArray()), SafeName(Written(name)));
                string unique = relative;
                for (int n = 2; !used.Add(unique); n++) unique = relative + "_" + n;
                types.Add((unique + ".cs", handle.GetFullTypeName(reader)));
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        {
            log($"warning: {Path.GetFileName(assemblyPath)} could not be opened for source output: {e.Message}");
            return;
        }

        if (options.SourceTypes != null && requestedTypesFound != options.SourceTypes.Count && options.MethodFilter == null)
            throw new InvalidDataException("one or more requested top-level source types were not found");
        Directory.CreateDirectory(targetDirectory);
        int errors = 0, iteratorsKept = 0, iteratorMethodsKept = 0, lambdaIteratorsKept = 0, closuresKept = 0, storageNamed = 0, hiddenDeclared = 0, hiddenNamed = 0,
            refLocalsGiven = 0, initializersMoved = 0, precisionUsed = 0, sourceTypes = 0;
        var sourceDiagnostics = new ConcurrentBag<(string File, SourceDiagnostic Diagnostic)>();
        var rvaFields = options.UnityCompat ? UnityCompatFixes.LoadRvaFields(assemblyPath) : null;
        var unityCompatReport = options.UnityCompat ? new UnityCompatReport() : null;
        var work = new ConcurrentQueue<(string File, FullTypeName Name)>(types);
        int workers = Math.Max(1, Math.Min(Environment.ProcessorCount, 1 + types.Count / 64));
        var threads = new List<Thread>();
        for (int w = 0; w < workers; w++)
        {
            var thread = new Thread(() =>
            {
                CSharpDecompiler decompiler;
                CSharpDecompiler? machines = null, closures = null, selective = null, qualified = null;
                var keptIterators = new HashSet<int>();
                var backingFields = new BackingFieldUses();
                bool machinesUsed = false, selectiveUsed = false;
                // (What DecompileTypeAsString writes with: the formatting of these settings, which NewDecompiler keeps.)
                var languageSettings = new DecompilerSettings(options.Language);
                CSharpFormattingOptions format = languageSettings.CSharpFormattingOptions;
                // (C# 14's "field": see BackingFieldUses.)
                bool fieldKeyword = languageSettings.FieldKeyword;
                try
                {
                    decompiler = NewDecompiler(assemblyPath, assemblyDirectory, options.Language, options.StateMachines, closures: options.RawClosures);
                }
                catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                {
                    log($"warning: C# decompiler could not load {Path.GetFileName(assemblyPath)}: {e.Message}");
                    return;
                }
                while (work.TryDequeue(out var item))
                {
                    string text;
                    bool failed = false;
                    try
                    {
                        SyntaxTree tree = decompiler.DecompileType(item.Name);
                        // An iterator whose rebuilt "yield return"s could never advance: the type is written with its
                        // state machines as classes instead (see IteratorCheck).
                        if (!options.StateMachines && !NoIteratorCheck)
                        {
                            List<int>? unfit = IteratorCheck.Unfit(tree);
                            bool inLambda = IteratorCheck.YieldsInAnonymousFunction(tree);
                            // Those methods alone as state machines, every other iterator as "yield return" still.
                            if (!NoSelectiveIterators && unfit != null && (unfit.Count != 0 || inLambda))
                            {
                                keptIterators.Clear();
                                keptIterators.UnionWith(unfit);
                                selective ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true, closures: options.RawClosures, keptIterators: keptIterators);
                                SyntaxTree chosen = selective.DecompileType(item.Name);
                                IteratorCheck.RemoveUnusedMachines(chosen);
                                if (IteratorCheck.Unfit(chosen) is { Count: 0 } && !IteratorCheck.YieldsInAnonymousFunction(chosen))
                                {
                                    tree = chosen;
                                    selectiveUsed = true;
                                    Interlocked.Add(ref iteratorMethodsKept, unfit.Count);
                                    if (inLambda) Interlocked.Increment(ref lambdaIteratorsKept);
                                }
                            }
                            // (Not settled that way: the whole type with its state machines as classes.)
                            if (!selectiveUsed && (unfit == null || unfit.Count != 0 || inLambda))
                            {
                                machines ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true, closures: options.RawClosures);
                                tree = machines.DecompileType(item.Name);
                                machinesUsed = true;
                                Interlocked.Increment(ref iteratorsKept);
                            }
                        }
                        // A closure class named and not written: the type with its closures as classes.
                        if (!NoClosureCheck && ClosureCheck.NamesMissingClosure(tree))
                        {
                            CSharpDecompiler with = selectiveUsed
                                ? NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true, closures: true, keptIterators: keptIterators)
                                : machinesUsed
                                ? NewDecompiler(assemblyPath, assemblyDirectory, options.Language, stateMachines: true, iteratorsOnly: true, closures: true)
                                : closures ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, options.StateMachines, closures: true);
                            tree = with.DecompileType(item.Name);
                            if (selectiveUsed) IteratorCheck.RemoveUnusedMachines(tree);
                            Interlocked.Increment(ref closuresKept);
                        }
                        machinesUsed = false;
                        selectiveUsed = false;
                        var (typesDeclared, typesNamed) = HiddenTypes.Apply(tree,
                            () => qualified ??= NewDecompiler(assemblyPath, assemblyDirectory, options.Language, options.StateMachines, usings: false));
                        Interlocked.Add(ref hiddenDeclared, typesDeclared);
                        Interlocked.Add(ref hiddenNamed, typesNamed);
                        if (!fieldKeyword) Interlocked.Add(ref storageNamed, backingFields.Apply(tree));
                        Interlocked.Add(ref initializersMoved, ConstructorInitializers.Apply(tree));
                        if (hasMarkers) Interlocked.Add(ref refLocalsGiven, RefLocals.Apply(tree));
                        FlattenNestedGuards.Apply(tree);
                        SimplifyGotos.Apply(tree);
                        CSharp9Fixes.Apply(tree);
                        if (options.UnityCompat) UnityCompatFixes.Apply(tree, rvaFields, unityCompatReport);
                        sanitizer?.Apply(tree);
                        var writer = new StringWriter();
                        tree.AcceptVisitor(new CSharpOutputVisitor(writer, format));
                        text = writer.ToString();
                    }
                    catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                    {
                        failed = true;
                        text = DecompileMemberwise(decompiler, item.Name, e, sanitizer, format);
                    }
                    if (MarkFailedMembers(ref text))
                    {
                        failed = true;
                        foreach (string evidence in RejectedMethodEvidence.Write(assemblyPath, targetDirectory, text))
                            log($"note: C# source rejected a member; original IL evidence: {evidence}");
                    }
                    IReadOnlyList<SourceDiagnostic> diagnostics = ReviewSource(text);
                    if (diagnostics.Count != 0) Interlocked.Increment(ref sourceTypes);
                    foreach (SourceDiagnostic diagnostic in diagnostics)
                        sourceDiagnostics.Add((item.File, diagnostic));
                    if (sourceImage.Calls != 0 && text.Contains(SourceFloatBoundaries.HelperName, StringComparison.Ordinal))
                        Interlocked.Exchange(ref precisionUsed, 1);
                    if (failed) Interlocked.Increment(ref errors);
                    if (options.UnityCompat && string.IsNullOrWhiteSpace(text)) continue;
                    string file = Path.Combine(targetDirectory, item.File);
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, text);
                }
            }, 256 << 20);
            thread.Start();
            threads.Add(thread);
        }
        foreach (Thread t in threads) t.Join();
        if (precisionUsed != 0) File.WriteAllText(Path.Combine(targetDirectory, SourceFloatBoundaries.HelperName + ".cs"), SourceFloatBoundaries.HelperSource);
        if (iteratorsKept != 0)
            log($"note:     {iteratorsKept} types written with their iterators as state machine classes: the C# decompiler's \"yield return\" for them could not advance");
        if (iteratorMethodsKept != 0)
            log($"note:     {iteratorMethodsKept} iterators written as the state machine class the compiler made of them: the C# decompiler's 'yield return' for them could not advance, or needed pointers");
        if (lambdaIteratorsKept != 0)
            log($"note:     {lambdaIteratorsKept} types have a lambda that creates an iterator's state machine itself (a pasted-in copy of the iterator's first statements); that class is written as well");
        if (closuresKept != 0)
            log($"note:     {closuresKept} types written with their lambdas and local functions as closure classes: a body named a closure class the C# decompiler left out");
        if (hiddenDeclared != 0)
            log($"note:     {hiddenDeclared} compiler-made types (state machines, closures) written out: the code names them and the C# decompiler had left them out");
        if (hiddenNamed != 0)
            log($"note:     {hiddenNamed} types in attributes named by the type itself: the C# decompiler had not found them by the name kept there");
        if (initializersMoved != 0)
            log($"note:     {initializersMoved} initializers that stood in constructors before the base class's constructor call written on their declarations");
        if (refLocalsGiven != 0)
            log($"note:     {refLocalsGiven} \"ref\" variables that are set on more than one way declared as referring to __Rewind.Unset<T>.Value first: C# has no declaration of one without a place");
        if (storageNamed != 0)
            log($"note:     {storageNamed} uses of an automatic property's storage written as the property (found by its accessor's code: its name does not say which property it belongs to)");
        if (unityCompatReport != null)
        {
            if (unityCompatReport.TotalRewrites != 0)
                log($"note:     {unityCompatReport.TotalRewrites} Unity/BCL/UniTask compatibility rewrites applied (--unity-compat)");
            var ucompatJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                schema = "mobwind.unity-compat/v1",
                assembly = Path.GetFileNameWithoutExtension(assemblyPath),
                total_rewrites = unityCompatReport.TotalRewrites,
                by_pass = unityCompatReport.Snapshot(),
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(targetDirectory, "unity-compat-report.json"), ucompatJson);
        }
        File.WriteAllText(Path.Combine(targetDirectory, "source-diagnostics.tsv"), SourceDiagnosticReport(sourceDiagnostics));
        lock (result)
        {
            result.Types += types.Count;
            result.TypesWithErrors += errors;
            result.SourceTypesWithDiagnostics += sourceTypes;
            result.SourceDiagnostics += sourceDiagnostics.Count;
        }
        }
        finally
        {
            if (unityCompatTempDir != null)
            {
                try { Directory.Delete(unityCompatTempDir, recursive: true); } catch { }
            }
        }
    }

    private static readonly bool NoClosureCheck = Environment.GetEnvironmentVariable("REWIND_NO_CLOSURE_CHECK") != null;
    private static readonly bool NoIteratorCheck = Environment.GetEnvironmentVariable("REWIND_NO_ITERATOR_CHECK") != null;
    /// <summary>The whole type as state machines where one iterator is not fit, as it was before single methods could be kept.</summary>
    private static readonly bool NoSelectiveIterators = Environment.GetEnvironmentVariable("REWIND_NO_SELECTIVE_ITERATORS") != null;

    private const string FailedMember = "// ILSpy could not decompile this member";

    /// <summary>
    /// A member the C# decompiler gave up on comes out as a body of comments: an empty method, which compiles and
    /// does nothing. That must not pass for recovered code, so the body is given the marker a gap has. True when
    /// there was such a member.
    /// </summary>
    private static bool MarkFailedMembers(ref string text)
    {
        if (!text.Contains(FailedMember, StringComparison.Ordinal)) return false;
        var sb = new StringBuilder(text.Length + 256);
        int at = 0;
        while (at < text.Length)
        {
            int end = text.IndexOf('\n', at);
            end = end < 0 ? text.Length : end + 1;
            ReadOnlySpan<char> line = text.AsSpan(at, end - at);
            ReadOnlySpan<char> trimmed = line.TrimStart();
            if (trimmed.StartsWith(FailedMember, StringComparison.Ordinal))
            {
                sb.Append(line[..(line.Length - trimmed.Length)]);
                sb.Append("__Rewind.Effect(\"the C# decompiler could not write this member: its code is in the rebuilt assembly only\");");
                sb.Append(line.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n");
            }
            sb.Append(line);
            at = end;
        }
        text = sb.ToString();
        return true;
    }

    /// <summary>
    /// When a whole type cannot be decompiled because one member trips the C# decompiler, decompile the members
    /// one by one so that a single bad method costs only itself.
    /// </summary>
    private static string DecompileMemberwise(CSharpDecompiler decompiler, FullTypeName name, Exception whole, NameSanitizer? sanitizer,
        CSharpFormattingOptions format)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"// The C# decompiler could not process this type as a whole ({whole.GetType().Name}); members follow one by one.");
        try
        {
            ITypeDefinition? type = decompiler.TypeSystem.MainModule.GetTypeDefinition(name);
            if (type == null) return sb.AppendLine("// type not found").ToString();
            sb.AppendLine($"// {type.FullName}");
            foreach (IMember member in type.Members)
            {
                if (member.MetadataToken.IsNil) continue;
                try
                {
                    if (sanitizer == null) sb.AppendLine(decompiler.DecompileAsString(member.MetadataToken));
                    else
                    {
                        SyntaxTree tree = decompiler.Decompile(member.MetadataToken);
                        sanitizer.Apply(tree);
                        var writer = new StringWriter();
                        tree.AcceptVisitor(new CSharpOutputVisitor(writer, format));
                        sb.AppendLine(writer.ToString());
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                {
                    string reason = (e.InnerException ?? e).Message.Split('\n')[0];
                    sb.AppendLine($"// {member.Name}: not decompiled ({reason})");
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        {
            sb.AppendLine("// " + e.Message.Split('\n')[0]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Runs method recovery on a dedicated 64 MiB-stack worker thread so opt-in per-method
    /// timeouts (<c>REWIND_METHOD_TIMEOUT_MS</c>) never corrupt a shared <see cref="MethodPipeline"/>
    /// or hit the thread-pool's small default stack.
    /// </summary>
    private sealed class TimedMethodRunner : IDisposable
    {
        private const int WorkerStackBytes = 64 << 20;
        private readonly Func<MethodPipeline> _createPipeline;
        private Thread? _thread;
        private AutoResetEvent? _request;
        private ManualResetEventSlim? _done;
        private volatile bool _stop;
        private MethodInst? _shared;
        private MethodDef? _method;
        private HMethod? _result;
        private Exception? _error;

        public TimedMethodRunner(Func<MethodPipeline> createPipeline) => _createPipeline = createPipeline;

        private void EnsureStarted()
        {
            if (_thread != null) return;
            _stop = false;
            var req = new AutoResetEvent(false);
            var done = new ManualResetEventSlim(false);
            _request = req;
            _done = done;
            var t = new Thread(() =>
            {
                MethodPipeline pipeline = _createPipeline();
                while (true)
                {
                    req.WaitOne();
                    if (_stop) return;
                    try
                    {
                        _result = _shared is { } open ? pipeline.Recover(open) : pipeline.Recover(_method!);
                        _error = null;
                    }
                    catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
                    {
                        _result = null;
                        _error = e;
                    }
                    finally
                    {
                        done.Set();
                    }
                }
            }, WorkerStackBytes)
            { IsBackground = true, Name = "recover-timed" };
            _thread = t;
            t.Start();
        }

        public (bool TimedOut, HMethod? Result, Exception? Error) Run(MethodInst? shared, MethodDef method, int timeoutMs)
        {
            EnsureStarted();
            _shared = shared;
            _method = method;
            _result = null;
            _error = null;
            _done!.Reset();
            _request!.Set();
            if (!_done.Wait(timeoutMs))
            {
                // Abandon the stuck thread and its forked pipeline so no future method shares mutable state with it.
                _stop = true;
                _thread = null;
                _request = null;
                _done = null;
                return (true, null, null);
            }
            return (false, _result, _error);
        }

        public void Dispose()
        {
            _stop = true;
            try { _request?.Set(); } catch { }
            try { _thread?.Join(200); } catch { }
            _thread = null;
        }
    }
}

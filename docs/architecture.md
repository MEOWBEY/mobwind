# Architecture & Roadmap

## Pipeline Architecture

1. **`Rewind.Core`** — Parses IL2CPP metadata (`v24–v39`), ELF/PE binaries, unwind tables, and runtime helper signatures. `NativeImage` provides lock-free O(log N) prefix-max-end overlap lookup for function ranges.
2. **`Rewind.Analysis`** — Lifts x64 and ARM64 native code to SSA IR, reconstructs structured exception handling, eliminates dead runtime guards, folds constructors and value-struct allocations, matches semantic ARM64 runtime helpers, and propagates bounded interprocedural facts and cross-function copy proofs in a deterministic fixed-point retry pass.
3. **`Rewind.Output`** — Emits rebuilt `.NET` assemblies (`assemblies/`) and C# 9 source (`src/`) with post-decompilation AST cleanup. Opt-in Unity compatibility rewrites live in `src/Rewind.Output/UnityCompat/` as focused partial classes emitting per-assembly `unity-compat-report.json`, plus cross-type inlined private member promotion inside `Decompiler.cs`.
4. **`Rewind.RoslynFixer`** — In-memory `Microsoft.CodeAnalysis.CSharp` fixed-point fixer using a real `SemanticModel` against unstripped Unity references (`CS0619`, `CS0122`, `CS0165`, `CS0266`, `CS0104`) with per-pass regression guards.
5. **`mobwind_kit/` & `mobwind.py`** — Orchestrates metadata preflight, assembly classification (`auto_detect.py`), SDK/UPM/ARM64 helper fingerprinting (`fingerprints.py`), Unity Editor reference resolution (`unity_refs.py`), Roslyn auto-fixing (`roslyn_fixer.py`), scene-to-script reachability (`reachability.py`), verified final-mile patching (`patch_loop.py`), Unity project skeleton export (`unity_skeleton.py`), semantic round-trip oracle (`oracle.py` + `tests/Rewind.SemanticOracle/`), `mobwind.report/v1` JSON schema, Markdown reports, and the offline zero-CDN HTML dashboard.
6. **`Rewind.Gui`** — Windows WPF Material 3 frontend wrapping `mobwind.py run` with live summary display and dashboard launching.

## Verification & Benchmarking

Compare any compiler or decompiler change across multiple targets before committing:

```powershell
python mobwind.py bench --compare <old-out> <new-out>
# or directly:
python scripts/compare-bench.py <old-out> <new-out> --base-log <old.log> --new-log <new.log> --top 15
```

Every change should satisfy:
- `dotnet build Rewind.slnx -c Release -p:TreatWarningsAsErrors=true` — **0 warnings, 0 errors**.
- **`Regressed: 0`** across benchmarked assemblies.
- Core unit and smoke suites in `tests/` pass (see `.github/workflows/recovery-checks.yml`).

## Roadmap

1. **Interprocedural Type & ABI Inference:** Propagate parameter, return, and byref field types (plus `MethodInfo*`/`RGCTX` provenance) across callers and callees to reduce remaining untyped gaps.
2. **Legacy Metadata (`v29`) & Generic Virtuals:** Expand coverage for older runtime helpers, `Action..ctor` folding, and generic virtual dispatch in serialization libraries.
3. **Zero-Error Unity C# Export:** Continue eliminating remaining Roslyn compile-error tails (`CS0122` inlined private fields, `CS1061` internal backing fields, `CS0117` stripped constants, and `CS0200` read-only property stores).
4. **Maintenance & Packaging:** Consolidate legacy micro-fixture projects under `tests/` and keep scripts thin wrappers over `mobwind_kit/`.

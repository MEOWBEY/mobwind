# Architecture & Future Roadmap

High-level technical notes on `mobwind`'s architecture, verification suite, and planned universal improvements.

## 1. Recovery Pipeline Overview

1. **Metadata & Binary Loading (`Rewind.Core`):** Parses IL2CPP metadata (v24–v39), ELF/PE binaries, unwind tables, and runtime helper signatures. `NativeImage` provides lock-free O(log N) prefix-max-end overlap lookup for function ranges.
2. **Native Lifting & IR Passes (`Rewind.Analysis`):** Lifts x64/ARM64 native code to SSA IR, reconstructs structured exception handling (`A64Lifter.Exceptions`, `MultiEntryTries`, `KeptPads`, `HandlerTries`), clones short acyclic `ThrowsOut` rethrow tails when shared across nested handlers, prunes unreachable constant-`Phi` branches (`DeadFinallyBranches`), and resolves stack promotion/splitting.
3. **Cross-Function Copy Proof & Retry (`ProgramAnalysis`, `MethodPipeline`, `Decompiler`):** Matches unlisted native helper copies against registered methods using complete ordered HIR + native call-multiset equality, caches unique unconditional proofs safely across threads, and runs a deterministic fixed-point retry pass in `Decompiler.Run` for any method calling a subsequently proven target.
4. **IL & C# 9 Export (`Rewind.Output`):** Emits rebuilt `.NET` assemblies (`assemblies/`) and Unity-compatible C# 9 source (`src/`) with post-decompilation AST fixes:
   - `FlattenNestedGuards` — linearizes deep bounds-check guard pyramids (`CS8078`).
   - `SimplifyGotos` — removes redundant `goto` chains, fallthrough jumps, dead labels, empty `else { }` blocks, inverts simple forward-skip guards, and inlines safe 1- and 2-statement terminators within matching scopes.
   - `CSharp9Fixes` — rewrites tuple-syntax object initializers (`new (T1, T2) { ... }`) to `global::System.ValueTuple<...>` and normalizes nullable targets inside `__ldftn(...)` diagnostics.
   - `RefLocals` — initializes multi-branch `ref` locals, rewrites invalid `(T)(ref x)` casts via `Unsafe.AsPointer` (`CS1525`), and drops stale default parameters before required parameters on compiler-generated local functions (`CS1737`).
   - `BodyEmitter.ReceiverCompanions` — places helpers exposing private/protected nested types inside a `NestedPrivate` holder (`CS0050`/`CS0051`) and preserves recovered bodies honestly when receiver-elided targets contain recovery markers.
5. **Offline Analysis & Unified Unity Tooling (`scripts/`):** `recover-unity-project.py` (single-command orchestrator with metadata preflight, optional AssetRipper integration, and `.asmdef` generation), benchmark comparison, gap bundles, P0–P3 recovery maps, enriched P0 context packs, two-pass Roslyn compile-readiness checks, and Unity import guides (`script-map.json`/`.tsv` + `scene-script-audit.json` supporting both `.cs.meta` script mode and deterministic MD4 `.dll.meta` DLL mode).

## 2. Core Verification Subset

Nine fast smoke/unit suites cover the core analysis invariants:

- `Rewind.Analysis.OutlinedCleanup.Tests`
- `Rewind.Analysis.RuntimeSizeOf.Tests`
- `Rewind.Analysis.VirtualDispatchProofs.Tests`
- `Rewind.Analysis.ParkedAddresses.Tests`
- `WiderGetterSmoke`
- `TypedInterfaceDispatchSmoke`
- `MetadataPhiJoinSmoke`
- `Arm64ArrayAccessSmoke`
- `Arm64ReturningIslandSmoke`

## 3. Planned Universal Improvements

1. **Global Interprocedural Type & ABI Inference:** Propagate parameter, return, and byref field types (plus caller `MethodInfo*` / `RGCTX` provenance) across callers and callees in a fixed-point pre-pass to reduce `Frame`, `UntypedBase`, `RuntimeExtent`, and `UnboxAny` gaps at their source.
2. **Legacy Metadata (`v29`) & Generic Virtual Recovery:** Expand coverage for older `v29` runtime helpers, `Action..ctor` folding, `GenericVirtual` dispatch in serialization libraries, and `MethodInvoker` / `MethodCode` lowering.
3. **Remaining C# Exporter Edge Cases:** Resolve third-party library Roslyn tails (`CS0122` inlined private BCL fields, `CS1061` internal backing fields like `List._items`, `CS0117` stripped `Math.PI` constants, and `CS0103` `__ldftn` diagnostics).
4. **Repository Maintenance:** Consolidate legacy micro-fixture `.csproj` projects under `tests/` and split the largest monolithic partial-class files incrementally.

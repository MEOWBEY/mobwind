# Architecture & Future Roadmap

High-level technical notes on `mobwind`'s architecture, verification suite, and planned universal improvements.

## 1. Recovery Pipeline Overview

1. **Metadata & Binary Loading (`Rewind.Core`):** Parses IL2CPP metadata (v24–v39), ELF/PE binaries, unwind tables, and runtime helper signatures. `NativeImage` provides lock-free O(log N) prefix-max-end overlap lookup for function ranges.
2. **Native Lifting & IR Passes (`Rewind.Analysis`):** Lifts x64/ARM64 native code to SSA IR, reconstructs structured exception handling (`A64Lifter.Exceptions`, `MultiEntryTries`, `KeptPads`, `HandlerTries`), clones short acyclic `ThrowsOut` rethrow tails when shared across nested handlers, prunes unreachable constant-`Phi` branches (`DeadFinallyBranches`), and resolves stack promotion/splitting.
3. **Cross-Function Copy Proof & Retry (`ProgramAnalysis`, `MethodPipeline`, `Decompiler`):** Matches unlisted native helper copies against registered methods using complete ordered HIR + native call-multiset equality, caches unique unconditional proofs safely across threads, and runs a deterministic fixed-point retry pass in `Decompiler.Run` for any method calling a subsequently proven target.
4. **IL & C# 9 Export (`Rewind.Output`):** Emits rebuilt `.NET` assemblies (`assemblies/`) and Unity-compatible C# 9 source (`src/`) with post-decompilation AST fixes:
   - `FlattenNestedGuards` — linearizes deep bounds-check guard pyramids (`CS8078`).
   - `RefLocals` — initializes multi-branch `ref` locals, rewrites invalid `(T)(ref x)` casts via `Unsafe.AsPointer` (`CS1525`), and drops stale default parameters before required parameters on compiler-generated local functions (`CS1737`).
   - `BodyEmitter.ReceiverCompanions` — places helpers exposing private/protected nested types inside a `NestedPrivate` holder (`CS0050`/`CS0051`).
5. **Offline Analysis & Import Tooling (`scripts/`):** Benchmark comparison, gap bundles, P0–P3 recovery maps, P0 context packs, two-pass Roslyn compile-readiness checks, and Unity import guides (`script-map.json` / `.tsv`).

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

1. **Cross-Game Validation Matrix:** Continuously benchmark across diverse Unity versions, third-party libraries, and compiler optimization levels to ensure improvements generalize cleanly.
2. **Global Interprocedural Type & ABI Inference:** Propagate parameter, return, and byref field types across callers and callees in a fixed-point pre-pass to reduce untyped frame and base-address gaps at their source.
3. **Remaining C# Exporter Edge Cases:** Handle explicit interface forwarding mismatches (`CS0535`) and additional compiler-generated patterns uncovered on new targets.
4. **Packed Aggregate / `Nullable<T>` Representation:** Improve modeling of multi-register composite structs and boxed value-type casts to eliminate the remaining `aggregate_scalar_operand` stubs.
5. **Incremental Recovery Cache & Test Consolidation:** Cache per-method recovery results keyed by lifted bytes + dependency ABIs, and consolidate legacy micro-fixture `.csproj` projects under `tests/`.
6. **External Asset-Pipeline Integration:** Keep `mobwind` core focused on code recovery while layering optional external tooling (e.g., AssetRipper script pairing and `.asmdef` generation) as a separate wrapper workflow.

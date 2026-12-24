# Architecture Notes, Pruning Candidates & Future Roadmap

An honest technical assessment of `mobwind` as of W9 (`ea0cceb`).

## 1. Is Pushing From 98.35% → 99%+ Possible and Worth It?

**Possible?** Yes. **Worth grinding blindly?** Only selectively.

- **98.35% → ~99.1% is very realistic** on Release ARM64 builds with 2–4 targeted, general compiler passes (`AsyncUniTaskMethodBuilder.SetException`, static extension copy nomination, `ExceptionStacks` infeasible-edge pruning, and `CatchContinuesInHandler` EH).
- **99.5%–100% hits steep diminishing returns**: the final ~0.5% is dominated by aggressive clang optimizations (cross-lifetime stack-slot reuse of unrelated structs, jump-threaded nested `try/catch/finally` funclets, packed `Nullable<T>` / closure structs inside single GPRs, and fully shared generic code where static type info is genuinely erased at compile time).
- **The right trade-off:** stop once P0/core gameplay/library code is clean, and spend effort on **compile-readiness, speed, and universal tooling** rather than chasing obscure dead branches in P3 methods.

## 2. What Can Be Removed or Simplified (Honest Tech Debt)

- **`src/Rewind.Analysis/Runtime/Arm64ClassInitializers.cs`**: Appears unused (only referenced by its own declaration). Confirm and delete.
- **`docs/integration/branches.md`** (117 KB): Large historical merge inventory from `kudeed`; archive or replace with a short summary.
- **`tests/` sprawl (260 `.csproj` projects)**: Inherited from `kudeed`; consolidating micro-smoke fixtures into grouped xUnit/NUnit or multi-case runners will cut restore/build/CI overhead dramatically.
- **Duplicate/overlapping proof passes**:
  - `Normalizer.InterfaceRegions.cs` rebuilds `new Cfg(_fn)` inside `Normalizer.cs`'s `guard < 64` loop — cache it once and invalidate only on block mutation.
  - `A64Lifter.KeptPads` (`PadStates`) adds **~17% wall time** on `Newtonsoft.Json` (`76.1 s → 63.0 s` with `REWIND_NO_PAD_STATES=1`) — gate it behind a cheap pre-check so methods without distinct pad setups skip the extra work.
- **Large monolithic files to split carefully over time**: `HirBuilder.Calls.cs` (3,900+ lines), `HirBuilder.Values.cs` (2,500+ lines), `Normalizer.cs` (2,400+ lines), `MethodPipeline.cs` (2,200+ lines).

## 3. High-Leverage Breakthrough Ideas (Universal Across All Games)

1. **Two-Pass Cross-Function Type & Helper Inference (Biggest Game-Changer):**
   - Today each method is recovered mostly in isolation. A lightweight **global pre-pass** over the call graph could:
     - Identify repeated unknown native helpers by their **caller-site argument types + return use** (automatically naming `AsyncUniTaskMethodBuilder.SetException`, `ContainerBuilderExtensions.Register`, etc. with zero signatures!).
     - Propagate exact **return types & `out`/byref parameter types** from callees back into callers (killing `load: address without a typed base` and `Frame value used as data` at the source).
     - Compute exact **argument liveness bitmasks** per function so callers never capture dead registers or dead `stk0..stk3` words into `StackSplitting`.
2. **Real Roslyn (`csc`) Closed-Loop Export & Recovery Map:**
   - Emit a minimal buildable `.csproj` / `asmdef` alongside `src/`, invoke Roslyn once after export, and attach **exact `CSxxxx` error codes and line numbers** to `recovery-map.json`. That turns "is it readable?" into "does it actually compile?" and tells humans/LLMs the exact minimum edits needed for a green build.
3. **E-Graph / Value-Lattice Struct & `Nullable<T>` Unpacking:**
   - Represent packed 64-bit/128-bit GPR values (like `Nullable<int>` or `<>c__DisplayClass` closure structs) as typed **lane-slice lattices** instead of failing with `aggregate_scalar_operand` stubs — eliminating the last class of `not_emitted` stubs across every modern C#/IL2CPP game.
4. **Infeasible-Path & Dead-Finally Elimination Before `StackSplitting`:**
   - Compiler-generated `finally` state switches (`m3 == 3` / `m3 == 0`) carry dead register values along impossible default edges (turning stale frame pointers into `Frame value used as data (%N Trunc)`). A small constant-range / unreachable-edge pruning pass before HIR wipes out both dead `undefined` leftovers and false frame escapes.
5. **IR-Level Structured `goto` Simplification:**
   - Running a clean control-flow structuring pass (or tuning `ICSharpCode.Decompiler` flags + removing redundant jump-to-jump blocks) dramatically reduces the `goto` count (`36,625` in `TrueLoop.Game`) and makes exported C# feel hand-written.
6. **Incremental / Cached Recovery:**
   - Hash each method's lifted native bytes + dependency ABIs so re-running `mobwind` after a small decompiler fix only re-recovers affected methods — cutting 16-minute iteration loops down to seconds.
7. **LLM-Ready Context Packs:**
   - Extend `build-recovery-map.py` to emit compact per-P0-method prompt packs (disassembly slice + reconstructed fields + callers + exact C# snippet + Roslyn error) so restoring any remaining stub takes one turn instead of manual digging.

## 4. Core Smoke Test Subset

All 9 core suites pass cleanly on Release builds (`0` warnings):
- `Rewind.Analysis.OutlinedCleanup.Tests`
- `TypedInterfaceDispatchSmoke`
- `MetadataPhiJoinSmoke`
- `Arm64ArrayAccessSmoke`
- `Arm64ReturningIslandSmoke`
- `Rewind.Analysis.RuntimeSizeOf.Tests`
- `Rewind.Analysis.VirtualDispatchProofs.Tests`
- `Rewind.Analysis.ParkedAddresses.Tests`
- `WiderGetterSmoke`

## 5. W10 Checkpoint (`feat/global-inference-and-compile-loop` @ `fcc6697`)

Completed and verified across all three assemblies (0 warnings, 0 regressions, 9/9 core smoke tests passing):

- **Two-pass Roslyn compile-readiness check** (`2a250b9`, `scripts/build-compile-check.py`): injects temporary IL2CPP-stripped BCL attribute shims (`StructLayout`, `LayoutKind`, `MethodImpl`, `MethodImplOptions`) inside `compile-check/` only and runs a second semantic pass excluding syntax-blocker files.
- **Universal private receiver companion holder** (`fcc6697`, `BodyEmitter.ReceiverCompanions.cs`): moves companions referencing `private`/`protected` nested types to a `NestedPrivate` holder — eliminated **all 7** `CS0050`/`CS0051` Roslyn errors (`TrueLoop.Game` Pass 2 semantic errors dropped `50 → 43`, leaving only `2` real exporter bugs: `1` `CS0535` + `1` `CS1737`, plus `32` stripped `[CreateAssetMenu]` `CS0617` and `9` cascades from excluded `Quips.cs`).
- **Universal complete-copy discovery** (`fcc6697`, `HirBuilder.CompleteCopies.cs`, `MethodPipeline.CompleteCopies.cs`): added `_completeCopyActiveAddresses` recursion guard, non-primitive value-type field owner nomination, and `ExpandSmallClassConstructorCalls` for single-block LSDA-free class `.ctor`s.
  - `0x20A5B00` (`VContainer.ContainerBuilderExtensions::Register`): `9 → 0` in `TrueLoop.Game`, `16 → 0` in `TrueLoop.Framework`.
  - `0x23B33FC` (`AsyncUniTaskMethodBuilder::SetException`): `20 → 13` in `TrueLoop.Game` (remaining hits are larger state machines where `Take(8)` or untyped context still skips nomination).

| Assembly | W9 (`c5d65ef`) | **W10 (`fcc6697`)** | Delta | Regressions | Time |
|---|---:|---:|---:|---:|---:|
| **`TrueLoop.Game`** | `23,619 / 24,016` (`98.35%`) | **`23,628 / 24,016` (`98.38%`)** | **`+9`** (`unidentified_native`: `88 → 77`) | **0** | **`981.3 s`** (`-27.4 s`) |
| **`TrueLoop.Framework`** | `10,913 / 11,222` (`97.25%`) | **`10,926 / 11,222` (`97.36%`)** | **`+13`** (`+15` incl. generics; `unidentified_native`: `72 → 58`) | **0** | **`138.5 s`** (`-21.2%`!) |
| **`Newtonsoft.Json`** | `3,585 / 3,735` (`95.98%`) | **`3,585 / 3,735` (`95.98%`)** | `0` | **0** | **`58.7 s`** (`-4.4%`) |

### Next Up (Not Started Yet)
1. **Global cross-function type & contract inference** (interprocedural fixed-point propagation for `load: address without a typed base` and `Frame value used as data`).
2. **Remaining Roslyn exporter fixes** (`1` `CS8078` in `Quips.cs`, `1` `CS0535`, `1` `CS1737`).
3. **Multi-register composite struct packing** (`PostBudget` / boxed `Nullable<int>`).

## 6. W11 Checkpoint (`feat/global-inference-and-compile-loop`)

Completed and verified (`0` warnings, `0` regressions on `Newtonsoft.Json` and `TrueLoop.Framework`, `9/9` core smoke tests passing):

- **`DeadFinallyBranches.cs`** (`src/Rewind.Analysis/Passes/DeadFinallyBranches.cs`, wired after `StackPromotion`, post-`StackSplitting` `StackPromotion`, and loop exit in `MethodPipeline.cs`): small-constant `Phi` narrowing along single-predecessor arms.
  - Verified **3/3** pure `TrueLoop.Game` targets drop to **0 gaps**: `AdContinueLog::UnderCap`, `AdContinueLog::UnderDailyCap`, `SmashFirebaseProjection::TryProject`.
  - **`Newtonsoft.Json`**: `3,585 → 3,587 / 3,735` (**`96.04%`**, **`+2`**, `0` regressions, `57.2 s` vs `58.7 s`; `Frame value used as data`: `55 → 54`, pure `6 → 5`).
  - **`TrueLoop.Framework`**: `10,926 → 10,927 / 11,222` (**`97.37%`**, **`+1`**, `0` regressions, `137.7 s` vs `138.5 s`; `Frame value used as data`: `112 → 109`, `load: indexed stack access`: `37 → 25`, `Memcpy`: `49 → 47`).
- **`RefLocals.cs`** (`CS1525` fix): unwraps `ParenthesizedExpression` and rewrites invalid `(T)(ref x)` casts to `(T)((global::System.UIntPtr)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref x))` — verified on `RefillArrival` and `ChaosPassSeasonEndStep`.
- **`SourceFloatBoundaries.Dispose()`**: guards Windows temp-DLL deletion against brief ILSpy reader handles (`IOException` / `UnauthorizedAccessException`).
- **Note on `A64Lifter.KeptPads`**: skipped a speculative pre-check after confirming its extra wall time comes from recovering multi-pad methods cleanly rather than failing early.

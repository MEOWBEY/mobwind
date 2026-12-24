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

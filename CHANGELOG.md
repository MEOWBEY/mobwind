# Changelog

## Wave 2 Overhaul: One-Click Architecture, Semantic Helpers & `+747` Recovered Methods

- **Constructor recovery (`ConstructorFolding.AllocateNullGuard.cs`, `ConstructorFolding.cs`):**
  - Eliminates provably dead `if (alloc == null) throw new NullReferenceException();` guards on `HTypeOp.Allocate` so downstream constructor folding succeeds even when `KeepCopyNullGuards` is active (`giantrush`: **`90.88% → 97.71%`**, **`+717`** methods, **`Regressed: 0`**).
  - Extends `Unifier.IsPlainArgument` / `Inert` / `ReadsMemory` to accept pure store-only value-type `HNewObject` arguments (e.g., `new Vector3(...)`), lifting `stackball` from **`98.68% → 99.46%`** (**`+10`** methods, only 7 gaps remaining).
- **Semantic ARM64 helper recognition (`src/Rewind.Analysis/Runtime/Arm64SemanticHelpers.cs`):**
  - Adds register-allocation- and BTI/NOP-independent fallback matchers for LL/SC `CompareExchange`, `Exchange`, and `GetInstanceFieldDataPointer` wired into `HelperShapes.Identify`.
- **Interprocedural non-negative length proof (`src/Rewind.Analysis/Recover/InterproceduralFacts.cs`, `HirBuilder.ArrayAllocation.cs`):**
  - Adds bounded, thread-safe, cycle-safe `ProgramAnalysis.Facts.IsProvenNonNegativeInt32` and direct IR-node `Op.Proj → Op.Call` inspection for `SzArrayNew` bounds (`flippyknife`: **`+13`**, `flipdiving`: **`+5`**, `shortcutrun`: **`+2`**, `Regressed: 0` across all 8 benchmark targets).
- **Modularized `UnityCompatFixes` (`src/Rewind.Output/UnityCompat/`):**
  - Split the 3,279-line monolith into 5 focused partial files (`UnityCompatFixes.cs`, `Members.cs`, `UniTask.cs`, `StructsAndVectors.cs`, `ExceptionsAndNative.cs`) with structured per-pass `UnityCompatReport` exported to `unity-compat-report.json`.
- **Unified One-Click CLI, schema & offline HTML dashboard (`mobwind_kit/`, `mobwind.py`, `scripts/mobwind.py`):**
  - Single-command `mobwind.py run` with automatic game-assembly classification (`auto_detect.py`), unified `mobwind.report/v1` schema (`mobwind-report.json`), `MOBWIND-REPORT.md`, and self-contained interactive `MOBWIND-DASHBOARD.html`.
  - Fixed `v39` 36-byte `img_stride` fallback in `scripts/probe-metadata.py`.
- **Upgraded WPF Material 3 desktop app (`src/Rewind.Gui`) & MCP server (`scripts/mobwind_mcp.py`):**
  - Added **One-Click** pipeline tab, `--unity-compat` toggle, `.asmdef` toggle, live readiness summary, and **Open Dashboard** button.
  - Expanded MCP server from 5 → 7 tools (`mobwind_run_pipeline`, `mobwind_read_report`).
- **New unit tests (all green under `-p:TreatWarningsAsErrors=true`):**
  - `tests/Rewind.Analysis.AllocateNullGuard.Tests` (8 assertions)
  - `tests/Rewind.Analysis.SemanticHelpers.Tests` (6 assertions)
  - `tests/Rewind.Analysis.InterproceduralFacts.Tests` (7 assertions)

## Zero-Dependency Pre-Unity Gates & MCP Server (`24bc28ec`)

- Added `scripts/probe-metadata.py` — stdlib-only `<0.5s` `global-metadata.dat` prober supporting `v24–v31` and Unity 6 `v39` packed 36-byte `Il2CppImageDefinition`.
- Added `scripts/scan-stale-and-decls.py` — structural sanity (`braces`, `goto`/labels, empty args), `stale_read_risk`, stub/`extern` audit, AST cleanup counts, and `--metadata` type-coverage diff.
- Added `scripts/mobwind-simplify-preview.py` — dry-run-by-default readability simplifier (`inline_decl_return`, `invert_empty_if_else`).
- Added `scripts/mobwind_mcp.py` — stdio JSON-RPC 2.0 MCP server exposing 5 tools (`mobwind_probe_metadata`, `mobwind_audit_runtime_bombs`, `mobwind_scan_stale_and_decls`, `mobwind_search_symbol`, `mobwind_read_slice`) with Windows UTF-8 BOM handling and `--self-test`.
- Added `--strict` P0 exit gate to `scripts/audit-runtime-bombs.py`.

## Universal Runtime, Async & Android IL2CPP Fixes (`f5ff5f46`, `58893a60`, `60752325`, `013228e5`, `f6d8f5dc`)

- **`RewriteAliasedBoolRefFlags` (`UnityCompatFixes.cs`):** rewrites aliased `ref *(flag ? ((SM*)1) : ((SM*)null))` + `Unsafe.AsPointer` patterns to plain `byte` locals.
- **`SelectedLiteralAddressLoad` (`Op.Phi` + `Op.Select`):** eliminates `ref *(string*)<addr>` C# / Clang IL2CPP `uintptr_t -> String_t*` compile errors (`HirBuilder.SelectedFields.cs`).
- **Small-struct `ArraySetAt` / `ArrayGetAt`:** handles invariant single-register `<= 8B` non-HFA value types (`CancellationToken[]`, `DateTime[]`, `Color32[]`).
- **Async & exception cleanup:** `RewriteCatchToBuilderSetException`, expanded `RewriteAsyncFinallyStateChecks`, `RewriteStackCheckFailBlocks`, `StripDeadCatchUndefinedSpills`, `RewriteCxxThrowBlocks`, `RewriteNativePaddingUndefinedWrites`, `RewriteDirectCatchRethrows`.
- **Android IL2CPP tooling:** added `scripts/check-android-cpp.py` (parallel Clang `-fsyntax-only` sweep + stripped `libil2cpp.so` smoke-link) and `scripts/templates/AndroidBuildRunner.cs` (Release `OptimizeSize` APK builder).
- **Post-AssetRipper repair:** added `scripts/post-assetripper-repair.py` and `scripts/templates/PostAssetRipperRepair.cs` (fixes Unity-reserved `*.framework` / `*.bundle` / `*.plugin` folders, missing `folderAsset: yes`, `catalog.bin` Addressables sync, Dynamic TMP `RGBA32 → Alpha8` atlases, and UI sprite importers).
- **Expanded `scripts/audit-runtime-bombs.py`:** detects `discarded_func_call`, `ref_string_addr`, `broken_async_finally`, `dropped_finally`, `event_remove_is_combine`, `event_add_is_remove`, `unity_event_null_listener`, `on_destroy_calls_add`, `unwrapped_enum_parse`, `app_is_editor_leak`, Localization `StringTable` key mismatches, Dynamic TMP `RGBA32` atlases, reserved folder names, and `PresentationOverrides` drift.

## Earlier Recovery & Exporter Milestones

- `StaticPartsPlace` (`HirBuilder.Values.cs`) — splits ARM64 LLVM-coalesced wide static `.cctor` stores (`strh` / `stur d` / `str q`).
- Shared-generic `Func<..., RefType>` delegate invokes and inline `Interlocked.Exchange<T>` (`2c8d0948`).
- `SimplifyGotos` (cuts redundant `goto`s by ~48% on representative game code), `FlattenNestedGuards`, `CSharp9Fixes`, `RefLocals` hoisting, and `SourceReviewDiagnostics` (`RWSRC012–RWSRC019`).
- Cross-function unconditional copy proof caching (`ProgramAnalysis.TryGetUnconditionalCopy`), ARM64 inline LL/SC `Interlocked.CompareExchange<T>`, `MultiEntryTries`, `KeptPads`, and `Arm64InterfaceInvoker` slot-shape matching.
- Unified orchestrator (`scripts/recover-unity-project.py`), `export-assetripper.ps1`, `remap-package-guids.py`, `build-gap-bundle.py`, `build-recovery-map.py`, `build-compile-check.py`, `build-unity-guide.py`, `export-p0-briefs.py`, `compare-bench.py`, and `templates/qa-crawler.cs`.

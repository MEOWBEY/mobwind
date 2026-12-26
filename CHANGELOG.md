# Changelog

All notable additions on the `feat/unified-unity-pipeline` branch (merged into `main`).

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

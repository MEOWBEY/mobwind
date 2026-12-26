# CLI & Scripts Reference

All scripts live under `scripts/`. Scripts marked **stdlib** run with Python 3.10+ and require neither `.NET` nor Unity.

## Zero-Dependency Analysis & Gates (stdlib)

| Script | Purpose | Example |
|---|---|---|
| `probe-metadata.py` | `<0.5s` `global-metadata.dat` prober (`v24–v31` and Unity 6 `v39` packed 36-byte `Il2CppImageDefinition`) | `python scripts/probe-metadata.py --metadata global-metadata.dat --filter Assembly-CSharp --json` |
| `scan-stale-and-decls.py` | Brace/`goto`/empty-arg checks, `stale_read_risk`, stub/`extern` audit, AST cleanup counts, and `--metadata` type-coverage diff | `python scripts/scan-stale-and-decls.py --scripts project/Assets/Scripts/Assembly-CSharp --metadata global-metadata.dat --assembly Assembly-CSharp.dll` |
| `audit-runtime-bombs.py` | Pre-Play-Mode / pre-build scanner for stub assemblies, `discarded_func_call`, `ref_string_addr`, async `finally`/`catch` bombs, event bugs, Localization mismatches, Dynamic TMP `RGBA32` atlases, and reserved folders (`--strict` exits `1` on P0 bombs) | `python scripts/audit-runtime-bombs.py --scripts project/Assets/Scripts --strict` |
| `mobwind-simplify-preview.py` | Dry-run-by-default readability simplifier (`inline_decl_return`, `invert_empty_if_else`; pass `--apply` to write) | `python scripts/mobwind-simplify-preview.py --scripts project/Assets/Scripts/Assembly-CSharp` |
| `mobwind_mcp.py` | Stdio JSON-RPC 2.0 MCP server exposing 5 tools (see [MCP Server](mcp-server.md)) | `python scripts/mobwind_mcp.py --self-test` |

## Recovery Orchestration & Benchmarking

| Script | Purpose |
|---|---|
| `recover-unity-project.py` | End-to-end orchestrator chaining preflight, `mobwind`, optional AssetRipper, diagnostics, `.asmdef`, and script audit |
| `build-gap-bundle.py` | Generates `gap-bundle.json` and `GAP-SUMMARY.md` (supports `--so <libil2cpp.so>` for ARM64 disassembly slices) |
| `build-recovery-map.py` | Builds `P0–P3` priority map with caller fan-in and marker counts |
| `build-compile-check.py` | Two-pass Roslyn check (and `--unity-project` check against real `Library/Bee/artifacts/*.dag/*.rsp`) |
| `build-unity-guide.py` | Generates `UNITY-IMPORT-GUIDE.md`, `script-map.json`/`.tsv`, and `scene-script-audit.json` |
| `export-p0-briefs.py` | Exports compact per-P0-method context packs with disassembly, callers, and Roslyn errors |
| `compare-bench.py` | Compares before/after recovery runs and wall times (`Regressed: 0` gate) |

## AssetRipper, Unity Repair & Android Build

| Script | Purpose |
|---|---|
| `export-assetripper.ps1` | Headless AssetRipper 2.0 helper posting explicit `POST /Settings/Update` values |
| `remap-package-guids.py` | Remaps package `m_Script` GUIDs inside `.unity`/`.prefab`/`.asset` YAML (`--dry-run` supported) |
| `post-assetripper-repair.py` | Fixes `*.framework` folders, missing `folderAsset: yes`, `catalog.bin` sync, TMP `Alpha8` atlases, and sprite importers |
| `check-android-cpp.py` | Parallel Clang `-fsyntax-only` sweep over `Library/Bee/Player*.dag.json` + stripped `libil2cpp.so` smoke-link |
| `templates/PostAssetRipperRepair.cs` | Unity Editor menu companion for `post-assetripper-repair.py` |
| `templates/AndroidBuildRunner.cs` | Release `OptimizeSize` Android APK builder |
| `templates/qa-crawler.cs` | Reusable automated Play Mode QA crawler |

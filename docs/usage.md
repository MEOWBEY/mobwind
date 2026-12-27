# Usage Guide

## Prerequisites

- **.NET 10 SDK** — builds `Rewind.slnx` and runs `rewind.dll`.
- **Python 3.10+** — runs `mobwind.py` and all stdlib-only analysis/audit tools.
- Optional: `capstone` and `pyelftools` for ARM64 disassembly slices in gap reports.

## Build & Install

```powershell
# Build solution (warnings treated as errors)
dotnet build Rewind.slnx -c Release -p:TreatWarningsAsErrors=true

# Optional: install `mobwind` command onto PATH (with disassembly extras)
pip install -e ".[disasm]"
```

Build outputs:
- CLI: `src/Rewind.Cli/bin/Release/net10.0/rewind.dll`
- Lab tool: `src/Rewind.Lab/bin/Release/net10.0/rewind-lab.dll`
- Desktop GUI (Windows): `src/Rewind.Gui`

## Unified CLI (`mobwind.py`)

Run from the repository root with `python mobwind.py <command>` (or `mobwind <command>` if installed with `pip install -e .`).

| Command | Purpose | Example |
|---|---|---|
| `run <input>` | Full pipeline: metadata preflight, assembly auto-selection, C# 9 `--unity-compat` decompile, `.asmdef`, diagnostics, quality gates, `mobwind-report.json`, `MOBWIND-REPORT.md`, and `MOBWIND-DASHBOARD.html` | `python mobwind.py run game.apk -o out --open-dashboard` |
| `probe <input>` | Fast (`<0.5s`) metadata probe classifying assemblies (`game`, `third_party_sdk`, `unity`, `bcl`) | `python mobwind.py probe game.apk --json` |
| `audit <dir>` | Zero-dependency quality gates + report and dashboard generation on an existing folder | `python mobwind.py audit out --strict` |
| `repair --project <dir>` | Post-AssetRipper Unity project repair (`catalog.bin`, reserved folders, TMP `Alpha8`, sprites) | `python mobwind.py repair --project ./proj --catalog-bin catalog.bin` |
| `reachability <out>` | Scene-to-script BFS reachability graph ranking active vs dead-code errors (`REACHABILITY.md`) | `python mobwind.py reachability out --assembly Assembly-CSharp` |
| `patch plan <out>` | Build compact micro-context queue for remaining error files (`patches/PATCH-QUEUE.md`) | `python mobwind.py patch plan out` |
| `patch verify <out>` | Machine-verify a proposed `.cs` patch with Roslyn + P0 bomb gate (auto-rollback unless accepted + `--apply`) | `python mobwind.py patch verify out --file Ball.cs --patch Ball.fixed.cs --apply` |
| `fix <out>` | Run in-memory Roslyn `SemanticModel` fixed-point fixer (`CS0619`, `CS0122`, `CS0165`, `CS0266`, `CS0104`) | `python mobwind.py fix out --unity-editor auto` |
| `fingerprint <input>` | Detect UPM packages & SDKs, generate `suggested-manifest.json`, and learn/match ARM64 helper hashes | `python mobwind.py fingerprint game.apk -o out` |
| `export-project <out>` | Generate a ready-to-open Unity project skeleton (`ProjectSettings/`, `Packages/manifest.json`, `MobwindStatusWindow.cs`) | `python mobwind.py export-project out --dest ./UnityProj` |
| `oracle` | Run semantic round-trip oracle (`OracleCorpus.dll` → decompile → recompile → compare behavior) | `python mobwind.py oracle` |
| `bench --compare <a> <b>` | Compare two recovery runs (`Regressed: 0` gate) | `python mobwind.py bench --compare baseline after` |
| `mcp [--self-test]` | Launch the local stdio MCP server (see [MCP Server](mcp.md)) | `python mobwind.py mcp --self-test` |

`mobwind.py run` and `build-compile-check.py` support `--unity-editor auto|none|<path>` (default `auto` in `run`) to compile against real unstripped `netstandard2.1` and `UnityEngine*.dll` references from an installed Unity Editor instead of stripped IL2CPP DLLs.

## Desktop GUI (`Rewind.Gui`)

Launch the Windows desktop app to run the same one-click workflow visually:
- Select an APK, bundle, or extracted folder on the **One-Click** tab.
- Toggle `--unity-compat` and `.asmdef` generation as needed.
- View the live readiness summary from `mobwind-report.json` and click **Open Dashboard** to inspect diagnostics in the browser.

## Low-Level `rewind.dll` CLI

Invoke `rewind.dll` directly for targeted decompilation or re-export:

```powershell
# Decompile a single assembly to IL + C# 9 + diagnostics
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll decompile <input> `
  --assembly <AssemblyName> --csharp 9 --sanitize-names -o <out-dir>

# Re-export C# only from an already-recovered assembly with Unity compatibility rewrites
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll source <out-dir>/assemblies/<AssemblyName>.dll `
  --csharp 9 --sanitize-names --unity-compat -o <out-dir>
```

| Option / Env Var | Purpose |
|---|---|
| `--unity-compat` | Enable opt-in AST rewrites for Unity/IL2CPP compilation (emits `unity-compat-report.json`) |
| `--retry-incomplete <path>` | Incremental SHA-256-verified retry from a prior `recovery-evidence.jsonl` |
| `--method-filter <substr>` | Decompile only methods matching a substring |
| `REWIND_METHOD_TIMEOUT_MS` | Per-method timeout in ms on a 64 MiB-stack worker thread (e.g. `30000`) |
| `REWIND_SLOW_METHOD_MS` | Log methods exceeding a duration threshold in ms (e.g. `5000`) |

## Underlying Scripts (`scripts/`)

All legacy scripts remain available and backward-compatible. Scripts marked **(stdlib)** need no `.NET` or Unity.

| Script | Purpose |
|---|---|
| `probe-metadata.py` **(stdlib)** | Fast `global-metadata.dat` prober (`v24–v39`) |
| `scan-stale-and-decls.py` **(stdlib)** | Structural checks, `stale_read_risk`, stub/`extern` audit, and metadata type-coverage diff |
| `audit-runtime-bombs.py` **(stdlib)** | Scans for stub assemblies, runtime/C++ bombs, async/event bugs, and AssetRipper hazards (`--strict` exits `1` on P0) |
| `mobwind-simplify-preview.py` **(stdlib)** | Dry-run readability simplifier (pass `--apply` to write changes) |
| `mobwind_mcp.py` **(stdlib)** | Stdio JSON-RPC 2.0 MCP server (7 tools) |
| `recover-unity-project.py` | Legacy orchestrator script (superseded by `mobwind.py run`) |
| `build-gap-bundle.py` | Generates `gap-bundle.json` and `GAP-SUMMARY.md` (with optional `--so` disassembly slices) |
| `build-recovery-map.py` | Ranks incomplete methods into `P0–P3` by severity and caller fan-in |
| `build-compile-check.py` | Two-pass Roslyn compile check (supports `--unity-project` with Unity's real `.rsp` files) |
| `build-unity-guide.py` | Generates `UNITY-IMPORT-GUIDE.md`, `script-map.json`/`.tsv`, and `scene-script-audit.json` |
| `export-p0-briefs.py` | Exports compact per-P0-method context packs with disassembly, callers, and Roslyn errors |
| `compare-bench.py` | Compares before/after recovery runs and wall times (`Regressed: 0` gate) |
| `export-assetripper.ps1` | Headless AssetRipper 2.0 helper posting explicit `POST /Settings/Update` options |
| `remap-package-guids.py` | Remaps `m_Script` GUIDs in `.unity`/`.prefab`/`.asset` YAML (`--dry-run` supported) |
| `post-assetripper-repair.py` | Repairs reserved folders, `.meta` files, `catalog.bin`, TMP `Alpha8` atlases, and sprite importers |
| `check-android-cpp.py` | Parallel Clang `-fsyntax-only` sweep over `Library/Bee/Player*.dag.json` + smoke-link |

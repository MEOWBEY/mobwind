<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/rewind-banner-dark.svg">
    <img alt="mobwind — Unity IL2CPP Decompiler" src="assets/rewind-banner.svg" width="100%">
  </picture>
</p>

# mobwind

`mobwind` is a correctness-first Unity IL2CPP decompiler fork of [Rewind IL2CPP Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler). It recovers `.NET` assemblies with real IL method bodies, Unity-ready **C# 9** source, and structured diagnostics from standard, unencrypted IL2CPP builds (`GameAssembly.dll`, `libil2cpp.so`, or `UnityFramework`) and `global-metadata.dat`.

> **Scope:** Supports standard, unencrypted IL2CPP builds (metadata `v24–v39`) only. No decryption, memory dumping, DRM circumvention, or anti-cheat bypass features are included.

## Features

- **High ARM64 & Unity 6 recovery:** Recovers 97.7%–100% of method bodies across tested Android ARM64 builds (`v29–v39`).
- **One-click CLI & offline dashboard:** `mobwind.py run` handles metadata preflight, assembly auto-selection, UPM/SDK fingerprinting, decompilation, `.asmdef` generation, in-memory Roslyn auto-fixing (`Rewind.RoslynFixer`), reachability ranking, quality gates, and renders `MOBWIND-DASHBOARD.html`.
- **Desktop GUI (`Rewind.Gui`):** Windows Material 3 app with a One-Click workflow tab, `--unity-compat` toggle, readiness summary, and dashboard launcher.
- **Unity-ready C# 9 export (`--unity-compat` + `Rewind.RoslynFixer`):** Opt-in AST/IL normalizations plus a `SemanticModel`-driven fixed-point fixer verified against real Unity Editor references (`--unity-editor auto`) and a 15-case semantic round-trip oracle (`mobwind.py oracle`).
- **Zero-dependency quality gates & 12-tool MCP server:** Stdlib-only Python scanners, Unity project skeleton export (`export-project`), verified patch loop (`patch verify`), and a 12-tool stdio MCP server for AI coding agents.

## Quick Start

Requires the **.NET 10 SDK** and **Python 3.10+** (optional: `pip install -e ".[disasm]"` for `mobwind` on `PATH` and ARM64 disassembly slices).

```powershell
# 1. Build
dotnet build Rewind.slnx -c Release

# 2. One-click decompile, audit, and open the interactive dashboard
python mobwind.py run <apk-or-folder> -o <out-dir> --open-dashboard

# 3. Fast metadata probe and assembly classification
python mobwind.py probe <apk-or-folder>
```

## Benchmarks (Android ARM64)

| Target | Methods | Recovered |
|---|---:|---:|
| Unity 6 (`v39`) networking | 2,434 | **100.00%** |
| Metadata `v31` arcade | 1,291 | **99.46%** |
| Metadata `v31.1` runner | 7,656 | **98.96%** |
| Metadata `v31` action | 5,800 | **98.74%** |
| Metadata `v29.1` physics | 5,585 | **98.69%** |
| Unity 6 (`v39`) DOTween | 703 | **98.29%** |
| Metadata `v31.1` EasySave3 | 1,135 | **97.97%** |
| Metadata `v29` runner | 10,492 | **97.71%** |

## Supported Inputs

| Platform | Input | Types & `dump.cs` | Method Bodies |
|---|---|---|---|
| Windows x64 | Folder, `.exe`, or `GameAssembly.dll` | Yes | Yes |
| Android ARM64 (`arm64-v8a`) | APK, XAPK, APKS, AAB, or `libil2cpp.so` | Yes | Yes |
| Android 32-bit ARM / x86 | Same | Yes | Placeholders |
| Linux / macOS / Android `x86_64` | Same | Yes | Placeholders |
| iOS / macOS (Mach-O) | IPA or `UnityFramework` | Untested | Untested |

## Documentation

| Document | Contents |
|---|---|
| [Usage Guide](docs/usage.md) | Installation, unified CLI, GUI, low-level `rewind` flags, and scripts |
| [Unity Recovery](docs/unity-recovery.md) | End-to-end AssetRipper repair, triage (`P0–P3`), QA, and Android IL2CPP builds |
| [MCP Server](docs/mcp.md) | Connecting `mobwind`'s 12-tool stdio MCP server to AI agents |
| [Architecture](docs/architecture.md) | Compiler pipeline, verification suite, benchmarks, and roadmap |
| [Changelog](CHANGELOG.md) | Release and engineering history |

## License & Attribution

Derived from [ratman-bit/Rewind-IL2CPP-Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) and [kudeed/Rewind-IL2CPP](https://github.com/kudeed/Rewind-IL2CPP). Licensed under the **Apache License 2.0** — see [LICENSE](LICENSE).

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/rewind-banner-dark.svg">
    <img alt="mobwind — Rewind IL2CPP Decompiler fork" src="assets/rewind-banner.svg" width="100%">
  </picture>
</p>

# mobwind

`mobwind` is a correctness-first Unity IL2CPP decompiler fork of [Rewind IL2CPP Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) (incorporating [kudeed/Rewind-IL2CPP](https://github.com/kudeed/Rewind-IL2CPP)). It recovers `.NET` assemblies with real IL method bodies, Unity-ready **C# 9** source, and structured diagnostic maps from standard, unencrypted IL2CPP builds (`GameAssembly.dll`, `libil2cpp.so`, or `UnityFramework`) and `global-metadata.dat`.

> **Scope:** `mobwind` only processes standard, unencrypted IL2CPP builds (metadata `v24–v39`). It does not include decryption, memory dumping, DRM circumvention, or anti-cheat bypass features.

---

## Highlights

- **High ARM64 & Unity 6 (`v39`) recovery:** recovers up to **98.48%–100.00%** of method bodies across production Unity 6 / metadata `v29–v39` Android ARM64 targets.
- **Unified Unity pipeline:** single-command orchestration (`scripts/recover-unity-project.py`) covering metadata preflight, decompilation, gap bundles, `P0–P3` triage maps, two-pass Roslyn checks, AssetRipper repair, and Android IL2CPP C++ syntax sweeps.
- **Zero-dependency pre-Unity tooling:** Python stdlib scripts for `<0.5s` metadata probing, structural/stale-read/type-coverage audits, strict runtime-bomb gates, and safe readability previews.
- **Local MCP server:** stdio JSON-RPC 2.0 server (`scripts/mobwind_mcp.py`) exposing 5 tools directly to AI coding agents.
- **Opt-in `--unity-compat` mode:** targeted AST rewrites for IL2CPP-internal BCL, `UniTask`, `PrimeTween`, async `finally`/`catch`, and raw-pointer idioms without altering default-mode regression behavior.

---

## Benchmarks (Android ARM64, Metadata v29–v39)

| Target | Upstream (`080ff4c`) | `kudeed` (`5e2c3c39`) | **`mobwind`** |
|---|---:|---:|---:|
| Unity 6000.3.22f1 (`v39`) primary game (`24,016`) | 80.93% | 92.57% | **98.48% (`23,652`)** |
| Unity 6000.0.82f1 (`v31.1`) `Assembly-CSharp` (`16,180`) | 95.45%\* | 98.08%\* | **99.07% (`16,029`)** |
| Metadata `v31.1` runner (`7,656`) | 85.08%\* | 94.25%\* | **98.93% (`7,574`)** |
| Metadata `v31.1` action (`5,800`) | 68.41%\* | 96.93%\* | **98.52% (`5,714`)** |
| Metadata `v31.1` arcade (`1,291`) | 93.73%\* | 97.37%\* | **98.68% (`1,274`)** |
| Metadata `v29.1` physics (`5,585`) | 91.12%\* | 97.94%\* | **98.12% (`5,480`)** |
| Metadata `v29` runner (`10,492`) | 51.40%\* | 90.45%\* | **90.88% (`9,535`)** |
| Unity 6000.3.12f1 (`v39`) networking (`2,434`) | 94.62% | 97.29% | **100.00% (`2,434`)** |
| Unity 6000.3.12f1 (`v39`) `DOTween` (`703`) | 96.73%\* | 95.45%\* | **98.29% (`691`)** |
| Unity 6000.0.82f1 (`v31.1`) `EasySave3` (`1,135`) | 88.46%\* | 94.98%\* | **97.97% (`1,112`)** |

*\*Upstream and `kudeed` hit an unhandled Windows `IOException` during C# export on those runs; `mobwind` exited `0` cleanly on every target.*

---

## Quick Start

Requires the **.NET 10 SDK** and **Python 3.10+** (optional: `capstone` + `pyelftools` for ARM64 disassembly slices).

```powershell
# 1. Build
dotnet build Rewind.slnx -c Release

# 2. Recover an assembly + diagnostics + Unity guide
python scripts/recover-unity-project.py `
  --input <apk-or-folder> --out <out-dir> --assembly <AssemblyName> `
  --emit-asmdef --assetripper-export <optional-ExportedProject>

# 3. Run zero-dependency pre-Unity checks (no .NET or Unity required)
python scripts/probe-metadata.py --metadata global-metadata.dat --json
python scripts/scan-stale-and-decls.py --scripts <out-dir>/src/<AssemblyName> --metadata global-metadata.dat --assembly <AssemblyName>.dll
python scripts/audit-runtime-bombs.py --scripts <project>/Assets/Scripts --strict
```

---

## Supported Inputs

| Build | Input | Types & `dump.cs` | Method Bodies |
|---|---|---|---|
| Windows x64 | Game folder, `.exe`, or `GameAssembly.dll` | Yes | Yes |
| Android ARM64 (`arm64-v8a`) | APK, XAPK, APKS, AAB, or `libil2cpp.so` | Yes | Yes |
| Android 32-bit ARM / x86 | Same | Yes | Placeholders |
| Linux / macOS / Android `x86_64` | Same | Yes | Placeholders |
| iOS / macOS (Mach-O) | IPA or `UnityFramework` | Untested | Untested |

---

## Documentation

| Document | Contents |
|---|---|
| [Getting Started](docs/getting-started.md) | Build instructions, CLI usage, timeouts, and incremental recovery |
| [Unity Pipeline](docs/unity-pipeline.md) | End-to-end `mobwind` + AssetRipper repair, QA crawler, and Android IL2CPP builds |
| [CLI & Scripts Reference](docs/cli-and-scripts.md) | Every script in `scripts/`, flags, and pre-Unity quality gates |
| [MCP Server](docs/mcp-server.md) | Connecting `scripts/mobwind_mcp.py` to AI coding agents |
| [Recovery Workflow](docs/RECOVERY-WORKFLOW.md) | Triage order, `P0–P3` definitions, and `__Rewind.*` markers |
| [Architecture & Roadmap](docs/ARCHITECTURE-AND-ROADMAP.md) | Compiler internals and planned work |
| [Changelog](CHANGELOG.md) | Detailed branch history of compiler passes and tooling |

---

## Attribution & License

Derived from [ratman-bit/Rewind-IL2CPP-Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) and [kudeed/Rewind-IL2CPP](https://github.com/kudeed/Rewind-IL2CPP). Licensed under the **Apache License 2.0** — see [LICENSE](LICENSE).

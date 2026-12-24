<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/rewind-banner-dark.svg">
    <img alt="mobwind — Rewind IL2CPP Decompiler fork" src="assets/rewind-banner.svg" width="100%">
  </picture>
</p>

# mobwind

**`mobwind`** is a general-purpose, correctness-first fork of [Rewind IL2CPP Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) combining upstream `ratman-bit/Rewind-IL2CPP-Decompiler` (`ceb8ac02`) and `kudeed/Rewind-IL2CPP` (`5e2c3c39`) with general ARM64/IL2CPP recovery improvements, zero-warning builds, cross-assembly verification, and offline **Recovery Map** tooling for humans and LLMs.

When Unity builds a game with IL2CPP, it converts C# to C++, compiles that to native code, and discards the original `.NET` assemblies. `mobwind` works backward from the native binary (`GameAssembly.dll`, `libil2cpp.so`, or `UnityFramework`) and `global-metadata.dat` to rebuild `.NET` assemblies with real IL method bodies, Unity-ready **C# 9** source, and a prioritized map of anything still left to restore.

> **Design rule:** Every recovery improvement in `mobwind` is strictly general, semantically sound compiler/decompiler logic — **zero game-specific hacks, zero hidden gaps, and zero build warnings**.

---

## Verified Benchmarks

Measured on a real Unity `6000.3.22f1` Android ARM64 IL2CPP build (metadata v39, 141 assemblies, 22,638 types, 170,228 methods, `libil2cpp.so` 80.4 MB):

### Primary Assembly (`TrueLoop.Game`, 24,016 native bodies)

| Build | Commit | Complete / Total | % | Gaps | Stubs | Warnings | Recover Time |
|---|---|---:|---:|---:|---:|---:|---:|
| Upstream `0.1.350-exp` | `ceb8ac02` | 19,437 / 24,016 | 80.93% | 4,579 | 0 | — | 91.5 s |
| `kudeed` `v0.3.127` | `5e2c3c39` | 22,232 / 24,016 | 92.57% | 1,695 | 89 | — | 480.7 s |
| `mobwind` W3 | `c41da88` | 23,064 / 24,016 | 96.04% | 938 | 14 | 0 | 469.5 s |
| `mobwind` W6 | `392a653` | 23,565 / 24,016 | 98.12% | 445 | 6 | 0 | 1,042.2 s |
| `mobwind` W8 | `5a24448` | 23,603 / 24,016 | 98.28% | 407 | 6 | 0 | 1,002.0 s |
| **`mobwind` W9** | **`c72941e`** | **23,619 / 24,016** | **98.35%** | **391** | **6** | **0** | **1,008.7 s** |

- **`+4,182`** methods recovered over upstream (`+17.42%`)
- **`+1,387`** methods recovered over `kudeed` (`+5.78%`)
- **`+555`** methods recovered over W3 (`+2.31%`), **`0` regressions vs W8**

### Cross-Assembly Generalization Proof (W9)

| Assembly | Earlier Baseline | **mobwind W9** | Delta | Regressions | Recover Time |
|---|---|---:|---:|---:|---:|
| `TrueLoop.Framework` | 10,881 / 11,222 (`96.96%`, `f49077e`) | **10,913 / 11,222 (97.25%)** | **+33** | **0** | 175.8 s |
| `Newtonsoft.Json` | 3,494 (`93.55%`, W3) / 3,581 (`f49077e`) | **3,585 / 3,735 (95.98%)** | **+4** vs `f49077e` (**+91** vs W3) | **0** | **61.4 s** |

### Exported Unity C# 9 Source Quality (`--csharp 9 --sanitize-names`)

- **`1,470` `.cs` files** (`1,123,545` lines)
- **`1,214 / 1,470` (`82.6%`)** completely free of `__Rewind.*` markers
- **`0`** `NotImplementedException` placeholders, **`0`** brace mismatches, **`0`** `TODO`s
- Self-contained marker helper emitted automatically (`__Rewind.cs`, `__RewindPrecision.cs`)

### Codebase Footprint

| Fork | Files in `src/` | Delta vs Upstream |
|---|---:|---|
| Upstream `ceb8ac02` | 197 `.cs` | baseline |
| `kudeed` `5e2c3c39` | 759 `.cs` | `+85,450 / -13,210` |
| `mobwind` W9 (`ea0cceb`) | 794 `.cs` (`145,127` lines) | `+4,295 / -215` vs `kudeed` |

---

## Key Improvements Over Upstream & `kudeed`

- **ARM64 Interface & Delegate Recovery:** Structural `Arm64InterfaceInvoker` recognition with exact AAPCS64 slot shapes (stripping leaked stack captures before `StackSplitting`), shared-generic `Action`/`Func` invoke ABIs, dynamic `Il2CppClass` offsets across Unity versions, and uniform-scope interface bridge splitting.
- **Generic Memory & Field Access:** `Arm64GenericFieldGetterShape` RGCTX lowering, closed `GenericInstSig` / `SzArraySig` covariance in `WiderGetterResult` (`List<T>` / `T[]` → `IReadOnlyList<T>`, `Dictionary<K,V>` → `IReadOnlyDictionary<K,V>`), and fresh object-array element provenance.
- **ARM64 Lifting, Math & Exceptions:** `VecKind.Rev32`, narrowed and pre-shifted Granlund-Montgomery `ConstantDivisions`, multi-entry try region carving (`A64Lifter.MultiEntryTries`), kept landing-pad routing (`A64Lifter.KeptPads`), non-block catch header tracing, and `ClassInitDiamond` cleanup.
- **Performance:** Lock-free O(log N) prefix-max-end binary search for `FunctionTable` overlaps (`NativeImage.cs`) and `_uses`-indexed `FrameSelects` lookups.
- **Universal Recovery Tooling (`scripts/`):**
  - `compare-bench.py` — UTF-16LE-safe benchmark, regression, and wall-time comparator.
  - `build-gap-bundle.py` — offline JSON/Markdown gap bundle with metadata tokens, ARM64 disassembly slices, recipes, and grouped shared unidentified native targets.
  - `build-recovery-map.py` — game-agnostic **P0–P3** priority map with `"Can it work without it?"` verdicts, Mermaid roadmap, C# fan-in, and `__Rewind.*` marker audit.

---

## What It Reads

| Build | Input | Types & `dump.cs` | Method Bodies |
|---|---|---|---|
| Windows x64 | game folder, `.exe`, or `GameAssembly.dll` | yes | yes |
| Android ARM64 (`arm64-v8a`) | APK, XAPK, APKS, AAB, or `libil2cpp.so` | yes | yes |
| Android 32-bit ARM / x86 | same | yes | placeholders |
| Linux / macOS / Android `x86_64` | same | yes | placeholders (non-Win64 ABI) |
| iOS / macOS (Mach-O) | IPA or `UnityFramework` | untested | untested |

`mobwind` only reads standard, unencrypted IL2CPP builds (metadata v24–v39). It contains no decryption, memory dumping, or anti-cheat bypass features.

---

## Building

Requires the **.NET 10 SDK** (and Python 3.10+ for the optional offline analysis scripts; Capstone + `pyelftools` enable ARM64 disassembly slices in `build-gap-bundle.py`).

```powershell
dotnet build Rewind.slnx -c Release
```

The CLI builds to `src/Rewind.Cli/bin/Release/net10.0/rewind.dll` and the lab tool to `src/Rewind.Lab/bin/Release/net10.0/rewind-lab.dll`. The WPF desktop app (`src/Rewind.Gui`) is Windows-only.

---

## Quick Start

### 1. Inspect or Dump Metadata
```powershell
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll info path/to/game
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll dump path/to/game -o out/dump
```

### 2. Decompile to .NET Assemblies + Unity C# 9 Source
```powershell
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll decompile path/to/game `
  --assembly MyAssembly --csharp 9 --sanitize-names -o out/my-game
```

> **Note:** Pass `--signatures` only when targeting a specific compatible `.sig` file; omitting it lets `rewind.dll` auto-select the best matching signature library inside `signatures/`.

### 3. Generate the Gap Bundle & Prioritized Recovery Map
```powershell
python scripts/build-gap-bundle.py out/my-game --so path/to/libil2cpp.so
python scripts/build-recovery-map.py out/my-game --cs-dir out/my-game/src
python scripts/export-p0-briefs.py out/my-game --cs-dir out/my-game/src
```

This creates:
- `out/my-game/GAP-SUMMARY.md` & `gap-bundle.json` (grouped shared native targets + disassembly slices + fix recipes)
- `out/my-game/RECOVERY-MAP.md` & `recovery-map.json` (P0–P3 roadmap, `"Can it work without it?"` verdicts, blast radius, and C# marker audit)

### 4. Compare Two Builds for Regressions & Speed
```powershell
python scripts/compare-bench.py out/base out/new --base-log base.log --new-log new.log --top 15
```

See [docs/RECOVERY-WORKFLOW.md](docs/RECOVERY-WORKFLOW.md) for the full human/LLM restoration workflow and [docs/ARCHITECTURE-AND-ROADMAP.md](docs/ARCHITECTURE-AND-ROADMAP.md) for architectural notes, known walls, and next ideas.

---

## Common CLI Options

| Option | Purpose |
|---|---|
| `-o, --out <dir>` | Output directory (default: `./rewind-out`) |
| `--assembly <name>` | Recover only this assembly (repeatable; default: all) |
| `--no-source` | Rebuild `.dll` assemblies only, skip C# generation |
| `--csharp <version>` | Target C# language version (`9` for Unity 2021.2+) |
| `--sanitize-names` | Convert illegal metadata identifiers into stable C# identifiers (`name-map.tsv`) |
| `--state-machines` | Emit compiler-generated async/iterator state machines instead of `await` / `yield return` |
| `--signatures <path>` | Explicit `.sig` file/folder, or `none` |
| `--unity <version>` | Override detected Unity version (e.g. `6000.3.22f1`) |
| `--threads <n>` | Worker threads (output is deterministic for any count) |
| `-v, --verbose` | Print detailed progress |

---

## Bundled Signature Libraries (`signatures/`)

- **Windows x64 (6):** `2020.3.49f1`, `2021.3.45f2`, `2022.3.62f3`, `6000.0.85f2`, `6000.2.9f1`, `6000.3.12f1`
- **Android ARM64 (2):** `6000.1.17f1`, `6000.3.12f1`

Unity 2018/2019 signatures and Unity 6.5+ (metadata v104+) are not currently bundled.

---

## Honest Limitations

- **Remaining ARM64 gaps (~1.6–4% depending on assembly):** primarily reused async stack slots (`Frame value used as data`), untyped base loads/stores, multi-entry or cross-handler EH edges, shared unidentified native helpers, and packed `Nullable<T>` / closure structs held in a single GPR.
- **Speed vs upstream:** deep proof passes make `mobwind` ~2× slower than W3 on large async-heavy assemblies (`1,008 s` vs `469 s` on `TrueLoop.Game`), though comparable on library code (`61 s` on `Newtonsoft.Json`).
- **Master / size-optimized builds** recover noticeably fewer bodies than Release builds (inline/outlined code).
- **Test-suite footprint:** `tests/` contains 260 inherited/new `.csproj` projects; a small core smoke subset is run during active development (see [docs/ARCHITECTURE-AND-ROADMAP.md](docs/ARCHITECTURE-AND-ROADMAP.md)).

---

## Repository Layout

| Path | Contents |
|---|---|
| `src/Rewind.Core` | Binary readers (PE/ELF/Mach-O), metadata parser, type model, `FunctionRangeIndex` |
| `src/Rewind.Analysis` | x64/ARM64 lifters, SSA IR, cleanup passes, HIR recovery, runtime shape matchers |
| `src/Rewind.Output` | Mono.Cecil assembly rebuilder, IL emitter, C# export (`ICSharpCode.Decompiler`), `dump.cs` |
| `src/Rewind.Cli` | `rewind` CLI (`info`, `dump`, `decompile`, `source`) |
| `src/Rewind.Gui` | Windows WPF desktop app |
| `src/Rewind.Lab` | Development tool (`hir`, `ir`, `norm`, `lift`, `diff-exec`, `sig-build`) |
| `scripts/` | `compare-bench.py`, `build-gap-bundle.py`, `build-recovery-map.py` |
| `signatures/` | Runtime helper signature libraries |
| `docs/` | Recovery workflow, architecture notes, roadmap |
| `tests/` | Unit & smoke test suites |

---

## License & Attribution

Licensed under the [Apache License 2.0](LICENSE).

`mobwind` is derived from:
- [ratman-bit/Rewind-IL2CPP-Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) (upstream original project — Copyright 2026 ratman-bit; see [NOTICE](NOTICE))
- `kudeed/Rewind-IL2CPP` (intermediate fork at `5e2c3c39`)

Third-party libraries and fonts retain their original licenses in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/rewind-banner-dark.svg">
    <img alt="mobwind — Rewind IL2CPP Decompiler fork" src="assets/rewind-banner.svg" width="100%">
  </picture>
</p>

# mobwind

**`mobwind`** is a general-purpose, correctness-first fork of [Rewind IL2CPP Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) combining upstream `ratman-bit/Rewind-IL2CPP-Decompiler` (`ceb8ac02`) and `kudeed/Rewind-IL2CPP` (`5e2c3c39`) with universal ARM64/IL2CPP recovery improvements, zero-warning builds, Roslyn compile-readiness checks, and offline recovery tooling.

When Unity builds a game with IL2CPP, it translates C# to C++, compiles that to native code, and discards the original `.NET` assemblies. `mobwind` recovers `.NET` assemblies with real IL method bodies, Unity-ready **C# 9** source, and structured diagnostic maps from the native binary (`GameAssembly.dll`, `libil2cpp.so`, or `UnityFramework`) and `global-metadata.dat`.

> **Design rule:** Every recovery improvement in `mobwind` is strictly general, semantically sound compiler/decompiler logic — zero game-specific rules, zero hidden gaps, and zero build warnings.

---

## Representative Benchmarks (Android ARM64, Metadata v29–v39)

Measured across **eight production Unity IL2CPP Android ARM64 builds** (metadata `v29`, `v29.1`, `v31.1`, and `v39`):

| Target | Upstream (`080ff4c`) | `kudeed` (`5e2c3c39`) | **`mobwind`** | Notes |
|---|---:|---:|---:|---|
| Unity 6000.3.22f1 (`v39`) primary game (`24,016`) | 80.93% (`19,437`) | 92.57% (`22,232`) | **98.48% (`23,652`)** | **2** stubs, **0** build warnings |
| Unity 6000.0.82f1 (`v31.1`) `Assembly-CSharp` (`16,180`) | 95.45% (`15,444`)* | 98.08% (`15,869`)* | **99.07% (`16,029`)** | **1** stub (down from `13`), `331/442` generics |
| Metadata `v31.1` runner `Assembly-CSharp` (`7,656`) | 85.08% (`6,514`)* | 94.25% (`7,216`)* | **98.93% (`7,574`)** | **`+4.68%`** vs `kudeed`, **0** stubs |
| Metadata `v31.1` action `Assembly-CSharp` (`5,800`) | 68.41% (`3,968`)* | 96.93% (`5,622`)* | **98.52% (`5,714`)** | **`+1.59%`** vs `kudeed`, **0** stubs |
| Metadata `v31.1` arcade `Assembly-CSharp` (`1,291`) | 93.73% (`1,210`)* | 97.37% (`1,257`)* | **98.68% (`1,274`)** | **`+1.31%`** vs `kudeed`, **0** stubs |
| Metadata `v29.1` physics `Assembly-CSharp` (`5,585`) | 91.12% (`5,089`)* | 97.94% (`5,470`)* | **98.12% (`5,480`)** | **1** stub, `0` decompiler Roslyn errors |
| Metadata `v29` runner `Assembly-CSharp` (`10,492`) | 51.40% (`5,393`)* | 90.45% (`9,490`)* | **90.88% (`9,535`)** | **1** stub (down from **`57`** `kudeed`!) |
| Unity 6000.3.12f1 (`v39`) networking package (`2,434`) | 94.62% (`2,303`) | 97.29% (`2,368`) | **100.00% (`2,434`)** | **0** gaps, **0** stubs, `-78%` `goto`s |
| Unity 6000.3.12f1 (`v39`) `DOTween` (`703`) | 96.73% (`680`)* | 95.45% (`671`)* | **98.29% (`691`)** | **0** stubs |
| Unity 6000.0.82f1 (`v31.1`) `EasySave3` (`1,135`) | 88.46% (`1,004`)* | 94.98% (`1,078`)* | **97.97% (`1,112`)** | **`181/243` generics** (vs `100` `kudeed`) |
| Unity 6000.3.22f1 framework (`11,222`) | — | — | **97.62% (`10,955`)** | 0 regressions, **153 / 211** generics |
| Unity 6000.3.22f1 `Newtonsoft.Json` (`3,735`) | — | — | **96.04% (`3,587`)** | **+93** vs early fork, **+12** generics |

*\*Upstream (`080ff4c`) and `kudeed` (`5e2c3c39`) hit an unhandled Windows `IOException` during C# export on those runs; `mobwind` exited `0` cleanly on every target.*

### C# 9 Export & Compile-Readiness

- **1,470** exported `.cs` files (`--csharp 9 --sanitize-names`) with self-contained `__Rewind.cs` / `__RewindPrecision.cs` helpers.
- **`0`** `NotImplementedException` placeholders, **`0`** brace mismatches, **`0`** `TODO` markers; `SimplifyGotos` cuts redundant `goto`s by **`48%`** (`35,272 → 18,443`) and leaves **`90`** more files completely `goto`-free.
- Offline two-pass Roslyn compile check (`scripts/build-compile-check.py`): **`1,469 / 1,470` (`99.93%`)** free of decompiler-induced syntax/semantic errors in the primary game assembly and **`0`** syntax errors across both the framework (`1,143` files) and `Newtonsoft.Json` (`273` files) (excluding IL2CPP-stripped Unity `[CreateAssetMenu]` setters and stripped C# 8+ default interface methods).

---

## Key Capabilities

- **Cross-Function Copy Discovery & Incremental Recovery:** Thread-safe unconditional complete-body proof caching (`ProgramAnalysis.TryGetUnconditionalCopy`), deterministic fixed-point retry in `Decompiler.Run`, cycle guards against mutually recursive helper proofs, non-primitive struct-field nomination for untyped value-type addresses, symmetric small single-block class constructor expansion, and SHA-256-verified incremental triage (`--retry-incomplete <evidence-or-dir>` and `--method-filter <substring>`).
- **Packed Small-Struct & Generic Unboxing Recovery:** Direct field projection in `ValueFromBits` for single-field float/double wrapper structs (including compiler-generated closure structs passed by reference), exact high-field unsigned threshold comparison lowering in `ScalarSignView.CompareHighFieldThreshold` (including `System.Nullable<bool>` via `GetValueOrDefault()` and field receivers), `HelperKind.UnboxAny` / `HelperKind.UnboxNullable` lowering (without double-wrapping `Nullable<T>`), reference-shared generic virtual call binding, and 32-bit `ZExt`/`And` plus chained multi-`alloca` tracking in `RuntimeSizedSem`.
- **ARM64 Interface, Delegate & Generic Recovery:** Structural `Arm64InterfaceInvoker` slot-shape matching (stripping leaked stack captures before `StackSplitting`), `Arm64GenericFieldGetterShape` RGCTX lowering, closed `GenericInstSig` / `SzArraySig` covariance in `WiderGetterResult`, and dynamic `Il2CppClass` offsets across Unity versions.
- **Control Flow & Exception Handling:** Multi-entry try region carving (`A64Lifter.MultiEntryTries`), kept landing-pad routing (`A64Lifter.KeptPads`), small-constant `Phi` narrowing (`DeadFinallyBranches`), and acyclic `ThrowsOut` rethrow-tail cloning with synthetic frame-slot support (`__cxa_allocate_exception` / `__cxa_throw`).
- **ARM64 Lifting & Math:** `VecKind.Rev32`, narrowed/pre-shifted Granlund-Montgomery `ConstantDivisions`, and O(log N) lock-free prefix-max-end `FunctionTable` overlap queries (`NativeImage.cs`).
- **C# 9 Exporter Polish:**
  - `FlattenNestedGuards` flattens deeply nested IL2CPP bounds-check pyramids into linear early-throw guards (prevents Roslyn `CS8078`).
  - `SimplifyGotos` removes redundant `goto` chains, fallthrough jumps, dead labels, empty `else { }` blocks, inverts simple forward-skip guards (`if (c) { goto L; } body; L:`), and inlines safe 1- and 2-statement terminators within matching EH, loop, and variable scopes.
  - `CSharp9Fixes` rewrites tuple-syntax object initializers (`new (T1, T2) { ... }`) to `global::System.ValueTuple<...>` and normalizes nullable type targets inside `__ldftn(...)` diagnostics.
  - `RefLocals` initializes multi-branch `ref` locals, rewrites invalid `(T)(ref x)` casts via `Unsafe.AsPointer` (`CS1525`), and strips stale default arguments before required parameters on compiler-generated local functions (`CS1737`).
- **ARM64 Atomic & Receiver-Elided Recovery:** Recognizes inline 13-instruction ARM64 LL/SC `Interlocked.CompareExchange<T>` (`Arm64CompareExchangeShape.IsInlineLlScAtomic`) and reference CAS variants anchored to any GC dirty-bitmap table offset (`Arm64MarkOnlyWriteBarrierShape.MatchesAnyTableOffset` without downgrading existing `WriteBarrier` elision). Receiver-elided companion helpers (`BodyEmitter.ReceiverCompanions`) preserve recovered bodies honestly (retaining any `__Rewind` markers inside the companion) instead of collapsing callers into empty `throw null;` stubs.
  - `SourceFloatBoundaries.Dispose` handles transient Windows reader locks cleanly after export.
- **Offline Recovery & Unified Unity Tooling (`scripts/`):**
  - `recover-unity-project.py` — single-command orchestrator chaining metadata preflight, `mobwind`, optional external AssetRipper export (or `--assetripper-export` reuse), diagnostics, Unity `.asmdef` generation (`--emit-asmdef`), and scene/prefab script cross-referencing.
  - `compare-bench.py` — benchmark, regression, and wall-time comparator.
  - `build-gap-bundle.py` — JSON/Markdown gap bundle with metadata tokens, ARM64 disassembly slices, and grouped unidentified native targets.
  - `build-recovery-map.py` — game-agnostic **P0–P3** priority map with caller fan-in and marker audit.
  - `export-p0-briefs.py` — compact per-P0-method context packs enriched with `MonoBehaviour`/`ScriptableObject` tags and same-file Roslyn errors.
  - `build-compile-check.py` — two-pass Roslyn (`csc`) compile-readiness checker with stripped BCL attribute shims isolated under `compile-check/`.
  - `build-unity-guide.py` — generates `UNITY-IMPORT-GUIDE.md`, `script-map.json`/`.tsv`, and (with AssetRipper) `scene-script-audit.json` supporting both `.cs.meta` and deterministic MD4 `.dll.meta` script bindings.
  - `export-assetripper.ps1` — headless AssetRipper 2.0 helper posting explicit `POST /Settings/Update` settings (`Decompiled`, `PreferWav`, `CSharp9_0`, `PublicizeAssemblies=False`).
  - `remap-package-guids.py` — remaps AssetRipper package script GUIDs (`Decompiled` `Library/PackageCache/` matches and optional Hybrid/DLL synthetic uGUI GUIDs) inside `.unity`/`.prefab`/`.asset` YAML.
  - `post-assetripper-repair.py` + `templates/PostAssetRipperRepair.cs` — one-click repair (fixes Unity-reserved `*.framework`/`*.bundle`/`*.plugin` folders & `.meta`s, syncs **100%** of Addressables keys/labels from original `catalog.bin`, reimports Dynamic TMP atlases `RGBA32 → Alpha8`, upgrades UI sprites, checks `QualitySettings` shadows).
  - `audit-runtime-bombs.py` — pre-Play-Mode / pre-Android-build gate catching stubbed non-SDK assemblies, `discarded_func_call`, `ref_string_addr` (guaranteed Clang C++ error), `broken_async_finally`, `dropped_finally`, `stack_check_fail`, `array_set_at`, event add/remove bugs, Localization key mismatches, Dynamic TMP `RGBA32` atlases, and reserved folder names (`--strict` fails on critical P0 bombs).
  - `probe-metadata.py` — zero-dependency `<0.5s` `global-metadata.dat` prober (supports `v24–v31` and Unity 6 `v39` packed 36-byte `Il2CppImageDefinition`) with `--filter` and `--json`.
  - `scan-stale-and-decls.py` — pre-Unity structural sanity (`braces`, `goto`/labels, empty args), `stale_read_risk`, stub/`extern` audit, `BetterCpp2IL`-style AST cleanup counts, and `--metadata` type-coverage diff.
  - `mobwind-simplify-preview.py` — safe dry-run-by-default C# readability simplifier (`inline_decl_return`, `invert_empty_if_else`; pass `--apply` to write).
  - `mobwind_mcp.py` — zero-dependency stdio JSON-RPC 2.0 MCP server exposing 5 tools (`mobwind_probe_metadata`, `mobwind_audit_runtime_bombs`, `mobwind_scan_stale_and_decls`, `mobwind_search_symbol`, `mobwind_read_slice`) directly to AI coding agents (`--self-test` supported).
  - `check-android-cpp.py` + `templates/AndroidBuildRunner.cs` — parallel Clang `-fsyntax-only` sweep over `Library/Bee/Player*.dag.json` (finds every C++ error in one pass) + stripped `libil2cpp.so` smoke-link (`-Wl,--strip-debug -Wl,--no-undefined`) + Release `OptimizeSize` APK builder.
  - `templates/qa-crawler.cs` — reusable automated Play Mode QA crawler template.
- **Universal Recovery & `--unity-compat` Passes:**
  - `StaticPartsPlace` (`HirBuilder.Values.cs`) splits ARM64 LLVM-coalesced wide static `.cctor` stores (`strh`/`stur d`/`str q`).
  - `SelectedLiteralAddressLoad` (`HirBuilder.SelectedFields.cs`) resolves both `Op.Select` (`csel`) and `Op.Phi` merging string storage addresses with `StringLiteral` metadata usage slots (eliminates `ref *(string*)<addr>` C# / Clang IL2CPP `uintptr_t -> String_t*` errors).
  - Invariant single-register value-type `ArraySetAt`/`ArrayGetAt` (`HirBuilder.Calls.cs`) for ≤8B non-HFA structs (`CancellationToken[]`, `DateTime[]`, `Color32[]`).
  - `UnityCompatFixes.cs` AST passes: `RewriteCatchToBuilderSetException`, `RewriteAsyncFinallyStateChecks`, `RewriteStackCheckFailBlocks`, `RewriteAliasedBoolRefFlags` (`ref *(flag ? 1 : null)` + `Unsafe.AsPointer` → plain `byte` local), `StripDeadCatchUndefinedSpills`, `RewriteCxxThrowBlocks`, `RewriteNativePaddingUndefinedWrites`, `RewriteDirectCatchRethrows`.

---

## Supported Inputs

| Build | Input | Types & `dump.cs` | Method Bodies |
|---|---|---|---|
| Windows x64 | game folder, `.exe`, or `GameAssembly.dll` | yes | yes |
| Android ARM64 (`arm64-v8a`) | APK, XAPK, APKS, AAB, or `libil2cpp.so` | yes | yes |
| Android 32-bit ARM / x86 | same | yes | placeholders |
| Linux / macOS / Android `x86_64` | same | yes | placeholders (non-Win64 ABI) |
| iOS / macOS (Mach-O) | IPA or `UnityFramework` | untested | untested |

`mobwind` only reads standard, unencrypted IL2CPP builds (metadata v24–v39). It does not include decryption, memory dumping, DRM circumvention, or anti-cheat bypass features.

---

## Building

Requires the **.NET 10 SDK** (and Python 3.10+ for the optional scripts; Capstone + `pyelftools` enable ARM64 disassembly slices in `build-gap-bundle.py`).

```powershell
dotnet build Rewind.slnx -c Release
```

The CLI builds to `src/Rewind.Cli/bin/Release/net10.0/rewind.dll` and the lab tool to `src/Rewind.Lab/bin/Release/net10.0/rewind-lab.dll`. The WPF desktop app (`src/Rewind.Gui`) is Windows-only.

---

## Quick Start

```powershell
# One-command unified workspace (decompile + diagnostics + Roslyn + P0 briefs + Unity guide + optional .asmdef / AssetRipper)
python scripts/recover-unity-project.py `
  --input <input> --out <out-dir> --assembly <AssemblyName> `
  --emit-asmdef --assetripper-export <optional-ExportedProject>

# Or run individual steps directly:
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll decompile <input> `
  --assembly <AssemblyName> --csharp 9 --sanitize-names -o <out-dir>
python scripts/build-gap-bundle.py <out-dir>
python scripts/build-recovery-map.py <out-dir>
python scripts/build-compile-check.py <out-dir> --assembly <AssemblyName> --two-pass --update-map
python scripts/build-unity-guide.py <out-dir> --assembly <AssemblyName>
python scripts/export-p0-briefs.py <out-dir> --cs-dir <out-dir>/src
# Pre-Unity zero-dependency gates (Python stdlib only — no .NET or Unity needed)
python scripts/probe-metadata.py --metadata global-metadata.dat --filter <Name> --json
python scripts/scan-stale-and-decls.py --scripts <out-dir>/src/<AssemblyName> --metadata global-metadata.dat --assembly <AssemblyName>.dll
python scripts/audit-runtime-bombs.py --scripts <project>/Assets/Scripts --strict
python scripts/mobwind-simplify-preview.py --scripts <out-dir>/src/<AssemblyName>

# Optional: wire mobwind as a local MCP server (stdio JSON-RPC 2.0, 5 tools)
python scripts/mobwind_mcp.py --self-test
```

See [docs/RECOVERY-WORKFLOW.md](docs/RECOVERY-WORKFLOW.md) for the recommended recovery workflow and [docs/ARCHITECTURE-AND-ROADMAP.md](docs/ARCHITECTURE-AND-ROADMAP.md) for architecture notes and future direction.

---

## Attribution & License

Derived from [ratman-bit/Rewind-IL2CPP-Decompiler](https://github.com/ratman-bit/Rewind-IL2CPP-Decompiler) and [kudeed/Rewind-IL2CPP](https://github.com/kudeed/Rewind-IL2CPP). Licensed under the **Apache License 2.0** — see [LICENSE](LICENSE).

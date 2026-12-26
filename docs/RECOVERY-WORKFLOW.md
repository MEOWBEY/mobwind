# Universal Recovery Workflow (Humans & LLMs)

This guide applies to **any** standard Unity/IL2CPP build recovered with `mobwind`.

## 1. End-to-End Pipeline

Use `scripts/recover-unity-project.py` to run the whole workflow in one reproducible command (gracefully skips AssetRipper when absent, or pass `--assetripper` / `--assetripper-export` to cross-reference `.unity`/`.prefab`/`.asset` script bindings):

```powershell
python scripts/recover-unity-project.py `
  --input <authorized-unencrypted-apk-or-folder> `
  --out <out-dir> `
  --assembly <GameAssembly> `
  --emit-asmdef `
  --assetripper-export <optional-ExportedProject>
```

```mermaid
flowchart LR
    A["1. rewind decompile<br/>(--csharp 9 --sanitize-names)"] --> B["2. build-gap-bundle.py<br/>(disasm + recipes)"]
    B --> C["3. build-recovery-map.py<br/>(P0-P3 + fan-in)"]
    C --> D["4. build-compile-check.py<br/>(two-pass Roslyn check)"]
    D --> E["5. build-unity-guide.py<br/>(script-map + AssetRipper audit)"]
    E --> F["6. export-p0-briefs.py<br/>(enriched with script + Roslyn tags)"]
```

## 2. How to Read `RECOVERY-MAP.md`

Incomplete methods are ranked `P0–P3` using universal signals (stub status, category severity, shared native target fan-in, Unity lifecycle/entry methods, and exported C# caller frequency):

| Tier | Verdict | Can It Work Without It? | Recommended Action |
|---|---|---|---|
| **P0** | `MUST_FIX` | **No** — stubbed body, core entry/lifecycle gap, or high-impact shared helper | Fix **first** |
| **P1** | `FIX_IF_BROKEN` | **Maybe** — localized EH, memory, or native call gap inside mostly intact logic | Fix if compile or runtime fails |
| **P2** | `FIX_IF_NEEDED` | **Yes (likely)** — localized gap inside intact control flow | Fix when modifying that subsystem |
| **P3** | `SAFE_TO_SKIP` | **Yes** — dead register leftover, FX/UI polish, or low-impact helper | Leave untouched until final polish |

## 3. Recommended Recovery Order

1. **Resolve remaining non-stripped Roslyn errors first** (from `COMPILE-CHECK.md`). Stripped attribute setter errors such as `CS0617` on `[CreateAssetMenu]` resolve automatically inside a real Unity Editor project.
2. **Fix shared unidentified native targets** (from `GAP-SUMMARY.md`). One helper proof often clears many callers simultaneously.
3. **Restore `not_emitted` stubs** using `p0-briefs.md` (`python scripts/export-p0-briefs.py <out-dir>`). Each brief packages metadata, disassembly slices, fix hints, and caller context.
4. **Address localized `P1` gaps** only where compile checks or runtime testing show an issue.
5. **Pair `script-map.tsv` with Unity assets** — use `UNITY-IMPORT-GUIDE.md` to separate game-owned assemblies (compile from `src/`) from third-party/UPM packages and Unity/BCL assemblies (always supplied by real Unity).
   - For headless AssetRipper 2.0 exports, use `scripts/export-assetripper.ps1` so explicit `POST /Settings/Update` values (`ScriptExportMode=Decompiled`, `AudioExportFormat=PreferWav`, `ScriptLanguageVersion=CSharp9_0`, `PublicizeAssemblies=False`) apply before loading.
   - Before replacing decompiled Unity/UPM script folders with real packages, run `scripts/remap-package-guids.py --assets <project/Assets> --package-cache <project/Library/PackageCache>` (pass `--ugui-synth` for Hybrid/DLL exports) so scene/prefab `m_Script` GUIDs stay linked.

## 4. Handling `__Rewind.*` Markers

`mobwind` emits `__Rewind.cs` so partially recovered methods remain syntactically valid C#:

- `__Rewind.Opaque<T>("...")` — unrecovered expression returning `T`.
- `__Rewind.Effect("...")` — unrecovered side effect (call or store).
- `__Rewind.Reference<T>(bits)` — untyped integer value used as an object reference.
- `__Rewind.Unset<T>.Value` — placeholder initializer for multi-branch `ref` locals (syntax helper, not a recovery gap).
- `__Rewind.Note("...")` — diagnostic note explaining what remains unrecovered (no runtime effect).

## 5. Post-Export Unity Repair, Play Mode QA & Android IL2CPP Build

Once `mobwind` and AssetRipper outputs are merged into `project/`:

1. **One-click Post-AssetRipper Repair** (`scripts/post-assetripper-repair.py` + `scripts/templates/PostAssetRipperRepair.cs`):
   ```powershell
   python scripts/post-assetripper-repair.py `
     --project <project> `
     --catalog-bin <extracted-apk>/assets/aa/catalog.bin `
     --install-editor-menu --run-in-unity
   ```
   - Renames Unity-reserved bundle folders (`*.framework`, `*.bundle`, `*.plugin` → `*_framework`, etc.) and fixes folder `.meta` files missing `folderAsset: yes` (without this, Unity silently skips importing every asset inside exported package folders).
   - Syncs **100%** of original Addressables addresses & labels directly from the APK's `assets/aa/catalog.bin` (including `PresentationOverrides` aliases, `.Png` casing, short sprite keys, and Localization `Locale-*` labels).
   - Reimports Dynamic `TMP_FontAsset` external 1×1 atlases from `RGBA32` → `SingleChannel Alpha8` (`Uncompressed`, `Readable`, `sRGB=false`) and wires Arabic/CJK fallbacks (fixes corrupted/tiny Arabic/CJK glyphs).
   - Upgrades UI/icon `TextureImporterType.Default` → `Sprite` and checks `QualitySettings` shadows.
2. **Pre-Play-Mode & Pre-Build Audit** (`scripts/audit-runtime-bombs.py`):
   ```powershell
   python scripts/audit-runtime-bombs.py --scripts <project>/Assets/Scripts --fail-on-stub
   ```
   Flags unrecovered non-SDK assemblies, `discarded_func_call`, `ref_string_addr` (guaranteed Clang IL2CPP C++ error), `broken_async_finally`, `dropped_finally`, `throw_null_stub`, `stack_check_fail`, `array_set_at`, `reserved_bundle_folders`, `broken_folder_metas`, `presentation_override_drift`, Localization Addressables key mismatches, and Dynamic TMP `RGBA32` atlases.
3. **Automated Play Mode QA Crawler** (`scripts/templates/qa-crawler.cs`):
   Drive Boot → RTL shaping → locale switch → tabs → all popups → sidebar buttons → gameplay levels → win/restart until `0` runtime errors.
4. **Android IL2CPP ARM64 Build + Parallel C++ Error Sweep**:
   - Copy `scripts/templates/AndroidBuildRunner.cs` to `Assets/Editor/` and build with **Release (`BuildOptions.None` + `Il2CppCodeGeneration.OptimizeSize`)** to avoid the 7+ GB `-g` debug `.o` disk exhaustion trap.
   - If any Clang `.cpp` error occurs, run the parallel `-fsyntax-only` sweep instead of rebuilding Unity one error at a time:
     ```powershell
     python scripts/check-android-cpp.py --project <project> --smoke-link --out logs/cpp-errors-all.txt
     ```

## 6. Root-Cause Failure Matrix (Why Recovered Games Break)

| Layer | Typical Share | Symptom | Permanent Prevention |
|---|---:|---|---|
| **`mobwind` (IL2CPP → C#)** | ~60% | Air-shot collapse (`StaticPartsPlace` coalesced `.cctor` stores), blank UI cells (dropped `Func<T>` return), Clang `uintptr_t -> String_t*` (`ref *(string*)<addr>`), async `finally`/`catch` bombs, `SemaphoreSlim` deadlocks, `__ArraySetAt`, `__StackCheckFail` | Fixed upstream in `mobwind` (`HirBuilder.Values.cs`, `HirBuilder.SelectedFields.cs`, `HirBuilder.Calls.cs`, `UnityCompatFixes.cs`) + flagged by `audit-runtime-bombs.py` |
| **AssetRipper export** | ~25% | Missing icons/prefabs (`*.framework` folder ignored by Unity), broken Addressables keys & non-default languages, garbled Arabic/CJK (`RGBA32` dynamic TMP atlas), dummy shaders, shadowless `QualitySettings` | Automated by `scripts/post-assetripper-repair.py` + `PostAssetRipperRepair.cs` + `catalog.bin` sync |
| **Offline Publisher SDK stubs** | ~10% | Shop prices unavailable, IAP / Battle Pass / Rewarded Ads dead | Wire the game's built-in `SimulatorStoreService` / `EditorStoreProvider` & simulated ads when remote SDK is offline |
| **Unity scene quirks** | ~5% | Gameplay loses shadows under additive boot scene | Search `gameObject.scene.GetRootGameObjects()` before `GameObject.Find("Directional Light")` |

## 7. Comparing Changes Safely

After any compiler/decompiler change, compare before/after runs across more than one assembly:

```powershell
python scripts/compare-bench.py <old-out> <new-out> `
  --base-log <old.log> --new-log <new.log> --top 15
```

Confirm **`Regressed: 0`**, inspect wall-time deltas, and run the core smoke/unit suites before committing.

## 8. Zero-Dependency Pre-Unity Gates & MCP Server

Inspired by `il2csharp`'s verification tooling and `BetterCpp2IL`'s AST simplification pipeline, these stdlib-only scripts run in seconds without `.NET` or Unity:

| Script | Purpose | Example |
|---|---|---|
| `scripts/probe-metadata.py` | Fast (`<0.5s`) `global-metadata.dat` prober (supports `v24–v31` and Unity 6 `v39` packed 36-byte `Il2CppImageDefinition`) | `python scripts/probe-metadata.py --metadata global-metadata.dat --filter Assembly-CSharp --json` |
| `scripts/scan-stale-and-decls.py` | Structural sanity (`braces`, `goto`/labels, empty args), `stale_read_risk`, stub/`extern` audit, AST cleanup counts, and `--metadata` type-coverage diff | `python scripts/scan-stale-and-decls.py --scripts project/Assets/Scripts/Game --metadata global-metadata.dat --assembly Game.dll` |
| `scripts/audit-runtime-bombs.py --strict` | Fails with exit code `1` on P0 runtime/C++ bombs (`ref_string_addr`, `broken_async_finally`, `dropped_finally`, `frame`, `undefined`, `discarded_func_call`, event add/remove bugs) | `python scripts/audit-runtime-bombs.py --scripts project/Assets/Scripts --strict` |
| `scripts/mobwind-simplify-preview.py` | Safe dry-run-by-default readability simplifier (`inline_decl_return`, `invert_empty_if_else`) | `python scripts/mobwind-simplify-preview.py --scripts project/Assets/Scripts/Game` |
| `scripts/mobwind_mcp.py` | Zero-dependency stdio JSON-RPC 2.0 MCP server exposing `mobwind_probe_metadata`, `mobwind_audit_runtime_bombs`, `mobwind_scan_stale_and_decls`, `mobwind_search_symbol`, and `mobwind_read_slice` | `python scripts/mobwind_mcp.py --self-test` |

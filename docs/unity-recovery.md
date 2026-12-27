# Unity Recovery Workflow

End-to-end guide for turning an **authorized, unencrypted** Unity IL2CPP build into an editable Unity project and a Release Android IL2CPP APK.

```mermaid
flowchart LR
    A["1. mobwind.py run"] --> B["2. AssetRipper Export"]
    B --> C["3. remap-package-guids.py"]
    C --> D["4. post-assetripper-repair.py"]
    D --> E["5. mobwind.py audit --strict"]
    E --> F["6. Play Mode QA"]
    F --> G["7. Android APK + check-android-cpp.py"]
```

## 1. Decompile & Triage

Run the one-click pipeline on the APK or extracted build folder:

```powershell
python mobwind.py run <apk-or-folder> -o <out-dir> --open-dashboard
```

Override auto-selected game assemblies with `--assembly <Name>` or `--all-assemblies`. `mobwind.py run` automatically runs:
- UPM/SDK fingerprinting (`fingerprint-report.json`, `suggested-manifest.json`),
- in-memory `Rewind.RoslynFixer` auto-repair against an installed Unity Editor (`--unity-editor auto`, disable with `--no-auto-fix`),
- two-pass Roslyn compile-check, scene-to-script reachability (`REACHABILITY.md`), and quality gates.

Use `python mobwind.py export-project <out-dir> --dest <UnityProj> --input <apk>` to create a ready-to-open Unity project skeleton (`ProjectVersion.txt`, `Packages/manifest.json`, `Assets/Scripts/`, and `Assets/Editor/MobwindStatusWindow.cs`). Use `python mobwind.py patch plan <out-dir>` and `patch verify` for any remaining final-mile errors.

### Reading `RECOVERY-MAP.md` (`P0–P3`)

Incomplete methods are prioritized by stub status, category severity, caller fan-in, and Unity lifecycle importance:

| Tier | Verdict | Recommended Action |
|---|---|---|
| **P0** | `MUST_FIX` | Stubbed body, core entry/lifecycle gap, or high-impact shared helper — fix **first**. |
| **P1** | `FIX_IF_BROKEN` | Localized exception, memory, or native call gap — fix if compile or runtime fails. |
| **P2** | `FIX_IF_NEEDED` | Localized gap inside intact control flow — fix when modifying that subsystem. |
| **P3** | `SAFE_TO_SKIP` | Dead leftover, FX/UI polish, or low-impact helper — leave for final polish. |

### Reading `__Rewind.*` Markers

`mobwind` emits `__Rewind.cs` so partially recovered methods remain syntactically valid C#:

- `__Rewind.Opaque<T>("...")` — unrecovered expression returning `T`.
- `__Rewind.Effect("...")` — unrecovered side effect (call or store).
- `__Rewind.Reference<T>(bits)` — untyped integer used as an object reference.
- `__Rewind.Unset<T>.Value` — placeholder initializer for multi-branch `ref` locals (syntax helper, not a gap).
- `__Rewind.Note("...")` — diagnostic note with no runtime effect.

### Recommended Fix Order

1. Clear remaining Roslyn errors in `COMPILE-CHECK.md` (attributes like `[CreateAssetMenu]` resolve automatically inside Unity).
2. Fix shared unidentified native targets in `GAP-SUMMARY.md` — one helper fix often clears many callers.
3. Restore `not_emitted` stubs using `p0-briefs.md`.
4. Pair `script-map.tsv` and `UNITY-IMPORT-GUIDE.md` with Unity assets to keep game code from `src/` and replace third-party/UPM/BCL assemblies with real packages.

## 2. AssetRipper Export & GUID Remapping

Export the **original, unmodified** binaries using `scripts/export-assetripper.ps1` (`PublicizeAssemblies=False`, `ScriptExportMode=Decompiled`, `AudioExportFormat=PreferWav`, `ScriptLanguageVersion=CSharp9_0`).

After installing real UPM/third-party packages in the Unity project, remap `m_Script` GUIDs **before** removing decompiled package folders:

```powershell
python scripts/remap-package-guids.py `
  --assets <project>/Assets `
  --package-cache <project>/Library/PackageCache `
  --dry-run
```

Review any ambiguous or unmapped entries, then re-run without `--dry-run`.

## 3. Post-AssetRipper Repair

```powershell
python scripts/post-assetripper-repair.py `
  --project <project> `
  --catalog-bin <extracted-apk>/assets/aa/catalog.bin `
  --install-editor-menu --run-in-unity
```

Automates:
- Renaming Unity-reserved folders (`*.framework`, `*.bundle`, `*.plugin` → `*_framework`, etc.) and adding missing `folderAsset: yes` to folder `.meta` files.
- Syncing Addressables keys and labels directly from `assets/aa/catalog.bin`.
- Reimporting Dynamic `TMP_FontAsset` 1×1 external atlases from `RGBA32` to `SingleChannel Alpha8` (`Uncompressed`, `Readable`, `sRGB=false`) to prevent garbled Arabic/CJK glyphs.
- Upgrading UI/icon PNGs from `Default` to `Sprite` and checking `QualitySettings` shadows.

## 4. Pre-Play-Mode Quality Gates

Run zero-dependency checks before opening Unity:

```powershell
python scripts/scan-stale-and-decls.py `
  --scripts <project>/Assets/Scripts/<AssemblyName> `
  --metadata <extracted-apk>/assets/bin/Data/Managed/Metadata/global-metadata.dat `
  --assembly <AssemblyName>.dll

python scripts/audit-runtime-bombs.py --scripts <project>/Assets/Scripts --strict
```

`--strict` exits `1` on P0 runtime or IL2CPP C++ hazards (such as stubbed game assemblies, `ref_string_addr`, broken async `finally` blocks, dropped `Func<T>` returns, and reserved folders).

## 5. Play Mode QA

Adapt `scripts/templates/qa-crawler.cs` for your project and run it in Play Mode (`autoTick: true`) to sweep boot, RTL shaping, locale switching, navigation tabs, popups, gameplay levels, and win/restart states until zero runtime errors remain.

## 6. Android IL2CPP Release Build

Copy `scripts/templates/AndroidBuildRunner.cs` to `Assets/Editor/` and build with Release settings (`BuildOptions.None` + `Il2CppCodeGeneration.OptimizeSize`) to avoid disk exhaustion from `-g` debug object files.

If Clang fails on generated `.cpp` files, sweep all unbuilt files in parallel instead of rebuilding Unity one error at a time:

```powershell
python scripts/check-android-cpp.py --project <project> --smoke-link --out logs/cpp-errors-all.txt
```

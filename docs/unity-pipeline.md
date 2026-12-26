# Unity Pipeline

End-to-end guide for turning an **authorized, unencrypted** Unity IL2CPP build into an editable Unity project and a Release Android IL2CPP APK.

```mermaid
flowchart LR
    A["1. probe-metadata.py"] --> B["2. recover-unity-project.py"]
    B --> C["3. AssetRipper (Decompiled, PreferWav)"]
    C --> D["4. remap-package-guids.py"]
    D --> E["5. post-assetripper-repair.py"]
    E --> F["6. audit-runtime-bombs.py --strict"]
    F --> G["7. Unity Play Mode QA Crawler"]
    G --> H["8. Android Release APK + check-android-cpp.py"]
```

## 1. Unified Decompilation & Diagnostics

```powershell
python scripts/recover-unity-project.py `
  --input <apk-or-extracted-folder> `
  --out <out-dir> `
  --assembly <AssemblyName> `
  --csharp 9 `
  --emit-asmdef `
  --assetripper-export <optional-ExportedProject>
```

Check `UNITY-IMPORT-GUIDE.md`, `RECOVERY-MAP.md` (`P0` first), and `COMPILE-CHECK.md` (ignore stripped `CS0617` errors; they resolve inside real Unity).

## 2. AssetRipper Export & Package GUID Remapping

Export **original, unmodified** binaries with `scripts/export-assetripper.ps1` (`PublicizeAssemblies=False`, `ScriptExportMode=Decompiled`, `AudioExportFormat=PreferWav`, `ScriptLanguageVersion=CSharp9_0`).

After installing real UPM/third-party packages in the copied Unity project, remap package `m_Script` GUIDs **before** deleting decompiled package script folders:

```powershell
python scripts/remap-package-guids.py `
  --assets <project>/Assets `
  --package-cache <project>/Library/PackageCache `
  --dry-run
```

Re-run without `--dry-run` once ambiguous/unmapped lines are reviewed.

## 3. Post-AssetRipper Repair

```powershell
python scripts/post-assetripper-repair.py `
  --project <project> `
  --catalog-bin <extracted-apk>/assets/aa/catalog.bin `
  --install-editor-menu --run-in-unity
```

Automates:
- Renaming Unity-reserved bundle folders (`*.framework`, `*.bundle`, `*.plugin` → `*_framework`, etc.) and adding missing `folderAsset: yes` to folder `.meta` files.
- Syncing **100%** of Addressables keys and labels directly from the APK's original `assets/aa/catalog.bin`.
- Reimporting Dynamic `TMP_FontAsset` external 1×1 atlases from `RGBA32` to `SingleChannel Alpha8` (`Uncompressed`, `Readable`, `sRGB=false`) to prevent garbled Arabic/CJK glyphs.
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

## 5. Automated Play Mode QA Crawler

Customize `scripts/templates/qa-crawler.cs` for your project and run it in Play Mode (`autoTick: true`) to sweep: boot → RTL shaping → locale switch → bottom tabs → popups → sidebar buttons → gameplay levels → win/restart until `0` runtime errors.

## 6. Android IL2CPP Release Build & Parallel C++ Sweep

Use `scripts/templates/AndroidBuildRunner.cs` (`BuildOptions.None` + `Il2CppCodeGeneration.OptimizeSize`) to avoid disk exhaustion from `-g` debug symbols.

If Clang fails on generated `.cpp` files, sweep every unbuilt file in parallel instead of rebuilding Unity one error at a time:

```powershell
python scripts/check-android-cpp.py --project <project> --smoke-link --out logs/cpp-errors-all.txt
```

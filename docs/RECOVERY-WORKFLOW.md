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

## 5. Comparing Changes Safely

After any compiler/decompiler change, compare before/after runs across more than one assembly:

```powershell
python scripts/compare-bench.py <old-out> <new-out> `
  --base-log <old.log> --new-log <new.log> --top 15
```

Confirm **`Regressed: 0`**, inspect wall-time deltas, and run the core smoke/unit suites before committing.

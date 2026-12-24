# Universal Recovery Workflow (Humans & LLMs)

This guide works for **any** Unity/IL2CPP game decompiled with `mobwind`. Nothing here is tied to a single game.

## 1. End-to-End Pipeline

```mermaid
flowchart LR
    A["1. rewind decompile<br/>(--csharp 9 --sanitize-names)"] --> B["2. build-gap-bundle.py<br/>(disasm + recipes)"]
    B --> C["3. build-recovery-map.py<br/>(P0-P3 + blast radius)"]
    C --> D["4. Fix P0 shared targets<br/>and stubs first"]
    D --> E["5. compare-bench.py<br/>(verify no regressions)"]
```

## 2. How to Read `RECOVERY-MAP.md`

Every incomplete method is scored `0–100` using universal signals (stub status, category severity, shared native target fan-in, Unity lifecycle/entry methods, camelCase FX/debug words, and exported C# caller frequency):

| Tier | Verdict | Can It Work Without It? | Recommended Action |
|---|---|---|---|
| **P0** | `MUST_FIX` | **No** — stubbed body, core entry/lifecycle gap, or shared helper affecting many methods | Fix **first** |
| **P1** | `FIX_IF_BROKEN` | **Maybe** — core logic mostly intact, localized EH/memory/native call gap | Fix if compile fails or runtime behavior breaks |
| **P2** | `FIX_IF_NEEDED` | **Yes (likely)** — localized gap inside intact control flow | Fix when refactoring that subsystem |
| **P3** | `SAFE_TO_SKIP` | **Yes** — dead `undefined` register, FX/UI polish, or low-impact helper | Leave untouched until final cleanup |

## 3. Recommended Hand-Recovery Order

1. **Shared unidentified native targets first** (from `GAP-SUMMARY.md` / `RECOVERY-MAP.md`). One helper often clears 5–50 callers at once (e.g., `AsyncUniTaskMethodBuilder.SetException`, DI container extension methods, outlined `Dispose` helpers).
2. **`not_emitted` stubs next.** On modern `mobwind`, almost every remaining stub is an `aggregate_scalar_operand` where a small `Nullable<T>` or `<>c__DisplayClass` struct was packed into a single 64-bit register. Open its disassembly slice in `gap-bundle.json`, map each bit slice to its typed field, and rewrite the body in C#.
3. **Async `MoveNext` EH gaps.** Rebuild the standard C# shell from the state machine's fields (`<>1__state`, `<>t__builder`, hoisted locals):
   ```csharp
   try { switch (<>1__state) { ... } }
   catch (Exception ex) { <>1__state = -2; <>t__builder.SetException(ex); return; }
   <>1__state = -2; <>t__builder.SetResult();
   ```
4. **Pure `Frame value used as data` / `load: address without a typed base`.** Check which value type occupies the stack offset (usually a spilled struct param, delegate invoke arg, or reused async temp) and replace the untyped access with the typed local.
5. **Skip P3 unless needed.** Dead register leftovers on unreachable branches and visual juice helpers rarely block compiling or gameplay.

## 4. Handling `__Rewind.*` Markers in Exported C#

`mobwind` emits a tiny helper file (`__Rewind.cs`) so partial methods stay syntactically valid C#:

- `__Rewind.Opaque<T>("...")` — an unrecovered expression returning `T`.
- `__Rewind.Effect("...")` — an unrecovered side effect (call/store).
- `__Rewind.Reference<T>(bits)` — an untyped numeric value used as an object reference.
- `__Rewind.Note("...")` — diagnostic comment explaining what is missing (no runtime effect).

Always check `RECOVERY-MAP.md` before manually editing `__Rewind.*` lines: **typically 40% are P3 and safe to ignore until late polish**, while fixing the top 10–20 P0 entries removes the highest real risk.

## 5. Exporting P0 LLM Context Packs

Generate single-file briefs for every P0 method (metadata, disassembly slice, fix recipe, and C# snippet):

```powershell
python scripts/export-p0-briefs.py <out-dir> --cs-dir <out-dir>/src
```

## 6. Comparing Changes Safely

After any compiler tweak in `mobwind`, always run:

```powershell
python scripts/compare-bench.py <old-out> <new-out> `
  --base-log <old.log> --new-log <new.log> --top 15
```

- Check **Regressed: 0** before committing.
- Check **Recover time** to catch accidental O(N²) regressions early.
- Re-run a second assembly (e.g., `Newtonsoft.Json` or a framework assembly) to confirm the fix generalizes beyond one game.

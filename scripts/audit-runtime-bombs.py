#!/usr/bin/env python3
"""
Universal pre-Play-Mode runtime bomb & unrecovered assembly auditor for mobwind projects.

Scans every folder inside <project>/Assets/Scripts/ to catch:
  1. Unrecovered game-owned assemblies left as empty AssetRipper stubs (e.g. *.ShardMath, *.Core).
  2. High-risk runtime traps left in recovered C# (__Rewind.Opaque/Effect, __undefined(),
     __frame(), __load/__store, __native_0x*, __interfaceentry/InterfaceInvokeDataSlow,
     ref *(T*), ((T)null).Member, __struct_bits, new T(...); return default;).

Usage:
  python scripts/audit-runtime-bombs.py --scripts E:\\path\\to\\project\\Assets\\Scripts
  python scripts/audit-runtime-bombs.py --scripts ... --json report.json --top 25
"""

import argparse
import collections
import json
import pathlib
import re
import sys

PATTERNS = {
    "opaque_effect": re.compile(r"__Rewind\.(?:Opaque|Effect)\b"),
    "undefined": re.compile(r"__undefined\("),
    "frame": re.compile(r"__frame\("),
    "raw_load_store": re.compile(r"__(?:load|store)\d+\("),
    "native_addr": re.compile(r"__native_0x[0-9A-Fa-f]+"),
    "interface_vtable": re.compile(r"__interfaceentry\(|__InterfaceInvokeDataSlow\(|__klass\(|__objklass\("),
    "struct_bits": re.compile(r"__struct_bits\("),
    "runtime_arr_cls": re.compile(r"__runtimearrayelementclass\("),
    "ref_raw_ptr": re.compile(r"\bref\s+\*\("),
    "ref_string_addr": re.compile(r"\bref\s+\*\(\s*string\s*\*\s*\)\s*\d+L?"),
    "null_cast_call": re.compile(r"\(\([A-Za-z_][\w.<>,\[\]]*\)\s*null\)\."),
    "new_ret_default": re.compile(r"\bnew\s+[A-Za-z_][\w.<>:]*\([^;]*\);\s*return\s+default\s*;"),
    "cxx_throw": re.compile(r"__cxx_throw\("),
    "arrayaddress": re.compile(r"__arrayaddress\("),
    "broken_async_finally": re.compile(r"if\s*\(\s*0\s*>\s*__Rewind\.Opaque<int>\("),
    "dropped_finally": re.compile(r"/\*\s*handled by finally\s*\*/"),
    "throw_null_stub": re.compile(r"^\s*throw\s+null\s*;\s*$", re.M),
    "stack_check_fail": re.compile(r"__StackCheckFail\("),
    "array_set_at": re.compile(r"__ArraySetAt\("),
    "rewind_ref": re.compile(r"__Rewind\.Reference<"),
    "event_remove_is_combine": re.compile(r"\bremove\s*\{[^}]{0,350}Delegate\.Combine\(", re.S),
    "event_add_is_remove": re.compile(r"\badd\s*\{[^}]{0,350}Delegate\.Remove\(", re.S),
    "unity_event_null_listener": re.compile(r"AddListener\s*\(\s*null\s*\)"),
    "on_destroy_calls_add": re.compile(r"void\s+OnDestroy\s*\([^)]*\)\s*\{[^}]{0,400}\.AddListener\(", re.S),
    "unwrapped_enum_parse": re.compile(r"\bEnum\.Parse\s*\("),
    "app_is_editor_leak": re.compile(r"\|\|\s*Application\.isEditor\b"),
}

NONVOID_DELEGATE_DECL = re.compile(r"\b(?:Func<[^;{}]+?>|Predicate<[^;{}]+?>|Comparison<[^;{}]+?>|Converter<[^;{}]+?>)\s+([A-Za-z_][A-Za-z0-9_]*)\b")
RESERVED_UNITY_FOLDER_SUFFIXES = (".framework", ".bundle", ".plugin", ".kext")

STUB_PAT = re.compile(r"\breturn\s+(?:default|0f?|false|null)\s*;\s*\}\s*$", re.M)
EMPTY_SETTER_PAT = re.compile(r"public\s+new\s+string\s+text\s*\{\s*get\s*\{\s*return\s+null;\s*\}\s*set\s*\{\s*\}\s*\}", re.S)

KNOWN_SDK_PREFIXES = (
    "AdjustSdk", "AudienceNetwork", "Facebook.", "Firebase.", "GameAnalytics",
    "Google.", "GoogleMobileAds", "MaxSdk", "Metica.", "StompyRobot.",
    "Unity.Purchasing", "Unity.Services", "UnityEngine.", "Unity.", "System.",
)


def scan_scripts(scripts_root: pathlib.Path, top_n: int):
    totals = collections.Counter()
    by_asm = {}
    file_scores = collections.Counter()
    suspected_stubs = []
    discarded_func_calls = []

    for entry in sorted(scripts_root.iterdir()):
        if not entry.is_dir():
            continue
        cs_files = list(entry.rglob("*.cs"))
        if not cs_files:
            continue

        asm_counts = collections.Counter()
        files_with_bombs = 0
        has_rewind = False
        stub_like = 0
        for f in cs_files:
            txt = f.read_text(encoding="utf-8", errors="ignore")
            if "__Rewind" in txt:
                has_rewind = True
            if len(txt) < 1200 and STUB_PAT.search(txt):
                stub_like += 1
            elif EMPTY_SETTER_PAT.search(txt):
                stub_like += 1
            score = 0
            for k, rx in PATTERNS.items():
                n = len(rx.findall(txt))
                if n:
                    asm_counts[k] += n
                    if has_rewind or not entry.name.startswith(KNOWN_SDK_PREFIXES):
                        totals[k] += n
                    if k != "rewind_ref":
                        score += n
            if score:
                files_with_bombs += 1
                file_scores[f"{entry.name}/{f.relative_to(entry).as_posix()}"] = score
            # Detect silently discarded non-void Func<...>/Predicate<...> delegate invocations
            if has_rewind or not entry.name.startswith(KNOWN_SDK_PREFIXES):
                dnames = set(NONVOID_DELEGATE_DECL.findall(txt))
                if dnames:
                    for lineno, line in enumerate(txt.splitlines(), 1):
                        s = line.strip()
                        if not s.endswith(");") or "=" in s or s.startswith("return "):
                            continue
                        for dname in dnames:
                            if dname in ("Start", "operation"):
                                continue
                            if re.match(rf"^(?:this\.)?{re.escape(dname)}(?:\??\.Invoke)?\s*\(.*\)\s*;$", s):
                                discarded_func_calls.append((f"{entry.name}/{f.relative_to(entry).as_posix()}:{lineno}", s))
                                totals["discarded_func_call"] += 1
                                break

        info = {
            "files": len(cs_files),
            "files_with_bombs": files_with_bombs,
            "has_rewind": has_rewind,
            "stub_like_files": stub_like,
            "counts": dict(asm_counts),
        }
        by_asm[entry.name] = info

        if not has_rewind and not entry.name.startswith(KNOWN_SDK_PREFIXES) and stub_like > 0:
            suspected_stubs.append((entry.name, len(cs_files), stub_like))

    return {
        "totals": dict(totals),
        "by_assembly": by_asm,
        "top_files": file_scores.most_common(top_n),
        "suspected_unrecovered_assemblies": suspected_stubs,
        "discarded_func_calls": discarded_func_calls,
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--scripts", required=True, help="Path to Unity project Assets/Scripts")
    ap.add_argument("--top", type=int, default=20)
    ap.add_argument("--json", help="Optional output JSON path")
    ap.add_argument("--fail-on-stub", action="store_true", help="Exit 1 if non-SDK unrecovered stubs exist")
    ap.add_argument("--strict", action="store_true", help="Exit 1 on any critical P0 runtime bomb")
    args = ap.parse_args()

    root = pathlib.Path(args.scripts)
    if not root.is_dir():
        print(f"ERROR: directory not found: {root}", file=sys.stderr)
        sys.exit(2)

    report = scan_scripts(root, args.top)
    # Also audit Unity Localization, TMP Atlas, reserved folders, etc.
    for event_key in ("event_remove_is_combine", "event_add_is_remove", "unity_event_null_listener",
                      "on_destroy_calls_add", "unwrapped_enum_parse", "app_is_editor_leak"):
        if report["totals"].get(event_key, 0):
            print(f"  [LIFECYCLE/EVENT WARN] {event_key}: {report['totals'][event_key]}x")
    assets_root = root.parent
    loc_mismatches = []
    groups_dir = assets_root / "AddressableAssetsData" / "AssetGroups"
    if groups_dir.is_dir():
        st_pat = re.compile(r"m_Address:\s*(Assets/[^\n]*?(?:Strings|StringTable)[^\n]*\.asset)")
        for grp in sorted(groups_dir.glob("*.asset")):
            gtxt = grp.read_text(encoding="utf-8", errors="ignore")
            for m in st_pat.finditer(gtxt):
                loc_mismatches.append((grp.name, m.group(1).strip()))
    report["localization_address_mismatches"] = loc_mismatches

    # Also audit Dynamic TMP_FontAsset external atlas PNGs (AssetRipper imports 1x1 empty dynamic atlases as RGBA32 instead of SingleChannel Alpha8, corrupting Arabic/CJK/dynamic text)
    tmp_atlas_bugs = []
    if assets_root.is_dir():
        guid_to_meta = {}
        for meta in assets_root.rglob("*.png.meta"):
            mtxt = meta.read_text(encoding="utf-8", errors="ignore")[:2048]
            gm = re.search(r"guid:\s*([0-9a-f]+)", mtxt)
            if gm:
                guid_to_meta[gm.group(1)] = (meta, mtxt)
        for asset in assets_root.rglob("*SDF*.asset"):
            try:
                head = asset.read_text(encoding="utf-8", errors="ignore")[:8192]
            except OSError:
                continue
            if "m_AtlasPopulationMode: 1" not in head:
                continue
            am = re.search(r"m_AtlasTextures:\s*\n\s*-\s*\{[^}]*guid:\s*([0-9a-f]+)", head)
            if not am:
                continue
            info = guid_to_meta.get(am.group(1))
            if not info:
                continue
            meta_path, mtxt = info
            tt = re.search(r"textureType:\s*(\d+)", mtxt)
            if not tt or tt.group(1) != "10":
                tmp_atlas_bugs.append((asset.relative_to(assets_root).as_posix(), meta_path.relative_to(assets_root).as_posix(), tt.group(1) if tt else "?"))
    report["dynamic_tmp_atlas_bugs"] = tmp_atlas_bugs

    # Audit Unity reserved bundle folder names (*.framework, *.bundle, *.plugin) and folder .meta missing folderAsset: yes
    reserved_folders = []
    broken_folder_metas = []
    if assets_root.is_dir():
        for d in assets_root.rglob("*"):
            if not d.is_dir():
                continue
            rel = d.relative_to(assets_root).as_posix()
            if d.name.lower().endswith(RESERVED_UNITY_FOLDER_SUFFIXES):
                reserved_folders.append(rel)
            meta = d.with_name(d.name + ".meta")
            if meta.is_file():
                mtxt = meta.read_text(encoding="utf-8", errors="ignore")[:512]
                if "folderAsset: yes" not in mtxt:
                    broken_folder_metas.append(rel)
    report["reserved_bundle_folders"] = reserved_folders
    report["broken_folder_metas"] = broken_folder_metas

    # Audit PresentationOverrides.json drift vs Addressables groups (if present)
    po_drift = []
    if groups_dir.is_dir():
        reg_addrs = set()
        for grp in groups_dir.glob("*.asset"):
            for m in re.finditer(r"m_Address:\s*(.+)", grp.read_text(encoding="utf-8", errors="ignore")):
                reg_addrs.add(m.group(1).strip().strip('"').strip("'"))
        for po_path in assets_root.rglob("PresentationOverrides.json"):
            try:
                po = json.loads(po_path.read_text(encoding="utf-8", errors="ignore"))
                for ov in po.get("overrides", []):
                    sp = ov.get("sourcePath", "")
                    if sp and sp not in reg_addrs:
                        po_drift.append((sp, ov.get("overridePath", "")))
            except Exception:
                pass
    report["presentation_override_drift"] = po_drift

    if args.json:
        pathlib.Path(args.json).write_text(json.dumps(report, indent=2), encoding="utf-8")

    print("=== RUNTIME BOMB TOTALS ===")
    for k, v in sorted(report["totals"].items(), key=lambda kv: -kv[1]):
        print(f"  {v:5d}x  {k}")

    print("\n=== SUSPECTED UNRECOVERED NON-SDK ASSEMBLIES ===")
    if not report["suspected_unrecovered_assemblies"]:
        print("  (none)")
    for name, total, stubs in report["suspected_unrecovered_assemblies"]:
        print(f"  {name:42s}  files={total:4d}  stub_like={stubs:4d}")

    if loc_mismatches:
        print(f"\n=== ADDRESSABLES LOCALIZATION STRINGTABLE ADDRESS MISMATCHES ({len(loc_mismatches)}) ===")
        for gname, addr in loc_mismatches[:20]:
            print(f"  {gname}: '{addr}' (Unity.Localization expects '{{TableName}}_{{LocaleCode}}' or '{{TableName}} Shared Data')")

    if tmp_atlas_bugs:
        print(f"\n=== DYNAMIC TMP FONT ATLAS FORMAT BUGS ({len(tmp_atlas_bugs)}) ===")
        for font_rel, meta_rel, tt in tmp_atlas_bugs[:20]:
            print(f"  {font_rel} -> {meta_rel} (textureType={tt}, must be 10/SingleChannel Alpha8 Uncompressed Readable)")

    if reserved_folders or broken_folder_metas:
        print(f"\n=== RESERVED/UNIMPORTED UNITY FOLDERS (reserved={len(reserved_folders)}, broken_meta={len(broken_folder_metas)}) ===")
        for rel in reserved_folders[:20]:
            print(f"  RESERVED FOLDER (Unity treats as opaque plugin bundle!): Assets/{rel}")
        for rel in broken_folder_metas[:20]:
            print(f"  MISSING 'folderAsset: yes' in .meta: Assets/{rel}.meta")

    if po_drift:
        print(f"\n=== PRESENTATION OVERRIDES ADDRESSABLES DRIFT ({len(po_drift)}) ===")
        for sp, op in po_drift[:15]:
            print(f"  UNREGISTERED sourcePath: {sp}  (override: {op})")

    if report["discarded_func_calls"]:
        print(f"\n=== SILENTLY DISCARDED NON-VOID DELEGATE CALLS ({len(report['discarded_func_calls'])}) ===")
        for loc, stmt in report["discarded_func_calls"][:25]:
            print(f"  {loc}: {stmt}")

    print(f"\n=== TOP {args.top} FILES BY BOMB COUNT ===")
    for f, score in report["top_files"]:
        print(f"  {score:4d}  {f}")

    if args.fail_on_stub and report["suspected_unrecovered_assemblies"]:
        sys.exit(1)

    if args.strict:
        critical_keys = (
            "ref_string_addr", "broken_async_finally", "dropped_finally",
            "frame", "undefined", "discarded_func_call",
            "event_remove_is_combine", "event_add_is_remove",
        )
        crit_found = {k: report["totals"][k] for k in critical_keys if report["totals"].get(k, 0) > 0}
        if crit_found:
            print("\n[STRICT FAIL] Critical runtime bombs detected:")
            for k, v in crit_found.items():
                print(f"  {v:5d}x  {k}")
            sys.exit(1)


if __name__ == "__main__":
    main()

#!/usr/bin/env python3
"""
Game-agnostic Unity Editor import guide & script-map generator for mobwind exports.

Reads a mobwind output directory containing assemblies/, src/, and optional
recovery-map.json / compile-check-report.json, then emits:
  - <out_dir>/UNITY-IMPORT-GUIDE.md
  - <out_dir>/script-map.json
  - <out_dir>/script-map.tsv
"""

from __future__ import annotations

import argparse
import json
import re
import struct
from collections import defaultdict
from pathlib import Path

UNITY_PREFIXES = (
    "UnityEngine",
    "UnityEditor",
    "Unity.",
    "System",
    "mscorlib",
    "netstandard",
    "Mono.",
)

COMMON_UPM_PREFIXES = (
    "Newtonsoft.Json",
    "UniTask",
    "Cysharp.",
    "VContainer",
    "MessagePipe",
    "R3",
    "TMPro",
    "DOTween",
    "LitMotion",
    "MemoryPack",
    "MessagePack",
    "NUnit",
    "Firebase",
    "Google.",
    "Coffee.",
    "Spine",
    "Odin",
    "Sirenix",
    "PrimeTween",
    "Febucci",
    "Sentry",
)

MONO_BASE_RE = re.compile(
    r"\b(?:public|internal|private|protected)?\s*(?:sealed\s+|abstract\s+)?(?:partial\s+)?class\s+(?P<cls>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*(?P<bases>[^{]+)"
)
NS_RE = re.compile(r"^\s*namespace\s+(?P<ns>[A-Za-z0-9_.]+)", re.MULTILINE)
CREATE_ASSET_MENU_RE = re.compile(r"\[\s*CreateAssetMenu\b")
META_GUID_RE = re.compile(r"^guid:\s*([0-9a-fA-F]{32})\b", re.MULTILINE)
MSCRIPT_RE = re.compile(r"m_Script:\s*\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-fA-F]{32}),\s*type:\s*\d+\}")
UNITY_SCRIPT_BASES = {"MonoBehaviour", "ScriptableObject", "StateMachineBehaviour", "NetworkBehaviour"}


def _md4_digest(data: bytes) -> bytes:
    """Pure-Python MD4 (RFC 1320) for Unity's deterministic DLL script fileID hash."""
    def lrot(x: int, n: int) -> int:
        return ((x << n) | (x >> (32 - n))) & 0xFFFFFFFF

    msg = bytearray(data)
    bit_len = len(msg) * 8
    msg.append(0x80)
    while len(msg) % 64 != 56:
        msg.append(0)
    msg.extend(struct.pack("<Q", bit_len))

    a, b, c, d = 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476
    for off in range(0, len(msg), 64):
        x = list(struct.unpack_from("<16I", msg, off))
        aa, bb, cc, dd = a, b, c, d

        for i in range(16):
            s = (3, 7, 11, 19)[i % 4]
            f = (b & c) | ((~b & 0xFFFFFFFF) & d)
            a = lrot((a + f + x[i]) & 0xFFFFFFFF, s)
            a, b, c, d = d, a, b, c

        for i in range(16):
            k = (i % 4) * 4 + (i // 4)
            s = (3, 5, 9, 13)[i % 4]
            f = (b & c) | (b & d) | (c & d)
            a = lrot((a + f + x[k] + 0x5A827999) & 0xFFFFFFFF, s)
            a, b, c, d = d, a, b, c

        order = (0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15)
        for i in range(16):
            s = (3, 9, 11, 15)[i % 4]
            f = b ^ c ^ d
            a = lrot((a + f + x[order[i]] + 0x6ED9EBA1) & 0xFFFFFFFF, s)
            a, b, c, d = d, a, b, c

        a = (a + aa) & 0xFFFFFFFF
        b = (b + bb) & 0xFFFFFFFF
        c = (c + cc) & 0xFFFFFFFF
        d = (d + dd) & 0xFFFFFFFF

    return struct.pack("<4I", a, b, c, d)


def unity_dll_file_id(namespace: str, class_name: str) -> int:
    payload = f"s\x00\x00\x00{namespace}{class_name}".encode("utf-8")
    return struct.unpack("<i", _md4_digest(payload)[:4])[0]


def cross_reference_assetripper(export_dir: Path, primary: str, scripts: list[dict]) -> dict | None:
    """Match script-map entries against AssetRipper .unity/.prefab/.asset m_Script references."""
    assets_dir = export_dir / "Assets" if (export_dir / "Assets").is_dir() else export_dir
    if not assets_dir.is_dir():
        return None

    # 1. Index .cs.meta GUIDs (script export mode)
    guid_to_script: dict[str, dict] = {}
    scripts_by_name: dict[str, list[dict]] = defaultdict(list)
    for s in scripts:
        scripts_by_name[s["class_name"]].append(s)

    scripts_root = assets_dir / "Scripts" / primary
    if scripts_root.is_dir():
        for meta in scripts_root.rglob("*.cs.meta"):
            m = META_GUID_RE.search(meta.read_text(encoding="utf-8", errors="ignore"))
            if not m:
                continue
            cls = meta.name[:-8]  # strip .cs.meta
            matches = scripts_by_name.get(cls, [])
            if len(matches) == 1:
                guid_to_script[m.group(1).lower()] = matches[0]

    # 2. Index .dll.meta GUID + deterministic MD4 fileID (DLL export mode)
    dll_meta = assets_dir / "Plugins" / f"{primary}.dll.meta"
    dll_guid: str | None = None
    dll_fid_to_script: dict[int, dict] = {}
    if dll_meta.is_file():
        m = META_GUID_RE.search(dll_meta.read_text(encoding="utf-8", errors="ignore"))
        if m:
            dll_guid = m.group(1).lower()
            for s in scripts:
                fid = unity_dll_file_id(s["namespace"], s["class_name"])
                dll_fid_to_script[fid] = s

    # Scan .unity, .prefab, and .asset YAML files for m_Script refs.
    usage: dict[str, set[str]] = defaultdict(set)
    script_by_full = {s["full_name"]: s for s in scripts}
    scanned_assets = 0
    for ext in ("*.unity", "*.prefab", "*.asset"):
        for asset in assets_dir.rglob(ext):
            scanned_assets += 1
            try:
                text = asset.read_text(encoding="utf-8", errors="ignore")
            except OSError:
                continue
            if "m_Script:" not in text:
                continue
            rel_asset = str(asset.relative_to(assets_dir)).replace("\\", "/")
            for fid_s, guid in MSCRIPT_RE.findall(text):
                g = guid.lower()
                hit = None
                if dll_guid and g == dll_guid:
                    hit = dll_fid_to_script.get(int(fid_s))
                elif g in guid_to_script:
                    hit = guid_to_script[g]
                if hit:
                    usage[hit["full_name"]].add(rel_asset)

    rows = []
    for full, assets in sorted(usage.items()):
        s = script_by_full[full]
        rows.append({
            "full_name": full,
            "unity_kind": s["unity_kind"],
            "highest_gap_tier": s["highest_gap_tier"],
            "has_rewind_note": s["has_rewind_note"],
            "source_file": s["source_file"],
            "asset_count": len(assets),
            "sample_assets": sorted(assets)[:5],
        })

    rows.sort(key=lambda r: ({"P0": 0, "P1": 1, "P2": 2, "P3": 3, "CLEAN": 4}.get(r["highest_gap_tier"], 5), -r["asset_count"], r["full_name"]))
    return {
        "schema_version": 1,
        "export_dir": str(export_dir),
        "primary_assembly": primary,
        "mode": "dll" if dll_guid else ("script" if guid_to_script else "unmatched"),
        "scanned_asset_files": scanned_assets,
        "matched_scripts": len(rows),
        "flagged_scripts": sum(1 for r in rows if r["has_rewind_note"] or r["highest_gap_tier"] in ("P0", "P1")),
        "rows": rows,
    }


def classify_assembly(name: str) -> str:
    if name in ("Assembly-CSharp", "Assembly-CSharp-firstpass"):
        return "game"
    if any(name == p or name.startswith(p + ".") or (p.endswith(".") and name.startswith(p)) for p in UNITY_PREFIXES):
        return "unity_or_bcl"
    if any(name == p or name.startswith(p + ".") or (p.endswith(".") and name.startswith(p)) for p in COMMON_UPM_PREFIXES):
        return "third_party"
    return "game_or_custom"


def scan_scripts(src_dir: Path, assembly: str, gap_by_file: dict[str, str], gap_by_type: dict[str, str]) -> list[dict]:
    asm_src = src_dir / assembly
    if not asm_src.is_dir():
        return []
    items = []
    for cs in sorted(asm_src.rglob("*.cs")):
        text = cs.read_text(encoding="utf-8", errors="ignore")
        rel = str(cs.relative_to(src_dir)).replace("\\", "/")
        ns_match = NS_RE.search(text)
        ns = ns_match.group("ns") if ns_match else ""
        has_note = "__Rewind.Note(" in text
        has_unset = "__Rewind.Unset" in text
        has_menu = bool(CREATE_ASSET_MENU_RE.search(text))
        for m in MONO_BASE_RE.finditer(text):
            cls = m.group("cls")
            bases = [b.strip().split("<")[0].split(".")[-1] for b in m.group("bases").split(",")]
            kind = next((b for b in bases if b in UNITY_SCRIPT_BASES), None)
            if not kind:
                continue
            items.append({
                "assembly": assembly,
                "namespace": ns,
                "class_name": cls,
                "full_name": f"{ns}.{cls}" if ns else cls,
                "unity_kind": kind,
                "has_create_asset_menu": has_menu,
                "source_file": rel,
                "has_rewind_note": has_note,
                "uses_rewind_unset": has_unset,
                "highest_gap_tier": gap_by_file.get(rel) or gap_by_type.get(f"{ns}.{cls}" if ns else cls, "CLEAN"),
            })
    return items


def main() -> int:
    ap = argparse.ArgumentParser(description="Generate UNITY-IMPORT-GUIDE.md and script-map.json for a mobwind export")
    ap.add_argument("out_dir", help="mobwind output directory")
    ap.add_argument("--assembly", help="Primary game assembly name (default: inferred from src/ subfolders)")
    ap.add_argument("--unity-version", default="", help="Optional Unity version label")
    ap.add_argument("--assetripper-export", help="Optional AssetRipper ExportedProject dir for scene/prefab script audit")
    args = ap.parse_args()

    out_dir = Path(args.out_dir)
    asm_dir = out_dir / "assemblies"
    src_dir = out_dir / "src"
    if not asm_dir.is_dir():
        raise SystemExit(f"missing assemblies dir: {asm_dir}")

    dll_names = sorted(p.stem for p in asm_dir.glob("*.dll"))
    groups: dict[str, list[str]] = {"game": [], "game_or_custom": [], "third_party": [], "unity_or_bcl": []}
    for name in dll_names:
        groups[classify_assembly(name)].append(name)

    primary = args.assembly
    if not primary and src_dir.is_dir():
        subdirs = [d.name for d in sorted(src_dir.iterdir()) if d.is_dir()]
        if len(subdirs) == 1:
            primary = subdirs[0]

    # Map source files and declaring top-level types to their highest recovery tier.
    tier_rank = {"P0": 0, "P1": 1, "P2": 2, "P3": 3}
    gap_by_file: dict[str, str] = {}
    gap_by_type: dict[str, str] = {}
    rmap_path = out_dir / "recovery-map.json"
    rmap = json.loads(rmap_path.read_text(encoding="utf-8")) if rmap_path.is_file() else None
    if rmap:
        for m in rmap.get("methods", []):
            t = m.get("tier")
            if t not in tier_rank:
                continue
            sf = (m.get("source_file") or "").replace("\\", "/")
            if sf:
                prev = gap_by_file.get(sf)
                if prev is None or tier_rank[t] < tier_rank[prev]:
                    gap_by_file[sf] = t
            full_method = m.get("method") or ""
            if "::" in full_method:
                decl_type = full_method.split("::", 1)[0].split("/", 1)[0]
                prev_t = gap_by_type.get(decl_type)
                if prev_t is None or tier_rank[t] < tier_rank[prev_t]:
                    gap_by_type[decl_type] = t

    cc_path = out_dir / "compile-check-report.json"
    cc = json.loads(cc_path.read_text(encoding="utf-8")) if cc_path.is_file() else None

    scripts = scan_scripts(src_dir, primary, gap_by_file, gap_by_type) if primary and src_dir.is_dir() else []

    # Save script-map.json and script-map.tsv
    (out_dir / "script-map.json").write_text(json.dumps({
        "schema_version": 1,
        "primary_assembly": primary,
        "script_count": len(scripts),
        "scripts": scripts,
    }, indent=2), encoding="utf-8")

    tsv_lines = ["assembly\tfull_name\tunity_kind\thighest_gap_tier\thas_rewind_note\tcreate_asset_menu\tsource_file"]
    for s in scripts:
        tsv_lines.append(
            f"{s['assembly']}\t{s['full_name']}\t{s['unity_kind']}\t{s['highest_gap_tier']}\t"
            f"{int(s['has_rewind_note'])}\t{int(s['has_create_asset_menu'])}\t{s['source_file']}"
        )
    (out_dir / "script-map.tsv").write_text("\n".join(tsv_lines) + "\n", encoding="utf-8")

    # Build UNITY-IMPORT-GUIDE.md
    lines = [
        "# Unity Editor Import Guide",
        "",
        f"> Export directory: `{out_dir}`",
    ]
    if args.unity_version:
        lines.append(f"> Detected Unity version: **`{args.unity_version}`**")
    if primary:
        lines.append(f"> Primary game assembly: **`{primary}`**")
    lines.extend([
        "",
        "## 1. Recommended Import Checklist",
        "",
        "1. Create a matching Unity project (same major/minor version when possible).",
        "2. Enable **Allow 'unsafe' Code** in Player Settings (or on generated `.asmdef` files).",
        "3. **Do NOT copy** rebuilt `UnityEngine.*.dll`, `mscorlib.dll`, or `System.*.dll` into Unity — Unity supplies the real runtime assemblies.",
        "4. Install third-party packages (`UniTask`, `VContainer`, `MessagePipe`, `Newtonsoft.Json`, `TextMeshPro`, etc.) from UPM / NuGet instead of copying decompiled third-party code.",
        "5. Import **TMP Essential Resources** (`Window > TextMeshPro > Import TMP Essential Resources`) before debugging magenta UI text/icons.",
        f"6. Copy only the game-owned source (`src/{primary or '<GameAssembly>'}/`, including `__Rewind.cs` and `__RewindPrecision.cs`), preserving every AssetRipper `.cs.meta` GUID.",
        "7. If Addressables `m_SerializeEntries` is empty, repopulate entries, register a runtime `IResourceLocator` alias resolver, and keep referenced assets outside `Assets/Packages/`.",
        "8. In custom lit/toon URP shaders, gate vertex-color multiplication behind `#ifdef _VERTEXPAINT_ON` so non-vertex-painted meshes do not render black.",
        "9. Fix any non-`CS0617` Roslyn errors listed below (`CS0617` on `[CreateAssetMenu]` vanishes automatically inside real Unity).",
        "10. Pair `script-map.tsv` with your AssetRipper scenes/prefabs to verify script bindings and check which `MonoBehaviour`/`ScriptableObject` scripts have `P0` gaps.",
        "11. **Play Mode debugging tips:** always delete `Temp/__Backupscenes` after killing a wedged Editor (prevents silent `Scene Backup Detected` modal), and remember games may set `Debug.unityLogger.filterLogType = LogType.Error` at boot (use file-flushed breadcrumbs when diagnosing hangs).",
        "",
        "## 2. Assembly Classification",
        "",
        f"- **Game / custom ({len(groups['game'] + groups['game_or_custom'])})**: compile from `src/` (verify custom SDKs before copying).",
        f"- **Third-party / UPM candidates ({len(groups['third_party'])})**: install official packages when available.",
        f"- **Unity Engine / BCL ({len(groups['unity_or_bcl'])})**: **replace with real Unity runtime** (keep `assemblies/` only for offline inspection/compile-check).",
        "",
        "### Game / Custom Assemblies",
        ", ".join(f"`{a}`" for a in (groups["game"] + groups["game_or_custom"])[:40]) or "_(none)_",
        "",
        "### Third-Party / UPM Candidates",
        ", ".join(f"`{a}`" for a in groups["third_party"][:40]) or "_(none)_",
        "",
    ])

    if cc:
        s = cc.get("summary", {})
        lines.extend([
            "## 3. Offline Roslyn Compile-Check Summary",
            "",
            f"- Clean files (0 errors): **{s.get('clean_files', 0)} / {s.get('total_cs_files', 0)}** (**{s.get('clean_file_pct', 0.0):.1f}%**)",
            f"- Total errors: **{s.get('total_errors', 0)}** across **{s.get('unique_error_codes', 0)}** error codes",
            "",
            "| Code | Count | Files | Note |",
            "|---|---:|---:|---|",
        ])
        for item in cc.get("error_codes", [])[:10]:
            note = "Clears automatically in real Unity" if item["code"] == "CS0617" else item.get("hint", "")
            lines.append(f"| `{item['code']}` | {item['count']} | {item['file_count']} | {note} |")
        lines.append("")

    if scripts:
        clean_s = sum(1 for x in scripts if not x["has_rewind_note"])
        p0_s = [x for x in scripts if x["highest_gap_tier"] == "P0"]
        lines.extend([
            "## 4. Unity Script Map (`MonoBehaviour` / `ScriptableObject`)",
            "",
            f"- Total Unity scripts detected in `{primary}`: **{len(scripts)}** (**{clean_s}** with zero `__Rewind.Note` markers)",
            f"- Scripts touching a `P0` method: **{len(p0_s)}**",
            "- Full table: `script-map.tsv` / `script-map.json`",
            "",
        ])
        if p0_s:
            lines.append("| Script | Kind | Source File |")
            lines.append("|---|---|---|")
            for x in p0_s[:25]:
                lines.append(f"| `{x['full_name']}` | `{x['unity_kind']}` | `{x['source_file']}` |")
            lines.append("")

    if rmap:
        rs = rmap.get("summary", {})
        lines.extend([
            "## 5. Recovery Priority Summary",
            "",
            f"- Incomplete methods: **{rs.get('total_incomplete', 0)}** (stubs: **{rs.get('stub_count', 0)}**)",
            f"- Tiers: `P0={rs.get('tiers', {}).get('P0', 0)}` (fix first), `P1={rs.get('tiers', {}).get('P1', 0)}`, `P2={rs.get('tiers', {}).get('P2', 0)}`, `P3={rs.get('tiers', {}).get('P3', 0)}` (safe to skip initially).",
            "",
        ])
        traps = (rmap.get("cs_audit") or {}).get("runtime_traps") or []
        if traps:
            lines.extend([
                "### Play Mode Runtime Traps (Fix Before Entering Play Mode)",
                "",
                "| Severity | Trap | Hits | Files | Note |",
                "|---|---|---:|---:|---|",
            ])
            for t in traps:
                lines.append(f"| **{t['severity']}** | `{t['id']}` | {t['hits']} | {t['files']} | {t['description']} |")
            lines.append("")

    if args.assetripper_export and primary and scripts:
        audit = cross_reference_assetripper(Path(args.assetripper_export), primary, scripts)
        if audit:
            audit_path = out_dir / "scene-script-audit.json"
            audit_path.write_text(json.dumps(audit, indent=2), encoding="utf-8")
            flagged = [r for r in audit["rows"] if r["has_rewind_note"] or r["highest_gap_tier"] in ("P0", "P1", "P2")]
            lines.extend([
                "## 6. Missing / Incomplete / P0 Scripts Used by Scenes & Prefabs",
                "",
                f"- AssetRipper export: `{audit['export_dir']}` (mode: `{audit['mode']}`)",
                f"- Scanned YAML assets (`.unity`, `.prefab`, `.asset`): **{audit['scanned_asset_files']}**",
                f"- Scripts referenced in scenes/prefabs/assets: **{audit['matched_scripts']}** (**{audit['flagged_scripts']}** flagged `P0`/`P1` or containing `__Rewind.Note`)",
                f"- Full audit: `{audit_path.name}`",
                "",
            ])
            if flagged:
                lines.append("| Script | Kind | Tier | Marker | Refs | Sample Asset |")
                lines.append("|---|---|---|---|---:|---|")
                for r in flagged[:30]:
                    sample = r["sample_assets"][0] if r["sample_assets"] else ""
                    lines.append(
                        f"| `{r['full_name']}` | `{r['unity_kind']}` | `{r['highest_gap_tier']}` | "
                        f"{'yes' if r['has_rewind_note'] else 'no'} | {r['asset_count']} | `{sample}` |"
                    )
                lines.append("")
            print(f"wrote {audit_path} ({audit['matched_scripts']} matched, {audit['flagged_scripts']} flagged)")

    (out_dir / "UNITY-IMPORT-GUIDE.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"wrote {out_dir / 'UNITY-IMPORT-GUIDE.md'}")
    print(f"wrote {out_dir / 'script-map.json'} ({len(scripts)} Unity scripts)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

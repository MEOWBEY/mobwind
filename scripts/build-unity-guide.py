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
UNITY_SCRIPT_BASES = {"MonoBehaviour", "ScriptableObject", "StateMachineBehaviour", "NetworkBehaviour"}


def classify_assembly(name: str) -> str:
    if name in ("Assembly-CSharp", "Assembly-CSharp-firstpass"):
        return "game"
    if any(name == p or name.startswith(p + ".") or (p.endswith(".") and name.startswith(p)) for p in UNITY_PREFIXES):
        return "unity_or_bcl"
    if any(name == p or name.startswith(p + ".") or (p.endswith(".") and name.startswith(p)) for p in COMMON_UPM_PREFIXES):
        return "third_party"
    return "game_or_custom"


def scan_scripts(src_dir: Path, assembly: str, gap_by_file: dict[str, str]) -> list[dict]:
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
                "highest_gap_tier": gap_by_file.get(rel, "CLEAN"),
            })
    return items


def main() -> int:
    ap = argparse.ArgumentParser(description="Generate UNITY-IMPORT-GUIDE.md and script-map.json for a mobwind export")
    ap.add_argument("out_dir", help="mobwind output directory")
    ap.add_argument("--assembly", help="Primary game assembly name (default: inferred from src/ subfolders)")
    ap.add_argument("--unity-version", default="", help="Optional Unity version label")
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

    # Map source files to their highest recovery tier if recovery-map.json exists.
    tier_rank = {"P0": 0, "P1": 1, "P2": 2, "P3": 3}
    gap_by_file: dict[str, str] = {}
    rmap_path = out_dir / "recovery-map.json"
    rmap = json.loads(rmap_path.read_text(encoding="utf-8")) if rmap_path.is_file() else None
    if rmap:
        for m in rmap.get("methods", []):
            sf = (m.get("source_file") or "").replace("\\", "/")
            t = m.get("tier")
            if not sf or t not in tier_rank:
                continue
            prev = gap_by_file.get(sf)
            if prev is None or tier_rank[t] < tier_rank[prev]:
                gap_by_file[sf] = t

    cc_path = out_dir / "compile-check-report.json"
    cc = json.loads(cc_path.read_text(encoding="utf-8")) if cc_path.is_file() else None

    scripts = scan_scripts(src_dir, primary, gap_by_file) if primary and src_dir.is_dir() else []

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
        f"5. Copy only the game-owned source (`src/{primary or '<GameAssembly>'}/`, including `__Rewind.cs` and `__RewindPrecision.cs`).",
        "6. Fix any non-`CS0617` Roslyn errors listed below (`CS0617` on `[CreateAssetMenu]` vanishes automatically inside real Unity).",
        "7. Pair `script-map.tsv` with your AssetRipper scenes/prefabs to verify script bindings and check which `MonoBehaviour`/`ScriptableObject` scripts have `P0` gaps.",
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

    (out_dir / "UNITY-IMPORT-GUIDE.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"wrote {out_dir / 'UNITY-IMPORT-GUIDE.md'}")
    print(f"wrote {out_dir / 'script-map.json'} ({len(scripts)} Unity scripts)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

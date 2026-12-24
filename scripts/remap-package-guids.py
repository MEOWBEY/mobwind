#!/usr/bin/env python3
"""Remap AssetRipper script GUIDs in Unity YAML assets to real UPM/package GUIDs.

Supports both AssetRipper export modes:
  1. Decompiled mode (default): builds a localGuid -> realPackageGuid map by comparing
     decompiled package script `.cs.meta` files under `<Assets>/Scripts/<Package>/`
     against real `.cs.meta` files inside `<Project>/Library/PackageCache/` (or any
     extra `--package-dir`). Ambiguous filename matches are skipped safely unless
     disambiguated by matching namespace.
  2. Hybrid/DLL mode (`--ugui-synth`): remaps AssetRipper's synthetic per-assembly
     uGUI GUID (`d3e719b59ab71ba3f6b398058c866280`) to real Unity uGUI GUIDs.

Usage:
  python scripts/remap-package-guids.py --assets <project/Assets> \
      --package-cache <project/Library/PackageCache> [--dry-run] [--ugui-synth]
"""
from __future__ import annotations

import argparse
import os
import re
import shutil
import sys
from collections import defaultdict
from pathlib import Path

GUID_RE = re.compile(r"^guid:\s*([0-9a-f]{32})\b", re.MULTILINE)
NS_RE = re.compile(r"^\s*namespace\s+([A-Za-z_][\w.]*)", re.MULTILINE)
SCRIPT_REF_RE = re.compile(
    r"m_Script:\s*\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-f]{32}),\s*type:\s*\d+\}"
)
YAML_EXTS = (".unity", ".prefab", ".asset")

DEFAULT_PACKAGE_PREFIXES = (
    "UnityEngine.UI",
    "Unity.TextMeshPro",
    "Unity.RenderPipelines.",
    "Unity.InputSystem",
    "Unity.Localization",
    "Unity.Addressables",
    "Unity.ResourceManager",
    "Unity.Cinemachine",
    "Unity.Timeline",
    "Unity.Mathematics",
    "Unity.Collections",
    "Unity.Burst",
)

UGUI_SYNTH = "d3e719b59ab71ba3f6b398058c866280"
FILEID_TO_UGUI: dict[str, tuple[str, str]] = {
    "-765806418":  ("fe87c0e1cc204ed48ad3b37840f39efc", "Image"),
    "708705254":   ("5f7201a12d95ffc409449d95f23cf332", "Text"),
    "1392445389":  ("4e29b1a8efbd4b44bb3f3716e73f07ff", "Button"),
    "-113659843":  ("67db9e8f0e2ae9c40bc1e2b64352a6b4", "Slider"),
    "-2061169968": ("2a4db7a114972834c8e4117be1d82ba3", "Scrollbar"),
    "1367256648":  ("1aa08ab6e0800fa44ae55d278d1423e3", "ScrollRect"),
    "1573420865":  ("cfabb0440166ab443bba8876756fdfa9", "Shadow"),
    "-900027084":  ("e19747de3f5aca642ab2be37e372fb86", "Outline"),
    "-1200242548": ("31a19414c41e5ae4aae2af33fee712f6", "Mask"),
    "1980459831":  ("0cd44c1031e13a943bb63640046fad76", "CanvasScaler"),
    "1301386320":  ("dc42784cf147c0c48a680349fa168899", "GraphicRaycaster"),
    "-619905303":  ("76c392e42b5098c458856cdf6ecaaaa1", "EventSystem"),
    "1077351063":  ("4f231c4fb786f3946a6b90b886c48677", "StandaloneInputModule"),
    "575553740":   ("d199490a83bb2b844b9695cbf13b01ef", "InputField"),
    "2109663825":  ("9085046f02f69544eb97fd06b6048fe2", "Toggle"),
    "-146154839":  ("3312d7739989d2b4e91e6319e9a96d76", "RectMask2D"),
    "1679637790":  ("306cc8c2b49d7114eaa3623786fc2126", "LayoutElement"),
    "-405508275":  ("30649d3a9faa99c48a7b1166b86bf2a0", "HorizontalLayoutGroup"),
    "1297475563":  ("59f8146938fff824cb5fd77236b75775", "VerticalLayoutGroup"),
    "1741964061":  ("3245ec927659c4140ac4f8d17403cc18", "ContentSizeFitter"),
    "-1862395651": ("d0b148fe25e99eb48b9724523833bab1", "EventTrigger"),
    "-2095666955": ("8a8695521f0d02e499659fee002a26c2", "GridLayoutGroup"),
    "-1254083943": ("86710e43de46f6f4bac7c8e50813a599", "AspectRatioFitter"),
    "-98529514":   ("1344c3c82d62a2a41a3576d8abb8e3ea", "RawImage"),
}


def read_guid(meta_path: Path) -> str | None:
    try:
        m = GUID_RE.search(meta_path.read_text(encoding="utf-8", errors="replace"))
        return m.group(1) if m else None
    except OSError:
        return None


def read_namespace(cs_path: Path) -> str:
    try:
        text = cs_path.read_text(encoding="utf-8", errors="replace")[:4096]
        m = NS_RE.search(text)
        return m.group(1) if m else ""
    except OSError:
        return ""


def index_real_package_scripts(roots: list[Path]) -> tuple[dict[tuple[str, str], set[str]], dict[str, set[str]]]:
    by_ns_name: dict[tuple[str, str], set[str]] = defaultdict(set)
    by_name: dict[str, set[str]] = defaultdict(set)
    for root in roots:
        if not root.is_dir():
            continue
        for dirpath, _, filenames in os.walk(root):
            for fname in filenames:
                if not fname.endswith(".cs.meta"):
                    continue
                meta = Path(dirpath) / fname
                cs = Path(dirpath) / fname[:-5]
                guid = read_guid(meta)
                if not guid:
                    continue
                stem = cs.stem
                by_name[stem].add(guid)
                ns = read_namespace(cs) if cs.is_file() else ""
                by_ns_name[(ns, stem)].add(guid)
    return by_ns_name, by_name


def is_selected_package_dir(name: str, explicit: list[str]) -> bool:
    if explicit:
        return name in explicit
    return any(name == p or name.startswith(p) for p in DEFAULT_PACKAGE_PREFIXES)


def build_guid_map(
    scripts_dir: Path,
    package_roots: list[Path],
    explicit_packages: list[str],
) -> tuple[dict[str, str], list[str], list[str]]:
    by_ns_name, by_name = index_real_package_scripts(package_roots)
    guid_map: dict[str, str] = {}
    unmapped: list[str] = []
    ambiguous: list[str] = []

    if not scripts_dir.is_dir():
        return guid_map, unmapped, ambiguous

    for pkg_dir in sorted(p for p in scripts_dir.iterdir() if p.is_dir()):
        if not is_selected_package_dir(pkg_dir.name, explicit_packages):
            continue
        for dirpath, _, filenames in os.walk(pkg_dir):
            for fname in filenames:
                if not fname.endswith(".cs.meta"):
                    continue
                meta = Path(dirpath) / fname
                cs = Path(dirpath) / fname[:-5]
                local_guid = read_guid(meta)
                if not local_guid:
                    continue
                stem = cs.stem
                ns = read_namespace(cs) if cs.is_file() else ""
                hits = by_ns_name.get((ns, stem), set())
                if len(hits) != 1:
                    hits_name = by_name.get(stem, set())
                    hits = hits_name if len(hits_name) == 1 else hits
                if len(hits) == 1:
                    real_guid = next(iter(hits))
                    if real_guid != local_guid:
                        guid_map[local_guid] = real_guid
                elif len(hits) > 1:
                    ambiguous.append(f"{pkg_dir.name}/{ns + '.' if ns else ''}{stem} ({len(hits)} matches)")
                else:
                    unmapped.append(f"{pkg_dir.name}/{ns + '.' if ns else ''}{stem}")

    return guid_map, unmapped, ambiguous


def rewrite_yaml_files(
    assets_dir: Path,
    guid_map: dict[str, str],
    use_ugui_synth: bool,
    dry_run: bool,
    no_backup: bool,
) -> tuple[int, int, int, dict[str, int]]:
    files_changed = 0
    local_hits = 0
    synth_hits = 0
    unmapped_synth: dict[str, int] = defaultdict(int)

    for dirpath, _, filenames in os.walk(assets_dir):
        for fname in filenames:
            if not fname.endswith(YAML_EXTS):
                continue
            path = Path(dirpath) / fname
            try:
                text = path.read_text(encoding="utf-8", errors="replace")
            except OSError:
                continue

            if "m_Script:" not in text:
                continue

            changed_here = False

            def sub(m: re.Match[str]) -> str:
                nonlocal changed_here, local_hits, synth_hits
                fid, guid = m.group(1), m.group(2)
                if use_ugui_synth and guid == UGUI_SYNTH:
                    hit = FILEID_TO_UGUI.get(fid)
                    if hit:
                        real_guid, _ = hit
                        synth_hits += 1
                        changed_here = True
                        return f"m_Script: {{fileID: 11500000, guid: {real_guid}, type: 3}}"
                    unmapped_synth[fid] += 1
                    return m.group(0)
                real_guid = guid_map.get(guid)
                if real_guid:
                    local_hits += 1
                    changed_here = True
                    return f"m_Script: {{fileID: 11500000, guid: {real_guid}, type: 3}}"
                return m.group(0)

            out = SCRIPT_REF_RE.sub(sub, text)
            if changed_here and out != text:
                files_changed += 1
                if not dry_run:
                    if not no_backup:
                        bak = path.with_suffix(path.suffix + ".bak")
                        if not bak.exists():
                            shutil.copy2(path, bak)
                    path.write_text(out, encoding="utf-8", newline="")

    return files_changed, local_hits, synth_hits, dict(unmapped_synth)


def main() -> int:
    ap = argparse.ArgumentParser(
        description="Remap AssetRipper script GUIDs (Decompiled local GUIDs and/or Hybrid synthetic uGUI GUID) to real Unity package GUIDs."
    )
    ap.add_argument("--assets", required=True, help="Path to Unity project Assets/ directory")
    ap.add_argument("--package-cache", help="Path to Unity project Library/PackageCache/ directory")
    ap.add_argument("--package-dir", action="append", default=[], help="Extra directory of real package .cs/.cs.meta files (repeatable)")
    ap.add_argument("--package", action="append", default=[], help="Specific folder name under Assets/Scripts/ to remap (repeatable; default: common Unity/UPM packages)")
    ap.add_argument("--ugui-synth", action="store_true", help="Also remap AssetRipper Hybrid/DLL synthetic uGUI GUID (d3e719b5...)")
    ap.add_argument("--dry-run", action="store_true", help="Report matches without modifying files")
    ap.add_argument("--no-backup", action="store_true", help="Skip creating one-time .bak files")
    args = ap.parse_args()

    assets_dir = Path(args.assets)
    if not assets_dir.is_dir():
        sys.exit(f"error: --assets directory not found: {assets_dir}")

    pkg_roots: list[Path] = []
    if args.package_cache:
        pkg_roots.append(Path(args.package_cache))
    pkg_roots.extend(Path(p) for p in args.package_dir)

    guid_map: dict[str, str] = {}
    unmapped: list[str] = []
    ambiguous: list[str] = []
    if pkg_roots:
        guid_map, unmapped, ambiguous = build_guid_map(assets_dir / "Scripts", pkg_roots, args.package)
        print(f"package GUID map: {len(guid_map)} remappable, {len(ambiguous)} ambiguous, {len(unmapped)} unmapped")

    if not guid_map and not args.ugui_synth:
        print("nothing to remap (provide --package-cache / --package-dir and/or --ugui-synth)")
        return 0

    files_changed, local_hits, synth_hits, unmapped_synth = rewrite_yaml_files(
        assets_dir, guid_map, args.ugui_synth, args.dry_run, args.no_backup
    )
    mode = "DRY-RUN" if args.dry_run else "APPLIED"
    print(f"{mode}: files={files_changed} package_refs={local_hits} ugui_synth_refs={synth_hits}")
    if unmapped_synth:
        for fid, cnt in sorted(unmapped_synth.items(), key=lambda kv: -kv[1]):
            print(f"UNMAPPED_UGUI_SYNTH: fileID={fid} count={cnt}")
    if ambiguous:
        for item in ambiguous[:20]:
            print(f"AMBIGUOUS: {item}")
    if unmapped:
        for item in unmapped[:20]:
            print(f"UNMAPPED_SCRIPT: {item}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

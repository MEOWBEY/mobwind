#!/usr/bin/env python3
"""
One-click Post-AssetRipper repair orchestrator for Unity IL2CPP recovery projects.

Performs disk-level repairs that MUST run before/outside Unity AssetDatabase import,
optionally installs or invokes PostAssetRipperRepair.cs inside Unity (via unity-pipeline),
and runs audit-runtime-bombs.py for a complete pre-Play-Mode health report.

What it fixes automatically:
  1. Renames Unity-reserved bundle folders under Assets/ (*.framework, *.bundle, *.plugin)
     so Unity doesn't treat them as opaque native plugins and skip importing hundreds of
     exported assets (preserves all child .meta GUIDs!).
  2. Repairs folder .meta files missing `folderAsset: yes` + `DefaultImporter:`.
  3. Optionally installs `Assets/Editor/PostAssetRipperRepair.cs` OR runs it immediately
     against a running Unity Editor (`--run-in-unity`) with `--catalog-bin <path/to/catalog.bin>`.
  4. Runs `audit-runtime-bombs.py` and prints a single actionable summary.

Usage:
  python scripts/post-assetripper-repair.py --project E:\\game\\project --catalog-bin E:\\game\\work\\apks-extract\\assets\\aa\\catalog.bin
  python scripts/post-assetripper-repair.py --project E:\\game\\project --catalog-bin ... --install-editor-menu --run-in-unity
"""

import argparse
import pathlib
import re
import shutil
import subprocess
import sys

RESERVED_SUFFIXES = (".framework", ".bundle", ".plugin", ".kext")

FOLDER_META_TEMPLATE = """fileFormatVersion: 2
guid: {guid}
folderAsset: yes
DefaultImporter:
  externalObjects: {{}}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""


def repair_reserved_and_broken_folders(assets_root: pathlib.Path, dry_run: bool) -> tuple[int, int]:
    renamed = 0
    fixed_metas = 0

    # Deepest first so nested renames never invalidate parent paths
    dirs = sorted((d for d in assets_root.rglob("*") if d.is_dir()), key=lambda p: len(p.parts), reverse=True)
    for d in dirs:
        meta = d.with_name(d.name + ".meta")
        # 1. Fix broken folder .meta missing folderAsset: yes
        if meta.is_file():
            txt = meta.read_text(encoding="utf-8", errors="ignore")
            if "folderAsset: yes" not in txt:
                gm = re.search(r"guid:\s*([0-9a-f]+)", txt)
                if gm:
                    rel = d.relative_to(assets_root).as_posix()
                    print(f"  [META FIX] Assets/{rel}.meta (guid={gm.group(1)})")
                    if not dry_run:
                        meta.write_text(FOLDER_META_TEMPLATE.format(guid=gm.group(1)), encoding="utf-8")
                    fixed_metas += 1

        # 2. Rename Unity-reserved bundle folders (*.framework -> *_framework)
        lower_name = d.name.lower()
        for suf in RESERVED_SUFFIXES:
            if lower_name.endswith(suf):
                new_name = d.name[:-len(suf)] + "_" + suf[1:]
                new_dir = d.with_name(new_name)
                if new_dir.exists():
                    print(f"  [WARN] Target already exists, skipping rename: {new_dir}")
                    break
                rel = d.relative_to(assets_root).as_posix()
                print(f"  [RENAME] Assets/{rel} -> {new_name}")
                if not dry_run:
                    d.rename(new_dir)
                    if meta.is_file():
                        meta.rename(d.with_name(new_name + ".meta"))
                renamed += 1
                break

    return renamed, fixed_metas


def main():
    ap = argparse.ArgumentParser(description="One-click Post-AssetRipper repair for Unity projects.")
    ap.add_argument("--project", required=True, help="Path to Unity project root (contains Assets/)")
    ap.add_argument("--catalog-bin", help="Path to original APK/build Addressables catalog.bin")
    ap.add_argument("--install-editor-menu", action="store_true",
                    help="Copy PostAssetRipperRepair.cs into Assets/Editor/ for one-click Unity menu access")
    ap.add_argument("--run-in-unity", action="store_true",
                    help="Invoke PostAssetRipperRepair.RunAll(...) via `unity command script eval` on a running Editor")
    ap.add_argument("--dry-run", action="store_true", help="Report planned disk fixes without modifying files")
    args = ap.parse_args()

    project_root = pathlib.Path(args.project).resolve()
    assets_root = project_root / "Assets"
    if not assets_root.is_dir():
        print(f"ERROR: Assets/ not found under {project_root}", file=sys.stderr)
        sys.exit(2)

    scripts_dir = pathlib.Path(__file__).resolve().parent
    template_cs = scripts_dir / "templates" / "PostAssetRipperRepair.cs"

    print("=== Step 1: Repair Unity-reserved folder names & broken folder .meta files ===")
    renamed, fixed_metas = repair_reserved_and_broken_folders(assets_root, args.dry_run)
    print(f"  Done: renamed={renamed}, fixed_metas={fixed_metas}")

    if args.install_editor_menu:
        dest = assets_root / "Editor" / "PostAssetRipperRepair.cs"
        print(f"\n=== Step 2: Install Editor menu script -> {dest} ===")
        if not args.dry_run:
            dest.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(template_cs, dest)
            print("  Installed! Menu: Tools/Mobwind/Run Full Post-AssetRipper Repair")

    if args.run_in_unity and not args.dry_run:
        print("\n=== Step 3: Run PostAssetRipperRepair inside live Unity Editor ===")
        cat_arg = f'@"{args.catalog_bin}"' if args.catalog_bin else "null"
        if args.install_editor_menu:
            subprocess.run(["unity", "command", "script", "recompile", "--project-path", str(project_root)], check=False)
            code = f"return Mobwind.Editor.PostAssetRipperRepair.RunAll({cat_arg});"
            subprocess.run(["unity", "command", "script", "eval", "--code", code, "--timeout", "180", "--project-path", str(project_root)], check=False)
        else:
            # Evaluate directly by appending entrypoint to a temporary copy in project/Temp
            temp_eval = project_root / "Temp" / "mobwind_post_repair_eval.cs"
            temp_eval.parent.mkdir(parents=True, exist_ok=True)
            src = template_cs.read_text(encoding="utf-8")
            src = src.replace("#if UNITY_EDITOR", "").replace("#endif", "")
            # C# script eval forbids top-level namespace blocks (CS7021); unwrap namespace Mobwind.Editor
            src = re.sub(r"namespace\s+Mobwind\.Editor\s*\{", "", src, count=1)
            last_brace = src.rfind("}")
            if last_brace != -1:
                src = src[:last_brace] + src[last_brace + 1:]
            src += f"\nreturn PostAssetRipperRepair.RunAll({cat_arg});\n"
            temp_eval.write_text(src, encoding="utf-8")
            try:
                subprocess.run(["unity", "command", "script", "eval", "--file", str(temp_eval), "--timeout", "180", "--project-path", str(project_root)], check=False)
            finally:
                temp_eval.unlink(missing_ok=True)

    scripts_root = assets_root / "Scripts"
    if scripts_root.is_dir():
        print("\n=== Step 4: Run universal runtime-bomb & asset health audit ===")
        audit_py = scripts_dir / "audit-runtime-bombs.py"
        subprocess.run([sys.executable, str(audit_py), "--scripts", str(scripts_root), "--top", "15"], check=False)


if __name__ == "__main__":
    main()

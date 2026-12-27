"""Asset-guided recovery and ready-to-open Unity project skeleton generator (stdlib only)."""

from __future__ import annotations

import json
import pathlib
import re
import shutil
import zipfile

from .fingerprints import fingerprint_input

_UNITY_VER_RE = re.compile(rb"\b(?:6000|20[12]\d)\.\d+\.\d+[abfp]\d+\b")
_METHOD_NAME_RE = re.compile(r"\bm_MethodName:\s*([A-Za-z_][A-Za-z0-9_]*)")
_DECLARED_METHOD_RE = re.compile(
    r"\b(?:public|internal|private|protected)\s+(?:static\s+|virtual\s+|override\s+|async\s+)*"
    r"[A-Za-z0-9_<>,\[\].?\s]+\s+(?P<name>[A-Za-z_][A-Za-z0-9_]*)\s*\("
)

EDITOR_WINDOW_CS = r'''#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public sealed class MobwindStatusWindow : EditorWindow
{
    private string _reportSummary = "No mobwind-report.json found in Assets/..";
    private string _reachSummary = "";
    private string _fixerSummary = "";

    [MenuItem("Tools/mobwind/Recovery Status")]
    public static void Open() => GetWindow<MobwindStatusWindow>("mobwind Status");

    private void OnEnable() => Refresh();

    private void Refresh()
    {
        string projectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? ".";
        string repPath = Path.Combine(projectRoot, "mobwind-report.json");
        _reportSummary = File.Exists(repPath)
            ? $"Found mobwind-report.json ({new FileInfo(repPath).Length:N0} bytes)"
            : "No mobwind-report.json found at project root.";

        string reachPath = Path.Combine(projectRoot, "reachability-report.json");
        _reachSummary = File.Exists(reachPath)
            ? $"Found reachability-report.json ({new FileInfo(reachPath).Length:N0} bytes)"
            : "No reachability-report.json found.";

        string fixPath = Path.Combine(projectRoot, "roslyn-fixer-report.json");
        _fixerSummary = File.Exists(fixPath)
            ? $"Found roslyn-fixer-report.json ({new FileInfo(fixPath).Length:N0} bytes)"
            : "No roslyn-fixer-report.json found.";
    }

    private void OnGUI()
    {
        GUILayout.Label("mobwind Unity Recovery Status", EditorStyles.boldLabel);
        EditorGUILayout.Space(6);
        EditorGUILayout.HelpBox(_reportSummary, MessageType.Info);
        EditorGUILayout.LabelField("Reachability:", _reachSummary);
        EditorGUILayout.LabelField("Roslyn Fixer:", _fixerSummary);
        EditorGUILayout.Space(8);
        if (GUILayout.Button("Refresh Reports"))
            Refresh();
        if (GUILayout.Button("Open Scripts Folder"))
            EditorUtility.RevealInFinder(Path.Combine(Application.dataPath, "Scripts"));
    }
}
#endif
'''

PROJECT_SETTINGS_MIN = """%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!129 &1
PlayerSettings:
  m_ObjectHideFlags: 0
  serializedVersion: 26
  productName: MobwindRecovered
  companyName: DefaultCompany
  allowUnsafeCode: 1
"""


def detect_unity_version(input_path: pathlib.Path | None, explicit: str = "") -> str:
    """Sniff the Unity Editor version string from globalgamemanagers or APK metadata."""
    if explicit.strip():
        return explicit.strip()
    if input_path is not None and input_path.exists():
        if input_path.is_dir():
            for name in ("globalgamemanagers", "data.unity3d", "unity default resources"):
                for hit in input_path.rglob(name):
                    try:
                        chunk = hit.read_bytes()[:262144]
                    except OSError:
                        continue
                    m = _UNITY_VER_RE.search(chunk)
                    if m:
                        return m.group(0).decode("ascii", errors="ignore")
        elif input_path.is_file() and input_path.suffix.lower() in (".apk", ".xapk", ".apks", ".aab", ".zip"):
            try:
                with zipfile.ZipFile(input_path) as z:
                    for name in z.namelist():
                        if name.endswith(("globalgamemanagers", "data.unity3d", "unity default resources")):
                            chunk = z.read(name)[:262144]
                            m = _UNITY_VER_RE.search(chunk)
                            if m:
                                return m.group(0).decode("ascii", errors="ignore")
            except (OSError, zipfile.BadZipFile):
                pass
    return "6000.0.0f1"


def extract_asset_hints(assetripper_export: pathlib.Path, cs_dir: pathlib.Path) -> dict:
    """Scan .unity/.prefab UnityEvent m_MethodName callbacks and cross-check against recovered C# methods."""
    assets = assetripper_export / "Assets" if (assetripper_export / "Assets").is_dir() else assetripper_export
    declared_methods: set[str] = set()
    if cs_dir.is_dir():
        for cs in cs_dir.rglob("*.cs"):
            try:
                text = cs.read_text(encoding="utf-8", errors="replace")
            except OSError:
                continue
            for m in _DECLARED_METHOD_RE.finditer(text):
                declared_methods.add(m.group("name"))

    callbacks: dict[str, int] = {}
    if assets.is_dir():
        for ext in ("*.unity", "*.prefab"):
            for yf in assets.rglob(ext):
                try:
                    text = yf.read_text(encoding="utf-8", errors="ignore")
                except OSError:
                    continue
                for name in _METHOD_NAME_RE.findall(text):
                    if name:
                        callbacks[name] = callbacks.get(name, 0) + 1

    missing = sorted(n for n in callbacks if declared_methods and n not in declared_methods)
    return {
        "schema": "mobwind.asset-hints/v1",
        "total_unique_callbacks": len(callbacks),
        "declared_method_count": len(declared_methods),
        "missing_callbacks": missing,
        "top_callbacks": sorted(callbacks.items(), key=lambda kv: -kv[1])[:40],
    }


def export_unity_project(
    out_dir: pathlib.Path,
    dest_dir: pathlib.Path,
    *,
    input_path: pathlib.Path | None = None,
    assetripper_export: pathlib.Path | None = None,
    unity_version: str = "",
) -> dict:
    """Create a ready-to-open Unity project skeleton from a mobwind output directory."""
    src_root = out_dir / "src"
    if not src_root.is_dir():
        raise FileNotFoundError(f"Missing mobwind src/ directory: {src_root}")

    ver = detect_unity_version(input_path, unity_version)
    ps_dir = dest_dir / "ProjectSettings"
    pkg_dir = dest_dir / "Packages"
    scripts_dest = dest_dir / "Assets" / "Scripts"
    editor_dest = dest_dir / "Assets" / "Editor"
    for d in (ps_dir, pkg_dir, scripts_dest, editor_dest):
        d.mkdir(parents=True, exist_ok=True)

    # 1. ProjectVersion.txt + ProjectSettings.asset
    (ps_dir / "ProjectVersion.txt").write_text(f"m_EditorVersion: {ver}\n", encoding="utf-8")
    (ps_dir / "ProjectSettings.asset").write_text(PROJECT_SETTINGS_MIN, encoding="utf-8")

    # 2. Packages/manifest.json from fingerprints
    fp_source = input_path if (input_path and input_path.exists()) else out_dir
    fp_report = fingerprint_input(fp_source)
    (pkg_dir / "manifest.json").write_text(
        json.dumps(fp_report["manifest_json"], indent=2, ensure_ascii=False) + "\n",
        encoding="utf-8",
    )

    # 3. Copy recovered game scripts (preserving .asmdef)
    copied_assemblies: list[str] = []
    copied_files = 0
    for asm_dir in sorted(d for d in src_root.iterdir() if d.is_dir()):
        target = scripts_dest / asm_dir.name
        if target.exists():
            shutil.rmtree(target)
        shutil.copytree(asm_dir, target)
        copied_assemblies.append(asm_dir.name)
        copied_files += sum(1 for _ in target.rglob("*.cs"))

    # 4. Copy diagnostic reports to project root for the Unity EditorWindow
    for name in ("mobwind-report.json", "reachability-report.json", "roslyn-fixer-report.json", "compile-check-report.json"):
        rp = out_dir / name
        if rp.is_file():
            shutil.copy2(rp, dest_dir / name)

    # 5. Install Tools/mobwind/Recovery Status EditorWindow
    (editor_dest / "MobwindStatusWindow.cs").write_text(EDITOR_WINDOW_CS, encoding="utf-8")

    # 6. Optional AssetRipper callback hint extraction
    hints: dict | None = None
    if assetripper_export and assetripper_export.is_dir():
        primary = "Assembly-CSharp" if (scripts_dest / "Assembly-CSharp").is_dir() else (copied_assemblies[0] if copied_assemblies else "")
        hints = extract_asset_hints(assetripper_export, scripts_dest / primary if primary else scripts_dest)
        (dest_dir / "asset-hints.json").write_text(json.dumps(hints, indent=2) + "\n", encoding="utf-8")

    summary = {
        "schema": "mobwind.unity-skeleton/v1",
        "unity_version": ver,
        "dest_dir": str(dest_dir),
        "copied_assemblies": copied_assemblies,
        "copied_cs_files": copied_files,
        "detected_sdks": fp_report["detected_sdks"],
        "upm_package_count": len(fp_report["manifest_json"]["dependencies"]),
        "asset_hints": hints,
    }
    (dest_dir / "skeleton-summary.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    return summary

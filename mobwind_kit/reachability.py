"""Scene-to-script reachability graph analyzer for mobwind outputs (stdlib only)."""

from __future__ import annotations

import collections
import json
import pathlib
import re

_TYPE_DECL_RE = re.compile(
    r"\b(?:public|internal|private|protected)?\s*(?:sealed\s+|abstract\s+|static\s+|partial\s+)*"
    r"(?:class|struct|interface|enum)\s+(?P<name>[A-Za-z_][A-Za-z0-9_]*)"
    r"(?:\s*<[^>]+>)?(?:\s*:\s*(?P<bases>[^{;]+))?"
)
_IDENT_RE = re.compile(r"\b[A-Za-z_][A-Za-z0-9_]*\b")
_RUNTIME_ATTR_RE = re.compile(r"\[\s*(?:RuntimeInitializeOnLoadMethod|InitializeOnLoad|InitializeOnLoadMethod)\b")
_MAIN_RE = re.compile(r"\bstatic\s+(?:void|int|Task|async\s+Task)\s+Main\s*\(")
_UNITY_ENTRY_BASES = {
    "MonoBehaviour",
    "ScriptableObject",
    "StateMachineBehaviour",
    "NetworkBehaviour",
    "EditorWindow",
    "Editor",
    "PropertyDrawer",
}
_MSCRIPT_RE = re.compile(r"m_Script:\s*\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-fA-F]{32}),\s*type:\s*\d+\}")
_META_GUID_RE = re.compile(r"^guid:\s*([0-9a-fA-F]{32})\b", re.MULTILINE)


def _strip_comments_and_strings(src: str) -> str:
    src = re.sub(r"//[^\n]*", "", src)
    src = re.sub(r"/\*.*?\*/", "", src, flags=re.DOTALL)
    src = re.sub(r'"(?:\\.|[^"\\])*"', '""', src)
    return src


def _collect_scene_linked_names(out_dir: pathlib.Path, assetripper_export: str) -> set[str]:
    names: set[str] = set()
    audit_path = out_dir / "scene-script-audit.json"
    if audit_path.is_file():
        try:
            audit = json.loads(audit_path.read_text(encoding="utf-8", errors="replace"))
            for key in ("matched_scripts", "scene_scripts", "used_scripts"):
                for item in (audit.get(key) or []):
                    if isinstance(item, str):
                        names.add(item)
                    elif isinstance(item, dict) and item.get("class_name"):
                        names.add(str(item["class_name"]))
            for item in (audit.get("scripts") or []):
                if isinstance(item, dict) and (item.get("scene_refs") or item.get("prefab_refs") or item.get("asset_refs")):
                    if item.get("class_name"):
                        names.add(str(item["class_name"]))
        except (OSError, json.JSONDecodeError):
            pass

    if assetripper_export:
        exp = pathlib.Path(assetripper_export)
        assets = exp / "Assets" if (exp / "Assets").is_dir() else exp
        if assets.is_dir():
            guid_to_name: dict[str, str] = {}
            for meta in assets.rglob("*.cs.meta"):
                try:
                    m = _META_GUID_RE.search(meta.read_text(encoding="utf-8", errors="ignore"))
                except OSError:
                    continue
                if m:
                    guid_to_name[m.group(1).lower()] = meta.name[:-8]
            used_guids: set[str] = set()
            for ext in ("*.unity", "*.prefab", "*.asset"):
                for yf in assets.rglob(ext):
                    try:
                        text = yf.read_text(encoding="utf-8", errors="ignore")
                    except OSError:
                        continue
                    for _, g in _MSCRIPT_RE.findall(text):
                        used_guids.add(g.lower())
            for g in used_guids:
                if g in guid_to_name:
                    names.add(guid_to_name[g])
    return names


def _pick_assembly(out_dir: pathlib.Path, explicit: str | None) -> str | None:
    if explicit:
        return explicit
    src_dir = out_dir / "src"
    if not src_dir.is_dir():
        return None
    dirs = sorted(d.name for d in src_dir.iterdir() if d.is_dir())
    if "Assembly-CSharp" in dirs:
        return "Assembly-CSharp"
    return dirs[0] if dirs else None


def analyze_reachability(
    out_dir: pathlib.Path,
    *,
    assembly: str | None = None,
    assetripper_export: str = "",
) -> dict:
    """Compute BFS reachability from Unity scene/runtime entrypoints and cross-join compile errors."""
    asm = _pick_assembly(out_dir, assembly)
    if not asm:
        return {"error": f"No source assemblies found under {out_dir / 'src'}"}
    cs_dir = out_dir / "src" / asm
    if not cs_dir.is_dir():
        return {"error": f"Source dir not found: {cs_dir}"}

    files = sorted(cs_dir.rglob("*.cs"))
    rel_paths: list[str] = []
    file_types: dict[str, set[str]] = {}
    type_to_files: dict[str, set[str]] = collections.defaultdict(set)
    file_roots: dict[str, str] = {}
    file_clean_text: dict[str, str] = {}

    scene_names = _collect_scene_linked_names(out_dir, assetripper_export)

    for fp in files:
        rel = fp.relative_to(cs_dir).as_posix()
        if rel.startswith("__Rewind"):
            continue
        rel_paths.append(rel)
        try:
            raw = fp.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        clean = _strip_comments_and_strings(raw)
        file_clean_text[rel] = clean
        declared: set[str] = set()
        for m in _TYPE_DECL_RE.finditer(clean):
            tname = m.group("name")
            declared.add(tname)
            type_to_files[tname].add(rel)
            if tname in scene_names:
                file_roots[rel] = "scene/prefab"
            bases = m.group("bases") or ""
            for b in re.split(r"[,<>\s]+", bases):
                if b in _UNITY_ENTRY_BASES and rel not in file_roots:
                    file_roots[rel] = "unity-entry"
        file_types[rel] = declared
        if rel not in file_roots and (_RUNTIME_ATTR_RE.search(clean) or _MAIN_RE.search(clean)):
            file_roots[rel] = "unity-entry"

    # Build file-to-file reference graph via declared type identifiers.
    known_types = set(type_to_files.keys())
    adj: dict[str, set[str]] = collections.defaultdict(set)
    for rel in rel_paths:
        clean = file_clean_text.get(rel, "")
        if not clean:
            continue
        idents = set(_IDENT_RE.findall(clean))
        for tok in idents & known_types:
            for target_file in type_to_files[tok]:
                if target_file != rel:
                    adj[rel].add(target_file)

    # BFS from all root files.
    distance: dict[str, int] = {}
    root_source: dict[str, str] = {}
    q: collections.deque[str] = collections.deque()
    for r, src in sorted(file_roots.items()):
        distance[r] = 0
        root_source[r] = src
        q.append(r)

    while q:
        cur = q.popleft()
        next_d = distance[cur] + 1
        for nxt in adj.get(cur, ()):
            if nxt not in distance:
                distance[nxt] = next_d
                root_source[nxt] = root_source[cur]
                q.append(nxt)

    # Cross-join Roslyn errors from compile-check-report.json if present.
    err_by_file: dict[str, dict] = {}
    cc_path = out_dir / "compile-check-report.json"
    if cc_path.is_file():
        try:
            cc = json.loads(cc_path.read_text(encoding="utf-8", errors="replace"))
            for fe in (cc.get("top_error_files") or []):
                frel = str(fe.get("file") or "").replace("\\", "/")
                err_by_file[frel] = {"errors": int(fe.get("errors") or 0), "codes": fe.get("codes") or {}}
        except (OSError, json.JSONDecodeError):
            pass

    reachable_error_files: list[dict] = []
    unreachable_error_files: list[dict] = []
    file_entries: dict[str, dict] = {}
    reachable_count = 0
    reachable_errors = 0
    unreachable_errors = 0

    for rel in rel_paths:
        dist = distance.get(rel, -1)
        is_reach = dist >= 0
        if is_reach:
            reachable_count += 1
        einfo = err_by_file.get(rel)
        ecount = einfo["errors"] if einfo else 0
        entry = {
            "file": rel,
            "reachable": is_reach,
            "distance": dist,
            "root_source": root_source.get(rel, ""),
            "roslyn_errors": ecount,
            "roslyn_codes": einfo["codes"] if einfo else {},
        }
        file_entries[rel] = entry
        if ecount > 0:
            if is_reach:
                reachable_errors += ecount
                reachable_error_files.append(entry)
            else:
                unreachable_errors += ecount
                unreachable_error_files.append(entry)

    reachable_error_files.sort(key=lambda x: (-x["roslyn_errors"], x["distance"], x["file"]))
    unreachable_error_files.sort(key=lambda x: (-x["roslyn_errors"], x["file"]))

    total = len(rel_paths)
    unreachable_count = total - reachable_count
    report = {
        "schema": "mobwind.reachability/v1",
        "assembly": asm,
        "summary": {
            "total_files": total,
            "reachable_files": reachable_count,
            "unreachable_files": unreachable_count,
            "reachable_pct": round(reachable_count * 100.0 / total, 1) if total else 0.0,
            "scene_seeded_types": len(scene_names),
            "root_files": len(file_roots),
            "total_compile_errors": reachable_errors + unreachable_errors,
            "reachable_compile_errors": reachable_errors,
            "unreachable_compile_errors": unreachable_errors,
            "reachable_error_file_count": len(reachable_error_files),
            "unreachable_error_file_count": len(unreachable_error_files),
        },
        "reachable_error_files": reachable_error_files,
        "unreachable_error_files": unreachable_error_files,
        "files": file_entries,
    }

    (out_dir / "reachability-report.json").write_text(
        json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )
    (out_dir / "REACHABILITY.md").write_text(_render_markdown(report), encoding="utf-8")
    return report


def _render_markdown(report: dict) -> str:
    s = report["summary"]
    lines = [
        "# Scene-Reachability Report",
        "",
        f"> Assembly: **`{report['assembly']}`** | Root files: **{s['root_files']}** (scene-seeded types: **{s['scene_seeded_types']}**)",
        "",
        "## Summary",
        "",
        f"- Reachable files: **{s['reachable_files']} / {s['total_files']}** (**{s['reachable_pct']:.1f}%**)",
        f"- Unreachable (likely dead/unused) files: **{s['unreachable_files']}**",
        f"- Compile errors in **reachable** files: **{s['reachable_compile_errors']}** across **{s['reachable_error_file_count']}** files",
        f"- Compile errors in **unreachable** files: **{s['unreachable_compile_errors']}** across **{s['unreachable_error_file_count']}** files",
        "",
        "## Priority Fix List (Reachable Files With Errors)",
        "",
        "| File | Errors | Dist | Root | Top Codes |",
        "|---|---:|---:|---|---|",
    ]
    for e in report["reachable_error_files"][:30]:
        codes = ", ".join(f"`{k}`({v})" for k, v in e["roslyn_codes"].items())
        lines.append(f"| `{e['file']}` | {e['roslyn_errors']} | {e['distance']} | `{e['root_source']}` | {codes} |")
    if report["unreachable_error_files"]:
        lines.extend([
            "",
            "## Deprioritized (Unreachable / Likely Dead Code)",
            "",
            "| File | Errors | Top Codes |",
            "|---|---:|---|",
        ])
        for e in report["unreachable_error_files"][:25]:
            codes = ", ".join(f"`{k}`({v})" for k, v in e["roslyn_codes"].items())
            lines.append(f"| `{e['file']}` | {e['roslyn_errors']} | {codes} |")
    return "\n".join(lines) + "\n"

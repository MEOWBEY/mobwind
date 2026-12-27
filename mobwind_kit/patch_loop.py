"""Verified final-mile patch loop: build micro-context queue and machine-verify patches with Roslyn + bomb gate."""

from __future__ import annotations

import difflib
import json
import pathlib
import re
import subprocess
import sys
from datetime import datetime, timezone

_MARKER_RE = re.compile(r"__Rewind\.(?:Opaque|Effect|Reference|Note)\b")
_BLOCKER_CODES = {"CS1525", "CS1002", "CS1003", "CS1026", "CS1513", "CS1519", "CS8078", "CS0619", "CS1069"}
_LINE_ERR_RE = re.compile(
    r"^(?P<file>.+?)\((?P<line>\d+),(?P<col>\d+)\):\s*error\s+(?P<code>CS\d+):\s*(?P<msg>.+?)(?:\s+\[[^\]]+\])?$"
)


def _repo_root() -> pathlib.Path:
    return pathlib.Path(__file__).resolve().parent.parent


def _pick_assembly(out_dir: pathlib.Path, explicit: str | None) -> str:
    if explicit:
        return explicit
    src = out_dir / "src"
    if not src.is_dir():
        raise FileNotFoundError(f"Missing src dir: {src}")
    dirs = sorted(d.name for d in src.iterdir() if d.is_dir())
    if "Assembly-CSharp" in dirs:
        return "Assembly-CSharp"
    if not dirs:
        raise FileNotFoundError(f"No assembly folders under {src}")
    return dirs[0]


def _extract_file_errors(log_path: pathlib.Path, cs_dir: pathlib.Path) -> dict[str, list[dict]]:
    out: dict[str, list[dict]] = {}
    if not log_path.is_file():
        return out
    cs_root = cs_dir.resolve()
    for line in log_path.read_text(encoding="utf-8", errors="replace").splitlines():
        m = _LINE_ERR_RE.match(line.strip())
        if not m:
            continue
        fraw = m.group("file").strip()
        try:
            rel = pathlib.Path(fraw).resolve().relative_to(cs_root).as_posix()
        except ValueError:
            rel = fraw.replace("\\", "/")
        out.setdefault(rel, []).append({
            "line": int(m.group("line")),
            "col": int(m.group("col")),
            "code": m.group("code"),
            "message": m.group("msg").strip(),
        })
    return out


def _snippet_around(path: pathlib.Path, lines_of_interest: list[int], max_chars: int = 3200) -> str:
    if not path.is_file():
        return ""
    all_lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
    if not lines_of_interest:
        return "\n".join(f"{i + 1}: {ln}" for i, ln in enumerate(all_lines[:80]))[:max_chars]

    windows: list[tuple[int, int]] = []
    for ln in sorted(set(lines_of_interest)):
        lo = max(1, ln - 4)
        hi = min(len(all_lines), ln + 4)
        if windows and lo <= windows[-1][1] + 2:
            windows[-1] = (windows[-1][0], max(windows[-1][1], hi))
        else:
            windows.append((lo, hi))

    chunks: list[str] = []
    used = 0
    for lo, hi in windows:
        header = f"--- lines {lo}-{hi} ---"
        block = [header] + [f"{i}: {all_lines[i - 1]}" for i in range(lo, hi + 1)]
        text = "\n".join(block)
        if used + len(text) > max_chars and chunks:
            break
        chunks.append(text)
        used += len(text) + 1
    return "\n".join(chunks)[:max_chars]


def _count_markers(cs_dir: pathlib.Path) -> int:
    total = 0
    for fp in cs_dir.rglob("*.cs"):
        if fp.name.startswith("__Rewind"):
            continue
        try:
            total += len(_MARKER_RE.findall(fp.read_text(encoding="utf-8", errors="replace")))
        except OSError:
            continue
    return total


def _run_compile_and_bombs(
    out_dir: pathlib.Path,
    check_dir: pathlib.Path,
    assembly: str,
    *,
    unity_editor: str = "auto",
    dotnet: str | None = None,
    dotnet_home: str | None = None,
) -> dict:
    scripts = _repo_root() / "scripts"
    py = sys.executable
    check_dir.mkdir(parents=True, exist_ok=True)
    # Symlink/junction assemblies only isn't needed if we pass src-dir & copy? Use out_dir directly via --src-dir,
    # Wait: build-compile-check writes compile-check-report.json into out_dir, so keep a temp junction to assemblies.
    asm_link = check_dir / "assemblies"
    if not asm_link.exists():
        real_asm = (out_dir / "assemblies").resolve()
        if real_asm.is_dir():
            if sys.platform == "win32":
                subprocess.run(["cmd", "/c", "mklink", "/J", str(asm_link), str(real_asm)], capture_output=True)
            else:
                asm_link.symlink_to(real_asm)

    cc_cmd = [
        py, str(scripts / "build-compile-check.py"),
        str(check_dir),
        "--assembly", assembly,
        "--src-dir", str(out_dir / "src" / assembly),
        "--unity-editor", unity_editor,
    ]
    if dotnet:
        cc_cmd.extend(["--dotnet", dotnet])
    if dotnet_home:
        cc_cmd.extend(["--dotnet-home", dotnet_home])
    subprocess.run(cc_cmd, capture_output=True, text=True)

    cc_report_path = check_dir / "compile-check-report.json"
    cc_data = json.loads(cc_report_path.read_text(encoding="utf-8")) if cc_report_path.is_file() else {}
    total_errors = int((cc_data.get("summary") or {}).get("total_errors") or 0)
    raw_log = pathlib.Path(cc_data.get("raw_log") or "")
    file_errs = _extract_file_errors(raw_log, out_dir / "src" / assembly)

    rb_out = check_dir / "runtime-bombs-report.json"
    subprocess.run(
        [py, str(scripts / "audit-runtime-bombs.py"), "--scripts", str(out_dir / "src"), "--json", str(rb_out)],
        capture_output=True, text=True,
    )
    rb_data = json.loads(rb_out.read_text(encoding="utf-8")) if rb_out.is_file() else {}
    p0_bombs = int((rb_data.get("summary") or {}).get("p0_total") or (rb_data.get("summary") or {}).get("critical_total") or 0)
    if p0_bombs == 0:
        for k in ("ref_string_addr", "broken_async_finally", "dropped_finally", "discarded_func_calls"):
            val = rb_data.get(k)
            if isinstance(val, list):
                p0_bombs += len(val)
            elif isinstance(val, int):
                p0_bombs += val

    return {
        "compile_errors": total_errors,
        "p0_bombs": p0_bombs,
        "markers": _count_markers(out_dir / "src" / assembly),
        "reference_mode": cc_data.get("reference_mode", "unknown"),
        "file_errors": file_errs,
        "cc_data": cc_data,
    }


def build_patch_queue(
    out_dir: pathlib.Path,
    *,
    assembly: str | None = None,
    max_items: int = 25,
    reachable_only: bool = True,
) -> dict:
    """Create compact micro-context packs for the highest-priority remaining error files."""
    asm = _pick_assembly(out_dir, assembly)
    cs_dir = out_dir / "src" / asm
    cc_path = out_dir / "compile-check-report.json"
    cc = json.loads(cc_path.read_text(encoding="utf-8")) if cc_path.is_file() else {}
    raw_log = pathlib.Path(cc.get("raw_log") or (out_dir / "compile-check" / "roslyn-pass1.log"))
    file_errs = _extract_file_errors(raw_log, cs_dir)

    reach_path = out_dir / "reachability-report.json"
    reach_files: dict[str, dict] = {}
    if reach_path.is_file():
        reach = json.loads(reach_path.read_text(encoding="utf-8"))
        reach_files = reach.get("files") or {}

    candidates: list[dict] = []
    for fe in (cc.get("top_error_files") or []):
        rel = str(fe.get("file") or "").replace("\\", "/")
        rinfo = reach_files.get(rel) or {}
        is_reach = bool(rinfo.get("reachable", True))
        if reachable_only and reach_files and not is_reach:
            continue
        fp = cs_dir / rel
        errs = file_errs.get(rel) or []
        marker_count = len(_MARKER_RE.findall(fp.read_text(encoding="utf-8", errors="replace"))) if fp.is_file() else 0
        candidates.append({
            "file": rel,
            "reachable": is_reach,
            "distance": int(rinfo.get("distance", -1)),
            "roslyn_errors": int(fe.get("errors") or len(errs)),
            "codes": fe.get("codes") or {},
            "rewind_markers": marker_count,
            "errors": errs[:12],
            "snippet": _snippet_around(fp, [e["line"] for e in errs]),
        })

    candidates.sort(key=lambda c: (not c["reachable"], -c["roslyn_errors"], -c["rewind_markers"], c["file"]))
    selected = candidates[:max_items]

    patches_dir = out_dir / "patches"
    patches_dir.mkdir(parents=True, exist_ok=True)
    queue = {
        "schema": "mobwind.patch-queue/v1",
        "assembly": asm,
        "reachable_only": reachable_only and bool(reach_files),
        "reference_mode": cc.get("reference_mode", "unknown"),
        "total_candidates": len(candidates),
        "items": selected,
    }
    (patches_dir / "queue.json").write_text(json.dumps(queue, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    md = [
        "# Final-Mile Patch Queue",
        "",
        f"> Assembly: **`{asm}`** | Refs: `{queue['reference_mode']}` | Reachable-only: `{queue['reachable_only']}`",
        f"> Queued files: **{len(selected)}** / {len(candidates)}",
        "",
        "| File | Errors | Markers | Reachable | Top Codes |",
        "|---|---:|---:|---|---|",
    ]
    for it in selected:
        codes = ", ".join(f"`{k}`({v})" for k, v in it["codes"].items())
        md.append(f"| `{it['file']}` | {it['roslyn_errors']} | {it['rewind_markers']} | `{it['reachable']}` | {codes} |")
    (patches_dir / "PATCH-QUEUE.md").write_text("\n".join(md) + "\n", encoding="utf-8")
    return queue


def verify_patch(
    out_dir: pathlib.Path,
    *,
    rel_path: str,
    patched_content: str,
    assembly: str | None = None,
    unity_editor: str = "auto",
    apply: bool = False,
    dotnet: str | None = None,
    dotnet_home: str | None = None,
) -> dict:
    """Machine-verify a proposed file patch against Roslyn + P0 runtime-bomb gate with auto-rollback."""
    asm = _pick_assembly(out_dir, assembly)
    src_root = (out_dir / "src" / asm).resolve()
    norm_rel = rel_path.replace("\\", "/").lstrip("/")
    target = (src_root / norm_rel).resolve()
    if src_root not in target.parents:
        raise ValueError(f"Path traversal blocked: {rel_path}")
    if not target.is_file():
        raise FileNotFoundError(f"Target file not found: {target}")

    original = target.read_text(encoding="utf-8", errors="replace")
    check_dir = out_dir / "_patch_verify"
    baseline = _run_compile_and_bombs(out_dir, check_dir, asm, unity_editor=unity_editor, dotnet=dotnet, dotnet_home=dotnet_home)

    target.write_text(patched_content, encoding="utf-8")
    try:
        after = _run_compile_and_bombs(out_dir, check_dir, asm, unity_editor=unity_editor, dotnet=dotnet, dotnet_home=dotnet_home)
    except Exception:
        target.write_text(original, encoding="utf-8")
        raise

    delta_errors = after["compile_errors"] - baseline["compile_errors"]
    delta_bombs = after["p0_bombs"] - baseline["p0_bombs"]
    delta_markers = after["markers"] - baseline["markers"]
    file_errors_before = baseline["file_errors"].get(norm_rel) or []
    file_errors_after = after["file_errors"].get(norm_rel) or []
    cleared_blocker = (
        bool(file_errors_before)
        and not file_errors_after
        and any(e["code"] in _BLOCKER_CODES for e in file_errors_before)
    )
    if delta_bombs > 0:
        accepted = False
        reason = "rejected_p0_bomb"
    elif delta_errors < 0:
        accepted = True
        reason = "global_errors_reduced"
    elif delta_errors == 0 and delta_markers < 0:
        accepted = True
        reason = "markers_reduced"
    elif cleared_blocker:
        accepted = True
        reason = "cleared_blocker_unlocked_binding"
    else:
        accepted = False
        reason = "rejected_no_improvement"

    applied = False
    diff_path = None
    if accepted and apply:
        applied = True
        applied_dir = out_dir / "patches" / "applied"
        applied_dir.mkdir(parents=True, exist_ok=True)
        safe = norm_rel.replace("/", "__")
        diff_text = "".join(difflib.unified_diff(
            original.splitlines(keepends=True),
            patched_content.splitlines(keepends=True),
            fromfile=f"a/{norm_rel}",
            tofile=f"b/{norm_rel}",
        ))
        dp = applied_dir / f"{safe}.diff"
        dp.write_text(diff_text, encoding="utf-8")
        diff_path = str(dp)

        hist_path = out_dir / "patches" / "history.json"
        hist = json.loads(hist_path.read_text(encoding="utf-8")) if hist_path.is_file() else []
        hist.append({
            "timestamp": datetime.now(timezone.utc).isoformat(),
            "file": norm_rel,
            "delta_errors": delta_errors,
            "delta_p0_bombs": delta_bombs,
            "delta_markers": delta_markers,
            "diff": diff_path,
        })
        hist_path.write_text(json.dumps(hist, indent=2) + "\n", encoding="utf-8")

        # Update main compile-check-report.json with the accepted state.
        if after.get("cc_data"):
            (out_dir / "compile-check-report.json").write_text(
                json.dumps(after["cc_data"], indent=2) + "\n", encoding="utf-8"
            )
    else:
        target.write_text(original, encoding="utf-8")

    return {
        "file": norm_rel,
        "assembly": asm,
        "reference_mode": after["reference_mode"],
        "accepted": accepted,
        "applied": applied,
        "reason": reason,
        "cleared_blocker": cleared_blocker,
        "baseline": {
            "compile_errors": baseline["compile_errors"],
            "p0_bombs": baseline["p0_bombs"],
            "markers": baseline["markers"],
        },
        "after": {
            "compile_errors": after["compile_errors"],
            "p0_bombs": after["p0_bombs"],
            "markers": after["markers"],
        },
        "deltas": {
            "compile_errors": delta_errors,
            "p0_bombs": delta_bombs,
            "markers": delta_markers,
        },
        "diff_path": diff_path,
        "remaining_errors_in_file": (after["file_errors"].get(norm_rel) or [])[:15],
    }

"""One-click unified recovery pipeline engine (`mobwind run`)."""

from __future__ import annotations

import json
import os
import pathlib
import shutil
import subprocess
import sys
import time
import zipfile

from .auto_detect import detect_game_assemblies, probe_metadata
from .fingerprints import fingerprint_input
from .reachability import analyze_reachability
from .report_render import render_html_dashboard, render_markdown
from .report_schema import build_unified_report


def repo_root() -> pathlib.Path:
    return pathlib.Path(__file__).resolve().parent.parent


def find_dotnet(explicit: str | None = None) -> tuple[str, str | None]:
    if explicit:
        return explicit, None
    # Check standard sibling layout (<workspace>/tools/dotnet/dotnet.exe) first.
    sibling = repo_root().parent / "tools" / "dotnet" / "dotnet.exe"
    sibling_home = repo_root().parent / "tools" / "dotnet-home"
    if sibling.is_file():
        return str(sibling), str(sibling_home) if sibling_home.is_dir() else None
    found = shutil.which("dotnet") or "dotnet"
    return found, None


def find_rewind_dll(explicit: str | None = None) -> pathlib.Path:
    if explicit:
        p = pathlib.Path(explicit)
        if not p.is_file():
            raise FileNotFoundError(f"rewind.dll not found: {p}")
        return p
    cand = repo_root() / "src" / "Rewind.Cli" / "bin" / "Release" / "net10.0" / "rewind.dll"
    if cand.is_file():
        return cand
    raise FileNotFoundError(
        f"rewind.dll not found at {cand}; build first with `dotnet build Rewind.slnx -c Release`."
    )


def _find_arm64_so(input_path: pathlib.Path, out_dir: pathlib.Path) -> pathlib.Path | None:
    if input_path.is_dir():
        hits = sorted(input_path.rglob("libil2cpp.so"))
        arm64 = [h for h in hits if "arm64-v8a" in h.parts]
        return arm64[0] if arm64 else (hits[0] if hits else None)
    if input_path.is_file() and input_path.suffix.lower() in (".apk", ".xapk", ".apks", ".aab", ".zip"):
        try:
            with zipfile.ZipFile(input_path) as z:
                candidates = [n for n in z.namelist() if n.endswith("libil2cpp.so")]
                arm64 = [n for n in candidates if "arm64-v8a" in n]
                chosen = arm64[0] if arm64 else (candidates[0] if candidates else None)
                if chosen:
                    dest = out_dir / "_cache" / "libil2cpp.so"
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    if not dest.is_file():
                        dest.write_bytes(z.read(chosen))
                    return dest
        except (OSError, zipfile.BadZipFile):
            return None
    return None


def _run_stage(name: str, cmd: list[str], env: dict[str, str], stages: list[dict], *, allow_fail: bool = False) -> int:
    print(f"\n==> [{name}]", flush=True)
    t0 = time.monotonic()
    proc = subprocess.run(cmd, env=env)
    dur = round(time.monotonic() - t0, 2)
    status = "ok" if proc.returncode == 0 else ("warning" if allow_fail else "failed")
    stages.append({"name": name, "status": status, "exit_code": proc.returncode, "duration_s": dur})
    if proc.returncode != 0 and not allow_fail:
        raise SystemExit(f"stage failed ({name}): exit={proc.returncode}")
    return proc.returncode


def run_pipeline(
    input_path: pathlib.Path,
    out_dir: pathlib.Path,
    *,
    assemblies: list[str] | None = None,
    all_assemblies: bool = False,
    csharp: str = "9",
    unity_compat: bool = True,
    emit_asmdef: bool = True,
    threads: int = 0,
    unity_version: str = "",
    unity_project: str = "",
    unity_editor: str = "auto",
    auto_fix: bool = True,
    assetripper: str = "",
    assetripper_export: str = "",
    catalog_bin: str = "",
    strict: bool = False,
    skip_decompile: bool = False,
    skip_compile_check: bool = False,
    dotnet: str | None = None,
    dotnet_home: str | None = None,
    rewind_dll: str | None = None,
) -> dict:
    started = time.monotonic()
    out_dir.mkdir(parents=True, exist_ok=True)
    scripts_dir = repo_root() / "scripts"
    py = sys.executable
    stages: list[dict] = []

    env = os.environ.copy()
    dn_exe, auto_dn_home = find_dotnet(dotnet)
    if dotnet_home or auto_dn_home:
        env["DOTNET_CLI_HOME"] = dotnet_home or auto_dn_home or ""

    # Stage 1: Preflight & Smart Assembly Detection
    t0 = time.monotonic()
    print("==> [preflight]", flush=True)
    meta_info: dict = {}
    selected = list(assemblies or [])
    try:
        meta_info = probe_metadata(input_path)
        print(
            f"preflight: metadata v{meta_info['metadata_version']} ({meta_info['sanity']}) "
            f"| {meta_info['images']} images | {meta_info['types']:,} types | {meta_info['methods']:,} methods",
            flush=True,
        )
        if not selected and not all_assemblies:
            selected = detect_game_assemblies(input_path)
            print(f"preflight: auto-selected game assemblies: {', '.join(selected) or '(all)'}", flush=True)
        stages.append({"name": "preflight", "status": "ok", "exit_code": 0, "duration_s": round(time.monotonic() - t0, 2)})
    except FileNotFoundError as exc:
        print(f"preflight: {exc} (proceeding with raw binary input)", flush=True)
        stages.append({"name": "preflight", "status": "skipped", "exit_code": 0, "duration_s": round(time.monotonic() - t0, 2)})
    except ValueError as exc:
        stages.append({"name": "preflight", "status": "failed", "exit_code": 3, "duration_s": round(time.monotonic() - t0, 2)})
        print(f"error: {exc}", file=sys.stderr, flush=True)
        raise SystemExit(3)

    # Stage 2: Decompile
    if not skip_decompile:
        rw_dll = find_rewind_dll(rewind_dll)
        cmd = [dn_exe, str(rw_dll), "decompile", str(input_path), "--csharp", csharp, "--sanitize-names", "-o", str(out_dir)]
        if unity_compat:
            cmd.append("--unity-compat")
        if not all_assemblies:
            for asm in selected:
                cmd.extend(["--assembly", asm])
        if threads > 0:
            cmd.extend(["--threads", str(threads)])
        _run_stage("decompile", cmd, env, stages)
    else:
        stages.append({"name": "decompile", "status": "skipped", "exit_code": 0, "duration_s": 0.0})

    src_dir = out_dir / "src"
    if not selected and src_dir.is_dir():
        selected = sorted(d.name for d in src_dir.iterdir() if d.is_dir())
    primary = selected[0] if selected else None

    # Stage 3: .asmdef generation (reuses recover-unity-project.py helper if available)
    if emit_asmdef and selected:
        t0 = time.monotonic()
        print("\n==> [asmdef]", flush=True)
        try:
            sys.path.insert(0, str(scripts_dir))
            import importlib.util
            spec = importlib.util.spec_from_file_location("_rup", scripts_dir / "recover-unity-project.py")
            if spec and spec.loader:
                mod = importlib.util.module_from_spec(spec)
                spec.loader.exec_module(mod)
                mod.emit_asmdefs(out_dir, selected)
            stages.append({"name": "asmdef", "status": "ok", "exit_code": 0, "duration_s": round(time.monotonic() - t0, 2)})
        except Exception as exc:
            print(f"warning: asmdef generation failed: {exc}", flush=True)
            stages.append({"name": "asmdef", "status": "warning", "exit_code": 1, "duration_s": round(time.monotonic() - t0, 2)})

    # Stage 3b: SDK/UPM Fingerprint & Auto-Manifest
    t0 = time.monotonic()
    print("\n==> [fingerprint]", flush=True)
    try:
        fp_src = input_path if input_path.exists() else out_dir
        fp_rep = fingerprint_input(fp_src, out_dir=out_dir)
        print(
            f"fingerprint: {len(fp_rep['upm_packages'])} UPM package(s), {len(fp_rep['detected_sdks'])} SDK(s), "
            f"{fp_rep['skip_decompile_count']} skippable library assemblies",
            flush=True,
        )
        stages.append({"name": "fingerprint", "status": "ok", "exit_code": 0, "duration_s": round(time.monotonic() - t0, 2)})
    except Exception as exc:
        print(f"warning: fingerprint failed: {exc}", flush=True)
        stages.append({"name": "fingerprint", "status": "warning", "exit_code": 1, "duration_s": round(time.monotonic() - t0, 2)})

    # Stage 3c: SemanticModel-driven Roslyn Fixed-Point Auto-Fixer
    if auto_fix and primary and (src_dir / primary).is_dir() and (out_dir / "assemblies").is_dir():
        t0 = time.monotonic()
        print("\n==> [roslyn_fixer]", flush=True)
        try:
            from .roslyn_fixer import find_fixer_dll, run_roslyn_fixer
            find_fixer_dll()
            fx_rep = run_roslyn_fixer(
                out_dir,
                assembly=primary,
                unity_editor=unity_editor,
                dotnet=dn_exe,
                dotnet_home=env.get("DOTNET_CLI_HOME") or None,
            )
            print(
                f"roslyn_fixer: {fx_rep.get('before_errors', 0)} -> {fx_rep.get('after_errors', 0)} error(s) "
                f"| {fx_rep.get('total_fixes', 0)} fix(es)",
                flush=True,
            )
            stages.append({"name": "roslyn_fixer", "status": "ok", "exit_code": 0, "duration_s": round(time.monotonic() - t0, 2)})
        except FileNotFoundError:
            print("note: rewind-fixer.dll not built; skipping auto-fix", flush=True)
            stages.append({"name": "roslyn_fixer", "status": "skipped", "exit_code": 0, "duration_s": round(time.monotonic() - t0, 2)})
        except Exception as exc:
            print(f"warning: roslyn_fixer failed: {exc}", flush=True)
            stages.append({"name": "roslyn_fixer", "status": "warning", "exit_code": 1, "duration_s": round(time.monotonic() - t0, 2)})

    # Stage 4: Diagnostics (gap bundle, recovery map, compile check, p0 briefs, unity guide)
    so_path = _find_arm64_so(input_path, out_dir)
    if (out_dir / "recovery-evidence.jsonl").is_file():
        gb_cmd = [py, str(scripts_dir / "build-gap-bundle.py"), str(out_dir)]
        if so_path:
            gb_cmd.extend(["--so", str(so_path)])
        _run_stage("gap_bundle", gb_cmd, env, stages, allow_fail=True)
        _run_stage("recovery_map", [py, str(scripts_dir / "build-recovery-map.py"), str(out_dir)], env, stages, allow_fail=True)

    if primary and not skip_compile_check:
        cc_cmd = [
            py, str(scripts_dir / "build-compile-check.py"), str(out_dir),
            "--assembly", primary, "--lang-version", f"{csharp}.0", "--two-pass",
        ]
        if (out_dir / "recovery-map.json").is_file():
            cc_cmd.append("--update-map")
        if unity_project:
            cc_cmd.extend(["--unity-project", unity_project])
            if (src_dir / primary).is_dir():
                cc_cmd.extend(["--src-dir", str(src_dir / primary)])
        elif unity_editor and unity_editor.lower() != "none":
            cc_cmd.extend(["--unity-editor", unity_editor])
        if dn_exe:
            cc_cmd.extend(["--dotnet", dn_exe])
        if env.get("DOTNET_CLI_HOME"):
            cc_cmd.extend(["--dotnet-home", env["DOTNET_CLI_HOME"]])
        _run_stage("compile_check", cc_cmd, env, stages, allow_fail=True)

    guide_cmd = [py, str(scripts_dir / "build-unity-guide.py"), str(out_dir)]
    if primary:
        guide_cmd.extend(["--assembly", primary])
    if unity_version:
        guide_cmd.extend(["--unity-version", unity_version])
    if assetripper_export and pathlib.Path(assetripper_export).is_dir():
        guide_cmd.extend(["--assetripper-export", assetripper_export])
    _run_stage("unity_guide", guide_cmd, env, stages, allow_fail=True)

    if (out_dir / "recovery-map.json").is_file() and (out_dir / "gap-bundle.json").is_file():
        p0_cmd = [py, str(scripts_dir / "export-p0-briefs.py"), str(out_dir)]
        if src_dir.is_dir():
            p0_cmd.extend(["--cs-dir", str(src_dir)])
        _run_stage("p0_briefs", p0_cmd, env, stages, allow_fail=True)

    # Stage 4b: Scene-to-Script Reachability Graph
    if primary and (src_dir / primary).is_dir():
        t0 = time.monotonic()
        print("\n==> [reachability]", flush=True)
        try:
            rrep = analyze_reachability(out_dir, assembly=primary, assetripper_export=assetripper_export)
            rs = rrep.get("summary") or {}
            print(
                f"reachability: {rs.get('reachable_files', 0)}/{rs.get('total_files', 0)} active "
                f"| errors active={rs.get('reachable_compile_errors', 0)} dead={rs.get('unreachable_compile_errors', 0)}",
                flush=True,
            )
            stages.append({"name": "reachability", "status": "ok", "exit_code": 0, "duration_s": round(time.monotonic() - t0, 2)})
        except Exception as exc:
            print(f"warning: reachability failed: {exc}", flush=True)
            stages.append({"name": "reachability", "status": "warning", "exit_code": 1, "duration_s": round(time.monotonic() - t0, 2)})

    # Stage 5: Pre-Unity Quality Gates (stale/decls + runtime bombs)
    if src_dir.is_dir():
        scan_target = src_dir / primary if (primary and (src_dir / primary).is_dir()) else src_dir
        sd_cmd = [
            py, str(scripts_dir / "scan-stale-and-decls.py"),
            "--scripts", str(scan_target),
            "--json", str(out_dir / "stale-decls-report.json"),
        ]
        _run_stage("scan_stale_and_decls", sd_cmd, env, stages, allow_fail=True)

        rb_cmd = [
            py, str(scripts_dir / "audit-runtime-bombs.py"),
            "--scripts", str(src_dir),
            "--json", str(out_dir / "runtime-bombs-report.json"),
        ]
        if strict:
            rb_cmd.append("--strict")
        _run_stage("audit_runtime_bombs", rb_cmd, env, stages, allow_fail=not strict)

    # Stage 6: Optional AssetRipper Repair
    if unity_project and pathlib.Path(unity_project).is_dir():
        rep_cmd = [py, str(scripts_dir / "post-assetripper-repair.py"), "--project", unity_project]
        if catalog_bin:
            rep_cmd.extend(["--catalog-bin", catalog_bin])
        _run_stage("assetripper_repair", rep_cmd, env, stages, allow_fail=True)

    # Stage 7: Unified Report & Interactive HTML Dashboard
    t0 = time.monotonic()
    print("\n==> [unified_report]", flush=True)
    total_elapsed = round(time.monotonic() - started, 2)
    stages.append({"name": "unified_report", "status": "ok", "exit_code": 0, "duration_s": 0.0})
    report = build_unified_report(
        out_dir,
        input_path=str(input_path),
        meta_info=meta_info,
        assemblies=selected,
        stages=stages,
        elapsed_seconds=total_elapsed,
        unity_project=unity_project,
    )
    stages[-1]["duration_s"] = round(time.monotonic() - t0, 2)
    report["stages"] = stages

    json_path = out_dir / "mobwind-report.json"
    md_path = out_dir / "MOBWIND-REPORT.md"
    html_path = out_dir / "MOBWIND-DASHBOARD.html"
    json_path.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    md_path.write_text(render_markdown(report), encoding="utf-8")
    html_path.write_text(render_html_dashboard(report), encoding="utf-8")

    s = report["summary"]
    print(
        f"\ndone: {s['readiness']} | recovery={s['recovery_pct']:.2f}% ({s['methods_clean']:,}/{s['methods_with_body']:,}) "
        f"| P0={s['tiers']['P0']} P1={s['tiers']['P1']} | compile_err={s['compile_errors_total']} "
        f"| bombs={s['runtime_bombs_total']} (P0={s['runtime_bombs_p0']}) | elapsed={s['elapsed_seconds']:.1f}s",
        flush=True,
    )
    print(f"report:    {json_path}", flush=True)
    print(f"summary:   {md_path}", flush=True)
    print(f"dashboard: {html_path}", flush=True)
    return report

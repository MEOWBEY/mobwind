"""Unified CLI entrypoint for mobwind (`python mobwind.py <subcommand>`)."""

from __future__ import annotations

import argparse
import json
import pathlib
import subprocess
import sys
import webbrowser

from .auto_detect import probe_metadata
from .fingerprints import DEFAULT_DB_PATH, fingerprint_input, learn_helper_fingerprints, match_helper_fingerprints
from .oracle import run_semantic_oracle
from .patch_loop import build_patch_queue, verify_patch
from .pipeline import repo_root, run_pipeline
from .reachability import analyze_reachability
from .report_render import render_html_dashboard, render_markdown
from .report_schema import build_unified_report
from .roslyn_fixer import run_roslyn_fixer
from .unity_skeleton import export_unity_project


def _cmd_run(args: argparse.Namespace) -> int:
    out_dir = pathlib.Path(args.out).resolve()
    report = run_pipeline(
        pathlib.Path(args.input).resolve(),
        out_dir,
        assemblies=args.assembly or [],
        all_assemblies=args.all_assemblies,
        csharp=args.csharp,
        unity_compat=not args.no_unity_compat,
        emit_asmdef=not args.no_asmdef,
        threads=args.threads,
        unity_version=args.unity_version,
        unity_project=args.unity_project,
        unity_editor=args.unity_editor,
        auto_fix=not args.no_auto_fix,
        assetripper=args.assetripper,
        assetripper_export=args.assetripper_export,
        catalog_bin=args.catalog_bin,
        strict=args.strict,
        skip_decompile=args.skip_decompile,
        skip_compile_check=args.skip_compile_check,
        dotnet=args.dotnet,
        dotnet_home=args.dotnet_home,
        rewind_dll=args.rewind_dll,
    )
    if args.open_dashboard:
        webbrowser.open((out_dir / "MOBWIND-DASHBOARD.html").as_uri())
    if args.strict and report["summary"]["readiness"] == "BLOCKED":
        return 1
    return 0


def _cmd_probe(args: argparse.Namespace) -> int:
    info = probe_metadata(pathlib.Path(args.input), args.filter)
    if args.json:
        print(json.dumps(info, indent=2))
        return 0
    print(f"Metadata: {info['file']} ({info['size_mb']} MB)")
    print(f"Version:  v{info['metadata_version']} ({info['sanity']})")
    print(
        f"Counts:   images={info['images']}  types={info['types']:,}  methods={info['methods']:,}  "
        f"fields={info['fields']:,}  properties={info['properties']:,}  events={info['events']:,}"
    )
    print(f"Categories: {info['category_counts']}")
    print(f"Suggested game assemblies: {', '.join(info['suggested_game_assemblies']) or '(none)'}")
    print(f"Modules ({len(info['modules'])}):")
    for name, m in info["modules"].items():
        print(f"  {m['type_count']:5d} types  [{m['category']:<15}]  {name}")
    return 0


def _cmd_audit(args: argparse.Namespace) -> int:
    target = pathlib.Path(args.target).resolve()
    scripts_dir = repo_root() / "scripts"
    py = sys.executable

    if (target / "recovery-evidence.jsonl").is_file():
        out_dir = target
        src_dir = out_dir / "src"
    else:
        out_dir = pathlib.Path(args.out).resolve() if args.out else target
        src_dir = target

    out_dir.mkdir(parents=True, exist_ok=True)
    if src_dir.is_dir():
        rb_cmd = [py, str(scripts_dir / "audit-runtime-bombs.py"), "--scripts", str(src_dir), "--json", str(out_dir / "runtime-bombs-report.json")]
        if args.strict:
            rb_cmd.append("--strict")
        rc_rb = subprocess.run(rb_cmd).returncode

        sd_cmd = [py, str(scripts_dir / "scan-stale-and-decls.py"), "--scripts", str(src_dir), "--json", str(out_dir / "stale-decls-report.json")]
        if args.metadata:
            sd_cmd.extend(["--metadata", args.metadata])
        if args.assembly:
            sd_cmd.extend(["--assembly", args.assembly])
        subprocess.run(sd_cmd)
    else:
        rc_rb = 0

    report = build_unified_report(out_dir, input_path=str(target))
    (out_dir / "mobwind-report.json").write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    (out_dir / "MOBWIND-REPORT.md").write_text(render_markdown(report), encoding="utf-8")
    html_dest = pathlib.Path(args.html).resolve() if args.html else (out_dir / "MOBWIND-DASHBOARD.html")
    html_dest.write_text(render_html_dashboard(report), encoding="utf-8")
    print(f"dashboard: {html_dest}")
    return 1 if (args.strict and (rc_rb != 0 or report["summary"]["readiness"] == "BLOCKED")) else 0


def _cmd_repair(args: argparse.Namespace) -> int:
    scripts_dir = repo_root() / "scripts"
    cmd = [sys.executable, str(scripts_dir / "post-assetripper-repair.py"), "--project", args.project]
    if args.catalog_bin:
        cmd.extend(["--catalog-bin", args.catalog_bin])
    if args.dry_run:
        cmd.append("--dry-run")
    if args.run_in_unity:
        cmd.append("--run-in-unity")
    return subprocess.run(cmd).returncode


def _cmd_reachability(args: argparse.Namespace) -> int:
    out_dir = pathlib.Path(args.out_dir).resolve()
    rep = analyze_reachability(out_dir, assembly=args.assembly or None, assetripper_export=args.assetripper_export)
    if "error" in rep:
        print(f"error: {rep['error']}", file=sys.stderr)
        return 1
    s = rep["summary"]
    print(
        f"reachability {rep['assembly']}: {s['reachable_files']}/{s['total_files']} active ({s['reachable_pct']:.1f}%) | "
        f"errors active={s['reachable_compile_errors']} ({s['reachable_error_file_count']} files) "
        f"dead={s['unreachable_compile_errors']} ({s['unreachable_error_file_count']} files)"
    )
    print(f"wrote {out_dir / 'reachability-report.json'}")
    print(f"wrote {out_dir / 'REACHABILITY.md'}")
    return 0


def _cmd_patch(args: argparse.Namespace) -> int:
    out_dir = pathlib.Path(args.out_dir).resolve()
    if args.patch_action == "plan":
        q = build_patch_queue(out_dir, assembly=args.assembly or None, max_items=args.max_items, reachable_only=not args.all_files)
        print(f"patch queue ({q['assembly']}): {len(q['items'])}/{q['total_candidates']} files -> {out_dir / 'patches' / 'PATCH-QUEUE.md'}")
        return 0
    if args.patch_action == "verify":
        patch_text = pathlib.Path(args.patch).read_text(encoding="utf-8", errors="replace")
        res = verify_patch(
            out_dir,
            rel_path=args.file,
            patched_content=patch_text,
            assembly=args.assembly or None,
            unity_editor=args.unity_editor,
            apply=args.apply,
        )
        print(json.dumps(res, indent=2))
        return 0 if res["accepted"] else 1
    return 2


def _cmd_fix(args: argparse.Namespace) -> int:
    out_dir = pathlib.Path(args.out_dir).resolve()
    rep = run_roslyn_fixer(
        out_dir,
        assembly=args.assembly or None,
        unity_editor=args.unity_editor,
        max_passes=args.max_passes,
        dry_run=args.dry_run,
    )
    print(f"wrote {out_dir / 'roslyn-fixer-report.json'}")
    return 0 if rep.get("after_errors", 1) == 0 else 0


def _cmd_fingerprint(args: argparse.Namespace) -> int:
    db_path = pathlib.Path(args.db).resolve() if args.db else DEFAULT_DB_PATH
    if args.learn:
        res = learn_helper_fingerprints(pathlib.Path(args.learn).resolve(), db_path=db_path)
        print(json.dumps(res, indent=2))
        return 0
    if args.match:
        res = match_helper_fingerprints(pathlib.Path(args.match).resolve(), db_path=db_path)
        print(json.dumps(res, indent=2))
        return 0
    if not args.input:
        print("error: provide <input> or --learn/--match", file=sys.stderr)
        return 2
    out_dir = pathlib.Path(args.out).resolve() if args.out else None
    rep = fingerprint_input(pathlib.Path(args.input).resolve(), db_path=db_path, out_dir=out_dir)
    if args.json:
        print(json.dumps(rep, indent=2, ensure_ascii=False))
        return 0
    print(f"Assemblies: {rep['total_assemblies']} (game: {', '.join(rep['game_assemblies']) or '(none)'} | skip: {rep['skip_decompile_count']})")
    print(f"UPM packages ({len(rep['upm_packages'])}): {', '.join(sorted(rep['upm_packages'].keys())) or '(none)'}")
    print(f"Detected SDKs ({len(rep['detected_sdks'])}): {', '.join(rep['detected_sdks']) or '(none)'}")
    print(f"Helper DB: {rep.get('helper_db_entries', 0)} entries ({db_path})")
    if out_dir:
        print(f"wrote {out_dir / 'fingerprint-report.json'}")
        print(f"wrote {out_dir / 'suggested-manifest.json'}")
    return 0


def _cmd_export_project(args: argparse.Namespace) -> int:
    summary = export_unity_project(
        pathlib.Path(args.out_dir).resolve(),
        pathlib.Path(args.dest).resolve(),
        input_path=pathlib.Path(args.input).resolve() if args.input else None,
        assetripper_export=pathlib.Path(args.assetripper_export).resolve() if args.assetripper_export else None,
        unity_version=args.unity_version,
    )
    print(
        f"exported Unity skeleton: {summary['dest_dir']} (Unity {summary['unity_version']}) | "
        f"{summary['copied_cs_files']} .cs files | {summary['upm_package_count']} UPM deps | "
        f"SDKs={len(summary['detected_sdks'])}"
    )
    return 0


def _cmd_oracle(args: argparse.Namespace) -> int:
    return run_semantic_oracle(mode=args.mode, unity_editor=args.unity_editor, keep_temp=args.keep_temp)


def _cmd_mcp(args: argparse.Namespace) -> int:
    scripts_dir = repo_root() / "scripts"
    cmd = [sys.executable, str(scripts_dir / "mobwind_mcp.py")]
    if args.self_test:
        cmd.append("--self-test")
    return subprocess.run(cmd).returncode


def _cmd_bench(args: argparse.Namespace) -> int:
    scripts_dir = repo_root() / "scripts"
    if args.compare:
        return subprocess.run([sys.executable, str(scripts_dir / "compare-bench.py"), args.compare, args.target]).returncode
    print("Pass --compare <baseline-dir> <new-dir> to compare benchmark runs.")
    return 2


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(
        prog="mobwind",
        description="Unified one-click Unity IL2CPP recovery, diagnostics, quality gates, and interactive dashboard.",
    )
    sub = ap.add_subparsers(dest="command", required=True)

    p_run = sub.add_parser("run", help="One-click end-to-end recovery + diagnostics + HTML dashboard")
    p_run.add_argument("input", help="Authorized, unencrypted APK/XAPK/APKS/AAB/folder/binary")
    p_run.add_argument("-o", "--out", default="./mobwind-out", help="Output workspace directory")
    p_run.add_argument("--assembly", action="append", help="Assembly to recover (auto-detected if omitted)")
    p_run.add_argument("--all-assemblies", action="store_true", help="Recover all assemblies instead of auto-selected game assemblies")
    p_run.add_argument("--csharp", default="9", help="Target C# version (default: 9 for Unity)")
    p_run.add_argument("--no-unity-compat", action="store_true", help="Disable --unity-compat AST rewrites")
    p_run.add_argument("--no-asmdef", action="store_true", help="Skip .asmdef generation")
    p_run.add_argument("--threads", type=int, default=0, help="Worker thread count")
    p_run.add_argument("--unity-version", default="")
    p_run.add_argument("--unity-project", default="")
    p_run.add_argument("--unity-editor", default="auto", help="Reference profile: 'auto' (default), 'none', or Unity Editor root path")
    p_run.add_argument("--no-auto-fix", action="store_true", help="Skip automatic Rewind.RoslynFixer pass")
    p_run.add_argument("--assetripper", default="")
    p_run.add_argument("--assetripper-export", default="")
    p_run.add_argument("--catalog-bin", default="")
    p_run.add_argument("--strict", action="store_true", help="Fail non-zero on P0 bombs or missing scripts")
    p_run.add_argument("--skip-decompile", action="store_true")
    p_run.add_argument("--skip-compile-check", action="store_true")
    p_run.add_argument("--dotnet", default=None)
    p_run.add_argument("--dotnet-home", default=None)
    p_run.add_argument("--rewind-dll", default=None)
    p_run.add_argument("--open-dashboard", action="store_true", help="Open MOBWIND-DASHBOARD.html when done")
    p_run.set_defaults(func=_cmd_run)

    p_probe = sub.add_parser("probe", help="Fast (<0.5s) metadata probe and game-assembly auto-detection")
    p_probe.add_argument("input", help="global-metadata.dat, extracted folder, or APK/XAPK")
    p_probe.add_argument("--filter", help="Substring filter for module names")
    p_probe.add_argument("--json", action="store_true")
    p_probe.set_defaults(func=_cmd_probe)

    p_audit = sub.add_parser("audit", help="Run zero-dependency quality gates and build unified HTML dashboard")
    p_audit.add_argument("target", help="mobwind output folder or Assets/Scripts directory")
    p_audit.add_argument("-o", "--out", default="")
    p_audit.add_argument("--metadata", default="")
    p_audit.add_argument("--assembly", default="")
    p_audit.add_argument("--html", default="")
    p_audit.add_argument("--strict", action="store_true")
    p_audit.set_defaults(func=_cmd_audit)

    p_rep = sub.add_parser("repair", help="Post-AssetRipper Unity project repair")
    p_rep.add_argument("--project", required=True)
    p_rep.add_argument("--catalog-bin", default="")
    p_rep.add_argument("--dry-run", action="store_true")
    p_rep.add_argument("--run-in-unity", action="store_true")
    p_rep.set_defaults(func=_cmd_repair)

    p_bench = sub.add_parser("bench", help="Compare benchmark runs (Regressed: 0 gate)")
    p_bench.add_argument("--compare", default="", help="Baseline output directory")
    p_bench.add_argument("target", nargs="?", default="", help="New output directory")
    p_bench.set_defaults(func=_cmd_bench)

    p_reach = sub.add_parser("reachability", help="Compute scene-to-script reachability graph and rank active errors")
    p_reach.add_argument("out_dir", help="mobwind output folder")
    p_reach.add_argument("--assembly", default="")
    p_reach.add_argument("--assetripper-export", default="")
    p_reach.set_defaults(func=_cmd_reachability)

    p_patch = sub.add_parser("patch", help="Verified final-mile patch queue and Roslyn+bomb-gated patch verifier")
    patch_sub = p_patch.add_subparsers(dest="patch_action", required=True)
    p_plan = patch_sub.add_parser("plan", help="Generate compact micro-context patch queue")
    p_plan.add_argument("out_dir")
    p_plan.add_argument("--assembly", default="")
    p_plan.add_argument("--max-items", type=int, default=25)
    p_plan.add_argument("--all-files", action="store_true", help="Include unreachable files too")
    p_plan.set_defaults(func=_cmd_patch)
    p_ver = patch_sub.add_parser("verify", help="Verify a proposed file patch against Roslyn + P0 bomb gate (auto-rollback)")
    p_ver.add_argument("out_dir")
    p_ver.add_argument("--file", required=True, help="Relative path inside src/<assembly>/")
    p_ver.add_argument("--patch", required=True, help="Path to patched .cs file")
    p_ver.add_argument("--assembly", default="")
    p_ver.add_argument("--unity-editor", default="auto")
    p_ver.add_argument("--apply", action="store_true", help="Keep the patch on disk if accepted")
    p_ver.set_defaults(func=_cmd_patch)

    p_fix = sub.add_parser("fix", help="Run in-memory Roslyn SemanticModel fixed-point fixer on recovered C#")
    p_fix.add_argument("out_dir", help="mobwind output folder")
    p_fix.add_argument("--assembly", default="")
    p_fix.add_argument("--unity-editor", default="auto")
    p_fix.add_argument("--max-passes", type=int, default=4)
    p_fix.add_argument("--dry-run", action="store_true")
    p_fix.set_defaults(func=_cmd_fix)

    p_fp = sub.add_parser("fingerprint", help="Fingerprint SDKs/UPM packages and maintain cross-game ARM64 helper DB")
    p_fp.add_argument("input", nargs="?", default="", help="APK, extracted folder, global-metadata.dat, or mobwind output dir")
    p_fp.add_argument("-o", "--out", default="", help="Optional directory to write fingerprint-report.json and suggested-manifest.json")
    p_fp.add_argument("--learn", default="", help="Learn ARM64 helper mnemonic hashes from <out-dir>/gap-bundle.json")
    p_fp.add_argument("--match", default="", help="Match <out-dir>/gap-bundle.json against learned helper DB")
    p_fp.add_argument("--db", default="", help="Override fingerprint DB path (default ~/.mobwind/fingerprints.json)")
    p_fp.add_argument("--json", action="store_true")
    p_fp.set_defaults(func=_cmd_fingerprint)

    p_exp = sub.add_parser("export-project", help="Generate a ready-to-open Unity project skeleton with manifest.json and Editor window")
    p_exp.add_argument("out_dir", help="mobwind output folder")
    p_exp.add_argument("--dest", required=True, help="Destination Unity project folder")
    p_exp.add_argument("--input", default="", help="Optional original APK/folder for Unity version and UPM detection")
    p_exp.add_argument("--assetripper-export", default="", help="Optional AssetRipper export for UnityEvent callback cross-check")
    p_exp.add_argument("--unity-version", default="")
    p_exp.set_defaults(func=_cmd_export_project)

    p_oracle = sub.add_parser("oracle", help="Run semantic round-trip oracle (decompile -> recompile -> compare)")
    p_oracle.add_argument("--mode", choices=("il", "arm64"), default="il", help="Round-trip mode: fast 'il' (default) or full 'arm64' IL2CPP compile+decompile")
    p_oracle.add_argument("--unity-editor", default="auto", help="Unity Editor root for ARM64 IL2CPP toolchain")
    p_oracle.add_argument("--keep-temp", action="store_true")
    p_oracle.set_defaults(func=_cmd_oracle)

    p_mcp = sub.add_parser("mcp", help="Launch local stdio MCP server")
    p_mcp.add_argument("--self-test", action="store_true")
    p_mcp.set_defaults(func=_cmd_mcp)

    args = ap.parse_args(argv)
    return int(args.func(args))

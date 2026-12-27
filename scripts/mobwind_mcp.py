#!/usr/bin/env python3
"""
Zero-dependency stdio JSON-RPC 2.0 MCP Server for mobwind.

Inspired by il2cpp_mcp, exposes mobwind's metadata prober, runtime-bomb auditor,
structural/stale-read scanner, and recovered-C# search/slice tools directly to
MCP-compatible coding agents.

Usage (configure in your MCP client config):
  {
    "mcpServers": {
      "mobwind": {
        "command": "python",
        "args": ["<path/to/mobwind>/scripts/mobwind_mcp.py"]
      }
    }
  }

Quick self-test:
  python scripts/mobwind_mcp.py --self-test
"""

from __future__ import annotations

import json
import pathlib
import re
import subprocess
import sys

SCRIPTS_DIR = pathlib.Path(__file__).resolve().parent
PROTOCOL_VERSION = "2024-11-05"

TOOLS = [
    {
        "name": "mobwind_probe_metadata",
        "description": "Fast (<1s) Unity IL2CPP global-metadata.dat prober (v24-v31 and Unity 6 v39). Returns version, table counts, and module type counts.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "metadata_path": {"type": "string", "description": "Absolute path to global-metadata.dat"},
                "filter": {"type": "string", "description": "Optional case-insensitive module name substring filter"},
            },
            "required": ["metadata_path"],
        },
    },
    {
        "name": "mobwind_audit_runtime_bombs",
        "description": "Run mobwind's pre-Play-Mode runtime-bomb, stub-assembly, Localization, TMP Alpha8, reserved-folder, and PresentationOverrides auditor on Assets/Scripts.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "scripts_dir": {"type": "string", "description": "Absolute path to project/Assets/Scripts"},
                "strict": {"type": "boolean", "description": "Fail on critical P0 bombs"},
                "top": {"type": "integer", "description": "Number of worst files to include (default 15)"},
            },
            "required": ["scripts_dir"],
        },
    },
    {
        "name": "mobwind_scan_stale_and_decls",
        "description": "Run structural brace/goto/arg checks, stale-read risk scan, stub/extern audit, BetterCpp2IL-style AST cleanup counts, and optional metadata decl coverage diff.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "scripts_dir": {"type": "string", "description": "Absolute path to recovered .cs directory"},
                "metadata_path": {"type": "string", "description": "Optional global-metadata.dat for type-coverage diff"},
                "assembly": {"type": "string", "description": "Optional assembly name (e.g. Assembly-CSharp.dll)"},
                "top": {"type": "integer", "description": "Top files to include (default 15)"},
            },
            "required": ["scripts_dir"],
        },
    },
    {
        "name": "mobwind_search_symbol",
        "description": "Fast regex/substring search across recovered .cs files returning file:line matches.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "scripts_dir": {"type": "string", "description": "Absolute path to .cs directory"},
                "pattern": {"type": "string", "description": "Regex or literal text to search"},
                "regex": {"type": "boolean", "description": "Treat pattern as regex (default false)"},
                "max_results": {"type": "integer", "description": "Maximum matches to return (default 40)"},
            },
            "required": ["scripts_dir", "pattern"],
        },
    },
    {
        "name": "mobwind_read_slice",
        "description": "Read a bounded line range from a recovered .cs file.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "file_path": {"type": "string", "description": "Absolute path to the .cs file"},
                "start_line": {"type": "integer", "description": "1-based start line (default 1)"},
                "end_line": {"type": "integer", "description": "1-based inclusive end line (default start_line + 120)"},
            },
            "required": ["file_path"],
        },
    },
    {
        "name": "mobwind_run_pipeline",
        "description": "Run the unified one-click mobwind recovery pipeline (preflight, decompile, asmdef, diagnostics, quality gates, and interactive HTML dashboard).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "input_path": {"type": "string", "description": "Authorized, unencrypted APK/XAPK/folder/binary"},
                "out_dir": {"type": "string", "description": "Output workspace directory"},
                "assemblies": {"type": "array", "items": {"type": "string"}, "description": "Optional assemblies (auto-detected if omitted)"},
                "unity_compat": {"type": "boolean", "description": "Enable --unity-compat AST rewrites (default true)"},
                "strict": {"type": "boolean", "description": "Fail non-zero on P0 runtime bombs"},
            },
            "required": ["input_path", "out_dir"],
        },
    },
    {
        "name": "mobwind_read_report",
        "description": "Read summary KPIs, top root causes, and filtered diagnostics from a unified mobwind-report.json.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "report_path": {"type": "string", "description": "Path to mobwind-report.json or its containing output directory"},
                "severity": {"type": "string", "description": "Optional filter: P0, P1, P2, P3, INFO"},
                "layer": {"type": "string", "description": "Optional filter: decompiler, roslyn, runtime_bomb, structural, unity_assets"},
                "limit": {"type": "integer", "description": "Max diagnostics to return (default 25)"},
            },
            "required": ["report_path"],
        },
    },
    {
        "name": "mobwind_verify_patch",
        "description": "Machine-verify a proposed C# file patch against Roslyn (with Unity Reference Profile) and the P0 runtime-bomb gate. Automatically rolls back if rejected or apply=false.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "out_dir": {"type": "string", "description": "mobwind output workspace directory"},
                "rel_path": {"type": "string", "description": "Relative path inside src/<assembly>/"},
                "patched_content": {"type": "string", "description": "Complete proposed replacement C# source"},
                "assembly": {"type": "string", "description": "Optional assembly name"},
                "unity_editor": {"type": "string", "description": "Reference profile mode: 'auto', 'none', or editor root path"},
                "apply": {"type": "boolean", "description": "Keep patch on disk if accepted (default false)"},
            },
            "required": ["out_dir", "rel_path", "patched_content"],
        },
    },
    {
        "name": "mobwind_roslyn_fix",
        "description": "Run the in-memory SemanticModel-driven Rewind.RoslynFixer (CS0619, CS0122, CS0165, CS0266, CS0104) against real Unity references.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "out_dir": {"type": "string", "description": "mobwind output workspace directory"},
                "assembly": {"type": "string", "description": "Optional assembly name"},
                "unity_editor": {"type": "string", "description": "Reference profile mode: 'auto', 'none', or editor root path"},
                "max_passes": {"type": "integer", "description": "Max fixed-point passes (default 4)"},
                "dry_run": {"type": "boolean", "description": "Report fixes without modifying files"},
            },
            "required": ["out_dir"],
        },
    },
    {
        "name": "mobwind_fingerprint",
        "description": "Detect UPM packages and Asset Store SDKs, suggest skippable library assemblies, and build suggested-manifest.json.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "input_path": {"type": "string", "description": "APK, extracted folder, global-metadata.dat, or mobwind output dir"},
                "out_dir": {"type": "string", "description": "Optional directory to write fingerprint-report.json and suggested-manifest.json"},
            },
            "required": ["input_path"],
        },
    },
    {
        "name": "mobwind_reachability",
        "description": "Compute scene-to-script BFS reachability graph and rank compile errors in active vs unreachable (dead) files.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "out_dir": {"type": "string", "description": "mobwind output workspace directory"},
                "assembly": {"type": "string", "description": "Optional assembly name"},
                "assetripper_export": {"type": "string", "description": "Optional AssetRipper export directory"},
            },
            "required": ["out_dir"],
        },
    },
    {
        "name": "mobwind_export_project",
        "description": "Generate a ready-to-open Unity project skeleton (ProjectVersion.txt, Packages/manifest.json, Assets/Scripts, MobwindStatusWindow.cs).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "out_dir": {"type": "string", "description": "mobwind output workspace directory"},
                "dest_dir": {"type": "string", "description": "Destination Unity project directory"},
                "input_path": {"type": "string", "description": "Optional original APK/folder for Unity version & UPM detection"},
                "assetripper_export": {"type": "string", "description": "Optional AssetRipper export for UnityEvent callback check"},
                "unity_version": {"type": "string", "description": "Optional explicit Unity version override"},
            },
            "required": ["out_dir", "dest_dir"],
        },
    },
]


def _run_py(script_name: str, args: list[str], timeout: int = 120) -> tuple[int, str]:
    cmd = [sys.executable, str(SCRIPTS_DIR / script_name), *args]
    proc = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout, encoding="utf-8", errors="replace")
    out = proc.stdout.strip()
    if proc.stderr.strip():
        out = f"{out}\n[stderr]\n{proc.stderr.strip()}" if out else proc.stderr.strip()
    return proc.returncode, out


def _search_symbol(scripts_dir: str, pattern: str, use_regex: bool = False, max_results: int = 40) -> str:
    root = pathlib.Path(scripts_dir)
    if not root.is_dir():
        return f"ERROR: directory not found: {root}"
    rx = re.compile(pattern) if use_regex else re.compile(re.escape(pattern))
    hits: list[str] = []
    for f in sorted(root.rglob("*.cs")):
        try:
            txt = f.read_text(encoding="utf-8", errors="ignore")
        except OSError:
            continue
        if not use_regex and pattern not in txt:
            continue
        for lineno, line in enumerate(txt.splitlines(), 1):
            if rx.search(line):
                rel = f.relative_to(root).as_posix()
                hits.append(f"{rel}:{lineno}: {line.strip()[:160]}")
                if len(hits) >= max_results:
                    return "\n".join(hits) + f"\n... (truncated at {max_results} hits)"
    return "\n".join(hits) if hits else "(no matches)"


def _read_slice(file_path: str, start_line: int = 1, end_line: int | None = None) -> str:
    p = pathlib.Path(file_path)
    if not p.is_file():
        return f"ERROR: file not found: {p}"
    lines = p.read_text(encoding="utf-8", errors="ignore").splitlines()
    s = max(1, int(start_line))
    e = min(len(lines), int(end_line) if end_line is not None else s + 120)
    return "\n".join(f"{i:5d}: {lines[i - 1]}" for i in range(s, e + 1))


def dispatch_tool(name: str, args: dict) -> dict:
    if name == "mobwind_probe_metadata":
        cli = ["--metadata", args["metadata_path"], "--json"]
        if args.get("filter"):
            cli += ["--filter", str(args["filter"])]
        rc, out = _run_py("probe-metadata.py", cli, timeout=30)
        return {"content": [{"type": "text", "text": out}], "isError": rc != 0}

    if name == "mobwind_audit_runtime_bombs":
        cli = ["--scripts", args["scripts_dir"], "--top", str(args.get("top", 15))]
        if args.get("strict"):
            cli.append("--strict")
        rc, out = _run_py("audit-runtime-bombs.py", cli, timeout=180)
        return {"content": [{"type": "text", "text": out}], "isError": rc not in (0, 1)}

    if name == "mobwind_scan_stale_and_decls":
        cli = ["--scripts", args["scripts_dir"], "--top", str(args.get("top", 15))]
        if args.get("metadata_path"):
            cli += ["--metadata", str(args["metadata_path"])]
        if args.get("assembly"):
            cli += ["--assembly", str(args["assembly"])]
        rc, out = _run_py("scan-stale-and-decls.py", cli, timeout=180)
        return {"content": [{"type": "text", "text": out}], "isError": rc not in (0, 1)}

    if name == "mobwind_search_symbol":
        out = _search_symbol(
            args["scripts_dir"],
            args["pattern"],
            bool(args.get("regex", False)),
            int(args.get("max_results", 40)),
        )
        return {"content": [{"type": "text", "text": out}], "isError": out.startswith("ERROR:")}

    if name == "mobwind_read_slice":
        out = _read_slice(
            args["file_path"],
            int(args.get("start_line", 1)),
            args.get("end_line"),
        )
        return {"content": [{"type": "text", "text": out}], "isError": out.startswith("ERROR:")}

    if name == "mobwind_run_pipeline":
        cli = [str(SCRIPTS_DIR.parent / "mobwind.py"), "run", args["input_path"], "-o", args["out_dir"]]
        for asm in args.get("assemblies") or []:
            cli += ["--assembly", str(asm)]
        if args.get("unity_compat") is False:
            cli.append("--no-unity-compat")
        if args.get("strict"):
            cli.append("--strict")
        proc = subprocess.run([sys.executable, *cli], capture_output=True, text=True, timeout=1800, encoding="utf-8", errors="replace")
        out = proc.stdout.strip()
        if proc.stderr.strip():
            out = f"{out}\n[stderr]\n{proc.stderr.strip()}" if out else proc.stderr.strip()
        return {"content": [{"type": "text", "text": out[-12000:]}], "isError": proc.returncode != 0}

    if name == "mobwind_read_report":
        rp = pathlib.Path(args["report_path"])
        if rp.is_dir():
            rp = rp / "mobwind-report.json"
        if not rp.is_file():
            return {"content": [{"type": "text", "text": f"ERROR: report not found: {rp}"}], "isError": True}
        data = json.loads(rp.read_text(encoding="utf-8", errors="replace"))
        diags = data.get("diagnostics") or []
        if args.get("severity"):
            sev = str(args["severity"]).upper()
            diags = [d for d in diags if d.get("severity") == sev]
        if args.get("layer"):
            lay = str(args["layer"]).lower()
            diags = [d for d in diags if d.get("layer") == lay]
        limit = max(1, min(200, int(args.get("limit", 25))))
        payload = {
            "summary": data.get("summary"),
            "assemblies": data.get("assemblies"),
            "top_root_causes": (data.get("top_root_causes") or [])[:10],
            "diagnostics_count": len(diags),
            "diagnostics": diags[:limit],
        }
        return {"content": [{"type": "text", "text": json.dumps(payload, indent=2)}], "isError": False}

    if name == "mobwind_verify_patch":
        repo = SCRIPTS_DIR.parent
        if str(repo) not in sys.path:
            sys.path.insert(0, str(repo))
        from mobwind_kit.patch_loop import verify_patch
        try:
            res = verify_patch(
                pathlib.Path(args["out_dir"]).resolve(),
                rel_path=str(args["rel_path"]),
                patched_content=str(args["patched_content"]),
                assembly=args.get("assembly") or None,
                unity_editor=str(args.get("unity_editor") or "auto"),
                apply=bool(args.get("apply", False)),
            )
            return {"content": [{"type": "text", "text": json.dumps(res, indent=2)}], "isError": False}
        except Exception as exc:
            return {"content": [{"type": "text", "text": f"ERROR: {exc}"}], "isError": True}

    if name in ("mobwind_roslyn_fix", "mobwind_fingerprint", "mobwind_reachability", "mobwind_export_project"):
        repo = SCRIPTS_DIR.parent
        if str(repo) not in sys.path:
            sys.path.insert(0, str(repo))
        try:
            if name == "mobwind_roslyn_fix":
                from mobwind_kit.roslyn_fixer import run_roslyn_fixer
                res = run_roslyn_fixer(
                    pathlib.Path(args["out_dir"]).resolve(),
                    assembly=args.get("assembly") or None,
                    unity_editor=str(args.get("unity_editor") or "auto"),
                    max_passes=int(args.get("max_passes", 4)),
                    dry_run=bool(args.get("dry_run", False)),
                )
            elif name == "mobwind_fingerprint":
                from mobwind_kit.fingerprints import fingerprint_input
                res = fingerprint_input(
                    pathlib.Path(args["input_path"]).resolve(),
                    out_dir=pathlib.Path(args["out_dir"]).resolve() if args.get("out_dir") else None,
                )
            elif name == "mobwind_reachability":
                from mobwind_kit.reachability import analyze_reachability
                res = analyze_reachability(
                    pathlib.Path(args["out_dir"]).resolve(),
                    assembly=args.get("assembly") or None,
                    assetripper_export=str(args.get("assetripper_export") or ""),
                )
            else:
                from mobwind_kit.unity_skeleton import export_unity_project
                res = export_unity_project(
                    pathlib.Path(args["out_dir"]).resolve(),
                    pathlib.Path(args["dest_dir"]).resolve(),
                    input_path=pathlib.Path(args["input_path"]).resolve() if args.get("input_path") else None,
                    assetripper_export=pathlib.Path(args["assetripper_export"]).resolve() if args.get("assetripper_export") else None,
                    unity_version=str(args.get("unity_version") or ""),
                )
            return {"content": [{"type": "text", "text": json.dumps(res, indent=2, ensure_ascii=False)}], "isError": False}
        except Exception as exc:
            return {"content": [{"type": "text", "text": f"ERROR: {exc}"}], "isError": True}

    return {"content": [{"type": "text", "text": f"Unknown tool: {name}"}], "isError": True}


def handle_message(msg: dict) -> dict | None:
    method = msg.get("method")
    msg_id = msg.get("id")
    params = msg.get("params") or {}

    if method == "initialize":
        return {
            "jsonrpc": "2.0",
            "id": msg_id,
            "result": {
                "protocolVersion": PROTOCOL_VERSION,
                "capabilities": {"tools": {}},
                "serverInfo": {"name": "mobwind-mcp", "version": "1.0.0"},
            },
        }
    if method == "notifications/initialized":
        return None
    if method == "tools/list":
        return {"jsonrpc": "2.0", "id": msg_id, "result": {"tools": TOOLS}}
    if method == "tools/call":
        res = dispatch_tool(params.get("name", ""), params.get("arguments") or {})
        return {"jsonrpc": "2.0", "id": msg_id, "result": res}
    if method == "ping":
        return {"jsonrpc": "2.0", "id": msg_id, "result": {}}

    if msg_id is not None:
        return {
            "jsonrpc": "2.0",
            "id": msg_id,
            "error": {"code": -32601, "message": f"Method not found: {method}"},
        }
    return None


def main() -> int:
    if "--self-test" in sys.argv:
        init = handle_message({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}})
        tl = handle_message({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}})
        assert init and init["result"]["serverInfo"]["name"] == "mobwind-mcp"
        assert tl and len(tl["result"]["tools"]) == 12
        print(f"OK: mobwind-mcp self-test passed ({len(tl['result']['tools'])} tools registered)")
        return 0

    for raw in sys.stdin:
        raw = raw.lstrip("\ufeff").strip()
        if not raw:
            continue
        try:
            msg = json.loads(raw)
        except json.JSONDecodeError as exc:
            sys.stdout.write(json.dumps({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": str(exc)}}) + "\n")
            sys.stdout.flush()
            continue
        resp = handle_message(msg)
        if resp is not None:
            sys.stdout.write(json.dumps(resp) + "\n")
            sys.stdout.flush()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

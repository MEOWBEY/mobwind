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
        "args": ["E:/chaos-crew-tower-smash/mobwind/scripts/mobwind_mcp.py"]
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
                "assembly": {"type": "string", "description": "Optional assembly name (e.g. TrueLoop.Game.dll)"},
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
        assert tl and len(tl["result"]["tools"]) == 5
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

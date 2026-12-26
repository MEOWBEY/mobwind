# MCP Server

`scripts/mobwind_mcp.py` is a zero-dependency **stdio JSON-RPC 2.0** Model Context Protocol server (Python stdlib only) that lets AI coding agents inspect IL2CPP metadata, audit recovered Unity scripts, and read targeted C# slices directly.

## Quick Verification

```powershell
python scripts/mobwind_mcp.py --self-test
```

## Client Configuration

Add this entry to your MCP client configuration:

```json
{
  "mcpServers": {
    "mobwind": {
      "command": "python",
      "args": ["<path/to/mobwind>/scripts/mobwind_mcp.py"]
    }
  }
}
```

## Available Tools

| Tool | Description | Required Args |
|---|---|---|
| `mobwind_probe_metadata` | Fast (`<0.5s`) `global-metadata.dat` probe (`v24–v31` & Unity 6 `v39`) returning version, table counts, and module type counts | `metadata_path` |
| `mobwind_audit_runtime_bombs` | Runs `audit-runtime-bombs.py` (with optional `strict: true` P0 failure gate) | `scripts_dir` |
| `mobwind_scan_stale_and_decls` | Runs `scan-stale-and-decls.py` (structural checks, `stale_read_risk`, AST cleanup counts, optional metadata type-coverage diff) | `scripts_dir` |
| `mobwind_search_symbol` | Literal or regex search across recovered `.cs` files returning `file:line: snippet` | `scripts_dir`, `pattern` |
| `mobwind_read_slice` | Reads a bounded 1-based line range from any recovered `.cs` file | `file_path` |

## Notes

- Handles incoming UTF-8 BOM gracefully for Windows PowerShell pipes.
- Returns structured `isError` flags without crashing the stdio loop on malformed JSON.

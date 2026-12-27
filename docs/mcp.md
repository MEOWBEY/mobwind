# MCP Server

`scripts/mobwind_mcp.py` is a zero-dependency **stdio JSON-RPC 2.0** Model Context Protocol server (Python stdlib only) that lets AI coding agents run pipelines, inspect IL2CPP metadata, audit recovered scripts, query reports, and read targeted C# slices.

## Verification

```powershell
python mobwind.py mcp --self-test
```

## Client Configuration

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

## Tools (12)

| Tool | Description | Required Args |
|---|---|---|
| `mobwind_probe_metadata` | Fast (`<0.5s`) `global-metadata.dat` probe (`v24–v39`) returning version, table counts, and module type counts | `metadata_path` |
| `mobwind_audit_runtime_bombs` | Runs `audit-runtime-bombs.py` (supports `strict: true` P0 exit gate) | `scripts_dir` |
| `mobwind_scan_stale_and_decls` | Runs `scan-stale-and-decls.py` (structural checks, `stale_read_risk`, optional metadata type-coverage diff) | `scripts_dir` |
| `mobwind_search_symbol` | Literal or regex search across recovered `.cs` files returning `file:line: snippet` | `scripts_dir`, `pattern` |
| `mobwind_read_slice` | Reads a bounded 1-based line range from any recovered `.cs` file | `file_path` |
| `mobwind_run_pipeline` | Runs `mobwind.py run` producing diagnostics, quality gates, `mobwind-report.json`, and `MOBWIND-DASHBOARD.html` | `input_path`, `out_dir` |
| `mobwind_read_report` | Queries KPIs, top root causes, and filtered diagnostics (`severity`, `layer`, `limit`) from `mobwind-report.json` | `report_path` |
| `mobwind_verify_patch` | Machine-verifies a proposed `.cs` patch against Roslyn (Unity Reference Profile) and the P0 bomb gate, auto-rolling back if rejected | `out_dir`, `rel_path`, `patched_content` |
| `mobwind_roslyn_fix` | Runs the in-memory `SemanticModel`-driven `Rewind.RoslynFixer` (`CS0619`, `CS0122`, `CS0165`, `CS0266`, `CS0104`) against Unity references | `out_dir` |
| `mobwind_fingerprint` | Detects UPM packages/SDKs, skippable library assemblies, and writes `suggested-manifest.json` | `input_path` |
| `mobwind_reachability` | Computes scene-to-script BFS reachability ranking errors in active vs unreachable files | `out_dir` |
| `mobwind_export_project` | Generates a ready-to-open Unity project skeleton (`ProjectVersion.txt`, `Packages/manifest.json`, `Assets/Scripts`, `MobwindStatusWindow.cs`) | `out_dir`, `dest_dir` |

Handles UTF-8 BOM on Windows PowerShell pipes and returns structured `isError` responses without crashing on malformed input.

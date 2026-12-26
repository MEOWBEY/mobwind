# Getting Started

## Prerequisites

- **.NET 10 SDK** (for building `Rewind.slnx` and running `rewind.dll`)
- **Python 3.10+** (for `scripts/`)
- Optional: `capstone` and `pyelftools` (`pip install capstone pyelftools`) to include ARM64 disassembly slices in `gap-bundle.json` and `p0-briefs.md`

## Build

```powershell
dotnet build Rewind.slnx -c Release
```

Outputs:
- CLI: `src/Rewind.Cli/bin/Release/net10.0/rewind.dll`
- Lab tool: `src/Rewind.Lab/bin/Release/net10.0/rewind-lab.dll`
- Desktop GUI (Windows-only): `src/Rewind.Gui`

## Basic Decompilation

```powershell
# Decompile a single assembly to IL + C# 9 + diagnostics
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll decompile <input> `
  --assembly <AssemblyName> --csharp 9 --sanitize-names -o <out-dir>

# Re-export C# only with opt-in Unity compatibility rewrites
dotnet src/Rewind.Cli/bin/Release/net10.0/rewind.dll source <out-dir>/assemblies/<AssemblyName>.dll `
  --csharp 9 --sanitize-names --unity-compat -o <out-dir>
```

## Useful Options & Environment Variables

| Option / Env Var | Purpose |
|---|---|
| `--unity-compat` | Enable targeted AST rewrites for Unity/IL2CPP compilation (keeps default mode unchanged) |
| `--retry-incomplete <path>` | SHA-256-verified incremental retry using a previous `recovery-evidence.jsonl` |
| `--method-filter <substr>` | Decompile only methods matching a substring for fast iteration |
| `REWIND_METHOD_TIMEOUT_MS` | Per-method timeout on a dedicated 64 MiB-stack worker thread (e.g. `30000`) |
| `REWIND_SLOW_METHOD_MS` | Log methods exceeding a duration threshold (e.g. `5000`) |

## Next Steps

- Run the full Unity recovery pipeline: [Unity Pipeline](unity-pipeline.md)
- Inspect available tools and gates: [CLI & Scripts Reference](cli-and-scripts.md)
- Connect AI coding agents: [MCP Server](mcp-server.md)

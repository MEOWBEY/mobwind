"""Python wrapper for Rewind.RoslynFixer (in-memory SemanticModel-driven fixed-point fixer)."""

from __future__ import annotations

import json
import os
import pathlib
import subprocess

from .pipeline import find_dotnet, repo_root
from .unity_refs import discover_unity_editor, resolve_compile_references


def find_fixer_dll(explicit: str | None = None) -> pathlib.Path:
    if explicit:
        p = pathlib.Path(explicit)
        if not p.is_file():
            raise FileNotFoundError(f"rewind-fixer.dll not found: {p}")
        return p
    cand = repo_root() / "src" / "Rewind.RoslynFixer" / "bin" / "Release" / "net10.0" / "rewind-fixer.dll"
    if cand.is_file():
        return cand
    raise FileNotFoundError(
        f"rewind-fixer.dll not found at {cand}; build first with `dotnet build Rewind.slnx -c Release`."
    )


def _pick_assembly(out_dir: pathlib.Path, explicit: str | None) -> str:
    if explicit:
        return explicit
    src_dir = out_dir / "src"
    if not src_dir.is_dir():
        raise FileNotFoundError(f"Missing src dir: {src_dir}")
    dirs = sorted(d.name for d in src_dir.iterdir() if d.is_dir())
    if "Assembly-CSharp" in dirs:
        return "Assembly-CSharp"
    if not dirs:
        raise FileNotFoundError(f"No assembly directories under {src_dir}")
    return dirs[0]


def run_roslyn_fixer(
    out_dir: pathlib.Path,
    *,
    assembly: str | None = None,
    unity_editor: str = "auto",
    max_passes: int = 4,
    dry_run: bool = False,
    dotnet: str | None = None,
    dotnet_home: str | None = None,
    fixer_dll: str | None = None,
) -> dict:
    asm = _pick_assembly(out_dir, assembly)
    cs_dir = out_dir / "src" / asm
    asm_dir = out_dir / "assemblies"
    if not cs_dir.is_dir():
        raise FileNotFoundError(f"Source directory not found: {cs_dir}")
    if not asm_dir.is_dir():
        raise FileNotFoundError(f"Assemblies directory not found: {asm_dir}")

    prof = discover_unity_editor(unity_editor)
    refs, _, ref_mode = resolve_compile_references(asm_dir, asm, prof)

    refs_file = out_dir / "_fixer_refs.txt"
    refs_file.write_text("\n".join(str(r.resolve()) for r in refs) + "\n", encoding="utf-8")

    report_path = out_dir / "roslyn-fixer-report.json"
    dll = find_fixer_dll(fixer_dll)
    dn, auto_home = find_dotnet(dotnet)

    env = os.environ.copy()
    if dotnet_home or auto_home:
        env["DOTNET_CLI_HOME"] = dotnet_home or auto_home or ""

    cmd = [
        dn,
        str(dll),
        "--src", str(cs_dir),
        "--refs-file", str(refs_file),
        "--max-passes", str(max(1, max_passes)),
        "--report", str(report_path),
    ]
    if dry_run:
        cmd.append("--dry-run")

    proc = subprocess.run(cmd, env=env, text=True)
    if proc.returncode != 0:
        raise RuntimeError(f"rewind-fixer exited with {proc.returncode}")

    report = json.loads(report_path.read_text(encoding="utf-8")) if report_path.is_file() else {}
    report["assembly"] = asm
    report["reference_mode"] = ref_mode
    report_path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    return report

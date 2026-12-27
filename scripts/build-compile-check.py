#!/usr/bin/env python3
"""
Game-agnostic Roslyn compile-readiness checker for mobwind exported C# source.

Generates a self-contained temporary .csproj using the exact rebuilt dependency
DLLs from <out_dir>/assemblies/ (excluding the target assembly itself), runs
`dotnet build` (Roslyn csc) with LangVersion=9.0 and AllowUnsafeBlocks=true,
parses every real CSxxxx compiler error, and writes:
  - <out_dir>/compile-check-report.json
  - <out_dir>/COMPILE-CHECK.md
Optionally enriches <out_dir>/recovery-map.json when --update-map is passed.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
from collections import Counter, defaultdict
from pathlib import Path
from xml.sax.saxutils import escape

ERROR_RE = re.compile(
    r"^(?P<file>.+?)\((?P<line>\d+),(?P<col>\d+)\):\s*error\s+(?P<code>CS\d+):\s*(?P<msg>.+?)(?:\s+\[[^\]]+\])?$"
)
GENERIC_ERR_RE = re.compile(r"\berror\s+(?P<code>CS\d+):\s*(?P<msg>.+?)(?:\s+\[[^\]]+\])?$")

ERROR_HINTS = {
    "CS0122": "Inaccessible member (often IL2CPP inlining a private/internal field or helper from another class). Expose member or fold back to public API.",
    "CS0117": "Member does not exist on target type (often stale/inferred type or missing property/extension).",
    "CS0103": "Name does not exist in current context (missing local, sanitized name mismatch, or unrecovered helper).",
    "CS0246": "Type or namespace not found (missing assembly reference, nested/private type, or compiler-generated name).",
    "CS0234": "Type or namespace does not exist in namespace (missing reference or assembly split).",
    "CS0029": "Implicit type conversion failed (recovered value typed too wide/narrow; add cast or fix local type).",
    "CS0266": "Missing explicit cast between compatible types (common for enum/int or interface/class).",
    "CS1061": "Type has no definition for member (receiver typed as base/object/interface instead of concrete type).",
    "CS0165": "Use of possibly unassigned local variable (common with reconstructed switch/try/finally control flow).",
    "CS0161": "Not all code paths return a value (unreachable tail or reconstructed throw/loop exit).",
    "CS1503": "Argument type mismatch on call (often struct/byref or enum cast mismatch).",
    "CS0128": "Duplicate local variable name in scope (block merging / goto scoping).",
    "CS0136": "Local variable shadows enclosing variable (nested lambda/closure/local scope).",
    "CS0214": "Pointer/fixed operation requires unsafe context or managed reference instead of pointer.",
    "CS0208": "Cannot take address/pointer of managed type (IL2CPP ref/byref emitted as pointer).",
    "CS1540": "Protected member accessed via qualifier of base type.",
    "CS0534": "Does not implement inherited abstract member.",
    "CS0506": "Cannot override inherited member (virtual/override mismatch).",
    "CS0102": "Duplicate type/member definition in same class (sanitized name collision or explicit interface).",
    "CS0111": "Duplicate member with same parameter types (sanitized name or overload collision).",
    "CS0227": "Unsafe code requires /unsafe (already enabled in this check).",
    "CS0050": "Inconsistent accessibility on return type (often a synthetic companion helper exposing a private nested type).",
    "CS0051": "Inconsistent accessibility on parameter type (often a synthetic companion helper exposing a private nested type).",
    "CS0535": "Class does not implement an interface member (missing body, explicit interface mismatch, or a stripped C# 8+ default interface method).",
    "CS0617": "Named attribute argument is not writable in stripped Unity/BCL metadata (common on [CreateAssetMenu] after IL2CPP stripping).",
    "CS1525": "Invalid C# syntax emitted by decompiler (for example '(byte)(ref reference)').",
    "CS1737": "Optional parameters must appear after all required parameters.",
    "CS8078": "Generated expression or nested control flow exceeded Roslyn stack/complexity limit.",
}

STRIPPED_BCL_SHIMS = """// Auto-generated ONLY inside compile-check/ to supply BCL attributes stripped by IL2CPP.
// Never modifies exported game source.
namespace System.Runtime.InteropServices {
    public enum LayoutKind { Sequential = 0, Explicit = 2, Auto = 3 }
    public sealed class StructLayoutAttribute : System.Attribute {
        public StructLayoutAttribute(LayoutKind layoutKind) {}
        public LayoutKind Value { get; }
        public int Pack;
        public int Size;
    }
    public sealed class FieldOffsetAttribute : System.Attribute {
        public FieldOffsetAttribute(int offset) {}
    }
}
namespace System.Runtime.CompilerServices {
    public enum MethodImplOptions {
        Unmanaged = 4, NoInlining = 8, ForwardRef = 16, Synchronized = 32,
        NoOptimization = 64, PreserveSig = 128, AggressiveInlining = 256,
        AggressiveOptimization = 512, InternalCall = 4096
    }
    public sealed class MethodImplAttribute : System.Attribute {
        public MethodImplAttribute(MethodImplOptions methodImplOptions) {}
        public MethodImplAttribute(short value) {}
    }
}
"""


def find_dotnet(explicit: str | None) -> str:
    if explicit:
        return explicit
    repo_root = Path(__file__).resolve().parents[2]
    local = repo_root / "tools" / "dotnet" / ("dotnet.exe" if os.name == "nt" else "dotnet")
    if local.is_file():
        return str(local)
    return "dotnet"


def generate_csproj(
    proj_dir: Path,
    cs_dir: Path,
    asm_dir: Path,
    assembly: str,
    lang_version: str,
    inject_shims: bool = True,
    exclude_files: list[str] | None = None,
    ref_paths: list[Path] | None = None,
) -> Path:
    exclude_files = exclude_files or []
    proj_dir.mkdir(parents=True, exist_ok=True)
    # Remove any old generated obj/bin so build is clean.
    if ref_paths is None:
        target_name = assembly.lower() + ".dll"
        dlls = [d for d in sorted(asm_dir.glob("*.dll")) if d.name.lower() != target_name]
    else:
        dlls = ref_paths
    refs = []
    seen_inc: set[str] = set()
    for dll in dlls:
        stem = dll.stem
        if stem.lower() in seen_inc:
            continue
        seen_inc.add(stem.lower())
        refs.append(
            f'    <Reference Include="{escape(stem)}">\n'
            f'      <HintPath>{escape(str(dll.resolve()))}</HintPath>\n'
            f'      <Private>false</Private>\n'
            f'    </Reference>'
        )
    cs_glob = escape(str((cs_dir / "**" / "*.cs").resolve()))
    shim_item = ""
    if inject_shims:
        shim_path = proj_dir / "StrippedBclShims.cs"
        shim_path.write_text(STRIPPED_BCL_SHIMS, encoding="utf-8")
        shim_item = f'\n    <Compile Include="{escape(str(shim_path.resolve()))}" />'
    removes = "\n".join(
        f'    <Compile Remove="{escape(str((cs_dir / r).resolve()))}" />'
        for r in exclude_files
    )
    if removes:
        removes = "\n" + removes
    # Exclude generated .il/obj/bin if any
    csproj = f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.1</TargetFramework>
    <LangVersion>{escape(lang_version)}</LangVersion>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <Nullable>disable</Nullable>
    <NoStdLib>true</NoStdLib>
    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
    <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
    <NoWarn>CS0162;CS0164;CS0168;CS0169;CS0219;CS0414;CS0649;CS0618;CS0108;CS0114;CS8632</NoWarn>
    <AssemblyName>{escape(assembly)}</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="{cs_glob}" />{removes}{shim_item}
  </ItemGroup>
  <ItemGroup>
{chr(10).join(refs)}
  </ItemGroup>
</Project>
"""
    csproj_path = proj_dir / f"{assembly}.CompileCheck.csproj"
    csproj_path.write_text(csproj, encoding="utf-8")
    return csproj_path


def write_markdown(path: Path, report: dict) -> None:
    s = report["summary"]
    lines = [
        "# Roslyn Compile-Check Report",
        "",
        f"> Target assembly: **`{report['assembly']}`** (`LangVersion={report['lang_version']}`, `AllowUnsafeBlocks=true`, refs=`{report.get('reference_mode', 'stripped-il2cpp')}`)",
        f"> Source dir: `{report['cs_dir']}`",
        "",
        "## Summary",
        "",
        f"- Total `.cs` files: **{s['total_cs_files']}**",
        f"- Files with **0 Roslyn errors**: **{s['clean_files']}** (**{s['clean_file_pct']:.1f}%**)",
        f"- Files with errors: **{s['error_files']}**",
        f"- Total Roslyn errors: **{s['total_errors']}** across **{s['unique_error_codes']}** error codes",
        f"- Build exit code: `{report['exit_code']}`",
        "",
        "## Top Error Codes (Root Causes)",
        "",
        "| Code | Count | Files | Sample Message | Universal Fix Hint |",
        "|---|---:|---:|---|---|",
    ]
    for item in report["error_codes"][:20]:
        msg = item["sample_message"].replace("|", "\\|")[:90]
        hint = item["hint"].replace("|", "\\|")
        lines.append(f"| `{item['code']}` | {item['count']} | {item['file_count']} | {msg} | {hint} |")
    lines.extend([
        "",
        "## Top 25 Files With Most Errors",
        "",
        "| File | Errors | Top Codes |",
        "|---|---:|---|",
    ])
    for item in report["top_error_files"][:25]:
        codes = ", ".join(f"`{k}`({v})" for k, v in item["codes"].items())
        lines.append(f"| `{item['file']}` | {item['errors']} | {codes} |")
    if report.get("pass2_semantic"):
        p2 = report["pass2_semantic"]
        lines.extend([
            "",
            "## Pass 2 — Semantic Binding Check (Syntax Blockers Excluded)",
            "",
            f"- Excluded syntax-blocker files: **{len(p2['excluded_syntax_files'])}**",
            f"- Remaining semantic errors: **{p2['total_errors']}** across **{p2['error_files']}** files (exit `{p2['exit_code']}`)",
            "",
            "| Code | Count | Files | Sample Message | Universal Fix Hint |",
            "|---|---:|---:|---|---|",
        ])
        for item in p2["error_codes"][:20]:
            msg = item["sample_message"].replace("|", "\\|")[:90]
            hint = item["hint"].replace("|", "\\|")
            lines.append(f"| `{item['code']}` | {item['count']} | {item['file_count']} | {msg} | {hint} |")
    lines.append("")
    path.write_text("\n".join(lines), encoding="utf-8")


def find_unity_rsp(unity_project: Path, assembly: str) -> tuple[Path, Path]:
    """Locate Bee .rsp and matching Unity Editor Roslyn csc.dll for a Unity project."""
    dag_root = unity_project / "Library" / "Bee" / "artifacts"
    matches = sorted(dag_root.glob(f"*.dag/{assembly}.rsp"))
    if not matches:
        raise SystemExit(f"no Bee rsp found for '{assembly}' under {dag_root}")
    rsp = matches[0]
    # Infer Unity Editor root from the first Program Files reference inside the rsp.
    text = rsp.read_text(encoding="utf-8", errors="replace")
    m = re.search(r'-r:"([^"]*?Editor/Data/)', text)
    if not m:
        raise SystemExit(f"could not infer Unity Editor Data dir from {rsp}")
    data_dir = Path(m.group(1))
    cscs = sorted(data_dir.glob("DotNetSdk/sdk/*/Roslyn/bincore/csc.dll"))
    if not cscs:
        raise SystemExit(f"could not find Roslyn csc.dll under {data_dir}")
    return rsp, cscs[0]


def run_unity_csc(
    proj_dir: Path,
    unity_project: Path,
    cs_dir: Path,
    assembly: str,
    dotnet: str,
    timeout: int,
    exclude_files: list[str] | None = None,
    tag: str = "unity",
) -> tuple[int, str, Path]:
    """Compile cs_dir against the EXACT references/defines of a real Unity project via Bee .rsp."""
    exclude_set = {x.replace("\\", "/").lower() for x in (exclude_files or [])}
    orig_rsp, csc_dll = find_unity_rsp(unity_project, assembly)
    # Infer Unity's bundled dotnet.exe next to DotNetSdk.
    unity_dotnet = csc_dll.parents[3] / ("dotnet.exe" if os.name == "nt" else "dotnet")
    runner = str(unity_dotnet) if unity_dotnet.is_file() else dotnet

    lines = []
    for raw in orig_rsp.read_text(encoding="utf-8", errors="replace").splitlines():
        s = raw.strip()
        # Drop Unity's original source file entries and output paths.
        if s.startswith('"Assets/') or s.startswith('"Packages/'):
            continue
        if s.startswith("-out:") or s.startswith("-refout:"):
            continue
        lines.append(raw)

    proj_dir.mkdir(parents=True, exist_ok=True)
    out_dll = proj_dir / f"{assembly}.unity-check.dll"
    lines.insert(0, f'-out:"{out_dll.resolve().as_posix()}"')
    for cs in sorted(cs_dir.rglob("*.cs")):
        rel = cs.relative_to(cs_dir).as_posix()
        if rel.lower() in exclude_set:
            continue
        lines.append(f'"{cs.resolve().as_posix()}"')

    rsp_path = proj_dir / f"{assembly}.{tag}.rsp"
    rsp_path.write_text("\n".join(lines) + "\n", encoding="utf-8")

    proc = subprocess.run(
        [runner, "exec", str(csc_dll), "/nostdlib", "/noconfig", f"@{rsp_path}"],
        cwd=str(unity_project),
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        errors="replace",
        timeout=timeout,
    )
    raw_log = proj_dir / f"roslyn-{tag}.log"
    raw_log.write_text(proc.stdout, encoding="utf-8")
    return proc.returncode, proc.stdout, raw_log


def main() -> int:
    ap = argparse.ArgumentParser(description="Compile-check mobwind exported C# source with Roslyn")
    ap.add_argument("out_dir", help="mobwind output directory containing assemblies/ and src/")
    ap.add_argument("--assembly", required=True, help="Assembly name (folder under src/ and DLL under assemblies/)")
    ap.add_argument("--lang-version", default="9.0", help="C# LangVersion (default: 9.0)")
    ap.add_argument("--dotnet", help="Path to dotnet executable")
    ap.add_argument("--dotnet-home", help="Optional DOTNET_CLI_HOME override")
    ap.add_argument("--unity-project", help="Compile against a real Unity project's netstandard2.1 + UPM refs via Bee .rsp (catches real-Unity incompatibilities)")
    ap.add_argument("--unity-editor", default="none", help="Reference profile mode: 'none' (stripped DLLs), 'auto' (detect installed Unity Editor), or Unity Editor root path")
    ap.add_argument("--src-dir", help="Override source directory (default: <out_dir>/src/<assembly>)")
    ap.add_argument("--no-shims", action="store_true", help="Do not inject stripped BCL attribute shims")
    ap.add_argument("--two-pass", action="store_true", help="If syntax/parse errors stop Roslyn early, automatically re-run excluding those files to reveal binding/semantic errors")
    ap.add_argument("--update-map", action="store_true", help="Attach Roslyn error stats to recovery-map.json")
    ap.add_argument("--timeout", type=int, default=300, help="Build timeout in seconds")
    args = ap.parse_args()

    out_dir = Path(args.out_dir)
    cs_dir = Path(args.src_dir) if args.src_dir else (out_dir / "src" / args.assembly)
    asm_dir = out_dir / "assemblies"
    if not cs_dir.is_dir():
        raise SystemExit(f"missing source dir: {cs_dir}")
    if not args.unity_project and not asm_dir.is_dir():
        raise SystemExit(f"missing assemblies dir: {asm_dir}")

    proj_dir = out_dir / ("compile-check-unity" if args.unity_project else "compile-check")
    dotnet = find_dotnet(args.dotnet)

    env = os.environ.copy()
    if args.dotnet_home:
        env["DOTNET_CLI_HOME"] = args.dotnet_home
    else:
        local_home = Path(__file__).resolve().parents[2] / "tools" / "dotnet-home"
        if local_home.is_dir():
            env["DOTNET_CLI_HOME"] = str(local_home)

    # Resolve optional real Unity Editor reference profile (replaces stripped BCL + UnityEngine DLLs).
    resolved_refs: list[Path] | None = None
    inject_shims = not args.no_shims
    reference_mode = "unity-project" if args.unity_project else "stripped-il2cpp"
    if not args.unity_project and (args.unity_editor or "none").lower() != "none":
        import sys as _sys
        _repo = Path(__file__).resolve().parent.parent
        if str(_repo) not in _sys.path:
            _sys.path.insert(0, str(_repo))
        from mobwind_kit.unity_refs import discover_unity_editor, resolve_compile_references

        prof = discover_unity_editor(args.unity_editor)
        if prof is not None:
            resolved_refs, auto_shims, reference_mode = resolve_compile_references(asm_dir, args.assembly, prof)
            inject_shims = auto_shims and not args.no_shims
        else:
            print(f"note: no installed Unity Editor found for --unity-editor={args.unity_editor}; falling back to stripped DLLs")

    def run_pass(exclude_files: list[str], tag: str) -> tuple[int, str, Path]:
        if args.unity_project:
            return run_unity_csc(
                proj_dir, Path(args.unity_project), cs_dir, args.assembly,
                dotnet, args.timeout, exclude_files=exclude_files, tag=tag,
            )
        csproj = generate_csproj(
            proj_dir, cs_dir, asm_dir, args.assembly, args.lang_version,
            inject_shims=inject_shims, exclude_files=exclude_files, ref_paths=resolved_refs,
        )
        subprocess.run(
            [dotnet, "restore", str(csproj), "--source", str(proj_dir)],
            env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=120,
        )
        proc = subprocess.run(
            [dotnet, "build", str(csproj), "--no-restore", "-v", "minimal", "/clp:NoSummary", "/p:ErrorLog=" + str(proj_dir / f"roslyn-{tag}.sarif")],
            env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace", timeout=args.timeout,
        )
        raw_log = proj_dir / f"roslyn-{tag}.log"
        raw_log.write_text(proc.stdout, encoding="utf-8")
        return proc.returncode, proc.stdout, raw_log

    exit_code, stdout, raw_log = run_pass([], "pass1")
    pass2_info = None
    parse_blocker_codes = {"CS1525", "CS1002", "CS1003", "CS1026", "CS1513", "CS1519", "CS8078", "CS0619"}

    def parse_output(text: str):
        code_counts: Counter[str] = Counter()
        code_files: dict[str, set[str]] = defaultdict(set)
        code_sample: dict[str, str] = {}
        file_errors: dict[str, Counter[str]] = defaultdict(Counter)
        seen_errors: set[tuple[str, int, int, str]] = set()
        for line in text.splitlines():
            m = ERROR_RE.match(line.strip())
            if m:
                fraw = m.group("file").strip()
                lineno, col, code, msg = int(m.group("line")), int(m.group("col")), m.group("code"), m.group("msg").strip()
                try:
                    rel = str(Path(fraw).resolve().relative_to(cs_dir.resolve())).replace("\\", "/")
                except ValueError:
                    rel = fraw.replace("\\", "/")
                key = (rel, lineno, col, code)
                if key in seen_errors:
                    continue
                seen_errors.add(key)
                code_counts[code] += 1
                code_files[code].add(rel)
                code_sample.setdefault(code, msg)
                file_errors[rel][code] += 1
            else:
                gm = GENERIC_ERR_RE.search(line)
                if gm and not line.strip().startswith("Build "):
                    code = gm.group("code")
                    msg = gm.group("msg").strip()
                    code_counts[code] += 1
                    code_sample.setdefault(code, msg)
        return code_counts, code_files, code_sample, file_errors

    cs_files = list(cs_dir.rglob("*.cs"))
    code_counts, code_files, code_sample, file_errors = parse_output(stdout)
    syntax_blockers = sorted({
        f for code in parse_blocker_codes for f in code_files.get(code, ())
    })

    if args.two_pass and syntax_blockers:
        p2_exit, p2_out, p2_log = run_pass(syntax_blockers, "pass2-semantic")
        p2_codes, p2_cfiles, p2_sample, p2_ferr = parse_output(p2_out)
        pass2_info = {
            "excluded_syntax_files": syntax_blockers,
            "exit_code": p2_exit,
            "raw_log": str(p2_log),
            "error_files": len(p2_ferr),
            "total_errors": sum(p2_codes.values()),
            "error_codes": [
                {
                    "code": c,
                    "count": n,
                    "file_count": len(p2_cfiles[c]),
                    "sample_message": p2_sample.get(c, ""),
                    "hint": ERROR_HINTS.get(c, "Inspect Roslyn error message in roslyn-pass2-semantic.log."),
                }
                for c, n in p2_codes.most_common()
            ],
            "top_error_files": [
                {"file": f, "errors": sum(c.values()), "codes": dict(c.most_common(4))}
                for f, c in sorted(p2_ferr.items(), key=lambda kv: -sum(kv[1].values()))
            ][:100],
        }

    total_errors = sum(code_counts.values())
    error_files = len(file_errors)
    clean_files = max(0, len(cs_files) - error_files)

    error_codes = [
        {
            "code": code,
            "count": count,
            "file_count": len(code_files[code]),
            "sample_message": code_sample.get(code, ""),
            "hint": ERROR_HINTS.get(code, "Inspect Roslyn error message in roslyn-pass1.log."),
        }
        for code, count in code_counts.most_common()
    ]
    top_error_files = [
        {
            "file": f,
            "errors": sum(c.values()),
            "codes": dict(c.most_common(4)),
        }
        for f, c in sorted(file_errors.items(), key=lambda kv: -sum(kv[1].values()))
    ]

    report = {
        "schema_version": 2,
        "assembly": args.assembly,
        "cs_dir": str(cs_dir),
        "lang_version": args.lang_version,
        "reference_mode": reference_mode,
        "shims_injected": inject_shims,
        "exit_code": exit_code,
        "raw_log": str(raw_log),
        "summary": {
            "total_cs_files": len(cs_files),
            "clean_files": clean_files,
            "clean_file_pct": (clean_files * 100.0 / len(cs_files)) if cs_files else 0.0,
            "error_files": error_files,
            "total_errors": total_errors,
            "unique_error_codes": len(code_counts),
            "syntax_blocker_files": len(syntax_blockers),
        },
        "error_codes": error_codes,
        "top_error_files": top_error_files[:100],
        "pass2_semantic": pass2_info,
    }

    json_path = out_dir / ("compile-check-unity-report.json" if args.unity_project else "compile-check-report.json")
    md_path = out_dir / ("COMPILE-CHECK-UNITY.md" if args.unity_project else "COMPILE-CHECK.md")
    json_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
    write_markdown(md_path, report)

    if args.update_map and (out_dir / "recovery-map.json").is_file():
        rmap_path = out_dir / "recovery-map.json"
        rmap = json.loads(rmap_path.read_text(encoding="utf-8"))
        prefix = args.assembly + "/"
        by_rel = {f["file"]: f for f in top_error_files}
        for m in rmap.get("methods", []):
            sf = (m.get("source_file") or "").replace("\\", "/")
            if sf.startswith(prefix):
                sf = sf[len(prefix):]
            hit = by_rel.get(sf)
            m["roslyn_file_errors"] = hit["errors"] if hit else 0
            m["roslyn_top_codes"] = list(hit["codes"].keys()) if hit else []
        rmap["roslyn_summary"] = report["summary"]
        rmap_path.write_text(json.dumps(rmap, indent=2), encoding="utf-8")
        print(f"updated {rmap_path} with Roslyn stats")

    print(
        f"compile-check {args.assembly}: {clean_files}/{len(cs_files)} files clean "
        f"({report['summary']['clean_file_pct']:.1f}%), {total_errors} errors across {len(code_counts)} codes (exit={exit_code})"
    )
    if pass2_info:
        print(
            f"  pass2 semantic (excl {len(syntax_blockers)} syntax-blocker files): "
            f"{pass2_info['total_errors']} errors across {pass2_info['error_files']} files"
        )
    print(f"wrote {json_path}")
    print(f"wrote {md_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

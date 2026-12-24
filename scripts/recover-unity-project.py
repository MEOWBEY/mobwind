#!/usr/bin/env python3
"""
Unified orchestration script for mobwind Unity IL2CPP recovery workspaces.

Chains, in one reproducible command, for any authorized, unencrypted Unity IL2CPP
APK / XAPK / APKS / AAB / folder:
  1. Metadata readability preflight (standard 0xFAB11BAF magic; never bypasses DRM).
  2. mobwind decompile (--csharp 9 --sanitize-names) -> assemblies/ & src/.
     Rebuilt assemblies/ are kept strictly for offline inspection and Roslyn checks;
     never copy UnityEngine/BCL DLLs from assemblies/ into a Unity project.
  3. Optional external AssetRipper export into <out>/unity-assets/ (or reuse an
     existing --assetripper-export directory); gracefully skipped if unavailable.
  4. Offline diagnostics: build-gap-bundle.py, build-recovery-map.py,
     build-compile-check.py --two-pass --update-map, export-p0-briefs.py,
     and build-unity-guide.py (with AssetRipper scene/prefab script cross-reference).
  5. Optional --emit-asmdef: emits Unity .asmdef files under <out>/asmdef/ with exact
     assembly references read from the rebuilt DLL metadata and allowUnsafeCode=true.
"""

from __future__ import annotations

import argparse
import io
import json
import os
import shutil
import struct
import subprocess
import sys
import zipfile
from pathlib import Path

UNITY_RUNTIME_PREFIXES = (
    "UnityEngine",
    "UnityEditor",
    "Unity.",
    "System",
    "mscorlib",
    "netstandard",
    "Mono.",
)

IL2CPP_METADATA_MAGIC = 0xFAB11BAF


def repo_root() -> Path:
    return Path(__file__).resolve().parent.parent


def find_rewind_dll(explicit: str | None) -> Path:
    if explicit:
        p = Path(explicit)
        if not p.is_file():
            raise SystemExit(f"rewind.dll not found: {p}")
        return p
    candidate = repo_root() / "src" / "Rewind.Cli" / "bin" / "Release" / "net10.0" / "rewind.dll"
    if candidate.is_file():
        return candidate
    raise SystemExit(
        f"rewind.dll not found at {candidate}; build first with `dotnet build Rewind.slnx -c Release` or pass --rewind-dll."
    )


def find_dotnet(explicit: str | None) -> str:
    if explicit:
        return explicit
    return shutil.which("dotnet") or "dotnet"


def check_metadata_readable(input_path: Path) -> str:
    """Fail cleanly on encrypted/non-standard metadata without attempting any bypass."""
    if input_path.is_dir():
        candidates = list(input_path.rglob("global-metadata.dat"))
        if not candidates:
            return "metadata check skipped (no global-metadata.dat found in folder)"
        header = candidates[0].read_bytes()[:8]
    elif input_path.suffix.lower() in (".apk", ".xapk", ".apks", ".aab", ".zip"):
        header = b""
        with zipfile.ZipFile(input_path) as z:
            for name in z.namelist():
                if name.endswith("global-metadata.dat"):
                    header = z.read(name)[:8]
                    break
            if not header:
                for name in z.namelist():
                    if not name.lower().endswith(".apk"):
                        continue
                    with zipfile.ZipFile(io.BytesIO(z.read(name))) as nz:
                        meta = [n for n in nz.namelist() if n.endswith("global-metadata.dat")]
                        if meta:
                            header = nz.read(meta[0])[:8]
                            break
        if not header:
            return "metadata check skipped (no global-metadata.dat found inside archive)"
    else:
        return "metadata check skipped (raw binary input)"

    if len(header) < 8:
        raise SystemExit("error: global-metadata.dat is truncated or unreadable")
    magic, version = struct.unpack("<II", header)
    if magic != IL2CPP_METADATA_MAGIC:
        raise SystemExit(
            f"error: non-standard or encrypted metadata header (magic=0x{magic:08X}); "
            "mobwind only supports standard, unencrypted IL2CPP builds."
        )
    return f"standard IL2CPP metadata v{version} (magic=0x{magic:08X})"


def run_step(label: str, cmd: list[str], env: dict[str, str] | None = None, allow_fail: bool = False) -> int:
    print(f"==> {label}", flush=True)
    proc = subprocess.run(cmd, env=env)
    if proc.returncode != 0 and not allow_fail:
        raise SystemExit(f"step failed ({label}): exit={proc.returncode}")
    return proc.returncode


def read_assembly_refs_via_powershell_or_python(dll_path: Path) -> list[str]:
    """Read managed AssemblyRef names directly from ECMA-335 PE/CLI metadata (pure Python)."""
    data = dll_path.read_bytes()
    if len(data) < 0x100 or data[:2] != b"MZ":
        return []
    pe_off = struct.unpack_from("<I", data, 0x3C)[0]
    if pe_off + 24 > len(data) or data[pe_off : pe_off + 4] != b"PE\x00\x00":
        return []
    num_sections = struct.unpack_from("<H", data, pe_off + 6)[0]
    opt_size = struct.unpack_from("<H", data, pe_off + 20)[0]
    opt_off = pe_off + 24
    opt_magic = struct.unpack_from("<H", data, opt_off)[0]
    dd_off = opt_off + (96 if opt_magic == 0x10B else 112)
    clr_rva, clr_size = struct.unpack_from("<II", data, dd_off + 14 * 8)
    if clr_rva == 0 or clr_size < 16:
        return []

    sec_off = opt_off + opt_size
    sections: list[tuple[int, int, int]] = []
    for i in range(num_sections):
        off = sec_off + i * 40
        vsize, vaddr, rsize, rptr = struct.unpack_from("<IIII", data, off + 8)
        sections.append((vaddr, max(vsize, rsize), rptr))

    def rva_to_off(rva: int) -> int | None:
        for vaddr, span, rptr in sections:
            if vaddr <= rva < vaddr + span:
                return rptr + (rva - vaddr)
        return None

    clr_off = rva_to_off(clr_rva)
    if clr_off is None:
        return []
    meta_rva, _ = struct.unpack_from("<II", data, clr_off + 8)
    meta_off = rva_to_off(meta_rva)
    if meta_off is None or data[meta_off : meta_off + 4] != b"BSJB":
        return []

    ver_len = struct.unpack_from("<I", data, meta_off + 12)[0]
    stream_hdr = meta_off + 16 + ver_len
    streams_count = struct.unpack_from("<H", data, stream_hdr + 2)[0]
    pos = stream_hdr + 4
    stream_map: dict[str, tuple[int, int]] = {}
    for _ in range(streams_count):
        s_off, s_size = struct.unpack_from("<II", data, pos)
        pos += 8
        end = data.index(b"\x00", pos)
        s_name = data[pos:end].decode("ascii", errors="ignore")
        pos = (end + 4) & ~3
        stream_map[s_name] = (meta_off + s_off, s_size)

    if "#~" not in stream_map or "#Strings" not in stream_map:
        return []
    tilde_off, _ = stream_map["#~"]
    str_off, str_size = stream_map["#Strings"]

    heap_sizes = data[tilde_off + 6]
    valid_mask = struct.unpack_from("<Q", data, tilde_off + 8)[0]
    tpos = tilde_off + 24

    row_counts: dict[int, int] = {}
    for tid in range(64):
        if (valid_mask >> tid) & 1:
            row_counts[tid] = struct.unpack_from("<I", data, tpos)[0]
            tpos += 4

    if 0x23 not in row_counts:  # AssemblyRef table
        return []

    str_idx = 4 if (heap_sizes & 1) else 2
    guid_idx = 4 if (heap_sizes & 2) else 2
    blob_idx = 4 if (heap_sizes & 4) else 2

    def coded_idx_size(tables: tuple[int, ...], tag_bits: int) -> int:
        max_rows = max((row_counts.get(t, 0) for t in tables), default=0)
        return 4 if max_rows >= (1 << (16 - tag_bits)) else 2

    def simple_idx(tid: int) -> int:
        return 4 if row_counts.get(tid, 0) >= 65536 else 2

    resolution_scope_sz = coded_idx_size((0x00, 0x1A, 0x23, 0x01), 2)
    typedef_or_ref_sz = coded_idx_size((0x02, 0x01, 0x1B), 2)
    has_constant_sz = coded_idx_size((0x04, 0x08, 0x17), 2)
    has_custom_attr_sz = coded_idx_size(
        (0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E, 0x17, 0x14, 0x11, 0x1A, 0x1B, 0x20, 0x23, 0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B),
        5,
    )
    has_field_marshal_sz = coded_idx_size((0x04, 0x08), 1)
    has_decl_sec_sz = coded_idx_size((0x02, 0x06, 0x20), 2)
    member_ref_parent_sz = coded_idx_size((0x02, 0x01, 0x1A, 0x06, 0x1B), 3)
    has_semantics_sz = coded_idx_size((0x14, 0x17), 1)
    method_def_or_ref_sz = coded_idx_size((0x06, 0x0A), 1)
    member_forwarded_sz = coded_idx_size((0x04, 0x06), 1)
    implementation_sz = coded_idx_size((0x26, 0x23, 0x27), 2)
    custom_attr_type_sz = coded_idx_size((0x06, 0x0A), 3)
    type_or_method_def_sz = coded_idx_size((0x02, 0x06), 1)

    row_sizes = {
        0x00: 2 + str_idx + 3 * guid_idx,
        0x01: resolution_scope_sz + 2 * str_idx,
        0x02: 4 + 2 * str_idx + typedef_or_ref_sz + simple_idx(0x04) + simple_idx(0x06),
        0x04: 2 + str_idx + blob_idx,
        0x06: 4 + 2 + 2 + str_idx + blob_idx + simple_idx(0x08),
        0x08: 2 + 2 + str_idx,
        0x09: simple_idx(0x02) + typedef_or_ref_sz,
        0x0A: member_ref_parent_sz + str_idx + blob_idx,
        0x0B: 2 + has_constant_sz + blob_idx,
        0x0C: has_custom_attr_sz + custom_attr_type_sz + blob_idx,
        0x0D: has_field_marshal_sz + blob_idx,
        0x0E: 2 + has_decl_sec_sz + blob_idx,
        0x0F: 2 + 4 + simple_idx(0x02),
        0x10: 4 + simple_idx(0x04),
        0x11: blob_idx,
        0x12: simple_idx(0x02) + simple_idx(0x14),
        0x14: 2 + str_idx + typedef_or_ref_sz,
        0x15: simple_idx(0x02) + simple_idx(0x17),
        0x17: 2 + str_idx + blob_idx,
        0x18: 2 + simple_idx(0x06) + has_semantics_sz,
        0x19: simple_idx(0x02) + 2 * method_def_or_ref_sz,
        0x1A: str_idx,
        0x1B: blob_idx,
        0x1C: 2 + member_forwarded_sz + str_idx + simple_idx(0x1A),
        0x1D: 4 + simple_idx(0x04),
        0x20: 4 + 8 + 4 + blob_idx + 2 * str_idx,
        0x23: 8 + 4 + blob_idx + 2 * str_idx + blob_idx,
    }

    for tid in range(0x23):
        if tid in row_counts:
            tpos += row_counts[tid] * row_sizes[tid]

    ref_row_sz = row_sizes[0x23]
    refs: list[str] = []
    for i in range(row_counts[0x23]):
        roff = tpos + i * ref_row_sz + 8 + 4 + blob_idx
        n_idx = struct.unpack_from("<I" if str_idx == 4 else "<H", data, roff)[0]
        if n_idx >= str_size:
            continue
        start = str_off + n_idx
        end = data.index(b"\x00", start)
        name = data[start:end].decode("utf-8", errors="ignore")
        if name and name not in ("mscorlib", "netstandard", "System.Private.CoreLib"):
            refs.append(name)
    return sorted(set(refs))


def emit_asmdefs(out_dir: Path, assemblies: list[str]) -> list[Path]:
    asm_dir = out_dir / "assemblies"
    asmdef_dir = out_dir / "asmdef"
    asmdef_dir.mkdir(parents=True, exist_ok=True)
    written: list[Path] = []
    for name in assemblies:
        dll = asm_dir / f"{name}.dll"
        refs: list[str] = []
        if dll.is_file():
            refs = [
                r for r in read_assembly_refs_via_powershell_or_python(dll)
                if not any(r == p or r.startswith(p + ".") or (p.endswith(".") and r.startswith(p)) for p in UNITY_RUNTIME_PREFIXES)
                or r.startswith("Unity.")
                or r in ("UnityEngine.UI",)
            ]
        # Exclude exact self-ref, synthetic IL2CPP __Generated, and duplicate names.
        refs = [r for r in refs if r != name and r != "__Generated"]
        payload = {
            "name": name,
            "rootNamespace": "",
            "references": refs,
            "includePlatforms": [],
            "excludePlatforms": [],
            "allowUnsafeCode": True,
            "overrideReferences": False,
            "precompiledReferences": [],
            "autoReferenced": True,
            "defineConstraints": [],
            "versionDefines": [],
            "noEngineReferences": False,
        }
        dest = asmdef_dir / f"{name}.asmdef"
        dest.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
        written.append(dest)
    print(f"wrote {len(written)} .asmdef file(s) to {asmdef_dir}")
    return written


def find_assetripper(explicit: str | None) -> str | None:
    if explicit:
        p = Path(explicit)
        if p.is_file():
            return str(p)
        print(f"note: --assetripper not found at {p}; skipping asset export.")
        return None
    found = shutil.which("AssetRipper") or shutil.which("AssetRipper.GUI.Free")
    return found


def run_assetripper_export(exe: str, input_path: Path, export_dir: Path) -> bool:
    export_dir.mkdir(parents=True, exist_ok=True)
    print(f"==> AssetRipper export ({exe}) -> {export_dir}", flush=True)
    proc = subprocess.run([exe, str(input_path), "-o", str(export_dir)])
    if proc.returncode != 0:
        print(
            f"note: AssetRipper exited with code {proc.returncode}; continuing without asset cross-reference. "
            "(Pass --assetripper-export <dir> to reuse an existing AssetRipper ExportedProject.)",
            flush=True,
        )
        return False
    return True


def main() -> int:
    ap = argparse.ArgumentParser(
        description="Orchestrate mobwind decompile, optional AssetRipper export, offline diagnostics, and Unity import guide."
    )
    ap.add_argument("--input", required=True, help="Authorized, unencrypted Unity IL2CPP APK/XAPK/folder")
    ap.add_argument("--out", required=True, help="Output workspace directory")
    ap.add_argument("--assembly", action="append", default=[], help="Game-owned assembly to recover (repeatable)")
    ap.add_argument("--csharp", default="9", help="Target C# language version for Unity source (default: 9)")
    ap.add_argument("--unity-version", default="", help="Optional Unity version label for UNITY-IMPORT-GUIDE.md")
    ap.add_argument("--threads", type=int, default=0, help="Optional worker thread count for rewind decompile")
    ap.add_argument("--rewind-dll", help="Explicit path to rewind.dll")
    ap.add_argument("--dotnet", help="Explicit path to dotnet executable")
    ap.add_argument("--dotnet-home", help="Optional DOTNET_CLI_HOME override")
    ap.add_argument("--assetripper", help="Optional path to external AssetRipper CLI executable")
    ap.add_argument("--assetripper-export", help="Reuse an existing AssetRipper export folder (e.g. .../ExportedProject)")
    ap.add_argument("--emit-asmdef", action="store_true", help="Generate Unity .asmdef files with allowUnsafeCode=true")
    ap.add_argument("--so", help="Optional path to ARM64 libil2cpp.so for disassembly slices in build-gap-bundle.py")
    ap.add_argument("--skip-decompile", action="store_true", help="Skip rewind decompile and only regenerate reports/guides")
    ap.add_argument("--skip-compile-check", action="store_true", help="Skip offline two-pass Roslyn compile check")
    args = ap.parse_args()

    input_path = Path(args.input)
    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)
    scripts_dir = repo_root() / "scripts"
    py = sys.executable

    env = os.environ.copy()
    if args.dotnet_home:
        env["DOTNET_CLI_HOME"] = args.dotnet_home

    if not args.skip_decompile:
        meta_info = check_metadata_readable(input_path)
        print(f"preflight: {meta_info}")
        rewind_dll = find_rewind_dll(args.rewind_dll)
        dotnet = find_dotnet(args.dotnet)
        cmd = [dotnet, str(rewind_dll), "decompile", str(input_path), "--csharp", args.csharp, "--sanitize-names", "-o", str(out_dir)]
        for asm in args.assembly:
            cmd.extend(["--assembly", asm])
        if args.threads > 0:
            cmd.extend(["--threads", str(args.threads)])
        run_step("mobwind decompile", cmd, env=env)

    # Determine selected assemblies from args or exported src/ subfolders.
    assemblies = list(args.assembly)
    src_dir = out_dir / "src"
    if not assemblies and src_dir.is_dir():
        assemblies = sorted(d.name for d in src_dir.iterdir() if d.is_dir())
    primary = assemblies[0] if assemblies else None

    # AssetRipper export (reuse existing or invoke optional external CLI).
    assetripper_export: Path | None = None
    if args.assetripper_export:
        cand = Path(args.assetripper_export)
        if cand.is_dir():
            assetripper_export = cand
            print(f"assets:   reusing existing AssetRipper export at {cand}")
        else:
            print(f"note:     --assetripper-export folder not found: {cand}; skipping asset cross-reference.")
    elif args.assetripper or shutil.which("AssetRipper"):
        exe = find_assetripper(args.assetripper)
        if exe:
            dest = out_dir / "unity-assets"
            if run_assetripper_export(exe, input_path, dest):
                assetripper_export = dest / "ExportedProject" if (dest / "ExportedProject").is_dir() else dest
    else:
        print("assets:   AssetRipper not provided/found on PATH; skipping scene/prefab export.")

    # Resolve optional ARM64 libil2cpp.so for disassembly slices in build-gap-bundle.py.
    so_path: Path | None = None
    if args.so:
        cand_so = Path(args.so)
        if cand_so.is_file():
            so_path = cand_so
        else:
            print(f"note:     --so not found: {cand_so}; continuing without disassembly slices.")
    elif input_path.is_dir():
        hits = sorted(input_path.rglob("libil2cpp.so"))
        arm64_hits = [h for h in hits if "arm64-v8a" in h.parts]
        if arm64_hits:
            so_path = arm64_hits[0]
        elif hits:
            so_path = hits[0]

    # Offline diagnostic pipeline.
    if (out_dir / "recovery-evidence.jsonl").is_file():
        gb_cmd = [py, str(scripts_dir / "build-gap-bundle.py"), str(out_dir)]
        if so_path:
            gb_cmd.extend(["--so", str(so_path)])
        run_step("build-gap-bundle.py", gb_cmd, env=env)
        run_step("build-recovery-map.py", [py, str(scripts_dir / "build-recovery-map.py"), str(out_dir)], env=env)

    if primary and not args.skip_compile_check:
        cc_cmd = [
            py, str(scripts_dir / "build-compile-check.py"), str(out_dir),
            "--assembly", primary, "--lang-version", f"{args.csharp}.0", "--two-pass",
        ]
        if (out_dir / "recovery-map.json").is_file():
            cc_cmd.append("--update-map")
        if args.dotnet:
            cc_cmd.extend(["--dotnet", args.dotnet])
        if args.dotnet_home:
            cc_cmd.extend(["--dotnet-home", args.dotnet_home])
        run_step("build-compile-check.py", cc_cmd, env=env, allow_fail=True)

    guide_cmd = [py, str(scripts_dir / "build-unity-guide.py"), str(out_dir)]
    if primary:
        guide_cmd.extend(["--assembly", primary])
    if args.unity_version:
        guide_cmd.extend(["--unity-version", args.unity_version])
    if assetripper_export:
        guide_cmd.extend(["--assetripper-export", str(assetripper_export)])
    run_step("build-unity-guide.py", guide_cmd, env=env)

    if (out_dir / "recovery-map.json").is_file() and (out_dir / "gap-bundle.json").is_file():
        p0_cmd = [py, str(scripts_dir / "export-p0-briefs.py"), str(out_dir)]
        if src_dir.is_dir():
            p0_cmd.extend(["--cs-dir", str(src_dir)])
        run_step("export-p0-briefs.py", p0_cmd, env=env)

    if args.emit_asmdef and assemblies:
        emit_asmdefs(out_dir, assemblies)

    print(f"done:     unified Unity recovery workspace ready at {out_dir}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

#!/usr/bin/env python3
"""
Fast standalone Unity IL2CPP global-metadata.dat prober for mobwind.

Supports:
  - Metadata v24-v31 (classic (offset, size) header pairs)
  - Metadata v39 (Unity 6+ section descriptor triples: offset, size, count)

Outputs a concise human summary or machine-readable --json report in <1s
with zero external dependencies (stdlib only).

Usage:
  python scripts/probe-metadata.py --metadata path/to/global-metadata.dat
  python scripts/probe-metadata.py --metadata path/to/global-metadata.dat --json --filter Assembly-CSharp
"""

from __future__ import annotations

import argparse
import json
import pathlib
import struct
import sys

METADATA_SANITY = 0xFAB11BAF

# Header table order in Il2CppGlobalMetadataHeader (v24-v39)
HEADER_TABLES = [
    ("stringLiteral", 8),
    ("stringLiteralData", 1),
    ("string", 1),
    ("events", 24),
    ("properties", 20),
    ("methods", 32),
    ("parameterDefaultValues", 12),
    ("fieldDefaultValues", 12),
    ("fieldAndParameterDefaultValueData", 1),
    ("fieldMarshaledSizes", 12),
    ("parameters", 12),
    ("fields", 12),
    ("genericParameters", 16),
    ("genericParameterConstraints", 4),
    ("genericContainers", 16),
    ("nestedTypes", 4),
    ("interfaces", 4),
    ("vtableMethods", 4),
    ("interfaceOffsets", 8),
    ("typeDefinitions", None),
    ("images", 40),
    ("assemblies", None),
    ("fieldRefs", 8),
    ("referencedAssemblies", 4),
    ("attributeData", 1),
    ("attributeDataRange", 8),
    ("unresolvedVirtualCallParameterTypes", 4),
    ("unresolvedVirtualCallParameterRanges", 8),
    ("windowsRuntimeTypeNames", 8),
    ("windowsRuntimeStrings", 1),
    ("exportedTypeDefinitions", 4),
]


def _cstr(data: bytes, string_off: int, rel: int) -> str:
    if rel < 0:
        return ""
    start = string_off + rel
    if start >= len(data):
        return ""
    end = data.find(b"\x00", start)
    if end == -1:
        end = len(data)
    return data[start:end].decode("utf-8", errors="replace")


def parse_header(data: bytes) -> tuple[int, dict[str, tuple[int, int, int]]]:
    if len(data) < 256:
        raise ValueError(f"Metadata file too small ({len(data)} bytes)")
    sanity, version = struct.unpack_from("<II", data, 0)
    if sanity != METADATA_SANITY:
        raise ValueError(f"Invalid metadata sanity 0x{sanity:08X} (expected 0x{METADATA_SANITY:08X})")

    tables: dict[str, tuple[int, int, int]] = {}
    pos = 8
    if version >= 39:
        # Unity 6 v39 header uses (offset, size, count) or (offset, count) depending on section;
        # probe the exact 12-byte (offset, size, count) stride first and fall back gracefully.
        v39_stride_ok = (len(HEADER_TABLES) * 12 + 8) <= len(data)
        if v39_stride_ok:
            s_off, s_size, s_cnt = struct.unpack_from("<III", data, pos)
            if s_off + s_size <= len(data) and s_cnt <= s_size:
                for name, elem_sz in HEADER_TABLES:
                    if pos + 12 > len(data):
                        break
                    off, size, count = struct.unpack_from("<III", data, pos)
                    pos += 12
                    if count == 0 and elem_sz and elem_sz > 0 and size > 0:
                        count = size // elem_sz
                    tables[name] = (off, size, count)
                return version, tables
        raise ValueError(f"Unsupported or encrypted v{version} header layout")

    # Classic v24-v31 header: (offset, size) pairs
    for name, elem_sz in HEADER_TABLES:
        if pos + 8 > len(data):
            break
        off, size = struct.unpack_from("<II", data, pos)
        pos += 8
        count = (size // elem_sz) if (elem_sz and elem_sz > 0) else 0
        tables[name] = (off, size, count)
    return version, tables


def probe(path: pathlib.Path, name_filter: str | None = None) -> dict:
    data = path.read_bytes()
    version, tables = parse_header(data)

    str_off = tables.get("string", (0, 0, 0))[0]
    img_off, img_size, img_cnt = tables.get("images", (0, 0, 0))
    if img_cnt == 0 and img_size > 0:
        img_cnt = img_size // 40

    # Derive image struct stride (40 bytes on v24-v31; detect on v39 from size / count if needed)
    img_stride = (img_size // img_cnt) if (img_cnt > 0 and img_size >= img_cnt * 16) else 40

    modules: dict[str, dict] = {}
    if img_off > 0 and img_cnt > 0 and img_off + img_size <= len(data):
        for i in range(img_cnt):
            base = img_off + i * img_stride
            if base + 20 > len(data):
                break
            name_idx = struct.unpack_from("<i", data, base)[0]
            name = _cstr(data, str_off, name_idx)
            if not name:
                continue
            if name_filter and name_filter.lower() not in name.lower():
                continue
            if version >= 39 and img_stride == 36:
                packed_types = struct.unpack_from("<I", data, base + 8)[0]
                type_start = packed_types & 0xFFFF
                type_count = (packed_types >> 16) & 0xFFFF
            else:
                type_start, type_count = struct.unpack_from("<ii", data, base + 8)
            modules[name] = {
                "type_start": type_start,
                "type_count": max(type_count, 0),
            }

    type_count_est = sum(m["type_count"] for m in modules.values()) if not name_filter else None
    tdef_cnt = tables.get("typeDefinitions", (0, 0, 0))[2]
    if not tdef_cnt and img_off > 0 and img_cnt > 0 and img_stride >= 16:
        tdef_cnt = 0
        for i in range(img_cnt):
            base = img_off + i * img_stride
            if version >= 39 and img_stride == 36 and base + 12 <= len(data):
                packed_types = struct.unpack_from("<I", data, base + 8)[0]
                tdef_cnt += (packed_types >> 16) & 0xFFFF
            elif base + 16 <= len(data):
                tdef_cnt += max(struct.unpack_from("<i", data, base + 12)[0], 0)

    return {
        "file": str(path),
        "size_mb": round(len(data) / (1024 * 1024), 2),
        "metadata_version": version,
        "images": img_cnt,
        "types": tdef_cnt or type_count_est or 0,
        "methods": tables.get("methods", (0, 0, 0))[2],
        "fields": tables.get("fields", (0, 0, 0))[2],
        "properties": tables.get("properties", (0, 0, 0))[2],
        "events": tables.get("events", (0, 0, 0))[2],
        "string_literals": tables.get("stringLiteral", (0, 0, 0))[2],
        "modules": dict(sorted(modules.items())),
    }


def main() -> int:
    ap = argparse.ArgumentParser(description="Fast standalone IL2CPP global-metadata.dat prober")
    ap.add_argument("--metadata", required=True, help="Path to global-metadata.dat")
    ap.add_argument("--filter", help="Substring filter for module names")
    ap.add_argument("--json", action="store_true", help="Print machine-readable JSON to stdout")
    args = ap.parse_args()

    meta_path = pathlib.Path(args.metadata)
    if not meta_path.is_file():
        print(f"ERROR: metadata file not found: {meta_path}", file=sys.stderr)
        return 2

    info = probe(meta_path, args.filter)
    if args.json:
        print(json.dumps(info, indent=2))
        return 0

    print(f"Metadata: {info['file']} ({info['size_mb']} MB)")
    print(f"Version:  v{info['metadata_version']}")
    print(f"Counts:   images={info['images']}  types={info['types']}  methods={info['methods']}  fields={info['fields']}  properties={info['properties']}  events={info['events']}  strings={info['string_literals']}")
    print(f"Modules ({len(info['modules'])}):")
    for name, m in info["modules"].items():
        print(f"  {m['type_count']:5d} types  {name}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

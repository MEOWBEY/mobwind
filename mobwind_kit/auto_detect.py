"""Smart IL2CPP metadata probing and game-assembly auto-classification (stdlib only)."""

from __future__ import annotations

import io
import pathlib
import struct
import zipfile
from dataclasses import dataclass

METADATA_SANITY = 0xFAB11BAF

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

BCL_EXACT = {
    "mscorlib", "netstandard", "System", "Mono.Security", "Mono.Posix",
    "__Generated", "Microsoft.CSharp", "Accessibility", "WindowsBase",
}
BCL_PREFIXES = (
    "System.", "Mono.", "Microsoft.", "netstandard", "I18N",
)
UNITY_PREFIXES = (
    "UnityEngine", "UnityEditor", "Unity.", "Cinemachine", "TextMeshPro",
    "Purchasing.", "Analytics.", "ProBuilder", "Timeline",
)
SDK_PREFIXES = (
    "AdjustSdk", "AppsFlyer", "AudienceNetwork", "Amazon.", "Applovin", "AppLovin",
    "ByteDance", "DOTween", "DemiLib", "DG.", "EasyButtons", "Elephant",
    "Facebook.", "Firebase.", "FlatBuffers", "GameAnalytics", "Google.",
    "GoogleMobileAds", "Grpc.", "InMobi", "IronSource", "JsonFx", "LitJson",
    "MaxSdk", "Metica.", "Newtonsoft.", "NaughtyAttributes", "OdinSerializer",
    "OneSignal", "PlayServices", "PrimeTween", "Protobuf", "RTLTMPro",
    "Sentry", "Sirenix.", "Spine.", "SRDebugger", "StompyRobot.", "SuperScrollView",
    "UniRx", "UniTask", "VContainer", "Voodoo.", "Zenject", "ZString",
    "ACTk.", "AlmostEngine", "Coffee.", "CFXR", "EasySave3", "ES3",
    "MoreMountains.", "LeanTween", "BestHTTP", "SocketIO", "Mirror", "Photon",
    "FishNet", "MessagePack", "SharpZipLib", "ICSharpCode.", "BouncyCastle",
)


@dataclass
class AssemblyClassification:
    name: str
    image_name: str
    type_count: int
    category: str  # game | unity | bcl | third_party_sdk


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


def read_metadata_bytes(input_path: pathlib.Path) -> tuple[bytes, str]:
    """Read global-metadata.dat from a direct file, extracted folder, or APK/XAPK/APKS/AAB."""
    if input_path.is_file() and input_path.suffix.lower() not in (".apk", ".xapk", ".apks", ".aab", ".zip"):
        return input_path.read_bytes(), str(input_path)

    if input_path.is_dir():
        hits = sorted(input_path.rglob("global-metadata.dat"))
        if not hits:
            raise FileNotFoundError(f"No global-metadata.dat found under {input_path}")
        return hits[0].read_bytes(), str(hits[0])

    if input_path.is_file() and input_path.suffix.lower() in (".apk", ".xapk", ".apks", ".aab", ".zip"):
        with zipfile.ZipFile(input_path) as z:
            for name in z.namelist():
                if name.endswith("global-metadata.dat"):
                    return z.read(name), f"{input_path}!{name}"
            for name in z.namelist():
                if name.lower().endswith(".apk"):
                    with zipfile.ZipFile(io.BytesIO(z.read(name))) as nz:
                        for inner in nz.namelist():
                            if inner.endswith("global-metadata.dat"):
                                return nz.read(inner), f"{input_path}!{name}!{inner}"
        raise FileNotFoundError(f"No global-metadata.dat found inside {input_path}")

    raise FileNotFoundError(f"Input path does not exist: {input_path}")


def parse_header(data: bytes) -> tuple[int, dict[str, tuple[int, int, int]]]:
    if len(data) < 256:
        raise ValueError(f"Metadata file too small ({len(data)} bytes)")
    sanity, version = struct.unpack_from("<II", data, 0)
    if sanity != METADATA_SANITY:
        raise ValueError(
            f"Non-standard or encrypted metadata sanity 0x{sanity:08X} "
            f"(expected 0x{METADATA_SANITY:08X}); mobwind only supports unencrypted IL2CPP builds."
        )

    tables: dict[str, tuple[int, int, int]] = {}
    pos = 8
    if version >= 39:
        if len(HEADER_TABLES) * 12 + 8 <= len(data):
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

    for name, elem_sz in HEADER_TABLES:
        if pos + 8 > len(data):
            break
        off, size = struct.unpack_from("<II", data, pos)
        pos += 8
        count = (size // elem_sz) if (elem_sz and elem_sz > 0) else 0
        tables[name] = (off, size, count)
    return version, tables


def classify_assembly(image_or_name: str) -> str:
    name = image_or_name[:-4] if image_or_name.lower().endswith(".dll") else image_or_name
    if name in BCL_EXACT or any(name.startswith(p) for p in BCL_PREFIXES):
        return "bcl"
    if any(name == p.rstrip(".") or name.startswith(p) for p in UNITY_PREFIXES):
        return "unity"
    if any(name == p.rstrip(".") or name.startswith(p) for p in SDK_PREFIXES):
        return "third_party_sdk"
    return "game"


def probe_metadata(input_path: pathlib.Path, name_filter: str | None = None) -> dict:
    data, source = read_metadata_bytes(input_path)
    version, tables = parse_header(data)

    str_off = tables.get("string", (0, 0, 0))[0]
    img_off, img_size, img_cnt = tables.get("images", (0, 0, 0))
    if img_cnt == 0 and img_size > 0:
        img_cnt = img_size // 40

    img_stride = (img_size // img_cnt) if (img_cnt > 0 and img_size >= img_cnt * 16) else 40

    modules: dict[str, dict] = {}
    classified: list[AssemblyClassification] = []
    if img_off > 0 and img_cnt > 0 and img_off + img_size <= len(data):
        for i in range(img_cnt):
            base = img_off + i * img_stride
            if base + 20 > len(data):
                break
            name_idx = struct.unpack_from("<i", data, base)[0]
            image_name = _cstr(data, str_off, name_idx)
            if not image_name:
                continue
            if version >= 39 and img_stride == 36:
                packed_types = struct.unpack_from("<I", data, base + 8)[0]
                type_start = packed_types & 0xFFFF
                type_count = (packed_types >> 16) & 0xFFFF
            else:
                type_start, type_count = struct.unpack_from("<ii", data, base + 8)
            type_count = max(type_count, 0)
            asm_name = image_name[:-4] if image_name.lower().endswith(".dll") else image_name
            cat = classify_assembly(asm_name)
            classified.append(AssemblyClassification(asm_name, image_name, type_count, cat))
            if name_filter and name_filter.lower() not in image_name.lower():
                continue
            modules[image_name] = {
                "assembly": asm_name,
                "type_start": type_start,
                "type_count": type_count,
                "category": cat,
            }

    total_types = tables.get("typeDefinitions", (0, 0, 0))[2]
    if not total_types:
        total_types = sum(c.type_count for c in classified)

    game_asms = sorted(
        (c for c in classified if c.category == "game" and c.type_count > 0),
        key=lambda c: (-c.type_count, c.name),
    )

    return {
        "file": source,
        "size_mb": round(len(data) / (1024 * 1024), 2),
        "metadata_version": version,
        "sanity": f"0x{METADATA_SANITY:08X}",
        "images": img_cnt,
        "types": total_types,
        "methods": tables.get("methods", (0, 0, 0))[2],
        "fields": tables.get("fields", (0, 0, 0))[2],
        "properties": tables.get("properties", (0, 0, 0))[2],
        "events": tables.get("events", (0, 0, 0))[2],
        "string_literals": tables.get("stringLiteral", (0, 0, 0))[2],
        "suggested_game_assemblies": [c.name for c in game_asms if c.type_count >= 5][:12],
        "category_counts": {
            cat: sum(1 for c in classified if c.category == cat)
            for cat in ("game", "third_party_sdk", "unity", "bcl")
        },
        "modules": dict(sorted(modules.items())),
    }


def detect_game_assemblies(input_path: pathlib.Path, max_count: int = 8) -> list[str]:
    """Return the most likely game-owned assemblies from metadata (always keeping Assembly-CSharp if present)."""
    info = probe_metadata(input_path)
    candidates = info.get("suggested_game_assemblies", [])
    if not candidates:
        return ["Assembly-CSharp"] if "Assembly-CSharp.dll" in info["modules"] else []
    selected: list[str] = []
    if "Assembly-CSharp" in candidates:
        selected.append("Assembly-CSharp")
    for name in candidates:
        if name not in selected and len(selected) < max_count:
            selected.append(name)
    return selected

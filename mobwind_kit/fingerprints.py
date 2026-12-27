"""Cross-game structural fingerprint DB: SDK/UPM auto-manifest and normalized ARM64 helper matching."""

from __future__ import annotations

import hashlib
import json
import pathlib
import re
from datetime import datetime, timezone

from .auto_detect import probe_metadata

DEFAULT_DB_PATH = pathlib.Path.home() / ".mobwind" / "fingerprints.json"

# Maps assembly name prefixes -> (UPM package ID, default version pin hint)
KNOWN_UPM_PACKAGES: list[tuple[str, str, str]] = [
    ("Unity.TextMeshPro", "com.unity.textmeshpro", "3.0.6"),
    ("TextMeshPro", "com.unity.textmeshpro", "3.0.6"),
    ("Unity.Addressables", "com.unity.addressables", "1.21.21"),
    ("Unity.Localization", "com.unity.localization", "1.4.5"),
    ("Unity.ProBuilder", "com.unity.probuilder", "5.2.2"),
    ("ProBuilderCore", "com.unity.probuilder", "5.2.2"),
    ("Unity.Purchasing", "com.unity.purchasing", "4.12.2"),
    ("Unity.Services.Core", "com.unity.services.core", "1.12.5"),
    ("Unity.Services.Analytics", "com.unity.services.analytics", "6.0.3"),
    ("Unity.InputSystem", "com.unity.inputsystem", "1.7.0"),
    ("Unity.RenderPipelines.Universal", "com.unity.render-pipelines.universal", "14.0.11"),
    ("Unity.Cinemachine", "com.unity.cinemachine", "2.10.1"),
    ("Cinemachine", "com.unity.cinemachine", "2.10.1"),
    ("Unity.Timeline", "com.unity.timeline", "1.7.6"),
    ("Unity.Mathematics", "com.unity.mathematics", "1.2.6"),
    ("Unity.Burst", "com.unity.burst", "1.8.15"),
    ("Newtonsoft.Json", "com.unity.nuget.newtonsoft-json", "3.2.1"),
    ("UnityEngine.UI", "com.unity.ugui", "1.0.0"),
    ("UniTask", "https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask", ""),
]

# Maps assembly name prefixes -> human-readable Asset Store / third-party SDK label
KNOWN_ASSET_STORE_SDKS: list[tuple[str, str]] = [
    ("DOTween", "DOTween (Demigiant)"),
    ("DemiLib", "DOTween / DemiLib"),
    ("EasySave3", "Easy Save 3"),
    ("ES3", "Easy Save 3"),
    ("Firebase.", "Firebase Unity SDK"),
    ("GoogleMobileAds", "Google Mobile Ads (AdMob)"),
    ("Google.Play", "Google Play Core"),
    ("MaxSdk", "AppLovin MAX SDK"),
    ("AppLovin", "AppLovin SDK"),
    ("Facebook.Unity", "Facebook Unity SDK"),
    ("AppsFlyer", "AppsFlyer SDK"),
    ("IronSource", "ironSource / LevelPlay"),
    ("Sirenix.", "Odin Inspector / Serializer"),
    ("OdinSerializer", "Odin Serializer"),
    ("Spine.", "Spine Unity Runtime"),
    ("MoreMountains.", "More Mountains / Feel"),
    ("LeanTween", "LeanTween"),
    ("VContainer", "VContainer"),
    ("Zenject", "Zenject / Extenject"),
    ("MessagePack", "MessagePack-CSharp"),
    ("BestHTTP", "BestHTTP"),
    ("Mirror", "Mirror Networking"),
    ("Photon", "Photon Engine"),
    ("Sentry", "Sentry Unity SDK"),
    ("SRDebugger", "SRDebugger"),
    ("UniRx", "UniRx"),
    ("PrimeTween", "PrimeTween"),
    ("GameAnalytics", "GameAnalytics"),
    ("AdjustSdk", "Adjust SDK"),
]

_INSN_RE = re.compile(r"^\s*(?:0x[0-9a-fA-F]+:?\s+)?([a-zA-Z][a-zA-Z0-9._]*)\b")


def _load_db(db_path: pathlib.Path) -> dict:
    if db_path.is_file():
        try:
            return json.loads(db_path.read_text(encoding="utf-8", errors="replace"))
        except (OSError, json.JSONDecodeError):
            pass
    return {"schema": "mobwind.fingerprints/v1", "helpers": {}, "games_seen": []}


def _save_db(db_path: pathlib.Path, db: dict) -> None:
    db_path.parent.mkdir(parents=True, exist_ok=True)
    db_path.write_text(json.dumps(db, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def _normalize_disasm_signature(disasm_lines: list[str] | str) -> tuple[str, str]:
    """Compute a position-independent hash from ARM64 mnemonics (strips registers/immediates/addresses)."""
    lines = disasm_lines.splitlines() if isinstance(disasm_lines, str) else list(disasm_lines)
    mnemonics: list[str] = []
    for ln in lines:
        m = _INSN_RE.match(ln)
        if not m:
            continue
        mn = m.group(1).lower()
        if mn in ("nop", "bti", "hint"):
            continue
        mnemonics.append(mn)
    sig = ",".join(mnemonics[:64])
    digest = hashlib.sha256(sig.encode("utf-8")).hexdigest()[:16] if sig else ""
    return digest, sig


def _detect_from_names(module_names: list[str]) -> tuple[dict[str, str], list[str], list[str]]:
    upm_deps: dict[str, str] = {}
    sdks: set[str] = set()
    skip_assemblies: list[str] = []

    for mod in module_names:
        stem = mod[:-4] if mod.lower().endswith(".dll") else mod
        matched = False
        for prefix, pkg, ver in KNOWN_UPM_PACKAGES:
            if stem == prefix or stem.startswith(prefix):
                if pkg not in upm_deps:
                    upm_deps[pkg] = ver if ver else pkg
                    if pkg.startswith("http"):
                        upm_deps[pkg] = pkg
                skip_assemblies.append(stem)
                matched = True
        for prefix, label in KNOWN_ASSET_STORE_SDKS:
            if stem == prefix or stem.startswith(prefix):
                sdks.add(label)
                if stem not in skip_assemblies:
                    skip_assemblies.append(stem)
                matched = True
        if not matched and stem.startswith(("UnityEngine.", "Unity.", "System.", "Mono.")):
            skip_assemblies.append(stem)

    # Fix git URL entries in UPM manifest format (`"com.cysharp.unitask": "<git-url>"`)
    clean_deps: dict[str, str] = {}
    for k, v in sorted(upm_deps.items()):
        if k.startswith("https://github.com/Cysharp/UniTask"):
            clean_deps["com.cysharp.unitask"] = k
        else:
            clean_deps[k] = v
    return clean_deps, sorted(sdks), sorted(set(skip_assemblies))


def fingerprint_input(
    input_path: pathlib.Path,
    *,
    db_path: pathlib.Path | None = None,
    out_dir: pathlib.Path | None = None,
) -> dict:
    """Identify UPM packages, Asset Store SDKs, and skippable library assemblies from an APK/folder/assemblies dir."""
    module_names: list[str] = []
    game_assemblies: list[str] = []
    meta_ver: int | None = None

    # Allow pointing straight at an already-decompiled mobwind output dir (`assemblies/`).
    asm_dir = input_path / "assemblies" if (input_path / "assemblies").is_dir() else None
    if asm_dir is not None:
        module_names = sorted(d.stem for d in asm_dir.glob("*.dll"))
        game_assemblies = [m for m in module_names if m in ("Assembly-CSharp", "Assembly-CSharp-firstpass")]
    else:
        info = probe_metadata(input_path)
        meta_ver = info.get("metadata_version")
        module_names = sorted(info.get("modules", {}).keys())
        game_assemblies = list(info.get("suggested_game_assemblies") or [])

    upm_deps, sdks, skip_assemblies = _detect_from_names(module_names)
    manifest = {
        "dependencies": {
            **upm_deps,
            "com.unity.modules.physics": "1.0.0",
            "com.unity.modules.ui": "1.0.0",
            "com.unity.modules.audio": "1.0.0",
            "com.unity.modules.animation": "1.0.0",
        }
    }

    result = {
        "schema": "mobwind.fingerprint-report/v1",
        "input": str(input_path),
        "metadata_version": meta_ver,
        "total_assemblies": len(module_names),
        "game_assemblies": game_assemblies,
        "skip_decompile_count": len(skip_assemblies),
        "skip_decompile_assemblies": skip_assemblies,
        "detected_sdks": sdks,
        "upm_packages": upm_deps,
        "manifest_json": manifest,
    }

    if db_path is not None:
        db = _load_db(db_path)
        result["helper_db_entries"] = len(db.get("helpers") or {})
        result["helper_db_path"] = str(db_path)

    if out_dir is not None:
        out_dir.mkdir(parents=True, exist_ok=True)
        (out_dir / "fingerprint-report.json").write_text(
            json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
        )
        (out_dir / "suggested-manifest.json").write_text(
            json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
        )
    return result


def learn_helper_fingerprints(out_dir: pathlib.Path, db_path: pathlib.Path = DEFAULT_DB_PATH) -> dict:
    """Extract normalized ARM64 mnemonic hashes from gap-bundle.json and store them in the fingerprint DB."""
    gb_path = out_dir / "gap-bundle.json"
    if not gb_path.is_file():
        return {"learned": 0, "total_db": len(_load_db(db_path).get("helpers") or {})}

    gb = json.loads(gb_path.read_text(encoding="utf-8", errors="replace"))
    db = _load_db(db_path)
    helpers = db.setdefault("helpers", {})
    learned = 0

    for entry in (gb.get("gaps") or gb.get("methods") or []):
        if not isinstance(entry, dict):
            continue
        disasm = entry.get("disasm") or entry.get("disassembly") or ""
        if not disasm:
            continue
        digest, sig = _normalize_disasm_signature(disasm)
        if not digest or len(sig.split(",")) < 4:
            continue
        label = str(entry.get("category") or entry.get("kind") or entry.get("method") or "unknown")
        if digest not in helpers:
            helpers[digest] = {
                "label": label,
                "mnemonic_prefix": sig[:120],
                "count": 1,
                "first_seen": datetime.now(timezone.utc).isoformat(),
            }
            learned += 1
        else:
            helpers[digest]["count"] = int(helpers[digest].get("count") or 0) + 1

    game_tag = str(out_dir.name)
    seen = db.setdefault("games_seen", [])
    if game_tag not in seen:
        seen.append(game_tag)
    _save_db(db_path, db)
    return {"learned": learned, "total_db": len(helpers), "db_path": str(db_path)}


def match_helper_fingerprints(out_dir: pathlib.Path, db_path: pathlib.Path = DEFAULT_DB_PATH) -> dict:
    """Match gap-bundle.json ARM64 helper slices against previously learned structural fingerprints."""
    gb_path = out_dir / "gap-bundle.json"
    db = _load_db(db_path)
    helpers = db.get("helpers") or {}
    if not gb_path.is_file() or not helpers:
        return {"matches": [], "total_db": len(helpers)}

    gb = json.loads(gb_path.read_text(encoding="utf-8", errors="replace"))
    matches: list[dict] = []
    for entry in (gb.get("gaps") or gb.get("methods") or []):
        if not isinstance(entry, dict):
            continue
        disasm = entry.get("disasm") or entry.get("disassembly") or ""
        if not disasm:
            continue
        digest, _ = _normalize_disasm_signature(disasm)
        if digest in helpers:
            matches.append({
                "method": entry.get("method") or "",
                "fingerprint": digest,
                "matched_label": helpers[digest].get("label"),
                "seen_count": helpers[digest].get("count"),
            })
    return {"matches": matches, "total_db": len(helpers), "db_path": str(db_path)}

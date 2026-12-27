"""Discover an installed Unity Editor and supply real unstripped reference DLLs for Roslyn checks."""

from __future__ import annotations

import os
import pathlib
import re

_VER_NUM_RE = re.compile(r"\d+")


def _version_key(name: str) -> tuple[int, ...]:
    nums = [int(m) for m in _VER_NUM_RE.findall(name)]
    return tuple(nums) if nums else (0,)


def _candidate_roots() -> list[pathlib.Path]:
    roots: list[pathlib.Path] = []
    if os.name == "nt":
        for base in (
            pathlib.Path(r"C:\Program Files\Unity\Hub\Editor"),
            pathlib.Path(r"D:\Unity\Hub\Editor"),
            pathlib.Path(r"D:\Unity"),
            pathlib.Path(r"E:\Unity"),
        ):
            if base.is_dir():
                roots.extend(sorted((p for p in base.iterdir() if p.is_dir()), key=lambda p: _version_key(p.name), reverse=True))
    else:
        for base in (
            pathlib.Path("/Applications/Unity/Hub/Editor"),
            pathlib.Path.home() / "Unity" / "Hub" / "Editor",
        ):
            if base.is_dir():
                roots.extend(sorted((p for p in base.iterdir() if p.is_dir()), key=lambda p: _version_key(p.name), reverse=True))
    return roots


def _load_profile(root: pathlib.Path) -> dict | None:
    if (root / "Data" / "Managed").is_dir():
        data_dir = root / "Data"
    else:
        data_dir = root / "Editor" / "Data"
    unity_engine_dir = data_dir / "Managed" / "UnityEngine"
    netstandard_dll = data_dir / "NetStandard" / "ref" / "2.1.0" / "netstandard.dll"
    core_dll = unity_engine_dir / "UnityEngine.CoreModule.dll"
    if not core_dll.is_file() or not netstandard_dll.is_file():
        return None

    shims: list[str] = []
    seen_names: set[str] = {"netstandard.dll"}
    for sub in ("netstandard", "netfx"):
        shim_dir = data_dir / "NetStandard" / "compat" / "2.1.0" / "shims" / sub
        if not shim_dir.is_dir():
            continue
        for dll in sorted(shim_dir.glob("*.dll")):
            low = dll.name.lower()
            if low in seen_names:
                continue
            seen_names.add(low)
            shims.append(str(dll.resolve()))

    unity_dlls: dict[str, str] = {}
    for dll in sorted(unity_engine_dir.glob("*.dll")):
        unity_dlls[dll.stem.lower()] = str(dll.resolve())

    version = root.parent.name if root.name.lower() == "editor" else root.name
    return {
        "version": version,
        "root": str(root.resolve()),
        "netstandard_dll": str(netstandard_dll.resolve()),
        "shims": shims,
        "unity_engine_dir": str(unity_engine_dir.resolve()),
        "unity_dlls": unity_dlls,
    }


def discover_unity_editor(explicit: str | None = None) -> dict | None:
    """Return a reference profile dict for an installed Unity Editor, or None."""
    mode = (explicit or "").strip()
    if mode.lower() == "none":
        return None

    if mode and mode.lower() != "auto":
        return _load_profile(pathlib.Path(mode))

    env_path = os.environ.get("UNITY_EDITOR_PATH", "").strip()
    if env_path:
        prof = _load_profile(pathlib.Path(env_path))
        if prof is not None:
            return prof

    for cand in _candidate_roots():
        prof = _load_profile(cand)
        if prof is not None:
            return prof
    return None


def _is_stripped_bcl(stem_lower: str) -> bool:
    return (
        stem_lower in ("mscorlib", "netstandard", "system", "mono.security")
        or stem_lower.startswith("system.")
    )


def resolve_compile_references(
    asm_dir: pathlib.Path,
    target_assembly: str,
    unity_profile: dict | None,
) -> tuple[list[pathlib.Path], bool, str]:
    """Return (reference_dll_paths, inject_stripped_shims, reference_mode_label)."""
    dlls = sorted(asm_dir.glob("*.dll"))
    target_low = target_assembly.lower()

    if unity_profile is None:
        refs = [d for d in dlls if d.stem.lower() != target_low]
        return refs, True, "stripped-il2cpp"

    unity_dlls: dict[str, str] = unity_profile["unity_dlls"]
    refs: list[pathlib.Path] = []
    seen_stems: set[str] = set()

    def add_ref(p: pathlib.Path) -> None:
        st = p.stem.lower()
        if st == target_low or st in seen_stems:
            return
        seen_stems.add(st)
        refs.append(p)

    # 1. Real netstandard2.1 reference + compat shims from Unity Editor.
    add_ref(pathlib.Path(unity_profile["netstandard_dll"]))
    for s in unity_profile.get("shims", []):
        add_ref(pathlib.Path(s))

    # 2. Match UnityEngine*.dll modules from the real Unity Editor; keep remaining game/third-party DLLs.
    for dll in dlls:
        st = dll.stem.lower()
        if st == target_low:
            continue
        if _is_stripped_bcl(st):
            continue
        if st in unity_dlls:
            add_ref(pathlib.Path(unity_dlls[st]))
        else:
            add_ref(dll)

    # 3. Always include all UnityEngine modules from the Editor so type-forwarders (e.g. Unity 6.7 ScriptingModule) resolve cleanly.
    for key, path_str in sorted(unity_dlls.items()):
        if key not in seen_stems:
            add_ref(pathlib.Path(path_str))

    return refs, False, f"unity-editor:{unity_profile['version']}"

"""Semantic round-trip oracle: verify original vs mobwind-decompiled runtime behavior (IL or ARM64 IL2CPP)."""

from __future__ import annotations

import os
import pathlib
import shutil
import subprocess
import sys
import tempfile

from .pipeline import find_dotnet, find_rewind_dll, repo_root
from .unity_refs import discover_unity_editor


def _compile_roundtripped(
    dn: str,
    env: dict[str, str],
    rt_src: pathlib.Path,
    rt_proj_dir: pathlib.Path,
) -> pathlib.Path:
    rt_proj_dir.mkdir(parents=True, exist_ok=True)
    rt_proj = rt_proj_dir / "RoundTripped.csproj"
    rt_proj.write_text(
        f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>netstandard2.1</TargetFramework>
    <LangVersion>9.0</LangVersion>
    <ImplicitUsings>disable</ImplicitUsings>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <Nullable>disable</Nullable>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
    <AssemblyName>OracleCorpusRT</AssemblyName>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="{(rt_src / '**' / '*.cs')}" />
  </ItemGroup>
</Project>
""",
        encoding="utf-8",
    )
    print("==> [oracle:recompile]", flush=True)
    proc = subprocess.run([dn, "build", str(rt_proj), "-c", "Release", "--nologo"], env=env)
    if proc.returncode != 0:
        raise SystemExit(proc.returncode)
    return rt_proj_dir / "bin" / "Release" / "netstandard2.1" / "OracleCorpusRT.dll"


def _find_il2cpp_toolchain(unity_editor: str) -> tuple[pathlib.Path, pathlib.Path, pathlib.Path]:
    prof = discover_unity_editor(unity_editor)
    if prof is None:
        raise RuntimeError(
            "ARM64 oracle requires an installed Unity Editor with IL2CPP + Android NDK "
            "(pass --unity-editor <path> or set UNITY_EDITOR_PATH)."
        )
    root = pathlib.Path(prof["root"])
    editor_root = root if root.name.lower() == "editor" else root / "Editor"
    il2cpp_exe = editor_root / "Data" / "il2cpp" / "build" / "deploy" / ("il2cpp.exe" if os.name == "nt" else "il2cpp")
    ndk_dir = editor_root / "Data" / "PlaybackEngines" / "AndroidPlayer" / "NDK"
    if not il2cpp_exe.is_file():
        raise RuntimeError(f"il2cpp executable not found at {il2cpp_exe}")
    if not ndk_dir.is_dir():
        raise RuntimeError(f"Android NDK not found at {ndk_dir}")
    return il2cpp_exe, ndk_dir, pathlib.Path(prof["netstandard_dll"])


def run_semantic_oracle(
    *,
    mode: str = "il",
    unity_editor: str = "auto",
    dotnet: str | None = None,
    dotnet_home: str | None = None,
    rewind_dll: str | None = None,
    keep_temp: bool = False,
) -> int:
    root = repo_root()
    corpus_proj = root / "tests" / "Rewind.SemanticOracle" / "Corpus" / "Corpus.csproj"
    runner_proj = root / "tests" / "Rewind.SemanticOracle" / "Runner" / "Rewind.SemanticOracle.csproj"
    dn, auto_home = find_dotnet(dotnet)
    rw_dll = find_rewind_dll(rewind_dll)

    env = os.environ.copy()
    if dotnet_home or auto_home:
        env["DOTNET_CLI_HOME"] = dotnet_home or auto_home or ""

    def run(cmd: list[str], label: str, extra_env: dict[str, str] | None = None) -> None:
        print(f"==> [oracle:{label}]", flush=True)
        proc = subprocess.run(cmd, env=extra_env or env)
        if proc.returncode != 0:
            raise SystemExit(proc.returncode)

    # 1. Build original Corpus.dll (netstandard2.1) & Runner.
    run([dn, "build", str(corpus_proj), "-c", "Release", "--nologo"], "build-corpus")
    run([dn, "build", str(runner_proj), "-c", "Release", "--nologo"], "build-runner")

    orig_dll = corpus_proj.parent / "bin" / "Release" / "netstandard2.1" / "OracleCorpus.dll"
    runner_dll = runner_proj.parent / "bin" / "Release" / "net10.0" / "Rewind.SemanticOracle.dll"

    tmp_dir = pathlib.Path(tempfile.mkdtemp(prefix="mobwind-oracle-"))
    try:
        if mode == "il":
            rt_src = tmp_dir / "src"
            rt_src.mkdir(parents=True, exist_ok=True)
            run(
                [dn, str(rw_dll), "source", str(orig_dll), "--csharp", "9", "--sanitize-names", "--unity-compat", "-o", str(rt_src)],
                "decompile-il",
            )
            rt_dll = _compile_roundtripped(dn, env, rt_src, tmp_dir / "rt_build")
            run([dn, str(runner_dll), str(orig_dll), str(rt_dll)], "compare-il")
            return 0

        if mode == "arm64":
            try:
                il2cpp_exe, ndk_dir, netstandard_dll = _find_il2cpp_toolchain(unity_editor)
            except RuntimeError as exc:
                print(f"error: {exc}", file=sys.stderr)
                return 2

            in_dir = tmp_dir / "il2cpp_in"
            out_cpp = tmp_dir / "il2cpp_cpp"
            out_data = tmp_dir / "il2cpp_data"
            out_build = tmp_dir / "il2cpp_build"
            for d in (in_dir, out_cpp, out_data, out_build):
                d.mkdir(parents=True, exist_ok=True)
            shutil.copy2(orig_dll, in_dir / orig_dll.name)

            # Prefer Unity's real Android ARM64 IL2CPP BCL folder (contains mscorlib, netstandard, and all facades).
            prof = discover_unity_editor(unity_editor)
            assert prof is not None
            root = pathlib.Path(prof["root"])
            editor_root = root if root.name.lower() == "editor" else root / "Editor"
            aot_lib = editor_root / "Data" / "PlaybackEngines" / "AndroidPlayer" / "il2cpp" / "unityaot" / "arm64" / "lib"
            if aot_lib.is_dir():
                for dll in sorted(aot_lib.glob("*.dll")):
                    dest = in_dir / dll.name
                    if not dest.exists():
                        shutil.copy2(dll, dest)
                facades = aot_lib / "Facades"
                if facades.is_dir():
                    for dll in sorted(facades.glob("*.dll")):
                        dest = in_dir / dll.name
                        if not dest.exists():
                            shutil.copy2(dll, dest)
                if not (in_dir / "netstandard.dll").exists():
                    shutil.copy2(netstandard_dll, in_dir / "netstandard.dll")
            else:
                shutil.copy2(netstandard_dll, in_dir / "netstandard.dll")
                for s in prof.get("shims", []):
                    sp = pathlib.Path(s)
                    dest = in_dir / sp.name
                    if not dest.exists():
                        shutil.copy2(sp, dest)

            il2cpp_env = env.copy()
            il2cpp_env["ANDROID_NDK_ROOT"] = str(ndk_dir)
            il2cpp_out = out_build / "libil2cpp.so"
            run(
                [
                    str(il2cpp_exe),
                    "--convert-to-cpp",
                    "--compile-cpp",
                    "--platform=Android",
                    "--architecture=ARM64",
                    "--configuration=Release",
                    f"--directory={in_dir}",
                    f"--generatedcppdir={out_cpp}",
                    f"--outputpath={il2cpp_out}",
                    f"--data-folder={out_data}",
                    f"--tool-chain-path={ndk_dir}",
                ],
                "il2cpp-arm64",
                extra_env=il2cpp_env,
            )

            # Package libil2cpp.so + global-metadata.dat in Android layout for rewind decompile.
            meta_hits = list(out_data.rglob("global-metadata.dat"))
            if not il2cpp_out.is_file() or not meta_hits:
                print(f"error: expected libil2cpp.so and global-metadata.dat under {tmp_dir}", file=sys.stderr)
                return 1
            pkg_dir = tmp_dir / "android_pkg"
            (pkg_dir / "lib" / "arm64-v8a").mkdir(parents=True, exist_ok=True)
            (pkg_dir / "assets" / "bin" / "Data" / "Managed" / "Metadata").mkdir(parents=True, exist_ok=True)
            shutil.copy2(il2cpp_out, pkg_dir / "lib" / "arm64-v8a" / "libil2cpp.so")
            shutil.copy2(meta_hits[0], pkg_dir / "assets" / "bin" / "Data" / "Managed" / "Metadata" / "global-metadata.dat")

            dec_out = tmp_dir / "decompiled"
            dec_out.mkdir(parents=True, exist_ok=True)
            run(
                [dn, str(rw_dll), "decompile", str(pkg_dir), "--assembly", "OracleCorpus", "--csharp", "9", "--sanitize-names", "--unity-compat", "-o", str(dec_out)],
                "decompile-arm64",
            )
            rt_dll = _compile_roundtripped(dn, env, dec_out / "src" / "OracleCorpus", tmp_dir / "rt_build")
            run([dn, str(runner_dll), str(orig_dll), str(rt_dll)], "compare-arm64")
            return 0

        print(f"error: unknown oracle mode '{mode}' (expected 'il' or 'arm64')", file=sys.stderr)
        return 2
    finally:
        if not keep_temp:
            shutil.rmtree(tmp_dir, ignore_errors=True)
        else:
            print(f"kept temp dir: {tmp_dir}")

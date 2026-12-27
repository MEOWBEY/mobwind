"""Semantic round-trip oracle: decompile Corpus.dll -> recompile -> compare runtime behavior."""

from __future__ import annotations

import os
import pathlib
import shutil
import subprocess
import tempfile

from .pipeline import find_dotnet, find_rewind_dll, repo_root


def run_semantic_oracle(
    *,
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

    def run(cmd: list[str], label: str) -> None:
        print(f"==> [oracle:{label}]", flush=True)
        proc = subprocess.run(cmd, env=env)
        if proc.returncode != 0:
            raise SystemExit(proc.returncode)

    # 1. Build original Corpus.dll (netstandard2.1) & Runner.
    run([dn, "build", str(corpus_proj), "-c", "Release", "--nologo"], "build-corpus")
    run([dn, "build", str(runner_proj), "-c", "Release", "--nologo"], "build-runner")

    orig_dll = corpus_proj.parent / "bin" / "Release" / "netstandard2.1" / "OracleCorpus.dll"
    runner_dll = runner_proj.parent / "bin" / "Release" / "net10.0" / "Rewind.SemanticOracle.dll"

    tmp_dir = pathlib.Path(tempfile.mkdtemp(prefix="mobwind-oracle-"))
    try:
        rt_src = tmp_dir / "src"
        rt_src.mkdir(parents=True, exist_ok=True)
        # 2. Decompile original DLL with --csharp 9 --unity-compat.
        run(
            [dn, str(rw_dll), "source", str(orig_dll), "--csharp", "9", "--sanitize-names", "--unity-compat", "-o", str(rt_src)],
            "decompile",
        )

        # 3. Recompile decompiled C# into RoundTripped.dll.
        rt_proj_dir = tmp_dir / "rt_build"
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
        run([dn, "build", str(rt_proj), "-c", "Release", "--nologo"], "recompile")
        rt_dll = rt_proj_dir / "bin" / "Release" / "netstandard2.1" / "OracleCorpusRT.dll"

        # 4. Execute side-by-side semantic comparison.
        run([dn, str(runner_dll), str(orig_dll), str(rt_dll)], "compare")
        return 0
    finally:
        if not keep_temp:
            shutil.rmtree(tmp_dir, ignore_errors=True)
        else:
            print(f"kept temp dir: {tmp_dir}")

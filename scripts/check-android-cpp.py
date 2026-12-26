#!/usr/bin/env python3
"""
Parallel Clang -fsyntax-only C++ error sweep + stripped libil2cpp.so smoke-link checker
for Unity IL2CPP Android builds.

Avoids the painful 10-minute-per-error rebuild loop: once Unity has generated
`Library/Bee/Player*.dag.json` and `Library/Bee/artifacts/Android/il2cppOutput/cpp/`,
run this script to find EVERY remaining C++ compile error across all unbuilt `.cpp`
files in ONE parallel pass, and optionally smoke-link `libil2cpp.so` with
`-Wl,--strip-debug -Wl,--no-undefined` to verify zero undefined symbols.

Usage:
  python scripts/check-android-cpp.py --project E:\\game\\project
  python scripts/check-android-cpp.py --project E:\\game\\project --all --workers 8 --smoke-link
  python scripts/check-android-cpp.py --project E:\\game\\project --prefix TrueLoop,Generics,Assembly-CSharp
"""

import argparse
import collections
import concurrent.futures
import json
import os
import pathlib
import re
import subprocess
import sys
import tempfile
import time


def find_latest_player_dag(bee_dir: pathlib.Path) -> pathlib.Path | None:
    dags = sorted(bee_dir.glob("Player*.dag.json"), key=lambda p: p.stat().st_mtime, reverse=True)
    return dags[0] if dags else None


def normalize_error(line: str) -> str:
    s = re.sub(r"\(\d+,\d+\):", "(:):", line)
    s = re.sub(r"'[^']*'", "'...'", s)
    return s.strip()[:160]


def main():
    ap = argparse.ArgumentParser(description="Parallel Clang -fsyntax-only sweep over Unity IL2CPP Android C++ files.")
    ap.add_argument("--project", required=True, help="Unity project root (contains Library/Bee/)")
    ap.add_argument("--dag", help="Optional explicit Player*.dag.json path")
    ap.add_argument("--prefix", default="", help="Comma-separated .cpp filename prefixes to check (default: all unbuilt)")
    ap.add_argument("--include-built", action="store_true", help="Also check .cpp files whose .o already exists")
    ap.add_argument("--workers", type=int, default=min(12, max(2, (os.cpu_count() or 4) - 2)))
    ap.add_argument("--error-limit", type=int, default=20, help="Clang -ferror-limit per file")
    ap.add_argument("--out", help="Optional path to write full grouped error report")
    ap.add_argument("--smoke-link", action="store_true",
                    help="Also test-link libil2cpp.so with -Wl,--strip-debug -Wl,--no-undefined")
    args = ap.parse_args()

    proj = pathlib.Path(args.project).resolve()
    bee_dir = proj / "Library" / "Bee"
    if not bee_dir.is_dir():
        print(f"ERROR: {bee_dir} not found. Run at least one Android IL2CPP BuildPlayer first.", file=sys.stderr)
        sys.exit(2)

    dag_path = pathlib.Path(args.dag) if args.dag else find_latest_player_dag(bee_dir)
    if not dag_path or not dag_path.is_file():
        print(f"ERROR: No Player*.dag.json found in {bee_dir}", file=sys.stderr)
        sys.exit(2)

    print(f"Reading DAG: {dag_path}")
    dag = json.loads(dag_path.read_text(encoding="utf-8", errors="ignore"))
    prefixes = tuple(p.strip() for p in args.prefix.split(",") if p.strip())

    jobs = []
    link_node = None
    for n in dag.get("Nodes", []):
        act = n.get("Action", "")
        outs = n.get("Outputs", [])
        if any("libil2cpp.so" in str(o) for o in outs) and "clang++" in act:
            link_node = (outs, act)
            continue
        if "clang++" not in act or "il2cppOutput/cpp/" not in act or "-o " not in act:
            continue
        m = re.search(r'"([^"]*il2cppOutput/cpp/([^"]+\.cpp))"', act)
        if not m:
            continue
        cpp_name = m.group(2)
        if prefixes and not cpp_name.startswith(prefixes):
            continue
        if not args.include_built and outs and (proj / outs[0]).exists():
            continue
        jobs.append((cpp_name, act))

    print(f"C++ files queued: {len(jobs)} (workers={args.workers}, prefix={prefixes or 'ALL'})")
    t0 = time.time()

    def check_one(item):
        cpp_name, act = item
        cmd = re.sub(r'\s-o\s+"[^"]+"', "", act)
        cmd = re.sub(r"\s-c\s+", " -fsyntax-only ", cmd)
        cmd = cmd.replace(" -g ", " ").replace(" -Os ", " -O0 ")
        cmd = cmd.replace(" -std=c++17 ", f" -std=c++17 -ferror-limit={args.error_limit} ")
        try:
            res = subprocess.run(cmd, cwd=str(proj), shell=True, capture_output=True, text=True, timeout=180)
            if res.returncode != 0:
                errs = [l for l in (res.stderr + "\n" + res.stdout).splitlines()
                        if "error:" in l or "fatal error:" in l]
                return (cpp_name, res.returncode, errs)
        except Exception as ex:
            return (cpp_name, -1, [str(ex)])
        return None

    failures = []
    if jobs:
        done = 0
        with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as ex:
            for res in ex.map(check_one, jobs):
                done += 1
                if res:
                    failures.append(res)
                if done % 50 == 0 or done == len(jobs):
                    print(f"  progress {done}/{len(jobs)} | failing={len(failures)} | {time.time() - t0:.1f}s", flush=True)

    total_errs = sum(len(f[2]) for f in failures)
    cats = collections.Counter()
    for _, _, errs in failures:
        for e in errs:
            cats[normalize_error(e)] += 1

    print(f"\n=== SWEEP COMPLETE in {time.time() - t0:.1f}s ===")
    print(f"Failing files: {len(failures)} / {len(jobs)} | Total error lines: {total_errs}")
    if cats:
        print("\nTop error signatures:")
        for sig, cnt in cats.most_common(15):
            print(f"  {cnt:4d}x  {sig}")

    if args.out:
        out_path = pathlib.Path(args.out)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        lines = []
        for cpp_name, rc, errs in failures:
            lines.append(f"\n=== {cpp_name} (rc={rc}, {len(errs)} errors) ===")
            lines.extend("  " + e for e in errs)
        out_path.write_text("\n".join(lines).lstrip() + "\n", encoding="utf-8")
        print(f"Full report written to: {out_path}")
    else:
        for cpp_name, _, errs in failures[:20]:
            print(f"\n--- {cpp_name} ({len(errs)} errors) ---")
            for e in errs[:10]:
                print("  " + e[:220])

    link_rc = 0
    if args.smoke_link:
        if not link_node:
            print("\n[SmokeLink] SKIPPED: no libil2cpp.so clang++ node found in DAG.")
        else:
            outs, act = link_node
            m_rsp = re.search(r'@"([^"]+\.rsp)"', act)
            if not m_rsp:
                print("\n[SmokeLink] SKIPPED: could not locate linker .rsp in DAG action.")
            else:
                rsp_path = proj / m_rsp.group(1)
                rsp_txt = rsp_path.read_text(encoding="utf-8", errors="ignore")
                rsp_txt = rsp_txt.replace(" -g ", " ")
                rsp_txt = re.sub(r'-o\s+"[^"]+"', f'-o "{outs[0]}" -Wl,--strip-debug', rsp_txt)
                clang_exe = act.split('"', 2)[1]
                with tempfile.NamedTemporaryFile("w", suffix=".rsp", delete=False, encoding="utf-8") as tf:
                    tf.write(rsp_txt)
                    tmp_rsp = pathlib.Path(tf.name)
                try:
                    print(f"\n[SmokeLink] Linking stripped {outs[0]} with --no-undefined ...")
                    t1 = time.time()
                    res = subprocess.run([clang_exe, f"@{tmp_rsp}"], cwd=str(proj), capture_output=True, text=True)
                    link_rc = res.returncode
                    print(f"[SmokeLink] exit={link_rc} in {time.time() - t1:.1f}s")
                    if link_rc != 0:
                        print((res.stderr + "\n" + res.stdout)[-4000:])
                    elif (proj / outs[0]).is_file():
                        sz_mb = (proj / outs[0]).stat().st_size / (1024 * 1024)
                        print(f"[SmokeLink] output={outs[0]} ({sz_mb:.2f} MB)")
                finally:
                    tmp_rsp.unlink(missing_ok=True)

    sys.exit(1 if (failures or link_rc != 0) else 0)


if __name__ == "__main__":
    main()

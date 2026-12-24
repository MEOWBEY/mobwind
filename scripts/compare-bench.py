#!/usr/bin/env python3
"""Compare two mobwind/rewind benchmark runs (recovery-report.tsv + optional bench log).

Usage:
  python scripts/compare-bench.py <base-dir> <new-dir> [--base-log <log>] [--new-log <log>] [--top 15]
"""
from __future__ import annotations

import argparse
import json
import re
from collections import Counter
from pathlib import Path


def load_report(run_dir: Path) -> dict[str, tuple[str, str]]:
    report = run_dir / "recovery-report.tsv"
    if not report.exists():
        raise FileNotFoundError(f"missing {report}")
    rows: dict[str, tuple[str, str]] = {}
    for line in report.read_text(encoding="utf-8", errors="replace").splitlines():
        parts = line.split("\t")
        if len(parts) >= 3:
            rows[parts[1]] = (parts[0], parts[2])
    return rows


def read_text(path: Path) -> str:
    raw = path.read_bytes()
    if raw[:2] in (b"\xff\xfe", b"\xfe\xff"):
        return raw.decode("utf-16", errors="replace")
    return raw.decode("utf-8", errors="replace")


def parse_log(log_path: Path | None) -> dict[str, object]:
    if log_path is None or not log_path.exists():
        return {}
    text = read_text(log_path)
    info: dict[str, object] = {}
    if m := re.search(
        r"method bodies:\s*(\d+)\s*with native code,\s*(\d+)\s*recovered completely,\s*(\d+)\s*with gaps.*?,\s*(\d+)\s*left as stubs\s*\((\d+)\s*ms\)",
        text,
    ):
        info["total"] = int(m.group(1))
        info["complete"] = int(m.group(2))
        info["gaps"] = int(m.group(3))
        info["stubs"] = int(m.group(4))
        info["recover_ms"] = int(m.group(5))
    if m := re.search(
        r"generic definitions:\s*(\d+).*?,\s*(\d+)\s*of them recovered completely,\s*(\d+)\s*with gaps",
        text,
    ):
        info["generic_total"] = int(m.group(1))
        info["generic_complete"] = int(m.group(2))
        info["generic_gaps"] = int(m.group(3))
    if m := re.search(r"WALL_SEC=([0-9.]+)", text):
        info["wall_sec"] = float(m.group(1))
    info["warnings"] = sum(1 for line in text.splitlines() if re.search(r"\bwarning\b", line, re.IGNORECASE))
    return info


def gap_clusters(rows: dict[str, tuple[str, str]]) -> tuple[Counter[str], Counter[str]]:
    total: Counter[str] = Counter()
    pure: Counter[str] = Counter()
    for status, detail in rows.values():
        if status != "gaps":
            continue
        uniq: set[str] = set()
        for raw in detail.split(" | "):
            s = raw.strip()
            if not s or "native operation left in the code" in s:
                continue
            s = re.sub(r"%\d+\s+\w+", "%N", s)
            s = re.sub(r"0x[0-9A-Fa-f]+", "0xH", s)
            uniq.add(s[:90])
        for u in uniq:
            total[u] += 1
        if len(uniq) == 1:
            pure[next(iter(uniq))] += 1
    return total, pure


def main() -> int:
    ap = argparse.ArgumentParser(description="Compare two mobwind benchmark runs.")
    ap.add_argument("base_dir", type=Path)
    ap.add_argument("new_dir", type=Path)
    ap.add_argument("--base-log", type=Path, default=None)
    ap.add_argument("--new-log", type=Path, default=None)
    ap.add_argument("--top", type=int, default=15)
    ap.add_argument("--json-out", type=Path, default=None)
    args = ap.parse_args()

    base = load_report(args.base_dir)
    new = load_report(args.new_dir)
    base_log = parse_log(args.base_log)
    new_log = parse_log(args.new_log)

    cleared = sorted(k for k in base if k not in new)
    regressed = sorted(k for k in new if k not in base and new[k][0] in ("gaps", "not emitted"))
    tot, pure = gap_clusters(new)

    print(f"Base: {args.base_dir} ({len(base)} incomplete)")
    print(f"New:  {args.new_dir} ({len(new)} incomplete)")
    if base_log and new_log and "total" in base_log and "total" in new_log:
        b_pct = 100.0 * int(base_log["complete"]) / int(base_log["total"])
        n_pct = 100.0 * int(new_log["complete"]) / int(new_log["total"])
        print(
            f"Recovery: {base_log['complete']}/{base_log['total']} ({b_pct:.2f}%) -> "
            f"{new_log['complete']}/{new_log['total']} ({n_pct:.2f}%) "
            f"[delta: {int(new_log['complete']) - int(base_log['complete']):+d}]"
        )
        print(
            f"Gaps/Stubs: {base_log['gaps']}/{base_log['stubs']} -> {new_log['gaps']}/{new_log['stubs']} | "
            f"Warnings: {new_log.get('warnings', 0)}"
        )
        if "recover_ms" in base_log and "recover_ms" in new_log:
            b_s = int(base_log["recover_ms"]) / 1000.0
            n_s = int(new_log["recover_ms"]) / 1000.0
            ratio = n_s / b_s if b_s > 0 else 0.0
            print(f"Recover time: {b_s:.1f}s -> {n_s:.1f}s ({ratio:.2f}x)")

    print(f"\nCleared: {len(cleared)} | Regressed: {len(regressed)}")
    if regressed:
        print("\n=== REGRESSIONS ===")
        for k in regressed[:25]:
            print(f"  [{new[k][0]}] {k} | {new[k][1][:100]}")

    print(f"\n=== TOP {args.top} GAP CLUSTERS (NEW) ===")
    for sig, cnt in tot.most_common(args.top):
        print(f"  {cnt:3d} total ({pure[sig]:2d} pure): {sig}")

    if args.json_out:
        payload = {
            "base_incomplete": len(base),
            "new_incomplete": len(new),
            "cleared_count": len(cleared),
            "regressed_count": len(regressed),
            "regressed": [{"method": k, "status": new[k][0], "detail": new[k][1]} for k in regressed],
            "base_log": base_log,
            "new_log": new_log,
            "top_clusters": [{"signature": sig, "total": cnt, "pure": pure[sig]} for sig, cnt in tot.most_common(args.top)],
        }
        args.json_out.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

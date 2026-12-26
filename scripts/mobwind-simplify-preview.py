#!/usr/bin/env python3
"""
Safe C# readability simplifier inspired by BetterCpp2IL's CSharpAstSimplifier.cs.

Defaults to --dry-run so you can review exact counts & sample diffs before applying.
Only performs strictly semantics-preserving rewrites:
  1. InlineReturnValues:  "<type> <var> = <expr>;\nreturn <var>;" -> "return <expr>;"
     (only when <var> is a freshly declared local on the preceding line, never a field/ref).
  2. InvertEmptyIfElse:   "if (<cond>) { } else { <body> }" -> "if (!(<cond>)) { <body> }"

Usage:
  python scripts/mobwind-simplify-preview.py --scripts E:\\path\\to\\Assembly-CSharp
  python scripts/mobwind-simplify-preview.py --scripts E:\\path\\to\\Assembly-CSharp --apply
"""

from __future__ import annotations

import argparse
import collections
import json
import pathlib
import re
import sys

# Matches strictly declared local right before returning it:
#   int num = expr;
#   return num;
DECL_RET_RX = re.compile(
    r"^([ \t]*)(?!return\b|ref\b|out\b|const\b|static\b|public\b|private\b|internal\b|protected\b)"
    r"([A-Za-z_][A-Za-z0-9_<>\[\],\.\? ]+?)\s+([a-z_][A-Za-z0-9_]*)\s*=\s*([^;\r\n]+);\r?\n"
    r"\1return\s+\3\s*;",
    re.M,
)

# Matches empty-then branch with else block (single-line safe check)
EMPTY_IF_ELSE_RX = re.compile(
    r"\bif\s*\(([^()\r\n]+)\)\s*\{\s*\}\s*else\s*\{",
)


def simplify_text(text: str) -> tuple[str, dict[str, int], list[str]]:
    counts: dict[str, int] = collections.Counter()
    samples: list[str] = []

    def _repl_decl_ret(m: re.Match[str]) -> str:
        indent, typ, var, expr = m.group(1), m.group(2).strip(), m.group(3), m.group(4).strip()
        # Skip suspicious types or expressions containing stackalloc / ref / out / assignment
        if any(tok in expr for tok in ("stackalloc", "ref ", "out ", "default;", "=>")):
            return m.group(0)
        if typ in ("var", "using", "await", "if", "else", "while", "for", "foreach"):
            return m.group(0)
        if "=" in expr and "==" not in expr and "!=" not in expr and "<=" not in expr and ">=" not in expr:
            return m.group(0)
        counts["inline_decl_return"] += 1
        if len(samples) < 5:
            samples.append(f"{typ} {var} = {expr[:60]}; return {var};  =>  return {expr[:60]};")
        return f"{indent}return {expr};"

    new_text = DECL_RET_RX.sub(_repl_decl_ret, text)

    def _repl_empty_if(m: re.Match[str]) -> str:
        cond = m.group(1).strip()
        counts["invert_empty_if_else"] += 1
        if len(samples) < 8:
            samples.append(f"if ({cond}) {{}} else {{ ... }}  =>  if (!({cond})) {{ ... }}")
        return f"if (!({cond})) {{"

    new_text = EMPTY_IF_ELSE_RX.sub(_repl_empty_if, new_text)
    return new_text, counts, samples


def main() -> int:
    ap = argparse.ArgumentParser(description="Safe BetterCpp2IL-style C# readability simplifier")
    ap.add_argument("--scripts", required=True, help="Directory of .cs files")
    ap.add_argument("--apply", action="store_true", help="Write changes to disk (default is dry-run)")
    ap.add_argument("--json", help="Optional JSON report path")
    args = ap.parse_args()

    root = pathlib.Path(args.scripts)
    if not root.is_dir():
        print(f"ERROR: directory not found: {root}", file=sys.stderr)
        return 2

    totals: collections.Counter[str] = collections.Counter()
    files_changed = 0
    all_samples: list[str] = []

    for f in sorted(root.rglob("*.cs")):
        orig = f.read_text(encoding="utf-8", errors="ignore")
        updated, counts, samples = simplify_text(orig)
        if updated != orig:
            files_changed += 1
            for k, v in counts.items():
                totals[k] += v
            for s in samples:
                if len(all_samples) < 20:
                    all_samples.append(f"{f.relative_to(root).as_posix()}: {s}")
            if args.apply:
                f.write_text(updated, encoding="utf-8")

    mode = "APPLIED" if args.apply else "DRY-RUN"
    report = {"mode": mode, "files_changed": files_changed, "totals": dict(totals), "samples": all_samples}
    if args.json:
        pathlib.Path(args.json).write_text(json.dumps(report, indent=2), encoding="utf-8")

    print(f"=== MOBWIND SIMPLIFY PREVIEW ({mode}) ===")
    print(f"  files_changed:          {files_changed}")
    for k, v in sorted(totals.items()):
        print(f"  {k:24s} {v}")
    if all_samples:
        print("\n=== SAMPLES ===")
        for s in all_samples[:12]:
            print(f"  {s}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

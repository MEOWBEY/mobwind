#!/usr/bin/env python3
"""
Pre-Unity structural, stale-read, and AST-cleanup auditor for mobwind C# outputs.

Inspired by il2csharp's validate_corpus.py + scan_stale.py and BetterCpp2IL's
CSharpAstSimplifier.cs. Runs with zero external dependencies (stdlib only)
before opening Unity.

Checks:
  1. Structural sanity: unmatched braces, duplicate/missing goto labels, empty call args.
  2. Stale-read risk: repeated read of the same obj.field across a store/call with no reassignment.
  3. Unresolved / stub audit: /* extern ... */, NotImplementedException, throw null;.
  4. Safe AST cleanup opportunities: empty if/else, redundant return temp, nested single-if.

Usage:
  python scripts/scan-stale-and-decls.py --scripts E:\\path\\to\\Assets\\Scripts\\Assembly-CSharp
  python scripts/scan-stale-and-decls.py --scripts ... --json report.json --strict
"""

from __future__ import annotations

import argparse
import collections
import json
import pathlib
import re
import sys

# Structural patterns
LABEL_DEF_RX = re.compile(r"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*:(?!:)")
GOTO_RX = re.compile(r"\bgoto\s+(?!case\b|default\b)([A-Za-z_][A-Za-z0-9_]*)\s*;")
EMPTY_ARG_RX = re.compile(r"[(,]\s*,")
EXTERN_RX = re.compile(r"/\*\s*extern(?::|\s|_)[^*]*\*/")
NOT_IMPL_RX = re.compile(r"\bthrow\s+new\s+(?:System\.)?NotImplementedException\b")
THROW_NULL_RX = re.compile(r"^\s*throw\s+null\s*;\s*$", re.M)

# BetterCpp2IL-inspired AST cleanup opportunity patterns
EMPTY_IF_ELSE_RX = re.compile(r"\bif\s*\([^)]+\)\s*\{\s*\}\s*else\s*\{", re.S)
REDUNDANT_RET_RX = re.compile(
    r"\b([A-Za-z_][A-Za-z0-9_]*)\s*=\s*[^;{}]+;\s*return\s+\1\s*;"
)
NESTED_IF_RX = re.compile(
    r"\bif\s*\([^)]+\)\s*\{\s*if\s*\([^)]+\)\s*\{"
)

# Stale-read heuristic: simple dotted field read inside a short window across a store/call
SIMPLE_READ_RX = re.compile(r"\b([A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*)\b")
STORE_OR_CALL_RX = re.compile(r"(?<![=!<>])=(?!=)|[A-Za-z_][A-Za-z0-9_]*\s*\(")

CS_KEYWORDS = {
    "default", "case", "public", "private", "protected", "internal",
    "get", "set", "add", "remove", "http", "https", "base", "this",
}


def strip_strings_and_comments(text: str) -> str:
    """Replace string/char literals and comments with whitespace, keeping newlines."""
    out: list[str] = []
    i = 0
    n = len(text)
    while i < n:
        c = text[i]
        nxt = text[i + 1] if i + 1 < n else ""
        if c == "/" and nxt == "/":
            end = text.find("\n", i)
            if end == -1:
                break
            out.append("\n")
            i = end + 1
        elif c == "/" and nxt == "*":
            end = text.find("*/", i + 2)
            if end == -1:
                end = n
            out.append("\n" * text[i:end].count("\n"))
            i = end + 2
        elif c == "@" and nxt == '"':
            i += 2
            while i < n:
                if text[i] == '"':
                    if i + 1 < n and text[i + 1] == '"':
                        i += 2
                        continue
                    i += 1
                    break
                if text[i] == "\n":
                    out.append("\n")
                i += 1
            out.append('""')
        elif c in ('"', "'"):
            quote = c
            i += 1
            while i < n:
                if text[i] == "\\":
                    i += 2
                    continue
                if text[i] == "\n":
                    out.append("\n")
                if text[i] == quote:
                    i += 1
                    break
                i += 1
            out.append(quote + quote)
        else:
            out.append(c)
            i += 1
    return "".join(out)


def scan_file(path: pathlib.Path, root: pathlib.Path) -> dict:
    raw = path.read_text(encoding="utf-8", errors="ignore")
    clean = strip_strings_and_comments(raw)
    rel = path.relative_to(root).as_posix()

    issues: dict[str, int] = collections.Counter()
    samples: list[str] = []

    # 1. Brace balance
    brace_depth = 0
    min_depth = 0
    for ch in clean:
        if ch == "{":
            brace_depth += 1
        elif ch == "}":
            brace_depth -= 1
            if brace_depth < min_depth:
                min_depth = brace_depth
    if brace_depth != 0 or min_depth < 0:
        issues["unbalanced_braces"] += 1
        samples.append(f"{rel}: unbalanced braces (final={brace_depth}, min={min_depth})")

    # 2. Goto / label integrity (scoped per method-level brace depth <= 2)
    labels: collections.Counter[str] = collections.Counter()
    gotos: set[str] = set()
    lines = clean.splitlines()
    depth = 0
    def _flush_scope():
        for lbl, cnt in labels.items():
            if cnt > 1:
                issues["duplicate_label"] += cnt - 1
                if len(samples) < 5:
                    samples.append(f"{rel}: duplicate label '{lbl}' ({cnt}x)")
        for target in gotos:
            if target not in labels:
                issues["missing_goto_label"] += 1
                if len(samples) < 5:
                    samples.append(f"{rel}: missing goto label '{target}'")
        labels.clear()
        gotos.clear()

    for line in lines:
        m = LABEL_DEF_RX.match(line)
        if m and m.group(1) not in CS_KEYWORDS and " ? " not in line:
            labels[m.group(1)] += 1
        for gm in GOTO_RX.finditer(line):
            gotos.add(gm.group(1))
        depth += line.count("{") - line.count("}")
        if depth <= 1 and (labels or gotos):
            _flush_scope()
    if labels or gotos:
        _flush_scope()

    # 3. Empty call arguments
    for lineno, line in enumerate(lines, 1):
        if EMPTY_ARG_RX.search(line):
            s = line.strip()
            if not s.startswith("[") and "for (" not in s and "for(" not in s:
                issues["empty_arg"] += 1
                if len(samples) < 5:
                    samples.append(f"{rel}:{lineno}: empty arg '{s[:80]}'")

    # 4. Unresolved & stub markers (on raw text to see /* extern ... */)
    issues["extern_comments"] += len(EXTERN_RX.findall(raw))
    issues["not_implemented"] += len(NOT_IMPL_RX.findall(clean))
    issues["throw_null"] += len(THROW_NULL_RX.findall(clean))

    # 5. BetterCpp2IL-inspired AST cleanup opportunities
    issues["opt_empty_if_else"] += len(EMPTY_IF_ELSE_RX.findall(clean))
    issues["opt_redundant_ret_temp"] += len(REDUNDANT_RET_RX.findall(clean))
    issues["opt_nested_single_if"] += len(NESTED_IF_RX.findall(clean))

    # 6. Stale-read heuristic (same obj.field read, then store/call, then read again within 6 lines)
    last_read: dict[str, int] = {}
    mutated_since: dict[str, bool] = {}
    for lineno, line in enumerate(lines, 1):
        s = line.strip()
        if not s or s in ("{", "}"):
            if s == "}":
                last_read.clear()
                mutated_since.clear()
            continue
        if s.startswith("return ") and ";" in s:
            last_read.clear()
            mutated_since.clear()
            continue
        has_mut = bool(STORE_OR_CALL_RX.search(s))
        reads = set(SIMPLE_READ_RX.findall(s))
        for r in reads:
            if r.startswith(("System.", "UnityEngine.", "Mathf.", "Math.", "string.")):
                continue
            prev_ln = last_read.get(r)
            if prev_ln is not None and 0 < (lineno - prev_ln) <= 6 and mutated_since.get(r, False):
                issues["stale_read_risk"] += 1
                mutated_since[r] = False
            last_read[r] = lineno
            if not has_mut:
                mutated_since[r] = False
        if has_mut:
            # Skip marking a field mutated on its own simple assignment LHS
            for k in list(last_read.keys()):
                if lineno - last_read[k] <= 6:
                    if not s.startswith(k + " ="):
                        mutated_since[k] = True

    return {"issues": issues, "samples": samples}


def main() -> int:
    ap = argparse.ArgumentParser(description="Pre-Unity structural, stale-read, and AST-cleanup auditor")
    ap.add_argument("--scripts", required=True, help="Directory containing .cs files to scan")
    ap.add_argument("--metadata", help="Optional global-metadata.dat for type-coverage diff")
    ap.add_argument("--assembly", help="Assembly filename (e.g. Assembly-CSharp.dll) when using --metadata")
    ap.add_argument("--json", help="Optional path to write full JSON report")
    ap.add_argument("--top", type=int, default=15, help="Top files to display")
    ap.add_argument("--strict", action="store_true", help="Exit 1 on any structural issue")
    args = ap.parse_args()

    root = pathlib.Path(args.scripts)
    if not root.is_dir():
        print(f"ERROR: directory not found: {root}", file=sys.stderr)
        return 2

    cs_files = sorted(root.rglob("*.cs"))
    totals: collections.Counter[str] = collections.Counter()
    by_file: collections.Counter[str] = collections.Counter()
    all_samples: list[str] = []

    for f in cs_files:
        res = scan_file(f, root)
        for k, v in res["issues"].items():
            if v:
                totals[k] += v
                if k in ("unbalanced_braces", "duplicate_label", "missing_goto_label", "empty_arg", "stale_read_risk"):
                    by_file[f.relative_to(root).as_posix()] += v
        all_samples.extend(res["samples"])

    structural_keys = ("unbalanced_braces", "duplicate_label", "missing_goto_label", "empty_arg")
    structural_total = sum(totals[k] for k in structural_keys)

    decl_diff = None
    if args.metadata:
        meta_path = pathlib.Path(args.metadata)
        if meta_path.is_file():
            sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
            import importlib.util
            spec = importlib.util.spec_from_file_location("probe_metadata", pathlib.Path(__file__).resolve().parent / "probe-metadata.py")
            if spec and spec.loader:
                pm = importlib.util.module_from_spec(spec)
                spec.loader.exec_module(pm)
                info = pm.probe(meta_path, args.assembly)
                meta_types = sum(m["type_count"] for m in info["modules"].values())
                # Count C# type declarations across scanned files
                cs_type_rx = re.compile(r"\b(?:class|struct|interface|enum|record)\s+[A-Za-z_][A-Za-z0-9_]*")
                cs_types = sum(len(cs_type_rx.findall(strip_strings_and_comments(f.read_text(encoding="utf-8", errors="ignore")))) for f in cs_files)
                decl_diff = {
                    "metadata_version": info["metadata_version"],
                    "matched_modules": list(info["modules"].keys()),
                    "metadata_types": meta_types,
                    "recovered_cs_type_decls": cs_types,
                    "coverage_ratio": round(cs_types / meta_types, 4) if meta_types else None,
                }

    report = {
        "root": str(root),
        "files_scanned": len(cs_files),
        "structural_errors": structural_total,
        "totals": dict(totals),
        "decl_diff": decl_diff,
        "samples": all_samples[:50],
        "top_files": by_file.most_common(args.top),
    }

    if args.json:
        pathlib.Path(args.json).write_text(json.dumps(report, indent=2), encoding="utf-8")

    print(f"=== SCAN STALE & STRUCTURAL ({len(cs_files)} .cs files) ===")
    print(f"  structural_errors:        {structural_total}")
    for k in ("unbalanced_braces", "duplicate_label", "missing_goto_label", "empty_arg"):
        print(f"    {k:24s} {totals[k]}")
    print(f"  stale_read_risk:          {totals['stale_read_risk']}")
    print(f"  extern_comments:          {totals['extern_comments']}")
    print(f"  not_implemented:          {totals['not_implemented']}")
    print(f"  throw_null:               {totals['throw_null']}")
    print("  AST cleanup opportunities (BetterCpp2IL-style):")
    for k in ("opt_empty_if_else", "opt_redundant_ret_temp", "opt_nested_single_if"):
        print(f"    {k:24s} {totals[k]}")

    if decl_diff:
        print("\n=== METADATA DECL COVERAGE DIFF ===")
        print(f"  modules:                  {', '.join(decl_diff['matched_modules'])}")
        print(f"  metadata_types:           {decl_diff['metadata_types']}")
        print(f"  recovered_cs_type_decls:  {decl_diff['recovered_cs_type_decls']}")
        if decl_diff["coverage_ratio"] is not None:
            print(f"  coverage_ratio:           {decl_diff['coverage_ratio'] * 100:.2f}%")

    if all_samples:
        print("\n=== STRUCTURAL SAMPLES ===")
        for s in all_samples[:20]:
            print(f"  {s}")

    if by_file:
        print(f"\n=== TOP {min(args.top, len(by_file))} FILES ===")
        for rel, cnt in by_file.most_common(args.top):
            print(f"  {cnt:4d}  {rel}")

    if args.strict and structural_total > 0:
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

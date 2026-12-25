#!/usr/bin/env python3
"""
Generate a game-agnostic, importance-ranked Recovery Map for humans and LLMs
working on a mobwind / Rewind-IL2CPP decompiled project.

Inputs:
  - <out_dir>/gap-bundle.json  (recommended; produced by build-gap-bundle.py)
    or <out_dir>/recovery-report.tsv
  - Optional --cs-dir <dir>    (exported C# source tree, for fan-in counts,
                                __Rewind.* marker audit, and exact file:line links)

Outputs (written into <out_dir> or --out-dir):
  - recovery-map.json   Structured map with priority scores, tiers, verdicts,
                        blast-radius groups, fan-in counts, and file links.
  - RECOVERY-MAP.md     Human/LLM guide with Mermaid roadmap, "works without it?"
                        guidance, top shared blockers, and compile-readiness summary.
"""

from __future__ import annotations

import argparse
import json
import os
import re
from collections import Counter, defaultdict
from pathlib import Path

# Universal Unity/C# lifecycle & architecture signals (not game-specific).
LIFECYCLE_METHODS = {
    "Awake", "Start", "OnEnable", "OnDisable", "OnDestroy", "OnApplicationQuit",
    "OnApplicationPause", "OnApplicationFocus", "Update", "FixedUpdate", "LateUpdate",
    "Main", ".cctor", ".ctor",
}
CORE_NAME_HINTS = (
    "Install", "Configure", "Initialize", "Init", "Bootstrap", "Setup",
    "Save", "Load", "Migrate", "Serialize", "Deserialize", "Parse",
    "Grant", "Claim", "Buy", "Purchase", "Unlock", "Reward", "Commit",
    "Resolve", "Dispatch", "Handle", "Execute", "RunAsync", "Create",
)
LOW_IMPACT_WORDS = {
    "fx", "vfx", "sfx", "audio", "sound", "music", "anim", "animator", "tween",
    "shake", "flash", "glow", "pulse", "burst", "bounce", "spark", "particle",
    "trail", "silhouette", "emote", "bubble", "toast", "banner", "juice", "feel",
    "coach", "tooltip", "art", "pose", "dress", "theme", "mood", "color", "tint",
    "icon", "sprite", "shader", "debug", "telemetry", "analytics", "showcase", "tour",
}
COMMON_GENERIC_NAMES = {
    "Dispose", "Load", "Save", "Step", "Bind", "Open", "Close", "Reset",
    "Write", "Read", "Clear", "Refresh", "Follow", "Update", "Start", "Stop",
    "Run", "Show", "Hide", "Play", "Build", "Init", "Apply", "Check", "MoveNext",
    "SetStateMachine", "ToString", "Equals", "GetHashCode",
}
WORD_SPLIT_RE = re.compile(r"[A-Z]+(?=[A-Z][a-z]|\d|\W|$)|[A-Z]?[a-z]+|\d+")


def has_low_impact_word(text: str) -> bool:
    return any(w.lower() in LOW_IMPACT_WORDS for w in WORD_SPLIT_RE.findall(text))
CATEGORY_BASE_WEIGHT = {
    "aggregate_scalar_operand": 42,
    "unidentified_native": 28,
    "eh_multi_entry": 26,
    "eh_handler_reached": 24,
    "store_no_typed_base": 22,
    "load_no_typed_base": 18,
    "indirect_call": 18,
    "memcpy_untranslated": 16,
    "interface_entry": 16,
    "frame_value_as_data": 14,
    "isinst_untranslated": 14,
    "object_not_kept": 12,
    "indexed_stack_access": 12,
    "reference_snapshot": 10,
    "stack_object_larger": 10,
    "paired_aggregate_return": 10,
    "klass_as_data": 8,
    "get_instance_field_ptr": 10,
    "write_instance_field_ptr": 12,
    "wider_getter_read": 8,
    "ref_over_fields": 6,
    "half_reference": 6,
    "array_address_as_data": 6,
    "fieldinfo_as_data": 6,
    "statics_as_data": 6,
    "reference_byte_access": 6,
    "undefined_value": 4,
    "other": 10,
}

MARKER_RE = re.compile(r"\b(__Rewind\.(?:Opaque|Note|Reference|Effect|Stub)\w*)\b")
CALL_IDENT_RE = re.compile(r"\b([A-Za-z_][A-Za-z0-9_]*)\s*\(")
CS_METHOD_DEF_RE = re.compile(r"\b([A-Za-z_][A-Za-z0-9_]*)\s*\(")

# Universal Play Mode runtime traps confirmed across Unity 6 IL2CPP recoveries.
RUNTIME_TRAP_RULES = [
    ("ref_raw_ptr", r"\bref\s+\*\(\s*[A-Za-z_][\w.<>,\[\]?]*\s*\*", "CRITICAL", "JIT InvalidProgramException (raw-pointer ref ternary/return)"),
    ("enumerator_ptr_dispose", r"Enumerator\s*\*\)\s*\(&", "CRITICAL", "Stack corruption / main-thread spin on Enumerator.Dispose"),
    ("padding_undefined", r'__rewind_native_padding_[0-9A-Za-z_]+\s*=\s*(?:\([^)]+\)\s*)?__Rewind\.Opaque<[^>]+>\s*\(\s*"__undefined\(\)"\s*\)', "HIGH", "Throws NotSupportedException when struct is built/stepped (auto-zeroed by --unity-compat)"),
    ("null_receiver_call", r"\(\([A-Za-z_][\w.<>,\[\]]*\)\s*null\)\.", "HIGH", "Dropped receiver (guaranteed NullReferenceException if reached)"),
    ("originalinvoker", r"\b__originalinvoker\(\)", "HIGH", "Lost local reference (typically inside List/HashSet/Dictionary check)"),
    ("arrayaddress", r"\b__arrayaddress\(\)", "HIGH", "Unrecovered struct/array element address (sort/copy/pose loops)"),
    ("struct_bits", r"\b__struct_bits\(", "MEDIUM", "Packed struct bitfield read (e.g. Color32 / bit-packed flags)"),
    ("objklass_or_interfaceentry", r"\b(?:__objklass|__interfaceentry)\(\)", "HIGH", "Unrecovered runtime type test or interface vtable walk"),
    ("native_0x", r"\b__native_0x[0-9A-Fa-f]+", "HIGH", "Unidentified native helper call (check Interlocked.Exchange / Unity runtime)"),
    ("func_ref_cast", r"__Rewind\.Reference<[^>]+>\(", "MEDIUM", "Untyped int/slot cast to object (watch for dropped Func<T> return values)"),
    ("throw_ex_stack_wipe", r"\bthrow ex\d*;", "LOW", "Direct throw ex; wipes original stack trace (prefer throw; / ExceptionDispatchInfo)"),
]
COMPILED_TRAP_RULES = [(k, re.compile(pat), sev, desc) for k, pat, sev, desc in RUNTIME_TRAP_RULES]


def parse_method_parts(full: str) -> tuple[str, str]:
    """Return (type_name, short_method_name) from a mobwind signature string."""
    no_args = full.split("(", 1)[0]
    if "::" in no_args:
        tpart, mpart = no_args.rsplit("::", 1)
    else:
        tpart, mpart = "", no_args
    # Clean async state machine names like Type/<FooAsync>d__12::MoveNext
    if "/<" in tpart and ">d__" in tpart:
        parent = tpart.split("/<", 1)[0]
        inner = tpart.split("/<", 1)[1].split(">d__", 1)[0]
        return parent, inner
    return tpart, mpart


def load_methods(out_dir: Path) -> tuple[list[dict], list[dict]]:
    bundle = out_dir / "gap-bundle.json"
    if bundle.is_file():
        data = json.loads(bundle.read_text(encoding="utf-8"))
        return data.get("methods", []), data.get("shared_unidentified_native_targets", [])
    tsv = out_dir / "recovery-report.tsv"
    methods = []
    target_counts: Counter[str] = Counter()
    target_samples: dict[str, list[str]] = defaultdict(list)
    if tsv.is_file():
        for line in tsv.read_text(encoding="utf-8", errors="replace").splitlines():
            parts = line.split("\t")
            if len(parts) < 3:
                continue
            status, name, problem_str = parts[0], parts[1], parts[2]
            asm = parts[3] if len(parts) > 3 else ""
            full = parts[4] if len(parts) > 4 else name
            if status in ("clean", "complete", ""):
                continue
            problems = [p.strip() for p in problem_str.split("|") if p.strip()]
            targets = sorted(set(re.findall(r"0x[0-9A-Fa-f]{6,}", problem_str)))
            for t in targets:
                target_counts[t] += 1
                if len(target_samples[t]) < 5:
                    target_samples[t].append(full)
            methods.append({
                "method": full,
                "assembly": asm,
                "status": status,
                "categories": ["other"],
                "reason": problem_str,
                "problems": problems,
                "unidentified_native_targets": targets,
            })
    shared = [
        {"target": t, "caller_count": c, "sample_callers": target_samples[t]}
        for t, c in target_counts.most_common()
    ]
    return methods, shared


def scan_cs_source(cs_dir: Path) -> dict:
    """Scan exported C# files for __Rewind.* markers, syntax warnings, and method fan-in."""
    cs_files = list(cs_dir.rglob("*.cs"))
    marker_counts: Counter[str] = Counter()
    files_with_markers: dict[str, int] = {}
    type_file_index: dict[str, str] = {}
    call_counts: Counter[str] = Counter()
    unbalanced_braces = []
    not_impl_count = 0
    total_lines = 0
    trap_hits: Counter[str] = Counter()
    trap_files: dict[str, set[str]] = defaultdict(set)
    trap_samples: dict[str, list[str]] = defaultdict(list)

    for path in cs_files:
        try:
            text = path.read_text(encoding="utf-8", errors="replace")
        except OSError:
            continue
        rel = str(path.relative_to(cs_dir)).replace("\\", "/")
        total_lines += text.count("\n") + 1
        stem = path.stem
        type_file_index.setdefault(stem, rel)

        # Quick brace sanity check (ignores strings/comments only approximately — heuristic signal).
        opens = text.count("{")
        closes = text.count("}")
        if opens != closes:
            unbalanced_braces.append({"file": rel, "open": opens, "close": closes})

        markers = MARKER_RE.findall(text)
        if markers:
            files_with_markers[rel] = len(markers)
            for m in markers:
                marker_counts[m] += 1

        if "NotImplementedException" in text:
            not_impl_count += text.count("NotImplementedException")

        for tkey, trx, _, _ in COMPILED_TRAP_RULES:
            matches = trx.findall(text)
            if matches:
                trap_hits[tkey] += len(matches)
                trap_files[tkey].add(rel)
                if len(trap_samples[tkey]) < 5:
                    trap_samples[tkey].append(rel)

        # Count identifier call frequency (rough fan-in signal across project).
        for m in CALL_IDENT_RE.finditer(text):
            ident = m.group(1)
            if len(ident) >= 4 and ident[0].isupper():
                call_counts[ident] += 1

    top_marker_files = sorted(files_with_markers.items(), key=lambda kv: -kv[1])[:25]
    return {
        "cs_file_count": len(cs_files),
        "total_lines": total_lines,
        "marker_counts": dict(marker_counts.most_common()),
        "files_with_markers_count": len(files_with_markers),
        "not_implemented_count": not_impl_count,
        "unbalanced_brace_files": unbalanced_braces[:20],
        "unbalanced_brace_count": len(unbalanced_braces),
        "top_marker_files": [{"file": f, "markers": c} for f, c in top_marker_files],
        "runtime_traps": [
            {
                "id": tkey,
                "severity": sev,
                "hits": trap_hits[tkey],
                "files": len(trap_files[tkey]),
                "description": desc,
                "sample_files": trap_samples[tkey],
            }
            for tkey, _, sev, desc in COMPILED_TRAP_RULES
            if trap_hits[tkey] > 0
        ],
        "type_file_index": type_file_index,
        "call_counts": call_counts,
    }


def score_method(m: dict, shared_count: dict[str, int], cs_info: dict | None) -> dict:
    full = m.get("method", "")
    status = m.get("status", "gaps")
    cats = m.get("categories", []) or ["other"]
    problems = m.get("problems", [])
    targets = m.get("unidentified_native_targets", [])
    tpart, mpart = parse_method_parts(full)
    simple_type = tpart.rsplit(".", 1)[-1].split("+", 1)[-1].split("<", 1)[0]

    score = 0
    reasons = []

    # 1. Stubs (not emitted) are hard runtime blockers.
    is_stub = status in ("not emitted", "not_emitted", "stub")
    if is_stub:
        score += 55
        reasons.append("method body not emitted (runtime stub)")

    # 2. Severity of problem categories.
    cat_score = max((CATEGORY_BASE_WEIGHT.get(c, 8) for c in cats), default=8)
    cat_score += min(12, max(0, len(cats) - 1) * 3)
    score += cat_score

    # 3. Shared native target blast radius.
    max_shared = max((shared_count.get(t.lower(), 1) for t in targets), default=0)
    if max_shared >= 10:
        score += 22
        reasons.append(f"calls high-impact shared native target ({max_shared} callers)")
    elif max_shared >= 3:
        score += 12
        reasons.append(f"calls shared native target ({max_shared} callers)")

    # 4. Lifecycle / core data-integrity naming heuristics (generic across Unity/C#).
    is_low_impact_name = has_low_impact_word(tpart) or has_low_impact_word(mpart)
    is_lifecycle = mpart in LIFECYCLE_METHODS or any(mpart.startswith(p) for p in ("Awake", "Start", "Init", "Install", "Migrate"))
    is_core = any(h.lower() in mpart.lower() for h in CORE_NAME_HINTS)

    if is_lifecycle:
        score += 14
        reasons.append("lifecycle/entry method")
    elif is_core:
        score += 10
        reasons.append("core logic/data method")

    # 5. Pure dead undefined leftover is usually safe to inspect quickly or skip.
    is_pure_undef = cats == ["undefined_value"] and all(
        "undefined" in p.lower() for p in problems
    )
    if is_pure_undef and not is_stub:
        score = max(5, score - 18)
        reasons.append("pure undefined register (often unreachable branch)")

    # 6. Visual/FX/debug/polish code typically does not block compiling or core gameplay.
    if is_low_impact_name and not is_stub and max_shared < 5:
        score = max(5, score - 18)
        reasons.append("visual/FX/debug helper (usually non-blocking)")

    # 7. Source fan-in & file link (when --cs-dir is supplied).
    fan_in = None
    source_file = None
    if cs_info is not None:
        if mpart and not mpart.startswith(("get_", "set_", ".")) and mpart not in COMMON_GENERIC_NAMES:
            fan_in = cs_info["call_counts"].get(mpart, 0)
            if fan_in >= 20:
                score += 12
                reasons.append(f"referenced ~{fan_in}x in exported C#")
            elif fan_in >= 5:
                score += 6
                reasons.append(f"referenced ~{fan_in}x in exported C#")
        source_file = cs_info["type_file_index"].get(simple_type)

    score = max(0, min(100, score))

    # Tier & "Can it work without it?" verdict.
    if is_stub or score >= 65:
        tier = "P0"
        verdict = "MUST_FIX"
        if is_stub:
            work_without = "NO — stubbed body; throws or returns default if called."
        elif max_shared >= 5:
            work_without = "NO — fixing its shared native target unlocks multiple methods at once."
        else:
            work_without = "NO — high-risk gap in important control flow/data."
    elif score >= 42:
        tier = "P1"
        verdict = "FIX_IF_BROKEN"
        work_without = "MAYBE — core structure is mostly present; fix if this feature misbehaves or fails to compile."
    elif score >= 24:
        tier = "P2"
        verdict = "FIX_IF_NEEDED"
        work_without = "YES (likely) — localized gap; surrounding logic is intact."
    else:
        tier = "P3"
        verdict = "SAFE_TO_SKIP"
        work_without = "YES — low-impact helper or dead register leftover; safe to skip until polish pass."

    return {
        "method": full,
        "type": tpart,
        "short_name": mpart,
        "assembly": m.get("assembly", ""),
        "status": status,
        "priority_score": score,
        "tier": tier,
        "verdict": verdict,
        "work_without_it": work_without,
        "categories": cats,
        "problem_count": len(problems),
        "problems": problems[:6],
        "unidentified_native_targets": targets,
        "max_shared_target_callers": max_shared,
        "approx_fan_in": fan_in,
        "source_file": source_file,
        "reasons": reasons,
    }


def write_markdown(path: Path, report: dict) -> None:
    s = report["summary"]
    lines = [
        "# Recovery Map & Hand-Recovery Guide",
        "",
        "> Auto-generated, **game-agnostic** priority map produced by `scripts/build-recovery-map.py`.",
        "> Use this to decide **what MUST be fixed**, **what works without touching**, and **which single root fix clears the most methods**.",
        "",
        "## Overview",
        "",
        f"- Source directory: `{report['source_dir']}`",
        f"- Incomplete methods mapped: **{s['total_incomplete']}**",
        f"- Priority tiers: **P0 = {s['tiers'].get('P0', 0)}** | **P1 = {s['tiers'].get('P1', 0)}** | **P2 = {s['tiers'].get('P2', 0)}** | **P3 = {s['tiers'].get('P3', 0)}**",
        f"- Stubs (`not emitted`): **{s['stub_count']}**",
        f"- Unique unidentified native targets: **{s['shared_target_count']}**",
    ]
    if report.get("cs_audit"):
        cs = report["cs_audit"]
        lines.extend([
            f"- Exported C# files scanned: **{cs['cs_file_count']}** (`{cs['total_lines']:,}` lines)",
            f"- Files containing `__Rewind.*` markers: **{cs['files_with_markers_count']}**",
            f"- `NotImplementedException` occurrences: **{cs['not_implemented_count']}**",
            f"- Heuristic brace-mismatch files: **{cs['unbalanced_brace_count']}**",
        ])

    lines.extend([
        "",
        "## Recovery Roadmap",
        "",
        "```mermaid",
        "flowchart LR",
        f'    S["1. Shared Root Targets<br/>({s["shared_target_count"]} unique)"] --> P0["2. P0 Blockers & Stubs<br/>({s["tiers"].get("P0", 0)} methods)"]',
        f'    P0 --> P1["3. P1 Important Logic<br/>({s["tiers"].get("P1", 0)} methods)"]',
        f'    P1 --> P2["4. P2 Localized Gaps<br/>({s["tiers"].get("P2", 0)} methods)"]',
        f'    P2 --> P3["5. P3 Safe-to-Skip / Polish<br/>({s["tiers"].get("P3", 0)} methods)"]',
        "```",
        "",
        "## \"Can It Work Without It?\" Legend",
        "",
        "| Tier | Verdict | Meaning | Action |",
        "|---|---|---|---|",
        "| **P0** | `MUST_FIX` | Stubs (`not emitted`), core entry/lifecycle bugs, or high fan-in shared native targets | Fix **first** — highest leverage & runtime safety |",
        "| **P1** | `FIX_IF_BROKEN` | Important logic with EH/memory/unidentified call gaps | Fix if compile fails or runtime feature misbehaves |",
        "| **P2** | `FIX_IF_NEEDED` | Localized gap; most surrounding logic is intact | Restore on demand while refactoring a subsystem |",
        "| **P3** | `SAFE_TO_SKIP` | Pure dead `undefined` branches, FX/UI polish, or low-impact helpers | Leave alone unless cleaning up the last 1% |",
        "",
    ])

    # Shared root targets (blast radius).
    shared = report["shared_root_targets"][:15]
    if shared:
        lines.extend([
            "## Highest-Leverage Shared Native Targets (Fix 1 → Clear Many)",
            "",
            "| Native Target | Callers | Sample Caller |",
            "|---|---:|---|",
        ])
        for t in shared:
            sample = t["sample_callers"][0] if t["sample_callers"] else ""
            lines.append(f"| `{t['target']}` | {t['caller_count']} | `{sample}` |")
        lines.append("")

    # Namespace / subsystem hotspots.
    lines.extend([
        "## Top Subsystem / Class Hotspots",
        "",
        "| Type / Namespace | Total | P0 | P1 | P2 | P3 |",
        "|---|---:|---:|---:|---:|---:|",
    ])
    for h in report["hotspots"][:15]:
        lines.append(
            f"| `{h['owner']}` | {h['total']} | {h['P0']} | {h['P1']} | {h['P2']} | {h['P3']} |"
        )
    lines.append("")

    # P0 list.
    p0 = [m for m in report["methods"] if m["tier"] == "P0"][:40]
    if p0:
        lines.extend([
            "## P0 — Must Fix First (Top 40)",
            "",
            "| Score | Status | Method | Categories | Why / Works Without It? |",
            "|---:|---|---|---|---|",
        ])
        for m in p0:
            cats = ", ".join(f"`{c}`" for c in m["categories"][:3])
            src_hint = f" ([src]({m['source_file']}))" if m.get("source_file") else ""
            lines.append(
                f"| {m['priority_score']} | `{m['status']}` | `{m['method']}`{src_hint} | {cats} | {m['work_without_it']} |"
            )
        lines.append("")

    # P3 sample.
    p3 = [m for m in report["methods"] if m["tier"] == "P3"][:25]
    if p3:
        lines.extend([
            "## P3 — Safe to Skip / Restore Last (Sample 25)",
            "",
            "| Score | Method | Categories | Note |",
            "|---:|---|---|---|",
        ])
        for m in p3:
            cats = ", ".join(f"`{c}`" for c in m["categories"][:2])
            note = "; ".join(m["reasons"]) if m["reasons"] else "low severity"
            lines.append(f"| {m['priority_score']} | `{m['method']}` | {cats} | {note} |")
        lines.append("")

    if report.get("cs_audit"):
        cs = report["cs_audit"]
        lines.extend([
            "## Exported C# Compile-Readiness Audit",
            "",
            "| Marker | Count |",
            "|---|---:|",
        ])
        for k, v in cs["marker_counts"].items():
            lines.append(f"| `{k}` | {v} |")
        if cs["top_marker_files"]:
            lines.extend([
                "",
                "### Top Files With `__Rewind.*` Markers",
                "",
                "| File | Markers |",
                "|---|---:|",
            ])
            for item in cs["top_marker_files"][:15]:
                lines.append(f"| `{item['file']}` | {item['markers']} |")
        if cs.get("runtime_traps"):
            lines.extend([
                "",
                "### Play Mode Runtime Trap Audit (Universal Scan)",
                "",
                "| Severity | Trap | Hits | Files | Why It Matters | Sample |",
                "|---|---|---:|---:|---|---|",
            ])
            for t in cs["runtime_traps"]:
                sample = f"`{t['sample_files'][0]}`" if t["sample_files"] else ""
                lines.append(f"| **{t['severity']}** | `{t['id']}` | {t['hits']} | {t['files']} | {t['description']} | {sample} |")
        lines.append("")

    path.write_text("\n".join(lines), encoding="utf-8")


def main() -> int:
    ap = argparse.ArgumentParser(description="Build a prioritized, game-agnostic Recovery Map")
    ap.add_argument("out_dir", help="mobwind output directory containing gap-bundle.json or recovery-report.tsv")
    ap.add_argument("--cs-dir", help="Optional exported C# source directory for fan-in and marker audit")
    ap.add_argument("--dest-dir", help="Directory to write recovery-map.json and RECOVERY-MAP.md (defaults to out_dir)")
    args = ap.parse_args()

    out_dir = Path(args.out_dir)
    dest_dir = Path(args.dest_dir) if args.dest_dir else out_dir
    dest_dir.mkdir(parents=True, exist_ok=True)

    raw_methods, shared = load_methods(out_dir)
    shared_count = {t["target"].lower(): t["caller_count"] for t in shared}

    cs_raw = scan_cs_source(Path(args.cs_dir)) if args.cs_dir and Path(args.cs_dir).is_dir() else None

    scored = [score_method(m, shared_count, cs_raw) for m in raw_methods]
    scored.sort(key=lambda x: (-x["priority_score"], x["status"] not in ("not emitted", "not_emitted", "stub"), x["method"]))

    tier_counts = Counter(m["tier"] for m in scored)
    verdict_counts = Counter(m["verdict"] for m in scored)

    hotspot_map: dict[str, Counter[str]] = defaultdict(Counter)
    for m in scored:
        owner = m["type"] or "(global)"
        hotspot_map[owner]["total"] += 1
        hotspot_map[owner][m["tier"]] += 1
    hotspots = [
        {"owner": owner, "total": c["total"], "P0": c["P0"], "P1": c["P1"], "P2": c["P2"], "P3": c["P3"]}
        for owner, c in sorted(hotspot_map.items(), key=lambda kv: (-kv[1]["P0"], -kv[1]["total"]))
    ]

    cs_audit = None
    if cs_raw is not None:
        cs_audit = {k: v for k, v in cs_raw.items() if k not in ("type_file_index", "call_counts")}

    report = {
        "schema_version": 1,
        "source_dir": str(out_dir),
        "cs_dir": str(args.cs_dir) if args.cs_dir else None,
        "summary": {
            "total_incomplete": len(scored),
            "stub_count": sum(1 for m in scored if m["status"] in ("not emitted", "not_emitted", "stub")),
            "shared_target_count": len(shared),
            "tiers": dict(tier_counts),
            "verdicts": dict(verdict_counts),
        },
        "shared_root_targets": shared,
        "hotspots": hotspots[:40],
        "cs_audit": cs_audit,
        "methods": scored,
    }

    json_path = dest_dir / "recovery-map.json"
    md_path = dest_dir / "RECOVERY-MAP.md"
    json_path.write_text(json.dumps(report, indent=2), encoding="utf-8")
    write_markdown(md_path, report)
    print(f"wrote {json_path} ({len(scored)} methods; P0={tier_counts['P0']}, P1={tier_counts['P1']}, P2={tier_counts['P2']}, P3={tier_counts['P3']})")
    print(f"wrote {md_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

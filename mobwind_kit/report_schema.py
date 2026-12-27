"""Unified diagnostic schema builder (`mobwind.report/v1`) aggregating all mobwind outputs."""

from __future__ import annotations

import collections
import json
import pathlib
import re
from datetime import datetime, timezone

from . import SCHEMA_VERSION, __version__

SEVERITY_ORDER = {"P0": 0, "P1": 1, "P2": 2, "P3": 3, "INFO": 4}

REMEDIATION_HINTS = {
    "ref_string_addr": "Guaranteed Clang C++ IL2CPP build error. Run --unity-compat with SelectedLiteralAddressLoad or cast to string directly.",
    "discarded_func_call": "Non-void delegate return value was silently dropped. Assign/use the returned value or inspect ARM64 generic-delegate return slot.",
    "broken_async_finally": "Broken async finally/catch state guard. Verify RewriteAsyncFinallyStateChecks and exception-handler cleanup.",
    "dropped_finally": "Dropped finally block (possible SemaphoreSlim/Monitor deadlock). Inspect original try/finally handler.",
    "event_remove_is_combine": "Event remove accessor mistakenly calls Delegate.Combine instead of Delegate.Remove.",
    "event_add_is_remove": "Event add accessor mistakenly calls Delegate.Remove instead of Delegate.Combine.",
    "raw_constructor": "Inlined or guarded constructor left as FormatterServices.GetUninitializedObject + .ctor. Check ConstructorFolding.",
    "stack_check_fail": "Unproved native stack-protector check left in output. Inspect HirBuilder.RuntimeStackGuards.",
    "Memcpy": "Untranslated native memcpy. Check value owner bounds or stack promotion.",
    "native_0x": "Unidentified native runtime helper target. Inspect disassembly slice and add structural shape matcher.",
    "frame": "Unresolved stack frame value used as data. Check HirBuilder.DynamicGenericFrames / interprocedural typing.",
    "load8": "Untyped 8-byte memory load. Check field owner type provenance.",
    "call_indirect": "Indirect virtual/delegate call without resolved target metadata.",
    "CS0617": "Stripped Unity attribute (commonly CreateAssetMenu) — usually resolves automatically inside real Unity.",
    "CS0122": "Inaccessible private/internal BCL member leaked by inlining — check UnityCompatFixes.Members.",
    "CS1061": "Missing internal backing field (e.g. List._items/_size) — check UnityCompatFixes.",
    "CS0103": "Unresolved identifier (e.g. __ldftn or helper stub) — inspect method body.",
}


def _remediation_for(code: str, message: str = "") -> str:
    text = f"{code} {message}"
    for key, hint in REMEDIATION_HINTS.items():
        if key in text:
            return hint
    return "Inspect the diagnostic location and disassembly/context in p0-briefs.md."


def _read_json(path: pathlib.Path) -> dict | list | None:
    if not path.is_file():
        return None
    try:
        return json.loads(path.read_text(encoding="utf-8", errors="replace"))
    except (OSError, json.JSONDecodeError):
        return None


def _normalize_problem(p: str) -> str:
    p = re.sub(r"0x[0-9a-fA-F]+", "0xADDR", p)
    p = re.sub(r"\b\d+\b", "N", p)
    return p[:120]


def build_unified_report(
    out_dir: pathlib.Path,
    *,
    input_path: str = "",
    meta_info: dict | None = None,
    assemblies: list[str] | None = None,
    stages: list[dict] | None = None,
    elapsed_seconds: float = 0.0,
    unity_project: str = "",
    max_diagnostics: int = 1200,
) -> dict:
    """Merge recovery-evidence, recovery-map, compile-check, runtime-bombs, stale/decl, unity-compat, and script-audit."""
    evidence_path = out_dir / "recovery-evidence.jsonl"
    rmap = _read_json(out_dir / "recovery-map.json") or {}
    cc = _read_json(out_dir / "compile-check-report.json") or {}
    bombs = _read_json(out_dir / "runtime-bombs-report.json") or {}
    stale = _read_json(out_dir / "stale-decls-report.json") or {}
    scene_audit = _read_json(out_dir / "scene-script-audit.json") or {}
    ucompat = _read_json(out_dir / "unity-compat-report.json") or {}
    if not ucompat and (out_dir / "src").is_dir():
        agg_passes: collections.Counter[str] = collections.Counter()
        agg_total = 0
        for uc_file in sorted((out_dir / "src").glob("*/unity-compat-report.json")):
            uc_data = _read_json(uc_file)
            if isinstance(uc_data, dict):
                agg_total += int(uc_data.get("total_rewrites") or 0)
                for k, v in (uc_data.get("by_pass") or {}).items():
                    agg_passes[k] += int(v)
        if agg_total > 0 or agg_passes:
            ucompat = {
                "schema": "mobwind.unity-compat/v1",
                "total_rewrites": agg_total,
                "by_pass": dict(agg_passes.most_common()),
            }
    gap_bundle = _read_json(out_dir / "gap-bundle.json") or {}
    reach = _read_json(out_dir / "reachability-report.json") or {}
    fixer = _read_json(out_dir / "roslyn-fixer-report.json") or {}
    fp = _read_json(out_dir / "fingerprint-report.json") or {}

    # 1. Per-assembly recovery counts from recovery-evidence.jsonl
    asm_stats: dict[str, dict] = {}
    total_methods = 0
    clean_methods = 0
    gap_methods = 0
    no_body_methods = 0
    not_emitted_methods = 0
    failed_methods = 0
    root_cause_counts: collections.Counter[str] = collections.Counter()
    root_cause_sample: dict[str, dict] = {}

    if evidence_path.is_file():
        with evidence_path.open("r", encoding="utf-8", errors="replace") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    rec = json.loads(line)
                except json.JSONDecodeError:
                    continue
                asm = rec.get("assembly") or "Unknown"
                st = asm_stats.setdefault(
                    asm,
                    {
                        "name": asm,
                        "total": 0,
                        "with_body": 0,
                        "clean": 0,
                        "gaps": 0,
                        "no_managed_body": 0,
                        "not_emitted": 0,
                        "failed": 0,
                        "recovery_pct": 100.0,
                        "compile_errors": 0,
                        "runtime_bombs": 0,
                    },
                )
                status = rec.get("status") or ""
                total_methods += 1
                st["total"] += 1
                if status == "no_managed_body":
                    no_body_methods += 1
                    st["no_managed_body"] += 1
                    continue
                st["with_body"] += 1
                if status == "clean":
                    clean_methods += 1
                    st["clean"] += 1
                elif status == "gaps":
                    gap_methods += 1
                    st["gaps"] += 1
                elif status == "not_emitted":
                    not_emitted_methods += 1
                    st["not_emitted"] += 1
                elif status == "failed":
                    failed_methods += 1
                    st["failed"] += 1

                if status in ("gaps", "not_emitted", "failed"):
                    probs = rec.get("problems") or []
                    seen = set()
                    for p in probs:
                        norm = _normalize_problem(str(p))
                        if norm not in seen:
                            seen.add(norm)
                            root_cause_counts[norm] += 1
                            root_cause_sample.setdefault(
                                norm,
                                {
                                    "assembly": asm,
                                    "method": f"{rec.get('declaring_type', '')}.{rec.get('method_name', '')}",
                                    "address": rec.get("body_address", ""),
                                },
                            )

    for st in asm_stats.values():
        wb = st["with_body"]
        st["recovery_pct"] = round(100.0 * st["clean"] / wb, 2) if wb > 0 else 100.0

    with_body_total = total_methods - no_body_methods
    recovery_pct = round(100.0 * clean_methods / with_body_total, 2) if with_body_total > 0 else 0.0

    # 2. Build unified diagnostics list
    diagnostics: list[dict] = []
    diag_id = 0

    def add_diag(
        *,
        severity: str,
        layer: str,
        code: str,
        message: str,
        assembly: str = "",
        file: str = "",
        line: int = 0,
        method: str = "",
        remediation: str = "",
        disassembly_preview: str = "",
    ) -> None:
        nonlocal diag_id
        if len(diagnostics) >= max_diagnostics:
            return
        diag_id += 1
        diagnostics.append(
            {
                "id": f"MW-{diag_id:04d}",
                "severity": severity,
                "layer": layer,
                "code": code,
                "assembly": assembly,
                "file": file,
                "line": line,
                "method": method,
                "message": message,
                "remediation": remediation or _remediation_for(code, message),
                "disassembly_preview": disassembly_preview,
            }
        )

    # Disassembly lookup from gap-bundle.json if present
    disasm_by_method: dict[str, str] = {}
    if isinstance(gap_bundle, dict):
        for gm in gap_bundle.get("methods", []) or []:
            key = gm.get("metadata_token") or gm.get("full_name") or gm.get("method") or ""
            slices = gm.get("disassembly") or gm.get("asm_slice") or []
            if key and slices:
                preview = "\n".join(str(x) for x in slices[:12]) if isinstance(slices, list) else str(slices)[:600]
                disasm_by_method[str(key)] = preview

    # 2a. Decompiler P0-P3 items from recovery-map.json (or fallback straight from recovery-evidence.jsonl)
    tier_counts = {"P0": 0, "P1": 0, "P2": 0, "P3": 0}
    has_recovery_map = False
    if isinstance(rmap, dict):
        items = rmap.get("methods") or rmap.get("items") or []
        if items:
            has_recovery_map = True
        for item in items:
            tier = str(item.get("tier") or item.get("priority_tier") or "P2").upper()
            if tier not in tier_counts:
                tier = "P2"
            tier_counts[tier] += 1
            if tier in ("P0", "P1") or len(diagnostics) < 350:
                probs = item.get("problems") or []
                code = str(item.get("top_category") or item.get("category") or "GAP")
                tok = str(item.get("metadata_token") or "")
                add_diag(
                    severity=tier,
                    layer="decompiler",
                    code=code,
                    assembly=str(item.get("assembly") or ""),
                    file=str(item.get("source_file") or item.get("file") or ""),
                    line=int(item.get("line") or 0),
                    method=str(item.get("method") or item.get("full_name") or ""),
                    message="; ".join(str(x) for x in probs[:3]) or str(item.get("reason") or "Incomplete recovery"),
                    disassembly_preview=disasm_by_method.get(tok, ""),
                )
    if not has_recovery_map and evidence_path.is_file():
        with evidence_path.open("r", encoding="utf-8", errors="replace") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    rec = json.loads(line)
                except json.JSONDecodeError:
                    continue
                status = rec.get("status") or ""
                if status not in ("gaps", "not_emitted", "failed"):
                    continue
                sev = "P0" if status == "failed" else "P2"
                tier_counts[sev] += 1
                probs = rec.get("problems") or []
                add_diag(
                    severity=sev,
                    layer="decompiler",
                    code=status.upper(),
                    assembly=str(rec.get("assembly") or ""),
                    method=f"{rec.get('declaring_type', '')}.{rec.get('method_name', '')}",
                    message="; ".join(str(x) for x in probs[:3]) or str(rec.get("reason") or status),
                )

    # 2b. Roslyn compile errors from compile-check-report.json
    compile_errors_total = 0
    compile_errors_pass1 = 0
    compile_errors_pass2 = 0
    compile_errors_stripped = 0
    if isinstance(cc, dict):
        raw_errors = cc.get("errors") or cc.get("diagnostics") or []
        # Support multiple shapes emitted by build-compile-check.py
        if isinstance(cc.get("summary"), dict):
            s = cc["summary"]
            compile_errors_total = int(s.get("total_errors") or s.get("error_count") or 0)
            compile_errors_pass1 = int(s.get("pass1_errors") or s.get("raw_errors") or compile_errors_total)
            compile_errors_pass2 = int(s.get("pass2_errors") or s.get("core_errors") or 0)
            compile_errors_stripped = int(s.get("stripped_attr_errors") or s.get("cs0617_count") or 0)
        if isinstance(raw_errors, list):
            for err in raw_errors[:300]:
                if isinstance(err, dict):
                    code = str(err.get("code") or "CS")
                    msg = str(err.get("message") or "")
                    sev = "INFO" if code == "CS0617" else "P1"
                    add_diag(
                        severity=sev,
                        layer="roslyn",
                        code=code,
                        assembly=str(err.get("assembly") or (assemblies[0] if assemblies else "")),
                        file=str(err.get("file") or ""),
                        line=int(err.get("line") or 0),
                        message=msg,
                    )
                else:
                    add_diag(severity="P1", layer="roslyn", code="CS", message=str(err))
            if compile_errors_total == 0:
                compile_errors_total = len(raw_errors)
        if isinstance(cc.get("by_code"), dict) and compile_errors_total == 0:
            compile_errors_total = sum(int(v) for v in cc["by_code"].values())
        if isinstance(cc.get("by_code"), dict) and not raw_errors:
            for code, cnt in sorted(cc["by_code"].items(), key=lambda kv: -int(kv[1]))[:25]:
                sev = "INFO" if code == "CS0617" else "P1"
                add_diag(
                    severity=sev,
                    layer="roslyn",
                    code=str(code),
                    assembly=assemblies[0] if assemblies else "",
                    message=f"{cnt} occurrence(s) of {code}",
                )

    # 2c. Runtime bombs from runtime-bombs-report.json
    bomb_p0 = 0
    bomb_total = 0
    P0_BOMB_KEYS = {
        "ref_string_addr", "broken_async_finally", "dropped_finally",
        "event_remove_is_combine", "event_add_is_remove", "unity_event_null_listener",
        "on_destroy_calls_add", "cxx_throw", "throw_null_stub", "stack_check_fail",
    }
    if isinstance(bombs, dict):
        totals = bombs.get("totals") or {}
        if isinstance(totals, dict):
            for k, v in totals.items():
                cnt = int(v)
                bomb_total += cnt
                if k in P0_BOMB_KEYS:
                    bomb_p0 += cnt
                if cnt > 0:
                    add_diag(
                        severity="P0" if k in P0_BOMB_KEYS else "P2",
                        layer="runtime_bomb",
                        code=k,
                        message=f"{cnt} occurrence(s) of runtime bomb pattern '{k}'",
                    )
        for stub in (bombs.get("suspected_stubs") or [])[:40]:
            bomb_p0 += 1
            bomb_total += 1
            add_diag(
                severity="P0",
                layer="runtime_bomb",
                code="suspected_stub_assembly",
                assembly=str(stub.get("assembly") if isinstance(stub, dict) else stub),
                message=f"Suspected unrecovered stub assembly: {stub}",
            )
        for dfc in (bombs.get("discarded_func_calls") or [])[:40]:
            bomb_p0 += 1
            bomb_total += 1
            if isinstance(dfc, dict):
                add_diag(
                    severity="P0",
                    layer="runtime_bomb",
                    code="discarded_func_call",
                    file=str(dfc.get("file") or ""),
                    line=int(dfc.get("line") or 0),
                    message=str(dfc.get("snippet") or "Silently discarded Func<T> return value"),
                )

    # 2d. Structural & stale-read risks
    structural_issues = 0
    if isinstance(stale, dict):
        summary_s = stale.get("summary") or stale
        if isinstance(summary_s, dict):
            for k in ("brace_mismatch_files", "orphan_goto_files", "empty_arg_hits", "stale_read_risks", "extern_stubs"):
                v = summary_s.get(k)
                if isinstance(v, int) and v > 0:
                    structural_issues += v
                    add_diag(
                        severity="P1" if k in ("brace_mismatch_files", "orphan_goto_files") else "P2",
                        layer="structural",
                        code=k,
                        message=f"{v} {k.replace('_', ' ')}",
                    )

    # 2e. Unity scene/prefab missing-script audit
    missing_scripts = 0
    if isinstance(scene_audit, dict):
        missing_scripts = int(scene_audit.get("missing_script_refs") or scene_audit.get("unmapped_scripts") or 0)
        if missing_scripts > 0:
            add_diag(
                severity="P0",
                layer="unity_assets",
                code="missing_script_refs",
                message=f"{missing_scripts} scene/prefab script reference(s) missing or unmapped",
            )

    diagnostics.sort(key=lambda d: (SEVERITY_ORDER.get(d["severity"], 9), d["layer"], d["code"]))

    # Readiness grade
    real_compile_errors = max(0, compile_errors_total - compile_errors_stripped)
    if bomb_p0 > 0 or missing_scripts > 0:
        readiness = "BLOCKED"
    elif tier_counts["P0"] > 0 or real_compile_errors > 0 or failed_methods > 0 or not_emitted_methods > 0:
        readiness = "NEEDS_P0_FIXES"
    elif gap_methods > 0 and not has_recovery_map:
        readiness = "NEEDS_REVIEW"
    else:
        readiness = "READY"

    top_root_causes = [
        {
            "pattern": pat,
            "methods": cnt,
            "sample": root_cause_sample.get(pat, {}),
            "remediation": _remediation_for(pat, pat),
        }
        for pat, cnt in root_cause_counts.most_common(20)
    ]

    return {
        "schema_version": SCHEMA_VERSION,
        "mobwind_version": __version__,
        "generated_at": datetime.now(timezone.utc).isoformat(),
        "input": input_path,
        "unity_project": unity_project,
        "output_dir": str(out_dir),
        "summary": {
            "readiness": readiness,
            "metadata_version": (meta_info or {}).get("metadata_version"),
            "total_assemblies_in_metadata": (meta_info or {}).get("images"),
            "recovered_assemblies": len(asm_stats),
            "elapsed_seconds": round(elapsed_seconds, 2),
            "methods_total": total_methods,
            "methods_with_body": with_body_total,
            "methods_clean": clean_methods,
            "methods_gaps": gap_methods,
            "methods_no_managed_body": no_body_methods,
            "methods_not_emitted": not_emitted_methods,
            "methods_failed": failed_methods,
            "recovery_pct": recovery_pct,
            "tiers": tier_counts,
            "compile_errors_total": compile_errors_total,
            "compile_errors_pass1": compile_errors_pass1,
            "compile_errors_pass2": compile_errors_pass2,
            "compile_errors_stripped_attr": compile_errors_stripped,
            "runtime_bombs_total": bomb_total,
            "runtime_bombs_p0": bomb_p0,
            "structural_issues": structural_issues,
            "unity_missing_scripts": missing_scripts,
            "unity_compat_rewrites": (ucompat or {}).get("total_rewrites", 0) if isinstance(ucompat, dict) else 0,
            "reachable_files": (reach.get("summary") or {}).get("reachable_files") if isinstance(reach, dict) else None,
            "total_source_files": (reach.get("summary") or {}).get("total_files") if isinstance(reach, dict) else None,
            "reachable_compile_errors": (reach.get("summary") or {}).get("reachable_compile_errors") if isinstance(reach, dict) else None,
            "reference_mode": cc.get("reference_mode", "stripped-il2cpp") if isinstance(cc, dict) else "stripped-il2cpp",
            "roslyn_fixer_fixes": int(fixer.get("total_fixes") or 0) if isinstance(fixer, dict) else 0,
        },
        "assemblies": sorted(asm_stats.values(), key=lambda a: (-a["with_body"], a["name"])),
        "top_root_causes": top_root_causes,
        "unity_compat": ucompat if isinstance(ucompat, dict) else {},
        "reachability": reach.get("summary") if isinstance(reach, dict) and reach.get("summary") else {},
        "roslyn_fixer": {
            "before_errors": fixer.get("before_errors"),
            "after_errors": fixer.get("after_errors"),
            "total_fixes": fixer.get("total_fixes"),
            "fixes_by_rule": fixer.get("fixes_by_rule"),
        } if isinstance(fixer, dict) and fixer else {},
        "fingerprint": {
            "upm_packages": fp.get("upm_packages") or {},
            "detected_sdks": fp.get("detected_sdks") or [],
            "skip_decompile_count": fp.get("skip_decompile_count") or 0,
        } if isinstance(fp, dict) and fp else {},
        "diagnostics": diagnostics,
        "diagnostics_truncated": len(diagnostics) >= max_diagnostics,
        "stages": stages or [],
    }

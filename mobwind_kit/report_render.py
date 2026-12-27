"""Renderers for mobwind-report.json -> MOBWIND-REPORT.md and self-contained MOBWIND-DASHBOARD.html."""

from __future__ import annotations

import html
import json


def render_markdown(report: dict) -> str:
    s = report["summary"]
    readiness = s["readiness"]
    badge = {
        "READY": "✅ READY",
        "NEEDS_REVIEW": "🟠 NEEDS REVIEW",
        "NEEDS_P0_FIXES": "🟡 NEEDS P0 FIXES",
        "BLOCKED": "🔴 BLOCKED",
    }.get(readiness, readiness)

    lines = [
        f"# mobwind Unified Recovery Report — {badge}",
        "",
        f"- **Input:** `{report.get('input', '')}`",
        f"- **Output:** `{report.get('output_dir', '')}`",
        f"- **Metadata:** `v{s.get('metadata_version')}` ({s.get('total_assemblies_in_metadata')} images)",
        f"- **Elapsed:** `{s.get('elapsed_seconds', 0):.1f}s`",
        f"- **Generated:** `{report.get('generated_at', '')}`",
        "",
        "## Summary KPIs",
        "",
        "| Metric | Value |",
        "|---|---:|",
        f"| Recovery Rate | **{s['recovery_pct']:.2f}%** (`{s['methods_clean']:,}` / `{s['methods_with_body']:,}` with native body) |",
        f"| Remaining Gaps | `{s['methods_gaps']:,}` gaps, `{s['methods_not_emitted']:,}` not emitted, `{s['methods_failed']:,}` failed |",
        f"| Priority Tiers | `P0={s['tiers']['P0']}` · `P1={s['tiers']['P1']}` · `P2={s['tiers']['P2']}` · `P3={s['tiers']['P3']}` |",
        f"| Roslyn Compile Errors | `{s['compile_errors_total']}` (Pass1=`{s['compile_errors_pass1']}`, Pass2=`{s['compile_errors_pass2']}`, stripped `CS0617`=`{s['compile_errors_stripped_attr']}`) |",
        f"| Runtime Bombs | `{s['runtime_bombs_total']}` total (`P0={s['runtime_bombs_p0']}`) |",
        f"| Structural Issues | `{s['structural_issues']}` |",
        f"| Unity Missing Scripts | `{s['unity_missing_scripts']}` |",
        f"| Unity Compat Rewrites | `{s.get('unity_compat_rewrites', 0):,}` |",
        "",
    ]

    if report.get("assemblies"):
        lines += [
            "## Assemblies",
            "",
            "| Assembly | Recovery % | Clean | Gaps | With Body | No Body | Failed |",
            "|---|---:|---:|---:|---:|---:|---:|",
        ]
        for a in report["assemblies"]:
            lines.append(
                f"| `{a['name']}` | **{a['recovery_pct']:.2f}%** | {a['clean']:,} | {a['gaps']:,} | "
                f"{a['with_body']:,} | {a['no_managed_body']:,} | {a['failed']:,} |"
            )
        lines.append("")

    if report.get("top_root_causes"):
        lines += [
            "## Top Root Causes",
            "",
            "| Methods | Pattern | Sample | Remediation |",
            "|---:|---|---|---|",
        ]
        for rc in report["top_root_causes"][:15]:
            sample = rc.get("sample") or {}
            stxt = f"`{sample.get('method', '')}` ({sample.get('address', '')})" if sample.get("method") else ""
            lines.append(f"| {rc['methods']:,} | `{rc['pattern']}` | {stxt} | {rc['remediation']} |")
        lines.append("")

    if report.get("stages"):
        lines += [
            "## Pipeline Stages",
            "",
            "| Stage | Status | Duration |",
            "|---|---|---:|",
        ]
        for st in report["stages"]:
            icon = "✅" if st.get("status") == "ok" else ("⏭️" if st.get("status") == "skipped" else "❌")
            lines.append(f"| `{st.get('name', '')}` | {icon} {st.get('status', '')} | {st.get('duration_s', 0):.1f}s |")
        lines.append("")

    p0_diags = [d for d in report.get("diagnostics", []) if d["severity"] == "P0"][:25]
    if p0_diags:
        lines += [
            "## Top P0 Diagnostics",
            "",
            "| ID | Layer | Code | Location | Message |",
            "|---|---|---|---|---|",
        ]
        for d in p0_diags:
            loc = d.get("method") or (f"{d['file']}:{d['line']}" if d.get("file") else d.get("assembly", ""))
            msg = str(d.get("message", "")).replace("|", "\\|").replace("\n", " ")[:140]
            lines.append(f"| `{d['id']}` | `{d['layer']}` | `{d['code']}` | `{loc}` | {msg} |")
        lines.append("")

    lines.append(f"> Interactive explorer: open `MOBWIND-DASHBOARD.html` in this folder.")
    return "\n".join(lines) + "\n"


def render_html_dashboard(report: dict) -> str:
    # Escape </script> safely inside embedded JSON.
    payload = json.dumps(report, ensure_ascii=False).replace("</", "<\\/")
    title = html.escape(f"mobwind Dashboard — {report.get('input', 'Recovery Report')}")

    return f"""<!DOCTYPE html>
<html lang="en" data-theme="dark">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>{title}</title>
<style>
  :root {{
    --bg: #0b0e14; --surface: #121722; --surface-2: #192130; --border: #263147;
    --text: #e7edf7; --muted: #8ea0be; --primary: #6ca8ff; --primary-soft: rgba(108,168,255,.14);
    --ok: #38d39f; --warn: #f5b942; --err: #ff6b72; --info: #7bb4ff;
    --ok-bg: rgba(56,211,159,.14); --warn-bg: rgba(245,185,66,.14); --err-bg: rgba(255,107,114,.14);
    --radius: 14px; --mono: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
    --sans: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Inter, sans-serif;
  }}
  [data-theme="light"] {{
    --bg: #f4f6fb; --surface: #ffffff; --surface-2: #eef2f9; --border: #d7dfec;
    --text: #152033; --muted: #5a6c86; --primary: #2563eb; --primary-soft: rgba(37,99,235,.1);
    --ok: #059669; --warn: #b45309; --err: #dc2626; --info: #1d4ed8;
    --ok-bg: rgba(5,150,105,.12); --warn-bg: rgba(217,119,6,.12); --err-bg: rgba(220,38,38,.12);
  }}
  * {{ box-sizing: border-box; }}
  body {{ margin: 0; font-family: var(--sans); background: var(--bg); color: var(--text); line-height: 1.45; }}
  .wrap {{ max-width: 1380px; margin: 0 auto; padding: 24px 20px 64px; }}
  header {{ display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 16px; margin-bottom: 22px; }}
  .brand {{ display: flex; align-items: center; gap: 14px; }}
  .logo {{ width: 42px; height: 42px; border-radius: 12px; background: linear-gradient(135deg,#3b82f6,#10b981); display: grid; place-items: center; font-weight: 800; color: #fff; font-size: 18px; }}
  h1 {{ margin: 0; font-size: 20px; font-weight: 700; letter-spacing: -.01em; }}
  .sub {{ color: var(--muted); font-size: 12.5px; font-family: var(--mono); word-break: break-all; }}
  .hdr-right {{ display: flex; align-items: center; gap: 10px; }}
  .badge {{ padding: 6px 12px; border-radius: 999px; font-size: 12px; font-weight: 700; letter-spacing: .04em; }}
  .badge.READY {{ background: var(--ok-bg); color: var(--ok); border: 1px solid color-mix(in srgb,var(--ok) 35%,transparent); }}
  .badge.NEEDS_P0_FIXES, .badge.NEEDS_REVIEW {{ background: var(--warn-bg); color: var(--warn); border: 1px solid color-mix(in srgb,var(--warn) 35%,transparent); }}
  .badge.BLOCKED {{ background: var(--err-bg); color: var(--err); border: 1px solid color-mix(in srgb,var(--err) 35%,transparent); }}
  button.btn {{ background: var(--surface); color: var(--text); border: 1px solid var(--border); padding: 7px 12px; border-radius: 10px; cursor: pointer; font-size: 12.5px; font-weight: 600; }}
  button.btn:hover {{ background: var(--surface-2); border-color: var(--primary); }}
  .grid-kpi {{ display: grid; grid-template-columns: repeat(auto-fit, minmax(195px, 1fr)); gap: 14px; margin-bottom: 20px; }}
  .card {{ background: var(--surface); border: 1px solid var(--border); border-radius: var(--radius); padding: 18px; }}
  .kpi-label {{ font-size: 12px; color: var(--muted); font-weight: 600; text-transform: uppercase; letter-spacing: .04em; }}
  .kpi-val {{ font-size: 28px; font-weight: 800; margin: 6px 0 4px; letter-spacing: -.02em; }}
  .kpi-sub {{ font-size: 12px; color: var(--muted); }}
  .kpi-ok {{ color: var(--ok); }} .kpi-warn {{ color: var(--warn); }} .kpi-err {{ color: var(--err); }}
  .progress {{ height: 8px; background: var(--surface-2); border-radius: 999px; overflow: hidden; margin-top: 8px; }}
  .progress > span {{ display: block; height: 100%; background: linear-gradient(90deg, var(--primary), var(--ok)); border-radius: 999px; }}
  .two-col {{ display: grid; grid-template-columns: 1.15fr 1fr; gap: 16px; margin-bottom: 20px; }}
  @media (max-width: 960px) {{ .two-col {{ grid-template-columns: 1fr; }} }}
  h2 {{ margin: 0 0 12px; font-size: 15px; font-weight: 700; display: flex; justify-content: space-between; align-items: center; }}
  table {{ width: 100%; border-collapse: collapse; font-size: 13px; }}
  th, td {{ text-align: left; padding: 9px 10px; border-bottom: 1px solid var(--border); vertical-align: top; }}
  th {{ color: var(--muted); font-size: 11.5px; text-transform: uppercase; letter-spacing: .04em; font-weight: 700; }}
  td.num, th.num {{ text-align: right; font-variant-numeric: tabular-nums; }}
  .mono {{ font-family: var(--mono); font-size: 12px; }}
  .bar-row {{ margin-bottom: 10px; }}
  .bar-head {{ display: flex; justify-content: space-between; gap: 12px; font-size: 12.5px; margin-bottom: 4px; }}
  .bar-track {{ height: 7px; background: var(--surface-2); border-radius: 999px; overflow: hidden; }}
  .bar-fill {{ height: 100%; background: var(--primary); border-radius: 999px; }}
  .controls {{ display: flex; flex-wrap: wrap; gap: 10px; align-items: center; margin-bottom: 14px; }}
  .search {{ flex: 1; min-width: 240px; padding: 9px 12px; border-radius: 10px; border: 1px solid var(--border); background: var(--surface-2); color: var(--text); font-size: 13px; }}
  .pill-group {{ display: flex; flex-wrap: wrap; gap: 6px; }}
  .pill {{ padding: 6px 11px; border-radius: 999px; font-size: 12px; font-weight: 600; background: var(--surface-2); border: 1px solid var(--border); color: var(--muted); cursor: pointer; }}
  .pill.active {{ background: var(--primary-soft); color: var(--primary); border-color: var(--primary); }}
  .sev {{ display: inline-block; padding: 2px 8px; border-radius: 6px; font-size: 11px; font-weight: 700; }}
  .sev.P0 {{ background: var(--err-bg); color: var(--err); }}
  .sev.P1 {{ background: var(--warn-bg); color: var(--warn); }}
  .sev.P2 {{ background: var(--primary-soft); color: var(--info); }}
  .sev.P3, .sev.INFO {{ background: var(--surface-2); color: var(--muted); }}
  .layer {{ font-size: 11px; padding: 2px 7px; border-radius: 6px; background: var(--surface-2); color: var(--muted); font-family: var(--mono); }}
  .diag-item {{ border: 1px solid var(--border); border-radius: 10px; margin-bottom: 8px; background: color-mix(in srgb,var(--surface-2) 50%, var(--surface)); overflow: hidden; }}
  .diag-head {{ padding: 10px 14px; cursor: pointer; display: grid; grid-template-columns: auto auto auto 1fr auto; gap: 10px; align-items: center; }}
  .diag-head:hover {{ background: var(--surface-2); }}
  .diag-body {{ display: none; padding: 10px 14px 14px; border-top: 1px solid var(--border); font-size: 12.5px; }}
  .diag-item.open .diag-body {{ display: block; }}
  pre {{ margin: 8px 0 0; padding: 10px; border-radius: 8px; background: var(--bg); border: 1px solid var(--border); overflow-x: auto; font-family: var(--mono); font-size: 11.5px; color: var(--text); }}
  .stage-list {{ display: flex; flex-wrap: wrap; gap: 8px; }}
  .stage {{ padding: 6px 10px; border-radius: 8px; font-size: 12px; background: var(--surface-2); border: 1px solid var(--border); }}
  .stage.ok {{ border-color: color-mix(in srgb,var(--ok) 45%,transparent); }}
  .stage.failed {{ border-color: color-mix(in srgb,var(--err) 55%,transparent); color: var(--err); }}
  .empty {{ padding: 26px; text-align: center; color: var(--muted); font-size: 13px; }}
</style>
</head>
<body>
<div class="wrap">
  <header>
    <div class="brand">
      <div class="logo">M</div>
      <div>
        <h1>mobwind Recovery Dashboard</h1>
        <div class="sub" id="inputSub"></div>
      </div>
    </div>
    <div class="hdr-right">
      <span class="badge" id="readinessBadge"></span>
      <button class="btn" id="themeBtn" type="button">Light / Dark</button>
    </div>
  </header>

  <section class="grid-kpi" id="kpiGrid"></section>

  <section class="two-col">
    <div class="card">
      <h2><span>Assemblies Breakdown</span><span class="sub" id="metaSub"></span></h2>
      <div style="overflow-x:auto"><table id="asmTable"><thead><tr>
        <th>Assembly</th><th class="num">Recovery</th><th class="num">Clean</th><th class="num">Gaps</th><th class="num">With Body</th><th class="num">No Body</th>
      </tr></thead><tbody></tbody></table></div>
    </div>
    <div class="card">
      <h2><span>Top Root Causes</span><span class="sub">by affected methods</span></h2>
      <div id="rootCauses"></div>
    </div>
  </section>

  <section class="card" style="margin-bottom:20px" id="stagesCard">
    <h2><span>Pipeline Stages</span><span class="sub" id="elapsedSub"></span></h2>
    <div class="stage-list" id="stageList"></div>
  </section>

  <section class="card">
    <h2><span>Unified Error &amp; Diagnostic Explorer</span><span class="sub" id="diagCount"></span></h2>
    <div class="controls">
      <input class="search" id="searchInput" type="search" placeholder="Search method, file, CS code, bomb, message..." />
      <div class="pill-group" id="sevPills"></div>
      <div class="pill-group" id="layerPills"></div>
    </div>
    <div id="diagList"></div>
  </section>
</div>
<script id="reportData" type="application/json">{payload}</script>
<script>
const R = JSON.parse(document.getElementById('reportData').textContent);
const S = R.summary;
const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({{'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}}[c]));

document.getElementById('themeBtn').onclick = () => {{
  const root = document.documentElement;
  root.dataset.theme = root.dataset.theme === 'dark' ? 'light' : 'dark';
}};

document.getElementById('inputSub').textContent = `${{R.input || R.output_dir}}  •  generated ${{R.generated_at || ''}}`;
const badge = document.getElementById('readinessBadge');
badge.textContent = S.readiness.replace(/_/g, ' ');
badge.className = 'badge ' + S.readiness;
document.getElementById('metaSub').textContent = S.metadata_version ? `metadata v${{S.metadata_version}} • ${{S.total_assemblies_in_metadata || '?'}} images` : '';
document.getElementById('elapsedSub').textContent = `Total: ${{(S.elapsed_seconds || 0).toFixed(1)}}s`;

const kpis = [
  {{ label: 'Recovery Rate', val: `${{S.recovery_pct.toFixed(2)}}%`, sub: `${{S.methods_clean.toLocaleString()}} / ${{S.methods_with_body.toLocaleString()}} methods`, cls: S.recovery_pct >= 98 ? 'kpi-ok' : S.recovery_pct >= 92 ? 'kpi-warn' : 'kpi-err', bar: S.recovery_pct }},
  {{ label: 'Remaining Gaps', val: (S.methods_gaps + S.methods_not_emitted + S.methods_failed).toLocaleString(), sub: `${{S.methods_gaps}} gaps • ${{S.methods_failed}} failed`, cls: S.methods_gaps === 0 ? 'kpi-ok' : 'kpi-warn' }},
  {{ label: 'P0 / P1 Items', val: `${{S.tiers.P0}} / ${{S.tiers.P1}}`, sub: `P2=${{S.tiers.P2}} • P3=${{S.tiers.P3}}`, cls: S.tiers.P0 === 0 ? 'kpi-ok' : 'kpi-err' }},
  {{ label: 'Roslyn Errors', val: S.compile_errors_total.toLocaleString(), sub: `refs=${{S.reference_mode || 'stripped'}} • Pass2=${{S.compile_errors_pass2}}`, cls: Math.max(0, S.compile_errors_total - S.compile_errors_stripped_attr) === 0 ? 'kpi-ok' : 'kpi-warn' }},
  {{ label: 'Active (Reachable)', val: S.reachable_files != null ? `${{S.reachable_files}} / ${{S.total_source_files}}` : 'n/a', sub: S.reachable_compile_errors != null ? `${{S.reachable_compile_errors}} active compile err` : 'run mobwind reachability', cls: S.reachable_compile_errors === 0 ? 'kpi-ok' : 'kpi-warn' }},
  {{ label: 'Runtime Bombs', val: S.runtime_bombs_total.toLocaleString(), sub: `P0 critical: ${{S.runtime_bombs_p0}}`, cls: S.runtime_bombs_p0 === 0 ? 'kpi-ok' : 'kpi-err' }},
  {{ label: 'Unity Compat Fixes', val: (S.unity_compat_rewrites || 0).toLocaleString(), sub: `RoslynFixer=${{S.roslyn_fixer_fixes || 0}} • Missing scripts=${{S.unity_missing_scripts}}`, cls: '' }},
];
document.getElementById('kpiGrid').innerHTML = kpis.map(k => `
  <div class="card">
    <div class="kpi-label">${{esc(k.label)}}</div>
    <div class="kpi-val ${{k.cls}}">${{esc(k.val)}}</div>
    <div class="kpi-sub">${{esc(k.sub)}}</div>
    ${{k.bar !== undefined ? `<div class="progress"><span style="width:${{Math.min(100, Math.max(0, k.bar))}}%"></span></div>` : ''}}
  </div>`).join('');

const asmBody = document.querySelector('#asmTable tbody');
asmBody.innerHTML = (R.assemblies || []).length
  ? R.assemblies.map(a => `<tr>
      <td class="mono">${{esc(a.name)}}</td>
      <td class="num"><strong>${{a.recovery_pct.toFixed(2)}}%</strong></td>
      <td class="num">${{a.clean.toLocaleString()}}</td>
      <td class="num">${{a.gaps.toLocaleString()}}</td>
      <td class="num">${{a.with_body.toLocaleString()}}</td>
      <td class="num">${{a.no_managed_body.toLocaleString()}}</td>
    </tr>`).join('')
  : '<tr><td colspan="6" class="empty">No assembly evidence found.</td></tr>';

const rcRoot = document.getElementById('rootCauses');
const maxRc = Math.max(1, ...((R.top_root_causes || []).map(x => x.methods)));
rcRoot.innerHTML = (R.top_root_causes || []).length
  ? R.top_root_causes.slice(0, 10).map(rc => `
    <div class="bar-row">
      <div class="bar-head">
        <span class="mono" style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="${{esc(rc.pattern)}}">${{esc(rc.pattern)}}</span>
        <strong>${{rc.methods.toLocaleString()}}</strong>
      </div>
      <div class="bar-track"><div class="bar-fill" style="width:${{Math.round(100 * rc.methods / maxRc)}}%"></div></div>
    </div>`).join('')
  : '<div class="empty">No incomplete method root causes!</div>';

const stageList = document.getElementById('stageList');
if ((R.stages || []).length) {{
  stageList.innerHTML = R.stages.map(st => `<div class="stage ${{esc(st.status)}}">
    <strong>${{esc(st.name)}}</strong> • ${{esc(st.status)}} • ${{(st.duration_s || 0).toFixed(1)}}s
  </div>`).join('');
}} else {{
  document.getElementById('stagesCard').style.display = 'none';
}}
if (R.fingerprint && ((R.fingerprint.detected_sdks || []).length || Object.keys(R.fingerprint.upm_packages || {{}}).length)) {{
  const fpCard = document.createElement('section');
  fpCard.className = 'card';
  fpCard.style.marginBottom = '20px';
  const chips = [
    ...Object.keys(R.fingerprint.upm_packages || {{}}).map(p => `<span class="stage ok mono">${{esc(p)}}</span>`),
    ...(R.fingerprint.detected_sdks || []).map(s => `<span class="stage">${{esc(s)}}</span>`),
  ].join('');
  fpCard.innerHTML = `<h2><span>Detected UPM Packages &amp; SDKs</span><span class="sub">${{R.fingerprint.skip_decompile_count || 0}} skippable library assemblies</span></h2><div class="stage-list">${{chips}}</div>`;
  document.getElementById('stagesCard').insertAdjacentElement('afterend', fpCard);
}}

let activeSev = 'ALL';
let activeLayer = 'ALL';
const sevs = ['ALL', 'P0', 'P1', 'P2', 'P3', 'INFO'];
const layers = ['ALL', 'decompiler', 'roslyn', 'runtime_bomb', 'structural', 'unity_assets'];

function renderPills() {{
  document.getElementById('sevPills').innerHTML = sevs.map(s => `<button class="pill ${{s === activeSev ? 'active' : ''}}" data-sev="${{s}}">${{s}}</button>`).join('');
  document.getElementById('layerPills').innerHTML = layers.map(l => `<button class="pill ${{l === activeLayer ? 'active' : ''}}" data-layer="${{l}}">${{l}}</button>`).join('');
  document.querySelectorAll('[data-sev]').forEach(b => b.onclick = () => {{ activeSev = b.dataset.sev; renderPills(); renderDiags(); }});
  document.querySelectorAll('[data-layer]').forEach(b => b.onclick = () => {{ activeLayer = b.dataset.layer; renderPills(); renderDiags(); }});
}}

function copyText(txt, btn) {{
  navigator.clipboard?.writeText(txt).then(() => {{
    const old = btn.textContent; btn.textContent = 'Copied!'; setTimeout(() => btn.textContent = old, 1200);
  }});
}}

function renderDiags() {{
  const q = document.getElementById('searchInput').value.trim().toLowerCase();
  const filtered = (R.diagnostics || []).filter(d => {{
    if (activeSev !== 'ALL' && d.severity !== activeSev) return false;
    if (activeLayer !== 'ALL' && d.layer !== activeLayer) return false;
    if (!q) return true;
    return (`${{d.id}} ${{d.code}} ${{d.assembly}} ${{d.file}} ${{d.method}} ${{d.message}}`).toLowerCase().includes(q);
  }});
  document.getElementById('diagCount').textContent = `${{filtered.length}} shown of ${{(R.diagnostics || []).length}}${{R.diagnostics_truncated ? ' (capped)' : ''}}`;
  const list = document.getElementById('diagList');
  if (!filtered.length) {{
    list.innerHTML = '<div class="empty">No matching diagnostics for current filters.</div>';
    return;
  }}
  list.innerHTML = filtered.slice(0, 250).map(d => {{
    const loc = d.method || (d.file ? `${{d.file}}${{d.line ? ':' + d.line : ''}}` : d.assembly || '');
    return `<div class="diag-item" data-id="${{esc(d.id)}}">
      <div class="diag-head">
        <span class="sev ${{esc(d.severity)}}">${{esc(d.severity)}}</span>
        <span class="layer">${{esc(d.layer)}}</span>
        <span class="mono"><strong>${{esc(d.code)}}</strong></span>
        <span style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap">${{esc(d.message)}}</span>
        <span class="mono" style="color:var(--muted)">${{esc(loc.slice(-42))}}</span>
      </div>
      <div class="diag-body">
        <div><strong>ID:</strong> <span class="mono">${{esc(d.id)}}</span> &nbsp; <strong>Assembly:</strong> <span class="mono">${{esc(d.assembly || '-')}}</span> &nbsp; <strong>Location:</strong> <span class="mono">${{esc(loc || '-')}}</span></div>
        <div style="margin-top:6px"><strong>Remediation:</strong> ${{esc(d.remediation)}}</div>
        ${{d.file ? `<div style="margin-top:8px"><button class="btn" type="button" onclick="copyText(${{JSON.stringify(d.file + (d.line ? ':' + d.line : ''))}}, this)">Copy file path</button></div>` : ''}}
        ${{d.disassembly_preview ? `<pre>${{esc(d.disassembly_preview)}}</pre>` : ''}}
      </div>
    </div>`;
  }}).join('');
  list.querySelectorAll('.diag-head').forEach(h => h.onclick = () => h.parentElement.classList.toggle('open'));
}}

document.getElementById('searchInput').addEventListener('input', renderDiags);
renderPills();
renderDiags();
</script>
</body>
</html>
"""

#!/usr/bin/env python3
"""
Generate compact, LLM-ready context packs for every P0 (MUST_FIX) method
in a mobwind output directory.

Reads:
  - <out_dir>/recovery-map.json   (from build-recovery-map.py)
  - <out_dir>/gap-bundle.json     (from build-gap-bundle.py; supplies disassembly & recipes)
  - Optional --cs-dir <dir>       (exported C# source tree; extracts matching snippet)

Writes:
  - <out_dir>/p0-briefs.md        Single portable markdown brief for humans/LLMs
  - <out_dir>/p0-briefs.json      Structured per-method context packs
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path


def find_cs_snippet(cs_dir: Path | None, rel_file: str | None, short_name: str, max_lines: int = 45) -> str:
    if not cs_dir or not rel_file:
        return ""
    path = cs_dir / rel_file
    if not path.is_file():
        return ""
    lines = path.read_text(encoding="utf-8", errors="replace").splitlines()
    target = short_name.split("<", 1)[0].split("|", 1)[0]
    if target in ("", "MoveNext", ".ctor", ".cctor"):
        # Return first lines showing markers if present
        for idx, line in enumerate(lines):
            if "__Rewind." in line:
                start = max(0, idx - 6)
                end = min(len(lines), idx + max_lines - 6)
                return "\n".join(f"{i+1}: {lines[i]}" for i in range(start, end))
        return ""
    for idx, line in enumerate(lines):
        if target in line and "(" in line and not line.lstrip().startswith("//"):
            start = max(0, idx - 2)
            end = min(len(lines), idx + max_lines)
            return "\n".join(f"{i+1}: {lines[i]}" for i in range(start, end))
    return ""


def main() -> int:
    ap = argparse.ArgumentParser(description="Export compact P0 context packs for humans/LLMs")
    ap.add_argument("out_dir", help="mobwind output dir containing recovery-map.json and gap-bundle.json")
    ap.add_argument("--cs-dir", help="Optional exported C# source directory")
    ap.add_argument("--max-methods", type=int, default=30, help="Maximum P0 methods to include")
    args = ap.parse_args()

    out_dir = Path(args.out_dir)
    rmap = json.loads((out_dir / "recovery-map.json").read_text(encoding="utf-8"))
    bundle = json.loads((out_dir / "gap-bundle.json").read_text(encoding="utf-8"))
    cs_dir = Path(args.cs_dir) if args.cs_dir and Path(args.cs_dir).is_dir() else None

    bundle_by_method = {m["method"]: m for m in bundle.get("methods", [])}
    p0_methods = [m for m in rmap.get("methods", []) if m.get("tier") == "P0"][: args.max_methods]

    packs = []
    md = [
        "# P0 Hand-Recovery Context Packs",
        "",
        f"> Auto-generated for **{len(p0_methods)}** P0 (`MUST_FIX`) methods from `{out_dir}`.",
        "> Each pack gives the exact metadata, disassembly slice, fix recipe, and C# snippet in one place.",
        "",
    ]

    for idx, m in enumerate(p0_methods, 1):
        full = m["method"]
        b = bundle_by_method.get(full, {})
        snippet = find_cs_snippet(cs_dir, m.get("source_file"), m.get("short_name", ""))
        disasm = (b.get("disasm_preview") or [])[:40]
        recipes = b.get("recipes") or []
        pack = {
            "rank": idx,
            "method": full,
            "assembly": m.get("assembly", ""),
            "status": m.get("status", ""),
            "priority_score": m.get("priority_score", 0),
            "work_without_it": m.get("work_without_it", ""),
            "body_address": b.get("body_address"),
            "body_size_bytes": b.get("body_size_bytes"),
            "metadata_token": b.get("metadata_token"),
            "categories": m.get("categories", []),
            "problems": b.get("problems", m.get("problems", [])),
            "unidentified_native_targets": m.get("unidentified_native_targets", []),
            "recipes": recipes,
            "mobwind_files": b.get("mobwind_files", []),
            "source_file": m.get("source_file"),
            "disasm_preview": disasm,
            "cs_snippet": snippet,
        }
        packs.append(pack)

        md.append(f"## {idx}. `{full}` (score {pack['priority_score']}, `{pack['status']}`)")
        md.append("")
        md.append(f"- **Can it work without it?** {pack['work_without_it']}")
        if pack["body_address"]:
            md.append(f"- **Native:** `{pack['body_address']}` (`{pack['body_size_bytes']} B`, token `{pack['metadata_token']}`)")
        if pack["source_file"]:
            md.append(f"- **Source file:** `{pack['source_file']}`")
        if pack["unidentified_native_targets"]:
            md.append(f"- **Unidentified targets:** " + ", ".join(f"`{t}`" for t in pack["unidentified_native_targets"]))
        if pack["categories"]:
            md.append(f"- **Categories:** " + ", ".join(f"`{c}`" for c in pack["categories"]))
        if pack["problems"]:
            md.append("- **Problems:**")
            for p in pack["problems"][:8]:
                md.append(f"  - `{p}`")
        if recipes:
            md.append("- **Recipe:**")
            for r in recipes[:3]:
                md.append(f"  - {r}")
        if disasm:
            md.extend(["", "<details><summary>ARM64 Disassembly Preview</summary>", "", "```asm", *disasm, "```", "</details>"])
        if snippet:
            md.extend(["", "```csharp", snippet, "```"])
        md.append("")

    md_path = out_dir / "p0-briefs.md"
    json_path = out_dir / "p0-briefs.json"
    md_path.write_text("\n".join(md), encoding="utf-8")
    json_path.write_text(json.dumps({"schema_version": 1, "count": len(packs), "packs": packs}, indent=2), encoding="utf-8")
    print(f"wrote {md_path} ({len(packs)} P0 packs)")
    print(f"wrote {json_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

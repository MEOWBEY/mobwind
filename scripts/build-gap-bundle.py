#!/usr/bin/env python3
"""Build a structured gap-bundle.json + GAP-SUMMARY.md from a mobwind output directory.

Helps humans and LLMs triage and reconstruct remaining gaps/stubs in ANY Unity/IL2CPP game
without touching the decompiler runtime. Optionally embeds ARM64 disassembly slices when
--so <libil2cpp.so> is provided and Capstone is installed.

Usage:
  python scripts/build-gap-bundle.py <out-dir> [--so <libil2cpp.so>] [--max-disasm-bytes 384]
"""
from __future__ import annotations

import argparse
import json
import re
import struct
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any

# General, game-independent gap taxonomy with practical reconstruction recipes
# and pointers to the corresponding mobwind subsystem.
GAP_RULES: list[tuple[str, str, str, str, str]] = [
    (
        "frame_value_as_data",
        r"Frame value used as data",
        "high",
        "A stack-allocated struct/local address leaked into an arithmetic, cast, or untyped call slot. "
        "Reconstruct by checking which value type occupies that stack offset (often a spilled struct param, "
        "a shared-generic delegate invoke arg, or a reused async temp) and rewriting the call/load to pass "
        "the typed local by value or ref.",
        "src/Rewind.Analysis/Recover/HirBuilder.Calls.cs, HirBuilder.FrameSelects.cs, Passes/StackSplitting.cs",
    ),
    (
        "load_no_typed_base",
        r"load: address without a typed base",
        "high",
        "A memory load reads from a pointer whose owning managed type was not proved. "
        "Inspect the base register origin (field load, static slot, array element, or frame local) "
        "and cast/type the base before translating the offset to its C# field name.",
        "src/Rewind.Analysis/Recover/HirBuilder.Values.cs, HirBuilder.MemoryAddressSplits.cs",
    ),
    (
        "store_no_typed_base",
        r"store: address without a typed base",
        "high",
        "A memory store writes through a pointer whose owning managed type was not proved. "
        "Match the store width and offset against the enclosing class/struct layout in dump.cs or metadata.",
        "src/Rewind.Analysis/Recover/HirBuilder.Values.cs, HirBuilder.Blocks.cs",
    ),
    (
        "unidentified_native",
        r"call to unidentified native function (0x[0-9A-Fa-f]+)",
        "high",
        "A direct call targets an unlisted native address (often a private copy of a managed method, "
        "an outlined cleanup helper, or an unrecognized IL2CPP runtime helper). "
        "Check if the target matches a registered MethodDef body, an extension method, or a runtime helper shape; "
        "group all callers of the same address together—fixing one target often clears dozens of methods.",
        "src/Rewind.Analysis/Recover/HirBuilder.CompleteCopies.cs, Runtime/HelperShapes.cs",
    ),
    (
        "eh_multi_entry",
        r"try region entered in several places",
        "high",
        "Native Itanium LSDA landing pads / jump-threaded async state machines produced a try region with "
        "more than one entry block. Check the LSDA table for nested try/catch/finally boundaries and rebuild "
        "the C# try/catch/finally blocks around the protected calls (async MoveNext outer catch calls SetException).",
        "src/Rewind.Analysis/Arm64/A64Lifter.Exceptions.cs, A64Lifter.MultiEntryTries.cs, A64Lifter.PadSelectors.cs",
    ),
    (
        "eh_handler_reached",
        r"a handler is also reached by the function's own code|a catch continues inside a handler|protected call outside its try region|try regions overlap",
        "high",
        "Control flow between normal code and an inline C++ catch/finally handler could not be cleanly partitioned. "
        "Check for noreturn calls (__cxa_throw, ThrowNullReference) falling through into a pad trampoline, or shared finally blocks.",
        "src/Rewind.Analysis/Arm64/A64Lifter.Exceptions.cs, A64Lifter.KeptPads.cs",
    ),
    (
        "indexed_stack_access",
        r"(load|store): indexed stack access",
        "medium",
        "Usually a compiler-emitted exception/finally dispatch stack indexed by a dynamic count local. "
        "Reconstruct the logical control-flow state variable (switch/state int) or inline the finally body.",
        "src/Rewind.Analysis/Passes/ExceptionStacks.cs, Recover/HirBuilder.IndexedStackBuffers.cs",
    ),
    (
        "memcpy_untranslated",
        r"runtime helper Memcpy not translated",
        "medium",
        "A bulk copy (often a struct copy with runtime sizeof(T) in shared generic code) lacked a matching typed "
        "source/destination storage identity. Replace with a direct typed assignment `dst = src;` once both types are known.",
        "src/Rewind.Analysis/Recover/HirBuilder.GenericMemory.cs, Passes/BlockCopies.cs",
    ),
    (
        "get_instance_field_ptr",
        r"runtime helper GetInstanceFieldDataPointer not translated",
        "medium",
        "Shared generic code accessed a field via runtime FieldInfo*. Resolve the RGCTX slot -> Il2CppClass -> FieldInfo "
        "index and rewrite as direct `obj.field` (or ensure the frame slot holding a spilled struct is typed to the owner).",
        "src/Rewind.Analysis/Recover/HirBuilder.Calls.cs, HirBuilder.DynamicGenericFrames.cs",
    ),
    (
        "reference_snapshot",
        r"reference address inputs were not captured at their native definition",
        "medium",
        "A materialized byref/field/element address depends on a phi or peeked ingredient that was not snapshotted. "
        "Evaluate the base reference/index into a temp at the point of use (preserving evaluation order).",
        "src/Rewind.Analysis/Recover/HirBuilder.ReferenceSnapshots.cs",
    ),
    (
        "klass_as_data",
        r"Klass value used as data",
        "medium",
        "An Il2CppClass* pointer leaked into dataflow (often from an unresolved generic call, typeof, or virtual dispatch). "
        "Identify the runtime API consuming it (e.g. typeof(T), is/as check, generic instantiation).",
        "src/Rewind.Analysis/Recover/HirBuilder.MetadataReads.cs, Normalizer.MetadataSlots.cs",
    ),
    (
        "interface_entry",
        r"InterfaceEntry value used as data",
        "medium",
        "An inline interface vtable lookup entry could not be matched to a managed interface method call. "
        "Match the interface slot index against the interface definition's virtual method order.",
        "src/Rewind.Analysis/Recover/HirBuilder.InterfaceInvokerDispatch.cs, Normalizer.InterfaceRegions.cs",
    ),
    (
        "indirect_call",
        r"indirect call through Val",
        "medium",
        "An indirect call target (delegate Invoke, virtual slot, or function pointer) lacked a resolved ABI. "
        "Check the receiver type and slot/field offset (method_code/invoke_impl for delegates, vtable offset for virtuals).",
        "src/Rewind.Analysis/Recover/HirBuilder.Calls.cs, HirBuilder.MethodInfoInvokers.cs",
    ),
    (
        "isinst_untranslated",
        r"runtime helper IsInst not translated",
        "medium",
        "A runtime type test (`x as T` / `x is T`) had an unresolved target class or element_class pointer. "
        "Check the dominating array/object provenance and rewrite as `x as T` / `x is T`.",
        "src/Rewind.Analysis/Recover/HirBuilder.RuntimeArrays.cs, HirBuilder.Calls.cs",
    ),
    (
        "object_not_kept",
        r"an instance method called on an object the code did not keep",
        "medium",
        "An instance call receiver was optimized/aliased or lost across a branch/phi. "
        "Trace the receiver register back to its dominating local, field, or `this`.",
        "src/Rewind.Analysis/Recover/HirBuilder.Calls.cs, Passes/ParkedAddresses.cs",
    ),
    (
        "paired_aggregate_return",
        r"complete paired aggregate return stored in an incompatible stack object",
        "medium",
        "A multi-register struct return (e.g., Vector2/Vector3/UniTask) overwrote a reused stack slot typed for a different struct. "
        "Split the stack slot into two separate typed locals.",
        "src/Rewind.Analysis/Recover/HirBuilder.Calls.cs, Passes/StackSplitting.cs",
    ),
    (
        "ref_over_fields",
        r"a reference stored over the fields of a struct",
        "low",
        "A single GC reference write overlaps a stack slot previously broken into scalar struct fields (often slot reuse). "
        "Separate the struct lifetime from the reference local lifetime.",
        "src/Rewind.Analysis/Passes/StackSplitting.cs, Recover/HirBuilder.Blocks.cs",
    ),
    (
        "half_reference",
        r"half of a reference used on its own",
        "low",
        "A 64-bit object reference was split into two 32-bit halves (common in memcpy/SIMD/zero-fill or packed struct copies). "
        "Reconstruct the whole 64-bit reference assignment.",
        "src/Rewind.Analysis/Recover/HirBuilder.BitFragments.cs, HirBuilder.Values.cs",
    ),
    (
        "aggregate_scalar_operand",
        r"aggregate scalar operand:",
        "high",
        "Method was emitted as a stub because a scalar/bitwise op operated on a whole struct or Nullable<T> "
        "(often a compiler-generated <>c__DisplayClass struct or packed Nullable<T> HasValue/Value word). "
        "Inspect the native instructions and map each lane/bit slice to its typed field.",
        "src/Rewind.Analysis/Recover/HirBuilder.Values.cs, HirBuilder.BitFragments.cs",
    ),
    (
        "undefined_value",
        r"native operation left in the code \(undefined\)",
        "low",
        "An uninitialized register survived lifting (often from a dead ClassInitSlow branch, LostRegister in a catch pad, "
        "or an unmodeled instruction). Trace the register's incoming paths before the use.",
        "src/Rewind.Analysis/Passes/UndefinedValues.cs, Recover/Normalizer.KnownClassInit.cs",
    ),
    (
        "wider_getter_read",
        r"unproved_wider_getter_field_read|getter return type cannot preserve field read",
        "medium",
        "A getter/property returned a value wider than or incompatible with the underlying field read. "
        "Inspect the native return register width and cast/mask against the declared property return type.",
        "src/Rewind.Analysis/Recover/HirBuilder.Values.cs, AccessorFolding.cs",
    ),
    (
        "stack_object_larger",
        r"a stack object handed to a call may be larger than it was taken to be",
        "medium",
        "A stack address was passed to a call whose extent exceeded the inferred frame object size. "
        "Check the callee's parameter/struct layout and ensure the frame local reserves the full struct size.",
        "src/Rewind.Analysis/Passes/StackPromotion.cs, Passes/StackSplitting.cs",
    ),
    (
        "write_instance_field_ptr",
        r"runtime helper WriteInstanceFieldData not translated",
        "medium",
        "Shared generic code wrote a field via runtime FieldInfo*. Resolve the RGCTX slot -> FieldInfo "
        "and rewrite as direct `obj.field = value;`.",
        "src/Rewind.Analysis/Recover/HirBuilder.Calls.cs, HirBuilder.DynamicGenericFrames.cs",
    ),
    (
        "array_address_as_data",
        r"ArrayAddress value used as data|native operation left in the code \(arrayaddress\)",
        "low",
        "An `&array[index]` pointer leaked into untyped dataflow. Match the consumer width and element type to rewrite as a ref element access.",
        "src/Rewind.Analysis/Recover/HirBuilder.ArrayAddresses.cs",
    ),
    (
        "statics_as_data",
        r"Statics value used as data|native operation left in the code \(statics\)",
        "low",
        "A class static-fields pointer leaked into dataflow (often an unresolved generic static field). Match offset against static field layout.",
        "src/Rewind.Analysis/Recover/HirBuilder.RuntimeFields.cs",
    ),
    (
        "fieldinfo_as_data",
        r"FieldInfo value used as data|native operation left in the code \(fieldinfo\)",
        "low",
        "A runtime FieldInfo* leaked into dataflow alongside an untranslated field helper. Resolve the FieldInfo slot to its FieldDef.",
        "src/Rewind.Analysis/Recover/HirBuilder.DynamicGenericFrames.cs",
    ),
    (
        "reference_byte_access",
        r"store: reference byte access has no exact typed or unmanaged view|load: reference byte access",
        "low",
        "A byte/sub-word load or store targeted a managed reference slot without a typed/unmanaged view. Check for struct field overlap or slot reuse.",
        "src/Rewind.Analysis/Recover/HirBuilder.Blocks.cs, HirBuilder.Values.cs",
    ),
]

COMPILED_RULES = [(cid, re.compile(pat), sev, recipe, files) for cid, pat, sev, recipe, files in GAP_RULES]


def classify(messages: list[str], reason: str | None) -> list[dict[str, str]]:
    haystack = list(messages)
    if reason:
        haystack.append(reason)
    seen: set[str] = set()
    hits: list[dict[str, str]] = []
    for text in haystack:
        for cid, rx, sev, _recipe, _files in COMPILED_RULES:
            if cid not in seen and rx.search(text):
                seen.add(cid)
                hits.append({"category": cid, "severity": sev})
    if not hits and haystack:
        hits.append({"category": "other", "severity": "medium"})
    return hits


class ElfReader:
    """Minimal ELF64 reader for extracting ARM64 disassembly slices."""

    def __init__(self, path: Path) -> None:
        self.data = path.read_bytes()
        e_phoff = struct.unpack_from("<Q", self.data, 32)[0]
        e_phentsize, e_phnum = struct.unpack_from("<HH", self.data, 54)
        self.segs: list[tuple[int, int, int]] = []
        for i in range(e_phnum):
            p_type, _flags, p_offset, p_vaddr, _paddr, p_filesz, _memsz, _align = struct.unpack_from(
                "<IIQQQQQQ", self.data, e_phoff + i * e_phentsize
            )
            if p_type == 1:
                self.segs.append((p_vaddr, p_filesz, p_offset))
        self.md = None
        try:
            from capstone import CS_ARCH_ARM64, CS_MODE_ARM, Cs  # type: ignore

            self.md = Cs(CS_ARCH_ARM64, CS_MODE_ARM)
        except Exception:
            self.md = None

    def read_va(self, va: int, size: int) -> bytes:
        for v, fs, off in self.segs:
            if v <= va < v + fs:
                take = min(size, fs - (va - v))
                return self.data[off + (va - v) : off + (va - v) + take]
        return b""

    def disasm_slice(self, start: int, end: int, max_bytes: int) -> list[str]:
        if self.md is None or end <= start:
            return []
        size = min(end - start, max_bytes)
        raw = self.read_va(start, size)
        return [f"0x{ins.address:X}: {ins.mnemonic} {ins.op_str}".strip() for ins in self.md.disasm(raw, start)]


def main() -> int:
    ap = argparse.ArgumentParser(description="Build structured gap-bundle.json and GAP-SUMMARY.md")
    ap.add_argument("out_dir", type=Path, help="mobwind output directory containing recovery-evidence.jsonl")
    ap.add_argument("--so", type=Path, default=None, help="Optional libil2cpp.so for ARM64 disassembly slices")
    ap.add_argument("--max-disasm-bytes", type=int, default=256)
    ap.add_argument("--max-entries", type=int, default=0, help="0 = all incomplete methods")
    args = ap.parse_args()

    evidence_path = args.out_dir / "recovery-evidence.jsonl"
    if not evidence_path.exists():
        raise FileNotFoundError(f"missing {evidence_path}")

    elf = ElfReader(args.so) if args.so and args.so.exists() else None
    rule_meta = {
        cid: {"severity": sev, "recipe": recipe, "mobwind_files": files}
        for cid, _pat, sev, recipe, files in GAP_RULES
    }

    entries: list[dict[str, Any]] = []
    cat_counts: Counter[str] = Counter()
    pure_counts: Counter[str] = Counter()
    native_callers: defaultdict[str, list[str]] = defaultdict(list)
    status_counts: Counter[str] = Counter()
    total_native = 0

    with evidence_path.open(encoding="utf-8") as fh:
        for line in fh:
            if not line.strip():
                continue
            row = json.loads(line)
            status = row.get("status", "")
            status_counts[status] += 1
            if row.get("body_address", "0x0") != "0x0":
                total_native += 1
            if status in ("clean", "complete", "recovered", "no_managed_body", "no_native_body", "generic_body_not_selected", "not_attempted"):
                continue

            problems = list(row.get("problems") or [])
            reason = row.get("reason")
            cats = classify(problems, reason)
            cat_names = [c["category"] for c in cats]
            for cname in cat_names:
                cat_counts[cname] += 1
            if len(cat_names) == 1:
                pure_counts[cat_names[0]] += 1

            full_name = f"{row['declaring_type']}::{row['method_name']}({', '.join(row.get('parameter_types') or [])})"
            unid_targets = sorted({c["target_address"] for c in (row.get("unidentified_native_calls") or [])})
            for t in unid_targets:
                native_callers[t].append(full_name)

            nrange = row.get("native_range") or {}
            disasm: list[str] = []
            if elf and nrange.get("start") and nrange.get("end"):
                start = int(nrange["start"], 16)
                end = int(nrange["end"], 16)
                disasm = elf.disasm_slice(start, end, args.max_disasm_bytes)

            if args.max_entries == 0 or len(entries) < args.max_entries:
                entries.append(
                    {
                        "method": full_name,
                        "assembly": row.get("assembly"),
                        "metadata_token": row.get("metadata_token"),
                        "body_address": row.get("body_address"),
                        "body_size_bytes": (
                            int(nrange["end"], 16) - int(nrange["start"], 16)
                            if nrange.get("start") and nrange.get("end")
                            else None
                        ),
                        "status": status,
                        "categories": cat_names,
                        "reason": reason,
                        "problems": problems,
                        "notes": row.get("notes") or [],
                        "unidentified_native_targets": unid_targets,
                        "recipes": [rule_meta[c]["recipe"] for c in cat_names if c in rule_meta],
                        "mobwind_files": [rule_meta[c]["mobwind_files"] for c in cat_names if c in rule_meta],
                        "disasm_preview": disasm,
                    }
                )

    shared_native = [
        {"target": target, "caller_count": len(callers), "sample_callers": callers[:5]}
        for target, callers in sorted(native_callers.items(), key=lambda kv: -len(kv[1]))
    ]

    bundle = {
        "schema_version": 1,
        "source_dir": str(args.out_dir),
        "disasm_included": elf is not None and elf.md is not None,
        "status_counts": dict(status_counts),
        "incomplete_count": len(entries),
        "category_summary": [
            {
                "category": cid,
                "total": cnt,
                "pure": pure_counts[cid],
                "severity": rule_meta.get(cid, {}).get("severity", "medium"),
                "recipe": rule_meta.get(cid, {}).get("recipe", "Inspect problems and native disassembly."),
                "mobwind_files": rule_meta.get(cid, {}).get("mobwind_files", ""),
            }
            for cid, cnt in cat_counts.most_common()
        ],
        "shared_unidentified_native_targets": shared_native[:40],
        "methods": entries,
    }

    bundle_path = args.out_dir / "gap-bundle.json"
    bundle_path.write_text(json.dumps(bundle, indent=2), encoding="utf-8")

    md_lines = [
        "# Gap Repair Summary",
        "",
        f"- Source output: `{args.out_dir}`",
        f"- Incomplete methods in bundle: **{len(entries)}**",
        f"- ARM64 disassembly included: **{bundle['disasm_included']}**",
        "",
        "## Category Breakdown",
        "",
        "| Category | Total | Pure | Severity | Mobwind Files |",
        "|---|---:|---:|---|---|",
    ]
    for item in bundle["category_summary"]:
        md_lines.append(
            f"| `{item['category']}` | {item['total']} | {item['pure']} | {item['severity']} | `{item['mobwind_files']}` |"
        )
    if shared_native:
        md_lines += [
            "",
            "## Top Shared Unidentified Native Targets",
            "",
            "| Target | Callers | Sample Caller |",
            "|---|---:|---|",
        ]
        for s in shared_native[:15]:
            sample = s["sample_callers"][0] if s["sample_callers"] else ""
            md_lines.append(f"| `{s['target']}` | {s['caller_count']} | `{sample}` |")
    md_lines += ["", "## Reconstruction Recipes", ""]
    for item in bundle["category_summary"]:
        md_lines.append(f"### `{item['category']}` ({item['total']} total, {item['pure']} pure)")
        md_lines.append(item["recipe"])
        md_lines.append("")

    summary_path = args.out_dir / "GAP-SUMMARY.md"
    summary_path.write_text("\n".join(md_lines), encoding="utf-8")
    print(f"wrote {bundle_path} ({len(entries)} incomplete methods, {len(cat_counts)} categories)")
    print(f"wrote {summary_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

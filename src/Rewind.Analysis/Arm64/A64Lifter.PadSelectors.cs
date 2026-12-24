using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Arm64;

public sealed partial class A64Lifter
{
    private readonly record struct PadSelectorValue(ulong Value, bool FromSelector);

    /// <summary>
    /// A nondecoded native cleanup may be omitted from selector flow only when none of its continuations
    /// returns to managed execution in this function. Follow exceptional edges too: end_catch and a
    /// no-return call can themselves throw, so neither spelling is treated as NoThrow.
    /// </summary>
    private bool SelectorCleanupLeavesFunction(ulong start, ItaniumExceptionTable table)
    {
        var known = new Dictionary<ulong, bool>();
        var active = new HashSet<ulong>();
        int budget = 64;
        bool Walk(ulong at)
        {
            if (known.TryGetValue(at, out bool prior)) return prior;
            if (--budget < 0 || !active.Add(at) || !PadInstructionAt(at, out A64Instruction instruction)) return false;
            bool result = false;
            try
            {
                switch (instruction.Op)
                {
                    case A64Op.Invalid or A64Op.Unknown or A64Op.Br or A64Op.Blr or A64Op.Ret or A64Op.Svc or A64Op.Sys or A64Op.Msr:
                        break;
                    case A64Op.Brk or A64Op.Udf or A64Op.Hlt:
                        result = true;
                        break;
                    case A64Op.B:
                        result = Walk(instruction.Target);
                        break;
                    case A64Op.BCond or A64Op.Cbz or A64Op.Cbnz or A64Op.Tbz or A64Op.Tbnz:
                        result = Walk(instruction.Target) && Walk(instruction.NextAddress);
                        break;
                    case A64Op.Bl:
                    {
                        if (instruction.Target == 0) break;
                        bool noReturn = NativeNoReturn.Proves(_ctx, _image, instruction.Target);
                        // This is only reachability of selector facts. An ordinary direct call may
                        // return and may throw: follow BOTH original continuations below. No argument,
                        // memory-effect, no-throw, or call-equivalence fact follows from this check.
                        var sites = table.CallSites.Where(site => site.Start < instruction.NextAddress && instruction.Address < site.End).ToList();
                        if (sites.Count > 1 || sites.Count == 1 &&
                            (sites[0].Start > instruction.Address || sites[0].End < instruction.NextAddress)) break;
                        bool exceptional = sites.Count == 0 || sites[0].LandingPad == 0 && sites[0].Action == 0 && !sites[0].CatchAll;
                        if (!exceptional && sites[0].LandingPad != 0)
                        {
                            ulong pad = CanonicalPad(sites[0].LandingPad, requireCurrentFunction: true);
                            exceptional = pad != 0 && Walk(pad);
                        }
                        result = exceptional && (noReturn || Walk(instruction.NextAddress));
                        break;
                    }
                    default:
                        result = Walk(instruction.NextAddress);
                        break;
                }
                known[at] = result;
                return result;
            }
            finally { active.Remove(at); }
        }
        return Walk(start);
    }

    /// <summary>
    /// An outer pad can keep its selected clause in a callee-saved register. A nested pad then tests
    /// "w1 == w29", or restores w1 after __cxa_end_catch, instead of comparing with an immediate.
    /// Propagate only exact register constants through the original normal edges and LSDA call edges.
    /// No memory value, unrecorded exception edge or ordinary object's predicate becomes a constant.
    /// </summary>
    private void SettlePreservedPadSelectors(ItaniumExceptionTable table, List<ulong> pads, long[] selectors,
        Dictionary<Block, A64Block> rawOf, Dictionary<ulong, Block> blockAt)
    {
        if (_fn.Problems.Count != 0 || _fn.Blocks.Count > 2048 ||
            rawOf.Values.Sum(raw => raw.Instructions.Count) > 16384 || pads.Count != selectors.Length)
            return;
        var selectorAt = new Dictionary<ulong, long>();
        for (int i = 0; i < pads.Count; i++)
        {
            if (selectors[i] <= 0) return;
            selectorAt[pads[i]] = selectors[i];
        }
        var exceptional = new Dictionary<ulong, (Block Block, long? Selector, List<A64Instruction>? Header)>();
        List<A64Instruction>? TraceNonBlockCatchHeader(ulong start, out Block? target)
        {
            target = null;
            var header = new List<A64Instruction>();
            ulong at = start;
            for (int step = 0; step < 8; step++)
            {
                if (blockAt.TryGetValue(at, out target)) return header;
                if (!PadInstructionAt(at, out A64Instruction ins) ||
                    ins.Op is A64Op.Invalid or A64Op.Unknown or A64Op.Svc or A64Op.Sys or A64Op.Msr or
                        A64Op.Br or A64Op.Blr or A64Op.Ret or A64Op.BCond or A64Op.Cbz or A64Op.Cbnz or
                        A64Op.Tbz or A64Op.Tbnz || ins.IsCall)
                    return null;
                if (ins.Op == A64Op.B) { at = ins.Target; continue; }
                header.Add(ins);
                at = ins.NextAddress;
            }
            return null;
        }
        foreach (var (block, raw) in rawOf)
        {
            ulong next = block.Start;
            foreach (A64Instruction instruction in raw.Instructions)
            {
                if (instruction.Address != next || (next & 3) != 0 || next < _fn.Address ||
                    next >= _fn.End || _fn.End - next < 4 || !_image.IsMapped(next, 4) ||
                    _image.U32(next) != instruction.Word || instruction.Op is A64Op.Invalid or A64Op.Unknown or A64Op.Svc or A64Op.Sys) return;
                next = instruction.NextAddress;
                if (!instruction.IsCall) continue;
                var sites = table.CallSites.Where(site => site.Start < next && instruction.Address < site.End).ToList();
                if (sites.Count == 0) continue; // No local landing pad for this native call.
                if (sites.Count != 1 || sites[0].Start > instruction.Address || sites[0].End < next) return;
                CallSite site = sites[0];
                if (site.LandingPad == 0) continue;
                ulong pad = CanonicalPad(site.LandingPad, requireCurrentFunction: true);
                if (pad == 0) return;
                List<A64Instruction>? header = null;
                long? selector;
                if (!blockAt.TryGetValue(pad, out Block? handler))
                {
                    // A foreign cleanup is not an absence-of-handler fact. Only exclude its edge
                    // after checking its original normal and exceptional continuations terminate.
                    if (!site.Catches)
                    {
                        if (!SelectorCleanupLeavesFunction(pad, table)) return;
                        continue;
                    }
                    // An unwind call's own catch pad (e.g. "mov x19, x0; mov w20, w1" falling into a
                    // decoded block) is not a CFG root in A64Cfg; trace its straight-line header into
                    // the first decoded block so selector tracking remains exact and sound.
                    if (site.Filter <= 0 || (header = TraceNonBlockCatchHeader(pad, out handler)) == null || handler == null)
                        return;
                    selector = site.Filter;
                }
                else
                {
                    selector = site.Catches && selectorAt.TryGetValue(pad, out long value) && value == site.Filter
                        ? value : null;
                }
                exceptional[instruction.Address] = (handler, selector, header);
            }
        }

        var input = new Dictionary<Block, Dictionary<int, PadSelectorValue>>();
        var output = new Dictionary<Block, Dictionary<int, PadSelectorValue>>();
        var work = new Queue<Block>();
        var queued = new HashSet<Block>();
        void Merge(Block block, Dictionary<int, PadSelectorValue> incoming)
        {
            bool changed = false;
            if (!input.TryGetValue(block, out var held))
            {
                input[block] = new(incoming);
                changed = true;
            }
            else
                foreach (int register in held.Keys.ToList())
                {
                    if (!incoming.TryGetValue(register, out var other) || held[register].Value != other.Value)
                    {
                        held.Remove(register);
                        changed = true;
                    }
                    else if (held[register].FromSelector && !other.FromSelector)
                    {
                        held[register] = other;
                        changed = true;
                    }
                }
            if (changed && queued.Add(block)) work.Enqueue(block);
        }
        void Clobbered(Dictionary<int, PadSelectorValue> state)
        {
            for (int r = 0; r <= 18; r++) state.Remove(r);
            state.Remove(30);
            state.Remove(VarFlags);
        }
        static bool Read(Dictionary<int, PadSelectorValue> state, byte register, bool wide, out PadSelectorValue value)
        {
            if (register == A64Instruction.Zr) { value = new(0, false); return true; }
            if (register >= A64Instruction.Zr || !state.TryGetValue(register, out value)) { value = default; return false; }
            if (!wide) value = value with { Value = (uint)value.Value };
            return true;
        }
        void Transfer(A64Instruction instruction, Dictionary<int, PadSelectorValue> state)
        {
            if (instruction.Op is A64Op.Invalid or A64Op.Unknown or A64Op.Vector or A64Op.Sys or A64Op.Svc or A64Op.Msr or
                A64Op.Cas or A64Op.Casp or A64Op.Swp or A64Op.LdAdd or A64Op.LdClr or A64Op.LdEor or A64Op.LdSet or
                A64Op.LdSmax or A64Op.LdSmin or A64Op.LdUmax or A64Op.LdUmin)
            {
                state.Clear();
                return;
            }
            PadSelectorValue? result = null, comparison = null;
            bool leftKnown = Read(state, instruction.Rn, instruction.Is64, out var left);
            if (instruction.Op == A64Op.Orr && instruction.Rn == A64Instruction.Zr &&
                instruction.Shift == A64Shift.Lsl && instruction.Amount == 0 &&
                Read(state, instruction.Rm, instruction.Is64, out var copied)) result = copied;
            else if (instruction.Op == A64Op.AddImm && !instruction.SetFlags && instruction.Imm == 0 && leftKnown)
                result = left;
            else if (instruction.Op is A64Op.MovZ or A64Op.MovN)
            {
                ulong value = (ulong)instruction.Imm << instruction.Amount;
                if (instruction.Op == A64Op.MovN) value = ~value;
                result = new PadSelectorValue(instruction.Is64 ? value : (uint)value, false);
            }
            if (instruction.SetFlags && instruction.Rd == A64Instruction.Zr && leftKnown)
            {
                PadSelectorValue? right = instruction.Op == A64Op.SubImm
                    ? new PadSelectorValue((ulong)instruction.Imm, false)
                    : instruction.Op == A64Op.SubReg && instruction.Shift == A64Shift.Lsl && instruction.Amount == 0 &&
                      Read(state, instruction.Rm, instruction.Is64, out var other) ? other : null;
                if (right is { } r && (left.FromSelector || r.FromSelector))
                    comparison = new PadSelectorValue(left.Value == r.Value ? 1UL : 0UL, true);
            }
            foreach (int register in WrittenVariables(instruction)) state.Remove(register);
            if (instruction.SetFlags || instruction.Op is A64Op.CcmpReg or A64Op.CcmpImm or A64Op.CcmnReg or A64Op.CcmnImm or
                A64Op.FCmp or A64Op.FCmpe or A64Op.FCcmp or A64Op.FCcmpe) state.Remove(VarFlags);
            if (result is { } known && instruction.Rd < A64Instruction.Zr)
                state[instruction.Rd] = instruction.Is64 ? known : known with { Value = (uint)known.Value };
            if (comparison is { } equal) state[VarFlags] = equal;
        }

        // No incoming argument is assumed constant. A selector is introduced only at the exact native
        // call's landing edge; joins keep a value only when every reaching edge agrees on it.
        Merge(_fn.Entry, []);
        int budget = 1_000_000;
        while (work.Count != 0)
        {
            Block block = work.Dequeue();
            queued.Remove(block);
            if (!rawOf.TryGetValue(block, out A64Block? raw)) return;
            var state = new Dictionary<int, PadSelectorValue>(input[block]);
            foreach (A64Instruction instruction in raw.Instructions)
            {
                if (--budget < 0) return;
                if (instruction.IsCall)
                {
                    if (exceptional.TryGetValue(instruction.Address, out var landing))
                    {
                        var raised = new Dictionary<int, PadSelectorValue>(state);
                        Clobbered(raised);
                        if (landing.Selector is long selector) raised[1] = new((ulong)selector, true);
                        if (landing.Header != null)
                            foreach (A64Instruction hIns in landing.Header)
                                Transfer(hIns, raised);
                        Merge(landing.Block, raised);
                    }
                    Clobbered(state);
                }
                else Transfer(instruction, state);
            }
            output[block] = state;
            foreach (Block successor in block.Succs) Merge(successor, state);
        }
        // Wait for convergence before changing any edge. A temporary fact from the first predecessor
        // must never remove another predecessor which would have contradicted that fact.
        foreach (var (block, state) in output)
        {
            A64Block raw = rawOf[block];
            if (_decided.Contains(block) || block.Succs.Count != 2 || raw.Instructions.Count == 0 ||
                raw.Instructions[^1] is not { Op: A64Op.BCond, Cond: 0 or 1 } branch ||
                !state.TryGetValue(VarFlags, out var equal) || !equal.FromSelector) continue;
            bool taken = branch.Cond == 0 ? equal.Value != 0 : equal.Value == 0;
            Block dead = block.Succs[taken ? 1 : 0];
            block.Succs.Remove(dead);
            dead.Preds.Remove(block);
            _decided.Add(block);
        }
    }
}

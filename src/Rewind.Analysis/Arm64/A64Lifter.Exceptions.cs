using Rewind.Analysis.Ir;
using Rewind.Analysis.X64;
using Rewind.Binary;

namespace Rewind.Analysis.Arm64;

/// <summary>
/// C++ exception handling as clang compiles it for AArch64 (the Itanium ABI), turned into the try regions the
/// rest of the pipeline knows from x64.
///
/// IL2CPP writes every managed try as "try { ... } catch (Il2CppExceptionWrapper&amp; e) { ... }". The calls in
/// the try block are listed in the function's exception table with a landing pad: code in the function itself
/// that the unwinder jumps to with the exception in x0 and the matched clause in x1. It calls
/// __cxa_begin_catch, which hands back the wrapper (whose first field is the managed exception), tests the
/// exception's class for each managed catch clause and leaves the C++ handler through __cxa_end_catch, after
/// which the code of the managed catch block runs as ordinary code of the function; or it throws the wrapper on
/// (__cxa_allocate_exception, __cxa_throw). A finally is the same with a handler that only keeps the exception.
///
/// So a landing pad is the handler of a try region, from the pad to the calls of __cxa_end_catch, and the code
/// after each of those is where the handler continues: what a catch funclet's continuation is on x64. The
/// region is the code that leads to the calls the pad protects. Regions can nest in protected code or in a
/// handler; every protected call must retain the nearest handler recorded by the native exception table.
/// </summary>
public sealed partial class A64Lifter
{
    private static readonly bool NoWidenedTries = Environment.GetEnvironmentVariable("REWIND_NO_WIDENED_TRIES") != null;
    private static readonly bool NoNestedHandlerEntries = Environment.GetEnvironmentVariable("REWIND_NO_NESTED_HANDLER_ENTRIES") != null;
    private static readonly bool NoLateTryStarts = Environment.GetEnvironmentVariable("REWIND_NO_LATE_TRY_STARTS") != null;
    /// <summary>Addresses where a try statement begins inside what would be one block: blocks are cut there (see Lift).</summary>
    private readonly HashSet<ulong> _lateStarts = [], _newStarts = [];
    private string? _ehFailure;
    private readonly Dictionary<Block, int> _gates = [];
    private readonly Dictionary<Block, (int Region, long Selector, List<int> Lost)> _landings = [];
    private readonly Dictionary<Block, Dictionary<int, long>> _landingConstants = [];
    private readonly Dictionary<Block, long> _clonedRethrowSlots = [];
    private ulong _beginCatch, _endCatch, _allocateException, _cxaThrow;
    private bool _importsKnown;

    private bool Fail(string why)
    {
        _ehFailure = why;
        return false;
    }

    private void FindUnwindImports()
    {
        if (_importsKnown) return;
        _importsKnown = true;
        if (_image is not ElfImage elf) return;
        foreach (var (stub, name) in elf.ImportStubs)
            switch (name)
            {
                case "__cxa_begin_catch": _beginCatch = stub; break;
                case "__cxa_end_catch": _endCatch = stub; break;
                case "__cxa_allocate_exception": _allocateException = stub; break;
                case "__cxa_throw": _cxaThrow = stub; break;
            }
    }

    /// <summary>Branches whose way is known before lifting (a landing pad's test of the clause it was entered for).</summary>
    private readonly HashSet<Block> _decided = [];

    /// <summary>The code a landing pad leads to: clang gives calls separate pads that only jump to one shared handler.</summary>
    internal ulong CanonicalPad(ulong pad, bool requireCurrentFunction = false)
    {
        bool InFunction(ulong at) => (at & 3) == 0 && at >= _fn.Address && at < _fn.End && _fn.End - at >= 4;
        for (int hop = 0; hop < 4; hop++)
        {
            // The proof hashes this function only. Do not depend on an external trampoline even when it
            // eventually jumps back to an internal pad. The ordinary lifter keeps its existing behavior.
            if (requireCurrentFunction && !InFunction(pad)) return 0;
            if (!_image.IsMapped(pad, 4)) return requireCurrentFunction ? 0 : pad;
            A64Instruction first = A64Decoder.Decode(_image.U32(pad), pad);
            if (first.Op != A64Op.B) return pad;
            pad = first.Target;
        }
        return requireCurrentFunction && !InFunction(pad) ? 0 : pad;
    }

    /// <summary>
    /// Whether a call site holds a call of the program, and not only the runtime's own calls of a handler: the
    /// landing pad of an __cxa_end_catch (where clang has the catch's destructors run when ending the catch
    /// throws) is no try region of the program.
    /// </summary>
    private bool ProtectsProgramCalls(CallSite site)
    {
        for (ulong at = site.Start; at < site.End && _image.IsMapped(at, 4); at += 4)
        {
            A64Instruction i = A64Decoder.Decode(_image.U32(at), at);
            if (i.IsCall && !IsUnwindCall(i)) return true;
        }
        return false;
    }

    private bool IsUnwindCall(in A64Instruction i) =>
        i.Op == A64Op.Bl && i.Target != 0 && (i.Target == _beginCatch || i.Target == _endCatch || i.Target == _allocateException);

    /// <summary>The first instruction after the prologue (stack allocation, register saves, frame pointer).</summary>
    private ulong PrologueEnd(ulong start)
    {
        ulong at = start;
        for (int k = 0; k < 24 && _image.IsMapped(at, 4); k++, at += 4)
        {
            A64Instruction i = A64Decoder.Decode(_image.U32(at), at);
            bool part = (i.Op == A64Op.SubImm && !i.SetFlags && i.Rd == A64Instruction.Sp && i.Rn == A64Instruction.Sp) ||
                        (i.Op is A64Op.Stp or A64Op.Str && i.Rn == A64Instruction.Sp) ||
                        (i.Op == A64Op.AddImm && !i.SetFlags && i.Rd == 29 && i.Rn == A64Instruction.Sp) ||
                        i.Op == A64Op.Nop;
            if (!part) break;
        }
        return at;
    }

    /// <summary>
    /// Builds the try regions of a function whose exception table has landing pads that catch: tags each block
    /// with its region, puts a gate before each region's entry and a landing block before its handler. False
    /// when the shape is not one this handles.
    /// </summary>
    private bool PlanRegions(ItaniumExceptionTable table, List<ulong> pads, Dictionary<Block, A64Block> rawOf, Dictionary<ulong, Block> blockAt)
    {
        foreach (ulong pad in pads)
            if (!blockAt.ContainsKey(pad)) return Fail("landing pad not decoded");
        // A pad that ends a catch before beginning one passes the exception out of a handler it was raised in: it
        // leaves that catch and goes on to the handler around it. That end of a catch ends no handler.
        var passing = new HashSet<Block>();
        foreach (ulong address in pads)
        {
            Block b = blockAt[address];
            for (int hop = 0; hop < 4 && rawOf.TryGetValue(b, out A64Block? raw); hop++)
            {
                if (raw.Instructions.Any(i => i.Op == A64Op.Bl && i.Target == _beginCatch && _beginCatch != 0)) break;
                if (raw.Instructions.Count != 0 && raw.Instructions[^1].Op == A64Op.Bl && raw.Instructions[^1].Target == _endCatch && _endCatch != 0)
                {
                    passing.Add(b);
                    break;
                }
                if (b.Succs.Count != 1) break;
                b = b.Succs[0];
            }
        }
        bool EndsCatch(Block b) => !passing.Contains(b) && rawOf.TryGetValue(b, out A64Block? raw) && raw.Instructions.Count != 0 &&
                                   raw.Instructions[^1].Op == A64Op.Bl && raw.Instructions[^1].Target == _endCatch && _endCatch != 0;
        bool ThrowsOut(Block b) => rawOf.TryGetValue(b, out A64Block? raw) && raw.Instructions.Count != 0 &&
                                   raw.Instructions[^1].Op == A64Op.Bl && raw.Instructions[^1].Target == _cxaThrow && _cxaThrow != 0;
        HashSet<Block> Reach(Block from)
        {
            var seen = new HashSet<Block>();
            var work = new Stack<Block>();
            work.Push(from);
            while (work.Count > 0)
            {
                Block b = work.Pop();
                if (!seen.Add(b) || EndsCatch(b) || ThrowsOut(b)) continue;
                foreach (Block s in b.Succs) work.Push(s);
            }
            return seen;
        }

        var sites = table.CallSites.Where(c => c.Catches && ProtectsProgramCalls(c)).ToList();
        var padSelector = new long[pads.Count];
        for (int i = 0; i < pads.Count; i++)
        {
            var filters = sites.Where(c => CanonicalPad(c.LandingPad) == pads[i]).Select(c => c.Filter).Distinct().ToList();
            if (filters.Count != 1) return Fail("a landing pad entered for different catch clauses");
            padSelector[i] = filters[0];
        }
        // A landing pad first tests the clause it was entered for: known here, so only one way is taken. (The pad
        // may copy the clause number elsewhere first, "mov x21, x1; ...; cmp w21, #1", and the test may come a
        // block or two later.)
        _decided.Clear();
        for (int t = 0; t < pads.Count; t++)
        {
            Block b = blockAt[pads[t]];
            var copies = new HashSet<byte> { 1 };
            for (int hop = 0; hop < 8 && rawOf.TryGetValue(b, out A64Block? raw); hop++)
            {
                int test = -1;
                for (int k = 0; k < raw.Instructions.Count - 1; k++)
                {
                    A64Instruction ins = raw.Instructions[k];
                    if (ins.Op == A64Op.SubImm && ins.SetFlags && ins.Rd == A64Instruction.Zr && copies.Contains(ins.Rn))
                    {
                        test = k;
                        continue;
                    }
                    if (ins.SetFlags || ins.Op is A64Op.FCmp or A64Op.FCmpe or A64Op.CcmpImm or A64Op.CcmpReg or A64Op.CcmnImm or A64Op.CcmnReg
                            or A64Op.FCcmp or A64Op.FCcmpe)
                        test = -1;
                    bool copy = (ins.Op == A64Op.Orr && ins.Rn == A64Instruction.Zr && ins.Amount == 0 && copies.Contains(ins.Rm)) ||
                                (ins.Op == A64Op.AddImm && !ins.SetFlags && ins.Imm == 0 && copies.Contains(ins.Rn));
                    foreach (byte r in copies.ToList())
                        if (A64Cfg.Writes(ins, r)) copies.Remove(r);
                    if (copy) copies.Add(ins.Rd);
                    if (ins.IsCall) copies.Clear();
                }
                if (raw.End == BlockEnd.Branch && b.Succs.Count == 2 && raw.Instructions[^1].Op == A64Op.BCond)
                {
                    A64Instruction branch = raw.Instructions[^1];
                    if (test >= 0 && branch.Cond is 0 or 1)
                    {
                        bool equal = padSelector[t] == raw.Instructions[test].Imm;
                        bool taken = branch.Cond == 0 ? equal : !equal;
                        Block dead = b.Succs[taken ? 1 : 0];
                        b.Succs.Remove(dead);
                        dead.Preds.Remove(b);
                        _decided.Add(b);
                    }
                    break;
                }
                // (A copy of the clause made in the last instruction of a block.)
                A64Instruction last = raw.Instructions[^1];
                if ((last.Op == A64Op.Orr && last.Rn == A64Instruction.Zr && last.Amount == 0 && copies.Contains(last.Rm)) ||
                    (last.Op == A64Op.AddImm && !last.SetFlags && last.Imm == 0 && copies.Contains(last.Rn)))
                    copies.Add(last.Rd);
                if (b.Succs.Count != 1 || raw.End is not (BlockEnd.FallThrough or BlockEnd.Jump)) break;
                b = b.Succs[0];
            }
        }

        SettlePreservedPadSelectors(table, pads, padSelector, rawOf, blockAt);

        // Keep the same settled selector edges and runtime-call boundary for later native diagnostics.
        // Publish only after the complete region plan succeeds; the fallback lift carries no such proof.
        HashSet<ulong> outsideManagedFlow = CallsOutsideManagedExceptionFlow(table, pads, rawOf, blockAt);

        // Pads whose code meets belong to one try region: clang gives calls pads of their own where the registers
        // need different fixing up before the shared handler.
        var reach = pads.Select(p => Reach(blockAt[p])).ToList();
        int[] parent = Enumerable.Range(0, pads.Count).ToArray();
        int Find(int x) => parent[x] == x ? x : parent[x] = Find(parent[x]);
        for (int i = 0; i < pads.Count; i++)
            for (int j = i + 1; j < pads.Count; j++)
                if (reach[i].Overlaps(reach[j])) parent[Find(i)] = Find(j);
        var roots = Enumerable.Range(0, pads.Count).Select(Find).Distinct().OrderBy(r => pads[r]).ToList();
        int count = roots.Count;
        int[] regionOfPad = Enumerable.Range(0, pads.Count).Select(i => roots.IndexOf(Find(i))).ToArray();
        int SitesOf(int pad) => sites.Count(c => CanonicalPad(c.LandingPad) == pads[pad]);
        var primary = new int[count];
        for (int t = 0; t < count; t++)
            primary[t] = Enumerable.Range(0, pads.Count).Where(i => regionOfPad[i] == t).OrderByDescending(SitesOf).ThenBy(i => pads[i]).First();
        for (int t = 0; t < count; t++) _fn.TryRegions.Add(new TryRegionInfo { Index = t, Funclet = pads[primary[t]] });
        int RegionOfCall(ulong address)
        {
            foreach (CallSite site in table.CallSites)
                if (address >= site.Start && address < site.End)
                    return site.Catches && ProtectsProgramCalls(site) && pads.IndexOf(CanonicalPad(site.LandingPad)) is int pad and >= 0 ? regionOfPad[pad] : -1;
            return -1;
        }
        var selector = new long[count];
        for (int t = 0; t < count; t++)
        {
            var filters = Enumerable.Range(0, pads.Count).Where(i => regionOfPad[i] == t).Select(i => padSelector[i]).Distinct().ToList();
            if (filters.Count != 1) return Fail("the landing pads of one try region enter different catch clauses");
            selector[t] = filters[0];
        }

        // Prove saved-register constants across every original normal AND
        // exceptional path, before the alternate prefixes below are removed.
        var nativeConstants = LandingConstants(table, rawOf, blockAt);
        var restoredConstants = new Dictionary<int, long>[count];
        for (int t = 0; t < count; t++)
        {
            restoredConstants[t] = [];
            var common = new HashSet<Block>(reach[primary[t]]);
            foreach (int pad in Enumerable.Range(0, pads.Count).Where(i => regionOfPad[i] == t))
                common.IntersectWith(reach[pad]);
            Block cursor = blockAt[pads[primary[t]]];
            var seen = new HashSet<Block>();
            var written = new HashSet<int>();
            bool safe = true;
            while (!common.Contains(cursor))
            {
                if (!seen.Add(cursor) || !rawOf.TryGetValue(cursor, out var raw) ||
                    cursor.Succs.Count != 1 || raw.End is not (BlockEnd.Jump or BlockEnd.FallThrough))
                { safe = false; break; }
                foreach (var ins in raw.Instructions)
                {
                    // Restoring a constant before a prefix is valid only if that
                    // prefix cannot observe it: permit exception/selector copies.
                    if (ins.Op is A64Op.Nop or A64Op.B) continue;
                    if (ins.Op != A64Op.Orr || !ins.Is64 || ins.SetFlags ||
                        ins.Rn != A64Instruction.Zr || ins.Rm > 1 ||
                        ins.Amount != 0 || ins.Shift != A64Shift.Lsl)
                    { safe = false; break; }
                    written.Add(ins.Rd);
                }
                if (!safe) break;
                cursor = cursor.Succs[0];
            }
            if (safe && nativeConstants.TryGetValue(cursor, out var values))
                for (int r = 19; r <= 29; r++)
                    if (!written.Contains(r) && values[r] is long value)
                        restoredConstants[t].Add(r, value);
        }

        // The other pads of a region: equivalent ones are dropped into the main pad; pads with genuinely
        // different setups are kept and entered through a per-call pad-state switch at the region landing.
        var dropped = new HashSet<Block>();
        var padLost = new SortedSet<int>[count];
        var keptPads = new Dictionary<int, List<int>>();
        var keptPadFailure = new Dictionary<int, string>();
        var mergedPads = new HashSet<int>();
        for (int t = 0; t < count; t++)
        {
            padLost[t] = [];
            HashSet<Block> main = reach[primary[t]];
            var others = Enumerable.Range(0, pads.Count).Where(i => regionOfPad[i] == t && i != primary[t]).ToList();
            if (others.Count == 0) continue;
            var regionReach = new HashSet<Block>(main);
            foreach (int other in others) regionReach.UnionWith(reach[other]);
            var candidateDropped = new HashSet<Block>();
            var remaining = new List<int>();
            foreach (int other in others)
            {
                if (EquivalentLandingPads(blockAt[pads[primary[t]]], blockAt[pads[other]],
                        padSelector[primary[t]], padSelector[other], regionReach, main, reach[other], rawOf, EndsCatch, table))
                {
                    mergedPads.Add(other);
                    foreach (Block b in reach[other])
                        if (!main.Contains(b)) candidateDropped.Add(b);
                }
                else remaining.Add(other);
            }
            if (remaining.Count == 0)
            {
                dropped.UnionWith(candidateDropped);
                continue;
            }
            var mainOwn = new HashSet<Block>(main);
            foreach (int other in remaining) mainOwn.ExceptWith(reach[other]);
            // Compare complete prefix values before declaring that an
            // intermediate ADRP differs from the primary prefix's final LDR.
            var sameSetup = new Dictionary<(int Pad, int Variable), bool>();
            var sameFloatSetup = new Dictionary<int, bool>();
            bool SameSetup(int other, int variable)
            {
                if (sameSetup.TryGetValue((other, variable), out bool known)) return known;
                var common = new HashSet<Block>(main);
                common.IntersectWith(reach[other]);
                List<A64Instruction>? Prefix(int index)
                {
                    var result = new List<A64Instruction>();
                    var seen = new HashSet<Block>();
                    Block block = blockAt[pads[index]];
                    while (!common.Contains(block))
                    {
                        if (!seen.Add(block) || result.Count > 64 || !rawOf.TryGetValue(block, out var raw) ||
                            block.Succs.Count != 1 || raw.End is not (BlockEnd.Jump or BlockEnd.FallThrough)) return null;
                        result.AddRange(raw.End == BlockEnd.Jump ? raw.Instructions.Take(raw.Instructions.Count - 1) : raw.Instructions);
                        block = block.Succs[0];
                    }
                    return result;
                }
                bool equal = false;
                if (Prefix(primary[t]) is { } left && Prefix(other) is { } right)
                {
                    equal = A64LandingPadSetup.EquivalentRegister(left, right, variable);
                    if (!equal)
                    {
                        if (!sameFloatSetup.TryGetValue(other, out bool same))
                            sameFloatSetup[other] = same = SameLandingFloatSetup(left, right, pads[other], table, rawOf, blockAt);
                        equal = same;
                    }
                }
                return sameSetup[(other, variable)] = equal;
            }
            var mainWrites = new Dictionary<int, uint>();
            foreach (Block b in mainOwn)
                foreach (A64Instruction ins in rawOf[b].Instructions)
                    foreach (int v in WrittenVariables(ins))
                        mainWrites[v] = ins.Word;
            foreach (int other in remaining)
            {
                string? mismatch = null;
                var localLost = new List<int>();
                foreach (Block b in reach[other])
                {
                    if (main.Contains(b)) continue;
                    foreach (A64Instruction ins in rawOf[b].Instructions)
                        foreach (int v in ins.IsCall ? [] : WrittenVariables(ins))
                        {
                            if (mainWrites.TryGetValue(v, out uint word))
                            {
                                if (word != ins.Word && !SameSetup(other, v))
                                {
                                    mismatch = $"the landing pads of one try region set up registers differently (register {v}; primary pad 0x{pads[primary[t]]:X}; other pad 0x{pads[other]:X}, instruction 0x{ins.Address:X})";
                                    break;
                                }
                                continue;
                            }
                            localLost.Add(v);
                        }
                    if (mismatch != null) break;
                }
                if (mismatch != null)
                {
                    if (NoPadStates) return Fail(mismatch);
                    if (!keptPads.TryGetValue(t, out List<int>? kept)) keptPads[t] = kept = [primary[t]];
                    kept.Add(other);
                    keptPadFailure.TryAdd(t, mismatch);
                    continue;
                }
                padLost[t].UnionWith(localLost);
                mergedPads.Add(other);
                foreach (Block b in reach[other])
                    if (!main.Contains(b)) candidateDropped.Add(b);
            }
            // A block reached by a kept pad must stay live even if an equivalent sibling pad also reached it.
            var keptReach = new HashSet<Block>();
            if (keptPads.TryGetValue(t, out List<int>? keptInRegion))
                foreach (int k in keptInRegion)
                    keptReach.UnionWith(reach[k]);
            foreach (Block b in candidateDropped)
                if (!keptReach.Contains(b)) dropped.Add(b);
        }

        // Code reached neither from the entry nor from a landing pad - the ways the settled tests leave - is gone.
        var live = new HashSet<Block>();
        var walk = new Stack<Block>();
        walk.Push(_fn.Blocks[0]);
        for (int t = 0; t < count; t++) walk.Push(blockAt[pads[primary[t]]]);
        foreach (List<int> kept in keptPads.Values)
            foreach (int pad in kept)
                walk.Push(blockAt[pads[pad]]);
        while (walk.Count > 0)
        {
            Block b = walk.Pop();
            if (dropped.Contains(b) || !live.Add(b)) continue;
            foreach (Block s in b.Succs) walk.Push(s);
        }
        foreach (Block b in _fn.Blocks)
            if (!live.Contains(b)) dropped.Add(b);
        // A secondary pad may be replaced only as an exceptional entry. If ordinary live code still
        // enters its private prefix, dropping it would remove an executable path, not an unused pad.
        if (!live.Contains(_fn.Entry) || primary.Any(i => !live.Contains(blockAt[pads[i]])) ||
            live.Any(b => b.Succs.Any(dropped.Contains)))
            return Fail("discarded landing-pad code is still entered by live code");
        var parentBlocks = _fn.Blocks.Where(b => !dropped.Contains(b)).ToList();

        // The handlers: from each landing pad up to where it ends the catch.
        var handlerOf = new Dictionary<Block, int>();
        var continuations = new List<Block>[count];
        for (int t = 0; t < count; t++)
        {
            continuations[t] = [];
            Block pad = blockAt[pads[primary[t]]];
            var work = new Stack<Block>();
            work.Push(pad);
            if (keptPads.TryGetValue(t, out List<int>? keptHere))
                foreach (int k in keptHere)
                    work.Push(blockAt[pads[k]]);
            while (work.Count > 0)
            {
                Block b = work.Pop();
                if (handlerOf.TryGetValue(b, out int other))
                {
                    if (other != t) return Fail($"two handlers share code (0x{b.Start:X})");
                    continue;
                }
                handlerOf[b] = t;
                if (ThrowsOut(b)) continue;
                bool ends = EndsCatch(b);
                foreach (Block s in b.Succs)
                    if (ends)
                    {
                        if (!continuations[t].Contains(s)) continuations[t].Add(s);
                    }
                    else work.Push(s);
            }
        }
        var handlerCalls = new List<(Block Block, int Handler, int Region)>();
        foreach (var (b, t) in handlerOf)
        {
            if (b.Preds.FirstOrDefault(p => !handlerOf.ContainsKey(p) && !dropped.Contains(p)) is { } outsider)
                return Fail($"a handler is also reached by the function's own code (0x{b.Start:X} from 0x{outsider.Start:X})");
            foreach (A64Instruction ins in rawOf[b].Instructions)
                if (ins.IsCall && !IsUnwindCall(ins) && RegionOfCall(ins.Address) is int u and >= 0) handlerCalls.Add((b, t, u));
        }
        // When an inner handler's EndsCatch continuation jumps to a shared non-pad rethrow tail
        // inside an outer handler (common when catch(E1) { ... } shares its __cxa_allocate_exception
        // + __cxa_throw tail with an inner cleanup pad), clone that short self-contained ThrowsOut
        // chain outside handlerOf so neither handler invariant is violated.
        var padBlocks = pads.Select(p => blockAt[p]).ToHashSet();
        for (int t = 0; t < count; t++)
        {
            for (int ci = 0; ci < continuations[t].Count; ci++)
            {
                Block shared = continuations[t][ci];
                if (!handlerOf.TryGetValue(shared, out int owner) || owner == t || padBlocks.Contains(shared))
                    continue;
                // Collect a small acyclic chain (<= 4 blocks, all non-pad blocks inside `owner`)
                // whose only calls are __cxa_allocate_exception / __cxa_throw / unwind and ending in ThrowsOut.
                var chain = new List<Block>();
                var inChain = new HashSet<Block>();
                Block? cur = shared;
                bool okChain = true;
                while (cur != null)
                {
                    if (chain.Count >= 4 || !inChain.Add(cur) || padBlocks.Contains(cur) ||
                        !handlerOf.TryGetValue(cur, out int curOwner) || curOwner != owner ||
                        !rawOf.TryGetValue(cur, out A64Block? curRaw) || curRaw.Instructions.Count > 24 ||
                        curRaw.Instructions.Any(i => i.IsCall && !IsUnwindCall(i) &&
                            !(i.Op == A64Op.Bl && (i.Target == _allocateException || i.Target == _cxaThrow))))
                    { okChain = false; break; }
                    chain.Add(cur);
                    if (ThrowsOut(cur)) break;
                    if (cur.Succs.Count != 1) { okChain = false; break; }
                    cur = cur.Succs[0];
                }
                if (!okChain || chain.Count == 0 || !ThrowsOut(chain[^1])) continue;
                var enders = handlerOf.Where(kv => kv.Value == t && EndsCatch(kv.Key) && kv.Key.Succs.Contains(shared))
                    .Select(kv => kv.Key).ToList();
                if (enders.Count == 0) continue;
                var clones = new Block[chain.Count];
                long rethrowSlot = -0x380000L - 0x1000L * _clonedRethrowSlots.Count;
                for (int k = 0; k < chain.Count; k++)
                {
                    var clone = new Block { Id = _fn.Blocks.Count, Start = chain[k].Start, End = chain[k].End, Scope = -1 };
                    _fn.Blocks.Add(clone);
                    parentBlocks.Add(clone);
                    rawOf[clone] = rawOf[chain[k]];
                    _clonedRethrowSlots[clone] = rethrowSlot;
                    clones[k] = clone;
                    if (k > 0)
                    {
                        clones[k - 1].Succs.Add(clone);
                        clone.Preds.Add(clones[k - 1]);
                    }
                }
                foreach (Block ender in enders)
                {
                    for (int si = 0; si < ender.Succs.Count; si++)
                        if (ReferenceEquals(ender.Succs[si], shared))
                        {
                            ender.Succs[si] = clones[0];
                            clones[0].Preds.Add(ender);
                        }
                    shared.Preds.RemoveAll(p => ReferenceEquals(p, ender));
                }
                continuations[t][ci] = clones[0];
            }
        }
        for (int t = 0; t < count; t++)
            if (continuations[t].FirstOrDefault(handlerOf.ContainsKey) is { } inside)
                return Fail("a catch continues inside a handler" + (Environment.GetEnvironmentVariable("REWIND_EH_DEBUG") != null ? $" (t={t} pad=0x{pads[primary[t]]:X} -> s=0x{inside.Start:X} in h={handlerOf[inside]} pad=0x{pads[primary[handlerOf[inside]]]:X})" : ""));

        // Which regions the calls of each block of the function's own code belong to (-1: none).
        var callRegions = new Dictionary<Block, HashSet<int>>();
        foreach (Block b in parentBlocks)
        {
            if (handlerOf.ContainsKey(b) || !rawOf.TryGetValue(b, out A64Block? raw)) continue;
            foreach (A64Instruction ins in raw.Instructions)
            {
                if (!ins.IsCall || IsUnwindCall(ins)) continue;
                if (!callRegions.TryGetValue(b, out HashSet<int>? set)) callRegions[b] = set = [];
                set.Add(RegionOfCall(ins.Address));
            }
        }
        // (A call that no landing pad protects cannot throw, or is outside every try: either way it belongs to no region.)
        if (callRegions.Values.Any(s => s.Count(r => r >= 0) > 1)) return Fail("a block mixes calls of different try regions");
        var protectedCalls = new List<Block>[count];
        for (int t = 0; t < count; t++)
            protectedCalls[t] = callRegions.Where(kv => kv.Value.Contains(t)).Select(kv => kv.Key).ToList();

        // A surrounding try can have no ordinary calls before its nested try.
        // Its first visible calls are in the nested catch protocol or after
        // that catch. Those native LSDA edges require the whole nested try to
        // lie inside the surrounding region, rather than starting the outer
        // region halfway through its handler. Keep genuinely mixed or cyclic
        // handler protection unsupported and explicit.
        var surrounds = new Dictionary<int, int>();
        foreach (var group in handlerCalls.GroupBy(link => link.Handler))
        {
            int[] targets = group.Select(link => link.Region).Distinct().ToArray();
            if (targets.Length != 1 || targets[0] == group.Key || protectedCalls[targets[0]].Count == 0)
                continue;
            surrounds[group.Key] = targets[0];
        }
        foreach (int nested in surrounds.Keys)
        {
            var seen = new HashSet<int> { nested };
            for (int region = nested; surrounds.TryGetValue(region, out int outer); region = outer)
                if (!seen.Add(outer)) return Fail("cyclic protection of catch handlers");
        }
        var requiredCalls = protectedCalls.Select(blocks => new HashSet<Block>(blocks)).ToArray();
        for (int round = 0; round < count; round++)
        {
            bool grew = false;
            foreach (var (nested, outer) in surrounds)
            {
                int before = requiredCalls[outer].Count;
                requiredCalls[outer].UnionWith(requiredCalls[nested]);
                grew |= requiredCalls[outer].Count != before;
            }
            if (!grew) break;
        }

        // Control flow of the function's own code, with the exceptional edges from protected calls to where
        // their handler continues.
        var own = parentBlocks.Where(b => !handlerOf.ContainsKey(b)).ToList();
        var ownSet = new HashSet<Block>(own);
        var succs = new Dictionary<Block, List<Block>>();
        var preds = new Dictionary<Block, List<Block>>();
        foreach (Block b in own)
        {
            succs[b] = b.Succs.Where(ownSet.Contains).ToList();
            preds[b] = b.Preds.Where(ownSet.Contains).ToList();
        }
        for (int t = 0; t < count; t++)
            foreach (Block from in protectedCalls[t])
                foreach (Block to in continuations[t])
                    if (ownSet.Contains(to) && !succs[from].Contains(to))
                    {
                        succs[from].Add(to);
                        preds[to].Add(from);
                    }
        Dictionary<Block, Block> idom = X64Lifter.Dominators(own[0], succs, preds);
        bool Dominates(Block a, Block b)
        {
            for (Block? x = b; x != null; x = idom.TryGetValue(x, out Block? up) && !ReferenceEquals(up, x) ? up : null)
                if (ReferenceEquals(x, a)) return true;
            return false;
        }

        var found = new List<(int Region, Block Entry, HashSet<Block> Body)>();
        for (int t = 0; t < count; t++)
        {
            List<Block> must = requiredCalls[t].OrderBy(b => b.Start).ToList();
            if (must.Count == 0 || must.Any(b => !idom.ContainsKey(b))) continue; // nothing in it can raise an exception
            Block entry = must[0];
            foreach (Block b in must.Skip(1))
                while (!Dominates(entry, b)) entry = idom[entry];
            HashSet<Block> Body(Block start)
            {
                var blocks = new HashSet<Block>(must) { start };
                var work = new Stack<Block>(must);
                while (work.Count > 0)
                {
                    Block b = work.Pop();
                    if (ReferenceEquals(b, start)) continue;
                    foreach (Block p in preds[b])
                        if (!continuations[t].Contains(p) && Dominates(start, p) && blocks.Add(p)) work.Push(p);
                }
                return blocks;
            }
            var body = Body(entry);
            // A way into the protected code that passes by its first block (code the compiler shares between
            // two paths, a branch around the first call): the try statement starts higher up, where all the ways
            // in meet.
            for (int round = 0; round < 8 && !NoWidenedTries; round++)
            {
                Block? stray = null;
                foreach (Block b in body)
                {
                    if (ReferenceEquals(b, entry)) continue;
                    foreach (Block p in preds[b])
                        if (!body.Contains(p) && !continuations[t].Contains(p)) { stray = p; break; }
                    if (stray != null) break;
                }
                if (stray == null) break;
                Block widened = entry;
                for (int guard = 0; guard < 256 && !Dominates(widened, stray) && idom.TryGetValue(widened, out Block? up) && !ReferenceEquals(up, widened); guard++)
                    widened = up;
                if (!Dominates(widened, stray) || ReferenceEquals(widened, entry)) break;
                entry = widened;
                body = Body(entry);
            }
            // The table lists the calls a landing pad protects, not where the try statement begins. Where its ways
            // part in a block that holds none of those calls, the statement begins no earlier than the branch that
            // ends the block: what stands before the branch - calls no pad protects among it, as the "new T()" of a
            // using statement - is before the try statement, and registers set there are set when the handler runs.
            if (!NoLateTryStarts && !must.Contains(entry) && rawOf.TryGetValue(entry, out A64Block? parting) && parting.Instructions.Count > 1 &&
                parting.End is BlockEnd.Branch or BlockEnd.Switch)
            {
                ulong at = parting.Instructions[^1].Address;
                if (!_lateStarts.Contains(at)) _newStarts.Add(at);
            }
            if (body.Any(continuations[t].Contains)) return Fail("the catch continues inside its own try region");
            if (ReferenceEquals(entry, own[0])) return Fail("try region entry not found");
            found.Add((t, entry, body));
        }

        foreach (var (nested, outer) in surrounds)
        {
            var child = found.FirstOrDefault(region => region.Region == nested).Body;
            var parentBody = found.FirstOrDefault(region => region.Region == outer).Body;
            if (child == null || parentBody == null || !child.IsSubsetOf(parentBody))
                return Fail("native catch protection does not form nested try regions");
        }

        if (!FindHandlerTries(handlerCalls, protectedCalls, handlerOf,
                primary.Select(i => blockAt[pads[i]]).ToArray(), found)) return false;
        // Handler scopes must exist before carving out a try inside one. Do not overwrite those nested
        // protected scopes with the original native handler membership after inserting the gates.
        foreach (var (b, t) in handlerOf) b.Scope = 2 * t + 1;

        // Outermost first: a region's code is carved out of the scope its try statement is in.
        var made = new List<(int Region, Block Entry, HashSet<Block> Body)>();
        int ProtectionDepth(int region)
        {
            int depth = 0;
            while (surrounds.TryGetValue(region, out int outer)) { region = outer; depth++; }
            return depth;
        }
        foreach (var (t, entry0, body0) in found.OrderByDescending(f => f.Body.Count).ThenBy(f => ProtectionDepth(f.Region)))
        {
            Block entry = entry0;
            HashSet<Block> body = body0;
            int outer = entry.Scope;
            // If an enclosing region already carved itself out with ResolveMultiEntryRegion, this inner
            // region's untrimmed dominator `entry0` sits outside that enclosing scope while all of its
            // required calls sit inside it. Narrow `outer` to that single enclosing call scope and drop
            // the blocks outside it before calling ResolveMultiEntryRegion.
            if (requiredCalls[t].Count > 0)
            {
                int callScope = requiredCalls[t].First().Scope;
                if (callScope != outer && requiredCalls[t].All(b => b.Scope == callScope) &&
                    callScope >= 0 && (callScope & 1) == 0 &&
                    (outer < 0 || IsAncestorRegion(callScope, outer >> 1)))
                {
                    var narrowed = new HashSet<Block>(body.Where(b => b.Scope == callScope));
                    if (requiredCalls[t].IsSubsetOf(narrowed))
                    {
                        outer = callScope;
                        body = narrowed;
                        entry = narrowed.Contains(entry0) ? entry0 : requiredCalls[t].OrderBy(b => b.Start).First();
                        // Re-derive entries inside `outer` via ResolveMultiEntryRegion's single/multi-entry path.
                        if (!ResolveMultiEntryRegion(t, ref entry, ref body, outer, requiredCalls[t], requiredCalls,
                                callRegions, handlerOf, dropped, found, made, forceTrim: true))
                        {
                            entry = entry0;
                            body = body0;
                            outer = entry.Scope;
                        }
                    }
                }
            }
            if (outer == entry0.Scope)
                ResolveMultiEntryRegion(t, ref entry, ref body, outer, requiredCalls[t], requiredCalls,
                    callRegions, handlerOf, dropped, found, made);
            if (body.Any(b => b.Scope != outer)) return Fail("try regions overlap");
            // A handler of a try statement nested in this one runs inside it too: where it continues (the
            // shared code of a finally, say) is no way in from outside. (Funclets elsewhere; here pads are inline.)
            bool NestedHandler(Block p) => !NoNestedHandlerEntries && handlerOf.TryGetValue(p, out int u) && u != t &&
                                           requiredCalls[u].Count > 0 && requiredCalls[u].IsSubsetOf(body) &&
                                           found.Any(f => f.Region == u && f.Body.IsSubsetOf(body0));
            // A call-free continuation shim reached exclusively from nested handlers (e.g. "mov w8, wzr; b join"
            // after an inner finally's __cxa_end_catch) runs inside this enclosing region, not outside it.
            if (!NoNestedHandlerEntries)
            {
                var shimQueue = new Queue<Block>(body);
                while (shimQueue.Count > 0)
                {
                    Block b = shimQueue.Dequeue();
                    foreach (Block p in b.Preds)
                    {
                        if (body.Contains(p) || dropped.Contains(p) || handlerOf.ContainsKey(p) || p.Scope != outer ||
                            p.Preds.Count == 0 || !rawOf.TryGetValue(p, out A64Block? pRaw) ||
                            pRaw.Instructions.Any(i => i.IsCall && !IsUnwindCall(i)))
                            continue;
                        if (p.Preds.All(pred => dropped.Contains(pred) || NestedHandler(pred)) &&
                            p.Preds.Any(NestedHandler) &&
                            p.Succs.All(s => dropped.Contains(s) || body.Contains(s)))
                        {
                            body.Add(p);
                            shimQueue.Enqueue(p);
                        }
                    }
                }
            }
            // If a sibling/nested handler's continuation shim still enters this body away from `entry`,
            // give the region a unique synthetic dispatch entry via ResolveMultiEntryRegion.
            if (!NoMultiEntryTries && outer == entry.Scope &&
                body.Any(b => !ReferenceEquals(b, entry) && b.Preds.Any(p => !body.Contains(p) && !dropped.Contains(p) && !NestedHandler(p))))
            {
                Block savedEntry = entry;
                HashSet<Block> savedBody = body;
                if (!ResolveMultiEntryRegion(t, ref entry, ref body, outer, requiredCalls[t], requiredCalls,
                        callRegions, handlerOf, dropped, found, made, forceTrim: true) ||
                    body.Any(b => b.Scope != outer))
                {
                    entry = savedEntry;
                    body = savedBody;
                }
            }
            foreach (Block b in body)
                foreach (Block p in b.Preds)
                {
                    // The own CFG above already excludes settled-out paths and equivalent secondary
                    // pads. Their remaining raw predecessor edges are not entries into the projected try;
                    // LiftCore removes these unreachable blocks before constructing SSA.
                    if (body.Contains(p) || dropped.Contains(p)) continue;
                    if (!ReferenceEquals(b, entry) && NestedHandler(p)) continue;
                    if (!ReferenceEquals(b, entry))
                        return Fail("try region entered in several places" + (Environment.GetEnvironmentVariable("REWIND_EH_DEBUG") != null ? $" (0x{b.Start:X} from 0x{p.Start:X}, entry 0x{entry.Start:X}, pred is {(handlerOf.ContainsKey(p) ? "a handler block" : continuations[t].Contains(p) ? "a continuation" : ownSet.Contains(p) ? "own code" : "other")}, pScope={p.Scope}, outer={outer}, pPreds=[{string.Join(",", p.Preds.Select(x => $"0x{x.Start:X}(h={(handlerOf.TryGetValue(x, out int hu) ? hu : -1)},d={dropped.Contains(x)},sub={handlerOf.TryGetValue(x, out int hu2) && found.Any(f => f.Region == hu2 && f.Body.IsSubsetOf(body))})"))}], pSuccs=[{string.Join(",", p.Succs.Select(x => $"0x{x.Start:X}(in={body.Contains(x)},d={dropped.Contains(x)})"))}], pCalls={rawOf.GetValueOrDefault(p)?.Instructions.Count(i => i.IsCall && !IsUnwindCall(i)) ?? -1})" : ""));
                }
            foreach (Block b in body) b.Scope = 2 * t;
            _fn.TryRegions[t].Outer = outer;
            made.Add((t, entry, body));
        }
        // A native table can describe cross-context propagation without a lexical nesting. Only emit an
        // actual scope tree; in particular a handler cannot contain the try statement that owns that handler.
        for (int t = 0; t < count; t++)
        {
            var seen = new HashSet<int>();
            for (int scope = 2 * t; scope >= 0; scope = _fn.TryRegions[scope >> 1].Outer)
                if ((uint)(scope >> 1) >= (uint)count || !seen.Add(scope >> 1))
                    return Fail("exception regions form a cycle");
        }
        // Every call a region protects is inside it (and not in one nested in it that catches for itself).
        foreach (var (b, regions) in callRegions)
            foreach (int r in regions)
                if (r >= 0 && b.Scope != 2 * r) return Fail("a protected call outside its try region");
        int NearestProtectedScope(int scope)
        {
            for (int s = scope, guard = 0; s >= 0 && guard < 64; guard++, s = _fn.TryRegions[s >> 1].Outer)
                if ((s & 1) == 0) return s;
            return -1;
        }
        // A call in handler code is either in a try carved out of that handler, or protected by a region
        // outside the handler itself. Do not accept an ancestor try for a call placed inside another try: that
        // would give it a new, nearer catch which the native table did not select.
        foreach (var (block, _, region) in handlerCalls)
        {
            if (block.Scope == 2 * region) continue;
            if (block.Scope >= 0 && (block.Scope & 1) != 0 &&
                NearestProtectedScope(_fn.TryRegions[block.Scope >> 1].Outer) == 2 * region) continue;
            return Fail("try inside a catch clause could not be reconstructed");
        }

        if (!RecordKeptPadStates(keptPads, pads, regionOfPad, table, parentBlocks, rawOf, handlerOf, made, mergedPads))
            return Fail(keptPadFailure.Values.FirstOrDefault() ?? "the landing pads of one try region set up registers differently");

        foreach (var (t, entry, body) in made)
        {
            bool syntheticEntry = _entryDispatches.ContainsKey(entry);
            if (!syntheticEntry && made.Count(plan => ReferenceEquals(plan.Entry, entry)) == 1)
                KeepTryEntryPrefix(t, entry, entry.Preds.Where(p => !body.Contains(p)).ToList(), body, padLost[t], rawOf);
            // Callee-saved registers the protected code writes: the unwinder gives the handler their values as
            // they were at the call that raised the exception, which one path into the handler cannot say.
            var prefix = syntheticEntry ? [] : EntryRegisterCopies(entry, body, rawOf);
            var lost = new SortedSet<int>(padLost[t]);
            foreach (Block b in body)
            {
                if (!rawOf.TryGetValue(b, out A64Block? bodyRaw)) continue;
                foreach (A64Instruction ins in ReferenceEquals(b, entry)
                    ? bodyRaw.Instructions.Skip(prefix.Count) : bodyRaw.Instructions)
                {
                    for (byte r = 19; r <= 29; r++)
                        if (A64Cfg.Writes(ins, r)) lost.Add(r);
                    if (A64Cfg.IsFpDestination(ins) && ins.Rd is >= 8 and < 16)
                        for (int lane = 0; lane < 2; lane++) lost.Add(LaneVar(ins.Rd, lane));
                    if (ins.Vector && ins.Op is A64Op.Ldr or A64Op.Ldp or A64Op.LdrLit)
                        foreach (byte v in ins.Op == A64Op.Ldp ? new[] { ins.Rd, ins.Ra } : new[] { ins.Rd })
                            if (v is >= 8 and < 16)
                                for (int lane = 0; lane < 2; lane++) lost.Add(LaneVar(v, lane));
                }
            }

            var gate = new Block { Id = _fn.Blocks.Count, Start = entry.Start, End = entry.Start, Scope = _fn.TryRegions[t].Outer };
            _fn.Blocks.Add(gate);
            var landing = new Block { Id = _fn.Blocks.Count, Start = pads[primary[t]], End = pads[primary[t]], Scope = 2 * t + 1 };
            _fn.Blocks.Add(landing);
            // The entry edges were checked before any gates were inserted. An outer region can share
            // this entry, in which case its new gate now owns the incoming edge. Use the current edges
            // so the nested gate stays reachable; backedges from this region's body still bypass it.
            var outside = entry.Preds.Where(p => !body.Contains(p)).Distinct().ToList();
            foreach (Block p in outside)
                for (int i = 0; i < p.Succs.Count; i++)
                    if (ReferenceEquals(p.Succs[i], entry))
                    {
                        p.Succs[i] = gate;
                        gate.Preds.Add(p);
                    }
            entry.Preds.RemoveAll(outside.Contains);
            gate.Succs.Add(landing);
            landing.Preds.Add(gate);
            gate.Succs.Add(entry);
            entry.Preds.Add(gate);
            Block pad = blockAt[pads[primary[t]]];
            landing.Succs.Add(pad);
            pad.Preds.Add(landing);
            if (keptPads.TryGetValue(t, out List<int>? keptOfRegion))
                foreach (int k in keptOfRegion.Skip(1))
                {
                    Block keptPad = blockAt[pads[k]];
                    landing.Succs.Add(keptPad);
                    keptPad.Preds.Add(landing);
                }
            _gates[gate] = t;
            if (prefix.Count != 0) _entryRegisterCopies.Add(gate, prefix);
            _landings[landing] = (t, selector[t], lost.ToList());
            if (!keptPads.ContainsKey(t) && restoredConstants[t].Count != 0) _landingConstants.Add(landing, restoredConstants[t]);
        }
        if (_image is ElfImage image)
            _fn.NativeExceptionFlow = NativeExceptionFlowProof.Create(_fn, image, table, outsideManagedFlow,
                new[] { _beginCatch, _endCatch, _allocateException });
        _fn.ExceptionInputs = ExceptionInputs(table, rawOf, RegionOfCall);
        return true;
    }

    /// <summary>
    /// Calls outside the managed projection of this exact native CFG. This uses the selector edges already
    /// settled above and the same IsUnwindCall rule as ProtectsProgramCalls. Ordinary calls are never assumed
    /// not to throw: every reachable one needs an unambiguous LSDA record and either no local pad or a typed
    /// pad already represented by this plan. A catch-all/cleanup-only entry could carry a different selector,
    /// so it invalidates the proof rather than being walked with the settled typed-catch edges.
    /// </summary>
    private HashSet<ulong> CallsOutsideManagedExceptionFlow(ItaniumExceptionTable table, List<ulong> pads,
        Dictionary<Block, A64Block> rawOf, Dictionary<ulong, Block> blockAt)
    {
        if (_fn.Problems.Count != 0 || _decided.Count == 0 || rawOf.Count == 0 || _fn.End <= _fn.Address ||
            (_fn.Address & 3) != 0 || (_fn.End & 3) != 0) return [];
        // Bind every instruction and canonical-pad read to the range the proof snapshots. A substituted
        // out-of-line veneer instruction is not the original word at its attributed address and fails closed.
        foreach (A64Instruction ins in rawOf.Values.SelectMany(raw => raw.Instructions))
            if ((ins.Address & 3) != 0 || ins.Address < _fn.Address || ins.Address >= _fn.End ||
                _fn.End - ins.Address < 4 || !_image.TrySpan(ins.Address, 4, out _) || _image.U32(ins.Address) != ins.Word) return [];
        foreach (CallSite site in table.CallSites)
        {
            if (site.Start < _fn.Address || site.End > _fn.End || site.End <= site.Start ||
                (site.Start & 3) != 0 || (site.End & 3) != 0) return [];
            if (site.Catches && ProtectsProgramCalls(site) && CanonicalPad(site.LandingPad, requireCurrentFunction: true) == 0) return [];
        }
        var reachable = new HashSet<Block>();
        var work = new Stack<Block>();
        work.Push(_fn.Blocks[0]);
        foreach (ulong pad in pads)
        {
            if (!blockAt.TryGetValue(pad, out Block? block)) return [];
            work.Push(block);
        }
        while (work.Count > 0)
        {
            Block block = work.Pop();
            if (!reachable.Add(block)) continue;
            if (!rawOf.TryGetValue(block, out A64Block? raw) || raw.End == BlockEnd.IndirectTailCall ||
                raw.Successors.Any(a => !blockAt.ContainsKey(a))) return [];
            foreach (Block successor in block.Succs) work.Push(successor);
            foreach (A64Instruction ins in raw.Instructions)
            {
                if (!ins.IsCall) continue;
                List<CallSite> sites = table.CallSites.Where(s => s.Start < ins.NextAddress && ins.Address < s.End).ToList();
                if (sites.Count != 1 || sites[0].Start > ins.Address || sites[0].End < ins.NextAddress) return [];
                CallSite site = sites[0];
                // Only the same C++ handler scaffolding excluded by the region planner is outside this model.
                // A site containing another ordinary call is still checked on that call's own instruction.
                if (IsUnwindCall(ins)) continue;
                if (site.LandingPad == 0)
                {
                    if (site.Action != 0 || site.CatchAll) return [];
                    continue;
                }
                ulong pad = CanonicalPad(site.LandingPad, requireCurrentFunction: true);
                if (!site.Catches || !pads.Contains(pad) || !blockAt.TryGetValue(pad, out Block? handler)) return [];
                work.Push(handler);
            }
        }
        return rawOf.Where(pair => !reachable.Contains(pair.Key)).SelectMany(pair => pair.Value.Instructions)
            .Where(ins => ins.IsCall).Select(ins => ins.Address).ToHashSet();
    }

    /// <summary>A branch whose way was settled before lifting: a plain jump to the one successor left.</summary>
    private bool LiftDecided(Block block)
    {
        if (!_decided.Contains(block) || block.Succs.Count != 1) return false;
        _b.Raw(Op.Jump, VT.None);
        return true;
    }

    /// <summary>The variables an instruction writes: general registers, and all four lanes of a SIMD/FP register it sets.</summary>
    private static IEnumerable<int> WrittenVariables(A64Instruction ins)
    {
        for (byte r = 0; r <= 30; r++)
            if (A64Cfg.Writes(ins, r)) yield return r;
        var vectors = new List<byte>();
        if (A64Cfg.IsFpDestination(ins)) vectors.Add(ins.Rd);
        if (ins.Vector && ins.Op is A64Op.Ldr or A64Op.Ldp or A64Op.LdrLit)
        {
            vectors.Add(ins.Rd);
            if (ins.Op == A64Op.Ldp) vectors.Add(ins.Ra);
        }
        foreach (byte v in vectors)
            for (int lane = 0; lane < 4; lane++) yield return LaneVar(v, lane);
    }

    /// <summary>The gate of a try region: "was an exception raised in the region?", the way into the handler.</summary>
    private void LiftGate(Block block, int region)
    {
        _b.CurrentAddr = block.Start;
        if (_entryRegisterCopies.TryGetValue(block, out var copies))
            foreach (A64Instruction copy in copies) LiftInstruction(copy);
        if (_keptPadRegions.Contains(region))
            _b.Store(_b.Add(Var(VarSp), C(VT.I64, PadStateOffset(region))), C(VT.I32, 0));
        Node raised = _b.Raw(Op.Idiom, VT.I1);
        raised.Imm = (long)IdiomKind.TryEntry;
        raised.Aux = region;
        _b.Raw(Op.Branch, VT.None, raised);
    }

    /// <summary>
    /// Entering a landing pad: the exception in x0 (only handed to __cxa_begin_catch), the clause in x1, the
    /// scratch registers undefined, the callee-saved registers the region changes lost.
    /// </summary>
    private void LiftLanding(Block block, (int Region, long Selector, List<int> Lost) landing)
    {
        _b.CurrentAddr = block.Start;
        Clobber();
        foreach (int variable in landing.Lost)
        {
            Node lost = _b.Raw(Op.Idiom, VarTypes[variable]);
            lost.Imm = (long)IdiomKind.LostRegister;
            lost.Aux = variable;
            SetVar(variable, lost);
        }
        if (_landingConstants.TryGetValue(block, out var constants))
            foreach (var (register, value) in constants) SetVar(register, C(VT.I64, value));
        // Restore the proven selector after alternate-prefix losses are applied.
        SetVar(1, C(VT.I64, landing.Selector));
        if (block.Succs.Count > 1)
        {
            Node which = _b.Load(_b.Add(Var(VarSp), C(VT.I64, PadStateOffset(landing.Region))), VT.I32);
            Node sw = _b.Raw(Op.Switch, VT.None, which);
            sw.Aux = new List<Block>(block.Succs);
            return;
        }
        _b.Raw(Op.Jump, VT.None);
    }

    /// <summary>What a call leaves undefined: the scratch registers, the flags, the upper halves of v8-v15.</summary>
    private void Clobber()
    {
        for (int r = 0; r <= 18; r++) SetVar(r, _b.Undef(VT.I64));
        SetVar(30, _b.Undef(VT.I64));
        for (int v = 0; v < 32; v++)
        {
            if (v is < 8 or >= 16)
            {
                SetLane(v, 0, _b.Undef(VT.I32));
                SetLane(v, 1, _b.Undef(VT.I32));
            }
            SetLane(v, 2, _b.Undef(VT.I32));
            SetLane(v, 3, _b.Undef(VT.I32));
        }
        SetVar(VarFlags, _b.Undef(VT.Flags));
    }

    /// <summary>The runtime's own calls in a handler: they stand for the catch and are not calls of the program.</summary>
    private bool LiftUnwindCall(in A64Instruction i)
    {
        if (!IsUnwindCall(i)) return false;
        // Outside a handler, only recognize __cxa_allocate_exception inside a proved cloned rethrow tail.
        if ((_block.Scope & 1) == 0 || _block.Scope < 0)
        {
            if (i.Target == _allocateException && _clonedRethrowSlots.TryGetValue(_block, out long cloneSlot))
            {
                Clobber();
                SetVar(0, _b.Add(Var(VarSp), C(VT.I64, cloneSlot)));
                return true;
            }
            return false;
        }
        int region = _block.Scope >> 1;
        Clobber();
        if (i.Target == _beginCatch)
        {
            // The caught object: the wrapper, whose first field is the managed exception.
            Node wrapper = _b.Raw(Op.Idiom, VT.I64);
            wrapper.Imm = (long)IdiomKind.CaughtWrapper;
            wrapper.Aux = region;
            SetVar(0, wrapper);
        }
        else if (i.Target == _allocateException)
        {
            // The copy of the wrapper that "throw e" throws: memory of its own, like the frame slot MSVC uses.
            SetVar(0, _b.Add(Var(VarSp), C(VT.I64, -0x300000 - 0x1000L * region)));
        }
        return true;
    }

    /// <summary>
    /// A catch handler that ends with a tail-call "b __cxa_end_catch" after restoring the prologue.
    /// Equivalent to "bl __cxa_end_catch; ret" inside the reconstructed catch handler.
    /// </summary>
    private bool LiftTailEndCatch(in A64Instruction i)
    {
        if (i.Op != A64Op.B || _endCatch == 0 || i.Target != _endCatch || (_block.Scope & 1) == 0 || _block.Scope < 0)
            return false;
        Clobber();
        _b.Raw(Op.Return, VT.None, ReturnValues());
        return true;
    }


}

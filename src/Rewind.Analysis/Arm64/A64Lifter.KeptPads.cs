using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Arm64;

public sealed partial class A64Lifter
{
    private static readonly bool NoPadStatesEnv = Environment.GetEnvironmentVariable("REWIND_NO_PAD_STATES") != null;
    private static bool NoPadStatesOverride { get; set; }
    private static bool NoPadStates => NoPadStatesEnv || NoPadStatesOverride;

    /// <summary>Call address -> the region and index in that region's kept pad list (0 = primary).</summary>
    private readonly Dictionary<ulong, (int Region, int Pad)> _padStates = [];
    /// <summary>Regions whose landing block dispatches to multiple kept pads via PadStateOffset.</summary>
    private readonly HashSet<int> _keptPadRegions = [];

    /// <summary>
    /// Synthetic stack slot holding the active pad index for a region whose landing pads have
    /// distinct native setups. Kept strictly disjoint from allocateException (-0x300000 - 0x1000*r)
    /// and multi-entry dispatch slots (-0x2000000 - 0x1000*r), and within StackOffset bounds.
    /// </summary>
    private static long PadStateOffset(int region) => -0x1000000L - 0x1000L * region;

    /// <summary>True when <paramref name="node"/> is a synthetic kept-pad state store emitted at a call site.</summary>
    internal static bool IsPadStateStore(Node node, Node? sp = null)
    {
        if (node.Op != Op.Store || node.In.Length != 2 || !node.In[1].IsConst || node.In[1].Type != VT.I32 ||
            node.In[0] is not { Op: Op.Add, Type: VT.I64, In.Length: 2 } add || !add.In[1].IsConst)
            return false;
        long raw = IrBuilder.SImm(add.In[1]);
        if (raw > -0x1000000L || raw <= -0x1100000L || ((-0x1000000L - raw) & 0xFFFL) != 0)
            return false;
        Node baseNode = add.In[0];
        for (int depth = 0; depth < 4 && baseNode is { Op: Op.Add, In.Length: 2 } b && b.In[1].IsConst; depth++)
            baseNode = b.In[0];
        return sp != null ? ReferenceEquals(baseNode, sp) : baseNode.Op == Op.Param;
    }

    private static bool InstructionWritesSp(A64Instruction ins) =>
        ins.Rd == A64Instruction.Sp ||
        ins.Rn == A64Instruction.Sp && ins.Mode is A64Mode.PreIndex or A64Mode.PostIndex;

    private bool RecordKeptPadStates(Dictionary<int, List<int>> keptPads, List<ulong> pads, int[] regionOfPad,
        ItaniumExceptionTable table, List<Block> parentBlocks, Dictionary<Block, A64Block> rawOf,
        Dictionary<Block, int> handlerOf, List<(int Region, Block Entry, HashSet<Block> Body)> made,
        HashSet<int> mergedPads)
    {
        if (keptPads.Count == 0) return true;
        foreach (var (region, kept) in keptPads)
        {
            var regionBlocks = made.First(m => m.Region == region).Body;
            foreach (Block b in parentBlocks)
            {
                if (!rawOf.TryGetValue(b, out A64Block? raw)) continue;
                bool insideRegion = regionBlocks.Contains(b) || IsInsideRegionScope(b.Scope, region);
                if (!insideRegion) continue;
                if (raw.Instructions.Any(InstructionWritesSp)) return false;
            }
            if (kept.Count < 2) return false;
            _keptPadRegions.Add(region);
        }

        foreach (Block b in parentBlocks)
        {
            if (!rawOf.TryGetValue(b, out A64Block? raw)) continue;
            foreach (A64Instruction ins in raw.Instructions)
            {
                if (!ins.IsCall || IsUnwindCall(ins)) continue;
                CallSite? match = null;
                int hits = 0;
                foreach (CallSite site in table.CallSites)
                {
                    if (ins.Address < site.Start || ins.Address >= site.End) continue;
                    hits++;
                    match = site;
                }
                if (hits > 1) return false;
                if (hits != 1 || match is not { Catches: true } siteFound || !ProtectsProgramCalls(siteFound)) continue;
                ulong canonical = CanonicalPad(siteFound.LandingPad);
                int padIndex = pads.IndexOf(canonical);
                if (padIndex < 0) continue;
                int region = regionOfPad[padIndex];
                if (!keptPads.TryGetValue(region, out List<int>? kept)) continue;
                // A sibling pad already proved equivalent to (or merged into) primary[region] routes to slot 0.
                int keptIndex = kept.IndexOf(padIndex);
                if (keptIndex < 0)
                {
                    if (!mergedPads.Contains(padIndex)) return false;
                    keptIndex = 0;
                }
                if (_padStates.TryGetValue(ins.Address, out var prior) && prior != (region, keptIndex)) return false;
                _padStates[ins.Address] = (region, keptIndex);
            }
        }
        return true;
    }

    private bool IsInsideRegionScope(int scope, int targetRegion)
    {
        for (int s = scope, guard = 0; s >= 0 && guard < 64; guard++)
        {
            int r = s >> 1;
            if (r == targetRegion) return (s & 1) == 0;
            if (r >= _fn.TryRegions.Count) return false;
            s = _fn.TryRegions[r].Outer;
        }
        return false;
    }

    private void StorePadState(ulong at)
    {
        if (_padStates.Count == 0 || !_padStates.TryGetValue(at, out var state)) return;
        _b.Store(_b.Add(Var(VarSp), C(VT.I64, PadStateOffset(state.Region))), C(VT.I32, state.Pad));
    }
}

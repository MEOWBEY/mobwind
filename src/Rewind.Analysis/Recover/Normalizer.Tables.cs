using Rewind.Analysis.Ir;
using Rewind.Binary;

namespace Rewind.Analysis.Recover;

public sealed partial class Normalizer
{
    /// <summary>Lookup tables longer than this stay loads, and so do those with more entries than MaxTableTests apart from the commonest.</summary>
    private const int MaxTableEntries = 256, MaxTableTests = 32;

    /// <summary>
    /// A switch that only picks a value is compiled (by clang above all) into a table of those values in
    /// read-only data, indexed by the switched value after one bounds check: <c>if (x &lt;=u K) v = table[x]</c>.
    /// The table holds constants, so a read of entry x is the choice among them that x makes; with the bound
    /// known, the read becomes that choice (selects comparing x with each index). Its entries are often the
    /// addresses of metadata slots (string literals), which the slot reads then follow.
    /// </summary>
    private bool ExpandLookupTables(bool completeBounds = false)
    {
        bool changed = false;
        Cfg? cfg = null;
        foreach (Block b in _fn.Blocks)
        {
            for (int i = 0; i < b.Nodes.Count; i++)
            {
                Node load = b.Nodes[i];
                if (load.Dead || load.Op != Op.Load || !load.Type.IsInt() ||
                    (completeBounds && !OrdinaryTableRead(load))) continue;
                int size = load.Type.Bytes();
                if (!TableRead(load.In[0], size, out ulong table, out Node index)) continue;
                // The value compared with the bound: the index itself or what was widened into it.
                Node compared = index.Op is Op.ZExt or Op.SExt ? index.In[0] : index;
                long? limit = Bound(b, index, compared) ?? InductionTableBound(_fn, b, compared);
                if (completeBounds && (limit == null || limit >= MaxTableEntries))
                    limit = DominatingTableBound(b, index, compared, cfg ??= new Cfg(_fn));
                if (limit is not long last || last < 0 || last >= MaxTableEntries ||
                    !NonNegativeTableDomain(index, last)) continue;
                // String-pointer tables are often longer than the original
                // linear-choice budget, and a long linear chain cannot later
                // be canonicalized as a choice among metadata slots.
                if (size == 8 && Environment.GetEnvironmentVariable("REWIND_NO_BALANCED_LITERAL_TABLES") == null &&
                    compared.Type.Bits() is >= 8 and <= 32 &&
                    LiteralLookupTable.TryRead(program.Model.Image, table, (int)last + 1,
                        slot => program.Model.ResolveUsageSlot(slot) is { Kind: Rewind.Model.UsageKind.StringLiteral },
                        out ulong[] literalEntries))
                {
                    int position = i;
                    _replace[load] = LiteralLookupTable.BuildChoice(_fn, b, ref position, compared, literalEntries, load.Addr);
                    load.Dead = true;
                    i = position;
                    changed = true;
                    continue;
                }
                if (size == 8 && Environment.GetEnvironmentVariable("REWIND_NO_METHOD_SLOT_TABLES") == null &&
                    compared.Type.Bits() is >= 8 and <= 32 &&
                    LiteralLookupTable.TryRead(program.Model.Image, table, (int)last + 1,
                        slot => program.Model.ResolveUsageSlot(slot) is { Kind: Rewind.Model.UsageKind.MethodDef, Method: { IsStatic: true, IsAbstract: false } m } &&
                            m.Address != 0 && m.GenericParameters.Length == 0 && m.DeclaringType.GenericParameters.Length == 0,
                        out ulong[] methodEntries))
                {
                    int position = i;
                    _replace[load] = LiteralLookupTable.BuildChoice(_fn, b, ref position, compared, methodEntries, load.Addr);
                    load.Dead = true;
                    i = position;
                    changed = true;
                    continue;
                }
                var entries = new long[last + 1];
                if (!ReadTable(table, size, entries)) continue;

                // The most common entry is what is left when no index matched (the bound leaves nothing else);
                // every other entry is tested for, from the end.
                long otherwise = entries.GroupBy(v => v).OrderByDescending(g => g.Count()).ThenBy(g => Array.IndexOf(entries, g.Key)).First().Key;
                if (entries.Count(v => v != otherwise) > MaxTableTests) continue;
                int at = i;
                Node result = _b.Const(load.Type, otherwise);
                for (long e = last; e >= 0; e--)
                {
                    if (entries[e] == otherwise) continue;
                    Node k = _fn.NewNode(Op.Const, compared.Type, null);
                    k.Imm = e;
                    Node test = NewNodeAt(b, at++, Op.CmpEq, VT.I1, load.Addr, compared, k);
                    result = NewNodeAt(b, at++, Op.Select, load.Type, load.Addr, test, _b.Const(load.Type, entries[e]), result);
                }
                _replace[load] = result;
                load.Dead = true;
                i = at;
                changed = true;
            }
            b.Nodes.RemoveAll(n => n.Dead);
        }
        return changed;
    }

    private static readonly bool NoSignExtendedShifts = Environment.GetEnvironmentVariable("REWIND_NO_SIGN_EXTENDED_SHIFTS") != null;

    /// <summary>
    /// "(a &lt;&lt; 32) &gt;&gt; (32 - k)" (arithmetic) is the low half of a sign-extended and scaled: "(long)(int)a &lt;&lt; k", the
    /// way clang widens and scales a 32-bit index in one go; with "c &lt;&lt; 32" added before the shift, "(long)(int)(a +
    /// c) &lt;&lt; k" ("array[array.Length - 1]"). Written so, the index and its scale are what the address shows.
    /// </summary>
    private bool SignExtendedShifts()
    {
        if (NoSignExtendedShifts) return false;
        bool changed = false;
        foreach (Block b in _fn.Blocks)
            for (int i = 0; i < b.Nodes.Count; i++)
            {
                Node n = b.Nodes[i];
                if (n.Dead || n.Op != Op.ShrS || n.Type != VT.I64 || !n.In[1].IsConst || n.In[1].UImm is < 1 or > 32) continue;
                Node x = n.In[0];
                Node? low = null;
                long added = 0;
                if (x.Op == Op.Shl && x.Type == VT.I64 && x.In[1].IsConstValue(32)) low = x.In[0];
                else if (x.Op == Op.Add && x.Type == VT.I64)
                {
                    foreach (var (shifted, constant) in new[] { (x.In[0], x.In[1]), (x.In[1], x.In[0]) })
                        if (shifted.Op == Op.Shl && shifted.In[1].IsConstValue(32) && constant.IsConst && (constant.UImm & 0xFFFFFFFFUL) == 0)
                        {
                            low = shifted.In[0];
                            added = (long)constant.UImm >> 32;
                            break;
                        }
                }
                if (low == null) continue;
                int at = i;
                Node half = NewNodeAt(b, at++, Op.Trunc, VT.I32, n.Addr, low);
                if (added != 0)
                {
                    Node k = _fn.NewNode(Op.Const, VT.I32, null);
                    k.Imm = (long)((ulong)added & 0xFFFFFFFFUL);
                    half = NewNodeAt(b, at++, Op.Add, VT.I32, n.Addr, half, k);
                }
                Node wide = NewNodeAt(b, at++, Op.SExt, VT.I64, n.Addr, half);
                int scale = 32 - (int)n.In[1].UImm;
                if (scale != 0)
                {
                    Node by = _fn.NewNode(Op.Const, VT.I64, null);
                    by.Imm = scale;
                    wide = NewNodeAt(b, at++, Op.Shl, VT.I64, n.Addr, wide, by);
                }
                _replace[n] = wide;
                n.Dead = true;
                i = at;
                changed = true;
            }
        return changed;
    }

    /// <summary>An address that is a constant plus an index scaled by the element size.</summary>
    private static bool TableRead(Node address, int size, out ulong table, out Node index)
    {
        table = 0;
        index = null!;
        if (address.Op != Op.Add || address.Type != VT.I64) return false;
        Node scaled;
        // A read-only table base may be carried unchanged around a loop.
        // Every external phi leaf must name the same literal address; closed
        // cycles, mixed bases and arithmetic recurrences prove nothing.
        Node? ConstantBase(Node value) => UniformPhiDescriptor.Resolve(value,
            leaf => leaf.IsConst ? leaf : null,
            (left, right) => left.Type == right.Type && left.UImm == right.UImm);
        if (ConstantBase(address.In[1]) is { } right) (scaled, table) = (address.In[0], right.UImm);
        else if (ConstantBase(address.In[0]) is { } left) (scaled, table) = (address.In[1], left.UImm);
        else return false;
        int shift = size switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => -1 };
        if (shift < 0) return false;
        if (shift == 0) index = scaled;
        else if (scaled.Op == Op.Shl && scaled.In[1].IsConstValue(shift)) index = scaled.In[0];
        else if (scaled.Op == Op.Mul && scaled.In[1].IsConstValue(size)) index = scaled.In[0];
        else return false;
        // A narrower value widened: its unsigned bound then bounds the index too.
        return index.Type.IsInt() && (index.Op is not (Op.ZExt or Op.SExt) || index.In[0].Type.IsInt() && index.In[0].Type.Bytes() <= 4);
    }

    /// <summary>
    /// The largest index the code reaching <paramref name="b"/> allows: an unsigned comparison of the index
    /// with a constant, on the edge into a chain of single-predecessor blocks ending here.
    /// </summary>
    internal static long? Bound(Block b, Node index, Node compared)
    {
        // Zero extension of an IR predicate admits exactly the two original table entries.
        // Sign extension would turn true into -1 and must retain the load.
        if (index.Op == Op.ZExt && compared.Type == VT.I1 && compared.Op is
            Op.CmpEq or Op.CmpNe or Op.CmpLtS or Op.CmpLeS or Op.CmpLtU or Op.CmpLeU or
            Op.FCmpEq or Op.FCmpLt or Op.FCmpLe or Op.FCmpUnord) return 1;
        Block child = b;
        for (int depth = 0; depth < 4 && child.Preds.Count == 1; depth++)
        {
            Block p = child.Preds[0];
            if (p.Terminator is { Op: Op.Branch } branch && p.Succs.Count == 2 && !ReferenceEquals(p.Succs[0], p.Succs[1]))
            {
                bool taken = ReferenceEquals(p.Succs[0], child);
                Node c = branch.In[0];
                // (The same value computed again, or widened with zeros, which an unsigned comparison does not mind.)
                bool Is(Node n)
                {
                    for (int strip = 0; strip < 3; strip++)
                    {
                        if (SameValue(n, compared) || SameValue(n, index)) return true;
                        if (n.Op != Op.ZExt || n.In.Length != 1) break;
                        n = n.In[0];
                    }
                    return false;
                }
                if (c.In.Length == 2)
                {
                    long? bound = c.Op switch
                    {
                        Op.CmpLtU when !taken && c.In[0].IsConst && Is(c.In[1]) => c.In[0].Imm,       // !(K <u x): x <= K
                        Op.CmpLtU when taken && c.In[1].IsConst && Is(c.In[0]) => c.In[1].Imm - 1,    // x <u N
                        Op.CmpLeU when taken && c.In[1].IsConst && Is(c.In[0]) => c.In[1].Imm,        // x <=u K
                        Op.CmpLeU when !taken && c.In[0].IsConst && Is(c.In[1]) => c.In[0].Imm - 1,   // !(N <=u x)
                        _ => null,
                    };
                    if (bound is long k && k >= 0) return k;
                    // (x & ~K) == 0 on this edge proves the unsigned domain [0,K].
                    // Require every high bit and no low bit in the original operand width.
                    if (c.Op is Op.CmpEq or Op.CmpNe && taken == (c.Op == Op.CmpEq))
                    {
                        Node? masked = c.In[1].IsConstValue(0) ? c.In[0] : c.In[0].IsConstValue(0) ? c.In[1] : null;
                        if (masked is { Op: Op.And, In.Length: 2 } && masked.Type.Bits() is >= 8 and <= 32)
                        {
                            Node? mask = masked.In[0].IsConst && Is(masked.In[1]) ? masked.In[0] :
                                masked.In[1].IsConst && Is(masked.In[0]) ? masked.In[1] : null;
                            if (mask != null)
                            {
                                ulong low = (~mask.UImm) & masked.Type.Mask();
                                if (low < MaxTableEntries && (low & (low + 1)) == 0) return (long)low;
                            }
                        }
                    }
                }
            }
            child = p;
        }
        return null;
    }

    // An unsigned bound on the source of SExt does not exclude its negative half.
    // For example, byte <= 200 still permits a sign-extended index of -56.
    private static bool NonNegativeTableDomain(Node index, long last)
    {
        if (index.Op != Op.SExt) return true;
        if (index.In.Length != 1) return false;
        int bits = index.In[0].Type.Bits();
        return bits is > 0 and <= 32 && last >= 0 && last < (1L << (bits - 1));
    }

    /// <summary>The entries of a table that holds the same values for the life of the program.</summary>
    private bool ReadTable(ulong table, int size, long[] entries)
    {
        NativeImage image = program.Model.Image;
        if (entries.Length == 0 || size is not (1 or 2 or 4 or 8) ||
            table > ulong.MaxValue - (ulong)(entries.Length * size)) return false;
        for (int e = 0; e < entries.Length; e++)
        {
            ulong va = table + (ulong)(e * size);
            ImageSection? section = image.SectionAt(va);
            if (section == null || section.IsExecutable || section.End - va < (ulong)size || !image.IsMapped(va, size)) return false;
            if (section.IsWritable && !(size == 8 && image.IsReadOnlyAfterLoad(va) &&
                image.IsReadOnlyAfterLoad(va + (ulong)size - 1))) return false;
            entries[e] = size switch
            {
                1 => image.U8(va),
                2 => image.U16(va),
                4 => image.U32(va),
                _ => (long)image.U64(va),
            };
        }
        return true;
    }

    // ---- reads through a choice of slots ---------------------------------------------------------------

    /// <summary>
    /// Whether <paramref name="n"/> is a choice among metadata slot addresses: a slot's address, or a select or
    /// phi of such choices (perhaps widened). A phi may keep its own previous value on a loop backedge,
    /// provided at least one other input enters with a proved slot choice.
    /// </summary>
    private bool IsSlotChoice(Node n, int depth, HashSet<Node> open)
    {
        // A shared error path may join more than eight literal addresses. Bound total
        // proof work as well as depth, rather than rejecting a valid wide phi outright.
        int budget = 2048;
        return Visit(n, depth);

        bool Visit(Node node, int level)
        {
            if (--budget < 0 || level > 32) return false;
            while (node.Op is Op.ZExt or Op.SExt && node.In.Length == 1)
            {
                if (--budget < 0) return false;
                node = node.In[0];
            }
            if (node.IsConst) return IsMetadataSlot(node.UImm);
            if (!open.Add(node)) return false;
            try
            {
                if (node.Op == Op.Select && node.Block != null && node.In.Length == 3)
                    return Visit(Resolve(node.In[1]), level + 1) && Visit(Resolve(node.In[2]), level + 1);
                if (node.Op != Op.Phi || node.Block is not { } block ||
                    node.In.Length != block.Preds.Count || node.In.Length is < 2 or > 64) return false;
                bool anchored = false;
                foreach (Node incoming in node.In)
                {
                    Node input = Resolve(incoming);
                    if (ReferenceEquals(input, node)) continue;
                    anchored = true;
                    if (!Visit(input, level + 1)) return false;
                }
                // A self backedge carries the selected address; it cannot supply its type.
                // Other cycles still fail through the active set before any slot is rewritten.
                return anchored;
            }
            finally { open.Remove(node); }
        }
    }

    /// <summary>The same choice over the slots' contents (call only when <see cref="IsSlotChoice"/> holds).</summary>
    private Node SlotRead(Node n, Dictionary<Node, Node> made)
    {
        while (n.Op is Op.ZExt or Op.SExt && n.In.Length == 1) n = n.In[0];
        if (n.IsConst) return SlotValue(n.UImm);
        if (made.TryGetValue(n, out Node? known)) return known;
        Node result;
        if (n.Op == Op.Select)
        {
            Block block = n.Block!;
            Node whenTrue = SlotRead(Resolve(n.In[1]), made), whenFalse = SlotRead(Resolve(n.In[2]), made);
            result = _fn.NewNode(Op.Select, VT.I64, block, n.In[0], whenTrue, whenFalse);
            result.Addr = n.Addr;
            int at = block.Nodes.IndexOf(n);
            block.Nodes.Insert(at < 0 ? 0 : at + 1, result);
        }
        else
        {
            Block block = n.Block!;
            result = _fn.NewNode(Op.Phi, VT.I64, block, new Node[n.In.Length]);
            made[n] = result;
            for (int i = 0; i < n.In.Length; i++) result.In[i] = SlotRead(Resolve(n.In[i]), made);
            block.Phis.Add(result);
        }
        made[n] = result;
        return result;
    }

    /// <summary>
    /// A choice of metadata slot addresses (a select or phi of constants, perhaps nested): the same choice over
    /// the slots' contents, or null.
    /// </summary>
    private Node? SlotChoice(Node slot)
    {
        if (slot.IsConst || !IsSlotChoice(slot, 0, [])) return null;
        return SlotRead(slot, []);
    }

    /// <summary>
    /// Slot reads that later passes made constant (copies of a block, one per way in, with the address each
    /// way brought): the slots' values, as everywhere else.
    /// </summary>
    public void CanonicalizeSlots(Function fn)
    {
        if (!ReferenceEquals(fn, _fn)) _slotValues.Clear();
        _fn = fn;
        _b = new IrBuilder(fn);
        _result ??= new NormalizeResult();
        _replace.Clear();
        CanonicalizeSlotLoads();
        ApplyReplacements();
        bool specializedAddresses = SpecializeLiteralAddressPhis();
        specializedAddresses |= SpecializeTableAddressLoads();
        // Stack/address simplification can expose a readonly table after the first normalization.
        // Its original guard must still prove the complete domain; unknown select arms stay unknown.
        if (ExpandLookupTables(completeBounds: true) || specializedAddresses)
        {
            ApplyReplacements();
            CanonicalizeSlotLoads();
            ApplyReplacements();
        }
    }




}

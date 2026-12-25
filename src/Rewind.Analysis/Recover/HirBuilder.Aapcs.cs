// Modified by xob0t (2026): gaps always marked, floating-point negation.
using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

/// <summary>
/// What the AArch64 calling convention adds: a struct of 9 to 16 bytes travels in two integer registers, and a
/// struct of one to four floats (or doubles) - a Vector3, a Quaternion, a Color - in one floating-point register
/// per member. Such a struct is rebuilt from its registers where it is passed or returned, and the registers a
/// method receives one in are its fields.
/// </summary>
public sealed partial class HirBuilder
{
    /// <summary>How the bytes of a struct are spread over the values carrying it.</summary>
    private enum Carried
    {
        /// <summary>Eight bytes per value: integer registers or stack slots.</summary>
        Words,
        /// <summary>One float member per value (lane 0 of a floating-point register).</summary>
        Floats,
        /// <summary>One double member per two values (lanes 0 and 1).</summary>
        Doubles,
    }

    /// <summary>
    /// The position an argument of a method has when the method is called through a function that is handed
    /// <paramref name="shift"/> more integer arguments first (an invoker: the slot, the object). Floating-point
    /// positions are counted apart from integer ones where the convention does so, and do not move.
    /// </summary>
    private int Shifted(AbiParam p, int shift)
    {
        RegisterModel regs = _fn.Regs;
        if (shift == 0 || regs.SharedPositions) return p.Position + shift;
        if (p.Role == ParamRole.ReturnBuffer) return p.Position; // x8 is no argument position
        if (p.Pass is PassKind.Float or PassKind.FloatAggregate && !regs.IsStackPosition(p.Position)) return p.Position;
        int r = regs.IntRegisterOf(p.Position);
        if (r >= 0)
        {
            int moved = r + shift;
            return moved < 8 ? moved : regs.FirstStackPosition + (moved - 8);
        }
        return p.Position + shift;
    }

    /// <summary>Position of the i-th of a C function's leading floating-point arguments.</summary>
    private int FloatArgPosition(int i) => _fn.Regs.SharedPositions ? i : _fn.Regs.FirstFloatPosition + i;

    /// <summary>Position of an integer argument of a C function that comes after <paramref name="ints"/> integer and <paramref name="floats"/> floating-point ones.</summary>
    private int IntArgPosition(int ints, int floats) => _fn.Regs.SharedPositions ? ints + floats : ints;

    /// <summary>The values a pair or aggregate argument of a call arrives in, in byte order (lane 1 of a double after lane 0).</summary>
    private List<Node?> ArgumentRegisters(Node call, AbiParam p, int position, out Carried how)
    {
        RegisterModel regs = _fn.Regs;
        var nodes = new List<Node?>();
        if (regs.IsStackPosition(position))
        {
            how = Carried.Words;
            int first = regs.StackSlotOf(position);
            for (int k = 0; k < (p.Size + 7) / 8; k++) nodes.Add(Input(call, ArgSlotKind.Stack, first + k));
            return nodes;
        }
        if (p.Pass == PassKind.IntegerPair)
        {
            how = Carried.Words;
            int r = regs.IntRegisterOf(position);
            nodes.Add(Input(call, ArgSlotKind.IntReg, r));
            nodes.Add(Input(call, ArgSlotKind.IntReg, r + 1));
            return nodes;
        }
        how = p.IsDouble ? Carried.Doubles : Carried.Floats;
        int v = regs.FloatRegisterOf(position);
        for (int k = 0; k < p.Count; k++)
        {
            nodes.Add(Input(call, ArgSlotKind.FloatReg, (v + k) * 4));
            if (p.IsDouble) nodes.Add(Input(call, ArgSlotKind.FloatReg, (v + k) * 4 + 1));
        }
        return nodes;
    }

    /// <summary>A float or double from the lanes of a floating-point register (lane 1 only for a double).</summary>
    private HExpr FloatFromLanes(Node? lo, Node? hi, bool isDouble)
    {
        TypeSig type = isDouble ? _double : _float;
        if (lo == null) return Missing(type);
        if (!isDouble) return AsFloat(FloatValue(lo), type);
        if (Eval(lo) is SHalf { High: false } l && hi != null && Eval(hi) is SHalf { High: true } h && SameValue(l.Whole, h.Whole))
            return l.Whole;
        if (hi != null && SignedLanes(lo, hi) is { } signed) return signed;
        if (Eval(lo) is SVal { Expr: HConst { Value: int low } } && hi != null && Eval(hi) is SVal { Expr: HConst { Value: int high } })
            return new HConst(BitConverter.Int64BitsToDouble((long)(uint)high << 32 | (uint)low), _double);
        HExpr bits = CombineParts([new Part(0, 4, HalfBits(lo)), new Part(4, 4, hi != null ? HalfBits(hi) : new HConst(0, _int))], 8);
        return ValueFromBits(bits, _double, 8);
    }

    private static bool SameValue(HExpr a, HExpr b) =>
        ReferenceEquals(a, b) ||
        (a is HLocal la && b is HLocal lb && ReferenceEquals(la.Variable, lb.Variable)) ||
        (a is HArg aa && b is HArg ab && aa.Index == ab.Index) ||
        (a is HField fa && b is HField fb && ReferenceEquals(fa.Field, fb.Field) && (fa.Object == null ? fb.Object == null : fb.Object != null && SameValue(fa.Object, fb.Object)));

    /// <summary>The scalar fields of a struct, as locations under <paramref name="owner"/>; null when they cannot be told apart.</summary>
    private List<Part>? StructLeaves(HExpr owner, TypeSig structType, int offset, int size, bool integerWords = false)
    {
        var leaves = new List<Part>();
        if (Leaves(owner, structType, offset, size, 0, leaves) && leaves.Count != 0) return leaves;
        return integerWords ? RegisterUnionLeaves(owner, structType, offset, size) : null;
    }

    /// <summary>Whether the leaves fit the way the struct is carried (no field split between two values).</summary>
    private static bool Fits(List<Part> leaves, Carried how, int values)
    {
        foreach (Part leaf in leaves)
        {
            if (how == Carried.Words)
            {
                if (leaf.Offset / 8 != (leaf.Offset + leaf.Size - 1) / 8 || leaf.Offset / 8 >= values) return false;
                continue;
            }
            int member = how == Carried.Doubles ? 8 : 4;
            if (leaf.Size != member || leaf.Offset % member != 0) return false;
            if ((how == Carried.Doubles ? 2 * (leaf.Offset / 8) + 1 : leaf.Offset / 4) >= values) return false;
        }
        return true;
    }

    /// <summary>
    /// A struct rebuilt from the registers (or stack slots) it is handed over in. Where every field comes from
    /// the same struct at the same place, that struct is the value; otherwise a temporary is filled field by field.
    /// </summary>
    private HExpr StructFromRegisters(IReadOnlyList<Node?> nodes, TypeSig structType, Carried how, ulong address)
    {
        if (how == Carried.Words && TryMergePairedAggregateReturn(nodes, structType, address) is { } merged)
            return merged;
        TypeLayout layout = _p.Layouts.Of(structType);
        HVar whole = _h.NewLocal(structType, "s");
        whole.AddressTaken = true;
        var target = new HLocal(whole) { Type = structType };
        List<Part>? leaves = layout.Known && layout.Size > 0 ? StructLeaves(target, structType, 0, layout.Size, how == Carried.Words) : null;
        if (leaves == null || !Fits(leaves, how, nodes.Count))
        {
            _h.Locals.Remove(whole);
            string fromRegisters = $"could not rebuild {structType.DisplayName} from its registers";
            Problem(fromRegisters);
            return Site(new HOpaque("struct_from_registers") { Type = structType }, fromRegisters);
        }

        // The sources of the fields, where each one is known on its own.
        HExpr? SourceOf(Part leaf)
        {
            if (how == Carried.Words)
            {
                Node? word = nodes[leaf.Offset / 8];
                if (word == null || PartsOf(Eval(word)) is not { } parts) return null;
                int at = leaf.Offset % 8;
                foreach (Part p in parts)
                    if (p.Offset == at && p.Size == leaf.Size)
                        return p.Value;
                return null;
            }
            if (how == Carried.Floats)
                return nodes[leaf.Offset / 4] is { } lane && Eval(lane) is SVal { Expr: var e } ? e : null;
            int member = leaf.Offset / 8;
            return nodes[2 * member] is { } lo && Eval(lo) is SHalf { High: false } half ? half.Whole : null;
        }

        // Handed on as it came: the struct itself.
        HExpr? root = null;
        bool same = true;
        foreach (Part leaf in leaves)
        {
            HExpr? source = SourceOf(leaf);
            if (source == null) { same = false; break; }
            HExpr t = leaf.Value, s = source;
            while (t is HField ft && s is HField fs && ReferenceEquals(ft.Field, fs.Field) && ft.Object != null && fs.Object != null)
            {
                t = ft.Object;
                s = fs.Object;
            }
            if (!ReferenceEquals(t, target) && !(t is HLocal tl && ReferenceEquals(tl.Variable, whole))) { same = false; break; }
            if (root == null) root = s;
            else if (!SameValue(root, s)) { same = false; break; }
        }
        if (same && root?.Type is { } rootType && rootType.Key == structType.Key)
        {
            _h.Locals.Remove(whole);
            return root;
        }

        if (how == Carried.Words)
        {
            for (int word = 0; word < nodes.Count; word++)
            {
                var mine = leaves.Where(l => l.Offset / 8 == word).Select(l => l with { Offset = l.Offset - 8 * word }).ToList();
                if (mine.Count == 0) continue;
                if (nodes[word] is not { } n)
                {
                    foreach (Part l in mine) Emit(new HAssign(l.Value, Missing(l.Value.Type!)), address);
                    continue;
                }
                StoreParts(mine, n, address);
            }
        }
        else
        {
            foreach (Part leaf in leaves)
            {
                HExpr value = how == Carried.Doubles
                    ? FloatFromLanes(nodes[2 * (leaf.Offset / 8)], nodes[2 * (leaf.Offset / 8) + 1], true)
                    : FloatFromLanes(nodes[leaf.Offset / 4], null, false);
                Emit(new HAssign(leaf.Value, Coerce(value, leaf.Value.Type!)), address);
            }
        }
        return new HLocal(whole) { Type = structType };
    }

    /// <summary>
    /// The registers a pair or aggregate parameter arrives in hold its fields: the first eight bytes and the rest
    /// (a pair), or one member each (an aggregate).
    /// </summary>
    // One whole reference/pointer occupies this word. Keep its semantic type so
    // address recovery can see it; packing it into SParts hides its pointer base.
    // Partial fields and multiple fields remain byte parts, preserving their bits.
    private Sem StructWord(List<Part>? leaves, int size)
    {
        if (leaves == null) return SJunk.Instance;
        // ABI transport bypasses Load: preserve the same proven Span element
        // reference when its complete eight-byte field occupies one register.
        if (size == 8 && leaves is [{ Offset: 0, Size: 8, Value: var spanField }] &&
            SpanDataReference(spanField) is { } spanReference) return new SVal(spanReference);
        if (leaves is [{ Offset: 0, Size: var width, Value: var value }] && width == size &&
            (IsReference(value.Type) || value.Type is PointerSig or ByRefSig))
            return new SVal(value);
        return new SParts(leaves, size);
    }

    private void BindRegisterStruct(AbiParam p, HExpr arg)
    {
        RegisterModel regs = _fn.Regs;
        TypeSig type = p.Type!;
        int size = _p.Layouts.SizeOf(type).Size;
        if (p.Pass == PassKind.IntegerPair)
        {
            int r = regs.IntRegisterOf(p.Position);
            for (int word = 0; word < 2; word++)
            {
                if (r + word >= regs.IntArgs.Length || !_fn.Params.TryGetValue(regs.IntArgs[r + word], out Node? reg)) continue;
                List<Part>? leaves = StructLeaves(arg, type, 8 * word, Math.Min(8, size - 8 * word), integerWords: true);
                _sem[reg] = StructWord(leaves, 8);
            }
            return;
        }
        int v = regs.FloatRegisterOf(p.Position);
        List<Part>? members = StructLeaves(arg, type, 0, size);
        if (members == null || !Fits(members, p.IsDouble ? Carried.Doubles : Carried.Floats, p.Count * (p.IsDouble ? 2 : 1))) return;
        foreach (Part member in members)
        {
            int k = member.Offset / (p.IsDouble ? 8 : 4);
            int lane0 = regs.FloatLane(v + k, 0);
            if (p.IsDouble)
            {
                if (_fn.Params.TryGetValue(lane0, out Node? lo)) _sem[lo] = new SHalf(member.Value, false, null);
                if (_fn.Params.TryGetValue(lane0 + 1, out Node? hi)) _sem[hi] = new SHalf(member.Value, true, null);
            }
            else if (_fn.Params.TryGetValue(lane0, out Node? lane)) _sem[lane] = new SVal(member.Value);
        }
    }

    private static readonly int[] FloatResultLane0 = [CallResult.FloatLane0, CallResult.Float1Lane0, CallResult.Float2Lane0, CallResult.Float3Lane0];
    private static readonly int[] FloatResultLane1 = [CallResult.FloatLane1, CallResult.Float1Lane1, CallResult.Float2Lane1, CallResult.Float3Lane1];

    /// <summary>A call's result that comes back in x0 and x1, or one member per floating-point register: the registers are its fields.</summary>
    private void FinishRegisterStruct(Node call, HExpr expr, ReturnKind kind, TypeSig returnType)
    {
        Dictionary<int, Node> projs = Projections(call);
        if (kind == ReturnKind.StructInRegisterPair) RegisterResultStorage(projs, returnType);
        int[] wanted = kind == ReturnKind.StructInRegisterPair ? [CallResult.IntReturn, CallResult.IntReturn2] : [.. FloatResultLane0, .. FloatResultLane1];
        if (!wanted.Any(w => projs.TryGetValue(w, out Node? p) && IsUsed(p)))
        {
            Emit(new HEval(expr), call.Addr);
            return;
        }
        HVar t = _h.NewLocal(returnType, "t");
        t.AddressTaken = true;
        var assignment = new HAssign(new HLocal(t) { Type = returnType }, expr);
        Emit(assignment, call.Addr);
        int size = _p.Layouts.SizeOf(returnType).Size;
        if (kind == ReturnKind.StructInRegisterPair)
        {
            for (int word = 0; word < 2; word++)
            {
                if (!projs.TryGetValue(word == 0 ? CallResult.IntReturn : CallResult.IntReturn2, out Node? reg)) continue;
                List<Part>? leaves = StructLeaves(new HLocal(t) { Type = returnType }, returnType, 8 * word, Math.Min(8, size - 8 * word), integerWords: true);
                _sem[reg] = StructWord(leaves, 8);
            }
            RecordPairedAggregateResult(call, expr, returnType, t, assignment, projs);
            return;
        }
        List<Part>? members = StructLeaves(new HLocal(t) { Type = returnType }, returnType, 0, size);
        if (members == null) return;
        bool isDouble = members[0].Size == 8;
        foreach (Part member in members)
        {
            int k = member.Offset / (isDouble ? 8 : 4);
            if (k >= 4 || member.Size != (isDouble ? 8 : 4)) continue;
            if (isDouble)
            {
                if (projs.TryGetValue(FloatResultLane0[k], out Node? lo)) _sem[lo] = new SHalf(member.Value, false, null);
                if (projs.TryGetValue(FloatResultLane1[k], out Node? hi)) _sem[hi] = new SHalf(member.Value, true, null);
            }
            else if (projs.TryGetValue(FloatResultLane0[k], out Node? lane)) _sem[lane] = new SVal(member.Value);
        }
    }

    /// <summary>
    /// A pair returned in x0/x1 and stored by one STP is a complete value of the call's exact return type.
    /// If those bytes were previously a different stack struct, ask the existing reaching-definition pass
    /// to separate their lifetimes. Scalar-compatible prefixes do not prove the two structs are the same.
    /// </summary>
    private static readonly string? ReturnStorageTrace = Environment.GetEnvironmentVariable("REWIND_RETURN_STORAGE_TRACE");

    private void RegisterResultStorage(Dictionary<int, Node> projs, TypeSig type)
    {
        bool tracing = ReturnStorageTrace != null && _method.FullName.Contains(ReturnStorageTrace, StringComparison.Ordinal);
        if (tracing)
            foreach (var (which, node) in projs)
                if (which is CallResult.IntReturn or CallResult.IntReturn2)
                    Console.Error.WriteLine($"[return-storage] {type.ShortName} %{node.Id}: {string.Join("; ", _uses.GetValueOrDefault(node, []).Select(n => Function.Describe(n)))}");
        if (!IsStructType(type) || type.ContainsGenericParameter || !Nameable(type) || type.Definition!.IsByRefLike ||
            !projs.TryGetValue(CallResult.IntReturn, out Node? low) || !projs.TryGetValue(CallResult.IntReturn2, out Node? high) ||
            !_uses.TryGetValue(low, out List<Node>? lowUsers) || !_uses.TryGetValue(high, out List<Node>? highUsers)) return;
        TypeLayout layout = _p.Layouts.Of(type);
        if (!layout.Known || layout.Size is <= 8 or > 16 || layout.Fields.Length == 0 ||
            layout.Fields.Length != type.Definition.Fields.Count(f => !f.IsStatic)) return;
        int end = 0;
        TypeSig[] arguments = type is GenericInstSig generic ? generic.Arguments : [];
        foreach (FieldSlot field in layout.Fields.OrderBy(f => f.Offset))
        {
            if (field.Offset < end || field.Size <= 0 || field.Offset + field.Size > layout.Size ||
                field.Field.IsStatic || !ReferenceEquals(field.Field.DeclaringType, type.Definition) ||
                field.Type is OpaqueSig or ByRefSig || field.Type.ContainsGenericParameter ||
                _m.Sigs.Substitute(field.Field.Type, arguments, []).Key != field.Type.Key ||
                _p.Layouts.SizeOf(field.Type) is not { Known: true } size || size.Size != field.Size) return;
            end = field.Offset + field.Size;
        }
        // Match either a single STP x0, x1 (same Addr) OR two same-block STR stores to [start] and [start+8]
        // with no intervening store, load, or call overlapping [start, start+16).
        foreach (Node first in lowUsers)
        {
            if (first.Dead || first.Op != Op.Store || !ReferenceEquals(first.In[1], low) || first.Block == null ||
                first.Addr == 0 || !IsFrameAddress(first.In[0], out int start)) continue;
            bool pair = highUsers.Any(second =>
            {
                if (second.Dead || second.Op != Op.Store ||
                    !ReferenceEquals(second.In[1], high) || !ReferenceEquals(second.Block, first.Block) ||
                    !IsFrameAddress(second.In[0], out int at) || at != start + 8)
                    return false;
                if (second.Addr == first.Addr) return true;
                int i1 = first.Block.Nodes.IndexOf(first);
                int i2 = first.Block.Nodes.IndexOf(second);
                if (i1 < 0 || i2 < 0) return false;
                int lo = Math.Min(i1, i2), hi = Math.Max(i1, i2);
                if (hi - lo > 6) return false;
                for (int m = lo + 1; m < hi; m++)
                {
                    Node mid = first.Block.Nodes[m];
                    if (mid.Dead) continue;
                    if (mid.Op is Op.Call or Op.TailCall) return false;
                    if (mid.Op is Op.Store or Op.Load && IsFrameAddress(mid.In[0], out int mo) &&
                        mo < start + 16 && mo + Math.Max(1, mid.Type.Bytes()) > start)
                        return false;
                }
                return true;
            });
            if (!pair) continue;
            if (tracing) Console.Error.WriteLine($"[return-storage] {type.ShortName} complete at {start} from 0x{first.Addr:X}");
            bool covered = false;
            foreach (var (at, held) in _frameTypes)
            {
                var size = _p.Layouts.SizeOf(held);
                if (!size.Known || at >= start + layout.Size || start >= at + size.Size) continue;
                covered = true;
                // Taking the address of a struct's field is an ordinary view, including a field at offset 0.
                if (!ExactFrameView(held, start - at, type))
                {
                    FrameConflicts.Add(at);
                    // As with a struct handed where another struct is expected, stack values captured
                    // for arguments the real ABI never takes cannot join these lifetimes. The existing
                    // splitter still requires every ignored load use to be such an untaken argument.
                    ScalarSlotConflicts.Add(at);
                }
            }
            if (!covered) VoteCopyType(start, type);
        }
    }

    private bool ExactFrameView(TypeSig held, int offset, TypeSig wanted, int depth = 0)
    {
        if (offset == 0 && held.Key == wanted.Key) return true;
        if (depth >= 8 || offset < 0 || !IsStructType(held) || Open(held)) return false;
        TypeLayout layout = _p.Layouts.Of(held);
        if (!layout.Known) return false;
        FieldSlot[] containing = layout.Fields.Where(f => f.Offset <= offset && offset < f.Offset + f.Size).ToArray();
        return containing.Length == 1 && ExactFrameView(containing[0].Type, offset - containing[0].Offset, wanted, depth + 1);
    }


}

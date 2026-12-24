using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Arm64;

/// <summary>
/// SIMD instructions, lifted element by element over the four 32-bit lanes a register is kept in: what the
/// vector instruction computes is written out for each element as the scalar operation it is.
/// </summary>
public sealed partial class A64Lifter
{
    private static VT ElemType(int bytes) => VTExtensions.IntOfBytes(bytes);

    /// <summary>Element <paramref name="index"/> (of <paramref name="bytes"/> bytes) of SIMD register <paramref name="v"/>.</summary>
    private Node Elem(int v, int bytes, int index)
    {
        if (bytes == 4) return Lane(v, index);
        if (bytes == 8) return Qword(v, index);
        int lane = index * bytes / 4, shift = index * bytes % 4 * 8;
        Node value = Lane(v, lane);
        if (shift != 0) value = _b.Shift(Op.ShrU, value, C(VT.I8, shift));
        return _b.Trunc(value, ElemType(bytes));
    }

    /// <summary>Writes one element, leaving the rest of the register as it is.</summary>
    private void SetElem(int v, int bytes, int index, Node value)
    {
        if (bytes == 4) { SetLane(v, index, value); return; }
        if (bytes == 8) { SetQword(v, index, value); return; }
        int lane = index * bytes / 4, shift = index * bytes % 4 * 8;
        uint mask = (bytes == 1 ? 0xFFu : 0xFFFFu) << shift;
        Node kept = _b.And(Lane(v, lane), C(VT.I32, ~mask));
        Node put = _b.ZExt(value, VT.I32);
        if (shift != 0) put = _b.Shift(Op.Shl, put, C(VT.I8, shift));
        SetLane(v, lane, _b.Or(kept, put));
    }

    /// <summary>
    /// Writes a whole register from its elements; the elements past the given ones (the upper half of a 64-bit
    /// vector, all but the first of a scalar) are zero.
    /// </summary>
    private void SetElems(int v, int bytes, Node?[] elements)
    {
        int perRegister = 16 / bytes;
        Node Element(int k) => k < elements.Length && elements[k] != null ? elements[k]! : C(ElemType(bytes), 0);
        if (bytes == 8)
        {
            SetQword(v, 0, Element(0));
            SetQword(v, 1, Element(1));
            return;
        }
        var lanes = new Node[4];
        int perLane = 4 / bytes;
        for (int lane = 0; lane < 4; lane++)
        {
            if (bytes == 4) { lanes[lane] = Element(lane); continue; }
            Node? combined = null;
            for (int k = 0; k < perLane; k++)
            {
                Node part = _b.ZExt(Element(lane * perLane + k), VT.I32);
                if (k != 0) part = _b.Shift(Op.Shl, part, C(VT.I8, k * bytes * 8));
                combined = combined == null ? part : _b.Or(combined, part);
            }
            lanes[lane] = combined!;
        }
        _ = perRegister;
        for (int lane = 0; lane < 4; lane++) SetLane(v, lane, lanes[lane]);
    }

    private Node AllOnes(Node condition, VT type) => _b.Select(condition, C(type, -1), C(type, 0));

    private Node AsF(Node bits) => _b.BitsToF(bits);
    private Node Bits(Node f) => _b.FToBits(f);

    private void LiftVec(in A64Instruction ins)
    {
        A64Instruction i = ins;
        var kind = (VecKind)i.Imm;
        bool q = (i.Imm2 & 1) != 0, scalar = (i.Imm2 & 2) != 0;
        int bytes = i.ElemSize;
        VT t = ElemType(bytes);
        int count = scalar ? 1 : (q ? 16 : 8) / bytes;
        VT ft = bytes == 8 ? VT.F64 : VT.F32;
        Node A(int k) => Elem(i.Rn, bytes, k);
        Node B(int k) => Elem(i.Rm, bytes, k);
        Node D(int k) => Elem(i.Rd, bytes, k);
        Node F(Node bits) => AsF(bits);
        var result = new Node?[count];

        switch (kind)
        {
            case VecKind.OrNot:
            {
                var values = new Node?[q ? 2 : 1];
                for (int k = 0; k < values.Length; k++) values[k] = _b.Or(Qword(i.Rn, k), _b.Not(Qword(i.Rm, k)));
                SetElems(i.Rd, 8, values);
                return;
            }
            case VecKind.LoadStructure or VecKind.StoreStructure:
            {
                // Snapshot every operand before writing; register lists wrap at V31.
                int registers = i.Amount;
                Node address = X(i.Rn);
                var values = new Node?[registers][];
                for (int register = 0; register < registers; register++)
                {
                    values[register] = new Node?[count];
                    for (int lane = 0; lane < count; lane++)
                        values[register][lane] = kind == VecKind.StoreStructure
                            ? Elem((i.Rd + register) & 31, bytes, lane)
                            : LoadAt(At(address, (lane * registers + register) * bytes), t);
                }
                if (kind == VecKind.StoreStructure)
                {
                    for (int lane = 0; lane < count; lane++)
                        for (int register = 0; register < registers; register++)
                            _b.Store(At(address, (lane * registers + register) * bytes), values[register][lane]!);
                }
                else for (int register = 0; register < registers; register++) SetElems((i.Rd + register) & 31, bytes, values[register]);
                if (i.Mode == A64Mode.PostIndex) SetR(i.Rn, true, _b.Add(address, C(VT.I64, i.Size)));
                return;
            }
            // ---- integer, element-wise
            case VecKind.Add or VecKind.Sub or VecKind.Mul or VecKind.Mla or VecKind.Mls or VecKind.CmEq or VecKind.CmTst or VecKind.CmGt or VecKind.CmGe or VecKind.CmHi or
                VecKind.CmHs or VecKind.SMax or VecKind.SMin or VecKind.UMax or VecKind.UMin:
                for (int k = 0; k < count; k++)
                {
                    Node a = A(k), b = B(k);
                    result[k] = kind switch
                    {
                        VecKind.Add => _b.Add(a, b),
                        VecKind.Sub => _b.Sub(a, b),
                        VecKind.Mul => _b.Mul(a, b),
                        VecKind.Mla => _b.Add(D(k), _b.Mul(a, b)),
                        VecKind.Mls => _b.Sub(D(k), _b.Mul(a, b)),
                        VecKind.CmEq => AllOnes(_b.Cmp(Op.CmpEq, a, b), t),
                        VecKind.CmTst => AllOnes(_b.Cmp(Op.CmpNe, _b.And(a, b), C(t, 0)), t),
                        VecKind.CmGt => AllOnes(_b.Cmp(Op.CmpLtS, b, a), t),
                        VecKind.CmGe => AllOnes(_b.Cmp(Op.CmpLeS, b, a), t),
                        VecKind.CmHi => AllOnes(_b.Cmp(Op.CmpLtU, b, a), t),
                        VecKind.CmHs => AllOnes(_b.Cmp(Op.CmpLeU, b, a), t),
                        VecKind.SMax => _b.Select(_b.Cmp(Op.CmpLtS, a, b), b, a),
                        VecKind.SMin => _b.Select(_b.Cmp(Op.CmpLtS, b, a), b, a),
                        VecKind.UMax => _b.Select(_b.Cmp(Op.CmpLtU, a, b), b, a),
                        _ => _b.Select(_b.Cmp(Op.CmpLtU, b, a), b, a),
                    };
                }
                break;
            case VecKind.Ushl or VecKind.Sshl:
                for (int k = 0; k < count; k++)
                {
                    Node a = A(k), shift = _b.SExt(_b.Trunc(B(k), VT.I8), VT.I32);
                    Node width = C(VT.I32, bytes * 8), zero = C(t, 0), rightCount = _b.Neg(shift);
                    // The signed low byte determines direction. ARM does not mask an oversized shift
                    // back into range as a CLR shift does; a signed right shift instead fills with the sign.
                    Node left = _b.Select(_b.Cmp(Op.CmpLtU, shift, width), _b.Shift(Op.Shl, a, shift), zero);
                    Op rightOp = kind == VecKind.Ushl ? Op.ShrU : Op.ShrS;
                    Node beyond = kind == VecKind.Ushl ? zero : _b.Shift(Op.ShrS, a, C(VT.I8, bytes * 8 - 1));
                    Node right = _b.Select(_b.Cmp(Op.CmpLtU, rightCount, width), _b.Shift(rightOp, a, rightCount), beyond);
                    result[k] = _b.Select(_b.Cmp(Op.CmpLtS, shift, C(VT.I32, 0)), right, left);
                }
                break;
            case VecKind.Cnt:
                for (int k = 0; k < count; k++)
                {
                    // Byte population count in ordinary integer IR; no unresolved Popcnt intrinsic.
                    Node a = A(k);
                    a = _b.Sub(a, _b.And(_b.Shift(Op.ShrU, a, C(VT.I8, 1)), C(t, 0x55)));
                    a = _b.Add(_b.And(a, C(t, 0x33)), _b.And(_b.Shift(Op.ShrU, a, C(VT.I8, 2)), C(t, 0x33)));
                    result[k] = _b.And(_b.Add(a, _b.Shift(Op.ShrU, a, C(VT.I8, 4))), C(t, 0x0F));
                }
                break;
            case VecKind.Bsl or VecKind.Bit or VecKind.Bif:
                for (int k = 0; k < (q ? 2 : 1); k++)
                {
                    Node d = Qword(i.Rd, k), n = Qword(i.Rn, k), m = Qword(i.Rm, k);
                    result[k] = kind switch
                    {
                        VecKind.Bsl => _b.Or(_b.And(d, n), _b.And(_b.Not(d), m)),
                        VecKind.Bit => _b.Or(_b.And(d, _b.Not(m)), _b.And(n, m)),
                        _ => _b.Or(_b.And(d, m), _b.And(n, _b.Not(m))),
                    };
                }
                SetElems(i.Rd, 8, result);
                return;
            case VecKind.Neg or VecKind.Abs or VecKind.Not or VecKind.CmEqZero or VecKind.CmGtZero or VecKind.CmGeZero or VecKind.CmLeZero or VecKind.CmLtZero:
                for (int k = 0; k < count; k++)
                {
                    Node a = A(k), zero = C(t, 0);
                    result[k] = kind switch
                    {
                        VecKind.Neg => _b.Neg(a),
                        VecKind.Abs => _b.Select(_b.Cmp(Op.CmpLtS, a, zero), _b.Neg(a), a),
                        VecKind.Not => _b.Not(a),
                        VecKind.CmEqZero => AllOnes(_b.Cmp(Op.CmpEq, a, zero), t),
                        VecKind.CmGtZero => AllOnes(_b.Cmp(Op.CmpLtS, zero, a), t),
                        VecKind.CmGeZero => AllOnes(_b.Cmp(Op.CmpLeS, zero, a), t),
                        VecKind.CmLeZero => AllOnes(_b.Cmp(Op.CmpLeS, a, zero), t),
                        _ => AllOnes(_b.Cmp(Op.CmpLtS, a, zero), t),
                    };
                }
                break;

            // ---- floating point, element-wise
            case VecKind.FAdd or VecKind.FSub or VecKind.FMul or VecKind.FDiv or VecKind.FMax or VecKind.FMin or VecKind.FMaxNm or VecKind.FMinNm or
                VecKind.FAbd or VecKind.FMla or VecKind.FMls or VecKind.FCmEq or VecKind.FCmGe or VecKind.FCmGt or VecKind.FACmGe or VecKind.FACmGt:
                for (int k = 0; k < count; k++)
                {
                    Node a = F(A(k)), b = F(B(k));
                    if (kind is VecKind.FACmGe or VecKind.FACmGt)
                    {
                        a = _b.Raw(Op.FAbs, ft, a);
                        b = _b.Raw(Op.FAbs, ft, b);
                    }
                    result[k] = kind switch
                    {
                        VecKind.FAdd => Bits(_b.Raw(Op.FAdd, ft, a, b)),
                        VecKind.FSub => Bits(_b.Raw(Op.FSub, ft, a, b)),
                        VecKind.FMul => Bits(_b.Raw(Op.FMul, ft, a, b)),
                        VecKind.FDiv => Bits(_b.Raw(Op.FDiv, ft, a, b)),
                        VecKind.FMax or VecKind.FMaxNm => Bits(_b.Raw(Op.FMax, ft, a, b)),
                        VecKind.FMin or VecKind.FMinNm => Bits(_b.Raw(Op.FMin, ft, a, b)),
                        VecKind.FAbd => Bits(_b.Raw(Op.FAbs, ft, _b.Raw(Op.FSub, ft, a, b))),
                        VecKind.FMla => Bits(_b.Raw(Op.FAdd, ft, F(D(k)), _b.Raw(Op.FMul, ft, a, b))),
                        VecKind.FMls => Bits(_b.Raw(Op.FSub, ft, F(D(k)), _b.Raw(Op.FMul, ft, a, b))),
                        VecKind.FCmEq => AllOnes(_b.Raw(Op.FCmpEq, VT.I1, a, b), t),
                        VecKind.FCmGe or VecKind.FACmGe => AllOnes(_b.Raw(Op.FCmpLe, VT.I1, b, a), t),
                        _ => AllOnes(_b.Raw(Op.FCmpLt, VT.I1, b, a), t),
                    };
                }
                break;
            case VecKind.FNeg or VecKind.FAbs or VecKind.FSqrt:
                for (int k = 0; k < count; k++)
                {
                    Op op = kind switch { VecKind.FNeg => Op.FNeg, VecKind.FAbs => Op.FAbs, _ => Op.FSqrt };
                    result[k] = Bits(_b.Raw(op, ft, F(A(k))));
                }
                break;
            case VecKind.FRint:
                for (int k = 0; k < count; k++)
                {
                    string name = RoundingName((A64Rounding)i.Amount) ?? throw new NotSupportedException($"vector rounding {(A64Rounding)i.Amount}");
                    result[k] = Bits(Intrinsic("math." + name, ft, F(A(k))));
                }
                break;
            case VecKind.Scvtf or VecKind.Ucvtf:
                for (int k = 0; k < count; k++)
                    result[k] = Bits(_b.Raw(kind == VecKind.Scvtf ? Op.SIntToF : Op.UIntToF, ft, A(k)));
                break;
            case VecKind.FCvtzs or VecKind.FCvtzu:
                for (int k = 0; k < count; k++)
                    result[k] = SaturatingFloatToInt(F(A(k)), t, kind == VecKind.FCvtzs);
                break;
            case VecKind.FCvtzsFixed or VecKind.FCvtzuFixed:
                for (int k = 0; k < count; k++)
                {
                    // Scaling by 2^fbits is exact while finite; overflow becomes infinity and is
                    // saturated by the same guarded conversion used by the integer form.
                    Node scaled = _b.Raw(Op.FMul, ft, F(A(k)), FloatConstant(ft, Math.ScaleB(1.0, i.Amount)));
                    result[k] = SaturatingFloatToInt(scaled, t, kind == VecKind.FCvtzsFixed);
                }
                break;

            // ---- by element
            case VecKind.MulElem or VecKind.MlaElem or VecKind.MlsElem:
            {
                Node b = Elem(i.Rm, bytes, i.Amount);
                for (int k = 0; k < count; k++)
                {
                    Node product = _b.Mul(A(k), b);
                    result[k] = kind switch { VecKind.MulElem => product, VecKind.MlaElem => _b.Add(D(k), product), _ => _b.Sub(D(k), product) };
                }
                break;
            }
            case VecKind.FMulElem or VecKind.FMlaElem or VecKind.FMlsElem:
            {
                Node b = F(Elem(i.Rm, bytes, i.Amount));
                for (int k = 0; k < count; k++)
                {
                    Node product = _b.Raw(Op.FMul, ft, F(A(k)), b);
                    result[k] = Bits(kind switch
                    {
                        VecKind.FMulElem => product,
                        VecKind.FMlaElem => _b.Raw(Op.FAdd, ft, F(D(k)), product),
                        _ => _b.Raw(Op.FSub, ft, F(D(k)), product),
                    });
                }
                break;
            }

            // ---- shifts and size changes
            case VecKind.Shl or VecKind.Ushr or VecKind.Sshr or VecKind.UshrAcc or VecKind.SshrAcc:
                for (int k = 0; k < count; k++)
                {
                    Node a = A(k);
                    int width = bytes * 8;
                    result[k] = kind switch
                    {
                        VecKind.Shl => _b.Shift(Op.Shl, a, C(VT.I8, i.Amount)),
                        VecKind.Ushr or VecKind.UshrAcc => i.Amount >= width ? C(t, 0) : _b.Shift(Op.ShrU, a, C(VT.I8, i.Amount)),
                        _ => _b.Shift(Op.ShrS, a, C(VT.I8, Math.Min(i.Amount, width - 1))),
                    };
                    if (kind is VecKind.UshrAcc or VecKind.SshrAcc) result[k] = _b.Add(D(k), result[k]!);
                }
                break;
            case VecKind.Ushll or VecKind.Sshll:
            {
                int wide = bytes * 2, n = 8 / bytes, first = q ? n : 0;
                var widened = new Node?[n];
                for (int k = 0; k < n; k++)
                {
                    Node e = Widen(Elem(i.Rn, bytes, first + k), ElemType(wide), kind == VecKind.Sshll);
                    widened[k] = i.Amount == 0 ? e : _b.Shift(Op.Shl, e, C(VT.I8, i.Amount));
                }
                SetElems(i.Rd, wide, widened);
                return;
            }
            case VecKind.FCmLtZero or VecKind.FCmEqZero or VecKind.FCmGtZero or VecKind.FCmGeZero or VecKind.FCmLeZero:
                for (int k = 0; k < count; k++)
                {
                    Node value = F(A(k)), zero = C(ft, 0);
                    Node condition = kind switch
                    {
                        VecKind.FCmEqZero => _b.Raw(Op.FCmpEq, VT.I1, value, zero),
                        VecKind.FCmGtZero => _b.Raw(Op.FCmpLt, VT.I1, zero, value),
                        VecKind.FCmGeZero => _b.Raw(Op.FCmpLe, VT.I1, zero, value),
                        VecKind.FCmLeZero => _b.Raw(Op.FCmpLe, VT.I1, value, zero),
                        _ => _b.Raw(Op.FCmpLt, VT.I1, value, zero),
                    };
                    result[k] = AllOnes(condition, t);
                }
                break;
            case VecKind.FCvtL:
            {
                var widened = new Node?[2];
                int first = q ? 2 : 0;
                for (int k = 0; k < 2; k++) widened[k] = Bits(_b.Raw(Op.FExt, VT.F64, AsF(Elem(i.Rn, 4, first + k))));
                SetElems(i.Rd, 8, widened);
                return;
            }
            case VecKind.FCvtN:
            {
                // Snapshot both source doubles before any destination write:
                // FCVTN2 can overlap its source and must preserve its low half.
                var narrowed = new Node[2];
                for (int k = 0; k < 2; k++)
                    narrowed[k] = Bits(_b.Raw(Op.FTrunc, VT.F32, AsF(Elem(i.Rn, 8, k))));
                if (!q) SetElems(i.Rd, 4, narrowed);
                else for (int k = 0; k < 2; k++) SetElem(i.Rd, 4, 2 + k, narrowed[k]);
                return;
            }
            case VecKind.Xtn or VecKind.Shrn:
            {
                int n = 8 / bytes;
                var narrowed = new Node[n];
                for (int k = 0; k < n; k++)
                {
                    Node source = Elem(i.Rn, bytes * 2, k);
                    if (kind == VecKind.Shrn) source = _b.Shift(Op.ShrU, source, C(VT.I8, i.Amount));
                    narrowed[k] = _b.Trunc(source, t);
                }
                if (!q)
                {
                    SetElems(i.Rd, bytes, narrowed);
                    return;
                }
                for (int k = 0; k < n; k++) SetElem(i.Rd, bytes, n + k, narrowed[k]);
                return;
            }

            // ---- rearranging
            case VecKind.Rev64 or VecKind.Rev32:
            {
                int blockBytes = kind == VecKind.Rev64 ? 8 : 4;
                if (scalar || (kind == VecKind.Rev64 ? bytes is not (1 or 2 or 4) : bytes is not (1 or 2)))
                {
                    Unknown(i, kind == VecKind.Rev64 ? "REV64 arrangement" : "REV32 arrangement");
                    return;
                }
                // The low log2(blockBytes/bytes) index bits select an element within each block.
                // Read every input before SetElems writes Rd, including when Rd aliases Rn.
                int reverseMask = blockBytes / bytes - 1;
                for (int k = 0; k < count; k++) result[k] = A(k ^ reverseMask);
                break;
            }
            case VecKind.Zip1 or VecKind.Zip2 or VecKind.Uzp1 or VecKind.Uzp2 or VecKind.Trn1 or VecKind.Trn2:
            {
                var a = new Node[count];
                var b = new Node[count];
                for (int k = 0; k < count; k++) { a[k] = A(k); b[k] = B(k); }
                int half = count / 2;
                for (int k = 0; k < count; k++)
                {
                    int pair = k / 2;
                    bool second = (k & 1) != 0;
                    result[k] = kind switch
                    {
                        VecKind.Zip1 => second ? b[pair] : a[pair],
                        VecKind.Zip2 => second ? b[half + pair] : a[half + pair],
                        VecKind.Uzp1 => k < half ? a[2 * k] : b[2 * (k - half)],
                        VecKind.Uzp2 => k < half ? a[2 * k + 1] : b[2 * (k - half) + 1],
                        VecKind.Trn1 => second ? b[k - 1] : a[k],
                        _ => second ? b[k] : a[k + 1],
                    };
                }
                break;
            }
            case VecKind.Ext:
            {
                int length = q ? 16 : 8;
                for (int k = 0; k < length; k++)
                {
                    int from = i.Amount + k;
                    result = result.Length == length ? result : new Node?[length];
                    result[k] = from < length ? Elem(i.Rn, 1, from) : Elem(i.Rm, 1, from - length);
                }
                SetElems(i.Rd, 1, result);
                return;
            }

            // ---- reductions
            case VecKind.UAddLongV or VecKind.SAddLongV:
            {
                int wide = bytes * 2;
                VT wideType = ElemType(wide);
                Node sum = C(wideType, 0);
                for (int k = 0; k < count; k++) sum = _b.Add(sum, Widen(A(k), wideType, kind == VecKind.SAddLongV));
                SetScalarBits(i.Rd, sum, wide);
                return;
            }
            case VecKind.FAddPair:
                SetScalarBits(i.Rd, Bits(_b.Raw(Op.FAdd, ft, F(Elem(i.Rn, bytes, 0)), F(Elem(i.Rn, bytes, 1)))), bytes);
                return;
            case VecKind.AddPair:
                SetScalarBits(i.Rd, _b.Add(Qword(i.Rn, 0), Qword(i.Rn, 1)), 8);
                return;
            case VecKind.AddV or VecKind.SMaxV or VecKind.SMinV or VecKind.UMaxV or VecKind.UMinV or VecKind.FMaxV or VecKind.FMinV or VecKind.FMaxNmV or VecKind.FMinNmV:
            {
                int n = (q ? 16 : 8) / bytes;
                Node acc = A(0);
                for (int k = 1; k < n; k++)
                {
                    Node e = A(k);
                    acc = kind switch
                    {
                        VecKind.AddV => _b.Add(acc, e),
                        VecKind.SMaxV => _b.Select(_b.Cmp(Op.CmpLtS, acc, e), e, acc),
                        VecKind.SMinV => _b.Select(_b.Cmp(Op.CmpLtS, e, acc), e, acc),
                        VecKind.UMaxV => _b.Select(_b.Cmp(Op.CmpLtU, acc, e), e, acc),
                        VecKind.UMinV => _b.Select(_b.Cmp(Op.CmpLtU, e, acc), e, acc),
                        VecKind.FMaxV or VecKind.FMaxNmV => Bits(_b.Raw(Op.FMax, VT.F32, F(acc), F(e))),
                        _ => Bits(_b.Raw(Op.FMin, VT.F32, F(acc), F(e))),
                    };
                }
                SetScalarBits(i.Rd, bytes < 4 ? _b.ZExt(acc, VT.I32) : acc, bytes == 8 ? 8 : 4);
                return;
            }
            default:
                Unknown(i, "VecOp " + kind);
                return;
        }

        if (scalar)
        {
            Node r = result[0]!;
            SetScalarBits(i.Rd, bytes < 4 ? _b.ZExt(r, VT.I32) : r, bytes == 8 ? 8 : 4);
            return;
        }
        SetElems(i.Rd, bytes, result);
    }

    /// <summary>LD1/ST1 of one element, and LD1R (one element loaded into every element).</summary>
    private void LiftLaneAccess(in A64Instruction i)
    {
        var (address, back) = AddressOf(i);
        int bytes = i.ElemSize;
        bool q = (i.Imm2 & 1) != 0;
        switch (i.Op)
        {
            case A64Op.Ld1Lane:
                SetElem(i.Rd, bytes, i.Amount, LoadAt(address, ElemType(bytes)));
                break;
            case A64Op.St1Lane:
                _b.Store(address, Elem(i.Rd, bytes, i.Amount));
                break;
            default:
            {
                Node value = LoadAt(address, ElemType(bytes));
                var all = new Node?[(q ? 16 : 8) / bytes];
                for (int k = 0; k < all.Length; k++) all[k] = value;
                SetElems(i.Rd, bytes, all);
                break;
            }
        }
        WriteBack(i, back);
    }
}

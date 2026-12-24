using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Analysis.Runtime;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    private readonly Dictionary<Node, Node> _runtimeArraySizeOwners = [];

    // Covariant reference arrays still use one reference slot per element. Preserve the
    // exact array identity and its null observation before replacing metadata with sizeof.
    private SVal? RuntimeArrayElementSize(Node node, AddressParts address, SObjKlass klass)
    {
        if (node.Dead || address.Base is not { Op: Op.Load, In.Length: 1, Dead: false } classRead ||
            !OrdinaryMetadataPointerLoad(classRead) ||
            !MetadataAddress(classRead.In[0], out Node? objectBase, out long classOffset) || classOffset != 0 ||
            !ReferenceEquals(objectBase, klass.Object) ||
            !_sem.TryGetValue(klass.Object, out Sem? value) || value is not SVal { Type: SzArraySig type } ||
            !ArrayObservedNonNull(klass.Object, classRead))
            return null;
        SVal? size = RuntimeTypeSizeRead(node, address, type.ElementType, _p.Klass.ElementSize);
        if (size != null) _runtimeArraySizeOwners[node] = klass.Object;
        return size;
    }

    // Only an explicit, dominating non-null edge, a direct SzArrayNew, or a load from a field of a
    // fresh unescaped ObjectNew initialized only with SzArrayNew qualifies.
    private bool ArrayObservedNonNull(Node array, Node at)
    {
        if (_cfg == null || at.Block == null || !_cfg.IsReachable(at.Block)) return false;
        if (Rewind.Analysis.Runtime.Arm64ArrayAccessShape.FreshAllocation(array, _p.Helpers.KindAt)) return true;
        if (FreshObjectArrayFieldNonNull(array)) return true;
        foreach (Block block in _fn.Blocks)
        {
            if (!_cfg.IsReachable(block) || ReferenceEquals(block, at.Block) ||
                block.Nodes.LastOrDefault(n => !n.Dead) is not { Op: Op.Branch, In.Length: 1 } branch ||
                block.Succs.Count != 2) continue;
            Node condition = branch.In[0];
            if (condition.Dead || condition.Op is not (Op.CmpEq or Op.CmpNe) || condition.In.Length != 2 ||
                !((ReferenceEquals(condition.In[0], array) && condition.In[1].IsConstValue(0)) ||
                  (ReferenceEquals(condition.In[1], array) && condition.In[0].IsConstValue(0)))) continue;
            Block nonNull = block.Succs[condition.Op == Op.CmpNe ? 0 : 1];
            if (nonNull.Preds.Count == 1 && ReferenceEquals(nonNull.Preds[0], block) &&
                _cfg.Dominates(nonNull, at.Block)) return true;
        }
        return false;
    }

    private bool FreshObjectArrayFieldNonNull(Node load)
    {
        if (load.Dead || load.Op != Op.Load || load.Type != VT.I64 || load.In.Length != 1 ||
            load.Block == null || _cfg == null || !_cfg.IsReachable(load.Block) ||
            !OrdinaryMetadataPointerLoad(load) ||
            !MetadataAddress(load.In[0], out Node? owner, out long fieldOff) ||
            owner == null || fieldOff <= 0 ||
            owner is not { Op: Op.Proj, Imm: CallResult.IntReturn, In.Length: 1, Dead: false } ||
            owner.In[0] is not { Op: Op.Call, Aux: CallInfo { Indirect: false, Intrinsic: null } alloc, Dead: false } ||
            _p.Helpers.KindAt(alloc.Target) != HelperKind.ObjectNew)
            return false;
        // Collect all nodes that could mutate `owner + fieldOff`: stores to `owner + fieldOff`
        // must all be FreshAllocation SzArrayNew (with at least one dominating `load`), and no
        // escaping use of `owner` (other than Object::.ctor) may reach `load`.
        bool hasDominatingInit = false;
        var escapeBlocks = new List<(Block Block, Node Node)>();
        foreach (Block block in _fn.Blocks)
        {
            if (!_cfg.IsReachable(block)) continue;
            foreach (Node node in block.Nodes)
            {
                if (node.Dead) continue;
                if (node.Op == Op.Store && node.In.Length == 2)
                {
                    if (MetadataAddress(node.In[0], out Node? dstBase, out long dstOff) && ReferenceEquals(dstBase, owner))
                    {
                        long dstSize = node.In[1].Type.Bytes();
                        if (dstOff < fieldOff + _ptr && fieldOff < dstOff + dstSize)
                        {
                            if (dstOff != fieldOff || dstSize != _ptr ||
                                !Rewind.Analysis.Runtime.Arm64ArrayAccessShape.FreshAllocation(node.In[1], _p.Helpers.KindAt))
                                return false;
                            if (ReferenceEquals(block, load.Block))
                            {
                                if (_position.TryGetValue(node, out int sp) && _position.TryGetValue(load, out int lp) && sp < lp)
                                    hasDominatingInit = true;
                            }
                            else if (_cfg.Dominates(block, load.Block))
                                hasDominatingInit = true;
                        }
                        continue;
                    }
                    if (ReferenceEquals(node.In[1], owner))
                        escapeBlocks.Add((block, node));
                    continue;
                }
                if (node.Op is Op.Call or Op.TailCall)
                {
                    bool usesOwner = false;
                    for (int i = 0; i < node.In.Length; i++)
                        if (ReferenceEquals(node.In[i], owner)) { usesOwner = true; break; }
                    if (!usesOwner) continue;
                    // Allow System.Object::.ctor(owner) before the field is initialized.
                    if (node.Aux is CallInfo { Indirect: false, Intrinsic: null } ci &&
                        _m.MethodsByAddress.TryGetValue(ci.Target, out var ms) &&
                        ms.Count == 1 && ms[0].Name == ".ctor" && ms[0].DeclaringType.FullName == "System.Object")
                        continue;
                    escapeBlocks.Add((block, node));
                }
            }
        }
        if (!hasDominatingInit) return false;
        foreach (var (escBlock, escNode) in escapeBlocks)
        {
            if (ReferenceEquals(escBlock, load.Block))
            {
                if (_position.TryGetValue(escNode, out int ep) && _position.TryGetValue(load, out int lp) && ep < lp)
                    return false;
                continue;
            }
            // If `load.Block` is reachable from `escBlock` without exiting, `owner` may have escaped before `load`.
            var seen = new HashSet<Block>();
            var work = new Stack<Block>();
            work.Push(escBlock);
            while (work.TryPop(out Block? cur))
            {
                if (!seen.Add(cur)) continue;
                foreach (Block succ in cur.Succs)
                {
                    if (ReferenceEquals(succ, load.Block)) return false;
                    work.Push(succ);
                }
            }
        }
        return true;
    }

    private bool ArrayLengthRead(Node node, Node array)
    {
        while (!node.Dead && node.Op is Op.ZExt or Op.SExt && node.In.Length == 1) node = node.In[0];
        return !node.Dead && node.Op == Op.Load && node.Type == VT.I64 && OrdinaryMetadataPointerLoad(node) &&
            MetadataAddress(node.In[0], out Node? basis, out long offset) &&
            ReferenceEquals(basis, array) && offset == _header + _ptr;
    }

    private bool ArrayIndexGuard(Node array, Node index, Node at)
    {
        if (array.Dead || index.Dead || at.Dead || _cfg == null || at.Block == null || !_cfg.IsReachable(at.Block)) return false;
        static Node Word(Node n) => n.Op is Op.ZExt or Op.SExt && n.In.Length == 1 && n.In[0].Type == VT.I32 ? n.In[0] : n;
        foreach (Block block in _fn.Blocks)
        {
            if (!_cfg.IsReachable(block) || block.Nodes.LastOrDefault(n => !n.Dead) is not { Op: Op.Branch, In.Length: 1 } branch ||
                block.Succs.Count != 2) continue;
            Node condition = branch.In[0];
            if (condition.Dead || condition.In.Length != 2 || condition.In.Any(input => input.Dead)) continue;
            int valid;
            if (condition.Op == Op.CmpLtU && ReferenceEquals(Word(condition.In[0]), Word(index)) &&
                ArrayLengthRead(condition.In[1], array)) valid = 0;
            else if (condition.Op == Op.CmpLeU && ArrayLengthRead(condition.In[0], array) &&
                ReferenceEquals(Word(condition.In[1]), Word(index))) valid = 1;
            else continue;
            Block guarded = block.Succs[valid];
            if (!ReferenceEquals(block, at.Block) && guarded.Preds.Count == 1 &&
                ReferenceEquals(guarded.Preds[0], block) && _cfg.Dominates(guarded, at.Block)) return true;
        }
        return false;
    }

    /// <summary>One whole array element whose byte stride was read from the exact runtime element type.</summary>
    private Place? RuntimeArrayElementPlace(HExpr array, TypeSig elementType, AddressParts address, int size, Node? arrayNode)
    {
        if (!RuntimeSizeType(elementType) || address.Offset != _header + 2 * _ptr) return null;
        var layout = _p.Layouts.SizeOf(elementType);
        if (size >= 0 && (!layout.Known || size != layout.Size)) return null;
        if (address.Index == null)
            return new PLocation(new HElement { Array = array, Index = new HConst(0, _int), Type = elementType }, elementType);
        if (address.Scale != 1 || address.Index is not { Op: Op.Mul, Type: VT.I64, In.Length: 2 } product) return null;

        for (int side = 0; side < 2; side++)
        {
            Node stride = product.In[side], index = product.In[1 - side];
            if (product.Dead || stride.Dead || index.Dead || stride.Type != VT.I64 || index.Type != VT.I64 ||
                RuntimeSizeOf(stride) is not { } sized || sized.Key != elementType.Key) continue;
            Node sizeRead = stride.Op is Op.ZExt or Op.SExt ? stride.In[0] : stride;
            Node? guardedArray = arrayNode;
            if (guardedArray == null && _runtimeArraySizeOwners.TryGetValue(sizeRead, out Node? owner) &&
                _sem.TryGetValue(owner, out Sem? meaning) && meaning is SVal original &&
                (ReferenceEquals(original.Expr, array) || (original.Expr is HLocal or HArg && array is HLocal or HArg && HirCleanup.Same(original.Expr, array))))
                guardedArray = owner;

            bool signed;
            if (index.Op is Op.SExt or Op.ZExt && index.In.Length == 1 && index.In[0].Type == VT.I32)
                signed = index.Op == Op.SExt;
            else if (index.IsConst && IrBuilder.SImm(index) is >= int.MinValue and <= uint.MaxValue)
                signed = IrBuilder.SImm(index) < 0;
            else if (guardedArray != null && ArrayIndexGuard(guardedArray, index, product)) signed = false;
            else continue; // arbitrary 64-bit multiplication may wrap before the address is consumed

            HExpr elementIndex;
            if (_materialize.Contains(product) || _capturedValues.ContainsKey(product))
            {
                // Do not extract an old mutable index from an already-saved byte offset. With a uint32
                // stride and a proven 32-bit index (or an in-bounds nonnegative loop index), this product
                // fits signed/unsigned 64 bits respectively, so its quotient is exact and size is nonzero.
                HExpr numerator = new HConv(signed ? HConvKind.I8 : HConvKind.U8, IntValue(product))
                    { Type = signed ? _long : _ulong };
                HExpr denominator = new HConv(HConvKind.U8,
                    new HTypeExpr(HTypeOp.SizeOf, elementType, null) { Type = _uint }) { Type = _ulong };
                elementIndex = new HBinary(signed ? HBinaryOp.Div : HBinaryOp.DivUn, numerator, denominator)
                    { Type = signed ? _long : _ulong };
            }
            else elementIndex = IntValue(index); // retain the original extension and native capture identity
            return new PLocation(new HElement { Array = array, Index = elementIndex, Type = elementType }, elementType);
        }
        return null;
    }

    private Place? RuntimeArrayReferencePlace(SRef reference, AddressParts address, int size)
    {
        if (address.Offset != 0 || reference.Location is not HElement { Array.Type: SzArraySig array, Index: HConst { Value: int first } } element ||
            first != 0 || reference.Type.Key != array.ElementType.Key) return null;
        return RuntimeArrayElementPlace(element.Array, array.ElementType,
            address with { Offset = _header + 2 * _ptr }, size, null);
    }
}

using Rewind.Analysis.Abi;
using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;
using Rewind.Model;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    // Native CSEL chooses an address, not a copy of either object. Keep that selection as a managed
    // byref to independently established local storage. Its consumers must agree on an exact width;
    // no new local, guessed stack extent, or integer representation of a GC reference is introduced.
    private Sem? FrameAddressSelect(Node select)
    {
        if (_ptr != 8 || select.Type != VT.I64 || select.In.Length != 3 ||
            !IsFrameAddress(select.In[1], out int left) || !IsFrameAddress(select.In[2], out int right)) return null;
        if (CompleteFrameSelect(select, left, right) is { } whole) return whole;
        int width = 0;
        if (_uses.TryGetValue(select, out List<Node>? selectUsers))
            foreach (Node user in selectUsers)
            {
                if (user.Dead) continue;
                if (user.Op is not (Op.Load or Op.Store) || user.In.Length != (user.Op == Op.Load ? 1 : 2) ||
                    !ReferenceEquals(user.In[0], select) || user.Op == Op.Store && ReferenceEquals(user.In[1], select)) return null;
                int bytes = user.Op == Op.Load ? user.Type.Bytes() : user.In[1].Type.Bytes();
                if (bytes <= 0 || width != 0 && bytes != width) return null;
                width = bytes;
            }
        if (width == 0) return null;
        PLocation? Exact(int at)
        {
            if (FrameObjectAt(at) is not int start || FrameConflicts.Contains(start) ||
                !_frameTypes.TryGetValue(start, out TypeSig? owner) || !RuntimeIndependentStorage(owner) ||
                _p.Layouts.SizeOf(owner) is not { Known: true, Size: > 0 } extent ||
                at < start || (long)at + width > (long)start + extent.Size ||
                FramePlace(at, width) is not PLocation location ||
                _p.Layouts.SizeOf(location.Type) is not { Known: true } size || size.Size != width ||
                !Nameable(location.Type) || Open(location.Type)) return null;
            return location;
        }
        if (Exact(left) is not { } a || Exact(right) is not { } b || a.Type.Key != b.Type.Key) return null;
        TypeSig reference = _m.Sigs.ByRef(a.Type);
        return new SVal(new HSelect(Condition(select.In[0]),
            new HAddressOf(a.Location) { Type = reference }, new HAddressOf(b.Location) { Type = reference })
            { Type = reference });
    }

    // Handles CSEL choosing between two typed locations (e.g. a local stack variable and an object field,
    // `cond ? &local1 : &this.music`) whose consumers agree on a single exact access width.
    private Sem? ReferenceAddressSelect(Node select)
    {
        if (_ptr != 8 || select.Type != VT.I64 || select.In.Length != 3) return null;
        if (select.In[1].Dead || select.In[2].Dead) return null;
        int width = 0;
        var seen = new HashSet<Node> { select };
        var work = new Queue<Node>();
        work.Enqueue(select);
        while (work.Count > 0)
        {
            Node cur = work.Dequeue();
            if (!_uses.TryGetValue(cur, out List<Node>? curUsers)) continue;
            foreach (Node user in curUsers)
            {
                if (user.Dead) continue;
                if (user.Op == Op.Phi)
                {
                    if (seen.Add(user)) work.Enqueue(user);
                    continue;
                }
                if (user.Op is not (Op.Load or Op.Store) || user.In.Length != (user.Op == Op.Load ? 1 : 2) ||
                    !ReferenceEquals(user.In[0], cur) || user.Op == Op.Store && ReferenceEquals(user.In[1], cur))
                    return null;
                int bytes = user.Op == Op.Load ? user.Type.Bytes() : user.In[1].Type.Bytes();
                if (bytes <= 0 || width != 0 && bytes != width) return null;
                width = bytes;
            }
        }
        if (width == 0) return null;
        // Only handle mixed frame/non-frame or two SRef addresses here; FrameAddressSelect handles frame/frame.
        if (IsFrameAddress(select.In[1], out _) && IsFrameAddress(select.In[2], out _)) return null;
        HExpr? LocOf(Node n)
        {
            if (IsFrameAddress(n, out int at))
            {
                if (FrameObjectAt(at) is not int start || FrameConflicts.Contains(start) ||
                    !_frameTypes.TryGetValue(start, out TypeSig? owner) || !RuntimeIndependentStorage(owner))
                    return null;
                return FramePlace(at, width > 0 ? width : -1) is PLocation frameLoc && frameLoc.Type != null &&
                    !Open(frameLoc.Type) && Nameable(frameLoc.Type) ? frameLoc.Location : null;
            }
            if (Peek(n) is SRef sref && sref.Type != null && !Open(sref.Type) && Nameable(sref.Type))
                return sref.Location;
            if (n.Op == Op.Add && n.In.Length == 2 && n.In[1].IsConst &&
                Peek(n) is SVal { Expr: HAddressOf addr })
                return addr.Target;
            if (LocationOf(n, null) is { Type: { } locType } loc && !Open(locType) && Nameable(locType))
                return loc;
            return null;
        }
        HExpr? a = LocOf(select.In[1]), b = LocOf(select.In[2]);
        if (a?.Type == null || b?.Type == null || a.Type.Key != b.Type.Key) return null;
        if (width > 0)
        {
            var sz = _p.Layouts.SizeOf(a.Type);
            if (!sz.Known || sz.Size != width) return null;
        }
        TypeSig reference = _m.Sigs.ByRef(a.Type);
        return new SVal(new HSelect(Condition(select.In[0]),
            new HAddressOf(a) { Type = reference }, new HAddressOf(b) { Type = reference })
            { Type = reference });
    }

    // The two original locals can independently establish the entire pointee, even when CSEL is
    // consumed directly as a call receiver rather than by a native load. This creates neither a new
    // object type nor a copy: it selects their real addresses. Escape and call-argument checks remain
    // with their existing consumers; knowing a pointee is not a non-retention proof.
    private Sem? CompleteFrameSelect(Node select, int left, int right)
    {
        PLocation? Whole(int at)
        {
            if (at >= 0 || FrameObjectAt(at) != at || FrameConflicts.Contains(at) ||
                !_frameTypes.TryGetValue(at, out TypeSig? type) || !IsStructType(type) ||
                !RuntimeIndependentStorage(type) || !Nameable(type) || Open(type) ||
                _p.Layouts.SizeOf(type) is not { Known: true, Size: > 0 and <= 4096 } extent ||
                FramePlace(at, extent.Size) is not PLocation location || location.Type.Key != type.Key)
                return null;
            return location;
        }
        if (Whole(left) is not { } a || Whole(right) is not { } b || a.Type.Key != b.Type.Key) return null;
        int size = _p.Layouts.SizeOf(a.Type).Size;
        bool used = false;
        if (_uses.TryGetValue(select, out List<Node>? completeUsers))
            foreach (Node user in completeUsers)
            {
                if (user.Dead) continue;
                used = true;
                if (user.Op is Op.Load or Op.Store && user.In.Length == (user.Op == Op.Load ? 1 : 2) &&
                    ReferenceEquals(user.In[0], select) &&
                    (user.Op != Op.Store || !ReferenceEquals(user.In[1], select)))
                {
                    int width = user.Op == Op.Load ? user.Type.Bytes() : user.In[1].Type.Bytes();
                    if (width > 0 && width <= size) continue;
                    return null;
                }
                if (user.Op is not (Op.Call or Op.TailCall) ||
                    user.Aux is not CallInfo { Intrinsic: null } info || info.Slots.Count != user.In.Length ||
                    info.Slots.Distinct().Count() != info.Slots.Count) return null;
                for (int i = 0; i < user.In.Length; i++)
                    if (ReferenceEquals(user.In[i], select) &&
                        info.Slots[i].Kind is not (ArgSlotKind.IntReg or ArgSlotKind.Stack)) return null;
            }
        if (!used) return null;
        TypeSig reference = _m.Sigs.ByRef(a.Type);
        var pointer = new HSelect(Condition(select.In[0]),
            new HAddressOf(a.Location) { Type = reference }, new HAddressOf(b.Location) { Type = reference })
            { Type = reference };
        return new SRef(new HDeref(pointer) { Type = a.Type }, a.Type);
    }

}

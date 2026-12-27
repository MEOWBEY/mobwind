using Rewind.Analysis.Hir;
using Rewind.Analysis.Ir;

namespace Rewind.Analysis.Recover;

public sealed partial class HirBuilder
{
    /// <summary>
    /// NewSpecific consumes size_t, while a proved codegen wrapper first truncates x1 to uint32.
    /// Do not let the IL emitter's index conversion silently truncate a wider native length, or
    /// guess the native allocator's out-of-range exception path. Only bounded values lower here.
    /// </summary>
    private bool ProvenArrayAllocationLength(Node value, bool low32, int depth = 0)
    {
        if (depth > 8 || value.Type is not (VT.I8 or VT.I16 or VT.I32 or VT.I64)) return false;
        if (value.IsConst) return (low32 ? (uint)value.UImm : value.UImm) <= int.MaxValue;
        if (value.Op == Op.ZExt && value.In.Length == 1)
        {
            Node inner = value.In[0];
            if (inner.Type is VT.I8 or VT.I16) return true;
            return ProvenArrayAllocationLength(inner, low32, depth + 1);
        }
        if (value.Op == Op.Trunc && value.Type == VT.I32 && value.In.Length == 1)
            return ProvenArrayAllocationLength(value.In[0], true, depth + 1);
        if (value.Op == Op.And && value.In.Length == 2)
        {
            Node? mask = value.In[0].IsConst ? value.In[0] : value.In[1].IsConst ? value.In[1] : null;
            if (mask != null && (low32 ? (uint)mask.UImm : mask.UImm) <= int.MaxValue) return true;
        }
        // Re-resolve the original read rather than trusting an Int32-annotated temporary. The read
        // may already have been materialized, but an actual managed array length remains bounded.
        if (value.Op == Op.Load && value.Type == VT.I32 && value.In.Length == 1 &&
            ResolvePlace(value.In[0], 4) is PArrayLength) return true;
        // Inspect direct call producers before Eval(value) materializes them as an HLocal snapshot.
        if (TryMatchKnownNonNegativeCall(value)) return true;
        return Eval(value) is SVal { Expr: var expr } && IsKnownNonNegativeLength(expr);
    }

    private bool TryMatchKnownNonNegativeCall(Node value)
    {
        Node cur = value;
        for (int i = 0; i < 4; i++)
        {
            if (cur.Op is Op.ZExt or Op.Trunc && cur.In.Length == 1) { cur = cur.In[0]; continue; }
            if (cur.Op == Op.Proj && cur.In.Length >= 1 && cur.In[0].Op == Op.Call) { cur = cur.In[0]; break; }
            break;
        }
        if (cur is not { Op: Op.Call, Aux: CallInfo { Indirect: false, Intrinsic: null, Target: var target } })
            return false;
        CallTarget resolved = _p.Resolve(target);
        if (resolved.Methods.Count != 1 || resolved.Insts.Count != 0) return false;
        var method = resolved.Methods[0];
        if (ReferenceEquals(method, _method)) return false;
        return InterproceduralFacts.IsKnownNonNegativeMethod(method) ||
               _p.Facts.IsProvenNonNegativeInt32(method);
    }

    private bool IsKnownNonNegativeLength(HExpr expr)
    {
        if (InterproceduralFacts.IsKnownNonNegativeBclOrUnity(expr)) return true;
        // Delegate user-defined getters/helpers to the bounded, cycle-safe interprocedural analyzer.
        if (expr is HCall { Method: var method } && !ReferenceEquals(method, _method) &&
            _p.Facts.IsProvenNonNegativeInt32(method))
            return true;
        return false;
    }
}

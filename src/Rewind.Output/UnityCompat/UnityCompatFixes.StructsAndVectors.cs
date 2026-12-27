using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

internal static partial class UnityCompatFixes
{
    private static int RewriteProfilerMarkers(AstNode tree)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 2 < stmts.Count; i++)
            {
                // Also match the 2-line form where `pm` was declared earlier:
                //   IntPtr ptr = ProfilerUnsafeUtility.CreateMarker("Name", ...);
                //   pm.m_Ptr = ptr;
                if (stmts[i] is VariableDeclarationStatement { Variables.Count: 1 } pDecl2 &&
                    pDecl2.Variables.First().Initializer is InvocationExpression
                    {
                        Target: MemberReferenceExpression { MemberName: "CreateMarker" } cm2,
                        Arguments: var cmArgs2,
                    } && cmArgs2.Count >= 1 && cm2.Target.ToString().EndsWith("ProfilerUnsafeUtility", StringComparison.Ordinal) &&
                    stmts[i + 1] is ExpressionStatement
                    {
                        Expression: AssignmentExpression
                        {
                            Operator: AssignmentOperatorType.Assign,
                            Left: MemberReferenceExpression { MemberName: "m_Ptr", Target: var pmTgt2 },
                            Right: IdentifierExpression ptrRef2,
                        }
                    } && ptrRef2.Identifier == pDecl2.Variables.First().Name &&
                    IsSystemType(pmTgt2.GetResolveResult()?.Type, "Unity.Profiling.ProfilerMarker"))
                {
                    var pmTypeNode = new MemberType
                    {
                        Target = new MemberType
                        {
                            Target = new SimpleType("global"),
                            IsDoubleColon = true,
                            MemberName = "Unity",
                        },
                        MemberName = "Profiling",
                    };
                    var markerType = new MemberType { Target = pmTypeNode, MemberName = "ProfilerMarker" };
                    stmts[i + 1].ReplaceWith(new ExpressionStatement(new AssignmentExpression(
                        pmTgt2.Clone(),
                        new ObjectCreateExpression(markerType, cmArgs2.First().Clone()))));
                    stmts[i].Remove();
                    count++;
                    stmts = block.Statements.ToList();
                    i = Math.Max(-1, i - 1);
                    continue;
                }
                if (stmts[i] is not VariableDeclarationStatement { Variables.Count: 1 } pmDecl ||
                    pmDecl.Variables.First().Initializer is not DefaultValueExpression ||
                    !IsSystemType(pmDecl.Type.GetResolveResult()?.Type, "Unity.Profiling.ProfilerMarker"))
                    continue;
                string pmName = pmDecl.Variables.First().Name;
                if (stmts[i + 1] is not VariableDeclarationStatement { Variables.Count: 1 } ptrDecl ||
                    ptrDecl.Variables.First().Initializer is not InvocationExpression
                    {
                        Target: MemberReferenceExpression { MemberName: "CreateMarker" } cm,
                        Arguments: var cmArgs,
                    } || cmArgs.Count < 1 || !cm.Target.ToString().EndsWith("ProfilerUnsafeUtility", StringComparison.Ordinal))
                    continue;
                string ptrName = ptrDecl.Variables.First().Name;
                if (stmts[i + 2] is not ExpressionStatement
                    {
                        Expression: AssignmentExpression
                        {
                            Operator: AssignmentOperatorType.Assign,
                            Left: MemberReferenceExpression { MemberName: "m_Ptr", Target: IdentifierExpression pmRef },
                            Right: IdentifierExpression ptrRef,
                        }
                    } || pmRef.Identifier != pmName || ptrRef.Identifier != ptrName)
                    continue;
                pmDecl.Variables.First().Initializer = new ObjectCreateExpression(
                    pmDecl.Type.Clone(),
                    cmArgs.First().Clone());
                stmts[i + 1].Remove();
                stmts[i + 2].Remove();
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }
        return count;
    }

    /// <summary>
    /// Folds PrimeTween <c>Sequence</c> internal <c>root</c> copies:
    /// <c>id = seq.id; tween = seq.root.tween; ... dst.root.id = id; dst.root.tween = tween;</c> -&gt; <c>dst = seq;</c>.
    /// </summary>
    private static int RewriteSequenceCopies(AstNode tree)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 1 < stmts.Count; i++)
            {
                // Direct 2-line form (either order):
                //   dst.root.tween = seq.root.tween; dst.root.id = seq.id; -> dst = seq;
                if (stmts[i] is ExpressionStatement { Expression: AssignmentExpression da0 } &&
                    stmts[i + 1] is ExpressionStatement { Expression: AssignmentExpression da1 } &&
                    TryMatchDirectSeqFieldAssign(da0, out Expression? d0, out Expression? s0, out string f0) &&
                    TryMatchDirectSeqFieldAssign(da1, out Expression? d1, out Expression? s1, out string f1) &&
                    f0 != f1 && d0!.ToString() == d1!.ToString() && s0!.ToString() == s1!.ToString() &&
                    IsSystemType(d0.GetResolveResult()?.Type, "PrimeTween.Sequence") &&
                    IsSystemType(s0.GetResolveResult()?.Type, "PrimeTween.Sequence"))
                {
                    stmts[i].ReplaceWith(new ExpressionStatement(new AssignmentExpression(d0.Clone(), s0.Clone())));
                    stmts[i + 1].Remove();
                    count++;
                    stmts = block.Statements.ToList();
                    i = Math.Max(-1, i - 1);
                    continue;
                }
                if (i + 3 >= stmts.Count) continue;
                if (!TryMatchAssignToMember(stmts[i], "id", out string idVar, out Expression? seqTarget, out _) ||
                    !IsSystemType(seqTarget?.GetResolveResult()?.Type, "PrimeTween.Sequence"))
                    continue;
                if (!TryMatchAssignToMember(stmts[i + 1], "tween", out string twVar, out Expression? twTarget, out _) ||
                    twTarget is not MemberReferenceExpression { MemberName: "root", Target: var twRoot } ||
                    twRoot.ToString() != seqTarget!.ToString())
                    continue;
                // Find matching `dst.root.id = idVar; dst.root.tween = twVar;` in next 12 statements.
                for (int k = i + 2; k + 1 < stmts.Count && k <= i + 12; k++)
                {
                    if (stmts[k] is ExpressionStatement
                        {
                            Expression: AssignmentExpression
                            {
                                Left: MemberReferenceExpression { MemberName: "id", Target: MemberReferenceExpression { MemberName: "root", Target: var dstT } },
                                Right: IdentifierExpression idRhs,
                            }
                        } && idRhs.Identifier == idVar &&
                        stmts[k + 1] is ExpressionStatement
                        {
                            Expression: AssignmentExpression
                            {
                                Left: MemberReferenceExpression { MemberName: "tween", Target: MemberReferenceExpression { MemberName: "root", Target: var dstT2 } },
                                Right: IdentifierExpression twRhs,
                            }
                        } && twRhs.Identifier == twVar &&
                        dstT.ToString() == dstT2.ToString() &&
                        IsSystemType(dstT.GetResolveResult()?.Type, "PrimeTween.Sequence"))
                    {
                        stmts[k].ReplaceWith(new ExpressionStatement(new AssignmentExpression(dstT.Clone(), seqTarget.Clone())));
                        stmts[k + 1].Remove();
                        count++;
                        break;
                    }
                }
            }
        }
        return count;
    }

    private static bool TryMatchDirectSeqFieldAssign(AssignmentExpression ae, out Expression? dst, out Expression? src, out string field)
    {
        dst = null; src = null; field = "";
        if (ae.Operator != AssignmentOperatorType.Assign) return false;
        if (ae.Left is MemberReferenceExpression { MemberName: "tween", Target: MemberReferenceExpression { MemberName: "root", Target: var dt } } &&
            ae.Right is MemberReferenceExpression { MemberName: "tween", Target: MemberReferenceExpression { MemberName: "root", Target: var st } })
        {
            dst = dt; src = st; field = "tween"; return true;
        }
        if (ae.Left is MemberReferenceExpression { MemberName: "id", Target: MemberReferenceExpression { MemberName: "root", Target: var dt2 } } &&
            ae.Right is MemberReferenceExpression { MemberName: "id", Target: var st2 })
        {
            dst = dt2; src = st2; field = "id"; return true;
        }
        return false;
    }

    private static int RewriteEasingCopies(AstNode tree)
    {
        int count = 0;
        var easingFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "ease", "curve", "parametricEase", "parametricEaseStrength", "parametricEasePeriod",
        };
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (!TryReadEasingField(stmts[i], easingFields, out string mf0, out string v0Name, out Expression? src0Target) ||
                    !IsSystemType(src0Target?.GetResolveResult()?.Type, "PrimeTween.Easing"))
                    continue;
                string srcName = src0Target!.ToString();
                // Collect reads of `srcName.<easingField>` (allowing up to 4 intervening pack statements such as `num46 = ...; num47 = ...;`).
                int endReads = i;
                int skipped = 0;
                var readFields = new Dictionary<string, string>(StringComparer.Ordinal);
                while (endReads < stmts.Count && readFields.Count < 5 && endReads < i + 10)
                {
                    if (TryReadEasingField(stmts[endReads], easingFields, out string mf, out string vrName, out Expression? srTarget) &&
                        srTarget!.ToString() == srcName)
                    {
                        readFields[mf] = vrName;
                        endReads++;
                        continue;
                    }
                    if (skipped < 4 && (stmts[endReads] is VariableDeclarationStatement ||
                        stmts[endReads] is ExpressionStatement { Expression: AssignmentExpression { Left: IdentifierExpression } }))
                    {
                        skipped++;
                        endReads++;
                        continue;
                    }
                    break;
                }
                if (readFields.Count != 5) continue;

                // Scan forward up to 14 stmts for the first write `dst.ease = ...;` where `dst` is `PrimeTween.Easing`.
                int writeIdx = -1;
                string dstName = "";
                Expression? dstTarget = null;
                for (int k = endReads; k < stmts.Count && k <= endReads + 14; k++)
                {
                    if (stmts[k] is ExpressionStatement
                        {
                            Expression: AssignmentExpression
                            {
                                Operator: AssignmentOperatorType.Assign,
                                Left: MemberReferenceExpression { MemberName: "ease" } dw,
                            }
                        } && IsSystemType(dw.Target.GetResolveResult()?.Type, "PrimeTween.Easing"))
                    {
                        writeIdx = k;
                        dstName = dw.Target.ToString();
                        dstTarget = dw.Target;
                        break;
                    }
                    // Bail if `srcName` is mutated in between.
                    if (stmts[k].DescendantsAndSelf.OfType<AssignmentExpression>().Any(ae => ae.Left.ToString() == srcName))
                        break;
                }
                if (writeIdx < 0 || dstTarget == null) continue;

                // Collect the matching writes to `dstName.{ease,curve,parametricEase,parametricEaseStrength,parametricEasePeriod}`
                var writeIndices = new List<int>();
                var writtenFields = new HashSet<string>(StringComparer.Ordinal);
                int endScan = Math.Min(stmts.Count, writeIdx + 10);
                for (int k = writeIdx; k < endScan; k++)
                {
                    if (stmts[k] is ExpressionStatement
                        {
                            Expression: AssignmentExpression
                            {
                                Operator: AssignmentOperatorType.Assign,
                                Left: MemberReferenceExpression { MemberName: var wf } dLeft,
                            }
                        } && easingFields.Contains(wf) && dLeft.Target.ToString() == dstName)
                    {
                        writeIndices.Add(k);
                        writtenFields.Add(wf);
                    }
                }
                if (writtenFields.Count != 5) continue;
                // Safety proof: verify that the 5 writes actually flow from our 5 read-locals (directly or via intervening pack locals).
                // Start at `i` (not `endReads`) so intervening pack assignments like `num32 = ...; num33 = ...;` between reads are tracked!
                var taintedLocals = new HashSet<string>(readFields.Values, StringComparer.Ordinal);
                for (int k = i; k < writeIdx + 10 && k < stmts.Count; k++)
                {
                    if (stmts[k] is VariableDeclarationStatement { Variables.Count: 1 } tv &&
                        tv.Variables.First().Initializer is { } tvInit &&
                        tvInit.DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => taintedLocals.Contains(id.Identifier)))
                        taintedLocals.Add(tv.Variables.First().Name);
                    else if (stmts[k] is ExpressionStatement { Expression: AssignmentExpression { Left: IdentifierExpression lid } ta } &&
                             ta.Right.DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => taintedLocals.Contains(id.Identifier)))
                        taintedLocals.Add(lid.Identifier);
                }
                bool allWritesFromSrc = writeIndices.All(wi =>
                    stmts[wi] is ExpressionStatement { Expression: AssignmentExpression wa } &&
                    wa.Right.DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => taintedLocals.Contains(id.Identifier)));
                if (!allWritesFromSrc) continue;

                // Replace the last write with `dst = src;` and remove the earlier 4 writes.
                int lastWrite = writeIndices[^1];
                stmts[lastWrite].ReplaceWith(new ExpressionStatement(new AssignmentExpression(dstTarget.Clone(), src0Target.Clone())));
                for (int w = 0; w + 1 < writeIndices.Count; w++)
                    stmts[writeIndices[w]].Remove();
                // Remove the 5 read-locals and any transitive dead pack-copy locals between endReads and lastWrite
                // (e.g. `long num20 = (byte)ease2; long num23 = num20;`).
                var readLocalSet = new HashSet<string>(readFields.Values, StringComparer.Ordinal);
                var writeIndexSet = new HashSet<int>(writeIndices);
                var candidatePackStmts = new List<(Statement Stmt, string DefName)>();
                var packVarNames = new HashSet<string>(readLocalSet, StringComparer.Ordinal);
                bool added;
                do
                {
                    added = false;
                    for (int k = i; k < lastWrite; k++)
                    {
                        if (writeIndexSet.Contains(k)) continue;
                        Statement sk = stmts[k];
                        if (candidatePackStmts.Any(p => p.Stmt == sk)) continue;
                        if (TryReadEasingField(sk, easingFields, out _, out _, out Expression? chkTgt) && chkTgt?.ToString() == srcName) continue;
                        string? defName = null;
                        Expression? rhs = null;
                        if (sk is VariableDeclarationStatement { Variables.Count: 1 } pvd && pvd.Variables.First().Initializer is { } pInit)
                        {
                            defName = pvd.Variables.First().Name;
                            rhs = pInit;
                        }
                        else if (sk is ExpressionStatement { Expression: AssignmentExpression { Left: IdentifierExpression pid } pae })
                        {
                            defName = pid.Identifier;
                            rhs = pae.Right;
                        }
                        if (defName == null || rhs == null) continue;
                        // Pure pack/copy expression referencing at least one tainted local and no calls with side effects.
                        var rhsIds = rhs.DescendantsAndSelf.OfType<IdentifierExpression>().Select(id => id.Identifier).ToList();
                        if (rhsIds.Any(id => packVarNames.Contains(id)) &&
                            !rhs.DescendantsAndSelf.OfType<InvocationExpression>().Any(inv =>
                                inv.Target is not MemberReferenceExpression { MemberName: "SingleToInt32Bits" or "Int32BitsToSingle" }))
                        {
                            candidatePackStmts.Add((sk, defName));
                            if (packVarNames.Add(defName)) added = true;
                        }
                    }
                } while (added);

                // Keep only pack statements whose defined local is never read outside the removable set.
                var removeSet = new HashSet<Statement>(candidatePackStmts.Select(p => p.Stmt));
                for (int j = i; j < endReads; j++) removeSet.Add(stmts[j]);
                var liveStmts = block.Statements.ToList();
                var usedOutside = new HashSet<string>(StringComparer.Ordinal);
                foreach (Statement ls in liveStmts)
                {
                    if (removeSet.Contains(ls)) continue;
                    foreach (IdentifierExpression id in ls.DescendantsAndSelf.OfType<IdentifierExpression>())
                        usedOutside.Add(id.Identifier);
                }
                // Drop any candidate whose variable escapes outside `removeSet`.
                bool pruned;
                do
                {
                    pruned = false;
                    for (int c = candidatePackStmts.Count - 1; c >= 0; c--)
                    {
                        if (usedOutside.Contains(candidatePackStmts[c].DefName))
                        {
                            Statement kept = candidatePackStmts[c].Stmt;
                            removeSet.Remove(kept);
                            foreach (IdentifierExpression id in kept.DescendantsAndSelf.OfType<IdentifierExpression>())
                                usedOutside.Add(id.Identifier);
                            candidatePackStmts.RemoveAt(c);
                            pruned = true;
                        }
                    }
                } while (pruned);

                if (readFields.Values.All(name => !usedOutside.Contains(name)))
                {
                    for (int j = i; j < endReads; j++)
                        stmts[j].Remove();
                    foreach (var (ps, _) in candidatePackStmts)
                        ps.Remove();
                }
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }
        return count;
    }

    /// <summary>
    /// Folds IL2CPP's expanded zeroing of <c>UnityEngine.RaycastHit</c> private fields
    /// (<c>m_Point</c>, <c>m_Normal</c>, <c>m_FaceID</c>, <c>m_Distance</c>, <c>m_UV</c>, <c>m_Collider</c>)
    /// back into <c>hit = default;</c>.
    /// </summary>
    private static int RewriteRaycastHitZeros(AstNode tree)
    {
        int count = 0;
        var hitFields = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_Point", "m_Normal", "m_FaceID", "m_Distance", "m_UV", "m_Collider",
        };
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (!TryMatchRaycastHitFieldZero(stmts[i], hitFields, out string hitName, out Expression? hitTarget, out string f0))
                    continue;
                int end = i + 1;
                var seen = new HashSet<string>(StringComparer.Ordinal) { f0 };
                while (end < stmts.Count &&
                       TryMatchRaycastHitFieldZero(stmts[end], hitFields, out string hn, out _, out string fn) &&
                       hn == hitName)
                {
                    seen.Add(fn);
                    end++;
                }
                if (seen.Count < 4 || hitTarget == null) continue;
                stmts[i].ReplaceWith(new ExpressionStatement(
                    new AssignmentExpression(hitTarget.Clone(), new DefaultValueExpression(BuildGlobalType("UnityEngine", "RaycastHit")))));
                for (int j = i + 1; j < end; j++)
                    stmts[j].Remove();
                count++;
                stmts = block.Statements.ToList();
            }
        }
        return count;
    }

    private static bool TryMatchRaycastHitFieldZero(
        Statement stmt, HashSet<string> hitFields, out string targetName, out Expression? target, out string fieldName)
    {
        targetName = "";
        target = null;
        fieldName = "";
        if (stmt is not ExpressionStatement
            {
                Expression: AssignmentExpression
                {
                    Operator: AssignmentOperatorType.Assign,
                    Left: MemberReferenceExpression { MemberName: var f } lhs,
                    Right: var rhs,
                }
            } || !hitFields.Contains(f))
            return false;
        if (!IsSystemType(lhs.Target.GetResolveResult()?.Type, "UnityEngine.RaycastHit"))
            return false;
        bool isZero = rhs is DefaultValueExpression ||
                      rhs is PrimitiveExpression { Value: 0 or 0f or 0u or 0d };
        if (!isZero) return false;
        targetName = lhs.Target.ToString();
        target = lhs.Target;
        fieldName = f;
        return true;
    }

    /// <summary>
    /// Rewrites internal <c>Quaternion.Internal_FromEulerRad(in ...)</c> (<c>CS0117</c>)
    /// to <c>global::UnityEngine.Quaternion.Euler((vec) * global::UnityEngine.Mathf.Rad2Deg)</c>.
    /// </summary>
    private static int RewriteQuaternionEulerRad(AstNode tree)
    {
        int count = 0;
        foreach (InvocationExpression call in tree.Descendants.OfType<InvocationExpression>().ToList())
        {
            if (call.Arguments.Count != 1) continue;
            if (call.Target is not MemberReferenceExpression { MemberName: "Internal_FromEulerRad" } mre) continue;
            if (!IsSystemType(mre.Target.GetResolveResult()?.Type, "UnityEngine.Quaternion") &&
                mre.Target.ToString() is not ("Quaternion" or "UnityEngine.Quaternion" or "global::UnityEngine.Quaternion"))
                continue;
            Expression arg = call.Arguments.First();
            if (arg is DirectionExpression { FieldDirection: FieldDirection.In } dir)
                arg = dir.Expression;
            // Unwrap ILSpyHelper_AsRefReadOnly(expr)
            if (arg is InvocationExpression
                {
                    Target: IdentifierExpression { Identifier: "ILSpyHelper_AsRefReadOnly" },
                    Arguments.Count: 1,
                } wrap)
                arg = wrap.Arguments.First();
            var degExpr = new BinaryOperatorExpression(
                new ParenthesizedExpression(arg.Clone()),
                BinaryOperatorType.Multiply,
                new MemberReferenceExpression(new TypeReferenceExpression(BuildGlobalType("UnityEngine", "Mathf")), "Rad2Deg"));
            call.ReplaceWith(new InvocationExpression(
                new MemberReferenceExpression(new TypeReferenceExpression(BuildGlobalType("UnityEngine", "Quaternion")), "Euler"),
                degExpr));
            count++;
        }
        return count;
    }

    /// <summary>
    /// Folds ILSpy's 5-statement IL2CPP <c>System.Decimal</c> field-by-field copy
    /// (<c>flags</c>, <c>hi</c>, <c>lo</c>, <c>mid</c>, <c>ulomidLE</c> from <c>Low64</c>)
    /// back into a direct <c>dst = src;</c> assignment.
    /// </summary>
    private static int RewriteDecimalCopies(AstNode tree)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 4 < stmts.Count; i++)
            {
                if (stmts[i] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "flags" } dst0, Right: MemberReferenceExpression { MemberName: "flags" } src0 } })
                    continue;
                if (stmts[i + 1] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "hi" } dst1, Right: MemberReferenceExpression { MemberName: "hi" } src1 } })
                    continue;
                if (stmts[i + 2] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "lo" } dst2, Right: CastExpression { Expression: MemberReferenceExpression { MemberName: "Low64" } src2 } } })
                    continue;
                if (stmts[i + 3] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "mid" } dst3 } })
                    continue;
                if (stmts[i + 4] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "ulomidLE" } dst4, Right: MemberReferenceExpression { MemberName: "Low64" } src4 } })
                    continue;

                string dst = dst0.Target.ToString();
                string src = src0.Target.ToString();
                if (dst1.Target.ToString() != dst || dst2.Target.ToString() != dst ||
                    dst3.Target.ToString() != dst || dst4.Target.ToString() != dst)
                    continue;
                if (src1.Target.ToString() != src || src2.Target.ToString() != src ||
                    src4.Target.ToString() != src)
                    continue;

                stmts[i].ReplaceWith(new ExpressionStatement(
                    new AssignmentExpression(dst0.Target.Clone(), src0.Target.Clone())));
                for (int j = 1; j <= 4; j++)
                    stmts[i + j].Remove();
                count++;
                stmts = block.Statements.ToList();
            }
            // 3-line variant: dst.flags = src.flags; dst.hi = src.hi; dst.ulomidLE = (uint)src.lo | ((ulong)(uint)src.mid << 32) | src.Low64;
            for (int i = 0; i + 2 < stmts.Count; i++)
            {
                if (stmts[i] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "flags" } d0, Right: MemberReferenceExpression { MemberName: "flags" } s0 } })
                    continue;
                if (stmts[i + 1] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "hi" } d1, Right: MemberReferenceExpression { MemberName: "hi" } s1 } })
                    continue;
                if (stmts[i + 2] is not ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "ulomidLE" } d2, Right: var rhs2 } })
                    continue;
                string d = d0.Target.ToString();
                string s = s0.Target.ToString();
                if (d1.Target.ToString() != d || d2.Target.ToString() != d) continue;
                if (s1.Target.ToString() != s) continue;
                if (!rhs2.ToString().Contains($"{s}.Low64", StringComparison.Ordinal)) continue;
                stmts[i].ReplaceWith(new ExpressionStatement(
                    new AssignmentExpression(d0.Target.Clone(), s0.Target.Clone())));
                stmts[i + 1].Remove();
                stmts[i + 2].Remove();
                count++;
                stmts = block.Statements.ToList();
            }
            // Hoisted-local variant (allowing intervening statements that do not touch `src` or the locals):
            //   int flags = src.flags; int hi = src.hi; ulong low = src.Low64;
            //   ...
            //   dst.flags = flags; dst.hi = hi; dst.lo = (int)low; dst.mid = (int)(low >> 32); dst.ulomidLE = low;
            for (int i = 0; i + 7 < stmts.Count; i++)
            {
                if (stmts[i] is not VariableDeclarationStatement { Variables.Count: 1 } vf ||
                    vf.Variables.First().Initializer is not MemberReferenceExpression { MemberName: "flags" } sf)
                    continue;
                if (stmts[i + 1] is not VariableDeclarationStatement { Variables.Count: 1 } vh ||
                    vh.Variables.First().Initializer is not MemberReferenceExpression { MemberName: "hi" } sh)
                    continue;
                if (stmts[i + 2] is not VariableDeclarationStatement { Variables.Count: 1 } vl ||
                    vl.Variables.First().Initializer is not MemberReferenceExpression { MemberName: "Low64" } sl)
                    continue;
                string src = sf.Target.ToString();
                if (sh.Target.ToString() != src || sl.Target.ToString() != src) continue;
                string fName = vf.Variables.First().Name;
                string hName = vh.Variables.First().Name;
                string lName = vl.Variables.First().Name;

                int dstStart = -1;
                MemberReferenceExpression? dfMatch = null;
                for (int k = i + 3; k + 4 < stmts.Count && k <= i + 30; k++)
                {
                    if (stmts[k] is ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "flags" } df, Right: IdentifierExpression rf } } &&
                        rf.Identifier == fName &&
                        stmts[k + 1] is ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "hi" } dh, Right: IdentifierExpression rh } } &&
                        rh.Identifier == hName &&
                        stmts[k + 2] is ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "lo" } dlo } } &&
                        stmts[k + 3] is ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "mid" } dmid } } &&
                        stmts[k + 4] is ExpressionStatement { Expression: AssignmentExpression { Left: MemberReferenceExpression { MemberName: "ulomidLE" } dulo, Right: IdentifierExpression rl } } &&
                        rl.Identifier == lName)
                    {
                        string dst = df.Target.ToString();
                        if (dh.Target.ToString() == dst && dlo.Target.ToString() == dst &&
                            dmid.Target.ToString() == dst && dulo.Target.ToString() == dst)
                        {
                            dstStart = k;
                            dfMatch = df;
                            break;
                        }
                    }
                    // Bail if `src` is mutated between capture and write.
                    if (stmts[k].DescendantsAndSelf.OfType<AssignmentExpression>().Any(ae => ae.Left.ToString() == src))
                        break;
                }
                if (dstStart < 0 || dfMatch == null) continue;

                // Replace the 5-statement destination write with `dst = src;`.
                stmts[dstStart].ReplaceWith(new ExpressionStatement(new AssignmentExpression(dfMatch.Target.Clone(), sf.Target.Clone())));
                for (int j = dstStart + 1; j <= dstStart + 4; j++)
                    stmts[j].Remove();
                // Remove the 3 hoisted local declarations only if unused in the rest of the block.
                var remainingIds = new HashSet<string>(StringComparer.Ordinal);
                for (int j = 0; j < stmts.Count; j++)
                {
                    if (j >= i && j <= i + 2) continue;
                    if (j >= dstStart && j <= dstStart + 4) continue;
                    foreach (IdentifierExpression id in stmts[j].DescendantsAndSelf.OfType<IdentifierExpression>())
                        remainingIds.Add(id.Identifier);
                }
                if (!remainingIds.Contains(fName) && !remainingIds.Contains(hName) && !remainingIds.Contains(lName))
                {
                    stmts[i].Remove();
                    stmts[i + 1].Remove();
                    stmts[i + 2].Remove();
                }
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }
        // Object-initializer variant: new decimal { flags = x.flags, hi = x.hi, lo = (int)x.Low64, mid = (int)(x.Low64 >> 32), ulomidLE = x.Low64 } -> x
        foreach (ObjectCreateExpression oce in tree.Descendants.OfType<ObjectCreateExpression>().ToList())
        {
            if (oce.Initializer == null || oce.Initializer.Elements.Count != 5) continue;
            var elems = oce.Initializer.Elements.OfType<NamedExpression>().ToList();
            if (elems.Count != 5) continue;
            if (elems[0].Name == "flags" && elems[0].Expression is MemberReferenceExpression { MemberName: "flags" } sf &&
                elems[1].Name == "hi" && elems[1].Expression is MemberReferenceExpression { MemberName: "hi" } sh &&
                elems[2].Name == "lo" && elems[3].Name == "mid" &&
                elems[4].Name == "ulomidLE" && elems[4].Expression is MemberReferenceExpression { MemberName: "Low64" } sl)
            {
                string s = sf.Target.ToString();
                if (sh.Target.ToString() == s && sl.Target.ToString() == s)
                {
                    oce.ReplaceWith(sf.Target.Clone());
                    count++;
                }
            }
        }
        return count;
    }

    /// <summary>
    /// Rewrites <c>catch (object ex)</c> to <c>catch (global::System.Exception ex)</c>
    /// (IL2CPP allows catching <c>System.Object</c>, C# requires <c>System.Exception</c>).

    private static int RewriteReadonlyVectorCoordRefs(AstNode tree)
    {
        int count = 0;
        var vecProps = new HashSet<string>(StringComparer.Ordinal)
        {
            "up", "down", "left", "right", "forward", "back", "one", "zero",
        };
        foreach (MethodDeclaration md in tree.Descendants.OfType<MethodDeclaration>().ToList())
        {
            if (md.Body == null) continue;
            // Find `ref T x = ref __Rewind.Unset<T>.Value;` locals whose ref-assignments include Vector3.<prop>.<coord>.
            var refDecls = md.Body.Descendants.OfType<VariableDeclarationStatement>()
                .Where(v => v.Type is ComposedType { HasRefSpecifier: true } && v.Variables.Count == 1)
                .ToList();
            foreach (VariableDeclarationStatement vds in refDecls)
            {
                string name = vds.Variables.First().Name;
                var assigns = md.Body.Descendants.OfType<AssignmentExpression>()
                    .Where(ae => ae.Left is IdentifierExpression id && id.Identifier == name)
                    .ToList();
                bool hasReadonlyRef = assigns.Any(ae =>
                {
                    if (ae.Right is not DirectionExpression { Expression: MemberReferenceExpression mre }) return false;
                    // Case 1: ref Vector3.<prop>.<coord> (CS1612)
                    if (mre.MemberName is "x" or "y" or "z" &&
                        mre.Target is MemberReferenceExpression { MemberName: var vp } &&
                        vecProps.Contains(vp))
                        return true;
                    // Case 2: ref <readonly struct field>.<member> (CS1650)
                    if (mre.Target?.GetResolveResult() is MemberResolveResult { Member: IField { IsReadOnly: true } })
                        return true;
                    return false;
                });
                if (!hasReadonlyRef) continue;
                // Safety: only demote when every assignment to `name` is a `ref` reassignment (no write-through).
                if (!assigns.All(ae => ae.Right is DirectionExpression { FieldDirection: FieldDirection.Ref })) continue;
                // Also ensure `name` is never passed as `ref`/`out` to a call.
                bool passedByRef = md.Body.Descendants.OfType<DirectionExpression>()
                    .Any(d => d.FieldDirection is FieldDirection.Ref or FieldDirection.Out &&
                              d.Expression is IdentifierExpression id && id.Identifier == name);
                if (passedByRef) continue;
                // Demote `ref float x = ref __Rewind.Unset<float>.Value;` -> `float x = default;`
                if (vds.Type is ComposedType ct) ct.HasRefSpecifier = false;
                vds.Variables.First().Initializer = new DefaultValueExpression(vds.Type.Clone());
                foreach (AssignmentExpression ae in assigns)
                {
                    if (ae.Right is DirectionExpression dir)
                        ae.Right = dir.Expression.Clone();
                }
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Reconstructs <c>target = new StructType(args...);</c> when IL2CPP expanded a <c>readonly struct</c>
    /// constructor into consecutive field/property writes (<c>CS0191</c>/<c>CS0200</c>, e.g.
    /// <c>array[0].Kind = ...; array[0].X = ...; array[0].Y = ...; array[0].Width = ...;</c>).
    /// </summary>
    private static int RewriteReadonlyStructCtors(AstNode tree)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i] is not ExpressionStatement
                    {
                        Expression: AssignmentExpression
                        {
                            Operator: AssignmentOperatorType.Assign,
                            Left: MemberReferenceExpression { MemberName: var firstMember } firstLhs,
                            Right: var firstRhs,
                        }
                    })
                    continue;
                IType? structType = firstLhs.Target?.GetResolveResult()?.Type;
                if (structType is not { IsReferenceType: false } || structType.Kind != TypeKind.Struct) continue;
                ITypeDefinition? def = structType.GetDefinition();
                if (def == null) continue;
                // Only rewrite when at least one member is read-only (InitOnly field or getter-only property).
                bool isReadonlyMember = def.Properties.Any(p => p.Name == firstMember && p.CanGet && !p.CanSet) ||
                                        def.Fields.Any(f => f.Name == firstMember && f.IsReadOnly);
                if (!isReadonlyMember && !def.IsReadOnly) continue;

                // Collect matching writes to the same `target` (allowing pure __Rewind marker lines in between).
                string targetKey = firstLhs.Target!.ToString();
                var writes = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase)
                {
                    [firstMember] = firstRhs,
                };
                var writeStmts = new List<Statement> { stmts[i] };
                int j = i + 1;
                while (j < stmts.Count)
                {
                    Statement sj = stmts[j];
                    if (sj is ExpressionStatement
                        {
                            Expression: AssignmentExpression
                            {
                                Operator: AssignmentOperatorType.Assign,
                                Left: MemberReferenceExpression { MemberName: var mName } lhs,
                                Right: var rhs,
                            }
                        } && lhs.Target?.ToString() == targetKey)
                    {
                        // Bail if RHS references target itself.
                        if (rhs.DescendantsAndSelf.OfType<AstNode>().Any(n => n.ToString() == targetKey))
                            break;
                        writes[mName] = rhs;
                        writeStmts.Add(sj);
                        j++;
                        continue;
                    }
                    if (sj is ExpressionStatement { Expression: InvocationExpression { Target: MemberReferenceExpression { Target: IdentifierExpression { Identifier: "__Rewind" } } } })
                    {
                        j++;
                        continue;
                    }
                    break;
                }
                if (writes.Count < 2) continue;

                // Pick a public/internal constructor whose parameters match all written member names (case-insensitive)
                // and any omitted parameter is optional.
                IMethod? bestCtor = null;
                foreach (IMethod ctor in def.GetConstructors())
                {
                    if (ctor.Accessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                        continue;
                    if (ctor.Parameters.Count < writes.Count) continue;
                    bool allWrittenMatched = writes.Keys.All(wk =>
                        ctor.Parameters.Any(p => string.Equals(p.Name, wk, StringComparison.OrdinalIgnoreCase)));
                    bool allRequiredMatched = ctor.Parameters.All(p =>
                        p.IsOptional || writes.ContainsKey(p.Name));
                    if (!allWrittenMatched || !allRequiredMatched) continue;
                    if (bestCtor == null || ctor.Parameters.Count < bestCtor.Parameters.Count)
                        bestCtor = ctor;
                }
                if (bestCtor == null) continue;

                var args = new List<Expression>();
                foreach (IParameter p in bestCtor.Parameters)
                {
                    if (writes.TryGetValue(p.Name, out Expression? val))
                        args.Add(val.Clone());
                    else if (p.IsOptional)
                    {
                        if (p.HasConstantValueInSignature)
                        {
                            object? cv = p.GetConstantValue();
                            args.Add(cv == null
                                ? new NullReferenceExpression()
                                : new PrimitiveExpression(cv));
                        }
                        else
                            args.Add(new DefaultValueExpression(BuildAstTypeFromIType(p.Type)));
                    }
                }
                AstType structAstType = BuildAstTypeFromIType(structType);
                var oce = new ObjectCreateExpression(structAstType, args);
                writeStmts[0].ReplaceWith(new ExpressionStatement(
                    new AssignmentExpression(firstLhs.Target.Clone(), oce)));
                for (int w = 1; w < writeStmts.Count; w++)
                    writeStmts[w].Remove();
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }
        return count;
    }

    private static AstType BuildAstTypeFromIType(IType type)
    {
        if (type.FullName == "System.Boolean") return new PrimitiveType("bool");
        if (type.FullName == "System.Int32") return new PrimitiveType("int");
        if (type.FullName == "System.UInt32") return new PrimitiveType("uint");
        if (type.FullName == "System.Int64") return new PrimitiveType("long");
        if (type.FullName == "System.UInt64") return new PrimitiveType("ulong");
        if (type.FullName == "System.Single") return new PrimitiveType("float");
        if (type.FullName == "System.Double") return new PrimitiveType("double");
        if (type.FullName == "System.String") return new PrimitiveType("string");
        if (type.FullName == "System.Byte") return new PrimitiveType("byte");
        if (type.FullName == "System.Int16") return new PrimitiveType("short");
        if (type.FullName == "System.Object") return new PrimitiveType("object");
        string fn = type.FullName;
        if (string.IsNullOrEmpty(fn)) return new SimpleType(type.Name);
        return BuildGlobalType(fn.Split('.'));
    }

    /// <summary>
    /// Copies <c>in</c> parameters passed to <c>Unsafe.AsPointer(ref param)</c> (<c>CS8329</c>) into a
    /// local variable at the start of the enclosing method when only read-only pointer reads are emitted.
    /// </summary>
    private static int RewriteInParamAsPointer(AstNode tree)
    {
        int count = 0;
        foreach (MethodDeclaration md in tree.Descendants.OfType<MethodDeclaration>().ToList())
        {
            if (md.Body == null) continue;
            var inParams = new Dictionary<string, AstType>(StringComparer.Ordinal);
            if (md.GetSymbol() is IMethod methodSym)
            {
                foreach (ParameterDeclaration p in md.Parameters)
                {
                    if (p.Name == null) continue;
                    IParameter? ps = methodSym.Parameters.FirstOrDefault(mp => mp.Name == p.Name);
                    if (ps is { ReferenceKind: ReferenceKind.In } && p.Type != null)
                        inParams[p.Name] = p.Type;
                }
            }
            if (inParams.Count == 0) continue;

            var hits = md.Body.Descendants.OfType<InvocationExpression>()
                .Where(inv => inv.Target is MemberReferenceExpression { MemberName: "AsPointer" } m &&
                              (m.Target?.ToString()?.EndsWith("Unsafe", StringComparison.Ordinal) ?? false) &&
                              inv.Arguments.Count == 1 &&
                              inv.Arguments.First() is DirectionExpression { FieldDirection: FieldDirection.Ref, Expression: IdentifierExpression pid } &&
                              inParams.ContainsKey(pid.Identifier))
                .ToList();
            if (hits.Count == 0) continue;

            var copied = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (InvocationExpression inv in hits)
            {
                var dir = (DirectionExpression)inv.Arguments.First();
                var pid = (IdentifierExpression)dir.Expression;
                // Only rewrite if this pointer is not directly written through (`*(...) = ...`).
                if (inv.Parent is UnaryOperatorExpression { Operator: UnaryOperatorType.Dereference } deref &&
                    deref.Parent is AssignmentExpression ae && ae.Left == deref)
                    continue;
                if (!copied.TryGetValue(pid.Identifier, out string? copyName))
                {
                    copyName = $"__inCopy_{pid.Identifier}";
                    var copyDecl = new VariableDeclarationStatement(
                        inParams[pid.Identifier].Clone(),
                        copyName,
                        new IdentifierExpression(pid.Identifier));
                    var first = md.Body.Statements.FirstOrDefault();
                    if (first != null) md.Body.Statements.InsertBefore(first, copyDecl);
                    else md.Body.Statements.Add(copyDecl);
                    copied[pid.Identifier] = copyName;
                }
                dir.Expression = new IdentifierExpression(copyName);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Hoists local declarations that ILSpy emitted after an earlier sibling statement in the same block
    /// already assigned/read them (<c>CS0841</c>, e.g. <c>{ b = 1; return b; } byte b = 0;</c>).
}

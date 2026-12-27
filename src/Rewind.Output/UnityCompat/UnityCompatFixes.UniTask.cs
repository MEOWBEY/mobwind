using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

internal static partial class UnityCompatFixes
{
    private static int RewriteUniTaskBuilderReturns(AstNode tree)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 1 < stmts.Count; i++)
            {
                if (stmts[i] is not IfElseStatement
                    {
                        Condition: BinaryOperatorExpression
                        {
                            Operator: BinaryOperatorType.InEquality,
                            Left: MemberReferenceExpression
                            {
                                MemberName: "runnerPromise",
                                Target: MemberReferenceExpression
                                {
                                    MemberName: ("__t__builder" or "<>t__builder") and var builderName,
                                    Target: IdentifierExpression smId,
                                }
                            },
                            Right: NullReferenceExpression,
                        }
                    })
                    continue;

                // Ensure the matching ex / result / return sequence follows.
                if (stmts[i + 1] is not IfElseStatement
                    {
                        Condition: BinaryOperatorExpression
                        {
                            Operator: BinaryOperatorType.InEquality,
                            Left: MemberReferenceExpression
                            {
                                MemberName: "ex",
                                Target: MemberReferenceExpression { MemberName: "__t__builder" or "<>t__builder" }
                            },
                            Right: NullReferenceExpression,
                        }
                    })
                    continue;

                // Walk forward to the terminating return UniTask.FromResult(...) / UniTask.CompletedTask statement.
                int retIdx = -1;
                for (int j = i + 2; j < stmts.Count && j <= i + 6; j++)
                {
                    if (stmts[j] is ReturnStatement ret)
                    {
                        string rs = ret.Expression?.ToString() ?? "";
                        if (rs.Contains("UniTask.FromResult", StringComparison.Ordinal) ||
                            rs.Contains("UniTask.CompletedTask", StringComparison.Ordinal))
                        {
                            retIdx = j;
                            break;
                        }
                    }
                }
                if (retIdx < 0) continue;

                var returnTask = new ReturnStatement(
                    new MemberReferenceExpression(
                        new MemberReferenceExpression(
                            new IdentifierExpression(smId.Identifier),
                            builderName),
                        "Task"));
                stmts[i].ReplaceWith(returnTask);
                for (int j = i + 1; j <= retIdx; j++)
                    stmts[j].Remove();
                count++;
                stmts = block.Statements.ToList();
            }
        }
        return count;
    }

    /// <summary>
    /// Rewrites UniTask internal awaiter accesses to the public <c>IsCompleted</c> / <c>GetResult()</c> /
    /// <c>UniTask.Yield(...)</c> APIs.
    /// </summary>
    private static int RewriteUniTaskAwaiterPatterns(AstNode tree)
    {
        int count = 0;

        // 1. awaiter.task.source?.GetResult(awaiter.task.token); -> awaiter.GetResult();
        foreach (InvocationExpression call in tree.Descendants.OfType<InvocationExpression>().ToList())
        {
            if (call.Target is MemberReferenceExpression
                {
                    MemberName: "GetResult",
                    Target: var srcTarget,
                } &&
                srcTarget != null &&
                call.Arguments.Count == 1 &&
                call.Arguments.First() is MemberReferenceExpression
                {
                    MemberName: "token",
                    Target: MemberReferenceExpression
                    {
                        MemberName: "task",
                        Target: IdentifierExpression tokenAwaiterId,
                    }
                } &&
                srcTarget.ToString() == $"{tokenAwaiterId.Identifier}.task.source?")
            {
                call.ReplaceWith(new InvocationExpression(
                    new MemberReferenceExpression(new IdentifierExpression(tokenAwaiterId.Identifier), "GetResult")));
                count++;
            }
        }

        // 2. awaiter.task.Status ==/!= UniTaskStatus.Pending -> !awaiter.IsCompleted / awaiter.IsCompleted
        //    and task.source == null || task.source.GetStatus(task.token) != UniTaskStatus.Pending -> task.Status != UniTaskStatus.Pending
        foreach (BinaryOperatorExpression bin in tree.Descendants.OfType<BinaryOperatorExpression>().ToList())
        {
            if (bin.Operator is BinaryOperatorType.Equality or BinaryOperatorType.InEquality)
            {
                if (bin.Left is MemberReferenceExpression
                    {
                        MemberName: "Status",
                        Target: MemberReferenceExpression
                        {
                            MemberName: "task",
                            Target: IdentifierExpression awaiterId,
                        }
                    } &&
                    bin.Right is MemberReferenceExpression { MemberName: "Pending" })
                {
                    Expression isCompleted = new MemberReferenceExpression(
                        new IdentifierExpression(awaiterId.Identifier), "IsCompleted");
                    bin.ReplaceWith(bin.Operator == BinaryOperatorType.Equality
                        ? new UnaryOperatorExpression(UnaryOperatorType.Not, isCompleted)
                        : isCompleted);
                    count++;
                }
            }
            else if (bin.Operator == BinaryOperatorType.ConditionalOr &&
                     bin.Left is BinaryOperatorExpression
                     {
                         Operator: BinaryOperatorType.Equality,
                         Left: MemberReferenceExpression { MemberName: "source", Target: IdentifierExpression tId },
                         Right: NullReferenceExpression,
                     } &&
                     bin.Right is BinaryOperatorExpression
                     {
                         Operator: BinaryOperatorType.InEquality,
                         Left: InvocationExpression
                         {
                             Target: MemberReferenceExpression
                             {
                                 MemberName: "GetStatus",
                                 Target: MemberReferenceExpression { MemberName: "source", Target: IdentifierExpression tId2 }
                             },
                             Arguments: var args,
                         },
                         Right: var pendingRight,
                     } &&
                     tId2.Identifier == tId.Identifier &&
                     args.Count == 1 &&
                     args.First() is MemberReferenceExpression { MemberName: "token", Target: IdentifierExpression tId3 } &&
                     tId3.Identifier == tId.Identifier &&
                     pendingRight is MemberReferenceExpression { MemberName: "Pending" })
            {
                bin.ReplaceWith(new BinaryOperatorExpression(
                    new MemberReferenceExpression(new IdentifierExpression(tId.Identifier), "Status"),
                    BinaryOperatorType.InEquality,
                    pendingRight.Clone()));
                count++;
            }
            else if (bin.Operator == BinaryOperatorType.ConditionalAnd &&
                     bin.Left is BinaryOperatorExpression
                     {
                         Operator: BinaryOperatorType.InEquality,
                         Left: MemberReferenceExpression { MemberName: "source", Target: IdentifierExpression tIdA },
                         Right: NullReferenceExpression,
                     } &&
                     bin.Right is BinaryOperatorExpression
                     {
                         Operator: BinaryOperatorType.Equality,
                         Left: InvocationExpression
                         {
                             Target: MemberReferenceExpression
                             {
                                 MemberName: "GetStatus",
                                 Target: MemberReferenceExpression { MemberName: "source", Target: IdentifierExpression tIdA2 }
                             },
                             Arguments: var argsA,
                         },
                         Right: var pendingRightA,
                     } &&
                     tIdA2.Identifier == tIdA.Identifier &&
                     argsA.Count == 1 &&
                     argsA.First() is MemberReferenceExpression { MemberName: "token", Target: IdentifierExpression tIdA3 } &&
                     tIdA3.Identifier == tIdA.Identifier &&
                     pendingRightA is MemberReferenceExpression { MemberName: "Pending" })
            {
                bin.ReplaceWith(new BinaryOperatorExpression(
                    new MemberReferenceExpression(new IdentifierExpression(tIdA.Identifier), "Status"),
                    BinaryOperatorType.Equality,
                    pendingRightA.Clone()));
                count++;
            }
        }

        // 2b. Rewrap sequence:
        //     IUniTaskSource s = a.task.source; short t = a.task.token; dst = new UniTask(s, t).GetAwaiter();
        //     if (s == null || s.GetStatus(t) != UniTaskStatus.Pending)
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 3 < stmts.Count; i++)
            {
                if (stmts[i] is not VariableDeclarationStatement { Variables.Count: 1 } sDecl ||
                    stmts[i + 1] is not VariableDeclarationStatement { Variables.Count: 1 } tDecl ||
                    stmts[i + 2] is not ExpressionStatement { Expression: AssignmentExpression dstAssign } ||
                    stmts[i + 3] is not IfElseStatement ifStmt)
                    continue;
                VariableInitializer sv = sDecl.Variables.First();
                VariableInitializer tv = tDecl.Variables.First();
                if (sv.Initializer is not MemberReferenceExpression { MemberName: "source", Target: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression a1 } })
                    continue;
                if (tv.Initializer is not MemberReferenceExpression { MemberName: "token", Target: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression a2 } })
                    continue;
                if (a1.Identifier != a2.Identifier) continue;
                // Match `dst = new UniTask(s, t).GetAwaiter()` via AST (ToString() puts a space before '(').
                if (dstAssign.Right is not InvocationExpression
                    {
                        Target: MemberReferenceExpression
                        {
                            MemberName: "GetAwaiter",
                            Target: ObjectCreateExpression
                            {
                                Arguments: var createArgs,
                            } createExpr,
                        },
                        Arguments.Count: 0,
                    } || createArgs.Count != 2)
                    continue;
                string createType = createExpr.Type.ToString();
                if (!createType.EndsWith("UniTask", StringComparison.Ordinal)) continue;
                var ca = createArgs.ToList();
                if (ca[0] is not IdentifierExpression c0 || c0.Identifier != sv.Name ||
                    ca[1] is not IdentifierExpression c1 || c1.Identifier != tv.Name)
                    continue;
                // Match `if (s == null || s.GetStatus(t) != UniTaskStatus.Pending)` or negated form via AST.
                if (ifStmt.Condition is BinaryOperatorExpression
                    {
                        Operator: BinaryOperatorType.ConditionalOr,
                        Left: BinaryOperatorExpression
                        {
                            Operator: BinaryOperatorType.Equality,
                            Left: IdentifierExpression lId,
                            Right: NullReferenceExpression,
                        },
                        Right: BinaryOperatorExpression
                        {
                            Operator: BinaryOperatorType.InEquality,
                            Left: InvocationExpression
                            {
                                Target: MemberReferenceExpression { MemberName: "GetStatus", Target: IdentifierExpression rId },
                                Arguments: var gsArgs,
                            },
                            Right: MemberReferenceExpression { MemberName: "Pending" },
                        }
                    } &&
                    lId.Identifier == sv.Name && rId.Identifier == sv.Name &&
                    gsArgs.Count == 1 && gsArgs.First() is IdentifierExpression g0 && g0.Identifier == tv.Name)
                {
                    dstAssign.Right = new IdentifierExpression(a1.Identifier);
                    ifStmt.Condition = new MemberReferenceExpression(dstAssign.Left.Clone(), "IsCompleted");
                    stmts[i].Remove();
                    stmts[i + 1].Remove();
                    count++;
                    stmts = block.Statements.ToList();
                    i = Math.Max(-1, i - 1);
                }
                else if (ifStmt.Condition is BinaryOperatorExpression
                    {
                        Operator: BinaryOperatorType.ConditionalAnd,
                        Left: BinaryOperatorExpression
                        {
                            Operator: BinaryOperatorType.InEquality,
                            Left: IdentifierExpression lId2,
                            Right: NullReferenceExpression,
                        },
                        Right: BinaryOperatorExpression
                        {
                            Operator: BinaryOperatorType.Equality,
                            Left: InvocationExpression
                            {
                                Target: MemberReferenceExpression { MemberName: "GetStatus", Target: IdentifierExpression rId2 },
                                Arguments: var gsArgs2,
                            },
                            Right: MemberReferenceExpression { MemberName: "Pending" },
                        }
                    } &&
                    lId2.Identifier == sv.Name && rId2.Identifier == sv.Name &&
                    gsArgs2.Count == 1 && gsArgs2.First() is IdentifierExpression g02 && g02.Identifier == tv.Name)
                {
                    dstAssign.Right = new IdentifierExpression(a1.Identifier);
                    ifStmt.Condition = new UnaryOperatorExpression(UnaryOperatorType.Not,
                        new MemberReferenceExpression(dstAssign.Left.Clone(), "IsCompleted"));
                    stmts[i].Remove();
                    stmts[i + 1].Remove();
                    count++;
                    stmts = block.Statements.ToList();
                    i = Math.Max(-1, i - 1);
                }
            }
        }

        // 2c. Awaiter GetResult branch:
        //     IUniTaskSource s = awaiter.task.source; ... if (s != null) { token = (ushort)awaiter.task.token; uniTaskSource = s; goto IL_x; }
        //     or: if (awaiter.task.source != null) { awaiter.task.source.GetResult(awaiter.task.token); }
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var rewrittenGetResultLabels = new HashSet<string>(StringComparer.Ordinal);
            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                // Pattern A: `if (s != null) { token = (ushort)awaiter.task.token; uniTaskSource = s; goto L; }`
                // preceded by `IUniTaskSource s = awaiter.task.source;`
                if (stmts[i] is VariableDeclarationStatement { Variables.Count: 1 } srcDecl &&
                    srcDecl.Variables.First().Initializer is MemberReferenceExpression
                    {
                        MemberName: "source",
                        Target: MemberReferenceExpression
                        {
                            MemberName: "task",
                            Target: IdentifierExpression awaiterId,
                        }
                    })
                {
                    string srcName = srcDecl.Variables.First().Name;
                    // Look ahead 1..3 statements (skipping uninitialized `ushort token; IUniTaskSource uniTaskSource;` decls)
                    for (int k = i + 1; k < stmts.Count && k <= i + 3; k++)
                    {
                        if (stmts[k] is not IfElseStatement check || check.FalseStatement != null) continue;
                        if (check.Condition is not BinaryOperatorExpression
                            {
                                Operator: BinaryOperatorType.InEquality,
                                Left: IdentifierExpression condId,
                                Right: NullReferenceExpression,
                            } || condId.Identifier != srcName)
                            continue;
                        if (check.TrueStatement is not BlockStatement tb || tb.Statements.Count != 3) continue;
                        var ts = tb.Statements.ToList();
                        bool assignsToken = ts[0] is ExpressionStatement { Expression: AssignmentExpression tokAe } &&
                            tokAe.Right.DescendantsAndSelf.OfType<MemberReferenceExpression>().Any(m =>
                                m.MemberName == "token" &&
                                m.Target is MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression tAw } &&
                                tAw.Identifier == awaiterId.Identifier);
                        bool assignsSrc = ts[1] is ExpressionStatement { Expression: AssignmentExpression srcAe } &&
                            srcAe.Right is IdentifierExpression srcRhs && srcRhs.Identifier == srcName;
                        if (assignsToken && assignsSrc && ts[2] is GotoStatement g)
                        {
                            // Only replace when the target label's next executable statement (skipping uninitialized
                            // local decls such as `IUniTaskSource uniTaskSource; ushort token;`) is `uniTaskSource.GetResult(...)`.
                            var labelIdx = stmts.FindIndex(st => st is LabelStatement ls && ls.Label == g.Label);
                            int grIdx = labelIdx + 1;
                            while (labelIdx >= 0 && grIdx < stmts.Count &&
                                   stmts[grIdx] is VariableDeclarationStatement uvd &&
                                   uvd.Variables.All(v => v.Initializer == null))
                                grIdx++;
                            if (labelIdx >= 0 && grIdx < stmts.Count &&
                                stmts[grIdx] is ExpressionStatement
                                {
                                    Expression: InvocationExpression
                                    {
                                        Target: MemberReferenceExpression { MemberName: "GetResult" }
                                    }
                                })
                            {
                                // Safe direct call: awaiter.GetResult();
                                var getResultStmt = new ExpressionStatement(new InvocationExpression(
                                    new MemberReferenceExpression(new IdentifierExpression(awaiterId.Identifier), "GetResult")));
                                stmts[i].ReplaceWith(getResultStmt);
                                if (grIdx + 1 < stmts.Count && stmts[grIdx + 1] is GotoStatement endGoto)
                                {
                                    stmts[k].ReplaceWith(endGoto.Clone());
                                }
                                else
                                {
                                    stmts[k].Remove();
                                }
                                if (g.Label != null) rewrittenGetResultLabels.Add(g.Label);
                                count++;
                                stmts = block.Statements.ToList();
                                break;
                            }
                        }
                    }
                }
            }
            // Prune now-unreachable GetResult labels left behind by 2c (avoids CS0165 on token/uniTaskSource).
            if (rewrittenGetResultLabels.Count > 0)
            {
                var liveLabels = new HashSet<string>(
                    block.Descendants.OfType<GotoStatement>().Select(gs => gs.Label).OfType<string>(),
                    StringComparer.Ordinal);
                stmts = block.Statements.ToList();
                for (int i = 0; i + 1 < stmts.Count; i++)
                {
                    if (stmts[i] is LabelStatement ls &&
                        rewrittenGetResultLabels.Contains(ls.Label) &&
                        !liveLabels.Contains(ls.Label))
                    {
                        int grIdx = i + 1;
                        while (grIdx < stmts.Count && stmts[grIdx] is VariableDeclarationStatement uvd && uvd.Variables.All(v => v.Initializer == null))
                            grIdx++;
                        if (grIdx < stmts.Count &&
                            stmts[grIdx] is ExpressionStatement
                            {
                                Expression: InvocationExpression
                                {
                                    Target: MemberReferenceExpression { MemberName: "GetResult" }
                                }
                            })
                        {
                            bool hasTrailingGoto = grIdx + 1 < stmts.Count && stmts[grIdx + 1] is GotoStatement;
                            stmts[i].Remove();
                            stmts[grIdx].Remove();
                            if (hasTrailingGoto) stmts[grIdx + 1].Remove();
                            stmts = block.Statements.ToList();
                            i--;
                        }
                    }
                }
            }
        }

        // 2e. Direct UniTask token/source rewrap:
        //     num = (ushort)u.token; [long num8 = num;] awaiter = new UniTask(u.source, (short)num8).GetAwaiter();
        //     if (u.source != null && u.source.GetStatus((short)num8) == UniTaskStatus.Pending)
        //     -> awaiter = u.GetAwaiter(); if (!awaiter.IsCompleted)
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 2 < stmts.Count; i++)
            {
                if (stmts[i] is not ExpressionStatement { Expression: AssignmentExpression tokAssign } ||
                    tokAssign.Left is not IdentifierExpression tokVar ||
                    tokAssign.Right is not CastExpression { Expression: MemberReferenceExpression { MemberName: "token", Target: IdentifierExpression uId } })
                    continue;
                int awIdx = i + 1;
                string tokAlias = tokVar.Identifier;
                if (awIdx < stmts.Count &&
                    stmts[awIdx] is VariableDeclarationStatement { Variables.Count: 1 } aliasDecl &&
                    aliasDecl.Variables.First().Initializer is IdentifierExpression aRhs &&
                    aRhs.Identifier == tokVar.Identifier)
                {
                    tokAlias = aliasDecl.Variables.First().Name;
                    awIdx++;
                }
                if (awIdx + 1 >= stmts.Count) continue;
                if (stmts[awIdx] is not ExpressionStatement { Expression: AssignmentExpression awAssign } ||
                    awAssign.Right is not InvocationExpression
                    {
                        Target: MemberReferenceExpression
                        {
                            MemberName: "GetAwaiter",
                            Target: ObjectCreateExpression { Arguments: var cArgs } oce,
                        },
                        Arguments.Count: 0,
                    } || cArgs.Count != 2 || !oce.Type.ToString().EndsWith("UniTask", StringComparison.Ordinal))
                    continue;
                var ca = cArgs.ToList();
                if (ca[0] is not MemberReferenceExpression { MemberName: "source", Target: IdentifierExpression uId2 } ||
                    uId2.Identifier != uId.Identifier)
                    continue;
                if (ca[1] is not CastExpression { Expression: IdentifierExpression tokArg } ||
                    (tokArg.Identifier != tokAlias && tokArg.Identifier != tokVar.Identifier))
                    continue;
                if (stmts[awIdx + 1] is not IfElseStatement ifStmt) continue;
                bool isAnd = ifStmt.Condition is BinaryOperatorExpression { Operator: BinaryOperatorType.ConditionalAnd };
                bool isOr = ifStmt.Condition is BinaryOperatorExpression { Operator: BinaryOperatorType.ConditionalOr };
                if (!isAnd && !isOr) continue;
                string condStr = ifStmt.Condition.ToString();
                if (!condStr.Contains($"{uId.Identifier}.source", StringComparison.Ordinal) ||
                    !condStr.Contains("GetStatus", StringComparison.Ordinal) ||
                    !condStr.Contains("Pending", StringComparison.Ordinal))
                    continue;
                awAssign.Right = new InvocationExpression(
                    new MemberReferenceExpression(new IdentifierExpression(uId.Identifier), "GetAwaiter"));
                Expression isComp = new MemberReferenceExpression(awAssign.Left.Clone(), "IsCompleted");
                ifStmt.Condition = isAnd ? new UnaryOperatorExpression(UnaryOperatorType.Not, isComp) : isComp;
                stmts[i].Remove();
                if (awIdx == i + 2) stmts[i + 1].Remove();
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }

        // 2d. Awaiter zeroing expansion:
        //     `__u__1.task.result = null; __u__1.task.token = 0; [awaiter2 = awaiter;] __u__1.task.source = null;`
        //     -> `__u__1 = default;` (keeping any intervening unrelated statement in place).
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (!TryMatchAwaiterTaskZeroAssign(stmts[i], out string awName, out string field))
                    continue;
                // Collect all zero-writes to `awName.task.{source,token,result}` within the next few statements,
                // stopping if `awName` is referenced in any other way (e.g. passed to AwaitUnsafeOnCompleted / GetResult).
                var matchedIdx = new List<int> { i };
                var fields = new HashSet<string>(StringComparer.Ordinal) { field };
                bool aborted = false;
                for (int k = i + 1; k < stmts.Count && k <= i + 6; k++)
                {
                    if (TryMatchAwaiterTaskZeroAssign(stmts[k], out string aw2, out string f2) && aw2 == awName)
                    {
                        matchedIdx.Add(k);
                        fields.Add(f2);
                        continue;
                    }
                    // Allow unrelated statements (e.g. `awaiter2 = awaiter;`) that do not touch `awName`
                    if (stmts[k].DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => id.Identifier == awName))
                    {
                        aborted = true;
                        break;
                    }
                }
                if (aborted) continue;
                bool isFullZero = fields.Contains("source") && fields.Contains("token");
                if (!isFullZero) continue;
                // Check if `awName` is a UniTask.Awaiter / UniTask<T>.Awaiter
                var firstMre = stmts[i].DescendantsAndSelf.OfType<MemberReferenceExpression>()
                    .First(m => m.MemberName == "task");
                string targetFull = firstMre.Target.GetResolveResult()?.Type?.FullName ?? "";
                if (!targetFull.StartsWith("Cysharp.Threading.Tasks.UniTask", StringComparison.Ordinal) ||
                    !targetFull.EndsWith(".Awaiter", StringComparison.Ordinal))
                    continue;
                // Find the declared AstType of `awName` (e.g. field `__u__1` or local) so we emit a typed `default(T)`.
                AstType? awAstType = FindDeclaredType(block, awName);
                if (awAstType == null) continue;
                // Replace the last matched zero-write with `awName = default(T);` and remove the earlier ones.
                int last = matchedIdx[^1];
                stmts[last].ReplaceWith(new ExpressionStatement(
                    new AssignmentExpression(new IdentifierExpression(awName), new DefaultValueExpression(awAstType.Clone()))));
                for (int m = 0; m + 1 < matchedIdx.Count; m++)
                    stmts[matchedIdx[m]].Remove();
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }

        // 3. yieldAwaitable.timing = timingExpr; -> yieldAwaitable = global::Cysharp.Threading.Tasks.UniTask.Yield(timingExpr);
        foreach (AssignmentExpression assign in tree.Descendants.OfType<AssignmentExpression>().ToList())
        {
            if (assign.Operator != AssignmentOperatorType.Assign) continue;
            if (assign.Left is MemberReferenceExpression
                {
                    MemberName: "timing",
                    Target: IdentifierExpression yaId,
                } &&
                IsSystemType(yaId.GetResolveResult()?.Type, "Cysharp.Threading.Tasks.YieldAwaitable"))
            {
                Expression timingArg = assign.Right.Clone();
                // Build global::Cysharp.Threading.Tasks.UniTask.Yield(timingArg)
                var uniTaskExpr = new MemberReferenceExpression(
                    new MemberReferenceExpression(
                        new MemberReferenceExpression(
                            new MemberReferenceExpression(
                                new TypeReferenceExpression(new MemberType
                                {
                                    Target = new SimpleType("global"),
                                    IsDoubleColon = true,
                                    MemberName = "Cysharp",
                                }),
                                "Threading"),
                            "Tasks"),
                        "UniTask"),
                    "Yield");
                assign.ReplaceWith(new AssignmentExpression(
                    new IdentifierExpression(yaId.Identifier),
                    new InvocationExpression(uniTaskExpr, timingArg)));
                count++;
            }
        }

        // 2f. Awaiter copy-and-rewrap (WorldsPage.cs):
        //     IUniTaskSource s = aw1.task.source; [__u__N = default;] aw2 = new UniTask(s, aw1.task.token).GetAwaiter();
        //     -> [__u__N = default;] aw2 = aw1;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 1 < stmts.Count; i++)
            {
                if (stmts[i] is not VariableDeclarationStatement { Variables.Count: 1 } srcDecl ||
                    srcDecl.Variables.First().Initializer is not MemberReferenceExpression
                    {
                        MemberName: "source",
                        Target: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression aw1 }
                    })
                    continue;
                string sName = srcDecl.Variables.First().Name;
                int rewrapIdx = i + 1;
                if (rewrapIdx < stmts.Count &&
                    stmts[rewrapIdx] is ExpressionStatement { Expression: AssignmentExpression { Right: DefaultValueExpression } clr } &&
                    clr.Left.ToString() != aw1.Identifier)
                {
                    rewrapIdx++;
                }
                if (rewrapIdx >= stmts.Count) continue;
                if (stmts[rewrapIdx] is not ExpressionStatement { Expression: AssignmentExpression rwAe } ||
                    rwAe.Right is not InvocationExpression
                    {
                        Target: MemberReferenceExpression
                        {
                            MemberName: "GetAwaiter",
                            Target: ObjectCreateExpression { Arguments: var cArgs } oce,
                        },
                        Arguments.Count: 0,
                    } || cArgs.Count != 2 || !oce.Type.ToString().EndsWith("UniTask", StringComparison.Ordinal))
                    continue;
                var ca = cArgs.ToList();
                if (ca[0] is not IdentifierExpression cSrc || cSrc.Identifier != sName) continue;
                if (ca[1] is not MemberReferenceExpression
                    {
                        MemberName: "token",
                        Target: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression aw1b }
                    } || aw1b.Identifier != aw1.Identifier)
                    continue;
                // Only drop `s` if it isn't referenced later in the block.
                bool sUsedLater = false;
                for (int k = rewrapIdx + 1; k < stmts.Count; k++)
                    if (stmts[k].DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => id.Identifier == sName))
                    { sUsedLater = true; break; }
                rwAe.Right = new IdentifierExpression(aw1.Identifier);
                if (!sUsedLater) stmts[i].Remove();
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }

        // 2g. Redundant awaiter.task write + GetAwaiter (BallShooter.cs):
        //     aw.task = expr; aw2 = aw; aw = aw2.task.GetAwaiter();
        //     -> aw = expr.GetAwaiter(); aw2 = aw;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 2 < stmts.Count; i++)
            {
                if (stmts[i] is not ExpressionStatement
                    {
                        Expression: AssignmentExpression
                        {
                            Operator: AssignmentOperatorType.Assign,
                            Left: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression aw },
                            Right: var taskExpr,
                        }
                    })
                    continue;
                if (stmts[i + 1] is not VariableDeclarationStatement { Variables.Count: 1 } vCopy ||
                    vCopy.Variables.First().Initializer is not IdentifierExpression initAw ||
                    initAw.Identifier != aw.Identifier)
                    continue;
                string copyName = vCopy.Variables.First().Name;
                if (stmts[i + 2] is not ExpressionStatement
                    {
                        Expression: AssignmentExpression
                        {
                            Operator: AssignmentOperatorType.Assign,
                            Left: IdentifierExpression awLhs,
                            Right: InvocationExpression
                            {
                                Target: MemberReferenceExpression
                                {
                                    MemberName: "GetAwaiter",
                                    Target: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression copyRef }
                                },
                                Arguments.Count: 0,
                            }
                        }
                    } || awLhs.Identifier != aw.Identifier || copyRef.Identifier != copyName)
                    continue;
                // Only rewrite when `taskExpr` resolves to UniTask or UniTask<T>.
                IType? tType = taskExpr.GetResolveResult()?.Type;
                if (tType == null || (!IsSystemType(tType, "Cysharp.Threading.Tasks.UniTask") && !IsGenericSystemType(tType, "Cysharp.Threading.Tasks.UniTask")))
                    continue;
                stmts[i].ReplaceWith(new ExpressionStatement(new AssignmentExpression(
                    new IdentifierExpression(aw.Identifier),
                    new InvocationExpression(new MemberReferenceExpression(taskExpr.Clone(), "GetAwaiter")))));
                count++;
            }
        }

        // 2h. Direct UniTask source/token unpack into Awaiter (WorldUnlockCinematic.cs / WinStreakPopupSequence.cs):
        //     s = [cast]u.source; tok = (ushort)u.token; [s2 = s;] [tok2 = tok;]
        //     (a) aw = new UniTask(s2, (short)tok2).GetAwaiter(); -> aw = u.GetAwaiter();
        //     (b) aw.task.source = (IUniTaskSource)s2; [tok2 = tok;] aw.task.token = (short)tok2; -> aw = u.GetAwaiter();
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 2 < stmts.Count; i++)
            {
                if (!TryMatchAssignToMember(stmts[i], "source", out string sVar, out Expression? srcTarget, out _) ||
                    !IsSystemType(srcTarget?.GetResolveResult()?.Type, "Cysharp.Threading.Tasks.UniTask"))
                    continue;
                string uName = srcTarget!.ToString();
                if (!TryMatchAssignToMember(stmts[i + 1], "token", out string tVar, out Expression? tokTarget, out _) ||
                    tokTarget?.ToString() != uName)
                    continue;
                var sAliases = new HashSet<string>(StringComparer.Ordinal) { sVar };
                var tAliases = new HashSet<string>(StringComparer.Ordinal) { tVar };
                int k = i + 2;
                int srcWriteIdx = -1, tokWriteIdx = -1;
                string? awName = null;
                while (k < stmts.Count && k <= i + 7)
                {
                    if (TryMatchSimpleLocalAlias(stmts[k], out string dstA, out string srcA))
                    {
                        if (sAliases.Contains(srcA)) { sAliases.Add(dstA); k++; continue; }
                        if (tAliases.Contains(srcA)) { tAliases.Add(dstA); k++; continue; }
                    }
                    // Case (a): aw = new UniTask(sAlias, (short)tAlias).GetAwaiter();
                    if (stmts[k] is ExpressionStatement { Expression: AssignmentExpression rwAe } &&
                        rwAe.Right is InvocationExpression
                        {
                            Target: MemberReferenceExpression
                            {
                                MemberName: "GetAwaiter",
                                Target: ObjectCreateExpression { Arguments: var cArgs } oce,
                            },
                            Arguments.Count: 0,
                        } && cArgs.Count == 2 && oce.Type.ToString().EndsWith("UniTask", StringComparison.Ordinal))
                    {
                        var ca = cArgs.ToList();
                        if (sAliases.Contains(UnwrapCast(ca[0]).ToString()) &&
                            tAliases.Contains(UnwrapCast(ca[1]).ToString()))
                        {
                            rwAe.Right = new InvocationExpression(new MemberReferenceExpression(srcTarget.Clone(), "GetAwaiter"));
                            count++;
                            break;
                        }
                    }
                    // Case (b): aw.task.source = sAlias; ... aw.task.token = tAlias;
                    if (stmts[k] is ExpressionStatement { Expression: AssignmentExpression wa } &&
                        wa.Left is MemberReferenceExpression { MemberName: var wf, Target: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression wAw } })
                    {
                        if (wf == "source" && sAliases.Contains(UnwrapCast(wa.Right).ToString()))
                        { awName = wAw.Identifier; srcWriteIdx = k; k++; continue; }
                        if (wf == "token" && tAliases.Contains(UnwrapCast(wa.Right).ToString()) && (awName == null || awName == wAw.Identifier))
                        { awName = wAw.Identifier; tokWriteIdx = k; k++; continue; }
                    }
                    break;
                }
                if (awName != null && srcWriteIdx >= 0 && tokWriteIdx >= 0)
                {
                    stmts[tokWriteIdx].ReplaceWith(new ExpressionStatement(new AssignmentExpression(
                        new IdentifierExpression(awName),
                        new InvocationExpression(new MemberReferenceExpression(srcTarget.Clone(), "GetAwaiter")))));
                    stmts[srcWriteIdx].Remove();
                    count++;
                }
            }
        }

        // 2i. Inlined UniTask.Awaiter.IsCompleted AST fallback (ViewTransitionPlayer.cs):
        //     IUniTaskSource s = aw.task.source; byte b;
        //     if (s != null) { UniTaskStatus st = s.GetStatus(aw.task.token); b = (st != Pending) ? 1 : 0; }
        //     else { b = 1; }
        //     -> byte b = aw.IsCompleted ? (byte)1 : (byte)0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 1 < stmts.Count; i++)
            {
                if (stmts[i] is not VariableDeclarationStatement { Variables.Count: 1 } srcDecl ||
                    srcDecl.Variables.First().Initializer is not MemberReferenceExpression
                    {
                        MemberName: "source",
                        Target: MemberReferenceExpression { MemberName: "task", Target: IdentifierExpression awId }
                    })
                    continue;
                string sName = srcDecl.Variables.First().Name;
                int ifIdx = i + 1;
                string? bName = null;
                if (ifIdx < stmts.Count &&
                    stmts[ifIdx] is VariableDeclarationStatement { Variables.Count: 1 } bDecl &&
                    bDecl.Variables.First().Initializer == null)
                {
                    bName = bDecl.Variables.First().Name;
                    ifIdx++;
                }
                if (ifIdx >= stmts.Count || stmts[ifIdx] is not IfElseStatement ifStmt) continue;
                if (ifStmt.Condition is not BinaryOperatorExpression
                    {
                        Operator: BinaryOperatorType.InEquality,
                        Left: IdentifierExpression cId,
                        Right: NullReferenceExpression,
                    } || cId.Identifier != sName)
                    continue;
                string tbStr = ifStmt.TrueStatement?.ToString() ?? "";
                string fbStr = ifStmt.FalseStatement?.ToString() ?? "";
                if (!tbStr.Contains($"{sName}.GetStatus", StringComparison.Ordinal) ||
                    !tbStr.Contains($"{awId.Identifier}.task.token", StringComparison.Ordinal) ||
                    !tbStr.Contains("Pending", StringComparison.Ordinal) ||
                    !fbStr.Contains("= 1;", StringComparison.Ordinal))
                    continue;
                // Extract assigned byte local name if not declared right above.
                var fbAssign = ifStmt.FalseStatement?.DescendantsAndSelf.OfType<AssignmentExpression>().FirstOrDefault();
                string? targetB = bName ?? fbAssign?.Left.ToString();
                if (targetB == null) continue;
                var isComp = new MemberReferenceExpression(new IdentifierExpression(awId.Identifier), "IsCompleted");
                var condExpr = new ConditionalExpression(
                    isComp,
                    new CastExpression(new PrimitiveType("byte"), new PrimitiveExpression(1)),
                    new CastExpression(new PrimitiveType("byte"), new PrimitiveExpression(0)));
                stmts[ifIdx].ReplaceWith(new ExpressionStatement(
                    new AssignmentExpression(new IdentifierExpression(targetB), condExpr)));
                stmts[i].Remove();
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }

        return count;
    }

    private static Expression UnwrapCast(Expression e)
    {
        while (e is CastExpression ce) e = ce.Expression;
        while (e is ParenthesizedExpression pe) e = pe.Expression;
        return e;
    }

    private static bool TryMatchAssignToMember(Statement stmt, string memberName, out string varName, out Expression? target, out Expression? rhs)
    {
        varName = ""; target = null; rhs = null;
        Expression? init = null;
        if (stmt is VariableDeclarationStatement { Variables.Count: 1 } vds)
        {
            varName = vds.Variables.First().Name;
            init = vds.Variables.First().Initializer;
        }
        else if (stmt is ExpressionStatement { Expression: AssignmentExpression { Operator: AssignmentOperatorType.Assign, Left: IdentifierExpression lid } ae })
        {
            varName = lid.Identifier;
            init = ae.Right;
        }
        if (init == null) return false;
        Expression inner = UnwrapCast(init);
        if (inner is MemberReferenceExpression mre && mre.MemberName == memberName)
        {
            target = mre.Target;
            rhs = init;
            return true;
        }
        return false;
    }

    private static bool TryMatchSimpleLocalAlias(Statement stmt, out string dst, out string src)
    {
        dst = ""; src = "";
        Expression? init = null;
        if (stmt is VariableDeclarationStatement { Variables.Count: 1 } vds)
        {
            dst = vds.Variables.First().Name;
            init = vds.Variables.First().Initializer;
        }
        else if (stmt is ExpressionStatement { Expression: AssignmentExpression { Operator: AssignmentOperatorType.Assign, Left: IdentifierExpression lid } ae })
        {
            dst = lid.Identifier;
            init = ae.Right;
        }
        if (init == null) return false;
        if (UnwrapCast(init) is IdentifierExpression srcId)
        {
            src = srcId.Identifier;
            return true;
        }
        return false;
    }

    private static AstType? FindDeclaredType(BlockStatement block, string name)
    {
        for (BlockStatement? b = block; b != null; b = b.Ancestors.OfType<BlockStatement>().FirstOrDefault())
        {
            foreach (VariableDeclarationStatement vds in b.Statements.OfType<VariableDeclarationStatement>())
                if (vds.Variables.Any(v => v.Name == name))
                    return vds.Type;
        }
        TypeDeclaration? td = block.Ancestors.OfType<TypeDeclaration>().FirstOrDefault();
        if (td != null)
        {
            foreach (FieldDeclaration fd in td.Members.OfType<FieldDeclaration>())
                if (fd.Variables.Any(v => v.Name == name))
                    return fd.ReturnType;
        }
        return null;
    }

    private static bool TryMatchAwaiterTaskZeroAssign(Statement stmt, out string awaiterName, out string fieldName)
    {
        awaiterName = "";
        fieldName = "";
        if (stmt is not ExpressionStatement
            {
                Expression: AssignmentExpression
                {
                    Operator: AssignmentOperatorType.Assign,
                    Left: MemberReferenceExpression
                    {
                        MemberName: ("source" or "token" or "result") and var f,
                        Target: MemberReferenceExpression
                        {
                            MemberName: "task",
                            Target: IdentifierExpression awId,
                        }
                    },
                    Right: var rhs,
                }
            })
            return false;
        bool isZero = rhs is NullReferenceExpression ||
                      rhs is PrimitiveExpression { Value: 0 or false or (short)0 or (ushort)0 or (byte)0 or 0L or 0u } ||
                      rhs is DefaultValueExpression;
        if (!isZero) return false;
        awaiterName = awId.Identifier;
        fieldName = f;
        return true;
    }

    /// <summary>
    /// Folds PrimeTween's inlined 5-field <c>Easing</c> struct copy back into <c>dst = src;</c>
    /// (PrimeTween's fields are internal, so field-by-field copies fail with <c>CS0122</c>).
    /// </summary>
    private static bool TryReadEasingField(Statement stmt, HashSet<string> easingFields, out string field, out string varName, out Expression? target)
    {
        field = ""; varName = ""; target = null;
        Expression? init = null;
        if (stmt is VariableDeclarationStatement { Variables.Count: 1 } vds)
        {
            varName = vds.Variables.First().Name;
            init = vds.Variables.First().Initializer;
        }
        else if (stmt is ExpressionStatement { Expression: AssignmentExpression { Operator: AssignmentOperatorType.Assign, Left: IdentifierExpression lid } ae })
        {
            varName = lid.Identifier;
            init = ae.Right;
        }
        if (init is MemberReferenceExpression mre && easingFields.Contains(mre.MemberName))
        {
            field = mre.MemberName;
            target = mre.Target;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Restores <c>ProfilerMarker pm = new ProfilerMarker("Name");</c> from IL2CPP-inlined
    /// <c>ProfilerUnsafeUtility.CreateMarker(...); pm.m_Ptr = ptr;</c> (<c>CS0122</c>).

    private static int RewriteCatchToBuilderSetException(AstNode tree)
    {
        int count = 0;
        foreach (MethodDeclaration md in tree.Descendants.OfType<MethodDeclaration>().ToList())
        {
            if (md.Body == null) continue;
            // Find every labeled __undefined() + __load8(__undefined()) -> __t__builder.SetException(__Rewind.Reference<Exception>(bits)) epilogue.
            var epilogues = new Dictionary<string, (Statement UndefStmt, VariableDeclarationStatement LoadStmt, InvocationExpression RefCall, string BitsName)>(StringComparer.Ordinal);
            foreach (LabelStatement lbl in md.Body.Descendants.OfType<LabelStatement>())
            {
                if (lbl.NextSibling is not ExpressionStatement undefStmt || !IsUndefinedOpaqueStmt(undefStmt))
                    continue;
                if (undefStmt.NextSibling is not VariableDeclarationStatement loadStmt || loadStmt.Variables.Count != 1)
                    continue;
                var loadVar = loadStmt.Variables.First();
                if (loadVar.Initializer is not InvocationExpression
                    {
                        Target: MemberReferenceExpression { MemberName: "Opaque" } ldTarget,
                        Arguments.Count: 1
                    } ldInv ||
                    !(ldTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) ||
                    ldInv.Arguments.First() is not PrimitiveExpression { Value: "__load8(__undefined())" })
                    continue;

                string bitsName = loadVar.Name;
                InvocationExpression? refCall = null;
                for (AstNode? cur = loadStmt.NextSibling; cur is Statement st; cur = cur.NextSibling)
                {
                    if (st is LabelStatement) break;
                    if (st is ExpressionStatement
                        {
                            Expression: InvocationExpression
                            {
                                Target: MemberReferenceExpression { MemberName: "SetException" },
                                Arguments.Count: 1
                            } setExInv
                        } &&
                        setExInv.Arguments.First() is InvocationExpression
                        {
                            Target: MemberReferenceExpression { MemberName: "Reference" } rTarget,
                            Arguments.Count: 1
                        } rInv &&
                        (rTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) &&
                        rInv.Arguments.First() is IdentifierExpression id && id.Identifier == bitsName)
                    {
                        refCall = rInv;
                        break;
                    }
                }
                if (refCall != null)
                    epilogues[lbl.Label] = (undefStmt, loadStmt, refCall, bitsName);
            }
            if (epilogues.Count == 0) continue;

            // Find matching catch clauses that spill __undefined() + __store8(__undefined(), ...) and jump to one of those labels.
            var matchedCatches = new List<(CatchClause Catch, ExpressionStatement UndefStmt, ExpressionStatement StoreStmt, string Label)>();
            foreach (CatchClause cc in md.Body.Descendants.OfType<CatchClause>())
            {
                if (string.IsNullOrEmpty(cc.VariableName)) continue;
                foreach (ExpressionStatement st in cc.Body.Statements.OfType<ExpressionStatement>())
                {
                    if (!IsUndefinedOpaqueStmt(st)) continue;
                    if (st.NextSibling is not ExpressionStatement storeStmt || !IsStoreUndefinedEffectStmt(storeStmt)) continue;
                    // Find the goto in this catch body (either immediately after or after a few local assignments)
                    GotoStatement? gs = null;
                    for (AstNode? cur = storeStmt.NextSibling; cur is Statement nextSt; cur = cur.NextSibling)
                    {
                        if (nextSt is GotoStatement foundGs) { gs = foundGs; break; }
                    }
                    if (gs is not { Label: { } gsLabel } || !epilogues.ContainsKey(gsLabel)) continue;
                    matchedCatches.Add((cc, st, storeStmt, gsLabel));
                    break;
                }
            }
            if (matchedCatches.Count == 0) continue;

            const string caughtVarName = "__rewind_caught";
            var firstStmt = md.Body.Statements.FirstOrDefault();
            if (firstStmt != null)
            {
                md.Body.Statements.InsertBefore(firstStmt, new VariableDeclarationStatement(
                    BuildGlobalType("System", "Exception"),
                    caughtVarName,
                    new NullReferenceExpression()));
            }

            var patchedLabels = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (cc, undefStmt, storeStmt, label) in matchedCatches)
            {
                storeStmt.Remove();
                undefStmt.ReplaceWith(new ExpressionStatement(new AssignmentExpression(
                    new IdentifierExpression(caughtVarName),
                    new IdentifierExpression(cc.VariableName!))));
                patchedLabels.Add(label);
                count++;
            }
            foreach (string label in patchedLabels)
            {
                var (undefStmt, loadStmt, refCall, _) = epilogues[label];
                refCall.ReplaceWith(new IdentifierExpression(caughtVarName));
                loadStmt.Remove();
                undefStmt.Remove();
                count += 2;
            }
        }
        return count;
    }

    private static bool IsUndefinedOpaqueStmt(Statement stmt) =>
        stmt is ExpressionStatement
        {
            Expression: InvocationExpression
            {
                Target: MemberReferenceExpression { MemberName: "Opaque" } opTarget,
                Arguments.Count: 1
            } opInv
        } &&
        (opTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) &&
        opInv.Arguments.First() is PrimitiveExpression { Value: "__undefined()" };

    private static bool IsStoreUndefinedEffectStmt(Statement stmt) =>
        stmt is ExpressionStatement
        {
            Expression: InvocationExpression
            {
                Target: MemberReferenceExpression { MemberName: "Effect" } efTarget,
                Arguments.Count: 1
            } efInv
        } &&
        (efTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) &&
        efInv.Arguments.First() is PrimitiveExpression { Value: string efArg } &&
        efArg.StartsWith("__store8(__undefined(), ", StringComparison.Ordinal);

    /// <summary>
    /// Inside an <c>IAsyncStateMachine.MoveNext()</c> struct containing <c>__1__state</c>, rewrites
    /// unrecovered cleanup state-check guards <c>if (0 &gt; __Rewind.Opaque&lt;int&gt;("__load4(mNN)"))</c>
    /// (or <c>&lt; 0</c>) whose body performs disposal/cleanup into <c>if (this.__1__state &lt; 0)</c>.
    /// </summary>
    private static int RewriteAsyncFinallyStateChecks(AstNode tree)
    {
        int count = 0;
        foreach (TypeDeclaration td in tree.Descendants.OfType<TypeDeclaration>())
        {
            if (td.ClassType != ClassType.Struct) continue;
            string? stateFieldName = td.Members.OfType<FieldDeclaration>()
                .SelectMany(fd => fd.Variables)
                .Select(v => v.Name)
                .FirstOrDefault(n => n is "<>1__state" or "__1__state");
            if (stateFieldName == null) continue;

            foreach (MethodDeclaration md in td.Members.OfType<MethodDeclaration>())
            {
                if (md.Name != "MoveNext" || md.Body == null) continue;
                foreach (BinaryOperatorExpression boe in md.Body.Descendants.OfType<BinaryOperatorExpression>().ToList())
                {
                    InvocationExpression? load4 = null;
                    bool isLessZero = false;
                    if (boe.Operator == BinaryOperatorType.GreaterThan &&
                        boe.Left is PrimitiveExpression { Value: 0 } &&
                        IsLoad4StackSlotOpaque(boe.Right, out load4))
                    {
                        isLessZero = true;
                    }
                    else if (boe.Operator == BinaryOperatorType.LessThan &&
                        boe.Right is PrimitiveExpression { Value: 0 } &&
                        IsLoad4StackSlotOpaque(boe.Left, out load4))
                    {
                        isLessZero = true;
                    }
                    if (!isLessZero || load4 == null) continue;
                    if (boe.Parent is not IfElseStatement ifs || ifs.Condition != boe) continue;
                    string bodyText = ifs.TrueStatement.ToString();
                    if (!bodyText.Contains("Dispose", StringComparison.Ordinal) &&
                        !bodyText.Contains("Release", StringComparison.Ordinal) &&
                        !bodyText.Contains("isAlive", StringComparison.Ordinal) &&
                        !bodyText.Contains("Stop(", StringComparison.Ordinal) &&
                        !bodyText.Contains("Cancel(", StringComparison.Ordinal) &&
                        !bodyText.Contains("Interlocked.Exchange", StringComparison.Ordinal) &&
                        !bodyText.Contains("Clear(", StringComparison.Ordinal) &&
                        !bodyText.Contains("Unregister", StringComparison.Ordinal) &&
                        !bodyText.Contains("Close(", StringComparison.Ordinal) &&
                        !bodyText.Contains("SetActive(false", StringComparison.Ordinal) &&
                        !bodyText.Contains("SetActive(value: false", StringComparison.Ordinal))
                        continue;

                    load4.ReplaceWith(new IdentifierExpression(stateFieldName));
                    count++;
                }
            }
        }
        return count;
    }
}

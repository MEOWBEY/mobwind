using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

internal static partial class UnityCompatFixes
{
    private static int PromoteExplicitConstructorCalls(AstNode tree)
    {
        int count = 0;
        foreach (ConstructorDeclaration ctor in tree.Descendants.OfType<ConstructorDeclaration>().ToList())
        {
            if (ctor.HasModifier(Modifiers.Static) || ctor.Initializer != null || ctor.Body == null)
                continue;

            var statements = ctor.Body.Statements.ToList();
            int callIndex = -1;
            bool toBase = false;
            for (int i = 0; i < statements.Count; i++)
            {
                if (IsRunClassConstructorCall(statements[i])) continue;
                if (ExplicitCtorCall(statements[i], out toBase) != null)
                    callIndex = i;
                break;
            }
            if (callIndex < 0)
            {
                // Fallback: remove dead 0-arg `base..ctor();` statements that ILSpy left after
                // field-initializer statements (e.g. `_entryClock = Stopwatch.StartNew(); base..ctor();`).
                // In C#, the parameterless base constructor runs implicitly before the body.
                foreach (Statement s in statements)
                {
                    if (ExplicitCtorCall(s, out bool fbToBase) is { Arguments.Count: 0 } && fbToBase)
                    {
                        s.Remove();
                        count++;
                    }
                }
                continue;
            }

            Statement callStmt = statements[callIndex];
            InvocationExpression call = ExplicitCtorCall(callStmt, out toBase)!;
            if (!toBase || call.Arguments.Count > 0)
            {
                var init = new ConstructorInitializer
                {
                    ConstructorInitializerType = toBase ? ConstructorInitializerType.Base : ConstructorInitializerType.This,
                };
                foreach (Expression arg in call.Arguments.ToList())
                {
                    arg.Remove();
                    init.Arguments.Add(arg);
                }
                ctor.Initializer = init;
            }
            callStmt.Remove();
            // Remove leading RunClassConstructor calls that only guarded the base/this ctor call.
            for (int i = 0; i < callIndex; i++)
                statements[i].Remove();
            count++;
        }
        return count;
    }

    /// <summary>
    /// Rewrites private/internal BCL fields to their public <c>netstandard2.1</c> properties
    /// when the resolved receiver type proves exact identity:
    /// <list type="bullet">
    ///   <item><c>Nullable&lt;T&gt;.value</c> -&gt; <c>.Value</c></item>
    ///   <item><c>KeyValuePair&lt;K, V&gt;.key/.value</c> -&gt; <c>.Key/.Value</c></item>
    ///   <item><c>StringComparer.s_*</c> -&gt; public static property</item>
    ///   <item><c>Enumerator._current/_currentKey/_currentValue</c> -&gt; <c>.Current</c></item>
    /// </list>
    /// </summary>
    private static int RewriteMemberAccesses(AstNode tree)
    {
        int count = 0;
        foreach (MemberReferenceExpression mre in tree.Descendants.OfType<MemberReferenceExpression>().ToList())
        {
            if (mre.TypeArguments.Count != 0) continue;
            // Skip assignment targets for read-only properties (avoid turning into CS0200).
            bool isAssignTarget = mre.Parent is AssignmentExpression ae && ae.Left == mre;
            ResolveResult? rr = mre.Target.GetResolveResult();
            IType? targetType = rr?.Type;

            if (mre.MemberName == "value" && !isAssignTarget)
            {
                if (IsGenericSystemType(targetType, "System.Nullable"))
                {
                    mre.MemberName = "Value";
                    count++;
                    continue;
                }
                if (IsGenericSystemType(targetType, "System.Collections.Generic.KeyValuePair"))
                {
                    mre.MemberName = "Value";
                    count++;
                    continue;
                }
            }
            else if (mre.MemberName == "key" && !isAssignTarget &&
                     IsGenericSystemType(targetType, "System.Collections.Generic.KeyValuePair"))
            {
                mre.MemberName = "Key";
                count++;
                continue;
            }
            else if (mre.MemberName is "_current" or "_currentKey" or "_currentValue" && !isAssignTarget &&
                     targetType != null)
            {
                string fn = targetType.FullName;
                if (fn.StartsWith("System.Collections.Generic.", StringComparison.Ordinal) &&
                    fn.Contains("Enumerator", StringComparison.Ordinal))
                {
                    mre.MemberName = "Current";
                    count++;
                    continue;
                }
            }
            else if (mre.MemberName == "value" && !isAssignTarget &&
                     IsSystemType(targetType, "System.RuntimeTypeHandle"))
            {
                mre.MemberName = "Value";
                count++;
                continue;
            }
            else if (mre.MemberName == "_size" && !isAssignTarget &&
                     IsGenericSystemType(targetType, "System.Collections.Generic.List"))
            {
                mre.MemberName = "Count";
                count++;
                continue;
            }
            else if (VectorStaticFields.TryGetValue(mre.MemberName, out string? vecProp) &&
                     !isAssignTarget &&
                     (IsSystemType(targetType, "UnityEngine.Vector3") ||
                      (mre.Target is TypeReferenceExpression vtre && IsSystemType(vtre.Type.GetResolveResult()?.Type, "UnityEngine.Vector3")) ||
                      (mre.Target is IdentifierExpression { Identifier: "Vector3" })))
            {
                mre.MemberName = vecProp;
                count++;
                continue;
            }
            else if (mre.MemberName is "m_Normal" or "m_Distance" &&
                     IsSystemType(targetType, "UnityEngine.Plane"))
            {
                mre.MemberName = mre.MemberName == "m_Normal" ? "normal" : "distance";
                count++;
                continue;
            }
            else if (mre.MemberName is "m_Direction" or "m_Origin" &&
                     IsSystemType(targetType, "UnityEngine.Ray"))
            {
                mre.MemberName = mre.MemberName == "m_Direction" ? "direction" : "origin";
                count++;
                continue;
            }
            else if (mre.MemberName is "m_Center" or "m_Extents" &&
                     IsSystemType(targetType, "UnityEngine.Bounds"))
            {
                mre.MemberName = mre.MemberName == "m_Center" ? "center" : "extents";
                count++;
                continue;
            }
            else if (mre.MemberName is "PI" or "E" && !isAssignTarget && IsSystemMathTarget(mre.Target, targetType))
            {
                mre.ReplaceWith(new PrimitiveExpression(mre.MemberName == "PI" ? System.Math.PI : System.Math.E));
                count++;
                continue;
            }
            else if (StringComparerFields.TryGetValue(mre.MemberName, out string? publicProp) &&
                     !isAssignTarget &&
                     (IsSystemType(targetType, "System.StringComparer") ||
                      (mre.Target is TypeReferenceExpression tre && IsSystemType(tre.Type.GetResolveResult()?.Type, "System.StringComparer")) ||
                      (mre.Target is IdentifierExpression { Identifier: "StringComparer" })))
            {
                mre.MemberName = publicProp;
                count++;
                continue;
            }
        }
        return count;
    }

    private static bool IsSystemMathTarget(Expression target, IType? targetType)
    {
        if (IsSystemType(targetType, "System.Math")) return true;
        if (target is TypeReferenceExpression tre)
        {
            IType? resolved = tre.Type.GetResolveResult()?.Type;
            if (IsSystemType(resolved, "System.Math")) return true;
            if (resolved is null or { Kind: TypeKind.Unknown } &&
                tre.Type.ToString() is "Math" or "System.Math" or "global::System.Math")
                return true;
        }
        if (targetType is null or { Kind: TypeKind.Unknown })
        {
            string s = target.ToString();
            if (s is "Math" or "System.Math" or "global::System.Math") return true;
        }
        return false;
    }

    /// <summary>
    /// Folds inlined <c>List&lt;T&gt;.Add(item)</c> patterns (<c>if ((uint)items.Length &gt; (uint)count) { list._size = ...; items[...] = item; } else { list.AddWithResize(item); }</c>)
    /// back into <c>list.Add(item);</c> and prunes the now-dead <c>_version</c>, <c>_items</c> null-guard, and unused temporary locals.
    /// </summary>
    private static int RewriteListAdds(AstNode tree)
    {
        int count = 0;
        var bodies = new List<BlockStatement>();
        foreach (MethodDeclaration md in tree.Descendants.OfType<MethodDeclaration>())
            if (md.Body != null) bodies.Add(md.Body);
        foreach (ConstructorDeclaration cd in tree.Descendants.OfType<ConstructorDeclaration>())
            if (cd.Body != null) bodies.Add(cd.Body);
        foreach (Accessor acc in tree.Descendants.OfType<Accessor>())
            if (acc.Body != null) bodies.Add(acc.Body);

        foreach (BlockStatement body in bodies)
        {
            var foldedLists = new HashSet<string>(StringComparer.Ordinal);
            bool changed;
            do
            {
                changed = false;
                foreach (IfElseStatement ifStmt in body.Descendants.OfType<IfElseStatement>().ToList())
                {
                    if (ifStmt.Parent is not BlockStatement parentBlock) continue;
                    if (!TryMatchInlinedListAdd(ifStmt, out Expression? listTarget, out Expression? addArg, out List<Statement>? setupStmts))
                        continue;

                    string listName = listTarget!.ToString();
                    var addStmt = new ExpressionStatement(
                        new InvocationExpression(
                            new MemberReferenceExpression(listTarget.Clone(), "Add"),
                            addArg!.Clone()));

                    // Preserve any continuation alias assignment (`list2 = list;`) or post-add count (`num6 = list.Count;`)
                    // that is referenced outside `ifStmt`.
                    var aliases = FindContinuationAliases(ifStmt, listName, body);
                    var countAliases = FindPostAddCountAliases(ifStmt, listName, body);
                    Statement? anchor = addStmt;
                    ifStmt.ReplaceWith(addStmt);
                    if (setupStmts != null)
                    {
                        foreach (Statement setup in setupStmts)
                            parentBlock.Statements.InsertBefore(addStmt, setup.Clone());
                    }
                    foreach (string aliasName in aliases)
                    {
                        var aliasStmt = new ExpressionStatement(
                            new AssignmentExpression(
                                new IdentifierExpression(aliasName),
                                AssignmentOperatorType.Assign,
                                listTarget.Clone()));
                        parentBlock.Statements.InsertAfter(anchor, aliasStmt);
                        anchor = aliasStmt;
                    }
                    foreach (string countAliasName in countAliases)
                    {
                        var countStmt = new ExpressionStatement(
                            new AssignmentExpression(
                                new IdentifierExpression(countAliasName),
                                AssignmentOperatorType.Assign,
                                new MemberReferenceExpression(listTarget.Clone(), "Count")));
                        parentBlock.Statements.InsertAfter(anchor, countStmt);
                        anchor = countStmt;
                    }

                    foldedLists.Add(listName);
                    count++;
                    changed = true;
                }
            }
            while (changed);

            if (foldedLists.Count > 0)
                count += CleanupFoldedListSetup(body, foldedLists);
        }

        return count;
    }

    private static bool TryMatchInlinedListAdd(
        IfElseStatement ifStmt,
        out Expression? listTarget,
        out Expression? addArg,
        out List<Statement>? setupStmts)
    {
        listTarget = null;
        addArg = null;
        setupStmts = null;
        if (ifStmt.TrueStatement == null || ifStmt.FalseStatement == null)
            return false;

        // Condition must compare an array Length.
        if (!ifStmt.Condition.DescendantsAndSelf.OfType<MemberReferenceExpression>()
                .Any(m => m.MemberName == "Length"))
            return false;

        // False branch must call `<list>.AddWithResize(<arg>)` (single argument).
        var resizeCalls = ifStmt.FalseStatement.DescendantsAndSelf.OfType<InvocationExpression>()
            .Where(inv => inv.Target is MemberReferenceExpression { MemberName: "AddWithResize" } &&
                          inv.Arguments.Count == 1)
            .ToList();
        if (resizeCalls.Count != 1)
            return false;

        var resizeCall = resizeCalls[0];
        var candidateTarget = ((MemberReferenceExpression)resizeCall.Target).Target;
        string listName = candidateTarget.ToString();
        if (string.IsNullOrEmpty(listName))
            return false;

        // True branch must assign `<list>._size = ...` and store into an indexer `<arr>[...] = ...`
        // (or a struct element field `<arr>[...].field = ...`).
        bool hasSizeAssign = ifStmt.TrueStatement.DescendantsAndSelf.OfType<AssignmentExpression>()
            .Any(ae => ae.Operator == AssignmentOperatorType.Assign &&
                       ae.Left is MemberReferenceExpression { MemberName: "_size" } l &&
                       l.Target.ToString() == listName);
        if (!hasSizeAssign)
            return false;

        bool hasIndexerAssign = ifStmt.TrueStatement.DescendantsAndSelf.OfType<AssignmentExpression>()
            .Any(ae => ae.Operator == AssignmentOperatorType.Assign &&
                       (ae.Left is IndexerExpression ||
                        ae.Left is MemberReferenceExpression { Target: IndexerExpression }));
        if (!hasIndexerAssign)
            return false;

        // Collect pure struct-field setup statements before `<list>.AddWithResize(item)` in FalseStatement
        // (e.g. `item.name = name; item.parameters = parameters;`).
        var arg = resizeCall.Arguments.First();
        if (ifStmt.FalseStatement is BlockStatement fb && arg is IdentifierExpression argId)
        {
            var collected = new List<Statement>();
            foreach (Statement stmt in fb.Statements)
            {
                if (stmt is ExpressionStatement { Expression: InvocationExpression inv } && inv == resizeCall)
                    break;
                if (stmt is ExpressionStatement
                    {
                        Expression: AssignmentExpression
                        {
                            Operator: AssignmentOperatorType.Assign,
                            Left: MemberReferenceExpression { Target: IdentifierExpression lhsId }
                        }
                    } && lhsId.Identifier == argId.Identifier)
                {
                    collected.Add(stmt);
                }
            }
            if (collected.Count > 0)
                setupStmts = collected;
        }

        listTarget = candidateTarget;
        addArg = arg;
        return true;
    }

    private static List<string> FindContinuationAliases(IfElseStatement ifStmt, string listName, BlockStatement body)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        IEnumerable<Statement> stmts = ifStmt.TrueStatement is BlockStatement tb
            ? tb.Statements
            : new[] { ifStmt.TrueStatement };
        foreach (Statement stmt in stmts)
        {
            if (stmt is not ExpressionStatement
                {
                    Expression: AssignmentExpression
                    {
                        Operator: AssignmentOperatorType.Assign,
                        Left: IdentifierExpression aliasId,
                        Right: var rhs
                    }
                })
                continue;
            if (rhs.ToString() != listName) continue;
            string aliasName = aliasId.Identifier;
            if (aliasName == listName || !seen.Add(aliasName)) continue;

            bool usedOutside = body.Descendants.OfType<IdentifierExpression>()
                .Any(id => id.Identifier == aliasName && !IsInside(id, ifStmt));
            if (usedOutside)
                result.Add(aliasName);
        }
        return result;
    }

    private static List<string> FindPostAddCountAliases(IfElseStatement ifStmt, string listName, BlockStatement body)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        if (ifStmt.FalseStatement == null) return result;
        IEnumerable<Statement> stmts = ifStmt.FalseStatement is BlockStatement fb
            ? fb.Statements
            : new[] { ifStmt.FalseStatement };
        foreach (Statement stmt in stmts)
        {
            if (stmt is not ExpressionStatement
                {
                    Expression: AssignmentExpression
                    {
                        Operator: AssignmentOperatorType.Assign,
                        Left: IdentifierExpression aliasId,
                        Right: MemberReferenceExpression { MemberName: "Count" } countMre
                    }
                })
                continue;
            if (countMre.Target.ToString() != listName) continue;
            string aliasName = aliasId.Identifier;
            if (!seen.Add(aliasName)) continue;

            bool usedOutside = body.Descendants.OfType<IdentifierExpression>()
                .Any(id => id.Identifier == aliasName && !IsInside(id, ifStmt));
            if (usedOutside)
                result.Add(aliasName);
        }
        return result;
    }

    private static bool IsInside(AstNode node, AstNode container)
    {
        for (AstNode? cur = node; cur != null; cur = cur.Parent)
            if (cur == container) return true;
        return false;
    }

    private static int CleanupFoldedListSetup(BlockStatement body, HashSet<string> foldedLists)
    {
        int removed = 0;

        // 1. Remove dead `<list>._version++`, `++<list>._version`, and `<list>._version = ...;` statements.
        foreach (ExpressionStatement es in body.Descendants.OfType<ExpressionStatement>().ToList())
        {
            if (IsFoldedListVersionStmt(es.Expression, foldedLists))
            {
                es.Remove();
                removed++;
            }
        }

        // 2. Collect local variables initialized from `<list>._items` for folded lists.
        var itemsVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (VariableDeclarationStatement vds in body.Descendants.OfType<VariableDeclarationStatement>())
        {
            if (vds.Variables.Count != 1) continue;
            VariableInitializer vi = vds.Variables.First();
            if (vi.Initializer is MemberReferenceExpression { MemberName: "_items" } itemsMre &&
                foldedLists.Contains(itemsMre.Target.ToString()))
            {
                itemsVars.Add(vi.Name);
            }
        }

        // 3. Unwrap `if (<itemsVar> != null) { ... }` guards whose itemsVar is no longer used inside the body,
        //    and remove dead `if (<itemsVar> == null)` / `if (!(<itemsVar> != null))` exit guards.
        bool unwrapped;
        do
        {
            unwrapped = false;
            foreach (IfElseStatement ifStmt in body.Descendants.OfType<IfElseStatement>().ToList())
            {
                if (ifStmt.FalseStatement != null || ifStmt.Parent is not BlockStatement parentBlock) continue;
                if (IsNullCheckOn(ifStmt.Condition, itemsVars) && IsSingleExitBlock(ifStmt.TrueStatement))
                {
                    ifStmt.Remove();
                    removed++;
                    unwrapped = true;
                    continue;
                }
                if (!IsNotNullCheckOn(ifStmt.Condition, itemsVars, out string? checkedVar)) continue;
                bool usedInside = ifStmt.TrueStatement.DescendantsAndSelf.OfType<IdentifierExpression>()
                    .Any(id => id.Identifier == checkedVar);
                if (usedInside) continue;

                var toInsert = ifStmt.TrueStatement is BlockStatement tb
                    ? tb.Statements.ToList()
                    : new List<Statement> { ifStmt.TrueStatement };
                Statement anchor = ifStmt;
                foreach (Statement s in toInsert)
                {
                    s.Remove();
                    parentBlock.Statements.InsertAfter(anchor, s);
                    anchor = s;
                }
                ifStmt.Remove();
                removed++;
                unwrapped = true;
            }
        }
        while (unwrapped);

        // 4. Fixed-point prune dead single-variable local declarations whose initializer is provably pure.
        bool pruned;
        do
        {
            pruned = false;
            foreach (VariableDeclarationStatement vds in body.Descendants.OfType<VariableDeclarationStatement>().ToList())
            {
                if (vds.Variables.Count != 1) continue;
                VariableInitializer vi = vds.Variables.First();
                string name = vi.Name;
                if (vi.Initializer != null && !IsPureDeadListInitializer(vi.Initializer, foldedLists, itemsVars))
                    continue;

                // Ensure no shadowed declaration shares this name in the same body.
                int declCount = body.Descendants.OfType<VariableInitializer>().Count(v => v.Name == name);
                if (declCount != 1) continue;

                bool hasAnyRef = body.Descendants.OfType<IdentifierExpression>()
                    .Any(id => id.Identifier == name);
                if (hasAnyRef) continue;

                vds.Remove();
                removed++;
                pruned = true;
            }
        }
        while (pruned);

        return removed;
    }

    private static bool IsFoldedListVersionStmt(Expression expr, HashSet<string> foldedLists)
    {
        if (expr is UnaryOperatorExpression
            {
                Operator: UnaryOperatorType.PostIncrement or UnaryOperatorType.Increment,
                Expression: MemberReferenceExpression { MemberName: "_version" } uMre
            })
            return foldedLists.Contains(uMre.Target.ToString());

        if (expr is AssignmentExpression
            {
                Operator: AssignmentOperatorType.Assign,
                Left: MemberReferenceExpression { MemberName: "_version" } aMre
            })
            return foldedLists.Contains(aMre.Target.ToString());

        return false;
    }

    private static bool IsNullCheckOn(Expression cond, HashSet<string> itemsVars)
    {
        if (cond is UnaryOperatorExpression { Operator: UnaryOperatorType.Not } notExpr)
        {
            Expression inner = notExpr.Expression;
            while (inner is ParenthesizedExpression p) inner = p.Expression;
            return IsNotNullCheckOn(inner, itemsVars, out _);
        }
        if (cond is BinaryOperatorExpression { Operator: BinaryOperatorType.Equality } bin)
        {
            if (bin.Left is IdentifierExpression lId && bin.Right is NullReferenceExpression && itemsVars.Contains(lId.Identifier))
                return true;
            if (bin.Right is IdentifierExpression rId && bin.Left is NullReferenceExpression && itemsVars.Contains(rId.Identifier))
                return true;
        }
        return false;
    }

    private static bool IsSingleExitBlock(Statement stmt)
    {
        Statement single = stmt;
        if (stmt is BlockStatement b)
        {
            if (b.Statements.Count != 1) return false;
            single = b.Statements.First();
        }
        return single is ThrowStatement or BreakStatement or ContinueStatement or ReturnStatement;
    }

    private static bool IsNotNullCheckOn(Expression cond, HashSet<string> itemsVars, out string? checkedVar)
    {
        checkedVar = null;
        if (cond is not BinaryOperatorExpression { Operator: BinaryOperatorType.InEquality } bin)
            return false;
        if (bin.Left is IdentifierExpression lId && bin.Right is NullReferenceExpression && itemsVars.Contains(lId.Identifier))
        {
            checkedVar = lId.Identifier;
            return true;
        }
        if (bin.Right is IdentifierExpression rId && bin.Left is NullReferenceExpression && itemsVars.Contains(rId.Identifier))
        {
            checkedVar = rId.Identifier;
            return true;
        }
        return false;
    }

    private static bool IsPureDeadListInitializer(
        Expression expr,
        HashSet<string> foldedLists,
        HashSet<string> itemsVars)
    {
        return expr switch
        {
            NullReferenceExpression or PrimitiveExpression or IdentifierExpression => true,
            CastExpression cast => IsPureDeadListInitializer(cast.Expression, foldedLists, itemsVars),
            ParenthesizedExpression paren => IsPureDeadListInitializer(paren.Expression, foldedLists, itemsVars),
            UnaryOperatorExpression unary => IsPureDeadListInitializer(unary.Expression, foldedLists, itemsVars),
            BinaryOperatorExpression bin => bin.Left != null && bin.Right != null &&
                                            IsPureDeadListInitializer(bin.Left, foldedLists, itemsVars) &&
                                            IsPureDeadListInitializer(bin.Right, foldedLists, itemsVars),
            MemberReferenceExpression mre when mre.MemberName is "_items" or "_version" or "_size" or "Count" or "Length" =>
                foldedLists.Contains(mre.Target.ToString()) || itemsVars.Contains(mre.Target.ToString()),
            _ => false,
        };
    }

    /// <summary>
    /// Folds the exact AST shape of <c>List&lt;T&gt;.Clear()</c> that survived IL-level folding
    /// (for example when IL2CPP scheduled instructions around <c>_version++</c> or <c>_size = 0</c>).
    /// </summary>
    private static int RewriteListClears(AstNode tree)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 1 < stmts.Count; i++)
            {
                // Pattern: list._version++; if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) { int c = list.Count; list._size = 0; if (c >= 1) Array.Clear(list._items, 0, c); } else { list._size = 0; }
                if (stmts[i] is not ExpressionStatement
                    {
                        Expression: UnaryOperatorExpression
                        {
                            Operator: UnaryOperatorType.PostIncrement or UnaryOperatorType.Increment,
                            Expression: MemberReferenceExpression { MemberName: "_version", Target: var listTarget }
                        }
                    })
                {
                    continue;
                }

                if (stmts[i + 1] is IfElseStatement ifStmt &&
                    ifStmt.Condition.DescendantsAndSelf.OfType<MemberReferenceExpression>()
                        .Any(m => m.MemberName == "IsReferenceOrContainsReferences"))
                {
                    string name = listTarget.ToString();
                    if (HasSizeZeroAssignment(ifStmt.TrueStatement, name) &&
                        HasArrayClearOnItems(ifStmt.TrueStatement, name) &&
                        HasSizeZeroAssignment(ifStmt.FalseStatement, name))
                    {
                        stmts[i].ReplaceWith(new ExpressionStatement(
                            new InvocationExpression(
                                new MemberReferenceExpression(listTarget.Clone(), "Clear"))));
                        stmts[i + 1].Remove();
                        count++;
                        stmts = block.Statements.ToList();
                        continue;
                    }
                }
            }
            // Standalone inlined List<T>.Clear() without an adjacent `_version++` (e.g. StarterKitOfferPresentation.cs):
            //   if (RuntimeHelpers.IsReferenceOrContainsReferences<T>()) { ... list._size = 0; ... Array.Clear(list._items, 0, c); } else { list._size = 0; }
            stmts = block.Statements.ToList();
            for (int i = 0; i < stmts.Count; i++)
            {
                if (stmts[i] is not IfElseStatement ifStmt ||
                    !ifStmt.Condition.DescendantsAndSelf.OfType<MemberReferenceExpression>()
                        .Any(m => m.MemberName == "IsReferenceOrContainsReferences"))
                    continue;
                var sizeWrite = ifStmt.FalseStatement?.DescendantsAndSelf.OfType<AssignmentExpression>().FirstOrDefault(ae =>
                    ae.Operator == AssignmentOperatorType.Assign &&
                    ae.Left is MemberReferenceExpression { MemberName: "_size" } &&
                    ae.Right is PrimitiveExpression { Value: 0 });
                if (sizeWrite?.Left is not MemberReferenceExpression { Target: var listTarget }) continue;
                string name = listTarget.ToString();
                if (HasSizeZeroAssignment(ifStmt.TrueStatement, name) &&
                    HasArrayClearOnItems(ifStmt.TrueStatement, name))
                {
                    stmts[i].ReplaceWith(new ExpressionStatement(
                        new InvocationExpression(
                            new MemberReferenceExpression(listTarget.Clone(), "Clear"))));
                    count++;
                }
            }
        }
        return count;
    }

    private static bool HasSizeZeroAssignment(Statement? stmt, string listName) =>
        stmt != null && stmt.DescendantsAndSelf.OfType<AssignmentExpression>().Any(ae =>
            ae.Operator == AssignmentOperatorType.Assign &&
            ae.Left is MemberReferenceExpression { MemberName: "_size" } l &&
            l.Target.ToString() == listName &&
            ae.Right is PrimitiveExpression { Value: 0 });

    private static bool HasArrayClearOnItems(Statement? stmt, string listName) =>
        stmt != null && stmt.DescendantsAndSelf.OfType<InvocationExpression>().Any(inv =>
            inv.Target is MemberReferenceExpression { MemberName: "Clear" } m &&
            m.Target.ToString() is "Array" or "System.Array" or "global::System.Array" &&
            inv.Arguments.Count >= 1 &&
            inv.Arguments.First() is MemberReferenceExpression { MemberName: "_items" } items &&
            items.Target.ToString() == listName);

    /// <summary>
    /// Replaces UniTask's decompiled <c>AsyncUniTaskMethodBuilder</c> internal return block
    /// (<c>runnerPromise</c> / <c>ex</c> / <c>result</c>) with the exact public property
    /// <c>return &lt;stateMachine&gt;.__t__builder.Task;</c>.

    private static int RewriteLambdaAttributes(AstNode tree)
    {
        int count = 0;
        foreach (LambdaExpression lambda in tree.Descendants.OfType<LambdaExpression>().ToList())
        {
            foreach (AttributeSection sec in lambda.Attributes.ToList())
            {
                bool onlyCompilerGen = sec.Attributes.Count > 0 && sec.Attributes.All(a =>
                {
                    string n = a.Type.ToString();
                    return n.Contains("AsyncStateMachine", StringComparison.Ordinal) ||
                           n.Contains("IteratorStateMachine", StringComparison.Ordinal) ||
                           n.Contains("DebuggerStepThrough", StringComparison.Ordinal);
                });
                if (onlyCompilerGen)
                {
                    sec.Remove();
                    count++;
                }
            }
        }
        return count;
    }

    /// <summary>
    /// Rewrites internal <c>System.Linq.EmptyEnumerable&lt;T&gt;.Instance</c> (<c>CS0234</c>)
    /// to <c>global::System.Linq.Enumerable.Empty&lt;T&gt;()</c>.
    /// </summary>
    private static int RewriteEmptyEnumerables(AstNode tree)
    {
        int count = 0;
        foreach (MemberReferenceExpression mre in tree.Descendants.OfType<MemberReferenceExpression>().ToList())
        {
            if (mre.MemberName != "Instance") continue;
            if (mre.Target is not TypeReferenceExpression tre) continue;
            MemberType? mt = tre.Type as MemberType;
            if (mt == null || mt.MemberName != "EmptyEnumerable" || mt.TypeArguments.Count != 1) continue;
            if (mt.Target.ToString() is not ("System.Linq" or "global::System.Linq")) continue;
            AstType elemType = mt.TypeArguments.First().Clone();
            var enumerableType = new TypeReferenceExpression(BuildGlobalType("System", "Linq", "Enumerable"));
            var emptyMethod = new MemberReferenceExpression(enumerableType, "Empty", elemType);
            mre.ReplaceWith(new InvocationExpression(emptyMethod));
            count++;
        }
        return count;
    }

    private static bool IsExceptionType(IType? type)
    {
        for (IType? cur = type; cur != null; cur = cur.DirectBaseTypes.FirstOrDefault(b => b.Kind == TypeKind.Class))
        {
            if (cur.FullName == "System.Exception") return true;
        }
        return false;
    }

    /// <summary>
    /// Qualifies common Unity/BCL/UniTask <c>CS0104</c> ambiguous references when both
    /// colliding namespaces are imported in the same file.
    /// </summary>
    private static int DisambiguateUnityTypes(AstNode tree)
    {
        var usings = new HashSet<string>(StringComparer.Ordinal);
        foreach (UsingDeclaration u in tree.Descendants.OfType<UsingDeclaration>())
            usings.Add(u.Namespace);

        int count = 0;

        if (usings.Contains("UnityEngine") && usings.Contains("System.Diagnostics"))
        {
            foreach (IdentifierExpression id in tree.Descendants.OfType<IdentifierExpression>().ToList())
            {
                if (id.Identifier != "Debug") continue;
                if (id.Parent is MemberReferenceExpression mre && mre.Target == id)
                {
                    id.ReplaceWith(new TypeReferenceExpression(BuildGlobalType("UnityEngine", "Debug")));
                    count++;
                }
            }
            foreach (SimpleType st in tree.Descendants.OfType<SimpleType>().ToList())
            {
                if (st.Identifier != "Debug" || st.TypeArguments.Count != 0) continue;
                if (st.Parent is MemberType mt && mt.MemberName == "Debug") continue;
                st.ReplaceWith(BuildGlobalType("UnityEngine", "Debug"));
                count++;
            }
        }

        // Rewrite internal BCL comparer class names (CS0234) to public System.StringComparer.
        foreach (MemberType mt in tree.Descendants.OfType<MemberType>().ToList())
        {
            if (mt.MemberName is "OrdinalCaseSensitiveComparer" or "OrdinalIgnoreCaseComparer" or "CultureAwareComparer" or "OrdinalComparer" &&
                mt.Target.ToString() is "System" or "global::System")
            {
                mt.ReplaceWith(BuildGlobalType("System", "StringComparer"));
                count++;
            }
        }

        if (usings.Contains("Cysharp.Threading.Tasks") && usings.Contains("System.Runtime.CompilerServices"))
        {
            foreach (SimpleType st in tree.Descendants.OfType<SimpleType>().ToList())
            {
                if (st.Identifier != "YieldAwaitable" || st.TypeArguments.Count != 0) continue;
                // Only skip when it's the *member* of a qualified type (e.g. System.Runtime.CompilerServices.YieldAwaitable),
                // NOT when it's the *target* (e.g. YieldAwaitable.Awaiter).
                if (st.Parent is MemberType mt && mt.MemberName == "YieldAwaitable") continue;
                st.ReplaceWith(BuildGlobalType("Cysharp", "Threading", "Tasks", "YieldAwaitable"));
                count++;
            }
        }

        if (usings.Contains("UnityEngine") && usings.Contains("System.Threading"))
        {
            foreach (SimpleType st in tree.Descendants.OfType<SimpleType>().ToList())
            {
                if (st.Identifier != "ThreadPriority" || st.TypeArguments.Count != 0) continue;
                if (st.Parent is MemberType mt && mt.MemberName == "ThreadPriority") continue;
                st.ReplaceWith(BuildGlobalType("UnityEngine", "ThreadPriority"));
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Restores <c>RuntimeHelpers.InitializeArray(arr, __ldtoken(&lt;PrivateImplementationDetails&gt;.HASH))</c>
    /// directly from the PE <c>InitialValue</c> RVA bytes into exact typed C# array initializers
    /// (preserving 100% of original lookup tables and clearing <c>_PrivateImplementationDetails_</c>/<c>__ldtoken</c> errors).
    /// </summary>
    private static int RewriteRvaArrayInitializers(AstNode tree, IReadOnlyDictionary<string, byte[]> rvaFields)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 1 < stmts.Count; i++)
            {
                // Match: RuntimeHelpers.InitializeArray(arr, __ldtoken(<PrivateImplementationDetails>.HASH));
                if (stmts[i + 1] is not ExpressionStatement
                    {
                        Expression: InvocationExpression
                        {
                            Target: MemberReferenceExpression { MemberName: "InitializeArray" } initMre,
                            Arguments: var initArgs,
                        }
                    } || initArgs.Count != 2)
                    continue;
                if (!initMre.Target.ToString().EndsWith("RuntimeHelpers", StringComparison.Ordinal)) continue;
                var ia = initArgs.ToList();
                if (ia[0] is not IdentifierExpression arrId) continue;
                if (ia[1] is not InvocationExpression
                    {
                        Target: IdentifierExpression { Identifier: "__ldtoken" },
                        Arguments.Count: 1,
                    } ldTok)
                    continue;
                string fieldRef = ldTok.Arguments.First().ToString();
                int dot = fieldRef.LastIndexOf('.');
                if (dot < 0 || !fieldRef.Contains("PrivateImplementationDetails", StringComparison.Ordinal)) continue;
                string fieldName = fieldRef[(dot + 1)..];
                if (!rvaFields.TryGetValue(fieldName, out byte[]? bytes)) continue;

                // Find the preceding `T[] arr = new T[N];` or `arr = new T[N];`.
                ArrayCreateExpression? ace = null;
                if (stmts[i] is VariableDeclarationStatement { Variables.Count: 1 } vds &&
                    vds.Variables.First().Name == arrId.Identifier &&
                    vds.Variables.First().Initializer is ArrayCreateExpression ace1)
                    ace = ace1;
                else if (stmts[i] is ExpressionStatement
                    {
                        Expression: AssignmentExpression { Left: IdentifierExpression lId, Right: ArrayCreateExpression ace2 }
                    } && lId.Identifier == arrId.Identifier)
                    ace = ace2;
                if (ace == null || ace.Initializer is { Elements.Count: > 0 }) continue;
                string elemType = ace.Type?.ToString() ?? "";
                ArrayInitializerExpression? init = BuildTypedArrayInitializer(elemType, bytes);
                if (init == null) continue;
                ace.Arguments.Clear();
                if (ace.AdditionalArraySpecifiers.Count == 0)
                    ace.AdditionalArraySpecifiers.Add(new ArraySpecifier());
                ace.Initializer = init;
                stmts[i + 1].Remove();
                count++;
                stmts = block.Statements.ToList();
                i = Math.Max(-1, i - 1);
            }
        }
        return count;
    }

    private static ArrayInitializerExpression? BuildTypedArrayInitializer(string elemType, byte[] bytes)
    {
        var init = new ArrayInitializerExpression();
        string norm = elemType.Replace("global::", "").Replace("System.", "");
        switch (norm)
        {
            case "byte" or "Byte":
                foreach (byte b in bytes) init.Elements.Add(new PrimitiveExpression(b));
                return init;
            case "sbyte" or "SByte":
                foreach (byte b in bytes) init.Elements.Add(new PrimitiveExpression((sbyte)b));
                return init;
            case "bool" or "Boolean":
                foreach (byte b in bytes) init.Elements.Add(new PrimitiveExpression(b != 0));
                return init;
            case "short" or "Int16":
                if (bytes.Length % 2 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 2)
                    init.Elements.Add(new PrimitiveExpression(BitConverter.ToInt16(bytes, i)));
                return init;
            case "ushort" or "UInt16":
                if (bytes.Length % 2 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 2)
                    init.Elements.Add(new PrimitiveExpression(BitConverter.ToUInt16(bytes, i)));
                return init;
            case "char" or "Char":
                if (bytes.Length % 2 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 2)
                    init.Elements.Add(new PrimitiveExpression(BitConverter.ToChar(bytes, i)));
                return init;
            case "int" or "Int32":
                if (bytes.Length % 4 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 4)
                    init.Elements.Add(new PrimitiveExpression(BitConverter.ToInt32(bytes, i)));
                return init;
            case "uint" or "UInt32":
                if (bytes.Length % 4 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 4)
                    init.Elements.Add(new PrimitiveExpression(BitConverter.ToUInt32(bytes, i)));
                return init;
            case "long" or "Int64":
                if (bytes.Length % 8 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 8)
                    init.Elements.Add(new PrimitiveExpression(BitConverter.ToInt64(bytes, i)));
                return init;
            case "ulong" or "UInt64":
                if (bytes.Length % 8 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 8)
                    init.Elements.Add(new PrimitiveExpression(BitConverter.ToUInt64(bytes, i)));
                return init;
            case "float" or "Single":
                if (bytes.Length % 4 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 4)
                {
                    float f = BitConverter.ToSingle(bytes, i);
                    if (float.IsNaN(f))
                        init.Elements.Add(new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("float")), "NaN"));
                    else if (float.IsPositiveInfinity(f))
                        init.Elements.Add(new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("float")), "PositiveInfinity"));
                    else if (float.IsNegativeInfinity(f))
                        init.Elements.Add(new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("float")), "NegativeInfinity"));
                    else
                        init.Elements.Add(new PrimitiveExpression(f));
                }
                return init;
            case "double" or "Double":
                if (bytes.Length % 8 != 0) return null;
                for (int i = 0; i < bytes.Length; i += 8)
                {
                    double d = BitConverter.ToDouble(bytes, i);
                    if (double.IsNaN(d))
                        init.Elements.Add(new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("double")), "NaN"));
                    else if (double.IsPositiveInfinity(d))
                        init.Elements.Add(new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("double")), "PositiveInfinity"));
                    else if (double.IsNegativeInfinity(d))
                        init.Elements.Add(new MemberReferenceExpression(new TypeReferenceExpression(new PrimitiveType("double")), "NegativeInfinity"));
                    else
                        init.Elements.Add(new PrimitiveExpression(d));
                }
                return init;
            default:
                return null;
        }
    }

    /// <summary>
    /// Converts <c>ref float x = ref __Rewind.Unset&lt;float&gt;.Value;</c> locals that are assigned
    /// <c>ref Vector3.&lt;prop&gt;.&lt;coord&gt;</c> (illegal <c>CS1612</c> because <c>Vector3.up</c> etc. return copies)
    /// into plain value locals when <c>x</c> is never assigned through as a ref target.

    private static int PromoteSameFileNestedPrivateMembers(AstNode tree)
    {
        var declByEntity = new Dictionary<IMember, EntityDeclaration>();
        var nestedTypes = new HashSet<ITypeDefinition>();
        foreach (TypeDeclaration td in tree.Descendants.OfType<TypeDeclaration>())
        {
            if (td.Parent is TypeDeclaration && td.GetSymbol() is ITypeDefinition ntd)
                nestedTypes.Add(ntd);
        }
        if (nestedTypes.Count == 0) return 0;

        foreach (EntityDeclaration ed in tree.Descendants.OfType<EntityDeclaration>())
        {
            if (!ed.HasModifier(Modifiers.Private)) continue;
            if (ed.GetSymbol() is IMember mem && mem.DeclaringTypeDefinition != null && nestedTypes.Contains(mem.DeclaringTypeDefinition))
                declByEntity[mem] = ed;
            else if (ed is FieldDeclaration fd && fd.Variables.Count == 1 &&
                     fd.Variables.First().GetSymbol() is IMember fmem &&
                     fmem.DeclaringTypeDefinition != null && nestedTypes.Contains(fmem.DeclaringTypeDefinition))
                declByEntity[fmem] = ed;
        }
        if (declByEntity.Count == 0) return 0;

        int count = 0;
        var promoted = new HashSet<EntityDeclaration>();
        foreach (AstNode node in tree.Descendants)
        {
            IMember? mem = null;
            if (node is MemberReferenceExpression or IdentifierExpression)
            {
                var rr = node.GetResolveResult();
                if (rr is MemberResolveResult mrr) mem = mrr.Member;
                else if (rr is InvocationResolveResult irr) mem = irr.Member;
            }
            else if (node is InvocationExpression)
            {
                if (node.GetResolveResult() is InvocationResolveResult irr) mem = irr.Member;
            }
            if (mem == null) continue;
            IMember key = mem.MemberDefinition ?? mem;
            if (!declByEntity.TryGetValue(key, out EntityDeclaration? ed) || promoted.Contains(ed)) continue;
            TypeDeclaration? refOwner = node.Ancestors.OfType<TypeDeclaration>().FirstOrDefault();
            TypeDeclaration? declOwner = ed.Ancestors.OfType<TypeDeclaration>().FirstOrDefault();
            if (refOwner == null || declOwner == null) continue;
            // Already accessible if reference is inside the declaring type (or nested inside it).
            if (refOwner == declOwner || refOwner.Ancestors.OfType<TypeDeclaration>().Contains(declOwner)) continue;
            ed.Modifiers = (ed.Modifiers & ~Modifiers.Private) | Modifiers.Internal;
            promoted.Add(ed);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Replaces uninitialized struct-padding writes (<c>s.__rewind_native_padding_0034_u4 = (uint)__Rewind.Opaque&lt;int&gt;("__undefined()")</c>)
    /// with <c>0</c>. Compiler-inserted padding bytes have no source value and leaving <c>__undefined()</c>
    /// throws <c>NotSupportedException</c> at runtime whenever the struct is constructed or stepped.
}

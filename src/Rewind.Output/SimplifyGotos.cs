using ICSharpCode.Decompiler.CSharp.Syntax;

namespace Rewind.Output;

/// <summary>
/// Eliminates redundant <c>goto</c> statements and dead labels per C# callable scope
/// without altering control flow, exception handling, variable scoping, or evaluation order.
///
/// Transformations applied to a fixed point within each callable body:
/// 1. Chain forwarding: <c>goto L1</c> where <c>L1: goto L2;</c> becomes <c>goto L2;</c>
///    within the same enclosing EH scope.
/// 2. Terminator inlining: <c>goto L</c> targeting <c>return;</c>, pure <c>return expr;</c>,
///    pure <c>throw new T();</c>, <c>break;</c>, or <c>continue;</c> inside matching EH
///    (and loop/switch) scopes is replaced with a clone of the terminator.
/// 3. Fallthrough removal: <c>goto L;</c> whose next normal-flow statement is <c>L:</c>
///    (walking out of enclosing <c>if</c>/<c>else</c>/plain blocks, never crossing loops,
///    <c>switch</c>, or EH/<c>using</c>/<c>lock</c>/<c>fixed</c> boundaries) is deleted.
/// 4. Forward-skip inversion: <c>if (cond) { goto L; } s1..sk; L:</c> (when <c>s1..sk</c>
///    contains no labels and declares no locals used after <c>L:</c>) becomes
///    <c>if (!cond) { s1..sk; } L:</c>.
/// 5. Two-statement terminator inlining: <c>goto L;</c> (up to 4 uses) targeting
///    <c>simpleAssign; terminator;</c> in the same EH/loop scope is inlined.
/// 6. Dead-label removal &amp; empty-<c>else</c> cleanup.
/// </summary>
internal static class SimplifyGotos
{
    private const int MaxRounds = 16;
    private const int MaxInvertNestingDepth = 12;
    private const int MaxTwoStatementInlineUses = 4;

    public static int Apply(AstNode tree)
    {
        int removed = 0;
        foreach (BlockStatement body in CallableBodies(tree))
        {
            var localNames = CollectCallableParameterNames(body);
            for (int round = 0; round < MaxRounds; round++)
            {
                int changed = 0;
                var labels = new Dictionary<string, LabelStatement>(StringComparer.Ordinal);
                var gotos = new List<GotoStatement>();
                CollectInCallable(body, labels, gotos);
                if (labels.Count == 0 && gotos.Count == 0) break;

                // 1. Goto chaining: L1: goto L2;
                var chain = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (name, label) in labels)
                {
                    if (NextStatement(label) is GotoStatement nextGoto &&
                        nextGoto.Label is { } nextTarget &&
                        !string.Equals(nextTarget, name, StringComparison.Ordinal) &&
                        labels.TryGetValue(nextTarget, out LabelStatement? targetLabel) &&
                        SameEhScope(label, targetLabel, body))
                    {
                        chain[name] = nextTarget;
                    }
                }
                if (chain.Count != 0)
                {
                    foreach (GotoStatement g in gotos)
                    {
                        if (g.Label is not { } startLabel) continue;
                        string current = startLabel;
                        var seen = new HashSet<string>(StringComparer.Ordinal) { current };
                        while (chain.TryGetValue(current, out string? next) && seen.Add(next))
                        {
                            if (labels.TryGetValue(next, out LabelStatement? dst) && SameEhScope(g, dst, body))
                                current = next;
                            else
                                break;
                        }
                        if (!string.Equals(current, startLabel, StringComparison.Ordinal))
                        {
                            g.Label = current;
                            changed++;
                        }
                    }
                }

                // 2. Fallthrough removal (walk out of plain/if/else blocks, never loops/switch/EH).
                foreach (GotoStatement g in gotos.ToList())
                {
                    if (g.Parent == null || g.Label is not { } targetName) continue;
                    if (!IsFallthroughTo(g, targetName, body)) continue;
                    if (g.Parent is BlockStatement)
                        g.Remove();
                    else
                        g.ReplaceWith(new BlockStatement());
                    gotos.Remove(g);
                    changed++;
                }

                // 3. Terminator inlining: return, pure return expr, pure throw, break, continue,
                //    plus short 2-statement (simpleAssign; terminator) tails with <= 4 references.
                var useCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (GotoStatement g in gotos)
                    if (g.Parent != null && g.Label is { } ul)
                        useCounts[ul] = useCounts.GetValueOrDefault(ul) + 1;

                foreach (GotoStatement g in gotos.ToList())
                {
                    if (g.Parent == null || g.Label is not { } targetName) continue;
                    if (!labels.TryGetValue(targetName, out LabelStatement? label)) continue;
                    if (NextStatement(label) is not Statement target) continue;
                    if (!SameEhScope(g, label, body)) continue;

                    if (CanInlineTerminator(target, g, label, body, localNames))
                    {
                        g.ReplaceWith((Statement)target.Clone());
                        gotos.Remove(g);
                        changed++;
                        continue;
                    }

                    if (useCounts.GetValueOrDefault(targetName) <= MaxTwoStatementInlineUses &&
                        target is ExpressionStatement { Expression: AssignmentExpression assign } &&
                        IsSafePureExpr(assign, g, label, body, localNames, allowUnshadowedFields: false) &&
                        NextStatement(target) is Statement second &&
                        CanInlineTerminator(second, g, label, body, localNames))
                    {
                        if (g.Parent is BlockStatement parentBlock)
                        {
                            parentBlock.Statements.InsertBefore(g, (Statement)target.Clone());
                            g.ReplaceWith((Statement)second.Clone());
                        }
                        else
                        {
                            var block = new BlockStatement();
                            block.Statements.Add((Statement)target.Clone());
                            block.Statements.Add((Statement)second.Clone());
                            g.ReplaceWith(block);
                        }
                        gotos.Remove(g);
                        changed++;
                    }
                }

                // 3b. Invert simple forward-skip guards: if (cond) { goto L; } s1..sk; L:
                changed += InvertForwardSkips(body);

                // 4. Remove empty else {} blocks created by fallthrough removal.
                foreach (IfElseStatement ifStmt in DescendantsInCallable<IfElseStatement>(body).ToList())
                {
                    if (ifStmt.FalseStatement is BlockStatement { Statements.Count: 0 } emptyElse)
                    {
                        emptyElse.Remove();
                        changed++;
                    }
                }

                // 5. Remove unreferenced labels.
                var referenced = new HashSet<string>(StringComparer.Ordinal);
                foreach (GotoStatement g in gotos)
                    if (g.Parent != null && g.Label is { } lbl)
                        referenced.Add(lbl);
                foreach (var (name, label) in labels)
                {
                    if (label.Parent != null && !referenced.Contains(name))
                    {
                        label.Remove();
                        changed++;
                    }
                }

                removed += changed;
                if (changed == 0) break;
            }
        }
        return removed;
    }

    private static IEnumerable<BlockStatement> CallableBodies(AstNode tree)
    {
        foreach (AstNode node in tree.Descendants)
        {
            BlockStatement? body = node switch
            {
                MethodDeclaration { Body: { } mb } => mb,
                ConstructorDeclaration { Body: { } cb } => cb,
                DestructorDeclaration { Body: { } db } => db,
                OperatorDeclaration { Body: { } ob } => ob,
                Accessor { Body: { } ab } => ab,
                AnonymousMethodExpression { Body: { } amb } => amb,
                LambdaExpression { Body: BlockStatement lb } => lb,
                LocalFunctionDeclarationStatement { Declaration.Body: { } lfb } => lfb,
                _ => null,
            };
            if (body != null) yield return body;
        }
    }

    private static bool IsNestedCallable(AstNode node) =>
        node is AnonymousMethodExpression or LambdaExpression or LocalFunctionDeclarationStatement;

    private static void CollectInCallable(
        AstNode root,
        Dictionary<string, LabelStatement> labels,
        List<GotoStatement> gotos)
    {
        void Walk(AstNode node)
        {
            for (AstNode? child = node.FirstChild; child != null; child = child.NextSibling)
            {
                if (IsNestedCallable(child)) continue;
                if (child is LabelStatement { Label: { } name } label) labels[name] = label;
                else if (child is GotoStatement g) gotos.Add(g);
                else Walk(child);
            }
        }
        Walk(root);
    }

    private static IEnumerable<T> DescendantsInCallable<T>(AstNode root) where T : AstNode
    {
        var result = new List<T>();
        void Walk(AstNode node)
        {
            for (AstNode? child = node.FirstChild; child != null; child = child.NextSibling)
            {
                if (IsNestedCallable(child)) continue;
                if (child is T match) result.Add(match);
                Walk(child);
            }
        }
        Walk(root);
        return result;
    }

    private static HashSet<string> CollectCallableParameterNames(BlockStatement body)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<ParameterDeclaration> parameters = body.Parent switch
        {
            MethodDeclaration m => m.Parameters,
            ConstructorDeclaration c => c.Parameters,
            OperatorDeclaration o => o.Parameters,
            AnonymousMethodExpression am => am.Parameters,
            LambdaExpression l => l.Parameters,
            _ => [],
        };
        foreach (ParameterDeclaration p in parameters)
            if (!string.IsNullOrEmpty(p.Name)) names.Add(p.Name);
        if (body.Parent is MethodDeclaration { Parent: LocalFunctionDeclarationStatement } lf)
            foreach (ParameterDeclaration p in lf.Parameters)
                if (!string.IsNullOrEmpty(p.Name)) names.Add(p.Name);
        if (body.Parent is Accessor)
            names.Add("value");
        return names;
    }

    private static Statement? NextStatement(AstNode node)
    {
        for (AstNode? sib = node.NextSibling; sib != null; sib = sib.NextSibling)
            if (sib is Statement s) return s;
        return null;
    }

    private static bool IsFallthroughTo(GotoStatement g, string targetLabel, BlockStatement root)
    {
        AstNode? current = g;
        while (current != null && !ReferenceEquals(current, root))
        {
            Statement? next = NextStatement(current);
            if (next != null)
            {
                // Skip past adjacent unreferenced-or-referenced label chains directly to targetLabel.
                Statement? cursor = next;
                while (cursor is LabelStatement lbl)
                {
                    if (string.Equals(lbl.Label, targetLabel, StringComparison.Ordinal))
                        return true;
                    cursor = NextStatement(lbl);
                }
                return false;
            }

            AstNode? parent = current.Parent;
            if (parent is BlockStatement block)
            {
                if (ReferenceEquals(block, root)) return false;
                if (block.Parent is IfElseStatement ifStmt &&
                    (ReferenceEquals(ifStmt.TrueStatement, block) || ReferenceEquals(ifStmt.FalseStatement, block)))
                {
                    current = ifStmt;
                    continue;
                }
                if (block.Parent is BlockStatement)
                {
                    current = block;
                    continue;
                }
                return false;
            }
            return false;
        }
        return false;
    }

    private static bool SameEhScope(AstNode a, AstNode b, BlockStatement root)
    {
        var sa = EhAncestors(a, root);
        var sb = EhAncestors(b, root);
        if (sa.Count != sb.Count) return false;
        for (int i = 0; i < sa.Count; i++)
            if (!ReferenceEquals(sa[i], sb[i])) return false;
        return true;
    }

    private static List<AstNode> EhAncestors(AstNode node, BlockStatement root)
    {
        var list = new List<AstNode>();
        for (AstNode? cur = node; cur != null && !ReferenceEquals(cur, root); cur = cur.Parent)
        {
            if (cur.Parent is TryCatchStatement or UsingStatement or LockStatement or FixedStatement or CheckedStatement or UncheckedStatement)
                list.Add(cur);
        }
        return list;
    }

    private static AstNode? EnclosingBreakTarget(AstNode node, BlockStatement root)
    {
        for (AstNode? cur = node.Parent; cur != null && !ReferenceEquals(cur, root); cur = cur.Parent)
            if (cur is WhileStatement or DoWhileStatement or ForStatement or ForeachStatement or SwitchStatement)
                return cur;
        return null;
    }

    private static AstNode? EnclosingContinueTarget(AstNode node, BlockStatement root)
    {
        for (AstNode? cur = node.Parent; cur != null && !ReferenceEquals(cur, root); cur = cur.Parent)
            if (cur is WhileStatement or DoWhileStatement or ForStatement or ForeachStatement)
                return cur;
        return null;
    }

    private static bool CanInlineTerminator(
        Statement target, GotoStatement g, LabelStatement label,
        BlockStatement root, HashSet<string> parameters)
    {
        switch (target)
        {
            case ReturnStatement ret:
                return ret.Expression == null || IsSafePureExpr(ret.Expression, g, label, root, parameters, allowUnshadowedFields: true);
            case ThrowStatement thr:
                return thr.Expression is ObjectCreateExpression { Arguments.Count: 0, Initializer: null } ||
                       (thr.Expression is IdentifierExpression tid && IsSafePureExpr(tid, g, label, root, parameters, allowUnshadowedFields: false));
            case BreakStatement:
                return EnclosingBreakTarget(g, root) is { } bt && ReferenceEquals(bt, EnclosingBreakTarget(label, root));
            case ContinueStatement:
                return EnclosingContinueTarget(g, root) is { } ct && ReferenceEquals(ct, EnclosingContinueTarget(label, root));
            default:
                return false;
        }
    }

    private static bool IsSafePureExpr(
        Expression expr, GotoStatement g, LabelStatement label,
        BlockStatement root, HashSet<string> parameters, bool allowUnshadowedFields)
    {
        var gBlocks = EnclosingBlocks(g, root);
        var lBlocks = EnclosingBlocks(label, root);
        var commonBlocks = new HashSet<BlockStatement>(gBlocks);
        commonBlocks.IntersectWith(lBlocks);

        bool IdentOk(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (BlockStatement b in gBlocks)
                if (!commonBlocks.Contains(b) && BlockDeclares(b, name))
                    return false;
            foreach (BlockStatement b in lBlocks)
                if (!commonBlocks.Contains(b) && BlockDeclares(b, name))
                    return false;
            if (parameters.Contains(name)) return true;
            foreach (BlockStatement b in commonBlocks)
                if (BlockDeclares(b, name))
                    return true;
            // Allow unshadowed fields/static fields for return expressions when neither side
            // declares a local with that name anywhere in the enclosing blocks.
            return allowUnshadowedFields;
        }

        bool Check(Expression? e) => e switch
        {
            PrimitiveExpression or NullReferenceExpression or DefaultValueExpression or ThisReferenceExpression => true,
            IdentifierExpression id => IdentOk(id.Identifier),
            ParenthesizedExpression p => Check(p.Expression),
            CastExpression c => Check(c.Expression),
            UnaryOperatorExpression u when u.Operator is UnaryOperatorType.Minus or UnaryOperatorType.Plus or UnaryOperatorType.Not or UnaryOperatorType.BitNot => Check(u.Expression),
            BinaryOperatorExpression b => Check(b.Left) && Check(b.Right),
            ConditionalExpression c => Check(c.Condition) && Check(c.TrueExpression) && Check(c.FalseExpression),
            AssignmentExpression a when a.Operator == AssignmentOperatorType.Assign =>
                a.Left is IdentifierExpression lhs && IdentOk(lhs.Identifier) && Check(a.Right),
            _ => false,
        };
        return Check(expr);
    }

    private static int InvertForwardSkips(BlockStatement root)
    {
        int changed = 0;
        foreach (BlockStatement block in DescendantsAndSelfBlocks(root))
        {
            if (NestingDepth(block, root) >= MaxInvertNestingDepth) continue;
            var stmts = block.Statements.ToList();
            for (int i = 0; i + 2 < stmts.Count; i++)
            {
                if (stmts[i] is not IfElseStatement ifStmt) continue;
                if (ifStmt.FalseStatement != null) continue;
                GotoStatement? skipGoto = ifStmt.TrueStatement switch
                {
                    GotoStatement g => g,
                    BlockStatement { Statements.Count: 1 } b when b.Statements.First() is GotoStatement g => g,
                    _ => null,
                };
                if (skipGoto?.Label is not { } targetName) continue;

                // Find the matching LabelStatement later in the same block.
                int labelIdx = -1;
                for (int j = i + 2; j < stmts.Count; j++)
                {
                    if (stmts[j] is LabelStatement lbl && string.Equals(lbl.Label, targetName, StringComparison.Ordinal))
                    {
                        labelIdx = j;
                        break;
                    }
                    // Stop if an inner label could be jumped to from outside the skipped span.
                    if (stmts[j] is LabelStatement || stmts[j].Descendants.OfType<LabelStatement>().Any())
                        break;
                }
                if (labelIdx < 0) continue;

                // Do not shrink the scope of any local/pattern variable declared in [i+1 .. labelIdx-1] if referenced after labelIdx.
                var declared = new HashSet<string>(StringComparer.Ordinal);
                for (int k = i + 1; k < labelIdx; k++)
                {
                    if (stmts[k] is VariableDeclarationStatement decl)
                        foreach (VariableInitializer v in decl.Variables)
                            if (!string.IsNullOrEmpty(v.Name)) declared.Add(v.Name);
                    foreach (SingleVariableDesignation svd in stmts[k].Descendants.OfType<SingleVariableDesignation>())
                        if (!string.IsNullOrEmpty(svd.Identifier)) declared.Add(svd.Identifier);
                }
                if (declared.Count != 0)
                {
                    bool usedAfter = false;
                    for (int k = labelIdx + 1; k < stmts.Count && !usedAfter; k++)
                    {
                        foreach (IdentifierExpression id in stmts[k].Descendants.OfType<IdentifierExpression>())
                        {
                            if (id.Identifier != null && declared.Contains(id.Identifier))
                            {
                                usedAfter = true;
                                break;
                            }
                        }
                    }
                    if (usedAfter) continue;
                }

                // Invert the guard and wrap [i+1 .. labelIdx-1] inside its body.
                var newBody = new BlockStatement();
                for (int k = i + 1; k < labelIdx; k++)
                {
                    stmts[k].Remove();
                    newBody.Statements.Add(stmts[k]);
                }
                ifStmt.Condition = NegateCondition(ifStmt.Condition.Clone());
                ifStmt.TrueStatement = newBody;
                changed++;
                break; // Structure changed; next fixed-point round continues cleanly.
            }
        }
        return changed;
    }

    private static IEnumerable<BlockStatement> DescendantsAndSelfBlocks(BlockStatement root)
    {
        yield return root;
        foreach (BlockStatement b in DescendantsInCallable<BlockStatement>(root))
            yield return b;
    }

    private static int NestingDepth(BlockStatement block, BlockStatement root)
    {
        int depth = 0;
        for (AstNode? cur = block.Parent; cur != null && !ReferenceEquals(cur, root); cur = cur.Parent)
            if (cur is IfElseStatement or WhileStatement or DoWhileStatement or ForStatement or ForeachStatement or SwitchStatement)
                depth++;
        return depth;
    }

    private static Expression NegateCondition(Expression condition)
    {
        while (condition is ParenthesizedExpression paren && paren.Expression != null)
            condition = paren.Expression;

        if (condition is UnaryOperatorExpression { Operator: UnaryOperatorType.Not, Expression: { } inner })
        {
            while (inner is ParenthesizedExpression p2 && p2.Expression != null)
                inner = p2.Expression;
            return inner.Clone();
        }
        return new UnaryOperatorExpression(UnaryOperatorType.Not, new ParenthesizedExpression(condition.Clone()));
    }

    private static List<BlockStatement> EnclosingBlocks(AstNode node, BlockStatement root)
    {
        var blocks = new List<BlockStatement>();
        for (AstNode? cur = node.Parent; cur != null; cur = cur.Parent)
        {
            if (cur is BlockStatement b) blocks.Add(b);
            if (ReferenceEquals(cur, root)) break;
        }
        return blocks;
    }

    private static bool BlockDeclares(BlockStatement block, string name)
    {
        foreach (Statement s in block.Statements)
        {
            if (s is VariableDeclarationStatement decl)
            {
                foreach (VariableInitializer v in decl.Variables)
                    if (string.Equals(v.Name, name, StringComparison.Ordinal))
                        return true;
            }
        }
        if (block.Parent is ForeachStatement fe &&
            fe.VariableDesignation is SingleVariableDesignation svd &&
            string.Equals(svd.Identifier, name, StringComparison.Ordinal))
            return true;
        if (block.Parent is ForeachStatement fe2 && fe2.VariableDesignation is not SingleVariableDesignation)
            return true; // Conservative for tuple/deconstruction designations.
        if (block.Parent is CatchClause cc && string.Equals(cc.VariableName, name, StringComparison.Ordinal))
            return true;
        if (block.Parent is ForStatement fs)
        {
            foreach (Statement init in fs.Initializers)
                if (init is VariableDeclarationStatement decl)
                    foreach (VariableInitializer v in decl.Variables)
                        if (string.Equals(v.Name, name, StringComparison.Ordinal))
                            return true;
        }
        if (block.Parent is UsingStatement us && us.ResourceAcquisition is VariableDeclarationStatement udecl)
        {
            foreach (VariableInitializer v in udecl.Variables)
                if (string.Equals(v.Name, name, StringComparison.Ordinal))
                    return true;
        }
        return false;
    }
}

using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

internal static partial class UnityCompatFixes
{
    private static int RewriteCatchObjects(AstNode tree)
    {
        int count = 0;
        foreach (CatchClause cc in tree.Descendants.OfType<CatchClause>().ToList())
        {
            if (cc.Type == null) continue;
            string tName = cc.Type.ToString();
            if (tName is "object" or "Object" or "System.Object" or "global::System.Object")
            {
                cc.Type = BuildGlobalType("System", "Exception");
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Retypes <c>object ex = new SomeException(...); throw ex;</c> to <c>System.Exception</c>,
    /// and casts remaining <c>throw obj;</c> (where <c>obj</c> is typed <c>System.Object</c>)
    /// to <c>throw (global::System.Exception)obj;</c> so C# compiles without <c>CS0155</c>/<c>CS0266</c>.
    /// </summary>
    private static int RewriteObjectExceptionThrows(AstNode tree)
    {
        int count = 0;
        foreach (ThrowStatement th in tree.Descendants.OfType<ThrowStatement>().ToList())
        {
            if (th.Expression is not IdentifierExpression exId) continue;
            if (!IsSystemType(exId.GetResolveResult()?.Type, "System.Object")) continue;

            bool retyped = false;
            // Only retype when the local's declaration in the enclosing method is `object ex = new ...Exception(...);`
            BlockStatement? scope = th.Ancestors.OfType<BlockStatement>().FirstOrDefault();
            while (scope != null)
            {
                bool found = false;
                foreach (VariableDeclarationStatement vds in scope.Statements.OfType<VariableDeclarationStatement>())
                {
                    if (vds.Variables.Count != 1) continue;
                    VariableInitializer v = vds.Variables.First();
                    if (v.Name != exId.Identifier) continue;
                    if (v.Initializer is ObjectCreateExpression oce &&
                        IsExceptionType(oce.Type.GetResolveResult()?.Type))
                    {
                        vds.Type = BuildGlobalType("System", "Exception");
                        count++;
                        retyped = true;
                        found = true;
                        break;
                    }
                }
                if (found) break;
                scope = scope.Ancestors.OfType<BlockStatement>().FirstOrDefault();
            }
            if (!retyped)
            {
                th.Expression = new CastExpression(BuildGlobalType("System", "Exception"), exId.Clone());
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Strips C# 10+ attributes from lambda expressions (e.g. <c>[AsyncStateMachine(...)]</c>)
    /// because Unity's C# 9.0 compiler rejects them with <c>CS8773</c>.

    private static int HoistUseBeforeDeclareLocals(AstNode tree)
    {
        int count = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var stmts = block.Statements.ToList();
            var toHoist = new List<(VariableDeclarationStatement Decl, string Name, AstType Type)>();
            for (int d = 1; d < stmts.Count; d++)
            {
                if (stmts[d] is not VariableDeclarationStatement { Variables.Count: 1 } vds) continue;
                string name = vds.Variables.First().Name;
                if (string.IsNullOrEmpty(name)) continue;
                // Skip if an outer scope already declares this name (avoid CS0136) or an earlier statement declares it.
                bool usedEarlier = false;
                for (int e = 0; e < d; e++)
                {
                    if (stmts[e].DescendantsAndSelf.OfType<IdentifierExpression>().Any(id => id.Identifier == name && id.GetResolveResult() is not MemberResolveResult && id.GetResolveResult() is not TypeResolveResult))
                    {
                        usedEarlier = true;
                        break;
                    }
                }
                if (!usedEarlier) continue;
                // Ensure no earlier sibling statement declares a local with the same name.
                bool declaredEarlier = stmts.Take(d).Any(s => s.DescendantsAndSelf.OfType<VariableDeclarationStatement>().Any(dv => dv.Variables.Any(v => v.Name == name)));
                if (declaredEarlier) continue;
                toHoist.Add((vds, name, vds.Type.Clone()));
            }
            foreach (var (vds, name, type) in toHoist)
            {
                var vi = vds.Variables.First();
                var hoisted = new VariableDeclarationStatement(type, name, new DefaultValueExpression(type.Clone()));
                var first = block.Statements.FirstOrDefault();
                if (first != null) block.Statements.InsertBefore(first, hoisted);
                if (vi.Initializer != null)
                {
                    vds.ReplaceWith(new ExpressionStatement(new AssignmentExpression(new IdentifierExpression(name), vi.Initializer.Clone())));
                }
                else
                {
                    vds.Remove();
                }
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Promotes <c>private</c> members on nested types to <c>internal</c> ONLY when another type
    /// in the same file directly references them (fixing IL2CPP outer↔nested / sibling-nested <c>CS0122</c>,
    /// including <c>RewindNativePrivateReceiverCompanions</c> and <c>AmbientFx.Preset.Hex</c>).

    private static int RewriteNativePaddingUndefinedWrites(AstNode tree)
    {
        int count = 0;
        foreach (AssignmentExpression ae in tree.Descendants.OfType<AssignmentExpression>().ToList())
        {
            if (ae.Operator != AssignmentOperatorType.Assign) continue;
            if (ae.Left is not MemberReferenceExpression mre) continue;
            if (!mre.MemberName.StartsWith("__rewind_native_padding_", StringComparison.Ordinal)) continue;
            Expression rhs = ae.Right;
            while (rhs is CastExpression ce) rhs = ce.Expression;
            if (rhs is InvocationExpression
                {
                    Target: MemberReferenceExpression { MemberName: "Opaque" } opTarget,
                    Arguments.Count: 1
                } inv &&
                (opTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) &&
                inv.Arguments.First() is PrimitiveExpression { Value: "__undefined()" })
            {
                ae.Right = new PrimitiveExpression(0);
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Rewrites <c>throw ex;</c> directly inside a matching <c>catch (Exception ex)</c> clause
    /// (when <c>ex</c> is never reassigned in the catch body) to bare <c>throw;</c>, preserving
    /// the original stack trace rather than wiping it.
    /// </summary>
    private static int RewriteDirectCatchRethrows(AstNode tree)
    {
        int count = 0;
        foreach (ThrowStatement ts in tree.Descendants.OfType<ThrowStatement>().ToList())
        {
            if (ts.Expression is not IdentifierExpression id || string.IsNullOrEmpty(id.Identifier)) continue;
            CatchClause? cc = ts.Ancestors.OfType<CatchClause>().FirstOrDefault();
            if (cc == null || cc.VariableName != id.Identifier) continue;
            // Do not cross into a nested lambda / local function / anonymous method.
            if (ts.Ancestors.TakeWhile(a => a != cc).Any(a => a is LambdaExpression or AnonymousMethodExpression or LocalFunctionDeclarationStatement))
                continue;
            // Ensure the caught variable is not reassigned anywhere in the catch body.
            bool reassigned = cc.Body.Descendants.OfType<AssignmentExpression>()
                .Any(ae => ae.Left is IdentifierExpression lhs && lhs.Identifier == id.Identifier);
            if (reassigned) continue;
            ts.ReplaceWith(new ThrowStatement());
            count++;
        }
        return count;
    }

    /// <summary>
    /// Rewrites unrecovered IL2CPP C++ throw helper sequences (<c>__Rewind.Effect("__cxx_throw()")</c>)
    /// inside a <c>catch</c> clause into a bare <c>throw;</c>, eliminating the guaranteed
    /// <c>NotSupportedException</c> while preserving the original exception and stack trace.
    /// </summary>
    private static int RewriteCxxThrowBlocks(AstNode tree)
    {
        int count = 0;
        foreach (ExpressionStatement stmt in tree.Descendants.OfType<ExpressionStatement>().ToList())
        {
            if (stmt.Expression is not InvocationExpression
                {
                    Target: MemberReferenceExpression { MemberName: "Effect" } target,
                    Arguments.Count: 1
                } inv)
                continue;
            if (!(target.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false))
                continue;
            if (inv.Arguments.First() is not PrimitiveExpression { Value: "__cxx_throw()" })
                continue;
            if (stmt.Ancestors.OfType<CatchClause>().FirstOrDefault() == null)
                continue;
            BlockStatement? block = stmt.Parent as BlockStatement;
            if (block == null) continue;

            // Remove any immediately preceding dead `__native_0x...` / `__store8(...)` / discard prep lines
            // belonging solely to the C++ throw helper sequence, and optional trailing `return;`.
            var toRemove = new List<Statement>();
            for (AstNode? prev = stmt.PrevSibling; prev is Statement prevStmt; prev = prevStmt.PrevSibling)
            {
                string ps = prevStmt.ToString();
                if (ps.Contains("__native_0x", StringComparison.Ordinal) ||
                    ps.Contains("__store8(", StringComparison.Ordinal) ||
                    ps.StartsWith("_ =", StringComparison.Ordinal) ||
                    ps.Contains("Exception ex", StringComparison.Ordinal))
                {
                    toRemove.Add(prevStmt);
                    continue;
                }
                break;
            }
            foreach (Statement r in toRemove) r.Remove();
            if (stmt.NextSibling is ReturnStatement nextRet &&
                (nextRet.Expression is null || string.IsNullOrWhiteSpace(nextRet.Expression.ToString())))
                nextRet.Remove();
            stmt.ReplaceWith(new ThrowStatement());
            count++;
        }
        return count;
    }

    /// <summary>
    /// Rewrites paired async state-machine catch-to-SetException epilogues where IL2CPP spilled the
    /// caught exception through an unresolved slot:
    /// <code>
    /// catch (Exception ex) { __Rewind.Opaque&lt;long&gt;("__undefined()"); __Rewind.Effect("__store8(__undefined(), tXX)"); goto IL_XXXX; }
    /// ...
    /// IL_XXXX: __Rewind.Opaque&lt;long&gt;("__undefined()"); long bits = __Rewind.Opaque&lt;long&gt;("__load8(__undefined())"); ... __t__builder.SetException(__Rewind.Reference&lt;Exception&gt;(bits));
    /// </code>
    /// into a real local <c>Exception __rewind_caught = null;</c> assigned in the catch and passed to <c>SetException</c>.

    private static bool IsLoad4StackSlotOpaque(Expression? expr, out InvocationExpression? inv)
    {
        inv = null;
        if (expr is InvocationExpression
            {
                Target: MemberReferenceExpression { MemberName: "Opaque" } target,
                Arguments.Count: 1
            } call &&
            (target.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) &&
            call.Arguments.First() is PrimitiveExpression { Value: string arg } &&
            arg.StartsWith("__load4(m", StringComparison.Ordinal) && arg.EndsWith(")", StringComparison.Ordinal))
        {
            inv = call;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Rewrites Clang native stack-canary failure markers
    /// (<c>__Rewind.Effect("__StackCheckFail()"); __Rewind.Effect("__noreturn()");</c>)
    /// into <c>throw new global::System.InvalidOperationException("Stack check failed");</c>.
    /// </summary>
    private static int RewriteStackCheckFailBlocks(AstNode tree)
    {
        int count = 0;
        foreach (ExpressionStatement stmt in tree.Descendants.OfType<ExpressionStatement>().ToList())
        {
            if (stmt.Expression is not InvocationExpression
                {
                    Target: MemberReferenceExpression { MemberName: "Effect" } target,
                    Arguments.Count: 1
                } inv ||
                !(target.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) ||
                inv.Arguments.First() is not PrimitiveExpression { Value: "__StackCheckFail()" })
                continue;

            if (stmt.NextSibling is ExpressionStatement
                {
                    Expression: InvocationExpression
                    {
                        Target: MemberReferenceExpression { MemberName: "Effect" } nrTarget,
                        Arguments.Count: 1
                    } nrInv
                } nrStmt &&
                (nrTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false) &&
                nrInv.Arguments.First() is PrimitiveExpression { Value: "__noreturn()" })
            {
                nrStmt.Remove();
            }
            if (stmt.NextSibling is ReturnStatement nextRet)
                nextRet.Remove();

            stmt.ReplaceWith(new ThrowStatement(new ObjectCreateExpression(
                BuildGlobalType("System", "InvalidOperationException"),
                new PrimitiveExpression("Stack check failed"))));
            count++;
        }
        return count;
    }

    /// <summary>
    /// Rewrites IL2CPP's aliased pointer-encoded boolean flags in async state machines:
    /// <code>
    /// ref SM reference = ref __Rewind.Unset&lt;SM&gt;.Value;
    /// reference = ref *(flag ? ((SM*)1) : ((SM*)null)); // or ref *(SM*)0L / ref this
    /// byte b = (byte)((UIntPtr)Unsafe.AsPointer(ref reference));
    /// </code>
    /// into a plain <c>byte __rewind_flag_&lt;name&gt; = 0;</c> local, eliminating <c>ref *(T*)</c>,
    /// <c>Unsafe.AsPointer</c>, <c>CS8500</c>, and <c>CS9085</c>.
    /// </summary>
    private static int RewriteAliasedBoolRefFlags(AstNode tree)
    {
        int count = 0;
        foreach (MethodDeclaration md in tree.Descendants.OfType<MethodDeclaration>().ToList())
        {
            if (md.Body == null) continue;
            var decls = md.Body.Descendants.OfType<VariableDeclarationStatement>()
                .Where(vds => vds.Variables.Count == 1 &&
                              vds.Type is ComposedType ct && ct.HasRefSpecifier &&
                              vds.Variables.First().Initializer is DirectionExpression
                              {
                                  FieldDirection: FieldDirection.Ref,
                                  Expression: MemberReferenceExpression { MemberName: "Value" } mre
                              } &&
                              mre.ToString().Contains("Unset<", StringComparison.Ordinal))
                .ToList();
            if (decls.Count == 0) continue;

            foreach (var vds in decls)
            {
                var vi = vds.Variables.First();
                string name = vi.Name;
                if (string.IsNullOrEmpty(name)) continue;

                // Collect every identifier referencing this local inside the method body.
                var uses = md.Body.Descendants.OfType<IdentifierExpression>()
                    .Where(id => id.Identifier == name)
                    .ToList();
                if (uses.Count == 0) continue;

                var ptrAssigns = new List<(AssignmentExpression Ae, Expression ByteExpr)>();
                var thisAssigns = new List<AssignmentExpression>();
                var asPtrReads = new List<AstNode>();
                bool safe = true;

                foreach (var id in uses)
                {
                    if (id.Parent is AssignmentExpression ae && ae.Left == id &&
                        ae.Right is DirectionExpression { FieldDirection: FieldDirection.Ref, Expression: var rhs })
                    {
                        if (rhs is ThisReferenceExpression)
                        {
                            thisAssigns.Add(ae);
                            continue;
                        }
                        if (rhs is UnaryOperatorExpression { Operator: UnaryOperatorType.Dereference, Expression: var ptrExpr })
                        {
                            while (ptrExpr is ParenthesizedExpression pe) ptrExpr = pe.Expression;
                            if (ExtractByteFlagFromPtrExpr(ptrExpr) is { } byteExpr)
                            {
                                ptrAssigns.Add((ae, byteExpr));
                                continue;
                            }
                        }
                        safe = false;
                        break;
                    }
                    if (id.Parent is DirectionExpression { FieldDirection: FieldDirection.Ref } dir &&
                        dir.Parent is InvocationExpression inv &&
                        inv.Target is MemberReferenceExpression { MemberName: "AsPointer" } &&
                        inv.ToString().Contains("Unsafe.AsPointer", StringComparison.Ordinal))
                    {
                        // Climb enclosing (UIntPtr) / (byte) casts.
                        AstNode top = inv;
                        while (top.Parent is CastExpression || top.Parent is ParenthesizedExpression)
                            top = top.Parent;
                        asPtrReads.Add(top);
                        continue;
                    }
                    safe = false;
                    break;
                }

                if (!safe || ptrAssigns.Count == 0 || asPtrReads.Count == 0) continue;

                string flagName = "__rewind_flag_" + name;
                vds.ReplaceWith(new VariableDeclarationStatement(
                    new PrimitiveType("byte"),
                    flagName,
                    new PrimitiveExpression((byte)0)));
                foreach (var (ae, byteExpr) in ptrAssigns)
                {
                    ae.Left.ReplaceWith(new IdentifierExpression(flagName));
                    ae.Right.ReplaceWith(byteExpr);
                    count++;
                }
                foreach (var ae in thisAssigns)
                {
                    ae.Left.ReplaceWith(new IdentifierExpression(flagName));
                    ae.Right.ReplaceWith(new PrimitiveExpression((byte)0));
                    count++;
                }
                foreach (var top in asPtrReads)
                {
                    top.ReplaceWith(new IdentifierExpression(flagName));
                    count++;
                }
            }
        }
        return count;
    }

    private static Expression? ExtractByteFlagFromPtrExpr(Expression expr)
    {
        while (expr is ParenthesizedExpression pe) expr = pe.Expression;
        if (expr is ConditionalExpression ce)
        {
            Expression t = UnwrapPtrCast(ce.TrueExpression);
            Expression f = UnwrapPtrCast(ce.FalseExpression);
            if (IsLiteralZeroOrNull(f) && IsLiteralOne(t))
                return new CastExpression(new PrimitiveType("byte"),
                    new ParenthesizedExpression(new ConditionalExpression(ce.Condition.Clone(), new PrimitiveExpression(1), new PrimitiveExpression(0))));
            if (IsLiteralZeroOrNull(t) && IsLiteralOne(f))
                return new CastExpression(new PrimitiveType("byte"),
                    new ParenthesizedExpression(new ConditionalExpression(ce.Condition.Clone(), new PrimitiveExpression(0), new PrimitiveExpression(1))));
            return null;
        }
        if (expr is CastExpression cast && cast.Type is ComposedType ct && ct.PointerRank > 0)
        {
            Expression inner = cast.Expression;
            while (inner is ParenthesizedExpression pe2) inner = pe2.Expression;
            if (IsLiteralZeroOrNull(inner)) return new PrimitiveExpression((byte)0);
            if (IsLiteralOne(inner)) return new PrimitiveExpression((byte)1);
            return new CastExpression(new PrimitiveType("byte"), new ParenthesizedExpression(inner.Clone()));
        }
        return null;

        static Expression UnwrapPtrCast(Expression e)
        {
            while (e is ParenthesizedExpression p) e = p.Expression;
            if (e is CastExpression c && c.Type is ComposedType ct2 && ct2.PointerRank > 0)
            {
                e = c.Expression;
                while (e is ParenthesizedExpression p2) e = p2.Expression;
            }
            return e;
        }
        static bool IsLiteralZeroOrNull(Expression e) =>
            e is NullReferenceExpression || e is PrimitiveExpression { Value: 0 or 0L or 0u or 0UL or (byte)0 };
        static bool IsLiteralOne(Expression e) =>
            e is PrimitiveExpression { Value: 1 or 1L or 1u or 1UL or (byte)1 };
    }

    /// <summary>
    /// Removes dead IL2CPP exception-slot spill pairs inside <c>catch</c> clauses:
    /// <c>__Rewind.Opaque&lt;long&gt;("__undefined()");</c> immediately followed by
    /// <c>__Rewind.Effect("__store8(__undefined(), tNN)");</c>.
    /// The caught exception is already held in the C# <c>catch (Exception ex)</c> variable;
    /// leaving the dead native stack-slot store throws <c>NotSupportedException("__undefined()")</c>
    /// whenever the catch handler executes at runtime.
    /// </summary>
    private static int StripDeadCatchUndefinedSpills(AstNode tree)
    {
        int count = 0;
        foreach (ExpressionStatement stmt in tree.Descendants.OfType<ExpressionStatement>().ToList())
        {
            if (stmt.Expression is not InvocationExpression
                {
                    Target: MemberReferenceExpression { MemberName: "Opaque" } opTarget,
                    Arguments.Count: 1
                } opInv)
                continue;
            if (!(opTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false))
                continue;
            if (opInv.Arguments.First() is not PrimitiveExpression { Value: "__undefined()" })
                continue;
            if (stmt.Ancestors.OfType<CatchClause>().FirstOrDefault() == null)
                continue;
            if (stmt.NextSibling is not ExpressionStatement
                {
                    Expression: InvocationExpression
                    {
                        Target: MemberReferenceExpression { MemberName: "Effect" } efTarget,
                        Arguments.Count: 1
                    } efInv
                } nextStmt)
                continue;
            if (!(efTarget.Target?.ToString()?.EndsWith("__Rewind", StringComparison.Ordinal) ?? false))
                continue;
            if (efInv.Arguments.First() is not PrimitiveExpression { Value: string efArg } ||
                !efArg.StartsWith("__store8(__undefined(), ", StringComparison.Ordinal))
                continue;

            nextStmt.Remove();
            stmt.Remove();
            count += 2;
        }
        return count;
    }
}

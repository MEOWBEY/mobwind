using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

/// <summary>
/// Opt-in (<c>--unity-compat</c>) semantics-preserving AST normalizations that rewrite
/// IL2CPP-internal BCL, UniTask, and constructor-call shapes emitted by ILSpy into public
/// <c>netstandard2.1</c> / Unity / UPM APIs so recovered C# compiles cleanly inside a real
/// Unity Editor project.
///
/// Every rewrite either checks the resolved ILSpy type system or matches an exact
/// compiler-lowered idiom. Never fakes, empties, or renames serialized game symbols.
/// </summary>
internal static class UnityCompatFixes
{
    private static readonly Dictionary<string, string> StringComparerFields = new(StringComparer.Ordinal)
    {
        ["s_ordinal"] = "Ordinal",
        ["s_ordinalIgnoreCase"] = "OrdinalIgnoreCase",
        ["s_invariantCulture"] = "InvariantCulture",
        ["s_invariantCultureIgnoreCase"] = "InvariantCultureIgnoreCase",
        ["s_currentCulture"] = "CurrentCulture",
        ["s_currentCultureIgnoreCase"] = "CurrentCultureIgnoreCase",
    };

    private static readonly Dictionary<string, string> VectorStaticFields = new(StringComparer.Ordinal)
    {
        ["zeroVector"] = "zero",
        ["oneVector"] = "one",
        ["upVector"] = "up",
        ["downVector"] = "down",
        ["leftVector"] = "left",
        ["rightVector"] = "right",
        ["forwardVector"] = "forward",
        ["backVector"] = "back",
    };

    public static Dictionary<string, byte[]>? LoadRvaFields(string assemblyPath)
    {
        try
        {
            using var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(assemblyPath);
            var pid = asm.MainModule.Types.FirstOrDefault(t => t.Name == "<PrivateImplementationDetails>");
            if (pid == null) return null;
            var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var f in pid.Fields)
            {
                if (f.InitialValue is { Length: > 0 } data)
                    map[f.Name] = data;
            }
            return map.Count > 0 ? map : null;
        }
        catch
        {
            return null;
        }
    }

    public static int Apply(AstNode tree, IReadOnlyDictionary<string, byte[]>? rvaFields = null)
    {
        int ctor = PromoteExplicitConstructorCalls(tree);
        int member = RewriteMemberAccesses(tree);
        int clear = RewriteListClears(tree);
        int rva = rvaFields != null ? RewriteRvaArrayInitializers(tree, rvaFields) : 0;
        int builder = RewriteUniTaskBuilderReturns(tree);
        int awaiter = RewriteUniTaskAwaiterPatterns(tree);
        int dec = RewriteDecimalCopies(tree);
        int easing = RewriteEasingCopies(tree);
        int seqCopy = RewriteSequenceCopies(tree);
        int prof = RewriteProfilerMarkers(tree);
        int rayHit = RewriteRaycastHitZeros(tree);
        int quatEuler = RewriteQuaternionEulerRad(tree);
        int refVec = RewriteReadonlyVectorCoordRefs(tree);
        int roStruct = RewriteReadonlyStructCtors(tree);
        int inAsPtr = RewriteInParamAsPointer(tree);
        int hoist = HoistUseBeforeDeclareLocals(tree);
        int nestedPriv = PromoteSameFileNestedPrivateMembers(tree);
        int catchObj = RewriteCatchObjects(tree);
        int throwObj = RewriteObjectExceptionThrows(tree);
        int lambdaAttr = RewriteLambdaAttributes(tree);
        int emptyEnum = RewriteEmptyEnumerables(tree);
        int disamb = DisambiguateUnityTypes(tree);
        int padUndef = RewriteNativePaddingUndefinedWrites(tree);
        int catchRethrow = RewriteDirectCatchRethrows(tree);
        int cxxThrow = RewriteCxxThrowBlocks(tree);
        int catchSetEx = RewriteCatchToBuilderSetException(tree);
        int asyncFinally = RewriteAsyncFinallyStateChecks(tree);
        int stackCheck = RewriteStackCheckFailBlocks(tree);
        int boolRefFlags = RewriteAliasedBoolRefFlags(tree);
        int catchSpill = StripDeadCatchUndefinedSpills(tree);
        return ctor + member + clear + rva + builder + awaiter + dec + easing + seqCopy + prof + rayHit + quatEuler + refVec + roStruct + inAsPtr + hoist + nestedPriv + catchObj + throwObj + lambdaAttr + emptyEnum + disamb + padUndef + catchRethrow + cxxThrow + catchSetEx + asyncFinally + stackCheck + boolRefFlags + catchSpill;
    }

    private static bool IsSystemType(IType? type, string fullName) =>
        type != null && (type.FullName == fullName || type.GetDefinition()?.FullName == fullName);

    private static bool IsGenericSystemType(IType? type, string fullName) =>
        type is ParameterizedType pt && pt.GenericType.FullName == fullName;

    private static bool IsRunClassConstructorCall(Statement stmt) =>
        stmt is ExpressionStatement
        {
            Expression: InvocationExpression
            {
                Target: MemberReferenceExpression { MemberName: "RunClassConstructor" }
            }
        };

    private static InvocationExpression? ExplicitCtorCall(Statement stmt, out bool toBase)
    {
        toBase = false;
        if (stmt is not ExpressionStatement
            {
                Expression: InvocationExpression
                {
                    Target: MemberReferenceExpression { MemberName: ".ctor", Target: var target }
                } call
            })
            return null;
        if (target is BaseReferenceExpression) { toBase = true; return call; }
        if (target is ThisReferenceExpression) { toBase = false; return call; }
        return null;
    }

    /// <summary>
    /// Promotes <c>base..ctor(args);</c> / <c>this..ctor(args);</c> (optionally preceded only by
    /// <c>RuntimeHelpers.RunClassConstructor(...);</c>) into a valid C# constructor initializer.
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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
    /// </summary>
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

    private static AstType BuildGlobalType(params string[] parts)
    {
        MemberType current = new()
        {
            Target = new SimpleType("global"),
            IsDoubleColon = true,
            MemberName = parts[0],
        };
        for (int i = 1; i < parts.Length; i++)
            current = new MemberType { Target = current, MemberName = parts[i] };
        return current;
    }
}

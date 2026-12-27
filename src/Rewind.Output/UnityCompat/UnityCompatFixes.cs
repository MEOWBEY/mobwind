using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.Syntax;
using ICSharpCode.Decompiler.Semantics;
using ICSharpCode.Decompiler.TypeSystem;

namespace Rewind.Output;

/// <summary>Structured per-pass rewrite counts recorded during <c>--unity-compat</c> source export.</summary>
internal sealed class UnityCompatReport
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private int _total;

    public int TotalRewrites => _total;

    public void Record(string pass, int count)
    {
        if (count <= 0) return;
        _counts.AddOrUpdate(pass, count, (_, prev) => prev + count);
        Interlocked.Add(ref _total, count);
    }

    public Dictionary<string, int> Snapshot() =>
        _counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
}

/// <summary>
/// Opt-in (<c>--unity-compat</c>) semantics-preserving AST normalizations that rewrite
/// IL2CPP-internal BCL, UniTask, and constructor-call shapes emitted by ILSpy into public
/// <c>netstandard2.1</c> / Unity / UPM APIs so recovered C# compiles cleanly inside a real
/// Unity Editor project.
///
/// Every rewrite either checks the resolved ILSpy type system or matches an exact
/// compiler-lowered idiom. Never fakes, empties, or renames serialized game symbols.
/// </summary>
internal static partial class UnityCompatFixes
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

    public static int Apply(AstNode tree, IReadOnlyDictionary<string, byte[]>? rvaFields = null, UnityCompatReport? report = null)
    {
        int sum = 0;
        int Run(string name, int n) { if (n > 0) { report?.Record(name, n); sum += n; } return n; }
        Run("PromoteExplicitConstructorCalls", PromoteExplicitConstructorCalls(tree));
        Run("RewriteMemberAccesses", RewriteMemberAccesses(tree));
        Run("RewriteListClears", RewriteListClears(tree));
        Run("RewriteListAdds", RewriteListAdds(tree));
        if (rvaFields != null) Run("RewriteRvaArrayInitializers", RewriteRvaArrayInitializers(tree, rvaFields));
        Run("RewriteUniTaskBuilderReturns", RewriteUniTaskBuilderReturns(tree));
        Run("RewriteUniTaskAwaiterPatterns", RewriteUniTaskAwaiterPatterns(tree));
        Run("RewriteDecimalCopies", RewriteDecimalCopies(tree));
        Run("RewriteEasingCopies", RewriteEasingCopies(tree));
        Run("RewriteSequenceCopies", RewriteSequenceCopies(tree));
        Run("RewriteProfilerMarkers", RewriteProfilerMarkers(tree));
        Run("RewriteRaycastHitZeros", RewriteRaycastHitZeros(tree));
        Run("RewriteQuaternionEulerRad", RewriteQuaternionEulerRad(tree));
        Run("RewriteReadonlyVectorCoordRefs", RewriteReadonlyVectorCoordRefs(tree));
        Run("RewriteReadonlyStructCtors", RewriteReadonlyStructCtors(tree));
        Run("RewriteInParamAsPointer", RewriteInParamAsPointer(tree));
        Run("HoistUseBeforeDeclareLocals", HoistUseBeforeDeclareLocals(tree));
        Run("PromoteSameFileNestedPrivateMembers", PromoteSameFileNestedPrivateMembers(tree));
        Run("RewriteCatchObjects", RewriteCatchObjects(tree));
        Run("RewriteObjectExceptionThrows", RewriteObjectExceptionThrows(tree));
        Run("RewriteLambdaAttributes", RewriteLambdaAttributes(tree));
        Run("RewriteEmptyEnumerables", RewriteEmptyEnumerables(tree));
        Run("DisambiguateUnityTypes", DisambiguateUnityTypes(tree));
        Run("RewriteNativePaddingUndefinedWrites", RewriteNativePaddingUndefinedWrites(tree));
        Run("RewriteDirectCatchRethrows", RewriteDirectCatchRethrows(tree));
        Run("RewriteCxxThrowBlocks", RewriteCxxThrowBlocks(tree));
        Run("RewriteCatchToBuilderSetException", RewriteCatchToBuilderSetException(tree));
        Run("RewriteAsyncFinallyStateChecks", RewriteAsyncFinallyStateChecks(tree));
        Run("RewriteStackCheckFailBlocks", RewriteStackCheckFailBlocks(tree));
        Run("RewriteAliasedBoolRefFlags", RewriteAliasedBoolRefFlags(tree));
        Run("StripDeadCatchUndefinedSpills", StripDeadCatchUndefinedSpills(tree));
        return sum;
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

using System.Collections.Concurrent;
using Rewind.Analysis.Hir;
using Rewind.Model;
using Rewind.Runtime;

namespace Rewind.Analysis.Recover;

/// <summary>
/// Thread-safe, bounded, cycle-safe interprocedural fact queries over recovered managed methods.
/// Used to prove simple cross-method invariants (for example non-negative Int32 counts) without
/// hardcoding game-specific property names.
/// </summary>
public sealed class InterproceduralFacts
{
    private const int MaxCandidateNativeBytes = 256;
    private readonly ProgramAnalysis _program;
    private readonly ConcurrentDictionary<MethodDef, bool> _nonNegativeCache = new();
    private readonly ThreadLocal<HashSet<MethodDef>> _inProgress = new(() => []);

    public InterproceduralFacts(ProgramAnalysis program) => _program = program;

    /// <summary>
    /// Returns true if <paramref name="method"/> is a small closed Int32-returning method whose
    /// recovered HIR can only return values proved within <c>0..Int32.MaxValue</c>.
    /// </summary>
    public bool IsProvenNonNegativeInt32(MethodDef method)
    {
        if (method.ReturnType is not PrimitiveSig { Element: Il2CppTypeEnum.I4 } ||
            method.IsVirtual || method.IsAbstract || method.IsGenericDefinition ||
            method.DeclaringType.IsGenericDefinition || method.Address == 0)
            return false;

        if (_nonNegativeCache.TryGetValue(method, out bool cached))
            return cached;

        // Bound inspection cost strictly to small getter/helper bodies.
        if (_program.RangeOf(method.Address) is not { } range || range.End - range.Start > MaxCandidateNativeBytes)
        {
            _nonNegativeCache.TryAdd(method, false);
            return false;
        }

        HashSet<MethodDef> active = _inProgress.Value!;
        if (!active.Add(method))
            return false;

        bool result = false;
        try
        {
            var pipeline = new MethodPipeline(_program);
            HMethod? body = pipeline.CoreBody(method);
            result = body != null && IsBodyProvenNonNegativeInt32(body);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not StackOverflowException)
        {
            result = false;
        }
        finally
        {
            active.Remove(method);
        }

        _nonNegativeCache.TryAdd(method, result);
        return result;
    }

    /// <summary>Pure HIR check used by both <see cref="IsProvenNonNegativeInt32"/> and unit tests.</summary>
    public static bool IsBodyProvenNonNegativeInt32(HMethod body, Func<MethodDef, bool>? calleeCheck = null)
    {
        int returns = 0;
        var assignedValues = new Dictionary<HVar, HExpr?>();

        // Collect single-definition locals conservatively (multiply assigned locals become null = unknown).
        foreach (HBlock block in body.Blocks)
        {
            foreach (HStmt stmt in block.Statements)
            {
                if (stmt is HAssign { Target: HLocal dst, Value: var value })
                {
                    if (assignedValues.ContainsKey(dst.Variable))
                        assignedValues[dst.Variable] = null;
                    else
                        assignedValues[dst.Variable] = value;
                }
            }
        }

        foreach (HBlock block in body.Blocks)
        {
            foreach (HStmt stmt in block.Statements)
            {
                if (stmt is HReturn ret)
                {
                    returns++;
                    if (ret.Value == null || !IsExprNonNegativeInt32(ret.Value, assignedValues, calleeCheck, 0))
                        return false;
                }
            }
        }
        return returns > 0;
    }

    internal static bool IsKnownNonNegativeMethod(MethodDef method) => method switch
    {
        { Name: "get_Length", DeclaringType: { Namespace: "System", Name: "String" or "Array" } } => true,
        { Name: "get_Count", DeclaringType: { Namespace: "System.Collections.Generic", Name: "List`1" or "Dictionary`2" or "HashSet`1" or "Queue`1" or "Stack`1" } } => true,
        { Name: "get_childCount", DeclaringType: { Namespace: "UnityEngine", Name: "Transform" } } => true,
        { Name: "get_maxParticles", DeclaringType: { Name: "MainModule", DeclaringType: { Namespace: "UnityEngine", Name: "ParticleSystem" } } } => true,
        { Name: "get_sceneCountInBuildSettings", DeclaringType: { Namespace: "UnityEngine.SceneManagement", Name: "SceneManager" } } => true,
        _ => false,
    };

    internal static bool IsKnownNonNegativeBclOrUnity(HExpr expr) => expr switch
    {
        HArrayLength => true,
        HCall { Method: var m } when IsKnownNonNegativeMethod(m) => true,
        HField { Field: { Name: "_size", DeclaringType: { Namespace: "System.Collections.Generic", Name: "List`1" } } } => true,
        _ => false,
    };

    private static bool IsExprNonNegativeInt32(
        HExpr expr,
        Dictionary<HVar, HExpr?> locals,
        Func<MethodDef, bool>? calleeCheck,
        int depth)
    {
        if (depth > 8) return false;
        if (IsKnownNonNegativeBclOrUnity(expr)) return true;

        return expr switch
        {
            HConst { Value: int i } => i >= 0,
            HConst { Value: short s } => s >= 0,
            HConst { Value: sbyte sb } => sb >= 0,
            HConst { Value: byte or ushort or char } => true,
            HConst { Value: uint u } => u <= int.MaxValue,
            HConst { Value: long l } => l is >= 0 and <= int.MaxValue,
            HLocal l when locals.TryGetValue(l.Variable, out HExpr? def) && def != null =>
                IsExprNonNegativeInt32(def, locals, calleeCheck, depth + 1),
            HBinary { Op: HBinaryOp.And, Left: var left, Right: var right } =>
                (left is HConst { Value: int lm } && lm >= 0) ||
                (right is HConst { Value: int rm } && rm >= 0),
            HConv { Kind: HConvKind.I4, Operand: var inner } =>
                inner.Type is PrimitiveSig { Element: Il2CppTypeEnum.U1 or Il2CppTypeEnum.U2 or Il2CppTypeEnum.Char } ||
                IsExprNonNegativeInt32(inner, locals, calleeCheck, depth + 1),
            HSelect sel =>
                IsExprNonNegativeInt32(sel.WhenTrue, locals, calleeCheck, depth + 1) &&
                IsExprNonNegativeInt32(sel.WhenFalse, locals, calleeCheck, depth + 1),
            HCall call when calleeCheck != null => calleeCheck(call.Method),
            _ => false,
        };
    }
}

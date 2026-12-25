using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Rewind.Output;

/// <summary>
/// Declarative single source of truth for internal/private fields of well-known BCL, Unity, and UPM
/// types that must not leak into real-Unity C# output (where <c>netstandard2.1</c> and real packages
/// replace IL2CPP's publicised assembly layouts).
/// </summary>
internal static class PublicApiContracts
{
    internal sealed record PrivateFieldContract(
        string DeclaringTypePrefix,
        string FieldName,
        string PublicReplacementHint,
        bool IsGeneric = false);

    /// <summary>
    /// All tracked private/internal field contracts. Used by both source-level auditing and
    /// IL/HIR contract checks so new third-party packages can be registered in one place.
    /// </summary>
    internal static readonly PrivateFieldContract[] Fields =
    [
        // Cysharp.Threading.Tasks (UniTask)
        new("Cysharp.Threading.Tasks.UniTask", "source", "GetAwaiter() / Status / Preserve()"),
        new("Cysharp.Threading.Tasks.UniTask", "token", "GetAwaiter() / Status / Preserve()"),
        new("Cysharp.Threading.Tasks.UniTask`1", "source", "GetAwaiter() / Status / Preserve()", IsGeneric: true),
        new("Cysharp.Threading.Tasks.UniTask`1", "result", "GetAwaiter().GetResult()", IsGeneric: true),
        new("Cysharp.Threading.Tasks.UniTask`1", "token", "GetAwaiter() / Status / Preserve()", IsGeneric: true),
        new("Cysharp.Threading.Tasks.UniTask/Awaiter", "task", "IsCompleted / GetResult()"),
        new("Cysharp.Threading.Tasks.UniTask`1/Awaiter", "task", "IsCompleted / GetResult()", IsGeneric: true),
        new("Cysharp.Threading.Tasks.YieldAwaitable", "timing", "UniTask.Yield(timing)"),
        new("Cysharp.Threading.Tasks.CompilerServices.AsyncUniTaskMethodBuilder", "runnerPromise", "builder.Task"),
        new("Cysharp.Threading.Tasks.CompilerServices.AsyncUniTaskMethodBuilder", "ex", "builder.Task"),
        new("Cysharp.Threading.Tasks.CompilerServices.AsyncUniTaskMethodBuilder`1", "runnerPromise", "builder.Task", IsGeneric: true),
        new("Cysharp.Threading.Tasks.CompilerServices.AsyncUniTaskMethodBuilder`1", "ex", "builder.Task", IsGeneric: true),

        // PrimeTween
        new("PrimeTween.Easing", "ease", "whole Easing struct copy"),
        new("PrimeTween.Easing", "curve", "whole Easing struct copy"),
        new("PrimeTween.Easing", "parametricEase", "whole Easing struct copy"),
        new("PrimeTween.Easing", "parametricEaseStrength", "whole Easing struct copy"),
        new("PrimeTween.Easing", "parametricEasePeriod", "whole Easing struct copy"),
        new("PrimeTween.Sequence", "root", "whole Sequence struct copy"),

        // Unity.Profiling
        new("Unity.Profiling.ProfilerMarker", "m_Ptr", "new ProfilerMarker(name)"),

        // System BCL
        new("System.Decimal", "flags", "whole decimal copy"),
        new("System.Decimal", "hi", "whole decimal copy"),
        new("System.Decimal", "lo", "whole decimal copy"),
        new("System.Decimal", "mid", "whole decimal copy"),
        new("System.Decimal", "ulomidLE", "whole decimal copy"),
        new("System.Decimal", "Low64", "whole decimal copy"),
        new("System.Collections.Generic.List`1", "_size", "Count / Clear()", IsGeneric: true),
        new("System.Collections.Generic.List`1", "_items", "Clear() / indexer", IsGeneric: true),
        new("System.Collections.Generic.List`1", "_version", "Clear()", IsGeneric: true),
        new("System.Collections.Generic.List`1/Enumerator", "_list", "foreach / GetEnumerator()", IsGeneric: true),
        new("System.Collections.Generic.List`1/Enumerator", "_index", "MoveNext()", IsGeneric: true),
        new("System.Collections.Generic.List`1/Enumerator", "_version", "MoveNext()", IsGeneric: true),
        new("System.Collections.Generic.List`1/Enumerator", "_current", "Current", IsGeneric: true),
        new("System.Nullable`1", "value", "Value", IsGeneric: true),
        new("System.Collections.Generic.KeyValuePair`2", "key", "Key", IsGeneric: true),
        new("System.Collections.Generic.KeyValuePair`2", "value", "Value", IsGeneric: true),
        new("System.RuntimeTypeHandle", "value", "Value"),
        new("System.StringComparer", "s_ordinal", "Ordinal"),
        new("System.StringComparer", "s_ordinalIgnoreCase", "OrdinalIgnoreCase"),

        // UnityEngine structs
        new("UnityEngine.RaycastHit", "m_Point", "point / default"),
        new("UnityEngine.RaycastHit", "m_Normal", "normal / default"),
        new("UnityEngine.RaycastHit", "m_FaceID", "default"),
        new("UnityEngine.RaycastHit", "m_Distance", "distance / default"),
        new("UnityEngine.RaycastHit", "m_UV", "textureCoord / default"),
        new("UnityEngine.RaycastHit", "m_Collider", "collider / default"),
        new("UnityEngine.Plane", "m_Normal", "normal"),
        new("UnityEngine.Plane", "m_Distance", "distance"),
        new("UnityEngine.Ray", "m_Direction", "direction"),
        new("UnityEngine.Ray", "m_Origin", "origin"),
        new("UnityEngine.Bounds", "m_Center", "center"),
        new("UnityEngine.Bounds", "m_Extents", "extents"),
        new("UnityEngine.Vector3", "zeroVector", "zero"),
        new("UnityEngine.Vector3", "oneVector", "one"),
        new("UnityEngine.Vector3", "upVector", "up"),
        new("UnityEngine.Vector3", "downVector", "down"),
        new("UnityEngine.Vector3", "leftVector", "left"),
        new("UnityEngine.Vector3", "rightVector", "right"),
        new("UnityEngine.Vector3", "forwardVector", "forward"),
        new("UnityEngine.Vector3", "backVector", "back"),
    ];

    private static readonly Dictionary<(string TypeName, string FieldName), PrivateFieldContract> Lookup =
        Fields.ToDictionary(c => (c.DeclaringTypePrefix, c.FieldName));

    /// <summary>
    /// Matches a Cecil <see cref="FieldReference"/> against the registered private API contract table.
    /// </summary>
    internal static PrivateFieldContract? Match(FieldReference field)
    {
        TypeReference decl = field.DeclaringType;
        string name = decl is GenericInstanceType gi ? gi.ElementType.FullName : decl.FullName;
        return Lookup.TryGetValue((name, field.Name), out PrivateFieldContract? contract) ? contract : null;
    }

    /// <summary>
    /// Counts contract violations inside an emitted IL <see cref="MethodBody"/> so recovery reports
    /// can distinguish truly real-Unity-clean methods from those leaking internal package fields.
    /// </summary>
    internal static IReadOnlyList<(string Type, string Field, string Hint, int Count)> FindViolations(MethodBody body)
    {
        Dictionary<(string Type, string Field, string Hint), int>? found = null;
        foreach (Instruction ins in body.Instructions)
        {
            if (ins.OpCode.Code is not (Code.Ldfld or Code.Ldflda or Code.Stfld or Code.Ldsfld or Code.Ldsflda or Code.Stsfld))
                continue;
            if (ins.Operand is not FieldReference fr) continue;
            if (Match(fr) is not { } contract) continue;
            found ??= [];
            var key = (contract.DeclaringTypePrefix, contract.FieldName, contract.PublicReplacementHint);
            found[key] = found.GetValueOrDefault(key) + 1;
        }
        return found == null
            ? []
            : found.Select(kv => (kv.Key.Type, kv.Key.Field, kv.Key.Hint, kv.Value))
                   .OrderByDescending(x => x.Value)
                   .ToArray();
    }
}

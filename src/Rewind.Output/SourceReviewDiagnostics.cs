using System.Text;
using System.Text.RegularExpressions;

namespace Rewind.Output;

public static partial class Decompiler
{
    private sealed record SourceDiagnostic(string Code, int Occurrences, string Message);

    // These are review hints, not a C# type checker or an additional recovery pass.
    // In particular, a field spelling alone does not prove its declaring type,
    // accessibility, backing storage, lifetime, or equivalence to a public API.
    private static readonly (string Code, Regex Pattern, string Message)[] SourceReviewRules =
    [
        ("RWSRC001", SourcePattern(@"\b__Rewind\s*\.\s*(?:Opaque|Effect)\b"),
            "Unresolved recovered value or effect retained; no replacement value or operation was invented."),
        ("RWSRC002", SourcePattern(@"\b__Rewind\s*\.\s*Note\b"),
            "Recovery note retained; absence of a throwing marker is not proof of complete recovery."),
        ("RWSRC003", SourcePattern(@"\.\s*(?:_items|_size|_version|_list|_index|_dictionary|_getEnumeratorRetType|_pointer|_length|_Current|_current|_currentKey|_dateData|_sign|_bits|m_Ptr|m_Buffer|m_Length|m_AllocatorLabel)\b"),
            "Low-level member access retained; resolve its exact type, storage and effects before projecting a public API."),
        ("RWSRC004", SourcePattern(@"\b(?:__undefined\w*|__ldftn|__frame\w*|__rgctx\w*|struct_bits\w*)\b|\.\.\s*(?:ctor|cctor)\b"),
            "Native or metadata source spelling retained; it requires structural recovery, not deletion or a default value."),
        ("RWSRC005", SourcePattern(@"\bref\s+(?:[A-Za-z_][\w.<>,\[\]?]*\s+)+[A-Za-z_]\w*\s*;|\bref\s+(?:BitConverter|__Rewind)\s*\."),
            "Reference expression retained; lvalue, alias and lifetime requirements have not been repaired by copying a value."),
        ("RWSRC006", SourcePattern(@"(?m)^[ \t]*0\s*=(?:[^=]|$)|\bcatch\s*\(\s*object\b"),
            "Unrepresentable recovered statement retained for source diagnostics; no side effect or exception path was removed."),
        ("RWSRC007", SourcePattern(@"\.\s*(?:AddWithResize|Internal_[A-Za-z_]\w*)\s*\("),
            "Implementation call retained; a public forwarding call needs an exact ABI and behavioural proof."),
        ("RWSRC008", SourcePattern(@"\b[A-Za-z_][\w.]*\.(?:get|set)_[A-Za-z_]\w*\s*\("),
            "Metadata accessor spelling retained; property/interface identity must be proved before changing the declaration."),
        ("RWSRC009", SourcePattern(@"\b_rewind_cg_[A-Za-z_]\w*_k__BackingField\b"),
            "Backing-field identity retained; a property call or getter/copy/setter sequence is not an identifier rename."),
        ("RWSRC010", SourcePattern(@"\b__Rewind\s*\.\s*(?:Ref|Sign|StringHash|Slerp|RotateTowards|Normalize|Cross|Project|ProjectOnPlane|Lerp|AngleAxis|FromToRotation|Inverse|LookRotation|TRS|TestPlanesAABB)\b"),
            "Nonstandard recovery helper retained; no generic source-level replacement contract is assumed."),
        ("RWSRC011", SourcePattern(@"BitConverter\.Int64BitsToDouble\s*\(\s*\(long\)\s*(?:source|awaiter|task)\b"),
            "Possible shared-generic return/slot aliasing: integer/reference slot reinterpreted as double (check Func<T> delegate ABI)."),
        ("RWSRC012", SourcePattern(@"\bref\s+\*\(\s*[A-Za-z_][\w.<>,\[\]?]*\s*\*"),
            "Raw pointer ref return/ternary (e.g. ref *(string*)<addr>) causes JIT InvalidProgramException at runtime."),
        ("RWSRC013", SourcePattern(@"Enumerator\s*\*\)\s*\(&"),
            "Unsafe pointer-to-local Enumerator.Dispose() causes stack corruption or main-thread spin; rewrite as foreach/using."),
        ("RWSRC014", SourcePattern(@"\(\([A-Za-z_][\w.<>,\[\]]*\)\s*null\)\."),
            "Dropped receiver call on null cast; guaranteed NullReferenceException at runtime if executed."),
        ("RWSRC015", SourcePattern(@"__rewind_native_padding_[0-9A-Za-z_]+\s*=\s*(?:\([^)]+\)\s*)?__Rewind\.Opaque<[^>]+>\s*\(\s*""__undefined\(\)""\s*\)"),
            "Uninitialized struct padding written via __undefined(); throws NotSupportedException at runtime (safe to zero with --unity-compat)."),
        ("RWSRC016", SourcePattern(@"\b(?:__originalinvoker|__arrayaddress|__objklass|__interfaceentry|__native_0x[0-9A-Fa-f]+)\s*\("),
            "Unrecovered native/runtime helper marker; likely throws NotSupportedException if hit in Play Mode."),
        ("RWSRC017", SourcePattern(@"\bnew\s+[A-Za-z_][\w.<>:]*\([^;]*\);\s*return\s+default\s*;"),
            "Constructed value followed immediately by `return default;`; likely a dropped indirect struct-return buffer on a tail-call."),
        ("RWSRC018", SourcePattern(@"\b(?:__cxx_throw|__arrayaddress)\s*\("),
            "Unrecovered C++ throw helper or raw array-address marker; guaranteed NotSupportedException if executed."),
        ("RWSRC019", SourcePattern(@"__Rewind\.Reference<[^>]+>\(\s*(?:long\s+)?(?:num\d*|bits)\s*\)"),
            "Zero/numeric register promoted via __Rewind.Reference<T>(...); check for a dropped Func<T> delegate return value above it.")
    ];

    private static Regex SourcePattern(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Preserve the decompiler output. Text has no resolved types, alias information,
    /// control-flow proof or exception regions with which to recover a missing operation.
    /// Library internals, byrefs, modifiers, attributes, calls and markers must therefore
    /// remain exact, even when the resulting C# does not compile.
    ///
    /// The old entry-point name and ref parameter are retained for source-capture clients.
    /// This method never assigns text. Identifier spelling is handled separately.
    /// </summary>
    private static IReadOnlyList<SourceDiagnostic> ReviewSource(string text)
    {
        var counts = new int[SourceReviewRules.Length];
        Inspect(text);
        var diagnostics = new List<SourceDiagnostic>();
        for (int i = 0; i < counts.Length; i++)
            if (counts[i] != 0)
                diagnostics.Add(new(SourceReviewRules[i].Code, counts[i], SourceReviewRules[i].Message));
        return diagnostics;

        void Inspect(string source)
        {
            // Reuse the identifier pass's literal/comment lexer. Expressions inside
            // interpolated strings are inspected recursively, never rewritten.
            var protectedText = SourceTextProtection.Mask(source, expression =>
            {
                Inspect(expression);
                return expression;
            });
            for (int i = 0; i < SourceReviewRules.Length; i++)
                counts[i] += SourceReviewRules[i].Pattern.Matches(protectedText.Text).Count;
        }
    }

    private static string SourceDiagnosticReport(
        IEnumerable<(string File, SourceDiagnostic Diagnostic)> diagnostics)
    {
        var report = new StringBuilder();
        report.AppendLine("# Source policy: preserve recovered operations; no semantic text cleanup.");
        report.AppendLine("# This lexical review is not exhaustive. Zero rows do not certify compilation or runtime equivalence.");
        report.AppendLine("file\tcode\toccurrences\tmessage");
        foreach (var row in diagnostics.OrderBy(row => row.File, StringComparer.Ordinal)
                     .ThenBy(row => row.Diagnostic.Code, StringComparer.Ordinal))
        {
            report.Append(Escape(row.File)).Append('\t').Append(row.Diagnostic.Code).Append('\t')
                .Append(row.Diagnostic.Occurrences).Append('\t').AppendLine(Escape(row.Diagnostic.Message));
        }
        return report.ToString();

        static string Escape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
    }
}

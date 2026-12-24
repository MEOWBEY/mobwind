using ICSharpCode.Decompiler.CSharp.Syntax;

namespace Rewind.Output;

/// <summary>
/// Gives a "ref" variable that is declared without a value something to refer to.
///
/// A variable that holds a reference to a place ("ref T place") can be set on one way and on another and used
/// where the ways meet: the compiler does that where two branches end in the same code that differs only in what
/// it works on. IL has no trouble with it. C# wants such a variable to refer to something from its declaration
/// on, and the C# decompiler, which finds no single first value, declares it bare - "ref T place;" - which no
/// compiler takes. It is declared here as referring to "__Rewind.Unset&lt;T&gt;.Value", a place of the right type
/// that stands for "nothing yet": every way that uses the variable sets it first, as before.
/// </summary>
internal static class RefLocals
{
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("REWIND_NO_REF_LOCAL_VALUES") != null;

    /// <summary>How many variables were given a place.</summary>
    public static int Apply(AstNode tree)
    {
        if (Disabled) return 0;
        int given = 0;
        foreach (VariableDeclarationStatement declaration in tree.Descendants.OfType<VariableDeclarationStatement>().ToList())
        {
            if (declaration.Type is not ComposedType { HasRefSpecifier: true } type) continue;
            foreach (VariableInitializer variable in declaration.Variables)
            {
                if (variable.Initializer != null) continue;
                // T, as the declaration says it, without "ref" (and "readonly").
                var bare = (ComposedType)type.Clone();
                bare.HasRefSpecifier = false;
                bare.HasReadOnlySpecifier = false;
                AstType argument = bare.HasNullableSpecifier || bare.PointerRank != 0 || bare.ArraySpecifiers.Count != 0 ? bare : bare.BaseType.Clone();
                var holder = new MemberReferenceExpression(new IdentifierExpression("__Rewind"), "Unset", argument);
                variable.Initializer = new DirectionExpression(FieldDirection.Ref, new MemberReferenceExpression(holder, "Value"));
                given++;
            }
        }
        // ILSpy can emit invalid C# syntax like "(byte)(ref reference)" when IL converts a
        // merged managed pointer / bool flag with conv.u1. Rewrite it using Unsafe.AsPointer,
        // which preserves the exact pointer-to-integer conversion in valid unsafe C#.
        foreach (CastExpression cast in tree.Descendants.OfType<CastExpression>().ToList())
        {
            Expression inner = cast.Expression;
            while (inner is ParenthesizedExpression paren) inner = paren.Expression;
            if (inner is not DirectionExpression { FieldDirection: FieldDirection.Ref } direction) continue;
            if (cast.Type is not PrimitiveType) continue;
            var systemType = new MemberType { Target = new SimpleType("global"), MemberName = "System", IsDoubleColon = true };
            var unsafeType = new MemberType(
                new MemberType(
                    new MemberType(systemType.Clone(), "Runtime"),
                    "CompilerServices"),
                "Unsafe");
            var asRef = new InvocationExpression(
                new MemberReferenceExpression(new TypeReferenceExpression(unsafeType), "AsPointer"),
                new DirectionExpression(FieldDirection.Ref, direction.Expression.Clone()));
            var toUIntPtr = new CastExpression(
                new MemberType(systemType, "UIntPtr"),
                asRef);
            cast.ReplaceWith(new CastExpression(cast.Type.Clone(), new ParenthesizedExpression(toUIntPtr)));
            given++;
        }
        // Lowered C# local functions can have a hoisted "ref <>c__DisplayClass" parameter appended
        // after an optional parameter with a default value (CS1737). In lowered IL every call site
        // passes all arguments explicitly, so drop the stale default before any required parameter.
        foreach (MethodDeclaration method in tree.Descendants.OfType<MethodDeclaration>())
        {
            bool generated = method.Attributes.SelectMany(s => s.Attributes)
                .Any(a => a.Type.ToString().Contains("CompilerGenerated", StringComparison.Ordinal));
            if (!generated) continue;
            var parameters = method.Parameters.ToList();
            bool sawRequiredFromEnd = false;
            for (int i = parameters.Count - 1; i >= 0; i--)
            {
                if (parameters[i].DefaultExpression == null)
                {
                    sawRequiredFromEnd = true;
                    continue;
                }
                if (sawRequiredFromEnd)
                {
                    parameters[i].DefaultExpression = null;
                    given++;
                }
            }
        }
        return given;
    }
}

using ICSharpCode.Decompiler.CSharp.Syntax;

namespace Rewind.Output;

/// <summary>
/// Small, strictly sound C# 9 syntax normalizations for patterns that ILSpy can emit
/// when decompiling recovered IL2CPP assemblies targeting Unity's C# 9 compiler:
/// 1. <c>new (T1, T2) { ... }</c> -&gt; <c>new global::System.ValueTuple&lt;T1, T2&gt; { ... }</c>
///    (C# 9 rejects tuple syntax inside <c>new</c> object initializers).
/// 2. <c>__ldftn(T?.Member)</c> -&gt; <c>__ldftn(global::System.Nullable&lt;T&gt;.Member)</c>
///    (Roslyn parses <c>T?.</c> as null-conditional access inside <c>__ldftn</c> diagnostics).
/// </summary>
internal static class CSharp9Fixes
{
    public static int Apply(AstNode tree)
    {
        int fixedCount = 0;

        foreach (ObjectCreateExpression create in tree.Descendants.OfType<ObjectCreateExpression>().ToList())
        {
            if (create.Type is not TupleAstType tuple) continue;
            if (tuple.Elements.Count is < 2 or > 7) continue;

            var valueTuple = new MemberType
            {
                Target = new MemberType
                {
                    Target = new SimpleType("global"),
                    IsDoubleColon = true,
                    MemberName = "System",
                },
                MemberName = "ValueTuple",
            };
            foreach (TupleTypeElement element in tuple.Elements)
                valueTuple.TypeArguments.Add(element.Type.Clone());

            create.Type = valueTuple;
            fixedCount++;
        }

        foreach (InvocationExpression call in tree.Descendants.OfType<InvocationExpression>().ToList())
        {
            if (call.Target is not IdentifierExpression { Identifier: "__ldftn" }) continue;
            foreach (Expression arg in call.Arguments)
            {
                if (arg is MemberReferenceExpression { Target: TypeReferenceExpression typeRef } &&
                    typeRef.Type is ComposedType { HasNullableSpecifier: true } nullable &&
                    nullable.BaseType != null && nullable.PointerRank == 0 && nullable.ArraySpecifiers.Count == 0)
                {
                    var wrapped = new MemberType
                    {
                        Target = new MemberType
                        {
                            Target = new SimpleType("global"),
                            IsDoubleColon = true,
                            MemberName = "System",
                        },
                        MemberName = "Nullable",
                    };
                    wrapped.TypeArguments.Add(nullable.BaseType.Clone());
                    typeRef.Type = wrapped;
                    fixedCount++;
                }
            }
        }

        return fixedCount;
    }
}

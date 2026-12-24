using ICSharpCode.Decompiler.CSharp.Syntax;

namespace Rewind.Output;

/// <summary>
/// Flattens deeply nested trailing guard pyramids emitted by IL2CPP bounds checks into linear
/// early-throw guards.
///
/// When IL2CPP emits hundreds of bounds-checked array initializers sharing a single trailing
/// <c>throw new IndexOutOfRangeException();</c>, the C# decompiler nests every subsequent store
/// inside the previous <c>if ((uint)arr.Length &gt; i)</c> block. Beyond Roslyn's nesting limit
/// this causes <c>CS8078: An expression is too long or complex to compile</c>.
///
/// Transformation (only applied to pyramids of depth &gt;= 8 with no <c>else</c> clauses and
/// no colliding local variable declarations):
/// <code>
/// if (c1) { s1; if (c2) { s2; } } throw ex;
///   ==&gt;
/// if (!(c1)) throw ex; s1; if (!(c2)) throw ex; s2; throw ex;
/// </code>
/// Only fires when the outer guard is immediately followed by a single parameterless
/// <c>throw new T();</c> and every nested guard is the sole trailing statement of its block,
/// preserving exact evaluation order and exception semantics.
/// </summary>
internal static class FlattenNestedGuards
{
    private const int MinPyramidDepth = 8;

    public static int Apply(AstNode tree)
    {
        int flattened = 0;
        foreach (BlockStatement block in tree.Descendants.OfType<BlockStatement>().ToList())
        {
            var statements = block.Statements.ToList();
            for (int i = 0; i + 1 < statements.Count; i++)
            {
                if (statements[i] is not IfElseStatement outer) continue;
                if (statements[i + 1] is not ThrowStatement trailingThrow) continue;
                if (!IsPureThrow(trailingThrow)) continue;
                if (MeasureDepth(outer) < MinPyramidDepth) continue;
                if (HasCollidingLocals(block, outer)) continue;

                // Collect linear statements by walking down the trailing single-if chain.
                var replacements = new List<Statement>();
                IfElseStatement? current = outer;
                while (current != null)
                {
                    if (current.FalseStatement != null || current.TrueStatement is not BlockStatement body)
                    {
                        current.Remove();
                        replacements.Add(current);
                        break;
                    }

                    var guard = new IfElseStatement(
                        new UnaryOperatorExpression(UnaryOperatorType.Not,
                            new ParenthesizedExpression(current.Condition.Clone())),
                        new BlockStatement { Statements = { (Statement)trailingThrow.Clone() } });
                    replacements.Add(guard);

                    var inner = body.Statements.ToList();
                    IfElseStatement? next = null;
                    int limit = inner.Count;
                    if (limit > 0 && inner[^1] is IfElseStatement tailIf &&
                        tailIf.FalseStatement == null && tailIf.TrueStatement is BlockStatement)
                    {
                        next = tailIf;
                        limit--;
                    }
                    for (int k = 0; k < limit; k++)
                    {
                        inner[k].Remove();
                        replacements.Add(inner[k]);
                    }
                    current = next;
                }

                // Insert flattened statements directly before the trailing throw.
                foreach (Statement replacement in replacements)
                    block.Statements.InsertBefore(outer, replacement);
                outer.Remove();
                flattened++;
                break; // Block structure changed; outer loop continues safely to other blocks.
            }
        }
        return flattened;
    }

    private static bool IsPureThrow(ThrowStatement stmt) =>
        stmt.Expression is ObjectCreateExpression { Arguments.Count: 0, Initializer: null };

    private static int MeasureDepth(IfElseStatement start)
    {
        int depth = 0;
        IfElseStatement? current = start;
        while (current != null && current.FalseStatement == null &&
               current.TrueStatement is BlockStatement body)
        {
            depth++;
            current = body.Statements.LastOrDefault() as IfElseStatement;
        }
        return depth;
    }

    private static bool HasCollidingLocals(BlockStatement enclosing, IfElseStatement start)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (VariableDeclarationStatement decl in enclosing.Statements.OfType<VariableDeclarationStatement>())
            foreach (VariableInitializer v in decl.Variables)
                seen.Add(v.Name);

        IfElseStatement? current = start;
        while (current != null && current.FalseStatement == null &&
               current.TrueStatement is BlockStatement body)
        {
            var inner = body.Statements.ToList();
            int limit = inner.Count;
            IfElseStatement? next = null;
            if (limit > 0 && inner[^1] is IfElseStatement tailIf &&
                tailIf.FalseStatement == null && tailIf.TrueStatement is BlockStatement)
            {
                next = tailIf;
                limit--;
            }
            for (int k = 0; k < limit; k++)
            {
                if (inner[k] is VariableDeclarationStatement decl)
                {
                    foreach (VariableInitializer v in decl.Variables)
                        if (!seen.Add(v.Name)) return true;
                }
            }
            current = next;
        }
        return false;
    }
}

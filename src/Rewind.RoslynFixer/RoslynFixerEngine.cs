using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Rewind.RoslynFixer;

internal sealed class FixerReport
{
    [JsonPropertyName("schema")]
    public string Schema { get; set; } = "mobwind.roslyn-fixer/v1";

    [JsonPropertyName("src_dir")]
    public string SrcDir { get; set; } = "";

    [JsonPropertyName("dry_run")]
    public bool DryRun { get; set; }

    [JsonPropertyName("before_errors")]
    public int BeforeErrors { get; set; }

    [JsonPropertyName("after_errors")]
    public int AfterErrors { get; set; }

    [JsonPropertyName("passes")]
    public int Passes { get; set; }

    [JsonPropertyName("total_fixes")]
    public int TotalFixes { get; set; }

    [JsonPropertyName("fixes_by_rule")]
    public Dictionary<string, int> FixesByRule { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("remaining_by_code")]
    public Dictionary<string, int> RemainingByCode { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("modified_files")]
    public List<string> ModifiedFiles { get; set; } = [];
}

internal sealed class RoslynFixerEngine
{
    private static readonly Regex UnityUpgradableRe = new(
        @"\(UnityUpgradable\)\s*->\s*(?<target>[A-Za-z_][A-Za-z0-9_.]*)",
        RegexOptions.Compiled);

    private static readonly Regex UnassignedLocalRe = new(
        @"unassigned local variable '(?<name>[A-Za-z_][A-Za-z0-9_]*)'",
        RegexOptions.Compiled);

    private static readonly Regex AmbiguousUnityRe = new(
        @"ambiguous reference between '(?<a>[^']+)' and '(?<b>[^']+)'",
        RegexOptions.Compiled);

    private static readonly HashSet<string> BlockerCodes = new(StringComparer.Ordinal)
    {
        "CS0619", "CS1069", "CS1525", "CS1002", "CS1003", "CS1519", "CS8078",
    };

    private static readonly CSharpParseOptions ParseOptions =
        new(LanguageVersion.CSharp9);

    private static readonly CSharpCompilationOptions CompilationOptions =
        new(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Disable);

    public FixerReport Run(
        IReadOnlyList<(string Path, string Source)> files,
        IReadOnlyList<MetadataReference> references,
        int maxPasses = 4,
        string srcDirLabel = "")
    {
        var trees = files
            .Select(f => CSharpSyntaxTree.ParseText(SourceText.From(f.Source), ParseOptions, path: f.Path))
            .ToList();

        var report = new FixerReport { SrcDir = srcDirLabel };
        var modified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var initialComp = BuildCompilation(trees, references);
        var initialDiags = GetErrorDiagnostics(initialComp);
        report.BeforeErrors = initialDiags.Count;

        for (int pass = 1; pass <= maxPasses; pass++)
        {
            var comp = BuildCompilation(trees, references);
            var errors = GetErrorDiagnostics(comp);
            if (errors.Count == 0)
                break;

            var editsByTree = new Dictionary<SyntaxTree, List<(TextSpan Span, string Replacement, string Rule)>>();
            var declEdits = new Dictionary<SyntaxTree, List<(SyntaxNode Node, SyntaxNode Replacement, string Rule)>>();
            int passFixes = 0;

            void AddTextEdit(SyntaxTree tree, TextSpan span, string replacement, string rule)
            {
                if (!editsByTree.TryGetValue(tree, out var list))
                    editsByTree[tree] = list = [];
                if (list.Any(e => e.Span.IntersectsWith(span)))
                    return;
                list.Add((span, replacement, rule));
                passFixes++;
            }

            void AddDeclEdit(SyntaxTree tree, SyntaxNode node, SyntaxNode replacement, string rule)
            {
                if (!declEdits.TryGetValue(tree, out var list))
                    declEdits[tree] = list = [];
                if (list.Any(e => e.Node == node))
                    return;
                list.Add((node, replacement, rule));
                passFixes++;
            }

            var modelCache = new Dictionary<SyntaxTree, SemanticModel>();
            SemanticModel GetModel(SyntaxTree t)
            {
                if (!modelCache.TryGetValue(t, out var m))
                    modelCache[t] = m = comp.GetSemanticModel(t);
                return m;
            }

            var treeSet = new HashSet<SyntaxTree>(trees);
            var promotedDeclSpans = new HashSet<(SyntaxTree Tree, TextSpan Span)>();
            var initializedLocals = new HashSet<(SyntaxTree Tree, TextSpan Span)>();

            foreach (var diag in errors)
            {
                if (diag.Location.SourceTree is not { } tree || !treeSet.Contains(tree))
                    continue;
                string msg = diag.GetMessage();
                var root = tree.GetRoot();
                var node = root.FindNode(diag.Location.SourceSpan, getInnermostNodeForTie: true);

                switch (diag.Id)
                {
                    case "CS0619":
                    {
                        var m = UnityUpgradableRe.Match(msg);
                        if (!m.Success) break;
                        string target = m.Groups["target"].Value;
                        if (node is IdentifierNameSyntax id)
                        {
                            AddTextEdit(tree, id.Span, target, "CS0619");
                        }
                        else if (node is QualifiedNameSyntax qn)
                        {
                            AddTextEdit(tree, qn.Span, target, "CS0619");
                        }
                        break;
                    }

                    case "CS0122":
                    {
                        var model = GetModel(tree);
                        var symInfo = model.GetSymbolInfo(node);
                        var candidates = symInfo.Symbol != null
                            ? [symInfo.Symbol]
                            : symInfo.CandidateSymbols;
                        foreach (var sym in candidates)
                        {
                            foreach (var syntaxRef in sym.DeclaringSyntaxReferences)
                            {
                                if (!treeSet.Contains(syntaxRef.SyntaxTree))
                                    continue;
                                var declNode = syntaxRef.GetSyntax();
                                if (declNode is VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax fd })
                                    declNode = fd;
                                if (promotedDeclSpans.Contains((syntaxRef.SyntaxTree, declNode.Span)))
                                    continue;
                                var widened = WidenDeclaration(declNode);
                                if (widened != null)
                                {
                                    promotedDeclSpans.Add((syntaxRef.SyntaxTree, declNode.Span));
                                    AddDeclEdit(syntaxRef.SyntaxTree, declNode, widened, "CS0122");
                                }
                            }
                        }
                        break;
                    }

                    case "CS0165":
                    {
                        var m = UnassignedLocalRe.Match(msg);
                        if (!m.Success) break;
                        string localName = m.Groups["name"].Value;
                        var member = node.AncestorsAndSelf().FirstOrDefault(a =>
                            a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax);
                        if (member == null) break;
                        var decl = member.DescendantNodes()
                            .OfType<VariableDeclaratorSyntax>()
                            .FirstOrDefault(v => v.Identifier.ValueText == localName &&
                                                 v.Initializer == null &&
                                                 v.Parent is VariableDeclarationSyntax vds &&
                                                 vds.Type is not RefTypeSyntax);
                        if (decl != null && initializedLocals.Add((tree, decl.Span)))
                        {
                            var replacement = decl.WithInitializer(
                                SyntaxFactory.EqualsValueClause(
                                    SyntaxFactory.LiteralExpression(SyntaxKind.DefaultLiteralExpression)));
                            AddDeclEdit(tree, decl, replacement, "CS0165");
                        }
                        break;
                    }

                    case "CS0266":
                    {
                        var model = GetModel(tree);
                        ExpressionSyntax? expr = node as ExpressionSyntax ?? node.Ancestors().OfType<ExpressionSyntax>().FirstOrDefault();
                        if (expr == null) break;
                        // Avoid wrapping assignments, lambdas, throws, defaults, or null literals.
                        if (expr is AssignmentExpressionSyntax
                            or AnonymousFunctionExpressionSyntax
                            or ThrowExpressionSyntax
                            or DefaultExpressionSyntax
                            or CastExpressionSyntax) break;
                        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.NullLiteralExpression)) break;
                        var typeInfo = model.GetTypeInfo(expr);
                        var targetType = typeInfo.ConvertedType;
                        if (targetType == null || targetType.TypeKind == TypeKind.Error) break;
                        if (targetType.SpecialType == SpecialType.System_Void) break;
                        string typeName = targetType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                        if (typeName.Contains('<') && typeName.Contains('?')) break;
                        string castText = $"({typeName})({expr.ToFullString().Trim()})";
                        AddTextEdit(tree, expr.Span, castText, "CS0266");
                        break;
                    }

                    case "CS0104":
                    {
                        var m = AmbiguousUnityRe.Match(msg);
                        if (!m.Success) break;
                        string a = m.Groups["a"].Value;
                        string b = m.Groups["b"].Value;
                        string? chosen = null;
                        if (a.StartsWith("UnityEngine.", StringComparison.Ordinal)) chosen = a;
                        else if (b.StartsWith("UnityEngine.", StringComparison.Ordinal)) chosen = b;
                        if (chosen != null && node is IdentifierNameSyntax ambId)
                        {
                            AddTextEdit(tree, ambId.Span, "global::" + chosen, "CS0104");
                        }
                        break;
                    }
                }
            }

            if (passFixes == 0)
                break;

            var candidateTrees = new List<SyntaxTree>(trees);
            var passModified = new List<string>();
            var passRuleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            bool clearedBlocker = errors.Any(e => BlockerCodes.Contains(e.Id));

            for (int i = 0; i < candidateTrees.Count; i++)
            {
                var origTree = candidateTrees[i];
                var updatedTree = origTree;

                if (declEdits.TryGetValue(origTree, out var dList) && dList.Count > 0)
                {
                    var map = dList.ToDictionary(x => x.Node, x => x.Replacement);
                    var root = updatedTree.GetRoot();
                    var newRoot = root.ReplaceNodes(map.Keys, (orig, _) => map[orig]);
                    updatedTree = updatedTree.WithRootAndOptions(newRoot, ParseOptions);
                    foreach (var (_, _, rule) in dList)
                        passRuleCounts[rule] = passRuleCounts.GetValueOrDefault(rule) + 1;
                }

                if (editsByTree.TryGetValue(origTree, out var tList) && tList.Count > 0)
                {
                    // If structural declEdits also changed this tree, skip text edits on the same tree this pass
                    // so spans never collide — next pass picks them up with fresh exact spans.
                    if (updatedTree == origTree)
                    {
                        var text = origTree.GetText();
                        var changes = tList
                            .OrderByDescending(e => e.Span.Start)
                            .Select(e => new TextChange(e.Span, e.Replacement))
                            .ToList();
                        var newText = text.WithChanges(changes);
                        updatedTree = CSharpSyntaxTree.ParseText(newText, ParseOptions, path: origTree.FilePath);
                        foreach (var (_, _, rule) in tList)
                            passRuleCounts[rule] = passRuleCounts.GetValueOrDefault(rule) + 1;
                    }
                }

                if (updatedTree != origTree)
                {
                    candidateTrees[i] = updatedTree;
                    passModified.Add(origTree.FilePath);
                }
            }

            if (passModified.Count == 0)
                break;

            var afterComp = BuildCompilation(candidateTrees, references);
            var afterDiags = GetErrorDiagnostics(afterComp);
            // Roll back this pass only if errors grew AND we did not clear a declaration blocker.
            if (afterDiags.Count > errors.Count && !clearedBlocker)
                break;

            trees = candidateTrees;
            report.Passes = pass;
            foreach (var p in passModified) modified.Add(p);
            foreach (var (rule, cnt) in passRuleCounts)
            {
                report.FixesByRule[rule] = report.FixesByRule.GetValueOrDefault(rule) + cnt;
                report.TotalFixes += cnt;
            }
        }

        var finalComp = BuildCompilation(trees, references);
        var finalErrors = GetErrorDiagnostics(finalComp);
        report.AfterErrors = finalErrors.Count;
        foreach (var g in finalErrors.GroupBy(d => d.Id).OrderByDescending(g => g.Count()))
            report.RemainingByCode[g.Key] = g.Count();

        report.ModifiedFiles = modified.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        FinalTrees = trees;
        return report;
    }

    public List<SyntaxTree> FinalTrees { get; private set; } = [];

    private static CSharpCompilation BuildCompilation(
        List<SyntaxTree> trees,
        IReadOnlyList<MetadataReference> references) =>
        CSharpCompilation.Create("MobwindFixerCheck", trees, references, CompilationOptions);

    private static List<Diagnostic> GetErrorDiagnostics(CSharpCompilation comp) =>
        comp.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

    private static SyntaxNode? WidenDeclaration(SyntaxNode node)
    {
        if (node is FieldDeclarationSyntax fd)
            return fd.WithModifiers(WidenModifiers(fd.Modifiers));
        if (node is MethodDeclarationSyntax md)
        {
            if (md.Modifiers.Any(SyntaxKind.VirtualKeyword) ||
                md.Modifiers.Any(SyntaxKind.AbstractKeyword) ||
                md.Modifiers.Any(SyntaxKind.OverrideKeyword))
                return null;
            return md.WithModifiers(WidenModifiers(md.Modifiers));
        }
        if (node is PropertyDeclarationSyntax pd)
        {
            if (pd.Modifiers.Any(SyntaxKind.VirtualKeyword) ||
                pd.Modifiers.Any(SyntaxKind.AbstractKeyword) ||
                pd.Modifiers.Any(SyntaxKind.OverrideKeyword))
                return null;
            return pd.WithModifiers(WidenModifiers(pd.Modifiers));
        }
        if (node is BaseTypeDeclarationSyntax td)
            return td.WithModifiers(WidenModifiers(td.Modifiers));
        return null;
    }

    private static SyntaxTokenList WidenModifiers(SyntaxTokenList mods)
    {
        if (mods.Any(SyntaxKind.PrivateKeyword))
        {
            var idx = mods.IndexOf(SyntaxKind.PrivateKeyword);
            var priv = mods[idx];
            return mods.Replace(priv, SyntaxFactory.Token(priv.LeadingTrivia, SyntaxKind.InternalKeyword, priv.TrailingTrivia));
        }
        if (mods.Any(SyntaxKind.ProtectedKeyword) && !mods.Any(SyntaxKind.InternalKeyword))
        {
            return mods.Add(SyntaxFactory.Token(SyntaxFactory.TriviaList(), SyntaxKind.InternalKeyword, SyntaxFactory.TriviaList(SyntaxFactory.Space)));
        }
        return mods.Add(SyntaxFactory.Token(SyntaxFactory.TriviaList(), SyntaxKind.InternalKeyword, SyntaxFactory.TriviaList(SyntaxFactory.Space)));
    }
}

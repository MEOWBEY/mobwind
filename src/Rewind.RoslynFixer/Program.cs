using System.Text.Json;
using Microsoft.CodeAnalysis;
using Rewind.RoslynFixer;

string? srcDir = null;
string? refsFile = null;
string? reportPath = null;
int maxPasses = 4;
bool dryRun = false;

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--src" when i + 1 < args.Length:
            srcDir = args[++i];
            break;
        case "--refs-file" when i + 1 < args.Length:
            refsFile = args[++i];
            break;
        case "--report" when i + 1 < args.Length:
            reportPath = args[++i];
            break;
        case "--max-passes" when i + 1 < args.Length && int.TryParse(args[i + 1], out int p):
            maxPasses = Math.Max(1, p);
            i++;
            break;
        case "--dry-run":
            dryRun = true;
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
    }
}

if (string.IsNullOrWhiteSpace(srcDir) || !Directory.Exists(srcDir))
{
    Console.Error.WriteLine("Usage: rewind-fixer --src <cs-dir> --refs-file <refs.txt> [--max-passes 4] [--dry-run] [--report <out.json>]");
    return 2;
}

var refs = new List<MetadataReference>();
if (!string.IsNullOrWhiteSpace(refsFile) && File.Exists(refsFile))
{
    foreach (string raw in File.ReadAllLines(refsFile))
    {
        string line = raw.Trim();
        if (line.Length == 0 || !File.Exists(line)) continue;
        refs.Add(MetadataReference.CreateFromFile(line));
    }
}

var files = Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
    .Select(p => (p, File.ReadAllText(p)))
    .ToList();

var engine = new RoslynFixerEngine();
var report = engine.Run(files, refs, maxPasses: maxPasses, srcDirLabel: Path.GetFullPath(srcDir));
report.DryRun = dryRun;

if (!dryRun && report.ModifiedFiles.Count > 0)
{
    var modSet = new HashSet<string>(report.ModifiedFiles, StringComparer.OrdinalIgnoreCase);
    foreach (var tree in engine.FinalTrees)
    {
        if (modSet.Contains(tree.FilePath))
            File.WriteAllText(tree.FilePath, tree.GetText().ToString());
    }
}

string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
if (!string.IsNullOrWhiteSpace(reportPath))
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
    File.WriteAllText(reportPath, json + "\n");
}

Console.WriteLine(
    $"roslyn-fixer: {report.BeforeErrors} -> {report.AfterErrors} error(s) | " +
    $"{report.TotalFixes} fix(es) across {report.Passes} pass(es) | " +
    $"{report.ModifiedFiles.Count} file(s) {(dryRun ? "would change (dry-run)" : "updated")}");
foreach (var (rule, count) in report.FixesByRule.OrderByDescending(kv => kv.Value))
    Console.WriteLine($"  {rule}: {count}");
return 0;

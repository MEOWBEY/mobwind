using System.Reflection;
using System.Runtime.Loader;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: Rewind.SemanticOracle <original.dll> <roundtripped.dll>");
    return 2;
}

string origPath = Path.GetFullPath(args[0]);
string rtPath = Path.GetFullPath(args[1]);

var alcOrig = new AssemblyLoadContext("orig", isCollectible: true);
var alcRt = new AssemblyLoadContext("rt", isCollectible: true);
Assembly origAsm = alcOrig.LoadFromAssemblyPath(origPath);
Assembly rtAsm = alcRt.LoadFromAssemblyPath(rtPath);

Type origType = origAsm.GetType("OracleCorpus.HardPatterns")
    ?? throw new InvalidOperationException("OracleCorpus.HardPatterns missing in original");
Type rtType = rtAsm.GetType("OracleCorpus.HardPatterns")
    ?? throw new InvalidOperationException("OracleCorpus.HardPatterns missing in round-tripped");

MethodInfo[] methods = origType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
    .Where(m => m.GetParameters().Length == 0)
    .OrderBy(m => m.Name, StringComparer.Ordinal)
    .ToArray();

int passed = 0;
int failed = 0;

foreach (MethodInfo mOrig in methods)
{
    MethodInfo? mRt = rtType.GetMethod(mOrig.Name, BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
    if (mRt == null)
    {
        Console.WriteLine($"FAIL: {mOrig.Name} (missing in round-tripped assembly)");
        failed++;
        continue;
    }

    object? expected = mOrig.Invoke(null, null);
    object? actual = mRt.Invoke(null, null);

    bool equal = (expected, actual) switch
    {
        (float f1, float f2) => MathF.Abs(f1 - f2) <= 1e-5f,
        (double d1, double d2) => Math.Abs(d1 - d2) <= 1e-11,
        _ => Equals(expected, actual),
    };

    if (equal)
    {
        Console.WriteLine($"PASS: {mOrig.Name} => {expected}");
        passed++;
    }
    else
    {
        Console.WriteLine($"FAIL: {mOrig.Name} (expected={expected}, actual={actual})");
        failed++;
    }
}

Console.WriteLine($"ORACLE SUMMARY: {passed}/{passed + failed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

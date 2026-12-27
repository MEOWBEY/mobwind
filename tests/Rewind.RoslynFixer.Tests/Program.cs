using Microsoft.CodeAnalysis;
using Rewind.RoslynFixer;

var refs = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!
    .ToString()!
    .Split(Path.PathSeparator)
    .Where(File.Exists)
    .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
    .ToList();

var engine = new RoslynFixerEngine();
int passed = 0;

void Check(string name, bool cond, string detail = "")
{
    if (!cond) throw new InvalidOperationException($"FAIL: {name}" + (detail.Length > 0 ? $"\n{detail}" : ""));
    Console.WriteLine($"PASS: {name}");
    passed++;
}

// 1. CS0619 (UnityUpgradable -> new type)
{
    var files = new List<(string, string)>
    {
        ("UnityStub.cs", """
            namespace UnityEngine {
                [System.Obsolete("PhysicMaterial has been renamed to PhysicsMaterial. Please use PhysicsMaterial instead. (UnityUpgradable) -> PhysicsMaterial", true)]
                public class PhysicMaterial {}
                public class PhysicsMaterial {}
            }
            """),
        ("Ball.cs", """
            using UnityEngine;
            public class Ball {
                public PhysicMaterial mat;
            }
            """),
    };
    var rep = engine.Run(files, refs);
    Check("CS0619 reduced to 0 errors", rep.BeforeErrors > 0 && rep.AfterErrors == 0, $"before={rep.BeforeErrors}, after={rep.AfterErrors}");
    Check("CS0619 rule counted", rep.FixesByRule.GetValueOrDefault("CS0619") >= 1);
    string updatedBall = engine.FinalTrees.First(t => t.FilePath == "Ball.cs").GetText().ToString();
    Check("CS0619 replaced PhysicMaterial with PhysicsMaterial", updatedBall.Contains("PhysicsMaterial mat;", StringComparison.Ordinal), updatedBall);
}

// 2. CS0122 (in-compilation private field -> internal)
{
    var files = new List<(string, string)>
    {
        ("A.cs", "public class A { private int secret = 42; }"),
        ("B.cs", "public class B { public int Read(A a) => a.secret; }"),
    };
    var rep = engine.Run(files, refs);
    Check("CS0122 reduced to 0 errors", rep.BeforeErrors > 0 && rep.AfterErrors == 0, $"before={rep.BeforeErrors}, after={rep.AfterErrors}");
    string updatedA = engine.FinalTrees.First(t => t.FilePath == "A.cs").GetText().ToString();
    Check("CS0122 widened private to internal", updatedA.Contains("internal int secret", StringComparison.Ordinal), updatedA);
}

// 3. CS0165 (unassigned local -> = default)
{
    var files = new List<(string, string)>
    {
        ("Local.cs", """
            public class Local {
                public int Run(bool flag) {
                    int x;
                    if (flag) x = 5;
                    return x;
                }
            }
            """),
    };
    var rep = engine.Run(files, refs);
    Check("CS0165 reduced to 0 errors", rep.BeforeErrors > 0 && rep.AfterErrors == 0, $"before={rep.BeforeErrors}, after={rep.AfterErrors}");
    Check("CS0165 rule counted", rep.FixesByRule.GetValueOrDefault("CS0165") >= 1);
}

// 4. CS0266 (missing explicit cast)
{
    var files = new List<(string, string)>
    {
        ("Cast.cs", """
            public enum Mode { A = 0, B = 1 }
            public class Cast {
                public Mode Convert(int v) { return v; }
            }
            """),
    };
    var rep = engine.Run(files, refs);
    Check("CS0266 reduced to 0 errors", rep.BeforeErrors > 0 && rep.AfterErrors == 0, $"before={rep.BeforeErrors}, after={rep.AfterErrors}");
    Check("CS0266 rule counted", rep.FixesByRule.GetValueOrDefault("CS0266") >= 1);
}

// 5. CS0104 (ambiguous UnityEngine vs System.Diagnostics Debug)
{
    var files = new List<(string, string)>
    {
        ("UnityDebug.cs", "namespace UnityEngine { public static class Debug { public static void Log(string s) {} } }"),
        ("Amb.cs", """
            using UnityEngine;
            using System.Diagnostics;
            public class Amb {
                public void Go() { Debug.Log("hi"); }
            }
            """),
    };
    var rep = engine.Run(files, refs);
    Check("CS0104 reduced to 0 errors", rep.BeforeErrors > 0 && rep.AfterErrors == 0, $"before={rep.BeforeErrors}, after={rep.AfterErrors}");
    string updatedAmb = engine.FinalTrees.First(t => t.FilePath == "Amb.cs").GetText().ToString();
    Check("CS0104 qualified UnityEngine.Debug", updatedAmb.Contains("global::UnityEngine.Debug", StringComparison.Ordinal), updatedAmb);
}

// 6. Negative regression: ref local must NOT receive `= default` on CS0165.
{
    var files = new List<(string, string)>
    {
        ("RefLocal.cs", """
            public class RefLocal {
                public int Read(ref int slot, bool flag) {
                    ref int r = ref slot;
                    int x;
                    if (flag) x = r;
                    return x;
                }
            }
            """),
    };
    var rep = engine.Run(files, refs);
    string updated = engine.FinalTrees.First(t => t.FilePath == "RefLocal.cs").GetText().ToString();
    Check("CS0165 ref local not given = default", !updated.Contains("ref int r = default", StringComparison.Ordinal), updated);
    Check("CS0165 value local still initialized", rep.AfterErrors == 0, $"after={rep.AfterErrors}\n{updated}");
}

// 7. Negative regression: CS0165 skips uninitialized ref local declaration safely.
{
    var files = new List<(string, string)>
    {
        ("RefUninit.cs", """
            public class RefUninit {
                public int Read(ref int slot, bool flag) {
                    ref int r;
                    if (flag) r = ref slot;
                    return r;
                }
            }
            """),
    };
    var rep = engine.Run(files, refs);
    string updated = engine.FinalTrees.First(t => t.FilePath == "RefUninit.cs").GetText().ToString();
    Check("CS0165 bare ref local skipped safely", !updated.Contains("= default", StringComparison.Ordinal), updated);
}

Console.WriteLine($"ALL {passed} ROSLYN FIXER ASSERTIONS PASSED.");

using System.Diagnostics;
using Rewind.Binary;
using Rewind.Input;
using Rewind.Metadata;
using Rewind.Model;
using Rewind.Output;

namespace Rewind.Cli;

internal static class Program
{
    private const string Usage = """
        rewind - Unity IL2CPP decompiler

        usage:
          rewind info <input>                 show what the input is and whether it can be read
          rewind dump <input> [-o <dir>]      write dump.cs: every type and member with addresses and offsets
          rewind decompile <input> [-o <dir>] rebuild the .NET assemblies with recovered method bodies and write
                                              C# source (assemblies/, src/, recovery-report.tsv, recovery-evidence.jsonl)
          rewind source <assembly.dll> [-o <dir>] re-export C# from an existing recovered managed assembly

        <input> may be a game folder, the game's .exe, an APK / XAPK / APKS / AAB, an IPA,
        or the IL2CPP binary itself (GameAssembly.dll, libil2cpp.so, UnityFramework).

        options:
          -o, --out <dir>        output directory (default: ./rewind-out)
          --metadata <file>      use this global-metadata.dat instead of searching for one
          --binary <file>        use this native binary instead of searching for one
          --abi <name>           preferred Android ABI inside a package (arm64-v8a, armeabi-v7a, x86_64, x86)
          --unity <version>      Unity version, when it cannot be detected (e.g. 2022.3.33f1)
          --assembly <name>      decompile: only this assembly (repeatable; default: all)
          --method-filter <text> decompile: only recover methods whose full name contains <text> (case-insensitive)
          --retry-incomplete <p> decompile: skip methods marked clean with matching native SHA-256 in <p>
                                 (recovery-evidence.jsonl or output folder; dev triage mode)
          --no-source            decompile: write the assemblies only, skip C# source
          --csharp <version>     decompile: write source for this C# version (default: the latest). Unity's own
                                 compiler is C# 9: use 9 for source that is to go back into a Unity project
          --raw-closures        keep compiler-generated local functions and closures as members
          --no-source-fp32      source export: disable explicit FP32 rounding preservation (A/B)
          --source-type <name>  source: exact top-level type to export (repeatable)
          --state-machines       decompile: write iterators and async methods as the classes the compiler made of
                                 them (no "yield return" or "await")
          --sanitize-names       decompile/source: in the source, write names that are no C# identifiers (compiler-made
                                 names, names a renaming tool left) as legal ones, the same one for the same name
                                 everywhere, and list them in name-map.tsv; the assemblies keep the original names
          --unity-compat         decompile/source: normalize IL2CPP-internal BCL, UniTask, and ctor-call shapes
                                 for real Unity/netstandard2.1/UPM compilation (opt-in; leaves assemblies intact)
          --signatures <path>    decompile: signature file or folder for recognizing runtime functions
          --burst-image <file>   decompile: original ARM64 ELF Burst AOT dependency (requires --burst-sha256)
          --burst-sha256 <hash>  decompile: complete SHA-256 of that exact dependency
          --unity-image <file>   decompile: original ARM64 ELF Unity runtime for native request binding
          --unity-sha256 <hash>  decompile: complete SHA-256 of that exact runtime
          --burst-package <APK>  decompile: complete original ARM64 native package (requires both images)
          --burst-package-sha256 <hash>  complete SHA-256 of that exact package
          --threads <n>          decompile: recover method bodies on this many threads (default: one per processor,
                                 or REWIND_THREADS). The output is the same for any number; 1 keeps the debugging
                                 traces of one method together
          -v, --verbose          print progress details
        """;

    private sealed class Options
    {
        public string Command = "";
        public string? Input, OutDir, Metadata, Binary, Abi, Unity, Signatures, CSharp, BurstImage, BurstSha256, UnityImage, UnitySha256, BurstPackage, BurstPackageSha256, RetryIncomplete, MethodFilter;
        public bool StateMachines, SanitizeNames, RawClosures, NoSourceFp32, UnityCompat;
        public List<string> SourceTypes = [];
        public int Threads;
        public List<string> Assemblies = [];
        public bool Verbose, NoSource;




}

    private static int Main(string[] args)
    {
        // The desktop app reads this tool's output through a pipe and asks for UTF-8, so that paths outside the
        // console's code page come through intact. The console's code page is changed only when asked.
        if (Environment.GetEnvironmentVariable("REWIND_UTF8_OUTPUT") == "1")
        {
            try
            {
                Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            }
            catch (IOException)
            {
                // No console to change.
            }
        }

        // Method recovery walks deep expression trees recursively; give it room.
        int exit = 0;
        var worker = new Thread(() => exit = Run(args), 1 << 30);
        worker.Start();
        worker.Join();
        return exit;
    }

    private static int Run(string[] args)
    {
        Options? o = Parse(args);
        if (o == null)
        {
            Console.WriteLine(Usage);
            return 2;
        }

        try
        {
            return o.Command switch
            {
                "info" => Info(o),
                "dump" => Dump(o),
                "decompile" => Decompile(o),
                "source" => Source(o),
                _ => UnknownCommand(o.Command),
            };
        }
        catch (InputException e)
        {
            Console.Error.WriteLine("error: " + e);
            return 1;
        }
        catch (MetadataFormatException e)
        {
            Console.Error.WriteLine("error: " + e);
            return e.NotStandardFormat ? 3 : 1;
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException or FormatException)
        {
            Console.Error.WriteLine("error: " + e);
            return 1;
        }
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"error: unknown command '{command}'");
        Console.WriteLine(Usage);
        return 2;
    }

    private static Options? Parse(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help") return null;
        var o = new Options { Command = args[0] };
        for (int i = 1; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a)
            {
                case "-o" or "--out": o.OutDir = Next(); break;
                case "--metadata": o.Metadata = Next(); break;
                case "--binary": o.Binary = Next(); break;
                case "--abi": o.Abi = Next(); break;
                case "--unity": o.Unity = Next(); break;
                case "--signatures": o.Signatures = Next(); break;
                case "--burst-image" or "--burst-sha256" or "--unity-image" or "--unity-sha256" or "--burst-package" or "--burst-package-sha256":
                    string? value = Next();
                    if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal) ||
                        (a switch { "--burst-image" => o.BurstImage != null, "--burst-sha256" => o.BurstSha256 != null,
                            "--unity-image" => o.UnityImage != null, "--unity-sha256" => o.UnitySha256 != null,
                            "--burst-package" => o.BurstPackage != null, _ => o.BurstPackageSha256 != null }))
                    {
                        Console.Error.WriteLine($"error: {a} requires one value and may be specified only once");
                        return null;
                    }
                    if (a == "--burst-image") o.BurstImage = value;
                    else if (a == "--burst-sha256") o.BurstSha256 = value;
                    else if (a == "--unity-image") o.UnityImage = value;
                    else if (a == "--unity-sha256") o.UnitySha256 = value;
                    else if (a == "--burst-package") o.BurstPackage = value;
                    else o.BurstPackageSha256 = value;
                    break;
                case "--csharp": o.CSharp = Next(); break;
                case "--state-machines": o.StateMachines = true; break;
                case "--sanitize-names": o.SanitizeNames = true; break;
                case "--unity-compat": o.UnityCompat = true; break;
                case "--raw-closures": o.RawClosures = true; break;
                case "--no-source-fp32": o.NoSourceFp32 = true; break;
                case "--source-type":
                    if (Next() is not { } typeName) return null;
                    o.SourceTypes.Add(typeName); break;
                case "--threads":
                    if (!int.TryParse(Next(), out o.Threads) || o.Threads < 1)
                    {
                        Console.Error.WriteLine("error: --threads takes a number of threads, 1 or more");
                        return null;
                    }
                    break;
                case "--assembly": if (Next() is { } name) o.Assemblies.Add(name); break;
                case "--method-filter":
                    if (Next() is not { } filter || string.IsNullOrWhiteSpace(filter))
                    {
                        Console.Error.WriteLine("error: --method-filter requires a non-empty substring");
                        return null;
                    }
                    o.MethodFilter = filter;
                    break;
                case "--retry-incomplete":
                    if (Next() is not { } prev || string.IsNullOrWhiteSpace(prev))
                    {
                        Console.Error.WriteLine("error: --retry-incomplete requires a recovery-evidence.jsonl path or output folder");
                        return null;
                    }
                    o.RetryIncomplete = prev;
                    break;
                case "--no-source": o.NoSource = true; break;
                case "-v" or "--verbose": o.Verbose = true; break;
                default:
                    if (a.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"error: unknown option '{a}'");
                        return null;
                    }
                    if (o.Input != null)
                    {
                        Console.Error.WriteLine($"error: unexpected argument '{a}'");
                        return null;
                    }
                    o.Input = a;
                    break;
            }
        }
        if (o.SourceTypes.Count != 0 && o.Command != "source")
        {
            Console.Error.WriteLine("error: --source-type is only supported by the source command");
            return null;
        }
        if ((o.RetryIncomplete != null || o.MethodFilter != null) && o.Command != "decompile")
        {
            Console.Error.WriteLine("error: --retry-incomplete and --method-filter are only supported by the decompile command");
            return null;
        }
        if (o.Input == null)
        {
            Console.Error.WriteLine("error: no input given");
            return null;
        }
        if ((o.BurstImage == null) != (o.BurstSha256 == null) ||
            (o.UnityImage == null) != (o.UnitySha256 == null) ||
            (o.BurstPackage == null) != (o.BurstPackageSha256 == null) ||
            o.BurstPackage != null && (o.BurstImage == null || o.UnityImage == null) ||
            (o.BurstImage != null || o.UnityImage != null || o.BurstPackage != null) && o.Command != "decompile")
        {
            Console.Error.WriteLine("error: pair each native input with its SHA-256 for decompile; the package also requires both native images");
            return null;
        }
        if (new[] { o.BurstSha256, o.UnitySha256, o.BurstPackageSha256 }.Any(hash =>
                hash != null && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))))
        {
            Console.Error.WriteLine("error: native dependency hashes require complete SHA-256 values");
            return null;
        }
        return o;
    }

    private static (GameInput Input, NativeImage Image, Il2CppModel Model) Load(Options o)
    {
        var sw = Stopwatch.StartNew();
        GameInput input = InputResolver.Resolve(o.Input!, o.Metadata, o.Binary, o.Abi);
        UnityVersion? unity = input.UnityVersion;
        if (o.Unity != null)
        {
            if (!UnityVersion.TryParse(o.Unity, out UnityVersion parsed))
                throw new InputException($"'{o.Unity}' is not a Unity version (expected something like 2022.3.33f1).");
            unity = parsed;
        }

        Console.WriteLine($"binary:   {input.BinaryName} ({input.Binary.Length / 1048576.0:F1} MB)");
        Console.WriteLine($"metadata: {input.MetadataName} ({input.Metadata.Length / 1048576.0:F1} MB)");
        foreach (string note in input.Notes) Console.WriteLine("note:     " + note);

        NativeImage image = NativeImage.Load(input.Binary, input.BinaryName);
        Il2CppModel model = Il2CppModel.Load(image, input.Metadata, unity, o.Verbose ? Console.WriteLine : null);

        Console.WriteLine($"target:   {image.Format} {image.Arch} ({image.Os}), Unity {unity?.ToString() ?? "version not detected"}, " +
                          $"metadata v{MetaVersion.Describe(model.Version)}");
        Console.WriteLine($"content:  {model.Assemblies.Length} assemblies, {model.Types.Length} types, {model.Methods.Length} methods, " +
                          $"{model.MethodInsts.Length} generic instantiations");
        if (o.Verbose) Console.WriteLine($"loaded in {sw.ElapsedMilliseconds} ms");
        return (input, image, model);
    }

    private static int Info(Options o)
    {
        var (_, image, model) = Load(o);
        int withBody = model.Methods.Count(m => m.Address != 0);
        int distinct = model.MethodsByAddress.Count;
        Console.WriteLine($"code:     {withBody} methods have native bodies at {distinct} distinct addresses" +
                          (withBody > distinct ? $" ({withBody - distinct} share code with another method)" : ""));
        Console.WriteLine("assemblies:");
        foreach (AssemblyModel a in model.Assemblies.OrderByDescending(a => a.Types.Count))
            Console.WriteLine($"  {a.Name,-48} {a.Types.Count,6} types");
        _ = image;
        return 0;
    }

    private static int Decompile(Options o)
    {
        var (input, image, model) = Load(o);
        string outDir = Path.GetFullPath(o.OutDir ?? "rewind-out");
        if ((o.BurstImage != null || o.UnityImage != null || o.BurstPackage != null) && image is not ElfImage { Arch: CpuArch.Arm64, PointerSize: 8 })
            throw new NotSupportedException("Native auxiliary inputs require an ARM64 ELF program.");

        Rewind.Analysis.ProgramAnalysis? program = null;
        // x64 code is read as Windows code (its calling convention, its exception tables): x64 code built for
        // another system passes arguments in other registers, and read that way every call would be wrong.
        bool otherX64 = image.Arch == CpuArch.X64 && image.Format != ImageFormat.PE;
        if (image.Arch is CpuArch.X64 or CpuArch.Arm64 && !otherX64)
        {
            // ("--signatures none": no library, only what Rewind finds without one.)
            IEnumerable<string> files = o.Signatures == null
                ? Rewind.Analysis.Runtime.HelperDiscovery.DefaultSignatureFiles()
                : o.Signatures == "none" ? []
                : Directory.Exists(o.Signatures) ? Directory.EnumerateFiles(o.Signatures, "*.sig") : [o.Signatures];
            var found = Rewind.Analysis.Runtime.HelperDiscovery.Discover(model, files, Console.WriteLine, requireCompatible: o.Signatures is not (null or "none"));
            Directory.CreateDirectory(outDir);
            File.WriteAllText(Path.Combine(outDir, "helper-discovery.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                schema = "rewind.helper-discovery/v1",
                binarySha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input.Binary)),
                targetUnity = o.Unity ?? model.UnityVersion?.ToString(),
                signaturePath = found.SignaturePath,
                signatureSha256 = found.SignaturePath is { } signaturePath ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(signaturePath))) : null,
                source = found.Source,
                exactVersion = found.ExactVersion,
                report = found.MatchReport,
                helpers = found.Helpers.ByAddress.OrderBy(p => p.Key).Select(p => new { address = $"0x{p.Key:X}", info = p.Value, stage = found.MatchReport?.Stage.TryGetValue(p.Key, out var stage) == true ? stage.ToString() : "StructuralOrImport" })
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            Console.WriteLine($"runtime:  {found.Kinds} kinds of support function identified using {found.Source}");
            if (found.Kinds < 20)
                Console.WriteLine("warning:  the runtime's support functions were not recognized (no signature library matches this " +
                                  "Unity version and build configuration); method bodies will be largely incomplete.");
            else if (!found.ExactVersion)
                Console.WriteLine($"note:     target Unity version is unchanged; runtime fingerprints were evaluated from {found.Source}.");
            program = new Rewind.Analysis.ProgramAnalysis(model, found.Helpers, found.Context);
            if (o.BurstImage != null)
            {
                var identity = program.BindBurstImage(o.BurstImage, o.BurstSha256!);
                Console.WriteLine($"burst:    {identity.Path}, {identity.Bytes} bytes, SHA-256 {identity.Sha256}");
            }
            if (o.UnityImage != null)
            {
                var identity = program.BindUnityImage(o.UnityImage, o.UnitySha256!);
                Console.WriteLine($"runtime:  {identity.Path}, {identity.Bytes} bytes, SHA-256 {identity.Sha256}");
            }
            if (o.BurstPackage != null)
            {
                var identity = program.BindBurstPackage(o.BurstPackage, o.BurstPackageSha256!);
                Console.WriteLine($"package:  {identity.Path}, {identity.Bytes} bytes, SHA-256 {identity.Sha256}");
            }
        }
        else
        {
            Console.WriteLine(otherX64
                ? "note:     x64 method bodies are recovered for Windows builds only so far (x64 code for other systems passes arguments " +
                  "differently); this build gets complete types and signatures, with placeholder bodies."
                : $"note:     method bodies are recovered for x64 and ARM64 code only so far; this {image.Arch} build gets complete " +
                  "types and signatures, with placeholder bodies.");
        }

        var options = new DecompileOptions
        {
            OutputDirectory = outDir,
            WriteSource = !o.NoSource,
            Log = Console.WriteLine,
        };
        if (o.CSharp != null) options.Language = ParseLanguage(o.CSharp);
        options.StateMachines = o.StateMachines;
        options.SanitizeNames = o.SanitizeNames;
        options.UnityCompat = o.UnityCompat;
        options.RawClosures = o.RawClosures;
        options.PreserveFloatBoundaries = !o.NoSourceFp32;
        options.RetryIncomplete = o.RetryIncomplete;
        options.MethodFilter = o.MethodFilter;
        options.Threads = o.Threads;
        if (o.Assemblies.Count != 0)
        {
            var wanted = new HashSet<string>(o.Assemblies.Select(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? a[..^4] : a), StringComparer.OrdinalIgnoreCase);
            var missing = wanted.Where(w => !model.Assemblies.Any(a => string.Equals(a.Name, w, StringComparison.OrdinalIgnoreCase))).ToList();
            if (missing.Count != 0) throw new InputException("no such assembly in this game: " + string.Join(", ", missing));
            options.Assemblies = a => wanted.Contains(a.Name);
        }
        DecompileResult result = Rewind.Output.Decompiler.Run(model, program, options);
        Console.WriteLine($"done:     output in {outDir}");
        _ = result;
        return 0;
    }

    private static int Source(Options o)
    {
        string outDir = Path.GetFullPath(o.OutDir ?? "rewind-source");
        var options = new DecompileOptions
        {
            StateMachines = o.StateMachines,
            SanitizeNames = o.SanitizeNames,
            UnityCompat = o.UnityCompat,
            RawClosures = o.RawClosures,
            PreserveFloatBoundaries = !o.NoSourceFp32,
            SourceTypes = o.SourceTypes.Count == 0 ? null : new HashSet<string>(o.SourceTypes, StringComparer.Ordinal),
            Log = Console.WriteLine,
        };
        if (o.CSharp != null) options.Language = ParseLanguage(o.CSharp);
        var result = Rewind.Output.Decompiler.ExportSource(o.Input!, outDir, options);
        Console.WriteLine($"source: {result.Types} types, {result.TypesWithErrors} with decompiler errors, output {outDir}");
        return result.Types == 0 || result.TypesWithErrors != 0 ? 1 : 0;
    }

    /// <summary>"9", "9.0", "7.3", "latest" as a version of the C# language.</summary>
    private static ICSharpCode.Decompiler.CSharp.LanguageVersion ParseLanguage(string text)
    {
        if (text.Equals("latest", StringComparison.OrdinalIgnoreCase)) return ICSharpCode.Decompiler.CSharp.LanguageVersion.Latest;
        string[] parts = text.Split('.');
        if (parts.Length is 1 or 2 && int.TryParse(parts[0], out int major) && major is >= 1 and <= 99)
        {
            int minor = 0;
            if (parts.Length == 1 || (int.TryParse(parts[1], out minor) && minor is >= 0 and <= 9))
            {
                var version = (ICSharpCode.Decompiler.CSharp.LanguageVersion)(major * 100 + minor);
                if (Enum.IsDefined(version)) return version;
            }
        }
        throw new InputException($"'{text}' is not a C# version the source writer knows (expected something like 9 or 7.3).");
    }

    private static int Dump(Options o)
    {
        var (_, _, model) = Load(o);
        string outDir = Path.GetFullPath(o.OutDir ?? "rewind-out");
        Directory.CreateDirectory(outDir);
        var sw = Stopwatch.StartNew();
        string dumpPath = Path.Combine(outDir, "dump.cs");
        new DumpWriter(model).Write(dumpPath);
        Console.WriteLine($"wrote {dumpPath} ({new FileInfo(dumpPath).Length / 1048576.0:F1} MB, {sw.ElapsedMilliseconds} ms)");
        return 0;
    }
}

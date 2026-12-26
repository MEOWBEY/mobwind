// Reusable Unity 6 headless Android IL2CPP ARM64 Release APK builder template.
// Place in Assets/Editor/AndroidBuildRunner.cs and run:
//   Unity.exe -batchmode -quit -nographics -projectPath <proj> -buildTarget Android \
//     -executeMethod AndroidBuildRunner.BuildApk -logFile <log>
// Pass -rebuildAddressables to force cleaning and rebuilding Addressables content.
// Pass -apkOut <path/to/app.apk> to override the default output path.
#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

public static class AndroidBuildRunner
{
    public static void BuildApk()
    {
        string[] args = Environment.GetCommandLineArgs();
        string apkPath = GetArg(args, "-apkOut") ?? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "builds", "App_Release.apk"));
        bool forceAddr = args.Contains("-rebuildAddressables");

        // Release + OptimizeSize avoids the 7+ GB debug .o cache created by Development | AllowDebugging.
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel26;
        PlayerSettings.Android.targetSdkVersion = AndroidSdkVersions.AndroidApiLevel36;
        PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Android, ManagedStrippingLevel.Minimal);
        PlayerSettings.SetIl2CppCompilerConfiguration(NamedBuildTarget.Android, Il2CppCompilerConfiguration.Release);
        PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.Android, Il2CppCodeGeneration.OptimizeSize);

        var addrSettings = AddressableAssetSettingsDefaultObject.Settings;
        string addrDir = Path.Combine(UnityEngine.AddressableAssets.Addressables.BuildPath, "Android");
        if (addrSettings != null && (forceAddr || !Directory.Exists(addrDir) || !File.Exists(Path.Combine(addrDir, "catalog.bin"))))
        {
            AddressableAssetSettings.CleanPlayerContent(addrSettings.ActivePlayerDataBuilder);
            AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult addrResult);
            if (!string.IsNullOrEmpty(addrResult.Error))
            {
                Debug.LogError($"[AndroidBuildRunner] Addressables build FAILED: {addrResult.Error}");
                EditorApplication.Exit(10);
                return;
            }
            Debug.Log($"[AndroidBuildRunner] Addressables build SUCCEEDED in {addrResult.Duration:F1}s");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(apkPath) ?? ".");
        string[] scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = apkPath,
            target = BuildTarget.Android,
            targetGroup = BuildTargetGroup.Android,
            options = BuildOptions.None,
        });

        BuildSummary summary = report.summary;
        Debug.Log($"[AndroidBuildRunner] BUILD RESULT: {summary.result} | Errors={summary.totalErrors} | Warnings={summary.totalWarnings} | Size={summary.totalSize} bytes | Time={summary.totalTime}");
        if (summary.result != BuildResult.Succeeded)
        {
            foreach (var step in report.steps)
                foreach (var msg in step.messages)
                    if (msg.type == LogType.Error || msg.type == LogType.Exception)
                        Debug.LogError($"[BuildStep:{step.name}] {msg.content}");
            EditorApplication.Exit(20);
        }
    }

    private static string GetArg(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }
}
#endif

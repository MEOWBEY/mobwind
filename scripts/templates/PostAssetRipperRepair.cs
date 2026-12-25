// Drop into Assets/Editor/PostAssetRipperRepair.cs OR evaluate via `unity command script eval`.
// Universal one-click Post-AssetRipper repair for Unity 6 / URP / Addressables / TMP / Localization projects.
//
// Menu: Tools/Mobwind/Run Full Post-AssetRipper Repair
// CLI:  Unity.exe -batchmode -projectPath <proj> -executeMethod Mobwind.Editor.PostAssetRipperRepair.RunFromCli -catalogPath <path/to/catalog.bin>
//
// Repairs performed:
//   1. Exact Addressables sync from original APK/build catalog.bin (restores all custom addresses,
//      PresentationOverrides aliases, Localization Table/Locale keys, exact extension casing, and labels).
//   2. Dynamic TMP_FontAsset external atlas PNGs: reimports RGBA32 -> SingleChannel Alpha8 Uncompressed Readable
//      (fixes tiny/garbled Arabic, CJK, and dynamic glyph corruption) + wires Arabic/CJK fallbacks in TMP_Settings.
//   3. UI/Icon/Sprite PNGs imported as TextureImporterType.Default -> Sprite.
//   4. QualitySettings check: upgrades active tier off shadowless "Very Low" when shadows are disabled.
//   5. Summary audit of remaining DummyShaderTextExporter shaders and unresolved catalog keys.

#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using TMPro;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEngine;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.ResourceLocations;

namespace Mobwind.Editor
{
    public static class PostAssetRipperRepair
    {
        private static readonly string[] UiPathHints =
        {
            "/UI/", "/Icons/", "/Sprites/", "/Profile/", "/Avatars/", "/Frames/",
            "/Boosters/", "/Shop/", "/Daily/", "/Seasonal/", "/HUD/", "/Badges/", "/Candy/"
        };

        [MenuItem("Tools/Mobwind/Run Full Post-AssetRipper Repair")]
        public static void RunInteractive()
        {
            string catalogPath = EditorUtility.OpenFilePanel(
                "Select Original Build Addressables catalog.bin (Cancel to skip catalog sync)",
                Path.GetDirectoryName(Application.dataPath) ?? "",
                "bin");
            string report = RunAll(string.IsNullOrEmpty(catalogPath) ? null : catalogPath);
            Debug.Log(report);
            EditorUtility.DisplayDialog("Mobwind Post-AssetRipper Repair", report, "OK");
        }

        public static void RunFromCli()
        {
            string catalogPath = null;
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "-catalogPath") catalogPath = args[i + 1];
            }
            string report = RunAll(catalogPath);
            Debug.Log(report);
        }

        public static string RunAll(string catalogPath = null)
        {
            var log = new List<string> { "=== MOBWIND ONE-CLICK POST-ASSETRIPPER REPAIR ===" };
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            log.Add(RepairDynamicTmpAtlases());
            log.Add(RepairUiSpriteImporters());
            if (!string.IsNullOrEmpty(catalogPath) && File.Exists(catalogPath))
                log.Add(SyncAddressablesFromCatalogBin(catalogPath));
            else
                log.Add("[CatalogSync] Skipped (no catalog.bin path supplied).");
            log.Add(RepairQualitySettingsShadows());
            log.Add(AuditDummyShaders());

            AssetDatabase.SaveAssets();
            return string.Join("\n", log);
        }

        public static string RepairDynamicTmpAtlases()
        {
            int checkedFonts = 0, fixedAtlases = 0, wiredFallbacks = 0;
            string[] fontGuids = AssetDatabase.FindAssets("t:TMP_FontAsset");
            var dynamicFallbacks = new List<TMP_FontAsset>();

            foreach (string guid in fontGuids)
            {
                string fontPath = AssetDatabase.GUIDToAssetPath(guid);
                var font = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(fontPath);
                if (font == null) continue;
                checkedFonts++;

                if (font.atlasPopulationMode == AtlasPopulationMode.Dynamic)
                {
                    if (font.name.IndexOf("Arabic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        font.name.IndexOf("CJK", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        font.name.IndexOf("Noto", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        dynamicFallbacks.Add(font);
                    }

                    if (font.atlasTextures != null)
                    {
                        foreach (var tex in font.atlasTextures)
                        {
                            if (tex == null) continue;
                            string texPath = AssetDatabase.GetAssetPath(tex);
                            if (string.IsNullOrEmpty(texPath) || !texPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                                continue;
                            var ti = AssetImporter.GetAtPath(texPath) as TextureImporter;
                            if (ti == null) continue;

                            bool needsFix = ti.textureType != TextureImporterType.SingleChannel
                                || !ti.isReadable
                                || ti.sRGBTexture
                                || ti.textureCompression != TextureImporterCompression.Uncompressed;
                            if (needsFix)
                            {
                                ti.textureType = TextureImporterType.SingleChannel;
                                var settings = new TextureImporterSettings();
                                ti.ReadTextureSettings(settings);
                                settings.singleChannelComponent = TextureImporterSingleChannelComponent.Alpha;
                                settings.readable = true;
                                settings.sRGBTexture = false;
                                settings.mipmapEnabled = false;
                                settings.npotScale = TextureImporterNPOTScale.None;
                                ti.SetTextureSettings(settings);
                                ti.textureCompression = TextureImporterCompression.Uncompressed;
                                ti.SaveAndReimport();
                                fixedAtlases++;
                            }
                        }
                    }

                    if (fixedAtlases > 0)
                    {
                        font.ClearFontAssetData(false);
                        EditorUtility.SetDirty(font);
                    }
                }
            }

            // Wire Arabic/CJK dynamic fallbacks into TMP_Settings.fallbackFontAssets if not already present
            var tmpSettings = TMP_Settings.instance;
            if (tmpSettings != null && dynamicFallbacks.Count > 0)
            {
                var list = TMP_Settings.fallbackFontAssets ?? new List<TMP_FontAsset>();
                foreach (var fb in dynamicFallbacks)
                {
                    if (!list.Contains(fb))
                    {
                        list.Add(fb);
                        wiredFallbacks++;
                    }
                }
                if (wiredFallbacks > 0) EditorUtility.SetDirty(tmpSettings);
            }

            return $"[TMP Atlases] checked={checkedFonts}, fixedToAlpha8={fixedAtlases}, wiredFallbacks={wiredFallbacks}";
        }

        public static string RepairUiSpriteImporters()
        {
            int fixedSprites = 0;
            foreach (string path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) ||
                    !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (path.IndexOf("Atlas", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    path.IndexOf("SDF", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (!UiPathHints.Any(h => path.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;

                var ti = AssetImporter.GetAtPath(path) as TextureImporter;
                if (ti != null && ti.textureType == TextureImporterType.Default)
                {
                    ti.textureType = TextureImporterType.Sprite;
                    ti.spriteImportMode = SpriteImportMode.Single;
                    ti.alphaIsTransparency = true;
                    ti.SaveAndReimport();
                    fixedSprites++;
                }
            }
            return $"[UI Sprites] fixedDefaultToSprite={fixedSprites}";
        }

        public static string SyncAddressablesFromCatalogBin(string catalogPath)
        {
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            if (settings == null)
                return "[CatalogSync] ERROR: AddressableAssetSettings not found in project.";
            var defaultGroup = settings.DefaultGroup;

            var loadMethod = typeof(BinaryContentCatalogData).GetMethod(
                "LoadFromFile", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (loadMethod == null)
                return "[CatalogSync] ERROR: BinaryContentCatalogData.LoadFromFile not found (check Addressables 2.x).";

            var ccd = (ContentCatalogData)loadMethod.Invoke(null, new object[] { catalogPath, false });
            var createLocMethod = typeof(ContentCatalogData).GetMethod(
                "CreateCustomLocator", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            var locator = (IResourceLocator)createLocMethod.Invoke(ccd, new object[] { "", null });

            var byGuid = new Dictionary<string, AddressableAssetEntry>();
            var byAddr = new Dictionary<string, AddressableAssetEntry>();
            foreach (var g in settings.groups)
            {
                if (g == null) continue;
                foreach (var e in g.entries)
                {
                    byGuid[e.guid] = e;
                    byAddr[e.address] = e;
                }
            }

            var pathByLower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var pathsByFileName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in AssetDatabase.GetAllAssetPaths())
            {
                if (!p.StartsWith("Assets/", StringComparison.Ordinal)) continue;
                pathByLower[p] = p;
                var fn = Path.GetFileName(p);
                if (!pathsByFileName.TryGetValue(fn, out var list))
                    pathsByFileName[fn] = list = new List<string>();
                list.Add(p);
            }

            var keyToIds = new Dictionary<string, HashSet<string>>();
            foreach (var kObj in locator.Keys)
            {
                if (!(kObj is string k)) continue;
                if (k.Length == 32 && k.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) continue;
                if (!locator.Locate(k, typeof(UnityEngine.Object), out IList<IResourceLocation> locs) || locs == null || locs.Count == 0)
                    continue;

                var ids = new HashSet<string>();
                foreach (var loc in locs)
                {
                    if (string.IsNullOrEmpty(loc.InternalId)) continue;
                    string id = loc.InternalId;
                    int br = id.IndexOf('[');
                    if (br > 0) id = id.Substring(0, br);
                    if (id.StartsWith("Assets/", StringComparison.Ordinal) || id.StartsWith("Packages/", StringComparison.Ordinal))
                        ids.Add(id);
                }
                if (ids.Count > 0) keyToIds[k] = ids;
            }

            var addressMap = new Dictionary<string, string>();
            var labelMap = new Dictionary<string, HashSet<string>>();
            foreach (var kv in keyToIds)
            {
                bool isLabel = kv.Value.Count > 1 || kv.Key.StartsWith("Locale-", StringComparison.Ordinal)
                    || kv.Key == "default" || kv.Key == "Preload";
                if (isLabel)
                {
                    foreach (var id in kv.Value)
                    {
                        if (!labelMap.TryGetValue(id, out var ls)) labelMap[id] = ls = new HashSet<string>();
                        ls.Add(kv.Key);
                    }
                }
                else
                {
                    addressMap[kv.Key] = kv.Value.First();
                }
            }

            string ResolvePath(string internalId)
            {
                if (pathByLower.TryGetValue(internalId, out var exact)) return exact;
                if (internalId.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    string mapped = "Assets/" + internalId;
                    if (pathByLower.TryGetValue(mapped, out var pkgHit)) return pkgHit;
                    foreach (var ext in new[] { ".framework/", ".bundle/", ".plugin/" })
                    {
                        if (mapped.IndexOf(ext, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            string renamed = mapped.Replace(ext, ext.Replace('.', '_'));
                            if (pathByLower.TryGetValue(renamed, out var renHit)) return renHit;
                        }
                    }
                }
                string fn = Path.GetFileName(internalId);
                if (pathsByFileName.TryGetValue(fn, out var cands) && cands.Count > 0)
                {
                    if (cands.Count == 1) return cands[0];
                    string parent = Path.GetFileName(Path.GetDirectoryName(internalId) ?? "");
                    var pHit = cands.FirstOrDefault(c => c.IndexOf("/" + parent + "/", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (pHit != null) return pHit;
                    return cands.FirstOrDefault(c => c.StartsWith("Assets/Game/", StringComparison.Ordinal)) ?? cands[0];
                }
                return null;
            }

            int exactCount = 0, updated = 0, added = 0, labelsAdded = 0, unresolved = 0;
            foreach (var kv in addressMap)
            {
                string addr = kv.Key, internalId = kv.Value;
                if (byAddr.TryGetValue(addr, out var cur))
                {
                    exactCount++;
                    SyncLabels(settings, cur, labelMap, internalId, ref labelsAdded);
                    continue;
                }
                string assetPath = ResolvePath(internalId);
                string guid = assetPath != null ? AssetDatabase.AssetPathToGUID(assetPath) : null;
                if (string.IsNullOrEmpty(guid)) { unresolved++; continue; }

                if (byGuid.TryGetValue(guid, out var existing))
                {
                    existing.SetAddress(addr);
                    byAddr[addr] = existing;
                    updated++;
                }
                else
                {
                    var entry = settings.CreateOrMoveEntry(guid, defaultGroup, false, false);
                    entry.SetAddress(addr);
                    byGuid[guid] = entry;
                    byAddr[addr] = entry;
                    added++;
                }
                SyncLabels(settings, byGuid[guid], labelMap, internalId, ref labelsAdded);
            }

            EditorUtility.SetDirty(defaultGroup);
            EditorUtility.SetDirty(settings);
            return $"[CatalogSync] total={addressMap.Count}, exact={exactCount}, updated={updated}, added={added}, labelsAdded={labelsAdded}, unresolved={unresolved}";
        }

        private static void SyncLabels(AddressableAssetSettings settings, AddressableAssetEntry entry,
            Dictionary<string, HashSet<string>> labelMap, string internalId, ref int labelsAdded)
        {
            if (!labelMap.TryGetValue(internalId, out var ls)) return;
            foreach (var l in ls)
            {
                if (!entry.labels.Contains(l))
                {
                    settings.AddLabel(l);
                    entry.SetLabel(l, true, true);
                    labelsAdded++;
                }
            }
        }

        public static string RepairQualitySettingsShadows()
        {
            int cur = QualitySettings.GetQualityLevel();
            string[] names = QualitySettings.names;
            if (QualitySettings.shadows != ShadowQuality.Disable || names.Length <= 1)
                return $"[QualitySettings] OK (tier={cur} '{(cur < names.Length ? names[cur] : "?")}', shadows={QualitySettings.shadows})";

            int target = Array.FindIndex(names, n => n.Equals("High", StringComparison.OrdinalIgnoreCase));
            if (target < 0) target = names.Length - 1;
            QualitySettings.SetQualityLevel(target, true);
            return $"[QualitySettings] Upgraded tier {cur} -> {target} ('{names[target]}', shadows={QualitySettings.shadows})";
        }

        public static string AuditDummyShaders()
        {
            int dummy = 0;
            foreach (string path in AssetDatabase.GetAllAssetPaths())
            {
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase))
                    continue;
                string head = File.ReadAllText(path);
                if (head.Contains("DummyShaderTextExporter")) dummy++;
            }
            return $"[Shaders] remainingDummyShaders={dummy}";
        }
    }
}
#endif

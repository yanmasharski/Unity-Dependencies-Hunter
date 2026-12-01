// #define HUNT_ADDRESSABLES // uncomment to allow Addressables assets detection

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
#if UNITY_2021_2_OR_NEWER
using UnityEditor.Build;
#endif
#if HUNT_ADDRESSABLES
using UnityEditor.AddressableAssets;
#endif
using UnityEngine;
using UnityEngine.U2D;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

// ReSharper disable once CheckNamespace
namespace DependenciesHunter
{
    /// <summary>
    /// Lists all unreferenced assets in a project.
    /// </summary>
    public class AllProjectAssetsReferencesWindow : EditorWindow
    {
        private class Result
        {
            public Result(bool findUnreferencedOnly)
            {
                FindUnreferencedOnly = findUnreferencedOnly;
            }

            public List<AssetData> Assets { get; } = new List<AssetData>();
            public Dictionary<string, int> RefsByTypes { get; } = new Dictionary<string, int>();
            public string OutputDescription { get; set; }
            public bool FindUnreferencedOnly { get; }
        }

        private int DeleteUnreferencedAssets(List<AssetData> assets)
        {
            var deletedAssetCount = 0;
            foreach (var resultAsset in assets)
            {
                var hasDeletedAsset = AssetDatabase.DeleteAsset(resultAsset.Path);
                if (hasDeletedAsset)
                {
                    deletedAssetCount += 1;
                }
            }

            if (deletedAssetCount > 0)
            {
                AssetDatabase.Refresh();
            }
            
            return deletedAssetCount;
        }

        private class AnalysisSettings
        {
            public bool FindUnreferencedOnly { get; set; } = true;

            /// <summary>
            /// Set to true to scan also for Addressables AssetReference properties
            /// NOTE: this might make scanning longer.
            /// </summary>
            public bool ScanForAssetReferences { get; set; }
            
            public readonly List<string> DefaultIgnorePatterns = new List<string>
            {
                "/Resources/",
                "/Editor/",
                "/Editor Default Resources/",
                "/ThirdParty/",
                "ProjectSettings/",
                "Packages/",
                @"\.asmdef$",
                @"link\.xml$",
                @"\.csv$",
                @"\.md$",
                @"\.json$",
                @"\.xml$",
                @"\.txt$",
                // ReSharper disable StringLiteralTypo
                @"\.cginc",
                @"\.spriteatlas"
                // ReSharper enable StringLiteralTypo
            };
            
            public List<string> IgnoredPatterns
            {
                get
                {
                    if (IgnoredPatternsAsset == null)
                        return DefaultIgnorePatterns;
                    return IgnoredPatternsAsset.IgnoredPatterns;
                }
            }

            public bool IsIgnoredPatternsAssetUsed => IgnoredPatternsAsset != null;
            public bool TriedLoadingIgnoredPatterns { get; private set; }

            public IgnoredPatternsAsset IgnoredPatternsAsset { get; private set; }

            private const string IgnoredPatternsFileName = "DependenciesHunterIgnorePatterns.asset";
            private static readonly string IgnoredPatternsFilePath = Path.Combine("Assets/Editor", IgnoredPatternsFileName);

            public void CreateIgnoredPatternsAsset()
            {
                try
                {
                    if (!AssetDatabase.IsValidFolder("Assets/Editor"))
                    {
                        AssetDatabase.CreateFolder("Assets", "Editor");
                    }
                    
                    var asset = CreateInstance<IgnoredPatternsAsset>();
                    asset.IgnoredPatterns = new List<string>(DefaultIgnorePatterns);

                    AssetDatabase.CreateAsset(asset, IgnoredPatternsFilePath);
                    AssetDatabase.SaveAssets();
                    AssetDatabase.Refresh();

                    IgnoredPatternsAsset = asset;
                }
                catch (Exception e)
                {
                    Debug.LogError($"Failed to save SearchIgnorePatterns: {e}");
                }
            }

            public void TryLoadIgnoredPatternsAsset()
            {
                try
                {
                    TriedLoadingIgnoredPatterns = true;
                    
                    if (!File.Exists(IgnoredPatternsFilePath))
                    {
                        return;
                    }

                    IgnoredPatternsAsset = AssetDatabase.LoadAssetAtPath<IgnoredPatternsAsset>(IgnoredPatternsFilePath);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Failed to load IgnoredPatterns file: {e}");
                }
            }

            public void DeleteIgnoredPatternsAsset()
            {
                try
                {
                    if (File.Exists(IgnoredPatternsFilePath))
                    {
                        File.Delete(IgnoredPatternsFilePath);
                    }
                }
                catch (Exception e)
                {
                    Debug.LogError($"Failed to delete IgnoredPatterns file: {e}");
                }
                finally
                {
                    AssetDatabase.Refresh();
                }
            }
        }

        private class IgnoredPatternsAsset : ScriptableObject
        {
            // ReSharper disable once InconsistentNaming
            public List<string> IgnoredPatterns = new List<string>();
        }
        
        private class OutputSettings
        {
            public const int PageSize = 50;

            public int? PageToShow { get; set; }

            public string PathFilter { get; set; }
            public string TypeFilter { get; set; }
            // ReSharper disable once IdentifierTypo
            // ReSharper disable once UnusedAutoPropertyAccessor.Local
            public bool ShowAddressables { get; set; }
            public bool ShowUnreferencedOnly { get; set; }
            public bool ShowAssetsWithWarningsOnly { get; set; }
            public bool HideResourcesWithZeroRefs { get; set; }

            /// <summary>
            /// Sorting types.
            /// By type: 0: A-Z, 1: Z-A
            /// By path: 2: A-Z, 3: Z-A
            /// By size: 4: A-Z, 5: Z-A
            ///
            /// </summary>
            public int SortType { get; set; }
        }

        private ProjectAssetsAnalysisUtilities _service;
        
        private Result _result;
        private OutputSettings _outputSettings;
        private AnalysisSettings _analysisSettings;
        
        private Vector2 _pagesScroll = Vector2.zero;
        private Vector2 _typesScroll = Vector2.zero;
        private Vector2 _assetsScroll = Vector2.zero;
        private bool _analysisSettingsFoldout;
        private bool _searchPatternsSettingsFoldout;

        // Incremental-refresh cache
        private Dictionary<string, string[]> _forwardDepsCache;
        private Dictionary<string, List<string>> _reverseDepsCache;
        private Dictionary<string, HashSet<string>> _textGuidsCache;
        private DateTime _lastScanTime;
        private (bool scanAssetRefs, bool binary) _lastScanSettings;

        private List<AssetData> _filteredAssets;
        private string _cachedPathFilter;
        private string _cachedTypeFilter;
        private bool _cachedShowAddressables;
        private bool _cachedShowUnreferencedOnly;
        private bool _cachedShowAssetsWithWarningsOnly;
        private bool _cachedHideResourcesWithZeroRefs;

        [MenuItem("Tools/Dependencies Hunter/Find Unreferenced Assets")]
        public static void LaunchUnreferencedAssetsWindow()
        {
            GetWindow<AllProjectAssetsReferencesWindow>("Assets References");
        }

        private void PopulateUnreferencedAssetsList()
        {
            _result = new Result(_analysisSettings.FindUnreferencedOnly);
            _outputSettings = new OutputSettings();
            _filteredAssets = null;

            _service = new ProjectAssetsAnalysisUtilities();

            Clear();

            if (!_result.FindUnreferencedOnly)
                _outputSettings.ShowUnreferencedOnly = false;

            _outputSettings.PageToShow = 0;

            var stopWatch = new Stopwatch();
            stopWatch.Start();

            Show();

            var binarySerialization = EditorSettings.serializationMode != SerializationMode.ForceText;

            DependenciesMapUtilities.FillReverseDependenciesMap(
                _analysisSettings.ScanForAssetReferences,
                binarySerialization,
                out _reverseDepsCache,
                out _forwardDepsCache,
                out _textGuidsCache);

            _lastScanTime = DateTime.UtcNow;
            _lastScanSettings = (_analysisSettings.ScanForAssetReferences, binarySerialization);

            DependenciesMapUtilities.SaveCache(_forwardDepsCache, _textGuidsCache, _lastScanTime,
                _lastScanSettings.scanAssetRefs, _lastScanSettings.binary);

            EditorUtility.ClearProgressBar();

            BuildResultFromMap(_reverseDepsCache);

            SortByPath();

            EditorUtility.ClearProgressBar();

            stopWatch.Stop();
            Debug.Log($"Scanning took: {stopWatch.Elapsed.TotalSeconds} sec");
        }

        private void RefreshUnreferencedAssetsList()
        {
            if (_reverseDepsCache == null || _forwardDepsCache == null)
            {
                PopulateUnreferencedAssetsList();
                return;
            }

            var binarySerialization = EditorSettings.serializationMode != SerializationMode.ForceText;

            // Settings that affect how the map is built require a full re-scan
            if (_lastScanSettings != (_analysisSettings.ScanForAssetReferences, binarySerialization))
            {
                PopulateUnreferencedAssetsList();
                return;
            }

            _result = new Result(_analysisSettings.FindUnreferencedOnly);
            _outputSettings = new OutputSettings();
            _filteredAssets = null;

            _service = new ProjectAssetsAnalysisUtilities();

            if (!_result.FindUnreferencedOnly)
                _outputSettings.ShowUnreferencedOnly = false;

            _outputSettings.PageToShow = 0;

            var stopWatch = new Stopwatch();
            stopWatch.Start();

            Show();

            DependenciesMapUtilities.RefreshReverseDependenciesMap(
                _analysisSettings.ScanForAssetReferences,
                binarySerialization,
                _forwardDepsCache,
                _reverseDepsCache,
                ref _textGuidsCache,
                _lastScanTime);

            _lastScanTime = DateTime.UtcNow;

            DependenciesMapUtilities.SaveCache(_forwardDepsCache, _textGuidsCache, _lastScanTime,
                _lastScanSettings.scanAssetRefs, _lastScanSettings.binary);

            EditorUtility.ClearProgressBar();

            BuildResultFromMap(_reverseDepsCache);

            SortByPath();

            EditorUtility.ClearProgressBar();

            stopWatch.Stop();
            Debug.Log($"Refresh took: {stopWatch.Elapsed.TotalSeconds} sec");
        }

        private void BuildResultFromMap(Dictionary<string, List<string>> map)
        {
            var compiledPatterns = ProjectAssetsAnalysisUtilities.CompileIgnorePatterns(_analysisSettings.IgnoredPatterns);

            var filteredOutput = new StringBuilder();
            filteredOutput.AppendLine("Assets ignored by pattern:");

            var count = 0;
            foreach (var mapElement in map)
            {
                EditorUtility.DisplayProgressBar("Unreferenced Assets", "Searching for unreferenced assets",
                    (float)count / map.Count);
                count++;

                var warning = string.Empty;
                var referencesCount = mapElement.Value.Count;

                if (referencesCount == 1)
                {
                    var type = AssetDatabase.GetMainAssetTypeAtPath(mapElement.Key);
                    if (type == typeof(Texture2D))
                    {
                        var reference = mapElement.Value[0];
                        var referenceType = AssetDatabase.GetMainAssetTypeAtPath(reference);
                        if (referenceType == typeof(SpriteAtlas))
                        {
                            warning = $"Sprite references only its atlas {reference}";
                            referencesCount = 0;
                        }
                    }
                }

                if (_result.FindUnreferencedOnly && referencesCount != 0)
                    continue;

                var validForOutput = ProjectAssetsAnalysisUtilities.IsValidForOutput(mapElement.Key, compiledPatterns);
                var validAssetType = _service.IsValidAssetType(mapElement.Key, validForOutput);

                if (!validAssetType)
                    continue;

                if (validForOutput)
                    _result.Assets.Add(AssetData.Create(mapElement.Key, referencesCount, warning));
                else
                    filteredOutput.AppendLine(mapElement.Key);
            }

            foreach (var g in _result.Assets.GroupBy(x => x.TypeName))
                _result.RefsByTypes[g.Key] = g.Count();

#if HUNT_ADDRESSABLES
            if (_result.FindUnreferencedOnly)
            {
                var addressablesCount = _result.Assets.Count(x => x.IsAddressable);
                var nonAddressablesCount = _result.Assets.Count - addressablesCount;
                _result.OutputDescription = $"Result. Unreferenced Assets: Total = {_result.Assets.Count} " +
                                            $"Addressables = {addressablesCount} Common = {nonAddressablesCount}";
            }
            else
            {
                var unreferencedTotalCount = _result.Assets.Count(x => x.ReferencesCount == 0);
                var unreferencedAddressablesCount = _result.Assets.Count(x => x.IsAddressable && x.ReferencesCount == 0);
                var unreferencedCommonCount = unreferencedTotalCount - unreferencedAddressablesCount;
                _result.OutputDescription = $"Result. Assets: Total = {_result.Assets.Count} " +
                                            $"Unreferenced = {unreferencedTotalCount} " +
                                            $"Unreferenced Addressables = {unreferencedAddressablesCount} " +
                                            $"Unreferenced Common = {unreferencedCommonCount}";
            }
#else
            if (_result.FindUnreferencedOnly)
            {
                _result.OutputDescription = $"Result. Unreferenced Assets: {_result.Assets.Count}";
            }
            else
            {
                var unreferencedTotalCount = _result.Assets.Count(x => x.ReferencesCount == 0);
                _result.OutputDescription = $"Result. Assets: Total = {_result.Assets.Count} Unreferenced = {unreferencedTotalCount}";
            }
#endif

            Debug.Log(filteredOutput.ToString());
            Debug.Log(_result.OutputDescription);
            filteredOutput.Clear();
        }

        private static void Clear()
        {
            EditorUtility.UnloadUnusedAssetsImmediate();
        }

        private void OnGUI()
        {
            GUIUtilities.HorizontalLine();

            EditorGUILayout.BeginHorizontal();
            
            GUILayout.FlexibleSpace();
            
            var prevColor = GUI.color;
            GUI.color = Color.green;
            
            if (GUILayout.Button("Run Analysis", GUILayout.Width(300f)))
            {
                PopulateUnreferencedAssetsList();
            }

            var hasCache = _reverseDepsCache != null;
            GUI.color = hasCache ? Color.cyan : Color.gray;
            GUI.enabled = hasCache;

            if (GUILayout.Button("Refresh", GUILayout.Width(120f)))
            {
                RefreshUnreferencedAssetsList();
            }

            GUI.enabled = true;
            GUI.color = prevColor;

            GUILayout.FlexibleSpace();
            
            EditorGUILayout.EndHorizontal();
            
            GUIUtilities.HorizontalLine();
            
            OnAnalysisSettingsGUI();
            
            GUIUtilities.HorizontalLine();

            if (_result == null)
            {
                return;
            }
            
            if (_result.Assets.Count == 0)
            {
                EditorGUILayout.LabelField("No assets found");
                return;
            }
            
            if (IsFilterDirty())
                RebuildFilteredAssets();

            var filteredAssets = _filteredAssets;
            
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField(_result.OutputDescription);
            
            if (filteredAssets.Count < 1000)
            {
                if (GUILayout.Button("Save to Clipboard", GUILayout.Width(250f)))
                {
                    var toClipboard = new StringBuilder();

                    toClipboard.AppendLine($"Unreferenced Assets [{filteredAssets.Count}]:");

                    foreach (var asset in filteredAssets)
                    {
                        toClipboard.AppendLine($"[{asset.TypeName}][{asset.ReadableSize}] {asset.Path}");
                    }

                    EditorGUIUtility.systemCopyBuffer = toClipboard.ToString();
                }
            }

            EditorGUILayout.EndHorizontal();

            _pagesScroll = EditorGUILayout.BeginScrollView(_pagesScroll);

            EditorGUILayout.BeginHorizontal();
            
            prevColor = GUI.color;
            GUI.color = !_outputSettings.PageToShow.HasValue ? Color.yellow : Color.white;

            if (GUILayout.Button("All", GUILayout.Width(30f)))
            {
                _outputSettings.PageToShow = null;
            }

            GUI.color = prevColor;
            
            var totalCount = filteredAssets.Count;
            var pagesCount = totalCount / OutputSettings.PageSize + (totalCount % OutputSettings.PageSize > 0 ? 1 : 0);

            for (var i = 0; i < pagesCount; i++)
            {
                prevColor = GUI.color;
                GUI.color = _outputSettings.PageToShow == i ? Color.yellow : Color.white;

                if (GUILayout.Button((i + 1).ToString(), GUILayout.Width(30f)))
                {
                    _outputSettings.PageToShow = i;
                }

                GUI.color = prevColor;
            }

            if (_outputSettings.PageToShow.HasValue && _outputSettings.PageToShow > pagesCount - 1)
            {
                _outputSettings.PageToShow = pagesCount - 1;
            }

            if (_outputSettings.PageToShow.HasValue && pagesCount == 0)
            {
                _outputSettings.PageToShow = null;
            }

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndScrollView();
            
            GUIUtilities.HorizontalLine();
        
            EditorGUILayout.BeginHorizontal();

            var textFieldStyle = EditorStyles.textField;
            var prevTextFieldAlignment = textFieldStyle.alignment;
            textFieldStyle.alignment = TextAnchor.MiddleCenter;
            
            _outputSettings.PathFilter = EditorGUILayout.TextField("Path Contains:", 
                _outputSettings.PathFilter, GUILayout.Width(400f));

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.BeginHorizontal();

#if HUNT_ADDRESSABLES
            _outputSettings.ShowAddressables = EditorGUILayout.Toggle("Show Addressables:",
                _outputSettings.ShowAddressables);
#endif

            if (!_result.FindUnreferencedOnly)
            {
                _outputSettings.ShowUnreferencedOnly = EditorGUILayout.Toggle("Unreferenced Only:",
                    _outputSettings.ShowUnreferencedOnly);
            }

            _outputSettings.ShowAssetsWithWarningsOnly = EditorGUILayout.Toggle(new GUIContent("Implicitly Unused Only", "E.g. when sprite is only used by its atlas"),
                _outputSettings.ShowAssetsWithWarningsOnly);

            _outputSettings.HideResourcesWithZeroRefs = EditorGUILayout.Toggle(new GUIContent("Hide Resources with 0 refs", "Hide assets in /Resources/ folders with zero references"),
                _outputSettings.HideResourcesWithZeroRefs);

            textFieldStyle.alignment = prevTextFieldAlignment;

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.BeginHorizontal();
            
            prevColor = GUI.color;

            var sortType = _outputSettings.SortType;
            
            GUI.color = sortType == 0 || sortType == 1 ? Color.yellow : Color.white;
            var orderType = sortType == 1 ? "Z-A" : "A-Z";
            if (GUILayout.Button("Sort by type " + orderType, GUILayout.Width(150f)))
            {
                SortByType();
            }
        
            GUI.color = sortType == 2 || sortType == 3 ? Color.yellow : Color.white;
            orderType = sortType == 3 ? "Z-A" : "A-Z";
            if (GUILayout.Button("Sort by path " + orderType, GUILayout.Width(150f)))
            {
                SortByPath();
            }
            
            GUI.color = sortType == 4 || sortType == 5 ? Color.yellow : Color.white;
            orderType = sortType == 5 ? "Z-A" : "A-Z";
            if (GUILayout.Button("Sort by size " + orderType, GUILayout.Width(150f)))
            {
                SortBySize();
            }
            
            GUI.color = prevColor;
            
            GUILayout.FlexibleSpace();

            if (filteredAssets.Count > 0)
            {
                var toDeleteCount = filteredAssets.Count(a => !a.IsAddressable && a.ReferencesCount == 0);

                if (toDeleteCount > 0)
                {
                    var tooltipPostfix = string.Empty;
#if HUNT_ADDRESSABLES
                    tooltipPostfix += " and won't delete Addressables";
#endif
                    if (GUILayout.Button(new GUIContent($"Delete [{toDeleteCount}] Unreferenced Assets", 
                            "Deletes currently filtered assets" + tooltipPostfix), GUILayout.Width(250f)))
                    {
                        var assetsToDelete = filteredAssets.Where(a => !a.IsAddressable && a.ReferencesCount == 0)
                            .ToList();
                        var deletedCount = DeleteUnreferencedAssets(assetsToDelete);
                        Debug.Log($"Deleted {deletedCount} assets");
                        EditorUtility.DisplayDialog("DependenciesHunter", $"Deleted {deletedCount} assets", "Ok");
                    }
                }
            }

            EditorGUILayout.EndHorizontal();

            GUIUtilities.HorizontalLine();

            _typesScroll = EditorGUILayout.BeginScrollView(_typesScroll);
            
            EditorGUILayout.BeginHorizontal();

            prevColor = GUI.color;
            GUI.color = string.IsNullOrEmpty(_outputSettings.TypeFilter) ? Color.yellow : Color.white;
            
            if (GUILayout.Button("All Types", GUILayout.Width(100f)))
            {
                _outputSettings.TypeFilter = string.Empty;
            }
            
            var prevAlignment = GUI.skin.button.alignment;
            GUI.skin.button.alignment = TextAnchor.MiddleLeft;

            foreach (var typeInfo in _result.RefsByTypes)
            {
                GUI.color = _outputSettings.TypeFilter == typeInfo.Key ? Color.yellow : Color.white;

                var typeName = typeInfo.Key;
                var dotIndex = typeName.LastIndexOf(".", StringComparison.Ordinal);

                if (dotIndex != -1 && dotIndex + 1 < typeName.Length - 3)
                {
                    typeName = typeName.Substring(dotIndex + 1);
                }
                
                if (GUILayout.Button($"[{typeInfo.Value}] {typeName}", GUILayout.Width(150f)))
                {
                    _outputSettings.TypeFilter = typeInfo.Key;
                }
            }

            GUI.skin.button.alignment = prevAlignment;
            GUI.color = prevColor;

            EditorGUILayout.EndHorizontal();
            
            EditorGUILayout.EndScrollView();

            GUIUtilities.HorizontalLine();
            
            _assetsScroll = GUILayout.BeginScrollView(_assetsScroll);

            EditorGUILayout.BeginVertical();

            for (var i = 0; i < filteredAssets.Count; i++)
            {
                if (_outputSettings.PageToShow.HasValue)
                {
                    var page = _outputSettings.PageToShow.Value;
                    if (i < page * OutputSettings.PageSize || i >= (page + 1) * OutputSettings.PageSize)
                    {
                        continue;
                    }
                }
                
                var asset = filteredAssets[i];
                EditorGUILayout.BeginHorizontal();
                
                prevColor = GUI.color;

                var color = Color.white;
                if (!asset.ValidType)
                {
                    color = Color.red;
                }
                else if (!string.IsNullOrEmpty(asset.Warning))
                {
                    color = Color.yellow;
                }

                GUI.color = color;
                
                if (string.IsNullOrEmpty(asset.Warning))
                {
                    EditorGUILayout.LabelField(i.ToString(), GUILayout.Width(40f));
                }
                else
                {
                    asset.Foldout = EditorGUILayout.Foldout(asset.Foldout, $"{i} (i)");
                }

                var typeStr = asset.TypeName.Length > 13 ? asset.TypeName.Substring(0, 13) + ".." : asset.TypeName;
                EditorGUILayout.LabelField(typeStr, GUILayout.Width(100f));    
                GUI.color = prevColor;

                if (asset.ValidType)
                {
                    var guiContent = EditorGUIUtility.ObjectContent(null, asset.Type);
                    guiContent.text = Path.GetFileName(asset.Path);

                    var alignment = GUI.skin.button.alignment;
                    GUI.skin.button.alignment = TextAnchor.MiddleLeft;

                    if (GUILayout.Button(guiContent, GUILayout.Width(300f), GUILayout.Height(18f)))
                    {
                        Selection.objects = new[] { AssetDatabase.LoadMainAssetAtPath(asset.Path) };
                    }

                    GUI.skin.button.alignment = alignment;
                }

                EditorGUILayout.LabelField(asset.ReadableSize, GUILayout.Width(70f));
                
#if HUNT_ADDRESSABLES
                if (_outputSettings.ShowAddressables)
                {
                    EditorGUILayout.LabelField(asset.IsAddressable ? "Addressable" : string.Empty,
                        GUILayout.Width(70f));
                }
#endif
                
                prevColor = GUI.color;
                
                GUI.color = asset.ReferencesCount > 0 ? Color.white : Color.yellow;
                
                EditorGUILayout.LabelField($"Refs:{asset.ReferencesCount}",
                    GUILayout.Width(70f));
                
                GUI.color = prevColor;
                
                EditorGUILayout.LabelField(asset.ShortPath);

                EditorGUILayout.EndHorizontal();

                if (asset.Foldout)
                {
                    EditorGUILayout.LabelField($"[{asset.Warning}]");
                }
            }

            GUILayout.FlexibleSpace();
            
            EditorGUILayout.EndVertical();
            GUILayout.EndScrollView();
        }

        private bool IsFilterDirty()
        {
            return _filteredAssets == null
                || _cachedPathFilter != _outputSettings.PathFilter
                || _cachedTypeFilter != _outputSettings.TypeFilter
                || _cachedShowAddressables != _outputSettings.ShowAddressables
                || _cachedShowUnreferencedOnly != _outputSettings.ShowUnreferencedOnly
                || _cachedShowAssetsWithWarningsOnly != _outputSettings.ShowAssetsWithWarningsOnly
                || _cachedHideResourcesWithZeroRefs != _outputSettings.HideResourcesWithZeroRefs;
        }

        private static bool IsInResourcesFolder(string assetPath)
        {
            return assetPath.Contains("/Resources/") || assetPath.Contains("\\Resources\\");
        }

        private void RebuildFilteredAssets()
        {
            var assets = _result.Assets;

            if (!string.IsNullOrEmpty(_outputSettings.PathFilter))
                assets = assets.Where(x => x.Path.Contains(_outputSettings.PathFilter)).ToList();

            if (!_outputSettings.ShowAddressables)
                assets = assets.Where(x => !x.IsAddressable).ToList();

            if (!string.IsNullOrEmpty(_outputSettings.TypeFilter))
                assets = assets.Where(x => x.TypeName == _outputSettings.TypeFilter).ToList();

            if (_outputSettings.ShowAssetsWithWarningsOnly)
                assets = assets.Where(x => !string.IsNullOrEmpty(x.Warning)).ToList();

            if (!_result.FindUnreferencedOnly && _outputSettings.ShowUnreferencedOnly)
                assets = assets.Where(x => x.ReferencesCount == 0).ToList();

            if (_outputSettings.HideResourcesWithZeroRefs)
                assets = assets.Where(x => !(x.ReferencesCount == 0 && IsInResourcesFolder(x.Path))).ToList();

            _filteredAssets = assets;
            _cachedPathFilter = _outputSettings.PathFilter;
            _cachedTypeFilter = _outputSettings.TypeFilter;
            _cachedShowAddressables = _outputSettings.ShowAddressables;
            _cachedShowUnreferencedOnly = _outputSettings.ShowUnreferencedOnly;
            _cachedShowAssetsWithWarningsOnly = _outputSettings.ShowAssetsWithWarningsOnly;
            _cachedHideResourcesWithZeroRefs = _outputSettings.HideResourcesWithZeroRefs;
        }

        private void OnAnalysisSettingsGUI()
        {
            EnsurePatternsLoaded();
            
            _analysisSettingsFoldout = EditorGUILayout.Foldout(_analysisSettingsFoldout, "Analysis Settings.");

            if (!_analysisSettingsFoldout) 
                return;
            
            GUIUtilities.HorizontalLine();

            var prevColor = GUI.color;
            GUI.color = Color.yellow;
            EditorGUILayout.LabelField("(!) Any changes here will be applied to the next run", GUILayout.Width(350f));
            GUI.color = prevColor;
            
            GUIUtilities.HorizontalLine();
            
            EditorGUILayout.BeginHorizontal();

            EditorGUILayout.LabelField("Find Unreferenced Assets Only");
            _analysisSettings.FindUnreferencedOnly = EditorGUILayout.Toggle(string.Empty, 
                _analysisSettings.FindUnreferencedOnly);
            GUILayout.FlexibleSpace();
            
            EditorGUILayout.EndHorizontal();
            
            EditorGUILayout.LabelField("* Uncheck to list all assets with their references count", GUILayout.Width(350f));
            
            EditorGUILayout.BeginHorizontal();

            EditorGUILayout.LabelField("Scan Addressables AssetReferences");
            _analysisSettings.ScanForAssetReferences = EditorGUILayout.Toggle(string.Empty, 
                _analysisSettings.ScanForAssetReferences);
            GUILayout.FlexibleSpace();
            
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.LabelField("* set to also scan Addressables AssetReference properties");
            EditorGUILayout.LabelField("* this might make scanning much longer");
            
            EditorGUILayout.BeginHorizontal();

            EditorGUILayout.LabelField($"Serialization Mode: {EditorSettings.serializationMode}");

            GUILayout.FlexibleSpace();
            
            EditorGUILayout.EndHorizontal();
            
            GUIUtilities.HorizontalLine();

            OnSearchPatternsSettingsGUI();
        }
        
        private void OnSearchPatternsSettingsGUI()
        {
            _searchPatternsSettingsFoldout = EditorGUILayout.Foldout(_searchPatternsSettingsFoldout,
                $"Search Patterns Settings. Total Patterns Used: {_analysisSettings.IgnoredPatterns.Count}.");

            if (!_searchPatternsSettingsFoldout) 
                return;
            
            EditorGUILayout.LabelField("Here you can setup a list of RegExp TO IGNORE parts of project", GUILayout.Width(370f));
            
            GUIUtilities.HorizontalLine();
            
            if (!_analysisSettings.IsIgnoredPatternsAssetUsed)
            {
                EditorGUILayout.LabelField("By default we ignore following folders:", GUILayout.Width(350f));
                
                for (var i = 0; i < _analysisSettings.IgnoredPatterns.Count; i++)
                {
                    EditorGUILayout.LabelField($"{i + 1}. {_analysisSettings.IgnoredPatterns[i]}");
                }
                
                GUIUtilities.HorizontalLine();
                
                EditorGUILayout.LabelField("However you may override it by setting you own RegExp list in a file", GUILayout.Width(450f));

                if (GUILayout.Button("Create Settings File for Custom RegExp Patterns"))
                {
                    _analysisSettings.CreateIgnoredPatternsAsset();
                }
            }
            else
            {
                if (GUILayout.Button("Open Settings File"))
                {
                    var settings = _analysisSettings.IgnoredPatternsAsset;
                    Selection.activeObject = settings;
                    EditorGUIUtility.PingObject(settings);
                }
                
                if (GUILayout.Button("Delete Settings File and Reset to Defaults"))
                {
                    _analysisSettings.DeleteIgnoredPatternsAsset();
                }
            }
            
            GUIUtilities.HorizontalLine();
            
            EditorGUILayout.LabelField("Please also note that any changes in this settings will be applied in the next launch", GUILayout.Width(650f));
            
            GUIUtilities.HorizontalLine();
        }

        private void EnsurePatternsLoaded()
        {
            // ReSharper disable once ConvertIfStatementToNullCoalescingAssignment
            if (_analysisSettings == null)
            {
                _analysisSettings = new AnalysisSettings();
            }
            
            if (!_analysisSettings.TriedLoadingIgnoredPatterns)
            {
                _analysisSettings.TryLoadIgnoredPatternsAsset();
            }
        }
        
        private void SortByType()
        {
            _filteredAssets = null;
            if (_outputSettings.SortType == 0)
            {
                _outputSettings.SortType = 1;
                _result.Assets?.Sort((a, b) =>
                    string.Compare(b.TypeName, a.TypeName, StringComparison.Ordinal));
            }
            else
            {
                _outputSettings.SortType = 0;
                _result.Assets?.Sort((a, b) =>
                    string.Compare(a.TypeName, b.TypeName, StringComparison.Ordinal));
            }
        }

        private void SortByPath()
        {
            _filteredAssets = null;
            if (_outputSettings.SortType == 2)
            {
                _outputSettings.SortType = 3;
                _result.Assets?.Sort((a, b) =>
                    string.Compare(b.Path, a.Path, StringComparison.Ordinal));
            }
            else
            {
                _outputSettings.SortType = 2;
                _result.Assets?.Sort((a, b) =>
                    string.Compare(a.Path, b.Path, StringComparison.Ordinal));
            }
        }

        private void SortBySize()
        {
            _filteredAssets = null;
            if (_outputSettings.SortType == 4)
            {
                _outputSettings.SortType = 5;
                _result.Assets?.Sort((b, a) => a.BytesSize.CompareTo(b.BytesSize));
            }
            else
            {
                _outputSettings.SortType = 4;
                _result.Assets?.Sort((a, b) => a.BytesSize.CompareTo(b.BytesSize));
            }
        }

        private void OnEnable()
        {
            if (_forwardDepsCache == null && DependenciesMapUtilities.TryLoadCache(
                    out _forwardDepsCache, out _reverseDepsCache, out _textGuidsCache,
                    out _lastScanTime, out _lastScanSettings))
            {
                Debug.Log("[DependenciesHunter] Cache restored from file. Refresh is available.");
            }
        }

        private void OnDestroy()
        {
            Clear();
        }
    }

    /// <summary>
    /// Lists all references of the selected assets.
    /// </summary>
    public class SelectedAssetsReferencesWindow : EditorWindow
    {
        private static SelectedAssetsAnalysisUtilities _service;
        private static bool _cachedLaunchRequested;
        private static bool _searchForAssetReferences;

        private Dictionary<Object, List<string>> _lastResults;

        private Object[] _selectedObjects;

        private bool[] _selectedObjectsFoldouts;

        private float _workTime;

        private Vector2 _scrollPos = Vector2.zero;
        private Vector2[] _foldoutsScrolls;

        [MenuItem("Assets/[DH] Find References In Project", false, 20)]
        public static void FindReferences()
        {
            var window = GetWindow<SelectedAssetsReferencesWindow>("Selected Assets");
            _cachedLaunchRequested = false;
            _searchForAssetReferences = false;
            window.Start();
        }
        
        [MenuItem("Assets/[DH] Find References In Project (Previous Cache)", false, 20)]
        public static void FindReferencesCached()
        {
            var window = GetWindow<SelectedAssetsReferencesWindow>("Selected Assets");
            _cachedLaunchRequested = true;
            _searchForAssetReferences = false;
            window.Start();
        }
        
#if HUNT_ADDRESSABLES
        [MenuItem("Assets/[DH] Find References In Project (incl Asset References)", false, 20)]
        public static void FindReferencesInclAssetReferences()
        {
            var window = GetWindow<SelectedAssetsReferencesWindow>("Selected Assets");
            _cachedLaunchRequested = false;
            _searchForAssetReferences = true;
            window.Start();
        }
        
        [MenuItem("Assets/[DH] Find References In Project (incl Asset References)(Previous Cache)", false, 20)]
        public static void FindReferencesCachedInclAssetReferences()
        {
            var window = GetWindow<SelectedAssetsReferencesWindow>("Selected Assets");
            _cachedLaunchRequested = true;
            _searchForAssetReferences = true;
            window.Start();
        }
#endif

        private void Start()
        {
            if (!_cachedLaunchRequested ||_service == null)
                _service = new SelectedAssetsAnalysisUtilities();

            Show();

            _selectedObjects = Selection.objects;

            var stopWatch = new Stopwatch();
            stopWatch.Start();

            _lastResults = _service.GetReferences(_selectedObjects,
                _searchForAssetReferences,
                EditorSettings.serializationMode != SerializationMode.ForceText,
                _cachedLaunchRequested);

            EditorUtility.DisplayProgressBar("DependenciesHunter", "Preparing Assets", 1f);
            EditorUtility.UnloadUnusedAssetsImmediate();
            EditorUtility.ClearProgressBar();

            _workTime = (float)stopWatch.Elapsed.TotalSeconds;
            _selectedObjectsFoldouts = new bool[_selectedObjects.Length];
            
            if (_selectedObjectsFoldouts.Length >= 7)
            {
                _selectedObjectsFoldouts[0] = true;
            }
            else
            {
                for (var i = 0; i < _selectedObjectsFoldouts.Length; i++)
                {
                    _selectedObjectsFoldouts[i] = true;
                }
            }

            _foldoutsScrolls = new Vector2[_selectedObjectsFoldouts.Length];
            
            stopWatch.Stop();
            Debug.Log($"Scanning took: {stopWatch.Elapsed.TotalSeconds} sec");
        }

        private void Clear()
        {
            _selectedObjects = null;
            _service = null;

            EditorUtility.UnloadUnusedAssetsImmediate();
        }

        private void OnGUI()
        {
            if (_lastResults == null)
            {
                return;
            }

            if (_selectedObjects == null || _selectedObjects.Any(selectedObject => selectedObject == null))
            {
                Clear();
                return;
            }

            GUILayout.BeginVertical();

            GUILayout.BeginHorizontal();
            
            GUIUtilities.DrawColoredLabel($"Analysis done in: {_workTime:0.00} s", Color.gray);

            var hasCollapsed = _selectedObjectsFoldouts.Any(x => !x);
            var hasExpanded = _selectedObjectsFoldouts.Any(x => x);

            var prevColor = GUI.color;

            GUI.color = hasCollapsed ? Color.white : Color.gray;
            
            if (GUILayout.Button("Expand All"))
            {
                for (var i = 0; i < _selectedObjectsFoldouts.Length; i++)
                {
                    _selectedObjectsFoldouts[i] = true;
                }
            }
            
            GUI.color = hasExpanded ? Color.white : Color.gray;
            
            if (GUILayout.Button("Collapse All"))
            {
                for (var i = 0; i < _selectedObjectsFoldouts.Length; i++)
                {
                    _selectedObjectsFoldouts[i] = false;
                }
            }

            GUI.color = prevColor;
            
            GUILayout.FlexibleSpace();
            
            GUILayout.EndHorizontal();
            
            var results = _lastResults;

            _scrollPos = GUILayout.BeginScrollView(_scrollPos);

            for (var i = 0; i < _selectedObjectsFoldouts.Length; i++)
            {
                GUIUtilities.HorizontalLine();
                
                if (!results.TryGetValue(_selectedObjects[i], out var dependencies))
                    continue;

                if (dependencies.Count > 0)
                {
                    GUILayout.BeginHorizontal();
                    
                    _selectedObjectsFoldouts[i] = GUIUtilities.DrawColoredFoldout(_selectedObjectsFoldouts[i], " >>> ", Color.white);
                    
                    var selectedObjectPath = AssetDatabase.GetAssetPath(_selectedObjects[i]);

                    GUIUtilities.DrawAssetButton(selectedObjectPath, 300f, 18f);
                    
                    GUIUtilities.DrawColoredLabel($" has [{dependencies.Count}] " + (dependencies.Count == 1 ? "dependency" : "dependencies"), Color.white);

                    GUILayout.FlexibleSpace();

                    GUILayout.EndHorizontal();

                    if (_selectedObjectsFoldouts[i])
                    {
                        const float itemHeight = 18f;
                        _foldoutsScrolls[i] = GUILayout.BeginScrollView(_foldoutsScrolls[i],
                            GUILayout.MinHeight(dependencies.Count * (itemHeight + 2f) + 10f));

                        GUILayout.Space(10f);

                        foreach (var resultPath in dependencies)
                        {
                            EditorGUILayout.BeginHorizontal();

                            GUILayout.Space(15f);

                            GUIUtilities.DrawAssetButton(resultPath, 300f, itemHeight);

                            GUILayout.FlexibleSpace();

                            EditorGUILayout.EndHorizontal();
                        }

                        GUILayout.EndScrollView();
                    }
                }
                else
                {
                    GUILayout.BeginHorizontal();
                    
                    GUILayout.Space(55f);
                    
                    var selectedObjectPath = AssetDatabase.GetAssetPath(_selectedObjects[i]);
                    GUIUtilities.DrawAssetButton(selectedObjectPath, 300f, 18f);
                    GUIUtilities.DrawColoredLabel("has [0] dependencies", Color.yellow);
                    
                    GUILayout.FlexibleSpace();

                    EditorGUILayout.EndHorizontal();
                    
                    var isAddressable = CommonUtilities.IsAssetAddressable(selectedObjectPath);
                    if (isAddressable)
                    {
                        GUIUtilities.DrawColoredLabel("*please notice that this asset is an addressable and can be accessed via AssetReference or code", Color.yellow);
                    }

                    var isInResources = selectedObjectPath.Contains("/Resources/") ||
                                        selectedObjectPath.Contains("\\Resources\\");
                    
                    if (isInResources)
                    {
                        GUIUtilities.DrawColoredLabel("*please notice that this asset is in Resources and can be accessed via code", Color.yellow);
                    }
                }
            }

            GUILayout.EndScrollView();
            GUILayout.EndVertical();
        }

        private void OnProjectChange()
        {
            Clear();
        }

        private void OnDestroy()
        {
            Clear();
        }
    }

    public class ProjectAssetsAnalysisUtilities
    {
        private List<string> _iconPaths;
        private HashSet<string> _buildScenePaths;

        private HashSet<string> GetBuildScenePaths()
        {
            return _buildScenePaths ??= new HashSet<string>(
                EditorBuildSettings.scenes.Select(s => s.path));
        }

        public bool IsValidAssetType(string path, bool validForOutput)
        {
            var type = AssetDatabase.GetMainAssetTypeAtPath(path);

            if (type == null)
            {
                if (validForOutput)
                    Debug.LogWarning($"Invalid asset type found at {path}");
                return false;
            }

            if (type == typeof(MonoScript) || type == typeof(DefaultAsset))
            {
                return false;
            }

            if (type == typeof(SceneAsset) && GetBuildScenePaths().Contains(path))
            {
                return false;
            }

            return type != typeof(Texture2D) || !UsedAsProjectIcon(path);
        }
        
        public static Regex[] CompileIgnorePatterns(List<string> patterns)
        {
            return patterns
                .Where(p => !string.IsNullOrEmpty(p))
                .Select(p => new Regex(p, RegexOptions.Compiled | RegexOptions.CultureInvariant))
                .ToArray();
        }

        public static bool IsValidForOutput(string path, Regex[] compiledPatterns)
        {
            foreach (var pattern in compiledPatterns)
            {
                if (pattern.IsMatch(path))
                    return false;
            }
            return true;
        }

        private bool UsedAsProjectIcon(string texturePath)
        {
            if (_iconPaths == null)
            {
                FindAllIcons();
            }

            return _iconPaths != null && _iconPaths.Contains(texturePath);
        }

        private void FindAllIcons()
        {
            _iconPaths = new List<string>();

            var icons = new List<Texture2D>();

            #if UNITY_2021_2_OR_NEWER
            foreach (var buildTargetField in typeof(NamedBuildTarget).GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                if (buildTargetField.Name == "Unknown")
                    continue;
                if (buildTargetField.FieldType != typeof(NamedBuildTarget))
                    continue;

                NamedBuildTarget buildTarget = (NamedBuildTarget) buildTargetField.GetValue(null);
                icons.AddRange(PlayerSettings.GetIcons(buildTarget, IconKind.Any));
            }
            #else
            foreach (var targetGroup in Enum.GetValues(typeof(BuildTargetGroup)))
            {
                icons.AddRange(PlayerSettings.GetIconsForTargetGroup((BuildTargetGroup) targetGroup));
            }
            #endif

            foreach (var icon in icons)
            {
                _iconPaths.Add(AssetDatabase.GetAssetPath(icon));
            }
        }
    }

    public class SelectedAssetsAnalysisUtilities
    {
        private Dictionary<string, List<string>> _cachedAssetsMap;

        public Dictionary<Object, List<string>> GetReferences(Object[] selectedObjects, bool scanAssetReferences, bool binarySerialization, bool cachedOnly = false)
        {
            if (selectedObjects == null)
            {
                Debug.Log("No selected objects passed");
                return new Dictionary<Object, List<string>>();
            }

            if (_cachedAssetsMap == null)
            {
                if (!DependenciesMapUtilities.TryLoadCache(out _, out _cachedAssetsMap, out _, out _, out _))
                {
                    if (cachedOnly)
                    {
                        Debug.LogError("[DependenciesHunter] Cache file not found. Run full analysis first to build the cache.");
                        return new Dictionary<Object, List<string>>();
                    }
                    DependenciesMapUtilities.FillReverseDependenciesMap(scanAssetReferences, binarySerialization, out _cachedAssetsMap);
                }
            }

            EditorUtility.ClearProgressBar();

            GetDependencies(selectedObjects, _cachedAssetsMap, out var result);

            return result;
        }

        private static void GetDependencies(IEnumerable<Object> selectedObjects, IReadOnlyDictionary<string,
            List<string>> source, out Dictionary<Object, List<string>> results)
        {
            results = new Dictionary<Object, List<string>>();

            foreach (var selectedObject in selectedObjects)
            {
                var selectedObjectPath = AssetDatabase.GetAssetPath(selectedObject);

                if (source.ContainsKey(selectedObjectPath))
                {
                    results.Add(selectedObject, source[selectedObjectPath]);
                }
                else
                {
                    Debug.LogWarning("Dependencies Hunter doesn't contain the specified object in the assets map",
                        selectedObject);
                    results.Add(selectedObject, new List<string>());
                }
            }
        }
    }

    public static class DependenciesMapUtilities
    {
        // Slim overload used by SelectedAssetsAnalysisUtilities, which only needs the reverse map.
        public static void FillReverseDependenciesMap(bool scanAssetReferences, bool binarySerialization,
            out Dictionary<string, List<string>> reverseDependencies)
        {
            FillReverseDependenciesMap(scanAssetReferences, binarySerialization,
                out reverseDependencies, out _, out _);
        }

        // Full overload — also returns the forward map and text-GUID cache needed for incremental refresh.
        public static void FillReverseDependenciesMap(
            bool scanAssetReferences,
            bool binarySerialization,
            out Dictionary<string, List<string>> reverseDependencies,
            out Dictionary<string, string[]> forwardDependencies,
            out Dictionary<string, HashSet<string>> textGuidsCache)
        {
            var assetPaths = AssetDatabase.GetAllAssetPaths().ToList();

            reverseDependencies = assetPaths.ToDictionary(assetPath => assetPath, _ => new List<string>());
            forwardDependencies = new Dictionary<string, string[]>(assetPaths.Count);
            textGuidsCache = null;

            Debug.Log($"Total Assets Count: {assetPaths.Count}");

            // Text-mode AssetReference scanning: file I/O can be parallelized;
            // binary mode uses SerializedObject which is main-thread-only.
            if (scanAssetReferences && !binarySerialization)
            {
                FillReverseDependenciesMapParallel(assetPaths, reverseDependencies, forwardDependencies, out textGuidsCache);
                SaveCache(forwardDependencies, textGuidsCache, DateTime.UtcNow, scanAssetReferences, binarySerialization);
                return;
            }

            for (var i = 0; i < assetPaths.Count; i++)
            {
                EditorUtility.DisplayProgressBar("Dependencies Hunter", "Creating a map of dependencies",
                    (float)i / assetPaths.Count);

                var currentPath = assetPaths[i];
                var assetDependencies =
                    scanAssetReferences ? GetAllDependencies(currentPath, binarySerialization, false)
                        : AssetDatabase.GetDependencies(currentPath, false);

                forwardDependencies[currentPath] = assetDependencies;

                foreach (var assetDependency in assetDependencies)
                {
                    if (assetDependency != currentPath &&
                        reverseDependencies.TryGetValue(assetDependency, out var depList))
                    {
                        depList.Add(currentPath);
                    }
                }
            }

            SaveCache(forwardDependencies, null, DateTime.UtcNow, scanAssetReferences, binarySerialization);
        }

        /// <summary>
        /// Three-phase map build used when text serialization is active and AssetReference scanning is on.
        /// Phase 1 (main thread): AssetDatabase.GetDependencies + identify scannable paths.
        /// Phase 2 (parallel):    File.ReadAllText + Regex.Matches — no Unity API, fully thread-safe.
        /// Phase 3 (main thread): GUIDToAssetPath resolution + reverse-map construction.
        /// </summary>
        private static void FillReverseDependenciesMapParallel(
            List<string> assetPaths,
            Dictionary<string, List<string>> reverseDependencies,
            Dictionary<string, string[]> forwardDependencies,
            out Dictionary<string, HashSet<string>> textGuidsCache)
        {
            // Phase 1 — main thread: gather regular deps and collect eligible paths for text scanning
            var regularDeps = new Dictionary<string, string[]>(assetPaths.Count);
            var eligiblePaths = new List<string>();

            for (var i = 0; i < assetPaths.Count; i++)
            {
                EditorUtility.DisplayProgressBar("Dependencies Hunter", "Gathering dependencies",
                    (float)i / assetPaths.Count * 0.5f);

                var path = assetPaths[i];
                regularDeps[path] = AssetDatabase.GetDependencies(path, false);

                if (CanContainAssetReferencesByExtension(path) && File.Exists(path))
                    eligiblePaths.Add(path);
            }

            // Phase 2 — parallel: read files and extract raw GUIDs (no Unity API calls here)
            EditorUtility.DisplayProgressBar("Dependencies Hunter", "Scanning AssetReferences (parallel)", 0.5f);

            var rawGuidsByPath = new ConcurrentDictionary<string, HashSet<string>>();
            var warnings = new ConcurrentBag<string>();

            Parallel.ForEach(eligiblePaths, path =>
            {
                try
                {
                    var content = File.ReadAllText(path);
                    if (!content.Contains("m_AssetGUID"))
                        return;

                    var guids = new HashSet<string>();
                    foreach (Match match in GuidRegex.Matches(content))
                    {
                        if (match.Groups.Count <= 1)
                            continue;
                        var guid = match.Groups[1].Value;
                        if (!string.IsNullOrEmpty(guid))
                            guids.Add(guid);
                    }

                    if (guids.Count > 0)
                        rawGuidsByPath[path] = guids;
                }
                catch (Exception e)
                {
                    warnings.Add($"Failed to scan {path} for AssetReferences: {e.Message}");
                }
            });

            foreach (var warning in warnings)
                Debug.LogWarning(warning);

            // Phase 3 — main thread: resolve GUIDs, populate both maps
            for (var i = 0; i < assetPaths.Count; i++)
            {
                EditorUtility.DisplayProgressBar("Dependencies Hunter", "Building reverse dependencies map",
                    0.5f + (float)i / assetPaths.Count * 0.5f);

                var path = assetPaths[i];
                var deps = regularDeps[path];

                // Merge extra deps from resolved GUIDs only when needed
                HashSet<string> extraDeps = null;
                if (rawGuidsByPath.TryGetValue(path, out var guids))
                {
                    extraDeps = new HashSet<string>(deps);
                    foreach (var guid in guids)
                    {
                        var resolvedPath = AssetDatabase.GUIDToAssetPath(guid);
                        if (!string.IsNullOrEmpty(resolvedPath))
                            extraDeps.Add(resolvedPath);
                    }
                }

                var finalDeps = extraDeps ?? (IEnumerable<string>)deps;
                forwardDependencies[path] = extraDeps != null ? extraDeps.ToArray() : deps;

                foreach (var dep in finalDeps)
                {
                    if (dep != path && reverseDependencies.TryGetValue(dep, out var depList))
                        depList.Add(path);
                }
            }

            textGuidsCache = new Dictionary<string, HashSet<string>>(rawGuidsByPath);
        }

        /// <summary>
        /// Incrementally updates the cached forward/reverse dependency maps.
        /// Only assets that were added, removed, or modified since <paramref name="lastScanTime"/> are re-scanned.
        /// Unchanged assets are skipped entirely — this is the core speed win for Refresh.
        /// </summary>
        public static void RefreshReverseDependenciesMap(
            bool scanAssetReferences,
            bool binarySerialization,
            Dictionary<string, string[]> forwardDeps,
            Dictionary<string, List<string>> reverseDeps,
            ref Dictionary<string, HashSet<string>> textGuidsCache,
            DateTime lastScanTime)
        {
            var currentPaths = new HashSet<string>(AssetDatabase.GetAllAssetPaths());
            var cachedPaths = new HashSet<string>(forwardDeps.Keys);

            var removed = cachedPaths.Where(p => !currentPaths.Contains(p)).ToList();
            var added   = currentPaths.Where(p => !cachedPaths.Contains(p)).ToList();
            var modified = currentPaths
                .Where(p => cachedPaths.Contains(p) && File.Exists(p) &&
                            File.GetLastWriteTimeUtc(p) > lastScanTime)
                .ToList();

            Debug.Log($"Refresh diff — removed: {removed.Count}, added: {added.Count}, modified: {modified.Count}.");

            // ── Remove deleted assets ────────────────────────────────────────────
            foreach (var path in removed)
            {
                if (forwardDeps.TryGetValue(path, out var oldDeps))
                {
                    foreach (var dep in oldDeps)
                    {
                        if (reverseDeps.TryGetValue(dep, out var refList))
                            refList.Remove(path);
                    }
                }
                forwardDeps.Remove(path);
                reverseDeps.Remove(path);
                textGuidsCache?.Remove(path);
            }

            // ── Strip old reverse-map contributions of modified assets ───────────
            foreach (var path in modified)
            {
                if (forwardDeps.TryGetValue(path, out var oldDeps))
                {
                    foreach (var dep in oldDeps)
                    {
                        if (reverseDeps.TryGetValue(dep, out var refList))
                            refList.Remove(path);
                    }
                }
                forwardDeps[path] = Array.Empty<string>();
                textGuidsCache?.Remove(path);
            }

            // ── Seed reverse-map entries for brand-new assets ────────────────────
            foreach (var path in added)
            {
                if (!reverseDeps.ContainsKey(path))
                    reverseDeps[path] = new List<string>();
                forwardDeps[path] = Array.Empty<string>();
            }

            var toRescan = added.Concat(modified).ToList();
            if (toRescan.Count == 0)
                return;

            if (scanAssetReferences && !binarySerialization)
            {
                // Phase 1 — main thread: regular deps + identify eligible paths for text scan
                var newRegularDeps = new Dictionary<string, string[]>(toRescan.Count);
                var eligiblePaths = new List<string>();

                for (var i = 0; i < toRescan.Count; i++)
                {
                    EditorUtility.DisplayProgressBar("Dependencies Hunter", "Refreshing changed assets",
                        (float)i / toRescan.Count * 0.5f);
                    var path = toRescan[i];
                    newRegularDeps[path] = AssetDatabase.GetDependencies(path, false);
                    if (CanContainAssetReferencesByExtension(path) && File.Exists(path))
                        eligiblePaths.Add(path);
                }

                // Phase 2 — parallel: read only the changed eligible files
                EditorUtility.DisplayProgressBar("Dependencies Hunter", "Scanning changed AssetReferences (parallel)", 0.5f);

                var newRawGuids = new ConcurrentDictionary<string, HashSet<string>>();
                var warnings = new ConcurrentBag<string>();

                Parallel.ForEach(eligiblePaths, path =>
                {
                    try
                    {
                        var content = File.ReadAllText(path);
                        if (!content.Contains("m_AssetGUID"))
                            return;

                        var guids = new HashSet<string>();
                        foreach (Match match in GuidRegex.Matches(content))
                        {
                            if (match.Groups.Count > 1)
                            {
                                var guid = match.Groups[1].Value;
                                if (!string.IsNullOrEmpty(guid))
                                    guids.Add(guid);
                            }
                        }
                        if (guids.Count > 0)
                            newRawGuids[path] = guids;
                    }
                    catch (Exception e)
                    {
                        warnings.Add($"Failed to scan {path} for AssetReferences: {e.Message}");
                    }
                });

                foreach (var w in warnings)
                    Debug.LogWarning(w);

                // Phase 3 — main thread: resolve GUIDs, patch both maps
                textGuidsCache ??= new Dictionary<string, HashSet<string>>();

                for (var i = 0; i < toRescan.Count; i++)
                {
                    EditorUtility.DisplayProgressBar("Dependencies Hunter", "Updating dependency map",
                        0.5f + (float)i / toRescan.Count * 0.5f);

                    var path = toRescan[i];
                    var deps = newRegularDeps[path];

                    HashSet<string> extraDeps = null;
                    if (newRawGuids.TryGetValue(path, out var guids))
                    {
                        textGuidsCache[path] = guids;
                        extraDeps = new HashSet<string>(deps);
                        foreach (var guid in guids)
                        {
                            var resolvedPath = AssetDatabase.GUIDToAssetPath(guid);
                            if (!string.IsNullOrEmpty(resolvedPath))
                                extraDeps.Add(resolvedPath);
                        }
                    }

                    var finalDeps = extraDeps != null ? extraDeps.ToArray() : deps;
                    forwardDeps[path] = finalDeps;

                    foreach (var dep in finalDeps)
                    {
                        if (dep != path && reverseDeps.TryGetValue(dep, out var depList))
                            depList.Add(path);
                    }
                }
            }
            else
            {
                // Standard path (no AssetReference text scan, or binary serialization)
                for (var i = 0; i < toRescan.Count; i++)
                {
                    EditorUtility.DisplayProgressBar("Dependencies Hunter", "Refreshing changed assets",
                        (float)i / toRescan.Count);

                    var path = toRescan[i];
                    var deps = scanAssetReferences
                        ? GetAllDependencies(path, binarySerialization, false)
                        : AssetDatabase.GetDependencies(path, false);

                    forwardDeps[path] = deps;

                    foreach (var dep in deps)
                    {
                        if (dep != path && reverseDeps.TryGetValue(dep, out var depList))
                            depList.Add(path);
                    }
                }
            }
        }

        private static readonly Regex GuidRegex = new Regex(@"m_AssetGUID:\s*([0-9a-fA-F]{32})",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private const string CacheFilePath = "Library/DependenciesHunterCache.json";
        private const int CacheVersion = 1;

        [Serializable]
        private class CacheEntry
        {
            public string k;
            public string[] v;
        }

        [Serializable]
        private class CacheData
        {
            public int version;
            public string lastScanTime;
            public bool scanAssetRefs;
            public bool binarySerialization;
            public CacheEntry[] forwardDeps;
            public CacheEntry[] textGuids;
        }

        public static void SaveCache(
            Dictionary<string, string[]> forwardDeps,
            Dictionary<string, HashSet<string>> textGuidsCache,
            DateTime lastScanTime,
            bool scanAssetRefs,
            bool binarySerialization)
        {
            try
            {
                var data = new CacheData
                {
                    version = CacheVersion,
                    lastScanTime = lastScanTime.ToString("O"),
                    scanAssetRefs = scanAssetRefs,
                    binarySerialization = binarySerialization,
                    forwardDeps = forwardDeps
                        .Select(kvp => new CacheEntry { k = kvp.Key, v = kvp.Value })
                        .ToArray(),
                    textGuids = textGuidsCache == null
                        ? Array.Empty<CacheEntry>()
                        : textGuidsCache
                            .Select(kvp => new CacheEntry { k = kvp.Key, v = kvp.Value.ToArray() })
                            .ToArray()
                };

                File.WriteAllText(CacheFilePath, JsonUtility.ToJson(data));
                Debug.Log($"[DependenciesHunter] Cache saved ({forwardDeps.Count} entries) → {CacheFilePath}");
            }
            catch (Exception e)
            {
                Debug.LogError($"[DependenciesHunter] Failed to save cache to {CacheFilePath}: {e.Message}");
            }
        }

        public static bool TryLoadCache(
            out Dictionary<string, string[]> forwardDeps,
            out Dictionary<string, List<string>> reverseDeps,
            out Dictionary<string, HashSet<string>> textGuidsCache,
            out DateTime lastScanTime,
            out (bool scanAssetRefs, bool binary) settings)
        {
            forwardDeps = null;
            reverseDeps = null;
            textGuidsCache = null;
            lastScanTime = default;
            settings = default;

            try
            {
                if (!File.Exists(CacheFilePath))
                    return false;

                var data = JsonUtility.FromJson<CacheData>(File.ReadAllText(CacheFilePath));
                if (data == null || data.version != CacheVersion || data.forwardDeps == null)
                    return false;

                lastScanTime = DateTime.Parse(data.lastScanTime, null,
                    System.Globalization.DateTimeStyles.RoundtripKind);
                settings = (data.scanAssetRefs, data.binarySerialization);

                forwardDeps = new Dictionary<string, string[]>(data.forwardDeps.Length);
                foreach (var entry in data.forwardDeps)
                    forwardDeps[entry.k] = entry.v ?? Array.Empty<string>();

                // Rebuild reverse map from forward map
                reverseDeps = new Dictionary<string, List<string>>(forwardDeps.Count);
                foreach (var key in forwardDeps.Keys)
                    reverseDeps[key] = new List<string>();

                foreach (var kvp in forwardDeps)
                {
                    foreach (var dep in kvp.Value)
                    {
                        if (dep != kvp.Key && reverseDeps.TryGetValue(dep, out var refList))
                            refList.Add(kvp.Key);
                    }
                }

                if (data.textGuids != null && data.textGuids.Length > 0)
                {
                    textGuidsCache = new Dictionary<string, HashSet<string>>(data.textGuids.Length);
                    foreach (var entry in data.textGuids)
                        textGuidsCache[entry.k] = new HashSet<string>(entry.v ?? Array.Empty<string>());
                }

                Debug.Log($"[DependenciesHunter] Cache loaded ({forwardDeps.Count} entries) from {CacheFilePath}");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[DependenciesHunter] Failed to load cache: {e.Message}");
                forwardDeps = null;
                reverseDeps = null;
                textGuidsCache = null;
                lastScanTime = default;
                settings = default;
                return false;
            }
        }

        private static string[] GetAllDependencies(string assetPath, bool binarySerialization, bool recursive = true)
        {
            var regularDependencies = AssetDatabase.GetDependencies(assetPath, recursive);
            
            if (!CanContainAssetReferencesByExtension(assetPath))
                return regularDependencies;

            if (binarySerialization)
            {
                var obj = AssetDatabase.LoadAssetAtPath<Object>(assetPath);

                if (obj == null)
                    return regularDependencies;

                HashSet<string> result = null;

                using (var serializedObj = new SerializedObject(obj))
                {
                    var iterator = serializedObj.GetIterator();

                    while (iterator.NextVisible(true))
                    {
                        if (iterator.propertyType != SerializedPropertyType.Generic ||
                            !iterator.type.Contains("AssetReference"))
                            continue;

                        var guidProp = iterator.FindPropertyRelative("m_AssetGUID");
                        if (guidProp == null || string.IsNullOrEmpty(guidProp.stringValue))
                            continue;

                        var refPath = AssetDatabase.GUIDToAssetPath(guidProp.stringValue);
                        if (!string.IsNullOrEmpty(refPath))
                        {
                            result ??= regularDependencies.ToHashSet();
                            result.Add(refPath);
                        }
                    }
                }

                return result != null ? result.ToArray() : regularDependencies;
            }
            else
            {
                if (!File.Exists(assetPath))
                    return regularDependencies;

                var content = File.ReadAllText(assetPath);

                if (!content.Contains("m_AssetGUID"))
                    return regularDependencies;
                
                HashSet<string> result = null;

                foreach (Match match in GuidRegex.Matches(content))
                {
                    if (match == null || match.Groups.Count <= 1)
                        continue;
                    
                    var guid = match.Groups[1].Value;
                    
                    if (string.IsNullOrEmpty(guid))
                        continue;

                    var refPath = AssetDatabase.GUIDToAssetPath(guid);

                    if (!string.IsNullOrEmpty(refPath))
                    {
                        result ??= regularDependencies.ToHashSet();
                        result.Add(refPath);
                    }
                }

                return result != null ? result.ToArray() : regularDependencies;
            }
        }

        private static bool CanContainAssetReferencesByExtension(string assetPath)
        {
            var extension = Path.GetExtension(assetPath).ToLowerInvariant();

            switch (extension)
            {
                case ".asset":
                case ".prefab":
                case ".unity":
                    return true;
                default:
                    return false;
            }
        }
    }

    public class AssetData
    {
        public static AssetData Create(string path, int referencesCount, string warning)
        {
            var type = AssetDatabase.GetMainAssetTypeAtPath(path);
            string typeName;
            
            if (type != null)
            {
                typeName = type.ToString();
                typeName = typeName.Replace("UnityEngine.", string.Empty);
                typeName = typeName.Replace("UnityEditor.", string.Empty);
            }
            else
            {
                typeName = "Unknown Type";
            }

            var isAddressable = CommonUtilities.IsAssetAddressable(path);

            var bytesSize = 0L;

            try
            {
                var fileInfo = new FileInfo(path);
                bytesSize = fileInfo.Length;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Error reading file {path} with error: {e}. Unable to detect its size.");
            }

            return new AssetData(path, type, typeName, bytesSize, 
                CommonUtilities.GetReadableSize(bytesSize), isAddressable, referencesCount, warning);
        }
        
        private AssetData(string path, Type type, string typeName, long bytesSize, 
            string readableSize, bool addressable, int referencesCount, string warning)
        {
            Path = path;
            ShortPath = Path.Replace("Assets/", string.Empty);
            Type = type;
            TypeName = typeName;
            BytesSize = bytesSize;
            ReadableSize = readableSize;
            IsAddressable = addressable;
            ReferencesCount = referencesCount;
            Warning = warning;
        }

        public string Path { get; }
        public string ShortPath { get; }
        public Type Type { get; }
        public string TypeName { get; }
        public long BytesSize { get; }
        public string ReadableSize { get; }
        public bool IsAddressable { get; }
        public int ReferencesCount { get; }
        public string Warning { get; }
        public bool ValidType => Type != null;
        public bool Foldout { get; set; }
    }

    public static class GUIUtilities
    {
        private static void HorizontalLine(
            int marginTop,
            int marginBottom,
            int height,
            Color color
        )
        {
            EditorGUILayout.BeginHorizontal();
            var rect = EditorGUILayout.GetControlRect(
                false,
                height,
                new GUIStyle { margin = new RectOffset(0, 0, marginTop, marginBottom) }
            );

            EditorGUI.DrawRect(rect, color);
            EditorGUILayout.EndHorizontal();
        }

        public static void HorizontalLine(
            int marginTop = 5,
            int marginBottom = 5,
            int height = 2
        )
        {
            HorizontalLine(marginTop, marginBottom, height, new Color(0.5f, 0.5f, 0.5f, 1));
        }
        
        public static bool DrawColoredFoldout(bool value, string text, Color color)
        {
            var prevColor = GUI.color;
            GUI.color = color;
            var result = EditorGUILayout.Foldout(value, text);
            GUI.color = prevColor;
            return result;
        }

        public static void DrawColoredLabel(string text, Color color)
        {
            var prevColor = GUI.color;
            GUI.color = color;
            GUILayout.Label(text);
            GUI.color = prevColor;
        }
        
        public static void DrawAssetButton(string assetPath, float minWidth, float height)
        {
            var selectedObjectType = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
            var selectedObjectContent = EditorGUIUtility.ObjectContent(null, selectedObjectType);
            selectedObjectContent.text = Path.GetFileName(assetPath);

            var alignment = GUI.skin.button.alignment;
            GUI.skin.button.alignment = TextAnchor.MiddleLeft;

            if (GUILayout.Button(selectedObjectContent, GUILayout.MinWidth(minWidth), GUILayout.Height(height)))
            {
                Selection.objects = new[] { AssetDatabase.LoadMainAssetAtPath(assetPath) };
            }

            GUI.skin.button.alignment = alignment;
        }
    }

    public static class CommonUtilities
    {
        public static string GetReadableSize(long bytesSize)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            double len = bytesSize;
            var order = 0;
            while (len >= 1024 && order < sizes.Length - 1) 
            {
                order++;
                len = len/1024;
            }

            return $"{len:0.##} {sizes[order]}";
        }
        
        public static bool IsAssetAddressable(string assetPath)
        {
#if HUNT_ADDRESSABLES
            var settings = AddressableAssetSettingsDefaultObject.Settings;
            var entry = settings.FindAssetEntry(AssetDatabase.AssetPathToGUID(assetPath));
            return entry != null;
#else
            return false;
#endif
        }
    }
}
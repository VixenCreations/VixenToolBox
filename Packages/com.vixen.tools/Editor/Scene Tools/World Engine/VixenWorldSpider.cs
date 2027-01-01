#if UNITY_EDITOR && VRC_SDK_VRCSDK3 && UDON
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEditor.UIElements;
using UnityEngine.Profiling;
using UnityEditor.IMGUI.Controls;
using VRC.Udon;
using VRC.SDK3.Components;
using UdonSharp;
using TMPro;

namespace VixenTools.Editor
{
    public class VixenWorldEngine : EditorWindow
    {
        private const string UssPath = "Packages/com.vixencreations.vixens-toolbox/Editor/UiStyles/VixenWorldSpider.uss";

        private const string TargetDictPath = "Assets/VixenTools/Asset Database/World Engine/VixenReplacementTargets.asset";
        private const string WhitelistDictPath = "Assets/VixenTools/Asset Database/World Engine/VixenShaderWhitelist.asset";

        private ScrollView _mainScroll;
        private VisualElement _systemContainer;
        private VisualElement _performanceTab;
        private Button _findingsTabButton;
        private Button _performanceTabButton;

        private int _targetTextureResolution = 2048;
        private readonly List<string> _resolutionOptions = new List<string> { "512", "1024", "2048", "4096" };

        private TMP_FontAsset _targetTMPFont;
        private Font _targetLegacyFont;

        private Shader _targetReplacementShader;
        private ShaderDictionaryAsset _targetShaderAsset;
        private ShaderDictionaryAsset _shaderWhitelistAsset;
        private Button _shaderSelectButton;
        private List<string> _validShaderList = new List<string>();

        private HashSet<Texture> _detectedTextures = new HashSet<Texture>();
        private readonly Dictionary<Texture, List<VixenTextureCheck.Slot>> _textureSlots = new Dictionary<Texture, List<VixenTextureCheck.Slot>>();
        private readonly HashSet<Texture> _looseTextures = new HashSet<Texture>();
        private readonly HashSet<string> _processedTexturePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private HashSet<AudioClip> _detectedAudio = new HashSet<AudioClip>();
        private HashSet<Mesh> _detectedMeshes = new HashSet<Mesh>();
        private HashSet<Texture> _detectedUITextures = new HashSet<Texture>();
        private HashSet<string> _expandedCategories = new HashSet<string>();

        private class EngineDiagnostic
        {
            public string Category;
            public string IssueType;
            public string Description;
            public string HexColor;
            public UnityEngine.Object Context;
            public bool IsSelected = false;
            public bool KeepOutOfBatch;
            public Action FixPayload;
            public Action OnFixedUIUpdate;
        }
        private List<EngineDiagnostic> _diagnosticsDb = new List<EngineDiagnostic>();

        [MenuItem("VixenTools/Scene/Vixen World Engine")]
        public static void ShowWindow() => GetWindow<VixenWorldEngine>("VixForge World Engine");

        private void OnEnable()
        {
            _targetTMPFont = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>("Assets/TextMesh Pro/Resources/Fonts & Materials/LiberationSans SDF.asset");
            _targetLegacyFont = AssetDatabase.LoadAssetAtPath<Font>("Assets/TextMesh Pro/Fonts/LiberationSans.ttf");

            if (_targetLegacyFont == null)
            {
                _targetLegacyFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            }

            minSize = new Vector2(650, 850);
        }

        private void OnDisable()
        {
            if (!_isProcessingQueue) return;
            EditorApplication.update -= ProcessQueueTick;
            try
            {
                while (_workQueue.Count > 0)
                {
                    try
                    {
                        _workQueue.Dequeue().Invoke();
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"[VixForge] An asset in the queue failed: {e.Message}");
                    }
                }
            }
            finally
            {
                AssetDatabase.StopAssetEditing();
                _isProcessingQueue = false;
                EditorUtility.ClearProgressBar();
            }
            SaveLookupCache();
        }

        private void CreateGUI()
        {
            EnsureDictionariesExist();

            var root = rootVisualElement;
            root.name = "world-spider-root";

            StyleSheet styles = AssetDatabase.LoadAssetAtPath<StyleSheet>(UssPath);
            if (styles != null) root.styleSheets.Add(styles);

            var header = new VisualElement { name = "tool-header", style = { justifyContent = Justify.Center, alignItems = Align.Center, paddingLeft = 0, flexShrink = 0 } };
            var title = new Label();
            title.AddToClassList("panel-header");
            title.style.color = ColorUtility.TryParseHtmlString("#ffffff", out Color w) ? w : Color.white;
            title.text = "<color=#00e5ff>VIX</color><color=#ff00aa>FORGE</color> WORLD ENGINE";
            title.enableRichText = true;
            header.Add(title);
            root.Add(header);

            var tabBar = new VisualElement { name = "engine-tabs", style = { flexDirection = FlexDirection.Row, marginLeft = 8, marginRight = 8, marginBottom = 6, flexShrink = 0 } };
            _findingsTabButton = new Button(() => SelectEngineTab(false)) { text = "FINDINGS" };
            _performanceTabButton = new Button(() => SelectEngineTab(true)) { text = "PERFORMANCE MAP" };
            foreach (var tabButton in new[] { _findingsTabButton, _performanceTabButton })
            {
                tabButton.AddToClassList("spider-action-btn");
                tabButton.style.flexGrow = 1;
                tabBar.Add(tabButton);
            }
            root.Add(tabBar);

            _mainScroll = new ScrollView(ScrollViewMode.Vertical) { name = "main-scroll", style = { flexGrow = 1, flexShrink = 1, flexBasis = 0 } };
            root.Add(_mainScroll);

            _performanceTab = new VisualElement { name = "performance-map", style = { flexGrow = 1, flexShrink = 1, flexBasis = 0, display = DisplayStyle.None } };
            var performanceHint = new Label("Press Scan Scene on the Findings tab to fill the performance map.");
            performanceHint.AddToClassList("info-box-styled");
            _performanceTab.Add(performanceHint);
            root.Add(_performanceTab);
            SelectEngineTab(false);

            var infoBox = new Label("Scanning your scene for every supported package.") { name = "info-box" };
            infoBox.AddToClassList("info-box-styled");
            _mainScroll.Add(infoBox);

            var controlPanel = new VisualElement();
            controlPanel.AddToClassList("spider-panel");

            var resRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 5 } };
            var resLabel = new Label("TARGET MAX TEXTURE SIZE:");
            resLabel.AddToClassList("control-label");

            int initialIndex = _resolutionOptions.IndexOf(_targetTextureResolution.ToString());
            if (initialIndex < 0) initialIndex = Mathf.Clamp(_resolutionOptions.Count - 1, 0, _resolutionOptions.Count - 1);

            var resDropdown = new DropdownField(_resolutionOptions, initialIndex);
            resDropdown.AddToClassList("vixen-dropdown");

            resDropdown.value = _targetTextureResolution.ToString();

            resDropdown.RegisterValueChangedCallback(evt =>
            {
                if (int.TryParse(evt.newValue, out int res))
                {
                    _targetTextureResolution = res;
                    Debug.Log($"[Vixen] Target texture resolution set to {_targetTextureResolution}");
                }
            });

            resRow.Add(resLabel);
            resRow.Add(resDropdown);
            controlPanel.Add(resRow);

            var fontRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 5 } };
            var fontLabel = new Label("GLOBAL TMP FONT SWAP:");
            fontLabel.AddToClassList("control-label");
            var fontField = new ObjectField { objectType = typeof(TMP_FontAsset), allowSceneObjects = false, value = _targetTMPFont };
            fontField.AddToClassList("vixen-object-field");
            fontField.RegisterValueChangedCallback(evt => _targetTMPFont = evt.newValue as TMP_FontAsset);
            fontRow.Add(fontLabel);
            fontRow.Add(fontField);
            controlPanel.Add(fontRow);

            var legacyFontRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 15 } };
            var legacyFontLabel = new Label("GLOBAL LEGACY FONT SWAP:");
            legacyFontLabel.AddToClassList("control-label");
            var legacyFontField = new ObjectField { objectType = typeof(Font), allowSceneObjects = false, value = _targetLegacyFont };
            legacyFontField.AddToClassList("vixen-object-field");
            legacyFontField.RegisterValueChangedCallback(evt => _targetLegacyFont = evt.newValue as Font);
            legacyFontRow.Add(legacyFontLabel);
            legacyFontRow.Add(legacyFontField);
            controlPanel.Add(legacyFontRow);

            var shaderTargetRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 5 } };
            var shaderTargetLabel = new Label("REPLACEMENT TARGET:");
            shaderTargetLabel.AddToClassList("control-label");
            shaderTargetLabel.style.color = ColorUtility.TryParseHtmlString("#ff00aa", out Color p) ? p : Color.magenta;

            _shaderSelectButton = new Button();
            _shaderSelectButton.AddToClassList("vixen-dropdown");
            _shaderSelectButton.style.backgroundColor = ColorUtility.TryParseHtmlString("#0a0a0f", out Color bg) ? bg : Color.black;
            _shaderSelectButton.style.borderTopColor = ColorUtility.TryParseHtmlString("#00e5ff", out Color bc) ? bc : Color.cyan;
            _shaderSelectButton.style.borderBottomColor = bc;
            _shaderSelectButton.style.borderLeftColor = bc;
            _shaderSelectButton.style.borderRightColor = bc;
            _shaderSelectButton.style.borderTopWidth = 1;
            _shaderSelectButton.style.borderBottomWidth = 1;
            _shaderSelectButton.style.borderLeftWidth = 1;
            _shaderSelectButton.style.borderRightWidth = 1;
            _shaderSelectButton.style.borderTopLeftRadius = 3;
            _shaderSelectButton.style.borderTopRightRadius = 3;
            _shaderSelectButton.style.borderBottomLeftRadius = 3;
            _shaderSelectButton.style.borderBottomRightRadius = 3;
            _shaderSelectButton.style.color = ColorUtility.TryParseHtmlString("#e0e0e0", out Color tc) ? tc : Color.white;
            _shaderSelectButton.style.fontSize = 13;
            _shaderSelectButton.style.paddingTop = 4;
            _shaderSelectButton.style.paddingBottom = 4;
            _shaderSelectButton.style.unityTextAlign = TextAnchor.MiddleLeft;

            _shaderSelectButton.clicked += () => {
                if (_validShaderList.Count == 0) return;
                var dropdown = new ShaderSelectionDropdown(new AdvancedDropdownState(), _validShaderList, (selectedName) => {
                    _targetReplacementShader = Shader.Find(selectedName);
                    _shaderSelectButton.text = selectedName;
                });
                dropdown.Show(_shaderSelectButton.worldBound);
            };

            shaderTargetRow.Add(shaderTargetLabel);
            shaderTargetRow.Add(_shaderSelectButton);
            controlPanel.Add(shaderTargetRow);

            var targetDictRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 5 } };
            var targetDictLabel = new Label("TARGET DICTIONARY (.ASSET):");
            targetDictLabel.AddToClassList("control-label");
            var targetDictField = new ObjectField { objectType = typeof(ShaderDictionaryAsset), allowSceneObjects = false, value = _targetShaderAsset };
            targetDictField.AddToClassList("vixen-object-field");
            targetDictField.RegisterValueChangedCallback(evt => {
                _targetShaderAsset = evt.newValue as ShaderDictionaryAsset;
                RefreshCustomDropdown();
            });
            targetDictRow.Add(targetDictLabel);
            targetDictRow.Add(targetDictField);
            controlPanel.Add(targetDictRow);

            var whitelistRow = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center, marginBottom = 10 } };
            var whitelistLabel = new Label("WHITELIST DICTIONARY (.ASSET):");
            whitelistLabel.AddToClassList("control-label");
            var whitelistField = new ObjectField { objectType = typeof(ShaderDictionaryAsset), allowSceneObjects = false, value = _shaderWhitelistAsset };
            whitelistField.AddToClassList("vixen-object-field");
            whitelistField.RegisterValueChangedCallback(evt => {
                _shaderWhitelistAsset = evt.newValue as ShaderDictionaryAsset;
            });
            whitelistRow.Add(whitelistLabel);
            whitelistRow.Add(whitelistField);
            controlPanel.Add(whitelistRow);

            RefreshCustomDropdown();

            var btnRow = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            var scanBtn = new Button(InitiateFullSystemScan) { text = "SCAN SCENE" };
            scanBtn.AddToClassList("spider-action-btn");
            scanBtn.AddToClassList("btn-cyan");

            var optiBtn = new Button(ExecuteSelectedProtocols) { text = "FIX SELECTED ISSUES" };
            optiBtn.AddToClassList("spider-action-btn");
            optiBtn.AddToClassList("btn-pink");

            btnRow.Add(scanBtn);
            btnRow.Add(optiBtn);
            controlPanel.Add(btnRow);
            _mainScroll.Add(controlPanel);

            _systemContainer = new VisualElement();
            _mainScroll.Add(_systemContainer);
        }

        private void SelectEngineTab(bool performance)
        {
            if (_mainScroll == null || _performanceTab == null) return;

            _mainScroll.style.display = performance ? DisplayStyle.None : DisplayStyle.Flex;
            _performanceTab.style.display = performance ? DisplayStyle.Flex : DisplayStyle.None;
            _findingsTabButton.EnableInClassList("btn-cyan", !performance);
            _performanceTabButton.EnableInClassList("btn-cyan", performance);
            _findingsTabButton.style.opacity = performance ? 0.6f : 1f;
            _performanceTabButton.style.opacity = performance ? 1f : 0.6f;
        }

        private void EnsureDictionariesExist(bool forceRebuild = false)
        {
            string targetPath = Path.GetFullPath(TargetDictPath);
            string targetDir = Path.GetDirectoryName(targetPath);
            if (!Directory.Exists(targetDir)) Directory.CreateDirectory(targetDir);

            string whitelistPath = Path.GetFullPath(WhitelistDictPath);
            string whitelistDir = Path.GetDirectoryName(whitelistPath);
            if (!Directory.Exists(whitelistDir)) Directory.CreateDirectory(whitelistDir);

            if (forceRebuild)
            {
                AssetDatabase.DeleteAsset(TargetDictPath);
                AssetDatabase.DeleteAsset(WhitelistDictPath);
                _targetShaderAsset = null;
                _shaderWhitelistAsset = null;
                Debug.Log("[VixForge] Cleared the old shader lists. Rebuilding them...");
            }

            _targetShaderAsset = AssetDatabase.LoadAssetAtPath<ShaderDictionaryAsset>(TargetDictPath);
            if (_targetShaderAsset == null)
            {
                _targetShaderAsset = ScriptableObject.CreateInstance<ShaderDictionaryAsset>();
                AssetDatabase.CreateAsset(_targetShaderAsset, TargetDictPath);
                ShaderDictionaryAsset.AutoPopulateTargets(_targetShaderAsset);
            }

            _shaderWhitelistAsset = AssetDatabase.LoadAssetAtPath<ShaderDictionaryAsset>(WhitelistDictPath);
            if (_shaderWhitelistAsset == null)
            {
                _shaderWhitelistAsset = ScriptableObject.CreateInstance<ShaderDictionaryAsset>();
                AssetDatabase.CreateAsset(_shaderWhitelistAsset, WhitelistDictPath);
                ShaderDictionaryAsset.AutoPopulateWhitelist(_shaderWhitelistAsset);
            }

            if (forceRebuild) AssetDatabase.Refresh();
        }

        private void RefreshCustomDropdown()
        {
            if (_shaderSelectButton == null) return;

            if (_targetShaderAsset != null && _targetShaderAsset.shaders.Count > 0)
            {
                _validShaderList = _targetShaderAsset.shaders
                    .Where(s => s != null)
                    .Select(s => s.name)
                    .Distinct()
                    .OrderBy(n => n)
                    .ToList();

                if (_validShaderList.Count > 0)
                {
                    if (_targetReplacementShader != null && _validShaderList.Contains(_targetReplacementShader.name))
                    {
                        _shaderSelectButton.text = _targetReplacementShader.name;
                    }
                    else
                    {
                        string fallback = PickDefaultReplacementShader();

                        _shaderSelectButton.text = fallback;
                        _targetReplacementShader = Shader.Find(fallback);
                    }
                    return;
                }
            }

            _validShaderList.Clear();
            _shaderSelectButton.text = "No Valid Targets Found";
            _targetReplacementShader = null;
        }

        private Dictionary<Type, UnityEngine.Object[]> _sceneObjectCache = new Dictionary<Type, UnityEngine.Object[]>();
        private Dictionary<string, Texture2D> _textureRecoveryCache = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);

        private T[] GetCachedObjects<T>(bool includeInactive = true) where T : UnityEngine.Object
        {
            Type t = typeof(T);
            if (_sceneObjectCache.TryGetValue(t, out var cached)) return cached as T[];
            var objs = FindObjectsOfType<T>(includeInactive);
            _sceneObjectCache[t] = objs;
            return objs;
        }

        private UnityEngine.Object[] GetCachedObjects(Type t, bool includeInactive = true)
        {
            if (t == null) return new UnityEngine.Object[0];
            if (_sceneObjectCache.TryGetValue(t, out var cached)) return cached;
            var objs = FindObjectsOfType(t, includeInactive);
            _sceneObjectCache[t] = objs;
            return objs;
        }

        [Serializable]
        public class AssetRecord
        {
            public string guid;
            public string hash;
            public int lastResolution;
            public int version;
            public bool failed;
        }

        [Serializable]
        public class WorldEngineCache
        {
            public List<AssetRecord> textures = new List<AssetRecord>();
            public List<AssetRecord> meshes = new List<AssetRecord>();
        }

        private const int CURRENT_ENGINE_CACHE_VERSION = 2;

        private WorldEngineCache _worldCache = new WorldEngineCache();

        private Dictionary<string, AssetRecord> _textureRecordMap = new Dictionary<string, AssetRecord>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, AssetRecord> _meshRecordMap = new Dictionary<string, AssetRecord>(StringComparer.OrdinalIgnoreCase);

        private string GetLookupCachePath()
        {
            string sceneName = UnityEditor.SceneManagement.EditorSceneManager.GetActiveScene().name;
            if (string.IsNullOrEmpty(sceneName)) sceneName = "Untitled";
            return $"Assets/VixenTools/Asset Database/Scene Lookup/{sceneName}_WorldEngineLookup.json";
        }

        private void LoadLookupCache()
        {
            string path = GetLookupCachePath();
            string absolutePath = System.IO.Path.GetFullPath(path);

            if (System.IO.File.Exists(absolutePath))
            {
                string json = System.IO.File.ReadAllText(absolutePath);
                _worldCache = JsonUtility.FromJson<WorldEngineCache>(json) ?? new WorldEngineCache();
            }
            else
            {
                _worldCache = new WorldEngineCache();
            }

            _textureRecordMap.Clear();
            _meshRecordMap.Clear();

            if (_worldCache.textures != null)
            {
                foreach (var rec in _worldCache.textures)
                {
                    if (rec != null && !string.IsNullOrEmpty(rec.guid))
                        _textureRecordMap[rec.guid] = rec;
                }
            }

            if (_worldCache.meshes != null)
            {
                foreach (var rec in _worldCache.meshes)
                {
                    if (rec != null && !string.IsNullOrEmpty(rec.guid))
                        _meshRecordMap[rec.guid] = rec;
                }
            }
        }

        private void SaveLookupCache()
        {
            string path = GetLookupCachePath();
            string absolutePath = System.IO.Path.GetFullPath(path);
            string dir = System.IO.Path.GetDirectoryName(absolutePath);

            if (!System.IO.Directory.Exists(dir))
                System.IO.Directory.CreateDirectory(dir);

            _worldCache.textures = _textureRecordMap.Values.ToList();
            _worldCache.meshes = _meshRecordMap.Values.ToList();

            string json = JsonUtility.ToJson(_worldCache, true);
            System.IO.File.WriteAllText(absolutePath, json);

            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }

        private bool ShouldProcessTextureAsset(string guid, string assetPath)
        {
            if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(assetPath))
                return true;

            string hash = AssetDatabase.GetAssetDependencyHash(assetPath).ToString();

            if (!_textureRecordMap.TryGetValue(guid, out var rec))
                return true;

            bool mustReprocess =
                rec.failed ||
                rec.version != CURRENT_ENGINE_CACHE_VERSION ||
                rec.lastResolution != _targetTextureResolution ||
                !string.Equals(rec.hash, hash, StringComparison.OrdinalIgnoreCase);

            return mustReprocess;
        }

        private void RecordTextureResult(string guid, string assetPath, bool success)
        {
            if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(assetPath))
                return;

            string hash = AssetDatabase.GetAssetDependencyHash(assetPath).ToString();

            if (!_textureRecordMap.TryGetValue(guid, out var rec))
            {
                rec = new AssetRecord { guid = guid };
                _textureRecordMap[guid] = rec;
            }

            rec.hash = hash;
            rec.lastResolution = _targetTextureResolution;
            rec.version = CURRENT_ENGINE_CACHE_VERSION;
            rec.failed = !success;
        }

        private bool ShouldProcessMeshAsset(string guid, string assetPath)
        {
            if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(assetPath))
                return true;

            string hash = AssetDatabase.GetAssetDependencyHash(assetPath).ToString();

            if (!_meshRecordMap.TryGetValue(guid, out var rec))
                return true;

            bool mustReprocess =
                rec.failed ||
                rec.version != CURRENT_ENGINE_CACHE_VERSION ||
                !string.Equals(rec.hash, hash, StringComparison.OrdinalIgnoreCase);

            return mustReprocess;
        }

        private void RecordMeshResult(string guid, string assetPath, bool success)
        {
            if (string.IsNullOrEmpty(guid) || string.IsNullOrEmpty(assetPath))
                return;

            string hash = AssetDatabase.GetAssetDependencyHash(assetPath).ToString();

            if (!_meshRecordMap.TryGetValue(guid, out var rec))
            {
                rec = new AssetRecord { guid = guid };
                _meshRecordMap[guid] = rec;
            }

            rec.hash = hash;
            rec.lastResolution = _targetTextureResolution;
            rec.version = CURRENT_ENGINE_CACHE_VERSION;
            rec.failed = !success;
        }

        private static Dictionary<(Type, string), System.Reflection.FieldInfo> _fieldCache = new Dictionary<(Type, string), System.Reflection.FieldInfo>();

        private System.Reflection.FieldInfo GetFieldCached(Type t, string name, System.Reflection.BindingFlags flags)
        {
            var key = (t, name);
            if (_fieldCache.TryGetValue(key, out var fi)) return fi;
            fi = t.GetField(name, flags);
            _fieldCache[key] = fi;
            return fi;
        }

        private Queue<Action> _workQueue = new Queue<Action>();
        private bool _isProcessingQueue = false;

        private void EnqueueWork(Action a) => _workQueue.Enqueue(a);

        private void StartProcessingQueue()
        {
            if (_isProcessingQueue) return;
            if (_workQueue.Count == 0) return;

            _isProcessingQueue = true;
            AssetDatabase.StartAssetEditing();
            EditorApplication.update += ProcessQueueTick;
        }

        private void ProcessQueueTick()
        {
            int perTick = 2;
            for (int i = 0; i < perTick && _workQueue.Count > 0; i++)
            {
                try
                {
                    _workQueue.Dequeue().Invoke();
                }
                catch (Exception e)
                {
                    Debug.LogError($"[VixForge] An asset in the queue failed: {e.Message}");
                }
            }

            if (_workQueue.Count == 0)
            {
                EditorApplication.update -= ProcessQueueTick;
                AssetDatabase.StopAssetEditing();
                AssetDatabase.Refresh();

                SaveLookupCache();

                _isProcessingQueue = false;
                EditorUtility.ClearProgressBar();

                InitiateFullSystemScan();
                Debug.Log("[VixForge] Background asset queue finished. Lookup checksum saved.");
            }
            else
            {
                EditorUtility.DisplayProgressBar("VixForge World Engine", $"Processing Asset Queue... ({_workQueue.Count} remaining)", 0.5f);
            }
        }

        private void InitiateFullSystemScan()
        {
            LoadLookupCache();
            EnsureDictionariesExist();
            RefreshCustomDropdown();

            _sceneObjectCache.Clear();
            _diagnosticsDb.Clear();
            _detectedTextures.Clear();
            _textureSlots.Clear();
            _looseTextures.Clear();
            _udonShapes.Clear();
            _syncedVariableCounts.Clear();
            _detectedAudio.Clear();
            _detectedMeshes.Clear();
            _detectedUITextures.Clear();

            AuditUdonAndNetwork();
            AuditLightingAndCameras();
            AuditPhysics();
            AuditTerrainAndEnvironment();
            AuditGeometryAndMaterials();
            AnalyzeTextures();
            AuditExplicitTextComponents();
            AuditCanvasesAndUIMemory();
            AuditUdonPersistence();

            AuditNativeVideoPipelines();
            AuditPostProcessing();
            AuditLightmapAndGI();
            AuditLightVolumesEcosystem();
            AuditParticleVolumesEcosystem();
            AuditProTVEcosystem();
            AuditTxlEcosystem();
            AuditTxlPlayerAudio();
            AuditTxlPortal();
            AuditTxlMisc();
            AuditIwaSyncEcosystem();
            AuditVizVidEcosystem();
            AuditRinvoSearchEcosystem();
            AuditAudioLinkEcosystem();
            AuditLTCGIPipeline();

            RenderDiagnosticSystem();

            VixenHeuristicsDashboard.Render(_performanceTab, _detectedTextures, _detectedMeshes, _detectedAudio, _detectedUITextures);
        }

        private void RenderDiagnosticSystem()
        {
            _systemContainer.Clear();
            var categories = _diagnosticsDb.Select(d => d.Category).Distinct().OrderBy(c => c).ToList();

            foreach (var category in categories)
            {
                bool isExpanded = _expandedCategories.Contains(category);

                var foldout = new Foldout { text = category, value = isExpanded };
                foldout.AddToClassList("system-foldout");

                var contentContainer = new VisualElement();
                contentContainer.AddToClassList("topology-container");
                foldout.Add(contentContainer);

                bool isLoaded = false;

                if (isExpanded)
                {
                    PopulateCategoryRows(category, contentContainer);
                    isLoaded = true;
                }

                foldout.RegisterValueChangedCallback(evt => {
                    if (evt.newValue)
                    {
                        _expandedCategories.Add(category);
                        if (!isLoaded)
                        {
                            PopulateCategoryRows(category, contentContainer);
                            isLoaded = true;
                        }
                    }
                    else
                    {
                        _expandedCategories.Remove(category);
                    }
                });

                _systemContainer.Add(foldout);
            }
        }

        private void PopulateCategoryRows(string category, VisualElement contentContainer)
        {
            var catIssues = _diagnosticsDb.Where(d => d.Category == category && d.FixPayload != null && !d.KeepOutOfBatch).ToList();
            var togglesByIssue = new Dictionary<EngineDiagnostic, Toggle>();

            if (catIssues.Count > 0)
            {
                var toggleAllRow = new VisualElement { style = { flexDirection = FlexDirection.Row, justifyContent = Justify.FlexEnd, marginBottom = 4 } };

                var toggleAllBtn = new Button(() => {
                    bool anyUnchecked = catIssues.Any(i => !i.IsSelected);
                    foreach (var batchIssue in catIssues)
                    {
                        batchIssue.IsSelected = anyUnchecked;
                        if (togglesByIssue.TryGetValue(batchIssue, out Toggle batchToggle)) batchToggle.SetValueWithoutNotify(anyUnchecked);
                    }
                }) { text = "Toggle All Fixes", style = { fontSize = 10, paddingLeft = 10, paddingRight = 10 } };

                toggleAllRow.Add(toggleAllBtn);
                contentContainer.Add(toggleAllRow);
            }

            var issuesInCategory = _diagnosticsDb.Where(d => d.Category == category).ToList();
            var issueTypes = issuesInCategory.Select(d => d.IssueType).Distinct().OrderBy(t => t);

            foreach (var issueType in issueTypes)
            {
                var subHeader = new Label($"■ {issueType}");
                subHeader.AddToClassList("issue-subheader");
                contentContainer.Add(subHeader);

                var specificIssues = issuesInCategory.Where(d => d.IssueType == issueType);
                foreach (var issue in specificIssues)
                {
                    var row = new VisualElement();
                    row.AddToClassList("spider-row");

                    Toggle toggle = null;
                    if (issue.FixPayload != null)
                    {
                        toggle = new Toggle { value = issue.IsSelected };
                        toggle.AddToClassList("vixen-toggle");
                        var currentIssue = issue;
                        toggle.RegisterValueChangedCallback(e => currentIssue.IsSelected = e.newValue);
                        row.Add(toggle);
                        togglesByIssue[issue] = toggle;
                    }
                    else
                    {
                        var spacer = new VisualElement { style = { width = 16, marginRight = 8, marginLeft = 2 } };
                        row.Add(spacer);
                    }

                    var issueForGhost = issue;
                    issueForGhost.OnFixedUIUpdate = () => {
                        row.SetEnabled(false);
                        row.style.opacity = 0.35f;
                        if (toggle != null) toggle.SetValueWithoutNotify(false);
                    };

                    var bar = new VisualElement { name = "indicator-bar" };
                    bar.AddToClassList("indicator-bar");
                    bar.style.backgroundColor = ColorUtility.TryParseHtmlString(issue.HexColor, out Color c) ? c : Color.white;
                    row.Add(bar);

                    string parents = ParentPath(issue.Context);
                    string text = parents == null ? issue.Description : issue.Description + "\n<size=10><color=#8b93a1>in " + parents + "</color></size>";
                    var label = new Label(text) { enableRichText = true };
                    label.AddToClassList("spider-label");
                    row.Add(label);

                    if (issue.Context != null)
                    {
                        var ctx = issue.Context;
                        row.RegisterCallback<MouseDownEvent>(e => { EditorGUIUtility.PingObject(ctx); Selection.activeObject = ctx; });
                    }

                    contentContainer.Add(row);
                }
            }
        }

        private EngineDiagnostic LogDiagnostic(string category, string type, string desc, string hex, UnityEngine.Object context, Action fixPayload = null, bool leavesOriginal = false)
        {
            if (fixPayload != null && !leavesOriginal && IsPackageAsset(context))
            {
                fixPayload = null;
                desc += " It sits in a package, so the World Engine leaves it alone.";
            }

            var diagnostic = new EngineDiagnostic {
                Category = category,
                IssueType = type,
                Description = desc,
                HexColor = hex,
                Context = context,
                FixPayload = fixPayload
            };
            _diagnosticsDb.Add(diagnostic);
            return diagnostic;
        }

        private static bool IsPackageAsset(UnityEngine.Object asset)
        {
            if (asset == null || !EditorUtility.IsPersistent(asset)) return false;
            string path = AssetDatabase.GetAssetPath(asset);
            return !string.IsNullOrEmpty(path) && path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
        }

        private const string ConvertedMaterialsFolder = "Assets/VixenTools/Converted/Materials";
        private readonly Dictionary<Material, Material> _convertedMaterials = new Dictionary<Material, Material>();
        private static System.Reflection.MethodInfo s_translateTo;
        private static bool s_translateSearched;

        private void ConvertMaterialInScene(Material original, string undoName)
        {
            if (original == null || _targetReplacementShader == null) return;

            Material copy;
            if (!_convertedMaterials.TryGetValue(original, out copy) || copy == null)
            {
                copy = CopyMaterial(original);
                if (copy == null) return;
                _convertedMaterials[original] = copy;
                TranslateMaterial(copy, _targetReplacementShader);
                EditorUtility.SetDirty(copy);
                AssetDatabase.SaveAssetIfDirty(copy);
            }

            if (_pendingMaterialSwaps != null)
            {
                _pendingMaterialSwaps[original] = copy;
                return;
            }

            SwapMaterialsInLoadedScenes(new Dictionary<Material, Material> { { original, copy } }, undoName);
        }

        private Dictionary<Material, Material> _pendingMaterialSwaps;

        private static readonly HashSet<string> s_valueArrayElementTypes = new HashSet<string>
        {
            "bool", "char", "int", "float", "double", "string", "UInt8", "SInt8", "UInt16", "SInt16", "UInt32", "SInt32", "UInt64", "SInt64",
            "Vector2f", "Vector3f", "Vector4f", "Quaternionf", "ColorRGBA", "Keyframe", "Matrix4x4f"
        };

        private static int SwapMaterialsInLoadedScenes(Dictionary<Material, Material> swaps, string undoName)
        {
            Undo.IncrementCurrentGroup();
            int undoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(undoName);

            var roots = new List<GameObject>();
            for (int s = 0; s < UnityEngine.SceneManagement.SceneManager.sceneCount; s++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(s);
                if (scene.isLoaded) roots.AddRange(scene.GetRootGameObjects());
            }

            int changed = 0;
            try
            {
                for (int i = 0; i < roots.Count; i++)
                {
                    EditorUtility.DisplayProgressBar("Moving The Scene Onto Converted Materials", roots[i].name, (float)i / roots.Count);
                    foreach (Component component in roots[i].GetComponentsInChildren<Component>(true))
                    {
                        if (component == null || component is Transform || component is ParticleSystem || component is Skybox) continue;
                        if (SwapMaterialReferences(component, swaps)) changed++;
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                Undo.CollapseUndoOperations(undoGroup);
            }

            Debug.Log($"[VixForge] {swaps.Count} converted material(s) now used by {changed} component(s) in the open scenes.");
            return changed;
        }

        private static bool SwapMaterialReferences(Component component, Dictionary<Material, Material> swaps)
        {
            using (var so = new SerializedObject(component))
            {
                SerializedProperty prop = so.GetIterator();
                bool enterChildren = true;
                bool changed = false;
                while (prop.Next(enterChildren))
                {
                    if (prop.propertyType == SerializedPropertyType.ObjectReference)
                    {
                        enterChildren = false;
                        if (prop.objectReferenceValue is Material mat && swaps.TryGetValue(mat, out Material copy))
                        {
                            prop.objectReferenceValue = copy;
                            changed = true;
                        }
                        continue;
                    }

                    enterChildren = prop.hasChildren && !(prop.isArray && s_valueArrayElementTypes.Contains(prop.arrayElementType));
                }

                if (changed) so.ApplyModifiedProperties();
                return changed;
            }
        }

        private static Material CopyMaterial(Material original)
        {
            if (!AssetDatabase.IsValidFolder(ConvertedMaterialsFolder))
            {
                string parent = "Assets";
                foreach (string part in ConvertedMaterialsFolder.Substring("Assets/".Length).Split('/'))
                {
                    string next = parent + "/" + part;
                    if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(parent, part);
                    parent = next;
                }
            }

            string safeName = string.Join("_", original.name.Split(System.IO.Path.GetInvalidFileNameChars()));
            string target = AssetDatabase.GenerateUniqueAssetPath(ConvertedMaterialsFolder + "/" + safeName + ".mat");
            string source = AssetDatabase.GetAssetPath(original);

            if (!string.IsNullOrEmpty(source) && source.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
            {
                if (!AssetDatabase.CopyAsset(source, target)) return null;
            }
            else
            {
                Material clone = UnityEngine.Object.Instantiate(original);
                clone.name = original.name;
                AssetDatabase.CreateAsset(clone, target);
            }

            return AssetDatabase.LoadAssetAtPath<Material>(target);
        }

        private void TranslateMaterial(Material material, Shader target)
        {
            if (!s_translateSearched)
            {
                s_translateSearched = true;
                Type translator = GetTypeSafe("VixForgeEditor.ShaderTranslations.ShaderTranslator");
                if (translator != null)
                    s_translateTo = translator.GetMethod("TranslateTo", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                        null, new[] { typeof(Material), typeof(Shader) }, null);
            }

            if (s_translateTo != null)
            {
                s_translateTo.Invoke(null, new object[] { material, target });
                return;
            }

            material.shader = target;
        }

        private static string ParentPath(UnityEngine.Object context)
        {
            GameObject go = context as GameObject;
            if (go == null && context is Component component) go = component.gameObject;
            if (go == null || EditorUtility.IsPersistent(go) || go.transform.parent == null) return null;

            var names = new List<string>();
            for (Transform t = go.transform.parent; t != null; t = t.parent) names.Add(t.name);
            names.Reverse();
            return string.Join(" / ", names);
        }

        private Type GetTypeSafe(string typeName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = assembly.GetType(typeName);
                if (t != null) return t;
            }
            return null;
        }

        private const int UDON_PER_FRAME_INSTRUCTION_THRESHOLD = 2500;

        private static readonly string[] VrslAudioLinkTypeNames =
        {
            "VRSL.VRStageLighting_AudioLink_Static",
            "VRSL.VRStageLighting_AudioLink_Laser",
            "VRSL_AudioLink_SmoothingPanel",
        };

        private static readonly string[] ProTvUrlInputHostTypeNames =
        {
            "ArchiTech.ProTV.MediaControls",
            "ArchiTech.ProTV.QueueUI",
            "ArchiTech.ProTV.PlaylistUI",
        };

        private VRC.SDK3.Components.VRCUrlInputField FindProTvUrlInput()
        {
            foreach (var typeName in ProTvUrlInputHostTypeNames)
            {
                Type hostType = GetTypeSafe(typeName);
                if (hostType == null) continue;

                foreach (var host in GetCachedObjects(hostType, true))
                {
                    var comp = host as Component;
                    if (comp == null) continue;

                    var field = comp.GetComponentInChildren<VRC.SDK3.Components.VRCUrlInputField>(true);
                    if (field != null) return field;
                }
            }
            return null;
        }

        private Component FindProTvUrlInputHost()
        {
            foreach (var typeName in ProTvUrlInputHostTypeNames)
            {
                Type hostType = GetTypeSafe(typeName);
                if (hostType == null) continue;

                foreach (var host in GetCachedObjects(hostType, true))
                {
                    var comp = host as Component;
                    if (comp != null && comp.GetComponentInChildren<VRC.SDK3.Components.VRCUrlInputField>(true) != null)
                    {
                        return comp;
                    }
                }
            }
            return null;
        }

        private string PickDefaultReplacementShader()
        {
            foreach (var name in ShaderDictionaryAsset.AllVixenShaders())
            {
                if (_validShaderList.Contains(name)) return name;
            }
            return _validShaderList.Count > 0 ? _validShaderList[0] : "VixForge/World Surface";
        }

        private Shader ResolveReplacementShader()
        {
            if (_targetReplacementShader != null) return _targetReplacementShader;

            foreach (var name in ShaderDictionaryAsset.AllVixenShaders())
            {
                Shader s = Shader.Find(name);
                if (s != null) return s;
            }
            return null;
        }

        private static readonly Dictionary<string, uint> UdonOpcodeSizes = new Dictionary<string, uint>(StringComparer.Ordinal)
        {
            { "NOP", 4 }, { "PUSH", 8 }, { "POP", 4 }, { "JUMP_IF_FALSE", 8 }, { "JUMP", 8 },
            { "EXTERN", 8 }, { "ANNOTATION", 8 }, { "JUMP_INDIRECT", 8 }, { "COPY", 4 },
        };

        private static readonly string[] UdonPerFrameEvents =
        {
            "_update", "_lateUpdate", "_fixedUpdate", "_postLateUpdate", "_onAnimatorMove", "_onAnimatorIK",
            "_onRenderObject", "_onWillRenderObject", "_onPreCull", "_onPreRender", "_onPostRender",
        };

        private sealed class UdonProgramShape
        {
            public int TotalInstructions;
            public int PerFrameInstructions;
            public int SyncedVariables;
            public readonly List<string> PerFrameEvents = new List<string>();
            public readonly HashSet<string> PerFrameExterns = new HashSet<string>(StringComparer.Ordinal);
        }

        private readonly Dictionary<UdonSharpProgramAsset, UdonProgramShape> _udonShapes = new Dictionary<UdonSharpProgramAsset, UdonProgramShape>();

        private UdonProgramShape GetUdonShape(UdonSharpProgramAsset asset, object cache, MethodInfo getUasm)
        {
            if (asset == null || cache == null || getUasm == null) return null;
            if (_udonShapes.TryGetValue(asset, out UdonProgramShape known)) return known;

            UdonProgramShape shape = null;
            try
            {
                string uasm = (string)getUasm.Invoke(cache, new object[] { asset });
                if (!string.IsNullOrEmpty(uasm)) shape = ReadUdonProgramShape(uasm);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Vixen World Engine] Could not read the compiled program of '{asset.name}': {e.Message}");
            }

            _udonShapes[asset] = shape;
            return shape;
        }

        private static UdonProgramShape ReadUdonProgramShape(string uasm)
        {
            var shape = new UdonProgramShape();
            var codes = new List<string>();
            var operands = new List<string>();
            var indexAt = new Dictionary<uint, int>();
            var exports = new Dictionary<string, int>(StringComparer.Ordinal);
            var pending = new List<string>();
            bool inCode = false;
            bool inData = false;
            uint address = 0;

            using (var reader = new StringReader(uasm))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string t = line.Trim();
                    if (t.Length == 0) continue;
                    if (t.StartsWith(".data_start", StringComparison.Ordinal)) { inData = true; continue; }
                    if (t.StartsWith(".data_end", StringComparison.Ordinal)) { inData = false; continue; }
                    if (inData && t.StartsWith(".sync ", StringComparison.Ordinal)) { shape.SyncedVariables++; continue; }
                    if (t.StartsWith(".code_start", StringComparison.Ordinal)) { inCode = true; continue; }
                    if (t.StartsWith(".code_end", StringComparison.Ordinal)) { inCode = false; continue; }
                    if (!inCode || t[0] == '.' || t[0] == '#') continue;
                    if (t[t.Length - 1] == ':') { pending.Add(t.Substring(0, t.Length - 1)); continue; }

                    int comma = t.IndexOf(',');
                    string code = (comma < 0 ? t : t.Substring(0, comma)).Trim();
                    if (!UdonOpcodeSizes.TryGetValue(code, out uint size)) continue;

                    foreach (string label in pending) exports[label] = codes.Count;
                    pending.Clear();
                    indexAt[address] = codes.Count;
                    codes.Add(code);
                    operands.Add(comma < 0 ? "" : t.Substring(comma + 1).Trim());
                    address += size;
                }
            }

            shape.TotalInstructions = codes.Count;

            var seen = new HashSet<int>();
            var stack = new Stack<int>();
            foreach (string ev in UdonPerFrameEvents)
            {
                if (!exports.TryGetValue(ev, out int start)) continue;
                shape.PerFrameEvents.Add(ev);
                stack.Push(start);
            }

            while (stack.Count > 0)
            {
                int i = stack.Pop();
                while (i >= 0 && i < codes.Count && seen.Add(i))
                {
                    string code = codes[i];
                    if (code == "JUMP_INDIRECT") break;
                    if (code == "EXTERN") shape.PerFrameExterns.Add(operands[i].Trim('"'));
                    if (code == "JUMP" || code == "JUMP_IF_FALSE")
                    {
                        if (TryParseUdonAddress(operands[i], out uint target) && indexAt.TryGetValue(target, out int next)) stack.Push(next);
                        else if (code == "JUMP") break;
                    }
                    i++;
                }
            }

            shape.PerFrameInstructions = seen.Count;
            return shape;
        }

        private static bool TryParseUdonAddress(string operand, out uint address)
        {
            address = 0;
            if (operand == null || operand.Length < 3 || operand[0] != '0' || (operand[1] != 'x' && operand[1] != 'X')) return false;
            return uint.TryParse(operand.Substring(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out address);
        }

        private static string UdonEventDisplayName(string udonEvent)
        {
            return udonEvent.Length > 1 ? char.ToUpperInvariant(udonEvent[1]) + udonEvent.Substring(2) : udonEvent;
        }

        private readonly Dictionary<UnityEngine.Object, int> _syncedVariableCounts = new Dictionary<UnityEngine.Object, int>();

        private int CountSyncedVariables(UdonBehaviour udon)
        {
            var source = udon.programSource;
            if (source == null) return 0;
            if (_syncedVariableCounts.TryGetValue(source, out int known)) return known;

            int count = -1;
            try
            {
                var serialized = source.SerializedProgramAsset;
                var program = serialized != null ? serialized.RetrieveProgram() : null;
                if (program != null && program.SyncMetadataTable != null) count = program.SyncMetadataTable.GetAllSyncMetadata().Count();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Vixen World Engine] Could not read the synced variables of '{source.name}': {e.Message}");
            }

            _syncedVariableCounts[source] = count;
            return count;
        }

        private static bool HasPhysicsNearby(Transform t)
        {
            return t.GetComponentInParent<Rigidbody>(true) != null
                || t.GetComponentInChildren<Rigidbody>(true) != null
                || t.GetComponentInParent<VRC.SDKBase.VRC_Pickup>(true) != null
                || t.GetComponentInChildren<VRC.SDKBase.VRC_Pickup>(true) != null;
        }

        private static System.Reflection.MethodInfo _getUdonTypeMethod;
        private static bool _udonReflectionInitialized = false;

        private static void EnsureUdonReflection()
        {
            if (_udonReflectionInitialized) return;

            try
            {
                var editorAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "UdonSharp.Editor");
                if (editorAsm != null)
                {
                    Type utilityType = editorAsm.GetType("UdonSharpEditor.UdonSharpEditorUtility") ?? editorAsm.GetType("UdonSharp.Editor.UdonSharpEditorUtility");
                    _getUdonTypeMethod = utilityType?.GetMethod("GetUdonSharpBehaviourType", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                }
            }
            catch (Exception) { }
            finally
            {
                _udonReflectionInitialized = true;
            }
        }

        private static Type GetUdonBackingType(UdonBehaviour udon)
        {
            if (udon == null || udon.programSource == null) return null;

            EnsureUdonReflection();
            if (_getUdonTypeMethod == null) return null;

            try
            {
                return _getUdonTypeMethod.Invoke(null, new object[] { udon }) as Type;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private Dictionary<VRC.Udon.AbstractUdonProgramSource, string> _udonTypeNameCache = new Dictionary<VRC.Udon.AbstractUdonProgramSource, string>();

        private string GetUdonTypeNameSafe(UdonBehaviour udon)
        {
            if (udon == null || udon.programSource == null) return string.Empty;

            if (_udonTypeNameCache.TryGetValue(udon.programSource, out string cachedName))
            {
                return cachedName;
            }

            EnsureUdonReflection();

            string resolvedName = string.Empty;

            Type resolvedType = GetUdonBackingType(udon);
            if (resolvedType != null) resolvedName = resolvedType.FullName;

            if (string.IsNullOrEmpty(resolvedName))
            {
                resolvedName = udon.programSource.name;
            }

            _udonTypeNameCache[udon.programSource] = resolvedName;

            return resolvedName;
        }

        public struct LTCGIValidationReport
        {
            public int TotalScreens;
            public int StaleScreenCount;
            public int OrphanedRenderers;
            public bool RequiresRebuild;
        }

        public LTCGIValidationReport CheckForStaleLTCGIData(Component adapter)
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            Type adapterType = adapter.GetType();

            var screenCountField = adapterType.GetField("_LTCGI_ScreenCount", flags);
            var dynamicCountField = adapterType.GetField("_LTCGI_ScreenCountDynamic", flags);

            int totalScreens = screenCountField != null ? Convert.ToInt32(screenCountField.GetValue(adapter)) : 0;
            int dynamicScreens = dynamicCountField != null ? Convert.ToInt32(dynamicCountField.GetValue(adapter)) : 0;

            var report = new LTCGIValidationReport { TotalScreens = totalScreens };
            bool needsRebuild = false;

            var screensField = adapterType.GetField("_Screens", flags);
            var extraDataField = adapterType.GetField("_LTCGI_ExtraData", flags);
            var transformsField = adapterType.GetField("_LTCGI_ScreenTransforms", flags);
            var renderersField = adapterType.GetField("_Renderers", flags);

            GameObject[] screens = screensField?.GetValue(adapter) as GameObject[];
            Vector4[] extraData = extraDataField?.GetValue(adapter) as Vector4[];
            Transform[] transforms = transformsField?.GetValue(adapter) as Transform[];
            Renderer[] renderers = renderersField?.GetValue(adapter) as Renderer[];

            if (screens != null && extraData != null)
            {
                for (int i = 0; i < totalScreens; i++)
                {
                    if (i >= screens.Length || i >= extraData.Length) break;

                    GameObject screenObj = screens[i];

                    if (screenObj == null || !screenObj.activeInHierarchy)
                    {
                        Vector4 data = extraData[i];
                        if (data.sqrMagnitude > 0.01f)
                        {
                            report.StaleScreenCount++;
                            needsRebuild = true;

                            extraData[i] = Vector4.zero;
                        }
                    }
                    else if (transforms != null && i < transforms.Length && transforms[i] != null)
                    {
                        Transform t = transforms[i];
                        if (t.hasChanged)
                        {
                            if (i >= dynamicScreens)
                            {
                                report.StaleScreenCount++;
                                needsRebuild = true;
                            }
                            t.hasChanged = false;
                        }
                    }
                }
            }

            if (renderers != null)
            {
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer r = renderers[i];

                    if (r == null)
                    {
                        report.OrphanedRenderers++;
                        needsRebuild = true;
                    }
                }
            }

            report.RequiresRebuild = needsRebuild;
            return report;
        }

        private void AuditLTCGIPipeline()
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;

            Type adapterType = GetTypeSafe("LTCGI_UdonAdapter");
            Type controllerType = GetTypeSafe("pi.LTCGI.LTCGI_Controller");
            Type screenType = GetTypeSafe("pi.LTCGI.LTCGI_Screen");

            if (controllerType != null)
            {
                var controllers = GetCachedObjects(controllerType);
                foreach (var ctrl in controllers)
                {
                    var comp = (Component)ctrl;

                    var bakeKeyField = controllerType.GetField("bakeMaterialReset_key", flags);
                    var bakeProgField = controllerType.GetField("bakeInProgress", flags);

                    if (bakeKeyField != null && bakeProgField != null)
                    {
                        bool isBaking = Convert.ToBoolean(bakeProgField.GetValue(ctrl));
                        object keys = bakeKeyField.GetValue(ctrl);

                        if (isBaking && (keys == null || keys.Equals(null)))
                        {
                            LogDiagnostic("LTCGI: BAKE DESYNC", "Bake Cache Deadlock (NRE)",
                                $"The LTCGI Controller '{comp.gameObject.name}' is stuck in a 'Bake In Progress' state, but its material cache is corrupted. Clicking 'Reset Settings' in the inspector will throw a MissingReferenceException. Click Fix to force-clear the deadlock.",
                                "#ff00aa", comp, () => {
                                    Undo.RecordObject(comp, "Clear LTCGI Bake Cache");

                                    Type matListType = typeof(System.Collections.Generic.List<Material>);
                                    bakeKeyField.SetValue(ctrl, Activator.CreateInstance(matListType));

                                    var bakeValField = controllerType.GetField("bakeMaterialReset_val", flags);
                                    if (bakeValField != null)
                                    {
                                        Type enumListType = typeof(System.Collections.Generic.List<UnityEngine.MaterialGlobalIlluminationFlags>);
                                        bakeValField.SetValue(ctrl, Activator.CreateInstance(enumListType));
                                    }

                                    bakeProgField.SetValue(ctrl, false);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(comp);
                                    UnityEngine.Debug.Log("[VixenWorldSpider] LTCGI Bake Deadlock Cleared. Controller reset successful.");
                                });
                        }
                    }

                    var videoTexField = controllerType.GetField("VideoTexture", flags);
                    if (videoTexField != null && screenType != null)
                    {
                        Texture currentVideoTex = videoTexField.GetValue(ctrl) as Texture;

                        var screens = GetCachedObjects(screenType);
                        bool hasDynamicScreens = false;
                        foreach(var s in screens)
                        {
                            var dynField = screenType.GetField("Dynamic", flags);
                            if (dynField != null && Convert.ToBoolean(dynField.GetValue(s))) {
                                hasDynamicScreens = true;
                                break;
                            }
                        }

                        if (hasDynamicScreens && currentVideoTex == null)
                        {
                            Texture detectedVideoTex = null;
                            string detectedPlayer = "";

                            Type protvType = GetTypeSafe("ArchiTech.ProTV.TVManager");
                            if (protvType != null) {
                                var tvs = GetCachedObjects(protvType);
                                if (tvs.Length > 0) {
                                    var customTexField = protvType.GetField("customTexture", flags);
                                    detectedVideoTex = customTexField?.GetValue(tvs[0]) as Texture;
                                    detectedPlayer = "ProTV Custom Texture";
                                }
                            }

                            if (detectedVideoTex == null) {
                                Type txlScreenMgrType = GetTypeSafe("Texel.ScreenManager");
                                if (txlScreenMgrType != null) {
                                    var sms = GetCachedObjects(txlScreenMgrType);
                                    if (sms.Length > 0) {
                                        var crtProp = new SerializedObject((Component)sms[0]).FindProperty("outputCRT");
                                        detectedVideoTex = crtProp?.objectReferenceValue as Texture;
                                        detectedPlayer = "TXL Output CRT";
                                    }
                                }
                            }

                            if (detectedVideoTex != null)
                            {
                                LogDiagnostic("LTCGI: SETUP", "Missing Video Texture",
                                    $"'{comp.gameObject.name}' has dynamic screens but no VideoTexture assigned. Detected {detectedPlayer} ('{detectedVideoTex.name}'). Ready to auto-link.",
                                    "#00e5ff", comp, () => {
                                        Undo.RecordObject(comp, "Link Video Texture to LTCGI");
                                        videoTexField.SetValue(ctrl, detectedVideoTex);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(comp);
                                    });
                            }
                            else
                            {
                                LogDiagnostic("LTCGI: SETUP", "Missing Video Texture",
                                    $"'{comp.gameObject.name}' has dynamic screens but no VideoTexture assigned. You must manually assign your video player's output Render Texture for lighting to react.",
                                    "#ffaa00", comp);
                            }
                        }
                    }
                }

                if (adapterType != null)
                {
                    foreach (var adapter in GetCachedObjects(adapterType))
                    {
                        var component = (Component)adapter;
                        LTCGIValidationReport report = CheckForStaleLTCGIData(component);

                        if (report.RequiresRebuild)
                        {
                            string issueDesc = "";
                            if (report.StaleScreenCount > 0) issueDesc += $"\n• {report.StaleScreenCount} Ghost/Desynced Screens";
                            if (report.OrphanedRenderers > 0) issueDesc += $"\n• {report.OrphanedRenderers} Destroyed/Orphaned Renderers";

                            LogDiagnostic("LTCGI: GHOST SCREENS", "Stale Data Rebuild Required",
                                $"Adapter '{component.gameObject.name}' has accumulated fragmented memory arrays.{issueDesc}\nThis causes ghost lighting and wastes GPU cycles.",
                                "#ff4444", component, () => {

                                    var singletonField = controllerType.GetField("Singleton", flags);
                                    var singleton = singletonField?.GetValue(null);

                                    if (singleton != null)
                                    {
                                        var updateMethodParamless = controllerType.GetMethod("UpdateMaterials", new Type[0]);
                                        if (updateMethodParamless != null) {
                                            updateMethodParamless.Invoke(singleton, null);
                                        } else {
                                            var updateMethod = controllerType.GetMethod("UpdateMaterials", new Type[] { typeof(bool), screenType });
                                            updateMethod?.Invoke(singleton, new object[] { false, null });
                                        }
                                        UnityEngine.Debug.Log("[VixenWorldSpider] Forced native LTCGI Controller Rebuild.");
                                    }
                                });
                        }

                        var blurCrtField = adapterType.GetField("BlurCRTInput", flags);
                        if (blurCrtField != null)
                        {
                            CustomRenderTexture blurCrt = blurCrtField.GetValue(adapter) as CustomRenderTexture;
                            if (blurCrt != null && blurCrt.material != null && blurCrt.material.HasTexture("_MainTex"))
                            {
                                Texture mainTex = blurCrt.material.GetTexture("_MainTex");
                                if (mainTex == null)
                                {
                                    LogDiagnostic("LTCGI: SCREEN SETUP", "Unbound Video Texture",
                                        $"Adapter '{component.gameObject.name}' has no VideoTexture bound to its Blur Chain. Dynamic video lighting will fail.",
                                        "#00e5ff", component, null);
                                }
                            }
                        }
                    }
                }
            }
        }

        private void AuditNativeVideoPipelines()
        {
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type audioLinkType = GetTypeSafe("AudioLink.AudioLink");
            var alInstances = audioLinkType != null ? GetCachedObjects(audioLinkType, true) : null;
            Component alCore = (alInstances != null && alInstances.Length > 0) ? (Component)alInstances[0] : null;

            Type avProType = GetTypeSafe("VRC.SDK3.Video.Components.AVPro.VRCAVProVideoPlayer");
            if (avProType != null)
            {
                foreach (var player in GetCachedObjects(avProType))
                {
                    var component = (Component)player;

                    var maxResField = avProType.GetField("maximumResolution", flags);
                    if (maxResField != null)
                    {
                        int res = Convert.ToInt32(maxResField.GetValue(player));
                        if (res == 0 || res > 1080)
                        {
                            string resStr = res == 0 ? "UNLIMITED (0)" : $"{res}p";
                            LogDiagnostic("VIDEO: BANDWIDTH", "Extreme AVPro Resolution",
                                $"'{component.gameObject.name}' has maximumResolution set to {resStr}. Forcing unconstrained or 4K streams will absolutely cripple instance bandwidth and crash Quest users. Throttle to 1080 or 720.",
                                "#ff00aa", component, () => {
                                    Undo.RecordObject(component, "Throttle AVPro Resolution");
                                    maxResField.SetValue(player, 1080);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }

                    var lowLatencyField = avProType.GetField("useLowLatency", flags);
                    if (lowLatencyField != null && Convert.ToBoolean(lowLatencyField.GetValue(player)))
                    {
                        LogDiagnostic("VIDEO: STABILITY", "Low Latency Enabled",
                            $"'{component.gameObject.name}' has 'Use Low Latency' enabled. This removes the video buffer and will cause severe stuttering for any player without a perfect internet connection. Disable for general media.",
                            "#ffaa00", component, () => {
                                Undo.RecordObject(component, "Disable Low Latency");
                                lowLatencyField.SetValue(player, false);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });
                    }

                    if (alCore != null)
                    {
                        var audioSourcesField = avProType.GetField("targetAudioSources", flags);
                        var sources = audioSourcesField?.GetValue(player) as AudioSource[];
                        var alSourceField = audioLinkType.GetField("audioSource", flags);
                        var currentAlSource = alSourceField?.GetValue(alCore) as AudioSource;

                        if (sources != null && sources.Length > 0)
                        {
                            bool linked = sources.Any(s => s != null && s == currentAlSource);
                            if (!linked)
                            {
                                LogDiagnostic("AUDIOLINK: SETUP", "AVPro Not Linked to AudioLink",
                                    $"AVPro Player '{component.name}' outputs audio to '{sources[0].name}', but AudioLink is not listening to it. Reactive materials will not pulse.",
                                    "#00e5ff", component, () => {
                                        Undo.RecordObject(alCore, "Link AVPro to AudioLink");
                                        alSourceField.SetValue(alCore, sources[0]);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(alCore);
                                    });
                            }
                        }
                    }
                }
            }

            Type unityVideoType = GetTypeSafe("VRC.SDK3.Video.Components.VRCUnityVideoPlayer");
            if (unityVideoType != null)
            {
                foreach (var player in GetCachedObjects(unityVideoType))
                {
                    var component = (Component)player;

                    var maxResField = unityVideoType.GetField("maximumResolution", flags);
                    if (maxResField != null)
                    {
                        int res = Convert.ToInt32(maxResField.GetValue(player));
                        if (res == 0 || res > 1080)
                        {
                            string resStr = res == 0 ? "UNLIMITED (0)" : $"{res}p";
                            LogDiagnostic("VIDEO: BANDWIDTH", "Extreme Unity Video Resolution",
                                $"'{component.gameObject.name}' has maximumResolution set to {resStr}. Forcing unconstrained or 4K streams will cripple instance bandwidth.",
                                "#ff00aa", component, () => {
                                    Undo.RecordObject(component, "Throttle Unity Video Resolution");
                                    maxResField.SetValue(player, 1080);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }

                    if (alCore != null)
                    {
                        var audioSourcesField = unityVideoType.GetField("targetAudioSources", flags);
                        var sources = audioSourcesField?.GetValue(player) as AudioSource[];
                        var alSourceField = audioLinkType.GetField("audioSource", flags);
                        var currentAlSource = alSourceField?.GetValue(alCore) as AudioSource;

                        if (sources != null && sources.Length > 0)
                        {
                            bool linked = sources.Any(s => s != null && s == currentAlSource);
                            if (!linked)
                            {
                                LogDiagnostic("AUDIOLINK: SETUP", "Unity Video Not Linked to AudioLink",
                                    $"Unity Video Player '{component.name}' outputs audio to '{sources[0].name}', but AudioLink is not listening to it.",
                                    "#00e5ff", component, () => {
                                        Undo.RecordObject(alCore, "Link Unity Video to AudioLink");
                                        alSourceField.SetValue(alCore, sources[0]);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(alCore);
                                    });
                            }
                        }
                    }
                }
            }
        }

        private void AuditTxlEcosystem()
        {
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type audioLinkType = GetTypeSafe("AudioLink.AudioLink");
            var alInstances = audioLinkType != null ? GetCachedObjects(audioLinkType, true) : null;
            Component alCore = (alInstances != null && alInstances.Length > 0) ? (Component)alInstances[0] : null;

            var udonBehaviours = GetCachedObjects<UdonBehaviour>(true);
            foreach (var udon in udonBehaviours)
            {
                if (udon.programSource == null)
                {
                    LogDiagnostic("TXL ECOSYSTEM & UDON", "Orphaned UdonBehaviour", $"'{udon.gameObject.name}' has a dead Udon component with no program source. It will bloat serialization.", "#ff00aa", udon.gameObject, () => {
                        Undo.DestroyObjectImmediate(udon);
                    });
                }
            }

            Type debugUserListType = GetTypeSafe("Texel.DebugUserList");
            if (debugUserListType != null)
            {
                foreach (var dul in GetCachedObjects(debugUserListType))
                {
                    LogDiagnostic("TXL ECOSYSTEM & UDON", "Debug GC Sink Active", $"'{((Component)dul).gameObject.name}' contains a Texel DebugUserList. This allocates massive amounts of string garbage per frame on player updates. Disable before publishing.", "#ffaa00", (Component)dul);
                }
            }

            Type accessControlType = GetTypeSafe("Texel.AccessControl");
            if (accessControlType != null)
            {
                foreach (var acl in GetCachedObjects(accessControlType))
                {
                    var component = (Component)acl;
                    var whitelistField = accessControlType.GetField("userWhitelist", flags);
                    if (whitelistField != null)
                    {
                        var whitelist = whitelistField.GetValue(acl) as string[];
                        if (whitelist != null && whitelist.Length > 50)
                        {
                            LogDiagnostic("TXL ECOSYSTEM & UDON", "Inefficient Inline Whitelist", $"'{component.gameObject.name}' has an inline array of {whitelist.Length} users. Use a remote list or hashed whitelist instead.", "#00e5ff", component);
                        }
                    }
                }
            }

            if (alCore != null)
            {
                Type syncPlayerType = GetTypeSafe("Texel.SyncPlayer") ?? GetTypeSafe("Texel.Video.SyncPlayer");
                Type txlPlayerType = GetTypeSafe("Texel.TXLVideoPlayer");

                var players = new List<Component>();
                if (syncPlayerType != null) players.AddRange(GetCachedObjects(syncPlayerType, true).Cast<Component>());
                if (txlPlayerType != null) players.AddRange(GetCachedObjects(txlPlayerType, true).Cast<Component>());

                foreach (var player in players.Distinct())
                {
                    var sourcesField = player.GetType().GetField("audioSources", flags);
                    if (sourcesField == null)
                    {
                        CheckTxlAudioManagerLink(player, alCore, flags);
                        continue;
                    }
                    var sources = sourcesField.GetValue(player) as AudioSource[];
                    var alSourceField = audioLinkType.GetField("audioSource", flags);
                    var currentAlSource = alSourceField?.GetValue(alCore) as AudioSource;

                    if (sources != null && sources.Length > 0)
                    {
                        if (!sources.Any(s => s != null && s == currentAlSource))
                        {
                            LogDiagnostic("AUDIOLINK: SETUP", "TXL Player Not Linked to AudioLink",
                                $"TXL Video Player '{player.gameObject.name}' outputs audio to '{sources[0].name}', but AudioLink is not listening. Reactive materials will not pulse during video playback.",
                                "#00e5ff", player.gameObject, () => {
                                    Undo.RecordObject(alCore, "Link TXL to AudioLink");
                                    alSourceField.SetValue(alCore, sources[0]);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(alCore);
                                });
                        }
                    }
                }
            }

            Type screenManagerType = GetTypeSafe("Texel.ScreenManager");
            if (screenManagerType != null)
            {
                foreach (var sm in GetCachedObjects(screenManagerType, true))
                {
                    var smComp = (Component)sm;
                    SerializedObject smSO = new SerializedObject(smComp);
                    List<CustomRenderTexture> crtsToCheck = new List<CustomRenderTexture>();

                    var legacyCrtProp = smSO.FindProperty("outputCRT");
                    if (legacyCrtProp != null && legacyCrtProp.objectReferenceValue != null)
                        crtsToCheck.Add(legacyCrtProp.objectReferenceValue as CustomRenderTexture);

                    var crtArrayProp = smSO.FindProperty("renderOutCrt");
                    if (crtArrayProp != null && crtArrayProp.isArray)
                    {
                        for (int i = 0; i < crtArrayProp.arraySize; i++)
                        {
                            var crtElement = crtArrayProp.GetArrayElementAtIndex(i);
                            if (crtElement != null && crtElement.objectReferenceValue != null)
                            {
                                var crt = crtElement.objectReferenceValue as CustomRenderTexture;
                                if (!crtsToCheck.Contains(crt)) crtsToCheck.Add(crt);
                            }
                        }
                    }

                    foreach (var crt in crtsToCheck)
                    {
                        if (crt == null) continue;

                        if (crt.updateMode != CustomRenderTextureUpdateMode.Realtime)
                        {
                            LogDiagnostic("TXL RENDER ECOSYSTEM", "CRT Update Mode Not Realtime",
                                $"CRT '{crt.name}' on '{smComp.gameObject.name}' is OnDemand. Force to Realtime to prevent frozen video frames in VRChat.",
                                "#ffaa00", crt, () => {
                                    Undo.RecordObject(crt, "Fix CRT Update Mode");
                                    crt.updateMode = CustomRenderTextureUpdateMode.Realtime;
                                });
                        }

                        if (!crt.doubleBuffered)
                        {
                            LogDiagnostic("TXL RENDER ECOSYSTEM", "CRT Screen Tearing Risk",
                                $"CRT '{crt.name}' is not double buffered. This will cause visible flickering/tearing on screens.",
                                "#ffaa00", crt, () => {
                                    Undo.RecordObject(crt, "Enable CRT Double Buffering");
                                    crt.doubleBuffered = true;
                                });
                        }
                    }
                }
            }

            Type rinvoType = GetTypeSafe("Rinvo.YoutubeSearchManager");
            bool hasRinvo = rinvoType != null && GetCachedObjects(rinvoType, true).Length > 0;

            foreach (var comp in GetCachedObjects<UdonSharpBehaviour>(true))
            {
                if (comp != null && comp.GetType().Name.Contains("PlaylistQueue"))
                {
                    SerializedObject queueSO = new SerializedObject(comp);
                    SerializedProperty allowProxyProp = queueSO.FindProperty("allowAddFromProxy");
                    SerializedProperty interruptProp = queueSO.FindProperty("canInterruptSources");

                    if (interruptProp != null && !interruptProp.boolValue && hasRinvo)
                    {
                        LogDiagnostic("TXL QUEUE ECOSYSTEM", "Queue Auto-Play Deadlock",
                            $"The Playlist Queue '{comp.gameObject.name}' has 'Can Interrupt Sources' disabled. This will block Rinvo instant-play requests.",
                            "#00e5ff", comp, () => {
                                Undo.RecordObject(comp, "Enable Queue Source Interruption");
                                queueSO.Update();
                                interruptProp.boolValue = true;
                                queueSO.ApplyModifiedProperties();
                            });
                    }

                    if (allowProxyProp != null && hasRinvo && !allowProxyProp.boolValue)
                    {
                        LogDiagnostic("TXL QUEUE & ACCESS", "Proxy Queue Rejection",
                            $"'{comp.gameObject.name}' has 'Allow Add From Proxy' disabled. This breaks the link with Rinvo search.",
                            "#ff00aa", comp, () => {
                                Undo.RecordObject(comp, "Enable Proxy Adding");
                                queueSO.Update();
                                allowProxyProp.boolValue = true;
                                queueSO.ApplyModifiedProperties();
                            });
                    }
                }
            }
        }

        private static AudioSource[] GetProTvSpeakers(Type vpManagerType, object vpm, BindingFlags flags)
        {
            if (vpManagerType.GetField("speakers", flags)?.GetValue(vpm) is AudioSource[] legacy)
                return legacy.Where(s => s != null).ToArray();

            var spatial = vpManagerType.GetField("spatialSpeakers", flags)?.GetValue(vpm) as AudioSource[] ?? new AudioSource[0];
            var stereo = vpManagerType.GetField("stereoSpeakers", flags)?.GetValue(vpm) as AudioSource[] ?? new AudioSource[0];
            return spatial.Concat(stereo).Where(s => s != null).Distinct().ToArray();
        }

        private void CheckTxlAudioManagerLink(Component player, Component alCore, BindingFlags flags)
        {
            var manager = player.GetType().GetField("audioManager", flags)?.GetValue(player) as Component;
            if (manager == null) return;

            var alSystemField = manager.GetType().GetField("audioLinkSystem", flags);
            if (alSystemField == null || (alSystemField.GetValue(manager) as UnityEngine.Object) != null) return;

            UdonBehaviour alBehaviour = alCore.GetComponent<UdonBehaviour>();
            Action fix = null;
            if (alBehaviour != null)
            {
                fix = () => {
                    Undo.RecordObject(manager, "Link TXL to AudioLink");
                    alSystemField.SetValue(manager, alBehaviour);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(manager);
                };
            }

            LogDiagnostic("AUDIOLINK: SETUP", "TXL Player Not Linked to AudioLink",
                $"The Audio Manager of TXL Video Player '{player.gameObject.name}' has no AudioLink assigned. Reactive materials will not pulse during video playback.",
                "#00e5ff", manager.gameObject, fix);
        }

        private void AuditProTVEcosystem()
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

            Type proTvType = GetTypeSafe("ArchiTech.ProTV.TVManager");
            Type vpManagerType = GetTypeSafe("ArchiTech.ProTV.VPManager");
            Type audioLinkType = GetTypeSafe("AudioLink.AudioLink");
            Type proTvAlAdapterType = GetTypeSafe("ArchiTech.ProTV.AudioAdapter") ?? GetTypeSafe("ArchiTech.ProTV.AudioLinkAdapter");

            var alInstances = audioLinkType != null ? GetCachedObjects(audioLinkType, true) : null;
            Component alCore = (alInstances != null && alInstances.Length > 0) ? (Component)alInstances[0] : null;

            if (proTvType != null)
            {
                var tvs = GetCachedObjects(proTvType, true);

                if (tvs.Length > 0 && alCore != null)
                {
                    Component mainTv = (Component)tvs[0];
                    var adapters = proTvAlAdapterType != null ? GetCachedObjects(proTvAlAdapterType, true) : new UnityEngine.Object[0];

                    if (adapters.Length == 0)
                    {
                        var alSourceField = audioLinkType.GetField("audioSource", flags);
                        var currentAlSource = alSourceField?.GetValue(alCore) as AudioSource;
                        bool isLinked = false;
                        AudioSource firstAvailableSpeaker = null;

                        if (vpManagerType != null)
                        {
                            foreach (var vpm in mainTv.GetComponentsInChildren(vpManagerType, true))
                            {
                                var speakers = GetProTvSpeakers(vpManagerType, vpm, flags);
                                if (speakers.Length > 0)
                                {
                                    if (firstAvailableSpeaker == null) firstAvailableSpeaker = speakers[0];
                                    if (speakers.Contains(currentAlSource)) isLinked = true;
                                }
                            }
                        }

                        if (!isLinked && firstAvailableSpeaker != null)
                        {
                            LogDiagnostic("PROTV SETUP", "AudioLink Disconnected from TV",
                                $"AudioLink is not listening to any of '{mainTv.gameObject.name}'s speakers. Reactive materials will not pulse. (Note: Using ProTV's audio adapter is recommended for multi-player switching).",
                                "#00e5ff", alCore, () => {
                                    Undo.RecordObject(alCore, "Link TV to AudioLink");
                                    alSourceField.SetValue(alCore, firstAvailableSpeaker);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(alCore);
                                });
                        }
                    }
                    else
                    {
                        foreach (var adapter in adapters)
                        {
                            var comp = (Component)adapter;
                            var tvField = proTvAlAdapterType.GetField("tv", flags);
                            var alField = proTvAlAdapterType.GetField("audioLinkInstance", flags) ?? proTvAlAdapterType.GetField("audioLink", flags);
                            var enableAlField = proTvAlAdapterType.GetField("enableAudioLink", flags);
                            bool audioLinkWanted = enableAlField == null || Convert.ToBoolean(enableAlField.GetValue(adapter));

                            var linkedTv = tvField?.GetValue(adapter) as Component;
                            var linkedAl = alField?.GetValue(adapter) as Component;

                            if (linkedTv == null)
                            {
                                LogDiagnostic("PROTV SETUP", "Adapter Missing TV",
                                    $"ProTV audio adapter '{comp.gameObject.name}' is not linked to a TVManager. It will not receive hot-swap events.",
                                    "#00e5ff", comp, () => {
                                        Undo.RecordObject(comp, "Link Adapter to TV");
                                        tvField.SetValue(adapter, mainTv);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(comp);
                                    });
                            }

                            if (linkedAl == null && alField != null && audioLinkWanted)
                            {
                                LogDiagnostic("PROTV SETUP", "Adapter Missing AudioLink",
                                    $"ProTV audio adapter '{comp.gameObject.name}' is not linked to the AudioLink Core.",
                                    "#00e5ff", comp, () => {
                                        Undo.RecordObject(comp, "Link Adapter to AudioLink");
                                        alField.SetValue(adapter, alCore);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(comp);
                                    });
                            }
                        }
                    }
                }

                int globalTextureCount = 0;
                foreach (var tv in tvs)
                {
                    var component = (Component)tv;
                    SerializedObject tvSO = new SerializedObject(component);

                    var enableHDRField = proTvType.GetField("enableHDR", flags);
                    if (enableHDRField != null && Convert.ToBoolean(enableHDRField.GetValue(tv)))
                    {
                        LogDiagnostic("PROTV VRAM: HDR BLOAT", "HDR Video Enabled", $"'{component.gameObject.name}' has HDR enabled. This forces ARGB64, doubling video texture VRAM footprint.", "#ff00aa", component, () => {
                            Undo.RecordObject(component, "Disable HDR on ProTV");
                            enableHDRField.SetValue(tv, false);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                    }

                    var bakeGlobalField = proTvType.GetField("bakeGlobalVideoTexture", flags);
                    if (bakeGlobalField != null && Convert.ToBoolean(bakeGlobalField.GetValue(tv)))
                    {
                        LogDiagnostic("PROTV VRAM: BAKED GSV", "Baked Global Texture", $"'{component.gameObject.name}' bakes the global texture. This adds an extra internal Blit pass and wastes GPU memory if not explicitly needed.", "#ffaa00", component, () => {
                            Undo.RecordObject(component, "Disable Baked Global Texture");
                            bakeGlobalField.SetValue(tv, false);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                    }

                    var preferAltField = proTvType.GetField("preferAlternateUrlForQuest", flags);
                    if (preferAltField != null && !Convert.ToBoolean(preferAltField.GetValue(tv)))
                    {
                        LogDiagnostic("PROTV COMPATIBILITY: QUEST FALLBACK", "Missing Quest Fallback", $"'{component.gameObject.name}' has 'Prefer Alternate URL for Quest' disabled. Android clients will try to resolve high-bitrate PC endpoints, often resulting in silent fail.", "#ffaa00", component, () => {
                            Undo.RecordObject(component, "Enable Quest Fallback");
                            preferAltField.SetValue(tv, true);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                    }

                    SerializedProperty aspectProp = tvSO.FindProperty("defaultAspectRatio");
                    if (aspectProp == null) aspectProp = tvSO.FindProperty("aspectRatio");

                    if (aspectProp != null)
                    {
                        float tvAspect = aspectProp.floatValue;
                        if (tvAspect <= 0f || Math.Abs(tvAspect - 1.777777f) > 0.05f && Math.Abs(tvAspect - 1.333333f) > 0.05f && Math.Abs(tvAspect - 2.333333f) > 0.05f)
                        {
                            LogDiagnostic("PROTV CONFIG: INVALID ASPECT", "Non-Standard Aspect Ratio", $"'{component.gameObject.name}' has its default aspect ratio set to {tvAspect:F3}. This breaks the screen shader's bounds and UV calculations. Click Fix to force standard 16:9.", "#ff00aa", component, () => {
                                tvSO.Update();
                                aspectProp.floatValue = 1.777777f;
                                tvSO.ApplyModifiedProperties();
                            });
                        }
                    }

                    var enableGSVField = proTvType.GetField("enableGSV", flags);
                    if (enableGSVField != null && Convert.ToBoolean(enableGSVField.GetValue(tv))) globalTextureCount++;

                    var videoManagersField = proTvType.GetField("videoManagers", flags);
                    if (videoManagersField != null)
                    {
                        var videoManagers = videoManagersField.GetValue(tv) as Array;
                        if (videoManagers == null || videoManagers.Length == 0)
                        {
                            LogDiagnostic("PROTV CRITICAL: MISSING MANAGERS", "Missing Video Managers", $"'{component.gameObject.name}' has no VPManagers assigned. The TV will crash when it starts.", "#ff00aa", component);
                        }
                    }

                    SerializedProperty customTexProp = tvSO.FindProperty("customTexture");
                    if (customTexProp != null && customTexProp.objectReferenceValue != null)
                    {
                        RenderTexture customTex = customTexProp.objectReferenceValue as RenderTexture;
                        if (customTex != null)
                        {
                            if (customTex.width != 1920 || customTex.height != 1080)
                            {
                                float mb = (customTex.width * customTex.height * 4) / 1048576f;
                                LogDiagnostic("PROTV VRAM: OPTIMIZATION", "Non-Standard Render Texture",
                                    $"'{component.gameObject.name}' has a custom RenderTexture assigned of {customTex.width}x{customTex.height} (~{mb:F2} MB). ProTV operates optimally at exactly 1920x1080. Click fix to resize the asset.",
                                    "#ffaa00", customTex, () => {
                                        Undo.RecordObject(customTex, "Resize Custom RenderTexture");
                                        customTex.Release();
                                        customTex.width = 1920;
                                        customTex.height = 1080;
                                        customTex.Create();
                                        EditorUtility.SetDirty(customTex);
                                        AssetDatabase.SaveAssets();
                                    });
                            }
                        }
                    }
                }

                if (globalTextureCount > 1)
                {
                    LogDiagnostic("PROTV RENDER: GSV CONFLICT", "GSV Conflict", $"Found {globalTextureCount} TVs with Global Video Texture (GSV) enabled. Only one should be active to prevent global shader variable tearing.", "#ff00aa", null);
                }
            }

            Type mediaControlsType = GetTypeSafe("ArchiTech.ProTV.MediaControls");
            if (mediaControlsType != null)
            {
                foreach (var controls in GetCachedObjects(mediaControlsType))
                {
                    var component = (Component)controls;
                    var realtimeSeekField = mediaControlsType.GetField("realtimeSeek", flags);

                    if (realtimeSeekField != null && Convert.ToBoolean(realtimeSeekField.GetValue(controls)))
                    {
                        LogDiagnostic("PROTV COMPUTE: GC ALLOCATION SINK", "GC Allocation Sink", $"'{component.gameObject.name}' has Realtime Seek enabled. Updating TMP clock strings per-frame causes severe Garbage Collection spikes.", "#ffaa00", component, () => {
                            Undo.RecordObject(component, "Disable Realtime Seek");
                            realtimeSeekField.SetValue(controls, false);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                    }
                }
            }

            Type playlistDataType = GetTypeSafe("ArchiTech.ProTV.PlaylistData");
            if (playlistDataType != null)
            {
                foreach (var playlistData in GetCachedObjects(playlistDataType))
                {
                    var component = (Component)playlistData;
                    var imagesField = playlistDataType.GetField("images", flags);

                    if (imagesField != null)
                    {
                        Sprite[] images = imagesField.GetValue(playlistData) as Sprite[];
                        if (images != null && images.Length > 20)
                        {
                            LogDiagnostic("PROTV VRAM: THUMBNAIL BLOAT", "Playlist Thumbnail Bloat", $"'{component.gameObject.name}' contains {images.Length} sprites serialized in the playlist. Ensure these are aggressively crunched, or it will bloat world VRAM.", "#ffaa00", component);
                        }
                    }
                }
            }

            Type playlistSearchType = GetTypeSafe("ArchiTech.ProTV.PlaylistSearch");
            if (playlistSearchType != null)
            {
                foreach (var search in GetCachedObjects(playlistSearchType))
                {
                    var component = (Component)search;
                    var aggroField = playlistSearchType.GetField("searchAggressionLevel", flags);
                    if (aggroField != null)
                    {
                        int aggro = Convert.ToInt32(aggroField.GetValue(search));
                        if (aggro > 10)
                        {
                            LogDiagnostic("PROTV COMPUTE: SEARCH BOTTLENECK", "Compute Bottleneck", $"'{component.gameObject.name}' has Search Aggression set to {aggro}. This high value will spike frame times on Quest/Low-End PCVR during playlist searches.", "#00e5ff", component, () => {
                                Undo.RecordObject(component, "Throttle Search Aggression");
                                aggroField.SetValue(search, 5);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });
                        }
                    }
                }
            }

            Type rtgiType = GetTypeSafe("ArchiTech.ProTV.RTGIUpdater");
            if (rtgiType != null)
            {
                foreach (var rtgi in GetCachedObjects(rtgiType))
                {
                    var component = (Component)rtgi;
                    var runOnMobileField = rtgiType.GetField("runOnMobile", flags);
                    if (runOnMobileField != null && Convert.ToBoolean(runOnMobileField.GetValue(rtgi)))
                    {
                        LogDiagnostic("PROTV COMPUTE: MOBILE RTGI SINK", "Mobile Compute Sink", $"'{component.gameObject.name}' is running RTGI updates on Mobile. Real-time GI updates in LateUpdate will wreck Quest frame rates.", "#ff00aa", component, () => {
                            Undo.RecordObject(component, "Disable Mobile RTGI");
                            runOnMobileField.SetValue(rtgi, false);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                    }
                }
            }

            Type queueType = GetTypeSafe("ArchiTech.ProTV.Queue");
            if (queueType != null)
            {
                foreach (var queue in GetCachedObjects(queueType))
                {
                    var component = (Component)queue;
                    var maxEntriesField = queueType.GetField("maxEntriesPerPlayer", flags);
                    var maxBurstField = queueType.GetField("maxBurstEntriesPerPlayer", flags);

                    if (maxEntriesField != null && maxBurstField != null)
                    {
                        int maxEntries = Convert.ToInt32(maxEntriesField.GetValue(queue));
                        int maxBurst = Convert.ToInt32(maxBurstField.GetValue(queue));

                        if (maxEntries > 10 || maxBurst > 3)
                        {
                            LogDiagnostic("PROTV NETWORK: QUEUE SPAM RISK", "High Queue Burst/Limits", $"'{component.gameObject.name}' allows players to add {maxBurst} burst entries or {maxEntries} total entries. This enables bad actors to instantly fill the queue and trigger VRChat's Udon network rate limits.", "#ffaa00", component, () => {
                                Undo.RecordObject(component, "Throttle Queue Limits");
                                if (maxEntries > 10) maxEntriesField.SetValue(queue, 10);
                                if (maxBurst > 3) maxBurstField.SetValue(queue, 3);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });
                        }
                    }
                }
            }

            Type tvTogglesType = GetTypeSafe("ArchiTech.ProTV.TVToggles");
            if (tvTogglesType != null)
            {
                foreach (var toggles in GetCachedObjects(tvTogglesType))
                {
                    var component = (Component)toggles;
                    var superField = tvTogglesType.GetField("superGameObjects", flags);
                    var authField = tvTogglesType.GetField("authorizedGameObjects", flags);
                    var unauthField = tvTogglesType.GetField("unauthorizedGameObjects", flags);

                    int totalCount = 0;
                    if (superField != null && superField.GetValue(toggles) is GameObject[] s) totalCount += s.Length;
                    if (authField != null && authField.GetValue(toggles) is GameObject[] a) totalCount += a.Length;
                    if (unauthField != null && unauthField.GetValue(toggles) is GameObject[] u) totalCount += u.Length;

                    if (totalCount > 20)
                    {
                        LogDiagnostic("PROTV COMPUTE: MASSIVE TOGGLE ARRAY", "Massive Toggle Event", $"'{component.gameObject.name}' iterates over {totalCount} GameObjects on state changes. Toggling this many objects at once can cause a noticeable frame hitch. Consider grouping them under a single parent.", "#ffaa00", component);
                    }
                }
            }

            if (vpManagerType != null)
            {
                foreach (var vpm in GetCachedObjects(vpManagerType))
                {
                    var component = (Component)vpm;

                    Component parentTv = null;
                    bool parentHasGSV = false;
                    if (proTvType != null)
                    {
                        parentTv = component.GetComponentInParent(proTvType);
                        if (parentTv != null)
                        {
                            var enableGSVField = proTvType.GetField("enableGSV", flags);
                            parentHasGSV = enableGSVField != null && Convert.ToBoolean(enableGSVField.GetValue(parentTv));
                        }
                    }

                    foreach (var speaker in GetProTvSpeakers(vpManagerType, vpm, flags))
                    {
                        if (speaker.spatialBlend > 0.8f && speaker.maxDistance > 100f)
                        {
                            LogDiagnostic("PROTV AUDIO: SPATIALIZATION BLEED", "Excessive 3D Max Distance",
                                $"The speaker '{speaker.name}' on '{component.gameObject.name}' is set to 3D, but has a maxDistance of {speaker.maxDistance}m. This essentially forces it to behave as 2D audio that bleeds through walls, destroying occlusion logic.",
                                "#00e5ff", speaker);
                        }
                    }

                    var screensField = vpManagerType.GetField("screens", flags);
                    if (screensField != null)
                    {
                        var screens = screensField.GetValue(vpm) as GameObject[];
                        if (screens != null)
                        {
                            foreach (var scr in screens)
                            {
                                if (scr == null) continue;

                                float aspect = 0f;
                                string dimensions = "";

                                RectTransform rect = scr.GetComponent<RectTransform>();
                                if (rect != null)
                                {
                                    if (rect.rect.height != 0) aspect = rect.rect.width / rect.rect.height;
                                    dimensions = $"{rect.rect.width}x{rect.rect.height} (UI)";
                                }
                                else
                                {
                                    Vector3 scale = scr.transform.lossyScale;
                                    if (scale.y != 0) aspect = Math.Abs(scale.x / scale.y);
                                    dimensions = $"Scale: {scale.x:F2}x{scale.y:F2} (Mesh)";
                                }

                                if (aspect > 0)
                                {
                                    if (Math.Abs(aspect - 1.0f) < 0.05f)
                                    {
                                        LogDiagnostic("PROTV DESIGN: UNCALIBRATED SCREEN MESH", "1:1 Screen Mesh Scale",
                                            $"The screen '{scr.name}' assigned to '{component.gameObject.name}' has a 1:1 physical aspect ratio [{dimensions}]. Unless you are explicitly relying on the shader's aspect-correction (which wastes fragment operations), scale it to a standard ratio like 16:9 (e.g., X: 1.6, Y: 0.9).",
                                            "#00e5ff", scr);
                                    }
                                }

                                var rend = scr.GetComponent<Renderer>();
                                if (rend != null)
                                {
                                    foreach (var mat in rend.sharedMaterials)
                                    {
                                        if (mat == null) continue;

                                        if (parentHasGSV && mat.HasProperty("_UseGlobalTexture") && !mat.IsKeywordEnabled("_USEGLOBALTEXTURE"))
                                        {
                                            LogDiagnostic("PROTV SHADER: GSV DESYNC", "Missing Global Texture Keyword",
                                                $"The TV '{parentTv.name}' has Global Video Texture (GSV) enabled, but the screen material on '{scr.name}' is missing the _USEGLOBALTEXTURE keyword. The TV is running an expensive blit pass that this material ignores.",
                                                "#ff00aa", scr, () => {
                                                    Undo.RecordObject(mat, "Enable GSV Keyword");
                                                    mat.SetFloat("_UseGlobalTexture", 1f);
                                                    mat.EnableKeyword("_USEGLOBALTEXTURE");
                                                    EditorUtility.SetDirty(mat);
                                                });
                                        }

                                        if (mat.globalIlluminationFlags == MaterialGlobalIlluminationFlags.RealtimeEmissive)
                                        {
                                            LogDiagnostic("PROTV RENDER: REALTIME GI SINK", "Realtime GI on Screen",
                                                $"The screen '{scr.name}' assigned to '{component.gameObject.name}' has Realtime Emissive enabled. This forces Unity to recalculate the entire room's Global Illumination every frame the video plays.",
                                                "#ff00aa", scr, () => {
                                                    Undo.RecordObject(mat, "Disable Realtime GI");
                                                    mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
                                                    EditorUtility.SetDirty(mat);
                                                });
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            Type queueUiType = GetTypeSafe("ArchiTech.ProTV.QueueUI");
            Type historyUiType = GetTypeSafe("ArchiTech.ProTV.HistoryUI");
            Type playlistUiType = GetTypeSafe("ArchiTech.ProTV.PlaylistUI");

            var complexUis = new List<Component>();
            if (queueUiType != null) complexUis.AddRange(GetCachedObjects(queueUiType).Cast<Component>());
            if (historyUiType != null) complexUis.AddRange(GetCachedObjects(historyUiType).Cast<Component>());
            if (playlistUiType != null) complexUis.AddRange(GetCachedObjects(playlistUiType).Cast<Component>());

            foreach (var uiComp in complexUis)
            {
                Canvas parentCanvas = uiComp.GetComponentInParent<Canvas>();
                if (parentCanvas != null && parentCanvas.isRootCanvas)
                {
                    LogDiagnostic("PROTV UI: CANVAS REBUILD CASCADE", "Canvas Rebuild Cascade", $"'{uiComp.gameObject.name}' modifies layout elements on a Root Canvas. This forces a full rebuild of the entire Canvas every time an item changes. Nest it inside a sub-canvas.", "#ffaa00", parentCanvas.gameObject);
                }

                var casters = uiComp.GetComponentsInChildren<UnityEngine.UI.GraphicRaycaster>(true);
                if (casters.Length > 1)
                {
                    LogDiagnostic("PROTV UI: RAYCASTER BLOAT", "Nested GraphicRaycasters",
                        $"'{uiComp.gameObject.name}' contains {casters.Length} GraphicRaycaster components. VRChat evaluates every raycaster in the hierarchy against the VRCUiShape per-frame. Remove redundant raycasters from nested elements to recover CPU overhead.",
                        "#ffaa00", uiComp.gameObject);
                }
            }

            Type atToggleType = GetTypeSafe("ArchiTech.Umbrella.ATToggle");
            if (atToggleType != null)
            {
                foreach (var toggle in GetCachedObjects(atToggleType))
                {
                    var component = (Component)toggle;
                    var actionsField = atToggleType.BaseType.GetField("actions", flags);
                    if (actionsField != null && actionsField.GetValue(toggle) is int[] actions && actions.Length > 15)
                    {
                        LogDiagnostic("UMBRELLA COMPUTE: MASSIVE TOGGLE EVENT", "Massive Toggle Event", $"'{component.gameObject.name}' iterates over {actions.Length} actions on state change. Toggling this many objects simultaneously will cause a noticeable frame hitch.", "#ffaa00", component);
                    }
                }
            }

            Type zoneTriggerType = GetTypeSafe("ArchiTech.Umbrella.ZoneTrigger");
            if (zoneTriggerType != null)
            {
                foreach (var trigger in GetCachedObjects(zoneTriggerType))
                {
                    var component = (Component)trigger;
                    var typeField = zoneTriggerType.GetField("triggerType", flags);
                    if (typeField != null && Convert.ToInt32(typeField.GetValue(trigger)) == 2)
                    {
                        if (component.GetComponents<Collider>().Length == 0)
                        {
                            LogDiagnostic("UMBRELLA LOGIC: MISSING COLLIDER", "ZoneTrigger Missing Collider", $"'{component.gameObject.name}' is set to use a Collider for its trigger area, but no Collider component is attached to the GameObject.", "#ff00aa", component);
                        }
                    }
                }
            }

            Type actionProxyType = GetTypeSafe("ArchiTech.Umbrella.ColliderActionProxy");
            if (actionProxyType != null)
            {
                foreach (var proxy in GetCachedObjects(actionProxyType))
                {
                    var component = (Component)proxy;
                    var targetField = actionProxyType.GetField("eventTarget", flags);
                    if (targetField != null && targetField.GetValue(proxy) == null)
                    {
                        LogDiagnostic("UMBRELLA LOGIC: DEAD PROXY", "Dead ColliderActionProxy", $"'{component.gameObject.name}' is missing an Event Target (UdonBehaviour). Interactions and Collisions will fail silently.", "#ff00aa", component);
                    }
                }
            }

            Type proxyType = GetTypeSafe("ArchiTech.ProTV.Extras.UIToAnimatorProxy");
            if (proxyType != null)
            {
                foreach (var proxy in GetCachedObjects(proxyType))
                {
                    var component = (Component)proxy;
                    var animatorsField = proxyType.GetField("animators", flags);
                    var parametersField = proxyType.GetField("parameters", flags);

                    if (animatorsField != null && parametersField != null)
                    {
                        var animators = animatorsField.GetValue(proxy) as Animator[];
                        var parameters = parametersField.GetValue(proxy) as string[];

                        if (animators != null && parameters != null)
                        {
                            for (int i = 0; i < animators.Length; i++)
                            {
                                if (animators[i] != null && (i >= parameters.Length || string.IsNullOrWhiteSpace(parameters[i])))
                                {
                                    LogDiagnostic("EXTRAS LOGIC: UNMAPPED PROXY", "Unmapped Animator Proxy", $"'{component.gameObject.name}' has Animator '{animators[i].name}' assigned but is missing the target Parameter string at index {i}.", "#ffaa00", component);
                                }
                            }
                        }
                    }
                }
            }

            int forcedError = SessionState.GetInt("FORCE-VIDEO-ERROR", -1);
            if (forcedError != -1)
            {
                LogDiagnostic("SHIM CONFIG: FORCED ERROR ACTIVE", "Forced Video Error Active",
                    $"The PlayMode URL Resolver is currently configured to simulate a VideoError ({(VRC.SDK3.Components.Video.VideoError)forcedError}). Video playback in Editor will artificially fail until cleared.",
                    "#ffaa00", null, () => {
                        SessionState.SetInt("FORCE-VIDEO-ERROR", -1);
                    });
            }

            Type avproType = GetTypeSafe("RenderHeads.Media.AVProVideo.MediaPlayer");
            if (avproType != null)
            {
                var buildTargetGroup = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
                string defines = PlayerSettings.GetScriptingDefineSymbolsForGroup(buildTargetGroup);

                if (!defines.Contains("AVPRO_IMPORTED"))
                {
                    LogDiagnostic("SHIM CONFIG: AVPRO DEFINE MISSING", "AVPro Define Missing",
                        "AVPro is installed in the project, but the 'AVPRO_IMPORTED' scripting define is missing from Player Settings. Editor playmode AVPro simulation will not function correctly.",
                        "#ff00aa", null, () => {
                            string newDefines = string.IsNullOrWhiteSpace(defines) ? "AVPRO_IMPORTED" : defines + ";AVPRO_IMPORTED";
                            PlayerSettings.SetScriptingDefineSymbolsForGroup(buildTargetGroup, newDefines);
                        });
                }
            }
        }

        private void AuditIwaSyncEcosystem()
        {
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type audioLinkType = GetTypeSafe("AudioLink.AudioLink");
            var alInstances = audioLinkType != null ? GetCachedObjects(audioLinkType, true) : null;
            Component alCore = (alInstances != null && alInstances.Length > 0) ? (Component)alInstances[0] : null;

            Type iwaType = GetTypeSafe("HoshinoLabs.IwaSync3.IwaSync3");
            if (iwaType != null)
            {
                foreach (var iwa in GetCachedObjects(iwaType))
                {
                    var component = (Component)iwa;
                    var maxResField = iwaType.GetField("maximumResolution", flags);
                    if (maxResField != null)
                    {
                        int res = Convert.ToInt32(maxResField.GetValue(iwa));
                        if (res > 720)
                        {
                            LogDiagnostic("IWASYNC3 ECOSYSTEM", "High Default Resolution",
                                $"'{component.gameObject.name}' defaults to {res}p. Forcing high resolutions can cripple instance bandwidth and Quest frame rates.",
                                "#ffaa00", component, () => {
                                    Undo.RecordObject(component, "Throttle IwaSync3 Resolution");
                                    maxResField.SetValue(iwa, 720);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }
                }
            }

            Type playlistType = GetTypeSafe("HoshinoLabs.IwaSync3.Playlist");
            if (playlistType != null)
            {
                foreach (var pl in GetCachedObjects(playlistType))
                {
                    var component = (Component)pl;
                    var limitField = playlistType.GetField("playlistLimitCount", flags);
                    if (limitField != null)
                    {
                        int limit = Convert.ToInt32(limitField.GetValue(pl));
                        if (limit <= 0 || limit > 50)
                        {
                            LogDiagnostic("IWASYNC3 ECOSYSTEM", "Unbounded Playlist Fetch",
                                $"'{component.gameObject.name}' has no strict playlist fetch limit ({limit}). Massive YouTube playlists will choke Udon's network queue on load.",
                                "#ff00aa", component, () => {
                                    Undo.RecordObject(component, "Set Safe Playlist Limit");
                                    limitField.SetValue(pl, 50);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }
                }
            }

            Type speakerType = GetTypeSafe("HoshinoLabs.IwaSync3.Speaker");
            if (speakerType != null)
            {
                var speakers = GetCachedObjects(speakerType);
                bool isAudioLinkConnected = false;
                AudioSource firstValidSpeakerSource = null;

                foreach (var spk in speakers)
                {
                    var component = (Component)spk;

                    var spatializeField = speakerType.GetField("spatialize", flags);
                    if (spatializeField != null)
                    {
                        bool spatialize = Convert.ToBoolean(spatializeField.GetValue(spk));
                        if (!spatialize)
                        {
                            LogDiagnostic("IWASYNC3 ECOSYSTEM", "Global 2D Speaker",
                                $"'{component.gameObject.name}' has spatialization disabled. This forces 2D global audio, which can drown out player voices unless you meant it for background music.",
                                "#ffaa00", component, () => {
                                    Undo.RecordObject(component, "Enable Speaker Spatialization");
                                    spatializeField.SetValue(spk, true);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }

                    AudioSource speakerSource = component.GetComponent<AudioSource>();
                    if (speakerSource != null)
                    {
                        if (firstValidSpeakerSource == null) firstValidSpeakerSource = speakerSource;

                        if (alCore != null)
                        {
                            var alSourceField = audioLinkType.GetField("audioSource", flags);
                            var currentAlSource = alSourceField?.GetValue(alCore) as AudioSource;
                            if (currentAlSource == speakerSource) isAudioLinkConnected = true;
                        }
                    }
                }

                if (alCore != null && speakers.Length > 0 && !isAudioLinkConnected && firstValidSpeakerSource != null)
                {
                    LogDiagnostic("AUDIOLINK: SETUP", "IwaSync3 Not Linked to AudioLink",
                        $"AudioLink is not listening to any of IwaSync3's Speakers. Reactive materials will not pulse during video playback.",
                        "#00e5ff", alCore, () => {
                            var alSourceField = audioLinkType.GetField("audioSource", flags);
                            Undo.RecordObject(alCore, "Link IwaSync3 to AudioLink");
                            alSourceField.SetValue(alCore, firstValidSpeakerSource);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(alCore);
                        });
                }
            }

            Type screenType = GetTypeSafe("HoshinoLabs.IwaSync3.Screen");
            if (screenType != null)
            {
                foreach (var scr in GetCachedObjects(screenType))
                {
                    var component = (Component)scr;
                    var matIndexField = screenType.GetField("materialIndex", flags);
                    var screenRendererField = screenType.GetField("screen", flags);

                    if (screenRendererField != null && matIndexField != null)
                    {
                        var renderer = screenRendererField.GetValue(scr) as Renderer;
                        if (renderer != null)
                        {
                            int idx = Convert.ToInt32(matIndexField.GetValue(scr));
                            if (idx >= 0 && idx < renderer.sharedMaterials.Length)
                            {
                                Material targetMat = renderer.sharedMaterials[idx];
                                if (targetMat != null && targetMat.globalIlluminationFlags == MaterialGlobalIlluminationFlags.RealtimeEmissive)
                                {
                                    LogDiagnostic("IWASYNC3 ECOSYSTEM", "Realtime GI Compute Sink",
                                        $"'{component.gameObject.name}' drives a screen material set to Realtime Emissive. This forces Unity to recalculate Global Illumination every frame the video plays.",
                                        "#ff00aa", component, () => {
                                            Undo.RecordObject(targetMat, "Disable Realtime GI on Screen");
                                            targetMat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
                                            EditorUtility.SetDirty(targetMat);
                                        });
                                }
                            }
                        }
                    }
                }
            }

            Type videoCoreType = GetTypeSafe("HoshinoLabs.IwaSync3.Udon.VideoCore");
            if (videoCoreType != null)
            {
                foreach (var core in GetCachedObjects(videoCoreType))
                {
                    var component = (Component)core;
                    var syncFreqField = videoCoreType.GetField("syncFrequency", flags);
                    if (syncFreqField != null)
                    {
                        float freq = Convert.ToSingle(syncFreqField.GetValue(core));
                        if (freq < 5.0f)
                        {
                            LogDiagnostic("IWASYNC3 ECOSYSTEM", "Aggressive Video Sync",
                                $"'{component.gameObject.name}' has a sync frequency of {freq}s. Syncing video state this rapidly consumes severe network bandwidth and causes player IK to lag.",
                                "#ffaa00", component, () => {
                                    Undo.RecordObject(component, "Throttle Sync Frequency");
                                    syncFreqField.SetValue(core, 9.2f);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }
                }
            }

            Type udonScreenType = GetTypeSafe("HoshinoLabs.IwaSync3.Udon.VideoScreen");
            if (udonScreenType != null)
            {
                foreach (var scr in GetCachedObjects(udonScreenType))
                {
                    var component = (Component)scr;
                    var emissiveBoostField = udonScreenType.GetField("defaultEmissiveBoost", flags);
                    if (emissiveBoostField != null)
                    {
                        float boost = Convert.ToSingle(emissiveBoostField.GetValue(scr));
                        if (boost > 1.5f)
                        {
                            LogDiagnostic("IWASYNC3 ECOSYSTEM", "Blinding Emissive Boost",
                                $"'{component.gameObject.name}' has an emissive boost of {boost}. Values above 1.5 usually cause severe post-processing blowout, blinding VR users in dark worlds.",
                                "#ff00aa", component, () => {
                                    Undo.RecordObject(component, "Normalize Emissive Boost");
                                    emissiveBoostField.SetValue(scr, 1.0f);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }
                }
            }

            Type eventInvokerType = GetTypeSafe("HoshinoLabs.IwaSync3.Udon.CustomEventInvoker");
            if (eventInvokerType != null)
            {
                foreach (var invoker in GetCachedObjects(eventInvokerType))
                {
                    var component = (Component)invoker;
                    LogDiagnostic("IWASYNC3 ECOSYSTEM", "Runtime Instantiation Risk",
                        $"'{component.gameObject.name}' contains a CustomEventInvoker. This script uses Instantiate() at runtime to process delayed events. Rapidly triggering UI elements connected to this will cause severe Garbage Collection spikes and frame stutters.",
                        "#ffaa00", component);
                }
            }
        }

        private void AuditVizVidEcosystem()
        {
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type vvmwCoreType = GetTypeSafe("JLChnToZ.VRC.VVMW.Core");
            Type vvmwRateLimitType = GetTypeSafe("JLChnToZ.VRC.VVMW.RateLimitResolver");
            Type vvmwFrontendType = GetTypeSafe("JLChnToZ.VRC.VVMW.FrontendHandler");
            Type vvmwUiHandlerType = GetTypeSafe("JLChnToZ.VRC.VVMW.UIHandler");
            Type vvmwVideoPlayerHandlerType = GetTypeSafe("JLChnToZ.VRC.VVMW.VideoPlayerHandler");
            Type vvmwGlobalSettingsType = GetTypeSafe("JLChnToZ.VRC.VVMW.Designer.GlobalSettings");
            Type audioLinkType = GetTypeSafe("AudioLink.AudioLink");

            var alInstances = audioLinkType != null ? GetCachedObjects(audioLinkType, true) : null;
            Component alCore = (alInstances != null && alInstances.Length > 0) ? (Component)alInstances[0] : null;

            if (vvmwCoreType != null)
            {
                if (vvmwGlobalSettingsType != null)
                {
                    var globalSettings = GetCachedObjects(vvmwGlobalSettingsType, true);
                    if (globalSettings.Length > 1)
                    {
                        LogDiagnostic("VIZVID ECOSYSTEM", "Singleton Violation: Global Settings",
                            $"Found {globalSettings.Length} GlobalSettings instances. VVMW expects a single global settings module. Multiple instances will trigger race conditions and failures at startup.",
                            "#ff00aa", (Component)globalSettings[1]);
                    }
                }

                var cores = GetCachedObjects(vvmwCoreType, true);
                foreach (var core in cores)
                {
                    var component = (Component)core;

                    var handlersField = vvmwCoreType.GetField("playerHandlers", flags);
                    if (handlersField != null)
                    {
                        var handlers = handlersField.GetValue(core) as Component[];
                        if (handlers == null || handlers.Length == 0)
                        {
                            LogDiagnostic("VIZVID ECOSYSTEM", "Disconnected Player Handlers",
                                $"'{component.gameObject.name}' has no registered Player Handlers. The video backend is orphaned and will silently fail to load media.",
                                "#ff00aa", component);
                        }
                        else if (vvmwVideoPlayerHandlerType != null)
                        {
                            foreach(var handler in handlers)
                            {
                                if (handler != null && handler.GetType() == vvmwVideoPlayerHandlerType)
                                {
                                    var isAvProField = vvmwVideoPlayerHandlerType.GetField("isAvPro", flags);
                                    var fallbackField = vvmwVideoPlayerHandlerType.GetField("fallbackHandler", flags);

                                    bool isAvPro = isAvProField != null && (bool)isAvProField.GetValue(handler);
                                    var fallback = fallbackField != null ? fallbackField.GetValue(handler) as Component : null;

                                    if (isAvPro && fallback == null)
                                    {
                                        LogDiagnostic("VIZVID: CROSS-PLATFORM", "Missing Quest Fallback (AVPro)",
                                            $"Video Handler '{handler.gameObject.name}' is an AVPro player but lacks a Unity Video Fallback Handler. Android/Quest clients cannot natively process AVPro and will be locked out of the stream.",
                                            "#00e5ff", handler);
                                    }
                                }
                            }
                        }
                    }

                    var audioSourcesField = vvmwCoreType.GetField("audioSources", flags);
                    if (audioSourcesField != null)
                    {
                        var audioSources = audioSourcesField.GetValue(core) as AudioSource[];
                        if (audioSources != null)
                        {
                            foreach (var src in audioSources)
                            {
                                if (src != null && src.spatialBlend < 1f)
                                {
                                    LogDiagnostic("VIZVID AUDIO: SPATIALIZATION", "2D Audio Bleed Risk",
                                        $"AudioSource '{src.gameObject.name}' linked to VVMW is not fully 3D spatialized (Blend: {src.spatialBlend}). This will broadcast instance-wide unless specifically intended.",
                                        "#00e5ff", src, () => {
                                            Undo.RecordObject(src, "Force 3D Spatialization");
                                            src.spatialBlend = 1f;
                                            PrefabUtility.RecordPrefabInstancePropertyModifications(src);
                                        });
                                }
                            }
                        }
                    }

                    var alRefField = vvmwCoreType.GetField("audioLink", flags);
                    if (alRefField != null)
                    {
                        var linkedAl = alRefField.GetValue(core);
                        if (linkedAl == null && alCore != null)
                        {
                            LogDiagnostic("VIZVID: SETUP", "AudioLink Not Linked",
                                $"VizVid Core '{component.gameObject.name}' is not linked to the AudioLink prefab. VizVid cannot automatically sync media states (Play/Pause) or pipe audio into the shaders.",
                                "#00e5ff", component, () => {
                                    Undo.RecordObject(component, "Link VizVid to AudioLink");
                                    alRefField.SetValue(core, alCore);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }

                    var screenTargetsField = vvmwCoreType.GetField("screenTargets", flags);
                    if (screenTargetsField != null)
                    {
                        var screenTargets = screenTargetsField.GetValue(core) as UnityEngine.Object[];
                        if (screenTargets != null)
                        {
                            foreach (var target in screenTargets)
                            {
                                if (target is Renderer rend)
                                {
                                    foreach (var mat in rend.sharedMaterials)
                                    {
                                        if (mat != null && !mat.shader.name.StartsWith("JLChnToZ/Video") && !_validShaderList.Contains(mat.shader.name))
                                        {
                                            LogDiagnostic("VIZVID: RENDERING", "Non-Whitelisted Target Shader",
                                                $"VVMW Screen '{rend.name}' uses '{mat.shader.name}'. Video color spaces (Gamma to Linear) or inverted UVs from AVPro may render incorrectly unless the shader actively supports '_IsAVProVideo'.",
                                                "#ffaa00", rend);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if (vvmwRateLimitType != null)
            {
                var resolvers = GetCachedObjects(vvmwRateLimitType, true);
                if (resolvers.Length == 0 && vvmwCoreType != null && GetCachedObjects(vvmwCoreType, true).Length > 0)
                {
                    LogDiagnostic("VIZVID: NETWORK SETUP", "Missing Rate Limit Resolver",
                        $"The scene utilizes VizVid but lacks a RateLimitResolver. Rapid video switching requests from late-joiners may trigger VRChat API rate limits, causing instance desyncs.",
                        "#ff00aa", null);
                }
            }

            if (vvmwFrontendType != null)
            {
                var frontends = GetCachedObjects(vvmwFrontendType, true);
                foreach(var frontend in frontends)
                {
                    var coreField = vvmwFrontendType.GetField("core", flags);
                    if (coreField != null)
                    {
                        var linkedCore = coreField.GetValue(frontend) as Component;
                        if (linkedCore == null)
                        {
                            LogDiagnostic("VIZVID INTERFACE", "Orphaned Frontend Handler",
                                $"FrontendHandler '{((Component)frontend).gameObject.name}' is decoupled. It has no linked VizVid Core and will not run.",
                                "#ff00aa", (Component)frontend);
                        }
                    }
                }
            }

            if (vvmwUiHandlerType != null)
            {
                var uiHandlers = GetCachedObjects(vvmwUiHandlerType, true);
                foreach(var ui in uiHandlers)
                {
                    var coreField = vvmwUiHandlerType.GetField("core", flags);
                    if (coreField != null)
                    {
                        var linkedCore = coreField.GetValue(ui) as Component;
                        if (linkedCore == null)
                        {
                            LogDiagnostic("VIZVID INTERFACE", "Orphaned UI Handler",
                                $"UIHandler '{((Component)ui).gameObject.name}' is decoupled. It has no linked VizVid Core, meaning all local UI inputs will hit a dead end.",
                                "#ff00aa", (Component)ui);
                        }
                    }
                }
            }
        }

        private void AuditAudioLinkEcosystem()
        {
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Type audioLinkType = GetTypeSafe("AudioLink.AudioLink");
            Type reactiveType = GetTypeSafe("AudioLink.AudioReactive");
            Type vvmwCoreType = GetTypeSafe("JLChnToZ.VRC.VVMW.Core");
            Type proTvType = GetTypeSafe("ArchiTech.ProTV.TVManager");

            var alInstances = audioLinkType != null ? GetCachedObjects(audioLinkType, true) : null;
            Component alCore = (alInstances != null && alInstances.Length > 0) ? (Component)alInstances[0] : null;
            bool coreExists = alCore != null;

            if (coreExists)
            {
                if (alInstances.Length > 1)
                {
                    LogDiagnostic("AUDIOLINK: SETUP", "Multiple Cores Detected",
                        "Found more than one AudioLink core. This causes global shader keyword collisions and doubles DFT compute cost.",
                        "#ff00aa", (Component)alInstances[1]);
                }

                var sourceField = audioLinkType.GetField("audioSource", flags);
                AudioSource currentAlSource = sourceField?.GetValue(alCore) as AudioSource;
                AudioSource detectedMasterSource = null;
                string sourceSystem = "None";

                if (vvmwCoreType != null)
                {
                    var vvmw = FindObjectOfType(vvmwCoreType, true);
                    if (vvmw != null)
                    {
                        var vvmwSources = vvmwCoreType.GetField("audioSources", flags)?.GetValue(vvmw) as AudioSource[];
                        if (vvmwSources != null && vvmwSources.Length > 0) { detectedMasterSource = vvmwSources[0]; sourceSystem = "VizVid (VVMW)"; }
                    }
                }

                if (detectedMasterSource == null && proTvType != null)
                {
                    var tv = FindObjectOfType(proTvType, true) as Component;
                    if (tv != null)
                    {
                        detectedMasterSource = tv.GetComponentInChildren<AudioSource>();
                        sourceSystem = "ProTV";
                    }
                }

                if (detectedMasterSource != null && currentAlSource != detectedMasterSource)
                {
                    LogDiagnostic("AUDIOLINK: LINKS", "Desynced Audio Input",
                        $"AudioLink is listening to '{(currentAlSource != null ? currentAlSource.name : "Nothing")}', but your {sourceSystem} master audio is '{detectedMasterSource.name}'. Click Fix to pipe the audio correctly.",
                        "#00e5ff", alCore, () => {
                            Undo.RecordObject(alCore, "Link Audio Source");
                            sourceField.SetValue(alCore, detectedMasterSource);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(alCore);
                        });
                }

                var readbackField = audioLinkType.GetField("audioDataToggle", flags);
                if (readbackField != null && (bool)readbackField.GetValue(alCore))
                {
                    LogDiagnostic("AUDIOLINK: PERFORMANCE", "Quest GPU Stall (Readback Enabled)",
                        "GPU Data Readback is ENABLED. This causes a sync-point stall on Android/Quest. Disable this if you only use AudioLink for shaders to gain ~5-10 FPS on mobile.",
                        "#ffaa00", alCore);
                }
            }
            else
            {
                LogDiagnostic("AUDIOLINK: SETUP", "Core Missing",
                    "No AudioLink Core found. All sound-reactive materials and stage lighting will remain static.",
                    "#ffaa00", null);
            }

            var sceneMaterials = GetCachedObjects<Renderer>(true)
                .SelectMany(r => r.sharedMaterials)
                .Distinct()
                .Where(m => m != null);

            foreach (var mat in sceneMaterials)
            {
                if (mat.shader == null) continue;
                string sName = mat.shader.name;

                if (sName.Contains("Poiyomi") && mat.HasProperty("_AudioLinkEnable"))
                {
                    if (mat.GetFloat("_AudioLinkEnable") > 0 && !coreExists)
                    {
                        LogDiagnostic("3RD PARTY: SHADER", "Orphaned Poiyomi AudioLink",
                            $"Material '{mat.name}' is trying to use AudioLink, but no controller exists in the scene.",
                            "#ffaa00", mat);
                    }
                }

                if (sName.Contains("lilToon") && mat.HasProperty("_AudioLink"))
                {
                    if (mat.GetFloat("_AudioLink") > 0 && !coreExists)
                    {
                        LogDiagnostic("3RD PARTY: SHADER", "Orphaned lilToon AudioLink",
                            $"lilToon material '{mat.name}' is listening for a missing AudioLink Core.",
                            "#ffaa00", mat);
                    }
                }
            }

            foreach (var vrslTypeName in VrslAudioLinkTypeNames)
            {
                Type vrslType = GetTypeSafe(vrslTypeName);
                if (vrslType == null) continue;

                foreach (var fixture in GetCachedObjects(vrslType, true))
                {
                    if (!coreExists)
                    {
                        LogDiagnostic("3RD PARTY: VRSL", "VRSL Fixture Without AudioLink",
                            $"'{((Component)fixture).gameObject.name}' is an AudioLink VRSL fixture, but there is no AudioLink in this scene. It will not react to music.",
                            "#ff00aa", (Component)fixture);
                    }
                }
            }

            Type ltcgiControllerType = GetTypeSafe("pi.LTCGI.LTCGI_Controller") ?? GetTypeSafe("LTCGI.LTCGI_Controller");
            if (ltcgiControllerType != null && !coreExists)
            {
                var hasAudioLinkScreens = ltcgiControllerType.GetField("HasAudioLinkScreens", flags);
                foreach (var ltcgi in GetCachedObjects(ltcgiControllerType, true))
                {
                    if (hasAudioLinkScreens != null && Convert.ToBoolean(hasAudioLinkScreens.GetValue(ltcgi)))
                    {
                        LogDiagnostic("3RD PARTY: LTCGI", "LTCGI Screens Without AudioLink",
                            "Some LTCGI screens take their colour from AudioLink, but there is no AudioLink in this scene, so those screens will not light anything.",
                            "#ff00aa", (Component)ltcgi);
                    }
                }
            }

            if (vvmwCoreType != null && coreExists)
            {
                foreach (var vvmw in GetCachedObjects(vvmwCoreType, true))
                {
                    var alRefField = vvmwCoreType.GetField("audioLink", flags);
                    if (alRefField != null && alRefField.GetValue(vvmw) == null)
                    {
                        LogDiagnostic("VIZVID: SETUP", "AudioLink Not Linked",
                            "VizVid Core is not linked to AudioLink. VizVid cannot automatically sync track time and media states (Play/Pause) to your shaders.",
                            "#00e5ff", (Component)vvmw, () => {
                                Undo.RecordObject((Component)vvmw, "Link VVMW to AudioLink");
                                alRefField.SetValue(vvmw, alCore);
                                PrefabUtility.RecordPrefabInstancePropertyModifications((Component)vvmw);
                            });
                    }
                }
            }

            if (reactiveType != null)
            {
                foreach (var r in GetCachedObjects(reactiveType, true))
                {
                    var component = (Component)r;
                    var alField = component.GetType().GetField("audioLink", flags);
                    if (alField != null && alField.GetValue(r) == null && coreExists)
                    {
                        LogDiagnostic("AUDIOLINK: ORPHAN", "Unlinked Reactive Object",
                            $"'{component.gameObject.name}' has no core assigned. It will never move or glow.",
                            "#ff00aa", component, () => {
                                Undo.RecordObject(component, "Auto-Link Reactive Object");
                                alField.SetValue(r, alCore);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });
                    }
                }
            }
        }

        private void AuditRinvoSearchEcosystem()
        {
            var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type rinvoType = GetTypeSafe("Rinvo.YoutubeSearchManager");
            if (rinvoType == null) return;

            foreach (var searchManager in GetCachedObjects(rinvoType, true))
            {
                var component = (Component)searchManager;

                var uiControllerField = rinvoType.GetField("VideoPlayerUIController", flags);
                var urlField = rinvoType.GetField("UrlInputField", flags);
                var playerTypeField = rinvoType.GetField("videoPlayerType", flags);

                var currentUiController = uiControllerField?.GetValue(searchManager) as UdonBehaviour;
                var currentUrlInput = urlField?.GetValue(searchManager) as VRC.SDK3.Components.VRCUrlInputField;
                int currentPlayerType = playerTypeField != null ? Convert.ToInt32(playerTypeField.GetValue(searchManager)) : 0;

                if (currentUiController == null || currentUrlInput == null)
                {
                    UdonBehaviour detectedUi = null;
                    VRC.SDK3.Components.VRCUrlInputField detectedInput = null;
                    int detectedEnum = 0;
                    string detectedName = "";

                    Component protvInputHost = FindProTvUrlInputHost();
                    if (protvInputHost != null)
                    {
                        detectedUi = protvInputHost as UdonBehaviour;
                        detectedInput = protvInputHost.GetComponentInChildren<VRC.SDK3.Components.VRCUrlInputField>(true);
                        detectedEnum = 2;
                        detectedName = "ProTV 3";
                    }

                    if (detectedUi == null)
                    {
                        Type iwaControllerType = GetTypeSafe("HoshinoLabs.IwaSync3.Udon.VideoController");
                        if (iwaControllerType != null)
                        {
                            var iwaController = FindObjectOfType(iwaControllerType);
                            if (iwaController != null)
                            {
                                detectedUi = iwaController as UdonBehaviour;
                                detectedInput = ((Component)iwaController).GetComponentInChildren<VRC.SDK3.Components.VRCUrlInputField>(true);
                                detectedEnum = 3;
                                detectedName = "IwaSync3";
                            }
                        }
                    }

                    if (detectedUi == null)
                    {
                        Type txlProxyType = GetTypeSafe("Texel.InputProxy") ?? GetTypeSafe("Texel.Video.UI.InputProxy");
                        if (txlProxyType != null)
                        {
                            var txlProxy = FindObjectOfType(txlProxyType);
                            if (txlProxy != null)
                            {
                                detectedUi = txlProxy as UdonBehaviour;
                                SerializedObject so = new SerializedObject(txlProxy);
                                SerializedProperty urlProp = so.FindProperty("urlInputField");
                                if (urlProp != null && urlProp.objectReferenceValue != null)
                                {
                                    detectedInput = urlProp.objectReferenceValue as VRC.SDK3.Components.VRCUrlInputField;
                                }
                                detectedEnum = 6;
                                detectedName = "TXL Input Proxy";
                            }
                        }
                    }

                    if (detectedUi == null)
                    {
                        Type usharpType = GetTypeSafe("UdonSharpVideo.USharpVideoPlayer");
                        if (usharpType != null)
                        {
                            var usharpPlayer = FindObjectOfType(usharpType);
                            if (usharpPlayer != null)
                            {
                                detectedUi = usharpPlayer as UdonBehaviour;
                                detectedInput = ((Component)usharpPlayer).GetComponentInChildren<VRC.SDK3.Components.VRCUrlInputField>(true);
                                if (detectedInput == null && ((Component)usharpPlayer).transform.parent != null)
                                {
                                     detectedInput = ((Component)usharpPlayer).transform.parent.GetComponentInChildren<VRC.SDK3.Components.VRCUrlInputField>(true);
                                }
                                detectedEnum = 0;
                                detectedName = "USharpVideo";
                            }
                        }
                    }

                    if (detectedUi != null && detectedInput != null)
                    {
                        LogDiagnostic("YOUTUBE SEARCH ECOSYSTEM", "Missing Video Player Link",
                            $"'{component.gameObject.name}' is missing references to a Video Player. Auto-detected {detectedName} in the scene. Ready to link and configure UI components.",
                            "#00e5ff", component, () => {
                                Undo.RecordObject(component, "Auto-Link YouTube Search");
                                uiControllerField?.SetValue(searchManager, detectedUi);
                                urlField?.SetValue(searchManager, detectedInput);
                                playerTypeField?.SetValue(searchManager, detectedEnum);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });

                        currentUiController = detectedUi;
                        currentUrlInput = detectedInput;
                        currentPlayerType = detectedEnum;
                    }
                    else
                    {
                        LogDiagnostic("YOUTUBE SEARCH ECOSYSTEM", "Orphaned Search Manager",
                            $"'{component.gameObject.name}' is missing Video Player UI references and no compatible video player could be automatically detected in the scene. Manual setup required.",
                            "#ff00aa", component);
                    }
                }

                if (currentUiController != null)
                {
                    string uiName = GetUdonTypeNameSafe(currentUiController);
                    int expectedEnum = currentPlayerType;
                    string expectedName = "";

                    Type protvTvType = GetTypeSafe("ArchiTech.ProTV.TVManager");
                    if (protvTvType != null && currentUiController.GetComponent(protvTvType) != null)
                    {
                        expectedEnum = 2; expectedName = "ProTV 3";
                        {
                            var actualInput = FindProTvUrlInputHost();
                            if (actualInput != null)
                            {
                                LogDiagnostic("PROTV + RINVO ECOSYSTEM", "Invalid ProTV UI Target",
                                    $"'{component.gameObject.name}' points at the TVManager instead of the panel that holds the URL box. Rinvo sends its event to that panel, so search results never reach the TV.",
                                    "#ff00aa", component, () => {
                                        Undo.RecordObject(component, "Fix ProTV Target");
                                        uiControllerField?.SetValue(searchManager, actualInput as UdonBehaviour);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                    });

                                currentUiController = actualInput as UdonBehaviour;
                                uiName = GetUdonTypeNameSafe(currentUiController);
                            }
                        }
                    }

                    Type iwaCoreType = GetTypeSafe("HoshinoLabs.IwaSync3.IwaSync3");
                    Type iwaControllerType = GetTypeSafe("HoshinoLabs.IwaSync3.Udon.VideoController");
                    if (iwaCoreType != null && currentUiController.GetComponent(iwaCoreType) != null)
                    {
                        expectedEnum = 3; expectedName = "IwaSync3";
                        if (iwaControllerType != null)
                        {
                            var actualController = currentUiController.GetComponentInChildren(iwaControllerType) ?? FindObjectOfType(iwaControllerType);
                            if (actualController != null)
                            {
                                LogDiagnostic("IWASYNC3 + RINVO ECOSYSTEM", "Invalid IwaSync3 UI Target",
                                    $"'{component.gameObject.name}' is pointing directly to the core IwaSync3 manager instead of its UI VideoController. Rinvo's custom events ('OnURLChanged') only exist on the UI component.",
                                    "#ff00aa", component, () => {
                                        Undo.RecordObject(component, "Fix IwaSync Target");
                                        uiControllerField?.SetValue(searchManager, actualController as UdonBehaviour);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                    });

                                currentUiController = actualController as UdonBehaviour;
                                uiName = GetUdonTypeNameSafe(currentUiController);
                            }
                        }
                    }

                    Type txlPlayerType = GetTypeSafe("Texel.TXLVideoPlayer") ?? GetTypeSafe("Texel.SyncPlayer");
                    Type txlProxyType = GetTypeSafe("Texel.InputProxy") ?? GetTypeSafe("Texel.Video.UI.InputProxy");
                    if (txlPlayerType != null && currentUiController.GetComponent(txlPlayerType) != null)
                    {
                        expectedEnum = 6; expectedName = "TXL Input Proxy (Other)";
                        if (txlProxyType != null)
                        {
                            var actualInput = currentUiController.GetComponentInChildren(txlProxyType) ?? FindObjectOfType(txlProxyType);
                            if (actualInput != null)
                            {
                                LogDiagnostic("TXL + RINVO ECOSYSTEM", "Invalid TXL UI Target",
                                    $"'{component.gameObject.name}' is pointing directly to the Core TXL Video Player instead of the InputProxy. Rinvo must be linked to the InputProxy component for events and queues to work.",
                                    "#ff00aa", component, () => {
                                        Undo.RecordObject(component, "Fix TXL Target");
                                        uiControllerField?.SetValue(searchManager, actualInput as UdonBehaviour);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                    });

                                currentUiController = actualInput as UdonBehaviour;
                                uiName = GetUdonTypeNameSafe(currentUiController);
                            }
                        }
                    }

                    if (uiName.Contains("UrlInput") && currentPlayerType != 2) { expectedEnum = 2; expectedName = "ProTV 3"; }
                    else if ((uiName.Contains("VideoController") || uiName.Contains("IwaSync3")) && currentPlayerType != 3) { expectedEnum = 3; expectedName = "IwaSync3"; }
                    else if (uiName.Contains("USharpVideo") && currentPlayerType != 0) { expectedEnum = 0; expectedName = "USharpVideo"; }
                    else if ((uiName.IndexOf("InputProxy", StringComparison.OrdinalIgnoreCase) >= 0 || uiName.IndexOf("Texel", StringComparison.OrdinalIgnoreCase) >= 0 || uiName.IndexOf("TXL", StringComparison.OrdinalIgnoreCase) >= 0) && currentPlayerType != 6) { expectedEnum = 6; expectedName = "TXL Input Proxy (Other)"; }

                    if (expectedEnum != currentPlayerType && !string.IsNullOrEmpty(expectedName))
                    {
                        LogDiagnostic("YOUTUBE SEARCH ECOSYSTEM", "Mismatched Player Target Enum",
                            $"'{component.gameObject.name}' is linked to {expectedName}, but its VideoPlayerType enum is incorrectly targeting Enum ID {currentPlayerType}. This will cause Rinvo to send the wrong playback events.",
                            "#ffaa00", component, () => {
                                Undo.RecordObject(component, "Fix Search Player Target Enum");
                                playerTypeField?.SetValue(searchManager, expectedEnum);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });
                    }

                    if (uiName.IndexOf("InputProxy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uiName.IndexOf("Texel", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        uiName.IndexOf("TXL", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Component proxyComp = null;

                        foreach (var comp in currentUiController.GetComponents<UdonSharpBehaviour>())
                        {
                            if (comp != null && comp.GetType().Name.Contains("InputProxy"))
                            {
                                proxyComp = comp;
                                break;
                            }
                        }

                        if (proxyComp != null)
                        {
                            SerializedObject proxySO = new SerializedObject(proxyComp);
                            SerializedProperty alwaysQueueProp = proxySO.FindProperty("alwaysUseQueue");

                            var usingQueueField = rinvoType.GetField("UsingQueue", flags);
                            var usingOnlyQueueField = rinvoType.GetField("UsingOnlyQueue", flags);

                            bool alwaysQ = alwaysQueueProp != null && alwaysQueueProp.boolValue;
                            bool usingQ = usingQueueField != null && Convert.ToBoolean(usingQueueField.GetValue(searchManager));
                            bool onlyQ = usingOnlyQueueField != null && Convert.ToBoolean(usingOnlyQueueField.GetValue(searchManager));

                            if (alwaysQ && usingQ && !onlyQ)
                            {
                                LogDiagnostic("TXL + RINVO ECOSYSTEM", "Play Button Hijacked (Queue Mismatch)",
                                    $"Rinvo Search displays BOTH Play and Queue buttons, but the TXL Input Proxy '{proxyComp.gameObject.name}' has 'Always Use Queue' enabled. The Play button will secretly act as a Queue button. Click fix to align Rinvo to TXL by enabling 'Only Queue'.",
                                    "#ffaa00", component, () => {
                                        Undo.RecordObject(component, "Align Rinvo to TXL Queue Mode");
                                        if (usingOnlyQueueField != null) usingOnlyQueueField.SetValue(searchManager, true);
                                        PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                    });
                            }
                        }
                    }

                    if (expectedEnum == 0 || uiName.Contains("USharpVideo"))
                    {
                        var swapAvproField = rinvoType.GetField("swapToAvproForLivestreams", flags);
                        if (swapAvproField != null && !Convert.ToBoolean(swapAvproField.GetValue(searchManager)))
                        {
                            LogDiagnostic("USHARPVIDEO + RINVO ECOSYSTEM", "Live Stream Auto-Swap Disabled",
                                $"'{component.gameObject.name}' is linked to USharpVideo but 'Swap To Avpro For Livestreams' is disabled. The Unity Base VideoPlayer cannot parse YouTube Live Streams, causing silent sync failures for all users when a stream is clicked.",
                                "#ffaa00", component, () => {
                                    Undo.RecordObject(component, "Enable Livestream Auto-Swap");
                                    swapAvproField.SetValue(searchManager, true);
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                });
                        }
                    }
                }

                var usingQueueFieldCheck = rinvoType.GetField("UsingQueue", flags);
                if (usingQueueFieldCheck != null && Convert.ToBoolean(usingQueueFieldCheck.GetValue(searchManager)))
                {
                    var queueUiField = rinvoType.GetField("QueueUIController", flags);
                    var queueUrlField = rinvoType.GetField("UrlInputFieldQueue", flags);

                    if ((queueUiField?.GetValue(searchManager) as UdonBehaviour) == null || (queueUrlField?.GetValue(searchManager) as VRC.SDK3.Components.VRCUrlInputField) == null)
                    {
                        Type protvQueueType = GetTypeSafe("ArchiTech.ProTV.Queue");
                        if (protvQueueType != null)
                        {
                            var protvQueue = FindObjectOfType(protvQueueType);
                            if (protvQueue != null)
                            {
                                var queueInput = ((Component)protvQueue).GetComponentInChildren<VRC.SDK3.Components.VRCUrlInputField>(true);
                                if (queueInput != null)
                                {
                                    LogDiagnostic("YOUTUBE SEARCH ECOSYSTEM", "Missing Queue Link",
                                        $"'{component.gameObject.name}' has UsingQueue enabled but no targets. Auto-detected ProTV Queue in the scene. Ready to link.",
                                        "#00e5ff", component, () => {
                                            Undo.RecordObject(component, "Auto-Link Search Queue");
                                            queueUiField?.SetValue(searchManager, protvQueue as UdonBehaviour);
                                            queueUrlField?.SetValue(searchManager, queueInput);
                                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                                        });
                                }
                            }
                        }
                    }
                }

                var poolSizeFieldCheck = rinvoType.GetField("poolSize", flags);
                if (poolSizeFieldCheck != null)
                {
                    int poolSize = Convert.ToInt32(poolSizeFieldCheck.GetValue(searchManager));
                    if (poolSize < 100)
                    {
                        LogDiagnostic("YOUTUBE SEARCH ECOSYSTEM", "Critically Low API Pool Size",
                            $"'{component.gameObject.name}' has a pool size of {poolSize}. The creator recommends a minimum of 100 to avoid severe Udon API rate limits/errors.",
                            "#ffaa00", component, () => {
                                Undo.RecordObject(component, "Normalize Pool Size");
                                poolSizeFieldCheck.SetValue(searchManager, 100);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });
                    }
                    else if (poolSize > 100000)
                    {
                        LogDiagnostic("YOUTUBE SEARCH ECOSYSTEM", "Massive API Pool Size",
                            $"'{component.gameObject.name}' has a pool size of {poolSize}. This exceeds the maximum safe limit (100,000) and will permanently bloat network serialization.",
                            "#ff00aa", component, () => {
                                Undo.RecordObject(component, "Normalize Pool Size");
                                poolSizeFieldCheck.SetValue(searchManager, 100000);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                            });
                    }
                }
            }
        }

        private object GetFieldValue(Type type, object instance, string fieldName)
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var field = type.GetField(fieldName, flags);
            return field?.GetValue(instance);
        }

        private void AuditTxlPlayerAudio()
        {
            Type managerType = GetTypeSafe("Texel.AudioOverrideManager");
            Type zoneType = GetTypeSafe("Texel.AudioOverrideZone");

            if (managerType != null)
            {
                var managers = GetCachedObjects(managerType, true);

                if (managers.Length > 1)
                {
                    LogDiagnostic("TXL PLAYER AUDIO", "More Than One Audio Manager",
                        $"Found {managers.Length} Audio Override Managers. Keep one, or they will fight over each player's voice settings.",
                        "#ff00aa", (Component)managers[1]);
                }

                foreach (var manager in managers)
                {
                    var comp = (Component)manager;

                    if (GetFieldValue(managerType, manager, "defaultZone") == null)
                    {
                        LogDiagnostic("TXL PLAYER AUDIO", "No Default Audio Zone",
                            $"'{comp.gameObject.name}' has no default zone, so players outside every zone keep VRChat's default voice range.",
                            "#ffaa00", comp);
                    }

                    var zones = GetFieldValue(managerType, manager, "overrideZones") as Array;
                    if (zones != null)
                    {
                        int empty = 0;
                        foreach (var z in zones) if (z == null) empty++;

                        if (empty > 0)
                        {
                            LogDiagnostic("TXL PLAYER AUDIO", "Empty Zone Slot",
                                $"'{comp.gameObject.name}' lists {empty} empty zone slots. Remove them so the zones you set up are the ones that run.",
                                "#ffaa00", comp);
                        }
                    }
                }
            }

            if (zoneType != null)
            {
                foreach (var zone in GetCachedObjects(zoneType, true))
                {
                    var comp = (Component)zone;

                    bool hasZone = GetFieldValue(zoneType, zone, "zone") != null
                                   || GetFieldValue(zoneType, zone, "trackedZone") != null;

                    if (!hasZone)
                    {
                        LogDiagnostic("TXL PLAYER AUDIO", "Audio Zone Has No Trigger",
                            $"'{comp.gameObject.name}' has no Zone Trigger assigned, so nothing can ever enter it and its voice settings never apply.",
                            "#ff00aa", comp);
                    }

                    if (GetFieldValue(zoneType, zone, "localZoneSettings") == null
                        && GetFieldValue(zoneType, zone, "defaultSettings") == null)
                    {
                        LogDiagnostic("TXL PLAYER AUDIO", "Audio Zone Has No Settings",
                            $"'{comp.gameObject.name}' has neither local nor default voice settings assigned, so entering it changes nothing.",
                            "#ffaa00", comp);
                    }
                }
            }
        }

        private void AuditTxlPortal()
        {
            Type portalType = GetTypeSafe("Texel.PortalManager");
            if (portalType == null) return;

            foreach (var portal in GetCachedObjects(portalType, true))
            {
                var comp = (Component)portal;

                if (GetFieldValue(portalType, portal, "station") == null)
                {
                    LogDiagnostic("TXL PORTAL", "Portal Has No Station",
                        $"'{comp.gameObject.name}' has no VRC Station assigned. The portal cannot seat anyone without one.",
                        "#ff00aa", comp);
                }

                if (GetFieldValue(portalType, portal, "botZone") == null)
                {
                    LogDiagnostic("TXL PORTAL", "Portal Has No Zone Trigger",
                        $"'{comp.gameObject.name}' has no zone trigger assigned, so it will not detect anyone arriving.",
                        "#ffaa00", comp);
                }
            }
        }

        private void AuditTxlMisc()
        {
            Type chairType = GetTypeSafe("Texel.BasicChair");
            if (chairType != null)
            {
                foreach (var chair in GetCachedObjects(chairType, true))
                {
                    var comp = (Component)chair;
                    var station = comp.GetComponentInChildren<VRC.SDK3.Components.VRCStation>(true);

                    if (station == null)
                    {
                        LogDiagnostic("TXL MISC", "Chair Has No Station",
                            $"'{comp.gameObject.name}' is a chair with no VRC Station on it or under it. Nobody will be able to sit down.",
                            "#ff00aa", comp);
                    }
                }
            }

            Type swapperType = GetTypeSafe("Texel.MaterialSwapper");
            if (swapperType != null)
            {
                foreach (var swapper in GetCachedObjects(swapperType, true))
                {
                    var comp = (Component)swapper;
                    var meshes = GetFieldValue(swapperType, swapper, "meshList") as Array;
                    var materials = GetFieldValue(swapperType, swapper, "materialList") as Array;

                    if (meshes == null || meshes.Length == 0)
                    {
                        LogDiagnostic("TXL MISC", "Material Swapper Has No Meshes",
                            $"'{comp.gameObject.name}' swaps materials but has no meshes listed, so it does nothing.",
                            "#ffaa00", comp);
                    }
                    else if (materials == null || materials.Length == 0)
                    {
                        LogDiagnostic("TXL MISC", "Material Swapper Has No Materials",
                            $"'{comp.gameObject.name}' lists {meshes.Length} meshes but no materials to swap in.",
                            "#ffaa00", comp);
                    }
                }
            }
        }

        private void AuditPostProcessing()
        {
            Type layerType = GetTypeSafe("UnityEngine.Rendering.PostProcessing.PostProcessLayer");
            Type volumeType = GetTypeSafe("UnityEngine.Rendering.PostProcessing.PostProcessVolume");

            if (layerType == null || volumeType == null) return;

            var volumes = GetCachedObjects(volumeType, true);
            if (volumes.Length == 0) return;

            Camera referenceCamera = null;
            VRCSceneDescriptor descriptor = null;

            foreach (var d in GetCachedObjects<VRCSceneDescriptor>(true))
            {
                descriptor = d;
                referenceCamera = d.ReferenceCamera != null ? d.ReferenceCamera.GetComponent<Camera>() : null;
                break;
            }

            if (descriptor != null && referenceCamera == null)
            {
                LogDiagnostic("POST PROCESSING", "No Reference Camera",
                    "This scene has post processing volumes, but the Scene Descriptor has no Reference Camera. VRChat will not show any post processing until you set one.",
                    "#ff00aa", descriptor);
            }

            object activeLayer = null;
            if (referenceCamera != null)
            {
                activeLayer = referenceCamera.GetComponent(layerType);

                if (activeLayer == null)
                {
                    LogDiagnostic("POST PROCESSING", "Reference Camera Has No Post Process Layer",
                        $"'{referenceCamera.name}' is the Reference Camera but has no Post Process Layer, so none of your volumes will render.",
                        "#ff00aa", referenceCamera);
                }
            }

            int volumeMask = 0;
            bool haveMask = false;

            if (activeLayer != null)
            {
                var maskValue = GetFieldValue(layerType, activeLayer, "volumeLayer");
                if (maskValue is LayerMask mask)
                {
                    volumeMask = mask.value;
                    haveMask = true;
                }

                if (haveMask && volumeMask == 0)
                {
                    LogDiagnostic("POST PROCESSING", "Volume Layer Set To Nothing",
                        $"The Post Process Layer on '{referenceCamera.name}' is not watching any layer, so it will never pick up a volume. Set it to the layer your volumes sit on.",
                        "#ff00aa", referenceCamera);
                }

                var aaValue = GetFieldValue(layerType, activeLayer, "antialiasingMode");
                if (aaValue != null && aaValue.ToString() == "TemporalAntialiasing")
                {
                    LogDiagnostic("POST PROCESSING", "Temporal Anti-Aliasing Not Supported",
                        $"The Post Process Layer on '{referenceCamera.name}' uses Temporal Anti-Aliasing. VRChat does not support it and will reject the upload. Pick FXAA or SMAA instead.",
                        "#ff00aa", referenceCamera);
                }

                bool triggerMissing = GetFieldValue(layerType, activeLayer, "volumeTrigger") == null;
                if (triggerMissing)
                {
                    int localVolumes = 0;
                    foreach (var v in volumes)
                    {
                        var isGlobal = GetFieldValue(volumeType, v, "isGlobal");
                        if (isGlobal is bool g && !g) localVolumes++;
                    }

                    if (localVolumes > 0)
                    {
                        LogDiagnostic("POST PROCESSING", "No Volume Trigger",
                            $"The Post Process Layer on '{referenceCamera.name}' has no Trigger set. Global volumes still work, but the {localVolumes} volumes with a blend area will never activate. Set Trigger to the camera itself.",
                            "#ffaa00", referenceCamera, () => {
                                Undo.RecordObject((Component)activeLayer, "Set Volume Trigger");
                                layerType.GetField("volumeTrigger").SetValue(activeLayer, referenceCamera.transform);
                                PrefabUtility.RecordPrefabInstancePropertyModifications((Component)activeLayer);
                            });
                    }
                }
            }

            foreach (var v in volumes)
            {
                var comp = (Component)v;

                if (GetFieldValue(volumeType, v, "sharedProfile") == null)
                {
                    LogDiagnostic("POST PROCESSING", "Volume Has No Profile",
                        $"'{comp.gameObject.name}' is a post processing volume with no profile assigned, so it changes nothing.",
                        "#ffaa00", comp);
                    continue;
                }

                if (haveMask && volumeMask != 0 && (volumeMask & (1 << comp.gameObject.layer)) == 0)
                {
                    LogDiagnostic("POST PROCESSING", "Volume On An Ignored Layer",
                        $"'{comp.gameObject.name}' sits on layer '{LayerMask.LayerToName(comp.gameObject.layer)}', which the Post Process Layer is not watching. This volume is skipped.",
                        "#ff00aa", comp);
                }
            }
        }

        private void AuditLightmapAndGI()
        {
            bool sceneIsBaked = LightmapSettings.lightmaps != null && LightmapSettings.lightmaps.Length > 0;
            bool hasBakedProbes = LightmapSettings.lightProbes != null && LightmapSettings.lightProbes.count > 0;
            bool hasProbeGroup = GetCachedObjects<LightProbeGroup>(true).Length > 0;
            bool hasLightVolumes = GetTypeSafe("VRCLightVolumes.LightVolumeManager") != null
                                   && GetCachedObjects(GetTypeSafe("VRCLightVolumes.LightVolumeManager"), true).Length > 0;

            int unlitDynamics = 0;
            Renderer firstUnlit = null;

            foreach (var renderer in GetCachedObjects<Renderer>(true))
            {
                if (renderer == null) continue;
                if (renderer is ParticleSystemRenderer) continue;

                bool contributesGI = GameObjectUtility.AreStaticEditorFlagsSet(renderer.gameObject, StaticEditorFlags.ContributeGI);

                if (contributesGI)
                {
                    var rb = renderer.GetComponentInParent<Rigidbody>();
                    if (rb != null && !rb.isKinematic)
                    {
                        LogDiagnostic("LIGHTING & GI", "Baked Lighting On A Moving Object",
                            $"'{renderer.gameObject.name}' is set to Contribute GI but sits under a physics Rigidbody. Its baked lighting stays where it was baked, so the object will look wrong once it moves. Untick Contribute GI and light it with Light Probes or Light Volumes.",
                            "#ff00aa", renderer, () => {
                                Undo.RecordObject(renderer.gameObject, "Stop Contributing GI");
                                var current = GameObjectUtility.GetStaticEditorFlags(renderer.gameObject);
                                GameObjectUtility.SetStaticEditorFlags(renderer.gameObject, current & ~StaticEditorFlags.ContributeGI);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer.gameObject);
                            });
                    }
                    continue;
                }

                if (!sceneIsBaked) continue;
                if (hasLightVolumes) continue;
                if (renderer.lightProbeUsage != UnityEngine.Rendering.LightProbeUsage.Off) continue;

                unlitDynamics++;
                if (firstUnlit == null) firstUnlit = renderer;
            }

            if (unlitDynamics > 0 && firstUnlit != null)
            {
                LogDiagnostic("LIGHTING & GI", "Moving Objects Have No Lighting",
                    $"{unlitDynamics} objects are not marked Contribute GI and have Light Probes turned off, so baked lighting never reaches them and they render flat. Set Light Probes to Blend Probes, or add Light Volumes.",
                    "#ffaa00", firstUnlit, () => {
                        foreach (var renderer in GetCachedObjects<Renderer>(true))
                        {
                            if (renderer == null || renderer is ParticleSystemRenderer) continue;
                            if (GameObjectUtility.AreStaticEditorFlagsSet(renderer.gameObject, StaticEditorFlags.ContributeGI)) continue;
                            if (renderer.lightProbeUsage != UnityEngine.Rendering.LightProbeUsage.Off) continue;

                            Undo.RecordObject(renderer, "Turn On Light Probes");
                            renderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                        }
                    });
            }

            if (unlitDynamics > 0 && !hasProbeGroup && !hasLightVolumes && sceneIsBaked)
            {
                LogDiagnostic("LIGHTING & GI", "No Light Probes In Scene",
                    "This scene has baked lighting but no Light Probe Group and no Light Volumes. Anything that moves, including players and pickups, will have no lighting to read.",
                    "#ff00aa", null);
            }

            if (sceneIsBaked && hasProbeGroup && !hasBakedProbes && !hasLightVolumes)
            {
                LogDiagnostic("LIGHTING & GI", "Light Probes Not Baked",
                    "There is a Light Probe Group in this scene, but no probe data has been baked. Bake your lighting so moving objects pick it up.",
                    "#ffaa00", null);
            }

            VixenEmissionBakeCheck.ReadSceneGI(out bool sceneBakedGI, out bool sceneRealtimeGI);
            if (sceneBakedGI)
            {
                foreach (var finding in VixenEmissionBakeCheck.Find(GetCachedObjects<Renderer>(true), sceneRealtimeGI))
                {
                    Material glowing = finding.Material;
                    string why = finding.Reason == VixenEmissionBakeCheck.Reason.Realtime
                        ? "its Global Illumination is Realtime and this scene has Realtime Global Illumination off"
                        : "its Global Illumination is None";
                    LogDiagnostic("LIGHTING & GI", "Glow Left Out Of The Bake",
                        $"'{glowing.name}' glows on {finding.RendererCount} object(s) set to Contribute GI, but {why}, so the glow never reaches your baked lighting. Set its Global Illumination to Baked, then bake again.",
                        "#ffaa00", glowing, () => VixenEmissionBakeCheck.SetBaked(glowing));
                }
            }
        }

        private void AuditParticleVolumesEcosystem()
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

            Type managerType = GetTypeSafe("GPUParticleVolumes.ParticleVolumeManager");
            if (managerType == null) return;

            var rendererField = managerType.GetField("MeshRenderer", flags);
            var includersField = managerType.GetField("ParticleVolumesIncluders", flags);
            var excludersField = managerType.GetField("ParticleVolumesExcluders", flags);
            var autoUpdateField = managerType.GetField("AutoUpdateVolumes", flags);

            foreach (var manager in GetCachedObjects(managerType, true))
            {
                var comp = (Component)manager;

                if (rendererField != null && rendererField.GetValue(manager) as MeshRenderer == null)
                {
                    LogDiagnostic("GPU PARTICLE VOLUMES", "No Mesh Assigned",
                        $"'{comp.gameObject.name}' has no Mesh Renderer assigned, so it will not draw any grass or particles.",
                        "#ff00aa", comp);
                }

                if (autoUpdateField != null && Convert.ToBoolean(autoUpdateField.GetValue(manager)))
                {
                    LogDiagnostic("GPU PARTICLE VOLUMES", "Volumes Update Every Frame",
                        $"'{comp.gameObject.name}' recalculates its volumes every frame. Turn this off unless the volumes actually move at runtime.",
                        "#ffaa00", comp, () => {
                            Undo.RecordObject(comp, "Stop Per Frame Volume Updates");
                            autoUpdateField.SetValue(manager, false);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(comp);
                        });
                }

                CheckParticleVolumeList(comp, includersField, manager, "include");
                CheckParticleVolumeList(comp, excludersField, manager, "exclude");
            }
        }

        private void CheckParticleVolumeList(Component comp, System.Reflection.FieldInfo field, object manager, string role)
        {
            if (field == null) return;

            var list = field.GetValue(manager) as Transform[];
            if (list == null) return;

            int empty = 0;
            foreach (var t in list)
            {
                if (t == null) empty++;
            }

            if (empty > 0)
            {
                LogDiagnostic("GPU PARTICLE VOLUMES", "Empty Volume Slot",
                    $"'{comp.gameObject.name}' has {empty} empty {role} slots. Remove them so the grass area matches what you set up.",
                    "#ffaa00", comp);
            }
        }

        private void AuditLightVolumes3(System.Reflection.BindingFlags flags)
        {
            Type managerType = GetTypeSafe("VRCLightVolumes.LightVolumeManager");
            Type volumeType = GetTypeSafe("VRCLightVolumes.LightVolumeInstance");
            Type pointType = GetTypeSafe("VRCLightVolumes.PointLightVolumeInstance");
            bool lv3 = managerType != null && managerType.GetField("FroxelDensity", flags) != null;

            foreach (string legacyName in new[] { "VRCLightVolumes.LightVolumeSetup", "VRCLightVolumes.LightVolume", "VRCLightVolumes.PointLightVolume" })
            {
                Type legacy = GetTypeSafe(legacyName);
                if (legacy == null) continue;
                var found = GetCachedObjects(legacy, true);
                if (found.Length == 0) continue;
                LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", lv3 ? "Light Volumes 2 Setup Not Moved Across" : "Light Volumes 2",
                    lv3
                        ? $"{found.Length} {legacy.Name} component(s) from Light Volumes 2 are still in the scene. Light Volumes 3 moves them to its own components when the scene opens, so reopen the scene, and check the Console if they stay."
                        : $"This scene uses Light Volumes 2 ({legacy.Name}). Update VRC Light Volumes to 3 for clustered point lights, shadows and more. It moves your setup across when the scene opens.",
                    "#ffaa00", (Component)found[0]);
            }

            if (managerType == null) return;

            var managers = GetCachedObjects(managerType, true);
            if (managers.Length > 1)
            {
                LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", "Multiple Managers Detected",
                    $"Found {managers.Length} Light Volume Managers. A scene uses one, and the others fight it over the same shader data. Remove the extras.",
                    "#ff00aa", (Component)managers[1]);
            }

            if (!lv3 || managers.Length == 0) return;

            var manager = (Component)managers[0];
            var volumes = volumeType != null ? GetCachedObjects(volumeType, true) : new UnityEngine.Object[0];
            var points = pointType != null ? GetCachedObjects(pointType, true) : new UnityEngine.Object[0];

            var dynamicVolumeField = volumeType?.GetField("IsDynamic", flags);
            var dynamicPointField = pointType?.GetField("IsDynamic", flags);
            var lightTypeField = pointType?.GetField("LightType", flags);
            var autoShadowField = pointType?.GetField("AutoUpdateShadowMap", flags);
            var autoTextureField = pointType?.GetField("AutoUpdateCustomTexture", flags);

            int activeVolumes = 0, dynamicVolumes = 0, activePoints = 0, autoSources = 0;
            foreach (var v in volumes)
            {
                var c = (Component)v;
                if (!c.gameObject.activeInHierarchy) continue;
                activeVolumes++;
                if (dynamicVolumeField != null && Convert.ToBoolean(dynamicVolumeField.GetValue(v))) dynamicVolumes++;
            }

            foreach (var p in points)
            {
                var c = (Component)p;
                if (!c.gameObject.activeInHierarchy) continue;
                activePoints++;
                bool autoShadow = autoShadowField != null && Convert.ToBoolean(autoShadowField.GetValue(p));
                bool autoTexture = autoTextureField != null && Convert.ToBoolean(autoTextureField.GetValue(p));
                if (autoShadow || autoTexture) autoSources++;

                if (lightTypeField != null && Convert.ToInt32(lightTypeField.GetValue(p)) == 2)
                {
                    LogDiagnostic("LIGHT VOLUMES COMPUTE", "Area Light Detected",
                        $"'{c.gameObject.name}' is an Area light, the most expensive Point Light Volume shape. Unless it is a moving panel, bake it into a Light Volume instead.",
                        "#ffaa00", c);
                }

                bool isDynamic = dynamicPointField != null && Convert.ToBoolean(dynamicPointField.GetValue(p));
                if (autoShadow && !isDynamic)
                {
                    LogDiagnostic("LIGHT VOLUMES COMPUTE", "Shadow Redrawn For A Still Light",
                        $"'{c.gameObject.name}' updates its shadow automatically but is not marked Dynamic. A light that does not move only needs its shadow drawn once.",
                        "#ffaa00", c, () => SetUdonField(c, autoShadowField, false, "Stop Automatic Shadow Updates"));
                }
            }

            if (activeVolumes > 32)
            {
                LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", "Too Many Light Volumes",
                    $"{activeVolumes} Light Volumes are active. Light Volumes 3 uses the 32 that weigh the most and leaves the rest out, so some areas will light wrongly. Merge small volumes, or switch off the ones far from each other.",
                    "#ff00aa", manager);
            }

            if (activePoints > 128)
            {
                LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", "Too Many Point Light Volumes",
                    $"{activePoints} Point Light Volumes are active. Light Volumes 3 uses the first 128 and leaves the rest dark. Switch off the ones a player cannot see.",
                    "#ff00aa", manager);
            }

            var atlasField = managerType.GetField("LightVolumeAtlas", flags);
            if (activeVolumes > 0 && atlasField != null && atlasField.GetValue(manager) == null)
            {
                LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", "Light Volumes Not Baked",
                    $"The scene has {activeVolumes} Light Volume(s), but '{manager.gameObject.name}' has no baked atlas, so they light nothing. Bake the lighting.",
                    "#ff00aa", manager);
            }

            var cutoffField = managerType.GetField("LightsBrightnessCutoff", flags);
            if (cutoffField != null && activePoints > 0)
            {
                float cutoff = Convert.ToSingle(cutoffField.GetValue(manager));
                if (cutoff < 0.15f)
                {
                    LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", "Point Light Ranges Very Wide",
                        $"Brightness Cutoff on '{manager.gameObject.name}' is {cutoff}. A Point Light Volume reaches until its light falls below this, so a low value makes every light reach much further and more of them overlap on each pixel. 0.35 is the default.",
                        "#ffaa00", manager, () => SetUdonField(manager, cutoffField, 0.35f, "Restore Brightness Cutoff"));
                }
            }

            var clusteringField = managerType.GetField("Clustering", flags);
            var clusterMinField = managerType.GetField("ClusteringMinLights", flags);
            if (clusteringField != null && !Convert.ToBoolean(clusteringField.GetValue(manager)))
            {
                int min = clusterMinField != null ? Convert.ToInt32(clusterMinField.GetValue(manager)) : 8;
                if (activePoints >= min)
                {
                    LogDiagnostic("LIGHT VOLUMES COMPUTE", "Clustering Off",
                        $"'{manager.gameObject.name}' has Clustering off with {activePoints} Point Light Volumes, so every pixel checks every light. Clustering sorts the lights into a grid so each pixel checks only the ones near it.",
                        "#ffaa00", manager, () => SetUdonField(manager, clusteringField, true, "Turn On Light Clustering"));
                }
            }

            var autoVolumesField = managerType.GetField("AutoUpdateVolumes", flags);
            if (autoVolumesField != null && Convert.ToBoolean(autoVolumesField.GetValue(manager)) && activeVolumes > 0 && dynamicVolumes == 0)
            {
                LogDiagnostic("LIGHT VOLUMES COMPUTE", "Volume Tracking With Nothing To Track",
                    $"'{manager.gameObject.name}' follows moving volumes, but no Light Volume is marked Dynamic. Turn Auto Update Volumes off unless a script moves a volume in game.",
                    "#00e5ff", manager, () => SetUdonField(manager, autoVolumesField, false, "Stop Volume Tracking"));
            }

            var autoTexturesField = managerType.GetField("AutoUpdateTextures", flags);
            if (autoTexturesField != null && Convert.ToBoolean(autoTexturesField.GetValue(manager)) && activePoints > 0 && autoSources == 0)
            {
                LogDiagnostic("LIGHT VOLUMES COMPUTE", "Texture Refresh With Nothing To Refresh",
                    $"'{manager.gameObject.name}' refreshes cookies and shadows marked for automatic updates, but no Point Light Volume asks for that. Turn Auto Update Textures off.",
                    "#00e5ff", manager, () => SetUdonField(manager, autoTexturesField, false, "Stop Texture Refresh"));
            }
        }

        private void SetUdonField(Component comp, System.Reflection.FieldInfo field, object value, string undoName)
        {
            Undo.RecordObject(comp, undoName);
            field.SetValue(comp, value);
            EditorUtility.SetDirty(comp);
            PrefabUtility.RecordPrefabInstancePropertyModifications(comp);

            Type util = GetTypeSafe("UdonSharpEditor.UdonSharpEditorUtility");
            if (util == null) return;
            foreach (var m in util.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
            {
                if (m.Name != "CopyProxyToUdon") continue;
                var ps = m.GetParameters();
                if (ps.Length != 1 || !ps[0].ParameterType.IsInstanceOfType(comp)) continue;
                m.Invoke(null, new object[] { comp });
                return;
            }
        }

        private void AuditLightVolumesEcosystem()
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

            Type shadowBakerType = GetTypeSafe("VRCLightVolumes.PointLightShadowRuntimeBaker");
            if (shadowBakerType != null)
            {
                var targetField = shadowBakerType.GetField("TargetPointLightVolume", flags);
                var realtimeField = shadowBakerType.GetField("Realtime", flags);

                foreach (var baker in GetCachedObjects(shadowBakerType, true))
                {
                    var comp = (Component)baker;

                    if (targetField != null && targetField.GetValue(baker) == null)
                    {
                        LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", "Shadow Baker Has No Target",
                            $"'{comp.gameObject.name}' bakes shadows but no Point Light Volume is assigned to receive them, so it does nothing.",
                            "#ff00aa", comp);
                    }

                    if (realtimeField != null && Convert.ToBoolean(realtimeField.GetValue(baker)))
                    {
                        LogDiagnostic("LIGHT VOLUMES ECOSYSTEM", "Shadows Rebake Continuously",
                            $"'{comp.gameObject.name}' is set to Realtime, so it rebakes a full shadow cubemap on a repeating loop. Use this only for a light that actually moves.",
                            "#ffaa00", comp);
                    }
                }
            }

            AuditLightVolumes3(flags);

            Type tvgiType = GetTypeSafe("VRCLightVolumes.LightVolumeTVGI");
            if (tvgiType != null)
            {
                foreach (var tvgi in GetCachedObjects(tvgiType, true))
                {
                    var comp = (Component)tvgi;
                    var rtField = tvgiType.GetField("TargetRenderTexture", flags);
                    if (rtField != null && rtField.GetValue(tvgi) == null)
                    {
                        LogDiagnostic("LIGHT VOLUMES TVGI", "Missing Render Target",
                            $"'{comp.gameObject.name}' has no Target RenderTexture assigned. It is eating CPU cycles calculating nothing.",
                            "#ff00aa", comp);
                    }

                    var flickerField = tvgiType.GetField("AntiFlickering", flags);
                    if (flickerField != null && !Convert.ToBoolean(flickerField.GetValue(tvgi)))
                    {
                        LogDiagnostic("LIGHT VOLUMES TVGI", "Anti-Flicker Disabled",
                            $"'{comp.gameObject.name}' has Anti-Flickering disabled. Rapidly changing video pixels will cause seizure-inducing strobe lighting across the room.",
                            "#ff00aa", comp, () => SetUdonField(comp, flickerField, true, "Enable Anti-Flicker"));
                    }
                }
            }

            Type alType = GetTypeSafe("VRCLightVolumes.LightVolumeAudioLink");
            if (alType != null)
            {
                foreach (var al in GetCachedObjects(alType, true))
                {
                    var comp = (Component)al;
                    var smoothField = alType.GetField("SmoothingEnabled", flags);
                    if (smoothField != null && !Convert.ToBoolean(smoothField.GetValue(al)))
                    {
                        LogDiagnostic("LIGHT VOLUMES AUDIOLINK", "Smoothing Disabled",
                            $"'{comp.gameObject.name}' has smoothing disabled. Unfiltered AudioLink raw data can cause rapid visual flickering.",
                            "#ffaa00", comp, () => SetUdonField(comp, smoothField, true, "Enable AudioLink Smoothing"));
                    }
                }
            }
        }

        private void AuditUdonAndNetwork()
        {
            Assembly editorAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "UdonSharp.Editor");
            Type cacheType = editorAsm?.GetType("UdonSharp.UdonSharpEditorCache");
            var cache = cacheType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            var getUasm = cacheType?.GetMethod("GetUASMStr", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            Type udbSyncModeAttrType = GetTypeSafe("UdonSharp.UdonBehaviourSyncModeAttribute");
            var perFrameCopies = new Dictionary<UdonSharpProgramAsset, List<UdonBehaviour>>();

            foreach (var udon in GetCachedObjects<UdonBehaviour>(true))
            {
                bool isDeclaredNoSync = false;
                string typeName = GetUdonTypeNameSafe(udon);
                Type backingType = GetUdonBackingType(udon);

                if (backingType != null && udbSyncModeAttrType != null)
                {
                    var attributes = backingType.GetCustomAttributes(udbSyncModeAttrType, true);
                    if (attributes.Length > 0)
                    {
                        var attr = attributes[0];

                        var propInfo = udbSyncModeAttrType.GetProperty("behaviourSyncMode", BindingFlags.Public | BindingFlags.Instance);
                        var fieldInfo = udbSyncModeAttrType.GetField("behaviourSyncMode", BindingFlags.Public | BindingFlags.Instance);

                        string syncModeStr = null;

                        if (propInfo != null)
                        {
                            syncModeStr = propInfo.GetValue(attr)?.ToString();
                        }
                        else if (fieldInfo != null)
                        {
                            syncModeStr = fieldInfo.GetValue(attr)?.ToString();
                        }

                        if (!string.IsNullOrEmpty(syncModeStr) && (syncModeStr == "NoVariableSync" || syncModeStr == "None"))
                        {
                            isDeclaredNoSync = true;
                        }
                    }
                }

                if (udon.SyncMethod == VRC.SDKBase.Networking.SyncType.Continuous)
                {
                    if (isDeclaredNoSync)
                    {
                        LogDiagnostic("UDON BANDWIDTH: SERIALIZATION DESYNC", "Ghost Continuous Sync",
                            $"'{udon.gameObject.name}' is set to Continuous in the inspector, but its C# script '{typeName}' explicitly declares NoVariableSync. This is a Unity serialization ghost wasting network IDs. Click Fix to align the inspector to the code.",
                            "#ff00aa", udon.gameObject, () => {
                                Undo.RecordObject(udon, "Align Udon Sync Mode");
                                udon.SyncMethod = VRC.SDKBase.Networking.SyncType.None;
                                PrefabUtility.RecordPrefabInstancePropertyModifications(udon);
                            });
                    }
                    else
                    {
                        int synced = CountSyncedVariables(udon);
                        if (synced != 0 && !HasPhysicsNearby(udon.transform))
                        {
                            string what = synced == 1 ? "its synced variable" : synced > 1 ? $"its {synced} synced variables" : "its synced variables";
                            LogDiagnostic("UDON BANDWIDTH: UNJUSTIFIED CONTINUOUS SYNC", "Continuous Sync Active",
                                $"'{udon.gameObject.name}' keeps sending {what} all the time, but nothing on it, above it or under it can be picked up or moved by physics. Check whether Manual sync would do the job.",
                                "#ffaa00", udon.gameObject);
                        }
                    }
                }

                if (udon.programSource is UdonSharpProgramAsset uAsset && udon.enabled && udon.gameObject.activeInHierarchy)
                {
                    if (!perFrameCopies.TryGetValue(uAsset, out List<UdonBehaviour> copies)) perFrameCopies[uAsset] = copies = new List<UdonBehaviour>();
                    copies.Add(udon);
                }
            }

            foreach (var pair in perFrameCopies)
            {
                UdonProgramShape shape = GetUdonShape(pair.Key, cache, getUasm);
                if (shape == null || shape.PerFrameInstructions == 0) continue;

                int copyCount = pair.Value.Count;
                long total = (long)shape.PerFrameInstructions * copyCount;
                if (total <= UDON_PER_FRAME_INSTRUCTION_THRESHOLD) continue;

                string events = string.Join(", ", shape.PerFrameEvents.Select(UdonEventDisplayName));
                string desc = copyCount == 1
                    ? $"'{pair.Key.name}' runs {events} every frame, which can reach about {shape.PerFrameInstructions:N0} Udon instructions."
                    : $"'{pair.Key.name}' runs {events} every frame on {copyCount} objects. Each can reach about {shape.PerFrameInstructions:N0} Udon instructions, {total:N0} in all.";
                LogDiagnostic("UDON COMPUTE: HEAVY INSTRUCTIONS", "Heavy Every Frame", desc, "#ffaa00", pair.Value[0].gameObject);
            }

            foreach (var objSync in GetCachedObjects<VRCObjectSync>(true))
            {
                var rb = objSync.GetComponent<Rigidbody>();
                if (rb == null || rb.isKinematic)
                {
                    LogDiagnostic("UDON PHYSICS: STATIC OBJECT SYNC", "Suspicious Object Sync", $"'{objSync.gameObject.name}' transmits physics state but has no active Rigidbody.", "#00ff88", objSync.gameObject);
                }
            }
        }

        private void AuditLightingAndCameras()
        {
            foreach (var light in GetCachedObjects<Light>(true))
            {
                if (light == null) continue;

                if (!light.enabled || !light.gameObject.activeInHierarchy) continue;

                var component = (Component)light;

                if (light.type != LightType.Directional && light.lightmapBakeType == LightmapBakeType.Realtime)
                {
                    LogDiagnostic("LIGHTING & SHADOWS", "Realtime Point/Spot Light",
                        $"'{light.name}' is fully dynamic. Overlapping realtime point/spot lights cause severe draw call multiplication. Bake this light or use Mixed mode.",
                        "#ffaa00", component, () => {
                            Undo.RecordObject(component, "Change Light to Baked");
                            light.lightmapBakeType = LightmapBakeType.Baked;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }

                if (light.lightmapBakeType == LightmapBakeType.Realtime && light.shadows != LightShadows.None)
                {
                    LogDiagnostic("LIGHTING & SHADOWS", "Realtime Shadow Caster",
                        $"'{light.name}' is casting realtime shadows. This essentially renders the entire scene geometry an additional time per light. Limit to one directional light.",
                        "#ff00aa", component, () => {
                            Undo.RecordObject(component, "Disable Realtime Shadows");
                            light.shadows = LightShadows.None;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }

                if (light.range > 50f && light.type != LightType.Directional)
                {
                    LogDiagnostic("LIGHTING & SHADOWS", "Massive Light Range",
                        $"'{light.name}' has a range of {light.range}m. Large overlapping light volumes cripple pixel fillrate. Clamp the range to the immediate affected area.",
                        "#00e5ff", component);
                }
            }

            foreach (var probe in GetCachedObjects<ReflectionProbe>(true))
            {
                if (probe == null) continue;

                if (!probe.enabled || !probe.gameObject.activeInHierarchy) continue;

                var component = (Component)probe;

                if (probe.mode == UnityEngine.Rendering.ReflectionProbeMode.Realtime)
                {
                    LogDiagnostic("LIGHTING & SHADOWS", "Realtime Reflection Probe",
                        $"'{probe.name}' is rendering the scene dynamically. This acts as 6 extra cameras rendering every frame or time-slice. Bake it unless absolutely necessary for mirrors.",
                        "#ff00aa", component, () => {
                            Undo.RecordObject(component, "Bake Reflection Probe");
                            probe.mode = UnityEngine.Rendering.ReflectionProbeMode.Baked;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }

                if (probe.resolution > 512)
                {
                    LogDiagnostic("LIGHTING & SHADOWS", "Heavy VRAM: 4K/2K Probe",
                        $"'{probe.name}' has a resolution of {probe.resolution}. Reflection probes are cubemaps (6 textures). A 1024+ probe eats a lot of VRAM. Drop this to 256 or 512.",
                        "#ff00aa", component, () => {
                            Undo.RecordObject(component, "Throttle Probe Resolution");
                            probe.resolution = 256;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }
            }

            foreach (var cam in GetCachedObjects<Camera>(true))
            {
                if (cam == null) continue;

                var component = (Component)cam;

                if (cam.name == "VRCCam" || cam.gameObject.tag == "MainCamera") continue;

                if (!cam.gameObject.activeInHierarchy || !cam.enabled) continue;

                bool isEventCamera = cam.cullingMask == 0;

                if (cam.targetTexture == null && !isEventCamera)
                {
                    LogDiagnostic("RENDERING", "Rogue Active Camera",
                        $"'{cam.name}' is active, rendering the world (Culling Mask != Nothing), and outputs directly to the screen. This forces the engine to double-render the world geometry. Disable it, assign a RenderTexture, or set Culling Mask to 'Nothing' if it's an Event Camera.",
                        "#ff00aa", component, () => {
                            Undo.RecordObject(cam, "Disable Rogue Camera");
                            cam.enabled = false;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(cam);
                        });
                }

                if (cam.targetTexture != null && cam.targetTexture.width > 2048)
                {
                    LogDiagnostic("RENDERING", "Massive Render Target",
                        $"'{cam.name}' renders to a {cam.targetTexture.width}x{cam.targetTexture.height} texture. This causes massive VRAM allocation and pixel fillrate lag.",
                        "#ffaa00", component);
                }
            }
        }

        private const int VRC_LAYER_PLAYER = 9;
        private const int VRC_LAYER_PLAYER_LOCAL = 10;

        private static bool CollidesWithPlayers(int layer)
        {
            return !Physics.GetIgnoreLayerCollision(layer, VRC_LAYER_PLAYER_LOCAL)
                || !Physics.GetIgnoreLayerCollision(layer, VRC_LAYER_PLAYER);
        }

        private static string DescribeColliderType(Collider c)
        {
            if (c is BoxCollider) return "Box";
            if (c is SphereCollider) return "Sphere";
            if (c is CapsuleCollider) return "Capsule";
            if (c is TerrainCollider) return "Terrain";
            if (c is WheelCollider) return "Wheel";
            if (c is MeshCollider mc) return mc.convex ? "Mesh (convex)" : "Mesh (concave)";
            return c.GetType().Name;
        }

        private void AuditCollisionTypes()
        {
            var counts = new Dictionary<string, int>();
            int triggers = 0;
            int walkThrough = 0;

            foreach (var col in GetCachedObjects<Collider>(true))
            {
                if (col == null) continue;

                string kind = DescribeColliderType(col);
                counts.TryGetValue(kind, out int n);
                counts[kind] = n + 1;

                if (col.isTrigger)
                {
                    triggers++;
                    continue;
                }

                int layer = col.gameObject.layer;

                if (!CollidesWithPlayers(layer))
                {
                    walkThrough++;

                    if (col.GetComponent<Renderer>() != null)
                    {
                        LogDiagnostic("PHYSICS & COLLIDERS", "Players Walk Through This",
                            $"'{col.gameObject.name}' has a collider on layer '{LayerMask.LayerToName(layer)}', which players pass straight through. Move it to Environment or Default if it should be solid.",
                            "#ffaa00", col, () => {
                                Undo.RecordObject(col.gameObject, "Make Collider Solid");
                                col.gameObject.layer = LayerMask.NameToLayer("Environment") >= 0
                                    ? LayerMask.NameToLayer("Environment")
                                    : 0;
                                PrefabUtility.RecordPrefabInstancePropertyModifications(col.gameObject);
                            });
                    }
                }
            }

            if (counts.Count > 0)
            {
                var parts = counts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Value} {kv.Key}");
                LogDiagnostic("PHYSICS & COLLIDERS", "Collider Breakdown",
                    $"This scene has {string.Join(", ", parts)}. {triggers} are triggers, and {walkThrough} sit on layers players pass through.",
                    "#00e5ff", null);
            }

            foreach (var mc in GetCachedObjects<MeshCollider>(true))
            {
                if (mc == null || mc.convex) continue;

                var rb = mc.GetComponentInParent<Rigidbody>();
                if (rb != null && !rb.isKinematic)
                {
                    LogDiagnostic("PHYSICS & COLLIDERS", "Concave Collider On Moving Object",
                        $"'{mc.gameObject.name}' has a concave mesh collider under a physics Rigidbody. Unity cannot simulate that, so the object will not collide correctly. Tick Convex, or use box and sphere colliders.",
                        "#ff00aa", mc, () => {
                            Undo.RecordObject(mc, "Make Convex");
                            mc.convex = true;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(mc);
                        });
                }
            }
        }

        private void AuditPhysics()
        {
            AuditCollisionTypes();

            foreach (var collider in GetCachedObjects<MeshCollider>(true))
            {
                var component = (Component)collider;

                if (!collider.convex)
                {
                    LogDiagnostic("PHYSICS & COLLIDERS", "Non-Convex Mesh Collider",
                        $"'{collider.gameObject.name}' uses a non-convex mesh collider. The physics engine must calculate collision against every single polygon. Switch to Convex, or better, use primitive box/sphere colliders.",
                        "#ff00aa", component, () => {
                            Undo.RecordObject(component, "Make Convex");
                            collider.convex = true;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }
                else if (collider.sharedMesh != null && collider.sharedMesh.vertexCount > 255)
                {
                    LogDiagnostic("PHYSICS & COLLIDERS", "High-Poly Convex Collider",
                        $"'{collider.gameObject.name}' uses a complex mesh ({collider.sharedMesh.vertexCount} verts) for physics. Unity restricts convex hulls to 255 polygons, forcing an expensive internal bake. Use a low-poly proxy mesh.",
                        "#ffaa00", component);
                }
            }

            foreach (var rb in GetCachedObjects<Rigidbody>(true))
            {
                var component = (Component)rb;

                if (rb.collisionDetectionMode == CollisionDetectionMode.ContinuousDynamic)
                {
                    LogDiagnostic("PHYSICS & COLLIDERS", "Continuous Dynamic Physics",
                        $"'{rb.gameObject.name}' is using Continuous Dynamic collision. This uses continuous swept collision detection which causes severe CPU spikes. Only use this for extreme high-speed projectiles.",
                        "#ffaa00", component, () => {
                            Undo.RecordObject(component, "Throttle Collision Detection");
                            rb.collisionDetectionMode = CollisionDetectionMode.Discrete;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }
            }
        }

        private void AuditTerrainAndEnvironment()
        {
            foreach (var terrain in GetCachedObjects<Terrain>(true))
            {
                if (terrain == null) continue;

                var component = (Component)terrain;

                if (terrain.terrainData != null)
                {
                    if (terrain.terrainData.heightmapResolution > 1025)
                    {
                        LogDiagnostic("ENVIRONMENT", "Insane Heightmap Resolution",
                            $"'{terrain.name}' has a heightmap resolution of {terrain.terrainData.heightmapResolution}. This allocates massive memory overhead. VRChat terrain should rarely exceed 1025 (1024x1024).",
                            "#ff00aa", component);
                    }
                }

                if (!terrain.drawInstanced)
                {
                    LogDiagnostic("ENVIRONMENT", "Draw Instanced Disabled",
                        $"'{terrain.name}' has Draw Instanced disabled. Instancing significantly reduces CPU draw call overhead for terrain trees and geometry. Enable this in the terrain settings.",
                        "#00e5ff", component, () => {
                            Undo.RecordObject(component, "Enable Terrain Instancing");
                            terrain.drawInstanced = true;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }

                if (terrain.heightmapPixelError < 5f)
                {
                    LogDiagnostic("ENVIRONMENT", "Low Pixel Error",
                        $"'{terrain.name}' has a Pixel Error of {terrain.heightmapPixelError}. Low values force high-poly LODs even at a distance. Increase this to 5 or higher for better framerates.",
                        "#ffaa00", component, () => {
                            Undo.RecordObject(component, "Optimize Pixel Error");
                            terrain.heightmapPixelError = 5f;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                        });
                }
            }

            if (Lightmapping.realtimeGI)
            {
                LogDiagnostic("ENVIRONMENT & LIGHTING", "Global Realtime GI Enabled",
                    "The scene Lighting Settings have 'Realtime Global Illumination' enabled. This forces the CPU to calculate bouncing light rays at runtime. Disable this and use Baked GI for VRChat.",
                    "#ff00aa", null, () => {
                        Lightmapping.realtimeGI = false;
                    });
            }

            if (LightmapSettings.lightmaps != null && LightmapSettings.lightmaps.Length > 10)
            {
                LogDiagnostic("ENVIRONMENT & LIGHTING", "Excessive Lightmap Count",
                    $"The scene contains {LightmapSettings.lightmaps.Length} lightmaps. This causes heavy VRAM bloat and memory bandwidth limits. Reduce lightmap resolution or bake less objects.",
                    "#ffaa00", null);
            }

            LightingSettings lightingSettings = null;
            try
            {
                lightingSettings = Lightmapping.lightingSettings;
            }
            catch
            {
            }

            if (lightingSettings != null)
            {
                if (lightingSettings.lightmapMaxSize > 2048)
                {
                    LogDiagnostic("ENVIRONMENT & LIGHTING", "Massive Lightmap Atlas Size",
                        $"The max lightmap atlas size is set to {lightingSettings.lightmapMaxSize}. Values above 2048 exponentially increase VRAM usage and world download size. Consider capping it to 2048 or 1024.",
                        "#ffaa00", null, () => {
                            Undo.RecordObject(lightingSettings, "Optimize Max Atlas Size");
                            lightingSettings.lightmapMaxSize = 2048;
                            EditorUtility.SetDirty(lightingSettings);
                        });
                }

                if (lightingSettings.directionalityMode == LightmapsMode.CombinedDirectional)
                {
                    LogDiagnostic("ENVIRONMENT & LIGHTING", "Directional Lightmaps Enabled",
                        "Directional Lightmaps are enabled. This effectively doubles the VRAM and file size of your baked lightmaps to store specular direction data. If you are struggling with world size, change this to Non-Directional.",
                        "#00e5ff", null, () => {
                            Undo.RecordObject(lightingSettings, "Change to Non-Directional Lightmaps");
                            lightingSettings.directionalityMode = LightmapsMode.NonDirectional;
                            EditorUtility.SetDirty(lightingSettings);
                        });
                }

                if (lightingSettings.lightmapResolution > 40f)
                {
                    LogDiagnostic("ENVIRONMENT & LIGHTING", "High Lightmap Bake Resolution",
                        $"The bake resolution is set to {lightingSettings.lightmapResolution} texels per unit. High values cause exponentially longer bake times and massive lightmap memory. Ensure this is necessary, or drop it to 40 or lower.",
                        "#ffaa00", null, () => {
                            Undo.RecordObject(lightingSettings, "Lower Bake Resolution");
                            lightingSettings.lightmapResolution = 40f;
                            EditorUtility.SetDirty(lightingSettings);
                        });
                }
            }
        }

        private HashSet<string> _failedTextureSearches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void AttemptTextureRecovery(Material mat)
        {
            if (mat == null) return;

            string baseName = mat.name.Replace(" (Instance)", "").Replace("_Mat", "").Replace("_Material", "").Trim();

            var recoverySchema = new Dictionary<string[], string[]>
            {
                { new[] { "_MainTex", "_BaseMap", "_BaseColorMap", "_ColorMap" }, new[] { "_BaseMap", "_Albedo", "_Color", "_Diffuse", "_Main", "_Base" } },
                { new[] { "_BumpMap", "_NormalMap", "_Normal" }, new[] { "_Normal", "_NormalMap", "_Bump", "_Nrm", "_NRM" } },
                { new[] { "_MetallicGlossMap", "_MaskMap", "_SpecGlossMap", "_MetallicMap", "_RoughnessMap" }, new[] { "_MaskMap", "_Metallic", "_Smoothness", "_Specular", "_Roughness", "_Mask", "_Rgh", "_Met" } },
                { new[] { "_EmissionMap", "_Emissive", "_Emission" }, new[] { "_Emission", "_Emissive", "_Glow", "_Illum" } },
                { new[] { "_OcclusionMap", "_AmbientOcclusionMap", "_AO" }, new[] { "_AO", "_Occlusion", "_AmbientOcclusion" } },
                { new[] { "_ParallaxMap", "_HeightMap" }, new[] { "_Height", "_HeightMap", "_Parallax", "_Displacement" } },
                { new[] { "_MatcapTex", "_Matcap", "_MatcapTexture", "_Matcap1", "_Matcap2" }, new[] { "_Matcap", "_MC", "_MatcapTex" } },
                { new[] { "_MatcapMask", "_Matcap1Mask", "_Matcap2Mask" }, new[] { "_MatcapMask", "_MCMask" } },
                { new[] { "_ShadowTex", "_ShadowMap", "_ShadowRamp" }, new[] { "_Shadow", "_ShadowMap", "_Ramp" } },
                { new[] { "_ShadowMask" }, new[] { "_ShadowMask" } },
                { new[] { "_OutlineTexture", "_OutlineTex" }, new[] { "_Outline", "_OutlineTex" } },
                { new[] { "_OutlineMask" }, new[] { "_OutlineMask" } },
                { new[] { "_FurNormalMap", "_FurNormal" }, new[] { "_FurNormal", "_FurNrm" } },
                { new[] { "_FurMask", "_FurAlphaMask" }, new[] { "_FurMask", "_FurAlpha" } },
                { new[] { "_FurLengthMask", "_FurLengthMap" }, new[] { "_FurLength", "_FurHeight" } },
                { new[] { "_DetailTex", "_DetailAlbedoMap" }, new[] { "_Detail", "_DetailAlbedo" } },
                { new[] { "_DetailNormalMap", "_DetailNormal" }, new[] { "_DetailNormal", "_DetailNrm" } },
                { new[] { "_DetailMask" }, new[] { "_DetailMask" } },
                { new[] { "_DecalTexture", "_DecalTex", "_DecalColorMap", "_Decal0", "_Decal1" }, new[] { "_Decal", "_DecalTex", "_Logo" } },
                { new[] { "_DecalMask" }, new[] { "_DecalMask" } }
            };

            var recoveryPlan = new Dictionary<string, Texture2D>();

            foreach (var target in recoverySchema)
            {
                string[] shaderProperties = target.Key;
                string[] searchSuffixes = target.Value;

                string activeProp = null;
                bool slotNeedsRepair = false;

                foreach (var prop in shaderProperties)
                {
                    if (mat.HasTexture(prop))
                    {
                        activeProp = prop;
                        if (mat.GetTexture(prop) == null) slotNeedsRepair = true;
                        break;
                    }
                }

                if (activeProp != null && slotNeedsRepair)
                {
                    Texture2D foundTex = null;

                    foreach (var suffix in searchSuffixes)
                    {
                        string expectedName = baseName + suffix;

                        if (_textureRecoveryCache.TryGetValue(expectedName, out var cachedTex))
                        {
                            foundTex = cachedTex;
                            break;
                        }
                        if (_failedTextureSearches.Contains(expectedName))
                        {
                            continue;
                        }

                        string searchQuery = $"{expectedName} t:Texture2D";
                        string[] guids = AssetDatabase.FindAssets(searchQuery);

                        foreach (var guid in guids)
                        {
                            string path = AssetDatabase.GUIDToAssetPath(guid);
                            string fileName = System.IO.Path.GetFileNameWithoutExtension(path);

                            if (string.Equals(fileName, expectedName, StringComparison.OrdinalIgnoreCase))
                            {
                                foundTex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                                break;
                            }
                        }

                        if (foundTex != null)
                        {
                            _textureRecoveryCache[expectedName] = foundTex;
                            break;
                        }
                        else
                        {
                            _failedTextureSearches.Add(expectedName);
                        }
                    }

                    if (foundTex != null)
                    {
                        recoveryPlan[activeProp] = foundTex;
                    }
                }
            }

            if (recoveryPlan.Count > 0)
            {
                string recoveredList = string.Join(", ", recoveryPlan.Values.Select(t => t.name));

                LogDiagnostic("MATERIALS: AUTO-RECOVERY", "Orphaned Textures Found",
                    $"'{mat.name}' is missing maps. Discovered {recoveryPlan.Count} matching textures in the project via schema: {recoveredList}. Ready to re-bind.",
                    "#00e5ff", mat, () => {
                        Undo.RecordObject(mat, "Auto-Recover Textures");
                        foreach (var kvp in recoveryPlan)
                        {
                            mat.SetTexture(kvp.Key, kvp.Value);
                        }
                        EditorUtility.SetDirty(mat);
                        AssetDatabase.SaveAssets();
                    });
            }
        }

        private void AuditGeometryAndMaterials()
        {
            var renderers = GetCachedObjects<Renderer>(true);
            HashSet<Material> sceneMaterials = new HashSet<Material>();

            Type vvmwCoreType = GetTypeSafe("JLChnToZ.VRC.VVMW.Core");
            Type proTvType = GetTypeSafe("ArchiTech.ProTV.TVManager");
            Type txlPlayerType = GetTypeSafe("Texel.TXLVideoPlayer");
            Type iwaSyncType = GetTypeSafe("HoshinoLabs.IwaSync3.IwaSync3");
            Type audioLinkType = GetTypeSafe("AudioLink.AudioLink");

            foreach (var renderer in renderers)
            {
                int matCount = renderer.sharedMaterials.Length;
                int submeshCount = 0;

                bool hasMissingMats = false;
                foreach (var mat in renderer.sharedMaterials)
                {
                    if (mat == null)
                    {
                        hasMissingMats = true;
                        continue;
                    }
                    sceneMaterials.Add(mat);
                    ScrapeTexturesFromMaterial(mat);
                }

                if (hasMissingMats)
                {
                    LogDiagnostic("MESHES & GEOMETRY", "Missing Material Reference",
                        $"'{renderer.name}' has null material slots. This results in the infamous Unity pink/invisible mesh bug. Ready to auto-generate and bind replacement materials.",
                        "#ff00aa", renderer.gameObject, () => {
                            Undo.RecordObject(renderer, "Auto-Generate Missing Materials");
                            var mats = renderer.sharedMaterials;
                            bool changed = false;

                            string saveDir = "Assets/VixenTools/RecoveredMaterials";
                            var prefab = PrefabUtility.GetCorrespondingObjectFromSource(renderer.gameObject);

                            if (prefab != null)
                            {
                                string prefabPath = AssetDatabase.GetAssetPath(prefab);
                                if (!string.IsNullOrEmpty(prefabPath)) saveDir = System.IO.Path.GetDirectoryName(prefabPath).Replace("\\", "/");
                            }
                            else if (renderer is MeshRenderer mr && mr.GetComponent<MeshFilter>()?.sharedMesh != null)
                            {
                                string meshPath = AssetDatabase.GetAssetPath(mr.GetComponent<MeshFilter>().sharedMesh);
                                if (!string.IsNullOrEmpty(meshPath)) saveDir = System.IO.Path.GetDirectoryName(meshPath).Replace("\\", "/");
                            }
                            else if (renderer is SkinnedMeshRenderer smr && smr.sharedMesh != null)
                            {
                                string meshPath = AssetDatabase.GetAssetPath(smr.sharedMesh);
                                if (!string.IsNullOrEmpty(meshPath)) saveDir = System.IO.Path.GetDirectoryName(meshPath).Replace("\\", "/");
                            }

                            if (!saveDir.StartsWith("Assets"))
                            {
                                saveDir = "Assets/VixenTools/RecoveredMaterials";
                            }

                            if (!System.IO.Directory.Exists(saveDir))
                            {
                                System.IO.Directory.CreateDirectory(saveDir);
                                AssetDatabase.Refresh();
                            }

                            for (int i = 0; i < mats.Length; i++)
                            {
                                if (mats[i] == null)
                                {
                                    Shader targetShader = ResolveReplacementShader() ?? Shader.Find("Standard");
                                    Material newMat = new Material(targetShader);

                                    string cleanName = string.Join("_", renderer.gameObject.name.Split(System.IO.Path.GetInvalidFileNameChars()));
                                    string fullPath = AssetDatabase.GenerateUniqueAssetPath($"{saveDir}/{cleanName}_Recovered_{i}.mat");

                                    AssetDatabase.CreateAsset(newMat, fullPath);
                                    mats[i] = newMat;
                                    changed = true;
                                }
                            }

                            if (changed)
                            {
                                renderer.sharedMaterials = mats;
                                EditorUtility.SetDirty(renderer);
                                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                                AssetDatabase.SaveAssets();
                            }
                        });
                }

                bool isProtectedVideoComponent = false;
                if (vvmwCoreType != null && renderer.GetComponentInParent(vvmwCoreType, true) != null) isProtectedVideoComponent = true;
                else if (proTvType != null && renderer.GetComponentInParent(proTvType, true) != null) isProtectedVideoComponent = true;
                else if (txlPlayerType != null && renderer.GetComponentInParent(txlPlayerType, true) != null) isProtectedVideoComponent = true;
                else if (iwaSyncType != null && renderer.GetComponentInParent(iwaSyncType, true) != null) isProtectedVideoComponent = true;
                else if (audioLinkType != null && renderer.GetComponentInParent(audioLinkType, true) != null) isProtectedVideoComponent = true;

                if (!isProtectedVideoComponent && renderer is MeshRenderer && !renderer.gameObject.isStatic)
                {
                    if (renderer.GetComponentInParent<Rigidbody>() == null &&
                        renderer.GetComponentInParent<VRC.SDK3.Components.VRCPickup>() == null &&
                        renderer.GetComponentInParent<Animator>() == null &&
                        renderer.GetComponentInParent<VRC.Udon.UdonBehaviour>() == null)
                    {
                        LogDiagnostic("MESHES & GEOMETRY", "Unprotected Dynamic Mesh",
                            $"'{renderer.name}' is not marked as Static, meaning Unity assumes its transform will be modified at runtime. If this is a structural or environmental prop, mark it Static to lock it and enable heavy draw-call batching.",
                            "#ffaa00", renderer.gameObject, () => {
                                Undo.RecordObject(renderer.gameObject, "Mark Static");
                                renderer.gameObject.isStatic = true;
                                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer.gameObject);
                            });
                    }
                }

                if (renderer is SkinnedMeshRenderer smr && smr.sharedMesh != null)
                {
                    _detectedMeshes.Add(smr.sharedMesh);
                    submeshCount = smr.sharedMesh.subMeshCount;

                    if (!isProtectedVideoComponent && smr.updateWhenOffscreen)
                    {
                        LogDiagnostic("MESHES & GEOMETRY", "Always Updating Bounds",
                            $"'{renderer.name}' calculates bone bounds even when completely offscreen. This eats CPU.",
                            "#ffaa00", renderer.gameObject, () => {
                                Undo.RecordObject(smr, "Disable Update When Offscreen");
                                smr.updateWhenOffscreen = false;
                                PrefabUtility.RecordPrefabInstancePropertyModifications(smr);
                            });
                    }
                }
                else if (renderer is MeshRenderer mr)
                {
                    var filter = mr.GetComponent<MeshFilter>();
                    if (filter != null && filter.sharedMesh != null)
                    {
                        _detectedMeshes.Add(filter.sharedMesh);
                        submeshCount = filter.sharedMesh.subMeshCount;

                        if (!isProtectedVideoComponent && filter.sharedMesh.vertexCount > 5000 && renderer.GetComponentInParent<LODGroup>() == null)
                        {
                            LogDiagnostic("MESHES & GEOMETRY", "Missing LOD Group",
                                $"'{renderer.name}' has {filter.sharedMesh.vertexCount} verts but no LODs. Will add an LOD Group that hides it once it is under 5% of the screen height.",
                                "#00e5ff", renderer.gameObject, () => {
                                    Undo.RecordObject(renderer.gameObject, "Add LOD Group");
                                    LODGroup lodGroup = renderer.gameObject.AddComponent<LODGroup>();
                                    LOD[] lods = new LOD[1];
                                    lods[0] = new LOD(0.05f, new Renderer[] { renderer });
                                    lodGroup.SetLODs(lods);
                                    lodGroup.RecalculateBounds();
                                    PrefabUtility.RecordPrefabInstancePropertyModifications(renderer.gameObject);
                                });
                        }
                    }
                }

                if (!isProtectedVideoComponent && submeshCount > 0 && matCount > submeshCount)
                {
                    LogDiagnostic("MESHES & GEOMETRY", "Material Slot Bloat",
                        $"'{renderer.name}' has {matCount} materials but its mesh only has {submeshCount} submeshes. This wastes draw calls.",
                        "#ff00aa", renderer.gameObject, () => {
                            Undo.RecordObject(renderer, "Clean Material Slots");
                            var newMats = new Material[submeshCount];
                            System.Array.Copy(renderer.sharedMaterials, newMats, submeshCount);
                            renderer.sharedMaterials = newMats;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                        });
                }
            }

            if (RenderSettings.skybox != null) { sceneMaterials.Add(RenderSettings.skybox); ScrapeTexturesFromMaterial(RenderSettings.skybox); }
            foreach (var sky in GetCachedObjects<Skybox>(true)) if (sky.material != null) { sceneMaterials.Add(sky.material); ScrapeTexturesFromMaterial(sky.material); }

            foreach (var graphic in GetCachedObjects<UnityEngine.UI.Graphic>(true))
                if (graphic.material != null && graphic.material != graphic.defaultMaterial) { sceneMaterials.Add(graphic.material); ScrapeTexturesFromMaterial(graphic.material); }

            foreach (var tmp in GetCachedObjects<TMPro.TMP_Text>(true))
            {
                if (tmp == null) continue;

                try
                {
                    if (tmp.font != null)
                    {
                        if (tmp.fontSharedMaterial != null)
                        {
                            sceneMaterials.Add(tmp.fontSharedMaterial);
                            ScrapeTexturesFromMaterial(tmp.fontSharedMaterial);
                        }

                        if (tmp.fontSharedMaterials != null)
                        {
                            foreach (var m in tmp.fontSharedMaterials)
                            {
                                if (m != null)
                                {
                                    sceneMaterials.Add(m);
                                    ScrapeTexturesFromMaterial(m);
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            foreach (var proj in GetCachedObjects<Projector>(true)) if (proj.material != null) { sceneMaterials.Add(proj.material); ScrapeTexturesFromMaterial(proj.material); }
            foreach (var psr in GetCachedObjects<ParticleSystemRenderer>(true)) if (psr.trailMaterial != null) { sceneMaterials.Add(psr.trailMaterial); ScrapeTexturesFromMaterial(psr.trailMaterial); }
            foreach (var light in GetCachedObjects<Light>(true)) if (light.cookie != null) AddLooseTexture(light.cookie);
            foreach (var probe in GetCachedObjects<ReflectionProbe>(true)) if (probe.customBakedTexture != null) AddLooseTexture(probe.customBakedTexture);

            foreach (var terrain in GetCachedObjects<Terrain>(true))
            {
                if (terrain.materialTemplate != null) { sceneMaterials.Add(terrain.materialTemplate); ScrapeTexturesFromMaterial(terrain.materialTemplate); }
                if (terrain.terrainData != null)
                {
                    foreach (var layer in terrain.terrainData.terrainLayers)
                    {
                        if (layer != null)
                        {
                            if (layer.diffuseTexture != null) AddLooseTexture(layer.diffuseTexture);
                            if (layer.normalMapTexture != null) AddLooseTexture(layer.normalMapTexture);
                            if (layer.maskMapTexture != null) AddLooseTexture(layer.maskMapTexture);
                        }
                    }
                }
            }

            foreach (var udon in GetCachedObjects<VRC.Udon.UdonBehaviour>(true))
            {
                if (udon.publicVariables != null)
                {
                    foreach (var symbol in udon.publicVariables.VariableSymbols)
                    {
                        if (udon.publicVariables.TryGetVariableValue(symbol, out object val))
                        {
                            if (val is Material m && m != null) { sceneMaterials.Add(m); ScrapeTexturesFromMaterial(m); }
                            else if (val is Material[] mats && mats != null) foreach (var mat in mats) if (mat != null) { sceneMaterials.Add(mat); ScrapeTexturesFromMaterial(mat); }
                            else if (val is Texture tex && tex != null) AddLooseTexture(tex);
                            else if (val is Texture[] texs && texs != null) foreach (var t in texs) if (t != null) AddLooseTexture(t);
                        }
                    }
                }
            }

            var allBehaviours = GetCachedObjects<MonoBehaviour>(true);
            var monoFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            Dictionary<Type, System.Reflection.FieldInfo[]> fieldCache = new Dictionary<Type, System.Reflection.FieldInfo[]>();

            foreach (var b in allBehaviours)
            {
                if (b == null) continue;
                Type t = b.GetType();

                if (t.Namespace != null && (t.Namespace.StartsWith("UnityEngine") || t.Namespace.StartsWith("UnityEditor") || t.Namespace.StartsWith("VRC.SDKBase"))) continue;

                if (!fieldCache.TryGetValue(t, out var fields))
                {
                    fields = t.GetFields(monoFlags);
                    fieldCache[t] = fields;
                }

                foreach (var f in fields)
                {
                    if (f.FieldType == typeof(Material))
                    {
                        var m = f.GetValue(b) as Material;
                        if (m != null) { sceneMaterials.Add(m); ScrapeTexturesFromMaterial(m); }
                    }
                    else if (f.FieldType == typeof(Material[]))
                    {
                        var mats = f.GetValue(b) as Material[];
                        if (mats != null) foreach(var m in mats) if (m != null) { sceneMaterials.Add(m); ScrapeTexturesFromMaterial(m); }
                    }
                    else if (typeof(Texture).IsAssignableFrom(f.FieldType))
                    {
                        var tex = f.GetValue(b) as Texture;
                        if (tex != null) AddLooseTexture(tex);
                    }
                    else if (f.FieldType.IsArray && typeof(Texture).IsAssignableFrom(f.FieldType.GetElementType()))
                    {
                        var texs = f.GetValue(b) as Texture[];
                        if (texs != null) foreach(var tex in texs) if (tex != null) AddLooseTexture(tex);
                    }
                    else if (f.FieldType == typeof(Sprite))
                    {
                        var spr = f.GetValue(b) as Sprite;
                        if (spr != null && spr.texture != null) AddLooseTexture(spr.texture);
                    }
                    else if (f.FieldType.IsArray && f.FieldType.GetElementType() == typeof(Sprite))
                    {
                        var sprs = f.GetValue(b) as Sprite[];
                        if (sprs != null) foreach(var s in sprs) if (s != null && s.texture != null) AddLooseTexture(s.texture);
                    }
                }
            }

            Type txlScreenMgrType = GetTypeSafe("Texel.ScreenManager");
            if (txlScreenMgrType != null)
            {
                foreach (var sm in GetCachedObjects(txlScreenMgrType, true))
                {
                    string[] matFields = { "playbackMaterial", "logoMaterial", "loadingMaterial", "syncMaterial", "audioMaterial", "errorMaterial", "errorInvalidMaterial", "errorRateLimitedMaterial", "errorBlockedMaterial", "vrslBlitMat" };
                    foreach (var field in matFields)
                    {
                        var mInfo = txlScreenMgrType.GetField(field, monoFlags);
                        if (mInfo != null && mInfo.GetValue(sm) is Material m && m != null) { sceneMaterials.Add(m); ScrapeTexturesFromMaterial(m); }
                    }

                    string[] texFields = { "logoTexture", "loadingTexture", "syncTexture", "audioTexture", "errorTexture", "errorInvalidTexture", "errorRateLimitedTexture", "errorBlockedTexture", "editorTexture" };
                    foreach (var field in texFields)
                    {
                        var tInfo = txlScreenMgrType.GetField(field, monoFlags);
                        if (tInfo != null && tInfo.GetValue(sm) is Texture t && t != null) AddLooseTexture(t);
                    }
                }
            }

            if (proTvType != null)
            {
                foreach (var tv in GetCachedObjects(proTvType, true))
                {
                    var customTexField = proTvType.GetField("customTexture", monoFlags);
                    if (customTexField != null && customTexField.GetValue(tv) is Texture t && t != null) AddLooseTexture(t);
                }
            }

            Type proTvPlaylistType = GetTypeSafe("ArchiTech.ProTV.PlaylistData");
            if (proTvPlaylistType != null)
            {
                foreach (var pl in GetCachedObjects(proTvPlaylistType, true))
                {
                    var imagesField = proTvPlaylistType.GetField("images", monoFlags);
                    if (imagesField != null && imagesField.GetValue(pl) is Sprite[] sprites)
                    {
                        foreach (var s in sprites)
                        {
                            if (s != null && s.texture != null) AddLooseTexture(s.texture);
                        }
                    }
                }
            }

            if (audioLinkType != null)
            {
                foreach (var al in GetCachedObjects(audioLinkType, true))
                {
                    var matField = audioLinkType.GetField("audioMaterial", monoFlags);
                    if (matField != null && matField.GetValue(al) is Material m && m != null) { sceneMaterials.Add(m); ScrapeTexturesFromMaterial(m); }

                    var rtField = audioLinkType.GetField("audioData", monoFlags);
                    if (rtField != null && rtField.GetValue(al) is Texture t && t != null) AddLooseTexture(t);

                    var tex2DField = audioLinkType.GetField("audioData2D", monoFlags);
                    if (tex2DField != null && tex2DField.GetValue(al) is Texture t2 && t2 != null) AddLooseTexture(t2);
                }
            }

            bool cacheUpdatedDuringScan = false;

            foreach (var mesh in _detectedMeshes)
            {
                if (mesh == null) continue;

                string meshPath = AssetDatabase.GetAssetPath(mesh);
                if (string.IsNullOrEmpty(meshPath) || (!meshPath.StartsWith("Assets") && !meshPath.StartsWith("Packages"))) continue;

                string guid = AssetDatabase.AssetPathToGUID(meshPath);

                if (!ShouldProcessMeshAsset(guid, meshPath)) continue;

                bool isCompliant = true;

                if (mesh.vertexCount > 10000)
                {
                    LogDiagnostic("MESHES & GEOMETRY", "High Poly Counts", $"'{mesh.name}' has {mesh.vertexCount} vertices.", "#ff00aa", mesh);
                    isCompliant = false;
                }

                string ext = System.IO.Path.GetExtension(meshPath).ToLowerInvariant();

                if (ext == ".fbx" || ext == ".obj" || ext == ".dae" || ext == ".blend")
                {
                    ModelImporter imp = AssetImporter.GetAtPath(meshPath) as ModelImporter;
                    if (imp != null)
                    {
                        if (mesh.isReadable)
                        {
                            isCompliant = false;
                            LogDiagnostic("MESHES & GEOMETRY", "Read/Write Enabled",
                                $"'{mesh.name}' keeps a duplicate copy in CPU RAM. Disable this unless accessed by C#/Udon scripts.",
                                "#ffaa00", mesh, () => {
                                    imp.isReadable = false;
                                    imp.SaveAndReimport();
                                    RecordMeshResult(guid, meshPath, true);
                            });
                        }

                        if (imp.meshCompression == ModelImporterMeshCompression.Off && mesh.vertexCount > 1000)
                        {
                            isCompliant = false;
                            LogDiagnostic("MESHES & GEOMETRY", "Uncompressed Mesh",
                                $"'{mesh.name}' has no mesh compression. Applying 'Low' compression significantly reduces VRAM.",
                                "#00e5ff", mesh, () => {
                                    imp.meshCompression = ModelImporterMeshCompression.Low;
                                    imp.SaveAndReimport();
                                    RecordMeshResult(guid, meshPath, true);
                            });
                        }
                    }
                }

                if (isCompliant)
                {
                    RecordMeshResult(guid, meshPath, true);
                    cacheUpdatedDuringScan = true;
                }
            }
            if (cacheUpdatedDuringScan) SaveLookupCache();

            foreach (var mat in sceneMaterials)
            {
                string shaderName = mat.shader != null ? mat.shader.name : "Missing Shader";
                string materialName = mat.name;
                bool isMissingOrInvalid = mat.shader == null || mat.shader.name == "Hidden/InternalErrorShader";

                if (isMissingOrInvalid)
                {
                    LogDiagnostic("SHADERS & REPLACER", "Invalid/Missing Shader (Magenta)", $"'{mat.name}' is broken. Fix makes a copy on the target shader and uses it in the scene; the original stays as it is.", "#ff00aa", mat,
                        () => ConvertMaterialInScene(mat, "Replace Invalid Shader"), true);
                }
                else
                {
                    bool isInternalPluginShader = shaderName.IndexOf("AudioLink", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  shaderName.IndexOf("VideoTXL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  shaderName.IndexOf("ProTV", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  shaderName.IndexOf("AVPro", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  shaderName.IndexOf("JLChnToZ", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  shaderName.IndexOf("VVMW", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                  shaderName.IndexOf("UI/Default", StringComparison.OrdinalIgnoreCase) >= 0;

                    bool isProtectedMaterialName = materialName.IndexOf("VideoTXL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   materialName.IndexOf("ProTV", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   materialName.IndexOf("VideoSurface", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   materialName.IndexOf("IwaSync", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                   (materialName.IndexOf("Screen", StringComparison.OrdinalIgnoreCase) >= 0 && iwaSyncType != null);

                    if (!isInternalPluginShader && !isProtectedMaterialName)
                    {
                        if (_targetReplacementShader != null && mat.shader != _targetReplacementShader && !ShaderDictionaryAsset.IsGloballyProtected(mat.shader))
                        {
                            bool isWhitelisted = false;
                            if (_shaderWhitelistAsset != null && _shaderWhitelistAsset.shaders != null)
                            {
                                if (_shaderWhitelistAsset.shaders.Contains(mat.shader)) isWhitelisted = true;
                            }

                            if (!isWhitelisted)
                            {
                                bool isRetired = ShaderDictionaryAsset.IsRetiredVixenShader(mat.shader);

                                string findingName = isRetired ? "Retired VixForge Shader" : "Non-Whitelisted Shader";
                                string findingDesc = isRetired
                                    ? $"'{mat.name}' still uses '{shaderName}', which we replaced in a later release. Click Fix to move it to {_targetReplacementShader.name}."
                                    : $"'{mat.name}' uses '{shaderName}'. Fix makes a copy on {_targetReplacementShader.name}, carries its settings across, and uses the copy in the scene; the original stays as it is.";
                                string findingColour = isRetired ? "#ff00aa" : "#ffaa00";

                                LogDiagnostic("SHADERS & REPLACER", findingName, findingDesc, findingColour, mat,
                                    () => ConvertMaterialInScene(mat, "Replace Shader"), true);
                            }
                        }
                    }

                    if (ShaderDictionaryAsset.IsOrphanedPoiyomiShader(mat.shader))
                    {
                        bool locked = ShaderDictionaryAsset.IsLockedPoiyomiShader(mat.shader);

                        string detail = locked
                            ? $"'{mat.name}' uses a locked Poiyomi shader, but Poiyomi is not in this project. The material still renders, but its inspector will not load and you cannot unlock or edit it."
                            : $"'{mat.name}' uses '{shaderName}', but Poiyomi is not in this project. This material is broken.";

                        LogDiagnostic("SHADERS & REPLACER", "Poiyomi Missing From Project",
                            detail + " Install Poiyomi, or convert this material to one of your own shaders.",
                            "#ff00aa", mat, () => ConvertMaterialInScene(mat, "Replace Orphaned Poiyomi Shader"), true);
                    }
                    else if (shaderName.IndexOf("Poiyomi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        shaderName.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (shaderName.IndexOf("Locked", StringComparison.OrdinalIgnoreCase) < 0 &&
                            shaderName.IndexOf("Optimized", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            LogDiagnostic("MATERIAL SECURITY & COMPUTE", "Unlocked Toon Shader",
                                $"'{mat.name}' is using an unlocked {shaderName}. Unlocked materials leave hundreds of properties exposed to the CPU because Unity assumes they might be modified at runtime. Lock this material in its inspector to bake it.",
                                "#ff00aa", mat);
                        }
                    }

                    if (!mat.enableInstancing && !isProtectedMaterialName)
                    {
                        LogDiagnostic("MATERIAL OPTIMIZATION", "GPU Instancing Disabled",
                            $"'{mat.name}' has GPU Instancing disabled. Instancing protects CPU threads by allowing Unity to render multiple identical meshes in a single draw call. Enable this for environmental materials.",
                            "#00e5ff", mat, () => {
                                Undo.RecordObject(mat, "Enable GPU Instancing");
                                mat.enableInstancing = true;
                                EditorUtility.SetDirty(mat);
                            });
                    }
                }

                AttemptTextureRecovery(mat);
            }
        }

        private void AddLooseTexture(Texture tex)
        {
            if (tex == null) return;
            _detectedTextures.Add(tex);
            _looseTextures.Add(tex);
        }

        private void ScrapeTexturesFromMaterial(Material mat)
        {
            if (mat == null) return;

            string[] texNames = mat.GetTexturePropertyNames();
            foreach (string propName in texNames)
            {
                Texture tex = mat.GetTexture(propName);
                if (tex == null) continue;

                _detectedTextures.Add(tex);
                if (!_textureSlots.TryGetValue(tex, out List<VixenTextureCheck.Slot> slots)) _textureSlots[tex] = slots = new List<VixenTextureCheck.Slot>();
                if (slots.Any(s => s.Material == mat && s.Property == propName)) continue;
                VixenTextureCheck.Slot slot = VixenTextureCheck.SlotFor(mat, propName);
                if (slot != null) slots.Add(slot);
            }
        }

        private void AnalyzeTextures()
        {
            _processedTexturePaths.Clear();
            bool cacheUpdatedDuringScan = false;
            int targetMax = Mathf.Clamp(_targetTextureResolution, 32, 16384);

            foreach (var tex in _detectedTextures)
            {
                if (tex == null || tex is RenderTexture) continue;

                string path = AssetDatabase.GetAssetPath(tex);
                if (string.IsNullOrEmpty(path) || (!path.StartsWith("Assets", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("Packages", StringComparison.OrdinalIgnoreCase))) continue;
                if (!_processedTexturePaths.Add(path)) continue;

                TextureImporter importer = AssetImporter.GetAtPath(path) as TextureImporter;
                if (importer == null) continue;

                string guid = AssetDatabase.AssetPathToGUID(path);
                _textureSlots.TryGetValue(tex, out List<VixenTextureCheck.Slot> slots);

                bool checkImport = ShouldProcessTextureAsset(guid, path);
                List<VixenTextureCheck.Finding> importFindings = checkImport
                    ? VixenTextureCheck.CheckImport(tex, importer, path, slots, targetMax)
                    : new List<VixenTextureCheck.Finding>();

                foreach (var finding in importFindings) LogTextureFinding(finding);
                foreach (var finding in VixenTextureCheck.CheckSlots(tex, importer, path, slots)) LogTextureFinding(finding);

                VixenTextureCheck.Finding source = VixenTextureCheck.CheckSource(tex, path, slots, _looseTextures.Contains(tex));
                if (source != null) LogTextureFinding(source);

                if (checkImport && importFindings.Count == 0)
                {
                    RecordTextureResult(guid, path, true);
                    cacheUpdatedDuringScan = true;
                }
            }

            if (cacheUpdatedDuringScan) SaveLookupCache();
        }

        private void LogTextureFinding(VixenTextureCheck.Finding finding)
        {
            string category = finding.Kind == VixenTextureCheck.Issue.SourceFormat ? "TEXTURES: SOURCE FILES" : "TEXTURES & VRAM";
            string hex = !finding.CanApply ? "#00e5ff" : finding.KeepOutOfBatch ? "#ffaa00" : "#ff00aa";
            Action fix = null;
            if (finding.CanApply) fix = () => VixenTextureCheck.Apply(finding);
            EngineDiagnostic diagnostic = LogDiagnostic(category, finding.Title, finding.Description, hex, finding.Texture, fix);
            diagnostic.KeepOutOfBatch = finding.KeepOutOfBatch;
        }

        private void AuditCanvasesAndUIMemory()
        {
            var canvases = GetCachedObjects<Canvas>(true);
            foreach (var canvas in canvases)
            {
                if (canvas.renderMode == RenderMode.WorldSpace)
                {
                    var channels = canvas.additionalShaderChannels;
                    bool hasTexCoord1 = (channels & AdditionalCanvasShaderChannels.TexCoord1) != 0;
                    bool hasNormal = (channels & AdditionalCanvasShaderChannels.Normal) != 0;
                    bool hasTangent = (channels & AdditionalCanvasShaderChannels.Tangent) != 0;

                    if (!hasTexCoord1 || !hasNormal || !hasTangent)
                    {
                        LogDiagnostic("UI & CANVAS OPTIMIZATION", "Missing TMP Shader Channels", $"'{canvas.name}' is missing VRChat TMP channels.", "#ffaa00", canvas, () => {
                            Undo.RecordObject(canvas, "Fix Canvas Shader Channels");
                            canvas.additionalShaderChannels |= AdditionalCanvasShaderChannels.TexCoord1 | AdditionalCanvasShaderChannels.Normal | AdditionalCanvasShaderChannels.Tangent;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(canvas);
                        });
                    }

                    if (canvas.GetComponent<VRC.SDKBase.VRC_UiShape>() == null && canvas.GetComponent<VRC.SDK3.Components.VRCUiShape>() == null)
                    {
                         LogDiagnostic("UI & CANVAS OPTIMIZATION", "Missing VRC UI Shape", $"'{canvas.name}' is World Space but lacks a VRCUiShape. VRChat laser pointers will ignore it.", "#ff00aa", canvas, () => {
                             Undo.AddComponent<VRC.SDK3.Components.VRCUiShape>(canvas.gameObject);
                         });
                    }
                }

                if ((canvas.renderMode == RenderMode.WorldSpace || canvas.renderMode == RenderMode.ScreenSpaceCamera) && canvas.worldCamera == null)
                {
                    var raycaster = canvas.GetComponent<UnityEngine.UI.GraphicRaycaster>();
                    if (raycaster != null || canvas.renderMode == RenderMode.ScreenSpaceCamera)
                    {
                        string issueLevel = canvas.renderMode == RenderMode.ScreenSpaceCamera ? "#ff00aa" : "#ffaa00";
                        string issueDesc = canvas.renderMode == RenderMode.ScreenSpaceCamera
                            ? $"'{canvas.name}' is Screen Space - Camera but has no Camera assigned. It will fail to render."
                            : $"'{canvas.name}' is World Space but lacks an Event Camera. Unity will throw continuous warnings and UI events may fail.";

                        LogDiagnostic("UI & CANVAS OPTIMIZATION", "Missing Event Camera", issueDesc, issueLevel, canvas, () => {
                            Undo.RecordObject(canvas, "Assign Event Camera");
                            Camera eventCam = GameObject.Find("Vixen UI Event Camera")?.GetComponent<Camera>();
                            if (eventCam == null)
                            {
                                GameObject camObj = new GameObject("Vixen UI Event Camera");
                                eventCam = camObj.AddComponent<Camera>();
                                eventCam.clearFlags = CameraClearFlags.Nothing;
                                eventCam.cullingMask = 0;
                                eventCam.useOcclusionCulling = false;
                                eventCam.stereoTargetEye = StereoTargetEyeMask.None;
                                eventCam.enabled = false;
                                Undo.RegisterCreatedObjectUndo(camObj, "Create UI Event Camera");
                            }
                            canvas.worldCamera = eventCam;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(canvas);
                        });
                    }
                }
            }

            foreach (var img in GetCachedObjects<UnityEngine.UI.Image>(true))
                if (img.sprite != null && img.sprite.texture != null) _detectedUITextures.Add(img.sprite.texture);

            foreach (var raw in GetCachedObjects<UnityEngine.UI.RawImage>(true))
                if (raw.texture != null) _detectedUITextures.Add(raw.texture);

            foreach (var txt in GetCachedObjects<TMP_Text>(true))
                if (txt.font != null && txt.font.material != null && txt.font.material.mainTexture != null)
                    _detectedUITextures.Add(txt.font.material.mainTexture);

            foreach (var legacyTxt in GetCachedObjects<UnityEngine.UI.Text>(true))
                if (legacyTxt.font != null && legacyTxt.font.material != null && legacyTxt.font.material.mainTexture != null)
                    _detectedUITextures.Add(legacyTxt.font.material.mainTexture);
        }

        private void AuditExplicitTextComponents()
        {
            if (_targetTMPFont != null)
            {
                var text3DComps = GetCachedObjects<TextMeshPro>(true);
                foreach (var txt3D in text3DComps)
                {
                    if (txt3D.font != _targetTMPFont)
                    {
                        LogDiagnostic("3D WORLD TEXT (TMP)", "Legacy/Mismatched Font Asset", $"'{txt3D.name}' uses '{txt3D.font?.name}'.", "#ffaa00", txt3D, () => {
                            Undo.RecordObject(txt3D, "Update 3D TMP Font");
                            txt3D.font = _targetTMPFont;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(txt3D);
                        });
                    }
                }

                var textUIComps = GetCachedObjects<TextMeshProUGUI>(true);
                foreach (var txtUI in textUIComps)
                {
                    if (txtUI.font != _targetTMPFont)
                    {
                        LogDiagnostic("UI CANVAS TEXT (TMP)", "Legacy/Mismatched Font Asset", $"'{txtUI.name}' uses '{txtUI.font?.name}'.", "#00e5ff", txtUI, () => {
                            Undo.RecordObject(txtUI, "Update Canvas TMP Font");
                            txtUI.font = _targetTMPFont;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(txtUI);
                        });
                    }
                }
            }

            if (_targetLegacyFont != null)
            {
                var legacyTextComps = GetCachedObjects<UnityEngine.UI.Text>(true);
                foreach (var txtLegacy in legacyTextComps)
                {
                    if (txtLegacy.font != _targetLegacyFont)
                    {
                        LogDiagnostic("UI CANVAS TEXT (LEGACY)", "Mismatched Legacy Font", $"'{txtLegacy.name}' uses '{txtLegacy.font?.name}'.", "#00e5ff", txtLegacy, () => {
                            Undo.RecordObject(txtLegacy, "Update Legacy Font");
                            txtLegacy.font = _targetLegacyFont;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(txtLegacy);
                        });
                    }
                }
            }
        }

        private void AuditAudio()
        {
            foreach (var source in GetCachedObjects<AudioSource>(true))
                if (source.clip != null)
                {
                    _detectedAudio.Add(source.clip);
                    if (source.spatialBlend < 1f) LogDiagnostic("AUDIO OPTIMIZATION", "Global 2D Audio", $"'{source.name}' is not spatialized.", "#ffaa00", source.gameObject);
                }

            foreach (var clip in _detectedAudio)
            {
                string path = AssetDatabase.GetAssetPath(clip);
                if (string.IsNullOrEmpty(path)) continue;
                AudioImporter imp = AssetImporter.GetAtPath(path) as AudioImporter;
                if (imp == null) continue;

                if (!imp.forceToMono)
                    LogDiagnostic("AUDIO OPTIMIZATION", "Stereo Files", $"'{clip.name}' taking double RAM. Force Mono?", "#00e5ff", clip, () => {
                        imp.forceToMono = true;
                        imp.SaveAndReimport();
                    });

                if (imp.defaultSampleSettings.loadType == AudioClipLoadType.DecompressOnLoad && clip.length > 5f)
                    LogDiagnostic("AUDIO OPTIMIZATION", "Decompress On Load", $"'{clip.name}' causes loading lag.", "#ff00aa", clip, () => {
                        var settings = imp.defaultSampleSettings;
                        settings.loadType = AudioClipLoadType.CompressedInMemory;
                        imp.defaultSampleSettings = settings;
                        imp.SaveAndReimport();
                    });
            }
        }

        private void AuditUdonPersistence()
        {
            Type playerObjectType = GetTypeSafe("VRC.SDK3.Persistence.VRCPlayerObject");
            if (playerObjectType != null)
            {
                var playerObjects = GetCachedObjects(playerObjectType);
                foreach (var po in playerObjects)
                {
                    var component = (Component)po;
                    var objSync = component.GetComponent<VRC.SDK3.Components.VRCObjectSync>();
                    var udon = component.GetComponent<UdonBehaviour>();

                    if (objSync == null && udon == null)
                    {
                        LogDiagnostic("UDON PERSISTENCE", "Empty Player Object",
                            $"'{component.gameObject.name}' has a VRCPlayerObject component but no VRCObjectSync or UdonBehaviour. It will not persist any data and serves no purpose.",
                            "#ff00aa", component.gameObject);
                    }

                    if (udon != null && udon.SyncMethod == VRC.SDKBase.Networking.SyncType.Continuous)
                    {
                        LogDiagnostic("UDON PERSISTENCE", "Continuous Player Object Sync",
                            $"'{component.gameObject.name}' is a Player Object set to Continuous sync. This will cause extreme bandwidth bloat when instances scale. Set to Manual unless physical transform syncing is strictly required.",
                            "#ffaa00", component.gameObject, () => {
                                Undo.RecordObject(udon, "Set PlayerObject to Manual Sync");
                                udon.SyncMethod = VRC.SDKBase.Networking.SyncType.Manual;
                                PrefabUtility.RecordPrefabInstancePropertyModifications(udon);
                            });
                    }
                }
            }

            Assembly editorAsm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "UdonSharp.Editor");
            Type cacheType = editorAsm?.GetType("UdonSharp.UdonSharpEditorCache");
            var cache = cacheType?.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            var getUasm = cacheType?.GetMethod("GetUASMStr", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            if (getUasm != null && cache != null)
            {
                HashSet<UdonSharpProgramAsset> checkedAssets = new HashSet<UdonSharpProgramAsset>();
                var udonBehaviours = GetCachedObjects<UdonBehaviour>(true);

                foreach (var udon in udonBehaviours)
                {
                    if (udon.programSource is UdonSharpProgramAsset uAsset && !checkedAssets.Contains(uAsset))
                    {
                        checkedAssets.Add(uAsset);
                        string uasm = (string)getUasm.Invoke(cache, new object[] { uAsset });

                        if (!string.IsNullOrEmpty(uasm))
                        {
                            bool usesPlayerData = uasm.Contains("Persistence") && uasm.Contains("PlayerData");
                            UdonProgramShape shape = GetUdonShape(uAsset, cache, getUasm);
                            bool setsEveryFrame = shape != null && shape.PerFrameExterns.Any(x => x.Contains("PlayerData.__Set"));
                            bool usesOnPlayerDataUpdated = uasm.Contains("_onPlayerDataUpdated");
                            bool usesGet = uasm.Contains("PlayerData.__Get");

                            if (usesPlayerData)
                            {
                                if (setsEveryFrame)
                                {
                                    string events = string.Join(", ", shape.PerFrameEvents.Select(UdonEventDisplayName));
                                    LogDiagnostic("UDON PERSISTENCE", "Player Data Saved Every Frame",
                                        $"'{uAsset.name}' can save player data from {events}, which runs every frame. Save only when a value actually changes.",
                                        "#ff00aa", udon.gameObject);
                                }

                                if (usesGet && !usesOnPlayerDataUpdated)
                                {
                                    LogDiagnostic("UDON PERSISTENCE", "Unmonitored PlayerData",
                                        $"'{uAsset.name}' reads PlayerData but doesn't implement OnPlayerDataUpdated. VRChat cloud data can take several seconds to load after joining. This script will likely read null/default data and permanently desync.",
                                        "#00e5ff", udon.gameObject);
                                }
                            }
                        }
                    }
                }
            }
        }

        private void ExecuteSelectedProtocols()
        {
            var actionableDiagnostics = _diagnosticsDb.Where(d => d.IsSelected && d.FixPayload != null).ToList();

            if (actionableDiagnostics.Count == 0)
            {
                EditorUtility.DisplayDialog("VixForge World Engine", "No fixes selected or available.", "OK");
                return;
            }

            if (actionableDiagnostics.Any(d => d.Category == "SHADERS & REPLACER") && _targetReplacementShader == null)
            {
                 if (!EditorUtility.DisplayDialog("VixForge World Engine", "You have selected shaders to replace, but have not set a REPLACEMENT SHADER TARGET. \n\nContinue anyway (skipping shader swaps)?", "CONTINUE", "ABORT")) return;
            }
            else if (!EditorUtility.DisplayDialog("Apply Fixes?", $"Applying {actionableDiagnostics.Count} specific fixes. This may take a moment to reimport assets.\n\nGo ahead?", "APPLY", "CANCEL")) return;

            _pendingMaterialSwaps = new Dictionary<Material, Material>();
            try
            {
                foreach (var diag in actionableDiagnostics)
                {
                    try
                    {
                        diag.FixPayload.Invoke();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[VixForge] A fix failed for '{diag.IssueType}': {ex.Message}");
                    }

                    diag.FixPayload = null;
                    diag.IsSelected = false;
                    diag.OnFixedUIUpdate?.Invoke();
                }
            }
            finally
            {
                var swaps = _pendingMaterialSwaps;
                _pendingMaterialSwaps = null;
                if (swaps != null && swaps.Count > 0)
                {
                    try
                    {
                        SwapMaterialsInLoadedScenes(swaps, "Replace Shaders");
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[VixForge] Moving the scene onto the converted materials failed: {ex.Message}");
                    }
                }

                AssetDatabase.SaveAssets();

                if (_workQueue.Count > 0)
                {
                    StartProcessingQueue();
                }
                else
                {
                    AssetDatabase.Refresh();

                    SaveLookupCache();

                    InitiateFullSystemScan();

                    EditorUtility.DisplayDialog("Done", "Fixes applied.", "OK");
                }
            }
        }

        private class ShaderDropdownItem : AdvancedDropdownItem
        {
            public string fullShaderName;
            public ShaderDropdownItem(string name, string fullName) : base(name)
            {
                fullShaderName = fullName;
            }
        }

        private class ShaderSelectionDropdown : AdvancedDropdown
        {
            private List<string> _validShaders;
            private Action<string> _onItemSelected;

            public ShaderSelectionDropdown(AdvancedDropdownState state, List<string> validShaders, Action<string> onItemSelected) : base(state)
            {
                _validShaders = validShaders;
                _onItemSelected = onItemSelected;
                this.minimumSize = new Vector2(300, 400);
            }

            protected override AdvancedDropdownItem BuildRoot()
            {
                var root = new AdvancedDropdownItem("Valid PBR / Toon Shaders");

                foreach (var shaderName in _validShaders)
                {
                    var splits = shaderName.Split('/');
                    var currentParent = root;

                    for (int i = 0; i < splits.Length; i++)
                    {
                        bool isLeaf = (i == splits.Length - 1);
                        string part = splits[i];

                        var existingChild = currentParent.children.FirstOrDefault(c => c.name == part);

                        if (existingChild == null)
                        {
                            var newItem = isLeaf ? new ShaderDropdownItem(part, shaderName) : new AdvancedDropdownItem(part);
                            currentParent.AddChild(newItem);
                            currentParent = newItem;
                        }
                        else
                        {
                            currentParent = existingChild;
                        }
                    }
                }
                return root;
            }

            protected override void ItemSelected(AdvancedDropdownItem item)
            {
                if (item is ShaderDropdownItem shaderItem)
                {
                    _onItemSelected?.Invoke(shaderItem.fullShaderName);
                }
            }
        }
    }
}
#endif
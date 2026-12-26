#if UNITY_EDITOR && VRC_SDK_VRCSDK3 && !UDON
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using VRC.SDK3.Avatars.Components;

namespace VixenTools.Editor
{
    internal enum TagDriverKind { Toggle, Clip, Sps }

    internal enum TagValueType { Float = 0, Color = 1, Vector = 2, St = 3, Auto = 4 }

    internal sealed class TagDriver
    {
        public GameObject Avatar;
        public TagDriverKind Kind;
        public string Label;
        public string GroupKey;
        public UnityEngine.Object Source;
        public string Property;
        public bool AffectAllMeshes;
        public List<Renderer> Renderers;
        public bool HasValue;
        public TagValueType ValueType;
        public float Value;
        public Vector4 Vector;
        public Color Color;
        public bool IsSlider;
    }

    internal sealed class TagEntry
    {
        public Material Material;
        public string Property;
        public string TagValue;
        public readonly List<TagDriver> Drivers = new List<TagDriver>();
        public bool OnlyNoOps;
        public bool Unused => Drivers.Count == 0;
        public bool Flagged => Unused || OnlyNoOps;
    }

    internal sealed class MaterialAudit
    {
        public Material Material;
        public bool Locked;
        public bool VixForge;
        public readonly List<TagEntry> Tags = new List<TagEntry>();
        public readonly List<GameObject> Avatars = new List<GameObject>();
        public readonly List<Renderer> Renderers = new List<Renderer>();
        public readonly List<TagDriver> Blocked = new List<TagDriver>();
    }

    internal sealed class NoOpToggle
    {
        public TagDriver Driver;
        public int Slots;
        public int Materials;
    }

    internal sealed class AllMeshesCost
    {
        public TagDriver Driver;
        public int Renderers;
        public int RenderersWithProperty;
        public int Bindings;
    }

    internal sealed class SharedPropertyLayers
    {
        public string Property;
        public readonly List<string> Toggles = new List<string>();
    }

    internal sealed class SharedRenderer
    {
        public Renderer Renderer;
        public readonly List<Material> Materials = new List<Material>();
        public readonly List<string> Toggles = new List<string>();
    }

    internal sealed class TagScanResult
    {
        public GameObject Avatar;
        public readonly List<GameObject> SceneAvatars = new List<GameObject>();
        public readonly List<MaterialAudit> Materials = new List<MaterialAudit>();
        public readonly List<TagDriver> Drivers = new List<TagDriver>();
        public readonly List<NoOpToggle> NoOps = new List<NoOpToggle>();
        public readonly List<AllMeshesCost> AllMeshes = new List<AllMeshesCost>();
        public readonly List<SharedPropertyLayers> SharedProperties = new List<SharedPropertyLayers>();
        public readonly List<SharedRenderer> SharedRenderers = new List<SharedRenderer>();
        public int TagCount => Materials.Sum(m => m.Tags.Count);
        public int UnusedCount => Materials.Sum(m => m.Tags.Count(t => t.Unused));
        public int NoOpTagCount => Materials.Sum(m => m.Tags.Count(t => t.OnlyNoOps));
    }

    internal static class AnimatedTagScanner
    {
        public const string LockedPrefix = "Hidden/Locked/";
        public const string AnimatedSuffix = "Animated";

        private sealed class AvatarData
        {
            public GameObject Root;
            public Renderer[] Renderers;
            public readonly Dictionary<Renderer, HashSet<Material>> Possible = new Dictionary<Renderer, HashSet<Material>>();
            public readonly HashSet<Material> LooseSwaps = new HashSet<Material>();
            public readonly HashSet<Material> AllMaterials = new HashSet<Material>();
            public readonly List<TagDriver> Drivers = new List<TagDriver>();
            public bool HasSps;
        }

        public static TagScanResult Scan(GameObject avatarRoot)
        {
            var result = new TagScanResult { Avatar = avatarRoot };
            if (avatarRoot == null) return result;
            s_saved.Clear();

            var roots = FindSceneAvatars();
            if (!roots.Contains(avatarRoot)) roots.Insert(0, avatarRoot);
            result.SceneAvatars.AddRange(roots);

            var data = roots.Select(Collect).ToList();
            var target = data.First(d => d.Root == avatarRoot);
            result.Drivers.AddRange(target.Drivers);

            foreach (var mat in target.AllMaterials.Where(IsThryFamily).OrderBy(m => m.name, StringComparer.OrdinalIgnoreCase))
            {
                var audit = new MaterialAudit
                {
                    Material = mat,
                    Locked = IsLocked(mat),
                    VixForge = IsVixForge(mat)
                };
                audit.Avatars.AddRange(data.Where(d => d.AllMaterials.Contains(mat)).Select(d => d.Root));
                audit.Renderers.AddRange(target.Renderers.Where(r => target.Possible[r].Contains(mat)));

                foreach (var kv in ReadAnimatedTags(mat))
                {
                    var entry = new TagEntry { Material = mat, Property = kv.Key, TagValue = kv.Value };
                    foreach (var d in data)
                        foreach (var driver in d.Drivers)
                            if (Matches(driver.Property, kv.Key, kv.Value) && Reaches(d, driver, mat))
                                entry.Drivers.Add(driver);
                    if (kv.Key.StartsWith("_SPS_", StringComparison.Ordinal) && data.Any(d => d.HasSps && d.AllMaterials.Contains(mat)))
                        entry.Drivers.Add(new TagDriver { Avatar = target.Root, Kind = TagDriverKind.Sps, Label = "VRCFury SPS", Property = kv.Key, GroupKey = "sps" });
                    entry.OnlyNoOps = entry.Drivers.Count > 0 && entry.Drivers.All(dr => dr.HasValue && IsNoOpOn(dr, mat, kv.Key));
                    audit.Tags.Add(entry);
                }

                foreach (var driver in target.Drivers)
                {
                    if (driver.Kind != TagDriverKind.Toggle || !Reaches(target, driver, mat)) continue;
                    if (!HasProp(mat, driver.Property)) continue;
                    if (!string.IsNullOrEmpty(mat.GetTag(driver.Property + AnimatedSuffix, false, ""))) continue;
                    audit.Blocked.Add(driver);
                }

                result.Materials.Add(audit);
            }

            BuildToggleLint(target, result);
            return result;
        }

        public static List<GameObject> FindSceneAvatars()
        {
            var list = new List<GameObject>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
                foreach (var go in scene.GetRootGameObjects())
                    foreach (var desc in go.GetComponentsInChildren<VRCAvatarDescriptor>(true))
                        if (desc != null && !list.Contains(desc.gameObject)) list.Add(desc.gameObject);
            }
            return list;
        }

        public static bool IsThryFamily(Material m)
        {
            if (m == null || m.shader == null) return false;
            var s = m.shader;
            if (s.name.StartsWith(LockedPrefix, StringComparison.Ordinal)) return true;
            return s.FindPropertyIndex("shader_is_using_thry_editor") >= 0
                || s.FindPropertyIndex("shader_is_using_vixforge_editor") >= 0
                || s.FindPropertyIndex("_ShaderOptimizerEnabled") >= 0;
        }

        public static bool IsLocked(Material m)
        {
            return m != null && m.shader != null && m.shader.name.StartsWith(LockedPrefix, StringComparison.Ordinal);
        }

        public static bool IsVixForge(Material m)
        {
            if (m == null || m.shader == null) return false;
            if (m.shader.FindPropertyIndex("shader_is_using_vixforge_editor") >= 0) return true;
            string original = m.GetTag("OriginalShader", false, "");
            if (original.Length == 0 && IsLocked(m)) original = m.shader.name;
            return original.IndexOf("VixForge", StringComparison.OrdinalIgnoreCase) >= 0
                || original.IndexOf("VixenWear", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static Dictionary<string, string> ReadAnimatedTags(Material mat)
        {
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            var so = new SerializedObject(mat);
            var map = so.FindProperty("stringTagMap");
            if (map != null && map.isArray)
            {
                for (int i = 0; i < map.arraySize; i++)
                {
                    var pair = map.GetArrayElementAtIndex(i);
                    var key = pair.FindPropertyRelative("first");
                    var val = pair.FindPropertyRelative("second");
                    if (key == null || val == null) continue;
                    AddTag(tags, key.stringValue, val.stringValue);
                }
            }
            if (mat.shader != null)
            {
                int count = mat.shader.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    string name = mat.shader.GetPropertyName(i);
                    if (tags.ContainsKey(name)) continue;
                    string val = mat.GetTag(name + AnimatedSuffix, false, "");
                    if (!string.IsNullOrEmpty(val)) tags[name] = val;
                }
            }
            return tags;
        }

        private static void AddTag(Dictionary<string, string> tags, string key, string value)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value)) return;
            if (!key.EndsWith(AnimatedSuffix, StringComparison.Ordinal) || key.Length <= AnimatedSuffix.Length) return;
            string prop = key.Substring(0, key.Length - AnimatedSuffix.Length);
            if (!prop.StartsWith("_", StringComparison.Ordinal)) return;
            tags[prop] = value;
        }

        public static bool Matches(string driverProp, string tagProp, string tagValue)
        {
            if (string.IsNullOrEmpty(driverProp)) return false;
            if (driverProp == tagProp) return true;
            return tagValue == "2" && driverProp.StartsWith(tagProp + "_", StringComparison.Ordinal);
        }

        private static bool Reaches(AvatarData d, TagDriver driver, Material mat)
        {
            if (driver.Renderers == null && d.LooseSwaps.Contains(mat)) return true;
            var renderers = driver.Renderers ?? (IEnumerable<Renderer>)d.Renderers;
            foreach (var r in renderers)
            {
                if (r == null) continue;
                if (d.Possible.TryGetValue(r, out var set) && set.Contains(mat)) return true;
            }
            return false;
        }

        private static IEnumerable<Material> ReachedMaterials(AvatarData d, TagDriver driver)
        {
            var seen = new HashSet<Material>();
            var renderers = driver.Renderers ?? (IEnumerable<Renderer>)d.Renderers;
            foreach (var r in renderers)
            {
                if (r == null || !d.Possible.TryGetValue(r, out var set)) continue;
                foreach (var m in set) if (m != null && seen.Add(m)) yield return m;
            }
        }

        public static bool HasProp(Material m, string prop)
        {
            if (m == null || string.IsNullOrEmpty(prop)) return false;
            return m.HasProperty(prop) || TryReadSaved(m, prop, out _, out _);
        }

        private static readonly Dictionary<Material, Dictionary<string, KeyValuePair<Vector4, bool>>> s_saved =
            new Dictionary<Material, Dictionary<string, KeyValuePair<Vector4, bool>>>();

        private static bool TryReadSaved(Material m, string prop, out Vector4 value, out bool isFloat)
        {
            value = Vector4.zero;
            isFloat = false;
            if (!s_saved.TryGetValue(m, out var saved))
            {
                saved = new Dictionary<string, KeyValuePair<Vector4, bool>>(StringComparer.Ordinal);
                var so = new SerializedObject(m);
                var floats = so.FindProperty("m_SavedProperties.m_Floats");
                if (floats != null && floats.isArray)
                {
                    for (int i = 0; i < floats.arraySize; i++)
                    {
                        var pair = floats.GetArrayElementAtIndex(i);
                        string key = pair.FindPropertyRelative("first")?.stringValue;
                        var second = pair.FindPropertyRelative("second");
                        if (string.IsNullOrEmpty(key) || second == null) continue;
                        saved[key] = new KeyValuePair<Vector4, bool>(new Vector4(second.floatValue, 0, 0, 0), true);
                    }
                }
                var colors = so.FindProperty("m_SavedProperties.m_Colors");
                if (colors != null && colors.isArray)
                {
                    for (int i = 0; i < colors.arraySize; i++)
                    {
                        var pair = colors.GetArrayElementAtIndex(i);
                        string key = pair.FindPropertyRelative("first")?.stringValue;
                        var second = pair.FindPropertyRelative("second");
                        if (string.IsNullOrEmpty(key) || second == null) continue;
                        Color c = second.colorValue;
                        saved[key] = new KeyValuePair<Vector4, bool>(new Vector4(c.r, c.g, c.b, c.a), false);
                    }
                }
                s_saved[m] = saved;
            }
            if (!saved.TryGetValue(prop, out var hit)) return false;
            value = hit.Key;
            isFloat = hit.Value;
            return true;
        }

        public static bool IsNoOpOn(TagDriver driver, Material m, string baseProp)
        {
            if (!driver.HasValue || m == null) return false;
            string prop = HasProp(m, driver.Property) ? driver.Property : baseProp;
            Vector4 current;
            bool isFloat;
            if (m.HasProperty(prop))
            {
                var type = PropertyType(m, prop);
                if (type == null || type == ShaderPropertyType.Texture) return false;
                isFloat = type == ShaderPropertyType.Float || type == ShaderPropertyType.Range;
                if (isFloat) current = new Vector4(m.GetFloat(prop), 0, 0, 0);
                else if (type == ShaderPropertyType.Color) { Color c = m.GetColor(prop); current = new Vector4(c.r, c.g, c.b, c.a); }
                else current = m.GetVector(prop);
            }
            else if (!TryReadSaved(m, prop, out current, out isFloat)) return false;

            TagValueType vt = driver.ValueType;
            if (vt == TagValueType.Auto) vt = isFloat ? TagValueType.Float : TagValueType.Vector;
            switch (vt)
            {
                case TagValueType.Float:
                    return isFloat && Mathf.Abs(current.x - driver.Value) < 1e-4f;
                case TagValueType.Color:
                    return !isFloat && Near(current, new Vector4(driver.Color.r, driver.Color.g, driver.Color.b, driver.Color.a));
                case TagValueType.Vector:
                    return !isFloat && Near(current, driver.Vector);
                default:
                    return false;
            }
        }

        private static bool Near(Vector4 a, Vector4 b)
        {
            return Mathf.Abs(a.x - b.x) < 1e-4f && Mathf.Abs(a.y - b.y) < 1e-4f && Mathf.Abs(a.z - b.z) < 1e-4f && Mathf.Abs(a.w - b.w) < 1e-4f;
        }

        private static ShaderPropertyType? PropertyType(Material m, string prop)
        {
            if (m.shader == null) return null;
            int i = m.shader.FindPropertyIndex(prop);
            if (i < 0) return null;
            return m.shader.GetPropertyType(i);
        }

        private static AvatarData Collect(GameObject root)
        {
            var d = new AvatarData { Root = root };
            d.Renderers = root.GetComponentsInChildren<Renderer>(true);
            foreach (var r in d.Renderers)
            {
                var set = new HashSet<Material>();
                foreach (var m in r.sharedMaterials) if (m != null) set.Add(m);
                d.Possible[r] = set;
            }

            var clips = new Dictionary<AnimationClip, HashSet<GameObject>>();
            void AddClip(AnimationClip clip, params GameObject[] clipRoots)
            {
                if (clip == null) return;
                if (!clips.TryGetValue(clip, out var set)) clips[clip] = set = new HashSet<GameObject>();
                foreach (var g in clipRoots) if (g != null) set.Add(g);
            }
            void AddMotion(Motion motion, GameObject[] clipRoots, int depth)
            {
                if (motion == null || depth > 16) return;
                if (motion is AnimationClip c) AddClip(c, clipRoots);
                else if (motion is BlendTree tree)
                    foreach (var child in tree.children) AddMotion(child.motion, clipRoots, depth + 1);
            }
            void AddController(RuntimeAnimatorController rac, GameObject[] clipRoots)
            {
                if (rac == null) return;
                foreach (var c in rac.animationClips) AddClip(c, clipRoots);
            }

            foreach (var anim in root.GetComponentsInChildren<Animator>(true))
                AddController(anim.runtimeAnimatorController, new[] { anim.gameObject, root });

            var desc = root.GetComponent<VRCAvatarDescriptor>();
            if (desc != null)
            {
                var none = new VRCAvatarDescriptor.CustomAnimLayer[0];
                foreach (var layer in (desc.baseAnimationLayers ?? none).Concat(desc.specialAnimationLayers ?? none))
                    if (!layer.isDefault) AddController(layer.animatorController, new[] { root });
            }

            foreach (var mono in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mono == null) continue;
                var type = mono.GetType();
                bool fury = (type.FullName ?? type.Name).IndexOf("VRCFury", StringComparison.Ordinal) >= 0;
                bool ma = type.Namespace != null && type.Namespace.StartsWith("nadena.dev.modular_avatar", StringComparison.Ordinal);
                if (!fury && !ma) continue;
                if (type.Name == "VRCFuryHapticPlug") d.HasSps = true;
                WalkComponent(d, mono, fury, AddClip, AddMotion, AddController);
            }

            foreach (var kv in clips) ReadClip(d, kv.Key, kv.Value.ToArray());

            foreach (var set in d.Possible.Values) d.AllMaterials.UnionWith(set);
            d.AllMaterials.UnionWith(d.LooseSwaps);
            return d;
        }

        private static void WalkComponent(AvatarData d, MonoBehaviour comp, bool fury,
            Action<AnimationClip, GameObject[]> addClip, Action<Motion, GameObject[], int> addMotion,
            Action<RuntimeAnimatorController, GameObject[]> addController)
        {
            var so = new SerializedObject(comp);
            GameObject overrideRoot = null;
            string featureType = "";
            string label = comp.gameObject.name;
            bool slider = false;
            var content = so.FindProperty("content");
            if (fury && content != null && content.propertyType == SerializedPropertyType.ManagedReference)
            {
                featureType = ShortType(content.managedReferenceFullTypename);
                var nameProp = so.FindProperty("content.name");
                if (featureType == "Toggle" && nameProp != null && !string.IsNullOrEmpty(nameProp.stringValue)) label = nameProp.stringValue;
                else if (featureType.Length > 0) label = $"{comp.gameObject.name} ({featureType})";
                slider = so.FindProperty("content.slider")?.boolValue ?? false;
                overrideRoot = so.FindProperty("content.rootObjOverride")?.objectReferenceValue as GameObject;
            }
            var clipRoots = new[] { comp.gameObject, d.Root, overrideRoot }.Where(g => g != null).ToArray();
            string groupKey = comp.GetInstanceID().ToString();

            var it = so.GetIterator();
            bool enter = true;
            while (it.Next(enter))
            {
                enter = true;
                if (it.propertyType == SerializedPropertyType.ManagedReference && fury)
                {
                    string t = ShortType(it.managedReferenceFullTypename);
                    if (t == "MaterialPropertyAction") ReadPropertyAction(d, comp, it, label, groupKey, slider);
                    else if (t == "MaterialAction") ReadSwapAction(d, it);
                }
                else if (it.propertyType == SerializedPropertyType.ObjectReference)
                {
                    var obj = it.objectReferenceValue;
                    if (obj is AnimationClip clip) addClip(clip, clipRoots);
                    else if (obj is RuntimeAnimatorController rac) addController(rac, clipRoots);
                    else if (obj is Motion motion) addMotion(motion, clipRoots, 0);
                    else if (obj is Material mat && fury) d.LooseSwaps.Add(mat);
                }
            }
        }

        private static string ShortType(string fullTypename)
        {
            if (string.IsNullOrEmpty(fullTypename)) return "";
            int space = fullTypename.LastIndexOf(' ');
            string t = space >= 0 ? fullTypename.Substring(space + 1) : fullTypename;
            int dot = t.LastIndexOfAny(new[] { '.', '/', '+' });
            return dot >= 0 ? t.Substring(dot + 1) : t;
        }

        private static void ReadPropertyAction(AvatarData d, MonoBehaviour comp, SerializedProperty action, string label, string groupKey, bool slider)
        {
            string prop = action.FindPropertyRelative("propertyName")?.stringValue;
            if (string.IsNullOrEmpty(prop) || prop.Contains(".")) return;
            bool all = action.FindPropertyRelative("affectAllMeshes")?.boolValue ?? false;
            List<Renderer> renderers;
            if (all) renderers = null;
            else
            {
                var go = action.FindPropertyRelative("renderer2")?.objectReferenceValue as GameObject;
                var r = go != null ? go.GetComponent<Renderer>() : null;
                renderers = new List<Renderer>();
                if (r != null) renderers.Add(r);
            }
            var typeProp = action.FindPropertyRelative("propertyType");
            var driver = new TagDriver
            {
                Avatar = d.Root,
                Kind = TagDriverKind.Toggle,
                Label = label,
                GroupKey = groupKey,
                Source = comp,
                Property = prop,
                AffectAllMeshes = all,
                Renderers = renderers,
                HasValue = true,
                ValueType = typeProp != null ? (TagValueType)Mathf.Clamp(typeProp.enumValueIndex, 0, 4) : TagValueType.Auto,
                Value = action.FindPropertyRelative("value")?.floatValue ?? 0f,
                Vector = action.FindPropertyRelative("valueVector")?.vector4Value ?? Vector4.zero,
                Color = action.FindPropertyRelative("valueColor")?.colorValue ?? Color.white,
                IsSlider = slider
            };
            d.Drivers.Add(driver);
        }

        private static void ReadSwapAction(AvatarData d, SerializedProperty action)
        {
            var renderer = action.FindPropertyRelative("renderer")?.objectReferenceValue as Renderer;
            Material mat = null;
            var matProp = action.FindPropertyRelative("mat");
            if (matProp != null)
            {
                var end = matProp.GetEndProperty();
                var child = matProp.Copy();
                bool enter = true;
                while (child.Next(enter) && !SerializedProperty.EqualContents(child, end))
                {
                    enter = true;
                    if (child.propertyType == SerializedPropertyType.ObjectReference && child.objectReferenceValue is Material m) { mat = m; break; }
                }
            }
            if (mat == null) return;
            if (renderer != null && d.Possible.TryGetValue(renderer, out var set)) set.Add(mat);
            else d.LooseSwaps.Add(mat);
        }

        private static void ReadClip(AvatarData d, AnimationClip clip, GameObject[] clipRoots)
        {
            var byProp = new Dictionary<string, TagDriver>(StringComparer.Ordinal);
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
            {
                if (b.type == null || !typeof(Renderer).IsAssignableFrom(b.type)) continue;
                if (!b.propertyName.StartsWith("material.", StringComparison.Ordinal)) continue;
                string prop = b.propertyName.Substring("material.".Length);
                int dot = prop.IndexOf('.');
                if (dot >= 0) prop = prop.Substring(0, dot);
                if (prop.Length == 0) continue;

                var resolved = Resolve(clipRoots, b.path, b.type);
                if (!byProp.TryGetValue(prop, out var driver))
                {
                    driver = new TagDriver
                    {
                        Avatar = d.Root,
                        Kind = TagDriverKind.Clip,
                        Label = clip.name,
                        GroupKey = "clip:" + clip.GetInstanceID(),
                        Source = clip,
                        Property = prop,
                        Renderers = new List<Renderer>()
                    };
                    byProp[prop] = driver;
                }
                if (resolved.Count == 0) driver.Renderers = null;
                else if (driver.Renderers != null) foreach (var r in resolved) if (!driver.Renderers.Contains(r)) driver.Renderers.Add(r);
            }
            d.Drivers.AddRange(byProp.Values);

            foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                if (b.type == null || !typeof(Renderer).IsAssignableFrom(b.type)) continue;
                if (!b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal)) continue;
                var resolved = Resolve(clipRoots, b.path, b.type);
                var frames = AnimationUtility.GetObjectReferenceCurve(clip, b);
                if (frames == null) continue;
                foreach (var f in frames)
                {
                    if (!(f.value is Material m)) continue;
                    if (resolved.Count == 0) d.LooseSwaps.Add(m);
                    else foreach (var r in resolved) if (d.Possible.TryGetValue(r, out var set)) set.Add(m);
                }
            }
        }

        private static List<Renderer> Resolve(GameObject[] clipRoots, string path, Type type)
        {
            var list = new List<Renderer>();
            foreach (var root in clipRoots)
            {
                if (root == null) continue;
                var t = string.IsNullOrEmpty(path) ? root.transform : root.transform.Find(path);
                if (t == null) continue;
                var r = t.GetComponent(type) as Renderer;
                if (r != null && !list.Contains(r)) list.Add(r);
            }
            return list;
        }

        private static int Components(TagDriver driver, Material sample)
        {
            var vt = driver.ValueType;
            if (vt == TagValueType.Auto && sample != null)
            {
                var t = PropertyType(sample, driver.Property);
                if (t == ShaderPropertyType.Float || t == ShaderPropertyType.Range) return 1;
                if (t != null) return 4;
                return 1;
            }
            return vt == TagValueType.Float ? 1 : 4;
        }

        private static void BuildToggleLint(AvatarData target, TagScanResult result)
        {
            foreach (var driver in target.Drivers)
            {
                if (driver.Kind != TagDriverKind.Toggle || !driver.HasValue) continue;
                var reached = ReachedMaterials(target, driver).Where(m => HasProp(m, driver.Property)).ToList();
                if (reached.Count == 0 || !reached.All(m => IsNoOpOn(driver, m, driver.Property))) continue;
                var set = new HashSet<Material>(reached);
                var renderers = driver.Renderers ?? (IEnumerable<Renderer>)target.Renderers;
                int slots = renderers.Where(r => r != null).Sum(r => r.sharedMaterials.Count(m => m != null && set.Contains(m)));
                result.NoOps.Add(new NoOpToggle { Driver = driver, Slots = slots, Materials = reached.Count });
            }

            foreach (var driver in target.Drivers)
            {
                if (driver.Kind != TagDriverKind.Toggle || !driver.AffectAllMeshes) continue;
                int with = target.Renderers.Count(r => target.Possible[r].Any(m => HasProp(m, driver.Property)));
                var sample = target.AllMaterials.FirstOrDefault(m => m != null && m.HasProperty(driver.Property));
                result.AllMeshes.Add(new AllMeshesCost
                {
                    Driver = driver,
                    Renderers = target.Renderers.Length,
                    RenderersWithProperty = with,
                    Bindings = target.Renderers.Length * Components(driver, sample)
                });
            }
            result.AllMeshes.Sort((a, b) => b.Bindings.CompareTo(a.Bindings));

            foreach (var g in target.Drivers.Where(x => x.Kind == TagDriverKind.Toggle).GroupBy(x => x.Property))
            {
                var toggles = g.GroupBy(x => x.GroupKey).Select(x => x.First().Label).ToList();
                if (toggles.Count < 2) continue;
                var shared = new SharedPropertyLayers { Property = g.Key };
                shared.Toggles.AddRange(toggles);
                result.SharedProperties.Add(shared);
            }
            result.SharedProperties.Sort((a, b) => b.Toggles.Count.CompareTo(a.Toggles.Count));

            foreach (var r in target.Renderers)
            {
                var mats = r.sharedMaterials.Where(m => m != null && IsThryFamily(m)).Distinct().ToList();
                if (mats.Count < 2) continue;
                var toggles = target.Drivers
                    .Where(x => x.Kind == TagDriverKind.Toggle && (x.Renderers == null || x.Renderers.Contains(r)))
                    .Where(x => mats.Any(m => HasProp(m, x.Property)))
                    .Select(x => x.Label).Distinct().ToList();
                if (toggles.Count == 0) continue;
                var shared = new SharedRenderer { Renderer = r };
                shared.Materials.AddRange(mats);
                shared.Toggles.AddRange(toggles);
                result.SharedRenderers.Add(shared);
            }
        }
    }
}
#endif

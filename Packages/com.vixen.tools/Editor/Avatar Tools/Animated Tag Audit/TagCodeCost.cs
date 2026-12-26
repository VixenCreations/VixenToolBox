#if UNITY_EDITOR && VRC_SDK_VRCSDK3 && !UDON
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace VixenTools.Editor
{
    internal sealed class TagCostGroup
    {
        public string Label;
        public readonly List<string> Properties = new List<string>();
        public int Instructions = -1;
        public string Error;
    }

    internal sealed class TagCostResult
    {
        public Material Material;
        public int WithAll = -1;
        public int WithNone = -1;
        public readonly List<TagCostGroup> Groups = new List<TagCostGroup>();
        public string Error;
        public string PassName;
        public long LockMs;
        public long CompileMs;
        public int Kept => WithAll >= 0 && WithNone >= 0 ? Math.Max(0, WithAll - WithNone) : -1;
    }

    internal static class TagCodeCost
    {
        public const string CopyFolder = "Assets/VixenTools/Tag Cost Copies";
        private const string LockerType = "VixForgeEditor.ShaderOptimizer";
        private const string FallbackShaderRoot = "Assets/VixenTools/OptimizedShaders";

        private static MethodInfo s_setLocked;
        private static string s_shaderRoot;
        private static bool s_looked;

        public static bool LockerAvailable
        {
            get { Find(); return s_setLocked != null; }
        }

        public static bool CompilerAvailable => Application.platform == RuntimePlatform.WindowsEditor;

        private static void Find()
        {
            if (s_looked) return;
            s_looked = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t;
                try { t = asm.GetType(LockerType, false); }
                catch { continue; }
                if (t == null) continue;
                s_setLocked = t.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "SetLockedForAllMaterials" && m.GetParameters().Length == 6
                        && m.GetParameters()[1].ParameterType == typeof(int));
                var root = t.GetField("OptimizedShaderRoot", BindingFlags.Public | BindingFlags.Static);
                s_shaderRoot = root?.GetValue(null) as string;
                break;
            }
            if (string.IsNullOrEmpty(s_shaderRoot)) s_shaderRoot = FallbackShaderRoot;
        }

        public static List<TagCostGroup> GroupsFor(MaterialAudit audit)
        {
            var labels = new List<string>();
            var byLabel = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var unused = new TagCostGroup { Label = "Nothing drives these" };
            foreach (var tag in audit.Tags)
            {
                if (tag.Unused) { unused.Properties.Add(tag.Property); continue; }
                foreach (var label in tag.Drivers.Select(d => d.Label).Distinct())
                {
                    if (!byLabel.TryGetValue(label, out var props))
                    {
                        props = new List<string>();
                        byLabel[label] = props;
                        labels.Add(label);
                    }
                    if (!props.Contains(tag.Property)) props.Add(tag.Property);
                }
            }

            var groups = new List<TagCostGroup>();
            foreach (var same in labels.GroupBy(l => string.Join("|", byLabel[l].OrderBy(p => p, StringComparer.Ordinal))))
            {
                var names = same.ToList();
                var g = new TagCostGroup
                {
                    Label = names.Count <= 2 ? string.Join(", ", names) : $"{names[0]} and {names.Count - 1} more"
                };
                g.Properties.AddRange(byLabel[names[0]]);
                groups.Add(g);
            }
            if (unused.Properties.Count > 0) groups.Insert(0, unused);
            return groups;
        }

        public static List<TagCostResult> MeasureAll(IList<MaterialAudit> audits)
        {
            var results = new List<TagCostResult>();
            s_cancelled = false;
            s_prefix = "";
            try
            {
                for (int i = 0; i < audits.Count && !s_cancelled; i++)
                {
                    s_prefix = $"{i + 1}/{audits.Count} {audits[i].Material.name}: ";
                    results.Add(Measure(audits[i], false));
                }
            }
            finally
            {
                s_prefix = null;
                EditorUtility.ClearProgressBar();
            }
            results.Sort((a, b) => b.Kept.CompareTo(a.Kept));
            return results;
        }

        private static string s_prefix;
        private static bool s_cancelled;

        private static void Bar(string info, float progress)
        {
            if (s_prefix == null) EditorUtility.DisplayProgressBar("Measuring tag cost", info, progress);
            else if (EditorUtility.DisplayCancelableProgressBar("Measuring tag cost", s_prefix + info, progress)) s_cancelled = true;
        }

        public static TagCostResult Measure(MaterialAudit audit, bool groups = true)
        {
            var result = new TagCostResult { Material = audit.Material };
            Find();
            if (s_setLocked == null) { result.Error = "The VixForge locker isn't installed in this project."; return result; }
            if (!CompilerAvailable) { result.Error = "Measuring needs the Windows editor, because it compiles for DirectX 11."; return result; }
            string srcPath = AssetDatabase.GetAssetPath(audit.Material);
            if (string.IsNullOrEmpty(srcPath) || !srcPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
            { result.Error = "This material isn't saved as its own .mat file, so it can't be copied."; return result; }

            if (groups) result.Groups.AddRange(GroupsFor(audit));
            var allProps = audit.Tags.Select(t => t.Property).ToList();
            var variants = new List<List<string>> { new List<string>(), allProps };
            variants.AddRange(result.Groups.Select(g => g.Properties));

            var copies = new List<Material>();
            var paths = new List<string>();
            try
            {
                EnsureFolder(CopyFolder);
                for (int i = 0; i < variants.Count; i++)
                {
                    Bar($"Copying {audit.Material.name} ({i + 1}/{variants.Count})", 0.1f * i / variants.Count);
                    string path = AssetDatabase.GenerateUniqueAssetPath($"{CopyFolder}/TagCost_{Clean(audit.Material.name)}_{i}.mat");
                    if (!AssetDatabase.CopyAsset(srcPath, path)) { result.Error = "Unity couldn't copy the material."; return result; }
                    var copy = AssetDatabase.LoadAssetAtPath<Material>(path);
                    paths.Add(path);
                    copies.Add(copy);
                    if (!PrepareCopy(copy, variants[i], path)) { result.Error = "The material's original shader wasn't found, so the copy couldn't be unlocked."; return result; }
                }
                foreach (var copy in copies) AssetDatabase.SaveAssetIfDirty(copy);

                Bar("Locking the copies", 0.2f);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                s_setLocked.Invoke(null, new object[] { copies, 1, false, false, false, null });
                result.LockMs = clock.ElapsedMilliseconds;
                clock.Restart();

                for (int i = 0; i < copies.Count; i++)
                {
                    Bar($"Compiling copy {i + 1} of {copies.Count}", 0.3f + 0.65f * i / copies.Count);
                    int count = Compile(copies[i], out string pass, out string error);
                    if (pass != null) result.PassName = pass;
                    if (i == 0) { result.WithAll = count; if (count < 0) result.Error = error; }
                    else if (i == 1) result.WithNone = count;
                    else { result.Groups[i - 2].Instructions = count; result.Groups[i - 2].Error = count < 0 ? error : null; }
                }
                result.CompileMs = clock.ElapsedMilliseconds;
            }
            catch (Exception e)
            {
                result.Error = (e.InnerException ?? e).Message;
            }
            finally
            {
                Bar("Removing the copies", 0.97f);
                Cleanup(copies, paths);
                if (s_prefix == null) EditorUtility.ClearProgressBar();
            }
            return result;
        }

        private static bool PrepareCopy(Material copy, List<string> clear, string path)
        {
            if (AnimatedTagScanner.IsLocked(copy))
            {
                Shader original = null;
                string guid = copy.GetTag("OriginalShaderGUID", false, "");
                if (!string.IsNullOrEmpty(guid)) original = AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid));
                if (original == null) original = Shader.Find(copy.GetTag("OriginalShader", false, ""));
                if (original == null) return false;
                string keywords = copy.GetTag("OriginalKeywords", false, "");
                int queue = copy.renderQueue;
                copy.shader = original;
                copy.renderQueue = queue;
                copy.shaderKeywords = keywords.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (copy.HasProperty("_ShaderOptimizerEnabled")) copy.SetFloat("_ShaderOptimizerEnabled", 0f);
                copy.SetOverrideTag("OriginalShader", "");
                copy.SetOverrideTag("OriginalShaderGUID", "");
                copy.SetOverrideTag("OriginalKeywords", "");
            }
            copy.SetOverrideTag("AllLockedGUIDS", "");
            copy.SetOverrideTag("GrabPass7", "TagCost_" + AssetDatabase.AssetPathToGUID(path));
            foreach (var prop in clear) copy.SetOverrideTag(prop + AnimatedTagScanner.AnimatedSuffix, "");
            EditorUtility.SetDirty(copy);
            return true;
        }

        private static int Compile(Material m, out string passName, out string error)
        {
            passName = null;
            error = null;
            var shader = m.shader;
            if (shader == null || !AnimatedTagScanner.IsLocked(m)) { error = "The copy didn't lock."; return -1; }
            var data = ShaderUtil.GetShaderData(shader);
            if (data == null || data.SubshaderCount == 0) { error = "Unity couldn't read the locked shader."; return -1; }
            var sub = data.GetSubshader(0);
            var keywords = m.shaderKeywords.Where(k => !string.IsNullOrEmpty(k)).Concat(new[] { "DIRECTIONAL" }).Distinct().ToArray();
            var names = new List<string>();
            int total = 0;
            for (int p = 0; p < sub.PassCount; p++)
            {
                var pass = sub.GetPass(p);
                if (!string.Equals(pass.FindTagValue(new ShaderTagId("LightMode")).name, "ForwardBase", StringComparison.OrdinalIgnoreCase)) continue;
                var info = pass.CompileVariant(ShaderType.Fragment, keywords, ShaderCompilerPlatform.D3D, BuildTarget.StandaloneWindows64);
                if (!info.Success)
                {
                    string first = (info.Messages ?? new ShaderMessage[0])
                        .Where(x => x.severity == ShaderCompilerMessageSeverity.Error)
                        .Select(x => x.message).FirstOrDefault();
                    error = string.IsNullOrEmpty(first) ? "The locked shader didn't compile." : first;
                    return -1;
                }
                int count = InstructionCount(info.ShaderData);
                if (count < 0) { error = "Unity's compiled data had no size in it."; return -1; }
                total += count;
                names.Add(string.IsNullOrEmpty(pass.Name) ? $"pass {p}" : pass.Name);
            }
            if (names.Count == 0) { error = "The locked shader has no ForwardBase pass."; return -1; }
            passName = "ForwardBase: " + string.Join(" + ", names);
            return total;
        }

        public static int InstructionCount(byte[] data)
        {
            if (data == null) return -1;
            for (int i = 0; i + 32 <= data.Length; i++)
            {
                if (data[i] != 'D' || data[i + 1] != 'X' || data[i + 2] != 'B' || data[i + 3] != 'C') continue;
                int chunks = BitConverter.ToInt32(data, i + 28);
                int code = -1;
                for (int c = 0; c < chunks; c++)
                {
                    int at = i + 32 + c * 4;
                    if (at + 4 > data.Length) return -1;
                    int p = i + BitConverter.ToInt32(data, at);
                    if (p < 0 || p + 12 > data.Length) return -1;
                    string name = System.Text.Encoding.ASCII.GetString(data, p, 4);
                    if (name == "STAT") return BitConverter.ToInt32(data, p + 8);
                    if (name == "SHEX" || name == "SHDR") code = p + 8;
                }
                return code < 0 ? -1 : CountCode(data, code);
            }
            return -1;
        }

        private static int CountCode(byte[] data, int start)
        {
            if (start + 8 > data.Length) return -1;
            int length = BitConverter.ToInt32(data, start + 4);
            if (length < 2 || start + length * 4 > data.Length) return -1;
            int count = 0;
            int p = 2;
            while (p < length)
            {
                uint token = BitConverter.ToUInt32(data, start + p * 4);
                int op = (int)(token & 0x7FF);
                int size;
                if (op == 53)
                {
                    if (p + 1 >= length) return -1;
                    size = BitConverter.ToInt32(data, start + (p + 1) * 4);
                }
                else
                {
                    size = (int)((token >> 24) & 0x7F);
                    bool declaration = (op >= 88 && op <= 106) || (op >= 113 && op <= 116) || (op >= 143 && op <= 162) || op == 206;
                    if (!declaration) count++;
                }
                if (size <= 0) return -1;
                p += size;
            }
            return count;
        }

        private static void Cleanup(List<Material> copies, List<string> paths)
        {
            var guids = paths.Select(AssetDatabase.AssetPathToGUID).Where(g => !string.IsNullOrEmpty(g)).ToList();
            try
            {
                var locked = copies.Where(c => c != null && AnimatedTagScanner.IsLocked(c)).ToList();
                if (locked.Count > 0 && s_setLocked != null)
                    s_setLocked.Invoke(null, new object[] { locked, 0, false, false, false, null });
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Vixen Toolbox] Unlocking the tag cost copies failed: {(e.InnerException ?? e).Message}");
            }

            foreach (var path in paths)
                if (path.StartsWith(CopyFolder + "/", StringComparison.Ordinal)) AssetDatabase.DeleteAsset(path);

            if (AssetDatabase.IsValidFolder(s_shaderRoot))
            {
                foreach (var folder in AssetDatabase.GetSubFolders(s_shaderRoot))
                {
                    string name = Path.GetFileName(folder);
                    if (guids.Any(g => name.EndsWith("-" + g, StringComparison.Ordinal) || name.Contains("-" + g + "_")))
                        AssetDatabase.DeleteAsset(folder);
                }
            }

            if (AssetDatabase.IsValidFolder(CopyFolder) && AssetDatabase.FindAssets("", new[] { CopyFolder }).Length == 0)
                AssetDatabase.DeleteAsset(CopyFolder);
        }

        private static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder)) return;
            string parent = Path.GetDirectoryName(folder).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
        }

        private static string Clean(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }
    }
}
#endif

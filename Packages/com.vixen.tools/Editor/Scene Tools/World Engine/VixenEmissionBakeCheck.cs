#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace VixenTools.Editor
{
    public static class VixenEmissionBakeCheck
    {
        public const string LightmapFlagsProperty = "LightmapFlags";
        public const string EmittedLightProperty = "_GI_Emission";

        private static readonly string[] LayerToggles = { "_UseEmission", "_UseEmission2", "_UseEmission3", "_UseEmission4", "_UseEmission5" };
        private static readonly string[] LayerColors = { "_EmissionColor", "_EmissionColor2", "_EmissionColor3", "_EmissionColor4", "_EmissionColor5" };
        private static readonly string[] LayerStrengths = { "_Emis1_Strength", "_Emis2_Strength", "_Emis3_Strength", "_Emis4_Strength", "_Emis5_Strength" };

        public enum Reason { None, Realtime }

        public struct Finding
        {
            public Material Material;
            public Renderer FirstRenderer;
            public int RendererCount;
            public Reason Reason;
        }

        public static bool IsVixForgeWorldMaterial(Material m)
        {
            return m != null && m.shader != null && m.HasProperty(LightmapFlagsProperty) && m.HasProperty(LayerToggles[0]);
        }

        public static bool HasGlowingLayer(Material m)
        {
            for (int i = 0; i < LayerToggles.Length; i++)
            {
                if (!m.HasProperty(LayerToggles[i]) || m.GetFloat(LayerToggles[i]) <= 0.5f) continue;
                if (!m.HasProperty(LayerColors[i]) || m.GetColor(LayerColors[i]).maxColorComponent <= 0f) continue;
                if (m.HasProperty(LayerStrengths[i]) && m.GetFloat(LayerStrengths[i]) <= 0f) continue;
                return true;
            }
            return false;
        }

        public static bool EmitsIntoBake(Material m)
        {
            return !m.HasProperty(EmittedLightProperty) || m.GetFloat(EmittedLightProperty) > 0f;
        }

        public static bool MissesBake(Material m, bool sceneRealtimeGI, out Reason reason)
        {
            reason = Reason.None;
            if (!IsVixForgeWorldMaterial(m)) return false;
            MaterialGlobalIlluminationFlags flags = m.globalIlluminationFlags;
            if ((flags & MaterialGlobalIlluminationFlags.BakedEmissive) != 0) return false;
            bool realtime = (flags & MaterialGlobalIlluminationFlags.RealtimeEmissive) != 0;
            if (realtime && sceneRealtimeGI) return false;
            if (!HasGlowingLayer(m) || !EmitsIntoBake(m)) return false;
            reason = realtime ? Reason.Realtime : Reason.None;
            return true;
        }

        public static void ReadSceneGI(out bool bakedGI, out bool realtimeGI)
        {
            bakedGI = true;
            realtimeGI = false;
            if (Lightmapping.TryGetLightingSettings(out LightingSettings settings) && settings != null)
            {
                bakedGI = settings.bakedGI;
                realtimeGI = settings.realtimeGI;
            }
        }

        public static List<Finding> Find(IEnumerable<Renderer> renderers, bool sceneRealtimeGI)
        {
            var hits = new Dictionary<Material, Finding>();
            var order = new List<Material>();
            var passed = new HashSet<Material>();
            foreach (Renderer r in renderers)
            {
                if (r == null || r is ParticleSystemRenderer || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (!GameObjectUtility.AreStaticEditorFlagsSet(r.gameObject, StaticEditorFlags.ContributeGI)) continue;
                foreach (Material m in r.sharedMaterials)
                {
                    if (m == null || passed.Contains(m)) continue;
                    if (hits.TryGetValue(m, out Finding seen))
                    {
                        seen.RendererCount++;
                        hits[m] = seen;
                        continue;
                    }
                    if (!MissesBake(m, sceneRealtimeGI, out Reason reason))
                    {
                        passed.Add(m);
                        continue;
                    }
                    hits[m] = new Finding { Material = m, FirstRenderer = r, RendererCount = 1, Reason = reason };
                    order.Add(m);
                }
            }
            var result = new List<Finding>(order.Count);
            foreach (Material m in order) result.Add(hits[m]);
            return result;
        }

        public static bool SetBaked(Material m)
        {
            if (m == null || (m.globalIlluminationFlags & MaterialGlobalIlluminationFlags.BakedEmissive) != 0) return false;
            Undo.RecordObject(m, "Bake Emission");
            m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
            EditorUtility.SetDirty(m);
            return true;
        }
    }
}
#endif

using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.EnhancedGI
{
    [DisallowMultipleComponent]
    public sealed class GiLightingGroups : MonoBehaviour
    {
        [Serializable]
        public sealed class Group
        {
            public GiLightingBake bake;
            [Min(0)] public float weight = 1;
            public Light light;
            [Min(0.001f)] public float bakedIntensity = 1;
            public Color bakedColor = Color.white;

            internal Vector3 Multiplier()
            {
                if (!light) return Vector3.one * Mathf.Max(0, weight);
                if (!light.isActiveAndEnabled) return Vector3.zero;
                Color current = light.color.linear;
                Color reference = bakedColor.linear;
                float scale = Mathf.Max(0, weight * light.intensity / Mathf.Max(0.001f, bakedIntensity));
                return new Vector3(Channel(current.r, reference.r), Channel(current.g, reference.g),
                    Channel(current.b, reference.b)) * scale;
            }

            static float Channel(float current, float reference) => reference > 0.001f ? current / reference : 0;
        }

        public GiLightingBake baseBake;
        public Group[] groups = Array.Empty<Group>();
        [SerializeField] Shader lightmapShader;

        static GiLightingGroups owner;
        LightmapData[] original, combined;
        LightProbes probes;
        SphericalHarmonicsL2[] originalSH, blendedSH;
        RenderTexture[] staging;
        Vector3[] multipliers;
        Material material;
        int nextAtlas;
        bool dirty;
        bool published;

        void OnEnable()
        {
            if (!baseBake) return;
            if (!lightmapShader) lightmapShader = Resources.Load<Shader>("GiBlendLightmaps");
            if (owner || !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAHalf) ||
                !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf) ||
                (SystemInfo.copyTextureSupport & CopyTextureSupport.RTToTexture) == 0 ||
                !lightmapShader || !lightmapShader.isSupported)
            {
                Debug.LogWarning("Enhanced GI lighting groups could not acquire the scene lightmaps or a compatible GPU format.", this);
                return;
            }

            original = LightmapSettings.lightmaps;
            probes = LightmapSettings.lightProbes;
            originalSH = probes ? probes.bakedProbes : Array.Empty<SphericalHarmonicsL2>();
            if (!ValidBake(baseBake) || Array.Exists(groups, group => group == null || !ValidBake(group.bake)))
            {
                Debug.LogError("Enhanced GI lighting groups require matching non-directional HDR bake layouts and probe positions.", this);
                return;
            }

            owner = this;
            material = CoreUtils.CreateEngineMaterial(lightmapShader);
            multipliers = new Vector3[groups.Length];
            combined = new LightmapData[original.Length];
            staging = new RenderTexture[original.Length];
            blendedSH = new SphericalHarmonicsL2[originalSH.Length];
            for (int i = 0; i < original.Length; i++)
            {
                var source = original[i].lightmapColor;
                combined[i] = new LightmapData
                {
                    lightmapColor = new Texture2D(source.width, source.height, TextureFormat.RGBAHalf,
                        source.mipmapCount > 1, true)
                    {
                        name = "Enhanced GI Lightmap " + i, wrapMode = TextureWrapMode.Clamp,
                        filterMode = source.filterMode
                    }
                };
                combined[i].lightmapColor.Apply(false, true);
                staging[i] = new RenderTexture(source.width, source.height, 0, RenderTextureFormat.ARGBHalf,
                    RenderTextureReadWrite.Linear) { useMipMap = source.mipmapCount > 1, autoGenerateMips = false };
            }
            dirty = true;
        }

        bool ValidBake(GiLightingBake bake)
        {
            if (!bake || bake.atlasLayout != baseBake.atlasLayout || bake.lightmaps.Length != original.Length ||
                bake.probeCoefficients.Length != originalSH.Length * 27 ||
                bake.probePositions.Length != originalSH.Length) return false;
            var positions = probes ? probes.positions : Array.Empty<Vector3>();
            for (int i = 0; i < original.Length; i++)
            {
                var atlas = bake.lightmaps[i];
                var current = original[i];
                if (!atlas || atlas.format != TextureFormat.RGBAHalf || !current.lightmapColor ||
                    current.lightmapDir || current.shadowMask || atlas.width != current.lightmapColor.width ||
                    atlas.height != current.lightmapColor.height) return false;
            }
            for (int i = 0; i < positions.Length; i++)
                if (positions[i] != bake.probePositions[i]) return false;
            return true;
        }

        void LateUpdate()
        {
            if (owner != this) return;
            if (LightmapSettings.lightProbes != probes)
            {
                enabled = false;
                return;
            }
            if (nextAtlas == 0)
            {
                for (int i = 0; i < groups.Length; i++)
                {
                    Vector3 multiplier = groups[i].Multiplier();
                    dirty |= multiplier != multipliers[i];
                    multipliers[i] = multiplier;
                }
                if (!dirty) return;
            }

            // Keep the current lighting until every atlas in the new set is ready.
            if (nextAtlas < staging.Length)
            {
                int atlas = nextAtlas++;
                var target = staging[atlas];
                Graphics.Blit(baseBake.lightmaps[atlas], target, material, 0);
                for (int g = 0; g < groups.Length; g++)
                {
                    material.SetVector("_GroupWeight", multipliers[g]);
                    Graphics.Blit(groups[g].bake.lightmaps[atlas], target, material, 1);
                }
                if (target.useMipMap) target.GenerateMips();
                if (nextAtlas < staging.Length) return;
            }

            for (int i = 0; i < combined.Length; i++)
                Graphics.CopyTexture(staging[i], combined[i].lightmapColor);
            for (int p = 0; p < blendedSH.Length; p++)
                for (int channel = 0; channel < 3; channel++)
                    for (int coefficient = 0; coefficient < 9; coefficient++)
                    {
                        int index = p * 27 + channel * 9 + coefficient;
                        float value = baseBake.probeCoefficients[index];
                        for (int g = 0; g < groups.Length; g++)
                            value += multipliers[g][channel] * groups[g].bake.probeCoefficients[index];
                        blendedSH[p][channel, coefficient] = value;
                    }
            if (probes && probes == LightmapSettings.lightProbes) probes.bakedProbes = blendedSH;
            LightmapSettings.lightmaps = combined;
            published = true;
            nextAtlas = 0;
            dirty = false;
        }

        void OnDisable()
        {
            if (owner != this) return;
            if (published)
            {
                if (probes && probes == LightmapSettings.lightProbes) probes.bakedProbes = originalSH;
                var current = LightmapSettings.lightmaps;
                if (current.Length == combined.Length &&
                    (current.Length == 0 || current[0].lightmapColor == combined[0].lightmapColor))
                    LightmapSettings.lightmaps = original;
            }
            foreach (var atlas in combined) CoreUtils.Destroy(atlas.lightmapColor);
            foreach (var target in staging) CoreUtils.Destroy(target);
            CoreUtils.Destroy(material);
            owner = null;
            published = false;
            nextAtlas = 0;
        }
    }
}


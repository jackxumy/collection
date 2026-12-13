using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Builds isolated LabPBR Texture2DArrays (albedo with alpha-coverage mipmaps, normal/AO/height,
    /// specular/metallic/emission) and a 2D HUD icon atlas from Resources/VoxelTextures/.
    /// Fixes WorldEngine's UV clamp edge cases and targets URP 14 Deferred GBuffer directly.
    /// </summary>
    public sealed class VoxelMaterials : IDisposable
    {
        public Texture2D AtlasAlbedo { get; private set; }
        public Texture2DArray AlbedoArray { get; private set; }
        public Texture2DArray NormalArray { get; private set; }
        public Texture2DArray SpecularArray { get; private set; }

        public Material TerrainMaterial { get; private set; }
        public Material GlassMaterial { get; private set; }
        public Material WaterMaterial { get; private set; }

        public int NormalMapCount { get; private set; }
        public int SpecularMapCount { get; private set; }

        public void Build()
        {
            int tileCount = VoxelBlockCatalog.Textures.Length;

            int atlasW = VoxelBlockCatalog.AtlasColumns * VoxelBlockCatalog.Stride;
            int atlasH = VoxelBlockCatalog.AtlasRows * VoxelBlockCatalog.Stride;
            AtlasAlbedo = new Texture2D(atlasW, atlasH, TextureFormat.RGBA32, false, false)
            {
                name = "VoxelSandbox_AtlasHUD",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };

            AlbedoArray = new Texture2DArray(64, 64, tileCount, TextureFormat.RGBA32, true, false)
            {
                name = "VoxelSandbox_AlbedoArray",
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Repeat,
                anisoLevel = 8
            };
            NormalArray = new Texture2DArray(64, 64, tileCount, TextureFormat.RGBA32, true, true)
            {
                name = "VoxelSandbox_NormalArray",
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Repeat,
                anisoLevel = 8
            };
            SpecularArray = new Texture2DArray(64, 64, tileCount, TextureFormat.RGBA32, true, true)
            {
                name = "VoxelSandbox_SpecularArray",
                filterMode = FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Repeat,
                anisoLevel = 8
            };

            var atlasPixels = new Color[atlasW * atlasH];
            var overlay = Resources.Load<Texture2D>("VoxelTextures/grass_block_side_overlay");
            var overlayPixels = overlay != null ? overlay.GetPixels() : null;

            var tileAlbedo = new Color[64 * 64];
            var tileNormal = new Color[64 * 64];
            var tileSpec = new Color[64 * 64];

            for (int t = 0; t < tileCount; t++)
            {
                string texName = VoxelBlockCatalog.Textures[t];
                var baseMap = Resources.Load<Texture2D>("VoxelTextures/" + texName);
                var normalMap = Resources.Load<Texture2D>("VoxelTextures/" + texName + "_n");
                var specMap = Resources.Load<Texture2D>("VoxelTextures/" + texName + "_s");

                if (baseMap == null)
                    throw new InvalidOperationException("Missing voxel texture: Resources/VoxelTextures/" + texName);

                if (normalMap != null) NormalMapCount++;
                if (specMap != null) SpecularMapCount++;

                Color[] basePixels = baseMap.GetPixels();
                Color[] normalPixels = normalMap != null ? normalMap.GetPixels() : null;
                Color[] specPixels = specMap != null ? specMap.GetPixels() : null;

                float minHeight = 1f, maxHeight = 0f, minLuma = 1f, maxLuma = 0f;
                if (normalPixels != null)
                {
                    for (int i = 0; i < normalPixels.Length; i++)
                    {
                        float h = normalPixels[i].a;
                        if (h < minHeight) minHeight = h;
                        if (h > maxHeight) maxHeight = h;
                    }
                }
                for (int i = 0; i < basePixels.Length; i++)
                {
                    float g = basePixels[i].grayscale;
                    if (g < minLuma) minLuma = g;
                    if (g > maxLuma) maxLuma = g;
                }
                bool auxiliaryHeight = texName == "grass_block_top" && (maxHeight - minHeight) < 0.005f;

                int tileCol = t % VoxelBlockCatalog.AtlasColumns;
                int tileRow = t / VoxelBlockCatalog.AtlasColumns;

                for (int y = 0; y < 64; y++)
                {
                    float v = (y + 0.5f) / 64f;
                    for (int x = 0; x < 64; x++)
                    {
                        float u = (x + 0.5f) / 64f;
                        Color c = SampleTile(baseMap, basePixels, u, v);
                        if (texName == "grass_block_side" && overlay != null && overlayPixels != null)
                        {
                            Color o = SampleTile(overlay, overlayPixels, u, v);
                            c = Color.Lerp(c, o * new Color(0.46f, 0.72f, 0.28f, 1f), o.a);
                            c.a = 1f;
                        }

                        Color n = normalMap != null ? SampleTile(normalMap, normalPixels, u, v) : new Color(0.5f, 0.5f, 1f, 1f);
                        if (auxiliaryHeight)
                            n.a = Mathf.Lerp(0.65f, 1f, Mathf.InverseLerp(minLuma, maxLuma, c.grayscale));

                        Color s = specMap != null ? SampleTile(specMap, specPixels, u, v) : new Color(0.15f, 0.04f, 0f, 1f);
                        // LabPBR 255 (1.0) in alpha means NO emission; decode to 0 before mip filtering.
                        if (s.a >= 0.996f) s.a = 0f;

                        int localIdx = x + y * 64;
                        tileAlbedo[localIdx] = c;
                        tileNormal[localIdx] = n;
                        tileSpec[localIdx] = s;

                        int ax = tileCol * VoxelBlockCatalog.Stride + x + VoxelBlockCatalog.Padding;
                        int ay = tileRow * VoxelBlockCatalog.Stride + y + VoxelBlockCatalog.Padding;
                        atlasPixels[ax + ay * atlasW] = c;
                    }
                }

                BuildAlphaPreservingMips(AlbedoArray, t, (Color[])tileAlbedo.Clone());
                BuildToksvigNormalAndSpecularMips(NormalArray, SpecularArray, t, (Color[])tileNormal.Clone(), (Color[])tileSpec.Clone());
            }

            AlbedoArray.Apply(false, true);
            NormalArray.Apply(false, true);
            SpecularArray.Apply(false, true);

            AtlasAlbedo.SetPixels(atlasPixels);
            AtlasAlbedo.Apply(false, true);

            Shader deferredShader = Shader.Find("Collection/VoxelSandbox/VoxelDeferred");
            if (deferredShader == null)
                throw new InvalidOperationException("Shader Collection/VoxelSandbox/VoxelDeferred not found.");

            TerrainMaterial = new Material(deferredShader) { name = "VoxelSandbox_TerrainDeferred" };
            TerrainMaterial.SetTexture("_AlbedoArray", AlbedoArray);
            TerrainMaterial.SetTexture("_NormalArray", NormalArray);
            TerrainMaterial.SetTexture("_SpecularArray", SpecularArray);

            Shader glassShader = Shader.Find("Collection/VoxelSandbox/VoxelGlass");
            GlassMaterial = new Material(glassShader != null ? glassShader : deferredShader) { name = "VoxelSandbox_Glass" };
            GlassMaterial.SetTexture("_AlbedoArray", AlbedoArray);
            GlassMaterial.SetTexture("_NormalArray", NormalArray);
            GlassMaterial.SetTexture("_SpecularArray", SpecularArray);

            Shader waterShader = Shader.Find("Collection/VoxelSandbox/VoxelWater");
            if (waterShader == null)
                throw new InvalidOperationException("Shader Collection/VoxelSandbox/VoxelWater not found.");
            WaterMaterial = new Material(waterShader) { name = "VoxelSandbox_Water" };
        }

        public static Rect HudTileUvRect(int tile)
        {
            float w = VoxelBlockCatalog.AtlasColumns * VoxelBlockCatalog.Stride;
            float h = VoxelBlockCatalog.AtlasRows * VoxelBlockCatalog.Stride;
            float x = (tile % VoxelBlockCatalog.AtlasColumns) * VoxelBlockCatalog.Stride + VoxelBlockCatalog.Padding;
            float y = (tile / VoxelBlockCatalog.AtlasColumns) * VoxelBlockCatalog.Stride + VoxelBlockCatalog.Padding;
            return new Rect(x / w, y / h, VoxelBlockCatalog.TileSize / w, VoxelBlockCatalog.TileSize / h);
        }

        private static Color SampleTile(Texture2D map, Color[] pixels, float u, float v)
        {
            int w = map.width;
            int h = map.height;
            int frameSize = Mathf.Min(w, h);
            int yBase = Mathf.Max(0, h - frameSize);
            int px = Mathf.Clamp(Mathf.FloorToInt(u * w), 0, w - 1);
            int py = Mathf.Clamp(yBase + Mathf.FloorToInt(v * frameSize), 0, h - 1);
            return pixels[px + py * w];
        }

        private static void BuildAlphaPreservingMips(Texture2DArray array, int layer, Color[] pixels)
        {
            const float alphaCutoff = 0.35f;
            int baseCovered = 0;
            Color average = Color.clear;
            float weight = 0f;
            for (int i = 0; i < pixels.Length; i++)
            {
                if (pixels[i].a >= alphaCutoff) baseCovered++;
                average += pixels[i].linear * pixels[i].a;
                weight += pixels[i].a;
            }
            float targetCoverage = (float)baseCovered / pixels.Length;
            average = weight > 0.001f ? (average / weight).gamma : Color.white;
            for (int i = 0; i < pixels.Length; i++)
            {
                if (pixels[i].a <= 0.001f)
                {
                    Color c = average;
                    c.a = 0f;
                    pixels[i] = c;
                }
            }

            for (int size = 64, mip = 0; ; size /= 2, mip++)
            {
                array.SetPixels(pixels, layer, mip);
                if (size == 1) break;

                int next = size / 2;
                var reduced = new Color[next * next];
                for (int y = 0; y < next; y++)
                {
                    for (int x = 0; x < next; x++)
                    {
                        Color sum = Color.clear;
                        float a = 0f;
                        for (int j = 0; j < 2; j++)
                        {
                            for (int i = 0; i < 2; i++)
                            {
                                Color c = pixels[x * 2 + i + (y * 2 + j) * size];
                                sum += c.linear * c.a;
                                a += c.a;
                            }
                        }
                        Color r = a > 0.001f ? (sum / a).gamma : average;
                        r.a = a * 0.25f;
                        reduced[x + y * next] = r;
                    }
                }

                float lo = 1f, hi = 8f;
                for (int iter = 0; iter < 8; iter++)
                {
                    float scale = 0.5f * (lo + hi);
                    int covered = 0;
                    for (int p = 0; p < reduced.Length; p++)
                    {
                        if (Mathf.Min(1f, reduced[p].a * scale) >= alphaCutoff) covered++;
                    }
                    if ((float)covered / reduced.Length < targetCoverage) lo = scale;
                    else hi = scale;
                }
                for (int p = 0; p < reduced.Length; p++)
                    reduced[p].a = Mathf.Min(1f, reduced[p].a * hi);

                pixels = reduced;
            }
        }

        /// <summary>
        /// Generates re-normalized normal mipmaps and bakes sub-texel normal variance into the
        /// corresponding specular smoothness mipmaps (Toksvig pre-filtering) to eliminate tile grout
        /// aliasing and specular sparkle at 0 GPU runtime cost.
        /// </summary>
        private static void BuildToksvigNormalAndSpecularMips(
            Texture2DArray normalArray,
            Texture2DArray specularArray,
            int layer,
            Color[] normalPixels,
            Color[] specPixels)
        {
            for (int size = 64, mip = 0; ; size /= 2, mip++)
            {
                normalArray.SetPixels(normalPixels, layer, mip);
                specularArray.SetPixels(specPixels, layer, mip);
                if (size == 1)
                    break;

                int next = size / 2;
                var reducedNormal = new Color[next * next];
                var reducedSpec = new Color[next * next];

                for (int y = 0; y < next; y++)
                {
                    for (int x = 0; x < next; x++)
                    {
                        Vector3 avgN = Vector3.zero;
                        float avgAo = 0f;
                        float avgHeight = 0f;
                        float avgSmooth = 0f;
                        float avgF0 = 0f;
                        float avgPorosity = 0f;
                        float avgEmit = 0f;

                        for (int j = 0; j < 2; j++)
                        {
                            for (int i = 0; i < 2; i++)
                            {
                                int idx = x * 2 + i + (y * 2 + j) * size;
                                Color nc = normalPixels[idx];
                                float nx = nc.r * 2f - 1f;
                                float ny = nc.g * 2f - 1f;
                                float nz = Mathf.Sqrt(Mathf.Clamp01(1f - nx * nx - ny * ny));
                                avgN.x += nx;
                                avgN.y += ny;
                                avgN.z += nz;
                                avgAo += nc.b;
                                avgHeight += nc.a;

                                Color sc = specPixels[idx];
                                avgSmooth += sc.r;
                                avgF0 += sc.g;
                                avgPorosity += sc.b;
                                avgEmit += sc.a;
                            }
                        }

                        avgN *= 0.25f;
                        float nLen = Mathf.Clamp(avgN.magnitude, 0.001f, 1f);
                        Vector3 unitN = avgN / nLen;
                        reducedNormal[x + y * next] = new Color(
                            unitN.x * 0.5f + 0.5f,
                            unitN.y * 0.5f + 0.5f,
                            avgAo * 0.25f,
                            avgHeight * 0.25f);

                        // Toksvig variance from shortened average normal length.
                        float toksvigVar = Mathf.Clamp((1f - nLen) / Mathf.Max(nLen, 0.05f), 0f, 0.5f);
                        float s = Mathf.Clamp01(avgSmooth * 0.25f);
                        float perceptualRough = 1f - s;
                        float rough = perceptualRough * perceptualRough;
                        float roughNew = Mathf.Sqrt(Mathf.Clamp01(rough * rough + toksvigVar * 0.75f));
                        float sNew = Mathf.Clamp01(1f - Mathf.Sqrt(roughNew));

                        reducedSpec[x + y * next] = new Color(
                            sNew,
                            avgF0 * 0.25f,
                            avgPorosity * 0.25f,
                            avgEmit * 0.25f);
                    }
                }

                normalPixels = reducedNormal;
                specPixels = reducedSpec;
            }
        }

        public void Dispose()
        {
            DestroyObj(AtlasAlbedo);
            DestroyObj(AlbedoArray);
            DestroyObj(NormalArray);
            DestroyObj(SpecularArray);
            DestroyObj(TerrainMaterial);
            DestroyObj(GlassMaterial);
            DestroyObj(WaterMaterial);
            AtlasAlbedo = null;
            AlbedoArray = null;
            NormalArray = null;
            SpecularArray = null;
            TerrainMaterial = null;
            GlassMaterial = null;
            WaterMaterial = null;
        }

        private static void DestroyObj(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// 3-level camera-centered toroidal 3D voxel radiance clipmap (64 x 32 x 64 per level).
    /// Supports incremental slab scrolling, dirty AABB updates, direct light injection,
    /// and deterministic frame-to-frame multi-bounce propagation.
    /// </summary>
    internal sealed class WorldGiVoxelClipmap : IDisposable
    {
        public const int ResXZ = 64;
        public const int ResY = 32;
        public const int LevelCount = 3;
        public const int TotalDepth = ResXZ * LevelCount; // 192
        public const int MaxLocalLights = 32;

        // GPU struct matching WorldGiLight in HLSL (48 bytes)
        private struct GpuLocalLight
        {
            public Vector4 PositionAndRange;   // xyz = posWS, w = 1 / max(range, 0.01)
            public Vector4 ColorAndType;       // rgb = linear color * intensity, w = 0 (point) / 1 (spot)
            public Vector4 DirectionAndSpot;   // xyz = spot forward dir, w = cos(outerHalfAngle)
        }

        private static readonly int VoxelAlbedoId = Shader.PropertyToID("_WorldGiVoxelAlbedo");
        private static readonly int VoxelEmissiveId = Shader.PropertyToID("_WorldGiVoxelEmissive");
        private static readonly int VoxelNormalMaskId = Shader.PropertyToID("_WorldGiVoxelNormalMask");
        private static readonly int RadianceReadId = Shader.PropertyToID("_WorldGiVoxelRadianceRead");
        private static readonly int RadianceWriteId = Shader.PropertyToID("_WorldGiVoxelRadianceWrite");
        private static readonly int RadianceClear0Id = Shader.PropertyToID("_WorldGiVoxelRadianceClear0");
        private static readonly int RadianceClear1Id = Shader.PropertyToID("_WorldGiVoxelRadianceClear1");
        private static readonly int RadianceSampleId = Shader.PropertyToID("_WorldGiVoxelRadiance");

        private static readonly int LevelParamsId = Shader.PropertyToID("_WorldGiClipmapLevels");
        private static readonly int LevelOriginsId = Shader.PropertyToID("_WorldGiClipmapOrigins");
        private static readonly int ClearLevelId = Shader.PropertyToID("_WorldGiClearLevel");
        private static readonly int ClearMinId = Shader.PropertyToID("_WorldGiClearMin");
        private static readonly int ClearMaxId = Shader.PropertyToID("_WorldGiClearMax");

        private static readonly int LocalLightsId = Shader.PropertyToID("_WorldGiLocalLights");
        private static readonly int LocalLightCountId = Shader.PropertyToID("_WorldGiLocalLightCount");
        private static readonly int SunDirId = Shader.PropertyToID("_WorldGiSunDir");
        private static readonly int SunColorId = Shader.PropertyToID("_WorldGiSunColor");
        private static readonly int SkyColorId = Shader.PropertyToID("_WorldGiSkyColor");
        private static readonly int PropagateParamsId = Shader.PropertyToID("_WorldGiPropagateParams");

        private readonly ComputeShader injectCompute;
        private readonly ComputeShader propagateCompute;
        private readonly int clearKernel;
        private readonly int injectKernel;
        private readonly int propagateKernel;

        private RenderTexture albedoOpacityTex;
        private RenderTexture emissiveTex;
        private RenderTexture normalMaskTex;
        private readonly RenderTexture[] radianceTex = new RenderTexture[2];
        private GraphicsBuffer localLightBuffer;
        private readonly GpuLocalLight[] localLightsCpu = new GpuLocalLight[MaxLocalLights];

        private readonly Vector4[] levelParams = new Vector4[LevelCount];     // xyz = minWS, w = voxelSize
        private readonly Vector4[] levelOrigins = new Vector4[LevelCount];    // xyz = toroidal origin [0..Res), w = 0
        private readonly Vector3Int[] snappedCells = new Vector3Int[LevelCount];
        private readonly List<Bounds> dirtyBounds = new List<Bounds>(16);

        private float allocatedBaseVoxelSize = -1f;
        private int currentRadiance;
        private bool initialized;

        public bool IsValid => injectCompute != null && propagateCompute != null &&
                               clearKernel >= 0 && injectKernel >= 0 && propagateKernel >= 0;

        public RenderTexture CurrentRadiance => radianceTex[currentRadiance];
        public Vector4[] LevelParams => levelParams;
        public Vector4[] LevelOrigins => levelOrigins;

        public WorldGiVoxelClipmap(ComputeShader injectCompute, ComputeShader propagateCompute)
        {
            this.injectCompute = injectCompute;
            this.propagateCompute = propagateCompute;
            clearKernel = (injectCompute != null && injectCompute.HasKernel("ClearVoxelRegion"))
                ? injectCompute.FindKernel("ClearVoxelRegion") : -1;
            injectKernel = (injectCompute != null && injectCompute.HasKernel("InjectDirectLight"))
                ? injectCompute.FindKernel("InjectDirectLight") : -1;
            propagateKernel = (propagateCompute != null && propagateCompute.HasKernel("PropagateMultiBounce"))
                ? propagateCompute.FindKernel("PropagateMultiBounce") : -1;
        }

        private void EnsureAllocated()
        {
            if (albedoOpacityTex != null)
                return;

            albedoOpacityTex = CreateVolume("WorldGI_VoxelAlbedoOpacity", GraphicsFormat.R32_UInt, FilterMode.Point);
            emissiveTex = CreateVolume("WorldGI_VoxelEmissive", GraphicsFormat.R32_UInt, FilterMode.Point);
            normalMaskTex = CreateVolume("WorldGI_VoxelNormalMask", GraphicsFormat.R32_UInt, FilterMode.Point);
            radianceTex[0] = CreateVolume("WorldGI_VoxelRadiance0", GraphicsFormat.R16G16B16A16_SFloat, FilterMode.Trilinear);
            radianceTex[1] = CreateVolume("WorldGI_VoxelRadiance1", GraphicsFormat.R16G16B16A16_SFloat, FilterMode.Trilinear);
            localLightBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxLocalLights, sizeof(float) * 12);
            initialized = false;
        }

        private static RenderTexture CreateVolume(string name, GraphicsFormat format, FilterMode filterMode)
        {
            var desc = new RenderTextureDescriptor(ResXZ, ResY, format, 0, 1)
            {
                dimension = TextureDimension.Tex3D,
                volumeDepth = TotalDepth,
                enableRandomWrite = true,
                useMipMap = false,
                autoGenerateMips = false,
                msaaSamples = 1
            };
            var rt = new RenderTexture(desc)
            {
                name = name,
                filterMode = filterMode,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            rt.Create();
            return rt;
        }

        public void InvalidateAll()
        {
            initialized = false;
        }

        public void Update(
            CommandBuffer cmd,
            ref RenderingData renderingData,
            WorldGiSettings settings,
            IVoxelGeometrySource geometrySource)
        {
            if (!IsValid || geometrySource == null)
                return;

            EnsureAllocated();

            float baseVoxelSize = Mathf.Clamp(settings.voxelBaseSize, 0.15f, 1.0f);
            bool forceFullRebuild = !initialized || !Mathf.Approximately(baseVoxelSize, allocatedBaseVoxelSize);
            allocatedBaseVoxelSize = baseVoxelSize;

            Vector3 camPos = renderingData.cameraData.camera.transform.position;

            // 1. Update cascade placement & incrementally voxelize newly scrolled slabs or full volume.
            for (int level = 0; level < LevelCount; level++)
            {
                float voxelSize = baseVoxelSize * (1 << level);
                // Scroll in steps of 4 voxels to keep incremental rasterization thin and infrequent.
                const int scrollVoxels = 4;
                float step = voxelSize * scrollVoxels;
                Vector3Int newCell = Vector3Int.FloorToInt(camPos / step);

                Vector3 center = ((Vector3)newCell + Vector3.one * 0.5f) * step;
                Vector3 extent = new Vector3(ResXZ * voxelSize, ResY * voxelSize, ResXZ * voxelSize);
                Vector3 minWS = center - extent * 0.5f;

                Vector3Int gridMin = new Vector3Int(
                    Mathf.RoundToInt(minWS.x / voxelSize),
                    Mathf.RoundToInt(minWS.y / voxelSize),
                    Mathf.RoundToInt(minWS.z / voxelSize));
                Vector3Int origin = new Vector3Int(Wrap(gridMin.x, ResXZ), Wrap(gridMin.y, ResY), Wrap(gridMin.z, ResXZ));

                levelParams[level] = new Vector4(minWS.x, minWS.y, minWS.z, voxelSize);
                levelOrigins[level] = new Vector4(origin.x, origin.y, origin.z, 0f);

                if (forceFullRebuild)
                {
                    ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, minWS, minWS + extent, geometrySource);
                    snappedCells[level] = newCell;
                }
                else if (newCell != snappedCells[level])
                {
                    Vector3Int deltaCells = newCell - snappedCells[level];
                    Vector3Int deltaVoxels = deltaCells * scrollVoxels;
                    snappedCells[level] = newCell;

                    if (Mathf.Abs(deltaVoxels.x) >= ResXZ || Mathf.Abs(deltaVoxels.y) >= ResY || Mathf.Abs(deltaVoxels.z) >= ResXZ)
                    {
                        ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, minWS, minWS + extent, geometrySource);
                    }
                    else
                    {
                        // Incrementally update only the newly exposed slabs along X, Y, Z.
                        Vector3 maxWS = minWS + extent;
                        if (deltaVoxels.x != 0)
                        {
                            float slabW = Mathf.Abs(deltaVoxels.x) * voxelSize;
                            Vector3 sMin = deltaVoxels.x > 0 ? new Vector3(maxWS.x - slabW, minWS.y, minWS.z) : minWS;
                            Vector3 sMax = deltaVoxels.x > 0 ? maxWS : new Vector3(minWS.x + slabW, maxWS.y, maxWS.z);
                            ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, sMin, sMax, geometrySource);
                        }
                        if (deltaVoxels.y != 0)
                        {
                            float slabH = Mathf.Abs(deltaVoxels.y) * voxelSize;
                            Vector3 sMin = deltaVoxels.y > 0 ? new Vector3(minWS.x, maxWS.y - slabH, minWS.z) : minWS;
                            Vector3 sMax = deltaVoxels.y > 0 ? maxWS : new Vector3(maxWS.x, minWS.y + slabH, maxWS.z);
                            ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, sMin, sMax, geometrySource);
                        }
                        if (deltaVoxels.z != 0)
                        {
                            float slabD = Mathf.Abs(deltaVoxels.z) * voxelSize;
                            Vector3 sMin = deltaVoxels.z > 0 ? new Vector3(minWS.x, minWS.y, maxWS.z - slabD) : minWS;
                            Vector3 sMax = deltaVoxels.z > 0 ? maxWS : new Vector3(maxWS.x, maxWS.y, minWS.z + slabD);
                            ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, sMin, sMax, geometrySource);
                        }
                    }
                }
            }

            // 2. Incrementally voxelize any dynamic / edited dirty AABBs.
            if (!forceFullRebuild)
            {
                dirtyBounds.Clear();
                geometrySource.CollectDirtyRegions(dirtyBounds);
                for (int b = 0; b < dirtyBounds.Count; b++)
                {
                    Bounds dirty = dirtyBounds[b];
                    for (int level = 0; level < LevelCount; level++)
                    {
                        float voxelSize = levelParams[level].w;
                        Vector3 minWS = new Vector3(levelParams[level].x, levelParams[level].y, levelParams[level].z);
                        Vector3 maxWS = minWS + new Vector3(ResXZ * voxelSize, ResY * voxelSize, ResXZ * voxelSize);
                        Vector3 cMin = Vector3.Max(minWS, dirty.min - Vector3.one * voxelSize);
                        Vector3 cMax = Vector3.Min(maxWS, dirty.max + Vector3.one * voxelSize);
                        if (cMin.x < cMax.x && cMin.y < cMax.y && cMin.z < cMax.z)
                        {
                            Vector3Int origin = new Vector3Int(
                                (int)levelOrigins[level].x, (int)levelOrigins[level].y, (int)levelOrigins[level].z);
                            ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, cMin, cMax, geometrySource);
                        }
                    }
                }
            }

            initialized = true;

            // 3. Upload active lights & run Direct Light Injection + Multi-Bounce Propagation.
            int lightCount = GatherLocalLights(ref renderingData, camPos);
            if (lightCount > 0)
                localLightBuffer.SetData(localLightsCpu, 0, 0, lightCount);

            GetMainSun(ref renderingData, out Vector3 sunDir, out Color sunColor);
            Color skyColor = RenderSettings.ambientSkyColor.linear * RenderSettings.ambientIntensity;

            int readIdx = currentRadiance;
            int writeIdx = 1 - currentRadiance;

            cmd.SetComputeVectorArrayParam(injectCompute, LevelParamsId, levelParams);
            cmd.SetComputeVectorArrayParam(injectCompute, LevelOriginsId, levelOrigins);
            cmd.SetComputeBufferParam(injectCompute, injectKernel, LocalLightsId, localLightBuffer);
            cmd.SetComputeIntParam(injectCompute, LocalLightCountId, lightCount);
            cmd.SetComputeVectorParam(injectCompute, SunDirId, sunDir);
            cmd.SetComputeVectorParam(injectCompute, SunColorId, sunColor);
            cmd.SetComputeVectorParam(injectCompute, SkyColorId, skyColor);
            cmd.SetComputeVectorParam(injectCompute, PropagateParamsId, new Vector4(
                settings.farBounceDecay,
                forceFullRebuild ? 1.0f : 0.25f, // Temporal blend: immediate on rebuild, smooth convergence otherwise
                settings.maxBounceRadiance,
                0f));

            cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelAlbedoId, albedoOpacityTex);
            cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelEmissiveId, emissiveTex);
            cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelNormalMaskId, normalMaskTex);
            cmd.SetComputeTextureParam(injectCompute, injectKernel, RadianceReadId, radianceTex[readIdx]);
            cmd.SetComputeTextureParam(injectCompute, injectKernel, RadianceWriteId, radianceTex[writeIdx]);
            cmd.DispatchCompute(injectCompute, injectKernel, ResXZ / 4, ResY / 4, TotalDepth / 4);

            // Multi-bounce propagation step (swap read/write).
            int propRead = writeIdx;
            int propWrite = readIdx;
            cmd.SetComputeVectorArrayParam(propagateCompute, LevelParamsId, levelParams);
            cmd.SetComputeVectorArrayParam(propagateCompute, LevelOriginsId, levelOrigins);
            cmd.SetComputeVectorParam(propagateCompute, SkyColorId, skyColor);
            cmd.SetComputeVectorParam(propagateCompute, PropagateParamsId, new Vector4(
                settings.farBounceDecay,
                forceFullRebuild ? 1.0f : 0.35f,
                settings.maxBounceRadiance,
                0f));
            cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelAlbedoId, albedoOpacityTex);
            cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelNormalMaskId, normalMaskTex);
            cmd.SetComputeTextureParam(propagateCompute, propagateKernel, RadianceReadId, radianceTex[propRead]);
            cmd.SetComputeTextureParam(propagateCompute, propagateKernel, RadianceWriteId, radianceTex[propWrite]);
            cmd.DispatchCompute(propagateCompute, propagateKernel, ResXZ / 4, ResY / 4, TotalDepth / 4);

            currentRadiance = propWrite;

            // Bind global clipmap resources for cone tracing in composite / SSR passes.
            cmd.SetGlobalTexture(RadianceSampleId, radianceTex[currentRadiance]);
            cmd.SetGlobalVectorArray(LevelParamsId, levelParams);
            cmd.SetGlobalVectorArray(LevelOriginsId, levelOrigins);
        }

        private void ClearAndVoxelizeRegion(
            CommandBuffer cmd,
            int level,
            Vector3 levelMinWS,
            float voxelSize,
            Vector3Int origin,
            Vector3 dirtyMinWS,
            Vector3 dirtyMaxWS,
            IVoxelGeometrySource geometrySource)
        {
            Vector3Int clearMin = new Vector3Int(
                Mathf.Clamp(Mathf.FloorToInt((dirtyMinWS.x - levelMinWS.x) / voxelSize), 0, ResXZ - 1),
                Mathf.Clamp(Mathf.FloorToInt((dirtyMinWS.y - levelMinWS.y) / voxelSize), 0, ResY - 1),
                Mathf.Clamp(Mathf.FloorToInt((dirtyMinWS.z - levelMinWS.z) / voxelSize), 0, ResXZ - 1));
            Vector3Int clearMax = new Vector3Int(
                Mathf.Clamp(Mathf.CeilToInt((dirtyMaxWS.x - levelMinWS.x) / voxelSize), 0, ResXZ),
                Mathf.Clamp(Mathf.CeilToInt((dirtyMaxWS.y - levelMinWS.y) / voxelSize), 0, ResY),
                Mathf.Clamp(Mathf.CeilToInt((dirtyMaxWS.z - levelMinWS.z) / voxelSize), 0, ResXZ));

            int sizeX = clearMax.x - clearMin.x;
            int sizeY = clearMax.y - clearMin.y;
            int sizeZ = clearMax.z - clearMin.z;
            if (sizeX <= 0 || sizeY <= 0 || sizeZ <= 0)
                return;

            cmd.SetComputeIntParam(injectCompute, ClearLevelId, level);
            cmd.SetComputeIntParams(injectCompute, ClearMinId, clearMin.x, clearMin.y, clearMin.z, 0);
            cmd.SetComputeIntParams(injectCompute, ClearMaxId, clearMax.x, clearMax.y, clearMax.z, 0);
            cmd.SetComputeVectorArrayParam(injectCompute, LevelOriginsId, levelOrigins);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, VoxelAlbedoId, albedoOpacityTex);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, VoxelEmissiveId, emissiveTex);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, VoxelNormalMaskId, normalMaskTex);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, RadianceClear0Id, radianceTex[0]);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, RadianceClear1Id, radianceTex[1]);
            cmd.DispatchCompute(injectCompute, clearKernel, (sizeX + 3) / 4, (sizeY + 3) / 4, (sizeZ + 3) / 4);

            geometrySource.VoxelizeRegion(
                cmd, level, levelMinWS, voxelSize, origin, dirtyMinWS, dirtyMaxWS,
                albedoOpacityTex, emissiveTex, normalMaskTex);
        }

        private int GatherLocalLights(ref RenderingData renderingData, Vector3 camPos)
        {
            int count = 0;
            var visibleLights = renderingData.lightData.visibleLights;
            int mainIdx = renderingData.lightData.mainLightIndex;

            for (int i = 0; i < visibleLights.Length && count < MaxLocalLights; i++)
            {
                if (i == mainIdx)
                    continue;
                var vl = visibleLights[i];
                if (vl.lightType != LightType.Point && vl.lightType != LightType.Spot)
                    continue;

                Vector3 pos = vl.localToWorldMatrix.GetColumn(3);
                float range = Mathf.Max(0.1f, vl.range);
                Color col = vl.finalColor; // Already linear * intensity in URP visibleLights
                if (col.maxColorComponent <= 1e-4f)
                    continue;

                Vector3 fwd = vl.localToWorldMatrix.GetColumn(2);
                float spotCos = vl.lightType == LightType.Spot
                    ? Mathf.Cos(vl.spotAngle * 0.5f * Mathf.Deg2Rad)
                    : -2f;

                localLightsCpu[count++] = new GpuLocalLight
                {
                    PositionAndRange = new Vector4(pos.x, pos.y, pos.z, 1.0f / range),
                    ColorAndType = new Vector4(col.r, col.g, col.b, vl.lightType == LightType.Spot ? 1f : 0f),
                    DirectionAndSpot = new Vector4(fwd.x, fwd.y, fwd.z, spotCos)
                };
            }

            return count;
        }

        private static void GetMainSun(ref RenderingData renderingData, out Vector3 sunDir, out Color sunColor)
        {
            int mainIdx = renderingData.lightData.mainLightIndex;
            if (mainIdx >= 0 && mainIdx < renderingData.lightData.visibleLights.Length)
            {
                var sun = renderingData.lightData.visibleLights[mainIdx];
                // Direction pointing TOWARD the sun (matching URP light.direction)
                sunDir = -((Vector3)sun.localToWorldMatrix.GetColumn(2)).normalized;
                sunColor = sun.finalColor;
            }
            else
            {
                sunDir = Vector3.up;
                sunColor = Color.black;
            }
        }

        private static int Wrap(int value, int size)
        {
            int m = value % size;
            return m < 0 ? m + size : m;
        }

        public void Dispose()
        {
            CoreUtils.Destroy(albedoOpacityTex);
            CoreUtils.Destroy(emissiveTex);
            CoreUtils.Destroy(normalMaskTex);
            CoreUtils.Destroy(radianceTex[0]);
            CoreUtils.Destroy(radianceTex[1]);
            localLightBuffer?.Dispose();
            albedoOpacityTex = null;
            emissiveTex = null;
            normalMaskTex = null;
            radianceTex[0] = null;
            radianceTex[1] = null;
            localLightBuffer = null;
            initialized = false;
        }
    }
}

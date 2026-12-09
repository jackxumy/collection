using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// Uniform 128 x 64 x 128 camera-centered toroidal 3D voxel radiance clipmap with
    /// 6 independent cardinal face volumes (+X/-X/+Y/-Y/+Z/-Z) + dedicated opacity volume.
    /// Zero cross-face light leaks across 1-block thin roofs, walls, and corners.
    /// </summary>
    internal sealed class WorldGiVoxelClipmap : IDisposable
    {
        public const int ResXZ = 128;
        public const int ResY = 64;
        public const int LevelCount = 1;
        public const int TotalDepth = ResXZ; // 128 (single uniform toroidal grid, zero LOD cascades)
        public const int MaxLocalLights = 32;
        public const int FaceCount = 6; // +X, -X, +Y, -Y, +Z, -Z

        private static readonly string[] FaceSuffixes = { "PosX", "NegX", "PosY", "NegY", "PosZ", "NegZ" };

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
        private static readonly int VoxelOpacityId = Shader.PropertyToID("_WorldGiVoxelOpacity");

        private static readonly int VoxelAlbedoSrvId = Shader.PropertyToID("_WorldGiVoxelAlbedoSrv");
        private static readonly int VoxelEmissiveSrvId = Shader.PropertyToID("_WorldGiVoxelEmissiveSrv");
        private static readonly int VoxelNormalMaskSrvId = Shader.PropertyToID("_WorldGiVoxelNormalMaskSrv");

        private static readonly int[] RadWriteIds = BuildFacePropertyIds("_WorldGiVoxelRadWrite");
        private static readonly int[] RadReadIds = BuildFacePropertyIds("_WorldGiVoxelRadRead");
        private static readonly int[] DirectIds = BuildFacePropertyIds("_WorldGiVoxelDirect");
        private static readonly int[] GlobalRadIds = BuildFacePropertyIds("_WorldGiVoxelRad");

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
        private static readonly int EnergyParamsId = Shader.PropertyToID("_WorldGiEnergyParams");
        private static readonly int PropagateParamsId = Shader.PropertyToID("_WorldGiPropagateParams");

        private static int[] BuildFacePropertyIds(string prefix)
        {
            var ids = new int[FaceCount];
            for (int f = 0; f < FaceCount; f++)
                ids[f] = Shader.PropertyToID(prefix + FaceSuffixes[f]);
            return ids;
        }

        private readonly ComputeShader injectCompute;
        private readonly ComputeShader propagateCompute;
        private readonly int clearKernel;
        private readonly int clearRadKernel;
        private readonly int injectKernel;
        private readonly int propagateKernel;

        private RenderTexture albedoOpacityTex;
        private RenderTexture emissiveTex;
        private RenderTexture normalMaskTex;
        private RenderTexture opacityTex;

        // [bufferIdx 0=ping0, 1=ping1, 2=direct][face 0..5]
        private readonly RenderTexture[,] radianceFaces = new RenderTexture[3, FaceCount];

        private GraphicsBuffer localLightBuffer;
        private readonly GpuLocalLight[] localLightsCpu = new GpuLocalLight[MaxLocalLights];
        private readonly GpuLocalLight[] injectedLocalLights = new GpuLocalLight[MaxLocalLights];
        private int injectedLocalLightCount = -1;
        private Vector3 injectedSunDirection;
        private Color injectedSunColor;
        private Vector4 injectedEnergyParams;
        private float injectedMaxRadiance;

        private readonly Vector4[] levelParams = new Vector4[3];     // [0]: xyz = minWS, w = voxelSize
        private readonly Vector4[] levelOrigins = new Vector4[3];    // [0]: xyz = toroidal origin [0..Res), w = 0
        private readonly Vector3Int[] snappedCells = new Vector3Int[LevelCount];
        private readonly List<Bounds> dirtyBounds = new List<Bounds>(16);

        private float allocatedBaseVoxelSize = -1f;
        private int currentRadiance;
        private const int SettleFrames = 16;
        private int stableFrames;
        private int propagationParity;
        private Color propagationSky;
        private float propagationDecay;
        private int lightingRevision;
        private bool initialized;

        public bool IsValid => injectCompute != null && propagateCompute != null &&
                               clearKernel >= 0 && clearRadKernel >= 0 && injectKernel >= 0 && propagateKernel >= 0;

        public bool HasRadianceResources => opacityTex != null && radianceFaces[currentRadiance, 0] != null;
        public Vector4[] LevelParams => levelParams;
        public Vector4[] LevelOrigins => levelOrigins;

        public void BindComputeSamplingTextures(CommandBuffer cmd, ComputeShader compute, int kernel)
        {
            if (!HasRadianceResources)
                return;

            for (int f = 0; f < FaceCount; f++)
                cmd.SetComputeTextureParam(compute, kernel, GlobalRadIds[f], radianceFaces[currentRadiance, f]);
            cmd.SetComputeTextureParam(compute, kernel, VoxelOpacityId, opacityTex);
        }

        public WorldGiVoxelClipmap(ComputeShader injectCompute, ComputeShader propagateCompute)
        {
            this.injectCompute = injectCompute;
            this.propagateCompute = propagateCompute;
            clearKernel = (injectCompute != null && injectCompute.HasKernel("ClearVoxelRegion"))
                ? injectCompute.FindKernel("ClearVoxelRegion") : -1;
            clearRadKernel = (injectCompute != null && injectCompute.HasKernel("ClearVoxelRadiance6"))
                ? injectCompute.FindKernel("ClearVoxelRadiance6") : -1;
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
            opacityTex = CreateVolume("WorldGI_VoxelOpacity", GraphicsFormat.R8_UNorm, FilterMode.Trilinear);

            for (int f = 0; f < FaceCount; f++)
            {
                string suffix = FaceSuffixes[f];
                radianceFaces[0, f] = CreateVolume($"WorldGI_VoxelRad0_{suffix}", GraphicsFormat.R16G16B16A16_SFloat, FilterMode.Trilinear);
                radianceFaces[1, f] = CreateVolume($"WorldGI_VoxelRad1_{suffix}", GraphicsFormat.R16G16B16A16_SFloat, FilterMode.Trilinear);
                radianceFaces[2, f] = CreateVolume($"WorldGI_VoxelDirect_{suffix}", GraphicsFormat.R16G16B16A16_SFloat, FilterMode.Point);
            }

            localLightBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxLocalLights, sizeof(float) * 12);
            initialized = false;
        }

        private static RenderTexture CreateVolume(string name, GraphicsFormat format, FilterMode filterMode) =>
            CreateVolumeSized(name, ResXZ, ResY, TotalDepth, format, filterMode);

        private static RenderTexture CreateVolumeSized(string name, int w, int h, int d, GraphicsFormat format, FilterMode filterMode)
        {
            var desc = new RenderTextureDescriptor(w, h, format, 0, 1)
            {
                dimension = TextureDimension.Tex3D,
                volumeDepth = d,
                enableRandomWrite = true,
                useMipMap = false,
                autoGenerateMips = false,
                msaaSamples = 1
            };
            var rt = new RenderTexture(desc)
            {
                name = name,
                filterMode = filterMode,
                wrapModeU = TextureWrapMode.Repeat,
                wrapModeV = TextureWrapMode.Repeat,
                wrapModeW = TextureWrapMode.Repeat,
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
            bool fullInvalidated = WorldGiEditNotifier.ConsumeFullInvalidation();
            bool forceFullRebuild = !initialized || !Mathf.Approximately(baseVoxelSize, allocatedBaseVoxelSize) || fullInvalidated;
            allocatedBaseVoxelSize = baseVoxelSize;
            int currentLightingRevision = WorldGiEditNotifier.LightingRevision;
            bool resetRadiance = forceFullRebuild || lightingRevision != currentLightingRevision;
            bool geometryChanged = forceFullRebuild;
            lightingRevision = currentLightingRevision;

            Vector3 camPos = renderingData.cameraData.camera.transform.position;

            // 1. Update cascade placement & incrementally voxelize newly scrolled slabs or full volume.
            for (int level = 0; level < LevelCount; level++)
            {
                float voxelSize = baseVoxelSize * (1 << level);
                // Scroll four voxels at a time to amortize slab updates.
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
                    geometryChanged = true;
                    Vector3Int deltaCells = newCell - snappedCells[level];
                    Vector3Int deltaVoxels = deltaCells * scrollVoxels;
                    snappedCells[level] = newCell;

                    if (Mathf.Abs(deltaVoxels.x) >= ResXZ || Mathf.Abs(deltaVoxels.y) >= ResY || Mathf.Abs(deltaVoxels.z) >= ResXZ)
                    {
                        ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, minWS, minWS + extent, geometrySource);
                    }
                    else
                    {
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
            dirtyBounds.Clear();
            geometrySource.CollectDirtyRegions(dirtyBounds);
            if (!forceFullRebuild)
            {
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
                            geometryChanged = true;
                            Vector3Int origin = new Vector3Int(
                                (int)levelOrigins[level].x, (int)levelOrigins[level].y, (int)levelOrigins[level].z);
                            ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, cMin, cMax, geometrySource);
                        }
                    }
                }
            }

            initialized = true;

            // 3. Upload active lights & run 6-Face Direct Light Injection + Multi-Bounce Propagation.
            int lightCount = GatherLocalLights(ref renderingData, camPos);
            GetMainSun(ref renderingData, out Vector3 sunDir, out Color sunColor);
            Vector4 energyParams = new Vector4(1f / Mathf.Max(1f, settings.albedoBoost), settings.directInjectionGain, 0f, 0f);

            int prevIdx = currentRadiance;
            int nextIdx = 1 - currentRadiance;
            const int directIdx = 2;

            // The direct field has no temporal state. Reuse it until geometry,
            // the visible light set, or an injection parameter changes.
            bool directChanged = geometryChanged || !injectedSunDirection.Equals(sunDir) ||
                !injectedSunColor.Equals(sunColor) || !injectedEnergyParams.Equals(energyParams) ||
                injectedMaxRadiance != settings.maxBounceRadiance || LocalLightsChanged(lightCount);

            if (directChanged)
            {
                if (lightCount > 0)
                    localLightBuffer.SetData(localLightsCpu, 0, 0, lightCount);

                Array.Copy(localLightsCpu, injectedLocalLights, lightCount);
                injectedLocalLightCount = lightCount;
                injectedSunDirection = sunDir;
                injectedSunColor = sunColor;
                injectedEnergyParams = energyParams;
                injectedMaxRadiance = settings.maxBounceRadiance;

                cmd.SetComputeVectorArrayParam(injectCompute, LevelParamsId, levelParams);
                cmd.SetComputeVectorArrayParam(injectCompute, LevelOriginsId, levelOrigins);
                cmd.SetComputeBufferParam(injectCompute, injectKernel, LocalLightsId, localLightBuffer);
                cmd.SetComputeIntParam(injectCompute, LocalLightCountId, lightCount);
                cmd.SetComputeVectorParam(injectCompute, SunDirId, sunDir);
                cmd.SetComputeVectorParam(injectCompute, SunColorId, sunColor);
                cmd.SetComputeVectorParam(injectCompute, EnergyParamsId, energyParams);
                cmd.SetComputeVectorParam(injectCompute, PropagateParamsId,
                    new Vector4(0f, 0f, settings.maxBounceRadiance, 0f));

                cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelAlbedoSrvId, albedoOpacityTex);
                cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelEmissiveSrvId, emissiveTex);
                cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelNormalMaskSrvId, normalMaskTex);
                cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelOpacityId, opacityTex);
                for (int f = 0; f < FaceCount; f++)
                    cmd.SetComputeTextureParam(injectCompute, injectKernel, RadWriteIds[f], radianceFaces[directIdx, f]);
                cmd.DispatchCompute(injectCompute, injectKernel, ResXZ / 4, ResY / 4, TotalDepth / 4);
            }

            Color bounceSky = settings.FarDiffuseSkyRadiance;
            if (directChanged || resetRadiance || !propagationSky.Equals(bounceSky) || propagationDecay != settings.farBounceDecay)
            {
                stableFrames = 0;
                propagationSky = bounceSky;
                propagationDecay = settings.farBounceDecay;
            }
            else
            {
                stableFrames = stableFrames == SettleFrames ? SettleFrames - 1 : stableFrames + 1;
            }

            // Keep full checkerboard cadence after changes, then continue convergence
            // every other frame while the voxel field and its lighting sources are stable.
            if (stableFrames < SettleFrames)
            {
                // Step B: 6-face watertight Jacobi multi-bounce radiosity with world-locked hemisphere sampling.
                propagationParity ^= 1;
                cmd.SetComputeVectorArrayParam(propagateCompute, LevelParamsId, levelParams);
                cmd.SetComputeVectorArrayParam(propagateCompute, LevelOriginsId, levelOrigins);
                cmd.SetComputeVectorParam(propagateCompute, SkyColorId, propagationSky);
                cmd.SetComputeVectorParam(propagateCompute, EnergyParamsId, energyParams);
                cmd.SetComputeVectorParam(propagateCompute, PropagateParamsId, new Vector4(
                    propagationDecay,
                    resetRadiance ? 1.0f : 0.48f,
                    settings.maxBounceRadiance,
                    resetRadiance ? -1f : propagationParity));
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelAlbedoId, albedoOpacityTex);
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelEmissiveId, emissiveTex);
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelNormalMaskId, normalMaskTex);
                for (int f = 0; f < FaceCount; f++)
                {
                    cmd.SetComputeTextureParam(propagateCompute, propagateKernel, DirectIds[f], radianceFaces[directIdx, f]);
                    cmd.SetComputeTextureParam(propagateCompute, propagateKernel, RadReadIds[f], radianceFaces[prevIdx, f]);
                    cmd.SetComputeTextureParam(propagateCompute, propagateKernel, RadWriteIds[f], radianceFaces[nextIdx, f]);
                }
                cmd.DispatchCompute(propagateCompute, propagateKernel, ResXZ / 4, ResY / 4, TotalDepth / 4);

                currentRadiance = nextIdx;
            }

            // Bind global clipmap resources for 6-face face-aligned Mip0 cone tracing in composite / SSR passes.
            for (int f = 0; f < FaceCount; f++)
                cmd.SetGlobalTexture(GlobalRadIds[f], radianceFaces[currentRadiance, f]);
            cmd.SetGlobalTexture(VoxelOpacityId, opacityTex);
            cmd.SetGlobalVectorArray(LevelParamsId, levelParams);
            cmd.SetGlobalVectorArray(LevelOriginsId, levelOrigins);
            cmd.SetGlobalVector(SunDirId, sunDir);
            cmd.SetGlobalVector(SunColorId, sunColor);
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

            int gx = (sizeX + 3) / 4;
            int gy = (sizeY + 3) / 4;
            int gz = (sizeZ + 3) / 4;

            cmd.SetComputeIntParam(injectCompute, ClearLevelId, level);
            cmd.SetComputeVectorParam(injectCompute, ClearMinId, new Vector4(clearMin.x, clearMin.y, clearMin.z, 0f));
            cmd.SetComputeVectorParam(injectCompute, ClearMaxId, new Vector4(clearMax.x, clearMax.y, clearMax.z, 0f));
            cmd.SetComputeVectorArrayParam(injectCompute, LevelOriginsId, levelOrigins);

            // Clear geometry & opacity (4 UAVs)
            cmd.SetComputeTextureParam(injectCompute, clearKernel, VoxelAlbedoId, albedoOpacityTex);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, VoxelEmissiveId, emissiveTex);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, VoxelNormalMaskId, normalMaskTex);
            cmd.SetComputeTextureParam(injectCompute, clearKernel, VoxelOpacityId, opacityTex);
            cmd.DispatchCompute(injectCompute, clearKernel, gx, gy, gz);

            // Clear the ping-pong and direct radiance buffers (6 UAVs per dispatch).
            for (int buf = 0; buf < radianceFaces.GetLength(0); buf++)
            {
                for (int f = 0; f < FaceCount; f++)
                    cmd.SetComputeTextureParam(injectCompute, clearRadKernel, RadWriteIds[f], radianceFaces[buf, f]);
                cmd.DispatchCompute(injectCompute, clearRadKernel, gx, gy, gz);
            }

            geometrySource.VoxelizeRegion(
                cmd, level, levelMinWS, voxelSize, origin, dirtyMinWS, dirtyMaxWS,
                albedoOpacityTex, emissiveTex, normalMaskTex);
        }

        private bool LocalLightsChanged(int count)
        {
            if (count != injectedLocalLightCount)
                return true;

            for (int i = 0; i < count; i++)
            {
                ref var current = ref localLightsCpu[i];
                ref var injected = ref injectedLocalLights[i];
                if (!current.PositionAndRange.Equals(injected.PositionAndRange) ||
                    !current.ColorAndType.Equals(injected.ColorAndType) ||
                    !current.DirectionAndSpot.Equals(injected.DirectionAndSpot))
                    return true;
            }
            return false;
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
            CoreUtils.Destroy(opacityTex);
            for (int b = 0; b < 3; b++)
            {
                for (int f = 0; f < FaceCount; f++)
                {
                    CoreUtils.Destroy(radianceFaces[b, f]);
                    radianceFaces[b, f] = null;
                }
            }
            localLightBuffer?.Dispose();
            albedoOpacityTex = null;
            emissiveTex = null;
            normalMaskTex = null;
            opacityTex = null;
            localLightBuffer = null;
            initialized = false;
        }
    }
}

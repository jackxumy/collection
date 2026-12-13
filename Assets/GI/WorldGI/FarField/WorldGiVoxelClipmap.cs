using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// Four camera-centered toroidal cascades with six independent radiance faces per cell.
    /// </summary>
    internal sealed class WorldGiVoxelClipmap : IDisposable
    {
        public const int ResXZ = 64;
        public const int ResY = 32;
        public const int LevelCount = 4;
        public const int TotalDepth = ResXZ * LevelCount;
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

        private static readonly int SamplesId = Shader.PropertyToID("_WorldGiVoxelSamples");
        private static readonly int SamplesSrvId = Shader.PropertyToID("_WorldGiVoxelSamplesSrv");
        private static readonly int PropagateFromDirectId = Shader.PropertyToID("_WorldGiPropagateFromDirect");
        private static readonly int PropagationStepId = Shader.PropertyToID("_WorldGiPropagationStep");
        private static readonly int VoxelAlbedoId = Shader.PropertyToID("_WorldGiVoxelAlbedo");
        private static readonly int VoxelEmissiveId = Shader.PropertyToID("_WorldGiVoxelEmissive");
        private static readonly int VoxelNormalMaskId = Shader.PropertyToID("_WorldGiVoxelNormalMask");
        private static readonly int ClipmapCenterId = Shader.PropertyToID("_WorldGiClipmapCenter");
        private static readonly int MetalReflectanceId = Shader.PropertyToID("_WorldGiMetalReflectance");
        private static readonly int SurfaceLightId = Shader.PropertyToID("_WorldGiSurfaceLight");
        private static readonly int VoxelOpacityId = Shader.PropertyToID("_WorldGiVoxelOpacity");

        private static readonly int VoxelAlbedoSrvId = Shader.PropertyToID("_WorldGiVoxelAlbedoSrv");
        private static readonly int VoxelNormalMaskSrvId = Shader.PropertyToID("_WorldGiVoxelNormalMaskSrv");
        private static readonly int MetalReflectanceSrvId = Shader.PropertyToID("_WorldGiMetalReflectanceSrv");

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
        private static readonly int DistantGroundId = Shader.PropertyToID("_WorldGiDistantGround");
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
        private readonly int finalizeKernel;
        private readonly int seedKernel;
        private readonly int injectKernel;
        private readonly int propagateKernel;

        private RenderTexture albedoOpacityTex;
        private RenderTexture emissiveTex;
        private RenderTexture normalMaskTex;
        private RenderTexture opacityTex;
        private RenderTexture metalReflectanceTex;
        private static readonly int MetalLobeId = Shader.PropertyToID("_WorldGiMetalLobe");
        private RenderTexture metalLobeTex;
        private RenderTexture surfaceLightTex;

        // [bufferIdx 0=ping0, 1=ping1, 2=direct][face 0..5]
        private readonly RenderTexture[,] radianceFaces = new RenderTexture[3, FaceCount];

        private GraphicsBuffer voxelSamples;
        private GraphicsBuffer localLightBuffer;
        private readonly GpuLocalLight[] localLightsCpu = new GpuLocalLight[MaxLocalLights];
        private readonly GpuLocalLight[] injectedLocalLights = new GpuLocalLight[MaxLocalLights];
        private int injectedLocalLightCount = -1;
        private Vector3 injectedSunDirection;
        private Color injectedSunColor;
        private Vector4 injectedEnergyParams;
        private float injectedMaxRadiance;

        private readonly Vector4[] levelParams = new Vector4[LevelCount];
        private readonly Vector4[] levelOrigins = new Vector4[LevelCount];
        private readonly Vector3Int[] scrollDeltas = new Vector3Int[LevelCount];
        private readonly Vector3Int[] snappedCells = new Vector3Int[LevelCount];
        private readonly List<Bounds> dirtyBounds = new List<Bounds>(16);

        private readonly List<(int level, Vector3Int min, Vector3Int max)> changedRegions =
            new List<(int, Vector3Int, Vector3Int)>(16);
        private int editResponseFrames;
        private float allocatedBaseVoxelSize = -1f;
        private int currentRadiance;
        private const int SettleFrames = 16;
        private int stableFrames;
        private int propagationParity;
        private int propagationStep;
        private Color propagationSky;
        private float propagationDecay;
        private int lightingRevision;
        private bool initialized;

        public bool IsValid => injectCompute != null && propagateCompute != null &&
                               clearKernel >= 0 && clearRadKernel >= 0 && finalizeKernel >= 0 && seedKernel >= 0 &&
                               injectKernel >= 0 && propagateKernel >= 0;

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

        public void BindSurfaceLight(CommandBuffer cmd, ComputeShader compute, int kernel)
        {
            cmd.SetComputeTextureParam(compute, kernel, SurfaceLightId, surfaceLightTex);
        }

        public WorldGiVoxelClipmap(ComputeShader injectCompute, ComputeShader propagateCompute)
        {
            this.injectCompute = injectCompute;
            this.propagateCompute = propagateCompute;
            clearKernel = (injectCompute != null && injectCompute.HasKernel("ClearVoxelRegion"))
                ? injectCompute.FindKernel("ClearVoxelRegion") : -1;
            clearRadKernel = (injectCompute != null && injectCompute.HasKernel("ClearVoxelRadiance6"))
                ? injectCompute.FindKernel("ClearVoxelRadiance6") : -1;
            finalizeKernel = injectCompute != null && injectCompute.HasKernel("FinalizeVoxelGeometry")
                ? injectCompute.FindKernel("FinalizeVoxelGeometry") : -1;
            seedKernel = injectCompute != null && injectCompute.HasKernel("SeedVoxelRadiance")
                ? injectCompute.FindKernel("SeedVoxelRadiance") : -1;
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

            metalReflectanceTex = CreateVolume("WorldGI_MetalReflectance", GraphicsFormat.R8G8B8A8_UNorm, FilterMode.Point);
            surfaceLightTex = CreateVolumeSized("WorldGI_SurfaceLight", ResXZ * FaceCount, ResY, TotalDepth, GraphicsFormat.R32_UInt, FilterMode.Point);
            metalLobeTex = CreateVolume("WorldGI_MetalLobe", GraphicsFormat.R16G16B16A16_SFloat, FilterMode.Point);
            voxelSamples = new GraphicsBuffer(GraphicsBuffer.Target.Structured, ResXZ * ResY * TotalDepth, 15 * sizeof(uint));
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

            changedRegions.Clear();
            Array.Clear(scrollDeltas, 0, scrollDeltas.Length);
            dirtyBounds.Clear();
            geometrySource.CollectDirtyRegions(dirtyBounds);
            MergeDirtyBounds();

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
                levelOrigins[level] = new Vector4(origin.x, origin.y, origin.z, 1f / voxelSize);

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
                    scrollDeltas[level] = deltaVoxels;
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
            bool edited = false;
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
                            edited = true;
                            Vector3Int origin = new Vector3Int(
                                (int)levelOrigins[level].x, (int)levelOrigins[level].y, (int)levelOrigins[level].z);
                            ClearAndVoxelizeRegion(cmd, level, minWS, voxelSize, origin, cMin, cMax, geometrySource);
                        }
                    }
                }
            }

            if (edited)
                editResponseFrames = 6;

            initialized = true;

            // 3. Upload active lights & run 6-Face Direct Light Injection + Multi-Bounce Propagation.
            int lightCount = GatherLocalLights(ref renderingData, camPos);
            GetMainSun(ref renderingData, out Vector3 sunDir, out Color sunColor);
            Vector4 energyParams = new Vector4(1f / Mathf.Max(1f, settings.albedoBoost),
                settings.directInjectionGain, settings.metalBounceStrength, 0f);

            const int directIdx = 2;
            Color bounceSky = settings.FarDiffuseSkyRadiance;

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
                if (geometryChanged)
                {
                    cmd.SetComputeBufferParam(injectCompute, finalizeKernel, SamplesSrvId, voxelSamples);
                    cmd.SetComputeTextureParam(injectCompute, finalizeKernel, SurfaceLightId, surfaceLightTex);
                    cmd.SetComputeTextureParam(injectCompute, finalizeKernel, VoxelAlbedoId, albedoOpacityTex);
                    cmd.SetComputeTextureParam(injectCompute, finalizeKernel, VoxelEmissiveId, emissiveTex);
                    cmd.SetComputeTextureParam(injectCompute, finalizeKernel, VoxelNormalMaskId, normalMaskTex);
                    cmd.SetComputeTextureParam(injectCompute, finalizeKernel, VoxelOpacityId, opacityTex);
                    cmd.SetComputeTextureParam(injectCompute, finalizeKernel, MetalReflectanceId, metalReflectanceTex);
                    var dimensions = new Vector3Int(ResXZ, ResY, ResXZ);
                    foreach (var region in changedRegions)
                    {
                        Vector3Int min = Vector3Int.Max(Vector3Int.zero, region.min - Vector3Int.one);
                        Vector3Int max = Vector3Int.Min(dimensions, region.max + Vector3Int.one);
                        SetRegion(cmd, region.level, min, max);
                        DispatchRegion(cmd, finalizeKernel, max - min);
                    }

                    // Scrolling drops neighbors at the edge opposite each
                    // incoming slab. Its surviving voxels may expose a face.
                    for (int level = 0; level < LevelCount; level++)
                    {
                        for (int axis = 0; axis < 3; axis++)
                        {
                            int delta = scrollDeltas[level][axis];
                            if (delta == 0 || Mathf.Abs(delta) >= dimensions[axis])
                                continue;
                            Vector3Int min = Vector3Int.zero;
                            Vector3Int max = dimensions;
                            min[axis] = delta > 0 ? 0 : dimensions[axis] - 1;
                            max[axis] = min[axis] + 1;
                            SetRegion(cmd, level, min, max);
                            DispatchRegion(cmd, finalizeKernel, max - min);
                        }
                    }
                }
                cmd.SetComputeBufferParam(injectCompute, injectKernel, SamplesSrvId, voxelSamples);
                cmd.SetComputeTextureParam(injectCompute, injectKernel, MetalLobeId, metalLobeTex);
                cmd.SetComputeBufferParam(injectCompute, injectKernel, LocalLightsId, localLightBuffer);
                cmd.SetComputeIntParam(injectCompute, LocalLightCountId, lightCount);
                cmd.SetComputeVectorParam(injectCompute, SunDirId, sunDir);
                cmd.SetComputeVectorParam(injectCompute, SunColorId, sunColor);
                cmd.SetComputeVectorParam(injectCompute, EnergyParamsId, energyParams);
                cmd.SetComputeVectorParam(injectCompute, PropagateParamsId,
                    new Vector4(0f, 0f, settings.maxBounceRadiance, 0f));

                cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelAlbedoSrvId, albedoOpacityTex);
                cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelEmissiveId, emissiveTex);
                cmd.SetComputeTextureParam(injectCompute, injectKernel, VoxelNormalMaskSrvId, normalMaskTex);
                cmd.SetComputeTextureParam(injectCompute, injectKernel, MetalReflectanceSrvId, metalReflectanceTex);
                for (int f = 0; f < FaceCount; f++)
                    cmd.SetComputeTextureParam(injectCompute, injectKernel, RadWriteIds[f], radianceFaces[directIdx, f]);
                cmd.DispatchCompute(injectCompute, injectKernel, ResXZ / 4, ResY / 4, TotalDepth / 4);

                if (changedRegions.Count > 0)
                {
                    for (int f = 0; f < FaceCount; f++)
                    {
                        cmd.SetComputeTextureParam(injectCompute, seedKernel, DirectIds[f], radianceFaces[directIdx, f]);
                        cmd.SetComputeTextureParam(injectCompute, seedKernel, RadWriteIds[f], radianceFaces[currentRadiance, f]);
                    }
                    foreach (var region in changedRegions)
                    {
                        SetRegion(cmd, region.level, region.min, region.max);
                        DispatchRegion(cmd, seedKernel, region.max - region.min);
                    }
                }
            }

            if (directChanged || resetRadiance || !propagationSky.Equals(bounceSky) || propagationDecay != settings.farBounceDecay)
            {
                stableFrames = 0;
                if (!edited)
                    editResponseFrames = 0;
                // Restart the same stratified sequence after geometry edits.
                if (resetRadiance || edited)
                    propagationStep = 0;
                propagationSky = bounceSky;
                propagationDecay = settings.farBounceDecay;
            }

            if (stableFrames < SettleFrames)
            {
                stableFrames++;
                propagationParity ^= 1;
                bool fastResponse = editResponseFrames > 0;
                // Front-load the same work as the 16-frame checkerboard settle.
                // A changed surface needs complete neighborhoods on every pass.
                int iterations = edited ? 4 : editResponseFrames >= 4 ? 3 : editResponseFrames == 3 ? 2 : 1;
                bool fullParityPass = resetRadiance || fastResponse || geometryChanged;
                float temporalBlend = resetRadiance
                    ? 1f
                    : fastResponse
                        ? (edited ? 0.86f : 0.35f)
                        : Mathf.Clamp(1.0f / (stableFrames * 0.75f + 2.0f), 0.14f, 0.38f);
                cmd.SetComputeVectorArrayParam(propagateCompute, LevelParamsId, levelParams);
                cmd.SetComputeVectorArrayParam(propagateCompute, LevelOriginsId, levelOrigins);
                cmd.SetComputeVectorParam(propagateCompute, EnergyParamsId, energyParams);
                cmd.SetComputeVectorParam(propagateCompute, SkyColorId, propagationSky);
                // Boundary irradiance for directions that leave the clipmap below
                // the horizon. Use the same representative ground reflectance as cone tracing.
                Color distantGround = new Color(sunColor.r * 0.32f, sunColor.g * 0.32f, sunColor.b * 0.22f)
                    * Mathf.Max(0f, sunDir.y) + bounceSky * 0.25f;
                cmd.SetComputeVectorParam(propagateCompute, DistantGroundId,
                    settings.overrideFarSkyColor ? distantGround : Color.clear);
                cmd.SetComputeVectorParam(propagateCompute, PropagateParamsId, new Vector4(
                    propagationDecay,
                    temporalBlend,
                    settings.maxBounceRadiance,
                    fullParityPass ? -1f : propagationParity));
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelAlbedoId, albedoOpacityTex);
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelEmissiveId, emissiveTex);
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, VoxelNormalMaskId, normalMaskTex);
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, MetalReflectanceId, metalReflectanceTex);
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, MetalLobeId, metalLobeTex);
                cmd.SetComputeTextureParam(propagateCompute, propagateKernel, SurfaceLightId, surfaceLightTex);
                for (int iteration = 0; iteration < iterations; iteration++)
                {
                    if (fullParityPass || propagationParity == 0)
                        propagationStep++;
                    int nextIdx = 1 - currentRadiance;
                    cmd.SetComputeIntParam(propagateCompute, PropagateFromDirectId, resetRadiance && iteration == 0 ? 1 : 0);
                    cmd.SetComputeIntParam(propagateCompute, PropagationStepId, propagationStep);
                    for (int f = 0; f < FaceCount; f++)
                    {
                        cmd.SetComputeTextureParam(propagateCompute, propagateKernel, DirectIds[f], radianceFaces[directIdx, f]);
                        cmd.SetComputeTextureParam(propagateCompute, propagateKernel, RadReadIds[f], radianceFaces[currentRadiance, f]);
                        cmd.SetComputeTextureParam(propagateCompute, propagateKernel, RadWriteIds[f], radianceFaces[nextIdx, f]);
                    }
                    cmd.DispatchCompute(propagateCompute, propagateKernel, ResXZ / 4, ResY / 4, TotalDepth / 4);
                    currentRadiance = nextIdx;
                }
                if (fastResponse && --editResponseFrames == 0)
                    stableFrames = SettleFrames;
            }

            // Bind shared clipmap constants (compute passes bind sampling textures explicitly).
            cmd.SetGlobalVector(ClipmapCenterId, camPos);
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

            Vector3Int size = clearMax - clearMin;
            if (size.x <= 0 || size.y <= 0 || size.z <= 0)
                return;

            changedRegions.Add((level, clearMin, clearMax));
            SetRegion(cmd, level, clearMin, clearMax);
            cmd.SetComputeVectorArrayParam(injectCompute, LevelOriginsId, levelOrigins);
            cmd.SetComputeBufferParam(injectCompute, clearKernel, SamplesId, voxelSamples);
            DispatchRegion(cmd, clearKernel, size);

            cmd.SetComputeTextureParam(injectCompute, clearRadKernel, SurfaceLightId, surfaceLightTex);
            for (int buf = 0; buf < radianceFaces.GetLength(0); buf++)
            {
                for (int f = 0; f < FaceCount; f++)
                    cmd.SetComputeTextureParam(injectCompute, clearRadKernel, RadWriteIds[f], radianceFaces[buf, f]);
                DispatchRegion(cmd, clearRadKernel, size);
            }

            geometrySource.VoxelizeRegion(cmd, level, levelMinWS, voxelSize, origin,
                levelMinWS + (Vector3)clearMin * voxelSize,
                levelMinWS + (Vector3)clearMax * voxelSize, voxelSamples);
        }

        private void SetRegion(CommandBuffer cmd, int level, Vector3Int min, Vector3Int max)
        {
            cmd.SetComputeIntParam(injectCompute, ClearLevelId, level);
            cmd.SetComputeVectorParam(injectCompute, ClearMinId, new Vector4(min.x, min.y, min.z, 0f));
            cmd.SetComputeVectorParam(injectCompute, ClearMaxId, new Vector4(max.x, max.y, max.z, 0f));
        }

        private void DispatchRegion(CommandBuffer cmd, int kernel, Vector3Int size)
        {
            cmd.DispatchCompute(injectCompute, kernel, (size.x + 3) / 4, (size.y + 3) / 4, (size.z + 3) / 4);
        }

        private void MergeDirtyBounds()
        {
            for (int i = dirtyBounds.Count - 1; i >= 0; i--)
            {
                Bounds expanded = dirtyBounds[i];
                expanded.Expand(0.01f);
                for (int j = 0; j < i; j++)
                {
                    if (!expanded.Intersects(dirtyBounds[j]))
                        continue;
                    Bounds merged = dirtyBounds[j];
                    merged.Encapsulate(dirtyBounds[i]);
                    dirtyBounds[j] = merged;
                    dirtyBounds.RemoveAt(i);
                    break;
                }
            }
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

                // Point lights have no spot cone, so that slot can describe the emitter bounds.
                if (vl.lightType == LightType.Point && vl.light != null &&
                    vl.light.TryGetComponent<WorldGiEmissionProxy>(out var proxy) && proxy.isActiveAndEnabled)
                {
                    fwd = pos + proxy.centerOffset;
                    spotCos = proxy.halfExtent;
                }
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
            CoreUtils.Destroy(metalReflectanceTex);
            CoreUtils.Destroy(metalLobeTex);
            CoreUtils.Destroy(surfaceLightTex);
            for (int b = 0; b < 3; b++)
            {
                for (int f = 0; f < FaceCount; f++)
                {
                    CoreUtils.Destroy(radianceFaces[b, f]);
                    radianceFaces[b, f] = null;
                }
            }
            voxelSamples?.Dispose();
            voxelSamples = null;
            localLightBuffer?.Dispose();
            albedoOpacityTex = null;
            emissiveTex = null;
            normalMaskTex = null;
            opacityTex = null;
            metalReflectanceTex = null;
            metalLobeTex = null;
            surfaceLightTex = null;
            localLightBuffer = null;
            initialized = false;
        }
    }
}

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// URP ScriptableRendererFeature entry point for WorldGI.
    /// Isolates all URP-specific hooks (AO channel, GBuffer, camera lifecycle) inside Integration/.
    /// </summary>
    public sealed class WorldGiRendererFeature : ScriptableRendererFeature
    {
        [Header("Near-Field Shaders (M1)")]
        [SerializeField] private ComputeShader hizCompute;
        [SerializeField] private ComputeShader ssilvbCompute;
        [SerializeField] private ComputeShader temporalCompute;
        [SerializeField] private Shader compositeShader;

        [Header("Far-Field Voxel Clipmap Shaders (M2)")]
        [SerializeField] private Shader voxelizeShader;
        [SerializeField] private ComputeShader injectLightCompute;
        [SerializeField] private ComputeShader propagateCompute;
        [SerializeField] private ComputeShader farTraceCompute;

        [Header("Specular GI Shaders (M3)")]
        [SerializeField] private ComputeShader ssrCompute;

        [Header("Renderer Mode")]
        [SerializeField] private bool deferredRenderer = true;

        private Material compositeMaterial;
        private WorldGiStatePool statePool;
        private WorldGiDepthAndCapture depthAndCapture;
        private WorldGiNearField nearField;
        private WorldGiVoxelClipmap voxelClipmap;
        private MeshVoxelSource meshVoxelSource;
        private WorldGiSsr ssr;

        private NearFieldPass nearFieldPass;
        private CompositeAndCapturePass compositePass;
        private DebugPass debugPass;
        private bool loggedConflict;

        public override void Create()
        {
            Dispose(true);

            if (!SystemInfo.supportsComputeShaders || compositeShader == null || !compositeShader.isSupported)
                return;

            compositeMaterial = CoreUtils.CreateEngineMaterial(compositeShader);
            statePool = new WorldGiStatePool();
            depthAndCapture = new WorldGiDepthAndCapture(hizCompute);
            nearField = new WorldGiNearField(ssilvbCompute, temporalCompute);
            voxelClipmap = new WorldGiVoxelClipmap(injectLightCompute, propagateCompute);
            meshVoxelSource = new MeshVoxelSource(voxelizeShader);
            ssr = new WorldGiSsr(ssrCompute);

            nearFieldPass = new NearFieldPass(depthAndCapture, nearField, deferredRenderer);
            compositePass = new CompositeAndCapturePass(depthAndCapture, voxelClipmap, meshVoxelSource, ssr, farTraceCompute, compositeMaterial, deferredRenderer);
            debugPass = new DebugPass(compositeMaterial);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (compositeMaterial == null || nearFieldPass == null || !depthAndCapture.IsValid || !nearField.IsValid)
                return;

            ref var camData = ref renderingData.cameraData;
            if (camData.cameraType != CameraType.Game ||
                camData.renderType != CameraRenderType.Base ||
                camData.camera.stereoEnabled)
                return;

            if (!camData.camera.TryGetComponent(out WorldGiSettings settings) || !settings.isActiveAndEnabled)
                return;

            // Enforce strict mutual exclusion with legacy GI systems on the same camera.
            if (HasConflictingLegacyGi(camData.camera))
            {
                if (!loggedConflict)
                {
                    Debug.LogError("[WorldGI] Conflicting legacy GI component (DynamicGlobalIllumination or EnhancedGiCamera) is active on the same camera. Disable legacy GI before enabling WorldGiSettings.", camData.camera);
                    loggedConflict = true;
                }
                return;
            }
            loggedConflict = false;

            var state = statePool.GetOrCreate(camData.camera);
            nearFieldPass.Setup(settings, state);
            compositePass.Setup(settings, state);

            renderer.EnqueuePass(nearFieldPass);
            renderer.EnqueuePass(compositePass);

            if (settings.debugView != WorldGiSettings.DebugView.None)
            {
                debugPass.Setup(settings, state);
                renderer.EnqueuePass(debugPass);
            }
        }

        private static bool HasConflictingLegacyGi(Camera camera)
        {
            var dynamicGi = camera.GetComponent("DynamicGlobalIllumination") as Behaviour;
            if (dynamicGi != null && dynamicGi.isActiveAndEnabled)
                return true;

            var enhancedGi = camera.GetComponent("EnhancedGiCamera") as Behaviour;
            if (enhancedGi != null && enhancedGi.isActiveAndEnabled)
                return true;

            return false;
        }

        protected override void Dispose(bool disposing)
        {
            compositePass?.Dispose();
            compositePass = null;
            nearFieldPass = null;
            debugPass = null;
            nearField = null;
            depthAndCapture = null;

            voxelClipmap?.Dispose();
            voxelClipmap = null;
            meshVoxelSource?.Dispose();
            meshVoxelSource = null;
            ssr = null;

            statePool?.Dispose();
            statePool = null;

            CoreUtils.Destroy(compositeMaterial);
            compositeMaterial = null;
        }

        private sealed class NearFieldPass : ScriptableRenderPass
        {
            private static readonly int ScreenSpaceOcclusionTextureId = Shader.PropertyToID("_ScreenSpaceOcclusionTexture");
            private static readonly int AmbientOcclusionParamId = Shader.PropertyToID("_AmbientOcclusionParam");

            private readonly WorldGiDepthAndCapture depthAndCapture;
            private readonly WorldGiNearField nearField;
            private readonly ProfilingSampler sampler = new ProfilingSampler("WorldGI.NearField");

            private readonly bool deferred;

            private WorldGiSettings settings;
            private WorldGiCameraState state;

            public NearFieldPass(WorldGiDepthAndCapture depthAndCapture, WorldGiNearField nearField, bool deferred)
            {
                this.depthAndCapture = depthAndCapture;
                this.nearField = nearField;
                this.deferred = deferred;
                renderPassEvent = RenderPassEvent.AfterRenderingPrePasses + 1;
                ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal);
            }

            public void Setup(WorldGiSettings settings, WorldGiCameraState state)
            {
                this.settings = settings;
                this.state = state;
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                if (settings == null || state == null)
                    return;

                bool needForwardAlbedo = settings.captureForwardOnlyAlbedo &&
                    (settings.nearBounceStrength > 1e-4f || (settings.enableFarField && settings.farFieldStrength > 1e-4f));
                state.EnsureResources(renderingData.cameraData.cameraTargetDescriptor, needForwardAlbedo);

                int lightingRevision = WorldGiEditNotifier.LightingRevision;
                if (state.LightingRevision != lightingRevision)
                {
                    state.LightingRevision = lightingRevision;
                    state.HistoryValid = false;
                    state.RadianceValid = false;
                    state.SpecularHistoryValid = false;
                }

                var cmd = CommandBufferPool.Get();
                using (new ProfilingScope(cmd, sampler))
                {
                    var renderer = renderingData.cameraData.renderer;
                    if (deferred)
                    {
                        // URP has not copied Deferred prepass depth to _CameraDepthTexture yet.
                        // Unbind the depth attachment before sampling it on D3D11.
                        CoreUtils.SetRenderTarget(cmd, renderer.cameraColorTargetHandle);
                    }
                    depthAndCapture.BuildHiZ(cmd, state, deferred ? renderer.cameraDepthTargetHandle : null);
                    nearField.Execute(cmd, ref renderingData.cameraData, settings, state);

                    // Publish stabilized visibility V through URP's native indirect AO channel (direct AO = 0).
                    cmd.SetGlobalTexture(ScreenSpaceOcclusionTextureId, state.VisibilityTex.nameID);
                    cmd.SetGlobalVector(AmbientOcclusionParamId, new Vector4(1.0f, 0.0f, 0.0f, 0.0f));
                    CoreUtils.SetKeyword(cmd, "_SCREEN_SPACE_OCCLUSION", true);
                }

                context.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
            }

            public override void OnCameraCleanup(CommandBuffer cmd)
            {
                CoreUtils.SetKeyword(cmd, "_SCREEN_SPACE_OCCLUSION", false);
            }
        }

        private sealed class CompositeAndCapturePass : ScriptableRenderPass
        {
            private static readonly int ResolvedBounceId = Shader.PropertyToID("_WorldGiResolvedBounce");
            private static readonly int ResolvedGeoId = Shader.PropertyToID("_WorldGiResolvedGeo");
            private static readonly int BentNormalRawId = Shader.PropertyToID("_WorldGiBentNormalRaw");
            private static readonly int ForwardAlbedoId = Shader.PropertyToID("_WorldGiForwardAlbedo");
            private static readonly int StylizeParamsId = Shader.PropertyToID("_WorldGiStylizeParams");
            private static readonly int ShadowTintId = Shader.PropertyToID("_WorldGiShadowTint");
            private static readonly int FarParamsId = Shader.PropertyToID("_WorldGiFarParams");
            private static readonly int SkyColorId = Shader.PropertyToID("_WorldGiSkyColor");
            private static readonly int InvVpId = Shader.PropertyToID("_WorldGiInvVP");
            private static readonly int NearGridId = Shader.PropertyToID("_WorldGiNearGrid");
            private static readonly int FarGridId = Shader.PropertyToID("_WorldGiFarGrid");
            private static readonly int FarScreenSizeId = Shader.PropertyToID("_WorldGiFarScreenSize");
            private static readonly int FarIrradianceInId = Shader.PropertyToID("_WorldGiFarIrradianceIn");
            private static readonly int FarIrradianceId = Shader.PropertyToID("_WorldGiFarIrradiance");
            private static readonly int FarFilterStrideId = Shader.PropertyToID("_WorldGiFarFilterStride");
            private static readonly int HiZDepthId = Shader.PropertyToID("_WorldGiHiZDepth");
            private static readonly int LevelParamsId = Shader.PropertyToID("_WorldGiClipmapLevels");
            private static readonly int LevelOriginsId = Shader.PropertyToID("_WorldGiClipmapOrigins");
            private static readonly int SpecularFilteredId = Shader.PropertyToID("_WorldGiSpecularFiltered");
            private static readonly ShaderTagId EnhancedGiDiffuseSourceTag = new ShaderTagId("EnhancedGiDiffuseSource");

            private readonly WorldGiDepthAndCapture depthAndCapture;
            private readonly WorldGiVoxelClipmap voxelClipmap;
            private readonly MeshVoxelSource voxelSource;
            private readonly WorldGiSsr ssr;
            private readonly ComputeShader farTrace;
            private readonly int farTraceKernel;
            private readonly int farFilterKernel;
            private readonly Material compositeMaterial;
            private readonly bool deferred;
            private readonly ProfilingSampler sampler = new ProfilingSampler("WorldGI.CompositeAndCapture");
            private readonly ProfilingSampler farFieldSampler = new ProfilingSampler("WorldGI.FarFieldClipmap");
            private readonly ProfilingSampler ssrSampler = new ProfilingSampler("WorldGI.SpecularSSR");
            private readonly RenderTargetIdentifier[] forwardCaptureTargets = new RenderTargetIdentifier[2];
            private RTHandle forwardScratchRadiance;

            private WorldGiSettings settings;
            private WorldGiCameraState state;

            public CompositeAndCapturePass(
                WorldGiDepthAndCapture depthAndCapture,
                WorldGiVoxelClipmap voxelClipmap,
                MeshVoxelSource voxelSource,
                WorldGiSsr ssr,
                ComputeShader farTrace,
                Material compositeMaterial,
                bool deferred)
            {
                this.depthAndCapture = depthAndCapture;
                this.voxelClipmap = voxelClipmap;
                this.voxelSource = voxelSource;
                this.ssr = ssr;
                this.farTrace = farTrace;
                farTraceKernel = farTrace != null && farTrace.HasKernel("TraceFarIrradiance")
                    ? farTrace.FindKernel("TraceFarIrradiance") : -1;
                farFilterKernel = farTrace != null && farTrace.HasKernel("FilterFarIrradiance")
                    ? farTrace.FindKernel("FilterFarIrradiance") : -1;
                this.compositeMaterial = compositeMaterial;
                this.deferred = deferred;
                renderPassEvent = RenderPassEvent.AfterRenderingOpaques;
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            public void Setup(WorldGiSettings settings, WorldGiCameraState state)
            {
                this.settings = settings;
                this.state = state;
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                if (settings == null || state == null)
                    return;

                var renderer = renderingData.cameraData.renderer;
                var colorTarget = renderer.cameraColorTargetHandle;
                var depthTarget = renderer.cameraDepthTargetHandle;

                var cmd = CommandBufferPool.Get();
                Matrix4x4 vp = renderingData.cameraData.GetGPUProjectionMatrix() * renderingData.cameraData.GetViewMatrix();
                Matrix4x4 invVp = vp.inverse;

                using (new ProfilingScope(cmd, sampler))
                {
                    bool farFieldActive = settings.enableFarField && voxelClipmap != null && voxelClipmap.IsValid &&
                                          voxelSource != null && voxelSource.IsValid;
                    if (farFieldActive)
                    {
                        using (new ProfilingScope(cmd, farFieldSampler))
                        {
                            voxelClipmap.Update(cmd, ref renderingData, settings, voxelSource);
                        }
                    }

                    bool traceFar = farFieldActive && farTraceKernel >= 0 && settings.farFieldStrength > 1e-4f;
                    if (traceFar)
                    {
                        int width = state.Width;
                        int height = state.Height;
                        var screenSize = new Vector4(width, height, 1f / width, 1f / height);

                        int farWidth = state.FarIrradiance.rt.width;
                        int farHeight = state.FarIrradiance.rt.height;
                        var farGrid = new Vector4(farWidth, farHeight, WorldGiCameraState.FarTraceStride, WorldGiCameraState.FarTraceStride / 2);
                        bool useFilter = farFilterKernel >= 0 && state.FarIrradianceRaw != null;
                        RTHandle traceTarget = useFilter ? state.FarIrradianceRaw : state.FarIrradiance;
                        cmd.SetComputeVectorParam(farTrace, FarGridId, farGrid);
                        cmd.SetComputeVectorParam(farTrace, NearGridId, state.NearGrid);
                        cmd.SetComputeMatrixParam(farTrace, InvVpId, invVp);
                        cmd.SetComputeVectorParam(farTrace, FarScreenSizeId, screenSize);
                        cmd.SetComputeVectorParam(farTrace, SkyColorId, settings.FarDiffuseSkyRadiance);
                        cmd.SetComputeVectorArrayParam(farTrace, LevelParamsId, voxelClipmap.LevelParams);
                        cmd.SetComputeVectorArrayParam(farTrace, LevelOriginsId, voxelClipmap.LevelOrigins);
                        voxelClipmap.BindComputeSamplingTextures(cmd, farTrace, farTraceKernel);
                        voxelClipmap.BindSurfaceLight(cmd, farTrace, farTraceKernel);
                        cmd.SetComputeTextureParam(farTrace, farTraceKernel, HiZDepthId, state.HiZDepth);
                        cmd.SetComputeTextureParam(farTrace, farTraceKernel, BentNormalRawId, state.BentNormalRaw);
                        cmd.SetComputeTextureParam(farTrace, farTraceKernel, ResolvedGeoId, state.TemporalGeo[state.WriteIndex]);
                        cmd.SetComputeTextureParam(farTrace, farTraceKernel, FarIrradianceId, traceTarget);
                        cmd.DispatchCompute(farTrace, farTraceKernel, (farWidth + 7) / 8, (farHeight + 7) / 8, 1);

                        if (useFilter)
                        {
                            // Single-pass 4-tap cross plane- & normal-preserving bilateral filter on the half-res grid.
                            cmd.SetComputeIntParam(farTrace, FarFilterStrideId, 0);
                            cmd.SetComputeTextureParam(farTrace, farFilterKernel, HiZDepthId, state.HiZDepth);
                            cmd.SetComputeTextureParam(farTrace, farFilterKernel, ResolvedGeoId, state.TemporalGeo[state.WriteIndex]);
                            cmd.SetComputeTextureParam(farTrace, farFilterKernel, FarIrradianceInId, state.FarIrradianceRaw);
                            cmd.SetComputeTextureParam(farTrace, farFilterKernel, FarIrradianceId, state.FarIrradiance);
                            cmd.DispatchCompute(farTrace, farFilterKernel, (farWidth + 7) / 8, (farHeight + 7) / 8, 1);

                            cmd.SetGlobalVector(FarScreenSizeId, screenSize);
                            cmd.SetGlobalVector(FarGridId, farGrid);
                            cmd.SetGlobalTexture(FarIrradianceId, state.FarIrradiance.nameID);
                            cmd.SetGlobalTexture(ResolvedGeoId, state.TemporalGeo[state.WriteIndex].nameID);
                        }
                        else
                        {
                            cmd.SetGlobalVector(FarScreenSizeId, screenSize);
                            cmd.SetGlobalVector(FarGridId, farGrid);
                            cmd.SetGlobalTexture(FarIrradianceId, state.FarIrradiance.nameID);
                            cmd.SetGlobalTexture(ResolvedGeoId, state.TemporalGeo[state.WriteIndex].nameID);
                        }
                    }

                    bool specularActive = settings.enableSpecularGi && ssr != null && ssr.IsValid &&
                                          (settings.specularStrength * settings.stylizedSpecularScale > 1e-4f ||
                                           settings.debugView == WorldGiSettings.DebugView.Specular);
                    bool doBounce = settings.nearBounceStrength > 1e-4f || settings.shadowTintStrength > 1e-4f ||
                                    traceFar;
                    bool hasForwardAlbedo = false;

                    if (doBounce && settings.captureForwardOnlyAlbedo && state.ForwardAlbedo != null && state.ForwardCaptureDepth != null)
                    {
                        var desc = renderingData.cameraData.cameraTargetDescriptor;
                        desc.msaaSamples = 1;
                        desc.bindMS = false;
                        desc.depthBufferBits = 0;
                        desc.useMipMap = false;
                        desc.autoGenerateMips = false;
                        RenderingUtils.ReAllocateIfNeeded(ref forwardScratchRadiance, desc,
                            FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiForwardScratch");

                        forwardCaptureTargets[0] = forwardScratchRadiance.nameID;
                        forwardCaptureTargets[1] = state.ForwardAlbedo.nameID;
                        cmd.SetRenderTarget(forwardCaptureTargets, state.ForwardCaptureDepth.nameID);
                        cmd.ClearRenderTarget(true, true, Color.clear);
                        context.ExecuteCommandBuffer(cmd);
                        cmd.Clear();

                        var drawing = CreateDrawingSettings(EnhancedGiDiffuseSourceTag, ref renderingData, SortingCriteria.CommonOpaque);
                        var filtering = new FilteringSettings(RenderQueueRange.opaque);
                        context.DrawRenderers(renderingData.cullResults, ref drawing, ref filtering);
                        cmd.SetGlobalTexture(ForwardAlbedoId, state.ForwardAlbedo.nameID);
                        hasForwardAlbedo = true;
                    }

                    cmd.SetGlobalTexture(HiZDepthId, state.HiZDepth.nameID);
                    cmd.SetGlobalMatrix(InvVpId, invVp);
                    cmd.SetGlobalVector(FarParamsId, new Vector4(
                        traceFar ? 1.0f : 0.0f,
                        settings.farFieldStrength,
                        settings.farOcclusionFloor,
                        specularActive ? settings.specularStrength * settings.stylizedSpecularScale : 0.0f));

                    if (doBounce || specularActive)
                    {
                        cmd.SetGlobalTexture(ResolvedBounceId, state.TemporalBounce[state.WriteIndex].nameID);
                        cmd.SetGlobalTexture(BentNormalRawId, state.BentNormalRaw.nameID);
                        cmd.SetGlobalVector(StylizeParamsId, new Vector4(
                            settings.bounceSaturation,
                            settings.shadowTintStrength,
                            deferred ? 1.0f : 0.0f,
                            hasForwardAlbedo ? 1.0f : 0.0f));
                        cmd.SetGlobalVector(ShadowTintId, settings.shadowTint.linear);

                        if (doBounce)
                        {
                            CoreUtils.SetRenderTarget(cmd, colorTarget, depthTarget);
                            CoreUtils.DrawFullScreen(cmd, compositeMaterial, shaderPassId: 0);
                        }
                    }

                    // Run SSR against previous frame's full lit radiance (including conductors/specular GI)
                    // with seamless fallback to the voxel clipmap, then composite specular and capture once.
                    if (specularActive)
                    {
                        using (new ProfilingScope(cmd, ssrSampler))
                        {
                            ssr.Execute(cmd, ref renderingData.cameraData, settings, state, voxelClipmap, farFieldActive, traceFar, deferred);
                        }
                        cmd.SetGlobalTexture(SpecularFilteredId, state.SpecularHistory[state.WriteIndex].nameID);

                        if (settings.specularStrength * settings.stylizedSpecularScale > 1e-4f)
                        {
                            CoreUtils.SetRenderTarget(cmd, colorTarget, depthTarget);
                            CoreUtils.DrawFullScreen(cmd, compositeMaterial, shaderPassId: 3);
                        }
                    }
                    else
                    {
                        state.SpecularHistoryValid = false;
                    }

                    // Single post-opaque + post-GI + post-specular capture shared by next-frame SSILVB and SSR.
                    depthAndCapture.CaptureOpaqueRadiance(cmd, colorTarget, state, compositeMaterial, settings.maxBounceRadiance);
                }

                context.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);

                state.AdvanceFrame(vp, renderingData.cameraData.camera.transform.position);
            }

            public void Dispose()
            {
                forwardScratchRadiance?.Release();
                forwardScratchRadiance = null;
            }
        }

        private sealed class DebugPass : ScriptableRenderPass
        {
            private static readonly int ResolvedBounceId = Shader.PropertyToID("_WorldGiResolvedBounce");
            private static readonly int BentNormalRawId = Shader.PropertyToID("_WorldGiBentNormalRaw");
            private static readonly int ResolvedGeoId = Shader.PropertyToID("_WorldGiResolvedGeo");
            private static readonly int PrevRadianceId = Shader.PropertyToID("_WorldGiPrevRadiance");
            private static readonly int HiZDepthId = Shader.PropertyToID("_WorldGiHiZDepth");
            private static readonly int SpecularFilteredId = Shader.PropertyToID("_WorldGiSpecularFiltered");
            private static readonly int DebugModeId = Shader.PropertyToID("_WorldGiDebugMode");

            private readonly Material compositeMaterial;
            private WorldGiSettings settings;
            private WorldGiCameraState state;

            public DebugPass(Material compositeMaterial)
            {
                this.compositeMaterial = compositeMaterial;
                renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing;
            }

            public void Setup(WorldGiSettings settings, WorldGiCameraState state)
            {
                this.settings = settings;
                this.state = state;
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                if (settings == null || state == null || settings.debugView == WorldGiSettings.DebugView.None)
                    return;

                // Note: state.AdvanceFrame already flipped WriteIndex, so ReadIndex holds the frame just written.
                int latest = state.ReadIndex;
                var cmd = CommandBufferPool.Get("WorldGI.DebugView");
                cmd.SetGlobalTexture(ResolvedBounceId, state.TemporalBounce[latest].nameID);
                cmd.SetGlobalTexture(BentNormalRawId, state.BentNormalRaw.nameID);
                cmd.SetGlobalTexture(ResolvedGeoId, state.TemporalGeo[latest].nameID);
                cmd.SetGlobalTexture(PrevRadianceId, state.PreviousRadiance.nameID);
                cmd.SetGlobalTexture(HiZDepthId, state.HiZDepth.nameID);
                if (state.SpecularHistory[latest] != null)
                    cmd.SetGlobalTexture(SpecularFilteredId, state.SpecularHistory[latest].nameID);
                cmd.SetGlobalInt(DebugModeId, (int)settings.debugView);

                CoreUtils.SetRenderTarget(cmd, renderingData.cameraData.renderer.cameraColorTargetHandle);
                CoreUtils.DrawFullScreen(cmd, compositeMaterial, shaderPassId: 2);
                context.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
            }
        }
    }
}

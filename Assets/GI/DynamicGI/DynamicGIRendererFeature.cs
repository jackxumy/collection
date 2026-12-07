using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.Lighting
{
    // Lumen-style ownership of indirect light in a forward renderer: the GI is traced after the depth/normals
    // prepass and the opaque materials (LtcAreaLit) apply it with their own full-resolution BRDF, replacing
    // URP's unoccluded SH ambient and reflection probes.
    public sealed class DynamicGIRendererFeature : ScriptableRendererFeature
    {
        // Uniform, not a keyword: see LtcAreaLighting.hlsl.
        internal static readonly int EnabledId = Shader.PropertyToID("_DynamicGIEnabled");
        [SerializeField] private Shader shader;
#if UNITY_EDITOR
        public static RenderTexture HistoryInspection;
        public static RenderTexture[] SupportInspection;
        public static ComputeBuffer HitCounts;
        public static ComputeBuffer TraceCoverage;
#endif
        private Material material;
        private GiPass pass;
        private KeywordPass disable;

        public override void Create()
        {
            Dispose(true);
            if (shader && shader.isSupported && SystemInfo.supports2DArrayTextures && SystemInfo.supportedRenderTargetCount >= 2 &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.Render))
            {
                material = CoreUtils.CreateEngineMaterial(shader);
                pass = new GiPass(material);
                disable = new KeywordPass();
            }
        }

        private static bool GetSettings(in CameraData data, out DynamicGlobalIllumination settings)
        {
            settings = null;
            return data.renderType == CameraRenderType.Base && data.camera.cameraType == CameraType.Game &&
                !data.camera.stereoEnabled && data.camera.TryGetComponent(out settings) &&
                settings.isActiveAndEnabled && (settings.intensity > 0f || settings.indirectOnly);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            var camera = renderingData.cameraData.camera;
            camera.TryGetComponent(out DynamicGlobalIllumination bakeSettings);
            if (!bakeSettings && camera.cameraType == CameraType.SceneView)
            {
                var mainCamera = Camera.main;
                if (mainCamera && mainCamera.gameObject.scene == UnityEngine.SceneManagement.SceneManager.GetActiveScene())
                    mainCamera.TryGetComponent(out bakeSettings);
            }
            bool hasBakedDiffuse = bakeSettings && bakeSettings.isActiveAndEnabled && bakeSettings.intensity > 0f &&
                renderingData.cameraData.renderType == CameraRenderType.Base && bakeSettings.HasBakedDiffuseSky;
            Shader.SetGlobalInt("_GiApplyBakedSky", hasBakedDiffuse ? 1 : 0);
            if (hasBakedDiffuse)
            {
                Shader.SetGlobalVector("_GiBakedSkyColor", (Vector4)bakeSettings.GetBakedSkyColor());
                Shader.SetGlobalFloat("_GiBakedSkyIntensity", bakeSettings.bakedSkyIntensity);
                Shader.SetGlobalFloat("_GiBakedSkyBlend", Mathf.Clamp01(bakeSettings.bakedSkyBlend));
            }
            if (pass != null && GetSettings(renderingData.cameraData, out var settings))
            {
                pass.Settings = settings;
                pass.BakedDiffuseSky = hasBakedDiffuse;
                renderer.EnqueuePass(pass);
                renderer.EnqueuePass(disable);
            }
            else
            {
                Shader.SetGlobalFloat(EnabledId, 0f);
                ClusterRenderer.ClearGiInputs(renderingData.cameraData.camera);
            }
        }

        protected override void Dispose(bool disposing)
        {
            pass?.Dispose();
            pass = null;
            disable = null;
            CoreUtils.Destroy(material);
            material = null;
            Shader.SetGlobalFloat(EnabledId, 0f);
            Shader.SetGlobalInt("_GiApplyBakedSky", 0);
        }

        private sealed class KeywordPass : ScriptableRenderPass
        {
            internal KeywordPass() => renderPassEvent = RenderPassEvent.AfterRenderingOpaques;

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                var commands = CommandBufferPool.Get("Dynamic GI disable");
                commands.SetGlobalFloat(EnabledId, 0f);
                commands.SetGlobalInt("_GiApplyBakedSky", 0);
                context.ExecuteCommandBuffer(commands);
                CommandBufferPool.Release(commands);
            }
        }

        private sealed class GiPass : ScriptableRenderPass
        {
            private static readonly int Probe = Shader.PropertyToID("_DynamicGIProbe");
            private static readonly int ProbeSpecular = Shader.PropertyToID("_DynamicGIProbeSpecular");
            private static readonly int History = Shader.PropertyToID("_DynamicGIHistory");
            private static readonly int HistorySpecular = Shader.PropertyToID("_DynamicGIHistorySpecular");
            private static readonly int Resolved = Shader.PropertyToID("_DynamicGIResolved");
            private static readonly int ResolvedSpecular = Shader.PropertyToID("_DynamicGIResolvedSpecular");
            private static readonly int DiffuseFull = Shader.PropertyToID("_DynamicGIDiffuseFull");
            private static readonly int SpecularFull = Shader.PropertyToID("_DynamicGISpecularFull");
            private readonly Material material;
            private readonly ProfilingSampler sampler = new ProfilingSampler("Dynamic diffuse GI");
            private readonly RenderTargetIdentifier[] targets = new RenderTargetIdentifier[2];
            private readonly RenderTargetIdentifier[] gatherTargets = new RenderTargetIdentifier[3];
            private static readonly int SampleOffset = Shader.PropertyToID("_DynamicGISampleOffset");
            private readonly bool supportsJitter = SystemInfo.supportedRenderTargetCount >= 3 &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_UNorm, FormatUsage.Render);
            private RTHandle sampleOffset, objectMotion;
            private ComputeShader gatherCompute;
            private bool gatherComputeUnavailable;
            private int gatherKernel, gatherDirectKernel = -1, candidateKernel = -1, resampleKernel = -1, gatherDispatches;
            private GraphicsBuffer candidates;
            private readonly GraphicsBuffer[] reservoirs = new GraphicsBuffer[2];
            private readonly RenderTargetIdentifier[] resolveTargets = new RenderTargetIdentifier[4];
            private readonly RTHandle[] historyNormal = new RTHandle[2], historyMoments = new RTHandle[2];
            private readonly RTHandle[] filteredDiffuse = new RTHandle[2], filteredVariance = new RTHandle[2];
            private readonly bool supportsGeometryHistory = SystemInfo.supportedRenderTargetCount >= 4 &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_UNorm, FormatUsage.Render) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_SFloat, FormatUsage.Render) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, FormatUsage.Render);
            private RTHandle samples, samplesSpecular, fullDiffuse, fullSpecular;
            private readonly RTHandle[] history = new RTHandle[2], historySpecular = new RTHandle[2];
            private Camera historyCamera;
            private Matrix4x4 historyVP, historyView;
            private Vector3 historyPosition;
            private int geometryRevision, lightingRevision, lastLightingChange, frame, previousConfiguration;
            private bool historyValid;
            private int stableViewFrames, previousTransformRevision;
            private const int StableViewConvergenceFrames = 32;
            private int write;
            private int motionDraws;
            internal DynamicGlobalIllumination Settings { private get; set; }
            internal bool BakedDiffuseSky { private get; set; }

            private GiVolume volume;
            private bool volumeFailed;
            private GiScreenProbes probes;
            private bool probesFailed;
            private RTHandle geometryPosition, geometryNormal, upsampled, upsampledSpecular;
            private readonly RTHandle[] fullHistory = new RTHandle[2], fullHistorySpecular = new RTHandle[2];
            private int fullWrite;
            private bool fullHistoryValid;

            internal GiPass(Material material)
            {
                this.material = material;
                // Depth, normals and smoothness exist; the opaque pass has not shaded anything yet.
                renderPassEvent = RenderPassEvent.AfterRenderingPrePasses;
                ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal);
            }

            private void Bind(CommandBuffer commands, RTHandle a, RTHandle b)
            {
                targets[0] = a.nameID;
                targets[1] = b.nameID;
                commands.SetRenderTarget(targets, a.nameID);
            }

            private static float RadicalInverse(int value, int radix)
            {
                float result = 0f;
                float digitWeight = 1f / radix;
                while (value > 0)
                {
                    result += (value % radix) * digitWeight;
                    value /= radix;
                    digitWeight /= radix;
                }
                return result;
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                if (Settings == null)
                    return;
                var data = renderingData.cameraData;
                var camera = data.camera;
                var commands = CommandBufferPool.Get("Dynamic diffuse GI");
                try
                {
                    commands.SetGlobalFloat(EnabledId, 0f);
                    Settings.Scene.CacheMembership = Settings.cacheSceneMembership;
                    if (!Settings.Scene.Bind(commands, camera, Settings.referenceMode))
                    {
                        historyValid = false;
                        fullHistoryValid = false;
                        context.ExecuteCommandBuffer(commands);
                        return;
                    }

                    var full = data.cameraTargetDescriptor;
                    full.useDynamicScale = false;
                    full.msaaSamples = 1;
                    full.bindMS = false;
                    full.depthBufferBits = 0;
                    full.useMipMap = false;
                    full.autoGenerateMips = false;
                    full.graphicsFormat = SystemInfo.IsFormatSupported(GraphicsFormat.B10G11R11_UFloatPack32, FormatUsage.Render)
                        ? GraphicsFormat.B10G11R11_UFloatPack32 : GraphicsFormat.R16G16B16A16_SFloat;
                    var descriptor = full;
                    int spacing = Settings.EffectiveSpacing(descriptor.width, descriptor.height);
                    descriptor.width = Mathf.Max(1, (descriptor.width + spacing - 1) / spacing);
                    descriptor.height = Mathf.Max(1, (descriptor.height + spacing - 1) / spacing);
                    descriptor.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                    bool resized = false;
                    for (int i = 0; i < 2; i++)
                    {
                        resized |= RenderingUtils.ReAllocateIfNeeded(ref history[i], descriptor, name: "Dynamic GI History " + i);
                        resized |= RenderingUtils.ReAllocateIfNeeded(ref historySpecular[i], descriptor, name: "Dynamic GI Specular History " + i);
                    }
                    RenderingUtils.ReAllocateIfNeeded(ref upsampled, full, name: "_DynamicGIUpsampled");
                    RenderingUtils.ReAllocateIfNeeded(ref upsampledSpecular, full, name: "_DynamicGIUpsampledSpecular");
                    // Full-resolution temporal history: rgb + eye depth / history length.
                    var fullHistoryDescriptor = full;
                    fullHistoryDescriptor.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                    bool fullResized = false;
                    for (int i = 0; i < 2; i++)
                    {
                        fullResized |= RenderingUtils.ReAllocateIfNeeded(ref fullHistory[i], fullHistoryDescriptor, name: "_DynamicGIDiffuseFull" + i);
                        fullResized |= RenderingUtils.ReAllocateIfNeeded(ref fullHistorySpecular[i], fullHistoryDescriptor, name: "_DynamicGISpecularFull" + i);
                    }
                    int fullCurrent = fullWrite, fullPrevious = 1 - fullWrite;
                    bool reference = Settings.referenceMode;
                    int skip = reference ? 0 : Shader.GetGlobalInt("_DynamicGIDebugSkip");
                    bool skipFullTemporal = (skip & 32) != 0;
                    fullDiffuse = skipFullTemporal ? upsampled : fullHistory[fullCurrent];
                    fullSpecular = skipFullTemporal ? upsampledSpecular : fullHistorySpecular[fullCurrent];

                    int current = write, previous = 1 - write;
                    bool jitter = supportsJitter && !reference;
                    bool geometryHistory = supportsGeometryHistory && !reference;
                    if (geometryHistory)
                    {
                        var geometryDescriptor = descriptor;
                        for (int i = 0; i < 2; i++)
                        {
                            geometryDescriptor.graphicsFormat = GraphicsFormat.R16G16_UNorm;
                            resized |= RenderingUtils.ReAllocateIfNeeded(ref historyNormal[i], geometryDescriptor, name: "GI history normal " + i);
                            geometryDescriptor.graphicsFormat = GraphicsFormat.R16G16_SFloat;
                            resized |= RenderingUtils.ReAllocateIfNeeded(ref historyMoments[i], geometryDescriptor, name: "GI history moments " + i);
                            geometryDescriptor.graphicsFormat = descriptor.graphicsFormat;
                            RenderingUtils.ReAllocateIfNeeded(ref filteredDiffuse[i], geometryDescriptor, name: "GI atrous diffuse " + i);
                            geometryDescriptor.graphicsFormat = GraphicsFormat.R16_SFloat;
                            RenderingUtils.ReAllocateIfNeeded(ref filteredVariance[i], geometryDescriptor, name: "GI atrous variance " + i);
                        }
                    }
                    int bounces = reference ? 8 : Mathf.Clamp(Settings.bounces, 1, 4);
                    float traceDistance = Mathf.Max(1f, Settings.traceDistance);
                    float reflections = Mathf.Clamp01(Settings.roughReflections);
                    if (Settings.distanceFieldTracing && volume == null && !volumeFailed)
                        volume = CreateVolume();
                    bool distanceField = Settings.distanceFieldTracing && volume != null;
                    bool screenProbes = Settings.screenProbes && distanceField && !reference;
                    if (screenProbes && probes == null && !probesFailed)
                        probes = CreateProbes();
                    screenProbes &= probes != null;
                    bool computeGather = jitter && distanceField && !screenProbes && !camera.orthographic &&
                        Shader.GetGlobalInt("_GiForceFragmentGather") == 0 && CanGatherInCompute();
                    bool reservoir = computeGather && Settings.reservoirSampling && candidateKernel >= 0 && resampleKernel >= 0;
                    int reuse = Shader.GetGlobalInt("_GiDisableReservoirReuse") == 0 ? 1 : 0;
                    if (reservoir)
                        ResizeReservoirs(descriptor.width * descriptor.height);
                    else
                        ReleaseReservoirs();
                    bool filterReflections = jitter && distanceField && (Settings.filterReflectionHitDistance || Shader.GetGlobalInt("_GiDebugReflectionFilter") != 0) &&
                        SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.Render);
                    bool stratifiedGather = !reference && Shader.GetGlobalInt("_GiDebugStratifiedGather") != 0;
                    bool directionBuckets = Shader.GetGlobalInt("_GiEnableDirectionBuckets") != 0;
                    var gatherDescriptor = descriptor;
                    gatherDescriptor.enableRandomWrite = computeGather;
                    resized |= RenderingUtils.ReAllocateIfNeeded(ref samples, gatherDescriptor, name: "_DynamicGIProbe");
                    resized |= RenderingUtils.ReAllocateIfNeeded(ref samplesSpecular, gatherDescriptor, name: "_DynamicGIProbeSpecular");
                    if (jitter)
                    {
                        gatherDescriptor.graphicsFormat = (computeGather || filterReflections) ? GraphicsFormat.R16G16B16A16_SFloat : GraphicsFormat.R16G16_UNorm;
                        resized |= RenderingUtils.ReAllocateIfNeeded(ref sampleOffset, gatherDescriptor, name: "_DynamicGISampleOffset");
                    }
                    float bakedDiffuseSky = BakedDiffuseSky ? Mathf.Clamp01(Settings.bakedSkyBlend) : 0f;
                    bool emitterCards = !reference && Shader.GetGlobalInt("_GiDisableEmitterCards") == 0;
                    int cacheDebug = reference ? 0 : Shader.GetGlobalInt("_DynamicGIDebugCache");
                    int worldDebug = screenProbes ? Shader.GetGlobalInt("_GiWorldDebug") : 0;
                    int clampMode = reference ? 0 : Shader.GetGlobalInt("_GiDebugHistoryClamp");
                    if (!reference && clampMode == 0 && Settings.toneMappedHistory)
                        clampMode = 2;
                    bool validateCacheNormal = geometryHistory && (cacheDebug & 16) != 0;
                    bool temporalFireflies = !reference && Shader.GetGlobalInt("_GiDebugTemporalFireflies") >= 0;
                    bool freezeJitter = jitter && Shader.GetGlobalInt("_GiDebugFreezeJitter") != 0;
                    bool rejectFireflies = !reference && Shader.GetGlobalInt("_GiDebugRejectFireflies") != 0;
                    bool specularUpsample = !reference && Shader.GetGlobalInt("_GiDebugSpecularUpsample") != 0;
                    bool ignoreObjectMotion = Shader.GetGlobalInt("_GiIgnoreObjectMotion") != 0;
                    // Default to reprojected spike rejection and the full-resolution clamp fallback.
                    // A negative debug value restores the original comparison path.
                    bool motionSpike = geometryHistory && Shader.GetGlobalInt("_GiDebugMotionSpike") >= 0;
                    bool fallbackBox = geometryHistory && Shader.GetGlobalInt("_GiDebugFallbackBox") >= 0;
                    int seedOffset = reference ? 0 : Shader.GetGlobalInt("_GiDebugSeedOffset");
                    int configuration = ((bounces, traceDistance, Settings.screenTraces, distanceField, reference, reflections),
                        (jitter, computeGather, computeGather && directionBuckets, geometryHistory, ignoreObjectMotion, spacing,
                            skip, Settings.EffectiveRayCount, Settings.quality, Settings.useQualityPreset, Settings.protectProbeResolution,
                            cacheDebug, worldDebug, clampMode, reservoir, reservoir ? reuse : 0, filterReflections, specularUpsample, rejectFireflies, freezeJitter, temporalFireflies, stratifiedGather),
                        (Settings.EffectiveVolumeResolution, Settings.volumeLevels, Settings.volumeExtent, Settings.nearTraceDistance, emitterCards, bakedDiffuseSky),
                        (screenProbes, Settings.screenProbeSpacing, Settings.importanceSampling, Settings.probeSpatialFilter, Settings.adaptiveProbes),
                        (Settings.worldProbes, Settings.worldProbeSpacing, Settings.worldProbeResolution, Settings.worldProbeLevels), seedOffset, fallbackBox, motionSpike).GetHashCode();
                    // Lighting edits keep the history: the variance clamp re-converges without a noise burst.
                    bool useHistory = !resized && historyValid && historyCamera == camera && previousConfiguration == configuration &&
                        geometryRevision == Settings.Scene.Revision;
                    Matrix4x4 view = data.GetViewMatrix();
                    Matrix4x4 viewProjection = data.GetGPUProjectionMatrix() * view;

                    commands.SetGlobalFloat("_DynamicGIIntensity", Mathf.Max(0f, Settings.intensity));
                    commands.SetGlobalFloat("_DynamicGIRoughReflections", reflections);
                    commands.SetGlobalFloat("_DynamicGIOnly", Settings.indirectOnly ? 1f : 0f);
                    commands.SetGlobalInt("_DynamicGIScreenProbes", screenProbes ? 1 : 0);
                    bool unchanged = useHistory && fullHistoryValid && !fullResized && viewProjection == historyVP &&
                        previousTransformRevision == Settings.Scene.TransformRevision &&
                        lightingRevision == Settings.Scene.LightingRevision;
                    stableViewFrames = unchanged ? Mathf.Min(StableViewConvergenceFrames, stableViewFrames + 1) : 0;
                    if (Settings.stabilizeStaticView && !reference && skip == 0 &&
                        stableViewFrames >= StableViewConvergenceFrames)
                    {
                        fullDiffuse = fullHistory[fullPrevious];
                        fullSpecular = fullHistorySpecular[fullPrevious];
                        PublishResult(commands, camera);
                        RestoreCameraTargets(commands, ref renderingData, camera, viewProjection);
                        context.ExecuteCommandBuffer(commands);
                        return;
                    }

                    using (new ProfilingScope(commands, sampler))
                    {
                        if (distanceField)
                        {
                            commands.BeginSample("GI.VolumeUpdate");
                            volume.Update(commands, Settings.Scene, camera, Settings.EffectiveVolumeResolution, Settings.volumeLevels,
                                Settings.volumeExtent, frame, seedOffset, traceDistance, (skip & 1) != 0, emitterCards, bakedDiffuseSky);
                            commands.EndSample("GI.VolumeUpdate");
                        }
                        commands.SetGlobalFloat("_DynamicGIVolumeEnabled", distanceField ? 1f : 0f);
                        CoreUtils.SetKeyword(material, "DYNAMIC_GI_REFERENCE", reference);
                        CoreUtils.SetKeyword(material, "DYNAMIC_GI_GEOMETRY_HISTORY", geometryHistory);
                        bool staticView = viewProjection == historyVP;
                        bool movingObjects = Settings.Scene.MovedMeshes.Count != 0;
                        bool stableLighting = lightingRevision == Settings.Scene.LightingRevision;
                        if (bakedDiffuseSky > 0f)
                        {
                            if (!stableLighting)
                                lastLightingChange = frame;
                            stableLighting = frame - lastLightingChange >= 8;
                        }
                        commands.SetGlobalFloat("_GiMotionSpike", motionSpike && !staticView && geometryHistory &&
                            temporalFireflies && useHistory && stableLighting && !movingObjects ? 1f : 0f);
                        commands.SetGlobalFloat("_GiTemporalFireflies",
                            temporalFireflies && useHistory && staticView && stableLighting && !movingObjects ? 1f : 0f);
                        bool geometryFilter = geometryHistory && (!staticView || movingObjects);
                        commands.SetGlobalFloat("_GiGeometryHistory", geometryFilter ? 1f : 0f);
                        commands.SetGlobalFloat("_GiSpecularUpsample", specularUpsample ? 1f : 0f);
                        commands.SetGlobalFloat("_GiFireflyRejection", rejectFireflies ? 1f : 0f);
                        commands.SetGlobalInt("_GiSkipStage", skip);
                        commands.SetGlobalFloat("_GiBakedDiffuseSky", bakedDiffuseSky);
                        commands.SetGlobalInt("_GiStratifiedGather", stratifiedGather ? 1 : 0);
                        commands.SetGlobalInt("_GiHistoryClampMode", clampMode);
                        commands.SetGlobalFloat("_GiReflectionFilter", filterReflections ? 1f : 0f);
                        commands.SetGlobalFloat("_DynamicGINearDistance", Mathf.Max(0.1f, Settings.nearTraceDistance));
                        int sequence = freezeJitter ? 1 : frame % 16 + 1;
                        var jitterOffset = new Vector4(Mathf.Floor(RadicalInverse(sequence, 2) * spacing),
                            Mathf.Floor(RadicalInverse(sequence, 3) * spacing), spacing, jitter ? 1f : 0f);
                        commands.SetGlobalVector("_DynamicGIJitter", jitterOffset);
                        commands.SetGlobalInt("_DynamicGIFrame", frame++);
                        commands.SetGlobalInt("_GiSeedOffset", seedOffset);
                        commands.SetGlobalInt("_GiFallbackBox", fallbackBox ? 1 : 0);
                        commands.SetGlobalInt("_DynamicGIBounces", bounces);
                        commands.SetGlobalInt("_DynamicGIRays", Settings.EffectiveRayCount);
                        commands.SetGlobalFloat("_DynamicGIDistance", traceDistance);
                        commands.SetGlobalInt("_DynamicGIScreenTraces", Settings.screenTraces ? 1 : 0);



                        commands.SetGlobalVector("_DynamicGIProbeSize", new Vector4(descriptor.width, descriptor.height,
                            1f / descriptor.width, 1f / descriptor.height));
                        commands.SetGlobalMatrix("_DynamicGIPreviousVP", historyVP);
                        commands.SetGlobalMatrix("_DynamicGIPreviousView", historyView);
                        commands.SetGlobalVector("_DynamicGIPreviousCamera", historyPosition);
                        commands.SetGlobalFloat("_DynamicGIUseHistory", useHistory ? 1f : 0f);
                        commands.SetGlobalInt("_GiValidateCacheNormal", validateCacheNormal ? 1 : 0);
                        commands.SetGlobalTexture("_GiPreviousNormal", (geometryHistory ? historyNormal[previous] : history[previous]).nameID);
                        commands.SetGlobalFloat("_DynamicGIStaticView", staticView ? 1f : 0f);
                        commands.SetGlobalTexture(History, history[previous].nameID);
                        commands.SetGlobalTexture(HistorySpecular, historySpecular[previous].nameID);
                        commands.SetGlobalVector("_GiScreenSize", new Vector4(full.width, full.height, 1f / full.width, 1f / full.height));
                        DrawObjectMotion(commands, full, useHistory && movingObjects && !reference && !ignoreObjectMotion);
                        if (screenProbes || computeGather)
                        {
                            // URP owns the prepass textures. Copy their decoded geometry into explicitly bound resources.
                            var geometry = full;
                            geometry.graphicsFormat = GraphicsFormat.R32G32B32A32_SFloat;
                            RenderingUtils.ReAllocateIfNeeded(ref geometryPosition, geometry, name: "_GiScreenPosition");
                            geometry.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                            RenderingUtils.ReAllocateIfNeeded(ref geometryNormal, geometry, name: "_GiScreenNormal");
                            Bind(commands, geometryPosition, geometryNormal);
                            commands.BeginSample("GI.ReceiverGeometry");
                            CoreUtils.DrawFullScreen(commands, material, shaderPassId: 3);
                            commands.EndSample("GI.ReceiverGeometry");
                        }
                        if (screenProbes)
                        {
                            commands.BeginSample("GI.ScreenProbes");
                            probes.Execute(commands, new GiScreenProbes.Inputs
                            {
                                scene = Settings.Scene,
                                volume = volume,
                                position = geometryPosition.nameID,
                                normal = geometryNormal.nameID,
                                history = history[previous].nameID,
                                historyNormal = (geometryHistory ? historyNormal[previous] : history[previous]).nameID,
                                validateCacheNormal = validateCacheNormal,
                                bakedDiffuseSky = bakedDiffuseSky,
                                width = full.width,
                                height = full.height,
                                tile = Settings.screenProbeSpacing,
                                frame = frame,
                                seedOffset = seedOffset,
                                debugCache = cacheDebug,
                                worldDebug = worldDebug,
                                traceDistance = traceDistance,
                                nearDistance = Mathf.Max(0.1f, Settings.nearTraceDistance),
                                importanceThreshold = 0.1f,
                                temporalWeight = viewProjection == historyVP ? 0.1f : 0.25f,
                                useHistory = useHistory,
                                importanceSampling = Settings.importanceSampling,
                                spatialFilter = Settings.probeSpatialFilter,
                                adaptive = Settings.adaptiveProbes,
                                worldProbes = Settings.worldProbes,
                                worldSpacing = Settings.worldProbeSpacing,
                                worldResolution = Settings.worldProbeResolution,
                                worldLevels = Settings.worldProbeLevels,
                                cameraPosition = camera.transform.position,
                                previousVP = historyVP,
                                previousView = historyView,
                                previousCamera = historyPosition
                            });
                            commands.EndSample("GI.ScreenProbes");
                        }

                        commands.BeginSample("GI.Gather");
                        if (computeGather)
                        {
                            DispatchGather(commands, camera, view, viewProjection, descriptor, full, jitterOffset, traceDistance,
                                reflections, bounces, useHistory, previous, directionBuckets, skip, reservoir, reuse, validateCacheNormal, stratifiedGather, bakedDiffuseSky, seedOffset);
                            commands.SetGlobalTexture(SampleOffset, sampleOffset.nameID);
                        }
                        else if (jitter)
                        {
                            gatherTargets[0] = samples.nameID;
                            gatherTargets[1] = samplesSpecular.nameID;
                            gatherTargets[2] = sampleOffset.nameID;
                            commands.SetRenderTarget(gatherTargets, samples.nameID);
                            CoreUtils.DrawFullScreen(commands, material, shaderPassId: 5);
                            commands.SetGlobalTexture(SampleOffset, sampleOffset.nameID);
                        }
                        else
                        {
                            Bind(commands, samples, samplesSpecular);
                            CoreUtils.DrawFullScreen(commands, material, shaderPassId: 0);
                        }
                        commands.EndSample("GI.Gather");
                        commands.BeginSample("GI.LowTemporal");
                        commands.SetGlobalTexture(Probe, samples.nameID);
                        commands.SetGlobalTexture(ProbeSpecular, samplesSpecular.nameID);
                        if (geometryHistory)
                        {
                            commands.SetGlobalTexture("_GiPreviousMoments", historyMoments[previous].nameID);
                            resolveTargets[0] = history[current].nameID;
                            resolveTargets[1] = historySpecular[current].nameID;
                            resolveTargets[2] = historyNormal[current].nameID;
                            resolveTargets[3] = historyMoments[current].nameID;
                            commands.SetRenderTarget(resolveTargets, history[current].nameID);
                        }
                        else
                            Bind(commands, history[current], historySpecular[current]);
                        CoreUtils.DrawFullScreen(commands, material, shaderPassId: 1);
                        commands.EndSample("GI.LowTemporal");
                        commands.SetGlobalTexture(ResolvedSpecular, historySpecular[current].nameID);
                        bool filterDiffuse = geometryFilter && (skip & 16) == 0;
                        commands.SetGlobalFloat("_GiHasFilteredVariance", filterDiffuse ? 1f : 0f);
                        if (geometryFilter && !filterDiffuse)
                        {
                            commands.SetGlobalTexture("_GiCurrentNormal", historyNormal[current].nameID);
                            commands.SetGlobalTexture("_GiCurrentMoments", historyMoments[current].nameID);
                        }
                        commands.BeginSample("GI.Atrous");
                        var resolvedDiffuse = filterDiffuse ? FilterDiffuse(commands, current) : history[current];
                        commands.EndSample("GI.Atrous");
                        commands.SetGlobalTexture(Resolved, resolvedDiffuse.nameID);
                        Bind(commands, upsampled, upsampledSpecular);
                        commands.BeginSample("GI.Upsample");
                        CoreUtils.DrawFullScreen(commands, material, shaderPassId: 2);
                        commands.EndSample("GI.Upsample");
                        commands.SetGlobalTexture("_DynamicGIUpsampled", upsampled.nameID);
                        commands.SetGlobalTexture("_DynamicGIUpsampledSpecular", upsampledSpecular.nameID);
                        commands.SetGlobalTexture("_DynamicGIFullHistory", fullHistory[fullPrevious].nameID);
                        commands.SetGlobalTexture("_DynamicGIFullHistorySpecular", fullHistorySpecular[fullPrevious].nameID);
                        commands.SetGlobalFloat("_DynamicGIFullHistoryValid", useHistory && fullHistoryValid && !fullResized ? 1f : 0f);
                        if (!skipFullTemporal)
                        {
                            Bind(commands, fullDiffuse, fullSpecular);
                            commands.BeginSample("GI.FullTemporal");
                            CoreUtils.DrawFullScreen(commands, material, shaderPassId: 4);
                            commands.EndSample("GI.FullTemporal");
#if UNITY_EDITOR
                            if (!reference && HistoryInspection)
                            {
                                commands.SetRenderTarget(HistoryInspection);
                                commands.SetGlobalInt("_GiInspectHistory", 1);
                                CoreUtils.DrawFullScreen(commands, material, shaderPassId: 4);
                                commands.SetGlobalInt("_GiInspectHistory", 0);
                            }
#endif
                        }
                        PublishResult(commands, camera);


                    }
                    RestoreCameraTargets(commands, ref renderingData, camera, viewProjection);
                    context.ExecuteCommandBuffer(commands);
                    write = previous;
                    fullWrite = fullPrevious;
                    fullHistoryValid = !skipFullTemporal;
                    historyCamera = camera;
                    historyView = view;
                    historyVP = viewProjection;
                    historyPosition = camera.transform.position;
                    previousConfiguration = configuration;
                    geometryRevision = Settings.Scene.Revision;
                    previousTransformRevision = Settings.Scene.TransformRevision;
                    lightingRevision = Settings.Scene.LightingRevision;
                    historyValid = true;
                }
                finally
                {
                    CommandBufferPool.Release(commands);
                }
            }

            private void PublishResult(CommandBuffer commands, Camera camera)
            {
                float intensity = Mathf.Max(0f, Settings.intensity);
                ClusterRenderer.SetGiInputs(camera, fullDiffuse.rt, fullSpecular.rt, intensity, Settings.indirectOnly);
                commands.SetGlobalTexture(DiffuseFull, fullDiffuse.nameID);
                commands.SetGlobalTexture(SpecularFull, fullSpecular.nameID);
                commands.SetGlobalFloat(EnabledId, 1f);
            }

            private static void RestoreCameraTargets(CommandBuffer commands, ref RenderingData data, Camera camera,
                Matrix4x4 viewProjection)
            {
                ClusterRenderer.NotifyDepthReady(commands, camera, data.cameraData.cameraTargetDescriptor.width,
                    data.cameraData.cameraTargetDescriptor.height, viewProjection);
                CoreUtils.SetRenderTarget(commands, data.cameraData.renderer.cameraColorTargetHandle,
                    data.cameraData.renderer.cameraDepthTargetHandle);
            }

            private bool CanGatherInCompute()
            {
                if (gatherCompute)
                    return true;
                if (gatherComputeUnavailable)
                    return false;
                gatherComputeUnavailable = true;
                if (!SystemInfo.supportsComputeShaders ||
                    !SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.LoadStore))
                    return false;
                gatherCompute = Resources.Load<ComputeShader>("GiGather");
                if (!gatherCompute || !gatherCompute.HasKernel("Gather"))
                {
                    gatherCompute = null;
                    return false;
                }
                gatherKernel = gatherCompute.FindKernel("Gather");
                if (gatherCompute.IsSupported(gatherKernel))
                {
                    gatherDirectKernel = FindSupportedKernel(gatherCompute, "GatherDirect");
                    candidateKernel = FindSupportedKernel(gatherCompute, "GatherCandidates");
                    resampleKernel = FindSupportedKernel(gatherCompute, "Resample");
                    return true;
                }
                gatherCompute = null;
                return false;
            }

            private static int FindSupportedKernel(ComputeShader compute, string kernel)
            {
                if (!compute.HasKernel(kernel))
                    return -1;
                int index = compute.FindKernel(kernel);
                return compute.IsSupported(index) ? index : -1;
            }

            private void ResizeReservoirs(int count)
            {
                if (candidates != null && candidates.count == count)
                    return;
                ReleaseReservoirs();
                const int stride = 6 * 4 * sizeof(float);
                candidates = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
                for (int i = 0; i < reservoirs.Length; i++)
                    reservoirs[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
            }

            private void ReleaseReservoirs()
            {
                candidates?.Dispose();
                candidates = null;
                for (int i = 0; i < reservoirs.Length; i++)
                {
                    reservoirs[i]?.Dispose();
                    reservoirs[i] = null;
                }
            }

            private void DispatchGather(CommandBuffer commands, Camera camera, Matrix4x4 view, Matrix4x4 viewProjection,
                RenderTextureDescriptor probe, RenderTextureDescriptor full, Vector4 jitter, float traceDistance, float reflections,
                int bounces, bool useHistory, int previous, bool directionBuckets, int skip, bool reservoir, int reuse, bool validateCacheNormal, bool stratifiedGather, float bakedDiffuseSky, int seedOffset)
            {
                var scene = Settings.Scene;
                var compute = gatherCompute;
                int kernel = reservoir ? candidateKernel :
                    !Settings.screenTraces && gatherDirectKernel >= 0 ? gatherDirectKernel : gatherKernel;
                GiVolume.BindScene(commands, compute, scene, kernel);
                volume.BindRead(commands, compute, kernel);
                commands.SetComputeVectorArrayParam(compute, "_GiVolumeLevels", volume.Levels);
                commands.SetComputeVectorArrayParam(compute, "_GiVolumeOrigins", volume.Origins);
                commands.SetComputeIntParam(compute, "_GiVolumeLevelCount", volume.LevelCount);
                commands.SetComputeIntParam(compute, "_GiVolumeResolution", volume.Resolution);
                commands.SetComputeIntParam(compute, "_DynamicGILightCount", scene.ActiveLights);
                commands.SetComputeIntParam(compute, "_DynamicGISurfaceCount", scene.Surfaces.count);
                commands.SetComputeVectorParam(compute, "_DynamicGISky", scene.FlatSky);
                commands.SetComputeVectorParam(compute, "_DynamicGISkyDecode", scene.SkyDecode);
                commands.SetComputeFloatParam(compute, "_DynamicGISkyCubeWeight", scene.SkyWeight);
                commands.SetComputeFloatParam(compute, "_DynamicGIDistance", traceDistance);
                commands.SetComputeFloatParam(compute, "_DynamicGINearDistance", Mathf.Max(0.1f, Settings.nearTraceDistance));
                commands.SetComputeFloatParam(compute, "_DynamicGIVolumeEnabled", 1f);
                commands.SetComputeIntParam(compute, "_DynamicGIFrame", frame - 1);
                commands.SetComputeIntParam(compute, "_GiSeedOffset", seedOffset);
                commands.SetComputeIntParam(compute, "_DynamicGIBounces", bounces);
                commands.SetComputeIntParam(compute, "_DynamicGIRays", Settings.EffectiveRayCount);
                commands.SetComputeFloatParam(compute, "_DynamicGIRoughReflections", reflections);
                commands.SetComputeIntParam(compute, "_DynamicGIScreenTraces", Settings.screenTraces ? 1 : 0);
                commands.SetComputeIntParam(compute, "_DynamicGIDebugCache", Shader.GetGlobalInt("_DynamicGIDebugCache"));
                commands.SetComputeFloatParam(compute, "_DynamicGIUseHistory", useHistory ? 1f : 0f);
                commands.SetComputeMatrixParam(compute, "_DynamicGIPreviousView", historyView);
                commands.SetComputeMatrixParam(compute, "_DynamicGIPreviousVP", historyVP);
                commands.SetComputeVectorParam(compute, "_DynamicGIPreviousCamera", historyPosition);
                commands.SetComputeTextureParam(compute, kernel, "_DynamicGIHistory", history[previous].nameID);
                commands.SetComputeIntParam(compute, "_GiValidateCacheNormal", validateCacheNormal ? 1 : 0);
                commands.SetComputeTextureParam(compute, kernel, "_GiPreviousNormal",
                    (supportsGeometryHistory ? historyNormal[previous] : history[previous]).nameID);
                commands.SetComputeMatrixParam(compute, "_GiGatherView", view);
                commands.SetComputeMatrixParam(compute, "_GiGatherViewProjection", viewProjection);
                commands.SetComputeVectorParam(compute, "_GiGatherCamera", camera.transform.position);
                commands.SetComputeVectorParam(compute, "_GiScreenSize", new Vector4(full.width, full.height, 1f / full.width, 1f / full.height));
                commands.SetComputeVectorParam(compute, "_DynamicGIProbeSize", new Vector4(probe.width, probe.height, 1f / probe.width, 1f / probe.height));
                commands.SetComputeVectorParam(compute, "_DynamicGIJitter", jitter);
                commands.SetComputeIntParam(compute, "_GiGatherBuckets", directionBuckets ? 1 : 0);
                commands.SetComputeIntParam(compute, "_GiSkipStage", skip);
                commands.SetComputeIntParam(compute, "_GiStratifiedGather", stratifiedGather ? 1 : 0);
                commands.SetComputeFloatParam(compute, "_GiBakedDiffuseSky", bakedDiffuseSky);
                commands.SetComputeTextureParam(compute, kernel, "_GiGatherPosition", geometryPosition.nameID);
                commands.SetComputeTextureParam(compute, kernel, "_GiGatherNormals", geometryNormal.nameID);
                commands.SetComputeTextureParam(compute, kernel, "_GiGatherDiffuse", samples.nameID);
                commands.SetComputeTextureParam(compute, kernel, "_GiGatherSpecular", samplesSpecular.nameID);
                commands.SetComputeTextureParam(compute, kernel, "_GiGatherSampleOffset", sampleOffset.nameID);
                int x = (probe.width + 7) / 8, y = (probe.height + 7) / 8;
                if (reservoir)
                    commands.SetComputeBufferParam(compute, kernel, "_GiCandidatesWrite", candidates);
#if UNITY_EDITOR
                if (HitCounts != null)
                {
                    commands.EnableShaderKeyword("GI_INSPECT_SDF");
                    commands.SetComputeBufferParam(compute, kernel, "_GiHitCounts", HitCounts);
                }
                bool inspectCoverage = TraceCoverage != null && !reservoir;
                if (inspectCoverage)
                {
                    if (TraceCoverage.count != 11 + probe.width * probe.height)
                        throw new System.InvalidOperationException("Trace coverage dimensions differ from the compute gather.");
                    commands.EnableShaderKeyword("GI_TRACE_COVERAGE");
                    commands.SetComputeBufferParam(compute, kernel, "_GiTraceCoverage", TraceCoverage);
                }
#endif
                commands.DispatchCompute(compute, kernel, x, y, 1);
#if UNITY_EDITOR
                if (HitCounts != null)
                    commands.DisableShaderKeyword("GI_INSPECT_SDF");
                if (inspectCoverage)
                    commands.DisableShaderKeyword("GI_TRACE_COVERAGE");
#endif
                if (reservoir)
                {
                    commands.SetComputeIntParam(compute, "_GiReservoirReuse", reuse);
                    float projection = 4f / (probe.height * Mathf.Max(0.001f, Mathf.Abs(camera.projectionMatrix.m11)));
                    commands.SetComputeVectorParam(compute, "_GiReservoirProjection", new Vector4(projection, 0f, 0f, 0f));
                    commands.SetComputeBufferParam(compute, resampleKernel, "_GiCandidates", candidates);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_GiPreviousReservoir", reservoirs[previous]);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_GiReservoirWrite", reservoirs[1 - previous]);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_DynamicGITriangles", scene.Triangles);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_DynamicGINodes", scene.Nodes);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_DynamicGIInstances", scene.Instances);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_DynamicGITlas", scene.Tlas);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_DynamicGIInstanceMaterials", scene.InstanceMaterials);
                    commands.SetComputeBufferParam(compute, resampleKernel, "_DynamicGISurfaces", scene.Surfaces);
                    commands.SetComputeTextureParam(compute, resampleKernel, "_DynamicGIAlbedo", scene.Albedo);
                    commands.SetComputeTextureParam(compute, resampleKernel, "_GiGatherDiffuse", samples.nameID);
                    commands.SetComputeTextureParam(compute, resampleKernel, "_GiGatherSpecular", samplesSpecular.nameID);
                    commands.DispatchCompute(compute, resampleKernel, x, y, 1);
                }
                gatherDispatches++;
            }

            private void DrawObjectMotion(CommandBuffer commands, RenderTextureDescriptor descriptor, bool enabled)
            {
                commands.SetGlobalFloat("_GiObjectMotionAvailable", enabled ? 1f : 0f);
                if (!enabled)
                    return;
                descriptor.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                RenderingUtils.ReAllocateIfNeeded(ref objectMotion, descriptor, name: "GI object motion");
                CoreUtils.SetRenderTarget(commands, objectMotion, ClearFlag.Color, Color.clear);
                foreach (var moved in Settings.Scene.MovedMeshes)
                {
                    commands.SetGlobalMatrix("_GiPreviousObjectToWorld", moved.PreviousMatrix);
                    int subMeshes = Mathf.Min(moved.Materials.Length,
                        moved.Renderer.GetComponent<MeshFilter>().sharedMesh.subMeshCount);
                    for (int i = 0; i < subMeshes; i++)
                    {
                        if (!moved.Materials[i] || moved.Materials[i].renderQueue > (int)RenderQueue.GeometryLast)
                            continue;
                        commands.DrawRenderer(moved.Renderer, material, i, 7);
                        motionDraws++;
                    }
                }
                commands.SetGlobalTexture("_GiObjectMotion", objectMotion.nameID);
            }

            private RTHandle FilterDiffuse(CommandBuffer commands, int current)
            {
                commands.SetGlobalTexture("_GiCurrentNormal", historyNormal[current].nameID);
                commands.SetGlobalTexture("_GiCurrentMoments", historyMoments[current].nameID);
                var source = history[current];
                for (int i = 0; i < 3; i++)
                {
                    int destination = i & 1;
                    commands.SetGlobalInt("_GiAtrousStep", 1 << i);
                    commands.SetGlobalTexture("_GiAtrousDiffuse", source.nameID);
                    commands.SetGlobalTexture("_GiAtrousVariance", filteredVariance[1 - destination].nameID);
                    Bind(commands, filteredDiffuse[destination], filteredVariance[destination]);
                    CoreUtils.DrawFullScreen(commands, material, shaderPassId: 6);
#if UNITY_EDITOR
                    if (SupportInspection != null)
                    {
                        commands.SetRenderTarget(SupportInspection[i]);
                        commands.SetGlobalInt("_GiInspectSupport", 1);
                        CoreUtils.DrawFullScreen(commands, material, shaderPassId: 6);
                        commands.SetGlobalInt("_GiInspectSupport", 0);
                    }
#endif
                    source = filteredDiffuse[destination];
                }
                commands.SetGlobalTexture("_GiAtrousVariance", filteredVariance[0].nameID);
                return source;
            }

            // Created on first use so the compute shader is fully imported (scripts can reload before shaders).
            private GiVolume CreateVolume()
            {
                var shader = SystemInfo.supportsComputeShaders && SystemInfo.supports3DRenderTextures
                    ? Resources.Load<ComputeShader>("GiVolume") : null;
                try
                {
                    return shader ? new GiVolume(shader) : null;
                }
                catch (System.ArgumentException exception)
                {
                    volumeFailed = true;
                    Debug.LogError("Dynamic GI distance field disabled: " + exception.Message);
                    return null;
                }
            }

            private GiScreenProbes CreateProbes()
            {
                var shader = SystemInfo.supportsComputeShaders ? Resources.Load<ComputeShader>("GiScreenProbes") : null;
                try
                {
                    return shader ? new GiScreenProbes(shader) : null;
                }
                catch (System.ArgumentException exception)
                {
                    probesFailed = true;
                    Debug.LogError("Dynamic GI screen probes disabled: " + exception.Message);
                    return null;
                }
            }

            internal int VolumeRebuilds => volume?.RebuildCount ?? 0;
            internal int MotionDraws => motionDraws;
            internal int GatherDispatches => gatherDispatches;
            internal int VolumeIncrementalRebuilds => volume?.IncrementalRebuildCount ?? 0;

            internal void Dispose()
            {
                ReleaseReservoirs();
                volume?.Dispose();
                probes?.Dispose();
                geometryPosition?.Release();
                geometryNormal?.Release();
                samples?.Release();
                samplesSpecular?.Release();
                sampleOffset?.Release();
                objectMotion?.Release();
                upsampled?.Release();
                upsampledSpecular?.Release();
                fullDiffuse = fullSpecular = null; // aliases of the full history pair
                for (int i = 0; i < 2; i++)
                {
                    fullHistory[i]?.Release();
                    fullHistorySpecular[i]?.Release();
                }
                for (int i = 0; i < 2; i++)
                {
                    history[i]?.Release();
                    historySpecular[i]?.Release();
                    historyNormal[i]?.Release();
                    historyMoments[i]?.Release();
                    filteredDiffuse[i]?.Release();
                    filteredVariance[i]?.Release();
                }
            }
        }
    }
}

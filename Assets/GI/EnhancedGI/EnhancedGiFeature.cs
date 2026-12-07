using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.EnhancedGI
{
    public sealed class EnhancedGiFeature : ScriptableRendererFeature
    {
        [SerializeField] Shader shader;
        [SerializeField] bool deferred;
        Material material;
        OcclusionPass occlusion;
        BouncePass bounce;
        VisibilityDebugPass visibilityDebug;

        public override void Create()
        {
            Dispose(true);
            if (!shader) return;
            material = CoreUtils.CreateEngineMaterial(shader);
            occlusion = new OcclusionPass(material, deferred);
            visibilityDebug = new VisibilityDebugPass(material);
            material.SetInt("_EnhancedGiLitStencil", deferred ? (int)CompareFunction.Equal : (int)CompareFunction.Always);
            bounce = new BouncePass(material, deferred);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
        {
            if (material == null || data.cameraData.cameraType != CameraType.Game ||
                data.cameraData.renderType != CameraRenderType.Base || data.cameraData.camera.stereoEnabled ||
                !data.cameraData.camera.TryGetComponent(out EnhancedGiCamera settings) ||
                !settings.isActiveAndEnabled) return;

            if (settings.occlusion > 0 || settings.debugView == EnhancedGiCamera.DebugView.Visibility)
                renderer.EnqueuePass(occlusion);
            if ((deferred || (settings.ltcDiffuseBounce && SystemInfo.supportedRenderTargetCount >= 2)) &&
                (settings.bounce > 0 || settings.debugView == EnhancedGiCamera.DebugView.BounceCoverage))
                renderer.EnqueuePass(bounce);
            if (settings.debugView == EnhancedGiCamera.DebugView.Visibility)
                renderer.EnqueuePass(visibilityDebug);
        }

        protected override void Dispose(bool disposing)
        {
            occlusion?.Dispose();
            occlusion = null;
            bounce?.Dispose();
            bounce = null;
            visibilityDebug = null;
            CoreUtils.Destroy(material);
            material = null;
        }

        static Vector4 Parameters(Camera camera, EnhancedGiCamera settings)
        {
            float projection = Mathf.Abs(camera.projectionMatrix.m11);
            return new Vector4(settings.radius, settings.occlusion, settings.bounce,
                camera.orthographic ? -projection : projection);
        }

        sealed class OcclusionPass : ScriptableRenderPass
        {
            sealed class History
            {
                public Camera camera;
                public RTHandle previous;
                public RTHandle current;
                public Matrix4x4 viewProjection;
                public int frame = -100;
                public Vector4 parameters;
            }

            static readonly int Ao = Shader.PropertyToID("_ScreenSpaceOcclusionTexture");
            static readonly int AoParameters = Shader.PropertyToID("_AmbientOcclusionParam");
            readonly Material material;
            readonly Dictionary<int, History> histories = new Dictionary<int, History>();
            readonly List<int> inactive = new List<int>();
            readonly ProfilingSampler sampler = new ProfilingSampler("Enhanced GI Occlusion");

            public OcclusionPass(Material material, bool deferred)
            {
                this.material = material;
                renderPassEvent = deferred ? RenderPassEvent.AfterRenderingGbuffer :
                    RenderPassEvent.AfterRenderingPrePasses + 1;
                ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal);
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                var camera = data.cameraData.camera;
                var settings = camera.GetComponent<EnhancedGiCamera>();
                var parameters = Parameters(camera, settings);
                int id = camera.GetInstanceID();
                inactive.Clear();
                foreach (var entry in histories)
                    if (!entry.Value.camera || Time.frameCount - entry.Value.frame > 120)
                        inactive.Add(entry.Key);
                foreach (int key in inactive)
                {
                    Release(histories[key]);
                    histories.Remove(key);
                }
                if (!histories.TryGetValue(id, out History history))
                {
                    history = new History { camera = camera };
                    histories.Add(id, history);
                }

                var descriptor = data.cameraData.cameraTargetDescriptor;
                descriptor.msaaSamples = 1;
                descriptor.depthBufferBits = 0;
                descriptor.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                bool resized = RenderingUtils.ReAllocateIfNeeded(ref history.current, descriptor,
                    FilterMode.Point, TextureWrapMode.Clamp, name: "_EnhancedGiAO");
                resized |= RenderingUtils.ReAllocateIfNeeded(ref history.previous, descriptor,
                    FilterMode.Point, TextureWrapMode.Clamp, name: "_EnhancedGiPreviousAO");
                var cmd = CommandBufferPool.Get();
                using (new ProfilingScope(cmd, sampler))
                {
                    cmd.SetGlobalVector("_EnhancedGiParams", parameters);
                    cmd.SetGlobalMatrix("_EnhancedGiPreviousVP", history.viewProjection);
                    cmd.SetGlobalMatrix("_EnhancedGiPreviousInvVP", history.viewProjection.inverse);
                    cmd.SetGlobalFloat("_EnhancedGiHistoryValid", !resized && history.parameters == parameters &&
                        history.frame == Time.frameCount - 1 ? 1 : 0);
                    cmd.SetGlobalTexture("_EnhancedGiHistory", history.previous.nameID);
                    CoreUtils.SetRenderTarget(cmd, history.current);
                    CoreUtils.DrawFullScreen(cmd, material, shaderPassId: 0);
                    cmd.SetGlobalTexture(Ao, history.current.nameID);
                    cmd.SetGlobalVector(AoParameters, new Vector4(1, 0, 0, 0));
                    CoreUtils.SetKeyword(cmd, "_SCREEN_SPACE_OCCLUSION", true);
                }
                context.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
                var previous = history.previous;
                history.previous = history.current;
                history.current = previous;
                history.frame = Time.frameCount;
                history.parameters = parameters;
                history.viewProjection = data.cameraData.GetGPUProjectionMatrix() * data.cameraData.GetViewMatrix();
            }

            public override void OnCameraCleanup(CommandBuffer cmd)
            {
                CoreUtils.SetKeyword(cmd, "_SCREEN_SPACE_OCCLUSION", false);
            }

            static void Release(History history)
            {
                history.previous?.Release();
                history.current?.Release();
            }

            public void Dispose()
            {
                foreach (var history in histories.Values) Release(history);
                histories.Clear();
            }
        }

        sealed class VisibilityDebugPass : ScriptableRenderPass
        {
            readonly Material material;

            public VisibilityDebugPass(Material material)
            {
                this.material = material;
                renderPassEvent = RenderPassEvent.BeforeRenderingPostProcessing;
            }

            public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
            {
                ConfigureTarget(data.cameraData.renderer.cameraColorTargetHandle);
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                var cmd = CommandBufferPool.Get("Enhanced GI Visibility Debug");
                CoreUtils.DrawFullScreen(cmd, material, shaderPassId: 2);
                context.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
            }
        }

        sealed class BouncePass : ScriptableRenderPass
        {
            readonly Material material;
            readonly ProfilingSampler sampler = new ProfilingSampler("Enhanced GI Diffuse Bounce");
            readonly bool deferred;
            static readonly ShaderTagId DiffuseSource = new ShaderTagId("EnhancedGiDiffuseSource");
            readonly RenderTargetIdentifier[] captureTargets = new RenderTargetIdentifier[2];
            RTHandle irradiance, sourceRadiance, sourceDiffuse, captureDepth;

            public void Dispose()
            {
                irradiance?.Release();
                sourceRadiance?.Release();
                sourceDiffuse?.Release();
                captureDepth?.Release();
                irradiance = sourceRadiance = sourceDiffuse = captureDepth = null;
            }

            public BouncePass(Material material, bool deferred)
            {
                this.material = material;
                this.deferred = deferred;
                renderPassEvent = deferred ? RenderPassEvent.AfterRenderingDeferredLights :
                    RenderPassEvent.AfterRenderingOpaques + 1;
                ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal);
            }

            public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
            {
                var renderer = data.cameraData.renderer;
                ConfigureTarget(renderer.cameraColorTargetHandle, renderer.cameraDepthTargetHandle);
                var descriptor = data.cameraData.cameraTargetDescriptor;
                descriptor.depthBufferBits = 0;
                descriptor.msaaSamples = 1;
                descriptor.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                if (!deferred)
                {
                    RenderingUtils.ReAllocateIfNeeded(ref sourceRadiance, descriptor,
                        FilterMode.Point, TextureWrapMode.Clamp, name: "_EnhancedGiLtcRadiance");
                    RenderingUtils.ReAllocateIfNeeded(ref sourceDiffuse, descriptor,
                        FilterMode.Point, TextureWrapMode.Clamp, name: "_EnhancedGiLtcDiffuse");
                    var depthDescriptor = descriptor;
                    depthDescriptor.graphicsFormat = GraphicsFormat.None;
                    depthDescriptor.depthStencilFormat = SystemInfo.GetGraphicsFormat(DefaultFormat.DepthStencil);
                    RenderingUtils.ReAllocateIfNeeded(ref captureDepth, depthDescriptor,
                        FilterMode.Point, TextureWrapMode.Clamp, name: "_EnhancedGiCaptureDepth");
                }
                descriptor.width = Mathf.Max(1, (descriptor.width + 1) / 2);
                descriptor.height = Mathf.Max(1, (descriptor.height + 1) / 2);
                RenderingUtils.ReAllocateIfNeeded(ref irradiance, descriptor,
                    FilterMode.Point, TextureWrapMode.Clamp, name: "_EnhancedGiIrradiance");
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                var camera = data.cameraData.camera;
                var cmd = CommandBufferPool.Get();
                using (new ProfilingScope(cmd, sampler))
                {
                    var settings = camera.GetComponent<EnhancedGiCamera>();
                    cmd.SetGlobalVector("_EnhancedGiParams", Parameters(camera, settings));
                    cmd.SetGlobalFloat("_EnhancedGiShowBounceCoverage",
                        settings.debugView == EnhancedGiCamera.DebugView.BounceCoverage ? 1 : 0);
                    cmd.SetGlobalFloat("_EnhancedGiUseLtc", deferred ? 0 : 1);
                    if (!deferred)
                    {
                        captureTargets[0] = sourceRadiance.nameID;
                        captureTargets[1] = sourceDiffuse.nameID;
                        cmd.SetRenderTarget(captureTargets, captureDepth.nameID);
                        cmd.ClearRenderTarget(true, true, Color.clear);
                        context.ExecuteCommandBuffer(cmd);
                        cmd.Clear();

                        var drawing = CreateDrawingSettings(DiffuseSource, ref data, SortingCriteria.CommonOpaque);
                        var filtering = new FilteringSettings(RenderQueueRange.opaque);
                        context.DrawRenderers(data.cullResults, ref drawing, ref filtering);
                        cmd.SetGlobalTexture("_EnhancedGiLtcRadiance", sourceRadiance.nameID);
                        cmd.SetGlobalTexture("_EnhancedGiLtcDiffuse", sourceDiffuse.nameID);
                    }
                    CoreUtils.SetRenderTarget(cmd, irradiance);
                    CoreUtils.DrawFullScreen(cmd, material, shaderPassId: 1);
                    cmd.SetGlobalTexture("_EnhancedGiIrradiance", irradiance.nameID);
                    var renderer = data.cameraData.renderer;
                    CoreUtils.SetRenderTarget(cmd, renderer.cameraColorTargetHandle, renderer.cameraDepthTargetHandle);
                    CoreUtils.DrawFullScreen(cmd, material, shaderPassId: 3);
                }
                context.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
            }
        }
    }
}



using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Water
{
    public sealed class WorldCloudRendererFeature : ScriptableRendererFeature
    {
        [SerializeField] private Shader compositeShader;
        private Material material;
        private CloudPass pass;
        private SkyPass sky;

        public override void Create()
        {
            CoreUtils.Destroy(material);
            sky?.Target?.Release();
            material = compositeShader != null ? CoreUtils.CreateEngineMaterial(compositeShader) : null;
            pass = material != null ? new CloudPass(material) : null;
            sky = material != null ? new SkyPass(material) : null;
        }

        private bool ShouldRender(in CameraData camera)
        {
            return pass != null && (Shader.GetGlobalFloat("_CollectionCloudsEnabled") > 0.5f ||
                Shader.GetGlobalVector("_WorldFogLayer").z > 0f ||
                Shader.GetGlobalFloat("_OceanOpticsActive") > .5f) &&
                camera.renderType == CameraRenderType.Base &&
                (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (ShouldRender(renderingData.cameraData))
            {
                bool ocean = Shader.GetGlobalFloat("_OceanOpticsActive") > .5f;
                CoreUtils.SetKeyword(material, "OCEAN_VOLUME_LOD", ocean);
                var inputs = ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Color;
                if (ocean) inputs |= ScriptableRenderPassInput.Normal;
                var camera = renderingData.cameraData.camera;
                float y = camera.transform.position.y;
                float floor = Shader.GetGlobalVector("_CollectionCloudLayer").x;
                // With fog below the cloud deck the two layers can be integrated
                // independently. Inside the deck keep exact per-pixel depth.
                pass.UseSky = ocean && !camera.orthographic && !camera.stereoEnabled &&
                    y < floor - 5 && y >= Shader.GetGlobalVector("_OceanOptics").x &&
                    Shader.GetGlobalVector("_WorldFogLayer").y <= floor &&
                    Shader.GetGlobalFloat("_CollectionCloudsEnabled") > .5f &&
                    Shader.GetGlobalFloat("_CollectionCloudCoverage") > 0 &&
                    camera.ViewportPointToRay(new Vector3(.5f,1,0)).direction.y > 0;
                if (pass.UseSky) renderer.EnqueuePass(sky);
                pass.ConfigureInput(inputs);
                renderer.EnqueuePass(pass);
            }
        }

        public override void SetupRenderPasses(ScriptableRenderer renderer, in RenderingData renderingData)
        {
            if (ShouldRender(renderingData.cameraData))
                pass.ColorTarget = renderer.cameraColorTargetHandle;
        }

        protected override void Dispose(bool disposing)
        {
            sky?.Target?.Release();
            sky = null;
            CoreUtils.Destroy(material);
            material = null;
            pass = null;
        }

        private sealed class SkyPass : ScriptableRenderPass
        {
            public RTHandle Target;
            readonly Material material;
            public SkyPass(Material material)
            {
                this.material = material;
                renderPassEvent = RenderPassEvent.AfterRenderingSkybox;
            }
            public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
            {
                var desc = data.cameraData.cameraTargetDescriptor;
                desc.width = (desc.width+1)/2;
                desc.height = (desc.height+1)/2;
                desc.depthBufferBits = 0;
                desc.msaaSamples = 1;
                desc.bindMS = false;
                desc.colorFormat = RenderTextureFormat.ARGBHalf;
                RenderingUtils.ReAllocateIfNeeded(ref Target, desc, FilterMode.Bilinear,
                    TextureWrapMode.Clamp, name: "_CloudSky");
                ConfigureTarget(Target);
            }
            public override void Execute(ScriptableRenderContext context, ref RenderingData data)
            {
                var cmd = CommandBufferPool.Get("Half resolution sky clouds");
                cmd.SetGlobalVector("_CloudSkyInvSize",new Vector4(1f/Target.rt.width,1f/Target.rt.height,0,0));
                CoreUtils.DrawFullScreen(cmd,material,shaderPassId:1);
                cmd.SetGlobalTexture("_CloudSky",Target.nameID);
                context.ExecuteCommandBuffer(cmd);
                CommandBufferPool.Release(cmd);
            }
        }

        private sealed class CloudPass : ScriptableRenderPass
        {
            public bool UseSky;
            private static readonly int ShadowCascadeCount = Shader.PropertyToID("_FogSceneShadowCascades");
            private readonly Material material;
            public RTHandle ColorTarget { get; set; }

            public CloudPass(Material material)
            {
                this.material = material;
                renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            }

            public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData renderingData)
            {
                ConfigureTarget(ColorTarget);
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                var commands = CommandBufferPool.Get("World volumetric clouds and fog");
                int lightIndex = renderingData.lightData.mainLightIndex;
                int cascades = 0;
                if (renderingData.shadowData.supportsMainLightShadows && lightIndex >= 0 &&
                    renderingData.cameraData.maxShadowDistance > 0f &&
                    !CoreUtils.IsSceneLightingDisabled(renderingData.cameraData.camera))
                {
                    Light light = renderingData.lightData.visibleLights[lightIndex].light;
                    if (light != null && light.type == LightType.Directional && light.shadows != LightShadows.None &&
                        renderingData.cullResults.GetShadowCasterBounds(lightIndex, out _))
                        cascades = renderingData.shadowData.mainLightShadowCascadesCount;
                }
                commands.SetGlobalInt(ShadowCascadeCount, cascades);
                commands.SetGlobalFloat("_UseCloudSky",UseSky ? 1f : 0f);
                CoreUtils.DrawFullScreen(commands, material, shaderPassId:0);
                context.ExecuteCommandBuffer(commands);
                CommandBufferPool.Release(commands);
            }
        }
    }
}

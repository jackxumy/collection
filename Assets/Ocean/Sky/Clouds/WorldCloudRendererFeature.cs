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

        public override void Create()
        {
            CoreUtils.Destroy(material);
            material = compositeShader != null ? CoreUtils.CreateEngineMaterial(compositeShader) : null;
            pass = material != null ? new CloudPass(material) : null;
        }

        private bool ShouldRender(in CameraData camera)
        {
            return pass != null && (Shader.GetGlobalFloat("_VoxelCloudsEnabled") > 0.5f ||
                Shader.GetGlobalVector("_WorldFogLayer").z > 0f ||
                Shader.GetGlobalFloat("_OceanOpticsActive") > .5f) &&
                camera.renderType == CameraRenderType.Base &&
                (camera.cameraType == CameraType.Game || camera.cameraType == CameraType.SceneView);
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (ShouldRender(renderingData.cameraData))
            {
                var inputs = ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Color;
                if (Shader.GetGlobalFloat("_OceanOpticsActive") > .5f)
                    inputs |= ScriptableRenderPassInput.Normal;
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
            CoreUtils.Destroy(material);
            material = null;
            pass = null;
        }

        private sealed class CloudPass : ScriptableRenderPass
        {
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
                CoreUtils.DrawFullScreen(commands, material);
                context.ExecuteCommandBuffer(commands);
                CommandBufferPool.Release(commands);
            }
        }
    }
}

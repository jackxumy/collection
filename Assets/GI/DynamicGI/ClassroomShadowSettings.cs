using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.Lighting
{
    // Indoor sun shadow range for this camera only. The project's shared URP assets are tuned for the ocean (650 m
    // shadow distance), which spreads the sun's shadow map so thinly that indoor window frames and blinds cast wavy,
    // bent shadows. URP reads the distance while it sets up each camera, so it is overridden around this camera's
    // rendering and restored right after: nothing is written to the asset or project settings. The asset's cascade
    // split fractions still apply (read-only in URP 14): about 1 / 3.3 / 9 / 25 m at the default 25 m.
    [ExecuteAlways, RequireComponent(typeof(Camera)), DisallowMultipleComponent]
    public sealed class ClassroomShadowSettings : MonoBehaviour
    {
        [Min(1f)] public float shadowDistance = 25f;

        private Camera target;
        private UniversalRenderPipelineAsset overridden;
        private float savedDistance;

        private void OnEnable()
        {
            target = GetComponent<Camera>();
            RenderPipelineManager.beginCameraRendering += Begin;
            RenderPipelineManager.endCameraRendering += End;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= Begin;
            RenderPipelineManager.endCameraRendering -= End;
            Restore();
        }

        private void Begin(ScriptableRenderContext context, Camera camera)
        {
            if (camera != target || overridden != null || !(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset))
                return;
            overridden = asset;
            savedDistance = asset.shadowDistance;
            asset.shadowDistance = shadowDistance;
        }

        private void End(ScriptableRenderContext context, Camera camera)
        {
            if (camera == target)
                Restore();
        }

        private void Restore()
        {
            if (overridden == null)
                return;
            overridden.shadowDistance = savedDistance;
            overridden = null;
        }
    }
}

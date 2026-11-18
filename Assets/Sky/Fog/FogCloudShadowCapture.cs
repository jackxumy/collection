using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    internal sealed class FogCloudShadowCapture
    {
        private const int Size = 512;
        private const float Width = 14000f;
        private RenderTexture texture;
        private double captureTime = double.NegativeInfinity;
        private Vector2 captureCenter;

        public void Invalidate() => captureTime = double.NegativeInfinity;

        public void Disable()
        {
            Shader.SetGlobalVector("_FogCloudShadowRegion", Vector4.zero);
            Invalidate();
        }

        public void Release()
        {
            Disable();
            if (texture != null)
                texture.Release();
            CoreUtils.Destroy(texture);
            texture = null;
        }

        public void Capture(ScriptableRenderContext context, Material material, Vector2 center, bool animated, double now)
        {
            int pass = material.FindPass("FogCloudShadow");
            if (pass < 0 || !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RHalf))
            {
                Disable();
                return;
            }

            double elapsed = now - captureTime;
            if (texture != null && texture.IsCreated() &&
                (center - captureCenter).sqrMagnitude < 500f * 500f && (!animated || elapsed < 0.25) &&
                !double.IsNegativeInfinity(captureTime))
                return;

            if (texture == null)
            {
                texture = new RenderTexture(Size, Size, 0,
                    RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear)
                {
                    name = "Fog cloud transmission",
                    hideFlags = HideFlags.HideAndDontSave,
                    useMipMap = true,
                    autoGenerateMips = false,
                    filterMode = FilterMode.Trilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
            }
            if (!texture.IsCreated() && !texture.Create())
            {
                Disable();
                return;
            }

            // Align adjacent captures to the same world-space texel lattice.
            const float metresPerTexel = Width / Size;
            center.x = Mathf.Round(center.x / metresPerTexel) * metresPerTexel;
            center.y = Mathf.Round(center.y / metresPerTexel) * metresPerTexel;
            Vector2 corner = center - Vector2.one * (Width * 0.5f);
            var commands = CommandBufferPool.Get("Capture fog cloud transmission");
            commands.SetGlobalVector("_FogCloudShadowRegion", new Vector4(corner.x, corner.y,
                1f / Width, 1f / metresPerTexel));
            commands.SetRenderTarget(texture);
            commands.SetViewport(new Rect(0, 0, Size, Size));
            CoreUtils.DrawFullScreen(commands, material, shaderPassId: pass);
            commands.GenerateMips(texture);
            commands.SetGlobalTexture("_FogCloudShadowTexture", texture);
            context.ExecuteCommandBuffer(commands);
            CommandBufferPool.Release(commands);
            captureTime = now;
            captureCenter = center;
        }
    }
}

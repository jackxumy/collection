using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    internal sealed class FogCloudShadowCapture
    {
        private const int Size = 512;
        private const float Width = 14000f;
        private const float Interval = .25f;
        private RenderTexture texture;
        private RenderTexture nextTexture;
        private float captureTime = float.NegativeInfinity;
        private float nextTime;
        private Vector2 captureCenter;
        private Vector4 region;

        public void Invalidate() => captureTime = float.NegativeInfinity;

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
            if (nextTexture != null)
                nextTexture.Release();
            CoreUtils.Destroy(texture);
            CoreUtils.Destroy(nextTexture);
            texture = nextTexture = null;
        }

        public void Capture(ScriptableRenderContext context, Material material, Vector2 center, bool animated, float now)
        {
            int pass = material.FindPass("FogCloudShadow");
            if (pass < 0 || !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RHalf))
            {
                Disable();
                return;
            }

            bool reset = float.IsNegativeInfinity(captureTime) || (center - captureCenter).sqrMagnitude >= 500f * 500f ||
                now < captureTime || texture == null || !texture.IsCreated() ||
                (animated && (nextTexture == null || !nextTexture.IsCreated() || nextTime <= captureTime ||
                    now - nextTime >= Interval));
            if (reset)
            {
                if (!EnsureTexture(ref texture) || (animated && !EnsureTexture(ref nextTexture)))
                {
                    Disable();
                    return;
                }
                // Keep adjacent captures on the same world-space texel lattice.
                const float metresPerTexel = Width / Size;
                center.x = Mathf.Round(center.x / metresPerTexel) * metresPerTexel;
                center.y = Mathf.Round(center.y / metresPerTexel) * metresPerTexel;
                captureCenter = center;
                Vector2 corner = center - Vector2.one * (Width * .5f);
                region = new Vector4(corner.x, corner.y, 1f / Width, 1f / metresPerTexel);
                captureTime = now;
                nextTime = animated ? now + Interval : now;
            }

            bool advance = animated && !reset && now >= nextTime;
            if (reset || advance)
            {
                var commands = CommandBufferPool.Get("Capture fog cloud transmission");
                commands.SetGlobalVector("_FogCloudShadowRegion", region);
                if (reset) Draw(commands, material, pass, texture, captureTime);
                if (advance)
                {
                    (texture, nextTexture) = (nextTexture, texture);
                    captureTime = nextTime;
                    nextTime += Interval;
                }
                if (animated) Draw(commands, material, pass, nextTexture, nextTime);
                commands.SetGlobalFloat("_CollectionTime", now);
                commands.SetGlobalTexture("_FogCloudShadowTexture", texture);
                commands.SetGlobalTexture("_FogCloudShadowNextTexture", animated ? nextTexture : texture);
                context.ExecuteCommandBuffer(commands);
                CommandBufferPool.Release(commands);
            }
            Shader.SetGlobalFloat("_FogCloudShadowBlend", animated ? Mathf.Clamp01((now - captureTime) / Interval) : 0f);
        }

        private static bool EnsureTexture(ref RenderTexture target)
        {
            if (target == null)
                target = new RenderTexture(Size, Size, 0, RenderTextureFormat.RHalf, RenderTextureReadWrite.Linear)
                {
                    name = "Fog cloud transmission",
                    hideFlags = HideFlags.HideAndDontSave,
                    useMipMap = true,
                    autoGenerateMips = false,
                    filterMode = FilterMode.Trilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
            return target.IsCreated() || target.Create();
        }

        private static void Draw(CommandBuffer commands, Material material, int pass, RenderTexture target, float time)
        {
            commands.SetGlobalFloat("_CollectionTime", time);
            commands.SetRenderTarget(target);
            commands.SetViewport(new Rect(0, 0, Size, Size));
            CoreUtils.DrawFullScreen(commands, material, shaderPassId: pass);
            commands.GenerateMips(target);
        }
    }
}

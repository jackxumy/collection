using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// Builds the 4-level Hi-Z depth pyramid in a single D3D11-safe compute dispatch
    /// and captures previous-frame opaque radiance for multi-bounce near-field GI.
    /// </summary>
    internal sealed class WorldGiDepthAndCapture
    {
        private static readonly int PrepassDepthId = Shader.PropertyToID("_WorldGiPrepassDepth");
        private static readonly int HiZMip0Id = Shader.PropertyToID("_WorldGiHiZMip0");
        private static readonly int HiZMip1Id = Shader.PropertyToID("_WorldGiHiZMip1");
        private static readonly int HiZMip2Id = Shader.PropertyToID("_WorldGiHiZMip2");
        private static readonly int HiZMip3Id = Shader.PropertyToID("_WorldGiHiZMip3");
        private static readonly int HiZSizeId = Shader.PropertyToID("_WorldGiHiZSize");
        private static readonly int SourceColorId = Shader.PropertyToID("_WorldGiCaptureSource");
        private static readonly int MaxBounceRadianceId = Shader.PropertyToID("_WorldGiMaxBounceRadiance");

        private readonly ComputeShader hizCompute;
        private readonly int buildHiZKernel;
        private readonly int buildFromAttachmentKernel;
        private readonly int[] hiZSize = new int[4];

        public bool IsValid => hizCompute != null && buildHiZKernel >= 0 && buildFromAttachmentKernel >= 0;

        public WorldGiDepthAndCapture(ComputeShader hizCompute)
        {
            this.hizCompute = hizCompute;
            buildHiZKernel = (hizCompute != null && hizCompute.HasKernel("BuildHiZ4Mips"))
                ? hizCompute.FindKernel("BuildHiZ4Mips")
                : -1;
            buildFromAttachmentKernel = hizCompute != null && hizCompute.HasKernel("BuildHiZ4MipsFromAttachment")
                ? hizCompute.FindKernel("BuildHiZ4MipsFromAttachment")
                : -1;
        }

        public void BuildHiZ(CommandBuffer cmd, WorldGiCameraState state, RTHandle prepassDepth)
        {
            if (!IsValid || state.HiZDepth == null)
                return;

            int width = state.Width;
            int height = state.Height;

            int kernel = prepassDepth != null ? buildFromAttachmentKernel : buildHiZKernel;
            if (prepassDepth != null)
                cmd.SetComputeTextureParam(hizCompute, kernel, PrepassDepthId, prepassDepth.nameID, 0, RenderTextureSubElement.Depth);
            cmd.SetComputeTextureParam(hizCompute, kernel, HiZMip0Id, state.HiZDepth, 0);
            cmd.SetComputeTextureParam(hizCompute, kernel, HiZMip1Id, state.HiZDepth, 1);
            cmd.SetComputeTextureParam(hizCompute, kernel, HiZMip2Id, state.HiZDepth, 2);
            cmd.SetComputeTextureParam(hizCompute, kernel, HiZMip3Id, state.HiZDepth, 3);
            hiZSize[0] = width;
            hiZSize[1] = height;
            cmd.SetComputeIntParams(hizCompute, HiZSizeId, hiZSize);
            cmd.DispatchCompute(hizCompute, kernel, (width + 7) / 8, (height + 7) / 8, 1);
        }

        public void CaptureOpaqueRadiance(CommandBuffer cmd, RTHandle cameraColor, WorldGiCameraState state,
            Material compositeMaterial, float maxBounceRadiance)
        {
            if (state.PreviousRadiance == null || compositeMaterial == null)
                return;

            cmd.SetGlobalTexture(SourceColorId, cameraColor.nameID);
            cmd.SetGlobalFloat(MaxBounceRadianceId, maxBounceRadiance);
            CoreUtils.SetRenderTarget(cmd, state.PreviousRadiance);
            CoreUtils.DrawFullScreen(cmd, compositeMaterial, shaderPassId: 1);
            state.RadianceValid = true;
        }
    }
}

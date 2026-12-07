using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// Dispatches half-resolution Hi-Z SSR with toroidal voxel specular fallback
    /// and roughness-adaptive bilateral filtering.
    /// </summary>
    internal sealed class WorldGiSsr
    {
        private static readonly int HiZDepthId = Shader.PropertyToID("_WorldGiHiZDepth");
        private static readonly int PrevRadianceId = Shader.PropertyToID("_WorldGiPrevRadiance");
        private static readonly int PrevGeoId = Shader.PropertyToID("_WorldGiPrevGeo");
        private static readonly int VoxelRadianceId = Shader.PropertyToID("_WorldGiVoxelRadiance");
        private static readonly int SpecularInputId = Shader.PropertyToID("_WorldGiSpecularInput");
        private static readonly int SpecularOutId = Shader.PropertyToID("_WorldGiSpecularOut");

        private static readonly int VpId = Shader.PropertyToID("_WorldGiVP");
        private static readonly int InvVpId = Shader.PropertyToID("_WorldGiInvVP");
        private static readonly int PrevVpId = Shader.PropertyToID("_WorldGiPrevVP");
        private static readonly int PrevInvVpId = Shader.PropertyToID("_WorldGiPrevInvVP");
        private static readonly int HalfSizeId = Shader.PropertyToID("_WorldGiHalfSize");
        private static readonly int CameraPosId = Shader.PropertyToID("_WorldGiCameraPos");
        private static readonly int SsrParamsId = Shader.PropertyToID("_WorldGiSsrParams");
        private static readonly int SsrFlagsId = Shader.PropertyToID("_WorldGiSsrFlags");
        private static readonly int SkyColorId = Shader.PropertyToID("_WorldGiSkyColor");
        private static readonly int LevelParamsId = Shader.PropertyToID("_WorldGiClipmapLevels");
        private static readonly int LevelOriginsId = Shader.PropertyToID("_WorldGiClipmapOrigins");

        private readonly ComputeShader ssrCompute;
        private readonly int traceKernel;
        private readonly int filterKernel;

        public bool IsValid => ssrCompute != null && traceKernel >= 0 && filterKernel >= 0;

        public WorldGiSsr(ComputeShader ssrCompute)
        {
            this.ssrCompute = ssrCompute;
            traceKernel = (ssrCompute != null && ssrCompute.HasKernel("TraceSsr"))
                ? ssrCompute.FindKernel("TraceSsr") : -1;
            filterKernel = (ssrCompute != null && ssrCompute.HasKernel("FilterSsr"))
                ? ssrCompute.FindKernel("FilterSsr") : -1;
        }

        public void Execute(
            CommandBuffer cmd,
            ref CameraData cameraData,
            WorldGiSettings settings,
            WorldGiCameraState state,
            WorldGiVoxelClipmap clipmap,
            bool farFieldActive,
            bool isDeferred)
        {
            if (!IsValid || state.SpecularRaw == null || state.SpecularFiltered == null)
                return;

            int halfW = Mathf.Max(1, (state.Width + 1) / 2);
            int halfH = Mathf.Max(1, (state.Height + 1) / 2);
            int groupsX = (halfW + 7) / 8;
            int groupsY = (halfH + 7) / 8;

            Matrix4x4 vp = cameraData.GetGPUProjectionMatrix() * cameraData.GetViewMatrix();
            Matrix4x4 invVp = vp.inverse;
            Vector3 camPos = cameraData.camera.transform.position;
            Color skyColor = RenderSettings.ambientSkyColor.linear * RenderSettings.ambientIntensity;

            Vector4 halfSize = new Vector4(halfW, halfH, 1.0f / halfW, 1.0f / halfH);

            // 1. Half-res Hi-Z SSR + Voxel Specular Fallback
            cmd.SetComputeMatrixParam(ssrCompute, VpId, vp);
            cmd.SetComputeMatrixParam(ssrCompute, InvVpId, invVp);
            cmd.SetComputeMatrixParam(ssrCompute, PrevVpId, state.PrevViewProj);
            cmd.SetComputeMatrixParam(ssrCompute, PrevInvVpId, state.PrevInvViewProj);
            cmd.SetComputeVectorParam(ssrCompute, HalfSizeId, halfSize);
            cmd.SetComputeVectorParam(ssrCompute, CameraPosId, camPos);
            cmd.SetComputeVectorParam(ssrCompute, SsrParamsId, new Vector4(
                settings.ssrMaxSteps,
                settings.ssrMaxDistance,
                settings.ssrMinSmoothness,
                (state.RadianceValid && state.HistoryValid) ? 1.0f : 0.0f));
            cmd.SetComputeVectorParam(ssrCompute, SsrFlagsId, new Vector4(
                farFieldActive ? 1.0f : 0.0f,
                settings.farSkyStrength,
                isDeferred ? 1.0f : 0.0f,
                state.FrameIndex));
            cmd.SetComputeVectorParam(ssrCompute, SkyColorId, skyColor);

            if (farFieldActive && clipmap != null && clipmap.CurrentRadiance != null)
            {
                cmd.SetComputeVectorArrayParam(ssrCompute, LevelParamsId, clipmap.LevelParams);
                cmd.SetComputeVectorArrayParam(ssrCompute, LevelOriginsId, clipmap.LevelOrigins);
                cmd.SetComputeTextureParam(ssrCompute, traceKernel, VoxelRadianceId, clipmap.CurrentRadiance);
            }

            cmd.SetComputeTextureParam(ssrCompute, traceKernel, HiZDepthId, state.HiZDepth);
            cmd.SetComputeTextureParam(ssrCompute, traceKernel, PrevRadianceId, state.PreviousRadiance);
            cmd.SetComputeTextureParam(ssrCompute, traceKernel, PrevGeoId, state.TemporalGeo[state.ReadIndex]);
            cmd.SetComputeTextureParam(ssrCompute, traceKernel, SpecularOutId, state.SpecularRaw);
            cmd.DispatchCompute(ssrCompute, traceKernel, groupsX, groupsY, 1);

            // 2. Roughness-Adaptive Bilateral Filter
            cmd.SetComputeMatrixParam(ssrCompute, InvVpId, invVp);
            cmd.SetComputeVectorParam(ssrCompute, HalfSizeId, halfSize);
            cmd.SetComputeVectorParam(ssrCompute, SsrFlagsId, new Vector4(
                farFieldActive ? 1.0f : 0.0f,
                settings.farSkyStrength,
                isDeferred ? 1.0f : 0.0f,
                state.FrameIndex));
            cmd.SetComputeTextureParam(ssrCompute, filterKernel, HiZDepthId, state.HiZDepth);
            cmd.SetComputeTextureParam(ssrCompute, filterKernel, SpecularInputId, state.SpecularRaw);
            cmd.SetComputeTextureParam(ssrCompute, filterKernel, SpecularOutId, state.SpecularFiltered);
            cmd.DispatchCompute(ssrCompute, filterKernel, groupsX, groupsY, 1);
        }
    }
}

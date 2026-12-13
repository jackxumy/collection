using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// Dispatches near-field SSILVB and unified full-resolution temporal stabilization.
    /// </summary>
    internal sealed class WorldGiNearField
    {
        private static readonly int HiZDepthId = Shader.PropertyToID("_WorldGiHiZDepth");
        private static readonly int PrevRadianceId = Shader.PropertyToID("_WorldGiPrevRadiance");
        private static readonly int PrevGeoId = Shader.PropertyToID("_WorldGiPrevGeo");
        private static readonly int NearBounceOutId = Shader.PropertyToID("_WorldGiNearBounceOut");
        private static readonly int BentNormalOutId = Shader.PropertyToID("_WorldGiBentNormalOut");

        private static readonly int NearBounceRawId = Shader.PropertyToID("_WorldGiNearBounceRaw");
        private static readonly int HistoryBounceId = Shader.PropertyToID("_WorldGiHistoryBounce");
        private static readonly int HistoryGeoId = Shader.PropertyToID("_WorldGiHistoryGeo");
        private static readonly int ResolvedBounceOutId = Shader.PropertyToID("_WorldGiResolvedBounceOut");
        private static readonly int ResolvedGeoOutId = Shader.PropertyToID("_WorldGiResolvedGeoOut");
        private static readonly int VisibilityOutId = Shader.PropertyToID("_WorldGiVisibilityOut");

        private static readonly int InvVpId = Shader.PropertyToID("_WorldGiInvVP");
        private static readonly int ViewId = Shader.PropertyToID("_WorldGiView");
        private static readonly int PrevVpId = Shader.PropertyToID("_WorldGiPrevVP");
        private static readonly int PrevInvVpId = Shader.PropertyToID("_WorldGiPrevInvVP");
        private static readonly int NearGridId = Shader.PropertyToID("_WorldGiNearGrid");
        private static readonly int ScreenSizeId = Shader.PropertyToID("_WorldGiScreenSize");
        private static readonly int CameraPosId = Shader.PropertyToID("_WorldGiCameraPos");
        private static readonly int CameraRightId = Shader.PropertyToID("_WorldGiCameraRight");
        private static readonly int CameraUpId = Shader.PropertyToID("_WorldGiCameraUp");
        private static readonly int NearParamsId = Shader.PropertyToID("_WorldGiNearParams");
        private static readonly int StrengthParamsId = Shader.PropertyToID("_WorldGiStrengthParams");
        private static readonly int FrameIndexId = Shader.PropertyToID("_WorldGiFrameIndex");
        private static readonly int TemporalParamsId = Shader.PropertyToID("_WorldGiTemporalParams");

        private readonly ComputeShader ssilvbCompute;
        private readonly ComputeShader temporalCompute;
        private readonly int ssilvbKernel;
        private readonly int temporalKernel;

        public bool IsValid => ssilvbCompute != null && temporalCompute != null && ssilvbKernel >= 0 && temporalKernel >= 0;

        public WorldGiNearField(ComputeShader ssilvbCompute, ComputeShader temporalCompute)
        {
            this.ssilvbCompute = ssilvbCompute;
            this.temporalCompute = temporalCompute;
            ssilvbKernel = (ssilvbCompute != null && ssilvbCompute.HasKernel("ComputeSsilvb"))
                ? ssilvbCompute.FindKernel("ComputeSsilvb")
                : -1;
            temporalKernel = (temporalCompute != null && temporalCompute.HasKernel("TemporalStabilize"))
                ? temporalCompute.FindKernel("TemporalStabilize")
                : -1;
        }

        public void Execute(CommandBuffer cmd, ref CameraData cameraData, WorldGiSettings settings, WorldGiCameraState state)
        {
            if (!IsValid)
                return;

            var camera = cameraData.camera;
            Matrix4x4 view = cameraData.GetViewMatrix();
            Matrix4x4 gpuProj = cameraData.GetGPUProjectionMatrix();
            Matrix4x4 vp = gpuProj * view;
            Matrix4x4 invVp = vp.inverse;

            float projScaleY = Mathf.Abs(camera.projectionMatrix.m11);
            if (camera.orthographic)
                projScaleY = -projScaleY;

            Vector4 screenSize = new Vector4(state.Width, state.Height, 1.0f / state.Width, 1.0f / state.Height);
            Vector3 camPos = camera.transform.position;
            Vector3 camRight = camera.transform.right;
            Vector3 camUp = camera.transform.up;

            int groupsX = (state.Width + 7) / 8;
            int groupsY = (state.Height + 7) / 8;

            // 1. SSILVB Near-Field Gather
            cmd.SetComputeMatrixParam(ssilvbCompute, InvVpId, invVp);
            cmd.SetComputeMatrixParam(ssilvbCompute, ViewId, view);
            cmd.SetComputeMatrixParam(ssilvbCompute, PrevVpId, state.PrevViewProj);
            cmd.SetComputeMatrixParam(ssilvbCompute, PrevInvVpId, state.PrevInvViewProj);
            cmd.SetComputeVectorParam(ssilvbCompute, ScreenSizeId, screenSize);
            cmd.SetComputeVectorParam(ssilvbCompute, NearGridId, state.NearGrid);
            cmd.SetComputeVectorParam(ssilvbCompute, CameraPosId, new Vector4(camPos.x, camPos.y, camPos.z, projScaleY));
            cmd.SetComputeVectorParam(ssilvbCompute, CameraRightId, camRight);
            cmd.SetComputeVectorParam(ssilvbCompute, CameraUpId, camUp);
            cmd.SetComputeVectorParam(ssilvbCompute, NearParamsId, new Vector4(
                settings.nearRadius, settings.sliceCount, settings.stepsPerSide, settings.surfaceThickness));
            cmd.SetComputeVectorParam(ssilvbCompute, StrengthParamsId, new Vector4(
                settings.occlusionStrength, settings.nearBounceStrength, settings.occlusionContrast,
                (state.RadianceValid && state.HistoryValid) ? 1.0f : 0.0f));
            cmd.SetComputeIntParam(ssilvbCompute, FrameIndexId, state.FrameIndex);

            cmd.SetComputeTextureParam(ssilvbCompute, ssilvbKernel, HiZDepthId, state.HiZDepth);
            cmd.SetComputeTextureParam(ssilvbCompute, ssilvbKernel, PrevRadianceId, state.PreviousRadiance);
            cmd.SetComputeTextureParam(ssilvbCompute, ssilvbKernel, PrevGeoId, state.TemporalGeo[state.ReadIndex]);
            cmd.SetComputeTextureParam(ssilvbCompute, ssilvbKernel, NearBounceOutId, state.NearBounceRaw);
            cmd.SetComputeTextureParam(ssilvbCompute, ssilvbKernel, BentNormalOutId, state.BentNormalRaw);

            cmd.DispatchCompute(ssilvbCompute, ssilvbKernel, ((int)state.NearGrid.x + 7) / 8, ((int)state.NearGrid.y + 7) / 8, 1);

            // 2. Unified Full-Resolution Temporal Stabilization
            cmd.SetComputeMatrixParam(temporalCompute, InvVpId, invVp);
            cmd.SetComputeMatrixParam(temporalCompute, PrevVpId, state.PrevViewProj);
            cmd.SetComputeMatrixParam(temporalCompute, PrevInvVpId, state.PrevInvViewProj);
            cmd.SetComputeVectorParam(temporalCompute, ScreenSizeId, screenSize);
            cmd.SetComputeVectorParam(temporalCompute, NearGridId, state.NearGrid);
            cmd.SetComputeVectorParam(temporalCompute, TemporalParamsId, new Vector4(
                settings.temporalStabilization ? 1.0f : 0.0f,
                settings.temporalHistoryWeight,
                settings.temporalClampGamma,
                state.HistoryValid ? 1.0f : 0.0f));

            cmd.SetComputeTextureParam(temporalCompute, temporalKernel, NearBounceRawId, state.NearBounceRaw);
            cmd.SetComputeTextureParam(temporalCompute, temporalKernel, HiZDepthId, state.HiZDepth);
            cmd.SetComputeTextureParam(temporalCompute, temporalKernel, HistoryBounceId, state.TemporalBounce[state.ReadIndex]);
            cmd.SetComputeTextureParam(temporalCompute, temporalKernel, HistoryGeoId, state.TemporalGeo[state.ReadIndex]);
            cmd.SetComputeTextureParam(temporalCompute, temporalKernel, ResolvedBounceOutId, state.TemporalBounce[state.WriteIndex]);
            cmd.SetComputeTextureParam(temporalCompute, temporalKernel, ResolvedGeoOutId, state.TemporalGeo[state.WriteIndex]);
            cmd.SetComputeTextureParam(temporalCompute, temporalKernel, VisibilityOutId, state.VisibilityTex);

            cmd.DispatchCompute(temporalCompute, temporalKernel, groupsX, groupsY, 1);
        }
    }
}

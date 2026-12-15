using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Experimental.Rendering;

public sealed class ClassroomBounce : ScriptableRendererFeature
{
    [SerializeField] ComputeShader solver;
    BouncePass pass;

    public override void Create()
    {
        pass?.Release();
        pass = null;
        if (solver && SystemInfo.supportsComputeShaders && SystemInfo.supportedRenderTargetCount >= 3 &&
            SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.LoadStore))
            pass = new BouncePass(solver);
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
    {
        var camera = data.cameraData.camera;
        var room = ClassroomLighting.Active;
        if (pass == null || !room || !room.GiEnabled || room.BounceStrength <= 0 ||
            camera.stereoEnabled || camera.orthographic || data.cameraData.renderType != CameraRenderType.Base ||
            !(camera.cameraType == CameraType.SceneView ||
              (camera.cameraType == CameraType.Game && camera.gameObject.scene == room.gameObject.scene))) return;
        pass.strength = room.BounceStrength;
        renderer.EnqueuePass(pass);
    }

    protected override void Dispose(bool disposing) => pass?.Release();

    sealed class BouncePass : ScriptableRenderPass
    {
        readonly ComputeShader shader;
        readonly int gather, filter;
        readonly RTHandle[] mrt = new RTHandle[3];
        readonly ShaderTagId source = new ShaderTagId("EnhancedGiDiffuseSource");
        RTHandle depth, raw, result;
        public float strength;

        public BouncePass(ComputeShader shader)
        {
            this.shader = shader;
            gather = shader.FindKernel("Gather");
            filter = shader.FindKernel("Filter");
            renderPassEvent = RenderPassEvent.AfterRenderingPrePasses + 1;
            ConfigureInput(ScriptableRenderPassInput.Depth);
            profilingSampler = new ProfilingSampler("Classroom diffuse bounce");
        }

        public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
        {
            var d = data.cameraData.cameraTargetDescriptor;
            d.width = (d.width + 1) / 2;
            d.height = (d.height + 1) / 2;
            d.msaaSamples = 1;
            d.bindMS = false;
            d.depthBufferBits = 0;
            d.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
            RenderingUtils.ReAllocateIfNeeded(ref mrt[0], d, name: "Room radiance");
            RenderingUtils.ReAllocateIfNeeded(ref mrt[1], d, name: "Room position");
            RenderingUtils.ReAllocateIfNeeded(ref mrt[2], d, name: "Room normal");
            d.enableRandomWrite = true;
            RenderingUtils.ReAllocateIfNeeded(ref raw, d, name: "Room gather");
            RenderingUtils.ReAllocateIfNeeded(ref result, d, FilterMode.Bilinear, name: "Room indirect");
            d.enableRandomWrite = false;
            d.graphicsFormat = GraphicsFormat.None;
            d.depthBufferBits = 32;
            RenderingUtils.ReAllocateIfNeeded(ref depth, d, name: "Room depth");
            ConfigureTarget(mrt, depth);
            ConfigureClear(ClearFlag.All, Color.clear);
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            var draw = CreateDrawingSettings(source, ref data, SortingCriteria.CommonOpaque);
            var opaque = new FilteringSettings(RenderQueueRange.opaque);
            context.DrawRenderers(data.cullResults, ref draw, ref opaque);
            var cmd = CommandBufferPool.Get();
            int w = raw.rt.width, h = raw.rt.height;
            cmd.SetComputeVectorParam(shader, "_Size", new Vector4(w,h,1f/w,1f/h));
            cmd.SetComputeFloatParam(shader, "_ProjectionScale", .5f*h*data.cameraData.camera.projectionMatrix.m11);
            cmd.SetComputeTextureParam(shader, gather, "_Radiance", mrt[0]);
            cmd.SetComputeTextureParam(shader, filter, "_Raw", raw);
            Dispatch(cmd, gather, raw, w, h);
            Dispatch(cmd, filter, result, w, h);
            cmd.SetGlobalTexture("_RoomIndirect", result);
            cmd.SetGlobalTexture("_RoomSurface", mrt[1]);
            cmd.SetGlobalFloat("_RoomBounce", strength);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        void Dispatch(CommandBuffer cmd, int kernel, RTHandle target, int w, int h)
        {
            cmd.SetComputeTextureParam(shader, kernel, "_Position", mrt[1]);
            cmd.SetComputeTextureParam(shader, kernel, "_Normal", mrt[2]);
            cmd.SetComputeTextureParam(shader, kernel, "_Output", target);
            cmd.DispatchCompute(shader, kernel, (w+7)/8, (h+7)/8, 1);
        }

        public override void OnCameraCleanup(CommandBuffer cmd) => cmd.SetGlobalFloat("_RoomBounce", 0);
        public void Release()
        {
            foreach (var rt in mrt) rt?.Release();
            depth?.Release();
            raw?.Release();
            result?.Release();
        }
    }
}

using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Experimental.Rendering;

public sealed class ClassroomBounce : ScriptableRendererFeature
{
    [SerializeField] ComputeShader solver;
    BouncePass pass;

    public override void Create() => ReleasePass();

    // A different scene can select a different URP renderer. Release when the
    // room is disabled, even if this renderer never sees another camera.
    void ReleasePass()
    {
        if (pass == null) return;
        if (pass.Room) pass.Room.Disabled -= ReleasePass;
        pass.Release();
        pass = null;
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData data)
    {
        var camera = data.cameraData.camera;
        var room = ClassroomLighting.Active;
        if (pass != null && (!room || pass.Room != room)) ReleasePass();
        if (!room) return;
        if (camera.stereoEnabled || camera.orthographic ||
            data.cameraData.renderType != CameraRenderType.Base ||
            !(camera.cameraType == CameraType.SceneView && UnityEngine.SceneManagement.SceneManager.GetActiveScene() == room.gameObject.scene ||
              camera.cameraType == CameraType.Game && camera.gameObject.scene == room.gameObject.scene)) return;
        if (!room.RealtimeEnabled || room.CompareBaked)
        {
            if (!room.RealtimeEnabled) room.Display = ClassroomLighting.View.Final;
            pass?.Invalidate();
            return;
        }
        // Renderer assets may deserialize before Unity imports the new compute kernels.
        if (pass == null)
        {
            if (!solver || !SystemInfo.supportsComputeShaders || SystemInfo.supportedRenderTargetCount < 3 ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.LoadStore) ||
                !SystemInfo.IsFormatSupported(GraphicsFormat.R16G16_SFloat, FormatUsage.LoadStore) ||
                !solver.HasKernel("DepthPyramid") || !solver.HasKernel("ResolveScreen")) return;
            pass = new BouncePass(solver) { Room = room };
            room.Disabled += ReleasePass;
        }
        renderer.EnqueuePass(pass);
    }

    protected override void Dispose(bool disposing) => ReleasePass();

    // Keep scene and game views independent. A cut to another camera in the same
    // category discards its history instead of retaining unbounded per-camera resources.
    sealed class CameraResources
    {
        public readonly RTHandle[] mrt = new RTHandle[3], z = new RTHandle[3];
        public RTHandle depth, raw, result;
        public readonly RTHandle[] colors=new RTHandle[2], surfaces=new RTHandle[2];
        public Matrix4x4 vp;
        public Camera camera;
        public Vector3 origin, direction;
        public int read, lastFrame;
        public bool valid;
        public bool withField;
        public void Prepare(RenderTextureDescriptor d)
        {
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
            RenderingUtils.ReAllocateIfNeeded(ref result, d, name: "Room indirect");
            for(int i=0;i<2;i++)
            {
                bool changed=RenderingUtils.ReAllocateIfNeeded(ref colors[i], d, name: "Room irradiance history");
                changed|=RenderingUtils.ReAllocateIfNeeded(ref surfaces[i], d, name: "Room reprojection geometry");
                if(changed) valid=false;
            }
            d.enableRandomWrite = false;
            d.graphicsFormat = GraphicsFormat.None;
            d.depthBufferBits = 32;
            RenderingUtils.ReAllocateIfNeeded(ref depth, d, name: "Room depth");
            d.depthBufferBits = 0;
            d.graphicsFormat = GraphicsFormat.R16G16_SFloat;
            d.enableRandomWrite = true;
            for(int i=0;i<3;i++)
            {
                RenderingUtils.ReAllocateIfNeeded(ref z[i], d, name: "Room min-max depth");
                d.width=(d.width+1)/2; d.height=(d.height+1)/2;
            }
        }
        public void Release()
        {
            for(int i=0;i<2;i++) { colors[i]?.Release(); surfaces[i]?.Release(); }
            foreach(var rt in mrt) rt?.Release();
            foreach(var rt in z) rt?.Release();
            depth?.Release(); raw?.Release(); result?.Release();
        }
    }

    sealed class BouncePass : ScriptableRenderPass
    {
        readonly ComputeShader cs;
        readonly int pyramid, gather, resolveField, resolveScreen;
        readonly ShaderTagId source = new ShaderTagId("EnhancedGiDiffuseSource");
        readonly CameraResources game = new CameraResources(), scene = new CameraResources();
        static readonly int Strength=Shader.PropertyToID("_RoomBounce");
        static readonly int Display=Shader.PropertyToID("_RoomView");
        static readonly int ActiveField=Shader.PropertyToID("_RoomHasField");
        static readonly ProfilingSampler WorldSample=new ProfilingSampler("Room GI · relight probes");
        static readonly ProfilingSampler NearSample=new ProfilingSampler("Room GI · depth and visibility");
        static readonly ProfilingSampler ResolveSample=new ProfilingSampler("Room GI · reconstruct");
        CameraResources history;
        RoomField field;
        bool triedField;
#if UNITY_EDITOR
        int revision;
#endif
        public ClassroomLighting Room;
        bool Active => Room.UseField && field != null;

        public BouncePass(ComputeShader shader)
        {
            cs = shader;
            pyramid=cs.FindKernel("DepthPyramid");
            gather=cs.FindKernel("Gather");
            resolveField=cs.FindKernel("ResolveField");
            resolveScreen=cs.FindKernel("ResolveScreen");
            renderPassEvent = RenderPassEvent.AfterRenderingPrePasses + 1;
            ConfigureInput(ScriptableRenderPassInput.Depth);
            profilingSampler = new ProfilingSampler("Classroom diffuse bounce");
        }

        public void Invalidate() => game.valid=scene.valid=false;

        public override void OnCameraSetup(CommandBuffer cmd, ref RenderingData data)
        {
#if UNITY_EDITOR
            if (revision != RoomTransportLayout.Revision)
            {
                field?.Dispose();
                field=null;
                triedField=false;
                revision=RoomTransportLayout.Revision;
                Invalidate();
            }
#endif
            if(Room.UseField && !triedField)
            {
                field=RoomField.Create(cs);
                triedField=true;
            }
            Room.FieldAvailable=!triedField || field!=null;
            if (!Room.SupportsView(Room.Display)) Room.Display=ClassroomLighting.View.Final;
            history=data.cameraData.isSceneViewCamera?scene:game;
            history.Prepare(data.cameraData.cameraTargetDescriptor);
            ConfigureTarget(history.mrt, history.depth);
            ConfigureClear(ClearFlag.All, Color.clear);
            cmd.SetGlobalFloat(ActiveField,Active?1:0);
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            var draw = CreateDrawingSettings(source, ref data, SortingCriteria.CommonOpaque);
            var opaque = new FilteringSettings(RenderQueueRange.opaque);
            context.DrawRenderers(data.cullResults, ref draw, ref opaque);
            var cmd = CommandBufferPool.Get();
            try
            {
                var raw=history.raw; var result=history.result;
                var mrt=history.mrt; var z=history.z;
                int w=raw.rt.width, h=raw.rt.height;
                var camera=data.cameraData.camera;
                var desc=data.cameraData.cameraTargetDescriptor;
                var projection=data.cameraData.GetGPUProjectionMatrix();
                if(SystemInfo.graphicsUVStartsAtTop) projection.SetRow(1,-projection.GetRow(1));
                var vp=projection*data.cameraData.GetViewMatrix();
                bool useNear=Room.ScreenActive;
                using(new ProfilingScope(cmd,WorldSample))
                {
                    if(Active && field.Update(cmd,Room,useNear)) Invalidate();
                }
                cmd.SetComputeVectorParam(cs,"_Size",new Vector4(w,h,1f/w,1f/h));
                float n=camera.nearClipPlane, f=camera.farClipPlane;
                float min=1/n, max=1/f;
                cmd.SetComputeVectorParam(cs,"_DepthParams",SystemInfo.usesReversedZBuffer ?
                    new Vector4(desc.width,desc.height,min-max,max) : new Vector4(desc.width,desc.height,max-min,min));
                Vector4 eye=camera.transform.position;
                eye.w=.5f*h*Mathf.Abs(projection.m11);
                cmd.SetComputeVectorParam(cs,"_Eye",eye);
                cmd.SetComputeVectorParam(cs,"_Right",camera.transform.right);
                cmd.SetComputeVectorParam(cs,"_Up",camera.transform.up*Mathf.Sign(projection.m11));
                if(useNear)
                using(new ProfilingScope(cmd,NearSample))
                {
                    cmd.SetComputeTextureParam(cs,pyramid,"_HalfZ",z[0]);
                    cmd.SetComputeTextureParam(cs,pyramid,"_QuarterZ",z[1]);
                    cmd.SetComputeTextureParam(cs,pyramid,"_EighthZ",z[2]);
                    cmd.DispatchCompute(cs,pyramid,(w+7)/8,(h+7)/8,1);
                    #if UNITY_EDITOR
                    cmd.SetGlobalTexture("_RoomMinMaxDepth",z[0]);
                    cmd.SetGlobalTexture("_RoomMinMaxDepth8",z[2]);
                    #endif
                    cmd.SetComputeTextureParam(cs,gather,"_Z2",z[0]);
                    cmd.SetComputeTextureParam(cs,gather,"_Z4",z[1]);
                    cmd.SetComputeTextureParam(cs,gather,"_Z8",z[2]);
                    cmd.SetComputeTextureParam(cs,gather,"_Radiance",mrt[0]);
                    Dispatch(cmd,gather,raw,w,h);
                }
                using(new ProfilingScope(cmd,ResolveSample))
                {
                    int kernel=Active?resolveField:resolveScreen;
                    if(Active) field.Bind(cmd,kernel);
                    int prev=history.read, next=1-prev;
                    bool valid=history.valid && history.withField==Active && Room.UseTemporal && history.camera==camera &&
                        Time.frameCount-history.lastFrame<=1 &&
                        Vector3.Dot(camera.transform.forward,history.direction)>.985f &&
                        (history.origin-camera.transform.position).sqrMagnitude<.09f;
                    cmd.SetComputeFloatParam(cs,"_HistoryWeight",valid ? .86f : 0);
                    cmd.SetComputeMatrixParam(cs,"_PreviousVP",history.vp);
                    cmd.SetComputeIntParam(cs,"_Mode",(int)Room.Display);
                    cmd.SetComputeIntParam(cs,"_UseNear",useNear?1:0);
                    cmd.SetComputeTextureParam(cs,kernel,"_History",history.colors[prev]);
                    cmd.SetComputeTextureParam(cs,kernel,"_HistoryGeo",history.surfaces[prev]);
                    cmd.SetComputeTextureParam(cs,kernel,"_NextHistory",history.colors[next]);
                    cmd.SetComputeTextureParam(cs,kernel,"_NextGeo",history.surfaces[next]);
                    cmd.SetComputeTextureParam(cs,kernel,"_Raw",raw);
                    Dispatch(cmd,kernel,result,w,h);
                    history.camera=camera; history.vp=vp; history.lastFrame=Time.frameCount;
                    history.withField=Active;
                    history.origin=camera.transform.position; history.direction=camera.transform.forward;
                    history.read=next; history.valid=useNear && Room.UseTemporal;
                }
                cmd.SetGlobalTexture("_RoomIndirect",result);
                cmd.SetGlobalTexture("_RoomSurface",mrt[1]);
                cmd.SetGlobalTexture("_RoomNormals",mrt[2]);
                cmd.SetGlobalVector("_RoomSize",new Vector4(w,h,1f/w,1f/h));
                cmd.SetGlobalFloat(Strength,Room.BounceStrength);
                cmd.SetGlobalFloat(Display,(int)Room.Display);
                context.ExecuteCommandBuffer(cmd);
            }
            finally { CommandBufferPool.Release(cmd); }
        }

        void Dispatch(CommandBuffer cmd,int kernel,RTHandle target,int w,int h)
        {
            cmd.SetComputeTextureParam(cs,kernel,"_Position",history.mrt[1]);
            cmd.SetComputeTextureParam(cs,kernel,"_Normal",history.mrt[2]);
            cmd.SetComputeTextureParam(cs,kernel,"_Output",target);
            cmd.DispatchCompute(cs,kernel,(w+7)/8,(h+7)/8,1);
        }

        public override void OnCameraCleanup(CommandBuffer cmd)
        {
            cmd.SetGlobalFloat(Strength,0);
            cmd.SetGlobalFloat(Display,0);
            cmd.SetGlobalFloat(ActiveField,0);
        }
        public void Release()
        {
            game.Release(); scene.Release(); field?.Dispose();
        }
    }
}

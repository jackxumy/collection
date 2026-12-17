using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using static RoomTransportLayout;

// One field per renderer, shared by all cameras looking at the same room.
// It has no camera-relative inputs and updates only when a source or transport setting changes.
internal sealed class RoomField : System.IDisposable
{
    readonly ComputeShader cs;
    readonly int lights, solar, inject, propagate, project;
    readonly int count;
    readonly Vector4 offsets;
    readonly ComputeBuffer topology, directions, lampVisibility, sunVisibility, fixtures, direct, second, third;
    readonly RenderTexture red, green, blue, confidence;
    readonly Vector4[] positions = new Vector4[11], colors = new Vector4[11];
    readonly Vector4[] pendantAxes = new Vector4[6];
    Cubemap cookie;
    Vector4 sunDir, sunRgb, stripNormal;
    bool ready, multi, higher, split;
    int lastRoom;

    internal static RoomField Create(ComputeShader shader)
    {
        if (!SystemInfo.supports3DTextures || !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.RHalf))
            return null;
        var asset = Resources.Load<TextAsset>(Resource);
        if (!asset) return null;
        // Check alignment before requesting a typed view of a truncated .bytes file.
        var bytes = asset.GetData<byte>();
        if (bytes.Length % sizeof(uint) == 0)
        {
            var data = bytes.Reinterpret<uint>(sizeof(byte));
            if (data.Length >= HeaderWords && data[0] == Magic && data[1] == RoomTransportLayout.Version &&
                data[3] == ProbeCount && data[2] >= 2 && data[2] <= ushort.MaxValue &&
                data.Length == HeaderWords + OccupancyWords + data[2]*(8+Links/2) + ProbeCount*Rays/2)
                return new RoomField(shader, data);
        }
        Debug.LogWarning("Invalid classroom visibility data. Rebuild via Tools/Classroom GI. Using screen GI only.");
        return null;
    }

    RoomField(ComputeShader shader, NativeArray<uint> data)
    {
        cs=shader;
        count=(int)data[2];
        lights=cs.FindKernel("TraceFixtures");
        solar=cs.FindKernel("TraceSun");
        inject=cs.FindKernel("Inject");
        propagate=cs.FindKernel("Propagate");
        project=cs.FindKernel("ProjectField");
        int voxelOffset=HeaderWords+count*8;
        int linkOffset=voxelOffset+OccupancyWords;
        offsets=new Vector4(count,voxelOffset,linkOffset,linkOffset+count*Links/2);
        topology=new ComputeBuffer(data.Length,sizeof(uint));
        topology.SetData(data);
        var sphere=new Vector4[Rays];
        for(int i=0;i<Rays;i++) sphere[i]=ProbeDirection(i);
        directions=new ComputeBuffer(Rays,16);
        directions.SetData(sphere);
        lampVisibility=new ComputeBuffer(count,4);
        sunVisibility=new ComputeBuffer(count,8);
        fixtures=new ComputeBuffer(count,16);
        direct=new ComputeBuffer(count,16);
        second=new ComputeBuffer(count,16);
        third=new ComputeBuffer(count,16);
        red=Volume("Room SH red");
        green=Volume("Room SH green");
        blue=Volume("Room SH blue");
        confidence=Volume("Room coverage",RenderTextureFormat.RHalf);
    }

    static RenderTexture Volume(string name, RenderTextureFormat format = RenderTextureFormat.ARGBHalf)
    {
        var rt=new RenderTexture(X,Y,0,format,RenderTextureReadWrite.Linear)
        {
            name=name, dimension=TextureDimension.Tex3D, volumeDepth=Z, enableRandomWrite=true,
            hideFlags=HideFlags.HideAndDontSave, filterMode=FilterMode.Bilinear, wrapMode=TextureWrapMode.Clamp
        };
        rt.Create();
        return rt;
    }

    static Vector4 ColorOf(Light light)
    {
        return light && light.isActiveAndEnabled ? (Vector4)(light.color.linear*light.intensity) : Vector4.zero;
    }
    static bool Set(ref Vector4 cached, Vector4 value)
    {
        if (cached==value) return false;
        cached=value;
        return true;
    }

    // Only the fixture part of the lighting participates in the screen history.
    internal bool Update(CommandBuffer cmd, ClassroomLighting room, bool useNear)
    {
        bool reset=!ready || lastRoom!=room.GetInstanceID();
        lastRoom=room.GetInstanceID();
        bool moved=reset, relight=reset;
        var first=room.Fixture(0);
        var downlight=first ? first.cookie as Cubemap : null;
        if(cookie!=downlight) { cookie=downlight; relight=true; }
        for(int i=0;i<8;i++)
        {
            var lamp=room.Fixture(i);
            Vector4 p=lamp ? lamp.transform.position : Vector3.zero;
            p.w=lamp ? lamp.range : 0;
            moved|=Set(ref positions[i],p);
            relight|=Set(ref colors[i],ColorOf(lamp));
            if(i<6)
            {
                Vector4 aim=lamp ? lamp.transform.forward : Vector3.down;
                aim.w=cookie && lamp && lamp.cookie==cookie ? 1 : 0;
                relight|=Set(ref pendantAxes[i],aim);
            }
        }
        var strip=room.Strip;
        Vector3 axis=Vector3.zero;
        Vector4 center=Vector4.zero;
        Color energy=Color.black;
        if(strip)
        {
            strip.GetHalfAxes(out axis,out _);
            center=strip.transform.position;
            center.w=strip.Range>0 ? strip.Range : 30;
            if (strip.isActiveAndEnabled) energy=strip.Tint.linear*strip.PointEquivalentIntensity;
            relight|=Set(ref stripNormal,strip.transform.forward);
        }
        for(int i=0;i<3;i++)
        {
            var offset=(Vector4)(axis*((i-1)*.77459667f));
            moved|=Set(ref positions[i+8],center+offset);
            relight|=Set(ref colors[i+8],energy*(i==1 ? 4f/9 : 5f/18));
        }
        bool invalidateNear=relight || moved;
        var sun=room.Sun;
        Vector4 dir=sun ? -sun.transform.forward : Vector3.up;
        dir.w=sun && sun.shadows!=LightShadows.None ? sun.shadowStrength : 0;
        bool rotated=Set(ref sunDir,dir) || reset;
        var rgb=ColorOf(sun);
        rgb.w=Mathf.SmoothStep(0,1,Mathf.InverseLerp(0,.26f,dir.y));
        relight|=Set(ref sunRgb,rgb);
        bool onlyHigher=room.Display==ClassroomLighting.View.HigherOrder;
        bool dirty=relight || moved || rotated || multi!=room.UseMultiBounce || higher!=onlyHigher || split!=useNear;
        if (!dirty) return false;

        ready=true;
        multi=room.UseMultiBounce;
        higher=onlyHigher;
        split=useNear;
        cmd.SetComputeVectorParam(cs,"_Layout",offsets);
        cmd.SetComputeVectorParam(cs,"_CellGrid",new Vector4(Min.x,Min.y,Min.z,1/Cell));
        cmd.SetComputeVectorParam(cs,"_CellCount",new Vector4(Width,Height,Depth,0));
        cmd.SetComputeVectorParam(cs,"_SolarDir",sunDir);
        cmd.SetComputeVectorParam(cs,"_SolarColor",sunRgb);
        cmd.SetComputeVectorParam(cs,"_StripNormal",stripNormal);
        cmd.SetComputeVectorArrayParam(cs,Shader.PropertyToID("_LampPos"),positions);
        cmd.SetComputeVectorArrayParam(cs,Shader.PropertyToID("_LampColor"),colors);
        cmd.SetComputeVectorArrayParam(cs,Shader.PropertyToID("_PendantAxis"),pendantAxes);
        cmd.SetComputeTextureParam(cs,inject,"_Downlight",cookie ? cookie : ReflectionProbe.defaultTexture);
        if(moved)
        {
            cmd.SetComputeBufferParam(cs,lights,"_FixtureVisibility",lampVisibility);
            Dispatch(cmd,lights);
        }
        if(rotated)
        {
            cmd.SetComputeBufferParam(cs,solar,"_SunVisibility",sunVisibility);
            Dispatch(cmd,solar);
        }
        cmd.SetComputeBufferParam(cs,inject,"_FixtureVisibility",lampVisibility);
        cmd.SetComputeBufferParam(cs,inject,"_SunVisibility",sunVisibility);
        cmd.SetComputeBufferParam(cs,inject,"_Fixtures",fixtures);
        cmd.SetComputeBufferParam(cs,inject,"_Injected",direct);
        Dispatch(cmd,inject);
        if(multi)
        {
            Iterate(cmd,direct,second);
            Iterate(cmd,second,third);
        }
        cmd.SetComputeBufferParam(cs,project,"_Topology",topology);
        cmd.SetComputeBufferParam(cs,project,"_Directions",directions);
        // Near GI captures fixtures, never the mixed-sun delta. Only the higher-order
        // diagnostic subtracts the complete first bounce, including the sun.
        cmd.SetComputeBufferParam(cs,project,"_SubtractFirst",higher ? direct : fixtures);
        cmd.SetComputeBufferParam(cs,project,"_PreviousOrder",multi?third:direct);
        cmd.SetComputeTextureParam(cs,project,"_FieldR",red);
        cmd.SetComputeTextureParam(cs,project,"_FieldG",green);
        cmd.SetComputeTextureParam(cs,project,"_FieldB",blue);
        cmd.SetComputeTextureParam(cs,project,"_FieldConfidence",confidence);
        cmd.SetComputeIntParam(cs,"_ProjectionMode",higher?1:0);
        cmd.SetComputeFloatParam(cs,"_SplitRange",split ? .72f : 0f);
        SetGrid(cmd);
        cmd.DispatchCompute(cs,project,X,Y,Z);
        return invalidateNear;
    }

    void SetGrid(CommandBuffer cmd)
    {
        cmd.SetComputeVectorParam(cs,"_RoomProbeOrigin",Origin);
        cmd.SetComputeVectorParam(cs,"_RoomProbeStep",Spacing);
        cmd.SetComputeVectorParam(cs,"_RoomProbeCount",new Vector4(X,Y,Z,0));
    }

    internal void Bind(CommandBuffer cmd,int kernel)
    {
        SetGrid(cmd);
        cmd.SetComputeTextureParam(cs,kernel,"_RoomProbeR",red);
        cmd.SetComputeTextureParam(cs,kernel,"_RoomProbeG",green);
        cmd.SetComputeTextureParam(cs,kernel,"_RoomProbeB",blue);
        cmd.SetComputeTextureParam(cs,kernel,"_RoomProbeConfidence",confidence);
        cmd.SetGlobalVector("_RoomProbeOrigin",Origin);
        cmd.SetGlobalVector("_RoomProbeStep",Spacing);
        cmd.SetGlobalVector("_RoomProbeCount",new Vector4(X,Y,Z,0));
        cmd.SetGlobalTexture("_RoomProbeR",red);
        cmd.SetGlobalTexture("_RoomProbeG",green);
        cmd.SetGlobalTexture("_RoomProbeB",blue);
        cmd.SetGlobalTexture("_RoomProbeConfidence",confidence);
    }

    void Dispatch(CommandBuffer cmd,int kernel)
    {
        cmd.SetComputeBufferParam(cs,kernel,"_Topology",topology);
        cmd.DispatchCompute(cs,kernel,(count+63)/64,1,1);
    }

    void Iterate(CommandBuffer cmd,ComputeBuffer src,ComputeBuffer dst)
    {
        cmd.SetComputeBufferParam(cs,propagate,"_Source",direct);
        cmd.SetComputeBufferParam(cs,propagate,"_PreviousOrder",src);
        cmd.SetComputeBufferParam(cs,propagate,"_NextOrder",dst);
        Dispatch(cmd,propagate);
    }

    public void Dispose()
    {
        topology.Dispose(); directions.Dispose(); lampVisibility.Dispose(); sunVisibility.Dispose();
        fixtures.Dispose(); direct.Dispose(); second.Dispose(); third.Dispose();
        CoreUtils.Destroy(red); CoreUtils.Destroy(green); CoreUtils.Destroy(blue); CoreUtils.Destroy(confidence);
    }
}

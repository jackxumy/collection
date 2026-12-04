using System;
using System.IO;
using System.Linq;
using Collection.Lighting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

internal static partial class GiGapValidation
{
    const int SW = 1920, SH = 1080, KSeeds = 8;
    const string SparkFolder = "Artifacts/GiMotionSparkle";
    sealed class EdgePass : ScriptableRenderPass
    {
        public Material material;
        public RenderTexture output;
        public override void Execute(ScriptableRenderContext context, ref RenderingData data)
        {
            var cmd = CommandBufferPool.Get();
            cmd.SetRenderTarget(output);
            cmd.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }
    }

    static bool[] SparkEdges(Camera camera, EdgePass pass)
    {
        camera.GetUniversalAdditionalCameraData().scriptableRenderer.EnqueuePass(pass);
        camera.Render();
        var old = RenderTexture.active;
        try {
            RenderTexture.active = pass.output;
            readback.ReadPixels(new Rect(0,0,SW,SH),0,0,false);
        } finally { RenderTexture.active = old; }
        var pixels = readback.GetPixels();
        var mask = new bool[pixels.Length];
        bool Split(Color a, Color b)
        {
            if (a.a == 0 || b.a == 0) return a.a != b.a;
            return Math.Abs(a.a-b.a) > .02 * Math.Min(a.a,b.a) ||
                Vector3.Dot(new Vector3(a.r,a.g,a.b).normalized,new Vector3(b.r,b.g,b.b).normalized) < .9f;
        }
        for (int i=0;i<pixels.Length;i++)
        {
            int x=i%SW,y=i/SW;
            if (!(x>0 && Split(pixels[i],pixels[i-1]) || x+1<SW && Split(pixels[i],pixels[i+1]) ||
                  y>0 && Split(pixels[i],pixels[i-SW]) || y+1<SH && Split(pixels[i],pixels[i+SW]))) continue;
            for(int j=Math.Max(0,y-2);j<=Math.Min(SH-1,y+2);j++)
            for(int k=Math.Max(0,x-2);k<=Math.Min(SW-1,x+2);k++) mask[j*SW+k]=true;
        }
        if (!mask.Any(v=>v) || mask.All(v=>v)) throw new Exception("Invalid edge mask");
        return mask;
    }

    static double[] SparkStats(float[][] samples,float[] reference,bool[] edges,bool[] surface,string name,bool save)
    {
        var stats=new double[6];
        var counts=new int[3];
        var errors=new double[samples.Length];
        double energy=0,total=0,bias=0,peak=-1;
        int center=0;
        var heat=save ? new Color[reference.Length] : null;
        for(int i=0;i<reference.Length;i++)
        {
            double sum=0,variance=0;
            foreach(var sample in samples) sum+=sample[i];
            double mean=sum/samples.Length;
            int hits=0;
            bool include=surface==null || surface[i];
            for(int k=0;k<samples.Length;k++)
            {
                double value=samples[k][i],other=(sum-value)/(samples.Length-1);
                if(value>2*other && value-other>.02) hits++;
                variance+=(value-mean)*(value-mean);
                double delta=value-reference[i];
                if(include) errors[k]+=delta*delta;
            }
            if(include)
            {
                energy+=(double)reference[i]*reference[i];
                total+=reference[i];
                bias+=mean-reference[i];
            }
            int group=edges[i]?1:2;
            stats[0]+=hits;
            stats[group]+=hits;
            double noise=mean>=.01 ? Math.Sqrt(variance/samples.Length)/mean : 0;
            if(mean>=.01)
            {
                counts[0]++;
                counts[group]++;
                stats[3]+=noise;
                stats[group+3]+=noise;
            }
            if(save)
            {
                heat[i]=new Color(hits,0,(float)noise);
                if(edges[i] && hits+noise>peak) { peak=hits+noise; center=i; }
            }
        }
        if(!(energy>0 && total>0)) throw new Exception("Invalid reference");
        Line($"{name} E={errors.Average(e=>Math.Sqrt(e/energy)):P5} bias={bias/total:P5}");
        for(int g=0;g<3;g++)
        {
            stats[g]/=samples.Length;
            stats[g+3]/=Math.Max(1,counts[g]);
            Line($"  {new[]{"all","edge","other"}[g]} S={stats[g]:F4} N={stats[g+3]:P6} eligible={counts[g]}");
        }
        if(save)
        {
            SaveMotionImage(SparkFolder,name+"-heat",heat,SW,SH);
            if(name.EndsWith("-90"))
            {
                int x=Mathf.Clamp(center%SW-80,0,SW-160),y=Mathf.Clamp(center/SW-60,0,SH-120);
                var zoom=new Color[1280*480];
                for(int j=0;j<zoom.Length;j++)
                {
                    int p=(y+j/1280/4)*SW+x+j%640/4;
                    zoom[j]=j%1280<640 ? Color.white*samples.Max(s=>s[p]) : heat[p]+(edges[p]?Color.green*.2f:Color.black);
                }
                SaveMotionImage(SparkFolder,name+"-edge",zoom,1280,480);
                Line($"crop x={x} y={y} 160x120 x4, peak luminance / heat with green edges");
            }
        }
        return stats;
    }

    static float[][][] ReplaySparkles(Camera camera, DynamicGIRendererFeature feature, Pose start, bool timeMotion = false)
    {
        var timings = new System.Collections.Generic.List<double>();
        var timer = new System.Diagnostics.Stopwatch();
        var frames=Enumerable.Range(0,5).Select(_=>new float[KSeeds][]).ToArray();
        for(int k=0;k<KSeeds;k++)
        {
            Shader.SetGlobalInt("_GiDebugSeedOffset",k*100003);
            feature.Create();
            SetMotionPose(camera,start,-1);
            for(int f=-64;f<180+RecoveryFrames;f++)
            {
                if(f>=0 && f<180) SetMotionPose(camera,start,f);
                int index=f==179+RecoveryFrames?4:Array.IndexOf(MotionCheckpoints,f);
                if (timeMotion && f >= 0 && f < 180)
                {
                    timer.Restart();
                    var pixels = ReadMotionFrame(camera, SW, SH, index >= 0);
                    timer.Stop();
                    timings.Add(timer.Elapsed.TotalMilliseconds);
                    if (index >= 0) frames[index][k] = pixels.Select(Lum).ToArray();
                }
                else if(index<0) camera.Render();
                else frames[index][k]=ReadMotionFrame(camera,SW,SH,true).Select(Lum).ToArray();
            }
        }
        if (timeMotion)
            Line($"motion sync P50={MotionPercentile(timings.OrderBy(t => t).ToArray(), .5):F3} ms");
        return frames;
    }

    public static void RunMotionSparkle()
    {
        Report.Clear();
        Directory.CreateDirectory(SparkFolder);
        var camera=PrepareStaticValidationCamera();
        var start=new Pose(camera.transform.position,camera.transform.rotation);
        var gi=camera.GetComponent<DynamicGlobalIllumination>();
        var features=GetMotionRendererFeatures();
        var feature=features.OfType<DynamicGIRendererFeature>().Single();
        var previous=camera.targetTexture;
        bool enabled=gi.enabled, indirect=gi.indirectOnly;
        const string seed="_GiDebugSeedOffset", limit="_GiDebugTemporalFireflies";
        int oldSeed=Shader.GetGlobalInt(seed),oldLimit=Shader.GetGlobalInt(limit);
        var pass=new EdgePass { material=new Material(Shader.Find("Hidden/GI/MotionSparkleGeometry")),
            output=new RenderTexture(SW,SH,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear),
            renderPassEvent=RenderPassEvent.AfterRenderingOpaques };
        pass.ConfigureInput(ScriptableRenderPassInput.Depth|ScriptableRenderPassInput.Normal);
        camera.targetTexture=target=new RenderTexture(SW,SH,24,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
        readback=new Texture2D(SW,SH,TextureFormat.RGBAHalf,false,true);
        try
        {
            Line($"GI settings: {DescribeQuality(gi)} {SystemInfo.graphicsDeviceName} 1080p K={KSeeds} seedOffset=k*100003 paired repeats");
            Line("Depth jump >2% or normal dot <0.9, dilation 2px. Heat red=hits blue=CV. E=mean seed RMSE, bias=sum delta/sum reference.");
            gi.enabled=false;
            var surfaces=CaptureMotionGeometry(camera,features.OfType<Water.WorldCloudRendererFeature>().Single(),start,SW,SH);
            var masks=MotionCheckpoints.Select(f=>{SetMotionPose(camera,start,f);return SparkEdges(camera,pass);}).ToArray();
            double worst=0;
            Shader.SetGlobalInt(limit,0);
            foreach(string mode in new[]{"GI","full","off"})
            {
                gi.enabled=mode!="off";
                gi.indirectOnly=mode=="GI";
                Shader.SetGlobalInt(seed,0);
                var refs=MotionCheckpoints.Select(f=>CaptureMotionReference(camera,feature,start,f,SW,SH).Select(Lum).ToArray()).ToArray();
                var first=new double[5][];
                for(int run=0;run<2;run++)
                {
                    var frames = ReplaySparkles(camera, feature, start);
                    for(int j=0;j<5;j++)
                    {
                        int i=Math.Min(j,3);
                        string label=mode+"-"+(run+1)+"-"+(j==4?"stop16":MotionCheckpoints[i].ToString());
                        var values=SparkStats(frames[j],refs[i],masks[i],gi.indirectOnly?surfaces[i]:null,label,run==0);
                        if(run==0) first[j]=values;
                        else
                        {
                            var repeat=values.Select((v,g)=>2*Math.Abs(v-first[j][g])/Math.Max(1e-12,v+first[j][g])).ToArray();
                            Line("repeat S(all edge other) N(all edge other) "+string.Join(" ",repeat.Select(v=>v.ToString("P4"))));
                            worst=Math.Max(worst,repeat.Max());
                        }
                    }
                }
            }
            gi.enabled=true;
            gi.indirectOnly=false;
            double StaticControl(int flag)
            {
                Shader.SetGlobalInt(limit,flag);
                var samples=new float[KSeeds][];
                for(int k=0;k<KSeeds;k++)
                {
                    Shader.SetGlobalInt(seed,k*100003);
                    samples[k]=CaptureMotionReference(camera,feature,start,-1,SW,SH).Select(Lum).ToArray();
                }
                return SparkStats(samples,samples[0],SparkEdges(camera,pass),null,"static flag="+flag,false)[0];
            }
            double baseline=StaticControl(0),disabled=StaticControl(-1);
            Line($"worst repeat={worst:P5} static S default={baseline} disabled={disabled}");
            if(!(worst<=.1 && disabled>baseline)) throw new Exception("W0 repeatability or positive control failed");
        }
        finally
        {
            Shader.SetGlobalInt(seed,oldSeed);
            Shader.SetGlobalInt(limit,oldLimit);
            camera.targetTexture=previous;
            camera.transform.SetPositionAndRotation(start.position,start.rotation);
            gi.enabled=enabled;
            gi.indirectOnly=indirect;
            feature.Create();
            foreach(var obj in new UnityEngine.Object[]{target,readback,pass.material,pass.output}) UnityEngine.Object.DestroyImmediate(obj);
            target=null;
            readback=null;
            File.WriteAllText(SparkFolder+"/report.txt",Report.ToString());
        }
        Debug.Log("GI_MOTION_SPARKLE_OK");
    }
}

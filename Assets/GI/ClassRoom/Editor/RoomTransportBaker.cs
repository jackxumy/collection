using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using static RoomTransportLayout;

// Static geometry transfer for this room. Use the editable meshes, before player static batching.
// Rebuild after moving architecture or changing the diffuse reflectance of a large receiver.
public sealed class RoomTransportBaker
{
    const int PatchCells = 6;
    const string Folder = "Assets/GI/ClassRoom/Resources";
    const string PathName = Folder + "/" + Resource + ".bytes";
    readonly int[] cells = new int[Width * Height * Depth];
    readonly Dictionary<int, int> lookup = new Dictionary<int, int>();
    readonly List<Patch> patches = new List<Patch> { new Patch() }; // 0 = escape / no energy
    readonly Dictionary<Material, Paint> palette = new Dictionary<Material, Paint>();

    struct Patch
    {
        public Vector3 position, normal, diffuse;
        public int samples;
    }

    // A small linear mip suffices at the footprint of a surfel. Reading via Blit also
    // supports compressed, non-readable textures without changing any import settings.
    sealed class Paint
    {
        const int Size = 64;
        readonly Vector3 color;
        readonly Vector2 scale, offset;
        readonly Color[] image;
        public Paint(Material material)
        {
            var tint = material.GetColor("_BaseColor").linear;
            float diffuse = .96f * (1 - Mathf.Clamp01(material.GetFloat("_Metallic")));
            color = new Vector3(tint.r,tint.g,tint.b) * diffuse;
            var map = material.GetTexture("_BaseMap");
            if (!map) return;
            scale = material.GetTextureScale("_BaseMap");
            offset = material.GetTextureOffset("_BaseMap");
            var old = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(Size,Size,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            var tex = new Texture2D(Size,Size,TextureFormat.RGBAFloat,false,true);
            try
            {
                Graphics.Blit(map,rt);
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0,0,Size,Size),0,0,false);
                image = tex.GetPixels();
            }
            finally
            {
                RenderTexture.active = old;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }
        public Vector3 At(Vector2 uv)
        {
            if (image == null) return color;
            uv = Vector2.Scale(uv,scale) + offset;
            int x = Mathf.FloorToInt(uv.x*Size) & (Size-1);
            int y = Mathf.FloorToInt(uv.y*Size) & (Size-1);
            Color c = image[y*Size+x];
            return Vector3.Scale(color,new Vector3(c.r,c.g,c.b));
        }
    }

    [MenuItem("Tools/Classroom GI/Rebuild static transport")]
    public static void Build()
    {
        var scene = SceneManager.GetActiveScene();
        if (scene.path != "Assets/Scenes/GIScene.unity" || Application.isPlaying || !RenderSettings.sun)
            throw new InvalidOperationException("Open GIScene outside Play Mode before building classroom transport.");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var bake = new RoomTransportBaker();
        foreach (var root in scene.GetRootGameObjects())
        foreach (var renderer in root.GetComponentsInChildren<MeshRenderer>())
        {
            if (!renderer.enabled || !renderer.gameObject.isStatic) continue;
            var filter = renderer.GetComponent<MeshFilter>();
            if (!filter || !filter.sharedMesh) continue;
            bake.Rasterize(renderer,filter.sharedMesh);
        }
        bake.Write(RenderSettings.sun);
        Debug.Log($"GI_BAKE_OK {bake.patches.Count-1} patches, {ProbeCount} probes, {timer.Elapsed.TotalSeconds:F2} s");
    }

    void Rasterize(MeshRenderer renderer, Mesh mesh)
    {
        var materials = renderer.sharedMaterials;
        var points = mesh.vertices;
        var uv = mesh.uv;
        if (uv.Length != points.Length) uv = new Vector2[points.Length];
        Matrix4x4 m = renderer.localToWorldMatrix;
        float winding = m.determinant < 0 ? -1 : 1;
        for(int i=0; i<points.Length; i++) points[i] = m.MultiplyPoint3x4(points[i]);
        for (int s=0; s<mesh.subMeshCount && s<materials.Length; s++)
        {
            Material mat = materials[s];
            if (!mat || mat.renderQueue>2500 || mat.shader.name!="Collection/LTC Area Lit") continue;
            if (!palette.TryGetValue(mat,out var paint)) palette.Add(mat,paint=new Paint(mat));
            var tri = mesh.GetTriangles(s);
            for(int i=0;i<tri.Length;i+=3)
            {
                int a=tri[i], b=tri[i+1], c=tri[i+2];
                Vector3 u=points[b]-points[a], v=points[c]-points[a];
                Vector3 n=Vector3.Cross(u,v)*winding;
                if(n.sqrMagnitude < 1e-12f) continue;
                n = n / n.magnitude;
                // Barycentric supersampling. March rows along the shorter pair of edges
                // to keep long, thin trim from dominating preprocessing.
                if (u.sqrMagnitude > v.sqrMagnitude) { int t=b; b=c; c=t; }
                var ab=points[b]-points[a];
                var ac=points[c]-points[a];
                var du=uv[b]-uv[a]; var dv=uv[c]-uv[a];
                int rows=Mathf.Max(1,Mathf.CeilToInt(ac.magnitude/(Cell*.48f)));
                int cols=Mathf.Max(1,Mathf.CeilToInt(ab.magnitude/(Cell*.48f)));
                for(int j=0; j<=rows; j++)
                {
                    float t=(float)j/rows;
                    int width=Mathf.CeilToInt(cols*(1-t));
                    var start=points[a]+ac*t;
                    var startUv=uv[a]+dv*t;
                    float inc=(1-t)/Mathf.Max(1,width);
                    for(int k=0; k<=width; k++)
                    {
                        float h=k*inc;
                        Add(start+ab*h,n,paint,startUv+du*h);
                    }
                }
            }
        }
    }

    void Add(Vector3 p,Vector3 n,Paint paint,Vector2 uv)
    {
        var f=(p-Min)*(1/Cell);
        if(f.x<0 || f.y<0 || f.z<0) return;
        int x=(int)f.x, y=(int)f.y, z=(int)f.z;
        if(x>=Width || y>=Height || z>=Depth) return;
        int cell=x+Width*(y+Height*z);
        if(cells[cell]!=0) return;
        float ax=Mathf.Abs(n.x), ay=Mathf.Abs(n.y), az=Mathf.Abs(n.z);
        int face=ax>ay && ax>az ? (n.x<0?0:1) : ay>az ? (n.y<0?2:3) : (n.z<0?4:5);
        int key=face+6*(x/PatchCells+Width*(y/PatchCells+Height*(z/PatchCells)));
        if(!lookup.TryGetValue(key,out int index))
        {
            index=patches.Count;
            lookup.Add(key,index);
            patches.Add(new Patch());
        }
        var patch=patches[index];
        if(patch.samples==0) patch.position=p;
        patch.normal+=n;
        patch.diffuse+=paint.At(uv);
        patch.samples++;
        patches[index]=patch;
        cells[cell]=index;
    }

    // Ray queries hit the first occupied cell, including backfaces. Only a front-facing
    // hit contributes diffuse energy. Misses and occluded samples retain their zero weight.
    ushort Hit(Vector3 pos,Vector3 dir,int source)
    {
        var o=(pos-Min)*(1/Cell);
        float step=.72f/Math.Max(Math.Abs(dir.x),Math.Max(Math.Abs(dir.y),Math.Abs(dir.z)));
        float dx=dir.x*step,dy=dir.y*step,dz=dir.z*step;
        float x=o.x, y=o.y,z=o.z;
        for(int i=0;i<540;i++,x+=dx,y+=dy,z+=dz)
        {
            if(x<0||y<0||z<0||x>=Width||y>=Height||z>=Depth) break;
            int hit=cells[(int)x+Width*((int)y+Height*(int)z)];
            if(hit==0 || hit==source) continue;
            return Vector3.Dot(patches[hit].normal,dir)<0 ? (ushort)hit : (ushort)0;
        }
        return 0;
    }

    void Write(Light sun)
    {
        if(patches.Count<256 || patches.Count>65535) throw new InvalidDataException("Unexpected surface count "+patches.Count);
        var mask = new uint[OccupancyWords];
        var best = new float[patches.Count];
        for(int i=1;i<patches.Count;i++)
        {
            var p=patches[i]; p.normal.Normalize();
            p.diffuse=Vector3.Min(Vector3.one*.86f,p.diffuse/p.samples);
            patches[i]=p;
            best[i]=float.MaxValue;
        }
        // Snap the representative sample to a real occupied cell near each patch centre.
        for(int i=0;i<cells.Length;i++)
        {
            int id=cells[i]; if(id==0) continue;
            mask[i>>5]|=1u<<(i&31);
            int x=i%Width, y=(i/Width)%Height, z=i/(Width*Height);
            float mid=(PatchCells-1)*.5f;
            float error=new Vector3(x%PatchCells-mid,y%PatchCells-mid,z%PatchCells-mid).sqrMagnitude;
            if(error>=best[id]) continue;
            best[id]=error;
            var p=patches[id];
            p.position=Min+new Vector3(x+.5f,y+.5f,z+.5f)*Cell;
            patches[id]=p;
        }
        var probeHits=new ushort[ProbeCount*Rays];
        var links=new ushort[patches.Count*Links];
        var directions=new Vector3[Rays];
        for(int i=0;i<Rays;i++) directions[i]=ProbeDirection(i);
        Parallel.For(0,ProbeCount,i=>{
            var pos=ProbePosition(i);
            for(int j=0;j<Rays;j++) probeHits[i*Rays+j]=Hit(pos,directions[j],0);
        });
        // Uniform disk -> cosine hemisphere. One fixed, decorrelated set per patch.
        Parallel.For(1,patches.Count,i=>{
            var p=patches[i];
            var n=p.normal;
            var u=Vector3.Cross(n,Math.Abs(n.y)>.9f?Vector3.right:Vector3.up).normalized;
            var v=Vector3.Cross(n,u);
            for(int j=0;j<Links;j++)
            {
                float t=(j+.5f)/Links;
                double angle=j*2.39996323+(i%233)*.61803399;
                var dir=n*(float)Math.Sqrt(1-t)+(u*(float)Math.Cos(angle)+v*(float)Math.Sin(angle))*(float)Math.Sqrt(t);
                links[i*Links+j]=Hit(p.position+n*(Cell*1.1f),dir,i);
            }
        });
        void V(BinaryWriter w,Vector3 v){w.Write(v.x);w.Write(v.y);w.Write(v.z);}
        Directory.CreateDirectory(Folder);
        using(var buffer=new MemoryStream())
        using(var w=new BinaryWriter(buffer))
        {
            w.Write(Magic); w.Write(RoomTransportLayout.Version); w.Write(patches.Count); w.Write(ProbeCount);
            V(w,-sun.transform.forward); w.Write(sun.shadowStrength);
            var rgb=sun.color.linear*sun.intensity;
            V(w,new Vector3(rgb.r,rgb.g,rgb.b));w.Write(Cell);
            foreach(var patch in patches)
            {
                V(w,patch.position);
                Color32 c=new Color(patch.diffuse.x,patch.diffuse.y,patch.diffuse.z);
                w.Write(c.r);w.Write(c.g);w.Write(c.b);w.Write((byte)0);
                V(w,patch.normal);w.Write(0);
            }
            foreach(uint bits in mask) w.Write(bits);
            foreach(ushort id in links) w.Write(id);
            foreach(ushort id in probeHits) w.Write(id);
            w.Flush();
            File.WriteAllBytes(PathName,buffer.ToArray());
        }
        AssetDatabase.ImportAsset(PathName,ImportAssetOptions.ForceSynchronousImport);
        RoomTransportLayout.Invalidate();
    }
}

using System;
using UnityEditor;
using UnityEngine;

namespace Water
{
    // Run the same finite-volume kernel as the island with controlled bathymetry.
    public static class IslandFlowValidation
    {
        private const int Size = 256;
        private const float Dt = .04f;
        private enum Bed { Flat, Reef, LowReef, Beach, FromWest, FromEast }

        private struct Gauges
        {
            public float westWetTime, eastWetTime;
            public float transmitted, reflected, around, crestDepth, finalDepth;
        }

        [MenuItem("Tools/Water/Validate island flow")]
        public static void Run()
        {
            var shader = Resources.Load<ComputeShader>("SampleOceanAtShore");
            var flat = Measure(shader, Bed.Flat);
            var reef = Measure(shader, Bed.Reef);
            var low = Measure(shader, Bed.LowReef);
            var beach = Measure(shader, Bed.Beach);
            if (flat.transmitted < .12f || reef.reflected < flat.reflected + .06f ||
                reef.transmitted > flat.transmitted * .6f || reef.around < .10f ||
                reef.crestDepth > .001f || low.crestDepth < .02f ||
                beach.crestDepth < .02f || beach.finalDepth > beach.crestDepth * .6f)
                throw new InvalidOperationException("Island flow tank failed. See the four gauge records.");
            var eastward = Measure(shader, Bed.FromWest);
            var westward = Measure(shader, Bed.FromEast);
            if (!(eastward.westWetTime > 0 && eastward.eastWetTime > eastward.westWetTime &&
                  westward.eastWetTime > 0 && westward.westWetTime > westward.eastWetTime))
                throw new InvalidOperationException("Reversing the incident wave did not reverse first wetting.");
            Debug.Log("ISLAND_FLOW_TANK_PASS");
        }

        private static RenderTexture CreateState()
        {
            var texture = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            texture.enableRandomWrite = true;
            texture.Create();
            return texture;
        }

        private static Gauges Measure(ComputeShader shader, Bed layout)
        {
            var state = CreateState();
            var next = CreateState();
            var data = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
            var target = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
            var initial = new Color[Size*Size];
            var incident = new Color[initial.Length];
            var previous = RenderTexture.active;
            try
            {
                bool directional = layout == Bed.FromWest || layout == Bed.FromEast;
                int direction = layout == Bed.FromWest ? 1 : -1;
                for (int y=0; y<Size; y++)
                for (int x=0; x<Size; x++)
                {
                    float bed = -4f;
                    if (directional && x>=122 && x<=133 && y>=80 && y<=176) bed=.12f;
                    else if (layout == Bed.Beach) bed += Mathf.Max(0,x-100)*.12f;
                    else if (!directional && layout != Bed.Flat && x>=122 && x<=127 && y>=80 && y<=176)
                        bed = layout == Bed.Reef ? 2f : .12f;
                    float offset = (x-73f)/7f;
                    float eta = directional ? 0f : .55f*Mathf.Exp(-.5f*offset*offset);
                    float h = Mathf.Max(0,eta-bed);
                    int index = x+y*Size;
                    initial[index] = new Color(h,h>0 ? eta*Mathf.Sqrt(9.81f*4f) : 0,0,bed);
                    bool inlet = directional && (x-127.5f)*direction<0;
                    float forcing = inlet ? .55f : 0;
                    incident[index] = new Color(forcing,direction*forcing*Mathf.Sqrt(9.81f*4f),0,bed);
                }
                data.SetPixels(initial); data.Apply();
                target.SetPixels(incident); target.Apply();
                Graphics.CopyTexture(data,state);
                int kernel = shader.FindKernel("StepWater");
                shader.SetTexture(kernel,"_Boundary",target);
                shader.SetVector("_Cell",Vector2.one);
                shader.SetFloat("_Dt",Dt);
                shader.SetFloat("_SpeedLimit",25f);
                var result = new Gauges();
                for (int i=1; i<=1000; i++)
                {
                    shader.SetTexture(kernel,"_State",state);
                    shader.SetTexture(kernel,"_Next",next);
                    shader.Dispatch(kernel,32,32,1);
                    (state,next)=(next,state);
                    if (i%20 != 0) continue;
                    RenderTexture.active=state;
                    data.ReadPixels(new Rect(0,0,Size,Size),0,0,false);
                    var pixels=data.GetRawTextureData<Color>();
                    float Elevation(int x,int y) { var s=pixels[x+Size*y];return s.r+s.a; }
                    if (result.westWetTime == 0 && pixels[122+Size*128].r>.02f) result.westWetTime=i*Dt;
                    if (result.eastWetTime == 0 && pixels[133+Size*128].r>.02f) result.eastWetTime=i*Dt;
                    if (i*Dt<16f) result.transmitted=Mathf.Max(result.transmitted,Elevation(145,128));
                    if (i*Dt>8f && i*Dt<16f) result.reflected=Mathf.Max(result.reflected,Elevation(110,128));
                    result.around=Mathf.Max(result.around,Elevation(145,58));
                    result.finalDepth=pixels[(layout==Bed.Beach ? 135 : 124)+Size*128].r;
                    if (!(result.finalDepth>=0 && result.finalDepth<10)) throw new Exception("Invalid tank depth");
                    result.crestDepth=Mathf.Max(result.crestDepth,result.finalDepth);
                }
                Debug.Log($"ISLAND_FLOW {layout}: transmitted={result.transmitted:F3} reflected={result.reflected:F3} " +
                    $"bypass={result.around:F3} maxDepth={result.crestDepth:F3} finalDepth={result.finalDepth:F3} " +
                    $"westWet={result.westWetTime:F1} eastWet={result.eastWetTime:F1}");
                return result;
            }
            finally
            {
                RenderTexture.active=previous;
                state.Release(); next.Release();
                UnityEngine.Object.DestroyImmediate(state); UnityEngine.Object.DestroyImmediate(next);
                UnityEngine.Object.DestroyImmediate(data); UnityEngine.Object.DestroyImmediate(target);
            }
        }
    }
}

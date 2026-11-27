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
        private const float SurgeAmplitude = 30f;
        private enum Bed { Flat, Reef, LowReef, Beach, FromWest, FromEast, SurgeFlat, SurgeReef, Drain }

        private struct Gauges
        {
            public float westWetTime, eastWetTime;
            public float transmitted, reflected, around, crestDepth, finalDepth;
            public float wallCrest, slopeDepth, basinDepth;
        }

        [MenuItem("Tools/Water/Validate island flow")]
        public static void Run()
        {
            var shader = Resources.Load<ComputeShader>("SampleOceanAtShore");
            ValidateLowWindIncident(shader);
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

            var surge = Measure(shader, Bed.SurgeFlat);
            var blockedSurge = Measure(shader, Bed.SurgeReef);
            if (surge.transmitted < 8f || blockedSurge.transmitted > surge.transmitted * .8f ||
                blockedSurge.around < 5f || blockedSurge.crestDepth > .001f ||
                blockedSurge.wallCrest > 1.5f * SurgeAmplitude)
                throw new InvalidOperationException("The 30 m surge did not pass around the emergent reef.");

            var drainage = Measure(shader, Bed.Drain);
            if (drainage.slopeDepth > .025f || drainage.basinDepth < .10f)
                throw new InvalidOperationException("Bulk swash must leave the slope while the basin retains water.");
            Debug.Log("ISLAND_FLOW_TANK_PASS");
        }

        // A calm wind sea must not invalidate the discharge of a travelling swell.
        // Exercise the actual sampling kernel at kh >> 1 and compare its two flux
        // components with the linear finite-depth solution on a flat shelf.
        private static void ValidateLowWindIncident(ComputeShader source)
        {
            var shader = UnityEngine.Object.Instantiate(source);
            var shelf = new Texture2D(1,1,TextureFormat.RGBAFloat,false,true);
            var readback = new Texture2D(8,8,TextureFormat.RGBAFloat,false,true);
            var output = CreateState();
            var previous = RenderTexture.active;
            try
            {
                shelf.SetPixel(0,0,new Color(-6,-256,0,0));
                shelf.Apply();
                int kernel = shader.FindKernel("SampleOcean");
                shader.SetMatrix("_WorldToIslandShore", Matrix4x4.identity);
                shader.SetMatrix("_IslandToWorld", Matrix4x4.identity);
                shader.SetVector("_IslandShoreBounds",new Vector4(-64,-64,128,128));
                shader.SetVector("_IslandShoreLevels",new Vector4(0,1,0,1));
                shader.SetVector("_IslandTerrainBounds",Vector4.zero);
                shader.SetVector("_WaveTrain",new Vector4(.11f,0,1,1));
                shader.SetFloat("_OceanWaveTime",0);
                shader.SetVector("_OceanWindDirection",new Vector4(0,1,17.2f,0));
                shader.SetTexture(kernel,"_IslandShoreField",shelf);
                shader.SetTexture(kernel,"_IslandTerrainField",Texture2D.blackTexture);
                for (int band=0;band<3;band++)
                    shader.SetTexture(kernel,"_OceanFFTDisplacement"+band,Texture2D.blackTexture);
                shader.SetTexture(kernel,"_Samples",output);
                float c = Mathf.Sqrt(9.81f*(float)Math.Tanh(.11f*6)/.11f);
                foreach (float enabled in new[]{0f,1f})
                {
                    shader.SetVector("_OceanFFTInvLengths",new Vector4(.01f,.03f,.14f,enabled));
                    shader.Dispatch(kernel,32,32,1);
                    RenderTexture.active = output;
                    readback.ReadPixels(new Rect(124,124,8,8),0,0,false);
                    float peak = 0;
                    foreach (var v in readback.GetRawTextureData<Color>())
                    {
                        if (!(Mathf.Abs(v.a+6)<1e-4f && Mathf.Abs(v.g-c*v.r)<1e-4f && Mathf.Abs(v.b)<1e-4f))
                            throw new InvalidOperationException("Low-wind swell discharge is invalid.");
                        peak = Mathf.Max(peak,Mathf.Abs(v.r));
                    }
                    if (peak < .1f) throw new InvalidOperationException("The incident swell disappeared.");
                }
            }
            finally
            {
                RenderTexture.active = previous;
                output.Release();
                UnityEngine.Object.DestroyImmediate(output);
                UnityEngine.Object.DestroyImmediate(shelf);
                UnityEngine.Object.DestroyImmediate(readback);
                UnityEngine.Object.DestroyImmediate(shader);
            }
        }

        // The drained basin lies above mean sea level while the incident target is dry.
        // Check the published water column used for clipping in the storm regime.
        private static void ValidatePublishedColumn(ComputeShader shader, RenderTexture state,
            RenderTexture output, Texture2D incident, Texture2D readback)
        {
            const int x = 141, y = 128;
            Color conserved = readback.GetRawTextureData<Color>()[x + Size*y];
            var correction = CreateState();
            var wetness = new RenderTexture(Size,Size,0,RenderTextureFormat.RFloat) { enableRandomWrite = true };
            try
            {
                wetness.Create();
                RenderTexture.active = wetness;
                GL.Clear(false,true,Color.clear);
                int publish = shader.FindKernel("PublishWater");
                shader.SetTexture(publish,"_State",state);
                shader.SetTexture(publish,"_Incident",incident);
                shader.SetTexture(publish,"_Samples",output);
                shader.SetTexture(publish,"_Correction",correction);
                shader.SetTexture(publish,"_Wetness",wetness);
                shader.SetFloat("_WetnessDecay",1f);
                shader.Dispatch(publish,32,32,1);
                RenderTexture.active = output;
                readback.ReadPixels(new Rect(x,y,1,1),0,0,false);
                Color water = readback.GetRawTextureData<Color>()[0];
                if (!(Mathf.Abs(water.g-conserved.r)<1e-5f && Mathf.Abs(water.r-conserved.a-water.g)<1e-5f))
                    throw new InvalidOperationException("Published basin height and depth disagree with the solved column.");
            }
            finally
            {
                correction.Release();
                wetness.Release();
                UnityEngine.Object.DestroyImmediate(correction);
                UnityEngine.Object.DestroyImmediate(wetness);
            }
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
                bool surge = layout == Bed.SurgeFlat || layout == Bed.SurgeReef;
                bool drain = layout == Bed.Drain;
                float dt = surge ? .008f : Dt;
                int direction = layout == Bed.FromWest ? 1 : -1;
                for (int y=0; y<Size; y++)
                for (int x=0; x<Size; x++)
                {
                    float bed = -4f;
                    if (surge)
                        bed = layout == Bed.SurgeReef && x>=122 && x<=127 && y>=103 && y<=153 ? 85f : -28f;
                    else if (drain)
                    {
                        bed = Mathf.Clamp((x-112)*.16f,-4f,5f);
                        if (x>=138 && x<=145 && y>=124 && y<=132) bed=3.6f;
                    }
                    else if (directional && x>=122 && x<=133 && y>=80 && y<=176) bed=.12f;
                    else if (layout == Bed.Beach) bed += Mathf.Max(0,x-100)*.12f;
                    else if (!directional && layout != Bed.Flat && x>=122 && x<=127 && y>=80 && y<=176)
                        bed = layout == Bed.Reef ? 2f : .12f;
                    float offset = surge ? (x-88f)/8f : (x-73f)/7f;
                    float eta = directional ? 0f : (surge ? SurgeAmplitude : .55f)*Mathf.Exp(-.5f*offset*offset);
                    if (drain)
                        eta = Mathf.Max(0,bed) + (x>=117 && x<=146 && y>=100 && y<=155 ? .28f : 0f);
                    float h = Mathf.Max(0,eta-bed);
                    int index = x+y*Size;
                    float q = drain || h<=0 ? 0f : eta*Mathf.Sqrt(9.81f*(surge ? 28f : 4f));
                    initial[index] = new Color(h,q,0,bed);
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
                shader.SetMatrix("_WorldToIslandShore", Matrix4x4.identity);
                shader.SetVector("_WaveTrain",directional ? new Vector4(direction*.11f,0,1,1) :
                    new Vector4(0,0,0,surge || drain ? SurgeAmplitude : 0));
                shader.SetFloat("_Dt",dt);
                shader.SetFloat("_SpeedLimit",25f);
                var result = new Gauges();
                int steps = drain ? 300 : 1000;
                for (int i=1; i<=steps; i++)
                {
                    shader.SetTexture(kernel,"_State",state);
                    shader.SetTexture(kernel,"_Next",next);
                    shader.Dispatch(kernel,32,32,1);
                    (state,next)=(next,state);
                    if (directional && i == 1)
                    {
                        // This interior cell has a nonzero exterior target. No face flux can
                        // reach it from the inlet in a single step through initially still water.
                        int gaugeX = direction > 0 ? 110 : 145;
                        RenderTexture.active = state;
                        data.ReadPixels(new Rect(gaugeX,128,1,1),0,0,false);
                        if (Mathf.Abs(data.GetRawTextureData<Color>()[0].r - 4f) > 1e-5f)
                            throw new InvalidOperationException("Incident forcing changed an interior cell before arrival.");
                    }
                    if (i%20 != 0) continue;
                    RenderTexture.active=state;
                    data.ReadPixels(new Rect(0,0,Size,Size),0,0,false);
                    var pixels=data.GetRawTextureData<Color>();
                    float Elevation(int x,int y) { var s=pixels[x+Size*y];return s.r+s.a; }
                    if (result.westWetTime == 0 && pixels[122+Size*128].r>.02f) result.westWetTime=i*dt;
                    if (result.eastWetTime == 0 && pixels[133+Size*128].r>.02f) result.eastWetTime=i*dt;
                    if (i*dt<(surge ? 4f : 16f)) result.transmitted=Mathf.Max(result.transmitted,Elevation(145,128));
                    if (surge ? i*dt<4f : i*dt>8f && i*dt<16f)
                        result.reflected=Mathf.Max(result.reflected,Elevation(110,128));
                    if (surge && i*dt<4f)
                        result.wallCrest=Mathf.Max(result.wallCrest,Elevation(121,128));
                    result.around=Mathf.Max(result.around,Elevation(145,surge ? 96 : 58));
                    result.finalDepth=pixels[(layout==Bed.Beach ? 135 : 124)+Size*128].r;
                    if (!(result.finalDepth>=0 && result.finalDepth<(surge ? 110 : 10)))
                        throw new Exception("Invalid tank depth");
                    result.crestDepth=Mathf.Max(result.crestDepth,result.finalDepth);
                    if (drain && i == steps)
                    {
                        for (int z=105; z<=151; z++)
                        for (int x=119; x<=135; x++)
                            result.slopeDepth += pixels[x+Size*z].r;
                        result.slopeDepth /= 47*17;
                        result.basinDepth = pixels[141+Size*128].r;
                    }
                }
                if (drain)
                    ValidatePublishedColumn(shader,state,next,target,data);
                Debug.Log($"ISLAND_FLOW {layout}: transmitted={result.transmitted:F3} reflected={result.reflected:F3} " +
                    $"bypass={result.around:F3} maxDepth={result.crestDepth:F3} finalDepth={result.finalDepth:F3} " +
                    $"westWet={result.westWetTime:F1} eastWet={result.eastWetTime:F1} " +
                    $"wallCrest={result.wallCrest:F3} slopeDepth={result.slopeDepth:F3} basinDepth={result.basinDepth:F3}");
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

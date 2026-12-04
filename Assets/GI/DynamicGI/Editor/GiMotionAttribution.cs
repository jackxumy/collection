using System;
using System.IO;
using System.Linq;
using Collection.Lighting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

internal static partial class GiGapValidation
{
    public static void RunMotionAttribution() => CompareMotion(0);
    public static void RunMotionSupport() => CompareMotion(-1);
    public static void RunMotionE2() => CompareMotion(2);
    public static void RunEdgeRegression()
    {
        const string folder = "Artifacts/GiEdgeRegression";
        Directory.CreateDirectory(folder);
        int oldSpike = Shader.GetGlobalInt("_GiDebugMotionSpike");
        int oldBox = Shader.GetGlobalInt("_GiDebugFallbackBox");
        try
        {
            void Compare(string name, Action run)
            {
                foreach (int mode in new[] { 0, 1 })
                {
                    Shader.SetGlobalInt("_GiDebugMotionSpike", mode);
                    Shader.SetGlobalInt("_GiDebugFallbackBox", mode);
                    Debug.Log($"EDGE_REGRESSION {name} mode={mode}");
                    exposure = 1f;
                    run();
                    File.WriteAllText($"{folder}/{name}-{mode}.txt",
                        $"motionSpike={mode} fallbackBox={mode}\n" + Report);
                    if (name == "sparkle")
                    {
                        string images = $"{folder}/images-{mode}";
                        Directory.CreateDirectory(images);
                        foreach (string file in Directory.GetFiles(SparkFolder, "*.png"))
                            File.Copy(file, Path.Combine(images, Path.GetFileName(file)), true);
                    }
                }
            }
            Compare("sparkle", RunMotionSparkle);
            Compare("motion", RunMotion);
            Compare("interior", RunInteriorMotion);
            Compare("object", RunObjectMotion);
            Compare("flicker", RunFlicker1080);
            Compare("gap", Run);
        }
        finally
        {
            Shader.SetGlobalInt("_GiDebugMotionSpike", oldSpike);
            Shader.SetGlobalInt("_GiDebugFallbackBox", oldBox);
        }
        Debug.Log("GI_EDGE_REGRESSION_OK");
    }

    public static void RunMotionE1E2() => CompareMotion(1, true);
    public static void RunMotionE1() => CompareMotion(1);
    static void CompareMotion(int test, bool combineFallback = false)
    {
        string profile = test switch
        {
            -1 => "Support",
            0 => "Attribution",
            1 => combineFallback ? "E1E2" : "E1",
            2 => "E2",
            _ => throw new ArgumentOutOfRangeException(nameof(test))
        };
        string folder = "Artifacts/GiMotion" + profile;
        Directory.CreateDirectory(folder);
        Report.Clear();
        var camera = PrepareStaticValidationCamera();
        var start = new Pose(camera.transform.position, camera.transform.rotation);
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        var features = GetMotionRendererFeatures();
        var feature = features.OfType<DynamicGIRendererFeature>().Single();
        var previous = camera.targetTexture;
        bool enabled = gi.enabled, indirect = gi.indirectOnly;
        float reflections = gi.roughReflections, near = gi.nearTraceDistance;
        int rays = gi.raysPerProbe;
        const string seed = "_GiDebugSeedOffset";
        var globals = new[] { seed, "_DynamicGIDebugCache", "_GiDebugStratifiedGather", "_GiDebugFreezeJitter",
            "_GiDebugRejectFireflies", "_DynamicGIDebugSkip", "_GiDebugFreezePlacement", "_GiDebugFallbackBox", "_GiDebugMotionSpike" };
        var original = globals.ToDictionary(key => key, key => Shader.GetGlobalInt(key));
        void Reset()
        {
            gi.enabled = true;
            gi.indirectOnly = true;
            gi.roughReflections = reflections;
            gi.nearTraceDistance = near;
            gi.raysPerProbe = rays;
            foreach (string key in globals) Shader.SetGlobalInt(key, 0);
        }
        var pass = new EdgePass {
            material = new Material(Shader.Find("Hidden/GI/MotionSparkleGeometry")),
            output = new RenderTexture(SW, SH, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear),
            renderPassEvent = RenderPassEvent.AfterRenderingOpaques
        };
        pass.ConfigureInput(ScriptableRenderPassInput.Depth | ScriptableRenderPassInput.Normal);
        camera.targetTexture = target = new RenderTexture(SW, SH, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(SW, SH, TextureFormat.RGBAHalf, false, true);
        try
        {
            Reset();
            Line($"GI settings: {DescribeQuality(gi)} seedOffset=k*100003 K={KSeeds} near={near} reflections={reflections}");
            gi.enabled = false;
            var surfaces = CaptureMotionGeometry(camera, features.OfType<Water.WorldCloudRendererFeature>().Single(), start, SW, SH);
            var masks = MotionCheckpoints.Select(frame => {
                SetMotionPose(camera, start, frame);
                return SparkEdges(camera, pass);
            }).ToArray();
            float[][] References() => MotionCheckpoints.Select(frame =>
                CaptureMotionReference(camera, feature, start, frame, SW, SH).Select(Lum).ToArray()).ToArray();
            double Measure(string label, float[][] reference)
            {
                Debug.Log(folder + " " + label);
                var frames = ReplaySparkles(camera, feature, start, combineFallback);
                double sum = 0;
                for (int j = 0; j < frames.Length; j++)
                {
                    int i = Math.Min(j, MotionCheckpoints.Length - 1);
                    string suffix = j == i ? MotionCheckpoints[i].ToString() : "stop16";
                    var result = SparkStats(frames[j], reference[i], masks[i], gi.indirectOnly ? surfaces[i] : null,
                        label + "-" + suffix, false);
                    if (j == i) sum += result[0];
                }
                File.WriteAllText(folder + "/report.txt", Report.ToString());
                return sum;
            }
            if (test == -1)
            {
                Reset();
                InspectSupport(camera, feature, start, masks, gi.EffectiveSpacing(SW, SH));
            }
            else if (test != 0)
            {
                Reset();
                var reference = References();
                Line("GI settings: _GiDebugFallbackBox=0 _GiDebugMotionSpike=0");
                Measure("default", reference);
                Reset();
                string key = test == 2 ? "_GiDebugFallbackBox" : "_GiDebugMotionSpike";
                Shader.SetGlobalInt(key, 1);
                if (combineFallback)
                {
                    Shader.SetGlobalInt("_GiDebugFallbackBox", 1);
                    Line("GI settings: _GiDebugFallbackBox=1");
                }
                Line($"GI settings: {key}=1");
                Measure(test == 2 ? "fallback" : profile, reference);
            }
            else
            {
                double off = Measure("off", References());
                Reset();
                gi.indirectOnly = false;
                double full = Measure("full", References());
                if (off >= .9 * full) throw new Exception("E10: GI off retains >=90% of full S");
                Reset();
                var baseline = References();
                Line("GI-only controls share default static references. E includes energy changes.");
                Measure("default", baseline);
                Reset();
                InspectMotion(camera, feature, start, masks, pass.output);
                void Control(string label, Action change)
                {
                    Reset();
                    change();
                    Measure(label, baseline);
                }
                Control("noReflection", () => gi.roughReflections = 0);
                Control("noScreenCache", () => Shader.SetGlobalInt("_DynamicGIDebugCache", 1));
                Control("noVolumeCache", () => Shader.SetGlobalInt("_DynamicGIDebugCache", 2));
                Control("stratified", () => Shader.SetGlobalInt("_GiDebugStratifiedGather", 1));
                Control("fixedJitter", () => Shader.SetGlobalInt("_GiDebugFreezeJitter", 1));
                Control("reject", () => Shader.SetGlobalInt("_GiDebugRejectFireflies", 1));
                Control("noAtrous", () => Shader.SetGlobalInt("_DynamicGIDebugSkip", 16));
                Control("noFullTemporal", () => Shader.SetGlobalInt("_DynamicGIDebugSkip", 32));
                Control("fixedClipmap", () => Shader.SetGlobalInt("_GiDebugFreezePlacement", 1));
                Control("exact", () => gi.nearTraceDistance = gi.traceDistance);
                Control("eightRays", () => gi.raysPerProbe = 8);
            }
        }
        finally
        {
            Reset();
            foreach (var entry in original) Shader.SetGlobalInt(entry.Key, entry.Value);
            gi.enabled = enabled;
            gi.indirectOnly = indirect;
            camera.targetTexture = previous;
            camera.transform.SetPositionAndRotation(start.position, start.rotation);
            feature.Create();
            foreach (Object obj in new Object[] { target, readback, pass.material, pass.output }) Object.DestroyImmediate(obj);
            readback = null;
            target = null;
            File.WriteAllText(folder + "/report.txt", Report.ToString());
        }
        Debug.Log($"GI_MOTION_{profile.ToUpperInvariant()}_OK");
    }

    static void InspectSupport(Camera camera, DynamicGIRendererFeature feature, Pose start, bool[][] masks, int spacing)
    {
        int width = SW / spacing, height = SH / spacing;
        var images = Enumerable.Range(0, 3).Select(_ => new RenderTexture(width, height, 0,
            RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)).ToArray();
        var texture = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
        var previous = RenderTexture.active;
        try
        {
            feature.Create();
            SetMotionPose(camera, start, -1);
            for (int f = -64; f < 180; f++)
            {
                if (f >= 0) SetMotionPose(camera, start, f);
                int j = Array.IndexOf(MotionCheckpoints, f);
                DynamicGIRendererFeature.SupportInspection = j >= 0 ? images : null;
                camera.Render();
                if (j < 0) continue;
                var pixels = images.Select(image => {
                    RenderTexture.active = image;
                    texture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    return texture.GetPixels();
                }).ToArray();
                RenderTexture.active = previous;
                foreach (bool edge in new[] { true, false })
                {
                    int count = 0, isolated = 0, first = 0;
                    for (int i = 0; i < width * height; i++)
                    {
                        Color p = pixels[0][i];
                        if (p.a < 1 || p.a >= 8) continue;
                        int x = Mathf.Clamp((int)(p.r * SW), 0, SW - 1);
                        int y = Mathf.Clamp((int)(p.g * SH), 0, SH - 1);
                        if (masks[j][y * SW + x] != edge) continue;
                        count++;
                        if (p.b < .01f) first++;
                        if (pixels.All(data => data[i].b < .01f)) isolated++;
                    }
                    if (count == 0) throw new Exception("No short history probes");
                    Line($"frame={f} edge={edge} short={count} weakStep1={first} weakAll={isolated} ratio={isolated/(double)count:P4}");
                }
            }
        }
        finally
        {
            DynamicGIRendererFeature.SupportInspection = null;
            RenderTexture.active = previous;
            Object.DestroyImmediate(texture);
            foreach (var image in images) Object.DestroyImmediate(image);
        }
    }

    static void InspectMotion(Camera camera, DynamicGIRendererFeature feature, Pose start, bool[][] masks, RenderTexture output)
    {
        feature.Create();
        SetMotionPose(camera, start, -1);
        using var hits = new ComputeBuffer(3, sizeof(uint));
        var previous = RenderTexture.active;
        try
        {
            for (int frame = -64; frame < 180; frame++)
            {
                if (frame >= 0) SetMotionPose(camera, start, frame);
                int index = Array.IndexOf(MotionCheckpoints, frame);
                if (index < 0) { camera.Render(); continue; }
                var counters = new uint[3];
                hits.SetData(counters);
                DynamicGIRendererFeature.HistoryInspection = output;
                DynamicGIRendererFeature.HitCounts = hits;
                camera.Render();
                DynamicGIRendererFeature.HistoryInspection = null;
                DynamicGIRendererFeature.HitCounts = null;
                hits.GetData(counters);
                if (counters[0] == 0) throw new Exception("Missing SDF counters");
                Line($"inspect seed=0 frame={frame} SDF empty={counters[1]}/{counters[0]} exhausted={counters[2]}");
                RenderTexture.active = output;
                readback.ReadPixels(new Rect(0, 0, SW, SH), 0, 0, false);
                RenderTexture.active = previous;
                var pixels = readback.GetPixels();
                foreach (bool edge in new[] { true, false })
                {
                    int count = 0, boxes = 0, empty = 0;
                    int[] valid = new int[4], length = new int[4];
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        var p = pixels[i];
                        if (p.a == 0 || masks[index][i] != edge) continue;
                        count++;
                        if (p.b >= 0) boxes++;
                        if (p.b == 0) empty++;
                        valid[p.r <= .05f ? 0 : p.r < .5f ? 1 : p.r < .95f ? 2 : 3]++;
                        length[p.g < 2 ? 0 : p.g < 4 ? 1 : p.g < 8 ? 2 : 3]++;
                    }
                    if (boxes == 0) throw new Exception("Missing history boxes");
                    Line($"edge={edge} pixels={count} empty={empty}/{boxes} valid(.05,.5,.95)={string.Join(",", valid)} length(2,4,8)={string.Join(",", length)}");
                }
            }
        }
        finally
        {
            RenderTexture.active = previous;
            DynamicGIRendererFeature.HistoryInspection = null;
            DynamicGIRendererFeature.HitCounts = null;
        }
    }
}

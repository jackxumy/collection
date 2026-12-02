using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Collection.Lighting;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

internal static partial class GiGapValidation
{
    private static readonly (string Name, int Mask)[] ProfileStages =
    {
        ("All passes", 0),
        ("Volume injection", 1),
        ("Diffuse gather rays", 2),
        ("Reflection gather rays", 4),
        ("Resolve spatial", 8),
        ("À-trous filter", 16),
        ("Full-resolution temporal", 32),
        ("GI disabled", -1)
    };

    public static void RunPassTimings() => RunTimings(false);

    public static void RunGatherTimings() => RunTimings(true);

    private static void RunTimings(bool compareGather)
    {
        Report.Clear();
        string folder = compareGather ? "Artifacts/GiGatherTimings" : "Artifacts/GiPassTimings";
        var stages = compareGather ? new[] { ("Fragment gather", 0), ("Compute gather", 1), ("Compute gather with bins", 2), ("Compute reservoir reuse", 3), ("GI disabled", -1) }
            : ProfileStages;
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var feature = GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        var savedPose = new Pose(camera.transform.position, camera.transform.rotation);
        var savedTarget = camera.targetTexture;
        bool savedEnabled = gi.enabled, savedPreset = gi.useQualityPreset, savedProtection = gi.protectProbeResolution;
        GiQuality savedQuality = gi.quality;
        bool savedIndirect = gi.indirectOnly, savedReservoir = gi.reservoirSampling;
        int savedMask = Shader.GetGlobalInt("_DynamicGIDebugSkip");
        int savedRaster = Shader.GetGlobalInt("_GiForceFragmentGather");
        int savedBins = Shader.GetGlobalInt("_GiEnableDirectionBuckets");
        const int width = 1920, height = 1080;
        target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        Line($"GIScene {width}x{height} {(compareGather ? "gather backend comparison" : "GI pass ablations")}, " +
             $"{SystemInfo.graphicsDeviceName} / {SystemInfo.graphicsDeviceType}.");
        Line("Timings include camera rendering and synchronous HDR readback. Each value is the median of three round means of 24 frames.");
        Line("The camera moves inside a single clipmap cell so the motion filter is active without volume rebuilds.");
        try
        {
            gi.useQualityPreset = true;
            gi.protectProbeResolution = false;
            gi.indirectOnly = false;
            foreach (var quality in new[] { GiQuality.Medium, GiQuality.High })
            {
                gi.quality = quality;
                Line($"GI settings: {DescribeQuality(gi)}");
                var measurements = new double[stages.Length, 3];
                var contributions = new double[stages.Length, 3];
                for (int round = 0; round < 3; round++)
                    for (int i = 0; i < stages.Length; i++)
                    {
                        int stage = (i + round * 3) % stages.Length;
                        int mask = stages[stage].Item2;
                        gi.enabled = mask >= 0;
                        Shader.SetGlobalInt("_DynamicGIDebugSkip", compareGather ? 0 : Mathf.Max(mask, 0));
                        Shader.SetGlobalInt("_GiForceFragmentGather", compareGather && mask == 0 ? 1 : 0);
                        Shader.SetGlobalInt("_GiEnableDirectionBuckets", compareGather && mask == 2 ? 1 : 0);
                        gi.reservoirSampling = compareGather && mask == 3 || !compareGather && savedReservoir;
                        feature.Create();
                        for (int frame = -24; frame < 0; frame++)
                            RenderProfileFrame(camera, width, height, frame);
                        var timer = Stopwatch.StartNew();
                        for (int frame = 0; frame < 24; frame++)
                            RenderProfileFrame(camera, width, height, frame);
                        measurements[stage, round] = timer.Elapsed.TotalMilliseconds / 24;
                        if (compareGather && mask >= 0)
                        {
                            var fullGi = Shader.GetGlobalTexture("_DynamicGIDiffuseFull") as RenderTexture;
                            if (!fullGi)
                                throw new InvalidOperationException("Gather did not publish a GI texture.");
                            var active = RenderTexture.active;
                            try
                            {
                                RenderTexture.active = fullGi;
                                readback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                                contributions[stage, round] = readback.GetPixels().Average(pixel => (double)Lum(pixel));
                            }
                            finally
                            {
                                RenderTexture.active = active;
                            }
                            if (contributions[stage, round] < 0.0001)
                                throw new InvalidOperationException("Gather published a black GI texture.");
                        }
                        if (compareGather && (MotionPassStat(feature, "GatherDispatches") != 0) != (mask > 0))
                            throw new InvalidOperationException("The gather backend did not match the requested profile variant.");
                    }
                var medians = Enumerable.Range(0, stages.Length).Select(stage =>
                    new[] { measurements[stage, 0], measurements[stage, 1], measurements[stage, 2] }.OrderBy(value => value).ElementAt(1)).ToArray();
                if (compareGather)
                {
                    for (int stage = 0; stage < stages.Length - 1; stage++)
                    {
                        double energy = Enumerable.Range(0, 3).Average(round => contributions[stage, round]);
                        double baseline = Enumerable.Range(0, 3).Average(round => contributions[0, round]);
                        Line($"  {stages[stage].Item1}: mean diffuse irradiance={energy:F6}, relative to fragment={energy / baseline:P2}");
                        if (stages[stage].Item2 <= 2 && Math.Abs(energy / baseline - 1.0) > 0.10)
                            throw new InvalidOperationException("Gather irradiance differs from the fragment backend by more than 10%.");
                    }
                }
                for (int stage = 0; stage < stages.Length; stage++)
                    Line($"  {stages[stage].Item1}: {medians[stage]:F2} ms; saved {medians[0] - medians[stage]:F2} ms; " +
                         $"round means {measurements[stage, 0]:F2}, {measurements[stage, 1]:F2}, {measurements[stage, 2]:F2} ms");
            }
        }
        finally
        {
            Shader.SetGlobalInt("_DynamicGIDebugSkip", savedMask);
            Shader.SetGlobalInt("_GiForceFragmentGather", savedRaster);
            Shader.SetGlobalInt("_GiEnableDirectionBuckets", savedBins);
            gi.enabled = savedEnabled;
            gi.useQualityPreset = savedPreset;
            gi.protectProbeResolution = savedProtection;
            gi.quality = savedQuality;
            gi.indirectOnly = savedIndirect;
            gi.reservoirSampling = savedReservoir;
            camera.transform.SetPositionAndRotation(savedPose.position, savedPose.rotation);
            camera.targetTexture = savedTarget;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            target = null;
            readback = null;
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        Debug.Log((compareGather ? "GI_GATHER_TIMINGS_OK " : "GI_PASS_TIMINGS_OK ") + Report);
    }

    private static void RenderProfileFrame(Camera camera, int width, int height, int frame)
    {
        var position = new Vector3(1.6f + 0.08f * Mathf.Sin(frame * 0.22f), 1.55f, 2.4f);
        camera.transform.SetPositionAndRotation(position, Quaternion.Euler(4f, 172f, 0f));
        ReadMotionFrame(camera, width, height, false);
    }
}

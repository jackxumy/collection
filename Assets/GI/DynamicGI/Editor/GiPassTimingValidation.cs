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

    private enum TimingComparison { Passes, Gather, NearCache, Optimized, ScreenProbe }

    public static void RunPassTimings() => RunTimings(TimingComparison.Passes);

    public static void RunGatherTimings() => RunTimings(TimingComparison.Gather);

    public static void RunNearCacheTimings() => RunTimings(TimingComparison.NearCache);

    public static void RunOptimizedTimings() => RunTimings(TimingComparison.Optimized);

    public static void RunScreenProbeTimings() => RunTimings(TimingComparison.ScreenProbe);

    public static void RunScreenProbeAcceptance() => RunTimings(TimingComparison.ScreenProbe, true);

    public static void RunScreenProbeAblations() => RunTimings(TimingComparison.ScreenProbe, diagnoseScreenProbes: true);

    private static void RunTimings(TimingComparison comparison, bool enforceScreenProbeParity = false,
        bool diagnoseScreenProbes = false)
    {
        Report.Clear();
        bool screenProbeParity = true;
        bool compareGather = comparison == TimingComparison.Gather;
        bool compareNearCache = comparison == TimingComparison.NearCache;
        bool compareOptimized = comparison == TimingComparison.Optimized;
        bool compareScreenProbe = comparison == TimingComparison.ScreenProbe;
        bool captureComparison = compareOptimized || compareScreenProbe;
        bool compareImages = comparison != TimingComparison.Passes;
        var (folder, title, marker, stages) = comparison switch
        {
            TimingComparison.Gather => ("Artifacts/GiGatherTimings", "gather backend comparison", "GI_GATHER_TIMINGS_OK",
                new[] { ("Fragment gather", 0), ("Compute gather", 1), ("Compute gather with bins", 2),
                    ("Compute reservoir reuse", 3), ("GI disabled", -1) }),
            TimingComparison.NearCache => ("Artifacts/GiNearCacheTimings", "near-hit cache comparison", "GI_NEAR_CACHE_TIMINGS_OK",
                new[] { ("Default near-hit shading", 0), ("Cached near-hit shading", 4), ("BVH without screen pretrace", 8), ("GI disabled", -1) }),
            TimingComparison.Optimized => ("Artifacts/GiOptimizedTimings", "GI image and timing comparison", "GI_OPTIMIZED_TIMINGS_OK",
                new[] { ("Screen pretrace", 0), ("Direct BVH", 1), ("GI disabled", -1) }),
            TimingComparison.ScreenProbe => ("Artifacts/GiScreenProbeTimings", "native screen probe comparison", "GI_SCREEN_PROBE_TIMINGS_OK",
                new[] { ("Direct BVH", 0), ("Screen probes without world cache", 1), ("GI disabled", -1) }),
            _ => ("Artifacts/GiPassTimings", "GI pass ablations", "GI_PASS_TIMINGS_OK", ProfileStages)
        };
        if (diagnoseScreenProbes)
        {
            folder = "Artifacts/GiScreenProbeAblations";
            title = "screen probe filter and sampling comparison";
            marker = "GI_SCREEN_PROBE_ABLATIONS_OK";
            stages = new[] { ("Direct BVH", 0), ("Native screen probes", 1), ("Disable importance sampling", 2),
                ("Disable spatial filter", 3), ("Disable adaptive probes", 4), ("GI disabled", -1) };
        }
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var feature = GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        var savedPose = new Pose(camera.transform.position, camera.transform.rotation);
        var savedTarget = camera.targetTexture;
        bool savedEnabled = gi.enabled, savedPreset = gi.useQualityPreset, savedProtection = gi.protectProbeResolution;
        GiQuality savedQuality = gi.quality;
        bool savedIndirect = gi.indirectOnly, savedReservoir = gi.reservoirSampling, savedScreenTraces = gi.screenTraces;
        bool savedScreenProbes = gi.screenProbes, savedWorldProbes = gi.worldProbes;
        int savedTile = gi.screenProbeSpacing;
        bool savedImportance = gi.importanceSampling, savedSpatial = gi.probeSpatialFilter, savedAdaptive = gi.adaptiveProbes;
        int savedCache = Shader.GetGlobalInt("_DynamicGIDebugCache");
        int savedMask = Shader.GetGlobalInt("_DynamicGIDebugSkip");
        int savedRaster = Shader.GetGlobalInt("_GiForceFragmentGather");
        int savedBins = Shader.GetGlobalInt("_GiEnableDirectionBuckets");
        const int width = 1920, height = 1080;
        target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        if (captureComparison)
        {
            geometry = Enumerable.Repeat(true, width * height).ToArray();
            geometryCount = geometry.Length;
        }
        Line($"GIScene {width}x{height} {title}, " +
             $"{SystemInfo.graphicsDeviceName} / {SystemInfo.graphicsDeviceType}.");
        Line("Timings include camera rendering and synchronous HDR readback. Each value is the median of three round means of 24 frames.");
        Line("The camera moves inside a single clipmap cell so the motion filter is active without volume rebuilds.");
        try
        {
            gi.useQualityPreset = true;
            gi.protectProbeResolution = false;
            gi.indirectOnly = false;
            if (compareScreenProbe)
            {
                gi.worldProbes = false;
                gi.screenProbeSpacing = 16;
                Line("Both variants use screen pretrace off and world probes off. Screen probe spacing is 16 px.");
            }
            foreach (var quality in new[] { GiQuality.Medium, GiQuality.High })
            {
                gi.quality = quality;
                Line($"GI settings: {DescribeQuality(gi)}");
                var measurements = new double[stages.Length, 3];
                var contributions = new double[stages.Length, 3];
                var snapshots = captureComparison ? new Color[stages.Length][] : null;
                var fullFrames = captureComparison ? new Color[stages.Length][] : null;
                for (int round = 0; round < 3; round++)
                    for (int i = 0; i < stages.Length; i++)
                    {
                        int stage = (i + round * 5) % stages.Length;
                        int mask = stages[stage].Item2;
                        gi.enabled = mask >= 0;
                        Shader.SetGlobalInt("_DynamicGIDebugSkip", compareImages ? 0 : Mathf.Max(mask, 0));
                        Shader.SetGlobalInt("_DynamicGIDebugCache", compareNearCache && mask == 4 ? savedCache | 4 : savedCache);
                        gi.screenTraces = compareOptimized ? (mask & 1) == 0 :
                            compareNearCache ? mask != 8 : savedScreenTraces;
                        if (compareScreenProbe)
                        {
                            gi.screenTraces = false;
                            gi.screenProbes = mask > 0;
                            gi.importanceSampling = diagnoseScreenProbes ? mask != 2 : savedImportance;
                            gi.probeSpatialFilter = diagnoseScreenProbes ? mask != 3 : savedSpatial;
                            gi.adaptiveProbes = diagnoseScreenProbes ? mask != 4 : savedAdaptive;
                        }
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
                        if (captureComparison && mask >= 0 && round == 2)
                            fullFrames[stage] = ReadMotionFrame(camera, width, height, true);
                        if (compareImages && mask >= 0)
                        {
                            var fullGi = Shader.GetGlobalTexture("_DynamicGIDiffuseFull") as RenderTexture;
                            if (!fullGi)
                                throw new InvalidOperationException("Gather did not publish a GI texture.");
                            var active = RenderTexture.active;
                            try
                            {
                                RenderTexture.active = fullGi;
                                readback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                                var pixels = readback.GetPixels();
                                contributions[stage, round] = pixels.Average(pixel => (double)Lum(pixel));
                                if (captureComparison && round == 2)
                                    snapshots[stage] = pixels;
                            }
                            finally
                            {
                                RenderTexture.active = active;
                            }
                            if (contributions[stage, round] < 0.0001)
                                throw new InvalidOperationException("Gather published a black GI texture.");
                        }
                        if (compareScreenProbe && mask >= 0)
                        {
                            bool probeActive = Shader.GetGlobalInt("_DynamicGIScreenProbes") != 0;
                            bool gatherActive = MotionPassStat(feature, "GatherDispatches") != 0;
                            if (probeActive != gi.screenProbes || gatherActive == gi.screenProbes)
                                throw new InvalidOperationException("Screen probe comparison did not run the requested backend.");
                        }
                        if (compareGather && (MotionPassStat(feature, "GatherDispatches") != 0) != (mask > 0))
                            throw new InvalidOperationException("The gather backend did not match the requested profile variant.");
                    }
                var medians = Enumerable.Range(0, stages.Length).Select(stage =>
                    new[] { measurements[stage, 0], measurements[stage, 1], measurements[stage, 2] }.OrderBy(value => value).ElementAt(1)).ToArray();
                if (compareImages)
                {
                    for (int stage = 0; stage < stages.Length - 1; stage++)
                    {
                        double energy = Enumerable.Range(0, 3).Average(round => contributions[stage, round]);
                        double baseline = Enumerable.Range(0, 3).Average(round => contributions[0, round]);
                        Line($"  {stages[stage].Item1}: mean diffuse irradiance={energy:F6}, relative to baseline={energy / baseline:P2}");
                        if (compareGather && stages[stage].Item2 <= 2 && Math.Abs(energy / baseline - 1.0) > 0.10)
                            throw new InvalidOperationException("Gather irradiance differs from the fragment backend by more than 10%.");
                    }
                }
                if (captureComparison)
                    for (int stage = 1; stage < stages.Length - 1; stage++)
                    {
                        float rmse = RelativeRmse(snapshots[stage], snapshots[0]);
                        float fullRmse = RelativeRmse(fullFrames[stage], fullFrames[0]);
                        Line($"  {stages[stage].Item1}: relative diffuse RMSE {rmse:P4}, full image RMSE {fullRmse:P4}");
                        if (compareScreenProbe)
                        {
                            bool valid = rmse <= 0.10f;
                            screenProbeParity &= valid;
                            Line($"  Direct BVH parity (diffuse RMSE <= 10%): {(valid ? "pass" : "fail")}");
                        }
                        if (compareOptimized && Mathf.Max(rmse, fullRmse) > 0.0025f)
                            throw new InvalidOperationException("Direct BVH changed the diffuse or full image by more than 0.25% RMSE.");
                    }
                if (compareScreenProbe)
                {
                    SaveMotionImage(folder, quality + "-direct", fullFrames[0], width, height);
                    SaveMotionImage(folder, quality + "-screen", fullFrames[1], width, height);
                    if (diagnoseScreenProbes)
                        for (int variant = 2; variant < stages.Length - 1; variant++)
                            SaveMotionImage(folder, quality + "-screen-" + variant, fullFrames[variant], width, height);
                }
                for (int stage = 0; stage < stages.Length; stage++)
                    Line($"  {stages[stage].Item1}: {medians[stage]:F2} ms; saved {medians[0] - medians[stage]:F2} ms; " +
                         $"round means {measurements[stage, 0]:F2}, {measurements[stage, 1]:F2}, {measurements[stage, 2]:F2} ms");
            }
        }
        finally
        {
            Shader.SetGlobalInt("_DynamicGIDebugCache", savedCache);
            Shader.SetGlobalInt("_DynamicGIDebugSkip", savedMask);
            Shader.SetGlobalInt("_GiForceFragmentGather", savedRaster);
            Shader.SetGlobalInt("_GiEnableDirectionBuckets", savedBins);
            gi.enabled = savedEnabled;
            gi.useQualityPreset = savedPreset;
            gi.protectProbeResolution = savedProtection;
            gi.quality = savedQuality;
            gi.indirectOnly = savedIndirect;
            gi.reservoirSampling = savedReservoir;
            gi.screenTraces = savedScreenTraces;
            gi.screenProbes = savedScreenProbes;
            gi.worldProbes = savedWorldProbes;
            gi.screenProbeSpacing = savedTile;
            gi.importanceSampling = savedImportance;
            gi.probeSpatialFilter = savedSpatial;
            gi.adaptiveProbes = savedAdaptive;
            camera.transform.SetPositionAndRotation(savedPose.position, savedPose.rotation);
            camera.targetTexture = savedTarget;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            target = null;
            readback = null;
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        if (enforceScreenProbeParity && !screenProbeParity)
            throw new InvalidOperationException("Native screen probes exceed the 10% diffuse parity threshold. See the comparison report.");
        Debug.Log(marker + " " + Report);
    }

    private static void RenderProfileFrame(Camera camera, int width, int height, int frame)
    {
        var position = new Vector3(1.6f + 0.08f * Mathf.Sin(frame * 0.22f), 1.55f, 2.4f);
        camera.transform.SetPositionAndRotation(position, Quaternion.Euler(4f, 172f, 0f));
        ReadMotionFrame(camera, width, height, false);
    }
}

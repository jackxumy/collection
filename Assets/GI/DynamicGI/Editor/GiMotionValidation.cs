using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Collection.Lighting;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

internal static partial class GiGapValidation
{
    private static readonly int[] MotionCheckpoints = { 30, 90, 150, 179 };
    private const int RecoveryFrames = 16;
    private static readonly Pose InteriorMotionStart = new Pose(new Vector3(2f, 1.55f, 2.2f), Quaternion.Euler(4f, 156f, 0f));

    public static void RunMotion() => RunMotionCore(false, true);

    public static void RunInteriorMotion() => RunMotionCore(false, false);

    public static void RunQualityMotion() => RunMotionCore(true, false);

    public static void RunWorldCacheMotion()
    {
        int previous = Shader.GetGlobalInt("_DynamicGIDebugCache");
        try
        {
            // Keep the secondary radiance cache independent of the camera's previous visible region.
            Shader.SetGlobalInt("_DynamicGIDebugCache", previous | 1);
            RunMotionCore(false, true, "Artifacts/GiMotion/world-cache.txt");
        }
        finally
        {
            Shader.SetGlobalInt("_DynamicGIDebugCache", previous);
        }
    }

    private static void RunMotionCore(bool qualitySweep, bool useSavedPose, string reportPath = null)
    {
        Report.Clear();
        string folder = Path.Combine("Artifacts/GiMotion", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var savedPose = new Pose(camera.transform.position, camera.transform.rotation);
        var start = useSavedPose ? savedPose : InteriorMotionStart;
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        bool originalIndirect = gi.indirectOnly;
        bool originalEnabled = gi.enabled;
        GiQuality originalQuality = gi.quality;
        bool originalPreset = gi.useQualityPreset;
        bool originalProtection = gi.protectProbeResolution;
        var features = GetMotionRendererFeatures();
        var feature = features.OfType<DynamicGIRendererFeature>().Single();
        var clouds = features.OfType<Water.WorldCloudRendererFeature>().Single();
        Line($"GIScene camera motion, {SystemInfo.graphicsDeviceName} / {SystemInfo.graphicsDeviceType}, clouds frozen, post-processing disabled.");
        Line($"{(useSavedPose ? "Saved camera" : "Interior")} route start: {start.position.ToString("F2")}, rotation {start.rotation.eulerAngles.ToString("F2")}; 180 frames at 60 Hz.");
        try
        {
            var qualities = qualitySweep ? (GiQuality[])Enum.GetValues(typeof(GiQuality)) : new[] { gi.quality };
            foreach (var quality in qualities)
            {
                gi.quality = quality;
                if (qualitySweep)
                {
                    gi.useQualityPreset = true;
                    gi.protectProbeResolution = false;
                }
                Line($"GI settings: {DescribeQuality(gi)} intensity={gi.intensity} bounces={gi.bounces} " +
                     $"near={gi.nearTraceDistance} roughReflections={gi.roughReflections} screenProbes={gi.screenProbes} " +
                     $"cacheDebug={Shader.GetGlobalInt("_DynamicGIDebugCache")}");
                MeasureMotionResolution(camera, gi, feature, clouds, start, 960, 540, qualitySweep ? null : folder);
                MeasureMotionResolution(camera, gi, feature, clouds, start, 1920, 1080, qualitySweep ? null : folder);
            }
            File.WriteAllText(reportPath ?? (qualitySweep ? "Artifacts/GiMotion/qualities.txt" : useSavedPose ? "Artifacts/GiMotion/report.txt" : "Artifacts/GiMotion/interior.txt"), Report.ToString());
        }
        finally
        {
            camera.transform.SetPositionAndRotation(savedPose.position, savedPose.rotation);
            gi.indirectOnly = originalIndirect;
            gi.enabled = originalEnabled;
            gi.quality = originalQuality;
            gi.useQualityPreset = originalPreset;
            gi.protectProbeResolution = originalProtection;
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        Debug.Log((qualitySweep ? "GI_QUALITY_MOTION_OK " : "GI_MOTION_OK ") + Path.Combine(folder, "report.txt"));
    }

    private static void MeasureMotionResolution(Camera camera, DynamicGlobalIllumination gi, DynamicGIRendererFeature feature,
        Water.WorldCloudRendererFeature clouds, Pose start, int width, int height, string folder)
    {
        int spacing = gi.EffectiveSpacing(width, height);
        var savedTarget = camera.targetTexture;
        target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        geometry = Enumerable.Repeat(true, width * height).ToArray();
        geometryCount = geometry.Length;
        try
        {
            gi.indirectOnly = false;
            gi.enabled = false;
            var direct = MotionCheckpoints.Select(frame =>
            {
                SetMotionPose(camera, start, frame);
                var pixels = ReadMotionFrame(camera, width, height, true);
                if (width == 960 && folder != null)
                    SaveMotionImage(folder, $"route-{frame:000}", pixels, width, height);
                return pixels;
            }).ToArray();
            var surfaces = CaptureMotionGeometry(camera, clouds, start, width, height);
            gi.enabled = true;
            foreach (bool indirect in new[] { true, false })
            {
                feature.Create();
                gi.indirectOnly = indirect;
                SetMotionPose(camera, start, -1);
                for (int i = 0; i < 64; i++)
                    ReadMotionFrame(camera, width, height, false);
                var images = new Color[MotionCheckpoints.Length][];
                var elapsed = new double[180];
                int rebuilds = MotionRebuildCount(feature);
                int priorIncremental = MotionPassStat(feature, "VolumeIncrementalRebuilds");
                int previousRebuilds = rebuilds;
                var rebuildFrames = new System.Collections.Generic.List<string>();
                var watch = new Stopwatch();
                var precedingFrame = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
                try
                {
                    for (int frame = 0, checkpoint = 0; frame < elapsed.Length; frame++)
                    {
                        SetMotionPose(camera, start, frame);
                        bool capture = checkpoint < MotionCheckpoints.Length && frame == MotionCheckpoints[checkpoint];
                        (readback, precedingFrame) = (precedingFrame, readback);
                        watch.Restart();
                        ReadMotionFrame(camera, width, height, false);
                        elapsed[frame] = watch.Elapsed.TotalMilliseconds;
                        int currentRebuilds = MotionRebuildCount(feature);
                        bool rebuilt = currentRebuilds != previousRebuilds;
                        var pixels = capture || rebuilt ? readback.GetPixels() : null;
                        if (rebuilt)
                        {
                            double before = precedingFrame.GetPixels().Average(pixel => (double)Lum(pixel));
                            double after = pixels.Average(pixel => (double)Lum(pixel));
                            rebuildFrames.Add($"frame={frame}: {(after - before) / Math.Max(before, 1e-12):P3}");
                            previousRebuilds = currentRebuilds;
                        }
                        if (capture)
                            images[checkpoint++] = pixels;
                    }
                }
                finally
                {
                    Object.DestroyImmediate(precedingFrame);
                }
                int pathRebuilds = previousRebuilds - rebuilds;
                int incremental = MotionPassStat(feature, "VolumeIncrementalRebuilds") - priorIncremental;
                var afterStop = new float[RecoveryFrames][];
                for (int frame = 0; frame < afterStop.Length; frame++)
                    afterStop[frame] = ReadMotionFrame(camera, width, height, true).Select(Lum).ToArray();
                Array.Sort(elapsed);
                string label = indirect ? "GI-only" : "full";
                Line($"[{width}x{height} {label}] spacing={spacing}, rebuilds={pathRebuilds}, " +
                     $"P50={MotionPercentile(elapsed, .50):F2} ms P95={MotionPercentile(elapsed, .95):F2} ms " +
                     $"P99={MotionPercentile(elapsed, .99):F2} ms max={elapsed.Last():F2} ms");
                Line($"  incremental recenterings={incremental}, mean luminance change on rebuilds: {string.Join(", ", rebuildFrames)}");
                for (int i = 0; i < MotionCheckpoints.Length; i++)
                {
                    int frame = MotionCheckpoints[i];
                    var reference = CaptureMotionReference(camera, feature, start, frame, width, height);
                    var next = ReadMotionFrame(camera, width, height, true);
                    geometry = indirect ? surfaces[i] : Enumerable.Repeat(true, width * height).ToArray();
                    geometryCount = geometry.Count(value => value);
                    var edges = new MotionEdgeMask(direct[i], geometry, width, height);
                    var blockiness = edges.Blockiness(images[i], spacing);
                    float noise = RelativeRmse(next, reference);
                    Line($"  frame={frame} B={blockiness.combined:F3} Bx={blockiness.horizontal:F3} By={blockiness.vertical:F3} " +
                         $"E={RelativeRmse(images[i], reference):P3} E0={noise:P3} pixels={geometryCount}");
                    if (i == MotionCheckpoints.Length - 1)
                        ReportMotionRecovery(afterStop, reference, noise);
                    if (frame != 90 || folder == null)
                        continue;
                    string prefix = $"{width}x{height}-{label}-090";
                    if (indirect)
                    {
                        var pointUpsampled = MakeBlockinessControl(reference, width, height, spacing);
                        double controlB = edges.Blockiness(pointUpsampled, spacing).combined;
                        Line($"  positive control (50% point-upsampled static reference) B={controlB:F3}");
                    }
                    SaveMotionImage(folder, prefix + "-motion", images[i], width, height);
                    SaveMotionImage(folder, prefix + "-reference", reference, width, height);
                    var difference = reference.Select((pixel, index) =>
                        geometry[index] ? Mathf.Abs(Lum(pixel) - Lum(images[i][index])) * 4f : 0f)
                        .Select(value => new Color(value, value, value)).ToArray();
                    SaveMotionImage(folder, prefix + "-difference-x4", difference, width, height);
                }
            }
        }
        finally
        {
            camera.targetTexture = savedTarget;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            target = null;
            readback = null;
        }
    }

    private static Color[] CaptureMotionReference(Camera camera, DynamicGIRendererFeature feature, Pose start,
        int frame, int width, int height)
    {
        feature.Create();
        SetMotionPose(camera, start, frame);
        for (int f = 0; f < 63; f++)
            ReadMotionFrame(camera, width, height, false);
        return ReadMotionFrame(camera, width, height, true);
    }

    private static Color[] MakeBlockinessControl(Color[] image, int width, int height, int spacing)
    {
        var result = new Color[image.Length];
        for (int y = 0; y < height; y++)
        {
            int row = Math.Min(y / spacing * spacing + spacing / 2, height - 1) * width;
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                int coarse = row + Math.Min(x / spacing * spacing + spacing / 2, width - 1);
                result[i] = Color.Lerp(image[i], image[coarse], 0.5f);
            }
        }
        return result;
    }

    private static void ReportMotionRecovery(float[][] afterStop, Color[] reference, float noise)
    {
        var expected = reference.Select(Lum).ToArray();
        double energy = 0;
        for (int i = 0; i < expected.Length; i++)
            if (geometry[i])
                energy += expected[i] * expected[i];
        var errors = afterStop.Select(frame =>
        {
            double error = 0;
            for (int i = 0; i < frame.Length; i++)
            {
                if (!geometry[i])
                    continue;
                double delta = frame[i] - expected[i];
                error += delta * delta;
            }
            return Math.Sqrt(error / Math.Max(1e-12, energy));
        }).ToArray();
        int recoveryIndex = Array.FindLastIndex(errors, error => error > 1.2 * noise) + 1;
        string recovery = recoveryIndex == errors.Length ? $">{errors.Length}" : (recoveryIndex + 1).ToString();
        Line($"  sustained recovery <= 1.2 x E0: {recovery} frames; " +
             $"stopped-frame E: {string.Join(", ", errors.Select(error => error.ToString("P3")))}");
    }

    private static bool[][] CaptureMotionGeometry(Camera camera, Water.WorldCloudRendererFeature clouds, Pose start,
        int width, int height)
    {
        var clearFlags = camera.clearFlags;
        var background = camera.backgroundColor;
        bool cloudsActive = clouds.isActive;
        try
        {
            clouds.SetActive(false);
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(1f, 0f, 1f, 0f);
            return MotionCheckpoints.Select(frame =>
            {
                SetMotionPose(camera, start, frame);
                return ReadMotionFrame(camera, width, height, true)
                    .Select(pixel => pixel.a >= .01f && !(pixel.r > .99f && pixel.g < .01f && pixel.b > .99f)).ToArray();
            }).ToArray();
        }
        finally
        {
            camera.clearFlags = clearFlags;
            camera.backgroundColor = background;
            clouds.SetActive(cloudsActive);
        }
    }

    private static double MotionPercentile(double[] ordered, double fraction) =>
        ordered[Math.Max(0, (int)Math.Ceiling(ordered.Length * fraction) - 1)];

    private static ScriptableRendererFeature[] GetMotionRendererFeatures()
    {
        var pipeline = (UniversalRenderPipelineAsset)GraphicsSettings.currentRenderPipeline;
        var rendererData = (ScriptableRendererData[])typeof(UniversalRenderPipelineAsset)
            .GetField("m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pipeline);
        return rendererData.SelectMany(data => data.rendererFeatures).ToArray();
    }

    private static int MotionRebuildCount(DynamicGIRendererFeature feature) => MotionPassStat(feature, "VolumeRebuilds");

    private static int MotionPassStat(DynamicGIRendererFeature feature, string property)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pass = typeof(DynamicGIRendererFeature).GetField("pass", flags).GetValue(feature);
        return (int)pass.GetType().GetProperty(property, flags).GetValue(pass);
    }

    private static void SetMotionPose(Camera camera, Pose start, int frame)
    {
        float right = Mathf.Clamp(frame + 1, 0, 60) * (1.5f / 60f);
        float yaw = Mathf.Clamp(frame - 59, 0, 60) * (30f / 60f);
        float forward = Mathf.Clamp(frame - 119, 0, 60) * (1.5f / 60f);
        Quaternion rotation = Quaternion.AngleAxis(yaw, Vector3.up) * start.rotation;
        Vector3 position = start.position + start.rotation * Vector3.right * right + rotation * Vector3.forward * forward;
        camera.transform.SetPositionAndRotation(position, rotation);
    }

    private static Color[] ReadMotionFrame(Camera camera, int width, int height, bool capture)
    {
        camera.Render();
        var previous = RenderTexture.active;
        try
        {
            RenderTexture.active = target;
            readback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
        }
        finally
        {
            RenderTexture.active = previous;
        }
        return capture ? readback.GetPixels() : null;
    }

    private static void SaveMotionImage(string folder, string name, Color[] pixels, int width, int height)
    {
        var image = new Texture2D(width, height, TextureFormat.RGB24, false);
        try
        {
            image.SetPixels(pixels.Select(pixel => pixel.gamma).ToArray());
            image.Apply();
            File.WriteAllBytes(Path.Combine(folder, name + ".png"), image.EncodeToPNG());
        }
        finally
        {
            Object.DestroyImmediate(image);
        }
    }

    private sealed class MotionEdgeMask
    {
        private readonly int width, height;
        private readonly bool[] horizontal, vertical;

        internal MotionEdgeMask(Color[] direct, bool[] included, int width, int height)
        {
            this.width = width;
            this.height = height;
            horizontal = new bool[direct.Length];
            vertical = new bool[direct.Length];
            var gradients = new float[(width - 1) * height + (height - 1) * width];
            var luminance = direct.Select(Lum).ToArray();
            int count = 0;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                if (x + 1 < width && included[i] && included[i + 1])
                    gradients[count++] = Mathf.Abs(luminance[i + 1] - luminance[i]);
                if (y + 1 < height && included[i] && included[i + width])
                    gradients[count++] = Mathf.Abs(luminance[i + width] - luminance[i]);
            }
            if (count == 0)
                throw new InvalidOperationException("The motion checkpoint contains no geometry gradients.");
            Array.Sort(gradients, 0, count);
            float cutoff = gradients[Mathf.CeilToInt(count * .9f) - 1];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                horizontal[i] = x + 1 < width && included[i] && included[i + 1] &&
                    Mathf.Abs(luminance[i + 1] - luminance[i]) <= cutoff;
                vertical[i] = y + 1 < height && included[i] && included[i + width] &&
                    Mathf.Abs(luminance[i + width] - luminance[i]) <= cutoff;
            }
        }

        internal (double combined, double horizontal, double vertical) Blockiness(Color[] image, int spacing)
        {
            var luminance = image.Select(Lum).ToArray();
            var sums = new double[4];
            var counts = new int[4];
            void Add(int bucket, float gradient)
            {
                sums[bucket] += gradient;
                counts[bucket]++;
            }
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int i = y * width + x;
                if (horizontal[i])
                    Add((x + 1) % spacing == 0 ? 0 : 1, Mathf.Abs(luminance[i + 1] - luminance[i]));
                if (vertical[i])
                    Add((y + 1) % spacing == 0 ? 2 : 3, Mathf.Abs(luminance[i + width] - luminance[i]));
            }
            double Ratio(double boundary, int boundaries, double interior, int interiors) =>
                (boundary / Math.Max(1, boundaries)) / Math.Max(1e-12, interior / Math.Max(1, interiors));
            return (Ratio(sums[0] + sums[2], counts[0] + counts[2], sums[1] + sums[3], counts[1] + counts[3]),
                Ratio(sums[0], counts[0], sums[1], counts[1]), Ratio(sums[2], counts[2], sums[3], counts[3]));
        }
    }
}

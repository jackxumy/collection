using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Collection.Lighting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

// Batch entry: -executeMethod GiGapValidation.Run
// Measures the gaps between the classroom dynamic GI and a Lumen-style pipeline on the saved GIScene view.
internal static partial class GiGapValidation
{
    private const int Width = 960, Height = 540;
    private const string Folder = "Artifacts/GiGap";
    private const int Converged = 48;
    private static readonly StringBuilder Report = new StringBuilder();
    private static RenderTexture target;
    private static Texture2D readback;
    private static bool[] geometry;
    private static int geometryCount;
    private static float exposure = 1f;

    public static void Run()
    {
        Report.Clear();
        Directory.CreateDirectory(Folder);
        // Compile shader variants synchronously: otherwise a variant used for the first time is replaced by a
        // placeholder (or skipped) for a few frames, which made measurements depend on compile timing.
        UnityEditor.ShaderUtil.allowAsyncCompilation = false;
        foreach (var name in new[] { "Hidden/Collection/Dynamic Global Illumination", "Collection/LTC Area Lit", "Collection/Cluster Lit" })
        {
            var shader = Shader.Find(name);
            if (!shader)
                throw new Exception($"Shader '{name}' is missing.");
            foreach (var message in UnityEditor.ShaderUtil.GetShaderMessages(shader))
                Debug.Log($"GI_GAP_SHADER_MESSAGE {name}: {message.severity} {message.message} ({message.file}:{message.line}) {message.messageDetails}");
            if (UnityEditor.ShaderUtil.ShaderHasError(shader))
                throw new Exception($"Shader '{name}' has compile errors.");
        }
        var gatherCompute = Resources.Load<ComputeShader>("GiGather");
        if (!gatherCompute || !gatherCompute.HasKernel("Gather") || !gatherCompute.IsSupported(gatherCompute.FindKernel("Gather")))
            throw new Exception("GiGather compute kernel is unsupported.");
        foreach (string kernel in new[] { "GatherDirect", "GatherCandidates", "Resample" })
            if (!gatherCompute.HasKernel(kernel) || !gatherCompute.IsSupported(gatherCompute.FindKernel(kernel)))
                throw new Exception($"GiGather compute kernel '{kernel}' is unsupported.");
        foreach (var message in UnityEditor.ShaderUtil.GetComputeShaderMessages(gatherCompute))
        {
            Debug.Log($"GI_GAP_SHADER_MESSAGE GiGather: {message.severity} {message.message} ({message.file}:{message.line})");
            if (message.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
                throw new Exception("GiGather compute kernel has compile errors.");
        }
        var clusterCull = Resources.Load<ComputeShader>("ClusterCull");
        if (!clusterCull)
            throw new Exception("ClusterCull compute shader not found in Resources.");
        foreach (var kernel in new[] { "ResetArgs", "Cull", "HzbCopy", "HzbReduce" })
            if (!clusterCull.HasKernel(kernel) || !clusterCull.IsSupported(clusterCull.FindKernel(kernel)))
                throw new Exception($"ClusterCull kernel '{kernel}' failed to compile.");
        var volumeShader = Resources.Load<ComputeShader>("GiVolume");
        if (!volumeShader)
            throw new Exception("GiVolume compute shader not found in Resources.");
        bool computeError = false;
        // Force compilation of every kernel so errors are reported now rather than at first dispatch.
        foreach (var kernel in new[] { "Clear", "ClearRadiance", "Voxelize", "JumpFloodInit", "JumpFloodStep", "BuildDistance", "BuildSurfaces", "ReuseSurfaces", "PrepareInject", "Inject" })
            if (!volumeShader.HasKernel(kernel) || !volumeShader.IsSupported(volumeShader.FindKernel(kernel)))
            {
                Debug.LogError($"GI_GAP_SHADER_MESSAGE GiVolume kernel '{kernel}' failed to compile.");
                computeError = true;
            }
        foreach (var message in UnityEditor.ShaderUtil.GetComputeShaderMessages(volumeShader))
        {
            Debug.Log($"GI_GAP_SHADER_MESSAGE GiVolume: {message.severity} {message.message} ({message.file}:{message.line})");
            computeError |= message.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error;
        }
        var probeShader = Resources.Load<ComputeShader>("GiScreenProbes");
        if (!probeShader)
            throw new Exception("GiScreenProbes compute shader not found in Resources.");
        foreach (var kernel in new[] { "PlaceUniform", "PlaceAdaptive", "Trace", "Filter", "WorldMark", "WorldCompact", "WorldPrepare", "WorldTrace" })
            if (!probeShader.HasKernel(kernel) || !probeShader.IsSupported(probeShader.FindKernel(kernel)))
            {
                Debug.LogError($"GI_GAP_SHADER_MESSAGE GiScreenProbes kernel '{kernel}' failed to compile.");
                computeError = true;
            }
        foreach (var message in UnityEditor.ShaderUtil.GetComputeShaderMessages(probeShader))
        {
            Debug.Log($"GI_GAP_SHADER_MESSAGE GiScreenProbes: {message.severity} {message.message} ({message.file}:{message.line})");
            computeError |= message.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error;
        }
        if (computeError)
            throw new Exception("GI compute shaders have compile errors.");
        var scene = EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity", OpenSceneMode.Single);
        var camera = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Camera>())
            .First(candidate => candidate.CompareTag("MainCamera"));
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        if (!gi)
            throw new Exception("Main Camera has no DynamicGlobalIllumination.");
        var cameraData = camera.GetUniversalAdditionalCameraData();
        // Freeze the animated clouds: they move cloud shadows and sky light through the windows over a run of
        // several minutes, so measurements taken minutes apart (including the reference) would not be comparable.
        foreach (var environment in scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Water.SkyEnvironment>(true)))
        {
            var serialized = new UnityEditor.SerializedObject(environment);
            var speed = serialized.FindProperty("cloudSpeed");
            if (speed != null)
            {
                speed.floatValue = 0f;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                Line($"Clouds frozen on '{environment.name}' (cloudSpeed 0).");
            }
        }
        bool post = cameraData.renderPostProcessing;
        cameraData.renderPostProcessing = false;
        target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(Width, Height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        Line($"GIScene {Width}x{Height}, saved Main Camera, post-processing disabled, linear HDR readback.");
        Line($"Graphics: {SystemInfo.graphicsDeviceName} / {SystemInfo.graphicsDeviceType}");
        try
        {
            Measure(scene, camera, gi);
        }
        finally
        {
            camera.targetTexture = null;
            cameraData.renderPostProcessing = post;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            File.WriteAllText(Path.Combine(Folder, "report.txt"), Report.ToString());
        }
        Debug.Log("GI_GAP_VALIDATION_OK\n" + Report);
    }

    // Diagnostic entry: -executeMethod GiGapValidation.RunShadowCloseup. Finds where sunlight through the windows lands
    // on a wall and renders it at 1280x720 under shadow/GI variants. Output: Artifacts/GiShadow/*.png + report.txt.
    public static void RunShadowCloseup()
    {
        Report.Clear();
        const string folder = "Artifacts/GiShadow";
        const int w = 1280, h = 720;
        Directory.CreateDirectory(folder);
        UnityEditor.ShaderUtil.allowAsyncCompilation = false;
        var scene = EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity", OpenSceneMode.Single);
        var roots = scene.GetRootGameObjects();
        var camera = roots.SelectMany(root => root.GetComponentsInChildren<Camera>()).First(c => c.CompareTag("MainCamera"));
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        var sun = roots.SelectMany(root => root.GetComponentsInChildren<Light>()).Where(l => l.type == LightType.Directional && l.isActiveAndEnabled)
            .OrderByDescending(l => l.intensity).First();
        var asset = UniversalRenderPipeline.asset;
        Line($"Sun '{sun.name}': forward {sun.transform.forward}, shadows {sun.shadows}, light bias {sun.shadowBias}/{sun.shadowNormalBias}, " +
             $"resolution {sun.shadowResolution}; URP '{asset.name}': distance {asset.shadowDistance} m, cascades {asset.shadowCascadeCount}, " +
             $"map {asset.mainLightShadowmapResolution}, bias {asset.shadowDepthBias}/{asset.shadowNormalBias}, soft {asset.supportsSoftShadows}");

        // Temporary colliders for ray casts (the scene is never saved).
        var renderers = roots.SelectMany(root => root.GetComponentsInChildren<MeshRenderer>()).Where(r => r.enabled).ToArray();
        foreach (var r in renderers)
            if (r.TryGetComponent(out MeshFilter filter) && filter.sharedMesh && !r.GetComponent<Collider>())
                r.gameObject.AddComponent<MeshCollider>().sharedMesh = filter.sharedMesh;
        Physics.SyncTransforms();
        var windows = renderers.Where(r => r.sharedMaterials.Any(m => m && m.shader && m.shader.name == "Collection/Classroom Window Glass")).ToArray();
        Line($"Window glass renderers: {windows.Length}");
        Vector3 direction = sun.transform.forward;
        RaycastHit best = default;
        bool found = false;
        foreach (var window in windows)
        {
            var b = window.bounds;
            for (int i = 0; i < 9 && !found; i++)
            for (int j = 0; j < 9 && !found; j++)
            {
                var start = new Vector3(Mathf.Lerp(b.min.x, b.max.x, (i + 0.5f) / 9f), Mathf.Lerp(b.min.y, b.max.y, (j + 0.5f) / 9f),
                    Mathf.Lerp(b.min.z, b.max.z, (i + 0.5f) / 9f)) + direction * 0.05f;
                var hits = Physics.RaycastAll(start, direction, 30f).OrderBy(x => x.distance);
                foreach (var hit in hits)
                {
                    if (windows.Any(win => win.gameObject == hit.collider.gameObject))
                        continue;
                    if (Mathf.Abs(hit.normal.y) < 0.3f && hit.distance > 2f)
                    {
                        best = hit;
                        found = true;
                    }
                    break;
                }
            }
            if (found)
                break;
        }
        if (!found)
            throw new Exception("No sunlit wall point found behind the windows.");
        Line($"Sunlit wall point {best.point} normal {best.normal} on '{best.collider.name}' ({best.distance:F1} m from the window)");
        foreach (var collider in roots.SelectMany(root => root.GetComponentsInChildren<MeshCollider>()))
            Object.DestroyImmediate(collider);

        // Saved view zoomed 2.5x on its centre (the front wall with the sun streaks around the blackboard).
        camera.fieldOfView = 2f * Mathf.Atan(Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) / 2.5f) * Mathf.Rad2Deg;
        var cameraData = camera.GetUniversalAdditionalCameraData();
        cameraData.renderPostProcessing = false;
        var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        var tex = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = rt;
        float distance = asset.shadowDistance, depthBias = asset.shadowDepthBias, normalBias = asset.shadowNormalBias;
        var shadows = sun.shadows;
        void Shot(string name)
        {
            Color[] pixels = null;
            for (int f = 0; f < 40; f++)
            {
                camera.Render();
                if (f == 39)
                {
                    RenderTexture.active = rt;
                    tex.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    RenderTexture.active = null;
                    pixels = tex.GetPixels();
                }
            }
            float k = 0.8f / Mathf.Max(1e-4f, pixels.Select(Lum).OrderBy(v => v).ElementAt(pixels.Length * 95 / 100));
            var output = new Texture2D(w, h, TextureFormat.RGB24, false);
            output.SetPixels32(pixels.Select(c => (Color32)new Color(Mathf.LinearToGammaSpace(Mathf.Clamp01(c.r * k)),
                Mathf.LinearToGammaSpace(Mathf.Clamp01(c.g * k)), Mathf.LinearToGammaSpace(Mathf.Clamp01(c.b * k)))).ToArray());
            output.Apply();
            File.WriteAllBytes(Path.Combine(folder, name + ".png"), output.EncodeToPNG());
            Object.DestroyImmediate(output);
            Line($"wrote {name}.png");
        }
        try
        {
            Shot("1-default");
            gi.enabled = false;
            Shot("2-gi-off");
            gi.enabled = true;
            sun.shadows = LightShadows.Hard;
            Shot("3-hard-shadows");
            sun.shadows = shadows;
            asset.shadowNormalBias = 0f;
            asset.shadowDepthBias = 0.3f;
            Shot("4-low-bias");
            asset.shadowNormalBias = normalBias;
            asset.shadowDepthBias = depthBias;
            asset.shadowDistance = 30f;
            Shot("5-shadow-distance-30m");
        }
        finally
        {
            asset.shadowDistance = distance;
            asset.shadowDepthBias = depthBias;
            asset.shadowNormalBias = normalBias;
            sun.shadows = shadows;
            gi.enabled = true;
            camera.targetTexture = null;
            Object.DestroyImmediate(rt);
            Object.DestroyImmediate(tex);
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        Debug.Log("GI_SHADOW_OK " + Report);
    }

    // Fast entry: -executeMethod GiGapValidation.RunFlicker. Temporal flicker / firefly census on the saved view,
    // attributed by switching GI parts off. Report: Artifacts/GiFlicker/report.txt, marker GI_FLICKER_OK.
    public static void RunFlicker() => RunFlickerAtResolution(Width, Height, "Artifacts/GiFlicker");

    public static void RunFlicker1080() => RunFlickerAtResolution(1920, 1080, "Artifacts/GiFlicker1080");

    public static void RunFlickerAcceptance() => RunFlickerAtResolution(1920, 1080, "Artifacts/GiFlickerAcceptance", true);

    private static void RunFlickerAtResolution(int width, int height, string folder, bool acceptance = false)
    {
        Report.Clear();
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        geometry = Enumerable.Repeat(true, width * height).ToArray();
        geometryCount = geometry.Length;
        Line($"GIScene {width}x{height}, static saved view, clouds frozen; 48 frames to converge, then {(acceptance ? 120 : 32)} measured frames. {DescribeQuality(gi)}");
        Line("flicker = mean over pixels of temporal std / mean; unstable = pixels with std/mean > 10%; fireflies = pixels whose " +
             "brightest frame exceeds 2x their mean (and 0.02 absolute)");
        float reflections = gi.roughReflections;
        bool probes = gi.screenProbes;
        int savedStratification = Shader.GetGlobalInt("_GiDebugStratifiedGather");
        int savedCache = Shader.GetGlobalInt("_DynamicGIDebugCache");
        int savedTemporalFireflies = Shader.GetGlobalInt("_GiDebugTemporalFireflies");
        int savedJitter = Shader.GetGlobalInt("_GiDebugFreezeJitter");
        int savedUpsample = Shader.GetGlobalInt("_GiDebugSpecularUpsample");
        int savedFireflies = Shader.GetGlobalInt("_GiDebugRejectFireflies");
        try
        {
            double p95 = FlickerCensus("full image (default settings)", camera, folder, true,
                frames: acceptance ? 120 : 32, requireConstant: acceptance);
            if (acceptance)
            {
                if (!(p95 <= 0.00001))
                    throw new InvalidOperationException("The settled still view still flickers. See the P95 and heat map.");
                VerifySettledViewInvalidation(camera, width, height);
                Debug.Log($"GI_STATIC_STABILITY_OK p95={p95:P5}");
                return;
            }
            Shader.SetGlobalInt("_GiDebugTemporalFireflies", -1);
            FlickerCensus("full image, temporal spike rejection off", camera, folder, true, "-without-temporal");
            Shader.SetGlobalInt("_GiDebugTemporalFireflies", savedTemporalFireflies);
            Shader.SetGlobalInt("_GiDebugSpecularUpsample", 1);
            FlickerCensus("full image, material-aware reflection upsample", camera, folder, false);
            Shader.SetGlobalInt("_GiDebugSpecularUpsample", savedUpsample);
            Shader.SetGlobalInt("_GiDebugRejectFireflies", 1);
            FlickerCensus("full image, diffuse outlier rejection", camera, folder, false);
            Shader.SetGlobalInt("_GiDebugRejectFireflies", savedFireflies);
            Shader.SetGlobalInt("_DynamicGIDebugCache", savedCache | 16);
            FlickerCensus("full image, secondary cache normal validation", camera, folder, false);
            Shader.SetGlobalInt("_DynamicGIDebugCache", savedCache);
            Shader.SetGlobalInt("_GiDebugStratifiedGather", 1);
            FlickerCensus("full image, stratified diffuse directions", camera, folder, false);
            Shader.SetGlobalInt("_GiDebugStratifiedGather", savedStratification);
            Shader.SetGlobalInt("_GiDebugFreezeJitter", 1);
            FlickerCensus("full image, fixed sample offset", camera, folder, false);
            Shader.SetGlobalInt("_GiDebugFreezeJitter", savedJitter);
            gi.roughReflections = 0f;
            FlickerCensus("GI reflections off (diffuse GI only)", camera, folder, false);
            gi.roughReflections = reflections;
            gi.indirectOnly = true;
            FlickerCensus("GI only (indirect only)", camera, folder, false);
            gi.indirectOnly = false;
            gi.screenProbes = true;
            FlickerCensus("full image, screen probes", camera, folder, false);
            gi.screenProbes = probes;
            gi.enabled = false;
            FlickerCensus("GI off (direct lighting only)", camera, folder, false);
            gi.enabled = true;
        }
        finally
        {
            Shader.SetGlobalInt("_GiDebugStratifiedGather", savedStratification);
            Shader.SetGlobalInt("_DynamicGIDebugCache", savedCache);
            Shader.SetGlobalInt("_GiDebugTemporalFireflies", savedTemporalFireflies);
            Shader.SetGlobalInt("_GiDebugFreezeJitter", savedJitter);
            Shader.SetGlobalInt("_GiDebugSpecularUpsample", savedUpsample);
            Shader.SetGlobalInt("_GiDebugRejectFireflies", savedFireflies);
            gi.roughReflections = reflections;
            gi.screenProbes = probes;
            gi.indirectOnly = false;
            gi.enabled = true;
            camera.targetTexture = null;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        Debug.Log("GI_FLICKER_OK " + Report);
    }

    private static void VerifySettledViewInvalidation(Camera camera, int width, int height)
    {
        var feature = GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single();
        int before = MotionPassStat(feature, "GatherDispatches");
        if (before == 0) throw new InvalidOperationException("The acceptance scene needs the compute gather backend.");

        ReadMotionFrame(camera, width, height, false);
        if (MotionPassStat(feature, "GatherDispatches") != before)
            throw new InvalidOperationException("A settled view should reuse its resolved GI.");

        var lamp = new GameObject("GI stability test light").AddComponent<Light>();
        lamp.type = LightType.Point;
        lamp.range = 8f;
        lamp.transform.position = camera.transform.position;
        var position = camera.transform.position;
        try
        {
            ReadMotionFrame(camera, width, height, false);
            if (MotionPassStat(feature, "GatherDispatches") <= before)
                throw new InvalidOperationException("A lighting change did not resume GI.");
            int afterLight = MotionPassStat(feature, "GatherDispatches");
            for (int frame = 0; frame < Converged; frame++)
                ReadMotionFrame(camera, width, height, false);
            int settled = MotionPassStat(feature, "GatherDispatches");
            if (settled <= afterLight) throw new InvalidOperationException("Lighting update did not converge.");
            camera.transform.position += camera.transform.right * 0.05f;
            ReadMotionFrame(camera, width, height, false);
            if (MotionPassStat(feature, "GatherDispatches") <= settled)
                throw new InvalidOperationException("Camera movement did not resume GI.");
            Line("Settled reuse, lighting invalidation and camera invalidation passed.");
        }
        finally
        {
            camera.transform.position = position;
            Object.DestroyImmediate(lamp.gameObject);
        }
    }

    private static Camera PrepareStaticValidationCamera()
    {
        UnityEditor.ShaderUtil.allowAsyncCompilation = false;
        var scene = EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity", OpenSceneMode.Single);
        var camera = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Camera>())
            .First(candidate => candidate.CompareTag("MainCamera"));
        foreach (var environment in scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Water.SkyEnvironment>(true)))
        {
            var serialized = new UnityEditor.SerializedObject(environment);
            var speed = serialized.FindProperty("cloudSpeed");
            if (speed != null)
            {
                speed.floatValue = 0f;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }
        var cameraData = camera.GetUniversalAdditionalCameraData();
        cameraData.renderPostProcessing = false;
        return camera;
    }

    private static double FlickerCensus(string label, Camera camera, string folder, bool save, string suffix = "", int frames = 32, bool requireConstant = false)
    {
        // Every profile starts with the same clipmap, temporal history and random sequence.
        GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single().Create();
        int width = target.width, height = target.height;
        for (int frame = 0; frame < Converged; frame++)
            ReadMotionFrame(camera, width, height, false);
        int n = width * height;
        var sum = new double[n];
        var squares = new double[n];
        var peak = new float[n];
        var minimum = new float[n];
        Array.Fill(minimum, float.PositiveInfinity);
        Color[] last = null;
        var watch = Stopwatch.StartNew();
        for (int f = 0; f < frames; f++)
        {
            last = ReadMotionFrame(camera, width, height, true);
            for (int i = 0; i < n; i++)
            {
                float l = Lum(last[i]);
                sum[i] += l;
                squares[i] += (double)l * l;
                peak[i] = Mathf.Max(peak[i], l);
                minimum[i] = Mathf.Min(minimum[i], l);
            }
        }
        double ms = watch.Elapsed.TotalMilliseconds / frames;
        double flicker = 0, image = 0;
        int unstable = 0, fireflies = 0;
        var heat = new Color[n];
        var nonDark = new float[n];
        int nonDarkCount = 0, changed = 0;
        for (int i = 0; i < n; i++)
        {
            double mean = sum[i] / frames;
            if (double.IsNaN(mean) || double.IsInfinity(mean) || peak[i] - minimum[i] > 0.0001f)
                changed++;
            double std = Math.Sqrt(Math.Max(0.0, squares[i] / frames - mean * mean));
            double relative = std / Math.Max(mean, 1e-3);
            if (mean >= 0.02 && !double.IsNaN(relative) && !double.IsInfinity(relative))
                nonDark[nonDarkCount++] = (float)relative;
            flicker += std;
            image += mean;
            if (relative > 0.1)
                unstable++;
            bool firefly = peak[i] > 2.0 * mean && peak[i] > 0.02;
            if (firefly)
                fireflies++;
            float t = Mathf.Clamp01((float)relative / 0.2f);
            heat[i] = firefly ? Color.red : new Color(t, t, t);
        }
        Line($"[Flicker] {label}: flicker {flicker / Math.Max(1e-9, image):P2}, unstable {unstable} px ({unstable / (float)n:P2}), " +
             $"fireflies {fireflies} px ({fireflies / (float)n:P3}), {ms:F1} ms/frame");
        Array.Sort(nonDark, 0, nonDarkCount);
        double p95 = nonDarkCount == 0 ? double.NaN : nonDark[(int)Math.Ceiling(0.95 * nonDarkCount) - 1];
        Line($"[Flicker] {label}: non-dark P95 {p95:P3} ({nonDarkCount} pixels with mean luminance >= 0.02)");
        if (save)
        {
            exposure = 0.8f / Mathf.Max(1e-4f, Percentile(last, 0.95f));
            Write("flicker-heat" + suffix, heat, false, folder, width, height);
            Write("frame" + suffix, last.Select(c => new Color(c.r * exposure, c.g * exposure, c.b * exposure)).ToArray(), true, folder, width, height);
        }
        Line($"[Flicker] {label}: {changed} pixels varied by more than 0.0001 linear luminance.");
        if (requireConstant && changed != 0)
            throw new InvalidOperationException("Settled image still contains changing pixels. See the heat map.");
        return p95;
    }

    private static void Measure(Scene scene, Camera camera, DynamicGlobalIllumination gi)
    {
        SceneStatistics(scene, camera);
        float giIntensity = gi.intensity, roughReflections = gi.roughReflections;
        bool indirectOnly = gi.indirectOnly;
        Line($"GI settings: {DescribeQuality(gi)} intensity={gi.intensity} bounces={gi.bounces} " +
             $"maxProbe={gi.maximumProbeDimension} distance={gi.traceDistance} cacheUpdates={gi.surfaceUpdatesPerFrame} " +
             $"roughReflections={gi.roughReflections} screenTraces={gi.screenTraces} distanceField={gi.distanceFieldTracing} reservoirs={gi.reservoirSampling} toneMapped={gi.toneMappedHistory} reflectionFilter={gi.filterReflectionHitDistance} " +
             $"near={gi.nearTraceDistance} extent={gi.volumeExtent}");
        Line($"Environment: ambientMode={RenderSettings.ambientMode} ambientIntensity={RenderSettings.ambientIntensity} " +
             $"reflectionIntensity={RenderSettings.reflectionIntensity} defaultReflection={RenderSettings.defaultReflectionMode}");

        // Geometry mask: opaque surfaces against a solid sentinel clear.
        var clearFlags = camera.clearFlags;
        var background = camera.backgroundColor;
        gi.enabled = false;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(1f, 0f, 1f, 0f);
        var mask = Render(camera);
        camera.clearFlags = clearFlags;
        camera.backgroundColor = background;
        geometry = mask.Select(c => !(c.a < 0.01f || (c.r > 0.99f && c.g < 0.01f && c.b > 0.99f))).ToArray();
        geometryCount = geometry.Count(value => value);
        Line($"Geometry pixels: {geometryCount} of {mask.Length}");

        try
        {
            // 1. Baseline and GI contribution.
            var off = Converge(camera, 4);
            gi.enabled = true;
            var on = Converge(camera, Converged);
            const System.Reflection.BindingFlags giFlags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var tracingScene = typeof(DynamicGlobalIllumination).GetField("Scene", giFlags).GetValue(gi);
            Line($"[Emitters] mesh emission cards: {tracingScene.GetType().GetProperty("EmitterCount", giFlags).GetValue(tracingScene)}");
            exposure = 0.8f / Mathf.Max(1e-4f, Percentile(on, 0.95f));
            Save("01-gi-off", off);
            Save("02-gi-on", on);
            int gained = Count((i) => Lum(on[i]) > Lum(off[i]) + 0.01f);
            if (gained < 1000)
                throw new Exception($"Dynamic GI changed only {gained} pixels; renderer feature not active?");
            Line($"[GI] pixels brighter by >0.01 with GI: {gained}; mean geometry luminance off={Mean(off):F4} on={Mean(on):F4}");

            // 2. Temporal stability at a converged static view.
            float steadyNoise = TemporalNoise(camera, 6);
            Line($"[Temporal] steady static-view frame-to-frame |dL|/L = {steadyNoise:P2}");

            gi.indirectOnly = true;
            var indirect = Converge(camera, Converged);
            Save("03-gi-indirect-only", indirect, exposure);
            int holes = Count(i => Lum(indirect[i]) < 1e-4f && Lum(off[i]) > 1e-3f);
            SaveMask("04-gi-holes", i => Lum(indirect[i]) < 1e-4f && Lum(off[i]) > 1e-3f);
            Line($"[Receiver] lit geometry pixels with zero GI (receiver triangle not found / excluded mesh): {holes} " +
                 $"({holes / (float)geometryCount:P2})");

            // 3. Sky lighting counted twice? URP SH ambient (unoccluded) vs GI traced sky.
            var probe = RenderSettings.ambientProbe;
            float ambientIntensity = RenderSettings.ambientIntensity;
            gi.enabled = false;
            RenderSettings.ambientProbe = new SphericalHarmonicsL2();
            var offNoAmbient = Converge(camera, 4);
            RenderSettings.ambientProbe = probe;
            gi.enabled = true;
            RenderSettings.ambientIntensity = 0f;
            RenderSettings.ambientProbe = probe;
            var indirectNoSky = Converge(camera, Converged);
            RenderSettings.ambientIntensity = ambientIntensity;
            RenderSettings.ambientProbe = probe;
            var urpAmbient = Difference(off, offNoAmbient);
            var giSky = Difference(indirect, indirectNoSky);
            SaveDifference("05-urp-sh-ambient", urpAmbient);
            SaveDifference("06-gi-traced-sky", giSky);
            int overlap = Count(i => urpAmbient[i] > 0.002f && giSky[i] > 0.002f);
            Line($"[Sky] URP SH ambient contribution: mean={MeanOf(urpAmbient):F4} ({MeanOf(urpAmbient) / Mean(on):P1} of final)");
            Line($"[Sky] GI traced sky contribution:  mean={MeanOf(giSky):F4} ({MeanOf(giSky) / Mean(on):P1} of final)");
            Line($"[Sky] pixels receiving both (>0.002): {overlap} ({overlap / (float)geometryCount:P1} of geometry)");
            gi.indirectOnly = false;
            var onWithAmbient = Converge(camera, Converged);
            RenderSettings.ambientProbe = new SphericalHarmonicsL2();
            var onWithoutAmbient = Converge(camera, Converged);
            RenderSettings.ambientProbe = probe;
            var leak = Difference(onWithAmbient, onWithoutAmbient);
            Line($"[Sky] URP SH ambient still reaching the image with GI on: mean={MeanOf(leak):F4} ({MeanOf(leak) / Mean(on):P1} of final)");
            gi.indirectOnly = true;

            // 4. Specular counted twice? URP reflection probe vs GI rough reflections.
            float reflectionIntensity = RenderSettings.reflectionIntensity;
            gi.enabled = false;
            RenderSettings.reflectionIntensity = 0f;
            var offNoReflection = Converge(camera, 4);
            RenderSettings.reflectionIntensity = reflectionIntensity;
            gi.enabled = true;
            gi.roughReflections = 0f;
            var indirectNoRough = Converge(camera, Converged);
            gi.roughReflections = roughReflections;
            var urpReflection = Difference(off, offNoReflection);
            var giReflection = Difference(indirect, indirectNoRough);
            SaveDifference("07-urp-probe-reflection", urpReflection);
            SaveDifference("08-gi-rough-reflection", giReflection);
            int specularOverlap = Count(i => urpReflection[i] > 0.002f && giReflection[i] > 0.002f);
            Line($"[Specular] URP probe reflection: mean={MeanOf(urpReflection):F4}; GI rough reflection: mean={MeanOf(giReflection):F4}");
            Line($"[Specular] pixels receiving both (>0.002): {specularOverlap} ({specularOverlap / (float)geometryCount:P1} of geometry)");
            gi.indirectOnly = false;
            var onWithProbe = Converge(camera, Converged);
            RenderSettings.reflectionIntensity = 0f;
            var onWithoutProbe = Converge(camera, Converged);
            RenderSettings.reflectionIntensity = reflectionIntensity;
            var probeLeak = Difference(onWithProbe, onWithoutProbe);
            Line($"[Specular] URP reflection probe still reaching the image with GI on: mean={MeanOf(probeLeak):F4}");
            Save("09-gi-on-final", onWithProbe);

            // 5. Cost.
            gi.indirectOnly = indirectOnly;
            gi.enabled = false;
            double offMs = TimeFrames(camera, 12);
            gi.enabled = true;
            Converge(camera, 8);
            var recorder = Recorder.Get("Dynamic diffuse GI");
            recorder.enabled = true;
            double onMs = TimeFrames(camera, 12);
            Line($"[Cost] Render+readback per frame: GI off {offMs:F1} ms, GI on {onMs:F1} ms (delta {onMs - offMs:F1} ms, includes sync)");
            gi.distanceFieldTracing = false;
            Converge(camera, 8);
            double legacyMs = TimeFrames(camera, 12);
            gi.indirectOnly = true;
            var legacyIndirect = Converge(camera, Converged);
            Save("10-legacy-path-indirect-only", legacyIndirect, exposure);
            gi.distanceFieldTracing = true;
            var coneIndirect = Converge(camera, Converged);
            Save("11-cone-path-indirect-only", coneIndirect, exposure);
            gi.indirectOnly = indirectOnly;
            Line($"[Cost] distance-field hybrid {onMs:F1} ms vs legacy multi-bounce BVH {legacyMs:F1} ms per frame");
            Line($"[Energy] mean GI-only luminance: hybrid={Mean(coneIndirect):F4} legacy={Mean(legacyIndirect):F4}");
            var sceneField = typeof(DynamicGlobalIllumination).GetField("Scene", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var giScene = sceneField?.GetValue(gi);
            object Get(string property) => giScene?.GetType().GetProperty(property,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(giScene);
            Line($"[Scene] structure build (BLAS + atlas): {Get("BuildMilliseconds")} ms; instance/TLAS update: {Get("InstanceUpdateMilliseconds")} ms");
            Line($"[Scene] instances={Get("InstanceCount")} unique BLAS triangles={Get("UniqueTriangleCount")} instanced triangles={Get("TriangleCount")}");
            Line($"[Cost] Recorder 'Dynamic diffuse GI': cpu={recorder.elapsedNanoseconds / 1e6:F2} ms gpu={recorder.gpuElapsedNanoseconds / 1e6:F2} ms " +
                 $"blocks={recorder.sampleBlockCount} (0 means not reported in batch mode)");
            recorder.enabled = false;

            // 6. Lighting edit: history is discarded instead of re-converged.
            var lamp = scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<Light>())
                .FirstOrDefault(l => l.isActiveAndEnabled && l.type == LightType.Point && l.intensity > 0f);
            if (lamp)
            {
                float lampIntensity = lamp.intensity;
                lamp.intensity *= 1.02f;
                Render(camera);
                float burst = TemporalNoise(camera, 3);
                lamp.intensity = lampIntensity;
                Converge(camera, Converged);
                Line($"[Temporal] after +2% on '{lamp.name}': frame-to-frame |dL|/L = {burst:P2} vs steady {steadyNoise:P2} " +
                     $"({burst / Mathf.Max(1e-6f, steadyNoise):F1}x)");
            }

            MeasureDynamicTlas(scene, camera, gi);
            MeasureClusters(scene, camera);
            MeasureReference(gi, camera);
            MeasureEmissiveCards(gi, camera);
        }
        finally
        {
            gi.enabled = true;
            gi.intensity = giIntensity;
            gi.roughReflections = roughReflections;
            gi.indirectOnly = indirectOnly;
        }
    }

    public static void RunDynamicTlas()
    {
        Report.Clear();
        const string folder = "Artifacts/GiDynamicTlas";
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        var previousTarget = camera.targetTexture;
        target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(Width, Height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        try
        {
            Converge(camera, Converged);
            MeasureDynamicTlas(camera.gameObject.scene, camera, gi);
        }
        finally
        {
            camera.targetTexture = previousTarget;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        Debug.Log("GI_DYNAMIC_TLAS_OK " + Report);
    }

    private static void MeasureDynamicTlas(Scene scene, Camera camera, DynamicGlobalIllumination gi)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var giScene = typeof(DynamicGlobalIllumination).GetField("Scene", flags).GetValue(gi);
        object Get(string property) => giScene.GetType().GetProperty(property, flags).GetValue(giScene);
        // Compare TLAS refitting with a full TLAS rebuild while moving the same geometry.
        var mover = scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<MeshRenderer>())
            .Where(r => r.enabled && r.gameObject.activeInHierarchy && r.TryGetComponent(out MeshFilter f) &&
                        f.sharedMesh && f.sharedMesh.isReadable && r.bounds.size.magnitude > 0.2f)
            .OrderBy(r => r.bounds.size.magnitude).FirstOrDefault();
        if (mover)
        {
            var position = mover.transform.position;
            int savedTlasMode = Shader.GetGlobalInt("_GiDebugRebuildTlas");
            var frameTimes = new double[2, 5];
            var cpuTimes = new double[2, 5];
            var steadyTimes = new double[2, 5];
            try
            {
                for (int round = 0; round < frameTimes.GetLength(1); round++)
                {
                    for (int variant = 0; variant < frameTimes.GetLength(0); variant++)
                    {
                        int mode = (variant + round) & 1;
                        Shader.SetGlobalInt("_GiDebugRebuildTlas", mode);
                        steadyTimes[mode, round] = TimeFrames(camera, 6);
                        mover.transform.position = position + Vector3.right * 0.001f;
                        frameTimes[mode, round] = TimeFrames(camera, 1);
                        cpuTimes[mode, round] = Convert.ToDouble(Get("InstanceUpdateMilliseconds"));
                        if ((Get("LastInstanceUpdateRefit") is true) != (mode == 0))
                            throw new InvalidOperationException("The TLAS update mode did not match the requested comparison.");
                        mover.transform.position = position;
                        Converge(camera, 8);
                    }
                }
            }
            finally
            {
                mover.transform.position = position;
                Shader.SetGlobalInt("_GiDebugRebuildTlas", savedTlasMode);
            }
            double Median(double[,] values, int mode) =>
                Enumerable.Range(0, values.GetLength(1)).Select(round => values[mode, round]).OrderBy(value => value)
                    .ElementAt(values.GetLength(1) / 2);
            for (int mode = 0; mode < frameTimes.GetLength(0); mode++)
            {
                double first = Median(frameTimes, mode), steady = Median(steadyTimes, mode);
                Line($"[Dynamic] moving '{mover.name}' by 1 mm ({(mode == 0 ? "refit" : "rebuild")}): " +
                     $"median first frame {first:F2} ms, steady {steady:F2} ms ({first / steady:F2}x), " +
                     $"CPU instance/TLAS update {Median(cpuTimes, mode):F3} ms");
            }
        }
    }

    // Energy calibration against a brute-force path traced reference (diffuse only: reflections off in all modes).
    private static void MeasureEmissiveCards(DynamicGlobalIllumination gi, Camera camera)
    {
        // The classroom fixture materials use property-block glow, whereas their linked point and area
        // lights already supply transport. Exercise genuine material emission with a temporary surface.
        bool savedReference = gi.referenceMode, savedIndirect = gi.indirectOnly;
        float savedReflections = gi.roughReflections;
        int savedRays = gi.raysPerProbe, savedCards = Shader.GetGlobalInt("_GiDisableEmitterCards");
        var panel = GameObject.CreatePrimitive(PrimitiveType.Quad);
        var material = new Material(Shader.Find("Collection/LTC Area Lit"));
        panel.name = "Temporary emissive card validation";
        try
        {
            panel.transform.SetPositionAndRotation(camera.transform.position + camera.transform.forward * 2.5f +
                camera.transform.up * 0.6f, camera.transform.rotation);
            panel.transform.localScale = new Vector3(0.16f, 0.24f, 1f);
            material.SetColor("_BaseColor", Color.black);
            material.EnableKeyword("_EMISSION");
            material.SetColor("_EmissionColor", new Color(3f, 2f, 1f));
            panel.GetComponent<Renderer>().sharedMaterial = material;
            gi.indirectOnly = true;
            gi.roughReflections = 0f;
            gi.InvalidateGeometry();
            Shader.SetGlobalInt("_GiDisableEmitterCards", 1);
            var voxelEmitter = Converge(camera, 96);
            Shader.SetGlobalInt("_GiDisableEmitterCards", 0);
            GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single().Create();
            var cardEmitter = Converge(camera, 96);
            gi.referenceMode = true;
            gi.raysPerProbe = 8;
            var reference = Converge(camera, 480);
            Report2("emissive surface using voxel radiance", voxelEmitter, reference);
            Report2("emissive surface using mesh-area cards", cardEmitter, reference);
        }
        finally
        {
            Shader.SetGlobalInt("_GiDisableEmitterCards", savedCards);
            gi.referenceMode = savedReference;
            gi.indirectOnly = savedIndirect;
            gi.roughReflections = savedReflections;
            gi.raysPerProbe = savedRays;
            Object.DestroyImmediate(panel);
            Object.DestroyImmediate(material);
            gi.InvalidateGeometry();
        }
    }

    private static void MeasureReference(DynamicGlobalIllumination gi, Camera camera)
    {
        float reflections = gi.roughReflections;
        int rays = gi.raysPerProbe;
        bool distanceField = gi.distanceFieldTracing;
        int savedStratification = Shader.GetGlobalInt("_GiDebugStratifiedGather");
        int savedClamp = Shader.GetGlobalInt("_GiDebugHistoryClamp");
        int savedTemporalFireflies = Shader.GetGlobalInt("_GiDebugTemporalFireflies");
        int savedCache = Shader.GetGlobalInt("_DynamicGIDebugCache");
        float savedNear = gi.nearTraceDistance;
        bool savedIndirect = gi.indirectOnly;
        bool savedReference = gi.referenceMode;
        bool savedReservoir = gi.reservoirSampling;
        int savedReflectionFilter = Shader.GetGlobalInt("_GiDebugReflectionFilter");
        int savedUpsample = Shader.GetGlobalInt("_GiDebugSpecularUpsample");
        int savedFireflies = Shader.GetGlobalInt("_GiDebugRejectFireflies");
        float savedReflectionOnly = Shader.GetGlobalFloat("_GiReflectionOnly");
        int savedReuse = Shader.GetGlobalInt("_GiDisableReservoirReuse");
        try
        {
            gi.indirectOnly = true;
            gi.roughReflections = 0f;
            var hybrid = Converge(camera, Converged);
            Shader.SetGlobalInt("_GiDebugStratifiedGather", 1);
            var stratifiedHybrid = Converge(camera, Converged);
            Shader.SetGlobalInt("_GiDebugStratifiedGather", savedStratification);
            Shader.SetGlobalInt("_GiDebugTemporalFireflies", -1);
            var hybridWithoutTemporalRejection = Converge(camera, Converged);
            Shader.SetGlobalInt("_GiDebugTemporalFireflies", savedTemporalFireflies);
            Shader.SetGlobalInt("_GiDebugRejectFireflies", 1);
            var diffuseWithoutOutliers = Converge(camera, Converged);
            Shader.SetGlobalInt("_GiDebugRejectFireflies", savedFireflies);
            Shader.SetGlobalInt("_GiDebugHistoryClamp", 3);
            var linearClamp = Converge(camera, Converged);
            float linearClampNoise = TemporalNoise(camera, 6);
            Shader.SetGlobalInt("_GiDebugHistoryClamp", 1);
            var noClamp = Converge(camera, Converged);
            float noClampNoise = TemporalNoise(camera, 6);
            Shader.SetGlobalInt("_GiDebugHistoryClamp", 2);
            var mappedClamp = Converge(camera, Converged);
            float mappedClampNoise = TemporalNoise(camera, 6);
            Shader.SetGlobalInt("_GiDebugHistoryClamp", savedClamp);
            gi.distanceFieldTracing = false;
            var legacy = Converge(camera, Converged);
            gi.distanceFieldTracing = distanceField;
            gi.referenceMode = true;
            gi.raysPerProbe = 8;
            var watch = Stopwatch.StartNew();
            var reference = Converge(camera, 320);
            double seconds = watch.Elapsed.TotalSeconds;
            var half = Converge(camera, 160); // continues the same accumulation: 480 frames
            Save("20-reference-indirect", half, exposure);
            Save("21-hybrid-indirect", hybrid, exposure);
            float noise = RelativeRmse(reference, half);
            Line($"[Reference] 8-bounce BVH path tracing, 8 rays x 480 frames ({seconds:F0} s for 320 frames); " +
                 $"residual noise between 320 and 480 frames: {noise:P2}");
            reference = half;
            Report2("hybrid", hybrid, reference);
            Report2("hybrid with stratified diffuse directions", stratifiedHybrid, reference);
            Report2("hybrid without temporal spike rejection", hybridWithoutTemporalRejection, reference);
            Report2("hybrid with diffuse outlier rejection", diffuseWithoutOutliers, reference);
            Report2($"hybrid with linear history clamp (temporal {linearClampNoise:P2})", linearClamp, reference);
            Report2($"hybrid without history clamp (temporal {noClampNoise:P2})", noClamp, reference);
            Report2($"hybrid with tone-mapped history clamp (temporal {mappedClampNoise:P2})", mappedClamp, reference);
            Report2("legacy 3-bounce", legacy, reference);
            gi.referenceMode = false;
            gi.raysPerProbe = rays;
            gi.reservoirSampling = true;
            Shader.SetGlobalInt("_GiDisableReservoirReuse", 1);
            Report2("reservoir single sample without reuse", Converge(camera, Converged), reference);
            Shader.SetGlobalInt("_GiDisableReservoirReuse", 0);
            Report2("reservoir temporal and spatial reuse", Converge(camera, Converged), reference);
            gi.reservoirSampling = savedReservoir;
            Shader.SetGlobalInt("_GiDisableReservoirReuse", savedReuse);
            gi.referenceMode = false;
            gi.raysPerProbe = rays;
            MeasureScreenProbes(gi, camera, reference, reflections);
            gi.referenceMode = true;
            gi.raysPerProbe = 8;

            // Glossy reflections included (full GI-only image through the material BRDF).
            gi.referenceMode = false;
            gi.raysPerProbe = rays;
            gi.roughReflections = 1f;
            var hybridSpecular = Converge(camera, Converged);
            Shader.SetGlobalInt("_GiDebugSpecularUpsample", 1);
            var materialAwareSpecular = Converge(camera, Converged);
            Shader.SetGlobalInt("_GiDebugSpecularUpsample", savedUpsample);
            Shader.SetGlobalInt("_GiDebugReflectionFilter", 1);
            var filteredSpecular = Converge(camera, Converged);
            Shader.SetGlobalInt("_GiDebugReflectionFilter", savedReflectionFilter);
            gi.referenceMode = true;
            gi.raysPerProbe = 8;
            var referenceSpecular = Converge(camera, 480);
            gi.referenceMode = false;
            gi.raysPerProbe = rays;
            Save("23-reference-with-reflections", referenceSpecular, exposure);
            Report2("hybrid with reflections", hybridSpecular, referenceSpecular);
            Report2("hybrid with material-aware reflection upsample", materialAwareSpecular, referenceSpecular);
            Report2("hybrid with hit-distance reflection filter", filteredSpecular, referenceSpecular);
            var specularOnly = Difference(referenceSpecular, reference);
            var hybridSpecularOnly = Difference(hybridSpecular, hybrid);
            double ReflectionDelta(Color[] withReflections, Color[] withoutReflections) =>
                withReflections.Select((pixel, i) => geometry[i] ? (double)(Lum(pixel) - Lum(withoutReflections[i])) : 0).Sum() /
                Math.Max(1, geometryCount);
            Line($"[Reference] reflection energy (positive changes): reference={MeanOf(specularOnly):F6} " +
                 $"hybrid={MeanOf(hybridSpecularOnly):F6} filtered={MeanOf(Difference(filteredSpecular, hybrid)):F6}");
            Line($"[Reference] reflection energy (signed changes): reference={ReflectionDelta(referenceSpecular, reference):F6} " +
                 $"hybrid={ReflectionDelta(hybridSpecular, hybrid):F6} filtered={ReflectionDelta(filteredSpecular, hybrid):F6}");
            WriteRatio("24-hybrid-over-reference-reflections", hybridSpecular, referenceSpecular);

            // Measure the specular BRDF term directly. Subtracting two separate stochastic images mixes
            // diffuse convergence error into a much smaller specular signal.
            Shader.SetGlobalFloat("_GiReflectionOnly", 1f);
            gi.referenceMode = true;
            gi.raysPerProbe = 8;
            var referenceReflectionOnly = Converge(camera, 480);
            gi.referenceMode = false;
            gi.raysPerProbe = rays;
            var hybridReflectionOnly = Converge(camera, 96);
            Shader.SetGlobalInt("_GiDebugReflectionFilter", 1);
            var filteredReflectionOnly = Converge(camera, 96);
            Shader.SetGlobalInt("_GiDebugReflectionFilter", savedReflectionFilter);
            Shader.SetGlobalFloat("_GiReflectionOnly", savedReflectionOnly);
            Line($"[Reflection only] energy: reference={Mean(referenceReflectionOnly):F6} " +
                 $"hybrid={Mean(hybridReflectionOnly):F6} filtered={Mean(filteredReflectionOnly):F6}");
            Report2("reflection-only hybrid", hybridReflectionOnly, referenceReflectionOnly);
            Report2("reflection-only hit-distance filter", filteredReflectionOnly, referenceReflectionOnly);
            float nearDefault = gi.nearTraceDistance;
            gi.nearTraceDistance = 45f;
            Report2("BVH-only rays with reflections", Converge(camera, Converged), referenceSpecular);
            gi.nearTraceDistance = nearDefault;
            gi.distanceFieldTracing = false;
            Report2("legacy path with reflections", Converge(camera, Converged), referenceSpecular);
            gi.distanceFieldTracing = distanceField;
            gi.roughReflections = 0f;
            gi.referenceMode = false;
            gi.raysPerProbe = rays;
            float near = gi.nearTraceDistance;
            foreach (var (label, nearDistance, flags) in new[] {
                ("BVH-only rays, screen+volume cache", 45f, 0), ("BVH-only rays, no cache", 45f, 3),
                ("BVH-only rays, screen cache only", 45f, 2), ("BVH-only rays, volume cache only", 45f, 1),
                ("default cones, no cache", near, 3),
                ("default cones, cached near-hit shading", near, 4),
                ("default cones, secondary cache normal validation", near, 16) })
            {
                gi.nearTraceDistance = nearDistance;
                Shader.SetGlobalInt("_DynamicGIDebugCache", flags);
                Report2(label, Converge(camera, Converged), reference);
            }
            Shader.SetGlobalInt("_DynamicGIDebugCache", 0);
            // Near-field sweep: exact BVH range versus accuracy and cost.
            gi.indirectOnly = false;
            gi.roughReflections = reflections;
            foreach (var nearDistance in new[] { 1.2f, 2f, 3f })
            {
                gi.nearTraceDistance = nearDistance;
                Converge(camera, 8);
                double ms = TimeFrames(camera, 12);
                gi.indirectOnly = true;
                gi.roughReflections = 0f;
                Report2($"near {nearDistance:F1} m ({ms:F1} ms/frame)", Converge(camera, Converged), reference);
                gi.indirectOnly = false;
                gi.roughReflections = reflections;
            }
            gi.indirectOnly = true;
            gi.roughReflections = 0f;
            gi.nearTraceDistance = near;
            WriteRatio("22-hybrid-over-reference", hybrid, reference);
        }
        finally
        {
            Shader.SetGlobalInt("_GiDebugStratifiedGather", savedStratification);
            Shader.SetGlobalInt("_GiDebugHistoryClamp", savedClamp);
            Shader.SetGlobalInt("_GiDebugTemporalFireflies", savedTemporalFireflies);
            Shader.SetGlobalInt("_GiDisableReservoirReuse", savedReuse);
            Shader.SetGlobalInt("_GiDebugReflectionFilter", savedReflectionFilter);
            Shader.SetGlobalFloat("_GiReflectionOnly", savedReflectionOnly);
            gi.reservoirSampling = savedReservoir;
            Shader.SetGlobalInt("_GiDebugRejectFireflies", savedFireflies);
            Shader.SetGlobalInt("_GiDebugSpecularUpsample", savedUpsample);
            Shader.SetGlobalInt("_DynamicGIDebugCache", savedCache);
            gi.nearTraceDistance = savedNear;
            gi.referenceMode = savedReference;
            gi.raysPerProbe = rays;
            gi.roughReflections = reflections;
            gi.distanceFieldTracing = distanceField;
            gi.indirectOnly = savedIndirect;
        }
    }

    // Lumen screen probe gather versus the per-pixel ray gather, and each of its parts switched off.
    // Expects diffuse-only indirect state (indirectOnly, no reflections) and the reference of that state.
    private static void MeasureScreenProbes(DynamicGlobalIllumination gi, Camera camera, Color[] reference, float reflections)
    {
        bool probes = gi.screenProbes, importance = gi.importanceSampling, filter = gi.probeSpatialFilter, adaptive = gi.adaptiveProbes;
        bool world = gi.worldProbes;
        int spacing = gi.screenProbeSpacing;
        int savedWorldDebug = Shader.GetGlobalInt("_GiWorldDebug");
        try
        {
            void Variant(string label, Action apply)
            {
                gi.screenProbes = true;
                gi.worldProbes = world;
                gi.importanceSampling = importance;
                gi.probeSpatialFilter = filter;
                gi.adaptiveProbes = adaptive;
                gi.screenProbeSpacing = spacing;
                apply();
                // Cost with the full image (direct + reflections), accuracy on diffuse GI only.
                gi.indirectOnly = false;
                gi.roughReflections = reflections;
                Converge(camera, 8);
                double ms = TimeFrames(camera, 12);
                gi.indirectOnly = true;
                gi.roughReflections = 0f;
                var image = Converge(camera, Converged);
                float noise = TemporalNoise(camera, 4);
                Report2($"{label} ({ms:F1} ms/frame, temporal {noise:P2})", image, reference);
                if (label == "screen probes")
                {
                    Save("25-screen-probe-indirect", image, exposure);
                    WriteRatio("26-screen-probes-over-reference", image, reference);
                }
            }
            Variant("per-pixel rays (screen probes off)", () => gi.screenProbes = false);
            Variant("screen probes", () => { });
            var type = typeof(DynamicGlobalIllumination).Assembly.GetType("Collection.Lighting.GiScreenProbes");
            var last = type?.GetProperty("Last", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)?.GetValue(null);
            if (last != null)
            {
                object Call(string name) => type.GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(last, null)
                    ?? type.GetProperty(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(last);
                Line($"[Probes] spacing {gi.screenProbeSpacing}px: uniform={Call("UniformCount")} adaptive={Call("ReadAdaptiveCount")} of {Call("Capacity")}, 64 rays each; " +
                     $"world probes traced per frame={Call("ReadWorldTraceCount")} ({gi.worldProbeResolution}^3 x {gi.worldProbeLevels} levels, {gi.worldProbeSpacing} m)");
            }
            if (last != null && world)
            {
                var windows = camera.gameObject.scene.GetRootGameObjects()
                    .SelectMany(root => root.GetComponentsInChildren<Renderer>())
                    .Where(renderer => renderer.sharedMaterials.Any(material => material &&
                        material.shader.name == "Collection/Classroom Window Glass"))
                    .Take(8).Select(renderer => renderer.bounds).ToArray();
                var minimum = new Vector4[8];
                var maximum = new Vector4[8];
                for (int i = 0; i < windows.Length; i++)
                {
                    minimum[i] = windows[i].min - Vector3.one * 0.01f;
                    maximum[i] = windows[i].max + Vector3.one * 0.01f;
                }
                Shader.SetGlobalVectorArray("_GiWindowMin", minimum);
                Shader.SetGlobalVectorArray("_GiWindowMax", maximum);
                Shader.SetGlobalInt("_GiWindowCount", windows.Length);
                try
                {
                    foreach (int mode in new[] { 2, 3 })
                    {
                        Shader.SetGlobalInt("_GiWorldDebug", mode);
                        Converge(camera, Converged);
                        var data = (uint[])type.GetMethod("ReadRayComparison",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(last, null);
                        string range = mode == 2 ? "short exact range" : "matched exact range";
                        for (int bin = 0; bin < 6; bin++)
                        {
                            int index = bin * 4;
                            uint count = data[index];
                            if (count == 0)
                                continue;
                            double probeMean = data[index + 1] / (256.0 * count);
                            double pixelMean = data[index + 2] / (256.0 * count);
                            Line($"[Probe rays] {range}, {new[] { "up", "horizontal", "down" }[bin / 2]}, " +
                                 $"{(bin % 2 == 1 ? "towards window" : "away from windows")}: n={count}, " +
                                 $"probe={probeMean:F5} per-pixel={pixelMean:F5} difference={probeMean - pixelMean:+0.00000;-0.00000}, " +
                                 $"probe hit / pixel miss={data[index + 3] / (double)count:P2}");
                        }
                    }
                }
                finally
                {
                    Shader.SetGlobalInt("_GiWindowCount", 0);
                    Shader.SetGlobalInt("_GiWorldDebug", savedWorldDebug);
                }
            }
            Variant("screen probes, no world probes", () => gi.worldProbes = false);
            Shader.SetGlobalInt("_GiWorldDebug", 1);
            Variant("screen probes, short exact range + per-ray far field (world lookup off)", () => { });
            Shader.SetGlobalInt("_GiWorldDebug", 0);
            Variant("screen probes, uniform sampling", () => gi.importanceSampling = false);
            Variant("screen probes, no spatial filter", () => gi.probeSpatialFilter = false);
            Variant("screen probes, no adaptive probes", () => gi.adaptiveProbes = false);
            Variant("screen probes, 8 px spacing", () => gi.screenProbeSpacing = 8);
            // Same as the first variant: any difference is state left behind by the probe variants.
            Variant("per-pixel rays again (state check)", () => gi.screenProbes = false);
        }
        finally
        {
            Shader.SetGlobalInt("_GiWorldDebug", savedWorldDebug);
            gi.screenProbes = probes;
            gi.worldProbes = world;
            gi.importanceSampling = importance;
            gi.probeSpatialFilter = filter;
            gi.adaptiveProbes = adaptive;
            gi.screenProbeSpacing = spacing;
            gi.roughReflections = 0f;
            gi.indirectOnly = true;
        }
    }

    private static float RelativeRmse(Color[] a, Color[] b)
    {
        double error = 0, energy = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (!geometry[i])
                continue;
            double d = Lum(a[i]) - Lum(b[i]);
            error += d * d;
            energy += Lum(b[i]) * Lum(b[i]);
        }
        return (float)Math.Sqrt(error / Math.Max(1e-12, energy));
    }

    private static void Report2(string name, Color[] image, Color[] reference)
    {
        // Ignore emissive/sky pixels that GI does not change (identical in both).
        float bias = Mean(image) / Mathf.Max(1e-6f, Mean(reference)) - 1f;
        const int tiles = 4;
        float worst = 0f;
        for (int ty = 0; ty < tiles; ty++)
        for (int tx = 0; tx < tiles; tx++)
        {
            double a = 0, b = 0;
            for (int y = ty * Height / tiles; y < (ty + 1) * Height / tiles; y++)
            for (int x = tx * Width / tiles; x < (tx + 1) * Width / tiles; x++)
            {
                a += Lum(image[y * Width + x]);
                b += Lum(reference[y * Width + x]);
            }
            if (b > 1e-3)
                worst = Mathf.Max(worst, Mathf.Abs((float)(a / b) - 1f));
        }
        Line($"[Reference] {name}: mean bias {bias:+0.0%;-0.0%}, relative RMSE {RelativeRmse(image, reference):P1}, worst 1/16-screen tile bias {worst:P1}");
    }

    private static void WriteRatio(string name, Color[] image, Color[] reference)
    {
        var pixels = new Color[image.Length];
        for (int i = 0; i < pixels.Length; i++)
        {
            float r = Lum(reference[i]) > 1e-3f ? Lum(image[i]) / Lum(reference[i]) : 1f;
            float t = Mathf.Clamp(Mathf.Log(r, 2f), -1f, 1f); // blue = half, white = equal, red = double
            pixels[i] = t > 0 ? Color.Lerp(Color.white, Color.red, t) : Color.Lerp(Color.white, Color.blue, -t);
        }
        Write(name, pixels, false);
    }

    // Stage 4: GPU-driven clusters versus the regular renderers, same GI state.
    private static void MeasureClusters(Scene scene, Camera camera)
    {
        var model = scene.GetRootGameObjects().OrderByDescending(r => r.GetComponentsInChildren<MeshRenderer>().Length).First();
        var classic = Converge(camera, Converged);
        double classicMs = TimeFrames(camera, 12);
        var host = new GameObject("Cluster validation");
        var clusters = host.AddComponent<ClusterRenderer>();
        try
        {
            clusters.enabled = false;
            clusters.root = model.transform;
            clusters.runInEditMode = true;
            clusters.enabled = true;
            if (clusters.ClusterCount == 0)
                throw new Exception("ClusterRenderer built no clusters.");
            var clustered = Converge(camera, Converged);
            Save("12-cluster-path", clustered);
            double clusteredMs = TimeFrames(camera, 12);
            int occluded = clusters.ReadVisibleClusters();
            clusters.occlusionCulling = false;
            Converge(camera, 2);
            int frustumAndCone = clusters.ReadVisibleClusters();
            clusters.coneCulling = false;
            Converge(camera, 2);
            int frustumOnly = clusters.ReadVisibleClusters();
            clusters.coneCulling = true;
            clusters.occlusionCulling = true;
            double diff = 0;
            int different = 0;
            for (int i = 0; i < classic.Length; i++)
            {
                float d = Mathf.Abs(Lum(classic[i]) - Lum(clustered[i]));
                diff += d;
                if (d > 0.02f)
                    different++;
            }
            SaveMask("13-cluster-vs-classic", i => Mathf.Abs(Lum(classic[i]) - Lum(clustered[i])) > 0.02f);
            Line($"[Clusters] renderers converted={clusters.ConvertedRenderers} clusters={clusters.ClusterCount} " +
                 $"instance clusters={clusters.ItemCount} material draws={clusters.BucketCount}");
            Line($"[Clusters] visible after culling: frustum={frustumOnly} +cone={frustumAndCone} +HZB occlusion={occluded} of {clusters.ItemCount}");
            Line($"[Clusters] image vs classic renderers: mean |dL|={diff / classic.Length:F5}, pixels >0.02: {different} ({different / (float)classic.Length:P2})");
            Line($"[Clusters] frame: cluster path {clusteredMs:F1} ms vs classic {classicMs:F1} ms (includes GI and readback)");
            double signed = 0;
            for (int i = 0; i < classic.Length; i++)
                signed += Lum(clustered[i]) - Lum(classic[i]);
            Line($"[Clusters] signed mean (cluster - classic) with GI: {signed / classic.Length:F5}");
            var gi = camera.GetComponent<DynamicGlobalIllumination>();
            gi.enabled = false;
            var clusteredNoGi = Converge(camera, 4);
            clusters.enabled = false;
            var classicNoGi = Converge(camera, 4);
            clusters.enabled = true;
            gi.enabled = true;
            double noGiDiff = 0, noGiSigned = 0;
            for (int i = 0; i < classic.Length; i++)
            {
                float d = Lum(clusteredNoGi[i]) - Lum(classicNoGi[i]);
                noGiDiff += Mathf.Abs(d);
                noGiSigned += d;
            }
            Line($"[Clusters] without GI: mean |dL|={noGiDiff / classic.Length:F5} signed={noGiSigned / classic.Length:F5}");
            gi.indirectOnly = true;
            var clusteredIndirect = Converge(camera, Converged);
            clusters.enabled = false;
            var classicIndirect = Converge(camera, Converged);
            clusters.enabled = true;
            gi.indirectOnly = false;
            Save("15-cluster-indirect-only", clusteredIndirect, exposure);
            Save("16-classic-indirect-only", classicIndirect, exposure);
            Line($"[Clusters] GI-only mean: cluster={Mean(clusteredIndirect):F4} classic={Mean(classicIndirect):F4}");
            Converge(camera, 2);
            Line($"[Clusters] buffers (classic): {Coverage()}");
            clusters.enabled = true;
            Converge(camera, 2);
            Line($"[Clusters] buffers (cluster): {Coverage()}");
            SaveMask("14-cluster-vs-classic-no-gi", i => Mathf.Abs(Lum(clusteredNoGi[i]) - Lum(classicNoGi[i])) > 0.02f);
        }
        finally
        {
            Object.DestroyImmediate(host);
        }
        int restored = scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<MeshRenderer>())
            .Count(r => r.shadowCastingMode == ShadowCastingMode.ShadowsOnly);
        Line($"[Clusters] shadow-only renderers after disable: {restored}");
    }

    // Fraction of non-zero texels in the global depth / normals / GI textures after the last render.
    private static string Coverage()
    {
        var result = new StringBuilder();
        foreach (var name in new[] { "_CameraDepthTexture", "_CameraNormalsTexture", "_DynamicGIDiffuseFull" })
        {
            var texture = Shader.GetGlobalTexture(name);
            if (!texture)
            {
                result.Append($"{name}=missing ");
                continue;
            }
            var copy = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            Graphics.Blit(texture, copy);
            var read = new Texture2D(copy.width, copy.height, TextureFormat.RGBAFloat, false, true);
            var previous = RenderTexture.active;
            RenderTexture.active = copy;
            read.ReadPixels(new Rect(0, 0, copy.width, copy.height), 0, 0, false);
            RenderTexture.active = previous;
            var pixels = read.GetPixels();
            int nonZero = pixels.Count(c => Mathf.Abs(c.r) + Mathf.Abs(c.g) + Mathf.Abs(c.b) > 1e-6f);
            result.Append($"{name}={texture.width}x{texture.height}:{nonZero / (float)pixels.Length:P1} ");
            Object.DestroyImmediate(read);
            RenderTexture.ReleaseTemporary(copy);
        }
        return result.ToString();
    }

    private static void SceneStatistics(Scene scene, Camera camera)
    {
        int triangles = 0, cacheable = 0, unreadable = 0;
        double area = 0, cacheArea = 0;
        var vertices = new List<Vector3>();
        var indices = new List<int>();
        var roots = scene.GetRootGameObjects();
        foreach (var filter in roots.SelectMany(r => r.GetComponentsInChildren<MeshFilter>()))
        {
            var mesh = filter.sharedMesh;
            if (!mesh || !filter.TryGetComponent(out MeshRenderer renderer) || !renderer.enabled ||
                (camera.cullingMask & (1 << renderer.gameObject.layer)) == 0)
                continue;
            if (!mesh.isReadable)
            {
                unreadable++;
                continue;
            }
            var materials = renderer.sharedMaterials;
            var matrix = filter.transform.localToWorldMatrix;
            mesh.GetVertices(vertices);
            for (int sub = 0; sub < Mathf.Min(mesh.subMeshCount, materials.Length); sub++)
            {
                if (!materials[sub] || materials[sub].renderQueue > (int)RenderQueue.GeometryLast ||
                    mesh.GetTopology(sub) != MeshTopology.Triangles)
                    continue;
                mesh.GetTriangles(indices, sub);
                for (int i = 0; i < indices.Count; i += 3)
                {
                    Vector3 a = vertices[indices[i]];
                    Vector3 e1 = matrix.MultiplyVector(vertices[indices[i + 1]] - a);
                    Vector3 e2 = matrix.MultiplyVector(vertices[indices[i + 2]] - a);
                    float triangleArea = 0.5f * Vector3.Cross(e1, e2).magnitude;
                    if (triangleArea * triangleArea * 4f < 1e-16f)
                        continue;
                    triangles++;
                    area += triangleArea;
                    if (Mathf.Max(e1.sqrMagnitude, Mathf.Max(e2.sqrMagnitude, (e1 - e2).sqrMagnitude)) <= 0.04f)
                    {
                        cacheable++;
                        cacheArea += triangleArea;
                    }
                }
            }
        }
        int skinned = roots.Sum(r => r.GetComponentsInChildren<SkinnedMeshRenderer>().Length);
        var lights = roots.SelectMany(r => r.GetComponentsInChildren<Light>()).Where(l => l.isActiveAndEnabled).ToArray();
        int areas = roots.Sum(r => r.GetComponentsInChildren<LtcAreaLight>().Length);
        Line($"[Scene] GI triangles={triangles}, surface area={area:F1} m2, unreadable meshes skipped={unreadable}, skinned renderers skipped={skinned}");
        Line($"[Cache] triangles eligible for surface cache (edges <= 0.2 m): {cacheable} ({cacheable / (float)Mathf.Max(1, triangles):P1}), " +
             $"area {cacheArea:F2} m2 ({cacheArea / Math.Max(1e-6, area):P2} of surface area)");
        Line($"[Lights] active lights={lights.Length} (point {lights.Count(l => l.type == LightType.Point)}, spot {lights.Count(l => l.type == LightType.Spot)}, " +
             $"directional {lights.Count(l => l.type == LightType.Directional)}), LTC area lights={areas}; GI picks one uniformly per shadow ray");
    }

    private static Color[] Render(Camera camera)
    {
        camera.Render();
        var previous = RenderTexture.active;
        RenderTexture.active = target;
        readback.ReadPixels(new Rect(0, 0, Width, Height), 0, 0, false);
        RenderTexture.active = previous;
        return readback.GetPixels();
    }

    private static Color[] Converge(Camera camera, int frames)
    {
        Color[] pixels = null;
        for (int i = 0; i < frames; i++)
            pixels = Render(camera);
        return pixels;
    }

    private static float TemporalNoise(Camera camera, int frames)
    {
        var previous = Render(camera);
        double sum = 0;
        for (int f = 0; f < frames; f++)
        {
            var current = Render(camera);
            double diff = 0, total = 0;
            for (int i = 0; i < current.Length; i++)
            {
                if (!geometry[i])
                    continue;
                diff += Mathf.Abs(Lum(current[i]) - Lum(previous[i]));
                total += Lum(current[i]);
            }
            sum += diff / Math.Max(1e-6, total);
            previous = current;
        }
        return (float)(sum / frames);
    }

    private static double TimeFrames(Camera camera, int frames)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < frames; i++)
            Render(camera);
        return watch.Elapsed.TotalMilliseconds / frames;
    }

    private static float Lum(Color c) => 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;

    private static int Count(Func<int, bool> predicate)
    {
        int count = 0;
        for (int i = 0; i < geometry.Length; i++)
            if (geometry[i] && predicate(i))
                count++;
        return count;
    }

    private static float Mean(Color[] pixels) => MeanOf(pixels.Select(Lum).ToArray());

    private static float MeanOf(float[] values)
    {
        double sum = 0;
        for (int i = 0; i < values.Length; i++)
            if (geometry[i])
                sum += values[i];
        return (float)(sum / Math.Max(1, geometryCount));
    }

    private static float Percentile(Color[] pixels, float fraction)
    {
        var values = pixels.Where((_, i) => geometry[i]).Select(Lum).OrderBy(v => v).ToArray();
        return values.Length == 0 ? 1f : values[Mathf.Clamp((int)(values.Length * fraction), 0, values.Length - 1)];
    }

    private static float[] Difference(Color[] a, Color[] b)
    {
        var result = new float[a.Length];
        for (int i = 0; i < a.Length; i++)
            result[i] = Mathf.Max(0f, Lum(a[i]) - Lum(b[i]));
        return result;
    }

    private static void Save(string name, Color[] pixels, float scale = -1f)
    {
        float k = scale > 0f ? scale : exposure;
        Write(name, pixels.Select(c => new Color(c.r * k, c.g * k, c.b * k)).ToArray());
    }

    private static void SaveDifference(string name, float[] values)
    {
        float peak = Mathf.Max(1e-4f, values.Where((_, i) => geometry[i]).DefaultIfEmpty(0f).OrderBy(v => v)
            .ElementAt(Mathf.Max(0, (int)(geometryCount * 0.98f) - 1)));
        Write(name, values.Select(v => new Color(v / peak, v / peak, v / peak)).ToArray());
    }

    private static void SaveMask(string name, Func<int, bool> predicate)
    {
        var pixels = new Color[geometry.Length];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = !geometry[i] ? new Color(0.1f, 0.1f, 0.3f) : predicate(i) ? Color.red : new Color(0.25f, 0.25f, 0.25f);
        Write(name, pixels, false);
    }

    private static void Write(string name, Color[] pixels, bool gamma = true, string folder = Folder,
        int width = Width, int height = Height)
    {
        var output = new Texture2D(width, height, TextureFormat.RGB24, false);
        try
        {
            output.SetPixels32(pixels.Select(c => (Color32)(gamma
                ? new Color(Mathf.LinearToGammaSpace(Mathf.Clamp01(c.r)), Mathf.LinearToGammaSpace(Mathf.Clamp01(c.g)),
                    Mathf.LinearToGammaSpace(Mathf.Clamp01(c.b)))
                : c)).ToArray());
            output.Apply();
            File.WriteAllBytes(Path.Combine(folder, name + ".png"), output.EncodeToPNG());
        }
        finally
        {
            Object.DestroyImmediate(output);
        }
    }

    private static string DescribeQuality(DynamicGlobalIllumination gi) =>
        $"quality={(gi.useQualityPreset ? gi.quality.ToString() : "Custom")} rays={gi.EffectiveRayCount} " +
        $"spacing540={gi.EffectiveSpacing(960, 540)} spacing1080={gi.EffectiveSpacing(1920, 1080)} " +
        $"protect={gi.protectProbeResolution} volume={gi.EffectiveVolumeResolution}x{gi.volumeLevels} " +
        $"bakedSky={(gi.useBakedDiffuseSky ? gi.bakedSkyBlend.ToString("P0") : "off")}";

    private static void Line(string text) => Report.AppendLine(text);
}

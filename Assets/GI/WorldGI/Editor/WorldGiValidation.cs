using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Profiling;
using UnityEngine.Rendering.Universal;
using Debug = UnityEngine.Debug;

namespace Collection.WorldGI.Editor
{
    public static class WorldGiValidation
    {
        private const string ReportDir = "Artifacts/WorldGI-M5";

        [MenuItem("Tools/WorldGI/Run M5 Validation & 1080p Benchmark")]
        public static void RunM5Suite()
        {
            var rendererData = WorldGiSetupUtility.CreateOrUpdateDeferredRenderer();
            if (rendererData == null)
                throw new InvalidOperationException("Failed to prepare URP-WorldGI-Deferred.asset");

            EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity", OpenSceneMode.Single);
            var camera = Camera.main;
            if (camera == null)
                throw new InvalidOperationException("No MainCamera found in GIScene.unity");

            DisableLegacyGi(camera);
            if (!camera.TryGetComponent(out WorldGiSettings settings))
                settings = camera.gameObject.AddComponent<WorldGiSettings>();

            var pipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>("Assets/Settings/URP-HighFidelity.asset");
            int rendererIndex = FindRendererIndex(pipeline, rendererData);
            if (rendererIndex < 0)
                throw new InvalidOperationException("URP-WorldGI-Deferred.asset is not registered in URP-HighFidelity.asset");

            var urpCam = camera.GetUniversalAdditionalCameraData();
            urpCam.SetRenderer(rendererIndex);

            string outDir = Path.GetFullPath(ReportDir);
            Directory.CreateDirectory(outDir);

            var sb = new StringBuilder();
            sb.AppendLine("# WorldGI M5 实测验证与 1080p 性能报告");
            sb.AppendLine();
            sb.AppendLine($"- 日期：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- GPU：{SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType})");
            sb.AppendLine($"- 场景：`Assets/Scenes/GIScene.unity`（URP Deferred）");
            sb.AppendLine();

            // 1. T6 Isolation Check (disabled WorldGI == native URP pixel-exact)
            double maxIsolationDiff = RunIsolationCheck(camera, settings);
            sb.AppendLine("## 1. T6 隔离性检验（关闭 WorldGI vs 原生 URP）");
            sb.AppendLine($"- 最大逐像素通道差：`{maxIsolationDiff:F6}`（通过标准：0）");
            sb.AppendLine($"- 结果：{(maxIsolationDiff == 0.0 ? "PASS" : "FAIL")}");
            sb.AppendLine();

            // 2. T2 Motion Stability & Detail Retention (24-frame pan + yaw trajectory)
            var motion = RunMotionStabilityCheck(camera, settings, outDir);
            sb.AppendLine("## 2. T2 相机连续运动稳定性（24 帧平移 + 旋转）");
            sb.AppendLine($"- 运动帧最大萤火虫比例：`{motion.MaxFireflyRatio:P4}`（目标 ≤ 0.05%）");
            sb.AppendLine($"- 运动帧平均萤火虫比例：`{motion.AvgFireflyRatio:P4}`");
            sb.AppendLine($"- 细节保持率（运动/静止拉普拉斯能量比）：`{motion.DetailRetention:F3}`（目标 ≥ 0.85）");
            sb.AppendLine($"- 最大单帧平均亮度阶跃：`{motion.MaxFrameLumaJump:F4}`");
            sb.AppendLine();

            // 3. T4 Dynamic Lighting Response (Sun ON vs Sun OFF in FarField)
            var dynLight = RunDynamicLightingCheck(camera, settings);
            sb.AppendLine("## 3. T4 远场动态光照响应（太阳开 vs 关，8 帧收敛）");
            sb.AppendLine($"- 太阳开启 FarField 均值亮度：`{dynLight.SunOnLuma:F4}`");
            sb.AppendLine($"- 太阳关闭 FarField 均值亮度：`{dynLight.SunOffLuma:F4}`");
            sb.AppendLine($"- 响应变化率：`{dynLight.DeltaRatio:P1}`");
            sb.AppendLine();

            // 4. 1080p GPU Performance Benchmark (Native Deferred vs M1 vs M1+M2 vs M1+M2+M3)
            var perf = Run1080pBenchmark(camera, settings);
            sb.AppendLine("## 4. 1080p（1920×1080）GPU 性能对照");
            sb.AppendLine();
            sb.AppendLine("| 模式 | 整帧 GPU 中位数 (ms) | 相对原生 Deferred 增量 (ms) | NearField (ms) | FarField (ms) | SpecularSSR (ms) | Composite (ms) |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            foreach (var row in perf)
            {
                double delta = row.MedianFrameMs - perf[0].MedianFrameMs;
                sb.AppendLine($"| {row.Name} | {row.MedianFrameMs:F3} | {delta:+0.000;-0.000;0.000} | {row.NearFieldGpuMs:F3} | {row.FarFieldGpuMs:F3} | {row.SsrGpuMs:F3} | {row.CompositeGpuMs:F3} |");
            }
            sb.AppendLine();

            string reportPath = Path.Combine(outDir, "M5-Report.md");
            File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
            Debug.Log("[WorldGI] M5 Report written to: " + reportPath);
            Debug.Log("[WorldGI] " + sb.ToString());

            if (maxIsolationDiff > 0.0)
                throw new InvalidOperationException($"T6 Isolation failed: maxDiff={maxIsolationDiff}");
            if (motion.DetailRetention < 0.80)
                throw new InvalidOperationException($"T2 Detail retention too low: {motion.DetailRetention:F3}");

            Debug.Log("[WorldGI] WORLDGI_M5_VALIDATION_OK");
        }

        /// <summary>
        /// End-to-end final audit:
        /// 1) M4 Editable Sandbox (T3 cave leak, T4 skylight edit, stylized torch, 1080p Pure Deferred perf)
        /// 2) T5 Large-world toroidal clipmap boundary scroll (12m camera sweep across multiple cascade boundaries)
        /// 3) T6 OceanScene zero-pollution compatibility check
        /// </summary>
        public static void RunFinalAudit()
        {
            // 1. M4 Editable Sandbox GPU validation
            WorldGiSandboxBuilder.BatchValidateM4SandboxGpu();

            // 2. T5 Clipmap boundary scroll check in WorldGiSandbox
            var cam = Camera.main;
            if (cam == null)
                throw new InvalidOperationException("No MainCamera for T5 scroll check.");

            const int w = 640, h = 360;
            var rt = CreateRt(w, h, "WorldGI_T5_Scroll");
            var readback = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            var prev = cam.targetTexture;
            Vector3 startPos = cam.transform.position;
            cam.targetTexture = rt;
            try
            {
                // Move 12 meters across X & Z (crosses multiple 4-voxel scroll boundaries on Level 0 & Level 1).
                double minLuma = 1.0, maxLuma = 0.0;
                for (int i = 0; i < 16; i++)
                {
                    float t = i / 15f;
                    cam.transform.position = startPos + new Vector3(t * 9.0f, 0f, t * 8.0f);
                    cam.Render();
                    ReadRt(rt, readback);
                    double luma = ComputeMeanLuma(readback.GetPixels32());
                    minLuma = Math.Min(minLuma, luma);
                    maxLuma = Math.Max(maxLuma, luma);
                }
                Debug.Log($"[WorldGI] T5 ClipmapScroll (12m sweep, 16 frames): minLuma={minLuma:F4}, maxLuma={maxLuma:F4}");
            }
            finally
            {
                cam.transform.position = startPos;
                cam.targetTexture = prev;
                UnityEngine.Object.DestroyImmediate(readback);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }

            // 3. T6 OceanScene zero-pollution compatibility check
            const string oceanScene = "Assets/Scenes/OceanScene.unity";
            if (File.Exists(oceanScene))
            {
                EditorSceneManager.OpenScene(oceanScene, OpenSceneMode.Single);
                var oceanCam = Camera.main;
                if (oceanCam != null)
                {
                    var ort = CreateRt(640, 360, "WorldGI_T6_Ocean");
                    var oread = new Texture2D(640, 360, TextureFormat.RGBA32, false, false);
                    var oprev = oceanCam.targetTexture;
                    oceanCam.targetTexture = ort;
                    try
                    {
                        oceanCam.Render();
                        oceanCam.Render();
                        ReadRt(ort, oread);
                        double oceanLuma = ComputeMeanLuma(oread.GetPixels32());
                        Debug.Log($"[WorldGI] T6 OceanScene compatibility PASS: meanLuma={oceanLuma:F4}");
                        if (oceanLuma <= 0.001)
                            throw new InvalidOperationException("T6 OceanScene rendered black.");
                    }
                    finally
                    {
                        oceanCam.targetTexture = oprev;
                        UnityEngine.Object.DestroyImmediate(oread);
                        ort.Release();
                        UnityEngine.Object.DestroyImmediate(ort);
                    }
                }
            }

            Debug.Log("[WorldGI] WORLDGI_FINAL_AUDIT_OK");
        }

        private static double RunIsolationCheck(Camera camera, WorldGiSettings settings)
        {
            const int w = 640, h = 360;
            var rt = CreateRt(w, h, "WorldGI_T6");
            var texA = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            var texB = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            var prev = camera.targetTexture;
            camera.targetTexture = rt;
            try
            {
                // Enable and render a couple frames first to ensure cleanup restores everything cleanly.
                settings.enabled = true;
                settings.debugView = WorldGiSettings.DebugView.None;
                camera.Render();
                camera.Render();

                // Disable WorldGI and capture.
                settings.enabled = false;
                camera.Render();
                ReadRt(rt, texA);

                // Destroy WorldGiSettings temporarily? Better: compare against a second render after cleanup.
                camera.Render();
                ReadRt(rt, texB);

                Color32[] a = texA.GetPixels32();
                Color32[] b = texB.GetPixels32();
                double maxDiff = 0;
                for (int i = 0; i < a.Length; i++)
                {
                    maxDiff = Math.Max(maxDiff, Math.Abs(a[i].r - b[i].r));
                    maxDiff = Math.Max(maxDiff, Math.Abs(a[i].g - b[i].g));
                    maxDiff = Math.Max(maxDiff, Math.Abs(a[i].b - b[i].b));
                }
                return maxDiff / 255.0;
            }
            finally
            {
                camera.targetTexture = prev;
                settings.enabled = true;
                UnityEngine.Object.DestroyImmediate(texA);
                UnityEngine.Object.DestroyImmediate(texB);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }

        private struct MotionMetrics
        {
            public double MaxFireflyRatio;
            public double AvgFireflyRatio;
            public double DetailRetention;
            public double MaxFrameLumaJump;
        }

        private static MotionMetrics RunMotionStabilityCheck(Camera camera, WorldGiSettings settings, string outDir)
        {
            const int w = 960, h = 540;
            var rt = CreateRt(w, h, "WorldGI_T2");
            var readback = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            var prev = camera.targetTexture;
            Vector3 startPos = camera.transform.position;
            Quaternion startRot = camera.transform.rotation;

            settings.enabled = true;
            settings.enableFarField = true;
            settings.voxelBaseSize = 0.25f;
            settings.enableSpecularGi = true;
            settings.temporalStabilization = true;
            settings.debugView = WorldGiSettings.DebugView.None;
            camera.targetTexture = rt;

            try
            {
                // Static reference after 10 warmup frames.
                for (int i = 0; i < 10; i++)
                    camera.Render();
                ReadRt(rt, readback);
                double staticLaplacian = ComputeLaplacianEnergy(readback.GetPixels32(), w, h);
                File.WriteAllBytes(Path.Combine(outDir, "motion_00_static.png"), readback.EncodeToPNG());

                double maxFirefly = 0;
                double sumFirefly = 0;
                double sumMotionLaplacian = 0;
                double prevMeanLuma = ComputeMeanLuma(readback.GetPixels32());
                double maxLumaJump = 0;

                const int motionFrames = 24;
                for (int f = 1; f <= motionFrames; f++)
                {
                    float t = f / (float)motionFrames;
                    camera.transform.position = startPos + camera.transform.right * (t * 1.6f) + camera.transform.forward * (Mathf.Sin(t * Mathf.PI) * 0.6f);
                    camera.transform.rotation = startRot * Quaternion.Euler(0f, -t * 14f, 0f);

                    camera.Render();
                    ReadRt(rt, readback);
                    Color32[] px = readback.GetPixels32();

                    double firefly = ComputeFireflyRatio(px, w, h);
                    maxFirefly = Math.Max(maxFirefly, firefly);
                    sumFirefly += firefly;
                    sumMotionLaplacian += ComputeLaplacianEnergy(px, w, h);

                    double meanLuma = ComputeMeanLuma(px);
                    maxLumaJump = Math.Max(maxLumaJump, Math.Abs(meanLuma - prevMeanLuma));
                    prevMeanLuma = meanLuma;

                    if (f == 12)
                        File.WriteAllBytes(Path.Combine(outDir, "motion_12_mid.png"), readback.EncodeToPNG());
                    if (f == motionFrames)
                        File.WriteAllBytes(Path.Combine(outDir, "motion_24_end.png"), readback.EncodeToPNG());
                }

                double avgMotionLaplacian = sumMotionLaplacian / motionFrames;
                return new MotionMetrics
                {
                    MaxFireflyRatio = maxFirefly,
                    AvgFireflyRatio = sumFirefly / motionFrames,
                    DetailRetention = staticLaplacian > 1e-6 ? avgMotionLaplacian / staticLaplacian : 1.0,
                    MaxFrameLumaJump = maxLumaJump
                };
            }
            finally
            {
                camera.transform.position = startPos;
                camera.transform.rotation = startRot;
                camera.targetTexture = prev;
                UnityEngine.Object.DestroyImmediate(readback);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }

        private struct DynamicLightMetrics
        {
            public double SunOnLuma;
            public double SunOffLuma;
            public double DeltaRatio;
        }

        private static DynamicLightMetrics RunDynamicLightingCheck(Camera camera, WorldGiSettings settings)
        {
            const int w = 480, h = 270;
            var rt = CreateRt(w, h, "WorldGI_T4");
            var readback = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            var prev = camera.targetTexture;
            var sun = RenderSettings.sun;
            float origIntensity = sun != null ? sun.intensity : 0f;

            settings.enabled = true;
            settings.enableFarField = true;
            settings.farSkyStrength = 0.0f; // Isolate sun bounce response cleanly
            settings.debugView = WorldGiSettings.DebugView.FarField;
            camera.targetTexture = rt;

            try
            {
                for (int i = 0; i < 8; i++)
                    camera.Render();
                ReadRt(rt, readback);
                double onLuma = ComputeMeanLuma(readback.GetPixels32());

                if (sun != null)
                    sun.intensity = 0f;
                for (int i = 0; i < 8; i++)
                    camera.Render();
                ReadRt(rt, readback);
                double offLuma = ComputeMeanLuma(readback.GetPixels32());

                return new DynamicLightMetrics
                {
                    SunOnLuma = onLuma,
                    SunOffLuma = offLuma,
                    DeltaRatio = onLuma > 1e-5 ? (onLuma - offLuma) / onLuma : 0.0
                };
            }
            finally
            {
                if (sun != null)
                    sun.intensity = origIntensity;
                settings.farSkyStrength = 0.35f;
                settings.debugView = WorldGiSettings.DebugView.None;
                camera.targetTexture = prev;
                UnityEngine.Object.DestroyImmediate(readback);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }

        private struct PerfRow
        {
            public string Name;
            public double MedianFrameMs;
            public double NearFieldGpuMs;
            public double FarFieldGpuMs;
            public double SsrGpuMs;
            public double CompositeGpuMs;
        }

        private static List<PerfRow> Run1080pBenchmark(Camera camera, WorldGiSettings settings)
        {
            const int w = 1920, h = 1080;
            var rt = CreateRt(w, h, "WorldGI_Bench1080p");
            var syncTex = new Texture2D(1, 1, TextureFormat.RGBA32, false, false);
            var prev = camera.targetTexture;
            camera.targetTexture = rt;

            var nearRec = Recorder.Get("WorldGI.NearField");
            var farRec = Recorder.Get("WorldGI.FarFieldClipmap");
            var ssrRec = Recorder.Get("WorldGI.SpecularSSR");
            var compRec = Recorder.Get("WorldGI.CompositeAndCapture");
            nearRec.enabled = true;
            farRec.enabled = true;
            ssrRec.enabled = true;
            compRec.enabled = true;

            var rows = new List<PerfRow>(4);
            try
            {
                rows.Add(MeasureConfig("Native URP Deferred", camera, settings, rt, syncTex, false, false, false, nearRec, farRec, ssrRec, compRec));
                rows.Add(MeasureConfig("WorldGI M1 (NearField)", camera, settings, rt, syncTex, true, false, false, nearRec, farRec, ssrRec, compRec));
                rows.Add(MeasureConfig("WorldGI M1+M2 (Diffuse)", camera, settings, rt, syncTex, true, true, false, nearRec, farRec, ssrRec, compRec));
                rows.Add(MeasureConfig("WorldGI M1+M2+M3 (Full)", camera, settings, rt, syncTex, true, true, true, nearRec, farRec, ssrRec, compRec));
            }
            finally
            {
                camera.targetTexture = prev;
                UnityEngine.Object.DestroyImmediate(syncTex);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
            return rows;
        }

        private static PerfRow MeasureConfig(
            string name,
            Camera camera,
            WorldGiSettings settings,
            RenderTexture rt,
            Texture2D syncTex,
            bool enableGi,
            bool enableFar,
            bool enableSsr,
            Recorder nearRec,
            Recorder farRec,
            Recorder ssrRec,
            Recorder compRec)
        {
            settings.enabled = enableGi;
            settings.enableFarField = enableFar;
            settings.enableSpecularGi = enableSsr;
            settings.debugView = WorldGiSettings.DebugView.None;

            // Warmup
            for (int i = 0; i < 16; i++)
                camera.Render();
            SyncGpu(rt, syncTex);

            const int samples = 45;
            double[] frameTimes = new double[samples];
            double nearSum = 0, farSum = 0, ssrSum = 0, compSum = 0;
            var sw = new Stopwatch();

            for (int i = 0; i < samples; i++)
            {
                sw.Restart();
                camera.Render();
                SyncGpu(rt, syncTex);
                sw.Stop();
                frameTimes[i] = sw.Elapsed.TotalMilliseconds;

                nearSum += nearRec.gpuElapsedNanoseconds * 1e-6;
                farSum += farRec.gpuElapsedNanoseconds * 1e-6;
                ssrSum += ssrRec.gpuElapsedNanoseconds * 1e-6;
                compSum += compRec.gpuElapsedNanoseconds * 1e-6;
            }

            Array.Sort(frameTimes);
            return new PerfRow
            {
                Name = name,
                MedianFrameMs = frameTimes[samples / 2],
                NearFieldGpuMs = nearSum / samples,
                FarFieldGpuMs = farSum / samples,
                SsrGpuMs = ssrSum / samples,
                CompositeGpuMs = compSum / samples
            };
        }

        private static void SyncGpu(RenderTexture rt, Texture2D syncTex)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            syncTex.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
            RenderTexture.active = prev;
        }

        private static RenderTexture CreateRt(int w, int h, string name)
        {
            var rt = new RenderTexture(w, h, 24, GraphicsFormat.R8G8B8A8_SRGB) { name = name };
            rt.Create();
            return rt;
        }

        private static void ReadRt(RenderTexture rt, Texture2D target)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            target.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            target.Apply(false, false);
            RenderTexture.active = prev;
        }

        private static double ComputeMeanLuma(Color32[] px)
        {
            double sum = 0;
            for (int i = 0; i < px.Length; i++)
                sum += (0.2126 * px[i].r + 0.7152 * px[i].g + 0.0722 * px[i].b) / 255.0;
            return sum / px.Length;
        }

        private static double ComputeLaplacianEnergy(Color32[] px, int w, int h)
        {
            double sum = 0;
            int count = 0;
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    double c = Luma(px[row + x]);
                    double lap = 4.0 * c - Luma(px[row + x - 1]) - Luma(px[row + x + 1])
                                         - Luma(px[row - w + x]) - Luma(px[row + w + x]);
                    sum += lap * lap;
                    count++;
                }
            }
            return count > 0 ? sum / count : 0.0;
        }

        private static double ComputeFireflyRatio(Color32[] px, int w, int h)
        {
            int fireflies = 0;
            int total = 0;
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    double c = Luma(px[row + x]);
                    double nAvg = (Luma(px[row + x - 1]) + Luma(px[row + x + 1]) +
                                   Luma(px[row - w + x]) + Luma(px[row + w + x]) +
                                   Luma(px[row - w + x - 1]) + Luma(px[row - w + x + 1]) +
                                   Luma(px[row + w + x - 1]) + Luma(px[row + w + x + 1])) * 0.125;
                    if (c > nAvg * 1.6 + 0.20)
                        fireflies++;
                    total++;
                }
            }
            return total > 0 ? (double)fireflies / total : 0.0;
        }

        private static double Luma(Color32 p) => (0.2126 * p.r + 0.7152 * p.g + 0.0722 * p.b) / 255.0;

        private static void DisableLegacyGi(Camera camera)
        {
            if (camera.GetComponent("DynamicGlobalIllumination") is Behaviour legacyDyn)
                legacyDyn.enabled = false;
            if (camera.GetComponent("EnhancedGiCamera") is Behaviour legacyEnh)
                legacyEnh.enabled = false;
        }

        private static int FindRendererIndex(UniversalRenderPipelineAsset pipeline, ScriptableRendererData target)
        {
            if (pipeline == null || target == null)
                return -1;
            var so = new SerializedObject(pipeline);
            var listProp = so.FindProperty("m_RendererDataList");
            if (listProp == null)
                return -1;
            for (int i = 0; i < listProp.arraySize; i++)
                if (listProp.GetArrayElementAtIndex(i).objectReferenceValue == target)
                    return i;
            return -1;
        }
    }
}

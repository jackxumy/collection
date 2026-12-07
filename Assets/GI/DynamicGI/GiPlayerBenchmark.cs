#if GI_BENCHMARK_PLAYER
using System;
using System.Collections;
using System.Globalization;
using System.IO;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Collection.EnhancedGI;

namespace Collection.Lighting
{
    internal sealed class GiPlayerBenchmark : MonoBehaviour
    {
        private static readonly FrameTiming[] Timing = new FrameTiming[1];
        private static readonly string[] Modes = { "off", "direct", "screen" };

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void StartBenchmark()
        {
            if (!Array.Exists(Environment.GetCommandLineArgs(), arg => arg == "-giBenchmark"))
                return;
            var camera = Camera.main;
            if (!camera || !camera.TryGetComponent<DynamicGlobalIllumination>(out var gi))
            {
                Debug.LogError("GI benchmark requires a Main Camera with DynamicGlobalIllumination.");
                Application.Quit(2);
                return;
            }
            camera.gameObject.AddComponent<GiPlayerBenchmark>().StartCoroutine(Run(gi));
        }

        private static bool ValidateImage(string folder, string mode, RenderTexture target = null)
        {
            Texture2D frame;
            if (target)
            {
                var previous = RenderTexture.active;
                RenderTexture.active = target;
                frame = new Texture2D(target.width, target.height, TextureFormat.RGBA32, false);
                frame.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
                frame.Apply(false);
                RenderTexture.active = previous;
            }
            else frame = ScreenCapture.CaptureScreenshotAsTexture();
            if (!frame) return false;
            try
            {
                File.WriteAllBytes(Path.Combine(folder, mode + ".png"), frame.EncodeToPNG());
                var pixels = frame.GetPixels32();
                int magenta = 0, visible = 0;
                foreach (var pixel in pixels)
                {
                    if (pixel.r > 160 && pixel.b > 140 && pixel.r > pixel.g * 2 && pixel.b > pixel.g * 2) magenta++;
                    if (pixel.r > 8 || pixel.g > 8 || pixel.b > 8) visible++;
                }
                Debug.Log($"GI_PLAYER image={mode} magenta={magenta}/{pixels.Length} nonblack={visible}/{pixels.Length}");
                return magenta < pixels.Length / 100 && visible > pixels.Length / 100;
            }
            finally
            {
                Destroy(frame);
            }
        }

        private static void LogVisibleMaterialPasses()
        {
            Debug.Log($"GI_PLAYER global pipeline tag={Shader.globalRenderPipeline} shaderLod={Shader.globalMaximumLOD}");
            var seen = new System.Collections.Generic.HashSet<Shader>();
            foreach (var renderer in FindObjectsOfType<Renderer>())
            foreach (var material in renderer.sharedMaterials)
            {
                if (!material || !material.shader || !seen.Add(material.shader)) continue;
                Debug.Log($"GI_PLAYER material={material.name} shader={material.shader.name} passes={material.passCount} forward={material.FindPass("ForwardLit")} depthNormals={material.FindPass("DepthNormals")}");
            }
        }

        private static bool HasGpuTime(FrameTiming timing) =>
            timing.gpuFrameTime > 0 && !double.IsInfinity(timing.gpuFrameTime);

        private static IEnumerator Run(DynamicGlobalIllumination gi)
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.runInBackground = true;
            var args = Environment.GetCommandLineArgs();
            bool smoke = Array.Exists(args, arg => arg == "-giSmoke");
            bool enhancedRun = Array.Exists(args, arg => arg == "-giEnhanced");
            var camera = gi.GetComponent<Camera>();
            var cameraData = camera.GetUniversalAdditionalCameraData();
            var enhanced = camera.GetComponent<EnhancedGiCamera>();
            if (!enhancedRun && enhanced)
            {
                enhanced.enabled = false;
                cameraData.SetRenderer(0);
            }
            if (enhancedRun && !enhanced)
            {
                Debug.LogError("Enhanced GI benchmark fixture requires an EnhancedGiCamera.");
                Application.Quit(2);
                yield break;
            }
            RenderTexture enhancedTarget = null;
            if (enhancedRun)
            {
                if (Array.Exists(args, arg => arg == "-giOffscreen"))
                {
                    enhancedTarget = new RenderTexture(Screen.width, Screen.height, 24, RenderTextureFormat.ARGBHalf)
                        { name = "Enhanced GI benchmark output" };
                    camera.targetTexture = enhancedTarget;
                    camera.enabled = false;
                }
                if (camera.TryGetComponent<ClassroomLightingPanel>(out var panel)) panel.enabled = false;
            }
            bool measureLtcBounce = enhancedRun && Array.Exists(args, arg => arg == "-giEnhancedLtc");
            string[] modes = !enhancedRun ? Modes : measureLtcBounce
                ? new[] { "urp-forward-ssao", "enhanced-forward", "enhanced-ltc" }
                : new[] { "urp-forward", "urp-forward-ssao", "enhanced-forward", "legacy" };
            int warmup = smoke ? 36 : 300;
            int samples = smoke ? 60 : 1200;
            int rounds = smoke ? 1 : 3;
            string folder = Path.GetFullPath(measureLtcBounce ? "Artifacts/EnhancedGiLtcBenchmark" :
                enhancedRun ? "Artifacts/EnhancedGiBenchmark" : "Artifacts/GiPlayerBenchmark");
            Directory.CreateDirectory(folder);
            string info = $"scene={gi.gameObject.scene.path}\nunity={Application.unityVersion}\n" +
                $"gpu={SystemInfo.graphicsDeviceName}\napi={SystemInfo.graphicsDeviceVersion}\n" +
                $"size={Screen.width}x{Screen.height}\nquality={gi.quality}\n" +
                $"preset={gi.useQualityPreset}\ntraceDistance={gi.traceDistance}\n" +
                $"warmup={warmup}\nsamples={samples}\nrounds={rounds}\n";
            File.WriteAllText(Path.Combine(folder, "manifest.txt"), info);
            Debug.Log($"GI_PLAYER feature={FrameTimingManager.IsFeatureEnabled()} gpuFrequency={FrameTimingManager.GetGpuTimerFrequency()} cpuFrequency={FrameTimingManager.GetCpuTimerFrequency()}");
            Debug.Log($"GI_PLAYER pipeline={GraphicsSettings.currentRenderPipeline} qualityLevel={QualitySettings.GetQualityLevel()}");
            foreach (var name in new[] { "Collection/LTC Area Lit", "Hidden/Collection/Dynamic Global Illumination", "Universal Render Pipeline/Lit" })
            {
                var shader = Shader.Find(name);
                Debug.Log($"GI_PLAYER shader={name} found={(bool)shader} supported={(shader && shader.isSupported)} passes={(shader ? shader.passCount : 0)}");
            }
            gi.worldProbes = false;
            gi.screenTraces = false;
            gi.screenProbeSpacing = 16;
            var origin = gi.transform.position;
            var right = gi.transform.right;
            bool complete = true;
            ulong previousTimestamp = 0;
            var captured = new FrameTiming[samples];
            var validFrames = new bool[samples];
            var endOfFrame = new WaitForEndOfFrame();
            // Unity 2022.3 publishes its frame timings four frames later.
            const int delay = 4;
            using (var output = new StreamWriter(Path.Combine(folder, "frames.csv")))
            {
                output.WriteLine("round,mode,index,timestamp,gpu_ms,cpu_frame_ms,cpu_main_ms,cpu_render_ms");
                for (int round = 0; round < rounds; round++)
                {
                    for (int group = 0; group < modes.Length; group++)
                    {
                        int mode = (group + round) % modes.Length;
                        if (enhancedRun)
                        {
                            string label = modes[mode];
                            enhanced.enabled = label == "enhanced-forward" || label == "enhanced-ltc";
                            enhanced.ltcDiffuseBounce = label == "enhanced-ltc";
                            cameraData.SetRenderer(enhanced.enabled || label == "urp-forward" ? 1 : 0);
                            gi.screenProbes = false;
                            gi.enabled = label == "legacy";
                        }
                        else
                        {
                            gi.screenProbes = mode == 2;
                            gi.enabled = mode != 0;
                        }
                        for (int frame = 0; frame < 24; frame++)
                        {
                            if (enhancedTarget) camera.Render();
                            yield return endOfFrame;
                        }
                        if (round == 0 && !ValidateImage(folder, modes[mode], enhancedTarget))
                        {
                            LogVisibleMaterialPasses();
                            Debug.LogError($"GI_PLAYER invalid image in mode {modes[mode]}");
                            Application.Quit(4);
                            yield break;
                        }
                        int valid = 0, missing = 0, repeated = 0, invalidGpu = 0;
                        Array.Clear(validFrames, 0, validFrames.Length);
                        for (int frame = -warmup; frame < samples + delay; frame++)
                        {
                            gi.transform.position = origin + right * (0.01f * Mathf.Sin(frame * 0.1f));
                            if (enhancedTarget) camera.Render();
                            FrameTimingManager.CaptureFrameTimings();
                            yield return endOfFrame;
                            int index = frame - delay;
                            if (index < 0) continue;
                            if (FrameTimingManager.GetLatestTimings(1, Timing) == 0)
                            {
                                missing++;
                                continue;
                            }
                            var t = Timing[0];
                            if (t.frameStartTimestamp <= previousTimestamp)
                            {
                                repeated++;
                                continue;
                            }
                            previousTimestamp = t.frameStartTimestamp;
                            validFrames[index] = true;
                            captured[index] = t;
                            if (HasGpuTime(t)) valid++;
                            else invalidGpu++;
                        }
                        for (int index = 0; index < samples; index++)
                        {
                            if (!validFrames[index]) continue;
                            var t = captured[index];
                            string gpu = HasGpuTime(t) ? FormattableString.Invariant($"{t.gpuFrameTime:F6}") : string.Empty;
                            output.WriteLine(FormattableString.Invariant(
                                $"{round},{modes[mode]},{index},{t.frameStartTimestamp},{gpu},{t.cpuFrameTime:F6},{t.cpuMainThreadFrameTime:F6},{t.cpuRenderThreadFrameTime:F6}"));
                        }
                        output.Flush();
                        Debug.Log($"GI_PLAYER {modes[mode]} round={round} gpuSamples={valid}/{samples} missing={missing} repeated={repeated} invalidGpu={invalidGpu}");
                        complete &= valid == samples;
                    }
                }
            }
            Debug.Log(complete ? "GI_PLAYER_TIMINGS_OK" : "GI_PLAYER_TIMINGS_INCOMPLETE");
            Application.Quit(complete ? 0 : 3);
        }
    }
}
#endif


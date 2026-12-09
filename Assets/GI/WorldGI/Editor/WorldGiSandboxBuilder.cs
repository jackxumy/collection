using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Collection.VoxelSandbox;
using Debug = UnityEngine.Debug;

namespace Collection.WorldGI.Editor
{
    public static class WorldGiSandboxBuilder
    {
        private const string SandboxScenePath = "Assets/Scenes/WorldGiSandbox.unity";
        private const string MaterialDir = "Assets/GI/WorldGI/SandboxMaterials";
        private const string ReportDir = "Artifacts/WorldGI-M4";

        [MenuItem("Tools/WorldGI/Build Editable Sandbox Scene (M4)")]
        public static void BuildSandboxScene()
        {
            var rendererData = WorldGiSetupUtility.CreateOrUpdateDeferredRenderer();
            if (rendererData == null)
                throw new InvalidOperationException("Failed to prepare URP-WorldGI-Deferred.asset");

            Directory.CreateDirectory(MaterialDir);
            Shader litShader = Shader.Find("Universal Render Pipeline/Lit");
            if (litShader == null)
                throw new InvalidOperationException("URP Lit shader not found.");

            Material matWallNeutral = CreateOrUpdateMat("Sandbox_WallNeutral.mat", litShader, new Color(0.78f, 0.78f, 0.78f), 0.15f, 0.0f);
            Material matGlossyStone = CreateOrUpdateMat("Sandbox_GlossyStone.mat", litShader, new Color(0.74f, 0.74f, 0.74f), 0.28f, 0.0f);
            Material matGoldMetal = CreateOrUpdateMat("Sandbox_GoldMetal.mat", litShader, new Color(0.92f, 0.72f, 0.32f), 0.78f, 0.90f);
            Material matSky = CreateOrUpdateSkyMat("Sandbox_Sky.mat");
            AssetDatabase.SaveAssets();

            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // Pure dynamic lighting: NO baked lightmaps, ZERO unoccluded URP flat ambient so sealed caves are pitch black.
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = Color.black;
            RenderSettings.ambientIntensity = 0.0f;
            RenderSettings.reflectionIntensity = 0.0f;
            if (matSky != null)
                RenderSettings.skybox = matSky;

            // Directional Sun Light (physically calibrated for ACES Tonemapping)
            var sunGo = new GameObject("Directional Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.color = new Color(1.0f, 0.96f, 0.89f);
            sun.intensity = 2.0f;
            sun.shadows = LightShadows.Soft;
            var sunUrp = sunGo.AddComponent<UniversalAdditionalLightData>();
            sunUrp.usePipelineSettings = false;
            sun.shadowBias = 0.03f;
            sun.shadowNormalBias = 0.04f;
            sunGo.transform.rotation = Quaternion.Euler(38f, 4f, 0f);
            RenderSettings.sun = sun;

            // Global URP Post-Processing Volume with ACES Tonemapping so HDR sunlight & emissive blocks never clip harshly
            var volGo = new GameObject("PostProcess Volume (ACES)");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 10f;
            var profile = CreateOrUpdatePostProfile("Sandbox_PostProfile.asset");
            vol.sharedProfile = profile;

            float floorTopY = VoxelTerrainGenerator.CaveFloorY + 1.0f;

            // No artificial torch inside the house: interior is lit purely by sunlight/sky (when roof/door opens)
            // or by player-placed emissive blocks (Glowstone / SeaLantern).

            // Complex Mesh props + glossy reflective pedestal inside the voxel cave (proving hybrid Chunk + Mesh GI!)
            var propsRoot = new GameObject("ComplexMeshProps");
            var pedestal = GameObject.CreatePrimitive(PrimitiveType.Cube);
            pedestal.name = "GlossyPedestal";
            pedestal.transform.SetParent(propsRoot.transform);
            pedestal.transform.position = new Vector3(0.5f, floorTopY + 0.35f, 1.5f);
            pedestal.transform.localScale = new Vector3(3.2f, 0.7f, 2.2f);
            pedestal.GetComponent<Renderer>().sharedMaterial = matGlossyStone;

            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "MetallicSphere";
            sphere.transform.SetParent(propsRoot.transform);
            sphere.transform.position = new Vector3(-0.4f, floorTopY + 1.45f, 1.5f);
            sphere.transform.localScale = Vector3.one * 1.5f;
            sphere.GetComponent<Renderer>().sharedMaterial = matGoldMetal;

            var pillar = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            pillar.name = "SmoothPillar";
            pillar.transform.SetParent(propsRoot.transform);
            pillar.transform.position = new Vector3(1.6f, floorTopY + 1.7f, 1.6f);
            pillar.transform.localScale = new Vector3(0.85f, 1.0f, 0.85f);
            pillar.GetComponent<Renderer>().sharedMaterial = matWallNeutral;

            // Main Camera configured with WorldGI + pure URP Deferred Lit (captureForwardOnlyAlbedo = false)
            var camGo = new GameObject("Main Camera");
            camGo.tag = "MainCamera";
            camGo.transform.position = new Vector3(0.5f, floorTopY + 1.75f, -3.5f);
            camGo.transform.rotation = Quaternion.Euler(8f, 0f, 0f);
            var cam = camGo.AddComponent<Camera>();
            cam.fieldOfView = 66f;
            cam.nearClipPlane = 0.08f;
            cam.farClipPlane = 320f;
            cam.allowHDR = true;
            cam.clearFlags = CameraClearFlags.Skybox;
            camGo.AddComponent<AudioListener>();

            var pipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>("Assets/Settings/URP-HighFidelity.asset");
            int rendererIndex = FindRendererIndex(pipeline, rendererData);
            var urpCam = camGo.AddComponent<UniversalAdditionalCameraData>();
            urpCam.renderPostProcessing = true;
            if (rendererIndex >= 0)
                urpCam.SetRenderer(rendererIndex);

            var giSettings = camGo.AddComponent<WorldGiSettings>();
            giSettings.nearRadius = 0.75f; // Crisp contact AO without camera-distance-warping screen-space shadows
            giSettings.sliceCount = 3; // 3-slice horizon AO eliminates directional banding & stipple
            giSettings.occlusionStrength = 0.42f;
            giSettings.nearBounceStrength = 0.28f; // Subtle local contact bounce so distance changes never shift brightness
            giSettings.enableFarField = true;
            giSettings.voxelBaseSize = 1.0f; // Uniform 1.0m 128x64x128 2-sided grid (128x64x128m, covers entire visible world!)
            giSettings.farFieldStrength = 1.15f;
            giSettings.farBounceDecay = 0.82f;
            giSettings.farSkyStrength = 0.75f;
            giSettings.overrideFarSkyColor = true;
            giSettings.farSkyColor = new Color(0.58f, 0.64f, 0.72f); // Natural daylight pale sky (prevents overly blue shadows on white tiles)
            giSettings.enableSpecularGi = true;
            giSettings.specularStrength = 0.65f;
            giSettings.ssrMinSmoothness = 0.62f; // Only genuinely glossy/metallic surfaces trace SSR (no wavy ripples on satin tiles)
            giSettings.captureForwardOnlyAlbedo = false; // Pure standard URP Deferred!

            var debugPanel = camGo.AddComponent<WorldGiDebugPanel>();
            var panelSo = new SerializedObject(debugPanel);
            var visProp = panelSo.FindProperty("visible");
            if (visProp != null) { visProp.boolValue = false; panelSo.ApplyModifiedPropertiesWithoutUndo(); }

            // Streaming Chunked Voxel Sandbox Bootstrap
            var sandboxRoot = new GameObject("VoxelSandboxRoot");
            var bootstrap = sandboxRoot.AddComponent<VoxelSandboxBootstrap>();
            bootstrap.mainCamera = cam;
            bootstrap.sunLight = sun;
            bootstrap.torchLight = null;
            bootstrap.giSettings = giSettings;
            bootstrap.worldSeed = 314159;
            bootstrap.viewDistance = 5;
            bootstrap.initialSyncRadius = 2;
            bootstrap.startWithDoorwayOpen = true;
            bootstrap.startWithSkylightOpen = false;
            bootstrap.torchEnabled = true; // Starts with the classic Cornell Box 3x2 pure-white rectangular ceiling light ON!

            EditorSceneManager.SaveScene(scene, SandboxScenePath);
            Debug.Log("[WorldGI] Built chunked voxel sandbox scene at " + SandboxScenePath);
        }

        public static void BatchValidateM4SandboxGpu()
        {
            BuildSandboxScene();

            var cam = Camera.main;
            var bootstrap = UnityEngine.Object.FindObjectOfType<VoxelSandboxBootstrap>();
            var settings = cam.GetComponent<WorldGiSettings>();

            // Build 7x7 = 49 real procedural multi-biome chunks (112m x 112m) synchronously for GPU validation!
            bootstrap.EnsureBootstrapped(3);
            Debug.Log($"[WorldGI] M4 VoxelWorld ready: {bootstrap.World.LoadedChunkCount} chunks, {bootstrap.World.Materials.NormalMapCount} normal maps, {bootstrap.World.Materials.SpecularMapCount} specular maps.");

            string outDir = Path.GetFullPath(ReportDir);
            Directory.CreateDirectory(outDir);

            const int w = 960, h = 540;
            var rt = new RenderTexture(w, h, 24, GraphicsFormat.R8G8B8A8_SRGB) { name = "WorldGI_M4_RT" };
            rt.Create();
            var readback = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            var prevTarget = cam.targetTexture;
            cam.targetTexture = rt;

            Vector3 caveCamPos = cam.transform.position;
            Quaternion caveCamRot = cam.transform.rotation;

            double caveClosedLuma, frontWallLuma, incrementalSealLuma, skylightOpenLuma;
            double torchStylizedLuma, outdoorLuma, maxScrollLumaJump, afterBreakLuma;
            try
            {
                // Case 1 (T3): Sealed voxel cave (doorway OFF, skylight OFF, torch OFF, strong sun outside).
                bootstrap.ApplyStylePreset(0);
                bootstrap.ApplyDoorway(false);
                bootstrap.ApplySkylight(false);
                bootstrap.ApplyTorch(false);
                for (int i = 0; i < 12; i++) cam.Render();
                caveClosedLuma = Capture(rt, readback, Path.Combine(outDir, "01_cave_closed.png"));
                LogDarkRoom("T3 CaveClosed", caveClosedLuma);

                // T3b: View the sealed front wall from across the room.
                var frontPos = new Vector3(caveCamPos.x, caveCamPos.y, 3.5f);
                var frontRot = Quaternion.Euler(0f, 180f, 0f) * caveCamRot;
                cam.transform.SetPositionAndRotation(frontPos, frontRot);
                for (int i = 0; i < 12; i++) cam.Render();
                frontWallLuma = Capture(rt, readback, Path.Combine(outDir, "01b_cave_closed_frontwall.png"));
                LogDarkRoom("T3b CaveClosedFrontWall", frontWallLuma);

                // T3c: Start with a visibly open doorway, then seal it through normal single-block edits.
                bootstrap.ApplyDoorway(true);
                for (int i = 0; i < 12; i++) cam.Render();
                double openFrontLuma = Capture(rt, readback, null);
                if (openFrontLuma < frontWallLuma + 0.01)
                    throw new InvalidOperationException($"T3c doorway was not visible before sealing ({openFrontLuma:F4}).");

                int doorZ = -VoxelTerrainGenerator.CaveHalfExtent;
                int floorY = VoxelTerrainGenerator.CaveFloorY;
                for (int x = -1; x <= 1; x++)
                {
                    for (int y = floorY + 1; y <= floorY + 3; y++)
                    {
                        if (!bootstrap.World.SetBlock(new Vector3Int(x, y, doorZ), Block.StoneBricks, notifyGi: true))
                            throw new InvalidOperationException($"T3c failed to place a doorway block at ({x}, {y}, {doorZ}).");
                        cam.Render();
                    }
                }
                for (int i = 0; i < 12; i++) cam.Render();
                incrementalSealLuma = Capture(rt, readback, Path.Combine(outDir, "01c_cave_incremental_seal.png"));
                LogDarkRoom("T3c CaveIncrementalSeal", incrementalSealLuma);
                bootstrap.ApplyDoorway(false);
                var exteriorLight = new Vector3Int(0, floorY + 2, doorZ - 1);
                var oldExteriorBlock = bootstrap.World.GetBlock(exteriorLight);
                bootstrap.World.SetBlock(exteriorLight, Block.Glowstone);
                try
                {
                    for (int i = 0; i < 12; i++) cam.Render();
                    double exteriorLightLuma = Capture(rt, readback, Path.Combine(outDir, "01d_cave_exterior_point_light.png"));
                    LogDarkRoom("ExteriorPointLight", exteriorLightLuma);
                    RequireDarkRoom("ExteriorPointLight", exteriorLightLuma);
                }
                finally
                {
                    bootstrap.World.SetBlock(exteriorLight, oldExteriorBlock);
                }

                cam.transform.SetPositionAndRotation(caveCamPos, caveCamRot);

                var glassPos = new Vector3Int(-1, floorY + 1, 1);
                var waterPos = new Vector3Int(1, floorY + 1, 1);
                var oldGlassBlock = bootstrap.World.GetBlock(glassPos);
                var oldWaterBlock = bootstrap.World.GetBlock(waterPos);
                bootstrap.World.SetBlock(glassPos, Block.Glass);
                bootstrap.World.SetBlock(waterPos, Block.Water);
                try
                {
                    for (int i = 0; i < 12; i++) cam.Render();
                    double transparentLuma = Capture(rt, readback, Path.Combine(outDir, "01e_cave_glass_water.png"));
                    LogDarkRoom("TransparentMaterials", transparentLuma);
                    RequireDarkRoom("TransparentMaterials", transparentLuma);
                }
                finally
                {
                    bootstrap.World.SetBlock(glassPos, oldGlassBlock);
                    bootstrap.World.SetBlock(waterPos, oldWaterBlock);
                }

                // Case 2 (T4): Open full 11x11 roof via VoxelWorld.SetBlock + ChunkVoxelSource (verify sunlight + red/blue color bleeding!)
                bootstrap.ApplySkylight(true);
                for (int i = 0; i < 14; i++) cam.Render();
                skylightOpenLuma = Capture(rt, readback, Path.Combine(outDir, "02_skylight_open.png"));
                Debug.Log($"[WorldGI] M4 T4 SkylightOpen meanLuma={skylightOpenLuma:F4}");

                // Case 2b: Roof CLOSED, ONLY 3x3 doorway OPEN -> verify natural multi-bounce daylight scatter indoors!
                bootstrap.ApplySkylight(false);
                bootstrap.ApplyDoorway(true);
                for (int i = 0; i < 16; i++) cam.Render();
                double doorwayScatterLuma = Capture(rt, readback, Path.Combine(outDir, "02b_doorway_scatter.png"));
                Debug.Log($"[WorldGI] M4 T4a DoorwayScatter meanLuma={doorwayScatterLuma:F4}");
                if (doorwayScatterLuma < caveClosedLuma + 0.01)
                    throw new InvalidOperationException($"T4a Doorway response too weak ({doorwayScatterLuma:F4}).");

                // Case 3: Sealed Cornell Box with rectangular 3x2 pure-white WhiteLight ceiling panel (PBR Neutral -> symmetric Red/Blue GI bleed!)
                bootstrap.ApplyDoorway(false);
                bootstrap.ApplyStylePreset(0);
                bootstrap.ApplyTorch(true);
                for (int i = 0; i < 16; i++) cam.Render();
                torchStylizedLuma = Capture(rt, readback, Path.Combine(outDir, "03_torch_stylized.png"));
                Debug.Log($"[WorldGI] M4 CornellBoxWhiteLight meanLuma={torchStylizedLuma:F4}");

                // T5b: Translate six meters past the clipmap origin boundary while looking across the lit room.
                const int scrollFrames = 61;
                var scrollStart = new Vector3(caveCamPos.x, caveCamPos.y, -3.5f);
                var scrollRot = Quaternion.Euler(8f, 90f, 0f);
                cam.transform.SetPositionAndRotation(scrollStart, scrollRot);
                for (int i = 0; i < 12; i++) cam.Render();
                double previousLuma = Capture(rt, readback, Path.Combine(outDir, "05a_scroll_start.png"));
                maxScrollLumaJump = 0.0;
                for (int i = 1; i < scrollFrames; i++)
                {
                    cam.transform.position = scrollStart + Vector3.forward * (6f * i / (scrollFrames - 1));
                    cam.Render();
                    double luma = Capture(rt, readback, i == scrollFrames - 1 ? Path.Combine(outDir, "05b_scroll_end.png") : null);
                    maxScrollLumaJump = Math.Max(maxScrollLumaJump, Math.Abs(luma - previousLuma));
                    previousLuma = luma;
                }
                cam.transform.SetPositionAndRotation(caveCamPos, caveCamRot);
                Debug.Log($"[WorldGI] M4 T5b ClipmapScroll maxLumaJump={maxScrollLumaJump:F4}");

                // Case 3b: Remove all 6 WhiteLight ceiling blocks and verify room decays cleanly back to dark (no stuck radiance!).
                bootstrap.ApplyTorch(false);
                bootstrap.ApplyStylePreset(0);
                for (int i = 0; i < 12; i++) cam.Render();
                afterBreakLuma = Capture(rt, readback, Path.Combine(outDir, "03b_after_emissive_break.png"));
                LogDarkRoom("T4b AfterEmissiveBreak", afterBreakLuma);

                // Case 4: Outdoor chunked voxel sandbox vista (open doorway + Cornell light ON, PBR Neutral).
                bootstrap.ApplyStylePreset(0);
                bootstrap.ApplyDoorway(true);
                bootstrap.ApplyTorch(true);
                cam.transform.position = new Vector3(-6.0f, VoxelTerrainGenerator.CaveFloorY + 9.5f, -18.5f);
                cam.transform.rotation = Quaternion.Euler(18f, 24f, 0f);
                for (int i = 0; i < 12; i++) cam.Render();
                outdoorLuma = Capture(rt, readback, Path.Combine(outDir, "04_outdoor_sandbox_world.png"));
                Debug.Log($"[WorldGI] M4 OutdoorVoxelWorld meanLuma={outdoorLuma:F4}");
            }
            finally
            {
                cam.transform.position = caveCamPos;
                cam.transform.rotation = caveCamRot;
                cam.targetTexture = prevTarget;
                UnityEngine.Object.DestroyImmediate(readback);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }

            // Case 5: Measure pure standard URP Deferred 1080p GPU delta on the real 49-chunk voxel sandbox!
            double native1080Ms, full1080Ms;
            MeasurePureDeferred1080p(cam, settings, bootstrap, out native1080Ms, out full1080Ms);
            double deltaMs = full1080Ms - native1080Ms;
            Debug.Log($"[WorldGI] M4 ChunkedSandbox 1080p: Native={native1080Ms:F3} ms, WorldGI_Full={full1080Ms:F3} ms, Delta={deltaMs:+0.000;-0.000;0.000} ms");

            var sb = new StringBuilder();
            sb.AppendLine("# WorldGI M4 真实方块沙盒世界验证报告");
            sb.AppendLine();
            sb.AppendLine($"- 场景：`{SandboxScenePath}`（49 区块 112m×112m 多群系 LabPBR 方块沙盒 + 混合复杂 Mesh 道具，零静态烘焙）");
            sb.AppendLine($"- 远场通道：`ChunkVoxelSource`（Compute 直写）+ `MeshVoxelSource`（复杂道具光栅化）双源混合");
            sb.AppendLine($"- T3 封闭体素洞穴（室外强阳光、无室内灯）均值亮度：`{caveClosedLuma:F4}`（防漏光验证）");
            sb.AppendLine($"- T3b 封闭前墙均值亮度：`{frontWallLuma:F4}`");
            sb.AppendLine($"- T3c 逐块封堵门洞均值亮度：`{incrementalSealLuma:F4}`");
            sb.AppendLine($"- T5b 平移 6 米的最大相邻帧亮度阶跃：`{maxScrollLumaJump:F4}`");
            sb.AppendLine($"- T4 打开 11×11 天窗（14 帧多反弹收敛）均值亮度：`{skylightOpenLuma:F4}`（动态增幅 `{skylightOpenLuma / Math.Max(caveClosedLuma, 1e-4):F1}x`）");
            sb.AppendLine($"- 康奈尔盒白灯均值亮度：`{torchStylizedLuma:F4}`");
            sb.AppendLine($"- 户外多群系方块沙盒全景均值亮度：`{outdoorLuma:F4}`");
            sb.AppendLine($"- 真实方块沙盒 1080p URP Deferred 整帧 GPU 同步对照：原生 `{native1080Ms:F3} ms` vs WorldGI 全层（M1+M2+M3）`{full1080Ms:F3} ms`（增量 **`{deltaMs:+0.000;-0.000;0.000} ms`**）");
            File.WriteAllText(Path.Combine(outDir, "M4-Report.md"), sb.ToString(), Encoding.UTF8);

            RequireDarkRoom("T3", caveClosedLuma);
            RequireDarkRoom("T3b", frontWallLuma);
            RequireDarkRoom("T3c", incrementalSealLuma);
            RequireDarkRoom("T4b", afterBreakLuma);
            if (maxScrollLumaJump >= 0.015)
                throw new InvalidOperationException($"T5b Clipmap scroll jump too high ({maxScrollLumaJump:F4}).");
            if (skylightOpenLuma < caveClosedLuma * 1.4 + 0.01)
                throw new InvalidOperationException($"T4 Skylight open response too weak ({skylightOpenLuma:F4} vs {caveClosedLuma:F4}).");
            if (torchStylizedLuma < 0.32 || torchStylizedLuma > 0.45)
                throw new InvalidOperationException($"Cornell box white-light luminance outside the calibrated range ({torchStylizedLuma:F4}).");
            if (deltaMs > 5.0)
                throw new InvalidOperationException($"Sandbox 1080p GPU-synchronized overhead exceeds 5 ms ({deltaMs:F3} ms).");
            if (outdoorLuma < 0.05)
                throw new InvalidOperationException($"Outdoor voxel world rendered unexpectedly dark ({outdoorLuma:F4}).");

            Debug.Log("[WorldGI] WORLDGI_M4_SANDBOX_GPU_OK");
        }

        private static void LogDarkRoom(string test, double luma) =>
            Debug.Log($"[WorldGI] M4 {test} meanLuma={luma:F4}");

        private static void RequireDarkRoom(string test, double luma)
        {
            if (luma > 0.005)
                throw new InvalidOperationException($"{test} exceeded the sealed-room limit ({luma:F4} > 0.005).");
        }

        private static void MeasurePureDeferred1080p(Camera cam, WorldGiSettings settings, VoxelSandboxBootstrap bootstrap,
            out double nativeMs, out double fullMs)
        {
            bootstrap.ApplyStylePreset(0);
            bootstrap.ApplyDoorway(true);
            bootstrap.ApplySkylight(true);
            bootstrap.ApplyTorch(true);

            var rt = new RenderTexture(1920, 1080, 24, GraphicsFormat.R8G8B8A8_SRGB) { name = "WorldGI_M4_1080p" };
            rt.Create();
            var sync = new Texture2D(1, 1, TextureFormat.RGBA32, false, false);
            var prev = cam.targetTexture;
            cam.targetTexture = rt;
            try
            {
                double nativeFirst = BenchmarkMode(cam, settings, rt, sync, false);
                double fullFirst = BenchmarkMode(cam, settings, rt, sync, true);
                double fullSecond = BenchmarkMode(cam, settings, rt, sync, true);
                double nativeSecond = BenchmarkMode(cam, settings, rt, sync, false);
                nativeMs = (nativeFirst + nativeSecond) * 0.5;
                fullMs = (fullFirst + fullSecond) * 0.5;

                // The caller keeps using this camera after the benchmark in the final audit.
                settings.enabled = true;
                settings.enableFarField = true;
                settings.enableSpecularGi = true;
            }
            finally
            {
                cam.targetTexture = prev;
                UnityEngine.Object.DestroyImmediate(sync);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }
        }

        private static double BenchmarkMode(Camera cam, WorldGiSettings settings, RenderTexture rt, Texture2D sync, bool enabled)
        {
            settings.enabled = enabled;
            settings.enableFarField = enabled;
            settings.enableSpecularGi = enabled;
            settings.captureForwardOnlyAlbedo = false;

            for (int i = 0; i < 15; i++) cam.Render();
            SyncGpu(rt, sync);

            const int samples = 45;
            double[] times = new double[samples];
            var sw = new Stopwatch();
            for (int i = 0; i < samples; i++)
            {
                sw.Restart();
                // Include both propagation phases in every timing sample.
                cam.Render();
                SyncGpu(rt, sync);
                cam.Render();
                SyncGpu(rt, sync);
                sw.Stop();
                times[i] = sw.Elapsed.TotalMilliseconds * 0.5;
            }
            Array.Sort(times);
            return times[samples / 2];
        }

        private static void SyncGpu(RenderTexture rt, Texture2D sync)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            sync.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
            RenderTexture.active = prev;
        }

        private static double Capture(RenderTexture rt, Texture2D readback, string path)
        {
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            readback.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            RenderTexture.active = prev;
            if (path != null)
                File.WriteAllBytes(path, readback.EncodeToPNG());

            var px = readback.GetRawTextureData<Color32>();
            double sum = 0;
            for (int i = 0; i < px.Length; i++)
                sum += (0.2126 * px[i].r + 0.7152 * px[i].g + 0.0722 * px[i].b) / 255.0;
            return sum / px.Length;
        }

        private static Material CreateOrUpdateMat(string fileName, Shader shader, Color color, float smoothness, float metallic)
        {
            string path = MaterialDir + "/" + fileName;
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(shader);
                AssetDatabase.CreateAsset(mat, path);
            }
            else
            {
                mat.shader = shader;
            }
            mat.SetColor("_BaseColor", color);
            mat.SetFloat("_Smoothness", smoothness);
            mat.SetFloat("_Metallic", metallic);
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static VolumeProfile CreateOrUpdatePostProfile(string fileName)
        {
            string path = MaterialDir + "/" + fileName;
            var profile = AssetDatabase.LoadAssetAtPath<VolumeProfile>(path);
            if (profile == null)
            {
                profile = ScriptableObject.CreateInstance<VolumeProfile>();
                AssetDatabase.CreateAsset(profile, path);
            }

            if (!profile.TryGet(out Tonemapping tone))
                tone = profile.Add<Tonemapping>(true);
            tone.mode.Override(TonemappingMode.ACES);

            if (!profile.TryGet(out Bloom bloom))
                bloom = profile.Add<Bloom>(true);
            bloom.threshold.Override(1.25f);
            bloom.intensity.Override(0.15f);
            bloom.scatter.Override(0.60f);

            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssets();
            return profile;
        }

        private static Material CreateOrUpdateSkyMat(string fileName)
        {
            Shader skyShader = Shader.Find("Skybox/Procedural");
            if (skyShader == null) return null;
            string path = MaterialDir + "/" + fileName;
            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null)
            {
                mat = new Material(skyShader);
                AssetDatabase.CreateAsset(mat, path);
            }
            else
            {
                mat.shader = skyShader;
            }
            mat.SetFloat("_SunSize", 0.04f);
            mat.SetFloat("_AtmosphereThickness", 0.9f);
            mat.SetColor("_SkyTint", new Color(0.45f, 0.56f, 0.72f));
            mat.SetColor("_GroundColor", new Color(0.28f, 0.30f, 0.28f));
            mat.SetFloat("_Exposure", 1.15f);
            EditorUtility.SetDirty(mat);
            return mat;
        }

        private static int FindRendererIndex(UniversalRenderPipelineAsset pipeline, ScriptableRendererData target)
        {
            if (pipeline == null || target == null) return -1;
            var so = new SerializedObject(pipeline);
            var listProp = so.FindProperty("m_RendererDataList");
            if (listProp == null) return -1;
            for (int i = 0; i < listProp.arraySize; i++)
                if (listProp.GetArrayElementAtIndex(i).objectReferenceValue == target)
                    return i;
            return -1;
        }
    }
}

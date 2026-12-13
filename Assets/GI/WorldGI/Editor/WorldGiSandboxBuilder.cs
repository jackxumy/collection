using System;
using System.Collections.Generic;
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
            Material matGlossyStone = CreateOrUpdateMat("Sandbox_GlossyStone.mat", litShader, new Color(0.74f, 0.74f, 0.74f), 0.56f, 0.0f);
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

            // Complex Mesh props + glossy reflective pedestal inside the voxel cave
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
            urpCam.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            urpCam.antialiasingQuality = AntialiasingQuality.High;
            if (rendererIndex >= 0)
                urpCam.SetRenderer(rendererIndex);

            var giSettings = camGo.AddComponent<WorldGiSettings>();
            giSettings.nearRadius = 1.5f;
            giSettings.sliceCount = 2;
            giSettings.stepsPerSide = 4;
            giSettings.occlusionStrength = 0.42f;
            giSettings.nearBounceStrength = 0.28f; // Subtle local contact bounce so distance changes never shift brightness
            giSettings.enableFarField = true;
            giSettings.voxelBaseSize = 0.25f;
            giSettings.farFieldStrength = 1.12f;
            giSettings.metalBounceStrength = 3f;
            giSettings.farBounceDecay = 0.84f;
            giSettings.farSkyStrength = 2.0f;
            giSettings.overrideFarSkyColor = true;
            giSettings.farSkyColor = new Color(0.68f, 0.74f, 0.82f); // Natural daylight pale sky (prevents overly blue shadows on white tiles)
            giSettings.enableSpecularGi = true;
            giSettings.specularStrength = 0.95f;
            giSettings.ssrMinSmoothness = 0.35f;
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
            var newChecks = new List<(string test, bool passed, string evidence)>();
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

                // Case 2 (T4): Open full 11x11 roof via VoxelWorld.SetBlock (verify sunlight + red/blue color bleeding!)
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
                newChecks.Add(ReportCheck("T4a_DoorwayResponse", doorwayScatterLuma >= caveClosedLuma + 0.01,
                    $"openLuma={doorwayScatterLuma:F4}, sealedLuma={caveClosedLuma:F4}"));

                newChecks.Add(ReportCheck("T_DoorwayScatterRange", doorwayScatterLuma >= 0.04 && doorwayScatterLuma <= 0.12,
                    $"meanLuma={doorwayScatterLuma:F4}, expected=[0.04, 0.12]"));

                // Sample back-facing or occluded surfaces outside the doorway's direct beam.
                int room = VoxelTerrainGenerator.CaveHalfExtent;
                float sampleHeight = floorY + 3.15f;
                var redWall = new Vector3(1 - room, sampleHeight, 4.0f);
                var greenWall = new Vector3(room, sampleHeight, 4.0f);
                var rearWall = new Vector3(-2.0f, sampleHeight, room);
                Vector3 towardSun = -bootstrap.sunLight.transform.forward;
                double WallPatch(Vector3 point, Vector3 normal)
                {
                    if (Vector3.Dot(normal, towardSun) > 0.001f &&
                        !bootstrap.World.Raycast(new Ray(point + normal * 0.01f, towardSun), 80f, out _, out _))
                        throw new InvalidOperationException($"Doorway validation patch receives direct sunlight at {point}.");
                    return Luma(ProjectedColor(cam, readback, point, 12));
                }

                double redIndirect = WallPatch(redWall, Vector3.right);
                double greenIndirect = WallPatch(greenWall, Vector3.left);
                double rearIndirect = WallPatch(rearWall, Vector3.back);
                double indirectInteriorLuma = (redIndirect + greenIndirect + rearIndirect) / 3.0;
                newChecks.Add(ReportCheck("T_DoorwayIndirectInterior",
                    doorwayScatterLuma >= 0.035 && indirectInteriorLuma >= 0.015,
                    $"meanLuma={doorwayScatterLuma:F4}, indirectInteriorLuma={indirectInteriorLuma:F4}, " +
                    $"red={redIndirect:F4}, green={greenIndirect:F4}, rear={rearIndirect:F4}"));

                // Case 3: Sealed Cornell Box with rectangular 3x2 pure-white WhiteLight ceiling panel (PBR Neutral -> symmetric Red/Blue GI bleed!)
                bootstrap.ApplyDoorway(false);
                bootstrap.ApplyStylePreset(0);
                bootstrap.ApplyTorch(true);
                for (int i = 0; i < 16; i++) cam.Render();
                torchStylizedLuma = Capture(rt, readback, Path.Combine(outDir, "03_torch_stylized.png"));
                Debug.Log($"[WorldGI] M4 CornellBoxWhiteLight meanLuma={torchStylizedLuma:F4}");

                Quaternion savedRotation = cam.transform.rotation;
                cam.transform.rotation = Quaternion.Euler(-48f, 0f, 0f);
                CaptureLightingLayers(cam, settings, rt, readback, outDir, "03c_ceiling");
                cam.transform.rotation = savedRotation;
                for (int i = 0; i < 12; i++) cam.Render();
                newChecks.Add(ValidateMotionFlicker(cam, settings, rt, readback, outDir));
                newChecks.Add(ValidateMetalSphere(cam, rt, readback, outDir));
                newChecks.Add(ValidateWhiteTile(cam, settings, rt, readback, outDir));
                newChecks.Add(ValidateBlockEdit(cam, bootstrap.World, rt, readback));
                var wallEye = new Vector3(-3.7f, floorY + 3.0f, 0.2f);
                cam.transform.SetPositionAndRotation(wallEye,
                    Quaternion.LookRotation(new Vector3(-0.4f, floorY + 3.2f, 6f) - wallEye));
                CaptureLightingLayers(cam, settings, rt, readback, outDir, "03d_gold_wall");
                cam.transform.SetPositionAndRotation(caveCamPos, caveCamRot);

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
                CaptureLightingLayers(cam, settings, rt, readback, outDir, "04b_outdoor");
                newChecks.Add(ValidateFarShadow(cam, settings, rt, readback, outDir));
                int hillside = VoxelTerrainGenerator.SurfaceHeight(bootstrap.worldSeed, -20, -24);
                cam.transform.SetPositionAndRotation(new Vector3(-19.5f, hillside + 2.7f, -23.5f),
                    Quaternion.Euler(0f, -30f, 0f));
                CaptureLightingLayers(cam, settings, rt, readback, outDir, "08_hillside");
                // Pitch the same shaded hillside across the screen midpoint.
                Vector3 forest = FindShadedSlope(bootstrap);
                cam.transform.SetPositionAndRotation(forest, Quaternion.Euler(-8f, 180f, 0f));
                CaptureLightingLayers(cam, settings, rt, readback, outDir, "09_forest");
                cam.transform.rotation = Quaternion.Euler(12f, 180f, 0f);
                CaptureLightingLayers(cam, settings, rt, readback, outDir, "10_forest_pitch");
                // Move along the viewing axis with a fixed FOV. Compare the same
                // world-space shadow patches, not identical screen coordinates.
                cam.transform.rotation = Quaternion.Euler(0f, 180f, 0f);
                var patches = new List<Vector3>();
                Vector3 distant = forest + Vector3.forward * 6f;
                for (int x = -6; x <= 6; ++x)
                for (int y = -3; y <= 5; ++y)
                {
                    Vector3 target = forest + new Vector3(x, y, -10);
                    if (!bootstrap.World.Raycast(new Ray(forest, target - forest), 18f, out var hit, out var air)
                        || air - hit != Vector3Int.forward || !VoxelBlockCatalog.Solid(bootstrap.World.GetBlock(hit)))
                        continue;
                    Vector3 p = (Vector3)hit + new Vector3(0.5f, 0.5f, 1f);
                    if (patches.Contains(p) || forest.z - p.z < 5) continue;
                    bool Visible(Vector3 eye)
                    {
                        cam.transform.position = eye;
                        Vector3 uv = cam.WorldToViewportPoint(p);
                        return uv.x > .05f && uv.x < .95f && uv.y > .05f && uv.y < .95f &&
                            bootstrap.World.Raycast(new Ray(eye, p - eye), 30, out var h, out _) && h == hit;
                    }
                    if (Visible(forest) && Visible(distant)) patches.Add(p);
                }
                foreach (var view in new[] { WorldGiSettings.DebugView.None, WorldGiSettings.DebugView.FarField })
                {
                    double[] Measure(Vector3 eye, string label)
                    {
                        cam.transform.position = eye;
                        settings.debugView = view;
                        for (int i = 0; i < 20; i++) cam.Render();
                        Capture(rt, readback, Path.Combine(outDir, $"{label}_{view}.png"));
                        return patches.ConvertAll(p => Luma(ProjectedColor(cam, readback, p,
                            Mathf.Max(1, Mathf.RoundToInt(65f / (eye.z - p.z)))))).ToArray();
                    }
                    var near = Measure(forest, "11_slope_near");
                    var far = Measure(distant, "12_slope_far");
                    double delta = 0, peak = 0;
                    for (int i = 0; i < near.Length; ++i)
                    {
                        double diff = Math.Abs(near[i] - far[i]);
                        delta += diff;
                        peak = Math.Max(peak, diff);
                    }
                    Debug.Log($"[WorldGI] Distance {view} patches={near.Length} mean={delta / Math.Max(1, near.Length):F5} peak={peak:F5}");
                }
                settings.debugView = WorldGiSettings.DebugView.None;
                newChecks.Add(CaptureCanopyLamp(cam, bootstrap.World, rt, readback, outDir));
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
            sb.AppendLine($"- 远场通道：`MeshVoxelSource`");
            sb.AppendLine($"- T3 封闭体素洞穴（室外强阳光、无室内灯）均值亮度：`{caveClosedLuma:F4}`（防漏光验证）");
            sb.AppendLine($"- T3b 封闭前墙均值亮度：`{frontWallLuma:F4}`");
            sb.AppendLine($"- T3c 逐块封堵门洞均值亮度：`{incrementalSealLuma:F4}`");
            sb.AppendLine($"- T5b 平移 6 米的最大相邻帧亮度阶跃：`{maxScrollLumaJump:F4}`");
            sb.AppendLine($"- T4 打开 11×11 天窗（14 帧多反弹收敛）均值亮度：`{skylightOpenLuma:F4}`（动态增幅 `{skylightOpenLuma / Math.Max(caveClosedLuma, 1e-4):F1}x`）");
            sb.AppendLine($"- 康奈尔盒白灯均值亮度：`{torchStylizedLuma:F4}`");
            sb.AppendLine($"- 户外多群系方块沙盒全景均值亮度：`{outdoorLuma:F4}`");
            sb.AppendLine($"- 真实方块沙盒 1080p URP Deferred 整帧 GPU 同步对照：原生 `{native1080Ms:F3} ms` vs WorldGI 全层（M1+M2+M3）`{full1080Ms:F3} ms`（增量 **`{deltaMs:+0.000;-0.000;0.000} ms`**）");
            foreach (var check in newChecks)
                sb.AppendLine($"- {check.test}: {(check.passed ? "PASS" : "FAIL")}, {check.evidence}");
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
            if (deltaMs > 3.5)
                throw new InvalidOperationException($"Sandbox 1080p GPU-synchronized overhead exceeds 3.5 ms ({deltaMs:F3} ms).");
            if (outdoorLuma < 0.05)
                throw new InvalidOperationException($"Outdoor voxel world rendered unexpectedly dark ({outdoorLuma:F4}).");

            foreach (var check in newChecks)
                if (!check.passed)
                    throw new InvalidOperationException($"{check.test}: {check.evidence}");

            Debug.Log("[WorldGI] WORLDGI_M4_SANDBOX_GPU_OK");
        }

        private static (string, bool, string) ValidateMotionFlicker(Camera cam, WorldGiSettings settings,
            RenderTexture rt, Texture2D readback, string output)
        {
            Vector3 position = cam.transform.position;
            Quaternion rotation = cam.transform.rotation;
            var debugView = settings.debugView;
            try
            {
                // Compare frames taken at the same pose after approaching from opposite sides.
                // This measures render instability without counting camera parallax as flicker.
                double Measure(WorldGiSettings.DebugView view)
                {
                    settings.debugView = view;
                    double squaredError = 0;
                    int samples = 0;
                    Color32[] previous = null;
                    for (int frame = 0; frame < 18; frame++)
                    {
                        float side = (frame & 1) == 0 ? -1f : 1f;
                        cam.transform.SetPositionAndRotation(position + rotation * Vector3.right * (side * 0.10f),
                            rotation * Quaternion.Euler(0f, side * 2f, 0f));
                        cam.Render();
                        cam.transform.SetPositionAndRotation(position, rotation);
                        cam.Render();
                        string samplePath = frame >= 16 ? Path.Combine(output, $"motion_{view}_{frame}.png") : null;
                        Capture(rt, readback, samplePath);
                        var current = readback.GetPixels32();
                        if (frame > 3)
                        {
                            for (int y = rt.height / 8; y < rt.height * 7 / 8; y += 2)
                            for (int x = rt.width / 8; x < rt.width * 7 / 8; x += 2)
                            {
                                int index = y * rt.width + x;
                                double difference = Luma(current[index]) - Luma(previous[index]);
                                squaredError += difference * difference;
                                samples++;
                            }
                        }
                        previous = current;
                    }
                    return Math.Sqrt(squaredError / samples);
                }

                double diffuse = Measure(WorldGiSettings.DebugView.FarField);
                double specular = Measure(WorldGiSettings.DebugView.Specular);
                double composite = Measure(WorldGiSettings.DebugView.None);
                return ReportCheck("T_MotionFlicker", diffuse < 0.007 && specular < 0.018 && composite < 0.008,
                    $"samePoseFarRms={diffuse:F5}, samePoseSpecularRms={specular:F5}, samePoseCompositeRms={composite:F5}");
            }
            finally
            {
                settings.debugView = debugView;
                cam.transform.SetPositionAndRotation(position, rotation);
            }
        }

        private static (string, bool, string) ValidateMetalSphere(Camera cam, RenderTexture rt, Texture2D readback, string output)
        {
            Transform sphere = GameObject.Find("MetallicSphere").transform;
            Vector3 savedPosition = cam.transform.position;
            Quaternion savedRotation = cam.transform.rotation;
            try
            {
                Vector3 focus = sphere.position - Vector3.up * 0.22f;
                Vector3 position = focus + new Vector3(0.06f, 0.35f, -2.15f);
                cam.transform.SetPositionAndRotation(position, Quaternion.LookRotation(focus - position));
                for (int i = 0; i < 24; i++) cam.Render();
                Capture(rt, readback, Path.Combine(output, "06_sphere_closeup.png"));
                Bounds bounds = sphere.GetComponent<Renderer>().bounds;
                Ray aim = cam.ViewportPointToRay(new Vector3(0.5f, 0.5f));
                bool framed = bounds.IntersectRay(aim);
                double lowerLuma = Luma(ProjectedColor(cam, readback, sphere.position + new Vector3(0f, -0.3f, -0.6f), 8));
                return ReportCheck("T_MetalSphereCloseUp", framed && lowerLuma >= 0.10, $"lowerLuma={lowerLuma:F4}, minimum=0.10");
            }
            finally
            {
                cam.transform.SetPositionAndRotation(savedPosition, savedRotation);
            }
        }

        private static (string, bool, string) ValidateWhiteTile(Camera cam, WorldGiSettings settings,
            RenderTexture rt, Texture2D readback, string output)
        {
            Vector3 savedPosition = cam.transform.position;
            Quaternion savedRotation = cam.transform.rotation;
            var savedView = settings.debugView;
            try
            {
                float tileY = VoxelTerrainGenerator.CaveFloorY + 1f;
                cam.transform.SetPositionAndRotation(new Vector3(0.5f, tileY + 0.85f, -4.8f), Quaternion.Euler(7f, 0f, 0f));
                for (int i = 0; i < 24; i++) cam.Render();
                settings.debugView = WorldGiSettings.DebugView.Specular;
                cam.Render();
                Capture(rt, readback, Path.Combine(output, "06b_white_tile_specular.png"));

                Vector3 leftPoint = new Vector3(-2.5f, tileY, -0.5f);
                Vector3 rightPoint = new Vector3(3.5f, tileY, -0.5f);
                Color left = ProjectedColor(cam, readback, leftPoint, 12).linear;
                Color right = ProjectedColor(cam, readback, rightPoint, 12).linear;
                double meanSpec = (Luma(left) + Luma(right)) * 0.5;
                float redExcess = left.r - left.g;
                float greenExcess = right.g - right.r;
                return ReportCheck("T_WhiteTileReflection", meanSpec > 0.02 && redExcess > 0 && greenExcess > 0,
                    $"meanSpec={meanSpec:F4}, leftR-G={redExcess:F4}, rightG-R={greenExcess:F4}");
            }
            finally
            {
                settings.debugView = savedView;
                cam.transform.SetPositionAndRotation(savedPosition, savedRotation);
            }
        }

        private static (string, bool, string) ValidateBlockEdit(Camera cam, VoxelWorld world,
            RenderTexture rt, Texture2D readback)
        {
            var positions = new Vector3Int[9];
            var previous = new Block[9];
            int floor = VoxelTerrainGenerator.CaveFloorY;
            for (int i = 0; i < positions.Length; i++)
            {
                positions[i] = new Vector3Int(i % 3 - 4, floor + 1 + i / 3, 0);
                previous[i] = world.GetBlock(positions[i]);
            }

            Vector3 savedPosition = cam.transform.position;
            Quaternion savedRotation = cam.transform.rotation;
            cam.transform.SetPositionAndRotation(new Vector3(0.5f, floor + 2.25f, -4.8f), Quaternion.Euler(13f, 0f, 0f));
            Vector3 floorPatch = new Vector3(-2.5f, floor + 1f, -1.25f);
            for (int i = 0; i < 24; i++) cam.Render();
            Capture(rt, readback, null);
            double before = Luma(ProjectedColor(cam, readback, floorPatch, 12));
            var samples = new double[31];
            try
            {
                foreach (var position in positions)
                    if (!world.SetBlock(position, Block.StoneBricks))
                        throw new InvalidOperationException($"Could not place the test wall at {position}.");

                for (int frame = 1; frame <= 30; frame++)
                {
                    cam.Render();
                    if (frame != 1 && frame != 3 && frame != 4 && frame != 6 && frame != 8 && frame != 30)
                        continue;
                    Capture(rt, readback, null);
                    samples[frame] = Luma(ProjectedColor(cam, readback, floorPatch, 12));
                }
            }
            finally
            {
                for (int i = 0; i < positions.Length; i++)
                    world.SetBlock(positions[i], previous[i]);
                cam.transform.SetPositionAndRotation(savedPosition, savedRotation);
            }

            double signal = Math.Abs(before - samples[30]);
            double Convergence(int frame) => 1.0 - Math.Abs(samples[frame] - samples[30]) / Math.Max(1e-5, signal);
            bool noBlackFlash = samples[1] >= Math.Min(before, samples[30]) - 0.005;
            bool passed = signal >= 0.01 && noBlackFlash && Convergence(4) >= 0.85 && Convergence(8) >= 0.95;
            return ReportCheck("T_BlockEditConvergence", passed,
                $"before={before:F4}, f1={samples[1]:F4}, f3={samples[3]:F4}, f4={samples[4]:F4}, " +
                $"f6={samples[6]:F4}, f8={samples[8]:F4}, f30={samples[30]:F4}, " +
                $"convergence4={Convergence(4):P1}, convergence8={Convergence(8):P1}, noBlackFlash={noBlackFlash}");
        }

        private static (string, bool, string) CaptureCanopyLamp(Camera cam, VoxelWorld world, RenderTexture rt, Texture2D readback, string output)
        {
            var saved = new Dictionary<Vector3Int, Block>();
            var lamp = new Vector3Int(0, VoxelTerrainGenerator.CaveFloorY + 1, -12);
            void Place(Vector3Int p, Block b)
            {
                if (!saved.ContainsKey(p)) saved.Add(p, world.GetBlock(p));
                world.SetBlock(p, b);
            }
            try
            {
                for (int x = -4; x <= 4; ++x)
                for (int z = -6; z <= 3; ++z)
                {
                    Place(lamp + new Vector3Int(x, -1, z), Block.Grass);
                    for (int y = 4; y <= 6; ++y)
                        Place(lamp + new Vector3Int(x, y, z), Block.Leaves);
                }
                Vector3 centre = (Vector3)lamp + Vector3.one * 0.5f;
                var unlit = new double[4];
                double minGain = double.MaxValue;
                foreach (bool lit in new[] { false, true })
                {
                    cam.transform.SetPositionAndRotation(centre + new Vector3(0, 2.6f, -3.5f),
                        Quaternion.LookRotation(new Vector3(0, -2.9f, 3.5f)));
                    if (lit) Place(lamp, Block.WhiteLight);
                    for (int i = 0; i < 20; i++) cam.Render();
                    Capture(rt, readback, Path.Combine(output, lit ? "14_lamp.png" : "13_canopy.png"));
                    // A second, steep view keeps the rear probe clear of the top of the lamp.
                    cam.transform.SetPositionAndRotation(centre + new Vector3(0, 3.1f, -0.2f),
                        Quaternion.LookRotation(new Vector3(0, -3.6f, 0.2f)));
                    for (int i = 0; i < 5; i++) cam.Render();
                    Capture(rt, readback, Path.Combine(output, lit ? "14b_lamp_top.png" : "13b_canopy_top.png"));
                    double Side(Vector3 d) => Luma(ProjectedColor(cam, readback, centre + d * 1.5f - Vector3.up * 0.5f, 8));
                    var probes = new[] { Side(Vector3.back), Side(Vector3.forward), Side(Vector3.left), Side(Vector3.right) };
                    if (!lit) unlit = probes;
                    else for (int i = 0; i < probes.Length; ++i)
                        minGain = Math.Min(minGain, probes[i] - unlit[i]);
                    Debug.Log($"[WorldGI] Canopy lit={lit} front={Side(Vector3.back):F4} rear={Side(Vector3.forward):F4} left={Side(Vector3.left):F4} right={Side(Vector3.right):F4}");
                }
                return ReportCheck("T_CanopyLamp", minGain > 0.02 && Math.Min(unlit[2], unlit[3]) > 0.12,
                    $"minFourSideGain={minGain:F4}, leftShade={unlit[2]:F4}, rightShade={unlit[3]:F4}");
            }
            finally
            {
                foreach (var pair in saved) world.SetBlock(pair.Key, pair.Value);
            }
        }

        private static Vector3 FindShadedSlope(VoxelSandboxBootstrap bootstrap)
        {
            Vector3 best = new Vector3(-19.5f, 45f, 25.5f);
            int bestScore = int.MinValue;
            int seed = bootstrap.worldSeed;
            for (int z = 38; z >= -18; z -= 2)
            for (int x = -36; x <= 36; x += 2)
            {
                if (Mathf.Abs(x) < 14) continue;
                int y = VoxelTerrainGenerator.SurfaceHeight(seed, x, z);
                if (y <= VoxelChunkData.SeaLevel) continue;
                var eye = new Vector3(x + 0.5f, y + 2.7f, z + 0.5f);
                if (bootstrap.World.Raycast(new Ray(eye, Vector3.back), 5f, out _, out _)) continue;
                int score = 0;
                for (int dx = -6; dx <= 6; dx += 3)
                {
                    int h = VoxelTerrainGenerator.SurfaceHeight(seed, x + dx, z - 12);
                    score -= Mathf.Abs(h - y - 5);
                    var biome = VoxelTerrainGenerator.BiomeAt(seed, x + dx, z - 12, h);
                    if (biome == Biome.Forest || biome == Biome.BirchForest) score += 4;
                }
                if (score <= bestScore) continue;
                best = eye;
                bestScore = score;
            }
            Debug.Log($"[WorldGI] Shaded slope camera {best}");
            return best;
        }

        private static void CaptureLightingLayers(Camera cam, WorldGiSettings settings,
            RenderTexture rt, Texture2D readback, string output, string prefix)
        {
            var saved = settings.debugView;
            try
            {
                for (int i = 0; i < 16; ++i) cam.Render();
                foreach (var view in new[] { WorldGiSettings.DebugView.None,
                    WorldGiSettings.DebugView.FarField, WorldGiSettings.DebugView.Specular,
                    WorldGiSettings.DebugView.NearBounce })
                {
                    settings.debugView = view;
                    cam.Render();
                    Capture(rt, readback, Path.Combine(output, $"{prefix}_{view}.png"));
                }
            }
            finally { settings.debugView = saved; }
        }

        private static (string, bool, string) ValidateFarShadow(Camera cam, WorldGiSettings settings,
            RenderTexture rt, Texture2D readback, string output)
        {
            // A subpixel translation over a level-2 scroll boundary exposes changes
            // from clipmap placement while keeping the 80 m terrain view aligned.
            float outerScrollStep = settings.voxelBaseSize * 32f;
            float boundary = Mathf.Round(-40f / outerScrollStep) * outerScrollStep;
            var start = new Vector3(0.5f, VoxelTerrainGenerator.CaveFloorY + 20f, boundary);
            cam.transform.SetPositionAndRotation(start - Vector3.forward * 0.001f, Quaternion.Euler(12f, 0f, 0f));
            for (int i = 0; i < 24; i++) cam.Render();
            double vistaLuma = Capture(rt, readback, Path.Combine(output, "07_far_shadow_vista.png"));
            double[] before = VistaBands(readback);
            cam.transform.position = start + Vector3.forward * 0.001f;
            cam.Render();
            Capture(rt, readback, null);
            double[] after = VistaBands(readback);
            double jump = 0;
            for (int i = 0; i < before.Length; i++)
                jump = Math.Max(jump, Math.Abs(after[i] - before[i]));
            return ReportCheck("T_FarShadowContinuity", vistaLuma > 0.05 && jump < 0.015,
                $"vistaMeanLuma={vistaLuma:F4}, maxBandLumaJump={jump:F4}");
        }

        private static double[] VistaBands(Texture2D readback)
        {
            const int bands = 8;
            int rows = readback.height / (bands * 2);
            var samples = readback.GetRawTextureData<Color32>();
            var means = new double[bands];
            for (int band = 0; band < bands; band++)
            {
                for (int y = band * rows; y < (band + 1) * rows; y++)
                    for (int x = readback.width / 4; x < 3 * readback.width / 4; x++)
                        means[band] += Luma(samples[y * readback.width + x]);
                means[band] /= rows * (readback.width / 2);
            }
            return means;
        }

        private static Color ProjectedColor(Camera cam, Texture2D readback, Vector3 point, int radius)
        {
            Vector3 center = cam.WorldToViewportPoint(point);
            int cx = Mathf.RoundToInt(center.x * readback.width);
            int cy = Mathf.RoundToInt(center.y * readback.height);
            if (center.z <= 0 || cx < radius || cy < radius ||
                cx >= readback.width - radius || cy >= readback.height - radius)
                throw new InvalidOperationException($"Validation patch at {point} is outside the camera image.");

            var pixels = readback.GetRawTextureData<Color32>();
            Color sum = Color.clear;
            for (int y = cy - radius; y <= cy + radius; y++)
                for (int x = cx - radius; x <= cx + radius; x++)
                    sum += (Color)pixels[y * readback.width + x];
            int width = 2 * radius + 1;
            return sum / (width * width);
        }

        private static double Luma(Color color) => 0.2126 * color.r + 0.7152 * color.g + 0.0722 * color.b;

        private static (string, bool, string) ReportCheck(string test, bool passed, string evidence)
        {
            Debug.Log($"[WorldGI] {test} {(passed ? "PASS" : "FAIL")}: {evidence}");
            return (test, passed, evidence);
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

            // Clean any null/broken sub-asset references before adding components.
            profile.components.RemoveAll(c => c == null);

            if (!profile.TryGet(out Tonemapping tone))
            {
                tone = profile.Add<Tonemapping>(true);
                AssetDatabase.AddObjectToAsset(tone, profile);
            }
            tone.mode.Override(TonemappingMode.ACES);

            if (!profile.TryGet(out Bloom bloom))
            {
                bloom = profile.Add<Bloom>(true);
                AssetDatabase.AddObjectToAsset(bloom, profile);
            }
            bloom.threshold.Override(1.25f);
            bloom.intensity.Override(0.12f);
            bloom.scatter.Override(0.55f);

            EditorUtility.SetDirty(tone);
            EditorUtility.SetDirty(bloom);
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

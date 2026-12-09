using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI.Editor
{
    public static class WorldGiSetupUtility
    {
        private const string TargetRendererPath = "Assets/Settings/URP-WorldGI-Deferred.asset";
        private const string PipelineAssetPath = "Assets/Settings/URP-HighFidelity.asset";

        private const string HiZPath = "Assets/GI/WorldGI/Core/Shaders/WorldGiHiZ.compute";
        private const string SsilvbPath = "Assets/GI/WorldGI/NearField/Shaders/WorldGiSsilvb.compute";
        private const string TemporalPath = "Assets/GI/WorldGI/NearField/Shaders/WorldGiTemporal.compute";
        private const string CompositePath = "Assets/GI/WorldGI/Integration/WorldGiComposite.shader";

        private const string VoxelizePath = "Assets/GI/WorldGI/FarField/Shaders/WorldGiVoxelize.shader";
        private const string VoxelizeChunkPath = "Assets/GI/WorldGI/FarField/Shaders/WorldGiVoxelizeChunk.compute";
        private const string InjectLightPath = "Assets/GI/WorldGI/FarField/Shaders/WorldGiInjectLight.compute";
        private const string PropagatePath = "Assets/GI/WorldGI/FarField/Shaders/WorldGiPropagate.compute";
        private const string FarTracePath = "Assets/GI/WorldGI/FarField/Shaders/WorldGiFarTrace.compute";
        private const string SsrPath = "Assets/GI/WorldGI/Specular/Shaders/WorldGiSsr.compute";

        [MenuItem("Tools/WorldGI/Create or Update Deferred Renderer")]
        public static UniversalRendererData CreateOrUpdateDeferredRenderer()
        {
            var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(TargetRendererPath);
            if (rendererData == null)
            {
                rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
                rendererData.renderingMode = RenderingMode.Deferred;
                AssetDatabase.CreateAsset(rendererData, TargetRendererPath);
            }

            if (rendererData == null)
            {
                Debug.LogError("[WorldGI] Failed to create or load " + TargetRendererPath);
                return null;
            }

            rendererData.renderingMode = RenderingMode.Deferred;

            WorldGiRendererFeature feature = null;
            var so = new SerializedObject(rendererData);
            var featuresProp = so.FindProperty("m_RendererFeatures");
            var mapProp = so.FindProperty("m_RendererFeatureMap");

            for (int i = featuresProp.arraySize - 1; i >= 0; i--)
            {
                var obj = featuresProp.GetArrayElementAtIndex(i).objectReferenceValue;
                if (obj is WorldGiRendererFeature existing)
                {
                    feature = existing;
                }
                else if (obj != null && obj.GetType().Name == "EnhancedGiFeature")
                {
                    featuresProp.DeleteArrayElementAtIndex(i);
                    if (mapProp != null && i < mapProp.arraySize)
                        mapProp.DeleteArrayElementAtIndex(i);
                    UnityEngine.Object.DestroyImmediate(obj, true);
                }
            }

            if (feature == null)
            {
                feature = ScriptableObject.CreateInstance<WorldGiRendererFeature>();
                feature.name = "WorldGI";
                AssetDatabase.AddObjectToAsset(feature, rendererData);
                int idx = featuresProp.arraySize;
                featuresProp.InsertArrayElementAtIndex(idx);
                featuresProp.GetArrayElementAtIndex(idx).objectReferenceValue = feature;
            }

            so.ApplyModifiedPropertiesWithoutUndo();

            var featureSo = new SerializedObject(feature);
            featureSo.FindProperty("hizCompute").objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(HiZPath);
            featureSo.FindProperty("ssilvbCompute").objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(SsilvbPath);
            featureSo.FindProperty("temporalCompute").objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(TemporalPath);
            featureSo.FindProperty("compositeShader").objectReferenceValue = AssetDatabase.LoadAssetAtPath<Shader>(CompositePath);
            featureSo.FindProperty("voxelizeShader").objectReferenceValue = AssetDatabase.LoadAssetAtPath<Shader>(VoxelizePath);
            var chunkProp = featureSo.FindProperty("voxelizeChunkCompute");
            if (chunkProp != null)
                chunkProp.objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(VoxelizeChunkPath);
            featureSo.FindProperty("injectLightCompute").objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(InjectLightPath);
            featureSo.FindProperty("propagateCompute").objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(PropagatePath);
            featureSo.FindProperty("farTraceCompute").objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(FarTracePath);
            featureSo.FindProperty("ssrCompute").objectReferenceValue = AssetDatabase.LoadAssetAtPath<ComputeShader>(SsrPath);
            featureSo.FindProperty("deferredRenderer").boolValue = true;
            featureSo.ApplyModifiedPropertiesWithoutUndo();

            EditorUtility.SetDirty(feature);
            EditorUtility.SetDirty(rendererData);

            int rendererIndex = EnsureRegisteredInPipeline(PipelineAssetPath, rendererData);
            AssetDatabase.SaveAssets();
            Debug.Log($"[WorldGI] Deferred renderer ready at {TargetRendererPath} (URP-HighFidelity index = {rendererIndex}).");
            return rendererData;
        }

        [MenuItem("Tools/WorldGI/Switch Active Scene MainCamera to WorldGI")]
        public static void SwitchActiveCameraToWorldGi()
        {
            var rendererData = CreateOrUpdateDeferredRenderer();
            if (rendererData == null)
                return;

            var camera = Camera.main;
            if (camera == null)
            {
                Debug.LogError("[WorldGI] No MainCamera found in active scene.");
                return;
            }

            if (camera.GetComponent("DynamicGlobalIllumination") is Behaviour legacyDyn)
                legacyDyn.enabled = false;
            if (camera.GetComponent("EnhancedGiCamera") is Behaviour legacyEnh)
                legacyEnh.enabled = false;

            if (!camera.TryGetComponent(out WorldGiSettings settings))
                settings = camera.gameObject.AddComponent<WorldGiSettings>();
            settings.enabled = true;

            if (!camera.TryGetComponent(out WorldGiDebugPanel panel))
                panel = camera.gameObject.AddComponent<WorldGiDebugPanel>();
            panel.enabled = true;

            int idx = EnsureRegisteredInPipeline(PipelineAssetPath, rendererData);
            if (idx >= 0)
            {
                var urpCam = camera.GetUniversalAdditionalCameraData();
                urpCam.SetRenderer(idx);
                EditorUtility.SetDirty(urpCam);
            }

            EditorSceneManager.MarkSceneDirty(camera.gameObject.scene);
            Debug.Log($"[WorldGI] MainCamera '{camera.name}' switched to WorldGI (renderer index {idx}).");
        }

        public static void BatchValidateM0M1()
        {
            var rendererData = CreateOrUpdateDeferredRenderer();
            if (rendererData == null)
                throw new InvalidOperationException("Failed to create URP-WorldGI-Deferred.asset");

            ValidateAllShaders();
            Debug.Log("[WorldGI] BatchValidateM0M1 PASSED.");
        }

        public static void BatchValidateM2Gpu()
        {
            var rendererData = CreateOrUpdateDeferredRenderer();
            if (rendererData == null)
                throw new InvalidOperationException("Failed to create URP-WorldGI-Deferred.asset");

            ValidateAllShaders();

            // Open GIScene without saving modifications back to disk.
            EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity", OpenSceneMode.Single);
            var camera = Camera.main;
            if (camera == null)
                throw new InvalidOperationException("No MainCamera found in GIScene.unity");

            if (camera.GetComponent("DynamicGlobalIllumination") is Behaviour legacyDyn)
                legacyDyn.enabled = false;
            if (camera.GetComponent("EnhancedGiCamera") is Behaviour legacyEnh)
                legacyEnh.enabled = false;

            if (!camera.TryGetComponent(out WorldGiSettings settings))
                settings = camera.gameObject.AddComponent<WorldGiSettings>();
            settings.enabled = true;
            settings.enableFarField = true;
            settings.voxelBaseSize = 0.25f;
            settings.farFieldStrength = 1.0f;
            settings.enableSpecularGi = true;
            settings.specularStrength = 0.85f;

            int idx = EnsureRegisteredInPipeline(PipelineAssetPath, rendererData);
            var urpCam = camera.GetUniversalAdditionalCameraData();
            urpCam.SetRenderer(idx);

            const int width = 960;
            const int height = 540;
            string outDir = Path.GetFullPath("Artifacts/WorldGI-M2");
            Directory.CreateDirectory(outDir);

            var rt = new RenderTexture(width, height, 24, GraphicsFormat.R8G8B8A8_SRGB)
            {
                name = "WorldGI_ValidationRT"
            };
            rt.Create();
            var readback = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            var prevTarget = camera.targetTexture;
            camera.targetTexture = rt;

            try
            {
                // Warm up 8 frames so temporal history and multi-bounce voxel propagation converge.
                settings.debugView = WorldGiSettings.DebugView.None;
                for (int f = 0; f < 8; f++)
                    camera.Render();

                CaptureAndCheck(camera, settings, rt, readback, WorldGiSettings.DebugView.None, Path.Combine(outDir, "01_lighting.png"), 0.02f);
                CaptureAndCheck(camera, settings, rt, readback, WorldGiSettings.DebugView.Visibility, Path.Combine(outDir, "02_visibility.png"), 0.10f);
                CaptureAndCheck(camera, settings, rt, readback, WorldGiSettings.DebugView.NearBounce, Path.Combine(outDir, "03_near_bounce.png"), 0.002f);
                CaptureAndCheck(camera, settings, rt, readback, WorldGiSettings.DebugView.FarField, Path.Combine(outDir, "04_far_field.png"), 0.005f);
                CaptureAndCheck(camera, settings, rt, readback, WorldGiSettings.DebugView.BentNormal, Path.Combine(outDir, "05_bent_normal.png"), 0.10f);
                CaptureAndCheck(camera, settings, rt, readback, WorldGiSettings.DebugView.Specular, Path.Combine(outDir, "06_specular.png"), 0.01f);
            }
            finally
            {
                camera.targetTexture = prevTarget;
                UnityEngine.Object.DestroyImmediate(readback);
                rt.Release();
                UnityEngine.Object.DestroyImmediate(rt);
            }

            Debug.Log("[WorldGI] WORLDGI_M3_GPU_VALIDATION_OK");
        }

        private static void CaptureAndCheck(
            Camera camera,
            WorldGiSettings settings,
            RenderTexture rt,
            Texture2D readback,
            WorldGiSettings.DebugView view,
            string filePath,
            float minExpectedMean)
        {
            settings.debugView = view;
            camera.Render();

            var prevActive = RenderTexture.active;
            RenderTexture.active = rt;
            readback.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            readback.Apply(false, false);
            RenderTexture.active = prevActive;

            File.WriteAllBytes(filePath, readback.EncodeToPNG());

            Color32[] pixels = readback.GetPixels32();
            double lumaSum = 0;
            int nonZero = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                var p = pixels[i];
                double l = (0.2126 * p.r + 0.7152 * p.g + 0.0722 * p.b) / 255.0;
                lumaSum += l;
                if (p.r > 2 || p.g > 2 || p.b > 2)
                    nonZero++;
            }

            double mean = lumaSum / pixels.Length;
            double coverage = (double)nonZero / pixels.Length;
            Debug.Log($"[WorldGI] View={view}: meanLuma={mean:F4}, nonZeroRatio={coverage:P1}, saved={filePath}");

            if (mean < minExpectedMean)
                throw new InvalidOperationException($"WorldGI view {view} produced unexpectedly dark output (meanLuma={mean:F4} < {minExpectedMean:F4}).");
        }

        private static void ValidateAllShaders()
        {
            var hiz = AssetDatabase.LoadAssetAtPath<ComputeShader>(HiZPath);
            var ssilvb = AssetDatabase.LoadAssetAtPath<ComputeShader>(SsilvbPath);
            var temporal = AssetDatabase.LoadAssetAtPath<ComputeShader>(TemporalPath);
            var composite = AssetDatabase.LoadAssetAtPath<Shader>(CompositePath);
            var voxelize = AssetDatabase.LoadAssetAtPath<Shader>(VoxelizePath);
            var voxelizeChunk = AssetDatabase.LoadAssetAtPath<ComputeShader>(VoxelizeChunkPath);
            var inject = AssetDatabase.LoadAssetAtPath<ComputeShader>(InjectLightPath);
            var propagate = AssetDatabase.LoadAssetAtPath<ComputeShader>(PropagatePath);
            var farTrace = AssetDatabase.LoadAssetAtPath<ComputeShader>(FarTracePath);
            var ssr = AssetDatabase.LoadAssetAtPath<ComputeShader>(SsrPath);

            if (!hiz || !hiz.HasKernel("BuildHiZ4Mips"))
                throw new InvalidOperationException("WorldGiHiZ.compute missing or failed to compile.");
            if (!ssilvb || !ssilvb.HasKernel("ComputeSsilvb"))
                throw new InvalidOperationException("WorldGiSsilvb.compute missing or failed to compile.");
            if (!temporal || !temporal.HasKernel("TemporalStabilize"))
                throw new InvalidOperationException("WorldGiTemporal.compute missing or failed to compile.");
            if (!composite || !composite.isSupported)
                throw new InvalidOperationException("WorldGiComposite.shader missing or unsupported.");
            if (!voxelize || !voxelize.isSupported)
                throw new InvalidOperationException("WorldGiVoxelize.shader missing or unsupported.");
            if (!voxelizeChunk || !voxelizeChunk.HasKernel("InjectChunkVoxels"))
                throw new InvalidOperationException("WorldGiVoxelizeChunk.compute missing or failed to compile.");
            if (!inject || !inject.HasKernel("ClearVoxelRegion") || !inject.HasKernel("InjectDirectLight"))
                throw new InvalidOperationException("WorldGiInjectLight.compute missing or failed to compile.");
            if (!propagate || !propagate.HasKernel("PropagateMultiBounce"))
                throw new InvalidOperationException("WorldGiPropagate.compute missing or failed to compile.");
            if (!farTrace || !farTrace.HasKernel("TraceFarIrradiance"))
                throw new InvalidOperationException("WorldGiFarTrace.compute missing or failed to compile.");
            if (!ssr || !ssr.HasKernel("TraceSsr") || !ssr.HasKernel("FilterSsr"))
                throw new InvalidOperationException("WorldGiSsr.compute missing or failed to compile.");
        }

        [MenuItem("Tools/WorldGI/Clean Legacy Pipeline & Scene References")]
        public static void CleanLegacyReferences()
        {
            string[] rendererAssets =
            {
                "Assets/Settings/URP-HighFidelity-Renderer.asset",
                "Assets/Settings/URP-Balanced-Renderer.asset",
                "Assets/Settings/URP-Performant-Renderer.asset",
                TargetRendererPath
            };

            foreach (var path in rendererAssets)
            {
                var r = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(path);
                if (r == null) continue;
                var so = new SerializedObject(r);
                var features = so.FindProperty("m_RendererFeatures");
                var map = so.FindProperty("m_RendererFeatureMap");
                bool changed = false;
                for (int i = features.arraySize - 1; i >= 0; i--)
                {
                    if (features.GetArrayElementAtIndex(i).objectReferenceValue == null)
                    {
                        features.DeleteArrayElementAtIndex(i);
                        if (map != null && i < map.arraySize)
                            map.DeleteArrayElementAtIndex(i);
                        changed = true;
                    }
                }
                if (changed)
                {
                    so.ApplyModifiedPropertiesWithoutUndo();
                    EditorUtility.SetDirty(r);
                }
            }

            string[] pipelineAssets =
            {
                "Assets/Settings/URP-HighFidelity.asset",
                "Assets/Settings/URP-Balanced.asset",
                "Assets/Settings/URP-Performant.asset"
            };

            var worldGiRenderer = CreateOrUpdateDeferredRenderer();
            foreach (var path in pipelineAssets)
            {
                var p = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(path);
                if (p == null) continue;
                var so = new SerializedObject(p);
                var list = so.FindProperty("m_RendererDataList");
                bool changed = false;
                for (int i = list.arraySize - 1; i >= 0; i--)
                {
                    if (list.GetArrayElementAtIndex(i).objectReferenceValue == null)
                    {
                        list.DeleteArrayElementAtIndex(i);
                        changed = true;
                    }
                }
                if (changed)
                {
                    so.ApplyModifiedPropertiesWithoutUndo();
                    EditorUtility.SetDirty(p);
                }
                EnsureRegisteredInPipeline(path, worldGiRenderer);
            }

            // Clean missing legacy GI scripts on GIScene MainCamera and wire it to WorldGI.
            if (File.Exists("Assets/Scenes/GIScene.unity"))
            {
                var scene = EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity", OpenSceneMode.Single);
                foreach (var root in scene.GetRootGameObjects())
                {
                    foreach (var t in root.GetComponentsInChildren<Transform>(true))
                        GameObjectUtility.RemoveMonoBehavioursWithMissingScript(t.gameObject);
                }
                SwitchActiveCameraToWorldGi();
                EditorSceneManager.SaveScene(scene);
            }

            AssetDatabase.SaveAssets();
            Debug.Log("[WorldGI] Legacy GI references cleaned from URP assets and GIScene.unity.");
        }

        public static void BatchCleanAndFinalAudit()
        {
            CleanLegacyReferences();
            WorldGiValidation.RunFinalAudit();
        }

        private static int EnsureRegisteredInPipeline(string pipelinePath, ScriptableRendererData target)
        {
            var pipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(pipelinePath);
            if (pipeline == null || target == null)
                return -1;

            var so = new SerializedObject(pipeline);
            var listProp = so.FindProperty("m_RendererDataList");
            if (listProp == null)
                return -1;

            for (int i = 0; i < listProp.arraySize; i++)
            {
                if (listProp.GetArrayElementAtIndex(i).objectReferenceValue == target)
                    return i;
            }

            int newIdx = listProp.arraySize;
            listProp.InsertArrayElementAtIndex(newIdx);
            listProp.GetArrayElementAtIndex(newIdx).objectReferenceValue = target;
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(pipeline);
            return newIdx;
        }
    }
}

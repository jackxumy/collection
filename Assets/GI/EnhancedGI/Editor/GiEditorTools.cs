using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace Collection.EnhancedGI.Editor
{
    public static class GiEditorTools
    {
        [MenuItem("Tools/Enhanced GI/Capture Current Lighting Bake")]
        static void CaptureBake()
        {
            if (LightmapSettings.lightmapsMode != LightmapsMode.NonDirectional)
                throw new InvalidOperationException("Lighting groups require non-directional lightmaps.");
            var lightmaps = LightmapSettings.lightmaps;
            if (Array.Exists(lightmaps, map => !map.lightmapColor ||
                map.shadowMask))
                throw new InvalidOperationException("Lighting groups require color lightmaps without baked shadow masks.");
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 &&
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D12)
                throw new InvalidOperationException("Capturing full-HDR lightmaps requires a D3D11 or D3D12 graphics device.");

            string path = EditorUtility.SaveFilePanelInProject("Capture lighting bake", "Lighting Group", "asset",
                "Save a reference to the current lightmap textures and a copy of the SH.");
            if (string.IsNullOrEmpty(path)) return;
            var asset = ScriptableObject.CreateInstance<GiLightingBake>();
            asset.lightmaps = lightmaps.Select(map => map.lightmapColor).ToArray();
            var probes = LightmapSettings.lightProbes;
            asset.probePositions = probes ? probes.positions : Array.Empty<Vector3>();
            var coefficients = probes ? probes.bakedProbes : Array.Empty<SphericalHarmonicsL2>();
            asset.probeCoefficients = new float[coefficients.Length * 27];
            for (int p = 0; p < coefficients.Length; p++)
                for (int c = 0; c < 3; c++)
                    for (int k = 0; k < 9; k++)
                        asset.probeCoefficients[p * 27 + c * 9 + k] = coefficients[p][c, k];

            var layout = new StringBuilder();
            foreach (var renderer in Object.FindObjectsOfType<Renderer>(true)
                .Where(r => r.lightmapIndex >= 0 && r.lightmapIndex < lightmaps.Length)
                .OrderBy(r => GlobalObjectId.GetGlobalObjectIdSlow(r).ToString(), StringComparer.Ordinal))
            {
                layout.Append(GlobalObjectId.GetGlobalObjectIdSlow(renderer));
                layout.Append('/').Append(renderer.lightmapIndex).Append('/');
                layout.AppendLine(renderer.lightmapScaleOffset.ToString("R"));
            }
            asset.atlasLayout = Hash128.Compute(layout.ToString()).ToString();
            // Copy each texture so that a subsequent bake cannot overwrite an earlier group.
            AssetDatabase.CreateAsset(asset, path);
            for (int i = 0; i < asset.lightmaps.Length; i++)
            {
                var copy = CaptureLinearAtlas(asset.lightmaps[i]);
                copy.name = "Atlas " + i;
                AssetDatabase.AddObjectToAsset(copy, asset);
                asset.lightmaps[i] = copy;
            }
            EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssets();
        }

        static Texture2D CaptureLinearAtlas(Texture2D source)
        {
            var previous = RenderTexture.active;
            var target = RenderTexture.GetTemporary(source.width, source.height, 0,
                RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            try
            {
                Graphics.Blit(source, target);
                RenderTexture.active = target;
                var copy = new Texture2D(source.width, source.height, TextureFormat.RGBAHalf,
                    source.mipmapCount > 1, true) { wrapMode = TextureWrapMode.Clamp };
                copy.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0, false);
                copy.Apply(true);
                return copy;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        public static void RunBatchSuite()
        {
            var failures = new System.Collections.Generic.List<Exception>();
            var checks = new System.Collections.Generic.List<Action>
                { ValidateIntegration, ValidateOceanRenderer, GiHighTraceBenchmark.Run };
            if (Array.Exists(Environment.GetCommandLineArgs(), arg => arg == "-giBuild"))
                checks.Add(GiPlayerBenchmarkBuild.Run);
            foreach (Action check in checks)
                try { check(); }
                catch (Exception exception) { failures.Add(exception); Debug.LogException(exception); }
            if (failures.Count > 0) throw new AggregateException(failures);
        }
        [MenuItem("Tools/Enhanced GI/Validate Integration")]
        public static void ValidateIntegration()
        {
            if (!Application.isBatchMode && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) return;
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("GI validation needs a graphics device.");
            var originalScene = EditorSceneManager.GetSceneManagerSetup();
            try
            {
                EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity");
                ValidateLightingGroups();
                var shader = Shader.Find("Hidden/Collection/EnhancedGI");
                if (!shader || ShaderUtil.ShaderHasError(shader)) throw new InvalidOperationException("Enhanced GI shader failed to compile.");
                Camera camera = Camera.main;
                if (!camera || !camera.TryGetComponent(out EnhancedGiCamera settings))
                    throw new InvalidOperationException("GIScene must have an Enhanced GI camera.");
                var additional = camera.GetUniversalAdditionalCameraData();
                int initialIndex = new SerializedObject(additional).FindProperty("m_RendererIndex").intValue;
                bool initialEnabled = settings.enabled;
                float initialRadius = settings.radius;
                float initialOcclusion = settings.occlusion;
                float initialBounce = settings.bounce;
                bool initialLtcBounce = settings.ltcDiffuseBounce;
                const int size = 480;
                var target = new RenderTexture(size, size, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                var readback = new Texture2D(size, size, TextureFormat.RGBAFloat, false, true);
                var previousTarget = camera.targetTexture;
                var previousActive = RenderTexture.active;
                bool post = additional.renderPostProcessing;
                var weather = Object.FindObjectOfType<Water.SkyEnvironment>();
                var originalWeather = weather ? weather.GetDebugSettings() : default;
                try
                {
                    if (weather)
                    {
                        var fixedWeather = originalWeather;
                        fixedWeather.cloudsEnabled = false;
                        fixedWeather.fogEnabled = false;
                        fixedWeather.cloudSpeed = 0;
                        weather.SetDebugSettings(fixedWeather);
                    }
                    additional.renderPostProcessing = false;
                    camera.targetTexture = target;
                    settings.enabled = false;
                    for (int warmup = 0; warmup < 4; warmup++) camera.Render();
                    string path = "Logs/EnhancedGI";
                    Directory.CreateDirectory(path);
                    Color[] off = Capture(camera, settings, false, target, readback, path + "/Forward-off");
                    Color[] on = Capture(camera, settings, true, target, readback, path + "/Forward-enhanced");
                    Color[] offAgain = Capture(camera, settings, false, target, readback, path + "/Forward-restored");
                    Debug.Log($"Enhanced GI Forward mean delta {Difference(off, on):G6}; off restoration {Difference(off, offAgain):G6}");
                    if (Difference(off, on) < 0.000001f)
                        throw new InvalidOperationException("Forward enhancement did not measurably affect GIScene.");
                    if (Difference(off, offAgain) != 0)
                        throw new InvalidOperationException("Disabling Enhanced GI did not restore the reference image.");
                    var control = new GameObject("GI control camera").AddComponent<Camera>();
                    control.enabled = false;
                    control.CopyFrom(camera);
                    control.enabled = false;
                    control.transform.SetPositionAndRotation(camera.transform.position, camera.transform.rotation);
                    var controlData = control.GetUniversalAdditionalCameraData();
                    EditorUtility.CopySerialized(additional, controlData);
                    controlData.SetRenderer(1);
                    control.targetTexture = target;
                    try
                    {
                        var controlBefore = Capture(control, null, false, target, readback, path + "/Control-before");
                        Capture(camera, settings, true, target, readback, path + "/Forward-enhanced");
                        var controlAfter = Capture(control, null, false, target, readback, path + "/Control-after");
                        if (Difference(controlBefore, controlAfter) != 0)
                            throw new InvalidOperationException("Enhanced GI changed the second camera's reference image.");
                        Debug.Log("Enhanced GI second-camera reference restored exactly.");
                    }
                    finally
                    {
                        control.targetTexture = null;
                        Object.DestroyImmediate(control.gameObject);
                    }
                    if (Shader.IsKeywordEnabled("_SCREEN_SPACE_OCCLUSION"))
                        throw new InvalidOperationException("Enhanced GI left its camera keyword enabled.");

                    settings.ltcDiffuseBounce = true;
                    settings.occlusion = 0;
                    settings.radius = 1.25f;
                    settings.bounce = 1;
                    var ltcBounce = Capture(camera, settings, true, target, readback, path + "/Forward-LTC-bounce");
                    double ltcDelta = Difference(off, ltcBounce);
                    Debug.Log($"Enhanced GI LTC Forward diffuse bounce mean delta {ltcDelta:G6}");
                    if (ltcDelta < 0.000001)
                        throw new InvalidOperationException("Forward LTC diffuse bounce did not affect GIScene.");

                    // Use stock Deferred Lit geometry to exercise the G-buffer path.
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    foreach (var light in Object.FindObjectsOfType<Light>())
                        light.enabled = false;
                    var fixtureLight = new GameObject("GI validation sunlight").AddComponent<Light>();
                    fixtureLight.type = LightType.Directional;
                    fixtureLight.intensity = 2;
                    fixtureLight.cullingMask = 1 << 31;
                    fixtureLight.transform.rotation = Quaternion.Euler(35, 15, 0);
                    var stockCamera = new GameObject("GI Deferred validation camera").AddComponent<Camera>();
                    var stockData = stockCamera.GetUniversalAdditionalCameraData();
                    stockData.SetRenderer(2);
                    stockCamera.transform.SetPositionAndRotation(new Vector3(1.6f, 1.5f, -4), Quaternion.Euler(12, -16, 0));
                    stockCamera.targetTexture = target;
                    stockCamera.cullingMask = 1 << 31;
                    var stock = stockCamera.gameObject.AddComponent<EnhancedGiCamera>();
                    stock.radius = 1.5f;
                    stock.bounce = 1;
                    var material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                    material.SetColor("_BaseColor", new Color(0.8f, 0.2f, 0.05f));
                    var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    box.layer = 31;
                    box.transform.position = new Vector3(0, 0.5f, 1);
                    box.GetComponent<Renderer>().sharedMaterial = material;
                    var plane = GameObject.CreatePrimitive(PrimitiveType.Plane);
                    plane.layer = 31;
                    Color[] deferredOff = Capture(stockCamera, stock, false, target, readback, path + "/Deferred-off");
                    stock.occlusion = 0;
                    Color[] deferredOn = Capture(stockCamera, stock, true, target, readback, path + "/Deferred-enhanced");
                    Debug.Log($"Enhanced GI Deferred mean delta {Difference(deferredOff, deferredOn):G6}");
                    if (Difference(deferredOff, deferredOn) <= 0.000001)
                        throw new InvalidOperationException("Deferred bounce did not measurably affect the Lit fixture.");
                    stock.occlusion = 0.55f;
                    stock.debugView = EnhancedGiCamera.DebugView.Visibility;
                    Capture(stockCamera, stock, true, target, readback, path + "/Deferred-visibility");
                    stock.debugView = EnhancedGiCamera.DebugView.BounceCoverage;
                    var coverage = Capture(stockCamera, stock, true, target, readback, path + "/Deferred-coverage");
                    stockCamera.targetTexture = null;
                    Object.DestroyImmediate(material);
                    if (Difference(deferredOn, coverage) <= 0.000001)
                        throw new InvalidOperationException("Deferred GI Lit stencil coverage was empty.");
                }
                finally
                {
                    if (weather) weather.SetDebugSettings(originalWeather);
                    settings.enabled = initialEnabled;
                    settings.radius = initialRadius;
                    settings.occlusion = initialOcclusion;
                    settings.bounce = initialBounce;
                    settings.ltcDiffuseBounce = initialLtcBounce;
                    additional.SetRenderer(initialIndex);
                    additional.renderPostProcessing = post;
                    camera.targetTexture = previousTarget;
                    RenderTexture.active = previousActive;
                    Object.DestroyImmediate(readback);
                    Object.DestroyImmediate(target);
                }
            }
            finally
            {
                // Batch validation never saves its fixture scenes.
                if (!Application.isBatchMode) EditorSceneManager.RestoreSceneManagerSetup(originalScene);
            }
        }

        public static void ValidateOceanRenderer()
        {
            if (!Application.isBatchMode)
                throw new InvalidOperationException("Run this scene validation in batch mode.");
            EditorSceneManager.OpenScene("Assets/Scenes/OceanScene.unity");
            var camera = Camera.main;
            if (!camera || camera.GetComponent<EnhancedGiCamera>())
                throw new InvalidOperationException("OceanScene must use its existing renderer without a GI camera.");
            var cameraData = camera.GetUniversalAdditionalCameraData();
            int rendererIndex = new SerializedObject(cameraData).FindProperty("m_RendererIndex").intValue;
            if (rendererIndex > 0)
                throw new InvalidOperationException("OceanScene selected one of the new GI renderer slots.");
            var target = new RenderTexture(480, 270, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            var readback = new Texture2D(480, 270, TextureFormat.RGBAFloat, false, true);
            var previousTarget = camera.targetTexture;
            var previousActive = RenderTexture.active;
            try
            {
                camera.targetTexture = target;
                Directory.CreateDirectory("Logs/EnhancedGI");
                var reference = Capture(camera, null, false, target, readback, "Logs/EnhancedGI/Ocean-native");
                if (!reference.Any(pixel => pixel.r + pixel.g + pixel.b > 0.01f))
                    throw new InvalidOperationException("The OceanScene reference image is black.");
                Debug.Log($"Enhanced GI OceanScene uses original renderer index {rendererIndex}; native capture contains visible pixels.");
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.active = previousActive;
                Object.DestroyImmediate(readback);
                Object.DestroyImmediate(target);
            }
        }

        static void ValidateLightingGroups()
        {
            var original = LightmapSettings.lightmaps;
            var probeAsset = LightmapSettings.lightProbes;
            var originalSH = probeAsset ? probeAsset.bakedProbes : Array.Empty<SphericalHarmonicsL2>();
            var fixture = new GameObject("Lighting group validation");
            var groups = fixture.AddComponent<GiLightingGroups>();
            var baseTexture = new Texture2D(4, 4, TextureFormat.RGBAHalf, false, true);
            var groupTexture = new Texture2D(4, 4, TextureFormat.RGBAHalf, false, true);
            var baseBake = ScriptableObject.CreateInstance<GiLightingBake>();
            var groupBake = ScriptableObject.CreateInstance<GiLightingBake>();
            try
            {
                baseTexture.SetPixels(Enumerable.Repeat(new Color(0.1f, 0.2f, 0.3f, 1), 16).ToArray());
                baseTexture.Apply();
                groupTexture.SetPixels(Enumerable.Repeat(new Color(0.4f, 0.2f, 0.1f, 1), 16).ToArray());
                groupTexture.Apply();
                LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = baseTexture } };
                baseBake.lightmaps = new[] { baseTexture };
                groupBake.lightmaps = new[] { groupTexture };
                foreach (var bake in new[] { baseBake, groupBake })
                {
                    bake.atlasLayout = "fixture";
                    bake.probePositions = probeAsset ? probeAsset.positions : Array.Empty<Vector3>();
                    bake.probeCoefficients = new float[originalSH.Length * 27];
                }
                groups.baseBake = baseBake;
                groups.groups = new[] { new GiLightingGroups.Group { bake = groupBake, weight = 0.5f } };
                // Run explicitly in the Edit Mode batch fixture.
                groups.SendMessage("OnEnable");
                groups.SendMessage("LateUpdate");
                var result = LightmapSettings.lightmaps[0].lightmapColor;
                if (result == baseTexture)
                    throw new InvalidOperationException("Grouped bake did not publish a combined atlas.");

                var readback = CaptureLinearAtlas(result);
                Color sample = readback.GetPixel(1, 1);
                Object.DestroyImmediate(readback);
                if (Mathf.Abs(sample.r - 0.3f) > 0.003f || Mathf.Abs(sample.g - 0.3f) > 0.003f ||
                    Mathf.Abs(sample.b - 0.35f) > 0.003f)
                    throw new InvalidOperationException($"Grouped bake returned incorrect color {sample}.");
                groups.SendMessage("OnDisable");
                if (LightmapSettings.lightmaps[0].lightmapColor != baseTexture)
                    throw new InvalidOperationException("Grouped bake did not restore the original atlas.");
                Debug.Log("Enhanced GI lighting group GPU blend and restore passed.");
            }
            finally
            {
                groups.SendMessage("OnDisable");
                if (probeAsset) probeAsset.bakedProbes = originalSH;
                LightmapSettings.lightmaps = original;
                Object.DestroyImmediate(fixture);
                Object.DestroyImmediate(baseBake);
                Object.DestroyImmediate(groupBake);
                Object.DestroyImmediate(baseTexture);
                Object.DestroyImmediate(groupTexture);
            }
        }

        static Color[] Capture(Camera camera, EnhancedGiCamera settings, bool enabled,
            RenderTexture target, Texture2D readback, string path)
        {
            if (settings) settings.enabled = enabled;
            camera.Render();
            RenderTexture.active = target;
            readback.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
            readback.Apply(false);
            File.WriteAllBytes(path + ".exr", readback.EncodeToEXR(Texture2D.EXRFlags.OutputAsFloat));
            return readback.GetPixels();
        }

        static double Difference(Color[] a, Color[] b)
        {
            double sum = 0;
            for (int i = 0; i < a.Length; i++)
                sum += Math.Abs(a[i].r - b[i].r) + Math.Abs(a[i].g - b[i].g) + Math.Abs(a[i].b - b[i].b);
            return sum / (a.Length * 3);
        }
    }
}




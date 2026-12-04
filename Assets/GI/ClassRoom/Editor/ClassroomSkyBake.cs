using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Collection.Lighting;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

internal static class ClassroomSkyBake
{
    private const string ScenePath = "Assets/Scenes/GIScene.unity";
    private const string SettingsPath = "Assets/GI/ClassRoom/Daylight/ClassroomSkyBake.lighting";
    private static readonly string[] ShellPrefixes =
    {
        "wall.", "ceiling.", "sol.", "doorFrame.", "woodWindow.", "ceilingMoulding.", "woodBaseboard."
    };

    [MenuItem("Tools/Classroom/Bake neutral diffuse sky")]
    public static void Run()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || Lightmapping.isRunning)
            throw new InvalidOperationException("Stop Play Mode and the current bake before baking the classroom.");
        var scene = SceneManager.GetActiveScene();
        if (scene.path != ScenePath)
        {
            if (!Application.isBatchMode)
                throw new InvalidOperationException("Open GIScene before running the classroom bake.");
            scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        }
        if (scene.isDirty || SceneManager.sceneCount != 1)
            throw new InvalidOperationException("Save GIScene and open it by itself before baking.");

        var backup = Path.Combine(Path.GetTempPath(), $"GIScene-before-sky-bake-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.unity");
        File.Copy(ScenePath, backup);
        Debug.Log($"GI_SKY_BAKE_BACKUP {backup}");
        var roots = scene.GetRootGameObjects();
        var gi = Components<DynamicGlobalIllumination>(roots).Single(component => component.CompareTag("MainCamera"));
        var shell = Components<MeshRenderer>(roots).Where(IsLightmappedShell).ToArray();
        if (shell.Length == 0)
            throw new InvalidOperationException("No static classroom shell meshes have lightmap UVs.");
        var rendererFlags = shell.Select(renderer => GameObjectUtility.GetStaticEditorFlags(renderer.gameObject)).ToArray();
        var receive = shell.Select(renderer => renderer.receiveGI).ToArray();
        var disabledDuringBake = Components<Light>(roots).Cast<Behaviour>()
            .Concat(Components<LtcAreaLight>(roots))
            .Concat(Components<ClassroomFixtureLighting>(roots))
            .Concat(Components<Water.SkyEnvironment>(roots))
            .Where(component => component.enabled).ToArray();
        var sun = RenderSettings.sun;
        var skybox = RenderSettings.skybox;
        var ambientMode = RenderSettings.ambientMode;
        var ambientLight = RenderSettings.ambientLight;
        float ambientIntensity = RenderSettings.ambientIntensity;
        var oldDiffuseSky = gi.useBakedDiffuseSky;
        var oldSettings = Lightmapping.TryGetLightingSettings(out var priorSettings) ? priorSettings : null;
        bool succeeded = false;
        try
        {
            for (int i = 0; i < shell.Length; i++)
            {
                GameObjectUtility.SetStaticEditorFlags(shell[i].gameObject, rendererFlags[i] | StaticEditorFlags.ContributeGI);
                shell[i].receiveGI = ReceiveGI.Lightmaps;
            }
            foreach (var component in disabledDuringBake)
                component.enabled = false;
            RenderSettings.sun = null;
            RenderSettings.skybox = null;
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = Color.white;
            RenderSettings.ambientIntensity = 1f;
            var settings = GetSkyBakeSettings();
            Lightmapping.lightingSettings = settings;
            if (!Lightmapping.Bake())
                throw new InvalidOperationException("Unity Progressive Lightmapper did not finish the sky bake.");
            int mapped = shell.Count(renderer => renderer.lightmapIndex >= 0 && renderer.lightmapIndex < LightmapSettings.lightmaps.Length);
            if (mapped != shell.Length || LightmapSettings.lightmaps.Length == 0 ||
                !LightmapSettings.lightmaps.Any(map => map.lightmapColor && HasSkyLighting(map.lightmapColor)))
                throw new InvalidOperationException($"Incomplete neutral sky bake: {mapped}/{shell.Length} shell renderers have a lightmap.");
            gi.useBakedDiffuseSky = true;
            succeeded = true;
            Debug.Log($"GI_SKY_BAKE_MAPS {mapped} shell renderers, {LightmapSettings.lightmaps.Length} lightmaps.");
        }
        finally
        {
            RenderSettings.sun = sun;
            RenderSettings.skybox = skybox;
            RenderSettings.ambientMode = ambientMode;
            RenderSettings.ambientLight = ambientLight;
            RenderSettings.ambientIntensity = ambientIntensity;
            foreach (var component in disabledDuringBake)
            {
                component.enabled = true;
                // Temporary light disabling can create a redundant override on the imported prefab.
                if (PrefabUtility.GetCorrespondingObjectFromSource(component) is Behaviour original && original.enabled)
                {
                    var property = new SerializedObject(component).FindProperty("m_Enabled");
                    if (property.prefabOverride)
                        PrefabUtility.RevertPropertyOverride(property, InteractionMode.AutomatedAction);
                }
            }
            if (!succeeded)
            {
                gi.useBakedDiffuseSky = oldDiffuseSky;
                Lightmapping.lightingSettings = oldSettings;
                for (int i = 0; i < shell.Length; i++)
                {
                    GameObjectUtility.SetStaticEditorFlags(shell[i].gameObject, rendererFlags[i]);
                    shell[i].receiveGI = receive[i];
                }
            }
            DynamicGI.UpdateEnvironment();
        }

        EditorSceneManager.MarkSceneDirty(scene);
        if (!EditorSceneManager.SaveScene(scene))
            throw new IOException("Unity did not save GIScene after the bake.");
        AssetDatabase.SaveAssets();
        Debug.Log("GI_SKY_BAKE_OK");
    }

    private static IEnumerable<T> Components<T>(GameObject[] roots) where T : Component =>
        roots.SelectMany(root => root.GetComponentsInChildren<T>());

    private static bool IsLightmappedShell(MeshRenderer renderer)
    {
        return renderer.enabled && ShellPrefixes.Any(prefix => renderer.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) &&
            renderer.TryGetComponent(out MeshFilter filter) && filter.sharedMesh && filter.sharedMesh.HasVertexAttribute(VertexAttribute.TexCoord1) &&
            renderer.sharedMaterials.All(material => material && material.shader.name == "Collection/LTC Area Lit");
    }

    private static LightingSettings GetSkyBakeSettings()
    {
        var settings = AssetDatabase.LoadAssetAtPath<LightingSettings>(SettingsPath);
        if (settings)
        {
            // The FBX generates lightmap charts for a minimum resolution of 40 texels per metre.
            if (settings.lightmapResolution < 40f)
            {
                settings.lightmapResolution = 40f;
                EditorUtility.SetDirty(settings);
            }
            return settings;
        }
        settings = new LightingSettings
        {
            name = "Classroom neutral skylight",
            autoGenerate = false,
            bakedGI = true,
            realtimeGI = false,
            lightmapper = LightingSettings.Lightmapper.ProgressiveCPU,
            lightmapResolution = 40f,
            lightmapMaxSize = 1024,
            directSampleCount = 16,
            indirectSampleCount = 32,
            environmentSampleCount = 64,
            maxBounces = 2,
            directionalityMode = LightmapsMode.NonDirectional
        };
        AssetDatabase.CreateAsset(settings, SettingsPath);
        return settings;
    }

    private static bool HasSkyLighting(Texture texture)
    {
        var target = RenderTexture.GetTemporary(32, 32, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        var data = new Texture2D(32, 32, TextureFormat.RGBAHalf, false, true);
        var previous = RenderTexture.active;
        try
        {
            Graphics.Blit(texture, target);
            RenderTexture.active = target;
            data.ReadPixels(new Rect(0, 0, 32, 32), 0, 0, false);
            return data.GetPixels().Any(pixel => pixel.maxColorComponent > 0.01f);
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);
            UnityEngine.Object.DestroyImmediate(data);
        }
    }
}

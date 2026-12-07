using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Rendering.Universal;
using Collection.EnhancedGI;
using Collection.WorldGI;

namespace Collection.Lighting
{
    [DisallowMultipleComponent]
    public sealed class ClassroomLightingPanel : MonoBehaviour
    {
        [SerializeField] private bool expanded = true;
        private static readonly string[] Tabs = { "全局光照", "太阳与天空", "室内灯具" };
        private readonly List<Lamp> lamps = new List<Lamp>();
        private DynamicGlobalIllumination gi;
        private Action restoreGi;
        private EnhancedGiCamera enhancedGi;
        private WorldGiSettings worldGi;
        private UniversalAdditionalCameraData cameraData;
        private bool showLegacyGi;
        private Light sun;
        private Water.SkyEnvironment weather;
        private Water.SkyEnvironment.DebugSettings initialWeather;
        private Action restoreSun;
        private Quaternion daytimeRotation;
        private float ambientAtStart;
        private int tab, selectedLamp;
        private Vector2 scroll;
        private Font font;
        private GUIStyle title, text, section;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void InstallForClassroom()
        {
            SceneManager.sceneLoaded -= EnsurePanel;
            SceneManager.sceneLoaded += EnsurePanel;
            EnsurePanel(SceneManager.GetActiveScene(), LoadSceneMode.Single);
        }

        private static void EnsurePanel(Scene scene, LoadSceneMode mode)
        {
            if (scene.name != "GIScene" && scene.name != "ClassRoom")
                return;
            foreach (var root in scene.GetRootGameObjects())
            foreach (var camera in root.GetComponentsInChildren<Camera>())
            {
                if (!camera.enabled || !camera.CompareTag("MainCamera"))
                    continue;
                if (!camera.TryGetComponent(out ClassroomLightingPanel panel))
                    panel = camera.gameObject.AddComponent<ClassroomLightingPanel>();
                panel.enabled = true;
                if (!camera.TryGetComponent<ClassroomFlyCamera>(out _))
                    camera.gameObject.AddComponent<ClassroomFlyCamera>();
                return;
            }
        }

        private float Scale => Mathf.Clamp(Screen.height / 900f, 0.8f, 1.4f);
        private float ViewWidth => Screen.width / Scale;
        private float ViewHeight => Screen.height / Scale;
        private Rect PanelRect
        {
            get
            {
                float width = Mathf.Min(330f, ViewWidth - 24f);
                return new Rect(ViewWidth - width - 12f, 12f, width, ViewHeight - 24f);
            }
        }
        private Rect ToggleRect => new Rect(ViewWidth - 116f, 12f, 104f, 30f);

        internal bool CapturesPointer
        {
            get
            {
                if (!isActiveAndEnabled || Cursor.lockState == CursorLockMode.Locked)
                    return false;
                var pointer = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y) / Scale;
                return (expanded ? PanelRect : ToggleRect).Contains(pointer);
            }
        }

        private void OnEnable()
        {
            gi = GetComponent<DynamicGlobalIllumination>();
            restoreGi = gi ? CaptureGi(gi) : () => { };
            worldGi = GetComponent<WorldGiSettings>();
            enhancedGi = worldGi ? null : GetComponent<EnhancedGiCamera>();
            if (worldGi)
            {
                bool enabledAtStart = worldGi.enabled;
                float initRadius = worldGi.nearRadius;
                int initSlices = worldGi.sliceCount;
                int initSteps = worldGi.stepsPerSide;
                float initThickness = worldGi.surfaceThickness;
                float initOcc = worldGi.occlusionStrength;
                float initBounce = worldGi.nearBounceStrength;
                bool initTemporal = worldGi.temporalStabilization;
                float initSat = worldGi.bounceSaturation;
                float initContrast = worldGi.occlusionContrast;
                float initTint = worldGi.shadowTintStrength;
                var initDebug = worldGi.debugView;
                restoreGi = () =>
                {
                    worldGi.enabled = enabledAtStart;
                    worldGi.nearRadius = initRadius;
                    worldGi.sliceCount = initSlices;
                    worldGi.stepsPerSide = initSteps;
                    worldGi.surfaceThickness = initThickness;
                    worldGi.occlusionStrength = initOcc;
                    worldGi.nearBounceStrength = initBounce;
                    worldGi.temporalStabilization = initTemporal;
                    worldGi.bounceSaturation = initSat;
                    worldGi.occlusionContrast = initContrast;
                    worldGi.shadowTintStrength = initTint;
                    worldGi.debugView = initDebug;
                };
            }
            else if (enhancedGi)
            {
                cameraData = GetComponent<Camera>().GetUniversalAdditionalCameraData();
                var restoreLegacy = restoreGi;
                bool enabledAtStart = enhancedGi.enabled;
                float initialRadius = enhancedGi.radius;
                float initialOcclusion = enhancedGi.occlusion;
                var initialDebug = enhancedGi.debugView;
                bool initialBounceEnabled = enhancedGi.ltcDiffuseBounce;
                float initialBounce = enhancedGi.bounce;
                restoreGi = () =>
                {
                    restoreLegacy();
                    showLegacyGi = false;
                    cameraData.SetRenderer(1);
                    enhancedGi.enabled = enabledAtStart;
                    enhancedGi.radius = initialRadius;
                    enhancedGi.occlusion = initialOcclusion;
                    enhancedGi.debugView = initialDebug;
                    enhancedGi.ltcDiffuseBounce = initialBounceEnabled;
                    enhancedGi.bounce = initialBounce;
                };
            }
            sun = RenderSettings.sun;
            if (sun != null)
            {
                restoreSun = CaptureSun(sun);
                daytimeRotation = sun.transform.rotation;
            }
            ambientAtStart = RenderSettings.ambientIntensity;
            lamps.Clear();
            foreach (var root in gameObject.scene.GetRootGameObjects())
            {
                if (!weather)
                    weather = root.GetComponentInChildren<Water.SkyEnvironment>();
                foreach (var light in root.GetComponentsInChildren<Light>(true))
                    if (light != sun && light.type != LightType.Directional)
                        lamps.Add(new Lamp(light));
                foreach (var area in root.GetComponentsInChildren<LtcAreaLight>(true))
                    lamps.Add(new Lamp(area));
            }
            lamps.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            if (weather)
                initialWeather = weather.GetDebugSettings();
            selectedLamp = 0;
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.F1))
                expanded = !expanded;
        }

        private void EnsureStyles()
        {
            if (title != null)
                return;
            string[] fonts = Font.GetOSInstalledFontNames();
            foreach (string candidate in new[] { "Microsoft YaHei", "Noto Sans CJK SC", "PingFang SC", "SimHei" })
                if (Array.IndexOf(fonts, candidate) >= 0)
                {
                    font = Font.CreateDynamicFontFromOSFont(candidate, 14);
                    break;
                }
            text = new GUIStyle(GUI.skin.label) { font = font, fontSize = 13 };
            title = new GUIStyle(text) { fontSize = 19, fontStyle = FontStyle.Bold };
            section = new GUIStyle(text) { fontStyle = FontStyle.Bold };
        }

        private void OnDisable()
        {
            if (font)
                Destroy(font);
            font = null;
            title = null;
        }

        private void OnGUI()
        {
            EnsureStyles();
            Matrix4x4 oldMatrix = GUI.matrix;
            Font oldFont = GUI.skin.font;
            int oldDepth = GUI.depth;
            try
            {
                GUI.matrix = oldMatrix * Matrix4x4.Scale(new Vector3(Scale, Scale, 1f));
                GUI.depth = -10;
                if (font)
                    GUI.skin.font = font;
                if (!expanded)
                {
                    if (GUI.Button(ToggleRect, "光照 · F1"))
                        expanded = true;
                    return;
                }

                Rect panel = PanelRect;
                GUI.DrawTexture(panel, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f,
                    new Color(.055f, .070f, .085f, .97f), 0f, 8f);
                GUILayout.BeginArea(new Rect(panel.x + 12f, panel.y + 9f, panel.width - 24f, panel.height - 18f));
                try
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("教室光照", title);
                    if (GUILayout.Button("收起 · F1", GUILayout.Width(78f)))
                        expanded = false;
                    GUILayout.EndHorizontal();
                    GUILayout.Space(6f);
                    int nextTab = GUILayout.Toolbar(tab, Tabs, GUILayout.Height(28f));
                    if (nextTab != tab)
                    {
                        tab = nextTab;
                        scroll = Vector2.zero;
                    }

                    scroll = GUILayout.BeginScrollView(scroll);
                    try
                    {
                        switch (tab)
                        {
                            case 0: DrawGi(); break;
                            case 1: DrawSun(); break;
                            case 2: DrawLamps(); break;
                        }
                    }
                    finally { GUILayout.EndScrollView(); }
                    if (GUILayout.Button("恢复本页默认", GUILayout.Height(26f)))
                        RestoreTab();
                }
                finally { GUILayout.EndArea(); }
            }
            finally
            {
                GUI.skin.font = oldFont;
                GUI.matrix = oldMatrix;
                GUI.depth = oldDepth;
            }
        }

        private static readonly string[] QualityNames = { "低", "中", "高", "极高" };
        private static readonly string[] WorldGiDebugNames = { "照明", "可见性", "弯曲法线", "近场反弹", "辐射捕获", "Hi-Z", "置信度" };

        private void DrawGi()
        {
            if (worldGi)
            {
                worldGi.enabled = GUILayout.Toggle(worldGi.enabled, "启用 WorldGI (SSILVB)");
                worldGi.nearRadius = Slider("近场半径（米）", worldGi.nearRadius, 0.25f, 4f);
                worldGi.sliceCount = Integer("地平线切片数", worldGi.sliceCount, 1, 4);
                worldGi.stepsPerSide = Integer("每侧 Hi-Z 步数", worldGi.stepsPerSide, 3, 10);
                worldGi.surfaceThickness = Slider("表面厚度（米）", worldGi.surfaceThickness, 0.02f, 0.5f);
                worldGi.occlusionStrength = Slider("接触遮蔽强度", worldGi.occlusionStrength, 0f, 1f);
                worldGi.nearBounceStrength = Slider("近场反弹强度", worldGi.nearBounceStrength, 0f, 2f);
                GUILayout.Space(6f);
                worldGi.temporalStabilization = GUILayout.Toggle(worldGi.temporalStabilization, "全分辨率时域稳定");
                if (worldGi.temporalStabilization)
                {
                    worldGi.temporalHistoryWeight = Slider("历史权重", worldGi.temporalHistoryWeight, 0f, 0.95f);
                    worldGi.temporalClampGamma = Slider("防拖影夹紧 γ", worldGi.temporalClampGamma, 0.5f, 3f);
                }
                GUILayout.Space(6f);
                GUILayout.Label("风格化控制（默认物理中性）", section);
                worldGi.bounceSaturation = Slider("色溢饱和度", worldGi.bounceSaturation, 0f, 2.5f);
                worldGi.occlusionContrast = Slider("遮蔽对比度", worldGi.occlusionContrast, 0.5f, 2.5f);
                worldGi.shadowTintStrength = Slider("暗部染色强度", worldGi.shadowTintStrength, 0f, 0.5f);
                GUILayout.Space(6f);
                GUILayout.Label("调试视图", section);
                worldGi.debugView = (WorldGiSettings.DebugView)GUILayout.SelectionGrid(
                    (int)worldGi.debugView, WorldGiDebugNames, 3);
                return;
            }
            if (enhancedGi)
            {
                bool legacy = GUILayout.Toggle(showLegacyGi, "旧动态 GI 对照");
                if (legacy != showLegacyGi)
                {
                    showLegacyGi = legacy;
                    cameraData.SetRenderer(legacy ? 0 : 1);
                }
                if (!showLegacyGi)
                {
                    enhancedGi.enabled = GUILayout.Toggle(enhancedGi.enabled, "启用 URP 近场增强");
                    enhancedGi.radius = Slider("接触遮蔽半径（米）", enhancedGi.radius, 0.05f, 1f);
                    enhancedGi.occlusion = Slider("接触遮蔽强度", enhancedGi.occlusion, 0f, 1f);
                    enhancedGi.ltcDiffuseBounce = GUILayout.Toggle(enhancedGi.ltcDiffuseBounce, "近场颜色传递（LTC 材质）");
                    if (enhancedGi.ltcDiffuseBounce)
                        enhancedGi.bounce = Slider("颜色传递强度", enhancedGi.bounce, 0f, 1f);
                    bool visibility = enhancedGi.debugView == EnhancedGiCamera.DebugView.Visibility;
                    enhancedGi.debugView = GUILayout.Toggle(visibility, "显示近场可见性")
                        ? EnhancedGiCamera.DebugView.Visibility : EnhancedGiCamera.DebugView.Lighting;
                    return;
                }
            }
            if (!gi)
                return;
            gi.enabled = GUILayout.Toggle(gi.enabled, "启用全局光照");
            gi.indirectOnly = GUILayout.Toggle(gi.indirectOnly, "只看间接光");
            gi.screenTraces = GUILayout.Toggle(gi.screenTraces, "屏幕空间追踪");
            gi.distanceFieldTracing = GUILayout.Toggle(gi.distanceFieldTracing, "距离场软光锥追踪");
            gi.nearTraceDistance = Slider("近场精确追踪（米）", gi.nearTraceDistance, 0.2f, 5f);
            gi.intensity = Slider("间接光强度", gi.intensity, 0f, 4f);
            gi.bounces = Integer("漫反射反弹", gi.bounces, 1, 4);
            gi.roughReflections = Slider("粗糙反射", gi.roughReflections, 0f, 1f);
            GUILayout.Space(8f);
            GUILayout.Label("采样与性能", section);
            gi.useQualityPreset = GUILayout.Toggle(gi.useQualityPreset, "使用 GI 画质档位");
            if (gi.useQualityPreset)
                gi.quality = (GiQuality)GUILayout.SelectionGrid((int)gi.quality, QualityNames, QualityNames.Length);
            else
            {
                gi.raysPerProbe = Integer("每探针射线数", gi.raysPerProbe, 1, 8);
                gi.probeSpacing = Integer("探针间距（像素）", gi.probeSpacing, 2, 8);
            }
            gi.protectProbeResolution = GUILayout.Toggle(gi.protectProbeResolution, "限制探针分辨率");
            if (gi.protectProbeResolution)
                gi.maximumProbeDimension = Integer("探针分辨率上限", gi.maximumProbeDimension, 64, 640);
            gi.traceDistance = Slider("射线距离（米）", gi.traceDistance, 1f, 120f, "F0");
        }

        private void DrawSun()
        {
            if (sun)
            {
                GUILayout.BeginHorizontal();
                var daytimeDirection = daytimeRotation * Vector3.back;
                float daytimeAzimuth = Mathf.Atan2(daytimeDirection.x, daytimeDirection.z) * Mathf.Rad2Deg;
                if (GUILayout.Button("清晨")) SetSunDirection(4f, daytimeAzimuth + 180f);
                if (GUILayout.Button("白天")) sun.transform.rotation = daytimeRotation;
                if (GUILayout.Button("黄昏")) SetSunDirection(1.5f, daytimeAzimuth);
                if (GUILayout.Button("夜间")) SetSunDirection(-28f, daytimeAzimuth);
                GUILayout.EndHorizontal();
                sun.enabled = GUILayout.Toggle(sun.enabled, "启用直射阳光");
                sun.intensity = Slider("太阳强度", sun.intensity, 0f, 10f);
                sun.bounceIntensity = Slider("太阳反弹强度", sun.bounceIntensity, 0f, 3f);
                sun.shadowStrength = Slider("阴影强度", sun.shadowStrength, 0f, 1f);
                var direction = -sun.transform.forward;
                float elevation = Mathf.Asin(Mathf.Clamp(direction.y, -1f, 1f)) * Mathf.Rad2Deg;
                float azimuth = Mathf.Repeat(Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg, 360f);
                float newElevation = Slider("太阳高度（°）", elevation, -60f, 89f, "F1");
                float newAzimuth = Slider("太阳方位（°）", azimuth, 0f, 360f, "F1");
                if (newElevation != elevation || newAzimuth != azimuth)
                {
                    SetSunDirection(newElevation, newAzimuth);
                }
                sun.color = ColorControls("太阳色调", sun.color);
            }
            float ambient = Slider("天空环境光", RenderSettings.ambientIntensity, 0f, 3f);
            if (ambient != RenderSettings.ambientIntensity)
                RenderSettings.ambientIntensity = ambient;
            if (weather)
            {
                GUILayout.Label("室外天气", section);
                var settings = weather.GetDebugSettings();
                bool clouds = GUILayout.Toggle(settings.cloudsEnabled, "体积云");
                bool fog = GUILayout.Toggle(settings.fogEnabled, "室外雾");
                float coverage = Slider("云量", settings.cloudCoverage, 0f, 1f);
                float density = Slider("雾密度", settings.fogDensity, 0f, 5f);
                if (clouds != settings.cloudsEnabled || fog != settings.fogEnabled ||
                    coverage != settings.cloudCoverage || density != settings.fogDensity)
                {
                    settings.cloudsEnabled = clouds;
                    settings.fogEnabled = fog;
                    settings.cloudCoverage = coverage;
                    settings.fogDensity = density;
                    weather.SetDebugSettings(settings);
                }
            }
        }

        private void SetSunDirection(float elevation, float azimuth)
        {
            float height = elevation * Mathf.Deg2Rad;
            float angle = azimuth * Mathf.Deg2Rad;
            Vector3 incoming = new Vector3(Mathf.Sin(angle) * Mathf.Cos(height), Mathf.Sin(height),
                Mathf.Cos(angle) * Mathf.Cos(height));
            sun.transform.rotation = Quaternion.LookRotation(-incoming);
        }

        private void DrawLamps()
        {
            if (lamps.Count == 0)
            {
                GUILayout.Label("场景中没有室内灯具", text);
                return;
            }
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("‹", GUILayout.Width(30f)))
                selectedLamp = (selectedLamp + lamps.Count - 1) % lamps.Count;
            Lamp lamp = lamps[selectedLamp];
            GUILayout.Label(lamp.Name, section, GUILayout.ExpandWidth(true));
            if (GUILayout.Button("›", GUILayout.Width(30f)))
                selectedLamp = (selectedLamp + 1) % lamps.Count;
            GUILayout.EndHorizontal();
            lamp = lamps[selectedLamp];
            GUILayout.Label($"{selectedLamp + 1} / {lamps.Count}", text);
            if (lamp.Area)
            {
                var area = lamp.Area;
                area.enabled = GUILayout.Toggle(area.enabled, "启用面光源");
                float currentIntensity = area.PointEquivalentIntensity;
                float intensity = Slider("灯光强度（1 米基准）", currentIntensity, 0f, Mathf.Max(24f, currentIntensity));
                float range = Slider("照射范围（米）", area.Range, 0.1f, 30f);
                float width = Slider("面光源宽度（米）", area.Size.x, 0.02f, 5f);
                float height = Slider("面光源高度（米）", area.Size.y, 0.02f, 5f);
                Color tint = ColorControls("灯光色调", area.Tint);
                var dimensions = new Vector2(width, height);
                if (dimensions != area.Size || tint != area.Tint || intensity != currentIntensity || range != area.Range)
                    area.ConfigurePointEquivalent(dimensions, tint, intensity, range);
                return;
            }

            var light = lamp.Light;
            if (!light)
                return;
            light.enabled = GUILayout.Toggle(light.enabled, "启用灯具");
            light.intensity = Slider("灯光强度（1 米基准）", light.intensity, 0f, 24f);
            light.range = Slider("照射范围（米）", light.range, 0.1f, 50f);
            light.bounceIntensity = Slider("反弹强度", light.bounceIntensity, 0f, 3f);
            if (light.type == LightType.Spot)
                light.spotAngle = Slider("聚光角度（°）", light.spotAngle, 1f, 175f, "F1");
            bool shadows = light.shadows != LightShadows.None;
            if (GUILayout.Toggle(shadows, "投射阴影") != shadows)
                light.shadows = shadows ? LightShadows.None : LightShadows.Soft;
            light.color = ColorControls("灯光色调", light.color);
        }

        private void RestoreTab()
        {
            switch (tab)
            {
                case 0: restoreGi(); break;
                case 1:
                    restoreSun?.Invoke();
                    RenderSettings.ambientIntensity = ambientAtStart;
                    if (weather)
                        weather.SetDebugSettings(initialWeather);
                    break;
                case 2:
                    foreach (var lamp in lamps)
                        lamp.Restore();
                    break;
            }
        }

        private float Slider(string label, float value, float min, float max, string format = "F2")
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, text, GUILayout.ExpandWidth(true));
            GUILayout.Label(value.ToString(format), text, GUILayout.Width(53f));
            GUILayout.EndHorizontal();
            return GUILayout.HorizontalSlider(value, min, max);
        }

        private int Integer(string label, int value, int min, int max) =>
            Mathf.RoundToInt(Slider(label, value, min, max, "F0"));

        private Color ColorControls(string label, Color color)
        {
            GUILayout.Space(6f);
            GUILayout.Label(label, section);
            color.r = Slider("红", color.r, 0f, 1f);
            color.g = Slider("绿", color.g, 0f, 1f);
            color.b = Slider("蓝", color.b, 0f, 1f);
            return color;
        }

        private static Action CaptureGi(DynamicGlobalIllumination component)
        {
            bool enabled = component.enabled, indirect = component.indirectOnly, screen = component.screenTraces;
            float intensity = component.intensity, trace = component.traceDistance, reflections = component.roughReflections;
            int bounces = component.bounces, rays = component.raysPerProbe, spacing = component.probeSpacing;
            int dimension = component.maximumProbeDimension, budget = component.surfaceUpdatesPerFrame;
            bool preset = component.useQualityPreset, protection = component.protectProbeResolution;
            GiQuality quality = component.quality;
            return () =>
            {
                component.intensity = intensity;
                component.traceDistance = trace;
                component.roughReflections = reflections;
                component.bounces = bounces;
                component.raysPerProbe = rays;
                component.probeSpacing = spacing;
                component.maximumProbeDimension = dimension;
                component.useQualityPreset = preset;
                component.protectProbeResolution = protection;
                component.quality = quality;
                component.surfaceUpdatesPerFrame = budget;
                component.indirectOnly = indirect;
                component.screenTraces = screen;
                component.enabled = enabled;
            };
        }

        private static Action CaptureLight(Light light)
        {
            bool enabled = light.enabled;
            float intensity = light.intensity, range = light.range, bounce = light.bounceIntensity, angle = light.spotAngle;
            Color color = light.color;
            LightShadows shadows = light.shadows;
            return () =>
            {
                if (!light)
                    return;
                light.enabled = enabled;
                light.intensity = intensity;
                light.range = range;
                light.bounceIntensity = bounce;
                if (light.type == LightType.Spot)
                    light.spotAngle = angle;
                light.color = color;
                light.shadows = shadows;
            };
        }

        private static Action CaptureSun(Light light)
        {
            var restore = CaptureLight(light);
            Quaternion rotation = light.transform.rotation;
            float shadows = light.shadowStrength;
            return () =>
            {
                if (!light)
                    return;
                restore();
                light.transform.rotation = rotation;
                light.shadowStrength = shadows;
            };
        }

        private sealed class Lamp
        {
            internal readonly Light Light;
            internal readonly LtcAreaLight Area;
            internal readonly Action Restore;
            internal readonly string Name;

            internal Lamp(Light light)
            {
                Light = light;
                Name = light.name;
                Restore = CaptureLight(light);
            }

            internal Lamp(LtcAreaLight area)
            {
                Area = area;
                Name = area.name;
                bool enabled = area.enabled;
                Vector2 size = area.Size;
                Color tint = area.Tint;
                float intensity = area.Intensity, range = area.Range;
                Restore = () =>
                {
                    if (!area)
                        return;
                    area.Configure(size, tint, intensity, range);
                    area.enabled = enabled;
                };
            }
        }
    }
}


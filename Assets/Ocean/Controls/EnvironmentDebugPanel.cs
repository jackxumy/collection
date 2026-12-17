using System;
using UnityEngine.Rendering.Universal;
using UnityEngine;

namespace Water
{
    [DisallowMultipleComponent]
    [AddComponentMenu("Debug/Environment Debug Panel")]
    public sealed class EnvironmentDebugPanel : MonoBehaviour
    {
        [SerializeField] private Water water;
        [SerializeField] private SkyEnvironment sky;
        [SerializeField] private bool expanded;
        private const float Width = 350f;
        private static readonly string[] Tabs = { "水面", "云", "天空", "雾" };
        private static EnvironmentDebugPanel activePanel;
        private int tab;
        private Vector2 scroll;
        private bool swellOpen, windOpen, foamOpen, surfaceOpen = true;
        private bool cloudShapeOpen = true, cloudLightingOpen = true;
        private Water.SeaState seaState, initialSeaState;
        private WindSeaSettings wind, initialWind;
        private Water.SurfaceSettings surface, initialSurface;
        private SkyEnvironment.DebugSettings environment, initialEnvironment;
        private bool waterBound, skyBound;
        private ShoreInteractionDemo cameraDemo;
        private GUIStyle panelStyle, titleStyle, labelStyle, mutedStyle, buttonStyle, selectedStyle, sectionStyle;
        private Texture2D panelTexture, buttonTexture, selectedTexture;
        private Font font;

        [SerializeField] private UnityEngine.Rendering.Volume classroomVolume;
        [SerializeField] private Light corridorLight;
        private static readonly string[] ClassroomTabs = { "教室", "云", "天空", "雾" };
        private bool boardOptions, giOptions;
        private static readonly string[] GiViews = { "最终画面", "实时反弹", "近场", "世界探针", "二三次反弹", "近场可见性" };
        private static readonly string[] LightingStudies = { "午后", "斜阳", "晚自习" };
        private int study;
        private bool hideClassroomHandle;
        private Light classroomSun;
        private ClassroomLighting roomLights;
        private ColorAdjustments colors;
        private Bloom bloom;
        private ColorLookup lookup;
        private Vignette vignette;
        private Quaternion sunRotation;
        private float sunIntensity, sunShadow, corridorIntensity;
        private float exposure, contrast, saturation, glow, colorMix, falloff;

        private void BindClassroom()
        {
            classroomSun = RenderSettings.sun;
            roomLights = GetComponent<ClassroomLighting>();
            sunRotation = classroomSun.transform.rotation;
            sunIntensity = classroomSun.intensity;
            sunShadow = classroomSun.shadowStrength;
            corridorIntensity = corridorLight.intensity;
            // Volume.profile makes a runtime copy. Keep the authored grade unchanged.
            var profile = classroomVolume.profile;
            profile.TryGet(out colors);
            profile.TryGet(out bloom);
            profile.TryGet(out lookup);
            profile.TryGet(out vignette);
            exposure = colors.postExposure.value;
            contrast = colors.contrast.value;
            saturation = colors.saturation.value;
            glow = bloom.intensity.value;
            colorMix = lookup.contribution.value;
            falloff = vignette.intensity.value;
        }

        private void GradeSlider(string title, UnityEngine.Rendering.FloatParameter parameter, float min, float max)
        {
            float value = parameter.value;
            Slider(title, ref value, min, max);
            if (value != parameter.value) parameter.value = value;
        }

        private void DrawClassroom()
        {
            if (roomLights != null)
            {
                GUILayout.BeginHorizontal();
                for(int i=0;i<LightingStudies.Length;i++)
                    if (GUILayout.Button(LightingStudies[i],i==study ? selectedStyle : buttonStyle))
                        SetStudy(i);
                GUILayout.EndHorizontal();
                GUILayout.Label("F5 按住对比原烘焙  ·  F6 切换灯光  ·  F7 隐藏侧标", mutedStyle);
            }
            GUILayout.Label("实时灯光", labelStyle);
            if (roomLights != null)
            {
                bool gi = roomLights.GiEnabled;
                Toggle("全局光照 (GI)", ref gi);
                roomLights.GiEnabled = gi;
                if (gi)
                {
                    Slider("实时反弹强度（0 保留烘焙）", ref roomLights.BounceStrength, 0, 3);
                    Foldout("间接光分解  ·  " + GiViews[(int)roomLights.Display], ref giOptions);
                    if (giOptions)
                    {
                        Toggle("屏幕空间近场", ref roomLights.UseScreen);
                        Toggle("世界空间探针", ref roomLights.UseField);
                        if (!roomLights.FieldAvailable && roomLights.UseField)
                            GUILayout.Label("未加载探针数据，已切换到屏幕空间。",mutedStyle);
                        if (roomLights.UseField && roomLights.FieldAvailable) Toggle("多次反弹", ref roomLights.UseMultiBounce);
                        if (roomLights.ScreenActive) Toggle("时域重投影", ref roomLights.UseTemporal);
                        for (int row=0;row<2;row++)
                        {
                            GUILayout.BeginHorizontal();
                            for(int col=0;col<3;col++)
                            {
                                int i=row*3+col;
                                GUI.enabled=roomLights.SupportsView((ClassroomLighting.View)i);
                                if (GUILayout.Button(GiViews[i], i==(int)roomLights.Display ? selectedStyle : buttonStyle))
                                    roomLights.Display=(ClassroomLighting.View)i;
                                GUI.enabled=true;
                            }
                            GUILayout.EndHorizontal();
                        }
                        GUILayout.Label("F3 切换视图  ·  F4 返回最终画面\n实时反弹与探针 ×12  ·  近场 ×64  ·  二三次反弹 ×48",mutedStyle);
                    }
                }
            }
            float intensity = classroomSun.intensity, shadow = classroomSun.shadowStrength;
            const float maxFixtureIntensity = 20f;
            float corridor = corridorLight.intensity;
            Slider("太阳光强", ref intensity, 0, 9);
            Slider("阴影强度", ref shadow, 0, 1);
            if (roomLights != null)
            {
                float pendants = roomLights.PendantIntensity;
                float hall = roomLights.FrontHallIntensity;
                Slider("六盏吊灯", ref pendants, 0, maxFixtureIntensity);
                float board = roomLights.BoardPointIntensity;
                Slider("黑板灯强度（1 米基准）", ref board, 0, maxFixtureIntensity, "0.000");
                var size = roomLights.BoardSize;
                var tint = roomLights.BoardTint;
                Foldout("黑板矩形灯参数", ref boardOptions);
                if (boardOptions)
                {
                    Slider("发光面宽度", ref size.x, 0.02f, 5, "0.000", " m");
                    Slider("发光面高度", ref size.y, 0.02f, 5, "0.000", " m");
                    Slider("灯光 R", ref tint.r, 0, 1);
                    Slider("灯光 G", ref tint.g, 0, 1);
                    Slider("灯光 B", ref tint.b, 0, 1);
                }
                if (board != roomLights.BoardPointIntensity || size != roomLights.BoardSize ||
                    tint != roomLights.BoardTint)
                    roomLights.SetBoard(size, tint, board);
                Slider("前门走廊灯", ref hall, 0, maxFixtureIntensity);
                if (pendants != roomLights.PendantIntensity || hall != roomLights.FrontHallIntensity)
                    roomLights.SetLights(pendants, roomLights.BoardIntensity, hall);
            }
            Slider("后门走廊灯", ref corridor, 0, maxFixtureIntensity);
            if (intensity != classroomSun.intensity) classroomSun.intensity = intensity;
            if (shadow != classroomSun.shadowStrength) classroomSun.shadowStrength = shadow;
            if (corridor != corridorLight.intensity) corridorLight.intensity = corridor;
            GUILayout.Label("天空页可调太阳高度。低于地平线进入夜景，室内灯光独立控制。", mutedStyle);
            GUILayout.Space(8);
            GUILayout.Label("画面调色", labelStyle);
            GradeSlider("曝光 EV", colors.postExposure, -3, 3);
            GradeSlider("对比度", colors.contrast, -60, 60);
            GradeSlider("饱和度", colors.saturation, -100, 100);
            GradeSlider("调色 LUT", lookup.contribution, 0, 1);
            GradeSlider("泛光", bloom.intensity, 0, 1.5f);
            GradeSlider("暗角", vignette.intensity, 0, 0.6f);
        }

        // Runtime-only lighting studies. Leave the camera, grading and GI controls alone.
        private void SetStudy(int index)
        {
            study=index;
            roomLights.RestoreFixtures();
            classroomSun.transform.rotation=sunRotation;
            classroomSun.intensity=sunIntensity;
            corridorLight.intensity=corridorIntensity;
            if(index==0) return;
            bool dusk=index==2;
            classroomSun.transform.rotation=Quaternion.Euler(dusk ? -5f : 12f, sunRotation.eulerAngles.y+(dusk ? 0f : 8f),0);
            classroomSun.intensity=dusk ? sunIntensity : 5.1f;
            roomLights.SetLights(dusk ? 4.8f : .5f,0,dusk ? 1.7f : .35f);
            roomLights.SetBoard(roomLights.BoardSize,new Color(1f,.86f,.68f),dusk ? 1.45f : .06f);
            corridorLight.intensity=dusk ? 1.2f : .35f;
        }

        private void ResetClassroom()
        {
            study=0;
            if (roomLights != null) roomLights.RestoreLights();
            classroomSun.intensity = sunIntensity;
            classroomSun.shadowStrength = sunShadow;
            corridorLight.intensity = corridorIntensity;
            colors.postExposure.value = exposure;
            colors.contrast.value = contrast;
            colors.saturation.value = saturation;
            bloom.intensity.value = glow;
            lookup.contribution.value = colorMix;
            vignette.intensity.value = falloff;
        }

        private float Scale => Mathf.Clamp(Screen.width / 1600f, 0.8f, 1.25f);
        private Rect PanelRect => new Rect(12f, 12f, Mathf.Min(Width, Screen.width / Scale - 24f),
            Mathf.Max(100f, Screen.height / Scale - 24f));
        private Rect HandleRect => new Rect(0, 24f, 46f, 116f);

        public static bool CapturesPointer
        {
            get
            {
                var panel = activePanel;
                if (panel == null || !panel.isActiveAndEnabled || Cursor.lockState == CursorLockMode.Locked)
                    return false;
                Vector2 mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y) / panel.Scale;
                if (!panel.expanded && panel.roomLights && panel.hideClassroomHandle) return false;
                return (panel.expanded ? panel.PanelRect : panel.HandleRect).Contains(mouse);
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetRuntimeState() => activePanel = null;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void InitializeRuntimePanel() => EnsureForScene();

        // An already-open editor scene may not contain newly serialized components.
        // Install the runtime UI from the loaded targets as well as supporting the
        // component saved in the scene. Never create a second panel.
        internal static EnvironmentDebugPanel EnsureForScene()
        {
            var existing = FindFirstObjectByType<EnvironmentDebugPanel>();
            if (existing != null)
            {
                if (existing.isActiveAndEnabled) activePanel = existing;
                return existing;
            }
            var environment = FindFirstObjectByType<SkyEnvironment>();
            if (environment != null && environment.IsAtmosphereOnly)
                environment = null;
            var ocean = FindFirstObjectByType<Water>();
            if (environment == null && ocean == null)
                return null;
            var host = environment != null ? environment.gameObject : ocean.gameObject;
            return host.AddComponent<EnvironmentDebugPanel>();
        }

        public void ToggleExpanded()
        {
            expanded = !expanded;
            if (!expanded) return;
            var flyCamera = FindFirstObjectByType<OceanFlyCamera>();
            if (flyCamera != null) flyCamera.ReleaseLookForUI();
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private void OnEnable()
        {
            activePanel = this;
            BindTargets();
            if (classroomVolume != null) BindClassroom();
        }

        private void Start() => cameraDemo = FindFirstObjectByType<ShoreInteractionDemo>();

        private void BindTargets()
        {
            if (water == null) water = FindFirstObjectByType<Water>();
            if (sky == null) sky = FindFirstObjectByType<SkyEnvironment>();
            waterBound = water != null;
            skyBound = sky != null;
            if (waterBound)
            {
                seaState = initialSeaState = water.CurrentSeaState;
                wind = water.CopyWindSeaSettings();
                initialWind = wind.Copy();
                surface = initialSurface = water.GetSurfaceSettings();
            }
            if (skyBound) environment = initialEnvironment = sky.GetDebugSettings();
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.F1) || (classroomVolume != null && Input.GetKeyDown(KeyCode.F2))) ToggleExpanded();
            if (!roomLights) return;
            roomLights.CompareBaked=Input.GetKey(KeyCode.F5);
            if (Input.GetKeyDown(KeyCode.F6)) SetStudy((study+1)%LightingStudies.Length);
            if (Input.GetKeyDown(KeyCode.F7)) hideClassroomHandle=!hideClassroomHandle;
            if (Input.GetKeyDown(KeyCode.F3) && roomLights.RealtimeEnabled)
            {
                do roomLights.Display=(ClassroomLighting.View)(((int)roomLights.Display+1)%GiViews.Length);
                while(!roomLights.SupportsView(roomLights.Display));
            }
            if (Input.GetKeyDown(KeyCode.F4)) roomLights.Display=ClassroomLighting.View.Final;
        }

        private static Texture2D Solid(Color color)
        {
            var texture = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            texture.SetPixel(0, 0, color);
            texture.Apply();
            return texture;
        }

        private void EnsureStyles()
        {
            if (panelStyle != null) return;
            string[] installed = Font.GetOSInstalledFontNames();
            foreach (string candidate in new[] { "Microsoft YaHei", "Noto Sans CJK SC", "PingFang SC", "SimHei" })
                if (Array.Exists(installed, name => name == candidate))
                {
                    font = Font.CreateDynamicFontFromOSFont(candidate, 16);
                    break;
                }
            panelTexture = Solid(new Color(0.055f, 0.075f, 0.105f, 0.96f));
            buttonTexture = Solid(new Color(0.13f, 0.17f, 0.22f));
            selectedTexture = Solid(new Color(0.12f, 0.38f, 0.48f));
            panelStyle = new GUIStyle(GUI.skin.box) { padding = new RectOffset(16, 16, 14, 14) };
            panelStyle.normal.background = panelTexture;
            labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 13, font = font, richText = false };
            labelStyle.normal.textColor = new Color(0.88f, 0.93f, 0.97f);
            titleStyle = new GUIStyle(labelStyle) { fontSize = 19, fontStyle = FontStyle.Bold };
            mutedStyle = new GUIStyle(labelStyle) { fontSize = 11, wordWrap = true };
            mutedStyle.normal.textColor = new Color(0.57f, 0.67f, 0.75f);
            buttonStyle = new GUIStyle(GUI.skin.button)
            {
                font = font, fontSize = 13, fixedHeight = 30,
                margin = new RectOffset(2, 2, 3, 3)
            };
            buttonStyle.normal.background = buttonTexture;
            buttonStyle.normal.textColor = Color.white;
            buttonStyle.hover.textColor = Color.white;
            buttonStyle.active.textColor = Color.white;
            selectedStyle = new GUIStyle(buttonStyle);
            selectedStyle.normal.background = selectedTexture;
            sectionStyle = new GUIStyle(buttonStyle) { alignment = TextAnchor.MiddleLeft, fontStyle = FontStyle.Bold };
        }

        private void OnGUI()
        {
            EnsureStyles();
            Matrix4x4 previousMatrix = GUI.matrix;
            Color previousColor = GUI.color;
            int previousDepth = GUI.depth;
            try
            {
                GUI.matrix = Matrix4x4.Scale(new Vector3(Scale, Scale, 1f));
                GUI.color = Color.white;
                GUI.depth = -100;
                if (!expanded)
                {
                    if (roomLights && hideClassroomHandle) return;
                    if (GUI.Button(HandleRect, "调试\n\n›\n\nF1", buttonStyle)) ToggleExpanded();
                    return;
                }
                GUILayout.BeginArea(PanelRect, panelStyle);
                GUILayout.BeginHorizontal();
                GUILayout.Label(classroomVolume != null ? "教室光照" : "环境调试", titleStyle);
                if (GUILayout.Button("收起 ‹", buttonStyle, GUILayout.Width(76))) ToggleExpanded();
                GUILayout.EndHorizontal();
                GUILayout.Label("实时预览 · F1 折叠 / 展开", mutedStyle);
                if (cameraDemo != null)
                {
                    string cameraAction = cameraDemo.IsFollowingCharacter ? "切换到自由相机" : "进入岸边交互";
                    if (GUILayout.Button(cameraAction + " · F2", buttonStyle))
                        cameraDemo.ToggleCameraMode();
                    if (cameraDemo.IsFollowingCharacter)
                    {
                        string bodyAction = cameraDemo.IsControllingBall ? "切换到人物" : "切换到滚动球";
                        if (GUILayout.Button(bodyAction + " · F4", buttonStyle)) cameraDemo.ToggleBody();
                    }
                }
                GUILayout.Space(10);
                GUILayout.BeginHorizontal();
                var tabs = classroomVolume != null ? ClassroomTabs : Tabs;
                for (int i = 0; i < tabs.Length; i++)
                    if (GUILayout.Button(tabs[i], i == tab ? selectedStyle : buttonStyle))
                    {
                        tab = i;
                        scroll = Vector2.zero;
                        GUI.FocusControl(null);
                    }
                GUILayout.EndHorizontal();
                GUILayout.Space(8);
                scroll = GUILayout.BeginScrollView(scroll);
                if (tab == 0)
                {
                    if (classroomVolume != null) DrawClassroom();
                    else if (water != null && waterBound) DrawWater();
                    else MissingTarget("没有找到水面组件");
                }
                else if (sky != null && skyBound)
                {
                    if (tab == 1) DrawClouds();
                    else if (tab == 2) DrawSky();
                    else DrawFog();
                }
                else MissingTarget("没有找到天空环境组件");
                GUILayout.EndScrollView();
                GUILayout.Space(8);
                if (GUILayout.Button("恢复当前页初始值", buttonStyle)) ResetCurrentTab();
                string cameraHelp = "右键拖动视角 · WASD 移动 · Q/E 升降";
                if (cameraDemo != null && cameraDemo.IsFollowingCharacter)
                {
                    cameraHelp = cameraDemo.IsControllingBall
                        ? "WASD 滚动 · 空格跳跃 · 右键旋转镜头"
                        : "WASD 移动 · Shift 跑步 · 空格跳跃 · 右键旋转镜头";
                    if (cameraDemo.HasAutomaticRoute) cameraHelp += " · F3 自动路线";
                }
                GUILayout.Label("仅在运行期间调试，不写入材质或场景资源。\n" + cameraHelp, mutedStyle);
                GUILayout.EndArea();
            }
            finally
            {
                GUI.matrix = previousMatrix;
                GUI.color = previousColor;
                GUI.depth = previousDepth;
            }
        }

        private void MissingTarget(string message)
        {
            GUILayout.Label(message, labelStyle);
            if (GUILayout.Button("重新查找场景组件", buttonStyle)) BindTargets();
        }

        private void Foldout(string title, ref bool open)
        {
            bool previous = GUI.changed;
            if (GUILayout.Button((open ? "▾  " : "▸  ") + title, sectionStyle)) open = !open;
            GUI.changed = previous;
        }

        private void Slider(string title, ref float value, float min, float max, string format = "0.00", string unit = "")
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(title, labelStyle);
            GUILayout.Label(value.ToString(format) + unit, labelStyle, GUILayout.Width(86));
            GUILayout.EndHorizontal();
            value = GUILayout.HorizontalSlider(value, min, max, GUILayout.Height(20));
            GUILayout.Space(3);
        }

        private void Toggle(string title, ref bool value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(title, labelStyle);
            if (GUILayout.Button(value ? "开启" : "关闭", value ? selectedStyle : buttonStyle, GUILayout.Width(70)))
            {
                value = !value;
                GUI.changed = true;
            }
            GUILayout.EndHorizontal();
        }

        private void RgbSlider(string channel, ref float value)
        {
            float component = Mathf.Round(value*255f);
            float previous = component;
            Slider("海水颜色 " + channel, ref component, 0f, 255f, "0");
            if (component != previous) value = Mathf.Round(component)/255f;
        }

        private void DrawWater()
        {
            bool controlsEnabled = GUI.enabled;
            GUI.enabled = controlsEnabled && water.CanShowWireframe;
            if (GUILayout.Button(water.IsWireframe ? "切换到真实感海面" : "切换到三角网格线框", buttonStyle))
                water.ToggleWireframe();
            GUI.enabled = controlsEnabled;
            GUI.changed = false;
            Foldout("涌浪", ref swellOpen);
            if (swellOpen)
            {
                Slider("涌浪振幅", ref seaState.swellAmplitude, 0f, Water.MaxSwellAmplitude, "0.00", " m");
                Slider("目标峰值周期", ref seaState.peakPeriod, 3f, 15f, "0.0", " s");
                if (water.EffectiveSwellPeriod > seaState.peakPeriod + .05f)
                    GUILayout.Label($"当前振幅下的实际周期 {water.EffectiveSwellPeriod:0.0} s", mutedStyle);
                Slider("来浪方向", ref seaState.waveFromDegrees, 0f, 360f, "0", "°");
                Slider("海流速度", ref seaState.currentSpeed, 0f, 3f, "0.00", " m/s");
                Slider("海流方向", ref seaState.currentToDegrees, 0f, 360f, "0", "°");
            }
            Foldout("FFT 风浪", ref windOpen);
            if (windOpen)
            {
                Toggle("启用风浪", ref wind.enabled);
                Slider("风速", ref wind.windSpeed, 0.5f, 25f, "0.0", " m/s");
                Slider("风区长度", ref wind.fetchKm, 1f, 1000f, "0", " km");
                Slider("风向偏移", ref wind.directionOffset, -180f, 180f, "0", "°");
                Slider("风浪振幅", ref wind.amplitude, 0f, 3f);
                Slider("水平挤压", ref wind.choppiness, 0f, 1.6f);
                Slider("谱峰增强", ref wind.peakEnhancement, 1f, 7f);
                if (GUILayout.Button("更换风浪波形", buttonStyle))
                {
                    wind.seed = wind.seed == int.MaxValue ? 1 : wind.seed + 1;
                    GUI.changed = true;
                }
            }
            Foldout("泡沫", ref foamOpen);
            if (foamOpen)
            {
                Toggle("启用泡沫", ref wind.foamEnabled);
                Slider("泡沫持续时间", ref wind.foamLifetime, 0.5f, 20f, "0.0", " s");
                Slider("近岸泡沫强度", ref wind.shoreFoam, 0f, 3f);
            }
            if (GUI.changed) water.SetDebugSimulation(seaState, wind);
            GUI.changed = false;
            Foldout("尖峰与材质", ref surfaceOpen);
            if (surfaceOpen)
            {
                Slider("涌浪波峰锐度", ref surface.sharpCrests, 0f, 2f);
                Slider("反射粗糙度", ref surface.roughness, 0.08f, 0.65f);
                Slider("细小波纹", ref surface.capillary, 0f, 1f);
                Slider("浪尖透光", ref surface.subsurface, 0f, 12f);
                Slider("海面雾霭", ref surface.haze, 0f, 1f, "0.000");
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("含沙量低的海水", buttonStyle))
                {
                    surface.bodyColor = Water.LowSedimentColor;
                    surface.suspendedSediment = 0f;
                    GUI.changed = true;
                }
                if (GUILayout.Button("含沙量高的海水", buttonStyle))
                {
                    surface.bodyColor = Water.HighSedimentColor;
                    surface.suspendedSediment = 1f;
                    GUI.changed = true;
                }
                GUILayout.EndHorizontal();
                Slider("悬沙浓度", ref surface.suspendedSediment, 0f, 1f);
                Slider("水下光束", ref surface.underwaterBeams, 0f, 3f);
                RgbSlider("R", ref surface.bodyColor.r);
                RgbSlider("G", ref surface.bodyColor.g);
                RgbSlider("B", ref surface.bodyColor.b);
                Slider("散射颜色 R", ref surface.scatter.r, 0f, 0.3f, "0.000");
                Slider("散射颜色 G", ref surface.scatter.g, 0f, 0.3f, "0.000");
                Slider("散射颜色 B", ref surface.scatter.b, 0f, 0.3f, "0.000");
                Toggle("远处融合", ref surface.horizonFade);
            }
            if (GUI.changed) water.SetSurfaceSettings(surface);
        }

        private void DrawClouds()
        {
            environment = sky.GetDebugSettings();
            GUI.changed = false;
            Toggle("体积云", ref environment.cloudsEnabled);
            Slider("覆盖率", ref environment.cloudCoverage, 0f, 1f);
            Slider("云底高度", ref environment.cloudBase, 0f, 2000f, "0", " m");
            Slider("云层厚度", ref environment.cloudThickness, 10f, 1500f, "0", " m");
            Slider("云形尺度系数", ref environment.cloudScale, 0.2f, 3f);
            GUILayout.Label("尺度系数越大，云形越小、越密。", mutedStyle);
            Slider("移动速度", ref environment.cloudSpeed, 0f, 5f);
            GUILayout.Space(8);
            ref var appearance = ref environment.cloudAppearance;
            Foldout("云形与细节", ref cloudShapeOpen);
            if (cloudShapeOpen)
            {
                Slider("云体密度", ref appearance.density, 0.1f, 3f);
                Slider("云团分布尺度系数", ref appearance.weatherScale, 0.25f, 4f);
                Slider("垂直廓形", ref appearance.profile, -1f, 1f);
                GUILayout.Label("从薄层积云过渡到积云和塔状积云。", mutedStyle);
                Slider("云底过渡宽度", ref appearance.bottomFade, 0.02f, 0.25f);
                Slider("边缘侵蚀强度", ref appearance.erosion, 0f, 2f);
                Slider("边缘细节尺度系数", ref appearance.detailScale, 0.25f, 4f);
            }
            Foldout("云层光照", ref cloudLightingOpen);
            if (cloudLightingOpen)
            {
                Slider("前向散射", ref appearance.forwardScattering, 0.2f, 0.9f);
                Slider("云内漫射", ref appearance.diffusion, 0f, 2f);
                Slider("天空补光", ref appearance.skyFill, 0f, 2f);
                float lightSteps = appearance.lightSteps;
                Slider("光照采样步数", ref lightSteps, 4f, 20f, "0");
                appearance.lightSteps = Mathf.RoundToInt(lightSteps);
            }
            GUILayout.Label("渲染质量", sectionStyle);
            float steps = environment.cloudSteps;
            Slider("采样步数", ref steps, 16f, 256f, "0");
            environment.cloudSteps = Mathf.RoundToInt(steps);
            Slider("渲染距离", ref environment.cloudDrawDistance, 1000f, 18000f, "0", " m");
            GUILayout.Label("步数和距离越高，渲染开销越大。", mutedStyle);
            if (GUI.changed) sky.SetDebugSettings(environment);
        }

        private void DrawSky()
        {
            environment = sky.GetDebugSettings();
            GUI.changed = false;
            if (classroomVolume != null)
            {
                var angles = classroomSun.transform.eulerAngles;
                float altitude = Mathf.DeltaAngle(0f, angles.x);
                float azimuth = angles.y;
                Slider("太阳高度", ref altitude, -89f, 89f, "0.0", "°");
                GUILayout.Label(altitude < 0 ? "夜间" : "白天", mutedStyle);
                Slider("太阳方位", ref azimuth, 0f, 360f, "0.0", "°");
                if (GUI.changed) classroomSun.transform.rotation = Quaternion.Euler(altitude, azimuth, 0);
                GUI.changed = false;
                Slider("雨雾程度", ref environment.rain, 0f, 1f);
                if (GUI.changed) sky.SetDebugSettings(environment);
                return;
            }
            float hours = environment.timeOfDay * 24f;
            Slider("昼夜时刻", ref hours, 0f, 24f, "0.00", " h");
            environment.timeOfDay = hours / 24f;
            Slider("太阳方位", ref environment.sunAzimuth, 0f, 360f, "0", "°");
            Slider("太阳光强", ref environment.sunStrength, 0f, 5f);
            Slider("雨雾程度", ref environment.rain, 0f, 1f);
            GUILayout.Label("雨雾同时影响天空散射、云形和体积雾浓度。", mutedStyle);
            if (GUI.changed) sky.SetDebugSettings(environment);
        }

        private void DrawFog()
        {
            environment = sky.GetDebugSettings();
            GUI.changed = false;
            Toggle("体积雾", ref environment.fogEnabled);
            Slider("雾底相对海面高度", ref environment.fogBase, -10f, 512f, "0.0", " m");
            Slider("雾层厚度", ref environment.fogHeight, 1f, 512f, "0", " m");
            Slider("浓度", ref environment.fogDensity, 0f, 10f);
            Slider("光束强度", ref environment.fogBeamStrength, 0f, 12f);
            float steps = environment.fogSteps;
            Slider("采样质量", ref steps, 8f, 48f, "0");
            environment.fogSteps = Mathf.RoundToInt(steps);
            if (GUI.changed) sky.SetDebugSettings(environment);
        }

        private void ResetCurrentTab()
        {
            if (tab == 0 && classroomVolume != null) ResetClassroom();
            else if (tab == 0 && water != null && waterBound)
            {
                seaState = initialSeaState;
                wind = initialWind.Copy();
                surface = initialSurface;
                water.SetDebugSimulation(seaState, wind);
                water.SetSurfaceSettings(surface);
            }
            else if (sky != null && skyBound)
            {
                environment = sky.GetDebugSettings();
                if (tab == 1)
                {
                    environment.cloudsEnabled = initialEnvironment.cloudsEnabled;
                    environment.cloudCoverage = initialEnvironment.cloudCoverage;
                    environment.cloudBase = initialEnvironment.cloudBase;
                    environment.cloudThickness = initialEnvironment.cloudThickness;
                    environment.cloudScale = initialEnvironment.cloudScale;
                    environment.cloudSpeed = initialEnvironment.cloudSpeed;
                    environment.cloudDrawDistance = initialEnvironment.cloudDrawDistance;
                    environment.cloudSteps = initialEnvironment.cloudSteps;
                    environment.cloudAppearance = initialEnvironment.cloudAppearance;
                }
                else if (tab == 2)
                {
                    if (classroomVolume != null) classroomSun.transform.rotation = sunRotation;
                    environment.timeOfDay = initialEnvironment.timeOfDay;
                    environment.sunAzimuth = initialEnvironment.sunAzimuth;
                    environment.sunStrength = initialEnvironment.sunStrength;
                    environment.rain = initialEnvironment.rain;
                }
                else
                {
                    environment.fogEnabled = initialEnvironment.fogEnabled;
                    environment.fogBase = initialEnvironment.fogBase;
                    environment.fogHeight = initialEnvironment.fogHeight;
                    environment.fogDensity = initialEnvironment.fogDensity;
                    environment.fogBeamStrength = initialEnvironment.fogBeamStrength;
                    environment.fogSteps = initialEnvironment.fogSteps;
                }
                sky.SetDebugSettings(environment);
            }
        }

        private void OnDisable()
        {
            if(roomLights) roomLights.CompareBaked=false;
            if (activePanel == this) activePanel = null;
        }

        private void OnDestroy()
        {
            Destroy(panelTexture);
            Destroy(buttonTexture);
            Destroy(selectedTexture);
            Destroy(font);
        }
    }
}

using UnityEngine;

namespace Collection.WorldGI
{
    /// <summary>
    /// Lightweight runtime debug & stylized tuning panel (F2 toggle so it doesn't collide with Classroom F1).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(WorldGiSettings))]
    public sealed class WorldGiDebugPanel : MonoBehaviour
    {
        [SerializeField] private KeyCode toggleKey = KeyCode.F2;
        [SerializeField] private bool visible = true;

        private WorldGiSettings settings;
        private static readonly string[] DebugViewNames =
        {
            "Lighting", "Visibility", "BentNormal", "NearBounce", "PrevRadiance", "HiZ", "Confidence", "FarField", "Specular"
        };

        private void Awake()
        {
            settings = GetComponent<WorldGiSettings>();
        }

        private void Update()
        {
            if (Input.GetKeyDown(toggleKey))
                visible = !visible;
        }

        private void OnGUI()
        {
            if (settings == null)
                return;

            if (!visible)
            {
                if (GUI.Button(new Rect(12, 12, 128, 28), $"WorldGI ({toggleKey})"))
                    visible = true;
                return;
            }

            GUILayout.BeginArea(new Rect(12, 12, 320, 620), GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Label("WorldGI · M1+M2+M3 全层", GUILayout.ExpandWidth(true));
            if (GUILayout.Button("收起", GUILayout.Width(52)))
                visible = false;
            GUILayout.EndHorizontal();

            settings.enabled = GUILayout.Toggle(settings.enabled, "启用 WorldGI");
            settings.nearRadius = DrawSlider("近场半径 (m)", settings.nearRadius, 0.25f, 4.0f);
            settings.sliceCount = Mathf.RoundToInt(DrawSlider("切片数", settings.sliceCount, 1, 4));
            settings.stepsPerSide = Mathf.RoundToInt(DrawSlider("每侧步数", settings.stepsPerSide, 3, 10));
            settings.surfaceThickness = DrawSlider("表面厚度 (m)", settings.surfaceThickness, 0.02f, 0.5f);
            settings.occlusionStrength = DrawSlider("遮蔽强度 V", settings.occlusionStrength, 0f, 1f);
            settings.nearBounceStrength = DrawSlider("近场反弹 ΔG", settings.nearBounceStrength, 0f, 2f);

            GUILayout.Space(6);
            settings.enableFarField = GUILayout.Toggle(settings.enableFarField, "启用 M2 环形体素远场");
            if (settings.enableFarField)
            {
                settings.voxelBaseSize = DrawSlider("体素粒度 (m)", settings.voxelBaseSize, 0.15f, 1.0f);
                settings.farFieldStrength = DrawSlider("远场强度 G_far", settings.farFieldStrength, 0f, 3f);
                settings.farBounceDecay = DrawSlider("多反弹衰减", settings.farBounceDecay, 0f, 0.9f);
                settings.farSkyStrength = DrawSlider("远场天空补光", settings.farSkyStrength, 0f, 2f);
            }

            GUILayout.Space(6);
            settings.enableSpecularGi = GUILayout.Toggle(settings.enableSpecularGi, "启用 M3 Hi-Z SSR 镜面");
            if (settings.enableSpecularGi)
            {
                settings.specularStrength = DrawSlider("镜面反射强度", settings.specularStrength, 0f, 2f);
                settings.ssrMaxDistance = DrawSlider("SSR 追踪距离 (m)", settings.ssrMaxDistance, 2f, 32f);
            }

            GUILayout.Space(6);
            settings.temporalStabilization = GUILayout.Toggle(settings.temporalStabilization, "时域稳定");
            if (settings.temporalStabilization)
            {
                settings.temporalHistoryWeight = DrawSlider("历史权重", settings.temporalHistoryWeight, 0f, 0.95f);
                settings.temporalClampGamma = DrawSlider("防拖影夹紧 γ", settings.temporalClampGamma, 0.5f, 3f);
            }

            GUILayout.Space(6);
            GUILayout.Label("风格化控制 (默认物理中性)");
            settings.bounceSaturation = DrawSlider("色溢饱和度", settings.bounceSaturation, 0f, 2.5f);
            settings.occlusionContrast = DrawSlider("遮蔽对比度", settings.occlusionContrast, 0.5f, 2.5f);
            settings.shadowTintStrength = DrawSlider("暗部染色强度", settings.shadowTintStrength, 0f, 0.5f);

            GUILayout.Space(6);
            GUILayout.Label("调试视图");
            settings.debugView = (WorldGiSettings.DebugView)GUILayout.SelectionGrid(
                (int)settings.debugView, DebugViewNames, 3);

            GUILayout.EndArea();
        }

        private static float DrawSlider(string label, float value, float min, float max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{label}: {value:F2}", GUILayout.Width(138));
            value = GUILayout.HorizontalSlider(value, min, max);
            GUILayout.EndHorizontal();
            return value;
        }
    }
}

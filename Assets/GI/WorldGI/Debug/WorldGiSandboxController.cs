using UnityEngine;

namespace Collection.WorldGI
{
    /// <summary>
    /// Interactive runtime controller for WorldGiSandbox.unity:
    /// - Toggle roof skylight blocks (live world edit + WorldGiEditNotifier)
    /// - Toggle / orbit indoor torch point light
    /// - Toggle dynamic sun rotation (day-night)
    /// - Switch between PBR and Stylized presets
    /// - Left-click break / Right-click place 1m blocks in Play mode
    /// </summary>
    public sealed class WorldGiSandboxController : MonoBehaviour
    {
        public GameObject[] skylightBlocks;
        public Light sunLight;
        public Light torchLight;
        public WorldGiSettings giSettings;
        public Material placedBlockMaterial;

        [Header("Runtime State")]
        public bool skylightOpen;
        public bool torchEnabled = true;
        public bool animateSun;
        public int stylePreset; // 0 = PBR Neutral, 1 = Vibrant Stylized, 2 = Cool Atmospheric

        private Vector3 torchBasePos;
        private float sunAngle = 48f;

        private void Start()
        {
            if (torchLight != null)
                torchBasePos = torchLight.transform.position;
            ApplySkylight(skylightOpen);
            ApplyTorch(torchEnabled);
            ApplyStylePreset(stylePreset);
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Space))
                ApplySkylight(!skylightOpen);
            if (Input.GetKeyDown(KeyCode.L))
                ApplyTorch(!torchEnabled);
            if (Input.GetKeyDown(KeyCode.T))
                animateSun = !animateSun;
            if (Input.GetKeyDown(KeyCode.Alpha1))
                ApplyStylePreset(0);
            if (Input.GetKeyDown(KeyCode.Alpha2))
                ApplyStylePreset(1);
            if (Input.GetKeyDown(KeyCode.Alpha3))
                ApplyStylePreset(2);

            if (animateSun && sunLight != null)
            {
                sunAngle = (sunAngle + Time.deltaTime * 18f) % 180f;
                sunLight.transform.rotation = Quaternion.Euler(Mathf.Lerp(15f, 82f, Mathf.Sin(sunAngle * Mathf.Deg2Rad)), 35f, 0f);
            }

            if (torchEnabled && torchLight != null)
            {
                float t = Time.time * 1.1f;
                torchLight.transform.position = torchBasePos + new Vector3(Mathf.Sin(t) * 1.4f, Mathf.Sin(t * 2f) * 0.25f, Mathf.Cos(t) * 1.2f);
            }

            HandleBlockEditing();
        }

        public void ApplySkylight(bool open)
        {
            skylightOpen = open;
            if (skylightBlocks == null || skylightBlocks.Length == 0)
                return;

            Bounds combined = new Bounds();
            bool hasBounds = false;
            for (int i = 0; i < skylightBlocks.Length; i++)
            {
                var go = skylightBlocks[i];
                if (go == null)
                    continue;
                if (go.TryGetComponent(out Renderer r))
                {
                    if (!hasBounds) { combined = r.bounds; hasBounds = true; }
                    else combined.Encapsulate(r.bounds);
                }
                go.SetActive(!open);
            }

            if (hasBounds)
                WorldGiEditNotifier.NotifyWorldEdited(combined);
        }

        public void ApplyTorch(bool enabledState)
        {
            torchEnabled = enabledState;
            if (torchLight != null)
                torchLight.enabled = enabledState;
        }

        public void ApplyStylePreset(int preset)
        {
            stylePreset = Mathf.Clamp(preset, 0, 2);
            if (giSettings == null)
                return;

            if (stylePreset == 0) // PBR Neutral
            {
                giSettings.bounceSaturation = 1.0f;
                giSettings.occlusionContrast = 1.0f;
                giSettings.shadowTint = Color.black;
                giSettings.shadowTintStrength = 0.0f;
                giSettings.stylizedSpecularScale = 1.0f;
            }
            else if (stylePreset == 1) // Vibrant Stylized Voxel
            {
                giSettings.bounceSaturation = 1.65f;
                giSettings.occlusionContrast = 1.35f;
                giSettings.shadowTint = new Color(0.08f, 0.14f, 0.28f);
                giSettings.shadowTintStrength = 0.14f;
                giSettings.stylizedSpecularScale = 1.15f;
            }
            else // Cool Atmospheric Cave
            {
                giSettings.bounceSaturation = 1.35f;
                giSettings.occlusionContrast = 1.50f;
                giSettings.shadowTint = new Color(0.04f, 0.12f, 0.22f);
                giSettings.shadowTintStrength = 0.22f;
                giSettings.stylizedSpecularScale = 0.85f;
            }
        }

        private void HandleBlockEditing()
        {
            var cam = Camera.main;
            if (cam == null)
                return;

            if (Input.GetMouseButtonDown(0) && !GUIUtility.hotControl.Equals(0))
                return;

            if (Input.GetMouseButtonDown(0))
            {
                Ray ray = cam.ScreenPointToRay(Input.mousePosition);
                if (Physics.Raycast(ray, out RaycastHit hit, 25f) && hit.collider.name.StartsWith("EditableBlock"))
                {
                    Bounds b = hit.collider.bounds;
                    Destroy(hit.collider.gameObject);
                    WorldGiEditNotifier.NotifyWorldEdited(b);
                }
            }
            else if (Input.GetMouseButtonDown(1))
            {
                Ray ray = cam.ScreenPointToRay(Input.mousePosition);
                if (Physics.Raycast(ray, out RaycastHit hit, 25f))
                {
                    Vector3 center = hit.point + hit.normal * 0.5f;
                    Vector3 snapped = new Vector3(Mathf.Round(center.x), Mathf.Round(center.y), Mathf.Round(center.z));
                    var block = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    block.name = "EditableBlock_Placed";
                    block.transform.position = snapped;
                    if (placedBlockMaterial != null && block.TryGetComponent(out Renderer r))
                        r.sharedMaterial = placedBlockMaterial;
                    WorldGiEditNotifier.NotifyWorldEdited(new Bounds(snapped, Vector3.one));
                }
            }
        }

        private void OnGUI()
        {
            GUILayout.BeginArea(new Rect(Screen.width - 270, 12, 258, 220), GUI.skin.box);
            GUILayout.Label("WorldGI · 可编辑沙盒控制");
            if (GUILayout.Button(skylightOpen ? "[Space] 封上洞顶天窗" : "[Space] 敲开洞顶天窗"))
                ApplySkylight(!skylightOpen);
            if (GUILayout.Button(torchEnabled ? "[L] 关闭室内火把" : "[L] 开启室内火把"))
                ApplyTorch(!torchEnabled);
            if (GUILayout.Button(animateSun ? "[T] 暂停太阳昼夜" : "[T] 开启太阳昼夜"))
                animateSun = !animateSun;

            GUILayout.Space(4);
            GUILayout.Label("风格预设 [1/2/3]");
            int nextPreset = GUILayout.SelectionGrid(stylePreset, new[] { "PBR 写实", "活力风格化", "冷调洞穴" }, 3);
            if (nextPreset != stylePreset)
                ApplyStylePreset(nextPreset);

            GUILayout.Label("左键敲掉方块 / 右键放置方块");
            GUILayout.EndArea();
        }
    }
}

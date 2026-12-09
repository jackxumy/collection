using UnityEngine;
using UnityEngine.Rendering.Universal;
using Collection.WorldGI;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Scene bootstrap & interactive GI controller for WorldGiSandbox.unity.
    /// Owns the chunked VoxelWorld, VoxelPlayer, VoxelSandboxHUD, sun/torch lights,
    /// and exposes clean M4 test APIs (ApplySkylight, ApplyDoorway, ApplyTorch, ApplyStylePreset).
    /// </summary>
    public sealed class VoxelSandboxBootstrap : MonoBehaviour
    {
        [Header("Scene References")]
        public Camera mainCamera;
        public Light sunLight;
        public Light torchLight;
        public WorldGiSettings giSettings;

        [Header("Sandbox World Settings")]
        public int worldSeed = 314159;
        [Range(2, 7)] public int viewDistance = 5;
        [Range(1, 4)] public int initialSyncRadius = 2;
        public bool startWithDoorwayOpen = true;
        public bool startWithSkylightOpen = false;
        public bool torchEnabled = true;
        public bool orbitTorch = false;
        public bool animateSun = false;
        public int stylePreset = 0;

        public VoxelWorld World { get; private set; }
        public VoxelPlayer Player { get; private set; }
        public VoxelSandboxHUD Hud { get; private set; }

        public string CurrentPresetName =>
            stylePreset == 1 ? "活力风格化" : (stylePreset == 2 ? "冷调洞穴" : "PBR 写实");

        private Vector3 torchBasePos;
        private float sunAngle = 56f;
        private bool bootstrapped;

        private void Start()
        {
            EnsureBootstrapped(Application.isPlaying ? initialSyncRadius : 2);
        }

        public void EnsureBootstrapped(int syncRadius = 2)
        {
            if (bootstrapped && World != null)
                return;

            if (mainCamera == null)
                mainCamera = Camera.main;
            if (giSettings == null && mainCamera != null)
                giSettings = mainCamera.GetComponent<WorldGiSettings>();

            // Sync runtime GI defaults with the uniform 1.0m 128x64x128 2-sided no-LOD voxel grid even if the scene wasn't rebuilt yet.
            if (giSettings != null && (giSettings.voxelBaseSize < 0.95f || giSettings.nearBounceStrength > 0.5f || giSettings.ssrMinSmoothness < 0.55f || giSettings.farSkyColor.r < 0.50f))
            {
                giSettings.voxelBaseSize = 1.0f;
                giSettings.nearRadius = 0.75f;
                giSettings.sliceCount = 3;
                giSettings.occlusionStrength = 0.42f;
                giSettings.nearBounceStrength = 0.28f;
                giSettings.farFieldStrength = 1.35f;
                giSettings.farBounceDecay = 0.82f;
                giSettings.farSkyStrength = 0.75f;
                giSettings.farSkyColor = new Color(0.58f, 0.64f, 0.72f);
                giSettings.ssrMinSmoothness = 0.62f;
            }

            if (sunLight != null)
            {
                var urpLight = sunLight.GetComponent<UniversalAdditionalLightData>();
                if (urpLight == null)
                    urpLight = sunLight.gameObject.AddComponent<UniversalAdditionalLightData>();
                urpLight.usePipelineSettings = false;
                sunLight.shadowBias = 0.03f;
                sunLight.shadowNormalBias = 0.04f;
            }
            if (torchLight != null)
                torchBasePos = torchLight.transform.position;

            // Create or reuse VoxelWorld
            World = GetComponentInChildren<VoxelWorld>();
            if (World == null)
            {
                var worldGo = new GameObject("Voxel World");
                worldGo.transform.SetParent(transform, false);
                World = worldGo.AddComponent<VoxelWorld>();
            }
            World.seed = worldSeed;
            World.viewDistance = viewDistance;
            World.collisionDistance = Mathf.Min(3, viewDistance);
            World.Initialize();

            Vector3 spawnPos = new Vector3(0.5f, VoxelTerrainGenerator.CaveFloorY + 1.05f, -3.5f);
            World.BuildAreaImmediate(spawnPos, syncRadius);

            if (Application.isPlaying && mainCamera != null)
            {
                var playerGo = new GameObject("Sandbox Player");
                playerGo.transform.SetParent(transform, false);
                Player = playerGo.AddComponent<VoxelPlayer>();
                Player.Initialize(World, mainCamera, spawnPos, 0f, 6f);
                World.focusTarget = playerGo.transform;

                Hud = gameObject.GetComponent<VoxelSandboxHUD>();
                if (Hud == null) Hud = gameObject.AddComponent<VoxelSandboxHUD>();
                Hud.player = Player;
                Hud.bootstrap = this;
            }
            else if (mainCamera != null)
            {
                World.focusTarget = mainCamera.transform;
            }

            ApplyDoorway(startWithDoorwayOpen);
            ApplySkylight(startWithSkylightOpen);
            ApplyTorch(torchEnabled);
            ApplyStylePreset(stylePreset);

            bootstrapped = true;
        }

        private void Update()
        {
            if (!bootstrapped)
                return;

            if (Input.GetKeyDown(KeyCode.K))
                ApplySkylight(!World.SkylightOpen);
            if (Input.GetKeyDown(KeyCode.O))
                ApplyDoorway(!World.DoorwayOpen);
            if (Input.GetKeyDown(KeyCode.L))
                ApplyTorch(!torchEnabled);
            if (Input.GetKeyDown(KeyCode.T))
                animateSun = !animateSun;
            if (Input.GetKeyDown(KeyCode.F6))
                ApplyStylePreset(0);
            if (Input.GetKeyDown(KeyCode.F7))
                ApplyStylePreset(1);
            if (Input.GetKeyDown(KeyCode.F8))
                ApplyStylePreset(2);

            if (animateSun && sunLight != null)
            {
                sunAngle = (sunAngle + Time.deltaTime * 14f) % 360f;
                float pitch = Mathf.Sin(sunAngle * Mathf.Deg2Rad) * 75f;
                SetSunPitch(pitch);
            }

            if (torchEnabled && orbitTorch && torchLight != null && Application.isPlaying)
            {
                float t = Time.time * 1.15f;
                torchLight.transform.position = torchBasePos + new Vector3(
                    Mathf.Sin(t) * 1.1f,
                    Mathf.Sin(t * 2.1f) * 0.18f,
                    Mathf.Cos(t) * 0.9f);
            }
        }

        public void ApplySkylight(bool open)
        {
            if (World != null)
                World.SetLandmarkSkylight(open);
        }

        public void ApplyDoorway(bool open)
        {
            if (World != null)
                World.SetLandmarkDoorway(open);
        }

        public void ApplyTorch(bool enabledState)
        {
            torchEnabled = enabledState;
            if (torchLight != null)
                torchLight.enabled = enabledState;
            if (World != null)
                World.SetCornellCeilingLight(enabledState);
        }

        public void SetSunPitch(float pitchDegrees)
        {
            if (sunLight == null) return;
            sunLight.transform.rotation = Quaternion.Euler(pitchDegrees, 28f, 0f);
            float dayFactor = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-8f, 22f, pitchDegrees));
            sunLight.intensity = Mathf.Lerp(0.05f, 2.0f, dayFactor);
            sunLight.color = Color.Lerp(new Color(1.0f, 0.56f, 0.28f), new Color(1.0f, 0.95f, 0.86f), Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(4f, 35f, pitchDegrees)));
            if (giSettings != null && giSettings.overrideFarSkyColor)
            {
                giSettings.farSkyColor = Color.Lerp(new Color(0.03f, 0.05f, 0.11f), new Color(0.58f, 0.64f, 0.72f), dayFactor);
            }
        }

        public void ApplyStylePreset(int preset)
        {
            stylePreset = Mathf.Clamp(preset, 0, 2);
            if (giSettings == null)
                return;

            if (stylePreset == 0) // PBR Neutral (vivid physical color bleeding)
            {
                giSettings.bounceSaturation = 1.25f;
                giSettings.occlusionContrast = 1.0f;
                giSettings.shadowTint = Color.black;
                giSettings.shadowTintStrength = 0.0f;
                giSettings.stylizedSpecularScale = 1.0f;
            }
            else if (stylePreset == 1) // Vibrant Stylized Voxel
            {
                giSettings.bounceSaturation = 1.55f;
                giSettings.occlusionContrast = 1.20f;
                giSettings.shadowTint = new Color(0.06f, 0.10f, 0.18f);
                giSettings.shadowTintStrength = 0.04f;
                giSettings.stylizedSpecularScale = 1.05f;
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
    }
}

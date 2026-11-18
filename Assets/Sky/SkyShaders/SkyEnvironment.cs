using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class SkyEnvironment : MonoBehaviour
    {
        [SerializeField, Range(0f, 1f)] private float timeOfDay = 0.31f;
        [SerializeField] private Light sun;
        [SerializeField] private Shader reflectionShader;
        [SerializeField] private Water reflectionOcean;

        [SerializeField, Range(0f, 360f)] private float sunAzimuth = 30f;
        [SerializeField, Range(0f, 5f)] private float sunStrength = 1.65f;
        [SerializeField, Range(0f, 1f)] private float rain;
        [SerializeField] private bool cloudsEnabled = true;
        [SerializeField, Range(0f, 1f)] private float cloudCoverage = 0.34f;
        [SerializeField, Min(0f)] private float cloudBase = 195f;
        [SerializeField, Min(1f)] private float cloudThickness = 245f;
        [SerializeField, Range(0.2f, 3f)] private float cloudScale = 0.68f;
        [SerializeField, Range(0f, 5f)] private float cloudSpeed = 1f;
        [SerializeField, Range(16, 256)] private int cloudSteps = 152;
        [SerializeField, Range(1000f, 18000f)] private float cloudDrawDistance = 6000f;
        [SerializeField] private CloudAppearance cloudAppearance = new CloudAppearance
        {
            density = 0.62f, weatherScale = 0.90f, profile = 0.40f, bottomFade = 0.065f,
            erosion = 0.72f, detailScale = 1.18f, forwardScattering = 0.70f,
            diffusion = 0.90f, skyFill = 1f, lightSteps = 12
        };
        [Header("Volumetric fog")]
        [SerializeField] private bool fogEnabled = true;
        [SerializeField, Range(-10f, 512f)] private float fogBase;
        [SerializeField, Range(1f, 512f)] private float fogHeight = 14f;
        [SerializeField, Range(0f, 10f)] private float fogDensity = 1f;
        [SerializeField, Range(0f, 12f)] private float fogBeamStrength = 8f;
        [SerializeField, Range(8, 48)] private int fogSteps = 24;
        private bool environmentDirty;
        private static readonly int OceanHorizonPlaneId = Shader.PropertyToID("_OceanHorizonPlane");
        private const int ReflectionSize = 256;
        private static readonly Vector3[] FaceForward =
        {
            Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back
        };
        private static readonly Vector3[] FaceUp =
        {
            Vector3.up, Vector3.up, Vector3.back, Vector3.forward, Vector3.up, Vector3.up
        };
        private SkyTextureLoader atmosphere;
        private float lastTimeOfDay = -1f;
        private float lastSeaLevel;
        private Camera viewCamera;
        private Material captureMaterial;
        private RenderTexture skyReflection;
        private readonly FogCloudShadowCapture fogCloudShadow = new FogCloudShadowCapture();
        private Vector3 sunDirection;
        private MaterialPropertyBlock faceProperties;
        private double captureTime = double.NegativeInfinity;
        private Vector3 captureOrigin;

        private void OnEnable()
        {
            var data = new SkyTextureLoader();
            try
            {
                data.Load();
                atmosphere = data;
            }
            catch
            {
                data.Dispose();
                throw;
            }

            Shader.SetGlobalFloat("_PlanetModeEnabled", 0);
            Shader.SetGlobalFloat("_VoxelAltitudeOffset", 0);
            viewCamera = GetComponent<Camera>();
            if (reflectionOcean == null)
                reflectionOcean = FindFirstObjectByType<Water>();
            ApplyEnvironment();
            RenderPipelineManager.beginCameraRendering += BindOceanHorizon;
            if (viewCamera != null && reflectionShader != null && reflectionShader.isSupported &&
                SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf))
            {
                captureMaterial = CoreUtils.CreateEngineMaterial(reflectionShader);
                faceProperties = new MaterialPropertyBlock();
                RenderPipelineManager.beginCameraRendering += CaptureSky;
            }
        }

        private void Update()
        {
            if (atmosphere == null)
                return;
            if (environmentDirty || timeOfDay != lastTimeOfDay || SeaLevel != lastSeaLevel)
                ApplyEnvironment();
            Shader.SetGlobalFloat("_VoxelTime", Time.time);
        }

        [Serializable]
        public struct CloudAppearance
        {
            [Range(0.1f, 3f)] public float density;
            [Range(0.25f, 4f)] public float weatherScale;
            [Range(-1f, 1f)] public float profile;
            [Range(0.02f, 0.25f)] public float bottomFade;
            [Range(0f, 2f)] public float erosion;
            [Range(0.25f, 4f)] public float detailScale;
            [Range(0.2f, 0.9f)] public float forwardScattering;
            [Range(0f, 2f)] public float diffusion;
            [Range(0f, 2f)] public float skyFill;
            [Range(4, 20)] public int lightSteps;

            internal void Clamp()
            {
                density = Mathf.Clamp(density, 0.1f, 3f);
                weatherScale = Mathf.Clamp(weatherScale, 0.25f, 4f);
                profile = Mathf.Clamp(profile, -1f, 1f);
                bottomFade = Mathf.Clamp(bottomFade, 0.02f, 0.25f);
                erosion = Mathf.Clamp(erosion, 0f, 2f);
                detailScale = Mathf.Clamp(detailScale, 0.25f, 4f);
                forwardScattering = Mathf.Clamp(forwardScattering, 0.2f, 0.9f);
                diffusion = Mathf.Clamp(diffusion, 0f, 2f);
                skyFill = Mathf.Clamp(skyFill, 0f, 2f);
                lightSteps = Mathf.Clamp(lightSteps, 4, 20);
            }
        }

        [Serializable]
        public struct DebugSettings
        {
            public float timeOfDay, sunAzimuth, sunStrength, rain;
            public bool cloudsEnabled;
            public float cloudCoverage, cloudBase, cloudThickness, cloudScale, cloudSpeed, cloudDrawDistance;
            public int cloudSteps;
            public CloudAppearance cloudAppearance;
            public bool fogEnabled;
            public float fogBase, fogHeight, fogDensity, fogBeamStrength;
            public int fogSteps;
        }

        public DebugSettings GetDebugSettings() => new DebugSettings
        {
            timeOfDay = timeOfDay, sunAzimuth = sunAzimuth, sunStrength = sunStrength, rain = rain,
            cloudsEnabled = cloudsEnabled, cloudCoverage = cloudCoverage, cloudBase = cloudBase,
            cloudThickness = cloudThickness, cloudScale = cloudScale, cloudSpeed = cloudSpeed,
            cloudDrawDistance = cloudDrawDistance, cloudSteps = cloudSteps,
            cloudAppearance = cloudAppearance,
            fogEnabled = fogEnabled, fogBase = fogBase, fogHeight = fogHeight,
            fogDensity = fogDensity, fogBeamStrength = fogBeamStrength, fogSteps = fogSteps
        };

        public void SetDebugSettings(DebugSettings settings)
        {
            timeOfDay = Mathf.Clamp01(settings.timeOfDay);
            sunAzimuth = Mathf.Repeat(settings.sunAzimuth, 360f);
            sunStrength = Mathf.Clamp(settings.sunStrength, 0f, 5f);
            rain = Mathf.Clamp01(settings.rain);
            cloudsEnabled = settings.cloudsEnabled;
            cloudCoverage = Mathf.Clamp01(settings.cloudCoverage);
            cloudBase = Mathf.Max(0f, settings.cloudBase);
            cloudThickness = Mathf.Max(1f, settings.cloudThickness);
            cloudScale = Mathf.Clamp(settings.cloudScale, 0.2f, 3f);
            cloudSpeed = Mathf.Clamp(settings.cloudSpeed, 0f, 5f);
            cloudSteps = Mathf.Clamp(settings.cloudSteps, 16, 256);
            cloudDrawDistance = Mathf.Clamp(settings.cloudDrawDistance, 1000f, 18000f);
            cloudAppearance = settings.cloudAppearance;
            cloudAppearance.Clamp();
            fogEnabled = settings.fogEnabled;
            fogBase = Mathf.Clamp(settings.fogBase, -10f, 512f);
            fogHeight = Mathf.Clamp(settings.fogHeight, 1f, 512f);
            fogDensity = Mathf.Clamp(settings.fogDensity, 0f, 10f);
            fogBeamStrength = Mathf.Clamp(settings.fogBeamStrength, 0f, 12f);
            fogSteps = Mathf.Clamp(settings.fogSteps, 8, 48);
            environmentDirty = true;
        }

        private void OnValidate() => environmentDirty = true;

        private float SeaLevel => reflectionOcean != null ? reflectionOcean.transform.position.y : 0f;

        private void BindOceanHorizon(ScriptableRenderContext context, Camera camera)
        {
            bool visible = reflectionOcean != null && reflectionOcean.HasVisibleSurface &&
                !camera.orthographic && (camera.cullingMask & (1 << reflectionOcean.gameObject.layer)) != 0 &&
                (camera.cameraType == CameraType.SceneView ||
                    (camera.cameraType == CameraType.Game && camera.clearFlags == CameraClearFlags.Skybox));
            Shader.SetGlobalVector(OceanHorizonPlaneId, new Vector4(SeaLevel, visible ? 1f : 0f, 0f, 0f));
        }

        private void ApplyEnvironment()
        {
            if (atmosphere == null)
                return;
            environmentDirty = false;
            Shader.SetGlobalFloat("_VoxelRain", rain);
            Shader.SetGlobalFloat("_VoxelCloudsEnabled", cloudsEnabled ? 1f : 0f);
            Shader.SetGlobalFloat("_VoxelCloudCoverage", cloudCoverage);
            Shader.SetGlobalFloat("_VoxelCloudSteps", cloudSteps);
            Shader.SetGlobalFloat("_VoxelCloudDrawDistance", cloudDrawDistance);
            cloudAppearance.Clamp();
            Shader.SetGlobalVector("_CloudShapeControls", new Vector4(cloudAppearance.profile,
                cloudAppearance.bottomFade, cloudAppearance.erosion, cloudAppearance.detailScale));
            Shader.SetGlobalVector("_CloudLightControls", new Vector4(cloudAppearance.forwardScattering,
                cloudAppearance.diffusion, cloudAppearance.skyFill, cloudAppearance.lightSteps));
            Shader.SetGlobalVector("_CloudDensityControls", new Vector4(cloudAppearance.density,
                cloudAppearance.weatherScale, 0f, 0f));
            Shader.SetGlobalVector("_VoxelCloudLayer", new Vector4(cloudBase,
                cloudBase + cloudThickness, cloudScale, cloudSpeed));
            lastSeaLevel = SeaLevel;
            float bottom = lastSeaLevel + fogBase;
            // WorldEngine's saturating aerosol strength, with rain increasing the amount of suspended droplets.
            float strength = fogEnabled ? fogDensity * (1f + rain) : 0f;
            float effective = 6f * (1f - Mathf.Exp(-strength / 6f));
            Shader.SetGlobalVector("_WorldFogLayer", new Vector4(bottom, bottom + fogHeight,
                0.004f * effective * effective, fogSteps));
            Shader.SetGlobalFloat("_WorldFogBeamStrength", fogBeamStrength / 8f);
            UpdateSkyLight();
        }

        private void UpdateSkyLight()
        {
            captureTime = double.NegativeInfinity;
            fogCloudShadow.Invalidate();
            lastTimeOfDay = timeOfDay;
            Quaternion rotation = Quaternion.Euler(timeOfDay * 360f - 90f, sunAzimuth, 0f);
            Vector3 direction = sunDirection = rotation * Vector3.back;
            float daylight = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.08f, 0.25f, direction.y));
            float night = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.18f, 0.04f, direction.y));
            atmosphere.Lighting(transform.position.y, direction, out Color solar, out Color lunar, out _);
            Color direct = daylight > 0.03f ? solar * sunStrength : lunar * 3f;
            atmosphere.Lighting(cloudBase + cloudThickness * 0.5f, direction,
                out Color cloudSolar, out Color cloudLunar, out Color cloudSky);
            atmosphere.Lighting(lastSeaLevel + fogBase + fogHeight * 0.5f, direction,
                out Color fogSolar, out _, out Color fogSky);

            Shader.SetGlobalVector("_VoxelSunDirection", direction);
            Shader.SetGlobalVector("_VoxelSunColor", direct);
            Shader.SetGlobalFloat("_OceanSunStrength", sunStrength);
            Shader.SetGlobalFloat("_VoxelDaylight", daylight);
            Shader.SetGlobalVector("_VoxelCloudLightColor", cloudSolar * sunStrength);
            Shader.SetGlobalVector("_VoxelCloudMoonColor", cloudLunar * 3f);
            Shader.SetGlobalVector("_VoxelCloudSkyColor", cloudSky + new Color(0.035f, 0.05f, 0.08f) * night);
            Shader.SetGlobalVector("_WorldFogSun", fogSolar * sunStrength);
            Shader.SetGlobalVector("_WorldFogSky", fogSky + new Color(0.035f, 0.05f, 0.08f) * night);

            if (sun != null && Application.IsPlaying(gameObject))
            {
                sun.transform.rotation = daylight > 0.03f ? rotation : Quaternion.LookRotation(direction);
                sun.intensity = Mathf.Max(direct.r, Mathf.Max(direct.g, direct.b));
                sun.color = sun.intensity > 1e-5f ? (direct / sun.intensity).gamma : Color.white;
            }
        }

        private void CaptureSky(ScriptableRenderContext context, Camera camera)
        {
            if (camera != viewCamera && camera.cameraType != CameraType.SceneView)
                return;

            double now = Time.realtimeSinceStartupAsDouble;
            CaptureFogCloudShadow(context, camera, now);
            // The incident sky belongs to the water surface. Probing from the
            // eye inside a cloud projects nearby droplets into the ocean's lighting.
            Vector3 origin = viewCamera.transform.position;
            origin.y = SeaLevel;
            // Reuse the probe as the viewer climbs and update it as the water plane moves.
            double elapsed = now - captureTime;
            if (skyReflection != null && skyReflection.IsCreated() && elapsed < 4.0 &&
                origin.y == captureOrigin.y &&
                (elapsed < 0.5 || (origin - captureOrigin).sqrMagnitude < 625f))
                return;

            if (skyReflection == null)
            {
                skyReflection = new RenderTexture(ReflectionSize, ReflectionSize, 0,
                    RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                {
                    name = "Ocean sky reflection",
                    hideFlags = HideFlags.HideAndDontSave,
                    dimension = TextureDimension.Cube,
                    useMipMap = true,
                    autoGenerateMips = false,
                    filterMode = FilterMode.Trilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
            }
            if (!skyReflection.IsCreated() && !skyReflection.Create())
                return;

            CommandBuffer commands = CommandBufferPool.Get("Capture ocean sky reflection");
            commands.SetGlobalFloat("_VoxelReflectionPass", 1f);
            faceProperties.SetVector("_OceanReflectionOrigin", origin);
            for (int face = 0; face < FaceForward.Length; face++)
            {
                faceProperties.SetVector("_OceanFaceForward", FaceForward[face]);
                faceProperties.SetVector("_OceanFaceUp", FaceUp[face]);
                faceProperties.SetVector("_OceanFaceRight", Vector3.Cross(FaceUp[face], FaceForward[face]));
                commands.SetRenderTarget(skyReflection, 0, (CubemapFace)face);
                commands.SetViewport(new Rect(0, 0, ReflectionSize, ReflectionSize));
                commands.DrawProcedural(Matrix4x4.identity, captureMaterial, 0, MeshTopology.Triangles, 3, 1, faceProperties);
            }
            commands.GenerateMips(skyReflection);
            commands.SetGlobalTexture("_OceanSkyReflection", skyReflection);
            commands.SetGlobalFloat("_OceanSkyReflectionSize", skyReflection.width);
            commands.SetGlobalFloat("_OceanSkyReflectionReady", 1f);
            commands.SetGlobalFloat("_VoxelReflectionPass", 0f);
            context.ExecuteCommandBuffer(commands);
            CommandBufferPool.Release(commands);
            captureTime = now;
            captureOrigin = origin;
        }

        private void CaptureFogCloudShadow(ScriptableRenderContext context, Camera camera, double now)
        {
            if (!fogEnabled || fogDensity <= 0f || !cloudsEnabled || cloudCoverage <= 0f ||
                sunDirection.y <= 0.002f)
            {
                fogCloudShadow.Disable();
                return;
            }

            Vector3 eye = camera.transform.position;
            float altitude = Mathf.Clamp(eye.y, SeaLevel + fogBase, SeaLevel + fogBase + fogHeight);
            float travel = Mathf.Clamp((cloudBase - altitude) / sunDirection.y, 0f, cloudDrawDistance);
            Vector2 center = new Vector2(eye.x + travel * sunDirection.x, eye.z + travel * sunDirection.z);
            fogCloudShadow.Capture(context, captureMaterial, center, cloudSpeed != 0f, now);
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= BindOceanHorizon;
            RenderPipelineManager.beginCameraRendering -= CaptureSky;
            Shader.SetGlobalVector(OceanHorizonPlaneId, Vector4.zero);
            Shader.SetGlobalFloat("_VoxelCloudsEnabled", 0f);
            Shader.SetGlobalVector("_WorldFogLayer", Vector4.zero);
            fogCloudShadow.Release();
            Shader.SetGlobalFloat("_OceanSkyReflectionReady", 0f);
            if (skyReflection != null)
                skyReflection.Release();
            CoreUtils.Destroy(skyReflection);
            CoreUtils.Destroy(captureMaterial);
            skyReflection = null;
            captureMaterial = null;
            atmosphere?.Dispose();
            atmosphere = null;
        }
    }
}

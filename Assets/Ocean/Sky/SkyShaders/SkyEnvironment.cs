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
        [SerializeField] private bool atmosphereOnly;
        [SerializeField] private Transform weatherShelter;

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
        private Color clearSunColor;
        private float clearSunStrength;
        private bool refreshAmbient;
        private double ambientUpdateAfter;

        private void QueueAmbientUpdate()
        {
            // Keep direct sunlight live during a drag. The sheltered scene only
            // needs a new environment probe when the controls settle.
            refreshAmbient = true;
            ambientUpdateAfter = Time.realtimeSinceStartupAsDouble + (weatherShelter ? 0.15 : 0.0);
        }
        private Color sceneSolarRadiance;
        private Camera sunlightCamera;
        private float savedLightIntensity;
        private Color savedLightColor;
        private Bounds shelterBounds;
        private bool hasShelter;
        private static readonly int ShelterMin = Shader.PropertyToID("_WeatherShelterMin");
        private static readonly int ShelterMax = Shader.PropertyToID("_WeatherShelterMax");
        internal int SkyCaptureRevision { get; private set; }
        internal bool IsAtmosphereOnly => atmosphereOnly;

        internal Color DiffuseSkyIrradiance()
        {
            if (atmosphere == null)
                return RenderSettings.ambientSkyColor.linear;
            Vector3 direction = sun ? -sun.transform.forward : sunDirection;
            atmosphere.Lighting(0f, direction, out _, out _, out Color sky);
            return sky;
        }

        internal RenderTexture CapturedAtmosphere => atmosphereOnly && isActiveAndEnabled &&
            skyReflection != null && skyReflection.IsCreated() && !double.IsNegativeInfinity(captureTime)
            ? skyReflection : null;

        private void OnEnable()
        {
            var data = new SkyTextureLoader();
            try
            {
                if (atmosphereOnly && weatherShelter == null)
                    data.LoadAtmosphere();
                else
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
            if (viewCamera == null && atmosphereOnly)
                viewCamera = Camera.main;
            if (weatherShelter != null)
            {
                foreach (var renderer in weatherShelter.GetComponentsInChildren<Renderer>())
                {
                    if (!hasShelter)
                        shelterBounds = renderer.bounds;
                    else
                        shelterBounds.Encapsulate(renderer.bounds);
                    hasShelter = true;
                }
            }
            if (!atmosphereOnly && reflectionOcean == null)
                reflectionOcean = FindFirstObjectByType<Water>();
            if (atmosphereOnly)
            {
                if (viewCamera == null)
                    viewCamera = Camera.main;
                if (ApplySceneAtmosphere())
                    UnityEngine.DynamicGI.UpdateEnvironment();
                RenderPipelineManager.beginCameraRendering += BindSceneAtmosphere;
                RenderPipelineManager.endCameraRendering += RestoreSceneSun;
            }
            else
            {
                ApplyEnvironment();
                RenderPipelineManager.beginCameraRendering += BindOceanHorizon;
            }
            if (viewCamera != null && reflectionShader != null && reflectionShader.isSupported &&
                SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf))
            {
                captureMaterial = CoreUtils.CreateEngineMaterial(reflectionShader);
                CoreUtils.SetKeyword(captureMaterial, "OCEAN_VOLUME_LOD", !atmosphereOnly);
                faceProperties = new MaterialPropertyBlock();
                RenderPipelineManager.beginCameraRendering += CaptureSky;
            }
        }

        private void Update()
        {
            if (atmosphere == null)
                return;
            if (atmosphereOnly)
            {
                if (ApplySceneAtmosphere())
                    QueueAmbientUpdate();
                if (refreshAmbient && Time.realtimeSinceStartupAsDouble >= ambientUpdateAfter)
                {
                    refreshAmbient = false;
                    UnityEngine.DynamicGI.UpdateEnvironment();
                }
                return;
            }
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

        private bool UsesSceneAtmosphere(Camera camera) =>
            camera != null && (camera.gameObject.scene == gameObject.scene || camera.cameraType == CameraType.SceneView) &&
            UnityEngine.SceneManagement.SceneManager.GetActiveScene() == gameObject.scene &&
            RenderSettings.skybox != null && RenderSettings.skybox.shader.name == "Sky/Procedural";

        private void BindSceneAtmosphere(ScriptableRenderContext context, Camera camera)
        {
            if (UsesSceneAtmosphere(camera))
            {
                if (viewCamera == null && camera.cameraType == CameraType.Game)
                    viewCamera = camera;
                if (ApplySceneAtmosphere())
                    QueueAmbientUpdate();
                Shader.SetGlobalFloat("_ClassroomWindowSkyReady", CapturedAtmosphere != null ? 1f : 0f);
                if (CapturedAtmosphere != null)
                    Shader.SetGlobalTexture("_ClassroomWindowSky", CapturedAtmosphere);
                if (sun != null && sun.isActiveAndEnabled)
                {
                    sunlightCamera = camera;
                    savedLightIntensity = sun.intensity;
                    savedLightColor = sun.color;
                    sun.intensity = Mathf.Max(sceneSolarRadiance.r, Mathf.Max(sceneSolarRadiance.g, sceneSolarRadiance.b));
                    if (sun.intensity > 1e-5f)
                        sun.color = (sceneSolarRadiance / sun.intensity).gamma;
                }
            }
        }

        private void RestoreSceneSun(ScriptableRenderContext context, Camera camera)
        {
            if (sunlightCamera == null || sunlightCamera != camera)
                return;
            sunlightCamera = null;
            if (!sun)
                return;
            sun.intensity = savedLightIntensity;
            sun.color = savedLightColor;
        }

        private static float SunAboveHorizon(Vector3 direction) =>
            Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0f, 0.07f, direction.y));

        private bool ApplySceneAtmosphere()
        {
            if (!UsesSceneAtmosphere(viewCamera))
                return false;
            Vector3 direction = sun != null ? -sun.transform.forward :
                Quaternion.Euler(timeOfDay * 360f - 90f, sunAzimuth, 0f) * Vector3.back;
            float strength = sun != null ? sun.intensity : sunStrength;
            Color color = sun != null ? sun.color.linear * strength : Color.white * strength;
            bool changed = environmentDirty || direction != sunDirection || strength != clearSunStrength || color != clearSunColor;
            if (changed)
            {
                captureTime = double.NegativeInfinity;
                environmentDirty = false;
                sunDirection = direction;
                clearSunStrength = strength;
                clearSunColor = color;
                atmosphere.Lighting(0f, direction, out Color solar, out _, out _);
                // Calibrate against the scene's authored 26-degree daytime light.
                var referenceDirection = new Vector3(0f, Mathf.Sin(26f * Mathf.Deg2Rad), Mathf.Cos(26f * Mathf.Deg2Rad));
                atmosphere.Lighting(0f, referenceDirection, out Color reference, out _, out _);
                sceneSolarRadiance = new Color(solar.r / Mathf.Max(0.01f, reference.r),
                    solar.g / Mathf.Max(0.01f, reference.g), solar.b / Mathf.Max(0.01f, reference.b)) *
                    color * SunAboveHorizon(direction);
                sceneSolarRadiance.a = 1f;
                ApplyWeather();
                BindWeatherLighting(direction, strength);
            }
            Shader.SetGlobalTexture("_AtmosphereScatteringLut", atmosphere.Atmosphere);
            Shader.SetGlobalVector("_VoxelSunDirection", direction);
            Shader.SetGlobalVector("_VoxelSunColor", sceneSolarRadiance);
            Shader.SetGlobalFloat("_OceanSunStrength", strength);
            Shader.SetGlobalFloat("_VoxelDaylight", Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.08f, 0.25f, direction.y)));
            Shader.SetGlobalFloat("_VoxelTime", Time.time);
            Shader.SetGlobalFloat("_VoxelCloudsEnabled", hasShelter && cloudsEnabled ? 1f : 0f);
            Shader.SetGlobalFloat("_PlanetModeEnabled", 0f);
            Shader.SetGlobalFloat("_VoxelAltitudeOffset", 0f);
            if (!hasShelter)
                Shader.SetGlobalVector("_WorldFogLayer", Vector4.zero);
            Shader.SetGlobalVector(OceanHorizonPlaneId, Vector4.zero);
            var min = shelterBounds.min;
            Shader.SetGlobalVector(ShelterMin, new Vector4(min.x, min.y, min.z, hasShelter ? 1f : 0f));
            Shader.SetGlobalVector(ShelterMax, shelterBounds.max);
            return changed;
        }

        private void BindOceanHorizon(ScriptableRenderContext context, Camera camera)
        {
            Shader.SetGlobalVector(ShelterMin, Vector4.zero);
            bool visible = reflectionOcean != null && reflectionOcean.HasVisibleSurface &&
                !camera.orthographic && (camera.cullingMask & (1 << reflectionOcean.gameObject.layer)) != 0 &&
                (camera.cameraType == CameraType.SceneView ||
                    (camera.cameraType == CameraType.Game && camera.clearFlags == CameraClearFlags.Skybox));
            Shader.SetGlobalVector(OceanHorizonPlaneId, new Vector4(SeaLevel, visible ? 1f : 0f,
                visible && !reflectionOcean.IsWireframe ? reflectionOcean.SurfaceReach : 0f, 0f));
        }

        private void ApplyEnvironment()
        {
            if (atmosphere == null)
                return;
            environmentDirty = false;
            ApplyWeather();
            UpdateSkyLight();
        }

        private void ApplyWeather()
        {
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
            float floor = hasShelter ? Mathf.Max(cloudBase, shelterBounds.max.y + 0.5f) : cloudBase;
            Shader.SetGlobalVector("_VoxelCloudLayer", new Vector4(floor,
                floor + cloudThickness, cloudScale, cloudSpeed));
            lastSeaLevel = SeaLevel;
            float bottom = lastSeaLevel + fogBase;
            // WorldEngine's saturating aerosol strength, with rain increasing the amount of suspended droplets.
            float strength = fogEnabled ? fogDensity * (1f + rain) : 0f;
            float effective = 6f * (1f - Mathf.Exp(-strength / 6f));
            Shader.SetGlobalVector("_WorldFogLayer", new Vector4(bottom, bottom + fogHeight,
                0.004f * effective * effective, fogSteps));
            Shader.SetGlobalFloat("_WorldFogBeamStrength", fogBeamStrength / 8f);
        }

        private void UpdateSkyLight()
        {
            captureTime = double.NegativeInfinity;
            fogCloudShadow.Invalidate();
            lastTimeOfDay = timeOfDay;
            Quaternion rotation = Quaternion.Euler(timeOfDay * 360f - 90f, sunAzimuth, 0f);
            Vector3 direction = sunDirection = rotation * Vector3.back;
            float daylight = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.08f, 0.25f, direction.y));
            atmosphere.Lighting(transform.position.y, direction, out Color solar, out Color lunar, out _);
            Color direct = daylight > 0.03f ? solar * sunStrength : lunar * 3f;

            Shader.SetGlobalVector("_VoxelSunDirection", direction);
            Shader.SetGlobalVector("_VoxelSunColor", direct);
            Shader.SetGlobalFloat("_OceanSunStrength", sunStrength);
            Shader.SetGlobalFloat("_VoxelDaylight", daylight);
            BindWeatherLighting(direction, sunStrength);

            if (sun != null && Application.IsPlaying(gameObject))
            {
                sun.transform.rotation = daylight > 0.03f ? rotation : Quaternion.LookRotation(direction);
                sun.intensity = Mathf.Max(direct.r, Mathf.Max(direct.g, direct.b));
                sun.color = sun.intensity > 1e-5f ? (direct / sun.intensity).gamma : Color.white;
            }
        }

        private void BindWeatherLighting(Vector3 direction, float strength)
        {
            float night = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.18f, 0.04f, direction.y));
            var nightFill = new Color(0.035f, 0.05f, 0.08f) * night;
            float solarStrength = atmosphereOnly ? strength * SunAboveHorizon(direction) : strength;
            atmosphere.Lighting(cloudBase + cloudThickness * 0.5f, direction, out Color cloudSun, out Color moon, out Color cloudSky);
            atmosphere.Lighting(lastSeaLevel + fogBase + fogHeight * 0.5f, direction, out Color fogSun, out _, out Color fogSky);
            Shader.SetGlobalVector("_VoxelCloudLightColor", cloudSun * solarStrength);
            Shader.SetGlobalVector("_VoxelCloudMoonColor", moon * 3f);
            Shader.SetGlobalVector("_VoxelCloudSkyColor", cloudSky + nightFill);
            Shader.SetGlobalVector("_WorldFogSun", fogSun * solarStrength);
            Shader.SetGlobalVector("_WorldFogSky", fogSky + nightFill);
        }

        private void CaptureSky(ScriptableRenderContext context, Camera camera)
        {
            if (camera != viewCamera && camera.cameraType != CameraType.SceneView)
                return;
            if (atmosphereOnly && (!UsesSceneAtmosphere(camera) || CapturedAtmosphere != null))
                return;

            double now = Time.realtimeSinceStartupAsDouble;
            if (!atmosphereOnly)
                CaptureFogCloudShadow(context, camera);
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
            if (!atmosphereOnly)
            {
                commands.SetGlobalTexture("_OceanSkyReflection", skyReflection);
                commands.SetGlobalFloat("_OceanSkyReflectionSize", skyReflection.width);
                commands.SetGlobalFloat("_OceanSkyReflectionReady", 1f);
            }
            else
            {
                commands.SetGlobalTexture("_ClassroomWindowSky", skyReflection);
                commands.SetGlobalFloat("_ClassroomWindowSkyReady", 1f);
            }
            commands.SetGlobalFloat("_VoxelReflectionPass", 0f);
            context.ExecuteCommandBuffer(commands);
            CommandBufferPool.Release(commands);
            captureTime = now;
            captureOrigin = origin;
            SkyCaptureRevision++;
        }

        private void CaptureFogCloudShadow(ScriptableRenderContext context, Camera camera)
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
            fogCloudShadow.Capture(context, captureMaterial, center, cloudSpeed != 0f, Time.time);
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= BindSceneAtmosphere;
            RenderPipelineManager.endCameraRendering -= RestoreSceneSun;
            RestoreSceneSun(default, sunlightCamera);
            RenderPipelineManager.beginCameraRendering -= BindOceanHorizon;
            RenderPipelineManager.beginCameraRendering -= CaptureSky;
            Shader.SetGlobalVector(OceanHorizonPlaneId, Vector4.zero);
            Shader.SetGlobalVector(ShelterMin, Vector4.zero);
            hasShelter = false;
            Shader.SetGlobalFloat("_VoxelCloudsEnabled", 0f);
            Shader.SetGlobalVector("_WorldFogLayer", Vector4.zero);
            fogCloudShadow.Release();
            Shader.SetGlobalFloat("_OceanSkyReflectionReady", 0f);
            if (atmosphereOnly && Shader.GetGlobalTexture("_ClassroomWindowSky") == skyReflection)
            {
                Shader.SetGlobalFloat("_ClassroomWindowSkyReady", 0f);
                Shader.SetGlobalTexture("_ClassroomWindowSky", null);
            }
            if (skyReflection != null)
                skyReflection.Release();
            CoreUtils.Destroy(skyReflection);
            CoreUtils.Destroy(captureMaterial);
            skyReflection = null;
            captureMaterial = null;
            if (atmosphere != null && Shader.GetGlobalTexture("_AtmosphereScatteringLut") == atmosphere.Atmosphere)
                Shader.SetGlobalTexture("_AtmosphereScatteringLut", null);
            atmosphere?.Dispose();
            atmosphere = null;
        }
    }
}

using UnityEngine;
using UnityEngine.Rendering;

namespace RadarWave
{
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class WorldEngineSkyEnvironment : MonoBehaviour
    {
        [SerializeField, Range(0f, 1f)] private float timeOfDay = 0.302f;
        [SerializeField] private Light sun;
        [SerializeField] private Shader reflectionShader;

        private const float CloudBase = 144f;
        private const float CloudTop = 240f;
        private const float SunStrength = 1.65f;
        private const int ReflectionSize = 256;
        private static readonly Vector3[] FaceForward =
        {
            Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back
        };
        private static readonly Vector3[] FaceUp =
        {
            Vector3.up, Vector3.up, Vector3.back, Vector3.forward, Vector3.up, Vector3.up
        };
        private IterationAtmosphereData atmosphere;
        private float lastTimeOfDay = -1f;
        private Camera viewCamera;
        private Material captureMaterial;
        private RenderTexture skyReflection;
        private MaterialPropertyBlock faceProperties;
        private double captureTime = double.NegativeInfinity;
        private Vector3 captureOrigin;

        private void OnEnable()
        {
            var data = new IterationAtmosphereData();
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
            Shader.SetGlobalFloat("_VoxelRain", 0);
            Shader.SetGlobalFloat("_VoxelCloudsEnabled", 1);
            Shader.SetGlobalFloat("_VoxelCloudCoverage", 0.28f);
            Shader.SetGlobalFloat("_VoxelCloudSteps", 32);
            Shader.SetGlobalFloat("_VoxelCloudDrawDistance", 6000);
            Shader.SetGlobalVector("_VoxelCloudLayer", new Vector4(CloudBase, CloudTop, 1f, 1f));
            UpdateSkyLight();
            viewCamera = GetComponent<Camera>();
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
            if (timeOfDay != lastTimeOfDay)
                UpdateSkyLight();
            Shader.SetGlobalFloat("_VoxelTime", Time.time);
        }

        private void UpdateSkyLight()
        {
            captureTime = double.NegativeInfinity;
            lastTimeOfDay = timeOfDay;
            Quaternion rotation = Quaternion.Euler(timeOfDay * 360f - 90f, -35f, 0f);
            Vector3 direction = rotation * Vector3.back;
            float daylight = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.08f, 0.25f, direction.y));
            float night = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.18f, 0.04f, direction.y));
            atmosphere.Lighting(transform.position.y, direction, out Color solar, out Color lunar, out _);
            Color direct = daylight > 0.03f ? solar * SunStrength : lunar * 3f;
            atmosphere.Lighting((CloudBase + CloudTop) * 0.5f, direction,
                out Color cloudSolar, out Color cloudLunar, out Color cloudSky);

            Shader.SetGlobalVector("_VoxelSunDirection", direction);
            Shader.SetGlobalVector("_VoxelSunColor", direct);
            Shader.SetGlobalFloat("_OceanSunStrength", SunStrength);
            Shader.SetGlobalFloat("_VoxelDaylight", daylight);
            Shader.SetGlobalVector("_VoxelCloudLightColor", daylight > 0.03f ? cloudSolar * SunStrength : cloudLunar * 3f);
            Shader.SetGlobalVector("_VoxelCloudSkyColor", cloudSky + new Color(0.035f, 0.05f, 0.08f) * night);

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
            Vector3 origin = viewCamera.transform.position;
            // Sky clouds move slowly. Reuse the HDR cubemap between captures.
            double elapsed = now - captureTime;
            if (skyReflection != null && skyReflection.IsCreated() && elapsed < 4.0 &&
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
            commands.SetGlobalFloat("_OceanSkyReflectionReady", 1f);
            commands.SetGlobalFloat("_VoxelReflectionPass", 0f);
            context.ExecuteCommandBuffer(commands);
            CommandBufferPool.Release(commands);
            captureTime = now;
            captureOrigin = origin;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= CaptureSky;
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

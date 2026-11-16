using UnityEngine;

namespace RadarWave
{
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class WorldEngineSkyEnvironment : MonoBehaviour
    {
        [SerializeField, Range(0f, 1f)] private float timeOfDay = 0.34f;
        [SerializeField] private Light sun;

        private const float CloudBase = 144f;
        private const float CloudTop = 240f;
        private IterationAtmosphereData atmosphere;
        private float lastTimeOfDay = -1f;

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
            lastTimeOfDay = timeOfDay;
            Quaternion rotation = Quaternion.Euler(timeOfDay * 360f - 90f, -35f, 0f);
            Vector3 direction = rotation * Vector3.back;
            float daylight = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.08f, 0.25f, direction.y));
            float night = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-0.18f, 0.04f, direction.y));
            atmosphere.Lighting(transform.position.y, direction, out Color solar, out Color lunar, out _);
            Color direct = daylight > 0.03f ? solar : lunar * 3f;
            atmosphere.Lighting((CloudBase + CloudTop) * 0.5f, direction,
                out Color cloudSolar, out Color cloudLunar, out Color cloudSky);

            Shader.SetGlobalVector("_VoxelSunDirection", direction);
            Shader.SetGlobalVector("_VoxelSunColor", direct);
            Shader.SetGlobalFloat("_VoxelDaylight", daylight);
            Shader.SetGlobalVector("_VoxelCloudLightColor", daylight > 0.03f ? cloudSolar : cloudLunar * 3f);
            Shader.SetGlobalVector("_VoxelCloudSkyColor", cloudSky + new Color(0.035f, 0.05f, 0.08f) * night);

            if (sun != null && Application.IsPlaying(gameObject))
            {
                sun.transform.rotation = daylight > 0.03f ? rotation : Quaternion.LookRotation(direction);
                sun.intensity = Mathf.Max(direct.r, Mathf.Max(direct.g, direct.b));
                sun.color = sun.intensity > 1e-5f ? (direct / sun.intensity).gamma : Color.white;
            }
        }

        private void OnDisable()
        {
            atmosphere?.Dispose();
            atmosphere = null;
        }
    }
}

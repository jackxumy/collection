using UnityEngine;

namespace Collection.Lighting
{
    public enum GiQuality { Low, Medium, High, Epic }

    [ExecuteAlways, RequireComponent(typeof(Camera)), DisallowMultipleComponent]
    public sealed class DynamicGlobalIllumination : MonoBehaviour
    {
        [Min(0)] public float intensity = 1f;
        [Tooltip("Reuse converged GI in a still view until the camera, geometry, or lighting changes.")]
        public bool stabilizeStaticView = true;
        [Range(1, 4)] public int bounces = 2;
        [Range(1, 8)] public int raysPerProbe = 4;
        [Range(2, 8)] public int probeSpacing = 4;
        [Min(64)] public int maximumProbeDimension = 320;
        [Min(1)] public float traceDistance = 45f;
        [HideInInspector, Range(0, 4096)] public int surfaceUpdatesPerFrame = 1024; // legacy, unused since the two-level BVH
        // Weight of the traced GGX reflections against the irradiance approximation (1 = physically based).
        [Range(0, 1)] public float roughReflections = 1f;
        public bool screenTraces = true;
        [Header("Distance field cone tracing")]
        // Lumen-style hybrid: exact screen/BVH rays up to nearTraceDistance, global distance field soft cones beyond.
        public bool distanceFieldTracing = true;
        // Calibrated against the path traced reference: 3 m cut the worst-tile error from ~21% to ~14% for +3 ms.
        [Min(0.1f)] public float nearTraceDistance = 3f;
        [Range(32, 256)] public int volumeResolution = 128;
        [Range(1, 4)] public int volumeLevels = 3;
        [Min(2f)] public float volumeExtent = 16f;
        [Header("Screen probes (Lumen screen probe gather)")]
        // Probes on a tile grid, 8x8 octahedral importance-sampled rays each, filtered and integrated to SH.
        // Replaces the per-pixel diffuse rays; requires distance field tracing. Off by default: in the classroom at
        // 960x540 it matches the per-pixel cost with lower mean bias but higher local error (see GiGapValidation).
        public bool screenProbes;
        [Range(8, 32)] public int screenProbeSpacing = 16;
        // Structured importance sampling from last frame's probe lighting x the tile's BRDF.
        public bool importanceSampling = true;
        public bool probeSpatialFilter = true;
        // Extra half-tile probes where the uniform probes cannot be interpolated (depth/normal edges).
        public bool adaptiveProbes = true;
        // World radiance cache: a camera-centred clipmap of probes that screen probe rays hand off to after twice a
        // world cell diagonal (Lumen world space probes), instead of tracing the far field themselves.
        public bool worldProbes = true;
        [Min(0.1f)] public float worldProbeSpacing = 0.5f;
        [Range(8, 64)] public int worldProbeResolution = 32;
        [Range(1, 4)] public int worldProbeLevels = 2;
        [Tooltip("Use a neutral skylight bake for static diffuse lighting. Adjustable lights and sun still bounce in realtime.")]
        public bool useBakedDiffuseSky;
        [Min(0)] public float bakedSkyIntensity = 0.115f;
        [Range(0, 1)] public float bakedSkyBlend = 0.25f;
        public bool indirectOnly;

        internal bool HasBakedDiffuseSky => useBakedDiffuseSky && !referenceMode &&
            LightmapSettings.lightmaps.Length > 0 && LightmapSettings.lightmaps[0].lightmapColor;

        internal Color GetBakedSkyColor()
        {
            Color sky = TryGetComponent(out Water.SkyEnvironment environment)
                ? environment.DiffuseSkyIrradiance() : RenderSettings.ambientSkyColor.linear;
            return sky * (RenderSettings.ambientIntensity * bakedSkyIntensity);
        }
        // Ground-truth mode for calibration: 8-bounce BVH path tracing, no caches, unbiased accumulation.
        [HideInInspector] public bool referenceMode;

        [Header("GI quality")]
        public GiQuality quality = GiQuality.Medium;
        public bool useQualityPreset;
        public bool protectProbeResolution;
        [Tooltip("Experimental GI reservoir reuse. Requires compute gather and the distance field.")]
        public bool reservoirSampling;
        public bool toneMappedHistory = true;
        public bool filterReflectionHitDistance;

        public int EffectiveSpacing(int width, int height)
        {
            int spacing = referenceMode || !useQualityPreset ? Mathf.Clamp(probeSpacing, 2, 8) :
                quality == GiQuality.Low ? 4 : quality == GiQuality.Medium ? 3 : 2;
            if (referenceMode || protectProbeResolution)
                spacing = Mathf.Max(spacing, Mathf.CeilToInt(Mathf.Max(width, height) / (float)Mathf.Max(64, maximumProbeDimension)));
            return spacing;
        }

        public int EffectiveRayCount => referenceMode || !useQualityPreset ? Mathf.Clamp(raysPerProbe, 1, 8) :
            quality == GiQuality.Low ? 4 : quality == GiQuality.Epic ? 8 : 6;

        public int EffectiveVolumeResolution => referenceMode || !useQualityPreset ?
            Mathf.ClosestPowerOfTwo(Mathf.Clamp(volumeResolution, 32, 256)) :
            quality == GiQuality.Low ? 64 : quality == GiQuality.Medium ? 96 : 128;

        internal readonly GiScene Scene = new GiScene();

        // Call after changing mesh topology or editing a material in place.
        [Tooltip("Cache scene membership. Call RefreshScene after spawning, moving between scenes or replacing objects.")]
        public bool cacheSceneMembership;

        public void RefreshScene(UnityEngine.SceneManagement.Scene scene) => Scene.RefreshScene(scene);
        private void OnEnable()
        {
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded += RefreshScene;
        }

        public void InvalidateGeometry() => Scene.Invalidate();

        private void OnDisable()
        {
            UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= RefreshScene;
            Scene.Dispose();
        }
    }
}


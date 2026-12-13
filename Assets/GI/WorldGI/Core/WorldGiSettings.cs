using UnityEngine;

namespace Collection.WorldGI
{
    /// <summary>
    /// Per-camera configuration for WorldGI (near-field SSILVB, future far-field clipmap,
    /// specular SSR, and optional stylized artistic controls).
    /// Default stylized controls are physically neutral (PBR).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Camera))]
    public sealed class WorldGiSettings : MonoBehaviour
    {
        public enum DebugView
        {
            None = 0,
            Visibility = 1,
            BentNormal = 2,
            NearBounce = 3,
            DiffuseCapture = 4,
            HiZDepth = 5,
            Confidence = 6,
            FarField = 7,
            Specular = 8
        }

        [Header("Near-Field SSILVB")]
        [Tooltip("World-space sampling radius in meters for horizon-based visibility and near bounce.")]
        [Range(0.25f, 4.0f)] public float nearRadius = 1.75f;

        [Tooltip("Number of horizon slices per pixel (2 = performant, 3 = high quality).")]
        [Range(1, 4)] public int sliceCount = 2;

        [Tooltip("Steps marched along each side of a slice using the Hi-Z depth pyramid.")]
        [Range(3, 10)] public int stepsPerSide = 4;

        [Tooltip("Assumed surface thickness in meters for visibility bitmask thin-geometry handling.")]
        [Range(0.02f, 0.5f)] public float surfaceThickness = 0.14f;

        [Tooltip("Strength of near-field indirect occlusion fed into URP's native indirect AO channel.")]
        [Range(0.0f, 1.0f)] public float occlusionStrength = 0.85f;

        [Tooltip("Strength of near-field diffuse color bleeding / bounce.")]
        [Range(0.0f, 2.0f)] public float nearBounceStrength = 1.0f;

        [Tooltip("Soft luminance ceiling applied to previous-frame radiance to prevent multi-bounce fireflies.")]
        [Range(1.0f, 16.0f)] public float maxBounceRadiance = 6.0f;

        [Header("Far-Field Voxel Radiance Clipmap (M2)")]
        [Tooltip("Enable the toroidal 3D voxel radiance clipmap for fully dynamic multi-bounce far-field GI.")]
        public bool enableFarField = true;

        [Tooltip("Level 0 voxel size in meters (0.25m recommended for indoor complex Mesh scenes, 0.5m for huge open worlds).")]
        [Range(0.15f, 1.0f)] public float voxelBaseSize = 0.30f;

        [Tooltip("Multiplier for far-field diffuse irradiance.")]
        [Range(0.0f, 3.0f)] public float farFieldStrength = 1.0f;

        [Tooltip("Minimum far-field visibility after contact occlusion.")]
        [Range(0f, 1f)] public float farOcclusionFloor = 0.15f;

        [Tooltip("Diffuse albedo boost. 1 uses linear material reflectance.")]
        [Range(1f, 2f)] public float albedoBoost = 1f;

        [Tooltip("Gain applied to direct light injected into the voxel radiance field.")]
        [Range(0f, 3f)] public float directInjectionGain = 1f;

        [Tooltip("Artistic gain for the directional reflection of direct light from polished metals onto nearby surfaces.")]
        [Range(0f, 5f)] public float metalBounceStrength = 1f;

        [Tooltip("Multi-bounce energy preservation per propagation hop in the voxel clipmap.")]
        [Range(0.0f, 0.9f)] public float farBounceDecay = 0.65f;

        [Tooltip("Weight of real-time sky irradiance for unoccluded far-field cones (0 if URP ambient already provides sky).")]
        [Range(0.0f, 2.0f)] public float farSkyStrength = 0.35f;

        [Tooltip("Override sky irradiance color when scene RenderSettings ambient is set to black for pure dynamic caves.")]
        public bool overrideFarSkyColor;

        [Tooltip("Linear/sRGB outdoor sky color used by unoccluded far-field cones when overrideFarSkyColor is enabled.")]
        public Color farSkyColor = new Color(0.32f, 0.50f, 0.82f);

        // Native probes already supply ambient diffuse when no explicit GI sky is configured.
        internal Color FarDiffuseSkyRadiance => overrideFarSkyColor
            ? farSkyColor.linear * farSkyStrength
            : Color.clear;

        [Header("Specular GI / Hi-Z SSR (M3)")]
        [Tooltip("Enable half-resolution Hi-Z screen-space reflections with voxel clipmap far-field fallback.")]
        public bool enableSpecularGi = true;

        [Tooltip("Overall strength of indirect specular GI (modulated by Fresnel and Lagarde Specular Occlusion).")]
        [Range(0.0f, 2.0f)] public float specularStrength = 0.85f;

        [Tooltip("Maximum screen-space ray march steps for Hi-Z SSR.")]
        [Range(32, 64)] public int ssrMaxSteps = 48;

        [Tooltip("Maximum world-space distance in meters for screen-space reflection hits.")]
        [Range(2.0f, 32.0f)] public float ssrMaxDistance = 14.0f;

        [Tooltip("Minimum surface smoothness to trace SSR (below this, uses fast voxel specular fallback).")]
        [Range(0.05f, 0.8f)] public float ssrMinSmoothness = 0.15f;

        [Header("Temporal Stabilization")]
        [Tooltip("Enable unified per-pixel temporal accumulation (no static/motion mode switching).")]
        public bool temporalStabilization = true;

        [Tooltip("Maximum history blend weight when reprojection passes depth-plane and normal checks.")]
        [Range(0.0f, 0.95f)] public float temporalHistoryWeight = 0.85f;

        [Tooltip("Neighborhood variance clamping gamma (smaller = less ghosting, larger = smoother).")]
        [Range(0.5f, 3.0f)] public float temporalClampGamma = 1.25f;

        [Header("Stylized & Artistic Controls (Physically Neutral Defaults)")]
        [Tooltip("1.0 = physically neutral. >1 boosts color bleeding vividness for stylized worlds.")]
        [Range(0.0f, 2.5f)] public float bounceSaturation = 1.0f;

        [Tooltip("1.0 = physically neutral. >1 sharpens contact occlusion contrast.")]
        [Range(0.5f, 2.5f)] public float occlusionContrast = 1.0f;

        [Tooltip("Optional dark-region tint added only where visibility is low (black = neutral PBR).")]
        public Color shadowTint = Color.black;

        [Tooltip("Intensity of optional stylized shadow tint (0 = physically neutral).")]
        [Range(0.0f, 0.5f)] public float shadowTintStrength = 0.0f;

        [Tooltip("1.0 = physically neutral. Scales stylized indirect specular intensity.")]
        [Range(0.0f, 2.0f)] public float stylizedSpecularScale = 1.0f;

        [Header("Compatibility & Debug")]
        [Tooltip("Capture ForwardOnly materials (e.g. LtcAreaLit) diffuse albedo via EnhancedGiDiffuseSource pass when not in Deferred GBuffer.")]
        public bool captureForwardOnlyAlbedo = true;

        public DebugView debugView = DebugView.None;
    }
}

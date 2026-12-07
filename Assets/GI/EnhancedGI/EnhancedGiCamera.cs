using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.EnhancedGI
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Camera))]
    public sealed class EnhancedGiCamera : MonoBehaviour
    {
        public enum DebugView { Lighting, Visibility, BounceCoverage }

        public DebugView debugView;
        [Tooltip("Capture controlled diffuse lighting from LTC Area Lit surfaces for Forward color bounce.")]
        public bool ltcDiffuseBounce;
        [Min(0.05f)] public float radius = 0.8f;
        [Range(0, 1)] public float occlusion = 0.55f;
        [Range(0, 1)] public float bounce = 0.35f;
    }
}

using System;
using UnityEngine;

namespace Collection.EnhancedGI
{
    [CreateAssetMenu(menuName = "Rendering/Enhanced GI/Lighting Bake")]
    public sealed class GiLightingBake : ScriptableObject
    {
        public Texture2D[] lightmaps = Array.Empty<Texture2D>();
        public Vector3[] probePositions = Array.Empty<Vector3>();
        public float[] probeCoefficients = Array.Empty<float>();
        public string atlasLayout;
    }
}

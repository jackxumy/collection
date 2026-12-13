using UnityEngine;

namespace Collection.WorldGI
{
    /// <summary>A point light supplying direct lighting for an emissive mesh.
    /// The mesh remains visible in reflections. Bounds are world-space metres.</summary>
    [DisallowMultipleComponent, RequireComponent(typeof(Light))]
    public sealed class WorldGiEmissionProxy : MonoBehaviour
    {
        public Vector3 centerOffset;
        [Min(0.001f)] public float halfExtent = 0.5f;
    }
}

using UnityEngine;

namespace Water
{
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class IslandShore : MonoBehaviour
    {
        [SerializeField] private Texture2D shoreField;
        [SerializeField] private Texture2D caustics;
        [SerializeField] private Vector4 localBounds;

        private static readonly int FieldId = Shader.PropertyToID("_IslandShoreField");
        private static readonly int CausticsId = Shader.PropertyToID("_IslandCaustics");
        private static readonly int BoundsId = Shader.PropertyToID("_IslandShoreBounds");
        private static readonly int WorldToIslandId = Shader.PropertyToID("_WorldToIslandShore");
        private static readonly int LevelsId = Shader.PropertyToID("_IslandShoreLevels");
        private Water ocean;
        private static IslandShore active;

        private void OnEnable()
        {
            active = this;
            ocean = FindFirstObjectByType<Water>();
            Bind();
        }

        private void LateUpdate() => Bind();

        private void Bind()
        {
            if (active != this) return;
            if (shoreField == null || ocean == null || !ocean.isActiveAndEnabled)
            {
                Shader.SetGlobalVector(BoundsId, Vector4.zero);
                return;
            }

            Shader.SetGlobalTexture(FieldId, shoreField);
            Shader.SetGlobalTexture(CausticsId, caustics);
            Shader.SetGlobalMatrix(WorldToIslandId, transform.worldToLocalMatrix);
            Shader.SetGlobalVector(BoundsId, localBounds);
            Shader.SetGlobalVector(LevelsId, new Vector4(transform.position.y, transform.lossyScale.y,
                ocean.transform.position.y, shoreField.width));
        }

        private void OnDisable()
        {
            if (active != this) return;
            active = null;
            Shader.SetGlobalVector(BoundsId, Vector4.zero);
        }

        internal static bool IsUnderwater(Vector3 point)
        {
            if (active == null || active.shoreField == null || active.ocean == null ||
                !active.ocean.isActiveAndEnabled || point.y >= active.ocean.transform.position.y) return false;
            Vector3 p = active.transform.InverseTransformPoint(point);
            Vector4 r = active.localBounds;
            return p.x >= r.x && p.x <= r.x + r.z && p.z >= r.y && p.z <= r.y + r.w;
        }
    }
}

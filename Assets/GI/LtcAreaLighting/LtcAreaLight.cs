using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.Lighting
{
    [ExecuteAlways, DisallowMultipleComponent, AddComponentMenu("Rendering/LTC Area Light")]
    public sealed class LtcAreaLight : MonoBehaviour
    {
        private const int Capacity = 8;
        private const int LutSize = 64;
        private static readonly List<LtcAreaLight> Lights = new List<LtcAreaLight>();
        private static readonly Vector4[] Centers = new Vector4[Capacity];
        private static readonly Vector4[] Right = new Vector4[Capacity];
        private static readonly Vector4[] Up = new Vector4[Capacity];
        private static readonly Vector4[] Radiance = new Vector4[Capacity];
        private static readonly int CountId = Shader.PropertyToID("_LtcAreaCount");
        private static readonly int CentersId = Shader.PropertyToID("_LtcCenters");
        private static readonly int RightId = Shader.PropertyToID("_LtcRight");
        private static readonly int UpId = Shader.PropertyToID("_LtcUp");
        private static readonly int RadianceId = Shader.PropertyToID("_LtcRadiance");
        private static Texture2D matrix;
        private static Texture2D amplitude;
        private static bool warnedAboutTables;

        [SerializeField] private Vector2 size = new Vector2(1f, 1f);
        [SerializeField, ColorUsage(false)] private Color color = Color.white;
        [SerializeField, InspectorName("Radiance"), Min(0f)] private float intensity = 12f;
        [SerializeField, Min(0.01f)] private float range = 6f;

        internal Vector2 Size => size;
        internal Color Tint => color;
        internal float Intensity => intensity;
        internal float Range => range;

        // The LTC diffuse integral includes 1/pi. Along the emitter axis in the far field,
        // it produces the same diffuse response as a point light of radiance * area / pi.
        internal float PointEquivalentIntensity => intensity * WorldArea(size) / Mathf.PI;

        private void GetHalfAxes(Vector2 dimensions, out Vector3 right, out Vector3 up)
        {
            right = transform.TransformVector(Vector3.right * (Mathf.Max(0.001f, dimensions.x) * 0.5f));
            up = transform.TransformVector(Vector3.up * (Mathf.Max(0.001f, dimensions.y) * 0.5f));
        }

        private float WorldArea(Vector2 dimensions)
        {
            GetHalfAxes(dimensions, out var right, out var up);
            return 4f * Vector3.Cross(right, up).magnitude;
        }

        internal void ConfigurePointEquivalent(Vector2 dimensions, Color tint, float pointIntensity, float influenceRange)
        {
            float area = WorldArea(dimensions);
            if (area > 1e-6f)
                Configure(dimensions, tint, pointIntensity * Mathf.PI / area, influenceRange);
            else
                Configure(dimensions, tint, intensity, influenceRange);
        }

        internal void GetHalfAxes(out Vector3 right, out Vector3 up) => GetHalfAxes(size, out right, out up);

        public void Configure(Vector2 dimensions, Color tint, float radiance, float influenceRange)
        {
            size = dimensions;
            color = tint;
            intensity = radiance;
            range = influenceRange;
        }

        private void OnEnable()
        {
            if (Lights.Count == 0)
                RenderPipelineManager.beginCameraRendering += Bind;
            if (!Lights.Contains(this))
                Lights.Add(this);
        }

        private void OnDisable()
        {
            Lights.Remove(this);
            if (Lights.Count != 0)
                return;
            RenderPipelineManager.beginCameraRendering -= Bind;
            Shader.SetGlobalInt(CountId, 0);
            CoreUtils.Destroy(matrix);
            CoreUtils.Destroy(amplitude);
            matrix = amplitude = null;
        }

        private static void Bind(ScriptableRenderContext context, Camera camera)
        {
            int count = 0;
            foreach (var light in Lights)
            {
                if (!light || light.intensity <= 0f || !light.gameObject.scene.isLoaded ||
                    (camera.cullingMask & (1 << light.gameObject.layer)) == 0)
                    continue;
                Transform frame = light.transform;
                light.GetHalfAxes(out var right, out var up);
                // A reflected hierarchy changes the polygon winding. Retain the emission direction.
                if (Vector3.Dot(Vector3.Cross(right, up), frame.forward) < 0f)
                    right = -right;
                if (Vector3.Cross(right, up).sqrMagnitude < 1e-12f)
                    continue;
                Vector3 center = frame.position;
                Color rgb = light.color.linear * light.intensity;
                Centers[count] = new Vector4(center.x, center.y, center.z, Mathf.Max(0.01f, light.range));
                Right[count] = right;
                Up[count] = up;
                Radiance[count] = new Vector4(rgb.r, rgb.g, rgb.b, 0f);
                if (++count == Capacity)
                    break;
            }

            if (count > 0 && !LoadTables())
                count = 0;
            Shader.SetGlobalInt(CountId, count);
            if (count == 0)
                return;
            Shader.SetGlobalVectorArray(CentersId, Centers);
            Shader.SetGlobalVectorArray(RightId, Right);
            Shader.SetGlobalVectorArray(UpId, Up);
            Shader.SetGlobalVectorArray(RadianceId, Radiance);
            Shader.SetGlobalTexture("_LtcMatrix", matrix);
            Shader.SetGlobalTexture("_LtcAmplitude", amplitude);
        }

        private static bool LoadTables()
        {
            if (matrix && amplitude)
                return true;
            if (warnedAboutTables)
                return false;
            matrix = LoadTable("Matrix");
            amplitude = LoadTable("Amplitude");
            if (matrix && amplitude)
                return true;
            warnedAboutTables = true;
            Debug.LogError("LTC area lighting requires the two 64 × 64 RGBAHalf fit tables.");
            return false;
        }

        private static Texture2D LoadTable(string name)
        {
            TextAsset table = Resources.Load<TextAsset>("LtcAreaLighting/" + name);
            if (!table || table.bytes.Length != LutSize * LutSize * 8)
                return null;
            var texture = new Texture2D(LutSize, LutSize, TextureFormat.RGBAHalf, false, true)
            {
                name = "LTC " + name,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.LoadRawTextureData(table.bytes);
            texture.Apply(false, true);
            return texture;
        }

        private void OnDrawGizmosSelected()
        {
            Gizmos.color = color;
            Gizmos.matrix = transform.localToWorldMatrix;
            Gizmos.DrawWireCube(Vector3.zero, new Vector3(size.x, size.y, 0f));
            Gizmos.DrawRay(Vector3.zero, Vector3.forward * 0.3f);
        }
    }
}

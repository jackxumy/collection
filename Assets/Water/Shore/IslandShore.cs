using System.Collections.Generic;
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
        private static readonly int TerrainFieldId = Shader.PropertyToID("_IslandTerrainField");
        private static readonly int TerrainBoundsId = Shader.PropertyToID("_IslandTerrainBounds");
        private static readonly int TerrainLevelsId = Shader.PropertyToID("_IslandTerrainLevels");
        private Water ocean;
        private Terrain terrain;
        private Texture2D terrainField;
        private bool terrainDirty;
        private static IslandShore active;

        internal static bool TryGetWaterMeshArea(Water water, out Rect area)
        {
            area = default;
            if (active == null || active.ocean != water || active.shoreField == null) return false;
            Vector4 bounds = active.localBounds;
            if (bounds.z <= 0f || bounds.w <= 0f) return false;
            Vector2 min = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            Vector2 max = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            for (int i = 0; i < 4; i++)
            {
                Vector3 corner = active.transform.TransformPoint(new Vector3(
                    bounds.x + ((i & 1) != 0 ? bounds.z : 0f), 0f,
                    bounds.y + ((i & 2) != 0 ? bounds.w : 0f)));
                Vector2 xz = new Vector2(corner.x, corner.z);
                min = Vector2.Min(min, xz);
                max = Vector2.Max(max, xz);
            }
            area = Rect.MinMaxRect(min.x, min.y, max.x, max.y);
            return true;
        }

        internal bool HasReefAt(Vector2 xz, float elevation)
        {
            if (shoreField == null || !shoreField.isReadable || localBounds.z <= 0f || localBounds.w <= 0f)
                return false;
            Vector3 local = transform.InverseTransformPoint(new Vector3(xz.x, elevation, xz.y));
            float u = (local.x - localBounds.x) / localBounds.z;
            float v = (local.z - localBounds.y) / localBounds.w;
            if (u < 0f || v < 0f || u >= 1f || v >= 1f) return false;
            return shoreField.GetPixel((int)(u * shoreField.width), (int)(v * shoreField.height)).g > local.y;
        }

        private void OnEnable()
        {
            active = this;
            ocean = FindFirstObjectByType<Water>();
            terrain = GetComponentInChildren<Terrain>();
            terrainDirty = true;
            TerrainCallbacks.heightmapChanged += OnHeightmapChanged;
            Bind();
        }

        private ComputeShader waveSolver;
        private RenderTexture state, next;
        private static readonly int Solution = Shader.PropertyToID("_IslandSolution");
        private void LateUpdate()
        {
            Bind();
            if (active != this || !Application.isPlaying || shoreField == null || ocean == null ||
                !ocean.isActiveAndEnabled || !SystemInfo.supportsComputeShaders ||
                !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.RGFloat)) return;
            bool initialize = state == null;
            if (initialize)
            {
                waveSolver = Resources.Load<ComputeShader>("IslandWave");
                state = WaveTexture();
                next = WaveTexture();
            }
            Vector3 scale = transform.lossyScale;
            float dx = Mathf.Max(.001f, Mathf.Abs(scale.x) * localBounds.z / 256f);
            float dz = Mathf.Max(.001f, Mathf.Abs(scale.z) * localBounds.w / 256f);
            float elapsed = Mathf.Min(Time.deltaTime, .1f);
            float stable = .65f * Mathf.Min(dx, dz) / Mathf.Sqrt(9.81f * 14f);
            int steps = Mathf.Max(1, Mathf.CeilToInt(elapsed / stable));
            float dt = elapsed / steps;
            waveSolver.SetVector("_Cell", new Vector4(dx, dz, 0, 0));
            waveSolver.SetVector("_Bounds", localBounds);
            waveSolver.SetMatrix("_LocalToWorld", transform.localToWorldMatrix);
            waveSolver.SetVector("_Levels", Shader.GetGlobalVector(LevelsId));
            waveSolver.SetVector("_Guide", Shader.GetGlobalVector("_CoastSwellVector"));
            waveSolver.SetVector("_Wave", Shader.GetGlobalVector("_CoastSwell"));
            waveSolver.SetVector("_WaveTrain", Shader.GetGlobalVector("_WaveTrain"));
            waveSolver.SetTexture(0, "_Bed", shoreField);
            waveSolver.SetFloat("_Dt", dt);
            for (int i = 0; i < steps; i++)
            {
                waveSolver.SetInt("_Initialize", initialize && i == 0 ? 1 : 0);
                waveSolver.SetFloat("_Clock", Time.timeSinceLevelLoad - (steps - 1 - i) * dt);
                waveSolver.SetTexture(0, "_State", state);
                waveSolver.SetTexture(0, "_Next", next);
                waveSolver.Dispatch(0, 32, 32, 1);
                (state, next) = (next, state);
            }
            Shader.SetGlobalTexture(Solution, state);
            Shader.SetGlobalFloat("_IslandSolutionReady", 1);
        }

        private static RenderTexture WaveTexture()
        {
            var texture = new RenderTexture(256, 256, 0, RenderTextureFormat.RGFloat)
            {
                enableRandomWrite = true, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear
            };
            texture.Create();
            return texture;
        }

        private void Bind()
        {
            if (active != this) return;
            if (shoreField == null || ocean == null || !ocean.isActiveAndEnabled)
            {
                Shader.SetGlobalVector(BoundsId, Vector4.zero);
                Shader.SetGlobalVector(TerrainBoundsId, Vector4.zero);
                return;
            }

            if (terrainDirty)
                BuildTerrainField();
            BindTerrainField();

            Shader.SetGlobalTexture(FieldId, shoreField);
            Shader.SetGlobalTexture(CausticsId, caustics);
            Shader.SetGlobalMatrix(WorldToIslandId, transform.worldToLocalMatrix);
            Shader.SetGlobalVector(BoundsId, localBounds);
            Shader.SetGlobalVector(LevelsId, new Vector4(transform.position.y, transform.lossyScale.y,
                ocean.transform.position.y, shoreField.width));
        }

        private void OnDisable()
        {
            TerrainCallbacks.heightmapChanged -= OnHeightmapChanged;
            ReleaseTerrainField();
            ReleaseWaveTexture(ref state);
            ReleaseWaveTexture(ref next);
            if (active != this) return;
            active = null;
            Shader.SetGlobalFloat("_IslandSolutionReady",0);
            Shader.SetGlobalVector(BoundsId, Vector4.zero);
            Shader.SetGlobalVector(TerrainBoundsId, Vector4.zero);
        }

        private static void ReleaseWaveTexture(ref RenderTexture texture)
        {
            if (texture == null) return;
            texture.Release();
            if (Application.isPlaying) Destroy(texture);
            else DestroyImmediate(texture);
            texture = null;
        }

        private void OnHeightmapChanged(Terrain changed, RectInt region, bool synched)
        {
            if (changed == terrain && synched)
                terrainDirty = true;
        }

        private void ReleaseTerrainField()
        {
            if (terrainField == null) return;
            if (Application.IsPlaying(gameObject)) Destroy(terrainField);
            else DestroyImmediate(terrainField);
            terrainField = null;
        }

        private void BindTerrainField()
        {
            if (terrainField == null)
            {
                Shader.SetGlobalVector(TerrainBoundsId, Vector4.zero);
                return;
            }

            Vector3 origin = transform.InverseTransformPoint(terrain.transform.position);
            Vector3 size = terrain.terrainData.size;
            Shader.SetGlobalTexture(TerrainFieldId, terrainField);
            Shader.SetGlobalVector(TerrainBoundsId, new Vector4(origin.x, origin.z, size.x, size.z));
            Shader.SetGlobalVector(TerrainLevelsId, new Vector4(terrain.transform.position.y, size.y,
                terrainField.width - 1, 0f));
        }

        private void BuildTerrainField()
        {
            terrainDirty = false;
            ReleaseTerrainField();
            if (terrain == null || terrain.terrainData == null || !SystemInfo.SupportsTextureFormat(TextureFormat.RGFloat))
                return;

            var data = terrain.terrainData;
            int width = data.heightmapResolution;
            var pixels = BuildSpillHeights(data.GetHeights(0, 0, width, width));
            terrainField = new Texture2D(width, width, TextureFormat.RGFloat, false, true)
            {
                name = "Island terrain bed and spill heights",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };
            terrainField.SetPixelData(pixels, 0);
            terrainField.Apply(false, true);
        }

        private static Vector2[] BuildSpillHeights(float[,] heights)
        {
            int width = heights.GetLength(0);
            var pixels = new Vector2[width * width];
            var visited = new bool[pixels.Length];
            var frontier = new SortedSet<(float level, int index)>();

            // Each cell's spill height is the lowest barrier along any path
            // to the ocean. A trough below that barrier cannot fill the basin.
            void Visit(int x, int z, float pathLevel)
            {
                int index = z * width + x;
                if (visited[index]) return;
                visited[index] = true;
                float bed = heights[z, x];
                float level = Mathf.Max(pathLevel, bed);
                pixels[index] = new Vector2(bed, level);
                frontier.Add((level, index));
            }

            for (int i = 0; i < width; i++)
            {
                Visit(i, 0, 0f);
                Visit(i, width - 1, 0f);
                Visit(0, i, 0f);
                Visit(width - 1, i, 0f);
            }

            while (frontier.Count > 0)
            {
                var next = frontier.Min;
                frontier.Remove(next);
                int x = next.index % width;
                int z = next.index / width;
                if (x > 0) Visit(x - 1, z, next.level);
                if (x + 1 < width) Visit(x + 1, z, next.level);
                if (z > 0) Visit(x, z - 1, next.level);
                if (z + 1 < width) Visit(x, z + 1, next.level);
            }

            return pixels;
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

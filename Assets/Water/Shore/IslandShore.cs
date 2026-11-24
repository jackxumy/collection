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
        private RenderTexture state, next, coast, forcing, exposure, faces;
        private Vector4 cachedLevels, cachedDirections, cachedBounds;
        private float cachedCarrierK;
        private Matrix4x4 cachedTransform;
        private float lastEditorTime;
        private Texture2D cachedBed, cachedTerrain;
        private static readonly int Solution = Shader.PropertyToID("_IslandSolution");
        private void LateUpdate()
        {
            float clock = Application.isPlaying ? Time.timeSinceLevelLoad : Time.realtimeSinceStartup;
            float elapsed = Mathf.Clamp(Application.isPlaying ? Time.deltaTime : clock - lastEditorTime, 0f, .1f);
            lastEditorTime = clock;
            Step(clock, elapsed);
        }

        private void Step(float clock, float elapsed)
        {
            Bind();
            if (active != this || shoreField == null || ocean == null ||
                !ocean.isActiveAndEnabled || !SystemInfo.supportsComputeShaders ||
                !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.ARGBFloat)) return;
            bool initialize = state == null;
            if (initialize)
            {
                waveSolver = Resources.Load<ComputeShader>("IslandWave");
                state = WaveTexture();
                next = WaveTexture();
                coast = WaveTexture();
                exposure = WaveTexture(true);
                forcing = WaveTexture();
                faces = WaveTexture();
            }
            Vector3 scale = transform.lossyScale;
            float dx = Mathf.Max(.001f, Mathf.Abs(scale.x) * localBounds.z / 256f);
            float dz = Mathf.Max(.001f, Mathf.Abs(scale.z) * localBounds.w / 256f);
            waveSolver.SetVector("_Cell", new Vector4(dx, dz, 0, 0));
            waveSolver.SetVector("_Bounds", localBounds);
            waveSolver.SetMatrix("_LocalToWorld", transform.localToWorldMatrix);
            waveSolver.SetVector("_Levels", Shader.GetGlobalVector(LevelsId));
            waveSolver.SetVector("_Wave", Shader.GetGlobalVector("_CoastSwell"));
            waveSolver.SetVector("_WaveTrain", Shader.GetGlobalVector("_WaveTrain"));
            Vector4 guide = Shader.GetGlobalVector("_CoastSwellVector");
            Vector4 wind = Shader.GetGlobalVector("_OceanWindDirection");
            Vector3 swellLocal = transform.InverseTransformDirection(new Vector3(guide.z, 0, guide.w));
            Vector3 windLocal = transform.InverseTransformDirection(new Vector3(wind.x, 0, wind.y));
            Vector4 directions = new Vector4(swellLocal.x, swellLocal.z, windLocal.x, windLocal.z);
            Vector4 levels = Shader.GetGlobalVector(LevelsId);
            float carrierK = Mathf.Max(.015f, new Vector2(guide.x, guide.y).magnitude);
            float maxSpeed = Mathf.Sqrt(9.81f * (1f / carrierK + 4f));
            float stable = .55f / (maxSpeed * Mathf.Sqrt(1f/(dx*dx) + 1f/(dz*dz)));
            int steps = Mathf.Max(1, Mathf.CeilToInt(elapsed / stable));
            float dt = elapsed / steps;
            waveSolver.SetVector("_LocalDirections", directions);
            waveSolver.SetFloat("_CarrierK", carrierK);
            initialize |= cachedBed != shoreField || cachedTerrain != terrainField || cachedLevels != levels ||
                cachedBounds != localBounds || cachedTransform != transform.localToWorldMatrix;
            if (initialize || cachedDirections != directions || cachedCarrierK != carrierK)
            {
                int fetch = waveSolver.FindKernel("BuildExposure");
                waveSolver.SetTexture(fetch, "_Bed", shoreField);
                waveSolver.SetTexture(fetch, "_Next", exposure);
                waveSolver.Dispatch(fetch, 32, 32, 1);
                exposure.GenerateMips();
                int build = waveSolver.FindKernel("BuildCoast");
                waveSolver.SetTexture(build, "_Bed", shoreField);
                waveSolver.SetTexture(build, "_Terrain", terrainField != null ? terrainField : Texture2D.blackTexture);
                waveSolver.SetVector("_TerrainBounds", Shader.GetGlobalVector(TerrainBoundsId));
                waveSolver.SetVector("_TerrainLevels", Shader.GetGlobalVector(TerrainLevelsId));
                waveSolver.SetTexture(build, "_Exposure", exposure);
                waveSolver.SetTexture(build, "_Next", coast);
                waveSolver.Dispatch(build, 32, 32, 1);
                cachedLevels = levels;
                cachedBounds = localBounds;
                cachedDirections = directions;
                cachedCarrierK = carrierK;
                cachedTransform = transform.localToWorldMatrix;
                cachedBed = shoreField;
                cachedTerrain = terrainField;
            }
            Shader.SetGlobalTexture("_IslandCoast", coast);
            Shader.SetGlobalTexture("_IslandExposure", exposure);
            int incident = waveSolver.FindKernel("Incident");
            ocean.BindCoastalSpectrum(waveSolver);
            waveSolver.SetVector("_InvLengths", Shader.GetGlobalVector("_OceanFFTInvLengths"));
            Texture windField = Shader.GetGlobalTexture("_OceanFFTDisplacement0");
            waveSolver.SetTexture(incident, "_Wind0", windField != null ? windField : Texture2D.blackTexture);
            waveSolver.SetTexture(incident, "_Next", forcing);
            waveSolver.SetTexture(incident, "_Coast", coast);
            waveSolver.SetFloat("_Clock", clock);
            waveSolver.SetInt("_Initialize", initialize ? 1 : 0);
            waveSolver.Dispatch(incident, 32, 32, 1);
            int advance = waveSolver.FindKernel("Advance");
            waveSolver.SetTexture(advance, "_Coast", coast);
            waveSolver.SetTexture(advance, "_Forcing", forcing);
            waveSolver.SetTexture(advance, "_Faces", faces);
            int flow = waveSolver.FindKernel("Flow");
            waveSolver.SetTexture(flow, "_Coast", coast);
            waveSolver.SetTexture(flow, "_Forcing", forcing);
            waveSolver.SetTexture(flow, "_Next", faces);
            waveSolver.SetFloat("_Dt", dt);
            for (int i = 0; i < (initialize ? 1 : steps); i++)
            {
                waveSolver.SetInt("_Initialize", initialize ? 1 : 0);
                if (!initialize)
                {
                    waveSolver.SetTexture(flow, "_State", state);
                    waveSolver.Dispatch(flow, 32, 32, 1);
                }
                waveSolver.SetTexture(advance, "_State", state);
                waveSolver.SetTexture(advance, "_Next", next);
                waveSolver.Dispatch(advance, 32, 32, 1);
                (state, next) = (next, state);
            }
            int resolve = waveSolver.FindKernel("ResolveSurface");
            waveSolver.SetTexture(resolve, "_State", state);
            waveSolver.SetTexture(resolve, "_Next", faces);
            waveSolver.Dispatch(resolve, 32, 32, 1);
            Shader.SetGlobalTexture(Solution, faces);
            Shader.SetGlobalFloat("_IslandSolutionReady", 1);
        }

        private static RenderTexture WaveTexture(bool mipMaps = false)
        {
            var texture = new RenderTexture(256, 256, 0, RenderTextureFormat.ARGBFloat)
            {
                useMipMap = mipMaps, autoGenerateMips = false,
                enableRandomWrite = true, wrapMode = TextureWrapMode.Clamp, filterMode = mipMaps ? FilterMode.Trilinear : FilterMode.Bilinear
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
            ReleaseWaveTexture(ref coast);
            ReleaseWaveTexture(ref exposure);
            ReleaseWaveTexture(ref forcing);
            ReleaseWaveTexture(ref faces);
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
            if (terrain == null || terrain.terrainData == null || !SystemInfo.SupportsTextureFormat(TextureFormat.RFloat))
                return;

            var data = terrain.terrainData;
            int width = data.heightmapResolution;
            var pixels = new float[width * width];
            System.Buffer.BlockCopy(data.GetHeights(0, 0, width, width), 0, pixels, 0, pixels.Length * sizeof(float));
            terrainField = new Texture2D(width, width, TextureFormat.RFloat, false, true)
            {
                name = "Island terrain elevation",
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp
            };
            terrainField.SetPixelData(pixels, 0);
            terrainField.Apply(false, true);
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

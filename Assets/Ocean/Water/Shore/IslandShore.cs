using UnityEngine;

namespace Water
{
    [ExecuteAlways]
    [DefaultExecutionOrder(-10)] // Publish ocean samples before contact effects run in LateUpdate.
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
        private Vector2 terrainElevation;
        internal static int MeshBedRevision { get; private set; }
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

        // Snapshot the shore-distance atlas on the main thread. The moving body
        // patch can then sample the very same footprint from its worker thread.
        private Color[] shoreDistances;
        private Texture2D distanceSource;
        internal static System.Func<Vector2,float> GridDistance(Vector2 origin)
        {
            var shore = active;
            if (shore == null || shore.shoreField == null || !shore.shoreField.isReadable)
                return point => point.magnitude;
            if (shore.distanceSource != shore.shoreField)
            {
                shore.shoreDistances = shore.shoreField.GetPixels();
                shore.distanceSource = shore.shoreField;
            }
            var pixels = shore.shoreDistances;
            int w = shore.shoreField.width, h = shore.shoreField.height;
            var bounds = shore.localBounds;
            var matrix = shore.transform.worldToLocalMatrix;
            float scale = Mathf.Min(Mathf.Abs(shore.transform.lossyScale.x),Mathf.Abs(shore.transform.lossyScale.z));
            float DistanceAt(int x,int y)
            {
                Color v = pixels[y*w+x];
                return Mathf.Min(Mathf.Abs(v.b),v.a);
            }
            return point =>
            {
                Vector2 world = point + origin;
                var local = matrix.MultiplyPoint3x4(new Vector3(world.x,0,world.y));
                float u = (local.x-bounds.x)/bounds.z, v = (local.z-bounds.y)/bounds.w;
                float x = Mathf.Clamp(u*w-.5f,0,w-1), y = Mathf.Clamp(v*h-.5f,0,h-1);
                int ix = (int)x, iy = (int)y;
                int jx = Mathf.Min(ix+1,w-1), jy = Mathf.Min(iy+1,h-1);
                float distance = Mathf.Lerp(Mathf.Lerp(DistanceAt(ix,iy),DistanceAt(jx,iy),x-ix),
                    Mathf.Lerp(DistanceAt(ix,jy),DistanceAt(jx,jy),x-ix),y-iy);
                var outside = new Vector2((u-Mathf.Clamp01(u))*bounds.z,(v-Mathf.Clamp01(v))*bounds.w);
                return (distance+outside.magnitude)*scale;
            };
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
            if (Application.IsPlaying(gameObject)) BindBeachMaterial();
            terrainDirty = true;
            TerrainCallbacks.heightmapChanged += OnHeightmapChanged;
            Bind();
        }

        private ComputeShader sampler;
        private RenderTexture samples, incident, state, next, correction, wetness, foam, foamNext;
        private Material originalTerrainMaterial, beachMaterial;
        private int initializeKernel, stepKernel, publishKernel, foamKernel, clearFoamKernel;
        private int simulationBedRevision = -1;
        private float lastClock = float.NaN;
        private float pendingStepSeconds;
        private Matrix4x4 simulationTransform;
        private Vector4 simulationBounds;
        private Texture2D simulationBed;
        private int sampleKernel;
        private float previousSeaLevel = float.NaN;
        private static readonly int Solution = Shader.PropertyToID("_IslandSolution");
        private static readonly int FoamId = Shader.PropertyToID("_IslandFoam");
        private static readonly int OceanFoamSettingsId = Shader.PropertyToID("_OceanFoamSettings");

        private void LateUpdate()
        {
            Bind();
            if (active != this || shoreField == null || ocean == null || !ocean.isActiveAndEnabled ||
                !SystemInfo.supportsComputeShaders ||
                !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.ARGBFloat) ||
                !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.RFloat)) return;

            if (samples == null)
            {
                sampler = Resources.Load<ComputeShader>("SampleOceanAtShore");
                sampleKernel = sampler.FindKernel("SampleOcean");
                initializeKernel = sampler.FindKernel("InitializeWater");
                stepKernel = sampler.FindKernel("StepWater");
                publishKernel = sampler.FindKernel("PublishWater");
                foamKernel = sampler.FindKernel("AdvectFoam");
                clearFoamKernel = sampler.FindKernel("ClearFoam");
                samples = WaveTexture();
                incident = WaveTexture();
                state = WaveTexture();
                next = WaveTexture();
                correction = WaveTexture();
                wetness = WaveTexture(false, RenderTextureFormat.RFloat);
                // The texture offsets accumulate each frame and need full precision.
                foam = WaveTexture();
                foamNext = WaveTexture();
            }
            sampler.SetMatrix("_IslandToWorld", transform.localToWorldMatrix);
            sampler.SetMatrix("_WorldToIslandShore", transform.worldToLocalMatrix);
            sampler.SetVector("_IslandShoreBounds", localBounds);
            sampler.SetVector("_IslandShoreLevels", Shader.GetGlobalVector(LevelsId));
            sampler.SetVector("_IslandTerrainBounds", Shader.GetGlobalVector(TerrainBoundsId));
            sampler.SetVector("_IslandTerrainLevels", Shader.GetGlobalVector(TerrainLevelsId));
            sampler.SetTexture(sampleKernel, "_IslandShoreField", shoreField);
            sampler.SetTexture(sampleKernel, "_IslandTerrainField", terrainField != null ? terrainField : Texture2D.blackTexture);
            sampler.SetTexture(sampleKernel, "_Samples", incident);
            Vector3 scale = transform.lossyScale;
            Vector2 cell = new Vector2(Mathf.Abs(scale.x)*localBounds.z/samples.width,
                Mathf.Abs(scale.z)*localBounds.w/samples.height) * 2f;
            sampler.SetVector("_Cell", new Vector4(cell.x,cell.y,0,0));
            ocean.BindOceanSampling(sampler, sampleKernel);
            sampler.Dispatch(sampleKernel, samples.width / 8, samples.height / 8, 1);
            float clock = Shader.GetGlobalFloat("_OceanWaveTime");
            if (simulationBedRevision != MeshBedRevision || simulationTransform != transform.localToWorldMatrix ||
                simulationBounds != localBounds || simulationBed != shoreField || float.IsNaN(lastClock) || clock < lastClock)
            {
                sampler.SetTexture(initializeKernel, "_Next", state);
                sampler.SetTexture(initializeKernel, "_Incident", incident);
                sampler.SetTexture(initializeKernel, "_Wetness", wetness);
                sampler.Dispatch(initializeKernel, 32,32,1);
                sampler.SetTexture(clearFoamKernel, "_FoamNext", foam);
                sampler.Dispatch(clearFoamKernel, 32,32,1);
                simulationBedRevision = MeshBedRevision;
                simulationTransform = transform.localToWorldMatrix;
                simulationBounds = localBounds;
                simulationBed = shoreField;
                lastClock = clock;
                pendingStepSeconds = 0;
            }

            float elapsed = Mathf.Clamp(clock-lastClock,0,Application.isPlaying ? Time.maximumDeltaTime : .1f);
            lastClock = clock;
            float maxVelocity = Mathf.Clamp(6f + Mathf.Sqrt(2f*9.81f*ocean.VerticalWaveMargin), 8f, 25f);
            float designDepth = Mathf.Max(45f,-terrainElevation.x) + 2f*ocean.VerticalWaveMargin + 8f;
            float maxDt = .42f / ((maxVelocity+Mathf.Sqrt(9.81f*designDepth)) * (1f/cell.x + 1f/cell.y));
            // Preserve substep time across frames instead of rounding every
            // frame up to an extra full-grid dispatch.
            pendingStepSeconds += elapsed;
            int steps = Mathf.FloorToInt(pendingStepSeconds/maxDt);
            pendingStepSeconds -= steps*maxDt;
            sampler.SetFloat("_SpeedLimit",maxVelocity);
            sampler.SetFloat("_Dt",maxDt);
            sampler.SetTexture(stepKernel,"_Boundary",incident);
            for (int i=0;i<steps;i++)
            {
                sampler.SetTexture(stepKernel,"_State",state);
                sampler.SetTexture(stepKernel,"_Next",next);
                sampler.Dispatch(stepKernel,32,32,1);
                (state,next)=(next,state);
            }
            sampler.SetTexture(publishKernel,"_Incident",incident);
            sampler.SetTexture(publishKernel,"_State",state);
            sampler.SetTexture(publishKernel,"_Correction",correction);
            sampler.SetTexture(publishKernel,"_Wetness",wetness);
            sampler.SetFloat("_WetnessDecay", Mathf.Exp(-.035f*elapsed));
            sampler.SetTexture(publishKernel,"_Samples",samples);
            sampler.Dispatch(publishKernel,32,32,1);
            // Carry surf-zone foam with the published current.
            float foamLife = Mathf.Max(.25f, Shader.GetGlobalVector(OceanFoamSettingsId).y);
            float shoreFoam = Shader.GetGlobalVector(OceanFoamSettingsId).z;
            sampler.SetVector("_ShoreFoamParams", new Vector4(elapsed, Mathf.Exp(-elapsed/(1.4f*foamLife)),
                Mathf.Exp(-elapsed/.9f), shoreFoam));
            sampler.SetTexture(foamKernel,"_State",state);
            sampler.SetTexture(foamKernel,"_IslandShoreField",shoreField);
            sampler.SetTexture(foamKernel,"_FoamPrevious",foam);
            sampler.SetTexture(foamKernel,"_FoamNext",foamNext);
            sampler.Dispatch(foamKernel,32,32,1);
            (foam,foamNext)=(foamNext,foam);
            Shader.SetGlobalTexture(FoamId, foam);
            Shader.SetGlobalTexture("_IslandWaveCorrection",correction);
            Shader.SetGlobalTexture("_IslandWetness",wetness);
            Shader.SetGlobalFloat("_IslandOpticsSpacing", Mathf.Max(cell.x,cell.y));
            Shader.SetGlobalTexture(Solution, samples);
            Shader.SetGlobalFloat("_IslandSolutionReady", 1);
        }

        private void BindBeachMaterial()
        {
            if (terrain == null) return;
            var shader = Resources.Load<Shader>("InteractiveBeach");
            if (shader == null || !shader.isSupported) return;

            originalTerrainMaterial = terrain.materialTemplate;
            beachMaterial = originalTerrainMaterial != null ? new Material(originalTerrainMaterial) : new Material(shader);
            beachMaterial.shader = shader;
            beachMaterial.hideFlags = HideFlags.HideAndDontSave;
            int layer = System.Array.FindIndex(terrain.terrainData.terrainLayers,
                item => item != null && item.name.IndexOf("sand", System.StringComparison.OrdinalIgnoreCase) >= 0);
            var sandLayer = Vector4.zero;
            sandLayer[layer >= 0 && layer < 4 ? layer : 0] = 1f;
            beachMaterial.SetVector("_BeachSandLayer", sandLayer);
            terrain.materialTemplate = beachMaterial;
        }

        internal static RenderTexture WaveTexture(bool mipMaps = false, RenderTextureFormat format = RenderTextureFormat.ARGBFloat)
        {
            var texture = new RenderTexture(256, 256, 0, format)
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
                Shader.SetGlobalFloat("_IslandSolutionReady", 0);
                Shader.SetGlobalVector(BoundsId, Vector4.zero);
                Shader.SetGlobalVector(TerrainBoundsId, Vector4.zero);
                return;
            }

            if (terrainDirty || ocean.transform.position.y != previousSeaLevel)
            {
                MeshBedRevision++;
                previousSeaLevel = ocean.transform.position.y;
            }
            if (terrainDirty) BuildTerrainField();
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
            ReleaseWaveTexture(ref samples);
            ReleaseWaveTexture(ref incident);
            ReleaseWaveTexture(ref state);
            ReleaseWaveTexture(ref next);
            ReleaseWaveTexture(ref correction);
            ReleaseWaveTexture(ref wetness);
            ReleaseWaveTexture(ref foam);
            ReleaseWaveTexture(ref foamNext);
            if (beachMaterial != null)
            {
                if (terrain != null && terrain.materialTemplate == beachMaterial)
                    terrain.materialTemplate = originalTerrainMaterial;
                if (Application.isPlaying) Destroy(beachMaterial);
                else DestroyImmediate(beachMaterial);
                beachMaterial = null;
                originalTerrainMaterial = null;
            }
            lastClock = float.NaN;
            if (active != this) return;
            active = null;
            Shader.SetGlobalFloat("_IslandSolutionReady",0);
            Shader.SetGlobalTexture("_IslandWetness",null);
            Shader.SetGlobalTexture(FoamId,null);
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
            terrainElevation = new Vector2(terrain.transform.position.y - ocean.transform.position.y, size.y);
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

    }
}

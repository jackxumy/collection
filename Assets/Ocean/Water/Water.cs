using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    [ExecuteAlways]
    [DefaultExecutionOrder(150)]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    [AddComponentMenu("Water/Water")]
    public sealed class Water : MonoBehaviour
    {
        private const float Gravity = 9.81f;
        private const float Tau = 2f * Mathf.PI;
        private const int SkirtRings = 32;
        private const float CenterSpacing = 0.32f;
        private const float DetailRadius = 4.2f;
        private const float DetailGridFraction = .24f;

        // Leave steepness headroom for the crest harmonics and directional modulation.
        private const float MaxSwellSteepness = 0.27f;
        public float EffectiveSwellPeriod { get; private set; }
        public const float MaxSwellAmplitude = 30f;

        [Serializable]
        public struct SeaState
        {
            [UnityEngine.Serialization.FormerlySerializedAs("significantWaveHeight")]
            [Tooltip("Offshore swell amplitude in metres, measured from mean sea level to a crest.")]
            [InspectorName("涌浪振幅 (m)"), Range(0f, MaxSwellAmplitude)] public float swellAmplitude;
            [Min(0)] public float peakPeriod;
            [Range(0, 360)] public float waveFromDegrees;
            [Min(0)] public float currentSpeed;
            [Range(0, 360)] public float currentToDegrees;
            public Spectrum spectrum;
        }

        [Serializable]
        public sealed class Spectrum
        {
            [Min(0)] public float frequencyResolution;
            public float[] frequencies;
            public float[] density;
        }

        [SerializeField] private SeaState seaState = new SeaState
        {
            swellAmplitude = 1f,
            peakPeriod = 6f,
            waveFromDegrees = 45f,
            currentSpeed = 0.25f,
            currentToDegrees = 90f
        };
        [SerializeField] private WindSeaSettings windSea = new WindSeaSettings();
        [SerializeField, Range(32, 512)] private int meshSegments = 384;
        [SerializeField] private Transform followCamera;
        [Tooltip("Flat, per-pixel shaded sea beyond the displaced grid, out to this distance (m).")]
        [SerializeField, Min(0f)] private float horizonDistance = 18000f;

        private static readonly int[] DisplacementIds = {
            Shader.PropertyToID("_OceanFFTDisplacement0"), Shader.PropertyToID("_OceanFFTDisplacement1"),
            Shader.PropertyToID("_OceanFFTDisplacement2")
        };
        private static readonly int OceanFoamSettingsId = Shader.PropertyToID("_OceanFoamSettings");
        private static readonly int WaveSettingsId = Shader.PropertyToID("_WaveSettings");
        private static readonly int WaveHeightScaleId = Shader.PropertyToID("_WaveHeightScale");


        private MeshFilter meshFilter;
        private MeshRenderer meshRenderer;
        private Material surfaceMaterial;
        private Material wireframeMaterial;
        private Mesh mesh;
        private MaterialPropertyBlock properties;
        private float meshHalfSize;
        private float meshHorizon;
        private int builtSegments;
        private bool builtDetail;
        private Transform detailTarget;
        private AdaptiveWaterGrid adaptiveGrid;
        private Rect islandArea;
        private Vector2? builtDetailCenter;
        private Rect builtIslandArea;
        private int builtBedRevision;
        private float meshVerticalMargin;
        internal float VerticalWaveMargin => meshVerticalMargin;
        private bool dirty;
        private Vector3 gridOrigin;
        private OceanFFT fft;
        private CommandBuffer fftCommands;

        public SeaState CurrentSeaState => seaState;
        internal bool IsWireframe => wireframeMaterial != null;
        internal float SurfaceReach => meshHorizon;
        internal bool CanShowWireframe => SystemInfo.supportsGeometryShaders;
        internal bool HasVisibleSurface => isActiveAndEnabled && mesh != null && meshRenderer.enabled;
        public WindSeaSettings CopyWindSeaSettings() => windSea.Copy();

        internal void SetDetailTarget(Transform target)
        {
            if (detailTarget == target) return;
            detailTarget = target;
            if (adaptiveGrid == null) dirty = true;
        }

        public void SetDebugSimulation(SeaState state, WindSeaSettings wind)
        {
            state.swellAmplitude = Mathf.Clamp(state.swellAmplitude, 0f, MaxSwellAmplitude);
            seaState = state;
            windSea = wind.Copy();
            // Apply at most once on the next frame, including during slider drags.
            dirty = true;
        }

        [Serializable]
        public struct SurfaceSettings
        {
            public float sharpCrests, roughness, capillary, subsurface, haze;
            public bool horizonFade;
            public Color scatter;
            public float suspendedSediment;
            public float underwaterBeams;
            public Color bodyColor; // sRGB, as displayed in the controls.
        }

        internal static readonly Color LowSedimentColor = new Color(.034f,.076f,.109f,1f).gamma;
        internal static readonly Color32 HighSedimentColor = new Color32(154,140,100,255);
        [SerializeField, ColorUsage(false), InspectorName("海水颜色")]
        private Color bodyColor = LowSedimentColor;
        [SerializeField, Range(0f,1f), InspectorName("悬沙浓度")] private float suspendedSediment;
        [SerializeField, Range(0f,3f), InspectorName("水下光束")] private float underwaterBeams = 1f;

        public SurfaceSettings GetSurfaceSettings()
        {
            var renderer = GetComponent<MeshRenderer>();
            var block = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(block);
            Material material = surfaceMaterial != null ? surfaceMaterial : renderer.sharedMaterial;
            float Read(string name)
            {
                int id = Shader.PropertyToID(name);
                return block.HasProperty(id) ? block.GetFloat(id) : material.GetFloat(id);
            }
            int scatterId = Shader.PropertyToID("_ScatterColor");
            Vector4 scatter = block.HasProperty(scatterId) ? block.GetVector(scatterId) : material.GetVector(scatterId);
            return new SurfaceSettings
            {
                sharpCrests = Read("_SharpCrestStrength"), roughness = Read("_Roughness"),
                capillary = Read("_CapillaryStrength"), subsurface = Read("_SubsurfaceStrength"),
                haze = Read("_HazeDensity"), horizonFade = Read("_HorizonFade") > 0.5f,
                bodyColor = this.bodyColor,
                suspendedSediment = this.suspendedSediment,
                underwaterBeams = this.underwaterBeams,
                scatter = new Color(scatter.x, scatter.y, scatter.z, 1)
            };
        }

        internal void ToggleWireframe()
        {
            if (IsWireframe)
            {
                RestoreSurfaceMaterial();
                return;
            }
            if (!CanShowWireframe || meshRenderer == null) return;
            Shader shader = Resources.Load<Shader>("WaterWireframe");
            if (shader == null || !shader.isSupported) return;
            surfaceMaterial = meshRenderer.sharedMaterial;
            wireframeMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            var surface = GetSurfaceSettings();
            wireframeMaterial.SetFloat("_SharpCrestStrength", surface.sharpCrests);
            wireframeMaterial.SetFloat("_CapillaryStrength", surface.capillary);
            meshRenderer.sharedMaterial = wireframeMaterial;
        }

        private void RestoreSurfaceMaterial()
        {
            if (wireframeMaterial == null) return;
            if (meshRenderer != null) meshRenderer.sharedMaterial = surfaceMaterial;
            if (Application.IsPlaying(gameObject)) Destroy(wireframeMaterial);
            else DestroyImmediate(wireframeMaterial);
            wireframeMaterial = null;
            surfaceMaterial = null;
        }

        private float crestStrength, capillaryStrength;

        private void BindWaterColor()
        {
            Color linear = bodyColor.linear;
            Shader.SetGlobalFloat("_UnderwaterBeams", underwaterBeams);
            Shader.SetGlobalVector("_OceanBodyColor",new Vector4(linear.r,linear.g,linear.b,suspendedSediment));
        }

        public void SetSurfaceSettings(SurfaceSettings settings)
        {
            if (meshRenderer == null || properties == null)
                return;
            meshRenderer.GetPropertyBlock(properties);
            crestStrength = Mathf.Clamp(settings.sharpCrests, 0f, 2f);
            properties.SetFloat("_SharpCrestStrength", crestStrength);
            properties.SetFloat("_Roughness", Mathf.Clamp(settings.roughness, 0.08f, 0.65f));
            capillaryStrength = Mathf.Clamp01(settings.capillary);
            properties.SetFloat("_CapillaryStrength", capillaryStrength);
            properties.SetFloat("_SubsurfaceStrength", Mathf.Clamp(settings.subsurface, 0f, 12f));
            properties.SetFloat("_HazeDensity", Mathf.Clamp01(settings.haze));
            properties.SetFloat("_HorizonFade", settings.horizonFade ? 1f : 0f);
            if (settings.bodyColor.a > 0f) bodyColor = settings.bodyColor;
            suspendedSediment = Mathf.Clamp01(settings.suspendedSediment);
            underwaterBeams = Mathf.Clamp(settings.underwaterBeams, 0f, 3f);
            BindWaterColor();
            properties.SetVector("_ScatterColor", new Vector4(settings.scatter.r, settings.scatter.g, settings.scatter.b, 0));
            meshRenderer.SetPropertyBlock(properties);
        }

        public void SetSeaState(SeaState state)
        {
            state.swellAmplitude = Mathf.Clamp(state.swellAmplitude, 0f, MaxSwellAmplitude);
            seaState = state;
            if (isActiveAndEnabled)
                Refresh();
        }

        private void OnEnable()
        {
            gridOrigin = transform.position;
            meshFilter = GetComponent<MeshFilter>();
            meshRenderer = GetComponent<MeshRenderer>();
            properties = new MaterialPropertyBlock();
            if (meshRenderer.sharedMaterial != null)
            {
                var surface = GetSurfaceSettings();
                crestStrength = surface.sharpCrests;
                capillaryStrength = surface.capillary;
            }
            CreateFFT();
            Refresh();
        }

        private void CreateFFT()
        {
            var compute = Resources.Load<ComputeShader>("OceanFFT");
            if (compute == null || !OceanFFT.Supported)
            {
                Shader.SetGlobalVector("_OceanFFTInvLengths", Vector4.zero);
                Debug.LogWarning("Ocean FFT unavailable; rendering swell wave trains only.", this);
                return;
            }

            fft = new OceanFFT(compute);
            fftCommands = new CommandBuffer { name = "Ocean FFT" };
#if UNITY_EDITOR
            UnityEditor.EditorApplication.update += RequestOceanPreview;
#endif
        }

#if UNITY_EDITOR
        private double nextPreview;
        private void RequestOceanPreview()
        {
            if (Application.isPlaying || UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode ||
                UnityEditor.EditorApplication.isCompiling || UnityEditor.EditorApplication.isUpdating) return;
            double now = UnityEditor.EditorApplication.timeSinceStartup;
            if (now < nextPreview) return;
            nextPreview = now + 1.0 / 30.0;
            UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
            UnityEditor.SceneView.RepaintAll();
        }
#endif

        private void OnValidate()
        {
            // Unity can call OnValidate from its loading thread.
            dirty = true;
        }

        private void Update()
        {
            if (dirty)
                Refresh();
            float clock = Application.isPlaying ? Time.timeSinceLevelLoad : Time.realtimeSinceStartup;
            Shader.SetGlobalFloat("_OceanWaveTime", clock);
            BindWaterColor();
            Shader.SetGlobalVector("_OceanOptics", new Vector4(transform.position.y, crestStrength, capillaryStrength, meshVerticalMargin + 1f));
            Shader.SetGlobalFloat("_OceanOpticsActive", 1f);
            if (fft == null) return;
            fftCommands.Clear();
            fft.Simulate(fftCommands, clock);
            Graphics.ExecuteCommandBuffer(fftCommands);
        }

        private void LateUpdate()
        {
            bool hasIsland = IslandShore.TryGetWaterMeshArea(this, out Rect area);
            if (hasIsland != (adaptiveGrid != null) || (hasIsland && area != islandArea))
                Refresh();
            if (hasIsland && adaptiveGrid != null)
            {
                adaptiveGrid.ApplyReady(mesh);
                Vector2? refinementCenter = IslandDetailCenter();
                if (refinementCenter != builtDetailCenter || builtBedRevision != IslandShore.MeshBedRevision)
                {
                    BuildIslandGrid(refinementCenter, meshHalfSize, meshHorizon);
                    UpdateMeshBounds(meshHalfSize, meshHorizon, meshVerticalMargin);
                }
                return;
            }

            Transform target = detailTarget != null ? detailTarget : followCamera;
            if (target == null || mesh == null || !Application.IsPlaying(gameObject))
                return;

            // Snap the camera-centered grid by its finest step. The wave phase stays in world space.
            float spacing = 2f / builtSegments * (builtDetail
                ? DetailRadius / DetailGridFraction : meshHalfSize * CenterSpacing);
            Vector3 displacement = target.position - gridOrigin;
            Vector3 center = gridOrigin;
            center.x += Mathf.Round(displacement.x / spacing) * spacing;
            center.z += Mathf.Round(displacement.z / spacing) * spacing;
            transform.position = center;
        }

        private void OnDisable()
        {
            Shader.SetGlobalFloat("_OceanOpticsActive", 0f);
            RestoreSurfaceMaterial();
            Shader.SetGlobalVector("_WaveTrain", Vector4.zero);
            Shader.SetGlobalVector(OceanFoamSettingsId, Vector4.zero);
#if UNITY_EDITOR
            UnityEditor.EditorApplication.update -= RequestOceanPreview;
#endif
            fft?.Dispose();
            fft = null;
            fftCommands?.Release();
            fftCommands = null;
            ReleaseMesh();
            adaptiveGrid = null;
        }


        private void Refresh()
        {
            dirty = false;
            float amplitude = Mathf.Clamp(seaState.swellAmplitude, 0f, MaxSwellAmplitude);
            float tp = seaState.peakPeriod;
            ReadPeakPeriod(seaState.spectrum, ref tp);
            tp = tp > 0f ? tp : 6f;

            float wavelength = Mathf.Max(Gravity * tp * tp / Tau, Tau * amplitude / MaxSwellSteepness);
            float trainK = Tau / wavelength;
            EffectiveSwellPeriod = Tau / Mathf.Sqrt(Gravity * trainK);
            float heading = seaState.waveFromDegrees + 180f;
            Vector2 direction = Bearing(heading);
            Vector2 current = Bearing(seaState.currentToDegrees) * Mathf.Max(0f, seaState.currentSpeed);
            float windSeaHeight = windSea.SignificantHeight();
            float heightScale = Mathf.Sqrt(amplitude * amplitude + 0.25f * windSeaHeight * windSeaHeight) + 1e-3f;
            float trainOmega = Mathf.Sqrt(Gravity * trainK) + trainK * Vector2.Dot(direction, current);
            Vector4 train = new Vector4(direction.x * trainK, direction.y * trainK, trainOmega, amplitude);
            Shader.SetGlobalVector("_WaveTrain", train);
            // Allow for the full swell excursion and superimposed wind waves.
            float verticalMargin = amplitude + 4f * windSeaHeight;
            Vector2 windDirection = Bearing(heading + windSea.directionOffset);
            Shader.SetGlobalVector("_OceanWindDirection", new Vector4(windDirection.x, windDirection.y, windSea.PeakAngularFrequency(), 0));
            Shader.SetGlobalVector(OceanFoamSettingsId, new Vector4(windSea.foamEnabled ? 1f : 0f,
                Mathf.Max(.25f, windSea.foamLifetime), Mathf.Max(0f, windSea.shoreFoam), 0f));
            fft?.Configure(windSea, heading + windSea.directionOffset);
            float halfSize = Mathf.Clamp(wavelength * 3f, 60f, 1200f);
            bool hasIsland = IslandShore.TryGetWaterMeshArea(this, out Rect area);
            if (hasIsland)
                halfSize = Mathf.NextPowerOfTwo(Mathf.CeilToInt(Mathf.Max(halfSize,
                    Mathf.Max(area.width, area.height) * .5f + 40f)));
            float horizon = horizonDistance;
            if (followCamera != null && followCamera.TryGetComponent(out Camera viewCamera))
                horizon = Mathf.Min(horizon, viewCamera.farClipPlane * 0.95f);
            horizon = Mathf.Max(horizon, halfSize);
            if (hasIsland)
                UpdateIslandMesh(area, halfSize, horizon);
            else
            {
                if (adaptiveGrid != null) ReleaseMesh();
                adaptiveGrid = null;
                UpdateMesh(halfSize, horizon);
            }
            meshVerticalMargin = verticalMargin;
            UpdateMeshBounds(halfSize, horizon, verticalMargin);

            meshRenderer.GetPropertyBlock(properties);
            properties.SetVector(WaveSettingsId, new Vector4(direction.x, direction.y, halfSize, horizon));
            properties.SetFloat(WaveHeightScaleId, heightScale);
            meshRenderer.SetPropertyBlock(properties);
        }

        internal void BindOceanSampling(ComputeShader shader, int kernel)
        {
            shader.SetFloat("_SharpCrestStrength", crestStrength);
            shader.SetFloat("_CapillaryStrength", capillaryStrength);
            shader.SetVector("_WaveTrain", Shader.GetGlobalVector("_WaveTrain"));
            shader.SetFloat("_OceanWaveTime", Shader.GetGlobalFloat("_OceanWaveTime"));
            shader.SetVector("_OceanFFTInvLengths", Shader.GetGlobalVector("_OceanFFTInvLengths"));
            shader.SetVector("_OceanWindDirection", Shader.GetGlobalVector("_OceanWindDirection"));
            for (int i = 0; i < DisplacementIds.Length; i++)
            {
                int id = DisplacementIds[i];
                var texture = Shader.GetGlobalTexture(id);
                shader.SetTexture(kernel, id, texture != null ? texture : Texture2D.blackTexture);
            }
        }

        private static void ReadPeakPeriod(Spectrum spectrum, ref float tp)
        {
            if (spectrum == null || !(spectrum.frequencyResolution > 0f) ||
                spectrum.frequencies == null || spectrum.density == null)
                return;

            float peakDensity = 0f;
            float peakFrequency = 0f;
            int count = Mathf.Min(spectrum.frequencies.Length, spectrum.density.Length);
            for (int i = 0; i < count; i++)
            {
                float frequency = spectrum.frequencies[i];
                float density = spectrum.density[i];
                if (!(frequency > 0f && density > 0f) || float.IsInfinity(frequency) || float.IsInfinity(density))
                    continue;

                float binEnergy = density * spectrum.frequencyResolution;
                if (!(binEnergy > 0f) || float.IsInfinity(binEnergy))
                    continue;

                if (density > peakDensity)
                {
                    peakDensity = density;
                    peakFrequency = frequency;
                }
            }

            if (!(tp > 0f) && peakFrequency > 0f)
                tp = 1f / peakFrequency;
        }

        private static Vector2 Bearing(float degrees)
        {
            float radians = degrees * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
        }

        private void UpdateMesh(float halfSize, float horizon)
        {
            bool detail = detailTarget != null;
            int segments = Mathf.Clamp(meshSegments, 32, 512);
            if (detail) segments = Mathf.Max(segments, 352);
            if (mesh == null || builtSegments != segments || meshHalfSize != halfSize || meshHorizon != horizon ||
                builtDetail != detail)
            {
                ReleaseMesh();
                int stride = segments + 1;
                int perimeter = 4 * segments;
                int rings = horizon > halfSize * 1.01f ? SkirtRings : 0;
                var vertices = new Vector3[stride * stride + perimeter * rings];
                var gridSamples = new Vector2[vertices.Length];
                var indices = new int[6 * segments * segments + 6 * perimeter * rings];
                var axis = new float[stride];
                for (int i = 0; i < stride; i++)
                {
                    float t = 2f * i / segments - 1f;
                    axis[i] = detail ? DetailCoordinate(t, halfSize) : halfSize * t * Mathf.Lerp(CenterSpacing, 1f, t * t);
                }
                for (int z = 0; z <= segments; z++)
                for (int x = 0; x <= segments; x++)
                {
                    int i = z * stride + x;
                    vertices[i] = new Vector3(axis[x], 0f, axis[z]);
                    float dx = (axis[Mathf.Min(x + 1, segments)] - axis[Mathf.Max(0, x - 1)]) / (x == 0 || x == segments ? 1f : 2f);
                    float dz = (axis[Mathf.Min(z + 1, segments)] - axis[Mathf.Max(0, z - 1)]) / (z == 0 || z == segments ? 1f : 2f);
                    gridSamples[i] = new Vector2(Mathf.Max(dx, dz), 0f);
                }

                int next = 0;
                for (int z = 0; z < segments; z++)
                for (int x = 0; x < segments; x++)
                {
                    int first = z * stride + x;
                    indices[next++] = first;
                    indices[next++] = first + stride;
                    indices[next++] = first + 1;
                    indices[next++] = first + 1;
                    indices[next++] = first + stride;
                    indices[next++] = first + stride + 1;
                }

                // Far skirt: square rings that grow geometrically out to the horizon. The first ring
                // reuses the grid's edge vertices, so the seam has no T-junctions. Every ring keeps
                // the same vertex count, and the skirt stays flat (the shader fades displacement
                // to zero before the grid edge), so snapping the mesh to the camera cannot swim.
                if (rings > 0)
                {
                    var edge = new int[perimeter];
                    int e = 0;
                    for (int x = 0; x < segments; x++) edge[e++] = x;
                    for (int z = 0; z < segments; z++) edge[e++] = z * stride + segments;
                    for (int x = segments; x > 0; x--) edge[e++] = segments * stride + x;
                    for (int z = segments; z > 0; z--) edge[e++] = z * stride;

                    float growth = Mathf.Pow(horizon / halfSize, 1f / rings);
                    int innerStart = -1;
                    for (int ring = 1; ring <= rings; ring++)
                    {
                        float scale = Mathf.Pow(growth, ring);
                        int ringStart = stride * stride + (ring - 1) * perimeter;
                        for (int i = 0; i < perimeter; i++)
                            vertices[ringStart + i] = vertices[edge[i]] * scale;

                        for (int i = 0; i < perimeter; i++)
                        {
                            int j = (i + 1) % perimeter;
                            int a = innerStart < 0 ? edge[i] : innerStart + i;
                            int b = innerStart < 0 ? edge[j] : innerStart + j;
                            int c = ringStart + i;
                            int d = ringStart + j;
                            indices[next++] = a;
                            indices[next++] = b;
                            indices[next++] = c;
                            indices[next++] = b;
                            indices[next++] = d;
                            indices[next++] = c;
                        }

                        innerStart = ringStart;
                    }
                }

                mesh = new Mesh { name = "Water Grid", hideFlags = HideFlags.HideAndDontSave };
                if (vertices.Length > ushort.MaxValue)
                    mesh.indexFormat = IndexFormat.UInt32;
                mesh.vertices = vertices;
                mesh.uv = gridSamples;
                mesh.SetIndices(indices, MeshTopology.Triangles, 0, false);
                meshFilter.sharedMesh = mesh;
                meshHalfSize = halfSize;
                meshHorizon = horizon;
                builtSegments = segments;
                builtDetail = detail;
            }

        }

        private void UpdateIslandMesh(Rect area, float halfSize, float horizon)
        {
            bool rebuild = adaptiveGrid == null || meshHalfSize != halfSize || meshHorizon != horizon || area != islandArea;
            if (adaptiveGrid == null)
            {
                ReleaseMesh();
                adaptiveGrid = new AdaptiveWaterGrid();
                mesh = new Mesh { name = "Adaptive island water grid", hideFlags = HideFlags.HideAndDontSave,
                    indexFormat = IndexFormat.UInt32 };
                mesh.MarkDynamic();
                meshFilter.sharedMesh = mesh;
            }
            islandArea = area;
            transform.position = new Vector3(area.center.x, transform.position.y, area.center.y);
            Vector2? center = IslandDetailCenter();
            if (rebuild || center != builtDetailCenter)
                BuildIslandGrid(center, halfSize, horizon);
        }

        private Vector2? IslandDetailCenter()
        {
            if (detailTarget == null || !Application.IsPlaying(gameObject)) return null;
            Vector3 local = transform.InverseTransformPoint(detailTarget.position);
            const float snap = 1.5f;
            return new Vector2(Mathf.Round(local.x / snap) * snap, Mathf.Round(local.z / snap) * snap);
        }

        private void BuildIslandGrid(Vector2? center, float halfSize, float horizon)
        {
            if (meshHalfSize != halfSize || meshHorizon != horizon || builtBedRevision != IslandShore.MeshBedRevision ||
                builtIslandArea != islandArea || mesh.vertexCount == 0)
            {
                adaptiveGrid.Build(mesh, halfSize, horizon, SkirtRings, islandArea.center, center);
                builtIslandArea = islandArea;
            }
            else adaptiveGrid.RequestDetail(center);
            meshHalfSize = halfSize;
            meshHorizon = horizon;
            builtDetailCenter = center;
            builtBedRevision = IslandShore.MeshBedRevision;
        }

        private void UpdateMeshBounds(float halfSize, float horizon, float verticalMargin)
        {
            // Wave orbits can move vertices out of the undeformed grid bounds.
            float horizontalExtent = Mathf.Max(halfSize + verticalMargin * 1.25f + 1f, horizon);
            mesh.bounds = new Bounds(Vector3.zero,
                new Vector3(2f * horizontalExtent, 2f * (verticalMargin + 1f), 2f * horizontalExtent));
        }

        private static float DetailCoordinate(float t, float halfSize)
        {
            float radius = Mathf.Abs(t);
            if (radius <= DetailGridFraction)
                return t * (DetailRadius / DetailGridFraction);

            // Match spacing at the join, then widen the same connected grid
            // toward the sea. The horizon skirt still shares its outer edge.
            float outer = (radius - DetailGridFraction) / (1f - DetailGridFraction);
            float span = halfSize - DetailRadius;
            float slope = DetailRadius / DetailGridFraction * (1f - DetailGridFraction) / span;
            return Mathf.Sign(t) * (DetailRadius + span * Mathf.Lerp(outer * outer * outer, outer, slope));
        }

        private void ReleaseMesh()
        {
            if (mesh == null)
                return;

            if (meshFilter != null && meshFilter.sharedMesh == mesh)
                meshFilter.sharedMesh = null;
            if (Application.IsPlaying(gameObject))
                Destroy(mesh);
            else
                DestroyImmediate(mesh);
            mesh = null;
        }
    }
}

using System;
using System.Collections.Generic;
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
        private const int SwellCount = 32;
        private const float Gravity = 9.81f;
        private const float Tau = 2f * Mathf.PI;
        private const float CrossingSwellAngle = 63f;
        private const float SwellSteepness = 0.28f;
        private const int SkirtRings = 32;
        private const float CenterSpacing = 0.32f;
        private const float DetailRadius = 4.2f;
        private const float DetailGridFraction = .24f;

        [Serializable]
        public struct SeaState
        {
            [Min(0)] public float significantWaveHeight;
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
            significantWaveHeight = 1.2f,
            peakPeriod = 6f,
            waveFromDegrees = 45f,
            currentSpeed = 0.25f,
            currentToDegrees = 90f
        };
        [SerializeField, Range(0.1f, 16f)] private float displayGain = 1.65f;
        [Tooltip("Fraction of the displayed height carried by the long-crested Gerstner swell. " +
                 "The short-crested wind sea comes from the FFT simulation.")]
        [SerializeField, Range(0f, 1f)] private float swellShare = 0.55f;
        [SerializeField] private WindSeaSettings windSea = new WindSeaSettings();
        [SerializeField, Range(32, 512)] private int meshSegments = 384;
        [SerializeField] private Transform followCamera;
        [Tooltip("Flat, per-pixel shaded sea beyond the displaced grid, out to this distance (m).")]
        [SerializeField, Min(0f)] private float horizonDistance = 18000f;

        private static readonly int SwellWavesId = Shader.PropertyToID("_SwellWaves");
        private static readonly int SwellDirectionsId = Shader.PropertyToID("_SwellDirections");
        private static readonly int GridSpacingId = Shader.PropertyToID("_GridSpacing");
        private static readonly int WaveSettingsId = Shader.PropertyToID("_WaveSettings");
        private static readonly int WaveHeightScaleId = Shader.PropertyToID("_WaveHeightScale");
        private static readonly int CoastSwellId = Shader.PropertyToID("_CoastSwell");
        private static readonly int CoastSwellVectorId = Shader.PropertyToID("_CoastSwellVector");

        private readonly Vector4[] swellWaves = new Vector4[SwellCount];
        private readonly Vector4[] swellDirections = new Vector4[SwellCount];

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
        private bool dirty;
        private Vector3 gridOrigin;
        private OceanFFT fft;
        private CommandBuffer fftCommands;

        public bool waveTrains = true;
        public SeaState CurrentSeaState => seaState;
        public float DisplayGain => displayGain;
        internal float WindSpeed => windSea.windSpeed;
        public float SwellShare => swellShare;
        internal bool IsWireframe => wireframeMaterial != null;
        internal bool CanShowWireframe => SystemInfo.supportsGeometryShaders;
        internal bool HasVisibleSurface => isActiveAndEnabled && mesh != null && meshRenderer.enabled;
        public WindSeaSettings CopyWindSeaSettings() => windSea.Copy();

        internal void SetDetailTarget(Transform target)
        {
            if (detailTarget == target) return;
            detailTarget = target;
            if (adaptiveGrid == null) dirty = true;
        }

        public void SetDebugSimulation(SeaState state, float gain, float share, WindSeaSettings wind)
        {
            seaState = state;
            displayGain = Mathf.Clamp(gain, 0.1f, 16f);
            swellShare = Mathf.Clamp01(share);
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
        }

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
            wireframeMaterial.SetFloat("_SharpCrestStrength", GetSurfaceSettings().sharpCrests);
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

        public void SetSurfaceSettings(SurfaceSettings settings)
        {
            if (meshRenderer == null || properties == null)
                return;
            meshRenderer.GetPropertyBlock(properties);
            properties.SetFloat("_SharpCrestStrength", Mathf.Clamp(settings.sharpCrests, 0f, 2f));
            properties.SetFloat("_Roughness", Mathf.Clamp(settings.roughness, 0.08f, 0.65f));
            properties.SetFloat("_CapillaryStrength", Mathf.Clamp01(settings.capillary));
            properties.SetFloat("_SubsurfaceStrength", Mathf.Clamp(settings.subsurface, 0f, 12f));
            properties.SetFloat("_HazeDensity", Mathf.Clamp01(settings.haze));
            properties.SetFloat("_HorizonFade", settings.horizonFade ? 1f : 0f);
            properties.SetVector("_ScatterColor", new Vector4(settings.scatter.r, settings.scatter.g, settings.scatter.b, 0));
            meshRenderer.SetPropertyBlock(properties);
        }

        public void SetSeaState(SeaState state)
        {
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
            CreateFFT();
            Refresh();
        }

        private void CreateFFT()
        {
            var compute = Resources.Load<ComputeShader>("OceanFFT");
            if (compute == null || !OceanFFT.Supported)
            {
                Shader.SetGlobalVector("_OceanFFTInvLengths", Vector4.zero);
                Debug.LogWarning("Ocean FFT unavailable; rendering Gerstner swell only.", this);
                return;
            }

            fft = new OceanFFT(compute);
            fftCommands = new CommandBuffer { name = "Ocean FFT" };
            RenderPipelineManager.beginContextRendering += SimulateFFT;
        }

        private void SimulateFFT(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (fft == null)
                return;
            float time = Application.isPlaying ? Time.timeSinceLevelLoad : Time.realtimeSinceStartup;
            fftCommands.Clear();
            fft.Simulate(fftCommands, time);
            context.ExecuteCommandBuffer(fftCommands);
            fftCommands.Clear();
        }

        private void OnValidate()
        {
            // Unity can call OnValidate from its loading thread.
            dirty = true;
        }

        private void Update()
        {
            if (dirty)
                Refresh();
        }

        private void LateUpdate()
        {
            if (publishedTrains != waveTrains) Refresh();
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
            RestoreSurfaceMaterial();
            Shader.SetGlobalVector(CoastSwellId, Vector4.zero);
            Shader.SetGlobalVector("_WaveTrain", Vector4.zero);
            RenderPipelineManager.beginContextRendering -= SimulateFFT;
            fft?.Dispose();
            fft = null;
            fftCommands?.Release();
            fftCommands = null;
            ReleaseMesh();
            adaptiveGrid = null;
        }

        private bool publishedTrains;

        private void Refresh()
        {
            dirty = false;
            float hs = seaState.significantWaveHeight;
            float tp = seaState.peakPeriod;
            List<Bin> bins = ReadSpectrum(seaState.spectrum, ref hs, ref tp);
            hs = hs > 0f ? hs : 1f;
            tp = tp > 0f ? tp : 6f;
            if (bins.Count == 0)
                BuildFallbackSpectrum(bins, tp);

            float wavelength = Mathf.Clamp(Gravity * tp * tp / Tau, 8f, 400f);
            float gain = Mathf.Clamp(displayGain, 0.1f, 16f);
            float heading = seaState.waveFromDegrees + 180f;
            Vector2 direction = Bearing(heading);
            Vector2 current = Bearing(seaState.currentToDegrees) * Mathf.Max(0f, seaState.currentSpeed);
            float swellHeight = hs * gain * Mathf.Clamp01(swellShare);
            float verticalMargin = BuildSwell(bins, swellHeight, tp, heading, current);
            float windSeaHeight = windSea.SignificantHeight();
            // Include the transverse swell envelope, bound harmonics and crest lift.
            verticalMargin = (verticalMargin * 1.91f * 1.115f + windSeaHeight * 2.05f) * 1.95f;
            // Two standard deviations of the combined (independent) sea heights.
            float heightScale = 0.5f * Mathf.Sqrt(swellHeight * swellHeight + windSeaHeight * windSeaHeight) + 1e-3f;
            // Two bounded ridge octaves (1 + 0.34), at material strength up to 2.
            verticalMargin += heightScale * 2.68f;
            int guide = 0;
            float best = float.MaxValue;
            float peakFrequency = Tau / tp;
            for (int i = 0; i < swellWaves.Length; i++)
            {
                float frequency = Mathf.Sqrt(swellWaves[i].y * Gravity);
                Vector4 travel = swellDirections[i];
                float score = Mathf.Abs(frequency / peakFrequency - 1f) +
                    1f - Vector2.Dot(new Vector2(travel.x, travel.y), direction);
                if (score >= best) continue;
                best = score;
                guide = i;
            }
            Vector4 wave = swellWaves[guide], waveDirection = swellDirections[guide];
            publishedTrains = waveTrains;
            float trainLength = Mathf.Clamp(.14f * wavelength, 6f, 14f);
            float trainK = Tau / trainLength;
            float trainAmplitude = Mathf.Min(.42f * swellHeight, .22f / trainK);
            float trainOmega = Mathf.Sqrt(Gravity * trainK) + trainK * Vector2.Dot(direction, current);
            Vector4 train = new Vector4(direction.x * trainK, direction.y * trainK, trainOmega, trainAmplitude);
            Shader.SetGlobalVector("_WaveTrain", waveTrains ? train : Vector4.zero);

            // The coast uses the incident wave of the selected swell mode.
            Vector4 coastVector = waveTrains
                ? new Vector4(train.x, train.y, direction.x, direction.y)
                : new Vector4(waveDirection.x * wave.y, waveDirection.y * wave.y, waveDirection.x, waveDirection.y);
            Vector4 coastWave = waveTrains
                ? new Vector4(trainOmega, .5f * Mathf.PI, trainAmplitude + .001f, 1f)
                : new Vector4(wave.z, wave.w, heightScale, 0f);
            Shader.SetGlobalVector(CoastSwellId, coastWave);
            Shader.SetGlobalVector(CoastSwellVectorId, coastVector);
            if (waveTrains) verticalMargin = Mathf.Max(verticalMargin, 1.2f * trainAmplitude);
            Vector2 windDirection = Bearing(heading + windSea.directionOffset);
            Shader.SetGlobalVector("_OceanWindDirection", new Vector4(windDirection.x, windDirection.y, 0, 0));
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
            properties.SetVectorArray(SwellWavesId, swellWaves);
            properties.SetVectorArray(SwellDirectionsId, swellDirections);
            properties.SetVector(WaveSettingsId, new Vector4(direction.x, direction.y, halfSize, horizon));
            properties.SetFloat(WaveHeightScaleId, heightScale);
            properties.SetFloat(GridSpacingId, 2f * halfSize / Mathf.Clamp(meshSegments, 32, 512));
            meshRenderer.SetPropertyBlock(properties);
        }

        internal void BindCoastalSpectrum(ComputeShader shader)
        {
            shader.SetVectorArray("_SwellWaves", swellWaves);
            shader.SetVectorArray("_SwellDirections", swellDirections);
            Vector2 heading = Bearing(seaState.waveFromDegrees + 180f);
            shader.SetVector("_WaveSettings", new Vector4(heading.x, heading.y, 0, 0));
        }

        private static List<Bin> ReadSpectrum(Spectrum spectrum, ref float hs, ref float tp)
        {
            var bins = new List<Bin>();
            if (spectrum == null || !(spectrum.frequencyResolution > 0f) ||
                spectrum.frequencies == null || spectrum.density == null)
                return bins;

            float energy = 0f;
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

                bins.Add(new Bin(frequency, spectrum.frequencyResolution, binEnergy));
                energy += binEnergy;
                if (density > peakDensity)
                {
                    peakDensity = density;
                    peakFrequency = frequency;
                }
            }

            if (bins.Count > 0)
            {
                bins.Sort((a, b) => a.Frequency.CompareTo(b.Frequency));
                if (!(hs > 0f))
                    hs = 4f * Mathf.Sqrt(energy);
                if (!(tp > 0f))
                    tp = 1f / peakFrequency;
            }

            return bins;
        }

        private static void BuildFallbackSpectrum(List<Bin> bins, float tp)
        {
            float peak = 1f / tp;
            float step = peak / 8f;
            for (int i = 0; i < 24; i++)
            {
                // Pierson–Moskowitz in frequency/peak units. Synthesis only needs relative energy.
                float ratio = 0.6f + i / 8f;
                float weight = Mathf.Pow(ratio, -5f) * Mathf.Exp(-1.25f * Mathf.Pow(ratio, -4f));
                bins.Add(new Bin(peak * ratio, step, weight));
            }
        }

        private float BuildSwell(List<Bin> bins, float hs, float tp, float heading, Vector2 current)
        {
            double totalEnergy = 0;
            foreach (Bin bin in bins)
                totalEnergy += bin.Energy;

            float amplitude = hs * Mathf.Sqrt(2f / SwellCount) / 4f;
            var random = new WaveRandom(Mathf.Max(1, Mathf.RoundToInt(hs * 1000f + tp * 10f)));
            int binIndex = 0;
            double consumed = 0;
            for (int i = 0; i < SwellCount; i++)
            {
                double target = (i + random.Next()) * totalEnergy / SwellCount;
                while (binIndex < bins.Count - 1 && target > consumed + bins[binIndex].Energy)
                {
                    consumed += bins[binIndex].Energy;
                    binIndex++;
                }

                Bin bin = bins[binIndex];
                float frequency = Mathf.Max(0.02f, bin.Frequency +
                    ((float)((target - consumed) / bin.Energy) - 0.5f) * bin.Width);
                float angularFrequency = Tau * frequency;
                float k = angularFrequency * angularFrequency / Gravity;
                // Give one quarter of the swell energy to a crossing system while preserving
                // the period distribution and total variance supplied by the wave spectrum.
                bool crossing = i % 4 == 1;
                float spread = crossing ? 36f : 50f;
                float bearing = heading + (crossing ? -CrossingSwellAngle : 0f);
                Vector2 direction = Bearing(bearing + (random.Next() + random.Next() - 1f) * spread);
                float omega = angularFrequency + k * Vector2.Dot(direction, current);
                float orbit = Mathf.Min(amplitude * 0.6f, SwellSteepness / (1.91f * SwellCount * k));
                swellWaves[i] = new Vector4(amplitude, k, omega, random.Next() * Tau);
                swellDirections[i] = new Vector4(direction.x, direction.y, orbit, 0f);
            }

            return amplitude * SwellCount;
        }

        // Unity world convention for this ocean: +X is east and +Z is north.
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
            Rect localArea = new Rect(islandArea.position - islandArea.center, islandArea.size);
            if (meshHalfSize != halfSize || meshHorizon != horizon || builtBedRevision != IslandShore.MeshBedRevision ||
                builtIslandArea != islandArea || mesh.vertexCount == 0)
            {
                adaptiveGrid.Build(mesh, halfSize, horizon, SkirtRings, localArea, islandArea.center, center);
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

        private readonly struct Bin
        {
            public readonly float Frequency;
            public readonly float Width;
            public readonly float Energy;

            public Bin(float frequency, float width, float energy)
            {
                Frequency = frequency;
                Width = width;
                Energy = energy;
            }
        }

        private struct WaveRandom
        {
            private long seed;

            public WaveRandom(int seed)
            {
                this.seed = 1L + (seed - 1L) % 2147483646L;
            }

            public float Next()
            {
                seed = seed * 16807L % 2147483647L;
                return (float)(seed / 2147483647.0);
            }
        }
    }
}

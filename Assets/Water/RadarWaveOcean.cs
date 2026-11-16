using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace RadarWave
{
    [ExecuteAlways]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer))]
    [AddComponentMenu("Water/Radar Wave Ocean")]
    public sealed class RadarWaveOcean : MonoBehaviour
    {
        private const int SwellCount = 32;
        private const int WindCount = 12;
        private const float Gravity = 9.81f;
        private const float Tau = 2f * Mathf.PI;
        // Unit chop statistics from SeascapeView.tsx's deterministic calibration.
        private const float ChopMean = 1.1769141f;
        private const float ChopDeviation = 0.5257025f;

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
        [SerializeField, Range(0.1f, 16f)] private float displayGain = 8f;
        [SerializeField, Range(32, 512)] private int meshSegments = 384;
        [SerializeField] private Transform followCamera;

        private static readonly int SwellWavesId = Shader.PropertyToID("_SwellWaves");
        private static readonly int SwellDirectionsId = Shader.PropertyToID("_SwellDirections");
        private static readonly int WindWavesId = Shader.PropertyToID("_WindWaves");
        private static readonly int WindDirectionsId = Shader.PropertyToID("_WindDirections");
        private static readonly int WaveSettingsId = Shader.PropertyToID("_WaveSettings");
        private static readonly int ChopSettingsId = Shader.PropertyToID("_ChopSettings");

        private readonly Vector4[] swellWaves = new Vector4[SwellCount];
        private readonly Vector4[] swellDirections = new Vector4[SwellCount];
        private readonly Vector4[] windWaves = new Vector4[WindCount];
        private readonly Vector4[] windDirections = new Vector4[WindCount];

        private MeshFilter meshFilter;
        private MeshRenderer meshRenderer;
        private Mesh mesh;
        private MaterialPropertyBlock properties;
        private float meshHalfSize;
        private int builtSegments;
        private bool dirty;
        private Vector3 gridOrigin;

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
            Refresh();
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
            if (followCamera == null || mesh == null || !Application.IsPlaying(gameObject))
                return;

            // Shift by whole grid cells. Wave phases use world XZ, so overlapping vertices keep their phase.
            float spacing = 2f * meshHalfSize / builtSegments;
            Vector3 displacement = followCamera.position - gridOrigin;
            Vector3 center = gridOrigin;
            center.x += Mathf.Round(displacement.x / spacing) * spacing;
            center.z += Mathf.Round(displacement.z / spacing) * spacing;
            transform.position = center;
        }

        private void OnDisable()
        {
            ReleaseMesh();
        }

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
            float swellAmplitude = hs * gain * 0.5f;
            float chopHeight = hs * gain * 0.03f / (4f * ChopDeviation);
            float chopWavelength = wavelength * 0.25f;

            float verticalMargin = BuildSwell(bins, hs, tp, gain, heading, current);
            float windHeight = BuildWind(wavelength, hs, tp, heading, current);
            verticalMargin += 1.3f * (windHeight + 3f * chopHeight);
            float halfSize = Mathf.Clamp(wavelength * 3f, 60f, 1200f);
            UpdateMesh(halfSize, verticalMargin);

            meshRenderer.GetPropertyBlock(properties);
            properties.SetVectorArray(SwellWavesId, swellWaves);
            properties.SetVectorArray(SwellDirectionsId, swellDirections);
            properties.SetVectorArray(WindWavesId, windWaves);
            properties.SetVectorArray(WindDirectionsId, windDirections);
            properties.SetVector(WaveSettingsId, new Vector4(swellAmplitude, direction.x, direction.y, halfSize));
            properties.SetVector(ChopSettingsId, new Vector4(chopHeight, ChopMean * chopHeight,
                Mathf.PI / chopWavelength, Mathf.Sqrt(Gravity * chopWavelength / Tau)));
            meshRenderer.SetPropertyBlock(properties);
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

        private float BuildSwell(List<Bin> bins, float hs, float tp, float gain, float heading, Vector2 current)
        {
            double totalEnergy = 0;
            foreach (Bin bin in bins)
                totalEnergy += bin.Energy;

            float amplitude = hs * gain * Mathf.Sqrt(2f / SwellCount) / 4f;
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
                Vector2 direction = Bearing(heading + (random.Next() + random.Next() - 1f) * 20f);
                float omega = angularFrequency + k * Vector2.Dot(direction, current);
                swellWaves[i] = new Vector4(amplitude, k, omega, random.Next() * Tau);
                swellDirections[i] = new Vector4(direction.x, direction.y, 0f, 0f);
            }

            return amplitude * SwellCount;
        }

        private float BuildWind(float wavelength, float hs, float tp, float heading, Vector2 current)
        {
            var random = new WaveRandom(Mathf.Max(1, Mathf.RoundToInt(hs * 777f + tp * 31f)));
            float totalHeight = 0f;
            for (int i = 0; i < WindCount; i++)
            {
                float lambda = wavelength / (2.5f * Mathf.Pow(2f, (i + random.Next()) / WindCount));
                float k = Tau / lambda;
                Vector2 direction = Bearing(heading + (random.Next() + random.Next() - 1f) * 40f);
                float omega = Mathf.Sqrt(Gravity * k) + k * Vector2.Dot(direction, current);
                float amplitude = 0.8f * 0.7f / (WindCount * k);
                windWaves[i] = new Vector4(amplitude, k, omega, random.Next() * Tau);
                windDirections[i] = new Vector4(direction.x, direction.y, 0f, 0f);
                totalHeight += amplitude;
            }

            return totalHeight;
        }

        // Unity world convention for this ocean: +X is east and +Z is north.
        private static Vector2 Bearing(float degrees)
        {
            float radians = degrees * Mathf.Deg2Rad;
            return new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
        }

        private void UpdateMesh(float halfSize, float verticalMargin)
        {
            int segments = Mathf.Clamp(meshSegments, 32, 512);
            if (mesh == null || builtSegments != segments || meshHalfSize != halfSize)
            {
                ReleaseMesh();
                int stride = segments + 1;
                var vertices = new Vector3[stride * stride];
                var indices = new int[6 * segments * segments];
                float spacing = halfSize * 2f / segments;
                for (int z = 0; z <= segments; z++)
                for (int x = 0; x <= segments; x++)
                    vertices[z * stride + x] = new Vector3(x * spacing - halfSize, 0f, z * spacing - halfSize);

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

                mesh = new Mesh { name = "Radar Wave Grid", hideFlags = HideFlags.HideAndDontSave };
                if (vertices.Length > ushort.MaxValue)
                    mesh.indexFormat = IndexFormat.UInt32;
                mesh.vertices = vertices;
                mesh.SetIndices(indices, MeshTopology.Triangles, 0, false);
                meshFilter.sharedMesh = mesh;
                meshHalfSize = halfSize;
                builtSegments = segments;
            }

            // Wave orbits can move vertices out of the undeformed grid bounds.
            float horizontalMargin = verticalMargin * 1.25f + 1f;
            mesh.bounds = new Bounds(Vector3.zero,
                new Vector3(2f * (halfSize + horizontalMargin), 2f * (verticalMargin + 1f),
                    2f * (halfSize + horizontalMargin)));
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

using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    [Serializable]
    public sealed class WindSeaSettings
    {
        public bool enabled = true;
        [Tooltip("Wind speed at 10 m (m/s). Drives the JONSWAP wind-sea spectrum.")]
        [Range(0.5f, 25f)] public float windSpeed = 6f;
        [Tooltip("Fetch, the open-water distance the wind has blown over (km).")]
        [Range(1f, 1000f)] public float fetchKm = 80f;
        [Tooltip("Wind direction relative to the swell (degrees).")]
        [Range(-180f, 180f)] public float directionOffset = 42f;
        [Range(1f, 7f)] public float peakEnhancement = 3.3f;
        [Range(0f, 3f)] public float amplitude = 1f;
        [Tooltip("Horizontal displacement scale. Sharpens crests and flattens troughs.")]
        [Range(0f, 1.6f)] public float choppiness = 0.9f;
        public int seed = 1337;

        public WindSeaSettings Copy() => (WindSeaSettings)MemberwiseClone();

        internal float PeakAngularFrequency()
        {
            float speed = Mathf.Max(.5f, windSpeed);
            float fetchMetres = 1000f * Mathf.Max(1f, fetchKm);
            return Mathf.Max(.877f * 9.81f / speed,
                22f * Mathf.Pow(9.81f * 9.81f / (speed * fetchMetres), 1f / 3f));
        }

        // Fetch-limited significant height, capped by a fully developed sea (Pierson-Moskowitz).
        public float SignificantHeight()
        {
            if (!enabled)
                return 0f;
            float fetchLimited = 0.0016f * windSpeed * Mathf.Sqrt(fetchKm * 1000f / 9.81f);
            float developed = 0.22f * windSpeed * windSpeed / 9.81f;
            return Mathf.Min(fetchLimited, developed) * amplitude;
        }
    }

    /// <summary>Three-cascade Tessendorf FFT wind sea evaluated on the GPU.</summary>
    internal sealed class OceanFFT : IDisposable
    {
        public const int Size = 256;
        // Incommensurate patch sizes so the three tiling periods never line up.
        public static readonly float[] Lengths = { 211f, 37.3f, 7.13f };
        private const int Cascades = 3;
        private const float BandOverlapTexels = 6f;

        private static readonly int H0Id = Shader.PropertyToID("_H0");
        private static readonly int SpectrumAId = Shader.PropertyToID("_SpectrumA");
        private static readonly int SpectrumBId = Shader.PropertyToID("_SpectrumB");
        private static readonly int TargetId = Shader.PropertyToID("_Target");
        private static readonly int DisplacementId = Shader.PropertyToID("_Displacement");
        private static readonly int SlopesId = Shader.PropertyToID("_Slopes");
        private static readonly int ExtraId = Shader.PropertyToID("_Extra");
        private static readonly int SeedId = Shader.PropertyToID("_Seed");
        private static readonly int LengthId = Shader.PropertyToID("_Length");
        private static readonly int KMinId = Shader.PropertyToID("_KMin");
        private static readonly int KMaxId = Shader.PropertyToID("_KMax");
        private static readonly int WindSpeedId = Shader.PropertyToID("_WindSpeed");
        private static readonly int FetchId = Shader.PropertyToID("_Fetch");
        private static readonly int WindDirectionId = Shader.PropertyToID("_WindDirection");
        private static readonly int PeakEnhancementId = Shader.PropertyToID("_PeakEnhancement");
        private static readonly int AmplitudeId = Shader.PropertyToID("_Amplitude");
        private static readonly int TimeId = Shader.PropertyToID("_SimulationTime");
        private static readonly int ChoppinessId = Shader.PropertyToID("_Choppiness");
        private static readonly int InvLengthsId = Shader.PropertyToID("_OceanFFTInvLengths");

        private readonly ComputeShader shader;
        private readonly int initKernel, timeKernel, rowsKernel, columnsKernel, resolveKernel;
        private readonly RenderTexture[] h0 = new RenderTexture[Cascades];
        private readonly RenderTexture[] spectrumA = new RenderTexture[Cascades];
        private readonly RenderTexture[] spectrumB = new RenderTexture[Cascades];
        private readonly RenderTexture[] displacement = new RenderTexture[Cascades];
        private readonly RenderTexture[] slopes = new RenderTexture[Cascades];
        private readonly RenderTexture[] extra = new RenderTexture[Cascades];
        private bool spectrumDirty = true;
        private float choppiness;
        private int seed;
        private float windSpeed = 6f;
        private float fetch = 80000f;
        private Vector2 windDirection = Vector2.up;
        private float peakEnhancement = 3.3f;
        private float amplitude = 1f;

        public static bool Supported => SystemInfo.supportsComputeShaders &&
                                        SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBFloat);

        public OceanFFT(ComputeShader shader)
        {
            this.shader = shader;
            initKernel = shader.FindKernel("InitSpectrum");
            timeKernel = shader.FindKernel("TimeSpectrum");
            rowsKernel = shader.FindKernel("FFTRows");
            columnsKernel = shader.FindKernel("FFTColumns");
            resolveKernel = shader.FindKernel("Resolve");
            for (int c = 0; c < Cascades; c++)
            {
                h0[c] = Create($"FFT h0 {c}", RenderTextureFormat.ARGBFloat, false);
                spectrumA[c] = Create($"FFT spectrum A {c}", RenderTextureFormat.ARGBFloat, false);
                spectrumB[c] = Create($"FFT spectrum B {c}", RenderTextureFormat.ARGBFloat, false);
                displacement[c] = Create($"FFT displacement {c}", RenderTextureFormat.ARGBHalf, true);
                slopes[c] = Create($"FFT slopes {c}", RenderTextureFormat.ARGBHalf, true);
                extra[c] = Create($"FFT slope moments {c}", RenderTextureFormat.ARGBHalf, true);
                Shader.SetGlobalTexture("_OceanFFTDisplacement" + c, displacement[c]);
                Shader.SetGlobalTexture("_OceanFFTSlopes" + c, slopes[c]);
                Shader.SetGlobalTexture("_OceanFFTExtra" + c, extra[c]);
            }
            Shader.SetGlobalVector(InvLengthsId,
                new Vector4(1f / Lengths[0], 1f / Lengths[1], 1f / Lengths[2], 1f));
        }

        private static RenderTexture Create(string name, RenderTextureFormat format, bool sampled)
        {
            var texture = new RenderTexture(Size, Size, 0, format, RenderTextureReadWrite.Linear)
            {
                name = name,
                hideFlags = HideFlags.HideAndDontSave,
                enableRandomWrite = true,
                useMipMap = sampled,
                autoGenerateMips = false,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = sampled ? FilterMode.Trilinear : FilterMode.Point,
                anisoLevel = sampled ? 8 : 0
            };
            texture.Create();
            return texture;
        }

        public void Configure(WindSeaSettings settings, float windAngleDegrees)
        {
            // Unity bearings are clockwise from +Z.
            float radians = windAngleDegrees * Mathf.Deg2Rad;
            var direction = new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
            float speed = Mathf.Max(.5f, settings.windSpeed);
            float fetchMeters = Mathf.Max(1f, settings.fetchKm) * 1000f;
            float gamma = Mathf.Max(1f, settings.peakEnhancement);
            float gain = settings.enabled ? settings.amplitude : 0f;
            spectrumDirty |= seed != settings.seed || windSpeed != speed || fetch != fetchMeters ||
                windDirection != direction || peakEnhancement != gamma || amplitude != gain;
            seed = settings.seed;
            windSpeed = speed;
            fetch = fetchMeters;
            windDirection = direction;
            peakEnhancement = gamma;
            amplitude = gain;
            // Limit horizontal compression as the characteristic steepness k_p H_s grows.
            float peak = settings.PeakAngularFrequency();
            float steepness = peak * peak * settings.SignificantHeight() / 9.81f;
            choppiness = settings.choppiness / (1f + settings.choppiness * steepness);
            Shader.SetGlobalVector(InvLengthsId, new Vector4(1f / Lengths[0], 1f / Lengths[1], 1f / Lengths[2],
                settings.enabled ? 1f : 0f));
        }

        public void Simulate(CommandBuffer commands, float time)
        {
            for (int c = 0; c < Cascades; c++)
            {
                // Each cascade owns a band of wavenumbers so no wave is counted twice.
                float kMin = c == 0 ? 0f : 2f * Mathf.PI / Lengths[c] * BandOverlapTexels;
                float kMax = c == Cascades - 1 ? float.MaxValue : 2f * Mathf.PI / Lengths[c + 1] * BandOverlapTexels;
                commands.SetComputeFloatParam(shader, LengthId, Lengths[c]);
                commands.SetComputeFloatParam(shader, KMinId, kMin);
                commands.SetComputeFloatParam(shader, KMaxId, kMax);
                int groups = Size / 8;

                if (spectrumDirty)
                {
                    commands.SetComputeIntParam(shader, SeedId, seed + 7919 * c);
                    commands.SetComputeFloatParam(shader, WindSpeedId, windSpeed);
                    commands.SetComputeFloatParam(shader, FetchId, fetch);
                    commands.SetComputeVectorParam(shader, WindDirectionId, windDirection);
                    commands.SetComputeFloatParam(shader, PeakEnhancementId, peakEnhancement);
                    commands.SetComputeFloatParam(shader, AmplitudeId, amplitude);
                    commands.SetComputeTextureParam(shader, initKernel, H0Id, h0[c]);
                    commands.DispatchCompute(shader, initKernel, groups, groups, 1);
                }

                commands.SetComputeFloatParam(shader, TimeId, time);
                commands.SetComputeTextureParam(shader, timeKernel, H0Id, h0[c]);
                commands.SetComputeTextureParam(shader, timeKernel, SpectrumAId, spectrumA[c]);
                commands.SetComputeTextureParam(shader, timeKernel, SpectrumBId, spectrumB[c]);
                commands.DispatchCompute(shader, timeKernel, groups, groups, 1);

                InverseFFT(commands, spectrumA[c]);
                InverseFFT(commands, spectrumB[c]);

                commands.SetComputeFloatParam(shader, ChoppinessId, choppiness);
                commands.SetComputeTextureParam(shader, resolveKernel, SpectrumAId, spectrumA[c]);
                commands.SetComputeTextureParam(shader, resolveKernel, SpectrumBId, spectrumB[c]);
                commands.SetComputeTextureParam(shader, resolveKernel, DisplacementId, displacement[c]);
                commands.SetComputeTextureParam(shader, resolveKernel, SlopesId, slopes[c]);
                commands.SetComputeTextureParam(shader, resolveKernel, ExtraId, extra[c]);
                commands.DispatchCompute(shader, resolveKernel, groups, groups, 1);

                commands.GenerateMips(displacement[c]);
                commands.GenerateMips(slopes[c]);
                commands.GenerateMips(extra[c]);
            }
            spectrumDirty = false;
        }

        private void InverseFFT(CommandBuffer commands, RenderTexture target)
        {
            commands.SetComputeTextureParam(shader, rowsKernel, TargetId, target);
            commands.DispatchCompute(shader, rowsKernel, 1, Size, 1);
            commands.SetComputeTextureParam(shader, columnsKernel, TargetId, target);
            commands.DispatchCompute(shader, columnsKernel, Size, 1, 1);
        }

        public void Dispose()
        {
            Shader.SetGlobalVector(InvLengthsId, Vector4.zero);
            for (int c = 0; c < Cascades; c++)
            {
                Release(h0[c]);
                Release(spectrumA[c]);
                Release(spectrumB[c]);
                Release(displacement[c]);
                Release(slopes[c]);
                Release(extra[c]);
            }
        }

        private static void Release(RenderTexture texture)
        {
            if (texture == null)
                return;
            texture.Release();
            CoreUtils.Destroy(texture);
        }
    }
}

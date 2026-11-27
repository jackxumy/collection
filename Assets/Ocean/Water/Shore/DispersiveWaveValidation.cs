#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Water
{
    // Fig. 6 isolates the Airy operator. Fig. 9 measures the recombined solver.
    // Both experiments use the production kernels, staggered reconstruction and FFT.
    internal static class DispersiveWaveValidation
    {
        private const int Size = 256;
        private const int Frames = 720;
        private const float Dt = 1f / 60f;
        private const float Depth = 4f;
        private static readonly int[] Modes = { 16, 32, 64, 120 };

        [MenuItem("Tools/Water/Validate dispersive shallow water")]
        public static void Run()
        {
            MeasureTank(true);
            MeasureTank(false);
            Debug.Log("DISPERSIVE_WAVE_VALIDATION_PASS");
        }

        private static void MeasureTank(bool uniformAiry)
        {
            var allocated = new List<RenderTexture>();
            RenderTexture Create()
            {
                var result = IslandShore.WaveTexture();
                allocated.Add(result);
                return result;
            }

            var previousTarget = RenderTexture.active;
            var shader = UnityEngine.Object.Instantiate(Resources.Load<ComputeShader>("IslandWave"));
            var readback = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
            try
            {
                var state = Create();
                var next = Create();
                var coast = Create();
                var forcing = Create();
                var faces = Create();
                using (var step = new DispersiveShoreStep(shader, state, next, coast, forcing, faces, uniformAiry))
                {
                    var pixels = new Color[Size * Size];
                    Array.Fill(pixels, new Color(1, -Depth, -Depth, -Depth));
                    readback.SetPixels(pixels);
                    readback.Apply();
                    Graphics.CopyTexture(readback, coast);

                    var basis = new double[Modes.Length, Size];
                    for (int x = 0; x < Size; x++)
                    {
                        double elevation = 0;
                        for (int m = 0; m < Modes.Length; m++)
                        {
                            basis[m, x] = Math.Cos(2 * Math.PI * Modes[m] * (x + .5) / Size);
                            elevation += .002 * basis[m, x];
                        }
                        for (int z = 0; z < Size; z++)
                            pixels[z * Size + x] = new Color((float)elevation, 0, 0, 0);
                    }
                    readback.SetPixels(pixels);
                    readback.Apply();
                    Graphics.CopyTexture(readback, forcing);
                    shader.SetVector("_Cell", Vector4.one);
                    shader.SetFloat("_Dt", Dt);
                    step.Initialize(state, coast, forcing);

                    var trace = new double[Frames + 1, Modes.Length];
                    double initialVolume = 0;
                    for (int i = 0; i <= Frames; i++)
                    {
                        bool fullGrid = i == 0 || i == Frames;
                        RenderTexture.active = state;
                        readback.ReadPixels(new Rect(0, fullGrid ? 0 : Size / 2, Size, fullGrid ? Size : 1), 0, 0, false);
                        var data = readback.GetRawTextureData<Color>();
                        for (int x = 0; x < Size; x++)
                            for (int m = 0; m < Modes.Length; m++)
                                trace[i, m] += data[x].r * basis[m, x];
                        if (fullGrid)
                        {
                            double volume = 0;
                            foreach (Color cell in data)
                            {
                                if (!(cell.g >= 0) || float.IsInfinity(cell.g))
                                    throw new InvalidOperationException("Invalid water column in tank");
                                volume += cell.g;
                            }
                            if (i == 0) initialVolume = volume;
                            else
                            {
                                double drift = Math.Abs(volume / initialVolume - 1);
                                Debug.Log($"CLOSED_TANK pureAiry={uniformAiry} relativeVolumeDrift={drift:G5}");
                                if (!(drift < 1e-6)) throw new InvalidOperationException("Tank volume drift");
                            }
                        }
                        if (i < Frames)
                        {
                            RenderTexture.active = previousTarget;
                            step.Advance(state);
                            (state, next) = (next, state);
                        }
                    }
                    for (int m = 0; m < Modes.Length; m++) CheckFrequency(trace, m, uniformAiry);
                    if (!uniformAiry) CheckSandCrown(step, state, next, coast, forcing, readback);
                }
            }
            finally
            {
                RenderTexture.active = previousTarget;
                UnityEngine.Object.DestroyImmediate(readback);
                UnityEngine.Object.DestroyImmediate(shader);
                foreach (var texture in allocated)
                {
                    texture.Release();
                    UnityEngine.Object.DestroyImmediate(texture);
                }
            }
        }

        private static void CheckSandCrown(DispersiveShoreStep step, RenderTexture state, RenderTexture next,
            RenderTexture coast, RenderTexture forcing, Texture2D readback)
        {
            // Symmetric sand ridge with a 6 cm sheet on the crown, no incident
            // flux and no outlets. Draining the ridge must conserve tank volume.
            float Bed(int x) => Mathf.Max(-.5f, .45f - .10f * Mathf.Abs(x - Size / 2));
            var bath = new Color[Size * Size];
            var initial = new Color[bath.Length];
            double initialVolume = 0;
            for (int i = 0; i < bath.Length; i++)
            {
                int x = i % Size;
                float bed = Bed(x);
                float level = Mathf.Max(0, bed + .06f);
                bath[i] = new Color(1, Mathf.Max(bed, Bed(x + 1)), bed, bed);
                initial[i] = new Color(level, 0, 0, 0);
                initialVolume += level - bed;
            }
            readback.SetPixels(bath);
            readback.Apply();
            Graphics.CopyTexture(readback, coast);
            readback.SetPixels(initial);
            readback.Apply();
            Graphics.CopyTexture(readback, forcing);
            step.Initialize(state, coast, forcing);
            for (int i = 0; i < Frames; i++)
            {
                step.Advance(state);
                (state, next) = (next, state);
            }
            RenderTexture.active = state;
            readback.ReadPixels(new Rect(0, 0, Size, Size), 0, 0, false);
            var cells = readback.GetRawTextureData<Color>();
            double volume = 0;
            float maxCrownDepth = 0;
            for (int i = 0; i < cells.Length; i++)
            {
                if (!(cells[i].g >= 0)) throw new InvalidOperationException("Invalid ridge water column");
                volume += cells[i].g;
                if (i % Size == Size / 2) maxCrownDepth = Mathf.Max(maxCrownDepth, cells[i].g);
            }
            double drift = Math.Abs(volume / initialVolume - 1);
            Debug.Log($"SAND_CROWN initial=0.06 final={maxCrownDepth:G5} relativeVolumeDrift={drift:G5}");
            if (!(maxCrownDepth < .015f && drift < 1e-5))
                throw new InvalidOperationException("Unforced sand crown failed to drain conservatively");
        }

        private static void CheckFrequency(double[,] trace, int m, bool pureAiry)
        {
            double first = 0, last = 0;
            int crossings = 0;
            for (int i = 1; i <= Frames; i++)
            {
                double a = trace[i - 1, m], b = trace[i, m];
                if (!(a > 0 && b <= 0)) continue;
                last = Dt * (i - 1 + a / (a - b));
                if (crossings++ == 0) first = last;
            }
            if (crossings < 2) throw new InvalidOperationException("Insufficient standing wave periods");
            double k = 2 * Math.PI * Modes[m] / Size;
            double measured = 2 * Math.PI * (crossings - 1) / ((last - first) * k);
            double airy = Math.Sqrt(9.81 * Math.Tanh(k * Depth) / k);
            // Linear transfer of 128 centered diffusion steps for this mode.
            double lowPass = Math.Pow(1 - .25 * Depth * Depth / 64 * (2 - 2 * Math.Cos(k)), 128);
            double bulk = Math.Sqrt(9.81 * Depth) * 2 * Math.Sin(k / 2) / k;
            double expected = pureAiry ? airy : Math.Sqrt(lowPass * bulk * bulk + (1 - lowPass) * airy * airy);
            double error = Math.Abs(measured / expected - 1);
            Debug.Log($"WAVE_MODE pureAiry={pureAiry} wavelength={Size/(double)Modes[m]:F4} " +
                $"measured={measured:F6} Airy={airy:F6} expected={expected:F6} relativeError={error:G5}");
            if (!(error < .005)) throw new InvalidOperationException("Standing wave phase speed regression");
        }
    }
}
#endif

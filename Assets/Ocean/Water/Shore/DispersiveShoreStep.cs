using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    // Records both ping-pong directions once. Each substep reads the current
    // incident field and bathymetry, and uses the timestep set by IslandShore.
    internal sealed class DispersiveShoreStep : System.IDisposable
    {
        private readonly ComputeShader solver, fft;
        private readonly RenderTexture alpha, bulkA, bulkB, oldVelocity, velocity;
        private readonly RenderTexture history, newHistory, spectrum, shallowPair, deepPair;
        private readonly RenderTexture amplified, transported;
        private readonly CommandBuffer forward, backward;
        private readonly RenderTexture firstState;

        public DispersiveShoreStep(ComputeShader solver, RenderTexture state, RenderTexture next,
            RenderTexture coast, RenderTexture forcing, RenderTexture faces, bool uniformAiryReference = false)
        {
            this.solver = solver;
            fft = Resources.Load<ComputeShader>("OceanFFT");
            alpha = IslandShore.WaveTexture();
            bulkA = IslandShore.WaveTexture();
            bulkB = IslandShore.WaveTexture();
            oldVelocity = IslandShore.WaveTexture();
            velocity = IslandShore.WaveTexture();
            history = IslandShore.WaveTexture();
            newHistory = IslandShore.WaveTexture();
            spectrum = IslandShore.WaveTexture();
            shallowPair = IslandShore.WaveTexture();
            deepPair = IslandShore.WaveTexture();
            amplified = IslandShore.WaveTexture();
            transported = IslandShore.WaveTexture();
            firstState = state;
            forward = Record(state, next, coast, forcing, faces, uniformAiryReference);
            backward = Record(next, state, coast, forcing, faces, uniformAiryReference);
        }

        public void Initialize(RenderTexture state, RenderTexture coast, RenderTexture forcing)
        {
            int kernel = solver.FindKernel("Initialize");
            solver.SetTexture(kernel, "_Coast", coast);
            solver.SetTexture(kernel, "_Forcing", forcing);
            solver.SetTexture(kernel, "_Next", state);
            solver.SetTexture(kernel, "_Aux", history);
            solver.Dispatch(kernel, 32, 32, 1);
        }

        public void Advance(RenderTexture state) =>
            Graphics.ExecuteCommandBuffer(state == firstState ? forward : backward);

        private CommandBuffer Record(RenderTexture state, RenderTexture next, RenderTexture coast,
            RenderTexture forcing, RenderTexture faces, bool uniformAiryReference)
        {
            var commands = new CommandBuffer { name = "Dispersive shallow water" };
            void Dispatch(string name, params (string uniform, RenderTexture texture)[] bindings)
            {
                int kernel = solver.FindKernel(name);
                foreach (var binding in bindings)
                    commands.SetComputeTextureParam(solver, kernel, binding.uniform, binding.texture);
                commands.DispatchCompute(solver, kernel, 32, 32, 1);
            }
            void Transform(RenderTexture texture)
            {
                int rows = fft.FindKernel("FFTRows"), columns = fft.FindKernel("FFTColumns");
                commands.SetComputeTextureParam(fft, rows, "_Target", texture);
                commands.DispatchCompute(fft, rows, 1, 256, 1);
                commands.SetComputeTextureParam(fft, columns, "_Target", texture);
                commands.DispatchCompute(fft, columns, 256, 1, 1);
            }

            if (uniformAiryReference)
            {
                // Section 5.1 and Fig. 6 isolate the Airy operator with zero
                // bulk discharge and a constant bulk free surface in a flat tank.
                commands.SetRenderTarget(bulkB);
                commands.ClearRenderTarget(false, true, Color.clear);
            }
            else
            {
                Dispatch("Diffusivity", ("_State", state), ("_Next", alpha));
                RenderTexture read = state;
                for (int i = 0; i < 128; i++)
                {
                    RenderTexture write = (i & 1) == 0 ? bulkA : bulkB;
                    Dispatch("Diffuse", ("_Bulk", read), ("_Alpha", alpha), ("_Next", write));
                    read = write;
                }
            }
            Dispatch("BulkVelocity", ("_Bulk", bulkB), ("_History", history), ("_Next", oldVelocity));
            Dispatch("BulkStep", ("_Bulk", bulkB), ("_OldVelocity", oldVelocity), ("_Coast", coast), ("_Next", velocity));
            Dispatch("SpectrumInput", ("_State", state), ("_Bulk", bulkB), ("_Coast", coast),
                ("_History", history), ("_Next", spectrum), ("_Aux", newHistory));
            commands.CopyTexture(newHistory, history);
            Transform(spectrum);
            Dispatch("Airy", ("_Spectrum", spectrum), ("_Next", shallowPair), ("_Aux", deepPair));
            Transform(shallowPair);
            Transform(deepPair);
            Dispatch("Amplify", ("_DepthPairA", shallowPair), ("_DepthPairB", deepPair),
                ("_Velocity", velocity), ("_State", state), ("_Bulk", bulkB), ("_Coast", coast), ("_Next", amplified));
            Dispatch("Transport", ("_Velocity", velocity), ("_Transported", amplified), ("_Next", transported));
            Dispatch("Merge", ("_State", state), ("_Velocity", velocity), ("_Transported", transported),
                ("_Bulk", bulkB), ("_Coast", coast), ("_Forcing", forcing), ("_Next", faces));
            Dispatch("Advance", ("_State", state), ("_Coast", coast), ("_Forcing", forcing), ("_Faces", faces), ("_Next", next));
            return commands;
        }

        public void Dispose()
        {
            forward.Release();
            backward.Release();
            foreach (var texture in new[] {alpha,bulkA,bulkB,oldVelocity,velocity,history,newHistory,
                spectrum,shallowPair,deepPair,amplified,transported})
            {
                texture.Release();
                if (Application.isPlaying) Object.Destroy(texture);
                else Object.DestroyImmediate(texture);
            }
        }
    }
}

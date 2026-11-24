using UnityEngine;

namespace Water
{
    internal sealed class ShoreInteractionField : System.IDisposable
    {
        private const int Size = 384;
        private const float Extent = 20f;
        // dx=.052m and c<=sqrt(g*2.5) require a substep below 7.4ms in 2D.
        private const float MaxWaterStep = .005f;
        private static readonly int BoundsId = Shader.PropertyToID("_ShoreInteractionBounds");
        private static readonly int FieldId = Shader.PropertyToID("_ShoreInteractionField");
        private static readonly int WaterFieldId = Shader.PropertyToID("_ShoreWaterState");
        private readonly Vector4[] steps = new Vector4[8];
        private readonly Vector4[] contacts = new Vector4[8];
        private readonly ComputeShader simulation;
        private readonly int beachKernel;
        private readonly int waterKernel;
        private readonly int scrollKernel;
        private Vector4 area;
        private RenderTexture beach, nextBeach;
        private RenderTexture water, nextWater;
        private readonly RenderTexture incoming;
        private int stepCount;

        public ShoreInteractionField(ComputeShader shader, Vector2 center)
        {
            simulation = Object.Instantiate(shader);
            beachKernel = simulation.FindKernel("UpdateBeach");
            waterKernel = simulation.FindKernel("StepWater");
            scrollKernel = simulation.FindKernel("Scroll");
            area = new Vector4(center.x - Extent * .5f, center.y - Extent * .5f, Extent, Extent);
            simulation.SetInt("_FieldSize", Size);
            simulation.SetVector("_InteractionArea", area);
            beach = CreateTexture("Sand wetness and footprints");
            nextBeach = CreateTexture("Sand wetness and footprints (back)");
            water = CreateTexture("Shallow water elevation and flux");
            nextWater = CreateTexture("Shallow water elevation and flux (back)");
            incoming = CreateTexture("Incident wave elevation and flux");
            int clear = simulation.FindKernel("Clear");
            Clear(clear, beach);
            Clear(clear, water);
            Publish();
        }

        private void Clear(int kernel, RenderTexture texture)
        {
            simulation.SetTexture(kernel, "_Result", texture);
            simulation.Dispatch(kernel, Size / 8, Size / 8, 1);
        }

        private static RenderTexture CreateTexture(string name)
        {
            var texture = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = name,
                enableRandomWrite = true,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };
            texture.Create();
            return texture;
        }

        public void Follow(Vector2 center)
        {
            Vector2 offset = center - new Vector2(area.x + Extent * .5f, area.y + Extent * .5f);
            if (Mathf.Max(Mathf.Abs(offset.x), Mathf.Abs(offset.y)) < 2.5f) return;
            float cellSize = Extent / Size;
            int x = Mathf.RoundToInt(offset.x / cellSize);
            int z = Mathf.RoundToInt(offset.y / cellSize);
            simulation.SetVector("_ScrollOffset", new Vector4(x, z, 0f, 0f));
            Scroll(ref beach, ref nextBeach);
            Scroll(ref water, ref nextWater);
            area.x += x * cellSize;
            area.y += z * cellSize;
            simulation.SetVector("_InteractionArea", area);
        }

        private void Scroll(ref RenderTexture current, ref RenderTexture back)
        {
            simulation.SetTexture(scrollKernel, "_Previous", current);
            simulation.SetTexture(scrollKernel, "_Result", back);
            simulation.Dispatch(scrollKernel, Size / 8, Size / 8, 1);
            (current, back) = (back, current);
        }

        public void Stamp(Vector3 contact, Vector3 forward, float sand, float water, float radius = 0f)
        {
            if (stepCount >= steps.Length) return;
            steps[stepCount] = new Vector4(contact.x, contact.z, forward.x, forward.z);
            contacts[stepCount++] = new Vector4(contact.y, sand, water, radius);
        }

        private Vector3? previousBottom;
        private float previousRadius;
        public void SetBody(Vector3 bottom, float radius)
        {
            Vector3 start = previousBottom ?? bottom;
            if (radius != previousRadius || (bottom-start).sqrMagnitude > 4f) start = bottom;
            simulation.SetVector("_WakeStart",new Vector4(start.x,start.z,0,0));
            previousBottom = bottom;
            previousRadius = radius;
            simulation.SetVector("_Body", new Vector4(bottom.x, bottom.z, bottom.y, radius));
        }

        public void Advance(float time, float delta)
        {
            var shore = Shader.GetGlobalTexture("_IslandShoreField");
            var terrain = Shader.GetGlobalTexture("_IslandTerrainField");
            var bounds = Shader.GetGlobalVector("_IslandShoreBounds");
            if (shore == null || terrain == null || bounds.z <= 0f || delta <= 0f) return;
            simulation.SetFloat("_DeltaSeconds", delta);
            simulation.SetVector("_ShoreTime", new Vector4(time / 20f, time, time * 2f, time * 3f));
            simulation.SetVector("_IslandShoreBounds", bounds);
            simulation.SetVector("_IslandShoreLevels", Shader.GetGlobalVector("_IslandShoreLevels"));
            simulation.SetVector("_IslandTerrainBounds", Shader.GetGlobalVector("_IslandTerrainBounds"));
            simulation.SetVector("_IslandTerrainLevels", Shader.GetGlobalVector("_IslandTerrainLevels"));
            simulation.SetMatrix("_WorldToIslandShore", Shader.GetGlobalMatrix("_WorldToIslandShore"));
            simulation.SetVector("_CoastSwell", Shader.GetGlobalVector("_CoastSwell"));
            simulation.SetVector("_CoastSwellVector", Shader.GetGlobalVector("_CoastSwellVector"));
            simulation.SetTexture(beachKernel, "_IslandShoreField", shore);
            simulation.SetTexture(beachKernel, "_IslandTerrainField", terrain);
            Texture solution = Shader.GetGlobalTexture("_IslandSolution");
            simulation.SetTexture(beachKernel, "_IslandSolution", solution != null ? solution : Texture2D.blackTexture);
            simulation.SetFloat("_IslandSolutionReady", Shader.GetGlobalFloat("_IslandSolutionReady"));
            simulation.SetTexture(beachKernel, "_Previous", beach);
            simulation.SetTexture(beachKernel, "_Result", nextBeach);
            simulation.SetTexture(beachKernel, "_IncomingResult", incoming);
            simulation.SetInt("_StepCount", stepCount);
            if (stepCount > 0)
            {
                simulation.SetVectorArray("_Steps", steps);
                simulation.SetVectorArray("_Contacts", contacts);
            }
            simulation.Dispatch(beachKernel, Size / 8, Size / 8, 1);
            (beach, nextBeach) = (nextBeach, beach);

            float elapsed = Mathf.Min(delta, .08f);
            int substeps = Mathf.CeilToInt(elapsed / MaxWaterStep);
            simulation.SetFloat("_DeltaSeconds", elapsed / substeps);
            simulation.SetTexture(waterKernel, "_BeachState", beach);
            simulation.SetTexture(waterKernel, "_Incoming", incoming);
            for (int i = 0; i < substeps; i++)
            {
                simulation.SetFloat("_WakeFraction", (i + .5f) / substeps);
                simulation.SetFloat("_FrameSeconds", delta);
                simulation.SetInt("_InjectSteps", i == 0 && stepCount > 0 ? 1 : 0);
                simulation.SetTexture(waterKernel, "_WaterState", water);
                simulation.SetTexture(waterKernel, "_Result", nextWater);
                simulation.Dispatch(waterKernel, Size / 8, Size / 8, 1);
                (water, nextWater) = (nextWater, water);
            }
            stepCount = 0;
            Publish();
        }

        private void Publish()
        {
            Shader.SetGlobalTexture(FieldId, beach);
            Shader.SetGlobalTexture(WaterFieldId, water);
            Shader.SetGlobalVector(BoundsId, new Vector4(area.x, area.y, 1f / area.z, 1f / area.w));
        }

        public void Dispose()
        {
            Shader.SetGlobalVector(BoundsId, Vector4.zero);
            Shader.SetGlobalTexture(FieldId, null);
            Shader.SetGlobalTexture(WaterFieldId, null);
            Release(beach);
            Release(nextBeach);
            Release(water);
            Release(nextWater);
            Release(incoming);
            Object.Destroy(simulation);
        }

        private static void Release(RenderTexture texture)
        {
            texture.Release();
            Object.Destroy(texture);
        }
    }
}

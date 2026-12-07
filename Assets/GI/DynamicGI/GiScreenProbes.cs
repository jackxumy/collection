using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.Lighting
{
    // Lumen screen probe gather driver: probes on a tile grid (plus adaptive probes at discontinuities), 8x8
    // octahedral importance-sampled traces, spatial probe filtering and SH integration. The fragment gather
    // interpolates the probes' SH with each pixel's normal (GiScreenProbeCommon.hlsl).
    internal sealed class GiScreenProbes : IDisposable
    {
        private const int Texels = 64, ShCount = 9;
        private static readonly uint[] Zero = { 0u };
        private static readonly uint[] EmptyComparison = new uint[24];
        private static Vector4[] solidAngles;
        private readonly ComputeShader shader;
        private readonly int placeUniform, placeAdaptive, trace, filter, worldMark, worldCompact, worldPrepare, worldTrace;
        // World radiance cache clipmap (Lumen world space probes).
        private const int WorldMaxLevels = 4;
        private readonly Vector4[] worldLevels = new Vector4[WorldMaxLevels];
        private GraphicsBuffer worldMarks, worldMeta, worldRadiance, worldList, worldArgs;
        private int worldResolution, worldLevelCount, worldCapacity;
        private readonly GraphicsBuffer[] headers = new GraphicsBuffer[2], radiance = new GraphicsBuffer[2];
        private GraphicsBuffer sh, adaptiveIndex, counter, rayComparison;
        private int gridX, gridY, tile, capacity, current;
        private bool hasPrevious;

        internal static GiScreenProbes Last { get; private set; } // diagnostics (validation reads it by reflection)
        internal int UniformCount => gridX * gridY;
        internal int Capacity => capacity;

        internal GiScreenProbes(ComputeShader shader)
        {
            this.shader = shader;
            placeUniform = shader.FindKernel("PlaceUniform");
            placeAdaptive = shader.FindKernel("PlaceAdaptive");
            trace = shader.FindKernel("Trace");
            filter = shader.FindKernel("Filter");
            worldMark = shader.FindKernel("WorldMark");
            worldCompact = shader.FindKernel("WorldCompact");
            worldPrepare = shader.FindKernel("WorldPrepare");
            worldTrace = shader.FindKernel("WorldTrace");
            solidAngles ??= ComputeSolidAngles();
        }

        private static Vector3 OctDecode(float u, float v)
        {
            float x = u * 2f - 1f, y = v * 2f - 1f;
            var n = new Vector3(x, y, 1f - Mathf.Abs(x) - Mathf.Abs(y));
            if (n.z < 0f)
                n = new Vector3((1f - Mathf.Abs(y)) * (x >= 0f ? 1f : -1f), (1f - Mathf.Abs(x)) * (y >= 0f ? 1f : -1f), n.z);
            return n.normalized;
        }

        // Solid angle of each 8x8 octahedral cell, integrated numerically (cells are not equal-area).
        private static Vector4[] ComputeSolidAngles()
        {
            const int sub = 32;
            var cells = new double[Texels];
            double total = 0;
            float h = 1f / (8 * sub);
            for (int cell = 0; cell < Texels; cell++)
            for (int sy = 0; sy < sub; sy++)
            for (int sx = 0; sx < sub; sx++)
            {
                float u = (cell % 8 + (sx + 0.5f) / sub) / 8f, v = (cell / 8 + (sy + 0.5f) / sub) / 8f;
                float e = h * 0.25f;
                var du = (OctDecode(u + e, v) - OctDecode(u - e, v)) / (2f * e);
                var dv = (OctDecode(u, v + e) - OctDecode(u, v - e)) / (2f * e);
                double area = Vector3.Cross(du, dv).magnitude * h * h;
                cells[cell] += area;
                total += area;
            }
            var result = new Vector4[Texels / 4];
            double scale = 4.0 * Math.PI / total;
            for (int i = 0; i < Texels; i++)
                result[i / 4][i % 4] = (float)(cells[i] * scale);
            return result;
        }

        private void Allocate(int x, int y, int tileSize)
        {
            Release();
            gridX = x;
            gridY = y;
            tile = tileSize;
            capacity = x * y; // adaptive probes: at most one per uniform probe
            int probes = UniformCount + capacity;
            for (int i = 0; i < 2; i++)
            {
                headers[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, probes * 2, 16);
                radiance[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured, probes * Texels, 16);
            }
            sh = new GraphicsBuffer(GraphicsBuffer.Target.Structured, probes * ShCount, 16);
            adaptiveIndex = new GraphicsBuffer(GraphicsBuffer.Target.Structured, x * 2 * y * 2, 4);
            counter = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4);
            rayComparison = new GraphicsBuffer(GraphicsBuffer.Target.Structured, EmptyComparison.Length, sizeof(uint));
            hasPrevious = false;
        }

        internal struct Inputs
        {
            public GiScene scene;
            public GiVolume volume;
            public RenderTargetIdentifier position, normal, history, historyNormal;
            public bool validateCacheNormal;
            public float bakedDiffuseSky;
            public int width, height, tile, frame, seedOffset, debugCache, worldDebug;
            public float traceDistance, nearDistance, importanceThreshold, temporalWeight;
            public bool useHistory, importanceSampling, spatialFilter, adaptive, worldProbes;
            public int worldResolution, worldLevels;
            public float worldSpacing;
            public Vector3 cameraPosition;
            public Matrix4x4 previousVP, previousView;
            public Vector3 previousCamera;
        }

        internal void Execute(CommandBuffer commands, in Inputs inputs)
        {
            int tileSize = Mathf.Clamp(inputs.tile, 8, 32);
            int x = (inputs.width + tileSize - 1) / tileSize, y = (inputs.height + tileSize - 1) / tileSize;
            if (x != gridX || y != gridY || tileSize != tile || sh == null)
                Allocate(x, y, tileSize);
            int previous = 1 - current;
            bool history = hasPrevious && inputs.useHistory;
            // The trace kernel still binds these buffers when the world branch is disabled.
            // Use a single slot to satisfy the binding without reserving an unused clipmap.
            int resolutionWorld = inputs.worldProbes ? Mathf.Clamp(inputs.worldResolution, 8, 64) : 1;
            int levelsWorld = inputs.worldProbes ? Mathf.Clamp(inputs.worldLevels, 1, WorldMaxLevels) : 1;
            if (worldMeta == null || resolutionWorld != worldResolution || levelsWorld != worldLevelCount)
                AllocateWorld(resolutionWorld, levelsWorld);
            int activeWorldLevels = inputs.worldProbes ? worldLevelCount : 0;
            for (int level = 0; level < worldLevelCount; level++)
            {
                // Probes sit on the lattice cell * spacing; the clipmap is centred on the camera and scrolls by cells.
                float spacing = Mathf.Max(0.05f, inputs.worldSpacing) * (1 << level);
                var cell = Vector3Int.FloorToInt(inputs.cameraPosition / spacing) - Vector3Int.one * (worldResolution / 2);
                worldLevels[level] = new Vector4(cell.x, cell.y, cell.z, spacing);
            }

            var scene = inputs.scene;
            var volume = inputs.volume;
            commands.SetComputeVectorParam(shader, "_GiProbeGrid", new Vector4(gridX, gridY, tile, UniformCount));
            commands.SetComputeVectorParam(shader, "_GiProbeAdaptive", new Vector4(gridX * 2, gridY * 2, capacity, 0));
            commands.SetComputeVectorParam(shader, "_GiScreenSize", new Vector4(inputs.width, inputs.height, 1f / inputs.width, 1f / inputs.height));
            commands.SetComputeVectorArrayParam(shader, "_GiOctSolidAngle", solidAngles);
            commands.SetComputeIntParam(shader, "_GiProbeHistoryValid", history ? 1 : 0);
            commands.SetComputeIntParam(shader, "_GiImportanceSampling", inputs.importanceSampling ? 1 : 0);
            commands.SetComputeIntParam(shader, "_GiProbeFilter", inputs.spatialFilter ? 1 : 0);
            commands.SetComputeIntParam(shader, "_GiAdaptiveProbes", inputs.adaptive ? 1 : 0);
            commands.SetComputeFloatParam(shader, "_GiImportanceThreshold", inputs.importanceThreshold);
            commands.SetComputeFloatParam(shader, "_GiProbeTemporalWeight", inputs.temporalWeight);
            // Trace chain constants (GiTrace/GiVolume/GiHybrid.hlsl); compute shaders get no globals here.
            commands.SetComputeVectorArrayParam(shader, "_GiVolumeLevels", volume.Levels);
            commands.SetComputeVectorArrayParam(shader, "_GiVolumeOrigins", volume.Origins);
            commands.SetComputeIntParam(shader, "_GiVolumeLevelCount", volume.LevelCount);
            commands.SetComputeIntParam(shader, "_GiVolumeResolution", volume.Resolution);
            commands.SetComputeIntParam(shader, "_DynamicGILightCount", scene.ActiveLights);
            commands.SetComputeIntParam(shader, "_DynamicGISurfaceCount", scene.Surfaces.count);
            commands.SetComputeIntParam(shader, "_DynamicGIFrame", inputs.frame);
            commands.SetComputeIntParam(shader, "_GiSeedOffset", inputs.seedOffset);
            commands.SetComputeFloatParam(shader, "_DynamicGIDistance", inputs.traceDistance);
            commands.SetComputeFloatParam(shader, "_DynamicGINearDistance", inputs.nearDistance);
            commands.SetComputeFloatParam(shader, "_DynamicGIVolumeEnabled", 1f);
            commands.SetComputeIntParam(shader, "_DynamicGIDebugCache", inputs.debugCache);
            commands.SetComputeFloatParam(shader, "_DynamicGIUseHistory", inputs.useHistory ? 1f : 0f);
            commands.SetComputeMatrixParam(shader, "_DynamicGIPreviousVP", inputs.previousVP);
            commands.SetComputeMatrixParam(shader, "_DynamicGIPreviousView", inputs.previousView);
            commands.SetComputeVectorParam(shader, "_DynamicGIPreviousCamera", inputs.previousCamera);
            commands.SetComputeVectorParam(shader, "_DynamicGISky", scene.FlatSky);
            commands.SetComputeVectorParam(shader, "_DynamicGISkyDecode", scene.SkyDecode);
            commands.SetComputeFloatParam(shader, "_DynamicGISkyCubeWeight", scene.SkyWeight);
            commands.SetComputeVectorArrayParam(shader, "_GiWorldLevels", worldLevels);
            commands.SetComputeIntParam(shader, "_GiWorldLevelCount", activeWorldLevels);
            commands.SetComputeIntParam(shader, "_GiWorldResolution", worldResolution);
            commands.SetComputeIntParam(shader, "_GiWorldInterleave", 4);
            commands.SetComputeFloatParam(shader, "_GiWorldTemporalWeight", 0.25f);
            commands.SetComputeIntParam(shader, "_GiWorldCapacity", worldCapacity);
            commands.SetComputeIntParam(shader, "_GiWorldDebug", inputs.worldDebug);
            commands.SetComputeFloatParam(shader, "_GiBakedDiffuseSky", inputs.bakedDiffuseSky);
            int windowCount = 0;
            if (inputs.worldDebug == 2 || inputs.worldDebug == 3)
            {
                commands.SetBufferData(rayComparison, EmptyComparison);
                windowCount = Shader.GetGlobalInt("_GiWindowCount");
                if (windowCount > 0)
                {
                    commands.SetComputeVectorArrayParam(shader, "_GiWindowMin", Shader.GetGlobalVectorArray("_GiWindowMin"));
                    commands.SetComputeVectorArrayParam(shader, "_GiWindowMax", Shader.GetGlobalVectorArray("_GiWindowMax"));
                }
            }
            commands.SetComputeIntParam(shader, "_GiWindowCount", windowCount);

            commands.SetComputeTextureParam(shader, placeUniform, "_GiScreenPosition", inputs.position);
            commands.SetComputeTextureParam(shader, placeUniform, "_GiScreenNormal", inputs.normal);
            commands.SetComputeBufferParam(shader, placeUniform, "_GiProbeHeadersWrite", headers[current]);
            commands.DispatchCompute(shader, placeUniform, (gridX + 7) / 8, (gridY + 7) / 8, 1);

            commands.SetBufferData(counter, Zero);
            commands.SetComputeTextureParam(shader, placeAdaptive, "_GiScreenPosition", inputs.position);
            commands.SetComputeTextureParam(shader, placeAdaptive, "_GiScreenNormal", inputs.normal);
            commands.SetComputeBufferParam(shader, placeAdaptive, "_GiProbeHeadersWrite", headers[current]);
            commands.SetComputeBufferParam(shader, placeAdaptive, "_GiAdaptiveIndexWrite", adaptiveIndex);
            commands.SetComputeBufferParam(shader, placeAdaptive, "_GiAdaptiveCounter", counter);
            commands.DispatchCompute(shader, placeAdaptive, (gridX * 2 + 7) / 8, (gridY * 2 + 7) / 8, 1);

            int groups = UniformCount + capacity;
            if (activeWorldLevels > 0)
            {
                commands.SetComputeBufferParam(shader, worldMark, "_GiProbeHeadersWrite", headers[current]);
                commands.SetComputeBufferParam(shader, worldMark, "_GiAdaptiveCounter", counter);
                commands.SetComputeBufferParam(shader, worldMark, "_GiWorldMark", worldMarks);
                commands.DispatchCompute(shader, worldMark, (groups + 63) / 64, 1, 1);

                commands.SetBufferCounterValue(worldList, 0);
                commands.SetComputeBufferParam(shader, worldCompact, "_GiWorldMark", worldMarks);
                commands.SetComputeBufferParam(shader, worldCompact, "_GiWorldMeta", worldMeta);
                commands.SetComputeBufferParam(shader, worldCompact, "_GiWorldAppend", worldList);
                commands.DispatchCompute(shader, worldCompact, (worldCapacity + 63) / 64, 1, 1);
                commands.CopyCounterValue(worldList, worldArgs, 12);
                commands.SetComputeBufferParam(shader, worldPrepare, "_GiWorldArgs", worldArgs);
                commands.DispatchCompute(shader, worldPrepare, 1, 1, 1);

                GiVolume.BindScene(commands, shader, scene, worldTrace);
                volume.BindRead(commands, shader, worldTrace);
                commands.SetComputeBufferParam(shader, worldTrace, "_GiWorldList", worldList);
                commands.SetComputeBufferParam(shader, worldTrace, "_GiWorldMeta", worldMeta);
                commands.SetComputeBufferParam(shader, worldTrace, "_GiWorldRadiance", worldRadiance);
                commands.DispatchCompute(shader, worldTrace, worldArgs, 0);
            }
            GiVolume.BindScene(commands, shader, scene, trace);
            volume.BindRead(commands, shader, trace);
            commands.SetComputeTextureParam(shader, trace, "_DynamicGIHistory", inputs.history);
            commands.SetComputeIntParam(shader, "_GiValidateCacheNormal", inputs.validateCacheNormal ? 1 : 0);
            commands.SetComputeTextureParam(shader, trace, "_GiPreviousNormal", inputs.historyNormal);
            commands.SetComputeTextureParam(shader, trace, "_GiScreenPosition", inputs.position);
            commands.SetComputeTextureParam(shader, trace, "_GiScreenNormal", inputs.normal);
            commands.SetComputeBufferParam(shader, trace, "_GiProbeHeadersWrite", headers[current]);
            commands.SetComputeBufferParam(shader, trace, "_GiProbeHeadersPrevious", headers[previous]);
            commands.SetComputeBufferParam(shader, trace, "_GiProbeRadiancePrevious", radiance[previous]);
            commands.SetComputeBufferParam(shader, trace, "_GiProbeRadianceWrite", radiance[current]);
            commands.SetComputeBufferParam(shader, trace, "_GiAdaptiveCounter", counter);
            commands.SetComputeBufferParam(shader, trace, "_GiWorldMeta", worldMeta);
            commands.SetComputeBufferParam(shader, trace, "_GiWorldRadiance", worldRadiance);
            commands.SetComputeBufferParam(shader, trace, "_GiRayComparison", rayComparison);
            commands.DispatchCompute(shader, trace, groups, 1, 1);

            commands.SetComputeBufferParam(shader, filter, "_GiProbeHeadersWrite", headers[current]);
            commands.SetComputeBufferParam(shader, filter, "_GiProbeRadiance", radiance[current]);
            commands.SetComputeBufferParam(shader, filter, "_GiProbeSHWrite", sh);
            commands.SetComputeBufferParam(shader, filter, "_GiAdaptiveCounter", counter);
            commands.DispatchCompute(shader, filter, groups, 1, 1);

            // Gather-side bindings (fragment shaders do see globals).
            commands.SetGlobalBuffer("_GiProbeHeaders", headers[current]);
            commands.SetGlobalBuffer("_GiProbeSH", sh);
            commands.SetGlobalBuffer("_GiAdaptiveIndex", adaptiveIndex);
            commands.SetGlobalVector("_GiProbeGrid", new Vector4(gridX, gridY, tile, UniformCount));
            commands.SetGlobalVector("_GiProbeAdaptive", new Vector4(gridX * 2, gridY * 2, capacity, 0));
            current = previous;
            hasPrevious = true;
            Last = this;
        }

        private void AllocateWorld(int resolution, int levels)
        {
            ReleaseWorld();
            worldResolution = resolution;
            worldLevelCount = levels;
            worldCapacity = resolution * resolution * resolution * levels;
            worldMarks = new GraphicsBuffer(GraphicsBuffer.Target.Structured, worldCapacity, 4);
            worldMarks.SetData(new uint[worldCapacity]);
            worldMeta = new GraphicsBuffer(GraphicsBuffer.Target.Structured, worldCapacity, 16);
            worldMeta.SetData(new int[worldCapacity * 4]);
            worldRadiance = new GraphicsBuffer(GraphicsBuffer.Target.Structured, worldCapacity * Texels, 8);
            worldList = new GraphicsBuffer(GraphicsBuffer.Target.Append, worldCapacity, 4);
            worldArgs = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments, 4, 4);
        }

        private void ReleaseWorld()
        {
            worldMarks?.Dispose();
            worldMeta?.Dispose();
            worldRadiance?.Dispose();
            worldList?.Dispose();
            worldArgs?.Dispose();
            worldMarks = worldMeta = worldRadiance = worldList = worldArgs = null;
            worldResolution = worldLevelCount = worldCapacity = 0;
        }

        // World probes traced last frame (diagnostics; synchronous readback).
        internal int ReadWorldTraceCount()
        {
            if (worldArgs == null)
                return 0;
            var data = new uint[4];
            worldArgs.GetData(data);
            return (int)data[3];
        }

        // Adaptive probes placed last frame (diagnostics; synchronous readback).
        internal int ReadAdaptiveCount()
        {
            if (counter == null)
                return 0;
            var data = new uint[1];
            counter.GetData(data);
            return (int)Mathf.Min(data[0], capacity);
        }

        internal uint[] ReadRayComparison()
        {
            var values = new uint[EmptyComparison.Length];
            rayComparison.GetData(values);
            return values;
        }

        private void Release()
        {
            for (int i = 0; i < 2; i++)
            {
                headers[i]?.Dispose();
                radiance[i]?.Dispose();
                headers[i] = radiance[i] = null;
            }
            sh?.Dispose();
            adaptiveIndex?.Dispose();
            counter?.Dispose();
            rayComparison?.Dispose();
            sh = adaptiveIndex = counter = rayComparison = null;
            gridX = gridY = 0;
        }

        public void Dispose()
        {
            Release();
            ReleaseWorld();
            if (Last == this)
                Last = null;
        }
    }
}

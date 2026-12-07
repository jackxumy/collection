using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Collection.Lighting
{
    // Global distance field + radiance clipmap around the camera (Lumen "global SDF" + voxel cone tracing).
    // Rebuilt (voxelize, jump flood) when the scene BVH changes or a level scrolls; relit every frame.
    internal sealed class GiVolume : IDisposable
    {
        private const int MaximumLevels = 4;
        private const int MaximumDirtyBounds = 32;
        private readonly Vector4[] levels = new Vector4[MaximumLevels];
        private readonly Vector4[] previousLevels = new Vector4[MaximumLevels];
        private readonly Vector4[] origins = new Vector4[MaximumLevels];
        private readonly Vector4[] previousOrigins = new Vector4[MaximumLevels];
        private readonly Vector4[] retainedMin = new Vector4[MaximumLevels];
        private readonly Vector4[] retainedMax = new Vector4[MaximumLevels];
        private readonly Vector4[] changedMin = new Vector4[MaximumDirtyBounds], changedMax = new Vector4[MaximumDirtyBounds];
        private readonly Vector3Int[] snapped = new Vector3Int[MaximumLevels];
        private RenderTexture albedo, normal, seedA, seedB, sdf;
        private readonly RenderTexture[] front = new RenderTexture[2], back = new RenderTexture[2];
        private int resolution, levelCount, sceneRevision = -1, current, injectPhase;
        private GiScene sceneOwner;
        private float baseExtent;
        private bool hasPrevious;
        private float previousBakedDiffuseSky;
        private readonly int clear, clearRadiance, voxelize, floodInit, floodStep, buildDistance, buildSurfaces, reuseSurfaces, prepareInject, inject;
        private readonly GraphicsBuffer[] surfaceLists = new GraphicsBuffer[2], injectionArgs = new GraphicsBuffer[2];
        private int surfaceIndex;
        private GraphicsBuffer SurfaceList => surfaceLists[surfaceIndex];
        private GraphicsBuffer InjectArgs => injectionArgs[surfaceIndex];
        private const int SurfaceEntryBytes = 64;
        private readonly ComputeShader shader;

        internal int RebuildCount { get; private set; }
        internal int IncrementalRebuildCount { get; private set; }
        // What the gather reads this frame (after Update), for compute passes that bind explicitly.
        internal RenderTexture Sdf => sdf;
        internal RenderTexture Normal => normal;
        internal RenderTexture ReadFront { get; private set; }
        internal RenderTexture ReadBack { get; private set; }
        internal Vector4[] Levels => levels;
        internal Vector4[] Origins => origins;
        internal int LevelCount => levelCount;
        internal int Resolution => resolution;

        // Binds the clipmap for a GiVolume.hlsl reader kernel.
        internal void BindRead(CommandBuffer commands, ComputeShader reader, int kernel)
        {
            commands.SetComputeTextureParam(reader, kernel, "_GiSdf", sdf);
            commands.SetComputeTextureParam(reader, kernel, "_GiNormal", normal);
            commands.SetComputeTextureParam(reader, kernel, "_GiRadianceFront", ReadFront);
            commands.SetComputeTextureParam(reader, kernel, "_GiRadianceBack", ReadBack);
        }
        internal bool Valid => sdf != null;

        internal GiVolume(ComputeShader shader)
        {
            this.shader = shader;
            clear = shader.FindKernel("Clear");
            clearRadiance = shader.FindKernel("ClearRadiance");
            voxelize = shader.FindKernel("Voxelize");
            floodInit = shader.FindKernel("JumpFloodInit");
            floodStep = shader.FindKernel("JumpFloodStep");
            buildDistance = shader.FindKernel("BuildDistance");
            inject = shader.FindKernel("Inject");
            buildSurfaces = shader.FindKernel("BuildSurfaces");
            reuseSurfaces = shader.FindKernel("ReuseSurfaces");
            prepareInject = shader.FindKernel("PrepareInject");
        }

        private static RenderTexture Volume(string name, int size, int depth, GraphicsFormat format, bool mipmaps = false, int mipCount = 1)
        {
            var descriptor = new RenderTextureDescriptor(size, size, format, 0, mipmaps ? mipCount : 1)
            {
                dimension = TextureDimension.Tex3D,
                volumeDepth = depth,
                enableRandomWrite = true,
                useMipMap = mipmaps,
                autoGenerateMips = false,
                msaaSamples = 1
            };
            var texture = new RenderTexture(descriptor)
            {
                name = name,
                filterMode = format == GraphicsFormat.R32_UInt ? FilterMode.Point : FilterMode.Trilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            return texture;
        }

        private void Allocate(int size, int count)
        {
            Release();
            resolution = size;
            levelCount = count;
            int depth = size * count;
            albedo = Volume("GI voxel albedo", size, depth, GraphicsFormat.R32_UInt);
            normal = Volume("GI voxel normal", size, depth, GraphicsFormat.R32_UInt);
            seedA = Volume("GI flood A", size, depth, GraphicsFormat.R32_UInt);
            seedB = Volume("GI flood B", size, depth, GraphicsFormat.R32_UInt);
            sdf = Volume("GI global distance field", size, depth, GraphicsFormat.R16_SFloat);
            for (int i = 0; i < 2; i++)
            {
                front[i] = Volume("GI radiance front " + i, size, depth, GraphicsFormat.R16G16B16A16_SFloat);
                back[i] = Volume("GI radiance back " + i, size, depth, GraphicsFormat.R16G16B16A16_SFloat);
            }
            // Surface voxels are a small fraction of the volume; entries beyond the capacity are dropped.
            int capacity = Mathf.Min(size * size * size * count / 4, 1 << 21);
            for (int i = 0; i < 2; i++)
            {
                surfaceLists[i] = new GraphicsBuffer(GraphicsBuffer.Target.Append, capacity, SurfaceEntryBytes);
                injectionArgs[i] = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.IndirectArguments, 4, 4);
            }
            surfaceIndex = 0;
            sceneRevision = -1;
            sceneOwner = null;
            hasPrevious = false;
        }

        private static int Groups(int size, int threads) => (size + threads - 1) / threads;

        private void Dispatch3D(CommandBuffer commands, int kernel, int size)
        {
            commands.DispatchCompute(shader, kernel, Groups(size, 4), Groups(size, 4), Groups(size * levelCount, 4));
        }

        // Places the levels around the camera; returns true when any level scrolled.
        private bool Place(Vector3 camera)
        {
            bool moved = false;
            for (int level = 0; level < levelCount; level++)
            {
                // Each level doubles the extent: voxel size grows 2x per level (12.5, 25, 50 cm by default).
                float extent = baseExtent * Mathf.Pow(2f, level);
                float voxel = extent / resolution;
                // Scroll in steps of 1/8 of the level, so a level is revoxelized rarely.
                float step = voxel * (resolution / 8);
                var cell = Vector3Int.FloorToInt(camera / step);
                if (cell != snapped[level])
                    moved = true;
                snapped[level] = cell;
                Vector3 center = (Vector3)cell * step + Vector3.one * (0.5f * step);
                Vector3 min = center - Vector3.one * (0.5f * extent);
                levels[level] = new Vector4(min.x, min.y, min.z, voxel);
                var origin = Vector3Int.RoundToInt(min / voxel);
                origins[level] = new Vector4(Wrap(origin.x), Wrap(origin.y), Wrap(origin.z), 0f);
            }
            return moved;
        }

        private int Wrap(int cell)
        {
            int offset = cell % resolution;
            return offset < 0 ? offset + resolution : offset;
        }

        private int CollectDirtyBounds(GiScene scene)
        {
            int count = 0;
            foreach (var moved in scene.MovedMeshes)
            {
                if (!GiScene.IsVolumeGeometry(moved.PreviousBounds) && !GiScene.IsVolumeGeometry(moved.CurrentBounds))
                    continue;
                if (count + 2 > MaximumDirtyBounds)
                    return -1;
                changedMin[count] = moved.PreviousBounds.min;
                changedMax[count++] = moved.PreviousBounds.max;
                changedMin[count] = moved.CurrentBounds.min;
                changedMax[count++] = moved.CurrentBounds.max;
            }
            return count;
        }

        private bool UpdateRetainedBounds()
        {
            for (int level = 0; level < levelCount; level++)
            {
                var delta = Vector3Int.RoundToInt(((Vector3)levels[level] - (Vector3)previousLevels[level]) / levels[level].w);
                if (Mathf.Abs(delta.x) >= resolution || Mathf.Abs(delta.y) >= resolution || Mathf.Abs(delta.z) >= resolution)
                    return false;
                retainedMin[level] = new Vector4(Mathf.Max(0, -delta.x), Mathf.Max(0, -delta.y), Mathf.Max(0, -delta.z), 0);
                retainedMax[level] = new Vector4(Mathf.Min(resolution, resolution - delta.x),
                    Mathf.Min(resolution, resolution - delta.y), Mathf.Min(resolution, resolution - delta.z), 0);
            }
            return true;
        }

        private void BindScene(CommandBuffer commands, GiScene scene, int kernel) => BindScene(commands, shader, scene, kernel);

        internal static void BindScene(CommandBuffer commands, ComputeShader shader, GiScene scene, int kernel)
        {
            commands.SetComputeBufferParam(shader, kernel, "_DynamicGITriangles", scene.Triangles);
            commands.SetComputeBufferParam(shader, kernel, "_DynamicGINodes", scene.Nodes);
            commands.SetComputeBufferParam(shader, kernel, "_DynamicGIInstances", scene.Instances);
            commands.SetComputeBufferParam(shader, kernel, "_DynamicGITlas", scene.Tlas);
            commands.SetComputeBufferParam(shader, kernel, "_DynamicGIInstanceMaterials", scene.InstanceMaterials);
            commands.SetComputeBufferParam(shader, kernel, "_DynamicGISurfaces", scene.Surfaces);
            commands.SetComputeBufferParam(shader, kernel, "_DynamicGILights", scene.Lights);
            commands.SetComputeTextureParam(shader, kernel, "_DynamicGIAlbedo", scene.Albedo);
            commands.SetComputeTextureParam(shader, kernel, "_DynamicGISkyCube",
                scene.SkyCube ? scene.SkyCube : (Texture)ReflectionProbe.defaultTexture);
        }

        internal void Update(CommandBuffer commands, GiScene scene, Camera camera, int size, int count, float extent,
            int frame, int seedOffset, float traceDistance, bool skipInjection, bool useEmitterCards, float bakedDiffuseSky)
        {
            size = Mathf.Clamp(size, 32, 256);
            count = Mathf.Clamp(count, 1, MaximumLevels);
            if (size != resolution || count != levelCount || albedo == null || !Mathf.Approximately(previousBakedDiffuseSky, bakedDiffuseSky))
                Allocate(size, count);
            previousBakedDiffuseSky = bakedDiffuseSky;
            bool ownerChanged = sceneOwner != scene;
            if (ownerChanged)
            {
                sceneOwner = scene;
                hasPrevious = false;
                injectPhase = 0;
            }
            bool extentChanged = !Mathf.Approximately(extent, baseExtent);
            baseExtent = extent;
            bool scrolled = (!hasPrevious || extentChanged || Shader.GetGlobalInt("_GiDebugFreezePlacement") == 0) &&
                Place(camera.transform.position);

            commands.SetComputeVectorArrayParam(shader, "_GiVolumeLevels", levels);
            commands.SetComputeVectorArrayParam(shader, "_GiVolumeOrigins", origins);
            commands.SetComputeIntParam(shader, "_GiVolumeLevelCount", levelCount);
            commands.SetComputeIntParam(shader, "_GiVolumeResolution", resolution);
            commands.SetComputeIntParam(shader, "_DynamicGILightCount", scene.ActiveLights);
            commands.SetComputeIntParam(shader, "_DynamicGISurfaceCount", scene.Surfaces.count);
            commands.SetComputeIntParam(shader, "_DynamicGIFrame", frame);
            commands.SetComputeIntParam(shader, "_GiSeedOffset", seedOffset);
            commands.SetComputeFloatParam(shader, "_DynamicGIDistance", traceDistance);
            commands.SetComputeVectorParam(shader, "_DynamicGISky", scene.FlatSky);
            commands.SetComputeVectorParam(shader, "_DynamicGISkyDecode", scene.SkyDecode);
            commands.SetComputeFloatParam(shader, "_DynamicGISkyCubeWeight", scene.SkyWeight);
            commands.SetComputeFloatParam(shader, "_GiBakedDiffuseSky", bakedDiffuseSky);

            bool structureChanged = ownerChanged || scene.Revision != sceneRevision;
            int dirtyBounds = structureChanged ? 0 : CollectDirtyBounds(scene);
            bool rebuilt = structureChanged || dirtyBounds != 0 || scrolled || extentChanged;
            bool incremental = rebuilt && hasPrevious && !structureChanged && !extentChanged && dirtyBounds >= 0 &&
                UpdateRetainedBounds();
            int previous = 1 - current;
            if (rebuilt)
            {
                sceneRevision = scene.Revision;
                commands.SetComputeIntParam(shader, "_GiIncremental", incremental ? 1 : 0);
                commands.SetComputeIntParam(shader, "_GiChangedBoundsCount", incremental ? dirtyBounds : 0);
                commands.SetComputeVectorArrayParam(shader, "_GiChangedBoundsMin", changedMin);
                commands.SetComputeVectorArrayParam(shader, "_GiChangedBoundsMax", changedMax);
                commands.SetComputeVectorArrayParam(shader, "_GiRetainedMin", retainedMin);
                commands.SetComputeVectorArrayParam(shader, "_GiRetainedMax", retainedMax);
                Rebuild(commands, scene, incremental);
            }

            int output = previous;
            if (!skipInjection || !hasPrevious || rebuilt)
            {
                // Relight: write the current face pair while tracing through the previous placement.
                BindScene(commands, scene, inject);
                commands.SetComputeIntParam(shader, "_GiEmitterCount", useEmitterCards ? scene.EmitterCount : 0);
                commands.SetComputeBufferParam(shader, inject, "_GiEmitters", scene.Emitters);
                commands.SetComputeTextureParam(shader, inject, "_GiNormalWrite", normal);
                commands.SetComputeTextureParam(shader, inject, "_GiSdf", sdf);
                commands.SetComputeBufferParam(shader, inject, "_GiSurfaceList", SurfaceList);
                commands.SetComputeBufferParam(shader, inject, "_GiInjectCount", InjectArgs);
                commands.SetComputeTextureParam(shader, inject, "_GiFrontWrite", front[current]);
                commands.SetComputeTextureParam(shader, inject, "_GiBackWrite", back[current]);
                commands.SetComputeTextureParam(shader, inject, "_GiRadianceFront", front[previous]);
                commands.SetComputeTextureParam(shader, inject, "_GiRadianceBack", back[previous]);
                commands.SetComputeIntParam(shader, "_GiHasPrevious", hasPrevious ? 1 : 0);
                commands.SetComputeIntParam(shader, "_GiRemapPreviousRadiance", hasPrevious && (scrolled || extentChanged) ? 1 : 0);
                commands.SetComputeVectorArrayParam(shader, "_GiPreviousLevels", previousLevels);
                commands.SetComputeVectorArrayParam(shader, "_GiPreviousOrigins", previousOrigins);
                commands.SetComputeIntParam(shader, "_GiInjectInterleave", rebuilt && !incremental ? 1 : 2);
                commands.SetComputeIntParam(shader, "_GiInjectPhase", injectPhase);
                injectPhase = (injectPhase + 1) % 2;
                commands.DispatchCompute(shader, inject, InjectArgs, 0);

                // Both histories must have empty non-surfaces in their new placement. Retire the old pair only
                // after all bounce and per-voxel history reads have completed.
                if (rebuilt)
                {
                    commands.SetComputeTextureParam(shader, clearRadiance, "_GiClearFront", front[previous]);
                    commands.SetComputeTextureParam(shader, clearRadiance, "_GiClearBack", back[previous]);
                    Dispatch3D(commands, clearRadiance, resolution);
                }
                Array.Copy(levels, previousLevels, MaximumLevels);
                Array.Copy(origins, previousOrigins, MaximumLevels);
                output = current;
                current = previous;
                hasPrevious = true;
            }

            // Gather-side bindings.
            commands.SetGlobalTexture("_GiSdf", sdf);
            commands.SetGlobalTexture("_GiRadianceFront", front[output]);
            commands.SetGlobalTexture("_GiRadianceBack", back[output]);
            commands.SetGlobalTexture("_GiNormal", normal);
            commands.SetGlobalVectorArray("_GiVolumeLevels", levels);
            commands.SetGlobalVectorArray("_GiVolumeOrigins", origins);
            commands.SetGlobalInt("_GiVolumeLevelCount", levelCount);
            commands.SetGlobalInt("_GiVolumeResolution", resolution);
            ReadFront = front[output];
            ReadBack = back[output];
        }

        private void Rebuild(CommandBuffer commands, GiScene scene, bool incremental)
        {
            RebuildCount++;
            if (incremental)
                IncrementalRebuildCount++;
            commands.SetComputeTextureParam(shader, clear, "_GiAlbedoWrite", albedo);
            commands.SetComputeTextureParam(shader, clear, "_GiNormalWrite", normal);
            commands.SetComputeTextureParam(shader, clear, "_GiClearFront", front[current]);
            commands.SetComputeTextureParam(shader, clear, "_GiClearBack", back[current]);
            Dispatch3D(commands, clear, resolution);

            BindScene(commands, scene, voxelize);
            commands.SetComputeTextureParam(shader, voxelize, "_GiAlbedoWrite", albedo);
            commands.SetComputeTextureParam(shader, voxelize, "_GiNormalWrite", normal);
            commands.SetComputeIntParam(shader, "_GiTriangleCount", scene.TriangleCount);
            commands.SetComputeIntParam(shader, "_GiInstanceCount", scene.InstanceCount);
            commands.SetComputeBufferParam(shader, voxelize, "_GiInstanceTriangleOffsets", scene.InstanceTriangleOffsets);
            commands.DispatchCompute(shader, voxelize, Groups(scene.TriangleCount, 64), 1, 1);

            commands.SetComputeTextureParam(shader, floodInit, "_GiAlbedoWrite", albedo);
            commands.SetComputeTextureParam(shader, floodInit, "_GiSeedWrite", seedA);
            Dispatch3D(commands, floodInit, resolution);
            RenderTexture read = seedA, write = seedB;
            // JFA+1: the extra unit step fixes most of the propagation errors.
            for (int step = incremental ? resolution / 4 : resolution / 2; ; step /= 2)
            {
                int jump = Mathf.Max(1, step);
                commands.SetComputeIntParam(shader, "_GiJumpStep", jump);
                commands.SetComputeTextureParam(shader, floodStep, "_GiSeedRead", read);
                commands.SetComputeTextureParam(shader, floodStep, "_GiSeedWrite", write);
                Dispatch3D(commands, floodStep, resolution);
                (read, write) = (write, read);
                if (step == 0)
                    break;
            }
            commands.SetComputeTextureParam(shader, buildDistance, "_GiSeedRead", read);
            commands.SetComputeTextureParam(shader, buildDistance, "_GiSdfWrite", sdf);
            Dispatch3D(commands, buildDistance, resolution);

            // Surface cache entries: true surface point, normal and material on each side of every surface voxel.
            int previousSurfaces = surfaceIndex;
            surfaceIndex = 1 - surfaceIndex;
            commands.SetBufferCounterValue(SurfaceList, 0);
            if (incremental)
            {
                commands.SetComputeBufferParam(shader, reuseSurfaces, "_GiReuseSurfaceList", surfaceLists[previousSurfaces]);
                commands.SetComputeBufferParam(shader, reuseSurfaces, "_GiReuseCount", injectionArgs[previousSurfaces]);
                commands.SetComputeBufferParam(shader, reuseSurfaces, "_GiSurfaceAppend", SurfaceList);
                commands.DispatchCompute(shader, reuseSurfaces, injectionArgs[previousSurfaces], 0);
            }
            BindScene(commands, scene, buildSurfaces);
            commands.SetComputeTextureParam(shader, buildSurfaces, "_GiAlbedoWrite", albedo);
            commands.SetComputeTextureParam(shader, buildSurfaces, "_GiNormalWrite", normal);
            commands.SetComputeBufferParam(shader, buildSurfaces, "_GiSurfaceAppend", SurfaceList);
            Dispatch3D(commands, buildSurfaces, resolution);
            commands.CopyCounterValue(SurfaceList, InjectArgs, 12);
            commands.SetComputeIntParam(shader, "_GiSurfaceCapacity", SurfaceList.count);
            commands.SetComputeBufferParam(shader, prepareInject, "_GiInjectArgs", InjectArgs);
            commands.DispatchCompute(shader, prepareInject, 1, 1, 1);
        }

        private void Release()
        {
            foreach (var texture in new[] { albedo, normal, seedA, seedB, sdf, front[0], front[1], back[0], back[1] })
                if (texture)
                    CoreUtils.Destroy(texture);
            albedo = normal = seedA = seedB = sdf = null;
            for (int i = 0; i < 2; i++)
            {
                surfaceLists[i]?.Dispose();
                injectionArgs[i]?.Dispose();
                surfaceLists[i] = injectionArgs[i] = null;
            }
            front[0] = front[1] = back[0] = back[1] = null;
        }

        public void Dispose()
        {
            Release();
            resolution = levelCount = 0;
        }
    }
}

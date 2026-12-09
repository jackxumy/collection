using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.WorldGI
{
    /// <summary>
    /// Interface implemented by chunked voxel worlds to feed block albedo, HDR emission,
    /// and exposed 6-face masks directly into WorldGI's toroidal 3D radiance clipmap.
    /// </summary>
    public interface IWorldGiVoxelProvider
    {
        /// <summary>
        /// Samples a world-space clipmap cell centered at (wx, wy, wz) with step size voxelSize.
        /// Returns true if the cell is solid/opaque or emissive and should be written to the clipmap.
        /// </summary>
        bool TrySampleClipmapVoxel(float wx, float wy, float wz, float voxelSize, out Color32 linearAlbedo, out Vector3 hdrEmissive, out uint faceMask);
    }

    public interface IWorldGiVoxelColumnProvider : IWorldGiVoxelProvider
    {
        void PrepareClipmapColumn(float wx, float wz, float voxelSize);
        bool TrySampleClipmapColumnVoxel(float wy, out Color32 linearAlbedo, out Vector3 hdrEmissive, out uint faceMask);
    }

    /// <summary>
    /// Marker component placed on chunk MeshRenderer GameObjects that are already injected
    /// via IWorldGiVoxelProvider, so MeshVoxelSource skips redundant 3-axis rasterization
    /// while still rasterizing complex non-voxel Unity Mesh props in the same scene.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class WorldGiChunkMeshTag : MonoBehaviour { }

    /// <summary>
    /// Extension hook for block/chunk worlds that want to report edited world regions
    /// or register a direct-to-clipmap voxel provider alongside MeshVoxelSource.
    /// </summary>
    public static class WorldGiEditNotifier
    {
        private static readonly List<Bounds> PendingEdits = new List<Bounds>(32);
        private static IWorldGiVoxelProvider activeProvider;
        private static bool renderersDirty;
        private static bool fullClipmapInvalidated;

        public static IWorldGiVoxelProvider ActiveChunkProvider => activeProvider;

        public static void RegisterChunkProvider(IWorldGiVoxelProvider provider)
        {
            if (activeProvider == provider)
                return;
            activeProvider = provider;
            fullClipmapInvalidated = true;
            renderersDirty = true;
        }

        public static void UnregisterChunkProvider(IWorldGiVoxelProvider provider)
        {
            if (activeProvider != provider)
                return;
            activeProvider = null;
            fullClipmapInvalidated = true;
            renderersDirty = true;
        }

        /// <summary>
        /// Call whenever blocks/chunks or procedural meshes are edited in world space.
        /// WorldGI will incrementally re-voxelize only the affected AABB on the next frame.
        /// </summary>
        public static void NotifyWorldEdited(Bounds worldBounds)
        {
            PendingEdits.Add(worldBounds);
        }

        /// <summary>
        /// Call when new non-chunk MeshRenderers are spawned or removed dynamically.
        /// </summary>
        public static void NotifyRenderersChanged()
        {
            renderersDirty = true;
        }

        /// <summary>
        /// Forces a clean full clipmap rebuild on the next rendered frame (e.g. after world regeneration).
        /// </summary>
        public static void InvalidateClipmap()
        {
            fullClipmapInvalidated = true;
        }

        internal static int LightingRevision { get; private set; }

        public static void InvalidateLightingHistory()
        {
            LightingRevision++;
        }

        internal static bool ConsumeRenderersDirty()
        {
            if (!renderersDirty)
                return false;
            renderersDirty = false;
            return true;
        }

        internal static bool ConsumeFullInvalidation()
        {
            if (!fullClipmapInvalidated)
                return false;
            fullClipmapInvalidated = false;
            return true;
        }

        internal static void DrainPendingEdits(List<Bounds> destination)
        {
            if (PendingEdits.Count == 0)
                return;
            for (int i = 0; i < PendingEdits.Count; i++)
                destination.Add(PendingEdits[i]);
            PendingEdits.Clear();
        }
    }

    /// <summary>
    /// Direct Compute voxelizer for chunked voxel worlds (zero orthographic rasterization overhead,
    /// 100% watertight, exact biome-tinted albedo and HDR emissive blocks).
    /// </summary>
    internal sealed class ChunkVoxelSource : IVoxelGeometrySource, IDisposable
    {
        private struct PackedVoxelCell
        {
            public uint AlbedoOpacity;
            public uint EmissiveHdr;
            public uint NormalMask;
        }

        private const int MaxCellsPerRegion = WorldGiVoxelClipmap.ResXZ * WorldGiVoxelClipmap.ResY * WorldGiVoxelClipmap.ResXZ; // 1,048,576 (128x64x128)
        // Extra headroom beyond a full grid rebuild so multiple slabs/dirty edits in one CommandBuffer never overwrite each other.
        private const int UploadBufferCapacity = MaxCellsPerRegion + 131072; // ~14 MB

        private static readonly int ChunkUploadId = Shader.PropertyToID("_WorldGiChunkUpload");
        private static readonly int VoxelAlbedoId = Shader.PropertyToID("_WorldGiVoxelAlbedo");
        private static readonly int VoxelEmissiveId = Shader.PropertyToID("_WorldGiVoxelEmissive");
        private static readonly int VoxelNormalMaskId = Shader.PropertyToID("_WorldGiVoxelNormalMask");
        private static readonly int RegionMinId = Shader.PropertyToID("_WorldGiChunkRegionMin");
        private static readonly int RegionSizeId = Shader.PropertyToID("_WorldGiChunkRegionSize");
        private static readonly int OriginId = Shader.PropertyToID("_WorldGiChunkOrigin");

        private readonly ComputeShader chunkCompute;
        private readonly int injectKernel;
        private GraphicsBuffer uploadBuffer;
        private PackedVoxelCell[] stagingCpu;
        private int uploadCursor;

        public bool IsValid => chunkCompute != null && injectKernel >= 0;

        public ChunkVoxelSource(ComputeShader compute)
        {
            chunkCompute = compute;
            injectKernel = (compute != null && compute.HasKernel("InjectChunkVoxels"))
                ? compute.FindKernel("InjectChunkVoxels")
                : -1;
        }

        private void EnsureBuffers()
        {
            if (uploadBuffer == null)
                uploadBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, UploadBufferCapacity, sizeof(uint) * 3);
            if (stagingCpu == null)
                stagingCpu = new PackedVoxelCell[MaxCellsPerRegion];
        }

        public void BeginFrame()
        {
            uploadCursor = 0;
        }

        public void CollectDirtyRegions(List<Bounds> outDirtyBounds)
        {
            // Pending edits are drained once by MeshVoxelSource / CompositeVoxelSource.
        }

        public void VoxelizeRegion(
            CommandBuffer cmd,
            int level,
            Vector3 levelMinWS,
            float voxelSize,
            Vector3Int levelOrigin,
            Vector3 dirtyMinWS,
            Vector3 dirtyMaxWS,
            RenderTexture albedoOpacityTex,
            RenderTexture emissiveTex,
            RenderTexture normalMaskTex)
        {
            var provider = WorldGiEditNotifier.ActiveChunkProvider;
            if (!IsValid || provider == null)
                return;

            int minX = Mathf.Clamp(Mathf.FloorToInt((dirtyMinWS.x - levelMinWS.x) / voxelSize), 0, WorldGiVoxelClipmap.ResXZ - 1);
            int minY = Mathf.Clamp(Mathf.FloorToInt((dirtyMinWS.y - levelMinWS.y) / voxelSize), 0, WorldGiVoxelClipmap.ResY - 1);
            int minZ = Mathf.Clamp(Mathf.FloorToInt((dirtyMinWS.z - levelMinWS.z) / voxelSize), 0, WorldGiVoxelClipmap.ResXZ - 1);

            int maxX = Mathf.Clamp(Mathf.CeilToInt((dirtyMaxWS.x - levelMinWS.x) / voxelSize), 0, WorldGiVoxelClipmap.ResXZ);
            int maxY = Mathf.Clamp(Mathf.CeilToInt((dirtyMaxWS.y - levelMinWS.y) / voxelSize), 0, WorldGiVoxelClipmap.ResY);
            int maxZ = Mathf.Clamp(Mathf.CeilToInt((dirtyMaxWS.z - levelMinWS.z) / voxelSize), 0, WorldGiVoxelClipmap.ResXZ);

            int sizeX = maxX - minX;
            int sizeY = maxY - minY;
            int sizeZ = maxZ - minZ;
            int total = sizeX * sizeY * sizeZ;
            if (total <= 0 || total > MaxCellsPerRegion)
                return;

            EnsureBuffers();

            bool anyWritten = false;
            float half = voxelSize * 0.5f;
            float baseX = levelMinWS.x + minX * voxelSize + half;
            float baseY = levelMinWS.y + minY * voxelSize + half;
            float baseZ = levelMinWS.z + minZ * voxelSize + half;

            var columnProvider = provider as IWorldGiVoxelColumnProvider;
            for (int dz = 0; dz < sizeZ; dz++)
            {
                float wz = baseZ + dz * voxelSize;
                for (int dx = 0; dx < sizeX; dx++)
                {
                    float wx = baseX + dx * voxelSize;
                    columnProvider?.PrepareClipmapColumn(wx, wz, voxelSize);

                    for (int dy = 0; dy < sizeY; dy++)
                    {
                        float wy = baseY + dy * voxelSize;
                        int idx = dx + sizeX * (dy + sizeY * dz);
                        Color32 albedo;
                        Vector3 emissive;
                        uint faceMask;
                        bool occupied = columnProvider != null
                            ? columnProvider.TrySampleClipmapColumnVoxel(wy, out albedo, out emissive, out faceMask)
                            : provider.TrySampleClipmapVoxel(wx, wy, wz, voxelSize, out albedo, out emissive, out faceMask);
                        if (occupied)
                        {
                            stagingCpu[idx] = new PackedVoxelCell
                            {
                                AlbedoOpacity = (uint)albedo.r | ((uint)albedo.g << 8) | ((uint)albedo.b << 16) | (255u << 24),
                                EmissiveHdr = PackEmissiveHdr(emissive),
                                NormalMask = faceMask
                            };
                            anyWritten = true;
                        }
                        else
                        {
                            stagingCpu[idx] = default;
                        }
                    }
                }
            }

            if (!anyWritten)
                return;

            if (uploadCursor + total > UploadBufferCapacity)
                BeginFrame();

            int baseOffset = uploadCursor;
            uploadCursor += total;
            uploadBuffer.SetData(stagingCpu, 0, baseOffset, total);

            cmd.SetComputeBufferParam(chunkCompute, injectKernel, ChunkUploadId, uploadBuffer);
            cmd.SetComputeTextureParam(chunkCompute, injectKernel, VoxelAlbedoId, albedoOpacityTex);
            cmd.SetComputeTextureParam(chunkCompute, injectKernel, VoxelEmissiveId, emissiveTex);
            cmd.SetComputeTextureParam(chunkCompute, injectKernel, VoxelNormalMaskId, normalMaskTex);
            cmd.SetComputeVectorParam(chunkCompute, RegionMinId, new Vector4(minX, minY, minZ, level));
            cmd.SetComputeVectorParam(chunkCompute, RegionSizeId, new Vector4(sizeX, sizeY, sizeZ, baseOffset));
            cmd.SetComputeVectorParam(chunkCompute, OriginId, new Vector4(levelOrigin.x, levelOrigin.y, levelOrigin.z, 0f));
            cmd.DispatchCompute(chunkCompute, injectKernel, (sizeX + 3) / 4, (sizeY + 3) / 4, (sizeZ + 3) / 4);
        }

        private static uint PackEmissiveHdr(Vector3 e)
        {
            if (e.x <= 1e-3f && e.y <= 1e-3f && e.z <= 1e-3f)
                return 0u;
            const float inv32 = 1.0f / 32.0f;
            uint r = (uint)Mathf.RoundToInt(Mathf.Clamp01(Mathf.Sqrt(Mathf.Clamp(e.x, 0f, 32f) * inv32)) * 1023f);
            uint g = (uint)Mathf.RoundToInt(Mathf.Clamp01(Mathf.Sqrt(Mathf.Clamp(e.y, 0f, 32f) * inv32)) * 1023f);
            uint b = (uint)Mathf.RoundToInt(Mathf.Clamp01(Mathf.Sqrt(Mathf.Clamp(e.z, 0f, 32f) * inv32)) * 1023f);
            return r | (g << 10) | (b << 20);
        }

        public void Dispose()
        {
            uploadBuffer?.Dispose();
            uploadBuffer = null;
            stagingCpu = null;
        }
    }

    /// <summary>
    /// Combines direct chunk compute injection (when an IWorldGiVoxelProvider is active)
    /// with universal GPU orthographic MeshVoxelSource for arbitrary Unity Mesh props.
    /// </summary>
    internal sealed class CompositeVoxelSource : IVoxelGeometrySource
    {
        private readonly MeshVoxelSource meshSource;
        private readonly ChunkVoxelSource chunkSource;

        public bool IsValid => (meshSource != null && meshSource.IsValid) || (chunkSource != null && chunkSource.IsValid);

        public CompositeVoxelSource(MeshVoxelSource meshSource, ChunkVoxelSource chunkSource)
        {
            this.meshSource = meshSource;
            this.chunkSource = chunkSource;
        }

        public void BeginFrame()
        {
            chunkSource?.BeginFrame();
        }

        public void CollectDirtyRegions(List<Bounds> outDirtyBounds)
        {
            meshSource?.CollectDirtyRegions(outDirtyBounds);
        }

        public void VoxelizeRegion(
            CommandBuffer cmd,
            int level,
            Vector3 levelMinWS,
            float voxelSize,
            Vector3Int levelOrigin,
            Vector3 dirtyMinWS,
            Vector3 dirtyMaxWS,
            RenderTexture albedoOpacityTex,
            RenderTexture emissiveTex,
            RenderTexture normalMaskTex)
        {
            if (chunkSource != null && chunkSource.IsValid && WorldGiEditNotifier.ActiveChunkProvider != null)
            {
                chunkSource.VoxelizeRegion(cmd, level, levelMinWS, voxelSize, levelOrigin, dirtyMinWS, dirtyMaxWS,
                    albedoOpacityTex, emissiveTex, normalMaskTex);
            }

            if (meshSource != null && meshSource.IsValid)
            {
                meshSource.VoxelizeRegion(cmd, level, levelMinWS, voxelSize, levelOrigin, dirtyMinWS, dirtyMaxWS,
                    albedoOpacityTex, emissiveTex, normalMaskTex);
            }
        }
    }
}

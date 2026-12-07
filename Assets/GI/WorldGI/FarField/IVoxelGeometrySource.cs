using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.WorldGI
{
    /// <summary>
    /// Abstraction for injecting world geometry into the toroidal 3D voxel clipmap.
    /// Default implementation (MeshVoxelSource) uses GPU orthographic rasterization for arbitrary Unity Meshes.
    /// Block/Chunk worlds can either reuse MeshVoxelSource or implement a direct Compute injection source.
    /// </summary>
    public interface IVoxelGeometrySource
    {
        /// <summary>
        /// Injects geometry overlapping [dirtyMinWS, dirtyMaxWS] into the specified clipmap cascade level.
        /// </summary>
        void VoxelizeRegion(
            CommandBuffer cmd,
            int level,
            Vector3 levelMinWS,
            float voxelSize,
            Vector3Int levelOrigin,
            Vector3 dirtyMinWS,
            Vector3 dirtyMaxWS,
            RenderTexture albedoOpacityTex,
            RenderTexture emissiveTex,
            RenderTexture normalMaskTex);

        /// <summary>
        /// Collects world-space AABBs of geometry that moved or was edited since last frame.
        /// </summary>
        void CollectDirtyRegions(List<Bounds> outDirtyBounds);
    }
}

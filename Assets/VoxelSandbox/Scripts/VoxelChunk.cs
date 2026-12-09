using System;
using UnityEngine;
using UnityEngine.Rendering;
using Collection.WorldGI;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Renders a 16x128x16 voxel chunk using URP Deferred GBuffer (opaque/cutout), Glass, and Water submeshes,
    /// plus a greedy MeshCollider. Marked with WorldGiChunkMeshTag so WorldGI uses direct ChunkVoxelSource injection.
    /// </summary>
    [RequireComponent(typeof(MeshFilter), typeof(MeshRenderer), typeof(MeshCollider))]
    [RequireComponent(typeof(WorldGiChunkMeshTag))]
    public sealed class VoxelChunk : MonoBehaviour
    {
        public Vector2Int Coordinate { get; private set; }
        public VoxelChunkData Data { get; private set; }
        public int AppliedMeshVersion { get; private set; } = -1;
        public int AppliedCollisionVersion { get; private set; } = -1;
        public bool HasMesh => renderMesh != null && renderMesh.vertexCount > 0;
        public bool HasCollider => meshCollider != null && meshCollider.sharedMesh != null;

        private MeshFilter meshFilter;
        private MeshRenderer meshRenderer;
        private MeshCollider meshCollider;
        private Mesh renderMesh;
        private Mesh collisionMesh;
        private Material[] sharedMats3;
        private Material[] sharedMats2;
        private Material[] sharedMats1;

        public void Initialize(Vector2Int coord, VoxelMaterials materials)
        {
            Coordinate = coord;
            meshFilter = GetComponent<MeshFilter>();
            meshRenderer = GetComponent<MeshRenderer>();
            meshCollider = GetComponent<MeshCollider>();

            meshCollider.cookingOptions = MeshColliderCookingOptions.CookForFasterSimulation |
                                          MeshColliderCookingOptions.EnableMeshCleaning |
                                          MeshColliderCookingOptions.WeldColocatedVertices |
                                          MeshColliderCookingOptions.UseFastMidphase;

            meshRenderer.shadowCastingMode = ShadowCastingMode.On;
            meshRenderer.receiveShadows = true;

            sharedMats1 = new[] { materials.TerrainMaterial };
            sharedMats2 = new[] { materials.TerrainMaterial, materials.WaterMaterial };
            sharedMats3 = new[] { materials.TerrainMaterial, materials.GlassMaterial, materials.WaterMaterial };
        }

        public void SetData(VoxelChunkData data)
        {
            Data = data;
        }

        public Block GetLocal(int x, int y, int z) => Data != null ? Data.GetLocal(x, y, z) : Block.Air;

        public void SetLocal(int x, int y, int z, Block b)
        {
            if (Data == null) return;
            Data.SetLocal(x, y, z, b);
            Data.Version++;
        }

        public void ApplyMeshResult(VoxelMeshResult result, int version)
        {
            if (Data == null || version < AppliedMeshVersion)
                return;

            if (renderMesh == null)
            {
                renderMesh = new Mesh
                {
                    name = $"ChunkMesh_{Coordinate.x}_{Coordinate.y}",
                    indexFormat = IndexFormat.UInt32
                };
            }

            renderMesh.Clear();
            if (result.Vertices.Count == 0)
            {
                meshFilter.sharedMesh = null;
                AppliedMeshVersion = version;
                return;
            }

            renderMesh.SetVertices(result.Vertices);
            renderMesh.SetNormals(result.Normals);
            renderMesh.SetTangents(result.Tangents);
            renderMesh.SetUVs(0, result.Uvs);
            renderMesh.SetUVs(1, result.Data);
            renderMesh.SetColors(result.Colors);

            bool hasGlass = result.GlassIndices.Count > 0;
            bool hasWater = result.WaterIndices.Count > 0;

            if (hasGlass && hasWater)
            {
                renderMesh.subMeshCount = 3;
                renderMesh.SetTriangles(result.SolidIndices, 0, false);
                renderMesh.SetTriangles(result.GlassIndices, 1, false);
                renderMesh.SetTriangles(result.WaterIndices, 2, false);
                meshRenderer.sharedMaterials = sharedMats3;
            }
            else if (hasGlass)
            {
                renderMesh.subMeshCount = 2;
                renderMesh.SetTriangles(result.SolidIndices, 0, false);
                renderMesh.SetTriangles(result.GlassIndices, 1, false);
                meshRenderer.sharedMaterials = new[] { sharedMats3[0], sharedMats3[1] };
            }
            else if (hasWater)
            {
                renderMesh.subMeshCount = 2;
                renderMesh.SetTriangles(result.SolidIndices, 0, false);
                renderMesh.SetTriangles(result.WaterIndices, 1, false);
                meshRenderer.sharedMaterials = sharedMats2;
            }
            else
            {
                renderMesh.subMeshCount = 1;
                renderMesh.SetTriangles(result.SolidIndices, 0, false);
                meshRenderer.sharedMaterials = sharedMats1;
            }

            renderMesh.RecalculateBounds();
            meshFilter.sharedMesh = renderMesh;
            AppliedMeshVersion = version;
        }

        public void ApplyCollisionResult(VoxelCollisionData result, int version)
        {
            if (Data == null || version < AppliedCollisionVersion)
                return;

            meshCollider.sharedMesh = null;
            if (result.Vertices.Count == 0 || result.Triangles.Count == 0)
            {
                AppliedCollisionVersion = version;
                return;
            }

            if (collisionMesh == null)
            {
                collisionMesh = new Mesh
                {
                    name = $"ChunkCol_{Coordinate.x}_{Coordinate.y}",
                    indexFormat = IndexFormat.UInt32
                };
            }

            collisionMesh.Clear();
            collisionMesh.SetVertices(result.Vertices);
            collisionMesh.SetTriangles(result.Triangles, 0);
            collisionMesh.RecalculateBounds();
            meshCollider.sharedMesh = collisionMesh;
            AppliedCollisionVersion = version;
        }

        public void ClearCollider()
        {
            if (meshCollider != null)
                meshCollider.sharedMesh = null;
            AppliedCollisionVersion = -1;
        }

        public void RebuildImmediate(bool withCollider)
        {
            if (Data == null) return;
            int v = Data.Version;
            ApplyMeshResult(VoxelMeshBuilder.Build(Data), v);
            if (withCollider)
                ApplyCollisionResult(VoxelCollisionBuilder.Build(Data), v);
        }

        private void OnDestroy()
        {
            DestroyMesh(renderMesh);
            DestroyMesh(collisionMesh);
            renderMesh = null;
            collisionMesh = null;
        }

        private static void DestroyMesh(Mesh m)
        {
            if (m == null) return;
            if (Application.isPlaying) Destroy(m);
            else DestroyImmediate(m);
        }
    }
}

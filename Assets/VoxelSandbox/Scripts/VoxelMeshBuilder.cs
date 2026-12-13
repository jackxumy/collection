using System.Collections.Generic;
using UnityEngine;

namespace Collection.VoxelSandbox
{
    public sealed class VoxelMeshResult
    {
        public readonly List<Vector3> Vertices = new List<Vector3>(2048);
        public readonly List<Vector3> Normals = new List<Vector3>(2048);
        public readonly List<Vector4> Tangents = new List<Vector4>(2048);
        public readonly List<Vector2> Uvs = new List<Vector2>(2048);
        public readonly List<Color> Colors = new List<Color>(2048);
        public readonly List<Vector4> Data = new List<Vector4>(2048);

        public readonly List<int> SolidIndices = new List<int>(3072);
        public readonly List<int> GlassIndices = new List<int>(256);
        public readonly List<int> WaterIndices = new List<int>(512);
    }

    /// <summary>
    /// Fast, thread-safe culled voxel mesh builder for URP Deferred rendering.
    /// Eliminates WorldEngine's expensive CPU skylight/GI flood-fill since WorldGI computes
    /// real-time near-field SSILVB, far-field multi-bounce clipmap GI, and Hi-Z SSR on the GPU.
    /// </summary>
    public static class VoxelMeshBuilder
    {
        private static readonly int[] QuadIndices = { 0, 1, 2, 0, 2, 3 };
        private static readonly Vector2[] FaceUV =
        {
            new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f)
        };

        private static readonly Vector3[] CrossA =
        {
            new Vector3(0.12f, 0f, 0.12f), new Vector3(0.12f, 1f, 0.12f),
            new Vector3(0.88f, 1f, 0.88f), new Vector3(0.88f, 0f, 0.88f)
        };
        private static readonly Vector3[] CrossB =
        {
            new Vector3(0.88f, 0f, 0.12f), new Vector3(0.88f, 1f, 0.12f),
            new Vector3(0.12f, 1f, 0.88f), new Vector3(0.12f, 0f, 0.88f)
        };
        private static readonly Vector3[] PickleA = ScaleY(CrossA, 0.38f);
        private static readonly Vector3[] PickleB = ScaleY(CrossB, 0.38f);
        private static readonly Vector3[] LilyCorners =
        {
            new Vector3(0f, 0.02f, 1f), new Vector3(1f, 0.02f, 1f),
            new Vector3(1f, 0.02f, 0f), new Vector3(0f, 0.02f, 0f)
        };

        private static readonly Vector3Int[] Directions =
        {
            Vector3Int.right, Vector3Int.left, Vector3Int.up, Vector3Int.down, Vector3Int.forward, Vector3Int.back
        };

        private static readonly Vector3[][] CubeCorners =
        {
            new[] { new Vector3(1, 0, 0), new Vector3(1, 1, 0), new Vector3(1, 1, 1), new Vector3(1, 0, 1) }, // +X
            new[] { new Vector3(0, 0, 1), new Vector3(0, 1, 1), new Vector3(0, 1, 0), new Vector3(0, 0, 0) }, // -X
            new[] { new Vector3(0, 1, 1), new Vector3(1, 1, 1), new Vector3(1, 1, 0), new Vector3(0, 1, 0) }, // +Y
            new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0), new Vector3(1, 0, 1), new Vector3(0, 0, 1) }, // -Y
            new[] { new Vector3(1, 0, 1), new Vector3(1, 1, 1), new Vector3(0, 1, 1), new Vector3(0, 0, 1) }, // +Z
            new[] { new Vector3(0, 0, 0), new Vector3(0, 1, 0), new Vector3(1, 1, 0), new Vector3(1, 0, 0) }  // -Z
        };

        private static readonly Vector3[][] CactusCorners = BuildCactusCorners();

        private static Vector3[] ScaleY(Vector3[] src, float sy)
        {
            var dst = new Vector3[src.Length];
            for (int i = 0; i < src.Length; i++)
                dst[i] = new Vector3(src[i].x, src[i].y * sy, src[i].z);
            return dst;
        }

        private static Vector3[][] BuildCactusCorners()
        {
            var dst = new Vector3[6][];
            for (int f = 0; f < 6; f++)
            {
                dst[f] = new Vector3[4];
                for (int i = 0; i < 4; i++)
                {
                    Vector3 c = CubeCorners[f][i];
                    dst[f][i] = new Vector3(Mathf.Lerp(0.0625f, 0.9375f, c.x), c.y, Mathf.Lerp(0.0625f, 0.9375f, c.z));
                }
            }
            return dst;
        }

        private static int LeafRotation(int wx, int wy, int wz)
        {
            unchecked
            {
                uint h = (uint)(wx * 73856093 ^ wy * 19349663 ^ wz * 83492791);
                h ^= h >> 13;
                h *= 1274126177u;
                return (int)((h ^ (h >> 16)) & 3u);
            }
        }

        public static VoxelMeshResult Build(VoxelChunkData data)
        {
            var res = new VoxelMeshResult();
            int meshTop = data.OccupiedTop;
            int ox = data.Coordinate.x * VoxelChunkData.Size;
            int oz = data.Coordinate.y * VoxelChunkData.Size;

            for (int y = 0; y <= meshTop; y++)
            {
                for (int z = 0; z < VoxelChunkData.Size; z++)
                {
                    for (int x = 0; x < VoxelChunkData.Size; x++)
                    {
                        Block b = data.GetLocal(x, y, z);
                        if (b == Block.Air)
                            continue;

                        int bid = (int)b;
                        BlockShape shape = VoxelBlockCatalog.Shapes[bid];
                        Biome biome = data.Biomes[VoxelChunkData.Column(x, z)];

                        if (shape == BlockShape.Cross)
                        {
                            EmitQuad(res, data, x, y, z, ox, oz, b, biome,
                                b == Block.SeaPickle ? PickleA : CrossA, new Vector3(-0.7071f, 0f, 0.7071f), 0, true);
                            EmitQuad(res, data, x, y, z, ox, oz, b, biome,
                                b == Block.SeaPickle ? PickleB : CrossB, new Vector3(0.7071f, 0f, 0.7071f), 0, true);
                            continue;
                        }

                        if (shape == BlockShape.Lily)
                        {
                            EmitQuad(res, data, x, y, z, ox, oz, b, biome, LilyCorners, Vector3.up, 2, true);
                            continue;
                        }

                        bool isLeaf = VoxelBlockCatalog.IsFoliage[bid] && shape == BlockShape.Cube;
                        Vector3[][] cornerSet = shape == BlockShape.Cactus ? CactusCorners : CubeCorners;

                        for (int f = 0; f < 6; f++)
                        {
                            Vector3Int dir = Directions[f];
                            Block nb = data.GetLocal(x + dir.x, y + dir.y, z + dir.z);
                            int nbid = (int)nb;
                            bool nbLeaf = nb != Block.Air && VoxelBlockCatalog.IsFoliage[nbid] && VoxelBlockCatalog.Shapes[nbid] == BlockShape.Cube;

                            bool leafInterface = isLeaf && nbLeaf;
                            if (leafInterface && (f & 1) != 0)
                                continue;

                            if (b == Block.Water)
                            {
                                if (f != 2) continue;
                                if (nb != Block.Air && !VoxelBlockCatalog.IsPlant[nbid]) continue;
                            }
                            else if (!leafInterface)
                            {
                                if (!VoxelBlockCatalog.IsTransparent[nbid] || nb == b)
                                    continue;
                            }

                            EmitQuad(res, data, x, y, z, ox, oz, b, biome, cornerSet[f], dir, f, isLeaf);
                        }
                    }
                }
            }

            return res;
        }

        private static void EmitQuad(
            VoxelMeshResult res,
            VoxelChunkData data,
            int x, int y, int z,
            int ox, int oz,
            Block block,
            Biome biome,
            Vector3[] corners,
            Vector3 normal,
            int face,
            bool doubleSided)
        {
            int start = res.Vertices.Count;
            int bid = (int)block;
            int tile = VoxelBlockCatalog.FaceTile[bid, face];
            BlockShape shape = VoxelBlockCatalog.Shapes[bid];
            bool isLeaf = VoxelBlockCatalog.IsFoliage[bid] && shape == BlockShape.Cube;

            int rotation = isLeaf ? LeafRotation(ox + x, y, oz + z) : 0;
            Vector3 tangent = (corners[3] - corners[0]).normalized;
            if (rotation == 1) tangent = (corners[1] - corners[0]).normalized;
            else if (rotation == 2) tangent = -tangent;
            else if (rotation == 3) tangent = -(corners[1] - corners[0]).normalized;

            // Convert sRGB biome tint to linear space to match sRGB-decoded AlbedoArray (e.g. grass_block_side).
            Color baseTint = VoxelBlockCatalog.Tint(block, face, biome).linear;
            float emitScale = VoxelBlockCatalog.EmissionStrength[bid];

            Vector3Int axisU = Vector3Int.RoundToInt(tangent);
            Vector3Int axisV = Vector3Int.RoundToInt(corners[1] - corners[0]);
            Vector3Int outside = new Vector3Int(x, y, z) + Vector3Int.RoundToInt(normal);

            float pX = x, pY = y, pZ = z;
            float ao0 = 1f, ao1 = 1f, ao2 = 1f, ao3 = 1f;
            for (int i = 0; i < 4; i++)
            {
                Vector3 c = corners[i];
                res.Vertices.Add(new Vector3(pX + c.x, pY + c.y, pZ + c.z));
                res.Normals.Add(normal);
                res.Tangents.Add(new Vector4(tangent.x, tangent.y, tangent.z, -1f));

                float ao = 1f;
                if (!doubleSided && block != Block.Water && shape == BlockShape.Cube)
                {
                    int su = i < 2 ? -1 : 1;
                    int sv = (i == 0 || i == 3) ? -1 : 1;
                    int a = VoxelBlockCatalog.IsSolid[(int)data.GetLocal(outside.x + axisU.x * su, outside.y + axisU.y * su, outside.z + axisU.z * su)] ? 1 : 0;
                    int b = VoxelBlockCatalog.IsSolid[(int)data.GetLocal(outside.x + axisV.x * sv, outside.y + axisV.y * sv, outside.z + axisV.z * sv)] ? 1 : 0;
                    int d = VoxelBlockCatalog.IsSolid[(int)data.GetLocal(outside.x + axisU.x * su + axisV.x * sv, outside.y + axisU.y * su + axisV.y * sv, outside.z + axisU.z * su + axisV.z * sv)] ? 1 : 0;
                    ao = (a + b == 2) ? 0.55f : 1f - (a + b + d) * 0.12f;
                }
                if (i == 0) ao0 = ao;
                else if (i == 1) ao1 = ao;
                else if (i == 2) ao2 = ao;
                else ao3 = ao;

                Color vcol = baseTint;
                vcol.a = ao;
                res.Colors.Add(vcol);

                float modelFlag = shape == BlockShape.Cross
                    ? (block == Block.SugarCane || block == Block.Kelp ? 4f : 4f + c.y * 0.25f)
                    : isLeaf ? 1f : (doubleSided || shape == BlockShape.Cactus ? 2f : 0f);

                res.Data.Add(new Vector4(tile, modelFlag, emitScale, 0f));
                res.Uvs.Add(FaceUV[(i + rotation) & 3]);
            }

            List<int> tris = block == Block.Water
                ? res.WaterIndices
                : (block == Block.Glass || block == Block.Ice ? res.GlassIndices : res.SolidIndices);

            // Flip quad diagonal when opposing corners have stronger AO contrast to eliminate per-block triangular shading seams.
            if (ao0 + ao2 < ao1 + ao3)
            {
                tris.Add(start + 1); tris.Add(start + 2); tris.Add(start + 3);
                tris.Add(start + 1); tris.Add(start + 3); tris.Add(start + 0);
            }
            else
            {
                for (int i = 0; i < 6; i++)
                    tris.Add(start + QuadIndices[i]);
            }
        }
    }
}

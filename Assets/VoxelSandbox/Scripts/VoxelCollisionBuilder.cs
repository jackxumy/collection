using System.Collections.Generic;
using UnityEngine;

namespace Collection.VoxelSandbox
{
    public sealed class VoxelCollisionData
    {
        public readonly List<Vector3> Vertices = new List<Vector3>(512);
        public readonly List<int> Triangles = new List<int>(768);
    }

    /// <summary>
    /// Greedy coplanar collision mesh builder (merges adjacent solid faces regardless of material).
    /// Scans only up to OccupiedTop + 1 instead of full world height for 4x+ faster collision builds.
    /// </summary>
    public static class VoxelCollisionBuilder
    {
        private static readonly int[] Positive = { 0, 1, 2, 0, 2, 3 };
        private static readonly int[] Negative = { 0, 2, 1, 0, 3, 2 };

        public static VoxelCollisionData Build(VoxelChunkData data)
        {
            var result = new VoxelCollisionData();
            int maxY = Mathf.Min(VoxelChunkData.Height, data.OccupiedTop + 2);
            if (maxY <= 0)
                return result;

            int[] dims = { VoxelChunkData.Size, maxY, VoxelChunkData.Size };
            var mask = new sbyte[Mathf.Max(VoxelChunkData.Size * maxY, VoxelChunkData.Size * VoxelChunkData.Size)];
            int[] p = new int[3];

            for (int axis = 0; axis < 3; axis++)
            {
                int u = (axis + 1) % 3;
                int v = (axis + 2) % 3;
                int width = dims[u];
                int height = dims[v];

                for (int plane = 0; plane <= dims[axis]; plane++)
                {
                    for (int j = 0; j < height; j++)
                    {
                        for (int i = 0; i < width; i++)
                        {
                            p[axis] = plane - 1;
                            p[u] = i;
                            p[v] = j;
                            bool before = VoxelBlockCatalog.IsSolid[(int)data.GetLocal(p[0], p[1], p[2])];

                            p[axis] = plane;
                            bool after = VoxelBlockCatalog.IsSolid[(int)data.GetLocal(p[0], p[1], p[2])];

                            mask[i + j * width] = (sbyte)(before == after ? 0 : (before && plane > 0 ? 1 : (after && plane < dims[axis] ? -1 : 0)));
                        }
                    }

                    for (int j = 0; j < height; j++)
                    {
                        for (int i = 0; i < width;)
                        {
                            sbyte sign = mask[i + j * width];
                            if (sign == 0) { i++; continue; }

                            int w = 1;
                            while (i + w < width && mask[i + w + j * width] == sign) w++;

                            int h = 1;
                            bool stop = false;
                            while (j + h < height && !stop)
                            {
                                for (int k = 0; k < w; k++)
                                {
                                    if (mask[i + k + (j + h) * width] != sign) { stop = true; break; }
                                }
                                if (!stop) h++;
                            }

                            p[axis] = plane;
                            p[u] = i;
                            p[v] = j;
                            Vector3 origin = new Vector3(p[0], p[1], p[2]);
                            Vector3 du = Vector3.zero, dv = Vector3.zero;
                            du[u] = w;
                            dv[v] = h;

                            int start = result.Vertices.Count;
                            result.Vertices.Add(origin);
                            result.Vertices.Add(origin + du);
                            result.Vertices.Add(origin + du + dv);
                            result.Vertices.Add(origin + dv);

                            int[] tris = sign > 0 ? Positive : Negative;
                            for (int t = 0; t < 6; t++) result.Triangles.Add(start + tris[t]);

                            for (int yy = 0; yy < h; yy++)
                                for (int xx = 0; xx < w; xx++)
                                    mask[i + xx + (j + yy) * width] = 0;

                            i += w;
                        }
                    }
                }
            }

            return result;
        }
    }
}

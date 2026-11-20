using System.Collections.Generic;
using UnityEngine;

namespace Water
{
    internal sealed class AdaptiveWaterGrid
    {
        private const float Unit = .0625f;
        private const int IslandStep = 32;
        private const int BodyStep = 2;
        private const int OceanStep = 256;
        private readonly List<Vector3> vertices = new List<Vector3>();
        private readonly List<Vector2> samples = new List<Vector2>();
        private readonly List<int> triangles = new List<int>();
        private readonly List<Vector3Int> cells = new List<Vector3Int>();
        private readonly Dictionary<Vector2Int, int> corners = new Dictionary<Vector2Int, int>();
        private readonly List<int> edge = new List<int>();
        private Rect island;
        private Vector2 body;
        private bool hasBody;

        public void Build(Mesh mesh, float halfSize, float horizon, int rings, Rect islandArea, Vector2? detail)
        {
            vertices.Clear();
            samples.Clear();
            triangles.Clear();
            cells.Clear();
            corners.Clear();
            island = islandArea;
            hasBody = detail.HasValue;
            body = detail.GetValueOrDefault();
            int radius = Mathf.RoundToInt(halfSize / Unit);
            Subdivide(-radius, -radius, radius * 2);

            foreach (Vector3Int cell in cells)
            {
                int x = cell.x, z = cell.y, s = cell.z;
                Boundary(x, z, s);
                if (edge.Count == 4)
                {
                    Triangle(edge[0], edge[1], edge[2]);
                    Triangle(edge[0], edge[2], edge[3]);
                    continue;
                }
                int center = AddVertex(new Vector3((x + s / 2) * Unit, 0f, (z + s / 2) * Unit), s * Unit);
                for (int i = 0; i < edge.Count; i++)
                    Triangle(center, edge[i], edge[(i + 1) % edge.Count]);
            }

            if (horizon > halfSize * 1.01f)
            {
                Boundary(-radius, -radius, radius * 2);
                float growth = Mathf.Pow(horizon / halfSize, 1f / rings);
                int previous = -1;
                for (int ring = 1; ring <= rings; ring++)
                {
                    int first = vertices.Count;
                    float scale = Mathf.Pow(growth, ring);
                    for (int i = 0; i < edge.Count; i++)
                        AddVertex(vertices[edge[i]] * scale, OceanStep * Unit * scale);
                    for (int i = 0; i < edge.Count; i++)
                    {
                        int j = (i + 1) % edge.Count;
                        int a = previous < 0 ? edge[i] : previous + i;
                        int b = previous < 0 ? edge[j] : previous + j;
                        Triangle(a, first + i, b);
                        Triangle(b, first + i, first + j);
                    }
                    previous = first;
                }
            }

            mesh.Clear();
            mesh.SetVertices(vertices);
            mesh.SetUVs(0, samples);
            mesh.SetTriangles(triangles, 0, false);
        }

        private void Subdivide(int x, int z, int size)
        {
            float step = size * Unit;
            float minX = x * Unit, minZ = z * Unit;
            float maxX = minX + step, maxZ = minZ + step;
            float dx = Mathf.Max(0f, Mathf.Max(island.xMin - maxX, minX - island.xMax));
            float dz = Mathf.Max(0f, Mathf.Max(island.yMin - maxZ, minZ - island.yMax));
            bool nearIsland = size > IslandStep && Mathf.Max(dx, dz) < .9f * step;
            dx = body.x - Mathf.Clamp(body.x, minX, maxX);
            dz = body.y - Mathf.Clamp(body.y, minZ, maxZ);
            float detailRadius = 4.5f + step;
            bool nearBody = hasBody && size > BodyStep && dx * dx + dz * dz < detailRadius * detailRadius;
            if (size > OceanStep || nearIsland || nearBody)
            {
                int half = size / 2;
                Subdivide(x, z, half);
                Subdivide(x, z + half, half);
                Subdivide(x + half, z, half);
                Subdivide(x + half, z + half, half);
                return;
            }

            cells.Add(new Vector3Int(x, z, size));
            Corner(new Vector2Int(x, z), step);
            Corner(new Vector2Int(x, z + size), step);
            Corner(new Vector2Int(x + size, z), step);
            Corner(new Vector2Int(x + size, z + size), step);
        }

        private void Boundary(int x, int z, int size)
        {
            edge.Clear();
            var a = new Vector2Int(x, z);
            var b = new Vector2Int(x, z + size);
            var c = new Vector2Int(x + size, z + size);
            var d = new Vector2Int(x + size, z);
            AppendEdge(a, b);
            AppendEdge(b, c);
            AppendEdge(c, d);
            AppendEdge(d, a);
        }

        private void AppendEdge(Vector2Int from, Vector2Int to)
        {
            // Every finer neighbor introduces the dyadic midpoint first. Include
            // the same vertices on both sides so displaced edges stay watertight.
            Vector2Int middle = (from + to) / 2;
            if (middle != from && middle != to && corners.ContainsKey(middle))
            {
                AppendEdge(from, middle);
                AppendEdge(middle, to);
            }
            else edge.Add(corners[from]);
        }

        private void Corner(Vector2Int point, float spacing)
        {
            if (corners.TryGetValue(point, out int index))
                samples[index] = new Vector2(Mathf.Max(samples[index].x, spacing), 0f);
            else
                corners.Add(point, AddVertex(new Vector3(point.x * Unit, 0f, point.y * Unit), spacing));
        }

        private int AddVertex(Vector3 position, float spacing)
        {
            int index = vertices.Count;
            vertices.Add(position);
            samples.Add(new Vector2(spacing, 0f));
            return index;
        }

        private void Triangle(int a, int b, int c)
        {
            triangles.Add(a);
            triangles.Add(b);
            triangles.Add(c);
        }
    }
}

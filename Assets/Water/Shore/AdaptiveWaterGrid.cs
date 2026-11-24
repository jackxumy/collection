using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    internal sealed class AdaptiveWaterGrid
    {
        private const float Unit = .0625f;
        private const int IslandStep = 32;
        private const int ShoreStep = 8; // Half-metre triangles across the moving wet front.
        private const int BodyStep = 2;
        private const int OceanStep = 256;
        private readonly List<Vector3> vertices = new List<Vector3>();
        private readonly List<Vector2> samples = new List<Vector2>();
        private readonly List<int> triangles = new List<int>();
        private readonly List<Vector3Int> cells = new List<Vector3Int>();
        private readonly Dictionary<Vector2Int, int> corners = new Dictionary<Vector2Int, int>();
        private readonly List<int> edge = new List<int>();
        private Rect island;
        private Vector2 worldOrigin;
        private Vector2 body;
        private AdaptiveWaterGrid baseGrid;
        private AdaptiveWaterGrid patch;
        private readonly Dictionary<Vector2Int, Vector2Int> tileCells = new Dictionary<Vector2Int, Vector2Int>();
        private readonly List<int> firstIndex = new List<int>();
        private List<int> hidden = new List<int>();
        private List<int> appliedHidden = new List<int>();
        private readonly List<(Vector2Int a, Vector2Int b, int outerA, int outerB)> skirtEdges =
            new List<(Vector2Int, Vector2Int, int, int)>();
        private Task preparing;
        private Vector2? requestedCenter, preparingCenter;
        private Vector2Int refineMin, refineMax;
        private int[] degenerate = new int[0];
        private int vertexCapacity, indexCapacity;
        private const MeshUpdateFlags Upload = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;

        private static Vector2Int Tile(int x, int z) =>
            new Vector2Int(Mathf.FloorToInt((float)x / OceanStep), Mathf.FloorToInt((float)z / OceanStep));

        public void Build(Mesh mesh, float halfSize, float horizon, int rings, Rect islandArea, Vector2 origin, Vector2? detail)
        {
            // A terrain/extent change invalidates the base data the worker reads.
            preparing?.GetAwaiter().GetResult();
            preparing = null;
            vertices.Clear();
            samples.Clear();
            triangles.Clear();
            cells.Clear();
            corners.Clear();
            island = islandArea;
            worldOrigin = origin;
            tileCells.Clear();
            firstIndex.Clear();
            hidden.Clear();
            appliedHidden.Clear();
            skirtEdges.Clear();
            int radius = Mathf.RoundToInt(halfSize / Unit);
            Subdivide(-radius, -radius, radius * 2, false);

            for (int i = 0; i < cells.Count; i++)
            {
                Vector3Int cell = cells[i];
                Vector2Int tile = Tile(cell.x, cell.y);
                if (!tileCells.TryGetValue(tile, out Vector2Int range)) range.x = i;
                range.y = i + 1;
                tileCells[tile] = range;
                firstIndex.Add(triangles.Count);
                EmitCell(cell);
            }
            firstIndex.Add(triangles.Count);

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
                        if (ring == 1)
                        {
                            skirtEdges.Add((GridPoint(vertices[a]), GridPoint(vertices[b]), first+i, first+j));
                            firstIndex.Add(triangles.Count);
                        }
                    }
                    previous = first;
                }
            }

            patch = new AdaptiveWaterGrid { baseGrid = this };
            Allocate(mesh, 8192, 49152);
            requestedCenter = preparingCenter = detail;
            PreparePatch(detail);
            UploadPatch(mesh);
        }

        private void EmitCell(Vector3Int cell)
        {
            int x = cell.x, z = cell.y, s = cell.z;
            Boundary(x, z, s);
            if (edge.Count == 4)
            {
                Triangle(edge[0], edge[1], edge[2]);
                Triangle(edge[0], edge[2], edge[3]);
                return;
            }
            int center = AddVertex(new Vector3((x + s / 2) * Unit, 0f, (z + s / 2) * Unit), s * Unit);
            for (int i = 0; i < edge.Count; i++)
                Triangle(center + (baseGrid?.vertices.Count ?? 0), edge[i], edge[(i + 1) % edge.Count]);
        }

        private void Allocate(Mesh mesh, int extraVertices, int extraIndices)
        {
            vertexCapacity = vertices.Count + extraVertices;
            indexCapacity = triangles.Count + extraIndices;
            mesh.Clear();
            mesh.SetVertexBufferParams(vertexCapacity,
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3, 0),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2, 1));
            mesh.SetIndexBufferParams(indexCapacity, IndexFormat.UInt32);
            mesh.SetVertexBufferData(vertices, 0, 0, vertices.Count, 0, Upload);
            mesh.SetVertexBufferData(samples, 0, 0, samples.Count, 1, Upload);
            mesh.SetIndexBufferData(triangles, 0, 0, triangles.Count, Upload);
        }

        // The base triangulation stays resident. Only the leaves touched by the
        // body and their stitching fans are replaced in the dynamic suffix.
        public void RequestDetail(Vector2? center)
        {
            requestedCenter = center;
            SchedulePatch();
        }

        public void ApplyReady(Mesh mesh)
        {
            if (preparing == null || !preparing.IsCompleted) return;
            preparing.GetAwaiter().GetResult();
            preparing = null;
            if (requestedCenter == preparingCenter) UploadPatch(mesh);
            SchedulePatch();
        }

        private void SchedulePatch()
        {
            if (preparing != null || preparingCenter == requestedCenter) return;
            preparingCenter = requestedCenter;
            var center = requestedCenter;
            preparing = Task.Run(() => PreparePatch(center));
        }

        private static Vector2Int GridPoint(Vector3 vertex) =>
            new Vector2Int(Mathf.RoundToInt(vertex.x/Unit), Mathf.RoundToInt(vertex.z/Unit));

        private void PreparePatch(Vector2? detail)
        {
            hidden.Clear();
            patch.vertices.Clear();
            patch.samples.Clear();
            patch.triangles.Clear();
            patch.corners.Clear();
            patch.cells.Clear();
            if (detail.HasValue)
            {
                refineMin = new Vector2Int(int.MaxValue,int.MaxValue);
                refineMax = new Vector2Int(int.MinValue,int.MinValue);
                patch.body = detail.Value;
                GatherPatch(detail.Value, false);
                if (hidden.Count > 0) GatherPatch(detail.Value, true);
                foreach (var leaf in patch.cells) patch.EmitCell(leaf);
                if (hidden.Count > 0) StitchSkirt();
                hidden.Sort();
            }
        }

        private void StitchSkirt()
        {
            for (int i=0; i<skirtEdges.Count; i++)
            {
                var segment = skirtEdges[i];
                if (!patch.StitchEdge(segment.a,segment.b)) continue;
                hidden.Add(cells.Count+i);
                patch.edge.Clear();
                patch.AppendEdge(segment.a,segment.b);
                int end = patch.IndexAt(segment.b);
                for (int j=0; j<patch.edge.Count; j++)
                    patch.Triangle(patch.edge[j],segment.outerA,j+1<patch.edge.Count ? patch.edge[j+1] : end);
                patch.Triangle(end,segment.outerA,segment.outerB);
            }
        }

        private void UploadPatch(Mesh mesh)
        {
            SetHidden(mesh, appliedHidden, false);
            if (vertices.Count + patch.vertices.Count > vertexCapacity || triangles.Count + patch.triangles.Count > indexCapacity)
                Allocate(mesh, Mathf.NextPowerOfTwo(patch.vertices.Count), Mathf.NextPowerOfTwo(patch.triangles.Count));
            SetHidden(mesh, hidden, true);
            (appliedHidden, hidden) = (hidden, appliedHidden);
            if (patch.vertices.Count != 0)
            {
                mesh.SetVertexBufferData(patch.vertices, 0, vertices.Count, patch.vertices.Count, 0, Upload);
                mesh.SetVertexBufferData(patch.samples, 0, samples.Count, patch.samples.Count, 1, Upload);
                mesh.SetIndexBufferData(patch.triangles, 0, triangles.Count, patch.triangles.Count, Upload);
            }
            mesh.SetSubMesh(0, new SubMeshDescriptor(0, triangles.Count + patch.triangles.Count)
                { bounds = mesh.bounds, vertexCount = vertices.Count + patch.vertices.Count }, Upload);
        }

        private void SetHidden(Mesh mesh, List<int> indices, bool hide)
        {
            for (int i = 0; i < indices.Count; i++)
            {
                int start = firstIndex[indices[i]];
                while (i+1 < indices.Count && indices[i+1] == indices[i]+1) i++;
                int count = firstIndex[indices[i]+1] - start;
                if (hide)
                {
                    if (degenerate.Length < count) degenerate = new int[Mathf.NextPowerOfTwo(count)];
                    mesh.SetIndexBufferData(degenerate, 0, start, count, Upload);
                }
                else mesh.SetIndexBufferData(triangles, start, start, count, Upload);
            }
        }

        private void GatherPatch(Vector2 center, bool stitch)
        {
            // A base leaf spans at most OceanStep. Include its neighbours too.
            float reach = 4.5f + (stitch ? 3 : 2) * OceanStep * Unit;
            Vector2Int lo = Tile(Mathf.FloorToInt((center.x-reach)/Unit), Mathf.FloorToInt((center.y-reach)/Unit));
            Vector2Int hi = Tile(Mathf.CeilToInt((center.x+reach)/Unit), Mathf.CeilToInt((center.y+reach)/Unit));
            if (stitch)
            {
                lo = Tile(refineMin.x-1,refineMin.y-1);
                hi = Tile(refineMax.x,refineMax.y);
            }
            for (int z=lo.y; z<=hi.y; z++)
            for (int x=lo.x; x<=hi.x; x++)
            {
                if (!tileCells.TryGetValue(new Vector2Int(x,z), out var range)) continue;
                for (int i=range.x; i<range.y; i++)
                {
                    var leaf = cells[i];
                    if (patch.NeedsDetail(leaf.x, leaf.y, leaf.z))
                    {
                        if (!stitch)
                        {
                            refineMin = Vector2Int.Min(refineMin,new Vector2Int(leaf.x,leaf.y));
                            refineMax = Vector2Int.Max(refineMax,new Vector2Int(leaf.x+leaf.z,leaf.y+leaf.z));
                            hidden.Add(i);
                            patch.Refine(leaf.x, leaf.y, leaf.z);
                        }
                        continue;
                    }
                    if (!stitch) continue;
                    // Ignore distant leaves before probing the corner maps.
                    if (leaf.x>refineMax.x || leaf.y>refineMax.y ||
                        leaf.x+leaf.z<refineMin.x || leaf.y+leaf.z<refineMin.y) continue;
                    var a = new Vector2Int(leaf.x,leaf.y);
                    var b = a + new Vector2Int(0,leaf.z);
                    var c = a + new Vector2Int(leaf.z,leaf.z);
                    var d = a + new Vector2Int(leaf.z,0);
                    if (patch.StitchEdge(a,b) | patch.StitchEdge(b,c) | patch.StitchEdge(c,d) | patch.StitchEdge(d,a))
                    {
                        hidden.Add(i);
                        patch.cells.Add(leaf);
                    }
                }
            }
        }

        private bool StitchEdge(Vector2Int a, Vector2Int b)
        {
            if (corners.TryGetValue(a,out int local) && baseGrid.corners.TryGetValue(a,out int original))
                samples[local] = baseGrid.samples[original];
            var mid = (a+b)/2;
            if (mid == a || mid == b) return false;
            if (!baseGrid.corners.ContainsKey(mid)) return corners.ContainsKey(mid);
            return StitchEdge(a,mid) | StitchEdge(mid,b);
        }

        private bool NeedsDetail(int x, int z, int size)
        {
            float step=size*Unit;
            float dx=body.x-Mathf.Clamp(body.x,x*Unit,x*Unit+step);
            float dz=body.y-Mathf.Clamp(body.y,z*Unit,z*Unit+step);
            return size>BodyStep && dx*dx+dz*dz < (4.5f+step)*(4.5f+step);
        }

        private void Refine(int x,int z,int size)
        {
            if (!NeedsDetail(x,z,size)) { Leaf(x,z,size); return; }
            int half=size/2;
            Refine(x,z,half);
            Refine(x,z+half,half);
            Refine(x+half,z+half,half);
            Refine(x+half,z,half);
        }

        private void Subdivide(int x, int z, int size, bool shoreTile)
        {
            float step = size * Unit;
            float minX = x * Unit, minZ = z * Unit;
            float maxX = minX + step, maxZ = minZ + step;
            float dx = Mathf.Max(0f, Mathf.Max(island.xMin - maxX, minX - island.xMax));
            float dz = Mathf.Max(0f, Mathf.Max(island.yMin - maxZ, minZ - island.yMax));
            bool nearIsland = size > IslandStep && Mathf.Max(dx, dz) < .9f * step;
            if (size == IslandStep && island.Overlaps(new Rect(minX, minZ, step, step)))
                shoreTile = IslandShore.IsShoreTile(worldOrigin + new Vector2(minX + step * .5f, minZ + step * .5f));
            if (size > OceanStep || nearIsland || (shoreTile && size > ShoreStep))
            {
                int half = size / 2;
                Subdivide(x, z, half, shoreTile);
                Subdivide(x, z + half, half, shoreTile);
                Subdivide(x + half, z, half, shoreTile);
                Subdivide(x + half, z + half, half, shoreTile);
                return;
            }

            Leaf(x,z,size);
        }

        private void Leaf(int x,int z,int size)
        {
            float step=size*Unit;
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
            if (middle != from && middle != to && (corners.ContainsKey(middle) || (baseGrid != null && baseGrid.corners.ContainsKey(middle))))
            {
                AppendEdge(from, middle);
                AppendEdge(middle, to);
            }
            else edge.Add(IndexAt(from));
        }

        private int IndexAt(Vector2Int point)
        {
            if (baseGrid == null) return corners[point];
            return corners.TryGetValue(point, out int index) ? baseGrid.vertices.Count + index : baseGrid.corners[point];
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

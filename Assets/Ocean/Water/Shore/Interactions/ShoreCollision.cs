using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Water
{
    internal sealed class ShoreCollision : IDisposable
    {
        private readonly List<Collider> addedColliders = new List<Collider>();
        private readonly GameObject perimeter;
        private readonly Mesh boundary;
        private bool disposed;

        public ShoreCollision(IslandShore island, Terrain terrain, float seaLevel)
        {
            var ground = terrain.GetComponent<TerrainCollider>();
            if (ground == null)
            {
                ground = terrain.gameObject.AddComponent<TerrainCollider>();
                ground.terrainData = terrain.terrainData;
                addedColliders.Add(ground);
            }

            foreach (var filter in island.GetComponentsInChildren<MeshFilter>())
            {
                var mesh = filter.sharedMesh;
                if (mesh == null || !(mesh.name.StartsWith("SM_Rock", StringComparison.Ordinal) ||
                    mesh.name.StartsWith("SM_Boulder", StringComparison.Ordinal)) ||
                    filter.GetComponent<Collider>() != null) continue;
                var collider = filter.gameObject.AddComponent<MeshCollider>();
                collider.sharedMesh = mesh;
                addedColliders.Add(collider);
            }

            perimeter = new GameObject("Shore play boundary (collision only)");
            perimeter.layer = LayerMask.NameToLayer("Ignore Raycast");
            perimeter.transform.position = terrain.transform.position;
            perimeter.transform.SetParent(terrain.transform, true);
            boundary = BuildBoundary(terrain.terrainData, seaLevel - terrain.transform.position.y - 1.35f);
            perimeter.AddComponent<MeshCollider>().sharedMesh = boundary;
            Physics.SyncTransforms();
        }

        private static Mesh BuildBoundary(TerrainData terrain, float shoreLimit)
        {
            int resolution = terrain.heightmapResolution;
            float[,] heights = terrain.GetHeights(0, 0, resolution, resolution);
            Vector3 size = terrain.size;
            Vector3 spacing = terrain.heightmapScale;
            var vertices = new List<Vector3>();
            var indices = new List<int>();
            float floor = Mathf.Min(-4f, shoreLimit - 3f);
            float ceiling = Mathf.Max(size.y, shoreLimit) + 8f;

            Vector3 Point(int x, int z) => new Vector3(x * spacing.x, heights[z, x] * size.y, z * spacing.z);

            void Wall(Vector3 a, Vector3 b, Vector3 playableSide)
            {
                a.y = b.y = floor;
                if ((a - b).sqrMagnitude < 1e-8f) return;
                if (Vector3.Dot(Vector3.Cross(Vector3.up, b - a), playableSide - a) < 0f)
                    (a, b) = (b, a);
                int first = vertices.Count;
                vertices.Add(a);
                vertices.Add(new Vector3(a.x, ceiling, a.z));
                vertices.Add(b);
                vertices.Add(new Vector3(b.x, ceiling, b.z));
                indices.Add(first);
                indices.Add(first + 1);
                indices.Add(first + 2);
                indices.Add(first + 2);
                indices.Add(first + 1);
                indices.Add(first + 3);
            }

            void Contour(Vector3 a, Vector3 b, Vector3 c)
            {
                bool landA = a.y >= shoreLimit;
                bool landB = b.y >= shoreLimit;
                bool landC = c.y >= shoreLimit;
                if (landA == landB && landB == landC) return;
                // Rotate the triangle so a is the only vertex on its side of the contour.
                if (landA == landB) (a, b, c) = (c, a, b);
                else if (landA == landC) (a, b, c) = (b, c, a);
                Vector3 first = Vector3.LerpUnclamped(a, b, (shoreLimit - a.y) / (b.y - a.y));
                Vector3 second = Vector3.LerpUnclamped(a, c, (shoreLimit - a.y) / (c.y - a.y));
                Wall(first, second, a.y >= shoreLimit ? a : b);
            }

            for (int z = 0; z < resolution - 1; z++)
            for (int x = 0; x < resolution - 1; x++)
            {
                Vector3 a = Point(x, z);
                Vector3 b = Point(x + 1, z);
                Vector3 c = Point(x, z + 1);
                Vector3 d = Point(x + 1, z + 1);
                Contour(a, b, c);
                Contour(c, b, d);
            }

            // Close the playable area where shallow ground reaches a terrain tile edge.
            Vector3 east = new Vector3(size.x, 0f, 0f);
            Vector3 north = new Vector3(0f, 0f, size.z);
            Vector3 center = (east + north) * .5f;
            Wall(Vector3.zero, east, center);
            Wall(east, east + north, center);
            Wall(east + north, north, center);
            Wall(north, Vector3.zero, center);

            var mesh = new Mesh { name = "Island shallow-water perimeter", indexFormat = IndexFormat.UInt32 };
            mesh.SetVertices(vertices);
            mesh.SetTriangles(indices, 0);
            return mesh;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            // The terrain can destroy its child perimeter before the demo is torn down.
            if (perimeter != null)
            {
                perimeter.SetActive(false);
                UnityEngine.Object.Destroy(perimeter);
            }
            if (boundary != null) UnityEngine.Object.Destroy(boundary);
            foreach (var collider in addedColliders)
            {
                if (collider == null) continue;
                collider.enabled = false;
                UnityEngine.Object.Destroy(collider);
            }
            addedColliders.Clear();
        }
    }
}

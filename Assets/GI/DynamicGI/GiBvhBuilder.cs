using System;
using System.Collections.Generic;
using UnityEngine;

namespace Collection.Lighting
{
    // Binned SAH bounding volume hierarchy (Wald 2007) over triangle centroids.
    // Works on an index permutation, so the cost is O(n log n) with no per-comparison struct copies.
    // Output layout matches GiTrace: depth-first, left child follows its parent, interior nodes store
    // -(index of the first node after the subtree) in count, leaves store (first, count).
    internal static class GiBvhBuilder
    {
        private const int Bins = 12;
        [ThreadStatic] private static int leafSize, maximumLeaf;
        private const float TraversalCost = 1f;
        private const float IntersectionCost = 1f;

        internal struct Node
        {
            public Vector3 min;
            public int first;
            public Vector3 max;
            public int count;
        }

        private struct Box
        {
            public Vector3 min, max;
            public static Box Empty => new Box { min = Vector3.one * float.PositiveInfinity, max = Vector3.one * float.NegativeInfinity };
            public void Add(Vector3 p) { min = Vector3.Min(min, p); max = Vector3.Max(max, p); }
            public void Add(Box b) { min = Vector3.Min(min, b.min); max = Vector3.Max(max, b.max); }
            public float Area
            {
                get
                {
                    Vector3 d = max - min;
                    return d.x < 0f ? 0f : 2f * (d.x * d.y + d.y * d.z + d.z * d.x);
                }
            }
        }

        // lo/hi: per-primitive bounds, centers: centroids. Returns nodes; order receives the primitive permutation.
        // leaf: preferred primitives per leaf; maximum: forced split above this count.
        internal static List<Node> Build(Vector3[] lo, Vector3[] hi, Vector3[] centers, out int[] order,
            int leaf = 4, int maximum = 8)
        {
            leafSize = Mathf.Max(1, leaf);
            maximumLeaf = Mathf.Max(leafSize, maximum);
            int count = centers.Length;
            order = new int[count];
            for (int i = 0; i < count; i++)
                order[i] = i;
            var nodes = new List<Node>(Mathf.Max(1, count / 2));
            var binBoxes = new Box[Bins];
            var binCounts = new int[Bins];
            var rightAreas = new float[Bins];
            BuildRange(lo, hi, centers, order, nodes, 0, count, binBoxes, binCounts, rightAreas, 0);
            return nodes;
        }

        internal static void Refit(Node[] nodes, int[] order, IReadOnlyList<Vector3> minimum, IReadOnlyList<Vector3> maximum)
        {
            Vector3 padding = Vector3.one * 1e-4f;
            for (int index = nodes.Length - 1; index >= 0; index--)
            {
                ref Node node = ref nodes[index];
                if (node.count >= 0)
                {
                    Box bounds = Box.Empty;
                    for (int item = node.first; item < node.first + node.count; item++)
                    {
                        int primitive = order[item];
                        bounds.min = Vector3.Min(bounds.min, minimum[primitive]);
                        bounds.max = Vector3.Max(bounds.max, maximum[primitive]);
                    }
                    node.min = bounds.min - padding;
                    node.max = bounds.max + padding;
                }
                else
                {
                    Node left = nodes[index + 1];
                    Node right = nodes[left.count < 0 ? -left.count : index + 2];
                    node.min = Vector3.Min(left.min, right.min);
                    node.max = Vector3.Max(left.max, right.max);
                }
            }
        }

        private static void BuildRange(Vector3[] lo, Vector3[] hi, Vector3[] centers, int[] order, List<Node> nodes,
            int start, int count, Box[] binBoxes, int[] binCounts, float[] rightAreas, int depth)
        {
            int index = nodes.Count;
            nodes.Add(default);
            Box bounds = Box.Empty, centroidBounds = Box.Empty;
            for (int i = start; i < start + count; i++)
            {
                int p = order[i];
                bounds.min = Vector3.Min(bounds.min, lo[p]);
                bounds.max = Vector3.Max(bounds.max, hi[p]);
                centroidBounds.Add(centers[p]);
            }
            var node = new Node { min = bounds.min - Vector3.one * 1e-4f, max = bounds.max + Vector3.one * 1e-4f };

            int split = -1;
            if (count > leafSize && depth < 60)
                split = FindSplit(lo, hi, centers, order, start, count, bounds, centroidBounds, binBoxes, binCounts, rightAreas);
            if (split < 0)
            {
                node.first = start;
                node.count = count;
                nodes[index] = node;
                return;
            }

            BuildRange(lo, hi, centers, order, nodes, start, split - start, binBoxes, binCounts, rightAreas, depth + 1);
            BuildRange(lo, hi, centers, order, nodes, split, start + count - split, binBoxes, binCounts, rightAreas, depth + 1);
            node.count = -nodes.Count;
            nodes[index] = node;
        }

        // Returns the partition point, or -1 to make a leaf.
        private static int FindSplit(Vector3[] lo, Vector3[] hi, Vector3[] centers, int[] order, int start, int count,
            Box bounds, Box centroidBounds, Box[] binBoxes, int[] binCounts, float[] rightAreas)
        {
            Vector3 extent = centroidBounds.max - centroidBounds.min;
            int axis = extent.x >= extent.y && extent.x >= extent.z ? 0 : extent.y >= extent.z ? 1 : 2;
            float axisMin = centroidBounds.min[axis], axisExtent = extent[axis];
            if (axisExtent <= 1e-7f)
                return count > maximumLeaf ? MedianSplit(centers, order, start, count, axis) : -1;

            for (int b = 0; b < Bins; b++)
            {
                binBoxes[b] = Box.Empty;
                binCounts[b] = 0;
            }
            float scale = Bins / axisExtent;
            for (int i = start; i < start + count; i++)
            {
                int p = order[i];
                int b = Mathf.Min(Bins - 1, (int)((centers[p][axis] - axisMin) * scale));
                binCounts[b]++;
                binBoxes[b].min = Vector3.Min(binBoxes[b].min, lo[p]);
                binBoxes[b].max = Vector3.Max(binBoxes[b].max, hi[p]);
            }

            Box right = Box.Empty;
            for (int b = Bins - 1; b > 0; b--)
            {
                right.Add(binBoxes[b]);
                rightAreas[b] = right.Area;
            }
            Box left = Box.Empty;
            int leftCount = 0, bestBin = -1;
            float bestCost = float.PositiveInfinity;
            int rightCount = count;
            for (int b = 0; b < Bins - 1; b++)
            {
                left.Add(binBoxes[b]);
                leftCount += binCounts[b];
                rightCount -= binCounts[b];
                if (leftCount == 0 || rightCount == 0)
                    continue;
                float cost = left.Area * leftCount + rightAreas[b + 1] * rightCount;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestBin = b;
                }
            }

            float parentArea = Mathf.Max(bounds.Area, 1e-12f);
            float splitCost = TraversalCost + IntersectionCost * bestCost / parentArea;
            if (bestBin < 0 || (splitCost >= IntersectionCost * count && count <= maximumLeaf))
                return count > maximumLeaf ? MedianSplit(centers, order, start, count, axis) : -1;

            // In-place partition by bin.
            int lo2 = start, hi2 = start + count - 1;
            while (lo2 <= hi2)
            {
                int p = order[lo2];
                int b = Mathf.Min(Bins - 1, (int)((centers[p][axis] - axisMin) * scale));
                if (b <= bestBin)
                    lo2++;
                else
                {
                    order[lo2] = order[hi2];
                    order[hi2] = p;
                    hi2--;
                }
            }
            return lo2 == start || lo2 == start + count ? MedianSplit(centers, order, start, count, axis) : lo2;
        }

        private static int MedianSplit(Vector3[] centers, int[] order, int start, int count, int axis)
        {
            var keys = new float[count];
            var items = new int[count];
            Array.Copy(order, start, items, 0, count);
            for (int i = 0; i < count; i++)
                keys[i] = centers[items[i]][axis];
            Array.Sort(keys, items);
            Array.Copy(items, 0, order, start, count);
            return start + count / 2;
        }
    }
}

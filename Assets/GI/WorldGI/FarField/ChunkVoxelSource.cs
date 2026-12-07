using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.WorldGI
{
    /// <summary>
    /// Extension hook for block/chunk worlds that want to report edited world regions
    /// or plug in a custom direct-to-clipmap voxel injector alongside MeshVoxelSource.
    /// </summary>
    public static class WorldGiEditNotifier
    {
        private static readonly List<Bounds> PendingEdits = new List<Bounds>(32);

        /// <summary>
        /// Call whenever blocks/chunks or procedural meshes are edited in world space.
        /// WorldGI will incrementally re-voxelize only the affected AABB on the next frame.
        /// </summary>
        public static void NotifyWorldEdited(Bounds worldBounds)
        {
            PendingEdits.Add(worldBounds);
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
}

using System.Collections.Generic;
using UnityEngine;

namespace Collection.WorldGI
{
    public static class WorldGiEditNotifier
    {
        private static readonly List<Bounds> PendingEdits = new List<Bounds>(32);
        private static bool renderersDirty;
        private static bool fullClipmapInvalidated;

        /// <summary>
        /// Call whenever blocks/chunks or procedural meshes are edited in world space.
        /// WorldGI will incrementally re-voxelize only the affected AABB on the next frame.
        /// </summary>
        public static void NotifyWorldEdited(Bounds worldBounds)
        {
            PendingEdits.Add(worldBounds);
            GeometryRevision++;
        }

        /// <summary>
        /// Call when new MeshRenderers are spawned or removed dynamically.
        /// </summary>
        public static void NotifyRenderersChanged()
        {
            renderersDirty = true;
            GeometryRevision++;
        }

        /// <summary>
        /// Forces a clean full clipmap rebuild on the next rendered frame (e.g. after world regeneration).
        /// </summary>
        public static void InvalidateClipmap()
        {
            fullClipmapInvalidated = true;
            GeometryRevision++;
        }

        internal static int GeometryRevision { get; private set; }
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
}

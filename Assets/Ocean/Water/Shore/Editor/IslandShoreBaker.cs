using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Water
{
    internal static class IslandShoreBaker
    {
        private const string Root = "Assets/Ocean/StylizedCoconutIsland";
        private const string Prefab = Root + "/Stylized Coconut Island.prefab";
        private const string Field = Root + "/Shore/Shore Field.asset";
        private const int Resolution = 512;
        private const float NoRock = -256f;

        [MenuItem("Assets/Bake Coconut Island Shore")]
        public static void Bake()
        {
            int occupied = 0;
            foreach (var collider in UnityEngine.Object.FindObjectsByType<Collider>(FindObjectsSortMode.None))
                occupied |= 1 << collider.gameObject.layer;
            int bakeLayer = 31;
            while (bakeLayer > 0 && (occupied & (1 << bakeLayer)) != 0) bakeLayer--;
            if ((occupied & (1 << bakeLayer)) != 0)
                throw new InvalidOperationException("No isolated physics layer is available for the shore bake.");
            Scene temporary = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            GameObject island = null;
            try
            {
                island = PrefabUtility.LoadPrefabContents(Prefab);
                Terrain terrain = island.GetComponentInChildren<Terrain>();
                var origin = island.transform.InverseTransformPoint(terrain.transform.position);
                Vector3 size = terrain.terrainData.size;
                Vector3[] axes = {
                    island.transform.InverseTransformVector(terrain.transform.TransformVector(Vector3.right)),
                    island.transform.InverseTransformVector(terrain.transform.TransformVector(Vector3.forward))
                };
                if ((axes[0] - Vector3.right).sqrMagnitude > .001f || (axes[1] - Vector3.forward).sqrMagnitude > .001f)
                    throw new InvalidOperationException("Terrain must be axis aligned within the island prefab.");
                var physics = temporary.GetPhysicsScene();
                var colliders = CreateReefColliders(island.transform, temporary, bakeLayer);
                Physics.SyncTransforms();

                const int count = Resolution * Resolution;
                var samples = new Color[count];
                var dry = new bool[count];
                var rock = new bool[count];
                int reefPixels = 0;
                float cellX = size.x / Resolution, cellZ = size.z / Resolution;
                float top = origin.y + size.y + 60f;
                foreach (var collider in colliders) top = Mathf.Max(top, collider.bounds.max.y + 2f);

                for (int z = 0; z < Resolution; z++)
                for (int x = 0; x < Resolution; x++)
                {
                    int i = z * Resolution + x;
                    float bed = terrain.terrainData.GetInterpolatedHeight((x + .5f) / Resolution, (z + .5f) / Resolution) + origin.y;
                    Vector3 at = new Vector3(origin.x + (x + .5f) * cellX, top, origin.z + (z + .5f) * cellZ);
                    float reef = physics.Raycast(at, Vector3.down, out RaycastHit hit, top - origin.y + 15f,
                        1 << bakeLayer, QueryTriggerInteraction.Ignore)
                        ? hit.point.y : NoRock;
                    samples[i] = new Color(bed, reef, 0, 0);
                    dry[i] = bed >= 0f;
                    rock[i] = reef > -.65f && reef > bed + .13f;
                    if (rock[i]) reefPixels++;
                }
                if (reefPixels < 100 || Array.IndexOf(dry, true) < 0 || Array.IndexOf(dry, false) < 0)
                    throw new InvalidOperationException("Shore bake is missing sea, terrain or reefs.");

                var landDistance = Distance(dry, true, cellX, cellZ);
                var waterDistance = Distance(dry, false, cellX, cellZ);
                var rockDistance = Distance(rock, true, cellX, cellZ);
                float halfCell = Mathf.Min(cellX, cellZ) * .5f;
                for (int i = 0; i < count; i++)
                {
                    samples[i].b = dry[i] ? halfCell - waterDistance[i] : landDistance[i] - halfCell;
                    samples[i].a = rockDistance[i];
                }

                var field = AssetDatabase.LoadAssetAtPath<Texture2D>(Field);
                if (field == null)
                {
                    field = new Texture2D(Resolution, Resolution, TextureFormat.RGBAHalf, false, true)
                    {
                        name = "Island Shore Field",
                        filterMode = FilterMode.Bilinear,
                        wrapMode = TextureWrapMode.Clamp
                    };
                    AssetDatabase.CreateAsset(field, Field);
                }
                field.SetPixels(samples);
                field.Apply(false);
                EditorUtility.SetDirty(field);

                var component = island.GetComponent<IslandShore>();
                if (component == null) component = island.AddComponent<IslandShore>();
                var binding = new SerializedObject(component);
                binding.FindProperty("shoreField").objectReferenceValue = field;
                binding.FindProperty("caustics").objectReferenceValue =
                    AssetDatabase.LoadAssetAtPath<Texture2D>(Root + "/Textures/T_WaterCaustics.png");
                binding.FindProperty("localBounds").vector4Value = new Vector4(origin.x, origin.z, size.x, size.z);
                binding.ApplyModifiedPropertiesWithoutUndo();
                PrefabUtility.SaveAsPrefabAsset(island, Prefab);
                AssetDatabase.SaveAssets();
                Debug.Log($"ISLAND_SHORE_BAKED reefColliders={colliders.Count} reefPixels={reefPixels} resolution={Resolution}");
            }
            finally
            {
                if (island != null) PrefabUtility.UnloadPrefabContents(island);
                EditorSceneManager.CloseScene(temporary, true);
            }
        }

        private static List<MeshCollider> CreateReefColliders(Transform island, Scene scene, int bakeLayer)
        {
            var result = new List<MeshCollider>();
            foreach (MeshFilter filter in island.GetComponentsInChildren<MeshFilter>())
            {
                var mesh = filter.sharedMesh;
                if (mesh == null || !(mesh.name.StartsWith("SM_Rock", StringComparison.Ordinal) ||
                    mesh.name.StartsWith("SM_Boulder", StringComparison.Ordinal))) continue;

                var proxy = new GameObject(filter.name);
                proxy.layer = bakeLayer;
                SceneManager.MoveGameObjectToScene(proxy, scene);
                proxy.transform.SetPositionAndRotation(island.InverseTransformPoint(filter.transform.position),
                    Quaternion.Inverse(island.rotation) * filter.transform.rotation);
                proxy.transform.localScale = filter.transform.lossyScale;
                var collider = proxy.AddComponent<MeshCollider>();
                collider.sharedMesh = mesh;
                result.Add(collider);
            }
            return result;
        }

        private static float[] Distance(bool[] mask, bool feature, float dx, float dz)
        {
            var distances = new float[mask.Length];
            for (int i = 0; i < mask.Length; i++) distances[i] = mask[i] == feature ? 0f : 512f;
            float diagonal = Mathf.Sqrt(dx * dx + dz * dz);
            for (int direction = 1; direction >= -1; direction -= 2)
            {
                int start = direction > 0 ? 0 : Resolution - 1;
                int end = direction > 0 ? Resolution : -1;
                for (int z = start; z != end; z += direction)
                for (int x = start; x != end; x += direction)
                {
                    int i = z * Resolution + x;
                    int previousX = x - direction, previousZ = z - direction;
                    float d = distances[i];
                    if ((uint)previousX < Resolution)
                        d = Mathf.Min(d, distances[z * Resolution + previousX] + dx);
                    if ((uint)previousZ < Resolution)
                    {
                        int row = previousZ * Resolution;
                        d = Mathf.Min(d, distances[row + x] + dz);
                        if (x > 0) d = Mathf.Min(d, distances[row + x - 1] + diagonal);
                        if (x < Resolution - 1) d = Mathf.Min(d, distances[row + x + 1] + diagonal);
                    }
                    distances[i] = d;
                }
            }
            return distances;
        }
    }
}

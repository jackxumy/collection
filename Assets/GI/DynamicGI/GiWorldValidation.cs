#if UNITY_EDITOR
using System;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Collection.Lighting
{
    public static class GiWorldValidation
    {
        public static void Run()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Run in batch mode only.");
            var folder = "Assets/GiW0_" + Guid.NewGuid().ToString("N");
            UnityEditor.AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            try { Validate(folder); }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                UnityEditor.AssetDatabase.DeleteAsset(folder);
            }
        }

        private static void Validate(string folder)
        {
            int serial = 0;
            Scene Create(NewSceneMode mode)
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, mode);
                if (!EditorSceneManager.SaveScene(scene, folder + "/Cell" + serial++ + ".unity"))
                    throw new InvalidOperationException("Failed to save W0 fixture");
                return scene;
            }
            var boot = Create(NewSceneMode.Single);
            var camera = new GameObject("Persistent camera").AddComponent<Camera>();
            camera.enabled = false;
            using (var world = new GiScene())
            using (var cmd = new CommandBuffer())
            {
                void Check(string phase, int scenes, int meshes, int lights)
                {
                    cmd.Clear();
                    bool valid = world.Bind(cmd, camera, false);
                    Debug.Log($"GI_W0 {phase} scenes={world.LoadedSceneCount} meshes={world.InstanceCount} lights={world.ActiveLights} triangles={world.TriangleCount} revision={world.Revision} collectMs={world.CollectionMilliseconds:F3}");
                    if (valid != (meshes > 0) || world.LoadedSceneCount != scenes ||
                        world.InstanceCount != meshes || world.ActiveLights != lights ||
                        world.TriangleCount != meshes * 12 || world.UniqueTriangleCount != (meshes > 0 ? 12 : 0))
                        throw new InvalidOperationException("GI_W0 failed: " + phase);
                }
                Scene Add() => Create(NewSceneMode.Additive);
                var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var lamp = new GameObject("Lamp").AddComponent<Light>();
                lamp.lightmapBakeType = LightmapBakeType.Realtime;
                world.CacheMembership = true;
                Check("merged", 1, 1, 1);
                ValidateVolumeOwner(world, cmd, camera);
                var geometry = Add();
                var lighting = Add();
                SceneManager.MoveGameObjectToScene(wall, geometry);
                SceneManager.MoveGameObjectToScene(lamp.gameObject, lighting);
                SceneManager.SetActiveScene(boot);
                Check("additive", 3, 1, 1);
                int version = world.MembershipVersion;
                int revision = world.Revision;
                SceneManager.SetActiveScene(lighting);
                Check("switch", 3, 1, 1);
                if (world.MembershipVersion != version || world.Revision != revision) throw new InvalidOperationException("Unexpected rebuild");
                wall.SetActive(false);
                Check("disabled", 3, 0, 0);
                wall.SetActive(true);
                Check("enabled", 3, 1, 1);
                SceneManager.SetActiveScene(boot);
                EditorSceneManager.CloseScene(lighting, true);
                Check("remove-light", 2, 1, 0);
                EditorSceneManager.CloseScene(geometry, true);
                Check("empty", 1, 0, 0);
                var replacement = Add();
                SceneManager.MoveGameObjectToScene(GameObject.CreatePrimitive(PrimitiveType.Cube), replacement);
                Check("reload", 2, 1, 0);
                var child = GameObject.CreatePrimitive(PrimitiveType.Cube);
                child.transform.SetParent(replacement.GetRootGameObjects()[0].transform);
                world.RefreshScene(replacement);
                Check("spawn-child", 2, 2, 0);
                child.transform.SetParent(null);
                SceneManager.MoveGameObjectToScene(child, boot);
                Check("move-child-across-scenes", 2, 2, 0);
                UnityEngine.Object.DestroyImmediate(child);
                Check("destroy-child", 2, 1, 0);
                Debug.Log("GI_W0_MEMBERSHIP_OK");
            }
        }

        private static void ValidateVolumeOwner(GiScene world, CommandBuffer cmd, Camera camera)
        {
            using (var other = new GiScene())
            using (var volume = new GiVolume(Resources.Load<ComputeShader>("GiVolume")))
            {
                cmd.Clear();
                if (!other.Bind(cmd, camera, false) || world.Revision != other.Revision)
                    throw new InvalidOperationException("Expected two independent scenes with equal revisions");
                void Update(GiScene source)
                {
                    cmd.Clear();
                    volume.Update(cmd, source, camera, 32, 1, 16f, 0, 0, 45f, false, false, 0f);
                    Graphics.ExecuteCommandBuffer(cmd);
                }
                Update(world);
                int rebuilds = volume.RebuildCount;
                Update(world);
                if (volume.RebuildCount != rebuilds)
                    throw new InvalidOperationException("Unchanged volume owner rebuilt");
                Update(other);
                if (volume.RebuildCount != rebuilds + 1 || volume.IncrementalRebuildCount != 0)
                    throw new InvalidOperationException("Clipmap reused another owner's geometry");
            }
            Debug.Log("GI_P1_VOLUME_OWNER_OK");
        }
    }
}
#endif

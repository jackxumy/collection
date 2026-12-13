using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Collection.WorldGI
{
    /// <summary>
    /// Universal GPU orthographic rasterization voxelizer for arbitrary Unity MeshRenderers.
    /// Zero CPU triangle uploads, zero BVH builds; supports textured albedo, emissive, and incremental dirty AABBs.
    /// </summary>
    internal sealed class MeshVoxelSource : IVoxelGeometrySource, IDisposable
    {
        private sealed class TrackedRenderer
        {
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public Bounds LastBounds;
            public Matrix4x4 LastMatrix;
            public MaterialPropertyBlock[] SubmeshBlocks;
            public Material[] Materials;
            public int[] VoxelPasses;
            public int ScanVersion;
        }

        private static readonly int LevelMinAndSizeId = Shader.PropertyToID("_WorldGiVoxLevelMinAndSize");
        private static readonly int LevelOriginAndIdxId = Shader.PropertyToID("_WorldGiVoxLevelOriginAndIdx");
        private static readonly int DirtyMinId = Shader.PropertyToID("_WorldGiVoxDirtyMin");
        private static readonly int DirtyMaxId = Shader.PropertyToID("_WorldGiVoxDirtyMax");
        private static readonly int AxisId = Shader.PropertyToID("_WorldGiVoxAxis");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

        private readonly Material voxelMaterial;
        private readonly List<TrackedRenderer> tracked = new List<TrackedRenderer>(256);
        private readonly List<Material> sharedMaterialsTemp = new List<Material>(8);
        private readonly List<GameObject> sceneRoots = new List<GameObject>(64);
        private readonly List<MeshRenderer> sceneMeshes = new List<MeshRenderer>(256);
        private readonly Dictionary<MeshRenderer, TrackedRenderer> rendererCache = new Dictionary<MeshRenderer, TrackedRenderer>(256);
        private readonly List<MeshRenderer> staleRenderers = new List<MeshRenderer>(32);
        private readonly List<Bounds> scanDirtyBounds = new List<Bounds>(32);
        private int scanVersion;
        private RenderTexture dummyTarget;
        private int lastScanFrame = -1000;
        private int lastSceneHandle = -1;

        public bool IsValid => voxelMaterial != null;

        public MeshVoxelSource(Shader voxelShader)
        {
            if (voxelShader != null && voxelShader.isSupported)
                voxelMaterial = CoreUtils.CreateEngineMaterial(voxelShader);
        }

        private void EnsureDummyTarget()
        {
            if (dummyTarget != null)
                return;
            dummyTarget = new RenderTexture(WorldGiVoxelClipmap.ResXZ, WorldGiVoxelClipmap.ResXZ, 0, GraphicsFormat.R8G8B8A8_UNorm)
            {
                name = "WorldGI_VoxelizeTarget",
                hideFlags = HideFlags.HideAndDontSave
            };
            dummyTarget.Create();
        }

        public void RefreshSceneRenderersIfNeeded(bool force = false)
        {
            var activeScene = SceneManager.GetActiveScene();
            if (WorldGiEditNotifier.ConsumeRenderersDirty())
                force = true;
            if (!force && activeScene.handle == lastSceneHandle && Time.frameCount - lastScanFrame < 120)
                return;

            lastSceneHandle = activeScene.handle;
            lastScanFrame = Time.frameCount;
            tracked.Clear();

            scanVersion++;
            for (int sceneIndex = 0; sceneIndex < SceneManager.sceneCount; sceneIndex++)
            {
                Scene scene = SceneManager.GetSceneAt(sceneIndex);
                if (scene.isLoaded)
                    ScanScene(scene);
            }

            // Objects can persist outside SceneManager's loaded scene list in play mode.
            if (force || scanVersion == 1)
            {
                var all = UnityEngine.Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None);
                for (int i = 0; i < all.Length; i++)
                    TrackRenderer(all[i]);
            }

            staleRenderers.Clear();
            foreach (var pair in rendererCache)
            {
                if (pair.Value.ScanVersion == scanVersion)
                    continue;
                if (pair.Key != null && pair.Key.gameObject.scene.buildIndex == -1 &&
                    pair.Key.gameObject.scene.name == "DontDestroyOnLoad")
                    continue;

                scanDirtyBounds.Add(pair.Value.LastBounds);
                staleRenderers.Add(pair.Key);
            }
            for (int i = 0; i < staleRenderers.Count; i++)
                rendererCache.Remove(staleRenderers[i]);

            // Enumerate persistent objects after the cache walk to avoid changing the dictionary in place.
            foreach (var pair in rendererCache)
            {
                if (pair.Value.ScanVersion != scanVersion && pair.Key.enabled && pair.Key.gameObject.activeInHierarchy)
                    tracked.Add(pair.Value);
            }
        }

        private void ScanScene(Scene scene)
        {
            if (sceneRoots.Capacity < scene.rootCount)
                sceneRoots.Capacity = scene.rootCount;
            scene.GetRootGameObjects(sceneRoots);
            for (int i = 0; i < sceneRoots.Count; i++)
            {
                sceneRoots[i].GetComponentsInChildren(false, sceneMeshes);
                for (int j = 0; j < sceneMeshes.Count; j++)
                    TrackRenderer(sceneMeshes[j]);
            }
        }

        private void TrackRenderer(MeshRenderer renderer)
        {
            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy)
                return;
            if (!renderer.TryGetComponent(out MeshFilter meshFilter) || meshFilter.sharedMesh == null)
                return;

            bool cached = rendererCache.TryGetValue(renderer, out var item);
            if (cached && item.ScanVersion == scanVersion)
                return;

            renderer.GetSharedMaterials(sharedMaterialsTemp);
            bool anyOpaque = false;
            for (int s = 0; s < sharedMaterialsTemp.Count; s++)
            {
                var material = sharedMaterialsTemp[s];
                if (material != null && material.renderQueue < 2600)
                {
                    anyOpaque = true;
                    break;
                }
            }
            if (!anyOpaque)
                return;

            var mesh = meshFilter.sharedMesh;
            if (!cached)
            {
                item = new TrackedRenderer
                {
                    Renderer = renderer,
                    Mesh = mesh,
                    LastBounds = renderer.bounds,
                    LastMatrix = renderer.localToWorldMatrix
                };
                rendererCache.Add(renderer, item);
                scanDirtyBounds.Add(item.LastBounds);
            }
            else if (item.Mesh != mesh)
            {
                scanDirtyBounds.Add(item.LastBounds);
                item.Mesh = mesh;
                item.LastBounds = renderer.bounds;
                scanDirtyBounds.Add(item.LastBounds);
            }

            if (item.SubmeshBlocks == null || item.SubmeshBlocks.Length != sharedMaterialsTemp.Count)
                item.SubmeshBlocks = new MaterialPropertyBlock[sharedMaterialsTemp.Count];
            if (item.Materials == null || item.Materials.Length != sharedMaterialsTemp.Count)
            {
                item.Materials = new Material[sharedMaterialsTemp.Count];
                item.VoxelPasses = new int[sharedMaterialsTemp.Count];
            }
            for (int s = 0; s < sharedMaterialsTemp.Count; s++)
            {
                var material = sharedMaterialsTemp[s];
                item.Materials[s] = material;
                item.VoxelPasses[s] = material != null ? material.FindPass("WorldGiVoxelize") : -1;
                if (material == null || material.renderQueue >= 2600)
                {
                    item.SubmeshBlocks[s] = null;
                    continue;
                }

                var block = item.SubmeshBlocks[s] ??= new MaterialPropertyBlock();
                Texture tex = material.HasProperty(BaseMapId) ? material.GetTexture(BaseMapId)
                    : (material.HasProperty(MainTexId) ? material.GetTexture(MainTexId) : null);
                block.SetTexture(BaseMapId, tex != null ? tex : Texture2D.whiteTexture);
                int textureProperty = material.HasProperty(BaseMapId) ? BaseMapId : MainTexId;
                Vector2 scale = tex != null ? material.GetTextureScale(textureProperty) : Vector2.one;
                Vector2 offset = tex != null ? material.GetTextureOffset(textureProperty) : Vector2.zero;
                block.SetVector("_BaseMap_ST", new Vector4(scale.x, scale.y, offset.x, offset.y));
                block.SetFloat("_VoxelAlphaCutoff", material.IsKeywordEnabled("_ALPHATEST_ON") && material.HasProperty("_Cutoff")
                    ? material.GetFloat("_Cutoff") : 0f);

                Color col = material.HasProperty(BaseColorId) ? material.GetColor(BaseColorId)
                    : (material.HasProperty(ColorId) ? material.GetColor(ColorId) : Color.white);
                float metallic = material.HasProperty("_Metallic") ? material.GetFloat("_Metallic") : 0f;
                float smoothness = material.HasProperty("_Smoothness") ? material.GetFloat("_Smoothness") : 0f;
                bool metallicWorkflow = !material.HasProperty("_WorkflowMode") || material.GetFloat("_WorkflowMode") > 0.5f;
                block.SetColor(BaseColorId, col);
                block.SetFloat("_WorldGiMetalness", metallicWorkflow ? Mathf.Clamp01(metallic) : 0f);
                block.SetFloat("_WorldGiSmoothness", Mathf.Clamp01(smoothness));

                bool emissionEnabled = !material.shader.keywordSpace.FindKeyword("_EMISSION").isValid ||
                    material.IsKeywordEnabled("_EMISSION");
                Color emissive = material.HasProperty(EmissionColorId) && emissionEnabled
                    ? material.GetColor(EmissionColorId)
                    : Color.black;
                block.SetColor(EmissionColorId, emissive);
            }

            item.ScanVersion = scanVersion;
            tracked.Add(item);
        }

        public void CollectDirtyRegions(List<Bounds> outDirtyBounds)
        {
            RefreshSceneRenderersIfNeeded(false);
            WorldGiEditNotifier.DrainPendingEdits(outDirtyBounds);
            outDirtyBounds.AddRange(scanDirtyBounds);
            scanDirtyBounds.Clear();

            for (int i = tracked.Count - 1; i >= 0; i--)
            {
                var item = tracked[i];
                if (item.Renderer == null || !item.Renderer.enabled || !item.Renderer.gameObject.activeInHierarchy)
                {
                    outDirtyBounds.Add(item.LastBounds);
                    tracked.RemoveAt(i);
                    continue;
                }

                Matrix4x4 now = item.Renderer.localToWorldMatrix;
                if (now != item.LastMatrix)
                {
                    outDirtyBounds.Add(item.LastBounds);
                    Bounds currentBounds = item.Renderer.bounds;
                    outDirtyBounds.Add(currentBounds);
                    item.LastBounds = currentBounds;
                    item.LastMatrix = now;
                }
            }
        }

        public void VoxelizeRegion(
            CommandBuffer cmd,
            int level,
            Vector3 levelMinWS,
            float voxelSize,
            Vector3Int levelOrigin,
            Vector3 dirtyMinWS,
            Vector3 dirtyMaxWS,
            GraphicsBuffer voxelSamples)
        {
            if (!IsValid)
                return;

            RefreshSceneRenderersIfNeeded(false);
            if (tracked.Count == 0)
                return;

            EnsureDummyTarget();

            Bounds dirtyBox = new Bounds();
            dirtyBox.SetMinMax(dirtyMinWS, dirtyMaxWS);

            cmd.SetRenderTarget(dummyTarget);
            cmd.SetRandomWriteTarget(1, voxelSamples, false);

            cmd.SetGlobalVector(LevelMinAndSizeId, new Vector4(levelMinWS.x, levelMinWS.y, levelMinWS.z, voxelSize));
            cmd.SetGlobalVector(LevelOriginAndIdxId, new Vector4(levelOrigin.x, levelOrigin.y, levelOrigin.z, level));
            cmd.SetGlobalVector(DirtyMinId, dirtyMinWS);
            cmd.SetGlobalVector(DirtyMaxId, dirtyMaxWS);

            // Rasterize along 3 orthographic axes (Z, X, Y) for watertight coverage of arbitrary triangles.
            for (int axis = 0; axis < 3; axis++)
            {
                int height = axis == 2 ? WorldGiVoxelClipmap.ResXZ : WorldGiVoxelClipmap.ResY;
                cmd.SetViewport(new Rect(0, 0, WorldGiVoxelClipmap.ResXZ, height));
                cmd.SetGlobalInt(AxisId, axis);

                for (int i = 0; i < tracked.Count; i++)
                {
                    var item = tracked[i];
                    if (item.Renderer == null || !item.Renderer.enabled || item.Mesh == null)
                        continue;
                    if (!item.LastBounds.Intersects(dirtyBox))
                        continue;

                    Matrix4x4 l2w = item.Renderer.localToWorldMatrix;
                    int submeshCount = Mathf.Min(item.SubmeshBlocks.Length, item.Mesh.subMeshCount);
                    for (int s = 0; s < submeshCount; s++)
                    {
                        var block = item.SubmeshBlocks[s];
                        if (block == null)
                            continue;
                        int pass = item.VoxelPasses[s];
                        if (pass >= 0)
                            cmd.DrawRenderer(item.Renderer, item.Materials[s], s, pass);
                        else
                            cmd.DrawMesh(item.Mesh, l2w, voxelMaterial, s, 0, block);
                    }
                }
            }

            cmd.ClearRandomWriteTargets();
        }

        public void Dispose()
        {
            CoreUtils.Destroy(voxelMaterial);
            CoreUtils.Destroy(dummyTarget);
            dummyTarget = null;
            tracked.Clear();
        }
    }
}

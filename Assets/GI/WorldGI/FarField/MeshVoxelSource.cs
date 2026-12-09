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
            dummyTarget = new RenderTexture(128, 128, 0, GraphicsFormat.R8G8B8A8_UNorm)
            {
                name = "WorldGI_VoxelizeDummy128",
                hideFlags = HideFlags.HideAndDontSave
            };
            dummyTarget.Create();
        }

        public void RefreshSceneRenderersIfNeeded(bool force = false)
        {
            var activeScene = SceneManager.GetActiveScene();
            if (WorldGiEditNotifier.ConsumeRenderersDirty())
                force = true;
            if (!force && activeScene.handle == lastSceneHandle && Time.frameCount - lastScanFrame < 120 && tracked.Count > 0)
                return;

            lastSceneHandle = activeScene.handle;
            lastScanFrame = Time.frameCount;
            tracked.Clear();

            var all = UnityEngine.Object.FindObjectsOfType<MeshRenderer>(false);
            for (int i = 0; i < all.Length; i++)
            {
                var r = all[i];
                if (!r.enabled || !r.gameObject.activeInHierarchy)
                    continue;
                if (WorldGiEditNotifier.ActiveChunkProvider != null && r.GetComponent<WorldGiChunkMeshTag>() != null)
                    continue;
                if (!r.TryGetComponent(out MeshFilter mf) || mf.sharedMesh == null)
                    continue;

                r.GetSharedMaterials(sharedMaterialsTemp);
                if (sharedMaterialsTemp.Count == 0)
                    continue;

                // Skip transparent / sky / overlay renderers.
                bool anyOpaque = false;
                var blocks = new MaterialPropertyBlock[sharedMaterialsTemp.Count];
                for (int s = 0; s < sharedMaterialsTemp.Count; s++)
                {
                    var mat = sharedMaterialsTemp[s];
                    if (mat == null || mat.renderQueue >= 2600)
                        continue;

                    anyOpaque = true;
                    var mpb = new MaterialPropertyBlock();
                    Texture tex = mat.HasProperty(BaseMapId) ? mat.GetTexture(BaseMapId)
                        : (mat.HasProperty(MainTexId) ? mat.GetTexture(MainTexId) : null);
                    mpb.SetTexture(BaseMapId, tex != null ? tex : Texture2D.whiteTexture);

                    Color col = mat.HasProperty(BaseColorId) ? mat.GetColor(BaseColorId)
                        : (mat.HasProperty(ColorId) ? mat.GetColor(ColorId) : Color.white);
                    mpb.SetColor(BaseColorId, col);

                    Color emissive = (mat.HasProperty(EmissionColorId) && mat.IsKeywordEnabled("_EMISSION"))
                        ? mat.GetColor(EmissionColorId)
                        : Color.black;
                    mpb.SetColor(EmissionColorId, emissive);
                    blocks[s] = mpb;
                }

                if (!anyOpaque)
                    continue;

                tracked.Add(new TrackedRenderer
                {
                    Renderer = r,
                    Mesh = mf.sharedMesh,
                    LastBounds = r.bounds,
                    LastMatrix = r.localToWorldMatrix,
                    SubmeshBlocks = blocks
                });
            }
        }

        public void CollectDirtyRegions(List<Bounds> outDirtyBounds)
        {
            RefreshSceneRenderersIfNeeded(false);
            WorldGiEditNotifier.DrainPendingEdits(outDirtyBounds);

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
            RenderTexture albedoOpacityTex,
            RenderTexture emissiveTex,
            RenderTexture normalMaskTex)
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
            cmd.SetViewport(new Rect(0, 0, 64, 64));
            cmd.SetRandomWriteTarget(1, albedoOpacityTex);
            cmd.SetRandomWriteTarget(2, emissiveTex);
            cmd.SetRandomWriteTarget(3, normalMaskTex);

            cmd.SetGlobalVector(LevelMinAndSizeId, new Vector4(levelMinWS.x, levelMinWS.y, levelMinWS.z, voxelSize));
            cmd.SetGlobalVector(LevelOriginAndIdxId, new Vector4(levelOrigin.x, levelOrigin.y, levelOrigin.z, level));
            cmd.SetGlobalVector(DirtyMinId, dirtyMinWS);
            cmd.SetGlobalVector(DirtyMaxId, dirtyMaxWS);

            // Rasterize along 3 orthographic axes (Z, X, Y) for watertight coverage of arbitrary triangles.
            for (int axis = 0; axis < 3; axis++)
            {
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

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.Lighting
{
    // Nanite-style GPU-driven geometry for static LtcAreaLit meshes: meshlets of up to 128 triangles,
    // per-cluster frustum / normal-cone / hierarchical-Z occlusion culling on the GPU, and one indirect draw
    // per material. Source renderers remain as shadow-only casters (shadow maps and the GI scene still use them).
    // Not included: continuous cluster LOD (simplification DAG), visibility buffer and software rasterisation.
    [ExecuteAlways, DisallowMultipleComponent]
    public sealed class ClusterRenderer : MonoBehaviour
    {
        private const int ClusterTriangles = 128;
        private const string SourceShader = "Collection/LTC Area Lit";

        [Tooltip("Hierarchy to convert; empty uses this object.")]
        public Transform root;
        public bool occlusionCulling = true;
        public bool coneCulling = true;
        [Tooltip("Also run outside Play mode (source renderers are switched to shadow-only until disabled).")]
        public bool runInEditMode;

        [StructLayout(LayoutKind.Sequential)]
        private struct ClusterData
        {
            public uint triangleStart, triangleCount, vertexBase, pad;
            public Vector4 sphere, cone;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ClusterItem
        {
            public uint cluster, instance, bucket, pad;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ClusterInstance
        {
            public Matrix4x4 localToWorld, normalToWorld;
        }

        private sealed class MeshClusters
        {
            public int vertexBase;
            public List<int>[] clustersPerSubmesh;
        }

        private sealed class Bucket
        {
            public Material material;
            public MaterialPropertyBlock properties;
            public int layer;
            public uint baseIndex, capacity;
        }

        private sealed class Hzb
        {
            public RenderTexture texture;
            public Matrix4x4 viewProjection;
            public Vector3 position;
            public int mips;
            public bool valid;
        }

        private static readonly List<ClusterRenderer> Active = new List<ClusterRenderer>();
        private static readonly int DiffuseFullId = Shader.PropertyToID("_DynamicGIDiffuseFull");
        private static readonly int SpecularFullId = Shader.PropertyToID("_DynamicGISpecularFull");
        private static readonly int IntensityId = Shader.PropertyToID("_DynamicGIIntensity");
        private static readonly int OnlyId = Shader.PropertyToID("_DynamicGIOnly");
        private static readonly int EnabledId = Shader.PropertyToID("_DynamicGIEnabled");
        private static RenderTexture giDiffuse, giSpecular;
        private static float giIntensity, giOnly;
        private static Camera giCamera;

        // Indirect draws resolve their resources when they are submitted (beginCameraRendering), before the GI pass
        // runs, so the GI inputs are bound explicitly. (The original failure — clusters with zero or garbage GI —
        // came from the DYNAMIC_GI_ON keyword being toggled inside the frame, after submission.)
        // GI is not running for this camera: clusters fall back to URP's ambient like the regular renderers.
        internal static void ClearGiInputs(Camera camera)
        {
            if (giCamera == camera)
                giCamera = null;
        }

        internal static void SetGiInputs(Camera camera, RenderTexture diffuse, RenderTexture specular, float intensity, bool indirectOnly)
        {
            giCamera = camera;
            giDiffuse = diffuse;
            giSpecular = specular;
            giIntensity = intensity;
            giOnly = indirectOnly ? 1f : 0f;
        }
        private readonly List<Bucket> buckets = new List<Bucket>();
        private readonly List<(MeshRenderer renderer, ShadowCastingMode mode)> sources = new List<(MeshRenderer, ShadowCastingMode)>();
        private readonly Dictionary<Camera, Hzb> pyramids = new Dictionary<Camera, Hzb>();
        private readonly Plane[] planes = new Plane[6];
        private readonly Vector4[] frustum = new Vector4[6];
        private GraphicsBuffer clusters, items, instances, triangles, positions, normals, tangents, uvs, visible, bucketRanges, counts, args;
        private ComputeShader cull;
        private Shader shader;
        private int resetKernel, cullKernel, copyKernel, reduceKernel, itemCount;
        private Bounds worldBounds;
        private CommandBuffer commands;

        public int ClusterCount { get; private set; }
        public int ItemCount => itemCount;
        public int BucketCount => buckets.Count;
        public int ConvertedRenderers => sources.Count;

        private bool ShouldRun => Application.isPlaying || runInEditMode;

        private void OnEnable()
        {
            if (!ShouldRun || !SystemInfo.supportsComputeShaders)
                return;
            shader = Shader.Find("Collection/Cluster Lit");
            cull = Resources.Load<ComputeShader>("ClusterCull");
            if (!shader || !cull)
            {
                Debug.LogError("ClusterRenderer: Cluster Lit shader or ClusterCull compute shader is missing.");
                return;
            }
            resetKernel = cull.FindKernel("ResetArgs");
            cullKernel = cull.FindKernel("Cull");
            copyKernel = cull.FindKernel("HzbCopy");
            reduceKernel = cull.FindKernel("HzbReduce");
            commands = new CommandBuffer { name = "Cluster culling" };
            if (!Build())
            {
                Release();
                return;
            }
            Active.Add(this);
            RenderPipelineManager.beginCameraRendering += OnBeginCamera;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
            Active.Remove(this);
            Release();
        }

        private static uint Morton(Vector3 p)
        {
            uint Spread(uint v)
            {
                v &= 0x3FF;
                v = (v | (v << 16)) & 0x030000FF;
                v = (v | (v << 8)) & 0x0300F00F;
                v = (v | (v << 4)) & 0x030C30C3;
                v = (v | (v << 2)) & 0x09249249;
                return v;
            }
            return Spread((uint)(p.x * 1023f)) | (Spread((uint)(p.y * 1023f)) << 1) | (Spread((uint)(p.z * 1023f)) << 2);
        }

        private bool Build()
        {
            var scope = root ? root : transform;
            var meshClusters = new Dictionary<Mesh, MeshClusters>();
            var clusterList = new List<ClusterData>();
            var triangleList = new List<int>();
            var positionList = new List<Vector3>();
            var normalList = new List<Vector3>();
            var tangentList = new List<Vector4>();
            var uvList = new List<Vector2>();
            var instanceList = new List<ClusterInstance>();
            var itemsPerBucket = new List<List<ClusterItem>>();
            var bucketOf = new Dictionary<Material, int>();
            var meshPositions = new List<Vector3>();
            var meshNormals = new List<Vector3>();
            var meshTangents = new List<Vector4>();
            var meshUvs = new List<Vector2>();
            var indices = new List<int>();
            var materials = new List<Material>();
            bool hasBounds = false;

            foreach (var renderer in scope.GetComponentsInChildren<MeshRenderer>())
            {
                if (!renderer.enabled || (renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 0xFFFE) ||
                    renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly ||
                    !renderer.TryGetComponent(out MeshFilter filter) || !filter.sharedMesh || !filter.sharedMesh.isReadable)
                    continue;
                var mesh = filter.sharedMesh;
                renderer.GetSharedMaterials(materials);
                bool supported = materials.Count >= mesh.subMeshCount;
                for (int i = 0; i < mesh.subMeshCount && supported; i++)
                    supported = materials[i] && materials[i].shader && materials[i].shader.name == SourceShader &&
                                materials[i].renderQueue <= (int)RenderQueue.GeometryLast &&
                                mesh.GetTopology(i) == MeshTopology.Triangles;
                if (!supported)
                    continue;

                if (!meshClusters.TryGetValue(mesh, out var entry))
                {
                    entry = new MeshClusters { vertexBase = positionList.Count, clustersPerSubmesh = new List<int>[mesh.subMeshCount] };
                    mesh.GetVertices(meshPositions);
                    mesh.GetNormals(meshNormals);
                    mesh.GetTangents(meshTangents);
                    mesh.GetUVs(0, meshUvs);
                    int count = meshPositions.Count;
                    positionList.AddRange(meshPositions);
                    for (int v = 0; v < count; v++)
                    {
                        normalList.Add(v < meshNormals.Count ? meshNormals[v] : Vector3.up);
                        tangentList.Add(v < meshTangents.Count ? meshTangents[v] : new Vector4(1, 0, 0, 1));
                        uvList.Add(v < meshUvs.Count ? meshUvs[v] : Vector2.zero);
                    }
                    var bounds = mesh.bounds;
                    Vector3 size = Vector3.Max(bounds.size, Vector3.one * 1e-5f);
                    for (int sub = 0; sub < mesh.subMeshCount; sub++)
                    {
                        mesh.GetTriangles(indices, sub);
                        int triangleCount = indices.Count / 3;
                        var keys = new uint[triangleCount];
                        var order = new int[triangleCount];
                        for (int t = 0; t < triangleCount; t++)
                        {
                            Vector3 centroid = (meshPositions[indices[t * 3]] + meshPositions[indices[t * 3 + 1]] + meshPositions[indices[t * 3 + 2]]) / 3f;
                            Vector3 normalized = Vector3.Scale(centroid - bounds.min, new Vector3(1f / size.x, 1f / size.y, 1f / size.z));
                            keys[t] = Morton(Vector3.Min(Vector3.one, Vector3.Max(Vector3.zero, normalized)));
                            order[t] = t;
                        }
                        Array.Sort(keys, order);
                        var list = new List<int>();
                        for (int first = 0; first < triangleCount; first += ClusterTriangles)
                        {
                            int n = Mathf.Min(ClusterTriangles, triangleCount - first);
                            var data = new ClusterData { triangleStart = (uint)(triangleList.Count / 3), triangleCount = (uint)n, vertexBase = (uint)entry.vertexBase };
                            Vector3 min = Vector3.one * float.PositiveInfinity, max = -min, axis = Vector3.zero;
                            var faceNormals = new Vector3[n];
                            for (int k = 0; k < n; k++)
                            {
                                int t = order[first + k];
                                int a = indices[t * 3], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
                                triangleList.Add(a);
                                triangleList.Add(b);
                                triangleList.Add(c);
                                Vector3 pa = meshPositions[a], pb = meshPositions[b], pc = meshPositions[c];
                                min = Vector3.Min(min, Vector3.Min(pa, Vector3.Min(pb, pc)));
                                max = Vector3.Max(max, Vector3.Max(pa, Vector3.Max(pb, pc)));
                                faceNormals[k] = Vector3.Cross(pb - pa, pc - pa).normalized;
                                axis += faceNormals[k];
                            }
                            Vector3 center = (min + max) * 0.5f;
                            float radius = 0f;
                            for (int k = 0; k < n; k++)
                            {
                                int t = order[first + k];
                                for (int corner = 0; corner < 3; corner++)
                                    radius = Mathf.Max(radius, (meshPositions[indices[t * 3 + corner]] - center).magnitude);
                            }
                            data.sphere = new Vector4(center.x, center.y, center.z, radius);
                            // Normal cone: disabled (w = 2) when the triangles span more than a hemisphere.
                            float cutoff = 2f;
                            if (axis.sqrMagnitude > 1e-8f)
                            {
                                axis.Normalize();
                                float minDot = 1f;
                                for (int k = 0; k < n; k++)
                                    if (faceNormals[k].sqrMagnitude > 0.5f)
                                        minDot = Mathf.Min(minDot, Vector3.Dot(axis, faceNormals[k]));
                                if (minDot > 0.1f)
                                    cutoff = Mathf.Sqrt(1f - minDot * minDot);
                            }
                            data.cone = new Vector4(axis.x, axis.y, axis.z, cutoff);
                            list.Add(clusterList.Count);
                            clusterList.Add(data);
                        }
                        entry.clustersPerSubmesh[sub] = list;
                    }
                    meshClusters.Add(mesh, entry);
                }

                var matrix = renderer.transform.localToWorldMatrix;
                var normalMatrix = matrix.inverse.transpose;
                normalMatrix.m30 = normalMatrix.m31 = normalMatrix.m32 = 0f;
                normalMatrix.m03 = normalMatrix.m13 = normalMatrix.m23 = 0f;
                normalMatrix.m33 = Mathf.Sign(matrix.determinant);
                int instanceIndex = instanceList.Count;
                instanceList.Add(new ClusterInstance { localToWorld = matrix, normalToWorld = normalMatrix });
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                {
                    var material = materials[sub];
                    if (!bucketOf.TryGetValue(material, out int bucket))
                    {
                        bucket = buckets.Count;
                        bucketOf.Add(material, bucket);
                        var copy = new Material(material) { name = material.name + " (Cluster)", hideFlags = HideFlags.HideAndDontSave };
                        copy.shader = shader;
                        foreach (var keyword in material.shaderKeywords)
                            copy.EnableKeyword(keyword);
                        buckets.Add(new Bucket { material = copy, properties = new MaterialPropertyBlock(), layer = renderer.gameObject.layer });
                        itemsPerBucket.Add(new List<ClusterItem>());
                    }
                    foreach (int cluster in entry.clustersPerSubmesh[sub])
                        itemsPerBucket[bucket].Add(new ClusterItem { cluster = (uint)cluster, instance = (uint)instanceIndex, bucket = (uint)bucket });
                }
                if (hasBounds)
                    worldBounds.Encapsulate(renderer.bounds);
                else
                {
                    worldBounds = renderer.bounds;
                    hasBounds = true;
                }
                sources.Add((renderer, renderer.shadowCastingMode));
            }

            if (clusterList.Count == 0)
                return false;
            var allItems = new List<ClusterItem>();
            var ranges = new uint[buckets.Count * 2];
            for (int b = 0; b < buckets.Count; b++)
            {
                buckets[b].baseIndex = (uint)allItems.Count;
                buckets[b].capacity = (uint)itemsPerBucket[b].Count;
                ranges[b * 2] = buckets[b].baseIndex;
                ranges[b * 2 + 1] = buckets[b].capacity;
                allItems.AddRange(itemsPerBucket[b]);
            }
            itemCount = allItems.Count;
            ClusterCount = clusterList.Count;
            clusters = Upload(clusterList.ToArray());
            items = Upload(allItems.ToArray());
            instances = Upload(instanceList.ToArray());
            triangles = new GraphicsBuffer(GraphicsBuffer.Target.Structured, triangleList.Count / 3, 12);
            triangles.SetData(triangleList);
            positions = Upload(positionList.ToArray());
            normals = Upload(normalList.ToArray());
            tangents = Upload(tangentList.ToArray());
            uvs = Upload(uvList.ToArray());
            visible = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, itemCount), 4);
            bucketRanges = new GraphicsBuffer(GraphicsBuffer.Target.Structured, buckets.Count, 8);
            bucketRanges.SetData(ranges);
            counts = new GraphicsBuffer(GraphicsBuffer.Target.Structured | GraphicsBuffer.Target.CopySource, buckets.Count * 4, 4);
            args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.CopyDestination, buckets.Count * 4, 4);
            worldBounds.Expand(1f);

            foreach (var bucket in buckets)
            {
                var p = bucket.properties;
                p.SetBuffer("_Clusters", clusters);
                p.SetBuffer("_ClusterItems", items);
                p.SetBuffer("_ClusterInstances", instances);
                p.SetBuffer("_ClusterTriangles", triangles);
                p.SetBuffer("_ClusterPositions", positions);
                p.SetBuffer("_ClusterNormals", normals);
                p.SetBuffer("_ClusterTangents", tangents);
                p.SetBuffer("_ClusterUVs", uvs);
                p.SetBuffer("_ClusterVisible", visible);
                p.SetFloat("_ClusterVisibleBase", bucket.baseIndex); // exact for indices below 2^24
            }
            // The cluster path draws the main view; the originals keep casting shadows.
            foreach (var (renderer, _) in sources)
                renderer.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            return true;
        }

        private static GraphicsBuffer Upload<T>(T[] values) where T : struct
        {
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, values.Length), Marshal.SizeOf<T>());
            if (values.Length > 0)
                buffer.SetData(values);
            return buffer;
        }

        private void OnBeginCamera(ScriptableRenderContext context, Camera camera)
        {
            if (clusters == null || (camera.cameraType != CameraType.Game && camera.cameraType != CameraType.SceneView))
                return;
            GeometryUtility.CalculateFrustumPlanes(camera, planes);
            for (int i = 0; i < 6; i++)
                frustum[i] = new Vector4(planes[i].normal.x, planes[i].normal.y, planes[i].normal.z, planes[i].distance);

            commands.Clear();
            commands.SetComputeIntParam(cull, "_ClusterBucketCount", buckets.Count);
            commands.SetComputeIntParam(cull, "_ClusterItemCount", itemCount);
            commands.SetComputeBufferParam(cull, resetKernel, "_ClusterArgs", counts);
            commands.DispatchCompute(cull, resetKernel, (buckets.Count + 63) / 64, 1, 1);

            pyramids.TryGetValue(camera, out var hzb);
            // A large jump invalidates the previous frame's occluders.
            bool useHzb = occlusionCulling && hzb != null && hzb.valid &&
                          Vector3.Distance(hzb.position, camera.transform.position) < 1f;
            commands.SetComputeVectorArrayParam(cull, "_ClusterFrustum", frustum);
            commands.SetComputeVectorParam(cull, "_ClusterCameraPosition", camera.transform.position);
            commands.SetComputeIntParam(cull, "_ClusterConeCulling", coneCulling ? 1 : 0);
            commands.SetComputeBufferParam(cull, cullKernel, "_ClusterArgs", counts);
            commands.SetComputeBufferParam(cull, cullKernel, "_ClusterVisibleWrite", visible);
            commands.SetComputeBufferParam(cull, cullKernel, "_ClusterBuckets", bucketRanges);
            commands.SetComputeBufferParam(cull, cullKernel, "_Clusters", clusters);
            commands.SetComputeBufferParam(cull, cullKernel, "_ClusterItems", items);
            commands.SetComputeBufferParam(cull, cullKernel, "_ClusterInstances", instances);
            if (useHzb)
            {
                commands.SetComputeTextureParam(cull, cullKernel, "_ClusterHzb", hzb.texture);
                commands.SetComputeMatrixParam(cull, "_ClusterHzbViewProjection", hzb.viewProjection);
                commands.SetComputeVectorParam(cull, "_ClusterHzbSize", new Vector4(hzb.texture.width, hzb.texture.height, hzb.mips, 1f));
            }
            else
            {
                commands.SetComputeTextureParam(cull, cullKernel, "_ClusterHzb", Texture2D.blackTexture);
                commands.SetComputeVectorParam(cull, "_ClusterHzbSize", Vector4.zero);
            }
            commands.DispatchCompute(cull, cullKernel, (itemCount + 63) / 64, 1, 1);
            commands.CopyBuffer(counts, args);
            context.ExecuteCommandBuffer(commands);

            Texture diffuse = giDiffuse ? giDiffuse : Texture2D.blackTexture;
            Texture specular = giSpecular ? giSpecular : Texture2D.blackTexture;
            for (int b = 0; b < buckets.Count; b++)
            {
                var bucket = buckets[b];
                bucket.properties.SetTexture(DiffuseFullId, diffuse);
                bucket.properties.SetTexture(SpecularFullId, specular);
                bucket.properties.SetFloat(IntensityId, giDiffuse ? giIntensity : 0f);
                bucket.properties.SetFloat(OnlyId, giOnly);
                bucket.properties.SetFloat(EnabledId, giDiffuse && camera == giCamera ? 1f : 0f);
                var parameters = new RenderParams(bucket.material)
                {
                    camera = camera,
                    layer = bucket.layer,
                    matProps = bucket.properties,
                    worldBounds = worldBounds,
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = true
                };
                Graphics.RenderPrimitivesIndirect(parameters, MeshTopology.Triangles, args, 1, b);
            }
        }

        // Called by the GI pass once this frame's depth exists: builds the occlusion pyramid for the next frame.
        internal static void NotifyDepthReady(CommandBuffer commands, Camera camera, int width, int height, Matrix4x4 viewProjection)
        {
            foreach (var renderer in Active)
                renderer.BuildPyramid(commands, camera, width, height, viewProjection);
        }

        private void BuildPyramid(CommandBuffer target, Camera camera, int width, int height, Matrix4x4 viewProjection)
        {
            if (!occlusionCulling || cull == null)
                return;
            int w = Mathf.Max(1, (width + 1) / 2), h = Mathf.Max(1, (height + 1) / 2);
            if (!pyramids.TryGetValue(camera, out var hzb))
                pyramids[camera] = hzb = new Hzb();
            if (!hzb.texture || hzb.texture.width != w || hzb.texture.height != h)
            {
                if (hzb.texture)
                    CoreUtils.Destroy(hzb.texture);
                hzb.mips = Mathf.Max(1, Mathf.FloorToInt(Mathf.Log(Mathf.Max(w, h), 2)) + 1);
                hzb.texture = new RenderTexture(new RenderTextureDescriptor(w, h, RenderTextureFormat.RFloat, 0, hzb.mips)
                {
                    useMipMap = true,
                    autoGenerateMips = false,
                    enableRandomWrite = true
                })
                {
                    name = "Cluster HZB",
                    filterMode = FilterMode.Point,
                    hideFlags = HideFlags.HideAndDontSave
                };
                hzb.texture.Create();
            }
            // _CameraDepthTexture is bound globally by URP at this point.
            target.SetComputeVectorParam(cull, "_ClusterHzbSize", new Vector4(w, h, hzb.mips, 1f));
            target.SetComputeIntParams(cull, "_ClusterHzbSourceSize", width, height);
            target.SetComputeTextureParam(cull, copyKernel, "_ClusterHzbWrite", hzb.texture, 0);
            target.DispatchCompute(cull, copyKernel, (w + 7) / 8, (h + 7) / 8, 1);
            int sw = w, sh = h;
            for (int mip = 1; mip < hzb.mips; mip++)
            {
                int mw = Mathf.Max(1, sw / 2), mh = Mathf.Max(1, sh / 2);
                target.SetComputeIntParams(cull, "_ClusterHzbSourceSize", sw, sh);
                target.SetComputeTextureParam(cull, reduceKernel, "_ClusterHzbSource", hzb.texture, mip - 1);
                target.SetComputeTextureParam(cull, reduceKernel, "_ClusterHzbWrite", hzb.texture, mip);
                target.DispatchCompute(cull, reduceKernel, (mw + 7) / 8, (mh + 7) / 8, 1);
                sw = mw;
                sh = mh;
            }
            hzb.viewProjection = viewProjection;
            hzb.position = camera.transform.position;
            hzb.valid = true;
        }

        // Synchronous readback of how many clusters passed culling last frame (diagnostics only).
        public int ReadVisibleClusters()
        {
            if (counts == null)
                return 0;
            var data = new uint[buckets.Count * 4];
            counts.GetData(data);
            int total = 0;
            for (int b = 0; b < buckets.Count; b++)
                total += (int)Mathf.Min(data[b * 4 + 1], buckets[b].capacity);
            return total;
        }

        private void Release()
        {
            foreach (var (renderer, mode) in sources)
                if (renderer)
                    renderer.shadowCastingMode = mode;
            sources.Clear();
            foreach (var bucket in buckets)
                CoreUtils.Destroy(bucket.material);
            buckets.Clear();
            foreach (var hzb in pyramids.Values)
                if (hzb.texture)
                    CoreUtils.Destroy(hzb.texture);
            pyramids.Clear();
            foreach (var buffer in new[] { clusters, items, instances, triangles, positions, normals, tangents, uvs, visible, bucketRanges, counts, args })
                buffer?.Dispose();
            clusters = items = instances = triangles = positions = normals = tangents = uvs = visible = bucketRanges = counts = args = null;
            commands?.Release();
            commands = null;
            itemCount = 0;
            ClusterCount = 0;
        }
    }
}

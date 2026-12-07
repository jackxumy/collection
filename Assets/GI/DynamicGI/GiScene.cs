using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Collection.Lighting
{
    // Two-level ray tracing scene: one bottom-level BVH per mesh (local space, shared by all instances) and a
    // top-level BVH over instances. Moving objects only rebuilds the instance table and the top level.
    internal sealed class GiScene : IDisposable
    {
        private const int MaxLights = 32;
        private const int TextureSize = 64;

        [StructLayout(LayoutKind.Sequential)]
        private struct EmissiveTriangle
        {
            public Vector4 vertex, edge1, edge2, radiance;
        }
        internal const float MinimumVolumeInstanceSize = 0.3f;

        [StructLayout(LayoutKind.Sequential)]
        private struct Triangle
        {
            public Vector4 a, edge1, edge2, uv01, uv2; // a.w: submesh slot
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Instance
        {
            public Vector4 worldToLocal0, worldToLocal1, worldToLocal2;
            public Vector4 localToWorld0, localToWorld1, localToWorld2;
            public int nodeStart, nodeEnd, materialBase, triangleStart;
            public int triangleCount, volumeExcluded, pad1, pad2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Surface
        {
            public Vector4 diffuse, emission, uvTransform, properties;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Source
        {
            public Vector4 position, direction, radiance, right, up;
        }

        internal readonly struct MovedMesh
        {
            internal readonly MeshRenderer Renderer;
            internal readonly Matrix4x4 PreviousMatrix;
            internal readonly Bounds PreviousBounds, CurrentBounds;
            internal readonly Material[] Materials;

            internal MovedMesh(MeshRenderer renderer, Matrix4x4 previousMatrix, Bounds previousBounds,
                Bounds currentBounds, Material[] materials)
            {
                Renderer = renderer;
                PreviousMatrix = previousMatrix;
                PreviousBounds = previousBounds;
                CurrentBounds = currentBounds;
                Materials = materials;
            }
        }

        private struct MeshInstance
        {
            public MeshRenderer renderer;
            public Mesh mesh;
            public Matrix4x4 matrix;
            public Bounds bounds;
            public Material[] materials;
        }

        private sealed class Blas
        {
            public Triangle[] triangles;
            public GiBvhBuilder.Node[] nodes;
            public Bounds bounds;
            public int triangleOffset, nodeOffset; // placement in the concatenated buffers
        }

        private sealed class RootMembers
        {
            internal GameObject root;
            internal int sceneHandle;
            internal readonly List<MeshFilter> meshes = new List<MeshFilter>();
            internal readonly List<Light> lights = new List<Light>();
            internal readonly List<LtcAreaLight> areas = new List<LtcAreaLight>();
        }

        private sealed class Partition
        {
            internal readonly List<RootMembers> members = new List<RootMembers>();
            internal int seen, version;
        }

        private readonly Dictionary<int, Partition> partitions = new Dictionary<int, Partition>();
        private readonly List<int> expired = new List<int>();
        private readonly List<RootMembers> members = new List<RootMembers>();
        private int epoch;
        internal bool CacheMembership;
        internal int MembershipVersion { get; private set; }
        internal void RefreshScene(Scene scene) => partitions.Remove(scene.handle);

        private readonly List<GameObject> sceneRoots = new List<GameObject>();
        internal int LoadedSceneCount { get; private set; }
        internal float CollectionMilliseconds { get; private set; }
        private readonly List<GameObject> roots = new List<GameObject>();
        private readonly List<MeshInstance> instances = new List<MeshInstance>();
        private readonly List<MeshInstance> current = new List<MeshInstance>();
        private readonly List<MovedMesh> movedMeshes = new List<MovedMesh>();
        internal IReadOnlyList<MovedMesh> MovedMeshes => movedMeshes;
        private readonly List<Material> shared = new List<Material>();
        private readonly List<EmissiveTriangle> emitters = new List<EmissiveTriangle>();
        private readonly List<int> emissiveInstances = new List<int>();
        private readonly Source[] lightData = new Source[MaxLights];
        private readonly Dictionary<Mesh, Blas> blasCache = new Dictionary<Mesh, Blas>();
        private readonly List<Blas> instanceBlas = new List<Blas>();
        private readonly List<int> instanceMaterialBase = new List<int>();
        private GraphicsBuffer triangles, nodes, materials, sources, instanceBuffer, tlasBuffer, instanceMaterials, instanceOffsets;
        private readonly List<Vector3> instanceMins = new List<Vector3>(), instanceMaxes = new List<Vector3>();
        private readonly List<Vector3> instanceCenters = new List<Vector3>();
        private readonly List<int> activeInstanceIds = new List<int>();
        private readonly List<Instance> instanceRecords = new List<Instance>();
        private int[] builtInstanceIds, topLevelOrder;
        private Vector3[] builtInstanceCenters, builtInstanceSizes;
        private GiBvhBuilder.Node[] topLevelNodes;
        private Instance[] orderedInstances;

        private RenderTexture albedoAtlas;
        private GraphicsBuffer emitterBuffer;
        internal GraphicsBuffer Emitters => emitterBuffer;
        internal int EmitterCount => emitters.Count;
        private int activeLights;
        private bool dirty = true;
        internal int Revision { get; private set; }          // structure: meshes, materials, membership
        internal int TransformRevision { get; private set; } // instance transforms only
        internal int GeometryVersion => unchecked(Revision * 100003 + TransformRevision);
        internal int LightingRevision { get; private set; }
        internal float BuildMilliseconds { get; private set; }
        internal float InstanceUpdateMilliseconds { get; private set; }
        internal bool LastInstanceUpdateRefit { get; private set; }
        internal int TriangleCount { get; private set; }      // sum over instances (what the voxelizer walks)
        internal int UniqueTriangleCount { get; private set; } // stored once per mesh
        internal int InstanceCount { get; private set; }
        internal GraphicsBuffer Triangles => triangles;
        internal RenderTexture Albedo => albedoAtlas;
        internal GraphicsBuffer Surfaces => materials;
        internal GraphicsBuffer Lights => sources;
        internal GraphicsBuffer Nodes => nodes;
        internal GraphicsBuffer Instances => instanceBuffer;
        internal GraphicsBuffer Tlas => tlasBuffer;
        internal GraphicsBuffer InstanceMaterials => instanceMaterials;
        internal GraphicsBuffer InstanceTriangleOffsets => instanceOffsets;
        internal int ActiveLights => activeLights;
        internal Texture SkyCube { get; private set; }
        internal Vector4 SkyDecode { get; private set; }
        internal float SkyWeight { get; private set; }
        internal Color FlatSky { get; private set; }

        internal void Invalidate()
        {
            dirty = true;
            partitions.Clear();
            blasCache.Clear();
        }

        internal void BindGeometry(CommandBuffer commands)
        {
            commands.SetGlobalBuffer("_DynamicGITriangles", triangles);
            commands.SetGlobalBuffer("_DynamicGINodes", nodes);
            commands.SetGlobalBuffer("_DynamicGIInstances", instanceBuffer);
            commands.SetGlobalBuffer("_DynamicGITlas", tlasBuffer);
            commands.SetGlobalBuffer("_DynamicGIInstanceMaterials", instanceMaterials);
            commands.SetGlobalBuffer("_DynamicGISurfaces", materials);
            commands.SetGlobalBuffer("_DynamicGILights", sources);
            commands.SetGlobalTexture("_DynamicGIAlbedo", albedoAtlas);
            commands.SetGlobalInt("_DynamicGISurfaceCount", materials.count);
        }

        internal bool Bind(CommandBuffer commands, Camera camera, bool reference)
        {
            if (!camera.gameObject.scene.IsValid())
                return false;
            movedMeshes.Clear();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            using (collectMarker.Auto())
                CollectMeshes(camera.gameObject.scene, camera.cullingMask);
            CollectionMilliseconds = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - start) *
                1000.0 / System.Diagnostics.Stopwatch.Frequency);
            if (dirty || StructureChanged())
                RebuildStructure();
            else if (TransformsChanged())
                UpdateInstances(!reference);
            if (tlasBuffer == null)
            {
                activeLights = 0;
                return false;
            }

            int lightCount = GatherLights();
            activeLights = lightCount;
            if (lightCount > 0)
                sources.SetData(lightData, 0, 0, lightCount);
            BindGeometry(commands);
            commands.SetGlobalInt("_DynamicGILightCount", lightCount);
            Color sky = RenderSettings.ambientMode == AmbientMode.Flat ? RenderSettings.ambientLight :
                Color.Lerp(RenderSettings.ambientSkyColor, RenderSettings.ambientEquatorColor, 0.25f);
            sky = sky.linear * RenderSettings.ambientIntensity;
            commands.SetGlobalVector("_DynamicGISky", sky);
            Texture skyCube = null;
            int skyRevision = 0;
            Vector4 skyDecode = ReflectionProbe.defaultTextureHDRDecodeValues;
            if (RenderSettings.ambientMode == AmbientMode.Skybox && RenderSettings.skybox)
            {
                skyCube = ReflectionProbe.defaultTexture;
                if (!camera.TryGetComponent(out Water.SkyEnvironment environment))
                {
                    foreach (var root in roots)
                        if (root.TryGetComponent(out environment))
                            break;
                }
                if (environment && environment.CapturedAtmosphere is RenderTexture atmosphereCube)
                {
                    skyCube = atmosphereCube;
                    skyRevision = environment.SkyCaptureRevision;
                    skyDecode = new Vector4(1f, 1f, 0f, 0f);
                }
            }
            commands.SetGlobalFloat("_DynamicGISkyCubeWeight", skyCube ? RenderSettings.ambientIntensity : 0f);
            SkyCube = skyCube;
            SkyDecode = skyDecode;
            SkyWeight = skyCube ? RenderSettings.ambientIntensity : 0f;
            FlatSky = sky;
            if (skyCube)
            {
                commands.SetGlobalTexture("_DynamicGISkyCube", skyCube);
                commands.SetGlobalVector("_DynamicGISkyDecode", skyDecode);
            }
            unchecked
            {
                int hash = (sky.GetHashCode() * 397) ^ skyRevision;
                for (int i = 0; i < lightCount; ++i)
                {
                    var light = lightData[i];
                    hash = (hash * 397) ^ light.position.GetHashCode();
                    hash = (hash * 397) ^ light.direction.GetHashCode();
                    hash = (hash * 397) ^ light.radiance.GetHashCode();
                    hash = (hash * 397) ^ light.right.GetHashCode();
                    hash = (hash * 397) ^ light.up.GetHashCode();
                }
                LightingRevision = hash;
            }
            return true;
        }

        private static readonly Unity.Profiling.ProfilerMarker collectMarker =
            new Unity.Profiling.ProfilerMarker("GI.CollectWorld");

        private void CollectWorldRoots(Scene owner)
        {
            ++epoch;
            roots.Clear();
            members.Clear();
            LoadedSceneCount = 0;
            // Preview stages must not pull geometry from the open game world.
#if UNITY_EDITOR
            if (UnityEditor.SceneManagement.EditorSceneManager.IsPreviewScene(owner))
            {
                AppendScene(owner);
                return;
            }
#endif
            bool includedOwner = false;
            int count = SceneManager.sceneCount;
            for (int i = 0; i < count; ++i)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.isLoaded) continue;
#if UNITY_EDITOR
                if (UnityEditor.SceneManagement.EditorSceneManager.IsPreviewScene(scene)) continue;
#endif
                AppendScene(scene);
                includedOwner |= scene == owner;
            }
            // DontDestroyOnLoad is not enumerated by SceneManager.
            if (!includedOwner && owner.isLoaded) AppendScene(owner);
        }

        private void AppendScene(Scene scene)
        {
            if (!partitions.TryGetValue(scene.handle, out var partition))
                partitions.Add(scene.handle, partition = new Partition());
            partition.seen = epoch;
            if (!CacheMembership || partition.version == 0 || partition.members.Count != scene.rootCount)
            {
                scene.GetRootGameObjects(sceneRoots);
                for (int i = 0; i < sceneRoots.Count; i++)
                {
                    if (i == partition.members.Count) partition.members.Add(new RootMembers());
                    var entry = partition.members[i];
                    entry.root = sceneRoots[i];
                    entry.sceneHandle = scene.handle;
                    entry.root.GetComponentsInChildren(true, entry.meshes);
                    entry.root.GetComponentsInChildren(true, entry.lights);
                    entry.root.GetComponentsInChildren(true, entry.areas);
                }
                if (partition.members.Count > sceneRoots.Count)
                    partition.members.RemoveRange(sceneRoots.Count, partition.members.Count - sceneRoots.Count);
                sceneRoots.Clear();
                partition.version = ++MembershipVersion;
            }
            foreach (var entry in partition.members)
            {
                if (!entry.root || entry.root.scene.handle != entry.sceneHandle) continue;
                roots.Add(entry.root);
                members.Add(entry);
            }
            LoadedSceneCount++;
        }

        private void CollectMeshes(Scene scene, int layerMask)
        {
            CollectWorldRoots(scene);
            expired.Clear();
            foreach (var pair in partitions)
                if (pair.Value.seen != epoch) expired.Add(pair.Key);
            foreach (int key in expired)
            {
                partitions.Remove(key);
                ++MembershipVersion;
            }
            current.Clear();
            int index = 0;
            foreach (var entry in members)
            {
                foreach (var filter in entry.meshes)
                {
                    if (!filter || filter.gameObject.scene.handle != entry.sceneHandle || !filter.gameObject.activeInHierarchy) continue;
                    var mesh = filter.sharedMesh;
                    if (!mesh || !mesh.isReadable || !filter.TryGetComponent(out MeshRenderer renderer) ||
                        !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy ||
                        (layerMask & (1 << renderer.gameObject.layer)) == 0)
                        continue;

                    renderer.GetSharedMaterials(shared);
                    Material[] snapshot = index < instances.Count ? instances[index].materials : null;
                    if (snapshot == null || shared.Count != snapshot.Length)
                        snapshot = shared.ToArray();
                    else
                    {
                        for (int slot = 0; slot < snapshot.Length; slot++)
                        {
                            if (snapshot[slot] == shared[slot])
                                continue;
                            snapshot = shared.ToArray();
                            break;
                        }
                    }

                    current.Add(new MeshInstance
                    {
                        renderer = renderer,
                        mesh = mesh,
                        matrix = filter.transform.localToWorldMatrix,
                        bounds = renderer.bounds,
                        materials = snapshot
                    });
                    index++;
                }
            }
        }

        private bool StructureChanged()
        {
            if (current.Count != instances.Count)
                return true;
            for (int i = 0; i < current.Count; i++)
            {
                var a = current[i];
                var b = instances[i];
                if (a.renderer != b.renderer || a.mesh != b.mesh || a.materials != b.materials)
                    return true;
            }
            return false;
        }

        private bool TransformsChanged()
        {
            for (int i = 0; i < current.Count; i++)
                if (current[i].matrix != instances[i].matrix)
                    return true;
            return false;
        }

        private static Blas BuildBlas(Mesh mesh)
        {
            var positions = new List<Vector3>();
            var texcoords = new List<Vector2>();
            var indices = new List<int>();
            mesh.GetVertices(positions);
            mesh.GetUVs(0, texcoords);
            bool hasUv = texcoords.Count == positions.Count;
            var geometry = new List<Triangle>();
            for (int sub = 0; sub < mesh.subMeshCount; sub++)
            {
                if (mesh.GetTopology(sub) != MeshTopology.Triangles)
                    continue;
                mesh.GetTriangles(indices, sub);
                for (int i = 0; i < indices.Count; i += 3)
                {
                    int ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
                    Vector3 a = positions[ia];
                    Vector3 e1 = positions[ib] - a, e2 = positions[ic] - a;
                    if (Vector3.Cross(e1, e2).sqrMagnitude < 1e-20f)
                        continue;
                    Vector2 uvA = hasUv ? texcoords[ia] : Vector2.zero;
                    Vector2 uvB = hasUv ? texcoords[ib] : Vector2.zero;
                    Vector2 uvC = hasUv ? texcoords[ic] : Vector2.zero;
                    geometry.Add(new Triangle
                    {
                        a = new Vector4(a.x, a.y, a.z, sub),
                        edge1 = e1,
                        edge2 = e2,
                        uv01 = new Vector4(uvA.x, uvA.y, uvB.x, uvB.y),
                        uv2 = uvC
                    });
                }
            }
            var blas = new Blas();
            if (geometry.Count == 0)
            {
                blas.triangles = Array.Empty<Triangle>();
                blas.nodes = Array.Empty<GiBvhBuilder.Node>();
                return blas;
            }
            var lo = new Vector3[geometry.Count];
            var hi = new Vector3[geometry.Count];
            var centers = new Vector3[geometry.Count];
            var bounds = new Bounds();
            for (int i = 0; i < geometry.Count; i++)
            {
                var t = geometry[i];
                Vector3 a = t.a, b = a + (Vector3)t.edge1, c = a + (Vector3)t.edge2;
                lo[i] = Vector3.Min(a, Vector3.Min(b, c));
                hi[i] = Vector3.Max(a, Vector3.Max(b, c));
                centers[i] = (a + b + c) / 3f;
                if (i == 0)
                    bounds = new Bounds(lo[i], Vector3.zero);
                bounds.Encapsulate(lo[i]);
                bounds.Encapsulate(hi[i]);
            }
            var hierarchy = GiBvhBuilder.Build(lo, hi, centers, out int[] order);
            blas.triangles = new Triangle[order.Length];
            for (int i = 0; i < order.Length; i++)
                blas.triangles[i] = geometry[order[i]];
            blas.nodes = hierarchy.ToArray();
            blas.bounds = bounds;
            return blas;
        }

        // Mesh set, meshes or materials changed: (re)use cached BLASes, concatenate, rebuild materials and atlas.
        private void RebuildStructure()
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            ReleaseBuffers();
            dirty = false;
            UniqueTriangleCount = activeLights = 0;
            Revision++;
            instances.Clear();
            instances.AddRange(current);
            instanceBlas.Clear();
            instanceMaterialBase.Clear();

            var surfaces = new List<Surface>();
            var textures = new List<Texture>();
            var metallicMaps = new List<Texture>();
            var materialIds = new Dictionary<Material, int>();
            var materialTable = new List<int>();
            emissiveInstances.Clear();
            var used = new List<Blas>();
            var usedSet = new HashSet<Blas>();
            foreach (var instance in instances)
            {
                if (!blasCache.TryGetValue(instance.mesh, out var blas))
                {
                    blas = BuildBlas(instance.mesh);
                    blasCache.Add(instance.mesh, blas);
                }
                instanceBlas.Add(blas);
                if (usedSet.Add(blas))
                    used.Add(blas);
                instanceMaterialBase.Add(materialTable.Count);
                bool emissive = false;
                for (int sub = 0; sub < instance.mesh.subMeshCount; sub++)
                {
                    var material = sub < instance.materials.Length ? instance.materials[sub] : null;
                    if (!material || material.renderQueue > (int)RenderQueue.GeometryLast)
                    {
                        materialTable.Add(-1); // excluded slot: triangles are skipped by the tracer
                        continue;
                    }
                    if (!materialIds.TryGetValue(material, out int id))
                    {
                        id = surfaces.Count;
                        materialIds.Add(material, id);
                        AddSurface(material, surfaces, textures, metallicMaps);
                    }
                    materialTable.Add(id);
                    Vector4 emission = surfaces[id].emission;
                    emissive |= emission.x > 0f || emission.y > 0f || emission.z > 0f;
                }
                if (emissive)
                    emissiveInstances.Add(instanceBlas.Count - 1);
            }
            // Drop BLASes of meshes that left the scene.
            var stale = new List<Mesh>();
            foreach (var pair in blasCache)
                if (!usedSet.Contains(pair.Value))
                    stale.Add(pair.Key);
            foreach (var mesh in stale)
                blasCache.Remove(mesh);

            int triangleTotal = 0, nodeTotal = 0;
            foreach (var blas in used)
            {
                blas.triangleOffset = triangleTotal;
                blas.nodeOffset = nodeTotal;
                triangleTotal += blas.triangles.Length;
                nodeTotal += blas.nodes.Length;
            }
            if (triangleTotal == 0 || surfaces.Count == 0)
                return;
            var allTriangles = new Triangle[triangleTotal];
            var allNodes = new GiBvhBuilder.Node[nodeTotal];
            foreach (var blas in used)
            {
                Array.Copy(blas.triangles, 0, allTriangles, blas.triangleOffset, blas.triangles.Length);
                for (int i = 0; i < blas.nodes.Length; i++)
                {
                    var node = blas.nodes[i];
                    if (node.count >= 0)
                        node.first += blas.triangleOffset;
                    else
                        node.count -= blas.nodeOffset; // skip pointer -(local end) -> -(global end)
                    allNodes[blas.nodeOffset + i] = node;
                }
            }
            UniqueTriangleCount = triangleTotal;
            triangles = Upload(allTriangles);
            nodes = Upload(allNodes);
            materials = Upload(surfaces.ToArray());
            instanceMaterials = Upload(materialTable.ToArray());
            sources = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxLights, Marshal.SizeOf<Source>());
            textures.AddRange(metallicMaps);
            BuildAtlas(textures);
            UpdateInstances(false);
            BuildMilliseconds = (float)timer.Elapsed.TotalMilliseconds;
        }

        // Transform edits may reuse the top-level topology while leaves and ancestors move.
        private void UpdateInstances(bool allowRefit)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            TransformRevision++;
            for (int i = 0; i < instances.Count; i++)
            {
                var previous = instances[i];
                var updated = current[i];
                if (previous.matrix != updated.matrix)
                    movedMeshes.Add(new MovedMesh(updated.renderer, previous.matrix, previous.bounds,
                        updated.bounds, updated.materials));
                instances[i] = updated;
            }
            UpdateEmissiveTriangles();
            instanceMins.Clear();
            instanceMaxes.Clear();
            instanceCenters.Clear();
            instanceRecords.Clear();
            activeInstanceIds.Clear();
            for (int i = 0; i < instances.Count; i++)
            {
                var blas = instanceBlas[i];
                if (blas.nodes.Length == 0)
                    continue;
                var m = instances[i].matrix;
                if (Mathf.Abs(m.determinant) < 1e-12f)
                    continue;
                var inverse = m.inverse;
                Vector3 center = m.MultiplyPoint3x4(blas.bounds.center);
                Vector3 e = blas.bounds.extents;
                Vector3 extent = new Vector3(
                    Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z,
                    Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z,
                    Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z);
                instanceMins.Add(center - extent);
                instanceMaxes.Add(center + extent);
                instanceCenters.Add(center);
                activeInstanceIds.Add(i);
                instanceRecords.Add(new Instance
                {
                    worldToLocal0 = inverse.GetRow(0),
                    worldToLocal1 = inverse.GetRow(1),
                    worldToLocal2 = inverse.GetRow(2),
                    localToWorld0 = m.GetRow(0),
                    localToWorld1 = m.GetRow(1),
                    localToWorld2 = m.GetRow(2),
                    nodeStart = blas.nodeOffset,
                    nodeEnd = blas.nodeOffset + blas.nodes.Length,
                    materialBase = instanceMaterialBase[i],
                    triangleStart = blas.triangleOffset,
                    triangleCount = blas.triangles.Length,
                    volumeExcluded = IsVolumeGeometry(instances[i].bounds) ? 0 : 1
                });
            }
            LastInstanceUpdateRefit = false;
            if (instanceRecords.Count == 0)
            {
                ReleaseInstanceBuffers();
                InstanceUpdateMilliseconds = (float)timer.Elapsed.TotalMilliseconds;
                return;
            }

            LastInstanceUpdateRefit = allowRefit && CanRefitTopLevel();
            if (LastInstanceUpdateRefit)
            {
                GiBvhBuilder.Refit(topLevelNodes, topLevelOrder, instanceMins, instanceMaxes);
            }
            else
            {
                // One instance per TLAS leaf: opening an instance is the expensive step during traversal.
                builtInstanceIds = activeInstanceIds.ToArray();
                builtInstanceCenters = instanceCenters.ToArray();
                builtInstanceSizes = new Vector3[instanceCenters.Count];
                for (int index = 0; index < builtInstanceSizes.Length; index++)
                    builtInstanceSizes[index] = instanceMaxes[index] - instanceMins[index];
                topLevelNodes = GiBvhBuilder.Build(instanceMins.ToArray(), instanceMaxes.ToArray(), builtInstanceCenters,
                    out topLevelOrder, 1, 1).ToArray();
                orderedInstances = new Instance[topLevelOrder.Length];
                var offsets = new int[topLevelOrder.Length + 1];
                for (int i = 0; i < topLevelOrder.Length; i++)
                    offsets[i + 1] = offsets[i] + instanceRecords[topLevelOrder[i]].triangleCount;
                TriangleCount = offsets[topLevelOrder.Length];
                InstanceCount = orderedInstances.Length;
                Replace(ref instanceOffsets, offsets);
            }
            for (int i = 0; i < orderedInstances.Length; i++)
                orderedInstances[i] = instanceRecords[topLevelOrder[i]];
            Replace(ref instanceBuffer, orderedInstances);
            Replace(ref tlasBuffer, topLevelNodes);
            InstanceUpdateMilliseconds = (float)timer.Elapsed.TotalMilliseconds;
        }

        private bool CanRefitTopLevel()
        {
            if (topLevelNodes == null || builtInstanceIds.Length != activeInstanceIds.Count ||
                Shader.GetGlobalInt("_GiDebugRebuildTlas") != 0)
                return false;
            for (int i = 0; i < activeInstanceIds.Count; i++)
            {
                if (builtInstanceIds[i] != activeInstanceIds[i])
                    return false;
                // Rebuild when the accumulated motion can produce substantially overlapping branches.
                // The threshold is measured from the last build, so small repeated steps cannot evade it.
                Vector3 size = instanceMaxes[i] - instanceMins[i];
                float travel = Mathf.Max(0.25f, 0.5f * builtInstanceSizes[i].magnitude);
                if ((instanceCenters[i] - builtInstanceCenters[i]).sqrMagnitude > travel * travel ||
                    (size - builtInstanceSizes[i]).sqrMagnitude > travel * travel)
                    return false;
            }
            return true;
        }

        internal static bool IsVolumeGeometry(Bounds bounds) =>
            bounds.size.sqrMagnitude >= MinimumVolumeInstanceSize * MinimumVolumeInstanceSize;

        private static void Replace<T>(ref GraphicsBuffer buffer, T[] values) where T : struct
        {
            if (buffer == null || buffer.count != values.Length)
            {
                buffer?.Dispose();
                buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, values.Length, Marshal.SizeOf<T>());
            }
            buffer.SetData(values);
        }

        private static GraphicsBuffer Upload<T>(T[] values) where T : struct
        {
            var buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, values.Length, Marshal.SizeOf<T>());
            buffer.SetData(values);
            return buffer;
        }

        private void UpdateEmissiveTriangles()
        {
            emitters.Clear();
            double areaSum = 0;
            foreach (int index in emissiveInstances)
            {
                MeshInstance instance = instances[index];
                foreach (Triangle triangle in instanceBlas[index].triangles)
                {
                    int slot = (int)triangle.a.w;
                    if (slot >= instance.materials.Length)
                        continue;
                    Material material = instance.materials[slot];
                    if (!material || material.renderQueue > (int)RenderQueue.GeometryLast ||
                        !material.IsKeywordEnabled("_EMISSION") || !material.HasProperty("_EmissionColor") ||
                        material.IsKeywordEnabled("_ALPHATEST_ON"))
                        continue;
                    Color radiance = material.GetColor("_EmissionColor").linear;
                    if (radiance.maxColorComponent <= 0f)
                        continue;
                    Vector3 edge1 = instance.matrix.MultiplyVector(triangle.edge1);
                    Vector3 edge2 = instance.matrix.MultiplyVector(triangle.edge2);
                    float area = 0.5f * Vector3.Cross(edge1, edge2).magnitude;
                    if (area < 1e-8f)
                        continue;
                    areaSum += area;
                    emitters.Add(new EmissiveTriangle
                    {
                        vertex = instance.matrix.MultiplyPoint3x4(triangle.a),
                        edge1 = edge1,
                        edge2 = edge2,
                        radiance = new Vector4(radiance.r, radiance.g, radiance.b, (float)areaSum)
                    });
                }
            }
            int count = Mathf.Max(1, emitters.Count);
            if (emitterBuffer == null || emitterBuffer.count != count)
            {
                emitterBuffer?.Dispose();
                emitterBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, Marshal.SizeOf<EmissiveTriangle>());
            }
            if (emitters.Count > 0)
                emitterBuffer.SetData(emitters);
        }

        private static void AddSurface(Material material, List<Surface> surfaces, List<Texture> textures,
            List<Texture> metallicMaps)
        {
            string map = material.HasProperty("_BaseMap") ? "_BaseMap" : "_MainTex";
            Color color = material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor") :
                material.HasProperty("_Color") ? material.GetColor("_Color") : Color.white;
            Color emission = material.IsKeywordEnabled("_EMISSION") && material.HasProperty("_EmissionColor")
                ? material.GetColor("_EmissionColor").linear : Color.black;
            float metallic = material.HasProperty("_Metallic") ? material.GetFloat("_Metallic") : 0;
            float smoothness = material.HasProperty("_Smoothness") ? material.GetFloat("_Smoothness") : 0f;
            var metallicMap = material.IsKeywordEnabled("_METALLICSPECGLOSSMAP") && material.HasProperty("_MetallicGlossMap")
                ? material.GetTexture("_MetallicGlossMap") : null;
            int metallicLayer = -1;
            if (metallicMap)
            {
                metallicLayer = metallicMaps.IndexOf(metallicMap);
                if (metallicLayer < 0)
                {
                    metallicLayer = metallicMaps.Count;
                    metallicMaps.Add(metallicMap);
                }
            }
            var scale = material.HasProperty(map) ? material.GetTextureScale(map) : Vector2.one;
            var offset = material.HasProperty(map) ? material.GetTextureOffset(map) : Vector2.zero;
            float cutoff = material.IsKeywordEnabled("_ALPHATEST_ON") && material.HasProperty("_Cutoff")
                ? material.GetFloat("_Cutoff") / Mathf.Max(color.a, 0.001f) : -1f;
            surfaces.Add(new Surface
            {
                diffuse = new Vector4(color.linear.r, color.linear.g, color.linear.b, cutoff),
                emission = new Vector4(emission.r, emission.g, emission.b, 1f - Mathf.Clamp01(metallic)),
                uvTransform = new Vector4(scale.x, scale.y, offset.x, offset.y),
                properties = new Vector4(Mathf.Clamp01(smoothness), metallicLayer,
                    material.name == ClassroomFixtureLighting.CeilingDiffuserMaterial ? 1f : 0f, 0f)
            });
            var texture = material.HasProperty(map) ? material.GetTexture(map) : null;
            textures.Add(texture ? texture : Texture2D.whiteTexture);
        }

        private void BuildAtlas(List<Texture> textures)
        {
            var descriptor = new RenderTextureDescriptor(TextureSize, TextureSize, RenderTextureFormat.ARGB32, 0)
            {
                dimension = TextureDimension.Tex2DArray,
                volumeDepth = textures.Count,
                sRGB = false
            };
            albedoAtlas = new RenderTexture(descriptor)
            {
                name = "Dynamic GI surface albedo",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
                hideFlags = HideFlags.HideAndDontSave
            };
            albedoAtlas.Create();
            descriptor.dimension = TextureDimension.Tex2D;
            descriptor.volumeDepth = 1;
            var tile = RenderTexture.GetTemporary(descriptor);
            var oldTarget = RenderTexture.active;
            try
            {
                for (int i = 0; i < textures.Count; i++)
                {
                    Graphics.Blit(textures[i], tile);
                    Graphics.CopyTexture(tile, 0, 0, albedoAtlas, i, 0);
                }
            }
            finally
            {
                RenderTexture.active = oldTarget;
                RenderTexture.ReleaseTemporary(tile);
            }
        }

        private static bool IsBakedLight(Light light)
        {
#if UNITY_EDITOR
            return light.lightmapBakeType == LightmapBakeType.Baked;
#else
            return light.bakingOutput.lightmapBakeType == LightmapBakeType.Baked;
#endif
        }

        private int GatherLights()
        {
            int count = 0;
            foreach (var entry in members)
            {
                foreach (var light in entry.lights)
                {
                    if (!light || light.gameObject.scene.handle != entry.sceneHandle) continue;
                    if (count == MaxLights)
                        return count;
                    if (!light.isActiveAndEnabled || light.intensity <= 0f || IsBakedLight(light) ||
                        (light.type != LightType.Point && light.type != LightType.Directional && light.type != LightType.Spot))
                        continue;
                    var p = light.transform.position;
                    var d = light.transform.forward;
                    Color rgb = light.color.linear * (light.intensity * light.bounceIntensity);
                    lightData[count++] = new Source
                    {
                        position = new Vector4(p.x, p.y, p.z, light.type == LightType.Directional ? 0f : light.range),
                        direction = new Vector4(d.x, d.y, d.z, light.type == LightType.Spot ? Mathf.Cos(light.spotAngle * Mathf.Deg2Rad * 0.5f) : -1f),
                        radiance = new Vector4(rgb.r, rgb.g, rgb.b, Mathf.Cos(light.innerSpotAngle * Mathf.Deg2Rad * 0.5f)),
                        right = new Vector4(0f, 0f, 0f, ClassroomFixtureLighting.IsCeilingLight(light) ? -1f : 0f)
                    };
                }
                foreach (var area in entry.areas)
                {
                    if (!area || area.gameObject.scene.handle != entry.sceneHandle) continue;
                    if (count == MaxLights)
                        return count;
                    if (!area.isActiveAndEnabled || area.Intensity <= 0)
                        continue;
                    var p = area.transform.position;
                    area.GetHalfAxes(out var right, out var up);
                    var d = area.transform.forward;
                    // Match the LTC direct response to the point-light convention used by GiDirect.
                    Color rgb = area.Tint.linear * (area.Intensity / Mathf.PI);
                    lightData[count++] = new Source
                    {
                        position = new Vector4(p.x, p.y, p.z, area.Range),
                        direction = new Vector4(d.x, d.y, d.z, -1f),
                        radiance = new Vector4(rgb.r, rgb.g, rgb.b, 0f),
                        right = new Vector4(right.x, right.y, right.z, 1f),
                        up = up
                    };
                }
            }
            return count;
        }

        private void ReleaseBuffers()
        {
            emitterBuffer?.Dispose();
            emitterBuffer = null;
            triangles?.Dispose();
            nodes?.Dispose();
            materials?.Dispose();
            sources?.Dispose();
            ReleaseInstanceBuffers();
            instanceMaterials?.Dispose();
            triangles = nodes = materials = sources = instanceMaterials = null;
            if (albedoAtlas)
                CoreUtils.Destroy(albedoAtlas);
            albedoAtlas = null;
        }

        private void ReleaseInstanceBuffers()
        {
            instanceBuffer?.Dispose();
            tlasBuffer?.Dispose();
            instanceOffsets?.Dispose();
            instanceBuffer = tlasBuffer = instanceOffsets = null;
            topLevelNodes = null;
            topLevelOrder = builtInstanceIds = null;
            builtInstanceCenters = builtInstanceSizes = null;
            orderedInstances = null;
            TriangleCount = InstanceCount = 0;
        }

        public void Dispose()
        {
            ReleaseBuffers();
            instances.Clear();
            current.Clear();
            roots.Clear();
            members.Clear();
            partitions.Clear();
            blasCache.Clear();
            dirty = true;
        }
    }
}

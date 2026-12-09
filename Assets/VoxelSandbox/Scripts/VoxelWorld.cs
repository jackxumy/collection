using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using Collection.WorldGI;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Streaming 16x128x16 voxel sandbox world with multi-threaded chunk generation & meshing,
    /// exact DDA raycasting, live block editing, and direct WorldGI ChunkVoxelSource integration.
    /// </summary>
    public sealed class VoxelWorld : MonoBehaviour, IWorldGiVoxelColumnProvider
    {
        private struct CompletedChunkJob
        {
            public Vector2Int Coord;
            public VoxelChunkData Data;
            public VoxelMeshResult Mesh;
            public VoxelCollisionData Collision;
            public int Version;
            public bool IsNewChunk;
        }

        [Header("World Settings")]
        public int seed = 314159;
        [Range(2, 8)] public int viewDistance = 5;
        [Range(1, 4)] public int collisionDistance = 3;
        public Transform focusTarget;

        public VoxelMaterials Materials { get; private set; }
        public int LoadedChunkCount => chunks.Count;
        public bool SkylightOpen { get; private set; }
        public bool DoorwayOpen { get; private set; }

        private readonly Dictionary<Vector2Int, VoxelChunk> chunks = new Dictionary<Vector2Int, VoxelChunk>(256);
        private readonly Dictionary<Vector3Int, Block> edits = new Dictionary<Vector3Int, Block>(256);
        private readonly Dictionary<Vector3Int, Light> emissiveBlockLights = new Dictionary<Vector3Int, Light>(16);
        private const int MaxEmissiveBlockLights = 24;
        private readonly HashSet<Vector2Int> inFlight = new HashSet<Vector2Int>();
        private readonly ConcurrentQueue<CompletedChunkJob> completedJobs = new ConcurrentQueue<CompletedChunkJob>();
        private readonly List<Vector2Int> tempRemove = new List<Vector2Int>(32);
        private readonly List<Vector2Int> tempOrder = new List<Vector2Int>(256);

        private readonly HashSet<Vector2Int> landmarkEditedChunks = new HashSet<Vector2Int>();

        private CancellationTokenSource cts;
        private Vector2Int lastCenter = new Vector2Int(int.MinValue, int.MinValue);
        private bool initialized;

        public static Vector2Int ChunkCoordAt(int wx, int wz) =>
            new Vector2Int(Mathf.FloorToInt(wx / (float)VoxelChunkData.Size), Mathf.FloorToInt(wz / (float)VoxelChunkData.Size));

        public void Initialize()
        {
            if (initialized)
                return;

            VoxelBlockCatalog.Warmup();
            Materials = new VoxelMaterials();
            Materials.Build();
            cts = new CancellationTokenSource();
            initialized = true;
            WorldGiEditNotifier.RegisterChunkProvider(this);
        }

        private void OnEnable()
        {
            if (initialized)
                WorldGiEditNotifier.RegisterChunkProvider(this);
        }

        private void OnDisable()
        {
            WorldGiEditNotifier.UnregisterChunkProvider(this);
        }

        private void OnDestroy()
        {
            WorldGiEditNotifier.UnregisterChunkProvider(this);
            cts?.Cancel();
            cts?.Dispose();
            cts = null;
            Materials?.Dispose();
            Materials = null;
            initialized = false;
        }

        /// <summary>
        /// Synchronously generates and meshes chunks in [-radius..radius] around focusWorldPos.
        /// Used at startup and in batchmode GPU validation so frame 0 renders a complete world.
        /// </summary>
        public void BuildAreaImmediate(Vector3 focusWorldPos, int radius)
        {
            Initialize();
            Vector2Int center = ChunkCoordAt(Mathf.FloorToInt(focusWorldPos.x), Mathf.FloorToInt(focusWorldPos.z));
            radius = Mathf.Clamp(radius, 1, viewDistance);

            for (int r = 0; r <= radius; r++)
            {
                for (int x = -r; x <= r; x++)
                {
                    for (int z = -r; z <= r; z++)
                    {
                        if (Mathf.Max(Mathf.Abs(x), Mathf.Abs(z)) != r) continue;
                        Vector2Int coord = center + new Vector2Int(x, z);
                        if (chunks.ContainsKey(coord)) continue;

                        var data = VoxelTerrainGenerator.GenerateChunk(seed, coord);
                        ApplyStoredEditsToChunk(data);
                        var chunk = CreateChunkObject(coord, data);
                        bool needCol = r <= collisionDistance;
                        chunk.RebuildImmediate(needCol);
                        chunks.Add(coord, chunk);
                    }
                }
            }

            lastCenter = center;
            WorldGiEditNotifier.InvalidateClipmap();
        }

        private void Update()
        {
            if (!initialized || !Application.isPlaying)
                return;

            Transform target = focusTarget != null ? focusTarget : (Camera.main != null ? Camera.main.transform : null);
            if (target == null)
                return;

            Vector2Int center = ChunkCoordAt(Mathf.FloorToInt(target.position.x), Mathf.FloorToInt(target.position.z));
            if (center != lastCenter)
            {
                lastCenter = center;
                ScheduleStreamingAround(center);
                UnloadFarChunks(center);
            }

            // Apply up to 4 completed background chunk builds per frame to keep frame time smooth.
            int uploaded = 0;
            while (uploaded < 4 && completedJobs.TryDequeue(out var job))
            {
                inFlight.Remove(job.Coord);
                int dist = Mathf.Max(Mathf.Abs(job.Coord.x - lastCenter.x), Mathf.Abs(job.Coord.y - lastCenter.y));
                if (dist > viewDistance + 1)
                    continue;

                if (job.IsNewChunk)
                {
                    if (!chunks.ContainsKey(job.Coord))
                    {
                        ApplyStoredEditsToChunk(job.Data);
                        var chunk = CreateChunkObject(job.Coord, job.Data);
                        chunk.ApplyMeshResult(job.Mesh, job.Version);
                        if (job.Collision != null)
                            chunk.ApplyCollisionResult(job.Collision, job.Version);
                        chunks.Add(job.Coord, chunk);
                        uploaded++;
                    }
                }
                else if (chunks.TryGetValue(job.Coord, out var existing))
                {
                    existing.ApplyMeshResult(job.Mesh, job.Version);
                    if (job.Collision != null)
                        existing.ApplyCollisionResult(job.Collision, job.Version);
                    uploaded++;
                }
            }
        }

        private void ScheduleStreamingAround(Vector2Int center)
        {
            tempOrder.Clear();
            for (int r = 0; r <= viewDistance; r++)
            {
                for (int x = -r; x <= r; x++)
                {
                    for (int z = -r; z <= r; z++)
                    {
                        if (Mathf.Max(Mathf.Abs(x), Mathf.Abs(z)) != r) continue;
                        Vector2Int coord = center + new Vector2Int(x, z);
                        if (!chunks.ContainsKey(coord) && !inFlight.Contains(coord))
                            tempOrder.Add(coord);
                    }
                }
            }

            CancellationToken token = cts.Token;
            int worldSeed = seed;
            int colDist = collisionDistance;

            for (int i = 0; i < tempOrder.Count; i++)
            {
                Vector2Int coord = tempOrder[i];
                inFlight.Add(coord);
                bool needCol = Mathf.Max(Mathf.Abs(coord.x - center.x), Mathf.Abs(coord.y - center.y)) <= colDist;
                Task.Run(() =>
                {
                    if (token.IsCancellationRequested) return;
                    var data = VoxelTerrainGenerator.GenerateChunk(worldSeed, coord);
                    if (token.IsCancellationRequested) return;
                    var mesh = VoxelMeshBuilder.Build(data);
                    var col = needCol ? VoxelCollisionBuilder.Build(data) : null;
                    completedJobs.Enqueue(new CompletedChunkJob
                    {
                        Coord = coord,
                        Data = data,
                        Mesh = mesh,
                        Collision = col,
                        Version = data.Version,
                        IsNewChunk = true
                    });
                }, token);
            }
        }

        private void UnloadFarChunks(Vector2Int center)
        {
            tempRemove.Clear();
            foreach (var pair in chunks)
            {
                int dist = Mathf.Max(Mathf.Abs(pair.Key.x - center.x), Mathf.Abs(pair.Key.y - center.y));
                if (dist > viewDistance + 1)
                    tempRemove.Add(pair.Key);
                else if (dist <= collisionDistance && !pair.Value.HasCollider && pair.Value.Data != null)
                    pair.Value.ApplyCollisionResult(VoxelCollisionBuilder.Build(pair.Value.Data), pair.Value.Data.Version);
                else if (dist > collisionDistance && pair.Value.HasCollider)
                    pair.Value.ClearCollider();
            }

            for (int i = 0; i < tempRemove.Count; i++)
            {
                Vector2Int key = tempRemove[i];
                if (chunks.TryGetValue(key, out var chunk))
                {
                    if (Application.isPlaying) Destroy(chunk.gameObject);
                    else DestroyImmediate(chunk.gameObject);
                    chunks.Remove(key);
                }
            }
        }

        private VoxelChunk CreateChunkObject(Vector2Int coord, VoxelChunkData data)
        {
            var go = new GameObject($"Chunk_{coord.x}_{coord.y}");
            go.transform.SetParent(transform, false);
            go.transform.position = new Vector3(coord.x * VoxelChunkData.Size, 0f, coord.y * VoxelChunkData.Size);
            var chunk = go.AddComponent<VoxelChunk>();
            chunk.Initialize(coord, Materials);
            chunk.SetData(data);
            return chunk;
        }

        private void ApplyStoredEditsToChunk(VoxelChunkData data)
        {
            if (edits.Count == 0) return;
            int minX = data.Coordinate.x * VoxelChunkData.Size - 1;
            int maxX = minX + VoxelChunkData.Width - 1;
            int minZ = data.Coordinate.y * VoxelChunkData.Size - 1;
            int maxZ = minZ + VoxelChunkData.Width - 1;

            foreach (var pair in edits)
            {
                Vector3Int p = pair.Key;
                if (p.x >= minX && p.x <= maxX && p.z >= minZ && p.z <= maxZ)
                    data.SetLocal(p.x - data.Coordinate.x * VoxelChunkData.Size, p.y, p.z - data.Coordinate.y * VoxelChunkData.Size, pair.Value);
            }
        }

        public bool IsLoadedWithCollider(Vector3 worldPos)
        {
            Vector2Int c = ChunkCoordAt(Mathf.FloorToInt(worldPos.x), Mathf.FloorToInt(worldPos.z));
            return chunks.TryGetValue(c, out var chunk) && chunk.HasCollider;
        }

        public int SurfaceHeight(int wx, int wz) => VoxelTerrainGenerator.SurfaceHeight(seed, wx, wz);
        public Biome BiomeAt(int wx, int wz) => VoxelTerrainGenerator.BiomeAt(seed, wx, wz);

        public Block GetBlock(Vector3Int p) => GetBlock(p.x, p.y, p.z);

        public Block GetBlock(int wx, int wy, int wz)
        {
            if (wy < 0) return Block.Bedrock;
            if (wy >= VoxelChunkData.Height) return Block.Air;
            var key = new Vector3Int(wx, wy, wz);
            if (edits.TryGetValue(key, out Block edited))
                return edited;
            Vector2Int c = ChunkCoordAt(wx, wz);
            if (chunks.TryGetValue(c, out var chunk))
                return chunk.GetLocal(wx - c.x * VoxelChunkData.Size, wy, wz - c.y * VoxelChunkData.Size);
            return Block.Air;
        }

        public bool SetBlock(Vector3Int p, Block block, bool notifyGi = true) =>
            SetBlock(p, block, notifyGi, null);

        private bool SetBlock(Vector3Int p, Block block, bool notifyGi, HashSet<Vector2Int> editedChunks)
        {
            if (p.y <= 0 || p.y >= VoxelChunkData.Height)
                return false;
            Block previous = GetBlock(p);
            if (previous == Block.Bedrock && block != Block.Bedrock)
                return false;

            if (previous != block && VoxelBlockCatalog.EmissionStrength[(int)previous] > 0.01f)
                WorldGiEditNotifier.InvalidateLightingHistory();

            edits[p] = block;
            Vector2Int c = ChunkCoordAt(p.x, p.z);
            int lx = p.x - c.x * VoxelChunkData.Size;
            int lz = p.z - c.y * VoxelChunkData.Size;

            if (chunks.TryGetValue(c, out var chunk))
            {
                chunk.SetLocal(lx, p.y, lz, block);
                RefreshEditedChunk(c, chunk, editedChunks);
            }

            // Update neighbor chunk halos if edit touches a chunk border (0 or 15).
            if (lx == 0) UpdateNeighborHalo(c + Vector2Int.left, VoxelChunkData.Size, p.y, lz, block, editedChunks);
            else if (lx == VoxelChunkData.Size - 1) UpdateNeighborHalo(c + Vector2Int.right, -1, p.y, lz, block, editedChunks);
            if (lz == 0) UpdateNeighborHalo(c + Vector2Int.down, lx, p.y, VoxelChunkData.Size, block, editedChunks);
            else if (lz == VoxelChunkData.Size - 1) UpdateNeighborHalo(c + Vector2Int.up, lx, p.y, -1, block, editedChunks);

            SyncEmissiveBlockLight(p, block);
            RefreshAdjacentEmissiveLights(p);

            if (notifyGi)
                WorldGiEditNotifier.NotifyWorldEdited(new Bounds(new Vector3(p.x + 0.5f, p.y + 0.5f, p.z + 0.5f), Vector3.one));

            return true;
        }

        private static readonly Vector3Int[] EmissiveLightFaceOffsets =
        {
            Vector3Int.down,
            new Vector3Int(0, 0, -1), new Vector3Int(0, 0, 1),
            Vector3Int.left, Vector3Int.right,
            Vector3Int.up
        };

        private void RefreshAdjacentEmissiveLights(Vector3Int p)
        {
            for (int i = 0; i < EmissiveLightFaceOffsets.Length; i++)
            {
                Vector3Int neighbor = p + EmissiveLightFaceOffsets[i];
                if (emissiveBlockLights.ContainsKey(neighbor))
                    SyncEmissiveBlockLight(neighbor, GetBlock(neighbor));
            }
        }

        private bool TryFindOpenLightOffset(Vector3Int p, out Vector3 offset)
        {
            // Prefer downward for ceiling lights, then horizontal sides, then up.
            var dirs = EmissiveLightFaceOffsets;
            for (int i = 0; i < dirs.Length; i++)
            {
                if (!VoxelBlockCatalog.Solid(GetBlock(p + dirs[i])))
                {
                    offset = (Vector3)dirs[i] * 0.65f;
                    return true;
                }
            }
            offset = Vector3.zero;
            return false;
        }

        private void SyncEmissiveBlockLight(Vector3Int p, Block block)
        {
            float emit = VoxelBlockCatalog.EmissionStrength[(int)block];
            if (emit <= 0.01f)
            {
                if (emissiveBlockLights.TryGetValue(p, out Light existing))
                {
                    if (existing != null)
                    {
                        existing.enabled = false;
                        if (Application.isPlaying) Destroy(existing.gameObject);
                        else DestroyImmediate(existing.gameObject);
                    }
                    emissiveBlockLights.Remove(p);
                }
                return;
            }

            if (!emissiveBlockLights.TryGetValue(p, out Light light) || light == null)
            {
                if (emissiveBlockLights.Count >= MaxEmissiveBlockLights)
                    return;
                var go = new GameObject($"EmissiveBlockLight_{p.x}_{p.y}_{p.z}");
                go.transform.SetParent(transform, false);
                light = go.AddComponent<Light>();
                light.type = LightType.Point;
                light.shadows = LightShadows.Soft;
                light.shadowStrength = 1.0f;
                go.AddComponent<UniversalAdditionalLightData>().usePipelineSettings = false;
                light.shadowBias = 0.03f;
                light.shadowNormalBias = 0.04f;
                light.shadowNearPlane = 0.15f;
                emissiveBlockLights[p] = light;
            }

            // Place the point light just outside an open air face so the emissive block does not self-shadow,
            // while any opaque block placed over it casts a real shadow (blocking specular reflection on the sphere too!).
            if (TryFindOpenLightOffset(p, out Vector3 openOffset))
            {
                light.transform.position = new Vector3(p.x + 0.5f, p.y + 0.5f, p.z + 0.5f) + openOffset;
                light.enabled = true;
            }
            else
            {
                // Completely enclosed on all 6 sides by opaque blocks -> turn off completely!
                light.enabled = false;
            }

            if (block == Block.WhiteLight)
            {
                light.color = Color.white;
                light.intensity = 1.8f; // Balanced direct light so GI red/blue wall bounce stands out clearly like a classic Cornell Box
                light.range = 15.0f;
            }
            else if (block == Block.Glowstone)
            {
                light.color = new Color(1.0f, 0.76f, 0.40f);
                light.intensity = 8.5f;
                light.range = 12.5f;
            }
            else if (block == Block.SeaLantern)
            {
                light.color = new Color(0.45f, 0.88f, 1.0f);
                light.intensity = 8.0f;
                light.range = 12.5f;
            }
            else
            {
                light.color = new Color(0.58f, 0.95f, 0.62f);
                light.intensity = 3.0f;
                light.range = 6.5f;
            }
        }

        private void UpdateNeighborHalo(Vector2Int nc, int nx, int y, int nz, Block block, HashSet<Vector2Int> editedChunks)
        {
            if (chunks.TryGetValue(nc, out var neighbour))
            {
                neighbour.SetLocal(nx, y, nz, block);
                RefreshEditedChunk(nc, neighbour, editedChunks);
            }
        }

        private void RefreshEditedChunk(Vector2Int coordinate, VoxelChunk chunk, HashSet<Vector2Int> editedChunks)
        {
            if (editedChunks == null)
                chunk.RebuildImmediate(chunk.HasCollider || ShouldCollide(coordinate));
            else
                editedChunks.Add(coordinate);
        }

        private void SetLandmarkRegion(Vector3Int min, Vector3Int size, Block block)
        {
            landmarkEditedChunks.Clear();
            var max = min + size;
            for (int x = min.x; x < max.x; x++)
                for (int z = min.z; z < max.z; z++)
                    for (int y = min.y; y < max.y; y++)
                        SetBlock(new Vector3Int(x, y, z), block, false, landmarkEditedChunks);

            foreach (var coordinate in landmarkEditedChunks)
            {
                var chunk = chunks[coordinate];
                chunk.RebuildImmediate(chunk.HasCollider || ShouldCollide(coordinate));
            }

            // The clipmap expands the edit by a voxel when rebuilding neighboring open faces.
            WorldGiEditNotifier.NotifyWorldEdited(new Bounds((Vector3)min + (Vector3)size * 0.5f, size));
        }

        private bool ShouldCollide(Vector2Int c) =>
            Mathf.Max(Mathf.Abs(c.x - lastCenter.x), Mathf.Abs(c.y - lastCenter.y)) <= collisionDistance;

        /// <summary>
        /// Opens or seals the ENTIRE 11x11 roof on top of the Cornell Box House using real chunk block edits.
        /// </summary>
        public void SetLandmarkSkylight(bool open)
        {
            SkylightOpen = open;
            Block b = open ? Block.Air : Block.CornellWhiteTile;
            int y = VoxelTerrainGenerator.CaveCeilingY;
            int half = VoxelTerrainGenerator.CaveHalfExtent - 1; // [-5..5] = full 11x11 roof
            int width = 2 * half + 1;
            SetLandmarkRegion(new Vector3Int(-half, y, -half), new Vector3Int(width, 1, width), b);
        }

        /// <summary>
        /// Places or removes the classic rectangular 3x2 pure-white Cornell Box ceiling light panel (real WhiteLight blocks!).
        /// Players can also break or place individual WhiteLight blocks anywhere in the world.
        /// </summary>
        public void SetCornellCeilingLight(bool enabledState)
        {
            Block b = enabledState ? Block.WhiteLight : (SkylightOpen ? Block.Air : Block.CornellWhiteTile);
            int y = VoxelTerrainGenerator.CaveCeilingY;
            SetLandmarkRegion(new Vector3Int(-1, y, 0), new Vector3Int(3, 1, 2), b);
        }

        /// <summary>
        /// Opens or seals the front 3x3 archway on the GI Landmark Cave (Z = -6) leading to the outdoor overlook.
        /// </summary>
        public void SetLandmarkDoorway(bool open)
        {
            DoorwayOpen = open;
            Block b = open ? Block.Air : Block.StoneBricks;
            int z = -VoxelTerrainGenerator.CaveHalfExtent;
            SetLandmarkRegion(new Vector3Int(-1, VoxelTerrainGenerator.CaveFloorY + 1, z), new Vector3Int(3, 3, 1), b);
        }

        /// <summary>
        /// Exact voxel DDA raycast (targets solid blocks, glass, plants without depending on mesh colliders).
        /// </summary>
        public bool Raycast(Ray ray, float reach, out Vector3Int hit, out Vector3Int adjacent)
        {
            hit = adjacent = Vector3Int.FloorToInt(ray.origin);
            Vector3 d = ray.direction.normalized;
            Vector3Int step = new Vector3Int(d.x >= 0f ? 1 : -1, d.y >= 0f ? 1 : -1, d.z >= 0f ? 1 : -1);
            Vector3 delta = new Vector3(
                Mathf.Abs(d.x) < 1e-5f ? float.PositiveInfinity : Mathf.Abs(1f / d.x),
                Mathf.Abs(d.y) < 1e-5f ? float.PositiveInfinity : Mathf.Abs(1f / d.y),
                Mathf.Abs(d.z) < 1e-5f ? float.PositiveInfinity : Mathf.Abs(1f / d.z));
            Vector3 t = new Vector3(
                AxisDistance(ray.origin.x, hit.x, d.x, delta.x),
                AxisDistance(ray.origin.y, hit.y, d.y, delta.y),
                AxisDistance(ray.origin.z, hit.z, d.z, delta.z));

            float dist = 0f;
            while (dist <= reach)
            {
                if (VoxelBlockCatalog.Targetable(GetBlock(hit)))
                    return true;
                adjacent = hit;
                if (t.x <= t.y && t.x <= t.z) { dist = t.x; t.x += delta.x; hit.x += step.x; }
                else if (t.y <= t.z) { dist = t.y; t.y += delta.y; hit.y += step.y; }
                else { dist = t.z; t.z += delta.z; hit.z += step.z; }
            }
            return false;
        }

        private static float AxisDistance(float origin, int cell, float dir, float delta) =>
            float.IsInfinity(delta) ? float.PositiveInfinity : (dir >= 0f ? cell + 1f - origin : origin - cell) * delta;

        // =========================================================================
        // IWorldGiVoxelProvider: Direct Chunk-to-Clipmap Injection for WorldGI FarField
        // =========================================================================
        private readonly struct ClipmapColumn
        {
            public readonly VoxelChunkData Data;
            public readonly int Index;
            public const int LayerStride = VoxelChunkData.Width * VoxelChunkData.Width;

            public ClipmapColumn(VoxelChunkData data, int localX, int localZ)
            {
                Data = data;
                Index = VoxelChunkData.Column(localX, localZ) + LayerStride;
            }

            public bool IsAir(int y)
            {
                if (y < 0)
                    return false;
                if (y >= VoxelChunkData.Height || Data == null)
                    return true;
                return VoxelBlockCatalog.IsTransparent[Data.Blocks[Index + y * LayerStride]];
            }
        }

        private ClipmapColumn clipmapColumn;
        private ClipmapColumn clipmapPositiveX;
        private ClipmapColumn clipmapNegativeX;
        private ClipmapColumn clipmapPositiveZ;
        private ClipmapColumn clipmapNegativeZ;
        private float clipmapVoxelSize;

        private ClipmapColumn GetClipmapColumn(int x, int z, Vector2Int center, VoxelChunkData centerData)
        {
            Vector2Int coordinate = ChunkCoordAt(x, z);
            VoxelChunkData data = centerData;
            if (coordinate != center)
                data = chunks.TryGetValue(coordinate, out var neighbor) ? neighbor.Data : null;
            return new ClipmapColumn(data, x - coordinate.x * VoxelChunkData.Size, z - coordinate.y * VoxelChunkData.Size);
        }

        public void PrepareClipmapColumn(float wx, float wz, float voxelSize)
        {
            int bx = Mathf.FloorToInt(wx);
            int bz = Mathf.FloorToInt(wz);
            Vector2Int center = ChunkCoordAt(bx, bz);
            VoxelChunkData data = chunks.TryGetValue(center, out var chunk) ? chunk.Data : null;
            clipmapColumn = GetClipmapColumn(bx, bz, center, data);
            clipmapPositiveX = GetClipmapColumn(Mathf.FloorToInt(wx + voxelSize), bz, center, data);
            clipmapNegativeX = GetClipmapColumn(Mathf.FloorToInt(wx - voxelSize), bz, center, data);
            clipmapPositiveZ = GetClipmapColumn(bx, Mathf.FloorToInt(wz + voxelSize), center, data);
            clipmapNegativeZ = GetClipmapColumn(bx, Mathf.FloorToInt(wz - voxelSize), center, data);
            clipmapVoxelSize = voxelSize;
        }

        public bool TrySampleClipmapVoxel(float wx, float wy, float wz, float voxelSize, out Color32 linearAlbedo, out Vector3 hdrEmissive, out uint faceMask)
        {
            PrepareClipmapColumn(wx, wz, voxelSize);
            return TrySampleClipmapColumnVoxel(wy, out linearAlbedo, out hdrEmissive, out faceMask);
        }

        public bool TrySampleClipmapColumnVoxel(float wy, out Color32 linearAlbedo, out Vector3 hdrEmissive, out uint faceMask)
        {
            linearAlbedo = default;
            hdrEmissive = Vector3.zero;
            faceMask = 0u;

            int by = Mathf.FloorToInt(wy);
            var data = clipmapColumn.Data;
            if (by < 0 || by >= VoxelChunkData.Height || data == null || Materials == null)
                return false;

            int bid = data.Blocks[clipmapColumn.Index + by * ClipmapColumn.LayerStride];
            Block b = (Block)bid;

            // Only solid opaque light-blocking blocks or emissive blocks populate the radiance clipmap.
            // Skip porous tree foliage so canopies allow dappled sky GI instead of pitch-black solid holes
            // (leaves still cast crisp direct alpha-cutout shadows via VoxelDeferred ShadowCaster).
            if (!VoxelBlockCatalog.IsSolid[bid] && VoxelBlockCatalog.EmissionStrength[bid] <= 0.01f)
                return false;
            if (b == Block.Glass || b == Block.Ice || VoxelBlockCatalog.IsFoliage[bid])
                return false;

            int tile = VoxelBlockCatalog.FaceTile[bid, 2];
            Color avgLin = Materials.AverageLinearAlbedo[tile];
            Biome biome = data.Biomes[clipmapColumn.Index - ClipmapColumn.LayerStride];
            Color tint = VoxelBlockCatalog.Tint(b, 2, biome).linear;
            Color finalLin = new Color(
                Mathf.Clamp01(avgLin.r * tint.r),
                Mathf.Clamp01(avgLin.g * tint.g),
                Mathf.Clamp01(avgLin.b * tint.b),
                1f);

            linearAlbedo = new Color32(
                (byte)Mathf.RoundToInt(finalLin.r * 255f),
                (byte)Mathf.RoundToInt(finalLin.g * 255f),
                (byte)Mathf.RoundToInt(finalLin.b * 255f),
                255);

            hdrEmissive = VoxelBlockCatalog.EmissionColor[bid];

            // Compute 6-bit open face mask at clipmap voxel resolution (wx ± voxelSize)
            // so thin 1-block roofs/walls strictly separate sunlit exterior faces from dark interior faces!
            uint mask = 0u;
            if (clipmapPositiveX.IsAir(by)) mask |= 1u << 0; // +X
            if (clipmapNegativeX.IsAir(by)) mask |= 1u << 1; // -X
            if (clipmapColumn.IsAir(Mathf.FloorToInt(wy + clipmapVoxelSize))) mask |= 1u << 2; // +Y
            if (clipmapColumn.IsAir(Mathf.FloorToInt(wy - clipmapVoxelSize))) mask |= 1u << 3; // -Y
            if (clipmapPositiveZ.IsAir(by)) mask |= 1u << 4; // +Z
            if (clipmapNegativeZ.IsAir(by)) mask |= 1u << 5; // -Z
            faceMask = mask;
            return true;
        }
    }
}

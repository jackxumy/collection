using System;
using UnityEngine;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Deterministic multi-biome procedural voxel terrain generator inspired by WorldEngine's
    /// RegionalTerrainProfile + VoxelTerrain, with 11 biomes, rivers, valleys, mountains, 3D caves,
    /// ores, biome trees/vegetation, AND a scenic GI Landmark Cave & Overlook at the world origin.
    /// </summary>
    public static class VoxelTerrainGenerator
    {
        // GI Landmark Cave coordinates (embedded into a natural hillside near origin, with scenic overlook at Z < -6).
        public const int CaveFloorY = 40;
        public const int CaveCeilingY = 46;
        public const int CaveHalfExtent = 6; // Interior X,Z in [-5..5], walls at +-6

        public static uint Hash(int seed, int x, int y, int z)
        {
            unchecked
            {
                uint h = (uint)(x * 73856093 ^ y * 19349663 ^ z * 83492791 ^ seed);
                h ^= h >> 13;
                h *= 1274126177u;
                return h ^ (h >> 16);
            }
        }

        private static float Smooth(float a, float b, float v)
        {
            float t = Mathf.Clamp01((v - a) / Mathf.Max(1e-5f, b - a));
            return t * t * (3f - 2f * t);
        }

        private static float Field(int seed, float x, float z, float scale, int salt)
        {
            unchecked
            {
                uint h = (uint)seed ^ (uint)salt * 0x9e3779b9u;
                h ^= h >> 16;
                h *= 0x7feb352du;
                h ^= h >> 15;
                h *= 0x846ca68bu;
                h ^= h >> 16;
                float ox = 32f + (h & 65535u) * 0.007f;
                float oz = 32f + (h >> 16) * 0.007f;
                return Mathf.PerlinNoise(x * scale + ox, z * scale + oz);
            }
        }

        public static int SurfaceHeight(int seed, int x, int z)
        {
            float wx = x + (Field(seed, x, z, 0.0018f, 11) - 0.5f) * 90f;
            float wz = z + (Field(seed, x, z, 0.0018f, 12) - 0.5f) * 90f;

            float c = Field(seed, wx, wz, 0.0022f, 21);
            float land = Smooth(0.28f, 0.54f, c);
            float continent = 12f + 22f * land + 16f * Smooth(0.54f, 0.80f, c);

            float erosion = Field(seed, wx, wz, 0.0040f, 31);
            float belt = Smooth(0.42f, 0.68f, erosion) * Smooth(0.40f, 0.58f, c);
            float ridge = 1f - Mathf.Abs(2f * Field(seed, wx, wz, 0.0075f, 41) - 1f);
            float secondary = 1f - Mathf.Abs(2f * Field(seed, wx, wz, 0.016f, 42) - 1f);
            float mountain = belt * (18f + 42f * Mathf.Pow(ridge, 2.4f) + 8f * secondary);

            float rolling = (Field(seed, wx, wz, 0.010f, 51) - 0.5f) * (4f + 10f * land);
            float detail = (Field(seed, x, z, 0.032f, 52) - 0.5f) * (2f + 4f * belt);
            float height = continent + mountain + rolling + detail;

            // Warped river & valley corridor
            float river = Mathf.Abs(Field(seed, wx, wz, 0.0038f, 61) - 0.5f);
            float valley = 1f - Smooth(0.015f, 0.075f, river);
            float channel = 1f - Smooth(0.004f, 0.018f, river);
            height = Mathf.Lerp(height, Mathf.Min(height, VoxelChunkData.SeaLevel + 4f), valley * 0.72f);
            height = Mathf.Lerp(height, Mathf.Min(height, VoxelChunkData.SeaLevel - 4f), channel * Smooth(0.30f, 0.48f, c));

            // Smoothly sculpt the origin hill for the GI Landmark Cave (X,Z in [-6..6], top Y=47)
            // and the scenic front overlook terrace (Z in [-15..-7], Y=40).
            float distCave = Mathf.Max(Mathf.Abs(x) - 7f, Mathf.Abs(z) - 7f);
            if (distCave < 12f)
            {
                float hillBlend = 1f - Smooth(0f, 12f, Mathf.Max(0f, distCave));
                height = Mathf.Lerp(height, CaveCeilingY + 1f, hillBlend);
            }

            // Scenic terrace in front of the cave (-8 <= x <= 8, -16 <= z <= -7)
            float dxTerrace = Mathf.Max(0f, Mathf.Abs(x) - 6f);
            float dzTerrace = z < -15 ? (-15f - z) : (z > -7 ? (z - -7f) : 0f);
            float distTerrace = Mathf.Sqrt(dxTerrace * dxTerrace + dzTerrace * dzTerrace);
            if (distTerrace < 8f && z < -6)
            {
                float terraceBlend = 1f - Smooth(0f, 8f, distTerrace);
                height = Mathf.Lerp(height, CaveFloorY, terraceBlend);
            }

            return Mathf.Clamp(Mathf.FloorToInt(height), 4, VoxelChunkData.Height - 20);
        }

        public static Biome BiomeAt(int seed, int x, int z, int height)
        {
            // Keep origin landmark area in lush Forest / Plains so grass & trees frame the overlook.
            if (x * x + z * z < 28 * 28 && height >= VoxelChunkData.SeaLevel)
                return Biome.Forest;

            float heat = Field(seed, x, z, 0.0032f, 81);
            float moisture = Field(seed, x, z, 0.0036f, 82);

            if (height < VoxelChunkData.SeaLevel - 2)
                return heat > 0.56f ? Biome.CoralReef : Biome.Ocean;

            float temp = heat - Mathf.Max(0f, height - 62f) * 0.0085f;
            if (temp < 0.24f || height > 84) return Biome.Snow;
            if (temp < 0.38f) return moisture > 0.48f ? Biome.Taiga : Biome.BirchForest;
            if (heat > 0.64f) return moisture < 0.44f ? Biome.Desert : moisture > 0.58f ? Biome.Jungle : Biome.Savanna;
            if (moisture > 0.64f && height < VoxelChunkData.SeaLevel + 7) return Biome.Swamp;
            return moisture > 0.54f ? Biome.Forest : moisture > 0.46f ? Biome.BirchForest : Biome.Plains;
        }

        public static Biome BiomeAt(int seed, int x, int z) => BiomeAt(seed, x, z, SurfaceHeight(seed, x, z));

        private static Block SurfaceBlock(int seed, int x, int z, int s, Biome b)
        {
            if (s <= VoxelChunkData.SeaLevel + 1)
                return b == Biome.Ocean && Hash(seed, x, 2, z) % 4 == 0 ? Block.Gravel : Block.Sand;

            switch (b)
            {
                case Biome.Desert: return Block.Sand;
                case Biome.Snow: return Block.SnowGrass;
                case Biome.Taiga: return Block.Podzol;
                case Biome.Swamp: return Block.Mud;
                default: return Block.Grass;
            }
        }

        private static Block NaturalBlock(int seed, int x, int y, int z, int s, Block surfaceBlock, float caveVal)
        {
            if (y == 0) return Block.Bedrock;
            if (y > s) return y <= VoxelChunkData.SeaLevel ? Block.Water : Block.Air;

            // Natural 3D caves (skip inside landmark hill envelope so landmark cave stays clean)
            bool nearLandmark = Mathf.Abs(x) <= 10 && Mathf.Abs(z) <= 10 && y >= CaveFloorY - 2 && y <= CaveCeilingY + 3;
            if (!nearLandmark && y < s - 4 && y > 3 && caveVal > 0.72f)
                return Block.Air;

            if (y == s) return surfaceBlock;
            if (y > s - 4)
                return surfaceBlock == Block.Stone ? Block.Stone : surfaceBlock == Block.Sand ? Block.Sandstone : Block.Dirt;

            uint h = Hash(seed, x, y, z);
            if (y < 14 && h % 107 == 0) return Block.DiamondOre;
            if (y < 24 && h % 89 == 0) return Block.GoldOre;
            if (h % 79 == 0) return Block.Iron;
            if (h % 63 == 0) return Block.CopperOre;
            if (h % 43 == 0) return Block.Coal;
            if (y < 12) return Block.Deepslate;

            float strata = Field(seed, x + y, z - y, 0.045f, 99);
            return strata < 0.22f ? Block.Granite : strata > 0.78f ? Block.Diorite : Block.Stone;
        }

        public static VoxelChunkData GenerateChunk(int seed, Vector2Int coord)
        {
            var chunk = new VoxelChunkData(coord);
            int ox = coord.x * VoxelChunkData.Size;
            int oz = coord.y * VoxelChunkData.Size;

            int maxSurface = 0;
            for (int x = -1; x <= VoxelChunkData.Size; x++)
            {
                for (int z = -1; z <= VoxelChunkData.Size; z++)
                {
                    int wx = ox + x;
                    int wz = oz + z;
                    int col = VoxelChunkData.Column(x, z);
                    int h = SurfaceHeight(seed, wx, wz);
                    chunk.Surfaces[col] = h;
                    chunk.Biomes[col] = BiomeAt(seed, wx, wz, h);
                    if (h > maxSurface) maxSurface = h;
                }
            }

            // Precompute separable cave noise terms per axis (fast & deterministic)
            int caveMaxY = Mathf.Min(VoxelChunkData.Height - 1, Mathf.Max(5, maxSurface - 4));
            var caveX = new float[VoxelChunkData.Width * (caveMaxY + 1)];
            var caveZ = new float[VoxelChunkData.Width * (caveMaxY + 1)];
            float seedOff = seed % 1000;
            for (int axis = -1; axis <= VoxelChunkData.Size; axis++)
            {
                int row = (axis + 1) * (caveMaxY + 1);
                for (int y = 4; y <= caveMaxY; y++)
                {
                    caveX[row + y] = Mathf.PerlinNoise((ox + axis + seedOff) * 0.065f, y * 0.095f) * 0.5f;
                    caveZ[row + y] = Mathf.PerlinNoise((oz + axis) * 0.065f, (y + seedOff) * 0.095f) * 0.5f;
                }
            }

            for (int x = -1; x <= VoxelChunkData.Size; x++)
            {
                for (int z = -1; z <= VoxelChunkData.Size; z++)
                {
                    int wx = ox + x;
                    int wz = oz + z;
                    int col = VoxelChunkData.Column(x, z);
                    int s = chunk.Surfaces[col];
                    Biome biome = chunk.Biomes[col];
                    Block surfBlock = SurfaceBlock(seed, wx, wz, s, biome);
                    int top = Mathf.Max(s, VoxelChunkData.SeaLevel);

                    chunk.SetLocal(x, -1, z, Block.Bedrock);
                    for (int y = 0; y <= top; y++)
                    {
                        float cv = (y >= 4 && y <= caveMaxY)
                            ? caveX[(x + 1) * (caveMaxY + 1) + y] + caveZ[(z + 1) * (caveMaxY + 1) + y]
                            : 0f;
                        chunk.SetLocal(x, y, z, NaturalBlock(seed, wx, y, wz, s, surfBlock, cv));
                    }

                    // Skip surface flora directly on top of the landmark cave roof / front terrace
                    bool onLandmarkClearance = Mathf.Abs(wx) <= 7 && wz >= -15 && wz <= 7;
                    if (onLandmarkClearance)
                        continue;

                    uint hash = Hash(seed, wx, 7, wz);
                    if (s < VoxelChunkData.SeaLevel - 2)
                    {
                        if (hash % 5 == 0) chunk.SetLocal(x, s + 1, z, Block.Seagrass);
                        if (hash % 19 == 0)
                        {
                            int kelpTop = Mathf.Min(VoxelChunkData.SeaLevel, s + 3 + (int)(hash % 6));
                            for (int y = s + 1; y < kelpTop; y++) chunk.SetLocal(x, y, z, Block.Kelp);
                        }
                        if (biome == Biome.CoralReef && hash % 9 == 0)
                        {
                            chunk.SetLocal(x, s + 1, z, (Block)((int)Block.TubeCoralBlock + (int)(hash % 5)));
                            chunk.SetLocal(x, s + 2, z, (Block)((int)Block.TubeCoral + (int)(hash % 5)));
                        }
                        if (hash % 67 == 0) chunk.SetLocal(x, s + 1, z, Block.SeaPickle);
                    }
                    else if (s >= VoxelChunkData.SeaLevel + 2)
                    {
                        if (biome == Biome.Desert)
                        {
                            if (hash % 97 == 0)
                                for (int dy = 1; dy <= 2 + (int)(hash % 3); dy++) chunk.SetLocal(x, s + dy, z, Block.Cactus);
                            else if (hash % 25 == 0)
                                chunk.SetLocal(x, s + 1, z, Block.DeadBush);
                        }
                        else if (biome != Biome.Snow)
                        {
                            if (hash % 5 == 0)
                                chunk.SetLocal(x, s + 1, z, biome == Biome.Taiga || biome == Biome.Jungle ? Block.Fern : Block.ShortGrass);
                            if (hash % 43 == 0)
                                chunk.SetLocal(x, s + 1, z, biome == Biome.Swamp ? Block.Orchid : (hash % 2 == 0 ? Block.Poppy : Block.Dandelion));
                        }
                    }

                    if (s == VoxelChunkData.SeaLevel && hash % 17 == 0)
                        for (int dy = 1; dy <= 3; dy++) chunk.SetLocal(x, s + dy, z, Block.SugarCane);
                    if (biome == Biome.Snow && s < VoxelChunkData.SeaLevel)
                        chunk.SetLocal(x, VoxelChunkData.SeaLevel, z, Block.Ice);
                    if (biome == Biome.Swamp && s < VoxelChunkData.SeaLevel && hash % 13 == 0)
                        chunk.SetLocal(x, VoxelChunkData.SeaLevel + 1, z, Block.LilyPad);
                }
            }

            // Deterministic cross-chunk trees
            int minGx = Mathf.FloorToInt((ox - 7) / 5f);
            int maxGx = Mathf.FloorToInt((ox + 22) / 5f);
            int minGz = Mathf.FloorToInt((oz - 7) / 5f);
            int maxGz = Mathf.FloorToInt((oz + 22) / 5f);
            for (int gx = minGx; gx <= maxGx; gx++)
            {
                for (int gz = minGz; gz <= maxGz; gz++)
                {
                    uint h = Hash(seed, gx, 91, gz);
                    int tx = gx * 5 + (int)(h % 3);
                    int tz = gz * 5 + (int)(h / 3 % 3);
                    // Keep landmark cave & front terrace clear of tree trunks/canopies
                    if (Mathf.Abs(tx) <= 10 && tz >= -17 && tz <= 10)
                        continue;

                    int s = SurfaceHeight(seed, tx, tz);
                    if (s <= VoxelChunkData.SeaLevel + 1) continue;
                    Biome biome = BiomeAt(seed, tx, tz, s);
                    float chance = biome == Biome.Jungle ? 0.80f
                        : (biome == Biome.Forest || biome == Biome.Taiga || biome == Biome.BirchForest) ? 0.56f
                        : biome == Biome.Swamp ? 0.32f : 0.08f;
                    if (biome == Biome.Desert || (biome == Biome.Snow && h % 3 != 0) || (h % 100) / 100f > chance)
                        continue;

                    Block log = Block.Log, leaves = Block.Leaves;
                    if (biome == Biome.BirchForest) { log = Block.BirchLog; leaves = Block.BirchLeaves; }
                    else if (biome == Biome.Taiga || biome == Biome.Snow) { log = Block.SpruceLog; leaves = Block.SpruceLeaves; }
                    else if (biome == Biome.Jungle) { log = Block.JungleLog; leaves = Block.JungleLeaves; }
                    else if (biome == Biome.Savanna) { log = Block.AcaciaLog; leaves = Block.AcaciaLeaves; }

                    int trunk = 5 + (int)(h % 3) + (biome == Biome.Jungle ? 3 : 0);
                    int low = (biome == Biome.Taiga || biome == Biome.Snow) ? 2 : trunk - 2;
                    for (int dy = low; dy <= trunk + 2; dy++)
                    {
                        int radius = biome == Biome.Savanna ? 3
                            : (biome == Biome.Taiga || biome == Biome.Snow) ? Mathf.Min(3, 1 + (trunk + 1 - dy) / 2)
                            : (dy >= trunk + 1 ? 1 : 2);
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            for (int dz = -radius; dz <= radius; dz++)
                            {
                                if (Mathf.Abs(dx) + Mathf.Abs(dz) > radius * 1.7f) continue;
                                chunk.SetVegetation(tx + dx - ox, s + dy, tz + dz - oz, leaves);
                            }
                        }
                    }
                    for (int dy = 1; dy <= trunk; dy++)
                        chunk.SetLocal(tx - ox, s + dy, tz - oz, log);
                }
            }

            // Carve & decorate the GI Landmark Cave at origin (X,Z in [-6..6], Y in [40..46]).
            StampLandmarkCave(chunk, ox, oz);

            return chunk;
        }

        private static void StampLandmarkCave(VoxelChunkData chunk, int ox, int oz)
        {
            // Fast bounding-box rejection for chunks far from origin.
            if (ox + VoxelChunkData.Size + 1 < -CaveHalfExtent - 1 || ox - 1 > CaveHalfExtent + 1 ||
                oz + VoxelChunkData.Size + 1 < -CaveHalfExtent - 2 || oz - 1 > CaveHalfExtent + 1)
                return;

            for (int x = -1; x <= VoxelChunkData.Size; x++)
            {
                int wx = ox + x;
                if (wx < -CaveHalfExtent || wx > CaveHalfExtent) continue;

                for (int z = -1; z <= VoxelChunkData.Size; z++)
                {
                    int wz = oz + z;
                    if (wz < -CaveHalfExtent || wz > CaveHalfExtent) continue;

                    // Floor (Y = 40): 1:1 Cornell Box matte-satin White Ceramic Tile floor bordered by Stone Bricks
                    bool border = Mathf.Abs(wx) == CaveHalfExtent || Mathf.Abs(wz) == CaveHalfExtent;
                    chunk.SetLocal(x, CaveFloorY, z, border ? Block.StoneBricks : Block.CornellWhiteTile);

                    // Interior & Walls (Y = 41..45): Classic 1:1 Cornell Box (Red left, Green right, White back)
                    for (int y = CaveFloorY + 1; y < CaveCeilingY; y++)
                    {
                        if (wx == -CaveHalfExtent)
                            chunk.SetLocal(x, y, z, Block.CornellRedTile);    // Classic Cornell Box Red ceramic tile left wall
                        else if (wx == CaveHalfExtent)
                            chunk.SetLocal(x, y, z, Block.CornellGreenTile);  // Classic Cornell Box Green ceramic tile right wall
                        else if (wz == CaveHalfExtent)
                            chunk.SetLocal(x, y, z, Block.CornellWhiteTile);  // Neutral White ceramic tile back wall
                        else if (wz == -CaveHalfExtent)
                            chunk.SetLocal(x, y, z, Block.StoneBricks);       // Front facade (3x3 doorway toggleable)
                        else
                            chunk.SetLocal(x, y, z, Block.Air);
                    }

                    // Ceiling (Y = 46): neutral White Ceramic Tile interior ceiling bordered by Stone Bricks
                    chunk.SetLocal(x, CaveCeilingY, z, border ? Block.StoneBricks : Block.CornellWhiteTile);

                    // Clear terrain mound above the ENTIRE 11x11 interior roof ([-5..5]) so opening the roof exposes the whole house to the sky!
                    if (wx >= -CaveHalfExtent + 1 && wx <= CaveHalfExtent - 1 &&
                        wz >= -CaveHalfExtent + 1 && wz <= CaveHalfExtent - 1)
                    {
                        for (int y = CaveCeilingY + 1; y <= CaveCeilingY + 8; y++)
                            chunk.SetLocal(x, y, z, Block.Air);
                    }
                }
            }
        }
    }
}

using System;
using System.Threading;
using UnityEngine;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Thread-safe 16x128x16 chunk block storage with a 1-voxel horizontal/vertical halo (18x130x18).
    /// </summary>
    public sealed class VoxelChunkData
    {
        public const int Size = 16;
        public const int Height = 128;
        public const int SeaLevel = 24;
        public const int Width = Size + 2;      // 18
        public const int Vertical = Height + 2; // 130

        public readonly Vector2Int Coordinate;
        public readonly byte[] Blocks = new byte[Width * Width * Vertical];
        public readonly Biome[] Biomes = new Biome[Width * Width];
        public readonly int[] Surfaces = new int[Width * Width];
        public int Version;

        private int occupiedTop = -1;

        public VoxelChunkData(Vector2Int coordinate)
        {
            Coordinate = coordinate;
        }

        public static int Index(int x, int y, int z) => (x + 1) + Width * ((z + 1) + Width * (y + 1));
        public static int Column(int x, int z) => (x + 1) + Width * (z + 1);
        public static bool Inside(int x, int y, int z) => x >= -1 && x <= Size && z >= -1 && z <= Size && y >= -1 && y <= Height;

        public int OccupiedTop
        {
            get
            {
                int top = Volatile.Read(ref occupiedTop);
                if (top >= 0) return top;
                top = 0;
                int plane = Width * Width;
                for (int i = Blocks.Length - 1; i >= plane; i--)
                {
                    if (Blocks[i] != 0)
                    {
                        top = Math.Min(Height - 1, i / plane - 1);
                        break;
                    }
                }
                Interlocked.CompareExchange(ref occupiedTop, top, -1);
                return top;
            }
        }

        public Block GetLocal(int x, int y, int z)
        {
            if (Inside(x, y, z))
                return (Block)Blocks[Index(x, y, z)];
            return y < 0 ? Block.Bedrock : Block.Air;
        }

        public void SetLocal(int x, int y, int z, Block b)
        {
            if (!Inside(x, y, z))
                return;
            Blocks[Index(x, y, z)] = (byte)b;
            Volatile.Write(ref occupiedTop, -1);
        }

        public void SetVegetation(int x, int y, int z, Block b)
        {
            if (Inside(x, y, z) && VoxelBlockCatalog.Replaceable(GetLocal(x, y, z)))
                SetLocal(x, y, z, b);
        }

        public VoxelChunkData Snapshot()
        {
            var copy = new VoxelChunkData(Coordinate)
            {
                Version = Version,
                occupiedTop = Volatile.Read(ref occupiedTop)
            };
            Array.Copy(Blocks, copy.Blocks, Blocks.Length);
            Array.Copy(Biomes, copy.Biomes, Biomes.Length);
            Array.Copy(Surfaces, copy.Surfaces, Surfaces.Length);
            return copy;
        }
    }
}

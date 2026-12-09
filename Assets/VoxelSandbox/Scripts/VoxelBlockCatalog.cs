using System;
using System.Collections.Generic;
using UnityEngine;

namespace Collection.VoxelSandbox
{
    public enum Block : byte
    {
        Air, Grass, Dirt, Stone, Sand, Log, Leaves, Planks, Cobble, Glass, Bricks, Coal, Iron, Bedrock, Water,
        BirchLog, BirchLeaves, BirchPlanks, SpruceLog, SpruceLeaves, SprucePlanks,
        JungleLog, JungleLeaves, JunglePlanks, AcaciaLog, AcaciaLeaves, AcaciaPlanks,
        DarkOakLog, DarkOakLeaves, DarkOakPlanks, Snow, SnowGrass, Podzol, Mud, Moss,
        RedSand, Sandstone, Gravel, Deepslate, CopperOre, GoldOre, DiamondOre, EmeraldOre,
        Obsidian, Ice, PackedIce, Terracotta, StoneBricks, MossyCobble, MossyBricks, Andesite, Diorite, Granite,
        WhiteWool, BlackWool, RedWool, BlueWool, CornellWhiteTile, CornellRedTile, CornellGreenTile,
        GoldBlock, IronBlock, CopperBlock, DiamondBlock,
        Glowstone, SeaLantern, WhiteLight, Amethyst, Calcite,
        ShortGrass, Fern, Poppy, Dandelion, Orchid, Cactus, DeadBush, SugarCane,
        Seagrass, Kelp, TubeCoral, BrainCoral, BubbleCoral, FireCoral, HornCoral,
        TubeCoralBlock, BrainCoralBlock, BubbleCoralBlock, FireCoralBlock, HornCoralBlock, SeaPickle, LilyPad
    }

    public enum Biome : byte
    {
        Plains, Forest, BirchForest, Taiga, Desert, Jungle, Savanna, Snow, Swamp, Ocean, CoralReef
    }

    public enum BlockShape : byte
    {
        Cube, Cross, Cactus, Lily
    }

    public sealed class BlockDefinition
    {
        public readonly string IdName;
        public readonly string DisplayName;
        public readonly string Side;
        public readonly string Top;
        public readonly string Bottom;
        public readonly BlockShape Shape;
        public readonly bool Foliage;
        public readonly bool Aquatic;

        public BlockDefinition(string idName, string displayName, string side, string top, string bottom,
            BlockShape shape, bool foliage, bool aquatic)
        {
            IdName = idName;
            DisplayName = displayName;
            Side = side;
            Top = top ?? side;
            Bottom = bottom ?? side;
            Shape = shape;
            Foliage = foliage;
            Aquatic = aquatic;
        }
    }

    public static class VoxelBlockCatalog
    {
        public const int AtlasColumns = 12;
        public const int AtlasRows = 12;
        public const int TileSize = 64;
        public const int Padding = 2;
        public const int Stride = TileSize + Padding * 2; // 68

        public static readonly Dictionary<Block, BlockDefinition> Definitions = new Dictionary<Block, BlockDefinition>(96);
        public static readonly Block[] DefaultHotbar =
        {
            Block.CornellWhiteTile, Block.CornellRedTile, Block.CornellGreenTile, Block.StoneBricks, Block.Planks,
            Block.Glass, Block.GoldBlock, Block.WhiteLight, Block.Glowstone
        };

        public static readonly string[] Textures;
        public static readonly Block[] Available;
        private static readonly Dictionary<string, int> TileLookup = new Dictionary<string, int>(144);

        // Fast O(1) arrays safe for worker threads (no dictionary lookups in hot loops).
        public static readonly bool[] IsSolid = new bool[256];
        public static readonly bool[] IsTransparent = new bool[256];
        public static readonly bool[] IsPlant = new bool[256];
        public static readonly bool[] IsFoliage = new bool[256];
        public static readonly bool[] IsAquatic = new bool[256];
        public static readonly BlockShape[] Shapes = new BlockShape[256];
        public static readonly float[] EmissionStrength = new float[256];
        public static readonly Vector3[] EmissionColor = new Vector3[256];
        public static readonly int[,] FaceTile = new int[256, 6];
        public static readonly BlockDefinition[] DefById = new BlockDefinition[256];

        static VoxelBlockCatalog()
        {
            void Add(Block id, string cnName, string texture, string top = null, string bottom = null,
                BlockShape shape = BlockShape.Cube, bool foliage = false, bool aquatic = false)
            {
                Definitions.Add(id, new BlockDefinition(id.ToString(), cnName, texture, top, bottom, shape, foliage, aquatic));
            }

            Add(Block.Grass, "草方块", "grass_block_side", "grass_block_top", "dirt");
            Add(Block.Dirt, "泥土", "dirt");
            Add(Block.Stone, "石头", "stone");
            Add(Block.Sand, "沙子", "sand");
            Add(Block.Log, "橡木原木", "oak_log", "oak_log_top");
            Add(Block.Leaves, "橡树树叶", "oak_leaves", foliage: true);
            Add(Block.Planks, "橡木木板", "oak_planks");
            Add(Block.Cobble, "圆石", "cobblestone");
            Add(Block.Glass, "玻璃", "glass");
            Add(Block.Bricks, "红砖", "bricks");
            Add(Block.Coal, "煤矿石", "coal_ore");
            Add(Block.Iron, "铁矿石", "iron_ore");
            Add(Block.Bedrock, "基岩", "bedrock");
            Add(Block.Water, "水", "water_still");

            string[] woods = { "birch", "spruce", "jungle", "acacia", "dark_oak" };
            string[] woodCn = { "白桦", "云杉", "丛林", "金合欢", "深色橡木" };
            for (int i = 0; i < woods.Length; i++)
            {
                var logId = (Block)((int)Block.BirchLog + i * 3);
                Add(logId, woodCn[i] + "原木", woods[i] + "_log", woods[i] + "_log_top");
                Add((Block)((int)logId + 1), woodCn[i] + "树叶", woods[i] + "_leaves", foliage: true);
                Add((Block)((int)logId + 2), woodCn[i] + "木板", woods[i] + "_planks");
            }

            Add(Block.Snow, "雪块", "snow");
            Add(Block.SnowGrass, "覆雪草块", "grass_block_snow", "snow", "dirt");
            Add(Block.Podzol, "灰化土", "podzol_side", "podzol_top", "dirt");
            Add(Block.Mud, "泥巴", "mud");
            Add(Block.Moss, "苔藓块", "moss_block");
            Add(Block.RedSand, "红沙", "red_sand");
            Add(Block.Sandstone, "砂岩", "sandstone", "sandstone_top", "sandstone_bottom");
            Add(Block.Gravel, "沙砾", "gravel");
            Add(Block.Deepslate, "深板岩", "deepslate", "deepslate_top");
            Add(Block.CopperOre, "铜矿石", "copper_ore");
            Add(Block.GoldOre, "金矿石", "gold_ore");
            Add(Block.DiamondOre, "钻石矿石", "diamond_ore");
            Add(Block.EmeraldOre, "绿宝石矿石", "emerald_ore");
            Add(Block.Obsidian, "黑曜石", "obsidian");
            Add(Block.Ice, "冰", "ice");
            Add(Block.PackedIce, "浮冰", "packed_ice");
            Add(Block.Terracotta, "陶瓦", "terracotta");
            Add(Block.StoneBricks, "石砖", "stone_bricks");
            Add(Block.MossyCobble, "苔石", "mossy_cobblestone");
            Add(Block.MossyBricks, "苔石砖", "mossy_stone_bricks");
            Add(Block.Andesite, "安山岩", "andesite");
            Add(Block.Diorite, "闪长岩", "diorite");
            Add(Block.Granite, "花岗岩", "granite");
            Add(Block.WhiteWool, "白色羊毛", "white_wool");
            Add(Block.BlackWool, "黑色羊毛", "black_wool");
            Add(Block.RedWool, "红色羊毛", "red_wool");
            Add(Block.BlueWool, "青蓝羊毛", "blue_wool");
            Add(Block.CornellWhiteTile, "康奈尔白瓷砖", "cornell_white_tile");
            Add(Block.CornellRedTile, "康奈尔红瓷砖", "cornell_red_tile");
            Add(Block.CornellGreenTile, "康奈尔绿瓷砖", "cornell_green_tile");
            Add(Block.GoldBlock, "金块", "gold_block");
            Add(Block.IronBlock, "铁块", "iron_block");
            Add(Block.CopperBlock, "铜块", "copper_block");
            Add(Block.DiamondBlock, "钻石块", "diamond_block");
            Add(Block.Glowstone, "萤石", "glowstone");
            Add(Block.SeaLantern, "海晶灯", "sea_lantern");
            Add(Block.WhiteLight, "纯白灯板", "cornell_white_light");
            Add(Block.Amethyst, "紫水晶块", "amethyst_block");
            Add(Block.Calcite, "方解石", "calcite");
            Add(Block.ShortGrass, "草", "short_grass", shape: BlockShape.Cross, foliage: true);
            Add(Block.Fern, "蕨", "fern", shape: BlockShape.Cross, foliage: true);
            Add(Block.Poppy, "虞美人", "poppy", shape: BlockShape.Cross);
            Add(Block.Dandelion, "蒲公英", "dandelion", shape: BlockShape.Cross);
            Add(Block.Orchid, "兰花", "blue_orchid", shape: BlockShape.Cross);
            Add(Block.Cactus, "仙人掌", "cactus_side", "cactus_top", "cactus_bottom", BlockShape.Cactus);
            Add(Block.DeadBush, "枯灌木", "dead_bush", shape: BlockShape.Cross);
            Add(Block.SugarCane, "甘蔗", "sugar_cane", shape: BlockShape.Cross, foliage: true);
            Add(Block.Seagrass, "海草", "seagrass", shape: BlockShape.Cross, foliage: true, aquatic: true);
            Add(Block.Kelp, "海带", "kelp", shape: BlockShape.Cross, foliage: true, aquatic: true);

            string[] corals = { "tube", "brain", "bubble", "fire", "horn" };
            string[] coralCn = { "管珊瑚", "脑纹珊瑚", "气泡珊瑚", "火珊瑚", "鹿角珊瑚" };
            for (int i = 0; i < 5; i++)
            {
                Add((Block)((int)Block.TubeCoral + i), coralCn[i], corals[i] + "_coral", shape: BlockShape.Cross, aquatic: true);
                Add((Block)((int)Block.TubeCoralBlock + i), coralCn[i] + "块", corals[i] + "_coral_block", aquatic: true);
            }

            Add(Block.SeaPickle, "海泡菜", "sea_pickle", shape: BlockShape.Cross, aquatic: true);
            Add(Block.LilyPad, "睡莲", "lily_pad", shape: BlockShape.Lily, foliage: true);

            var textures = new List<string>(144);
            var available = new List<Block>(96);
            foreach (var pair in Definitions)
            {
                var def = pair.Value;
                RegisterTile(def.Side, textures);
                RegisterTile(def.Top, textures);
                RegisterTile(def.Bottom, textures);
                if (pair.Key != Block.Water && pair.Key != Block.Bedrock)
                    available.Add(pair.Key);
            }

            Textures = textures.ToArray();
            Available = available.ToArray();
            if (Textures.Length > AtlasColumns * AtlasRows)
                throw new InvalidOperationException("Voxel atlas capacity exceeded.");

            // Populate fast lookup tables.
            IsTransparent[0] = true;
            foreach (var pair in Definitions)
            {
                int id = (int)pair.Key;
                var def = pair.Value;
                DefById[id] = def;
                Shapes[id] = def.Shape;
                IsFoliage[id] = def.Foliage;
                IsAquatic[id] = def.Aquatic;
                IsPlant[id] = def.Shape == BlockShape.Cross || def.Shape == BlockShape.Lily;
                IsSolid[id] = pair.Key != Block.Air && pair.Key != Block.Water && !IsPlant[id];
                IsTransparent[id] = !IsSolid[id] || pair.Key == Block.Glass || pair.Key == Block.Ice || def.Foliage;

                if (pair.Key == Block.Glowstone)
                {
                    EmissionStrength[id] = 8.0f;
                    EmissionColor[id] = new Vector3(1.0f, 0.74f, 0.36f) * 10.0f;
                }
                else if (pair.Key == Block.SeaLantern)
                {
                    EmissionStrength[id] = 7.5f;
                    EmissionColor[id] = new Vector3(0.42f, 0.88f, 1.0f) * 9.5f;
                }
                else if (pair.Key == Block.WhiteLight)
                {
                    EmissionStrength[id] = 10.0f;
                    EmissionColor[id] = new Vector3(18.0f, 18.0f, 18.0f); // Strong pure-white HDR emission for vivid Cornell Box GI color bleeding
                }
                else if (pair.Key == Block.SeaPickle)
                {
                    EmissionStrength[id] = 2.5f;
                    EmissionColor[id] = new Vector3(0.58f, 0.95f, 0.58f) * 3.5f;
                }

                for (int face = 0; face < 6; face++)
                {
                    string texName = face == 2 ? def.Top : face == 3 ? def.Bottom : def.Side;
                    FaceTile[id, face] = TileLookup[texName];
                }
            }
        }

        private static void RegisterTile(string name, List<string> textures)
        {
            if (!TileLookup.ContainsKey(name))
            {
                TileLookup.Add(name, textures.Count);
                textures.Add(name);
            }
        }

        public static void Warmup()
        {
            _ = IsSolid[0];
        }

        public static bool Solid(Block b) => IsSolid[(int)b];
        public static bool Transparent(Block b) => IsTransparent[(int)b];
        public static bool Plant(Block b) => IsPlant[(int)b];
        public static bool Aquatic(Block b) => IsAquatic[(int)b];
        public static bool Targetable(Block b) => b != Block.Air && b != Block.Water;
        public static bool Replaceable(Block b) => b == Block.Air || b == Block.Water || IsPlant[(int)b];

        public static string DisplayName(Block b)
        {
            if (b == Block.Air) return "空手";
            var def = DefById[(int)b];
            return def != null ? def.DisplayName : b.ToString();
        }

        public static string BiomeName(Biome biome)
        {
            switch (biome)
            {
                case Biome.Plains: return "平原";
                case Biome.Forest: return "森林";
                case Biome.BirchForest: return "白桦林";
                case Biome.Taiga: return "针叶林";
                case Biome.Desert: return "沙漠";
                case Biome.Jungle: return "丛林";
                case Biome.Savanna: return "稀树草原";
                case Biome.Snow: return "雪地";
                case Biome.Swamp: return "沼泽";
                case Biome.Ocean: return "海洋";
                case Biome.CoralReef: return "珊瑚礁";
                default: return biome.ToString();
            }
        }

        public static Color Tint(Block b, int face, Biome biome = Biome.Forest)
        {
            if (b == Block.Water)
            {
                switch (biome)
                {
                    case Biome.Swamp: return new Color(0.35f, 0.46f, 0.36f);
                    case Biome.CoralReef: return new Color(0.24f, 0.80f, 0.90f);
                    case Biome.Snow:
                    case Biome.Taiga: return new Color(0.22f, 0.34f, 0.80f);
                    default: return new Color(0.22f, 0.46f, 0.86f);
                }
            }

            if ((b == Block.Grass && face == 2) || IsFoliage[(int)b])
            {
                switch (biome)
                {
                    case Biome.Savanna:
                    case Biome.Desert: return new Color(0.68f, 0.70f, 0.30f);
                    case Biome.Taiga:
                    case Biome.Snow: return new Color(0.35f, 0.57f, 0.46f);
                    case Biome.Swamp: return new Color(0.37f, 0.53f, 0.23f);
                    default: return new Color(0.46f, 0.72f, 0.28f);
                }
            }

            return Color.white;
        }
    }
}

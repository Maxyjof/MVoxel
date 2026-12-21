using System.Text;
using MVoxel.Voxels;

namespace MVoxel.Voxels.Minecraft;

/// <summary>
/// 方块名到渲染颜色的映射表，未收录方块回退到确定性灰调色
/// </summary>
public static class MinecraftBlockColors
{
    private struct BlockInfo
    {
        public Rgba32 Color;
        public bool Translucent;
        public bool Emissive;
    }

    internal static readonly string[] DyeNames =
    [
        "white", "orange", "magenta", "light_blue", "yellow", "lime", "pink", "gray",
        "light_gray", "cyan", "purple", "blue", "brown", "green", "red", "black"
    ];

    private static readonly Dictionary<string, BlockInfo> _blocks = Build();

    /// <summary>
    /// 已收录方块数量
    /// </summary>
    public static int Count => _blocks.Count;

    /// <summary>
    /// 判断方块是否已被收录
    /// </summary>
    /// <param name="blockName">方块全名，如 minecraft:stone</param>
    /// <returns>已收录时为真</returns>
    public static bool IsKnown(string blockName) =>
        blockName is not null && _blocks.ContainsKey(blockName);

    /// <summary>
    /// 取方块颜色，未收录时返回确定性回退色
    /// </summary>
    /// <param name="blockName">方块全名</param>
    /// <returns>方块 RGBA 颜色</returns>
    public static Rgba32 ColorOf(string blockName)
    {
        if (blockName is null)
        {
            throw new ArgumentNullException(nameof(blockName));
        }

        if (_blocks.TryGetValue(blockName, out var info))
        {
            return info.Color;
        }

        return Fallback(blockName);
    }

    /// <summary>
    /// 判断方块是否半透明，如玻璃与水
    /// </summary>
    /// <param name="blockName">方块全名</param>
    /// <returns>半透明时为真</returns>
    public static bool IsTranslucent(string blockName) => Flag(blockName, info => info.Translucent);

    /// <summary>
    /// 判断方块是否自发光，如萤石与熔岩
    /// </summary>
    /// <param name="blockName">方块全名</param>
    /// <returns>自发光时为真</returns>
    public static bool IsEmissive(string blockName) => Flag(blockName, info => info.Emissive);

    private static bool Flag(string blockName, Func<BlockInfo, bool> selector)
    {
        if (blockName is null)
        {
            throw new ArgumentNullException(nameof(blockName));
        }

        return _blocks.TryGetValue(blockName, out var info) && selector(info);
    }

    private static Rgba32 Fallback(string blockName)
    {
        var hash = 2166136261u;
        foreach (var character in blockName)
        {
            hash ^= (byte)character;
            hash *= 16777619u;
        }

        var red = (byte)(105 + (hash & 0x1F));
        var green = (byte)(105 + ((hash >> 8) & 0x1F));
        var blue = (byte)(105 + ((hash >> 16) & 0x1F));
        return new Rgba32(red, green, blue, 255);
    }

    private static Dictionary<string, BlockInfo> Build()
    {
        var table = new Dictionary<string, BlockInfo>(StringComparer.Ordinal)
        {
            // 石头与深板岩
            { "minecraft:stone", new() { Color = new(127, 127, 127) } },
            { "minecraft:granite", new() { Color = new(156, 107, 88) } },
            { "minecraft:polished_granite", new() { Color = new(166, 117, 98) } },
            { "minecraft:diorite", new() { Color = new(196, 196, 196) } },
            { "minecraft:polished_diorite", new() { Color = new(206, 206, 206) } },
            { "minecraft:andesite", new() { Color = new(139, 139, 139) } },
            { "minecraft:polished_andesite", new() { Color = new(149, 149, 149) } },
            { "minecraft:deepslate", new() { Color = new(75, 75, 75) } },
            { "minecraft:cobbled_deepslate", new() { Color = new(66, 66, 66) } },
            { "minecraft:polished_deepslate", new() { Color = new(82, 82, 82) } },
            { "minecraft:deepslate_bricks", new() { Color = new(70, 70, 70) } },
            { "minecraft:deepslate_tiles", new() { Color = new(78, 78, 78) } },
            { "minecraft:cracked_deepslate_bricks", new() { Color = new(72, 72, 72) } },
            { "minecraft:cobblestone", new() { Color = new(138, 138, 138) } },
            { "minecraft:mossy_cobblestone", new() { Color = new(122, 139, 107) } },
            { "minecraft:stone_bricks", new() { Color = new(131, 147, 156) } },
            { "minecraft:mossy_stone_bricks", new() { Color = new(121, 137, 126) } },
            { "minecraft:cracked_stone_bricks", new() { Color = new(124, 140, 149) } },
            { "minecraft:chiseled_stone_bricks", new() { Color = new(135, 151, 160) } },
            { "minecraft:tuff", new() { Color = new(107, 107, 107) } },
            { "minecraft:calcite", new() { Color = new(224, 224, 224) } },
            { "minecraft:basalt", new() { Color = new(75, 75, 85) } },
            { "minecraft:polished_basalt", new() { Color = new(85, 85, 95) } },
            { "minecraft:smooth_basalt", new() { Color = new(60, 60, 70) } },
            { "minecraft:blackstone", new() { Color = new(43, 43, 43) } },
            { "minecraft:netherrack", new() { Color = new(107, 48, 48) } },

            // 砖块
            { "minecraft:brick", new() { Color = new(176, 74, 58) } },
            { "minecraft:nether_bricks", new() { Color = new(75, 43, 43) } },
            { "minecraft:red_nether_bricks", new() { Color = new(107, 43, 43) } },
            { "minecraft:end_stone_bricks", new() { Color = new(224, 220, 160) } },

            // 泥土与草
            { "minecraft:dirt", new() { Color = new(139, 111, 71) } },
            { "minecraft:coarse_dirt", new() { Color = new(134, 96, 68) } },
            { "minecraft:grass_block", new() { Color = new(95, 176, 74) } },
            { "minecraft:podzol", new() { Color = new(122, 82, 48) } },
            { "minecraft:mycelium", new() { Color = new(124, 110, 110) } },
            { "minecraft:rooted_dirt", new() { Color = new(120, 96, 60) } },
            { "minecraft:mud", new() { Color = new(112, 90, 58) } },
            { "minecraft:packed_mud", new() { Color = new(122, 100, 66) } },

            // 沙子与砂岩
            { "minecraft:sand", new() { Color = new(219, 203, 143) } },
            { "minecraft:red_sand", new() { Color = new(221, 138, 91) } },
            { "minecraft:sandstone", new() { Color = new(219, 203, 143) } },
            { "minecraft:chiseled_sandstone", new() { Color = new(212, 196, 136) } },
            { "minecraft:cut_sandstone", new() { Color = new(215, 199, 139) } },
            { "minecraft:smooth_sandstone", new() { Color = new(225, 209, 149) } },
            { "minecraft:gravel", new() { Color = new(142, 142, 142) } },
            { "minecraft:clay", new() { Color = new(142, 108, 86) } },

            // 陶瓦十六色
            { "minecraft:terracotta", new() { Color = new(179, 160, 134) } },
            { "minecraft:white_terracotta", new() { Color = new(214, 210, 195) } },
            { "minecraft:orange_terracotta", new() { Color = new(203, 114, 75) } },
            { "minecraft:magenta_terracotta", new() { Color = new(177, 75, 115) } },
            { "minecraft:light_blue_terracotta", new() { Color = new(112, 133, 176) } },
            { "minecraft:yellow_terracotta", new() { Color = new(186, 133, 44) } },
            { "minecraft:lime_terracotta", new() { Color = new(126, 139, 58) } },
            { "minecraft:pink_terracotta", new() { Color = new(193, 119, 132) } },
            { "minecraft:gray_terracotta", new() { Color = new(122, 122, 122) } },
            { "minecraft:light_gray_terracotta", new() { Color = new(163, 163, 163) } },
            { "minecraft:cyan_terracotta", new() { Color = new(79, 124, 124) } },
            { "minecraft:purple_terracotta", new() { Color = new(119, 76, 120) } },
            { "minecraft:blue_terracotta", new() { Color = new(60, 70, 107) } },
            { "minecraft:brown_terracotta", new() { Color = new(110, 70, 48) } },
            { "minecraft:green_terracotta", new() { Color = new(94, 107, 51) } },
            { "minecraft:red_terracotta", new() { Color = new(140, 74, 59) } },
            { "minecraft:black_terracotta", new() { Color = new(49, 38, 21) } },

            // 混凝土十六色
            { "minecraft:white_concrete", new() { Color = new(215, 215, 215) } },
            { "minecraft:orange_concrete", new() { Color = new(240, 118, 7) } },
            { "minecraft:magenta_concrete", new() { Color = new(189, 68, 178) } },
            { "minecraft:light_blue_concrete", new() { Color = new(58, 171, 196) } },
            { "minecraft:yellow_concrete", new() { Color = new(222, 211, 26) } },
            { "minecraft:lime_concrete", new() { Color = new(112, 185, 25) } },
            { "minecraft:pink_concrete", new() { Color = new(216, 113, 166) } },
            { "minecraft:gray_concrete", new() { Color = new(58, 58, 58) } },
            { "minecraft:light_gray_concrete", new() { Color = new(142, 142, 142) } },
            { "minecraft:cyan_concrete", new() { Color = new(22, 156, 156) } },
            { "minecraft:purple_concrete", new() { Color = new(137, 60, 174) } },
            { "minecraft:blue_concrete", new() { Color = new(38, 94, 170) } },
            { "minecraft:brown_concrete", new() { Color = new(101, 71, 50) } },
            { "minecraft:green_concrete", new() { Color = new(76, 122, 14) } },
            { "minecraft:red_concrete", new() { Color = new(142, 18, 25) } },
            { "minecraft:black_concrete", new() { Color = new(29, 29, 29) } },

            // 混凝土粉末十六色
            { "minecraft:white_concrete_powder", new() { Color = new(207, 207, 207) } },
            { "minecraft:orange_concrete_powder", new() { Color = new(226, 110, 6) } },
            { "minecraft:magenta_concrete_powder", new() { Color = new(177, 64, 167) } },
            { "minecraft:light_blue_concrete_powder", new() { Color = new(54, 160, 184) } },
            { "minecraft:yellow_concrete_powder", new() { Color = new(210, 199, 24) } },
            { "minecraft:lime_concrete_powder", new() { Color = new(105, 173, 23) } },
            { "minecraft:pink_concrete_powder", new() { Color = new(203, 106, 156) } },
            { "minecraft:gray_concrete_powder", new() { Color = new(54, 54, 54) } },
            { "minecraft:light_gray_concrete_powder", new() { Color = new(133, 133, 133) } },
            { "minecraft:cyan_concrete_powder", new() { Color = new(20, 146, 146) } },
            { "minecraft:purple_concrete_powder", new() { Color = new(128, 56, 163) } },
            { "minecraft:blue_concrete_powder", new() { Color = new(35, 88, 159) } },
            { "minecraft:brown_concrete_powder", new() { Color = new(94, 66, 46) } },
            { "minecraft:green_concrete_powder", new() { Color = new(71, 114, 13) } },
            { "minecraft:red_concrete_powder", new() { Color = new(133, 17, 23) } },
            { "minecraft:black_concrete_powder", new() { Color = new(27, 27, 27) } },

            // 羊毛十六色
            { "minecraft:white_wool", new() { Color = new(240, 240, 240) } },
            { "minecraft:orange_wool", new() { Color = new(235, 136, 68) } },
            { "minecraft:magenta_wool", new() { Color = new(195, 84, 205) } },
            { "minecraft:light_blue_wool", new() { Color = new(102, 137, 207) } },
            { "minecraft:yellow_wool", new() { Color = new(222, 207, 42) } },
            { "minecraft:lime_wool", new() { Color = new(65, 205, 52) } },
            { "minecraft:pink_wool", new() { Color = new(217, 130, 156) } },
            { "minecraft:gray_wool", new() { Color = new(67, 67, 67) } },
            { "minecraft:light_gray_wool", new() { Color = new(160, 160, 160) } },
            { "minecraft:cyan_wool", new() { Color = new(40, 134, 151) } },
            { "minecraft:purple_wool", new() { Color = new(123, 47, 190) } },
            { "minecraft:blue_wool", new() { Color = new(36, 68, 207) } },
            { "minecraft:brown_wool", new() { Color = new(83, 50, 18) } },
            { "minecraft:green_wool", new() { Color = new(86, 124, 27) } },
            { "minecraft:red_wool", new() { Color = new(160, 39, 34) } },
            { "minecraft:black_wool", new() { Color = new(20, 20, 20) } },

            // 地毯十六色
            { "minecraft:white_carpet", new() { Color = new(240, 240, 240) } },
            { "minecraft:orange_carpet", new() { Color = new(235, 136, 68) } },
            { "minecraft:magenta_carpet", new() { Color = new(195, 84, 205) } },
            { "minecraft:light_blue_carpet", new() { Color = new(102, 137, 207) } },
            { "minecraft:yellow_carpet", new() { Color = new(222, 207, 42) } },
            { "minecraft:lime_carpet", new() { Color = new(65, 205, 52) } },
            { "minecraft:pink_carpet", new() { Color = new(217, 130, 156) } },
            { "minecraft:gray_carpet", new() { Color = new(67, 67, 67) } },
            { "minecraft:light_gray_carpet", new() { Color = new(160, 160, 160) } },
            { "minecraft:cyan_carpet", new() { Color = new(40, 134, 151) } },
            { "minecraft:purple_carpet", new() { Color = new(123, 47, 190) } },
            { "minecraft:blue_carpet", new() { Color = new(36, 68, 207) } },
            { "minecraft:brown_carpet", new() { Color = new(83, 50, 18) } },
            { "minecraft:green_carpet", new() { Color = new(86, 124, 27) } },
            { "minecraft:red_carpet", new() { Color = new(160, 39, 34) } },
            { "minecraft:black_carpet", new() { Color = new(20, 20, 20) } },

            // 原木与木头
            { "minecraft:oak_log", new() { Color = new(110, 90, 60) } },
            { "minecraft:spruce_log", new() { Color = new(107, 84, 64) } },
            { "minecraft:birch_log", new() { Color = new(214, 203, 176) } },
            { "minecraft:jungle_log", new() { Color = new(139, 107, 58) } },
            { "minecraft:acacia_log", new() { Color = new(139, 90, 43) } },
            { "minecraft:dark_oak_log", new() { Color = new(75, 58, 38) } },
            { "minecraft:mangrove_log", new() { Color = new(107, 74, 53) } },
            { "minecraft:stripped_oak_log", new() { Color = new(170, 140, 95) } },
            { "minecraft:stripped_spruce_log", new() { Color = new(150, 120, 90) } },
            { "minecraft:stripped_birch_log", new() { Color = new(225, 215, 190) } },
            { "minecraft:stripped_jungle_log", new() { Color = new(190, 155, 95) } },
            { "minecraft:stripped_acacia_log", new() { Color = new(190, 140, 80) } },
            { "minecraft:stripped_dark_oak_log", new() { Color = new(120, 95, 60) } },
            { "minecraft:stripped_mangrove_log", new() { Color = new(165, 120, 85) } },
            { "minecraft:oak_wood", new() { Color = new(110, 90, 60) } },
            { "minecraft:stripped_oak_wood", new() { Color = new(170, 140, 95) } },

            // 木板
            { "minecraft:oak_planks", new() { Color = new(181, 137, 78) } },
            { "minecraft:spruce_planks", new() { Color = new(156, 107, 63) } },
            { "minecraft:birch_planks", new() { Color = new(199, 167, 107) } },
            { "minecraft:jungle_planks", new() { Color = new(181, 137, 74) } },
            { "minecraft:acacia_planks", new() { Color = new(176, 113, 47) } },
            { "minecraft:dark_oak_planks", new() { Color = new(92, 67, 38) } },
            { "minecraft:mangrove_planks", new() { Color = new(139, 90, 58) } },

            // 树叶
            { "minecraft:oak_leaves", new() { Color = new(75, 158, 63) } },
            { "minecraft:spruce_leaves", new() { Color = new(47, 107, 47) } },
            { "minecraft:birch_leaves", new() { Color = new(95, 176, 74) } },
            { "minecraft:jungle_leaves", new() { Color = new(63, 139, 63) } },
            { "minecraft:acacia_leaves", new() { Color = new(107, 168, 75) } },
            { "minecraft:dark_oak_leaves", new() { Color = new(47, 90, 47) } },
            { "minecraft:mangrove_leaves", new() { Color = new(58, 110, 55) } },

            // 玻璃与染色玻璃
            { "minecraft:glass", new() { Color = new(223, 240, 245), Translucent = true } },
            { "minecraft:glass_pane", new() { Color = new(223, 240, 245), Translucent = true } },
            { "minecraft:white_stained_glass", new() { Color = new(240, 240, 245), Translucent = true } },
            { "minecraft:orange_stained_glass", new() { Color = new(240, 150, 90), Translucent = true } },
            { "minecraft:magenta_stained_glass", new() { Color = new(200, 100, 210), Translucent = true } },
            { "minecraft:light_blue_stained_glass", new() { Color = new(120, 160, 220), Translucent = true } },
            { "minecraft:yellow_stained_glass", new() { Color = new(240, 220, 90), Translucent = true } },
            { "minecraft:lime_stained_glass", new() { Color = new(120, 220, 90), Translucent = true } },
            { "minecraft:pink_stained_glass", new() { Color = new(225, 140, 170), Translucent = true } },
            { "minecraft:gray_stained_glass", new() { Color = new(90, 90, 90), Translucent = true } },
            { "minecraft:light_gray_stained_glass", new() { Color = new(170, 170, 170), Translucent = true } },
            { "minecraft:cyan_stained_glass", new() { Color = new(70, 180, 190), Translucent = true } },
            { "minecraft:purple_stained_glass", new() { Color = new(140, 70, 200), Translucent = true } },
            { "minecraft:blue_stained_glass", new() { Color = new(70, 90, 220), Translucent = true } },
            { "minecraft:brown_stained_glass", new() { Color = new(110, 70, 40), Translucent = true } },
            { "minecraft:green_stained_glass", new() { Color = new(90, 160, 50), Translucent = true } },
            { "minecraft:red_stained_glass", new() { Color = new(200, 50, 50), Translucent = true } },
            { "minecraft:black_stained_glass", new() { Color = new(30, 30, 30), Translucent = true } },
            { "minecraft:white_stained_glass_pane", new() { Color = new(240, 240, 245), Translucent = true } },
            { "minecraft:orange_stained_glass_pane", new() { Color = new(240, 150, 90), Translucent = true } },
            { "minecraft:magenta_stained_glass_pane", new() { Color = new(200, 100, 210), Translucent = true } },
            { "minecraft:light_blue_stained_glass_pane", new() { Color = new(120, 160, 220), Translucent = true } },
            { "minecraft:yellow_stained_glass_pane", new() { Color = new(240, 220, 90), Translucent = true } },
            { "minecraft:lime_stained_glass_pane", new() { Color = new(120, 220, 90), Translucent = true } },
            { "minecraft:pink_stained_glass_pane", new() { Color = new(225, 140, 170), Translucent = true } },
            { "minecraft:gray_stained_glass_pane", new() { Color = new(90, 90, 90), Translucent = true } },
            { "minecraft:light_gray_stained_glass_pane", new() { Color = new(170, 170, 170), Translucent = true } },
            { "minecraft:cyan_stained_glass_pane", new() { Color = new(70, 180, 190), Translucent = true } },
            { "minecraft:purple_stained_glass_pane", new() { Color = new(140, 70, 200), Translucent = true } },
            { "minecraft:blue_stained_glass_pane", new() { Color = new(70, 90, 220), Translucent = true } },
            { "minecraft:brown_stained_glass_pane", new() { Color = new(110, 70, 40), Translucent = true } },
            { "minecraft:green_stained_glass_pane", new() { Color = new(90, 160, 50), Translucent = true } },
            { "minecraft:red_stained_glass_pane", new() { Color = new(200, 50, 50), Translucent = true } },
            { "minecraft:black_stained_glass_pane", new() { Color = new(30, 30, 30), Translucent = true } },

            // 液体
            { "minecraft:water", new() { Color = new(59, 108, 220), Translucent = true } },
            { "minecraft:lava", new() { Color = new(255, 96, 0), Emissive = true } },

            // 雪与冰
            { "minecraft:snow", new() { Color = new(245, 245, 245) } },
            { "minecraft:snow_block", new() { Color = new(240, 240, 245) } },
            { "minecraft:ice", new() { Color = new(191, 230, 240), Translucent = true } },
            { "minecraft:packed_ice", new() { Color = new(159, 216, 224), Translucent = true } },
            { "minecraft:blue_ice", new() { Color = new(127, 196, 224), Translucent = true } },
            { "minecraft:frosted_ice", new() { Color = new(150, 200, 220), Translucent = true } },

            // 黑曜石与末地
            { "minecraft:obsidian", new() { Color = new(17, 12, 26) } },
            { "minecraft:crying_obsidian", new() { Color = new(25, 12, 40), Emissive = true } },
            { "minecraft:end_stone", new() { Color = new(224, 220, 160) } },
            { "minecraft:chorus_plant", new() { Color = new(150, 120, 175) } },
            { "minecraft:chorus_fruit", new() { Color = new(130, 100, 160) } },

            // 矿石
            { "minecraft:coal_ore", new() { Color = new(75, 75, 75) } },
            { "minecraft:iron_ore", new() { Color = new(181, 168, 139) } },
            { "minecraft:gold_ore", new() { Color = new(181, 160, 90) } },
            { "minecraft:redstone_ore", new() { Color = new(139, 75, 75) } },
            { "minecraft:emerald_ore", new() { Color = new(63, 139, 90) } },
            { "minecraft:diamond_ore", new() { Color = new(107, 208, 192) } },
            { "minecraft:lapis_ore", new() { Color = new(59, 59, 139) } },
            { "minecraft:nether_gold_ore", new() { Color = new(156, 122, 59) } },
            { "minecraft:copper_ore", new() { Color = new(181, 121, 75) } },
            { "minecraft:deepslate_coal_ore", new() { Color = new(60, 60, 60) } },
            { "minecraft:deepslate_iron_ore", new() { Color = new(120, 112, 95) } },
            { "minecraft:deepslate_gold_ore", new() { Color = new(120, 108, 65) } },
            { "minecraft:deepslate_redstone_ore", new() { Color = new(95, 55, 55) } },
            { "minecraft:deepslate_emerald_ore", new() { Color = new(50, 100, 70) } },
            { "minecraft:deepslate_diamond_ore", new() { Color = new(80, 150, 140) } },
            { "minecraft:deepslate_lapis_ore", new() { Color = new(45, 45, 100) } },
            { "minecraft:deepslate_copper_ore", new() { Color = new(120, 85, 55) } },

            // 金属块
            { "minecraft:iron_block", new() { Color = new(216, 216, 216) } },
            { "minecraft:gold_block", new() { Color = new(230, 200, 74) } },
            { "minecraft:diamond_block", new() { Color = new(107, 224, 208) } },
            { "minecraft:emerald_block", new() { Color = new(63, 221, 122) } },
            { "minecraft:redstone_block", new() { Color = new(192, 59, 59) } },
            { "minecraft:lapis_block", new() { Color = new(43, 43, 216) } },
            { "minecraft:coal_block", new() { Color = new(26, 26, 26) } },
            { "minecraft:copper_block", new() { Color = new(192, 122, 75) } },
            { "minecraft:netherite_block", new() { Color = new(58, 52, 58) } },
            { "minecraft:raw_iron_block", new() { Color = new(190, 170, 140) } },
            { "minecraft:raw_gold_block", new() { Color = new(210, 185, 95) } },
            { "minecraft:raw_copper_block", new() { Color = new(180, 115, 70) } },
            { "minecraft:amethyst_block", new() { Color = new(176, 127, 216) } },

            // 农作物与植物
            { "minecraft:wheat", new() { Color = new(199, 194, 74) } },
            { "minecraft:carrots", new() { Color = new(224, 160, 59) } },
            { "minecraft:potatoes", new() { Color = new(216, 192, 122) } },
            { "minecraft:beetroots", new() { Color = new(192, 59, 59) } },
            { "minecraft:sugar_cane", new() { Color = new(127, 192, 74) } },
            { "minecraft:pumpkin", new() { Color = new(224, 160, 43) } },
            { "minecraft:carved_pumpkin", new() { Color = new(224, 160, 43) } },
            { "minecraft:jack_o_lantern", new() { Color = new(224, 160, 43), Emissive = true } },
            { "minecraft:melon", new() { Color = new(181, 216, 74) } },
            { "minecraft:cactus", new() { Color = new(63, 155, 63) } },
            { "minecraft:vine", new() { Color = new(63, 122, 43) } },
            { "minecraft:tall_grass", new() { Color = new(95, 176, 74) } },
            { "minecraft:fern", new() { Color = new(63, 139, 63) } },
            { "minecraft:large_fern", new() { Color = new(63, 139, 63) } },
            { "minecraft:dandelion", new() { Color = new(240, 220, 60) } },
            { "minecraft:poppy", new() { Color = new(200, 40, 40) } },
            { "minecraft:blue_orchid", new() { Color = new(80, 150, 220) } },
            { "minecraft:allium", new() { Color = new(180, 90, 210) } },
            { "minecraft:azure_bluet", new() { Color = new(230, 230, 230) } },
            { "minecraft:red_tulip", new() { Color = new(200, 40, 40) } },
            { "minecraft:orange_tulip", new() { Color = new(235, 136, 68) } },
            { "minecraft:white_tulip", new() { Color = new(240, 240, 240) } },
            { "minecraft:pink_tulip", new() { Color = new(217, 130, 156) } },
            { "minecraft:oxeye_daisy", new() { Color = new(240, 240, 220) } },
            { "minecraft:brown_mushroom", new() { Color = new(139, 90, 59) } },
            { "minecraft:red_mushroom", new() { Color = new(192, 59, 59) } },
            { "minecraft:mushroom_stem", new() { Color = new(224, 220, 192) } },
            { "minecraft:lily_pad", new() { Color = new(63, 122, 63) } },
            { "minecraft:kelp", new() { Color = new(47, 107, 63) } },
            { "minecraft:cocoa", new() { Color = new(120, 70, 40) } },
            { "minecraft:bamboo", new() { Color = new(120, 170, 70) } },
            { "minecraft:dead_bush", new() { Color = new(120, 100, 60) } },
            { "minecraft:sunflower", new() { Color = new(240, 220, 60) } },
            { "minecraft:lilac", new() { Color = new(195, 84, 205) } },
            { "minecraft:rose_bush", new() { Color = new(200, 40, 40) } },
            { "minecraft:peony", new() { Color = new(217, 130, 156) } },

            // 灯与发光体
            { "minecraft:torch", new() { Color = new(224, 192, 74), Emissive = true } },
            { "minecraft:soul_torch", new() { Color = new(120, 200, 220), Emissive = true } },
            { "minecraft:glowstone", new() { Color = new(230, 216, 74), Emissive = true } },
            { "minecraft:lantern", new() { Color = new(230, 200, 74), Emissive = true } },
            { "minecraft:soul_lantern", new() { Color = new(120, 200, 220), Emissive = true } },
            { "minecraft:redstone_lamp", new() { Color = new(156, 122, 59), Emissive = true } },
            { "minecraft:sea_lantern", new() { Color = new(216, 240, 224), Emissive = true } },
            { "minecraft:end_rod", new() { Color = new(224, 224, 224), Emissive = true } },
            { "minecraft:shroomlight", new() { Color = new(224, 160, 74), Emissive = true } },
            { "minecraft:campfire", new() { Color = new(192, 96, 59), Emissive = true } },
            { "minecraft:soul_campfire", new() { Color = new(120, 200, 220), Emissive = true } },
            { "minecraft:magma_block", new() { Color = new(192, 75, 43), Emissive = true } },

            // 家具与装置
            { "minecraft:chest", new() { Color = new(139, 90, 43) } },
            { "minecraft:ender_chest", new() { Color = new(43, 43, 107) } },
            { "minecraft:furnace", new() { Color = new(139, 139, 139) } },
            { "minecraft:crafting_table", new() { Color = new(181, 137, 78) } },
            { "minecraft:brewing_stand", new() { Color = new(181, 181, 181) } },
            { "minecraft:enchanting_table", new() { Color = new(75, 75, 107) } },
            { "minecraft:anvil", new() { Color = new(75, 75, 75) } },
            { "minecraft:grindstone", new() { Color = new(139, 139, 139) } },
            { "minecraft:loom", new() { Color = new(181, 137, 78) } },
            { "minecraft:cartography_table", new() { Color = new(181, 137, 78) } },
            { "minecraft:stonecutter", new() { Color = new(138, 138, 138) } },
            { "minecraft:fletching_table", new() { Color = new(181, 137, 78) } },
            { "minecraft:smithing_table", new() { Color = new(120, 90, 60) } },
            { "minecraft:barrel", new() { Color = new(150, 110, 70) } },
            { "minecraft:smoker", new() { Color = new(120, 120, 120) } },
            { "minecraft:blast_furnace", new() { Color = new(110, 110, 110) } },
            { "minecraft:bookshelf", new() { Color = new(139, 90, 43) } },
            { "minecraft:tnt", new() { Color = new(192, 59, 59) } },
            { "minecraft:cobweb", new() { Color = new(208, 208, 208) } },

            // 铁轨
            { "minecraft:rail", new() { Color = new(139, 139, 139) } },
            { "minecraft:powered_rail", new() { Color = new(192, 59, 59) } },
            { "minecraft:detector_rail", new() { Color = new(192, 59, 59) } },
            { "minecraft:activator_rail", new() { Color = new(192, 59, 59) } },

            // 床十六色
            { "minecraft:white_bed", new() { Color = new(240, 240, 240) } },
            { "minecraft:orange_bed", new() { Color = new(235, 136, 68) } },
            { "minecraft:magenta_bed", new() { Color = new(195, 84, 205) } },
            { "minecraft:light_blue_bed", new() { Color = new(102, 137, 207) } },
            { "minecraft:yellow_bed", new() { Color = new(222, 207, 42) } },
            { "minecraft:lime_bed", new() { Color = new(65, 205, 52) } },
            { "minecraft:pink_bed", new() { Color = new(217, 130, 156) } },
            { "minecraft:gray_bed", new() { Color = new(67, 67, 67) } },
            { "minecraft:light_gray_bed", new() { Color = new(160, 160, 160) } },
            { "minecraft:cyan_bed", new() { Color = new(40, 134, 151) } },
            { "minecraft:purple_bed", new() { Color = new(123, 47, 190) } },
            { "minecraft:blue_bed", new() { Color = new(36, 68, 207) } },
            { "minecraft:brown_bed", new() { Color = new(83, 50, 18) } },
            { "minecraft:green_bed", new() { Color = new(86, 124, 27) } },
            { "minecraft:red_bed", new() { Color = new(160, 39, 34) } },
            { "minecraft:black_bed", new() { Color = new(20, 20, 20) } },

            // 其余功能方块
            { "minecraft:bee_nest", new() { Color = new(181, 137, 78) } },
            { "minecraft:beehive", new() { Color = new(224, 160, 43) } },
            { "minecraft:nether_wart", new() { Color = new(139, 43, 43) } },
            { "minecraft:amethyst_cluster", new() { Color = new(176, 127, 216), Emissive = true } },
            { "minecraft:pointed_dripstone", new() { Color = new(156, 139, 122) } },
            { "minecraft:dripstone_block", new() { Color = new(139, 122, 107) } },
            { "minecraft:moss_block", new() { Color = new(75, 139, 63) } },
            { "minecraft:moss_carpet", new() { Color = new(75, 139, 63) } },
            { "minecraft:slime_block", new() { Color = new(75, 216, 75), Translucent = true } },
            { "minecraft:honey_block", new() { Color = new(224, 192, 74), Translucent = true } },
            { "minecraft:honeycomb_block", new() { Color = new(224, 160, 43) } },
            { "minecraft:hay_block", new() { Color = new(216, 192, 74) } },
            { "minecraft:sponge", new() { Color = new(224, 216, 122) } },
            { "minecraft:wet_sponge", new() { Color = new(156, 176, 74) } },
            { "minecraft:quartz_block", new() { Color = new(224, 224, 224) } },
            { "minecraft:smooth_quartz", new() { Color = new(228, 228, 228) } },
            { "minecraft:quartz_pillar", new() { Color = new(224, 224, 224) } },
            { "minecraft:bone_block", new() { Color = new(224, 224, 208) } },
            { "minecraft:prismarine", new() { Color = new(75, 139, 139) } },
            { "minecraft:prismarine_bricks", new() { Color = new(75, 139, 139) } },
            { "minecraft:dark_prismarine", new() { Color = new(43, 91, 91) } },
            { "minecraft:soul_sand", new() { Color = new(107, 90, 75) } },
            { "minecraft:soul_soil", new() { Color = new(90, 75, 59) } },
            { "minecraft:nether_wart_block", new() { Color = new(150, 50, 50) } },
            { "minecraft:warped_wart_block", new() { Color = new(60, 120, 110) } },

            // 珊瑚块
            { "minecraft:tube_coral_block", new() { Color = new(49, 87, 206) } },
            { "minecraft:brain_coral_block", new() { Color = new(205, 88, 158) } },
            { "minecraft:bubble_coral_block", new() { Color = new(164, 52, 159) } },
            { "minecraft:fire_coral_block", new() { Color = new(165, 35, 47) } },
            { "minecraft:horn_coral_block", new() { Color = new(230, 220, 120) } },
            { "minecraft:dead_tube_coral_block", new() { Color = new(150, 150, 150) } },
            { "minecraft:dead_brain_coral_block", new() { Color = new(150, 150, 150) } },
            { "minecraft:dead_bubble_coral_block", new() { Color = new(150, 150, 150) } },
            { "minecraft:dead_fire_coral_block", new() { Color = new(150, 150, 150) } },
            { "minecraft:dead_horn_coral_block", new() { Color = new(150, 150, 150) } },
        };

        void Add(string name, Rgba32 color, bool translucent = false, bool emissive = false) =>
            table["minecraft:" + name] = new BlockInfo { Color = color, Translucent = translucent, Emissive = emissive };
        void Copy(string name, string source) => table["minecraft:" + name] = table["minecraft:" + source];

        // Java 版完整方块及常见地形；brick 是物品名，实际方块 ID 是 bricks。
        Copy("bricks", "brick");
        Add("bedrock", new(84, 84, 84));
        Add("smooth_stone", new(159, 159, 159));
        Add("dirt_path", new(148, 121, 65));
        Add("farmland", new(128, 84, 47));
        Add("red_sandstone", new(186, 99, 29));
        Add("smooth_red_sandstone", new(181, 97, 31));
        Copy("cut_red_sandstone", "red_sandstone");
        Copy("chiseled_red_sandstone", "red_sandstone");
        Add("mud_bricks", new(137, 103, 79));
        Add("purpur_block", new(170, 126, 170));
        Copy("purpur_pillar", "purpur_block");
        Add("polished_blackstone", new(53, 48, 56));
        Add("polished_blackstone_bricks", new(48, 42, 50));
        Copy("cracked_polished_blackstone_bricks", "polished_blackstone_bricks");
        Copy("chiseled_polished_blackstone", "polished_blackstone");
        Copy("chiseled_deepslate", "deepslate");
        Copy("cracked_deepslate_tiles", "deepslate_tiles");
        Copy("chiseled_quartz_block", "quartz_block");
        Copy("quartz_bricks", "quartz_block");
        Add("nether_quartz_ore", new(118, 65, 62));
        Add("ancient_debris", new(94, 65, 56));
        Add("polished_tuff", new(99, 106, 99));
        Add("tuff_bricks", new(98, 103, 96));
        Add("sculk", new(12, 30, 36));
        Add("sculk_catalyst", new(55, 84, 84), emissive: true);
        Add("tinted_glass", new(44, 38, 48), translucent: true);
        Add("ochre_froglight", new(247, 229, 172), emissive: true);
        Add("verdant_froglight", new(211, 235, 188), emissive: true);
        Add("pearlescent_froglight", new(235, 211, 229), emissive: true);
        Add("fire", new(255, 135, 26), emissive: true);
        Add("soul_fire", new(45, 219, 233), emissive: true);
        Add("nether_portal", new(129, 36, 198), translucent: true, emissive: true);
        Copy("wall_torch", "torch");
        Copy("soul_wall_torch", "soul_torch");
        Add("redstone_torch", new(207, 46, 30), emissive: true);
        Copy("redstone_wall_torch", "redstone_torch");
        Add("redstone_wire", new(149, 16, 10));
        Add("iron_bars", new(135, 138, 141));
        Copy("iron_door", "iron_block");
        Copy("iron_trapdoor", "iron_block");
        Add("chain", new(61, 66, 81));
        Add("piston", new(151, 134, 103));
        Add("sticky_piston", new(113, 151, 92));
        Copy("dispenser", "furnace");
        Copy("dropper", "furnace");
        Copy("observer", "furnace");
        Add("hopper", new(73, 72, 75));
        Add("ladder", new(165, 130, 77));
        Add("scaffolding", new(213, 171, 82));
        Copy("short_grass", "tall_grass");
        Copy("grass", "tall_grass");
        Add("azalea_leaves", new(91, 133, 40));
        Add("flowering_azalea_leaves", new(128, 139, 75));
        Add("pale_moss_block", new(124, 135, 123));
        Copy("pale_moss_carpet", "pale_moss_block");
        Add("seagrass", new(59, 133, 55));
        Copy("tall_seagrass", "seagrass");
        Copy("kelp", "seagrass");
        Copy("kelp_plant", "seagrass");
        Add("lily_pad", new(42, 111, 32));
        Add("powder_snow", new(246, 251, 253));

        Add("cherry_log", new(54, 33, 44));
        Add("stripped_cherry_log", new(215, 145, 148));
        Add("cherry_planks", new(226, 178, 172));
        Add("cherry_leaves", new(245, 174, 207));
        Add("pale_oak_log", new(87, 83, 80));
        Add("stripped_pale_oak_log", new(192, 183, 177));
        Add("pale_oak_planks", new(221, 216, 211));
        Add("pale_oak_leaves", new(127, 140, 129));
        Add("bamboo_planks", new(193, 173, 80));
        Add("bamboo_block", new(126, 144, 57));
        Copy("stripped_bamboo_block", "bamboo_planks");
        Copy("bamboo_mosaic", "bamboo_planks");
        Add("crimson_stem", new(99, 30, 54));
        Add("crimson_planks", new(101, 48, 70));
        Add("warped_stem", new(53, 96, 100));
        Add("warped_planks", new(43, 104, 99));

        foreach (var wood in new[] { "oak", "spruce", "birch", "jungle", "acacia", "dark_oak", "mangrove",
                     "cherry", "pale_oak", "bamboo", "warped", "crimson" })
        {
            var planks = wood + "_planks";
            if (wood is "warped" or "crimson")
            {
                Copy(wood + "_hyphae", wood + "_stem");
                Copy("stripped_" + wood + "_stem", planks);
                Copy("stripped_" + wood + "_hyphae", planks);
            }
            else if (wood != "bamboo")
            {
                Copy(wood + "_wood", wood + "_log");
                Copy("stripped_" + wood + "_wood", "stripped_" + wood + "_log");
            }
            foreach (var suffix in new[] { "stairs", "slab", "fence", "fence_gate", "door", "trapdoor", "pressure_plate",
                         "button", "sign", "wall_sign", "hanging_sign", "wall_hanging_sign" })
                Copy(wood + "_" + suffix, planks);
        }
        foreach (var dye in DyeNames)
        {
            Copy(dye + "_glazed_terracotta", dye + "_terracotta");
            Copy(dye + "_shulker_box", dye + "_concrete");
            Copy(dye + "_banner", dye + "_wool");
            Copy(dye + "_wall_banner", dye + "_wool");
            Copy(dye + "_candle", dye + "_wool");
        }
        // 铜方块的原版命名在未氧化和氧化后不同，涂蜡不改变颜色。
        Add("exposed_copper", new(161, 125, 103));
        Add("weathered_copper", new(108, 153, 115));
        Add("oxidized_copper", new(82, 162, 132));
        foreach (var stage in new[] { "", "exposed_", "weathered_", "oxidized_" })
        {
            var source = stage.Length == 0 ? "copper_block" : stage + "copper";
            Copy("waxed_" + source, source);
            foreach (var suffix in new[] { "cut_copper", "cut_copper_slab", "cut_copper_stairs", "chiseled_copper",
                         "copper_grate", "copper_bulb", "copper_door", "copper_trapdoor" })
            {
                Copy(stage + suffix, source);
                Copy("waxed_" + stage + suffix, source);
            }
        }
        foreach (var source in new[] { "stone", "granite", "polished_granite", "diorite", "polished_diorite", "andesite",
                     "polished_andesite", "cobblestone", "mossy_cobblestone", "stone_bricks", "mossy_stone_bricks",
                     "bricks", "nether_bricks", "red_nether_bricks", "sandstone", "red_sandstone", "smooth_sandstone",
                     "smooth_red_sandstone", "end_stone_bricks", "prismarine", "prismarine_bricks", "dark_prismarine",
                     "mud_bricks", "cobbled_deepslate", "polished_deepslate", "deepslate_bricks", "deepslate_tiles",
                     "blackstone", "polished_blackstone", "polished_blackstone_bricks", "tuff", "polished_tuff", "tuff_bricks",
                     "quartz_block", "smooth_quartz", "purpur_block", "bamboo_mosaic" })
        {
            var prefix = source.EndsWith("_block", StringComparison.Ordinal) ? source[..^6] : source.TrimEnd('s');
            Copy(prefix + "_stairs", source);
            Copy(prefix + "_slab", source);
            if (source is not ("stone" or "polished_granite" or "polished_diorite" or "polished_andesite" or "smooth_sandstone"
                or "smooth_red_sandstone" or "prismarine_bricks" or "dark_prismarine" or "quartz_block" or "smooth_quartz" or "purpur_block" or "bamboo_mosaic"))
                Copy(prefix + "_wall", source);
        }
        Copy("smooth_stone_slab", "smooth_stone");
        Copy("nether_brick_fence", "nether_bricks");
        return table;
    }
}

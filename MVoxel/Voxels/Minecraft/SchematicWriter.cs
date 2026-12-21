using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MVoxel.Core;

namespace MVoxel.Voxels.Minecraft;

/// <summary>
/// Sponge v2 导出。以模型包围盒最小角为粘贴原点，只写独立结构文件。
/// 采用 Java 1.20.1 中的稳定完整方块，避免沙砾、液体、红石电源与依赖支撑的方块。
/// </summary>
public static class SchematicWriter
{
    private const int DataVersion = 3465;
    private readonly record struct Swatch(string Name, Rgba32 Color);

    private static Swatch[] Palette(params string[] names) => names.Select(name =>
    {
        var id = "minecraft:" + name;
        return new Swatch(id, MinecraftBlockColors.ColorOf(id));
    }).ToArray();

    private static readonly Swatch[] Opaque = Palette([
        .. MinecraftBlockColors.DyeNames.SelectMany(dye => new[] { dye + "_concrete", dye + "_wool", dye + "_terracotta" }),
        "stone", "granite", "diorite", "andesite", "tuff", "calcite", "cobbled_deepslate", "deepslate_tiles",
        "smooth_basalt", "blackstone", "quartz_block", "smooth_quartz", "obsidian", "snow_block",
        "terracotta", "bricks", "nether_bricks", "red_nether_bricks", "netherrack", "end_stone", "purpur_block",
        "smooth_sandstone", "smooth_red_sandstone", "mud_bricks", "packed_mud", "clay", "moss_block",
        "oak_planks", "spruce_planks", "birch_planks", "jungle_planks", "acacia_planks", "dark_oak_planks",
        "mangrove_planks", "cherry_planks", "bamboo_planks", "crimson_planks", "warped_planks",
        "waxed_copper_block", "waxed_exposed_copper", "waxed_weathered_copper", "waxed_oxidized_copper",
        "iron_block", "gold_block", "diamond_block", "emerald_block", "lapis_block", "amethyst_block",
        "coal_block", "netherite_block", "dark_prismarine", "prismarine_bricks", "warped_wart_block", "nether_wart_block"]);

    private static readonly Swatch[] Glass = Palette(["glass", "tinted_glass",
        .. MinecraftBlockColors.DyeNames.Select(dye => dye + "_stained_glass")]);

    private static readonly Swatch[] Lights = Palette("sea_lantern", "glowstone", "shroomlight",
        "ochre_froglight", "verdant_froglight", "pearlescent_froglight");

    public static void Write(string path, VoxelWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!path.EndsWith(".schem", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Sponge schematics require a .schem file.", nameof(path));
        var version = world.ContentVersion;
        if (!world.TryGetBounds(out var min, out var max)) throw new InvalidDataException("Cannot export an empty schematic.");
        var width = Extent(min.X, max.X);
        var height = Extent(min.Y, max.Y);
        var length = Extent(min.Z, max.Z);
        var volume = width * height * length;
        if (volume > SchematicFormat.MaximumBlocks)
            throw new InvalidDataException($"Schematic exceeds {SchematicFormat.MaximumBlocks} blocks, including air.");

        // 用紧凑索引暂存原始格，再按 x、z、y 顺序写入 VarInt 流；仅登记用到的调色板项。
        var data = new ushort[volume];
        var indices = new Dictionary<string, ushort>(StringComparer.Ordinal) { ["minecraft:air"] = 0 };
        var cache = new Dictionary<(Rgba32, byte), ushort>();
        var bytes = volume;
        foreach (var (position, value) in world.EnumerateOccupied())
        {
            var category = VoxelFlags.Has(value.Flags, VoxelFlags.Emissive) ? (byte)2 :
                VoxelFlags.Has(value.Flags, VoxelFlags.Translucent) || value.Color.A < 255 ? (byte)1 : (byte)0;
            var key = (value.Color with { A = 255 }, category);
            if (!cache.TryGetValue(key, out var index))
            {
                var swatches = category switch { 1 => Glass, 2 => Lights, _ => Opaque };
                var name = Nearest(value.Color, swatches);
                if (!indices.TryGetValue(name, out index))
                {
                    index = checked((ushort)indices.Count);
                    indices.Add(name, index);
                }
                if (cache.Count < 65536) cache.Add(key, index);
            }
            var x = checked((int)(position.X - min.X));
            var y = checked((int)(position.Y - min.Y));
            var z = checked((int)(position.Z - min.Z));
            data[x + width * (z + length * y)] = index;
            if (index >= 128) bytes++;
            if (index >= 16384) bytes++;
        }
        if (world.ContentVersion != version) throw new InvalidOperationException("Model changed during schematic export.");

        AtomicFile.WriteStream(path, output =>
        {
            using var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true);
            using var stream = new BufferedStream(gzip, 65536);
            Header(stream, NbtTagType.Compound, "Schematic");
            Integer(stream, "Version", 2);
            Integer(stream, "DataVersion", DataVersion);
            Header(stream, NbtTagType.Compound, "Metadata");
            stream.WriteByte(0);
            Header(stream, NbtTagType.Short, "Width"); Int16(stream, width);
            Header(stream, NbtTagType.Short, "Height"); Int16(stream, height);
            Header(stream, NbtTagType.Short, "Length"); Int16(stream, length);
            Header(stream, NbtTagType.IntArray, "Offset");
            Int32(stream, 3);
            for (var i = 0; i < 3; ++i) Int32(stream, 0);
            Integer(stream, "PaletteMax", indices.Count);
            Header(stream, NbtTagType.Compound, "Palette");
            foreach (var (name, index) in indices) Integer(stream, name, index);
            stream.WriteByte(0);
            Header(stream, NbtTagType.ByteArray, "BlockData");
            Int32(stream, bytes);
            foreach (var index in data)
            {
                var remaining = (int)index;
                while (remaining >= 128)
                {
                    stream.WriteByte((byte)((remaining & 127) | 128));
                    remaining >>= 7;
                }
                stream.WriteByte((byte)remaining);
            }
            foreach (var tag in new[] { "BlockEntities", "Entities" })
            {
                Header(stream, NbtTagType.List, tag);
                stream.WriteByte((byte)NbtTagType.Compound);
                Int32(stream, 0);
            }
            stream.WriteByte(0);
        });
    }

    private static int Extent(long min, long max)
    {
        var length = (Int128)max - min + 1;
        if (length < 1 || length > SchematicFormat.MaximumAxisExtent)
            throw new InvalidDataException($"Schematic axis exceeds {SchematicFormat.MaximumAxisExtent} blocks.");
        return (int)length;
    }

    // 红色均值加权的 RGB 距离；同色优先使用排在前面的低纹理方块。
    private static string Nearest(Rgba32 color, Swatch[] candidates)
    {
        var best = int.MaxValue;
        var name = candidates[0].Name;
        foreach (var candidate in candidates)
        {
            var c = candidate.Color;
            var mean = (c.R + color.R) / 2;
            var r = c.R - color.R;
            var g = c.G - color.G;
            var b = c.B - color.B;
            var distance = (512 + mean) * r * r + 1024 * g * g + (767 - mean) * b * b;
            if (distance >= best) continue;
            best = distance;
            name = candidate.Name;
            if (distance == 0) break;
        }
        return name;
    }

    private static void Header(Stream stream, NbtTagType type, string name)
    {
        // 标签名与资源 ID 全部为 ASCII，与 Java DataOutput.writeUTF 的编码相同。
        stream.WriteByte((byte)type);
        Int16(stream, name.Length);
        stream.Write(Encoding.ASCII.GetBytes(name));
    }

    private static void Integer(Stream stream, string name, int value)
    {
        Header(stream, NbtTagType.Int, name);
        Int32(stream, value);
    }

    private static void Int16(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, checked((short)value));
        stream.Write(bytes);
    }

    private static void Int32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}

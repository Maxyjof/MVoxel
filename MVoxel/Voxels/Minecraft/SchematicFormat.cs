using MVoxel.Core;

namespace MVoxel.Voxels.Minecraft;

/// <summary>
/// Java 版 Sponge v2/v3 .schem、结构方块 .nbt 与旧版 size/palette/block_data。
/// 只导入方块，跳过实体、生物群系和方块实体的附加数据。坐标保持 Y 向上。
/// </summary>
public static class SchematicFormat
{
    public const int MaximumAxisExtent = 512;
    public const int MaximumBlocks = 4_000_000;
    private const int MaximumInputBytes = 64 * 1024 * 1024;

    public static VoxelWorld Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > MaximumInputBytes) throw new InvalidDataException("Minecraft structure exceeds 64 MiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return Read(bytes);
    }

    /// <summary>读取裸 NBT、gzip 或 zlib 数据。Sponge 的 Offset 以给定原点为基准。</summary>
    public static VoxelWorld Read(byte[] fileBytes, VoxelCoord64 origin = default)
    {
        ArgumentNullException.ThrowIfNull(fileBytes);
        if (fileBytes.Length is < 2 or > MaximumInputBytes) throw new InvalidDataException("Invalid Minecraft structure size.");
        var root = fileBytes[0] == (byte)NbtTagType.Compound
            ? NbtReader.Read(fileBytes) : NbtReader.ReadCompressed(fileBytes);
        // v2 通常把 Schematic 作为根标签名，v3 常放在未命名根的 Schematic 子标签里。
        if (root.TryGetCompound("Schematic", out var inner)) root = inner;
        try
        {
            return root.Contains("Width") ? ReadSponge(root, origin) : ReadStructure(root, origin);
        }
        catch (OverflowException exception)
        {
            throw new InvalidDataException("Minecraft structure coordinates exceed Int64 range.", exception);
        }
    }

    private readonly record struct Dimensions(int X, int Y, int Z)
    {
        internal int Volume => X * Y * Z;

        internal void Validate()
        {
            if (X is <= 0 or > MaximumAxisExtent || Y is <= 0 or > MaximumAxisExtent ||
                Z is <= 0 or > MaximumAxisExtent || (long)X * Y * Z > MaximumBlocks)
                throw new InvalidDataException("Minecraft structure size exceeds supported bounds.");
        }
    }

    private static VoxelWorld ReadSponge(NbtCompound root, VoxelCoord64 origin)
    {
        var size = new Dimensions(Integer(root.Get("Width")), Integer(root.Get("Height")), Integer(root.Get("Length")));
        size.Validate();
        var version = root.Contains("Version") ? root.GetInt("Version") : root.Contains("Blocks") ? 3 : 2;
        if (version is not (2 or 3)) throw new InvalidDataException($"Unsupported Sponge schematic version {version}.");
        if (root.Contains("Offset"))
        {
            var offset = root.GetIntArray("Offset");
            if (offset.Length != 3) throw new InvalidDataException("Sponge Offset must have three coordinates.");
            origin = Place(origin, offset[0], offset[1], offset[2]);
        }
        var blocks = version == 3 ? root.GetCompound("Blocks") : root;
        var entries = blocks.GetCompound("Palette").Entries;
        if (entries.Count is 0 or > MaximumBlocks) throw new InvalidDataException("Invalid Sponge palette size.");

        // 调色板的字段名是方块状态，整数值才是 Data 中的索引。不能依赖字段出现顺序。
        var palette = new Dictionary<int, VoxelValue>(entries.Count);
        foreach (var (state, index) in entries)
        {
            if (index is not NbtInt id || id.Value < 0 || !palette.TryAdd(id.Value, BlockValue(state)))
                throw new InvalidDataException("Invalid or duplicate Sponge palette index.");
        }
        return ReadDense(size, origin, palette, blocks.GetByteArray(version == 3 ? "Data" : "BlockData"));
    }

    private static VoxelWorld ReadStructure(NbtCompound root, VoxelCoord64 origin)
    {
        var (width, height, length) = Triple(root.GetList("size"));
        var size = new Dimensions(width, height, length);
        size.Validate();

        // 原版可以存储多套候选方块组合。固定使用第一套，确保相同输入的导入结果一致。
        if (!root.TryGetList("palette", out var entries))
        {
            var variants = root.GetList("palettes");
            if (variants.Count == 0 || variants.Items[0] is not NbtList first)
                throw new InvalidDataException("Minecraft structure has no palette.");
            entries = first;
        }
        if (entries.Count is 0 or > MaximumBlocks) throw new InvalidDataException("Invalid Minecraft structure palette size.");
        var palette = new Dictionary<int, VoxelValue>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries.Items[i] is not NbtCompound entry)
                throw new InvalidDataException("Invalid Minecraft structure palette entry.");
            palette.Add(i, BlockValue(entry.GetString("Name")));
        }
        if (root.TryGetByteArray("block_data", out var data)) return ReadDense(size, origin, palette, data);

        var blocks = root.GetList("blocks");
        if (blocks.Count > size.Volume) throw new InvalidDataException("Too many blocks in Minecraft structure.");
        var seen = new System.Collections.BitArray(size.Volume);
        var world = new VoxelWorld();
        var writer = world.CreateBulkWriter();
        foreach (var node in blocks.Items)
        {
            if (node is not NbtCompound block || !palette.TryGetValue(block.GetInt("state"), out var value))
                throw new InvalidDataException("Invalid Minecraft structure block state.");
            var (x, y, z) = Triple(block.GetList("pos"));
            if ((uint)x >= size.X || (uint)y >= size.Y || (uint)z >= size.Z)
                throw new InvalidDataException("Minecraft structure block outside declared size.");
            var index = x + size.X * (z + size.Z * y);
            if (seen[index]) throw new InvalidDataException("Duplicate Minecraft structure block position.");
            seen[index] = true;
            if (!value.IsEmpty) writer.Set(Place(origin, x, y, z), value);
        }
        return world;
    }

    private static VoxelWorld ReadDense(Dimensions size, VoxelCoord64 origin,
        Dictionary<int, VoxelValue> palette, byte[] data)
    {
        if (data.Length < size.Volume || data.Length > 5 * size.Volume)
            throw new InvalidDataException("Schematic block data length does not match its dimensions.");
        var world = new VoxelWorld();
        var writer = world.CreateBulkWriter();
        var cursor = 0;
        // Sponge 按 x、z、y 从快到慢排列，空气也占用一个索引。
        for (var y = 0; y < size.Y; y++)
        for (var z = 0; z < size.Z; z++)
        for (var x = 0; x < size.X; x++)
        {
            if (!palette.TryGetValue(ReadVarInt(data, ref cursor), out var value))
                throw new InvalidDataException("Schematic block data references a missing palette entry.");
            if (!value.IsEmpty) writer.Set(Place(origin, x, y, z), value);
        }
        if (cursor != data.Length) throw new InvalidDataException("Unexpected trailing schematic block data.");
        return world;
    }

    private static VoxelValue BlockValue(string state)
    {
        var bracket = state.IndexOf('[');
        var name = (bracket >= 0 ? state[..bracket] : state).Trim();
        if (name.Length == 0) throw new InvalidDataException("Empty Minecraft block name.");
        if (!name.Contains(':')) name = "minecraft:" + name;
        if (name.EndsWith(":air", StringComparison.Ordinal) ||
            name is "minecraft:cave_air" or "minecraft:void_air" or "minecraft:structure_void") return default;
        byte flags = 0;
        if (MinecraftBlockColors.IsTranslucent(name)) flags |= VoxelFlags.Translucent;
        if (MinecraftBlockColors.IsEmissive(name)) flags |= VoxelFlags.Emissive;
        return new VoxelValue(MinecraftBlockColors.ColorOf(name), 0, flags);
    }

    private static VoxelCoord64 Place(VoxelCoord64 origin, int x, int y, int z) =>
        new(checked(origin.X + x), checked(origin.Y + y), checked(origin.Z + z));

    private static (int X, int Y, int Z) Triple(NbtList list)
    {
        if (list.Count != 3) throw new InvalidDataException("Minecraft structure requires three coordinates.");
        return (Integer(list.Items[0]), Integer(list.Items[1]), Integer(list.Items[2]));
    }

    private static int Integer(NbtNode node) => node switch
    {
        NbtShort s => s.Value,
        NbtByte b => b.Value,
        NbtInt i => i.Value,
        _ => throw new InvalidDataException("Minecraft structure requires integer coordinates.")
    };

    private static int ReadVarInt(byte[] data, ref int cursor)
    {
        var value = 0;
        for (var shift = 0; shift <= 28; shift += 7)
        {
            if (cursor == data.Length) throw new InvalidDataException("Truncated schematic palette index.");
            var current = data[cursor++];
            if (shift == 28 && current > 7) throw new InvalidDataException("Schematic palette index exceeds Int32 range.");
            value |= (current & 0x7F) << shift;
            if ((current & 0x80) == 0) return value;
        }
        throw new InvalidDataException("Invalid schematic palette index.");
    }
}

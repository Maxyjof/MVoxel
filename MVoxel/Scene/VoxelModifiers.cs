using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Scene;

/// <summary>复制沿世界坐标正向排列，布尔运算读取指定对象未经修改器求值的源模型。</summary>
internal sealed record VoxelModifier(string Kind, string Axis, int Count = 2, int Gap = 0, bool Enabled = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OperandId = null)
{
    [JsonIgnore] internal bool IsBoolean => Kind is "difference" or "intersection";
}

internal static class VoxelModifiers
{
    private const string Property = "modifierStack";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private sealed record StackData(int SchemaVersion, VoxelModifier[] Items);

    internal static JsonElement Recipe(ComponentRecord? model) =>
        model is not null && model.Data.ValueKind == JsonValueKind.Object &&
        model.Data.TryGetProperty(Property, out var recipe) ? recipe : default;

    internal static JsonElement Recipe(SceneObject obj) =>
        Recipe(obj.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel));

    private static InvalidDataException BadStack() =>
        new(UiText.Get("修改器堆栈格式无效或版本不受支持"));

    internal static VoxelModifier[] Decode(JsonElement recipe)
    {
        if (recipe.ValueKind == JsonValueKind.Undefined) return [];
        if (recipe.ValueKind != JsonValueKind.Object ||
            !recipe.TryGetProperty("items", out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 8) throw BadStack();
        try
        {
            var data = recipe.Deserialize<StackData>(Json);
            if (data is not { SchemaVersion: 1, Items: not null }) throw BadStack();
            Validate(data.Items);
            return data.Items;
        }
        catch (JsonException) { throw BadStack(); }
    }

    // 不支持的版本仍保留原始 JSON。面板通过 Error 说明原因，写入前再次核对版本。
    internal static VoxelModifier[] Read(SceneObject obj)
    {
        try { return Decode(Recipe(obj)); }
        catch (InvalidDataException) { return []; }
    }

    internal static void Write(SceneObject obj, IReadOnlyList<VoxelModifier> items)
    {
        var model = obj.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel) ?? throw BadStack();
        Decode(Recipe(model));
        Validate(items);
        var data = model.Data.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(model.Data.GetRawText())!.AsObject() : new JsonObject();
        if (items.Count == 0) data.Remove(Property);
        else data[Property] = JsonSerializer.SerializeToNode(new StackData(1, items.ToArray()), Json);
        model.Data = JsonSerializer.SerializeToElement(data, Json);
    }

    // 只重写子树内部的稳定标识。外部引用、未知版本和非布尔项保持原样。
    internal static void RemapOperands(SceneObject obj, Func<StableId, StableId?> resolve)
    {
        var items = Read(obj);
        bool changed = false;
        for (int i = 0; i < items.Length; i++)
        {
            if (!items[i].IsBoolean || !StableId.TryParse(items[i].OperandId, out var old) ||
                resolve(old) is not { } replacement || old == replacement) continue;
            items[i] = items[i] with { OperandId = replacement.ToString() };
            changed = true;
        }
        if (changed) Write(obj, items);
    }

    internal static void Validate(IReadOnlyList<VoxelModifier> items)
    {
        if (items.Count > 8 || items.Any(m => m is null || m.Kind is not ("mirror" or "array" or "difference" or "intersection") ||
            m.Axis is not ("X" or "Y" or "Z") || m.Count is < 2 or > 64 ||
            m.Kind == "mirror" && m.Count != 2 || m.Gap is < 0 or > 4096))
            throw new InvalidDataException(UiText.Get("修改器最多 8 项，数量 2–64，间隔 0–4096，镜像数量固定为 2"));
        foreach (var item in items)
        {
            if (item.IsBoolean)
            {
                if (!StableId.TryParse(item.OperandId, out var id) || id == StableId.Empty)
                    throw new InvalidDataException(UiText.Get("请指定有效的布尔工具模型"));
            }
            else if (item.OperandId is not null) throw BadStack();
        }
    }

    internal static bool AffectsBoolean(SceneDocument scene, StableId id, bool includeTarget)
    {
        foreach (var obj in scene.Objects)
        {
            if (Recipe(obj).ValueKind == JsonValueKind.Undefined) continue;
            foreach (var item in Read(obj))
                if (item.IsBoolean && item.Enabled &&
                    ((includeTarget && obj.Id == id) || StableId.Parse(item.OperandId!) == id)) return true;
        }
        return false;
    }

    private static long Axis(VoxelCoord64 p, string axis) => axis switch { "X" => p.X, "Y" => p.Y, _ => p.Z };
    private static VoxelCoord64 Replace(VoxelCoord64 p, string axis, long value) => axis switch
    {
        "X" => p with { X = value }, "Y" => p with { Y = value }, _ => p with { Z = value }
    };

    internal readonly record struct Operand(StableId Id, VoxelWorld World, int Version, VoxelCoord64 Offset)
    {
        internal bool Contains(VoxelCoord64 cell)
        {
            if (Offset == default) return World.TryGet(cell, out _);
            // 拖动时只改变查询原点，不修改源世界。极限坐标外没有可命中的工具格。
            try
            {
                return World.TryGet(new VoxelCoord64(checked(cell.X + Offset.X), checked(cell.Y + Offset.Y),
                    checked(cell.Z + Offset.Z)), out _);
            }
            catch (OverflowException) { return false; }
        }
    }

    private static InvalidDataException TooLarge() =>
        new(UiText.Get("修改器总倍率不能超过 4096，结果不能超过 4194304 格"));

    internal static VoxelWorld Evaluate(IReadOnlyList<VoxelModifier> items, VoxelWorld source,
        IReadOnlyList<Operand> operands, CancellationToken cancellation)
    {
        var input = source;
        int copies = 1, operandIndex = 0;
        foreach (var item in items)
        {
            if (!item.Enabled) continue;
            cancellation.ThrowIfCancellationRequested();
            if (item.IsBoolean)
            {
                var operand = operands[operandIndex++];
                var keepInside = item.Kind == "intersection";
                var filtered = new VoxelWorld();
                var filteredWriter = filtered.CreateBulkWriter();
                int visited = 0, kept = 0;
                foreach (var (cell, value) in input.EnumerateOccupied())
                {
                    if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (operand.Contains(cell) != keepInside) continue;
                    if (++kept > 4_194_304) throw TooLarge();
                    filteredWriter.Set(cell, value);
                }
                input = filtered;
                continue;
            }

            // 布尔步骤可能缩小甚至清空前一步结果，因此下一步必须按实际输入规划。
            copies *= item.Count;
            if (copies > 4096 || (long)input.OccupiedVoxelCount * item.Count > 4_194_304)
                throw TooLarge();
            if (!input.TryGetBounds(out var min, out var max)) continue;
            var upper = Axis(max, item.Axis);
            var width = (Int128)upper - Axis(min, item.Axis) + 1 + item.Gap;
            if (width > long.MaxValue || upper + width * (item.Count - 1) > long.MaxValue)
                throw new InvalidDataException(UiText.Get("修改器结果超出坐标范围"));
            long stride = (long)width;
            var result = new VoxelWorld();
            var writer = result.CreateBulkWriter();
            int processed = 0;
            foreach (var (cell, value) in input.EnumerateOccupied())
            {
                if ((processed++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                writer.Set(cell, value);
                var coordinate = Axis(cell, item.Axis);
                for (int i = 1; i < item.Count; i++)
                {
                    // 重复加一步而非计算 i * stride，避免巨大负坐标跨原点时乘法中间值溢出。
                    coordinate = item.Kind == "mirror"
                        ? checked(upper + 1 + item.Gap + (upper - coordinate))
                        : checked(coordinate + stride);
                    writer.Set(Replace(cell, item.Axis, coordinate), value);
                }
            }
            input = result;
        }
        return input;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Runtime.CompilerServices;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Scene;

/// <summary>沿世界坐标正向排列，包括原件。Gap 为两个相邻包围盒之间的空格数。</summary>
internal sealed record VoxelModifier(string Kind, string Axis, int Count = 2, int Gap = 0, bool Enabled = true);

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

    private static VoxelModifier[] Decode(JsonElement recipe)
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

    internal static void Write(SceneObject obj, IReadOnlyList<VoxelModifier> items, VoxelWorld source)
    {
        var model = obj.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel) ?? throw BadStack();
        Decode(Recipe(model));
        Validate(items);
        Plan(items, source);
        var data = model.Data.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(model.Data.GetRawText())!.AsObject() : new JsonObject();
        if (items.Count == 0) data.Remove(Property);
        else data[Property] = JsonSerializer.SerializeToNode(new StackData(1, items.ToArray()), Json);
        model.Data = JsonSerializer.SerializeToElement(data, Json);
    }

    private static void Validate(IReadOnlyList<VoxelModifier> items)
    {
        if (items.Count > 8 || items.Any(m => m is null || m.Kind is not ("mirror" or "array") ||
            m.Axis is not ("X" or "Y" or "Z") || m.Count is < 2 or > 64 ||
            m.Kind == "mirror" && m.Count != 2 || m.Gap is < 0 or > 4096))
            throw new InvalidDataException(UiText.Get("修改器最多 8 项，数量 2–64，间隔 0–4096，镜像数量固定为 2"));
    }

    internal static string? Error(SceneObject obj, VoxelWorld source)
    {
        try
        {
            Plan(Decode(Recipe(obj)), source);
            return null;
        }
        catch (InvalidDataException ex) { return ex.Message; }
    }

    private readonly record struct Step(VoxelModifier Item, long Maximum, long Stride);

    // 检查器逐帧显示校验信息，不应反复遍历源模型。
    private sealed class SourceInfo
    {
        internal int Version = -1;
        internal int Count;
        internal VoxelCoord64 Min, Max;
    }

    private static readonly ConditionalWeakTable<VoxelWorld, SourceInfo> Bounds = new();

    // 每步按上一步的完整包围盒向外扩展，无重叠。先检查所有轴和格数再分配结果。
    private static Step[] Plan(IReadOnlyList<VoxelModifier> items, VoxelWorld source)
    {
        var copies = 1;
        foreach (var item in items)
        {
            if (!item.Enabled) continue;
            copies *= item.Count;
            if (copies > 4096) break;
        }
        if (copies == 1) return [];
        var info = Bounds.GetOrAdd(source, static _ => new SourceInfo());
        VoxelCoord64 min, max;
        lock (info)
        {
            if (info.Version != source.ContentVersion)
            {
                var version = source.ContentVersion;
                info.Count = source.OccupiedVoxelCount;
                source.TryGetBounds(out info.Min, out info.Max);
                info.Version = version;
            }
            if (copies > 4096 || (long)info.Count * copies > 4_194_304)
                throw new InvalidDataException(UiText.Get("修改器总倍率不能超过 4096，结果不能超过 4194304 格"));
            if (info.Count == 0) return [];
            min = info.Min;
            max = info.Max;
        }
        var result = new List<Step>(items.Count);
        foreach (var item in items)
        {
            if (!item.Enabled) continue;
            var upper = Axis(max, item.Axis);
            var stride = (Int128)upper - Axis(min, item.Axis) + 1 + item.Gap;
            var next = upper + stride * (item.Count - 1);
            if (stride > long.MaxValue || next > long.MaxValue)
                throw new InvalidDataException(UiText.Get("修改器结果超出坐标范围"));
            result.Add(new Step(item, upper, (long)stride));
            max = Replace(max, item.Axis, (long)next);
        }
        return result.ToArray();
    }

    private static long Axis(VoxelCoord64 p, string axis) => axis switch { "X" => p.X, "Y" => p.Y, _ => p.Z };
    private static VoxelCoord64 Replace(VoxelCoord64 p, string axis, long value) => axis switch
    {
        "X" => p with { X = value }, "Y" => p with { Y = value }, _ => p with { Z = value }
    };

    internal static VoxelWorld Evaluate(JsonElement recipe, VoxelWorld source, CancellationToken cancellation)
    {
        var input = source;
        foreach (var (item, upper, stride) in Plan(Decode(recipe), source))
        {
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

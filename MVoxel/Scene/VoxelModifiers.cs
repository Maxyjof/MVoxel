using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Scene;

/// <summary>复制沿世界坐标正向排列。旧布尔项读取源模型，新建项可跟随工具堆栈。</summary>
internal sealed record VoxelModifier(string Kind, string Axis, int Count = 2, int Gap = 0, bool Enabled = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OperandId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Radius = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseStack = false)
{
    [JsonIgnore] internal bool IsBoolean => Kind is "difference" or "intersection";
    [JsonIgnore] internal bool IsMorphology => Kind is "hollow" or "dilate" or "erode";
}

internal static class VoxelModifiers
{
    private const string Property = "modifierStack";
    private const int MaxVoxels = 4_194_304;
    internal const int MaxRadius = 16;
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
            if (data is not { SchemaVersion: 1 or 2, Items: not null }) throw BadStack();
            Validate(data.Items);
            if (data.SchemaVersion == 1 && data.Items.Any(item => item.UseStack)) throw BadStack();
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
        else data[Property] = JsonSerializer.SerializeToNode(
            new StackData(items.Any(item => item.UseStack) ? 2 : 1, items.ToArray()), Json);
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
        if (items.Count > 8 || items.Any(m => m is null || !m.IsBoolean && !m.IsMorphology && m.Kind is not ("mirror" or "array") ||
            m.Axis is not ("X" or "Y" or "Z") || m.Count is < 2 or > 64 ||
            m.Kind == "mirror" && m.Count != 2 || m.Gap is < 0 or > 4096))
            throw new InvalidDataException(UiText.Get("修改器最多 8 项，数量 2–64，间隔 0–4096，镜像数量固定为 2"));
        foreach (var item in items)
        {
            if (item.IsMorphology ? item.Radius is < 1 or > MaxRadius : item.Radius != 0) throw BadStack();
            if (item.IsBoolean)
            {
                if (!StableId.TryParse(item.OperandId, out var id) || id == StableId.Empty)
                    throw new InvalidDataException(UiText.Get("请指定有效的布尔工具模型"));
            }
            else if (item.OperandId is not null || item.UseStack) throw BadStack();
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

    private static readonly VoxelCoord64[] Faces =
        [new(-1, 0, 0), new(1, 0, 0), new(0, -1, 0), new(0, 1, 0), new(0, 0, -1), new(0, 0, 1)];

    private static bool Neighbor(VoxelCoord64 p, VoxelCoord64 step, out VoxelCoord64 next)
    {
        next = default;
        if (step.X < 0 && p.X == long.MinValue || step.X > 0 && p.X == long.MaxValue ||
            step.Y < 0 && p.Y == long.MinValue || step.Y > 0 && p.Y == long.MaxValue ||
            step.Z < 0 && p.Z == long.MinValue || step.Z > 0 && p.Z == long.MaxValue) return false;
        next = p + step;
        return true;
    }

    // 每层只从前一层取色。多条路径同时到达时固定按相邻面顺序取值，与区块及保存顺序无关。
    private static VoxelWorld Dilate(VoxelWorld input, int radius, CancellationToken cancellation)
    {
        var count = input.OccupiedVoxelCount;
        if (count > MaxVoxels) throw TooLarge();
        var result = input.Clone(cancellation);
        var writer = result.CreateBulkWriter();
        var front = input;
        var visited = 0;
        for (int layer = 1; layer <= radius; layer++)
        {
            var next = layer < radius ? new VoxelWorld() : null;
            var nextWriter = next?.CreateBulkWriter();
            foreach (var (cell, value) in front.EnumerateOccupied())
            {
                if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                foreach (var step in Faces)
                {
                    if (!Neighbor(cell, step, out var dest))
                        throw new InvalidDataException(UiText.Get("修改器结果超出坐标范围"));
                    if (result.TryGet(dest, out _)) continue;
                    if (++count > MaxVoxels) throw TooLarge();
                    var inherited = value;
                    foreach (var face in Faces)
                    {
                        if (!Neighbor(dest, face, out var origin)) continue;
                        if (origin == cell) break;
                        if (!front.TryGet(origin, out var candidate)) continue;
                        inherited = candidate;
                        break;
                    }
                    writer.Set(dest, inherited);
                    nextWriter?.Set(dest, inherited);
                }
            }
            if (next is null || next.LoadedChunkCount == 0) break;
            front = next;
        }
        return result;
    }

    // 空心保留剥下的表层，腐蚀保留内部。按队列分层推进，避免反复遍历大型实心模型。
    private static VoxelWorld Peel(VoxelWorld input, int radius, bool hollow, CancellationToken cancellation)
    {
        // 超大源模型第一层先筛到结果容量以内，避免为未保留的表面建立无界队列。
        if (!hollow && radius > 1 && input.OccupiedVoxelCount > MaxVoxels)
            return Peel(Peel(input, 1, false, cancellation), radius - 1, false, cancellation);
        var result = new VoxelWorld();
        var writer = result.CreateBulkWriter();
        var surface = new Queue<VoxelCoord64>();
        int visited = 0, kept = 0;
        foreach (var (cell, value) in input.EnumerateOccupied())
        {
            if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
            bool exposed = false;
            foreach (var step in Faces)
            {
                if (Neighbor(cell, step, out var next) && input.TryGet(next, out _)) continue;
                exposed = true;
                break;
            }
            if (exposed && radius > 1) surface.Enqueue(cell);
            if (exposed != hollow) continue;
            if (++kept > MaxVoxels) throw TooLarge();
            writer.Set(cell, value);
        }
        for (int layer = 2; layer <= radius && surface.Count > 0; layer++)
        {
            for (int left = surface.Count; left > 0; left--)
            {
                if ((visited++ & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                var cell = surface.Dequeue();
                foreach (var step in Faces)
                {
                    if (!Neighbor(cell, step, out var next)) continue;
                    if (hollow)
                    {
                        if (result.TryGet(next, out _) || !input.TryGet(next, out var value)) continue;
                        if (++kept > MaxVoxels) throw TooLarge();
                        writer.Set(next, value);
                    }
                    else if (!result.Remove(next)) continue;
                    if (layer < radius) surface.Enqueue(next);
                }
            }
        }
        return result;
    }

    internal static VoxelWorld Evaluate(IReadOnlyList<VoxelModifier> items, VoxelWorld source,
        IReadOnlyList<Operand> operands, CancellationToken cancellation)
    {
        var input = source;
        int copies = 1, operandIndex = 0;
        foreach (var item in items)
        {
            if (!item.Enabled) continue;
            cancellation.ThrowIfCancellationRequested();
            if (item.IsMorphology)
            {
                input = item.Kind == "dilate"
                    ? Dilate(input, item.Radius, cancellation)
                    : Peel(input, item.Radius, item.Kind == "hollow", cancellation);
                continue;
            }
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
                    if (++kept > MaxVoxels) throw TooLarge();
                    filteredWriter.Set(cell, value);
                }
                input = filtered;
                continue;
            }

            // 布尔步骤可能缩小甚至清空前一步结果，因此下一步必须按实际输入规划。
            copies *= item.Count;
            if (copies > 4096 || (long)input.OccupiedVoxelCount * item.Count > MaxVoxels)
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

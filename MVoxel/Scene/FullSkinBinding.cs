using System.Text.Json;
using System.Text.Json.Nodes;
using MVoxel.Core;

namespace MVoxel.Scene;

/// <summary>未绘制格根据半径生成权重。绘制格记录源模型局部坐标与骨段末端的稳定标识。</summary>
internal sealed record FullSkinBinding(int Version, StableId Root, int Radius, FullSkinBinding.Point[] Points)
{
    internal readonly record struct Share(StableId Child, double Weight);
    internal readonly record struct Point(VoxelCoord64 Local, Share[] Shares);
    private const string Property = "fullSkinBinding";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static FullSkinBinding? Read(ComponentRecord? model)
    {
        if (model == null || model.Data.ValueKind != JsonValueKind.Object ||
            !model.Data.TryGetProperty(Property, out var data)) return null;
        var value = data.Deserialize<FullSkinBinding>(Json);
        if (value is not { Version: 1, Radius: >= 1 and <= 64, Points.Length: <= 100000 } ||
            value.Root == StableId.Empty || value.Points.Any(p => p.Shares is not { Length: >= 1 and <= 4 } ||
                p.Shares.Any(s => s.Child == StableId.Empty || s.Weight is not (> 0 and <= 1)) ||
                Math.Abs(p.Shares.Sum(s => s.Weight) - 1) > 1e-6 ||
                p.Shares.Select(s => s.Child).Distinct().Count() != p.Shares.Length) ||
            value.Points.Select(p => p.Local).Distinct().Count() != value.Points.Length)
            throw new InvalidDataException(UiText.English ? "Invalid skin weights." : "全身蒙皮权重无效。");
        return value;
    }

    internal void Write(ComponentRecord model)
    {
        var data = JsonNode.Parse(model.Data.GetRawText())!.AsObject();
        data[Property] = JsonSerializer.SerializeToNode(this, Json);
        model.Data = JsonSerializer.SerializeToElement(data, Json);
    }

    internal static void Remap(SceneObject obj, Func<StableId, StableId?> resolve)
    {
        foreach (var model in obj.Components.Where(SceneComponentTypes.IsVoxelModel))
        {
            FullSkinBinding? binding;
            try { binding = Read(model); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException) { continue; }
            if (binding == null) continue;
            var root = resolve(binding.Root) ?? binding.Root;
            bool changed = root != binding.Root;
            foreach (var point in binding.Points)
            for (int i = 0; i < point.Shares.Length; i++)
            {
                var share = point.Shares[i];
                if (resolve(share.Child) is not { } id || id == share.Child) continue;
                point.Shares[i] = share with { Child = id };
                changed = true;
            }
            if (changed) (binding with { Root = root }).Write(model);
        }
    }
}

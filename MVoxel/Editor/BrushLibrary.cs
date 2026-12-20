using System.Text.Json;
using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed record SavedBrush(string Name, Rgba32 Color, bool Emissive, VoxelBrushShape Shape,
    int Radius, MaterialAsset? Material);

internal sealed record BrushList(string Name, List<SavedBrush> Brushes);

internal sealed class BrushLibrary(string path)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private string? _original;
    public List<BrushList> Lists { get; private set; } = [];
    public string? Error { get; private set; }

    public void Load()
    {
        try
        {
            _original = File.Exists(path) ? File.ReadAllText(path) : null;
            var lists = _original is null ? [] : JsonSerializer.Deserialize<List<BrushList>>(_original, Options);
            if (lists is null || lists.Any(list => list is null || string.IsNullOrWhiteSpace(list.Name) ||
                list.Brushes is null || list.Brushes.Any(b => b is null || string.IsNullOrWhiteSpace(b.Name) ||
                b.Radius is < 1 or > 8 || !Enum.IsDefined(b.Shape))))
                throw new InvalidDataException(UiText.Get("笔刷库格式无效"));
            Lists = lists;
            if (Lists.Count == 0) Lists.Add(new BrushList(UiText.Get("常用笔刷"), []));
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Error = ex.Message;
        }
    }

    public void Save()
    {
        try
        {
            if ((File.Exists(path) ? File.ReadAllText(path) : null) != _original)
                throw new IOException(UiText.Get("笔刷库已在外部更改，请重新加载。"));
            var text = JsonSerializer.Serialize(Lists, Options);
            AtomicFile.WriteText(path, text);
            _original = text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Error = ex.Message;
        }
    }

    public static MaterialAsset Snapshot(MaterialAsset asset) =>
        JsonSerializer.Deserialize<MaterialAsset>(JsonSerializer.Serialize(asset, Options), Options)!;

    public static MaterialAsset? Match(MaterialAsset snapshot, IReadOnlyList<MaterialAsset> assets)
    {
        var definition = JsonSerializer.Serialize(snapshot, Options);
        return assets.FirstOrDefault(a => a.Name == snapshot.Name && JsonSerializer.Serialize(a, Options) == definition);
    }
}

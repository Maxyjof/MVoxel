using System.Text.Json;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 片段引用通常相对项目，早期体素快照相对 Assets，二者均不得越出资产目录。
    private static string ResolveAnimationAssetPath(string projectRoot, string asset)
    {
        if (string.IsNullOrWhiteSpace(asset) || Path.IsPathRooted(asset) || asset.Contains(':'))
            throw new InvalidDataException(UiText.Format($"动画资产路径无效：{asset}"));
        var relative = asset.Replace('\\', '/');
        var assets = Path.GetFullPath(Path.Combine(projectRoot, "Assets")) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(relative.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
            ? projectRoot : assets, relative));
        if (!path.StartsWith(assets, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Format($"动画资产必须位于项目 Assets 内：{asset}"));
        return path;
    }

    private readonly record struct AnimationFileStamp(long Modified, long Size)
    {
        internal static AnimationFileStamp Read(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new AnimationFileStamp(file.LastWriteTimeUtc.Ticks, file.Length) : new AnimationFileStamp(0, -1);
        }
    }

    private readonly Dictionary<string, (AnimationFileStamp Stamp, AnimationClip Clip)> _animationClips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AnimationFileStamp> _previewSnapshotFiles = new(StringComparer.OrdinalIgnoreCase);

    private void AppendAnimationStamp(System.Text.StringBuilder signature, string asset)
    {
        var path = ResolveAnimationAssetPath(_project!.RootPath, asset);
        var stamp = AnimationFileStamp.Read(path);
        signature.Append('|').Append(path).Append(':').Append(stamp.Modified).Append(':').Append(stamp.Size);
    }

    private AnimationClip? LoadAnimationClip(string asset)
    {
        if (_project is null || string.IsNullOrWhiteSpace(asset)) return null;
        if (_samplingVideoBatch is { } batch)
            return batch.Clips.GetValueOrDefault(asset.Replace('\\', '/'))
                ?? throw new InvalidDataException(UiText.Format($"导出快照缺少动画片段：{asset}"));
        var path = ResolveAnimationAssetPath(_project.RootPath, asset);
        if (!path.EndsWith(".mvanim.json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.Get("请选择 .mvanim.json 动画片段"));
        var stamp = AnimationFileStamp.Read(path);
        if (stamp.Size < 0) throw new FileNotFoundException(UiText.Format($"找不到动画片段：{asset}"), path);
        if (_animationClips.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Clip;
        try
        {
            using var stream = File.OpenRead(path);
            var clip = JsonSerializer.Deserialize<AnimationClip>(stream, AnimationJsonOptions) ?? throw new InvalidDataException(UiText.Format($"动画片段内容为空：{asset}"));
            clip.Normalize();
            if (_animationClips.Count >= 32) _animationClips.Remove(_animationClips.Keys.First());
            _animationClips[path] = (stamp, clip);
            return clip;
        }
        catch (JsonException exception) { throw new InvalidDataException(UiText.Format($"动画片段格式无效：{asset}"), exception); }
    }

    private sealed record SnapshotCacheEntry(AnimationFileStamp Stamp, WeakReference<string>? FrozenJson, VoxelWorld World, int CellCount);
    private readonly Dictionary<string, SnapshotCacheEntry> _animationSnapshots = new(StringComparer.OrdinalIgnoreCase);

    private VoxelWorld ReadVoxelAnimationSnapshot(string asset)
    {
        var path = ResolveAnimationAssetPath(_project!.RootPath, asset);
        var stamp = default(AnimationFileStamp);
        string? frozen = null;
        _animationSnapshots.TryGetValue(path, out var cached);
        if (_samplingVideoBatch is { } batch)
        {
            if (!batch.VoxelSnapshots.TryGetValue(asset.Replace('\\', '/'), out frozen))
                throw new InvalidDataException(UiText.Format($"导出快照缺少体素动画数据：{asset}"));
            if (cached?.FrozenJson is { } prior && prior.TryGetTarget(out var json) && ReferenceEquals(json, frozen))
                return cached.World;
        }
        else
        {
            stamp = AnimationFileStamp.Read(path);
            if (stamp.Size < 0) throw new FileNotFoundException(UiText.Format($"找不到体素动画数据：{asset}"), path);
            _previewSnapshotFiles[path] = stamp;
            if (cached is { FrozenJson: null } && cached.Stamp == stamp) return cached.World;
        }

        try
        {
            using var stream = frozen is null ? File.OpenRead(path) : null;
            using var document = frozen is null ? JsonDocument.Parse(stream!) : JsonDocument.Parse(frozen);
            var world = new VoxelWorld();
            var writer = world.CreateBulkWriter();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var coordinate = new VoxelCoord64(item.GetProperty("x").GetInt64(), item.GetProperty("y").GetInt64(), item.GetProperty("z").GetInt64());
                var color = item.GetProperty("color");
                var rgba = new Rgba32(Channel(color, "r", "R"), Channel(color, "g", "G"), Channel(color, "b", "B"), Channel(color, "a", "A"));
                writer.Set(coordinate, new VoxelValue(rgba, item.GetProperty("material").GetUInt16(), item.GetProperty("flags").GetByte()));
            }
            var count = document.RootElement.GetArrayLength();
            _animationSnapshots.Remove(path);
            while (_animationSnapshots.Count > 0 && (_animationSnapshots.Count >= 8 ||
                   _animationSnapshots.Values.Sum(entry => (long)entry.CellCount) + count > 1_000_000))
                _animationSnapshots.Remove(_animationSnapshots.Keys.First());
            _animationSnapshots[path] = new SnapshotCacheEntry(stamp, frozen is null ? null : new WeakReference<string>(frozen), world, count);
            return world;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw new InvalidDataException(UiText.Format($"体素动画数据格式无效：{asset}"), exception);
        }

        static byte Channel(JsonElement color, string channel, string legacy) =>
            (color.TryGetProperty(channel, out var value) ? value : color.GetProperty(legacy)).GetByte();
    }
}

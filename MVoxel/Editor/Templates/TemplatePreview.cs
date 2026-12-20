using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Editor.Templates;

/// <summary>模板实际几何的正交色彩缩略图；后台串行生成，缓存像素，不保留大型世界。</summary>
internal static class TemplatePreview
{
    private const int Width = 180;
    private const int Height = 108;
    private static readonly Dictionary<ProjectTemplateId, Task<uint[]>> Cache = [];
    private static readonly SemaphoreSlim Builder = new(1, 1);

    internal static void Draw(ProjectTemplateId id)
    {
        if (id != ProjectTemplateId.Empty)
        {
            if (!Cache.TryGetValue(id, out var task))
            {
                task = Task.Run(async () =>
                {
                    await Builder.WaitAsync().ConfigureAwait(false);
                    try { return Build(id); }
                    catch (Exception exception)
                    {
                        MVoxelLog.Error($"模板缩略图生成失败：{id}", exception);
                        return Array.Empty<uint>();
                    }
                    finally { Builder.Release(); }
                });
                Cache[id] = task;
            }
            var origin = ImGui.GetCursorScreenPos();
            var size = new Vector2(Math.Clamp(ImGui.GetContentRegionAvail().X, 1F, ImGui.GetFontSize() * 18), 0F);
            size.Y = size.X * Height / Width;
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(origin, origin + size, 0xff25201b, 4F);
            if (task.IsCompletedSuccessfully && task.Result.Length == Width * Height)
            {
                var pixels = task.Result;
                var step = size / new Vector2(Width, Height);
                for (var y = 0; y < Height; y++)
                for (var x = 0; x < Width; x++)
                {
                    if (pixels[y * Width + x] == 0) continue;
                    var start = origin + new Vector2(x, y) * step;
                    draw.AddRectFilled(start, start + step, pixels[y * Width + x]);
                }
            }
            else draw.AddText(origin + new Vector2(12F, 12F), 0xffdddddd,
                task.IsCompleted ? UiText.Get("预览不可用，仍可创建项目") : UiText.Get("正在后台生成模板预览…"));
            ImGui.Dummy(size);
        }
    }

    private static uint[] Build(ProjectTemplateId id)
    {
        // 室内场景的正交全景会被外墙遮住。优先使用随程序打包的主相机图。
        var file = Path.Combine(AppContext.BaseDirectory, "Editor", "Brand", $"Preview{id}.png");
        if (File.Exists(file) && AppBranding.TryLoadPngPixels(file, out var rgba, out var w, out var h)
            && w <= Width && h <= Height)
        {
            var image = new uint[Width * Height];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                image[(y + (Height - h) / 2) * Width + x + (Width - w) / 2] =
                    BitConverter.ToUInt32(rgba, (y * w + x) * 4);
            return image;
        }
        var world = ProjectTemplateCatalog.BuildWorld(id, VoxelPalette.Build());
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var cell in world.EnumerateOccupied())
        {
            var p = cell.Coordinate;
            var x = (p.X - (double)p.Z) * .7071;
            var y = (p.X + (double)p.Z) * .35355 - p.Y * .866;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        var pixels = new uint[Width * Height];
        if (!double.IsFinite(minX)) return pixels;
        var scale = Math.Min((Width - 12) / Math.Max(1, maxX - minX), (Height - 12) / Math.Max(1, maxY - minY));
        var depths = Enumerable.Repeat(double.NegativeInfinity, Width * Height).ToArray();
        var offsetX = (Width - (maxX - minX) * scale) / 2;
        var offsetY = (Height - (maxY - minY) * scale) / 2;
        var radius = Math.Clamp((int)Math.Ceiling(scale * .65), 1, 6);
        foreach (var cell in world.EnumerateOccupied())
        {
            var p = cell.Coordinate;
            var x = (int)Math.Round(((p.X - (double)p.Z) * .7071 - minX) * scale + offsetX);
            var y = (int)Math.Round(((p.X + (double)p.Z) * .35355 - p.Y * .866 - minY) * scale + offsetY);
            var depth = p.X + (double)p.Z + p.Y;
            var c = cell.Value.Color;
            var color = (uint)(c.R | c.G << 8 | c.B << 16) | 0xff000000U;
            for (var dy = -radius; dy <= radius; dy++)
            for (var dx = -radius; dx <= radius; dx++)
            {
                var px = x + dx; var py = y + dy;
                if (px < 0 || px >= Width || py < 0 || py >= Height) continue;
                var index = py * Width + px;
                if (depth < depths[index]) continue;
                depths[index] = depth;
                pixels[index] = color;
            }
        }
        return pixels;
    }
}

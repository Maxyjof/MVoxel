using System.Text.Json;
using ImGuiNET;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Scene;
using MVoxel.Voxels;
using Vector2 = System.Numerics.Vector2;

namespace MVoxel.Editor;

/// <summary>
/// 项目资产的 Unity 式检视器：资产浏览器选中任何受支持文件后，
/// 右侧显示可验证的格式、内容摘要和可执行操作，而不是回到“未选择对象”。
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    private string _assetInspectorWorldPath = string.Empty;
    private DateTime _assetInspectorWorldStamp;
    private VoxelWorld? _assetInspectorWorld;

    private static readonly string[] ExrLayers = ["RGB", "Denoised", "Albedo", "Normal", "Z", "StdError"];
    private string _exrLayer = "RGB";
    private bool _exrHasDenoised;
    private DateTime _exrStamp;
    private Task<(int Width, int Height, bool HasDenoised, byte[] Pixels, int PreviewWidth, int PreviewHeight)>? _exrRead;

    private bool DrawExportExrInspector(string path)
    {
        ImGui.TextUnformatted(UiText.Get("多通道 EXR"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        var stamp = File.GetLastWriteTimeUtc(path);
        var reload = _assetPreviewPath != path || _exrStamp != stamp;
        if (reload)
        {
            _exrLayer = "RGB";
            _exrHasDenoised = false;
        }
        ImGui.TextUnformatted(UiText.Get("预览通道"));
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##ExrPreviewLayer", _exrLayer))
        {
            foreach (var layer in ExrLayers)
            {
                if (layer == "Denoised" && !_exrHasDenoised) continue;
                if (!ImGui.Selectable(layer, layer == _exrLayer) || layer == _exrLayer) continue;
                _exrLayer = layer;
                reload = true;
            }
            ImGui.EndCombo();
        }
        if (reload)
        {
            if (_assetPreviewTextureId != 0) _imguiRenderer?.UnregisterTexture(_assetPreviewTextureId);
            _assetPreviewTextureId = 0;
            _assetPreviewPath = path;
            _exrStamp = stamp;
            var layer = _exrLayer;
            _exrRead = Task.Run(() => Rendering.Vulkan.ExrEncoder.ReadPreview(path, layer));
        }
        if (_exrRead is { IsCompleted: true } read)
        {
            _exrRead = null;
            try
            {
                var result = read.GetAwaiter().GetResult();
                _exrHasDenoised = result.HasDenoised;
                _assetPreviewWidth = result.Width;
                _assetPreviewHeight = result.Height;
                _assetPreviewTextureId = _imguiRenderer?.RegisterTexture(result.Pixels, result.PreviewWidth, result.PreviewHeight) ?? 0;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
            {
                MVoxel.Core.MVoxelLog.Warn(e.Message);
            }
        }
        if (_assetPreviewTextureId == 0)
        {
            ImGui.TextWrapped(_exrRead is null ? UiText.Get("仅支持预览 MVoxel 导出的多通道 EXR。") : UiText.Get("正在读取通道…"));
            return true;
        }
        ImGui.TextDisabled(UiText.Format($"尺寸  {_assetPreviewWidth} × {_assetPreviewHeight}"));
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        ImGui.Image(_assetPreviewTextureId, new Vector2(width, width * _assetPreviewHeight / _assetPreviewWidth));
        return true;
    }

    private bool TryDrawSelectedAssetInspector()
    {
        if (_project is null || string.IsNullOrWhiteSpace(_assetBrowser.SelectedAssetPath)) return false;
        var relativePath = _assetBrowser.SelectedAssetPath.Replace('\\', '/');
        var absolutePath = Path.GetFullPath(Path.Combine(_project.AssetsPath,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(absolutePath)) return false;

        var kind = ProjectAssetCatalog.Classify(absolutePath, false);
        return kind switch
        {
            ProjectAssetKind.VoxelModel => DrawVoxelAssetInspector(relativePath, absolutePath),
            ProjectAssetKind.Scene => DrawSceneAssetInspector(relativePath, absolutePath),
            ProjectAssetKind.Prefab => DrawPrefabAssetInspector(relativePath, absolutePath),
            ProjectAssetKind.Palette => DrawPaletteAssetInspector(relativePath, absolutePath),
            ProjectAssetKind.RenderPreset => DrawRenderPresetInspector(relativePath, absolutePath),
            ProjectAssetKind.Generator => DrawGeneratorAssetInspector(relativePath, absolutePath),
            ProjectAssetKind.Script or ProjectAssetKind.Document or ProjectAssetKind.Timeline or ProjectAssetKind.AnimationClip or ProjectAssetKind.Unknown =>
                DrawTextAssetInspector(relativePath, absolutePath, kind),
            _ => false,
        };
    }

    private bool DrawVoxelAssetInspector(string relativePath, string path)
    {
        ImGui.Text(UiText.Get("体素数据"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        ImGui.TextDisabled(UiText.Format($"路径  {relativePath}"));
        ImGui.TextDisabled(UiText.Format($"格式  {Path.GetExtension(path).ToUpperInvariant()[1..]}"));
        ImGui.TextDisabled(UiText.Format($"大小  {new FileInfo(path).Length / 1024F:0.0} KB"));
        try
        {
            var world = LoadAssetWorld(path);
            ImGui.Text(UiText.Format($"体素数量  {world.OccupiedVoxelCount:N0}"));
            if (world.TryGetBounds(out var minimum, out var maximum))
            {
                ImGui.TextDisabled(UiText.Format($"包围盒  ({minimum.X},{minimum.Y},{minimum.Z}) → ({maximum.X},{maximum.Y},{maximum.Z})"));
                ImGui.TextDisabled(UiText.Format($"尺寸  {maximum.X - minimum.X + 1} × {maximum.Y - minimum.Y + 1} × {maximum.Z - minimum.Z + 1}"));
            }

            var native = path.EndsWith(".mvmodel", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".mvworld", StringComparison.OrdinalIgnoreCase);
            if (ImGui.Button(native ? UiText.Get("编辑体素资产") : UiText.Get("导入体素数据")))
            {
                OpenVoxelAssetStage(relativePath);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1F, .55F, .35F, 1F), UiText.Get("文件损坏或格式不受支持"));
            ImGui.TextWrapped(exception.Message);
        }

        return true;
    }

    private VoxelWorld LoadAssetWorld(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_assetInspectorWorld is not null &&
            string.Equals(_assetInspectorWorldPath, path, StringComparison.OrdinalIgnoreCase) &&
            _assetInspectorWorldStamp == stamp)
        {
            return _assetInspectorWorld;
        }

        var native = path.EndsWith(".mvmodel", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".mvworld", StringComparison.OrdinalIgnoreCase);
        var world = native && LargeWorldFormat.IsObjectDocument(path)
            ? LargeWorldFormat.ReadObjectPreview(path) : ReadVoxelAsset(path);
        _assetInspectorWorldPath = path;
        _assetInspectorWorldStamp = stamp;
        _assetInspectorWorld = world;
        return world;
    }

    private static bool DrawSceneAssetInspector(string relativePath, string path)
    {
        ImGui.Text(UiText.Get("场景"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        ImGui.TextDisabled(UiText.Format($"路径  {relativePath}"));
        try
        {
            var scene = SceneSerializer.Load(path);
            var models = scene.Objects.Count(item => item.Components.Any(SceneComponentTypes.IsVoxelModel));
            var cameras = scene.Objects.Count(item => item.Components.Any(SceneComponentTypes.IsCamera));
            var lights = scene.Objects.Count(item => item.Components.Any(SceneComponentTypes.IsLight));
            ImGui.Text(UiText.Format($"对象  {scene.Objects.Count}"));
            ImGui.TextDisabled(UiText.Format($"模型  {models}    相机  {cameras}    光照  {lights}"));
            ImGui.TextDisabled(UiText.Format($"图层  {scene.LayerNames.Count}"));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1F, .55F, .35F, 1F), UiText.Get("场景文件损坏或版本不受支持"));
            ImGui.TextWrapped(exception.Message);
        }

        return true;
    }

    private static bool DrawPrefabAssetInspector(string relativePath, string path)
    {
        ImGui.Text(UiText.Get("预制体"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        ImGui.TextDisabled(UiText.Format($"路径  {relativePath}"));
        try
        {
            var prefab = PrefabSerializer.Load(path);
            ImGui.Text(UiText.Format($"对象  {prefab.Objects.Count}"));
            ImGui.TextDisabled(UiText.Format($"名称  {prefab.Name}"));
            ImGui.TextDisabled(prefab.BaseAssetPath.Length == 0
                ? UiText.Get("类型  普通预制体")
                : UiText.Format($"类型  预制体变体 · 基础：{prefab.BaseAssetPath}"));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1F, .55F, .35F, 1F), UiText.Get("预制体文件损坏或为空"));
            ImGui.TextWrapped(exception.Message);
        }

        return true;
    }

    private bool DrawPaletteAssetInspector(string relativePath, string path)
    {
        ImGui.Text(UiText.Get("调色盘"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        ImGui.TextDisabled(UiText.Format($"路径  {relativePath}"));
        try
        {
            var colors = PaletteFormat.Load(path);
            ImGui.TextDisabled(UiText.Format($"256 色 · {new FileInfo(path).Length:N0} 字节 · BGRA"));
            if (ImGui.Button(UiText.Get("在项目设置中编辑"), new Vector2(-1F, 30F)))
            {
                OpenSettings(1, 3);
                SetStatus(UiText.Get("已打开项目设置的“调色盘”，可编辑当前调色盘颜色"));
            }
            var draw = ImGui.GetWindowDrawList();
            var start = ImGui.GetCursorScreenPos();
            const float cell = 15F;
            for (var index = 0; index < colors.Length; index++)
            {
                var x = index % 16;
                var y = index / 16;
                var min = start + new Vector2(x * cell, y * cell);
                var max = min + new Vector2(cell - 1F, cell - 1F);
                var color = colors[index];
                draw.AddRectFilled(min, max, ToPackedColor(System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B)));
            }

            ImGui.Dummy(new Vector2(16F * cell, 16F * cell));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1F, .55F, .35F, 1F), UiText.Get("调色盘文件损坏或长度不正确"));
            ImGui.TextWrapped(exception.Message);
        }

        return true;
    }

    private bool DrawRenderPresetInspector(string relativePath, string path)
    {
        ImGui.Text(UiText.Get("渲染预设"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        ImGui.TextDisabled(UiText.Format($"路径  {relativePath}"));
        try
        {
            var settings = RenderSettings.FromJson(File.ReadAllText(path));
            ImGui.TextDisabled(UiText.Format($"地面  {(settings.ShowGround ? UiText.Get("开启") : UiText.Get("关闭"))}    太阳  {(settings.SunEnabled ? UiText.Get("开启") : UiText.Get("关闭"))}"));
            ImGui.TextDisabled(UiText.Format($"路径追踪  {(settings.PathTracingEnabled ? UiText.Get("开启") : UiText.Get("关闭"))}    调色着色  {(settings.PaletteShading ? UiText.Get("开启") : UiText.Get("关闭"))}"));
            ImGui.TextDisabled(UiText.Format($"曝光  {settings.Exposure:0.00}    视场角  {settings.CameraFovDegrees:0.0}°"));
            if (UiScale.Button(UiText.Get("应用到当前项目"), 145F, 30F))
            {
                var name = RenderPresetKey(_project!, path);
                ApplyRenderPresetSettings(settings, name);
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1F, .55F, .35F, 1F), UiText.Get("渲染预设损坏或格式不受支持"));
            ImGui.TextWrapped(exception.Message);
        }

        return true;
    }

    private bool DrawGeneratorAssetInspector(string relativePath, string path)
    {
        ImGui.Text(UiText.Get("生成器"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        ImGui.TextDisabled(UiText.Format($"路径  {relativePath}"));
        try
        {
            var asset = GeneratorAsset.Load(path);
            ImGui.TextDisabled(UiText.Format($"语言  {asset.Language}    源码  {asset.Source.Length:N0} 字符"));
            if (UiScale.Button(UiText.Get("在生成器面板打开"), 150F, 30F)) OpenGeneratorAsset(relativePath);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1F, .55F, .35F, 1F), UiText.Get("生成器文件损坏或格式不受支持"));
            ImGui.TextWrapped(exception.Message);
        }

        return true;
    }

    private static bool DrawTextAssetInspector(string relativePath, string path, ProjectAssetKind kind)
    {
        ImGui.Text(ProjectAssetCatalog.KindLabel(kind));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        var info = new FileInfo(path);
        ImGui.TextDisabled(UiText.Format($"路径  {relativePath}"));
        ImGui.TextDisabled(UiText.Format($"大小  {info.Length:N0} 字节    修改时间  {info.LastWriteTime:yyyy-MM-dd HH:mm}"));
        if (kind is ProjectAssetKind.Script or ProjectAssetKind.Document or ProjectAssetKind.Timeline or ProjectAssetKind.AnimationClip)
        {
            try
            {
                ImGui.TextDisabled(UiText.Get("内容预览"));
                var preview = File.ReadLines(path).Take(8).ToArray();
                ImGui.BeginChild("##AssetTextPreview", new Vector2(0F, Math.Min(150F, 24F + preview.Length * 18F)), ImGuiChildFlags.Borders);
                foreach (var line in preview) ImGui.TextUnformatted(line);
                ImGui.EndChild();
            }
            catch (IOException)
            {
                ImGui.TextDisabled(UiText.Get("无法读取文本内容"));
            }
        }

        return true;
    }
}

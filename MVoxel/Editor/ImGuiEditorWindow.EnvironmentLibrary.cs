using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Rendering;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private sealed record WorldPreset(string Name, SceneEnvironmentSettings Settings, byte[]? Thumbnail, int Version = 1);
    private const string PresetFilter = "MVoxel (*.mvenv)\0*.mvenv\0";
    private static string PresetFolder => AppPaths.ConfigPath("Environments");
    private string _environmentName = "Landscape";
    private byte[]? _environmentCover;
    private readonly List<WorldPreset> _environmentShelf = [];
    private bool _environmentShelfLoaded;
    private readonly Dictionary<byte[],nint> _environmentTextures = [];

    private static WorldPreset ReadEnvironmentPreset(string file)
    {
        if (new FileInfo(file).Length > 2097152) throw new InvalidDataException(UiText.Get("预设过大"));
        var preset = JsonSerializer.Deserialize<WorldPreset>(File.ReadAllBytes(file),EnvironmentJsonOptions);
        if (preset is not { Version: 1, Settings: not null } || string.IsNullOrWhiteSpace(preset.Name) ||
            preset.Name.Length > 128 || preset.Thumbnail is { Length: not 36864 })
            throw new InvalidDataException(UiText.Get("无效的环境预设"));
        preset.Settings.Normalize();
        return preset;
    }

    private void SaveToShelf(WorldPreset item)
    {
        Directory.CreateDirectory(PresetFolder);
        string path = Path.Combine(PresetFolder, Guid.NewGuid().ToString("N")+".mvenv");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item, EnvironmentJsonOptions);
        if (bytes.Length > 2097152) throw new InvalidDataException(UiText.Get("预设过大"));
        File.WriteAllBytes(path,bytes);
        if (_environmentShelfLoaded) _environmentShelf.Insert(0,item);
    }

    private object ManageEnvironmentPreset(JsonElement arguments) => RunOnUi(() =>
    {
        var action = ReadString(arguments, "action");
        var path = Path.GetFullPath(ReadString(arguments, "path") ?? throw new ArgumentException("path"));
        if (!path.EndsWith(".mvenv",StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("*.mvenv");
        var scene = _sceneDocument ?? throw new InvalidOperationException(UiText.Get("请先打开项目"));
        WorldPreset preset;
        if (action == "export")
        {
            var name = ReadString(arguments, "name") ?? Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128) throw new ArgumentException("name");
            var cover = ReadString(arguments,"cover");
            preset = new(name,scene.Environment,cover == null ? null : CoverPixels(cover));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(preset,EnvironmentJsonOptions);
            if (bytes.Length > 2097152) throw new InvalidDataException(UiText.Get("预设过大"));
            using var output = new FileStream(path,FileMode.CreateNew,FileAccess.Write);
            output.Write(bytes);
        }
        else
        {
            preset = ReadEnvironmentPreset(path);
            if (action == "import") SaveToShelf(preset);
            else if (action == "apply")
            {
                scene.Environment = preset.Settings;
                scene.Environment.ApplyTo(_renderSettings);
                MarkSceneDocumentDirty();
                _pipeline?.ResetAccumulation();
            }
            else throw new ArgumentException("export / import / apply");
        }
        return new { action, path, preset.Name, cover = preset.Thumbnail != null };
    });

    private static SceneEnvironmentSettings CopyEnvironment(SceneEnvironmentSettings value) =>
        JsonSerializer.Deserialize<SceneEnvironmentSettings>(JsonSerializer.SerializeToUtf8Bytes(value,
            EnvironmentJsonOptions), EnvironmentJsonOptions)!;

    private static SceneEnvironmentSettings Landscape(int style)
    {
        var s = new SceneEnvironmentSettings
        {
            FogSkyFogStrength = .12F, SkyAmbient = .62F, ShowGround = false, ShowWater = true, VoxelWater = true,
            WaterBlockLayers = 2, WaterSplashHeight = 2, WaterShoreFoam = .84F,
            WaterArea = new() { Shape = 1, Radius = 160 },
            WaterHeight = 1, WaterWaveLength = 21, WaterColor = new(.025F,.27F,.36F),
            OceanSimulation = new() { Enabled = true },
            ProceduralTerrain = new() { Enabled = true, Height = 32, BeachLevel = .34F, Snowline = .71F },
            VolumetricClouds = new() { Enabled = true, Altitude = 36, Thickness = 19, Layers = 1, Coverage = .38F, CenterZ = -44 },
            DayNight = new() { Enabled = true, TimeOfDay = 10.4F },
            Backdrop = new() { CloudCover = .13F, Skyline = .56F },
            WeatherInteraction = new() { Enabled = true, Haze = .025F, Shafts = .025F }
        };
        if (style == 1)
        {
            s.DayNight.TimeOfDay = 17.48F;
            s.ProceduralTerrain.Canyon = .87F;
            s.ProceduralTerrain.IslandFalloff = .48F;
            s.ProceduralTerrain.Height = 35;
            s.VolumetricClouds.Coverage = .33F;
            s.VolumetricClouds.Thickness = 14;
            s.SkyAmbient = .95F;
            s.WeatherInteraction.Haze = .065F;
            s.WeatherInteraction.Shafts = .045F;
        }
        if (style == 2)
        {
            s.DayNight.TimeOfDay = 21;
            s.WeatherSnowIntensity = .18F;
            s.SnowSize = .52F;
            s.DayNight.StarVisibility = .36F;
            s.DayNight.AmbientNight = .17F;
            s.ProceduralTerrain.Snowline = .35F;
            s.VolumetricClouds.Coverage = .28F;
            s.DayNight.MoonIntensity = .52F;
        }
        return s;
    }

    private static byte[] CoverPixels(string path)
    {
        if (new FileInfo(path).Length > 16777216 || !AppBranding.TryLoadPngPixels(path,out var pixels,out var w,out var h))
            throw new InvalidDataException(UiText.Get("无法读取缩略图"));
        byte[] result = new byte[128*72*4];
        float scale = Math.Min(w/128F,h/72F);
        for (int y=0;y<72;y++)
        for (int x=0;x<128;x++)
        {
            int sx = Math.Clamp((int)((x-63.5F)*scale+w*.5F),0,w-1);
            int sy = Math.Clamp((int)((y-35.5F)*scale+h*.5F),0,h-1);
            Buffer.BlockCopy(pixels,(sy*w+sx)*4,result,(y*128+x)*4,4);
        }
        return result;
    }

    private void DrawEnvironmentLibrary(SceneEnvironmentSettings environment)
    {
        try
        {
            if (!_environmentShelfLoaded)
            {
                _environmentShelfLoaded = true;
                if (Directory.Exists(PresetFolder))
                    foreach (var file in Directory.EnumerateFiles(PresetFolder,"*.mvenv").OrderByDescending(File.GetLastWriteTimeUtc))
                        try { _environmentShelf.Add(ReadEnvironmentPreset(file)); }
                        catch (Exception error) { SetStatus(error.Message); }
            }
            ImGui.TextWrapped(UiText.Get("应用预设将替换当前环境。需要保留时请先保存到库。"));
            string[] names = ["晴日群岛","日落峡谷","雪夜海岸"];
            for (int i=0;i<names.Length;i++)
            {
                var text = UiText.Get(names[i]);
                if (i>0 && ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X +
                    ImGui.CalcTextSize(text).X + 2*ImGui.GetStyle().FramePadding.X < ImGui.GetWindowPos().X+ImGui.GetWindowWidth()-ImGui.GetStyle().WindowPadding.X)
                    ImGui.SameLine();
                if (ImGui.Button(text)) _sceneDocument!.Environment = Landscape(i);
            }
            if (EnvironmentSection("保存与分享"))
            {
                BeginInspectorField(UiText.Get("预设名称"));
                ImGui.InputText("##presetName",ref _environmentName,96);
                if (ImGui.Button(UiText.Get("选择封面 PNG")) &&
                    NativeDialogs.PickFile("PNG","PNG\0*.png\0") is { } image)
                    _environmentCover = CoverPixels(image);
                if (_environmentCover != null)
                {
                    ImGui.SameLine();
                    if (ImGui.Button(UiText.Get("清除封面"))) _environmentCover = null;
                }
                if (ImGui.Button(UiText.Get("保存到库")))
                {
                    if (string.IsNullOrWhiteSpace(_environmentName)) throw new InvalidDataException(UiText.Get("请输入预设名称"));
                    SaveToShelf(new(_environmentName.Trim(),CopyEnvironment(environment),_environmentCover));
                }
                ImGui.SameLine();
                if (ImGui.Button(UiText.Get("导入预设")) &&
                    NativeDialogs.PickFile(UiText.Get("导入预设"),PresetFilter) is { } import)
                    SaveToShelf(ReadEnvironmentPreset(import));
            }
            if (_environmentShelf.Count < 1) return;
            ImGui.Separator();
            for (int i=0;i<_environmentShelf.Count;i++)
            {
                var item = _environmentShelf[i];
                if (item.Thumbnail is { } pixels && _imguiRenderer != null)
                {
                    if (!_environmentTextures.TryGetValue(pixels,out var id))
                        _environmentTextures[pixels] = id = _imguiRenderer.RegisterTexture(pixels,128,72);
                    float w = Math.Min(ImGui.GetContentRegionAvail().X, ImGui.GetFontSize()*10);
                    ImGui.Image(id,new Vector2(w,w*9/16));
                }
                ImGui.TextWrapped(item.Name);
                if (ImGui.Button(UiText.Get("应用预设")+"##apply"+i))
                    _sceneDocument!.Environment = CopyEnvironment(item.Settings);
                ImGui.SameLine();
                if (ImGui.Button(UiText.Get("导出预设")+"##export"+i) &&
                    NativeDialogs.SaveFile(UiText.Get("导出预设"),PresetFilter,"mvenv","Environment.mvenv") is { } export)
                    File.WriteAllBytes(export,JsonSerializer.SerializeToUtf8Bytes(item,EnvironmentJsonOptions));
                ImGui.Separator();
            }
        }
        catch (Exception error) { SetStatus(error.Message); }
    }
}

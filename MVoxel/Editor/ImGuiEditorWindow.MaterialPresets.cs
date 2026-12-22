using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Project;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _materialPresetIndex;
    private bool _previewVoxelSample;
    private float _sampleYaw = .62F;

    private void DrawMaterialPresets(MaterialAsset material)
    {
        if (!ImGui.TreeNode(UiText.Get("材质预设"))) return;
        var items = MaterialPresetLibrary.Items;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##preset", UiText.Get(items[_materialPresetIndex].Title)))
        {
            for (var i = 0; i < items.Length; i++)
            {
                var selected = i == _materialPresetIndex;
                if (ImGui.Selectable(UiText.Get(items[i].Title), selected)) _materialPresetIndex = i;
                if (selected) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }

        var preset = items[_materialPresetIndex];
        var sample = preset.Sample;
        var available = ImGui.GetContentRegionAvail().X;
        var voxelLabel = UiText.Get("体素样件");
        if (ImGui.RadioButton(UiText.Get("球体"), !_previewVoxelSample)) _previewVoxelSample = false;
        if (ImGui.GetItemRectSize().X + ImGui.GetStyle().ItemSpacing.X + ImGui.GetFrameHeight() +
            ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(voxelLabel).X <= available) ImGui.SameLine();
        if (ImGui.RadioButton(voxelLabel, _previewVoxelSample)) _previewVoxelSample = true;
        var size = Math.Min(available, ImGui.GetFontSize() * 6);
        if (size > 0)
        {
            DrawPresetSwatch(preset, size);
            var label = UiText.Format($"示例色 #{sample.R:X2}{sample.G:X2}{sample.B:X2}");
            if (ImGui.GetContentRegionAvail().X >= size + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(label).X)
                ImGui.SameLine();
            ImGui.BeginGroup();
            ImGui.TextWrapped(label);
            ImGui.TextWrapped(UiText.Format($"粗糙度 {preset.Roughness:0.###}"));
            ImGui.TextWrapped(UiText.Format($"金属度 {preset.Metallic:0.##}"));
            if (preset.Ior.HasValue) ImGui.TextWrapped(UiText.Format($"折射率 {preset.Ior.Value:0.##}"));
            ImGui.EndGroup();
        }
        ImGui.TextWrapped(UiText.Get(preset.Flags switch
        {
            VoxelFlags.Translucent => "用于半透明体素。预设保留原有体素颜色和标记。",
            VoxelFlags.Emissive => "用于发光体素。预设保留原有体素颜色和标记。",
            _ => "用于不透明体素。预设保留原有体素颜色和标记。"
        }));
        if (ImGui.Button(UiText.Get("载入预设参数")))
        {
            preset.Apply(material);
            SetStatus(UiText.Get("已载入参数，保存材质后更新引用它的模型。"));
        }
        ImGui.TreePop();
    }

    // 固定光位的示意色样。使用小网格避免为每次浏览重新启动场景渲染。
    private void DrawPresetSwatch(MaterialPreset preset, float size)
    {
        var origin = ImGui.GetCursorScreenPos();
        if (_previewVoxelSample)
        {
            ImGui.InvisibleButton("##voxelSample", new Vector2(size));
            if (ImGui.IsItemHovered() || ImGui.IsItemActive()) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
            if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                _sampleYaw = MathF.IEEERemainder(_sampleYaw + ImGui.GetIO().MouseDelta.X * MathF.PI / size, MathF.Tau);
        }
        else ImGui.Dummy(new Vector2(size));
        if (!ImGui.IsItemVisible()) return;
        var draw = ImGui.GetWindowDrawList();
        var c = preset.Sample;
        var rgb = new Vector3(c.R, c.G, c.B) / 255F;
        var light = Vector3.Normalize(new Vector3(-.6F, -.8F, .75F));
        var shine = Vector3.Normalize(light + Vector3.UnitZ);
        var exponent = 2F / Math.Max(.006F, preset.Roughness * preset.Roughness);
        var reflection = Vector3.Lerp(Vector3.One, rgb, preset.Metallic);
        var (sin, cos) = MathF.SinCos(_sampleYaw);
        var eye = Vector3.Normalize(new Vector3(sin, .58F, cos));
        var right = new Vector3(cos, 0, -sin);
        var up = Vector3.Cross(eye, right);
        var inverse = new Vector3(Reciprocal(eye.X), 1 / eye.Y, Reciprocal(eye.Z));
        const int cells = 44;
        var step = size / cells;
        for (var y = 0; y < cells; y++)
        for (var x = 0; x < cells; x++)
        {
            float u = (x + .5F) * 2 / cells - 1, v = (y + .5F) * 2 / cells - 1;
            Vector3 normal;
            float thickness;
            if (_previewVoxelSample)
            {
                if (!SampleSteps((right * u - up * v) * 5, inverse, out var face, out thickness)) continue;
                normal = new Vector3(Vector3.Dot(face, right), -Vector3.Dot(face, up), Vector3.Dot(face, eye));
            }
            else
            {
                var r2 = u * u + v * v;
                if (r2 > 1) continue;
                normal = new Vector3(u, v, MathF.Sqrt(1 - r2));
                thickness = normal.Z * 6;
            }
            var diffuse = .35F + .65F * Math.Max(0, Vector3.Dot(normal, light));
            var glow = MathF.Pow(Math.Max(0, Vector3.Dot(normal, shine)), exponent);
            var pixel = rgb * (diffuse + (preset.Emission ?? 0) * .35F);
            if (c.A < 255)
            {
                var tile = ((x / 6 + y / 6) & 1) == 0 ? .36F : .84F;
                var opacity = preset.Opacity ?? c.A / 255F;
                var extinction = (preset.Haze ?? 0) + (preset.Scatter ?? 0) * .5F;
                var transmission = MathF.Pow(1 - opacity, thickness) * MathF.Exp(-extinction * thickness);
                pixel = Vector3.Lerp(pixel, rgb * tile, transmission * (1 - preset.Roughness));
            }
            pixel += reflection * (glow * preset.Specular + .36F * MathF.Pow(1 - normal.Z, 3));
            var p = origin + new Vector2(x, y) * step;
            draw.AddRectFilled(p, p + new Vector2(step), ImGui.ColorConvertFloat4ToU32(new Vector4(Vector3.Clamp(pixel, Vector3.Zero, Vector3.One), 1)));
        }

        static float Reciprocal(float v) => 1F / MathF.CopySign(MathF.Max(MathF.Abs(v), 1e-6F), v);
    }

    // 正交射线与三个互不重叠的实心方台求交。累加实际穿过的格数，最近的出射面决定法线。
    private static bool SampleSteps(Vector3 origin, Vector3 inverse, out Vector3 normal, out float thickness)
    {
        normal = default;
        thickness = 0;
        float nearest = float.NegativeInfinity;
        for (var level = 0; level < 3; level++)
        {
            var half = 3 - level;
            var y = level * 2 - 3;
            var a = (new Vector3(-half, y, -half) - origin) * inverse;
            var b = (new Vector3(half, y + 2, half) - origin) * inverse;
            var start = Vector3.Min(a, b);
            var end = Vector3.Max(a, b);
            var entry = MathF.Max(start.X, MathF.Max(start.Y, start.Z));
            var exit = MathF.Min(end.X, MathF.Min(end.Y, end.Z));
            if (exit <= entry) continue;
            thickness += exit - entry;
            if (exit <= nearest) continue;
            nearest = exit;
            normal = end.X == exit ? Vector3.UnitX * MathF.Sign(inverse.X)
                   : end.Y == exit ? Vector3.UnitY : Vector3.UnitZ * MathF.Sign(inverse.Z);
        }
        return thickness > 0;
    }

    private static EditorCommandEntry[] MaterialPresetCommands() =>
    [
        new("material.presets", UiText.Get("材质"), UiText.Get("材质预设"),
            UiText.Get("列出材质预设、示例颜色和体素标记"), []),
        new("material.createPreset", UiText.Get("材质"), UiText.Get("从预设创建材质"),
            UiText.Get("新建预设材质，不覆盖文件，不修改体素。"),
            [Param("path", "string", true, UiText.Get("相对Assets目录的.material路径")),
             Param("preset", "string", true, UiText.Get("来自 material.presets 的预设 ID")),
             Param("name", "string", false, UiText.Get("材质名称"))])
    ];

    private static object DescribeMaterialPresets() => new
    {
        presets = MaterialPresetLibrary.Items.Select(p => new
        {
            id = p.Id, name = UiText.Get(p.Title),
            rgba = new int[] { p.Sample.R, p.Sample.G, p.Sample.B, p.Sample.A },
            translucent = p.Flags == VoxelFlags.Translucent, emissive = p.Flags == VoxelFlags.Emissive,
            roughness = p.Roughness, metallic = p.Metallic, specular = p.Specular, ior = p.Ior,
            emissiveScale = p.Emission, opacity = p.Opacity, volumeScattering = p.Scatter, hazeDensity = p.Haze
        }).ToArray()
    };

    private object CreatePresetMaterial(JsonElement arguments) => RunOnUi(() =>
    {
        RequireMaterialArguments(arguments, "path", "preset", "name");
        var id = ReadString(arguments, "preset");
        var preset = MaterialPresetLibrary.Items.FirstOrDefault(p => p.Id == id) ??
            throw new ArgumentException(UiText.Get("请使用 material.presets 列出的预设 ID。"));
        if (ReadString(arguments, "path")?.Replace('\\', '/').StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) == true)
            throw new ArgumentException("Use an Assets-relative path such as Materials/Glow.material, without the Assets/ prefix.");
        var path = RequireMaterialPath(arguments);
        if (File.Exists(path)) throw new InvalidOperationException(UiText.Get("材质资产已存在，不允许覆盖；材质参数请在材质检查器中编辑"));
        var name = ReadString(arguments, "name");
        var material = MaterialAsset.CreateDefault(string.IsNullOrWhiteSpace(name) ? UiText.Get(preset.Title) : name);
        preset.Apply(material);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        material.Save(path);
        ReloadMaterialTable();
        _pipeline?.ResetAccumulation();
        SetStatus(UiText.Format($"已新建材质：{material.Name}，参数请在材质检查器中编辑"));
        return DescribeMaterial(material);
    });
}

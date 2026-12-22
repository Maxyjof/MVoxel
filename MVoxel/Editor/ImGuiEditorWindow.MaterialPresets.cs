using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Project;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _materialPresetIndex;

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
        var size = Math.Min(ImGui.GetContentRegionAvail().X, ImGui.GetFontSize() * 5);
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
    private static void DrawPresetSwatch(MaterialPreset preset, float size)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(size));
        if (!ImGui.IsItemVisible()) return;
        var draw = ImGui.GetWindowDrawList();
        var c = preset.Sample;
        var rgb = new Vector3(c.R, c.G, c.B) / 255F;
        var light = Vector3.Normalize(new Vector3(-.6F, -.8F, .75F));
        var shine = Vector3.Normalize(light + Vector3.UnitZ);
        var exponent = 2F / Math.Max(.006F, preset.Roughness * preset.Roughness);
        var reflection = Vector3.Lerp(Vector3.One, rgb, preset.Metallic);
        const int cells = 28;
        var step = size / cells;
        for (var y = 0; y < cells; y++)
        for (var x = 0; x < cells; x++)
        {
            float u = (x + .5F) * 2 / cells - 1, v = (y + .5F) * 2 / cells - 1;
            var r2 = u * u + v * v;
            if (r2 > 1) continue;
            var normal = new Vector3(u, v, MathF.Sqrt(1 - r2));
            var diffuse = .35F + .65F * Math.Max(0, Vector3.Dot(normal, light));
            var glow = MathF.Pow(Math.Max(0, Vector3.Dot(normal, shine)), exponent);
            var pixel = rgb * (diffuse + (preset.Emission ?? 0) * .35F);
            if (c.A < 255)
            {
                var tile = ((x / 6 + y / 6) & 1) == 0 ? .36F : .84F;
                pixel = Vector3.Lerp(rgb * tile, pixel, c.A / 255F + preset.Roughness);
            }
            pixel += reflection * (glow * preset.Specular + .36F * MathF.Pow(1 - normal.Z, 3));
            var p = origin + new Vector2(x, y) * step;
            draw.AddRectFilled(p, p + new Vector2(step), ImGui.ColorConvertFloat4ToU32(new Vector4(pixel, 1)));
        }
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

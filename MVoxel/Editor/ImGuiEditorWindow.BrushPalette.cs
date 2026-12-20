using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 保存资产路径，避免切换模型后相同编号的槽位指向另一种材质。
    private readonly record struct BrushSwatch(Rgba32 Color, string Material, bool Emissive);
    private readonly List<BrushSwatch> _recentBrushes = [];
    private object? _brushProject;

    private void SyncBrushProject()
    {
        if (ReferenceEquals(_brushProject, _project)) return;
        _brushProject = _project;
        _recentBrushes.Clear();
        _projectBrushes = null;
        _importBrush = null;
        _brushListIndex = 0;
    }

    private static string BrushAsset(SceneObject? model, ushort slot)
    {
        if (slot == 0 || model?.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel) is not { } component)
            return string.Empty;
        return (SceneComponentTypes.ReadVoxelModel(component).MaterialSlots ?? [])
            .FirstOrDefault(x => x.Slot == slot).MaterialAsset ?? string.Empty;
    }

    private void RememberBrush(SceneObject target, VoxelValue value)
    {
        if (value.IsEmpty) return;
        SyncBrushProject();
        var path = BrushAsset(target, value.MaterialSlot);
        if (value.MaterialSlot != 0 && path.Length == 0) return;
        var entry = new BrushSwatch(value.Color, path, (value.Flags & VoxelFlags.Emissive) != 0);
        if (_recentBrushes.Count > 0 && _recentBrushes[0] == entry) return;
        _recentBrushes.Remove(entry);
        _recentBrushes.Insert(0, entry);
        if (_recentBrushes.Count > 8) _recentBrushes.RemoveAt(8);
    }

    private bool SelectBrushAsset(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            SetModelBrushMaterialSlot(0);
            return true;
        }
        var id = _voxelEditTargetId ?? _selectedSceneObjectId;
        var model = _sceneDocument?.Objects.FirstOrDefault(x => x.Id == id);
        if (model is null || FindBrushModelComponent() is not { } component || FindMaterialAsset(path) is null)
            return false;
        var data = SceneComponentTypes.ReadVoxelModel(component);
        var bindings = (data.MaterialSlots ?? []).ToDictionary(x => x.Slot);
        var slot = bindings.Values.FirstOrDefault(x =>
            string.Equals(path, x.MaterialAsset, StringComparison.OrdinalIgnoreCase)).Slot;
        if (slot == 0)
        {
            if (model.Locked || !component.Enabled) return false;
            var used = bindings.Keys.ToHashSet();
            if (_runtimeMaterialSlotsByObject.TryGetValue(model.Id, out var runtimeSlots))
                used.UnionWith(runtimeSlots.Keys);
            if (_objectVoxels.TryGetWorld(model.Id, out var world))
                foreach (var cell in world.EnumerateOccupied()) used.Add(cell.Value.MaterialSlot);
            slot = Enumerable.Range(1, ushort.MaxValue).FirstOrDefault(i => !used.Contains(i));
            if (slot == 0) return false;
            bindings[slot] = new MaterialSlotBinding(slot, path);
            SaveModelMaterialBindings(model, component, data, bindings);
        }
        SetModelBrushMaterialSlot((ushort)slot);
        return true;
    }

    private void SampleModelBrush(StableId owner, VoxelValue value)
    {
        _sampledBrushColor = value.Color;
        if (_onlyPaintColor && (_activeTool == EditorTool.Recolor ||
            _toolBeforeSample == EditorTool.Recolor && _activeTool == EditorTool.Eyedropper)) return;
        _brushEmissive = (value.Flags & VoxelFlags.Emissive) != 0;
        var source = _sceneDocument?.Objects.FirstOrDefault(x => x.Id == owner);
        var path = BrushAsset(source, value.MaterialSlot);
        if ((value.MaterialSlot != 0 && path.Length == 0) || !SelectBrushAsset(path))
        {
            SetModelBrushMaterialSlot(0);
            SetStatus(UiText.Get("已取颜色和发光，源材质不可用，已选默认材质。"));
        }
        else SetStatus(UiText.Get("已取样颜色、材质和发光"));
    }

    private static Vector4 BrushVector(Rgba32 c) => new Vector4(c.R, c.G, c.B, c.A) / 255F;

    private void DrawRecentBrushes()
    {
        SyncBrushProject();
        if (_recentBrushes.Count == 0) return;
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(UiText.Get("最近笔刷"));
        var size = ImGui.GetFrameHeight();
        for (var i = 0; i < _recentBrushes.Count; i++)
        {
            var swatch = _recentBrushes[i];
            var asset = swatch.Material.Length == 0 ? null : FindMaterialAsset(swatch.Material);
            var label = asset?.Name ?? UiText.Get(swatch.Material.Length == 0 ? "默认材质" : "资产缺失");
            ContinueMaterialControl(size);
            ImGui.PushID(i);
            if (ImGui.ColorButton("##recent", BrushVector(swatch.Color),
                    ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.AlphaPreviewHalf, new Vector2(size)))
            {
                if (_activeTool == EditorTool.Recolor && _onlyPaintColor)
                    _sampledBrushColor = swatch.Color;
                else if (SelectBrushAsset(swatch.Material))
                {
                    _sampledBrushColor = swatch.Color;
                    _brushEmissive = swatch.Emissive;
                }
                else SetStatus(UiText.Get("无法使用该材质，请检查资产或模型槽位。"));
            }
            if (swatch.Emissive)
            {
                var center = ImGui.GetItemRectMax() - new Vector2(size * .24F);
                var draw = ImGui.GetWindowDrawList();
                draw.AddCircleFilled(center, size * .18F, 0xff252525);
                draw.AddCircleFilled(center, size * .12F, 0xffffffff);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{label} · {UiText.Get(swatch.Emissive ? "自发光" : "普通")}\nRGBA {swatch.Color.R}, {swatch.Color.G}, {swatch.Color.B}, {swatch.Color.A}");
            ImGui.PopID();
        }
    }

    private void DrawModelBrushPalette()
    {
        ImGui.PushID("BrushPalette");
        if (_activeTool is EditorTool.Draw or EditorTool.Erase or EditorTool.Recolor)
        {
            var width = ImGui.GetContentRegionAvail().X;
            var shapeWidth = ImGui.GetFrameHeight() + Math.Max(ImGui.CalcTextSize(UiText.Get("立方")).X,
                ImGui.CalcTextSize(UiText.Get("球")).X) + ImGui.GetStyle().FramePadding.X * 3;
            ImGui.SetNextItemWidth(Math.Min(width, shapeWidth));
            DrawBrushShape();
            if (width > shapeWidth + ImGui.GetFontSize() * 8) ImGui.SameLine();
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderInt("##radius", ref _brushRadius, 1, 8, UiText.Get("半径 %d"));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("半径 1 只绘制一格。"));
        }
        if (_activeTool != EditorTool.Erase)
        {
            if (_activeTool == EditorTool.Recolor)
                ImGui.Checkbox(UiText.Get("只换颜色，保留材质和发光"), ref _onlyPaintColor);
            var colorOnly = _activeTool == EditorTool.Recolor && _onlyPaintColor;
            var current = CurrentBrushValue(false);
            var color = BrushVector(current.Color);
            ImGui.SeparatorText(UiText.Get("画笔颜色"));
            ImGui.SetNextItemWidth(ImGui.GetFontSize() * 8);
            if (DrawColorField("##current", ref color))
            {
                static byte Channel(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255), 0, 255);
                _sampledBrushColor = new Rgba32(Channel(color.X), Channel(color.Y), Channel(color.Z), Channel(color.W));
            }
            var all = UiText.Get("全部颜色");
            ContinueMaterialControl(MaterialButtonWidth(all));
            if (ImGui.Button(all)) ImGui.OpenPopup("##all");
            ContinueMaterialControl(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(UiText.Get("自发光")).X);
            if (!colorOnly)
                ImGui.Checkbox(UiText.Get("自发光"), ref _brushEmissive);
            var library = UiText.Get("笔刷库");
            ContinueMaterialControl(MaterialButtonWidth(library));
            if (ImGui.Button(library)) ImGui.OpenPopup("##brushLibrary");
            if (ImGui.IsPopupOpen("##brushLibrary"))
            {
                var display = ImGui.GetIO().DisplaySize;
                ImGui.SetNextWindowSize(new Vector2(Math.Min(display.X * .9F, ImGui.GetFontSize() * 23), 0));
                ImGui.SetNextWindowSizeConstraints(Vector2.Zero, display * .85F);
                if (ImGui.BeginPopup("##brushLibrary"))
                {
                    DrawBrushLibrary();
                    ImGui.EndPopup();
                }
            }
            if (ImGui.IsPopupOpen("##all"))
            {
                ImGui.SetNextWindowSize(new Vector2(Math.Min(ImGui.GetIO().DisplaySize.X * .9F, ImGui.GetFrameHeight() * 17), 0));
                if (ImGui.BeginPopup("##all"))
                {
                    DrawPaletteSelector(closeOnPick: true);
                    ImGui.EndPopup();
                }
            }
            DrawQuickColors();
            if (!colorOnly)
            {
                BeginInspectorField(UiText.Get("材质"), null);
                DrawBrushMaterialSelectorCore(compact: true);
            }
            DrawRecentBrushes();
        }
        ImGui.PopID();
    }

    private void DrawQuickColors()
    {
        var width = ImGui.GetContentRegionAvail().X;
        var gap = Math.Max(1F, ImGui.GetStyle().ItemSpacing.X * .25F);
        var cols = Math.Clamp((int)((width + gap) / (ImGui.GetFontSize() + gap)), 1, 16);
        var size = MathF.Max(1, MathF.Floor((width + gap) / cols - gap));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(gap));
        for (int row = 0; row < 3; row++)
        for (int x = 0; x < cols; x++)
        {
            if (x > 0) ImGui.SameLine();
            int index = VoxelPalette.TransparentCount + x * 16 / cols * 15 + (row switch { 0 => 13, 1 => 11, _ => 3 });
            var c = _palette[index];
            ImGui.PushID(index);
            if (ImGui.ColorButton("##quick", BrushVector(c), ImGuiColorEditFlags.NoTooltip, new Vector2(size)))
                PickPaletteColor(index);
            if (!_sampledBrushColor.HasValue && index == _paletteIndex)
            {
                var draw = ImGui.GetWindowDrawList();
                draw.AddCircleFilled(ImGui.GetItemRectMin() + new Vector2(size / 2), size * .23F, 0xff222222);
                draw.AddCircleFilled(ImGui.GetItemRectMin() + new Vector2(size / 2), size * .16F, 0xffffffff);
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"RGBA {c.R}, {c.G}, {c.B}, {c.A}");
            ImGui.PopID();
        }
        ImGui.PopStyleVar();
    }
}

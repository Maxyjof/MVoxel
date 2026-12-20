using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private BrushLibrary? _projectBrushes, _sharedBrushes;
    private bool _sharedBrushScope;
    private int _brushListIndex;
    private string _brushName = "", _listName = "";
    private SavedBrush? _importBrush;
    private bool _onlyPaintColor;

    private void DrawBrushLibrary()
    {
        SyncBrushProject();
        if (_project is not null)
        {
            if (ImGui.RadioButton(UiText.Get("当前项目"), !_sharedBrushScope) && _sharedBrushScope)
            {
                _sharedBrushScope = false;
                _brushListIndex = 0;
            }
            ContinueMaterialControl(MaterialButtonWidth(UiText.Get("跨项目")) + ImGui.GetFrameHeight());
            if (ImGui.RadioButton(UiText.Get("跨项目"), _sharedBrushScope) && !_sharedBrushScope)
            {
                _sharedBrushScope = true;
                _brushListIndex = 0;
            }
        }
        ref var library = ref (_sharedBrushScope || _project is null ? ref _sharedBrushes : ref _projectBrushes);
        if (library is null)
        {
            library = new BrushLibrary(_sharedBrushScope || _project is null
                ? AppPaths.ConfigPath("brushes.json") : Path.Combine(_project.RootPath, "ProjectSettings", "brushes.json"));
            library.Load();
        }
        if (library.Error is { } error)
        {
            ImGui.TextWrapped(error);
            if (ImGui.Button(UiText.Get("重新加载"))) library.Load();
            return;
        }
        var lists = library.Lists;
        _brushListIndex = Math.Clamp(_brushListIndex, 0, lists.Count - 1);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##list", lists[_brushListIndex].Name))
        {
            for (int i = 0; i < lists.Count; i++)
                if (ImGui.Selectable(lists[i].Name, i == _brushListIndex)) _brushListIndex = i;
            ImGui.EndCombo();
        }
        var list = lists[_brushListIndex];
        if (ImGui.Button(UiText.Get("保存当前笔刷")))
        {
            _brushName = "";
            ImGui.OpenPopup("##saveBrush");
        }
        ContinueMaterialControl(MaterialButtonWidth(UiText.Get("管理列表")));
        if (ImGui.Button(UiText.Get("管理列表")))
        {
            _listName = list.Name;
            ImGui.OpenPopup("##manageLists");
        }
        if (ImGui.BeginPopup("##manageLists"))
        {
            ImGui.InputText(UiText.Get("列表名称"), ref _listName, 128);
            var name = _listName.Trim();
            ImGui.BeginDisabled(name.Length == 0 || name.Contains("##") || lists.Any(x => x.Name == name));
            if (ImGui.Button(UiText.Get("新建列表")))
            {
                lists.Add(new BrushList(name, []));
                _brushListIndex = lists.Count - 1;
                library.Save();
                ImGui.CloseCurrentPopup();
            }
            ImGui.SameLine();
            if (ImGui.Button(UiText.Get("重命名")))
            {
                lists[_brushListIndex] = list with { Name = name };
                library.Save();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            if (lists.Count > 1 && list.Brushes.Count == 0 && ImGui.Button(UiText.Get("删除空列表")))
            {
                lists.Remove(list);
                _brushListIndex = 0;
                library.Save();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        if (ImGui.BeginPopup("##saveBrush"))
        {
            ImGui.TextUnformatted(list.Name);
            ImGui.InputText(UiText.Get("笔刷名称"), ref _brushName, 128);
            var name = _brushName.Trim();
            var index = list.Brushes.FindIndex(b => b.Name == name);
            ImGui.BeginDisabled(name.Length == 0 || name.Contains("##"));
            if (ImGui.Button(UiText.Get(index < 0 ? "保存" : "覆盖同名笔刷")))
            {
                var color = CurrentBrushValue(false).Color;
                var material = FindCurrentBrushMaterial();
                var brush = new SavedBrush(name, color, _brushEmissive, _brushShape, _brushRadius,
                    material is null ? null : BrushLibrary.Snapshot(material));
                if (index < 0) list.Brushes.Add(brush);
                else list.Brushes[index] = brush;
                library.Save();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndDisabled();
            ImGui.EndPopup();
        }
        ImGui.Separator();
        if (list.Brushes.Count == 0)
            ImGui.TextWrapped(UiText.Get("保存颜色、材质、发光和笔刷形状，下次一键使用。"));
        for (int i = 0; i < list.Brushes.Count; i++)
        {
            var b = list.Brushes[i];
            ImGui.PushID(i);
            var color = ImGui.ColorButton("##color", BrushVector(b.Color), ImGuiColorEditFlags.AlphaPreviewHalf);
            ImGui.SameLine();
            var remove = UiText.Get("移除");
            float width = Math.Max(ImGui.GetFontSize(), ImGui.GetContentRegionAvail().X -
                MaterialButtonWidth(remove) - ImGui.GetStyle().ItemSpacing.X);
            bool apply = ImGui.Button(b.Name, new Vector2(width, 0)) || color;
            if (ImGui.IsItemHovered() && MaterialButtonWidth(b.Name) > width) ImGui.SetTooltip(b.Name);
            ImGui.SameLine();
            if (ImGui.Button(remove)) ImGui.OpenPopup("##remove");
            bool deleted = false;
            if (ImGui.BeginPopup("##remove"))
            {
                ImGui.TextUnformatted(b.Name);
                if (ImGui.Button(UiText.Get("确认移除")))
                {
                    list.Brushes.RemoveAt(i);
                    library.Save();
                    deleted = true;
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndPopup();
            }
            ImGui.PopID();
            if (deleted) break;
            var shape = UiText.Get(b.Shape == VoxelBrushShape.Cube ? "立方" : "球");
            ImGui.TextWrapped($"{b.Material?.Name ?? UiText.Get("默认材质")} · {shape} × {b.Radius * 2 - 1}" +
                (b.Emissive ? " · " + UiText.Get("自发光") : ""));
            ImGui.Separator();
            if (!apply) continue;
            if (b.Material is null || (_activeTool == EditorTool.Recolor && _onlyPaintColor))
                ApplySavedBrush(b, null);
            else if (FindBrushModelComponent() is null) SetStatus(UiText.Get("先选中模型组件"));
            else if (BrushLibrary.Match(b.Material, _brushMaterials) is { } match) ApplySavedBrush(b, match);
            else
            {
                _importBrush = b;
                ImGui.OpenPopup("##importBrush");
            }
        }
        if (_importBrush is { Material: { } source } pending && ImGui.BeginPopup("##importBrush"))
        {
            ImGui.TextUnformatted(source.Name);
            ImGui.TextUnformatted(UiText.Get("项目中没有匹配的材质。"));
            if (ImGui.Button(UiText.Get("导入材质副本并使用")) && _project is not null)
            {
                try
                {
                    var asset = BrushLibrary.Match(source, _brushMaterials);
                    if (asset is null)
                    {
                        asset = BrushLibrary.Snapshot(source);
                        asset.Save(Path.Combine(_project.AssetsPath, "Materials", $"Brush-{Guid.NewGuid():N}.material"));
                        ReloadMaterialTable();
                        RefreshProjectAssets();
                    }
                    ApplySavedBrush(pending, asset);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    SetStatus(ex.Message);
                }
                ImGui.CloseCurrentPopup();
            }
            if (ImGui.Button(UiText.Get("仅使用颜色"))) { _sampledBrushColor = pending.Color; ImGui.CloseCurrentPopup(); }
            ImGui.EndPopup();
        }
    }

    private void ApplySavedBrush(SavedBrush brush, MaterialAsset? material)
    {
        if (_activeTool != EditorTool.Recolor || !_onlyPaintColor)
        {
            if (!SelectBrushAsset(material is null ? "" : RelativeMaterialAssetPath(material)))
            {
                SetStatus(UiText.Get("无法使用该材质，请检查资产或模型槽位。"));
                return;
            }
            _brushEmissive = brush.Emissive;
        }
        _sampledBrushColor = brush.Color;
        _brushRadius = brush.Radius;
        _brushShape = brush.Shape;
        SetStatus(UiText.Format($"已选择笔刷「{brush.Name}」"));
    }
}

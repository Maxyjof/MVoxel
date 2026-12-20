using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private readonly Dictionary<int, int> _slotCounts = new();
    private WeakReference<VoxelWorld>? _countedWorld;
    private int _countedVersion;
    private long _countedStructure;
    private readonly Dictionary<Rgba32, int> _slotColors = new();
    private int _batchSlot, _destinationSlot;
    private bool _replaceSlotColor, _filterSlotColor;
    private Vector3 _newSlotColor;
    private Rgba32 _sourceSlotColor;
    private StableId _batchModel;

    // 只在模型发生变化时重算，不在检查器每帧分组并复制所有体素。
    private Dictionary<int, int> MaterialUsage(VoxelWorld? world)
    {
        if (world != null && _countedWorld != null && _countedWorld.TryGetTarget(out var cached) &&
            ReferenceEquals(cached, world) && _countedVersion == world.ContentVersion &&
            _countedStructure == world.StructureStamp) return _slotCounts;
        _slotCounts.Clear();
        _slotColors.Clear();
        if (world == null) { _countedWorld = null; return _slotCounts; }
        _countedWorld = new(world);
        _countedVersion = world.ContentVersion;
        _countedStructure = world.StructureStamp;
        foreach (var (_, value) in world.EnumerateOccupied())
            _slotCounts[value.MaterialSlot] = _slotCounts.GetValueOrDefault(value.MaterialSlot) + 1;
        return _slotCounts;
    }

    private static Rgba32 OpaqueRgb(Rgba32 c) => c with { A = 255 };

    private void DrawBatchButton(SceneObject model, VoxelWorld? world, int slot, ref bool requested)
    {
        if (world == null || !_slotCounts.ContainsKey(slot)) return;
        var label = UiText.Get("批量修改");
        ContinueMaterialControl(MaterialButtonWidth(label));
        bool disabled = model.Locked || EnabledModel(model) is null;
        ImGui.BeginDisabled(disabled);
        var clicked = ImGui.SmallButton(label);
        ImGui.EndDisabled();
        if (disabled && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.Get("请启用并解锁当前模型。"));
        if (!clicked) return;
        _slotColors.Clear();
        foreach (var (_, value) in world.EnumerateOccupied())
        {
            if (value.MaterialSlot != slot) continue;
            var rgb = OpaqueRgb(value.Color);
            _slotColors[rgb] = _slotColors.GetValueOrDefault(rgb) + 1;
        }
        if (_slotColors.Count == 0) return;
        _batchSlot = _destinationSlot = slot;
        _batchModel = model.Id;
        _sourceSlotColor = _slotColors.MaxBy(pair => pair.Value).Key;
        _newSlotColor = new Vector3(_sourceSlotColor.R, _sourceSlotColor.G, _sourceSlotColor.B) / 255F;
        _replaceSlotColor = _slotColors.Count == 1;
        _filterSlotColor = false;
        requested = true;
    }

    private void DrawSlotBatch(SceneObject model, VoxelWorld? world, Dictionary<int, MaterialSlotBinding> bindings, bool requested)
    {
        var title = UiText.Get("批量修改材质与颜色");
        if (requested) ImGui.OpenPopup(title);
        if (!CenteredModal.Begin(title, ImGuiWindowFlags.AlwaysAutoResize)) return;
        if (_batchModel != model.Id || world == null || _slotColors.Count == 0)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        string SlotLabel(int slot)
        {
            if (slot == 0) return UiText.Get("槽0 · 默认材质");
            var name = FindMaterialAsset(bindings.GetValueOrDefault(slot).MaterialAsset)?.Name ?? UiText.Get("未绑定");
            return UiText.Format($"槽{slot} · {name}");
        }
        float width = Math.Min(ImGui.GetFontSize() * 25, ImGui.GetIO().DisplaySize.X * .8F);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextWrapped($"{model.Name} · {SlotLabel(_batchSlot)}");
        if (_slotColors.Count > 1)
        {
            ImGui.Checkbox(UiText.Get("仅修改指定原色"), ref _filterSlotColor);
            if (_filterSlotColor)
            {
                static string Hex(Rgba32 c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                ImGui.SetNextItemWidth(width);
                if (ImGui.BeginCombo("##source", Hex(_sourceSlotColor)))
                {
                    foreach (var (color, amount) in _slotColors)
                    {
                        ImGui.ColorButton($"##{Hex(color)}", BrushVector(color), ImGuiColorEditFlags.NoTooltip);
                        ImGui.SameLine();
                        if (ImGui.Selectable($"{Hex(color)} · {amount:N0}", color == _sourceSlotColor))
                            _sourceSlotColor = color;
                    }
                    ImGui.EndCombo();
                }
            }
        }
        int count = _filterSlotColor ? _slotColors[_sourceSlotColor] : _slotCounts[_batchSlot];
        ImGui.TextDisabled(UiText.Format($"匹配 {count:N0} 格 · 保留透明度和发光"));
        ImGui.Separator();
        ImGui.TextUnformatted(UiText.Get("目标材质槽"));
        ImGui.SetNextItemWidth(width);
        if (ImGui.BeginCombo("##destination", _destinationSlot == _batchSlot ? UiText.Get("保持原材质") : SlotLabel(_destinationSlot)))
        {
            if (ImGui.Selectable(UiText.Get("保持原材质"), _destinationSlot == _batchSlot)) _destinationSlot = _batchSlot;
            foreach (var slot in bindings.Keys.Prepend(0).Order())
            {
                if (slot == _batchSlot || slot != 0 && FindMaterialAsset(bindings[slot].MaterialAsset) == null) continue;
                if (ImGui.Selectable(SlotLabel(slot), _destinationSlot == slot)) _destinationSlot = slot;
            }
            ImGui.EndCombo();
        }
        ImGui.Checkbox(UiText.Get("统一基础色"), ref _replaceSlotColor);
        if (_replaceSlotColor)
        {
            ImGui.SetNextItemWidth(width);
            DrawColorField("##rgb", ref _newSlotColor);
            if (ImGui.SmallButton(UiText.Get("取笔刷色")))
            {
                var c = CurrentBrushValue(false).Color;
                _newSlotColor = new Vector3(c.R, c.G, c.B) / 255F;
            }
            if (!_filterSlotColor && _slotColors.Count > 1)
                ImGui.TextWrapped(UiText.Format($"将把 {_slotColors.Count:N0} 种原色合并为一种颜色。"));
        }
        var rgb = new Rgba32(ToByte(_newSlotColor.X), ToByte(_newSlotColor.Y), ToByte(_newSlotColor.Z));
        bool sameColor = !_replaceSlotColor || (_filterSlotColor ? _sourceSlotColor == rgb :
            _slotColors.Count == 1 && _slotColors.ContainsKey(rgb));
        ImGui.Separator();
        ImGui.BeginDisabled(sameColor && _destinationSlot == _batchSlot);
        if (ImGui.Button(UiText.Get("应用修改")))
        {
            var edits = SlotEdits(world, _batchSlot, (ushort)_destinationSlot,
                _filterSlotColor ? _sourceSlotColor : null, _replaceSlotColor ? rgb : null);
            if (ApplyModelChanges(model, title, edits) > 0) ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("取消"))) ImGui.CloseCurrentPopup();
        ImGui.PopTextWrapPos();
        ImGui.EndPopup();
    }

    private static IEnumerable<(VoxelCoord64, VoxelValue)> SlotEdits(VoxelWorld world, int slot,
        ushort destination, Rgba32? source, Rgba32? replacement)
    {
        foreach (var (coordinate, value) in world.EnumerateOccupied())
        {
            if (value.MaterialSlot != slot || source.HasValue && OpaqueRgb(value.Color) != source.Value) continue;
            var color = replacement is { } rgb ? rgb with { A = value.Color.A } : value.Color;
            var after = value with { MaterialSlot = destination, Color = color };
            // 槽零、全透明且无标记代表空气，禁止换槽意外删格。
            if (after != value && !after.IsEmpty) yield return (coordinate, after);
        }
    }
}

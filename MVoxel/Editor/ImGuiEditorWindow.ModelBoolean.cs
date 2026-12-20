using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private enum ModelOperation { Union, Difference, Intersection }
    private ModelOperation _operation = ModelOperation.Difference;
    private StableId? _operandId, _booleanOwner;
    private bool _hideOperand = true;

    private static string OperationLabel(ModelOperation op) => op switch
    {
        ModelOperation.Union => UiText.Get("并集 · 合并两个模型"),
        ModelOperation.Difference => UiText.Get("差集 · 从当前模型扣除"),
        _ => UiText.Get("交集 · 仅保留重叠部分")
    };

    private static ComponentRecord? EnabledModel(SceneObject obj) =>
        obj.Components.FirstOrDefault(c => c.Enabled && SceneComponentTypes.IsVoxelModel(c));

    private void DrawModelBoolean(SceneObject target)
    {
        if (_sceneDocument is null || !ImGui.CollapsingHeader(UiText.Get("布尔运算"))) return;
        if (_booleanOwner != target.Id)
        {
            _booleanOwner = target.Id;
            _operandId = null;
        }
        var other = _sceneDocument.Objects.FirstOrDefault(o => o.Id == _operandId && o != target && EnabledModel(o) != null);
        BeginInspectorField(UiText.Get("运算对象"), UiText.Get("按场景中的实际格坐标计算，结果写入当前模型。"));
        if (ImGui.BeginCombo("##BooleanOperand", other?.Name ?? UiText.Get("选择另一个模型")))
        {
            foreach (var o in _sceneDocument.Objects)
            {
                if (o == target || EnabledModel(o) is null) continue;
                if (ImGui.Selectable($"{o.Name}##{o.Id}", other == o))
                {
                    other = o;
                    _operandId = o.Id;
                }
            }
            ImGui.EndCombo();
        }
        BeginInspectorField(UiText.Get("运算方式"));
        if (ImGui.BeginCombo("##BooleanOperation", OperationLabel(_operation)))
        {
            foreach (var op in Enum.GetValues<ModelOperation>())
                if (ImGui.Selectable(OperationLabel(op), _operation == op)) _operation = op;
            ImGui.EndCombo();
        }
        ImGui.Checkbox(UiText.Get("应用后隐藏运算对象"), ref _hideOperand);
        if (other is not null && _operation == ModelOperation.Intersection)
            ImGui.TextWrapped(UiText.Get("无重叠时交集会清空当前模型。"));
        ImGui.BeginDisabled(other is null || target.Locked || EnabledModel(target) is null);
        if (ImGui.Button(UiText.Get("应用布尔运算"), new Vector2(-1,0)) && other is not null)
            ApplyBoolean(target, other, _operation, _hideOperand);
        ImGui.EndDisabled();
    }

    private int ApplyBoolean(SceneObject target, SceneObject other, ModelOperation op, bool hide)
    {
        if (_sceneDocument is null || target == other || target.Locked ||
            EnabledModel(target) is not { } ac || EnabledModel(other) is not { } bc ||
            !_objectVoxels.TryGetWorld(target.Id, out var a) || !_objectVoxels.TryGetWorld(other.Id, out var b))
        {
            SetStatus(UiText.Get("请选择两个启用的模型，当前模型必须解锁。"));
            return 0;
        }
        // 隐藏父对象会连同当前模型一起隐藏。
        var scene = _sceneDocument;
        var parent = target.ParentId;
        for (int i = 0; parent is not null && i < scene.Objects.Count; i++)
        {
            if (parent == other.Id) hide = false;
            parent = scene.Objects.FirstOrDefault(o => o.Id == parent)?.ParentId;
        }
        hide &= !other.Locked && other.Visible;
        var changes = new List<(VoxelCoord64, VoxelValue)>();
        MaterialSlotBinding[]? merged = null;
        if (op == ModelOperation.Union)
        {
            // 对象各有本地材质表。冲突时给新增格分配空闲槽，避免改变原模型着色。
            var bindings = (SceneComponentTypes.ReadVoxelModel(ac).MaterialSlots ?? []).ToDictionary(x => x.Slot);
            var sources = (SceneComponentTypes.ReadVoxelModel(bc).MaterialSlots ?? []).ToDictionary(x => x.Slot);
            var used = new HashSet<int>(bindings.Keys);
            foreach (var (_, value) in a.EnumerateOccupied()) used.Add(value.MaterialSlot);
            var map = new Dictionary<ushort,ushort> { [0] = 0 };
            int free = 1;
            foreach (var (p, value) in b.EnumerateOccupied())
            {
                if (a.TryGet(p, out _)) continue;
                var slot = value.MaterialSlot;
                if (!map.TryGetValue(slot, out var dest))
                {
                    dest = slot;
                    bool bound = sources.TryGetValue(slot, out var source);
                    if (used.Contains(slot) && (bound != bindings.ContainsKey(slot) ||
                        bound && bindings[slot].MaterialAsset != source.MaterialAsset))
                    {
                        while (free <= ushort.MaxValue && used.Contains(free)) free++;
                        if (free > ushort.MaxValue)
                        {
                            SetStatus(UiText.Get("没有可用的材质槽，未执行并集。"));
                            return 0;
                        }
                        dest = (ushort)free;
                    }
                    if (bound) bindings[dest] = source with { Slot = dest };
                    used.Add(dest);
                    map[slot] = dest;
                }
                changes.Add((p, value with { MaterialSlot = dest }));
            }
            merged = bindings.Values.OrderBy(x => x.Slot).ToArray();
        }
        else
        {
            foreach (var (p, _) in a.EnumerateOccupied())
                if (b.TryGet(p, out _) == (op == ModelOperation.Difference)) changes.Add((p, default));
        }
        var targetId = target.Id;
        var sourceId = other.Id;
        return ApplyModelChanges(target, OperationLabel(op), changes, forward =>
        {
            if (_sceneDocument is null) return;
            if (hide && _sceneDocument.Objects.FirstOrDefault(o => o.Id == sourceId) is { } operand)
                operand.Visible = !forward;
            if (merged is null) return;
            if (forward)
            {
                var model = EnabledModel(_sceneDocument.Objects.First(o => o.Id == targetId))!;
                SceneComponentTypes.WriteVoxelModel(model, SceneComponentTypes.ReadVoxelModel(model) with { MaterialSlots = merged });
            }
            RefreshRuntimeMaterialTable();
        });
    }

    private int ApplyModelChanges(SceneObject target, string title,
        IEnumerable<(VoxelCoord64, VoxelValue)> changes, Action<bool>? onApplied = null)
    {
        if (_sceneDocument is null || EnabledModel(target) is null || target.Locked ||
            !_objectVoxels.TryGetWorld(target.Id, out var world))
        {
            SetStatus(UiText.Get("请启用并解锁当前模型。"));
            return 0;
        }
        if (!changes.Any())
        {
            SetStatus(UiText.Get("此操作没有改变方块，撤销历史保持不变"));
            return 0;
        }
        BakeScaleForEditing(target);
        var command = new VoxelStrokeCommand(title, world, changes, ObjectEditCallback(target.Id, onApplied));
        if (command.ChangedCellCount == 0) return 0;
        _voxelHistory.Execute(command);
        MarkSceneDocumentDirty();
        _pipeline?.ResetAccumulation();
        RecordVoxelAnimationFrame(target, command.ChangedCellCount);
        SetStatus(UiText.Format($"{title} · {target.Name} · {command.ChangedCellCount:N0} 格（可撤销）"));
        return command.ChangedCellCount;
    }
}

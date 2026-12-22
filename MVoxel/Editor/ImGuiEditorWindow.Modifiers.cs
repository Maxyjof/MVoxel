using System.Text.Json;
using ImGuiNET;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private void DrawVoxelModifiers(SceneObject target)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("修改器"))) return;
        if (EnabledModel(target) is null || !_objectVoxels.TryGetWorld(target.Id, out var source))
        {
            ImGui.TextWrapped(UiText.Get("请先启用并载入体素模型。"));
            return;
        }
        var items = VoxelModifiers.Read(target);
        var error = VoxelModifiers.Error(target, source);
        if (error is not null)
        {
            ImGui.TextWrapped(error);
            if (items.Length == 0) return;
        }
        var result = _objectVoxels.GetEvaluatedWorld(target) ?? source;
        ImGui.TextWrapped(UiText.Format($"源模型 {source.OccupiedVoxelCount:N0} 格 · 结果 {result.OccupiedVoxelCount:N0} 格"));
        if (_voxelEditTargetId == target.Id && items.Length != 0)
            ImGui.TextWrapped(UiText.Get("绘制模式仅编辑源模型，退出后查看所有副本。"));
        if (target.Locked)
        {
            ImGui.TextDisabled(UiText.Get("对象已锁定"));
            return;
        }
        ImGui.PushID("ModifierStack");
        VoxelModifier[]? next = null;
        for (int i = 0; i < items.Length; i++)
        {
            ImGui.PushID(i);
            var item = items[i];
            var title = item.Kind == "array" ? UiText.Get("阵列") : UiText.Get("镜像");
            var enabled = item.Enabled;
            if (ImGui.Checkbox($"{i + 1}. {title}", ref enabled)) item = item with { Enabled = enabled };
            var axis = item.Axis switch { "Y" => 1, "Z" => 2, _ => 0 };
            if (InspectorCombo(UiText.Get("轴向"), ref axis, "X\0Y\0Z\0"))
                item = item with { Axis = "XYZ"[axis].ToString() };
            var count = item.Count;
            if (item.Kind == "array" && InspectorDragIntField(UiText.Get("份数"),
                    UiText.Get("包括原件，沿所选世界轴的正方向排列。"), ref count, 2, 64))
                item = item with { Count = count };
            var gap = item.Gap;
            if (InspectorDragIntField(UiText.Get("间隔（格）"),
                    UiText.Get("相邻包围盒之间留出的空格数。"), ref gap, 0, 4096))
                item = item with { Gap = gap };
            if (item != items[i])
            {
                items[i] = item;
                next = items;
            }
            var up = UiText.Get("上移");
            var down = UiText.Get("下移");
            var remove = UiText.Get("移除");
            var width = ImGui.CalcTextSize(up).X + ImGui.CalcTextSize(down).X + ImGui.CalcTextSize(remove).X
                + 6 * ImGui.GetStyle().FramePadding.X + 2 * ImGui.GetStyle().ItemSpacing.X;
            var inline = ImGui.GetContentRegionAvail().X >= width;
            if (i > 0)
            {
                if (ImGui.Button(up))
                {
                    (items[i - 1], items[i]) = (items[i], items[i - 1]);
                    next = items;
                }
                if (inline) ImGui.SameLine();
            }
            if (i + 1 < items.Length)
            {
                if (ImGui.Button(down))
                {
                    (items[i + 1], items[i]) = (items[i], items[i + 1]);
                    next = items;
                }
                if (inline) ImGui.SameLine();
            }
            if (ImGui.Button(remove)) next = [.. items[..i], .. items[(i + 1)..]];
            ImGui.Separator();
            ImGui.PopID();
        }
        if (items.Length < 8)
        {
            if (ImGui.Button(UiText.Get("添加阵列"), new(-1, 0)))
                next = [.. items, new VoxelModifier("array", "X")];
            if (ImGui.Button(UiText.Get("添加镜像"), new(-1, 0)))
                next = [.. items, new VoxelModifier("mirror", "X")];
        }
        ImGui.PopID();
        if (next is null) return;
        try { SetVoxelModifiers(target, source, next); }
        catch (InvalidDataException ex) { SetStatus(ex.Message); }
    }

    private bool SetVoxelModifiers(SceneObject target, VoxelWorld source, VoxelModifier[] items)
    {
        if (target.Locked || EnabledModel(target) is null)
            throw new InvalidOperationException(UiText.Get("请启用并解锁当前模型。"));
        var previous = VoxelModifiers.Read(target);
        if (previous.SequenceEqual(items))
        {
            if (VoxelModifiers.Error(target, source) is { } error) throw new InvalidDataException(error);
            return false;
        }
        // 只变更组件配方。场景事务在控件松开后统一记录，回放时会重新合成源世界。
        VoxelModifiers.Write(target, items, source);
        MarkSceneDocumentDirty();
        RebuildObjectVoxelWorld();
        return true;
    }

    private static EditorCommandEntry[] ModifierCommands() =>
    [
        new("model.modifiers.get", UiText.Get("模型"), UiText.Get("读取修改器"),
            UiText.Get("读取修改器顺序、源模型和结果的格数与包围盒。"), [.. TargetIdOrName]),
        new("model.modifiers.set", UiText.Get("模型"), UiText.Get("设置修改器"),
            UiText.Get("按顺序替换整个修改器列表，传空数组可清空。"),
            [.. TargetIdOrName, Param("items", "object[]", true,
                "[{kind:array|mirror, axis:X|Y|Z, count?:2..64 (mirror=2), gap?:0..4096, enabled?:true|false}]")])
    ];

    private object HandleModifierCommand(string commandId, JsonElement args) => RunOnUi(() =>
    {
        var write = commandId == "model.modifiers.set";
        RequireAutomationArguments(args, commandId, write ? ["commandId", "id", "name", "items"] : ["commandId", "id", "name"]);
        if (string.IsNullOrWhiteSpace(ReadString(args, "id")) && ReadString(args, "name") is { } name &&
            RequireScene().Objects.Count(o => o.Name == name) > 1)
            throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        var target = RequireObject(args);
        if (EnabledModel(target) is null || !_objectVoxels.TryGetWorld(target.Id, out var source))
            throw new InvalidOperationException(UiText.Get("请先启用并载入体素模型。"));
        var changed = false;
        if (write)
        {
            if (!args.TryGetProperty("items", out var list) || list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() > 8) throw new ArgumentException("items: array[0..8]");
            var next = list.EnumerateArray().Select(item =>
            {
                RequireAutomationArguments(item, "items", "kind", "axis", "count", "gap", "enabled");
                return new VoxelModifier(
                    ReadString(item, "kind") ?? throw new ArgumentException("kind: array | mirror"),
                    ReadString(item, "axis") ?? throw new ArgumentException("axis: X | Y | Z"),
                    item.TryGetProperty("count", out var count) ? count.GetInt32() : 2,
                    item.TryGetProperty("gap", out var gap) ? gap.GetInt32() : 0,
                    !item.TryGetProperty("enabled", out var enabled) || enabled.GetBoolean());
            }).ToArray();
            CommitClipCommand(() => changed = SetVoxelModifiers(target, source, next));
        }
        static object? Bounds(VoxelWorld world) => world.TryGetBounds(out var min, out var max)
            ? new { min = new[] { min.X, min.Y, min.Z }, max = new[] { max.X, max.Y, max.Z } } : null;
        var result = _objectVoxels.GetEvaluatedWorld(target) ?? source;
        var sourceBounds = Bounds(source);
        return new
        {
            id = target.Id.ToString(), name = target.Name, changed,
            items = VoxelModifiers.Read(target).Select(m =>
                new { kind = m.Kind, axis = m.Axis, count = m.Count, gap = m.Gap, enabled = m.Enabled }).ToArray(),
            sourceCount = source.OccupiedVoxelCount, resultCount = result.OccupiedVoxelCount,
            sourceBounds, resultBounds = ReferenceEquals(source, result) ? sourceBounds : Bounds(result),
            editingSource = _voxelEditTargetId == target.Id, error = VoxelModifiers.Error(target, source)
        };
    });
}

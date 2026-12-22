using System.Text.Json;
using System.Text.Json.Nodes;
using ImGuiNET;
using MVoxel.Core;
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
        if (_voxelStage is not null)
        {
            ImGui.TextWrapped(UiText.Get("请返回场景，在模型实例上编辑修改器。"));
            return;
        }
        var scene = RequireScene();
        var items = VoxelModifiers.Read(target);
        var error = _objectVoxels.ModifierError(target, scene);
        if (error is not null)
        {
            ImGui.TextWrapped(error);
            if (items.Length == 0) return;
        }
        var result = _objectVoxels.GetEvaluatedWorld(target, scene) ?? source;
        ImGui.TextWrapped(UiText.Format($"源模型 {source.OccupiedVoxelCount:N0} 格 · 结果 {result.OccupiedVoxelCount:N0} 格"));
        if (_voxelEditTargetId == target.Id && items.Length != 0)
            ImGui.TextWrapped(UiText.Get("绘制模式仅编辑源模型，退出后查看所有副本。"));
        if (target.Locked)
        {
            ImGui.TextDisabled(UiText.Get("对象已锁定"));
            return;
        }
        ImGui.PushID($"ModifierStack##{target.Id}");
        VoxelModifier[]? next = null;
        for (int i = 0; i < items.Length; i++)
        {
            ImGui.PushID(i);
            var item = items[i];
            var title = item.Kind switch
            {
                "array" => UiText.Get("阵列"),
                "mirror" => UiText.Get("镜像"),
                "hollow" => UiText.Get("空心"),
                "dilate" => UiText.Get("膨胀"),
                "erode" => UiText.Get("腐蚀"),
                "difference" => UiText.Get("差集"),
                _ => UiText.Get("交集")
            };
            var enabled = item.Enabled;
            if (ImGui.Checkbox($"{i + 1}. {title}", ref enabled)) item = item with { Enabled = enabled };
            if (item.IsMorphology)
            {
                var radius = item.Radius;
                var hint = item.Kind switch
                {
                    "hollow" => UiText.Get("从所有接触空格的表面向内保留的层数。"),
                    "dilate" => UiText.Get("沿六个面向外扩展的层数，新格继承相邻格的颜色和材质。"),
                    _ => UiText.Get("沿六个面向内剥去的层数。剥去一层时，两格厚的墙也会消失。")
                };
                if (InspectorDragIntField(UiText.Get("层数（格）"), hint, ref radius, 1, VoxelModifiers.MaxRadius))
                    item = item with { Radius = radius };
            }
            else if (item.IsBoolean)
            {
                var operand = FindSceneObject(item.OperandId, null);
                BeginInspectorField(UiText.Get("运算对象"), UiText.Get("按世界格读取工具模型，隐藏后仍参与运算。"));
                if (ImGui.BeginCombo("##Operand", operand?.Name ?? UiText.Get("选择另一个模型")))
                {
                    if (SelectModifierOperand(target, scene, operand) is { } selected)
                        item = item with { OperandId = selected.Id.ToString() };
                    ImGui.EndCombo();
                }
                var useStack = item.UseStack;
                if (ImGui.Checkbox(UiText.Get("跟随工具堆栈"), ref useStack))
                    item = item with { UseStack = useStack };
            }
            else
            {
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
            }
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
            if (ImGui.Button(UiText.Get("添加差集"), new(-1, 0))) ImGui.OpenPopup("difference");
            if (ImGui.Button(UiText.Get("添加交集"), new(-1, 0))) ImGui.OpenPopup("intersection");
            void AddBoolean(string kind)
            {
                if (!ImGui.BeginPopup(kind)) return;
                ImGui.TextDisabled(UiText.Get("选择另一个模型"));
                if (SelectModifierOperand(target, scene, null) is { } tool)
                    next = [.. items, new VoxelModifier(kind, "X", OperandId: tool.Id.ToString(), UseStack: true)];
                ImGui.EndPopup();
            }
            AddBoolean("difference");
            AddBoolean("intersection");
            if (ImGui.Button(UiText.Get("添加空心"), new(-1, 0)))
                next = [.. items, new VoxelModifier("hollow", "X", Radius: 1)];
            if (ImGui.Button(UiText.Get("添加膨胀"), new(-1, 0)))
                next = [.. items, new VoxelModifier("dilate", "X", Radius: 1)];
            if (ImGui.Button(UiText.Get("添加腐蚀"), new(-1, 0)))
                next = [.. items, new VoxelModifier("erode", "X", Radius: 1)];
        }
        var apply = false;
        if (items.Length > 0)
        {
            var reason = error ?? ModifierBakeBlock(target, items);
            ImGui.BeginDisabled(reason is not null);
            if (ImGui.Button(UiText.Get("应用整个堆栈"), new(-1, 0)))
            {
                if (result.OccupiedVoxelCount == 0) ImGui.OpenPopup("##EmptyResult");
                else apply = true;
            }
            ImGui.EndDisabled();
            if (reason is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(reason);
            if (ImGui.BeginPopup("##EmptyResult"))
            {
                ImGui.TextUnformatted(UiText.Get("结果为空，应用后将清空源模型。"));
                if (ImGui.Button(UiText.Get("确认清空"))) { apply = true; ImGui.CloseCurrentPopup(); }
                ImGui.SameLine();
                if (ImGui.Button(UiText.Get("取消"))) ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
        }
        ImGui.PopID();
        try
        {
            if (next is not null) SetVoxelModifiers(target, next);
            else if (apply) BakeVoxelModifiers(target, confirmEmpty: true);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException)
        { SetStatus(ex.Message); }
    }

    private SceneObject? SelectModifierOperand(SceneObject target, SceneDocument scene, SceneObject? current)
    {
        var found = false;
        SceneObject? selected = null;
        foreach (var obj in scene.Objects)
        {
            if (obj == target || EnabledModel(obj) is null || !_objectVoxels.TryGetWorld(obj.Id, out _)) continue;
            found = true;
            if (ImGui.Selectable($"{obj.Name} · {obj.Id.ToString()[..8]}##{obj.Id}", obj == current)) selected = obj;
        }
        if (!found) ImGui.TextDisabled(UiText.Get("场景中还需要另一个启用的体素模型。"));
        return selected;
    }

    private bool SetVoxelModifiers(SceneObject target, VoxelModifier[] items)
    {
        if (_voxelStage is not null) throw new InvalidOperationException(UiText.Get("请返回场景，在模型实例上编辑修改器。"));
        if (target.Locked || EnabledModel(target) is null)
            throw new InvalidOperationException(UiText.Get("请启用并解锁当前模型。"));
        var previous = VoxelModifiers.Read(target);
        if (previous.SequenceEqual(items))
        {
            if (_objectVoxels.ModifierError(target, RequireScene()) is { } error) throw new InvalidDataException(error);
            return false;
        }
        // 只变更组件配方。场景事务在控件松开后统一记录，回放时会重新合成源世界。
        _objectVoxels.WriteModifiers(target, items, RequireScene());
        MarkSceneDocumentDirty();
        RebuildObjectVoxelWorld();
        return true;
    }

    private string? ModifierBakeBlock(SceneObject target, VoxelModifier[] items)
    {
        if (_voxelStage is not null) return UiText.Get("请返回场景，在模型实例上编辑修改器。");
        if (target.Locked || EnabledModel(target) is null) return UiText.Get("请启用并解锁当前模型。");
        if (_worldLoadFailed || _projectOperation.IsRunning) return UiText.Get("请先完成项目和体素数据加载");
        if (items.Length == 0) return UiText.Get("当前模型没有修改器。");
        if (items.Any(item => !item.Enabled)) return UiText.Get("请先启用或移除已关闭的修改器。");
        return null;
    }

    private VoxelWorld BakeVoxelModifiers(SceneObject target, bool confirmEmpty)
    {
        EnsureCellCommitReady();
        var scene = RequireScene();
        if ((_objectVoxels.ModifierError(target, scene) ?? ModifierBakeBlock(target, VoxelModifiers.Read(target))) is { } reason)
            throw new InvalidOperationException(reason);
        var model = EnabledModel(target)!;
        var result = _objectVoxels.GetEvaluatedWorld(target, scene)
            ?? throw new InvalidOperationException(UiText.Get("当前对象的体素数据尚未加载"));
        if (result.OccupiedVoxelCount == 0 && !confirmEmpty)
            throw new InvalidOperationException(UiText.Get("结果为空，应用前请传入 confirmEmpty=true。"));

        var data = SceneComponentTypes.ReadVoxelModel(model);
        if (data.Model.Length > 0)
        {
            // 外部资产自带的默认材质没有独立的项目文件。不能在断开引用时静默丢失绑定。
            _runtimeMaterialRefreshAt = 0;
            RefreshRuntimeMaterialTable();
            if (_runtimeMaterialSlotsByObject.TryGetValue(target.Id, out var slots))
            {
                var explicitSlots = (data.MaterialSlots ?? []).Select(binding => binding.Slot).ToHashSet();
                var implicitSlots = slots.Keys.Where(slot => !explicitSlots.Contains(slot)).ToHashSet();
                if (implicitSlots.Count > 0 && result.EnumerateOccupied().Any(cell => implicitSlots.Contains(cell.Value.MaterialSlot)))
                    throw new InvalidOperationException(UiText.Get("请为资产内置材质槽绑定项目材质后再应用，避免断开引用时丢失材质。"));
            }
        }

        // 先在独立世界和组件中准备完整结果。历史事务同时保留切换前后的世界引用与场景 JSON，
        // 所以之前的笔划仍持有原世界，撤销应用后可继续撤销笔划。源资产和工具对象均不写回。
        var baked = result.Clone();
        var prepared = new ComponentRecord { TypeId = model.TypeId, Data = model.Data };
        VoxelModifiers.Write(new SceneObject { Components = [prepared] }, []);
        EmbeddedVoxelData.Remove(prepared);
        SceneComponentTypes.WriteVoxelModel(prepared, data with
        {
            Model = string.Empty, SourceSegment = string.Empty, SourceOrigin = null,
            VoxelCount = baked.OccupiedVoxelCount, ScaleX = 1F, ScaleY = 1F, ScaleZ = 1F,
            RotationX = 0F, RotationY = 0F, RotationZ = 0F, MirrorX = false, MirrorY = false, MirrorZ = false
        });
        var fields = JsonNode.Parse(prepared.Data.GetRawText())!.AsObject();
        fields[ScaleGenerationKey] = Guid.NewGuid().ToString("D");
        prepared.Data = JsonSerializer.SerializeToElement(fields);
        EmbeddedVoxelData.Write(prepared, baked);
        var previous = model.Data;
        var source = _objectVoxels.GetOrCreate(target.Id);
        try
        {
            model.Data = prepared.Data;
            _objectVoxels.AssignWorld(target.Id, baked);
            RebuildObjectVoxelWorld();
        }
        catch
        {
            model.Data = previous;
            _objectVoxels.AssignWorld(target.Id, source);
            RebuildObjectVoxelWorld();
            throw;
        }
        InvalidateScaleBase(target.Id);
        _objectLodChains.Remove(target.Id);
        _runtimeMaterialRefreshAt = 0;
        ResetAfterVoxelTransform();
        MarkSceneDocumentDirty();
        SetStatus(UiText.Get("修改器已应用到内嵌模型，可撤销。"));
        return baked;
    }

    private static EditorCommandEntry[] ModifierCommands() =>
    [
        new("model.modifiers.get", UiText.Get("模型"), UiText.Get("读取修改器"),
            UiText.Get("读取修改器顺序、源模型和结果的格数与包围盒。"), [.. TargetIdOrName]),
        new("model.modifiers.set", UiText.Get("模型"), UiText.Get("设置修改器"),
            UiText.Get("按顺序替换整个修改器列表，传空数组可清空。"),
            [.. TargetIdOrName, Param("items", "object[]", true,
                "[{kind:array|mirror, axis:X|Y|Z, count?:2..64 (mirror=2), gap?:0..4096, enabled?:boolean} | {kind:difference|intersection, operandId or operandName, useStack?:boolean (default true), enabled?:boolean} | {kind:hollow|dilate|erode, radius?:1..16, enabled?:boolean}]")]),
        new("model.modifiers.apply", UiText.Get("模型"), UiText.Get("应用整个堆栈"),
            UiText.Get("将结果写入当前实例的内嵌模型并清空修改器，保留外部资产。"),
            [.. TargetIdOrName, Param("confirmEmpty", "boolean", false, UiText.Get("是否允许应用空结果并清空源模型。"))])
    ];

    private VoxelModifier ParseVoxelModifier(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException(UiText.Get("参数必须是对象"));
        var kind = CellString(item, "kind");
        var enabled = CellBoolean(item, "enabled", true);
        if (kind is "hollow" or "dilate" or "erode")
        {
            RequireAutomationArguments(item, "items", "kind", "enabled", "radius");
            var radius = item.TryGetProperty("radius", out var raw)
                ? CellInteger(raw, "radius", 1, VoxelModifiers.MaxRadius) : 1;
            return new VoxelModifier(kind, "X", Enabled: enabled, Radius: radius);
        }
        if (kind is "difference" or "intersection")
        {
            RequireAutomationArguments(item, "items", "kind", "enabled", "operandId", "operandName", "useStack");
            if (item.TryGetProperty("operandId", out _) == item.TryGetProperty("operandName", out _))
                throw new ArgumentException("operandId | operandName");
            string operand;
            if (item.TryGetProperty("operandId", out _))
            {
                if (!StableId.TryParse(CellString(item, "operandId"), out var id))
                    throw new ArgumentException("operandId");
                operand = id.ToString();
            }
            else
            {
                var name = CellString(item, "operandName");
                var candidates = RequireScene().Objects.Where(o => o.Name == name).Take(2).ToArray();
                if (candidates.Length == 0) throw new ArgumentException(UiText.Format($"找不到对象：{name}"));
                if (candidates.Length > 1) throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
                operand = candidates[0].Id.ToString();
            }
            return new VoxelModifier(kind, "X", Enabled: enabled, OperandId: operand,
                UseStack: CellBoolean(item, "useStack", true));
        }
        RequireAutomationArguments(item, "items", "kind", "axis", "count", "gap", "enabled");
        return new VoxelModifier(kind, CellString(item, "axis"),
            item.TryGetProperty("count", out var count) ? CellInteger(count, "count", 2, 64) : 2,
            item.TryGetProperty("gap", out var gap) ? CellInteger(gap, "gap", 0, 4096) : 0, enabled);
    }

    private static object DescribeModifier(VoxelModifier m) => m switch
    {
        { IsMorphology: true } => new { kind = m.Kind, radius = m.Radius, enabled = m.Enabled },
        { IsBoolean: true } => new { kind = m.Kind, operandId = m.OperandId, enabled = m.Enabled, useStack = m.UseStack },
        _ => new { kind = m.Kind, axis = m.Axis, count = m.Count, gap = m.Gap, enabled = m.Enabled }
    };

    private object HandleModifierCommand(string commandId, JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, commandId, commandId switch
        {
            "model.modifiers.set" => ["commandId", "id", "name", "items"],
            "model.modifiers.apply" => ["commandId", "id", "name", "confirmEmpty"],
            _ => ["commandId", "id", "name"]
        });
        if (string.IsNullOrWhiteSpace(ReadString(args, "id")) && ReadString(args, "name") is { } name &&
            RequireScene().Objects.Count(o => o.Name == name) > 1)
            throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        var target = RequireObject(args);
        if (EnabledModel(target) is null || !_objectVoxels.TryGetWorld(target.Id, out var source))
            throw new InvalidOperationException(UiText.Get("请先启用并载入体素模型。"));
        var changed = false;
        if (commandId == "model.modifiers.set")
        {
            if (!args.TryGetProperty("items", out var list) || list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() > 8) throw new ArgumentException("items: array[0..8]");
            var next = list.EnumerateArray().Select(ParseVoxelModifier).ToArray();
            CommitClipCommand(() => changed = SetVoxelModifiers(target, next));
        }
        else if (commandId == "model.modifiers.apply")
        {
            CommitClipCommand(() => source = BakeVoxelModifiers(target, CellBoolean(args, "confirmEmpty")));
            changed = true;
        }
        static object? Bounds(VoxelWorld world) => world.TryGetBounds(out var min, out var max)
            ? new { min = new[] { min.X, min.Y, min.Z }, max = new[] { max.X, max.Y, max.Z } } : null;
        var result = _objectVoxels.GetEvaluatedWorld(target, RequireScene()) ?? source;
        var sourceBounds = Bounds(source);
        return new
        {
            id = target.Id.ToString(), name = target.Name, changed,
            items = VoxelModifiers.Read(target).Select(DescribeModifier).ToArray(),
            sourceCount = source.OccupiedVoxelCount, resultCount = result.OccupiedVoxelCount,
            sourceBounds, resultBounds = ReferenceEquals(source, result) ? sourceBounds : Bounds(result),
            editingSource = _voxelEditTargetId == target.Id, error = _objectVoxels.ModifierError(target, RequireScene())
        };
    });
}

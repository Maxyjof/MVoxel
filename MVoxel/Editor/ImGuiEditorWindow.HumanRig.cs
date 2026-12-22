using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static EditorCommandEntry[] HumanRigCommands() =>
    [
        new("rig.humanoid", UiText.Get("动画片段"), UiText.Get("人体绑定"),
            UiText.Get("以骨盆为根自动匹配网格模型，预检后一次建立父子链。"),
            [.. TargetIdOrName, Param("prefix", "string", false, UiText.Get("角色名称前缀")),
                Param("detachedOnly", "boolean", false, UiText.Get("只连接无父级的部件")),
                Param("parts", "object", false, UiText.Get("部位键对应对象 ID 或名称，null 跳过可选部位")),
                Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))])
    ];

    private static bool HumanPart(SceneObject item) =>
        item.Transform.Mode == TransformMode.Grid && GetGeneratedVoxelComponent(item) is null &&
        item.Components.Any(c => c.Enabled && SceneComponentTypes.IsVoxelModel(c));

    private HumanRig.Plan PlanHumanRig(SceneObject root, SceneObject[] models, string prefix,
        IReadOnlyDictionary<string, string?> parts, bool detachedOnly)
    {
        var scene = RequireScene();
        if (!HumanPart(root)) throw new InvalidOperationException(UiText.Get("请选择骨盆网格模型"));
        var byId = scene.Objects.ToDictionary(o => o.Id);
        // 同一场景中其他骨架的同名部件不参加自动匹配。显式指定仍执行归属检查。
        var children = scene.Objects.ToLookup(o => o.ParentId);
        var foreign = new HashSet<StableId>();
        var queue = new Queue<SceneObject>(scene.Objects.Where(o => o.IsRigRoot && o != root));
        while (queue.TryDequeue(out var ownerRoot))
        {
            if (!foreign.Add(ownerRoot.Id)) continue;
            foreach (var child in children[ownerRoot.Id])
                if (child != root) queue.Enqueue(child);
        }
        var plan = HumanRig.Resolve(root, models, prefix, parts, foreign, detachedOnly);
        var parents = new Dictionary<StableId, StableId?>();
        foreach (var link in plan.Links)
            if (link.Model != null && link.Parent != null) parents[link.Model.Id] = link.Parent.Id;

        // 每条新路径最终汇入骨盆。骨盆原父级若在映射中，保留它就会成环。
        var ancestor = root;
        var visited = new HashSet<StableId>();
        while (ancestor.ParentId is { } id)
        {
            if (!visited.Add(id) || parents.ContainsKey(id) || !byId.TryGetValue(id, out var next))
            {
                plan.Issues.Add(UiText.Get("骨盆的父级不能是待绑定部件，请先检查层级"));
                break;
            }
            ancestor = next;
        }
        var prefabIds = scene.Objects.Where(o => o.Prefab != null).SelectMany(o => o.Prefab!.Links.Keys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var model in plan.Links.Select(l => l.Model).Prepend(root).OfType<SceneObject>())
        {
            if (model.Locked || !scene.IsLayerVisible(model.LayerIndex) || !IsSceneObjectVisible(model, byId))
                plan.Issues.Add(UiText.Format($"请检查部件锁定、可见性和模型组件：{model.Name}"));
            else if (!_objectVoxels.TryGetWorld(model.Id, out var world) || world.OccupiedVoxelCount == 0)
                plan.Issues.Add(UiText.Format($"关节模型为空或未加载：{model.Name}"));
            if (model.Prefab != null || prefabIds.Contains(model.Id.ToString()))
                plan.Issues.Add(model.Name + " · " + UiText.Get("请先解除预制体关联"));
            if (model != root && model.IsRigRoot)
                plan.Issues.Add(model.Name + " · " + UiText.Get("其他骨架的根不能作为部件"));
            if (model != root)
            {
                var current = model;
                for (var depth = 0; depth < MaxVisibilityChainDepth && current.ParentId is { } oldParent &&
                    byId.TryGetValue(oldParent, out var owner) && owner != root; depth++)
                {
                    if (owner.IsRigRoot)
                    {
                        plan.Issues.Add(model.Name + " · " + UiText.Get("部件属于其他骨架，请先移出"));
                        break;
                    }
                    current = owner;
                }
            }
            if (model.IkBinding is { } binding &&
                (parents.GetValueOrDefault(model.Id, model.ParentId) != binding.LowerId ||
                 parents.GetValueOrDefault(binding.LowerId, byId.GetValueOrDefault(binding.LowerId)?.ParentId) != binding.UpperId))
                plan.Issues.Add(model.Name + " · " + UiText.Get("已有 IK 绑定与目标链冲突"));
        }
        return plan;
    }

    private void ApplyHumanRig(HumanRig.Plan plan)
    {
        if (!plan.Ready) throw new InvalidOperationException(string.Join(" / ", plan.Issues));
        if (_voxelEditTargetId.HasValue || HasAnimationPreview || _clipPlaying || _timelineWeatherPlaying ||
            _activeExport != null || _projectOperation.IsRunning || _worldLoadFailed)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        EnsureCellCommitReady();
        // 角色表按父在前、子在后的顺序排列。预检已排除重复、非网格与循环。
        plan.Root.IsRigRoot = true;
        foreach (var link in plan.Links)
            if (link.Reparent) link.Model!.ParentId = link.Parent!.Id;
        MarkSceneDocumentDirty();
        RebuildObjectVoxelWorld();
        ResetAfterVoxelTransform();
        _revealHierarchySelection = plan.Root.Id;
        SetStatus(UiText.Get("已建立人体层级，部件世界坐标不变"));
    }

    private object ExecuteHumanRig(JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "rig.humanoid", "id", "name", "prefix", "parts", "detachedOnly", "commit", "commandId");
        var scene = RequireScene();
        if (!args.TryGetProperty("id", out _))
        {
            var name = CellString(args, "name");
            if (scene.Objects.Count(o => o.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        }
        else CellString(args, "id");
        var root = RequireObject(args);
        var prefix = args.TryGetProperty("prefix", out var field)
            ? field.ValueKind == JsonValueKind.String ? field.GetString()! : throw new ArgumentException("prefix")
            : HumanRig.Prefix(root.Name);
        Dictionary<string, string?> parts = new(StringComparer.Ordinal);
        if (args.TryGetProperty("parts", out var bindings))
        {
            if (bindings.ValueKind != JsonValueKind.Object) throw new ArgumentException("parts");
            foreach (var item in bindings.EnumerateObject())
            {
                if (!HumanRig.Roles.Any(r => r.Key == item.Name) || parts.ContainsKey(item.Name))
                    throw new ArgumentException("parts." + item.Name);
                parts.Add(item.Name, item.Value.ValueKind == JsonValueKind.Null ? null : CellString(bindings, item.Name));
            }
        }
        var detachedOnly = CellBoolean(args, "detachedOnly");
        var plan = PlanHumanRig(root, scene.Objects.Where(HumanPart).ToArray(), prefix, parts, detachedOnly);
        var commit = CellBoolean(args, "commit");
        var changes = plan.Changes;
        var changed = commit && plan.Ready && (changes > 0 || !root.IsRigRoot);
        if (commit && !plan.Ready) throw new InvalidOperationException(string.Join(" / ", plan.Issues));
        if (changed) CommitClipCommand(() => ApplyHumanRig(plan));
        return new { rootId = root.Id.ToString(), prefix, detachedOnly, ready = plan.Ready, issues = plan.Issues, changes, changed,
            mapping = plan.Links.Select(l => new { role = l.Role.Key, optional = l.Role.Optional,
                id = l.Model?.Id.ToString(), name = l.Model?.Name, parentId = l.Parent?.Id.ToString(),
                previousParentId = l.PreviousParent?.ToString(), reparent = l.Reparent, warning = l.Warning, error = l.Error,
                candidates = plan.Ambiguous.GetValueOrDefault(l.Role.Key)?.Take(32)
                    .Select(m => new { id = m.Id.ToString(), name = m.Name }).ToArray() }).ToArray() };
    });

    private readonly Dictionary<string, string?> _humanOverrides = new();
    private string _humanPrefix = "";
    private HumanRig.Plan? _humanPlan;
    private SceneObject[] _humanChoices = [];
    private long _humanRevision;
    private bool _humanDetachedOnly, _humanFilter;
    private readonly Dictionary<StableId, string> _humanParentNames = new();

    private void DrawHumanRig(SceneObject selected)
    {
        if (!HumanPart(selected)) return;
        if (ImGui.Button(UiText.Get("人体绑定")))
        {
            _humanOverrides.Clear();
            _humanDetachedOnly = selected.IsRigRoot;
            _humanFilter = false;
            _humanPrefix = HumanRig.Prefix(selected.Name);
            _humanPlan = null;
            ImGui.OpenPopup("##HumanRig");
        }
        var font = ImGui.GetFontSize();
        var screen = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowSizeConstraints(Vector2.Zero, screen * .9f);
        if (!ImGui.BeginPopup("##HumanRig"))
        {
            _humanPlan = null;
            _humanChoices = [];
            if (_humanParentNames.Count > 0) _humanParentNames.Clear();
            return;
        }
        try
        {
            ImGui.TextUnformatted(UiText.Get("骨盆") + " · " + selected.Name);
            ImGui.SetNextItemWidth(font * 14);
            if (ImGui.InputText(UiText.Get("角色名称前缀"), ref _humanPrefix, 128)) _humanPlan = null;
            if (ImGui.SmallButton(UiText.Get("重新自动匹配")))
            {
                _humanOverrides.Clear();
                _humanPlan = null;
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(UiText.Get("带 * 的部位为必需项"));
            if (ImGui.Checkbox(UiText.Get("只连接无父级的部件"), ref _humanDetachedOnly)) _humanPlan = null;
            ImGui.Checkbox(UiText.Get("只看问题和改动"), ref _humanFilter);
            var models = RequireScene().Objects;
            if (_humanPlan?.Root != selected || _humanRevision != _historySceneRevision)
            {
                _humanChoices = models.Where(HumanPart).ToArray();
                _humanPlan = PlanHumanRig(selected, _humanChoices, _humanPrefix, _humanOverrides, _humanDetachedOnly);
                _humanParentNames.Clear();
                var previousIds = _humanPlan.Links.Where(l => l.Reparent).Select(l => l.PreviousParent).ToHashSet();
                foreach (var item in models)
                    if (previousIds.Contains(item.Id)) _humanParentNames[item.Id] = item.Name;
                _humanRevision = _historySceneRevision;
            }
            var plan = _humanPlan!;
            ImGui.BeginChild("##parts", new Vector2(Math.Min(font * 33, screen.X * .8f), screen.Y * .44f), ImGuiChildFlags.Borders);
            try
            {
                if (_humanFilter)
                    foreach (var issue in plan.Issues) ImGui.TextWrapped(issue);
                foreach (var link in plan.Links)
                {
                    if (_humanFilter && !link.Reparent && link.Error == null && link.Warning == null) continue;
                    var role = link.Role;
                    var label = UiText.Get(role.Label) + (role.Optional ? "" : " *");
                    var preview = link.Model is { } model ? model.Name + " · " + model.Id.ToString()[..8]
                        : link.Error ?? UiText.Get("未指定");
                    ImGui.SetNextItemWidth(Math.Max(font * 6, ImGui.GetContentRegionAvail().X - font * 10));
                    if (ImGui.BeginCombo(label + "##" + role.Key, preview))
                    {
                        try
                        {
                            if (ImGui.Selectable(UiText.Get("自动匹配"))) { _humanOverrides.Remove(role.Key); _humanPlan = null; }
                            if (role.Optional && ImGui.Selectable(UiText.Get("跳过此部位"))) { _humanOverrides[role.Key] = null; _humanPlan = null; }
                            if (plan.Ambiguous.TryGetValue(role.Key, out var matches))
                            {
                                ImGui.SeparatorText(UiText.Get("候选部件"));
                                foreach (var part in matches)
                                {
                                    if (part == selected) continue;
                                    if (!ImGui.Selectable(part.Name + " · " + part.Id.ToString()[..8] + "##match" + part.Id)) continue;
                                    _humanOverrides[role.Key] = part.Id.ToString();
                                    _humanPlan = null;
                                }
                                ImGui.Separator();
                            }
                            foreach (var part in _humanChoices)
                            {
                                if (part == selected) continue;
                                if (!ImGui.Selectable(part.Name + " · " + part.Id.ToString()[..8] + "##" + part.Id, part == link.Model)) continue;
                                _humanOverrides[role.Key] = part.Id.ToString();
                                _humanPlan = null;
                            }
                        }
                        finally { ImGui.EndCombo(); }
                    }
                    if (link.Error != null) ImGui.TextColored(new(1f, .55f, .28f, 1f), link.Error);
                    if (link.Warning != null) ImGui.TextWrapped(link.Warning);
                    if (link.Reparent)
                    {
                        var old = link.PreviousParent is { } previous
                            ? _humanParentNames.GetValueOrDefault(previous) ?? previous.ToString()[..8] : "—";
                        ImGui.TextUnformatted(old + " → " + link.Parent!.Name);
                    }
                }
            }
            finally { ImGui.EndChild(); }
            if (!plan.Ready) ImGui.TextWrapped(plan.Issues[0]);
            else ImGui.TextUnformatted(UiText.Get("将修改的父级数量") + " · " + plan.Changes);
            ImGui.BeginDisabled(!plan.Ready || _humanPlan == null || (selected.IsRigRoot && plan.Changes == 0));
            var apply = ImGui.Button(UiText.Get("建立人体层级"));
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.Button(UiText.Get("取消"))) ImGui.CloseCurrentPopup();
            if (apply)
            {
                var fresh = PlanHumanRig(selected, models.Where(HumanPart).ToArray(), _humanPrefix, _humanOverrides, _humanDetachedOnly);
                _humanPlan = null;
                if (fresh.Ready && fresh.Links.SequenceEqual(plan.Links))
                {
                    ApplyHumanRig(fresh);
                    ImGui.CloseCurrentPopup();
                }
            }
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            ImGui.TextWrapped(ex.Message);
        }
        finally { ImGui.EndPopup(); }
    }
}

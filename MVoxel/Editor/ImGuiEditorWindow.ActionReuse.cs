using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private sealed record ActionPair(string SourceId, string TargetId, string SourcePath, string TargetPath, int Keys);
    private sealed record ActionPlan(AnimationClip Copy, string Asset, ActionPair[] Mapping, string PreviousAsset);
    private ActionPlan? _actionPreview;
    private StableId? _actionTarget;
    private string _actionError = "";

    private static EditorCommandEntry[] ActionReuseCommands() =>
    [
        new("clip.retarget", UiText.Get("动画片段"), UiText.Get("复用动作"),
            UiText.Get("按层级名称匹配另一组对象，将位置轨道相对首键的位移写入新片段。"),
            [.. TargetIdOrName, Param("targetId", "string", true, UiText.Get("目标根对象标识")),
                Param("path", "string", false, UiText.Get("项目 Assets 内的 .mvanim.json 路径")),
                Param("preview", "boolean", false, UiText.Get("默认只预览映射")),
                Param("bind", "boolean", false, UiText.Get("将新片段绑定到目标，默认关闭"))])
    ];

    private object ExecuteActionReuse(JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "clip.retarget", "commandId", "id", "name", "targetId", "path", "preview", "bind");
        foreach (var field in args.EnumerateObject())
        {
            if (field.Name is "preview" or "bind")
            {
                if (field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ArgumentException(field.Name);
            }
            else if (string.IsNullOrWhiteSpace(ReadString(args, field.Name))) throw new ArgumentException(field.Name);
        }
        if (ReadString(args, "id") is null)
        {
            var name = ReadString(args, "name") ?? throw new ArgumentException("id | name");
            if (RequireScene().Objects.Count(item => item.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        }
        var source = RequireObject(args);
        var component = source.Components.FirstOrDefault(SceneComponentTypes.IsAnimation)
            ?? throw new ArgumentException(UiText.Get("请选择带动画组件的对象"));
        if (!StableId.TryParse(ReadString(args, "targetId"), out var id)) throw new ArgumentException("targetId");
        var target = RequireScene().Objects.FirstOrDefault(item => item.Id == id) ?? throw new ArgumentException("targetId");
        var preview = ReadBoolean(args, "preview") ?? true;
        var bind = ReadBoolean(args, "bind") ?? false;
        var plan = PlanActionReuse(source, SceneComponentTypes.ReadAnimation(component), target, ReadString(args, "path"));
        if (!preview) CommitClipCommand(() => SaveActionCopy(plan, target, bind));
        return new { preview, bound = !preview && bind, path = plan.Asset, plan.PreviousAsset, plan.Mapping, keyCount = plan.Copy.Keyframes.Count };
    });

    private ActionPlan PlanActionReuse(SceneObject source, AnimationComponentData animation, SceneObject target, string? asset)
    {
        var project = RequireProject();
        var original = LoadAnimationClip(animation.ClipAsset) ?? throw new InvalidOperationException(UiText.Get("请选择动画片段"));
        if (original.IkContacts.Count > 0 || original.Keyframes.Any(k => k.Parameter == "VoxelData"))
            throw new InvalidOperationException(UiText.Get("含 IK 接触或体素快照的片段暂不支持复用。"));
        if (original.Keyframes.Count == 0) throw new InvalidOperationException(UiText.Get("动画片段内容为空"));
        var scene = RequireScene();
        var children = scene.Objects.ToLookup(item => item.ParentId);
        var nodes = EnumerateAnimationObjects(source, children).ToArray();
        if (nodes.Any(node => node.Id == target.Id) || EnumerateAnimationObjects(target, children).Any(node => node.Id == source.Id))
            throw new InvalidOperationException(UiText.Get("请选择与源对象层级不重叠的目标。"));

        var fullPath = asset is null ? NewClipPath(target) : ResolveAnimationAssetPath(project.RootPath,
            asset.EndsWith(ClipExtension, StringComparison.OrdinalIgnoreCase) ? asset : asset + ClipExtension);
        if (Path.Exists(fullPath) || Path.Exists(fullPath + ".meta"))
            throw new IOException(UiText.Format($"动画片段已存在：{asset ?? Path.GetFileName(fullPath)}"));
        var copy = JsonSerializer.Deserialize<AnimationClip>(JsonSerializer.Serialize(original))!;
        copy.Name = Path.GetFileName(fullPath)[..^ClipExtension.Length];
        copy.RootObjectId = target.Id.ToString();
        var groups = copy.Keyframes.ToLookup(k => k.ObjectId, StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, SceneObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in nodes)
            if (!byId.TryAdd(AnimationTrackId(original, source, node), node))
                throw new InvalidOperationException(UiText.Get("层级中存在空名称或同名兄弟节点"));
        var needed = new HashSet<StableId> { source.Id };
        var parents = nodes.ToDictionary(node => node.Id);
        foreach (var group in groups)
        {
            if (!byId.TryGetValue(group.Key, out var node))
                throw new InvalidOperationException(UiText.Format($"找不到对象：{group.Key}"));
            while (needed.Add(node.Id) && node.ParentId is { } parent) node = parents[parent];
        }

        // 按父节点和完整名称逐级查找。名称中的斜线只用于显示，不参与路径解析。
        var mapping = new Dictionary<StableId, (SceneObject Node, ActionPair Pair)>();
        var namedChildren = scene.Objects.ToLookup(node => (node.ParentId, node.Name));
        foreach (var node in nodes.Where(node => needed.Contains(node.Id)))
        {
            var destination = target;
            var left = source.Name;
            var right = target.Name;
            if (node.Id != source.Id)
            {
                var parent = mapping[node.ParentId!.Value];
                left = parent.Pair.SourcePath + " / " + node.Name;
                right = parent.Pair.TargetPath + " / " + node.Name;
                var matches = namedChildren[(parent.Node.Id, node.Name)].Take(2).ToArray();
                if (matches.Length == 0) throw new InvalidOperationException(UiText.Format($"找不到对象：{right}"));
                if (matches.Length > 1 || namedChildren[(node.ParentId, node.Name)].Skip(1).Any() || string.IsNullOrWhiteSpace(node.Name))
                    throw new InvalidOperationException(UiText.Get("层级中存在空名称或同名兄弟节点") + " · " + left);
                destination = matches[0];
            }
            var keys = groups[AnimationTrackId(original, source, node)].ToArray();
            mapping.Add(node.Id, (destination, new(node.Id.ToString(), destination.Id.ToString(), left, right, keys.Length)));
            if (keys.Length == 0) continue;
            if (destination.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定") + " · " + right);
            foreach (var track in keys.GroupBy(k => k.Parameter))
            {
                var parameter = track.Key;
                RequireClipChannel(destination, parameter);
                if (track.Any(k => k.ComponentType != CommandClipComponent(parameter)) ||
                    track.GroupBy(k => k.Frame).Any(g => g.Skip(1).Any()))
                    throw new InvalidDataException(UiText.Get("关键帧数值无效") + " · " + left);
                if (parameter == "Position")
                {
                    if (node.Transform.Mode != destination.Transform.Mode)
                        throw new InvalidOperationException(UiText.Get("变换与关键帧类型不匹配") + " · " + left);
                    OffsetActionPositions(track.OrderBy(k => k.Frame).ToArray(), destination);
                }
                foreach (var key in track) key.ObjectId = destination.Id.ToString();
            }
        }
        var previous = target.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        return new(copy, Path.GetRelativePath(project.RootPath, fullPath).Replace('\\', '/'),
            mapping.Values.Select(item => item.Pair).ToArray(), previous is null ? "" : SceneComponentTypes.ReadAnimation(previous).ClipAsset);
    }

    private static void OffsetActionPositions(AnimationKeyframe[] keys, SceneObject target)
    {
        var anchor = CreateTransformKey(target, 0, "Position");
        if (keys.Any(k => k.Values.Length != 3 || !k.Values.All(float.IsFinite)))
            throw new InvalidDataException(UiText.Get("关键帧数值无效"));
        if (anchor.GridPosition is { } grid)
        {
            static long[] Coordinates(AnimationKeyframe key) => key.GridPosition is { Length: 3 } exact
                ? exact : key.Values.Select(value => checked((long)MathF.Round(value))).ToArray();
            var start = Coordinates(keys[0]);
            foreach (var key in keys)
            {
                var current = Coordinates(key);
                var result = new long[3];
                for (var i = 0; i < 3; i++)
                    result[i] = checked((long)((decimal)current[i] - start[i] + grid[i]));
                key.GridPosition = result;
                key.Values = [result[0], result[1], result[2]];
            }
            return;
        }
        var first = keys[0].Values.ToArray();
        foreach (var key in keys)
        {
            key.GridPosition = null;
            for (var i = 0; i < 3; i++)
            {
                key.Values[i] = (float)((double)key.Values[i] - first[i] + anchor.Values[i]);
                if (!float.IsFinite(key.Values[i])) throw new InvalidDataException(UiText.Get("关键帧数值无效"));
            }
        }
    }

    private void SaveActionCopy(ActionPlan plan, SceneObject target, bool bind)
    {
        if (bind && target.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
        var path = ResolveAnimationAssetPath(RequireProject().RootPath, plan.Asset);
        var component = target.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        var animation = component is null ? new AnimationComponentData() : SceneComponentTypes.ReadAnimation(component);
        if (bind && animation.Recording) throw new InvalidOperationException(UiText.Get("请先停止目标对象的录制。"));
        if (Path.Exists(path) || Path.Exists(path + ".meta"))
            throw new IOException(UiText.Format($"动画片段已存在：{plan.Asset}"));
        // 临时文件与新片段同目录。Move 不允许覆盖，避免预览后其他进程创建的同名文件被替换。
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileEditHistory.Suspend()) AtomicFile.WriteText(temp, JsonSerializer.Serialize(plan.Copy, AnimationJsonOptions));
            FileEditHistory.BeforeWrite(path);
            File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        try { AssetMetaStore.EnsureMeta(path); }
        catch
        {
            // 片段由本次 Move 新建，边车写入失败时撤回该片段，保留原绑定。
            FileEditHistory.Delete(path);
            throw;
        }
        if (!bind) return;
        animation.ClipAsset = plan.Asset;
        animation.CurrentFrame = 0;
        animation.PlaybackTimeSeconds = 0;
        animation.Playing = false;
        if (component is null) target.Components.Add(SceneComponentTypes.CreateAnimation(animation));
        else SceneComponentTypes.WriteAnimation(component, animation);
        if (_animationPreviewRootId == target.Id) StopAnimationPreview();
        MarkSceneDocumentDirty();
    }

    private void DrawActionReuse(SceneObject source, AnimationComponentData animation)
    {
        if (ClipButton(UiText.Get("复用动作")))
        {
            _actionPreview = null;
            _actionTarget = null;
            _actionError = "";
            ImGui.OpenPopup("##reuseAction");
        }
        var font = ImGui.GetFontSize();
        ImGui.SetNextWindowSizeConstraints(Vector2.Zero, ImGui.GetIO().DisplaySize * .85F);
        if (!ImGui.BeginPopup("##reuseAction"))
        {
            _actionPreview = null;
            return;
        }
        try
        {
            var objects = RequireScene().Objects;
            var target = objects.FirstOrDefault(item => item.Id == _actionTarget);
            ImGui.SetNextItemWidth(Math.Min(font * 25, ImGui.GetIO().DisplaySize.X * .55F));
            if (ImGui.BeginCombo(UiText.Get("目标根对象"), target?.Name ?? UiText.Get("请选择对象")))
            {
                try
                {
                    foreach (var item in objects)
                    {
                        if (item.Id == source.Id) continue;
                        if (!ImGui.Selectable(item.Name + " · " + item.Id.ToString()[..8] + "##" + item.Id, item == target)) continue;
                        target = item;
                        _actionTarget = item.Id;
                        _actionPreview = null;
                        _actionError = "";
                    }
                }
                finally { ImGui.EndCombo(); }
            }
            if (target is null) return;
            if (_actionPreview is null && _actionError.Length == 0)
                _actionPreview = PlanActionReuse(source, animation, target, null);
            if (_actionPreview is { } preview)
            {
                ImGui.TextWrapped(UiText.Get("首个位置键对齐目标当前位置，后续保留相对位移。"));
                foreach (var row in preview.Mapping) ImGui.TextWrapped(row.SourcePath + " → " + row.TargetPath + " × " + row.Keys);
                ImGui.Separator();
                ImGui.TextWrapped(preview.Asset);
                if (preview.PreviousAsset.Length > 0)
                    ImGui.TextWrapped(UiText.Get("绑定后替换当前引用，保留原文件") + " · " + preview.PreviousAsset);
                var bind = ImGui.Button(UiText.Get("生成并绑定到目标"));
                if (bind || ClipButton(UiText.Get("仅生成新片段")))
                {
                    var plan = PlanActionReuse(source, animation, target, preview.Asset);
                    if (!plan.Mapping.SequenceEqual(preview.Mapping) || plan.PreviousAsset != preview.PreviousAsset)
                    {
                        _actionPreview = plan;
                        _actionError = UiText.Get("映射已变化，请重新核对。");
                        return;
                    }
                    SaveActionCopy(plan, target, bind);
                    _actionPreview = null;
                    SetStatus(UiText.Format($"动画片段：{plan.Asset}"));
                    ImGui.CloseCurrentPopup();
                }
            }
            if (_actionError.Length > 0) ImGui.TextWrapped(_actionError);
        }
        catch (Exception ex) when (AnimationEditError(ex)) { _actionError = ex.Message; }
        finally { ImGui.EndPopup(); }
    }
}

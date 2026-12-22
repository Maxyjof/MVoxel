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
    private sealed record ActionPair(string SourceId, string TargetId, string SourcePath, string TargetPath, int Keys, double LengthRatio);
    private sealed record ActionPlan(AnimationClip Copy, string Asset, ActionPair[] Mapping, string PreviousAsset);
    private bool _actionScaleBones, _actionHuman;
    private ActionPlan? _actionPreview;
    private StableId? _actionTarget;
    private string _actionError = "";

    private static EditorCommandEntry[] ActionReuseCommands() =>
    [
        new("clip.library", UiText.Get("动画片段"), UiText.Get("动作库"),
            UiText.Get("列出动作、收藏当前片段或将已收藏动作复用到目标根对象。"),
            [Param("op", "string", true, "list | save | apply"), .. TargetIdOrName,
                Param("asset", "string", false, UiText.Get("动作名称")),
                Param("targetId", "string", false, UiText.Get("目标根对象标识")),
                Param("path", "string", false, UiText.Get("项目 Assets 内的 .mvanim.json 路径")),
                Param("scaleBones", "boolean", false, UiText.Get("按骨长缩放位移")),
                Param("humanoid", "boolean", false, UiText.Get("按人体部位匹配")),
                Param("preview", "boolean", false, UiText.Get("默认只预览映射")),
                Param("bind", "boolean", false, UiText.Get("将新片段绑定到目标，默认关闭"))]),
        new("clip.retarget", UiText.Get("动画片段"), UiText.Get("复用动作"),
            UiText.Get("按层级名称匹配另一组对象，将位置轨道相对首键的位移写入新片段。"),
            [.. TargetIdOrName, Param("targetId", "string", true, UiText.Get("目标根对象标识")),
                Param("path", "string", false, UiText.Get("项目 Assets 内的 .mvanim.json 路径")),
                Param("scaleBones", "boolean", false, UiText.Get("按骨长缩放位移")),
                Param("humanoid", "boolean", false, UiText.Get("按人体部位匹配")),
                Param("preview", "boolean", false, UiText.Get("默认只预览映射")),
                Param("bind", "boolean", false, UiText.Get("将新片段绑定到目标，默认关闭"))])
    ];

    private object ExecuteActionReuse(JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "clip.retarget", "commandId", "id", "name", "targetId", "path", "preview", "bind", "scaleBones", "humanoid");
        foreach (var field in args.EnumerateObject())
        {
            if (field.Name is "preview" or "bind" or "scaleBones" or "humanoid")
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
        var scaleBones = ReadBoolean(args, "scaleBones") ?? false;
        var humanoid = CellBoolean(args, "humanoid");
        var plan = PlanActionReuse(source, SceneComponentTypes.ReadAnimation(component), target, ReadString(args, "path"), scaleBones, humanoid);
        if (!preview) CommitClipCommand(() => SaveActionCopy(plan, target, bind));
        return new { preview, scaleBones, humanoid, contacts = plan.Copy.IkContacts.Count, links = plan.Copy.DynamicsLinks?.Count ?? 0, bound = !preview && bind, path = plan.Asset, plan.PreviousAsset, plan.Mapping, keyCount = plan.Copy.Keyframes.Count };
    });

    private ActionPlan PlanActionReuse(SceneObject source, AnimationComponentData animation, SceneObject target, string? asset,
        bool scaleBones, bool humanoid)
    {
        var original = LoadAnimationClip(animation.ClipAsset) ?? throw new InvalidOperationException(UiText.Get("请选择动画片段"));
        var children = RequireScene().Objects.ToLookup(item => item.ParentId);
        var nodes = EnumerateAnimationObjects(source, children).ToArray();
        if (nodes.Any(node => node.Id == target.Id) || EnumerateAnimationObjects(target, children).Any(node => node.Id == source.Id))
            throw new InvalidOperationException(UiText.Get("请选择与源对象层级不重叠的目标。"));
        return MapAction(nodes, original, target, asset, scaleBones, humanoid);
    }

    private ActionPlan MapAction(SceneObject[] nodes, AnimationClip original, SceneObject target, string? asset,
        bool scaleBones, bool humanoid)
    {
        var project = RequireProject();
        var source = nodes[0];
        if (original.Keyframes.Any(k => k.Parameter == "VoxelData"))
            throw new InvalidOperationException(UiText.Get("含体素快照的片段暂不支持复用。"));
        if (original.Keyframes.Count == 0 && original.IkContacts.Count == 0) throw new InvalidOperationException(UiText.Get("动画片段内容为空"));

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
        static InvalidOperationException InvalidChain() => new(UiText.Get("请检查源和目标的关节层级、网格模型与枢轴。"));
        void Include(StableId id)
        {
            if (!parents.TryGetValue(id, out var part)) throw InvalidChain();
            while (needed.Add(part.Id) && part.ParentId is { } parent) part = parents[parent];
        }
        foreach (var range in copy.IkContacts)
        {
            Include(range.End);
            if (!needed.Contains(range.Upper) || !needed.Contains(range.Lower) ||
                parents[range.End].ParentId != range.Lower || parents[range.Lower].ParentId != range.Upper)
                throw InvalidChain();
        }
        var links = copy.DynamicsLinks;
        if (links is { Count: > 0 })
        {
            var parent = source;
            foreach (var link in links)
            {
                if (link is null || link.ParentId is null || link.ChildId is null || !byId.TryGetValue(link.ParentId, out var upper) || upper != parent ||
                    !byId.TryGetValue(link.ChildId, out var child) || child.ParentId != parent.Id)
                    throw InvalidChain();
                Include(child.Id);
                parent = child;
            }
        }
        foreach (var group in groups)
        {
            if (!byId.TryGetValue(group.Key, out var node))
                throw new InvalidOperationException(UiText.Format($"找不到对象：{group.Key}"));
            Include(node.Id);
        }

        // 按父节点和完整名称逐级查找。名称中的斜线只用于显示，不参与路径解析。
        var mapping = new Dictionary<StableId, (SceneObject Node, ActionPair Pair)>();
        var positions = new Dictionary<StableId, (AnimationSampling.Track Original, AnimationSampling.Track Copy)>();
        var sourceTracks = original.Keyframes.Where(k => k.Parameter == "Position").ToLookup(k => k.ObjectId, StringComparer.OrdinalIgnoreCase);
        // 库中的源身份可以和当前场景重合，两个索引始终隔离。
        var sourcePrefix = humanoid ? HumanRig.Prefix(source.Name) : "";
        var targetPrefix = humanoid ? HumanRig.Prefix(target.Name) : "";
        string MatchName(SceneObject part, string prefix) => humanoid ? ActionRole(part.Name, prefix) : part.Name;
        var sourceChildren = nodes.ToLookup(node => (node.ParentId, MatchName(node, sourcePrefix)));
        var targetChildren = EnumerateAnimationObjects(target).ToLookup(node => (node.ParentId, MatchName(node, targetPrefix)));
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
                var match = MatchName(node, sourcePrefix);
                var matches = targetChildren[(parent.Node.Id, match)].Take(2).ToArray();
                if (matches.Length == 0) throw new InvalidOperationException(UiText.Format($"找不到对象：{right}"));
                if (matches.Length > 1 || sourceChildren[(node.ParentId, match)].Skip(1).Any() || string.IsNullOrWhiteSpace(node.Name))
                    throw new InvalidOperationException(UiText.Get("层级中存在空名称或同名兄弟节点") + " · " + left);
                destination = matches[0];
                right = parent.Pair.TargetPath + " / " + destination.Name;
            }
            var keys = groups[AnimationTrackId(original, source, node)].ToArray();
            var ratio = 1d;
            var swing = Quaternion.Identity;
            (AnimationSampling.Track Original, AnimationSampling.Track Copy) parentTracks = default;
            if (scaleBones && node != source && node.Transform.Mode == TransformMode.Grid &&
                node.ParentId is { } parentId && parents[parentId].Transform.Mode == TransformMode.Grid &&
                destination.Transform.Mode == TransformMode.Grid && mapping[parentId].Node.Transform.Mode == TransformMode.Grid)
            {
                var from = TwoBoneIk.Difference(node.Transform.Grid.Position, parents[parentId].Transform.Grid.Position);
                var to = TwoBoneIk.Difference(destination.Transform.Grid.Position, mapping[parentId].Node.Transform.Grid.Position);
                if (from.Length > 0 && to.Length > 0)
                {
                    ratio = to.Length / from.Length;
                    if (humanoid) swing = BoneDynamics.Swing(from, to);
                }
                positions.TryGetValue(parentId, out parentTracks);
            }
            mapping.Add(node.Id, (destination, new(node.Id.ToString(), destination.Id.ToString(), left, right, keys.Length, ratio)));
            if (keys.Length == 0) continue;
            if (destination.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定") + " · " + right);
            foreach (var track in keys.GroupBy(k => k.Parameter))
            {
                var parameter = track.Key;
                if (parameter is "IkTarget" or "IkPole")
                {
                    if (node.ParentId is not { } mid || !parents.TryGetValue(mid, out var elbow) ||
                        elbow.ParentId is not { } top || !parents.TryGetValue(top, out var shoulder) ||
                        !mapping.TryGetValue(top, out var mapped) || FindIkChain(destination) is not { } chain ||
                        mapped.Node != chain.Upper || track.GroupBy(k => k.Frame).Any(g => g.Skip(1).Any()))
                        throw InvalidChain();
                    var origin = shoulder.Transform.Grid.Position;
                    var joint = elbow.Transform.Grid.Position;
                    var first = TwoBoneIk.Difference(joint, origin);
                    var second = TwoBoneIk.Difference(node.Transform.Grid.Position, joint);
                    var nextFirst = TwoBoneIk.Difference(chain.Joint, chain.Root);
                    var nextSecond = TwoBoneIk.Difference(chain.Tip, chain.Joint);
                    if (first.Length == 0 || second.Length == 0 || nextFirst.Length == 0 || nextSecond.Length == 0)
                        throw InvalidChain();
                    var factor = scaleBones ? (nextFirst.Length + nextSecond.Length) / (first.Length + second.Length) : 1;
                    var rotation = scaleBones && humanoid ? BoneDynamics.Swing(first, nextFirst) : Quaternion.Identity;
                    positions.TryGetValue(top, out var shoulderTracks);
                    foreach (var key in track)
                    {
                        if (key.ComponentType != "IK" || key.GridPosition is not [var x, var y, var z]) throw InvalidChain();
                        var sourcePivot = shoulderTracks.Original?.SampleGridPosition(key.Frame) ?? origin;
                        var targetPivot = shoulderTracks.Copy?.SampleGridPosition(key.Frame) ?? chain.Root;
                        var local = TwoBoneIk.Difference(new(x, y, z), sourcePivot);
                        var p = TwoBoneIk.Offset(targetPivot, TwoBoneIk.Rotate(local, rotation) * factor);
                        key.GridPosition = [p.X, p.Y, p.Z];
                        key.Values = [p.X, p.Y, p.Z];
                        key.ObjectId = destination.Id.ToString();
                    }
                    continue;
                }
                RequireClipChannel(destination, parameter);
                if (track.Any(k => k.ComponentType != CommandClipComponent(parameter)) ||
                    track.GroupBy(k => k.Frame).Any(g => g.Skip(1).Any()))
                    throw new InvalidDataException(UiText.Get("关键帧数值无效") + " · " + left);
                if (parameter == "Position")
                {
                    if (node.Transform.Mode != destination.Transform.Mode)
                        throw new InvalidOperationException(UiText.Get("变换与关键帧类型不匹配") + " · " + left);
                    var sorted = track.OrderBy(k => k.Frame).ToArray();
                    OffsetActionPositions(sorted, destination, ratio, swing, parentTracks.Original, parentTracks.Copy);
                    if (node.Transform.Mode == TransformMode.Grid)
                    {
                        var sourceKeys = sourceTracks[AnimationTrackId(original, source, node)].OrderBy(k => k.Frame).ToArray();
                        positions.Add(node.Id, (new("Transform", parameter, sourceKeys), new("Transform", parameter, sorted)));
                    }
                }
                foreach (var key in track) key.ObjectId = destination.Id.ToString();
            }
        }
        Dictionary<StableId, SceneObject>? targetObjects = null;
        for (int i = 0; i < copy.IkContacts.Count; i++)
        {
            var contact = copy.IkContacts[i];
            var upper = mapping[contact.Upper].Node;
            var lower = mapping[contact.Lower].Node;
            var end = mapping[contact.End].Node;
            if (FindIkChain(end) is not { } chain || upper != chain.Upper || lower != chain.Lower)
                throw InvalidChain();
            if (upper.Locked || lower.Locked || end.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
            var pole = contact.Pole;
            if (pole is { } point)
            {
                var start = parents[contact.Upper].Transform.Grid.Position;
                var shifted = upper.Transform.Grid.Position;
                if (positions.TryGetValue(contact.Upper, out var tracks))
                {
                    start = tracks.Original.SampleGridPosition(contact.From);
                    shifted = tracks.Copy.SampleGridPosition(contact.From);
                }
                var ratio = (decimal)mapping[contact.Lower].Pair.LengthRatio;
                long Axis(long x, long from, long to) => checked((long)(to + decimal.Round(((decimal)x - from) * ratio)));
                pole = new VoxelCoord64(Axis(point.X, start.X, shifted.X), Axis(point.Y, start.Y, shifted.Y),
                    Axis(point.Z, start.Z, shifted.Z));
            }
            var range = new IkContact(upper.Id, lower.Id, end.Id, contact.From, contact.To, pole);
            // 用目标姿势检查重合枢轴以及整数溢出。约束在播放时仍按目标首帧实时求解。
            SolveContact(target, chain, range, AnimationSampling.Tracks(copy), range.From, targetObjects ??=
                mapping.Values.ToDictionary(v => v.Node.Id, v => v.Node));
            copy.IkContacts[i] = range;
        }
        if (links is not null)
        {
            for (int i = 0; i < links.Count; i++)
            {
                var link = links[i];
                var a = mapping[byId[link.ParentId].Id].Node;
                var b = mapping[byId[link.ChildId].Id].Node;
                if (a.Transform.Mode != TransformMode.Grid || b.Transform.Mode != TransformMode.Grid ||
                    a.Transform.Grid.Position == b.Transform.Grid.Position || a.Locked || b.Locked)
                    throw InvalidChain();
                var p = a.Transform.Grid.Position;
                var q = b.Transform.Grid.Position;
                links[i] = new DynamicsLink(a.Id.ToString(), b.Id.ToString(),
                    [checked(q.X - p.X), checked(q.Y - p.Y), checked(q.Z - p.Z)]);
            }
        }
        var previous = target.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        return new(copy, Path.GetRelativePath(project.RootPath, fullPath).Replace('\\', '/'),
            mapping.Values.Select(item => item.Pair).ToArray(), previous is null ? "" : SceneComponentTypes.ReadAnimation(previous).ClipAsset);
    }

    private static void OffsetActionPositions(AnimationKeyframe[] keys, SceneObject target, double ratio, Quaternion swing,
        AnimationSampling.Track? parent, AnimationSampling.Track? newParent)
    {
        var anchor = CreateTransformKey(target, 0, "Position");
        if (keys.Any(k => k.Values.Length != 3 || !k.Values.All(float.IsFinite)))
            throw new InvalidDataException(UiText.Get("关键帧数值无效"));
        if (anchor.GridPosition is { } grid)
        {
            static long[] Coordinates(AnimationKeyframe key) => key.GridPosition is { Length: 3 } exact
                ? exact : key.Values.Select(value => checked((long)MathF.Round(value))).ToArray();
            var start = Coordinates(keys[0]);
            var firstParent = parent?.SampleGridPosition(keys[0].Frame) ?? default;
            var firstNewParent = newParent?.SampleGridPosition(keys[0].Frame) ?? default;
            foreach (var key in keys)
            {
                var current = Coordinates(key);
                var result = new long[3];
                // 世界位置轨已含父关节位移。先减去源父轨，再加回已转移的父轨，避免连乘根位移。
                var before = parent?.SampleGridPosition(key.Frame) ?? default;
                var after = newParent?.SampleGridPosition(key.Frame) ?? default;
                var x = (decimal)current[0] - start[0] - before.X + firstParent.X;
                var y = (decimal)current[1] - start[1] - before.Y + firstParent.Y;
                var z = (decimal)current[2] - start[2] - before.Z + firstParent.Z;
                // 角色初始骨轴不同，先将局部位移转到目标骨轴，避免弯曲朝向错位。
                if (swing != Quaternion.Identity)
                {
                    var rotated = TwoBoneIk.Rotate(new((double)x, (double)y, (double)z), swing);
                    (x, y, z) = ((decimal)rotated.X, (decimal)rotated.Y, (decimal)rotated.Z);
                }
                long Axis(int i, decimal local, long q, long q0) =>
                    checked((long)(grid[i] + decimal.Round(local * (decimal)ratio) + q - q0));
                result[0] = Axis(0, x, after.X, firstNewParent.X);
                result[1] = Axis(1, y, after.Y, firstNewParent.Y);
                result[2] = Axis(2, z, after.Z, firstNewParent.Z);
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
        CreateActionAsset(path, JsonSerializer.Serialize(plan.Copy, AnimationJsonOptions));
        if (!bind) return;
        if (plan.Copy.DynamicsLinks is { Count: > 0 })
        {
            var owner = target;
            var scene = RequireScene();
            for (int i = 0; i < MaxVisibilityChainDepth && owner.ParentId is { } parent &&
                scene.Objects.FirstOrDefault(o => o.Id == parent) is { } next; i++)
            {
                owner = next;
                if (owner.IsRigRoot) break;
            }
            if (!owner.IsRigRoot) target.IsRigRoot = true;
        }
        animation.ClipAsset = plan.Asset;
        animation.CurrentFrame = 0;
        animation.PlaybackTimeSeconds = 0;
        animation.Playing = false;
        if (component is null) target.Components.Add(SceneComponentTypes.CreateAnimation(animation));
        else SceneComponentTypes.WriteAnimation(component, animation);
        if (_animationPreviewRootId == target.Id) StopAnimationPreview();
        MarkSceneDocumentDirty();
    }

    private static void CreateActionAsset(string path, string json)
    {
        // 临时文件与新片段同目录。Move 不允许覆盖，避免预览后其他进程创建的同名文件被替换。
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileEditHistory.Suspend()) AtomicFile.WriteText(temp, json);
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
            if (ImGui.Checkbox(UiText.Get("按骨长缩放位移"), ref _actionScaleBones) |
                ImGui.Checkbox(UiText.Get("按人体部位匹配"), ref _actionHuman))
            {
                _actionPreview = null;
                _actionError = "";
            }
            if (_actionPreview is null && _actionError.Length == 0)
                _actionPreview = PlanActionReuse(source, animation, target, null, _actionScaleBones, _actionHuman);
            if (_actionPreview is { } preview)
            {
                ImGui.TextWrapped(_actionScaleBones
                    ? UiText.Get("根位移不变，网格子节点相对父级的位移按骨长缩放。")
                    : UiText.Get("首个位置键对齐目标当前位置，后续保留相对位移。"));
                if (preview.Copy.IkContacts.Count > 0)
                    ImGui.TextWrapped(UiText.Get("手脚接触区间") + " × " + preview.Copy.IkContacts.Count);
                foreach (var row in preview.Mapping)
                    ImGui.TextWrapped(row.SourcePath + " → " + row.TargetPath + " × " + row.Keys +
                        (row.LengthRatio == 1 ? "" : $"   ({row.LengthRatio:P1})"));
                ImGui.Separator();
                ImGui.TextWrapped(preview.Asset);
                if (preview.PreviousAsset.Length > 0)
                    ImGui.TextWrapped(UiText.Get("绑定后替换当前引用，保留原文件") + " · " + preview.PreviousAsset);
                var bind = ImGui.Button(UiText.Get("生成并绑定到目标"));
                if (bind || ClipButton(UiText.Get("仅生成新片段")))
                {
                    var plan = PlanActionReuse(source, animation, target, preview.Asset, _actionScaleBones, _actionHuman);
                    if (!plan.Mapping.SequenceEqual(preview.Mapping) || plan.PreviousAsset != preview.PreviousAsset ||
                        JsonSerializer.Serialize(plan.Copy) != JsonSerializer.Serialize(preview.Copy))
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

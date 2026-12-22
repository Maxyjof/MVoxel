using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _fullRadius = 5, _fullStride = 2, _fullFrom, _fullTo;
    private StableId? _fullOwner, _fullRoot;
    private string _fullSummary = "";

    private static EditorCommandEntry[] FullSkinCommands() =>
    [
        new("rig.fullSkin", UiText.Get("动画片段"), UiText.Get("全身蒙皮"),
            UiText.Get("按骨架自动分配每格最多四段权重，并烘焙体素快照。"),
            [.. TargetIdOrName, Param("rootId", "string", false, UiText.Get("驱动骨架根标识")),
                Param("rootName", "string", false, UiText.Get("驱动骨架根名称")),
                Param("op", "string", false, "bake | bind | get | paint | erase | clear"),
                Param("boneId", "string", false, "Child joint ID"),
                Param("boneName", "string", false, "Child joint name"),
                Param("center", "integer[3]", false, UiText.Get("笔刷中心的世界格坐标")),
                Param("brush", "integer", false, "0–12"),
                Param("weight", "number", false, "0–1"),
                Param("radius", "integer", false, UiText.Get("权重过渡宽度，1–64 格。")),
                Param("from", "integer", false, UiText.Get("起始帧")),
                Param("to", "integer", false, UiText.Get("末帧，0 表示片段末尾。")),
                Param("step", "integer", false, UiText.Get("每隔 1–30 帧采样一次，始终包含首尾。")),
                Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))])
    ];

    private object ExecuteFullSkin(JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "rig.fullSkin", "commandId", "id", "name", "rootId", "rootName",
            "radius", "from", "to", "step", "commit", "op", "boneId", "boneName", "center", "brush", "weight");
        SceneObject Find(string idKey, string nameKey)
        {
            if (args.TryGetProperty(idKey, out _))
            {
                if (args.TryGetProperty(nameKey, out _)) throw new ArgumentException(nameKey);
                return FindSceneObject(CellString(args, idKey), null) ?? throw new ArgumentException(idKey);
            }
            var name = CellString(args, nameKey);
            var found = RequireScene().Objects.Where(o => o.Name == name).Take(2).ToArray();
            if (found.Length > 1) throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
            return found.SingleOrDefault() ?? throw new ArgumentException(nameKey);
        }
        int Number(string key, int min, int max, int fallback) =>
            args.TryGetProperty(key, out var val) ? CellInteger(val, key, min, max) : fallback;
        var source = Find("id", "name");
        var saved = FullSkinBinding.Read(EnabledModel(source));
        var root = args.TryGetProperty("rootId", out _) || args.TryGetProperty("rootName", out _)
            ? Find("rootId", "rootName") : saved == null ? source :
            RequireScene().Objects.FirstOrDefault(o => o.Id == saved.Root) ?? throw new ArgumentException("rootId");
        var radius = Number("radius", 1, 64, saved?.Radius ?? 5);
        var commit = CellBoolean(args, "commit");
        var op = CellString(args, "op", "bake");
        if (op != "bake")
        {
            if (op is not ("get" or "bind" or "paint" or "erase" or "clear")) throw new ArgumentException("op");
            var bone = args.TryGetProperty("boneId", out _) || args.TryGetProperty("boneName", out _)
                ? Find("boneId", "boneName") : null;
            return ExecuteFullWeights(args, op, source, root, radius, bone, commit);
        }
        var plan = PrepareFullSkin(source, root, radius, Number("from", 0, 1000000, 0),
            Number("to", 0, 1000000, 0), Number("step", 1, 30, 2));
        if (commit) CommitClipCommand(() => BakeFullSkin(plan));
        return new { commit, rootId = root.Id.ToString(), targetId = commit ? plan.Target.Id.ToString() : null,
            targetName = plan.Target.Name, copy = plan.Copy, path = plan.Asset, cells = plan.Rest.OccupiedVoxelCount,
            joints = plan.Parts.Length, usedBones = plan.Weights.UsedBones, blendedCells = plan.Weights.BlendedCells,
            keys = plan.Frames.Length, from = plan.Frames[0], to = plan.Frames[^1], frameRate = plan.Clip.FrameRate,
            painted = plan.Painted, previousAsset = plan.Previous };
    });

    private sealed record FullSkinPlan(SceneObject[] Parts, int[] Parents, AnimationClip Clip, int[] Frames,
        FullSkin Weights, VoxelWorld Rest, SceneObject Target, bool Copy, GridTransform Basis, string Asset, string Previous, int Painted);

    private FullSkinPlan PrepareFullSkin(SceneObject source, SceneObject root, int radius, int from, int to, int step)
    {
        var project = RequireProject();
        if (_worldLoadFailed || _projectOperation.IsRunning || _voxelEditTargetId.HasValue || _skinPaintEnd.HasValue ||
            _voxelStage != null || _clipPlaying || _timelineWeatherPlaying || _activeExport != null)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        var component = root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        var driver = component is { Enabled: true } ? SceneComponentTypes.ReadAnimation(component) : null;
        if (!root.IsRigRoot || driver == null || driver.Recording || string.IsNullOrEmpty(driver.ClipAsset) ||
            LoadAnimationClip(driver.ClipAsset) is not { } clip)
            throw new InvalidOperationException(UiText.Get("请选择已绑定动画片段且停止录制的骨架根。"));
        if (to == 0) to = clip.LengthFrames;
        if (step is < 1 or > 30 || from < 0 || from >= to || to > clip.LengthFrames)
            throw new ArgumentException(UiText.Get("起始帧必须早于末帧且均在驱动片段内。"));
        int count = (to - from + step - 1) / step + 1;
        var state = PrepareFullWeights(source, root, radius);
        var target = state.Target;
        if (count > 241 || (long)count * state.Rest.OccupiedVoxelCount > 2000000)
            throw new InvalidOperationException(UiText.Get("最多 10 万格、241 个采样点，格数乘采样数不超过 200 万。请缩短范围或增大采样间隔。"));
        var existing = target.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        var animation = existing == null ? new AnimationComponentData() : SceneComponentTypes.ReadAnimation(existing);
        if (existing is { Enabled: false } || animation.Recording)
            throw new InvalidOperationException(UiText.Get("请启用目标动画组件并停止录制。"));
        var frames = Enumerable.Range(0, count).Select(i => Math.Min(from + i * step, to)).ToArray();
        var asset = Path.GetRelativePath(project.RootPath, NewClipPath(target)).Replace('\\', '/');
        return new(state.Parts, state.Parents, clip, frames, state.Weights, state.Rest, target,
            source == root, state.Basis, asset, animation.ClipAsset, state.Points.Count);
    }

    private FullWeightState PrepareFullWeights(SceneObject source, SceneObject root, int radius, bool reset = false)
    {
        if (!root.IsRigRoot) throw new ArgumentException("rootId");
        if (_worldLoadFailed || _projectOperation.IsRunning || _voxelEditTargetId.HasValue || _skinPaintEnd.HasValue ||
            _voxelStage != null || _clipPlaying || _timelineWeatherPlaying || _activeExport != null)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        var children = RequireScene().Objects.ToLookup(o => o.ParentId);
        var parts = new List<SceneObject> { root };
        var parents = new List<int> { -1 };
        var visited = new HashSet<StableId> { root.Id };
        for (var i = 0; i < parts.Count; ++i)
        {
            foreach (var part in children[parts[i].Id])
            {
                if (part.IsRigRoot || part.Transform.Mode != TransformMode.Grid || EnabledModel(part) == null ||
                    GetGeneratedVoxelComponent(part) != null || !visited.Add(part.Id)) continue;
                parts.Add(part);
                parents.Add(i);
            }
        }
        if (parts.Count is < 2 or > 128 || root.Transform.Mode != TransformMode.Grid || EnabledModel(root) == null)
            throw new InvalidOperationException(UiText.Get("骨架需要 2–128 个相连的网格部件。"));
        bool copy = source == root;
        if (!copy && visited.Contains(source.Id))
            throw new InvalidOperationException(UiText.Get("请使用独立单体模型，或直接选骨架根合并为新副本。"));
        if (!copy && source.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
        var target = source;
        var basis = source.Transform.Grid;
        VoxelWorld rest;
        if (copy)
        {
            rest = MergeSkinParts(parts, out var slots);
            if (!rest.TryGetBounds(out var low, out var high)) throw new InvalidOperationException(UiText.Get("模型为空，无法旋转"));
            // 重复烘焙时沿 +X 找到容得下整件静止模型的间隙，保留旧副本。
            var occupied = new List<(long Min, long Max)>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var obj in RequireScene().Objects)
            {
                names.Add(obj.Name);
                if (visited.Contains(obj.Id) || !_objectVoxels.TryGetWorld(obj.Id, out var world) ||
                    !world.TryGetBounds(out var a, out var b) || b.X <= high.X ||
                    b.Y < low.Y || a.Y > high.Y || b.Z < low.Z || a.Z > high.Z) continue;
                occupied.Add((a.X, b.X));
            }
            long start = checked(high.X + 9);
            foreach (var span in occupied.OrderBy(pair => pair.Min))
            {
                if (checked(start + (high.X - low.X) + 8) < span.Min) break;
                if (span.Max >= start - 8) start = checked(span.Max + 9);
            }
            var baseName = root.Name + " · " + UiText.Get("全身蒙皮");
            var uniqueName = baseName;
            for (int suffix = 2; names.Contains(uniqueName); suffix++) uniqueName = $"{baseName} {suffix}";
            basis = new GridTransform(root.Transform.Grid.Position, OrthogonalRotation.Identity);
            var pivot = basis.Position with { X = checked(basis.Position.X + (start - low.X)) };
            target = new SceneObject { Name = uniqueName,
                Transform = TransformComponent.FromGrid(basis with { Position = pivot }), LayerIndex = root.LayerIndex };
            var model = SceneComponentTypes.CreateVoxelModel("", rest.OccupiedVoxelCount, UiText.Get("全身蒙皮"), target.Name);
            SceneComponentTypes.WriteVoxelModel(model, SceneComponentTypes.ReadVoxelModel(model) with { MaterialSlots = slots });
            target.Components.Add(model);
        }
        else
        {
            if (source.Transform.Mode != TransformMode.Grid || EnabledModel(source) == null ||
                GetGeneratedVoxelComponent(source) != null || VoxelModifiers.Read(source).Length != 0)
                throw new InvalidOperationException(UiText.Get("请使用没有修改器的普通网格模型。"));
            rest = IkWorld(source);
        }
        if (rest.OccupiedVoxelCount > 100000)
            throw new InvalidOperationException(UiText.Get("最多 10 万格、241 个采样点，格数乘采样数不超过 200 万。请缩短范围或增大采样间隔。"));
        var weights = new FullSkin(rest, parts.Select(o => o.Transform.Grid.Position).ToArray(), parents.ToArray(), radius);
        var state = new FullWeightState(source, parts.ToArray(), parents.ToArray(), weights, rest, target, basis, radius);
        if (!reset) state.Restore(FullSkinBinding.Read(EnabledModel(source)));
        return state;
    }

    // 材质槽是部件局部编号，同号异材质要显式拒绝，避免合并后静默换色。
    private VoxelWorld MergeSkinParts(List<SceneObject> parts, out MaterialSlotBinding[] bindings)
    {
        var used = new Dictionary<ushort, string>();
        var rest = new VoxelWorld();
        var writer = rest.CreateBulkWriter();
        long total = 0;
        foreach (var part in parts)
        {
            if (VoxelModifiers.Read(part).Length != 0 || GetGeneratedVoxelComponent(part) != null)
                throw new InvalidOperationException(UiText.Get("请使用没有修改器的普通网格模型。"));
            var world = IkWorld(part);
            total += world.OccupiedVoxelCount;
            if (total > 100000) throw new InvalidOperationException(UiText.Get("合并前各部件合计最多 10 万格。"));
            var slots = (SceneComponentTypes.ReadVoxelModel(EnabledModel(part)!).MaterialSlots ?? [])
                .ToDictionary(b => b.Slot, b => b.MaterialAsset);
            foreach (var (point, value) in world.EnumerateOccupied())
            {
                var slot = value.MaterialSlot;
                var asset = slots.GetValueOrDefault(slot) ?? "";
                if (used.TryGetValue(slot, out var previous) && previous != asset)
                    throw new InvalidOperationException(UiText.Get("不同部件共用同一槽号但材质不同，请先统一材质槽。"));
                used[slot] = asset;
                writer.Set(point, value);
            }
        }
        bindings = used.Where(p => p.Value.Length != 0).Select(p => new MaterialSlotBinding(p.Key, p.Value)).ToArray();
        return rest;
    }

    private void BakeFullSkin(FullSkinPlan plan)
    {
        var folder = RequireProject().RootPath;
        var target = plan.Target;
        var root = plan.Parts[0];
        var scene = RequireScene();
        var children = scene.Objects.ToLookup(o => o.ParentId);
        var index = AnimationSampling.Tracks(plan.Clip);
        var parts = plan.Parts;
        var tracks = parts.Select(part => index.ForTarget(root.Id, part.Id)).ToArray();
        var positions = tracks.Select(list => list.FirstOrDefault(t => t.Parameter == "Position")).ToArray();
        var rotations = tracks.Select(list => list.FirstOrDefault(t => t.Parameter == "GridRotation")).ToArray();
        var clip = new AnimationClip { Name = Path.GetFileName(plan.Asset)[..^ClipExtension.Length],
            RootObjectId = target.Id.ToString(), FrameRate = plan.Clip.FrameRate,
            LengthFrames = plan.Frames[^1] - plan.Frames[0] };
        var shifted = plan.Copy ? PlaceIkPart(plan.Rest, target.Transform.Grid.Position - plan.Basis.Position) : null;
        if (shifted != null) EmbeddedVoxelData.Write(EnabledModel(target)!, shifted);
        var pose = new VoxelCoord64[parts.Length];
        var spin = new Quaternion[parts.Length];
        var inherited = new VoxelCoord64[parts.Length];
        var keyedParent = new ContactPose?[parts.Length];
        try
        {
            foreach (var frame in plan.Frames)
            {
                var contacts = ActiveContacts(root, plan.Clip, frame, index, children);
                // 使用与动画预览相同的世界位置轨和接触解，不逐帧重采样分件模型。
                for (int i = 0; i < parts.Length; i++)
                {
                    var part = parts[i];
                    var grid = part.Transform.Grid;
                    var lockPose = contacts?.GetValueOrDefault(part.Id);
                    inherited[i] = i == 0 ? default : inherited[plan.Parents[i]];
                    keyedParent[i] = i == 0 ? null : keyedParent[plan.Parents[i]];
                    if (lockPose != null)
                    {
                        pose[i] = part == lockPose.Chain.Upper ? lockPose.Root :
                            part == lockPose.Chain.Lower ? lockPose.Pose.Joint : lockPose.Anchor;
                        keyedParent[i] = lockPose.Keyed && part == lockPose.Chain.End ? lockPose : null;
                        inherited[i] = part == lockPose.Chain.End ? lockPose.Anchor - lockPose.OriginalTip : default;
                    }
                    else
                    {
                        if (positions[i] != null && keyedParent[i] == null) inherited[i] = default;
                        var shift = positions[i] != null ? keyedParent[i]?.TrackedDelta ?? default : inherited[i];
                        pose[i] = TwoBoneIk.Offset(positions[i]?.SampleGridPosition(frame) ?? grid.Position,
                            TwoBoneIk.Difference(shift, default));
                    }
                    spin[i] = Quaternion.Identity;
                    if (rotations[i] is not { } rotation) continue;
                    var orientation = ReadAnimationGridRotation(rotation.Sample(lockPose?.Range.From ?? frame))
                        ?? throw new ArgumentException("GridRotation");
                    var r = orientation.Compose(grid.Rotation.Inverse());
                    spin[i] = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                        r.M00, r.M10, r.M20, 0, r.M01, r.M11, r.M21, 0, r.M02, r.M12, r.M22, 0, 0, 0, 0, 1)));
                }
                var result = plan.Weights.Deform(pose, spin);
                if (result.TryGetBounds(out var min, out var max))
                {
                    MapCell(MapCell(min, plan.Basis, true), target.Transform.Grid, false);
                    MapCell(MapCell(max, plan.Basis, true), target.Transform.Grid, false);
                }
                var key = WriteVoxelSnapshot(result, frame - plan.Frames[0], true, plan.Basis);
                key.ObjectId = clip.RootObjectId;
                clip.Keyframes.Add(key);
            }
            SaveActionCopy(new ActionPlan(clip, plan.Asset, [], plan.Previous), target, true);
        }
        catch
        {
            foreach (var key in clip.Keyframes) FileEditHistory.Delete(Path.Combine(folder, key.SnapshotAsset));
            throw;
        }
        if (shifted != null)
        {
            scene.Objects.Add(target);
            _objectVoxels.AssignWorld(target.Id, shifted);
            RebuildObjectVoxelWorld();
            MarkSceneDocumentDirty();
            SetSingleSceneSelection(target.Id);
            _revealHierarchySelection = target.Id;
        }
        var component = target.Components.First(SceneComponentTypes.IsAnimation);
        var animation = SceneComponentTypes.ReadAnimation(component);
        animation.Loop = false;
        animation.Speed = 1;
        SceneComponentTypes.WriteAnimation(component, animation);
        FocusCommandClip(target, animation);
        SetStatus(UiText.Format($"动画片段：{plan.Asset}"));
    }

    private void DrawFullSkin(SceneObject source)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("全身蒙皮")))
        {
            if (_fullPaint?.Source == source) { _fullPaint = null; _fullStroke = null; }
            return;
        }
        var scene = RequireScene();
        ImGui.PushID("FullSkin");
        try
        {
            if (source.Id != _fullOwner)
            {
                var saved = FullSkinBinding.Read(EnabledModel(source));
                _fullOwner = source.Id;
                _fullRoot = saved?.Root ?? (source.IsRigRoot ? source.Id : null);
                _fullRadius = saved?.Radius ?? 5;
                _fullSummary = "";
                _fullFrom = _fullTo = 0;
            }
            var root = scene.Objects.FirstOrDefault(o => o.Id == _fullRoot && o.IsRigRoot);
            BeginInspectorField(UiText.Get("驱动骨架"), UiText.Get("请选择已绑定动画片段且停止录制的骨架根。"));
            if (ImGui.BeginCombo("##Root", root?.Name ?? UiText.Get("无")))
            {
                foreach (var part in scene.Objects)
                {
                    if (!part.IsRigRoot) continue;
                    if (!ImGui.Selectable($"{part.Name} · {part.Id.ToString()[..8]}##{part.Id}", root == part)) continue;
                    root = part;
                    _fullRoot = part.Id;
                    _fullSummary = "";
                }
                ImGui.EndCombo();
            }
            if (root == null)
            {
                ImGui.TextWrapped(UiText.Get("请选择已绑定动画片段且停止录制的骨架根。"));
                return;
            }
            ImGui.TextWrapped(root == source ? UiText.Get("合并分件并在右侧创建独立副本，保留原角色。") :
                UiText.Get("请将单体模型对齐骨架。烘焙替换目标动画绑定，原文件保留。"));
            var before = (_fullRadius, _fullFrom, _fullTo, _fullStride);
            InspectorSliderIntField(UiText.Get("过渡半径"), UiText.Get("权重过渡宽度，1–64 格。"), ref _fullRadius, 1, 64);
            DrawFullWeights(source, root);
            BeginInspectorField(UiText.Get("起始帧"), UiText.Get("起始帧必须早于末帧且均在驱动片段内。"));
            ExpressionInput.Int("##First", ref _fullFrom);
            BeginInspectorField(UiText.Get("末帧"), UiText.Get("末帧，0 表示片段末尾。"));
            ExpressionInput.Int("##Last", ref _fullTo);
            InspectorSliderIntField(UiText.Get("采样间隔"), UiText.Get("每隔 1–30 帧采样一次，始终包含首尾。"), ref _fullStride, 1, 30);
            if (before != (_fullRadius, _fullFrom, _fullTo, _fullStride)) _fullSummary = "";
            var preview = ImGui.Button(UiText.English ? "Check weights" : "检查权重");
            var commit = ImGui.Button(UiText.Get("烘焙并绑定新片段"));
            if (preview || commit)
            {
                var plan = PrepareFullSkin(source, root, _fullRadius, _fullFrom, _fullTo, _fullStride);
                _fullSummary = $"{UiText.Get("影响骨段")} {plan.Weights.UsedBones} · {UiText.Get("混合体素")} {plan.Weights.BlendedCells:N0} · {UiText.Get("采样点")} {plan.Frames.Length}";
                if (commit) { _fullPaint = null; BakeFullSkin(plan); }
            }
            if (_fullSummary.Length > 0) ImGui.TextWrapped(_fullSummary);
        }
        catch (Exception ex) when (AnimationEditError(ex)) { _fullSummary = ex.Message; SetStatus(ex.Message); ImGui.TextWrapped(ex.Message); }
        finally { ImGui.PopID(); }
    }
}

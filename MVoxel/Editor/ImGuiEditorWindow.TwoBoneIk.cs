using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private sealed record IkChain(SceneObject Upper, SceneObject Lower, SceneObject End)
    {
        public VoxelCoord64 Root => Upper.Transform.Grid.Position;
        public VoxelCoord64 Joint => Lower.Transform.Grid.Position;
        public VoxelCoord64 Tip => End.Transform.Grid.Position;
        public TwoBoneBinding? Binding => End.IkBinding is { } b && b.UpperId == Upper.Id &&
            b.LowerId == Lower.Id ? b : null;
    }

    private IkChain? FindIkChain(SceneObject end)
    {
        static bool Model(SceneObject item) => item.Transform.Mode == TransformMode.Grid &&
            item.Components.Any(c => c.Enabled && SceneComponentTypes.IsVoxelModel(c)) &&
            GetGeneratedVoxelComponent(item) is null;
        if (_sceneDocument is not { } scene || end.ParentId is not { } parent || !Model(end)) return null;
        var lower = scene.Objects.FirstOrDefault(o => o.Id == parent);
        if (lower?.ParentId is not { } root || !Model(lower)) return null;
        var upper = scene.Objects.FirstOrDefault(o => o.Id == root);
        return upper is not null && Model(upper) ? new(upper, lower, end) : null;
    }

    private VoxelWorld IkWorld(SceneObject item)
    {
        if (!_objectVoxels.TryGetWorld(item.Id, out var world) || world.OccupiedVoxelCount == 0)
            throw new InvalidOperationException(UiText.Format($"关节模型为空或未加载：{item.Name}"));
        return world;
    }

    // 中心和关节均以体素中心为参考，半格项在两者相减时抵消。
    private static Vec IkCenter(VoxelWorld world, VoxelCoord64 pivot)
    {
        if (!world.TryGetBounds(out var min, out var max))
            throw new InvalidOperationException(UiText.Get("模型为空，无法旋转"));
        return (TwoBoneIk.Difference(min, pivot) + TwoBoneIk.Difference(max, pivot)) * .5;
    }

    private TwoBoneBinding BindIk(IkChain chain, bool rebind)
    {
        if (!rebind && chain.Binding is { } existing) return existing;
        static VoxelCoord64 Relative(VoxelCoord64 to, VoxelCoord64 from) =>
            new(checked(to.X - from.X), checked(to.Y - from.Y), checked(to.Z - from.Z));
        static Double3 Center(Vec v) => new(v.X, v.Y, v.Z);
        static Double3 Angles(Vector3 v) => new(v.X, v.Y, v.Z);
        return new(chain.Upper.Id, chain.Lower.Id, Relative(chain.Joint, chain.Root), Relative(chain.Tip, chain.Joint),
            Angles(ReadModelRotation(chain.Upper)), Angles(ReadModelRotation(chain.Lower)),
            Center(IkCenter(IkWorld(chain.Upper), chain.Root)), Center(IkCenter(IkWorld(chain.Lower), chain.Joint)));
    }

    // 防止大坐标位移越过 Int64 边界时体素在另一侧回绕。
    private static VoxelWorld PlaceIkPart(VoxelWorld world, VoxelCoord64 offset)
    {
        if (!world.TryGetBounds(out var min, out var max))
            throw new InvalidOperationException(UiText.Get("模型为空，无法旋转"));
        static void Check(VoxelCoord64 p, VoxelCoord64 delta)
        {
            _ = checked(p.X + delta.X);
            _ = checked(p.Y + delta.Y);
            _ = checked(p.Z + delta.Z);
        }
        Check(min, offset);
        Check(max, offset);
        return ModelScaleRule.Translate(world, offset);
    }

    private void ApplyIk(IkChain chain, TwoBoneBinding binding, TwoBoneIk.Pose pose)
    {
        EnsureCellCommitReady();
        if (_worldLoadFailed || _projectOperation.IsRunning || _voxelEditTargetId.HasValue ||
            _clipPlaying || _timelineWeatherPlaying || _activeExport is not null)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        var scene = RequireScene();
        var objects = scene.Objects.ToDictionary(o => o.Id);
        var parts = ModelDescendants(chain.Upper);
        parts.Add(chain.Upper);
        foreach (var part in parts)
        {
            if (part.Locked || !scene.IsLayerVisible(part.LayerIndex) || !IsSceneObjectAncestorsVisible(part, objects) ||
                !part.Components.First(SceneComponentTypes.IsVoxelModel).Enabled || GetGeneratedVoxelComponent(part) is not null)
                throw new InvalidOperationException(UiText.Format($"请检查部件锁定、可见性和模型组件：{part.Name}"));
            IkWorld(part);
        }

        static Quaternion Rotation(Double3 degrees, Quaternion delta) => Quaternion.Normalize(delta *
            RotationFromDegrees(new Vector3((float)degrees.X, (float)degrees.Y, (float)degrees.Z)));
        static Vec Center(Double3 c) => new(c.X, c.Y, c.Z);
        var upper = Rotation(binding.UpperRotation, pose.UpperDelta);
        var lower = Rotation(binding.LowerRotation, pose.LowerDelta);
        var upperDelta = Quaternion.Normalize(upper * Quaternion.Inverse(RotationFromDegrees(ReadModelRotation(chain.Upper))));
        var lowerDelta = Quaternion.Normalize(lower * Quaternion.Inverse(RotationFromDegrees(ReadModelRotation(chain.Lower))));
        var lowerIds = ModelDescendants(chain.Lower).Select(o => o.Id).ToHashSet();
        var endIds = ModelDescendants(chain.End).Select(o => o.Id).ToHashSet();
        endIds.Add(chain.End.Id);

        // 同一模型只重采样一次。先算出整棵子树，每个部件都成功后才改动场景。
        var edits = new List<RotationEdit>(parts.Count);
        foreach (var part in parts)
        {
            var current = IkWorld(part);
            current.TryGetBounds(out var origin, out _);
            var component = part.Components.First(SceneComponentTypes.IsVoxelModel);
            var data = SceneComponentTypes.ReadVoxelModel(component);
            var old = part.Transform.Grid.Position;
            var position = old;
            Quaternion rotation;
            Vec center;
            if (part == chain.Upper)
            {
                rotation = upper;
                center = TwoBoneIk.Rotate(Center(binding.UpperCenter), pose.UpperDelta);
            }
            else if (part == chain.Lower)
            {
                position = pose.Joint;
                rotation = lower;
                center = TwoBoneIk.Rotate(Center(binding.LowerCenter), pose.LowerDelta);
            }
            else if (endIds.Contains(part.Id))
            {
                // 手掌或脚掌保持世界朝向，连同其附件平移到目标点。
                var offset = TwoBoneIk.Difference(pose.End, chain.Tip);
                if (offset == Vec.Zero) continue;
                position = TwoBoneIk.Offset(old, offset);
                var translated = PlaceIkPart(current, TwoBoneIk.Offset(default, offset));
                edits.Add(new(part, translated, position, data with
                {
                    Model = string.Empty, SourceSegment = string.Empty, SourceOrigin = null,
                    VoxelCount = translated.OccupiedVoxelCount
                }));
                continue;
            }
            else
            {
                var onLower = lowerIds.Contains(part.Id);
                var delta = onLower ? lowerDelta : upperDelta;
                var local = TwoBoneIk.Difference(old, onLower ? chain.Joint : chain.Root);
                position = TwoBoneIk.Offset(onLower ? pose.Joint : chain.Root, TwoBoneIk.Rotate(local, delta));
                rotation = Quaternion.Normalize(delta * RotationFromDegrees(ReadModelRotation(part)));
                center = TwoBoneIk.Rotate(IkCenter(current, old), delta);
            }
            var source = PrepareRotationSource(part, component, origin, current)
                ?? throw new InvalidOperationException(UiText.Get("无法读取旋转基准。"));
            VoxelWorld world;
            if (SkinRadius(chain) > 0 && (part == chain.Upper || part == chain.Lower))
                world = DeformRestPart(chain, binding, pose, source, part == chain.Lower);
            else
            {
                if (!ModelRotationRule.TryResample(ModelScaleRule.ToLocal(source), rotation, default, out world, out var error))
                    throw new InvalidOperationException(error);
                var anchor = TwoBoneIk.Offset(position, center - IkCenter(world, default));
                world = PlaceIkPart(world, anchor);
            }
            var degrees = ToEulerDegrees(rotation);
            edits.Add(new(part, world, position, data with
            {
                Model = string.Empty, SourceSegment = string.Empty, SourceOrigin = null,
                VoxelCount = world.OccupiedVoxelCount, RotationX = degrees.X, RotationY = degrees.Y, RotationZ = degrees.Z
            }));
        }
        _deferRotationRebuild = true;
        try
        {
            foreach (var edit in edits)
                ReplaceObjectVoxels(edit.Item, edit.World, edit.Position, modelAfter: edit.Model);
            chain.End.IkBinding = binding;
        }
        finally { _deferRotationRebuild = false; }
        MarkSceneDocumentDirty();
        RebuildObjectVoxelWorld();
        ResetAfterVoxelTransform();
    }

    // 始终从编辑场景的体素和关节求相对旋转。逐帧跳转与顺序播放不会累积格点误差。
    private static ContactPose SolveKeyedPose(SceneObject owner, IkChain chain, AnimationSampling.Index tracks,
        double frame, IReadOnlyDictionary<StableId, SceneObject> objects, VoxelCoord64 target, VoxelCoord64 pole)
    {
        var root = chain.Root;
        var parent = chain.Upper;
        for (int i = 0; i < objects.Count; i++)
        {
            var track = tracks.ForTarget(owner.Id, parent.Id).FirstOrDefault(t => t.Parameter == "Position");
            if (track is not null)
            {
                var position = track.SampleGridPosition(frame);
                root = parent == chain.Upper ? position :
                    TwoBoneIk.Offset(root, TwoBoneIk.Difference(position, parent.Transform.Grid.Position));
                break;
            }
            if (parent == owner || parent.ParentId is not { } id || !objects.TryGetValue(id, out var next) ||
                next.Transform.Mode != TransformMode.Grid) break;
            parent = next;
        }
        static VoxelCoord64 Delta(VoxelCoord64 to, VoxelCoord64 from) =>
            new(checked(to.X - from.X), checked(to.Y - from.Y), checked(to.Z - from.Z));
        var binding = new TwoBoneBinding(chain.Upper.Id, chain.Lower.Id,
            Delta(chain.Joint, chain.Root), Delta(chain.Tip, chain.Joint), default, default, default, default);
        var pose = TwoBoneIk.Solve(binding, root, target, pole);
        var range = new IkContact(chain.Upper.Id, chain.Lower.Id, chain.End.Id, (int)frame, (int)frame, pole);
        var animatedTip = tracks.ForTarget(owner.Id, chain.End.Id)
            .FirstOrDefault(t => t.Parameter == "Position")?.SampleGridPosition(frame) ?? chain.Tip;
        return new(range, chain, root, pose.End, pose, chain.Tip, true, Delta(pose.End, animatedTip));
    }

    private (ContactPose Pose, int Frame) KeyIk(IkChain chain, VoxelCoord64 target, VoxelCoord64 pole,
        int? requested, bool commit, bool automation)
    {
        var (owner, animation, clip) = ContactClip(chain) ??
            throw new InvalidOperationException(UiText.Get("请先给上段或其祖先绑定动画片段。"));
        var frame = requested ?? AnimationEditFrame(owner, animation);
        if (frame < 0 || frame > clip.LengthFrames)
            throw new ArgumentException(UiText.Get("目标帧超出片段范围，请先延长片段。"));
        if (animation.Recording) throw new InvalidOperationException(UiText.Get("停止录制后再插入 IK 关键帧。"));
        if (owner.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
        CheckSkinEdit(chain);
        if (_worldLoadFailed || _projectOperation.IsRunning || _voxelEditTargetId.HasValue || _skinPaintEnd.HasValue ||
            _clipPlaying || _timelineWeatherPlaying || _activeExport is not null)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        var index = AnimationSampling.Tracks(clip);
        var objects = EnumerateAnimationObjects(owner).ToDictionary(o => o.Id);
        bool Shared(StableId id) => id == chain.Upper.Id || id == chain.Lower.Id || id == chain.End.Id;
        if (clip.IkContacts.Any(c => frame >= c.From && frame <= c.To &&
            (Shared(c.Upper) || Shared(c.Lower) || Shared(c.End))))
            throw new InvalidOperationException(UiText.Get("当前帧已锁定关节，请先移除接触区间。"));
        if (clip.DynamicsLinks is { Count: > 0 } ||
            index.IkEnds.Any(id => id != chain.End.Id && objects.TryGetValue(id, out var other) &&
                FindIkChain(other) is { } c && (Shared(c.Upper.Id) || Shared(c.Lower.Id) || Shared(c.End.Id))) ||
            new[] { chain.Upper, chain.Lower, chain.End }.Any(item =>
                index.ForTarget(owner.Id, item.Id).Any(t => t.Parameter is "VoxelData" or "GridRotation" or "Scale")))
            throw new InvalidOperationException(UiText.Get("IK 关节与其他骨链或变形轨道冲突。"));
        var pose = SolveKeyedPose(owner, chain, index, frame, objects, target, pole);
        if (!commit) return (pose, frame);
        EnsureCellCommitReady();
        var path = ResolveAnimationAssetPath(RequireProject().RootPath, animation.ClipAsset);
        if (!ReferenceEquals(LoadAnimationClip(animation.ClipAsset), clip))
            throw new InvalidOperationException(UiText.Get("关键帧已变化，请重新选择。"));
        var copy = JsonSerializer.Deserialize<AnimationClip>(JsonSerializer.SerializeToUtf8Bytes(clip))!;
        if (string.IsNullOrWhiteSpace(copy.RootObjectId)) copy.RootObjectId = owner.Id.ToString();
        void Add(string parameter, VoxelCoord64 p, int at) => UpsertAnimationKey(copy, new()
        {
            Frame = at, ObjectId = chain.End.Id.ToString(), ComponentType = "IK", Parameter = parameter,
            Values = [p.X, p.Y, p.Z], GridPosition = [p.X, p.Y, p.Z]
        });
        if (frame > 0 && !index.IkEnds.Contains(chain.End.Id))
        {
            Add("IkTarget", chain.Tip, 0);
            Add("IkPole", chain.Joint, 0);
        }
        Add("IkTarget", target, frame);
        Add("IkPole", pole, frame);
        void Save() => SaveAnimationAsset(path, copy);
        if (automation) CommitClipCommand(Save);
        else Save();
        _animationClips.Remove(path);
        _timelinePreviewSignature = string.Empty;
        SetStatus(UiText.Get("已插入 IK 关键帧"));
        return (pose, frame);
    }

    private static EditorCommandEntry[] TwoBoneIkCommands() =>
    [
        .. ContactCommands(),
        .. SkinPaintCommands(),
        new("rig.skin", UiText.Get("动画片段"), UiText.Get("两骨柔性蒙皮"), UiText.Get("按中间关节距离混合两段，半径为零时保持刚性"),
        [.. TargetIdOrName, Param("radius", "integer", false, "0–64"),
            Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))]),
        new("rig.display", UiText.Get("动画片段"), UiText.Get("显示骨骼"), UiText.Get("指定末端模型，切换场景中的骨骼显示"),
        [.. TargetIdOrName, Param("enabled", "boolean", false, UiText.Get("显示骨骼"))]),
        new("rig.inspect", UiText.Get("动画片段"), UiText.Get("读取两节骨骼"), UiText.Get("指定末端模型，读取上两级关节与绑定长度"),
            [.. TargetIdOrName, Param("frame", "integer", false, UiText.Get("目标帧"))]),
        new("rig.solve", UiText.Get("动画片段"), UiText.Get("两节 IK 摆姿"), UiText.Get("指定末端模型，按世界格坐标求解肘部或膝盖位置"),
        [
            .. TargetIdOrName,
            Param("target", "integer[3]", true, UiText.Get("手或脚的目标位置")),
            Param("pole", "integer[3]", false, UiText.Get("关节弯向的参考点，默认使用当前中间关节")),
            Param("rebind", "boolean", false, UiText.Get("用当前姿势重新绑定")),
            Param("keyframe", "boolean", false, UiText.Get("插入 IK 关键帧")),
            Param("frame", "integer", false, UiText.Get("目标帧")),
            Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))
        ])
    ];

    private object ExecuteTwoBoneIk(string id, JsonElement args) => RunOnUi(() =>
    {
        RequireProject();
        var scene = RequireScene();
        var entry = CommandTable.First(c => c.Id == id);
        RequireAutomationArguments(args, id, [..entry.Parameters.Select(p => p.Name), "commandId"]);
        if (!args.TryGetProperty("id", out _))
        {
            var name = CellString(args, "name");
            if (scene.Objects.Count(o => o.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        }
        else CellString(args, "id");
        var chain = FindIkChain(RequireObject(args)) ??
            throw new InvalidOperationException(UiText.Get("请选中连续三级网格模型的末端。"));
        if (id == "rig.paint") return ExecuteSkinPaint(chain, args);
        if (id == "rig.skin") return ExecuteSkin(chain, args);
        if (id == "rig.display")
        {
            if (args.TryGetProperty("enabled", out _)) _showRig = CellBoolean(args, "enabled");
            return new { enabled = _showRig, selected = _selectedSceneObjectId == chain.End.Id };
        }
        if (id is "rig.contacts" or "rig.contact") return ExecuteContactCommand(chain, id, args);
        int? at = args.TryGetProperty("frame", out var f) ? CellInteger(f, "frame", 0, 1_000_000) : null;
        if (id == "rig.inspect" && at is { } sample)
        {
            var (owner, animation, clip) = ContactClip(chain) ??
                throw new InvalidOperationException(UiText.Get("请先给上段或其祖先绑定动画片段。"));
            if (sample > clip.LengthFrames) throw new ArgumentOutOfRangeException("frame");
            var active = ActiveContacts(owner, clip, sample, AnimationSampling.Tracks(clip), null)?.GetValueOrDefault(chain.End.Id);
            if (active?.Chain.End != chain.End) active = null;
            return new { frame = sample, path = animation.ClipAsset, keyed = active?.Keyed == true,
                locked = active?.Keyed == false, root = active == null ? null : CellArray(active.Root),
                joint = active == null ? null : CellArray(active.Pose.Joint), end = active == null ? null : CellArray(active.Anchor),
                clamped = active?.Pose.Clamped };
        }
        var binding = BindIk(chain, CellBoolean(args, "rebind"));
        var lengths = new[] { TwoBoneIk.Difference(binding.UpperVector, default).Length,
            TwoBoneIk.Difference(binding.LowerVector, default).Length };
        if (id == "rig.inspect")
            return new { upperId = chain.Upper.Id.ToString(), lowerId = chain.Lower.Id.ToString(),
                endId = chain.End.Id.ToString(), root = CellArray(chain.Root), joint = CellArray(chain.Joint),
                end = CellArray(chain.Tip), bound = chain.Binding is not null, lengths };
        if (!args.TryGetProperty("target", out var targetValue)) throw new ArgumentException("target");
        var target = CellPoint(targetValue);
        var pole = args.TryGetProperty("pole", out var hint) ? CellPoint(hint) : chain.Joint;
        var commit = CellBoolean(args, "commit");
        if (CellBoolean(args, "keyframe"))
        {
            if (CellBoolean(args, "rebind")) throw new ArgumentException("keyframe + rebind");
            var (result, frame) = KeyIk(chain, target, pole, at, commit, true);
            return new { root = CellArray(result.Root), joint = CellArray(result.Pose.Joint), end = CellArray(result.Anchor),
                clamped = result.Pose.Clamped, keyframe = true, frame, commit };
        }
        if (at.HasValue) throw new ArgumentException("frame requires keyframe=true");
        var pose = TwoBoneIk.Solve(binding, chain.Root, target, pole);
        if (commit) CommitClipCommand(() => ApplyIk(chain, binding, pose));
        return new { root = CellArray(chain.Root), joint = CellArray(pose.Joint), end = CellArray(pose.End),
            clamped = pose.Clamped, lengths, commit };
    });

    private StableId? _ikEndId;
    private readonly double[] _ikGoal = new double[3];
    private readonly double[] _ikPole = new double[3];
    private bool _ikRebind;

    private void DrawTwoBoneIk(IkChain chain)
    {
        var item = chain.End;
        _ikInspectorFrame = ImGui.GetFrameCount();
        try
        {
            DrawChainSummary(chain);
            static VoxelCoord64 Point(double[] p) => new(checked((long)p[0]), checked((long)p[1]), checked((long)p[2]));
            void SetFields(VoxelCoord64 end, VoxelCoord64 pole)
            {
                (_ikGoal[0], _ikGoal[1], _ikGoal[2]) = (end.X, end.Y, end.Z);
                (_ikPole[0], _ikPole[1], _ikPole[2]) = (pole.X, pole.Y, pole.Z);
            }
            if (ImGui.Button(UiText.Get("读取当前姿势")) || _ikEndId != item.Id)
            {
                _ikEndId = item.Id;
                _contactClip = null;
                _ikRebind = false;
                SetFields(chain.Tip, chain.Joint);
                if (ContactClip(chain) is { } ctx)
                {
                    var frame = AnimationEditFrame(ctx.Root, ctx.Animation);
                    var channels = AnimationSampling.Tracks(ctx.Clip).ForTarget(ctx.Root.Id, item.Id);
                    if (channels.FirstOrDefault(t => t.Parameter == "IkTarget") is { } goal && frame >= goal.Keys[0].Frame)
                        SetFields(goal.SampleGridPosition(frame),
                            channels.FirstOrDefault(t => t.Parameter == "IkPole")?.SampleGridPosition(frame) ?? chain.Joint);
                }
            }
            if (chain.Binding != null) SameLineIfFits(UiText.Get("恢复绑定姿势"));
            if (chain.Binding is { } rest && ImGui.Button(UiText.Get("恢复绑定姿势")))
            {
                var joint = TwoBoneIk.Offset(chain.Root, TwoBoneIk.Difference(rest.UpperVector, default));
                SetFields(TwoBoneIk.Offset(joint, TwoBoneIk.Difference(rest.LowerVector, default)), joint);
                _ikRebind = false;
            }
            DrawTransformRow(UiText.Get("目标"), _ikGoal, 1, 12, (axis, value) => _ikGoal[axis] = Math.Round(value),
                UiText.Get("手或脚的目标位置"));
            DrawTransformRow(UiText.Get("弯向"), _ikPole, 1, 12, (axis, value) => _ikPole[axis] = Math.Round(value),
                UiText.Get("关节弯向的参考点，默认使用当前中间关节"));
            if (chain.Binding is not null) ImGui.Checkbox(UiText.Get("用当前姿势重新绑定"), ref _ikRebind);
            if (chain.Binding != null) SameLineIfFits(UiText.Get("翻转弯向"));
            var binding = BindIk(chain, _ikRebind);
            if (ImGui.Button(UiText.Get("翻转弯向")))
            {
                var target = Point(_ikGoal);
                var bend = TwoBoneIk.Difference(Point(_ikPole), chain.Root);
                var axis = TwoBoneIk.Difference(target, chain.Root);
                if (axis.LengthSquared > 0)
                {
                    axis = axis.Normalized();
                    bend -= axis * Vec.Dot(axis, bend);
                    if (bend.LengthSquared < 1e-12)
                    {
                        bend = TwoBoneIk.Difference(binding.UpperVector, default);
                        bend -= axis * Vec.Dot(axis, bend);
                        if (bend.LengthSquared < 1e-12)
                        {
                            bend = Math.Abs(axis.Y) < .9 ? Vec.UnitY : Vec.UnitX;
                            bend -= axis * Vec.Dot(axis, bend);
                        }
                    }
                }
                if (bend.LengthSquared > 0)
                    SetFields(target, TwoBoneIk.Offset(chain.Root, -bend.Normalized() * Math.Max(16, bend.Length)));
            }
            var pose = TwoBoneIk.Solve(binding, chain.Root, Point(_ikGoal), Point(_ikPole));
            ImGui.TextWrapped(UiText.Format($"关节 ({pose.Joint.X}, {pose.Joint.Y}, {pose.Joint.Z}) · 末端 ({pose.End.X}, {pose.End.Y}, {pose.End.Z})"));
            if (pose.Clamped) ImGui.TextWrapped(UiText.Get("目标超出可达范围，将停在最近位置。"));
            if (ImGui.Button(UiText.Get("应用姿势")))
            {
                ApplyIk(chain, binding, pose);
                _ikRebind = false;
                SetStatus(UiText.Get("已应用两节 IK 姿势"));
            }
            if (!_ikRebind && ContactClip(chain) is { } context)
            {
                var frame = AnimationEditFrame(context.Root, context.Animation);
                var keyLabel = UiText.Get("插入 IK 关键帧") + $" · {frame}";
                SameLineIfFits(keyLabel);
                if (ImGui.Button(keyLabel + "###ik-key"))
                    KeyIk(chain, Point(_ikGoal), Point(_ikPole), frame, true, false);
                ImGui.TextWrapped(context.Animation.ClipAsset);
            }
            DrawContactRanges(chain);
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            ImGui.TextWrapped(ex.Message);
        }
    }
}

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

    private static EditorCommandEntry[] TwoBoneIkCommands() =>
    [
        .. ContactCommands(),
        .. SkinPaintCommands(),
        new("rig.skin", UiText.Get("动画片段"), UiText.Get("两骨柔性蒙皮"), UiText.Get("按中间关节距离混合两段，半径为零时保持刚性"),
        [.. TargetIdOrName, Param("radius", "integer", false, "0–64"),
            Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))]),
        new("rig.display", UiText.Get("动画片段"), UiText.Get("显示骨骼"), UiText.Get("指定末端模型，切换场景中的骨骼显示"),
        [.. TargetIdOrName, Param("enabled", "boolean", false, UiText.Get("显示骨骼"))]),
        new("rig.inspect", UiText.Get("动画片段"), UiText.Get("读取两节骨骼"), UiText.Get("指定末端模型，读取上两级关节与绑定长度"), TargetIdOrName),
        new("rig.solve", UiText.Get("动画片段"), UiText.Get("两节 IK 摆姿"), UiText.Get("指定末端模型，按世界格坐标求解肘部或膝盖位置"),
        [
            .. TargetIdOrName,
            Param("target", "integer[3]", true, UiText.Get("手或脚的目标位置")),
            Param("pole", "integer[3]", false, UiText.Get("关节弯向的参考点，默认使用当前中间关节")),
            Param("rebind", "boolean", false, UiText.Get("用当前姿势重新绑定")),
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
        var pose = TwoBoneIk.Solve(binding, chain.Root, target, pole);
        var commit = CellBoolean(args, "commit");
        if (commit) CommitClipCommand(() => ApplyIk(chain, binding, pose));
        return new { root = CellArray(chain.Root), joint = CellArray(pose.Joint), end = CellArray(pose.End),
            clamped = pose.Clamped, lengths, commit };
    });

    private StableId? _ikEndId;
    private readonly double[] _ikGoal = new double[3];
    private readonly double[] _ikPole = new double[3];
    private bool _ikRebind;

    private void DrawTwoBoneIk(SceneObject item)
    {
        var chain = FindIkChain(item);
        if (chain is null || !ImGui.TreeNode(UiText.Get("两节 IK 摆姿"))) return;
        _ikInspectorFrame = ImGui.GetFrameCount();
        try
        {
            ImGui.Checkbox(UiText.Get("显示骨骼"), ref _showRig);
            if (ImGui.Button(UiText.Get("读取当前姿势")) || _ikEndId != item.Id)
            {
                _ikEndId = item.Id;
                _contactClip = null;
                _ikRebind = false;
                (_ikGoal[0], _ikGoal[1], _ikGoal[2]) = (chain.Tip.X, chain.Tip.Y, chain.Tip.Z);
                (_ikPole[0], _ikPole[1], _ikPole[2]) = (chain.Joint.X, chain.Joint.Y, chain.Joint.Z);
            }
            DrawTransformRow(UiText.Get("目标"), _ikGoal, 1, 12, (axis, value) => _ikGoal[axis] = Math.Round(value),
                UiText.Get("手或脚的目标位置"));
            DrawTransformRow(UiText.Get("弯向"), _ikPole, 1, 12, (axis, value) => _ikPole[axis] = Math.Round(value),
                UiText.Get("关节弯向的参考点，默认使用当前中间关节"));
            if (chain.Binding is not null) ImGui.Checkbox(UiText.Get("用当前姿势重新绑定"), ref _ikRebind);
            static VoxelCoord64 Point(double[] p) => new(checked((long)p[0]), checked((long)p[1]), checked((long)p[2]));
            DrawSkin(chain);
            DrawContactRanges(chain);
            var binding = BindIk(chain, _ikRebind);
            var pose = TwoBoneIk.Solve(binding, chain.Root, Point(_ikGoal), Point(_ikPole));
            ImGui.TextWrapped(UiText.Format($"关节 ({pose.Joint.X}, {pose.Joint.Y}, {pose.Joint.Z}) · 末端 ({pose.End.X}, {pose.End.Y}, {pose.End.Z})"));
            if (pose.Clamped) ImGui.TextWrapped(UiText.Get("目标超出可达范围，将停在最近位置。"));
            if (ImGui.Button(UiText.Get("应用姿势")))
            {
                ApplyIk(chain, binding, pose);
                _ikRebind = false;
                SetStatus(UiText.Get("已应用两节 IK 姿势"));
            }
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            ImGui.TextWrapped(ex.Message);
        }
        finally { ImGui.TreePop(); }
    }
}

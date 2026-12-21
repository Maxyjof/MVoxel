using System.Text.Json;
using MVoxel.Animation;
using MVoxel.Scene;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static readonly (string Component, string Parameter)[] RecordableProperties =
    [
        ("VoxelModel", "Scale"), ("Object", "Visible"), ("Light", "Intensity"), ("Light", "Color"),
        ("Camera", "FieldOfView"), ("Camera", "FocalLength")
    ];

    private static float[]? ReadAnimationProperty(SceneObject target, string component, string parameter)
    {
        if (component == "VoxelModel" && parameter == "Scale" && target.Transform.Mode == TransformMode.Grid &&
            target.Components.Any(SceneComponentTypes.IsVoxelModel)) return [1, 1, 1];
        if (component == "Object" && parameter == "Visible") return [target.Visible ? 1F : 0F];
        if (component == "Light" && target.Components.FirstOrDefault(SceneComponentTypes.IsLight) is { } light)
        {
            var data = SceneComponentTypes.ReadLight(light);
            if (parameter == "Intensity") return [data.Intensity];
            if (parameter == "Color") return [data.ColorR, data.ColorG, data.ColorB];
        }
        if (component == "Camera" && target.Components.FirstOrDefault(SceneComponentTypes.IsCamera) is { } camera)
        {
            var data = SceneComponentTypes.ReadCamera(camera);
            if (parameter == "FieldOfView") return [data.FieldOfViewDegrees];
            if (parameter == "FocalLength") return [data.FocalLengthMillimeters];
        }
        return null;
    }

    private static void ApplyAnimationProperty(SceneObject target, string component, string parameter, float[] values)
    {
        if (values.Length == 0 || !values.All(float.IsFinite)) return;
        if (component == "Object" && parameter == "Visible") target.Visible = values[0] >= .5F;
        if (component == "Light" && target.Components.FirstOrDefault(SceneComponentTypes.IsLight) is { } light)
        {
            var data = SceneComponentTypes.ReadLight(light);
            if (parameter == "Intensity") SceneComponentTypes.WriteLight(light, data with { Intensity = values[0] });
            if (parameter == "Color" && values.Length >= 3)
                SceneComponentTypes.WriteLight(light, data with { ColorR = values[0], ColorG = values[1], ColorB = values[2] });
        }
        if (component == "Camera" && target.Components.FirstOrDefault(SceneComponentTypes.IsCamera) is { } camera)
        {
            var data = SceneComponentTypes.ReadCamera(camera);
            if (parameter == "FieldOfView") SceneComponentTypes.WriteCamera(camera, data with { FieldOfViewDegrees = values[0] });
            if (parameter == "FocalLength") SceneComponentTypes.WriteCamera(camera, data with { FocalLengthMillimeters = values[0] });
        }
    }

    private void InsertInspectorVoxelKey(SceneObject target)
    {
        var root = _showAnimationWindow && _animationWindowLocked
            ? _sceneDocument?.Objects.FirstOrDefault(item => item.Id == _animationLinkedObjectId) : null;
        if (root is null || !EnumerateAnimationObjects(root).Any(item => item.Id == target.Id)) root = target;
        if (root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is not { } component)
        {
            SetStatus(UiText.Get("请给对象添加动画组件，或在动画窗口锁定其父节点"));
            return;
        }
        CaptureVoxelAnimationKey(root, target, SceneComponentTypes.ReadAnimation(component));
    }

    private void CaptureVoxelAnimationKey(SceneObject root, SceneObject target, AnimationComponentData animation)
    {
        if (_project is null) return;
        var frame = AnimationEditFrame(root, animation);
        if (EditAnimationClip(root, animation, clip =>
        {
            var key = WriteVoxelSnapshot(target, frame);
            key.ObjectId = AnimationTrackId(clip, root, target);
            UpsertAnimationKey(clip, key);
            clip.LengthFrames = Math.Max(clip.LengthFrames, frame);
        })) SetStatus(UiText.Format($"已插入体素快照 · {target.Name} · 第 {frame} 帧"));
    }

    // 同帧重录、复制关键帧、另存片段均不能改写其他引用。空数组也是有效的清空帧。
    private AnimationKeyframe WriteVoxelSnapshot(SceneObject target, int frame)
    {
        if (_project is null || !_objectVoxels.TryGetWorld(target.Id, out var world))
            throw new InvalidOperationException(UiText.Get("当前对象的体素数据尚未加载"));
        return WriteVoxelSnapshot(world, frame, target.Transform.Mode == TransformMode.Grid, target.Transform.Grid);
    }

    private AnimationKeyframe WriteVoxelSnapshot(VoxelWorld world, int frame, bool local, GridTransform grid)
    {
        var relative = $"Assets/Animations/Snapshots/{Guid.NewGuid():N}.voxel.json";
        var inverse = local ? grid.Rotation.Inverse() : OrthogonalRotation.Identity;
        AtomicFile.WriteStream(Path.Combine(_project!.RootPath, relative), stream =>
        {
            using var writer = new Utf8JsonWriter(stream);
            writer.WriteStartArray();
            foreach (var (coordinate, value) in world.EnumerateOccupied())
            {
                var p = local ? inverse.Apply(coordinate - grid.Position) : coordinate;
                writer.WriteStartObject();
                writer.WriteNumber("x"u8, p.X);
                writer.WriteNumber("y"u8, p.Y);
                writer.WriteNumber("z"u8, p.Z);
                writer.WriteStartObject("color"u8);
                writer.WriteNumber("r"u8, value.Color.R);
                writer.WriteNumber("g"u8, value.Color.G);
                writer.WriteNumber("b"u8, value.Color.B);
                writer.WriteNumber("a"u8, value.Color.A);
                writer.WriteEndObject();
                writer.WriteNumber("material"u8, value.MaterialSlot);
                writer.WriteNumber("flags"u8, value.Flags);
                writer.WriteEndObject();
                if (writer.BytesPending >= 65536) writer.Flush();
            }
            writer.WriteEndArray();
        });
        return new AnimationKeyframe
        {
            Frame = frame, ComponentType = "VoxelModel", Parameter = "VoxelData",
            Values = [world.OccupiedVoxelCount], SnapshotAsset = relative, SnapshotLocal = local,
            RightCurve = new() { Mode = AnimationInterpolation.Step }
        };
    }

    private Dictionary<StableId, SceneObject>? _recordingBaseline;
    private StableId? _recordingRoot;

    // 只保留录制节点的变换和组件引用。组件数据为不可变 JsonElement，
    // 无需在每个笔划结束后再解析一遍整个场景（包括嵌入的模型）。
    private void CaptureRecordingBaseline(bool sceneUnchanged)
    {
        if (!_showAnimationWindow || _animationLinkedObjectId is null || _sceneDocument is null)
        {
            _recordingRoot = null;
            _recordingBaseline = null;
            return;
        }
        if (sceneUnchanged && _recordingRoot == _animationLinkedObjectId) return;
        _recordingRoot = _animationLinkedObjectId;
        _recordingBaseline = null;
        if (_sceneDocument.Objects.FirstOrDefault(item => item.Id == _recordingRoot) is not { } root ||
            root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is not { Enabled: true } component ||
            !SceneComponentTypes.ReadAnimation(component).Recording) return;
        _recordingBaseline = EnumerateAnimationObjects(root).ToDictionary(item => item.Id, item => new SceneObject
        {
            Id = item.Id, Visible = item.Visible,
            Transform = new TransformComponent(item.Transform.Mode, item.Transform.Grid, item.Transform.Free),
            Components = item.Components.Where(c => SceneComponentTypes.IsLight(c) || SceneComponentTypes.IsCamera(c) ||
                SceneComponentTypes.IsAnimation(c) || SceneComponentTypes.IsVoxelModel(c))
                .Select(c => new ComponentRecord { TypeId = c.TypeId, Data = c.Data }).ToList()
        });
    }

    // 与历史事务一起提交，连续拖动、同一笔内多次刷写都只生成一次关键帧。
    private void RecordAnimationChanges()
    {
        if (!_showAnimationWindow || _recordingBaseline is not { } previous || _animationLinkedObjectId != _recordingRoot ||
            _project is null || _sceneDocument is null ||
            _sceneDocument.Objects.FirstOrDefault(item => item.Id == _animationLinkedObjectId) is not { } root ||
            root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is not { Enabled: true } component ||
            IsAnimationPreviewPlaying(root)) return;
        try
        {
            var animation = SceneComponentTypes.ReadAnimation(component);
            if (!animation.Recording) return;
            if (!previous.TryGetValue(root.Id, out var oldRoot) ||
                oldRoot.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is not { } oldComponent ||
                SceneComponentTypes.ReadAnimation(oldComponent) is not { Recording: true } oldAnimation ||
                oldAnimation.ClipAsset != animation.ClipAsset) return;
            var worlds = _historyCommands.OfType<VoxelStrokeCommand>().Where(command => command.ChangedCellCount > 0)
                .Select(command => command.EditedWorld).ToHashSet();
            var frame = AnimationEditFrame(root, animation);
            var changes = new List<(SceneObject Target, AnimationKeyframe? Key)>();
            foreach (var target in EnumerateAnimationObjects(root))
            {
                if (!previous.TryGetValue(target.Id, out var old)) continue;
                var t = target.Transform;
                var before = old.Transform;
                var grid = t.Mode == TransformMode.Grid;
                if (t.Mode == before.Mode)
                {
                    if (grid ? t.Grid.Position != before.Grid.Position : !t.Free.Position.Equals(before.Free.Position))
                        changes.Add((target, CreateTransformKey(target, frame, "Position")));
                    if (grid ? !t.Grid.Rotation.Equals(before.Grid.Rotation) : t.Free.Rotation != before.Free.Rotation)
                        changes.Add((target, CreateTransformKey(target, frame, grid ? "GridRotation" : "Quaternion")));
                }
                foreach (var (type, property) in RecordableProperties)
                {
                    if (ReadAnimationProperty(target, type, property) is not { } values ||
                        ReadAnimationProperty(old, type, property) is not { } prior || prior.AsSpan().SequenceEqual(values)) continue;
                    var key = new AnimationKeyframe { Frame = frame, ComponentType = type, Parameter = property, Values = values };
                    if (property == "Visible") key.RightCurve.Mode = AnimationInterpolation.Step;
                    changes.Add((target, key));
                }
                if (worlds.Count > 0 && _objectVoxels.TryGetWorld(target.Id, out var world) && worlds.Contains(world))
                    changes.Add((target, null));
            }
            if (changes.Count == 0) return;
            if (EditAnimationClip(root, animation, clip =>
            {
                foreach (var (target, change) in changes)
                {
                    var key = change ?? WriteVoxelSnapshot(target, frame);
                    key.ObjectId = AnimationTrackId(clip, root, target);
                    UpsertAnimationKey(clip, key);
                }
                clip.LengthFrames = Math.Max(clip.LengthFrames, frame);
            })) SetStatus(UiText.Format($"已录制第 {frame} 帧 · {changes.Count} 条轨道"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            SetStatus(UiText.Format($"动画录制失败，场景编辑已保留：{ex.Message}"));
        }
    }
}

using System.Numerics;
using System.Text.Json;
using System.Text;
using System.Runtime.CompilerServices;
using MVoxel.Animation;
using MVoxel.Scene;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private SceneDocument? _timelinePreviewSource;
    private string _timelinePreviewSignature = string.Empty;
    private SceneDocument? _timelinePreviewScene;
    private Dictionary<StableId, VoxelWorld>? _timelinePreviewWorlds;
    private VideoExportBatch? _samplingVideoBatch;
    private string _timelinePreviewError = string.Empty;
    private StableId? _animationPreviewRootId;
    private string _animationPreviewAsset = string.Empty;
    private double _animationPreviewFrame;
    private float? _animationPreviewTime;
    private float _animationPreviewDuration;
    private float PreviewWaterDuration => _animationPreviewTime.HasValue ? _animationPreviewDuration :
        TimelineSampleTime(_timelineAsset, _timelineAsset.LengthFrames);

    private bool HasAnimationPreview => _animationPreviewRootId.HasValue || _timelineScenePreview &&
        (_timelineAsset.ActivationRanges.Count > 0 || _timelineAsset.Clips.Count > 0 || _timelineAsset.Events.Count > 0);

    private void SetAnimationPreview(StableId? rootId, string asset, double frame)
    {
        _animationPreviewRootId = rootId;
        _animationPreviewAsset = asset;
        _animationPreviewFrame = double.IsFinite(frame) ? frame : 0;
        if (rootId is null) _animationPreviewTime = null;
    }

    // 预览只在渲染调用期间替换场景引用，编辑、保存与撤销始终使用原场景。
    private bool RenderWithTimelinePreview(Func<bool> render, bool strict = false)
    {
        var timeline = _captureTimelineAsset ?? _timelineAsset;
        var frame = _captureTimelineFrame ?? _timelineFrame;
        var previewClip = _captureTimelineAsset is null && _captureTimelineFrame is null && _animationPreviewRootId.HasValue;
        var previewShots = !strict && FilmPreviewActive;
        if (_sceneDocument is null || _project is null || (!previewClip &&
            ((_captureTimelineAsset is null && _captureTimelineFrame is null && !_timelineScenePreview) ||
             (!previewShots && timeline.ActivationRanges.Count == 0 && timeline.Clips.Count == 0 && timeline.Events.Count == 0))))
        {
            _timelinePreviewSource = _timelinePreviewScene = null;
            _timelinePreviewWorlds = null;
            return render();
        }
        var originalScene = _sceneDocument;
        var originalWorlds = _objectVoxels.CaptureReferences();
        var preparing = true;
        try
        {
            PrepareAnimationPreview(originalScene, originalWorlds, previewClip, timeline, frame);
            if (previewShots)
                _filmPreviewCamera = FilmCameraAt(_sceneDocument, _previewFilmShots!, frame, _renderCameraId, out _);
            if (!strict) UpdatePreviewProbes();
            preparing = false;
            _timelinePreviewError = string.Empty;
            return render();
        }
        catch (Exception exception) when (!strict && preparing &&
            (AnimationEditError(exception) || exception is FormatException or KeyNotFoundException or OverflowException))
        {
            _animationPreviewTime = null;
            _sceneDocument = originalScene;
            _objectVoxels.RestoreReferences(originalWorlds);
            var message = UiText.Format($"动画预览失败，已显示编辑场景：{exception.Message}");
            if (_timelinePreviewError != message)
            {
                _timelinePreviewError = message;
                MVoxelLog.Error(message, exception);
                SetStatus(message);
            }
            return render();
        }
        finally
        {
            _filmPreviewCamera = null;
            _sceneDocument = originalScene;
            _objectVoxels.RestoreReferences(originalWorlds);
        }
    }

    private void PrepareAnimationPreview(SceneDocument originalScene, Dictionary<StableId, VoxelWorld> originalWorlds,
        bool previewClip, TimelineAsset timeline, int frame)
    {
        var signature = new StringBuilder().Append(_historySceneRevision).Append('|');
        foreach (var (id, world) in originalWorlds)
            signature.Append(id).Append(':').Append(RuntimeHelpers.GetHashCode(world)).Append(':').Append(world.ContentVersion).Append('|');
        var sourceKey = signature.Append('#').ToString();
        AnimationClip? preview = null;
        if (previewClip)
        {
            preview = LoadAnimationClip(_animationPreviewAsset) ?? throw new InvalidDataException(UiText.Get("动画片段引用为空"));
            _animationPreviewTime = (float)(_animationPreviewFrame / preview.FrameRate);
            _animationPreviewDuration = preview.LengthFrames / (float)preview.FrameRate;
            signature.Append(_animationPreviewRootId).Append('|').Append(_animationPreviewFrame).Append('|')
                .Append(_animationPreviewAsset).Append('|').Append(RuntimeHelpers.GetHashCode(preview));
        }
        else
        {
            signature.Append(ReferenceEquals(timeline, _timelineAsset) ? TimelineState : JsonSerializer.Serialize(timeline)).Append('|').Append(frame);
            foreach (var placement in timeline.Clips)
            {
                if (frame >= placement.StartFrame && (frame <= placement.EndFrame || timeline.Events.Count > 0)
                    && !string.IsNullOrWhiteSpace(placement.ClipAsset))
                    AppendAnimationStamp(signature, placement.ClipAsset);
            }
        }
        var key = signature.ToString();
        if (!ReferenceEquals(originalScene, _timelinePreviewSource) || key != _timelinePreviewSignature || _timelinePreviewScene is null || _timelinePreviewWorlds is null ||
            _previewSnapshotFiles.Any(file => AnimationFileStamp.Read(file.Key) != file.Value))
        {
            var previousSignature = _timelinePreviewSignature;
            _timelinePreviewSignature = string.Empty;
            _previewSnapshotFiles.Clear();
            var scene = CopyAnimationScene(originalScene);
            _sceneDocument = scene;
            if (preview is not null)
            {
                var root = scene.Objects.FirstOrDefault(item => item.Id == _animationPreviewRootId)
                    ?? throw new InvalidDataException(UiText.Get("找不到动画预览对象"));
                EvaluateAnimation(root, preview, _animationPreviewFrame);
            }
            else ApplyTimelineFrame(timeline, frame);

            var worlds = _objectVoxels.CaptureReferences();
            if (ReferenceEquals(originalScene, _timelinePreviewSource) && previousSignature.StartsWith(sourceKey, StringComparison.Ordinal)
                && _sceneGizmoGridDragObjectId is null)
                ReuseAnimationComposition(_timelinePreviewScene, _timelinePreviewWorlds, scene, worlds);
            _timelinePreviewScene = scene;
            _timelinePreviewWorlds = worlds;
            _timelinePreviewSource = originalScene;
            _timelinePreviewSignature = key;
        }
        _sceneDocument = _timelinePreviewScene;
        _objectVoxels.RestoreReferences(_timelinePreviewWorlds);
    }

    // 相机和灯光动画通常不改变体素。仅底层世界未变时允许复用，GetRenderWorld 仍校验
    // 显隐、图层和材质等渲染签名。编辑场景的缓存不参与转移。
    private void ReuseAnimationComposition(SceneDocument? previous, Dictionary<StableId, VoxelWorld>? before,
        SceneDocument scene, Dictionary<StableId, VoxelWorld> after)
    {
        if (previous is null || before is null || before.Count != after.Count) return;
        foreach (var (id, world) in after)
            if (!before.TryGetValue(id, out var prior) || !ReferenceEquals(prior, world)) return;
        for (var i = 0; i < _composedWorlds.Count; i++)
            if (ReferenceEquals(_composedWorlds[i].Scene, previous))
                _composedWorlds[i] = _composedWorlds[i] with { Scene = scene };
    }

    // 动画只写可见性、变换和组件记录。JsonElement、环境和预制体链接留作只读，
    // 避免每帧将所有内嵌模型、材质和插件数据转换为 JSON。
    private static SceneDocument CopyAnimationScene(SceneDocument source) => new()
    {
        FormatVersion = source.FormatVersion, SceneId = source.SceneId, Name = source.Name,
        Environment = source.Environment, LayerNames = [..source.LayerNames],
        HiddenLayerNames = [..source.HiddenLayerNames], SortingLayerNames = [..source.SortingLayerNames],
        Objects = source.Objects.Select(item => new SceneObject
        {
            Id = item.Id, ParentId = item.ParentId, Name = item.Name, Visible = item.Visible,
            Locked = item.Locked, LayerIndex = item.LayerIndex, Prefab = item.Prefab,
            IsRigRoot = item.IsRigRoot, IkBinding = item.IkBinding, IkSkinRadius = item.IkSkinRadius, IkWeights = item.IkWeights,
            Transform = new TransformComponent(item.Transform.Mode, item.Transform.Grid, item.Transform.Free)
            {
                ScaleX = item.Transform.ScaleX, ScaleY = item.Transform.ScaleY, ScaleZ = item.Transform.ScaleZ
            },
            Components = item.Components.Select(component => new ComponentRecord
            {
                TypeId = component.TypeId, SchemaVersion = component.SchemaVersion, Enabled = component.Enabled,
                OwnerPluginId = component.OwnerPluginId, Data = component.Data
            }).ToList()
        }).ToList()
    };

    // 时间轴导出采样在独立场景和体素副本上进行，不能修改用户正在编辑的场景。
    private bool CaptureTimelineExportFrame(ExportJob job, string? asset)
    {
        if (_sceneDocument is null) return false;
        var batch = job.Video;
        if (batch is not null && (_project is null || !string.Equals(_project.RootPath, batch.ProjectRoot, StringComparison.OrdinalIgnoreCase))) return false;
        var timeline = batch?.Timeline ?? (asset is null ? null : LoadTimelineRuntimeAsset(asset));
        if (timeline is null) return false;
        var originalScene = _sceneDocument;
        var originalWorlds = _objectVoxels.CaptureReferences();
        var video = batch is null ? null : _videoSceneSources.GetValue(batch, static source =>
            new VideoAnimationSource(SceneSerializer.LoadFromJson(source.SceneJson)));
        var sampledScene = CopyAnimationScene(video?.Source ?? originalScene);
        var previousBatch = _samplingVideoBatch;
        var draggedObject = _sceneGizmoGridDragObjectId;
        try
        {
            // 排队后用户仍可拖动编辑场景，拖动中的临时偏移不能进入已冻结的导出。
            _sceneGizmoGridDragObjectId = null;
            _samplingVideoBatch = batch;
            _sceneDocument = sampledScene;
            _objectVoxels.RestoreReferences(batch?.Worlds ?? originalWorlds);
            var sample = batch is null ? job.TimelineFrame : batch.Completed * (double)timeline.FrameRate / batch.FrameRate;
            if (!ApplyTimelineFrame(timeline, sample)) return false;
            if (video is not null)
            {
                var worlds = _objectVoxels.CaptureReferences();
                ReuseAnimationComposition(video.Previous, video.Worlds, sampledScene, worlds);
                video.Previous = sampledScene;
                video.Worlds = worlds;
            }
            if (batch is { Shots.Count: > 0 })
                ApplyFilmCamera(job, batch, sampledScene, sample);
            else if ((batch is null ? job.CameraId ?? _renderCameraId : batch.CameraId) is { } cameraId &&
                     sampledScene.Objects.FirstOrDefault(item => item.Id == cameraId) is { } cameraObject)
            {
                job.Camera = ToSceneCamera(cameraObject);
                job.Settings.CameraFovDegrees = ResolveRenderSettings(cameraObject, job.Settings).CameraFovDegrees;
            }
            var mask = job.CullingMask ?? uint.MaxValue;
            job.World = GetRenderWorld(mask);
            if (batch?.History is not null)
                job.MotionScene = MVoxel.Editor.Rendering.Vulkan.VulkanVoxelRenderPipeline.VideoMotionScene.Capture(sampledScene, _objectVoxels, mask);
            // 视频按输出帧的绝对时间采样，不截断子帧，也不累计浮点步长误差。
            job.WeatherTime = (float)(sample / timeline.FrameRate);
            job.WaterTime = job.WeatherTime;
            job.WaterDuration = TimelineSampleTime(timeline, timeline.LengthFrames);
            job.SceneLights = CollectSceneLights(mask);
            job.SurfaceDeposits = CollectSurfaceDeposits(mask);
            job.ReceiverLayers = NeedsReceiverLayers(job.SurfaceDeposits)
                ? _objectVoxels.CaptureReceiverLayers(sampledScene, mask, false) : null;
            job.ReceiverTable = null;
            return true;
        }
        finally
        {
            _sceneDocument = originalScene;
            _samplingVideoBatch = previousBatch;
            _sceneGizmoGridDragObjectId = draggedObject;
            _objectVoxels.RestoreReferences(originalWorlds);
        }
    }

    private TimelineAsset? LoadTimelineRuntimeAsset(string asset)
    {
        if (_project is null || string.IsNullOrWhiteSpace(asset)) return null;
        try
        {
            if (!asset.EndsWith(".mvtimeline.json", StringComparison.OrdinalIgnoreCase)) asset += ".mvtimeline.json";
            var path = ResolveAnimationAssetPath(_project.RootPath, asset);
            if (!File.Exists(path)) return null;
            var timeline = JsonSerializer.Deserialize<TimelineAsset>(File.ReadAllText(path), TimelineAutomationJson);
            timeline?.Normalize();
            return timeline;
        }
        catch (Exception exception) when (AnimationEditError(exception)) { return null; }
    }

    private sealed class VideoAnimationSource(SceneDocument scene)
    {
        internal SceneDocument Source { get; } = scene;
        internal SceneDocument? Previous { get; set; }
        internal Dictionary<StableId, VoxelWorld>? Worlds { get; set; }
    }

    private readonly ConditionalWeakTable<VideoExportBatch, VideoAnimationSource> _videoSceneSources = new();

    private bool ApplyTimelineFrame(TimelineAsset timeline, double frame)
    {
        if (_sceneDocument is null) return false;
        frame = Math.Clamp(frame, 0, timeline.LengthFrames);
        var objects = _sceneDocument.Objects.ToDictionary(item => item.Id);
        var ranges = timeline.ActivationRanges.Where(item => StableId.TryParse(item.ObjectId, out _))
            .ToLookup(item => StableId.Parse(item.ObjectId));
        var visibility = new Dictionary<StableId, bool>();
        var controls = new Dictionary<StableId, List<(int Frame, bool Play)>>();
        var children = _sceneDocument.Objects.ToLookup(item => item.ParentId);
        var loaded = new Dictionary<string, AnimationClip?>(StringComparer.OrdinalIgnoreCase);

        // 条件使用事件发生时的显隐状态，跳转和反向播放也能重建相同结果。
        foreach (var marker in timeline.Events.Where(item => item.Frame <= frame).OrderBy(item => item.Frame))
        {
            if (string.IsNullOrWhiteSpace(marker.TargetObjectId)) continue;
            var target = StableId.TryParse(marker.TargetObjectId, out var id) ? objects.GetValueOrDefault(id)
                : _sceneDocument.Objects.FirstOrDefault(item => item.Name == marker.TargetObjectId);
            if (target is null) continue;
            var condition = marker.Condition.Trim().ToLowerInvariant();
            if (condition is not ("" or "always" or "visible" or "hidden")) continue;
            if (condition is "visible" or "hidden" && IsVisible(target, marker.Frame) != (condition == "visible")) continue;
            var action = marker.Action.Trim().ToLowerInvariant();
            switch (action)
            {
                case "visible": visibility[target.Id] = true; break;
                case "hidden": visibility[target.Id] = false; break;
                case "animation.play":
                case "animation.stop":
                    if (!controls.TryGetValue(target.Id, out var commands)) controls[target.Id] = commands = [];
                    commands.Add((marker.Frame, action == "animation.play"));
                    break;
            }
        }

        var scales = new Dictionary<StableId, Vector3>();
        foreach (var (root, clip, sample) in SamplesAt(frame))
            EvaluateAnimation(root, clip, sample, children, scales);
        foreach (var (id, scale) in scales) ApplyAnimationScale(id, scale);
        foreach (var group in ranges)
            if (objects.TryGetValue(group.Key, out var target)) target.Visible = IsActive(target.Id, frame);
        foreach (var (id, visible) in visibility) objects[id].Visible = visible;
        return true;

        bool IsActive(StableId id, double at) => ranges[id].Any(range =>
            range.Enabled && at >= range.StartFrame && at < range.EndFrame + 1d);

        bool IsVisible(SceneObject target, int at)
        {
            if (visibility.TryGetValue(target.Id, out var visible)) return visible;
            if (ranges.Contains(target.Id)) return IsActive(target.Id, at);
            visible = target.Visible;
            foreach (var (root, clip, sample) in SamplesAt(at))
            {
                var tracks = AnimationSampling.Tracks(clip).ForTarget(root.Id, target.Id);
                var track = Array.Find(tracks, candidate => candidate.Parameter == "Visible");
                if (track is null) continue;
                if (root.Id == target.Id || EnumerateAnimationObjects(root, children).Any(item => item.Id == target.Id))
                    visible = track.Sample(sample)[0] >= .5F;
            }
            return visible;
        }

        IEnumerable<(SceneObject Root, AnimationClip Clip, double Sample)> SamplesAt(double at)
        {
            foreach (var placement in timeline.Clips)
            {
                // 帧号区间包含两端。输出帧率更高时，末帧持续到下一帧的起点。
                if (at < placement.StartFrame || at >= placement.EndFrame + 1d ||
                    !StableId.TryParse(placement.ObjectId, out var id) || !objects.TryGetValue(id, out var target)) continue;
                if (!loaded.TryGetValue(placement.ClipAsset, out var clip))
                    loaded[placement.ClipAsset] = clip = LoadAnimationClip(placement.ClipAsset);
                if (clip is not null) yield return (target, clip, ClipFrame(placement, clip, id, at));
            }
        }

        double ClipFrame(TimelineClipPlacement placement, AnimationClip clip, StableId id, double at)
        {
            var elapsed = at - placement.StartFrame;
            if (controls.TryGetValue(id, out var commands))
            {
                int? pausedAt = null;
                foreach (var command in commands)
                {
                    if (command.Frame < placement.StartFrame) continue;
                    if (!command.Play) pausedAt ??= command.Frame;
                    else if (pausedAt.HasValue)
                    {
                        elapsed -= command.Frame - pausedAt.Value;
                        pausedAt = null;
                    }
                }
                if (pausedAt.HasValue) elapsed -= at - pausedAt.Value;
            }
            var distance = elapsed * Math.Abs(placement.Speed) * clip.FrameRate / timeline.FrameRate;
            if (Math.Abs(distance - Math.Round(distance)) < 1e-8) distance = Math.Round(distance);
            if (placement.Loop) distance %= clip.LengthFrames;
            var sample = placement.Speed < 0 ? clip.LengthFrames - distance : distance;
            return Math.Clamp(sample, 0, clip.LengthFrames);
        }
    }

    private void EvaluateAnimation(SceneObject root, AnimationClip clip, double frame, ILookup<StableId?, SceneObject>? children = null,
        Dictionary<StableId, Vector3>? scales = null)
    {
        if (clip.Keyframes.Count == 0 && clip.IkContacts.Count == 0) return;
        frame = Math.Clamp(frame, 0, clip.LengthFrames);
        var index = AnimationSampling.Tracks(clip);
        var contacts = ActiveContacts(root, clip, frame, index, children);
        foreach (var target in EnumerateAnimationObjects(root, children))
        {
            var tracks = index.ForTarget(root.Id, target.Id);
            if (tracks.Length == 0) continue;
            // 接触期间以首帧的模型和关节为基准，只冻结这三件的几何轨道。
            var contact = contacts?.GetValueOrDefault(target.Id);
            var geometryFrame = contact?.Range.From ?? frame;
            AnimationKeyframe? voxel = null;
            Vector3? position = null;
            VoxelCoord64? gridPosition = null;
            Vector3? scale = null;
            Quaternion? quaternion = null;
            Vector3? euler = null;
            OrthogonalRotation? gridRotation = null;
            foreach (var track in tracks)
            {
                // IK 位置来自独立的目标和弯向轨。保持模型在编辑基准，再统一施加解算后的旋转与位移。
                if (track.Component == "IK" || (contact?.Keyed == true && track.Parameter == "Position")) continue;
                if (track.Component == "VoxelModel" && track.Parameter == "Scale")
                {
                    scale = Vector3.Clamp(AnimationValueCodec.ToVector(track.Sample(geometryFrame)),
                        new Vector3(ModelScaleRule.Minimum), new Vector3(ModelScaleRule.Maximum));
                    continue;
                }
                if (track.Component == "VoxelModel" && track.Parameter == "VoxelData")
                {
                    voxel = track.At(geometryFrame, out _);
                    continue;
                }
                if (target.Transform.Mode == TransformMode.Grid && track.HasGridPosition)
                {
                    gridPosition = track.SampleGridPosition(geometryFrame);
                    continue;
                }
                var values = track.Sample(track.Component == "Transform" ? geometryFrame : frame);
                if (track.Component != "Transform")
                {
                    ApplyAnimationProperty(target, track.Component, track.Parameter, values);
                    continue;
                }
                switch (track.Parameter)
                {
                    case "Position": position = AnimationValueCodec.ToVector(values); break;
                    case "Rotation": euler = AnimationValueCodec.ToVector(values); break;
                    case "Quaternion": quaternion = Quaternion.Normalize(AnimationSampling.ReadQuaternion(values)); break;
                    case "GridRotation": gridRotation = ReadAnimationGridRotation(values); break;
                }
            }
            if (target.Transform.Mode == TransformMode.Grid)
            {
                var current = target.Transform.Grid;
                var destination = new GridTransform(gridPosition ?? (position is { } p
                    ? new VoxelCoord64(checked((long)MathF.Round(p.X)), checked((long)MathF.Round(p.Y)), checked((long)MathF.Round(p.Z)))
                    : current.Position), gridRotation ?? current.Rotation);
                if (voxel is not null)
                {
                    // 新快照保存局部坐标，旧快照保存录制时的世界坐标。一次变换直接落在目标姿态。
                    var source = ReadVoxelAnimationSnapshot(voxel.SnapshotAsset);
                    var from = voxel.SnapshotLocal ? GridTransform.Identity : current;
                    _objectVoxels.AssignWorld(target.Id, TransformAnimationWorld(source, from, destination));
                }
                else if (current != destination && _objectVoxels.TryGetWorld(target.Id, out var source))
                    _objectVoxels.AssignWorld(target.Id, TransformAnimationWorld(source, current, destination));
                target.Transform.SetGrid(destination);
                if (scale.HasValue)
                {
                    if (contact is not null)
                    {
                        scales?.Remove(target.Id);
                        ApplyAnimationScale(target.Id, scale.Value);
                    }
                    else if (scales is null) ApplyAnimationScale(target.Id, scale.Value);
                    else scales[target.Id] = scale.Value;
                }
            }
            else
            {
                if (voxel is not null) _objectVoxels.AssignWorld(target.Id, ReadVoxelAnimationSnapshot(voxel.SnapshotAsset));
                var current = target.Transform.Free;
                var nextPosition = position is { } p ? new Double3(p.X, p.Y, p.Z) : current.Position;
                var rotation = quaternion ?? (euler is { } angles
                    ? Quaternion.CreateFromYawPitchRoll(angles.Y, angles.X, angles.Z) : current.Rotation);
                target.Transform.SetFree(new FreeTransform(nextPosition, rotation));
            }
        }
        if (clip.DynamicsLinks is { Count: > 0 } links) ApplyDynamicsRotations(root, links, children);
        if (contacts is not null)
            foreach (var (id, contact) in contacts)
                if (id == contact.Chain.End.Id)
                    ApplyContactPose(contact, contacts, root, index, children);
    }

    private IEnumerable<SceneObject> EnumerateAnimationObjects(SceneObject root, ILookup<StableId?, SceneObject>? children = null)
    {
        children ??= _sceneDocument?.Objects.ToLookup(item => item.ParentId);
        var pending = new Stack<SceneObject>();
        var visited = new HashSet<StableId>();
        pending.Push(root);
        while (pending.TryPop(out var item))
        {
            if (!visited.Add(item.Id)) continue;
            yield return item;
            if (children is not null)
                foreach (var child in children[item.Id].Reverse()) pending.Push(child);
        }
    }

    private sealed record ScalePose(int Version, Vector3 Scale, WeakReference<VoxelWorld> Result);
    private readonly ConditionalWeakTable<VoxelWorld, ScalePose> _scalePoses = new();

    // 倍数相对于本帧的模型或快照。先合并所有轨道，再从未缩放的姿态采样一次。
    private void ApplyAnimationScale(StableId id, Vector3 scale)
    {
        if (scale == Vector3.One || !_objectVoxels.TryGetWorld(id, out var world) ||
            !world.TryGetBounds(out var minimum, out _)) return;
        if (_scalePoses.TryGetValue(world, out var pose) && pose.Version == world.ContentVersion &&
            pose.Scale == scale && pose.Result.TryGetTarget(out var previous))
        {
            _objectVoxels.AssignWorld(id, previous);
            return;
        }
        if (!ModelScaleRule.TryResample(world, scale.X, scale.Y, scale.Z, minimum, out var scaled, out var error))
            throw new InvalidOperationException(UiText.Format($"体素缩放动画无法采样：{error}"));
        _scalePoses.AddOrUpdate(world, new ScalePose(world.ContentVersion, scale, new(scaled)));
        _objectVoxels.AssignWorld(id, scaled);
    }

    private sealed record AnimationPose(int Version, GridTransform From, GridTransform To, WeakReference<VoxelWorld> Result);
    private readonly ConditionalWeakTable<VoxelWorld, AnimationPose> _animationPoses = new();

    private VoxelWorld TransformAnimationWorld(VoxelWorld source, GridTransform from, GridTransform destination)
    {
        // 网格取整或阶梯插值会让连续多帧落在同一姿态。弱引用只复用仍在预览或导出的世界。
        if (from == destination) return source;
        if (_animationPoses.TryGetValue(source, out var pose) && pose.Version == source.ContentVersion &&
            pose.From == from && pose.To == destination && pose.Result.TryGetTarget(out var prior)) return prior;
        var result = BuildAnimationWorld(source, from, destination);
        _animationPoses.AddOrUpdate(source, new AnimationPose(source.ContentVersion, from, destination, new(result)));
        return result;
    }

    private static VoxelWorld BuildAnimationWorld(VoxelWorld source, GridTransform from, GridTransform destination)
    {
        // 采样世界只读。纯平移走批量区块复制，旋转再逐格重排。
        if (from.Rotation.Equals(destination.Rotation))
        {
            var delta = destination.Position - from.Position;
            return source.CloneShifted(delta.X, delta.Y, delta.Z);
        }
        var rotation = destination.Rotation.Compose(from.Rotation.Inverse());
        var moved = new VoxelWorld();
        var writer = moved.CreateBulkWriter();
        foreach (var (coordinate, value) in source.EnumerateOccupied())
            writer.Set(destination.Position + rotation.Apply(coordinate - from.Position), value);
        return moved;
    }

    private static OrthogonalRotation? ReadAnimationGridRotation(float[] values)
    {
        if (values.Length != 9 || values.Any(value => !float.IsFinite(value) || value != MathF.Round(value) || value < -1 || value > 1)) return null;
        try
        {
            return new OrthogonalRotation((sbyte)values[0], (sbyte)values[1], (sbyte)values[2],
                (sbyte)values[3], (sbyte)values[4], (sbyte)values[5], (sbyte)values[6], (sbyte)values[7], (sbyte)values[8]);
        }
        catch (ArgumentException) { return null; }
    }
}

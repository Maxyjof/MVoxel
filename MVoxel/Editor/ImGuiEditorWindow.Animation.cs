using System.Text.Json;
using MVoxel.Animation;
using MVoxel.Scene;
using MVoxel.Core;
using MVoxel.Project;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static readonly JsonSerializerOptions AnimationJsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private const string ClipExtension = ".mvanim.json";
    private StableId? _clipRootId;
    private StableId? _clipTargetId;
    private SceneDocument? _clipScene;
    private string _clipAsset = string.Empty;
    private double _clipFrame;
    private bool _clipPlaying;

    private static bool AnimationEditError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException;

    private void ResetProjectAnimation()
    {
        _onionEnabled = false;
        _onionGap = 2;
        _onionPivots.Clear();
        StopAnimationPreview();
        ResetClipSelection();
        _recordingBaseline = null;
        _recordingRoot = null;
        _animationWindowLocked = false;
        _animationLinkedObjectId = _clipRootId = _clipTargetId = null;
        _clipScene = _clipExportScene = _timelinePreviewSource = _timelinePreviewScene = null;
        _clipExport = null;
        _clipAsset = _timelinePreviewSignature = _timelinePreviewError = string.Empty;
        _timelinePreviewWorlds = null;
        _previewSnapshotFiles.Clear();
        _animationClips.Clear();
        _animationSnapshots.Clear();
        _animationPoses.Clear();
        _scalePoses.Clear();
    }

    private void SelectClipContext(SceneObject root, AnimationComponentData animation)
    {
        if (_clipScene == _sceneDocument && _clipRootId == root.Id && _clipAsset == animation.ClipAsset) return;
        StopAnimationPreview();
        _clipRootId = root.Id;
        _clipScene = _sceneDocument;
        _clipAsset = animation.ClipAsset;
        _clipTargetId = root.Id;
        _clipFrame = animation.CurrentFrame;
        ResetClipSelection();
    }

    private int AnimationEditFrame(SceneObject root, AnimationComponentData animation) =>
        _clipRootId == root.Id && _clipAsset == animation.ClipAsset && _clipScene == _sceneDocument
            ? (int)Math.Floor(_clipFrame) : Math.Clamp(animation.CurrentFrame, 0, 1_000_000);

    private bool IsAnimationPreviewPlaying(SceneObject root) => _clipPlaying && _clipRootId == root.Id;

    private void StopAnimationPreview()
    {
        _clipPlaying = false;
        if (_animationPreviewRootId is not null) SetAnimationPreview(null, string.Empty, 0);
    }

    private void SeekAnimation(int frame, AnimationClip clip)
    {
        _clipPlaying = false;
        _timelineWeatherPlaying = false;
        _clipFrame = Math.Clamp(frame, 0, clip.LengthFrames);
        if (_clipViewSize > 0 && (_clipFrame < _clipViewStart || _clipFrame > _clipViewStart + _clipViewSize))
            _clipViewStart = Math.Clamp((int)_clipFrame - _clipViewSize / 2, 0, Math.Max(0, clip.LengthFrames - _clipViewSize));
        if (_sceneDocument?.Objects.FirstOrDefault(o => o.Id == _clipRootId)?.Components.FirstOrDefault(SceneComponentTypes.IsAnimation)
            is { } component && SceneComponentTypes.ReadAnimation(component).Recording)
        {
            _timelineScenePreview = false;
            StopAnimationPreview();
            return;
        }
        SetAnimationPreview(_clipRootId, _clipAsset, _clipFrame);
    }

    private void ToggleAnimationPlayback(SceneObject root, AnimationComponentData animation)
    {
        SelectClipContext(root, animation);
        if (_clipPlaying) { _clipPlaying = false; return; }
        try
        {
            if (LoadAnimationClip(animation.ClipAsset) is not { } clip) { SetStatus(UiText.Get("请选择动画片段")); return; }
            if (animation.Speed == 0) { SetStatus(UiText.Get("播放速度不能为零")); return; }
            if (animation.Recording)
            {
                animation.Recording = false;
                SceneComponentTypes.WriteAnimation(root.Components.First(SceneComponentTypes.IsAnimation), animation);
                MarkSceneDocumentDirty();
            }
            _showAnimationWindow = true;
            _animationLinkedObjectId = root.Id;
            if (_selectedSceneObjectId != root.Id) _animationWindowLocked = true;
            _timelineWeatherPlaying = false;
            if (animation.Speed < 0 && _clipFrame <= 0) _clipFrame = clip.LengthFrames;
            if (animation.Speed > 0 && _clipFrame >= clip.LengthFrames) _clipFrame = 0;
            _clipPlaying = true;
            SetAnimationPreview(root.Id, _clipAsset, _clipFrame);
        }
        catch (Exception ex) when (AnimationEditError(ex)) { StopAnimationPreview(); SetStatus(ex.Message); }
    }

    // 播放头属于预览会话，不在每一帧改写组件或创建场景历史。
    private void UpdateAnimationPlayback(double elapsedSeconds)
    {
        if (_clipScene is not null && _clipScene != _sceneDocument)
        {
            StopAnimationPreview();
            _clipScene = null;
            _clipRootId = _clipTargetId = null;
            ResetClipSelection();
        }
        if (_animationPreviewRootId is null) { _clipPlaying = false; return; }
        if (!_showAnimationWindow || _clipScene != _sceneDocument || _clipRootId != _animationPreviewRootId ||
            _sceneDocument?.Objects.FirstOrDefault(o => o.Id == _clipRootId)?.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is not { } component)
        {
            StopAnimationPreview();
            return;
        }
        try
        {
            var animation = SceneComponentTypes.ReadAnimation(component);
            if (animation.ClipAsset != _clipAsset) { StopAnimationPreview(); return; }
            if (!_clipPlaying || _capturePath is not null) return;
            if (animation.Speed == 0 || animation.Recording) { _clipPlaying = false; return; }
            if (LoadAnimationClip(_clipAsset) is not { } clip) { StopAnimationPreview(); return; }
            var length = clip.LengthFrames;
            if (!double.IsFinite(elapsedSeconds) || elapsedSeconds <= 0) return;
            _clipFrame += elapsedSeconds * clip.FrameRate * animation.Speed;
            if (animation.Loop)
            {
                if (_clipFrame >= length || _clipFrame <= 0)
                {
                    _clipFrame %= length;
                    if (_clipFrame < 0 || (_clipFrame == 0 && animation.Speed < 0)) _clipFrame += length;
                }
            }
            else if (_clipFrame <= 0 || _clipFrame >= length)
            {
                _clipFrame = Math.Clamp(_clipFrame, 0, length);
                _clipPlaying = false;
            }
            SetAnimationPreview(_clipRootId, _clipAsset, _clipFrame);
        }
        catch (Exception ex) when (AnimationEditError(ex)) { StopAnimationPreview(); SetStatus(ex.Message); }
    }

    private static string AnimationTrackId(AnimationClip clip, SceneObject root, SceneObject target) =>
        root.Id == target.Id && !string.IsNullOrWhiteSpace(clip.RootObjectId) ? clip.RootObjectId : target.Id.ToString();

    private static void UpsertAnimationKey(AnimationClip clip, AnimationKeyframe key)
    {
        var address = KeyAddress.Of(key);
        var existing = clip.Keyframes.FindLast(k => KeyAddress.Of(k) == address);
        if (existing is not null)
        {
            existing.Values = key.Values;
            existing.GridPosition = key.GridPosition;
            existing.SnapshotAsset = key.SnapshotAsset;
            existing.SnapshotLocal = key.SnapshotLocal;
        }
        else clip.Keyframes.Add(key);
        clip.LengthFrames = Math.Max(clip.LengthFrames, key.Frame);
    }

    private static AnimationKeyframe CreateTransformKey(SceneObject target, int frame, string parameter)
    {
        var transform = target.Transform;
        var values = parameter switch
        {
            "Position" when transform.Mode == TransformMode.Free =>
                new float[] { (float)transform.Free.Position.X, (float)transform.Free.Position.Y, (float)transform.Free.Position.Z },
            "Position" => [transform.Grid.Position.X, transform.Grid.Position.Y, transform.Grid.Position.Z],
            "Quaternion" when transform.Mode == TransformMode.Free =>
                [transform.Free.Rotation.X, transform.Free.Rotation.Y, transform.Free.Rotation.Z, transform.Free.Rotation.W],
            "GridRotation" when transform.Mode == TransformMode.Grid => GridAnimationValues(transform.Grid.Rotation),
            _ => throw new ArgumentException(UiText.Get("变换与关键帧类型不匹配"))
        };
        return new AnimationKeyframe
        {
            Frame = frame, ObjectId = target.Id.ToString(), ComponentType = "Transform",
            Parameter = parameter, Values = values,
            GridPosition = parameter == "Position" && transform.Mode == TransformMode.Grid
                ? [transform.Grid.Position.X, transform.Grid.Position.Y, transform.Grid.Position.Z] : null,
            RightCurve = new() { Mode = parameter == "GridRotation" ? AnimationInterpolation.Step : AnimationInterpolation.Linear }
        };
    }

    private static float[] GridAnimationValues(OrthogonalRotation r) =>
        [r.M00, r.M01, r.M02, r.M10, r.M11, r.M12, r.M20, r.M21, r.M22];

    private void InsertTransformKeys(SceneObject root, SceneObject target, AnimationComponentData animation, bool position, bool rotation)
    {
        var frame = AnimationEditFrame(root, animation);
        EditAnimationClip(root, animation, clip =>
        {
            void Add(string parameter)
            {
                var key = CreateTransformKey(target, frame, parameter);
                key.ObjectId = AnimationTrackId(clip, root, target);
                UpsertAnimationKey(clip, key);
            }
            if (position) Add("Position");
            if (rotation) Add(target.Transform.Mode == TransformMode.Grid ? "GridRotation" : "Quaternion");
        });
    }

    // 只编辑磁盘副本，预览缓存保持只读。AtomicFile 会把改动交给全局文件历史。
    private bool EditAnimationClip(SceneObject root, AnimationComponentData animation, Action<AnimationClip> edit)
    {
        if (_project is null) return false;
        try
        {
            var create = string.IsNullOrWhiteSpace(animation.ClipAsset);
            var path = create ? NewClipPath(root) : ResolveAnimationAssetPath(_project.RootPath, animation.ClipAsset);
            if (!path.EndsWith(ClipExtension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(UiText.Get("请选择 .mvanim.json 动画片段"));
            var clip = create ? new AnimationClip { Name = Path.GetFileName(path)[..^ClipExtension.Length] }
                : JsonSerializer.Deserialize<AnimationClip>(File.ReadAllText(path), AnimationJsonOptions) ?? throw new InvalidDataException(UiText.Get("动画片段内容为空"));
            clip.Normalize();
            if (clip.Keyframes.Count == 0 && string.IsNullOrWhiteSpace(clip.RootObjectId)) clip.RootObjectId = root.Id.ToString();
            edit(clip);
            SaveAnimationAsset(path, clip);
            if (create) BindClip(root, animation, path);
            return true;
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            SetStatus(UiText.Format($"写入动画片段失败：{ex.Message}"));
            return false;
        }
    }

    private static void SaveAnimationAsset(string path, AnimationClip clip)
    {
        AtomicFile.WriteText(path, JsonSerializer.Serialize(clip, AnimationJsonOptions));
        if (!File.Exists(path + ".meta")) AssetMetaStore.EnsureMeta(path);
    }

    private string NewClipPath(SceneObject root)
    {
        var directory = Path.Combine(_project!.AssetsPath, "Animations");
        var name = string.Join("_", root.Name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > 80) name = name[..80];
        name += UiText.Get("动画");
        var path = Path.Combine(directory, name + ClipExtension);
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(directory, $"{name} {i}{ClipExtension}");
        return path;
    }

    private void BindClip(SceneObject root, AnimationComponentData animation, string path)
    {
        var component = root.Components.First(SceneComponentTypes.IsAnimation);
        animation.ClipAsset = Path.GetRelativePath(_project!.RootPath, path).Replace('\\', '/');
        animation.CurrentFrame = 0;
        animation.PlaybackTimeSeconds = 0;
        animation.Playing = false;
        animation.Recording = false;
        SceneComponentTypes.WriteAnimation(component, animation);
        MarkSceneDocumentDirty();
        SelectClipContext(root, animation);
        SetStatus(UiText.Format($"动画片段：{animation.ClipAsset}"));
    }

    private void SaveAnimationClipAs(SceneObject root, AnimationComponentData animation, AnimationClip source)
    {
        var suggestion = NewClipPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(suggestion)!);
        var selected = NativeDialogs.SaveFile(UiText.Get("保存动画片段"), UiText.Get("动画片段\0*.mvanim.json\0全部文件\0*.*\0\0"), "mvanim.json", suggestion);
        if (string.IsNullOrWhiteSpace(selected)) return;
        var path = Path.GetFullPath(selected);
        if (!path.EndsWith(ClipExtension, StringComparison.OrdinalIgnoreCase))
        {
            path += ClipExtension;
            if (File.Exists(path))
            {
                SetStatus(UiText.Get("目标动画片段已存在，请使用完整文件名重新选择并确认覆盖"));
                return;
            }
        }
        if (!path.StartsWith(Path.GetFullPath(_project!.AssetsPath) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            SetStatus(UiText.Get("动画片段必须保存到项目 Assets 目录"));
            return;
        }
        var copy = JsonSerializer.Deserialize<AnimationClip>(JsonSerializer.Serialize(source))!;
        copy.Name = Path.GetFileName(path)[..^ClipExtension.Length];
        SaveAnimationAsset(path, copy);
        BindClip(root, animation, path);
    }
}

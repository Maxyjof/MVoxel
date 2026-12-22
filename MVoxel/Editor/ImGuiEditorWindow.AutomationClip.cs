using System.Text.Json;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static EditorCommandEntry[] ClipCommands()
    {
        static EditorCommandEntry Command(string command, string title, string description, CommandParameter[] parameters) =>
            new("clip." + command, UiText.Get("动画片段"), UiText.Get(title), UiText.Get(description), parameters);
        var path = Param("path", "string", true, UiText.Get("项目 Assets 内的 .mvanim.json 路径"));
        CommandParameter[] duration =
        [
            Param("frameRate", "integer", false, "1–240 FPS"),
            Param("lengthFrames", "integer", false, "1–1000000")
        ];
        CommandParameter[] time =
        [
            Param("frame", "number", false, UiText.Get("帧号，可用小数")),
            Param("seconds", "number", false, UiText.Get("时间（秒），与 frame 二选一"))
        ];
        return
        [
            Command("list", "列出动画片段", "返回可用于片段绑定和时间轴编排的路径", []),
            Command("get", "读取动画片段", "按路径或已绑定的根对象读取片段和轨道", [.. TargetIdOrName, path with { Required = false }]),
            Command("create", "创建并绑定片段", "创建新资产并为根对象添加或更新动画组件，不覆盖文件", [.. TargetIdOrName, path, .. duration]),
            Command("bind", "绑定片段", "将现有动画片段绑定到根对象，缺少动画组件时自动添加", [.. TargetIdOrName, path]),
            Command("state", "片段状态", "读取根对象、播放头、录制状态和轨道摘要", [.. TargetIdOrName]),
            Command("update", "更新动画片段", "修改已绑定的片段或组件，缩短时保留范围外关键帧",
                [.. TargetIdOrName, .. duration, Param("speed", "number", false, "-8–8"),
                 Param("loop", "boolean", false, UiText.Get("循环")), Param("recording", "boolean", false, UiText.Get("录制模式"))]),
            Command("completeLoop", "复制首帧到末帧（仅补缺）", "只补有首帧且缺少末帧的轨道，保留已有末帧键", [.. TargetIdOrName]),
            Command("keys", "批量编辑关键帧", "按数组顺序编辑，省略 targetId 时操作根对象；set 可覆盖同帧键",
                [.. TargetIdOrName, Param("edits", "object[]", true,
                    "{op?:set|capture|curve|move|copy|remove, targetId?, parameter, frame, values?, toFrame?, mode?:Step|Linear|Smooth|Bezier, side?:Left|Right|Both, tangent?}")]),
            Command("track", "批量编辑轨道", "对指定轨道执行删除、平移、复制、改曲线或重新绑定，不覆盖其他键",
                [.. TargetIdOrName, Param("targetId", "string", false, UiText.Get("子对象标识，缺省取根对象")),
                 Param("parameter", "string", true, ClipParameterNames), Param("op", "string", true, "remove|move|copy|curve|matchSpeed|rebind"),
                 Param("from", "integer", false, UiText.Get("起始帧")), Param("to", "integer", false, UiText.Get("结束帧")),
                 Param("offset", "integer", false, "move / copy"), Param("destinationId", "string", false, "rebind"),
                 Param("mode", "string", false, "Step|Linear|Smooth|Bezier"), Param("side", "string", false, "Left|Right|Both"),
                 Param("tangent", "number", false, "-4–4")]),
            Command("sample", "采样动画片段", "读取指定帧的轨道采样值，不改变播放头",
                [.. TargetIdOrName, .. time, Param("targetId", "string", false, UiText.Get("子对象标识，缺省取根对象"))]),
            Command("seek", "定位片段", "暂停并定位播放头，录制模式下仅定位", [.. TargetIdOrName, .. time]),
            Command("onionSkin", "洋葱皮", "显示片段前后帧的枢轴与连线",
                [Param("enabled", "boolean", false, UiText.Get("洋葱皮")), Param("gap", "integer", false, "1–120")]),
            Command("play", "播放片段", "按动画组件设置继续播放，播放时关闭录制", [.. TargetIdOrName]),
            Command("pause", "暂停片段", "暂停并保留预览画面", []),
            Command("stop", "退出预览", "退出当前动画片段预览", [])
        ];
    }

    private const string ClipParameterNames = "Position|Quaternion|GridRotation|Rotation|Visible|VoxelData|Scale|Intensity|Color|FieldOfView|FocalLength";

    private object ExecuteClipCommand(string id, JsonElement args) => RunOnUi(() =>
    {
        var entry = CommandTable.FirstOrDefault(item => item.Id == id) ?? throw new ArgumentException(id);
        RequireAutomationArguments(args, id, [.. entry.Parameters.Select(p => p.Name), "commandId"]);
        foreach (var field in entry.Parameters)
        {
            if (!args.TryGetProperty(field.Name, out var value))
            {
                if (field.Required) throw new ArgumentException(field.Name);
                continue;
            }
            var valid = field.Type switch
            {
                "string" => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()),
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
                "number" => value.ValueKind == JsonValueKind.Number && double.IsFinite(value.GetDouble()),
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "object[]" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0,
                _ => false
            };
            if (!valid) throw new ArgumentException(field.Name);
        }
        var project = RequireProject();
        if (id == "clip.onionSkin")
        {
            var gap = args.TryGetProperty("gap", out var distance) ? distance.GetInt32() : _onionGap;
            if (gap is < 1 or > 120) throw new ArgumentOutOfRangeException("gap");
            _onionGap = gap;
            _onionEnabled = ReadBoolean(args, "enabled") ?? _onionEnabled;
            return new { enabled = _onionEnabled, gap = _onionGap };
        }
        if (id == "clip.list")
        {
            var assets = FindTimelineAssets(true);
            return new { count = assets.Length, assets };
        }
        if (id is "clip.pause" or "clip.stop")
        {
            _clipPlaying = false;
            if (id == "clip.stop") StopAnimationPreview();
            return new { frame = _clipFrame, playing = false, preview = _animationPreviewRootId.HasValue };
        }

        var asset = ReadString(args, "path");
        if (asset is not null)
        {
            if (!asset.EndsWith(ClipExtension, StringComparison.OrdinalIgnoreCase)) asset += ClipExtension;
            var resolved = ResolveAnimationAssetPath(project.RootPath, asset);
            asset = Path.GetRelativePath(project.RootPath, resolved).Replace('\\', '/');
            if (id == "clip.get")
            {
                if (args.TryGetProperty("id", out _) || args.TryGetProperty("name", out _)) throw new ArgumentException("path | id | name");
                var data = LoadAnimationClip(asset)!;
                return new { path = asset, clip = data, tracks = DescribeClipTracks(data) };
            }
        }
        if (!args.TryGetProperty("id", out _) && ReadString(args, "name") is { } requestedName &&
            RequireScene().Objects.Count(o => o.Name == requestedName) > 1)
            throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        var root = args.TryGetProperty("id", out _) || args.TryGetProperty("name", out _)
            ? RequireObject(args)
            : (_showAnimationWindow && _animationLinkedObjectId is { } linked
                ? RequireScene().Objects.FirstOrDefault(o => o.Id == linked) : GetSelectedSceneObject())
                ?? throw new ArgumentException(UiText.Get("请选择带动画组件的对象"));
        var component = root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        var animation = component is null ? new AnimationComponentData() : SceneComponentTypes.ReadAnimation(component);
        if (id is "clip.create" or "clip.bind")
        {
            if (root.Locked) throw new InvalidOperationException(UiText.Get("请先解锁对象再添加动画组件。"));
            var path = ResolveAnimationAssetPath(project.RootPath, asset!);
            AnimationClip source;
            if (id == "clip.create")
            {
                if (File.Exists(path)) throw new IOException(UiText.Format($"动画片段已存在：{asset}"));
                source = new AnimationClip { Name = Path.GetFileName(path)[..^ClipExtension.Length], RootObjectId = root.Id.ToString() };
                SetCommandClipDuration(source, args);
            }
            else source = LoadAnimationClip(asset!)!;
            CommitClipCommand(() =>
            {
                if (id == "clip.create") SaveAnimationAsset(path, source);
                if (component is null) root.Components.Add(SceneComponentTypes.CreateAnimation(animation));
                StopAnimationPreview();
                BindClip(root, animation, path);
                FocusCommandClip(root, animation);
                _clipFrame = 0;
            });
            return DescribeCommandClip(root, animation, source);
        }

        var clip = LoadAnimationClip(animation.ClipAsset) ?? throw new InvalidOperationException(UiText.Get("请选择动画片段"));
        if (id == "clip.get") return new { path = animation.ClipAsset, clip, tracks = DescribeClipTracks(clip) };
        if (id == "clip.state") return DescribeCommandClip(root, animation, clip);
        if (id is "clip.seek" or "clip.sample")
        {
            var seconds = ReadNumber(args, "seconds");
            var frame = ReadNumber(args, "frame");
            if (frame.HasValue == seconds.HasValue) throw new ArgumentException("frame | seconds");
            var at = frame ?? seconds!.Value * clip.FrameRate;
            if (at < 0 || at > clip.LengthFrames) throw new ArgumentOutOfRangeException("frame");
            if (id == "clip.sample")
            {
                var target = CommandClipTarget(root, args);
                var samples = AnimationSampling.Tracks(clip).ForTarget(root.Id, target.Id)
                    .Select(track => SampleCommandTrack(track, at, target.Transform.Mode == TransformMode.Grid)).ToArray();
                return new { targetId = target.Id.ToString(), frame = at, samples };
            }
            FocusCommandClip(root, animation);
            SeekAnimation((int)at, clip);
            _clipFrame = at;
            if (!animation.Recording) SetAnimationPreview(root.Id, animation.ClipAsset, at);
        }
        else if (id == "clip.play")
        {
            if (animation.Speed == 0) throw new InvalidOperationException(UiText.Get("播放速度不能为零"));
            FocusCommandClip(root, animation);
            if (!_clipPlaying)
            {
                if (animation.Recording) CommitClipCommand(() => ToggleAnimationPlayback(root, animation));
                else ToggleAnimationPlayback(root, animation);
            }
        }
        else
        {
            if (root.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
            var editFile = id != "clip.update" || args.TryGetProperty("frameRate", out _) || args.TryGetProperty("lengthFrames", out _);
            var copy = editFile ? JsonSerializer.Deserialize<AnimationClip>(JsonSerializer.Serialize(clip))! : clip;
            var speed = ReadNumber(args, "speed") ?? animation.Speed;
            if (speed is < -8 or > 8) throw new ArgumentOutOfRangeException("speed");
            if (id == "clip.update" && editFile) SetCommandClipDuration(copy, args);
            if (id == "clip.completeLoop" && CompleteLoopPose(copy) == 0)
                return DescribeCommandClip(root, animation, clip);
            CommitClipCommand(() =>
            {
                if (id == "clip.keys") ApplyCommandClipKeys(root, copy, args.GetProperty("edits"));
                if (id == "clip.track") ApplyCommandClipTrack(root, copy, args);
                if (editFile)
                {
                    var path = ResolveAnimationAssetPath(project.RootPath, animation.ClipAsset);
                    SaveAnimationAsset(path, copy);
                    _animationClips.Remove(path);
                }
                if (id == "clip.update" && (args.TryGetProperty("speed", out _) ||
                    args.TryGetProperty("loop", out _) || args.TryGetProperty("recording", out _)))
                {
                    animation.Speed = (float)speed;
                    animation.Loop = ReadBoolean(args, "loop") ?? animation.Loop;
                    animation.Recording = ReadBoolean(args, "recording") ?? animation.Recording;
                    SceneComponentTypes.WriteAnimation(component!, animation);
                    MarkSceneDocumentDirty();
                }
            });
            if (animation.Recording)
            {
                FocusCommandClip(root, animation);
                _timelineScenePreview = _timelineWeatherPlaying = false;
                StopAnimationPreview();
            }
            if (_clipScene == _sceneDocument && root.Id == _clipRootId && _clipFrame > copy.LengthFrames)
            {
                _clipFrame = copy.LengthFrames;
                if (_animationPreviewRootId == root.Id) SetAnimationPreview(root.Id, animation.ClipAsset, _clipFrame);
            }
            clip = copy;
        }
        return DescribeCommandClip(root, animation, clip);
    });

    private void FocusCommandClip(SceneObject root, AnimationComponentData animation)
    {
        _showAnimationWindow = true;
        _animationLinkedObjectId = root.Id;
        _animationWindowLocked = root.Id != _selectedSceneObjectId;
        SelectClipContext(root, animation);
    }

    private void CommitClipCommand(Action action)
    {
        if (_projectOperation.IsRunning || _worldLoadFailed)
            throw new InvalidOperationException(UiText.Get("请先完成项目和体素数据加载"));
        EnsureCellCommitReady();
        BeginEditorHistory();
        try { using (_historyFiles.Activate()) action(); }
        finally { EndEditorHistory(force: true); }
    }

    private static void SetCommandClipDuration(AnimationClip clip, JsonElement args)
    {
        clip.FrameRate = ReadInteger(args, "frameRate") ?? clip.FrameRate;
        clip.LengthFrames = ReadInteger(args, "lengthFrames") ?? clip.LengthFrames;
        if (clip.FrameRate is < 1 or > 240) throw new ArgumentOutOfRangeException("frameRate");
        if (clip.LengthFrames is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException("lengthFrames");
    }

    private static object[] DescribeClipTracks(AnimationClip clip) =>
        clip.Keyframes.GroupBy(key => KeyAddress.Of(key).Track).Select(group => (object)new
        {
            targetId = group.Key.ObjectId, component = group.Key.Component, parameter = group.Key.Parameter,
            count = group.Count(), first = group.Min(k => k.Frame), last = group.Max(k => k.Frame)
        }).ToArray();

    private object DescribeCommandClip(SceneObject root, AnimationComponentData animation, AnimationClip clip)
    {
        var frame = _clipScene == _sceneDocument && _clipRootId == root.Id && _clipAsset == animation.ClipAsset
            ? _clipFrame : animation.CurrentFrame;
        return new
        {
            id = root.Id.ToString(), name = root.Name, path = animation.ClipAsset, clip.RootObjectId,
            clip.FrameRate, clip.LengthFrames, frame, seconds = frame / clip.FrameRate, animation.Speed, animation.Loop,
            animation.Recording, preview = root.Id == _animationPreviewRootId, playing = IsAnimationPreviewPlaying(root),
            keyCount = clip.Keyframes.Count, tracks = DescribeClipTracks(clip)
        };
    }

    private static object SampleCommandTrack(AnimationSampling.Track track, double frame, bool grid)
    {
        if (track.Parameter == "VoxelData")
        {
            var key = track.At(frame, out _);
            return new { track.Component, track.Parameter, snapshotAsset = key?.SnapshotAsset, snapshotLocal = key?.SnapshotLocal };
        }
        if (grid && track.Parameter == "Position")
        {
            var p = track.SampleGridPosition(frame);
            return new { track.Component, track.Parameter, values = new[] { p.X, p.Y, p.Z } };
        }
        return new { track.Component, track.Parameter, values = track.Sample(frame) };
    }

    private SceneObject CommandClipTarget(SceneObject root, JsonElement args, string field = "targetId")
    {
        if (!args.TryGetProperty(field, out var target) && field == "targetId") return root;
        if (target.ValueKind != JsonValueKind.String || !StableId.TryParse(target.GetString(), out var id))
            throw new ArgumentException(field);
        return EnumerateAnimationObjects(root).FirstOrDefault(item => item.Id == id)
            ?? throw new ArgumentException(UiText.Format($"找不到对象：{id}"));
    }

    private static string CommandClipComponent(string parameter) => parameter switch
    {
        "Position" or "GridRotation" or "Rotation" or "Quaternion" => "Transform",
        "Scale" or "VoxelData" => "VoxelModel",
        "Intensity" or "Color" => "Light",
        "FieldOfView" or "FocalLength" => "Camera",
        "Visible" => "Object",
        _ => throw new ArgumentException(ClipParameterNames)
    };

    private static void RequireClipChannel(SceneObject target, string parameter)
    {
        var supported = parameter switch
        {
            "Position" => true,
            "GridRotation" => target.Transform.Mode == TransformMode.Grid,
            "Quaternion" or "Rotation" => target.Transform.Mode == TransformMode.Free,
            "VoxelData" => target.Components.Any(SceneComponentTypes.IsVoxelModel),
            _ => ReadAnimationProperty(target, CommandClipComponent(parameter), parameter) is not null
        };
        if (!supported) throw new ArgumentException(UiText.Get("变换与关键帧类型不匹配"));
    }

    private static int CommandClipFrame(JsonElement args, string field)
    {
        if (!args.TryGetProperty(field, out var node) || node.ValueKind != JsonValueKind.Number ||
            !node.TryGetInt32(out var frame) || frame is < 0 or > 1_000_000)
            throw new ArgumentOutOfRangeException(field);
        return frame;
    }

    private static void SetCommandCurve(AnimationKeyframe key, JsonElement edit)
    {
        static T ReadMode<T>(string? text) where T : struct, Enum =>
            Enum.GetNames<T>().Contains(text, StringComparer.OrdinalIgnoreCase) ? Enum.Parse<T>(text!, true)
                : throw new ArgumentException(string.Join('|', Enum.GetNames<T>()));
        if (IsDiscreteKey(key)) throw new ArgumentException(key.Parameter);
        var mode = ReadMode<AnimationInterpolation>(ReadString(edit, "mode"));
        var side = edit.TryGetProperty("side", out _) ? ReadMode<AnimationTransitionSide>(ReadString(edit, "side")) : AnimationTransitionSide.Both;
        var tangent = ReadNumber(edit, "tangent");
        if (edit.TryGetProperty("tangent", out _) && (mode != AnimationInterpolation.Bezier ||
            tangent is null or < -4 or > 4 || !double.IsFinite(tangent.Value))) throw new ArgumentException("tangent");
        key.TransitionSide = side;
        if (side != AnimationTransitionSide.Right)
        {
            key.LeftCurve.Mode = mode;
            if (tangent.HasValue) key.LeftCurve.RightTangent = (float)tangent;
        }
        if (side != AnimationTransitionSide.Left)
        {
            key.RightCurve.Mode = mode;
            if (tangent.HasValue) key.RightCurve.LeftTangent = (float)tangent;
        }
    }

    private static AnimationKeyframe CommandNumericKey(SceneObject target, string parameter, int frame, JsonElement edit)
    {
        if (!edit.TryGetProperty("values", out var node) || node.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("values");
        var size = parameter switch
        {
            "GridRotation" => 9, "Quaternion" => 4,
            "Position" or "Scale" or "Rotation" or "Color" => 3,
            "Intensity" or "FieldOfView" or "FocalLength" or "Visible" => 1,
            _ => throw new ArgumentException(parameter)
        };
        if (node.GetArrayLength() != size) throw new ArgumentException($"values[{size}]");
        var values = new float[size];
        for (var i = 0; i < size; ++i)
            if (node[i].ValueKind != JsonValueKind.Number || !node[i].TryGetSingle(out values[i]) || !float.IsFinite(values[i]))
                throw new ArgumentException("values");
        var valid = parameter switch
        {
            "GridRotation" => ReadAnimationGridRotation(values) is not null,
            "Quaternion" => AnimationSampling.ReadQuaternion(values).LengthSquared() is >= 1e-8F and <= float.MaxValue,
            "Scale" => values.All(v => v is >= .125F and <= 8),
            "Color" => values.All(v => v is >= 0 and <= 1),
            "Intensity" => values[0] is >= 0 and <= 1000,
            "Visible" => values[0] is 0 or 1,
            "FieldOfView" => values[0] is >= 20 and <= 120,
            "FocalLength" => values[0] is >= 1 and <= 500,
            _ => true
        };
        if (!valid) throw new ArgumentException(UiText.Get("关键帧数值无效"));
        var key = new AnimationKeyframe { Frame = frame, ComponentType = CommandClipComponent(parameter), Parameter = parameter, Values = values };
        if (target.Transform.Mode == TransformMode.Grid && parameter == "Position")
        {
            key.GridPosition = new long[3];
            for (var i = 0; i < 3; i++)
                if (!node[i].TryGetDecimal(out var n) || n != decimal.Truncate(n) || n < long.MinValue || n > long.MaxValue)
                    throw new ArgumentException("Position: Int64[3]");
                else key.GridPosition[i] = (long)n;
        }
        return key;
    }

    private static AnimationKeyframe CaptureCommandKey(SceneObject target, string parameter, int frame)
    {
        var type = CommandClipComponent(parameter);
        if (type == "Transform") return CreateTransformKey(target, frame, parameter);
        return new AnimationKeyframe
        {
            Frame = frame, ComponentType = type, Parameter = parameter,
            Values = parameter == "VoxelData" ? [] : ReadAnimationProperty(target, type, parameter) ?? throw new ArgumentException(parameter)
        };
    }

    private static AnimationKeyframe CloneCommandKey(AnimationKeyframe key) =>
        JsonSerializer.Deserialize<AnimationKeyframe>(JsonSerializer.Serialize(key))!;

    private void ApplyCommandClipKeys(SceneObject root, AnimationClip clip, JsonElement edits)
    {
        if (clip.Keyframes.Count == 0 && string.IsNullOrWhiteSpace(clip.RootObjectId)) clip.RootObjectId = root.Id.ToString();
        var keys = new Dictionary<KeyAddress, AnimationKeyframe>();
        foreach (var existing in clip.Keyframes) keys[KeyAddress.Of(existing)] = existing;
        var touched = new HashSet<KeyAddress>();
        var snapshots = new Dictionary<AnimationKeyframe, SceneObject>();
        var targets = EnumerateAnimationObjects(root).ToDictionary(o => o.Id);
        foreach (var edit in edits.EnumerateArray())
        {
            if (edit.ValueKind != JsonValueKind.Object) throw new ArgumentException("edits");
            var op = edit.TryGetProperty("op", out _) ? ReadString(edit, "op") : "set";
            string[] fields = op switch
            {
                "set" => ["values", "mode", "side", "tangent"],
                "capture" or "curve" => ["mode", "side", "tangent"],
                "move" or "copy" => ["toFrame"],
                "remove" => [],
                _ => throw new ArgumentException("op")
            };
            RequireAutomationArguments(edit, "clip.keys", ["op", "parameter", "targetId", "frame", .. fields]);
            var frame = CommandClipFrame(edit, "frame");
            var target = root;
            if (edit.TryGetProperty("targetId", out _) &&
                (!StableId.TryParse(ReadString(edit, "targetId"), out var id) || !targets.TryGetValue(id, out target)))
                throw new ArgumentException("targetId");
            var parameter = ReadString(edit, "parameter") ?? throw new ArgumentException(ClipParameterNames);
            var track = new ClipTrackId(AnimationTrackId(clip, root, target), CommandClipComponent(parameter), parameter);
            var address = new KeyAddress(track, frame);
            keys.TryGetValue(address, out var prior);
            if (op is not ("set" or "capture") && prior is null) throw new ArgumentException($"{parameter} @ {frame}");
            touched.Add(address);
            switch (op)
            {
                case "remove":
                    keys.Remove(address);
                    break;
                case "move" or "copy":
                    var next = address with { Frame = CommandClipFrame(edit, "toFrame") };
                    if (keys.ContainsKey(next)) throw new ArgumentException(UiText.Get("目标位置已有关键帧，未覆盖。"));
                    var copy = CloneCommandKey(prior!);
                    copy.Frame = next.Frame;
                    if (snapshots.TryGetValue(prior!, out var source)) snapshots[copy] = source;
                    if (op == "move") keys.Remove(address);
                    keys.Add(next, copy);
                    touched.Add(next);
                    clip.LengthFrames = Math.Max(clip.LengthFrames, next.Frame);
                    break;
                case "curve":
                    SetCommandCurve(prior!, edit);
                    break;
                default:
                    RequireClipChannel(target, parameter);
                    var key = op == "set" ? CommandNumericKey(target, parameter, frame, edit) : CaptureCommandKey(target, parameter, frame);
                    key.ObjectId = track.ObjectId;
                    if (prior is not null)
                    {
                        key.LeftCurve = prior.LeftCurve;
                        key.RightCurve = prior.RightCurve;
                        key.TransitionSide = prior.TransitionSide;
                    }
                    if (IsDiscreteKey(key)) key.RightCurve.Mode = AnimationInterpolation.Step;
                    if (edit.TryGetProperty("mode", out _) || edit.TryGetProperty("side", out _) || edit.TryGetProperty("tangent", out _))
                        SetCommandCurve(key, edit);
                    if (parameter == "VoxelData")
                    {
                        if (!_objectVoxels.TryGetWorld(target.Id, out _)) throw new InvalidOperationException(UiText.Get("当前对象的体素数据尚未加载"));
                        snapshots.Add(key, target);
                    }
                    keys[address] = key;
                    clip.LengthFrames = Math.Max(clip.LengthFrames, frame);
                    break;
            }
        }
        // 数值和碰撞检查全部通过后才为最终保留的体素帧写快照。
        clip.Keyframes.RemoveAll(key => touched.Contains(KeyAddress.Of(key)));
        foreach (var (address, key) in keys)
        {
            if (!touched.Contains(address)) continue;
            if (snapshots.TryGetValue(key, out var target))
            {
                var snapshot = WriteVoxelSnapshot(target, key.Frame);
                key.Values = snapshot.Values;
                key.SnapshotAsset = snapshot.SnapshotAsset;
                key.SnapshotLocal = snapshot.SnapshotLocal;
            }
            clip.Keyframes.Add(key);
        }
    }

    private void ApplyCommandClipTrack(SceneObject root, AnimationClip clip, JsonElement args)
    {
        var op = ReadString(args, "op");
        string[] fields = op switch
        {
            "remove" or "matchSpeed" => ["from", "to"],
            "move" or "copy" => ["from", "to", "offset"],
            "curve" => ["from", "to", "mode", "side", "tangent"],
            "rebind" => ["destinationId"],
            _ => throw new ArgumentException("op")
        };
        RequireAutomationArguments(args, "clip.track", ["id", "name", "commandId", "op", "targetId", "parameter", .. fields]);
        var parameter = ReadString(args, "parameter")!;
        var objectId = ReadString(args, "targetId") ?? root.Id.ToString();
        if (!StableId.TryParse(objectId, out var targetId)) throw new ArgumentException("targetId");
        var track = new ClipTrackId(targetId == root.Id ? AnimationTrackId(clip, root, root) : targetId.ToString(),
            CommandClipComponent(parameter), parameter);
        var first = args.TryGetProperty("from", out _) ? CommandClipFrame(args, "from") : 0;
        var last = args.TryGetProperty("to", out _) ? CommandClipFrame(args, "to") : 1_000_000;
        if (op == "matchSpeed")
        {
            MatchClipSpeeds(clip, key => key.Frame >= first && key.Frame <= last && KeyAddress.Of(key).Track == track);
            return;
        }
        var source = clip.Keyframes.Where(k => KeyAddress.Of(k).Track == track && k.Frame >= first && k.Frame <= last).ToArray();
        if (source.Length == 0) throw new ArgumentException($"{parameter} @ {first}–{last}");
        if (op == "curve")
        {
            foreach (var key in source) SetCommandCurve(key, args);
            return;
        }
        if (op != "copy")
        {
            var selected = source.ToHashSet();
            clip.Keyframes.RemoveAll(selected.Contains);
        }
        if (op == "remove") return;
        var destination = track.ObjectId;
        var offset = 0;
        if (op == "rebind")
        {
            var target = CommandClipTarget(root, args, "destinationId");
            RequireClipChannel(target, parameter);
            destination = AnimationTrackId(clip, root, target);
            if (clip.Keyframes.Any(k => KeyAddress.Of(k).Track == (track with { ObjectId = destination })))
                throw new ArgumentException(UiText.Get("目标位置已有关键帧，未覆盖。"));
        }
        else offset = ReadInteger(args, "offset") ?? throw new ArgumentException("offset");
        var occupied = clip.Keyframes.Select(KeyAddress.Of).ToHashSet();
        foreach (var key in source)
        {
            var next = op == "copy" ? CloneCommandKey(key) : key;
            if ((long)next.Frame + offset is < 0 or > 1_000_000) throw new ArgumentOutOfRangeException("offset");
            next.Frame += offset;
            next.ObjectId = destination;
            if (!occupied.Add(KeyAddress.Of(next))) throw new ArgumentException(UiText.Get("目标位置已有关键帧，未覆盖。"));
            clip.Keyframes.Add(next);
            if (op != "rebind") clip.LengthFrames = Math.Max(clip.LengthFrames, next.Frame);
        }
    }
}

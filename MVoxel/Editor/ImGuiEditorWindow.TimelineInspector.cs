using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private string[] _timelinePaths = [];
    private string[] _timelineClipPaths = [];
    private int? _timelineRateDraft;
    private static readonly (string Value, string Label)[] TimelineConditions =
        [("always", "始终"), ("visible", "对象可见"), ("hidden", "对象隐藏")];
    private static readonly (string Value, string Label)[] TimelineActions =
        [("visible", "显示对象"), ("hidden", "隐藏对象"), ("animation.play", "继续片段"), ("animation.stop", "暂停片段")];

    private string[] FindTimelineAssets(bool clips)
    {
        if (_project is null || !Directory.Exists(_project.AssetsPath)) return [];
        try
        {
            var root = clips ? _project.RootPath : _project.AssetsPath;
            return Directory.EnumerateFiles(_project.AssetsPath, clips ? "*.mvanim.json" : "*.mvtimeline.json",
                    new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus(UiText.Format($"读取时间轴资源失败：{ex.Message}"));
            return [];
        }
    }

    private static void TimelineInline(float width)
    {
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= right) ImGui.SameLine();
    }

    private static bool TimelineButton(string label, bool enabled = true)
    {
        var text = UiText.Get(label);
        TimelineInline(ImGui.CalcTextSize(text).X + ImGui.GetStyle().FramePadding.X * 2);
        ImGui.BeginDisabled(!enabled);
        var pressed = ImGui.Button(text);
        ImGui.EndDisabled();
        return pressed;
    }

    private static void TimelineField(string label, float width)
    {
        TimelineInline(width + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(UiText.Get(label)).X);
        ImGui.SetNextItemWidth(width);
    }

    private void DrawTimelineToolbar()
    {
        var temporary = string.IsNullOrEmpty(_timelineAssetPath);
        var label = temporary ? UiText.Get("临时时间轴") : _timelineAssetPath;
        var font = ImGui.GetFontSize();
        ImGui.SetNextItemWidth(Math.Min(font * 20, ImGui.GetContentRegionAvail().X));
        if (ImGui.BeginCombo("##TimelineAsset", TimelineIsDirty ? "* " + label : label))
        {
            if (ImGui.IsWindowAppearing()) _timelinePaths = FindTimelineAssets(false);
            if (ImGui.Selectable(UiText.Get("临时时间轴"), temporary)) RequestTimelineSwitch(string.Empty);
            foreach (var path in _timelinePaths)
                if (ImGui.Selectable(path, path == _timelineAssetPath)) RequestTimelineSwitch(path);
            ImGui.EndCombo();
        }
        if (TimelineButton("新建")) RequestTimelineSwitch(string.Empty, forceReload: true);
        if (TimelineButton("保存时间轴")) SaveTimelineAsset();
        if (TimelineButton("另存为")) SaveTimelineAsset(saveAs: true);
        if (TimelineButton("重载", !temporary)) RequestTimelineSwitch(_timelineAssetPath, forceReload: true);
        if (TimelineButton("撤销", _timelineUndo.Count > 0)) RestoreTimelineEdit(false);
        if (TimelineButton("重做", _timelineRedo.Count > 0)) RestoreTimelineEdit(true);

        // 拖动修改帧率仅在释放时换算一次，避免每经过一个整数就重采样、累积舍入偏差。
        var rate = _timelineRateDraft ?? _timelineAsset.FrameRate;
        ImGui.SetNextItemWidth(font * 4);
        if (ImGui.DragInt(UiText.Get("帧率"), ref rate, 1, 1, 240)) _timelineRateDraft = Math.Clamp(rate, 1, 240);
        if (!ImGui.IsItemActive() && _timelineRateDraft is { } draft)
        {
            _timelineRateDraft = null;
            if (draft != _timelineAsset.FrameRate)
            {
                BeginTimelineEdit();
                _timelineViewSpan = 0;
                SeekTimelineFrame(_timelineAsset.ChangeFrameRate(draft, _timelineFrame));
            }
        }
        var length = _timelineAsset.LengthFrames;
        TimelineField("总帧数", font * 6);
        if (ImGui.DragInt(UiText.Get("总帧数"), ref length, 1, 1, TimelineAsset.MaxFrame))
            ResizeTimeline(Math.Clamp(length, 1, TimelineAsset.MaxFrame));
        var seconds = _timelineAsset.LengthFrames / (float)_timelineAsset.FrameRate;
        TimelineField("总时长（秒）", font * 7);
        if (ImGui.DragFloat(UiText.Get("总时长（秒）"), ref seconds, .05F, 1F / _timelineAsset.FrameRate,
                TimelineAsset.MaxFrame / (float)_timelineAsset.FrameRate, "%.3f") && float.IsFinite(seconds))
            ResizeTimeline((int)Math.Clamp(Math.Round((double)seconds * _timelineAsset.FrameRate), 1, TimelineAsset.MaxFrame));
        TimelineInline(ImGui.CalcTextSize(UiText.Get("预览对象轨道")).X + ImGui.GetFrameHeightWithSpacing());
        if (ImGui.Checkbox(UiText.Get("预览对象轨道"), ref _timelineScenePreview)) StopAnimationPreview();

        if (ImGui.Button(UiText.Get(_timelineWeatherPlaying && !_timelineReverse ? "暂停" : "播放"))) ToggleTimelinePlayback(false);
        if (TimelineButton(_timelineWeatherPlaying && _timelineReverse ? "暂停倒放" : "倒放")) ToggleTimelinePlayback(true);
        if (TimelineButton("首帧")) SeekTimelineFrame(0);
        if (TimelineButton("上一帧")) SeekTimelineFrame(_timelineFrame - 1);
        if (TimelineButton("下一帧")) SeekTimelineFrame(_timelineFrame + 1);
        if (TimelineButton("末帧")) SeekTimelineFrame(_timelineAsset.LengthFrames);
        TimelineInline(ImGui.CalcTextSize(UiText.Get("循环预览")).X + ImGui.GetFrameHeightWithSpacing());
        ImGui.Checkbox(UiText.Get("循环预览"), ref _timelineRepeat);
        TimelineField("预览速度", font * 5);
        var speed = _timelinePlaybackSpeed;
        if (ImGui.DragFloat(UiText.Get("预览速度"), ref speed, .05F, .05F, 8, "%.2fx") && float.IsFinite(speed))
            _timelinePlaybackSpeed = Math.Clamp(speed, .05F, 8);

        var frame = _timelineFrame;
        ImGui.SetNextItemWidth(Math.Max(font * 4, ImGui.GetContentRegionAvail().X - font * 14));
        if (ImGui.SliderInt(UiText.Get("播放头"), ref frame, 0, _timelineAsset.LengthFrames)) SeekTimelineFrame(frame);
        TimelineInline(font * 9);
        ImGui.TextDisabled($"{_timelineFrame / (double)_timelineAsset.FrameRate:0.000} s");
        if (ImGui.Button(UiText.Get("添加启用区间")))
            AddTimelineTrack(new TimelineActivationRange
            {
                ObjectId = GetSelectedSceneObject()?.Id.ToString() ?? string.Empty, StartFrame = _timelineFrame, EndFrame = _timelineAsset.LengthFrames
            });
        if (TimelineButton("添加动画片段"))
        {
            var target = GetSelectedSceneObject();
            var component = target?.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
            var clip = new TimelineClipPlacement
            {
                ObjectId = target?.Id.ToString() ?? string.Empty, StartFrame = _timelineFrame, EndFrame = _timelineAsset.LengthFrames,
                ClipAsset = component is null ? string.Empty : SceneComponentTypes.ReadAnimation(component).ClipAsset
            };
            if (TimelineClipEnd(clip) is { } end) clip.EndFrame = end;
            AddTimelineTrack(clip);
        }
        if (TimelineButton("添加条件事件"))
            AddTimelineTrack(new TimelineEventMarker
            {
                TargetObjectId = GetSelectedSceneObject()?.Id.ToString() ?? string.Empty, Frame = _timelineFrame, Condition = "always", Action = "visible"
            });
        if (TimelineButton("放大", (_timelineViewSpan == 0 ? _timelineAsset.LengthFrames : _timelineViewSpan) > 1)) ZoomTimeline(true);
        if (TimelineButton("缩小", _timelineViewSpan > 0)) ZoomTimeline(false);
        if (TimelineButton("全览", _timelineViewSpan > 0)) _timelineViewSpan = _timelineViewStart = 0;
        if (_timelineViewSpan > 0)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderInt("##TimelineView", ref _timelineViewStart, 0, _timelineAsset.LengthFrames - _timelineViewSpan,
                $"{_timelineViewStart} – {_timelineViewStart + _timelineViewSpan}");
        }
    }

    private void ResizeTimeline(int length)
    {
        if (length == _timelineAsset.LengthFrames) return;
        BeginTimelineEdit(continuous: true);
        _timelineAsset.LengthFrames = length;
        SeekTimelineFrame(_timelineFrame);
    }

    private void ZoomTimeline(bool zoomIn)
    {
        var length = _timelineAsset.LengthFrames;
        var span = _timelineViewSpan > 0 ? _timelineViewSpan : length;
        span = zoomIn ? Math.Max(1, span / 2) : Math.Min(length, span * 2);
        _timelineViewStart = Math.Clamp(_timelineFrame - span / 2, 0, length - span);
        _timelineViewSpan = span == length ? 0 : span;
    }

    private int? TimelineClipEnd(TimelineClipPlacement placement)
    {
        if (string.IsNullOrWhiteSpace(placement.ClipAsset) || placement.Speed == 0) return null;
        try
        {
            var clip = LoadAnimationClip(placement.ClipAsset);
            if (clip is null) return null;
            var duration = clip.LengthFrames * (double)_timelineAsset.FrameRate / Math.Max(1, clip.FrameRate) / Math.Abs(placement.Speed);
            return (int)Math.Clamp(placement.StartFrame + Math.Max(1, Math.Ceiling(duration)), 0, TimelineAsset.MaxFrame);
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            SetStatus(UiText.Format($"读取时间轴资源失败：{ex.Message}"));
            return null;
        }
    }

    private SceneObject? TimelineObject(string id, bool allowName)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return Guid.TryParse(id, out var guid) ? _sceneDocument?.Objects.FirstOrDefault(item => item.Id.Value == guid)
            : allowName ? _sceneDocument?.Objects.FirstOrDefault(item => item.Name == id) : null;
    }

    private string DrawTimelineObjectSelector(string id, bool allowName)
    {
        var selected = TimelineObject(id, allowName);
        var label = selected?.Name ?? (string.IsNullOrWhiteSpace(id) ? UiText.Get("选择对象") : UiText.Format($"找不到对象：{id}"));
        if (ImGui.BeginCombo(UiText.Get("对象"), label))
        {
            if (_sceneDocument is not null)
                foreach (var item in _sceneDocument.Objects)
                    if (ImGui.Selectable($"{item.Name}##{item.Id}", item == selected)) id = item.Id.ToString();
            ImGui.EndCombo();
        }
        if (TimelineButton("使用当前选择", GetSelectedSceneObject() is not null)) id = GetSelectedSceneObject()!.Id.ToString();
        return id;
    }

    private static string TimelineChoice(string label, string value, (string Value, string Label)[] options)
    {
        var name = options.FirstOrDefault(item => item.Value == value.Trim().ToLowerInvariant()).Label;
        if (ImGui.BeginCombo(UiText.Get(label), name is null ? value : UiText.Get(name)))
        {
            foreach (var option in options)
                if (ImGui.Selectable(UiText.Get(option.Label), option.Label == name)) value = option.Value;
            ImGui.EndCombo();
        }
        return value;
    }

    private void DrawTimelineInspector()
    {
        var track = TimelineTrackAt(_timelineSelection);
        if (track is null)
        {
            ImGui.TextDisabled(UiText.Get("点选轨道以编辑，拖动色块移动，拖动两端调整区间。"));
            return;
        }
        ImGui.PushID(_timelineSelection);
        var (start, end) = TimelineTrackFrames(track);
        if (ImGui.Button(UiText.Get("定位起点"))) SeekTimelineFrame(start);
        if (track is not TimelineEventMarker && TimelineButton("定位终点")) SeekTimelineFrame(end);
        if (TimelineButton("上移轨道", track.GetType() == TimelineTrackAt(_timelineSelection - 1)?.GetType())) MoveTimelineTrack(-1);
        if (TimelineButton("下移轨道", track.GetType() == TimelineTrackAt(_timelineSelection + 1)?.GetType())) MoveTimelineTrack(1);
        if (TimelineButton("复制到播放头")) DuplicateTimelineTrack();
        if (TimelineButton("删除轨道")) DeleteTimelineTrack();
        if (!ReferenceEquals(track, TimelineTrackAt(_timelineSelection)))
        {
            ImGui.PopID();
            return;
        }

        var targetId = track switch
        {
            TimelineActivationRange range => range.ObjectId,
            TimelineClipPlacement clip => clip.ObjectId,
            TimelineEventMarker marker => marker.TargetObjectId,
            _ => string.Empty
        };
        var newTarget = DrawTimelineObjectSelector(targetId, track is TimelineEventMarker);
        if (newTarget != targetId)
        {
            BeginTimelineEdit();
            switch (track)
            {
                case TimelineActivationRange range: range.ObjectId = newTarget; break;
                case TimelineClipPlacement clip: clip.ObjectId = newTarget; break;
                case TimelineEventMarker marker: marker.TargetObjectId = newTarget; break;
            }
        }
        var length = _timelineAsset.LengthFrames;
        var single = track is TimelineEventMarker;
        var width = ImGui.GetFontSize() * 6;
        ImGui.SetNextItemWidth(width);
        var changed = ImGui.DragInt(UiText.Get(single ? "事件帧" : "起始帧"), ref start, 1, 0, length);
        if (TimelineButton("设为当前帧")) { start = _timelineFrame; changed = true; }
        if (changed)
        {
            start = Math.Clamp(start, 0, length);
            end = single ? start : Math.Max(start, end);
        }
        if (!single)
        {
            TimelineField("结束帧", width);
            var endChanged = ImGui.DragInt(UiText.Get("结束帧"), ref end, 1, 0, length);
            if (TimelineButton("在此结束")) { end = _timelineFrame; endChanged = true; }
            if (endChanged)
            {
                end = Math.Clamp(end, start, Math.Max(start, length));
                changed = true;
            }
        }
        if (changed && (start, end) != TimelineTrackFrames(track))
        {
            BeginTimelineEdit(continuous: true);
            SetTimelineTrackFrames(track, start, end);
        }
        if (end < start)
            ImGui.TextDisabled(track is TimelineActivationRange
                ? UiText.Format($"对象启用轨道第 {_timelineSelection + 1} 条结束帧早于起始帧")
                : UiText.Format($"动画片段轨道第 {_timelineSelection - _timelineAsset.ActivationRanges.Count + 1} 条结束帧早于起始帧"));
        if (end > length || start > length)
        {
            ImGui.TextDisabled(UiText.Get("轨道超出播放范围"));
            if (TimelineButton("延长时间轴")) ResizeTimeline(Math.Max(start, end));
        }
        else if (start == length)
            ImGui.TextDisabled(UiText.Get("末帧是时间轴终点，视频不采样此帧。"));
        switch (track)
        {
            case TimelineActivationRange range:
                var enabled = range.Enabled;
                if (ImGui.Checkbox(UiText.Get("启用"), ref enabled)) { BeginTimelineEdit(); range.Enabled = enabled; }
                break;
            case TimelineClipPlacement clip:
                DrawTimelineClip(clip);
                break;
            case TimelineEventMarker marker:
                var condition = TimelineChoice("条件", marker.Condition.Length == 0 ? "always" : marker.Condition, TimelineConditions);
                var action = TimelineChoice("动作", marker.Action, TimelineActions);
                if (condition != (marker.Condition.Length == 0 ? "always" : marker.Condition) || action != marker.Action)
                {
                    BeginTimelineEdit();
                    marker.Condition = condition;
                    marker.Action = action;
                }
                break;
        }
        ImGui.PopID();
    }

    private void DrawTimelineClip(TimelineClipPlacement clip)
    {
        var empty = string.IsNullOrWhiteSpace(clip.ClipAsset);
        if (ImGui.BeginCombo(UiText.Get("片段"), empty ? UiText.Get("选择动画片段") : clip.ClipAsset))
        {
            if (ImGui.IsWindowAppearing()) _timelineClipPaths = FindTimelineAssets(true);
            foreach (var path in _timelineClipPaths)
            {
                if (!ImGui.Selectable(path, path == clip.ClipAsset) || path == clip.ClipAsset) continue;
                BeginTimelineEdit();
                clip.ClipAsset = path;
                if (empty && TimelineClipEnd(clip) is { } end)
                {
                    clip.EndFrame = end;
                    _timelineAsset.LengthFrames = Math.Max(_timelineAsset.LengthFrames, end);
                }
            }
            if (_timelineClipPaths.Length == 0) ImGui.TextDisabled(UiText.Get("没有动画片段"));
            ImGui.EndCombo();
        }
        var speed = clip.Speed;
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 6);
        if (ImGui.DragFloat(UiText.Get("速度"), ref speed, .05F, -8, 8, "%.2fx") && float.IsFinite(speed))
        {
            BeginTimelineEdit(continuous: true);
            clip.Speed = Math.Clamp(speed, -8, 8);
        }
        var loop = clip.Loop;
        TimelineInline(ImGui.CalcTextSize(UiText.Get("循环")).X + ImGui.GetFrameHeightWithSpacing());
        if (ImGui.Checkbox(UiText.Get("循环"), ref loop)) { BeginTimelineEdit(); clip.Loop = loop; }
        if (TimelineButton("匹配片段时长", !empty && clip.Speed != 0) && TimelineClipEnd(clip) is { } clipEnd)
        {
            BeginTimelineEdit();
            clip.EndFrame = clipEnd;
            _timelineAsset.LengthFrames = Math.Max(_timelineAsset.LengthFrames, clipEnd);
        }
    }
}

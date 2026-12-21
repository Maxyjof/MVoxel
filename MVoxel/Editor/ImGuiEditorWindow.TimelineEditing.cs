using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Editor.Settings;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private sealed record TimelineEdit(string State, int Selection, int Frame);
    private readonly List<TimelineEdit> _timelineUndo = [];
    private readonly List<TimelineEdit> _timelineRedo = [];
    private string? _timelineState;
    private string TimelineState => _timelineState ??= JsonSerializer.Serialize(_timelineAsset);
    private bool _timelineCoalescing;
    private int _timelineSelection = -1;
    private int _timelineFocusedFrame = -1;
    private bool _timelineScenePreview = true;
    private bool _timelineRepeat;
    private bool _timelineReverse;
    private float _timelinePlaybackSpeed = 1;
    private int _timelineViewStart;
    private int _timelineViewSpan;
    private bool _timelineRevealSelection;

    private void ResetTimelineEditing()
    {
        _timelineUndo.Clear();
        _timelineRedo.Clear();
        _timelineState = null;
        _timelineRateDraft = null;
        _timelineDrag = TimelineDrag.None;
        _timelineSelection = -1;
        _timelineCoalescing = _timelineRevealSelection = false;
        _timelineViewSpan = _timelineViewStart = 0;
        _timelineReverse = _timelineRepeat = false;
        _timelinePlaybackSpeed = 1;
        _timelineScenePreview = true;
    }

    private void RemapOpenTimelineAssets(string oldPath, string newPath)
    {
        string Remap(string path)
        {
            if (string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase)) return newPath;
            return path.StartsWith(oldPath + "/", StringComparison.OrdinalIgnoreCase)
                ? newPath + path[oldPath.Length..] : path;
        }
        bool Rewrite(TimelineAsset timeline)
        {
            var changed = false;
            foreach (var clip in timeline.Clips)
            {
                var path = clip.ClipAsset.Replace('\\', '/');
                var prefix = path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ? path[..7] : "";
                var updated = prefix + Remap(path[prefix.Length..]);
                if (path == updated) continue;
                clip.ClipAsset = updated;
                changed = true;
            }
            return changed;
        }
        string RewriteState(string state)
        {
            if (state.Length == 0) return state;
            var snapshot = JsonSerializer.Deserialize<TimelineAsset>(state)!;
            return Rewrite(snapshot) ? JsonSerializer.Serialize(snapshot) : state;
        }
        _timelineAssetPath = Remap(_timelineAssetPath);
        if (!oldPath.EndsWith(".mvanim.json", StringComparison.OrdinalIgnoreCase) &&
            _project is not null && !Directory.Exists(Path.Combine(_project.AssetsPath, newPath))) return;
        if (Rewrite(_timelineAsset)) _timelineState = null;
        _timelineSavedState = RewriteState(_timelineSavedState);
        foreach (var history in new[] { _timelineUndo, _timelineRedo })
            for (var i = 0; i < history.Count; ++i)
                history[i] = history[i] with { State = RewriteState(history[i].State) };
    }

    // 仅在内容变化时创建快照。拖动、文本输入等连续操作合并为一次撤销。
    private void BeginTimelineEdit(bool continuous = false)
    {
        if (!continuous || !_timelineCoalescing)
        {
            _timelineUndo.Add(new(TimelineState, _timelineSelection, _timelineFrame));
            long chars = 0;
            for (var i = _timelineUndo.Count - 1; i >= 0; --i)
            {
                chars += _timelineUndo[i].State.Length;
                if (_timelineUndo.Count - i <= 64 && (chars <= 8_000_000 || i == _timelineUndo.Count - 1)) continue;
                _timelineUndo.RemoveRange(0, i + 1);
                break;
            }
        }
        _timelineCoalescing = continuous;
        _timelineRedo.Clear();
        _timelineState = null;
        _timelineWeatherPlaying = false;
    }

    private void RestoreTimelineEdit(bool redo)
    {
        var source = redo ? _timelineRedo : _timelineUndo;
        if (source.Count == 0) return;
        var edit = source[^1];
        source.RemoveAt(source.Count - 1);
        (redo ? _timelineUndo : _timelineRedo).Add(new(TimelineState, _timelineSelection, _timelineFrame));
        _timelineAsset = JsonSerializer.Deserialize<TimelineAsset>(edit.State)!;
        _timelineState = edit.State;
        _timelineSelection = edit.Selection;
        _timelineRevealSelection = true;
        _timelineCoalescing = false;
        SeekTimelineFrame(edit.Frame);
    }

    private bool TryHandleTimelineShortcut()
    {
        var io = ImGui.GetIO();
        if (!_showTimelineWindow || _project is null || _timelineFocusedFrame != ImGui.GetFrameCount() - 1 ||
            _afterTimelineConfirmation is not null) return false;
        var scheme = _editorSettings.ActiveScheme();
        if (ShortcutBindingRouter.IsPressed(scheme, "edit.undo")) RestoreTimelineEdit(false);
        else if (ShortcutBindingRouter.IsPressed(scheme, "edit.redo") || ShortcutBindingRouter.IsPressed(scheme, "edit.redoAlternate")) RestoreTimelineEdit(true);
        else if (ShortcutBindingRouter.IsPressed(scheme, "project.save")) SaveTimelineAsset();
        else if (ShortcutBindingRouter.IsPressed(scheme, "edit.delete")) DeleteTimelineTrack();
        else if (io.KeyCtrl && ImGui.IsKeyPressed(ImGuiKey.D, false)) DuplicateTimelineTrack();
        else if (ShortcutBindingRouter.IsDown(scheme, "edit.undo") || ShortcutBindingRouter.IsDown(scheme, "edit.redo") ||
                 ShortcutBindingRouter.IsDown(scheme, "edit.redoAlternate")) return true;
        else if (io.KeyAlt || io.KeyCtrl) return false;
        else if (ImGui.IsKeyPressed(ImGuiKey.Space, false)) ToggleTimelinePlayback(_timelineReverse);
        else if (ImGui.IsKeyPressed(ImGuiKey.LeftArrow)) SeekTimelineFrame(io.KeyShift ? FindTimelineBoundary(false) : _timelineFrame - 1);
        else if (ImGui.IsKeyPressed(ImGuiKey.RightArrow)) SeekTimelineFrame(io.KeyShift ? FindTimelineBoundary(true) : _timelineFrame + 1);
        else if (ImGui.IsKeyPressed(ImGuiKey.Home)) SeekTimelineFrame(0);
        else if (ImGui.IsKeyPressed(ImGuiKey.End)) SeekTimelineFrame(_timelineAsset.LengthFrames);
        else return false;
        return true;
    }

    private void SeekTimelineFrame(int frame)
    {
        StopAnimationPreview();
        _timelineWeatherPlaying = false;
        _timelineWeatherFrame = _timelineFrame = Math.Clamp(frame, 0, _timelineAsset.LengthFrames);
        FollowTimelineFrame();
    }

    private void FollowTimelineFrame()
    {
        var length = _timelineAsset.LengthFrames;
        if (_timelineViewSpan <= 0 || _timelineViewSpan >= length) _timelineViewSpan = _timelineViewStart = 0;
        else if (_timelineFrame < _timelineViewStart || _timelineFrame > _timelineViewStart + _timelineViewSpan ||
                 _timelineViewStart + _timelineViewSpan > length)
            _timelineViewStart = Math.Clamp(_timelineFrame - _timelineViewSpan / 2, 0, length - _timelineViewSpan);
    }

    private void ToggleTimelinePlayback(bool reverse)
    {
        if (_timelineWeatherPlaying && reverse == _timelineReverse)
        {
            _timelineWeatherPlaying = false;
            return;
        }
        StopAnimationPreview();
        _timelineReverse = reverse;
        if (reverse && _timelineFrame <= 0) _timelineFrame = _timelineAsset.LengthFrames;
        else if (!reverse && _timelineFrame >= _timelineAsset.LengthFrames) _timelineFrame = 0;
        _timelineWeatherFrame = _timelineFrame;
        _timelineWeatherPlaying = true;
        FollowTimelineFrame();
    }

    private void AdvanceTimelineWeather(double elapsed)
    {
        if (!_showTimelineWindow) _timelineWeatherPlaying = false;
        if (!_timelineWeatherPlaying || _project is null || !double.IsFinite(elapsed) || elapsed <= 0) return;
        var length = _timelineAsset.LengthFrames;
        _timelineWeatherFrame += elapsed * _timelineAsset.FrameRate * _timelinePlaybackSpeed * (_timelineReverse ? -1 : 1);
        if (_timelineReverse ? _timelineWeatherFrame <= 0 : _timelineWeatherFrame >= length)
        {
            if (_timelineRepeat)
                _timelineWeatherFrame = _timelineReverse
                    ? length - (-_timelineWeatherFrame % length)
                    : _timelineWeatherFrame % length;
            else
            {
                _timelineWeatherFrame = _timelineReverse ? 0 : length;
                _timelineWeatherPlaying = false;
            }
        }
        _timelineFrame = (int)(_timelineReverse ? Math.Ceiling(_timelineWeatherFrame) : Math.Floor(_timelineWeatherFrame));
        FollowTimelineFrame();
    }

    private int TimelineTrackCount => _timelineAsset.ActivationRanges.Count + _timelineAsset.Clips.Count + _timelineAsset.Events.Count;

    private object? TimelineTrackAt(int index)
    {
        if (index < 0) return null;
        if (index < _timelineAsset.ActivationRanges.Count) return _timelineAsset.ActivationRanges[index];
        index -= _timelineAsset.ActivationRanges.Count;
        if (index < _timelineAsset.Clips.Count) return _timelineAsset.Clips[index];
        return _timelineAsset.Events.ElementAtOrDefault(index - _timelineAsset.Clips.Count);
    }

    private static (int Start, int End) TimelineTrackFrames(object track) => track switch
    {
        TimelineActivationRange range => (range.StartFrame, range.EndFrame),
        TimelineClipPlacement clip => (clip.StartFrame, clip.EndFrame),
        TimelineEventMarker marker => (marker.Frame, marker.Frame),
        _ => throw new ArgumentException(nameof(track))
    };

    private static void SetTimelineTrackFrames(object track, int start, int end)
    {
        switch (track)
        {
            case TimelineActivationRange range: (range.StartFrame, range.EndFrame) = (start, end); break;
            case TimelineClipPlacement clip: (clip.StartFrame, clip.EndFrame) = (start, end); break;
            case TimelineEventMarker marker: marker.Frame = start; break;
        }
    }

    private int FindTimelineBoundary(bool next)
    {
        var nearest = next ? _timelineAsset.LengthFrames : 0;
        void Consider(int value)
        {
            if (next ? value > _timelineFrame && value < nearest : value < _timelineFrame && value > nearest)
                nearest = value;
        }
        for (var i = 0; i < TimelineTrackCount; i++)
        {
            var (start, end) = TimelineTrackFrames(TimelineTrackAt(i)!);
            Consider(start);
            Consider(end);
        }
        return nearest;
    }

    private void AddTimelineTrack(object track)
    {
        BeginTimelineEdit();
        switch (track)
        {
            case TimelineActivationRange range:
                _timelineAsset.ActivationRanges.Add(range);
                _timelineSelection = _timelineAsset.ActivationRanges.Count - 1;
                break;
            case TimelineClipPlacement clip:
                _timelineAsset.Clips.Add(clip);
                _timelineSelection = _timelineAsset.ActivationRanges.Count + _timelineAsset.Clips.Count - 1;
                break;
            case TimelineEventMarker marker:
                _timelineAsset.Events.Add(marker);
                _timelineSelection = TimelineTrackCount - 1;
                break;
        }
        _timelineRevealSelection = true;
        _timelineAsset.LengthFrames = Math.Max(_timelineAsset.LengthFrames, TimelineTrackFrames(track).End);
    }

    private void DuplicateTimelineTrack()
    {
        var track = TimelineTrackAt(_timelineSelection);
        if (track is null) return;
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(track), track.GetType())!;
        var (start, end) = TimelineTrackFrames(copy);
        var duration = Math.Max(0, end - start);
        var frame = Math.Min(_timelineFrame, TimelineAsset.MaxFrame - duration);
        SetTimelineTrackFrames(copy, frame, frame + duration);
        AddTimelineTrack(copy);
    }

    private void DeleteTimelineTrack()
    {
        var track = TimelineTrackAt(_timelineSelection);
        if (track is null) return;
        BeginTimelineEdit();
        switch (track)
        {
            case TimelineActivationRange range: _timelineAsset.ActivationRanges.Remove(range); break;
            case TimelineClipPlacement clip: _timelineAsset.Clips.Remove(clip); break;
            case TimelineEventMarker marker: _timelineAsset.Events.Remove(marker); break;
        }
        _timelineSelection = -1;
    }

    private void MoveTimelineTrack(int direction)
    {
        var index = _timelineSelection;
        var track = TimelineTrackAt(index);
        if (track is null || track.GetType() != TimelineTrackAt(index + direction)?.GetType()) return;
        BeginTimelineEdit();
        void Swap<T>(List<T> list, int i) => (list[i], list[i + direction]) = (list[i + direction], list[i]);
        var ranges = _timelineAsset.ActivationRanges.Count;
        switch (track)
        {
            case TimelineActivationRange: Swap(_timelineAsset.ActivationRanges, index); break;
            case TimelineClipPlacement: Swap(_timelineAsset.Clips, index - ranges); break;
            case TimelineEventMarker: Swap(_timelineAsset.Events, index - ranges - _timelineAsset.Clips.Count); break;
        }
        _timelineSelection += direction;
        _timelineRevealSelection = true;
    }
}

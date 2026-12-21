using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private readonly record struct ClipTrackId(string ObjectId, string Component, string Parameter);
    private readonly record struct KeyAddress(ClipTrackId Track, int Frame)
    {
        internal static KeyAddress Of(AnimationKeyframe key) =>
            new(new(key.ObjectId, key.ComponentType, key.Parameter), key.Frame);
    }
    private sealed record ClipRow(ClipTrackId Track, int[] Frames);
    private readonly HashSet<KeyAddress> _clipSelection = [];
    private readonly Dictionary<KeyAddress, AnimationKeyframe> _clipKeys = [];
    private AnimationClip? _clipIndexSource;
    private ClipRow[] _clipRows = [];
    private int[] _clipFrames = [];
    private int _clipViewStart;
    private int _clipViewSize;
    private KeyAddress? _clipAnchor;
    private KeyAddress? _clipDrag;
    private bool _clipScrubbing;
    private int _clipDragOffset;
    private AnimationKeyframe[] _clipClipboard = [];
    private string _clipFilter = "";

    private void ResetClipSelection()
    {
        _clipSelection.Clear();
        _clipDrag = _clipAnchor = null;
        _clipScrubbing = false;
        _clipClipboard = [];
        _clipFilter = "";
        _clipViewStart = _clipViewSize = 0;
        _clipIndexSource = _clipSettingsSource = null;
        _clipEditSource = null;
        _clipKeys.Clear();
        _clipRows = [];
        _clipFrames = [];
    }

    // 只在文件版本变化时整理轨道。同轨同帧按运行时规则显示最后一键。
    private void PrepareClipTracks(AnimationClip clip)
    {
        if (_clipIndexSource == clip) return;
        _clipIndexSource = clip;
        _clipKeys.Clear();
        foreach (var key in clip.Keyframes) _clipKeys[KeyAddress.Of(key)] = key;
        _clipRows = _clipKeys.Keys.GroupBy(k => k.Track)
            .Select(group => new ClipRow(group.Key, group.Select(k => k.Frame).Order().ToArray())).ToArray();
        _clipFrames = _clipKeys.Keys.Select(k => k.Frame).Distinct().Order().ToArray();
        _clipSelection.RemoveWhere(k => !_clipKeys.ContainsKey(k) || k.Frame > clip.LengthFrames);
        if (_clipAnchor is { } anchor && !_clipSelection.Contains(anchor)) _clipAnchor = null;
        _clipDrag = null;
    }

    private void DrawClipTracks(SceneObject root, SceneObject[] objects, AnimationComponentData animation, AnimationClip clip)
    {
        ImGui.Separator();
        if (_clipRows.Length == 0 && _clipClipboard.Length == 0)
        {
            ImGui.TextDisabled(UiText.Get("请在当前帧插入第一个关键帧。"));
            return;
        }
        var names = objects.ToDictionary(o => o.Id.ToString(), o => o.Name);
        if (!string.IsNullOrWhiteSpace(clip.RootObjectId)) names[clip.RootObjectId] = root.Name;
        string Label(ClipRow row) => $"{ClipParameterLabel(row.Track.Parameter)} · {names.GetValueOrDefault(row.Track.ObjectId) ?? UiText.Get("未绑定")}";
        var font = ImGui.GetFontSize();
        ImGui.SetNextItemWidth(Math.Min(font * 11, ImGui.GetContentRegionAvail().X));
        if (ImGui.InputTextWithHint("##filterTracks", UiText.Get("筛选轨道"), ref _clipFilter, 128))
            _clipSelection.Clear();
        var rows = string.IsNullOrWhiteSpace(_clipFilter) ? _clipRows :
            _clipRows.Where(row => Label(row).Contains(_clipFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (_clipViewSize <= 0) _clipViewSize = clip.LengthFrames;
        var previousSize = _clipViewSize;
        if (ClipButton(UiText.Get("放大"))) _clipViewSize = Math.Max(1, _clipViewSize / 2);
        if (ClipButton(UiText.Get("缩小"))) _clipViewSize *= 2;
        if (ClipButton(UiText.Get("适配"))) _clipViewSize = clip.LengthFrames;
        _clipViewSize = Math.Clamp(_clipViewSize, 1, clip.LengthFrames);
        if (_clipViewSize != previousSize || (_clipPlaying && (_clipFrame < _clipViewStart || _clipFrame > _clipViewStart + _clipViewSize)))
            _clipViewStart = (int)_clipFrame - _clipViewSize / 2;
        _clipViewStart = Math.Clamp(_clipViewStart, 0, clip.LengthFrames - _clipViewSize);
        if (_clipViewSize < clip.LengthFrames)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderInt("##clipRange", ref _clipViewStart, 0, clip.LengthFrames - _clipViewSize,
                $"%d – {_clipViewStart + _clipViewSize}");
            _clipViewStart = Math.Clamp(_clipViewStart, 0, clip.LengthFrames - _clipViewSize);
        }
        var line = ImGui.GetFrameHeight();
        var height = Math.Min(9, rows.Length + 1) * line + ImGui.GetStyle().WindowPadding.Y * 2 + 2 * ImGui.GetStyle().ChildBorderSize;
        if (ImGui.BeginChild("##clipRows", new Vector2(0, height), ImGuiChildFlags.Borders))
        {
            try { DrawClipCanvas(root, animation, clip, rows, Label); }
            finally { ImGui.EndChild(); }
        }
        else ImGui.EndChild();

        if (ClipButton(UiText.Get("全选"), true) || _clipCommand == ImGuiKey.A)
        {
            _clipSelection.Clear();
            foreach (var row in rows)
                foreach (var frame in row.Frames)
                    if (frame <= clip.LengthFrames) _clipSelection.Add(new(row.Track, frame));
        }
        if (ClipButton(UiText.Get("复制")) || _clipCommand == ImGuiKey.C)
        {
            _clipClipboard = _clipSelection.Where(_clipKeys.ContainsKey).Select(k => _clipKeys[k]).ToArray();
            SetStatus(UiText.Format($"已复制 {_clipClipboard.Length} 个关键帧"));
        }
        if (ClipButton(UiText.Get("粘贴")) || _clipCommand == ImGuiKey.V)
        {
            if (_clipClipboard.Length > 0)
                ChangeKeyTimes(root, animation, clip, _clipClipboard, (int)_clipFrame - _clipClipboard.Min(k => k.Frame), false);
        }
        if ((ClipButton(UiText.Get("删除所选")) || _clipCommand == ImGuiKey.Delete) && _clipSelection.Count > 0)
        {
            if (EditAnimationClip(root, animation, copy => copy.Keyframes.RemoveAll(k => _clipSelection.Contains(KeyAddress.Of(k)))))
                _clipSelection.Clear();
        }
        ClipSameLine(font * 9);
        ImGui.TextDisabled(UiText.Format($"已选 {_clipSelection.Count} / {_clipKeys.Count}"));
        if (_clipSelection.Count > 0 && ClipButton(UiText.Get("补间插帧")))
            InsertSampledKeys(root, animation, clip);
        if (_clipSelection.Count == 1 && _clipSelection.First() is { } selected &&
            !names.ContainsKey(selected.Track.ObjectId) && objects.FirstOrDefault(o => o.Id == _clipTargetId) is { } target &&
            ClipButton(UiText.Get("绑定到当前节点")))
            BindMissingTrack(root, target, animation, clip, selected.Track);
    }

    // 直接插入变换采用编辑场景，补间插帧则读取采样器的结果，不修改场景姿态。
    private void InsertSampledKeys(SceneObject root, AnimationComponentData animation, AnimationClip clip)
    {
        var frame = (int)_clipFrame;
        var keys = new List<AnimationKeyframe>();
        foreach (var track in _clipSelection.Select(k => k.Track).Distinct())
        {
            if (_clipKeys.ContainsKey(new(track, frame)) || !StableId.TryParse(track.ObjectId, out var id)) continue;
            if (track.ObjectId == clip.RootObjectId) id = root.Id;
            var source = AnimationSampling.Tracks(clip).ForTarget(root.Id, id)
                .FirstOrDefault(t => t.Component == track.Component && t.Parameter == track.Parameter);
            if (source is null) continue;
            var previous = source.At(frame, out var next);
            if (previous is null && track.Parameter == "VoxelData") continue;
            var key = JsonSerializer.Deserialize<AnimationKeyframe>(JsonSerializer.Serialize(previous ?? next))!;
            key.Frame = frame;
            if (source.HasGridPosition)
            {
                var p = source.SampleGridPosition(frame);
                key.GridPosition = [p.X, p.Y, p.Z];
                key.Values = [p.X, p.Y, p.Z];
            }
            else if (track.Parameter != "VoxelData") key.Values = source.Sample(frame);
            keys.Add(key);
        }
        if (keys.Count == 0) { SetStatus(UiText.Get("当前帧无可插入的补间值。")); return; }
        if (!EditAnimationClip(root, animation, copy => copy.Keyframes.AddRange(keys))) return;
        _clipSelection.Clear();
        _clipSelection.UnionWith(keys.Select(KeyAddress.Of));
        SeekAnimation(frame, clip);
    }

    private void BindMissingTrack(SceneObject root, SceneObject target, AnimationComponentData animation,
        AnimationClip clip, ClipTrackId track)
    {
        var compatible = (track.Component, track.Parameter) switch
        {
            ("Transform", "Position") => true,
            ("Transform", "Quaternion" or "Rotation") => target.Transform.Mode == TransformMode.Free,
            ("Transform", "GridRotation") => target.Transform.Mode == TransformMode.Grid,
            ("VoxelModel", "VoxelData") => target.Components.Any(SceneComponentTypes.IsVoxelModel),
            _ => ReadAnimationProperty(target, track.Component, track.Parameter) is not null
        };
        var destination = track with { ObjectId = AnimationTrackId(clip, root, target) };
        if (!compatible || _clipRows.Any(r => r.Track == destination))
        {
            SetStatus(UiText.Get("当前节点不支持该属性或已有同名轨道。"));
            return;
        }
        if (EditAnimationClip(root, animation, copy =>
            {
                foreach (var key in copy.Keyframes)
                    if (KeyAddress.Of(key).Track == track) key.ObjectId = destination.ObjectId;
            })) _clipSelection.Clear();
    }

    private void DrawClipCanvas(SceneObject root, AnimationComponentData animation, AnimationClip clip, ClipRow[] rows, Func<ClipRow, string> label)
    {
        var origin = ImGui.GetCursorScreenPos();
        var line = ImGui.GetFrameHeight();
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), (rows.Length + 1) * line);
        ImGui.InvisibleButton("##clipCanvas", size);
        var hovered = ImGui.IsItemHovered();
        var font = ImGui.GetFontSize();
        var gutter = Math.Min(font * 11, size.X * .38F);
        var x0 = origin.X + gutter + font * .55F;
        var x1 = origin.X + size.X - font * .55F;
        if (x1 <= x0) return;
        var scale = (x1 - x0) / _clipViewSize;
        float X(double frame) => x0 + (float)(frame - _clipViewStart) * scale;
        var mouse = ImGui.GetMousePos();
        var frameUnderMouse = Math.Clamp(_clipViewStart + (int)MathF.Round((mouse.X - x0) / scale), 0, clip.LengthFrames);
        var index = (int)MathF.Floor((mouse.Y - origin.Y) / line) - 1;
        var radius = font * .35F;
        var draw = ImGui.GetWindowDrawList();
        var accent = ImGui.GetColorU32(ToColor(EditorPalette.Accent));
        var ink = ImGui.GetColorU32(ImGuiCol.Text);
        var grid = ImGui.GetColorU32(ImGuiCol.Border);
        draw.AddRectFilled(origin, origin + size, ImGui.GetColorU32(ImGuiCol.FrameBg));
        draw.AddRectFilled(origin, origin + new Vector2(size.X, line), ImGui.GetColorU32(ImGuiCol.TableHeaderBg));
        draw.AddText(origin + ImGui.GetStyle().FramePadding, ink, UiText.Format($"{rows.Length} 条轨道"));
        var step = 1;
        var minimum = ImGui.CalcTextSize(clip.LengthFrames.ToString()).X + font;
        while (step * scale < minimum && step < 1_000_000) step *= 2;
        for (var tick = (_clipViewStart + step - 1) / step * step; tick <= _clipViewStart + _clipViewSize; tick += step)
        {
            var x = X(tick);
            draw.AddLine(new(x, origin.Y + line), new(x, origin.Y + size.Y), grid);
            var number = tick.ToString();
            var w = ImGui.CalcTextSize(number).X;
            draw.AddText(new(Math.Min(x - w / 2, origin.X + size.X - w), origin.Y + ImGui.GetStyle().FramePadding.Y), ink, number);
        }
        KeyAddress? hit = null;
        var nearest = float.MaxValue;
        var startRow = Math.Max(0, (int)(ImGui.GetScrollY() / line) - 1);
        var endRow = Math.Min(rows.Length, startRow + (int)(ImGui.GetWindowHeight() / line) + 3);
        for (var i = startRow; i < endRow; i++)
        {
            var row = rows[i];
            var y = origin.Y + (i + 1) * line;
            if (hovered && index == i) draw.AddRectFilled(new(origin.X, y), new(origin.X + size.X, y + line), ImGui.GetColorU32(ImGuiCol.HeaderHovered));
            draw.AddLine(new(origin.X, y + line), new(origin.X + size.X, y + line), grid);
            var name = label(row);
            draw.PushClipRect(new(origin.X, y), new(origin.X + gutter, y + line), true);
            draw.AddText(new Vector2(origin.X, y) + ImGui.GetStyle().FramePadding, ink, name);
            draw.PopClipRect();
            if (hovered && index == i && mouse.X < origin.X + gutter && ImGui.CalcTextSize(name).X + ImGui.GetStyle().FramePadding.X > gutter)
                ImGui.SetTooltip(name.Length > 200 ? name[..200] : name);
            var first = Array.BinarySearch(row.Frames, _clipViewStart);
            if (first < 0) first = ~first;
            var lastX = float.NegativeInfinity;
            var lastSelectedX = float.NegativeInfinity;
            for (var j = first; j < row.Frames.Length && row.Frames[j] <= _clipViewStart + _clipViewSize; j++)
            {
                var frame = row.Frames[j];
                var key = new KeyAddress(row.Track, frame);
                var selected = _clipSelection.Contains(key);
                var x = X(frame);
                var dx = Math.Abs(mouse.X - x);
                if (hovered && index == i && dx <= radius * 1.5F && dx < nearest) { nearest = dx; hit = key; }
                // 高密度轨道在同一像素只绘制一次，命中检测仍按实际帧距离。
                if (x - (selected ? lastSelectedX : lastX) < 1F) continue;
                if (selected) lastSelectedX = x;
                lastX = x;
                var cx = selected && _clipDrag is not null ? X(frame + _clipDragOffset) : x;
                if (cx < x0 || cx > x1) continue;
                var cy = y + line * .5F;
                var r = selected ? radius * 1.3F : radius;
                draw.AddQuadFilled(new(cx, cy - r), new(cx + r, cy), new(cx, cy + r), new(cx - r, cy), selected ? accent : ink);
            }
        }
        var cursor = X(_clipFrame);
        if (cursor >= x0 && cursor <= x1)
        {
            draw.AddLine(new(cursor, origin.Y + line), new(cursor, origin.Y + size.Y), accent, Math.Max(1, font * .1F));
            draw.AddTriangleFilled(new(cursor - radius, origin.Y + line - radius), new(cursor + radius, origin.Y + line - radius),
                new(cursor, origin.Y + line + radius), accent);
        }
        if (ImGui.IsItemClicked())
        {
            _clipDrag = null;
            _clipDragOffset = 0;
            _clipScrubbing = false;
            var io = ImGui.GetIO();
            if (index >= 0 && index < rows.Length && mouse.X < origin.X + gutter)
            {
                if (!io.KeyCtrl) _clipSelection.Clear();
                foreach (var frame in rows[index].Frames)
                    if (frame <= clip.LengthFrames) _clipSelection.Add(new(rows[index].Track, frame));
            }
            else if (hit is { } key)
            {
                if (io.KeyShift && _clipAnchor is { } anchor && anchor.Track == key.Track)
                {
                    foreach (var frame in rows[index].Frames)
                        if (frame >= Math.Min(anchor.Frame, key.Frame) && frame <= Math.Max(anchor.Frame, key.Frame))
                            _clipSelection.Add(new(key.Track, frame));
                }
                else if (io.KeyCtrl && _clipSelection.Remove(key)) return;
                else
                {
                    if (!io.KeyCtrl && !_clipSelection.Contains(key)) _clipSelection.Clear();
                    _clipSelection.Add(key);
                    _clipAnchor = key;
                }
                _clipDrag = key;
                SeekAnimation(key.Frame, clip);
            }
            else if (mouse.X >= origin.X + gutter)
            {
                _clipScrubbing = true;
                if (index >= 0 && !io.KeyCtrl) _clipSelection.Clear();
                SeekAnimation(frameUnderMouse, clip);
            }
        }
        if (ImGui.IsItemActive())
        {
            if (_clipScrubbing) SeekAnimation(frameUnderMouse, clip);
            if (_clipDrag is { } drag && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                _clipDragOffset = frameUnderMouse - drag.Frame;
        }
        if (ImGui.IsMouseReleased(ImGuiMouseButton.Left) && _clipDrag is { } moving)
        {
            _clipDrag = null;
            if (_clipDragOffset != 0 && ChangeKeyTimes(root, animation, clip, _clipSelection.Select(k => _clipKeys[k]).ToArray(), _clipDragOffset, true))
                SeekAnimation(moving.Frame + _clipDragOffset, clip);
        }
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) _clipDrag = null;
    }

    private bool ChangeKeyTimes(SceneObject root, AnimationComponentData animation, AnimationClip clip,
        AnimationKeyframe[] source, int delta, bool move)
    {
        if (source.Length == 0) return false;
        var destinations = source.Select(k => KeyAddress.Of(k) with { Frame = k.Frame + delta }).ToArray();
        if (destinations.Any(k => k.Frame < 0 || k.Frame > clip.LengthFrames))
        {
            SetStatus(UiText.Get("目标帧超出片段范围，请先延长片段。"));
            return false;
        }
        if (destinations.Any(k => _clipKeys.ContainsKey(k) && !(move && _clipSelection.Contains(k))))
        {
            SetStatus(UiText.Get("目标位置已有关键帧，未覆盖。"));
            return false;
        }
        if (!EditAnimationClip(root, animation, copy =>
        {
            if (move) copy.Keyframes.RemoveAll(k => _clipSelection.Contains(KeyAddress.Of(k)));
            var keys = JsonSerializer.Deserialize<AnimationKeyframe[]>(JsonSerializer.Serialize(source))!;
            foreach (var k in keys) k.Frame += delta;
            copy.Keyframes.AddRange(keys);
        })) return false;
        _clipSelection.Clear();
        _clipSelection.UnionWith(destinations);
        _clipAnchor = destinations[0];
        return true;
    }
}

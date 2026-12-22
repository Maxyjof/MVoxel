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
    // 只补第 0 帧存在、末帧缺失的轨道。复制完整键以保留精确格坐标、快照引用和两侧曲线。
    private static int CompleteLoopPose(AnimationClip clip)
    {
        var occupied = clip.Keyframes.Where(k => k.Frame == clip.LengthFrames)
            .Select(k => KeyAddress.Of(k).Track).ToHashSet();
        // 与轨道视图相同，遇到同帧重复键时采用最后一个。
        var missing = clip.Keyframes.AsEnumerable().Reverse()
            .Where(k => k.Frame == 0 && occupied.Add(KeyAddress.Of(k).Track)).ToArray();
        if (missing.Length == 0) return 0;
        var copies = JsonSerializer.Deserialize<AnimationKeyframe[]>(JsonSerializer.Serialize(missing))!;
        foreach (var key in copies) key.Frame = clip.LengthFrames;
        clip.Keyframes.AddRange(copies);
        return copies.Length;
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
    private Vector2? _clipBoxStart;
    private bool _clipBoxAdd;
    private int _clipDragOffset;
    private AnimationKeyframe[] _clipClipboard = [];
    private string _clipFilter = "";

    private void ResetClipSelection()
    {
        _clipSelection.Clear();
        _clipDrag = _clipAnchor = null;
        _clipScrubbing = false;
        _clipBoxStart = null;
        _clipClipboard = [];
        _showClipKeyDetails = false;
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
        var names = objects.ToDictionary(o => o.Id.ToString(), o => o.Name);
        if (!string.IsNullOrWhiteSpace(clip.RootObjectId)) names[clip.RootObjectId] = root.Name;
        string Label(ClipRow row) => $"{ClipParameterLabel(row.Track.Parameter)} · {names.GetValueOrDefault(row.Track.ObjectId) ?? UiText.Get("未绑定")}";
        var font = ImGui.GetFontSize();
        var rows = string.IsNullOrWhiteSpace(_clipFilter) ? _clipRows :
            _clipRows.Where(row => Label(row).Contains(_clipFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (_clipViewSize <= 0) _clipViewSize = clip.LengthFrames;
        _clipViewSize = Math.Clamp(_clipViewSize, 1, clip.LengthFrames);
        if (_clipPlaying && (_clipFrame < _clipViewStart || _clipFrame > _clipViewStart + _clipViewSize))
            _clipViewStart = (int)_clipFrame - _clipViewSize / 2;
        _clipViewStart = Math.Clamp(_clipViewStart, 0, clip.LengthFrames - _clipViewSize);
        if (_clipViewSize < clip.LengthFrames)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.SliderInt("##clipRange", ref _clipViewStart, 0, clip.LengthFrames - _clipViewSize,
                $"%d – {_clipViewStart + _clipViewSize}");
            _clipViewStart = Math.Clamp(_clipViewStart, 0, clip.LengthFrames - _clipViewSize);
        }
        var line = ImGui.GetFrameHeight() * 1.55F;
        var height = Math.Max(line * 2 + ImGui.GetStyle().WindowPadding.Y * 2 + 2,
            ImGui.GetContentRegionAvail().Y - ImGui.GetFrameHeightWithSpacing() - ImGui.GetStyle().ItemSpacing.Y);
        if (ImGui.BeginChild("##clipRows", new Vector2(0, height), ImGuiChildFlags.Borders))
        {
            try { DrawClipCanvas(root, animation, clip, rows, Label); }
            finally { ImGui.EndChild(); }
        }
        else ImGui.EndChild();

        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0);
        try
        {
            if (_clipRows.Length > 1 || _clipFilter.Length != 0)
            {
                ImGui.SetNextItemWidth(Math.Min(font * 15, ImGui.GetContentRegionAvail().X));
                if (ImGui.InputTextWithHint("##filterTracks", UiText.Get("筛选轨道"), ref _clipFilter, 128))
                    _clipSelection.Clear();
                ClipSameLine(ImGui.GetFrameHeight());
            }
            var previousSize = _clipViewSize;
            if (ClipIconButton(ClipIcon.ZoomIn, UiText.Get("放大"), first: true)) _clipViewSize = Math.Max(1, _clipViewSize / 2);
            if (ClipIconButton(ClipIcon.ZoomOut, UiText.Get("缩小"))) _clipViewSize = Math.Min(clip.LengthFrames, _clipViewSize * 2);
            if (ClipIconButton(ClipIcon.Fit, UiText.Get("适配"))) _clipViewSize = clip.LengthFrames;
            if (_clipViewSize != previousSize) _clipViewStart = (int)_clipFrame - _clipViewSize / 2;
            var selectAll = rows.Length > 0 && (ClipButton(UiText.Get("全选")) || _clipCommand == ImGuiKey.A);
            if (_clipSelection.Count == 0 && _clipClipboard.Length == 0 && !selectAll)
            {
                var hint = UiText.Get(animation.Recording ? "录制中。移动播放头，再修改对象，变化会自动记为关键帧。"
                    : _clipRows.Length == 0 ? "点“添加关键帧”记录起点。移到另一帧，调整对象，再记录终点。"
                    : "空格播放    拖动标尺预览    双击菱形编辑");
                if (ImGui.GetItemRectMax().X + ImGui.CalcTextSize(hint).X + font < ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X)
                {
                    ImGui.SameLine(0, font);
                    ImGui.TextDisabled(hint);
                }
                return;
            }
            if (_clipSelection.Count > 0 && ClipButton(UiText.Get(_showClipKeyDetails ? "收起详情" : "编辑关键帧")))
                _showClipKeyDetails = !_showClipKeyDetails;
            DrawClipSelection(root, objects, animation, clip, rows, names, selectAll);
        }
        finally { ImGui.PopStyleVar(); }
    }

    private void DrawClipSelection(SceneObject root, SceneObject[] objects, AnimationComponentData animation,
        AnimationClip clip, ClipRow[] rows, Dictionary<string, string> names, bool selectAll)
    {
        var font = ImGui.GetFontSize();
        if (selectAll)
        {
            _clipSelection.Clear();
            foreach (var row in rows)
                foreach (var frame in row.Frames)
                    if (frame <= clip.LengthFrames) _clipSelection.Add(new(row.Track, frame));
        }
        if (_clipSelection.Count > 0 && (ClipButton(UiText.Get("复制")) || _clipCommand == ImGuiKey.C))
        {
            _clipClipboard = _clipSelection.Where(_clipKeys.ContainsKey).Select(k => _clipKeys[k]).ToArray();
            SetStatus(UiText.Format($"已复制 {_clipClipboard.Length} 个关键帧"));
        }
        if (_clipClipboard.Length > 0 && (ClipButton(UiText.Get("粘贴")) || _clipCommand == ImGuiKey.V))
        {
            if (_clipClipboard.Length > 0)
                ChangeKeyTimes(root, animation, clip, _clipClipboard, (int)_clipFrame - _clipClipboard.Min(k => k.Frame), false);
        }
        if (_clipSelection.Count > 0 && (ClipButton(UiText.Get("删除所选")) || _clipCommand == ImGuiKey.Delete))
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
        var line = ImGui.GetFrameHeight() * 1.55F;
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), Math.Max(ImGui.GetContentRegionAvail().Y, (rows.Length + 1) * line));
        ImGui.InvisibleButton("##clipCanvas", size);
        var hovered = ImGui.IsItemHovered();
        var font = ImGui.GetFontSize();
        var gutter = Math.Min(font * 17, size.X * .38F);
        var x0 = origin.X + gutter + font * 1.5F;
        var x1 = origin.X + size.X - font * 1.5F;
        if (x1 <= x0) return;
        var scale = (x1 - x0) / _clipViewSize;
        float X(double frame) => x0 + (float)(frame - _clipViewStart) * scale;
        var mouse = ImGui.GetMousePos();
        var frameUnderMouse = Math.Clamp(_clipViewStart + (int)MathF.Round((mouse.X - x0) / scale), 0, clip.LengthFrames);
        var index = (int)MathF.Floor((mouse.Y - origin.Y) / line) - 1;
        var radius = font * .46F;
        var draw = ImGui.GetWindowDrawList();
        var accent = ImGui.GetColorU32(ToColor(EditorPalette.Accent));
        var ink = ImGui.GetColorU32(ImGuiCol.Text);
        var selectedInk = ImGui.GetColorU32(ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg].X < .5F
            ? new Vector4(1, .76F, .28F, 1) : new Vector4(.76F, .32F, .02F, 1));
        var grid = ImGui.GetColorU32(ImGuiCol.Border, .38F);
        var muted = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        var cursor = X(_clipFrame);
        var badge = ((int)_clipFrame).ToString();
        var badgeWidth = ImGui.CalcTextSize(badge).X + font;
        draw.AddRectFilled(origin, origin + size, ImGui.GetColorU32(ImGuiCol.FrameBg));
        draw.AddRectFilled(origin, origin + new Vector2(size.X, line), ImGui.GetColorU32(ImGuiCol.TableHeaderBg));
        var pad = new Vector2(font * .75F, (line - font) * .5F);
        draw.AddText(origin + pad, ink, UiText.Get("轨道") + "  " + rows.Length);
        var rate = $"{clip.FrameRate} FPS";
        if (gutter > font * 11) draw.AddText(origin + new Vector2(gutter - pad.X - ImGui.CalcTextSize(rate).X, pad.Y), muted, rate);
        // 优先按整秒分段，放大后细分到单帧。
        var step = clip.FrameRate;
        var minimum = ImGui.CalcTextSize(clip.LengthFrames.ToString()).X + font * 4;
        while (step * scale < minimum && step < 1_000_000) step *= 2;
        while (step > 1 && step / 2 * scale >= minimum) step /= 2;
        var minor = step % 5 == 0 ? step / 5 : step % 3 == 0 ? step / 3 : step % 2 == 0 ? step / 2 : step;
        for (var tick = (_clipViewStart + minor - 1) / minor * minor; tick <= _clipViewStart + _clipViewSize; tick += minor)
        {
            var x = X(tick);
            var major = tick % step == 0;
            draw.AddLine(new(x, origin.Y + line - font * (major ? .42F : .22F)), new(x, origin.Y + line), muted);
            draw.AddLine(new(x, origin.Y + line), new(x, origin.Y + size.Y), major ? grid : ImGui.GetColorU32(ImGuiCol.Border, .12F));
            if (!major) continue;
            var number = tick.ToString();
            var w = ImGui.CalcTextSize(number).X;
            if (cursor >= x0 && cursor <= x1 && Math.Abs(x - cursor) < (badgeWidth + w) * .5F + font * .25F) continue;
            draw.AddText(new(Math.Clamp(x - w / 2, origin.X, Math.Max(origin.X, origin.X + size.X - w)), origin.Y + pad.Y - font * .1F), ink, number);
        }
        if (rows.Length == 0)
            draw.AddText(origin + pad + new Vector2(0, line), ink, UiText.Get(_clipRows.Length == 0 ? "点“添加关键帧”记录起点" : "没有匹配的轨道"));
        KeyAddress? hit = null;
        var nearest = float.MaxValue;
        var startRow = Math.Max(0, (int)(ImGui.GetScrollY() / line) - 1);
        var endRow = Math.Min(rows.Length, startRow + (int)(ImGui.GetWindowHeight() / line) + 3);
        for (var i = startRow; i < endRow; i++)
        {
            var row = rows[i];
            var y = origin.Y + (i + 1) * line;
            draw.AddRectFilled(new(origin.X, y), new(origin.X + gutter, y + line), ImGui.GetColorU32(ImGuiCol.ChildBg));
            if (hovered && index == i) draw.AddRectFilled(new(origin.X, y), new(origin.X + size.X, y + line), ImGui.GetColorU32(ImGuiCol.HeaderHovered));
            draw.AddLine(new(origin.X, y + line), new(origin.X + size.X, y + line), grid);
            var stripe = row.Track.Parameter switch
            {
                "Position" => accent,
                "Quaternion" or "Rotation" or "GridRotation" => ImGui.GetColorU32(ToColor(EditorPalette.Success)),
                "VoxelData" => ImGui.GetColorU32(ToColor(EditorPalette.Error)),
                _ => muted
            };
            draw.AddRectFilled(new(origin.X, y + 2), new(origin.X + font * .27F, y + line - 2), stripe);
            if (row.Frames.Length > 0)
            {
                var left = Math.Max(x0, X(row.Frames[0]));
                var right = Math.Min(x1, X(row.Frames[^1]));
                if (right > left)
                {
                    draw.AddRectFilled(new(left, y + 1), new(right, y + line - 1), ImGui.GetColorU32(ImGuiCol.Text, .055F));
                    draw.AddLine(new(left, y + line / 2), new(right, y + line / 2), stripe, font * .11F);
                }
            }
            var name = label(row);
            draw.PushClipRect(new(origin.X, y), new(origin.X + gutter, y + line), true);
            draw.AddText(new Vector2(origin.X, y) + pad, ink, name);
            draw.PopClipRect();
            if (hovered && index == i && mouse.X < origin.X + gutter && ImGui.CalcTextSize(name).X + pad.X > gutter)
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
                draw.AddQuadFilled(new(cx, cy - r), new(cx + r, cy), new(cx, cy + r), new(cx - r, cy), selected ? selectedInk : ink);
            }
        }

        if (cursor >= x0 && cursor <= x1)
        {
            var badgeX = Math.Clamp(cursor - badgeWidth / 2, origin.X, Math.Max(origin.X, origin.X + size.X - badgeWidth));
            draw.AddRectFilled(new(badgeX, origin.Y + 1), new(badgeX + badgeWidth, origin.Y + line - radius), accent, font * .25F);
            draw.AddText(new(badgeX + font * .5F, origin.Y + pad.Y - radius * .45F), ImGui.GetColorU32(ImGuiCol.WindowBg), badge);
            draw.AddLine(new(cursor, origin.Y + line), new(cursor, origin.Y + size.Y), accent, Math.Max(1, font * .1F));
            draw.AddTriangleFilled(new(cursor - radius, origin.Y + line - radius), new(cursor + radius, origin.Y + line - radius),
                new(cursor, origin.Y + line + radius), accent);
        }
        draw.AddLine(new(origin.X + gutter, origin.Y), new(origin.X + gutter, origin.Y + size.Y), grid);
        if (ImGui.IsItemClicked())
        {
            _clipDrag = null;
            _clipDragOffset = 0;
            _clipBoxStart = null;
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
                if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) _showClipKeyDetails = true;
                _clipDrag = key;
                SeekAnimation(key.Frame, clip);
            }
            else if (mouse.X >= origin.X + gutter)
            {
                if (index < 0 || rows.Length == 0)
                {
                    _clipScrubbing = true;
                    SeekAnimation(frameUnderMouse, clip);
                }
                else
                {
                    _clipPlaying = false;
                    _clipBoxStart = mouse - origin;
                    _clipBoxAdd = io.KeyCtrl || io.KeyShift;
                }
            }
        }
        if (_clipBoxStart is { } start)
        {
            var release = ImGui.IsMouseReleased(ImGuiMouseButton.Left);
            var dragging = ImGui.IsMouseDragging(ImGuiMouseButton.Left) ||
                (release && Vector2.Distance(mouse, origin + start) >= ImGui.GetIO().MouseDragThreshold);
            if (dragging)
            {
                var low = Vector2.Max(origin + new Vector2(gutter, line), Vector2.Min(origin + start, mouse));
                var high = Vector2.Min(origin + size, Vector2.Max(origin + start, mouse));
                draw.AddRectFilled(low, high, ImGui.GetColorU32(ImGuiCol.TextSelectedBg, .45F));
                draw.AddRect(low, high, accent);
                if (release)
                {
                    if (!_clipBoxAdd) _clipSelection.Clear();
                    var from = Math.Max(0, (int)MathF.Floor((low.Y - origin.Y) / line) - 1);
                    var to = Math.Min(rows.Length - 1, (int)MathF.Floor((high.Y - origin.Y) / line) - 1);
                    for (var i = from; i <= to; i++)
                    {
                        var row = rows[i];
                        var first = Array.BinarySearch(row.Frames, _clipViewStart);
                        for (var j = first < 0 ? ~first : first; j < row.Frames.Length; j++)
                        {
                            var frame = row.Frames[j];
                            if (frame > _clipViewStart + _clipViewSize || X(frame) > high.X) break;
                            if (X(frame) >= low.X) _clipSelection.Add(new(row.Track, frame));
                        }
                    }
                    _clipAnchor = null;
                }
            }
            else if (release)
            {
                if (!_clipBoxAdd) _clipSelection.Clear();
                SeekAnimation(frameUnderMouse, clip);
            }
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left)) _clipBoxStart = null;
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

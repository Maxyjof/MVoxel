using System.Numerics;
using ImGuiNET;
using MVoxel.Animation;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private enum TimelineDrag { None, Seek, Move, Start, End }
    private TimelineDrag _timelineDrag;
    private (int Frame, int Start, int End) _timelineAnchor;

    private readonly record struct TimelineScale(float Left, float Right, int First, int Span)
    {
        public float X(int frame) => Left + (float)((frame - First) * (double)(Right - Left) / Span);
        public int Frame(float x) => First + (int)Math.Round(Math.Clamp((x - Left) / (Right - Left), 0F, 1F) * (double)Span);
    }

    private void DrawTimelineTracks()
    {
        var font = ImGui.GetFontSize();
        var h = ImGui.GetFrameHeightWithSpacing();
        var origin = ImGui.GetCursorScreenPos();
        var width = Math.Max(font * 8, ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ScrollbarSize);
        var margin = Math.Min(font * 13, width * .32F);
        var scale = new TimelineScale(origin.X + margin + font * .5F, origin.X + width - font * .5F,
            _timelineViewStart, _timelineViewSpan == 0 ? _timelineAsset.LengthFrames : _timelineViewSpan);
        ImGui.InvisibleButton("##TimelineRuler", new Vector2(width, h));
        if (ImGui.IsItemActive()) SeekTimelineFrame(scale.Frame(ImGui.GetIO().MousePos.X));
        var draw = ImGui.GetWindowDrawList();
        var line = ImGui.GetColorU32(ImGuiCol.Border);
        var pointer = ImGui.GetColorU32(new Vector4(1, .58F, .2F, 1));
        draw.AddRectFilled(origin, origin + new Vector2(width, h), ImGui.GetColorU32(ImGuiCol.FrameBg));
        draw.AddText(origin + ImGui.GetStyle().FramePadding, ImGui.GetColorU32(ImGuiCol.Text), UiText.Format($"轨道 · {TimelineTrackCount}"));
        var labelWidth = ImGui.CalcTextSize((_timelineViewStart + scale.Span).ToString()).X + font;
        var interval = 1;
        while (interval * (scale.Right - scale.Left) / scale.Span < labelWidth) interval *= 2;
        for (var tick = (scale.First + interval - 1) / interval * interval; tick <= scale.First + scale.Span; tick += interval)
        {
            var x = scale.X(tick);
            draw.AddLine(new(x, origin.Y + h * .78F), new(x, origin.Y + h), line);
            var text = tick.ToString();
            var w = ImGui.CalcTextSize(text).X;
            draw.AddText(new(Math.Min(x - w * .5F, origin.X + width - w), origin.Y + ImGui.GetStyle().FramePadding.Y),
                ImGui.GetColorU32(ImGuiCol.TextDisabled), text);
        }
        var cursor = scale.X(_timelineFrame);
        if (cursor >= scale.Left && cursor <= scale.Right)
            draw.AddTriangleFilled(new(cursor, origin.Y + h), new(cursor - font * .35F, origin.Y + h - font * .4F),
                new(cursor + font * .35F, origin.Y + h - font * .4F), pointer);
        if (TimelineTrackCount == 0) return;

        var height = Math.Min(TimelineTrackCount * h, Math.Clamp(ImGui.GetContentRegionAvail().Y - 6 * h, h * 3, h * 12));
        if (ImGui.BeginChild("##TimelineRows", new(0, height), ImGuiChildFlags.None, ImGuiWindowFlags.AlwaysVerticalScrollbar))
        {
            var top = ImGui.GetCursorScreenPos();
            if (_timelineRevealSelection)
            {
                ImGui.SetScrollY(Math.Max(0, (_timelineSelection + .5F) * h - height * .5F));
                _timelineRevealSelection = false;
            }
            ImGui.InvisibleButton("##TimelineCanvas", new(width, TimelineTrackCount * h));
            var hovered = ImGui.IsItemHovered();
            var mouse = ImGui.GetIO().MousePos;
            var row = (int)MathF.Floor((mouse.Y - top.Y) / h);
            if (hovered && row >= 0 && row < TimelineTrackCount)
            {
                var hit = TimelineHit(TimelineTrackAt(row)!, scale, mouse.X, font * .36F);
                if (hit is TimelineDrag.Start or TimelineDrag.End) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
                else if (hit == TimelineDrag.Move) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                if (ImGui.IsItemActivated())
                {
                    _timelineSelection = row;
                    var (start, end) = TimelineTrackFrames(TimelineTrackAt(row)!);
                    _timelineAnchor = (scale.Frame(mouse.X), start, end);
                    _timelineDrag = hit;
                    _timelineWeatherPlaying = false;
                    if (hit == TimelineDrag.None) SeekTimelineFrame(start);
                }
            }
            if (ImGui.IsItemActive()) DragTimelineTrack(scale.Frame(mouse.X));
            else _timelineDrag = TimelineDrag.None;

            draw = ImGui.GetWindowDrawList();
            var first = Math.Max(0, (int)Math.Floor(ImGui.GetScrollY() / h));
            var last = Math.Min(TimelineTrackCount, first + (int)Math.Ceiling(height / h) + 1);
            for (var i = first; i < last; ++i)
            {
                var y = top.Y + i * h;
                var track = TimelineTrackAt(i)!;
                var selected = i == _timelineSelection;
                if (selected || hovered && i == row)
                    draw.AddRectFilled(new(top.X, y), new(top.X + width, y + h),
                        ImGui.GetColorU32(selected ? ImGuiCol.Header : ImGuiCol.HeaderHovered));
                var (caption, tint) = TimelineTrackCaption(track);
                draw.PushClipRect(new(top.X, y), new(top.X + margin, y + h), true);
                draw.AddText(new(top.X, y + (h - font) * .5F), ImGui.GetColorU32(ImGuiCol.Text), caption);
                draw.PopClipRect();
                if (hovered && row == i && mouse.X < top.X + margin && ImGui.CalcTextSize(caption).X > margin)
                    ImGui.SetTooltip(caption.Length <= 200 ? caption : caption[..199] + "…");

                draw.PushClipRect(new(top.X + margin, y), new(top.X + width, y + h), true);
                for (var tick = (scale.First + interval - 1) / interval * interval; tick <= scale.First + scale.Span; tick += interval)
                    draw.AddLine(new(scale.X(tick), y), new(scale.X(tick), y + h), line);
                var (start, end) = TimelineTrackFrames(track);
                var a = scale.X(start);
                var b = scale.X(end);
                if (track is TimelineEventMarker)
                {
                    var half = font * .45F;
                    var mid = y + h * .5F;
                    draw.AddQuadFilled(new(a, mid - half), new(a + half, mid), new(a, mid + half), new(a - half, mid), tint);
                }
                else if (b >= scale.Left && a <= scale.Right)
                {
                    var left = Math.Max(a, scale.Left);
                    var right = Math.Min(scale.Right, Math.Max(a + font * .25F, b));
                    draw.AddRectFilled(new(left, y + h * .14F), new(right, y + h * .86F), tint, font * .22F);
                    var text = $"{start} – {end}";
                    if (ImGui.CalcTextSize(text).X + font * 2 < right - left)
                        draw.AddText(new(left + font, y + (h - font) * .5F), ImGui.GetColorU32(ImGuiCol.Text), text);
                    if (right - left > font * 1.6F)
                    {
                        var handle = ImGui.GetColorU32(ImGuiCol.TextDisabled);
                        if (a >= scale.Left) draw.AddLine(new(a + font * .25F, y + h * .28F), new(a + font * .25F, y + h * .72F), handle);
                        if (b <= scale.Right) draw.AddLine(new(b - font * .25F, y + h * .28F), new(b - font * .25F, y + h * .72F), handle);
                    }
                }
                if (cursor >= scale.Left && cursor <= scale.Right)
                    draw.AddLine(new(cursor, y), new(cursor, y + h), pointer, Math.Max(1, font * .1F));
                draw.PopClipRect();
                draw.AddLine(new(top.X, y + h), new(top.X + width, y + h), line);
            }
        }
        ImGui.EndChild();
    }

    private (string Label, uint Tint) TimelineTrackCaption(object track)
    {
        var (start, end) = TimelineTrackFrames(track);
        string name;
        string id;
        Vector4 color;
        switch (track)
        {
            case TimelineActivationRange range:
                id = range.ObjectId;
                name = UiText.Get(range.Enabled ? "启用" : "禁用");
                color = range.Enabled ? new(.1F, .48F, .36F, 1) : new(.38F, .39F, .43F, 1);
                break;
            case TimelineClipPlacement clip:
                id = clip.ObjectId;
                name = string.IsNullOrWhiteSpace(clip.ClipAsset) ? UiText.Get("选择动画片段")
                    : Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(clip.ClipAsset));
                color = new(.19F, .39F, .73F, 1);
                break;
            case TimelineEventMarker marker:
                id = marker.TargetObjectId;
                var action = TimelineActions.FirstOrDefault(option => option.Value == marker.Action.Trim().ToLowerInvariant());
                name = action.Label is null ? marker.Action : UiText.Get(action.Label);
                color = new(.93F, .68F, .2F, 1);
                break;
            default: throw new ArgumentException(nameof(track));
        }
        var target = TimelineObject(id, track is TimelineEventMarker);
        var warning = target is null || end < start || end > _timelineAsset.LengthFrames ||
            track is TimelineClipPlacement placement && string.IsNullOrWhiteSpace(placement.ClipAsset);
        var label = $"{name} · {target?.Name ?? UiText.Get("选择对象")}";
        return (warning ? "! " + label : label, ImGui.GetColorU32(color));
    }

    private static TimelineDrag TimelineHit(object track, TimelineScale scale, float x, float edge)
    {
        if (x < scale.Left - edge) return TimelineDrag.None;
        var (start, end) = TimelineTrackFrames(track);
        var a = scale.X(start);
        var b = scale.X(end);
        if (x < a - edge || x > b + edge) return TimelineDrag.Seek;
        if (track is not TimelineEventMarker && b - a > edge * 4)
        {
            if (Math.Abs(x - a) <= edge) return TimelineDrag.Start;
            if (Math.Abs(x - b) <= edge) return TimelineDrag.End;
        }
        return TimelineDrag.Move;
    }

    private void DragTimelineTrack(int frame)
    {
        if (_timelineDrag == TimelineDrag.Seek) { SeekTimelineFrame(frame); return; }
        if (_timelineDrag == TimelineDrag.None || !ImGui.IsMouseDragging(ImGuiMouseButton.Left)) return;
        var track = TimelineTrackAt(_timelineSelection);
        if (track is null) return;
        var (origin, start, end) = _timelineAnchor;
        var delta = frame - origin;
        var length = _timelineAsset.LengthFrames;
        switch (_timelineDrag)
        {
            case TimelineDrag.Move:
                delta = Math.Clamp(delta, -start, Math.Max(0, length - end));
                start += delta;
                end += delta;
                break;
            case TimelineDrag.Start: start = Math.Clamp(start + delta, 0, end); break;
            case TimelineDrag.End: end = Math.Clamp(end + delta, start, Math.Max(start, length)); break;
        }
        if ((start, end) == TimelineTrackFrames(track)) return;
        BeginTimelineEdit(continuous: true);
        SetTimelineTrackFrames(track, start, end);
    }
}

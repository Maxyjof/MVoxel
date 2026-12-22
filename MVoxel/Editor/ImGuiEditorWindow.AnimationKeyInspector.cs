using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private AnimationKeyframe? _clipEditSource;
    private AnimationKeyframe _clipDraft = new();
    private int _clipDestination;
    private Vector3 _clipAngles;

    private static bool IsDiscreteKey(AnimationKeyframe key) =>
        key.Parameter is "VoxelData" or "GridRotation" or "Visible";

    private static void MatchClipSpeeds(AnimationClip copy, Func<AnimationKeyframe, bool> selected)
    {
        if (AnimationSampling.MatchSpeeds(copy, selected) == 0)
            throw new InvalidOperationException(UiText.Get("请选择前后都有连续过渡的中间关键帧。"));
    }

    private bool DrawMatchSpeedButton(SceneObject root, AnimationComponentData animation, bool available = true)
    {
        var disabled = root.Locked || !available;
        ImGui.BeginDisabled(disabled);
        var clicked = ImGui.Button(UiText.Get("匹配两侧速率"));
        ImGui.EndDisabled();
        if (disabled && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.Get(root.Locked ? "对象已锁定" : "请选择前后都有连续过渡的中间关键帧。"));
        if (!clicked) return false;
        if (EditAnimationClip(root, animation, copy =>
            MatchClipSpeeds(copy, key => _clipSelection.Contains(KeyAddress.Of(key)))))
            _clipEditSource = null;
        return true;
    }

    private void DrawKeyInspector(SceneObject root, AnimationComponentData animation, AnimationClip clip)
    {
        if (_clipSelection.Count == 0) return;
        if (_clipSelection.Count > 1)
        {
            ImGui.SeparatorText(UiText.Get("批量过渡"));
            int mode = -1;
            if (InspectorCombo(UiText.Get("左右过渡"), ref mode, UiText.Get("阶梯\0线性\0平滑\0贝塞尔\0")))
            {
                EditAnimationClip(root, animation, copy =>
                {
                    foreach (var k in copy.Keyframes)
                    {
                        if (IsDiscreteKey(k) || !_clipSelection.Contains(KeyAddress.Of(k))) continue;
                        k.TransitionSide = AnimationTransitionSide.Both;
                        k.LeftCurve.Mode = k.RightCurve.Mode = (AnimationInterpolation)mode;
                    }
                });
            }
            DrawMatchSpeedButton(root, animation);
            if (ClipButton(UiText.Get("清除选择"))) _clipSelection.Clear();
            return;
        }
        var address = _clipSelection.First();
        if (!_clipKeys.TryGetValue(address, out var source)) return;
        if (_clipEditSource != source)
        {
            _clipEditSource = source;
            _clipDestination = source.Frame;
            _clipDraft = JsonSerializer.Deserialize<AnimationKeyframe>(JsonSerializer.Serialize(source))!;
            if (source.Parameter == "Quaternion" && source.Values.Length == 4)
            {
                var transform = TransformComponent.FromFree(new FreeTransform(Double3.Zero, AnimationSampling.ReadQuaternion(source.Values)));
                var euler = transform.GetEulerDegrees();
                _clipAngles = new((float)euler.X, (float)euler.Y, (float)euler.Z);
            }
        }
        var key = _clipDraft;
        ImGui.SeparatorText(UiText.Format($"{ClipParameterLabel(key.Parameter)} · 第 {key.Frame} 帧"));
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 8);
        InlineInt(UiText.Get("目标帧"), ref _clipDestination, 1, 0, clip.LengthFrames);
        if (ClipButton(UiText.Get("移动到")) && _clipDestination != source.Frame &&
            ChangeKeyTimes(root, animation, clip, [source], _clipDestination - source.Frame, true))
        {
            SeekAnimation(_clipDestination, clip);
            return;
        }
        var commit = DrawClipValue(key);
        if (!IsDiscreteKey(key))
        {
            var side = (int)key.TransitionSide;
            if (InspectorCombo(UiText.Get("过渡方向"), ref side, UiText.Get("左侧\0右侧\0左右\0")))
            {
                key.TransitionSide = (AnimationTransitionSide)side;
                commit = true;
            }
            if (key.TransitionSide != AnimationTransitionSide.Right)
                commit |= DrawClipInterpolation(key.LeftCurve, true);
            if (key.TransitionSide != AnimationTransitionSide.Left)
                commit |= DrawClipInterpolation(key.RightCurve, false);
            var canMatch = DrawClipCurve(key, address, clip.LengthFrames);
            if (DrawMatchSpeedButton(root, animation, canMatch)) return;
        }
        if (!commit) return;
        // 标签按钮不会设置 ImGui 的 Edited 标志。仅在控件释放且草稿确有变化时写入。
        if (key.Values.SequenceEqual(source.Values) && key.TransitionSide == source.TransitionSide &&
            key.LeftCurve.Mode == source.LeftCurve.Mode && key.RightCurve.Mode == source.RightCurve.Mode &&
            key.LeftCurve.RightTangent == source.LeftCurve.RightTangent &&
            key.RightCurve.LeftTangent == source.RightCurve.LeftTangent &&
            (key.GridPosition ?? []).SequenceEqual(source.GridPosition ?? [])) return;
        _clipEditSource = null;
        if (!key.Values.All(float.IsFinite)) { SetStatus(UiText.Get("关键帧数值无效")); return; }
        if (EditAnimationClip(root, animation, copy =>
        {
            var index = copy.Keyframes.FindLastIndex(k => KeyAddress.Of(k) == address);
            if (index < 0) throw new InvalidOperationException(UiText.Get("关键帧已变化，请重新选择。"));
            copy.Keyframes[index] = key;
        })) SeekAnimation(key.Frame, clip);
    }

    // 持续拖动只更新草稿，松开控件后再写入一次磁盘。
    private unsafe bool DrawClipValue(AnimationKeyframe key)
    {
        var v = key.Values;
        switch (key.Parameter)
        {
            case "VoxelData":
                ImGui.TextWrapped(UiText.Format($"体素快照 · {v.FirstOrDefault():N0} 格"));
                ImGui.TextWrapped(key.SnapshotAsset);
                return false;
            case "Visible" when v.Length == 1:
                var visible = v[0] >= .5F;
                if (!InspectorToggle(UiText.Get("可见性"), ref visible)) return false;
                v[0] = visible ? 1 : 0;
                return true;
            case "GridRotation" when v.Length == 9:
                var r = ReadAnimationGridRotation(v) ?? OrthogonalRotation.Identity;
                if (ClipButton("X +90°", true)) r = OrthogonalRotation.AroundX90.Compose(r);
                else if (ClipButton("Y +90°")) r = OrthogonalRotation.AroundY90.Compose(r);
                else if (ClipButton("Z +90°")) r = OrthogonalRotation.AroundZ90.Compose(r);
                else if (ClipButton(UiText.Get("重置旋转"))) r = OrthogonalRotation.Identity;
                else return false;
                key.Values = GridAnimationValues(r);
                return true;
            case "Quaternion" when v.Length == 4:
                if (InspectorDragVector3Field(UiText.Get("旋转 (°)"), null, ref _clipAngles, .25F))
                {
                    var transform = TransformComponent.FromFree(FreeTransform.Identity);
                    transform.SetFreeEuler(Double3.Zero, new(_clipAngles.X, _clipAngles.Y, _clipAngles.Z));
                    var q = transform.Free.Rotation;
                    key.Values = [q.X, q.Y, q.Z, q.W];
                }
                return ImGui.IsItemDeactivated();
            case "Position" or "IkTarget" or "IkPole" when key.GridPosition is { Length: 3 } coordinates:
                var save = false;
                for (var axis = 0; axis < 3; axis++)
                {
                    var n = coordinates[axis];
                    if (ImGui.InputScalar("XYZ"[axis].ToString(), ImGuiDataType.S64, (nint)(&n)))
                    {
                        coordinates[axis] = n;
                        key.Values = [coordinates[0], coordinates[1], coordinates[2]];
                    }
                    save |= ImGui.IsItemDeactivatedAfterEdit();
                }
                return save;
            case "Scale" when v.Length == 3:
                var scale = AnimationValueCodec.ToVector(v);
                if (InspectorDragVector3Field(UiText.Get("体素相对缩放"), null, ref scale, .01F, .125F, 8F))
                    key.Values = AnimationValueCodec.FromVector(Vector3.Clamp(scale, new(.125F), new(8F)));
                return ImGui.IsItemDeactivated();
            case "Position" or "Rotation" or "Color" when v.Length == 3:
                var vector = AnimationValueCodec.ToVector(v);
                if (key.Parameter == "Color")
                {
                    if (DrawColorField(UiText.Get("灯光颜色"), ref vector))
                        key.Values = AnimationValueCodec.FromVector(Vector3.Clamp(vector, Vector3.Zero, Vector3.One));
                }
                else
                {
                    var label = key.Parameter == "Position" ? UiText.Get("位置") : UiText.Get("欧拉角 (rad)");
                    if (InspectorDragVector3Field(label, null, ref vector, .05F)) key.Values = AnimationValueCodec.FromVector(vector);
                }
                return ImGui.IsItemDeactivated();
            case "Intensity" or "FieldOfView" or "FocalLength" when v.Length == 1:
                var (min, max) = key.Parameter switch { "Intensity" => (0, 1000), "FieldOfView" => (20, 120), _ => (1, 500) };
                InspectorDragFloatField(ClipParameterLabel(key.Parameter), ref v[0], .1F, min, max);
                v[0] = Math.Clamp(v[0], min, max);
                return ImGui.IsItemDeactivated();
            default:
                ImGui.TextDisabled(UiText.Get("不支持此关键帧的数值格式"));
                return false;
        }
    }

    private static bool DrawClipInterpolation(AnimationCurve curve, bool left)
    {
        var mode = (int)curve.Mode;
        var changed = InspectorCombo(left ? UiText.Get("左侧过渡") : UiText.Get("右侧过渡"), ref mode,
            UiText.Get("阶梯\0线性\0平滑\0贝塞尔\0"));
        curve.Mode = (AnimationInterpolation)mode;
        if (curve.Mode != AnimationInterpolation.Bezier) return changed;
        var tangent = left ? curve.RightTangent : curve.LeftTangent;
        SliderFloat(left ? UiText.Get("左切线") : UiText.Get("右切线"), ref tangent, -4, 4);
        tangent = Math.Clamp(tangent, -4, 4);
        if (left) curve.RightTangent = tangent; else curve.LeftTangent = tangent;
        return changed || ImGui.IsItemDeactivated();
    }

    private bool DrawClipCurve(AnimationKeyframe key, KeyAddress address, int length)
    {
        var frames = _clipRows.First(r => r.Track == address.Track).Frames;
        var i = Array.BinarySearch(frames, key.Frame);
        var previous = i > 0 ? _clipKeys[new(address.Track, frames[i - 1])] : null;
        var next = i + 1 < frames.Length && frames[i + 1] <= length ? _clipKeys[new(address.Track, frames[i + 1])] : null;
        if (previous is null && next is null) return false;
        ImGui.TextDisabled(UiText.Get("过渡进度"));
        var origin = ImGui.GetCursorScreenPos();
        var size = new Vector2(Math.Max(1, ImGui.GetContentRegionAvail().X), ImGui.GetFontSize() * 5F);
        ImGui.Dummy(size);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(origin, origin + size, ImGui.GetColorU32(ImGuiCol.FrameBg));
        var border = ImGui.GetColorU32(ImGuiCol.Border);
        var accent = ImGui.GetColorU32(ToColor(EditorPalette.Accent));
        var split = previous is null ? 0F : next is null ? 1F : .5F;
        var low = 0F;
        var high = 1F;
        void Include(float t) { low = Math.Min(low, t); high = Math.Max(high, t); }
        for (var j = 1; j < 96; j++)
        {
            if (previous is not null) Include(AnimationSampling.Progress(previous, key, j / 96F));
            if (next is not null) Include(AnimationSampling.Progress(key, next, j / 96F));
        }
        void Segment(AnimationKeyframe a, AnimationKeyframe b, float x, float width)
        {
            Vector2 Point(float t) => origin + size * new Vector2(x + width * t,
                .92F - .84F * (AnimationSampling.Progress(a, b, t) - low) / (high - low));
            draw.AddLine(Point(0), Point(1), border);
            var last = Point(0);
            for (var j = 1; j <= 96; j++)
            {
                var p = Point(j / 96F);
                draw.AddLine(last, p, accent, Math.Max(1, ImGui.GetFontSize() * .1F));
                last = p;
            }
        }
        draw.PushClipRect(origin, origin + size, true);
        if (previous is not null) Segment(previous, key, 0, split);
        if (next is not null) Segment(key, next, split, 1F - split);
        if (previous is not null && next is not null)
            draw.AddLine(origin + new Vector2(size.X * split, 0), origin + new Vector2(size.X * split, size.Y), border);
        draw.PopClipRect();
        return previous is not null && next is not null && AnimationSampling.CanMatchSpeed(previous, key, next);
    }
}

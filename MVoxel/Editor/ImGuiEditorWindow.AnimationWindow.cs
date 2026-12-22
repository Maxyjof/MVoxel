using System.Numerics;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private bool _clipFocused;
    private ImGuiKey _clipCommand;
    private int _clipLastFrame;
    private int _clipRate;
    private AnimationClip? _clipSettingsSource;

    private bool TryHandleAnimationShortcut()
    {
        if (!_showAnimationWindow || !_clipFocused || !EditorInputFocused || ImGui.GetIO().WantTextInput) return false;
        var io = ImGui.GetIO();
        if (io.KeyAlt) return false;
        ReadOnlySpan<ImGuiKey> keys = io.KeyCtrl
            ? [ImGuiKey.C, ImGuiKey.V, ImGuiKey.A]
            : [ImGuiKey.Delete, ImGuiKey.Space, ImGuiKey.LeftArrow, ImGuiKey.RightArrow, ImGuiKey.Home, ImGuiKey.End];
        foreach (var key in keys)
        {
            if (!ImGui.IsKeyPressed(key, key is ImGuiKey.LeftArrow or ImGuiKey.RightArrow)) continue;
            _clipCommand = key;
            return true;
        }
        return false;
    }

    private void DrawAnimationWindow()
    {
        _clipFocused = false;
        if (!_showAnimationWindow) return;
        var font = ImGui.GetFontSize();
        ImGui.SetNextWindowSize(Vector2.Min(new Vector2(font * 43, font * 33), ImGui.GetIO().DisplaySize * .9F), ImGuiCond.FirstUseEver);
        if (_applyPreset && _layoutPreset == LayoutPreset.Animation) ImGui.SetNextWindowFocus();
        var visible = BeginToolWindow(UiText.Get("动画##AnimationWindow"), PanelWindowFlags, () =>
        {
            _showAnimationWindow = false;
            StopAnimationPreview();
        });
        try
        {
            if (!visible || !_showAnimationWindow) return;
            _clipFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
            if (!_animationWindowLocked && _selectedSceneObjectId is not null) _animationLinkedObjectId = _selectedSceneObjectId;
            var root = _sceneDocument?.Objects.FirstOrDefault(o => o.Id == _animationLinkedObjectId);
            if (_project is null || root is null)
            {
                StopAnimationPreview();
                _animationWindowLocked = false;
                ImGui.SeparatorText(UiText.Get("开始制作动画"));
                ImGui.TextWrapped(UiText.Get("先在层级中选一个对象，例如要移动的帆船。"));
                return;
            }
            var component = root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
            if (component is null)
            {
                StopAnimationPreview();
                if (_animationWindowLocked) ImGui.Checkbox(UiText.Get("固定对象"), ref _animationWindowLocked);
                if (root.Locked)
                {
                    ImGui.TextDisabled(UiText.Get("请先解锁对象再添加动画组件。"));
                    return;
                }
                ImGui.SeparatorText(root.Name);
                ImGui.TextWrapped(UiText.Get("新建片段后，先记录起点，再把播放头移到下一帧并移动对象。"));
                if (ImGui.Button(UiText.Get("新建动画片段")))
                {
                    var data = new AnimationComponentData();
                    var path = NewClipPath(root);
                    SaveAnimationAsset(path, new AnimationClip { Name = Path.GetFileName(path)[..^ClipExtension.Length], RootObjectId = root.Id.ToString() });
                    root.Components.Add(SceneComponentTypes.CreateAnimation(data));
                    BindClip(root, data, path);
                }
                DrawActionLibrary(root, null);
                if (ClipButton(UiText.Get("使用已有片段"))) ImGui.OpenPopup("##existingClip");
                if (ImGui.BeginPopup("##existingClip"))
                {
                    try
                    {
                        if (ImGui.IsWindowAppearing()) _timelineClipPaths = FindTimelineAssets(true);
                        if (_timelineClipPaths.Length == 0) ImGui.TextDisabled(UiText.Get("没有动画片段"));
                        foreach (var asset in _timelineClipPaths)
                        {
                            if (!ImGui.Selectable(asset) || LoadAnimationClip(asset) is null) continue;
                            var path = ResolveAnimationAssetPath(_project.RootPath, asset);
                            var data = new AnimationComponentData();
                            root.Components.Add(SceneComponentTypes.CreateAnimation(data));
                            BindClip(root, data, path);
                            break;
                        }
                    }
                    finally { ImGui.EndPopup(); }
                }
                return;
            }
            var animation = SceneComponentTypes.ReadAnimation(component);
            SelectClipContext(root, animation);
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(font * .57F, font * .42F));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0);
            ImGui.PushStyleColor(ImGuiCol.FrameBg, ImGui.GetStyle().Colors[(int)ImGuiCol.TableHeaderBg]);
            SceneObject[] nodes;
            try
            {
                nodes = EnumerateAnimationObjects(root).ToArray();
                DrawClipHeader(root, animation, nodes);
            }
            finally
            {
                ImGui.PopStyleColor();
                ImGui.PopStyleVar(2);
            }
            if (LoadAnimationClip(animation.ClipAsset) is not { } current) return;
            PrepareClipTracks(current);
            if (_clipSelection.Count == 0) _showClipKeyDetails = false;
            var details = _showClipKeyDetails;
            var width = ImGui.GetContentRegionAvail().X;
            var wide = details && width >= font * 62 && ImGui.GetContentRegionAvail().Y >= ImGui.GetFrameHeight() * 5;
            var height = Math.Max(ImGui.GetFrameHeight() * 5, ImGui.GetContentRegionAvail().Y);
            if (wide) ImGui.BeginChild("##keyArea", new Vector2(width - font * 26 - ImGui.GetStyle().ItemSpacing.X, height));
            try { DrawClipTracks(root, nodes, animation, current); }
            finally { if (wide) ImGui.EndChild(); }
            if (!details || _clipSelection.Count == 0) return;
            if (wide)
            {
                ImGui.SameLine();
                ImGui.BeginChild("##clipDetails", new Vector2(0, height), ImGuiChildFlags.Borders);
            }
            ImGui.PushItemWidth(Math.Max(font * 4, ImGui.GetContentRegionAvail().X - font * 10));
            try { DrawKeyInspector(root, animation, current); }
            finally
            {
                ImGui.PopItemWidth();
                if (wide) ImGui.EndChild();
            }
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            StopAnimationPreview();
            ImGui.TextWrapped(UiText.Format($"动画片段不可用：{ex.Message}"));
        }
        finally
        {
            _clipCommand = ImGuiKey.None;
            ImGui.End();
        }
    }

    private bool _showClipKeyDetails;

    private void DrawClipHeader(SceneObject root, AnimationComponentData animation, SceneObject[] objects)
    {
        var width = ImGui.GetContentRegionAvail().X;
        DrawClipChooser(root, animation);
        DrawActionLibrary(root, animation);
        if (LoadAnimationClip(animation.ClipAsset) is not { } clip)
        {
            if (!string.IsNullOrWhiteSpace(_clipAsset) && ClipButton(UiText.Get("新建片段"))) CreateBoundClip(root, animation);
            ImGui.TextDisabled(UiText.Get("新建或选择片段后即可插入关键帧。"));
            return;
        }
        DrawActionReuse(root, animation);
        if (ClipButton(UiText.Get("片段选项"))) ImGui.OpenPopup("##clipOptions");
        if (ImGui.BeginPopup("##clipOptions"))
        {
            try
            {
                if (ImGui.MenuItem(UiText.Get("新建片段"))) { CreateBoundClip(root, animation); return; }
                if (ImGui.MenuItem(UiText.Get("另存为动画片段"))) { SaveAnimationClipAs(root, animation, clip); return; }
                ImGui.Separator();
                DrawClipSettings(root, animation, clip);
                ImGui.Separator();
                DrawOnionSkinOptions();
            }
            finally { ImGui.EndPopup(); }
        }
        if (ClipButton(UiText.Get("导出视频"))) OpenClipVideoExport(root, animation, clip);
        PrepareClipTracks(clip);
        var target = objects.FirstOrDefault(o => o.Id == _clipTargetId) ?? root;
        var font = ImGui.GetFontSize();
        var offset = (width - ImGui.GetFrameHeight() * 5 - ImGui.GetStyle().ItemSpacing.X * 4) * .5F;
        if (width > font * 92 && ImGui.GetItemRectMax().X + font < ImGui.GetCursorScreenPos().X + offset)
            ImGui.SameLine(ImGui.GetCursorPosX() + offset);
        DrawClipTransport(root, animation, clip);
        DrawKeyInsertion(root, target, animation, objects);
    }

    private static void ClipSameLine(float width)
    {
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        if (ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= right) ImGui.SameLine();
    }

    private static bool ClipButton(string label, bool first = false)
    {
        if (!first) ClipSameLine(ImGui.CalcTextSize(label).X + 2 * ImGui.GetStyle().FramePadding.X);
        return ImGui.Button(label);
    }

    private void DrawClipChooser(SceneObject root, AnimationComponentData animation)
    {
        var font = ImGui.GetFontSize();
        var name = Path.GetFileName(_clipAsset);
        if (name.EndsWith(ClipExtension, StringComparison.OrdinalIgnoreCase)) name = name[..^ClipExtension.Length];
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(ToColor(EditorPalette.Accent), root.Name);
        if (ClipIconButton(ClipIcon.Pin, UiText.Get("固定对象"), _animationWindowLocked))
            _animationWindowLocked = !_animationWindowLocked;
        ClipSameLine(font * 15);
        ImGui.SetNextItemWidth(Math.Max(font * 5, Math.Min(ImGui.GetContentRegionAvail().X, font * 16)));
        if (ImGui.BeginCombo("##clipAsset", string.IsNullOrWhiteSpace(name) ? UiText.Get("请选择动画片段") : name))
        {
            try
            {
                if (ImGui.IsWindowAppearing()) _timelineClipPaths = FindTimelineAssets(true);
                foreach (var path in _timelineClipPaths)
                {
                    if (ImGui.Selectable(path, path.Equals(_clipAsset, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (LoadAnimationClip(path) is not null) BindClip(root, animation, ResolveAnimationAssetPath(_project!.RootPath, path));
                    }
                }
            }
            finally { ImGui.EndCombo(); }
        }
        if (string.IsNullOrWhiteSpace(_clipAsset) && ClipButton(UiText.Get("新建片段"))) CreateBoundClip(root, animation);
    }

    private void CreateBoundClip(SceneObject root, AnimationComponentData animation)
    {
        var path = NewClipPath(root);
        SaveAnimationAsset(path, new AnimationClip { Name = Path.GetFileName(path)[..^ClipExtension.Length], RootObjectId = root.Id.ToString() });
        BindClip(root, animation, path);
    }

    private enum ClipIcon { Pin, Loop, ZoomIn, ZoomOut, Fit }

    private static bool ClipIconButton(ClipIcon icon, string label, bool active = false, bool first = false)
    {
        var size = ImGui.GetFrameHeight();
        if (!first) ClipSameLine(size);
        if (active) ImGui.PushStyleColor(ImGuiCol.Button, ToColor(EditorPalette.Accent));
        var clicked = ImGui.Button($"##clip{icon}", new Vector2(size));
        if (active) ImGui.PopStyleColor();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal)) ImGui.SetTooltip(label);
        var draw = ImGui.GetWindowDrawList();
        var ink = ImGui.GetColorU32(active ? ImGuiCol.WindowBg : ImGuiCol.Text);
        var unit = size / 24;
        var origin = ImGui.GetItemRectMin();
        Vector2 P(float x, float y) => origin + new Vector2(x, y) * unit;
        void Line(float x, float y, float u, float v) => draw.AddLine(P(x, y), P(u, v), ink, 1.65F * unit);
        switch (icon)
        {
            case ClipIcon.Pin:
                Line(8, 5, 16, 5);
                Line(9, 5, 9, 10);
                Line(15, 5, 15, 10);
                Line(9, 10, 6, 14);
                Line(15, 10, 18, 14);
                Line(6, 14, 18, 14);
                Line(12, 14, 12, 20);
                break;
            case ClipIcon.Loop:
                Line(5, 12, 5, 7);
                Line(5, 7, 16, 7);
                Line(13, 4, 16, 7);
                Line(13, 10, 16, 7);
                Line(19, 12, 19, 17);
                Line(19, 17, 8, 17);
                Line(11, 14, 8, 17);
                Line(11, 20, 8, 17);
                break;
            case ClipIcon.Fit:
                Line(4, 5, 4, 19);
                Line(20, 5, 20, 19);
                Line(7, 12, 17, 12);
                Line(7, 12, 10, 9);
                Line(7, 12, 10, 15);
                Line(17, 12, 14, 9);
                Line(17, 12, 14, 15);
                break;
            default:
                draw.AddCircle(P(10, 10), 6 * unit, ink, 24, 1.65F * unit);
                Line(14, 14, 20, 20);
                Line(7, 10, 13, 10);
                if (icon == ClipIcon.ZoomIn) Line(10, 7, 10, 13);
                break;
        }
        return clicked;
    }

    private static bool ClipStepButton(string label, bool forward, bool endpoint, bool first = false)
    {
        var size = ImGui.GetFrameHeight();
        if (!first) ClipSameLine(size);
        var pressed = ImGui.Button("##step" + label, new Vector2(size));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal)) ImGui.SetTooltip(label);
        var center = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) / 2;
        var draw = ImGui.GetWindowDrawList();
        var color = ImGui.GetColorU32(ImGuiCol.Text);
        var r = size * .21F;
        var d = forward ? r : -r;
        draw.AddTriangleFilled(center + new Vector2(-d, -r), center + new Vector2(d, 0), center + new Vector2(-d, r), color);
        if (endpoint) draw.AddLine(center + new Vector2(d, -r), center + new Vector2(d, r), color, Math.Max(1, size * .09F));
        return pressed;
    }

    private void DrawClipTransport(SceneObject root, AnimationComponentData animation, AnimationClip clip)
    {
        _clipFrame = Math.Clamp(_clipFrame, 0, clip.LengthFrames);
        var font = ImGui.GetFontSize();
        var frame = (int)_clipFrame;
        if (ClipStepButton(UiText.Get("首帧"), false, true, true) || _clipCommand == ImGuiKey.Home) SeekAnimation(0, clip);
        if (ClipStepButton(UiText.Get("上一关键帧"), false, false)) SeekAnimation(_clipFrames.LastOrDefault(f => f < frame), clip);
        var size = ImGui.GetFrameHeight();
        ClipSameLine(size);
        ImGui.PushStyleColor(ImGuiCol.Button, ToColor(EditorPalette.Accent));
        var play = ImGui.Button("##clipPlay", new Vector2(size));
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal)) ImGui.SetTooltip(UiText.Get(_clipPlaying ? "暂停" : "播放"));
        var c = (ImGui.GetItemRectMin() + ImGui.GetItemRectMax()) * .5F;
        var r = size * .24F;
        var draw = ImGui.GetWindowDrawList();
        var ink = ImGui.GetColorU32(ImGuiCol.WindowBg);
        if (_clipPlaying)
        {
            draw.AddRectFilled(c - new Vector2(r, r), c + new Vector2(-r * .25F, r), ink);
            draw.AddRectFilled(c + new Vector2(r * .25F, -r), c + new Vector2(r, r), ink);
        }
        else draw.AddTriangleFilled(c + new Vector2(-r * .7F, -r), c + new Vector2(r, 0), c + new Vector2(-r * .7F, r), ink);
        if (play || _clipCommand == ImGuiKey.Space) ToggleAnimationPlayback(root, animation);
        if (ClipStepButton(UiText.Get("下一关键帧"), true, false)) SeekAnimation(_clipFrames.FirstOrDefault(f => f > frame, clip.LengthFrames), clip);
        if (ClipStepButton(UiText.Get("末帧"), true, true) || _clipCommand == ImGuiKey.End) SeekAnimation(clip.LengthFrames, clip);
        if (_clipCommand is ImGuiKey.LeftArrow or ImGuiKey.RightArrow)
            SeekAnimation(frame + (_clipCommand == ImGuiKey.LeftArrow ? -1 : 1), clip);
        frame = (int)_clipFrame;
        var width = Math.Max(font * 5, ImGui.CalcTextSize(clip.LengthFrames.ToString()).X + 2 * font);
        ClipSameLine(width);
        ImGui.SetNextItemWidth(width);
        if (ImGui.InputInt("##clipSeek", ref frame, 0, 0)) SeekAnimation(Math.Clamp(frame, 0, clip.LengthFrames), clip);
        var time = $"/ {clip.LengthFrames}    {_clipFrame / clip.FrameRate:0.00} s";
        ClipSameLine(ImGui.CalcTextSize(time).X);
        ImGui.TextUnformatted(time);
        if (ClipIconButton(ClipIcon.Loop, UiText.Get("循环"), animation.Loop))
        {
            animation.Loop = !animation.Loop;
            SceneComponentTypes.WriteAnimation(root.Components.First(SceneComponentTypes.IsAnimation), animation);
            MarkSceneDocumentDirty();
        }
        if (animation.Recording) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.72F, .16F, .22F, 1));
        var record = ClipButton("    " + UiText.Get(animation.Recording ? "停止录制" : "录制"));
        draw.AddCircleFilled(ImGui.GetItemRectMin() + new Vector2(font * .95F, size * .5F),
            font * .34F, animation.Recording ? ImGui.GetColorU32(ImGuiCol.Text) : ImGui.GetColorU32(ToColor(EditorPalette.Error)));
        if (animation.Recording) ImGui.PopStyleColor();
        if (record)
        {
            animation.Recording = !animation.Recording;
            if (animation.Recording)
            {
                _timelineScenePreview = _timelineWeatherPlaying = false;
                StopAnimationPreview();
            }
            SceneComponentTypes.WriteAnimation(root.Components.First(SceneComponentTypes.IsAnimation), animation);
            MarkSceneDocumentDirty();
        }
        if (_animationPreviewRootId is not null && ClipButton(UiText.Get("退出预览"))) StopAnimationPreview();
    }

    private void DrawClipSettings(SceneObject root, AnimationComponentData animation, AnimationClip clip)
    {
        if (!ReferenceEquals(clip, _clipSettingsSource))
        {
            _clipSettingsSource = clip;
            _clipLastFrame = clip.LengthFrames;
            _clipRate = clip.FrameRate;
        }
        var font = ImGui.GetFontSize();
        var speed = animation.Speed;
        ImGui.SetNextItemWidth(font * 7);
        if (InlineFloat(UiText.Get("播放速度"), ref speed, .05F, -8, 8, "%.2fx"))
        {
            animation.Speed = Math.Clamp(speed, -8, 8);
            SceneComponentTypes.WriteAnimation(root.Components.First(SceneComponentTypes.IsAnimation), animation);
            MarkSceneDocumentDirty();
        }
        ImGui.SetNextItemWidth(font * 7);
        InlineInt(UiText.Get("片段长度"), ref _clipLastFrame, 1, 1, 1_000_000);
        var save = ImGui.IsItemDeactivated();
        ClipSameLine(font * 10);
        ImGui.SetNextItemWidth(font * 5);
        InlineInt("FPS", ref _clipRate, 1, 1, 240);
        if ((ImGui.IsItemDeactivated() || save) && (_clipRate != clip.FrameRate || _clipLastFrame != clip.LengthFrames))
        {
            _clipRate = Math.Clamp(_clipRate, 1, 240);
            _clipLastFrame = Math.Clamp(_clipLastFrame, 1, 1_000_000);
            if (EditAnimationClip(root, animation, copy => { copy.LengthFrames = _clipLastFrame; copy.FrameRate = _clipRate; }))
            {
                if (_clipFrame > _clipLastFrame) SeekAnimation(_clipLastFrame, clip);
                _clipViewSize = 0;
            }
            _clipSettingsSource = null;
        }
        var canComplete = !root.Locked && _clipKeys.Keys.Any(address => address.Frame == 0 &&
            !_clipKeys.ContainsKey(new KeyAddress(address.Track, clip.LengthFrames)));
        if (ImGui.MenuItem(UiText.Get("复制首帧到末帧（仅补缺）"), null, false, canComplete))
        {
            var count = 0;
            if (EditAnimationClip(root, animation, copy => count = CompleteLoopPose(copy)))
                SetStatus(UiText.Get("已补齐末帧关键帧") + " × " + count);
        }
        if (!canComplete && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.Get(root.Locked ? "对象已锁定" : "没有需要补齐的末帧键"));
        if (_clipFrames.Length > 0 && _clipFrames[^1] > clip.LengthFrames)
        {
            ImGui.TextWrapped(UiText.Format($"已保留范围外的关键帧，最后一键位于第 {_clipFrames[^1]} 帧。"));
            if (ClipButton(UiText.Get("延长到最后一键")))
                EditAnimationClip(root, animation, copy => copy.LengthFrames = _clipFrames[^1]);
        }
    }

    private void DrawKeyInsertion(SceneObject root, SceneObject target, AnimationComponentData animation, SceneObject[] objects)
    {
        if (objects.Length > 1)
        {
            var width = ImGui.GetFontSize() * 12;
            ClipSameLine(width);
            ImGui.SetNextItemWidth(Math.Min(width, ImGui.GetContentRegionAvail().X));
            if (ImGui.BeginCombo("##clipNode", target.Name))
            {
                foreach (var item in objects)
                    if (ImGui.Selectable($"{item.Name}##{item.Id}", target == item))
                    {
                        target = item;
                        _clipTargetId = item.Id;
                    }
                ImGui.EndCombo();
            }
        }
        if (ClipButton("+ " + UiText.Get("添加关键帧"))) ImGui.OpenPopup("##clipProperties");
        if (!ImGui.BeginPopup("##clipProperties")) return;
        try
        {
            ImGui.TextDisabled(target.Name);
            ImGui.Separator();
            var position = ImGui.MenuItem(UiText.Get("位置"));
            var rotation = ImGui.MenuItem(UiText.Get("旋转"));
            var both = ImGui.MenuItem(UiText.Get("位置和旋转"));
            if (position || rotation || both) InsertTransformKeys(root, target, animation, position || both, rotation || both);
            if (target.Components.Any(SceneComponentTypes.IsVoxelModel) && ImGui.MenuItem(UiText.Get("体素快照")))
                CaptureVoxelAnimationKey(root, target, animation);
            ImGui.Separator();
            void InsertProperty(string component, string parameter)
            {
                var values = ReadAnimationProperty(target, component, parameter);
                if (values is null || !ImGui.MenuItem(ClipParameterLabel(parameter))) return;
                EditAnimationClip(root, animation, copy => UpsertAnimationKey(copy, new AnimationKeyframe
                {
                    Frame = (int)_clipFrame, ObjectId = AnimationTrackId(copy, root, target),
                    ComponentType = component, Parameter = parameter, Values = values,
                    RightCurve = new() { Mode = parameter == "Visible" ? AnimationInterpolation.Step : AnimationInterpolation.Linear }
                }));
            }
            foreach (var (component, parameter) in RecordableProperties) InsertProperty(component, parameter);
        }
        finally { ImGui.EndPopup(); }
    }

    private static string ClipParameterLabel(string parameter) => parameter switch
    {
        "Scale" => UiText.Get("体素相对缩放"),
        "Visible" => UiText.Get("可见性"),
        "Position" => UiText.Get("位置"),
        "IkTarget" => UiText.Get("IK 目标"),
        "IkPole" => UiText.Get("IK 弯向"),
        "GridRotation" => UiText.Get("格旋转"),
        "Rotation" => UiText.Get("欧拉角"),
        "Quaternion" => UiText.Get("旋转"),
        "VoxelData" => UiText.Get("体素快照"),
        "Intensity" => UiText.Get("灯光强度"),
        "Color" => UiText.Get("灯光颜色"),
        "FieldOfView" => UiText.Get("相机视野"),
        "FocalLength" => UiText.Get("焦距"),
        _ => parameter
    };
}

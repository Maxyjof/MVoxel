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
            ImGui.Checkbox(UiText.Get("锁定动画对象"), ref _animationWindowLocked);
            if (!_animationWindowLocked && _selectedSceneObjectId is not null) _animationLinkedObjectId = _selectedSceneObjectId;
            var root = _sceneDocument?.Objects.FirstOrDefault(o => o.Id == _animationLinkedObjectId);
            if (_project is null || root is null)
            {
                StopAnimationPreview();
                ImGui.TextDisabled(UiText.Get("请选择带动画组件的对象"));
                return;
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(UiText.Format($"根节点：{root.Name}"));
            var component = root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
            if (component is null)
            {
                StopAnimationPreview();
                if (root.Locked)
                {
                    ImGui.TextDisabled(UiText.Get("请先解锁对象再添加动画组件。"));
                    return;
                }
                if (ImGui.Button(UiText.Get("添加动画组件")))
                {
                    root.Components.Add(SceneComponentTypes.CreateAnimation(new AnimationComponentData()));
                    MarkSceneDocumentDirty();
                }
                return;
            }
            var animation = SceneComponentTypes.ReadAnimation(component);
            SelectClipContext(root, animation);
            DrawClipChooser(root, animation);
            if (LoadAnimationClip(animation.ClipAsset) is not { } clip)
            {
                ImGui.TextDisabled(UiText.Get("新建或选择片段后即可插入关键帧。"));
                return;
            }
            if (ClipButton(UiText.Get("另存为动画片段"))) { SaveAnimationClipAs(root, animation, clip); return; }
            if (ClipButton(UiText.Get("导出片段视频"))) OpenClipVideoExport(root, animation, clip);

            PrepareClipTracks(clip);
            DrawClipTransport(root, animation, clip);
            var objects = EnumerateAnimationObjects(root).ToArray();
            var target = objects.FirstOrDefault(o => o.Id == _clipTargetId) ?? root;
            ImGui.SetNextItemWidth(Math.Min(ImGui.GetContentRegionAvail().X, font * 15F));
            if (ImGui.BeginCombo("##clipNode", target.Name))
            {
                foreach (var item in objects)
                {
                    if (ImGui.Selectable($"{item.Name}##{item.Id}", target == item))
                    {
                        target = item;
                        _clipTargetId = item.Id;
                    }
                }
                ImGui.EndCombo();
            }
            DrawKeyInsertion(root, target, animation);
            DrawClipTracks(root, objects, animation, clip);
            DrawKeyInspector(root, animation, clip);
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
        ImGui.SetNextItemWidth(Math.Min(ImGui.GetContentRegionAvail().X, ImGui.GetFontSize() * 18F));
        if (ImGui.BeginCombo("##clipAsset", string.IsNullOrWhiteSpace(_clipAsset) ? UiText.Get("请选择动画片段") : _clipAsset))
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
        if (ClipButton(UiText.Get("新建片段")))
        {
            var path = NewClipPath(root);
            SaveAnimationAsset(path, new AnimationClip { Name = Path.GetFileName(path)[..^ClipExtension.Length], RootObjectId = root.Id.ToString() });
            BindClip(root, animation, path);
        }
    }

    private void DrawClipTransport(SceneObject root, AnimationComponentData animation, AnimationClip clip)
    {
        _clipFrame = Math.Clamp(_clipFrame, 0, clip.LengthFrames);
        if (!ReferenceEquals(clip, _clipSettingsSource))
        {
            _clipSettingsSource = clip;
            _clipLastFrame = clip.LengthFrames;
            _clipRate = clip.FrameRate;
        }
        var font = ImGui.GetFontSize();
        var frame = (int)_clipFrame;
        if (ClipButton(_clipPlaying ? UiText.Get("暂停") : UiText.Get("播放"), true) || _clipCommand == ImGuiKey.Space)
            ToggleAnimationPlayback(root, animation);
        if (ClipButton(UiText.Get("退出预览"))) StopAnimationPreview();
        if (ClipButton(UiText.Get("首帧")) || _clipCommand == ImGuiKey.Home) SeekAnimation(0, clip);
        if (ClipButton(UiText.Get("上一键"))) SeekAnimation(_clipFrames.LastOrDefault(f => f < frame), clip);
        if (ClipButton(UiText.Get("下一键"))) SeekAnimation(_clipFrames.FirstOrDefault(f => f > frame, clip.LengthFrames), clip);
        if (ClipButton(UiText.Get("末帧")) || _clipCommand == ImGuiKey.End) SeekAnimation(clip.LengthFrames, clip);
        if (_clipCommand is ImGuiKey.LeftArrow or ImGuiKey.RightArrow)
            SeekAnimation(frame + (_clipCommand == ImGuiKey.LeftArrow ? -1 : 1), clip);

        frame = (int)_clipFrame;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderInt("##clipSeek", ref frame, 0, clip.LengthFrames, $"{UiText.Get("当前帧")} %d / {clip.LengthFrames}    {(_clipFrame / clip.FrameRate):0.000} s"))
            SeekAnimation(frame, clip);
        var loop = animation.Loop;
        var speed = animation.Speed;
        var recording = animation.Recording;
        var changed = ImGui.Checkbox(UiText.Get("循环"), ref loop);
        ClipSameLine(font * 9);
        if (ImGui.Checkbox(UiText.Get("录制模式"), ref recording))
        {
            if (recording)
            {
                _timelineScenePreview = _timelineWeatherPlaying = false;
                StopAnimationPreview();
            }
            changed = true;
        }
        ClipSameLine(font * 14);
        ImGui.SetNextItemWidth(font * 7);
        changed |= ImGui.DragFloat(UiText.Get("播放速度"), ref speed, .05F, -8, 8, "%.2fx");
        if (changed)
        {
            animation.Loop = loop;
            animation.Speed = speed;
            animation.Recording = recording;
            SceneComponentTypes.WriteAnimation(root.Components.First(SceneComponentTypes.IsAnimation), animation);
            MarkSceneDocumentDirty();
        }
        ImGui.SetNextItemWidth(font * 7);
        ImGui.DragInt(UiText.Get("片段长度"), ref _clipLastFrame, 1, 1, 1_000_000);
        var save = ImGui.IsItemDeactivatedAfterEdit();
        ClipSameLine(font * 10);
        ImGui.SetNextItemWidth(font * 5);
        ImGui.DragInt("FPS", ref _clipRate, 1, 1, 240);
        if (ImGui.IsItemDeactivatedAfterEdit() || save)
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
        if (_clipFrames.Length > 0 && _clipFrames[^1] > clip.LengthFrames)
        {
            ImGui.TextWrapped(UiText.Format($"已保留范围外的关键帧，最后一键位于第 {_clipFrames[^1]} 帧。"));
            if (ClipButton(UiText.Get("延长到最后一键")))
                EditAnimationClip(root, animation, copy => copy.LengthFrames = _clipFrames[^1]);
        }
    }

    private void DrawKeyInsertion(SceneObject root, SceneObject target, AnimationComponentData animation)
    {
        var position = ClipButton(UiText.Get("插入位置"));
        var rotation = ClipButton(UiText.Get("插入旋转"));
        var both = ClipButton(UiText.Get("插入变换"));
        if (position || rotation || both) InsertTransformKeys(root, target, animation, position || both, rotation || both);
        if (target.Components.Any(SceneComponentTypes.IsVoxelModel) && ClipButton(UiText.Get("插入体素")))
            CaptureVoxelAnimationKey(root, target, animation);

        if (ClipButton(UiText.Get("插入属性"))) ImGui.OpenPopup("##clipProperties");
        if (!ImGui.BeginPopup("##clipProperties")) return;
        try
        {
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

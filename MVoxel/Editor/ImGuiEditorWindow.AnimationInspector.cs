using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private void OpenAnimationAsset(string relativePath)
    {
        if (_sceneDocument is null) return;
        // 打开资源只定位已有绑定，防止双击资产改写当前选中对象。
        var target = _sceneDocument.Objects.OrderByDescending(item => item.Id == _animationLinkedObjectId)
            .FirstOrDefault(item => item.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is { } component &&
                AssetDependencies.NormalizeKey(SceneComponentTypes.ReadAnimation(component).ClipAsset) == AssetDependencies.NormalizeKey(relativePath));
        if (target is null)
        {
            SetStatus(UiText.Get("该片段尚未绑定，请拖入对象检查器的动画片段字段"));
            return;
        }
        _animationLinkedObjectId = target.Id;
        _animationWindowLocked = true;
        _showAnimationWindow = true;
    }

    private unsafe void DrawAnimationInspector(SceneObject target, ComponentRecord component)
    {
        if (_project is null) return;
        var animation = SceneComponentTypes.ReadAnimation(component);
        BeginInspectorField(UiText.Get("动画片段"), UiText.Get("从项目选择片段，或将动画资产拖到此处。"));
        var asset = animation.ClipAsset;
        var label = string.IsNullOrWhiteSpace(asset) ? UiText.Get("请选择动画片段") : Path.GetFileName(asset);
        string? choice = null;
        ImGui.SetNextItemWidth(-1F);
        if (ImGui.BeginCombo("##AnimationClip", label))
        {
            try
            {
                if (ImGui.Selectable(UiText.Get("无"), asset.Length == 0)) choice = string.Empty;
                if (ImGui.IsWindowAppearing()) _timelineClipPaths = FindTimelineAssets(true);
                foreach (var path in _timelineClipPaths)
                {
                    if (ImGui.Selectable(path, string.Equals(path, asset, StringComparison.OrdinalIgnoreCase))) choice = path;
                }
            }
            catch (Exception ex) when (AnimationEditError(ex)) { ImGui.TextWrapped(ex.Message); }
            finally { ImGui.EndCombo(); }
        }
        if (ImGui.BeginDragDropTarget())
        {
            if (ImGui.AcceptDragDropPayload("MVoxelAnimationClip").NativePtr != null)
                choice = "Assets/" + _assetBrowser.DraggingAnimationAssetPath;
            ImGui.EndDragDropTarget();
        }
        var changed = false;
        if (choice is not null && choice != asset)
        {
            try
            {
                if (choice.Length == 0 || LoadAnimationClip(choice) is not null)
                {
                    if (_clipRootId == target.Id) StopAnimationPreview();
                    animation = animation with { ClipAsset = choice, Playing = false, Recording = false, CurrentFrame = 0, PlaybackTimeSeconds = 0 };
                    changed = true;
                }
            }
            catch (Exception ex) when (AnimationEditError(ex)) { SetStatus(ex.Message); }
        }
        var loop = animation.Loop;
        changed |= InspectorToggle(UiText.Get("循环"), ref loop);
        var speed = animation.Speed;
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 7);
        changed |= InspectorDragFloatField(UiText.Get("速度"), ref speed, .05F, -8F, 8F, "%.2fx");
        if (changed)
        {
            animation = animation with { Loop = loop, Speed = speed };
            SceneComponentTypes.WriteAnimation(component, animation);
            MarkSceneDocumentDirty();
        }
        if (ImGui.Button(UiText.Get("打开动画窗口")))
        {
            _showAnimationWindow = true;
            _animationLinkedObjectId = target.Id;
            if (target.Id != _selectedSceneObjectId) _animationWindowLocked = true;
        }
        if (animation.ClipAsset.Length > 0 && ClipButton(IsAnimationPreviewPlaying(target) ? UiText.Get("暂停") : UiText.Get("播放")))
            ToggleAnimationPlayback(target, animation);
    }
}

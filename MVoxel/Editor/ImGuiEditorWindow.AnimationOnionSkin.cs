using System.Numerics;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;
using Point3 = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private bool _onionEnabled;
    private int _onionGap = 2;
    private static readonly Vector4 OnionPast = new(.22F, .84F, 1F, .94F);
    private static readonly Vector4 OnionFuture = new(1F, .56F, .25F, .94F);
    private readonly Dictionary<StableId, (Point3 Pivot, bool LayerVisible)> _onionPivots = [];

    private void DrawOnionSkinOptions()
    {
        ImGui.Checkbox(UiText.Get("洋葱皮"), ref _onionEnabled);
        if (!_onionEnabled) return;
        ImGui.SetNextItemWidth(ImGui.GetFontSize() * 7);
        InlineInt(UiText.Get("帧距"), ref _onionGap, 1, 1, 120);
        _onionGap = Math.Clamp(_onionGap, 1, 120);
        ImGui.TextColored(OnionPast, UiText.Get("前帧"));
        ImGui.SameLine();
        ImGui.TextColored(OnionFuture, UiText.Get("后帧"));
    }

    // 直接采样编辑场景上的世界枢轴。只向场景窗口提交绘图命令，不交换场景或加载体素快照。
    private void DrawClipOnionSkin(ImDrawListPtr draw, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (!_onionEnabled || !_showAnimationWindow || _sceneDocument is not { } scene ||
            _clipScene != scene || _clipRootId is not { } rootId || _animationLinkedObjectId != rootId ||
            (_animationPreviewRootId is null && HasAnimationPreview)) return;
        var root = scene.Objects.FirstOrDefault(item => item.Id == rootId);
        if (root is null || root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is not { } component) return;
        draw.PushClipRect(origin, origin + size, true);
        try
        {
            var animation = SceneComponentTypes.ReadAnimation(component);
            if (animation.ClipAsset != _clipAsset || LoadAnimationClip(_clipAsset) is not { LengthFrames: > 0 } clip ||
                clip.Keyframes.Count == 0) return;
            if (root.ParentId is { } outside && VisibilityIndex() is { } objects && objects.TryGetValue(outside, out var ancestor) &&
                !IsSceneObjectVisible(ancestor)) return;
            var index = AnimationSampling.Tracks(clip);
            var nodes = EnumerateAnimationObjects(root).ToArray();
            var unit = ImGui.GetFontSize();
            var width = Math.Max(1F, unit * .1F);
            var edge = ImGui.GetColorU32(new Vector4(.025F, .04F, .08F, .7F));
            DrawPose(_clipFrame - _onionGap, true);
            DrawPose(_clipFrame + _onionGap, false);

            void DrawPose(double frame, bool earlier)
            {
                if (frame < 0 || frame > clip.LengthFrames)
                {
                    if (!animation.Loop) return;
                    frame = (frame % clip.LengthFrames + clip.LengthFrames) % clip.LengthFrames;
                }
                var ink = earlier ? OnionPast : OnionFuture;
                var color = ImGui.GetColorU32(ink);
                var trail = ImGui.GetColorU32(new Vector4(ink.X, ink.Y, ink.Z, .58F));
                _onionPivots.Clear();
                // EnumerateAnimationObjects 保证父节点先于子节点。不可见父节点的子树也不显示。
                foreach (var node in nodes)
                {
                    (Point3 Pivot, bool LayerVisible) parent = default;
                    if (node != root && (node.ParentId is not { } id || !_onionPivots.TryGetValue(id, out parent))) continue;
                    var tracks = index.ForTarget(rootId, node.Id);
                    var visibility = Array.Find(tracks, t => t.Parameter == "Visible");
                    if (!(visibility is null ? node.Visible : visibility.Sample(frame)[0] >= .5F)) continue;
                    var position = Array.Find(tracks, t => t.Parameter == "Position");
                    var pivot = SampleOnionPivot(node, position, frame);
                    var layerVisible = scene.IsLayerVisible(node.LayerIndex);
                    _onionPivots[node.Id] = (pivot, layerVisible);
                    if (!layerVisible) continue;
                    if (parent.LayerVisible &&
                        SceneProjection.ClipLine(parent.Pivot, pivot, origin, size, camera, out var a, out var b))
                    {
                        draw.AddLine(a, b, edge, width * 2);
                        draw.AddLine(a, b, color, width);
                    }
                    var current = _animationPreviewRootId == rootId
                        ? SampleOnionPivot(node, position, _clipFrame) : GetObjectPivot(node);
                    if (pivot != current && SceneProjection.ClipLine(current, pivot, origin, size, camera, out a, out b))
                        draw.AddLine(a, b, trail, width);
                    if (!SceneProjection.Project(pivot, origin, size, camera, out var p, out var depth)) continue;
                    var r = unit * (node == root ? .32F : .24F);
                    draw.AddCircleFilled(p, r + width, edge, 16);
                    if (earlier) draw.AddCircle(p, r, color, 16, width);
                    else draw.AddQuadFilled(new(p.X, p.Y - r), new(p.X + r, p.Y), new(p.X, p.Y + r), new(p.X - r, p.Y), color);
                    if (OnionDirection(node, tracks, frame) is { } direction)
                    {
                        var tip = pivot + direction * (unit * 1.45F * SceneProjection.WorldPerPixel(size, camera, depth));
                        if (SceneProjection.ClipLine(pivot, tip, origin, size, camera, out a, out b))
                            draw.AddLine(a, b, color, width * 1.4F);
                    }
                }
            }
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            _onionEnabled = false;
            SetStatus(ex.Message);
        }
        finally { draw.PopClipRect(); }
    }

    private Point3 SampleOnionPivot(SceneObject node, AnimationSampling.Track? track, double frame)
    {
        if (track is null) return GetObjectPivot(node);
        if (node.Transform.Mode == TransformMode.Grid)
        {
            var cell = track.SampleGridPosition(frame);
            return new(cell.X + .5F, cell.Y + .5F, cell.Z + .5F);
        }
        var v = track.Sample(frame);
        return new(v[0], v[1], v[2]);
    }

    private static Point3? OnionDirection(SceneObject node, AnimationSampling.Track[] tracks, double frame)
    {
        if (node.Transform.Mode == TransformMode.Grid)
        {
            var grid = Array.Find(tracks, t => t.Parameter == "GridRotation");
            if (grid is null || ReadAnimationGridRotation(grid.Sample(frame)) is not { } rotation) return null;
            return new Point3(rotation.M01, rotation.M11, rotation.M21);
        }
        Quaternion q;
        if (Array.Find(tracks, t => t.Parameter == "Quaternion") is { } quaternion)
            q = Quaternion.Normalize(AnimationSampling.ReadQuaternion(quaternion.Sample(frame)));
        else if (Array.Find(tracks, t => t.Parameter == "Rotation") is { } euler)
        {
            var angles = euler.Sample(frame);
            q = Quaternion.CreateFromYawPitchRoll(angles[1], angles[0], angles[2]);
        }
        else return null;
        var up = Vector3.Transform(Vector3.UnitY, q);
        return new Point3(up.X, up.Y, up.Z);
    }
}

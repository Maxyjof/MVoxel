using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;
using Point3 = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private bool _showRig = true;
    private int _ikInspectorFrame = -2;
    private readonly Dictionary<StableId, SceneObject> _rigPoseIndex = [];
    private readonly List<SceneObject> _rigSegments = [];

    private object ExecuteRigSkeleton(System.Text.Json.JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "rig.skeleton", ["enabled", "commandId"]);
        var scene = RequireScene();
        if (args.TryGetProperty("enabled", out _))
        {
            _showRig = CellBoolean(args, "enabled");
        }
        return new { enabled = _showRig,
            roots = scene.Objects.Where(o => o.IsRigRoot).Select(o => new { id = o.Id.ToString(), name = o.Name }).ToArray() };
    });

    private bool TryPickRigJoint(Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (ProcessRigOverlay(null, origin, size, camera, true) is not { } joint) return false;
        _selectedVoxel = null;
        _brushPreview = null;
        SetSingleSceneSelection(joint.Id);
        _revealHierarchySelection = joint.Id;
        _hierarchySearch = string.Empty;
        return true;
    }

    // 点击时用本帧的相机和姿势重新投影，避免拾取上一帧的关节。普通帧只遍历一次。
    private SceneObject? ProcessRigOverlay(ImDrawListPtr? canvas, Vector2 origin, Vector2 size, SceneCamera camera,
        bool allowPicking)
    {
        if (!_showRig || _sceneDocument is not { } source || _selectedSceneObjectId is not { } selection ||
            _voxelEditTargetId.HasValue || _skinPaintEnd.HasValue || _fullPaint != null) return null;
        var draw = canvas.GetValueOrDefault();
        var painting = canvas.HasValue;
        var io = ImGui.GetIO();
        var pick = allowPicking && _activeTool == EditorTool.Pick && !_sceneMouseCaptured && !_pulling &&
                   _toolDragAnchor is null && !io.KeyCtrl && !io.KeyShift && !io.KeyAlt && !io.KeySuper &&
                   !IsCapsLockEnabled() && !IsVoxelSelectionEditing(GetSelectedSceneObject());
        if (!painting && !pick) return null;
        // 播放时渲染器已还原编辑场景。沿用实际求解过的姿势，包括接触区间。
        var scene = HasAnimationPreview && _timelinePreviewSource == source && _timelinePreviewScene != null
            ? _timelinePreviewScene : source;
        var objects = VisibilityIndex();
        if (objects is null) return null;
        if (scene != source)
        {
            _rigPoseIndex.Clear();
            foreach (var part in scene.Objects) _rigPoseIndex[part.Id] = part;
            objects = _rigPoseIndex;
        }
        var unit = ImGui.GetFontSize();
        var edge = ImGui.GetColorU32(new Vector4(.02f, .06f, .12f, .96f));
        var bone = ImGui.GetColorU32(new Vector4(.16f, .89f, 1f, .93f));
        var tip = ImGui.GetColorU32(new Vector4(1f, .75f, .2f, 1));
        var white = ImGui.GetColorU32(Vector4.One);
        var mouse = io.MousePos;
        var closest = unit * .55f * unit * .55f;
        var bestDepth = float.PositiveInfinity;
        var hotspot = Vector2.Zero;
        SceneObject? hit = null;
        Vector2? active = null;
        if (painting) draw.PushClipRect(origin, origin + size, true);
        try
        {
            if (Lookup(selection) is not { } selected || !Visible(selected) ||
                !IsSceneObjectVisible(selected, objects)) return null;
            // 只跟随当前选择。人体的手、手指和骨盆共用同一个骨架根。
            if (RigRoot(selection) is { } root) DrawBody(root);
            else
            {
                // 旧场景中独立的两节 IK 没有根标记。选择任一关节都应显示完整绑定。
                var found = false;
                foreach (var end in scene.Objects)
                {
                    if (end.IkBinding is not { } binding ||
                        (end.Id != selection && binding.UpperId != selection && binding.LowerId != selection) ||
                        end.ParentId != binding.LowerId || Lookup(binding.LowerId)?.ParentId != binding.UpperId) continue;
                    DrawChain(end.Id);
                    found = true;
                }
                if (!found && _ikEndId == selection && _ikInspectorFrame >= ImGui.GetFrameCount() - 1)
                    DrawChain(selection);
            }
            if (painting && active is { } center)
            {
                draw.AddCircle(center, unit * .55f, edge, 24, unit * .18f);
                draw.AddCircle(center, unit * .55f, tip, 24, unit * .1f);
            }
            if (hit == null || IsSceneSelectionLockedAgainst(hit.Id)) return null;
            if (painting)
            {
                draw.AddCircle(hotspot, unit * .7f, white, 24, unit * .12f);
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                var pad = ImGui.GetStyle().FramePadding;
                var labelSize = ImGui.CalcTextSize(hit.Name) + 2 * pad;
                var location = hotspot + new Vector2(unit, -unit - labelSize.Y);
                if (location.X + labelSize.X > origin.X + size.X) location.X = hotspot.X - unit - labelSize.X;
                if (location.Y < origin.Y) location.Y = hotspot.Y + unit;
                location = Vector2.Clamp(location, origin, origin + Vector2.Max(size - labelSize, Vector2.Zero));
                draw.AddRectFilled(location, location + labelSize, edge, ImGui.GetStyle().FrameRounding);
                draw.AddText(location + pad, white, hit.Name);
            }
            return hit;
        }
        finally
        {
            if (painting) draw.PopClipRect();
            _rigPoseIndex.Clear();
            _rigSegments.Clear();
        }

        SceneObject? Lookup(StableId id) => objects.GetValueOrDefault(id);

        SceneObject? RigRoot(StableId? id)
        {

            for (int depth = 0; depth < MaxVisibilityChainDepth && id.HasValue; depth++)
            {
                if (Lookup(id.Value) is not { } part) break;
                if (part.IsRigRoot) return part;
                id = part.ParentId;
            }
            return null;
        }

        void DrawBody(SceneObject root)
        {
            if (!Visible(root) || !IsSceneObjectVisible(root, objects)) return;
            _rigSegments.Clear();
            foreach (var part in scene.Objects)
            {
                if (part == root || part.IsRigRoot || part.ParentId is not { } id || Lookup(id) is not { } parent ||
                    RigRoot(id) != root || !Visible(part) || !Visible(parent) || !IsSceneObjectVisible(part, objects)) continue;
                _rigSegments.Add(part);
                if (painting) Segment(GetObjectPivot(parent), GetObjectPivot(part), part.Id == selection);
            }
            Joint(root, tip);
            foreach (var child in _rigSegments)
                Joint(child, child.IkBinding != null ? tip : bone);
            _rigSegments.Clear();
        }

        bool Visible(SceneObject part) => part.Visible && scene.IsLayerVisible(part.LayerIndex) &&
            part.Transform.Mode == TransformMode.Grid &&
            part.Components.Any(c => c.Enabled && SceneComponentTypes.IsVoxelModel(c)) &&
            GetGeneratedVoxelComponent(part) is null;

        void DrawChain(StableId? id)
        {
            if (id is not { } endId || Lookup(endId) is not { ParentId: { } lowerId } end ||
                Lookup(lowerId) is not { ParentId: { } rootId } lower || Lookup(rootId) is not { } upper ||
                !Visible(end) || !Visible(lower) || !Visible(upper)) return;
            var ancestor = upper;
            for (int depth = 0; ancestor.ParentId is { } parent; depth++)
            {
                if (depth >= MaxVisibilityChainDepth || Lookup(parent) is not { Visible: true } next) return;
                ancestor = next;
            }
            if (painting)
            {
                var b = GetObjectPivot(lower);
                Segment(GetObjectPivot(upper), b, lower.Id == selection);
                Segment(b, GetObjectPivot(end), end.Id == selection);
            }
            Joint(upper, bone);
            Joint(lower, bone);
            Joint(end, tip);
        }

        void Segment(Point3 start, Point3 finish, bool selectedSegment)
        {
            if (!SceneProjection.ClipLine(start, finish, origin, size, camera, out var a, out var b)) return;
            var delta = b - a;
            var length = delta.Length();
            if (!(length > 1) || !float.IsFinite(length)) return;
            var axis = delta / length;
            var side = new Vector2(-axis.Y, axis.X) * MathF.Min(unit * .45f, length * .14f);
            var basePoint = a + delta * .25f;
            draw.AddQuadFilled(a, basePoint - side, b, basePoint + side, selectedSegment ? tip : bone);
            draw.AddQuad(a, basePoint - side, b, basePoint + side, edge, unit * .1f);
            draw.AddLine(a, b, white, unit * .08f);
        }

        void Joint(SceneObject part, uint ink)
        {
            if (!SceneProjection.Project(GetObjectPivot(part), origin, size, camera, out var p, out var depth)) return;
            if (pick)
            {
                var distance = Vector2.DistanceSquared(mouse, p);
                if (distance < closest || (distance == closest && depth < bestDepth))
                {
                    closest = distance;
                    bestDepth = depth;
                    hotspot = p;
                    hit = part;
                }
            }
            if (!painting) return;
            if (part.Id == selection)
            {
                active = p;
                ink = tip;
            }
            draw.AddCircleFilled(p, unit * .47f, edge, 24);
            draw.AddCircleFilled(p, unit * .35f, ink, 24);
            draw.AddCircleFilled(p, unit * .16f, edge, 16);
        }
    }
}

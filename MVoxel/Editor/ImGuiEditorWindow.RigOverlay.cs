using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;
using Point3 = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private bool _showRig = true;
    private StableId? _pinnedRig;

    private void DrawRigOverlay(ImDrawListPtr draw, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (!_showRig || _sceneDocument is not { } source || (_selectedSceneObjectId is null && _pinnedRig is null)) return;
        // 播放时渲染器已还原编辑场景。沿用实际求解过的姿势，包括接触区间。
        var scene = HasAnimationPreview && _timelinePreviewSource == source && _timelinePreviewScene != null
            ? _timelinePreviewScene : source;
        var objects = VisibilityIndex();
        if (objects is null) return;
        var unit = ImGui.GetFontSize();
        var edge = ImGui.GetColorU32(new Vector4(.02f, .06f, .12f, .96f));
        var bone = ImGui.GetColorU32(new Vector4(.16f, .89f, 1f, .93f));
        var tip = ImGui.GetColorU32(new Vector4(1f, .75f, .2f, 1));
        var white = ImGui.GetColorU32(Vector4.One);
        draw.PushClipRect(origin, origin + size, true);
        try
        {
            DrawChain(_pinnedRig);
            if (_selectedSceneObjectId != _pinnedRig) DrawChain(_selectedSceneObjectId);
        }
        finally { draw.PopClipRect(); }

        SceneObject? Lookup(StableId id) => scene == source
            ? objects.GetValueOrDefault(id) : scene.Objects.FirstOrDefault(o => o.Id == id);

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
            var a = GetObjectPivot(upper);
            var b = GetObjectPivot(lower);
            var c = GetObjectPivot(end);
            Segment(a, b);
            Segment(b, c);
            Joint(a, bone);
            Joint(b, bone);
            Joint(c, tip);
        }

        void Segment(Point3 start, Point3 finish)
        {
            if (!SceneProjection.ClipLine(start, finish, origin, size, camera, out var a, out var b)) return;
            var delta = b - a;
            var length = delta.Length();
            if (!(length > 1) || !float.IsFinite(length)) return;
            var axis = delta / length;
            var side = new Vector2(-axis.Y, axis.X) * MathF.Min(unit * .45f, length * .14f);
            var basePoint = a + delta * .25f;
            draw.AddQuadFilled(a, basePoint - side, b, basePoint + side, bone);
            draw.AddQuad(a, basePoint - side, b, basePoint + side, edge, unit * .1f);
            draw.AddLine(a, b, white, unit * .08f);
        }

        void Joint(Point3 pivot, uint ink)
        {
            if (!SceneProjection.Project(pivot, origin, size, camera, out var p, out _)) return;
            draw.AddCircleFilled(p, unit * .47f, edge, 24);
            draw.AddCircleFilled(p, unit * .35f, ink, 24);
            draw.AddCircleFilled(p, unit * .16f, edge, 16);
        }
    }
}

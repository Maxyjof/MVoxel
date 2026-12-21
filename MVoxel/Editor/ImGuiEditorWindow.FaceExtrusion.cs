using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using Point3 = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private sealed class ModelFace(VoxelWorld world, VoxelCoord64 normal)
    {
        internal readonly VoxelWorld World = world;
        internal readonly int Version = world.ContentVersion;
        internal readonly VoxelCoord64 Normal = normal;
        internal readonly VoxelCoord64 U = normal.X != 0 ? new(0,1,0) : new(1,0,0);
        internal readonly VoxelCoord64 V = normal.Z != 0 ? new(0,1,0) : new(0,0,1);
        internal readonly HashSet<VoxelCoord64> Cells = [];
        internal readonly List<(Point3 Start, Point3 End)> Strips = [];
        internal readonly List<(Point3 Start, Point3 End)> Edges = [];

        internal static ModelFace? Find(VoxelWorld world, VoxelCoord64 start, VoxelCoord64 normal)
        {
            if (AxisIndexOf(normal) < 0 || !world.TryGet(start, out _) || world.TryGet(start + normal, out _)) return null;
            var face = new ModelFace(world, normal);
            var pending = new Queue<VoxelCoord64>();
            void Visit(VoxelCoord64 p)
            {
                if (!face.Cells.Contains(p) && world.TryGet(p, out _) && !world.TryGet(p + normal, out _))
                {
                    face.Cells.Add(p);
                    pending.Enqueue(p);
                }
            }
            Visit(start);
            while (pending.TryDequeue(out var cell))
            {
                Visit(cell + face.U); Visit(cell - face.U);
                Visit(cell + face.V); Visit(cell - face.V);
            }
            // 将相邻格合为横条，外轮廓单独保留，孔洞也会形成内圈。
            var shift = new Point3(Math.Max(0,normal.X), Math.Max(0,normal.Y), Math.Max(0,normal.Z));
            var u = Point(face.U);
            var v = Point(face.V);
            foreach (var c in face.Cells)
            {
                var corner = Point(c) + shift;
                if (!face.Cells.Contains(c - face.U))
                {
                    var end = c + face.U;
                    while (face.Cells.Contains(end)) end += face.U;
                    face.Strips.Add((corner, Point(end) + shift));
                    face.Edges.Add((corner,corner + v));
                }
                if (!face.Cells.Contains(c + face.U)) face.Edges.Add((corner + u,corner + u + v));
                if (!face.Cells.Contains(c - face.V)) face.Edges.Add((corner,corner + u));
                if (!face.Cells.Contains(c + face.V)) face.Edges.Add((corner + v,corner + v + u));
            }
            return face;
        }

        // 逐层记住无碰撞的距离，来回拖动时只检查尚未经过的新层。
        private int _clearDepth;
        private int _solidDepth = 1;
        private bool _gap;
        private bool _blocked;

        internal int ReachableDepth(int requested)
        {
            // 整面齐平推进。首层就是命中的表面，任何一列遇到空格都停止。
            if (requested < 0)
            {
                while (!_gap && _solidDepth < -requested)
                {
                    var offset = new VoxelCoord64(Normal.X * _solidDepth, Normal.Y * _solidDepth, Normal.Z * _solidDepth);
                    foreach (var cell in Cells)
                        if (!World.TryGet(cell - offset, out _)) { _gap = true; break; }
                    if (!_gap) _solidDepth++;
                }
                return Math.Max(requested, -_solidDepth);
            }
            while (!_blocked && _clearDepth < requested)
            {
                int next = _clearDepth + 1;
                var step = new VoxelCoord64(Normal.X * next, Normal.Y * next, Normal.Z * next);
                foreach (var cell in Cells)
                    if (World.TryGet(cell + step, out _)) { _blocked = true; break; }
                if (!_blocked) _clearDepth = next;
            }
            return Math.Min(requested, _clearDepth);
        }

        internal static Point3 Point(VoxelCoord64 p) => new(p.X,p.Y,p.Z);

        internal IEnumerable<(VoxelCoord64, VoxelValue)> Extrude(int depth)
        {
            depth = ReachableDepth(depth);
            foreach (var cell in Cells)
            {
                if (!World.TryGet(cell, out var value)) continue;
                var next = cell;
                for (int i = 0; i > depth; i--)
                {
                    yield return (next, default);
                    next -= Normal;
                }
                for (int i = 0; i < depth; i++)
                {
                    next += Normal;
                    yield return (next, value);
                }
            }
        }
    }

    private ModelFace? _face;
    private bool _pulling;
    private int _pullDepth;
    private Vector2 _pullStart, _pullStep;

    private void CancelPull()
    {
        _face = null;
        _pulling = false;
        _pullDepth = 0;
    }

    private void HandleFacePull(Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        _brushPreview = null;
        if (_voxelEditTargetId is not { } id || _sceneDocument is null ||
            !_objectVoxels.TryGetWorld(id, out var world) || ImGui.IsKeyPressed(ImGuiKey.Escape, false) ||
            ImGui.IsMouseDown(ImGuiMouseButton.Right) || ImGui.IsMouseDown(ImGuiMouseButton.Middle))
        {
            CancelPull();
            return;
        }
        if (!_pulling)
        {
            if (PickVoxel(mouse, origin, size, camera) is not { } hit ||
                !_objectVoxels.TryGetVisibleVoxel(_sceneDocument, uint.MaxValue, true, hit.Coordinate, out var owner, out _) ||
                owner != id)
            {
                CancelPull();
                return;
            }
            if (_face is null || _face.World != world || _face.Version != world.ContentVersion ||
                _face.Normal != hit.Normal || !_face.Cells.Contains(hit.Coordinate))
                _face = ModelFace.Find(world, hit.Coordinate, hit.Normal);
            if (_face is null || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;
            var center = ModelFace.Point(hit.Coordinate) + new Point3(.5f);
            if (!SceneProjection.Project(center, origin, size, camera, out var a, out _) ||
                !SceneProjection.Project(center + ModelFace.Point(hit.Normal), origin, size, camera, out var b, out _)) return;
            _pullStep = b-a;
            // 正对面时法线几乎没有屏幕投影，向上拖动仍可展开。
            if (MathF.Abs(Point3.Dot(camera.Forward, ModelFace.Point(hit.Normal))) > .995f || _pullStep.LengthSquared() < .0001f) _pullStep = new Vector2(0, -ImGui.GetFontSize()*.6f);
            else _pullStep = Vector2.Normalize(_pullStep) * Math.Max(_pullStep.Length(), ImGui.GetFontSize()*.2f);
            if (IsShiftPressed()) _pullStep = -_pullStep;
            _pullStart = mouse;
            _pulling = true;
        }
        if (_face is not { } face || face.World != world || face.Version != world.ContentVersion)
        {
            CancelPull();
            return;
        }
        int depth = (int)MathF.Round(Vector2.Dot(mouse - _pullStart, _pullStep) / _pullStep.LengthSquared());
        var limit = ProceduralVoxelBudget / face.Cells.Count;
        _pullDepth = face.ReachableDepth(Math.Clamp(depth, -limit, limit));
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left)) return;
        if (ImGui.IsMouseReleased(ImGuiMouseButton.Left) && _pullDepth != 0)
        {
            var target = _sceneDocument.Objects.FirstOrDefault(o => o.Id == id);
            if (target is not null) ApplyModelChanges(target, UiText.Get("展开"), face.Extrude(_pullDepth));
        }
        CancelPull();
    }

    private void DrawPullPreview(ImDrawListPtr draw, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (_face is not { } face) return;
        var delta = ModelFace.Point(face.Normal) * _pullDepth;
        var v = ModelFace.Point(face.V);
        bool Project(Point3 p, out Vector2 screen) => SceneProjection.Project(p, origin, size, camera, out screen, out _);
        void Strip(Point3 a, Point3 b, Point3 step, uint color)
        {
            if (Project(a, out var p) && Project(b, out var q) && Project(b+step, out var r) && Project(a+step, out var s))
                draw.AddQuadFilled(p,q,r,s,color);
        }
        var edge = _pullDepth < 0 ? 0xFF6060FFu : 0xFF22CFFFu;
        foreach (var (a,b) in face.Strips) Strip(a+delta,b+delta,v,_pullDepth < 0 ? 0x886060FFu : 0x884EDAFFu);
        foreach (var (a,b) in face.Edges)
        {
            if (_pullDepth != 0) Strip(a,b,delta,_pullDepth < 0 ? 0x555050FFu : 0x553EBBFFu);
            if (Project(a+delta, out var p) && Project(b+delta, out var q)) draw.AddLine(p,q,edge,2f);
        }
        if (_pulling)
        {
            var mouse = ImGui.GetIO().MousePos;
            draw.AddLine(_pullStart,mouse,edge,2f);
            draw.AddText(mouse + new Vector2(ImGui.GetFontSize()),edge,UiText.Format($"{_pullDepth:+0;-0;0} 格"));
        }
    }
}

using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Editor.Settings;
using MVoxel.Scene;
using MVoxel.Voxels;
using ViewPoint = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private GeometryParameters _stamp = new() { Shape = GeometryShape.Sphere, Radius = 4, Width = 8, Depth = 8, Height = 8 };
    private GeometryParameters? _cachedStamp;
    private VoxelCoord64[] _stampCells = [];
    private bool _stampOverBudget;
    private readonly List<VoxelCoord64> _pathPoints = [];
    private StableId? _pathOwner;
    private float _pathRadius = 1;
    private bool _pathClosed, _pathLinear, _shapeErase;

    private EditorTool _toolBeforeSample = EditorTool.Draw;

    private static readonly (string Id, string Label, EditorTool Tool)[] DrawingTools =
    [
        ("viewport.draw", "画笔", EditorTool.Draw),
        ("viewport.erase", "橡皮擦", EditorTool.Erase),
        ("viewport.recolor", "换色", EditorTool.Recolor),
        ("viewport.eyedropper", "吸管", EditorTool.Eyedropper),
        ("viewport.line", "直线", EditorTool.Line),
        ("viewport.fill", "填充", EditorTool.Fill),
        ("viewport.box", "框选填充", EditorTool.Box),
        ("viewport.boxErase", "框选擦除", EditorTool.BoxErase),
        ("viewport.geometry", "几何体", EditorTool.Geometry),
        ("viewport.curve", "曲线", EditorTool.Curve),
        ("viewport.extrude", "展开", EditorTool.Extrude),
    ];

    private void SelectDrawingTool(EditorTool tool)
    {
        if (_activeTool == tool) return;
        if (tool == EditorTool.Eyedropper)
            _toolBeforeSample = _activeTool is EditorTool.Recolor or EditorTool.Fill or EditorTool.Curve
                or EditorTool.Geometry or EditorTool.Line or EditorTool.Box or EditorTool.BoxErase ? _activeTool : EditorTool.Draw;
        else
        {
            _pathPoints.Clear();
            _shapeErase = false;
        }
        CancelPull();
        CancelShapeDrag();
        _activeTool = tool;
        _brushPreview = null;
    }

    private void HandleDrawingShortcut(ShortcutScheme scheme)
    {
        bool Pressed(string id) => ShortcutBindingRouter.IsPressed(scheme, id);
        foreach (var tool in DrawingTools)
        {
            if (!Pressed(tool.Id)) continue;
            if (_activeTool == EditorTool.Eyedropper && tool.Tool == EditorTool.Eyedropper)
                _activeTool = _toolBeforeSample;
            else SelectDrawingTool(tool.Tool);
            return;
        }
        int delta = Pressed("viewport.smaller") ? -1 : Pressed("viewport.larger") ? 1 : 0;
        if (delta != 0)
        {
            if (_activeTool == EditorTool.Curve) _pathRadius = Math.Clamp(_pathRadius + delta, .5F, 16F);
            else _brushRadius = Math.Clamp(_brushRadius + delta, 1, 8);
        }
        else if (Pressed("viewport.shape"))
            _brushShape = _brushShape == VoxelBrushShape.Cube ? VoxelBrushShape.Sphere : VoxelBrushShape.Cube;
        else if (Pressed("viewport.emission")) _brushEmissive = !_brushEmissive;
        else if (Pressed("viewport.colorOnly"))
        {
            SelectDrawingTool(EditorTool.Recolor);
            _onlyPaintColor = !_onlyPaintColor;
        }
        else if (Pressed("viewport.library"))
        {
            _showModelingTools = _showPaletteWindow = _focusModelingTools = true;
            _selectBrushLibrary = true;
        }
    }

    private bool _selectBrushLibrary;

    private string ShortcutLabel(string label, string id)
    {
        var binding = _editorSettings.ActiveScheme().Bindings.GetValueOrDefault(id);
        return string.IsNullOrEmpty(binding) ? label : $"{label}  {binding}";
    }

    private void DrawVoxelToolRow()
    {
        if (InspectorToggle(UiText.Get("仅显示当前模型"), ref _soloDrawing))
        {
            _soloWorld = _soloSource = null;
            _brushPreview = null;
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("临时隐藏其他模型和水面，笔刷只拾取当前模型。退出绘制后恢复。"));
        if (!_soloDrawing && _sceneDocument?.Environment is { ShowWater: true, WaterScenePreview: true })
            InspectorSliderIntField(UiText.Get("水面不透明度"), UiText.Get("只影响绘制时的场景预览。设为 0 隐藏水面，100 恢复正常显示。"),
                ref _editWaterPercent, 0, 100, "%d %");

        var bindings = _editorSettings.ActiveScheme().Bindings;
        float available = ImGui.GetContentRegionAvail().X, gap = ImGui.GetStyle().ItemSpacing.X;
        float min = DrawingTools.Max(t => ImGui.CalcTextSize(UiText.Get(t.Label)).X) + ImGui.GetFontSize() * 4F;
        int columns = available >= min * 2 + gap ? 2 : 1;
        float width = Math.Max(1, MathF.Floor((available + gap) / columns - gap));
        ImGui.PushID("ModelToolbox");
        for (int i = 0; i < DrawingTools.Length; i++)
        {
            if (i % columns != 0) ImGui.SameLine();
            var (id, label, tool) = DrawingTools[i];
            DrawToolButton(id, UiText.Get(label), tool, bindings.GetValueOrDefault(id) ?? "", width);
        }
        if (ImGui.Button(ShortcutLabel(UiText.Get("快捷键方案"), "viewport.shortcuts"), new Vector2(-1, 0)))
        {
            _shortcutSearch = UiText.Get("绘制模式");
            OpenSettings(0, 2, "editor.input.shortcuts");
        }
        if (IsBoxTool) ImGui.TextWrapped(UiText.Get(_activeTool == EditorTool.Box
            ? "左键填充 · Shift+左键擦除" : "左键擦除 · Shift+左键填充"));
        if (_activeTool == EditorTool.Extrude) ImGui.TextWrapped(UiText.Get("向外拖动展开，向内拖动擦除。正对面时上拉展开、下拉擦除。Shift 反转方向，Esc 取消。"));
        if (IsBoxTool)
        {
            SliderInt(UiText.Get("框选层数"), ref _boxDepth, 1, 256);
            ImGui.Checkbox(UiText.Get("空心长方体"), ref _hollowBox);
            ImGui.TextWrapped(UiText.Get("沿起始面框选。填充向外延伸，擦除从表面向内。Shift 反转，右键或 Esc 取消。"));
        }
        if (_activeTool != EditorTool.Extrude) DrawModelBrushPalette();
        if (_activeTool is EditorTool.Geometry or EditorTool.Curve)
        {
            ImGui.Separator();
            ImGui.Checkbox(UiText.Get("擦除范围内的体素"), ref _shapeErase);
            if (_activeTool == EditorTool.Geometry)
            {
                _stamp = DrawGeometryFields(_stamp);
                EnsureStamp();
                if (_stampOverBudget) ImGui.TextWrapped(ShapeBudgetMessage());
                else ImGui.TextDisabled(UiText.Format($"单击放置 · {_stampCells.Length:N0} 格"));
            }
            else
            {
                EnsurePathOwner();
                InspectorDragFloatField(UiText.Get("半径"), ref _pathRadius, .1f, .5f, 16f, "%.1f", null);
                _pathRadius = Math.Clamp(_pathRadius, .5f, 16f);
                ImGui.Checkbox(UiText.Get("折线"), ref _pathLinear);
                ImGui.SameLine();
                ImGui.Checkbox(UiText.Get("闭合"), ref _pathClosed);
                ImGui.TextWrapped(UiText.Format($"已放置 {_pathPoints.Count} 点 · 单击加点，Enter 完成，Esc 取消"));
                ImGui.BeginDisabled(_pathPoints.Count == 0);
                if (ImGui.Button(UiText.Get("撤回一点"))) _pathPoints.RemoveAt(_pathPoints.Count-1);
                ImGui.SameLine();
                if (ImGui.Button(UiText.Get("取消"))) _pathPoints.Clear();
                ImGui.EndDisabled();
                ImGui.BeginDisabled(_pathPoints.Count < (_pathClosed ? 3 : 2));
                if (ImGui.Button(UiText.Get("应用曲线"), new Vector2(-1,0))) CommitModelCurve();
                ImGui.EndDisabled();
            }
        }
        ImGui.PopID();
        ImGui.Separator();
    }

    private void EnsurePathOwner()
    {
        if (_pathOwner == _voxelEditTargetId) return;
        _pathOwner = _voxelEditTargetId;
        _pathPoints.Clear();
    }

    private void EnsureStamp()
    {
        if (_stamp == _cachedStamp) return;
        var world = _stamp.Generate(ProceduralVoxelBudget, out _stampOverBudget);
        _stampCells = world.EnumerateOccupied().Select(c => c.Coordinate).ToArray();
        _cachedStamp = _stamp;
    }

    private bool _curveReverse;
    private bool ShapeErase => _shapeErase ^ (_activeTool == EditorTool.Curve && _pathPoints.Count > 0
        ? _curveReverse : IsShiftPressed());

    private VoxelCoord64 ShapeAnchor(VoxelDda.Hit hit) => ShapeErase ? hit.Coordinate : hit.Coordinate + hit.Normal;

    private void HandleModelShapeInput(Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (_voxelEditTargetId is null) return;
        EnsurePathOwner();
        if (_activeTool == EditorTool.Curve && !ImGui.GetIO().WantTextInput)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.Escape, false)) _pathPoints.Clear();
            if (ImGui.IsKeyPressed(ImGuiKey.Enter, false)) { CommitModelCurve(); return; }
        }
        _brushPreview = PickShapeSurface(mouse, origin, size, camera, ShapeErase);
        if (_brushPreview is not { } hit || !ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;
        var anchor = ShapeAnchor(hit);
        if (_activeTool == EditorTool.Curve)
        {
            if (_pathPoints.Count == 0) _curveReverse = IsShiftPressed();
            if (_pathPoints.Count >= CurveRendererComponentData.MaximumPointCount)
                SetStatus(UiText.Get("已达到曲线控制点上限，请先应用曲线。"));
            else if (_pathPoints.Count == 0 || _pathPoints[^1] != anchor) _pathPoints.Add(anchor);
            return;
        }
        EnsureStamp();
        if (_stampOverBudget) { SetStatus(ShapeBudgetMessage()); return; }
        CommitCells(ShapeLabel(_stamp.Shape), _stampCells.Select(c => c + anchor).ToArray(),
            CurrentBrushValue(ShapeErase), _voxelEditTargetId);
    }

    // 用首点作局部原点，避免远离世界原点时单精度坐标吞掉半格。
    private CurveRendererComponentData ModelCurve(IReadOnlyList<VoxelCoord64> path, VoxelCoord64? hover = null)
    {
        var anchor = path[0];
        CurvePointData Point(VoxelCoord64 cell)
        {
            var p = cell - anchor;
            return CurvePointData.At(new Vector3(p.X + .5f, p.Y + .5f, p.Z + .5f));
        }
        var points = path.Select(Point).ToList();
        if (hover is { } next && next != path[^1]) points.Add(Point(next));
        return new CurveRendererComponentData(points.ToArray(), _pathClosed && points.Count >= 3,
            _pathLinear ? CurveInterpolation.Linear : CurveInterpolation.Bezier, Radius: _pathRadius);
    }

    private void CommitModelCurve()
    {
        EnsurePathOwner();
        if (_pathPoints.Count < (_pathClosed ? 3 : 2)) return;
        var world = CurveSpline.Rasterize(ModelCurve(_pathPoints), ProceduralVoxelBudget, out bool truncated);
        if (truncated) { SetStatus(ShapeBudgetMessage()); return; }
        var anchor = _pathPoints[0];
        CommitCells(UiText.Get(ShapeErase ? "擦除曲线" : "绘制曲线"), world.EnumerateOccupied().Select(c => c.Coordinate + anchor).ToArray(),
            CurrentBrushValue(ShapeErase), _voxelEditTargetId);
        _pathPoints.Clear();
    }

    private void DrawModelShapePreview(ImDrawListPtr draw, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (_voxelEditTargetId is null) return;
        uint color = ToPackedColor(ShapeErase ? System.Drawing.Color.IndianRed : System.Drawing.Color.DeepSkyBlue);
        VoxelCoord64? hover = _brushPreview is { } hit ? ShapeAnchor(hit) : null;
        bool Project(ViewPoint p, out Vector2 screen) => SceneProjection.Project(p, origin, size, camera, out screen, out _);
        ViewPoint Center(VoxelCoord64 c) => new(c.X+.5f, c.Y+.5f, c.Z+.5f);
        if (hover is { } cell) DrawCellWireframe(draw, origin, size, camera, cell, .51f, color, 1.5f);
        if (_activeTool == EditorTool.Geometry)
        {
            if (hover is not { } anchor) return;
            EnsureStamp();
            int step = Math.Max(1, (_stampCells.Length + 1535) / 1536);
            for (int i = 0; i < _stampCells.Length; i += step)
                if (Project(Center(anchor + _stampCells[i]), out var p)) draw.AddCircleFilled(p, ImGui.GetFontSize()*.09f, color, 5);
            return;
        }
        EnsurePathOwner();
        if (_pathPoints.Count == 0) return;
        foreach (var point in _pathPoints)
            if (Project(Center(point), out var p)) draw.AddCircleFilled(p, ImGui.GetFontSize()*.25f, color);
        var curve = ModelCurve(_pathPoints, hover);
        var samples = new List<CurveSample>();
        CurveSpline.BuildSamples(curve, curve.Resolution, samples);
        var offset = Center(_pathPoints[0]) - new ViewPoint(.5f);
        Vector2? previous = null;
        foreach (var sample in samples)
        {
            var v = sample.Position;
            if (!Project(offset + new ViewPoint(v.X,v.Y,v.Z), out var p)) { previous = null; continue; }
            if (previous is { } start) draw.AddLine(start, p, color, 2f);
            previous = p;
        }
    }
}

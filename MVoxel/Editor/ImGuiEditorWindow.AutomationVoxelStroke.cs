using System.Text.Json;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using Vector2 = System.Numerics.Vector2;

namespace MVoxel.Editor;

/// <summary>
/// 自动化体素笔画：让脚本和 MCP 能按屏幕点列复现一次绘制，
/// 默认只计算落格不写入，便于断言“一笔是否锁在同一平面”
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    // 由编辑器主线程驱动真实画笔，跨帧保留预览。只有 commit 允许写模型。
    private object ControlLiveBrush(JsonElement arguments) => RunOnUi(() =>
    {
        RequireAutomationArguments(arguments, UiText.Get("连续画笔"), "phase", "points", "windowSpace");
        var phase = ReadString(arguments, "phase");
        if (phase is not ("begin" or "move" or "commit" or "cancel"))
            throw new ArgumentException("phase: begin / move / commit / cancel");
        if (phase == "cancel")
        {
            if (_liveBrush is { Remote: true } pending) EndLiveBrush(pending, cancel: true);
            return HandleHistoryCommand("editor.history");
        }

        if (_project is null || _sceneDocument is null || _voxelEditTargetId is not { } id ||
            _activeTool != EditorTool.Draw || _historyConfirmation is not null || _projectOperation.IsRunning ||
            _sceneGizmoDragging || _pulling || _toolDragAnchor is not null || _leftStrokeErase is not null ||
            _liveBrush is { Remote: false } || _screenColorSampling)
            throw new InvalidOperationException(UiText.Get("请先在模型组件中进入绘制模式"));
        if (phase == "begin" ? _liveBrush is not null : _liveBrush?.Target != id)
            throw new InvalidOperationException(UiText.Get("笔划状态不匹配，请先检查撤销历史"));
        var points = ReadStrokePoints(arguments);
        var origin = _lastVoxelViewportOrigin;
        var size = _lastVoxelViewportSize;
        if (points.Count == 0 && phase != "commit")
            throw new ArgumentException(UiText.Get("points 至少需要一个 [x, y] 屏幕点"));
        ResolveStrokeCoordinates(arguments, points, origin, size);
        var camera = GetSceneCamera();
        if (phase == "begin")
        {
            var hit = PickVoxel(points[0], origin, size, camera);
            if (!TryBeginStrokePlane(hit, points[0], origin, size, camera, out _))
                throw new InvalidOperationException(UiText.Get("射线无法建立绘制平面，请把点放在视口内"));
            _simulatedStrokeHold = false;
            _liveBrush = new LiveBrush(id, CurrentBrushValue(false), _brushShape, _brushRadius,
                GetSceneInspectionWorld(SceneViewportWorld())) { Remote = true };
        }
        var stroke = _liveBrush!;
        try
        {
            foreach (var point in points)
            {
                ContinueLiveBrush(point, origin, size, camera);
                if (_liveBrush is null) throw new InvalidOperationException(DragBudgetMessage());
            }
            if (phase == "commit")
            {
                BeginEditorHistory();
                using (_historyFiles.Activate()) EndLiveBrush(stroke, cancel: false);
                EndEditorHistory(force: true);
            }
            return HandleHistoryCommand("editor.history");
        }
        catch
        {
            if (_liveBrush == stroke) EndLiveBrush(stroke, cancel: true);
            throw;
        }
    });

    private object ExecuteVoxelStroke(JsonElement arguments) => RunOnUi(() =>
    {
        if (ReadBoolean(arguments, "commit") != true) return SimulateVoxelStroke(arguments);
        BeginEditorHistory();
        object result;
        using (_historyFiles.Activate()) result = SimulateVoxelStroke(arguments);
        // 即便连续请求落在同一个刷新周期，一次提交仍是独立的撤销步骤。
        EndEditorHistory(force: true);
        return result;
    });

    /// <summary>返回的格子明细上限，避免一次响应塞进几十万格</summary>
    private const int MaximumReportedStrokeCells = 4096;

    /// <summary>
    /// 执行一次模拟笔画。绘制走与真实鼠标相同的平面解析，擦除按命中格，换色只取命中格，框选填充取首尾长方体
    /// </summary>
    /// <param name="arguments">命令参数</param>
    /// <returns>落格统计、平面与层值</returns>
    private object SimulateVoxelStroke(JsonElement arguments) => RunOnUi(() =>
    {
        if (_sceneDocument is null) throw new InvalidOperationException(UiText.Get("请先打开项目"));
        if (_liveBrush is not null || _leftStrokeErase is not null || _historyConfirmation is not null ||
            _projectOperation.IsRunning || _toolDragAnchor is not null || _pulling || _sceneGizmoDragging)
            throw new InvalidOperationException(UiText.Get("笔划状态不匹配，请先检查撤销历史"));
        var points = ReadStrokePoints(arguments);
        if (points.Count == 0) throw new ArgumentException(UiText.Get("points 至少需要一个 [x, y] 屏幕点"));
        var toolText = (ReadString(arguments, "tool") ?? "draw").Trim().ToLowerInvariant();
        if (toolText is not ("draw" or "erase" or "recolor" or "line" or "box" or "boxerase" or "geometry" or "curve"))
            throw new ArgumentException(UiText.Get("tool 只能是 draw、erase、recolor、line、box、boxErase、geometry 或 curve"));
        var shift = ReadBoolean(arguments, "shift") ?? false;
        var commit = ReadBoolean(arguments, "commit") ?? false;
        // hold 用于验收：提交后保持笔划冻结状态，便于截图确认区域缓冲是否显示新方块
        var hold = ReadBoolean(arguments, "hold") ?? false;
        var radius = Math.Clamp(ReadInteger(arguments, "radius") ?? _brushRadius, 1, 8);
        var camera = GetSceneCamera();
        var origin = _lastVoxelViewportOrigin;
        var size = _lastVoxelViewportSize;
        if (size.X <= 1F || size.Y <= 1F)
            throw new InvalidOperationException(UiText.Get("场景视口还没有尺寸，请先让编辑器渲染过至少一帧"));

        ResolveStrokeCoordinates(arguments, points, origin, size);
        var target = _voxelEditTargetId is { } current
            ? _sceneDocument.Objects.FirstOrDefault(item => item.Id == current)
            : null;
        var targetText = ReadString(arguments, "target");
        if (!string.IsNullOrWhiteSpace(targetText)) target = FindSceneObject(_sceneDocument, targetText);
        if (target is null || !target.Components.Any(component =>
                SceneComponentTypes.IsVoxelModel(component) && component.Enabled))
            throw new InvalidOperationException(UiText.Get("请先在带模型组件的对象上进入绘制模式，或用 target 指定对象"));

        //Shift 在画笔与橡皮擦之间互换，和界面上的左右手规则一致
        var erase = toolText switch
        {
            "draw" or "recolor" or "line" or "box" or "geometry" or "curve" => shift,
            "erase" or "boxerase" => !shift,
            _ => false,
        };

        var previousTarget = _voxelEditTargetId;
        var previousPlaneActive = _strokePlaneActive;
        var previousPlaneNormal = _strokePlaneNormal;
        var previousPlaneCell = _strokePlaneCell;
        var cells = new HashSet<VoxelCoord64>();
        var planeActive = false;
        var planeNormal = default(VoxelCoord64);
        long planeCell = 0;
        try
        {
            _voxelEditTargetId = target.Id;
            var dragShape = toolText is "line" or "box" or "boxerase";
            List<VoxelCoord64> resolved = dragShape ? []
                : toolText is "geometry" or "curve"
                ? points.Select(point => PickShapeSurface(point, origin, size, camera, erase))
                    .OfType<VoxelDda.Hit>().Select(hit => erase ? hit.Coordinate : hit.Coordinate + hit.Normal).ToList()
                : toolText == "recolor" || erase
                ? ResolveHitCells(points, origin, size, camera)
                : ResolvePlaneCells(points, origin, size, camera, out planeActive, out planeNormal, out planeCell);

            switch (toolText)
            {
                case "geometry":
                    EnsureStamp();
                    if (_stampOverBudget) throw new InvalidOperationException(ShapeBudgetMessage());
                    foreach (var anchor in resolved)
                    foreach (var offset in _stampCells)
                    {
                        cells.Add(anchor + offset);
                        if (cells.Count > ProceduralVoxelBudget) throw new InvalidOperationException(ShapeBudgetMessage());
                    }
                    break;
                case "curve":
                    if (resolved.Count < (_pathClosed ? 3 : 2) || resolved.Count > CurveRendererComponentData.MaximumPointCount)
                        throw new ArgumentException(UiText.Get("曲线控制点数量无效"));
                    var tube = CurveSpline.Rasterize(ModelCurve(resolved), ProceduralVoxelBudget, out var truncated);
                    if (truncated) throw new InvalidOperationException(ShapeBudgetMessage());
                    foreach (var cell in tube.EnumerateOccupied()) cells.Add(cell.Coordinate + resolved[0]);
                    break;
                case "line":
                case "boxerase":
                case "box":
                    if (PickShapeSurface(points[0], origin, size, camera, erase) is not { } hit ||
                        AxisIndexOf(hit.Normal) < 0) break;
                    planeActive = true;
                    planeNormal = hit.Normal;
                    var start = erase ? hit.Coordinate : hit.Coordinate + planeNormal;
                    planeCell = AxisValue(start, AxisIndexOf(planeNormal));
                    var end = start;
                    foreach (var point in points)
                        if (TryPickCellOnPlane(planeNormal, planeCell, point, origin, size, camera,
                                out var projected, erase ? .5F : -.5F)) end = projected;
                    var line = toolText == "line";
                    if (!line) end = BoxEnd(end, planeNormal, Math.Clamp(ReadInteger(arguments, "depth") ?? _boxDepth, 1, 256), erase);
                    if (!WithinDragBudget(start, end, line)) throw new InvalidOperationException(DragBudgetMessage());
                    cells.UnionWith(line ? VoxelEditingTools.LineCells(start, end)
                        : VoxelEditingTools.BoxCells(start, end, ReadBoolean(arguments, "hollow") ?? _hollowBox));
                    break;
                case "recolor":
                case "erase":
                    foreach (var cell in resolved)
                        foreach (var brushCell in VoxelBrush.CellsAround(cell, _brushShape,
                                     radius))
                            cells.Add(brushCell);
                    break;
                default:
                    for (var index = 0; index < resolved.Count; index++)
                    {
                        if (index > 0 && resolved[index - 1] != resolved[index])
                            foreach (var lineCell in VoxelEditingTools.LineCells(resolved[index - 1], resolved[index]))
                                if (lineCell != resolved[index - 1] && lineCell != resolved[index])
                                    foreach (var brushCell in VoxelBrush.CellsAround(lineCell, _brushShape, radius))
                                        cells.Add(brushCell);
                        foreach (var brushCell in VoxelBrush.CellsAround(resolved[index], _brushShape, radius))
                            cells.Add(brushCell);
                    }
                    break;
            }

            if (_sceneSliceEnabled)
            {
                var range = SliceRange;
                cells.RemoveWhere(cell => !range.Contains(SliceComponent(cell)));
            }

            if (commit && cells.Count > 0)
            {
                CommitCells(toolText switch
                {
                    "erase" => UiText.Get(erase ? "擦除体素" : "绘制体素"),
                    "recolor" => UiText.Get("换色体素"),
                    "box" or "boxerase" => UiText.Get(erase ? "框选擦除" : "框选填充"),
                    "line" => UiText.Get(erase ? "擦除直线" : "绘制直线"),
                    "geometry" => ShapeLabel(_stamp.Shape),
                    "curve" => UiText.Get("绘制曲线"),
                    _ => erase ? UiText.Get("擦除体素") : UiText.Get("绘制体素"),
                }, cells.ToArray(), CurrentBrushValue(erase), target.Id);
                if (hold)
                {
                    // 模拟真实拖动中的笔划状态：区域设为这次落格的外扩一格，并保持冻结，
                    // 便于用截图确认区域缓冲里的新方块是否真的显示出来
                    var minimum = new VoxelCoord64(long.MaxValue, long.MaxValue, long.MaxValue);
                    var maximum = new VoxelCoord64(long.MinValue, long.MinValue, long.MinValue);
                    foreach (var cell in cells)
                    {
                        minimum = new VoxelCoord64(Math.Min(minimum.X, cell.X), Math.Min(minimum.Y, cell.Y),
                            Math.Min(minimum.Z, cell.Z));
                        maximum = new VoxelCoord64(Math.Max(maximum.X, cell.X), Math.Max(maximum.Y, cell.Y),
                            Math.Max(maximum.Z, cell.Z));
                    }

                    _strokeEditRegionMinimum = minimum - new VoxelCoord64(1, 1, 1);
                    _strokeEditRegionMaximum = maximum + new VoxelCoord64(1, 1, 1);
                    _strokeEditRegionActive = true;
                    _simulatedStrokeHold = true;
                }
                else
                {
                    _simulatedStrokeHold = false;
                }
            }
            else if (!hold)
            {
                _simulatedStrokeHold = false;
            }
        }
        finally
        {
            _voxelEditTargetId = previousTarget;
            _strokePlaneActive = previousPlaneActive;
            _strokePlaneNormal = previousPlaneNormal;
            _strokePlaneCell = previousPlaneCell;
        }

        var axis = planeActive ? AxisIndexOf(planeNormal) : -1;
        var layerValues = axis >= 0
            ? cells.Select(cell => AxisValue(cell, axis)).Distinct().OrderBy(value => value).ToArray()
            : Array.Empty<long>();
        return new
        {
            tool = toolText,
            erase,
            commit,
            target = new { id = target.Id.ToString(), target.Name },
            plane = planeActive
                ? (object?)new
                {
                    active = true,
                    normal = new[] { planeNormal.X, planeNormal.Y, planeNormal.Z },
                    cell = planeCell,
                    axis,
                }
                : null,
            layerValues,
            //越层断言：平面模式下所有格子必须落在同一个法线层
            sameLayer = axis < 0 || layerValues.Length <= 1,
            cellCount = cells.Count,
            cells = cells.OrderBy(cell => cell.X).ThenBy(cell => cell.Y).ThenBy(cell => cell.Z)
                .Take(MaximumReportedStrokeCells)
                .Select(cell => new[] { cell.X, cell.Y, cell.Z }).ToArray(),
            truncated = cells.Count > MaximumReportedStrokeCells,
            viewport = new { origin = new[] { origin.X, origin.Y }, size = new[] { size.X, size.Y } },
        };
    });

    /// <summary>
    /// 把屏幕点解析成锁定平面内的落格；第一个点建立平面，其余点投影到同一平面
    /// </summary>
    /// <param name="points">屏幕点列</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <param name="planeActive">是否成功建立平面</param>
    /// <param name="planeNormal">平面法线</param>
    /// <param name="planeCell">绘制层坐标</param>
    /// <returns>每个屏幕点对应的落格</returns>
    private List<VoxelCoord64> ResolvePlaneCells(IReadOnlyList<Vector2> points, Vector2 origin, Vector2 size,
        SceneCamera camera, out bool planeActive, out VoxelCoord64 planeNormal, out long planeCell)
    {
        var resolved = new List<VoxelCoord64>();
        planeActive = false;
        planeNormal = default;
        planeCell = 0;
        for (var index = 0; index < points.Count; index++)
        {
            VoxelCoord64 cell;
            if (resolved.Count == 0)
            {
                var hit = PickVoxel(points[index], origin, size, camera);
                if (!TryBeginStrokePlane(hit, points[index], origin, size, camera, out cell))
                    throw new InvalidOperationException(UiText.Get("射线无法建立绘制平面，请把点放在视口内"));
                planeActive = true;
                planeNormal = _strokePlaneNormal;
                planeCell = _strokePlaneCell;
            }
            else if (!TryPickCellOnStrokePlane(points[index], origin, size, camera, out cell))
            {
                continue;
            }

            resolved.Add(cell);
        }

        return resolved;
    }

    /// <summary>
    /// 把屏幕点解析成命中格；用于擦除与换色这类不铺平面的操作
    /// </summary>
    /// <param name="points">屏幕点列</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <returns>命中的格子，未命中的点被跳过</returns>
    private List<VoxelCoord64> ResolveHitCells(IReadOnlyList<Vector2> points, Vector2 origin, Vector2 size,
        SceneCamera camera)
    {
        var resolved = new List<VoxelCoord64>();
        foreach (var point in points)
            if (PickVoxel(point, origin, size, camera) is { } hit) resolved.Add(hit.Coordinate);
        return resolved;
    }

    private static void ResolveStrokeCoordinates(JsonElement arguments, List<Vector2> points, Vector2 origin, Vector2 size)
    {
        var windowSpace = ReadBoolean(arguments, "windowSpace") ?? false;
        for (int i = 0; i < points.Count; i++)
        {
            if (!windowSpace) points[i] += origin;
            var p = points[i];
            if (!(p.X >= origin.X && p.X < origin.X + size.X && p.Y >= origin.Y && p.Y < origin.Y + size.Y))
                throw new ArgumentException(UiText.Get("笔划超出视口或点数超过 4096"));
        }
    }

    /// <summary>读取 points 参数：二维屏幕坐标数组</summary>
    /// <param name="arguments">命令参数</param>
    /// <returns>屏幕点列</returns>
    private static List<Vector2> ReadStrokePoints(JsonElement arguments)
    {
        var points = new List<Vector2>();
        if (!arguments.TryGetProperty("points", out var array)) return points;
        if (array.ValueKind != JsonValueKind.Array)
            throw new ArgumentException(UiText.Get("points 至少需要一个 [x, y] 屏幕点"));
        if (array.GetArrayLength() > MaximumReportedStrokeCells)
            throw new ArgumentException(UiText.Get("笔划超出视口或点数超过 4096"));
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2 ||
                item[0].ValueKind != JsonValueKind.Number || item[1].ValueKind != JsonValueKind.Number ||
                !item[0].TryGetSingle(out var x) || !item[1].TryGetSingle(out var y))
                throw new ArgumentException(UiText.Get("points 至少需要一个 [x, y] 屏幕点"));
            points.Add(new Vector2(x, y));
        }

        return points;
    }
}

using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using Point3 = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private StableId? _skinPaintEnd;
    private bool _skinLower = true, _skinErase, _skinSoft;
    private float _skinStrength = 1;
    private readonly Dictionary<VoxelCoord64, float> _skinCoverage = [];
    private float _skinWeight = .5f;
    private int _skinBrushRadius = 2;
    private HashSet<VoxelCoord64>? _skinStroke;
    private IkWeightPoint[]? _skinBefore;
    private readonly Dictionary<(bool Lower, VoxelCoord64 Offset), float> _skinOverrides = [];

    private static EditorCommandEntry[] SkinPaintCommands() =>
    [
        new("rig.paint", UiText.Get("动画片段"), UiText.Get("权重笔刷"), UiText.Get("在静止姿势上绘制另一根骨骼的影响"),
        [.. TargetIdOrName, Param("op", "string", false, "get | paint | erase | clear"),
            Param("lower", "boolean", false, UiText.Get("绘制下段")),
            Param("center", "integer[3]", false, UiText.Get("笔刷中心的世界格坐标")),
            Param("radius", "integer", false, "0–12"),
            Param("weight", "number", false, "0–1"),
            Param("strength", "number", false, "0–1"),
            Param("soft", "boolean", false, UiText.Get("柔边")),
            Param("heat", "boolean", false, UiText.Get("权重热图和笔刷")),
            Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))])
    ];

    private static VoxelCoord64 SkinOffset(VoxelCoord64 point, VoxelCoord64 pivot) =>
        new(checked(point.X - pivot.X), checked(point.Y - pivot.Y), checked(point.Z - pivot.Z));

    private void RequirePaintPose(IkChain chain)
    {
        var scene = RequireScene();
        if (HasAnimationPreview || _clipPlaying || _timelineWeatherPlaying || _activeExport != null ||
            _voxelEditTargetId.HasValue || _projectOperation.IsRunning || _worldLoadFailed)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        foreach (var item in new[] { chain.Upper, chain.Lower, chain.End })
            if (item.Locked || !scene.IsLayerVisible(item.LayerIndex) || !IsSceneObjectVisible(item))
                throw new InvalidOperationException(UiText.Format($"请检查部件锁定、可见性和模型组件：{item.Name}"));
        static bool Same(Vector3 v, Double3 bind) =>
            Math.Abs(Math.IEEERemainder(v.X - bind.X, 360)) < .01 &&
            Math.Abs(Math.IEEERemainder(v.Y - bind.Y, 360)) < .01 &&
            Math.Abs(Math.IEEERemainder(v.Z - bind.Z, 360)) < .01;
        if (chain.Binding is { } bind && (!Same(ReadModelRotation(chain.Upper), bind.UpperRotation) ||
            !Same(ReadModelRotation(chain.Lower), bind.LowerRotation) ||
            SkinOffset(chain.Joint, chain.Root) != bind.UpperVector || SkinOffset(chain.Tip, chain.Joint) != bind.LowerVector))
            throw new InvalidOperationException(UiText.Get("请回到绑定姿势再绘制权重。"));
    }

    private static void CollectSkinDab(VoxelWorld world, VoxelCoord64 pivot, VoxelCoord64 point, int radius,
        HashSet<VoxelCoord64> cells, Dictionary<VoxelCoord64, float>? coverage = null)
    {
        for (int z = -radius; z <= radius; z++)
        for (int y = -radius; y <= radius; y++)
        for (int x = -radius; x <= radius; x++)
        {
            if (x * x + y * y + z * z > radius * radius) continue;
            var p = new VoxelCoord64(checked(point.X + x), checked(point.Y + y), checked(point.Z + z));
            if (!world.TryGet(p, out var value) || value.IsEmpty) continue;
            var key = SkinOffset(p, pivot);
            cells.Add(key);
            if (coverage == null) continue;
            // 取整笔最大覆盖率，停留时不会随帧率增大权重。
            var t = 1 - MathF.Sqrt(x * x + y * y + z * z) / (radius + .5f);
            coverage[key] = Math.Max(coverage.GetValueOrDefault(key), t * t * (3 - 2 * t));
        }
    }

    private void CachePaint(IkWeightPoint[] points)
    {
        if (ReferenceEquals(_skinBefore, points)) return;
        _skinOverrides.Clear();
        foreach (var w in points) _skinOverrides[(w.Lower, w.Offset)] = w.OtherWeight;
        _skinBefore = points;
    }

    private int ChangeSkinWeights(IkChain chain, bool lower, HashSet<VoxelCoord64> cells, float weight,
        bool erase, bool clear, bool commit, float strength, Dictionary<VoxelCoord64, float>? coverage)
    {
        RequirePaintPose(chain);
        var end = chain.End;
        CachePaint(end.IkWeights);
        var after = new Dictionary<(bool Lower, VoxelCoord64 Offset), float>(_skinOverrides);
        var changed = clear ? after.Count : 0;
        if (clear) after.Clear();
        else foreach (var offset in cells)
        {
            var key = (lower, offset);
            if (erase)
            {
                if (after.Remove(key)) changed++;
            }
            else if (strength > 0)
            {
                var hasManual = after.TryGetValue(key, out var old);
                var mix = strength * (coverage?[offset] ?? 1);
                if (mix < 1 && !hasManual)
                {
                    var pivot = (lower ? chain.Lower : chain.Upper).Transform.Grid.Position;
                    var delta = TwoBoneIk.Difference(pivot, chain.Joint);
                    delta.X += offset.X;
                    delta.Y += offset.Y;
                    delta.Z += offset.Z;
                    old = (float)TwoBoneSkin.AutomaticWeight(delta.Length, end.IkSkinRadius > 0 ? end.IkSkinRadius : 6);
                }
                var next = mix >= 1 ? weight : old + (weight - old) * mix;
                if (hasManual && old == next) continue;
                after[key] = next;
                changed++;
            }
        }
        if (commit && changed > 0)
        {
            var result = after.Select(kv => new IkWeightPoint(kv.Key.Lower, kv.Key.Offset, kv.Value)).ToArray();
            void Apply()
            {
                end.IkWeights = result;
                if (!erase && !clear && end.IkSkinRadius == 0) end.IkSkinRadius = 6;
                MarkSceneDocumentDirty();
            }
            CommitClipCommand(Apply);
        }
        return changed;
    }

    private object ExecuteSkinPaint(IkChain chain, JsonElement args)
    {
        if (_skinStroke != null) throw new InvalidOperationException(UiText.Get("请先结束当前编辑或处理撤销确认"));
        var op = CellString(args, "op", args.TryGetProperty("center", out _) ? "paint" : "get");
        if (op is not ("get" or "paint" or "erase" or "clear")) throw new ArgumentException("op");
        var lower = CellBoolean(args, "lower", true);
        var commit = CellBoolean(args, "commit");
        var heat = CellBoolean(args, "heat");
        if (heat) RequirePaintPose(chain);
        var radius = args.TryGetProperty("radius", out var r) ? CellInteger(r, "radius", 0, 12) : 0;
        var weight = args.TryGetProperty("weight", out _) ? ReadNumber(args, "weight") : .5;
        if (weight is not (>= 0 and <= 1)) throw new ArgumentException("weight");
        var strength = args.TryGetProperty("strength", out _) ? ReadNumber(args, "strength") : 1;
        if (strength is not (>= 0 and <= 1)) throw new ArgumentException("strength");
        var coverage = CellBoolean(args, "soft") ? new Dictionary<VoxelCoord64, float>() : null;
        var item = lower ? chain.Lower : chain.Upper;
        var cells = new HashSet<VoxelCoord64>();
        VoxelCoord64? offset = null;
        double? automatic = null;
        if (args.TryGetProperty("center", out var center))
        {
            var p = CellPoint(center);
            offset = SkinOffset(p, item.Transform.Grid.Position);
            CollectSkinDab(IkWorld(item), item.Transform.Grid.Position, p, radius, cells, coverage);
            automatic = TwoBoneSkin.AutomaticWeight(TwoBoneIk.Difference(p, chain.Joint).Length, chain.End.IkSkinRadius);
        }
        else if (op is "paint" or "erase") throw new ArgumentException("center");
        var changed = op == "get" ? 0 : ChangeSkinWeights(chain, lower, cells, (float)weight.Value, op == "erase", op == "clear", commit, (float)strength.Value, coverage);
        if (args.TryGetProperty("heat", out _))
        {
            _skinPaintEnd = heat ? chain.End.Id : null;
            _skinLower = lower;
        }
        CachePaint(chain.End.IkWeights);
        return new { changed, commit, matched = cells.Count, count = _skinOverrides.Count, automatic,
            painted = offset is { } o && _skinOverrides.TryGetValue((lower, o), out var w) ? w : (float?)null,
            radius = chain.End.IkSkinRadius, heat = _skinPaintEnd == chain.End.Id };
    }

    private void DrawSkinPaint(IkChain chain)
    {
        var active = _skinPaintEnd == chain.End.Id;
        if (ImGui.Checkbox(UiText.Get("权重热图和笔刷"), ref active))
        {
            if (active) RequirePaintPose(chain);
            _skinPaintEnd = active ? chain.End.Id : null;
            _skinStroke = null;
        }
        if (!active) return;
        ImGui.Checkbox(UiText.Get("绘制下段"), ref _skinLower);
        ImGui.Checkbox(UiText.Get("恢复自动权重"), ref _skinErase);
        ImGui.SliderInt(UiText.Get("笔刷半径"), ref _skinBrushRadius, 0, 12);
        _skinBrushRadius = Math.Clamp(_skinBrushRadius, 0, 12);
        if (!_skinErase)
        {
            ImGui.SliderFloat(UiText.Get("另一骨权重"), ref _skinWeight, 0, 1);
            ImGui.SliderFloat(UiText.Get("笔刷强度"), ref _skinStrength, 0, 1);
            _skinStrength = Math.Clamp(_skinStrength, 0, 1);
            ImGui.Checkbox(UiText.Get("柔边"), ref _skinSoft);
        }
        _skinWeight = Math.Clamp(_skinWeight, 0, 1);
        ImGui.TextWrapped(UiText.Get("蓝色为本骨，红色为另一骨。左键拖动，Esc 退出。"));
    }

    private readonly Dictionary<(int, int), (Vector2 Pixel, float Depth, float Weight)> _heatPixels = [];

    private bool HandleSkinPaint(ImDrawListPtr draw, Vector2 origin, Vector2 size, SceneCamera camera, bool hovered)
    {
        if (HandleFullPaint(draw, origin, size, camera, hovered)) return true;
        if (_skinPaintEnd is not { } endId) return false;
        if (_selectedSceneObjectId != endId || ImGui.IsKeyPressed(ImGuiKey.Escape) ||
            GetSelectedSceneObject() is not { } end || FindIkChain(end) is not { } chain)
        {
            _skinPaintEnd = null;
            _skinStroke = null;
            return false;
        }
        try
        {
            RequirePaintPose(chain);
            var part = _skinLower ? chain.Lower : chain.Upper;
            var pivot = part.Transform.Grid.Position;
            var world = IkWorld(part);
            var mouse = ImGui.GetIO().MousePos;
            var hit = hovered && !_sceneMouseCaptured ? PickVoxel(mouse, origin, size, camera) : null;
            var target = hit is { } h && world.TryGet(h.Coordinate, out var cell) && !cell.IsEmpty
                ? hit : null;
            if (target is not null && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _skinStroke = [];
                _skinCoverage.Clear();
            }
            if (_skinStroke is { } stroke)
            {
                if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                {
                    _skinStroke = null;
                    ChangeSkinWeights(chain, _skinLower, stroke, _skinWeight, _skinErase, false, true, _skinStrength, _skinSoft ? _skinCoverage : null);
                }
                else if (target is { } dab)
                    CollectSkinDab(world, pivot, dab.Coordinate, _skinBrushRadius, stroke, _skinSoft ? _skinCoverage : null);
            }
            CachePaint(end.IkWeights);
            var center = target?.Coordinate ?? chain.Joint;
            var radius = end.IkSkinRadius > 0 ? end.IkSkinRadius : 6;
            draw.PushClipRect(origin, origin + size, true);
            try
            {
                // 局部热图按屏幕格分桶，仅保留最靠近相机的体素。大部件只查询笔尖或关节附近。
                var step = Math.Max(3f, ImGui.GetFontSize() * .24f);
                var samples = _heatPixels;
                samples.Clear();
                void Sample(VoxelCoord64 p)
                {
                    if (!SceneProjection.Project(new Point3(p.X + .5f, p.Y + .5f, p.Z + .5f),
                        origin, size, camera, out var pixel, out var depth) ||
                        pixel.X < origin.X || pixel.Y < origin.Y || pixel.X > origin.X + size.X ||
                        pixel.Y > origin.Y + size.Y) return;
                    var key = ((int)(pixel.X / step), (int)(pixel.Y / step));
                    if (samples.TryGetValue(key, out var old) && old.Depth <= depth) return;
                    var offset = SkinOffset(p, pivot);
                    var weight = (float)TwoBoneSkin.AutomaticWeight(TwoBoneIk.Difference(p, chain.Joint).Length, radius);
                    if (_skinStroke?.Contains(offset) == true)
                    {
                        if (!_skinErase)
                        {
                            weight = _skinOverrides.GetValueOrDefault((_skinLower, offset), weight);
                            weight += (_skinWeight - weight) * _skinStrength * (_skinSoft ? _skinCoverage[offset] : 1);
                        }
                    }
                    else if (_skinOverrides.TryGetValue((_skinLower, offset), out var manual)) weight = manual;
                    samples[key] = (pixel, depth, weight);
                }
                if (world.OccupiedVoxelCount <= 10000)
                {
                    foreach (var (p, _) in world.EnumerateOccupied()) Sample(p);
                }
                else
                {
                    for (int z = -12; z <= 12; z++)
                    for (int y = -12; y <= 12; y++)
                    for (int x = -12; x <= 12; x++)
                    {
                        var p = new VoxelCoord64(checked(center.X + x), checked(center.Y + y), checked(center.Z + z));
                        if (world.TryGet(p, out var value) && !value.IsEmpty) Sample(p);
                    }
                }
                foreach (var (pixel, depth, weight) in samples.Values)
                {
                    var color = new Vector4(weight, .22f + .65f * (1 - MathF.Abs(2 * weight - 1)), 1 - weight, .84f);
                    var half = new Vector2(Math.Clamp(.42f / SceneProjection.WorldPerPixel(size, camera, depth), step * .45f, 2 * step));
                    draw.AddRectFilled(pixel - half, pixel + half, ImGui.GetColorU32(color));
                }
                if (target is { } spot && SceneProjection.Project(new Point3(spot.Point.X, spot.Point.Y, spot.Point.Z),
                    origin, size, camera, out _, out var d))
                {
                    var extent = (_skinBrushRadius + .5f) / SceneProjection.WorldPerPixel(size, camera, d);
                    draw.AddCircle(mouse, extent, ImGui.GetColorU32(Vector4.One), 48, 2f);
                }
            }
            finally { draw.PopClipRect(); }
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            _skinPaintEnd = null;
            _skinStroke = null;
            SetStatus(ex.Message);
        }
        return true;
    }
}

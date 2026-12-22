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
    private FullWeightState? _fullPaint;
    private HashSet<VoxelCoord64>? _fullStroke;
    private int _fullBone, _fullBrush = 1;
    private float _fullWeight = .8f;
    private bool _fullErase;

    private sealed class FullWeightState(SceneObject source, SceneObject[] parts, int[] parents,
        FullSkin weights, VoxelWorld rest, SceneObject target, GridTransform basis, int radius)
    {
        public SceneObject Source => source;
        public SceneObject[] Parts => parts;
        public int[] Parents => parents;
        public FullSkin Weights => weights;
        public VoxelWorld Rest => rest;
        public SceneObject Target => target;
        public GridTransform Basis => basis;
        public int Radius => radius;
        public readonly Dictionary<VoxelCoord64, FullSkinBinding.Point> Points = [];
        public JsonElement Original = EnabledModel(source)!.Data;
        public readonly GridTransform Grid = source.Transform.Grid;

        public void Restore(FullSkinBinding? binding)
        {
            if (binding == null) return;
            var indices = parts.Select((o, i) => (o.Id, i)).ToDictionary(pair => pair.Id, pair => pair.i);
            if (binding.Root != parts[0].Id) throw Stale();
            foreach (var point in binding.Points)
            {
                var cell = MapCell(point.Local, Grid, false);
                if (!rest.TryGet(cell, out var value) || value.IsEmpty) continue;
                var shares = new FullSkin.Share[point.Shares.Length];
                for (int i = 0; i < shares.Length; i++)
                {
                    var share = point.Shares[i];
                    if (!indices.TryGetValue(share.Child, out var child) || !weights.HasBone(child)) throw Stale();
                    shares[i] = new(child, share.Weight);
                }
                weights.Write(cell, shares);
                Points[cell] = point;
            }
            static Exception Stale() => new InvalidOperationException(UiText.English
                ? "The rig or a painted bone changed. Restore it or clear the old weights first."
                : "驱动骨架或已绘制骨段变化，请还原或先清空旧权重。");
        }

        public int Apply(HashSet<VoxelCoord64> cells, int bone, double weight, bool erase)
        {
            int changed = 0;
            foreach (var cell in cells)
            {
                if (erase)
                {
                    if (!Points.Remove(cell)) continue;
                    weights.Write(cell, []);
                }
                else
                {
                    if (Points.ContainsKey(cell) && weights.Weight(cell, bone) == weight) continue;
                    var shares = weights.Paint(cell, bone, weight);
                    var local = MapCell(cell, Grid, true);
                    Points[cell] = new(local, shares.Select(s => new FullSkinBinding.Share(parts[s.Child].Id, s.Weight)).ToArray());
                    weights.Write(cell, shares);
                }
                changed++;
            }
            return changed;
        }
    }

    private void StoreFullWeights(FullWeightState state)
    {
        if (state.Source.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
        var model = EnabledModel(state.Source);
        if (model == null || !model.Data.Equals(state.Original) || state.Grid != state.Source.Transform.Grid)
            throw new InvalidOperationException(UiText.English ? "Model changed. Reopen the brush." : "模型已变化，请重新开启笔刷。");
        var binding = new FullSkinBinding(1, state.Parts[0].Id, state.Radius, state.Points.Values.ToArray());
        CommitClipCommand(() =>
        {
            binding.Write(model);
            state.Original = model.Data;
            MarkSceneDocumentDirty();
        });
        _fullSummary = $"{UiText.Get("全身蒙皮")} · {binding.Points.Length:N0}";
    }

    private object ExecuteFullWeights(JsonElement args, string op, SceneObject source, SceneObject root,
        int radius, SceneObject? bone, bool commit)
    {
        if (_fullStroke != null) throw new InvalidOperationException(UiText.Get("请先结束当前编辑或处理撤销确认"));
        var state = PrepareFullWeights(source, root, radius, op == "clear");
        var child = Array.IndexOf(state.Parts, bone);
        if ((bone != null || op == "paint") && !state.Weights.HasBone(child)) throw new ArgumentException("boneId");
        var brush = args.TryGetProperty("brush", out var b) ? CellInteger(b, "brush", 0, 12) : 0;
        double weight = args.TryGetProperty("weight", out _) ? ReadNumber(args, "weight") ?? throw new ArgumentException("weight") : .8;
        if (weight is not (>= 0 and <= 1)) throw new ArgumentException("weight");
        var cells = new HashSet<VoxelCoord64>();
        VoxelCoord64? center = null;
        if (args.TryGetProperty("center", out var c))
        {
            center = CellPoint(c);
            CollectSkinDab(state.Rest, default, center.Value, brush, cells);
        }
        else if (op is "paint" or "erase") throw new ArgumentException("center");
        int changed = op switch
        {
            "clear" => FullSkinBinding.Read(EnabledModel(source))?.Points.Length ?? 0,
            "paint" or "erase" => state.Apply(cells, child, weight, op == "erase"),
            _ => 0
        };
        if (commit && op != "get" && (changed > 0 || op is "bind" or "clear"))
        {
            StoreFullWeights(state);
            _fullPaint = null;
        }
        var sample = center ?? state.Rest.EnumerateOccupied().First().Item1;
        return new
        {
            op, commit, radius, changed, matched = cells.Count, painted = state.Points.Count,
            rootId = root.Id.ToString(), bound = FullSkinBinding.Read(EnabledModel(source)) != null,
            cells = state.Rest.OccupiedVoxelCount, usedBones = state.Weights.UsedBones, blendedCells = state.Weights.BlendedCells,
            center = CellArray(sample), manual = state.Points.ContainsKey(sample),
            shares = state.Weights.Read(sample).Select(s => new
            {
                boneId = state.Parts[s.Child].Id.ToString(), boneName = state.Parts[s.Child].Name, weight = s.Weight
            }).ToArray()
        };
    }

    private long _fullRevision;

    private void DrawFullWeights(SceneObject source, SceneObject root)
    {
        if (_fullPaint != null && (_fullPaint.Source != source || _fullPaint.Parts[0] != root ||
            _fullPaint.Radius != _fullRadius))
        {
            _fullPaint = null;
            _fullStroke = null;
        }
        if (ImGui.Button(UiText.English ? "Save binding" : "保存绑定"))
            StoreFullWeights(PrepareFullWeights(source, root, _fullRadius));
        if (ImGui.Button(UiText.English ? "Clear painted weights" : "清空手绘权重"))
        {
            _fullPaint = null;
            _fullStroke = null;
            StoreFullWeights(PrepareFullWeights(source, root, _fullRadius, true));
        }
        bool active = _fullPaint != null;
        if (ImGui.Checkbox(UiText.Get("权重热图和笔刷"), ref active))
        {
            _fullStroke = null;
            if (active && HasAnimationPreview)
                throw new InvalidOperationException(UiText.Get("请回到绑定姿势再绘制权重。"));
            if (active && source.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
            _fullPaint = active ? PrepareFullWeights(source, root, _fullRadius) : null;
            _fullRevision = _historySceneRevision;
            if (_fullPaint is { } start)
                _fullBone = Enumerable.Range(1, start.Parts.Length - 1).First(start.Weights.HasBone);
        }
        if (_fullPaint is not { } state) return;
        string Name(int i) => $"{state.Parts[state.Parents[i]].Name} → {state.Parts[i].Name}";
        BeginInspectorField(UiText.English ? "Bone" : "目标骨段", null);
        if (ImGui.BeginCombo("##Bone", Name(_fullBone)))
        {
            for (int i = 1; i < state.Parts.Length; i++)
                if (state.Weights.HasBone(i) && ImGui.Selectable($"{Name(i)}##{i}", i == _fullBone)) _fullBone = i;
            ImGui.EndCombo();
        }
        InspectorSliderIntField(UiText.Get("笔刷半径"), null, ref _fullBrush, 0, 12);
        ImGui.Checkbox(UiText.Get("恢复自动权重"), ref _fullErase);
        if (!_fullErase) InspectorSliderFloatField(UiText.English ? "Weight" : "骨段权重", null, ref _fullWeight, 0, 1, "%.3f");
        ImGui.TextWrapped(UiText.English ? "Blue 0 → red 1. Drag to paint. Esc exits." : "蓝色 0 → 红色 1。左键拖动，Esc 退出。");
    }

    private bool HandleFullPaint(ImDrawListPtr draw, Vector2 origin, Vector2 size, SceneCamera camera, bool hovered)
    {
        if (_fullPaint is not { } state) return false;
        if (_historySceneRevision != _fullRevision || GetSelectedSceneObject() != state.Source ||
            _selectedSceneObjectId != state.Source.Id || ImGui.IsKeyPressed(ImGuiKey.Escape) ||
            _skinPaintEnd.HasValue || _voxelEditTargetId.HasValue || _activeExport != null || _clipPlaying ||
            HasAnimationPreview || _projectOperation.IsRunning || _worldLoadFailed || _timelineWeatherPlaying ||
            _voxelStage != null || state.Source.Locked)
        {
            _fullStroke = null;
            _fullPaint = null;
            return false;
        }
        try
        {
            var world = state.Rest;
            var mouse = ImGui.GetIO().MousePos;
            var hit = hovered && !_sceneMouseCaptured ? PickVoxel(mouse, origin, size, camera) : null;
            var target = hit is { } h && world.TryGet(h.Coordinate, out var value) && !value.IsEmpty ? hit : null;
            if (target != null && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) _fullStroke = [];
            if (_fullStroke is { } stroke)
            {
                if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
                {
                    _fullStroke = null;
                    if (state.Apply(stroke, _fullBone, _fullWeight, _fullErase) > 0)
                    {
                        StoreFullWeights(state);
                        _fullRevision = _historySceneRevision;
                    }
                }
                else if (target is { } dab)
                    CollectSkinDab(world, default, dab.Coordinate, _fullBrush, stroke);
            }
            var center = target?.Coordinate ?? state.Parts[_fullBone].Transform.Grid.Position;
            var pixels = _heatPixels;
            pixels.Clear();
            var step = Math.Max(3f, ImGui.GetFontSize() * .24f);
            void Sample(VoxelCoord64 p)
            {
                if (!SceneProjection.Project(new Point3(p.X + .5f, p.Y + .5f, p.Z + .5f), origin, size, camera,
                    out var pixel, out var depth) || pixel.X < origin.X || pixel.Y < origin.Y ||
                    pixel.X > origin.X + size.X || pixel.Y > origin.Y + size.Y) return;
                var key = ((int)(pixel.X / step), (int)(pixel.Y / step));
                if (pixels.TryGetValue(key, out var previous) && previous.Depth <= depth) return;
                var w = !_fullErase && _fullStroke?.Contains(p) == true ? _fullWeight : (float)state.Weights.Weight(p, _fullBone);
                pixels[key] = (pixel, depth, w);
            }
            if (world.OccupiedVoxelCount <= 32000)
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
                    if (world.TryGet(p, out var cell) && !cell.IsEmpty) Sample(p);
                }
            }
            draw.PushClipRect(origin, origin + size, true);
            try
            {
                foreach (var (pixel, depth, w) in pixels.Values)
                {
                    var color = new Vector4(w, .22f + .65f * (1 - MathF.Abs(2 * w - 1)), 1 - w, .84f);
                    var half = new Vector2(Math.Clamp(.42f / SceneProjection.WorldPerPixel(size, camera, depth), step * .45f, 2 * step));
                    draw.AddRectFilled(pixel - half, pixel + half, ImGui.GetColorU32(color));
                }
                if (target is { } spot && SceneProjection.Project(new Point3(spot.Point.X, spot.Point.Y, spot.Point.Z),
                    origin, size, camera, out _, out var d))
                    draw.AddCircle(mouse, (_fullBrush + .5f) / SceneProjection.WorldPerPixel(size, camera, d),
                        ImGui.GetColorU32(Vector4.One), 48, 2f);
            }
            finally { draw.PopClipRect(); }
        }
        catch (Exception ex) when (AnimationEditError(ex))
        {
            _fullStroke = null;
            _fullPaint = null;
            SetStatus(ex.Message);
        }
        return true;
    }
}

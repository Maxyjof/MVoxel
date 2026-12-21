using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private enum SliceMode { Negative, Positive, Layer, Slab }
    private bool _sceneSliceEnabled;
    private int _sceneSliceAxis;
    private SliceMode _sliceMode;
    private int _sliceThickness = 5;
    private (long? X, long? Y, long? Z) _slicePositions;
    private readonly SliceCache _sliceCache = new(), _sliceDragCache = new();

    private long SliceComponent(VoxelCoord64 point) =>
        _sceneSliceAxis switch { 0 => point.X, 1 => point.Y, _ => point.Z };

    private long? SlicePosition
    {
        get => _sliceOblique ? _sliceOffset : _sceneSliceAxis switch { 0 => _slicePositions.X, 1 => _slicePositions.Y, _ => _slicePositions.Z };
        set
        {
            if (_sliceOblique) _sliceOffset = value;
            else if (_sceneSliceAxis == 0) _slicePositions.X = value;
            else if (_sceneSliceAxis == 1) _slicePositions.Y = value;
            else _slicePositions.Z = value;
        }
    }

    // 使用十进制中间值，避免大坐标平移或正负两端求中点时溢出。
    private static long SliceClamp(decimal value, long low = long.MinValue, long high = long.MaxValue) =>
        (long)Math.Clamp(value, low, high);

    private readonly record struct SliceInterval(long Low, long High)
    {
        public bool Contains(long value) => value >= Low && value <= High;
        public SliceInterval ShiftBack(long offset) => new(
            Low == long.MinValue ? Low : SliceClamp((decimal)Low - offset),
            High == long.MaxValue ? High : SliceClamp((decimal)High - offset));
    }

    private SliceInterval SliceRange
    {
        get
        {
            long p = SlicePosition ?? 0;
            return _sliceMode switch
            {
                SliceMode.Negative => new(long.MinValue, p),
                SliceMode.Positive => new(p, long.MaxValue),
                SliceMode.Layer => new(p, p),
                _ => new(SliceClamp((decimal)p - (_sliceThickness - 1) / 2),
                    SliceClamp((decimal)p + _sliceThickness / 2))
            };
        }
    }

    private bool _sliceGhost, _sliceEdges = true, _sliceHandle = true, _sliceOblique;
    private float _sliceOpacity = .22F, _sliceYaw = 35, _slicePitch = 18;
    private long? _sliceOffset;
    private (SliceInterval? X, SliceInterval? Y, SliceInterval? Z) _slicePins;
    private VoxelCoord64 _slicePivot;
    private long _sliceLow, _sliceHigh;
    private SliceInterval? Pinned => _sceneSliceAxis switch { 0 => _slicePins.X, 1 => _slicePins.Y, _ => _slicePins.Z };
    private void Pin(SliceInterval? range)
    {
        if (_sceneSliceAxis == 0) _slicePins.X = range;
        else if (_sceneSliceAxis == 1) _slicePins.Y = range;
        else _slicePins.Z = range;
    }

    private Vector3 SliceNormal
    {
        get
        {
            if (!_sliceOblique) return _sceneSliceAxis switch { 0 => Vector3.UnitX, 1 => Vector3.UnitY, _ => Vector3.UnitZ };
            float a = _sliceYaw*MathF.PI/180, b = _slicePitch*MathF.PI/180;
            return new(MathF.Cos(a)*MathF.Cos(b), MathF.Sin(b), MathF.Sin(a)*MathF.Cos(b));
        }
    }

    private readonly record struct CutVolume(SliceInterval? X, SliceInterval? Y, SliceInterval? Z,
        SliceInterval? Angled, Vector3 Normal, VoxelCoord64 Pivot, VoxelCoord64 Shift = default)
    {
        public bool Contains(VoxelCoord64 cell)
        {
            var p = cell + Shift;
            if (X is { } x && !x.Contains(p.X) || Y is { } y && !y.Contains(p.Y) ||
                Z is { } z && !z.Contains(p.Z)) return false;
            if (Angled is not { } plane) return true;
            double projection = ((double)p.X-Pivot.X)*Normal.X + ((double)p.Y-Pivot.Y)*Normal.Y +
                ((double)p.Z-Pivot.Z)*Normal.Z;
            return projection >= plane.Low-.5 && projection < plane.High+.5;
        }

        public VoxelWorld Clip(VoxelWorld source)
        {
            if (Angled == null)
            {
                if (X is { } x && Y == null && Z == null) return Axis(0,x.ShiftBack(Shift.X));
                if (Y is { } y && X == null && Z == null) return Axis(1,y.ShiftBack(Shift.Y));
                if (Z is { } z && X == null && Y == null) return Axis(2,z.ShiftBack(Shift.Z));
            }
            // 交集为凸集。沿每个约束的法向取区块极值，仅裁切跨界区块。
            var result = new VoxelWorld();
            foreach (var key in source.LoadedChunks)
            {
                if (!source.TryGetChunk(key,out var chunk)) continue;
                var start = new VoxelCoord64(key.X*VoxelWorld.ChunkSize,key.Y*VoxelWorld.ChunkSize,key.Z*VoxelWorld.ChunkSize);
                const int side = VoxelWorld.ChunkSize-1;
                var lo = start + Shift;
                var hi = lo + new VoxelCoord64(side,side,side);
                if (X is { } xx && (lo.X>xx.High || hi.X<xx.Low) ||
                    Y is { } yy && (lo.Y>yy.High || hi.Y<yy.Low) ||
                    Z is { } zz && (lo.Z>zz.High || hi.Z<zz.Low)) continue;
                bool whole = true, any = false;
                for (int i=0;i<8;i++)
                {
                    var corner = start + new VoxelCoord64((i&1)*side,((i>>1)&1)*side,((i>>2)&1)*side);
                    bool inside = Contains(corner);
                    whole &= inside;
                    any |= inside;
                }
                if (whole) { result.AdoptChunk(key,chunk.Clone()); continue; }
                if (!any && Angled is { } a && X == null && Y == null && Z == null)
                {
                    double d = ((double)lo.X-Pivot.X+side*.5)*Normal.X + ((double)lo.Y-Pivot.Y+side*.5)*Normal.Y +
                        ((double)lo.Z-Pivot.Z+side*.5)*Normal.Z;
                    double radius = side*.5*(Math.Abs(Normal.X)+Math.Abs(Normal.Y)+Math.Abs(Normal.Z));
                    if (d+radius < a.Low-.5 || d-radius >= a.High+.5) continue;
                }
                var part = new SparseVoxelChunk();
                foreach (var (index,value) in chunk.Snapshot)
                {
                    var p = SparseVoxelChunk.FromIndex(index);
                    if (Contains(start + new VoxelCoord64(p.X,p.Y,p.Z))) part.Set(p,value);
                }
                if (part.OccupiedCount>0) result.AdoptChunk(key,part);
            }
            return result;

            VoxelWorld Axis(int axis, SliceInterval range) => VoxelWorldSlice.CreateRange(source,axis,range.Low,range.High);
        }
    }

    private CutVolume CurrentCut
    {
        get
        {
            var (x,y,z) = _slicePins;
            if (_sliceOblique) return new(x,y,z,SliceRange,SliceNormal,_slicePivot);
            if (_sceneSliceAxis == 0) x = SliceRange;
            else if (_sceneSliceAxis == 1) y = SliceRange;
            else z = SliceRange;
            return new(x,y,z,null,default,default);
        }
    }

    private sealed class SliceCache
    {
        private VoxelWorld? _source, _result, _display;
        private (int Version, CutVolume Cut) _key;
        private bool _ghost;
        private int _occupied;
        public int? VisibleCount(VoxelWorld world, CutVolume cut) =>
            ReferenceEquals(world,_source) && _key == (world.ContentVersion,cut) ? _occupied : null;
        public void Clear() => _source = _result = _display = null;
        public VoxelWorld Get(VoxelWorld source, CutVolume cut)
        {
            var key = (source.ContentVersion,cut);
            if (_result != null && ReferenceEquals(_source,source) && _key == key) return _result;
            _result = cut.Clip(source);
            _display = null;
            _occupied = _result.OccupiedVoxelCount;
            _source = source;
            _key = key;
            return _result;
        }

        // 只有提交到场景 GPU 的副本携带辅助标志。拾取、笔刷和导出始终使用原始值。
        private static readonly VoxelCoord64[] Neighbors =
            [new(-1,0,0),new(1,0,0),new(0,-1,0),new(0,1,0),new(0,0,-1),new(0,0,1)];
        public VoxelWorld Display(VoxelWorld source, CutVolume cut, bool ghost, bool edges)
        {
            var visible = Get(source,cut);
            if (!ghost && !edges) return visible;
            if (_display != null && _ghost == ghost) return _display;
            var output = new VoxelWorld();
            foreach (var (point,value) in (ghost ? source : visible).EnumerateOccupied())
            {
                bool hidden = ghost && !cut.Contains(point);
                bool boundary = false;
                foreach (var delta in Neighbors)
                {
                    var other = point + delta;
                    if (hidden ? !source.TryGet(other,out _) : !cut.Contains(other) && source.TryGet(other,out _))
                    { boundary = true; break; }
                }
                if (hidden && !boundary) continue;
                byte flags = (byte)((value.Flags & 63) | (hidden ? 128 : boundary ? 64 : 0));
                output.Set(point,value with { Flags = flags });
            }
            _ghost = ghost;
            return _display = output;
        }
    }

    private VoxelWorld GetSceneInspectionWorld(VoxelWorld source) =>
        _sceneSliceEnabled ? _sliceCache.Get(source,CurrentCut) : source;

    private VoxelWorld SliceDisplay(VoxelWorld source) =>
        _sceneSliceEnabled ? _sliceCache.Display(source,CurrentCut,_sliceGhost,_sliceEdges) : source;

    private void ResetSceneSlice()
    {
        _sceneSliceEnabled = false;
        _slicePositions = default;
        _slicePins = default;
        _sliceOffset = null;
        _sliceOblique = _sliceDragging = _sliceGhost = false;
        _sliceEdges = _sliceHandle = true;
        _sliceYaw = 35; _slicePitch = 18; _sliceOpacity = .22F;
        _sliceMode = SliceMode.Negative;
        _sceneSliceAxis = 0;
        _sliceThickness = 5;
        _sliceCache.Clear();
        _sliceDragCache.Clear();
        _sceneSliceBoundsSource = null;
    }

    private unsafe void DrawSceneSliceControls()
    {
        if (!_sceneSliceEnabled) return;
        var world = SceneViewportWorld();
        if (!TryGetSceneSliceBounds(world, out var min, out var max))
        {
            ImGui.TextDisabled(UiText.Get("场景中没有体素"));
            return;
        }

        var previous = (CurrentCut, _sliceGhost, _sliceEdges);
        static long Middle(long l, long h) => SliceClamp(l + decimal.Floor(((decimal)h-l)/2));
        _slicePivot = new(Middle(min.X,max.X),Middle(min.Y,max.Y),Middle(min.Z,max.Z));
        ImGui.PushID("SceneSliceBar");
        var style = ImGui.GetStyle();
        float font = ImGui.GetFontSize(), gap = style.ItemInnerSpacing.X;
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        void Next(float width, float spacing)
        {
            if (ImGui.GetItemRectMax().X + spacing + width <= right) ImGui.SameLine(0, spacing);
        }
        bool Choice(string text, bool active, float width)
        {
            if (active) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));
            bool pressed = ImGui.Button(text, new Vector2(width, 0));
            if (active) ImGui.PopStyleColor();
            return pressed;
        }

        float axisWidth = Math.Max(ImGui.GetFrameHeight() * 1.55F, ImGui.CalcTextSize("X").X + style.FramePadding.X * 2);
        for (int i = 0; i < 3; ++i)
        {
            if (i > 0) Next(axisWidth, gap);
            if (Choice("XYZ"[i].ToString(), !_sliceOblique && _sceneSliceAxis == i, axisWidth))
            {
                _sceneSliceAxis = i;
                _sliceOblique = false;
                if (Pinned is { } pin)
                {
                    _sliceMode = pin.Low == long.MinValue ? SliceMode.Negative : pin.High == long.MaxValue
                        ? SliceMode.Positive : pin.Low == pin.High ? SliceMode.Layer : SliceMode.Slab;
                    if (_sliceMode == SliceMode.Slab) _sliceThickness = (int)((decimal)pin.High-pin.Low+1);
                }
            }
            var a = ImGui.GetItemRectMin();
            var b = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddRectFilled(new Vector2(a.X, b.Y - Math.Max(2, font * .14F)), b,
                ToPackedColor(AxisColor(i)));
        }

        float freeWidth = ImGui.CalcTextSize(UiText.Get("斜切")).X + 2*style.FramePadding.X;
        Next(freeWidth,gap);
        if (Choice(UiText.Get("斜切"),_sliceOblique,freeWidth)) _sliceOblique = true;
        long low = SliceComponent(min), high = SliceComponent(max);
        if (_sliceOblique)
        {
            var n = SliceNormal;
            double extent = Math.Abs(n.X)*Math.Ceiling(((double)max.X-min.X)/2) +
                Math.Abs(n.Y)*Math.Ceiling(((double)max.Y-min.Y)/2) +
                Math.Abs(n.Z)*Math.Ceiling(((double)max.Z-min.Z)/2);
            high = (long)Math.Min(long.MaxValue/2,Math.Round(extent));
            low = -high;
        }
        _sliceLow = low; _sliceHigh = high;
        decimal span = (decimal)high - low;
        long middle = SliceClamp(low + decimal.Floor(span / 2));
        long position = Math.Clamp(SlicePosition ?? middle, low, high);
        for (int i = 0; i < 4; ++i)
        {
            string name = UiText.Get(i switch { 0 => "保留负侧", 1 => "保留正侧", 2 => "单层", _ => "厚切片" });
            float width = ImGui.CalcTextSize(name).X + style.FramePadding.X * 2 + font * .45F;
            Next(width, i == 0 ? font : gap);
            if (Choice(name, (int)_sliceMode == i, width)) _sliceMode = (SliceMode)i;
        }

        if (_sliceMode == SliceMode.Slab)
        {
            string label = UiText.Get("厚度");
            float width = font * 4;
            Next(ImGui.CalcTextSize(label).X + gap + width, font);
            var drag = BeginInspectorField(label, UiText.Get("以当前位置为中心，偶数厚度向正侧多保留一格。"), true, width);
            int limit = (int)Math.Min(int.MaxValue, span + 1);
            _sliceThickness = (int)Math.Clamp((long)_sliceThickness + LabelSteps(drag, .2F), 1, limit);
            ImGui.InputInt("##thickness", ref _sliceThickness, 0, 0);
            _sliceThickness = Math.Clamp(_sliceThickness, 1, limit);
        }

        string center = UiText.Get("切面居中");
        float centerWidth = ImGui.CalcTextSize(center).X + style.FramePadding.X * 2;
        Next(centerWidth + 2 * axisWidth + 2 * gap, font);
        if (ImGui.Button("-1", new Vector2(axisWidth, 0)) && position > low) --position;
        Next(centerWidth, gap);
        if (ImGui.Button(center)) position = middle;
        Next(axisWidth, gap);
        if (ImGui.Button("+1", new Vector2(axisWidth, 0)) && position < high) ++position;

        if (_sliceCache.VisibleCount(world, CurrentCut) is { } count)
        {
            string summary = UiText.Get("可见体素") + $"  {count:N0}";
            float left = right - ImGui.CalcTextSize(summary).X;
            if (left > ImGui.GetItemRectMax().X + font)
            {
                ImGui.SameLine();
                ImGui.SetCursorScreenPos(new Vector2(left, ImGui.GetCursorScreenPos().Y));
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(summary);
            }
        }

        string title = UiText.Get(_sliceOblique ? "中心偏移" : "切面位置");
        float pixels = BeginInspectorField(title, UiText.Get(_sliceOblique ? "相对场景中心，沿切面法线移动。" : "世界坐标，横拖标签调整，按住 Shift 微调。"), true, font * 5);
        if (pixels != 0) position = SliceClamp((decimal)position + LabelSteps(pixels, .25F), low, high);
        float field = Math.Max(font * 5, ImGui.CalcTextSize(position.ToString()).X + style.FramePadding.X * 2);
        string bounds = $"{low} … {high}";
        float boundsWidth = ImGui.CalcTextSize(bounds).X;
        float available = ImGui.GetContentRegionAvail().X;
        bool showBounds = available >= field + boundsWidth + font * 10;
        float widthTrack = available - field - gap - (showBounds ? boundsWidth + font : 0);
        if (widthTrack >= font * 4 && span > 0)
        {
            float ratio = (float)(((decimal)position - low) / span);
            float radius = font * .42F;
            ImGui.SetNextItemWidth(widthTrack);
            ImGui.PushStyleVar(ImGuiStyleVar.GrabMinSize, radius * 2);
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0F);
            bool changed = ImGui.SliderFloat("##plane", ref ratio, 0, 1, "%.6f",
                ImGuiSliderFlags.NoInput | ImGuiSliderFlags.NoRoundToFormat);
            ImGui.PopStyleVar(2);
            if (changed) position = SliceClamp(low + decimal.Round(span * (decimal)ratio), low, high);
            SlicePosition = position;
            var range = SliceRange;
            var a = ImGui.GetItemRectMin();
            var b = ImGui.GetItemRectMax();
            float y = (a.Y + b.Y) * .5F;
            float x = a.X + radius + 2;
            float w = b.X - radius - 2 - x;
            Vector2 Point(long value) => new(x + w * (float)(((decimal)Math.Clamp(value, low, high) - low) / span), y);
            var draw = ImGui.GetWindowDrawList();
            var tint = SliceTint;
            draw.AddLine(Point(low), Point(high), ImGui.GetColorU32(ImGuiCol.TextDisabled, .55F), font * .14F);
            draw.AddLine(Point(range.Low), Point(range.High), tint, font * .24F);
            draw.AddCircleFilled(Point(position), radius, tint);
            ImGui.SameLine(0, gap);
        }
        ImGui.SetNextItemWidth(Math.Min(field, Math.Max(1, ImGui.GetContentRegionAvail().X)));
        ImGui.InputScalar("##position", ImGuiDataType.S64, (nint)(&position));
        SlicePosition = Math.Clamp(position, low, high);
        if (showBounds)
        {
            ImGui.SameLine(0, font);
            ImGui.TextDisabled(bounds);
        }
        if (!_sliceOblique && Pinned != null) Pin(SliceRange);
        bool Toggle(string name, bool active, bool first = false)
        {
            string label = UiText.Get(name);
            float width = ImGui.CalcTextSize(label).X + style.FramePadding.X*2 + font*.4F;
            if (!first) Next(width,gap);
            return Choice(label,active,width);
        }
        if (Toggle("三维手柄",_sliceHandle,true)) _sliceHandle = !_sliceHandle;
        if (Toggle("切面描边",_sliceEdges)) _sliceEdges = !_sliceEdges;
        if (Toggle("幽灵显示",_sliceGhost)) _sliceGhost = !_sliceGhost;
        if (!_sliceOblique && Toggle("固定当前轴",Pinned != null)) Pin(Pinned == null ? SliceRange : null);
        for (int i=0;i<3;i++)
        {
            var pin = i==0 ? _slicePins.X : i==1 ? _slicePins.Y : _slicePins.Z;
            if (pin == null) continue;
            string label = "XYZ"[i] + " ×";
            float width = ImGui.CalcTextSize(label).X + style.FramePadding.X*2;
            Next(width,gap);
            if (Choice(label,true,width))
            {
                if (i==0) _slicePins.X=null;
                else if (i==1) _slicePins.Y=null;
                else _slicePins.Z=null;
            }
        }
        if (Toggle("重置切面",false))
        {
            ResetSceneSlice();
            _sceneSliceEnabled = true;
            SlicePosition = Middle(min.X,max.X);
        }
        if (_sliceGhost)
        {
            int percent = (int)MathF.Round(_sliceOpacity * 100);
            if (InspectorSliderIntField(UiText.Get("幽灵不透明度"), UiText.Get("幽灵不透明度，0 至 100%。"), ref percent, 0, 100, "%d %"))
                _sliceOpacity = percent * .01F;
        }
        if (_sliceOblique)
        {
            InspectorSliderFloatField(UiText.Get("水平旋转"),null,ref _sliceYaw,-180,180,"%.1f°");
            InspectorSliderFloatField(UiText.Get("俯仰角度"),null,ref _slicePitch,-90,90,"%.1f°");
        }
        ImGui.PopID();
        if (previous != (CurrentCut,_sliceGhost,_sliceEdges)) DiscardPendingSceneSettle();
    }
}

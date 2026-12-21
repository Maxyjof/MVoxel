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
        get => _sceneSliceAxis switch { 0 => _slicePositions.X, 1 => _slicePositions.Y, _ => _slicePositions.Z };
        set
        {
            if (_sceneSliceAxis == 0) _slicePositions.X = value;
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

    private sealed class SliceCache
    {
        private VoxelWorld? _source, _result;
        private (int Version, int Axis, SliceInterval Range) _key;
        private int _occupied;
        public int? VisibleCount(VoxelWorld world, int axis, SliceInterval range) =>
            ReferenceEquals(world, _source) && _key == (world.ContentVersion, axis, range) ? _occupied : null;

        public void Clear() => _source = _result = null;

        public VoxelWorld Get(VoxelWorld source, int axis, SliceInterval range)
        {
            var key = (source.ContentVersion, axis, range);
            if (_result is not null && ReferenceEquals(_source, source) && _key == key) return _result;
            _result = VoxelWorldSlice.CreateRange(source, axis, range.Low, range.High);
            _occupied = _result.OccupiedVoxelCount;
            _source = source;
            _key = key;
            return _result;
        }
    }

    private VoxelWorld GetSceneInspectionWorld(VoxelWorld source) =>
        _sceneSliceEnabled ? _sliceCache.Get(source, _sceneSliceAxis, SliceRange) : source;

    private void ResetSceneSlice()
    {
        _sceneSliceEnabled = false;
        _slicePositions = default;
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

        var previous = (_sceneSliceAxis, SliceRange);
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
            if (Choice("XYZ"[i].ToString(), _sceneSliceAxis == i, axisWidth)) _sceneSliceAxis = i;
            var a = ImGui.GetItemRectMin();
            var b = ImGui.GetItemRectMax();
            ImGui.GetWindowDrawList().AddRectFilled(new Vector2(a.X, b.Y - Math.Max(2, font * .14F)), b,
                ToPackedColor(AxisColor(i)));
        }

        long low = SliceComponent(min), high = SliceComponent(max);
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

        if (_sliceCache.VisibleCount(world, _sceneSliceAxis, SliceRange) is { } count)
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

        string title = UiText.Get("切面位置");
        float pixels = BeginInspectorField(title, UiText.Get("世界坐标，横拖标签调整，按住 Shift 微调。"), true, font * 5);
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
            var tint = ToPackedColor(AxisColor(_sceneSliceAxis));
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
        ImGui.PopID();
        if (previous != (_sceneSliceAxis, SliceRange)) DiscardPendingSceneSettle();
    }
}

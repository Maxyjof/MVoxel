using ImGuiNET;
using System.Numerics;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 同一时刻只有一个活动的标签，保留整数调节未满一步的位移。
    private static float _labelRemainder;

    private static float InspectorColumn(float available) =>
        Math.Clamp(available * .40F, ImGui.GetFontSize() * 6.5F, ImGui.GetFontSize() * 12F);

    private static bool InspectorToggle(string label, ref bool value)
    {
        BeginInspectorField(label);
        return ImGui.Checkbox("##" + label, ref value);
    }

    private static bool InspectorCombo(string label, ref int index, string items, int height = -1)
    {
        BeginInspectorField(label);
        return ImGui.Combo("##" + label, ref index, items, height);
    }

    private static bool BeginInspectorCombo(string label, string preview)
    {
        BeginInspectorField(label);
        return ImGui.BeginCombo("##" + label, preview);
    }

    private static float BeginInspectorField(string label, string? tooltip = null, bool draggable = false, float inlineWidth = 0)
    {
        var start = ImGui.GetCursorPosX();
        var available = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var font = ImGui.GetFontSize();
        var column = InspectorColumn(available);
        var separator = label.IndexOf("##", StringComparison.Ordinal);
        var visible = separator < 0 ? label : label[..separator];
        var stacked = available - column < font * 8F || ImGui.CalcTextSize(visible).X + gap > column;
        if (inlineWidth > 0)
        {
            column = ImGui.CalcTextSize(visible).X + ImGui.GetStyle().ItemInnerSpacing.X;
            stacked = column + inlineWidth > available;
        }
        var labelWidth = MathF.Max(1, stacked ? available : column);
        ImGui.AlignTextToFramePadding();
        var dragPixels = 0F;
        if (draggable)
        {
            var origin = ImGui.GetCursorScreenPos();
            ImGui.PushID(label);
            ImGui.InvisibleButton("##FieldLabelDrag", new Vector2(labelWidth, ImGui.GetFrameHeight()));
            var active = ImGui.IsItemActive();
            var hovered = ImGui.IsItemHovered();
            if (hovered || active) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
            if (ImGui.IsItemActivated()) _labelRemainder = 0;
            else if (active && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                var io = ImGui.GetIO();
                dragPixels = io.MouseDelta.X * (io.KeyShift ? .1F : 1F);
            }
            var draw = ImGui.GetWindowDrawList();
            draw.AddText(new Vector2(origin.X,
                    origin.Y + (ImGui.GetFrameHeight() - ImGui.GetTextLineHeight()) * .5F),
                ImGui.GetColorU32(active || hovered ? ImGuiCol.SliderGrabActive : ImGuiCol.TextDisabled), visible);
            ImGui.PopID();
        }
        else
        {
            ImGui.TextDisabled(visible);
        }

        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
        if (!stacked)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(start + column);
        }
        ImGui.SetNextItemWidth(inlineWidth > 0 ? Math.Min(inlineWidth, Math.Max(1, ImGui.GetContentRegionAvail().X)) : -1F);
        return dragPixels;
    }

    // 紧凑行也由标签负责拖动，输入框仅编辑文本。
    private static bool InlineFloat(string label, ref float value, float speed, float minimum, float maximum,
        string format = "%.2f", float width = 0)
    {
        return InspectorDragFloatField(label, null, ref value, speed, minimum, maximum, format,
            width > 0 ? width : ImGui.CalcItemWidth());
    }

    private static bool InlineInt(string label, ref int value, float speed, int minimum, int maximum) =>
        InspectorDragIntField(label, null, ref value, speed, minimum, maximum, ImGui.CalcItemWidth());

    /// <summary>
    /// 检查器数字框仅编辑文本，拖动左侧标签与空白区域调值
    /// </summary>
    private static bool InspectorDragFloatField(string label, ref float value, float speed, float minimum,
        float maximum, string format = "%.2f", string? tooltip = null) =>
        InspectorDragFloatField(label, tooltip, ref value, speed, minimum, maximum, format);

    /// <summary>浮点字段：标签在前、提示在第二位，方便批量迁移调用</summary>
    private static bool InspectorDragFloatField(string label, string? tooltip, ref float value, float speed,
        float minimum, float maximum, string format = "%.2f", float inlineWidth = 0)
    {
        ImGui.BeginGroup();
        var dragPixels = BeginInspectorField(label, tooltip, draggable: true, inlineWidth: inlineWidth);
        var before = value;
        if (dragPixels != 0) value = Math.Clamp(value + dragPixels * speed, minimum, maximum);
        if (ImGui.InputFloat("##" + label, ref value, 0, 0, format))
            value = float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : before;
        ImGui.EndGroup();
        return value != before;
    }

    /// <summary>不带范围限制的浮点字段，只需要灵敏度的调用形式</summary>
    private static bool InspectorDragFloatField(string label, string? tooltip, ref float value, float speed) =>
        InspectorDragFloatField(label, tooltip, ref value, speed, -float.MaxValue, float.MaxValue);

    private static int LabelSteps(float pixels, float speed)
    {
        if (pixels == 0) return 0;
        _labelRemainder += pixels * speed;
        int steps = (int)_labelRemainder;
        _labelRemainder -= steps;
        return steps;
    }

    // 滑条只调整范围，右端保留独立的文本编辑区。过窄时保留输入和标签拖动。
    private static void DrawInspectorTrack(string label, ref float value, float minimum, float maximum, bool integer = false, bool logarithmic = false)
    {
        var style = ImGui.GetStyle();
        var font = ImGui.GetFontSize();
        var number = MathF.Max(font * 4.8F, ImGui.CalcTextSize("100000.0").X + 2 * style.FramePadding.X);
        var width = ImGui.GetContentRegionAvail().X - number - style.ItemSpacing.X;
        if (width < ImGui.GetFrameHeight() * 2 || maximum <= minimum) return;

        // 使用原生滑条的指针捕获、键盘导航与整行命中区，独立绘制细轨和圆柄。
        float radius = font * .42F;
        ImGui.SetNextItemWidth(width);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabMinSize, radius * 2);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 0F);
        ImGui.SliderFloat("##track" + label, ref value, minimum, maximum, integer ? "%.0f" : "%.6f",
            ImGuiSliderFlags.NoInput | (logarithmic ? ImGuiSliderFlags.Logarithmic : ImGuiSliderFlags.None) | (integer ? ImGuiSliderFlags.None : ImGuiSliderFlags.NoRoundToFormat));
        ImGui.PopStyleVar(2);
        if (ImGui.IsItemVisible())
        {
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            var y = MathF.Floor((min.Y + max.Y) * .5F) + .5F;
            // SliderBehavior 在滑道两端各保留 2 个逻辑像素。
            var start = new Vector2(min.X + radius + 2F, y);
            var end = new Vector2(max.X - radius - 2F, y);
            var ratio = logarithmic ? MathF.Log(value / minimum) / MathF.Log(maximum / minimum)
                : (value - minimum) / (maximum - minimum);
            var knob = Vector2.Lerp(start, end, Math.Clamp(ratio, 0F, 1F));
            bool highlight = ImGui.IsItemHovered() || ImGui.IsItemActive() || ImGui.IsItemFocused();
            var draw = ImGui.GetWindowDrawList();
            draw.AddLine(start, end, ImGui.GetColorU32(ImGuiCol.TextDisabled, .72F), MathF.Max(1F, font * .13F));
            draw.AddCircleFilled(knob, radius, ImGui.GetColorU32(highlight ? ImGuiCol.SliderGrabActive : ImGuiCol.TextDisabled));
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
    }

    private static bool InspectorSliderFloatField(string label, string? tooltip, ref float value, float minimum,
        float maximum, string format = "%.2f")
    {
        ImGui.BeginGroup();
        var before = value;
        float pixels = BeginInspectorField(label, tooltip, draggable: true);
        if (pixels != 0) value = Math.Clamp(value + pixels * (maximum-minimum) / 240F, minimum, maximum);
        DrawInspectorTrack(label, ref value, minimum, maximum);
        if (ImGui.InputFloat("##" + label, ref value, 0, 0, format))
            value = float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : before;
        ImGui.EndGroup();
        return value != before;
    }

    private static bool InspectorSliderIntField(string label, string? tooltip, ref int value, int minimum, int maximum,
        string format = "%d", bool logarithmic = false)
    {
        ImGui.BeginGroup();
        var before = value;
        var unit = format.Replace("%d", "").TrimEnd();
        var separator = label.IndexOf("##", StringComparison.Ordinal);
        var title = separator < 0 ? label + unit : label.Insert(separator, unit);
        float pixels = BeginInspectorField(title, tooltip, draggable: true);
        if (pixels != 0) value = (int)Math.Clamp((long)value + LabelSteps(pixels, MathF.Max(.1F, (maximum-(float)minimum)/240F)), minimum, maximum);
        float slider = value;
        DrawInspectorTrack(label, ref slider, minimum, maximum, integer: true, logarithmic: logarithmic);
        if (slider != (float)value) value = (int)Math.Clamp((long)MathF.Round(slider), minimum, maximum);
        if (ImGui.InputInt("##" + label, ref value, 0, 0)) value = Math.Clamp(value, minimum, maximum);
        ImGui.EndGroup();
        return value != before;
    }

    /// <summary>
    /// 三分量浮点字段：标签可拖动，按同一增量同时调整三个分量
    /// </summary>
    private static bool InspectorDragVector3Field(string label, string? tooltip, ref System.Numerics.Vector3 value,
        float speed) => InspectorDragVector3Field(label, tooltip, ref value, speed, -float.MaxValue, float.MaxValue);

    private static bool InspectorDragVector3Field(string label, string? tooltip, ref System.Numerics.Vector3 value,
        float speed, float minimum, float maximum)
    {
        ImGui.BeginGroup();
        var dragPixels = BeginInspectorField(label, tooltip, draggable: true);
        var changed = DrawCurveFloat3(label, ref value, speed, minimum, maximum);
        if (changed) value = System.Numerics.Vector3.Clamp(value, new(minimum), new(maximum));
        if (MathF.Abs(dragPixels) > 0F)
        {
            var delta = dragPixels * speed;
            value = new System.Numerics.Vector3(
                Math.Clamp(value.X + delta, minimum, maximum),
                Math.Clamp(value.Y + delta, minimum, maximum),
                Math.Clamp(value.Z + delta, minimum, maximum));
            changed = true;
        }

        ImGui.EndGroup();
        return changed;
    }

    /// <summary>整数字段：带灵敏度参数的调用形式，灵敏度沿用 DragInt 的语义</summary>
    private static bool InspectorDragIntField(string label, string? tooltip, ref int value, float speed, int minimum,
        int maximum, float inlineWidth = 0)
    {
        ImGui.BeginGroup();
        var dragPixels = BeginInspectorField(label, tooltip, draggable: true, inlineWidth: inlineWidth);
        var before = value;
        if (dragPixels != 0) value = (int)Math.Clamp((long)value + LabelSteps(dragPixels, speed), minimum, maximum);
        if (ImGui.InputInt("##" + label, ref value, 0, 0)) value = Math.Clamp(value, minimum, maximum);
        ImGui.EndGroup();
        return value != before;
    }

    private static bool InspectorDragIntField(string label, string? tooltip, ref int value, int minimum, int maximum) =>
        InspectorDragIntField(label, tooltip, ref value, 1F, minimum, maximum);
}

using System.Globalization;
using System.Numerics;
using ImGuiNET;
using MVoxel.Core;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static float HexFieldWidth => ImGui.CalcTextSize("#FFFFFF").X +
        ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFontSize() * .7F;

    private static bool DrawColorField(string label, ref Vector3 rgb)
    {
        var rgba = new Vector4(rgb, 1);
        if (!DrawColorField(label, ref rgba, alpha: false)) return false;
        rgb = new Vector3(rgba.X, rgba.Y, rgba.Z);
        return true;
    }

    // 外层只编辑 RGB，保持透明度原值。展开时仍使用原生的 RGB、HSV、Hex 和透明度编辑。
    private static bool DrawColorField(string label, ref Vector4 color, bool alpha = true)
    {
        var style = ImGui.GetStyle();
        var gap = style.ItemInnerSpacing.X;
        var swatch = ImGui.GetFrameHeight();
        var hexWidth = HexFieldWidth;
        var available = ImGui.GetContentRegionAvail().X;
        var width = Math.Min(available, ImGui.CalcItemWidth());
        var visible = label.Split("##", 2)[0];
        ImGui.PushID(label);
        ImGui.BeginGroup();
        if (visible.Length != 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextWrapped(visible);
            if (available >= ImGui.CalcTextSize(visible).X + style.ItemSpacing.X + hexWidth + gap + swatch)
                ImGui.SameLine();
            available = ImGui.GetContentRegionAvail().X;
            width = Math.Min(width, available);
        }
        width = Math.Min(available, Math.Max(width, hexWidth + gap + swatch));
        bool inline = width >= hexWidth + gap + swatch;
        var hex = $"#{ToByte(color.X):X2}{ToByte(color.Y):X2}{ToByte(color.Z):X2}";
        ImGui.SetNextItemWidth(Math.Max(1F, inline ? width - gap - swatch : width));
        bool changed = false;
        if (ImGui.InputText("##hex", ref hex, 8, ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.CharsUppercase))
        {
            var digits = hex.AsSpan();
            if (digits.StartsWith("#")) digits = digits[1..];
            if (digits.Length == 6 && int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
            {
                color = new Vector4((rgb >> 16) / 255F, ((rgb >> 8) & 255) / 255F, (rgb & 255) / 255F, color.W);
                changed = true;
            }
        }
        if (inline) ImGui.SameLine(0, gap);
        var flags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.Uint8 |
            (alpha ? ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf : ImGuiColorEditFlags.NoAlpha);
        changed |= ImGui.ColorEdit4("##picker", ref color, flags);
        ImGui.EndGroup();
        ImGui.PopID();
        return changed;
    }

    private bool DrawBrushColorField(string id, ref Vector4 color)
    {
        var button = UiText.Get("取笔刷色");
        var available = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var remaining = available - gap - MaterialButtonWidth(button) - 1;
        bool inline = remaining >= HexFieldWidth + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.GetFrameHeight();
        ImGui.SetNextItemWidth(inline ? remaining : -1);
        bool changed = DrawColorField(id, ref color);
        if (inline) ImGui.SameLine();
        if (!ImGui.Button(button)) return changed;
        var brush = _sampledBrushColor ?? _palette[Math.Clamp(_paletteIndex, 0, _palette.Length - 1)];
        color = BrushVector(brush);
        return true;
    }
}

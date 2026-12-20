using ImGuiNET;
using System.Numerics;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static void DrawToolSymbol(EditorTool tool, Vector2 center, float size, uint ink)
    {
        var d = ImGui.GetWindowDrawList();
        var s = size / 18;
        Vector2 P(float x, float y) => center + new Vector2(x, y) * s;
        var t = Math.Max(1, 1.5f * s);
        void Line(float a,float b,float c,float e) => d.AddLine(P(a,b),P(c,e),ink,t);
        void Dot(float x,float y) => d.AddCircleFilled(P(x,y),2*s,ink);
        switch (tool)
        {
            case EditorTool.Draw:
                d.AddQuad(P(-7,7),P(-6,3),P(4,-7),P(7,-4),ink,t);
                Line(2,-5,5,-2); Line(-6,3,-3,6); break;
            case EditorTool.Erase:
                d.AddQuad(P(-7,2),P(2,-7),P(7,-2),P(-2,7),ink,t);
                Line(-3,-2,2,3); Line(-2,7,8,7); break;
            case EditorTool.Recolor:
                d.AddCircle(center,7*s,ink,20,t);
                d.AddTriangleFilled(P(-6,0),P(0,-6),P(0,6),ink); Line(0,-7,0,7); break;
            case EditorTool.Eyedropper:
                Line(-1,-6,6,1); Line(3,-3,6,-6); Dot(6,-6);
                d.AddQuad(P(0,-4),P(4,0),P(-3,6),P(-6,3),ink,t); Line(-5,5,-7,7); break;
            case EditorTool.Line:
                Line(-6,6,6,-6); Dot(-6,6); Dot(6,-6); break;
            case EditorTool.Box:
                d.AddRect(P(-6,-5),P(6,5),ink,0,ImDrawFlags.None,t);
                Dot(-6,-5); Dot(6,5); break;
            case EditorTool.Fill:
                d.AddQuad(P(-7,0),P(-1,-6),P(5,0),P(-1,6),ink,t);
                Line(-4,-7,0,-2); Line(-6,1,4,1); Dot(6,5); break;
            case EditorTool.Geometry:
                d.AddQuad(P(0,-8),P(7,-4),P(0,0),P(-7,-4),ink,t);
                Line(-7,-4,-7,4); Line(7,-4,7,4); Line(0,0,0,8);
                Line(-7,4,0,8); Line(7,4,0,8); break;
            case EditorTool.Curve:
                d.AddBezierCubic(P(-7,5),P(2,5),P(-2,-5),P(7,-5),ink,t);
                Dot(-7,5); Dot(7,-5); break;
            case EditorTool.Extrude:
                d.AddQuad(P(-7,4),P(0,1),P(7,4),P(0,7),ink,t);
                Line(0,3,0,-7); Line(-4,-3,0,-7); Line(4,-3,0,-7); break;
        }
    }

    private void DrawToolButton(string id, string label, EditorTool tool, string key, float width)
    {
        var active = _activeTool == tool;
        float size = ImGui.GetFontSize(), pad = size * .5f;
        var text = active ? (EditorPalette.Accent.GetBrightness() < .59F ? 0xffffffffu : 0xff101010u)
            : ToPackedColor(EditorPalette.Text);
        var button = active ? EditorPalette.Accent : EditorPalette.Input;
        ImGui.PushStyleColor(ImGuiCol.Button, ToColor(button));
        if (active) ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ToColor(button));
        if (ImGui.Button("##" + id, new Vector2(width, ImGui.GetFrameHeight() + size * .24f)))
            SelectDrawingTool(tool);
        ImGui.PopStyleColor(active ? 2 : 1);
        var d = ImGui.GetWindowDrawList();
        var a = ImGui.GetItemRectMin();
        var b = ImGui.GetItemRectMax();
        float center = (a.Y + b.Y) / 2;
        var pos = new Vector2(a.X + pad, center - size / 2);
        var keyWidth = ImGui.CalcTextSize(key).X;
        var nameWidth = ImGui.CalcTextSize(label).X;
        d.PushClipRect(a,b,true);
        if (width >= nameWidth + size + 3 * pad)
        {
            DrawToolSymbol(tool, new Vector2(pos.X + size / 2, center), size, active ? text : ToPackedColor(EditorPalette.Accent));
            pos.X += size + pad;
        }
        d.AddText(pos,text,label);
        if (key.Length > 0 && pos.X + nameWidth + keyWidth + 3 * pad <= b.X)
        {
            var k = new Vector2(b.X - keyWidth - pad * 1.6f,pos.Y);
            d.AddRectFilled(k - new Vector2(.6f*pad,.15f*pad), k + new Vector2(keyWidth+.6f*pad,size+.15f*pad),
                active ? 0x33000000 : ToPackedColor(EditorPalette.PanelHeader), pad * .4f);
            d.AddText(k,active ? text : ToPackedColor(EditorPalette.MutedText),key);
        }
        else if (ImGui.IsItemHovered() && (key.Length > 0 || pos.X + nameWidth > b.X))
            ImGui.SetTooltip(ShortcutLabel(label,id));
        d.PopClipRect();
    }
}

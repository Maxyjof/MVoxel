using MVoxel.Scene;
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
            case EditorTool.BoxErase:
                d.AddRect(P(-6,-5),P(6,5),ink,0,ImDrawFlags.None,t);
                Line(-3,0,3,0); break;
            case EditorTool.Box:
                d.AddRect(P(-6,-5),P(6,5),ink,0,ImDrawFlags.None,t);
                Dot(-6,-5); Dot(6,5); break;
            case EditorTool.Fill:
                d.AddQuad(P(-7,0),P(-1,-6),P(5,0),P(-1,6),ink,t);
                Line(-4,-7,0,-2); Line(-6,1,4,1); Dot(6,5); break;
            case EditorTool.Geometry:
                // Match AddLine's half-pixel offset and join only the outer edges.
                var offset = new Vector2(0.5F);
                d.PathLineTo(P(0,-8) + offset);
                d.PathLineTo(P(7,-4) + offset);
                d.PathLineTo(P(7,4) + offset);
                d.PathLineTo(P(0,8) + offset);
                d.PathLineTo(P(-7,4) + offset);
                d.PathLineTo(P(-7,-4) + offset);
                d.PathStroke(ink, ImDrawFlags.Closed, t);
                Line(-7,-4,0,0); Line(7,-4,0,0); Line(0,0,0,8);
                break;
            case EditorTool.Curve:
                d.AddBezierCubic(P(-7,5),P(2,5),P(-2,-5),P(7,-5),ink,t);
                Dot(-7,5); Dot(7,-5); break;
            case EditorTool.Extrude:
                d.AddQuad(P(-7,4),P(0,1),P(7,4),P(0,7),ink,t);
                Line(0,3,0,-7); Line(-4,-3,0,-7); Line(4,-3,0,-7); break;
        }
    }

    private enum Glyph { Layers, Slice, Camera, Info, Export, Light, Empty, Tree, Model, Curve, Shape }

    private static void DrawGlyph(Glyph kind, Vector2 center, float size, uint color)
    {
        var d = ImGui.GetWindowDrawList();
        float s = size / 18, t = Math.Max(1, s * 1.55F);
        Vector2 P(float x, float y) => center + new Vector2(x, y) * s;
        void L(float a,float b,float c,float e) => d.AddLine(P(a,b),P(c,e),color,t);
        switch (kind)
        {
            case Glyph.Camera:
                d.AddRect(P(-8,-5),P(3,5),color,s,ImDrawFlags.None,t);
                d.AddQuad(P(3,-2),P(8,-5),P(8,5),P(3,2),color,t); break;
            case Glyph.Layers:
                d.AddQuad(P(-8,-3),P(0,-7),P(8,-3),P(0,1),color,t);
                L(-8,1,0,5); L(0,5,8,1); L(-8,4,0,8); L(0,8,8,4); break;
            case Glyph.Slice:
                d.AddRect(P(-6,-7),P(6,7),color,s,ImDrawFlags.None,t);
                L(-9,0,9,0); d.AddRectFilled(P(-4,2),P(4,5),color); break;
            case Glyph.Export:
                L(-7,2,-7,7); L(-7,7,7,7); L(7,7,7,2);
                L(0,3,0,-7); L(-4,-3,0,-7); L(0,-7,4,-3); break;
            case Glyph.Info:
                d.AddCircle(center,s*7,color,20,t); L(0,0,0,4); d.AddCircleFilled(P(0,-3),s*1.1F,color); break;
            case Glyph.Light:
                d.AddCircle(center,s*4,color,16,t);
                for (int i=0;i<8;i++)
                {
                    var ray = new Vector2(MathF.Cos(i*MathF.PI/4),MathF.Sin(i*MathF.PI/4))*s;
                    d.AddLine(center+ray*6,center+ray*8,color,t);
                }
                break;
            case Glyph.Tree:
                d.AddTriangle(P(0,-8),P(-6,4),P(6,4),color,t); L(0,4,0,8); break;
            case Glyph.Shape: d.AddCircle(center,7*s,color,20,t); d.AddEllipse(center,new Vector2(3*s,7*s),color,0,16,t); break;
            case Glyph.Empty: d.AddRect(P(-5,-5),P(5,5),color,s,ImDrawFlags.None,t); break;
            default: DrawToolSymbol(kind == Glyph.Curve ? EditorTool.Curve : EditorTool.Geometry, center,size,color); break;
        }
    }

    private static Glyph HierarchyGlyph(MVoxel.Scene.SceneObject item)
    {
        foreach (var c in item.Components)
        {
            if (SceneComponentTypes.IsCamera(c)) return Glyph.Camera;
            if (SceneComponentTypes.IsLight(c)) return Glyph.Light;
            if (SceneComponentTypes.IsCurveRenderer(c)) return Glyph.Curve;
            if (SceneComponentTypes.IsTreeGenerator(c)) return Glyph.Tree;
            if (SceneComponentTypes.IsGeometryRenderer(c)) return Glyph.Shape;
            if (SceneComponentTypes.IsTileLayer(c)) return Glyph.Layers;
            if (SceneComponentTypes.IsVoxelModel(c)) return Glyph.Model;
        }
        return Glyph.Empty;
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
        else if (ImGui.IsItemHovered() && pos.X + nameWidth > b.X)
            ImGui.SetTooltip(ShortcutLabel(label,id));
        d.PopClipRect();
    }
}

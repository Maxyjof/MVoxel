using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static readonly GeometryShape[] Shapes = Enum.GetValues<GeometryShape>();

    private static string ShapeLabel(GeometryShape shape) => shape switch
    {
        GeometryShape.Box => UiText.Get("长方体"),
        GeometryShape.Sphere => UiText.Get("球体"),
        GeometryShape.Ellipsoid => UiText.Get("椭球体"),
        GeometryShape.Cylinder => UiText.Get("圆柱体"),
        GeometryShape.Cone => UiText.Get("圆锥体"),
        GeometryShape.Frustum => UiText.Get("圆台"),
        GeometryShape.Pyramid => UiText.Get("四棱锥"),
        GeometryShape.Prism => UiText.Get("正棱柱"),
        GeometryShape.Capsule => UiText.Get("胶囊体"),
        GeometryShape.Torus => UiText.Get("圆环体"),
        _ => UiText.Get("圆管")
    };

    private void DrawGeometryMenu(SceneObject? parent)
    {
        if (!ImGui.BeginMenu(UiText.Get("创建几何体"), _sceneDocument is not null)) return;
        foreach (var shape in Shapes)
        {
            var label = ShapeLabel(shape);
            if (!ImGui.MenuItem(label)) continue;
            var item = CreateHierarchyObject(label, parent, false);
            item.Transform = TransformComponent.FromGrid(GridTransform.Identity);
            UpdateTransformMarker(item);
            var component = SceneComponentTypes.CreateGeometryRenderer(new GeometryParameters
                { Shape = shape, Height = shape == GeometryShape.Capsule ? 24 : 16 });
            item.Components.Add(component);
            RebuildGeneratedVoxels(item, component, label);
        }
        ImGui.EndMenu();
    }

    private static GeometryParameters DrawGeometryFields(GeometryParameters p)
    {
        BeginInspectorField(UiText.Get("形状"), null);
        if (ImGui.BeginCombo("##GeometryShape", ShapeLabel(p.Shape)))
        {
            foreach (var shape in Shapes)
                if (ImGui.Selectable(ShapeLabel(shape), p.Shape == shape))
                    p = (p with { Shape = shape }).Normalize();
            ImGui.EndCombo();
        }
        if (p.Shape != GeometryShape.Sphere)
        {
            BeginInspectorField(UiText.Get("轴向"), UiText.Get("从底面中心沿选定的正轴延伸。"));
            const string axes = "XYZ";
            if (ImGui.BeginCombo("##GeometryAxis", axes[p.Axis].ToString()))
            {
                for (int i = 0; i < 3; i++)
                    if (ImGui.Selectable(axes[i].ToString(), p.Axis == i)) p = p with { Axis = i };
                ImGui.EndCombo();
            }
        }
        int Field(string name, int value, int min = 1, int max = GeometryParameters.MaxSize)
        {
            InspectorDragIntField(name, null, ref value, .25F, min, max);
            return Math.Clamp(value, min, max);
        }
        if (p.Shape is GeometryShape.Box or GeometryShape.Pyramid or GeometryShape.Ellipsoid)
            p = p with { Width = Field(UiText.Get("宽度"), p.Width), Depth = Field(UiText.Get("深度"), p.Depth) };
        else
            p = p with { Radius = Field(p.Shape == GeometryShape.Torus ? UiText.Get("主半径") : UiText.Get("半径"),
                p.Radius, p.Shape is GeometryShape.Pipe or GeometryShape.Torus ? 2 : 1, p.Shape == GeometryShape.Torus ? 63 : 64) };
        if (p.Shape == GeometryShape.Torus)
            p = p with { TubeRadius = Field(UiText.Get("管半径"), p.TubeRadius, 1, Math.Min(64 - p.Radius, p.Radius - 1)) };
        if (p.Shape == GeometryShape.Prism)
            p = p with { Sides = Field(UiText.Get("边数"), p.Sides, 3, 32) };
        if (p.Shape == GeometryShape.Frustum)
            p = p with { TopRadius = Field(UiText.Get("顶面半径"), p.TopRadius, 0, 64) };
        if (p.Shape is not (GeometryShape.Sphere or GeometryShape.Torus))
            p = p with { Height = Field(UiText.Get("高度"), p.Height, p.Shape == GeometryShape.Capsule ? p.Radius*2 : 1) };
        bool hollow = p.Hollow;
        if (p.Shape != GeometryShape.Pipe && InspectorToggle(UiText.Get("空心"), ref hollow))
            p = p with { Hollow = hollow };
        if (p.Shape == GeometryShape.Pipe || p.Hollow)
            p = p with { Thickness = Field(UiText.Get("壁厚"), p.Thickness, 1, p.Shape == GeometryShape.Pipe ? p.Radius-1 : 64) };
        return p.Normalize();
    }

    private void DrawGeometryComponent(SceneObject item, ComponentRecord component)
    {
        ImGui.SeparatorText(UiText.Get("几何参数"));
        var original = SceneComponentTypes.ReadGeometryRenderer(component);
        var p = DrawGeometryFields(original);
        ImGui.SeparatorText(UiText.Get("外观"));
        var c = new Vector4(p.Color.R, p.Color.G, p.Color.B, p.Color.A) / 255f;
        BeginInspectorField(UiText.Get("体素颜色"), null);
        if (DrawBrushColorField("##GeometryColor", ref c))
            p = p with { Color = new Rgba32(ToByte(c.X), ToByte(c.Y), ToByte(c.Z), ToByte(c.W)) };
        bool emissive = p.Emissive;
        if (InspectorToggle(UiText.Get("自发光"), ref emissive)) p = p with { Emissive = emissive };
        int slot = p.MaterialSlot;
        if (InspectorDragIntField(UiText.Get("材质槽"), null, ref slot, 0, ushort.MaxValue))
            p = p with { MaterialSlot = (ushort)Math.Clamp(slot, 0, ushort.MaxValue) };
        if (p != original)
        {
            SceneComponentTypes.WriteGeometryRenderer(component, p);
            RebuildGeneratedVoxels(item, component, string.Empty);
        }
        DrawGenerationMode(item, component);
        DrawGeneratorBake(item, component);
    }

    private static string ShapeBudgetMessage() =>
        UiText.Format($"超过 {ProceduralVoxelBudget:N0} 格，已保留原结果。请缩小尺寸或改为空心。");

    private void DrawGeneratorBake(SceneObject item, ComponentRecord component, bool showCount = true)
    {
        int count = _objectVoxels.TryGetWorld(item.Id, out var world) ? world.OccupiedVoxelCount : 0;
        if (showCount) ImGui.TextDisabled(UiText.Format($"体素数 {count:N0}"));
        var pending = GeneratedVoxelData.Pending(component);
        var disabled = pending || !component.Enabled || count == 0;
        ImGui.BeginDisabled(disabled);
        if (ImGui.Button(UiText.Get("烘焙为可编辑模型"), new Vector2(-1, 0))) _pendingGeneratorBake = component;
        ImGui.EndDisabled();
        if (disabled && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(pending ? UiText.Get("请先重新生成体素，再烘焙。") : UiText.Get("启用组件并生成体素后才能烘焙。"));
    }
}

using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 此分区是当前选择的工具集。约束、权重和烘焙仍归各自的场景对象或资产所有。
    private bool _rigSkinPageActive;

    private void DrawRigInspector(SceneObject selected, bool selectionChanged)
    {
        const string key = "##RigInspector";
        var root = InspectorRigRoot(selected);
        if (selectionChanged)
        {
            _rigSkinPageActive = false;
            _ikRebind = false;
            if (root != null || selected.IkBinding != null) _expandedInspectorComponents.Add(key);
        }
        ImGui.PushID(key);
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var height = ImGui.GetFrameHeight() + UiScale.Px(8);
        var title = UiText.Get("骨骼与变形");
        var show = UiText.Get("显示骨骼");
        var toggle = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X +
                     ImGui.CalcTextSize(show).X + UiScale.Px(10);
        var inline = width > toggle + ImGui.CalcTextSize(title).X + UiScale.Px(36);
        var expanded = DrawInspectorHeader("##RigHeader", title, key, origin, width,
            inline ? width - toggle : width, height, out var end, out var draw);
        if (inline)
        {
            ImGui.SetCursorScreenPos(new Vector2(end.X - toggle, origin.Y + (height - ImGui.GetFrameHeight()) / 2));
            ImGui.Checkbox(show, ref _showRig);
        }
        ImGui.SetCursorScreenPos(new Vector2(origin.X, end.Y));
        bool skin = false;
        if (expanded)
        {
            var pad = UiScale.Px(8);
            ImGui.Dummy(new Vector2(0, pad * .5f));
            ImGui.Indent(pad);
            if (!inline) ImGui.Checkbox(show, ref _showRig);
            var chain = FindIkChain(selected);
            // 末端默认摆姿，其余模型先给出绑定入口。两种上下文的选项卡独立记忆。
            if (ImGui.BeginTabBar(chain == null ? "##RigSetup" : "##RigChain"))
            {
                if (chain != null && ImGui.BeginTabItem(UiText.Get("摆姿")))
                {
                    DrawTwoBoneIk(chain);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(UiText.Get("绑定")))
                {
                    if (root == null) ImGui.TextWrapped(UiText.Get("选择骨盆模型作为人体骨架的根。"));
                    else ImGui.TextWrapped(UiText.Get("骨架根") + " · " + root.Name);
                    DrawHumanRig(root ?? selected);
                    if (chain == null) ImGui.TextWrapped(UiText.Get("选择手脚或其他两节链的末端进行 IK 摆姿。"));
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(UiText.Get("蒙皮")))
                {
                    skin = true;
                    if (chain != null)
                    {
                        DrawChainSummary(chain);
                        try { DrawSkin(chain); }
                        catch (Exception ex) when (AnimationEditError(ex)) { ImGui.TextWrapped(ex.Message); }
                    }
                    DrawFullSkin(selected);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem(UiText.Get("物理")))
                {
                    DrawBoneDynamics(selected);
                    DrawFlagCloth(selected);
                    ImGui.EndTabItem();
                }
                ImGui.EndTabBar();
            }
            ImGui.Unindent(pad);
            ImGui.Dummy(new Vector2(0, pad * .5f));
        }
        if (_rigSkinPageActive && !skin)
        {
            if (_skinPaintEnd == selected.Id) { _skinPaintEnd = null; _skinStroke = null; }
            if (_fullPaint?.Source == selected) { _fullPaint = null; _fullStroke = null; }
        }
        _rigSkinPageActive = skin;
        draw.AddRect(origin, new Vector2(end.X, ImGui.GetCursorScreenPos().Y), ToPackedColor(EditorPalette.Border), 2F);
        ImGui.Dummy(new Vector2(0, Math.Max(UiScale.Px(4), ImGui.GetStyle().ItemSpacing.Y)));
        ImGui.PopID();
    }

    private SceneObject? InspectorRigRoot(SceneObject selected)
    {
        var part = selected;
        for (var i = 0; i < MaxVisibilityChainDepth; i++)
        {
            if (part.IsRigRoot) return part;
            if (part.ParentId is not { } parent || VisibilityIndex()?.GetValueOrDefault(parent) is not { } next) break;
            part = next;
        }
        return null;
    }

    private static void DrawChainSummary(IkChain chain) =>
        ImGui.TextWrapped(UiText.Get("两节 IK") + $"  ·  {chain.Upper.Name} → {chain.Lower.Name} → {chain.End.Name}");

    private static void SameLineIfFits(string next)
    {
        var used = ImGui.GetItemRectMax().X - ImGui.GetCursorScreenPos().X;
        if (used + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(next).X +
            2 * ImGui.GetStyle().FramePadding.X <= ImGui.GetContentRegionAvail().X)
            ImGui.SameLine();
    }
}

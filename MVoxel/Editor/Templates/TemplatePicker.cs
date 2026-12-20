using System.Numerics;
using ImGuiNET;
using MVoxel.Core;

namespace MVoxel.Editor.Templates;

/// <summary>欢迎页和编辑器共用的选择器。查询只过滤列表，不替用户更改创建目标。</summary>
internal sealed class TemplatePicker
{
    // 界面语言仅在重启后切换，索引随进程构建一次。
    private static readonly Dictionary<ProjectTemplateId, string> Index = ProjectTemplateCatalog.All
        .ToDictionary(item => item.Id, item => string.Join("\n",
            item.Id.ToString(), UiText.Get(ProjectTemplateCatalog.CategoryFor(item.Id)),
            UiText.Get(item.Name), UiText.Get(item.Focus), UiText.Get(item.Description),
            UiText.Get(item.LearningGoal), TemplateLearningPreview.FollowUp(item.Id),
            string.Join("\n", TemplateLearningPreview.Steps(item.Id))));

    private string _query = string.Empty;
    private bool _reveal;

    internal void Reset()
    {
        _query = string.Empty;
        _reveal = true;
    }

    internal static float Width => Math.Min(ImGui.GetFontSize() * 54, Math.Max(1, ImGui.GetIO().DisplaySize.X - UiScale.Px(32)));

    internal ProjectTemplateId Draw(ProjectTemplateId selected)
    {
        var font = ImGui.GetFontSize();
        var available = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing;
        var sideBySide = available >= font * 34;
        var height = Math.Min(font * 21, ImGui.GetIO().DisplaySize.Y * .46F);
        var listWidth = sideBySide ? available * .39F : available;
        var clear = UiText.Get("清空搜索");
        var clearWidth = ImGui.CalcTextSize(clear).X + 2 * ImGui.GetStyle().FramePadding.X;
        ImGui.SetNextItemWidth(Math.Max(font * 4, available - clearWidth - gap.X));
        var changed = ImGui.InputTextWithHint("##TemplateSearch", UiText.Get("搜索模板、功能或练习…"), ref _query, 128);
        ImGui.SameLine();
        ImGui.BeginDisabled(_query.Length == 0);
        if (ImGui.Button(clear)) Reset();
        ImGui.EndDisabled();

        var before = selected;
        var query = _query.Trim();
        ImGui.BeginChild("##Templates", new Vector2(listWidth, sideBySide ? height : height * .4F), ImGuiChildFlags.Borders);
        if (changed) ImGui.SetScrollY(0);
        string? group = null;
        foreach (var template in ProjectTemplateCatalog.All)
        {
            var category = ProjectTemplateCatalog.CategoryFor(template.Id);
            if (query.Length > 0 && !Index[template.Id].Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (group != category)
            {
                group = category;
                ImGui.SeparatorText(UiText.Get(category));
            }
            var name = UiText.Get(template.Name);
            var clipped = ImGui.CalcTextSize(name).X > ImGui.GetContentRegionAvail().X;
            if (ImGui.Selectable(name, selected == template.Id, ImGuiSelectableFlags.None,
                    new Vector2(0, ImGui.GetFrameHeight())))
                selected = template.Id;
            if (clipped && ImGui.IsItemHovered()) ImGui.SetTooltip(name);
            if (_reveal && selected == template.Id) ImGui.SetScrollHereY(.4F);
        }
        _reveal = false;
        if (group is null) ImGui.TextWrapped(UiText.Get("没有匹配的模板，请清空搜索或换一个关键词。"));
        ImGui.EndChild();
        if (sideBySide) ImGui.SameLine();
        ImGui.BeginChild("##TemplateDetail", new Vector2(0, sideBySide ? height : height * .6F), ImGuiChildFlags.Borders);
        if (before != selected) ImGui.SetScrollY(0);
        var item = ProjectTemplateCatalog.Get(selected);
        ImGui.TextWrapped($"{UiText.Get("项目模板")}  ·  {UiText.Get(item.Name)}  ·  {UiText.Get(item.Scale)}");
        ImGui.TextWrapped(UiText.Get(item.Focus));
        TemplateLearningPreview.Draw(selected);
        ImGui.Separator();
        ImGui.TextWrapped(UiText.Get(item.Description));
        ImGui.EndChild();
        if (query.Length > 0 && !Index[selected].Contains(query, StringComparison.OrdinalIgnoreCase))
            ImGui.TextWrapped($"{UiText.Get("当前仍将创建")} {UiText.Get(item.Name)}");
        return selected;
    }
}

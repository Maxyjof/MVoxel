using ImGuiNET;
using MVoxel.Rendering;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 编辑器默认值与项目页可以同时可见。等目标标签实际开始绘制才消耗定位请求。
    private RenderSettings? _revealDenoiseSettings;

    private void OpenDenoiseSettings(bool export = false)
    {
        if (_project is null)
        {
            OpenSettings(0, 3, export ? "editor.visual.export" : "editor.visual.render");
            _revealDenoiseSettings = export ? _editorSettings.ExportRenderSettings : _editorSettings.RenderViewSettings;
        }
        else
        {
            OpenSettings(1, 1, export ? "project.visual.export" : "project.visual.render");
            _revealDenoiseSettings = export ? _projectSettings.ExportRenderSettings : _projectSettings.RenderSettings;
        }
    }

    // 非空目标表示当前正在编辑预览参数。导出只在采样完成后处理，不暴露预览时机。
    private bool DrawDenoiseSettings(RenderSettings settings, RenderSettings? copyToExport, bool reveal = false)
    {
        DrawSettingsSectionHeader(UiText.Get("降噪"));
        if (reveal)
        {
            ImGui.SetScrollHereY(.12F);
            _revealDenoiseSettings = null;
        }

        var preview = copyToExport is not null;
        var algorithm = settings.PathOidn ? 2 : settings.PathDenoising ? 1 : 0;
        var changed = InspectorCombo(UiText.Get("降噪算法"), ref algorithm,
            UiText.Get("关闭\0快速降噪\0Intel OIDN (CPU)\0"), 3);
        if (changed)
        {
            settings.PathOidn = algorithm == 2;
            if (!settings.PathOidn) settings.PathDenoising = algorithm == 1;
            if (algorithm != 0) settings.PathTracingEnabled = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("选择降噪算法会启用路径追踪。快速降噪在 GPU 上执行，OIDN 使用 CPU 处理完整画面。"));

        if (settings.PathOidn)
        {
            if (preview)
            {
                var trigger = (int)settings.OidnTrigger;
                if (InspectorCombo(UiText.Get("执行时机"), ref trigger,
                        UiText.Get("采样完成后\0渐进\0手动\0"), 3))
                {
                    settings.OidnTrigger = (OidnTrigger)trigger;
                    changed = true;
                }
                if (settings.OidnTrigger == OidnTrigger.Progressive)
                {
                    changed |= InspectorDragIntField(UiText.Get("起始采样数"),
                        UiText.Get("达到此样本数后开始降噪，采样结束后再处理最终画面。"),
                        ref settings.OidnStartSamples, 1, 16384);
                    changed |= InspectorDragIntField(UiText.Get("采样间隔"),
                        UiText.Get("每增加这些样本，重新尝试一次 OIDN。较大的间隔能减少 CPU 开销。"),
                        ref settings.OidnInterval, 1, 16384);
                    if (settings.OidnStartSamples >= settings.PathMaxAccumulatedSamples)
                        ImGui.TextWrapped(UiText.Get("起始采样数已达到或超过上限，仅在采样完成后降噪。"));
                }
                else if (settings.OidnTrigger == OidnTrigger.Manual)
                    ImGui.TextWrapped(UiText.Get("在渲染视图点击“立即降噪”来处理当前画面。"));
                changed |= InspectorToggle(UiText.Get("交互快速降噪"), ref settings.PathDenoising);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("等待 OIDN 时用快速降噪预览。OIDN 仍使用未经降噪的原始采样。"));
            }
            else
                ImGui.TextWrapped(UiText.Get("OIDN 在静帧采样完成后处理 PNG 和 EXR，不用于视频。"));

            changed |= InspectorSliderFloatField(UiText.Get("OIDN 混合强度"),
                UiText.Get("0 保留原图，1 完全使用降噪结果。降低强度可保留更多纹理。"),
                ref settings.OidnBlend, 0F, 1F);
        }
        if (settings.PathDenoising && (preview || !settings.PathOidn))
            changed |= InspectorSliderFloatField(UiText.Get("降噪强度"),
                UiText.Get("调整快速降噪的平滑程度，不影响 OIDN。"),
                ref settings.PathDenoiseStrength, 0F, 1F);

        if (algorithm != 0 && !settings.PathTracingEnabled && (preview || !settings.PathOidn))
            ImGui.TextWrapped(UiText.Get("路径追踪已关闭，启用后降噪设置才会生效。"));

        if (copyToExport is not null && ImGui.Button(UiText.Get("复制降噪到导出")))
        {
            copyToExport.CopyDenoisingFrom(settings);
            if (algorithm != 0) copyToExport.PathTracingEnabled = true;
            if (ReferenceEquals(copyToExport, _projectSettings.ExportRenderSettings)) ResetDialogRenderSettings();
            SetStatus(UiText.Get("已复制降噪设置，导出采样数保持不变。"));
        }
        return changed;
    }
}

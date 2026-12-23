using ImGuiNET;
using MVoxel.Core;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Rendering;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _filmBudgetGeneration = -1;
    private bool _filmBudgetSupported;
    private long _nextFilmBudgetRefresh;
    private long? _filmAvailableMiB;
    private int _filmVoxelCount;

    private FilmBudget GetFilmBudget(FilmSettings film, int width, int height, RenderSettings settings, bool refresh)
    {
        var context = _vulkan is { IsDeviceLost: false } device ? device : null;
        if (context is null)
        {
            _filmAvailableMiB = null;
            _filmBudgetGeneration = -1;
        }
        else if (_filmBudgetGeneration != _gpuState.DeviceGeneration)
        {
            _filmBudgetSupported = VulkanHardwareRayTracing.EnumerateExtensions(context.Api, context.PhysicalDevice)
                .Contains("VK_EXT_memory_budget");
            _filmBudgetGeneration = _gpuState.DeviceGeneration;
            refresh = true;
        }

        // 避免在每个 UI 帧查询驱动和遍历世界区块，提交视频时始终重新读取。
        var now = Environment.TickCount64;
        if (refresh || now >= _nextFilmBudgetRefresh)
        {
            _filmAvailableMiB = context != null && _filmBudgetSupported ? FilmBudget.ReadAvailableMiB(context) : null;
            _filmVoxelCount = _world.OccupiedVoxelCount;
            _nextFilmBudgetRefresh = now + 1000;
        }
        return FilmBudget.Estimate(film, settings, width, height, _filmVoxelCount, _filmAvailableMiB);
    }

    private FilmBudget CurrentFilmBudget(FilmSettings film)
    {
        var (size, scale) = ResolveExportCanvas();
        return GetFilmBudget(film, Math.Max(16, (int)(size.X * scale)), Math.Max(16, (int)(size.Y * scale)),
            _projectSettings?.ExportRenderSettings ?? _editorSettings.ExportRenderSettings, refresh: false);
    }

    private object DescribeFilmBudget(FilmSettings film)
    {
        var budget = CurrentFilmBudget(film);
        return new
        {
            estimatedMiB = budget.EstimatedMiB, availableMiB = budget.AvailableMiB, limitMiB = budget.LimitMiB,
            overLimit = budget.OverLimit, lowMemory = budget.LowMemory, temporalRamMiB = budget.TemporalRamMiB
        };
    }

    private void DrawFilmBudget(FilmSettings film)
    {
        var limit = film.BudgetMiB;
        if (InspectorDragIntField(UiText.Get("显存预算（MiB）"),
            UiText.Get("0 仅提示。超过指定预算时不加入队列。\n估算按单次导出计算，实际占用会随场景和驱动变化。"),
            ref limit, 8F, 0, FilmBudget.MaximumMiB)) film.BudgetMiB = limit;
        var budget = CurrentFilmBudget(film);
        ImGui.TextWrapped(budget.AvailableMiB is long available
            ? UiText.Format($"预计显存 {budget.EstimatedMiB} MiB · 当前可用 {available} MiB")
            : UiText.Format($"预计显存 {budget.EstimatedMiB} MiB · 驱动未报告余量"));
        if (budget.TemporalRamMiB > 0)
            ImGui.TextWrapped(UiText.Format($"时域处理另需约 {budget.TemporalRamMiB} MiB 系统内存"));
        if (budget.OverLimit) ImGui.TextWrapped(FilmBudgetExceeded(budget));
        else if (budget.LowMemory) ImGui.TextWrapped(UiText.Get("可用显存偏低，建议先关闭其他 GPU 任务再导出。"));
    }

    private static string FilmBudgetExceeded(FilmBudget budget) =>
        UiText.Format($"预计显存 {budget.EstimatedMiB} MiB 超过预算 {budget.LimitMiB} MiB，请提高预算或设为 0。");

    private void CheckFilmBudget(FilmSettings film, int width, int height, RenderSettings settings)
    {
        if (film.BudgetMiB is < 0 or > FilmBudget.MaximumMiB)
            throw new InvalidOperationException(UiText.Format($"显存预算范围为 0 到 {FilmBudget.MaximumMiB} MiB。"));
        var budget = GetFilmBudget(film, width, height, settings, refresh: true);
        if (budget.OverLimit) throw new InvalidOperationException(FilmBudgetExceeded(budget));
        if (budget.LowMemory)
            MVoxelLog.Warn($"视频导出预计显存 {budget.EstimatedMiB} MiB，当前可用 {budget.AvailableMiB} MiB，按指定画质继续。");
    }
}

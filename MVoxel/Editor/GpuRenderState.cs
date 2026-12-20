using MVoxel.Core;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Scene;

namespace MVoxel.Editor;

/// <summary>GPU设备生命周期状态，只允许就绪、恢复中、不可恢复三种</summary>
internal enum GpuDeviceState
{
    Ready,
    Recovering,
    Unrecoverable,
}

/// <summary>单条预览或导出管线所处的阶段</summary>
internal enum GpuPipelineState
{
    NotCreated,
    Compiling,
    PreparingWorkset,
    Drawable,
    WaitingRetry,
    Failed,
}

/// <summary>导出入口的统一可用性结论</summary>
internal enum GpuExportAvailability
{
    Available,
    QueueOnly,
    Unavailable,
}

/// <summary>
/// 导出入口判定结果：能否排队、能否立即出图以及不可用原因
/// </summary>
internal readonly record struct GpuExportGate(GpuExportAvailability Availability, string Reason)
{
    /// <summary>是否允许加入导出队列</summary>
    internal bool CanQueue => Availability != GpuExportAvailability.Unavailable;

    /// <summary>是否可以立即开始渲染</summary>
    internal bool CanRenderNow => Availability == GpuExportAvailability.Available;

    internal static GpuExportGate Blocked(string reason) => new(GpuExportAvailability.Unavailable, reason);

    internal static GpuExportGate OnlyQueue(string reason) => new(GpuExportAvailability.QueueOnly, reason);

    internal static readonly GpuExportGate Ready = new(GpuExportAvailability.Available, string.Empty);
}

/// <summary>
/// 单条GPU管线的健康状态：失败阶段、最近原因、连续失败计数、下次重试时间与设备代次
/// </summary>
internal sealed class GpuPipelineStatus
{
    /// <summary>短退避与长退避分别沿用原有的2秒与60秒策略</summary>
    private const long ShortRetryDelayMs = 2000;
    private const long LongRetryDelayMs = 60000;
    private const int LongRetryThreshold = 3;

    /// <summary>连续成功出图达到该帧数后清零失败记录</summary>
    private const int StableFrameThreshold = 2;

    private int _stableFrames;
    private string _lastLoggedReason = string.Empty;

    /// <summary>当前阶段</summary>
    internal GpuPipelineState State { get; private set; } = GpuPipelineState.NotCreated;

    /// <summary>最近一次失败发生在哪个阶段</summary>
    internal string FailureStage { get; private set; } = string.Empty;

    /// <summary>最近一次失败的简短原因</summary>
    internal string LastReason { get; private set; } = string.Empty;

    /// <summary>连续失败次数，稳定出图后清零</summary>
    internal int ConsecutiveFailures { get; private set; }

    /// <summary>下次允许自动重试的时间戳毫秒，0表示无需等待</summary>
    internal long NextRetryAtMs { get; private set; }

    /// <summary>该管线绑定的设备代次</summary>
    internal int DeviceGeneration { get; private set; }

    /// <summary>是否正在等待重试冷却结束</summary>
    internal bool IsWaiting(long nowMs) => State == GpuPipelineState.WaitingRetry && nowMs < NextRetryAtMs;

    /// <summary>等待重试的剩余秒数，向上取整</summary>
    internal int RemainingRetrySeconds(long nowMs) =>
        State == GpuPipelineState.WaitingRetry
            ? Math.Max(0, (int)Math.Ceiling((NextRetryAtMs - nowMs) / 1000D))
            : 0;

    /// <summary>当前是否已完成稳定出图</summary>
    internal bool IsDrawable => State == GpuPipelineState.Drawable;

    /// <summary>开始一次创建或重建尝试</summary>
    internal void BeginAttempt(int deviceGeneration)
    {
        DeviceGeneration = deviceGeneration;
        State = GpuPipelineState.Compiling;
        NextRetryAtMs = 0;
        _stableFrames = 0;
    }

    /// <summary>后台编译管线尚未结束</summary>
    internal void MarkCompiling(int deviceGeneration)
    {
        if (State is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed) return;
        DeviceGeneration = deviceGeneration;
        State = GpuPipelineState.Compiling;
    }

    /// <summary>管线已就绪，正在后台准备或首次上传工作集</summary>
    internal void MarkPreparingWorkset(int deviceGeneration)
    {
        if (State is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed) return;
        DeviceGeneration = deviceGeneration;
        State = GpuPipelineState.PreparingWorkset;
    }

    /// <summary>记录一次成功出图，稳定后清零失败历史</summary>
    internal void MarkDrawable(int deviceGeneration)
    {
        DeviceGeneration = deviceGeneration;
        State = GpuPipelineState.Drawable;
        NextRetryAtMs = 0;
        _stableFrames++;
        if (_stableFrames < StableFrameThreshold) return;
        ConsecutiveFailures = 0;
        FailureStage = string.Empty;
        LastReason = string.Empty;
        _lastLoggedReason = string.Empty;
        _stableFrames = StableFrameThreshold;
    }

    /// <summary>记录一次可重试失败并计算退避时间，返回是否需要输出完整日志</summary>
    internal bool RecordFailure(string stage, string reason, long nowMs, int deviceGeneration)
    {
        FailureStage = stage;
        LastReason = reason;
        DeviceGeneration = deviceGeneration;
        ConsecutiveFailures++;
        _stableFrames = 0;
        NextRetryAtMs = nowMs + (ConsecutiveFailures >= LongRetryThreshold ? LongRetryDelayMs : ShortRetryDelayMs);
        State = GpuPipelineState.WaitingRetry;
        var reasonChanged = !string.Equals(reason, _lastLoggedReason, StringComparison.Ordinal);
        if (reasonChanged) _lastLoggedReason = reason;
        return reasonChanged || ConsecutiveFailures == LongRetryThreshold;
    }

    /// <summary>记录一次不可自动重试的失败，等待用户处理或设备恢复</summary>
    internal void RecordTerminalFailure(string stage, string reason, int deviceGeneration)
    {
        FailureStage = stage;
        LastReason = reason;
        DeviceGeneration = deviceGeneration;
        NextRetryAtMs = 0;
        _stableFrames = 0;
        State = GpuPipelineState.Failed;
    }

    /// <summary>冷却时间已到，允许下一次尝试创建管线</summary>
    /// <param name="nowMs">当前单调时间戳毫秒</param>
    internal void MarkRetryReady(long nowMs)
    {
        if (State != GpuPipelineState.WaitingRetry || nowMs < NextRetryAtMs) return;
        State = GpuPipelineState.NotCreated;
        NextRetryAtMs = 0;
    }

    /// <summary>用户手动请求立即重试</summary>
    internal void RequestRetry()
    {
        if (State is GpuPipelineState.Failed or GpuPipelineState.WaitingRetry)
        {
            State = GpuPipelineState.NotCreated;
            NextRetryAtMs = 0;
        }
    }

    /// <summary>设备已更新，管线状态回到未创建并清除失败历史</summary>
    internal void ResetForDevice(int deviceGeneration)
    {
        State = GpuPipelineState.NotCreated;
        DeviceGeneration = deviceGeneration;
        FailureStage = string.Empty;
        LastReason = string.Empty;
        ConsecutiveFailures = 0;
        NextRetryAtMs = 0;
        _stableFrames = 0;
        _lastLoggedReason = string.Empty;
    }

    /// <summary>设备不可恢复时把管线标记为失败</summary>
    internal void MarkUnavailable(string reason, int deviceGeneration)
    {
        RecordTerminalFailure(UiText.Get("设备恢复"), reason, deviceGeneration);
    }

    /// <summary>阶段名称，供界面区分编译、等待与失败</summary>
    internal string StageLabel => State switch
    {
        GpuPipelineState.Compiling => UiText.Get("编译中"),
        GpuPipelineState.PreparingWorkset => UiText.Get("准备工作集"),
        GpuPipelineState.Drawable => UiText.Get("可绘制"),
        GpuPipelineState.WaitingRetry => UiText.Get("等待重试"),
        GpuPipelineState.Failed => UiText.Get("失败"),
        _ => UiText.Get("未创建"),
    };

    /// <summary>简短状态文本，包含重试倒计时与失败原因</summary>
    internal string Describe(long nowMs)
    {
        return State switch
        {
            GpuPipelineState.Compiling => UiText.Get("显卡管线编译中"),
            GpuPipelineState.PreparingWorkset => UiText.Get("正在准备显卡工作集"),
            GpuPipelineState.WaitingRetry => UiText.Format($"{RemainingRetrySeconds(nowMs)}秒后重试：{Shorten(LastReason)}"),
            GpuPipelineState.Failed => UiText.Format($"失败：{Shorten(LastReason)}"),
            _ => string.Empty,
        };
    }

    private static string Shorten(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return UiText.Get("未知原因");
        var oneLine = reason.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= 80 ? oneLine : string.Concat(oneLine.AsSpan(0, 79), "…");
    }
}

/// <summary>
/// 编辑器GPU运行状态：设备状态、三条管线与导出队列的独立状态
/// </summary>
internal sealed class GpuRenderState
{
    /// <summary>设备重建最大尝试次数，沿用原有上限</summary>
    internal const int MaxDeviceRecoveryAttempts = 4;

    /// <summary>当前设备状态</summary>
    internal GpuDeviceState DeviceState { get; private set; } = GpuDeviceState.Ready;

    /// <summary>设备代次，每次成功发布新设备递增</summary>
    internal int DeviceGeneration { get; private set; } = 1;

    /// <summary>本轮恢复已尝试次数</summary>
    internal int DeviceRecoveryAttempts { get; private set; }

    /// <summary>设备提示文本，恢复成功后清空</summary>
    internal string DeviceNotice { get; private set; } = string.Empty;

    /// <summary>新设备发布时记录的呈现成功计数基线，用于确认真实呈现成功</summary>
    internal long PresentBaseline { get; private set; }

    /// <summary>场景预览管线状态</summary>
    internal GpuPipelineStatus Scene { get; } = new();

    /// <summary>渲染视口管线状态</summary>
    internal GpuPipelineStatus Render { get; } = new();

    /// <summary>导出管线状态</summary>
    internal GpuPipelineStatus Export { get; } = new();

    internal GpuRenderState()
    {
        Scene.ResetForDevice(DeviceGeneration);
        Render.ResetForDevice(DeviceGeneration);
        Export.ResetForDevice(DeviceGeneration);
    }

    /// <summary>设备是否处于就绪状态</summary>
    internal bool DeviceUsable => DeviceState == GpuDeviceState.Ready;

    /// <summary>设备是否处于恢复中</summary>
    internal bool DeviceRecovering => DeviceState == GpuDeviceState.Recovering;

    /// <summary>设备是否已经不可恢复</summary>
    internal bool DeviceUnrecoverable => DeviceState == GpuDeviceState.Unrecoverable;

    /// <summary>进入恢复流程，管线状态全部回到未创建</summary>
    internal void MarkDeviceLost(string notice)
    {
        if (DeviceState == GpuDeviceState.Unrecoverable) return;
        DeviceState = GpuDeviceState.Recovering;
        DeviceNotice = notice;
        Scene.ResetForDevice(DeviceGeneration);
        Render.ResetForDevice(DeviceGeneration);
        Export.ResetForDevice(DeviceGeneration);
    }

    /// <summary>申请开始一次设备重建尝试，次数耗尽返回false</summary>
    internal bool BeginRecoveryAttempt(out int attempt)
    {
        attempt = DeviceRecoveryAttempts;
        if (DeviceState != GpuDeviceState.Recovering) return false;
        if (DeviceRecoveryAttempts >= MaxDeviceRecoveryAttempts) return false;
        DeviceRecoveryAttempts++;
        attempt = DeviceRecoveryAttempts;
        return true;
    }

    /// <summary>记录恢复失败并更新提示，不改变设备状态</summary>
    internal void SetRecoveryNotice(string notice) => DeviceNotice = notice;

    /// <summary>新设备上下文完整创建成功后一次发布，递增代次并重置管线</summary>
    internal void PublishRecoveredDevice(long presentSuccessCount)
    {
        DeviceGeneration++;
        PresentBaseline = presentSuccessCount;
        DeviceState = GpuDeviceState.Recovering;
        Scene.ResetForDevice(DeviceGeneration);
        Render.ResetForDevice(DeviceGeneration);
        Export.ResetForDevice(DeviceGeneration);
    }

    /// <summary>新设备真实呈现成功，恢复完成</summary>
    internal void ConfirmRecovered()
    {
        if (DeviceState != GpuDeviceState.Recovering) return;
        DeviceState = GpuDeviceState.Ready;
        DeviceNotice = string.Empty;
        DeviceRecoveryAttempts = 0;
    }

    /// <summary>恢复次数耗尽，设备进入不可恢复状态</summary>
    internal void MarkUnrecoverable(string reason)
    {
        DeviceState = GpuDeviceState.Unrecoverable;
        DeviceNotice = reason;
        DeviceRecoveryAttempts = MaxDeviceRecoveryAttempts;
        Scene.MarkUnavailable(reason, DeviceGeneration);
        Render.MarkUnavailable(reason, DeviceGeneration);
        Export.MarkUnavailable(reason, DeviceGeneration);
    }
}

/// <summary>
/// 导出队列独立状态：暂停、连续失败与当前暂停原因
/// </summary>
internal sealed class GpuExportQueueStatus
{
    private const int PauseAfterTaskFailures = 3;

    /// <summary>是否已暂停处理后续任务，等待用户选择重试或取消</summary>
    internal bool Paused { get; private set; }

    /// <summary>暂停原因</summary>
    internal string Reason { get; private set; } = string.Empty;

    /// <summary>最近失败阶段</summary>
    internal string FailureStage { get; private set; } = string.Empty;

    /// <summary>连续失败任务数</summary>
    internal int ConsecutiveFailures { get; private set; }

    /// <summary>初始化失败，释放失效实例后暂停队列等待用户选择</summary>
    internal void PauseForInitializationFailure(string stage, string reason)
    {
        Paused = true;
        FailureStage = stage;
        Reason = reason;
        ConsecutiveFailures++;
    }

    /// <summary>任务失败，连续达到阈值后暂停队列，返回是否已暂停</summary>
    internal bool RecordTaskFailure(string stage, string reason)
    {
        FailureStage = stage;
        ConsecutiveFailures++;
        if (ConsecutiveFailures < PauseAfterTaskFailures) return false;
        Paused = true;
        Reason = reason;
        return true;
    }

    /// <summary>任务成功，清零连续失败记录</summary>
    internal void RecordTaskSuccess()
    {
        ConsecutiveFailures = 0;
        FailureStage = string.Empty;
    }

    /// <summary>用户选择重试或恢复继续</summary>
    internal void Resume()
    {
        Paused = false;
        Reason = string.Empty;
        FailureStage = string.Empty;
        ConsecutiveFailures = 0;
    }

    /// <summary>设备恢复后清除遗留的暂停状态</summary>
    internal void ResetForDevice()
    {
        Paused = false;
        Reason = string.Empty;
        FailureStage = string.Empty;
        ConsecutiveFailures = 0;
    }
}

/// <summary>
/// 编辑器窗口的GPU状态、重试推进、设备恢复确认与导出可用性判断
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    private long _nextDeviceRecoveryMs;
    private readonly GpuRenderState _gpuState = new();
    private readonly GpuExportQueueStatus _exportQueueStatus = new();

    /// <summary>当前导出管线实例及其绑定的任务代次，用于设备恢复后重绑</summary>
    private VulkanVoxelRenderPipeline? _exportBoundPipeline;
    private int _exportBoundGeneration = -1;

    /// <summary>设备不可恢复的系统提示只弹一次</summary>
    private bool _gpuUnrecoverablePrompted;

    /// <summary>
    /// 每帧推进GPU重试与设备恢复确认，由公共渲染循环在绘制前调用一次
    /// </summary>
    private void AdvanceGpuRetryState()
    {
        var nowMs = Environment.TickCount64;
        if (_gpuState.DeviceState == GpuDeviceState.Recovering && _vulkan is { } context &&
            !context.IsDeviceLost && context.PresentSuccessCount > _gpuState.PresentBaseline)
        {
            _gpuState.ConfirmRecovered();
            _renderViewNeedsInitialRender = true;
            _accumulationSignature = string.Empty;
            _accumulationDisplaySignature = string.Empty;
            _lastRenderGpuSubmitMs = 0;
            _exportQueueStatus.ResetForDevice();
            MVoxelLog.Info("Vulkan渲染设备恢复完成：新设备首帧呈现成功");
        }
        _gpuState.Scene.MarkRetryReady(nowMs);
        _gpuState.Render.MarkRetryReady(nowMs);
        RefreshGpuCompatibilityFields();
    }

    /// <summary>
    /// 同步旧字段与状态文本，兼容状态查询和设置面板展示
    /// </summary>
    private void RefreshGpuCompatibilityFields()
    {
        var nowMs = Environment.TickCount64;
        _gpuRenderingDisabled = !_gpuState.DeviceUsable;
        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(_gpuState.DeviceNotice)) parts.Add(_gpuState.DeviceNotice);
        var renderText = _gpuState.Render.Describe(nowMs);
        if (renderText.Length > 0) parts.Add(UiText.Get("渲染：") + renderText);
        var sceneText = _gpuState.Scene.Describe(nowMs);
        if (sceneText.Length > 0) parts.Add(UiText.Get("场景：") + sceneText);
        var text = string.Join("；", parts);
        _pipelineStatus = text.Length > 200 ? string.Concat(text.AsSpan(0, 199), "…") : text;
    }

    /// <summary>
    /// 判定导出入口是否可用：排队能力与立即出图能力分开判断
    /// </summary>
    /// <param name="settings">导出使用的生效渲染设置</param>
    /// <param name="outputPath">已确定的输出路径，可为空表示尚未选择</param>
    /// <returns>可用性结论与原因</returns>
    private GpuExportGate EvaluateExportGate(RenderSettings settings, string? outputPath = null)
    {
        if (_project is null || _sceneDocument is null) return GpuExportGate.Blocked(UiText.Get("请先打开项目"));
        if (_gpuState.DeviceUnrecoverable) return GpuExportGate.Blocked(UiText.Get("显卡设备不可用，无法执行显卡导出"));
        // 预览后端选择CPU只影响视口演示，导出始终使用独立显卡管线，设备可用时仍允许排队
        if (!string.IsNullOrWhiteSpace(outputPath) && !IsValidExportOutputPath(outputPath))
            return GpuExportGate.Blocked(UiText.Get("输出路径无效"));
        if (_exportQueueStatus.Paused)
            return GpuExportGate.Blocked(UiText.Format($"导出已暂停：{_exportQueueStatus.Reason}"));
        if (_gpuState.DeviceRecovering) return GpuExportGate.OnlyQueue(UiText.Get("显卡设备恢复中，任务会在恢复后执行"));
        if (_vulkan is null || _imguiRenderer is null) return GpuExportGate.Blocked(UiText.Get("渲染设备不可用，无法执行显卡导出"));
        var exportText = _gpuState.Export.Describe(Environment.TickCount64);
        if (_gpuState.Export.State == GpuPipelineState.WaitingRetry)
            return GpuExportGate.OnlyQueue(UiText.Get("导出管线") + exportText);
        if (_gpuState.Export.State == GpuPipelineState.Failed)
            return GpuExportGate.Blocked(UiText.Get("导出管线不可用：") + _gpuState.Export.LastReason);
        return GpuExportGate.Ready;
    }

    /// <summary>
    /// 判断输出路径是否能解析为带目录的有效绝对路径
    /// </summary>
    private static bool IsValidExportOutputPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var fullPath = Path.GetFullPath(path);
            return !string.IsNullOrEmpty(Path.GetDirectoryName(fullPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 当前项目的导出设置，项目未打开时退回编辑器默认导出配置
    /// </summary>
    private RenderSettings CurrentExportSettings()
    {
        var baseSettings = _project is null ? _editorSettings.ExportRenderSettings : _projectSettings?.ExportRenderSettings ?? _editorSettings.ExportRenderSettings;
        return ResolveRenderSettings(GetActiveRenderCameraObject(), baseSettings);
    }

    /// <summary>设备丢失异常的统一识别，旧驱动可能只在异常文本里给出错误码</summary>
    private static bool IsDeviceLostException(Exception exception) =>
        exception.ToString().Contains("ErrorDeviceLost", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 进入设备恢复流程并释放预览管线引用，设备状态切换到恢复中
    /// </summary>
    /// <param name="reason">记录到日志的丢失原因</param>
    private void BeginGpuDeviceRecovery(string reason)
    {
        if (_gpuState.DeviceUnrecoverable) return;
        var alreadyRecovering = _gpuState.DeviceRecovering;
        _gpuState.MarkDeviceLost(UiText.Get("显卡设备丢失，正在恢复渲染设备…"));
        if (!alreadyRecovering)
        {
            _nextDeviceRecoveryMs = Environment.TickCount64 + 1200;
            MVoxelLog.Warn($"检测到Vulkan设备丢失，开始恢复渲染设备：{reason}");
        }
        RefreshGpuCompatibilityFields();
    }

    /// <summary>
    /// 释放仍持有旧设备的管线并清除旧纹理引用，等待后台任务结束后放弃故障设备
    /// </summary>
    private void ReleaseGpuResourcesForDeviceLoss()
    {
        _sceneStartup.Clear(null);
        _renderStartup.Clear(null);
        DisposePipelineQuietly(_pipeline);
        _pipeline = null;
        DisposePipelineQuietly(_scenePipeline);
        _scenePipeline = null;
        DisposePipelineQuietly(_exportPipeline);
        _exportPipeline = null;
        _exportBoundPipeline = null;
        _exportBoundGeneration = -1;
        _sceneGpuRenderedAtMs = 0;
        _sceneFallbackSeconds = StaleFrameGraceSeconds;
        _sceneWorksetPreparing = false;
        _strokeRegionSignature = 0;
        _initialSceneWorksetTask = null;
        _initialSceneWorksetWorld = null;
        _initialSceneWorksetVersion = 0;
        _initialSceneVisibilitySignature = 0;
        _initialRenderWorksetTask = null;
        _initialRenderWorksetWorld = null;
        _initialRenderWorksetVersion = 0;
        _accumulationSignature = string.Empty;
        _accumulationDisplaySignature = string.Empty;
        _renderViewNeedsInitialRender = true;
        _lastRenderGpuSubmitMs = 0;
        _captureRendered = false;
        _exportSnapshot = null;
        _exportSnapshotSource = null;
        _exportSnapshotVersion = -1;
        _gpuProbePipeline = null;
        _gpuProbeSignature = long.MinValue;
        _assetPreviewTextureId = 0;
        _assetPreviewPath = string.Empty;
        _guideImages.Clear();
        _guideThumbnails.Clear();
        _guidePreviewImage = null;
        if (_welcomeWindow is not null)
        {
            var reopen = _welcomeWindow.IsOpen;
            _welcomeWindow.DetachRenderer();
            _welcomeWindow = null;
            if (reopen) RequestWelcomeWindow();
        }
        // 旧设备的ImGui渲染器与缩略图纹理只在故障设备上使用，不逐个销毁，直接丢弃引用
        _menuLogo = 0;
        _bannerTexture = 0;
        _imguiRenderer = null;
        _thumbnailCache = null;
        _assetBrowser.Thumbnails = null;
        var lostContext = _vulkan;
        _vulkan = null;
        if (lostContext is not null)
        {
            try { lostContext.Abandon(); }
            catch (Exception exception) { MVoxelLog.Warn($"放弃故障Vulkan设备时发生异常：{exception.Message}"); }
        }
    }

    /// <summary>安静释放单条管线，失败时只记录警告</summary>
    private static void DisposePipelineQuietly(VulkanVoxelRenderPipeline? pipeline)
    {
        if (pipeline is null) return;
        try { pipeline.Dispose(); }
        catch (Exception exception) { MVoxelLog.Warn($"释放GPU管线失败：{exception.Message}"); }
    }

    /// <summary>
    /// 设备恢复次数耗尽：保存未保存场景快照并通过系统窗口提示恢复位置
    /// </summary>
    /// <param name="reason">导致不可恢复的原因说明</param>
    private void EnterUnrecoverableGpuState(string reason)
    {
        if (_gpuState.DeviceUnrecoverable) return;
        _gpuState.MarkUnrecoverable(reason);
        ReleaseGpuResourcesForDeviceLoss();
        _exportQueueStatus.ResetForDevice();
        var snapshotPath = TryPreserveUnsavedSnapshotForGpuFailure();
        var message = new System.Text.StringBuilder();
        message.AppendLine(UiText.Get("显卡设备丢失后自动恢复失败，GPU渲染与导出已停止。"));
        if (_project is not null)
        {
            message.AppendLine(UiText.Format($"项目位置：{_project.RootPath}"));
            message.AppendLine(UiText.Format($"日志位置：{AppPaths.LogFilePath}"));
        }
        if (snapshotPath is not null)
            message.AppendLine(UiText.Format($"未保存内容已另存为恢复快照：{snapshotPath}，原项目文件未被覆盖。"));
        else if (_sceneDocumentDirty)
            message.AppendLine(UiText.Get("未能写入未保存内容的恢复快照，原项目文件未被覆盖，请勿直接覆盖原场景。"));
        else
            message.AppendLine(UiText.Get("当前没有未保存的场景修改。"));
        message.AppendLine(UiText.Get("可以先复制项目目录，再关闭编辑器并重启。"));
        SetStatus(UiText.Get("显卡设备不可用，自动恢复已停止"));
        MVoxelLog.Error("GPU设备恢复失败：" + message.ToString().Replace(Environment.NewLine, " "));
        // 允许窗口在无呈现能力时正常关闭，避免卡死
        _allowWindowClose = true;
        if (_gpuUnrecoverablePrompted) return;
        _gpuUnrecoverablePrompted = true;
        NativeDialogs.ShowSystemMessage(UiText.Get("MVoxel 显卡设备不可用"), message.ToString().TrimEnd(), error: true);
    }

    /// <summary>
    /// 设备不可恢复前尝试把未保存场景另存到独立快照文件，绝不覆盖原项目文件
    /// </summary>
    /// <returns>快照文件路径，无需保存或失败时为空</returns>
    private string? TryPreserveUnsavedSnapshotForGpuFailure()
    {
        if (_project is null || _sceneDocument is null || IsAssetStage || !_sceneDocumentDirty) return null;
        try
        {
            var scenePath = Path.Combine(_project.AssetsPath, _activeSceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var directory = Path.GetDirectoryName(scenePath) ?? _project.AssetsPath;
            Directory.CreateDirectory(directory);
            var stem = Path.GetFileNameWithoutExtension(scenePath);
            if (string.IsNullOrWhiteSpace(stem)) stem = "主场景";
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var target = Path.Combine(directory, $"{stem}-恢复快照-{stamp}.mvox");
            for (var index = 2; File.Exists(target); index++)
                target = Path.Combine(directory, $"{stem}-恢复快照-{stamp}-{index}.mvox");
            // 把当前对象体素写入场景组件，与正式保存相同编码，但不写入项目正式场景文件
            SaveObjectVoxelWorlds(_project);
            SceneSerializer.Save(target, _sceneDocument);
            MVoxelLog.Info($"显卡设备不可用前已保全未保存场景快照：{target}");
            return target;
        }
        catch (Exception exception)
        {
            MVoxelLog.Error("显卡设备不可用前保存恢复快照失败", exception);
            return null;
        }
    }

    /// <summary>导出暂停后用户选择重试</summary>
    private void RetryPausedExport()
    {
        if (_gpuState.DeviceUnrecoverable)
        {
            SetStatus(UiText.Get("显卡设备不可用，无法重试导出"));
            return;
        }
        _exportQueueStatus.Resume();
        _gpuState.Export.RequestRetry();
        RefreshGpuCompatibilityFields();
        SetStatus(UiText.Get("已恢复导出队列，将重新尝试当前任务"));
    }

    /// <summary>导出暂停后用户选择取消当前任务或等待任务</summary>
    private void CancelPausedExport()
    {
        _exportQueueStatus.Resume();
        _gpuState.Export.RequestRetry();
        if (_activeExport is not null)
        {
            _cancelActiveExportRequested = true;
        }
        else if (_exportQueue.Count > 0)
        {
            var pending = _exportQueue.ToArray();
            _exportQueue = new Queue<ExportJob>();
            foreach (var job in pending) CancelWaitingExportJob(job);
        }
        RefreshGpuCompatibilityFields();
        SetStatus(UiText.Get("已取消暂停的导出任务"));
    }

    /// <summary>判断当前是否允许排队导出，并给出不可用原因</summary>
    private bool CanQueueGpuExport(out string reason)
    {
        var gate = EvaluateExportGate(CurrentExportSettings());
        reason = gate.Reason;
        return gate.CanQueue;
    }

    /// <summary>
    /// 释放导出管线并清空其任务绑定标记，设备恢复后由新管线重新绑定
    /// </summary>
    private void DisposeExportPipeline()
    {
        DisposePipelineQuietly(_exportPipeline);
        _exportPipeline = null;
        _exportBoundPipeline = null;
        _exportBoundGeneration = -1;
    }

    /// <summary>
    /// 导出任务异常边界：取消优先由调用方处理，这里负责设备丢失、初始化失败与普通任务失败的分流
    /// </summary>
    /// <param name="exception">任务异常</param>
    /// <param name="stage">异常发生时所在阶段</param>
    private void HandleExportTaskException(Exception exception, string stage)
    {
        var job = _activeExport;
        if (_vulkan?.IsDeviceLost == true || IsDeviceLostException(exception))
        {
            _vulkan?.MarkDeviceLost();
            BeginGpuDeviceRecovery(exception.Message);
            DisposeExportPipeline();
            // 任务保留在活动位与旧设备代次上，恢复后据此重新绑定材质、相机、遮罩、时间与接收层
            MVoxelLog.Error($"导出期间显卡设备丢失（{stage}），任务将在设备恢复后继续", exception);
            return;
        }
        var pipelineStage = stage is "初始化导出管线" or "编译导出管线" or "绑定导出任务" or "上传导出工作集";
        if (pipelineStage)
        {
            // 初始化阶段失败必须释放失效实例并暂停同类任务，等待用户选择重试或取消
            DisposeExportPipeline();
            var reason = UiText.Format($"{stage}失败：{exception.Message}");
            _gpuState.Export.RecordTerminalFailure(stage, exception.Message, _gpuState.DeviceGeneration);
            _exportQueueStatus.PauseForInitializationFailure(stage, reason);
            RefreshGpuCompatibilityFields();
            SetStatus(UiText.Format($"导出已暂停：{reason}"));
            MVoxelLog.Error($"导出管线{stage}失败，已释放失效实例并暂停队列", exception);
            return;
        }
        MVoxelLog.Error("导出渲染任务失败", exception);
        SetStatus(UiText.Format($"导出失败：{exception.Message}"));
        if (job is not null) CompleteVideoFrame(job, false);
        _activeExport = null;
        var paused = _exportQueueStatus.RecordTaskFailure(stage, UiText.Format($"{stage}失败：{exception.Message}"));
        if (paused)
        {
            RefreshGpuCompatibilityFields();
            MVoxelLog.Error($"导出连续失败{_exportQueueStatus.ConsecutiveFailures}次，已暂停队列：{_exportQueueStatus.Reason}");
        }
    }
}

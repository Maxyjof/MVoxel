using System.Collections.Concurrent;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Editor.Assets;
using MVoxel.Project;
using MVoxel.Core;
using MVoxel.Rendering;
using MVoxel.Animation;
using MVoxel.Voxels;
using MVoxel.Editor.Rendering;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Editor.Settings;
using MVoxel.Editor.Templates;
using MVoxel.Scene;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Color = System.Drawing.Color;
using OpenTkCursorState = OpenTK.Windowing.Common.CursorState;
using Vector2 = System.Numerics.Vector2;
using Vector4 = System.Numerics.Vector4;
using Vector3 = OpenTK.Mathematics.Vector3;
using NumVector3 = System.Numerics.Vector3;
using NumQuaternion = System.Numerics.Quaternion;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow : GameWindow, IEditorWelcomeHost
{
    private const int CapsLockVirtualKey = 0x14;
    private const uint MainDockspaceId = 0x6A3C3001;
    // ImGui 内部标志 ImGuiDockNodeFlags_NoWindowMenuButton (1 << 14)：隐藏停靠节点标签栏自带的
    // 「横线 + 三角」窗口菜单按钮，它会与面板自绘的三点菜单重叠并抢走鼠标命中。
    private const ImGuiDockNodeFlags NoDockNodeWindowMenuButton = (ImGuiDockNodeFlags)(1 << 14);
    private const float HierarchyRowIconSize = 18F;
    private readonly ConcurrentQueue<Action> _pendingActions = new();
    private readonly string? _startupProjectPath;
    private string? _imguiLayoutPath;
    private VulkanImGuiController? _controller;
    private VulkanWindowContext? _vulkan;
    private VulkanImGuiRenderer? _imguiRenderer;
    private readonly EditorFontCatalog _fonts = new();
    /// <summary>上次记录界面缩放信息时的 DPI，避免每帧刷日志</summary>
    private float _lastLoggedUiDpi = -1F;
    private readonly ProjectAssetBrowser _assetBrowser = new();

    /// <summary>体素世界缩略图缓存；随 ImGui 渲染器创建与销毁</summary>
    private ThumbnailCache? _thumbnailCache;
    private nint _assetPreviewTextureId;
    private string _assetPreviewPath = string.Empty;
    private string _lastAssetSelectionPath = string.Empty;
    private int _assetPreviewWidth;
    private int _assetPreviewHeight;
    private readonly BlockingOperationRunner _projectOperation = new();
    private ImGuiWelcomeContent? _welcomeWindow;
    private bool _showWelcomeRequested;
    private IntPtr _imguiContext;
    private ProjectHandle? _project;
    private bool _showHierarchy = true;
    private string _hierarchySearch = string.Empty;

    /// <summary>层级面板的图层过滤，-1 表示全部图层</summary>
    private string _newSceneLayerName = string.Empty;
    private int _renamingSceneLayer = -1;
    private string _sceneLayerRenameBuffer = string.Empty;
    private readonly HashSet<string> _expandedInspectorComponents = new(StringComparer.Ordinal);
    private StableId? _inspectorExpansionObjectId;
    private IReadOnlyList<string> _voxelModelReferenceCache = Array.Empty<string>();
    private string? _voxelModelReferenceCacheRoot;
    private bool _showProjectAssets = true;
    private bool _showInspector = true;
    /// <summary>场景窗口是否可见；浮动窗口点关闭后由窗口菜单重新打开</summary>
    private bool _showSceneWindow = true;
    /// <summary>渲染窗口是否可见</summary>
    private bool _showRenderWindow = true;
    /// <summary>调色盘窗口是否可见</summary>
    private bool _showPaletteWindow = true;
    private volatile bool _openWindowMenuRequested;
    private volatile bool _openInspectorPanelMenuRequested;
    private bool _showRenderConfig;
    private bool _showEnvironmentWindow;
    private bool _focusEnvironmentWindow;
    private bool _showProbeVolumeWindow;
    private bool _showAnimationWindow;
    private bool _showTimelineWindow;
    private bool _animationWindowLocked;
    private StableId? _animationLinkedObjectId;
    private int _probeVolumeSelection;
    private int _centerTab;

    /// <summary>最近一次真正获得焦点的中心页签：0 场景，1 渲染</summary>
    private int _focusedCenterTab;

    /// <summary>层级里上一次单击的对象与时间，用来自行判定双击，避免 ImGui 双击状态被其他控件吞掉</summary>
    private StableId? _hierarchyLastClickId;
    private double _hierarchyLastClickTime = double.NegativeInfinity;
    private int? _requestedCenterTab;
    private int? _requestedInspectorTab;
    private string? _requestedRenderSettingsSection;
    private SceneDocument? _sceneDocument;
    private string _activeSceneRelativePath = "Scenes/主场景.mvox";
    private StableId? _renderCameraId;
    // 渲染窗口相机的临时导航锚点，不代表聚焦对象；中键平移时与相机同步移动。
    private Vector3? _renderOrbitAnchor;
    private bool _applyPreset;
    private bool _editPanelLayout;
    /// <summary>待在 ImGui 帧外加载的布局 ini；帧内重建 DockContext 会让已提交的窗口脱离停靠。</summary>
    private string? _pendingDockLayoutIni;
    private LayoutPreset _layoutPreset = LayoutPreset.Default;
    private string _statusText = UiText.Get("就绪");
    private IReadOnlyList<string> _sceneValidationErrors = Array.Empty<string>();
    private float _sceneZoom = 1F;

    private float _sceneOrbitYaw = MathF.PI / 4F;
    private float _sceneOrbitPitch = 0.48F;
    private float _sceneCameraDistance = 18F;
    private Vector2 _scenePan;
    private float _sceneFreeMoveHeight;
    private float _sceneMoveSpeed = 12F;
    private float _sceneNearClip = 0.05F;
    private float _sceneFarClip = 100000F;
    private float _sceneFieldOfView = 50F;
    private bool _sceneOrthographic;
    private bool _showGrid = true;
    private bool _showSceneStatistics;
    private bool _sceneMouseCaptured;
    private ViewportCaptureTarget _capturedViewport;
    private bool _sceneDocumentDirty;
    private bool _exitConfirmationRequested;
    private bool _allowWindowClose;
    /// <summary>自动保存的下一个墙钟截止时刻（毫秒），0表示尚未开始计时</summary>
    private long _autoSaveDeadlineMs;
    private bool _autoSaveQueued;

    /// <summary>交互帧的最大有效增量，暂停或切出后恢复时避免相机瞬移和ImGui计时跳变</summary>
    private const double MaxInteractionDeltaSeconds = 0.25;

    /// <summary>把帧间隔限制在合法交互范围：保留真实增量，只处理暂停恢复时的超长帧</summary>
    private static float InteractionDelta(double seconds) =>
        (float)Math.Clamp(seconds, 0.0, MaxInteractionDeltaSeconds);

    /// <summary>
    /// 记录当前捕获鼠标的视口
    /// </summary>
    private enum ViewportCaptureTarget
    {
        None,
        Scene,
        Render,
    }

    // 体素编辑和 GPU 渲染
    private VoxelWorld _world = new();
    private Rgba32[] _palette = VoxelPalette.Build();
    private bool _paletteIsProjectLevel;
    private CommandHistory _voxelHistory = new();
    private VulkanVoxelRenderPipeline? _pipeline;
    private RenderSettings _renderSettings = new();
    private long _renderSettingsInteractionAt;
    private EditorTool _activeTool = EditorTool.Pick;
    private StableId? _voxelEditTargetId;
    private StableId? _inspectorLockedObjectId;
    private sealed class ExtraInspector { public int Id; public string Kind = "检查器"; public StableId? Locked; public bool Open = true; public uint DockId; }
    private readonly List<ExtraInspector> _extraInspectors = new();
    private int _nextInspectorId;
    private VoxelBrushShape _brushShape = VoxelBrushShape.Sphere;
    private int _brushRadius = 1;
    private int _paletteIndex = 40;
    private bool _brushEmissive;
    private string? _componentWarning;
    private string _componentSearch = string.Empty;
    private VoxelDda.Hit? _selectedVoxel;
    private StableId? _selectedSceneObjectId;
    private StableId? _revealHierarchySelection;
    private StableId? _pinnedVoxelModelId;
    private VoxelDda.Hit? _brushPreview;
    private float _elapsedSeconds;
    private float _undoHeldSeconds;
    private float _undoRepeatAccumulator;
    private string _accumulationSignature = string.Empty;
    // 只影响后处理的显示签名：变化时重跑收尾通道即可，不丢弃已完成的路径样本
    private string _accumulationDisplaySignature = string.Empty;
    private string _pipelineStatus = string.Empty;
    private bool _gpuRenderingDisabled;
    // 渲染视图本会话是否已回退软件求交：一旦提交失败就保持，避免反复触发驱动问题
    private bool _pathViewForceSoftware;
    private long _lastRenderGpuSubmitMs;
    private bool _renderViewNeedsInitialRender = true;
    private bool _renderCameraInitialFramePending = true;
    private bool _renderViewWasFocused;
    private Vector2 _lastSceneViewportSize;
    private Vector2 _lastRenderViewportSize;
    private Queue<ExportJob> _exportQueue = new();
    private ExportJob? _activeExport;
    private bool _exportQueueExpanded;
    private bool _cancelActiveExportRequested;
    private int _exportSequence;
    private readonly List<CpuPreviewSurfaceFace> _cpuPreviewSurfaceFaces = [];
    private VoxelWorld? _cpuPreviewWorld;
    private int _cpuPreviewWorldVersion = -1;
    private bool _cpuPreviewIncludesInterior;

    /// <summary>显卡画面不可用时保留上一帧的宽限时长，超过后切到实时 CPU 预览</summary>
    private const float StaleFrameGraceSeconds = 0.75F;

    /// <summary>当前已连续处于回退状态的时长，用于判断是否还值得显示旧画面</summary>
    private float _sceneFallbackSeconds;
    /// <summary>CPU 预览回退原因的上报时间，避免每帧刷屏</summary>
    private long _sceneFallbackLogAtMs;
    /// <summary>最近一次场景视口真正用显卡渲染完成的时间戳；截图等自动化据此避开 CPU 回退画面</summary>
    private long _sceneGpuRenderedAtMs;
    private EditorControlServer? _controlServer;
    private PluginScriptRuntime? _pluginRuntime;
    private readonly Dictionary<string, string> _pluginCommandResults = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _pluginCommandInputs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visiblePluginPanels = new(StringComparer.Ordinal);

    public ImGuiEditorWindow(string[] args)
        : base(GameWindowSettings.Default, CreateWindowSettings(args))
    {
        // 显式在原生窗口创建后再应用图标，确保标题栏和任务栏使用品牌图，
        // 避免部分 Windows/GLFW 初始化顺序下保留默认应用图标。
        Icon = AppBranding.LoadWindowIcon();
        ApplyWindowsTaskbarBranding();
        IsVisible = true;
        _startupProjectPath = ResolveStartupProjectPath(args);
    }

    private unsafe void ApplyWindowsTaskbarBranding() =>
        AppBranding.ApplyWindowsTaskbarIcon(GLFW.GetWin32Window(WindowPtr));

    internal static ImGuiEditorWindow Create(string[] args) => new(args);

    public event EventHandler? ProjectOpened;

    public event EventHandler<ProjectOperationFailedEventArgs>? ProjectOperationFailed;

    public bool HasStartupProject => !string.IsNullOrWhiteSpace(_startupProjectPath);

    public bool HasProject => _project is not null;

    public string DefaultProjectRootPath => string.IsNullOrWhiteSpace(_editorSettings.ProjectRootPath)
        ? EditorSettingsDocument.DefaultProjectRootPath
        : _editorSettings.ProjectRootPath.Trim().Trim('"');

    public void StartNewProjectFromWelcome(string path, ProjectTemplateId templateId) =>
        _pendingActions.Enqueue(() => BeginCreateProject(path, templateId, fromWelcome: true));

    public void StartVoxProjectFromWelcome(string voxFilePath) =>
        _pendingActions.Enqueue(() => BeginCreateVoxProject(voxFilePath, fromWelcome: true));

    public void OpenProjectFromWelcome(string path) => _pendingActions.Enqueue(() => BeginOpenProject(path, fromWelcome: true));

    public void OpenRecentProject(string path) => _pendingActions.Enqueue(() => BeginOpenProject(path, fromWelcome: true));

    public bool IsProjectOperationRunning => _projectOperation.IsRunning;

    public BlockingOperationSnapshot? ProjectOperationSnapshot => _projectOperation.Snapshot;

    public void CancelProjectOperation() => _projectOperation.RequestCancel();

    public void CloseEditor() => RequestExit();

    private void RequestExit()
    {
        if (IsAssetStage) { RequestAssetStageExit(); return; }
        if (_projectOperation.IsRunning)
        {
            SetStatus(UiText.Get("请等待当前操作完成，或先在进度窗口取消操作，再退出"));
            return;
        }
        if (_project is not null && TimelineIsDirty)
        {
            ConfirmTimelineChangesBefore(RequestExit);
            return;
        }
        if (_project is not null && (_sceneDocumentDirty || _generatorDirty))
        {
            RequestExitDialog();
            return;
        }

        _allowWindowClose = true;
        Close();
    }

    /// <summary>请求显示退出确认框，供界面与自动化共用</summary>
    private void RequestExitDialog()
    {
        _exitConfirmationRequested = true;
        _exitDialogOpen = true;
        _exitDialogResolved = false;
    }

    /// <summary>自动化已直接决定关闭，收起仍开着的确认框</summary>
    private void DismissExitDialog()
    {
        _exitConfirmationRequested = false;
        _exitDialogOpen = false;
        _exitDialogResolved = true;
    }

    /// <summary>自动化已直接决定关闭项目，收起仍开着的确认框</summary>
    private void DismissProjectCloseDialog()
    {
        _closeProjectDialogRequested = false;
        _projectCloseDialogOpen = false;
        _projectCloseDialogResolved = true;
        _afterProjectClose = null;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (IsAssetStage) { e.Cancel = true; RequestAssetStageExit(); return; }
        if (_projectOperation.IsRunning)
        {
            e.Cancel = true;
            SetStatus(UiText.Get("请等待当前操作完成，或先取消操作，再退出"));
            return;
        }
        if (e.Cancel || _allowWindowClose || _project is null) return;
        if (TimelineIsDirty)
        {
            e.Cancel = true;
            ConfirmTimelineChangesBefore(RequestExit);
            return;
        }
        if (!_sceneDocumentDirty && !_generatorDirty) return;

        e.Cancel = true;
        RequestExitDialog();
    }

    internal void RequestOpenProject(string path) => _pendingActions.Enqueue(() => BeginOpenProject(path, fromWelcome: false));

    protected override void OnLoad()
    {
        base.OnLoad();
        _assetBrowser.OpenAnimationAsset = OpenAnimationAsset;
        using var startupPhase = StartupTimeline.Begin(UiText.Get("编辑器启动"));
        CenterOnCurrentMonitor();
        _vulkan = new VulkanWindowContext(this);
        _controller = new VulkanImGuiController(this);
        //让 ImGui 决定窗口光标形状：可拖动字段显示左右调整光标，输入框显示文本光标
        _controller.ManageCursor = true;
        _imguiContext = ImGui.GetCurrentContext();
        UiScale.Set(UiDiagnostics.Dpi(this));
        _fonts.Load(_controller, UiDiagnostics.Dpi(this));
        _imguiRenderer = new VulkanImGuiRenderer(_vulkan, _controller);
        _thumbnailCache = new ThumbnailCache(_imguiRenderer);
        _assetBrowser.Thumbnails = _thumbnailCache;
        LoadEditorSettings();
        EditorPalette.ApplyTheme(_editorSettings.Theme);
        ConfigureImGui();
        UiDiagnostics.Configure();
        _controlServer = new EditorControlServer(HandleControlCommand);
        _controlServer.Start();
        _palette = EditorPalettes.ResolveEditorPalette();
        var startupProjectPath = _startupProjectPath;
        if (!string.IsNullOrWhiteSpace(startupProjectPath))
        {
            RequestWelcomeWindow();
            EnsureWelcomeWindow();
            _pendingActions.Enqueue(() => BeginOpenProject(startupProjectPath, fromWelcome: true));
        }
        else
        {
            RequestWelcomeWindow();
            EnsureWelcomeWindow();
        }

        StartupTimeline.Mark(StartupTimeline.MilestoneWindowReady);
        // 在欢迎页和项目读取期间让驱动后台创建编辑管线，渲染和导出仍按需初始化。
        if (CurrentSceneRenderSettings.Backend != RenderBackend.Cpu)
        {
            try { CreateScenePipeline(); }
            catch (Exception exception) { HandleScenePreviewFailure(exception, UiText.Get("预热场景管线")); }
        }
    }

    protected override void OnResize(ResizeEventArgs args)
    {
        base.OnResize(args);
        _vulkan?.RequestResize();
    }

    /// <summary>
    /// 将主窗口放到当前显示器工作区中央
    /// </summary>
    private void CenterOnCurrentMonitor()
    {
        var workArea = Monitors.GetMonitorFromWindow(this).WorkArea;
        var windowSize = Bounds.Size;
        if (windowSize.X <= 0 || windowSize.Y <= 0) windowSize = ClientSize;
        Location = workArea.Min + new Vector2i(
            Math.Max(0, (workArea.Size.X - windowSize.X) / 2),
            Math.Max(0, (workArea.Size.Y - windowSize.Y) / 2));
    }

    private bool _traceNextAmdFrame;
    private bool _amdSceneNavigationActive;
    private long _amdSceneNavigationLastLogTicks;

    private void TraceAmdSceneNavigation(bool active, string operation)
    {
        if (_vulkan?.IsAmdDevice != true) return;
        var now = Environment.TickCount64;
        if (active != _amdSceneNavigationActive)
        {
            _amdSceneNavigationActive = active;
            _amdSceneNavigationLastLogTicks = now;
            MVoxelLog.Info($"AMD 诊断：场景视口导航{(active ? "开始" : "结束")}，操作={operation}，距离={_sceneCameraDistance:F3}，" +
                UiText.Format($"场景管线初始化中={_scenePipeline?.IsInitializing == true}，已有场景管线实例={_scenePipeline is not null}"));
            return;
        }

        if (active && now - _amdSceneNavigationLastLogTicks >= 2000)
        {
            _amdSceneNavigationLastLogTicks = now;
            MVoxelLog.Info($"AMD 诊断：场景视口导航仍在进行，操作={operation}，距离={_sceneCameraDistance:F3}，" +
                UiText.Format($"场景管线初始化中={_scenePipeline?.IsInitializing == true}，已有场景管线实例={_scenePipeline is not null}"));
        }
    }

    private void TraceAmdWindowEvent(string reason)
    {
        _traceNextAmdFrame = true;
        MVoxelLog.Info($"AMD 诊断：{reason}，页面 {_centerTab}，帧缓冲 {FramebufferSize}，场景管线初始化中={_scenePipeline?.IsInitializing == true}");
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (_vulkan?.IsAmdDevice == true && e.Button == MouseButton.Right)
            TraceAmdWindowEvent(UiText.Get("按下鼠标右键"));
        base.OnMouseDown(e);
    }

    protected override void OnFocusedChanged(FocusedChangedEventArgs e)
    {
        if (_vulkan?.IsAmdDevice == true)
            TraceAmdWindowEvent(e.IsFocused ? UiText.Get("窗口获得焦点") : UiText.Get("窗口失去焦点"));
        base.OnFocusedChanged(e);
    }

    private static readonly string EditorTitle = $"MVoxel {AppVersion.Current}";

    protected override void OnUpdateFrame(FrameEventArgs args)
    {
        base.OnUpdateFrame(args);
        var dirty = _sceneDocumentDirty || _generatorDirty || HasSuspendedSceneChanges;
        var desiredTitle = _project is null ? EditorTitle :
            $"{_project.Manifest.Name} - {ActiveEditingName}{(dirty ? "*" : "")} - {EditorTitle}";
        if (!string.Equals(Title, desiredTitle, StringComparison.Ordinal)) Title = desiredTitle;
        if (!IsFocused || !IsCapsLockEnabled())
        {
            EndSceneMouseCapture();
        }

        _controlServer?.PumpOnMainThread();
        AdvanceTimelineWeather(args.Time);
        UpdateAnimationPlayback(args.Time);

        while (_historyConfirmation is null && _pendingActions.TryDequeue(out var action))
        {
            BeginEditorHistory();
            using (_historyFiles.Activate()) action();
            EndEditorHistory(force: true);
        }

        if (UiDiagnostics.TakeBlockingOperationRequest()) BeginDiagnosticLoad();
        if (UiDiagnostics.TakeSettingsRequest()) OpenSettings(0, 2, "editor.input.shortcuts");
        if (UiDiagnostics.TakeExportRequest() && _centerTab == 1) ExportRenderPng();
        if (_historyConfirmation is null) _projectOperation.Pump();
        if (_historyConfirmation is null) PumpProbeBake();
        if (_project is null && _welcomeWindow?.IsOpen != true) RequestWelcomeWindow();
        EnsureWelcomeWindow();
        // 自动保存按墙钟截止时刻判断，不受刷新率与帧间隔下限影响
        // 显卡不可恢复时只用恢复快照保全未保存内容，自动保存不再覆盖原项目文件
        if (_project is not null && _editorSettings.AutoSave && _sceneDocumentDirty &&
            !_gpuState.DeviceUnrecoverable)
        {
            var nowMs = Environment.TickCount64;
            if (_autoSaveDeadlineMs == 0)
                _autoSaveDeadlineMs = nowMs + _editorSettings.AutoSaveSeconds * 1000L;
            if (!_autoSaveQueued && nowMs >= _autoSaveDeadlineMs)
            {
                _autoSaveQueued = true;
                _autoSaveDeadlineMs = nowMs + _editorSettings.AutoSaveSeconds * 1000L;
                _pendingActions.Enqueue(TryAutoSaveProject);
            }
        }
        else if (!_autoSaveQueued)
        {
            _autoSaveDeadlineMs = 0;
        }
        PumpPendingDrawModeRequest();
        ProcessConfigurationAutoSave();
    }

    protected override void OnRenderFrame(FrameEventArgs args)
    {
        var analysisStart = PerformanceProbeActive ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
        var traceFrame = _traceNextAmdFrame;
        _traceNextAmdFrame = false;
        if (traceFrame) MVoxelLog.Info("AMD 诊断：开始处理窗口事件后的渲染帧");
        BeginPerformanceFrame();
        try
        {
            base.OnRenderFrame(args);
            //设备丢失后先重建 Vulkan 设备，否则整个窗口会因为无法呈现而冻结
            AdvanceGpuRetryState();
            RecoverVulkanDeviceIfNeeded();
            if (_gpuState.DeviceRecovering && (_vulkan is null || _vulkan.IsDeviceLost))
            {
                Thread.Sleep(16);
                return;
            }
            ImGui.SetCurrentContext(_imguiContext);
            // 布局 ini 必须在上一帧 Render 之后、下一帧 NewFrame 之前加载
            ApplyPendingDockLayout();
            var updateMark = PerformanceMark();
            _fonts.Refresh(_controller!, UiDiagnostics.Dpi(this));
            LogUiScaleIfChanged(UiDiagnostics.Dpi(this));
            _elapsedSeconds += InteractionDelta(args.Time);
            // 保留真实帧间隔，仅限制暂停恢复时的超长帧；ImGui自身会保证合法下限
            if (_controller is not null)
            {
                PrepareInputFrame(_controller);
                _controller.Update(InteractionDelta(args.Time));
            }
            MeasureSince(updateMark, ref _analysisLive.UpdateMs);
            if (_controller is not null)
            {
                if (UiDiagnostics.ShouldCloseWelcome) _welcomeWindow?.RequestClose();
                var uiStart = PerformanceMark();
                var uiWatchStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (traceFrame) MVoxelLog.Info("AMD 诊断：开始绘制编辑器面板");
                _inputViewport = null;
                _renderViewportDrawn = false;
                DrawEditorFrame();
                ContinueHiddenPathView();
                // 编辑与渲染有独立的布局和编译任务。不要等待编辑管线或场景首帧。
                if (_pipeline is null && _scenePipeline is { InitializationError: null }
                    && _gpuState.Render.State != GpuPipelineState.Failed)
                {
                    var preferred = _project is null ? _renderSettings : ResolveRenderSettings(GetActiveRenderCameraObject());
                    if (preferred.Backend != RenderBackend.Cpu)
                    {
                        InitializeVoxelPipeline(_project is null || preferred.PathTracingEnabled);
                        if (_pipeline is { } warm)
                        {
                            warm.HardwareRayTracingPreferred = !_pathViewForceSoftware && !preferred.ForceComputePath &&
                                (preferred.HardwareRayTracingAuto || preferred.UseHardwareRayTracing);
                            warm.QueueHardwarePipeline();
                        }
                    }
                }
                _pipeline?.WarmOtherMode();
                CompleteInputFrame();
                if (traceFrame) MVoxelLog.Info("AMD 诊断：面板绘制返回，开始处理截图与导出");
                MeasureSince(uiStart, ref _analysisLive.UiMs);
                // 供视口性能汇总使用：视口采样在绘制过程中，只能读到上一帧的这两项。
                // 直接按时间戳算，不依赖性能分析开关（PerformanceMark 在未开分析时返回 0）
                _lastFrameUiMs = System.Diagnostics.Stopwatch.GetElapsedTime(uiWatchStart).TotalMilliseconds;
                ProcessCaptureView();
                if (_activeExport is not null || _exportQueue.Count > 0 || _exportSnapshot is not null)
                    ProcessExportQueue(GetRenderViewCamera(), _lastRenderViewportSize);
                var imguiStart = PerformanceMark();
                var imguiWatchStart = System.Diagnostics.Stopwatch.GetTimestamp();
                _controller.Render();
                MeasureSince(imguiStart, ref _analysisLive.ImGuiRenderMs);
                _lastFrameImGuiMs = System.Diagnostics.Stopwatch.GetElapsedTime(imguiWatchStart).TotalMilliseconds;
                UiDiagnostics.Capture(this, "editor");
            }

            PollPerformanceGpuTimings();
            var submitStart = PerformanceMark();
            _vulkan?.RenderFrame(new System.Numerics.Vector4(0.05F, 0.07F, 0.10F, 1F), commandBuffer =>
            {
                if (_imguiRenderer is not null && _controller is not null)
                {
                    _imguiRenderer.Record(commandBuffer, _controller);
                }
            }, traceFrame);
            MeasureSince(submitStart, ref _analysisLive.PresentMs);

            ImGui.SetCurrentContext(_imguiContext);
            UiDiagnostics.Advance(this, ref _sceneOrbitYaw, ref _sceneOrbitPitch, ref _sceneCameraDistance, ref _scenePan);
            UpdatePerformanceMemory(args.Time);
            if (analysisStart != 0L) RecordPerformanceFrame(args.Time, analysisStart);
            // 最高帧率限制 300 帧/秒：交换链不再受垂直同步约束后，主循环需要一个上限，
            // 否则会一直空转把 CPU/GPU 占满；统计都在限速之前完成
            LimitFrameRate();
        }
        catch (Exception exception)
        {
            MVoxelLog.SetRuntimeContext($"编辑器帧渲染，项目={_project?.Manifest.Name ?? "未打开项目"}，体素={_world.OccupiedVoxelCount}");
            MVoxelLog.RecordCrash("编辑器帧渲染异常", exception);
            _gpuRenderingDisabled = true;
            _allowWindowClose = true;
            Close();
        }
    }

    /// <summary>主循环最高帧率：关闭垂直同步后由这里限速</summary>
    private const double MaxFrameRate = 300.0;
    /// <summary>下一帧的目标时间戳，用累计方式避免节流漂移</summary>
    private long _frameLimitNextTicks;

    /// <summary>
    /// 把主循环节流到最高帧率。垂直同步关闭后 OpenTK 的循环不再受限，
    /// 累计下一帧时间点；长时间卡顿后不追帧，避免瞬时补帧
    /// </summary>
    private void LimitFrameRate()
    {
        var frequency = System.Diagnostics.Stopwatch.Frequency;
        var budgetTicks = (long)(frequency / MaxFrameRate);
        if (budgetTicks <= 0) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_frameLimitNextTicks == 0 || now - _frameLimitNextTicks > budgetTicks * 20)
            _frameLimitNextTicks = now + budgetTicks;
        else
            _frameLimitNextTicks += budgetTicks;
        var waitTicks = _frameLimitNextTicks - now;
        if (waitTicks <= 0) return;
        var waitMs = waitTicks * 1000.0 / frequency;
        if (waitMs >= 1.5) System.Threading.Thread.Sleep((int)(waitMs - 1.0));
        while (System.Diagnostics.Stopwatch.GetTimestamp() < _frameLimitNextTicks)
            System.Threading.Thread.SpinWait(64);
    }

    protected override void OnUnload()
    {
        CancelVideoEncodingsAndWait();
        CloseMcImport();
        _voxelHistory.Clear();
        EndSceneMouseCapture();
        if (!UiDiagnostics.Enabled && _imguiLayoutPath is not null)
        {
            try { AtomicFile.WriteText(_imguiLayoutPath, CaptureLayout()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { MVoxelLog.Error("保存工作区失败", ex); }
        }

        SaveEditorSettings();
        SaveProjectSettings();
        _welcomeWindow?.Dispose();
        _welcomeWindow = null;
        _projectOperation.Dispose();
        _controlServer?.Dispose();
        _controlServer = null;
        _pluginRuntime?.Dispose();
        _pluginRuntime = null;
        ImGui.SetCurrentContext(_imguiContext);
        ShutdownVoxelPipeline();
        _exportPipeline?.Dispose();
        _exportPipeline = null;
        if (_assetPreviewTextureId != 0) _imguiRenderer?.UnregisterTexture(_assetPreviewTextureId);
        _assetPreviewTextureId = 0;
        _assetBrowser.Thumbnails = null;
        _thumbnailCache?.Dispose();
        _thumbnailCache = null;
        _imguiRenderer?.Dispose();
        _imguiRenderer = null;
        _controller?.Dispose();
        _vulkan?.Dispose();
        _vulkan = null;
        base.OnUnload();
    }

    /// <summary>
    /// 把工作集构建的分阶段耗时整理成可序列化结构，供 CLI 与自动化读取
    /// </summary>
    /// <param name="pipeline">目标管线，可为空</param>
    /// <returns>各阶段毫秒数与合计</returns>
    private static object DescribeWorksetBuild(VulkanVoxelRenderPipeline? pipeline)
    {
        var timing = pipeline?.WorksetBuildTiming ?? default;
        return new
        {
            snapshotMs = timing.SnapshotMs,
            collectMs = timing.CollectMs,
            sortMs = timing.SortMs,
            cullMs = timing.CullMs,
            mergeMs = timing.MergeMs,
            gatherMs = timing.GatherMs,
            totalMs = timing.TotalMs,
        };
    }

    /// <summary>
    /// 按设备名推断显卡厂商，供状态接口与日志快速区分 AMD/NVIDIA/Intel
    /// </summary>
    /// <param name="deviceName">Vulkan 设备名</param>
    /// <returns>厂商名，无法识别时返回空字符串</returns>
    private static string GpuVendorName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName)) return string.Empty;
        if (deviceName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (deviceName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            deviceName.Contains("GeForce", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
        if (deviceName.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return string.Empty;
    }

    /// <summary>
    /// 处理 CLI 发来的只读状态和项目打开命令
    /// </summary>
    /// <param name="request">命令 JSON</param>
    /// <returns>命令结果</returns>
    private object HandleControlCommand(JsonElement request)
    {
        var method = request.TryGetProperty("method", out var methodElement)
            ? methodElement.GetString() ?? string.Empty
            : string.Empty;
        return method switch
        {
            "editor.status" => new
            {
                processId = Environment.ProcessId,
                hasProject = _project is not null,
                projectName = _project?.Manifest.Name,
                sceneName = _sceneDocument?.Name,
                sceneObjectCount = _sceneDocument?.Objects.Count ?? 0,
                sceneComponentCount = _sceneDocument?.Objects.Sum(item => item.Components.Count) ?? 0,
                sceneValid = _sceneDocument is not null && _sceneValidationErrors.Count == 0,
                sceneValidationErrorCount = _sceneValidationErrors.Count,
                sceneDirty = _sceneDocumentDirty,
                autoSaveEnabled = _project is not null && _editorSettings.AutoSave,
                autoSaveSeconds = _project is null ? 0 : _editorSettings.AutoSaveSeconds,
                renderingDegraded = _gpuState.DeviceState != GpuDeviceState.Ready ||
                                    _gpuState.Render.State is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed ||
                                    _gpuState.Scene.State is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed,
                renderingStatus = _pipelineStatus,
                gpuDeviceState = _gpuState.DeviceState.ToString(),
                gpuDeviceGeneration = _gpuState.DeviceGeneration,
                scenePipelineState = _gpuState.Scene.State.ToString(),
                scenePipelineFailureStage = _gpuState.Scene.FailureStage,
                scenePipelineReason = _gpuState.Scene.LastReason,
                sceneRetrySeconds = _gpuState.Scene.RemainingRetrySeconds(Environment.TickCount64),
                renderPipelineState = _gpuState.Render.State.ToString(),
                renderPipelineFailureStage = _gpuState.Render.FailureStage,
                renderPipelineReason = _gpuState.Render.LastReason,
                renderRetrySeconds = _gpuState.Render.RemainingRetrySeconds(Environment.TickCount64),
                exportPipelineState = _gpuState.Export.State.ToString(),
                exportPipelineReason = _gpuState.Export.LastReason,
                exportQueuePaused = _exportQueueStatus.Paused,
                exportQueuePauseReason = _exportQueueStatus.Reason,
                deviceName = _vulkan?.DeviceName ?? string.Empty,
                gpuVendor = GpuVendorName(_vulkan?.DeviceName),
                sceneRayBackend = _scenePipeline?.RayBackendStatus ?? UiText.Get("未初始化"),
                sceneRayFallbackReason = _scenePipeline?.RayFallbackReason ?? string.Empty,
                renderSamples = _pipeline?.AccumulatedSamples ?? 0,
                renderPathTracing = _renderSettings.PathTracingEnabled,
                renderWorksetCells = _pipeline?.SyncTotalCells ?? 0,
                realtimeHistoryActive = _pipeline?.RealtimeHistoryActive ?? false,
                realtimeConvergedFrames = _pipeline?.RealtimeConvergedFrames ?? 0,
                usingHardwareRayTracing = _pipeline?.UsingHardwareRayTracing ?? false,
                hardwareRayQuerySupported = _pipeline?.SupportsHardwareRayQuery ?? false,
                hardwareShadowsActive = _pipeline?.HardwareShadowsActive ?? false,
                hardwareShadowStatus = _pipeline?.HardwareShadowStatus ?? UiText.Get("渲染管线未初始化"),
                forceComputePath = _renderSettings.ForceComputePath,
                renderWorksetBuildMs = _pipeline?.SyncWorksetBuildMs ?? 0,
                renderWorksetSyncCount = _pipeline?.SyncCompletedCount ?? 0,
                renderWorksetBuild = DescribeWorksetBuild(_pipeline),
                performanceAnalyzerVisible = IsPerformanceAnalyzerVisible,
                centerTab = _centerTab,
            sceneCameraDistance = _sceneCameraDistance,
            sceneZoom = _sceneZoom,
            sceneOrbitYawDegrees = _sceneOrbitYaw * 180F / MathF.PI,
            sceneOrbitPitchDegrees = _sceneOrbitPitch * 180F / MathF.PI,
            sceneEffectiveFieldOfView = _sceneFieldOfView,
            freeFlyActive = _freeFlyActive,
            freeFlyPosition = _freeFlyActive
                ? new[] { _freeFlyPosition.X, _freeFlyPosition.Y, _freeFlyPosition.Z }
                : null,
            freeFlyYawDegrees = _freeFlyActive ? _freeFlyYaw * 180F / MathF.PI : 0F,
            freeFlyPitchDegrees = _freeFlyActive ? _freeFlyPitch * 180F / MathF.PI : 0F,
            mousePosition = new[] { ImGui.GetIO().MousePos.X, ImGui.GetIO().MousePos.Y },
            focusDebug = _focusDebug.ToArray(),
            selectedObjectName = GetSelectedSceneObject()?.Name,
                timeline = DescribeTimelineState(),
                pendingDialog = DescribePendingDialog(),
                videoExports = _videoExportInfos.OrderByDescending(item => item.StartedAt).Take(5).Select(DescribeVideoExport).ToArray(),
                exportQueue = new
                {
                    queued = _exportQueue.Count,
                    hasActive = _activeExport is not null,
                    activePath = _activeExport?.Path,
                    activeKind = _activeExport?.Video is null ? "image" : "video",
                    encoding = _videoEncodings.Count,
                    paused = _exportQueueStatus.Paused,
                    pauseReason = _exportQueueStatus.Reason,
                    activeDeviceGeneration = _activeExport?.DeviceGeneration ?? -1,
                },
                scenePipelineAvailable = _scenePipeline?.IsAvailable ?? false,
                renderPipelineAvailable = _pipeline?.IsAvailable ?? false,
                sceneWorksetCells = _scenePipeline?.SyncTotalCells ?? 0,
                sceneWorksetBuildMs = _scenePipeline?.SyncWorksetBuildMs ?? 0,
                sceneWorksetSyncCount = _scenePipeline?.SyncCompletedCount ?? 0,
                sceneWorksetBuild = DescribeWorksetBuild(_scenePipeline),
                sceneBvhBuildMs = _scenePipeline?.SyncBvhBuildMs ?? 0,
                scenePackMs = _scenePipeline?.SyncPackMs ?? 0,
                sceneUploadMs = _scenePipeline?.SyncUploadMs ?? 0,
                sceneEmissiveSyncCpuMs = _scenePipeline?.EmissiveSyncMilliseconds ?? 0,
                sceneDispatchCount = _scenePipeline?.LastDispatchCount ?? 0,
                performanceAnalyzerRecording = PerformanceProbeActive,
                performanceAnalyzerFrozen = _analysisPaused,
                performanceAnalyzerPaused = _analysisPaused,
                performanceFrameCount = _analysisFrameCount,
                performanceFrameCapacity = AnalysisFrameCapacity,
                frameIntervalMs = LatestAnalysisFrame.IntervalMs,
                renderCallbackWallMs = LatestAnalysisFrame.CallbackMs,
                frameCallbackMs = LatestAnalysisFrame.CallbackMs,
                frameUiMs = LatestAnalysisFrame.UiMs,
                frameViewportMs = LatestAnalysisFrame.ViewportCpuMs,
                framePresentMs = LatestAnalysisFrame.PresentMs,
                gpuFrameMs = LatestAnalysisFrame.GpuValid ? LatestAnalysisFrame.GpuMs : 0,
                gpuSamplingMs = LatestAnalysisFrame.GpuValid ? LatestAnalysisFrame.GpuSamplingMs : 0,
                gpuFinishMs = LatestAnalysisFrame.GpuValid ? LatestAnalysisFrame.GpuFinishMs : 0,
                lastResolvedGpuFrameMs = _lastResolvedGpuFrameMs,
                lastResolvedGpuSamplingMs = _lastResolvedGpuSamplingMs,
                lastResolvedGpuFinishMs = _lastResolvedGpuFinishMs,
                lastResolvedGpuToken = _lastResolvedGpuToken,
                gpuTimingSupported = (_pipeline ?? _scenePipeline)?.GpuTimingSupported ?? false,
                managedAllocationBytesPerSecond = _analysisAllocatedPerSecond,
                renderBvhBuildMs = _pipeline?.SyncBvhBuildMs ?? 0,
                renderPackMs = _pipeline?.SyncPackMs ?? 0,
                renderUploadMs = _pipeline?.SyncUploadMs ?? 0,
                emissiveFaces = _pipeline?.EmissiveFaceCount ?? 0,
                lightTreeNodes = _pipeline?.EmissiveTreeNodeCount ?? 0,
                emissiveSyncCpuMs = _pipeline?.EmissiveSyncMilliseconds ?? 0,
                automations = _pluginRuntime?.Automations ?? [],
                commands = _pluginRuntime?.Commands ?? [],
                panels = _pluginRuntime?.Panels ?? [],
                pluginDiagnostics = _project is null ? Array.Empty<ProjectPluginDiagnostic>() : PluginManager.Diagnose(_project),
                pluginActivationStatus = _pluginRuntime?.ActivationStatus,
                probeBakeActive = _probeBakeJob is not null,
                probeBakeProgress = _probeBakeJob?.Progress ?? 1F,
                probeBakeProbes = _probeBakeJob?.ProbeCount ?? 0,
                liveProbeSamples = _liveProbeBake?.Samples.Count ?? 0,
                probeBakeCompletedCount = _probeBakeCompletedCount,
                startup = StartupTimeline.Snapshot(),
            },
            "scene.validate" => ValidateCurrentSceneCommand(),
            "editor.saveProject" => QueueSaveProject(),
            "editor.closeProject" => QueueCloseProject(request),
            "editor.openProject" => QueueOpenProject(request),
            "editor.captureView" => QueueCaptureView(request),
            "editor.captureWindow" => CaptureEditorWindow(request),
            "editor.showAbout" => RequestAbout(),
            "editor.showWindowMenu" => RequestWindowMenu(),
            "editor.showPanelMenu" => RequestInspectorPanelMenu(),
            "editor.captureStatus" => CaptureStatus(request),
            "editor.exportVideo" => ExportVideoFromArguments(Unwrap(request)),
            "editor.exportStatus" => DescribeVideoExports(Unwrap(request)),
            "editor.cancelExport" => CancelVideoExportFromArguments(Unwrap(request)),
            "editor.pendingDialog" => DescribePendingDialog(),
            "editor.answerDialog" => AnswerDialog(Unwrap(request)),
            "editor.exitEditor" => QueueExitEditor(Unwrap(request)),
            "editor.selectObject" => QueueSelectObject(request),
            "editor.selection" => DescribeSelection(),
            "voxel.brush" => ControlLiveBrush(Unwrap(request)),
            "editor.undo" or "editor.redo" or "editor.history" => HandleHistoryCommand(method),
            "editor.commands" => ListEditorCommands(request),
            "editor.exec" => ExecuteEditorCommand(request),
            "editor.invokeAutomation" => InvokeAutomation(request),
            "editor.invokeCommand" => InvokeCommand(request),
            "editor.reloadPlugins" => QueueReloadPlugins(),
            "editor.installPlugin" => InstallPlugin(request),
            "editor.setPluginEnabled" => SetPluginEnabled(request),
            _ => throw new InvalidOperationException(UiText.Format($"不支持的编辑器命令：{method}")),
        };
    }

    /// <summary>
    /// 按 id 或名称选中场景对象：供自动化验证检查器与画布状态，不依赖鼠标操作
    /// </summary>
    /// <param name="request">命令 JSON，可带 id 或 name</param>
    /// <returns>投递结果</returns>
    private object QueueSelectObject(JsonElement request)
    {
        var arguments = request.ValueKind == JsonValueKind.Object && request.TryGetProperty("arguments", out var value)
            ? value : request;
        var id = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("id", out var idValue)
            ? idValue.GetString() : null;
        var name = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("name", out var nameValue)
            ? nameValue.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException(UiText.Get("选中对象需要提供 id 或 name"));

        _pendingActions.Enqueue(() =>
        {
            var target = FindSceneObject(id, name);
            if (target is null)
            {
                SetStatus(UiText.Format($"找不到对象：{name ?? id}"));
                return;
            }

            UnlockSceneSelectionForHierarchy(target.Id);
            _selectedSceneObjectId = target.Id;
            _selectedVoxel = null;
            _showInspector = true;
            _requestedInspectorTab = 0;
            FocusHierarchyObject(target);
            SetStatus(UiText.Format($"已选中对象：{target.Name}"));
        });
        return new { queued = true, id, name };
    }

    /// <summary>
    /// 读取当前选中对象的摘要，用于确认选中状态与缩放倍数
    /// </summary>
    /// <returns>选中信息，未选中时 selected 为 false</returns>
    private object DescribeSelection()
    {
        var selected = GetSelectedSceneObject();
        if (selected is null) return new { selected = false, inspectorVisible = _showInspector };

        var model = selected.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
        var data = model is null ? VoxelModelComponentData.Default : SceneComponentTypes.ReadVoxelModel(model);
        var transform = selected.Transform;
        return new
        {
            selected = true,
            inspectorVisible = _showInspector,
            id = selected.Id.ToString(),
            name = selected.Name,
            visible = selected.Visible,
            layerIndex = selected.LayerIndex,
            transformMode = transform.Mode.ToString(),
            position = transform.Mode == TransformMode.Grid
                ? new[] { transform.Grid.Position.X, transform.Grid.Position.Y, transform.Grid.Position.Z }
                : new[] { (long)Math.Round(transform.Free.Position.X), (long)Math.Round(transform.Free.Position.Y), (long)Math.Round(transform.Free.Position.Z) },
            hasModel = model is not null,
            modelAsset = data.Model,
            voxelCount = _objectVoxels.TryGetWorld(selected.Id, out var selectedWorld) ? selectedWorld.OccupiedVoxelCount : data.VoxelCount,
            scaleX = data.ScaleX,
            scaleY = data.ScaleY,
            scaleZ = data.ScaleZ,
            rotationX = data.RotationX,
            rotationY = data.RotationY,
            rotationZ = data.RotationZ,
        };
    }

    /// <summary>
    /// 按 id 或名称查找场景对象
    /// </summary>
    /// <param name="id">对象标识文本，可为空</param>
    /// <param name="name">对象名称，可为空</param>
    /// <returns>找到的对象，找不到时为空</returns>
    private SceneObject? FindSceneObject(string? id, string? name)
    {
        if (_sceneDocument is null) return null;
        if (!string.IsNullOrWhiteSpace(id))
            return StableId.TryParse(id, out var parsed)
                ? _sceneDocument.Objects.FirstOrDefault(item => item.Id == parsed)
                : _sceneDocument.Objects.FirstOrDefault(item => string.Equals(item.Id.ToString(), id, StringComparison.OrdinalIgnoreCase));
        return _sceneDocument.Objects.FirstOrDefault(item => string.Equals(item.Name, name, StringComparison.Ordinal));
    }

    /// <summary>
    /// 将打开项目操作安全地投递到窗口线程
    /// </summary>
    /// <param name="request">命令 JSON</param>
    /// <returns>投递结果</returns>
    private object RequestInspectorPanelMenu()
    {
        _openInspectorPanelMenuRequested = true;
        _pendingActions.Enqueue(() => { _showInspector = true; _requestedInspectorTab = 0; });
        return new { queued = true };
    }

    private object RequestWindowMenu()
    {
        _openWindowMenuRequested = true;
        return new { queued = true };
    }

    private object QueueOpenProject(JsonElement request)
    {
        var arguments = request.TryGetProperty("arguments", out var value) ? value : request;
        var path = arguments.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException(UiText.Get("项目路径不能为空"));
        var saveBeforeSwitch = arguments.TryGetProperty("saveBeforeSwitch", out var saveValue) &&
            saveValue.ValueKind == JsonValueKind.True;
        var discard = ReadBoolean(arguments, "discard") ?? false;
        _pendingActions.Enqueue(() =>
        {
            if (saveBeforeSwitch && _project is not null)
            {
                if (_sceneDocumentDirty) SaveProject();
                if (_generatorDirty) SaveGeneratorSource();
                if (_sceneDocumentDirty || _generatorDirty)
                {
                    SetStatus(UiText.Get("保存未完成，已取消项目切换"));
                    return;
                }
            }
            //discard 表示明确丢弃未保存修改，跳过确认框
            var previous = _allowProjectReplacement;
            _allowProjectReplacement = discard;
            try { BeginOpenProject(path, fromWelcome: false); }
            finally { _allowProjectReplacement = previous; }
        });
        return new { queued = true, path, discard };
    }

    /// <summary>
    /// 执行当前项目插件注册的自动化入口
    /// </summary>
    /// <param name="request">命令 JSON</param>
    /// <returns>自动化结果</returns>
    private object InvokeAutomation(JsonElement request)
    {
        if (_pluginRuntime is null) throw new InvalidOperationException(UiText.Get("当前没有激活的插件运行时"));
        var arguments = request.TryGetProperty("arguments", out var value) ? value : default;
        var id = arguments.GetProperty("automationId").GetString();
        using var emptyPayload = JsonDocument.Parse("{}");
        var payload = arguments.TryGetProperty("payload", out var item) ? item : emptyPayload.RootElement;
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException(UiText.Get("自动化入口 ID 不能为空"));
        return _pluginRuntime.Invoke(id, payload, TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// 执行当前项目插件注册的编辑器命令
    /// </summary>
    /// <param name="request">命令 JSON</param>
    /// <returns>命令结果</returns>
    private object InvokeCommand(JsonElement request)
    {
        if (_pluginRuntime is null) throw new InvalidOperationException(UiText.Get("当前没有激活的插件运行时"));
        var arguments = request.TryGetProperty("arguments", out var value) ? value : default;
        var id = arguments.GetProperty("commandId").GetString();
        using var emptyPayload = JsonDocument.Parse("{}");
        var payload = arguments.TryGetProperty("payload", out var item) ? item : emptyPayload.RootElement;
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException(UiText.Get("命令 ID 不能为空"));
        return _pluginRuntime.InvokeCommand(id, payload, TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// 将插件重载操作投递到窗口线程
    /// </summary>
    /// <returns>投递结果</returns>
    private object QueueReloadPlugins()
    {
        _pendingActions.Enqueue(ReloadPlugins);
        return new { queued = true };
    }

    /// <summary>
    /// 将项目保存操作投递到编辑器窗口线程
    /// </summary>
    private object QueueSaveProject()
    {
        if (_project is null) throw new InvalidOperationException(UiText.Get("当前没有打开的项目"));
        _pendingActions.Enqueue(() => SaveProject());
        return new { queued = true };
    }

    /// <summary>
    /// 关闭当前项目：未保存且未明确处理时弹出界面确认框，等待 editor.answerDialog 回答
    /// </summary>
    private object QueueCloseProject(JsonElement request)
    {
        if (_project is null) return new { queued = false, alreadyClosed = true, sceneDirty = false };
        var arguments = Unwrap(request);
        var discard = ReadBoolean(arguments, "discard") ?? false;
        var save = ReadBoolean(arguments, "save") ?? false;
        if (save && discard) throw new ArgumentException(UiText.Get("save 与 discard 不能同时为真"));
        var timelinePath = ReadString(arguments, "timelinePath");
        var sceneDirty = _sceneDocumentDirty;
        var generatorDirty = _generatorDirty;
        var timelineDirty = TimelineIsDirty;
        if (!sceneDirty && !generatorDirty && !timelineDirty)
        {
            DismissProjectCloseDialog();
            _pendingActions.Enqueue(CloseProject);
            return new { queued = true, alreadyClosed = false, sceneDirty, requiresSave = false };
        }
        if (discard)
        {
            if (timelineDirty) ResetTimelineWeather();
            DismissProjectCloseDialog();
            _pendingActions.Enqueue(CloseProject);
            return new { queued = true, alreadyClosed = false, sceneDirty, requiresSave = false, discarded = true };
        }
        if (save)
        {
            if (timelineDirty)
            {
                if (string.IsNullOrWhiteSpace(timelinePath) && string.IsNullOrWhiteSpace(_timelineAssetPath))
                    return new
                    {
                        queued = false, alreadyClosed = false, sceneDirty, requiresSave = true,
                        message = UiText.Get("当前是临时时间轴，请传 timelinePath 指定保存位置"),
                        pendingDialog = DescribePendingDialog(),
                    };
                if (!TryConfirmTimelineSave(path: timelinePath, overwrite: ReadBoolean(arguments, "overwrite") ?? false))
                    return new { queued = false, alreadyClosed = false, sceneDirty, requiresSave = true, message = UiText.Get("时间轴保存未完成") };
            }
            SaveProject();
            if (_generatorDirty) SaveGeneratorSource();
            if (_sceneDocumentDirty || _generatorDirty)
                return new { queued = false, alreadyClosed = false, sceneDirty, requiresSave = true, message = UiText.Get("项目保存未完成") };
            DismissProjectCloseDialog();
            _pendingActions.Enqueue(CloseProject);
            return new { queued = true, alreadyClosed = false, sceneDirty, requiresSave = false, saved = true };
        }
        //未指定处理方式：按界面流程弹出确认框，供 MCP 读取后回答
        RequestCloseProject();
        return new { queued = false, alreadyClosed = false, sceneDirty, requiresSave = true, pendingDialog = DescribePendingDialog() };
    }

    /// <summary>
    /// 由编辑器进程安装插件并请求重载
    /// </summary>
    /// <param name="request">命令 JSON</param>
    /// <returns>安装结果</returns>
    private object InstallPlugin(JsonElement request)
    {
        var arguments = request.TryGetProperty("arguments", out var value) ? value : request;
        var source = arguments.GetProperty("sourceDirectory").GetString();
        if (string.IsNullOrWhiteSpace(source)) throw new ArgumentException(UiText.Get("插件目录不能为空"));
        var package = PluginManager.InstallFromDirectory(source);
        _pendingActions.Enqueue(ReloadPlugins);
        return new { package.Id, package.Name, package.Version, queued = true };
    }

    /// <summary>
    /// 由编辑器进程修改当前项目插件启停状态并请求重载
    /// </summary>
    /// <param name="request">命令 JSON</param>
    /// <returns>启停结果</returns>
    private object SetPluginEnabled(JsonElement request)
    {
        if (_project is null) throw new InvalidOperationException(UiText.Get("当前没有打开项目"));
        var arguments = request.TryGetProperty("arguments", out var value) ? value : request;
        var pluginId = arguments.GetProperty("pluginId").GetString();
        var enabled = arguments.GetProperty("enabled").GetBoolean();
        if (string.IsNullOrWhiteSpace(pluginId)) throw new ArgumentException(UiText.Get("插件 ID 不能为空"));
        if (enabled) PluginManager.Enable(_project, pluginId);
        else PluginManager.Disable(_project, pluginId);
        _pendingActions.Enqueue(ReloadPlugins);
        return new { pluginId, enabled, queued = true };
    }

    /// <summary>
    /// 根据当前项目清单重建插件运行时
    /// </summary>
    private void ReloadPlugins()
    {
        if (_project is null) return;
        _pluginCommandResults.Clear();
        _pluginCommandInputs.Clear();
        _pluginRuntime?.Dispose();
        _pluginRuntime = new PluginScriptRuntime();
        _pluginRuntime.Activate(_project, TimeSpan.FromSeconds(2));
        _statusText = UiText.Get("插件已重新加载");
    }

    private void InstallPluginPackageFromMenu()
    {
        var path = NativeDialogs.PickFile(UiText.Get("选择插件分发包"), UiText.Get("MVoxel 插件包\0*.mvplugin\0全部文件\0*.*\0"));
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var package = PluginManager.InstallFromPackage(path);
            if (_project is not null) ReloadPlugins();
            SetStatus(UiText.Format($"已安装插件：{package.Name}（{package.Version}）"));
        }
        catch (Exception exception)
        {
            MVoxelLog.Error("安装插件包失败", exception);
            SetStatus(UiText.Format($"安装插件包失败：{exception.Message}"));
        }
    }

    private void PackPluginFromMenu()
    {
        var source = NativeDialogs.PickFolder(UiText.Get("选择包含 package.json 的插件目录"));
        if (string.IsNullOrWhiteSpace(source)) return;
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
        var target = NativeDialogs.SaveFile(UiText.Get("保存插件分发包"), UiText.Get("MVoxel 插件包\0*.mvplugin\0"), "mvplugin", name + ".mvplugin");
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            PluginManager.PackPlugin(source, target);
            SetStatus(UiText.Format($"已创建插件包：{target}"));
        }
        catch (Exception exception)
        {
            MVoxelLog.Error("打包插件失败", exception);
            SetStatus(UiText.Format($"打包插件失败：{exception.Message}"));
        }
    }

    private void SetProjectPluginFromMenu(ProjectHandle project, string pluginId, bool enabled)
    {
        if (!ReferenceEquals(_project, project)) return;
        try
        {
            if (enabled) PluginManager.Enable(project, pluginId);
            else PluginManager.Disable(project, pluginId);
            ReloadPlugins();
            SetStatus(UiText.Format($"插件已{(enabled ? UiText.Get("启用") : UiText.Get("禁用"))}：{pluginId}"));
        }
        catch (Exception exception)
        {
            MVoxelLog.Warn($"修改插件状态失败：{pluginId}，原因：{exception.Message}");
            SetStatus(UiText.Format($"修改插件状态失败：{exception.Message}"));
        }
    }

    /// <summary>
    /// 在窗口线程执行插件命令
    /// </summary>
    /// <param name="commandId">命令 ID</param>
    private void ExecutePluginCommand(string commandId, string argumentsJson = "{}")
    {
        if (_pluginRuntime is null) return;
        var owner = _pluginRuntime.Commands.FirstOrDefault(command => command.Id == commandId)?.PluginId;
        try
        {
            using var payload = JsonDocument.Parse(argumentsJson);
            var result = _pluginRuntime.InvokeCommand(commandId, payload.RootElement, TimeSpan.FromSeconds(10)).GetRawText();
            if (owner is not null)
                _pluginCommandResults[owner] = $"{commandId}\n{(result.Length > 4096 ? result[..4096] + "…" : result)}";
            _statusText = UiText.Format($"已执行插件命令：{commandId}");
        }
        catch (Exception exception)
        {
            MVoxelLog.Error($"插件命令执行失败：{commandId}", exception);
            if (owner is not null) _pluginCommandResults[owner] = UiText.Format($"{commandId}\n执行失败：{exception.Message}");
            _statusText = UiText.Format($"插件命令执行失败：{commandId}");
        }
    }

    private void RequestWelcomeWindow() => _showWelcomeRequested = true;

    private void EnsureWelcomeWindow()
    {
        if (!_showWelcomeRequested) return;
        if (_welcomeWindow?.IsOpen == true)
        {
            _showWelcomeRequested = false;
            return;
        }
        _welcomeWindow?.Dispose();
        _showWelcomeRequested = false;
        _welcomeWindow = new ImGuiWelcomeContent(this);
        _welcomeWindow.Initialize(_fonts);
    }

    private static NativeWindowSettings CreateWindowSettings(string[] args)
    {
        AppBranding.ConfigureWindowsApplicationId();
        return new NativeWindowSettings
        {
            Title = EditorTitle,
            ClientSize = new Vector2i(1440, 900),
            MinimumClientSize = new Vector2i(1000, 680),
            StartVisible = false,
            StartFocused = true,
            API = ContextAPI.NoAPI,
            // 呈现由 Vulkan 交换链负责；垂直同步关闭后主循环由 LimitFrameRate 限到 300 帧
            Vsync = VSyncMode.Off,
            Icon = AppBranding.LoadWindowIcon(),
        };
    }

    /// <summary>
    /// DPI 变化时记录一次界面缩放信息，便于排查只在高分屏出现的布局问题
    /// </summary>
    private void LogUiScaleIfChanged(float dpi)
    {
        if (MathF.Abs(dpi - _lastLoggedUiDpi) < 0.01F) return;
        _lastLoggedUiDpi = dpi;
        // 字体已按新 DPI 重建，样式间距与控件高度必须同步换算
        if (UiScale.Set(dpi)) ApplyImGuiStyle();
        var io = ImGui.GetIO();
        var style = ImGui.GetStyle();
        MVoxelLog.Info(
            UiText.Format($"界面缩放：DPI={dpi:0.00}，字体 {ImGui.GetFontSize():0.0}px，行高 {ImGui.GetFrameHeight():0.0}px，") +
            $"FramePadding={style.FramePadding.X:0.0}x{style.FramePadding.Y:0.0}，" +
            $"ItemSpacing={style.ItemSpacing.X:0.0}x{style.ItemSpacing.Y:0.0}，" +
            $"DisplaySize={io.DisplaySize.X:0}x{io.DisplaySize.Y:0}，" +
            $"FramebufferScale={io.DisplayFramebufferScale.X:0.00}x{io.DisplayFramebufferScale.Y:0.00}，" +
            UiText.Format($"窗口 {ClientSize.X}x{ClientSize.Y}，场景工具栏高度 {SceneToolbarButtonHeight:0.0}px"));
    }

    private void ConfigureImGui()
    {
        ImGui.StyleColorsDark();
        var io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard | ImGuiConfigFlags.DockingEnable;
        io.ConfigWindowsMoveFromTitleBarOnly = true;
        io.ConfigDockingWithShift = false;
        io.ConfigViewportsNoTaskBarIcon = false;
        AppPaths.EnsureDirectories();
        var layoutPath = AppPaths.ConfigPath("imgui-layout.ini");
        var layoutVersionPath = AppPaths.ConfigPath("imgui-layout.version");
        const string layoutVersion = "9";
        LoadLayoutSelection();
        _imguiLayoutPath = layoutPath;
        var savedLayout = File.Exists(layoutPath) ? LocalizeLayout(File.ReadAllText(layoutPath)) : string.Empty;
        var hasCurrentLayoutVersion = File.Exists(layoutVersionPath) &&
                                      string.Equals(File.ReadAllText(layoutVersionPath).Trim(), layoutVersion,
                                          StringComparison.Ordinal);
        var hasCurrentPanelLayout = (hasCurrentLayoutVersion || _activeLayoutFile is not null) &&
                                     HasWorkspaceDock(savedLayout) &&
                                     savedLayout.Contains(LocalizeLayout("[Window][场景##场景窗口]"), StringComparison.Ordinal) &&
                                     savedLayout.Contains(LocalizeLayout("[Window][渲染##渲染窗口]"), StringComparison.Ordinal) &&
                                     savedLayout.Contains(LocalizeLayout("[Window][检查器##检查器窗口]"), StringComparison.Ordinal) &&
                                     // 旧版切换布局会把面板全部解除停靠，这类 ini 即使结构完整也要回退到预设；
                                     // 只要核心面板还有一个处于停靠状态就保留用户自己的摆放
                                     (IsPanelDocked(savedLayout, UiText.Get("场景##场景窗口")) ||
                                      IsPanelDocked(savedLayout, UiText.Get("检查器##检查器窗口"))) &&
                                     !savedLayout.Contains("[Window][场景与渲染##中央面板]", StringComparison.Ordinal);
        if (hasCurrentPanelLayout)
        {
            ImGui.LoadIniSettingsFromMemory(MigrateLayoutWindowNames(savedLayout));
            RestoreLayoutPanels(savedLayout, startup: true);
            if (!hasCurrentLayoutVersion) AtomicFile.WriteText(layoutVersionPath, layoutVersion);
        }
        else
        {
            var fallbackLayout = GetPresetDockLayout(_layoutPreset);
            if (_activeLayoutFile is not null && File.Exists(_activeLayoutFile))
            {
                try
                {
                    var customLayout = LocalizeLayout(File.ReadAllText(_activeLayoutFile));
                    ValidateLayout(customLayout);
                    if (IsPanelDocked(customLayout, UiText.Get("场景##场景窗口")) || IsPanelDocked(customLayout, UiText.Get("检查器##检查器窗口")))
                        fallbackLayout = MigrateLayoutWindowNames(customLayout);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                }
            }

            ImGui.LoadIniSettingsFromMemory(fallbackLayout);
            if (_layoutPreset != LayoutPreset.Custom)
            {
                _applyPreset = true;
                FocusLayout(_layoutPreset);
            }
            AtomicFile.WriteText(layoutVersionPath, layoutVersion);
        }

        ApplyImGuiStyle();
    }

    /// <summary>检查 ini 里某个面板窗口段是否仍带 DockId（即仍处于停靠状态）。</summary>
    private static bool IsPanelDocked(string ini, string windowName)
    {
        var header = $"[Window][{windowName}]";
        var start = ini.IndexOf(header, StringComparison.Ordinal);
        if (start < 0) return false;
        var end = ini.IndexOf("\n[", start + header.Length, StringComparison.Ordinal);
        var section = end < 0 ? ini[start..] : ini[start..end];
        return section.Contains("DockId=0x", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 应用当前主题的 ImGui 间距、圆角、边框和控件颜色
    /// </summary>
    private void ApplyImGuiStyle()
    {
        var style = ImGui.GetStyle();
        // 设计基准是 96 DPI：这里统一乘缩放系数，字体由字体目录按 DPI 放大
        var scale = UiScale.Current;
        style.WindowRounding = 4F * scale;
        style.ChildRounding = 3F * scale;
        style.FrameRounding = 3F * scale;
        style.PopupRounding = 8F * scale;
        style.ScrollbarRounding = 2F * scale;
        style.GrabRounding = 2F * scale;
        style.WindowBorderSize = 1F * scale;
        style.ChildBorderSize = 1F * scale;
        style.PopupBorderSize = 1F * scale;
        style.FrameBorderSize = 1F * scale;
        style.DockingSeparatorSize = 2F * scale;
        style.ItemSpacing = new Vector2(7F, 5F) * scale;
        style.WindowPadding = new Vector2(7F, 7F) * scale;
        style.FramePadding = new Vector2(4F, 3F) * scale;
        style.ScrollbarSize = 14F * scale;
        style.GrabMinSize = 10F * scale;
        style.IndentSpacing = 21F * scale;
        style.Colors[(int)ImGuiCol.WindowBg] = ToColor(EditorPalette.Window);
        style.Colors[(int)ImGuiCol.ChildBg] = ToColor(EditorPalette.Input);
        style.Colors[(int)ImGuiCol.PopupBg] = ToColor(EditorPalette.Panel);
        style.Colors[(int)ImGuiCol.FrameBg] = ToColor(EditorPalette.Input);
        style.Colors[(int)ImGuiCol.FrameBgHovered] = ToColor(EditorPalette.Hover);
        style.Colors[(int)ImGuiCol.FrameBgActive] = ToColor(EditorPalette.Pressed);
        style.Colors[(int)ImGuiCol.TitleBg] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.TitleBgActive] = ToColor(EditorPalette.PanelHeader);
        // 折叠窗口的标题条必须跟主题走：ImGui 默认 TitleBgCollapsed 是半透明黑，
        // 浅色主题下折叠后就变成一条黑条，和展开状态完全不像同一个窗口
        style.Colors[(int)ImGuiCol.TitleBgCollapsed] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.MenuBarBg] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.Header] = ToColor(EditorPalette.AccentSoft);
        style.Colors[(int)ImGuiCol.HeaderHovered] = ToColor(EditorPalette.SelectedHover);
        style.Colors[(int)ImGuiCol.Button] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.ButtonHovered] = ToColor(EditorPalette.Hover);
        style.Colors[(int)ImGuiCol.ButtonActive] = ToColor(EditorPalette.Pressed);
        style.Colors[(int)ImGuiCol.Border] = ToColor(EditorPalette.Border);
        style.Colors[(int)ImGuiCol.Separator] = ToColor(EditorPalette.Border);
        // 表格头和隔行底色跟随当前主题，不能沿用 ImGui 默认的深色表头，
        // 否则浅色主题下会出现黑底黑字
        style.Colors[(int)ImGuiCol.TableHeaderBg] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.TableRowBg] = new Vector4(0F, 0F, 0F, 0F);
        var tableRowAlt = ToColor(EditorPalette.Panel);
        tableRowAlt.W = 0.45F;
        style.Colors[(int)ImGuiCol.TableRowBgAlt] = tableRowAlt;
        style.Colors[(int)ImGuiCol.TableBorderStrong] = ToColor(EditorPalette.Border);
        var tableBorderLight = ToColor(EditorPalette.Border);
        tableBorderLight.W = 0.6F;
        style.Colors[(int)ImGuiCol.TableBorderLight] = tableBorderLight;
        style.Colors[(int)ImGuiCol.SeparatorHovered] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.Tab] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.TabHovered] = ToColor(EditorPalette.SelectedHover);
        style.Colors[(int)ImGuiCol.TabSelected] = ToColor(EditorPalette.AccentSoft);
        style.Colors[(int)ImGuiCol.TabDimmed] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.TabDimmedSelected] = ToColor(EditorPalette.AccentSoft);
        style.Colors[(int)ImGuiCol.TabDimmedSelectedOverline] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.TabSelectedOverline] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.HeaderActive] = ToColor(EditorPalette.Pressed);
        style.Colors[(int)ImGuiCol.CheckMark] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.SliderGrab] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.SliderGrabActive] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.TextSelectedBg] = ToColor(EditorPalette.AccentSoft);
        style.Colors[(int)ImGuiCol.ScrollbarBg] = ToColor(EditorPalette.PanelHeader);
        style.Colors[(int)ImGuiCol.ScrollbarGrab] = ToColor(EditorPalette.Border);
        style.Colors[(int)ImGuiCol.ScrollbarGrabHovered] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.ScrollbarGrabActive] = ToColor(EditorPalette.Accent);
        style.Colors[(int)ImGuiCol.Text] = ToColor(EditorPalette.Text);
        style.Colors[(int)ImGuiCol.TextDisabled] = ToColor(EditorPalette.MutedText);
    }

    private void DrawEditorFrame()
    {
        var frameWatch = System.Diagnostics.Stopwatch.StartNew();
        var editorMark = PerformanceMark();
        // 第一人称飞行：先取后端原始鼠标位置算增量，再把 ImGui 光标锚到视口中心
        if (_freeFlyActive && _freeFlyViewportCenter is { } freeFlyCenter)
        {
            var rawMouse = ImGui.GetIO().MousePos;
            var rawDelta = _freeFlyRawMouse is { } previousRaw ? rawMouse - previousRaw : Vector2.Zero;
            _freeFlyRawMouse = rawMouse;
            if (!ImGui.IsMouseDragging(ImGuiMouseButton.Middle)) UpdateFreeFlyLook(rawDelta);
            ImGui.GetIO().MousePos = freeFlyCenter;
        }


        // 布局 ini 已经由 ApplyPendingDockLayout 在帧外加载，这里不能再重建 DockContext
        // 告诉定制版 ImGui：标题栏最右侧是自绘的三点/叉号按钮，落在这里的按下不算“拖动整窗”
        ImGuiDockTitleBar.SyncButtonArea(ImGui.GetFrameHeight(), ImGui.GetStyle().WindowPadding.X);
        UiDiagnostics.PrepareTabs(ref _requestedCenterTab, ref _requestedInspectorTab);
        var welcomeIsOpen = _welcomeWindow?.IsOpen == true;
        var operation = _projectOperation.Snapshot;
        var inputBlocked = welcomeIsOpen || operation is not null || _historyConfirmation is not null;
        BeginEditorHistory();
        using var fileHistoryScope = _historyFiles.Activate();
        // 释放与 Ctrl+Z 可能同帧到达。先收笔，避免撤销落在前一笔或被吞掉。
        FinishPendingVoxelStroke();
        FinishLiveBrushIfNeeded(inputBlocked);
        if (!inputBlocked && !_screenColorSampling && _liveBrush is null) HandleVoxelShortcuts();
        inputBlocked |= _historyConfirmation is not null;
        if (inputBlocked) ImGui.BeginDisabled();
        var mark = PerformanceMark();
        var sectionWatch = System.Diagnostics.Stopwatch.StartNew();
        DrawMenuBar();
        DrawDockspace();
        var menuDockMs = sectionWatch.Elapsed.TotalMilliseconds;
        sectionWatch.Restart();
        MeasureSince(mark, ref _analysisLive.MenuDockMs);

        mark = PerformanceMark();
        DrawHierarchy();
        var hierarchyMs = sectionWatch.Elapsed.TotalMilliseconds;
        sectionWatch.Restart();
        MeasureSince(mark, ref _analysisLive.HierarchyMs);

        mark = PerformanceMark();
        DrawCenter();
        var centerMs = sectionWatch.Elapsed.TotalMilliseconds;
        sectionWatch.Restart();
        MeasureSince(mark, ref _analysisLive.CenterMs);

        mark = PerformanceMark();
        DrawInspector();
        DrawExtraInspectors();
        DrawRenderConfig();
        var inspectorMs = sectionWatch.Elapsed.TotalMilliseconds;
        sectionWatch.Restart();
        MeasureSince(mark, ref _analysisLive.InspectorMs);

        mark = PerformanceMark();
        DrawModelingTools();
        DrawFloodConfirmModal();
        DrawVoxExportConfirmation();
        DrawSceneSizeWarning();
        DrawProjectAssets();
        DrawPluginPanels();
        DrawPluginManagerWindow();
        DrawScriptRunnerWindow();
        DrawGeneratorWindow();
        DrawAnalysisWindows();
        DrawEnvironmentWindow();
        DrawProbeVolumeWindow();
        DrawArrayWindow();
        DrawAnimationWindow();
        DrawTimelineWindow();
        DrawStatusBar();
        DrawMinecraftImportWindow();
        DrawMeshImportWindow();
        DrawGpuDeviceLostBanner();
        var otherPanelsMs = sectionWatch.Elapsed.TotalMilliseconds;
        sectionWatch.Restart();
        MeasureSince(mark, ref _analysisLive.OtherPanelsMs);

        mark = PerformanceMark();
        if (inputBlocked) ImGui.EndDisabled();
        DrawAboutDialog();
        DrawProjectPathDialog();
        DrawLayoutNameDialog();
        DrawCloseProjectDialog();
        DrawHistoryConfirmationDialog();
        DrawExitConfirmationDialog();
        if (!inputBlocked) DrawSettingsWindow();
        if (!inputBlocked) DrawGettingStarted();
        if (!inputBlocked) DrawScreenColorSampler();
        if (welcomeIsOpen) _welcomeWindow!.Draw();
        else if (operation is { } snapshot)
        {
            BlockingOperationDialog.Draw(snapshot, CancelProjectOperation);
        }
        MeasureSince(mark, ref _analysisLive.DialogsMs);
        SelectWorkspaceTabs();
        _applyPreset = false;
        SyncComponentEditingState();
        SyncToolModeWithSelection();
        TickDragPreviewPrewarm();
        var panelMs = frameWatch.Elapsed.TotalMilliseconds;
        var historyWatch = System.Diagnostics.Stopwatch.StartNew();
        EndEditorHistory();
        if (frameWatch.Elapsed.TotalMilliseconds >= 120.0)
        {
            MVoxelLog.Warn($"超长帧分解：总计 {frameWatch.Elapsed.TotalMilliseconds:0.0}ms，" +
                UiText.Format($"面板 {panelMs:0.0}ms，历史提交 {historyWatch.Elapsed.TotalMilliseconds:0.0}ms；") +
                UiText.Format($"菜单 {menuDockMs:0.0} 层级 {hierarchyMs:0.0} 中心 {centerMs:0.0} ") +
                UiText.Format($"检查器 {inspectorMs:0.0} 其他 {otherPanelsMs:0.0}"));
        }
    }

    private nint _menuLogo;

    private void DrawMenuBar()
    {
        if (!ImGui.BeginMainMenuBar())
        {
            return;
        }

        if (ImGui.GetIO().DisplaySize.X > ImGui.GetFontSize() * 42)
        {
            if (_menuLogo == 0 && _imguiRenderer is not null && AppBranding.TryLoadLogoPixels(out var pixels, out var w, out var h))
                _menuLogo = _imguiRenderer.RegisterTexture(pixels, w, h);
            if (_menuLogo != 0) ImGui.Image(_menuLogo, new Vector2(ImGui.GetFrameHeight() * .9F));
            ImGui.TextColored(ToColor(EditorPalette.Accent), "MVoxel");
            ImGui.Separator();
        }

        //菜单栏按“文件 → 编辑 → 对象 → 工具 → 扩展 → 视图 → 帮助”组织：
        //左边是改变内容与数据的动作，右边是看法与帮助，
        //窗口属于纯视图容器，按约定放在工具与插件之后
        if (ImGui.BeginMenu(UiText.Get("项目")))
        {
            if (ImGui.MenuItem(UiText.Get("新建项目"), _editorSettings.ActiveScheme().Bindings.GetValueOrDefault("project.new"))) ShowProjectPathDialog(create: true);
            if (ImGui.MenuItem(UiText.Get("打开项目"), _editorSettings.ActiveScheme().Bindings.GetValueOrDefault("project.open"))) ShowProjectPathDialog(create: false);
            if (ImGui.MenuItem(UiText.Get("保存项目"), _editorSettings.ActiveScheme().Bindings.GetValueOrDefault("project.save"), false, _project is not null)) SaveProject();
            if (ImGui.MenuItem(UiText.Get("另存项目为"), null, false, _project is not null)) ShowSaveAsDialog();
            ImGui.Separator();
            if (ImGui.BeginMenu(UiText.Get("导入"), _project is not null))
            {
                if (ImGui.MenuItem(UiText.Get("MVoxel 原生体素数据"))) ImportVoxAsWorld(native: true);
                if (ImGui.MenuItem(UiText.Get("兼容体素格式（.vox / .qb / .schem / .nbt）"))) ImportVoxAsWorld();
                if (ImGui.MenuItem(UiText.Get("网格模型（obj / stl / glb / gltf）"))) ShowMeshImportDialog();
                if (ImGui.MenuItem(UiText.Get("Minecraft 存档"))) ShowMinecraftImportDialog();
                ImGui.EndMenu();
            }
            if (ImGui.BeginMenu(UiText.Get("导出"), _project is not null))
            {
                if (ImGui.MenuItem(UiText.Get("选中模型 → MVoxel 原生 (.mvmodel)"))) ExportWorkingVoxels(true, false, native: true);
                if (ImGui.MenuItem(UiText.Get("整个场景体素 → MVoxel 原生 (.mvworld)"))) ExportWorkingVoxels(false, false, native: true);
                if (ImGui.BeginMenu(UiText.Get("兼容格式")))
                {
                    if (ImGui.MenuItem(UiText.Get("选中模型 → MagicaVoxel (.vox)"))) ExportWorkingVoxels(true, false);
                    if (ImGui.MenuItem(UiText.Get("整个场景体素 → MagicaVoxel (.vox)"))) ExportWorkingVoxels(false, false);
                    if (ImGui.MenuItem(UiText.Get("选中模型 → Blender 网格 (.obj)"))) ExportWorkingVoxels(true, false, obj: true);
                    if (ImGui.MenuItem(UiText.Get("整个场景体素 → Blender 网格 (.obj)"))) ExportWorkingVoxels(false, false, obj: true);
                    if (ImGui.MenuItem(UiText.Get("选中模型 → Minecraft (.schem)"))) ExportWorkingVoxels(true, false, schem: true);
                    if (ImGui.MenuItem(UiText.Get("整个场景体素 → Minecraft (.schem)"))) ExportWorkingVoxels(false, false, schem: true);
                    if (ImGui.MenuItem(UiText.Get("选中模型 → Qubicle (.qb)"))) ExportWorkingVoxels(true, true);
                    if (ImGui.MenuItem(UiText.Get("整个场景体素 → Qubicle (.qb)"))) ExportWorkingVoxels(false, true);
                    ImGui.EndMenu();
                }
                ImGui.Separator();
                if (ImGui.MenuItem(UiText.Get("当前渲染相机 → PNG"))) { _requestedCenterTab = 1; ExportRenderPng(); }
                if (ImGui.MenuItem(UiText.Get("当前渲染相机 → HDR"))) { _requestedCenterTab = 1; ExportRenderHdr(); }
                if (ImGui.MenuItem(UiText.Get("全部相机 → PNG"))) { _requestedCenterTab = 1; ExportAllCamerasPng(); }
                ImGui.EndMenu();
            }
            ImGui.Separator();
            if (ImGui.MenuItem(UiText.Get("关闭项目"), enabled: _project is not null)) RequestCloseProject();
            if (ImGui.MenuItem(UiText.Get("退出"), "Alt+F4")) RequestExit();
            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu(UiText.Get("编辑")))
        {
            var undo = _voxelHistory.PeekUndo();
            var redo = _voxelHistory.PeekRedo();
            var bindings = _editorSettings.ActiveScheme().Bindings;
            if (ImGui.MenuItem(UiText.Get("撤销"), bindings.GetValueOrDefault("edit.undo"), false, undo is not null || _historyCommands.Count > 0)) ApplyUndo();
            if (ImGui.MenuItem(UiText.Get("重做"), bindings.GetValueOrDefault("edit.redo"), false, redo is not null)) ApplyRedo();
            ImGui.Separator();
            var selected = _sceneDocument?.Objects.FirstOrDefault(item => item.Id == _selectedSceneObjectId);
            if (ImGui.MenuItem(UiText.Get("聚焦选中对象"), enabled: selected is not null) && selected is not null) FocusHierarchyObject(selected);
            if (ImGui.MenuItem(selected?.Visible == false ? UiText.Get("显示选中对象") : UiText.Get("隐藏选中对象"), enabled: selected is not null) && selected is not null)
            { selected.Visible = !selected.Visible; MarkSceneDocumentDirty(); _pipeline?.ResetAccumulation(); }
            if (ImGui.MenuItem(selected?.Locked == true ? UiText.Get("解锁选中对象") : UiText.Get("锁定选中对象"), enabled: selected is not null) && selected is not null) ToggleSceneObjectLock(selected);
            if (ImGui.MenuItem(UiText.Get("删除选中对象"), bindings.GetValueOrDefault("edit.delete"), false,
                    selected is not null && !selected.Locked)) DeleteSelectedObject();
            if (ImGui.MenuItem(UiText.Get("取消选择"), enabled: selected is not null)) _selectedSceneObjectId = null;
            ImGui.Separator();
            if (ImGui.BeginMenu(UiText.Get("设置")))
            {
                if (ImGui.MenuItem(UiText.Get("编辑器设置"))) OpenSettings(0);
                if (ImGui.MenuItem(UiText.Get("项目设置"), enabled: _project is not null)) OpenSettings(1);
                if (ImGui.MenuItem(UiText.Get("快捷键方案"))) OpenSettings(0, 2, "editor.input.shortcuts");
                ImGui.Separator();
                if (ImGui.MenuItem(UiText.Get("快速画面设置")))
                {
                    _showRenderConfig = true;
                    _requestedInspectorTab = 1;
                }
                ImGui.EndMenu();
            }
            if (ImGui.BeginMenu(UiText.Get("主题")))
            {
                foreach (var themeName in EditorPalette.ThemeNames)
                {
                    if (!ImGui.MenuItem(EditorPalette.ThemeLabel(themeName), null, _editorSettings.Theme == themeName)) continue;
                    _editorSettings.Theme = themeName;
                    EditorPalette.ApplyTheme(themeName);
                    ApplyImGuiStyle();
                    SaveEditorSettings();
                }

                ImGui.Separator();
                if (ImGui.MenuItem(UiText.Get("主题管理"))) OpenSettings(_project is null ? 0 : 1, _project is null ? 4 : 4, "editor.appearance.theme");
                ImGui.EndMenu();
            }
            ImGui.EndMenu();
        }

        //对象菜单只放“往场景里放东西”，与工具菜单的“怎么改体素”分开，
        //避免建模时在工具菜单里翻找新建入口
        if (ImGui.BeginMenu(UiText.Get("对象")))
        {
            if (ImGui.MenuItem(UiText.Get("新建体素模型"), null, false, _project is not null)) CreateVoxelModel();
            DrawGeometryMenu(null);
            ImGui.Separator();
            ImGui.TextDisabled(UiText.Get("灯光"));
            if (ImGui.MenuItem(UiText.Get("添加点光源"), enabled: _project is not null)) CreateLightObject(LightShape.Point);
            if (ImGui.MenuItem(UiText.Get("添加聚光灯"), enabled: _project is not null)) CreateLightObject(LightShape.Spot);
            if (ImGui.MenuItem(UiText.Get("添加方向光"), enabled: _project is not null)) CreateLightObject(LightShape.Directional);
            if (ImGui.MenuItem(UiText.Get("添加面积灯"), enabled: _project is not null)) CreateLightObject(LightShape.Area);
            ImGui.Separator();
            var createParent = _sceneDocument?.Objects.FirstOrDefault(item => item.Id == _selectedSceneObjectId);
            if (ImGui.BeginMenu(UiText.Get("创建子对象"), createParent is not null))
            {
                DrawHierarchyCreateMenu(createParent!);
                ImGui.EndMenu();
            }
            ImGui.EndMenu();
        }

        //工具菜单只保留动作：视口模式、体素编辑模式与场景校验；
        //面板可见性统一归窗口菜单，避免同一功能在两处重复出现
        if (ImGui.BeginMenu(UiText.Get("工具")))
        {
            ImGui.TextDisabled(UiText.Get("视口工具"));
            if (ImGui.MenuItem(UiText.Get("相机"), null, _activeTool == EditorTool.Camera)) _activeTool = EditorTool.Camera;
            if (ImGui.MenuItem(UiText.Get("选择"), null, _activeTool == EditorTool.Pick)) _activeTool = EditorTool.Pick;
            ImGui.Separator();
            ImGui.TextDisabled(UiText.Get("体素编辑工具"));
            var toolBindings = _editorSettings.ActiveScheme().Bindings;
            foreach (var (id, label, tool) in DrawingTools)
                if (ImGui.MenuItem(UiText.Get(label), toolBindings.GetValueOrDefault(id), _activeTool == tool,
                        _voxelEditTargetId is not null)) SelectDrawingTool(tool);
            ImGui.Separator();
            if (ImGui.MenuItem(UiText.Get("阵列填充"), enabled: _project is not null)) _showArrayWindow = true;
            if (ImGui.MenuItem(UiText.Get("验证当前场景"), enabled: _project is not null)) ValidateCurrentScene();
            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu(UiText.Get("插件")))
        {
            if (ImGui.MenuItem(UiText.Get("插件管理"))) OpenPluginManagerWindow();
            if (ImGui.MenuItem(UiText.Get("脚本运行器"))) OpenScriptRunnerWindow();
            ImGui.Separator();
            if (ImGui.MenuItem(UiText.Get("安装插件包"))) _pendingActions.Enqueue(InstallPluginPackageFromMenu);
            if (ImGui.MenuItem(UiText.Get("打包插件目录"))) _pendingActions.Enqueue(PackPluginFromMenu);
            var diagnostics = _project is null ? Array.Empty<ProjectPluginDiagnostic>() : PluginManager.Diagnose(_project);
            if (_project is { } pluginProject && ImGui.BeginMenu(UiText.Get("管理项目插件")))
            {
                var enabled = PluginManager.ListEnabled(pluginProject).ToHashSet(StringComparer.Ordinal);
                var installed = PluginManager.ListInstalled();
                foreach (var package in installed)
                {
                    var isEnabled = enabled.Contains(package.Id);
                    var displayName = string.IsNullOrWhiteSpace(package.Name) ? package.Id : package.Source == "builtin" ? UiText.Get(package.Name) : package.Name;
                    if (ImGui.MenuItem($"{displayName}  {package.Version}##plugin:{package.Id}", null, isEnabled))
                        _pendingActions.Enqueue(() => SetProjectPluginFromMenu(pluginProject, package.Id, !isEnabled));
                }
                foreach (var missing in diagnostics.Where(item => !item.Installed))
                {
                    if (ImGui.MenuItem(UiText.Format($"禁用缺失插件：{missing.PluginId}")))
                        _pendingActions.Enqueue(() => SetProjectPluginFromMenu(pluginProject, missing.PluginId, false));
                }
                ImGui.EndMenu();
            }
            if (_pluginRuntime is not null && ImGui.BeginMenu(UiText.Get("启动状态")))
            {
                if (_pluginRuntime.ActivationStatus.Count == 0) ImGui.TextDisabled(UiText.Get("没有已启用的插件"));
                foreach (var (id, status) in _pluginRuntime.ActivationStatus.OrderBy(item => item.Key, StringComparer.Ordinal))
                {
                    //菜单项文字直接带出状态，菜单栏不使用悬停提示
                    ImGui.MenuItem($"{id}：{status}", null, false, false);
                }
                ImGui.EndMenu();
            }
            var missingCount = diagnostics.Count(item => !item.Installed);
            if (missingCount > 0)
            {
                ImGui.TextColored(new Vector4(1F, .65F, .25F, 1F), UiText.Format($"缺失插件：{missingCount}"));
                ImGui.Separator();
            }
            var panels = _pluginRuntime?.Panels ?? [];
            if (panels.Count == 0) ImGui.MenuItem(UiText.Get("暂无已启用插件面板"), enabled: false);
            foreach (var panel in panels)
            {
                var visible = _visiblePluginPanels.Contains(panel.Id);
                if (ImGui.MenuItem(PluginLabel(panel.PluginId, panel.Name), null, ref visible))
                {
                    if (visible) _visiblePluginPanels.Add(panel.Id);
                    else _visiblePluginPanels.Remove(panel.Id);
                }
            }
            var commands = _pluginRuntime?.Commands ?? [];
            if (commands.Count > 0) ImGui.Separator();
            foreach (var command in commands)
            {
                if (ImGui.MenuItem(PluginLabel(command.PluginId, command.Name))) _pendingActions.Enqueue(() => ExecutePluginCommand(command.Id));
            }
            ImGui.EndMenu();
        }

        if (_openWindowMenuRequested) { ImGui.OpenPopup(UiText.Get("窗口")); _openWindowMenuRequested = false; }
        if (ImGui.BeginMenu(UiText.Get("窗口")))
        {
            if (ImGui.BeginMenu(UiText.Get("常规")))
            {
                if (ImGui.MenuItem(UiText.Get("场景"), "F1")) { _showSceneWindow = true; _requestedCenterTab = 0; ImGui.SetWindowFocus(UiText.Get("场景##场景窗口")); }
                if (ImGui.MenuItem(UiText.Get("层级"))) { _showHierarchy = true; ImGui.SetWindowFocus(UiText.Get("层级##层级面板")); }
                if (ImGui.MenuItem(UiText.Get("检查器"))) { _showInspector = true; _requestedInspectorTab = 0; }
                if (ImGui.MenuItem(UiText.Get("调色盘"))) { _showModelingTools = true; _showPaletteWindow = true; _focusModelingTools = true; }
                if (ImGui.MenuItem(UiText.Get("项目资产"))) { _showProjectAssets = true; ImGui.SetWindowFocus(UiText.Get("项目资产##资源浏览器")); }
                ImGui.EndMenu();
            }
            if (ImGui.BeginMenu(UiText.Get("渲染")))
            {
                if (ImGui.MenuItem(UiText.Get("渲染"), "F2")) { _showRenderWindow = true; _requestedCenterTab = 1; ImGui.SetWindowFocus(UiText.Get("渲染##渲染窗口")); }
                if (ImGui.MenuItem(UiText.Get("渲染配置"))) { _showRenderConfig = true; _requestedInspectorTab = 1; }
                if (ImGui.MenuItem(UiText.Get("环境配置"))) OpenEnvironmentWindow();
                if (ImGui.MenuItem(UiText.Get("探针体积"))) _showProbeVolumeWindow = true;
                if (ImGui.MenuItem(UiText.Get("动画"))) _showAnimationWindow = true;
                if (ImGui.MenuItem(UiText.Get("时间轴"))) _showTimelineWindow = true;
                ImGui.EndMenu();
            }
            if (ImGui.BeginMenu(UiText.Get("工具")))
            {
                if (ImGui.MenuItem(UiText.Get("生成器"))) { _showGeneratorPanel = true; ImGui.SetWindowFocus(UiText.Get("生成器##生成器面板")); }
                if (ImGui.MenuItem(UiText.Get("体素度量"), null, ref _showVoxelMeasurements)) _measurementRefreshSeconds = 1F;
                if (ImGui.MenuItem(UiText.Get("性能分析器"), null, ref _showPerformanceAnalyzer))
                {
                    _analysisAllocatedBytes = 0;
                    _analysisRefreshSeconds = 0;
                }
                ImGui.EndMenu();
            }
            ImGui.Separator();
            DrawLayoutMenu();
            ImGui.EndMenu();
        }

        if (ImGui.BeginMenu(UiText.Get("帮助")))
        {
            if (ImGui.MenuItem(UiText.Get("教学文档"))) OpenGuide(0);
            ImGui.Separator();
            if (ImGui.MenuItem(UiText.Get("快捷键方案"))) OpenSettings(0, 2, "editor.input.shortcuts");
            ImGui.Separator();
            if (ImGui.MenuItem(UiText.Get("关于 MVoxel"))) _openAbout = true;
            ImGui.EndMenu();
        }

        ImGui.EndMainMenuBar();
    }

    private bool _openAbout;
    private nint _bannerTexture;

    public void DrawBrandBanner(float width)
    {
        if (_bannerTexture == 0 && _imguiRenderer is not null &&
            AppBranding.TryLoadPngPixels(Path.Combine(AppContext.BaseDirectory, "Editor", "Brand", "MVoxelBanner.png"),
                out var pixels, out var w, out var h))
            _bannerTexture = _imguiRenderer.RegisterTexture(pixels, w, h);
        if (_bannerTexture != 0) ImGui.Image(_bannerTexture, new Vector2(width, width * 420F / 1920F));
        else ImGui.TextUnformatted("MVoxel");
    }

    private object RequestAbout()
    {
        _openAbout = true;
        return new { queued = true };
    }

    private void DrawAboutDialog()
    {
        var title = UiText.Get("关于 MVoxel");
        if (_openAbout)
        {
            _openAbout = false;
            ImGui.OpenPopup(title);
        }
        ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(.09F, .17F, .26F, 1));
        ImGui.PushStyleColor(ImGuiCol.TitleBgActive, new Vector4(.055F, .105F, .18F, 1));
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(.95F, .97F, 1, 1));
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, new Vector4(.68F, .79F, .9F, 1));
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.14F, .35F, .55F, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(.18F, .46F, .69F, 1));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(.1F, .26F, .44F, 1));
        if (!CenteredModal.Begin(title, ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.PopStyleColor(7);
            return;
        }
        var version = $"MVoxel v{AppVersion.Current}";
        var gpu = _pipeline?.DeviceName ?? _vulkan?.DeviceName ?? UiText.Get("未知");
        var runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
        var platform = $"Windows {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} · {runtime}";
        var width = Math.Min(ImGui.GetFontSize() * 36, ImGui.GetIO().DisplaySize.X * .85F);
        DrawBrandBanner(width);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.Spacing();
        ImGui.TextColored(new Vector4(.46F, .84F, 1, 1), UiText.Get("用小方块，创造大世界"));
        ImGui.SameLine(width + ImGui.GetStyle().WindowPadding.X - ImGui.CalcTextSize(version).X);
        ImGui.TextUnformatted(version);
        ImGui.Separator();
        ImGui.Spacing();
        ImGui.TextWrapped($"Vulkan · {gpu}");
        ImGui.TextWrapped(platform);
        ImGui.Spacing();
        ImGui.TextColored(new Vector4(.46F, .84F, 1, 1), UiText.Get("贡献者"));
        ImGui.TextUnformatted("Loneime · clear_shallow");
        ImGui.Spacing();
        ImGui.TextDisabled("Copyright (c) 2026 Maxyjof · MIT License");
        ImGui.PopTextWrapPos();
        ImGui.Separator();
        if (ImGui.Button(UiText.Get("复制版本信息")))
        {
            ImGui.SetClipboardText($"{version}\nVulkan · {gpu}\n{platform}");
            SetStatus(UiText.Get("版本信息已复制"));
        }
        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("关闭")) || ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        ImGui.PopStyleColor(7);
    }

    private static string PluginLabel(string id, string text) =>
        id is "com.mvoxel.mcp" or "com.mvoxel.lua-sample" ? UiText.Get(text) : text;

    private void DrawDockspace()
    {
        var display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(new Vector2(0F, WorkspaceTop), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(display.X, Math.Max(1F, display.Y - WorkspaceTop - StatusHeight)), ImGuiCond.Always);
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoBringToFrontOnFocus |
                    ImGuiWindowFlags.NoNavFocus | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings;
        ImGui.Begin("##MVoxelDockspaceHost", flags);
        ImGui.DockSpace(MainDockspaceId, Vector2.Zero,
            ImGuiDockNodeFlags.PassthruCentralNode | NoDockNodeWindowMenuButton);
        ImGui.End();
    }

    private void DrawHierarchy()
    {
        var display = ImGui.GetIO().DisplaySize;
        var layout = GetLayoutMetrics(display);
        if (!_showHierarchy) return;
        SetPanelDefaults(new Vector2(0F, WorkspaceTop + 1F), new Vector2(layout.LeftWidth, layout.MainHeight));

        if (!ImGui.Begin(UiText.Get("层级##层级面板"), PanelWindowFlags))
        {
            // 折叠后 Begin 返回 false，但标题栏按钮仍要显示，否则折叠面板既不能关也不能开菜单
            if (ImGui.IsWindowCollapsed()) DrawPanelWindowMenu(() => _showHierarchy = false);
            ImGui.End();
            return;
        }

        RegisterWindowGroup("hierarchy", () => _showHierarchy = false);
        DrawPanelWindowMenu(() => _showHierarchy = false);
        DrawHierarchyContent();
        ImGui.End();
    }

    private void DrawHierarchyContent()
    {
        DrawVoxelAssetStageBar();
        ImGui.TextColored(ToColor(EditorPalette.Text), UiText.Get("层级"));
        ImGui.SameLine();
        ImGui.TextDisabled(_project is null ? UiText.Get("未打开项目") : ActiveEditingName);
        ImGui.SetNextItemWidth(-1F);
        ImGui.InputTextWithHint("##层级搜索", UiText.Get("搜索对象"), ref _hierarchySearch, 128, ImGuiInputTextFlags.AutoSelectAll);
        ImGui.Separator();
        if (_project is null)
        {
            ImGui.TextWrapped(UiText.Get("未打开项目"));
        }
        else
        {
            var objects = _sceneDocument?.Objects ?? new List<SceneObject>();
            if (_revealHierarchySelection is not null) ImGui.SetNextItemOpen(true, ImGuiCond.Always);
            if (ImGui.TreeNodeEx($"{(_sceneDocumentDirty ? "*" : "")}{ActiveEditingName}###ActiveScene", ImGuiTreeNodeFlags.DefaultOpen))
            {
                if (objects.Count == 0)
                {
                    if (ImGui.Button(UiText.Get("创建第一个体素模型"), new Vector2(-1F, ImGui.GetFrameHeight()))) CreateVoxelModel();
                }
                else
                {
                    var roots = objects.Where(item => item.ParentId is null && MatchesHierarchySearch(item, objects)).ToArray();
                    foreach (var sceneObject in roots)
                    {
                        DrawSceneObjectNode(sceneObject, objects);
                    }
                }

                ImGui.TreePop();
            }
        }

        if (_project is not null && ImGui.IsWindowHovered() &&
            ImGui.IsMouseClicked(ImGuiMouseButton.Right) && !ImGui.IsAnyItemHovered())
            ImGui.OpenPopup("##HierarchyBlankMenu");
        if (ImGui.BeginPopup("##HierarchyBlankMenu"))
        {
            DrawHierarchyCreateMenu(null);
            ImGui.EndPopup();
        }
    }

    private bool MatchesHierarchySearch(SceneObject sceneObject, IReadOnlyList<SceneObject> objects)
    {
        var searchMatched = string.IsNullOrWhiteSpace(_hierarchySearch) ||
            sceneObject.Name.Contains(_hierarchySearch.Trim(), StringComparison.CurrentCultureIgnoreCase);
        if (searchMatched)
            return true;
        return objects.Where(item => item.ParentId == sceneObject.Id)
            .Any(child => MatchesHierarchySearch(child, objects));
    }

    /// <summary>
    /// 绘制层级中的对象节点及其子对象
    /// </summary>
    /// <param name="sceneObject">当前对象</param>
    /// <param name="objects">场景对象列表</param>
    private void DrawSceneObjectNode(SceneObject sceneObject, IReadOnlyList<SceneObject> objects)
    {
        var children = objects.Where(item => item.ParentId == sceneObject.Id).ToArray();
        var nodeFlags = children.Length == 0
            ? ImGuiTreeNodeFlags.Leaf | ImGuiTreeNodeFlags.NoTreePushOnOpen
            : ImGuiTreeNodeFlags.None;
        if (IsInSceneSelection(sceneObject.Id))
        {
            nodeFlags |= ImGuiTreeNodeFlags.Selected;
        }

        if (_revealHierarchySelection is { } revealId && sceneObject.Id != revealId)
        {
            var current = objects.FirstOrDefault(item => item.Id == revealId);
            var visited = new HashSet<StableId>();
            while (current?.ParentId is { } parentId && visited.Add(parentId))
            {
                if (parentId == sceneObject.Id) { ImGui.SetNextItemOpen(true, ImGuiCond.Always); break; }
                current = objects.FirstOrDefault(item => item.Id == parentId);
            }
        }
        var glyphSize = ImGui.GetFontSize();
        var indent = new string(' ', (int)Math.Ceiling(glyphSize * 1.45F / Math.Max(1, ImGui.CalcTextSize(" ").X)));
        var nodeId = $"{indent}{sceneObject.Name}###SceneObject_{sceneObject.Id}";
        var transparentHeader = Color.FromArgb(0, EditorPalette.PanelHeader);
        ImGui.PushStyleColor(ImGuiCol.Header, ToColor(transparentHeader));
        ImGui.PushStyleColor(ImGuiCol.HeaderHovered, ToColor(transparentHeader));
        ImGui.PushStyleColor(ImGuiCol.HeaderActive, ToColor(transparentHeader));
        var hidden = !IsSceneObjectVisible(sceneObject) || !_sceneDocument!.IsLayerVisible(sceneObject.LayerIndex);
        if (hidden) ImGui.PushStyleColor(ImGuiCol.Text, ToColor(EditorPalette.MutedText));
        var expanded = ImGui.TreeNodeEx(nodeId, nodeFlags);
        if (hidden) ImGui.PopStyleColor();
        ImGui.PopStyleColor(3);
        const float iconWidth = HierarchyRowIconSize;
        const float iconGap = 2F;
        var rowMin = ImGui.GetItemRectMin();
        var rowMax = ImGui.GetItemRectMax();
        // 行高取文本行高与图标高度的较大者，文字和图标按同一个垂直中心对齐
        var textCenterY = (rowMin.Y + rowMax.Y) * 0.5F;
        var rowHeight = MathF.Max(rowMax.Y - rowMin.Y, iconWidth + 1F);
        var rowTop = textCenterY - rowHeight * 0.5F;
        if (_revealHierarchySelection == sceneObject.Id)
        {
            ImGui.SetScrollHereY(0.5F);
            _revealHierarchySelection = null;
        }
        var rowClicked = ImGui.IsItemClicked();
        var treeCursor = ImGui.GetCursorScreenPos();
        var rightEdge = ImGui.GetWindowPos().X + ImGui.GetWindowWidth() - ImGui.GetStyle().WindowPadding.X -
                        (ImGui.GetScrollMaxY() > 0F ? ImGui.GetStyle().ScrollbarSize : 0F) - ImGui.GetScrollX();
        var minimumIconStart = rowMin.X + ImGui.GetTreeNodeToLabelSpacing() + ImGui.CalcTextSize(indent).X + ImGui.CalcTextSize(sceneObject.Name).X + ImGui.GetStyle().ItemSpacing.X;
        var iconsStart = Math.Max(minimumIconStart, rightEdge - iconWidth * 2F - iconGap);
        var rowWidth = Math.Max(1F, iconsStart + iconWidth * 2F + iconGap - rowMin.X);
        ImGui.SetCursorScreenPos(new Vector2(rowMin.X, rowTop));
        var rowSelectableClicked = ImGui.InvisibleButton($"##SceneObjectRow_{sceneObject.Id}",
            new Vector2(Math.Max(1F, rowWidth - 48F), rowHeight));
        var rowSelectableHovered = ImGui.IsItemHovered();
        ImGui.SetCursorScreenPos(treeCursor);

        var fullRowMax = new Vector2(rowMin.X + rowWidth, rowTop + rowHeight);
        // 几何命中不含遮挡：浮动窗口盖住层级时，行不应该显示悬停底色，也不该被双击聚焦
        var rowHovered = ImGui.IsWindowHovered() &&
                         (rowSelectableHovered || ImGui.IsMouseHoveringRect(new Vector2(rowMin.X, rowTop), fullRowMax));
        // Unity 的 Hierarchy 会把多选里的每一行都标出来，主对象用更实的底色区分
        var inSelection = IsInSceneSelection(sceneObject.Id);
        if (rowHovered || inSelection)
        {
            var drawList = ImGui.GetWindowDrawList();
            var rowColor = IsPrimarySceneSelection(sceneObject.Id)
                ? Color.FromArgb(65, EditorPalette.Accent)
                : inSelection ? Color.FromArgb(42, EditorPalette.Accent)
                    : Color.FromArgb(42, EditorPalette.AccentSoft);
            drawList.AddRectFilled(new Vector2(rowMin.X, rowTop), fullRowMax,
                ToPackedColor(rowColor), 2F);
        }

        var glyphCenter = new Vector2(rowMin.X + ImGui.GetTreeNodeToLabelSpacing() + glyphSize * .5F, textCenterY);
        DrawGlyph(HierarchyGlyph(sceneObject), glyphCenter, glyphSize,
            ToPackedColor(hidden ? EditorPalette.MutedText : inSelection ? EditorPalette.Text : EditorPalette.Accent));
        if (inSelection)
            ImGui.GetWindowDrawList().AddRectFilled(new Vector2(rowMin.X,rowTop),
                new Vector2(rowMin.X + glyphSize * .2F, rowTop + rowHeight), ToPackedColor(EditorPalette.Accent));
        var rowDoubleClicked = ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) && rowHovered &&
                               ImGui.GetIO().MousePos.X < iconsStart;
        ImGui.SetCursorScreenPos(new Vector2(iconsStart, textCenterY - iconWidth * 0.5F));
        var visibilityClicked = DrawHierarchyIconButton($"##Visibility_{sceneObject.Id}", UiText.Get("显示对象"), UiText.Get("隐藏对象"),
            sceneObject.Visible, DrawVisibilityIcon, iconWidth);
        if (visibilityClicked)
        {
            sceneObject.Visible = !sceneObject.Visible;
            MarkSceneDocumentDirty();
            _pipeline?.ResetAccumulation();
            _accumulationSignature = string.Empty;
        }

        ImGui.SameLine(0F, iconGap);
        var modelObject = sceneObject.Components.Any(SceneComponentTypes.IsVoxelModel);
        var selectableClicked = DrawHierarchyIconButton($"##Selectable_{sceneObject.Id}",
            UiText.Get("锁定场景选择"), UiText.Get("解锁场景选择"),
            !sceneObject.Locked, DrawLockIcon, iconWidth);
        if (selectableClicked)
        {
            ToggleSceneObjectLock(sceneObject);
        }

        // 自己按时间判定双击：不依赖 ImGui 的双击状态，避免它被其他控件或失焦事件重置
        var selfDoubleClicked = false;
        if ((rowClicked || rowSelectableClicked) && !visibilityClicked && !selectableClicked)
        {
            var now = ImGui.GetTime();
            selfDoubleClicked = _hierarchyLastClickId == sceneObject.Id &&
                                now - _hierarchyLastClickTime <= 0.35;
            _hierarchyLastClickId = sceneObject.Id;
            _hierarchyLastClickTime = selfDoubleClicked ? double.NegativeInfinity : now;
        }

        if ((rowClicked || rowSelectableClicked) && !visibilityClicked && !selectableClicked &&
            true)
        {
            UnlockSceneSelectionForHierarchy(sceneObject.Id);
            _selectedSceneObjectId = sceneObject.Id;
            _selectedVoxel = null;
            if (_voxelEditTargetId != sceneObject.Id) { _activeTool = EditorTool.Pick; _voxelEditTargetId = null; }
        }

        // 不依赖 TreeNodeEx/InvisibleButton 哪一个拿到本次点击：双击判定只看
        // 当前行的实际悬停区域，避免树节点展开状态或 ImGui last-item 状态吞掉聚焦。
        if ((rowDoubleClicked || selfDoubleClicked) && !visibilityClicked && !selectableClicked &&
            true)
        {
            UnlockSceneSelectionForHierarchy(sceneObject.Id);
            _selectedSceneObjectId = sceneObject.Id;
            _selectedVoxel = null;
            if (_voxelEditTargetId != sceneObject.Id) { _activeTool = EditorTool.Pick; _voxelEditTargetId = null; }
            FocusHierarchyObject(sceneObject);
        }

        if (rowHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            UnlockSceneSelectionForHierarchy(sceneObject.Id);
            _selectedSceneObjectId = sceneObject.Id;
            ImGui.OpenPopup($"##SceneObjectRowMenu_{sceneObject.Id}");
        }
        if (ImGui.BeginPopup($"##SceneObjectRowMenu_{sceneObject.Id}"))
        {
            _selectedSceneObjectId = sceneObject.Id;
            if (_voxelEditTargetId != sceneObject.Id) { _activeTool = EditorTool.Pick; _voxelEditTargetId = null; }
            DrawSceneObjectContextMenu(sceneObject);
            ImGui.EndPopup();
        }

        if (children.Length > 0 && expanded)
        {
            foreach (var child in children)
            {
                if (MatchesHierarchySearch(child, objects)) DrawSceneObjectNode(child, objects);
            }

            ImGui.TreePop();
        }
    }

    /// <summary>
    /// 绘制层级对象的状态图标按钮
    /// </summary>
    /// <param name="id">按钮 ID</param>
    /// <param name="enabledTip">启用状态提示</param>
    /// <param name="disabledTip">禁用状态提示</param>
    /// <param name="active">当前是否启用</param>
    /// <param name="drawIcon">图标绘制回调</param>
    /// <returns>按钮是否被点击</returns>
    private static bool DrawHierarchyIconButton(string id, string enabledTip, string disabledTip, bool active,
        Action<ImDrawListPtr, Vector2, Vector2, uint, bool> drawIcon, float size = 20F)
    {
        var clicked = ImGui.InvisibleButton(id, new Vector2(size, size));
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        if (ImGui.IsItemHovered())
        {
            drawList.AddRectFilled(min, max, ToPackedColor(EditorPalette.PanelHeader), 3F);
            ImGui.SetTooltip(active ? enabledTip : disabledTip);
        }

        drawIcon(drawList, min, max, ToPackedColor(active ? EditorPalette.Text : EditorPalette.MutedText), active);
        return clicked;
    }

    /// <summary>
    /// 绘制显示状态眼睛图标
    /// </summary>
    /// <param name="drawList">目标绘制列表</param>
    /// <param name="min">图标左上角</param>
    /// <param name="max">图标右下角</param>
    /// <param name="color">图标颜色</param>
    /// <param name="active">当前是否显示</param>
    private static void DrawVisibilityIcon(ImDrawListPtr drawList, Vector2 min, Vector2 max, uint color, bool active)
    {
        var center = (min + max) * 0.5F;
        var halfWidth = Math.Max(4F, (max.X - min.X) * 0.32F);
        var halfHeight = Math.Max(3F, (max.Y - min.Y) * 0.22F);
        drawList.AddBezierCubic(center + new Vector2(-halfWidth, 0F),
            center + new Vector2(-halfWidth * 0.35F, -halfHeight),
            center + new Vector2(halfWidth * 0.35F, -halfHeight),
            center + new Vector2(halfWidth, 0F), color, 1.4F);
        drawList.AddBezierCubic(center + new Vector2(halfWidth, 0F),
            center + new Vector2(halfWidth * 0.35F, halfHeight),
            center + new Vector2(-halfWidth * 0.35F, halfHeight),
            center + new Vector2(-halfWidth, 0F), color, 1.4F);
        drawList.AddCircleFilled(center, 2.2F, color, 12);
        if (!active)
        {
            drawList.AddLine(min + new Vector2(3F, 3F), max - new Vector2(3F, 3F), color, 1.8F);
        }
    }

    /// <summary>
    /// 绘制对象锁定状态图标。active 表示对象当前允许选中，因此绘制开锁；
    /// inactive 表示对象已锁定，因此绘制闭锁。图标只表达锁定语义，不再使用准星。
    /// </summary>
    /// <param name="drawList">目标绘制列表</param>
    /// <param name="min">图标左上角</param>
    /// <param name="max">图标右下角</param>
    /// <param name="color">图标颜色</param>
    /// <param name="active">当前是否允许选中</param>
    private static void DrawLockIcon(ImDrawListPtr drawList, Vector2 min, Vector2 max, uint color, bool active)
    {
        var center = (min + max) * 0.5F - new Vector2(0F, 2F);
        var size = Math.Min(max.X - min.X, max.Y - min.Y);
        var bodyWidth = Math.Max(8F, size * .56F);
        var bodyHeight = Math.Max(6F, size * .38F);
        var bodyMin = new Vector2(center.X - bodyWidth * .5F, center.Y + size * .08F);
        var bodyMax = new Vector2(bodyMin.X + bodyWidth, bodyMin.Y + bodyHeight);
        drawList.AddRect(bodyMin, bodyMax, color, 2F, ImDrawFlags.None, 1.6F);

        var shackleLeft = bodyMin.X + bodyWidth * .2F;
        var shackleRight = bodyMin.X + bodyWidth * .8F;
        var shackleTop = bodyMin.Y - size * .32F;
        var shackleBottom = bodyMin.Y + 1F;
        if (active)
        {
            // 开锁状态：右侧锁环打开并向右偏移，仍保持“锁”的形状。
            var openRight = shackleRight + size * .18F;
            drawList.AddBezierCubic(new Vector2(shackleLeft, shackleBottom),
                new Vector2(shackleLeft, shackleTop), new Vector2(shackleRight, shackleTop),
                new Vector2(openRight, shackleTop + size * .12F), color, 1.6F);
            drawList.AddLine(new Vector2(openRight, shackleTop + size * .12F),
                new Vector2(openRight, bodyMin.Y - size * .02F), color, 1.6F);
        }
        else
        {
            drawList.AddBezierCubic(new Vector2(shackleLeft, shackleBottom),
                new Vector2(shackleLeft, shackleTop), new Vector2(shackleRight, shackleTop),
                new Vector2(shackleRight, shackleBottom), color, 1.6F);
        }

        var keyhole = new Vector2(center.X, bodyMin.Y + bodyHeight * .43F);
        drawList.AddCircleFilled(keyhole, Math.Max(1.2F, size * .07F), color, 8);
        drawList.AddLine(keyhole + new Vector2(0F, size * .06F),
            keyhole + new Vector2(0F, size * .18F), color, 1.4F);
    }

    private void DrawCenter()
    {
        var display = ImGui.GetIO().DisplaySize;
        var layout = GetLayoutMetrics(display);
        // 面板被三点菜单关闭后不再提交窗口；位置和焦点设置必须留在各自的分支里，
        // 否则 SetNextWindow* 会落到下一个实际提交的窗口上。
        if (_showSceneWindow)
        {
            SetPanelDefaults(new Vector2(layout.LeftWidth, WorkspaceTop + 1F), new Vector2(layout.CenterWidth, layout.MainHeight));
            if (_requestedCenterTab == 0) ImGui.SetNextWindowFocus();
            if (ImGui.Begin(UiText.Get("场景##场景窗口"), PanelWindowFlags))
            {
                RegisterWindowGroup("scene", () => _showSceneWindow = false);
                DrawPanelWindowMenu(() => _showSceneWindow = false);
                _centerTab = 0;
                if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows)) _focusedCenterTab = 0;
                DrawSceneView();
            }
            else if (ImGui.IsWindowCollapsed())
            {
                DrawPanelWindowMenu(() => _showSceneWindow = false);
            }
            ImGui.End();
        }
        else
        {
            // 场景窗口被关闭时清掉半途的框选，重新打开后不会接着上一次的拖拽状态
            _objectBoxSelecting = false;
        }

        if (_showRenderWindow)
        {
            SetPanelDefaults(new Vector2(layout.LeftWidth, WorkspaceTop + 1F), new Vector2(layout.CenterWidth, layout.MainHeight));
            if (_requestedCenterTab == 1) ImGui.SetNextWindowFocus();
            if (ImGui.Begin(UiText.Get("渲染##渲染窗口"), PanelWindowFlags))
            {
                RegisterWindowGroup("render", () => _showRenderWindow = false);
                DrawPanelWindowMenu(() => _showRenderWindow = false);
                _centerTab = 1;
                var renderViewFocused = ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows);
                if (renderViewFocused && !_renderViewWasFocused)
                {
                    _renderViewNeedsInitialRender = true;
                }
                _renderViewWasFocused = renderViewFocused;
                if (renderViewFocused) _focusedCenterTab = 1;
                DrawRenderView();
            }
            else
            {
                if (ImGui.IsWindowCollapsed()) DrawPanelWindowMenu(() => _showRenderWindow = false);
                _requestedCenterTab = null;
            }
            ImGui.End();
        }

        _requestedCenterTab = null;
    }

    private void DrawSceneView()
    {
        if (!ImGui.BeginChild("##SceneViewport", Vector2.Zero, ImGuiChildFlags.Borders))
        {
            ImGui.EndChild();
            return;
        }

        if (!_showHierarchy) DrawVoxelAssetStageBar();
        DrawSceneToolbar();
        DrawSceneSliceControls();

        var origin = ImGui.GetCursorScreenPos();
        var size = ImGui.GetContentRegionAvail();
        _lastSceneViewportSize = size;
        RecordInputViewport("scene", origin, size);
        // ImGui 的 IsMouseHoveringRect 只做几何命中，完全不考虑窗口遮挡：
        // 插件管理、脚本运行器等浮动窗口压在视口上时，场景仍会照常响应。这里补一层
        // “当前窗口是否真的被鼠标指着”的判定，鼠标被上层窗口吃掉时视口不得再接管输入。
        var sceneWindowHovered = ImGui.IsWindowHovered();
        var viewportHovered = sceneWindowHovered && ImGui.IsMouseHoveringRect(origin, origin + size);
        var drawList = ImGui.GetWindowDrawList();
        var sceneSettings = CurrentSceneRenderSettings;
        drawList.AddRectFilled(origin, origin + size, ToPackedColor(SceneBackgroundDisplayColor(_editorSettings.SceneRenderSettings)));

        var gizmoRadius = ImGui.GetFontSize() * 2.65F;
        var inset = gizmoRadius + ImGui.GetFontSize() * 0.25F;
        var gizmoCenter = origin + new Vector2(size.X - inset, inset);
        CancelFocusOnManualNavigation(origin, size, renderViewport: false);
        // 距离永远为正：旧状态或异常输入留下的负值在这里纠正
        _sceneCameraDistance = ClampSceneDistance(_sceneCameraDistance);
        AdvanceSceneCameraFocus(ImGui.GetIO().DeltaTime);
        var gizmoHovered = HandleSceneNavigation(origin, size, gizmoCenter, gizmoRadius,
            allowMouseCapture: true, ViewportCaptureTarget.Scene);
        var camera = GetSceneCamera();
        var floatingToolSize = Math.Max(28F, ImGui.GetFrameHeight() * 1.25F);
        // 模式按钮行在视口上沿之上（与右侧工具栏同行），命中区要同时覆盖那一行和竖排工具列
        var floatingRowTop = SceneGizmoRowTop(origin, floatingToolSize);
        var floatingRowMax = new Vector2(floatingRowTop.X + GizmoModeRowWidth(floatingToolSize),
            floatingRowTop.Y + floatingToolSize);
        // 浮动工具区同样要先确认视口窗口真的被指着，否则被窗口盖住时还会画出悬停高亮
        var floatingToolsHovered = sceneWindowHovered &&
            (ImGui.IsMouseHoveringRect(origin + new Vector2(8F, 10F),
                 origin + new Vector2(8F + floatingToolSize, 10F + 5F * (floatingToolSize + 3F))) ||
             ImGui.IsMouseHoveringRect(floatingRowTop, floatingRowMax));
        // 下拉面板展开时，面板区域也算在工具区内，避免点击穿透到场景
        if (_gizmoPanel != GizmoPanelKind.None && sceneWindowHovered &&
            ImGui.IsMouseHoveringRect(_gizmoPanelMinimum, _gizmoPanelMaximum)) floatingToolsHovered = true;
        _colorSampleSceneOrigin = origin;
        _colorSampleSceneSize = size;
        var gizmoInput = !_screenColorSampling && HandleSceneGizmoInput(origin, size, camera, gizmoHovered || floatingToolsHovered);
        MVoxelLog.SetRuntimeContext(
            UiText.Format($"场景视图，视口={size.X:0}x{size.Y:0}，相机位置=({camera.Position.X:0.000},{camera.Position.Y:0.000},{camera.Position.Z:0.000})，") +
            UiText.Format($"距离={_sceneCameraDistance:0.000}，体素={_world.OccupiedVoxelCount}"));

        // 辅助图层与模型内容是两个独立系统。空场景仍必须显示网格，
        // 否则用户无法判断原点、比例和编辑位置。

        // 场景窗口使用 GPU 绘制基础体素几何和无限解析网格，不启用路径追踪、Bloom、AO。
        // GPU 不可用时保留 CPU 兼容预览；坐标轴和编辑反馈仍由编辑器绘制层负责。
        var showVoxelWorld = IsVoxelWorldVisible();
        var gpuRendered = TryRenderGpuSceneView(drawList, origin, size, camera,
            showGeometry: showVoxelWorld && _project is not null);
        if (gpuRendered)
        {
            _sceneStartup.Clear(_imguiRenderer);
            _sceneFallbackSeconds = 0F;
            _sceneGpuRenderedAtMs = Environment.TickCount64;
        }

        if (!gpuRendered)
        {
            _sceneFallbackSeconds += MathF.Max(0F, ImGui.GetIO().DeltaTime);
            // 显卡路径持续失败时记录一次原因：不记录的话只会看到“半透明 CPU 预览”，
            // 日志里却没有任何线索，无法定位是哪一步没能走显卡
            if (_gpuState.Scene.State is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed &&
                _sceneFallbackSeconds >= 3F && Environment.TickCount64 - _sceneFallbackLogAtMs > 5000)
            {
                _sceneFallbackLogAtMs = Environment.TickCount64;
                var pipeline = _scenePipeline;
                var pipelineState = pipeline is null ? UiText.Get("无管线")
                    : pipeline.IsInitializing ? UiText.Get("初始化中")
                    : pipeline.IsAvailable ? UiText.Get("可用") : UiText.Get("不可用");
                MVoxelLog.Warn($"场景窗口持续使用 CPU 预览：显卡禁用={_gpuRenderingDisabled}，" +
                    UiText.Format($"场景管线={pipelineState}，状态={_pipelineStatus}"));
            }
            // 显卡管线初始化或单帧失败时先保留上一帧的画面，避免在显卡画面与 CPU 预览之间闪烁；
            // 但旧画面不会跟随相机，超过短暂宽限就切到实时 CPU 预览，否则网格和视角会一直冻住。
            var keepStaleFrame = _sceneFallbackSeconds < StaleFrameGraceSeconds;
            drawList.PushClipRect(origin, origin + size, true);
            var cachedScenePipeline = _scenePipeline;
            // 显卡管线还在后台创建时，CPU回退没有深度缓冲，画家算法会把内部面画到前面，
            // 看起来像整栋房子半透明。初始化窗口内只显示网格与提示，等显卡首帧成功再显示体素
            var scenePhase = _gpuState.Scene.State;
            var gpuStarting = scenePhase is GpuPipelineState.Compiling or GpuPipelineState.PreparingWorkset;
            var showCpuVoxelPreview = !_sceneWorksetPreparing && !gpuStarting;
            if (keepStaleFrame && cachedScenePipeline is not null &&
                cachedScenePipeline.DisplayTextureId != IntPtr.Zero)
            {
                DrawPipelineImage(drawList, cachedScenePipeline, origin, size);
            }
            else
            {
                // GPU 网格按真实深度与体素比较；CPU 没有深度缓冲，用相机相对地面的位置决定叠放顺序：
                // 相机在地面上方时网格先画（被模型遮住），在地面下方时网格位于模型前方，必须后画
                var gridBehindModel = camera.Position.Y >= 0F;
                if (gridBehindModel && _showGrid) SceneGrid.Draw(drawList, origin, size, camera, _sceneCameraDistance);
                if (showVoxelWorld && _project is not null && showCpuVoxelPreview)
                    DrawVoxelWorldPreview(drawList, origin, size, camera, ShowVoxelSurfaceGrid,
                        GetSceneInspectionWorld(GetRenderWorld(uint.MaxValue, sceneVisibility: true)));
                if (!gridBehindModel && _showGrid) SceneGrid.Draw(drawList, origin, size, camera, _sceneCameraDistance);
                if (!showCpuVoxelPreview)
                {
                    if (showVoxelWorld && _project is not null && gpuStarting)
                        _sceneStartup.Draw(_imguiRenderer, drawList, GetSceneInspectionWorld(
                            GetRenderWorld(uint.MaxValue, sceneVisibility: true)), camera, origin, size);
                    var text = scenePhase == GpuPipelineState.PreparingWorkset || _sceneWorksetPreparing
                        ? UiText.Get("正在准备显卡工作集…")
                        : UiText.Format($"正在创建显卡管线 · {_sceneStartup.Seconds} 秒");
                    var padding = ImGui.GetStyle().FramePadding;
                    var labelSize = ImGui.CalcTextSize(text) + padding * 2F;
                    var label = origin + new Vector2(Math.Max(0F, (size.X - labelSize.X) / 2F),
                        Math.Max(0F, size.Y - labelSize.Y - ImGui.GetFontSize()));
                    drawList.AddRectFilled(label, label + labelSize, ToPackedColor(Color.FromArgb(210, 22, 28, 36)), padding.Y);
                    drawList.AddText(label + padding, ToPackedColor(Color.White), text);
                }
                else if (showVoxelWorld)
                {
                    // 显示CPU预览来源：手动选择或显卡异常回退
                    var source = CurrentSceneRenderSettings.Backend == RenderBackend.Cpu
                        ? UiText.Get("CPU预览（手动选择）")
                        : _gpuState.DeviceState != GpuDeviceState.Ready
                            ? UiText.Get("CPU预览（显卡不可用）")
                            : scenePhase is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed
                                ? UiText.Get("CPU预览（显卡回退）")
                                : string.Empty;
                    if (source.Length > 0)
                    {
                        var sourceSize = ImGui.CalcTextSize(source);
                        drawList.AddText(origin + new Vector2(12F, size.Y - sourceSize.Y - 8F),
                            ToPackedColor(EditorPalette.MutedText), source);
                    }
                }
            }

            drawList.PopClipRect();
        }

        // 三个模式按钮行位于视口上沿之上（与右侧工具栏同行），裁剪区要向上扩到那一行
        var floatingClipTop = Math.Min(origin.Y,
            SceneGizmoRowTop(origin, Math.Max(28F, ImGui.GetFrameHeight() * 1.25F)).Y);
        drawList.PushClipRect(new Vector2(origin.X, floatingClipTop), origin + size, true);
        if (_liveBrush is { Remote: false } && viewportHovered && !gizmoHovered && !floatingToolsHovered)
            ContinueLiveBrush(ImGui.GetIO().MousePos, origin, size, camera);
        // 工具模式不再挡住场景输入：否则切到移动/旋转/缩放后点别的对象选不中
        var allowVoxelInput = !_screenColorSampling && _project is not null && (_pulling || _toolDragAnchor is not null || (!gizmoHovered && !floatingToolsHovered && !gizmoInput)) &&
            (showVoxelWorld || GetVoxelWorldObject() is null);
        if (allowVoxelInput)
        {
            // 框选与变换模式解耦：选中对象后 SyncToolModeWithSelection 会切回上次的变换工具，
            // 若仍要求 SceneGizmoMode.Select，框选会在第一次选中对象后再也触发不了。
            // 只要没命中 gizmo / 浮动工具，选择与相机工具下拖空白都能框选；单击未拖动仍走体素拾取。
            var boxSelectAllowed = _activeTool is EditorTool.Pick or EditorTool.Camera &&
                                   !IsVoxelSelectionEditing(GetSelectedSceneObject());
            if (boxSelectAllowed && HandleObjectBoxSelection(origin, size, camera)) { }
            else
            {
                // 中途切工具或进入范围盒编辑时，别把半途的框选状态留到下次回到选择工具
                if (!boxSelectAllowed) _objectBoxSelecting = false;
                // 自动化模拟笔画要用与真实鼠标完全相同的视口矩形和相机
                _lastVoxelViewportOrigin = origin;
                _lastVoxelViewportSize = size;
                HandleVoxelToolInput(origin, size, camera);
            }

            // 场景里双击对象时聚焦到它：先由单击选中，再按双击触发聚焦
            if (_voxelEditTargetId is null && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) &&
                viewportHovered &&
                GetSelectedSceneObject() is { } doubleClicked &&
                TryGetObjectScreenRect(doubleClicked, origin, size, camera, out var objectMinimum,
                    out var objectMaximum) &&
                ImGui.GetIO().MousePos.X >= objectMinimum.X && ImGui.GetIO().MousePos.X <= objectMaximum.X &&
                ImGui.GetIO().MousePos.Y >= objectMinimum.Y && ImGui.GetIO().MousePos.Y <= objectMaximum.Y)
                FocusHierarchyObject(doubleClicked);
        }
        else if (_project is null && !gizmoHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
                 viewportHovered)
        {
            RequestWelcomeWindow();
        }

        if (_liveBrush is { } stroke)
        {
            drawList.PushClipRect(origin, origin + size, true);
            DrawPreviewSurfaces(drawList, origin, size, camera, ShowVoxelSurfaceGrid, stroke.Faces.Values);
            drawList.PopClipRect();
        }
        if (allowVoxelInput)
        {
            DrawVoxelBrushPreview(drawList, origin, size, camera);
            DrawTileLayerGizmo(drawList, origin, size, camera);
        }

        // ImGui 绘制列表没有场景深度，轴线在体素图像之后提交并按体素射线裁剪遮挡段
        DrawSceneWorldAxes(drawList, origin, size, camera);
        DrawSceneGizmos(drawList, origin, size, camera);

        // 工具列在场景辅助线之后提交，避免轴线穿过图标。
        DrawSceneFloatingTools(drawList, origin, size);
        DrawOrientationGizmo(drawList, gizmoCenter, gizmoRadius, camera, gizmoHovered);
        if (_showSceneStatistics) DrawSceneStatistics(drawList, origin);
        if (_sceneMouseCaptured && _capturedViewport == ViewportCaptureTarget.Scene)
        {
            DrawSceneCrosshair(drawList, origin + size * 0.5F);
        }
        // 下拉面板必须最后绘制：性能信息面板是用原始绘制命令提交的，若先提交面板，
        // 它会盖住面板文字。放到这里保证面板背景与文字都在最上层
        DrawGizmoPanelOverlay();

        drawList.PopClipRect();
        ImGui.EndChild();
    }

    /// <summary>
    /// 将场景配置中的线性背景色转换为 ImGui 使用的显示色
    /// </summary>
    /// <param name="settings">场景画面配置</param>
    /// <returns>显示色</returns>
    private static Color SceneBackgroundDisplayColor(RenderSettings settings)
    {
        var color = ToSrgbVector(settings.SceneBackgroundColor);
        return Color.FromArgb(
            255,
            Math.Clamp((int)MathF.Round(color.X * 255F), 0, 255),
            Math.Clamp((int)MathF.Round(color.Y * 255F), 0, 255),
            Math.Clamp((int)MathF.Round(color.Z * 255F), 0, 255));
    }

    private SceneCamera GetSceneCamera()
    {
        if (_freeFlyActive) return GetFreeFlyCamera();
        var target = new Vector3(_scenePan.X, _sceneFreeMoveHeight, _scenePan.Y);
        var direction = new Vector3(
            MathF.Cos(_sceneOrbitPitch) * MathF.Sin(_sceneOrbitYaw),
            MathF.Sin(_sceneOrbitPitch),
            MathF.Cos(_sceneOrbitPitch) * MathF.Cos(_sceneOrbitYaw));
        var position = target + direction * ClampSceneDistance(_sceneCameraDistance);
        var forward = -direction;
        // 俯视和仰视时前向与世界 Y 轴平行，直接由偏航角求右向，避免离开极点时画面跳转。
        var right = new Vector3(MathF.Cos(_sceneOrbitYaw), 0F, -MathF.Sin(_sceneOrbitYaw));
        var up = Vector3.Normalize(Vector3.Cross(right, forward));
        return new SceneCamera(position, target, forward, right, up)
        {
            // 近裁剪面跟随距离收缩，缩到极近时画面不会被整个裁掉
            // 近裁剪随时间距离缩小，穿进模型内部时仍能看到体素而不是整屏被裁掉
            NearClip = MathF.Max(0.0001F, MathF.Min(_sceneNearClip, _sceneCameraDistance * 0.25F)),
            FarClip = _sceneFarClip,
            FieldOfViewDegrees = _sceneFieldOfView,
            Orthographic = _sceneOrthographic,
        };
    }

    /// <summary>场景工具栏按钮高度：随字体与 DPI 增长，避免高缩放下文字被裁切</summary>
    private static float SceneToolbarButtonHeight => MathF.Max(24F, ImGui.GetFrameHeight() * 1.25F);

    /// <summary>场景工具栏按钮宽度：容纳最长按钮文字并随 DPI 增长</summary>
    private static float SceneToolbarButtonWidth
    {
        get
        {
            var text = ImGui.CalcTextSize(UiText.Get("切面查看")).X + ImGui.GetStyle().FramePadding.X * 2F + ImGui.GetFontSize() * 1.65F;
            return MathF.Max(82F, text);
        }
    }

    /// <summary>场景窗口顶部工具栏：切面、相机、信息依次靠右，统一按钮尺寸与状态色。</summary>
    private void DrawSceneToolbar()
    {
        var buttonHeight = SceneToolbarButtonHeight;
        var spacing = ImGui.GetStyle().ItemSpacing.X;
        var left = ImGui.GetCursorPosX();
        var available = ImGui.GetContentRegionAvail().X;
        // 四个按钮必须放进同一行：窗口很窄时按可用宽度收缩，避免挤出视口
        var buttonWidth = MathF.Min(SceneToolbarButtonWidth,
            MathF.Max(56F, (available - spacing * 3F) / 4F));
        // 记下这一行的屏幕位置，左上角三个模式按钮要对齐到同一行
        _sceneToolbarRowTop = ImGui.GetCursorScreenPos();
        _sceneToolbarRowHeight = buttonHeight;
        ImGui.SetCursorPosX(left + Math.Max(0F, available - buttonWidth * 4F - spacing * 3F));

        if (SceneToolbarButton(UiText.Get("图层##SceneLayers"), ImGui.IsPopupOpen("##SceneLayersPopup"),
                buttonWidth, buttonHeight))
            ImGui.OpenPopup("##SceneLayersPopup");
        if (ImGui.BeginPopup("##SceneLayersPopup"))
        {
            DrawSceneLayers();
            ImGui.EndPopup();
        }
        ImGui.SameLine(0F, spacing);

        if (SceneToolbarButton(UiText.Get("切面查看##SceneSlice"), _sceneSliceEnabled, buttonWidth, buttonHeight))
        {
            _sceneSliceEnabled = !_sceneSliceEnabled;
            _sceneSliceWorld = null;
        }

        ImGui.SameLine(0F, spacing);
        if (SceneToolbarButton(UiText.Get("相机##SceneCameraButton"), ImGui.IsPopupOpen("##SceneCameraPopup"),
                buttonWidth, buttonHeight))
            ImGui.OpenPopup("##SceneCameraPopup");

        ImGui.SameLine(0F, spacing);
        if (SceneToolbarButton(UiText.Get("信息##SceneInformation"), _showSceneStatistics, buttonWidth, buttonHeight))
            _showSceneStatistics = !_showSceneStatistics;

        DrawSceneCameraPopup();
    }

    private bool DrawSceneFloatingTools(ImDrawListPtr draw, Vector2 origin, Vector2 size)
    {
        var saved = ImGui.GetCursorScreenPos();
        // 与右侧工具栏共用同一高度，横向按钮行才能与工具栏严丝合缝地对齐
        var buttonSize = SceneToolbarButtonHeight;
        // 三个模式按钮与右侧工具栏同一行、纵向居中；竖排工具列仍贴在视口左上角
        var top = SceneGizmoRowTop(origin, buttonSize);
        var hovered = false;
        hovered |= DrawGizmoModeRow(top, buttonSize);
        // 面板按浮层绘制，不推动竖排工具列
        var columnTop = origin + new Vector2(8F, 10F);
        for (var i = 0; i < 5; i++)
        {
            var position = columnTop + new Vector2(0F, i * (buttonSize + 3F));
            ImGui.SetCursorScreenPos(position);
            ImGui.PushID(i);
            var scaleLocked = i == (int)SceneGizmoMode.Scale && IsCurveScaleToolLocked();
            var clicked = ImGui.InvisibleButton("##场景工具", new Vector2(buttonSize)) && !scaleLocked;
            if (clicked)
            {
                var mode = (SceneGizmoMode)i;
                // Unity 行为：切回选择工具就取消选中；切到变换工具则记住它，之后选中对象自动用这个工具
                if (mode == SceneGizmoMode.Select && _selectedSceneObjectId is not null)
                {
                    _selectedSceneObjectId = null;
                    _voxelEditTargetId = null;
                }

                ApplySceneGizmoMode(mode);
            }
            var over = ImGui.IsItemHovered(); hovered |= over;
            var color = ToPackedColor(scaleLocked ? EditorPalette.Window :
                i == (int)_sceneGizmoMode ? EditorPalette.AccentSoft :
                over ? EditorPalette.PanelHeader : EditorPalette.Window);
            draw.AddRectFilled(position, position + new Vector2(buttonSize), color, 5F);
            draw.AddRect(position, position + new Vector2(buttonSize), ToPackedColor(EditorPalette.Border), 5F);
            var c = position + new Vector2(buttonSize * .5F);
            var ink = ToPackedColor(EditorPalette.Text);
            DrawSceneToolIcon(draw, i, c, buttonSize, scaleLocked ? AlphaColor(ink, .35F) : ink);
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.DelayNormal))
            {
                var (label, command) = (SceneGizmoMode)i switch
                {
                    SceneGizmoMode.Select => ("选择工具", "gizmo.select"),
                    SceneGizmoMode.Move => ("移动工具", "gizmo.move"),
                    SceneGizmoMode.Rotate => ("旋转工具", "gizmo.rotate"),
                    SceneGizmoMode.Scale => ("缩放工具", "gizmo.scale"),
                    _ => ("综合变换", "gizmo.universal")
                };
                ImGui.SetTooltip(scaleLocked ? UiText.Get("曲线手柄无法缩放") : ShortcutLabel(UiText.Get(label), command));
            }
            ImGui.PopID();
        }
        ImGui.SetCursorScreenPos(saved);
        return hovered;
    }

    /// <summary>
    /// 工具列上方的横向小按钮：Gizmo 显示空间切换与移动吸附设置
    /// </summary>
    /// <param name="top">横向行的左上角屏幕坐标</param>
    /// <param name="size">按钮基准尺寸</param>
    /// <returns>是否悬停在这行按钮上</returns>
    /// <summary>工具行当前展开的面板</summary>
    private enum GizmoPanelKind { None, Space, Pivot, Snap }

    private GizmoPanelKind _gizmoPanel;
    private Vector2 _gizmoPanelMinimum;
    private Vector2 _gizmoPanelMaximum;
    private Vector2 _gizmoRowMinimum;
    private Vector2 _gizmoRowMaximum;
    private Vector2 _gizmoPanelAnchor;
    // 场景窗口右侧工具栏所在行的屏幕位置，用于把左侧三个模式按钮对齐到同一行
    private Vector2 _sceneToolbarRowTop;
    private float _sceneToolbarRowHeight;

    /// <summary>
    /// 三个模式按钮所在行的左上角：纵向中心与场景窗口右侧工具栏那一行对齐
    /// </summary>
    /// <param name="origin">视口左上角屏幕坐标</param>
    /// <param name="buttonSize">按钮基准尺寸</param>
    /// <returns>行的左上角屏幕坐标</returns>
    private Vector2 SceneGizmoRowTop(Vector2 origin, float buttonSize)
    {
        if (_sceneToolbarRowHeight <= 0F) return origin + new Vector2(8F, 10F);
        var centerY = _sceneToolbarRowTop.Y + _sceneToolbarRowHeight * 0.5F;
        return new Vector2(origin.X + 8F, centerY - buttonSize * 0.5F);
    }

    /// <summary>
    /// 三个模式按钮行的总宽度，与 <see cref="DrawGizmoModeRow"/> 的逐按钮宽度保持一致
    /// </summary>
    /// <param name="size">按钮基准尺寸</param>
    /// <returns>整行宽度</returns>
    private float GizmoModeRowWidth(float size)
    {
        var spaceWidth = Math.Max(size * 1.7F,
            ImGui.CalcTextSize(_editorSettings.GizmoLocalSpace ? UiText.Get("局部") : UiText.Get("全局")).X + 26F);
        var pivotWidth = Math.Max(size * 1.7F,
            ImGui.CalcTextSize(_editorSettings.GizmoPivotCenter ? UiText.Get("中心") : UiText.Get("枢轴")).X + 26F);
        var snapWidth = Math.Max(size * 1.5F, ImGui.CalcTextSize(UiText.Get("吸附")).X + 26F);
        return spaceWidth + pivotWidth + snapWidth + 8F;
    }

    private bool DrawGizmoModeRow(Vector2 top, float size)
    {
        var hovered = false;
        var spaceText = _editorSettings.GizmoLocalSpace ? UiText.Get("局部") : UiText.Get("全局");
        var spaceWidth = Math.Max(size * 1.7F, ImGui.CalcTextSize(spaceText).X + 26F);
        var spaceMinimum = top;
        DrawGizmoRowButton("##GizmoSpaceToggle", top, new Vector2(spaceWidth, size), spaceText, ref hovered,
            _gizmoPanel == GizmoPanelKind.Space,
            () => _gizmoPanel = _gizmoPanel == GizmoPanelKind.Space ? GizmoPanelKind.None : GizmoPanelKind.Space);

        var pivotText = _editorSettings.GizmoPivotCenter ? UiText.Get("中心") : UiText.Get("枢轴");
        var pivotWidth = Math.Max(size * 1.7F, ImGui.CalcTextSize(pivotText).X + 26F);
        var pivotTop = top + new Vector2(spaceWidth + 4F, 0F);
        DrawGizmoRowButton("##GizmoPivotToggle", pivotTop, new Vector2(pivotWidth, size), pivotText, ref hovered,
            _gizmoPanel == GizmoPanelKind.Pivot,
            () => _gizmoPanel = _gizmoPanel == GizmoPanelKind.Pivot ? GizmoPanelKind.None : GizmoPanelKind.Pivot);

        var snapText = UiText.Get("吸附");
        var snapWidth = Math.Max(size * 1.5F, ImGui.CalcTextSize(snapText).X + 26F);
        var snapTop = top + new Vector2(spaceWidth + pivotWidth + 8F, 0F);
        DrawGizmoRowButton("##GizmoSnapToggle", snapTop, new Vector2(snapWidth, size), snapText, ref hovered,
            _gizmoPanel == GizmoPanelKind.Snap,
            () => _gizmoPanel = _gizmoPanel == GizmoPanelKind.Snap ? GizmoPanelKind.None : GizmoPanelKind.Snap);

        _gizmoRowMinimum = top;
        _gizmoRowMaximum = new Vector2(snapTop.X + snapWidth, top.Y + size);

        // 面板锚点先记下，等竖排工具列画完再画面板，保证面板盖在上面不穿模
        _gizmoPanelAnchor = new Vector2(
            _gizmoPanel switch
            {
                GizmoPanelKind.Space => spaceMinimum.X,
                GizmoPanelKind.Pivot => pivotTop.X,
                _ => snapTop.X,
            },
            top.Y + size + 4F);
        return hovered;
    }

    /// <summary>
    /// 在竖排工具列之后绘制下拉面板，保证面板位于最上层
    /// </summary>
    private void DrawGizmoPanelOverlay()
    {
        if (_gizmoPanel == GizmoPanelKind.None) return;
        var panelWidth = _gizmoPanel == GizmoPanelKind.Snap ? 330F : 150F;
        var panelTop = _gizmoPanelAnchor;
        if (panelTop.X + panelWidth > ImGui.GetWindowPos().X + ImGui.GetWindowWidth())
            panelTop.X = ImGui.GetWindowPos().X + ImGui.GetWindowWidth() - panelWidth - 8F;
        ImGui.SetCursorScreenPos(panelTop);
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ToColor(EditorPalette.Window));
        if (ImGui.BeginChild("##GizmoToolPanel", new Vector2(panelWidth, 0F),
                ImGuiChildFlags.AutoResizeY | ImGuiChildFlags.Borders))
        {
            switch (_gizmoPanel)
            {
                case GizmoPanelKind.Space:
                    DrawGizmoSpacePanel();
                    break;
                case GizmoPanelKind.Pivot:
                    DrawGizmoPivotPanel();
                    break;
                case GizmoPanelKind.Snap:
                    DrawGizmoSnapPanel();
                    break;
            }
        }

        ImGui.EndChild();
        _gizmoPanelMinimum = ImGui.GetItemRectMin();
        _gizmoPanelMaximum = ImGui.GetItemRectMax();
        ImGui.PopStyleColor();
        var mouse = ImGui.GetIO().MousePos;
        var outsidePanel = mouse.X < _gizmoPanelMinimum.X || mouse.X > _gizmoPanelMaximum.X ||
                           mouse.Y < _gizmoPanelMinimum.Y || mouse.Y > _gizmoPanelMaximum.Y;
        var outsideRow = mouse.X < _gizmoRowMinimum.X || mouse.X > _gizmoRowMaximum.X ||
                         mouse.Y < _gizmoRowMinimum.Y || mouse.Y > _gizmoRowMaximum.Y;
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && outsidePanel && outsideRow) _gizmoPanel = GizmoPanelKind.None;
    }

    private void DrawGizmoSpacePanel()
    {
        var local = _editorSettings.GizmoLocalSpace;
        if (ImGui.RadioButton(UiText.Get("全局##GizmoSpaceGlobal"), !local)) _editorSettings.GizmoLocalSpace = false;
        if (ImGui.RadioButton(UiText.Get("局部##GizmoSpaceLocal"), local)) _editorSettings.GizmoLocalSpace = true;
    }

    private void DrawGizmoPivotPanel()
    {
        var center = _editorSettings.GizmoPivotCenter;
        if (ImGui.RadioButton(UiText.Get("枢轴##GizmoPivotObject"), !center)) _editorSettings.GizmoPivotCenter = false;
        if (ImGui.RadioButton(UiText.Get("中心##GizmoPivotCenter"), center)) _editorSettings.GizmoPivotCenter = true;
    }

    /// <summary>吸附面板：移动、旋转、缩放各一组 XYZ，X 左侧是联动锁定</summary>
    private void DrawGizmoSnapPanel()
    {
        DrawGizmoSnapRow(UiText.Get("移动"), "##SnapMove",
            ref _editorSettings.MoveSnapLinked,
            ref _editorSettings.MoveSnapX, ref _editorSettings.MoveSnapY, ref _editorSettings.MoveSnapZ,
            .05F, .05F, 64F);
        DrawGizmoSnapRow(UiText.Get("旋转"), "##SnapRotate",
            ref _editorSettings.RotationSnapLinked,
            ref _editorSettings.RotationSnapX, ref _editorSettings.RotationSnapY, ref _editorSettings.RotationSnapZ,
            1F, 1F, 180F);
        DrawGizmoSnapRow(UiText.Get("缩放"), "##SnapScale",
            ref _editorSettings.ScaleSnapLinked,
            ref _editorSettings.ScaleSnapX, ref _editorSettings.ScaleSnapY, ref _editorSettings.ScaleSnapZ,
            .01F, .01F, 8F);
        ImGui.TextDisabled(UiText.Get("锁定后改一轴，其余两轴按同一比例缩放"));
    }

    /// <summary>一组吸附步长：锁定 + X/Y/Z，紧凑排列</summary>
    private static void DrawGizmoSnapRow(string title, string id, ref bool linked, ref float x, ref float y,
        ref float z, float speed, float minimum, float maximum)
    {
        ImGui.PushID(id);
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(title);
        ImGui.SameLine(0F, 6F);
        DrawChainToggle(ref linked);
        var values = new[] { x, y, z };
        var previous = values.ToArray();
        var changed = -1;
        for (var axis = 0; axis < 3; axis++)
        {
            ImGui.SameLine(0F, 4F);
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(axis switch { 0 => "X", 1 => "Y", _ => "Z" });
            ImGui.SameLine(0F, 2F);
            ImGui.SetNextItemWidth(52F);
            var label = axis switch { 0 => "##SnapX", 1 => "##SnapY", _ => "##SnapZ" };
            if (ImGui.DragFloat(label, ref values[axis], speed, minimum, maximum, "%.2f")) changed = axis;
        }

        if (changed >= 0)
        {
            var value = Math.Clamp(values[changed], minimum, maximum);
            if (linked)
            {
                var ratio = value / MathF.Max(.0001F, previous[changed]);
                for (var axis = 0; axis < 3; axis++)
                    if (axis != changed) values[axis] = Math.Clamp(previous[axis] * ratio, minimum, maximum);
            }

            values[changed] = value;
            x = values[0];
            y = values[1];
            z = values[2];
        }

        ImGui.PopID();
    }

    /// <summary>横向行里的一个小按钮，点击后执行回调；右侧画一个小三角表示可展开</summary>
    private void DrawGizmoRowButton(string id, Vector2 position, Vector2 size, string label, ref bool hovered,
        bool active, Action onClick)
    {
        ImGui.SetCursorScreenPos(position);
        ImGui.PushID(id);
        if (ImGui.InvisibleButton(id, size)) onClick();
        var over = ImGui.IsItemHovered();
        hovered |= over;
        var draw = ImGui.GetWindowDrawList();
        var minimum = ImGui.GetItemRectMin();
        var fill = active ? EditorPalette.AccentSoft : over ? EditorPalette.PanelHeader : EditorPalette.Window;
        draw.AddRectFilled(minimum, minimum + size, ToPackedColor(fill), 5F);
        draw.AddRect(minimum, minimum + size, ToPackedColor(active ? EditorPalette.Accent : EditorPalette.Border), 5F);
        var textSize = ImGui.CalcTextSize(label);
        draw.AddText(minimum + new Vector2(8F, (size.Y - textSize.Y) * .5F),
            ToPackedColor(EditorPalette.Text), label);
        // 用绘制的小三角代替字体里的箭头字符，避免像素字体缺字形显示成问号
        var arrow = new Vector2(minimum.X + size.X - 10F, minimum.Y + size.Y * .5F);
        draw.AddTriangleFilled(arrow + new Vector2(-3F, -2F), arrow + new Vector2(3F, -2F), arrow + new Vector2(0F, 3F),
            ToPackedColor(EditorPalette.MutedText));
        ImGui.PopID();
    }

    /// <summary>使用方向箭头、旋转箭头和缩放手柄区分变换工具。</summary>
    private static void DrawSceneToolIcon(ImDrawListPtr draw, int tool, Vector2 center, float buttonSize, uint color)
    {
        var unit = buttonSize / 28F;
        Vector2 P(float x, float y) => center + new Vector2(x * unit, y * unit);
        var line = Math.Max(1.4F, 1.6F * unit);
        if (tool == 0)
        {
            draw.AddTriangle(P(-5F, -8F), P(-5F, 6F), P(5F, 2F), color, line);
            return;
        }
        // 在 24 单位画布上绘制，圆头和圆角与按钮尺寸同步缩放。
        var u = buttonSize / 24F;
        var stroke = 1.7F * u;
        Vector2 At(float x, float y) => center + new Vector2(x, y) * u;
        void Segment(float x, float y, float a, float b)
        {
            var start = At(x, y);
            var end = At(a, b);
            draw.AddLine(start, end, color, stroke);
            draw.AddCircleFilled(start, stroke / 2, color, 8);
            draw.AddCircleFilled(end, stroke / 2, color, 8);
        }

        switch ((SceneGizmoMode)tool)
        {
            case SceneGizmoMode.Move:
                // 镂空箭头在小尺寸下仍能留出中心十字。
                Segment(-8, 0, 8, 0);
                Segment(0, -8, 0, 8);
                for (var sign = -1; sign <= 1; sign += 2)
                {
                    Segment(sign * 8, 0, sign * 5.5F, -2.5F);
                    Segment(sign * 8, 0, sign * 5.5F, 2.5F);
                    Segment(0, sign * 8, -2.5F, sign * 5.5F);
                    Segment(0, sign * 8, 2.5F, sign * 5.5F);
                }
                break;
            case SceneGizmoMode.Rotate:
                draw.PathArcTo(center, u * 7, .12F * MathF.PI, 1.86F * MathF.PI, 32);
                draw.PathStroke(color, ImDrawFlags.None, stroke);
                Segment(6.5F, -3, 6.5F, -7.5F);
                Segment(6.5F, -3, 2, -3);
                draw.AddCircleFilled(center, 1.45F * u, color, 12);
                break;
            case SceneGizmoMode.Scale:
                // 固定左下角，沿对角线向右上扩展。
                Segment(-7, -1, -7, 7);
                Segment(-7, 7, 1, 7);
                Segment(-7, -1, 1, -1);
                Segment(1, -1, 1, 7);
                Segment(1, -1, 7, -7);
                Segment(2, -7, 7, -7);
                Segment(7, -7, 7, -2);
                break;
            case SceneGizmoMode.All:
                // 以同一枢轴连接移动箭头、旋转弧和缩放手柄。
                draw.PathArcTo(center, 6 * u, .9F * MathF.PI, 1.39F * MathF.PI, 12);
                draw.PathStroke(color, ImDrawFlags.None, stroke);
                Segment(0, 0, 0, -6);
                Segment(0, 0, 6, 0);
                Segment(0, 0, -5, 5);
                draw.AddTriangleFilled(At(0, -9), At(-2.6F, -5), At(2.6F, -5), color);
                draw.AddTriangleFilled(At(9, 0), At(5, -2.6F), At(5, 2.6F), color);
                draw.AddRectFilled(At(-8, 3.5F), At(-3.5F, 8), color, u);
                break;
        }
    }

    private static bool SceneToolbarButton(string label, bool active, float width, float height)
    {
        var parts = label.Split("##", 2);
        var kind = parts[^1] switch
        {
            "SceneLayers" => Glyph.Layers, "SceneSlice" => Glyph.Slice,
            "SceneCameraButton" => Glyph.Camera, "RenderExport" => Glyph.Export, _ => Glyph.Info
        };
        var font = ImGui.GetFontSize();
        var textWidth = ImGui.CalcTextSize(parts[0]).X;
        var iconOnly = width < textWidth + font * 1.9F;
        ImGui.PushStyleColor(ImGuiCol.Button, ToColor(active ? EditorPalette.AccentSoft : EditorPalette.Input));
        var clicked = ImGui.Button("##" + parts[^1], new Vector2(width, height));
        ImGui.PopStyleColor();
        var left = ImGui.GetItemRectMin();
        var center = left + new Vector2(width,height) * .5F;
        var offset = iconOnly ? 0 : (textWidth + font * .4F) * .5F;
        DrawGlyph(kind, center - new Vector2(offset,0), font,
            ImGui.GetColorU32(ToColor(active ? EditorPalette.Text : EditorPalette.Accent)));
        if (!iconOnly) ImGui.GetWindowDrawList().AddText(center + new Vector2((font*1.4F-textWidth)/2,-font/2),
            ImGui.GetColorU32(ImGuiCol.Text),parts[0]);
        else if (ImGui.IsItemHovered()) ImGui.SetTooltip(parts[0]);
        if (clicked)
        {
            // 让随后打开的弹窗贴在按钮正下方
            var minimum = ImGui.GetItemRectMin();
            var maximum = ImGui.GetItemRectMax();
            ImGui.SetNextWindowPos(new Vector2(minimum.X, maximum.Y + 2F), ImGuiCond.Always);
        }

        return clicked;
    }

    private void DrawSceneStatistics(ImDrawListPtr drawList, Vector2 origin, bool renderView = false)
    {
        var fps = MathF.Max(0F, ImGui.GetIO().Framerate);
        var milliseconds = fps > 0F ? 1000F / fps : 0F;
        var pipeline = renderView ? _pipeline : _scenePipeline;
        var gpuCells = _project is null ? 0 : pipeline?.SyncTotalCells ?? 0;
        var lines = new[]
        {
            UiText.Format($"帧率  {fps:0.0} FPS  ·  {milliseconds:0.0} ms"),
            UiText.Format($"体素  {_world.OccupiedVoxelCount:N0}  ·  GPU 工作集  {gpuCells:N0}"),
            UiText.Format($"工作集构建  {pipeline?.SyncWorksetBuildMs ?? 0:0.00} ms  ·  BVH  {pipeline?.SyncBvhBuildMs ?? 0:0.00} ms"),
            UiText.Format($"打包  {pipeline?.SyncPackMs ?? 0:0.00} ms  ·  上传  {pipeline?.SyncUploadMs ?? 0:0.00} ms（CPU 最近更新）"),
            UiText.Format($"计算派发  {pipeline?.LastDispatchCount ?? 0:N0}  ·  工作组  {pipeline?.LastWorkgroupCount ?? 0:N0}（最近提交）"),
            renderView ? UiText.Format($"渲染采样  {pipeline?.AccumulatedSamples ?? 0:N0}") : UiText.Format($"视角  {_sceneOrbitYaw * 180F / MathF.PI:0}° / {_sceneOrbitPitch * 180F / MathF.PI:0}°  ·  距离  {_sceneCameraDistance:0.0}"),
        };
        var lineHeight = ImGui.GetTextLineHeightWithSpacing();
        var width = lines.Max(line => ImGui.CalcTextSize(line).X) + 16F;
        var panelMin = origin + new Vector2(8F, 8F);
        drawList.AddRectFilled(panelMin, panelMin + new Vector2(width, lineHeight * lines.Length + 12F),
            ToPackedColor(Color.FromArgb(205, 24, 29, 36)), 4F);
        for (var index = 0; index < lines.Length; index++)
            drawList.AddText(panelMin + new Vector2(8F, 6F + lineHeight * index),
                ToPackedColor(Color.FromArgb(255, 230, 235, 241)), lines[index]);
    }

    /// <summary>
    /// 绘制场景相机的即时设置面板
    /// </summary>
    private void DrawSceneCameraPopup()
    {
        if (!ImGui.BeginPopup("##SceneCameraPopup")) return;

        ImGui.TextUnformatted(UiText.Get("场景相机"));
        ImGui.Separator();
        ImGui.SetNextItemWidth(220F);
        ImGui.SliderFloat(UiText.Get("移动速度##SceneCamera"), ref _sceneMoveSpeed, 0.1F, 500F, UiText.Get("%.1f 格/秒"));
        ImGui.SetNextItemWidth(220F);
        ImGui.SliderFloat(UiText.Get("近处裁剪##SceneCamera"), ref _sceneNearClip, 0.001F, 100F, "%.3f");
        ImGui.SetNextItemWidth(220F);
        ImGui.SliderFloat(UiText.Get("远处裁剪##SceneCamera"), ref _sceneFarClip, 100F, 10_000_000F, "%.0f");
        ImGui.SetNextItemWidth(220F);
        ImGui.SliderFloat(UiText.Get("视场角 FOV##SceneCamera"), ref _sceneFieldOfView, 20F, 120F, "%.0f°");

        _sceneMoveSpeed = Math.Clamp(_sceneMoveSpeed, 0.1F, 500F);
        _sceneNearClip = Math.Clamp(_sceneNearClip, 0.001F, 100F);
        _sceneFarClip = Math.Clamp(_sceneFarClip, Math.Max(100F, _sceneNearClip + 0.001F), 10_000_000F);
        _sceneFieldOfView = Math.Clamp(_sceneFieldOfView, 20F, 120F);

        if (ImGui.Button(UiText.Get("恢复默认##SceneCamera")))
        {
            _sceneMoveSpeed = 12F;
            _sceneNearClip = 0.05F;
            _sceneFarClip = 100000F;
            _sceneFieldOfView = 50F;
        }

        ImGui.EndPopup();
    }

    private bool HandleSceneNavigation(Vector2 origin, Vector2 size, Vector2 gizmoCenter, float gizmoRadius,
        bool allowMouseCapture, ViewportCaptureTarget captureTarget = ViewportCaptureTarget.Scene)
    {
        if (_welcomeWindow?.IsOpen == true || _projectOperation.IsRunning || _screenColorSampling || _historyConfirmation is not null)
        {
            EndSceneMouseCapture(captureTarget);
            if (captureTarget == ViewportCaptureTarget.Scene) TraceAmdSceneNavigation(false, UiText.Get("输入被阻止"));
            return false;
        }

        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        var inViewport = mouse.X >= origin.X && mouse.X <= origin.X + size.X &&
                         mouse.Y >= origin.Y && mouse.Y <= origin.Y + size.Y;
        if (inViewport)
        {
            MVoxelLog.SetRuntimeContext(
                UiText.Format($"{captureTarget} 导航输入，鼠标=({mouse.X:0.0},{mouse.Y:0.0})，增量=({io.MouseDelta.X:0.0},{io.MouseDelta.Y:0.0})，") +
                UiText.Format($"左键={ImGui.IsMouseDown(ImGuiMouseButton.Left)}，中键={ImGui.IsMouseDown(ImGuiMouseButton.Middle)}，右键={ImGui.IsMouseDown(ImGuiMouseButton.Right)}，") +
                UiText.Format($"Shift={IsShiftPressed()}，CapsLock={IsCapsLockEnabled()}，距离={_sceneCameraDistance:0.000}，视口={size.X:0}x{size.Y:0}"));
        }
        var gizmoHovered = inViewport && Vector2.Distance(mouse, gizmoCenter) <= gizmoRadius;
        if (!inViewport || !EditorInputFocused || !ImGui.IsWindowHovered())
        {
            EndSceneMouseCapture(captureTarget);
            if (captureTarget == ViewportCaptureTarget.Scene) TraceAmdSceneNavigation(false, UiText.Get("视口失焦"));
            return false;
        }

        if (_liveBrush is not null && captureTarget == ViewportCaptureTarget.Scene) return gizmoHovered;
        var capsLockMode = IsCapsLockEnabled();
        if (captureTarget == ViewportCaptureTarget.Scene)
        {
            var operation = !gizmoHovered && !capsLockMode && ImGui.IsMouseDragging(ImGuiMouseButton.Right) ? UiText.Get("旋转") :
                !gizmoHovered && ImGui.IsMouseDragging(ImGuiMouseButton.Middle) ? UiText.Get("平移") :
                MathF.Abs(io.MouseWheel) > float.Epsilon ? UiText.Get("缩放") :
                _sceneMouseCaptured && _capturedViewport == captureTarget && capsLockMode ? UiText.Get("自由移动") : "";
            TraceAmdSceneNavigation(operation.Length > 0, operation.Length > 0 ? operation : UiText.Get("空闲"));
        }
        if (allowMouseCapture && capsLockMode)
        {
            // 进入第一人称：承接当前画面位置与朝向
            if (captureTarget == ViewportCaptureTarget.Scene && !_freeFlyActive) EnterFreeFly();
            BeginSceneMouseCapture(captureTarget);
            gizmoHovered = false;
        }
        else
        {
            // 退出第一人称：环绕点放到视线前方 50 单位，画面不跳（只对场景视口生效）
            if (captureTarget == ViewportCaptureTarget.Scene && _freeFlyActive) ExitFreeFlyToOrbit();
            if (_capturedViewport == captureTarget) EndSceneMouseCapture(captureTarget);
        }

        if (_sceneMouseCaptured && _capturedViewport == captureTarget)
        {
            var camera = GetSceneCamera();
            if (captureTarget == ViewportCaptureTarget.Scene && _freeFlyActive)
            {
                // 飞行时把鼠标位置锚定在视口中心，准星与交互都从中间开始
                _freeFlyViewportCenter = origin + new Vector2(size.X * 0.5F, size.Y * 0.5F);
                if (ImGui.IsMouseDragging(ImGuiMouseButton.Middle))
                {
                    // 第一人称下的中键平移：沿相机右向量与上向量挪动位置
                    const float panScale = 0.05F;
                    var delta = camera.Right * io.MouseDelta.X * panScale - camera.Up * io.MouseDelta.Y * panScale;
                    _freeFlyPosition += delta;
                }

                UpdateFreeFlyMovement(camera, io.DeltaTime);
                return false;
            }

            if (ImGui.IsMouseDragging(ImGuiMouseButton.Middle))
            {
                var panScale = _sceneCameraDistance / Math.Max(160F, Math.Min(size.X, size.Y));
                var pan = ViewportNavigationMath.Pan(camera, io.MouseDelta, panScale);
                _scenePan += new Vector2(pan.X, pan.Z);
                _sceneFreeMoveHeight += pan.Y;
            }
            else
            {
                _sceneOrbitYaw += ViewportInputPolicy.OrbitYawDelta(io.MouseDelta.X);
                _sceneOrbitPitch = Math.Clamp(_sceneOrbitPitch + ViewportInputPolicy.OrbitPitchDelta(io.MouseDelta.Y),
                    -1.35F, 1.35F);
            }

            UpdateFreeMove(camera, io.DeltaTime);
            return false;
        }

        // 右键环绕期间也允许滚轮缩放：手一直按着右键时不会突然失去缩放
        if (ViewportInputPolicy.ShouldApplyWheelZoom(io.MouseWheel, false) && !gizmoHovered)
        {
            var continuousFactor = MathF.Exp(-io.MouseWheel * 0.2F);

            // 向光标下的体素靠拢；没有命中时退回选中对象包围盒中心
            if (io.MouseWheel > 0F && TryResolveZoomTarget(mouse, origin, size, GetSceneCamera(),
                    out var zoomTarget))
            {
                var blend = Math.Clamp((1F - continuousFactor) * 0.6F, 0F, 0.5F);
                _scenePan = new Vector2(
                    _scenePan.X + (zoomTarget.X - _scenePan.X) * blend,
                    _scenePan.Y + (zoomTarget.Z - _scenePan.Y) * blend);
                _sceneFreeMoveHeight += (zoomTarget.Y - _sceneFreeMoveHeight) * blend;
            }

            // 只推拉距离，有最小距离限制，不再改变视场角
            const float minimumDistance = MinimumOrbitDistance;
            _sceneCameraDistance = Math.Clamp(_sceneCameraDistance * continuousFactor, minimumDistance,
                1_000_000_000F);
            _sceneZoom = Math.Clamp(18F / _sceneCameraDistance, 0.00001F, 100000F);
        }

        var orbitRight = !gizmoHovered && !capsLockMode && ImGui.IsMouseDragging(ImGuiMouseButton.Right);
        if (orbitRight)
        {
            _sceneOrbitYaw += ViewportInputPolicy.OrbitYawDelta(io.MouseDelta.X);
            _sceneOrbitPitch = Math.Clamp(_sceneOrbitPitch + ViewportInputPolicy.OrbitPitchDelta(io.MouseDelta.Y),
                -MathF.PI / 2F, MathF.PI / 2F);
        }

        if (!gizmoHovered && ImGui.IsMouseDragging(ImGuiMouseButton.Middle))
        {
            var camera = GetSceneCamera();
            var panScale = _sceneCameraDistance / Math.Max(160F, Math.Min(size.X, size.Y));
            var pan = ViewportNavigationMath.Pan(camera, io.MouseDelta, panScale);
            _scenePan += new Vector2(pan.X, pan.Z);
            _sceneFreeMoveHeight += pan.Y;
        }

        if (gizmoHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            if (Vector2.Distance(mouse, gizmoCenter) <= gizmoRadius * HubRatio)
            {
                _sceneOrthographic = !_sceneOrthographic;
                SetStatus(UiText.Get(_sceneOrthographic ? "场景视图已切换到正交" : "场景视图已切换到透视"));
            }
            else
            {
                foreach (var node in OrientationNodes(gizmoCenter, gizmoRadius, GetSceneCamera()).Reverse())
                {
                    if (Vector2.Distance(mouse, node.Point) > node.Radius) continue;
                    _sceneOrbitYaw = node.Yaw;
                    _sceneOrbitPitch = node.Pitch;
                    SetStatus(UiText.Format($"已切换到 {node.Label} 视图"));
                    break;
                }
            }
        }

        return gizmoHovered;
    }

    private void BeginSceneMouseCapture(ViewportCaptureTarget target)
    {
        if (_sceneMouseCaptured && _capturedViewport == target)
        {
            return;
        }

        if (_sceneMouseCaptured)
        {
            EndSceneMouseCapture();
        }

        CursorState = OpenTkCursorState.Grabbed;
        _sceneMouseCaptured = true;
        _capturedViewport = target;
    }

    private void EndSceneMouseCapture(ViewportCaptureTarget? target = null)
    {
        if (!_sceneMouseCaptured || target is not null && _capturedViewport != target)
        {
            return;
        }

        CursorState = OpenTkCursorState.Normal;
        _sceneMouseCaptured = false;
        _capturedViewport = ViewportCaptureTarget.None;
    }

    private void UpdateFreeMove(SceneCamera camera, float deltaTime)
    {
        var movement = GetFreeMoveDelta(camera, deltaTime);
        _scenePan += new Vector2(movement.X, movement.Z);
        _sceneFreeMoveHeight += movement.Y;
    }

    /// <summary>
    /// 根据当前相机和按键状态计算自由视角位移
    /// </summary>
    /// <param name="camera">当前相机</param>
    /// <param name="deltaTime">帧间隔秒数</param>
    /// <returns>世界空间位移</returns>
    private Vector3 GetFreeMoveDelta(SceneCamera camera, float deltaTime, bool includePitch = false)
    {
        var forward = includePitch
            ? Vector3.Normalize(camera.Forward)
            : new Vector3(camera.Forward.X, 0F, camera.Forward.Z);
        if (!includePitch && forward.LengthSquared > 0.0001F)
        {
            forward = Vector3.Normalize(forward);
        }

        var right = new Vector3(camera.Right.X, 0F, camera.Right.Z);
        if (right.LengthSquared > 0.0001F)
        {
            right = Vector3.Normalize(right);
        }

        var movement = Vector3.Zero;
        if (IsVirtualKeyDown(0x57, Keys.W)) movement += forward;
        if (IsVirtualKeyDown(0x53, Keys.S)) movement -= forward;
        if (IsVirtualKeyDown(0x44, Keys.D)) movement += right;
        if (IsVirtualKeyDown(0x41, Keys.A)) movement -= right;
        if (movement.LengthSquared > 0.0001F)
        {
            movement = Vector3.Normalize(movement);
            var speed = MathF.Max(0.1F, _sceneMoveSpeed) * (IsShiftPressed() ? 4F : 1F);
            movement *= speed * MathF.Max(deltaTime, 0.001F);
        }
        else
        {
            movement = Vector3.Zero;
        }

        var verticalSpeed = MathF.Max(0.1F, _sceneMoveSpeed) * (IsShiftPressed() ? 4F : 1F);
        if (IsVirtualKeyDown(0x45, Keys.E))
        {
            movement.Y += verticalSpeed * MathF.Max(deltaTime, 0.001F);
        }

        if (IsVirtualKeyDown(0x51, Keys.Q))
        {
            movement.Y -= verticalSpeed * MathF.Max(deltaTime, 0.001F);
        }

        return movement;
    }

    /// <summary>
    /// 读取 Caps Lock 的切换状态
    /// </summary>
    /// <returns>Caps Lock 是否已开启</returns>
    private bool IsCapsLockEnabled() => !_injectingEditorInput && (GetKeyState(CapsLockVirtualKey) & 1) != 0;

    /// <summary>
    /// 判断 Shift 是否正在按下
    /// </summary>
    /// <returns>Shift 是否正在按下</returns>
    private bool IsShiftPressed() => _injectingEditorInput ? ImGui.GetIO().KeyShift :
        KeyboardState.IsKeyDown(Keys.LeftShift) || KeyboardState.IsKeyDown(Keys.RightShift) ||
        IsAsyncKeyDown(0x10);

    /// <summary>
    /// 判断指定按键是否正在按下
    /// </summary>
    /// <param name="virtualKey">Windows 虚拟键码</param>
    /// <param name="fallbackKey">OpenTK 按键值</param>
    /// <returns>按键是否正在按下</returns>
    private bool IsVirtualKeyDown(int virtualKey, Keys fallbackKey) =>
        KeyboardState.IsKeyDown(fallbackKey) || IsAsyncKeyDown(virtualKey);

    /// <summary>
    /// 读取 Windows 当前按键状态
    /// </summary>
    /// <param name="virtualKey">Windows 虚拟键码</param>
    /// <returns>按键是否正在按下</returns>
    private static bool IsAsyncKeyDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    /// <summary>
    /// 读取 Windows 键盘切换键状态
    /// </summary>
    /// <param name="virtualKey">Windows 虚拟键码</param>
    /// <returns>键的当前状态</returns>
    [DllImport("user32.dll")]
    private static extern short GetKeyState(int virtualKey);

    /// <summary>
    /// 读取 Windows 当前异步按键状态
    /// </summary>
    /// <param name="virtualKey">Windows 虚拟键码</param>
    /// <returns>按键状态位</returns>
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    private static void DrawSceneCrosshair(ImDrawListPtr drawList, Vector2 center)
    {
        var dark = ToPackedColor(Color.FromArgb(235, 10, 12, 16));
        var light = ToPackedColor(Color.FromArgb(255, 242, 246, 250));
        drawList.AddLine(center - new Vector2(10F, 0F), center + new Vector2(10F, 0F), dark, 3F);
        drawList.AddLine(center - new Vector2(0F, 10F), center + new Vector2(0F, 10F), dark, 3F);
        drawList.AddLine(center - new Vector2(8F, 0F), center + new Vector2(8F, 0F), light, 1F);
        drawList.AddLine(center - new Vector2(0F, 8F), center + new Vector2(0F, 8F), light, 1F);
    }

    private void DrawSceneWorldAxes(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        // 场景视口绘制的是按可见性/图层组成的视图世界，拖动预览还会带上位移；
        // 遮挡查询必须使用同一份世界，否则轴线会按旧位置被错误遮挡。
        // 拖动实例期间直接用已准备好的静态世界：此时组合缓存每步都被清空，
        // 再调 GetRenderWorld 会每帧重新合成整份世界，把拖动帧率拖到 40 帧附近
        _axisOcclusionWorld = _sceneGizmoGridDragObjectId is not null && _dragInstanceStaticWorld is not null
            ? GetSceneInspectionWorld(_dragInstanceStaticWorld)
            : GetSceneInspectionWorld(GetRenderWorld(uint.MaxValue, sceneVisibility: true));
        if (_axisOcclusionWorld.OccupiedVoxelCount > 0 && IsVoxelWorldVisible())
            UpdateAxisOcclusionBounds();
        var axisLength = GetInfiniteAxisLength(camera);
        DrawBidirectionalAxis(drawList, Vector3.UnitX, axisLength, origin, size, camera,
            Color.FromArgb(235, 230, 78, 84));
        DrawBidirectionalAxis(drawList, Vector3.UnitY, axisLength, origin, size, camera,
            Color.FromArgb(235, 88, 210, 132));
        DrawBidirectionalAxis(drawList, Vector3.UnitZ, axisLength, origin, size, camera,
            Color.FromArgb(235, 82, 154, 238));
    }

    /// <summary>
    /// 根据相机到世界原点的距离计算足够覆盖当前视锥的坐标轴长度
    /// </summary>
    private static float GetInfiniteAxisLength(SceneCamera camera)
    {
        var cameraDistance = MathF.Max(camera.Position.Length, camera.Target.Length);
        if (!float.IsFinite(cameraDistance)) return 1_000_000F;
        return Math.Clamp(cameraDistance * 4F + 1_024F, 1_024F, 100_000_000F);
    }

    /// <summary>
    /// 绘制穿过原点并向正负方向延伸的双向坐标轴
    /// </summary>
    private void DrawBidirectionalAxis(ImDrawListPtr drawList, Vector3 axis, float length,
        Vector2 origin, Vector2 size, SceneCamera camera, Color color)
    {
        var positive = ToPackedColor(color);
        var negative = ToPackedColor(Color.FromArgb(color.A / 2, color.R, color.G, color.B));
        DrawOcclusionAwareAxis(drawList, Vector3.Zero, axis * length, origin, size, camera, positive, 2F);
        DrawOcclusionAwareAxis(drawList, Vector3.Zero, -axis * length, origin, size, camera, negative, 2F);
    }

    private void DrawOcclusionAwareAxis(ImDrawListPtr drawList, Vector3 start, Vector3 end, Vector2 origin, Vector2 size,
        SceneCamera camera, uint color, float thickness)
    {
        if (!SceneProjection.ClipLineWithWorld(start, end, origin, size, camera,
                out var clippedStart, out var clippedEnd, out var startPoint, out var endPoint))
        {
            return;
        }

        if (_world.OccupiedVoxelCount == 0 || !IsVoxelWorldVisible())
        {
            drawList.AddLine(startPoint, endPoint, color, thickness);
            return;
        }

        var screenLength = Vector2.Distance(startPoint, endPoint);
        // 遮挡采样按屏幕长度预算，避免相机拉远后按巨大世界长度重复执行体素 DDA
        var sampleCount = Math.Clamp((int)MathF.Ceiling(screenLength / 3F), 64, 512);
        var previousWorld = clippedStart;
        var previousScreen = startPoint;
        var previousVisible = IsAxisPointVisible(clippedStart, origin, size, camera);
        for (var index = 1; index <= sampleCount; index++)
        {
            var t = index / (float)sampleCount;
            var worldPoint = Vector3.Lerp(clippedStart, clippedEnd, t);
            if (!SceneProjection.Project(worldPoint, origin, size, camera, out var screenPoint, out _))
            {
                previousVisible = false;
                continue;
            }

            var visible = IsAxisPointVisible(worldPoint, origin, size, camera);
            if (previousVisible && visible)
            {
                drawList.AddLine(previousScreen, screenPoint, color, thickness);
            }
            else if (previousVisible != visible)
            {
                var boundary = RefineAxisVisibilityTransition(previousWorld, worldPoint, previousVisible,
                    origin, size, camera);
                if (SceneProjection.Project(boundary, origin, size, camera, out var boundaryScreen, out _))
                {
                    if (previousVisible)
                    {
                        drawList.AddLine(previousScreen, boundaryScreen, color, thickness);
                    }
                    else if (visible)
                    {
                        drawList.AddLine(boundaryScreen, screenPoint, color, thickness);
                    }
                }
            }

            previousWorld = worldPoint;
            previousScreen = screenPoint;
            previousVisible = visible;
        }
    }

    /// <summary>
    /// 二分查找轴线与模型遮挡状态的切换位置
    /// </summary>
    /// <param name="from">当前采样世界点</param>
    /// <param name="to">下一个采样世界点</param>
    /// <param name="fromVisible">当前采样点是否可见</param>
    /// <param name="origin">视口左上角屏幕坐标</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <returns>遮挡状态切换附近的世界点</returns>
    private Vector3 RefineAxisVisibilityTransition(Vector3 from, Vector3 to, bool fromVisible,
        Vector2 origin, Vector2 size, SceneCamera camera)
    {
        var lower = from;
        var upper = to;
        for (var iteration = 0; iteration < 8; iteration++)
        {
            var middle = (lower + upper) / 2F;
            var middleVisible = IsAxisPointVisible(middle, origin, size, camera);
            if (middleVisible == fromVisible)
            {
                lower = middle;
            }
            else
            {
                upper = middle;
            }
        }

        return (lower + upper) / 2F;
    }

    /// <summary>
    /// 判断坐标轴采样点是否位于模型表面之前
    /// </summary>
    private bool IsAxisPointVisible(Vector3 worldPoint, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (!SceneProjection.Project(worldPoint, origin, size, camera, out var screenPoint, out _)) return false;
        var ray = SceneProjection.RayFromScreen(screenPoint, origin, size, camera);
        var start = SceneProjection.RayOrigin(screenPoint, origin, size, camera);
        var cameraPosition = new NumVector3(start.X, start.Y, start.Z);
        var direction = new NumVector3(ray.X, ray.Y, ray.Z);
        var pointDistance = Vector3.Distance(start, worldPoint);
        var near = float.IsFinite(camera.NearClip) ? Math.Max(0.001F, camera.NearClip) : SceneProjection.Near;
        if (pointDistance <= near)
        {
            return true;
        }

        // 只查询目标点之前的射线段，命中模型内部或模型后的部分不会被误判为可见
        return !VoxelDda.HasHitInBounds(_axisOcclusionWorld ?? _world, cameraPosition, direction,
            MathF.Max(pointDistance - 0.01F, near), _axisOcclusionMinimum, _axisOcclusionMaximum,
            ignoreOriginCell: true);
    }

    /// <summary>
    /// 获取当前场景中的体素模型对象
    /// </summary>
    /// <returns>体素模型对象或空值</returns>
    private SceneObject? GetVoxelWorldObject()
    {
        return _sceneDocument?.Objects.FirstOrDefault(item =>
            item.Components.Any(SceneComponentTypes.IsVoxelModel));
    }

    /// <summary>
    /// 判断对象是否贡献可渲染体素：模型组件、曲线渲染器或树生成器
    /// </summary>
    /// <param name="sceneObject">场景对象</param>
    /// <returns>存在启用的体素来源时为真</returns>
    private static bool HasVoxelSource(SceneObject sceneObject) => sceneObject.Components.Any(component =>
        component.Enabled &&
        (SceneComponentTypes.IsVoxelModel(component) || SceneComponentTypes.IsGeneratedVoxelComponent(component)));

    /// <summary>
    /// 判断体素模型对象是否允许显示
    /// </summary>
    /// <returns>允许显示时返回 true</returns>
    private bool IsVoxelWorldVisible()
    {
        var voxelObjects = _sceneDocument?.Objects.Where(HasVoxelSource).ToArray();
        var sceneObjectsById = _sceneDocument?.Objects.ToDictionary(item => item.Id);
        return voxelObjects is { Length: > 0 } && voxelObjects.Any(voxelObject =>
            voxelObject.Visible && IsSceneObjectAncestorsVisible(voxelObject, sceneObjectsById) &&
            (_sceneDocument?.IsLayerVisible(voxelObject.LayerIndex) ?? true) && HasVoxelSource(voxelObject));
    }

    private static bool IsSceneObjectAncestorsVisible(SceneObject sceneObject,
        IReadOnlyDictionary<StableId, SceneObject>? byId)
    {
        if (byId is null) return sceneObject.Visible;
        var visited = new HashSet<StableId>();
        for (SceneObject? current = sceneObject; current is not null;)
        {
            if (!current.Visible || !visited.Add(current.Id)) return false;
            current = current.ParentId is { } parent && byId.TryGetValue(parent, out var found) ? found : null;
        }
        return true;
    }

    /// <summary>
    /// 当前固定的模型编辑目标；模型的锁图标固定归属，不再禁止体素笔刷。
    /// </summary>
    private SceneObject? GetPinnedVoxelModelObject()
    {
        var objects = _sceneDocument?.Objects;
        if (objects is null) return null;
        var pinned = objects.FirstOrDefault(item => item.Id == _pinnedVoxelModelId && item.Locked &&
            item.Components.Any(SceneComponentTypes.IsVoxelModel));
        pinned ??= objects.FirstOrDefault(item => item.Id == _selectedSceneObjectId && item.Locked &&
            item.Components.Any(SceneComponentTypes.IsVoxelModel));
        return pinned ?? objects.FirstOrDefault(item => item.Locked &&
            item.Components.Any(SceneComponentTypes.IsVoxelModel));
    }

    private void UnlockSceneSelectionForHierarchy(StableId selectedId)
    {
        foreach (var item in _sceneDocument?.Objects ?? [])
            if (item.Id != selectedId && item.Locked) { item.Locked = false; MarkSceneDocumentDirty(); }
    }

    private bool IsSceneSelectionLockedAgainst(StableId id) =>
        (_sceneDocument?.Objects ?? []).Any(item => item.Locked && item.Id != id);

    private void ToggleSceneObjectLock(SceneObject sceneObject)
    {
        var locked = !sceneObject.Locked;
        if (locked)
        {
            UnlockSceneSelectionForHierarchy(sceneObject.Id);
            _selectedSceneObjectId = sceneObject.Id;
        }
        sceneObject.Locked = locked;
        MarkSceneDocumentDirty();
    }

    private static void DrawVoxelPreview(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera,
        bool showOutlines)
    {
        var samples = new[]
        {
            new PreviewVoxel(new Vector3(-1F, 0.5F, 0F), Color.FromArgb(235, 71, 163, 224)),
            new PreviewVoxel(new Vector3(0F, 0.5F, 0F), Color.FromArgb(235, 82, 194, 144)),
            new PreviewVoxel(new Vector3(1F, 0.5F, 0F), Color.FromArgb(235, 232, 104, 112)),
            new PreviewVoxel(new Vector3(0F, 1.5F, 0F), Color.FromArgb(235, 238, 181, 86)),
            new PreviewVoxel(new Vector3(0F, 0.5F, -1F), Color.FromArgb(235, 151, 115, 222)),
        };

        foreach (var voxel in samples.OrderByDescending(item => Vector3.Dot(item.Center - camera.Position, camera.Forward)))
        {
            DrawVoxelCube(drawList, voxel.Center, 1F, voxel.Color, origin, size, camera, showOutlines);
        }
    }

    /// <summary>
    /// 按深度顺序绘制体素世界的轻量 CPU 预览
    /// </summary>
    /// <param name="drawList">场景绘制列表</param>
    /// <param name="origin">视口左上角屏幕坐标</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <param name="showOutlines">是否绘制体素反色描边</param>
    private void DrawVoxelWorldPreview(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera,
        bool showOutlines, VoxelWorld? previewWorld = null)
    {
        previewWorld ??= _world;
        EnsureCpuPreviewSurface(IsCameraInsideOccupiedVoxel(camera, previewWorld), previewWorld);
        DrawPreviewSurfaces(drawList, origin, size, camera, showOutlines, _cpuPreviewSurfaceFaces);
    }

    private static void DrawPreviewSurfaces(ImDrawListPtr drawList, Vector2 origin, Vector2 size,
        SceneCamera camera, bool showOutlines, IReadOnlyCollection<CpuPreviewSurfaceFace> surfaces)
    {
        var faces = new List<CpuPreviewFace>(surfaces.Count);
        var nearPlane = SceneProjection.NearPlaneOf(camera);
        var cameraSpace = new Vector3[4];
        foreach (var surface in surfaces)
        {
            var center = (surface.Corners[0] + surface.Corners[1] + surface.Corners[2] + surface.Corners[3]) / 4F;
            // CPU 回退没有硬件深度缓冲；先剔除背向面，避免模型背面的面片在
            // 斜视角被错误排到前景。法线来自体素外露面的固定朝向，和顶点绕序无关。
            if (Vector3.Dot(surface.Normal, camera.Orthographic ? -camera.Forward : camera.Position - center) <= 0.0001F) continue;

            for (var index = 0; index < surface.Corners.Length; index++)
                cameraSpace[index] = SceneProjection.ToCameraSpace(surface.Corners[index], camera);
            // 近平面裁剪而不是整面丢弃：相机贴近模型时，跨近平面的面片仍要画出可见部分
            var clipped = SceneProjection.ClipPolygonNearPlane(cameraSpace, nearPlane);
            if (clipped.Count < 3) continue;

            var points = new Vector2[clipped.Count];
            var nearestDepth = float.PositiveInfinity;
            var farthestDepth = float.NegativeInfinity;
            var totalDepth = 0F;
            var visible = true;
            for (var index = 0; index < clipped.Count; index++)
            {
                var point = SceneProjection.ProjectCameraSpace(clipped[index], origin, size, camera);
                if (!float.IsFinite(point.X) || !float.IsFinite(point.Y)) { visible = false; break; }
                points[index] = point;
                nearestDepth = Math.Min(nearestDepth, clipped[index].Z);
                farthestDepth = Math.Max(farthestDepth, clipped[index].Z);
                totalDepth += clipped[index].Z;
            }

            if (!visible) continue;
            // 整面落在视口之外时直接跳过，减少极端角度下的无效填充
            if (!CpuPreviewFaceOverlapsViewport(points, origin, size)) continue;
            faces.Add(new CpuPreviewFace(points, surface.Color, nearestDepth, totalDepth / clipped.Count,
                farthestDepth, faces.Count));
        }

        // 平均深度在“地面横面”和“建筑竖面”相交的投影中会发生次序反转；
        // 先以最远顶点深度排序，能让跨越更大深度范围的远面优先落笔，
        // 再用平均/最近深度和稳定序号打破平局，避免微小转角时闪烁或穿模。
        faces.Sort(static (left, right) =>
        {
            var comparison = right.FarthestDepth.CompareTo(left.FarthestDepth);
            if (comparison != 0) return comparison;
            comparison = right.MeanDepth.CompareTo(left.MeanDepth);
            if (comparison != 0) return comparison;
            comparison = right.NearestDepth.CompareTo(left.NearestDepth);
            return comparison != 0 ? comparison : left.StableOrder.CompareTo(right.StableOrder);
        });
        foreach (var face in faces)
        {
            var polygon = face.Points;
            // CPU 回退没有深度缓冲，半透明面片会让整栋房子看起来“透视”。
            // 预览一律按不透明绘制，宁可丢掉体素透明度也不出现看穿墙体的错觉
            var opaqueColor = Color.FromArgb(255, face.Color.R, face.Color.G, face.Color.B);
            drawList.AddConvexPolyFilled(ref polygon[0], polygon.Length, ToPackedColor(opaqueColor));
            if (showOutlines)
            {
                var shortestEdge = float.PositiveInfinity;
                for (var index = 0; index < polygon.Length; index++)
                    shortestEdge = MathF.Min(shortestEdge,
                        Vector2.Distance(polygon[index], polygon[(index + 1) % polygon.Length]));
                var fade = Math.Clamp((shortestEdge - 2F) / 7F, 0F, 1F);
                fade = fade * fade * (3F - 2F * fade);
                var alpha = (int)(245F * fade);
                if (alpha > 0)
                {
                    var outline = ToPackedColor(InverseOutlineColor(face.Color, alpha));
                    for (var index = 0; index < polygon.Length; index++)
                        drawList.AddLine(polygon[index], polygon[(index + 1) % polygon.Length], outline, 1.2F);
                }
            }
        }
    }

    /// <summary>判断投影后的面片是否与视口矩形相交，用于跳过整面不可见的填充</summary>
    /// <param name="points">面片屏幕顶点</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <returns>是否可能有可见像素</returns>
    private static bool CpuPreviewFaceOverlapsViewport(IReadOnlyList<Vector2> points, Vector2 origin, Vector2 size)
    {
        var minX = float.PositiveInfinity;
        var maxX = float.NegativeInfinity;
        var minY = float.PositiveInfinity;
        var maxY = float.NegativeInfinity;
        foreach (var point in points)
        {
            minX = MathF.Min(minX, point.X);
            maxX = MathF.Max(maxX, point.X);
            minY = MathF.Min(minY, point.Y);
            maxY = MathF.Max(maxY, point.Y);
        }

        return maxX >= origin.X && minX <= origin.X + size.X &&
               maxY >= origin.Y && minY <= origin.Y + size.Y;
    }

    private void EnsureCpuPreviewSurface(bool includeInterior, VoxelWorld previewWorld)
    {
        if (ReferenceEquals(_cpuPreviewWorld, previewWorld) && _cpuPreviewWorldVersion == previewWorld.ContentVersion &&
            _cpuPreviewIncludesInterior == includeInterior)
            return;

        const int maximumPreviewFaces = 250_000;
        _cpuPreviewSurfaceFaces.Clear();
        _cpuPreviewWorld = previewWorld;
        // 场景窗口不使用渲染窗口的光照或路径追踪，且在关闭场景 LOD 时必须保持
        // 一体素一格的几何语义。这里不能使用渲染/导出路径的贪心盒合并，否则相邻
        // 体素会变成长方体，靠近模型时尤其明显。仅绘制外露面，仍能控制 ImGui 面片量。
        var workset = VoxelGpuWorkset.Build(previewWorld, greedyMerge: false, includeInterior: includeInterior);
        foreach (var cell in workset.Cells)
        {
            // 达到既有面数上限后继续遍历不会产生任何面，大模型会白白扫描余下的全部体素。
            if (_cpuPreviewSurfaceFaces.Count >= maximumPreviewFaces) break;
            AddCpuPreviewBoxSurfaceFace(workset.Origin, cell, FaceDirection.Left, maximumPreviewFaces);
            AddCpuPreviewBoxSurfaceFace(workset.Origin, cell, FaceDirection.Right, maximumPreviewFaces);
            AddCpuPreviewBoxSurfaceFace(workset.Origin, cell, FaceDirection.Bottom, maximumPreviewFaces);
            AddCpuPreviewBoxSurfaceFace(workset.Origin, cell, FaceDirection.Top, maximumPreviewFaces);
            AddCpuPreviewBoxSurfaceFace(workset.Origin, cell, FaceDirection.Back, maximumPreviewFaces);
            AddCpuPreviewBoxSurfaceFace(workset.Origin, cell, FaceDirection.Front, maximumPreviewFaces);
        }

        if (_cpuPreviewSurfaceFaces.Count >= maximumPreviewFaces)
        {
            MVoxelLog.Info($"场景窗口 CPU 预览已限额：原始 {previewWorld.OccupiedVoxelCount:N0} 体素，合并盒 {workset.Cells.Count:N0}，表面 {_cpuPreviewSurfaceFaces.Count:N0} 面");
        }

        _cpuPreviewWorld = previewWorld;
        _cpuPreviewWorldVersion = previewWorld.ContentVersion;
        _cpuPreviewIncludesInterior = includeInterior;
    }

    private void AddCpuPreviewBoxSurfaceFace(VoxelCoord64 worksetOrigin, VoxelGpuCell cell,
        FaceDirection direction, int maximumFaces)
    {
        if (_cpuPreviewSurfaceFaces.Count >= maximumFaces) return;

        var coordinate = new VoxelCoord64(
            worksetOrigin.X + cell.X,
            worksetOrigin.Y + cell.Y,
            worksetOrigin.Z + cell.Z);
        var extentX = Math.Max(1, cell.ExtentX);
        var extentY = Math.Max(1, cell.ExtentY);
        var extentZ = Math.Max(1, cell.ExtentZ);
        if (!IsCpuPreviewBoxFaceExposed(coordinate, extentX, extentY, extentZ, direction))
            return;

        _cpuPreviewSurfaceFaces.Add(CreatePreviewFace(coordinate, cell.Value, direction, extentX, extentY, extentZ));
    }

    private static CpuPreviewSurfaceFace CreatePreviewFace(VoxelCoord64 coordinate, VoxelValue value,
        FaceDirection direction, int extentX = 1, int extentY = 1, int extentZ = 1)
    {
        var x = (float)coordinate.X;
        var y = (float)coordinate.Y;
        var z = (float)coordinate.Z;
        var maxX = x + extentX;
        var maxY = y + extentY;
        var maxZ = z + extentZ;
        var corners = direction switch
        {
            FaceDirection.Left => new[] { new Vector3(x, y, z), new Vector3(x, maxY, z), new Vector3(x, maxY, maxZ), new Vector3(x, y, maxZ) },
            FaceDirection.Right => new[] { new Vector3(maxX, y, maxZ), new Vector3(maxX, maxY, maxZ), new Vector3(maxX, maxY, z), new Vector3(maxX, y, z) },
            FaceDirection.Bottom => new[] { new Vector3(x, y, maxZ), new Vector3(maxX, y, maxZ), new Vector3(maxX, y, z), new Vector3(x, y, z) },
            FaceDirection.Top => new[] { new Vector3(x, maxY, z), new Vector3(maxX, maxY, z), new Vector3(maxX, maxY, maxZ), new Vector3(x, maxY, maxZ) },
            FaceDirection.Back => new[] { new Vector3(maxX, y, z), new Vector3(maxX, maxY, z), new Vector3(x, maxY, z), new Vector3(x, y, z) },
            _ => new[] { new Vector3(x, y, maxZ), new Vector3(x, maxY, maxZ), new Vector3(maxX, maxY, maxZ), new Vector3(maxX, y, maxZ) },
        };
        var shade = direction switch
        {
            FaceDirection.Top => 1.12F,
            FaceDirection.Bottom => 0.62F,
            FaceDirection.Left => 0.72F,
            FaceDirection.Right => 0.94F,
            FaceDirection.Back => 0.86F,
            _ => 0.98F,
        };
        var baseColor = Color.FromArgb(value.Color.A, value.Color.R, value.Color.G, value.Color.B);
        var normal = direction switch
        {
            FaceDirection.Left => -Vector3.UnitX,
            FaceDirection.Right => Vector3.UnitX,
            FaceDirection.Bottom => -Vector3.UnitY,
            FaceDirection.Top => Vector3.UnitY,
            FaceDirection.Back => -Vector3.UnitZ,
            _ => Vector3.UnitZ,
        };
        return new CpuPreviewSurfaceFace(corners, normal, Shade(baseColor, shade));
    }

    private bool IsCpuPreviewBoxFaceExposed(VoxelCoord64 coordinate, int extentX, int extentY, int extentZ,
        FaceDirection direction)
    {
        var width = direction is FaceDirection.Left or FaceDirection.Right ? extentZ : extentX;
        var height = direction is FaceDirection.Top or FaceDirection.Bottom ? extentZ : extentY;
        for (var u = 0; u < width; u++)
        for (var v = 0; v < height; v++)
        {
            var neighbor = direction switch
            {
                FaceDirection.Left => new VoxelCoord64(coordinate.X - 1, coordinate.Y + v, coordinate.Z + u),
                FaceDirection.Right => new VoxelCoord64(coordinate.X + extentX, coordinate.Y + v, coordinate.Z + u),
                FaceDirection.Bottom => new VoxelCoord64(coordinate.X + u, coordinate.Y - 1, coordinate.Z + v),
                FaceDirection.Top => new VoxelCoord64(coordinate.X + u, coordinate.Y + extentY, coordinate.Z + v),
                FaceDirection.Back => new VoxelCoord64(coordinate.X + u, coordinate.Y + v, coordinate.Z - 1),
                _ => new VoxelCoord64(coordinate.X + u, coordinate.Y + v, coordinate.Z + extentZ),
            };
            var neighborWorld = _cpuPreviewWorld ?? _world;
            if (!neighborWorld.TryGet(neighbor, out var value) || value.IsEmpty) return true;
        }

        return false;
    }

    private enum FaceDirection
    {
        Left, Right, Bottom, Top, Back, Front,
    }

    private readonly record struct CpuPreviewFace(Vector2[] Points, Color Color, float NearestDepth,
        float MeanDepth, float FarthestDepth, int StableOrder);

    private readonly record struct CpuPreviewSurfaceFace(Vector3[] Corners, Vector3 Normal, Color Color);

    private static void DrawVoxelCube(ImDrawListPtr drawList, Vector3 center, float side, Color baseColor,
        Vector2 origin, Vector2 size, SceneCamera camera, bool showOutline)
    {
        var half = side / 2F;
        var corners = new[]
        {
            center + new Vector3(-half, -half, -half),
            center + new Vector3(half, -half, -half),
            center + new Vector3(half, half, -half),
            center + new Vector3(-half, half, -half),
            center + new Vector3(-half, -half, half),
            center + new Vector3(half, -half, half),
            center + new Vector3(half, half, half),
            center + new Vector3(-half, half, half),
        };
        var points = new Vector2[8];
        var depths = new float[8];
        var near = float.IsFinite(camera.NearClip) ? Math.Max(0.001F, camera.NearClip) : SceneProjection.Near;
        var far = float.IsFinite(camera.FarClip) ? Math.Max(near + 0.001F, camera.FarClip) : 100_000_000F;
        for (var index = 0; index < corners.Length; index++)
        {
            var corner = corners[index];
            var depth = Vector3.Dot(corner - camera.Position, camera.Forward);
            if (depth < near)
            {
                corner += camera.Forward * (near + 0.001F - depth);
            }
            else if (depth > far)
            {
                corner -= camera.Forward * (depth - far + 0.001F);
            }

            if (!TryProject(corner, origin, size, camera, out points[index], out depths[index]))
            {
                return;
            }
        }

        var faces = new[]
        {
            new CubeFace(new[] { 0, 1, 5, 4 }, Shade(baseColor, 0.72F), (depths[0] + depths[1] + depths[5] + depths[4]) / 4F),
            new CubeFace(new[] { 3, 7, 6, 2 }, Shade(baseColor, 1.12F), (depths[3] + depths[7] + depths[6] + depths[2]) / 4F),
            new CubeFace(new[] { 0, 4, 7, 3 }, Shade(baseColor, 0.86F), (depths[0] + depths[4] + depths[7] + depths[3]) / 4F),
            new CubeFace(new[] { 1, 2, 6, 5 }, Shade(baseColor, 0.94F), (depths[1] + depths[2] + depths[6] + depths[5]) / 4F),
            new CubeFace(new[] { 0, 3, 2, 1 }, Shade(baseColor, 0.62F), (depths[0] + depths[3] + depths[2] + depths[1]) / 4F),
            new CubeFace(new[] { 4, 5, 6, 7 }, Shade(baseColor, 0.98F), (depths[4] + depths[5] + depths[6] + depths[7]) / 4F),
        };
        foreach (var face in faces.OrderByDescending(face => face.Depth))
        {
            var polygon = face.Indices.Select(index => points[index]).ToArray();
            drawList.AddConvexPolyFilled(ref polygon[0], polygon.Length, ToPackedColor(face.Color));
        }

        if (!showOutline)
        {
            return;
        }

        var outline = ToPackedColor(InverseOutlineColor(baseColor, 235));
        var edges = new[]
        {
            (0, 1), (1, 2), (2, 3), (3, 0),
            (4, 5), (5, 6), (6, 7), (7, 4),
            (0, 4), (1, 5), (2, 6), (3, 7),
        };
        foreach (var (start, end) in edges)
        {
            drawList.AddLine(points[start], points[end], outline, 1.35F);
        }
    }

    /// <summary>
    /// 计算反色描边：与 MC 准星一致，直接取最终面色的反色
    /// </summary>
    /// <param name="faceColor">方块或面的颜色</param>
    /// <param name="alpha">描边透明度</param>
    /// <returns>反色描边颜色</returns>
    private static Color InverseOutlineColor(Color faceColor, int alpha)
    {
        return Color.FromArgb(alpha, 255 - faceColor.R, 255 - faceColor.G, 255 - faceColor.B);
    }

    private static Color Shade(Color color, float factor)
    {
        return Color.FromArgb(color.A,
            Math.Clamp((int)(color.R * factor), 0, 255),
            Math.Clamp((int)(color.G * factor), 0, 255),
            Math.Clamp((int)(color.B * factor), 0, 255));
    }

    private static bool TryProject(Vector3 world, Vector2 origin, Vector2 size, SceneCamera camera,
        out Vector2 screen, out float depth)
    {
        return SceneProjection.Project(world, origin, size, camera, out screen, out depth);
    }

    private static Vector2 ProjectDirection(Vector3 axis, SceneCamera camera)
    {
        var direction = new Vector2(Vector3.Dot(axis, camera.Right), -Vector3.Dot(axis, camera.Up));
        return direction;
    }

    private const float HubRatio = 0.26F;
    private readonly record struct OrientationNode(Vector2 Point, float Radius, float Depth, string Label,
        Color Color, float Yaw, float Pitch);

    // 远端先画，点击时按相反顺序命中。沿视线重叠的轴端给中心投影按钮让位。
    private static IEnumerable<OrientationNode> OrientationNodes(Vector2 center, float radius, SceneCamera camera)
    {
        var nodes = new List<OrientationNode>(6);
        AddAxis(Vector3.UnitX, "X", Color.FromArgb(248, 90, 112), MathF.PI / 2F, 0F);
        AddAxis(Vector3.UnitY, "Y", Color.FromArgb(116, 218, 107), 0F, MathF.PI / 2F);
        AddAxis(Vector3.UnitZ, "Z", Color.FromArgb(87, 159, 255), 0F, 0F);
        return nodes.OrderByDescending(node => node.Depth);

        void AddAxis(Vector3 axis, string label, Color color, float yaw, float pitch)
        {
            var offset = ProjectDirection(axis, camera) * radius * 0.72F;
            if (offset.Length() < radius * (HubRatio + 0.2F)) return;
            var depth = Vector3.Dot(axis, camera.Forward);
            nodes.Add(new(center + offset, radius * 0.23F, depth, label, color, yaw, pitch));
            nodes.Add(new(center - offset, radius * 0.145F, -depth, "-" + label, color,
                pitch == 0F ? yaw - MathF.PI : yaw, -pitch));
        }
    }

    private static void DrawOrientationGizmo(ImDrawListPtr drawList, Vector2 center, float radius,
        SceneCamera camera, bool hovered)
    {
        var hub = radius * HubRatio;
        var overHub = hovered && Vector2.Distance(ImGui.GetIO().MousePos, center) <= hub;
        var ink = ToPackedColor(Color.FromArgb(19, 25, 34));
        var white = ToPackedColor(Color.White);
        if (hovered)
            drawList.AddCircleFilled(center, radius, ToPackedColor(Color.FromArgb(135, 37, 43, 53)), 48);

        foreach (var node in OrientationNodes(center, radius, camera))
        {
            var positive = node.Label.Length == 1;
            var hot = hovered && !overHub && Vector2.Distance(ImGui.GetIO().MousePos, node.Point) <= node.Radius;
            var color = hot ? white : ToPackedColor(node.Color);
            if (positive) drawList.AddLine(center, node.Point, color, radius * 0.06F);
            drawList.AddCircleFilled(node.Point, node.Radius, positive ? color : ink, 24);
            drawList.AddCircle(node.Point, node.Radius, positive ? ink : color, 24, radius * 0.04F);
            if (positive)
                drawList.AddText(node.Point - ImGui.CalcTextSize(node.Label) / 2F, ink, node.Label);
        }

        var accent = ToPackedColor(Color.FromArgb(115, 212, 255));
        drawList.AddCircleFilled(center, hub, camera.Orthographic ? accent : ink, 32);
        drawList.AddCircle(center, hub, overHub ? white : camera.Orthographic ? ink : accent, 32,
            hub * (overHub ? 0.22F : 0.12F));
        var top = new Vector2(camera.Orthographic ? 0.51F : 0.26F, -0.4F) * hub;
        var bottom = new Vector2(camera.Orthographic ? 0.51F : 0.61F, 0.4F) * hub;
        drawList.AddQuad(center + new Vector2(-top.X, top.Y), center + top, center + bottom,
            center + new Vector2(-bottom.X, bottom.Y), camera.Orthographic ? ink : white, hub * 0.16F);
        if (overHub)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SetTooltip(UiText.Get(camera.Orthographic ? "正交视图，点击切换到透视" : "透视视图，点击切换到正交"));
        }
    }

    private readonly record struct PreviewVoxel(Vector3 Center, Color Color);

    private readonly record struct CubeFace(int[] Indices, Color Color, float Depth);

    private static Color FromArgb(int alpha, int red, int green, int blue) => Color.FromArgb(alpha, red, green, blue);

    private bool _renderViewportDrawn;
    private float _lastRenderViewportScale = 1F;
    private ProjectHandle? _renderViewportProject;

    private Vector2 _pendingViewportSize;
    private float _pendingViewportScale;
    private long _viewportChangedAt;

    private void ReleaseRenderSnapshot()
    {
        _renderViewportProject = null;
        _viewBreakers.Clear();
        _exportBreakers.Clear();
    }

    // 隐藏标签时沿用上次的有效取景，在同一个渲染线程推进条带，不创建 ImGui 图元。
    private void ContinueHiddenPathView()
    {
        if (_renderViewportDrawn || !_showRenderWindow || _project is null ||
            !ReferenceEquals(_project, _renderViewportProject) || _pipeline is null ||
            _capturePath is not null || !IsVoxelWorldVisible()) return;
        var settings = ResolveRenderSettings(GetActiveRenderCameraObject());
        if (!settings.PathTracingEnabled || _pipeline.AccumulatedSamples >= settings.PathMaxAccumulatedSamples) return;
        TryRenderGpuPathView(default, Vector2.Zero, _lastRenderViewportSize, GetRenderViewCamera());
    }

    private void DrawRenderView()
    {
        DrawRenderCameraSelector();
        DrawRenderFrameSelector();
        ImGui.Separator();
        if (!ImGui.BeginChild("##RenderViewport", Vector2.Zero, ImGuiChildFlags.Borders))
        {
            ImGui.EndChild();
            return;
        }

        var origin = ImGui.GetCursorScreenPos();
        var size = ImGui.GetContentRegionAvail();
        var io = ImGui.GetIO();
        if (WindowState == WindowState.Minimized || FramebufferSize.X <= 0 || FramebufferSize.Y <= 0 ||
            size.X < 16 || size.Y < 16)
        {
            ImGui.EndChild();
            return;
        }
        // Windows 恢复时 ImGui 会短暂给出带滚动条的尺寸。临时布局仅缩放显示，
        // 后台继续向原 HDR 图像采样，稳定的新尺寸才允许替换累积缓冲。
        var scale = MathF.Max(0.5F, io.DisplayFramebufferScale.X);
        if (_pendingViewportSize != size || _pendingViewportScale != scale)
        {
            _pendingViewportSize = size;
            _pendingViewportScale = scale;
            _viewportChangedAt = Environment.TickCount64;
        }
        if (_capturePath is null && _project is not null && ReferenceEquals(_renderViewportProject, _project) &&
            _pipeline is { AccumulatedSamples: > 0 } active && active.DisplayTextureId != IntPtr.Zero &&
            (size != _lastRenderViewportSize || scale != _lastRenderViewportScale) &&
            Environment.TickCount64 - _viewportChangedAt < 450 &&
            ResolveRenderSettings(GetActiveRenderCameraObject()).PathTracingEnabled)
        {
            var pendingFrame = ResolveRenderFrameRect(size);
            DrawPipelineImage(ImGui.GetWindowDrawList(), active, origin + pendingFrame.Offset, pendingFrame.Size);
            ImGui.EndChild();
            return;
        }
        _renderViewportDrawn = true;
        _renderViewportProject = _project;
        _lastRenderViewportScale = scale;
        _lastRenderViewportSize = size;
        RecordInputViewport("render", origin, size);
        CancelFocusOnManualNavigation(origin, size, renderViewport: true);
        AdvanceRenderCameraFocus(io.DeltaTime);
        if (GetActiveRenderCameraObject() is null)
        {
            AdvanceSceneCameraFocus(io.DeltaTime);
        }
        MVoxelLog.SetRuntimeContext(
            UiText.Format($"RenderView 导航输入，鼠标=({io.MousePos.X:0.0},{io.MousePos.Y:0.0})，增量=({io.MouseDelta.X:0.0},{io.MouseDelta.Y:0.0})，") +
            UiText.Format($"左键={ImGui.IsMouseDown(ImGuiMouseButton.Left)}，中键={ImGui.IsMouseDown(ImGuiMouseButton.Middle)}，右键={ImGui.IsMouseDown(ImGuiMouseButton.Right)}，") +
            UiText.Format($"Shift={IsShiftPressed()}，CapsLock={IsCapsLockEnabled()}，视口={size.X:0}x{size.Y:0}"));
        var camera = HandleRenderCameraNavigation(origin, size);
        var drawList = ImGui.GetWindowDrawList();
        drawList.AddRectFilled(origin, origin + size, ToPackedColor(Color.FromArgb(255, 14, 18, 24)));
        var showVoxelWorld = IsVoxelWorldVisible();
        var gpuRendered = false;
        if (!gpuRendered)
            gpuRendered = showVoxelWorld && _project is not null && TryRenderGpuPathView(drawList, origin, size, camera);
        if (gpuRendered || !showVoxelWorld || _project is null) _renderStartup.Clear(_imguiRenderer);
        if (!gpuRendered)
        {
            var activeRenderSettings = ResolveRenderSettings(GetActiveRenderCameraObject());
            var manualCpu = activeRenderSettings.Backend == RenderBackend.Cpu;
            var renderPhase = _gpuState.Render.State;
            var nowMs = Environment.TickCount64;
            // 后台编译管线期间不构建大型CPU预览：它会阻塞界面并延迟即将就绪的显卡首帧
            // 等待重试、失败或手动CPU时保留CPU兼容预览，并显示来源与重试倒计时
            var gpuStarting = !manualCpu && _gpuState.DeviceState == GpuDeviceState.Ready &&
                renderPhase is GpuPipelineState.Compiling or GpuPipelineState.PreparingWorkset;
            // CPU 回退必须裁到渲染视口内，否则投影到视口外的方块会压到面板和边框上
            drawList.PushClipRect(origin, origin + size, true);
            if (showVoxelWorld && gpuStarting && _project is not null)
                _renderStartup.Draw(_imguiRenderer, drawList, GetRenderWorld(GetActiveRenderCullingMask()),
                    camera, origin, size);
            else if (showVoxelWorld && !gpuStarting)
            {
                DrawVoxelWorldPreview(drawList, origin, size, camera, showOutlines: false);
            }

            drawList.PopClipRect();
            var navigating = ImGui.IsMouseDragging(ImGuiMouseButton.Right) ||
                             ImGui.IsMouseDragging(ImGuiMouseButton.Middle);
            if (!navigating && !gpuStarting)
            {
                var headline = UiText.Get("实时渲染");
                var detail = string.Empty;
                if (!showVoxelWorld) headline = UiText.Get("体素世界已隐藏");
                else if (manualCpu) headline = UiText.Get("CPU预览（手动选择）");
                else if (_gpuState.DeviceUnrecoverable)
                {
                    headline = UiText.Get("CPU预览（显卡不可用）");
                    detail = _gpuState.DeviceNotice;
                }
                else if (_gpuState.DeviceRecovering)
                {
                    headline = UiText.Get("显卡设备恢复中…");
                    detail = _gpuState.DeviceNotice;
                }
                else if (renderPhase == GpuPipelineState.WaitingRetry)
                {
                    headline = UiText.Format($"显卡预览等待重试（{_gpuState.Render.RemainingRetrySeconds(nowMs)}秒后）· CPU预览");
                    detail = _gpuState.Render.LastReason;
                }
                else if (renderPhase == GpuPipelineState.Failed)
                {
                    headline = UiText.Get("显卡预览失败 · CPU预览");
                    detail = _gpuState.Render.LastReason;
                }
                else if (_gpuState.DeviceState == GpuDeviceState.Ready)
                {
                    headline = activeRenderSettings.PathTracingEnabled ? UiText.Get("显卡路径追踪初始化中") : UiText.Get("实时渲染管线初始化中");
                }
                ImGui.SetCursorScreenPos(origin + new Vector2(
                    Math.Max(0F, (size.X - ImGui.CalcTextSize(headline).X) / 2F), size.Y / 2F));
                ImGui.TextDisabled(headline);
                if (detail.Length > 0 && !gpuStarting)
                {
                    // 简短原因直接摆在视口里，完整异常写入日志
                    var reason = detail.Length > 160 ? string.Concat(detail.AsSpan(0, 160), "…") : detail;
                    ImGui.SetCursorScreenPos(origin + new Vector2(12F, size.Y * .5F + 24F));
                    ImGui.PushTextWrapPos(origin.X + size.X - 12F);
                    ImGui.TextColored(new System.Numerics.Vector4(1F, .66F, .3F, 1F), reason);
                    ImGui.PopTextWrapPos();
                }
                if (!manualCpu && !_gpuState.DeviceUnrecoverable &&
                    renderPhase is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed)
                {
                    ImGui.SetCursorScreenPos(origin + new Vector2(12F, size.Y * .5F + 52F));
                    if (ImGui.SmallButton(UiText.Get("立即重试##gpuRenderRetry")))
                    {
                        _gpuState.Render.RequestRetry();
                        RefreshGpuCompatibilityFields();
                        SetStatus(UiText.Get("已请求立即重试渲染视口管线"));
                    }
                }
            }
        }
        // 导出入口不依赖渲染预览是否可绘制，CPU回退、手动CPU或隐藏体素世界时也保留可用按钮
        DrawRenderViewOverlay(origin, size, drawList, gpuRendered);

        if (_sceneMouseCaptured && _capturedViewport == ViewportCaptureTarget.Render)
        {
            DrawSceneCrosshair(drawList, origin + size * 0.5F);
        }

        ImGui.EndChild();
    }

    /// <summary>
    /// 处理导出队列：先处理取消，再在异常边界内创建管线、绑定任务、上传工作集、采样与保存
    /// </summary>
    private void ProcessExportQueue(SceneCamera camera, Vector2 size)
    {
        if (_activeExport is null && _exportQueue.Count == 0)
        {
            _exportSnapshot = null;
            _exportSnapshotSource = null;
            _exportSnapshotVersion = -1;
            return;
        }

        // 取消优先：不依赖设备或管线状态，暂停或恢复期间都能立即生效
        if (_cancelActiveExportRequested)
        {
            _cancelActiveExportRequested = false;
            if (_activeExport is not null)
            {
                var cancelled = _activeExport;
                // 先摘下活动任务，避免中止视频时再次置回取消标志
                _activeExport = null;
                SetStatus(UiText.Format($"已取消导出：{Path.GetFileName(cancelled.Path)}"));
                //视频按整批取消，避免只停一帧后整条帧链断在半路
                if (cancelled.Video is { } videoBatch) AbortVideoExport(videoBatch, UiText.Get("已取消视频导出"), failed: false);
                else CompleteVideoFrame(cancelled, false);
            }
        }
        if (_activeExport is null && _exportQueue.Count == 0)
        {
            _exportSnapshot = null;
            _exportSnapshotSource = null;
            _exportSnapshotVersion = -1;
            return;
        }

        // 设备恢复中或不可恢复时冻结导出，保留当前任务与队列等待恢复
        if (_gpuState.DeviceState != GpuDeviceState.Ready || _vulkan is null || _imguiRenderer is null) return;
        // 队列因连续失败或初始化失败暂停时等待用户选择重试或取消
        if (_exportQueueStatus.Paused) return;

        if (_activeExport is null && _exportQueue.Count > 0)
        {
            _activeExport = _exportQueue.Dequeue();
            _activeExport.DeviceGeneration = -1;
        }
        if (_activeExport is null) return;
        var job = _activeExport;
        var stage = "初始化导出管线";
        try
        {
            VulkanVoxelRenderPipeline pipeline;
            if (_exportPipeline is null)
            {
                _gpuState.Export.BeginAttempt(_gpuState.DeviceGeneration);
                using (StartupTimeline.Begin(UiText.Get("导出·创建渲染管线")))
                {
                    pipeline = new VulkanVoxelRenderPipeline(_vulkan, _imguiRenderer, pathMode: job.Settings.PathTracingEnabled);
                }
                _exportPipeline = pipeline;
                _exportBoundPipeline = null;
                // 后台导出每帧只提交一条路径横条，把提交时间让给交互视口
                pipeline.PathStripsPerFrameBudget = 1;
            }
            else
            {
                pipeline = _exportPipeline;
            }
            pipeline.SelectMode(job.Settings.PathTracingEnabled);
            if (pipeline.IsInitializing)
            {
                _gpuState.Export.MarkCompiling(_gpuState.DeviceGeneration);
                return;
            }
            if (pipeline.InitializationError is { } initializationError)
            {
                stage = "编译导出管线";
                throw new InvalidOperationException(initializationError);
            }
            // 新管线或设备代次变化后重新绑定材质、相机、遮罩、时间与接收层
            if (!ReferenceEquals(_exportBoundPipeline, pipeline) || _exportBoundGeneration != _gpuState.DeviceGeneration ||
                job.DeviceGeneration != _gpuState.DeviceGeneration)
            {
                stage = "绑定导出任务";
                if (job.DeviceGeneration >= 0 && job.DeviceGeneration != _gpuState.DeviceGeneration)
                {
                    job.TimelineApplied = false;
                    job.PreparedWorksetTask = null;
                }
                pipeline.ResetAccumulation();
                if (job.Materials is { } materials) pipeline.SetMaterialTable(materials);
                job.ReceiverTable = null;
                job.DeviceGeneration = _gpuState.DeviceGeneration;
                _exportBoundPipeline = pipeline;
                _exportBoundGeneration = _gpuState.DeviceGeneration;
            }
            var settings = job.Settings;
            stage = UiText.Get("绑定时间轴帧");
            if (!job.TimelineApplied && (job.Video is not null || job.TimelineAsset is not null))
            {
                if (!CaptureTimelineExportFrame(job, job.TimelineAsset))
                {
                    SetStatus(UiText.Format($"时间轴帧采样失败：{Path.GetFileName(job.Path)}"));
                    CompleteVideoFrame(job, false);
                    _activeExport = null;
                    return;
                }
                job.TimelineApplied = true;
            }
            var viewCamera = job.Camera ?? camera;
            viewCamera = viewCamera with { FieldOfViewDegrees = settings.CameraFovDegrees };
            var mask = job.CullingMask ?? uint.MaxValue;
            pipeline.SetSceneLights(job.SceneLights ?? CollectSceneLights(mask));
            var exportWorld = _exportBreakers.Apply(job.World ?? GetRenderWorld(mask), settings, job.WaterTime, job.WaterDuration);
            var exportModelLod = BuildModelLodView(settings.RenderLod, viewCamera, exportWorld);
            VulkanVoxelRenderPipeline.PreparedWorkset? prepared = null;
            // 普通图片任务持有独立世界快照；先在后台构建和打包，避免导出首帧占住界面。
            // 时间轴帧和 LOD 与相机相关，继续按原有路径处理。
            if (job.World is not null && job.Video is null &&
                job.TimelineAsset is null && !settings.RenderLod.Enabled && exportModelLod is null &&
                exportWorld.OccupiedVoxelCount > 100_000 && !pipeline.HasCurrentWorld(exportWorld))
            {
                job.PreparedWorksetTask ??= Task.Run(() => VulkanVoxelRenderPipeline.PrepareWorkset(
                    VoxelGpuWorkset.Build(exportWorld, greedyMerge: true)));
                if (!job.PreparedWorksetTask.IsCompleted) return;
                try
                {
                    prepared = job.PreparedWorksetTask.GetAwaiter().GetResult();
                    if (prepared.Workset.SourceVersion != exportWorld.ContentVersion) prepared = null;
                }
                catch (Exception exception)
                {
                    MVoxelLog.Warn($"后台导出工作集准备失败，回退同步构建：{exception.Message}");
                }
                job.PreparedWorksetTask = null;
            }
            stage = "上传导出工作集";
            pipeline.SyncWorld(exportWorld, 0, settings.RenderLod,
                new System.Numerics.Vector3(viewCamera.Position.X, viewCamera.Position.Y, viewCamera.Position.Z),
                modelLod: exportModelLod, prebuilt: prepared?.Workset, prepared: prepared);
            if (!pipeline.IsAvailable)
            {
                if (pipeline.InitializationError is { } error) throw new InvalidOperationException(error);
                _gpuState.Export.MarkPreparingWorkset(_gpuState.DeviceGeneration);
                return;
            }
            if (job.ReceiverLayers is { } receiverLayers &&
                (job.ReceiverTable is null || job.ReceiverTable.Origin != pipeline.Workset.Origin))
                job.ReceiverTable = SurfaceReceiverLayerTable.Build(receiverLayers, pipeline.Workset.Origin);
            pipeline.SetSurfaceDeposits(job.SurfaceDeposits, job.ReceiverTable);

            size = job.Size;
            var scale = job.Scale;
            var width = Math.Max(16, (int)(size.X * scale));
            var height = Math.Max(16, (int)(size.Y * scale));
            var frame = BuildFrameState(viewCamera, size, scale, width, height,
                pathMode: settings.PathTracingEnabled, outlines: false, sourcePipeline: pipeline, frameSettings: settings);
            frame = frame with { WeatherTime = job.WeatherTime, WaterTime = job.WaterTime, WaterDuration = job.WaterDuration };
            stage = UiText.Get("采样导出画面");
            var submitted = settings.PathTracingEnabled
                ? pipeline.RenderPathView(settings, frame, width, height)
                : pipeline.RenderSceneView(settings, frame, width, height);
            if (!submitted) throw new InvalidOperationException(UiText.Get("导出渲染提交失败"));
            _gpuState.Export.MarkDrawable(_gpuState.DeviceGeneration);

            // 渐进太阳阴影在实时模式下也需要多帧，不能导出首帧的随机估计。
            var progressiveSunExport = !settings.PathTracingEnabled && settings.SunEnabled &&
                settings.SunShadowMethod == SunShadowMethod.Progressive && settings.ShadowSoftness > 0.0001F;
            var finished = settings.PathTracingEnabled
                ? pipeline.AccumulatedSamples >= settings.PathMaxAccumulatedSamples
                : !progressiveSunExport || pipeline.RealtimeConvergedFrames >= Math.Max(0, settings.SunAccumulationFrames - 1);
            if (!finished) return;
            stage = UiText.Get("保存导出图像");
            Directory.CreateDirectory(Path.GetDirectoryName(job.Path)!);
            var saved = job.Format == ExportImageFormat.Hdr
                ? pipeline.SaveDisplayHdr(job.Path)
                : pipeline.SaveDisplayPng(job.Path);
            if (saved) _exportQueueStatus.RecordTaskSuccess();
            else if (_exportQueueStatus.RecordTaskFailure(stage, UiText.Format($"保存失败：{Path.GetFileName(job.Path)}"))) RefreshGpuCompatibilityFields();
            if (saved)
                SetStatus(UiText.Format($"图片已导出：{Path.GetFileName(job.Path)}（剩余队列 {_exportQueue.Count}）"));
            else
                SetStatus(UiText.Format($"导出失败：{Path.GetFileName(job.Path)}"));
            CompleteVideoFrame(job, saved);
            _activeExport = null;
            if (_activeExport is null && _exportQueue.Count == 0)
            {
                // 批量任务全部结束后让渲染视图按自身相机重新收敛
                _accumulationSignature = string.Empty;
                _renderViewNeedsInitialRender = true;
            }
        }
        catch (Exception exception)
        {
            HandleExportTaskException(exception, stage);
        }
    }

    private void DrawRenderViewOverlay(Vector2 origin, Vector2 size, ImDrawListPtr drawList, bool gpuRendered)
    {
        var activeRenderSettings = ResolveRenderSettings(GetActiveRenderCameraObject());
        var buttonWidth = Math.Max(80F, Math.Max(ImGui.CalcTextSize(UiText.Get("导出")).X, ImGui.CalcTextSize(UiText.Get("信息")).X) + ImGui.GetFontSize() * 2.6F);
        var buttonHeight = ImGui.GetFrameHeight();
        var spacing = ImGui.GetStyle().ItemSpacing.X;

        DrawRenderSampleProgress(origin, activeRenderSettings, gpuRendered);

        // 导出与信息按钮都贴右上角排列，左上角留给采样进度
        ImGui.SetCursorScreenPos(origin + new Vector2(size.X - buttonWidth * 2F - spacing - 12F, 10F));
        // 导出可用性由独立导出管线与设备状态判定，不依赖渲染预览是否可绘制
        var exportGate = EvaluateExportGate(CurrentExportSettings());
        ImGui.BeginDisabled(!exportGate.CanQueue);
        if (SceneToolbarButton(UiText.Get("导出##RenderExport"), false, buttonWidth, buttonHeight)) _showExportDialog = true;
        ImGui.EndDisabled();
        if (!exportGate.CanQueue && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(exportGate.Reason);
        if (exportGate.Availability == GpuExportAvailability.QueueOnly)
        {
            ImGui.SetCursorScreenPos(origin + new Vector2(12F, size.Y - ImGui.GetTextLineHeight() - 10F));
            ImGui.TextDisabled(exportGate.Reason);
        }
        ImGui.SetCursorScreenPos(origin + new Vector2(Math.Max(12F + buttonWidth + spacing, size.X - buttonWidth - 12F), 10F));
        if (SceneToolbarButton(UiText.Get("信息##RenderInformation"), _showRenderStatistics, buttonWidth, buttonHeight))
            _showRenderStatistics = !_showRenderStatistics;
        if (_showRenderStatistics) DrawSceneStatistics(drawList, origin + new Vector2(0F, buttonHeight + 14F), renderView: true);
        DrawExportDialog();
    }

    /// <summary>
    /// 左上角显示路径追踪的采样进度，像 Blender 的 Sample 计数一样从 0 逐步累加到目标值
    /// </summary>
    private void DrawRenderSampleProgress(Vector2 origin, RenderSettings settings, bool gpuRendered)
    {
        if (!gpuRendered)
        {
            // 隐藏体素世界或没有项目时显示的不是CPU预览，不能给出误导性来源标签
            if (_project is null || !IsVoxelWorldVisible()) return;
            var source = settings.Backend == RenderBackend.Cpu
                ? UiText.Get("CPU预览 · 手动选择")
                : _gpuState.DeviceRecovering
                    ? UiText.Get("CPU预览 · 显卡恢复中")
                    : _gpuState.DeviceUnrecoverable
                        ? UiText.Get("CPU预览 · 显卡不可用")
                        : _gpuState.Render.State switch
                        {
                            GpuPipelineState.Compiling => UiText.Format($"正在创建显卡管线 · {_renderStartup.Seconds} 秒"),
                            GpuPipelineState.PreparingWorkset => UiText.Get("正在准备显卡工作集…"),
                            GpuPipelineState.Failed or GpuPipelineState.WaitingRetry => UiText.Get("CPU预览 · 显卡回退"),
                            _ => UiText.Get("正在准备首帧")
                        };
            DrawProgressText(origin, source);
            return;
        }
        var gpu = (_pipeline?.DeviceName ?? _vulkan?.DeviceName ?? "GPU")
            .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Laptop GPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace("AMD Radeon ", "Radeon ", StringComparison.OrdinalIgnoreCase);
        if (!settings.PathTracingEnabled)
        {
            DrawProgressText(origin, UiText.Format($"实时渲染 {gpu}"));
            return;
        }

        var target = Math.Max(1, settings.PathMaxAccumulatedSamples);
        var samples = Math.Clamp(_pipeline?.AccumulatedSamples ?? 0, 0, target);
        DrawProgressText(origin, samples >= target
            ? UiText.Format($"采样完成 {target}/{target} {gpu}")
            : UiText.Format($"渲染中 {samples}/{target} {gpu}"));
    }

    private static void DrawProgressText(Vector2 origin, string text)
    {
        ImGui.SetCursorScreenPos(origin + new Vector2(12F, 10F + ImGui.GetStyle().FramePadding.Y));
        ImGui.TextDisabled(text);
    }

    private void ExportRenderPng() => ExportPreviewImage(QueueRenderPng);
    private void ExportRenderHdr() => ExportPreviewImage(QueueRenderHdr);
    private void ExportAllCamerasPng() => ExportPreviewImage(QueueAllCamerasPng);

    private void ExportPreviewImage(Action enqueue)
    {
        if (!HasAnimationPreview) { enqueue(); return; }
        try
        {
            RenderWithTimelinePreview(() => { enqueue(); return true; }, strict: true);
        }
        catch (Exception ex) when (AnimationEditError(ex) || ex is FormatException or KeyNotFoundException)
        {
            SetStatus(UiText.Format($"无法导出动画画面：{ex.Message}"));
        }
    }

    private void QueueRenderPng()
    {
        if (_project is null) { SetStatus(UiText.Get("请先打开项目")); return; }
        var projectPath = _project.RootPath;
        var fileName = $"渲染-{DateTime.Now:yyyyMMdd-HHmmss}-{++_exportSequence:000}.png";
        var path = Path.Combine(projectPath, "Assets", "Exports", fileName);
        var exportSettings = ResolveRenderSettings(GetActiveRenderCameraObject(),
            _projectSettings.ExportRenderSettings);
        var gate = EvaluateExportGate(exportSettings, path);
        if (!gate.CanQueue) { SetStatus(gate.Reason); return; }
        EnqueueExport(new ExportJob(path, exportSettings) { CameraId = GetActiveRenderCameraObject()?.Id, Camera = GetRenderViewCamera(), CullingMask = GetActiveRenderCullingMask() });
        SetStatus(gate.CanRenderNow ? UiText.Format($"已加入导出队列：{fileName}") : UiText.Format($"已加入导出队列：{fileName}；{gate.Reason}"));
    }

    /// <summary>
    /// 把当前渲染视图的 HDR 累积结果导出为 Radiance .hdr 文件加入导出队列
    /// </summary>
    private void QueueRenderHdr()
    {
        if (_project is null) { SetStatus(UiText.Get("请先打开项目")); return; }
        var projectPath = _project.RootPath;
        var fileName = UiText.Format($"渲染-{DateTime.Now:yyyyMMdd-HHmmss}-{++_exportSequence:000}.hdr");
        var path = Path.Combine(projectPath, "Assets", "Exports", fileName);
        var exportSettings = ResolveRenderSettings(GetActiveRenderCameraObject(),
            _projectSettings.ExportRenderSettings);
        exportSettings.PathTracingEnabled = true; // HDR 必须有线性累积缓冲。
        var gate = EvaluateExportGate(exportSettings, path);
        if (!gate.CanQueue) { SetStatus(gate.Reason); return; }
        EnqueueExport(new ExportJob(path, exportSettings, ExportImageFormat.Hdr) { CameraId = GetActiveRenderCameraObject()?.Id, Camera = GetRenderViewCamera(), CullingMask = GetActiveRenderCullingMask() });
        SetStatus(gate.CanRenderNow ? UiText.Format($"已加入导出队列：{fileName}") : UiText.Format($"已加入导出队列：{fileName}；{gate.Reason}"));
    }

    /// <summary>
    /// 批量出图：为场景中每个相机对象各排一个导出任务，
    /// 所有相机统一使用项目导出配置，并按各自图层遮罩重组渲染世界
    /// </summary>
    private void QueueAllCamerasPng()
    {
        if (_project is not { } project)
        {
            SetStatus(UiText.Get("请先打开项目"));
            return;
        }
        var baseGate = EvaluateExportGate(_projectSettings.ExportRenderSettings);
        if (!baseGate.CanQueue) { SetStatus(baseGate.Reason); return; }

        var cameras = GetRenderCameraObjects();
        if (cameras.Count == 0)
        {
            QueueRenderPng();
            return;
        }

        var baseSettings = _projectSettings.ExportRenderSettings;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (var cameraObject in cameras)
        {
            var component = cameraObject.Components.First(SceneComponentTypes.IsCamera);
            var cameraData = SceneComponentTypes.ReadCamera(component);
            var settings = ResolveRenderSettings(cameraObject, baseSettings);
            var fileName = $"渲染-{SanitizeFileName(cameraObject.Name)}-{stamp}-{++_exportSequence:000}.png";
            EnqueueExport(new ExportJob(Path.Combine(project.AssetsPath, "Exports", fileName), settings)
            {
                CameraId = cameraObject.Id, Camera = ToSceneCamera(cameraObject),
                CameraName = cameraObject.Name,
                CullingMask = cameraData.CullingMask,
            });
        }

        SetStatus(UiText.Format($"已批量入队 {cameras.Count} 个相机的出图任务"));
    }

    internal enum ExportImageFormat { Png, Hdr }

    private VulkanVoxelRenderPipeline? _exportPipeline;
    private VoxelWorld? _exportSnapshotSource;
    private VoxelWorld? _exportSnapshot;
    private int _exportSnapshotVersion = -1;

    private void EnqueueExport(ExportJob job)
    {
        //导出任务必须持有独立快照，避免后续编辑改变排队中的渲染结果
        job.World = GetRenderWorld(job.CullingMask ?? uint.MaxValue);
        if (ReferenceEquals(job.World, _world))
        {
            if (!ReferenceEquals(_exportSnapshotSource, _world) || _exportSnapshotVersion != _world.ContentVersion)
            {
                var snapshot = new VoxelWorld();
                foreach (var item in _world.EnumerateOccupied()) snapshot.Set(item.Coordinate, item.Value);
                _exportSnapshot = snapshot;
                _exportSnapshotSource = _world;
                _exportSnapshotVersion = _world.ContentVersion;
            }
            job.World = _exportSnapshot;
        }
        var (exportSize, exportScale) = ResolveExportCanvas();
        job.Size = exportSize;
        job.Scale = exportScale;
        job.Materials = MaterialAsset.PackTable(_runtimeMaterials);
        job.SurfaceDeposits = CollectSurfaceDeposits(job.CullingMask ?? uint.MaxValue);
        job.ReceiverLayers = NeedsReceiverLayers(job.SurfaceDeposits) && _sceneDocument is not null
            ? _objectVoxels.CaptureReceiverLayers(_sceneDocument, job.CullingMask ?? uint.MaxValue, false) : null;
        job.SceneLights = CollectSceneLights(job.CullingMask ?? uint.MaxValue);
        job.WeatherTime = CurrentSamplingTime;
        job.WaterTime = CurrentWaterSamplingTime;
        job.WaterDuration = _capturePath is null ? PreviewWaterDuration : _captureWaterDuration;
        job.DeviceGeneration = _gpuState.DeviceGeneration;
        job.CameraName ??= GetActiveRenderCameraObject()?.Name ?? UiText.Get("场景视角");
        _exportQueue.Enqueue(job);
    }

    private sealed class ExportJob
    {
        internal ExportJob(string path, RenderSettings settings, ExportImageFormat format = ExportImageFormat.Png)
        { Path = path; Settings = settings; Format = format; }
        internal string Path { get; }
        internal RenderSettings Settings { get; }
        internal ExportImageFormat Format { get; }
        internal VoxelWorld? World { get; set; }
        internal Task<VulkanVoxelRenderPipeline.PreparedWorkset>? PreparedWorksetTask { get; set; }
        internal Vector2 Size { get; set; }
        internal float Scale { get; set; }
        internal float[]? Materials { get; set; }
        internal string? CameraName { get; set; }
        internal StableId? CameraId { get; init; }
        internal string? TimelineAsset { get; init; }
        internal VideoExportBatch? Video { get; init; }
        internal int TimelineFrame { get; init; }
        internal bool TimelineApplied { get; set; }
        internal float WeatherTime { get; set; }
        internal float WaterTime { get; set; }
        internal float WaterDuration { get; set; }
        internal IReadOnlyList<SceneLight>? SceneLights { get; set; }
        internal float[] SurfaceDeposits { get; set; } = [];
        internal Dictionary<VoxelCoord64, byte>? ReceiverLayers { get; set; }
        internal SurfaceReceiverLayerTable? ReceiverTable { get; set; }
        /// <summary>任务归属的设备代次，恢复后需要重新绑定材质与接收层</summary>
        internal int DeviceGeneration { get; set; } = -1;

        /// <summary>任务专属相机；为空表示沿用渲染视图当前相机</summary>
        internal SceneCamera? Camera { get; set; }

        /// <summary>任务专属图层遮罩；有值时按该遮罩重组渲染世界</summary>
        internal uint? CullingMask { get; init; }
    }

    private void DrawInspector()
    {
        if (!_showInspector)
        {
            return;
        }

        var display = ImGui.GetIO().DisplaySize;
        var layout = GetLayoutMetrics(display);
        SetPanelDefaults(new Vector2(display.X - layout.RightWidth, WorkspaceTop + 1F), new Vector2(layout.RightWidth, layout.MainHeight));
        if (_requestedInspectorTab == 0) ImGui.SetNextWindowFocus();
        if (!ImGui.Begin(UiText.Get("检查器##检查器窗口"), PanelWindowFlags))
        {
            if (ImGui.IsWindowCollapsed()) DrawPanelWindowMenu(inspectorPanel: true, closePanel: () => _showInspector = false);
        }
        else
        {
            RegisterWindowGroup("inspector", () => _showInspector = false);
            DrawPanelWindowMenu(inspectorPanel: true, closePanel: () => _showInspector = false);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(UiScale.Px(8F), UiScale.Px(8F)));
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,
                new Vector2(6F, MathF.Max(5F, ImGui.GetFontSize() * .2F)));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1F);
            ImGui.PushStyleColor(ImGuiCol.Button, ToColor(EditorPalette.PanelHeader));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ToColor(EditorPalette.AccentSoft));
            DrawInspectorProperties();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(3);
        }
        ImGui.End();
    }

    private void DrawExtraInspectors()
    {
        foreach (var inspector in _extraInspectors.ToArray())
        {
            ImGui.SetNextWindowSize(new Vector2(420F, 600F), ImGuiCond.FirstUseEver);
            if (inspector.DockId != 0) ImGui.SetNextWindowDockID(inspector.DockId, ImGuiCond.FirstUseEver);
            var mainLock = _inspectorLockedObjectId;
            _inspectorLockedObjectId = inspector.Locked;
            if (ImGui.Begin($"{UiText.Get(inspector.Kind)} {inspector.Id}##ExtraInspector{inspector.Id}", ImGuiWindowFlags.NoCollapse))
            {
                RegisterWindowGroup($"extra{inspector.Id}", () => inspector.Open = false);
                DrawPanelWindowMenu(() => inspector.Open = false);
                DrawExtraWindowContents(inspector.Kind);
            }
            ImGui.End();
            inspector.Locked = _inspectorLockedObjectId;
            _inspectorLockedObjectId = mainLock;
        }
        _extraInspectors.RemoveAll(item => !item.Open);
    }

    private void DrawExtraWindowContents(string kind)
    {
        switch (kind)
        {
            case "检查器": DrawInspectorProperties(); break;
            case "层级": DrawHierarchyContent(); break;
            case "场景": _centerTab = 0; DrawSceneView(); break;
            case "渲染": _centerTab = 1; DrawRenderView(); break;
            case "调色盘": DrawPaletteContents(); break;
            case "项目资产":
                _assetBrowser.Draw(_project, SetStatus, HandleAssetChanged, OpenVoxelAssetStage, InstantiatePrefabAsset,
                    ExportVoxAsset, path => OpenGeneratorAsset(path), ExportQubicleAsset,
                    path => FindOpenAssetReferenceNames(path).Count,
                    FindOpenAssetReferenceNames, OpenPrefabAssetStage, AddVoxelAssetReferenceToScene,
                    path => RequestTimelineSwitch(path));
                break;
            case "渲染配置": DrawConfigurationPanel(); break;
            case "生成器": DrawGeneratorToolbar(); ImGui.Separator(); DrawGeneratorEditor(); ImGui.Separator(); DrawGeneratorParameters(); DrawGeneratorMessage(); break;
            case "体素度量": DrawExtraMeasurements(); break;
            case "性能分析器": DrawExtraPerformance(); break;
        }
    }

    /// <summary>各面板登记的停靠节点：关闭窗口时同一节点的标签页一起关掉</summary>
    private readonly Dictionary<string, (uint Dock, Action Close)> _windowGroupMembers = new(StringComparer.Ordinal);

    /// <summary>把当前窗口登记到它的停靠节点，供“关闭窗口”按节点批量关闭</summary>
    private void RegisterWindowGroup(string key, Action close)
    {
        _windowGroupMembers[key] = (ImGui.GetWindowDockID(), close);
    }

    /// <summary>关闭窗口：同一停靠节点里的其它标签页一起关掉，与 Unity 关闭整个窗口一致</summary>
    private void CloseWindowGroup(Action closeThis)
    {
        var dock = ImGui.GetWindowDockID();
        if (dock != 0)
        {
            foreach (var member in _windowGroupMembers.Values.Where(item => item.Dock == dock).ToArray())
            {
                if (!ReferenceEquals(member.Close, closeThis)) member.Close();
            }
        }

        closeThis();
    }

    /// <summary>
    /// 工具窗口统一入口：不传 p_open，避免 ImGui 自带的叉号与三点按钮并存。
    /// 显隐完全由 close 回调控制，折叠状态下同样补画标题栏按钮。
    /// </summary>
    /// <param name="name">窗口名（可带 ##ID）</param>
    /// <param name="flags">窗口标志</param>
    /// <param name="close">关闭动作</param>
    /// <returns>与 ImGui.Begin 一致：窗口可见且未折叠时返回 true</returns>
    private bool BeginToolWindow(string name, ImGuiWindowFlags flags, Action close)
    {
        var visible = ImGui.Begin(name, flags);
        if (visible)
        {
            RegisterWindowGroup($"tool:{name}", close);
            DrawPanelWindowMenu(close);
        }
        else if (ImGui.IsWindowCollapsed())
        {
            DrawPanelWindowMenu(close);
        }

        return visible;
    }

    /// <summary>窗口标题栏右侧的统一按钮：左边三点是「面板菜单」，右边叉号是「关闭窗口」。
    /// 关闭会连同同一停靠节点的其它标签页一起关掉；折叠状态同样显示这两个按钮。
    /// </summary>
    /// <param name="closePanel">关闭动作，一般只把对应显隐标志置否</param>
    /// <param name="inspectorPanel">是否由检查器请求自动展开菜单</param>
    private void DrawPanelWindowMenu(Action? closePanel = null, bool inspectorPanel = false)
    {
        var dockId = ImGui.GetWindowDockID();
        var position = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var height = MathF.Max(ImGui.GetFrameHeight(), ImGui.GetFontSize());
        // 叉号贴最右，三点在它左侧，两者等宽等高、间距固定
        var rightPadding = ImGui.GetStyle().WindowPadding.X * .5F;
        var closeMin = new Vector2(position.X + size.X - rightPadding - height, position.Y);
        var closeMax = closeMin + new Vector2(height);
        var menuMin = new Vector2(closeMin.X - height - 2F, position.Y);
        var menuMax = menuMin + new Vector2(height);

        // 折叠窗口与悬浮窗口是真实窗口，hover 可靠；停靠标签栏拿不到 ImGui 的 hover，退回几何命中
        var ownerHovered = ImGui.IsWindowHovered();
        bool Hit(Vector2 minimum, Vector2 maximum) =>
            ImGui.IsMouseHoveringRect(minimum, maximum, false) && (ownerHovered || dockId != 0);

        var draw = ImGui.GetWindowDrawList();
        var rounding = ImGui.GetStyle().FrameRounding;
        var menuHovered = Hit(menuMin, menuMax);
        var closeHovered = Hit(closeMin, closeMax);
        var menuOpen = ImGui.IsPopupOpen("##面板菜单");
        var mouseDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        var mouseClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);

        ImGui.PushClipRect(position, position + size, false);
        ImGui.PushID($"PanelHeader{dockId}");

        // 三点：指向/按下/展开三态都要有可见反馈
        if (menuOpen || (menuHovered && mouseDown))
            draw.AddRectFilled(menuMin, menuMax, ToPackedColor(EditorPalette.Pressed), rounding);
        else if (menuHovered)
            draw.AddRectFilled(menuMin, menuMax, ToPackedColor(EditorPalette.Hover), rounding);
        var menuActive = menuHovered || menuOpen;
        var menuColor = ToPackedColor(menuActive ? EditorPalette.Accent : EditorPalette.Text);
        var menuCenter = menuMin + new Vector2(height * .5F);
        var dotRadius = menuActive ? 1.6F : 1.3F;
        for (var i = -1; i <= 1; i++) draw.AddCircleFilled(menuCenter + new Vector2(0F, i * 4F), dotRadius, menuColor);

        // 叉号：同样三态；指向时用强调色，按下更实
        if (closeHovered && mouseDown)
            draw.AddRectFilled(closeMin, closeMax, ToPackedColor(EditorPalette.Pressed), rounding);
        else if (closeHovered)
            draw.AddRectFilled(closeMin, closeMax, ToPackedColor(EditorPalette.Hover), rounding);
        var closeColor = ToPackedColor(closeHovered ? EditorPalette.Accent : EditorPalette.Text);
        var closeCenter = closeMin + new Vector2(height * .5F);
        var arm = MathF.Round(height * .22F);
        draw.AddLine(closeCenter - new Vector2(arm, arm), closeCenter + new Vector2(arm, arm), closeColor, 1.4F);
        draw.AddLine(closeCenter + new Vector2(-arm, arm), closeCenter + new Vector2(arm, -arm), closeColor, 1.4F);

        if (menuHovered || closeHovered) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);

        if (inspectorPanel && _openInspectorPanelMenuRequested)
        {
            ImGui.OpenPopup("##面板菜单");
            _openInspectorPanelMenuRequested = false;
        }

        if (menuHovered && mouseClicked) ImGui.OpenPopup("##面板菜单");
        // 关闭一整组：同一停靠节点里的标签页都关掉
        if (closeHovered && mouseClicked && closePanel is not null) CloseWindowGroup(closePanel);

        ImGui.SetNextWindowPos(menuMin + new Vector2(height, height), ImGuiCond.Appearing, new Vector2(1F, 0F));
        if (ImGui.BeginPopup("##面板菜单"))
        {
            // 添加窗口标签需要把新窗口挂到同一个停靠节点；完全浮动的窗口只提供关闭
            if (dockId != 0)
            {
                if (ImGui.BeginMenu(UiText.Get("常规")))
                {
                    foreach (var name in new[] { "场景", "层级", "检查器", "调色盘", "项目资产" })
                        if (ImGui.MenuItem(UiText.Get(name))) _extraInspectors.Add(new ExtraInspector { Id = ++_nextInspectorId, DockId = dockId, Kind = name });
                    ImGui.EndMenu();
                }
                if (ImGui.BeginMenu(UiText.Get("渲染")))
                {
                    foreach (var name in new[] { "渲染", "渲染配置" })
                        if (ImGui.MenuItem(UiText.Get(name))) _extraInspectors.Add(new ExtraInspector { Id = ++_nextInspectorId, DockId = dockId, Kind = name });
                    ImGui.EndMenu();
                }
                if (ImGui.BeginMenu(UiText.Get("工具")))
                {
                    foreach (var name in new[] { "生成器", "体素度量", "性能分析器" })
                        if (ImGui.MenuItem(UiText.Get(name))) _extraInspectors.Add(new ExtraInspector { Id = ++_nextInspectorId, DockId = dockId, Kind = name });
                    ImGui.EndMenu();
                }
                ImGui.Separator();
            }
            if (closePanel is not null && ImGui.MenuItem(UiText.Get("关闭窗口"))) CloseWindowGroup(closePanel);
            ImGui.EndPopup();
        }

        ImGui.PopID();
        ImGui.PopClipRect();
    }

    private void DrawExportQueueWindow(Vector2 display)
    {
        ImGui.SetNextWindowPos(new Vector2(Math.Max(8F, display.X - 440F),
            Math.Max(8F, display.Y - StatusHeight - 290F)), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(420F, 270F), ImGuiCond.Always);
        var flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings;
        if (!BeginToolWindow(UiText.Get("导出队列##ExportQueueWindow"), flags, () => _exportQueueExpanded = false))
        {
            ImGui.End();
            return;
        }

        ImGui.TextDisabled(UiText.Format($"共 {_exportQueue.Count + (_activeExport is null ? 0 : 1) + _videoEncodings.Count} 个任务"));
        ImGui.Separator();
        foreach (var encoding in _videoEncodings)
        {
            ImGui.PushID(encoding.Batch.OutputPath);
            ImGui.TextWrapped(UiText.Format($"正在编码：{encoding.Batch.OutputPath}"));
            ImGui.SameLine();
            ImGui.BeginDisabled(encoding.Cancellation.IsCancellationRequested);
            if (ImGui.SmallButton(UiText.Get("取消编码"))) encoding.Cancellation.Cancel();
            ImGui.EndDisabled();
            ImGui.PopID();
        }
        if (_activeExport is { } active)
        {
            ImGui.TextUnformatted(UiText.Get("正在导出"));
            ImGui.SameLine();
            if (ImGui.SmallButton(UiText.Get("取消##取消当前导出"))) _cancelActiveExportRequested = true;
            ImGui.TextWrapped(UiText.Format($"相机：{active.CameraName} · {active.Format}\n{active.Path}"));
            ImGui.ProgressBar(ExportProgress(active), new Vector2(-1F, 0F),
                $"{ExportProgress(active) * 100F:0}%");
        }
        else
        {
            ImGui.TextDisabled(UiText.Get("当前没有正在执行的任务"));
        }

        ImGui.Separator();
        ImGui.TextDisabled(UiText.Format($"等待中的任务（{_exportQueue.Count}）"));
        foreach (var job in _exportQueue.ToArray())
        {
            ImGui.PushID(job.Path);
            ImGui.TextWrapped(UiText.Format($"相机：{job.CameraName} · {job.Format}\n{job.Path}"));
            ImGui.SameLine();
            ImGui.ProgressBar(0F, new Vector2(90F, 0F), UiText.Get("等待"));
            ImGui.SameLine();
            if (ImGui.SmallButton(UiText.Get("取消")))
            {
                CancelWaitingExportJob(job);
                //取消视频帧会中止整批，队列已重建，这里只再确保当前项被移除
                _exportQueue = new Queue<ExportJob>(_exportQueue.Where(item => !ReferenceEquals(item, job)));
            }
            ImGui.PopID();
        }
        ImGui.End();
    }

    private float ExportProgress(ExportJob job)
    {
        if (_exportPipeline is null) return 0F;
        if (!job.Settings.PathTracingEnabled)
        {
            var settings = job.Settings;
            if (!settings.SunEnabled || settings.SunShadowMethod != SunShadowMethod.Progressive ||
                settings.ShadowSoftness <= 0.0001F) return 1F;
            return Math.Clamp((float)(_exportPipeline.RealtimeConvergedFrames + 1) /
                Math.Max(1, settings.SunAccumulationFrames), 0F, 1F);
        }
        if (job.Settings.PathMaxAccumulatedSamples <= 0) return 0F;
        return Math.Clamp((float)_exportPipeline.AccumulatedSamples / job.Settings.PathMaxAccumulatedSamples, 0F, 1F);
    }

    /// <summary>
    /// 绘制检查器的对象属性内容
    /// </summary>
    private void DrawInspectorProperties()
    {
        if (HasMultipleSelection)
        {
            DrawMultiSelectionInspector();
            return;
        }

        if (_inspectorLockedObjectId is null && _selectedSceneObjectId is null &&
            (TryDrawSelectedPngInspector() || TryDrawSelectedMaterialInspector() || TryDrawSelectedEnvironmentInspector() ||
             TryDrawSelectedAssetInspector()))
        {
            return;
        }

        var inspectedObjectId = _inspectorLockedObjectId ?? _selectedSceneObjectId;
        var selectedObject = inspectedObjectId is { } selectedObjectId
            ? _sceneDocument?.Objects.FirstOrDefault(item => item.Id == selectedObjectId)
            : null;
        if (selectedObject is null)
        {
            ImGui.TextDisabled(UiText.Get("未选择对象"));
            ImGui.TextDisabled(UiText.Get("在层级或场景中选择一个对象"));
            return;
        }

        // 检查器内容必须由外层统一滚动。组件自身不能用固定高度裁剪，
        // 否则相机的图层等字段会在展开状态下直接消失。
        // 只用纵向滚动：检查器是纵向表单，横向滚动条会因为个别控件差一两像素就常驻，
        // 并反过来把文本换行宽度撑大，造成右侧内容被裁掉
        if (!ImGui.BeginChild("##InspectorScroll", Vector2.Zero, ImGuiChildFlags.None))
        {
            ImGui.EndChild();
            return;
        }




        var hasModelCameraConflict = selectedObject.Components.Any(SceneComponentTypes.IsVoxelModel) &&
                                     selectedObject.Components.Any(SceneComponentTypes.IsCamera);
        var hasGeneratedModelConflict = selectedObject.Components.Any(SceneComponentTypes.IsGeneratedVoxelComponent) &&
                                        selectedObject.Components.Any(SceneComponentTypes.IsVoxelModel);
        if (hasModelCameraConflict)
            ImGui.TextColored(new Vector4(1F, .65F, .2F, 1F), UiText.Get("警告：模型组件与相机组件不能同时挂载"));
        else if (hasGeneratedModelConflict)
            ImGui.TextColored(new Vector4(1F, .65F, .2F, 1F), UiText.Get("警告：模型组件与程序化生成组件不能同时挂载"));
        else if (!string.IsNullOrWhiteSpace(_componentWarning))
            ImGui.TextColored(new Vector4(1F, .65F, .2F, 1F), UiText.Format($"警告：{_componentWarning}"));
        var objectRowHeight = ImGui.GetFrameHeight();
        var objectRowGap = ImGui.GetStyle().ItemSpacing.Y;
        const float objectPadding = 7F;
        var modelObject = selectedObject.Components.Any(SceneComponentTypes.IsVoxelModel);
        var objectHeaderHeight = objectRowHeight + objectPadding * 2F;
        var objectIconSize = objectRowHeight;
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ToColor(EditorPalette.PanelHeader));
        if (ImGui.BeginChild("##InspectorObjectHeader", new Vector2(-1F, objectHeaderHeight),
                ImGuiChildFlags.Borders, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            ImGui.SetCursorPos(new Vector2(8F, objectPadding));
            var visible = selectedObject.Visible;
            var visibilityClicked = DrawHierarchyIconButton("##InspectorObjectVisibility", UiText.Get("对象可见"), UiText.Get("对象隐藏"),
                visible, DrawVisibilityIcon, objectIconSize);
            if (visibilityClicked)
            {
                selectedObject.Visible = !visible;
                MarkSceneDocumentDirty();
                _pipeline?.ResetAccumulation();
                _accumulationSignature = string.Empty;
            }
            ImGui.SameLine();
            var objectName = selectedObject.Name;
            var headerAvailable = ImGui.GetContentRegionAvail().X;
            var layerWidth = Math.Max(ImGui.GetFontSize() * 5F, headerAvailable * 0.34F);
            var layerLabelWidth = ImGui.CalcTextSize(UiText.Get("图层")).X;
            ImGui.SetNextItemWidth(Math.Max(ImGui.GetFontSize() * 3F, headerAvailable - layerWidth - layerLabelWidth - (objectIconSize + 30F)));
            if (ImGui.InputText("##InspectorObjectName", ref objectName, 128, ImGuiInputTextFlags.AutoSelectAll) &&
                !string.IsNullOrWhiteSpace(objectName) && objectName != selectedObject.Name)
            {
                selectedObject.Name = objectName.Trim();
                MarkSceneDocumentDirty();
            }
            ImGui.SameLine(0F, 4F);
            var inspectorLocked = _inspectorLockedObjectId is not null;
            if (DrawHierarchyIconButton("##InspectorObjectSelectable", UiText.Get("锁定检查器"), UiText.Get("解锁检查器"),
                    !inspectorLocked, DrawLockIcon, objectIconSize))
                _inspectorLockedObjectId = inspectorLocked ? null : selectedObject.Id;
            ImGui.SameLine(0F, 6F);
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(UiText.Get("图层"));
            ImGui.SameLine();
            var layerNames = _sceneDocument?.LayerNames ?? ["默认"];
            var currentLayer = Math.Clamp(selectedObject.LayerIndex, 0, layerNames.Count - 1);
            ImGui.SetNextItemWidth(Math.Max(ImGui.GetFontSize() * 4F, ImGui.GetContentRegionAvail().X - 8F));
            if (ImGui.BeginCombo("##InspectorObjectLayer", layerNames[currentLayer]))
            {
                for (var layerIndex = 0; layerIndex < layerNames.Count; layerIndex++)
                {
                    if (ImGui.Selectable($"{layerIndex + 1}. {layerNames[layerIndex]}", layerIndex == currentLayer))
                    {
                        selectedObject.LayerIndex = layerIndex;
                        MarkSceneDocumentDirty();
                        _pipeline?.ResetAccumulation();
                        _accumulationSignature = string.Empty;
                    }
                }

                ImGui.EndCombo();
            }

            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("对象所属图层；相机按图层遮罩决定是否渲染本对象"));

        }
        ImGui.EndChild();
        ImGui.PopStyleColor();
        ImGui.Dummy(new Vector2(0F, UiScale.Px(3F)));
        DrawPrefabInspectorSection(selectedObject);

        var removeComponentIndex = -1;
        if (_inspectorExpansionObjectId != selectedObject.Id)
        {
            _inspectorExpansionObjectId = selectedObject.Id;
            _expandedInspectorComponents.Clear();
            for (var componentIndex = 0; componentIndex < selectedObject.Components.Count; componentIndex++)
            {
                _expandedInspectorComponents.Add(GetInspectorComponentExpansionKey(
                    selectedObject.Components[componentIndex], componentIndex));
            }
        }
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(UiScale.Px(6F), UiScale.Px(3F)));
        for (var componentIndex = 0; componentIndex < selectedObject.Components.Count; componentIndex++)
        {
            var component = selectedObject.Components[componentIndex];
            var definition = SceneComponentTypes.BuiltInDefinitions.FirstOrDefault(item => item.TypeId == component.TypeId);
            var pluginDefinition = _pluginRuntime?.Components.FirstOrDefault(item => item.Id == component.TypeId);
            var label = definition is null
                ? pluginDefinition is null
                    ? UiText.Format($"{SceneComponentTypes.GetDisplayName(component)} · 缺失插件")
                    : pluginDefinition.Name
                : definition.DisplayName;
            ImGui.PushID($"InspectorComponent{componentIndex}");
            var headerMin = ImGui.GetCursorScreenPos();
            var totalHeaderWidth = ImGui.GetContentRegionAvail().X;
            var isTransformComponent = SceneComponentTypes.IsTransform(component);
            var controlHeight = ImGui.GetFrameHeight();
            var menuWidth = Math.Max(28F, ImGui.GetFontSize() * 1.1F);
            var actionWidth = menuWidth + (isTransformComponent ? 8F : controlHeight + 12F);
            var headerWidth = Math.Max(40F, totalHeaderWidth - actionWidth);
            var headerHeight = controlHeight + 8F;
            var headerClicked = ImGui.InvisibleButton("##InspectorComponentHeader", new Vector2(headerWidth, headerHeight));
            var headerMax = headerMin + new Vector2(totalHeaderWidth, headerHeight);
            var expansionKey = GetInspectorComponentExpansionKey(component, componentIndex);
            var expanded = _expandedInspectorComponents.Contains(expansionKey);
            if (headerClicked)
            {
                if (expanded) _expandedInspectorComponents.Remove(expansionKey);
                else _expandedInspectorComponents.Add(expansionKey);
                expanded = !expanded;
            }
            var draw = ImGui.GetWindowDrawList();
            var headerColor = ImGui.IsItemHovered() ? EditorPalette.AccentSoft : EditorPalette.PanelHeader;
            draw.AddRectFilled(headerMin, headerMax, ToPackedColor(headerColor));
            draw.AddLine(new Vector2(headerMin.X, headerMax.Y), headerMax,
                ToPackedColor(EditorPalette.Border));
            var triangleCenter = new Vector2(headerMin.X + 12F, headerMin.Y + headerHeight / 2F);
            if (expanded)
                draw.AddTriangleFilled(triangleCenter + new Vector2(-4F, -2F), triangleCenter + new Vector2(4F, -2F),
                    triangleCenter + new Vector2(0F, 4F), ToPackedColor(EditorPalette.Text));
            else
                draw.AddTriangleFilled(triangleCenter + new Vector2(-2F, -4F), triangleCenter + new Vector2(-2F, 4F),
                    triangleCenter + new Vector2(4F, 0F), ToPackedColor(EditorPalette.Text));
            draw.AddText(headerMin + new Vector2(25F,
                (headerHeight - ImGui.GetTextLineHeight()) * .5F), ToPackedColor(EditorPalette.Text), label);

            var resetComponent = false;
            ImGui.SetCursorScreenPos(new Vector2(headerMax.X - actionWidth,
                headerMin.Y + (headerHeight - controlHeight) * .5F));
            var enabledClicked = false;
            if (!isTransformComponent)
            {
                var enabled = component.Enabled;
                enabledClicked = ImGui.Checkbox("##InspectorComponentEnabled", ref enabled);
                if (enabledClicked && component.Enabled != enabled)
                {
                    component.Enabled = enabled;
                    MarkSceneDocumentDirty();
                    _pipeline?.ResetAccumulation();
                    // 程序化组件启停要同步生成体素：停用即隐藏，启用后按参数重建
                    if (SceneComponentTypes.IsGeneratedVoxelComponent(component))
                    {
                        if (enabled) RebuildGeneratedVoxels(selectedObject, component, string.Empty);
                        else RemoveGeneratedVoxelWorld(selectedObject);
                    }

                    SetStatus(UiText.Format($"{selectedObject.Name} 的{SceneComponentTypes.GetDisplayName(component)}组件已{(enabled ? UiText.Get("启用") : UiText.Get("停用"))}"));
                }
            }
            if (!isTransformComponent) ImGui.SameLine(0F, 4F);
            var menuMin = ImGui.GetCursorScreenPos();
            var menuClicked = ImGui.InvisibleButton("##InspectorComponentMenu", new Vector2(menuWidth, controlHeight));
            var menuMax = ImGui.GetItemRectMax();
            var menuDraw = ImGui.GetWindowDrawList();
            if (ImGui.IsItemHovered())
                menuDraw.AddRectFilled(menuMin, menuMax, ToPackedColor(EditorPalette.AccentSoft), 3F);
            var menuCenter = (menuMin + menuMax) * 0.5F;
            var menuDotColor = ToPackedColor(EditorPalette.Text);
            menuDraw.AddCircleFilled(menuCenter + new Vector2(0F, -5F), 1.6F, menuDotColor, 8);
            menuDraw.AddCircleFilled(menuCenter, 1.6F, menuDotColor, 8);
            menuDraw.AddCircleFilled(menuCenter + new Vector2(0F, 5F), 1.6F, menuDotColor, 8);
            if (menuClicked) ImGui.OpenPopup("##InspectorComponentMenuPopup");
            if (ImGui.BeginPopup("##InspectorComponentMenuPopup"))
            {
                var canResetComponent = definition is not null || pluginDefinition is not null;
                if (ImGui.MenuItem(UiText.Get("恢复默认"), null, false, canResetComponent)) resetComponent = true;
                if (!canResetComponent)
                    ImGui.TextDisabled(UiText.Get("插件未启用时无法恢复默认"));
                ImGui.Separator();
                var canMoveUp = !isTransformComponent && componentIndex > 1;
                var canMoveDown = !isTransformComponent && componentIndex < selectedObject.Components.Count - 1;
                if (ImGui.MenuItem(UiText.Get("上移组件"), null, false, canMoveUp))
                {
                    (selectedObject.Components[componentIndex - 1], selectedObject.Components[componentIndex]) =
                        (selectedObject.Components[componentIndex], selectedObject.Components[componentIndex - 1]);
                    MarkSceneDocumentDirty();
                    _pipeline?.ResetAccumulation();
                    SetStatus(UiText.Format($"已上移{SceneComponentTypes.GetDisplayName(component)}组件"));
                }
                if (ImGui.MenuItem(UiText.Get("下移组件"), null, false, canMoveDown))
                {
                    (selectedObject.Components[componentIndex + 1], selectedObject.Components[componentIndex]) =
                        (selectedObject.Components[componentIndex], selectedObject.Components[componentIndex + 1]);
                    MarkSceneDocumentDirty();
                    _pipeline?.ResetAccumulation();
                    SetStatus(UiText.Format($"已下移{SceneComponentTypes.GetDisplayName(component)}组件"));
                }
                ImGui.Separator();
                ImGui.BeginDisabled(isTransformComponent);
                if (ImGui.MenuItem(UiText.Get("移除组件"))) removeComponentIndex = componentIndex;
                ImGui.EndDisabled();
                if (isTransformComponent) ImGui.TextDisabled(UiText.Get("变换组件不能移除"));
                ImGui.EndPopup();
            }
            ImGui.SetCursorScreenPos(new Vector2(headerMin.X, headerMax.Y));
            if (resetComponent) ResetInspectorComponent(selectedObject, component);
            if (expanded)
            {
                ImGui.Dummy(new Vector2(0F, UiScale.Px(4F)));
                ImGui.Indent(12F);
                DrawComponentSummary(selectedObject, component);
                ImGui.Unindent(12F);
                ImGui.Dummy(new Vector2(0F, UiScale.Px(4F)));
            }
            var cardBottom = ImGui.GetCursorScreenPos().Y;
            draw.AddRect(headerMin, new Vector2(headerMax.X, cardBottom), ToPackedColor(EditorPalette.Border), 2F);
            ImGui.Dummy(new Vector2(0F, Math.Max(4F, ImGui.GetStyle().ItemSpacing.Y)));
            ImGui.PopID();
        }
        ImGui.PopStyleVar();

        if (removeComponentIndex >= 0)
        {
            var removed = selectedObject.Components[removeComponentIndex];
            selectedObject.Components.RemoveAt(removeComponentIndex);
            _componentWarning = null;
            MarkSceneDocumentDirty();
            // 程序化组件删除后生成体素没有归属，一并清掉，避免留下看不见的独立世界
            if (SceneComponentTypes.IsGeneratedVoxelComponent(removed)) RemoveGeneratedVoxelWorld(selectedObject);
            SetStatus(UiText.Format($"已从“{selectedObject.Name}”移除{SceneComponentTypes.GetDisplayName(removed)}组件"));
        }

        // 实例化会替换组件列表，放到组件循环结束后执行，避免遍历中改动集合
        if (_pendingGeneratorBake is { } instantiateTarget)
        {
            _pendingGeneratorBake = null;
            if (selectedObject.Components.Contains(instantiateTarget))
                InstantiateGeneratedVoxels(selectedObject, instantiateTarget, UiText.Get("体素模型"));
        }

        ImGui.Dummy(new Vector2(0F, UiScale.Px(6F)));
        var addWidth = Math.Min(220F, ImGui.GetContentRegionAvail().X);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0F, (ImGui.GetContentRegionAvail().X - addWidth) / 2F));
        ImGui.PushStyleColor(ImGuiCol.Button, ToColor(EditorPalette.PanelHeader));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ToColor(EditorPalette.AccentSoft));
        var addHeight = Math.Max(ImGui.GetFrameHeight() + 8F, ImGui.GetTextLineHeight() + 12F);
        if (ImGui.Button(UiText.Get("添加组件"), new Vector2(addWidth, addHeight)))
        {
            _componentSearch = string.Empty;
            ImGui.OpenPopup("##InspectorAddComponentPopup");
        }
        ImGui.PopStyleColor(2);
        if (ImGui.BeginPopup("##InspectorAddComponentPopup"))
            {
                ImGui.SetNextItemWidth(Math.Max(ImGui.GetFontSize() * 12F, ImGui.GetContentRegionAvail().X));
                ImGui.InputTextWithHint("##ComponentSearch", UiText.Get("搜索组件或分类"), ref _componentSearch, 128, ImGuiInputTextFlags.AutoSelectAll);
                ImGui.Separator();
                var query = _componentSearch.Trim();
                var resultCount = 0;
                string? previousCategory = null;
                foreach (var definition in SceneComponentTypes.BuiltInDefinitions)
                {
                    if (definition.TypeId == SceneComponentTypes.Transform) continue;
                    if (query.Length > 0 && !definition.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        !definition.Category.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        !definition.TypeId.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    resultCount++;
                    if (definition.Category != previousCategory)
                    {
                        if (previousCategory is not null) ImGui.Separator();
                        ImGui.TextDisabled(definition.Category);
                        previousCategory = definition.Category;
                    }

                    var alreadyPresent = selectedObject.Components.Any(item => item.TypeId == definition.TypeId);
                    var hasModel = selectedObject.Components.Any(SceneComponentTypes.IsVoxelModel);
                    var hasGenerated = selectedObject.Components.Any(SceneComponentTypes.IsGeneratedVoxelComponent);
                    var generator = definition.TypeId is SceneComponentTypes.CurveRenderer or SceneComponentTypes.GeometryRenderer
                        or SceneComponentTypes.TreeGenerator or SceneComponentTypes.TileLayer;
                    var reason = alreadyPresent ? UiText.Get("同一对象不能重复添加此组件") :
                        definition.TypeId == SceneComponentTypes.VoxelModel && selectedObject.Components.Any(SceneComponentTypes.IsCamera)
                            ? UiText.Get("模型组件与相机组件不能同时挂载") :
                        definition.TypeId == SceneComponentTypes.VoxelModel && hasGenerated
                            ? UiText.Get("程序化生成组件已经负责产生体素，不能再挂模型组件") :
                        definition.TypeId == SceneComponentTypes.Camera && hasModel
                            ? UiText.Get("相机组件与模型组件不能同时挂载") :
                        generator && (hasModel || hasGenerated)
                            ? UiText.Get("一个对象只能有一个体素来源。可在模型的绘制模式中使用工具，或在新对象上添加生成组件。") : null;
                    ImGui.BeginDisabled(reason is not null);
                    var addSelected = ImGui.Selectable(definition.DisplayName);
                    ImGui.EndDisabled();
                    if (reason is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(reason);
                    if (!addSelected) continue;
                    _componentWarning = null;
                    if (definition.TypeId == SceneComponentTypes.VoxelModel || generator)
                    {
                        selectedObject.Transform.SetGrid(selectedObject.Transform.ToGrid());
                        var transform = selectedObject.Components.FirstOrDefault(SceneComponentTypes.IsTransform);
                        if (transform is not null) transform.Data = JsonSerializer.SerializeToElement(new { kind = "Grid" });
                    }

                    var addedComponent = definition.TypeId switch
                    {
                        SceneComponentTypes.Camera => SceneComponentTypes.CreateCamera(),
                        SceneComponentTypes.Light => SceneComponentTypes.CreateLight(LightComponentData.Default),
                        SceneComponentTypes.ProbeVolume => SceneComponentTypes.CreateProbeVolume(ProbeVolumeComponentData.Default),
                        SceneComponentTypes.PostProcessOverride => SceneComponentTypes.CreatePostProcessOverride(new PostProcessOverrideComponentData()),
                        SceneComponentTypes.WindField => SceneComponentTypes.CreateWindField(new WindFieldComponentData()),
                        SceneComponentTypes.WindReceiver => SceneComponentTypes.CreateWindReceiver(new WindReceiverComponentData()),
                        SceneComponentTypes.PuddleDecal => SceneComponentTypes.CreatePuddleDecal(),
                        SceneComponentTypes.SnowDecal => SceneComponentTypes.CreateSnowDecal(),
                        SceneComponentTypes.Animation => SceneComponentTypes.CreateAnimation(new AnimationComponentData()),
                        SceneComponentTypes.VoxelModel => SceneComponentTypes.CreateVoxelModel(string.Empty, 0, UiText.Get("手动添加"), UiText.Get("模型")),
                        SceneComponentTypes.VoxelSelection => CreateVoxelSelectionForObject(selectedObject),
                        SceneComponentTypes.GeometryRenderer => SceneComponentTypes.CreateGeometryRenderer(new()),
                        SceneComponentTypes.CurveRenderer => SceneComponentTypes.CreateCurveRenderer(
                            CurveRendererComponentData.CreateDefault()),
                        SceneComponentTypes.TreeGenerator => SceneComponentTypes.CreateTreeGenerator(
                            TreeGeneratorComponentData.Default),
                        SceneComponentTypes.TileLayer => SceneComponentTypes.CreateTileLayer(TileLayerComponentData.Default),
                        _ => SceneComponentTypes.CreateTransform(selectedObject.Transform),
                    };
                    selectedObject.Components.Add(addedComponent);
                    _expandedInspectorComponents.Add(GetInspectorComponentExpansionKey(addedComponent, selectedObject.Components.Count - 1));
                    if (SceneComponentTypes.IsGeometryRenderer(addedComponent))
                        RebuildGeneratedVoxels(selectedObject, addedComponent, string.Empty);
                    else if (SceneComponentTypes.IsCurveRenderer(addedComponent))
                        InitializeCurveRendererObject(selectedObject, addedComponent);
                    else if (SceneComponentTypes.IsTreeGenerator(addedComponent))
                        InitializeTreeGeneratorObject(selectedObject, addedComponent);
                    else if (SceneComponentTypes.IsTileLayer(addedComponent))
                        InitializeTileLayerObject(selectedObject, addedComponent);
                    MarkSceneDocumentDirty();
                }

                var pluginHeader = false;
                foreach (var definition in _pluginRuntime?.Components ?? [])
                {
                    if (query.Length > 0 && !definition.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        !definition.Category.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        !definition.Id.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    resultCount++;
                    if (!pluginHeader)
                    {
                        if (previousCategory is not null) ImGui.Separator();
                        ImGui.TextDisabled(UiText.Get("插件组件"));
                        pluginHeader = true;
                    }
                    var alreadyPresent = selectedObject.Components.Any(item => item.TypeId == definition.Id);
                    ImGui.BeginDisabled(alreadyPresent);
                    var addSelected = ImGui.Selectable($"{definition.Name} · {definition.Category}##{definition.Id}");
                    ImGui.EndDisabled();
                    if (alreadyPresent && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(UiText.Get("同一对象不能重复添加此组件"));
                    if (!addSelected) continue;
                    var defaultData = definition.DefaultData.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                        ? JsonSerializer.SerializeToElement(new { })
                        : definition.DefaultData.Clone();
                    selectedObject.Components.Add(new ComponentRecord
                    {
                        TypeId = definition.Id,
                        SchemaVersion = 1,
                        OwnerPluginId = definition.PluginId,
                        Data = defaultData,
                    });
                    MarkSceneDocumentDirty();
                }
                if (resultCount == 0) ImGui.TextDisabled(UiText.Get("没有匹配的组件"));
                ImGui.EndPopup();
            }

        ImGui.EndChild();
    }

    private static string GetInspectorComponentExpansionKey(ComponentRecord component, int componentIndex) =>
        $"{componentIndex}:{component.TypeId}";

    private bool TryDrawSelectedPngInspector()
    {
        try
        {
            var relativePath = _assetBrowser.SelectedAssetPath;
            if (_project is null || !relativePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
            var path = Path.GetFullPath(Path.Combine(_project.AssetsPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(path)) return false;

            if (!string.Equals(_assetPreviewPath, path, StringComparison.OrdinalIgnoreCase))
            {
                if (_assetPreviewTextureId != 0) _imguiRenderer?.UnregisterTexture(_assetPreviewTextureId);
                _assetPreviewTextureId = 0;
                _assetPreviewPath = path;
                if (AppBranding.TryLoadPngPixels(path, out var pixels, out _assetPreviewWidth, out _assetPreviewHeight) && _imguiRenderer is not null)
                {
                    _assetPreviewTextureId = _imguiRenderer.RegisterTexture(pixels, _assetPreviewWidth, _assetPreviewHeight);
                }
            }

            ImGui.Text(UiText.Get("PNG 图像"));
            ImGui.Separator();
            ImGui.TextWrapped(Path.GetFileName(path));
            var info = new FileInfo(path);
            ImGui.TextDisabled(UiText.Format($"尺寸  {_assetPreviewWidth} × {_assetPreviewHeight}"));
            ImGui.TextDisabled(UiText.Format($"大小  {info.Length / 1024F:0.0} KB"));
            ImGui.TextDisabled(UiText.Get("格式  PNG"));
            ImGui.Spacing();
            if (_assetPreviewTextureId != 0)
            {
                var available = ImGui.GetContentRegionAvail().X;
                var width = Math.Min(available, Math.Max(1F, _assetPreviewWidth));
                var height = width * _assetPreviewHeight / Math.Max(1F, _assetPreviewWidth);
                ImGui.Image(_assetPreviewTextureId, new Vector2(width, height));
            }
            else
            {
                ImGui.TextDisabled(UiText.Get("无法读取此 PNG 图像"));
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _assetPreviewPath = string.Empty;
            _assetPreviewTextureId = 0;
            SetStatus(UiText.Format($"PNG 预览失败：{exception.Message}"));
            ImGui.TextDisabled(UiText.Get("无法读取此 PNG 图像"));
            return true;
        }
    }

    private void ResetInspectorComponent(SceneObject sceneObject, ComponentRecord component)
    {
        if (SceneComponentTypes.IsTransform(component))
        {
            if (sceneObject.Transform.Mode == TransformMode.Grid)
                sceneObject.Transform.SetGrid(GridTransform.Identity);
            else
                sceneObject.Transform.SetFree(FreeTransform.Identity);
            UpdateTransformMarker(sceneObject);
        }
        else if (SceneComponentTypes.IsCamera(component))
        {
            SceneComponentTypes.WriteCamera(component, CameraComponentData.Default);
        }
        else if (SceneComponentTypes.IsLight(component))
        {
            SceneComponentTypes.WriteLight(component, LightComponentData.Default);
        }
        else if (SceneComponentTypes.IsPostProcessOverride(component))
        {
            SceneComponentTypes.WritePostProcessOverride(component, new PostProcessOverrideComponentData());
        }
        else if (SceneComponentTypes.IsWindField(component))
        {
            SceneComponentTypes.WriteWindField(component, new WindFieldComponentData());
        }
        else if (SceneComponentTypes.IsWindReceiver(component))
        {
            SceneComponentTypes.WriteWindReceiver(component, new WindReceiverComponentData());
        }
        else if (SceneComponentTypes.IsSurfaceDeposit(component))
        {
            SceneComponentTypes.WriteSurfaceDeposit(component, SceneComponentTypes.IsSnowDecal(component)
                ? SurfaceDepositComponentData.CreateSnow() : SurfaceDepositComponentData.CreatePuddle());
        }
        else if (SceneComponentTypes.IsProbeVolume(component))
        {
            SceneComponentTypes.WriteProbeVolume(component, ProbeVolumeComponentData.Default);
        }
        else if (SceneComponentTypes.IsAnimation(component))
        {
            SceneComponentTypes.WriteAnimation(component, new AnimationComponentData());
        }
        else if (SceneComponentTypes.IsVoxelModel(component))
        {
            SceneComponentTypes.WriteVoxelModel(component, VoxelModelComponentData.Default);
        }
        else if (SceneComponentTypes.IsVoxelSelection(component))
        {
            SceneComponentTypes.WriteVoxelSelection(component, VoxelSelectionComponentData.Default);
            _voxelSelectionCells = [];
            _voxelSelectionObjectId = StableId.Empty;
            _voxelSelectionSignature = string.Empty;
        }
        else if (SceneComponentTypes.IsGeometryRenderer(component))
        {
            SceneComponentTypes.WriteGeometryRenderer(component, new());
            RebuildGeneratedVoxels(sceneObject, component, string.Empty);
        }
        else if (SceneComponentTypes.IsCurveRenderer(component))
        {
            SceneComponentTypes.WriteCurveRenderer(component,
                CurveRendererComponentData.CreateDefault() with { Editing = false });
            RebuildGeneratedVoxels(sceneObject, component, string.Empty);
        }
        else if (SceneComponentTypes.IsTreeGenerator(component))
        {
            SceneComponentTypes.WriteTreeGenerator(component, TreeGeneratorComponentData.Default);
            RebuildGeneratedVoxels(sceneObject, component, string.Empty);
        }
        else
        {
            var definition = _pluginRuntime?.Components.FirstOrDefault(item => item.Id == component.TypeId);
            component.Data = definition is null || definition.DefaultData.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? JsonSerializer.SerializeToElement(new { })
                : definition.DefaultData.Clone();
        }

        MarkSceneDocumentDirty();
        _pipeline?.ResetAccumulation();
        SetStatus(UiText.Format($"已恢复“{sceneObject.Name}”的{SceneComponentTypes.GetDisplayName(component)}组件默认值"));
    }

    // 同一时刻只有一个活动的标签，保留整数调节未满一步的位移。
    private static float _labelRemainder;

    private static float BeginInspectorField(string label, string? tooltip = null, bool draggable = false)
    {
        var start = ImGui.GetCursorPosX();
        var available = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var font = ImGui.GetFontSize();
        var column = Math.Clamp(available * .40F, font * 6.5F, font * 12F);
        var stacked = available - column < font * 8F || ImGui.CalcTextSize(label).X + gap > column;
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
                ToPackedColor(active || hovered ? EditorPalette.Accent : EditorPalette.MutedText), label);
            ImGui.PopID();
        }
        else
        {
            ImGui.TextDisabled(label);
        }

        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
        if (!stacked)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(start + column);
        }
        ImGui.SetNextItemWidth(-1F);
        return dragPixels;
    }

    /// <summary>
    /// 检查器数字框仅编辑文本，拖动左侧标签与空白区域调值
    /// </summary>
    private static bool InspectorDragFloatField(string label, ref float value, float speed, float minimum,
        float maximum, string format = "%.2f", string? tooltip = null) =>
        InspectorDragFloatField(label, tooltip, ref value, speed, minimum, maximum, format);

    /// <summary>浮点字段：标签在前、提示在第二位，方便批量迁移调用</summary>
    private static bool InspectorDragFloatField(string label, string? tooltip, ref float value, float speed,
        float minimum, float maximum, string format = "%.2f")
    {
        var dragPixels = BeginInspectorField(label, tooltip, draggable: true);
        var before = value;
        if (dragPixels != 0) value = Math.Clamp(value + dragPixels * speed, minimum, maximum);
        if (ImGui.InputFloat("##" + label, ref value, 0, 0, format))
            value = float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : before;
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
    private static void DrawInspectorTrack(string label, ref float value, float minimum, float maximum, bool integer = false)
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
            ImGuiSliderFlags.NoInput | (integer ? ImGuiSliderFlags.None : ImGuiSliderFlags.NoRoundToFormat));
        ImGui.PopStyleVar(2);
        if (ImGui.IsItemVisible())
        {
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            var y = MathF.Floor((min.Y + max.Y) * .5F) + .5F;
            // SliderBehavior 在滑道两端各保留 2 个逻辑像素。
            var start = new Vector2(min.X + radius + 2F, y);
            var end = new Vector2(max.X - radius - 2F, y);
            var knob = Vector2.Lerp(start, end, Math.Clamp((value - minimum) / (maximum - minimum), 0F, 1F));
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
        var before = value;
        float pixels = BeginInspectorField(label, tooltip, draggable: true);
        if (pixels != 0) value = Math.Clamp(value + pixels * (maximum-minimum) / 240F, minimum, maximum);
        DrawInspectorTrack(label, ref value, minimum, maximum);
        if (ImGui.InputFloat("##" + label, ref value, 0, 0, format))
            value = float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : before;
        return value != before;
    }

    private static bool InspectorSliderIntField(string label, string? tooltip, ref int value, int minimum, int maximum,
        string format = "%d")
    {
        var before = value;
        float pixels = BeginInspectorField((label + format.Replace("%d", "")).TrimEnd(), tooltip, draggable: true);
        value = Math.Clamp(value + LabelSteps(pixels, MathF.Max(.1F, (maximum-minimum)/240F)), minimum, maximum);
        float slider = value;
        DrawInspectorTrack(label, ref slider, minimum, maximum, integer: true);
        value = (int)MathF.Round(slider);
        if (ImGui.InputInt("##" + label, ref value, 0, 0)) value = Math.Clamp(value, minimum, maximum);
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
        var dragPixels = BeginInspectorField(label, tooltip, draggable: true);
        var changed = ImGui.InputFloat3("##" + label, ref value);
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

        return changed;
    }

    /// <summary>整数字段：带灵敏度参数的调用形式，灵敏度沿用 DragInt 的语义</summary>
    private static bool InspectorDragIntField(string label, string? tooltip, ref int value, float speed, int minimum,
        int maximum)
    {
        var dragPixels = BeginInspectorField(label, tooltip, draggable: true);
        var before = value;
        if (dragPixels != 0) value = (int)Math.Clamp((long)value + LabelSteps(dragPixels, speed), minimum, maximum);
        if (ImGui.InputInt("##" + label, ref value, 0, 0)) value = Math.Clamp(value, minimum, maximum);
        return value != before;
    }

    private static bool InspectorDragIntField(string label, string? tooltip, ref int value, int minimum, int maximum) =>
        InspectorDragIntField(label, tooltip, ref value, 1F, minimum, maximum);

    /// <summary>
    /// 绘制 Unity 风格的体素资产引用字段。字段本身不是文本框，资产路径只能通过项目中的可用资产选择。
    /// </summary>
    private unsafe bool DrawVoxelModelReference(string current, bool hasEmbeddedData, out string selected)
    {
        selected = current;
        var references = GetVoxelModelReferences();
        var known = references.Any(path => string.Equals(path, current, StringComparison.OrdinalIgnoreCase));
        var display = string.IsNullOrWhiteSpace(current)
            ? hasEmbeddedData ? UiText.Get("内嵌数据") : UiText.Get("无引用（选择体素资产）")
            : known
                ? Path.GetFileName(current)
                : UiText.Format($"丢失引用 · {Path.GetFileName(current)}");
        var availableTextWidth = Math.Max(28F, ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() * 1.7F);
        if (ImGui.CalcTextSize(display).X > availableTextWidth)
        {
            while (display.Length > 1 && ImGui.CalcTextSize(display + "…").X > availableTextWidth)
                display = display[..^1];
            display += "…";
        }
        var changed = false;
        ImGui.SetNextItemWidth(-1F);
        if (ImGui.BeginCombo("##InspectorVoxelModelReference", display))
        {
            if (!string.IsNullOrWhiteSpace(current) && !known)
            {
                ImGui.BeginDisabled();
                ImGui.Selectable(UiText.Format($"丢失引用 · {current}"), true);
                ImGui.EndDisabled();
                ImGui.Separator();
            }

            if (ImGui.Selectable(UiText.Get("无引用"), string.IsNullOrWhiteSpace(current)))
            {
                selected = string.Empty;
                changed = true;
            }

            foreach (var reference in references)
            {
                ImGui.PushID(reference);
                var isSelected = string.Equals(reference, current, StringComparison.OrdinalIgnoreCase);
                var name = Path.GetFileName(reference);
                if (ImGui.Selectable(name, isSelected))
                {
                    selected = reference;
                    changed = true;
                }

                if (ImGui.IsItemHovered()) ImGui.SetTooltip(reference);
                ImGui.PopID();
            }

            ImGui.EndCombo();
        }

        if (ImGui.BeginDragDropTarget())
        {
            var payload = ImGui.AcceptDragDropPayload("MVoxelVoxelAsset");
            if (payload.NativePtr != null && !string.IsNullOrEmpty(_assetBrowser.DraggingVoxelAssetPath))
            {
                selected = "Assets/" + _assetBrowser.DraggingVoxelAssetPath;
                changed = true;
            }
            ImGui.EndDragDropTarget();
        }
        if (ImGui.IsItemHovered() && !string.IsNullOrWhiteSpace(current))
            ImGui.SetTooltip(known ? current : UiText.Get("引用的体素资产不存在，请重新选择。"));
        return changed;
    }

    private IReadOnlyList<string> GetVoxelModelReferences()
    {
        if (_project is null) return Array.Empty<string>();
        var root = Path.GetFullPath(_project.AssetsPath);
        if (string.Equals(_voxelModelReferenceCacheRoot, root, StringComparison.OrdinalIgnoreCase))
            return _voxelModelReferenceCache;

        _voxelModelReferenceCacheRoot = root;
        try
        {
            _voxelModelReferenceCache = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(ProjectAssetCatalog.CanReferenceModel)
                .Select(path => "Assets/" + Path.GetRelativePath(root, path).Replace('\\', '/'))
                .OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch (IOException)
        {
            _voxelModelReferenceCache = Array.Empty<string>();
        }
        catch (UnauthorizedAccessException)
        {
            _voxelModelReferenceCache = Array.Empty<string>();
        }

        return _voxelModelReferenceCache;
    }

    private void DrawComponentSummary(SceneObject selectedObject, ComponentRecord component)
    {
        if (SceneComponentTypes.IsTransform(component))
        {
            DrawTransformInputs(selectedObject);
            return;
        }

        if (SceneComponentTypes.IsVoxelModel(component))
        {
            //进入绘制模式后工具可以自由切换，按钮标题只取决于编辑目标是否属于该对象
            var editing = _voxelEditTargetId == selectedObject.Id;
            var pendingEnter = !editing && _pendingDrawModeObjectId == selectedObject.Id;
            if (ImGui.Button(editing ? UiText.Get("退出绘制模式") : pendingEnter ? UiText.Get("取消进入绘制") : UiText.Get("绘制模式"), new Vector2(-1F, 0F)))
            {
                if (editing)
                {
                    _voxelEditTargetId = null;
                    _activeTool = EditorTool.Pick;
                    // 进入绘制模式时收起变换手柄；退出时恢复上一次的变换工具。
                    // 主选中对象在这一进一出之间没有变化，SyncToolModeWithSelection 不会重新推导，
                    // 所以退出分支必须自己把模式还原，否则手柄要等重新选中才会出现
                    _sceneGizmoMode = _lastTransformMode;
                }
                else if (_pendingDrawModeObjectId == selectedObject.Id)
                {
                    // 再次点击取消尚未生效的进入请求，工具保持请求前原样
                    CancelPendingDrawModeRequest();
                    SetStatus(UiText.Get("已取消进入绘制模式"));
                }
                else
                {
                    // 松手后的工作集重算未完成时只登记请求，正式工作集切换后再原子生效
                    RequestEnterVoxelDrawMode(selectedObject);
                }
            }
            if (_voxelEditTargetId == selectedObject.Id) DrawVoxelToolRow();
            var data = SceneComponentTypes.ReadVoxelModel(component);
            BeginInspectorField(UiText.Get("镜像"), UiText.Get("勾选后绕模型局部轴、以包围盒中心翻转体素；操作可撤销，编辑共享资产时保留原始资产。请先将模型缩放恢复为 1。"));
            DrawModelMirrorChecks(selectedObject, component);
            data = SceneComponentTypes.ReadVoxelModel(component);
            BeginInspectorField(UiText.Get("体素数据"), UiText.Get("一个组件对应一份体素数据。可从资产窗口拖入模型，或选择资产；编辑引用实例会转为内嵌数据，保留共享源文件。点击“剥离为独立资产”可把内嵌数据写成外部文件。"));
            var hasEmbeddedData = string.IsNullOrWhiteSpace(data.Model) &&
                (EmbeddedVoxelData.HasData(component) || _objectVoxels.GetOrCreate(selectedObject.Id).OccupiedVoxelCount > 0);
            var changed = DrawVoxelModelReference(data.Model, hasEmbeddedData, out var model);
            if (hasEmbeddedData && string.IsNullOrWhiteSpace(data.Model))
            {
                if (ImGui.Button(UiText.Get("剥离为独立资产"), new Vector2(-1F, 0F)))
                    StripEmbeddedVoxelData(selectedObject, component);
            }
            if (ImGui.BeginPopupContextItem("##VoxelAnimationKeyMenu"))
            {
                if (ImGui.MenuItem(UiText.Get("插入动画关键帧")))
                {
                    InsertInspectorVoxelKey(selectedObject);
                }
                ImGui.EndPopup();
            }

            BeginInspectorField(UiText.Get("排序图层"), UiText.Get("同一坐标按排序图层、排序顺序和层级顺序决定显示优先级。"));
            var sortingLayer = data.SortingLayer;
            if (_sceneDocument is { } sortingDocument && ImGui.BeginCombo("##VoxelSortingLayer", sortingLayer))
            {
                foreach (var layer in sortingDocument.SortingLayerNames)
                {
                    if (ImGui.Selectable(layer, layer == sortingLayer))
                    {
                        data = data with { SortingLayer = layer };
                        SceneComponentTypes.WriteVoxelModel(component, data);
                        MarkSceneDocumentDirty();
                    }
                }
                ImGui.EndCombo();
            }
            BeginInspectorField(UiText.Get("排序顺序"), UiText.Get("同一坐标按排序图层、排序顺序和层级顺序决定显示优先级。"));
            var sortingOrder = data.SortingOrder;
            if (ExpressionInput.Int("##VoxelSortingOrder", ref sortingOrder))
            {
                data = data with { SortingOrder = sortingOrder };
                SceneComponentTypes.WriteVoxelModel(component, data);
                MarkSceneDocumentDirty();
            }
            BeginInspectorField(UiText.Get("体素数量"), UiText.Get("当前模型包含的体素数量。"));
            var voxelCount = _objectVoxels.TryGetWorld(selectedObject.Id, out var objectWorld)
                ? objectWorld.OccupiedVoxelCount : data.VoxelCount;
            ImGui.TextDisabled($"{voxelCount:N0}");
            DrawModelBoolean(selectedObject);
            DrawModelMaterialSlots(selectedObject);
            if (changed)
            {
                ApplyVoxelModelReference(selectedObject, component, model);
            }
            return;
        }

        if (SceneComponentTypes.IsVoxelSelection(component))
        {
            DrawVoxelSelectionComponent(selectedObject, component);
            return;
        }

        if (SceneComponentTypes.IsGeometryRenderer(component))
        {
            DrawGeometryComponent(selectedObject, component);
            return;
        }
        if (SceneComponentTypes.IsCurveRenderer(component))
        {
            DrawCurveRendererComponent(selectedObject, component);
            return;
        }

        if (SceneComponentTypes.IsTreeGenerator(component))
        {
            DrawTreeGeneratorComponent(selectedObject, component);
            return;
        }

        if (SceneComponentTypes.IsTileLayer(component))
        {
            DrawTileLayerComponent(selectedObject, component);
            return;
        }

        if (SceneComponentTypes.IsProbeVolume(component))
        {
            var data = SceneComponentTypes.ReadProbeVolume(component);
            var editing = _selectedSceneObjectId == selectedObject.Id && data.Editing;
            if (ImGui.Button(editing ? UiText.Get("退出探针编辑") : UiText.Get("编辑探针"), new Vector2(-1F, 0F)))
            {
                data = data with { Editing = !editing };
                SceneComponentTypes.WriteProbeVolume(component, data);
                if (!editing) MarkComponentEditingOwner(selectedObject.Id);
                MarkSceneDocumentDirty();
                SetStatus(editing ? UiText.Get("已退出探针编辑") : UiText.Get("已进入探针编辑，可在场景视图调整体积"));
            }
            BeginInspectorField(UiText.Get("自动烘焙"), UiText.Get("开启后，场景体素内容稳定约半秒会自动重烘一次探针；自动结果只在本会话生效，需要写进项目请到探针体积窗口手动生成数据。"));
            var autoBake = data.AutoBake;
            ImGui.BeginDisabled();
            ImGui.Checkbox("##ProbeAutoBake", ref autoBake);
            ImGui.EndDisabled();
            var offsetX = data.OffsetX;
            if (InspectorDragFloatField(UiText.Get("偏移 X"), UiText.Get("探针体积相对对象原点的偏移。视图Gizmo与此值同步。"), ref offsetX, 0.05F)) data = data with { OffsetX = offsetX };
            var offsetY = data.OffsetY;
            if (InspectorDragFloatField(UiText.Get("偏移 Y"), null, ref offsetY, 0.05F)) data = data with { OffsetY = offsetY };
            var offsetZ = data.OffsetZ;
            if (InspectorDragFloatField(UiText.Get("偏移 Z"), null, ref offsetZ, 0.05F)) data = data with { OffsetZ = offsetZ };
            var probeSize = new System.Numerics.Vector3(data.SizeX, data.SizeY, data.SizeZ);
            if (InspectorDragVector3Field(UiText.Get("尺寸 X/Y/Z"), UiText.Get("探针体积范围和自动采样网格尺寸。"), ref probeSize, 0.1F,
                    .1F, 512F))
                data = data with { SizeX = probeSize.X, SizeY = probeSize.Y, SizeZ = probeSize.Z };
            var density = data.Density;
            if (InspectorDragFloatField(UiText.Get("探针密度"), UiText.Get("每格体积内的探针密度，首期烘焙使用规则三维网格。"), ref density,
                    0.05F, 0.05F, 32F)) data = data with { Density = density };
            if (!data.Equals(SceneComponentTypes.ReadProbeVolume(component)))
            {
                SceneComponentTypes.WriteProbeVolume(component, data);
                MarkSceneDocumentDirty();
                _pipeline?.ResetAccumulation();
            }
            return;
        }

        if (SceneComponentTypes.IsAnimation(component))
        {
            DrawAnimationInspector(selectedObject, component);
            return;
        }

        if (SceneComponentTypes.IsSurfaceDeposit(component))
        {
            DrawSurfaceDepositInspector(component);
            return;
        }

        if (SceneComponentTypes.IsPostProcessOverride(component))
        {
            var data = SceneComponentTypes.ReadPostProcessOverride(component);
            var changed = ImGui.Checkbox(UiText.Get("启用局部后处理"), ref data.Enabled);
            changed |= InspectorDragFloatField(UiText.Get("覆盖权重"), UiText.Get("按局部范围影响后处理参数的强度。"), ref data.Weight, .01F, 0F, 1F);
            changed |= InspectorDragFloatField(UiText.Get("曝光偏移"), UiText.Get("局部曝光覆盖，环境雾和天气不在此组件中配置。"), ref data.Exposure, .01F, -16F, 16F);
            changed |= InspectorDragFloatField(UiText.Get("Bloom强度"), UiText.Get("局部辉光强度覆盖。"), ref data.BloomIntensity, .01F, 0F, 8F);
            changed |= InspectorDragFloatField(UiText.Get("Bloom阈值"), UiText.Get("局部辉光亮度阈值。"), ref data.BloomThreshold, .01F, 0F, 8F);
            changed |= InspectorDragFloatField(UiText.Get("Bloom半径"), UiText.Get("局部辉光扩散半径。"), ref data.BloomRadius, .05F, .1F, 64F);
            changed |= InspectorDragFloatField(UiText.Get("暗角"), UiText.Get("局部暗角强度。"), ref data.Vignette, .01F, 0F, 1F);
            if (changed)
            {
                SceneComponentTypes.WritePostProcessOverride(component, data);
                MarkSceneDocumentDirty();
                _pipeline?.ResetAccumulation();
            }
            return;
        }

        if (SceneComponentTypes.IsWindField(component))
        {
            var data = SceneComponentTypes.ReadWindField(component);
            var changed = ImGui.Checkbox(UiText.Get("启用局部风场"), ref data.Enabled);
            changed |= InspectorDragVector3Field(UiText.Get("风向 X/Y/Z"), UiText.Get("局部风力方向，会自动归一化。"), ref data.Direction, .01F);
            changed |= InspectorDragFloatField(UiText.Get("风力强度"), UiText.Get("局部风场基础强度。"), ref data.Strength, .05F, 0F, 1000F);
            changed |= InspectorDragFloatField(UiText.Get("影响范围"), UiText.Get("从风场对象原点开始的球形影响半径。"), ref data.Range, .1F, .01F, 100000F);
            changed |= InspectorDragFloatField(UiText.Get("衰减"), UiText.Get("距离越远风力按此指数衰减。"), ref data.Falloff, .05F, 0F, 8F);
            changed |= ImGui.Checkbox(UiText.Get("启用湍流"), ref data.Turbulence);
            if (data.Turbulence)
            {
                changed |= InspectorDragFloatField(UiText.Get("湍流强度"), UiText.Get("局部风场的动态扰动幅度。"), ref data.TurbulenceStrength, .05F, 0F, 1000F);
            }
            if (changed)
            {
                SceneComponentTypes.WriteWindField(component, data);
                MarkSceneDocumentDirty();
            }
            return;
        }

        if (SceneComponentTypes.IsWindReceiver(component))
        {
            var data = SceneComponentTypes.ReadWindReceiver(component);
            var changed = ImGui.Checkbox(UiText.Get("启用风力接收"), ref data.Enabled);
            changed |= ImGui.Checkbox(UiText.Get("接收全局风"), ref data.ReceiveGlobalWind);
            changed |= ImGui.Checkbox(UiText.Get("接收局部风场"), ref data.ReceiveLocalWind);
            changed |= ImGui.Checkbox(UiText.Get("子对象一并接收"), ref data.IncludeChildren);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("启用后风力接收规则会传播到当前对象下的子对象。"));
            changed |= InspectorDragFloatField(UiText.Get("受力倍率"), UiText.Get("体素模型对风场响应的强度。"), ref data.ForceScale, .05F, 0F, 1000F);
            changed |= InspectorDragFloatField(UiText.Get("阻尼"), UiText.Get("风力响应的速度阻尼。"), ref data.Drag, .01F, 0F, 1F);
            changed |= InspectorDragFloatField(UiText.Get("柔韧度"), UiText.Get("体素模型受风形变的响应程度。"), ref data.Flexibility, .01F, 0F, 1F);
            if (changed)
            {
                SceneComponentTypes.WriteWindReceiver(component, data);
                MarkSceneDocumentDirty();
            }
            return;
        }


        if (SceneComponentTypes.IsCamera(component))
        {
            var data = SceneComponentTypes.ReadCamera(component);
            var fieldOfView = data.FieldOfViewDegrees;
            var nearClip = data.NearClip;
            var farClip = data.FarClip;
            var changed = false;
            var physicalCamera = data.PhysicalCamera;
            BeginInspectorField(UiText.Get("投影方式"), UiText.Get("透视产生近大远小；正交主射线彼此平行、无透视收敛，适合等轴测展示。该设置作用于渲染窗口。"));
            var projectionIndex = _renderSettings.CameraProjection == CameraProjectionMode.Orthographic ? 1 : 0;
            if (ImGui.Combo("##InspectorCameraProjection", ref projectionIndex, UiText.Get("透视 Perspective\0正交 Orthographic\0"), 2))
            {
                _renderSettings.CameraProjection = projectionIndex == 1
                    ? CameraProjectionMode.Orthographic : CameraProjectionMode.Perspective;
                _pipeline?.ResetAccumulation();
            }
            if (projectionIndex == 1)
            {
                var orthoHalfHeight = _renderSettings.CameraOrthoHalfHeight;
                if (InspectorSliderFloatField(UiText.Get("正交半高"), UiText.Get("视口纵向覆盖的世界格半径；数值越大模型越小，横向范围按宽高比自动推导。"),
                        ref orthoHalfHeight, 0.5F, 4096F, UiText.Get("%.1f 格")))
                {
                    _renderSettings.CameraOrthoHalfHeight = orthoHalfHeight;
                    _pipeline?.ResetAccumulation();
                }
            }
            if (!physicalCamera)
            {
                var changedFov = InspectorDragFloatField(UiText.Get("视场角"), UiText.Get("非物理相机使用的垂直视野角度。"), ref fieldOfView, 0.1F, 20F, 120F, "%.1f°");
                changed = changedFov;
            }
            else
            {
                changed = false;
            }
            if (ImGui.Checkbox(UiText.Get("物理相机"), ref physicalCamera))
            {
                data = data with { PhysicalCamera = physicalCamera };
                changed = true;
            }
            changed |= InspectorDragFloatField(UiText.Get("近裁剪"), UiText.Get("相机近平面距离；过近可能导致几何体被裁掉。"), ref nearClip, 0.01F, 0.001F, 1_000_000F, "%.3f");
            changed |= InspectorDragFloatField(UiText.Get("远裁剪"), UiText.Get("相机远平面距离；超过此距离的内容不会显示。"), ref farClip, 1F, 0.002F, 100_000_000F, "%.1f");
            var aaMode = data.RealtimeAntiAliasingPattern == 2 ? 3 : data.RealtimeAntiAliasingSamples == 1 ? 0 : data.RealtimeAntiAliasingPattern + 1;
            BeginInspectorField(UiText.Get("实时抗锯齿"), UiText.Get("FXAA 在显示图上平滑边缘；超采样追踪多条完整光照射线。路径追踪使用独立累积采样。"));
            if (ImGui.Combo("##CameraAAMode", ref aaMode, UiText.Get("关闭\0规则网格超采样\0旋转网格超采样\0FXAA\0"), 4))
            {
                data = data with { RealtimeAntiAliasingSamples = aaMode is 0 or 3 ? 1 : data.RealtimeAntiAliasingSamples == 1 ? 4 : data.RealtimeAntiAliasingSamples, RealtimeAntiAliasingPattern = aaMode == 3 ? 2 : Math.Max(0, aaMode - 1) };
                changed = true;
            }
            if (aaMode is 1 or 2)
            {
                var aaSamples = data.RealtimeAntiAliasingSamples switch { 2 => 0, 8 => 2, 16 => 3, _ => 1 };
                BeginInspectorField(UiText.Get("采样数"), UiText.Get("每像素追踪的射线数，采样数越高开销越大。"));
                if (ImGui.Combo("##CameraAASamples", ref aaSamples, "2×\04×\08×\016×\0", 4))
                {
                    data = data with { RealtimeAntiAliasingSamples = aaSamples switch { 0 => 2, 1 => 4, 2 => 8, _ => 16 } };
                    changed = true;
                }
                var aaSpread = data.RealtimeAntiAliasingSpread;
                if (InspectorDragFloatField(UiText.Get("采样范围"), UiText.Get("控制样本在像素内的分布范围；较小范围保留更多锐度，平滑效果减弱。"), ref aaSpread, .01F, .25F, 1F, "%.2f"))
                {
                    data = data with { RealtimeAntiAliasingSpread = aaSpread };
                    changed = true;
                }
            }
            if (aaMode == 3)
            {
                var threshold = data.FxaaThreshold;
                if (InspectorDragFloatField(UiText.Get("边缘阈值"), UiText.Get("较低的阈值会平滑更多低对比度边缘。"), ref threshold, .002F, .0312F, .333F, "%.3f")) { data = data with { FxaaThreshold = threshold }; changed = true; }
                var strength = data.FxaaStrength;
                if (InspectorDragFloatField(UiText.Get("平滑强度"), UiText.Get("控制边缘平滑的混合比例。"), ref strength, .01F, 0F, 1F)) { data = data with { FxaaStrength = strength }; changed = true; }
            }
            var waterFiltering = data.WaterFootprintFiltering;
            if (InspectorDragFloatField(UiText.Get("水面斜视过滤"), UiText.Get("按相机像素在水面上的方向和大小过滤高频波纹，减轻远处闪烁和条纹；适用于程序化水面，不是纹理采样器的各向异性倍数。"), ref waterFiltering, .02F, 0F, 2F, "%.2f"))
            { data = data with { WaterFootprintFiltering = waterFiltering }; changed = true; }
            var postProcess = data.PostProcess?.Clone() ?? CameraPostProcessStack.Default;
            if (ImGui.CollapsingHeader(UiText.Get("相机后处理"), ImGuiTreeNodeFlags.DefaultOpen))
            {
                changed |= ImGui.Checkbox(UiText.Get("覆盖项目默认后处理"), ref postProcess.OverrideProjectDefaults);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("开启后应用相机后处理；未配置的效果继承项目设置。"));
                foreach (var effect in postProcess.Effects.ToArray())
                {
                    ImGui.PushID(effect.Type.ToString());
                    var enabled = effect.Enabled;
                    if (ImGui.Checkbox(UiText.Get("启用"), ref enabled)) { effect.Enabled = enabled; changed = true; }
                    ImGui.SameLine(); ImGui.Text(effect.Type switch
                    {
                        CameraPostProcessEffectType.AmbientOcclusion => UiText.Get("环境遮蔽"),
                        CameraPostProcessEffectType.VoxelIndirectLight => UiText.Get("体素间接光"),
                        CameraPostProcessEffectType.ProbeVolumeGi => UiText.Get("探针 GI"),
                        CameraPostProcessEffectType.Vignette => UiText.Get("暗角"),
                        CameraPostProcessEffectType.DepthOfField => UiText.Get("景深（路径追踪）"),
                        CameraPostProcessEffectType.ToneMapping => UiText.Get("色调映射"),
                        CameraPostProcessEffectType.Dither => UiText.Get("输出抖动"),
                        CameraPostProcessEffectType.Bloom => UiText.Get("辉光"),
                        CameraPostProcessEffectType.ColorGrading => UiText.Get("色彩调整"),
                        CameraPostProcessEffectType.FilmGrain => UiText.Get("胶片颗粒"),
                        CameraPostProcessEffectType.Posterize => UiText.Get("色阶分离"),
                        CameraPostProcessEffectType.SplitToning => UiText.Get("分离色调"),
                        _ => effect.Type.ToString(),
                    });
                    if (effect.Type == CameraPostProcessEffectType.DepthOfField && !physicalCamera)
                    {
                        BeginInspectorField(UiText.Get("独立景深参数"), UiText.Get("关闭时继承项目的光圈半径和对焦距离。"));
                        changed |= ImGui.Checkbox("##CameraDofOverride", ref effect.OverrideDepthOfFieldParameters);
                        if (effect.OverrideDepthOfFieldParameters)
                        {
                            changed |= InspectorDragFloatField(UiText.Get("光圈半径"), UiText.Get("镜头采样半径；零表示没有景深模糊。"), ref effect.DepthOfFieldAperture, .005F, 0F, .5F, "%.3f");
                            changed |= InspectorDragFloatField(UiText.Get("对焦距离"), UiText.Get("沿相机前向到焦平面的距离。"), ref effect.DepthOfFieldFocusDistance, .1F, .01F, 1_000_000F);
                        }
                    }
                    if (effect.Type is CameraPostProcessEffectType.AmbientOcclusion or CameraPostProcessEffectType.VoxelIndirectLight or CameraPostProcessEffectType.ProbeVolumeGi or CameraPostProcessEffectType.Vignette)
                    {
                        var intensity = effect.Intensity;
                        if (ImGui.DragFloat(UiText.Get("强度"), ref intensity, .01F, 0F, effect.Type is CameraPostProcessEffectType.AmbientOcclusion or CameraPostProcessEffectType.Vignette ? 1F : 4F)) { effect.Intensity = intensity; changed = true; }
                    }
                    else if (!Enum.IsDefined(effect.Type))
                        ImGui.TextDisabled(UiText.Get("该效果尚未接入渲染"));
                    if (effect.Type == CameraPostProcessEffectType.ToneMapping)
                    {
                        var curve = (int)effect.ToneCurve;
                        BeginInspectorField(UiText.Get("色调曲线"), UiText.Get("线性截断、Reinhard、ACES 或 Filmic。"));
                        if (ImGui.Combo("##ToneCurve", ref curve, UiText.Get("线性\0Reinhard\0ACES\0Filmic\0"), 4)) { effect.ToneCurve = (ToneCurve)curve; changed = true; }
                        changed |= InspectorDragFloatField(UiText.Get("曝光偏移（EV）"), UiText.Get("叠加到物理相机或项目曝光；Volume 曝光随后叠加。"), ref effect.ExposureOffset, .02F, -16F, 16F);
                        changed |= InspectorDragFloatField("Gamma", UiText.Get("输出显示 Gamma。"), ref effect.Gamma, .01F, 1F, 3.5F);
                        changed |= InspectorDragFloatField(UiText.Get("白平衡（K）"), UiText.Get("6500 K 为中性。"), ref effect.WhiteBalance, 10F, 1500F, 12000F, "%.0f");
                    }
                    if (effect.Type == CameraPostProcessEffectType.Bloom)
                    {
                        changed |= InspectorDragFloatField(UiText.Get("强度"), UiText.Get("高光辉光强度。"), ref effect.Intensity, .01F, 0F, 2F);
                        changed |= InspectorDragFloatField(UiText.Get("亮度阈值"), UiText.Get("高于阈值的亮部产生辉光；全局 Volume 可以叠加阈值偏移。"), ref effect.Threshold, .01F, 0F, 8F);
                        changed |= InspectorDragFloatField(UiText.Get("半径（像素）"), UiText.Get("辉光扩散范围。"), ref effect.Radius, .1F, 1F, 64F);
                    }
                    if (effect.Type == CameraPostProcessEffectType.ColorGrading)
                    {
                        changed |= InspectorDragFloatField(UiText.Get("饱和度"), UiText.Get("1 为原始饱和度。"), ref effect.Saturation, .01F, 0F, 2.5F);
                        changed |= InspectorDragFloatField(UiText.Get("色相偏移"), UiText.Get("色相旋转角度；相机覆盖启用时不使用项目色相循环。"), ref effect.HueShift, .5F, -180F, 180F, "%.1f°");
                        changed |= InspectorDragFloatField(UiText.Get("对比度"), UiText.Get("1 为原始对比度。"), ref effect.Contrast, .01F, .2F, 2.5F);
                        changed |= InspectorDragFloatField(UiText.Get("亮度"), UiText.Get("1 为原始亮度。"), ref effect.Brightness, .01F, .1F, 3F);
                    }
                    if (effect.Type == CameraPostProcessEffectType.SplitToning)
                    {
                        var shadows = new System.Numerics.Vector3(effect.ShadowR, effect.ShadowG, effect.ShadowB);
                        BeginInspectorField(UiText.Get("暗部颜色"), UiText.Get("暗部的颜色乘数；白色不改变颜色。"));
                        if (DrawColorField("##SplitShadows", ref shadows)) { effect.ShadowR = shadows.X; effect.ShadowG = shadows.Y; effect.ShadowB = shadows.Z; changed = true; }
                        var highlights = new System.Numerics.Vector3(effect.HighlightR, effect.HighlightG, effect.HighlightB);
                        BeginInspectorField(UiText.Get("亮部颜色"), UiText.Get("亮部的颜色乘数；白色不改变颜色。"));
                        if (DrawColorField("##SplitHighlights", ref highlights)) { effect.HighlightR = highlights.X; effect.HighlightG = highlights.Y; effect.HighlightB = highlights.Z; changed = true; }
                        changed |= InspectorDragFloatField(UiText.Get("明暗分界"), UiText.Get("分界越低，越多中间调使用亮部颜色。"), ref effect.ToningBalance, .01F, .05F, .95F);
                        changed |= InspectorDragFloatField(UiText.Get("混合强度"), UiText.Get("0 为原图，1 为完整染色。"), ref effect.Intensity, .01F, 0F, 1F);
                    }
                    if (effect.Type == CameraPostProcessEffectType.FilmGrain)
                    {
                        changed |= InspectorDragFloatField(UiText.Get("强度"), UiText.Get("固定屏幕空间颗粒的强度；不同帧保持稳定。"), ref effect.Intensity, .01F, 0F, 1F);
                        changed |= InspectorDragFloatField(UiText.Get("颗粒尺寸（像素）"), UiText.Get("较大数值形成更粗的颗粒。"), ref effect.Radius, .1F, 1F, 8F);
                    }
                    if (effect.Type == CameraPostProcessEffectType.Posterize)
                    {
                        changed |= InspectorDragIntField(UiText.Get("色阶数"), UiText.Get("每个颜色通道保留的离散亮度级数。"), ref effect.Samples, 1F, 2, 64);
                        changed |= InspectorDragFloatField(UiText.Get("混合强度"), UiText.Get("0 为原图，1 为完全色阶分离。"), ref effect.Intensity, .01F, 0F, 1F);
                    }
                    if (effect.Type == CameraPostProcessEffectType.AmbientOcclusion)
                    {
                        var samples = effect.Samples;
                        if (InspectorDragIntField(UiText.Get("采样数"), UiText.Get("环境遮蔽采样数；更高的值增加渲染开销。"), ref samples, 1F, 4, 64)) { effect.Samples = samples; changed = true; }
                        changed |= InspectorDragFloatField(UiText.Get("遮蔽曲线"), UiText.Get("控制环境遮蔽的明暗分布。"), ref effect.AoPower, .02F, .2F, 4F);
                    }
                    if (ImGui.SmallButton(UiText.Get("删除"))) { postProcess.Effects.Remove(effect); changed = true; }
                    ImGui.PopID();
                }
                if (ImGui.BeginMenu(UiText.Get("添加效果")))
                {
                    foreach (var (type, label) in new[]
                    {
                        (CameraPostProcessEffectType.AmbientOcclusion, UiText.Get("环境遮蔽")),
                        (CameraPostProcessEffectType.VoxelIndirectLight, UiText.Get("体素间接光")),
                        (CameraPostProcessEffectType.ProbeVolumeGi, UiText.Get("探针 GI")),
                        (CameraPostProcessEffectType.Vignette, UiText.Get("暗角")),
                        (CameraPostProcessEffectType.DepthOfField, UiText.Get("景深")),
                        (CameraPostProcessEffectType.ToneMapping, UiText.Get("色调映射")),
                        (CameraPostProcessEffectType.Dither, UiText.Get("输出抖动")),
                        (CameraPostProcessEffectType.Bloom, UiText.Get("辉光")),
                        (CameraPostProcessEffectType.ColorGrading, UiText.Get("色彩调整")),
                        (CameraPostProcessEffectType.FilmGrain, UiText.Get("胶片颗粒")),
                        (CameraPostProcessEffectType.Posterize, UiText.Get("色阶分离")),
                        (CameraPostProcessEffectType.SplitToning, UiText.Get("分离色调")),
                    })
                    {
                        if (postProcess.Find(type) is null && ImGui.MenuItem(label))
                        {
                            postProcess.Effects.Add(type switch
                            {
                                CameraPostProcessEffectType.Bloom => new CameraPostProcessEffect { Type = type, Intensity = .35F, Radius = 12F },
                                CameraPostProcessEffectType.FilmGrain => new CameraPostProcessEffect { Type = type, Intensity = .15F, Radius = 1F },
                                _ => new CameraPostProcessEffect { Type = type },
                            });
                            changed = true;
                        }
                    }
                    ImGui.EndMenu();
                }
            }
            postProcess.Normalize();
            data = data with { FieldOfViewDegrees = fieldOfView, NearClip = nearClip, FarClip = farClip, PostProcess = postProcess };
            if (physicalCamera)
            {
                var focal = data.FocalLengthMillimeters; changed |= InspectorDragFloatField(UiText.Get("焦距（mm）"), UiText.Get("物理镜头焦距，影响视场角。"), ref focal, .1F, 1F, 500F); data = data with { FocalLengthMillimeters = focal };
                var sensor = data.SensorWidthMillimeters; changed |= InspectorDragFloatField(UiText.Get("传感器宽度（mm）"), null, ref sensor, .1F, 1F, 100F); data = data with { SensorWidthMillimeters = sensor };
                var aperture = data.ApertureFStop; changed |= InspectorDragFloatField(UiText.Get("光圈（f）"), null, ref aperture, .05F, .7F, 64F); data = data with { ApertureFStop = aperture };
                var shutter = data.ShutterSpeed; changed |= InspectorDragFloatField(UiText.Get("快门（秒）"), null, ref shutter, .001F, 1F / 8000F, 60F); data = data with { ShutterSpeed = shutter };
                var iso = data.Iso; changed |= InspectorDragFloatField("ISO", null, ref iso, 1F, 25F, 51200F); data = data with { Iso = iso };
                var focus = data.FocusDistance; changed |= InspectorDragFloatField(UiText.Get("对焦距离"), null, ref focus, .1F, .01F, 1000000F); data = data with { FocusDistance = focus };
            }
            var mask = data.CullingMask;
            var layerNames = _sceneDocument?.LayerNames ?? ["默认"];
            var visibleCount = 0;
            for (var layerIndex = 0; layerIndex < layerNames.Count; layerIndex++)
            {
                if ((mask & (1u << layerIndex)) != 0)
                {
                    visibleCount++;
                }
            }

            BeginInspectorField(UiText.Get("渲染图层"), UiText.Get("相机只渲染勾选图层里的对象，其余图层对本相机不可见。"));
            if (ImGui.BeginCombo($"##InspectorCameraLayers", UiText.Format($"{visibleCount}/{layerNames.Count} 可见")))
            {
                if (ImGui.Selectable(UiText.Get("全选")))
                {
                    var all = 0u;
                    for (var layerIndex = 0; layerIndex < Math.Min(layerNames.Count, SceneDocument.MaximumLayerCount); layerIndex++)
                    {
                        all |= 1u << layerIndex;
                    }

                    changed |= all != mask;
                    mask = all;
                }

                if (ImGui.Selectable(UiText.Get("全不选")))
                {
                    changed |= mask != 0u;
                    mask = 0u;
                }

                ImGui.Separator();
                for (var layerIndex = 0; layerIndex < layerNames.Count; layerIndex++)
                {
                    var bit = 1u << layerIndex;
                    var on = (mask & bit) != 0;
                    if (ImGui.Checkbox($"{layerNames[layerIndex]}##InspectorCameraLayer{layerIndex}", ref on))
                    {
                        mask = on ? mask | bit : mask & ~bit;
                        changed = true;
                    }
                }

                ImGui.EndCombo();
            }

            if (changed)
            {
                SceneComponentTypes.WriteCamera(component, data with { CullingMask = mask, PhysicalCamera = physicalCamera });
                MarkSceneDocumentDirty();
                _pipeline?.ResetAccumulation();
            }
            return;
        }

        if (SceneComponentTypes.IsLight(component))
        {
            DrawLightComponentInspector(component);
            return;
        }

        var pluginDefinition = _pluginRuntime?.Components.FirstOrDefault(item => item.Id == component.TypeId);
        if (component.OwnerPluginId is { Length: > 0 } ownerPlugin && pluginDefinition is null)
            ImGui.TextColored(new Vector4(1F, .65F, .25F, 1F), UiText.Format($"插件未启用或未安装：{ownerPlugin}"));
        ImGui.TextDisabled(UiText.Format($"类型 ID  {component.TypeId}"));
        ImGui.TextDisabled(UiText.Format($"来源插件  {component.OwnerPluginId ?? UiText.Get("未知插件")}"));
        var pluginData = component.Data.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? "{}"
            : component.Data.GetRawText();
        if (ImGui.InputTextMultiline(UiText.Get("数据##InspectorPluginComponentData"), ref pluginData,
                16_384, new Vector2(-1F, 108F), ImGuiInputTextFlags.AllowTabInput))
        {
            try
            {
                using var document = JsonDocument.Parse(pluginData);
                component.Data = document.RootElement.Clone();
                _componentWarning = null;
                MarkSceneDocumentDirty();
            }
            catch (JsonException)
            {
                _componentWarning = UiText.Get("插件组件数据必须是合法 JSON");
            }
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("没有专用面板时在此编辑 JSON，保存前会校验格式。"));
    }

    private void RotateModel(SceneObject sceneObject, OrthogonalRotation rotation)
    {
        if (sceneObject.Transform.Mode != TransformMode.Grid) return;
        RotateModelObjectBy90(sceneObject, rotation.Equals(OrthogonalRotation.AroundX90) ? 0 :
            rotation.Equals(OrthogonalRotation.AroundY90) ? 1 : 2);
    }

    private static void UpdateTransformMarker(SceneObject sceneObject)
    {
        var transform = sceneObject.Components.FirstOrDefault(SceneComponentTypes.IsTransform);
        if (transform is not null)
            transform.Data = JsonSerializer.SerializeToElement(new { kind = sceneObject.Transform.Mode.ToString() });
    }

    private void MarkSceneDocumentDirty()
    {
        _sceneDocumentDirty = true;
        _historySceneRevision++;
        // 探针自动烘焙只看这里打出的脏标记，没有编辑就不会去算内容指纹
        _probeSceneSignatureDirty = true;
    }

    /// <summary>
    /// 绘制与检查器并列停靠的渲染配置窗口
    /// </summary>
    private void DrawRenderConfig()
    {
        if (!_showRenderConfig)
        {
            _requestedInspectorTab = null;
            return;
        }

        var display = ImGui.GetIO().DisplaySize;
        var layout = GetLayoutMetrics(display);
        SetPanelDefaults(new Vector2(display.X - layout.RightWidth, WorkspaceTop + 1F), new Vector2(layout.RightWidth, layout.MainHeight));
        if (_requestedInspectorTab == 1) ImGui.SetNextWindowFocus();
        if (!ImGui.Begin(UiText.Get("渲染配置##渲染配置窗口"), PanelWindowFlags))
        {
            if (ImGui.IsWindowCollapsed()) DrawPanelWindowMenu(() => _showRenderConfig = false);
            _requestedInspectorTab = null;
        }
        else
        {
            RegisterWindowGroup("renderConfig", () => _showRenderConfig = false);
            DrawPanelWindowMenu(() => _showRenderConfig = false);
            ImGui.TextColored(ToColor(EditorPalette.Text), UiText.Get("渲染配置"));
            DrawConfigurationPanel();
            if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.IsAnyItemActive())
                _renderSettingsInteractionAt = Environment.TickCount64;
        }
        ImGui.End();
        _requestedInspectorTab = null;
    }

    private void DrawConfigurationPanel()
    {
        DrawSettingsPageHeader(UiText.Get("视口渲染"), UiText.Get("当前项目值 · 实时生效"));
        // 环境是独立窗口，渲染配置只放一个入口按钮，不重复它的参数
        var halfButton = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5F;
        if (ImGui.Button(UiText.Get("打开完整设置"), new Vector2(halfButton, 32F)))
            OpenSettings(1, 1, "project.visual.render");
        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("环境配置"), new Vector2(halfButton, 32F)))
            OpenEnvironmentWindow();

        DrawSettingsSectionHeader(UiText.Get("场景视图辅助显示"));
        ImGui.Checkbox(UiText.Get("显示地面网格##scene"), ref _showGrid);
        DrawVoxelSurfaceGridPreference();
        DrawSettingsSectionHeader(UiText.Get("渲染参数"));
        DrawRenderSettingsPanel();
    }

    private int _projectPathDialogMode;
    private string _projectPathText = string.Empty;
    private string _projectPathError = string.Empty;
    private readonly ProjectLocationForm _locationForm = new();
    private string _projectBrowserPath = string.Empty;
    private string? _projectBrowserSelectedPath;
    private readonly Stack<string> _projectBrowserBack = new();
    private ProjectTemplateId _selectedProjectTemplate = ProjectTemplateId.DefaultRoom;
    private string _projectTemplateAutoName = string.Empty;

    private void DrawProjectAssets()
    {
        if (!_showProjectAssets)
        {
            return;
        }

        var display = ImGui.GetIO().DisplaySize;
        var layout = GetLayoutMetrics(display);
        SetPanelDefaults(new Vector2(layout.LeftWidth, display.Y - layout.AssetsHeight - StatusHeight), new Vector2(display.X - layout.LeftWidth, layout.AssetsHeight));
        if (!ImGui.Begin(UiText.Get("项目资产##资源浏览器"), PanelWindowFlags & ~ImGuiWindowFlags.HorizontalScrollbar))
        {
            if (ImGui.IsWindowCollapsed()) DrawPanelWindowMenu(() => _showProjectAssets = false);
            ImGui.End();
            return;
        }

        RegisterWindowGroup("projectAssets", () => _showProjectAssets = false);
        DrawPanelWindowMenu(() => _showProjectAssets = false);
        _assetBrowser.Draw(_project, SetStatus, HandleAssetChanged, OpenVoxelAssetStage, InstantiatePrefabAsset, ExportVoxAsset, OpenGeneratorAsset,
            ExportQubicleAsset,
            path => FindOpenAssetReferenceNames(path).Count,
            FindOpenAssetReferenceNames, OpenPrefabAssetStage, AddVoxelAssetReferenceToScene,
            path => RequestTimelineSwitch(path));
        var selectedAssetPath = _assetBrowser.SelectedAssetPath;
        if (!string.Equals(selectedAssetPath, _lastAssetSelectionPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastAssetSelectionPath = selectedAssetPath;
            if (selectedAssetPath.Length > 0 && !IsAssetStage)
            {
                _selectedSceneObjectId = null;
                _selectedVoxel = null;
            }
        }

        ImGui.End();
    }

    /// <summary>
    /// 资产文件变更后的统一刷新入口。
    /// </summary>
    private void HandleAssetChanged(ProjectAssetChange change)
    {
        _assetPreviewPath = string.Empty;
        _voxelModelReferenceCacheRoot = null;
        _voxelModelReferenceCache = Array.Empty<string>();
        if (_assetPreviewTextureId != 0)
        {
            _imguiRenderer?.UnregisterTexture(_assetPreviewTextureId);
            _assetPreviewTextureId = 0;
        }

        if (_project is null) return;
        var oldPath = change.OldRelativePath.Replace('\\', '/');
        var newPath = change.NewRelativePath?.Replace('\\', '/');
        // 引用自动跟随：移动或重命名资产时，场景对象与预制体资产内的引用一并改写
        var updatedReferences = 0;
        if (newPath is not null && !string.Equals(oldPath, newPath, StringComparison.Ordinal))
        {
            UpdateEditingAssetPath(oldPath, newPath);
            RemapOpenTimelineAssets(oldPath, newPath);
            if (_sceneDocument is not null)
            {
                var activeReferences = AssetReferences.UpdateReferences(_sceneDocument, oldPath, newPath);
                updatedReferences += activeReferences;
                if (activeReferences > 0) MarkSceneDocumentDirty();
            }
            updatedReferences += UpdateSuspendedSceneReferences(oldPath, newPath);

            updatedReferences += AssetReferences.UpdateProjectReferences(
                _project.AssetsPath, oldPath, newPath);
            SetStatus(updatedReferences > 0
                ? UiText.Format($"已跟随更新 {updatedReferences} 处对 {oldPath} 的引用")
                : UiText.Format($"移动完成；未发现对 {oldPath} 的引用，请检查外部引用是否断链"));
        }
        if (!string.Equals(oldPath, newPath, StringComparison.Ordinal) &&
            string.Equals(oldPath, _activeSceneRelativePath, StringComparison.OrdinalIgnoreCase))
        {
            if (newPath?.EndsWith(".mvox", StringComparison.OrdinalIgnoreCase) == true)
                _activeSceneRelativePath = newPath;
            MarkSuspendedSceneDirty();
        }
        // 已载入对象是独立编辑实例，资产重命名/删除不能重新载入并丢掉未保存体素和历史。
        _pipeline?.ResetAccumulation();

        if (oldPath.EndsWith(".material", StringComparison.OrdinalIgnoreCase) ||
            newPath?.EndsWith(".material", StringComparison.OrdinalIgnoreCase) == true)
        {
            ReloadMaterialTable();
        }
    }

    /// <summary>
    /// 绘制已启用插件注册的面板
    /// </summary>
    private void DrawPluginPanels()
    {
        var panels = _pluginRuntime?.Panels ?? [];
        foreach (var panel in panels)
        {
            if (!_visiblePluginPanels.Contains(panel.Id)) continue;
            if (!BeginToolWindow($"{PluginLabel(panel.PluginId, panel.Name)}##PluginPanel:{panel.Id}", PanelWindowFlags,
                    () => _visiblePluginPanels.Remove(panel.Id)))
            {
                ImGui.End();
                continue;
            }
            ImGui.TextUnformatted(UiText.Format($"插件：{panel.PluginId}"));
            ImGui.Separator();
            ImGui.PushTextWrapPos();
            ImGui.TextUnformatted(string.IsNullOrWhiteSpace(panel.Content) ? UiText.Get("插件未提供面板说明。") : PluginLabel(panel.PluginId, panel.Content));
            ImGui.PopTextWrapPos();
            var commands = _pluginRuntime?.Commands.Where(command => command.PluginId == panel.PluginId).ToArray() ?? [];
            if (commands.Length > 0)
            {
                ImGui.Separator();
                var input = _pluginCommandInputs.GetValueOrDefault(panel.PluginId, "{}");
                ImGui.SetNextItemWidth(-1F);
                if (ImGui.InputTextMultiline($"##PluginArguments:{panel.Id}", ref input, 65536,
                    new Vector2(-1F, ImGui.GetTextLineHeightWithSpacing() * 3F)))
                    _pluginCommandInputs[panel.PluginId] = input;
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("命令参数，使用 JSON 格式；默认为空对象。"));
                foreach (var command in commands)
                {
                    ImGui.PushID(command.Id);
                    if (ImGui.Button(PluginLabel(command.PluginId, command.Name)))
                    {
                        var arguments = input;
                        _pendingActions.Enqueue(() => ExecutePluginCommand(command.Id, arguments));
                    }
                    ImGui.PopID();
                }
            }
            if (_pluginCommandResults.TryGetValue(panel.PluginId, out var result))
            {
                ImGui.Separator();
                ImGui.TextUnformatted(UiText.Get("最近一次命令结果"));
                ImGui.PushTextWrapPos();
                ImGui.TextUnformatted(result);
                ImGui.PopTextWrapPos();
            }
            ImGui.End();
        }
    }

    private void DrawStatusBar()
    {
        var display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(new Vector2(0F, display.Y - StatusHeight), ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(display.X, StatusHeight), ImGuiCond.Always);
        var flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoSavedSettings;
        ImGui.Begin("##MVoxelStatusBar", flags);
        var exportCount = _exportQueue.Count + (_activeExport is null ? 0 : 1) + _videoEncodings.Count;
        var saveState = _project is null ? UiText.Get("未打开项目") : IsAssetStage
            ? UiText.Format($"资产{(_sceneDocumentDirty ? UiText.Get("未保存") : UiText.Get("已保存"))}{(HasSuspendedSceneChanges ? UiText.Get(" · 场景未保存") : "")}")
            : _sceneDocumentDirty ? UiText.Get("未保存") : UiText.Get("已保存");
        var font = ImGui.GetFontSize();
        var draw = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        var indicator = _project is null ? EditorPalette.MutedText :
            _sceneDocumentDirty || HasSuspendedSceneChanges ? EditorPalette.Error : EditorPalette.Success;
        draw.AddCircleFilled(start + new Vector2(font * .45F, font * .5F), font * .27F, ToPackedColor(indicator));
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + font * 1.2F);
        ImGui.TextUnformatted(saveState);
        ImGui.SameLine();
        var statusPosition = ImGui.GetCursorScreenPos();
        var right = ImGui.GetContentRegionAvail().X;
        if (exportCount == 0 && _voxelEditTargetId is { } target && _objectVoxels.TryGetWorld(target, out var world))
        {
            var context = UiText.Get("绘制模式") + "   ·   " + UiText.Format($"体素数 {world.OccupiedVoxelCount:N0}");
            var length = ImGui.CalcTextSize(context).X;
            if (right > length + font * 10)
            {
                draw.AddText(statusPosition + new Vector2(right - length, 0), ToPackedColor(EditorPalette.Accent), context);
                right -= length + font;
            }
        }
        var statusWidth = Math.Max(1F, right - (exportCount > 0 ? 360F : 0F));
        draw.PushClipRect(statusPosition, statusPosition + new Vector2(statusWidth, font), true);
        ImGui.PushStyleColor(ImGuiCol.Text, ToColor(EditorPalette.MutedText));
        ImGui.TextUnformatted(_statusText);
        ImGui.PopStyleColor();
        draw.PopClipRect();
        if (ImGui.IsItemHovered() && ImGui.CalcTextSize(_statusText).X > statusWidth) ImGui.SetTooltip(_statusText);
        if (exportCount > 0)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(Math.Max(8F, display.X - 360F));
            ImGui.TextDisabled(UiText.Format($"导出队列 {exportCount}"));
            ImGui.SameLine();
            var progress = _activeExport is null ? 0F : ExportProgress(_activeExport);
            ImGui.ProgressBar(progress, new Vector2(120F, 0F));
            ImGui.SameLine();
            if (ImGui.SmallButton(_exportQueueExpanded ? UiText.Get("收起") : UiText.Get("展开"))) _exportQueueExpanded = !_exportQueueExpanded;
        }
        ImGui.End();
        if (_exportQueueExpanded && exportCount > 0)
            DrawExportQueueWindow(display);
    }

    private static float MenuHeight => ImGui.GetFrameHeight();
    private static float WorkspaceTop => MenuHeight;
    private static float StatusHeight => ImGui.GetTextLineHeight() + 16F;

    // 浮动时保留标题栏折叠箭头，停靠时由标签栏承担标题；关闭按钮由各面板的 ref 可见性提供
    private ImGuiWindowFlags PanelWindowFlags => ImGuiWindowFlags.HorizontalScrollbar;

    private LayoutMetrics GetLayoutMetrics(Vector2 display)
    {
        var workspace = WorkspaceFor(_layoutPreset);
        var metrics = new LayoutMetrics(workspace.Left, workspace.Right, workspace.Bottom);
        var availableWidth = Math.Max(1F, display.X - metrics.LeftWidth - metrics.RightWidth);
        var availableHeight = Math.Max(1F, display.Y - WorkspaceTop - 1F - StatusHeight - metrics.AssetsHeight);
        return metrics with { CenterWidth = availableWidth, MainHeight = availableHeight };
    }

    private void SetPanelDefaults(Vector2 position, Vector2 size)
    {
        // ImGui 的 SetNextWindowPos 会隐式请求解除停靠。若这里用 ImGuiCond.Always 强制设位置，
        // 切换布局时所有已停靠面板都会被摘出 DockSpace 变成浮动窗口。面板尺寸由 DockSpace ini
        // 的 SizeRef 决定，这里只给首次创建（或用户主动拖出）的浮动窗口一个默认位置与尺寸。
        ImGui.SetNextWindowPos(position, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(size, ImGuiCond.FirstUseEver);
    }

    private void SelectLayout(LayoutPreset preset)
    {
        _layoutPreset = preset;
        _activeLayoutFile = null;
        _activeLayoutName = string.Empty;
        SaveLayoutSelection($"@builtin:{preset}");
        _pendingDockLayoutIni = GetPresetDockLayout(preset);
        _resetDockLayoutRequested = true;
        ApplyPresetPanels(preset);
    }

    private void ApplyPresetPanels(LayoutPreset preset, bool openDiagnostics = true)
    {
        var focus = preset == LayoutPreset.Focus;
        _showModelingTools = _showPaletteWindow = preset is LayoutPreset.Default or LayoutPreset.Painting
            or LayoutPreset.Modeling or LayoutPreset.Assets or LayoutPreset.Generator;
        _showInspector = !focus;
        _showRenderConfig = preset is LayoutPreset.Rendering or LayoutPreset.Lighting;
        _showHierarchy = !focus;
        _showSceneWindow = _showRenderWindow = true;
        _showProjectAssets = !focus && preset is not (LayoutPreset.Painting or LayoutPreset.Lighting);
        _showGeneratorPanel = preset == LayoutPreset.Generator;
        _showEnvironmentWindow = _showProbeVolumeWindow = preset == LayoutPreset.Lighting;
        SetWorkspaceAnimation(preset == LayoutPreset.Animation, preset == LayoutPreset.Timeline);
        if (!openDiagnostics) return;
        _showVoxelMeasurements = preset == LayoutPreset.Analysis;
        _showPerformanceAnalyzer = preset == LayoutPreset.Analysis;
    }

    private void ShowProjectPathDialog(bool create)
    {
        _projectPathDialogMode = create ? 1 : 2;
        if (create) _selectedProjectTemplate = ProjectTemplateId.DefaultRoom;
        _templatePicker.Reset();
        _projectPathText = create
            ? Path.Combine(DefaultProjectRootPath, UiText.Get("新项目"))
            : string.Empty;
        _projectTemplateAutoName = string.Empty;
        if (create)
        {
            _projectPathText = ImGuiWelcomeContent.ApplyTemplateProjectName(_projectPathText,
                _projectTemplateAutoName, ProjectTemplateCatalog.Get(_selectedProjectTemplate).Name, out var autoName);
            _projectTemplateAutoName = autoName ?? string.Empty;
        }
        if (!create)
        {
            var start = Directory.Exists(DefaultProjectRootPath)
                ? DefaultProjectRootPath
                : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _projectBrowserPath = Path.GetFullPath(start);
            _projectBrowserSelectedPath = null;
            _projectBrowserBack.Clear();
        }
        _projectPathError = string.Empty;
    }

    private void DrawProjectPathDialog()
    {
        if (_projectPathDialogMode == 0)
        {
            return;
        }

        var display = ImGui.GetIO().DisplaySize;
        var open = true;
        ImGui.SetNextWindowPos(display / 2F, ImGuiCond.Appearing, new Vector2(0.5F, 0.5F));
        var width = _projectPathDialogMode == 1 ? TemplatePicker.Width : Math.Min(UiScale.Px(680), display.X - UiScale.Px(32));
        var height = Math.Max(1, display.Y - UiScale.Px(32));
        ImGui.SetNextWindowSize(new Vector2(width, _projectPathDialogMode == 2 ? Math.Min(UiScale.Px(610), height) : 0), ImGuiCond.Appearing);
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0), new Vector2(width, height));
        if (ImGui.Begin(_projectPathDialogMode == 1 ? UiText.Get("新建 MVoxel 项目") : _projectPathDialogMode == 3 ? UiText.Get("另存 MVoxel 项目") : UiText.Get("打开 MVoxel 项目"), ref open,
                ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse))
        {
            if (_projectPathDialogMode == 1)
            {
                DrawProjectTemplatePicker();
            }

            if (_projectPathDialogMode is 1 or 3)
            {
                _locationForm.Draw(ref _projectPathText);
            }
            else
            {
                DrawEditorProjectBrowser();
            }
            if (!string.IsNullOrWhiteSpace(_projectPathError))
            {
                ImGui.TextColored(ToColor(EditorPalette.Error), _projectPathError);
            }

            var action = _projectPathDialogMode switch
            {
                1 => UiText.Get("创建项目"), 3 => UiText.Get("另存 MVoxel 项目"), _ => UiText.Get("打开项目")
            };
            if (UiScale.Button(action, 100F, 34F))
            {
                SubmitProjectPath();
            }

            ImGui.SameLine();
            if (UiScale.Button(UiText.Get("取消"), 100F, 34F))
            {
                _projectPathDialogMode = 0;
            }
        }

        ImGui.End();
        if (!open)
        {
            _projectPathDialogMode = 0;
        }
    }

    private void SubmitProjectPath()
    {
        var path = (_projectPathDialogMode == 2 ? _projectBrowserSelectedPath ?? string.Empty : _projectPathText)
            .Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path))
        {
            _projectPathError = _projectPathDialogMode == 2 ? UiText.Get("请先选择一个项目文件夹。") : UiText.Get("请先输入项目文件夹路径。");
            return;
        }

        if (_projectPathDialogMode is 1 or 3 && !_locationForm.TryValidate(path, out _projectPathError)) return;
        if (_projectPathDialogMode == 3) BeginSaveAsProject(path);
        else if (_projectPathDialogMode == 1) BeginCreateProject(path, _selectedProjectTemplate, fromWelcome: false);
        else if (!IsProjectFolder(path)) _projectPathError = UiText.Get("所选文件夹不是 MVoxel 项目（缺少 Project.mvoxproj）。");
        else BeginOpenProject(path, fromWelcome: false);
    }

    private void DrawEditorProjectBrowser()
    {
        ImGui.TextDisabled(_projectBrowserPath);
        ImGui.SameLine();
        if (ImGui.Button("^##EditorBrowserUp", UiScale.Size(34F, 28F))) NavigateEditorProjectUp();
        ImGui.SameLine();
        if (ImGui.Button("<##EditorBrowserBack", UiScale.Size(34F, 28F))) NavigateEditorProjectBack();
        ImGui.BeginChild("##EditorProjectBrowserFolders", new Vector2(0F, 390F), ImGuiChildFlags.Borders);
        try
        {
            var directories = Directory.EnumerateDirectories(_projectBrowserPath)
                .OrderBy(path => Path.GetFileName(path), StringComparer.CurrentCultureIgnoreCase).ToArray();
            foreach (var directory in directories)
            {
                var isProject = IsProjectFolder(directory);
                var selected = string.Equals(_projectBrowserSelectedPath, directory, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(UiText.Format($"目录  {Path.GetFileName(directory)}{(isProject ? UiText.Get("    · MVoxel 项目") : string.Empty)}##{directory}"),
                        selected, ImGuiSelectableFlags.SpanAllColumns, new Vector2(0F, 30F)))
                {
                    _projectBrowserSelectedPath = directory;
                    _projectPathError = string.Empty;
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) EnterEditorProjectDirectory(directory);
                }
            }
            if (directories.Length == 0) ImGui.TextDisabled(UiText.Get("当前文件夹没有可浏览的子文件夹"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ImGui.TextColored(ToColor(EditorPalette.Error), UiText.Get("无法读取当前文件夹：") + exception.Message);
        }
        ImGui.EndChild();
        if (_projectBrowserSelectedPath is not null)
            ImGui.TextDisabled(IsProjectFolder(_projectBrowserSelectedPath) ? UiText.Get("已选择 MVoxel 项目") : UiText.Get("已选择普通文件夹"));
    }

    private void EnterEditorProjectDirectory(string path)
    {
        _projectBrowserBack.Push(_projectBrowserPath);
        _projectBrowserPath = Path.GetFullPath(path);
        _projectBrowserSelectedPath = null;
    }

    private void NavigateEditorProjectBack()
    {
        if (_projectBrowserBack.Count == 0) return;
        _projectBrowserPath = _projectBrowserBack.Pop();
        _projectBrowserSelectedPath = null;
    }

    private void NavigateEditorProjectUp()
    {
        var parent = Directory.GetParent(_projectBrowserPath)?.FullName;
        if (parent is null) return;
        _projectBrowserBack.Push(_projectBrowserPath);
        _projectBrowserPath = parent;
        _projectBrowserSelectedPath = null;
    }

    private static bool IsProjectFolder(string path) =>
        Directory.Exists(path) && File.Exists(Path.Combine(path, ProjectLayout.ProjectFileName));

    private readonly TemplatePicker _templatePicker = new();

    private void DrawProjectTemplatePicker()
    {
        var next = _templatePicker.Draw(_selectedProjectTemplate);
        if (next == _selectedProjectTemplate) return;
        _selectedProjectTemplate = next;
        _projectPathText = ImGuiWelcomeContent.ApplyTemplateProjectName(_projectPathText, _projectTemplateAutoName,
            UiText.Get(ProjectTemplateCatalog.Get(next).Name), out var autoName);
        if (autoName is not null) _projectTemplateAutoName = autoName;
    }

    private static string GetNewProjectPath(string requestedPath)
    {
        if (CanCreateProjectAt(requestedPath)) return requestedPath;

        var parent = Directory.GetParent(requestedPath)?.FullName
                     ?? throw new IOException(UiText.Get("无法为新项目确定父目录"));
        var name = new DirectoryInfo(requestedPath).Name;
        for (var index = 2; index < 10_000; index++)
        {
            var candidate = Path.Combine(parent, $"{name} {index}");
            if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
        }

        throw new IOException(UiText.Get("无法为新项目找到可用的项目文件夹"));
    }

    private static bool CanCreateProjectAt(string path)
    {
        if (File.Exists(path)) return false;
        return !Directory.Exists(path) || !Directory.EnumerateFileSystemEntries(path).Any();
    }

    private void BeginCreateProject(string path, ProjectTemplateId templateId, bool fromWelcome)
    {
        if (DeferProjectReplacement(() => BeginCreateProject(path, templateId, fromWelcome))) return;
        try
        {
            var absolutePath = Path.GetFullPath(path.Trim().Trim('"'));
            absolutePath = GetNewProjectPath(absolutePath);

            var name = new DirectoryInfo(absolutePath).Name;
            if (!_projectOperation.TryStart(
                    UiText.Get("正在创建 MVoxel 项目"),
                    UiText.Get("正在检查项目位置…"),
                    (cancellation, report) =>
                    {
                        using var createPhase = StartupTimeline.Begin(UiText.Get("新建·后台准备"));
                        cancellation.ThrowIfCancellationRequested();
                        report(new BlockingOperationProgress(UiText.Get("正在建立标准资产目录…"), .34F, CanCancel: true));
                        cancellation.ThrowIfCancellationRequested();
                        // 从这里开始由 ProjectLayout 使用原子文件写入
                        // 完成小规模提交比留下半成品项目更安全
                        report(new BlockingOperationProgress(UiText.Get("正在写入项目文件…"), .68F, CanCancel: false));
                        ProjectHandle project;
                        using (StartupTimeline.Begin(UiText.Get("新建·写入项目骨架")))
                        {
                            project = ProjectLayout.Create(absolutePath, name);
                        }

                        Dictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff = null;                        using (StartupTimeline.Begin(UiText.Get("新建·生成模板内容")))
                        {
                            handoff = new Dictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>();
                            ProjectTemplateCatalog.Populate(project, templateId,
                                (detail, fraction, canCancel) => report(new BlockingOperationProgress(detail, fraction, canCancel)),
                                handoff);
                        }

                        using (StartupTimeline.Begin(UiText.Get("新建·写入编辑器设置")))
                        {
                            ApplyNewProjectEditorSettings(project, templateId == ProjectTemplateId.Empty);
                        }

                        // 模板刚写出的内容就在磁盘上，接着在这里读回来：
                        // 交付给界面的已经是解好码、合好世界的完整结果，
                        // 完成回调里不再同步读模型，进度条消失之后也不再卡一下。
                        // 传入手表让预读直接接管模板刚生成的体素，省掉写盘再解析的往返
                        var prepared = PrepareFreshProject(project, cancellation, report, handoff);
                        report(new BlockingOperationProgress(UiText.Get("正在完成项目初始化…"), .98F, CanCancel: false));
                        return prepared;
                    },
                    prepared => OpenProject(prepared.Project, prepared.Models),
                    exception => ShowProjectOperationError(UiText.Get("创建项目失败"), exception, fromWelcome, 1, path),
                    () => SetStatus(UiText.Get("已取消创建项目"))))
            {
                SetStatus(UiText.Get("已有项目操作正在进行"));
                return;
            }

            _projectPathDialogMode = 0;
            _projectPathError = string.Empty;
            SetStatus(UiText.Get("正在创建项目…"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowProjectOperationError(UiText.Get("创建项目失败"), exception, fromWelcome, editorDialogMode: 1, path);
        }
    }

    /// <summary>
    /// 在后台把刚创建好的项目读一遍，交出可直接进编辑器的完整结果
    /// </summary>
    /// <remarks>
    /// 新建后如果不在这里读，界面回调里就要同步读一遍刚写出的模型并合成世界，
    /// 大模板会在进度条消失之后再卡两秒；打开已有项目本来就走这条后台准备流程
    /// </remarks>
    /// <param name="project">刚创建的项目</param>
    /// <param name="cancellation">取消令牌</param>
    /// <param name="report">进度回调</param>
    /// <returns>项目句柄与预读结果</returns>
    private static PreparedProjectLoad PrepareFreshProject(ProjectHandle project,
        CancellationToken cancellation, Action<BlockingOperationProgress> report,
        IReadOnlyDictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff = null)
    {
        try
        {
            return ReadFreshProject(project, cancellation, report, handoff);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
        {
            // 预读失败不该挡住新建：退回应用阶段按需读取，行为与改造前一致
            MVoxelLog.Error("新建项目的体素预读失败，将在应用时重新读取", exception);
            return new PreparedProjectLoad(project, null);
        }
    }

    /// <summary>
    /// 新建项目的后台预读主体
    /// </summary>
    /// <param name="project">刚创建的项目</param>
    /// <param name="cancellation">取消令牌</param>
    /// <param name="report">进度回调</param>
    /// <returns>项目句柄与预读结果</returns>
    private static PreparedProjectLoad ReadFreshProject(ProjectHandle project,
        CancellationToken cancellation, Action<BlockingOperationProgress> report,
        IReadOnlyDictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff)
    {
        report(new BlockingOperationProgress(UiText.Get("正在读取材质表…"), .90F, true));
        IReadOnlyList<MaterialAsset>? materials = null;
        using (StartupTimeline.Begin(UiText.Get("新建·读取材质")))
        {
            try
            {
                materials = MaterialAsset.LoadFromProject(project);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                MVoxelLog.Error("新建项目的材质表预读失败，将在应用时重试", exception);
            }
        }

        report(new BlockingOperationProgress(UiText.Get("正在读取体素资产…"), .92F, true));
        PreloadedModels models;
        using (StartupTimeline.Begin(UiText.Get("新建·预读场景与模型")))
        {
            models = PreloadProjectModels(project, cancellation,
                progress => report(new BlockingOperationProgress(progress.Detail,
                    .92F + progress.Fraction * .06F, progress.CanCancel)),
                materials: materials, handoff: handoff);
        }

        return new PreparedProjectLoad(project, models);
    }

    /// <summary>
    /// 把编辑器默认设置写入新项目。空项目模板还要套用更暗的渲染默认值，
    /// 避免刚创建时相机和光照设置与示例场景不匹配
    /// </summary>
    /// <param name="project">目标项目</param>
    /// <param name="useEmptyTemplateRenderDefaults">是否套用空项目模板的渲染默认值</param>
    private void ApplyNewProjectEditorSettings(ProjectHandle project, bool useEmptyTemplateRenderDefaults)
    {
        var projectSettings = SettingsStore.LoadProject(project);
        projectSettings.ShowGrid = _editorSettings.ShowSceneGrid;
        projectSettings.SceneMoveSpeed = _editorSettings.SceneMoveSpeed;
        projectSettings.SceneNearClip = _editorSettings.SceneNearClip;
        projectSettings.SceneFarClip = _editorSettings.SceneFarClip;
        projectSettings.SceneFieldOfView = _editorSettings.SceneFieldOfView;
        if (useEmptyTemplateRenderDefaults)
        {
            projectSettings.SceneRenderSettings = _editorSettings.SceneRenderSettings.CloneForExport();
            projectSettings.RenderSettings = _editorSettings.RenderViewSettings.CloneForExport();
            projectSettings.RenderSettings.ShowGround = false;
            projectSettings.RenderSettings.SunEnabled = false;
            projectSettings.RenderSettings.SkyAmbient = .16F;
            projectSettings.RenderSettings.PathTracingEnabled = false;
        }
        projectSettings.ExportRenderSettings = _editorSettings.ExportRenderSettings;
        // 硬件加速是项目级设置：新项目默认自动跟随设备能力，用户之后关掉会记在本项目
        projectSettings.RenderSettings.HardwareRayTracingAuto = true;
        projectSettings.ExportRenderSettings.HardwareRayTracingAuto = true;
        SettingsStore.SaveProject(project, projectSettings);
    }

    /// <summary>
    /// 以 MagicaVoxel .vox 文件为内容创建项目：项目名取文件名，位置取默认项目根目录
    /// </summary>
    /// <param name="voxFilePath">MagicaVoxel 文件路径</param>
    /// <param name="fromWelcome">是否由欢迎界面发起，用于失败后回到对应入口</param>
    /// <summary>
    /// 记住最近打开项目所在的父目录，作为新建项目与“从 vox 新建”的默认位置
    /// </summary>
    /// <param name="projectRoot">项目根目录</param>
    private void RememberProjectDirectory(string projectRoot)
    {
        var full = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(full);
        if (string.IsNullOrWhiteSpace(parent)) return;
        var current = (_editorSettings.ProjectRootPath ?? string.Empty).Trim().Trim('"');
        if (string.Equals(current, parent, StringComparison.OrdinalIgnoreCase)) return;
        _editorSettings.ProjectRootPath = parent;
        SaveEditorSettings();
        MVoxelLog.Info($"已把默认项目目录更新为：{parent}");
    }

    private void BeginCreateVoxProject(string voxFilePath, bool fromWelcome)
    {
        if (DeferProjectReplacement(() => BeginCreateVoxProject(voxFilePath, fromWelcome))) return;
        try
        {
            var absoluteVoxPath = Path.GetFullPath(voxFilePath.Trim().Trim('"'));
            if (!File.Exists(absoluteVoxPath))
            {
                ShowProjectOperationError(UiText.Get("新建项目失败"),
                    new FileNotFoundException(UiText.Format($"MagicaVoxel 文件不存在：{absoluteVoxPath}"), absoluteVoxPath),
                    fromWelcome, editorDialogMode: 1, absoluteVoxPath);
                return;
            }

            if (!string.Equals(Path.GetExtension(absoluteVoxPath), ".vox", StringComparison.OrdinalIgnoreCase))
            {
                ShowProjectOperationError(UiText.Get("新建项目失败"),
                    new InvalidDataException(UiText.Format($"只支持 MagicaVoxel .vox 文件：{Path.GetFileName(absoluteVoxPath)}")),
                    fromWelcome, editorDialogMode: 1, absoluteVoxPath);
                return;
            }

            var projectName = Path.GetFileNameWithoutExtension(absoluteVoxPath).Trim();
            if (projectName.Length == 0) projectName = UiText.Get("导入模型");
            var absolutePath = GetNewProjectPath(Path.Combine(DefaultProjectRootPath, projectName));
            //路径是本次新建的空文件夹时，导入失败要把它删掉，避免留下半个项目占用名字
            var projectFolderExisted = Directory.Exists(absolutePath);
            if (!_projectOperation.TryStart(
                    UiText.Get("正在从 MagicaVoxel 文件创建项目"),
                    UiText.Get("正在检查 MagicaVoxel 文件…"),
                    (cancellation, report) =>
                    {
                        using var createPhase = StartupTimeline.Begin(UiText.Get("新建·后台准备"));
                        cancellation.ThrowIfCancellationRequested();
                        report(new BlockingOperationProgress(UiText.Get("正在建立标准资产目录…"), .34F, CanCancel: true));
                        cancellation.ThrowIfCancellationRequested();
                        report(new BlockingOperationProgress(UiText.Get("正在写入项目文件…"), .62F, CanCancel: false));
                        ProjectHandle project;
                        using (StartupTimeline.Begin(UiText.Get("新建·写入项目骨架")))
                        {
                            project = ProjectLayout.Create(absolutePath, new DirectoryInfo(absolutePath).Name);
                        }

                        Dictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff = null;
                        try
                        {
                            using (StartupTimeline.Begin(UiText.Get("新建·生成模板内容")))
                            {
                                handoff = [];
                                ProjectTemplateCatalog.PopulateFromVox(project, absoluteVoxPath,
                                    (detail, fraction, canCancel) => report(new BlockingOperationProgress(detail, fraction, canCancel)),
                                    handoff);
                            }

                            using (StartupTimeline.Begin(UiText.Get("新建·写入编辑器设置")))
                            {
                                ApplyNewProjectEditorSettings(project, useEmptyTemplateRenderDefaults: false);
                            }
                        }
                        catch
                        {
                            if (!projectFolderExisted) TryDeleteDirectory(absolutePath);
                            throw;
                        }

                        var prepared = PrepareFreshProject(project, cancellation, report, handoff);
                        report(new BlockingOperationProgress(UiText.Get("正在完成项目初始化…"), .98F, CanCancel: false));
                        return prepared;
                    },
                    prepared => OpenProject(prepared.Project, prepared.Models),
                    exception => ShowProjectOperationError(UiText.Get("创建项目失败"), exception, fromWelcome, 1, absolutePath),
                    () => SetStatus(UiText.Get("已取消创建项目"))))
            {
                SetStatus(UiText.Get("已有项目操作正在进行"));
                return;
            }

            _projectPathDialogMode = 0;
            _projectPathError = string.Empty;
            SetStatus(UiText.Format($"正在用 {Path.GetFileName(absoluteVoxPath)} 创建项目…"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            ShowProjectOperationError(UiText.Get("创建项目失败"), exception, fromWelcome, editorDialogMode: 1, voxFilePath);
        }
    }

    /// <summary>
    /// 尽力删除本次新建的项目文件夹，失败时保留现场供用户手动处理
    /// </summary>
    /// <param name="path">项目根目录</param>
    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MVoxelLog.Warn($"清理未完成的项目文件夹失败：{path}，{exception.Message}");
        }
    }

    private void BeginOpenProject(string path, bool fromWelcome)
    {
        if (DeferProjectReplacement(() => BeginOpenProject(path, fromWelcome))) return;
        try
        {
            var absolutePath = Path.GetFullPath(path.Trim().Trim('"'));
            if (!_projectOperation.TryStart(
                    UiText.Get("正在加载 MVoxel 项目"),
                    UiText.Get("正在检查项目文件…"),
                    (cancellation, report) =>
                    {
                        using var openPhase = StartupTimeline.Begin(UiText.Get("打开·后台准备"));
                        cancellation.ThrowIfCancellationRequested();
                        report(new BlockingOperationProgress(UiText.Get("正在读取项目清单…"), .18F, CanCancel: true));
                        ProjectHandle project;
                        using (StartupTimeline.Begin(UiText.Get("打开·读取清单")))
                        {
                            project = ProjectLayout.Open(absolutePath);
                        }

                        cancellation.ThrowIfCancellationRequested();
                        // 材质表先读：模型预读要用它构建运行时槽位映射，
                        // 才能在后台把场景视图世界也一并合成好
                        report(new BlockingOperationProgress(UiText.Get("正在读取材质表…"), .20F, true));
                        IReadOnlyList<MaterialAsset>? materials = null;
                        using (StartupTimeline.Begin(UiText.Get("打开·读取材质")))
                        {
                            try
                            {
                                materials = MaterialAsset.LoadFromProject(project);
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                            {
                                MVoxelLog.Error("材质表预读失败，将在应用时重试", exception);
                            }
                        }

                        cancellation.ThrowIfCancellationRequested();
                        report(new BlockingOperationProgress(UiText.Get("正在读取体素资产…"), .22F, CanCancel: true));
                        void ReportModels(BlockingOperationProgress progress) => report(progress with
                        {
                            Fraction = .18F + (progress.Fraction - .18F) * .65F,
                        });

                        var preload = PreloadForOpen(project, cancellation, ReportModels, materials);

                        cancellation.ThrowIfCancellationRequested();
                        report(new BlockingOperationProgress(UiText.Get("正在启动项目插件…"), .88F, true));
                        var runtime = new PluginScriptRuntime();
                        try
                        {
                            using (StartupTimeline.Begin(UiText.Get("打开·启动插件")))
                            {
                                runtime.Activate(project, TimeSpan.FromSeconds(2), cancellation);
                            }

                            cancellation.ThrowIfCancellationRequested();
                            report(new BlockingOperationProgress(UiText.Get("正在应用编辑器工作区…"), .96F, false));
                            return new PreparedOpenProject(project, preload, materials, runtime);
                        }
                        catch { runtime.Dispose(); throw; }
                    },
                    prepared => OpenProject(prepared.Project, prepared.Models, prepared),
                    exception => ShowProjectOperationError(UiText.Get("打开项目失败"), exception, fromWelcome, 2, path),
                    () => SetStatus(UiText.Get("已取消加载项目"))))
            {
                SetStatus(UiText.Get("已有项目操作正在进行"));
                return;
            }

            _projectPathDialogMode = 0;
            _projectPathError = string.Empty;
            SetStatus(UiText.Get("正在加载项目…"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowProjectOperationError(UiText.Get("打开项目失败"), exception, fromWelcome, editorDialogMode: 2, path);
        }
    }

    private void BeginDiagnosticLoad()
    {
        _projectOperation.TryStart(
            UiText.Get("正在加载项目资产"),
            UiText.Get("正在准备加载诊断…"),
            (cancellation, report) =>
            {
                for (var step = 1; step <= 8; step++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    Thread.Sleep(38);
                    report(new BlockingOperationProgress(UiText.Format($"正在加载资产索引（{step}/8）…"), .10F + step * .10F, CanCancel: true));
                }

                return true;
            },
            _ => SetStatus(UiText.Get("加载诊断已完成")),
            exception => SetStatus(UiText.Format($"加载诊断失败：{exception.Message}")),
            () => SetStatus(UiText.Get("加载诊断已取消")));
    }

    private static string FindStartupSceneRelativePath(ProjectHandle project)
    {
        const string main = "Scenes/主场景.mvox";
        var example = "Scenes/" + ExampleSceneTemplate.FileName;
        if (File.Exists(Path.Combine(project.AssetsPath, main.Replace('/', Path.DirectorySeparatorChar)))) return main;
        if (File.Exists(Path.Combine(project.AssetsPath, example.Replace('/', Path.DirectorySeparatorChar)))) return example;
        if (!Directory.Exists(project.AssetsPath)) return main;
        var found = Directory.EnumerateFiles(project.AssetsPath, "*.mvox", new EnumerationOptions
        {
            RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true,
        }).Min(StringComparer.OrdinalIgnoreCase);
        return found is null ? main : Path.GetRelativePath(project.AssetsPath, found).Replace('\\', '/');
    }

    /// <summary>
    /// 打开项目时预读正式场景与模型文件；崩溃后按最近一次成功保存的项目内容普通打开
    /// </summary>
    /// <param name="project">目标项目</param>
    /// <param name="cancellation">取消令牌</param>
    /// <param name="report">进度回调</param>
    /// <param name="materials">项目材质资产，可为空</param>
    /// <returns>要显示的那个场景的预读结果</returns>
    private static PreloadedModels PreloadForOpen(ProjectHandle project, CancellationToken cancellation,
        Action<BlockingOperationProgress> report, IReadOnlyList<MaterialAsset>? materials)
    {
        using (StartupTimeline.Begin(UiText.Get("打开·预读场景与模型")))
        {
            return PreloadProjectModels(project, cancellation, report, materials: materials);
        }
    }

    private void OpenProject(ProjectHandle project, PreloadedModels? preloadedModels = null, PreparedOpenProject? prepared = null)
    {
        using var applyPhase = StartupTimeline.Begin(UiText.Get("打开·应用项目状态"));
        CancelPendingDrawModeRequest();
        _worldLoadFailed = false;
        ResetGeneratorPanel();
        _pluginRuntime?.Dispose();
        _pluginCommandResults.Clear();
        _pluginCommandInputs.Clear();
        _pluginRuntime = prepared?.Runtime ?? new PluginScriptRuntime();
        ResetProjectAnimation();
        ResetTimelineWeather();
        _project = project;
        _activeSceneRelativePath = preloadedModels?.ScenePath ?? FindStartupSceneRelativePath(project);
        _assetBrowser.Reset();
        _assetBrowser.EditingAssetPath = string.Empty;
        _assetStageCameras.Clear();
        _voxelModelReferenceCacheRoot = null;
        _voxelModelReferenceCache = Array.Empty<string>();
        _lastAssetSelectionPath = string.Empty;
        RecentProjects.Record(project);
        // 记住项目所在目录，新建项目与“从 vox 新建”默认就落到这里
        RememberProjectDirectory(project.RootPath);
        try
        {
            LoadProjectSettings(project);
        }
        catch (InvalidDataException exception)
        {
            _pluginRuntime.Dispose();
            _pluginRuntime = null;
            _project = null;
            ReleaseRenderSnapshot();
            _statusText = UiText.Format($"项目设置格式不受支持：{exception.Message}");
            SetStatus(_statusText);
            RequestWelcomeWindow();
            return;
        }
        // 打开项目后尚未修改，自动保存计时从首次出现未保存修改时开始
        _autoSaveDeadlineMs = 0;
        _autoSaveQueued = false;
        LoadWorldForProject(project, preloadedModels);
        var synchronizedPrefabs = SyncPendingPrefabRevisions();
        if (synchronizedPrefabs > 0) MVoxelLog.Info($"已合并 {synchronizedPrefabs} 个场景预制体实例的资产更新");
        _activeTool = EditorTool.Pick;
        _voxelEditTargetId = null;
        _inspectorLockedObjectId = null;
        if (prepared?.Materials is { } openMaterials)
        {
            ApplyPreloadedMaterials(openMaterials, prepared.Models.MaterialMap);
        }
        else if (preloadedModels?.Materials is { } freshMaterials)
        {
            ApplyPreloadedMaterials(freshMaterials, preloadedModels.MaterialMap);
        }
        else ReloadMaterialTable();
        if (prepared is null) _pluginRuntime.Activate(project, TimeSpan.FromSeconds(2));
        _statusText = _sceneValidationErrors.Count == 0
            ? UiText.Format($"已打开项目：{project.Manifest.Name}")
            : UiText.Format($"已打开项目：{project.Manifest.Name}（主场景存在 {_sceneValidationErrors.Count} 个结构问题：{_sceneValidationErrors[0]}）");
        ProjectOpened?.Invoke(this, EventArgs.Empty);
        StartupTimeline.Mark(StartupTimeline.MilestoneProjectReady);
    }

    private bool TryOpenProject(string path, bool showError)
    {
        try
        {
            OpenProject(ProjectLayout.Open(path));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException)
        {
            _statusText = UiText.Get("项目不可用");
            if (showError)
            {
                ShowProjectError(UiText.Get("打开项目失败"), exception);
            }

            return false;
        }
    }

    private void CloseProject()
    {
        CancelPendingDrawModeRequest();
        CloseMcImport();
        _pickWorld = null;
        _worldLoadFailed = false;
        _pluginRuntime?.Dispose();
        _pluginRuntime = null;
        SaveProjectSettings();
        ResetProjectAnimation();
        ResetTimelineWeather();
        _project = null;
        ReleaseRenderSnapshot();
        _lastProjectSettingsSnapshot = string.Empty;
        _sceneDocument = null;
        _activeSceneRelativePath = "Scenes/主场景.mvox";
        _sceneDocumentDirty = false;
        _renderCameraId = null;
        _renderOrbitAnchor = null;
        _renderCameraInitialFramePending = true;
        _assetBrowser.Reset();
        _assetBrowser.EditingAssetPath = string.Empty;
        _assetStageCameras.Clear();
        _lastAssetSelectionPath = string.Empty;
        _pluginCommandResults.Clear();
        _pluginCommandInputs.Clear();
        ResetGeneratorPanel();
        _world = new VoxelWorld();
        _layerOwnership.Clear();
        _objectVoxels.Clear();
        _voxelHistory.Clear();
        _selectedVoxel = null;
        _selectedSceneObjectId = null;
        _pinnedVoxelModelId = null;
        _palette = EditorPalettes.ResolveEditorPalette();
        _paletteIsProjectLevel = false;
        _selectedProjectPalettePath = EditorPalettes.ProjectPaletteRelativePath;
        _autoSaveDeadlineMs = 0;
        _autoSaveQueued = false;
        ApplyEditorSettingsToUi();
        SyncSettingsToggles();
        _statusText = UiText.Get("已关闭项目");
        RequestWelcomeWindow();
    }

    private bool _closeProjectDialogRequested;
    /// <summary>退出确认框是否处于待处理状态，供自动化读取与回答</summary>
    private bool _exitDialogOpen;
    private bool _exitDialogResolved;
    /// <summary>关闭或切换项目的确认框是否处于待处理状态</summary>
    private bool _projectCloseDialogOpen;
    private bool _projectCloseDialogResolved;

    private void DrawExitConfirmationDialog()
    {
        if (_exitConfirmationRequested)
        {
            ImGui.OpenPopup(UiText.Get("退出编辑器##UnsavedScene"));
            _exitConfirmationRequested = false;
        }

        if (CenteredModal.Begin(UiText.Get("退出编辑器##UnsavedScene"), ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextWrapped(UiText.Get("当前项目有未保存的场景或生成器源码。退出前要保存吗？"));
            ImGui.Spacing();
            if (UiScale.Button(UiText.Get("保存并退出"), 120F, 30F)) ConfirmExitSave();
            ImGui.SameLine();
            if (UiScale.Button(UiText.Get("不保存退出"), 120F, 30F)) ConfirmExitDiscard();
            ImGui.SameLine();
            if (UiScale.Button(UiText.Get("取消"), 90F, 30F)) CancelExitConfirmation();
            if (_exitDialogResolved)
            {
                _exitDialogResolved = false;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        //按 Esc 或点外部关闭同样视为取消，避免确认状态一直挂着
        if (_exitDialogOpen && !ImGui.IsPopupOpen(UiText.Get("退出编辑器##UnsavedScene"))) _exitDialogOpen = false;
    }

    /// <summary>保存场景与生成器源码后退出，仍有未保存内容时保持弹窗</summary>
    private void ConfirmExitSave()
    {
        SaveProject();
        if (_generatorDirty) SaveGeneratorSource();
        if (_sceneDocumentDirty || _generatorDirty) return;
        _exitDialogResolved = true;
        _exitDialogOpen = false;
        _allowWindowClose = true;
        _pendingActions.Enqueue(Close);
    }

    /// <summary>放弃未保存内容直接退出</summary>
    private void ConfirmExitDiscard()
    {
        _exitDialogResolved = true;
        _exitDialogOpen = false;
        _allowWindowClose = true;
        _pendingActions.Enqueue(Close);
    }

    /// <summary>取消退出，保留当前项目</summary>
    private void CancelExitConfirmation()
    {
        _exitDialogResolved = true;
        _exitDialogOpen = false;
        _exitConfirmationRequested = false;
    }

    private void RequestCloseProject()
    {
        if (IsAssetStage) { RequestAssetStageExit(); return; }
        if (_project is not null && TimelineIsDirty)
        {
            ConfirmTimelineChangesBefore(RequestCloseProject);
            return;
        }
        _afterProjectClose = null;
        if (_project is null) return;
        if (_sceneDocumentDirty || _generatorDirty)
        {
            RequestCloseProjectDialog();
            return;
        }

        CloseProject();
    }

    private void RequestCloseProjectDialog()
    {
        _closeProjectDialogRequested = true;
        _projectCloseDialogOpen = true;
        _projectCloseDialogResolved = false;
    }

    private void DrawCloseProjectDialog()
    {
        if (_closeProjectDialogRequested)
        {
            ImGui.OpenPopup(UiText.Get("关闭项目##UnsavedScene"));
            _closeProjectDialogRequested = false;
        }

        if (CenteredModal.Begin(UiText.Get("关闭项目##UnsavedScene"), ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextWrapped(UiText.Get("当前项目有未保存的场景或生成器源码。请选择如何处理这些修改。"));
            ImGui.Spacing();
            if (ImGui.Button(_afterProjectClose is null ? UiText.Get("保存并关闭") : UiText.Get("保存并继续"), UiScale.Size(120F, 30F)))
                ConfirmCloseProjectSave();
            ImGui.SameLine();
            if (ImGui.Button(_afterProjectClose is null ? UiText.Get("不保存关闭") : UiText.Get("不保存继续"), UiScale.Size(120F, 30F)))
                ConfirmCloseProjectDiscard();
            ImGui.SameLine();
            if (UiScale.Button(UiText.Get("取消"), 90F, 30F)) CancelCloseProjectConfirmation();
            if (_projectCloseDialogResolved)
            {
                _projectCloseDialogResolved = false;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        if (_projectCloseDialogOpen && !ImGui.IsPopupOpen(UiText.Get("关闭项目##UnsavedScene")))
        {
            _projectCloseDialogOpen = false;
            _afterProjectClose = null;
        }
    }

    /// <summary>保存后关闭项目；未保存干净时保持弹窗</summary>
    private void ConfirmCloseProjectSave()
    {
        SaveProject();
        if (_generatorDirty) SaveGeneratorSource();
        if (_sceneDocumentDirty || _generatorDirty) return;
        _projectCloseDialogResolved = true;
        _projectCloseDialogOpen = false;
        CompleteProjectClose();
    }

    /// <summary>放弃修改后关闭项目或继续切换</summary>
    private void ConfirmCloseProjectDiscard()
    {
        _projectCloseDialogResolved = true;
        _projectCloseDialogOpen = false;
        CompleteProjectClose();
    }

    /// <summary>取消关闭或切换，保留当前项目</summary>
    private void CancelCloseProjectConfirmation()
    {
        _projectCloseDialogResolved = true;
        _projectCloseDialogOpen = false;
        _afterProjectClose = null;
    }

    private void SaveProject(bool automatic = false)
    {
        if (IsAssetStage) { SaveAssetStage(); return; }
        using var historySuspended = FileEditHistory.Suspend();
        if (_project is null)
        {
            if (!automatic) SetStatus(UiText.Get("没有可保存的项目"));
            return;
        }

        try
        {
            if (_worldLoadFailed)
            {
                _sceneDocumentDirty = true;
                SetStatus(UiText.Get("模型加载失败，已阻止覆盖保存；请修复资产引用后重新打开项目"));
                return;
            }
            if (!automatic && PauseForLargeSceneWarning()) return;
            _sceneSizeWarningConfirmed = false;
            ProjectLayout.EnsureDirectories(_project.RootPath);
            SaveProjectSettings();
            if (!SaveWorldToProject(_project))
            {
                _sceneDocumentDirty = true;
                _autoSaveDeadlineMs = Environment.TickCount64 + _editorSettings.AutoSaveSeconds * 1000L;
                return;
            }
            _sceneDocumentDirty = false;
            _autoSaveDeadlineMs = Environment.TickCount64 + _editorSettings.AutoSaveSeconds * 1000L;
            SetStatus(automatic
                ? UiText.Format($"项目已自动保存：{_project.Manifest.Name}")
                : UiText.Format($"项目已保存：{_project.Manifest.Name}（场景与体素世界，{_world.OccupiedVoxelCount} 体素）"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _sceneDocumentDirty = true;
            // 失败后仍保留未保存状态，下一次自动保存间隔后重试，避免每帧重复入队
            _autoSaveDeadlineMs = Environment.TickCount64 + _editorSettings.AutoSaveSeconds * 1000L;
            MVoxelLog.Error("保存项目失败", exception);
            SetStatus(UiText.Format($"保存未完成，已保留未保存状态：{exception.Message}"));
        }
    }

    private void TryAutoSaveProject()
    {
        using var historySuspended = FileEditHistory.Suspend();
        _autoSaveQueued = false;
        if (_project is null || _worldLoadFailed || _gpuState.DeviceUnrecoverable ||
            !_editorSettings.AutoSave || !_sceneDocumentDirty)
        {
            _autoSaveDeadlineMs = 0;
            return;
        }
        if (IsAssetStage)
        {
            SaveAssetStage();
            _autoSaveDeadlineMs = Environment.TickCount64 + _editorSettings.AutoSaveSeconds * 1000L;
            return;
        }

        SaveProject(automatic: true);
    }

    /// <summary>
    /// 打开项目后尝试套用恢复区快照，存在即视为比正式保存更新的工作，载入并标记为未保存
    /// </summary>
    private void RefreshProjectAssets()
    {
        _assetBrowser.Reset();
        _lastAssetSelectionPath = string.Empty;
        SetStatus(_project is null ? UiText.Get("资源视图已刷新：未打开项目") : UiText.Get("资产视图已刷新"));
    }

    private void ValidateCurrentScene()
    {
        if (_project is null || _sceneDocument is null)
        {
            SetStatus(UiText.Get("没有可验证的场景"));
            return;
        }

        _sceneValidationErrors = SceneValidation.Validate(_sceneDocument);
        foreach (var error in _sceneValidationErrors)
        {
            MVoxelLog.Warn($"主场景结构校验：{error}");
        }

        SetStatus(_sceneValidationErrors.Count == 0
            ? UiText.Get("当前主场景校验通过")
            : UiText.Format($"当前主场景存在 {_sceneValidationErrors.Count} 个结构问题：{_sceneValidationErrors[0]}"));
    }

    private object ValidateCurrentSceneCommand()
    {
        if (_project is null || _sceneDocument is null)
            throw new InvalidOperationException(UiText.Get("当前没有打开的项目场景"));

        _sceneValidationErrors = SceneValidation.Validate(_sceneDocument);
        foreach (var error in _sceneValidationErrors)
        {
            MVoxelLog.Warn($"主场景结构校验：{error}");
        }

        return new
        {
            projectName = _project.Manifest.Name,
            sceneName = _sceneDocument.Name,
            objectCount = _sceneDocument.Objects.Count,
            componentCount = _sceneDocument.Objects.Sum(item => item.Components.Count),
            valid = _sceneValidationErrors.Count == 0,
            errors = _sceneValidationErrors,
        };
    }

    private void SetStatus(string text) => _statusText = text;

    private void ShowProjectOperationError(string title, Exception exception, bool fromWelcome,
        int editorDialogMode, string path)
    {
        _statusText = UiText.Get("项目不可用");
        _projectPathText = path;
        if (!fromWelcome)
        {
            _projectPathDialogMode = editorDialogMode;
        }

        ShowProjectError(title, exception);
    }

    private void ShowProjectError(string title, Exception exception)
    {
        MVoxelLog.Error($"{title}：{exception.Message}", exception);
        _projectPathError = $"{title}：{exception.Message}";
        ProjectOperationFailed?.Invoke(this, new ProjectOperationFailedEventArgs(_projectPathError));
    }

    private static Vector4 ToColor(Color color) => new(color.R / 255F, color.G / 255F, color.B / 255F, color.A / 255F);

    private static uint ToPackedColor(Color color) => ImGui.ColorConvertFloat4ToU32(ToColor(color));

    private static string? ResolveStartupProjectPath(string[] args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            if (string.Equals(args[index], "--project", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                return args[index + 1];
            }
        }

        return args.FirstOrDefault(argument => !argument.StartsWith("-", StringComparison.Ordinal));
    }

    private sealed class SceneObjectStateCommand : IEditorCommand
    {
        private readonly SceneObject _target;
        private readonly SceneObject _before;
        private readonly SceneObject _after;
        private readonly Action _afterApply;

        public SceneObjectStateCommand(SceneObject target, SceneObject before, SceneObject after, Action afterApply)
        {
            _target = target;
            _before = before;
            _after = after;
            _afterApply = afterApply;
        }

        public string Name => UiText.Get("检查器属性修改");

        public void Execute()
        {
            Copy(_target, _after);
            _afterApply();
        }

        public void Undo()
        {
            Copy(_target, _before);
            _afterApply();
        }

        internal static void Copy(SceneObject target, SceneObject source)
        {
            target.Name = source.Name;
            target.ParentId = source.ParentId;
            target.Visible = source.Visible;
            target.Locked = source.Locked;
            target.LayerIndex = source.LayerIndex;
            target.Prefab = source.Prefab is null ? null : new PrefabInstanceData
            {
                AssetPath = source.Prefab.AssetPath,
                SourceId = source.Prefab.SourceId,
                SourceRevision = source.Prefab.SourceRevision,
                Links = new Dictionary<string, string>(source.Prefab.Links, StringComparer.Ordinal),
            };
            target.Transform = new TransformComponent(source.Transform.Mode, source.Transform.Grid, source.Transform.Free)
            {
                ScaleX = source.Transform.ScaleX,
                ScaleY = source.Transform.ScaleY,
                ScaleZ = source.Transform.ScaleZ,
            };
            target.Components = source.Components.Select(component => new ComponentRecord
            {
                Enabled = component.Enabled,
                OwnerPluginId = component.OwnerPluginId,
                TypeId = component.TypeId,
                SchemaVersion = component.SchemaVersion,
                Data = component.Data.Clone(),
            }).ToList();
        }
    }

    private readonly record struct LayoutMetrics(float LeftWidth, float RightWidth, float AssetsHeight)
    {
        public float CenterWidth { get; init; }
        public float MainHeight { get; init; }
    }

    private enum LayoutPreset
    {
        Default,
        Modeling,
        Rendering,
        Assets,
        Generator,
        Analysis,
        Painting,
        Lighting,
        Timeline,
        Animation,
        Focus,
        Custom,
    }
}

using System.Numerics;
using System.Text;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Editor.Settings;
using MVoxel.Editor.Templates;
using MVoxel.Editor.Assets;
using MVoxel.Voxels;
using MVoxel.Scene;
using MVoxel.Editor.Rendering;
using MVoxel.Editor.Rendering.Vulkan;
using OpenTK.Mathematics;
using Color = System.Drawing.Color;
using Vector2 = System.Numerics.Vector2;
using Vector3 = OpenTK.Mathematics.Vector3;
using NumVector3 = System.Numerics.Vector3;

namespace MVoxel.Editor;

internal enum EditorTool
{
    Camera,
    Draw,
    Erase,
    Pick,
    Line,
    Box,
    Fill,
    Eyedropper,
    /// <summary>换色：把点中的已有方块改成当前笔刷色，不增删方块</summary>
    Recolor,
    Geometry,
    Curve,
    Extrude,
    BoxErase,
}

/// <summary>
/// GPU 视口接线、笔刷工具、撤销入口和渲染设置面板
/// 所有操作都在编辑器线程执行，渲染管线只接收不可变快照和扁平参数块
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    // 场景与渲染窗口可以同时可见，不能共享会被另一窗口重建的输出纹理。
    private VulkanVoxelRenderPipeline? _scenePipeline;
    private bool ShowVoxelSurfaceGrid => _editorSettings.ShowVoxelSurfaceGrid && IsVoxelEditingMode;
    /// <summary>上一帧是否处于相机拖动，用于只在开始时记录一次采样降级日志</summary>
    private bool _navigationWasActive;
    private bool _worldLoadFailed;
    private readonly ObjectVoxelStore _objectVoxels = new();
    /// <summary>从来源文件读出的预烘焙 LOD 链，键为对象标识；没有烘焙数据的对象不在表中</summary>
    private readonly Dictionary<StableId, ModelLodChain> _objectLodChains = new();
    private Rgba32? _sampledBrushColor;
    private bool _settingsToggleSun;
    private bool _settingsToggleAo;
    private bool _settingsTogglePalette;
    private bool _settingsToggleGround;
    private bool _settingsTogglePath;
    private bool _settingsTogglePathDenoise;
    private bool _settingsToggleDof;
    private bool _settingsToggleMis;
    private bool _settingsToggleEmissive;
    private bool _settingsToggleDither;
    private bool _settingsToggleHueCycle;
    private bool _settingsToggleAutoPerformance;
    private bool _brushPreviewErase;
    private bool _hollowBox;
    private VoxelCoord64? _previewShapeAnchor;
    private VoxelCoord64? _previewShapeEnd;
    private IReadOnlyList<VoxelCoord64> _previewShapeCells = [];
    private VoxelCoord64? _toolDragAnchor;
    private VoxelCoord64? _toolDragCurrent;
    private StableId? _toolDragTargetId;
    private bool _toolDragErase;
    //Ctrl 直线模式：绘制/擦除工具按住 Ctrl 时从锚点拉一条直线，松开一次提交
    private IReadOnlyList<VoxelCoord64>? _pendingFloodCells;
    private VoxelValue _pendingFloodValue;
    private StableId? _pendingFloodTargetId;
    private bool _pendingFloodOpen;
    /// <summary>场景视口最近一次的矩形与相机，供自动化模拟笔画复用同一套投影</summary>
    private Vector2 _lastVoxelViewportOrigin;
    private Vector2 _lastVoxelViewportSize;

    /// <summary>
    /// 当前是否处于体素绘制模式：已绑定编辑目标且工具属于绘制类。
    /// 绘制期间收起对象的选中外轮廓，避免描边盖住正在编辑的体素边界
    /// </summary>
    private bool IsVoxelDrawingMode => _voxelEditTargetId is not null &&
        _activeTool is EditorTool.Draw or EditorTool.Erase or EditorTool.Line or EditorTool.Box or EditorTool.BoxErase
            or EditorTool.Fill or EditorTool.Recolor or EditorTool.Eyedropper or EditorTool.Geometry or EditorTool.Curve or EditorTool.Extrude;

    /// <summary>
    /// 是否处于体素编辑模式：已绑定编辑目标即可，具体工具（选择/相机等）不影响体素描边显示。
    /// 用户看到的“绘制模式”就是这个状态，描边不能因为切了工具就整片消失
    /// </summary>
    private bool IsVoxelEditingMode => _voxelEditTargetId is not null;

    // 仅影响场景视图，不写入项目环境、图层或导出配置。
    private int _editWaterPercent = 25;
    private bool _soloDrawing;
    private bool SoloDrawing => _soloDrawing && IsVoxelEditingMode;
    private VoxelWorld? _soloWorld;
    private VoxelWorld? _soloSource;
    private StableId _soloId;
    private long _soloSignature, _soloVersion;

    private StableId ModifierEditSource =>
        _voxelEditTargetId is { } id && _sceneDocument?.Objects.FirstOrDefault(item => item.Id == id) is { } obj &&
        VoxelModifiers.Recipe(obj).ValueKind != JsonValueKind.Undefined ? id : default;

    private VoxelWorld? SelectionWorld(SceneObject item) =>
        _voxelEditTargetId == item.Id && _objectVoxels.TryGetWorld(item.Id, out var source)
            ? source : _objectVoxels.GetEvaluatedWorld(item, _sceneDocument, _sceneGizmoGridDragObjectId ?? default,
                _sceneGizmoGridDragCells);

    private VoxelWorld SceneViewportWorld()
    {
        if (!SoloDrawing || _voxelEditTargetId is not { } id || _sceneDocument is null)
            return GetRenderWorld(uint.MaxValue, sceneVisibility: true, sourceOnlyId: ModifierEditSource);

        RefreshRuntimeMaterialTable();
        if (!_objectVoxels.TryGetWorld(id, out var source)) return _emptyScenePreviewWorld;
        var signature = RenderStateSignature();
        if (_soloWorld is not null && _soloId == id && ReferenceEquals(_soloSource, source) &&
            _soloVersion == source.ContentVersion && _soloSignature == signature) return _soloWorld;

        var item = _sceneDocument.Objects.FirstOrDefault(o => o.Id == id);
        if (item is null || !IsSceneObjectVisible(item) || !_sceneDocument.IsLayerVisible(item.LayerIndex) ||
            !item.Components.Any(c => c.Enabled && SceneComponentTypes.IsVoxelModel(c))) return _emptyScenePreviewWorld;
        _soloSource = source;
        _soloId = id;
        _soloVersion = source.ContentVersion;
        _soloSignature = signature;
        return _soloWorld = _objectVoxels.Compose([new ObjectVoxelRenderEntry(id, 0, 0)], remap: RemapRuntimeMaterial);
    }

    private bool TryGetViewportVoxel(VoxelCoord64 cell, out StableId owner, out VoxelValue value)
    {
        owner = default;
        value = default;
        if (_sceneDocument is null) return false;
        if (!SoloDrawing || _voxelEditTargetId is not { } id)
            return _objectVoxels.TryGetVisibleVoxel(_sceneDocument, uint.MaxValue, true, cell, out owner, out value,
                ModifierEditSource);
        owner = id;
        return _objectVoxels.TryGetWorld(id, out var source) && source.TryGet(cell, out value);
    }

    private void ExitVoxelDrawing()
    {
        if (_liveBrush is { } brush) EndLiveBrush(brush, cancel: true);
        ClearPendingStroke();
        CancelShapeDrag();
        CancelPull();
        _strokePlaneActive = false;
        _pathPoints.Clear();
        _voxelEditTargetId = null;
        _activeTool = EditorTool.Pick;
        _soloDrawing = false;
        _soloWorld = _soloSource = null;
        _selectedVoxel = null;
        _sceneGizmoMode = _selectedSceneObjectId is null ? SceneGizmoMode.Select : _lastTransformMode;
    }


    /// <summary>
    /// 本次按住左键的笔划里已经记入的格子，保证同一落点只处理一次，
    /// 避免按住不动时射线不断命中新放出的方块、一格格堆到相机前
    /// </summary>
    private readonly HashSet<VoxelCoord64> _strokeAppliedCells = new();
    /// <summary>本次笔划待提交的格子；攒到一定间隔才写一次，避免每帧重建体素世界</summary>
    private readonly List<VoxelCoord64> _strokePendingCells = new();
    /// <summary>上一次命中的格子，用来和当前命中之间补一条直线，快速拖动才不会散成点</summary>
    private VoxelCoord64? _strokeLastCell;
    private StableId? _strokeTargetId;
    private bool _strokeErase;
    private bool? _leftStrokeErase;

    private void FinishPendingVoxelStroke()
    {
        if (ImGui.IsMouseDown(ImGuiMouseButton.Left) && EditorInputFocused) return;
        _leftStrokeErase = null;
        if (_strokeTargetId is null && _strokePendingCells.Count == 0) return;
        FlushVoxelStroke();
        ClearPendingStroke();
    }

    private void ClearPendingStroke()
    {
        _leftStrokeErase = null;
        _strokeAppliedCells.Clear();
        _strokePendingCells.Clear();
        _strokeLastCell = null;
        _strokeTargetId = null;
        _strokeErase = false;
        _strokeLastFlushTicks = 0;
        ResetStrokeEditRegion();
    }
    private long _strokeLastFlushTicks;
    /// <summary>
    /// 本笔划锁定的绘制平面：法线为单轴单位向量，深度是沿该轴的绘制层格坐标。
    /// 与 MagicaVoxel 一致，一次按住拖动只在一个平面内铺格，射线扫过不同深度的物体也不会跳层
    /// </summary>
    private VoxelCoord64 _strokePlaneNormal;
    private long _strokePlaneCell;
    private bool _strokePlaneActive;
    /// <summary>
    /// 本次笔划改动覆盖的世界坐标范围（含端点）。拖动绘制期间加速结构保留笔划开始时的版本，
    /// 视口只在这个范围内用当前工作集的软件 BVH 求交，因此不必每次提交都重建整份 BLAS
    /// </summary>
    private bool _strokeEditRegionActive;
    private VoxelCoord64 _strokeEditRegionMinimum;
    private VoxelCoord64 _strokeEditRegionMaximum;
    /// <summary>
    /// 自动化模拟的笔划保持：命令画完一笔后维持冻结状态，便于截图验证区域缓冲是否真的显示新方块。
    /// 真实鼠标笔划不使用它
    /// </summary>
    private bool _simulatedStrokeHold;
    /// <summary>上次上传的笔划区域内容签名，用来避免每帧重复上传</summary>
    private int _strokeRegionSignature;
    /// <summary>笔划提交间隔：一次提交会重建对象体素世界与场景合成世界，太频繁会直接掉到二十帧</summary>
    private const double StrokeFlushIntervalMs = 120.0;

    private VulkanVoxelRenderPipeline CreateScenePipeline()
    {
        _gpuState.Scene.BeginAttempt(_gpuState.DeviceGeneration);
        using var phase = StartupTimeline.Begin(UiText.Get("首帧·创建预览管线"));
        _scenePipeline = new VulkanVoxelRenderPipeline(_vulkan!, _imguiRenderer!, editingView: true);
        _scenePipeline.SetMaterialTable(Project.MaterialAsset.PackTable(_runtimeMaterials));
        _strokeRegionSignature = 0;
        return _scenePipeline;
    }

    /// <summary>
    /// 按状态机创建渲染视口管线，失败时记录阶段并进入退避重试，不再使用一次性阻断标志
    /// </summary>
    private void InitializeVoxelPipeline(bool pathMode)
    {
        if (_pipeline is not null) return;
        if (_gpuState.DeviceState != GpuDeviceState.Ready || _vulkan is null || _imguiRenderer is null) return;
        var health = _gpuState.Render;
        var nowMs = Environment.TickCount64;
        if (health.State == GpuPipelineState.Failed) return;
        if (health.State == GpuPipelineState.WaitingRetry && nowMs < health.NextRetryAtMs) return;
        using var initPhase = StartupTimeline.Begin(UiText.Get("首帧·创建渲染管线"));
        health.BeginAttempt(_gpuState.DeviceGeneration);
        try
        {
            RefreshRuntimeMaterialTable();
            _pipeline = new VulkanVoxelRenderPipeline(_vulkan, _imguiRenderer, pathMode: pathMode);
            // 重建时重传当前材质表，工作集由新管线按需重新上传
            _pipeline.SetMaterialTable(Project.MaterialAsset.PackTable(_runtimeMaterials));
        }
        catch (Exception exception)
        {
            HandleRenderPreviewFailure(exception, UiText.Get("创建渲染管线"));
        }

        SyncSettingsToggles();
    }

    private void SyncSettingsToggles() => SyncSettingsToggles(_renderSettings);

    private void SyncSettingsToggles(RenderSettings settings)
    {
        _settingsToggleSun = settings.SunEnabled;
        _settingsToggleAo = settings.AmbientOcclusionEnabled;
        _settingsTogglePalette = settings.PaletteShading;
        _settingsToggleGround = settings.ShowGround;
        _settingsTogglePath = settings.PathTracingEnabled;
        _settingsTogglePathDenoise = settings.PathDenoising;
        _settingsToggleDof = settings.DepthOfField;
        _settingsToggleMis = settings.SunDirectLighting;
        _settingsToggleEmissive = settings.EmissiveVoxels;
        _settingsToggleDither = settings.Dither;
        _settingsToggleHueCycle = settings.HueCycle;
        _settingsToggleAutoPerformance = settings.AutoPerformanceScaling;
        LargeWorldFormat.AutoBakeLodLevels =
            Math.Max(BakedLodLevels(settings.SceneLod), BakedLodLevels(settings.RenderLod));
    }

    private void ShutdownVoxelPipeline()
    {
        if (_project is null) SaveEditorSettings();
        else SaveProjectSettings();

        _pipeline?.Dispose();
        _pipeline = null;
        _scenePipeline?.Dispose();
        _scenePipeline = null;
    }

    /// <summary>
    /// 设备丢失后重建窗口Vulkan上下文、ImGui渲染后端与缩略图缓存
    /// </summary>
    /// <remarks>
    /// 恢复状态独立于上下文是否为空，重建期间冻结所有新GPU任务
    /// 旧设备的管线和纹理引用按故障设备约定清除，新上下文与渲染器完整创建成功后才一次发布
    /// 发布后还需真实呈现成功才从恢复中切回就绪
    /// </remarks>
    /// <returns>本次发布新设备返回true</returns>
    private bool RecoverVulkanDeviceIfNeeded()
    {
        if (_gpuState.DeviceUnrecoverable) return false;
        if (_gpuState.DeviceState == GpuDeviceState.Ready && _vulkan is { IsDeviceLost: true })
            BeginGpuDeviceRecovery(UiText.Get("渲染帧呈现异常"));
        if (_gpuState.DeviceState != GpuDeviceState.Recovering) return false;
        // 新设备已经发布但还在等待真实呈现确认时不重复创建
        if (_vulkan is { IsDeviceLost: false }) return false;
        if (Environment.TickCount64 < _nextDeviceRecoveryMs) return false;
        if (_gpuState.DeviceRecoveryAttempts >= GpuRenderState.MaxDeviceRecoveryAttempts ||
            !_gpuState.BeginRecoveryAttempt(out var attempt))
        {
            EnterUnrecoverableGpuState(UiText.Get("显卡设备丢失，自动重建渲染设备次数已耗尽"));
            return false;
        }
        _gpuState.SetRecoveryNotice(UiText.Format($"显卡设备丢失，正在尝试重建渲染设备（第 {attempt} 次）…"));
        _nextDeviceRecoveryMs = Environment.TickCount64 + (1000L << attempt);
        MVoxelLog.Warn($"检测到Vulkan设备丢失，重建渲染设备（第 {attempt} 次）");
        VulkanWindowContext? context = null;
        VulkanImGuiRenderer? renderer = null;
        ThumbnailCache? thumbnails = null;
        try
        {
            // 先释放旧管线并等待其后台创建任务结束，再放弃故障设备并清除全部旧纹理引用
            ReleaseGpuResourcesForDeviceLoss();
            context = new VulkanWindowContext(this);
            renderer = new VulkanImGuiRenderer(context, _controller!);
            thumbnails = new ThumbnailCache(renderer);
            // 新建资源全部就绪后一次发布，再把视口与导出状态重置到新设备代次
            _vulkan = context;
            _environmentTextures.Clear();
            _imguiRenderer = renderer;
            _thumbnailCache = thumbnails;
            _assetBrowser.Thumbnails = thumbnails;
            _gpuState.PublishRecoveredDevice(context.PresentSuccessCount);
            _gpuState.SetRecoveryNotice(UiText.Get("显卡设备已重建，等待首帧呈现确认…"));
            _exportQueueStatus.ResetForDevice();
            context = null;
            renderer = null;
            thumbnails = null;
            RefreshGpuCompatibilityFields();
            MVoxelLog.Info($"Vulkan渲染设备已重建（第 {attempt} 次），等待首帧呈现确认，设备代次={_gpuState.DeviceGeneration}");
            return true;
        }
        catch (Exception exception)
        {
            // 部分失败只释放本次新建成功的资源，失败设备保持不可用并继续受重试次数限制
            if (thumbnails is not null)
            {
                try { thumbnails.Dispose(); }
                catch (Exception disposeException) { MVoxelLog.Warn($"释放新建缩略图缓存失败：{disposeException.Message}"); }
            }
            if (renderer is not null)
            {
                try { renderer.Dispose(); }
                catch (Exception disposeException) { MVoxelLog.Warn($"释放新建ImGui渲染器失败：{disposeException.Message}"); }
            }
            if (context is not null)
            {
                try
                {
                    if (context.IsDeviceLost) context.Abandon();
                    else context.Dispose();
                }
                catch (Exception disposeException) { MVoxelLog.Warn($"释放新建Vulkan上下文失败：{disposeException.Message}"); }
            }
            _vulkan = null;
            _imguiRenderer = null;
            _thumbnailCache = null;
            _assetBrowser.Thumbnails = null;
            _gpuState.SetRecoveryNotice(UiText.Format($"渲染设备重建失败（第 {attempt} 次），正在重试…"));
            _nextDeviceRecoveryMs = Environment.TickCount64 + (1000L << attempt);
            RefreshGpuCompatibilityFields();
            MVoxelLog.Error($"重建Vulkan渲染设备失败（第 {attempt} 次）", exception);
            if (_gpuState.DeviceRecoveryAttempts >= GpuRenderState.MaxDeviceRecoveryAttempts)
                EnterUnrecoverableGpuState(UiText.Get("显卡设备丢失，自动重建渲染设备次数已耗尽"));
            return false;
        }
    }

    /// <summary>
    /// 画GPU提示：设备恢复、预览重试与导出暂停集中显示在视口顶部
    /// </summary>
    private void DrawGpuDeviceLostBanner()
    {
        var nowMs = Environment.TickCount64;
        var lines = new List<string>(4);
        if (!string.IsNullOrEmpty(_gpuState.DeviceNotice)) lines.Add(_gpuState.DeviceNotice);
        if (_gpuState.Scene.State is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed)
            lines.Add(UiText.Get("场景显卡预览：") + _gpuState.Scene.Describe(nowMs));
        if (_gpuState.Render.State is GpuPipelineState.WaitingRetry or GpuPipelineState.Failed)
            lines.Add(UiText.Get("渲染显卡预览：") + _gpuState.Render.Describe(nowMs));
        if (_exportQueueStatus.Paused) lines.Add(UiText.Get("导出已暂停：") + _exportQueueStatus.Reason);
        if (lines.Count == 0) return;
        var viewport = ImGui.GetMainViewport();
        var width = MathF.Min(760F, MathF.Max(320F, viewport.WorkSize.X - 64F));
        ImGui.SetNextWindowPos(new Vector2(
            viewport.WorkPos.X + (viewport.WorkSize.X - width) * 0.5F,
            viewport.WorkPos.Y + 56F));
        ImGui.SetNextWindowSize(new Vector2(width, 0F));
        ImGui.SetNextWindowBgAlpha(0.94F);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, new System.Numerics.Vector4(0.26F, 0.10F, 0.07F, 0.96F));
        ImGui.PushStyleColor(ImGuiCol.Border, new System.Numerics.Vector4(1F, 0.58F, 0.28F, 1F));
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove |
                    ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                    ImGuiWindowFlags.NoNav | ImGuiWindowFlags.AlwaysAutoResize;
        // 只有导出暂停时才需要点击按钮，其余提示不拦截鼠标
        if (!_exportQueueStatus.Paused) flags |= ImGuiWindowFlags.NoInputs;
        if (ImGui.Begin("##gpuDeviceLostNotice", flags))
        {
            ImGui.PushStyleColor(ImGuiCol.Text, new System.Numerics.Vector4(1F, 0.84F, 0.58F, 1F));
            foreach (var line in lines) ImGui.TextWrapped(line);
            ImGui.PopStyleColor();
            if (_exportQueueStatus.Paused)
            {
                if (ImGui.SmallButton(UiText.Get("重试##gpuExportRetry"))) RetryPausedExport();
                ImGui.SameLine();
                var cancelLabel = _activeExport is not null ? UiText.Get("取消当前任务##gpuExportCancel") : UiText.Get("取消等待任务##gpuExportCancel");
                if (ImGui.SmallButton(cancelLabel)) CancelPausedExport();
            }
        }

        ImGui.End();
        ImGui.PopStyleColor(2);
    }

    internal readonly record struct ModelLoadKey(string Path, VoxelCoord64 Origin, string SourceSegment = "");
    private sealed record PreparedProjectLoad(ProjectHandle Project, PreloadedModels? Models);

    private sealed record PreparedOpenProject(ProjectHandle Project, PreloadedModels Models,
        IReadOnlyList<MaterialAsset>? Materials, PluginScriptRuntime Runtime) : IDisposable
    {
        public void Dispose() => Runtime.Dispose();
    }

    internal sealed record PreloadedModels(string ScenePath, Scene.SceneDocument? Scene,
        Dictionary<StableId, VoxelWorld> ObjectWorlds, VoxelWorld? Composed, bool LoadFailed,
        bool HasBounds, VoxelCoord64 Minimum, VoxelCoord64 Maximum,
        RuntimeMaterialMap? MaterialMap = null, VoxelWorld? ViewComposed = null,
        IReadOnlyList<MaterialAsset>? Materials = null, bool SourceOriginsUpdated = false,
        bool ProceduralVoxelsUpdated = false,
        IReadOnlyDictionary<ChunkCoord64, StableId>? ViewChunkOwners = null,
        IReadOnlyDictionary<StableId, ModelLodChain>? ObjectLodChains = null);

    /// <summary>
    /// 一个场景对象对模型资产的读取请求
    /// </summary>
    private readonly record struct ModelRequest(StableId ObjectId, string Name, ModelLoadKey Key);

    /// <summary>
    /// 按资产路径去重后读取对象体素
    /// </summary>
    /// <remarks>
    /// 模型文件只保存局部坐标，同一份资产常被多个场景对象引用（街区、屋顶、树木）；
    /// 原实现按“路径加原点”做缓存键，导致同一个文件被重复解码几十次。
    /// 这里改为每个资产解析一次，其余对象按原点差平移复制，并按资产并行
    /// </remarks>
    /// <param name="requests">对象的读取请求</param>
    /// <param name="worlds">输出的对象标识到体素世界的映射</param>
    /// <param name="cache">跨场景复用的模型缓存，键为路径与原点的组合</param>
    /// <param name="cancellation">取消令牌</param>
    /// <param name="report">进度回调</param>
    /// <param name="markFailed">出现单个对象失败时上报</param>
    /// <param name="handoff">模板写盘时登记的内存世界，命中时不必读盘</param>
    private static void LoadObjectWorlds(List<ModelRequest> requests,
        Dictionary<StableId, VoxelWorld> worlds, Dictionary<ModelLoadKey, VoxelWorld> cache,
        CancellationToken cancellation, Action<BlockingOperationProgress> report, Action markFailed,
        IReadOnlyDictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff = null)
    {
        if (requests.Count == 0) return;
        var materialized = new VoxelWorld?[requests.Count];
        // 精确命中缓存（路径与原点都一致）不付解析成本，留到后面的串行复制
        var groups = new Dictionary<(string Path, string Segment), List<int>>();
        for (var index = 0; index < requests.Count; index++)
        {
            var key = requests[index].Key;
            if (cache.ContainsKey(key)) continue;
            var groupKey = (key.Path.ToUpperInvariant(), key.SourceSegment);
            if (!groups.TryGetValue(groupKey, out var group)) groups.Add(groupKey, group = []);
            group.Add(index);
        }

        var totalGroups = Math.Max(1, groups.Count);
        var completedGroups = 0;
        var progressGate = new object();
        var objectDocuments = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<LargeWorldFormat.NativeObjectDocument>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Parallel.ForEach(groups, new ParallelOptions
            {
                CancellationToken = cancellation,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 2, 2, 8),
            }, entry =>
            {
                var group = entry.Value;
                try
                {
                    // 每个资产只解析一次，同组其余对象在同一线程内位移复制，
                    // 组与组之间没有共享可变状态，只有进度计数需要加锁
                    var first = requests[group[0]];
                    var canonical = first.Key.SourceSegment.Length == 0
                        ? ResolveAssetWorld(first.Key, handoff, cancellation)
                        : ResolveAssetSegment(first.Key, objectDocuments.GetOrAdd(first.Key.Path,
                            path => new Lazy<LargeWorldFormat.NativeObjectDocument>(() => LargeWorldFormat.ReadObjects(path))).Value);
                    materialized[group[0]] = canonical;
                    for (var position = 1; position < group.Count; position++)
                    {
                        var request = requests[group[position]];
                        materialized[group[position]] = canonical.CloneShifted(
                            request.Key.Origin.X - first.Key.Origin.X,
                            request.Key.Origin.Y - first.Key.Origin.Y,
                            request.Key.Origin.Z - first.Key.Origin.Z);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
                {
                    markFailed();
                    MVoxelLog.Error($"对象体素加载失败：{Path.GetFileName(entry.Key.Path)}", exception);
                }

                int done;
                lock (progressGate)
                {
                    done = ++completedGroups;
                }

                report(new BlockingOperationProgress(
                    UiText.Format($"正在读取对象体素：{Path.GetFileNameWithoutExtension(entry.Key.Path)}（{done}/{totalGroups}）…"),
                    .22F + .60F * done / totalGroups, true));
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AggregateException exception) when (exception.InnerException is OperationCanceledException)
        {
            throw new OperationCanceledException(exception.InnerException.Message, exception.InnerException, cancellation);
        }

        //把解析结果落到对象标识上，并回填缓存供后续场景复用
        for (var index = 0; index < requests.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var request = requests[index];
            var world = materialized[index];
            if (world is null)
            {
                try
                {
                    if (!cache.TryGetValue(request.Key, out var source))
                        source = request.Key.SourceSegment.Length == 0
                            ? ResolveAssetWorld(request.Key, handoff, cancellation)
                            : ResolveAssetSegment(request.Key, objectDocuments.GetOrAdd(request.Key.Path,
                                path => new Lazy<LargeWorldFormat.NativeObjectDocument>(() => LargeWorldFormat.ReadObjects(path))).Value);
                    world = source.Clone();
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
                {
                    markFailed();
                    MVoxelLog.Error($"对象体素加载失败：{request.Name}", exception);
                    continue;
                }
            }

            worlds[request.ObjectId] = world;
            cache[request.Key] = world;
        }
    }

    /// <summary>
    /// 取一份资产的世界副本：优先用模板写盘时留下的内存副本，没有再读盘
    /// </summary>
    /// <remarks>
    /// 大世界格式写盘时把坐标平移到包围盒最小角，读盘再按对象原点平移回来。
    /// 内存副本本身还是写盘前的原始坐标，因此同样按“对象原点减最小角”平移就能对上，
    /// 未登记的资产自动回落到读盘，行为不变
    /// </remarks>
    /// <param name="key">资产路径与对象原点</param>
    /// <param name="handoff">内存世界登记表</param>
    /// <param name="cancellation">取消令牌</param>
    /// <returns>按对象原点就位的世界副本</returns>
    private static VoxelWorld ResolveAssetWorld(ModelLoadKey key,
        IReadOnlyDictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff,
        CancellationToken cancellation)
    {
        if (key.SourceSegment.Length == 0 && handoff is not null && handoff.TryGetValue(key.Path, out var entry))
        {
            return entry.World.CloneShifted(
                key.Origin.X - entry.Minimum.X,
                key.Origin.Y - entry.Minimum.Y,
                key.Origin.Z - entry.Minimum.Z);
        }

        if (key.SourceSegment.Length == 0) return ReadReferencedModel(key.Path, key.Origin, cancellation);
        cancellation.ThrowIfCancellationRequested();
        return ResolveAssetSegment(key, LargeWorldFormat.ReadObjects(key.Path));
    }

    private static bool IsVoxReference(string path) => path.EndsWith(".vox", StringComparison.OrdinalIgnoreCase);

    private static MaterialExchangeMetadata ReadReferencedMaterials(string path) =>
        IsVoxReference(path)
            ? VoxMaterialExchange.BuildImportMetadata(VoxFormat.ReadDocument(path), Path.GetFileNameWithoutExtension(path))
            : LargeWorldFormat.ReadMaterials(path);

    private static VoxelWorld ReadReferencedModel(string path, VoxelCoord64 origin, CancellationToken cancellation = default)
    {
        if (!IsVoxReference(path)) return LargeWorldFormat.Read(path, origin, cancellation);

        // 一个组件对应一个模型。合并 VOX 实例，保留相对布局，去掉源场景的整体偏移。
        cancellation.ThrowIfCancellationRequested();
        var world = VoxFormat.Read(path);
        cancellation.ThrowIfCancellationRequested();
        if (!world.TryGetBounds(out var min, out _) || min == origin) return world;
        return world.CloneShifted(checked(origin.X - min.X), checked(origin.Y - min.Y), checked(origin.Z - min.Z));
    }

    private static VoxelWorld ResolveAssetSegment(ModelLoadKey key, LargeWorldFormat.NativeObjectDocument document)
    {
        var segment = document.Objects.SingleOrDefault(item => string.Equals(item.ObjectId, key.SourceSegment, StringComparison.Ordinal))
            ?? throw new InvalidDataException(UiText.Format($"体素资产对象不存在：{key.SourceSegment}"));
        return ResolveAssetSegment(key, segment);
    }

    private static VoxelWorld ResolveAssetSegment(ModelLoadKey key, LargeWorldFormat.NativeObjectSegment segment)
    {
        return segment.World.CloneShifted(checked(key.Origin.X - segment.Origin.X),
            checked(key.Origin.Y - segment.Origin.Y), checked(key.Origin.Z - segment.Origin.Z));
    }

    internal static PreloadedModels PreloadProjectModels(ProjectHandle project,
        CancellationToken cancellation, Action<BlockingOperationProgress> report, Scene.SceneDocument? overrideScene = null,
        Dictionary<ModelLoadKey, VoxelWorld>? modelCache = null, IReadOnlyList<MaterialAsset>? materials = null,
        IReadOnlyDictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff = null)
    {
        var relative = FindStartupSceneRelativePath(project);
        var path = Path.Combine(project.AssetsPath, relative.Replace('/', Path.DirectorySeparatorChar));
        Scene.SceneDocument? scene = overrideScene;
        if (scene is null && File.Exists(path))
        {
            using var scenePhase = StartupTimeline.Begin(UiText.Get("预读·读取场景文档"));
            try { scene = Scene.SceneSerializer.Load(path); }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException) { }
        }
        var worlds = new Dictionary<StableId, VoxelWorld>();
        var objectLodChains = new Dictionary<StableId, ModelLodChain>();
        var cache = modelCache ?? new Dictionary<ModelLoadKey, VoxelWorld>();
        var failed = false;
        var originsUpdated = false;
        var proceduralVoxelsUpdated = false;
        if (scene is not null)
        {
            using var decodePhase = StartupTimeline.Begin(UiText.Get("预读·解码体素模型"));
            originsUpdated = SyncReferencedSegmentOrigins(project, scene, out var originFailed);
            failed |= originFailed;
            var keys = GetObjectModelLoadKeys(project, scene).ToDictionary(item => item.ObjectId, item => item.Key);
            var objects = scene.Objects.Where(item => item.Components.Any(SceneComponentTypes.IsVoxelModel)).ToList();
            var requests = new List<ModelRequest>(objects.Count);
            for (var i = 0; i < objects.Count; i++)
            {
                var item = objects[i];
                var component = item.Components.First(SceneComponentTypes.IsVoxelModel);
                try
                {
                    var data = SceneComponentTypes.ReadVoxelModel(component);
                    if (string.IsNullOrWhiteSpace(data.Model))
                    {
                        // 内置体素对象不读文件，直接取组件里的数据；预烘焙 LOD 一并读回
                        if (EmbeddedVoxelData.HasData(component))
                        {
                            var (embedded, chain) = EmbeddedVoxelData.ReadWithLod(component);
                            worlds[item.Id] = embedded;
                            if (chain.LevelCount > 1) objectLodChains[item.Id] = chain;
                        }
                        else
                        {
                            worlds[item.Id] = new VoxelWorld();
                        }

                        continue;
                    }

                    if (!keys.TryGetValue(item.Id, out var key))
                        throw new InvalidDataException(UiText.Format($"模型资产不存在：{data.Model}"));
                    requests.Add(new ModelRequest(item.Id, item.Name, key));
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
                {
                    failed = true;
                    MVoxelLog.Error("对象体素加载失败", exception);
                }
            }

            LoadObjectWorlds(requests, worlds, cache, cancellation, report, () => failed = true, handoff);

            // 程序化组件的体素藏在组件里：优先解码隐藏负载，曲线参数变了会重算，树只在点“生成”时替换
            foreach (var item in scene.Objects)
            {
                var generatedComponent = SceneComponentTypes.FindGeneratedVoxelComponent(item);
                if (generatedComponent is null) continue;
                try
                {
                    var context = BuildGeneratedContext(scene, item.Id, id => worlds.GetValueOrDefault(id),
                        project, GetObjectGridOrigin(item));
                    if (!SceneComponentTypes.TryPrepareGeneratedVoxels(generatedComponent, ProceduralVoxelBudget,
                            context, out var local, out var regenerated, out var truncated)) continue;
                    if (!SceneComponentTypes.IsTileLayer(generatedComponent))
                        local = ApplyGeneratedRenderTransform(generatedComponent, local);
                    var origin = GetObjectGridOrigin(item);
                    worlds[item.Id] = origin == VoxelCoord64.Zero
                        ? local
                        : local.CloneShifted(origin.X, origin.Y, origin.Z);
                    if (regenerated) proceduralVoxelsUpdated = true;
                    if (truncated)
                        MVoxelLog.Warn($"程序化对象“{item.Name}”生成的体素超过上限，已截断");
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or
                    InvalidOperationException or OverflowException)
                {
                    failed = true;
                    MVoxelLog.Error("程序化体素预读失败", exception);
                }
            }
        }
        cancellation.ThrowIfCancellationRequested();
        report(new BlockingOperationProgress(UiText.Get("正在合成可见对象…"), .84F, true));
        var store = new ObjectVoxelStore();
        store.RestoreReferences(worlds);
        VoxelWorld? composed = null;
        RuntimeMaterialMap? materialMap = null;
        VoxelWorld? viewComposed = null;
        Dictionary<ChunkCoord64, StableId>? viewChunkOwners = null;
        using (StartupTimeline.Begin(UiText.Get("预读·合成世界")))
        {
            // 编辑用世界与场景视图世界都要，两者互不依赖：前者含图层隐藏的对象供编辑，
            // 后者按场景视图的最终语义（全遮罩、编辑可见性、运行时材质重映射）合成。
            // 预读阶段一次并行做完，界面线程就不必在首帧再合一遍整份世界
            if (scene is not null && materials is not null && overrideScene is null)
            {
                try
                {
                    materialMap = BuildRuntimeMaterialMap(scene, materials, project.AssetsPath);
                }
                catch (Exception exception) when (exception is IOException or InvalidOperationException)
                {
                    materialMap = null;
                    MVoxelLog.Error("运行时材质映射构建失败，场景视图将在首帧按需合成", exception);
                }
            }

            var map = materialMap;
            if (scene is not null)
            {
                composed = store.Compose(scene, uint.MaxValue, false, cancellation);
                if (map is not null)
                {
                    using var viewPhase = StartupTimeline.Begin(UiText.Get("预读·合成视图世界"));
                    viewChunkOwners = new Dictionary<ChunkCoord64, StableId>();
                    viewComposed = store.Compose(scene, uint.MaxValue, true, cancellation,
                        (objectId, value) => RemapRuntimeMaterial(map.SlotsByObject, map.Materials, objectId, value),
                        viewChunkOwners);
                }
            }
        }

        report(new BlockingOperationProgress(UiText.Get("正在计算场景边界…"), .88F, true));
        var minimum = default(VoxelCoord64);
        var maximum = default(VoxelCoord64);
        bool hasBounds;
        using (StartupTimeline.Begin(UiText.Get("预读·计算场景边界")))
        {
            hasBounds = composed is not null && composed.TryGetBounds(out minimum, out maximum);
        }
        cancellation.ThrowIfCancellationRequested();
        // 独立模型资产的预烘焙数据随资产文件保存，预读时按对象读取并登记
        if (scene is not null) LoadAssetLodChains(project, scene, objectLodChains);
        return new PreloadedModels(relative, scene, worlds, composed, failed, hasBounds, minimum, maximum,
            materialMap, viewComposed, materials, originsUpdated, proceduralVoxelsUpdated,
            viewChunkOwners, objectLodChains);
    }

    /// <summary>
    /// 接管后台预读已经读好的材质表与运行时材质映射
    /// </summary>
    /// <remarks>
    /// 预读阶段用的是同一套纯函数，指纹相同；这里再清空指纹会顺带作废
    /// 刚接管的组合世界缓存，首帧又要白合一遍整份世界
    /// </remarks>
    /// <param name="materials">项目材质资产</param>
    /// <param name="map">预读阶段构建的运行时材质映射，可为空</param>
    private void ApplyPreloadedMaterials(IReadOnlyList<MaterialAsset> materials, RuntimeMaterialMap? map)
    {
        _brushMaterials = materials;
        _brushMaterialSlot = 0;
        if (map is not null)
        {
            ApplyRuntimeMaterialMap(map);
        }
        else
        {
            _runtimeMaterialSignature = string.Empty;
            RefreshRuntimeMaterialTable();
        }

        if (materials.Count > 0) MVoxelLog.Info($"已加载 {materials.Count} 个共享材质资产");
    }

    private void ApplyPreloadedBounds(PreloadedModels preload)
    {
        // 场景视图在这一份世界上绘制，坐标轴遮挡也必须用它，避免沿用欢迎页阶段的空世界
        _axisOcclusionWorld = preload.Composed;
        _axisOcclusionBoundsWorld = preload.Composed;
        _axisOcclusionBoundsVersion = preload.Composed!.ContentVersion;
        _axisOcclusionHasBounds = preload.HasBounds;
        _axisOcclusionMinimum = preload.Minimum;
        _axisOcclusionMaximum = preload.Maximum;
    }

    private void LoadWorldForProject(ProjectHandle project,
        PreloadedModels? preload = null,
        IReadOnlyDictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff = null)
    {
        using var loadPhase = StartupTimeline.Begin(UiText.Get("打开·装载工作世界"));
        _voxelHistory.Clear();
        _layerOwnership.Clear();
        _selectedVoxel = null;
        _selectedSceneObjectId = null;
        _pinnedVoxelModelId = null;
        ResetSceneSlice();
        _sceneDocument = preload?.Scene ?? LoadSceneDocument(project);
        // 欢迎页阶段绘制的是空世界，载入项目前必须丢掉这份引用，否则包围盒与取景会沿用空世界
        _axisOcclusionWorld = null;
        _axisOcclusionBoundsWorld = null;
        _axisOcclusionBoundsVersion = -1;
        _axisOcclusionHasBounds = false;
        _sceneFallbackSeconds = StaleFrameGraceSeconds;
        _sceneGpuRenderedAtMs = 0;
        if (!_sceneDocument.HasSerializedEnvironment)
        {
            // 旧版打开场景时可能已将默认环境写回渲染配置；导出配置仍保留模板环境。
            // 仅在当前环境呈默认状态且导出配置明确包含雾或水时恢复，避免覆盖已有场景环境。
            var legacyEnvironment = _renderSettings.FogDensity == 0F && !_renderSettings.ShowWater && _renderSettings.ShowGround &&
                                    (_projectSettings.ExportRenderSettings.FogDensity > 0F || _projectSettings.ExportRenderSettings.ShowWater)
                ? _projectSettings.ExportRenderSettings : _renderSettings;
            _sceneDocument.Environment.CaptureFrom(legacyEnvironment);
        }
        _sceneDocument.Environment.ApplyTo(_renderSettings);
        if (preload?.Scene is not null)
        {
            _sceneValidationErrors = Scene.SceneValidation.Validate(_sceneDocument);
            foreach (var error in _sceneValidationErrors) MVoxelLog.Warn($"主场景结构校验：{error}");
        }
        _sceneDocumentDirty = preload?.SourceOriginsUpdated == true || preload?.ProceduralVoxelsUpdated == true;
        _renderCameraId = null;
        _renderOrbitAnchor = null;
        _renderCameraInitialFramePending = true;
        InvalidateComposedWorldCache();
        _selectedProjectPalettePath = EditorPalettes.NormalizeProjectPalettePath(_projectSettings.ActivePalettePath);
        var projectPalettePaths = EditorPalettes.EnumerateProjectPalettePaths(project);
        if (projectPalettePaths.Count > 0 &&
            !projectPalettePaths.Contains(_selectedProjectPalettePath, StringComparer.OrdinalIgnoreCase))
        {
            _selectedProjectPalettePath = projectPalettePaths[0];
            _projectSettings.ActivePalettePath = _selectedProjectPalettePath;
            SaveProjectSettings();
        }
        _palette = EditorPalettes.ResolveProjectPalette(project, _selectedProjectPalettePath);
        _sampledBrushColor = null;
        _paletteIsProjectLevel = true;
        _worldLoadFailed = false;
        if (preload?.Scene is not null && preload.Composed is not null)
        {
            _objectVoxels.RestoreReferences(preload.ObjectWorlds);
            _objectLodChains.Clear();
            if (preload.ObjectLodChains is { } loadedChains)
            {
                foreach (var (objectId, chain) in loadedChains) _objectLodChains[objectId] = chain;
            }
            _world = preload.Composed;
            ApplyPreloadedBounds(preload);
            _worldLoadFailed = preload.LoadFailed;
            _pickVersion++;
            // 预读已经按场景视图的最终语义合成过一份世界，这里连同运行时材质映射一起接管，
            // 避免界面线程在第一帧重新合成整份世界再触发一次工作集重建
            if (preload.MaterialMap is { } materialMap) ApplyRuntimeMaterialMap(materialMap);
            if (preload.ViewComposed is { } viewComposed)
            {
                _composedWorlds.Insert(0,
                    new ComposedWorldEntry(RenderStateSignature() ^ long.MinValue, uint.MaxValue, viewComposed,
                        _sceneDocument, preload.ViewChunkOwners, SceneVisibility: true));
            }
        }
        else LoadObjectVoxelWorlds(project, handoff);
        ClearPersistedComponentEditingStates();
        _activeTool = EditorTool.Pick;
        _voxelEditTargetId = null;
        _sceneGizmoMode = SceneGizmoMode.Select;

        // 项目创建/打开完成回调不能在 UI 线程同步构建和上传 GPU 工作集，
        // 否则大模板会让进度弹窗停在 98%。场景视图不依赖该工作集，
        // 渲染视图首次绘制时会按当前图层和项目配置按需同步。
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
        _lastRenderGpuSubmitMs = 0;
        _renderViewNeedsInitialRender = true;
        FrameCameraOnWorld();
    }

    private static string? FindPrimaryModelPath(ProjectHandle project, SceneDocument? document)
    {
        var first = document?.Objects.FirstOrDefault(item => item.Components.Any(SceneComponentTypes.IsVoxelModel));
        if (first is null) return null;
        return GetObjectModelLoadKeys(project, document).FirstOrDefault(item => item.ObjectId == first.Id).Key.Path;
    }

    /// <summary>
    /// 找到实际作为当前工作世界入口的模型对象。模型文件按局部包围盒保存，
    /// 读取时必须同时取得场景对象的格变换原点，否则首个分层模型会被错误放到世界原点。
    /// </summary>
    private static SceneObject? FindReferencedModelObject(ProjectHandle project, Scene.SceneDocument? document,
        string absolutePath)
    {
        if (document is null) return null;
        foreach (var sceneObject in document.Objects)
        foreach (var component in sceneObject.Components.Where(SceneComponentTypes.IsVoxelModel))
        {
            var model = SceneComponentTypes.ReadVoxelModel(component).Model;
            if (string.IsNullOrWhiteSpace(model)) continue;
            var candidate = Path.GetFullPath(Path.Combine(project.RootPath,
                model.Replace('/', Path.DirectorySeparatorChar)));
            if (string.Equals(candidate, absolutePath, StringComparison.OrdinalIgnoreCase))
                return sceneObject;
        }

        return null;
    }

    private static VoxelCoord64 GetSceneModelOrigin(SceneObject? sceneObject) =>
        sceneObject?.Transform.VoxelOrigin ?? VoxelCoord64.Zero;

    private static bool HasModelReference(Scene.SceneDocument? document) => document?.Objects
        .SelectMany(item => item.Components)
        .Where(SceneComponentTypes.IsVoxelModel)
        .Select(SceneComponentTypes.ReadVoxelModel)
        .Any(data => !string.IsNullOrWhiteSpace(data.Model)) == true;

    /// <summary>
    /// 读取项目主场景并保留场景文档供层级和渲染窗口共同使用
    /// </summary>
    /// <param name="project">项目句柄</param>
    /// <returns>主场景文档</returns>
    private Scene.SceneDocument LoadSceneDocument(ProjectHandle project)
    {
        var scenePath = Path.Combine(project.AssetsPath,
            _activeSceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(scenePath))
        {
            _sceneValidationErrors = Array.Empty<string>();
            return new Scene.SceneDocument { Name = "主场景" };
        }

        try
        {
            var scene = Scene.SceneSerializer.Load(scenePath);
            _sceneValidationErrors = Scene.SceneValidation.Validate(scene);
            foreach (var error in _sceneValidationErrors)
            {
                MVoxelLog.Warn($"主场景结构校验：{error}");
            }

            return scene;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
        {
            _sceneValidationErrors = Array.Empty<string>();
            MVoxelLog.Error($"主场景读取失败，已使用新的场景文档：{scenePath}", exception);
            return new Scene.SceneDocument { Name = "主场景" };
        }
    }

    private void FrameCameraOnWorld()
    {
        if (TryGetCachedWorldBounds(out var min, out var max))
        {
            var limits = SceneZoomPolicy.FromBounds(
                max.X - min.X + 1D, max.Y - min.Y + 1D, max.Z - min.Z + 1D);
            var center = new Vector2((float)((min.X + max.X) / 2.0), (float)((min.Z + max.Z) / 2.0));
            var diagonal = MathF.Sqrt(
                MathF.Pow((float)(max.X - min.X + 1), 2) +
                MathF.Pow((float)(max.Y - min.Y + 1), 2) +
                MathF.Pow((float)(max.Z - min.Z + 1), 2));
            _scenePan = center;
            _sceneFreeMoveHeight = (float)(min.Y / 2.0 + max.Y / 2.0 + 0.5);
            _sceneCameraDistance = Math.Clamp(diagonal * 1.15F, limits.MinimumDistance, limits.MaximumDistance);
            _sceneOrbitYaw = MathF.PI / 4F;
            _sceneOrbitPitch = 0.42F;
        }
        else
        {
            _scenePan = Vector2.Zero;
            _sceneFreeMoveHeight = 0F;
            var limits = SceneZoomPolicy.Default();
            _sceneCameraDistance = Math.Clamp(18F, limits.MinimumDistance, limits.MaximumDistance);
        }
    }

    /// <summary>
    /// 场景相机距离的硬性范围：永远为正，上限足够大以接近无限缩放
    /// </summary>
    /// <param name="distance">目标距离</param>
    /// <returns>夹取后的距离</returns>
    /// <summary>最小观察距离：允许相机一路推进到模型内部，只保留一个很小的正数下限</summary>
    private const float MinimumOrbitDistance = 0.05F;

    // 紧凑模型整份常驻，避免相机跨过量化边界时重建工作集、BVH 和硬件加速结构。
    // 同时限制区块数和体素数，分散的大世界仍按视角加载。
    private static bool KeepFullWorldResident(VoxelWorld world) =>
        world.LoadedChunkCount <= 1024 && world.OccupiedVoxelCount <= 2_000_000;

    private static float ClampSceneDistance(float distance)
    {
        if (!float.IsFinite(distance)) return 18F;
        return Math.Clamp(distance, MinimumOrbitDistance, 1_000_000_000F);
    }

    private SceneZoomLimits GetSceneZoomLimits()
    {
        if (!TryGetCachedWorldBounds(out var min, out var max))
        {
            return SceneZoomPolicy.Default();
        }

        return SceneZoomPolicy.FromBounds(
            max.X - min.X + 1D,
            max.Y - min.Y + 1D,
            max.Z - min.Z + 1D);
    }

    /// <summary>
    /// 根据当前场景距离和 LOD 配置计算场景视图的 GPU 体素预算
    /// </summary>
    /// <returns>零表示完整工作集，其余数值表示场景视图采样上限</returns>
    /// <summary>
    /// 取归一化坐标附近最近的若干个探针样本
    /// </summary>
    /// <remarks>
    /// 用固定容量的线性扫描代替整表排序，避免上万个探针时每帧的排序与分配开销
    /// </remarks>
    /// <param name="bake">探针烘焙数据</param>
    /// <param name="normalized">相机在探针体积内的归一化坐标</param>
    /// <param name="count">需要的样本数</param>
    /// <returns>按距离由近到远的样本</returns>
    private static List<ProbeSample> NearestProbeSamples(ProbeVolumeBakeData bake, Vector3 normalized, int count)
    {
        var best = new List<ProbeSample>(count);
        var distances = new List<float>(count);
        foreach (var sample in bake.Samples)
        {
            var dx = sample.X - normalized.X;
            var dy = sample.Y - normalized.Y;
            var dz = sample.Z - normalized.Z;
            var distance = dx * dx + dy * dy + dz * dz;
            if (best.Count == count && distance >= distances[count - 1]) continue;
            var slot = best.Count;
            while (slot > 0 && distances[slot - 1] > distance)
            {
                if (slot < count && slot < best.Count)
                {
                    best[slot] = best[slot - 1];
                    distances[slot] = distances[slot - 1];
                }

                slot--;
            }

            if (best.Count < count)
            {
                best.Insert(slot, sample);
                distances.Insert(slot, distance);
            }
            else
            {
                best[slot] = sample;
                distances[slot] = distance;
            }
        }

        return best;
    }
    /// <summary>
    /// 当前渲染图层遮罩对应的渲染世界：按对象可见性与图层过滤合并态工作世界，
    /// 结果按（内容版本、可见性/图层状态、遮罩）缓存，状态不变时零开销复用
    /// </summary>
    /// <param name="cullingMask">相机图层遮罩</param>
    /// <returns>可同步到 GPU 的渲染世界</returns>
    private VoxelWorld GetRenderWorld(uint cullingMask, bool sceneVisibility = false, StableId sourceOnlyId = default)
    {
        RefreshRuntimeMaterialTable();
        if (_sceneDocument is null)
        {
            return _world;
        }

        var signature = RenderStateSignature() ^ (sceneVisibility ? long.MinValue : 0);
        // 场景视图与渲染视图各用一份组合世界：单条缓存会让每次切换视图都重新合成整份世界，
        // 紧接着触发工作集重建，切换直接卡一秒以上。命中条目提到最近使用位置
        for (var index = 0; index < _composedWorlds.Count; index++)
        {
            var entry = _composedWorlds[index];
            if (entry.Mask != cullingMask || entry.Signature != signature || entry.SourceOnlyId != sourceOnlyId ||
                !ReferenceEquals(entry.Scene, _sceneDocument)) continue;
            if (index > 0)
            {
                _composedWorlds.RemoveAt(index);
                _composedWorlds.Insert(0, entry);
            }

            return entry.World;
        }

        // 当相机包含所有图层，且场景中的图层都可见时，两种可见性语义得到相同对象集合。
        // 复用另一视图的不可变组合快照，避免从场景页直接导出时再次合成整个大型世界。
        if (cullingMask == uint.MaxValue && _sceneDocument.Objects.All(item => _sceneDocument.IsLayerVisible(item.LayerIndex)))
        {
            var alternateSignature = signature ^ long.MinValue;
            for (var index = 0; index < _composedWorlds.Count; index++)
            {
                var entry = _composedWorlds[index];
                if (entry.Mask != cullingMask || entry.Signature != alternateSignature || entry.SourceOnlyId != sourceOnlyId ||
                    !ReferenceEquals(entry.Scene, _sceneDocument)) continue;
                if (index > 0)
                {
                    _composedWorlds.RemoveAt(index);
                    _composedWorlds.Insert(0, entry);
                }
                return entry.World;
            }
        }

        VoxelWorld composed;
        Dictionary<ChunkCoord64, StableId>? owners;
        using (StartupTimeline.Begin(UiText.Get("组合世界")))
        {
            var composeWatch = System.Diagnostics.Stopwatch.StartNew();
            owners = new Dictionary<ChunkCoord64, StableId>();
            // 网格拖动预览不复制体素，而是在合成时给拖动对象叠加位移；
            // 拖动中每步只付一次合成开销，帧率不会再被世界复制与全量重建拖住
            composed = _objectVoxels.Compose(_sceneDocument, cullingMask, sceneVisibility,
                remap: RemapRuntimeMaterial, chunkOwners: owners,
                shiftObjectId: _sceneGizmoGridDragObjectId ?? StableId.Empty,
                shift: _sceneGizmoGridDragCells, sourceOnlyId: sourceOnlyId);
            _lastComposeMs = composeWatch.Elapsed.TotalMilliseconds;
        }
        if (_composedWorlds.Count >= ComposedWorldCacheCapacity)
        {
            _composedWorlds.RemoveAt(_composedWorlds.Count - 1);
        }

        _composedWorlds.Insert(0, new ComposedWorldEntry(signature, cullingMask, composed, _sceneDocument, owners,
            sceneVisibility, sourceOnlyId));
        return composed;
    }

    private readonly EnvironmentGeometry _viewNature = new(), _exportNature = new();
    private readonly ShoreBreakers _viewBreakers = new();
    private readonly ShoreBreakers _exportBreakers = new();

    /// <summary>
    /// 查找组合世界对应的区块归属表；不是组合世界时返回 null
    /// </summary>
    /// <param name="world">组合世界</param>
    private IReadOnlyDictionary<ChunkCoord64, StableId>? GetChunkOwners(VoxelWorld world)
    {
        world = _viewNature.SourceOf(_exportNature.SourceOf(_viewBreakers.SourceOf(_exportBreakers.SourceOf(world))));
        foreach (var entry in _composedWorlds)
            if (ReferenceEquals(entry.World, world)) return entry.ChunkOwners;
        return null;
    }

    /// <summary>对象世界包围盒缓存；体素内容版本变化后重新计算</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<VoxelWorld, LodBoundsEntry> LodBoundsCache = new();

    private sealed record LodBoundsEntry(int Version, VoxelCoord64 Minimum, VoxelCoord64 Maximum, bool HasBounds);

    /// <summary>
    /// 按模型对象构建本次相机的 LOD 视图：每个模型用其包围盒到相机的距离决定级数，
    /// 该模型的所有区块沿用同一级；没有归属表时返回 null，由工作集按区块距离兜底
    /// </summary>
    /// <param name="lod">LOD 配置</param>
    /// <param name="camera">当前相机</param>
    /// <param name="composed">组合世界，用于取区块归属表</param>
    private VoxelModelLodView? BuildModelLodView(VoxelLodSettings lod, SceneCamera camera, VoxelWorld composed)
    {
        if (!lod.Enabled || lod.LevelCount <= 1) return null;
        var owners = GetChunkOwners(composed);
        if (owners is null || owners.Count == 0) return null;
        lod.ClampAll();
        var cameraPosition = new System.Numerics.Vector3(camera.Position.X, camera.Position.Y, camera.Position.Z);
        var levelByObject = new Dictionary<StableId, int>();
        var chainByObject = new Dictionary<StableId, ModelLodChain>();
        // 只按场景对象计算级数，数量远小于区块数；区块在构建时经归属表查对象级
        foreach (var item in _sceneDocument!.Objects)
        {
            // 源模型烘焙的 LOD 不含修改器副本，不能拿它覆盖求值后的区块。
            if (VoxelModifiers.Recipe(item).ValueKind != JsonValueKind.Undefined) continue;
            var level = ComputeObjectLodLevel(item.Id, cameraPosition, lod);
            if (level <= 0) continue;
            levelByObject[item.Id] = level;
            if (_objectLodChains.TryGetValue(item.Id, out var baked)) chainByObject[item.Id] = baked;
        }

        var signature = (long)lod.LevelCount * 0x9E3779B1L;
        foreach (var distance in lod.Distances) signature = signature * 31 + (long)MathF.Round(distance * 10F);
        signature = signature * 31 + (lod.Baked ? 17L : 3L);
        signature ^= QuantizeCamera(cameraPosition);
        foreach (var (objectId, level) in levelByObject)
            signature ^= ((long)objectId.GetHashCode() << 4) ^ level;
        if (signature == 0) signature = 1;
        return new VoxelModelLodView(
            coordinate => owners.TryGetValue(coordinate, out var owner) ? levelByObject.GetValueOrDefault(owner) : 0,
            (coordinate, level) =>
                owners.TryGetValue(coordinate, out var owner) && chainByObject.TryGetValue(owner, out var chain)
                    ? chain.Cells(coordinate, level)
                    : null,
            signature);
    }

    /// <summary>
    /// 按当前渲染配置为模型世界生成预烘焙 LOD 链：任一视口启用 LOD 且勾选预烘焙时，
    /// 取两者中更高的级数；关闭或无有效级数时返回 null，表示不写入烘焙数据
    /// </summary>
    /// <param name="world">模型体素世界</param>
    private ModelLodChain? BakeLodFor(VoxelWorld world)
    {
        var levels = Math.Max(BakedLodLevels(_renderSettings.SceneLod), BakedLodLevels(_renderSettings.RenderLod));
        LargeWorldFormat.AutoBakeLodLevels = levels;
        return levels > 1 ? ModelLodChainCache.Get(world, levels) : null;
    }

    private static int BakedLodLevels(VoxelLodSettings lod) =>
        lod is { Enabled: true, Baked: true } && lod.LevelCount > 1 ? lod.LevelCount : 1;

    /// <summary>
    /// 把当前渲染配置的预烘焙级数同步给独立模型资产的写入路径，
    /// 让资产文件、场景与预制体按同一设置生成 LOD
    /// </summary>
    private void SyncAutoBakeLod()
    {
        LargeWorldFormat.AutoBakeLodLevels =
            Math.Max(BakedLodLevels(_renderSettings.SceneLod), BakedLodLevels(_renderSettings.RenderLod));
    }

    private int ComputeObjectLodLevel(StableId objectId, System.Numerics.Vector3 camera, VoxelLodSettings lod)
    {
        if (!_objectVoxels.TryGetWorld(objectId, out var world)) return 0;
        if (!TryGetCachedLodBounds(world, out var minimum, out var maximum)) return 0;
        var dx = camera.X < (float)minimum.X ? (float)minimum.X - camera.X
            : camera.X > (float)maximum.X + 1F ? camera.X - ((float)maximum.X + 1F) : 0F;
        var dy = camera.Y < (float)minimum.Y ? (float)minimum.Y - camera.Y
            : camera.Y > (float)maximum.Y + 1F ? camera.Y - ((float)maximum.Y + 1F) : 0F;
        var dz = camera.Z < (float)minimum.Z ? (float)minimum.Z - camera.Z
            : camera.Z > (float)maximum.Z + 1F ? camera.Z - ((float)maximum.Z + 1F) : 0F;
        return lod.LevelFor(MathF.Sqrt(dx * dx + dy * dy + dz * dz));
    }

    private static bool TryGetCachedLodBounds(VoxelWorld world, out VoxelCoord64 minimum, out VoxelCoord64 maximum)
    {
        var entry = LodBoundsCache.GetOrAdd(world, _ => new LodBoundsEntry(-1, default, default, false));
        if (entry.Version == world.ContentVersion)
        {
            minimum = entry.Minimum;
            maximum = entry.Maximum;
            return entry.HasBounds;
        }

        var hasBounds = world.TryGetBounds(out minimum, out maximum);
        LodBoundsCache.Remove(world);
        LodBoundsCache.Add(world, new LodBoundsEntry(world.ContentVersion, minimum, maximum, hasBounds));
        return hasBounds;
    }

    private static long QuantizeCamera(System.Numerics.Vector3 position) =>
        (long)MathF.Round(position.X * 10F) * 73856093L ^
        (long)MathF.Round(position.Y * 10F) * 19349663L ^
        (long)MathF.Round(position.Z * 10F) * 83492791L;

    /// <summary>
    /// 清空组合世界缓存：对象可见性、图层、材质等存储状态变化后必须重新合成
    /// </summary>
    /// <summary>最近一次场景视图组合世界耗时（毫秒），供拖动性能诊断</summary>
    private double _lastComposeMs;

    private void InvalidateComposedWorldCache()
    {
        _soloWorld = _soloSource = null;
        _composedWorlds.Clear();
        _receiverLayerTables.Clear();
        _receiverLayerCacheScene = null;
        _axisOcclusionBoundsWorld = null;
        _axisOcclusionBoundsVersion = -1;
        _axisOcclusionHasBounds = false;
    }

    /// <summary>
    /// 渲染状态指纹：工作世界版本、全部对象的可见性与图层、分层所有权规模
    /// </summary>
    private long RenderStateSignature()
    {
        unchecked
        {
            var hash = (long)_world.ContentVersion * 397;
            foreach (var layer in _sceneDocument?.SortingLayerNames ?? []) hash = hash * 31 + StringComparer.Ordinal.GetHashCode(layer);
            foreach (var sceneObject in _sceneDocument?.Objects ?? [])
            {
                hash = hash * 31 + sceneObject.Id.GetHashCode();
                hash = hash * 31 + (sceneObject.ParentId?.GetHashCode() ?? 0);
                hash = hash * 31 + (sceneObject.Visible ? 7 : 3);
                hash = hash * 31 + sceneObject.LayerIndex;
                foreach (var component in sceneObject.Components.Where(SceneComponentTypes.IsVoxelModel))
                {
                    var model = SceneComponentTypes.ReadVoxelModel(component);
                    hash = hash * 31 + (component.Enabled ? 7 : 3);
                    hash = hash * 31 + StringComparer.Ordinal.GetHashCode(model.SortingLayer);
                    hash = hash * 31 + model.SortingOrder;
                    var recipe = VoxelModifiers.Recipe(component);
                    if (recipe.ValueKind != JsonValueKind.Undefined)
                        hash = hash * 31 + StringComparer.Ordinal.GetHashCode(recipe.GetRawText());
                    foreach (var slot in model.MaterialSlots ?? [])
                    {
                        hash = hash * 31 + slot.Slot;
                        hash = hash * 31 + StringComparer.OrdinalIgnoreCase.GetHashCode(slot.MaterialAsset);
                    }
                }
            }

            foreach (var layer in _sceneDocument?.HiddenLayerNames ?? [])
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(layer);

            foreach (var owned in _layerOwnership.Values)
            {
                hash = hash * 31 + owned.Count;
            }

            return hash;
        }
    }

    /// <summary>
    /// 当前渲染视口选中相机的图层遮罩；未绑定相机对象时渲染全部图层
    /// </summary>
    private uint GetActiveRenderCullingMask()
    {
        var component = GetActiveRenderCameraObject()?.Components.FirstOrDefault(SceneComponentTypes.IsCamera);
        return component is null ? uint.MaxValue : SceneComponentTypes.ReadCamera(component).CullingMask;
    }

    /// <summary>
    /// 在独立快照上合并项目配置、相机参数和场景覆盖。
    /// </summary>
    /// <param name="cameraObject">相机对象，可为空</param>
    /// <returns>生效渲染配置</returns>
    private static void ApplyCameraStack(SceneObject? cameraObject, RenderSettings settings)
    {
        var camera = cameraObject?.Components.FirstOrDefault(item => item.Enabled && SceneComponentTypes.IsCamera(item));
        if (camera is not null)
        {
        var data = SceneComponentTypes.ReadCamera(camera);
        settings.RealtimeAntiAliasingSamples = data.RealtimeAntiAliasingSamples;
        settings.RealtimeAntiAliasingPattern = data.RealtimeAntiAliasingPattern;
        settings.RealtimeAntiAliasingSpread = data.RealtimeAntiAliasingSpread;
        settings.FxaaThreshold = data.FxaaThreshold;
        settings.FxaaStrength = data.FxaaStrength;
        settings.WaterFootprintFiltering = data.WaterFootprintFiltering;
        settings.CameraFovDegrees = data.PhysicalCamera
            ? 2F * MathF.Atan(data.SensorWidthMillimeters / (2F * data.FocalLengthMillimeters)) * (180F / MathF.PI)
            : data.FieldOfViewDegrees;
        settings.ApertureRadius = data.PhysicalCamera ? Math.Clamp(1F / data.ApertureFStop, 0F, 1F) : settings.ApertureRadius;
        settings.FocusDistance = data.PhysicalCamera ? data.FocusDistance : settings.FocusDistance;
        settings.Exposure = data.PhysicalCamera ? MathF.Log2(Math.Max(data.Iso / 100F, .01F) * Math.Max(data.ShutterSpeed * 60F, .01F) / Math.Max(data.ApertureFStop, .7F)) : settings.Exposure;
        if (data.PostProcess is { OverrideProjectDefaults: true } stack)
        {
            var dof = stack.Find(CameraPostProcessEffectType.DepthOfField);
            settings.DepthOfField = dof?.Enabled == true;
            if (!data.PhysicalCamera && dof is { Enabled: true, OverrideDepthOfFieldParameters: true })
            {
                settings.ApertureRadius = dof.DepthOfFieldAperture;
                settings.FocusDistance = dof.DepthOfFieldFocusDistance;
            }
            var ao = stack.Find(CameraPostProcessEffectType.AmbientOcclusion);
            settings.AmbientOcclusionEnabled = ao?.Enabled == true;
            if (ao is not null)
            {
                settings.AoStrength = Math.Clamp(ao.Intensity, 0F, 1F);
                settings.AoSamples = Math.Clamp(ao.Samples, 4, 64);
                settings.AoPower = ao.AoPower;
            }
            var indirect = stack.Find(CameraPostProcessEffectType.VoxelIndirectLight);
            settings.VoxelIndirectLightStrength = indirect?.Enabled == true ? indirect.Intensity : 0F;
            // 保留相机效果栈的 Samples 字段，实时模式用它控制近场积分半径。
            if (indirect is not null) settings.VoxelIndirectLightSamples = Math.Clamp(indirect.Samples, 1, 32);
            var probeGi = stack.Find(CameraPostProcessEffectType.ProbeVolumeGi);
            settings.ProbeVolumeGiStrength = probeGi?.Enabled == true ? probeGi.Intensity : 0F;
            var tone = stack.Find(CameraPostProcessEffectType.ToneMapping);
            if (tone is not null)
            {
                settings.Tone = tone.Enabled ? tone.ToneCurve : ToneCurve.Linear;
                if (tone.Enabled)
                {
                    settings.Exposure += tone.ExposureOffset;
                    settings.Gamma = tone.Gamma;
                    settings.WhiteBalance = tone.WhiteBalance;
                }
            }
            var dither = stack.Find(CameraPostProcessEffectType.Dither);
            if (dither is not null) settings.Dither = dither.Enabled;
            var bloom = stack.Find(CameraPostProcessEffectType.Bloom);
            if (bloom is not null)
            {
                settings.BloomEnabled = bloom.Enabled;
                settings.BloomIntensity = Math.Clamp(bloom.Intensity, 0F, 2F);
                settings.BloomThreshold = bloom.Threshold;
                settings.BloomRadius = Math.Clamp(bloom.Radius, 1F, 64F);
            }
            var grading = stack.Find(CameraPostProcessEffectType.ColorGrading);
            if (grading is not null)
            {
                settings.PaletteShading = grading.Enabled;
                if (grading.Enabled)
                {
                    settings.Saturation = grading.Saturation;
                    settings.HueShiftDegrees = grading.HueShift;
                    settings.ColorContrast = grading.Contrast;
                    settings.Brightness = grading.Brightness;
                    settings.HueCycle = false;
                }
            }
            var grain = stack.Find(CameraPostProcessEffectType.FilmGrain);
            if (grain is not null)
            {
                settings.FilmGrainIntensity = grain.Enabled ? Math.Clamp(grain.Intensity, 0F, 1F) : 0F;
                settings.FilmGrainSize = Math.Clamp(grain.Radius, 1F, 8F);
            }
            var posterize = stack.Find(CameraPostProcessEffectType.Posterize);
            if (posterize is not null)
            {
                settings.PosterizeMix = posterize.Enabled ? Math.Clamp(posterize.Intensity, 0F, 1F) : 0F;
                settings.PosterizeLevels = Math.Clamp(posterize.Samples, 2, 64);
            }
            var splitTone = stack.Find(CameraPostProcessEffectType.SplitToning);
            if (splitTone is not null)
            {
                settings.SplitToneMix = splitTone.Enabled ? Math.Clamp(splitTone.Intensity, 0F, 1F) : 0F;
                settings.SplitToneShadows = new System.Numerics.Vector3(splitTone.ShadowR, splitTone.ShadowG, splitTone.ShadowB);
                settings.SplitToneHighlights = new System.Numerics.Vector3(splitTone.HighlightR, splitTone.HighlightG, splitTone.HighlightB);
                settings.SplitToneBalance = splitTone.ToningBalance;
            }
            var vignette = stack.Find(CameraPostProcessEffectType.Vignette);
            settings.Vignette = vignette?.Enabled == true ? Math.Clamp(vignette.Intensity, 0F, 1F) : 0F;
        }
        }
    }

    private RenderSettings ResolveRenderSettings(SceneObject? cameraObject, RenderSettings? baseSettings = null)
    {
        var settings = (baseSettings ?? _captureRenderSettings ?? _renderSettings).CloneForExport();
        _sceneDocument?.Environment.ApplyTo(settings);
        if (baseSettings is null && _capturePath is not null)
        {
            if (_captureRain.HasValue) settings.WeatherRainIntensity = _captureRain.Value;
            if (_captureSnow.HasValue) settings.WeatherSnowIntensity = _captureSnow.Value;
            if (_captureHeat.HasValue) settings.WeatherHeatHaze = _captureHeat.Value;
            if (_captureStorm.HasValue) settings.WeatherStormIntensity = _captureStorm.Value;
            if (_captureLightning.HasValue) settings.WeatherLightningFrequency = _captureLightning.Value;
            if (_captureWeatherSeed.HasValue) settings.WeatherSeed = _captureWeatherSeed.Value;
            if (_captureWeatherViewDistance.HasValue) settings.WeatherViewDistance = _captureWeatherViewDistance.Value;
        }
        ApplyCameraStack(cameraObject, settings);
        if (baseSettings is null && _capturePath is not null && _captureWaterFiltering.HasValue)
            settings.WaterFootprintFiltering = _captureWaterFiltering.Value;
        var probe = _sceneDocument?.Objects.Where(IsSceneObjectVisible).SelectMany(item => item.Components)
            .FirstOrDefault(item => item.Enabled && SceneComponentTypes.IsProbeVolume(item));
        SceneObject? probeObject = null;
        ProbeVolumeComponentData probeData = default;
        ProbeVolumeBakeData? bake = null;
        if (probe is not null)
        {
            probeData = SceneComponentTypes.ReadProbeVolume(probe);
            probeObject = _sceneDocument?.Objects.FirstOrDefault(item => item.Components.Contains(probe));
            // 本会话自动烘焙过的数据优先，没烘过才回落到资产文件
            if (probeObject is not null && _liveProbeBakeObjectId == probeObject.Id)
            {
                bake = _liveProbeBake;
            }
            else if (!string.IsNullOrWhiteSpace(probeData.BakedAsset) && _project is not null)
            {
                var probePath = Path.Combine(_project.RootPath, probeData.BakedAsset.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(probePath)) bake = ReadCachedProbeAsset(probePath);
            }

            bake = ResolvePreviewProbeBake(probeObject, probeData, bake);
            // 相机位置的标量折叠只用于兼容旧项目；逐像素的空间辐照度由 GPU 探针体积提供
            if (bake is { Samples.Count: > 0 } && cameraObject is not null)
            {
                var cameraPosition = cameraObject.Transform.Mode == TransformMode.Free
                    ? cameraObject.Transform.Free.Position
                    : new Double3(cameraObject.Transform.Grid.Position.X, cameraObject.Transform.Grid.Position.Y, cameraObject.Transform.Grid.Position.Z);
                var probePosition = probeObject is null ? Vector3.Zero : GetObjectWorldPosition(probeObject);
                var normalized = new Vector3(
                    Math.Clamp((float)(cameraPosition.X - probePosition.X - probeData.OffsetX) / Math.Max(probeData.SizeX, .001F) + .5F, 0F, 1F),
                    Math.Clamp((float)(cameraPosition.Y - probePosition.Y - probeData.OffsetY) / Math.Max(probeData.SizeY, .001F) + .5F, 0F, 1F),
                    Math.Clamp((float)(cameraPosition.Z - probePosition.Z - probeData.OffsetZ) / Math.Max(probeData.SizeZ, .001F) + .5F, 0F, 1F));
                var weightedOcclusion = 0F;
                var weightedRadiance = 0F;
                var totalWeight = 0F;
                // 线性扫描取最近的 8 个样本：OrderBy 会整表排序并分配，探针上万时每帧要几毫秒
                foreach (var sample in NearestProbeSamples(bake, normalized, 8))
                {
                    var distanceSquared = MathF.Pow(sample.X - normalized.X, 2F) + MathF.Pow(sample.Y - normalized.Y, 2F) + MathF.Pow(sample.Z - normalized.Z, 2F);
                    var weight = 1F / MathF.Max(distanceSquared, 0.0001F);
                    weightedOcclusion += Math.Clamp(sample.Occlusion, 0F, 1F) * weight;
                    var radiance = Math.Clamp(sample.R, 0F, 1F) * 0.2126F + Math.Clamp(sample.G, 0F, 1F) * 0.7152F + Math.Clamp(sample.B, 0F, 1F) * 0.0722F;
                    weightedRadiance += radiance * weight;
                    totalWeight += weight;
                }
                var occlusion = totalWeight > 0F ? weightedOcclusion / totalWeight : 1F;
                // 相机位置的标量折叠只保留很弱的一份，用于兼容没有 GPU 探针数据的旧项目；
                // 空间辐照度由 SetProbeVolume 上传的体积提供，避免把探针开关效果摊薄
                settings.SkyAmbient = Math.Clamp(settings.SkyAmbient +
                    (totalWeight > 0F ? weightedRadiance / totalWeight : 0F) * (0.35F + occlusion * 0.65F) * settings.ProbeVolumeGiStrength * .12F, 0F, 2F);
            }
        }
        // 把烘焙辐照度真正上传给实时通道做逐像素三线性取样；
        // 场景没有探针时清空缓冲，着色器自动回落到解析邻域遮蔽
        PushProbeVolumeGpu(probeObject, probeData, bake);
        return settings;
    }

    /// <summary>
    /// 返回渲染窗口右侧面板应该编辑的项目配置。
    /// </summary>
    private RenderSettings GetEditableRenderSettings() => _renderSettings;

    /// <summary>
    /// 确认右侧面板对项目配置的修改，并重置渲染累积。
    /// </summary>
    private void SaveEditableRenderSettings(RenderSettings settings, string before)
    {
        // 先夹取再比较：夹取会改写数值，若放在比较之后，每次重绘都会因为
        // “夹后值 ≠ 界面写入值”而判定为变更，导致展开面板时反复清空累积、画面跳变
        settings.ClampAll();
        if (string.Equals(before, settings.ToJson(), StringComparison.Ordinal))
        {
            return;
        }
        _renderSettings = settings;
        SyncSettingsToggles(settings);
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
    }

    /// <summary>
    /// 分层体素的所有权表：对象 ID 到该对象拥有的体素坐标集合，
    /// 保存时据此把主世界与分层文件各自写回，互不吞并
    /// </summary>
    private readonly Dictionary<StableId, HashSet<VoxelCoord64>> _layerOwnership = new();

    /// <summary>体素编辑事务日志，随恢复区目录存放，正式保存或快照后清空</summary>

    /// <summary>
    /// 组合世界缓存容量：场景视图与渲染视图各用一份变体，另留一格给不同相机图层遮罩
    /// </summary>
    private const int ComposedWorldCacheCapacity = 3;

    /// <summary>
    /// 组合世界缓存条目：同一份对象体素按不同可见性语义与图层遮罩合成出不同世界；
    /// ChunkOwners 记录每个区块最终由哪个对象写入，供模型级 LOD 按模型分档
    /// </summary>
    private readonly record struct ComposedWorldEntry(long Signature, uint Mask, VoxelWorld World, SceneDocument? Scene,
        IReadOnlyDictionary<ChunkCoord64, StableId>? ChunkOwners, bool SceneVisibility, StableId SourceOnlyId = default);

    /// <summary>按图层遮罩组成的渲染世界缓存，最近使用的排在最前面</summary>
    private readonly List<ComposedWorldEntry> _composedWorlds = new(ComposedWorldCacheCapacity);

    private VoxelWorld? _axisOcclusionBoundsWorld;
    private int _axisOcclusionBoundsVersion = -1;
    private VoxelCoord64 _axisOcclusionMinimum;
    private VoxelCoord64 _axisOcclusionMaximum;
    private bool _axisOcclusionHasBounds;

    /// <summary>场景视口实际绘制的世界，坐标轴遮挡必须与它保持一致，不能查另一份组合世界</summary>
    private VoxelWorld? _axisOcclusionWorld;

    private void UpdateAxisOcclusionBounds()
    {
        var world = _axisOcclusionWorld ?? _world;
        if (ReferenceEquals(_axisOcclusionBoundsWorld, world) &&
            _axisOcclusionBoundsVersion == world.ContentVersion) return;
        _axisOcclusionHasBounds = world.TryGetBounds(out _axisOcclusionMinimum, out _axisOcclusionMaximum);
        _axisOcclusionBoundsWorld = world;
        _axisOcclusionBoundsVersion = world.ContentVersion;
    }

    // 取景、相机距离限制使用编辑世界，不能随动画遮挡快照变化。
    private bool TryGetCachedWorldBounds(out VoxelCoord64 minimum, out VoxelCoord64 maximum) =>
        TryGetCachedLodBounds(_world, out minimum, out maximum);

    private VoxelWorld? _sceneSliceBoundsSource;
    private int _sceneSliceBoundsVersion = -1;
    private VoxelCoord64 _sceneSliceMinimum;
    private VoxelCoord64 _sceneSliceMaximum;

    private bool TryGetSceneSliceBounds(VoxelWorld world, out VoxelCoord64 minimum, out VoxelCoord64 maximum)
    {
        if (ReferenceEquals(_sceneSliceBoundsSource, world) && _sceneSliceBoundsVersion == world.ContentVersion)
        {
            minimum = _sceneSliceMinimum;
            maximum = _sceneSliceMaximum;
            return true;
        }

        if (!world.TryGetBounds(out minimum, out maximum)) return false;
        _sceneSliceBoundsSource = world;
        _sceneSliceBoundsVersion = world.ContentVersion;
        _sceneSliceMinimum = minimum;
        _sceneSliceMaximum = maximum;
        return true;
    }

    private bool SaveWorldToProject(ProjectHandle project)
    {

        if (_worldLoadFailed)
        {
            SetStatus(UiText.Get("体素资产未完整加载，已阻止保存覆盖；请修复资产路径或重新打开项目"));
            return false;
        }
        try
        {
            _sceneDocument ??= new SceneDocument { Name = "主场景" };
            _sceneDocument.Environment.Normalize();
            if (GetVoxelWorldObject() is null && _world.OccupiedVoxelCount == 0)
            {
                Scene.SceneSerializer.Save(Path.Combine(project.AssetsPath, _activeSceneRelativePath.Replace('/', Path.DirectorySeparatorChar)),
                    _sceneDocument);
                return true;
            }
            SaveObjectVoxelWorlds(project);
            var scenePath = Path.Combine(project.AssetsPath, _activeSceneRelativePath.Replace('/', Path.DirectorySeparatorChar));
            SceneSerializer.Save(scenePath, _sceneDocument ?? new SceneDocument { Name = "主场景" });
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(UiText.Format($"保存失败：{exception.Message}"));
            return false;
        }
    }

    /// <summary>
    /// 把每个分层对象当前拥有的体素写回它引用的模型文件，并同步组件里的体素数
    /// </summary>
    /// <summary>格式使用包围盒最小角作为局部原点；保存后同步场景对象原点，保证重载位置不变。</summary>
    internal static void AlignModelOriginToBounds(SceneObject sceneObject, VoxelWorld world)
    {
        if (!world.TryGetBounds(out var minimum, out _)) return;
        var rotation = sceneObject.Transform.Mode == TransformMode.Grid
            ? sceneObject.Transform.Grid.Rotation : OrthogonalRotation.Identity;
        sceneObject.Transform = TransformComponent.FromGrid(new GridTransform(minimum, rotation));
    }

    /// <summary>
    /// 解析当前工作世界对应的资产相对路径，场景模型组件引用优先，缺失时回退到 Worlds/主世界.mvmodel
    /// </summary>
    private string ResolveCurrentWorldAssetPath(ProjectHandle project)
    {
        var referenced = FindPrimaryModelPath(project, _sceneDocument);
        return referenced is not null ? ToAssetRelativePath(project, referenced) : "Assets/Worlds/主世界.mvmodel";
    }

    /// <summary>
    /// 把绝对模型路径换算成 Assets 打头的资产相对路径，供场景模型组件引用
    /// </summary>
    private static string ToAssetRelativePath(ProjectHandle project, string absolutePath)
    {
        var relative = Path.GetRelativePath(project.AssetsPath, absolutePath).Replace('\\', '/');
        return "Assets/" + relative;
    }

    /// <summary>
    /// 把场景中的模型组件引用指向指定世界资产，保证保存与重新打开都作用于同一文件
    /// </summary>
    private void UpdateSceneModelReference(string assetRelativePath)
    {
        var document = _sceneDocument ??= new Scene.SceneDocument { Name = "主场景" };
        var graph = new Scene.SceneGraph(document);
        var modelObject = document.Objects.FirstOrDefault(item =>
            item.Components.Any(SceneComponentTypes.IsVoxelModel));
        modelObject ??= graph.Add(UiText.Get("体素世界"), transform: TransformComponent.FromGrid(GridTransform.Identity));
        var modelComponent = modelObject.Components.FirstOrDefault(component =>
            SceneComponentTypes.IsVoxelModel(component));
        var data = new
        {
            model = assetRelativePath,
            voxelCount = _world.OccupiedVoxelCount,
            part = UiText.Get("场景模型"),
        };
        if (modelComponent is null)
        {
            modelObject.Components.Add(new Scene.ComponentRecord
            {
                TypeId = SceneComponentTypes.VoxelModel,
                SchemaVersion = 1,
                Data = JsonSerializer.SerializeToElement(data),
            });
        }
        else
        {
            var existing = SceneComponentTypes.ReadVoxelModel(modelComponent);
            SceneComponentTypes.WriteVoxelModel(modelComponent, existing with
            {
                Model = assetRelativePath,
                SourceSegment = string.Empty,
                SourceOrigin = null,
                VoxelCount = _world.OccupiedVoxelCount,
            });
        }

        _sceneDocument = document;
    }

    private static bool IsNativeObjectDocument(string path) => LargeWorldFormat.IsObjectDocument(path);

    private void ImportNativeObjectDocument(string path)
    {
        if (_project is null) return;
        var document = LargeWorldFormat.ReadObjects(path);
        var materialById = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var definition in document.Materials.Definitions)
        {
            var dir = Path.Combine(_project.AssetsPath, "Materials");
            Directory.CreateDirectory(dir);
            var file = UniqueAssetFileName(dir, definition.Value.Name, ".material");
            var absolute = Path.Combine(dir, file);
            definition.Value.Save(absolute);
            AssetMetaStore.EnsureMeta(absolute);
            materialById[definition.Key] = "Materials/" + file;
        }
        var graph = new Scene.SceneGraph(_sceneDocument ??= new Scene.SceneDocument { Name = "主场景" });
        foreach (var segment in document.Objects)
        {
            var objectId = StableId.TryParse(segment.ObjectId, out var parsed) ? parsed : StableId.New();
            var sceneObject = _sceneDocument.Objects.FirstOrDefault(item => item.Id == objectId) ?? graph.Add(segment.Name, transform: TransformComponent.FromGrid(new GridTransform(segment.Origin, OrthogonalRotation.Identity)));
            sceneObject.Id = objectId;
            sceneObject.Name = segment.Name;
            var relative = $"Assets/Worlds/{UniqueAssetFileName(Path.Combine(_project.AssetsPath, "Worlds"), segment.Name, ".mvmodel")}";
            var worldPath = Path.Combine(_project.AssetsPath, relative["Assets/".Length..].Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(worldPath)!);
            LargeWorldFormat.Write(worldPath, segment.World);
            var bindings = document.Materials.ObjectBindings.TryGetValue(segment.ObjectId, out var map) ? map : document.Materials.Bindings;
            var slots = bindings.Where(item => materialById.ContainsKey(item.Value)).Select(item => new MaterialSlotBinding(item.Key, materialById[item.Value])).ToArray();
            var component = sceneObject.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
            if (component is null)
            {
                component = SceneComponentTypes.CreateVoxelModel(relative, segment.World.OccupiedVoxelCount, segment.Name, segment.Name);
                sceneObject.Components.Add(component);
            }
            SceneComponentTypes.WriteVoxelModel(component, SceneComponentTypes.ReadVoxelModel(component) with { Model = relative, VoxelCount = segment.World.OccupiedVoxelCount, MaterialSlots = slots });
        }
        MarkSceneDocumentDirty();
        LoadObjectVoxelWorlds(_project);
        SetStatus(UiText.Format($"已导入原生v4对象片段：{document.Objects.Count}个对象"));
    }

    private Dictionary<int, MaterialSlotBinding> ImportNativeMaterials(ProjectHandle project, MaterialExchangeMetadata metadata)
    {
        var result = new Dictionary<int, MaterialSlotBinding>();
        var bindings = metadata.Bindings.Count > 0
            ? metadata.Bindings
            : metadata.ObjectBindings.Values.SelectMany(item => item).GroupBy(item => item.Key)
                .ToDictionary(group => group.Key, group => group.First().Value);
        if (bindings.Count == 0) return result;
        var directory = Path.Combine(project.AssetsPath, "Materials");
        Directory.CreateDirectory(directory);
        foreach (var binding in bindings.OrderBy(item => item.Key))
        {
            if (!metadata.Definitions.TryGetValue(binding.Value, out var source)) continue;
            var baseName = string.IsNullOrWhiteSpace(source.Name) ? UiText.Format($"导入材质{binding.Key}") : source.Name;
            var fileName = UniqueAssetFileName(directory, baseName, ".material");
            var absolute = Path.Combine(directory, fileName);
            var material = MaterialAsset.Parse(JsonSerializer.Serialize(source));
            material.Name = source.Name;
            material.Save(absolute);
            AssetMetaStore.EnsureMeta(absolute);
            result[binding.Key] = new MaterialSlotBinding(binding.Key, "Materials/" + fileName);
        }
        return result;
    }

    /// </summary>
    private void OpenWorldAsset(string relativePath)
    {
        if (_project is null)
        {
            SetStatus(UiText.Get("请先打开项目再打开体素数据"));
            return;
        }
        var absolute = Path.GetFullPath(Path.Combine(_project.AssetsPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(absolute))
        {
            SetStatus(UiText.Format($"体素数据文件不存在：{relativePath}"));
            return;
        }

        try
        {
            var workingRelativePath = relativePath.Replace('\\', '/');
            var extension = Path.GetExtension(absolute).ToLowerInvariant();
            if (extension == ".mvworld" && IsNativeObjectDocument(absolute))
            {
                ImportNativeObjectDocument(absolute);
                return;
            }
            MaterialExchangeMetadata? importedMaterials = null;
            if (extension is ".mvmodel" or ".mvworld")
            {
                var document = ReadNativeVoxelDocument(absolute);
                _world = document.World;
                importedMaterials = document.Materials;
            }
            else if (extension is ".vox" or ".qb" or ".schem" or ".nbt")
            {
                // 外部交换格式不能直接成为可编辑工作资产；双击时先导入为原生 .mvmodel。
                _world = ReadVoxelAsset(absolute);
                var importedBaseName = Path.GetFileNameWithoutExtension(absolute);
                var importedName = importedBaseName + ".mvmodel";
                var importedPath = Path.Combine(_project.AssetsPath, "Worlds", importedName);
                for (var suffix = 2; File.Exists(importedPath); suffix++)
                {
                    importedName = $"{importedBaseName}_{suffix}.mvmodel";
                    importedPath = Path.Combine(_project.AssetsPath, "Worlds", importedName);
                }
                LargeWorldFormat.Write(importedPath, _world);
                AssetMetaStore.EnsureMeta(importedPath);
                workingRelativePath = "Worlds/" + importedName;
                SetStatus(UiText.Format($"已将外部 {extension} 导入为体素数据：{workingRelativePath}"));
            }
            else
            {
                _world = LargeWorldFormat.Read(absolute);
            }

            if (importedMaterials is not null)
            {
                var bindings = ImportNativeMaterials(_project, importedMaterials);
                var model = _sceneDocument?.Objects.FirstOrDefault(item => item.Components.Any(SceneComponentTypes.IsVoxelModel));
                if (model is not null)
                {
                    var component = model.Components.First(SceneComponentTypes.IsVoxelModel);
                    var data = SceneComponentTypes.ReadVoxelModel(component);
                    SceneComponentTypes.WriteVoxelModel(component, data with { MaterialSlots = bindings.Values.ToArray() });
                }
            }

            var primaryAssetPath = "Assets/" + workingRelativePath;
            UpdateSceneModelReference(primaryAssetPath);
            // 切换世界是新的工作上下文：清空分层所有权，并移除旧世界遗留的分层引用
            _layerOwnership.Clear();
            var removedLayers = _sceneDocument is null
                ? 0
                : ConsolidateSecondaryModelObjects(_sceneDocument, primaryAssetPath);
            LoadObjectVoxelWorlds(_project);
            MarkSceneDocumentDirty();
            _selectedVoxel = null;
            // 实际视图下一帧按相机遮罩和完整精度同步；这里预先上传另一份采样工作集
            // 会阻塞打开操作，并在下一帧因参数不匹配而立即重建。
            _pipeline?.ResetAccumulation();
            _accumulationSignature = string.Empty;
            FrameCameraOnWorld();
            SetStatus(UiText.Format($"已打开体素数据：{Path.GetFileName(workingRelativePath)}（{_world.OccupiedVoxelCount:N0} 体素）"));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
        {
            SetStatus(UiText.Format($"打开体素数据失败：{exception.Message}"));
        }
    }

    /// <summary>
    /// 把场景中其他模型组件引用的世界合并进当前世界，分层对象由此获得可见体素
    /// </summary>
    /// <param name="project">项目句柄</param>
    /// <param name="primaryPath">主世界文件绝对路径，与它相同的引用不再合并</param>
    /// <returns>成功合并的对象数量</returns>
    private static int ConsolidateSecondaryModelObjects(Scene.SceneDocument document, string primaryAssetPath)
    {
        var removed = 0;
        for (var objectIndex = document.Objects.Count - 1; objectIndex >= 0; objectIndex--)
        {
            var sceneObject = document.Objects[objectIndex];
            for (var componentIndex = sceneObject.Components.Count - 1; componentIndex >= 0; componentIndex--)
            {
                var component = sceneObject.Components[componentIndex];
                if (!SceneComponentTypes.IsVoxelModel(component)) continue;
                var model = SceneComponentTypes.ReadVoxelModel(component).Model;
                if (string.Equals(model, primaryAssetPath, StringComparison.OrdinalIgnoreCase)) continue;
                sceneObject.Components.RemoveAt(componentIndex);
                removed++;
            }

            if (sceneObject.Components.Count == 0)
            {
                document.Objects.RemoveAt(objectIndex);
            }
        }

        return removed;
    }

    // 渲染视口 GPU 管线

    private VoxelRenderParameters.FrameState BuildFrameState(SceneCamera camera, Vector2 viewLogical,
        float deviceScale, int widthOverride, int heightOverride, bool pathMode, bool outlines,
        bool showGrid = false, float gridStep = 0F, bool scenePreview = false,
        VulkanVoxelRenderPipeline? sourcePipeline = null, RenderSettings? frameSettings = null)
    {
        var framePipeline = sourcePipeline ?? _pipeline;
        NumVector3 Convert(Vector3 value) => new(value.X, value.Y, value.Z);
        var width = Math.Max(16, widthOverride);
        var height = Math.Max(16, heightOverride);
        var effectiveSettings = frameSettings ?? ResolveRenderSettings(GetActiveRenderCameraObject());
        // 截图时刻只作用于渲染视口管线，场景预览仍按时间轴当前帧采样
        var captureSampling = ReferenceEquals(framePipeline, _pipeline) && _capturePath is not null;
        return new VoxelRenderParameters.FrameState(
            Convert(camera.Position), Convert(camera.Forward), Convert(camera.Right), Convert(camera.Up),
            // 焦距与输出图像同属像素坐标；截图尺寸或分辨率比例不同时仍保持视场角。
            SceneProjection.FocalLength(new Vector2(width, height), camera),
            width, height,
            // 实时渲染与场景预览是确定性结果，稳定帧号允许管线复用上一帧；
            // 路径追踪仍需帧号驱动样本去相关。
            FrameIndex: pathMode ? framePipeline?.AccumulatedSamples ?? 0 : 0,
            framePipeline?.RegionMin ?? default,
            framePipeline?.RegionSize ?? default,
            framePipeline?.StepBudget ?? 8192,
            framePipeline?.EmissiveLightCount ?? 0,
            HuePhaseDegrees: effectiveSettings.HueCycle ? _elapsedSeconds * effectiveSettings.HueCycleSpeed % 360F : 0F,
            ShowOutlines: outlines,
            AccumulatedSamples: framePipeline?.AccumulatedSamples ?? 0,
            PathMode: pathMode,
            GridStep: gridStep,
            ShowGrid: showGrid,
            ScenePreview: scenePreview)
        {
            WaterTime = captureSampling ? _captureWaterTime : _animationPreviewTime ?? TimelineWeatherTime,
            WaterDuration = captureSampling ? _captureWaterDuration : PreviewWaterDuration,
            WeatherTime = captureSampling ? _captureWeatherTime : _animationPreviewTime ?? TimelineWeatherTime,
            NearClip = camera.NearClip,
            FarClip = float.IsFinite(camera.FarClip) ? camera.FarClip : 100_000_000F,
        };
    }

    /// <summary>
    /// 采样签名：相机、几何体、光照、材质和采样设置变化才会让已完成的路径样本失效
    /// 每帧样本数与累积样本上限不参与签名，只影响推进速度，不会改变已经收敛的结果
    /// </summary>
    private string PathSamplingSignature(Vector2 size, float deviceScale)
    {
        var settings = ResolveRenderSettings(GetActiveRenderCameraObject());
        var buffer = new StringBuilder()
            .Append(size.X.ToString("F1")).Append('x').Append(size.Y.ToString("F1")).Append('@').Append(deviceScale.ToString("F2")).Append('|')
            .Append(_world.ContentVersion).Append('|')
            .Append(settings.SunAzimuthDegrees).Append(',').Append(settings.SunElevationDegrees).Append(',')
            .Append(settings.SunIntensity).Append(',').Append(settings.ShadowSoftness).Append(',').Append(settings.ShadowSamples)
            .Append(',').Append(settings.SunShadowMethod).Append(',').Append(settings.SunShadowMapResolution)
            .Append(',').Append(settings.WaterFootprintFiltering)
            .Append(',').Append(settings.PathAdaptiveSampling ? settings.PathMaxAccumulatedSamples : 0)
            .Append(',').Append(settings.SunColor.X).Append(',').Append(settings.SunColor.Y).Append(',').Append(settings.SunColor.Z)
            .Append(',').Append(settings.SunEnabled).Append(',').Append(settings.ShowGround).Append(',').Append(settings.GroundFade)
            .Append(',').Append(EnvironmentFrame.Signature(settings))
            .Append(',').Append(settings.Backdrop.GetHashCode()).Append(',').Append(settings.GroundDetail.GetHashCode())
            .Append(',').Append(settings.GroundColor.X).Append(',').Append(settings.GroundColor.Y).Append(',').Append(settings.GroundColor.Z)
            .Append(',').Append(settings.NearFade).Append(',').Append(settings.SkyTop.X).Append(',').Append(settings.SkyTop.Y)
            .Append(',').Append(settings.SkyTop.Z).Append(',').Append(settings.SkyHorizon.X).Append(',').Append(settings.SkyHorizon.Y)
            .Append(',').Append(settings.SkyHorizon.Z).Append(',').Append(settings.SkyAmbient).Append(',').Append(settings.AmbientTint)
            .Append(',').Append(settings.FogColor.X).Append(',').Append(settings.FogColor.Y).Append(',').Append(settings.FogColor.Z)
            .Append(',').Append(settings.FogDensity).Append(',').Append(settings.FogStart).Append(',').Append(settings.FogSkyBlend).Append(',').Append(settings.FogMaxOpacity)
            .Append(',').Append(settings.FogHeight).Append(',').Append(settings.FogHeightFalloff)
            .Append(',').Append(settings.FogAnisotropy).Append(',').Append(settings.FogSunScatterStrength)
            .Append(',').Append(settings.FogSunScatterColor.X).Append(',').Append(settings.FogSunScatterColor.Y).Append(',').Append(settings.FogSunScatterColor.Z)
            .Append(',').Append(settings.FogAlbedo).Append(',').Append(settings.FogInscatterStrength)
            .Append(',').Append(settings.FogSkyFogStrength).Append(',').Append(settings.FogVolumetricSteps)
            .Append(',').Append(settings.FogViewDistance).Append(',').Append(settings.FogNoiseStrength)
            .Append(',').Append(settings.FogNoiseScale).Append(',').Append(settings.FogNoiseSpeed)
            .Append(',').Append(settings.VoxelWater).Append(',').Append(settings.WaterBlockSize).Append(',').Append(settings.WaterBlockLayers)
            .Append(',').Append(settings.WaterBlockFoam).Append(',').Append(settings.WaterShoreFoam).Append(',').Append(settings.WaterShoreWidth).Append(',').Append(settings.WaterSplashHeight).Append(',').Append(settings.WaterBlockFps).Append(',').Append(settings.WaterBlockSync)
            .Append(',').Append(settings.WaterArea)
            .Append(',').Append(settings.GroundArea)
            .Append(',').Append(settings.FogArea)
            .Append(',').Append(settings.PrecipitationArea)
            .Append(',').Append(settings.WaterSeed)
            .Append(',').Append(settings.WaterWarp)
            .Append(',').Append(settings.WaterSpread)
            .Append(',').Append(settings.WaterPatchScale)
            .Append(',').Append(settings.WaterVariation)
            .Append(',').Append(settings.FogSeed)
            .Append(',').Append(settings.FogStretch)
            .Append(',').Append(settings.PrecipitationVariation)
            .Append(',').Append(settings.PrecipitationScale)
            .Append(',').Append(_capturePath is null ? PreviewWaterDuration : _captureWaterDuration)
            .Append(',').Append(settings.ShowWater).Append(',').Append(settings.WaterHeight).Append(',').Append(settings.WaterColor).Append(',').Append(settings.WaterWaveSize).Append(',').Append(settings.WaterWaveLength).Append(',').Append(settings.WaterRoughness).Append(',').Append(settings.WaterAnimationEnabled).Append(',').Append(settings.WaterAnimationSpeed).Append(',').Append(settings.WaterFlowDirection).Append(',').Append(settings.WaterDetailStrength).Append(',').Append(settings.WaterSpecularStrength).Append(',').Append(settings.PathTracingEnabled)
            .Append(',').Append(settings.UseHardwareRayTracing).Append(',').Append(settings.HardwareRayTracingAuto)
            .Append(',').Append(settings.ForceComputePath).Append(',').Append(settings.MaxBounces).Append(',').Append(settings.PathRoughness).Append(',').Append(settings.PathMetalness)
            .Append(',').Append(settings.PathSpecularF0).Append(',').Append(settings.ResolutionScale)
            .Append(',').Append(settings.DepthOfField).Append(',').Append(settings.ApertureRadius).Append(',').Append(settings.FocusDistance)
            .Append(',').Append(settings.CameraFovDegrees).Append(',').Append(settings.CameraProjection)
            .Append(',').Append(settings.CameraOrthoHalfHeight)
            .Append(',').Append(settings.EmissiveVoxels).Append(settings.EmissiveIntensity)
            .Append(',').Append(settings.SoftFillEnabled).Append(',').Append(settings.SoftFillIntensity)
            .Append(',').Append(settings.SoftFillColor.X).Append(',').Append(settings.SoftFillColor.Y)
            .Append(',').Append(settings.SoftFillColor.Z).Append(',').Append(settings.SoftFillSize)
            .Append(',').Append(settings.SoftFillDistance)
            .Append(',').Append(settings.SunDirectLighting).Append(',').Append(settings.EmissiveDirectSampling)
            .Append(',').Append(settings.EmissiveLightTree).Append(',').Append(settings.RussianRouletteThreshold)
            .Append(',').Append(settings.RadianceClamp).Append(',').Append(settings.TransmissiveAbsorption).Append(',').Append(settings.Backend)
            .Append(',').Append(settings.PaletteShading).Append(',').Append(settings.SceneShading)
            .Append(',').Append(settings.AutoPerformanceScaling)
            .Append(",lod:").Append(settings.SceneLod.Enabled).Append(';').Append(settings.SceneLod.LevelCount)
            .Append(':').Append(string.Join(",", settings.SceneLod.Distances))
            .Append("|rlod:").Append(settings.RenderLod.Enabled).Append(';').Append(settings.RenderLod.LevelCount)
            .Append(':').Append(string.Join(",", settings.RenderLod.Distances))
            .Append(',').Append(settings.SceneBackgroundColor.X).Append(',').Append(settings.SceneBackgroundColor.Y)
            .Append(',').Append(settings.SceneBackgroundColor.Z);
        if (_timelinePreviewScene is not null && ReferenceEquals(_sceneDocument, _timelinePreviewScene))
            buffer.Append(UiText.Get("|时间轴预览:")).Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_timelinePreviewScene));
        if (GetActiveRenderCameraObject() is null)
        {
            buffer.Append("|scene:")
                .Append(_sceneOrbitYaw.ToString("F4")).Append(',')
                .Append(_sceneOrbitPitch.ToString("F4")).Append(',')
                .Append(_sceneCameraDistance.ToString("F3")).Append(',')
                .Append(_scenePan.X.ToString("F2")).Append(',').Append(_scenePan.Y.ToString("F2")).Append(',')
                .Append(_sceneFreeMoveHeight.ToString("F2")).Append(',')
                .Append(_sceneNearClip.ToString("F3")).Append(',').Append(_sceneFarClip.ToString("F1")).Append(',')
                .Append(_sceneFieldOfView.ToString("F1"));
        }
        else
        {
            buffer.Append('|').Append(RenderCameraSignature());
        }

        buffer.Append("|t:").Append(CurrentSamplingTime).Append("|w:").Append(CurrentWaterSamplingTime);
        return buffer.ToString();
    }

    /// <summary>
    /// 显示签名：只有后处理与显示参数参与，变化时直接重跑收尾通道，不重新采样
    /// </summary>
    private string PathDisplaySignature()
    {
        var settings = ResolveRenderSettings(GetActiveRenderCameraObject());
        return new StringBuilder()
            .Append(settings.Saturation).Append(',').Append(settings.HueShiftDegrees).Append(',')
            .Append(settings.HueCycle).Append(',').Append(settings.HueCycleSpeed).Append(',')
            .Append(settings.ColorContrast).Append(',').Append(settings.Brightness).Append(',').Append(settings.Tone)
            .Append(',').Append(settings.Exposure).Append(',').Append(settings.Gamma).Append(',').Append(settings.WhiteBalance)
            .Append(',').Append(settings.Vignette).Append(',').Append(settings.Dither)
            .Append(',').Append(settings.FilmGrainIntensity).Append(',').Append(settings.FilmGrainSize)
            .Append(',').Append(settings.PosterizeLevels).Append(',').Append(settings.PosterizeMix)
            .Append(',').Append(settings.SplitToneShadows).Append(',').Append(settings.SplitToneHighlights)
            .Append(',').Append(settings.SplitToneBalance).Append(',').Append(settings.SplitToneMix)
            .Append(',').Append(settings.PathDenoising).Append(',').Append(settings.PathDenoiseStrength)
            .Append(',').Append(settings.BloomEnabled).Append(',').Append(settings.BloomIntensity)
            .Append(',').Append(settings.BloomThreshold).Append(',').Append(settings.BloomRadius)
            .Append(',').Append(settings.WeatherWindStrength).Append(',').Append(settings.WeatherWindDirection)
            .Append(',').Append(settings.WeatherRainIntensity).Append(',').Append(settings.WeatherSnowIntensity)
            .Append(',').Append(settings.SnowShapes).Append(',').Append(settings.SnowPattern).Append(',').Append(settings.SnowSize)
            .Append(',').Append(settings.WeatherStormIntensity).Append(',').Append(settings.WeatherHeatHaze)
            .Append(',').Append(settings.WeatherLightningFrequency)
            .Append(',').Append(settings.WeatherSeed)
            .Append(',').Append(settings.WeatherViewDistance)
            .Append(',').Append(CurrentSamplingTime)
            .Append(',').Append(settings.AmbientOcclusionEnabled).Append(',').Append(settings.AoStrength)
            .Append(',').Append(settings.AoPower).Append(',').Append(settings.AoSamples)
            .Append(',').Append(settings.VoxelIndirectLightStrength).Append(',').Append(settings.ProbeVolumeGiStrength)
            .Append(',').Append(settings.RealtimeAntiAliasingSamples).Append(',').Append(settings.RealtimeAntiAliasingPattern)
            .Append(',').Append(settings.RealtimeAntiAliasingSpread).Append(',').Append(settings.FxaaThreshold)
            .Append(',').Append(settings.FxaaStrength)
            .ToString();
    }

    private readonly VoxelWorld _emptyScenePreviewWorld = new();

    /// <summary>
    /// 按项目选定的画面比例算出渲染与显示的有效矩形：比例之外留黑边，自由比例时铺满整个视图。
    /// </summary>
    private (Vector2 Offset, Vector2 Size) ResolveRenderFrameRect(Vector2 size)
    {
        var aspect = _projectSettings?.FindAspectPreset()?.Aspect ?? 0F;
        if (aspect <= 0F || size.X <= 0F || size.Y <= 0F) return (Vector2.Zero, size);
        if (size.X / size.Y > aspect)
        {
            var width = size.Y * aspect;
            return (new Vector2((size.X - width) * 0.5F, 0F), new Vector2(width, size.Y));
        }

        var height = size.X / aspect;
        return (new Vector2(0F, (size.Y - height) * 0.5F), new Vector2(size.X, height));
    }

    /// <summary>
    /// 按输出图像的真实宽高比绘制渲染纹理。
    /// 纹理比例与视图不一致时居中裁切铺满（cover）而不是留黑边：
    /// 截图指定分辨率或复用上一帧纹理只持续很短时间，留黑边会让画面
    /// 先“变窄”再恢复，裁切则始终保持几何不变形、也不会突然出现黑框。
    /// </summary>
    private static void DrawPipelineImage(ImDrawListPtr drawList, VulkanVoxelRenderPipeline pipeline,
        Vector2 origin, Vector2 size)
    {
        var uvMax = pipeline.DisplayUvMax;
        var textureWidth = pipeline.OutputWidth * uvMax.X;
        var textureHeight = pipeline.OutputHeight * uvMax.Y;
        if (textureWidth <= 0F || textureHeight <= 0F || size.X <= 0F || size.Y <= 0F) return;
        var textureAspect = textureWidth / textureHeight;
        var viewAspect = size.X / size.Y;
        var uvMin = Vector2.Zero;
        // 常规帧只差像素取整的千分之一以内，直接铺满；比例明显不同才裁切多余方向
        if (MathF.Abs(textureAspect / viewAspect - 1F) > 0.01F)
        {
            if (textureAspect > viewAspect)
            {
                // 纹理更宽：裁掉左右两侧，保留中间
                var visible = viewAspect / textureAspect;
                var inset = uvMax.X * (1F - visible) * 0.5F;
                uvMin = new Vector2(inset, 0F);
                uvMax = new Vector2(uvMax.X - inset, uvMax.Y);
            }
            else
            {
                // 纹理更高：裁掉上下两端，保留中间
                var visible = textureAspect / viewAspect;
                var inset = uvMax.Y * (1F - visible) * 0.5F;
                uvMin = new Vector2(0F, inset);
                uvMax = new Vector2(uvMax.X, uvMax.Y - inset);
            }
        }
        drawList.AddImage(pipeline.DisplayTextureId, origin, origin + size, uvMin, uvMax);
    }

    /// <summary>
    /// 用 Vulkan Compute 绘制场景基础几何和无限网格，空场景也保留网格。
    /// </summary>
    private bool TryRenderGpuSceneView(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera)
        => RenderWithTimelinePreview(() =>
        {
            // 此处才是本帧实际的场景。退出预览作用域后，SceneViewportWorld 会重新指向编辑姿态。
            var showGeometry = _project is not null && IsVoxelWorldVisible();
            if (TryRenderGpuSceneViewCore(drawList, origin, size, camera, showGeometry)) return true;
            _axisOcclusionWorld = showGeometry ? GetSceneInspectionWorld(SceneViewportWorld()) : _emptyScenePreviewWorld;
            return false;
        });

    private Task<VulkanVoxelRenderPipeline.PreparedWorkset>? _initialSceneWorksetTask;
    private VoxelWorld? _initialSceneWorksetWorld;
    private int _initialSceneWorksetVersion;
    private int _initialSceneWorksetGeneration;
    private long _initialSceneVisibilitySignature;
    private bool _sceneWorksetPreparing;

    private bool TryRenderGpuSceneViewCore(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera,
        bool showGeometry)
    {
        _sceneWorksetPreparing = false;
        if (_project is null) return false;
        // 用户明确选择CPU后端时直接走CPU预览，不再初始化显卡管线
        var sceneSettings = CurrentSceneRenderSettings;
        if (sceneSettings.Backend == RenderBackend.Cpu) return false;
        if (_gpuState.DeviceState != GpuDeviceState.Ready || _vulkan is null || _imguiRenderer is null) return false;
        var sceneHealth = _gpuState.Scene;
        var nowMs = Environment.TickCount64;
        if (sceneHealth.State == GpuPipelineState.Failed) return false;
        if (sceneHealth.State == GpuPipelineState.WaitingRetry && nowMs < sceneHealth.NextRetryAtMs) return false;
        // 失败阶段按当前真正执行到的步骤记录，提交失败不能被误记为工作集准备失败
        var stage = UiText.Get("编译场景预览管线");
        try
        {
            var pipeline = _scenePipeline ?? CreateScenePipeline();
            stage = UiText.Get("准备工作集");
            pipeline.HardwareRayTracingPreferred = !sceneSettings.ForceComputePath &&
                (sceneSettings.HardwareRayTracingAuto || sceneSettings.UseHardwareRayTracing);
            pipeline.QueueHardwarePipeline();
            if (pipeline.SyncTotalCells != 0 && _initialSceneWorksetTask is { IsCompleted: true })
            {
                _ = _initialSceneWorksetTask.Exception;
                _initialSceneWorksetTask = null;
                _initialSceneWorksetWorld = null;
            }
            // 建管线期间先不触碰工作集缓冲，避免驱动内部锁让 UI 等待后台创建。
            if (pipeline.IsInitializing)
            {
                sceneHealth.MarkCompiling(_gpuState.DeviceGeneration);
                return false;
            }
            if (pipeline.InitializationError is { } initializationError)
                throw new InvalidOperationException(initializationError);
            // 编译完成后进入工作集准备与首次上传阶段，失败阶段据此区分
            sceneHealth.MarkPreparingWorkset(_gpuState.DeviceGeneration);
            // 笔划期间把改动范围告诉管线：加速结构保留笔划开始时的版本，
            // 视口只在这个范围内改走当前工作集的软件求交，拖动绘制因此不必每笔重建 BLAS。
            // 鼠标一旦松开就结束区域，管线会立即重建一次加速结构恢复整帧硬件求交
            var strokeEditing = (_strokeEditRegionActive && ImGui.IsMouseDown(ImGuiMouseButton.Left)) ||
                                _simulatedStrokeHold;
            if (_strokeEditRegionActive && !strokeEditing) _strokeEditRegionActive = false;
            pipeline.SetEditRegion(strokeEditing, _strokeEditRegionMinimum, _strokeEditRegionMaximum);
            // 冻结笔划期间的工作集：区域内新几何单独上传，每笔只传几十到几百格，
            // 不再重建整份工作集与 BVH；松手后解除冻结，下一帧恢复一次全量同步
            if (strokeEditing)
            {
                // 只有区域内容真的变化才重新上传：每帧同步上传会把帧率拖到个位数，
                // 表现就是画面几乎不动、像没画出来
                var regionSignature = HashCode.Combine(_world.ContentVersion,
                    _strokeEditRegionMinimum, _strokeEditRegionMaximum);
                if (regionSignature != _strokeRegionSignature)
                {
                    _strokeRegionSignature = regionSignature;
                    pipeline.SetEditRegionCells(BuildEditRegionCells(pipeline, _strokeEditRegionMinimum,
                        _strokeEditRegionMaximum));
                }

                pipeline.SetEditRegionFrozen(true);
            }
            else
            {
                _strokeRegionSignature = 0;
                pipeline.SetEditRegionCells(null);
                pipeline.SetEditRegionFrozen(false);
            }
            var settings = sceneSettings.CreateScenePreview();
            if (showGeometry && !SoloDrawing && (!IsVoxelEditingMode || _editWaterPercent > 0) &&
                _sceneDocument?.Environment is { ShowWater: true, WaterScenePreview: true } sea)
                sea.ApplyWaterTo(settings);
            // 只改本帧的预览副本。负视场参数由公共渲染参数打包器按正交半高生成。
            settings.CameraProjection = camera.Orthographic
                ? CameraProjectionMode.Orthographic : CameraProjectionMode.Perspective;
            if (camera.Orthographic)
                settings.CameraOrthoHalfHeight = size.Y * 0.5F * SceneProjection.WorldPerPixel(size, camera, 0F);
            settings.SceneBackgroundColor = _editorSettings.SceneRenderSettings.SceneBackgroundColor;
            var coreWatch = System.Diagnostics.Stopwatch.StartNew();
            double worldMs = 0, syncMs = 0;
            // 松手窗口内先确认实例显示是否可用：不可用就只能退回整份同步
            if (_sceneSettleDisplay && !_sceneSettleDiagLogged)
            {
                _sceneSettleDiagLogged = true;
                MVoxelLog.Info($"松手窗口实例显示：显示几何={showGeometry}，实例对象={_dragInstanceObjectId}，" +
                    UiText.Format($"静态世界={_dragInstanceStaticWorld is not null}，对象世界={_dragInstanceObjectWorld is not null}"));
            }

            var settleApplied = TryApplySceneSettle(pipeline, settings.SceneLod);
            // 拖动对象实例：静态世界在拖动开始时已算好并排除被拖对象，
            // 每步只改实例平移；松手后到新工作集建好之前继续沿用这套显示
            var dragTargetId = _sceneGizmoGridDragObjectId;
            var instanceId = dragTargetId ?? (_sceneSettleDisplay ? _dragInstanceObjectId : StableId.Empty);
            var dragInstance = !settleApplied && showGeometry && instanceId != StableId.Empty &&
                _dragInstanceObjectId == instanceId &&
                _dragInstanceStaticWorld is not null && _dragInstanceObjectWorld is not null &&
                pipeline.CanUseDragPreview(_dragInstanceObjectWorld.OccupiedVoxelCount);
            var sceneWorld = dragInstance
                ? _dragInstanceStaticWorld
                : showGeometry ? SceneViewportWorld() : null;
            // 小中型场景整份常驻即可：按视角区块剔除会让每次转动相机都重建工作集，
            // 反而把稳定的帧率拖到三四十帧。只有超大世界才值得付出这个重建代价。
            var frustumCulling = !dragInstance && showGeometry &&
                sceneWorld is { OccupiedVoxelCount: > 500_000 } && !KeepFullWorldResident(sceneWorld);
            var sceneChunkFilter = frustumCulling ? SceneProjection.CreateChunkFilter(camera, size) : null;
            var sceneVisibilitySignature = frustumCulling
                ? SceneProjection.ChunkVisibilitySignature(camera, size)
                : 0L;
            var sceneModelLod = !dragInstance && sceneWorld is not null
                ? BuildModelLodView(settings.SceneLod, camera, sceneWorld)
                : null;
            worldMs = coreWatch.Elapsed.TotalMilliseconds;
            //导航期间冻结内部体素判定，停下并稳定后最多切换一次，
            //避免相机在实体格边缘来回扫动时整份重建工作集与加速结构
            UpdateSceneInteriorStability(camera);
            //相机每动一帧就要整帧重新求交着色，抗锯齿多采样会把单帧代价按采样数成倍放大；
            //导航期间只压到单采样，分辨率、光照与材质效果全部保留，停下后立即恢复项目设定
            if (_sceneNavigationActive && settings.RealtimeAntiAliasingSamples > 1)
            {
                settings = settings.CreateSceneNavigationPreview();
            }
            if (dragInstance)
            {
                var dragObjectWorld = _sceneSliceEnabled
                    ? _sliceDragCache.Display(_dragInstanceObjectWorld!, CurrentCut with { Shift = _sceneGizmoGridDragCells },
                        _sliceGhost, _sliceEdges)
                    : _dragInstanceObjectWorld!;
                pipeline.SyncWorldDragPreview(SliceDisplay(_dragInstanceStaticWorld!), dragObjectWorld,
                    _sceneGizmoGridDragCells, 0, settings.SceneLod,
                    new System.Numerics.Vector3(camera.Position.X, camera.Position.Y, camera.Position.Z),
                    greedyMerge: false, includeInterior: IncludeInteriorVoxels || (_sceneSliceEnabled && _sliceGhost),
                    //旋转预览的档内残差交给实例变换，逐帧只更新 TLAS，不重建体素几何
                    rotation: _sceneGizmoGridDragRotation, pivot: _sceneGizmoGridDragPivot,
                    //选中对象时已在空闲帧把静态世界工作集建好；内部体素变体参数不同，不能复用
                    staticPrepared: _sceneSliceEnabled || IncludeInteriorVoxels ? null : _dragInstanceStaticPrepared);
            }
            else
            {
                if (!settleApplied)
                {
                    pipeline.ClearDragPreview();
                    VulkanVoxelRenderPipeline.PreparedWorkset? initialPrepared = null;
                    if (pipeline.SyncTotalCells == 0 && sceneWorld is { OccupiedVoxelCount: > 100_000 } &&
                        !_sceneSliceEnabled && !IncludeInteriorVoxels && !settings.SceneLod.Enabled &&
                        sceneModelLod is null && GetChunkOwners(sceneWorld) is not null)
                    {
                        if (_initialSceneWorksetTask is null || !ReferenceEquals(_initialSceneWorksetWorld, sceneWorld) ||
                            _initialSceneWorksetVersion != sceneWorld.ContentVersion ||
                            _initialSceneVisibilitySignature != sceneVisibilitySignature)
                        {
                            if (_initialSceneWorksetTask is { IsCompleted: false })
                            {
                                _sceneWorksetPreparing = true;
                                sceneHealth.MarkPreparingWorkset(_gpuState.DeviceGeneration);
                                return false;
                            }
                            if (_initialSceneWorksetTask is { IsCompleted: true }) _ = _initialSceneWorksetTask.Exception;
                            _initialSceneWorksetWorld = sceneWorld;
                            _initialSceneWorksetVersion = sceneWorld.ContentVersion;
                            _initialSceneWorksetGeneration = _gpuState.DeviceGeneration;
                            _initialSceneVisibilitySignature = sceneVisibilitySignature;
                            _initialSceneWorksetTask = Task.Run(() => VulkanVoxelRenderPipeline.PrepareWorkset(
                                VoxelGpuWorkset.Build(sceneWorld, greedyMerge: false, chunkFilter: sceneChunkFilter)));
                        }
                        if (!_initialSceneWorksetTask.IsCompleted)
                        {
                            _sceneWorksetPreparing = true;
                            sceneHealth.MarkPreparingWorkset(_gpuState.DeviceGeneration);
                            return false;
                        }
                        try
                        {
                            initialPrepared = _initialSceneWorksetTask.GetAwaiter().GetResult();
                            if (initialPrepared.Workset.SourceVersion != sceneWorld.ContentVersion ||
                                _initialSceneWorksetGeneration != _gpuState.DeviceGeneration) initialPrepared = null;
                        }
                        catch (Exception exception)
                        {
                            MVoxelLog.Warn($"后台场景工作集准备失败，回退同步构建：{exception.Message}");
                        }
                        _initialSceneWorksetTask = null;
                        _initialSceneWorksetWorld = null;
                    }
                    else if (_initialSceneWorksetTask is { IsCompleted: true })
                    {
                        _ = _initialSceneWorksetTask.Exception;
                        _initialSceneWorksetTask = null;
                        _initialSceneWorksetWorld = null;
                    }
                    pipeline.SyncWorld(sceneWorld is not null ? SliceDisplay(sceneWorld) : _emptyScenePreviewWorld,
                        0, settings.SceneLod,
                        new System.Numerics.Vector3(camera.Position.X, camera.Position.Y, camera.Position.Z),
                        greedyMerge: false,
                        includeInterior: IncludeInteriorVoxels || (_sceneSliceEnabled && _sliceGhost),
                        chunkFilter: sceneChunkFilter,
                        visibilitySignature: sceneVisibilitySignature,
                        modelLod: sceneModelLod, prebuilt: initialPrepared?.Workset, prepared: initialPrepared);
                }
            }

            syncMs = coreWatch.Elapsed.TotalMilliseconds - worldMs;
            if (!pipeline.IsAvailable)
            {
                if (pipeline.InitializationError is { } error) throw new InvalidOperationException(error);
                sceneHealth.MarkPreparingWorkset(_gpuState.DeviceGeneration);
                return false;
            }
            PushSceneProbeVolume();
            var sceneDeposits = CollectSurfaceDeposits(uint.MaxValue);
            var depositsMs = coreWatch.Elapsed.TotalMilliseconds;
            pipeline.SetSurfaceDeposits(sceneDeposits, ResolveReceiverLayerTable(sceneDeposits, uint.MaxValue,
                sceneVisibility: true, pipeline.Workset.Origin));
            // 拖动实例的体素快照已经在建结构时带上选中标记，拖动期间不需要
            // 再为 29 万体素重建一份选中世界；其它选中子对象的外轮廓在松手后恢复。
            // 切换帧先跳过选中世界与描边（约 60ms），下一帧再补，避免和加速结构重建挤在同一帧
            pipeline.SetSceneSelection(showGeometry && !IsVoxelDrawingMode && !dragInstance && !settleApplied
                ? GetSelectedSubtreeWorld()
                : null);
            // 描边只在体素编辑模式下出现，并且只描边当前编辑模型；退出编辑一律不描边。
            // 选中标记与描边蒙版只标记状态，最后由管线合并成一次逐格标记上传
            pipeline.SetOutlineMask(showGeometry && ShowVoxelSurfaceGrid && !settleApplied ? GetVoxelEditOutlineWorld() : null);
            pipeline.FlushCellMarks();

            var scale = MathF.Max(0.5F, ImGui.GetIO().DisplayFramebufferScale.X);
            var width = Math.Max(16, (int)(size.X * scale));
            var height = Math.Max(16, (int)(size.Y * scale));
            var frame = BuildFrameState(camera, size, scale, width, height,
                pathMode: false, outlines: ShowVoxelSurfaceGrid, scenePreview: true,
                showGrid: _showGrid, gridStep: 1F, sourcePipeline: pipeline) with
            {
                SliceGhostOpacity = _sceneSliceEnabled && _sliceGhost ? _sliceOpacity : -1F,
                SliceCutEdges = _sceneSliceEnabled && _sliceEdges,
                EditWaterOpacity = IsVoxelEditingMode ? _editWaterPercent / 100F : 1F
            };
            var submitsBefore = pipeline.SubmitCount;
            var fenceBefore = pipeline.FenceWaitTotalMs;
            // 视口性能日志需要 GPU 时间戳来区分 CPU 等待与 GPU 计算；
            // 采样是异步回读，不阻塞 GPU，也只在真正提交 Compute 的帧生效
            pipeline.GpuProfilingEnabled = pipeline.GpuTimingSupported;
            // 设备创建前生效，运行中切换需要重建渲染设备
            VulkanWindowContext.ForceComputePath = _renderSettings.ForceComputePath;
            pipeline.GpuTimingToken = _analysisLive.Serial;
            var performanceMark = PerformanceMark();
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var renderWatch = System.Diagnostics.Stopwatch.StartNew();
            stage = UiText.Get("提交场景预览");
            if (!pipeline.RenderSceneView(settings, frame, width, height))
                throw new InvalidOperationException(UiText.Get("显卡场景预览提交失败"));
            renderWatch.Stop();
            if (coreWatch.Elapsed.TotalMilliseconds >= 80.0)
            {
                MVoxelLog.Warn($"场景帧分解：总计 {coreWatch.Elapsed.TotalMilliseconds:0.0}ms，" +
                    UiText.Format($"取世界 {worldMs:0.0}ms，同步 {syncMs:0.0}ms，") +
                    UiText.Format($"发光面 {depositsMs - syncMs - worldMs:0.0}ms，") +
                    UiText.Format($"渲染提交 {renderWatch.Elapsed.TotalMilliseconds:0.0}ms，") +
                    UiText.Format($"切换完成 {settleApplied}，实例显示 {dragInstance}"));
            }
            StartupTimeline.Mark(StartupTimeline.MilestonePreviewFrame);
            RecordViewportFrame(_sceneViewportPerformance, pipeline, renderWatch.Elapsed.TotalMilliseconds,
                submitsBefore, fenceBefore, allocatedBefore, width, height);
            RecordPerformanceViewport(pipeline, renderWatch.Elapsed.TotalMilliseconds, submitsBefore,
                fenceBefore, width, height, pathTracing: false);
            MeasureSince(performanceMark, ref _analysisLive.ViewportCpuMs);

            sceneHealth.MarkDrawable(_gpuState.DeviceGeneration);
            DrawPipelineImage(drawList, pipeline, origin, size);
            // 保存已经提交的同一份组合结果，轴线与本帧体素共享动画姿态、显隐及剖切。
            _axisOcclusionWorld = sceneWorld is null ? _emptyScenePreviewWorld : GetSceneInspectionWorld(sceneWorld);
            return true;
        }
        catch (Exception exception)
        {
            HandleScenePreviewFailure(exception, stage);
            return false;
        }
    }

    /// <summary>
    /// 场景预览异常：只释放场景管线并按状态机退避重试，不影响渲染视口
    /// </summary>
    /// <param name="exception">导致本帧失败的异常</param>
    /// <param name="overrideStage">已经明确的失败阶段，为空时按当前管线状态推断</param>
    private void HandleScenePreviewFailure(Exception exception, string? overrideStage = null)
    {
        if (_vulkan?.IsDeviceLost == true || IsDeviceLostException(exception))
        {
            _vulkan?.MarkDeviceLost();
            BeginGpuDeviceRecovery(exception.Message);
            DisposeScenePipeline();
            MVoxelLog.Error("场景预览因显卡设备丢失中断", exception);
            return;
        }
        var health = _gpuState.Scene;
        var stage = overrideStage ?? health.State switch
        {
            GpuPipelineState.Compiling => UiText.Get("编译场景预览管线"),
            GpuPipelineState.PreparingWorkset => UiText.Get("准备工作集"),
            _ => UiText.Get("提交场景预览"),
        };
        var nowMs = Environment.TickCount64;
        var shouldLog = health.RecordFailure(stage, exception.Message, nowMs, _gpuState.DeviceGeneration);
        DisposeScenePipeline();
        RefreshGpuCompatibilityFields();
        if (shouldLog)
            MVoxelLog.Error($"Vulkan场景预览失败（{stage}），已释放场景管线并进入重试等待", exception);
        else
            MVoxelLog.Warn($"Vulkan场景预览再次失败（{stage}）：{exception.Message}");
    }

    /// <summary>
    /// 释放场景预览管线并清空其失效的累积签名、异步工作集引用与纹理绑定
    /// </summary>
    private void DisposeScenePipeline()
    {
        try { _scenePipeline?.Dispose(); }
        catch (Exception exception) { MVoxelLog.Warn($"释放异常场景预览管线失败：{exception.Message}"); }
        _scenePipeline = null;
        _sceneWorksetPreparing = false;
        _strokeRegionSignature = 0;
        _initialSceneWorksetTask = null;
        _initialSceneWorksetWorld = null;
        _initialSceneWorksetVersion = 0;
        _initialSceneVisibilitySignature = 0;
    }

    /// <summary>
    /// 只有相机实际进入实体体素时才恢复内部体素。
    /// 不能用世界 AABB 判断：大型地形的包围盒通常包含大量空气，
    /// 仅位于 AABB 内并不代表相机在模型内部，否则近距离观察会突然显示整块内部结构。
    /// 相机在实体外时仍使用强制内部体素剔除，渲染与导出路径始终保持剔除。
    /// </summary>
    private bool IsCameraInsideOccupiedVoxel(SceneCamera camera, VoxelWorld? world = null)
    {
        var coordinate = new VoxelCoord64(
            (long)MathF.Floor(camera.Position.X),
            (long)MathF.Floor(camera.Position.Y),
            (long)MathF.Floor(camera.Position.Z));
        return (world ?? _world).TryGet(coordinate, out var value) && !value.IsEmpty;
    }

    /// <summary>
    /// 绘制 Vulkan Compute 渲染标签页，GPU 不可用时返回 false
    /// </summary>
    private bool TryRenderGpuPathView(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera)
        => RenderWithTimelinePreview(() => TryRenderGpuPathViewCore(drawList, origin, size,
            GetActiveRenderCameraObject() is null ? camera : GetRenderViewCamera()));

    // 首次渲染大型、无 LOD 的组合世界时，工作集和 BVH 是纯 CPU 数据，可在后台准备。
    // 组合世界是缓存快照；只在引用与版本仍匹配时采用结果。
    private Task<VulkanVoxelRenderPipeline.PreparedWorkset>? _initialRenderWorksetTask;
    private VoxelWorld? _initialRenderWorksetWorld;
    private int _initialRenderWorksetVersion;
    private int _initialRenderWorksetGeneration;

    private bool TryRenderGpuPathViewCore(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        var effective = ResolveRenderSettings(GetActiveRenderCameraObject());
        if (effective.Backend == RenderBackend.Cpu) return false;
        if (_gpuState.DeviceState != GpuDeviceState.Ready || _vulkan is null || _imguiRenderer is null) return false;
        var renderHealth = _gpuState.Render;
        var nowCheck = Environment.TickCount64;
        if (renderHealth.State == GpuPipelineState.Failed) return false;
        if (renderHealth.State == GpuPipelineState.WaitingRetry && nowCheck < renderHealth.NextRetryAtMs) return false;
        if (_pipeline is null) InitializeVoxelPipeline(effective.PathTracingEnabled);
        if (_pipeline is not { } pipeline) return false;
        // 失败阶段按当前真正执行到的步骤记录，提交失败不能被误记为工作集准备失败
        var stage = UiText.Get("编译渲染管线");
        try
        {
            pipeline.SelectMode(effective.PathTracingEnabled);
            // 硬件编译与基础管线、工作集准备重叠，仍遵循项目设置和驱动回退。
            pipeline.HardwareRayTracingPreferred = !_pathViewForceSoftware && !effective.ForceComputePath &&
                (effective.HardwareRayTracingAuto || effective.UseHardwareRayTracing);
            pipeline.QueueHardwarePipeline();
            var compiling = pipeline.IsInitializing;
            if (pipeline.InitializationError is { } initializationError)
                throw new InvalidOperationException(initializationError);
            // 只重叠纯 CPU 构建，创建或映射 Vulkan 缓冲仍等驱动编译结束。
            stage = UiText.Get("准备工作集");
            if (compiling) renderHealth.MarkCompiling(_gpuState.DeviceGeneration);
            else renderHealth.MarkPreparingWorkset(_gpuState.DeviceGeneration);
            var pathFrameWatch = System.Diagnostics.Stopwatch.StartNew();
            double pathSyncMs = 0, pathDepositMs = 0, pathFrameStateMs = 0, pathSubmitMs = 0;
            // 路径追踪需要任意方向的间接光、反射与阴影，使用完整世界的保守集合；
            // 实时渲染按可见视锥并外扩远裁剪面范围内的贡献区块。正交投影没有可用的
            // 视锥斜率，同样退回完整世界，避免错误剔除
            SceneCamera? renderCullCamera = null;
            if (effective.CameraProjection != CameraProjectionMode.Orthographic)
            {
                renderCullCamera = camera with
                {
                    FieldOfViewDegrees = effective.CameraFovDegrees > 0F
                        ? effective.CameraFovDegrees
                        : camera.FieldOfViewDegrees,
                };
            }
            // 导出/截图按完整世界渲染：输出分辨率与视口比例可能不同，
            // 不能沿用交互视口基于窗口尺寸的保守裁剪
            EnvironmentFrame.Resolve(effective, new(camera.Position.X,camera.Position.Y,camera.Position.Z), CurrentSamplingTime);
            var naturalWorld = _viewNature.Apply(GetRenderWorld(GetActiveRenderCullingMask()), effective, CurrentSamplingTime);
            var renderWorld = _viewBreakers.Apply(naturalWorld, effective,
                CurrentWaterSamplingTime, _capturePath is not null ? _captureWaterDuration : PreviewWaterDuration);
            var renderChunkFilter = effective.PathTracingEnabled || renderCullCamera is null ||
                KeepFullWorldResident(renderWorld) ||
                _capturePath is not null
                ? null
                : SceneProjection.CreateRenderChunkFilter(renderCullCamera.Value, size);
            var renderVisibilitySignature = renderCullCamera is { } culling && renderChunkFilter is not null
                ? SceneProjection.ChunkVisibilitySignature(culling, size)
                : 0L;
            var renderModelLod = BuildModelLodView(effective.RenderLod, camera, renderWorld);
            VulkanVoxelRenderPipeline.PreparedWorkset? initialPrepared = null;
            if (!pipeline.HasCurrentWorld(renderWorld) && renderWorld.OccupiedVoxelCount > 100_000 &&
                renderChunkFilter is null && !effective.RenderLod.Enabled && renderModelLod is null &&
                !pipeline.CanUseBrickResidency(renderWorld, filtered: false) && GetChunkOwners(renderWorld) is not null)
            {
                if (_initialRenderWorksetTask is null || !ReferenceEquals(_initialRenderWorksetWorld, renderWorld) ||
                    _initialRenderWorksetVersion != renderWorld.ContentVersion ||
                    _initialRenderWorksetGeneration != _gpuState.DeviceGeneration)
                {
                    if (_initialRenderWorksetTask is { IsCompleted: false })
                    {
                        return false;
                    }
                    if (_initialRenderWorksetTask is { IsCompleted: true }) _ = _initialRenderWorksetTask.Exception;
                    _initialRenderWorksetWorld = renderWorld;
                    _initialRenderWorksetVersion = renderWorld.ContentVersion;
                    _initialRenderWorksetGeneration = _gpuState.DeviceGeneration;
                    _initialRenderWorksetTask = Task.Run(() =>
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        var workset = VoxelGpuWorkset.Build(renderWorld, greedyMerge: true);
                        var buildMs = watch.Elapsed.TotalMilliseconds;
                        var prepared = VulkanVoxelRenderPipeline.PrepareWorkset(workset);
                        MVoxelLog.Info($"渲染工作集后台准备：{workset.Cells.Count:N0} 格，收集与合并 {buildMs:0.0} ms，BVH 与打包 {watch.Elapsed.TotalMilliseconds - buildMs:0.0} ms");
                        return prepared;
                    });
                }
                if (compiling || !_initialRenderWorksetTask.IsCompleted) return false;
                try
                {
                    initialPrepared = _initialRenderWorksetTask.GetAwaiter().GetResult();
                    if (initialPrepared.Workset.SourceVersion != renderWorld.ContentVersion ||
                        _initialRenderWorksetGeneration != _gpuState.DeviceGeneration) initialPrepared = null;
                }
                catch (Exception exception)
                {
                    MVoxelLog.Warn($"后台渲染工作集准备失败，回退同步构建：{exception.Message}");
                }
                _initialRenderWorksetTask = null;
                _initialRenderWorksetWorld = null;
            }
            else if (_initialRenderWorksetTask is { IsCompleted: true })
            {
                _ = _initialRenderWorksetTask.Exception;
                _initialRenderWorksetTask = null;
                _initialRenderWorksetWorld = null;
            }
            if (compiling) return false;
            pipeline.SetSceneLights(CollectSceneLights(GetActiveRenderCullingMask()));
            pipeline.SyncWorld(renderWorld, 0, effective.RenderLod,
                new System.Numerics.Vector3(camera.Position.X, camera.Position.Y, camera.Position.Z),
                chunkFilter: renderChunkFilter, visibilitySignature: renderVisibilitySignature,
                modelLod: renderModelLod, prebuilt: initialPrepared?.Workset, prepared: initialPrepared);
            pathSyncMs = pathFrameWatch.Elapsed.TotalMilliseconds;
            // 首帧工作集是在渲染视图按需上传的，因此不能在 SyncWorld 之前用
            // IsAvailable 拦截；否则“尚未上传”会永远阻止上传，永久退回 CPU 预览。
            if (!pipeline.IsAvailable)
            {
                if (pipeline.InitializationError is { } error) throw new InvalidOperationException(error);
                if (pipeline.IsInitializing) renderHealth.MarkCompiling(_gpuState.DeviceGeneration);
                else renderHealth.MarkPreparingWorkset(_gpuState.DeviceGeneration);
                return false;
            }
            var renderMask = GetActiveRenderCullingMask();
            var renderDeposits = CollectSurfaceDeposits(renderMask);
            pipeline.SetSurfaceDeposits(renderDeposits, ResolveReceiverLayerTable(renderDeposits, renderMask,
                sceneVisibility: false, pipeline.Workset.Origin));
            pathDepositMs = pathFrameWatch.Elapsed.TotalMilliseconds;
            var scale = _lastRenderViewportScale;
            var previewSettings = effective.CreateLargeScenePreview(pipeline.SyncTotalCells);
            // 交互渲染每帧只追加一个路径样本：累加样本上限和最终画质不变，
            // 但单帧 GPU 时间减半，转视角和进度刷新不再被整帧路径追踪拖住
            // 只在交互时压到每帧 1 个样本；空闲时按项目设置批量推进，避免被帧率卡住
            var cameraNavigating = _renderViewportDrawn && (ImGui.IsMouseDragging(ImGuiMouseButton.Right) ||
                                   ImGui.IsMouseDragging(ImGuiMouseButton.Middle));
            var settingsInteracting = Environment.TickCount64 - _renderSettingsInteractionAt < 150 && !cameraNavigating;
            if (cameraNavigating || settingsInteracting) previewSettings.PathSamplesPerFrame = 1;
            if (cameraNavigating && !_navigationWasActive && previewSettings.NavigationSamplingRelief)
            {
                var relief = previewSettings.CreateNavigationPreview();
                MVoxelLog.Info($"转视角采样降级：阴影采样 {relief.ShadowSamples}，" +
                    UiText.Format($"反射遮挡 {relief.GlassReflectionOcclusion:0.00}，反射分段 {relief.GlassReflectionBounces}"));
            }
            _navigationWasActive = cameraNavigating;
            // 相机交互也按完整视口像素渲染，不能通过缩小图像再放大换帧率。
            // 只有用户在渲染配置中主动调整的 ResolutionScale 可以改变内部尺寸。
            var renderScale = Math.Clamp(previewSettings.ResolutionScale, 0.25F, 1F);
            // 项目里选定的画面比例决定渲染与显示的有效矩形，比例之外留黑边
            var frame = ResolveRenderFrameRect(size);
            var frameOrigin = origin + frame.Offset;
            var frameSize = frame.Size;
            var width = Math.Max(16, (int)(frameSize.X * scale * renderScale));
            var height = Math.Max(16, (int)(frameSize.Y * scale * renderScale));
            if (_capturePath is not null && _captureWidth > 0)
            {
                width = _captureWidth;
                height = _captureHeight;
            }
            // 导航期间每帧都会重置累积，整幅图一次提交才能在一帧内完成一轮采样
            pipeline.PathFullFramePerRound = cameraNavigating || settingsInteracting;
            var nowMs = Environment.TickCount64;
            // 截图固定当前环境时间，避免水面和天气在逐帧累积时不断变化。
            // 采样签名只用相机、几何、光照与采样参数；后处理参数进入显示签名，
            // 变化时只重跑收尾通道，避免调曝光等纯显示参数时丢掉已完成的样本
            var samplingSignature = PathSamplingSignature(frameSize, scale) + $"|{width}x{height}";
            var displaySignature = PathDisplaySignature();
            if (samplingSignature != _accumulationSignature)
            {
                _accumulationSignature = samplingSignature;
                _accumulationDisplaySignature = displaySignature;
                pipeline.ResetAccumulation();
            }
            else if (displaySignature != _accumulationDisplaySignature)
            {
                _accumulationDisplaySignature = displaySignature;
                // 硬件 Ray Query 与软件求交共用 HDR 累积，显示参数变化无需重采样。
                pipeline.RequestDisplayRefresh();
            }

            // 实时帧是确定性的；参数未变时管线会直接复用上一张 GPU 图像，
            // 相机、场景或配置改变时仍会重绘。
            if (!effective.PathTracingEnabled)
            {
                // 环绕/平移相机时保持 AO、光照和后处理完整；仅编辑渲染控件时才启用轻量预览
                var realtimeSettings = settingsInteracting
                    ? previewSettings.CreateInteractionPreview()
                    : cameraNavigating ? previewSettings.CreateNavigationPreview() : previewSettings;
                var realtimeFrame = BuildFrameState(camera, frameSize, scale, width, height,
                    pathMode: false, outlines: false);
                var submitsBefore = pipeline.SubmitCount;
                var fenceBefore = pipeline.FenceWaitTotalMs;
                pipeline.GpuProfilingEnabled = pipeline.GpuTimingSupported;
            // 设备创建前生效，运行中切换需要重建渲染设备
            VulkanWindowContext.ForceComputePath = _renderSettings.ForceComputePath;
                pipeline.GpuTimingToken = _analysisLive.Serial;
                var performanceMark = PerformanceMark();
                var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                var renderWatch = System.Diagnostics.Stopwatch.StartNew();
                stage = UiText.Get("提交渲染预览");
                if (!pipeline.RenderSceneView(realtimeSettings, realtimeFrame, width, height))
                {
                    throw new InvalidOperationException(UiText.Get("显卡渲染提交失败"));
                }
                if (_capturePath is not null) _captureRendered = true;

                renderWatch.Stop();
                RecordViewportFrame(_renderViewportPerformance, pipeline, renderWatch.Elapsed.TotalMilliseconds,
                    submitsBefore, fenceBefore, allocatedBefore, width, height);
                RecordPerformanceViewport(pipeline, renderWatch.Elapsed.TotalMilliseconds, submitsBefore,
                    fenceBefore, width, height, pathTracing: false);
                MeasureSince(performanceMark, ref _analysisLive.ViewportCpuMs);

                _lastRenderGpuSubmitMs = nowMs;
                _renderViewNeedsInitialRender = false;
                StartupTimeline.Mark(StartupTimeline.MilestoneRenderFrame);
                renderHealth.MarkDrawable(_gpuState.DeviceGeneration);
                if (_renderViewportDrawn) DrawPipelineImage(drawList, pipeline, frameOrigin, frameSize);
                return true;
            }

            // 渲染窗口的采样不随焦点暂停：编辑器切到后台时继续累积样本，
            // 回到前台或 MCP 截图时看到的是持续推进的结果
            // 调整渲染参数时必须立刻看到变化：之前这里会短暂复用上一张纹理，
            // 拖动滑动条时画面要等松手才更新。交互预览本身已经很轻，直接重画
            if (settingsInteracting && pipeline.DisplayTextureId == IntPtr.Zero)
            {
                renderHealth.MarkDrawable(_gpuState.DeviceGeneration);
                if (_renderViewportDrawn) DrawPipelineImage(drawList, pipeline, frameOrigin, frameSize);
                return true;
            }
            // 相机移动保留全部光照与效果；拖动期间只降低阴影与反射的射线采样数，
            // 松手后立即回到完整采样，不改变分辨率也不关闭任何效果
            var renderSettings = settingsInteracting
                ? previewSettings.CreateInteractionPreview()
                : cameraNavigating ? previewSettings.CreateNavigationPreview() : previewSettings;
            var state = BuildFrameState(camera, frameSize, scale, width, height, pathMode: true, outlines: false);
            pathFrameStateMs = pathFrameWatch.Elapsed.TotalMilliseconds;
            // 均匀采样时上限变化不丢弃已经完成的样本：提高上限继续采样，降低上限只收敛计数
            pipeline.LimitAccumulatedSamples(renderSettings.PathMaxAccumulatedSamples);
            // 首次进入渲染页没有可呈现的纹理，必须先提交一次，而不能直接走 Present。
            var firstSubmit = _renderViewNeedsInitialRender || _lastRenderGpuSubmitMs == 0 ||
                              pipeline.DisplayTextureId == IntPtr.Zero;
            // 是否采样只由当前项目配置决定，不能读取全局 UI 开关；
            // 首帧和路径追踪状态都必须直接驱动当前渲染提交。
            var wantTrace = (firstSubmit || effective.PathTracingEnabled) &&
                            pipeline.AccumulatedSamples < renderSettings.PathMaxAccumulatedSamples;
            stage = UiText.Get("提交渲染预览");
            if (wantTrace)
            {
                pipeline.GpuProfilingEnabled = pipeline.GpuTimingSupported;
            // 设备创建前生效，运行中切换需要重建渲染设备
            VulkanWindowContext.ForceComputePath = _renderSettings.ForceComputePath;
                pipeline.GpuTimingToken = _analysisLive.Serial;
                var submitsBefore = pipeline.SubmitCount;
                var fenceBefore = pipeline.FenceWaitTotalMs;
                var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                var performanceMark = PerformanceMark();
                var renderWatch = System.Diagnostics.Stopwatch.StartNew();
                stage = UiText.Get("提交渲染预览");
                var submitted = pipeline.RenderPathView(renderSettings, state, width, height,
                    displayInterval: _capturePath is null || _captureSamples < 16 ? 1 : 16);
                renderWatch.Stop();
                pathSubmitMs = pathFrameWatch.Elapsed.TotalMilliseconds;
                if (!submitted)
                {
                    // 路径追踪提交失败：本会话渲染视图退回软件求交，并在日志里留下原因
                    if (!_pathViewForceSoftware)
                    {
                        _pathViewForceSoftware = true;
                        pipeline.HardwareRayTracingPreferred = false;
                        MVoxelLog.Warn($"渲染视图回退软件求交：路径追踪提交失败，" +
                            UiText.Format($"设备 {_renderSettings.ForceComputePath}，请把本条与前后日志一起反馈"));
                        return false;
                    }
                    throw new InvalidOperationException(UiText.Get("显卡路径追踪提交失败"));
                }

                if (renderWatch.Elapsed.TotalMilliseconds >= 250.0)
                {
                    MVoxelLog.Warn($"渲染视图单帧偏慢：{renderWatch.Elapsed.TotalMilliseconds:0.0}ms，" +
                        UiText.Format($"硬件求交 {pipeline.UsingHardwareRayTracing}，累计样本 {pipeline.AccumulatedSamples}，") +
                        UiText.Format($"尺寸 {width}x{height}"));
                }
                if (_capturePath is not null) _captureRendered = true;

                RecordPerformanceViewport(pipeline, renderWatch.Elapsed.TotalMilliseconds, submitsBefore,
                    fenceBefore, width, height, pathTracing: true);
                // 渲染窗口也需要同样的每 5 秒性能日志，用来判断是 CPU 还是 GPU 在限制采样速度
                RecordViewportFrame(_renderViewportPerformance, pipeline, renderWatch.Elapsed.TotalMilliseconds,
                    submitsBefore, fenceBefore, allocatedBefore, width, height);
                MeasureSince(performanceMark, ref _analysisLive.ViewportCpuMs);
            }
            else if (!pipeline.Present(renderSettings, state, width, height))
            {
                throw new InvalidOperationException(UiText.Get("显卡渲染呈现失败"));
            }

            _lastRenderGpuSubmitMs = nowMs;
            if (wantTrace)
            {
                _renderViewNeedsInitialRender = false;
            }

            StartupTimeline.Mark(StartupTimeline.MilestoneRenderFrame);
            renderHealth.MarkDrawable(_gpuState.DeviceGeneration);
            if (_renderViewportDrawn) DrawPipelineImage(drawList, pipeline, frameOrigin, frameSize);
            if (pathFrameWatch.Elapsed.TotalMilliseconds >= 30.0)
            {
                MVoxelLog.Info($"渲染视图帧分解：总计 {pathFrameWatch.Elapsed.TotalMilliseconds:0.0}ms，" +
                    UiText.Format($"同步 {pathSyncMs:0.0}ms，表面数据 {pathDepositMs - pathSyncMs:0.0}ms，") +
                    UiText.Format($"取景 {pathFrameStateMs - pathDepositMs:0.0}ms，") +
                    UiText.Format($"提交 {pathSubmitMs - pathFrameStateMs:0.0}ms，") +
                    UiText.Format($"绘制 {pathFrameWatch.Elapsed.TotalMilliseconds - pathSubmitMs:0.0}ms，") +
                    UiText.Format($"采样 {pipeline.AccumulatedSamples}"));
            }

            return true;
        }
        catch (Exception exception)
        {
            HandleRenderPreviewFailure(exception, stage);
            return false;
        }
    }

    /// <summary>
    /// 渲染预览异常：普通错误只释放渲染视口管线并进入退避重试，设备丢失交给恢复流程
    /// </summary>
    /// <param name="exception">导致本帧失败的异常</param>
    /// <param name="overrideStage">已经明确的失败阶段，为空时按当前管线状态推断</param>
    private void HandleRenderPreviewFailure(Exception exception, string? overrideStage = null)
    {
        if (_vulkan?.IsDeviceLost == true || IsDeviceLostException(exception))
        {
            _vulkan?.MarkDeviceLost();
            BeginGpuDeviceRecovery(exception.Message);
            DisposeRenderPipeline();
            MVoxelLog.Error("渲染预览因显卡设备丢失中断", exception);
            return;
        }
        var health = _gpuState.Render;
        var stage = overrideStage ?? health.State switch
        {
            GpuPipelineState.Compiling => UiText.Get("编译渲染管线"),
            GpuPipelineState.PreparingWorkset => UiText.Get("准备工作集"),
            _ => UiText.Get("提交渲染预览"),
        };
        var shouldLog = health.RecordFailure(stage, exception.Message, Environment.TickCount64, _gpuState.DeviceGeneration);
        DisposeRenderPipeline();
        RefreshGpuCompatibilityFields();
        if (shouldLog)
            MVoxelLog.Error($"Vulkan渲染预览失败（{stage}），已释放渲染管线并进入重试等待", exception);
        else
            MVoxelLog.Warn($"Vulkan渲染预览再次失败（{stage}）：{exception.Message}");
    }

    /// <summary>
    /// 释放渲染视口管线并清空失效的累积签名、纹理引用、提交节流时间与异步工作集引用
    /// </summary>
    private void DisposeRenderPipeline()
    {
        try { _pipeline?.Dispose(); }
        catch (Exception exception) { MVoxelLog.Warn($"释放异常渲染预览管线失败：{exception.Message}"); }
        _pipeline = null;
        _accumulationSignature = string.Empty;
        _accumulationDisplaySignature = string.Empty;
        _renderViewNeedsInitialRender = true;
        _lastRenderGpuSubmitMs = 0;
        _captureRendered = false;
        _initialRenderWorksetTask = null;
        _initialRenderWorksetWorld = null;
        _initialRenderWorksetVersion = 0;
        _gpuProbePipeline = null;
        _gpuProbeSignature = long.MinValue;
    }

    // 体素笔刷工具

    private VoxelWorld? _pickWorld;
    private int _pickVersion;
    private NumVector3 _pickOrigin;
    private NumVector3 _pickDirection;
    private float _pickDistance;
    private VoxelDda.Hit? _pickResult;

    /// <summary>
    /// 解析滚轮缩放要靠近的目标点：优先鼠标下的体素，其次选中对象的包围盒中心
    /// </summary>
    /// <param name=screenPixel>鼠标位置</param>
    /// <param name=origin>视口左上角</param>
    /// <param name=size>视口尺寸</param>
    /// <param name=camera>观察相机</param>
    /// <param name=target>目标世界坐标</param>
    /// <returns>解析成功时为 true</returns>
    private bool TryResolveZoomTarget(Vector2 screenPixel, Vector2 origin, Vector2 size, SceneCamera camera,
        out Vector3 target)
    {
        target = default;
        if (PickVoxel(screenPixel, origin, size, camera) is { } hit)
        {
            target = new Vector3(hit.Coordinate.X + 0.5F, hit.Coordinate.Y + 0.5F, hit.Coordinate.Z + 0.5F);
            return true;
        }

        if (GetSelectedSceneObject() is { } selected &&
            _objectVoxels.TryGetWorld(selected.Id, out var world) &&
            world.TryGetBounds(out var minimum, out var maximum))
        {
            target = new Vector3(
                (float)((minimum.X + maximum.X + 1) * 0.5),
                (float)((minimum.Y + maximum.Y + 1) * 0.5),
                (float)((minimum.Z + maximum.Z + 1) * 0.5));
            return true;
        }

        return false;
    }

    private VoxelDda.Hit? PickVoxel(Vector2 screenPixel, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        var ray = SceneProjection.RayFromScreen(screenPixel, origin, size, camera);
        var start = SceneProjection.RayOrigin(screenPixel, origin, size, camera);
        var origin3 = new NumVector3(start.X, start.Y, start.Z);
        var direction3 = new NumVector3(ray.X, ray.Y, ray.Z);
        // 拾取应与场景实际显示一致：隐藏图层和切面后的体素不能抢占可见模型的命中。
        var visibleWorld = GetSceneInspectionWorld(SceneViewportWorld());
        var distance = _sceneCameraDistance * 8F + 256F;
        if (ReferenceEquals(_pickWorld, visibleWorld) && _pickVersion == visibleWorld.ContentVersion &&
            _pickOrigin == origin3 && _pickDirection == direction3 && _pickDistance == distance) return _pickResult;
        _pickWorld = visibleWorld;
        _pickVersion = visibleWorld.ContentVersion;
        _pickOrigin = origin3;
        _pickDirection = direction3;
        _pickDistance = distance;
        return _pickResult = VoxelDda.RayCast(visibleWorld, origin3, direction3, distance);
    }

    private void HandleVoxelToolInput(Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (_historyConfirmation is not null || _liveBrush is not null) return;
        var io = ImGui.GetIO();
        if (_welcomeWindow?.IsOpen == true || _projectOperation.IsRunning || !EditorInputFocused)
        {
            CancelPull();
            CancelShapeDrag();
            return;
        }

        var mouse = io.MousePos;
        if (_activeTool != EditorTool.Extrude && _face is not null) CancelPull();
        if (!_pulling && _toolDragAnchor is null && (!ImGui.IsWindowHovered() || mouse.X < origin.X || mouse.X > origin.X + size.X ||
            mouse.Y < origin.Y || mouse.Y > origin.Y + size.Y))
        {
            CancelPull();
            _brushPreview = null;
            return;
        }

        var capsLockMode = IsCapsLockEnabled();
        if (capsLockMode && _activeTool == EditorTool.Pick)
        {
            // 锁定模式下选择工具不能吞掉游戏式左右键：直接按左放置、右破坏处理
            var lockedLeftAction = ViewportInputPolicy.Resolve(EditorMouseButton.Left, false, true,
                _editorSettings.McMode);
            var lockedRightAction = ViewportInputPolicy.Resolve(EditorMouseButton.Right, false, true,
                _editorSettings.McMode);
            _ = ApplyMouseVoxelAction(lockedLeftAction, ImGuiMouseButton.Left, mouse, origin, size, camera);
            _ = ApplyMouseVoxelAction(lockedRightAction, ImGuiMouseButton.Right, mouse, origin, size, camera);
            return;
        }

        if (_activeTool == EditorTool.Pick && ImGui.IsMouseClicked(ImGuiMouseButton.Left) &&
            TryPickRigJoint(origin, size, camera)) return;

        if (_activeTool == EditorTool.Pick && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
        {
            var hit = PickVoxel(mouse, origin, size, camera);
            if (hit is { } picked && _sceneDocument is not null &&
                TryGetViewportVoxel(picked.Coordinate, out var owner, out _))
            {
                var target = _sceneDocument.Objects.FirstOrDefault(item => item.Id == owner);
                if (target is not null && !IsSceneSelectionLockedAgainst(target.Id))
                {
                    _toolDragAnchor = null; _toolDragCurrent = null; _toolDragTargetId = null;
                    _revealHierarchySelection = target.Id;
                    _hierarchySearch = string.Empty;
                    FocusHierarchyObject(target);
                    return;
                }
            }
        }

        var shiftPressed = IsShiftPressed();
        // 相机和选择是观察工具，绝不能因为默认左键动作是 Place 而修改体素。
        // 之前“相机/选择/擦除”按钮虽然能切换状态，却仍会落入同一套放置逻辑。
        if (_activeTool == EditorTool.Camera)
        {
            _brushPreview = null;
            return;
        }

        // 框选模式下鼠标用来调整范围盒，左键不应该顺手画出或擦掉体素
        if (IsVoxelSelectionEditing(GetSelectedSceneObject()))
        {
            _brushPreview = null;
            return;
        }

        if (_activeTool is EditorTool.Pick or EditorTool.Eyedropper)
        {
            _brushPreview = null;
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _selectedVoxel = PickVoxel(mouse, origin, size, camera);
                if (_selectedVoxel is { } pickedVoxel)
                {
                    if (_activeTool == EditorTool.Eyedropper && _sceneDocument is not null &&
                        TryGetViewportVoxel(pickedVoxel.Coordinate,
                            out var owner, out var value))
                    {
                        SampleModelBrush(owner, value);
                        _activeTool = _toolBeforeSample;
                        return;
                    }
                    if (_activeTool == EditorTool.Pick) SelectHitObject(pickedVoxel.Coordinate);
                }
                else if (_activeTool == EditorTool.Pick && !IsVoxelEditingMode &&
                         _selectedSceneObjectId is not null && !IsSceneSelectionLockedAgainst(default) &&
                         ImGui.GetIO() is { KeyCtrl: false, KeyShift: false, KeyAlt: false, KeySuper: false })
                {
                    SetSceneSelection([]);
                }
                SetStatus(_selectedVoxel is { } picked
                    ? UiText.Format($"已选择体素 ({picked.Coordinate.X}, {picked.Coordinate.Y}, {picked.Coordinate.Z})")
                    : UiText.Get("未点中体素"));
            }

            return;
        }

        var leftAction = ViewportInputPolicy.Resolve(EditorMouseButton.Left, shiftPressed, capsLockMode,
            _editorSettings.McMode);
        var rightAction = ViewportInputPolicy.Resolve(EditorMouseButton.Right, shiftPressed, capsLockMode,
            _editorSettings.McMode);

        if (_activeTool == EditorTool.Extrude)
        {
            HandleFacePull(mouse, origin, size, camera);
            return;
        }
        if (_activeTool is EditorTool.Geometry or EditorTool.Curve)
        {
            HandleModelShapeInput(mouse, origin, size, camera);
            return;
        }

        // 大小写锁定是游戏式操作：右键（默认破坏、MC 模式放置）必须独立派发。
        // 绘制/擦除/直线/长方体/填充工具的拖拽状态机会把右键当作“取消拖拽”或直接吞掉，
        // 导致进入绘制模式后开第一人称右键破坏失效。
        if (capsLockMode && rightAction is ViewportMouseAction.Place or ViewportMouseAction.Destroy &&
            ImGui.IsMouseClicked(ImGuiMouseButton.Right))
        {
            if (_toolDragAnchor is not null)
            {
                CancelShapeDrag();
                return;
            }
            _ = ApplyMouseVoxelAction(rightAction, ImGuiMouseButton.Right, mouse, origin, size, camera);
            return;
        }

        // 普通绘制模式保持跟随鼠标的悬停落点框，行为与改动前完全一致。
        // 只有 Caps Lock 第一人称的准星固定在视口中心，才取消每帧刷新：
        // 那里描边只由放置/破坏后的结果，或左键拖拽范围框产生。
        // 环绕/平移/滚轮缩放时相机每帧变化，悬停拾取的射线无法命中缓存，会在拖动期间持续做整次 DDA；
        // 这段时间先收起落点框，松手后下一帧再恢复，避免导航本身拖低帧率。
        var navigatingCamera = ImGui.IsMouseDragging(ImGuiMouseButton.Right) ||
                               ImGui.IsMouseDragging(ImGuiMouseButton.Middle) || io.MouseWheel != 0F;
        if (!capsLockMode && !navigatingCamera)
        {
            var hoverHit = PickVoxel(mouse, origin, size, camera);
            var hoverErase = _leftStrokeErase ?? ResolveBrushErase(_activeTool, leftAction, ImGuiMouseButton.Left, shiftPressed);
            _brushPreview = hoverHit;
            if (hoverHit is null && !hoverErase &&
                TryResolveBrushCell(null, mouse, origin, size, camera, out var hoverNormal, out var hoverCell))
            {
                // 虚空预览与长按落笔共用同一套平面解析，框显示在哪就画在哪
                _brushPreview = new VoxelDda.Hit(hoverCell - hoverNormal, hoverNormal, 0F,
                    new NumVector3(hoverCell.X + 0.5F, hoverCell.Y + 0.5F, hoverCell.Z + 0.5F));
            }

            _brushPreviewErase = hoverErase;
        }
        else if (!capsLockMode)
        {
            _brushPreview = null;
        }

        if (_activeTool is EditorTool.Line or EditorTool.Box or EditorTool.BoxErase &&
            HandleDragShapeToolInput(mouse, origin, size, camera, leftAction))
        {
            return;
        }

        if (_activeTool == EditorTool.Fill &&
            HandleFillToolInput(mouse, origin, size, camera, leftAction))
        {
            _brushPreview = null;
            return;
        }

        _ = ApplyMouseVoxelAction(leftAction, ImGuiMouseButton.Left, mouse, origin, size, camera);
        _ = ApplyMouseVoxelAction(rightAction, ImGuiMouseButton.Right, mouse, origin, size, camera);
    }

    /// <summary>
    /// 收集笔划编辑区域内的当前体素，供冻结期间的区域求交使用。
    /// 坐标换算成相对工作集原点，与工作集体素同一口径
    /// </summary>
    /// <param name="pipeline">场景渲染管线</param>
    /// <param name="minimum">区域最小角（世界格）</param>
    /// <param name="maximum">区域最大角（世界格）</param>
    /// <returns>区域内体素</returns>
    private List<VoxelGpuCell> BuildEditRegionCells(VulkanVoxelRenderPipeline pipeline,
        VoxelCoord64 minimum, VoxelCoord64 maximum)
    {
        var cells = new List<VoxelGpuCell>();
        foreach (var (coordinate, value) in _world.EnumerateOccupied())
        {
            if (coordinate.X < minimum.X || coordinate.Y < minimum.Y || coordinate.Z < minimum.Z ||
                coordinate.X > maximum.X || coordinate.Y > maximum.Y || coordinate.Z > maximum.Z) continue;
            // 区域体素直接使用世界格坐标，着色器按同一口径求交，不再依赖工作集原点换算
            cells.Add(new VoxelGpuCell(
                checked((int)coordinate.X), checked((int)coordinate.Y), checked((int)coordinate.Z), value));
        }

        return cells;
    }

    /// <summary>
    /// 解析一次体素操作实际是绘制还是擦除：橡皮擦与画笔在按住 Shift 左键时互换。
    /// 悬停预览和真实落笔共用这一处判断，预览框颜色不会和结果对不上
    /// </summary>
    /// <param name="tool">当前工具</param>
    /// <param name="action">当前鼠标动作</param>
    /// <param name="button">按下的鼠标键</param>
    /// <param name="shift">是否按住 Shift</param>
    /// <returns>true 表示擦除</returns>
    private static bool ResolveBrushErase(EditorTool tool, ViewportMouseAction action, ImGuiMouseButton button,
        bool shift)
    {
        if (button == ImGuiMouseButton.Left && tool is EditorTool.Erase or EditorTool.BoxErase) return !shift;
        return action == ViewportMouseAction.Destroy;
    }

    private bool ApplyMouseVoxelAction(ViewportMouseAction action, ImGuiMouseButton button,
        Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        // 左键按下开始一笔、抬起结束一笔：笔划内的落点去重、直线补齐与分批提交
        // 都依赖这组状态，结束时把剩余格子一次性写完
        if (button == ImGuiMouseButton.Left && ImGui.IsMouseClicked(button))
        {
            ClearPendingStroke();
            _strokePlaneActive = false;
        }

        if (action is ViewportMouseAction.None or ViewportMouseAction.Orbit ||
            !(ImGui.IsMouseClicked(button) || button == ImGuiMouseButton.Left &&
                ImGui.IsMouseDragging(button) && ImGui.GetIO().MouseDelta != Vector2.Zero))
        {
            return false;
        }

        var erase = ResolveBrushErase(_activeTool, action, button, IsShiftPressed());
        if (button == ImGuiMouseButton.Left)
        {
            if (ImGui.IsMouseClicked(button)) _leftStrokeErase = erase;
            if (_leftStrokeErase is not { } lockedErase) return false;
            erase = lockedErase;
        }
        //换色本身不改平面铺格；画笔与「橡皮擦+Shift」都走平面绘制
        var painting = _activeTool != EditorTool.Recolor && !erase;
        // 普通画笔只能从视口内的按下事件起笔，取消后按住移动也不会重新起笔。
        if (painting && button == ImGuiMouseButton.Left && !ImGui.IsMouseClicked(button)) return false;

        var hit = PickVoxel(mouse, origin, size, camera);
        var targetId = _voxelEditTargetId;
        if (targetId is null) return false;
        //换色：把点中的方块刷成当前笔刷色；按住 Shift 时改为擦除同一批格子
        if (_activeTool == EditorTool.Recolor)
        {
            if (hit is not { } recolorHit)
            {
                SetStatus(erase ? UiText.Get("未命中可擦除的体素") : UiText.Get("换色需要点中已有方块"));
                _brushPreview = null;
                return true;
            }

            _brushPreview = recolorHit;
            _brushPreviewErase = erase;
            var recolorRadius = Math.Clamp(_brushRadius, 1, 8);
            if (targetId is { } model && _objectVoxels.TryGetWorld(model, out var world) &&
                world.TryGet(recolorHit.Coordinate, out _))
            {
                var occupied = VoxelBrush.CellsAround(recolorHit.Coordinate, _brushShape, recolorRadius)
                    .Where(cell => world.TryGet(cell, out _)).ToArray();
                if (!erase && _onlyPaintColor && _sceneDocument?.Objects.FirstOrDefault(o => o.Id == model) is { } target)
                {
                    var brush = CurrentBrushValue(false);
                    var changes = new List<(VoxelCoord64, VoxelValue)>(occupied.Length);
                    foreach (var coordinate in occupied)
                    {
                        if (!world.TryGet(coordinate, out var old)) continue;
                        var flags = (byte)((old.Flags & ~VoxelFlags.Translucent) | (brush.Flags & VoxelFlags.Translucent));
                        changes.Add((coordinate, old with { Color = brush.Color, Flags = flags }));
                    }
                    if (ApplyModelChanges(target, UiText.Get("换色"), changes) > 0)
                        RememberBrush(target, brush with { MaterialSlot = 0, Flags = (byte)(brush.Flags & ~VoxelFlags.Emissive) });
                }
                else CommitStroke(occupied, erase, targetId);
            }
            return true;
        }

        //绘制：按下时锁定一个平面，之后的拖动都投影到该平面，不会跟着射线在不同深度之间跳层
        if (painting && button == ImGuiMouseButton.Left && ImGui.IsMouseClicked(button))
        {
            if (TryBeginStrokePlane(hit, mouse, origin, size, camera, out var planeCell))
            {
                if (targetId is not { } id || _voxelEditTargetId != id) return true;
                _liveBrush = new LiveBrush(id, CurrentBrushValue(false), _brushShape, _brushRadius,
                    GetSceneInspectionWorld(SceneViewportWorld()));
                AddLiveBrushPoint(_liveBrush, planeCell, camera, origin, size);
                return true;
            }

            SetStatus(UiText.Get("射线未命中模型或网格平面，请调整视角后绘制"));
            _brushPreview = null;
            return true;
        }

        if (hit is null)
        {
            if (erase) SetStatus(UiText.Get("未命中可擦除的体素"));

            _brushPreview = null;
            return true;
        }

        _brushPreview = hit;
        _brushPreviewErase = erase;
        ApplyStroke(hit.Value, erase, targetId);
        return true;
    }

    // 只有选择工具能依据命中改变选择，笔刷始终使用显式进入的目标。
    private void SelectHitObject(VoxelCoord64 hit)
    {
        if (!TryGetViewportVoxel(hit, out var owner, out _) || IsSceneSelectionLockedAgainst(owner)) return;
        SetSingleSceneSelection(owner);
        _revealHierarchySelection = owner;
        _hierarchySearch = string.Empty;
    }

    /// <summary>
    /// 建立本笔划的绘制平面。命中实体时贴住命中面外侧那一层；落空时优先用 y=0 地面，
    /// 视线接近水平再退到相机正前方的平面，保证任何视角下都能起笔
    /// </summary>
    /// <param name="hit">本帧的 DDA 命中，可为空</param>
    /// <param name="mouse">鼠标屏幕坐标</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <param name="cell">平面内的起始绘制格</param>
    /// <returns>平面可用时为 true</returns>
    private bool TryBeginStrokePlane(VoxelDda.Hit? hit, Vector2 mouse, Vector2 origin, Vector2 size,
        SceneCamera camera, out VoxelCoord64 cell)
    {
        cell = default;
        _strokePlaneActive = false;
        if (!TryResolveStrokePlane(hit, mouse, origin, size, camera, out var normal, out var planeCell)) return false;
        _strokePlaneNormal = normal;
        _strokePlaneCell = planeCell;
        _strokePlaneActive = true;
        return TryPickCellOnStrokePlane(mouse, origin, size, camera, out cell);
    }

    /// <summary>
    /// 计算笔划平面的法线（单轴单位向量）与绘制层格坐标
    /// </summary>
    /// <param name="hit">本帧的 DDA 命中，可为空</param>
    /// <param name="mouse">鼠标屏幕坐标</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <param name="normal">平面法线</param>
    /// <param name="planeCell">绘制层沿法线轴的格坐标</param>
    /// <returns>解析成功时为 true</returns>
    private bool TryResolveStrokePlane(VoxelDda.Hit? hit, Vector2 mouse, Vector2 origin, Vector2 size,
        SceneCamera camera, out VoxelCoord64 normal, out long planeCell)
    {
        normal = default;
        planeCell = 0;
        if (hit is { } solid)
        {
            var axis = AxisIndexOf(solid.Normal);
            if (axis < 0) return false;
            normal = solid.Normal;
            planeCell = AxisValue(solid.Coordinate, axis) + AxisValue(solid.Normal, axis);
            return true;
        }

        var ray = SceneProjection.RayFromScreen(mouse, origin, size, camera);
        var start = SceneProjection.RayOrigin(mouse, origin, size, camera);
        var maximumDistance = _sceneCameraDistance * 8F + 256F;
        //虚空优先落在 y=0 地面：俯视时和 MagicaVoxel 一样在空画布上直接铺一层
        if (MathF.Abs(ray.Y) > 0.02F)
        {
            var t = -start.Y / ray.Y;
            if (t > 0F && t <= maximumDistance)
            {
                normal = new VoxelCoord64(0, 1, 0);
                planeCell = 0;
                return true;
            }
        }

        //视线几乎平行地面时改用相机正前方的平面，任何朝向都能连续画线
        var forward = camera.Forward;
        var forwardAxis = MathF.Abs(forward.X) >= MathF.Abs(forward.Y) &&
                          MathF.Abs(forward.X) >= MathF.Abs(forward.Z)
            ? 0
            : MathF.Abs(forward.Y) >= MathF.Abs(forward.Z) ? 1 : 2;
        var sign = (forwardAxis == 0 ? forward.X : forwardAxis == 1 ? forward.Y : forward.Z) >= 0F ? 1 : -1;
        normal = forwardAxis switch
        {
            0 => new VoxelCoord64(sign, 0, 0),
            1 => new VoxelCoord64(0, sign, 0),
            _ => new VoxelCoord64(0, 0, sign),
        };
        var originValue = forwardAxis == 0 ? start.X : forwardAxis == 1 ? start.Y : start.Z;
        planeCell = (long)MathF.Floor(originValue) + sign * 32L;
        return true;
    }

    /// <summary>
    /// 把屏幕射线投到锁定的绘制平面，得到平面内的绘制格
    /// </summary>
    /// <param name="mouse">鼠标屏幕坐标</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <param name="cell">平面内的绘制格</param>
    /// <returns>射线与平面在有效距离内相交时为 true</returns>
    private bool TryPickCellOnStrokePlane(Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera,
        out VoxelCoord64 cell)
    {
        cell = default;
        return _strokePlaneActive &&
               TryPickCellOnPlane(_strokePlaneNormal, _strokePlaneCell, mouse, origin, size, camera, out cell);
    }

    /// <summary>
    /// 把屏幕射线投到指定平面，得到平面内的绘制格
    /// </summary>
    /// <param name="normal">平面法线，单轴单位向量</param>
    /// <param name="planeCell">绘制层沿法线轴的格坐标</param>
    /// <param name="mouse">鼠标屏幕坐标</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <param name="cell">平面内的绘制格</param>
    /// <returns>射线与平面在有效距离内相交时为 true</returns>
    private bool TryPickCellOnPlane(VoxelCoord64 normal, long planeCell, Vector2 mouse, Vector2 origin,
        Vector2 size, SceneCamera camera, out VoxelCoord64 cell, float normalOffset = 0F)
    {
        cell = default;
        var axis = AxisIndexOf(normal);
        if (axis < 0) return false;
        var ray = SceneProjection.RayFromScreen(mouse, origin, size, camera);
        var direction = axis == 0 ? ray.X : axis == 1 ? ray.Y : ray.Z;
        if (MathF.Abs(direction) < 1e-5F) return false;
        var start = SceneProjection.RayOrigin(mouse, origin, size, camera);
        var originValue = axis == 0 ? start.X : axis == 1 ? start.Y : start.Z;
        var t = (planeCell + 0.5F + normalOffset * AxisValue(normal, axis) - originValue) / direction;
        if (t <= 0F || t > _sceneCameraDistance * 8F + 256F) return false;
        var point = start + ray * t;
        cell = axis switch
        {
            0 => new VoxelCoord64(planeCell, (long)MathF.Floor(point.Y), (long)MathF.Floor(point.Z)),
            1 => new VoxelCoord64((long)MathF.Floor(point.X), planeCell, (long)MathF.Floor(point.Z)),
            _ => new VoxelCoord64((long)MathF.Floor(point.X), (long)MathF.Floor(point.Y), planeCell),
        };
        return true;
    }

    /// <summary>
    /// 解析鼠标对应的绘制格与平面：命中实体时贴命中面外侧，落空时退到虚空平面。
    /// 悬停预览、直线工具与长按笔划共用同一套解析，避免预览与落笔方向不一致
    /// </summary>
    /// <param name="hit">本帧的 DDA 命中，可为空</param>
    /// <param name="mouse">鼠标屏幕坐标</param>
    /// <param name="origin">视口左上角</param>
    /// <param name="size">视口尺寸</param>
    /// <param name="camera">观察相机</param>
    /// <param name="normal">平面法线</param>
    /// <param name="cell">平面内的绘制格</param>
    /// <returns>解析成功时为 true</returns>
    private bool TryResolveBrushCell(VoxelDda.Hit? hit, Vector2 mouse, Vector2 origin, Vector2 size,
        SceneCamera camera, out VoxelCoord64 normal, out VoxelCoord64 cell)
    {
        normal = default;
        cell = default;
        if (hit is { } solid)
        {
            if (AxisIndexOf(solid.Normal) < 0) return false;
            normal = solid.Normal;
            cell = solid.Coordinate + solid.Normal;
            return true;
        }

        if (!TryResolveStrokePlane(null, mouse, origin, size, camera, out var planeNormal, out var planeCell))
            return false;
        if (!TryPickCellOnPlane(planeNormal, planeCell, mouse, origin, size, camera, out cell)) return false;
        normal = planeNormal;
        return true;
    }

    // 笔迹与模型分开，避免拖动中反复重建合成世界、加速结构和撤销快照。
    private sealed class LiveBrush(StableId target, VoxelValue value, VoxelBrushShape shape, int radius, VoxelWorld scene)
    {
        public bool Remote { get; init; }
        public readonly StableId Target = target;
        public readonly VoxelValue Value = value;
        public readonly VoxelBrushShape Shape = shape;
        public readonly int Radius = Math.Clamp(radius, 1, 8);
        public readonly VoxelWorld Scene = scene;
        public readonly HashSet<VoxelCoord64> Cells = [];
        public readonly Dictionary<(VoxelCoord64, FaceDirection), CpuPreviewSurfaceFace> Faces = [];
        public VoxelCoord64? Last;
    }

    private LiveBrush? _liveBrush;

    private static readonly (VoxelCoord64 Delta, FaceDirection Side, FaceDirection Opposite)[] BrushSides =
    [
        (new(-1, 0, 0), FaceDirection.Left, FaceDirection.Right),
        (new(1, 0, 0), FaceDirection.Right, FaceDirection.Left),
        (new(0, -1, 0), FaceDirection.Bottom, FaceDirection.Top),
        (new(0, 1, 0), FaceDirection.Top, FaceDirection.Bottom),
        (new(0, 0, -1), FaceDirection.Back, FaceDirection.Front),
        (new(0, 0, 1), FaceDirection.Front, FaceDirection.Back),
    ];

    private void ContinueLiveBrush(Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (_liveBrush is { } stroke && TryPickCellOnStrokePlane(mouse, origin, size, camera, out var cell))
            AddLiveBrushPoint(stroke, cell, camera, origin, size);
    }

    private void AddLiveBrushPoint(LiveBrush stroke, VoxelCoord64 cell, SceneCamera camera, Vector2 origin, Vector2 size)
    {
        if (stroke.Last == cell) return;
        if (stroke.Last is { } start && !WithinDragBudget(start, cell, line: true))
        {
            EndLiveBrush(stroke, cancel: true);
            SetStatus(DragBudgetMessage());
            return;
        }
        _brushPreview = new VoxelDda.Hit(cell - _strokePlaneNormal, _strokePlaneNormal, 0F,
            new NumVector3(cell.X + 0.5F, cell.Y + 0.5F, cell.Z + 0.5F));
        _brushPreviewErase = false;
        if (stroke.Last is { } previous)
            foreach (var step in VoxelEditingTools.LineCells(previous, cell))
            {
                if (step != previous && step != cell) Stamp(step);
                if (_liveBrush != stroke) return;
            }
        Stamp(cell);
        stroke.Last = cell;

        void Stamp(VoxelCoord64 center)
        {
            foreach (var point in VoxelBrush.CellsAround(center, stroke.Shape, stroke.Radius))
            {
                if (_sceneSliceEnabled && !CurrentCut.Contains(point)) continue;
                if (!stroke.Cells.Add(point)) continue;
                if (stroke.Cells.Count > ProceduralVoxelBudget)
                {
                    EndLiveBrush(stroke, cancel: true);
                    SetStatus(DragBudgetMessage());
                    return;
                }
                // 只维护新增格子的外露面，两个相邻落点的公共面互相抵消。
                foreach (var (delta, side, opposite) in BrushSides)
                {
                    var neighbor = point + delta;
                    if (stroke.Cells.Contains(neighbor))
                    {
                        stroke.Faces.Remove((neighbor, opposite));
                        continue;
                    }
                    if (stroke.Scene.TryGet(neighbor, out _)) continue;
                    var face = CreatePreviewFace(point, stroke.Value, side);
                    var middle = (face.Corners[0] + face.Corners[2]) * 0.5F;
                    if (Vector3.Dot(face.Normal, camera.Orthographic ? -camera.Forward : camera.Position - middle) <= 0F)
                        continue;
                    if (TryGetSceneSliceBounds(stroke.Scene, out var min, out var max) &&
                        SceneProjection.Project(middle, origin, size, camera, out var screen, out _))
                    {
                        var start = SceneProjection.RayOrigin(screen, origin, size, camera);
                        var ray = SceneProjection.RayFromScreen(screen, origin, size, camera);
                        if (VoxelDda.HasHitInBounds(stroke.Scene, new(start.X, start.Y, start.Z),
                            new(ray.X, ray.Y, ray.Z), Vector3.Distance(start, middle) - 0.01F, min, max,
                            ignoreOriginCell: true)) continue;
                    }
                    stroke.Faces.Add((point, side), face);
                }
            }
        }
    }

    private void FinishLiveBrushIfNeeded(bool blocked)
    {
        if (_liveBrush is not { } stroke) return;
        var cancel = blocked || _voxelEditTargetId != stroke.Target || _project is null ||
                     ImGui.IsMouseClicked(ImGuiMouseButton.Right) || ImGui.IsKeyPressed(ImGuiKey.Escape);
        if (stroke.Remote)
        {
            if (cancel || ImGui.IsMouseClicked(ImGuiMouseButton.Left)) EndLiveBrush(stroke, cancel: true);
            return;
        }
        if (!cancel && ImGui.IsMouseDown(ImGuiMouseButton.Left) && EditorInputFocused) return;
        // 鼠标快速移动并松开时，最后一个坐标可能只出现在释放帧。
        var mouse = ImGui.GetIO().MousePos;
        if (!cancel && EditorInputFocused && ImGui.IsMouseReleased(ImGuiMouseButton.Left) &&
            ImGui.IsMouseHoveringRect(_lastVoxelViewportOrigin, _lastVoxelViewportOrigin + _lastVoxelViewportSize, false))
            ContinueLiveBrush(mouse, _lastVoxelViewportOrigin, _lastVoxelViewportSize, GetSceneCamera());
        EndLiveBrush(stroke, cancel);
    }

    private void EndLiveBrush(LiveBrush stroke, bool cancel)
    {
        if (stroke != _liveBrush) return;
        _liveBrush = null;
        _strokePlaneActive = false;
        _brushPreview = null;
        if (!cancel)
            CommitCells(UiText.Get("绘制体素"), stroke.Cells.ToArray(), stroke.Value, stroke.Target);
    }

    /// <summary>单轴法线对应的轴序号，不是单轴时返回 -1</summary>
    private static int AxisIndexOf(VoxelCoord64 axisNormal) =>
        axisNormal.X != 0 ? 0 : axisNormal.Y != 0 ? 1 : axisNormal.Z != 0 ? 2 : -1;

    /// <summary>取坐标在指定轴上的分量</summary>
    private static long AxisValue(VoxelCoord64 value, int axis) => axis == 0 ? value.X : axis == 1 ? value.Y : value.Z;

    private void ApplyStroke(VoxelDda.Hit hit, bool erase, StableId? targetId)
    {
        // 与 MagicaVoxel 的落笔规则一致：同一次按住拖动里，同一个落点只处理一次。
        // 命中格已经在本笔划里处理过就直接跳过——否则按住不动时，射线会不断命中
        // 刚放出的方块，一格格朝相机方向堆出来
        if (!erase && _strokeAppliedCells.Contains(hit.Coordinate)) return;
        var radius = _brushRadius;
        // 两帧之间鼠标可能已经跨过好几格：用三维直线补齐，否则快速拖动只剩零散的点
        if (_strokeLastCell is { } previous && previous != hit.Coordinate)
        {
            foreach (var cell in VoxelEditingTools.LineCells(previous, hit.Coordinate))
            {
                if (cell == previous || cell == hit.Coordinate) continue;
                AddStrokeCells(new VoxelDda.Hit(cell, hit.Normal, 0F, hit.Point), erase, radius);
            }
        }

        _strokeLastCell = hit.Coordinate;
        AddStrokeCells(hit, erase, radius);
        _strokeErase |= erase;
        _strokeTargetId = targetId;
        FlushVoxelStrokeIfDue();
    }

    /// <summary>
    /// 把落点对应的笔刷格子并入本笔划待提交列表，已记入的格子自动跳过
    /// </summary>
    private void AddStrokeCells(VoxelDda.Hit hit, bool erase, int radius)
    {
        var cells = erase
            ? VoxelBrush.CellsAround(hit.Coordinate, _brushShape, radius)
            : VoxelBrush.CellsForStroke(hit, erase: false, _brushShape, radius);
        foreach (var cell in cells)
        {
            if (!_strokeAppliedCells.Add(cell)) continue;
            _strokePendingCells.Add(cell);
            ExtendStrokeEditRegion(cell);
        }
    }

    /// <summary>
    /// 把格子并入本次笔划的编辑区域；视口只在这个范围内做区域软件求交
    /// </summary>
    private void ExtendStrokeEditRegion(VoxelCoord64 cell)
    {
        if (!_strokeEditRegionActive)
        {
            _strokeEditRegionActive = true;
            _strokeEditRegionMinimum = cell;
            _strokeEditRegionMaximum = cell;
            return;
        }

        _strokeEditRegionMinimum = new VoxelCoord64(
            Math.Min(_strokeEditRegionMinimum.X, cell.X),
            Math.Min(_strokeEditRegionMinimum.Y, cell.Y),
            Math.Min(_strokeEditRegionMinimum.Z, cell.Z));
        _strokeEditRegionMaximum = new VoxelCoord64(
            Math.Max(_strokeEditRegionMaximum.X, cell.X),
            Math.Max(_strokeEditRegionMaximum.Y, cell.Y),
            Math.Max(_strokeEditRegionMaximum.Z, cell.Z));
    }

    /// <summary>
    /// 清空笔划编辑区域；管线会在下一帧收到区域结束并按需重建加速结构
    /// </summary>
    private void ResetStrokeEditRegion() => _strokeEditRegionActive = false;

    /// <summary>
    /// 按固定间隔把本笔划已积累的格子写一次。每次提交都会重建对象体素世界与场景合成
    /// 世界，逐帧提交会把编辑时的帧率拖到二十帧左右
    /// </summary>
    private void FlushVoxelStrokeIfDue()
    {
        if (_strokePendingCells.Count == 0) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var intervalTicks = (long)(System.Diagnostics.Stopwatch.Frequency * StrokeFlushIntervalMs / 1000.0);
        if (_strokeLastFlushTicks != 0 && now - _strokeLastFlushTicks < intervalTicks) return;
        FlushVoxelStroke();
    }

    private void FlushVoxelStroke()
    {
        _strokeLastFlushTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_strokePendingCells.Count == 0 || _strokeTargetId is null) return;
        var cells = _strokePendingCells.ToArray();
        _strokePendingCells.Clear();
        CommitStroke(cells, _strokeErase, _strokeTargetId);
    }

    private void CommitStroke(IReadOnlyList<VoxelCoord64> cells, bool erase, StableId? targetId)
    {
        if (cells.Count == 0) return;
        CommitCells(erase ? UiText.Get("擦除体素") : UiText.Get("绘制体素"), cells, CurrentBrushValue(erase), targetId);
    }

    /// <summary>
    /// 按当前调色盘与发光开关计算笔刷值
    /// </summary>
    private VoxelValue CurrentBrushValue(bool erase)
    {
        if (erase) return default;
        EnsureModelBrushMaterialTarget();
        var paletteColor = _sampledBrushColor ?? _palette[Math.Clamp(_paletteIndex, 0, VoxelPalette.EntryCount - 1)];
        var flags = (byte)((_brushEmissive ? VoxelFlags.Emissive : VoxelFlags.None) |
                           (paletteColor.A < 255 ? VoxelFlags.Translucent : VoxelFlags.None));
        return new VoxelValue(paletteColor, _brushMaterialSlot, flags);
    }

    /// <summary>
    /// 提交一组格子为一次可撤销事务。不在此处立即重建 GPU 工作集：
    /// 场景视图与渲染视图每帧各自按预算同步，同帧多笔与撤销连发自动合并，
    /// 避免拖动一次触发多次全量重建
    /// </summary>
    private void CommitCells(string name, IReadOnlyList<VoxelCoord64> cells, VoxelValue value,
        StableId? targetId = null)
    {
        if (_sceneSliceEnabled)
        {
            var range = CurrentCut;
            cells = cells.Where(point => range.Contains(point)).ToArray();
        }
        if (cells.Count == 0) return;
        if (_project is null)
        {
            SetStatus(UiText.Get("请先新建或打开项目"));
            return;
        }
        if (_voxelEditTargetId is null) { SetStatus(UiText.Get("请先在模型组件中进入绘制模式")); return; }
        if (targetId is not null && targetId != _voxelEditTargetId) return;
        var objects = _sceneDocument?.Objects ?? [];
        targetId ??= _voxelEditTargetId;
        var target = objects.FirstOrDefault(item => item.Id == targetId);
        if (target is null || target.Locked || !target.Visible || !(_sceneDocument?.IsLayerVisible(target.LayerIndex) ?? false) ||
            !IsSceneObjectAncestorsVisible(target, objects.ToDictionary(item => item.Id)) ||
            !target.Components.Any(component => SceneComponentTypes.IsVoxelModel(component) && component.Enabled))
        {
            SetStatus(UiText.Get("请解锁并显示编辑目标和图层，启用模型组件后再编辑"));
            return;
        }
        // 缩放状态下继续雕刻时，先把当前尺寸定为新的 1x 基准，
        // 否则下次改缩放会从旧基准重采样，把这次新增的方块丢掉
        BakeScaleForEditing(target);
        var command = new VoxelStrokeCommand(name, _objectVoxels.GetOrCreate(target.Id), cells, value,
            ObjectEditCallback(target.Id, changedCells: cells)) { IncrementalTarget = target.Id };
        if (command.ChangedCellCount == 0)
        {
            SetStatus(UiText.Get("此操作没有改变方块，撤销历史保持不变"));
            return;
        }
        _voxelHistory.Execute(command);
        RememberBrush(target, value);
        SetStatus(UiText.Format($"{name} · {target.Name} · {command.ChangedCellCount:N0} 格（可撤销）"));

        _pipeline?.ResetAccumulation();
        MarkSceneDocumentDirty();
    }

    private void CreateVoxelModel()
    {
        if (_project is null) return;
        _sceneDocument ??= new SceneDocument { Name = "主场景" };
        var sceneDocument = _sceneDocument;
        var firstModel = GetVoxelWorldObject() is null;
        var name = UiText.Get("体素模型");
        for (var suffix = 2; sceneDocument.Objects.Any(item => item.Name == name); suffix++)
            name = UiText.Format($"体素模型 {suffix}");
        var model = new SceneGraph(sceneDocument).Add(name,
            transform: TransformComponent.FromGrid(GridTransform.Identity));
        var relative = firstModel ? "Assets/Worlds/主世界.mvmodel" : $"Assets/Worlds/模型_{model.Id}.mvmodel";
        model.Components.Add(SceneComponentTypes.CreateVoxelModel(string.Empty, 0, UiText.Get("手动创建"), name));
        _objectVoxels.GetOrCreate(model.Id);
        if (!firstModel) _layerOwnership[model.Id] = new HashSet<VoxelCoord64>();
        _selectedSceneObjectId = model.Id;
        InvalidateComposedWorldCache();
        _activeTool = EditorTool.Pick;
        _voxelEditTargetId = null;
        _showModelingTools = true;
        MarkSceneDocumentDirty();
        SetStatus(UiText.Format($"已创建 {name}，可在网格上绘制；Ctrl+S 保存项目"));
    }

    private int _boxDepth = 1;
    private bool IsBoxTool => _activeTool is EditorTool.Box or EditorTool.BoxErase;

    private void CancelShapeDrag()
    {
        if (_toolDragAnchor is not null) _strokePlaneActive = false;
        _toolDragAnchor = _toolDragCurrent = null;
        _toolDragTargetId = null;
        _brushPreview = null;
    }

    private static VoxelCoord64 BoxEnd(VoxelCoord64 cell, VoxelCoord64 normal, int depth, bool erase)
    {
        int layers = (depth - 1) * (erase ? -1 : 1);
        return cell + new VoxelCoord64(normal.X * layers, normal.Y * layers, normal.Z * layers);
    }

    private static bool WithinDragBudget(VoxelCoord64 a, VoxelCoord64 b, bool line)
    {
        var x = Math.Abs((double)a.X - b.X) + 1;
        var y = Math.Abs((double)a.Y - b.Y) + 1;
        var z = Math.Abs((double)a.Z - b.Z) + 1;
        return (line ? Math.Max(x, Math.Max(y, z)) : x * y * z) <= ProceduralVoxelBudget;
    }

    private static string DragBudgetMessage() => UiText.Format($"范围超过 {ProceduralVoxelBudget:N0} 格，请缩小范围");

    private bool HandleDragShapeToolInput(Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera,
        ViewportMouseAction leftAction)
    {
        const ImGuiMouseButton button = ImGuiMouseButton.Left;
        if (_toolDragAnchor is not null && (ImGui.IsMouseClicked(ImGuiMouseButton.Right) ||
            ImGui.IsKeyPressed(ImGuiKey.Escape, false) || _toolDragTargetId != _voxelEditTargetId))
        {
            CancelShapeDrag();
            SetStatus(UiText.Get("已取消绘制"));
            return true;
        }

        if (ImGui.IsMouseClicked(button))
        {
            var erase = ResolveBrushErase(_activeTool, leftAction, button, IsShiftPressed());
            if (PickShapeSurface(mouse, origin, size, camera, erase) is not { } hit) return true;
            var axis = AxisIndexOf(hit.Normal);
            if (axis < 0 || _voxelEditTargetId is null) return true;
            _toolDragTargetId = _voxelEditTargetId;
            _toolDragErase = erase;
            _strokePlaneNormal = hit.Normal;
            _toolDragAnchor = erase ? hit.Coordinate : hit.Coordinate + hit.Normal;
            _strokePlaneCell = AxisValue(_toolDragAnchor.Value, axis);
            _strokePlaneActive = true;
            _toolDragCurrent = _toolDragAnchor;
            _brushPreview = null;
        }
        if (_toolDragAnchor is not { } anchor) return true;

        // 用起始面而非格子中心做射线求交，斜视时首尾不会偏移半层。
        if (TryPickCellOnPlane(_strokePlaneNormal, _strokePlaneCell, mouse, origin, size, camera,
                out var end, _toolDragErase ? .5F : -.5F))
            _toolDragCurrent = end;
        var to = _toolDragCurrent ?? anchor;
        if (ImGui.IsMouseDown(button)) return true;
        if (ImGui.IsMouseReleased(button))
        {
            if (IsBoxTool) to = BoxEnd(to, _strokePlaneNormal, _boxDepth, _toolDragErase);
            if (!WithinDragBudget(anchor, to, !IsBoxTool)) SetStatus(DragBudgetMessage());
            else
            {
                var cells = IsBoxTool ? VoxelEditingTools.BoxCells(anchor, to, _hollowBox)
                    : VoxelEditingTools.LineCells(anchor, to);
                var title = IsBoxTool ? (_toolDragErase ? "框选擦除" : "框选填充")
                    : (_toolDragErase ? "擦除直线" : "绘制直线");
                CommitCells(UiText.Get(title), cells, CurrentBrushValue(_toolDragErase), _toolDragTargetId);
            }
        }
        CancelShapeDrag();
        return true;
    }

    private VoxelDda.Hit? PickShapeSurface(Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera, bool erase)
    {
        var hit = PickVoxel(mouse, origin, size, camera);
        if (hit is not null || erase) return hit;
        if (!TryResolveBrushCell(null, mouse, origin, size, camera, out var normal, out var cell)) return null;
        //伪命中：Coordinate 放在绘制格前一格，调用方加 Normal 得到同一个绘制格
        return new VoxelDda.Hit(cell - normal, normal, 0F,
            new NumVector3(cell.X + 0.5F, cell.Y + 0.5F, cell.Z + 0.5F));
    }

    /// <summary>
    /// 洪水填充：点击起点格扩散同值连通域，命中预算上限时进入二次确认弹窗
    /// </summary>
    private bool HandleFillToolInput(Vector2 mouse, Vector2 origin, Vector2 size, SceneCamera camera,
        ViewportMouseAction leftAction)
    {
        var place = leftAction == ViewportMouseAction.Place;
        var destroy = leftAction == ViewportMouseAction.Destroy;
        if (!place && !destroy)
        {
            return false;
        }

        if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            return true;
        }

        var hit = PickVoxel(mouse, origin, size, camera);
        if (hit is null)
        {
            SetStatus(UiText.Get("填充需要点中已有体素"));
            return true;
        }

        // 合成世界中的槽号是渲染索引，填充只能比较目标模型自己的颜色、材质槽和标记。
        if (_voxelEditTargetId is not { } targetId || _sceneDocument is null ||
            !TryGetViewportVoxel(hit.Value.Coordinate, out var owner, out _) ||
            owner != targetId || !_objectVoxels.TryGetWorld(targetId, out var targetWorld))
        {
            SetStatus(UiText.Get("请点中当前模型的体素"));
            return true;
        }
        var fillWorld = _sceneSliceEnabled
            ? CurrentCut.Clip(targetWorld)
            : targetWorld;
        var cells = VoxelEditingTools.FloodFillCells(fillWorld, hit.Value.Coordinate, MaximumFloodCells, out var truncated);
        var value = CurrentBrushValue(destroy);
        if (truncated)
        {
            _pendingFloodCells = cells;
            _pendingFloodValue = value;
            _pendingFloodTargetId = targetId;
            _pendingFloodOpen = true;
            SetStatus(UiText.Format($"填充区域达到 {MaximumFloodCells:N0} 格上限，等待二次确认"));
            return true;
        }

        CommitCells(destroy ? UiText.Get("擦除填充") : UiText.Get("洪水填充"), cells, value, targetId);
        return true;
    }

    /// <summary>
    /// 单次洪水填充的最大格子数
    /// </summary>
    private const int MaximumFloodCells = 2_000_000;

    /// <summary>
    /// 重新加载项目 Materials 目录并上传材质槽表到 GPU
    /// </summary>
    private void ReloadMaterialTable()
    {
        if (_project is null) return;
        try
        {
            var materials = Project.MaterialAsset.LoadFromProject(_project);
            _brushMaterials = materials;
            _runtimeMaterialSignature = string.Empty;
            RefreshRuntimeMaterialTable();
            if (materials.Count > 0)
                MVoxelLog.Info($"已加载 {materials.Count} 个共享材质资产");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MVoxelLog.Error("材质表加载失败", exception);
            SetStatus(UiText.Format($"材质表加载失败：{exception.Message}"));
        }
    }

    private Project.MaterialAsset? _editingMaterial;
    private ushort _brushMaterialSlot;
    private IReadOnlyList<MaterialAsset> _brushMaterials = Array.Empty<MaterialAsset>();
    private string _editingMaterialPath = string.Empty;

    /// <summary>
    /// 选中 .material 资产时在检查器绘制材质编辑面板，保存后即时重载 GPU 材质表
    /// </summary>
    private bool TryDrawSelectedMaterialInspector()
    {
        var relativePath = _assetBrowser.SelectedAssetPath;
        if (_project is null || !relativePath.EndsWith(".material", StringComparison.OrdinalIgnoreCase)) return false;
        var path = Path.GetFullPath(Path.Combine(_project.AssetsPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(path)) return false;

        if (!string.Equals(_editingMaterialPath, path, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                _editingMaterial = Project.MaterialAsset.Load(path);
                _editingMaterialPath = path;
            }
            catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException or InvalidDataException)
            {
                SetStatus(UiText.Format($"材质文件读取失败：{exception.Message}"));
                return true;
            }
        }

        var material = _editingMaterial!;
        ImGui.PushID(path);
        ImGui.Text(UiText.Get("材质"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        var name = material.Name;
        if (ImGui.InputText(UiText.Get("名称"), ref name, 48, ImGuiInputTextFlags.AutoSelectAll)) material.Name = name;
        DrawMaterialPresets(material);

        DrawFollowableSlider(UiText.Get("粗糙度"), UiText.Get("粗糙度##mat"), 0.01F, 1F, material.Roughness, value => material.Roughness = value);
        DrawFollowableSlider(UiText.Get("金属度"), UiText.Get("金属度##mat"), 0F, 1F, material.Metallic, value => material.Metallic = value);
        DrawFollowableSlider(UiText.Get("发光倍率"), UiText.Get("发光倍率##mat"), 0F, 32F, material.EmissiveScale, value => material.EmissiveScale = value);
        var useVoxelOpacity = material.Opacity is null;
        if (InspectorToggle(UiText.Get("不透明度跟随体素 Alpha"), ref useVoxelOpacity))
            material.Opacity = useVoxelOpacity ? null : 0.25F;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("跟随体素 Alpha，0 更清澈、1 吸收更强；需保存材质生效"));
        if (!useVoxelOpacity)
        {
            var opacity = material.Opacity ?? 0.25F;
            if (SliderFloat(UiText.Get("不透明度##mat"), ref opacity, 0F, 1F, "%.2f")) material.Opacity = opacity;
        }
        DrawFollowableSlider(UiText.Get("体积散射"), UiText.Get("体积散射##mat"), 0F, 1F, material.VolumeScattering, value => material.VolumeScattering = value);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("介质内部雾状亮度，默认 0.15；清澈玻璃接近 0"));
        DrawFollowableSlider(UiText.Get("雾化密度"), UiText.Get("雾化密度##mat"), 0F, 8F, material.HazeDensity, value => material.HazeDensity = value);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("额外消光，0 无雾化，数值越大越浓，默认 0"));
        var scatterBase = material.ScatteringColor ?? new Rgba32(255, 255, 255);
        var scatterColor = new System.Numerics.Vector3(scatterBase.R / 255F, scatterBase.G / 255F, scatterBase.B / 255F);
        var followScatter = material.ScatteringColor is null;
        if (InspectorToggle(UiText.Get("散射色跟随体素基础色"), ref followScatter))
            material.ScatteringColor = followScatter ? null : scatterBase;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("雾体受光后的颜色，需配合体积散射与雾化密度才明显"));
        if (!followScatter && DrawColorField(UiText.Get("散射色"), ref scatterColor))
            material.ScatteringColor = new Rgba32(
                (byte)Math.Round(Math.Clamp(scatterColor.X, 0F, 1F) * 255F),
                (byte)Math.Round(Math.Clamp(scatterColor.Y, 0F, 1F) * 255F),
                (byte)Math.Round(Math.Clamp(scatterColor.Z, 0F, 1F) * 255F));
        DrawFollowableSlider(UiText.Get("吸收步长"), UiText.Get("吸收步长##mat"), 0F, 8F, material.AbsorptionStep, value => material.AbsorptionStep = value);
        DrawFollowableSlider(UiText.Get("折射率"), UiText.Get("折射率##mat"), 1F, 2.5F, material.Ior, value => material.Ior = value);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("1 表示不偏折；水约 1.33，玻璃约 1.5，钻石约 2.4"));
        DrawFollowableSlider(UiText.Get("镜面强度"), UiText.Get("镜面强度##mat"), 0F, 1F, material.Specular, value => material.Specular = value);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("菲涅尔 F0 倍率，0 为哑光，1 为标准值"));

        var absorption = material.AbsorptionColor ?? new Rgba32(0, 0, 0);
        var absorptionColor = new System.Numerics.Vector3(absorption.R / 255F, absorption.G / 255F, absorption.B / 255F);
        var followAbsorption = material.AbsorptionColor is null;
        if (InspectorToggle(UiText.Get("吸收色跟随体素基础色"), ref followAbsorption))
            material.AbsorptionColor = followAbsorption ? null : absorption;
        if (!followAbsorption && DrawColorField(UiText.Get("吸收色"), ref absorptionColor))
            material.AbsorptionColor = new Rgba32(
                (byte)Math.Round(Math.Clamp(absorptionColor.X, 0F, 1F) * 255F),
                (byte)Math.Round(Math.Clamp(absorptionColor.Y, 0F, 1F) * 255F),
                (byte)Math.Round(Math.Clamp(absorptionColor.Z, 0F, 1F) * 255F));

        ImGui.TextDisabled(UiText.Get("当前场景引用"));
        if (_sceneDocument is null)
        {
            ImGui.TextDisabled(UiText.Get("未打开场景"));
        }
        else
        {
            var relativeMaterialPath = Path.GetRelativePath(_project!.AssetsPath, path).Replace('\\', '/');
            var references = AssetReferences.FindReferencingObjects(_sceneDocument, relativeMaterialPath);
            if (references.Count == 0) ImGui.TextDisabled(UiText.Get("当前场景没有引用"));
            foreach (var reference in references)
            {
                ImGui.PushID(reference.Id.ToString());
                if (ImGui.SmallButton(reference.Name))
                {
                    SetSingleSceneSelection(reference.Id);
                    FocusHierarchyObject(reference);
                }
                ImGui.SameLine();
                ImGui.TextDisabled(UiText.Get("模型组件"));
                ImGui.PopID();
            }
        }
        ImGui.Spacing();
        if (UiScale.Button(UiText.Get("保存材质"), 120F, 30F))
        {
            try
            {
                material.Save(path);
                ReloadMaterialTable();
                SetStatus(UiText.Format($"材质已保存并生效：{material.Name}"));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                SetStatus(UiText.Format($"材质保存失败：{exception.Message}"));
            }
        }

        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("重新读取")))
        {
            _editingMaterial = null;
            _editingMaterialPath = string.Empty;
        }

        ImGui.PopID();
        return true;
    }

    /// <summary>
    /// 选中 .hdr/.exr 环境资产时在检查器提供设为/清除环境贴图操作
    /// </summary>
    private bool TryDrawSelectedEnvironmentInspector()
    {
        var relativePath = _assetBrowser.SelectedAssetPath;
        if (_project is null ||
            !(relativePath.EndsWith(".hdr", StringComparison.OrdinalIgnoreCase) ||
              relativePath.EndsWith(".exr", StringComparison.OrdinalIgnoreCase))) return false;
        var path = Path.GetFullPath(Path.Combine(_project.AssetsPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(path)) return false;

        if (ProjectAssetCatalog.Classify(relativePath, false) == ProjectAssetKind.ExportExr)
            return DrawExportExrInspector(path);

        ImGui.Text(UiText.Get("环境贴图"));
        ImGui.Separator();
        ImGui.TextWrapped(Path.GetFileName(path));
        ImGui.TextDisabled(UiText.Format($"格式  {Path.GetExtension(path).ToUpperInvariant()[1..]}    大小  {new FileInfo(path).Length / 1024F:0.0} KB"));
        if (UiScale.Button(UiText.Get("设为环境贴图"), 150F, 30F))
        {
            try
            {
                var pixels = Voxels.RadianceImage.Decode(path, out var envWidth, out var envHeight);
                _historyEnvironment = new HistoryEnvironment(pixels, envWidth, envHeight);
                _pipeline?.SetEnvironment(pixels, envWidth, envHeight);
                SetStatus(UiText.Format($"环境贴图已生效：{envWidth}×{envHeight}"));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                SetStatus(UiText.Format($"环境贴图加载失败：{exception.Message}"));
            }
        }

        ImGui.SameLine();
        if (UiScale.Button(UiText.Get("清除环境贴图"), 120F, 30F))
        {
            _historyEnvironment = new HistoryEnvironment([], 0, 0);
            _pipeline?.SetEnvironment([], 0, 0);
            SetStatus(UiText.Get("已恢复程序化天空"));
        }

        return true;
    }

    /// <summary>
    /// 绘制带“跟随全局”开关的浮点滑条
    /// </summary>
    private static void DrawFollowableSlider(string followLabel, string sliderLabel, float minimum, float maximum,
        float? current, Action<float> apply)
    {
        var follow = current is null;
        if (InspectorToggle(followLabel + UiText.Get("跟随全局##follow"), ref follow))
        {
            if (!follow) apply(Math.Clamp(current ?? (minimum + maximum) * 0.5F, minimum, maximum));
            else apply(float.NaN);
        }
        // apply(float.NaN) 由 Normalize 的 ClampOrFollow 转回跟随全局
        if (!follow)
        {
            var value = current ?? (minimum + maximum) * 0.5F;
            if (SliderFloat(sliderLabel, ref value, minimum, maximum)) apply(value);
        }
    }

    private void HandleVoxelShortcuts()
    {
        var io = ImGui.GetIO();
        var scheme = _editorSettings.ActiveScheme();
        if (io.WantTextInput || !EditorInputFocused || _historyConfirmation is not null || _freeFlyActive ||
            _showSettingsWindow || ImGui.IsAnyItemActive() || ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopup) ||
            ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right))
        {
            _historyRepeatDirection = 0;
            _undoHeldSeconds = _undoRepeatAccumulator = 0F;
            return;
        }
        if (TryHandleAnimationShortcut() || TryHandleTimelineShortcut())
        {
            _historyRepeatDirection = 0;
            _undoHeldSeconds = _undoRepeatAccumulator = 0F;
            return;
        }
        var undoDown = ShortcutBindingRouter.IsDown(scheme, "edit.undo");
        var redoDown = ShortcutBindingRouter.IsDown(scheme, "edit.redo") ||
            ShortcutBindingRouter.IsDown(scheme, "edit.redoAlternate");
        if (_historyAwaitKeyRelease)
        {
            if (!undoDown && !redoDown) _historyAwaitKeyRelease = false;
            return;
        }
        var direction = undoDown ? -1 : redoDown ? 1 : 0;
        var pressed = direction < 0 ? ShortcutBindingRouter.IsPressed(scheme, "edit.undo") :
            ShortcutBindingRouter.IsPressed(scheme, "edit.redo") || ShortcutBindingRouter.IsPressed(scheme, "edit.redoAlternate");
        if (direction == 0 || direction != _historyRepeatDirection)
            _undoHeldSeconds = _undoRepeatAccumulator = 0F;
        if (direction != 0)
        {
            if (pressed) { if (direction < 0) ApplyUndo(); else ApplyRedo(); }
            else
            {
                var previous = _undoHeldSeconds;
                _undoHeldSeconds += Math.Max(0F, io.DeltaTime);
                var delay = _editorSettings.UndoRepeatDelayMs / 1000F;
                _undoRepeatAccumulator += Math.Max(0F, _undoHeldSeconds - Math.Max(previous, delay));
                var interval = Math.Max(1, _editorSettings.UndoRepeatIntervalMs) / 1000F;
                // 慢帧不追赶积压的撤销次数，先显示本次回放结果再继续。
                if (_undoRepeatAccumulator >= interval)
                {
                    _undoRepeatAccumulator %= interval;
                    if (!(direction < 0 ? ApplyUndo() : ApplyRedo())) _undoRepeatAccumulator = 0F;
                }
            }
        }
        _historyRepeatDirection = direction;

        if (ShortcutBindingRouter.IsPressed(scheme, "project.new")) ShowProjectPathDialog(create: true);
        if (ShortcutBindingRouter.IsPressed(scheme, "project.open")) ShowProjectPathDialog(create: false);
        if (ShortcutBindingRouter.IsPressed(scheme, "project.save")) SaveProject();
        //Delete 删除选中对象：体素编辑与曲线控制点编辑有各自的删除语义，这里避开
        if (ShortcutBindingRouter.IsPressed(scheme, "edit.delete") && !IsVoxelEditingMode &&
            GetSelectedSceneObject() is { } deleteTarget && !IsCurveEditing(deleteTarget))
            DeleteSelectedObject();
        if (ShortcutBindingRouter.IsPressed(scheme, "viewport.camera")) _activeTool = EditorTool.Camera;
        if (ShortcutBindingRouter.IsPressed(scheme, "viewport.shortcuts"))
        {
            _shortcutSearch = string.Empty;
            OpenSettings(0, 2, "editor.input.shortcuts");
            return;
        }
        if (ShortcutBindingRouter.IsPressed(scheme, "viewport.sample"))
        {
            _screenColorSampling = true;
            _screenColorSamplingArmed = false;
            return;
        }
        if (_voxelEditTargetId is not null) HandleDrawingShortcut(scheme);
        if (ShortcutBindingRouter.IsPressed(scheme, "viewport.toggleGrid")) _showGrid = !_showGrid;
        // 左侧变换工具（选择/移动/旋转/缩放/全部）用 Q/W/E/R/T 切换。
        // 第一人称飞行时 Q/E/W 用于升降与前进，体素编辑模式下 E 是擦除，因此这两类状态不抢键
        if (!_freeFlyActive && !IsVoxelEditingMode)
        {
            if (ShortcutBindingRouter.IsPressed(scheme, "gizmo.select")) ApplySceneGizmoMode(SceneGizmoMode.Select);
            if (ShortcutBindingRouter.IsPressed(scheme, "gizmo.move")) ApplySceneGizmoMode(SceneGizmoMode.Move);
            if (ShortcutBindingRouter.IsPressed(scheme, "gizmo.rotate")) ApplySceneGizmoMode(SceneGizmoMode.Rotate);
            if (ShortcutBindingRouter.IsPressed(scheme, "gizmo.scale")) ApplySceneGizmoMode(SceneGizmoMode.Scale);
            if (ShortcutBindingRouter.IsPressed(scheme, "gizmo.universal")) ApplySceneGizmoMode(SceneGizmoMode.All);
        }
        if (ShortcutBindingRouter.IsPressed(scheme, "viewport.togglePanels"))
        {
            var visible = _showHierarchy && _showProjectAssets && _showInspector;
            _showHierarchy = !visible;
            _showProjectAssets = !visible;
            _showInspector = !visible;
            _showModelingTools = !visible;
            if (visible) _showRenderConfig = false;
        }

        if (ShortcutBindingRouter.IsPressed(scheme, "viewport.focus"))
        {
            var limits = GetSceneZoomLimits();
            _scenePan = Vector2.Zero;
            _sceneFreeMoveHeight = 0F;
            _sceneOrbitYaw = MathF.PI / 4F;
            _sceneOrbitPitch = 0.48F;
            _sceneCameraDistance = Math.Clamp(18F, limits.MinimumDistance, limits.MaximumDistance);
            _sceneZoom = 1F;
        }
    }

    /// <summary>
    /// 执行一次撤销；工作集由视图每帧按预算同步，这里只使累积失效
    /// </summary>
    private bool ApplyUndo() => ApplyHistory(false);
    private bool ApplyRedo() => ApplyHistory(true);

    private bool ApplyHistory(bool forward)
    {
        if (_historyReplaying || _historyConfirmation is not null || _projectOperation.Snapshot is not null || _screenColorSampling) return false;
        if (_liveBrush is not null || _pulling || _toolDragAnchor is not null ||
            (_leftStrokeErase is not null && ImGui.IsMouseDown(ImGuiMouseButton.Left))) return false;
        try
        {
            MVoxelLog.Info(forward ? "开始重做" : "开始撤销");
            FinishPendingVoxelStroke();
            _simulatedStrokeHold = false;
            ResetStrokeEditRegion();
            CancelPull();
            CancelShapeDrag();
            return PrepareHistory(forward);
        }
        catch (Exception exception)
        {
            MVoxelLog.Error("准备撤销/重做失败", exception);
            SetStatus(UiText.Format($"操作未完成，历史记录已保留：{exception.Message}"));
            return false;
        }
    }

    private bool PrepareHistory(bool forward)
    {
        if (_sceneGizmoDragging) EndSceneGizmoDrag();
        _sceneFocusAnimation = null;
        _renderFocusAnimation = null;
        EndSceneMouseCapture();
        EndEditorHistory(force: true);
        var command = forward ? _voxelHistory.PeekRedo() : _voxelHistory.PeekUndo();
        if (command is null) { SetStatus(forward ? UiText.Get("没有可重做的操作") : UiText.Get("没有可撤销的操作")); return false; }
        if (command is IHistoryWarning warning && warning.GetWarning(forward) is { } message)
        {
            _historyConfirmation = (command, forward, message);
            _openHistoryConfirmation = true;
            _historyConfirmationResolved = false;
            _historyAwaitKeyRelease = true;
            _historyRepeatDirection = 0;
            _undoHeldSeconds = _undoRepeatAccumulator = 0F;
            return false;
        }
        return ExecuteHistory(command, forward);
    }

    private bool ExecuteHistory(IEditorCommand command, bool forward)
    {
        if (!ReferenceEquals(command, forward ? _voxelHistory.PeekRedo() : _voxelHistory.PeekUndo()))
        { SetStatus(UiText.Get("历史已变化，请重新选择操作")); return false; }
        try
        {
            MVoxelLog.Info($"历史回放：{command.Name}，前进={forward}");
            if (!(forward ? _voxelHistory.Redo() : _voxelHistory.Undo())) return false;
            MVoxelLog.Info($"历史回放完成：{command.Name}");
            SetStatus(UiText.Format($"已{(forward ? UiText.Get("重做") : UiText.Get("撤销"))}：{command.Name}（剩余 {(forward ? _voxelHistory.RedoCount : _voxelHistory.UndoCount)} 步）"));
            return true;
        }
        catch (Exception exception)
        {
            MVoxelLog.Error("撤销/重做失败，历史记录已保留", exception);
            SetStatus(UiText.Format($"操作未完成，历史记录已保留：{exception.Message}"));
            return false;
        }
    }

    private void DrawVoxelBrushPreview(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        if (_activeTool == EditorTool.Extrude)
        {
            DrawPullPreview(drawList, origin, size, camera);
            return;
        }
        if (_activeTool is EditorTool.Geometry or EditorTool.Curve)
        {
            DrawModelShapePreview(drawList, origin, size, camera);
            return;
        }
        if (_toolDragAnchor is { } anchor)
        {
            var end = _toolDragCurrent ?? anchor;
            if (IsBoxTool) end = BoxEnd(end, _strokePlaneNormal, _boxDepth, _toolDragErase);
            var valid = WithinDragBudget(anchor, end, !IsBoxTool);
            var color = ToPackedColor(_toolDragErase || !valid
                ? Color.FromArgb(235, 255, 112, 120) : Color.FromArgb(235, 93, 187, 255));
            var label = ImGui.GetIO().MousePos + new Vector2(ImGui.GetFontSize());
            if (!valid) drawList.AddText(label, color, DragBudgetMessage());
            else if (IsBoxTool)
            {
                var x = Math.Abs(end.X - anchor.X) + 1;
                var y = Math.Abs(end.Y - anchor.Y) + 1;
                var z = Math.Abs(end.Z - anchor.Z) + 1;
                var title = UiText.Get(_toolDragErase ? "框选擦除" : "框选填充");
                drawList.AddText(label, color, $"{title}  {x} × {y} × {z}");
                // 只绘制十二条边，大范围框选也不必每帧枚举体积内的格子。
                var min = new Vector3(Math.Min(anchor.X,end.X), Math.Min(anchor.Y,end.Y), Math.Min(anchor.Z,end.Z));
                var max = new Vector3(Math.Max(anchor.X,end.X), Math.Max(anchor.Y,end.Y), Math.Max(anchor.Z,end.Z)) + Vector3.One;
                DrawBoxWireframe(drawList, origin, size, camera, min, max, color, 2F);
            }
            else
            {
                if (_previewShapeAnchor != anchor || _previewShapeEnd != end)
                {
                    _previewShapeAnchor = anchor;
                    _previewShapeEnd = end;
                    _previewShapeCells = VoxelEditingTools.LineCells(anchor, end);
                }
                foreach (var cell in _previewShapeCells)
                    DrawCellWireframe(drawList, origin, size, camera, cell, .5F, color, 1.25F);
            }
            return;
        }

        _previewShapeAnchor = null;
        _previewShapeCells = [];
        if (_brushPreview is not { } hit) return;
        // 两种模式共用同一套单格描边：放置蓝色框落在新格子，破坏红色框落在被删格子。
        // 换色没有“外侧”概念，框直接落在被点中的格子上
        var previewCell = _brushPreviewErase ? hit.Coordinate
            : _activeTool == EditorTool.Recolor ? hit.Coordinate : hit.Coordinate + hit.Normal;
        DrawCellWireframe(drawList, origin, size, camera, previewCell, 0.52F,
            ToPackedColor(Color.FromArgb(_brushPreviewErase ? 210 : 235,
                _brushPreviewErase ? 255 : 93, _brushPreviewErase ? 112 : 187, _brushPreviewErase ? 120 : 255)), 1.6F);
    }

    /// <summary>
    /// 当前编辑目标的体素世界，用于“只描边正在编辑的模型”。
    /// 工作集里的体素经过运行时材质重映射，描边匹配只按坐标，不比较值
    /// </summary>
    private VoxelWorld? GetVoxelEditOutlineWorld() =>
        _voxelEditTargetId is { } id && _objectVoxels.TryGetWorld(id, out var world) ? world : null;

    private VoxelWorld? _selectedSubtreeWorld;
    private int _selectedSubtreeSignature;

    /// <summary>准备选中对象及可见子对象，变化时才重新合并。</summary>
    private VoxelWorld? GetSelectedSubtreeWorld()
    {
        if (_sceneDocument is null || _selectedSceneObjectId is not { } selectedId ||
            GetSelectedSceneObject() is not { } selected || !IsSceneObjectVisible(selected) ||
            !_sceneDocument.IsLayerVisible(selected.LayerIndex)) return null;
        var ids = new HashSet<StableId> { selectedId };
        var children = _sceneDocument.Objects.Where(item => item.ParentId is not null).ToLookup(item => item.ParentId!.Value);
        var queue = new Queue<StableId>();
        queue.Enqueue(selectedId);
        while (queue.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (ids.Add(child.Id)) queue.Enqueue(child.Id);
        var hash = new HashCode();
        hash.Add(selectedId);
        hash.Add(_sceneSliceEnabled);
        hash.Add(_runtimeMaterialSignature);
        // 拖动预览只改合成位移，不改体素内容，签名必须带上位移否则选中外轮廓会停在旧位置
        hash.Add(_sceneGizmoGridDragCells.X);
        hash.Add(_sceneGizmoGridDragCells.Y);
        hash.Add(_sceneGizmoGridDragCells.Z);
        if (_sceneSliceEnabled)
        {
            hash.Add(_sceneSliceAxis);
            hash.Add(CurrentCut);
        }
        foreach (var item in _sceneDocument.Objects)
        {
            if (!ids.Contains(item.Id)) continue;
            hash.Add(item.Id);
            var visible = IsSceneObjectVisible(item) && _sceneDocument.IsLayerVisible(item.LayerIndex) &&
                item.Components.Any(component => component.Enabled &&
                    (SceneComponentTypes.IsVoxelModel(component) ||
                     SceneComponentTypes.IsGeneratedVoxelComponent(component)));
            hash.Add(visible);
            if (visible && SelectionWorld(item) is { } objectWorld)
            {
                hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(objectWorld));
                hash.Add(objectWorld.ContentVersion);
            }
        }
        var signature = hash.ToHashCode();
        if (_selectedSubtreeWorld is null || _selectedSubtreeSignature != signature)
        {
            var combined = new VoxelWorld();
            var writer = combined.CreateBulkWriter();
            foreach (var item in _sceneDocument.Objects)
            {
                if (!ids.Contains(item.Id) || !IsSceneObjectVisible(item) ||
                    !_sceneDocument.IsLayerVisible(item.LayerIndex) ||
                    !item.Components.Any(component => component.Enabled &&
                        (SceneComponentTypes.IsVoxelModel(component) ||
                         SceneComponentTypes.IsGeneratedVoxelComponent(component))) ||
                    SelectionWorld(item) is not { } part) continue;
                // 选中描边靠“坐标 + 值”与场景工作集比对，而工作集的体素已经过运行时材质重映射，
                // 这里必须做同一套重映射，否则带材质的对象会被判为未命中，选中外轮廓整片消失。
                // 拖动预览中的对象同样按合位移量偏移，保证外轮廓跟着模型
                var shift = item.Id == _sceneGizmoGridDragObjectId ? _sceneGizmoGridDragCells : VoxelCoord64.Zero;
                foreach (var (coordinate, value) in part.EnumerateOccupied())
                    writer.Set(coordinate + shift, RemapRuntimeMaterial(item.Id, value));
            }
            _selectedSubtreeWorld = _sceneSliceEnabled
                ? CurrentCut.Clip(combined)
                : combined;
            _selectedSubtreeSignature = signature;
        }
        return _selectedSubtreeWorld;
    }

    /// <summary>
    /// 把一个格子画成线框立方体，全部角点都在相机后方时返回 false
    /// </summary>
    private static bool DrawCellWireframe(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera,
        VoxelCoord64 cell, float half, uint color, float thickness)
    {
        var center = new Vector3((float)cell.X + 0.5F, (float)cell.Y + 0.5F, (float)cell.Z + 0.5F);
        return DrawBoxWireframe(drawList, origin, size, camera, center - new Vector3(half),
            center + new Vector3(half), color, thickness);
    }

    private static bool DrawBoxWireframe(ImDrawListPtr drawList, Vector2 origin, Vector2 size, SceneCamera camera,
        Vector3 min, Vector3 max, uint color, float thickness)
    {
        Span<Vector3> corners = stackalloc Vector3[]
        {
            min, new(max.X,min.Y,min.Z), new(max.X,max.Y,min.Z), new(min.X,max.Y,min.Z),
            new(min.X,min.Y,max.Z), new(max.X,min.Y,max.Z), max, new(min.X,max.Y,max.Z),
        };
        Span<Vector2> points = stackalloc Vector2[8];
        for (var index = 0; index < corners.Length; index++)
        {
            if (!SceneProjection.Project(corners[index], origin, size, camera, out points[index], out _)) return false;
        }

        ReadOnlySpan<(int Start, int End)> edges = stackalloc (int, int)[]
        {
            (0, 1), (1, 2), (2, 3), (3, 0), (4, 5), (5, 6), (6, 7), (7, 4), (0, 4), (1, 5), (2, 6), (3, 7),
        };
        foreach (var (start, end) in edges)
        {
            drawList.AddLine(points[start], points[end], color, thickness);
        }

        return true;
    }

    // 工具栏和色板

    /// <summary>
    /// 洪水填充命中预算上限后的二次确认弹窗，确认应用截断结果或放弃
    /// </summary>
    private void DrawFloodConfirmModal()
    {
        if (_pendingFloodCells is null) return;
        if (_pendingFloodOpen)
        {
            ImGui.OpenPopup(UiText.Get("洪水填充达到上限##flood_confirm"));
            _pendingFloodOpen = false;
        }

        var cellCount = _pendingFloodCells.Count;
        ImGui.SetNextWindowSize(new Vector2(420F, 0F));
        if (CenteredModal.Begin(UiText.Get("洪水填充达到上限##flood_confirm"), ref _pendingFloodOpen,
                ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.Text(UiText.Format($"填充区域达到 {MaximumFloodCells:N0} 格安全上限，结果已被截断。"));
            ImGui.Text(UiText.Format($"已收集 {cellCount:N0} 格，是否应用截断结果？"));
            if (ImGui.Button(UiText.Get("应用截断结果")))
            {
                CommitCells(UiText.Get("洪水填充（截断）"), _pendingFloodCells, _pendingFloodValue, _pendingFloodTargetId);
                _pendingFloodCells = null;
                _pendingFloodTargetId = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button(UiText.Get("取消")))
            {
                _pendingFloodCells = null;
                _pendingFloodTargetId = null;
                SetStatus(UiText.Get("已取消本次填充，未改动任何体素"));
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndPopup();
        }
    }

    private void PickPaletteColor(int index)
    {
        _paletteIndex = index;
        _sampledBrushColor = null;
        var picked = _palette[index];
        SetStatus(UiText.Format($"画笔颜色 #{index} · RGB({picked.R},{picked.G},{picked.B}) · A{picked.A}"));
    }

    private void DrawPaletteSelector(bool closeOnPick = false)
    {
        //列数按扣掉滚动条后的稳定宽度计算：滚动条出现与否不再改变列数，色板高度因此不抖
        var available = StableContentWidth();
        var minimumCell = Math.Max(14F, ImGui.GetTextLineHeight());
        var columns = Math.Clamp((int)((available + 1F) / (minimumCell + 1F)), 1, 16);
        var cellSize = Math.Max(4F, Math.Min(26F, (available - (columns - 1)) / columns));
        var draw = ImGui.GetWindowDrawList();
        for (var index = 0; index < VoxelPalette.EntryCount; index++)
        {
            if (index % columns != 0) ImGui.SameLine(0, 1);
            ImGui.PushID(index);
            if (ImGui.InvisibleButton("##色板格", new Vector2(cellSize, cellSize)))
            {
                PickPaletteColor(index);
                if (closeOnPick) ImGui.CloseCurrentPopup();
            }

            ImGui.PopID();
            if (ImGui.IsItemHovered())
            {
                var swatch = _palette[index];
                ImGui.SetTooltip(UiText.Format($"颜色 {index} · RGB({swatch.R}, {swatch.G}, {swatch.B}) · A {swatch.A}"));
            }
            var position = ImGui.GetItemRectMin();
            var color = _palette[index];
            var min = position + new Vector2(1F, 1F);
            var max = position + new Vector2(cellSize - 1F, cellSize - 1F);
            if (index == _paletteIndex && !_sampledBrushColor.HasValue)
            {
                draw.AddRectFilled(position, position + new Vector2(cellSize, cellSize), ToPackedColor(EditorPalette.Accent), 3F);
            }

            if (color.A < 255)
            {
                draw.AddRectFilled(min, max, ToPackedColor(Color.FromArgb(255, 46, 52, 62)), 2F);
                draw.AddRectFilled(min, (min + max) * 0.5F, ToPackedColor(Color.FromArgb(color.A, color.R, color.G, color.B)), 2F);
                draw.AddRectFilled((min + max) * 0.5F, max, ToPackedColor(Color.FromArgb(color.A, color.R, color.G, color.B)), 2F);
            }
            else
            {
                draw.AddRectFilled(min, max, ToPackedColor(Color.FromArgb(color.A, color.R, color.G, color.B)), 2F);
            }
        }
    }

    // 设置面板

    private void DrawRenderSettingsPanel()
    {
        var settings = GetEditableRenderSettings();
        var before = settings.ToJson();

        if (_pipeline is not { IsAvailable: true })
        {
            var message = _pipeline?.GpuWorksetUploaded == true
                ? UiText.Get("显卡体素工作集已上传，显卡绘制管线仍在初始化，当前使用 CPU 预览。")
                : UiText.Get("显卡体素工作集尚未上传，当前使用 CPU 预览。");
            ImGui.TextColored(ToColor(EditorPalette.Error), message);
            if (!string.IsNullOrEmpty(_pipelineStatus)) ImGui.TextWrapped(_pipelineStatus);
        }

        if (UiScale.Button(UiText.Get("恢复默认参数"), 138F, 30F))
        {
            var defaults = new RenderSettings();
            if (_project is null)
                _editorSettings.RenderViewSettings = defaults;
            else
            {
                _projectSettings.RenderSettings = defaults;
                _projectSettings.DefaultRenderPreset = "默认";
            }

            _renderSettings = defaults;
            settings = defaults;

            SyncSettingsToggles(settings);
            _pipeline?.ResetAccumulation();
            _accumulationSignature = string.Empty;
            SetStatus(UiText.Get("已恢复默认渲染参数"));
        }

        // 视口性能只有一项，做成顶部常驻开关，避免单独占一个只剩一行的折叠分组
        Toggle(UiText.Get("自动性能优化"), ref _settingsToggleAutoPerformance,
            value => settings.AutoPerformanceScaling = value);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("仅限制大型场景视口的实时 AO 与阴影采样，不降低分辨率或导出质量"));

        DrawRenderSettingsAccordion("lighting", UiText.Get("光照与阴影"), () => DrawLightingSection(settings));
        DrawRenderSettingsAccordion("palette", UiText.Get("基础色与色相"), () => DrawPaletteSection(settings));
        DrawRenderSettingsAccordion("color", UiText.Get("色彩输出"), () => DrawPostSection(settings));
        DrawRenderSettingsAccordion("path", UiText.Get("路径追踪"), () => DrawPathTraceSection(settings));
        DrawRenderSettingsAccordion("material", UiText.Get("全局材质"), () => DrawGlobalMaterialSection(settings));
        DrawRenderSettingsAccordion("camera", UiText.Get("相机"), () => DrawCameraSection(settings));
        DrawRenderSettingsAccordion("lod", UiText.Get("距离 LOD"), () => DrawLodSection(
            (_project is null ? _editorSettings.SceneRenderSettings : _projectSettings.SceneRenderSettings).SceneLod,
            settings.RenderLod));
        // 所有分组绘制完才清空定位请求，保证“独占展开”对同一次绘制里的每个分组都生效
        _requestedRenderSettingsSection = null;
        SaveEditableRenderSettings(settings, before);
    }

    /// <summary>
    /// 渲染配置的纵向折叠分组：避免窄面板中的标签被截断，且允许用户只展开当前职责。
    /// </summary>
    private void DrawRenderSettingsAccordion(string id, string title, Action drawContent)
    {
        // v2 ID deliberately avoids restoring the old layout's open state. Every
        // render-settings group therefore starts collapsed after this UI redesign.
        ImGui.PushID($"render-accordion-v2-{id}");
        var flags = ImGuiTreeNodeFlags.Framed | ImGuiTreeNodeFlags.SpanAvailWidth;
        // 有明确的定位请求时独占展开：其它分组强制收起，避免多个分组同时展开把
        // 目标分组推出可视区（文档截图与自动化定位都依赖这一点）
        if (_requestedRenderSettingsSection is not null)
            ImGui.SetNextItemOpen(
                string.Equals(_requestedRenderSettingsSection, id, StringComparison.Ordinal),
                ImGuiCond.Always);
        var open = ImGui.CollapsingHeader(title, flags);
        if (open)
        {
            ImGui.Indent(8F);
            drawContent();
            ImGui.Unindent(8F);
        }

        ImGui.PopID();
    }

    private static void DrawColorSlider(string label, ref NumVector3 linearColor)
    {
        var display = ToSrgbVector(linearColor);
        if (DrawColorField(label, ref display))
        {
            linearColor = ToLinearVector(display);
        }
    }

    private static NumVector3 ToSrgbVector(NumVector3 linear) => new(
        LinearToSrgbComponent(Math.Clamp(linear.X, 0F, 4F)),
        LinearToSrgbComponent(Math.Clamp(linear.Y, 0F, 4F)),
        LinearToSrgbComponent(Math.Clamp(linear.Z, 0F, 4F)));

    private static NumVector3 ToLinearVector(NumVector3 srgb) => new(
        SrgbToLinearComponent(Math.Clamp(srgb.X, 0F, 1F)),
        SrgbToLinearComponent(Math.Clamp(srgb.Y, 0F, 1F)),
        SrgbToLinearComponent(Math.Clamp(srgb.Z, 0F, 1F)));

    private static float LinearToSrgbComponent(float value) =>
        value <= 0.0031308F ? value * 12.92F : 1.055F * MathF.Pow(value, 1F / 2.4F) - 0.055F;

    private static float SrgbToLinearComponent(float value) =>
        value <= 0.04045F ? value / 12.92F : MathF.Pow((value + 0.055F) / 1.055F, 2.4F);

    private void DrawLightingSection(RenderSettings settings)
    {
        ImGui.SeparatorText(UiText.Get("太阳与阴影"));
        if (InspectorToggle(UiText.Get("太阳平行光"), ref settings.SunEnabled) && ReferenceEquals(settings, _renderSettings))
            _settingsToggleSun = settings.SunEnabled;
        InspectorToggle(UiText.Get("强制使用 Compute 路径"), ref settings.ForceComputePath);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("忽略硬件光追，强制走 Compute 路径；切换后需重建渲染设备"));
        SliderFloat(UiText.Get("方位角##sun"), ref settings.SunAzimuthDegrees, 0F, 360F, "%.0f°");
        SliderFloat(UiText.Get("仰角##sun"), ref settings.SunElevationDegrees, 2F, 90F, "%.0f°");
        SliderFloat(UiText.Get("强度##sun"), ref settings.SunIntensity, 0F, 6F, "%.2f");
        DrawColorSlider(UiText.Get("颜色##sun"), ref settings.SunColor);
        SliderFloat(UiText.Get("阴影柔和度（半影锥）##sun"), ref settings.ShadowSoftness, 0F, 0.3F, "%.3f");
        int sunMethod = (int)settings.SunShadowMethod;
        if (InspectorCombo(UiText.Get("太阳阴影方案"), ref sunMethod, UiText.Get("出片优先：渐进采样\0实时平衡：半影重建\0稳定预览：PCSS 阴影贴图\0")))
            settings.SunShadowMethod = (SunShadowMethod)sunMethod;
        if (ImGui.IsItemHovered())
        {
            string description = UiText.Get("实时与路径追踪共用；PCSS 使用缓存太阳深度图，细节受贴图精度限制");
            if (ReferenceEquals(settings, _renderSettings) && _pipeline?.SunShadowFallbackReason is { Length: > 0 } reason)
                description += "\n" + reason;
            ImGui.SetTooltip(description);
        }
        SliderInt(UiText.Get("太阳阴影质量##sun"), ref settings.ShadowSamples, 1, 8);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("太阳采样或 PCSS 搜索过滤数量，越高越细，GPU 开销也越大"));
        if (settings.SunShadowMethod == SunShadowMethod.Progressive)
        {
            SliderInt(UiText.Get("实时太阳累积帧数"), ref settings.SunAccumulationFrames, 1, 512);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("实时视口静止收敛的累积帧数，相机与场景变化后重新累积"));
        }
        if (settings.SunShadowMethod == SunShadowMethod.ShadowMap)
        {
            int resolution = settings.SunShadowMapResolution <= 512 ? 0 : settings.SunShadowMapResolution <= 1024 ? 1 : 2;
            if (InspectorCombo(UiText.Get("太阳阴影贴图精度"), ref resolution, "512\01024\02048\0"))
                settings.SunShadowMapResolution = 512 << resolution;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("只调整太阳深度图精度，不改变视口或模型精度"));
        }
        if (ImGui.CollapsingHeader(UiText.Get("环境柔光")))
        {
            InspectorToggle(UiText.Get("启用环境柔光"), ref settings.SoftFillEnabled);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("对应 MagicaVoxel Area 灯的相机朝向柔光板，用来照亮室内中段"));
            SliderFloat(UiText.Get("柔光强度"), ref settings.SoftFillIntensity, 0F, 32F, "%.2f");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("补光板辐射强度，MagicaVoxel 参考值为 7"));
            DrawColorSlider(UiText.Get("柔光颜色"), ref settings.SoftFillColor);
            SliderFloat(UiText.Get("柔光板尺寸"), ref settings.SoftFillSize, 0.1F, 3F, "%.2f");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("半边长相对场景包围盒的倍率，越大阴影越柔"));
            SliderFloat(UiText.Get("柔光板距离"), ref settings.SoftFillDistance, 0.1F, 4F, "%.2f");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("到相机的距离相对包围盒的倍率，越大越像远距离柔光"));
        }
        if (ImGui.CollapsingHeader(UiText.Get("接触阴影 AO")))
        {
            if (InspectorToggle(UiText.Get("角点环境光遮蔽"), ref settings.AmbientOcclusionEnabled) && ReferenceEquals(settings, _renderSettings))
                _settingsToggleAo = settings.AmbientOcclusionEnabled;
            SliderFloat(UiText.Get("AO 强度"), ref settings.AoStrength, 0F, 1F, "%.2f");
            SliderFloat(UiText.Get("AO 对比"), ref settings.AoPower, 0.3F, 3F, "%.2f");
            SliderInt(UiText.Get("AO 邻域精度"), ref settings.AoSamples, 4, 64);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("解析邻域遮蔽查询，任何档位都无噪点；档位越高范围越宽"));
            SliderFloat(UiText.Get("体素间接光强度"), ref settings.VoxelIndirectLightStrength, 0F, 4F, "%.2f");
            SliderInt(UiText.Get("体素间接光精度"), ref settings.VoxelIndirectLightSamples, 1, 32);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("调高扩大染色与发光补光范围，邻近灯体会检查遮挡"));
            SliderFloat(UiText.Get("探针体积GI强度"), ref settings.ProbeVolumeGiStrength, 0F, 4F, "%.2f");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("烘焙探针的三线性辐照度补光权重，依赖探针体积烘焙数据"));
            SliderFloat(UiText.Get("实时历史平滑"), ref settings.RealtimeTemporalWeight, 0F, 0.98F, "%.2f");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("实时光照为确定性估计，默认 0 不读写历史；保留给时间抗锯齿"));
        }

    }

    private void DrawPaletteSection(RenderSettings settings)
    {
        ImGui.SeparatorText(UiText.Get("基础色与色相"));
        Toggle(UiText.Get("调色盘着色"), ref _settingsTogglePalette, value => settings.PaletteShading = value);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("体素使用纯色，基础色来自当前调色盘"));
        SliderFloat(UiText.Get("饱和度"), ref settings.Saturation, 0F, 2.5F, "%.2f");
        SliderFloat(UiText.Get("色相偏移"), ref settings.HueShiftDegrees, 0F, 360F, "%.0f°");
        SliderFloat(UiText.Get("对比度"), ref settings.ColorContrast, 0.3F, 2.5F, "%.2f");
        SliderFloat(UiText.Get("明度"), ref settings.Brightness, 0.2F, 2F, "%.2f");
        Toggle(UiText.Get("色相环动画"), ref _settingsToggleHueCycle, value => settings.HueCycle = value);
        SliderFloat(UiText.Get("色相环速度##cycle"), ref settings.HueCycleSpeed, 0F, 90F, UiText.Get("%.0f°/秒"));
    }

    private void DrawBrushShape(bool compact = true)
    {
        var shape = _brushShape == VoxelBrushShape.Cube ? UiText.Get("立方") : UiText.Get("球");
        if (ImGui.BeginCombo(compact ? "##shape" : UiText.Get("形状"), shape))
        {
            foreach (var (label, value) in new[] { (UiText.Get("立方"), VoxelBrushShape.Cube), (UiText.Get("球"), VoxelBrushShape.Sphere) })
            {
                if (ImGui.Selectable(label, _brushShape == value)) _brushShape = value;
            }

            ImGui.EndCombo();
        }

    }

    private void DrawBrushProperties()
    {
        DrawBrushShape(false);
        SliderInt(UiText.Get("半径（1=单格）"), ref _brushRadius, 1, 8);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Format($"当前笔刷包围尺寸：{_brushRadius * 2 - 1} × {_brushRadius * 2 - 1} × {_brushRadius * 2 - 1} 格；轮廓只标出中心格"));
        if (IsBoxTool)
        {
            InspectorToggle(UiText.Get("空心长方体"), ref _hollowBox);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("只绘制边界，厚度为一格"));
        }
        if (InspectorToggle(UiText.Get("自发光笔刷（提灯）"), ref _brushEmissive))
        {
            SetStatus(_brushEmissive ? UiText.Get("新绘制的体素将带自发光标记") : UiText.Get("新绘制的体素为普通颜色"));
        }

    }

    private void DrawPostSection(RenderSettings settings)
    {
        ImGui.SeparatorText(UiText.Get("色调映射"));
        var tone = (int)settings.Tone;
        if (InspectorCombo(UiText.Get("色调曲线"), ref tone, UiText.Get("线性截断\0Reinhard\0ACES（Narkowicz）\0Filmic（HV）\0"), 4))
        {
            settings.Tone = (ToneCurve)Math.Clamp(tone, 0, 3);
        }

        SliderFloat(UiText.Get("曝光（EV）"), ref settings.Exposure, -4F, 4F, "%.2f");
        SliderFloat("Gamma", ref settings.Gamma, 1.0F, 3.5F, "%.2f");
        SliderFloat(UiText.Get("白平衡色温（K）"), ref settings.WhiteBalance, 2000F, 12000F, "%.0f K");
        SliderFloat(UiText.Get("暗角"), ref settings.Vignette, 0F, 1F, "%.2f");
        Toggle(UiText.Get("输出抖动（消除色带）"), ref _settingsToggleDither, value => settings.Dither = value);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("用输出抖动打散色阶，消除渐变中的色带"));
    }

    private void DrawPathTraceSection(RenderSettings settings)
    {
        ImGui.SeparatorText(UiText.Get("渐进式路径追踪"));
        Toggle(UiText.Get("启用路径追踪渲染"), ref _settingsTogglePath, value =>
        {
            settings.PathTracingEnabled = value;
        });
        SliderInt(UiText.Get("每帧样本数"), ref settings.PathSamplesPerFrame, 1, 8);
        SliderInt(UiText.Get("累积样本上限"), ref settings.PathMaxAccumulatedSamples, 64, 16384, "%d spp");
        InspectorToggle(UiText.Get("自适应采样"), ref settings.PathAdaptiveSampling);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("上限至少 256 时，按像素噪声分配样本。更改上限会重新累积。"));
        SliderFloat(UiText.Get("内部分辨率倍率"), ref settings.ResolutionScale, 0.25F, 1F, "%.2f×");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("路径追踪视口分辨率倍率，1.00× 为完整窗口分辨率"));
        SliderInt(UiText.Get("最大弹射次数"), ref settings.MaxBounces, 1, 12);
        SliderFloat(UiText.Get("光线终止阈值（RR）"), ref settings.RussianRouletteThreshold, 0.0005F, 0.05F, "%.4f");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("路径权重低于此值时提前终止，并做无偏存活判定"));
        SliderFloat(UiText.Get("辐射度截断（消防萤火虫）"), ref settings.RadianceClamp, 1F, 200F, "%.1f");
        Toggle(UiText.Get("快速降噪（渲染视图）"), ref _settingsTogglePathDenoise, value => settings.PathDenoising = value);
        SliderFloat(UiText.Get("降噪强度"), ref settings.PathDenoiseStrength, 0F, 1F, "%.2f");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("保边缘邻域滤波，不增加路径样本，导出画面也使用"));
    }

    private void DrawGlobalMaterialSection(RenderSettings settings)
    {
        ImGui.SeparatorText(UiText.Get("全局材质（GGX）"));
        SliderFloat(UiText.Get("粗糙度（GGX）"), ref settings.PathRoughness, 0.01F, 1F, "%.3f");
        SliderFloat(UiText.Get("金属度"), ref settings.PathMetalness, 0F, 1F, "%.2f");
        SliderFloat(UiText.Get("介电基础反射 F0"), ref settings.PathSpecularF0, 0F, 0.2F, "%.3f");
        SliderFloat(UiText.Get("半透明吸收浓度"), ref settings.TransmissiveAbsorption, 0F, 6F, "%.2f");
        InspectorToggle(UiText.Get("薄板玻璃近似"), ref settings.ThinGlassApproximation);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("薄板保留表面反射和吸收，透射方向不变"));
        SliderFloat(UiText.Get("薄板厚度上限##thin"), ref settings.ThinGlassMaxThickness, 0F, 8F, UiText.Get("%.1f 格"));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("沿入射面法线向内测量同种介质的厚度，0 关闭薄板判定"));
        ImGui.SeparatorText(UiText.Get("玻璃反射与透射阴影"));
        InspectorToggle(UiText.Get("玻璃反射追踪场景"), ref settings.GlassSceneReflection);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("玻璃反射真实场景，未命中时回退天空"));
        SliderFloat(UiText.Get("玻璃太阳高光强度"), ref settings.GlassGlintIntensity, 0F, 24F, "%.1f");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("玻璃界面反射太阳的强度倍率，默认 6"));
        InspectorToggle(UiText.Get("透射阴影染色"), ref settings.GlassTransmissionShadow);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("太阳穿过半透明体素时按 Beer 吸收累积颜色，得到带色阴影"));
        SliderFloat(UiText.Get("透射阴影强度"), ref settings.GlassTransmissionShadowStrength, 0F, 1F, "%.2f");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("0 完全透光，1 按实际透射率衰减"));
        SliderInt(UiText.Get("玻璃反射分段数"), ref settings.GlassReflectionBounces, 1, 3, UiText.Get("%d 段"));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("1 只反射一次，2 段以上可继续反射到金属面"));
        InspectorToggle(UiText.Get("反射包含发光体"), ref settings.GlassReflectionEmissive);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("玻璃反射到灯面时带上灯光颜色，关闭则按天空近似"));
        SliderFloat(UiText.Get("反射环境光权重"), ref settings.GlassReflectionAmbient, 0F, 2F, "%.2f");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("反射点环境光强度，默认 0.5；调低让反射更暗"));
        SliderFloat(UiText.Get("反射遮挡权重"), ref settings.GlassReflectionOcclusion, 0F, 1F, "%.2f");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("按半球遮挡比例压暗反射点的环境光"));
        InspectorToggle(UiText.Get("拖动视角时降低采样"), ref settings.NavigationSamplingRelief);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("转视角时临时降低阴影、反射射线与抗锯齿采样，光照和分辨率不变，松手恢复完整质量"));
        SliderFloat(UiText.Get("自发光强度（灯）"), ref settings.EmissiveIntensity, 0F, 40F, "%.1f");
        Toggle(UiText.Get("自发光体素参与光照"), ref _settingsToggleEmissive, value => settings.EmissiveVoxels = value);
        InspectorToggle(UiText.Get("发光面直接采样"), ref settings.EmissiveDirectSampling);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("主动采样暴露的发光面，并与反弹命中做 MIS 合并"));
        InspectorToggle(UiText.Get("光源树重要性采样"), ref settings.EmissiveLightTree);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("超过 32 个发光面时按光源功率与距离采样"));
        Toggle(UiText.Get("太阳直接光采样"), ref _settingsToggleMis, value => settings.SunDirectLighting = value);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("控制路径追踪是否直接采样太阳；本地光源与自发光体素不受影响"));
    }

    private void DrawCameraSection(RenderSettings settings)
    {
        ImGui.SeparatorText(UiText.Get("渲染相机"));
        SliderFloat(UiText.Get("视场角 FOV##path"), ref settings.CameraFovDegrees, 20F, 120F, "%.0f°");
        Toggle(UiText.Get("景深"), ref _settingsToggleDof, value => settings.DepthOfField = value);
        SliderFloat(UiText.Get("光圈半径##dof"), ref settings.ApertureRadius, 0F, 0.5F, "%.3f");
        SliderFloat(UiText.Get("对焦距离##dof"), ref settings.FocusDistance, 1F, 256F, "%.1f");
    }

    /// <summary>
    /// 绘制模型级 LOD 配置区：场景窗口与渲染窗口各一份，默认关闭，
    /// 可调整级数、每级生效距离与是否把代表体素预烘焙进来源文件
    /// </summary>
    /// <param name="sceneLod">场景窗口的 LOD 配置，取自场景渲染设置</param>
    /// <param name="renderLod">渲染窗口的 LOD 配置，取自渲染窗口设置</param>
    private void DrawLodSection(VoxelLodSettings sceneLod, VoxelLodSettings renderLod)
    {
        ImGui.TextDisabled(UiText.Get("按模型对象独立分档，同一模型的所有区块使用同一级。"));
        DrawLodGroup(UiText.Get("场景窗口"), sceneLod);
        DrawLodGroup("渲染窗口", renderLod);
        SyncAutoBakeLod();
    }

    /// <summary>
    /// 绘制单窗口 LOD 分组：开关、级数、逐级起始距离与预烘焙
    /// </summary>
    private static void DrawLodGroup(string label, VoxelLodSettings lod)
    {
        var enabled = lod.Enabled;
        if (InspectorToggle(UiText.Format($"{label}启用 LOD##lodEnabled{label}"), ref enabled))
        {
            lod.Enabled = enabled;
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("按每个模型到相机的距离分档简化体素，同一模型整体切换级数"));

        if (!enabled)
        {
            return;
        }

        var levels = lod.LevelCount;
        if (SliderInt(UiText.Format($"{label}级数##lodCount{label}"), ref levels, 1, VoxelLodSettings.MaximumLevels))
        {
            lod.LevelCount = levels;
            lod.ClampAll();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("第 0 级为完整细节，第 k 级按 2^k 网格折叠成代表体素"));

        for (var index = 0; index < Math.Max(lod.LevelCount - 1, 0); index++)
        {
            var value = index < lod.Distances.Length ? lod.Distances[index] : 64F * (index + 1);
            var sliderLabel = UiText.Format($"{label}第 {index + 1} 级起始距离##lodDist{label}{index}");
            if (InspectorDragFloatField(sliderLabel, ref value,
                    1F, VoxelLodSettings.MinimumDistance, 100_000F, UiText.Get("%.0f 格")))
            {
                var distances = (float[])lod.Distances.Clone();
                Array.Resize(ref distances, Math.Max(distances.Length, Math.Max(lod.LevelCount - 1, 0)));
                distances[index] = value;
                lod.Distances = distances;
                lod.ClampAll();
            }
        }

        var baked = lod.Baked;
        if (InspectorToggle(UiText.Format($"{label}预烘焙##lodBaked{label}"), ref baked))
        {
            lod.Baked = baked;
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("勾选后把代表体素烘焙进体素数据来源文件，保存时生成；关闭时只在渲染时即时粗化"));
    }

    private static bool SliderFloat(string label, ref float value, float minimum, float maximum, string format = "%.3f") =>
        InspectorSliderFloatField(label, null, ref value, minimum, maximum, format);

    private static bool SliderInt(string label, ref int value, int minimum, int maximum, string format = "%d") =>
        InspectorSliderIntField(label, null, ref value, minimum, maximum, format);

    private static void Toggle(string label, ref bool storage, Action<bool> apply)
    {
        if (InspectorToggle(label, ref storage)) apply(storage);
    }
}

using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using MVoxel.Editor.Rendering.Vulkan;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private const int AnalysisFrameCapacity = 240;

    /// <summary>
    /// 单帧性能样本：记录界面各阶段、视口提交与 GPU 时间戳
    /// </summary>
    private struct AnalysisFrameSample
    {
        public long Serial;
        public float IntervalMs;
        public float CallbackMs;
        public float UpdateMs;
        public float UiMs;
        public float MenuDockMs;
        public float HierarchyMs;
        public float CenterMs;
        public float ViewportCpuMs;
        public float InspectorMs;
        public float OtherPanelsMs;
        public float DialogsMs;
        public float ImGuiRenderMs;
        public float PresentMs;
        public float PresentAcquireMs;
        public float PresentFenceWaitMs;
        public float PresentRecordMs;
        public float PresentSubmitMs;
        public float PresentQueueMs;
        public float ViewportFenceWaitMs;
        // 窗口分项耗时所属逻辑帧号与滞后帧数：分析器在窗口提交后记录，正常为0，未提交为-1
        public long PresentWindowFrame;
        public int PresentWindowAgeFrames;
        public float GpuMs;
        public float GpuSamplingMs;
        public float GpuFinishMs;
        public long GpuSampleSequence;
        public float GpuSampleAgeMs;
        public long GpuSampleFrame;
        public long DispatchFrameSequence;
        public bool GpuValid;
        public bool ViewportRendered;
        public bool PathTracing;
        public int ViewportSubmits;
        public int ViewportDispatches;
        public int ViewportWidth;
        public int ViewportHeight;
        public int ViewportWorkgroups;
        public string ViewportSyncReason;
        public string ViewportSyncBranch;
        public int ViewportSyncSourceVersion;
        public int ViewportSyncCellDelta;
        public int PathRoundNextStrip;
        public int PathRoundTotalStrips;
        public int PathRoundStripHeight;
        public int PathRoundSamplesPerPixel;
        public bool PathRoundOpen;
        public long HistoryClearCount;
        public long HistorySwapCount;
        public float HardwareAccelerationBuildMs;
        public float HardwareAccelerationBuildIdleMs;
        public float SaveMs;
        public bool HardwareShadows;
        public string ProjectName;
        public string CameraText;
    }

    private bool _showVoxelMeasurements;
    private bool _showPerformanceAnalyzer;
    private readonly AnalysisFrameSample[] _analysisFrames = new AnalysisFrameSample[AnalysisFrameCapacity];
    private readonly float[] _analysisStatBuffer = new float[AnalysisFrameCapacity];
    private AnalysisFrameSample _analysisLive;
    // 当前帧是否已经由 BeginPerformanceFrame 分配了样本序号
    private bool _analysisFrameStarted;
    private long _analysisSerial;
    private bool _analysisPaused, _analysisFollowLatest = true;
    private long _analysisSelectedSerial;
    private int _analysisFrameIndex;
    private int _analysisFrameCount;
    /// <summary>最近解析成功的 GPU 采样耗时环形窗口，与帧环形缓冲解耦</summary>
    /// <remarks>
    /// 帧缓冲按序号对齐，回读落后时容易出现一整段都没写回的情况，
    /// 这里单独留一份最近值，保证 perf.stats 任何时候都有数可读
    /// </remarks>
    private readonly float[] _resolvedSamplingWindow = new float[120];
    private readonly float[] _resolvedFinishWindow = new float[120];
    private int _resolvedWindowCount;
    private int _resolvedWindowNext;
    /// <summary>最近一次成功解析的 GPU 时间戳，供状态接口稳定读取</summary>
    private float _lastResolvedGpuFrameMs;
    private float _lastResolvedGpuSamplingMs;
    private float _lastResolvedGpuFinishMs;
    private long _lastResolvedGpuToken;
    // 最近一次解析到的GPU样本序号，供状态接口区分静止帧是否产生新测量
    private long _lastResolvedGpuSampleSequence;
    private double _analysisRefreshSeconds;
    private long _analysisWorkingSet;
    private long _analysisPrivateBytes;
    private long _analysisManagedBytes;
    private long _analysisAllocatedBytes;
    private double _analysisAllocatedPerSecond;
    private int _analysisGen0;
    private int _analysisGen1;
    private int _analysisGen2;
    private double _measurementRefreshSeconds;
    private int _measuredVoxels;
    private int _measuredChunks;
    private object? _measuredWorld;

    /// <summary>
    /// 性能分析器当前是否可见，独立窗口或额外检查器中的面板都算
    /// </summary>
    private bool IsPerformanceAnalyzerVisible
    {
        get
        {
            if (_showPerformanceAnalyzer) return true;
            for (var index = 0; index < _extraInspectors.Count; index++)
            {
                var item = _extraInspectors[index];
                if (item.Open && item.Kind == "性能分析器") return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 是否正在采样：窗口可见且未暂停，关闭窗口后不再产生新样本
    /// </summary>
    /// <remarks>
    /// 自动化可以用不受窗口可见性影响的强制采样开关，避免为了取 GPU 时间必须打开界面
    /// </remarks>
    private bool PerformanceProbeActive => (IsPerformanceAnalyzerVisible || _forcedProfiling) && !_analysisPaused;

    /// <summary>
    /// 强制开启性能采样，供命令行与自动化在不打开分析器窗口时取证
    /// </summary>
    private bool _forcedProfiling;

    /// <summary>
    /// 开始一帧采样，样本序号用于把异步回读的 GPU 结果写回对应帧
    /// </summary>
    private void BeginPerformanceFrame()
    {
        _analysisFrameStarted = false;
        // 分析器打开或强制采样时保持逐帧GPU时间戳；关闭时渲染管线按低频间隔采样
        var active = PerformanceProbeActive;
        // 分析器关闭时管线走低频GPU采样，打开或强制采样时保持逐帧，避免静止画面没有新样本
        if (_scenePipeline is not null) _scenePipeline.GpuTimingEveryFrame = active;
        if (_pipeline is not null) _pipeline.GpuTimingEveryFrame = active;
        if (!active) return;
        _analysisLive = default;
        _analysisLive.Serial = ++_analysisSerial;
        _analysisFrameStarted = true;
    }

    private long PerformanceMark() => PerformanceProbeActive ? Stopwatch.GetTimestamp() : 0L;

    private static void MeasureSince(long mark, ref float target)
    {
        if (mark == 0L) return;
        target = (float)Stopwatch.GetElapsedTime(mark).TotalMilliseconds;
    }

    /// <summary>
    /// 记录一帧完整样本，暂停或窗口关闭时不再写入
    /// </summary>
    private void RecordPerformanceFrame(double intervalSeconds, long start)
    {
        // 暂停可能发生在帧中途（点击时间轴柱状图就会暂停），这一帧已经分配了样本序号，
        // 必须照常写入，否则样本序号与环形槽位会永久错位，GPU 时间再也对不回任何一帧
        if (!_analysisFrameStarted) return;
        var sample = _analysisLive;
        sample.IntervalMs = (float)(Math.Max(intervalSeconds, 0D) * 1000D);
        sample.CallbackMs = (float)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        sample.ProjectName = _project?.Manifest.Name ?? string.Empty;
        if (_scenePipeline is not null || _pipeline is not null)
        {
            var camera = _centerTab == 1 ? GetRenderViewCamera() : GetSceneCamera();
            sample.CameraText = FormatCameraSummary(camera);
        }
        if (_vulkan is { } window)
        {
            sample.PresentAcquireMs = (float)window.LastAcquireMs;
            sample.PresentFenceWaitMs = (float)window.LastFrameFenceWaitMs;
            sample.PresentRecordMs = (float)window.LastRecordMs;
            sample.PresentSubmitMs = (float)window.LastSubmitMs;
            sample.PresentQueueMs = (float)window.LastPresentMs;
            sample.PresentWindowFrame = window.LastWindowMetricsFrame;
            sample.PresentWindowAgeFrames = window.LastWindowMetricsAgeFrames;
        }

        _analysisFrames[_analysisFrameIndex] = sample;
        _analysisFrameIndex = (_analysisFrameIndex + 1) % AnalysisFrameCapacity;
        _analysisFrameCount = Math.Min(_analysisFrameCount + 1, AnalysisFrameCapacity);
    }

    /// <summary>
    /// 格式化相机位置、朝向与视场角，供性能样本对照当时画面
    /// </summary>
    /// <param name="camera">当前相机</param>
    /// <returns>单行相机摘要</returns>
    private static string FormatCameraSummary(SceneCamera camera)
    {
        var position = camera.Position;
        var forward = camera.Forward;
        return UiText.Format($"位置 {position.X:0.00},{position.Y:0.00},{position.Z:0.00} ") +
            UiText.Format($"朝向 {forward.X:0.000},{forward.Y:0.000},{forward.Z:0.000} ") +
            UiText.Format($"视场 {camera.FieldOfViewDegrees:0.0}° 近远 {camera.NearClip:0.###}/{camera.FarClip:0}");
    }

    /// <summary>
    /// 汇总最近若干帧的 GPU 与视口耗时，供命令行一次读完，不必反复轮询状态
    /// </summary>
    /// <returns>均值、P95 与峰值</returns>
    private object DescribePerformanceStats()
    {
        var sampling = new List<float>();
        var finish = new List<float>();
        var viewport = new List<float>();
        var count = Math.Min(_analysisFrameCount, AnalysisFrameCapacity);
        for (var index = 0; index < count; index++)
        {
            var frame = _analysisFrames[index];
            if (frame.GpuValid)
            {
                sampling.Add(frame.GpuSamplingMs);
                finish.Add(frame.GpuFinishMs);
            }

            if (frame.ViewportCpuMs > 0F) viewport.Add(frame.ViewportCpuMs);
        }

        static (float Mean, float P95, float Max) Summarize(List<float> values)
        {
            if (values.Count == 0) return (0F, 0F, 0F);
            values.Sort();
            var mean = 0F;
            foreach (var value in values) mean += value;
            mean /= values.Count;
            var p95 = values[Math.Clamp((int)(values.Count * .95F), 0, values.Count - 1)];
            return (mean, p95, values[^1]);
        }

        var samplingStats = Summarize(sampling);
        var finishStats = Summarize(finish);
        var viewportStats = Summarize(viewport);
        // 帧间隔分位数与长帧计数：平均帧率会把卡顿摊平，需要用分位数和阈值计数识别
        var intervals = new List<float>(count);
        var intervalsOver50 = 0;
        var intervalsOver100 = 0;
        var longestGap = 0F;
        for (var index = 0; index < count; index++)
        {
            var frame = _analysisFrames[index];
            intervals.Add(frame.IntervalMs);
            if (frame.IntervalMs >= 50F) intervalsOver50++;
            if (frame.IntervalMs >= 100F) intervalsOver100++;
            longestGap = Math.Max(longestGap, frame.IntervalMs);
        }

        intervals.Sort();
        static float Percentile(List<float> values, float fraction)
        {
            if (values.Count == 0) return 0F;
            var position = Math.Clamp((int)MathF.Ceiling(values.Count * fraction) - 1, 0, values.Count - 1);
            return values[position];
        }

        var intervalP95 = Percentile(intervals, 0.95F);
        var intervalP99 = Percentile(intervals, 0.99F);
        // 帧缓冲里没有有效样本时回落到解析窗口，保证空闲状态下也能读到最近的真实耗时
        if (sampling.Count == 0 && _resolvedWindowCount > 0)
        {
            sampling.AddRange(_resolvedSamplingWindow.Take(_resolvedWindowCount));
            finish.AddRange(_resolvedFinishWindow.Take(_resolvedWindowCount));
            samplingStats = Summarize((List<float>)sampling);
            finishStats = Summarize((List<float>)finish);
        }
        return new
        {
            frames = count,
            gpuSamples = sampling.Count,
            gpuSamplingMeanMs = Math.Round(samplingStats.Mean, 2),
            gpuSamplingP95Ms = Math.Round(samplingStats.P95, 2),
            gpuSamplingMaxMs = Math.Round(samplingStats.Max, 2),
            gpuFinishMeanMs = Math.Round(finishStats.Mean, 2),
            gpuFinishP95Ms = Math.Round(finishStats.P95, 2),
            viewportCpuMeanMs = Math.Round(viewportStats.Mean, 2),
            viewportCpuP95Ms = Math.Round(viewportStats.P95, 2),
            lastResolvedGpuSamplingMs = Math.Round(_lastResolvedGpuSamplingMs, 2),
            lastResolvedGpuFinishMs = Math.Round(_lastResolvedGpuFinishMs, 2),
            lastResolvedGpuSampleSequence = _lastResolvedGpuSampleSequence,
            lastResolvedGpuSampleAgeMs = Math.Round((_pipeline?.LastGpuSampleAgeMs ?? _scenePipeline?.LastGpuSampleAgeMs ?? 0D), 2),
            frameIntervalP95Ms = Math.Round(intervalP95, 2),
            frameIntervalP99Ms = Math.Round(intervalP99, 2),
            framesOver50Ms = intervalsOver50,
            framesOver100Ms = intervalsOver100,
            longestFrameGapMs = Math.Round(longestGap, 2),
            gpuTimingLowFrequencyMs = RenderEnvironmentDiagnostics.GpuTimingLowFrequencyMs,
            gpuTimingEveryFrame = _pipeline?.GpuTimingEveryFrame ?? _scenePipeline?.GpuTimingEveryFrame ?? false,
            forcedProfiling = _forcedProfiling,
            analyzerVisible = IsPerformanceAnalyzerVisible,
            paused = _analysisPaused,
        };
    }

    /// <summary>
    /// 回读两个管线已经完成的 GPU 时间戳，并把结果写回发起采样的那一帧
    /// </summary>
    private void PollPerformanceGpuTimings()
    {
        StoreGpuTiming(_scenePipeline);
        StoreGpuTiming(_pipeline);
    }

    private void StoreGpuTiming(VulkanVoxelRenderPipeline? pipeline)
    {
        if (pipeline is null ||
            !pipeline.TryTakeGpuTiming(out var token, out var milliseconds,
                out var samplingMilliseconds, out var finishMilliseconds)) return;
        if (token <= 0) return;
        // 异步回读总是落在已经结束的旧帧上，最新一帧通常还没解析；
        // 这里单独记一份最近解析到的值，状态接口就不再受最新帧是否已解析影响
        _lastResolvedGpuFrameMs = (float)milliseconds;
        _lastResolvedGpuSamplingMs = (float)samplingMilliseconds;
        _lastResolvedGpuFinishMs = (float)finishMilliseconds;
        _lastResolvedGpuToken = token;
        _lastResolvedGpuSampleSequence = pipeline.LastTakenGpuSampleSequence;
        _resolvedSamplingWindow[_resolvedWindowNext] = (float)samplingMilliseconds;
        _resolvedFinishWindow[_resolvedWindowNext] = (float)finishMilliseconds;
        _resolvedWindowNext = (_resolvedWindowNext + 1) % _resolvedSamplingWindow.Length;
        if (_resolvedWindowCount < _resolvedSamplingWindow.Length) _resolvedWindowCount++;
        var slot = (int)((token - 1) % AnalysisFrameCapacity);
        if (_analysisFrames[slot].Serial != token) return;
        _analysisFrames[slot].GpuMs = (float)milliseconds;
        _analysisFrames[slot].GpuSamplingMs = (float)samplingMilliseconds;
        _analysisFrames[slot].GpuFinishMs = (float)finishMilliseconds;
        _analysisFrames[slot].GpuSampleSequence = pipeline.LastTakenGpuSampleSequence;
        _analysisFrames[slot].GpuSampleAgeMs = 0F;
        _analysisFrames[slot].GpuSampleFrame = pipeline.LastGpuSampleFrame;
        _analysisFrames[slot].GpuValid = true;
    }

    /// <summary>
    /// 记录视口一帧的 CPU 提交与 GPU 队列信息，供分析器把中央视口拆开看
    /// </summary>
    private void RecordPerformanceViewport(VulkanVoxelRenderPipeline pipeline, double cpuMs,
        long submitsBefore, double fenceWaitBefore, int width, int height, bool pathTracing)
    {
        if (!PerformanceProbeActive) return;
        _analysisLive.ViewportRendered = true;
        _analysisLive.ViewportCpuMs = (float)cpuMs;
        _analysisLive.ViewportSubmits = (int)Math.Max(0L, pipeline.SubmitCount - submitsBefore);
        _analysisLive.ViewportFenceWaitMs = (float)Math.Max(0D, pipeline.FenceWaitTotalMs - fenceWaitBefore);
        _analysisLive.ViewportDispatches = pipeline.LastDispatchCount;
        _analysisLive.ViewportWidth = width;
        _analysisLive.ViewportHeight = height;
        _analysisLive.PathTracing = pathTracing;
        _analysisLive.ViewportWorkgroups = (int)Math.Min(int.MaxValue, pipeline.LastWorkgroupCount);
        _analysisLive.ViewportSyncReason = pipeline.LastSyncReason;
        _analysisLive.ViewportSyncBranch = pipeline.LastSyncBranch;
        _analysisLive.ViewportSyncSourceVersion = pipeline.LastSyncSourceVersion;
        _analysisLive.ViewportSyncCellDelta = pipeline.LastSyncCellDelta;
        _analysisLive.PathRoundNextStrip = pipeline.PathRoundNextStrip;
        _analysisLive.PathRoundTotalStrips = pipeline.PathRoundTotalStrips;
        _analysisLive.PathRoundStripHeight = pipeline.PathRoundStripHeight;
        _analysisLive.PathRoundSamplesPerPixel = pipeline.PathRoundSamplesPerPixel;
        _analysisLive.PathRoundOpen = pipeline.PathRoundOpen;
        _analysisLive.HistoryClearCount = pipeline.RealtimeHistoryClearCount;
        _analysisLive.HistorySwapCount = pipeline.RealtimeHistorySwapCount;
        _analysisLive.HardwareAccelerationBuildMs = (float)pipeline.HardwareAccelerationBuildMs;
        _analysisLive.HardwareAccelerationBuildIdleMs = (float)pipeline.HardwareAccelerationBuildIdleMs;
        _analysisLive.SaveMs = (float)pipeline.LastSaveMs;
        _analysisLive.HardwareShadows = pipeline.HardwareShadowsActive;
        _analysisLive.DispatchFrameSequence = pipeline.DispatchFrameSequence;
        _analysisLive.GpuSampleSequence = pipeline.LastGpuSampleSequence;
        _analysisLive.GpuSampleAgeMs = (float)pipeline.LastGpuSampleAgeMs;
        _analysisLive.GpuSampleFrame = pipeline.LastGpuSampleFrame;
    }

    /// <summary>
    /// 每秒刷新一次进程内存与 GC 计数，暂停帧历史时也保持实时
    /// </summary>
    private void UpdatePerformanceMemory(double deltaSeconds)
    {
        if (!IsPerformanceAnalyzerVisible) return;
        _analysisRefreshSeconds += Math.Max(deltaSeconds, 0D);
        if (_analysisRefreshSeconds < 1D) return;

        using var process = Process.GetCurrentProcess();
        process.Refresh();
        _analysisWorkingSet = process.WorkingSet64;
        _analysisPrivateBytes = process.PrivateMemorySize64;
        _analysisManagedBytes = GC.GetTotalMemory(false);
        var allocated = GC.GetTotalAllocatedBytes(false);
        _analysisAllocatedPerSecond = _analysisAllocatedBytes == 0 ? 0 :
            (allocated - _analysisAllocatedBytes) / _analysisRefreshSeconds;
        _analysisAllocatedBytes = allocated;
        _analysisGen0 = GC.CollectionCount(0);
        _analysisGen1 = GC.CollectionCount(1);
        _analysisGen2 = GC.CollectionCount(2);
        _analysisRefreshSeconds = 0;
    }

    private AnalysisFrameSample LatestAnalysisFrame => _analysisFrameCount == 0
        ? default
        : _analysisFrames[(_analysisFrameIndex - 1 + AnalysisFrameCapacity) % AnalysisFrameCapacity];

    private void ResetAnalysisFrames()
    {
        _analysisFrameCount = 0;
        _analysisFrameIndex = 0;
        // 跨过一整轮容量且保持 serial % 容量 == 0，下一次采样会从槽位 0 开始，
        // 迟到回读的旧 GPU 结果也不会误写进新记录
        _analysisSerial = (_analysisSerial / AnalysisFrameCapacity + 1) * AnalysisFrameCapacity;
        _analysisSelectedSerial = 0;
        _analysisLive = default;
        Array.Clear(_analysisFrames);
    }

    /// <summary>
    /// 暂停或继续录制，暂停时保留当前帧和已有历史，不清空
    /// </summary>
    private void SetAnalysisPaused(bool paused)
    {
        _analysisPaused = paused;
        if (paused)
        {
            _analysisFollowLatest = false;
            if (_analysisFrameCount > 0) _analysisSelectedSerial = LatestAnalysisFrame.Serial;
        }
        else
        {
            _analysisFollowLatest = true;
            _analysisSelectedSerial = 0;
        }
    }

    /// <summary>
    /// 选中并保留某一帧，与 Unity 点击时间轴后停在所选帧的行为一致
    /// </summary>
    private void SelectAnalysisFrame(long serial)
    {
        _analysisSelectedSerial = serial;
        _analysisFollowLatest = false;
        _analysisPaused = true;
    }

    private void SelectLatestAnalysisFrame()
    {
        _analysisFollowLatest = true;
        _analysisSelectedSerial = 0;
    }

    /// <summary>
    /// 取得当前要展示的帧：跟随最新或按选中序号查找，序号已被覆盖时退回最新
    /// </summary>
    private bool TryGetAnalysisFrame(out AnalysisFrameSample sample)
    {
        sample = default;
        if (_analysisFrameCount == 0) return false;
        if (_analysisFollowLatest || _analysisSelectedSerial <= 0)
        {
            sample = LatestAnalysisFrame;
            return true;
        }

        for (var offset = 0; offset < _analysisFrameCount; offset++)
        {
            var index = (_analysisFrameIndex - _analysisFrameCount + offset + AnalysisFrameCapacity * 2) % AnalysisFrameCapacity;
            if (_analysisFrames[index].Serial != _analysisSelectedSerial) continue;
            sample = _analysisFrames[index];
            return true;
        }

        sample = LatestAnalysisFrame;
        return true;
    }

    private void DrawAnalysisWindows()
    {
        if (_showVoxelMeasurements) DrawVoxelMeasurements();
        if (_showPerformanceAnalyzer) DrawPerformanceAnalyzer();
    }

    private void DrawVoxelMeasurements()
    {
        var unit = ImGui.GetFontSize();
        ImGui.SetNextWindowPos(ImGui.GetIO().DisplaySize * .5F, ImGuiCond.FirstUseEver, new Vector2(.5F, .5F));
        ImGui.SetNextWindowSize(new Vector2(unit * 35F, unit * 18F), ImGuiCond.FirstUseEver);
        if (BeginToolWindow(UiText.Get("体素度量"), ImGuiWindowFlags.None, () => _showVoxelMeasurements = false))
        {
            DrawExtraMeasurements();
        }
        ImGui.End();
    }

    private void DrawPerformanceAnalyzer()
    {
        var unit = ImGui.GetFontSize();
        if (_applyPreset && _layoutPreset == LayoutPreset.Analysis) ImGui.SetNextWindowFocus();
        ImGui.SetNextWindowPos(ImGui.GetIO().DisplaySize * .5F, ImGuiCond.FirstUseEver, new Vector2(.5F, .5F));
        ImGui.SetNextWindowSize(new Vector2(unit * 50F, unit * 40F), ImGuiCond.FirstUseEver);
        if (BeginToolWindow(UiText.Get("性能分析器"), ImGuiWindowFlags.None, () => _showPerformanceAnalyzer = false))
        {
            DrawExtraPerformance();
        }
        ImGui.End();
    }

    private void DrawExtraMeasurements()
    {
        if (_project is null) ImGui.TextDisabled(UiText.Get("打开项目后显示当前工作世界的统计"));
        else
        {
            _measurementRefreshSeconds += ImGui.GetIO().DeltaTime;
            if (!ReferenceEquals(_measuredWorld, _world) || _measurementRefreshSeconds >= 1F)
            {
                _measuredWorld = _world;
                _measuredVoxels = _world.OccupiedVoxelCount;
                _measuredChunks = _world.LoadedChunkCount;
                _measurementRefreshSeconds = 0;
            }

            ImGui.SeparatorText(UiText.Get("当前加载的工作世界"));
            ImGui.Text(UiText.Format($"占用体素  {_measuredVoxels:N0}"));
            ImGui.Text(UiText.Format($"非空区块  {_measuredChunks:N0}"));
            ImGui.Text(UiText.Format($"场景视口工作集  {_scenePipeline?.SyncTotalCells ?? 0:N0}"));
            ImGui.Text(UiText.Format($"渲染视口工作集  {_pipeline?.SyncTotalCells ?? 0:N0}"));
            ImGui.TextWrapped(UiText.Get("体素数统计当前加载并合并的工作世界，包含隐藏内容；重叠位置按一个格子计算。它不是项目目录下所有资产的体素总和。工作集是渲染数据，可能经过合并或过滤，不能等同于体素数。"));
        }
    }

    private void DrawExtraPerformance()
    {
        var unit = ImGui.GetFontSize();

        var recording = !_analysisPaused;
        if (recording) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.72F, 0.18F, 0.18F, 1F));
        if (ImGui.Button(recording ? UiText.Get("录制中") : UiText.Get("已暂停"))) SetAnalysisPaused(recording);
        if (recording) ImGui.PopStyleColor();

        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("清空"))) ResetAnalysisFrames();

        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("最新帧"))) SelectLatestAnalysisFrame();

        ImGui.SameLine();
        ImGui.TextDisabled(recording
            ? UiText.Format($"录制中 {_analysisFrameCount}/{AnalysisFrameCapacity}")
            : UiText.Format($"已暂停 {_analysisFrameCount}/{AnalysisFrameCapacity}"));
        if (!_analysisFollowLatest && _analysisFrameCount > 0)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(UiText.Format($"· 已选第 {_analysisSelectedSerial} 帧"));
        }

        if (_analysisFrameCount > 0)
        {
            DrawAnalysisFrameChart(unit);
            DrawAnalysisSelectedFrame(unit);
            DrawAnalysisStatistics();
        }
        else
        {
            ImGui.SeparatorText(UiText.Get("帧记录"));
            ImGui.TextDisabled(UiText.Get("打开项目并保持本窗口可见即开始采样；暂停只停止记录，不会清空已有帧。"));
        }

        ImGui.SeparatorText(UiText.Get("进程内存与垃圾回收"));
        ImGui.Text(UiText.Format($"工作集  {ToMiB(_analysisWorkingSet):0.0} MiB   私有内存  {ToMiB(_analysisPrivateBytes):0.0} MiB"));
        ImGui.Text(UiText.Format($"托管堆  {ToMiB(_analysisManagedBytes):0.0} MiB   托管分配  {ToMiB(_analysisAllocatedPerSecond):0.00} MiB/s"));
        ImGui.Text(UiText.Format($"GC 次数  0代 {_analysisGen0:N0}  ·  1代 {_analysisGen1:N0}  ·  2代 {_analysisGen2:N0}"));

        ImGui.SeparatorText(UiText.Get("视口最近一次资源更新（CPU）"));
        DrawAnalysisPipeline(UiText.Get("场景"), _scenePipeline);
        DrawAnalysisPipeline(UiText.Get("渲染"), _pipeline);
        ImGui.TextDisabled(UiText.Get("显存数字为体素和 BVH 缓冲容量，不代表总显存；时间戳只覆盖 Compute 提交，不包含呈现等待。"));
    }

    /// <summary>
    /// 绘制最近 240 帧的堆叠柱状图，点击任意柱选择该帧
    /// </summary>
    private void DrawAnalysisFrameChart(float unit)
    {
        var width = Math.Max(1F, ImGui.GetContentRegionAvail().X);
        var height = unit * 6F;
        var origin = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var offset = _analysisFrameCount == AnalysisFrameCapacity ? _analysisFrameIndex : 0;
        var maxMs = 1F;
        for (var index = 0; index < _analysisFrameCount; index++)
        {
            var sample = _analysisFrames[(offset + index) % AnalysisFrameCapacity];
            maxMs = Math.Max(maxMs, sample.CallbackMs);
        }

        var scaleMs = Math.Max(1F, MathF.Ceiling(maxMs / 5F) * 5F);
        var barWidth = width / _analysisFrameCount;
        var selectedIndex = -1;
        for (var index = 0; index < _analysisFrameCount; index++)
        {
            var sample = _analysisFrames[(offset + index) % AnalysisFrameCapacity];
            if (!_analysisFollowLatest && sample.Serial == _analysisSelectedSerial) selectedIndex = index;
            var x0 = origin.X + index * barWidth;
            var x1 = origin.X + (index + 1) * barWidth;
            var y = origin.Y + height;
            var update = Math.Max(0F, sample.UpdateMs);
            var uiRest = Math.Max(0F, sample.CenterMs > 0F ? sample.UiMs - sample.CenterMs : sample.UiMs);
            var centerRest = Math.Max(0F, sample.CenterMs - sample.ViewportCpuMs);
            var imGui = Math.Max(0F, sample.ImGuiRenderMs);
            var present = Math.Max(0F, sample.PresentMs);
            var other = Math.Max(0F, sample.CallbackMs - update - sample.UiMs - imGui - present);

            DrawAnalysisSegment(draw, x0, x1, ref y, other, scaleMs, height, 0xff8a8a8a);
            DrawAnalysisSegment(draw, x0, x1, ref y, present, scaleMs, height, 0xff6586dd);
            DrawAnalysisSegment(draw, x0, x1, ref y, imGui, scaleMs, height, 0xff8e7cc3);
            DrawAnalysisSegment(draw, x0, x1, ref y, centerRest, scaleMs, height, 0xffd08c33);
            DrawAnalysisSegment(draw, x0, x1, ref y, sample.ViewportCpuMs, scaleMs, height, 0xff35c8b0);
            DrawAnalysisSegment(draw, x0, x1, ref y, uiRest, scaleMs, height, 0xff55ad70);
            DrawAnalysisSegment(draw, x0, x1, ref y, update, scaleMs, height, 0xff7f93a8);

            if (sample.GpuValid)
            {
                // GPU 时间戳与 CPU 回调不是同一条时间线，只画一条顶部标记避免看起来像堆叠
                var gpuY = origin.Y + height - Math.Min(1F, sample.GpuMs / scaleMs) * height;
                draw.AddLine(new Vector2(x0, gpuY), new Vector2(Math.Max(x0 + 1F, x1 - 0.35F), gpuY), 0xffe0d060, 1F);
            }
        }

        if (selectedIndex >= 0)
        {
            var x0 = origin.X + selectedIndex * barWidth;
            var x1 = origin.X + (selectedIndex + 1) * barWidth;
            draw.AddRect(new Vector2(x0, origin.Y), new Vector2(x1, origin.Y + height), 0xffffffff, 0F, ImDrawFlags.None, 1F);
        }

        draw.AddRect(new Vector2(origin.X, origin.Y), new Vector2(origin.X + width, origin.Y + height), 0xff3a4250);
        var scaleText = $"{scaleMs:0} ms";
        draw.AddText(new Vector2(origin.X + width - ImGui.CalcTextSize(scaleText).X - 4F, origin.Y + 2F), 0xffc8c8c8, scaleText);
        ImGui.InvisibleButton("##性能帧柱状图", new Vector2(width, height));
        if (ImGui.IsItemClicked())
        {
            var index = Math.Clamp((int)((ImGui.GetIO().MousePos.X - origin.X) / barWidth), 0, _analysisFrameCount - 1);
            SelectAnalysisFrame(_analysisFrames[(offset + index) % AnalysisFrameCapacity].Serial);
        }
    }

    /// <summary>
    /// 从底部向上堆叠一段耗时柱，避免在每帧循环里创建闭包
    /// </summary>
    private static void DrawAnalysisSegment(ImDrawListPtr draw, float x0, float x1, ref float y,
        float milliseconds, float scaleMs, float height, uint color)
    {
        var segmentHeight = Math.Max(0F, milliseconds) / scaleMs * height;
        if (segmentHeight <= 0F) return;
        draw.AddRectFilled(new Vector2(x0, y - segmentHeight),
            new Vector2(Math.Max(x0 + 1F, x1 - 0.35F), y), color);
        y -= segmentHeight;
    }

    /// <summary>
    /// 显示选中帧的逐层耗时表
    /// </summary>
    private void DrawAnalysisSelectedFrame(float unit)
    {
        if (!TryGetAnalysisFrame(out var sample)) return;
        var total = Math.Max(sample.CallbackMs, 0.0001F);
        var recentGpu = _pipeline?.LastGpuFrameMs ?? 0D;
        var recentGpuAge = _pipeline?.LastGpuSampleAgeMs ?? 0D;
        ImGui.SeparatorText(UiText.Format($"第 {sample.Serial} 帧"));
        ImGui.TextDisabled(UiText.Format($"帧间隔 {sample.IntervalMs:0.00} ms  ·  ") +
            UiText.Format($"界面回调 {sample.CallbackMs:0.00} ms  ·  ") +
            (sample.GpuValid
                ? UiText.Format($"GPU 计算 {sample.GpuMs:0.00} ms")
                : recentGpu > 0D
                    ? UiText.Format($"GPU 最近样本 {recentGpu:0.00} ms（年龄 {recentGpuAge:0} ms，本帧等待回读）")
                    : UiText.Get("GPU 计算 等待回读或不可用")));
        if (!string.IsNullOrEmpty(sample.ProjectName) || !string.IsNullOrEmpty(sample.CameraText))
        {
            ImGui.TextDisabled(UiText.Format($"工程 {sample.ProjectName}  ·  相机 {sample.CameraText}"));
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV |
                                      ImGuiTableFlags.SizingStretchProp;
        if (!ImGui.BeginTable("##分析阶段", 4, flags)) return;
        ImGui.TableSetupColumn(UiText.Get("阶段"), ImGuiTableColumnFlags.WidthStretch, 2.2F);
        ImGui.TableSetupColumn(UiText.Get("毫秒"), ImGuiTableColumnFlags.WidthStretch, 0.7F);
        ImGui.TableSetupColumn(UiText.Get("占回调"), ImGuiTableColumnFlags.WidthStretch, 0.7F);
        ImGui.TableSetupColumn(UiText.Get("说明"), ImGuiTableColumnFlags.WidthStretch, 2.2F);
        ImGui.TableHeadersRow();

        void Row(string name, float milliseconds, string note, bool showPercent = true)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(milliseconds >= 0F ? $"{milliseconds:0.00}" : "-");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(showPercent && milliseconds >= 0F ? $"{milliseconds / total * 100F:0.0}%" : "-");
            ImGui.TableNextColumn();
            if (note.Length > 0) ImGui.TextDisabled(note);
        }

        Row(UiText.Get("帧间隔"), sample.IntervalMs, UiText.Get("墙钟，含垂直同步与调度等待"), showPercent: false);
        Row(UiText.Get("编辑器帧回调"), sample.CallbackMs, UiText.Get("本次采样覆盖的完整编辑器帧"));
        Row(UiText.Get("  更新与输入"), sample.UpdateMs, UiText.Get("控制器更新"));
        Row(UiText.Get("  界面绘制"), sample.UiMs, UiText.Get("所有 ImGui 窗口与视口提交"));
        Row(UiText.Get("    菜单与停靠"), sample.MenuDockMs, string.Empty);
        Row(UiText.Get("    层级"), sample.HierarchyMs, string.Empty);
        Row(UiText.Get("    中央视口"), sample.CenterMs, sample.ViewportRendered
            ? $"{sample.ViewportWidth}×{sample.ViewportHeight}，{(sample.PathTracing ? UiText.Get("路径追踪") : UiText.Get("实时"))}"
            : UiText.Get("本帧未提交 GPU 视口"));
        Row(UiText.Get("      GPU 队列提交"), sample.ViewportRendered ? sample.ViewportCpuMs : -1F,
            sample.ViewportRendered
                ? UiText.Format($"{sample.ViewportSubmits} 次提交，{sample.ViewportDispatches} 次派发，栅栏等待 {sample.ViewportFenceWaitMs:0.00} ms")
                : UiText.Get("CPU 录制与提交，不包含 GPU 执行"));
        Row(UiText.Get("      其余视口界面"), sample.ViewportRendered ? Math.Max(0F, sample.CenterMs - sample.ViewportCpuMs) : sample.CenterMs,
            UiText.Get("相机输入、叠加层与图像绘制"));
        Row(UiText.Get("    检查器与渲染配置"), sample.InspectorMs, string.Empty);
        Row(UiText.Get("    其他面板"), sample.OtherPanelsMs, UiText.Get("资产、生成器、插件、环境、动画等"));
        Row(UiText.Get("    弹窗与对话框"), sample.DialogsMs, UiText.Get("设置、指南、欢迎页与确认框"));
        Row(UiText.Get("  ImGui 合成"), sample.ImGuiRenderMs, UiText.Get("顶点缓冲上传与绘制命令录制"));
        Row(UiText.Get("  Vulkan 呈现"), sample.PresentMs, UiText.Get("交换链图像获取、录制、提交与呈现"));
        Row(UiText.Get("    获取交换链图像"), sample.PresentAcquireMs, UiText.Get("可能等待垂直同步"));
        Row(UiText.Get("    帧栅栏等待"), sample.PresentFenceWaitMs, UiText.Get("等待上一帧命令完成"));
        Row(UiText.Get("    命令录制"), sample.PresentRecordMs, UiText.Get("含 ImGui 绘制列表"));
        Row(UiText.Get("    队列提交"), sample.PresentSubmitMs, string.Empty);
        Row(UiText.Get("    呈现"), sample.PresentQueueMs, UiText.Get("不等待下一帧垂直同步"));
        Row(UiText.Get("  未归类"), Math.Max(0F, sample.CallbackMs - sample.UpdateMs - sample.UiMs -
            sample.ImGuiRenderMs - sample.PresentMs), UiText.Get("回调内的其他固定开销"));
        Row(UiText.Get("GPU 场景计算"), sample.GpuValid ? sample.GpuMs : -1F,
            sample.GpuValid
                ? UiText.Format($"Vulkan 时间戳，样本#{sample.GpuSampleSequence}，异步回读")
                : recentGpu > 0D
                    ? UiText.Format($"本帧尚未回读，最近样本 {recentGpu:0.00} ms（年龄 {recentGpuAge:0} ms）")
                    : UiText.Get("不可用或尚未回读"));
        Row(UiText.Get("  路径采样"), sample.GpuValid ? sample.GpuSamplingMs : -1F,
            sample.GpuValid ? UiText.Get("求交、弹射与直接光，不含收尾") : UiText.Get("不可用或尚未回读"));
        Row(UiText.Get("  收尾通道"), sample.GpuValid ? sample.GpuFinishMs : -1F,
            sample.GpuValid ? UiText.Get("降噪、Bloom、描边与 FXAA") : UiText.Get("不可用或尚未回读"));

        ImGui.EndTable();

        ImGui.TextDisabled(UiText.Format($"窗口逻辑帧 #{sample.PresentWindowFrame}（记录时滞后 {Math.Max(0, sample.PresentWindowAgeFrames)} 帧）") +
            (sample.ViewportRendered
                ? UiText.Format($"  ·  视口派发 {sample.ViewportDispatches} 次，工作组 {sample.ViewportWorkgroups:N0}，条带 {sample.PathRoundNextStrip}/{sample.PathRoundTotalStrips}（高度 {sample.PathRoundStripHeight}，每像素样本 {sample.PathRoundSamplesPerPixel}）")
                : string.Empty));
        if (sample.ViewportRendered)
        {
            ImGui.TextDisabled(UiText.Format($"同步原因 {sample.ViewportSyncReason}（版本 {sample.ViewportSyncSourceVersion}，格数变化 {sample.ViewportSyncCellDelta}，{sample.ViewportSyncBranch}）") +
                UiText.Format($"  ·  历史清图 {sample.HistoryClearCount} 交换 {sample.HistorySwapCount}  ·  保存 {sample.SaveMs:0.00} ms"));
        }

        var scene = _scenePipeline;
        var render = _pipeline;
        if (scene is not null || render is not null)
        {
            ImGui.TextDisabled(UiText.Get("最近一次工作集同步（不一定是本帧）："));
            if (scene is not null)
                ImGui.Text(UiText.Format($"场景  构建 {scene.SyncWorksetBuildMs:0.00}  BVH {scene.SyncBvhBuildMs:0.00}  ") +
                    UiText.Format($"打包 {scene.SyncPackMs:0.00}  上传 {scene.SyncUploadMs:0.00} ms  ") +
                    UiText.Format($"原因 {scene.LastSyncReason}（版本 {scene.LastSyncSourceVersion}，格数变化 {scene.LastSyncCellDelta}，{scene.LastSyncBranch}）"));
            if (render is not null)
                ImGui.Text(UiText.Format($"渲染  构建 {render.SyncWorksetBuildMs:0.00}  BVH {render.SyncBvhBuildMs:0.00}  ") +
                    UiText.Format($"打包 {render.SyncPackMs:0.00}  上传 {render.SyncUploadMs:0.00} ms  ") +
                    UiText.Format($"原因 {render.LastSyncReason}（版本 {render.LastSyncSourceVersion}，格数变化 {render.LastSyncCellDelta}，{render.LastSyncBranch}）"));
        }
    }

    /// <summary>
    /// 统计当前帧窗口的均值、峰值与 P95，帮助判断偶发卡顿
    /// </summary>
    private void DrawAnalysisStatistics()
    {
        var count = _analysisFrameCount;
        if (count == 0) return;
        var intervalSum = 0F;
        var callbackSum = 0F;
        var callbackMax = 0F;
        var gpuSum = 0D;
        var gpuMax = 0F;
        var gpuSamplingSum = 0D;
        var gpuFinishSum = 0D;
        var gpuCount = 0;
        var slowFrames = 0;
        var slow50Frames = 0;
        var slow100Frames = 0;
        var buffer = _analysisStatBuffer;
        var offset = count == AnalysisFrameCapacity ? _analysisFrameIndex : 0;
        for (var index = 0; index < count; index++)
        {
            var sample = _analysisFrames[(offset + index) % AnalysisFrameCapacity];
            intervalSum += Math.Max(0F, sample.IntervalMs);
            callbackSum += Math.Max(0F, sample.CallbackMs);
            callbackMax = Math.Max(callbackMax, sample.CallbackMs);
            if (sample.IntervalMs > 33.34F) slowFrames++;
            if (sample.IntervalMs >= 50F) slow50Frames++;
            if (sample.IntervalMs >= 100F) slow100Frames++;
            if (sample.GpuValid)
            {
                gpuSum += sample.GpuMs;
                gpuMax = Math.Max(gpuMax, sample.GpuMs);
                gpuSamplingSum += sample.GpuSamplingMs;
                gpuFinishSum += sample.GpuFinishMs;
                gpuCount++;
            }

            buffer[index] = sample.CallbackMs;
        }

        Array.Sort(buffer, 0, count);
        var p95Index = Math.Clamp((int)MathF.Ceiling(count * 0.95F) - 1, 0, count - 1);
        var averageInterval = intervalSum / count;
        var latest = LatestAnalysisFrame;
        ImGui.SeparatorText(UiText.Get("统计"));
        ImGui.Text(UiText.Format($"样本 {count} 帧  ·  覆盖 {intervalSum / 1000F:0.0} s  ·  平均 {(averageInterval > 0F ? 1000F / averageInterval : 0F):0.0} FPS"));
        ImGui.Text(UiText.Format($"界面回调  平均 {callbackSum / count:0.00} ms  ·  P95 {buffer[p95Index]:0.00} ms  ·  峰值 {callbackMax:0.00} ms"));
        ImGui.Text(gpuCount > 0
            ? UiText.Format($"GPU 计算  平均 {gpuSum / gpuCount:0.00} ms  ·  峰值 {gpuMax:0.00} ms  ·  {gpuCount}/{count} 帧有效")
            : UiText.Get("GPU 计算  暂无有效时间戳"));
        if (gpuCount > 0)
            ImGui.Text(UiText.Format($"  ├ 采样  平均 {gpuSamplingSum / gpuCount:0.00} ms  ·  收尾  平均 {gpuFinishSum / gpuCount:0.00} ms"));
        var sampleAge = _pipeline?.LastGpuSampleAgeMs ?? _scenePipeline?.LastGpuSampleAgeMs ?? 0D;
        if (sampleAge > 0D)
            ImGui.TextDisabled(UiText.Format($"最近GPU样本年龄 {sampleAge:0} ms（静止帧不产生新样本时会持续增长）"));

        ImGui.TextDisabled(UiText.Format($"超过 33.3 ms 的帧 {slowFrames} 帧  ·  超过 50 ms {slow50Frames} 帧  ·  超过 100 ms {slow100Frames} 帧  ·  最近一帧 {latest.CallbackMs:0.00} ms"));
    }

    private static double ToMiB(double bytes) => bytes / (1024D * 1024D);

    private static void DrawAnalysisPipeline(string name, VulkanVoxelRenderPipeline? pipeline)
    {
        if (pipeline is null)
        {
            ImGui.TextDisabled(UiText.Format($"{name}：尚无管线数据"));
            return;
        }
        var capacity = pipeline.GpuBufferCapacity;
        ImGui.Text(UiText.Format($"{name}：工作集 {pipeline.SyncTotalCells:N0}  派发 {pipeline.LastDispatchCount:N0}  ") +
            UiText.Format($"提交 {pipeline.SubmitCount:N0}  栅栏等待 {pipeline.FenceWaitTotalMs:0.00} ms"));
        ImGui.Text(UiText.Format($"构建 {pipeline.SyncWorksetBuildMs:0.00}  BVH {pipeline.SyncBvhBuildMs:0.00}  ") +
            UiText.Format($"打包 {pipeline.SyncPackMs:0.00}  上传 {pipeline.SyncUploadMs:0.00} ms"));
        var timing = pipeline.WorksetBuildTiming;
        if (timing.TotalMs > 0D)
        {
            ImGui.TextDisabled(UiText.Format($"  构建分解 快照 {timing.SnapshotMs:0.00} 收集 {timing.CollectMs:0.00} ") +
                UiText.Format($"排序 {timing.SortMs:0.00} 剔除 {timing.CullMs:0.00} 构盒 {timing.MergeMs:0.00} 汇总 {timing.GatherMs:0.00} ms"));
        }
        ImGui.Text(UiText.Format($"发光面 {pipeline.EmissiveFaceCount:N0}  光源树节点 {pipeline.EmissiveTreeNodeCount:N0}  ") +
            UiText.Format($"索引同步 {pipeline.EmissiveSyncMilliseconds:0.00} ms"));
        ImGui.Text(UiText.Format($"GPU 时间戳  {(pipeline.GpuTimingSupported ? UiText.Get("可用") : UiText.Get("不可用"))}  ") +
            UiText.Format($"最近样本 #{pipeline.LastGpuSampleSequence} 年龄 {pipeline.LastGpuSampleAgeMs:0} ms，") +
            UiText.Format($"耗时 {pipeline.LastGpuFrameMs:0.00} ms（采样 {pipeline.LastGpuSamplingMs:0.00} + 收尾 {pipeline.LastGpuFinishMs:0.00}）"));
        ImGui.Text(UiText.Format($"同步 原因 {pipeline.LastSyncReason}  版本 {pipeline.LastSyncSourceVersion}  ") +
            UiText.Format($"格数变化 {pipeline.LastSyncCellDelta}  分支 {pipeline.LastSyncBranch}  等待计算空闲 {pipeline.WaitForComputeIdleTotalMs:0.0} ms/{pipeline.WaitForComputeIdleCount} 次"));
        ImGui.Text(UiText.Format($"硬件加速结构 最新 {pipeline.HardwareAccelerationBuildMs:0.00} ms") +
            UiText.Format($"（等待 {pipeline.HardwareAccelerationBuildIdleMs:0.00}，几何 {pipeline.HardwareAccelerationBuildGeometryMs:0.00}，") +
            UiText.Format($"BLAS {pipeline.HardwareAccelerationBuildBlasMs:0.00}，TLAS {pipeline.HardwareAccelerationBuildTlasMs:0.00}，格数 {pipeline.HardwareAccelerationBuildCells:N0}）"));
        ImGui.Text(UiText.Format($"路径条带 {pipeline.PathRoundNextStrip}/{pipeline.PathRoundTotalStrips}（高 {pipeline.PathRoundStripHeight}，每像素样本 {pipeline.PathRoundSamplesPerPixel}）") +
            UiText.Format($"  完成轮 {pipeline.PathRoundCompletedCount}  提交横条 {pipeline.PathStripSubmittedCount}"));
        ImGui.Text(UiText.Format($"实时历史 清图 {pipeline.RealtimeHistoryClearCount}  交换 {pipeline.RealtimeHistorySwapCount}  交换等待 {pipeline.RealtimeHistorySwapWaitCount}") +
            UiText.Format($"  保存 {pipeline.LastSaveKind} 最近 {pipeline.LastSaveMs:0.00} ms（回读 {pipeline.LastSaveReadbackMs:0.00} ms）"));
        ImGui.Text(UiText.Format($"体素/BVH 缓冲容量 {ToMiB(capacity.VoxelBytes + (double)capacity.BvhBytes):0.0} MiB"));
    }
}

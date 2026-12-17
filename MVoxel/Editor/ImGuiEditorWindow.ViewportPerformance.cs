using ImGuiNET;
using MVoxel.Editor.Rendering.Vulkan;

namespace MVoxel.Editor;

/// <summary>
/// 场景窗口与渲染窗口的帧开销采样，日志用于在用户机器上定位视口卡顿来源
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    private readonly ViewportPerformanceLog _sceneViewportPerformance = new(UiText.Get("场景窗口"));
    private readonly ViewportPerformanceLog _renderViewportPerformance = new("渲染窗口");
    // 视口采样发生在绘制过程中，本帧的 UI / ImGui 耗时要到帧尾才测出，
    // 所以这里缓存上一帧的结果，避免汇总里永远是 0
    private double _lastFrameUiMs;
    private double _lastFrameImGuiMs;

    /// <summary>
    /// 记录一次 GPU 视口帧的提交、等待与同步开销
    /// </summary>
    /// <param name="log">对应视口的采样器</param>
    /// <param name="pipeline">当前视口管线</param>
    /// <param name="cpuMs">本帧提交与录制占用的 CPU 毫秒</param>
    /// <param name="submitsBefore">本帧开始前的提交累计次数</param>
    /// <param name="fenceBefore">本帧开始前的栅栏等待累计毫秒</param>
    /// <param name="allocatedBytesBefore">本帧开始前的线程分配字节数</param>
    /// <param name="width">输出宽度</param>
    /// <param name="height">输出高度</param>
    private void RecordViewportFrame(ViewportPerformanceLog log, VulkanVoxelRenderPipeline pipeline,
        double cpuMs, long submitsBefore, double fenceBefore, long allocatedBytesBefore, int width, int height)
    {
        var allocatedKb = (GC.GetAllocatedBytesForCurrentThread() - allocatedBytesBefore) / 1024.0;
        var gpuProfiling = pipeline.GpuProfilingEnabled;
        var window = _vulkan;
        // 只读取轻量场景相机，不在每帧解析渲染相机对象，避免给采样本身增加开销
        var camera = GetSceneCamera();
        // 视口记录发生在窗口提交之前，窗口分项耗时要标明属于哪一逻辑帧，不能当成本帧呈现
        var windowFrameSequence = window?.LastWindowMetricsFrame ?? 0;
        // 视口属于即将提交的下一逻辑帧，因此上一窗口帧的耗时相对当前视口至少滞后一帧
        var windowMetricsAge = window is { LastWindowMetricsFrame: > 0 }
            ? (int)Math.Max(1, window.FrameSequence - window.LastWindowMetricsFrame + 1)
            : -1;
        // 归因来自管线最近一次提交：等待已提交计算完成、硬件阴影加速结构重建，
        // 再补上交换链的采集与呈现等待，便于判断卡在 CPU、GPU 还是呈现
        var attribution = new ViewportPerformanceLog.FrameAttribution(
            pipeline.LastComputeIdleWaitMs, pipeline.LastShadowAccelerationBuildMs,
            pipeline.HardwareShadowsActive, pipeline.SoftwareBvhVariantName,
            window?.LastPresentMs ?? 0, window?.LastAcquireMs ?? 0,
            window?.LastRecordMs ?? 0, window?.LastSubmitMs ?? 0,
            _lastFrameUiMs, _lastFrameImGuiMs,
            pipeline.DeviceName,
            pipeline.WorksetBuildTiming.TotalMs, pipeline.SyncBvhBuildMs,
            pipeline.SyncPackMs, pipeline.SyncUploadMs,
            pipeline.EditRegionPrimaryActive,
            windowFrameSequence, windowMetricsAge,
            // 只有已经回读成功的样本才算新测量；仅发起请求还未回读时不能当成本帧新样本
            gpuProfiling ? pipeline.LastTakenGpuSampleSequence : 0,
            gpuProfiling ? pipeline.LastGpuSampleAgeMs : 0,
            gpuProfiling ? pipeline.LastGpuSampleFrame : 0,
            pipeline.DispatchFrameSequence,
            pipeline.HardwareAccelerationBuildIdleMs,
            pipeline.HardwareAccelerationBuildGeometryMs,
            pipeline.HardwareAccelerationBuildBlasMs,
            pipeline.HardwareAccelerationBuildTlasMs,
            pipeline.HardwareAccelerationBuildCells,
            pipeline.PathRoundNextStrip, pipeline.PathRoundTotalStrips,
            pipeline.PathRoundStripHeight, pipeline.PathRoundSamplesPerPixel,
            pipeline.PathRoundOpen,
            pipeline.RealtimeHistoryClearCount, pipeline.RealtimeHistorySwapCount,
            pipeline.PathRoundCompletedCount, pipeline.PathStripSubmittedCount,
            pipeline.LastSaveMs, pipeline.LastSaveKind,
            pipeline.LastSyncReason, pipeline.LastSyncSourceVersion,
            pipeline.LastSyncCellDelta, pipeline.LastSyncBranch,
            pipeline.LastUploadWaitMs, pipeline.WaitForComputeIdleTotalMs,
            window?.LastFrameFenceWaitMs ?? 0,
            pipeline.LastWorkgroupCount,
            pipeline.HardwareShadowsActive ? UiText.Get("硬件 Ray Query") : UiText.Format($"软件 BVH（{pipeline.SoftwareBvhVariantName}）"),
            pipeline.RayFallbackReason,
            _project?.Manifest.Name ?? string.Empty,
            camera.Position.X, camera.Position.Y, camera.Position.Z,
            camera.Target.X, camera.Target.Y, camera.Target.Z,
            window?.IsDeviceLost == true, _gpuRenderingDisabled,
            pipeline.WorksetBuildTiming.SnapshotMs, pipeline.WorksetBuildTiming.CollectMs,
            pipeline.WorksetBuildTiming.SortMs, pipeline.WorksetBuildTiming.CullMs,
            pipeline.WorksetBuildTiming.MergeMs, pipeline.WorksetBuildTiming.GatherMs);
        log.Record(ImGui.GetIO().DeltaTime * 1000.0, cpuMs, pipeline.SubmitCount - submitsBefore,
            pipeline.FenceWaitTotalMs - fenceBefore, pipeline.SyncCompletedCount, pipeline.SyncTotalMs,
            pipeline.LastDispatchCount, width, height, pipeline.SyncTotalCells,
            gpuProfiling ? pipeline.LastGpuFrameMs : 0,
            gpuProfiling ? pipeline.LastGpuSamplingMs : 0,
            gpuProfiling ? pipeline.LastGpuFinishMs : 0,
            pipeline.AccumulatedSamples,
            allocatedKb, attribution);
    }
}

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using MVoxel.Core;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;

namespace MVoxel.Editor.Rendering.Vulkan;

/// <summary>
/// 渲染诊断使用的运行环境、低频采样配置与设备等待统计
/// </summary>
/// <remarks>
/// 只记录可观测数据，不参与渲染决策，也不改变画质、后端选择与兼容策略
/// 设备级等待按原因累计，长等待或低频时输出日志，避免诊断本身造成新的卡顿
/// </remarks>
internal static class RenderEnvironmentDiagnostics
{
    private const string GpuTimingIntervalVariable = "MVOXEL_GPU_TIMING_INTERVAL_MS";
    private const int DefaultGpuTimingLowFrequencyMs = 250;
    private const int MaximumGpuTimingLowFrequencyMs = 5000;
    private const double SlowDeviceWaitMs = 5.0;

    private static readonly object DeviceWaitGate = new();
    private static long _deviceWaitCount;
    private static double _deviceWaitTotalMs;
    private static double _deviceWaitMaxMs;
    private static string _deviceWaitLastSource = string.Empty;
    private static string _deviceWaitLastReason = string.Empty;
    private static double _deviceWaitLastMs;
    private static long _deviceWaitLogAtMs;

    static RenderEnvironmentDiagnostics()
    {
        GpuTimingLowFrequencyMs = ReadGpuTimingLowFrequencyMs();
    }

    /// <summary>
    /// 分析器关闭时GPU时间戳的低频采样间隔毫秒；0表示按旧路径逐帧采样
    /// </summary>
    /// <remarks>
    /// 可用环境变量MVOXEL_GPU_TIMING_INTERVAL_MS覆盖，设为0回退逐帧采样以便对比基线
    /// </remarks>
    internal static int GpuTimingLowFrequencyMs { get; }

    /// <summary>
    /// 设备级等待统计快照
    /// </summary>
    internal readonly record struct DeviceWaitSnapshot(
        long Count,
        double TotalMs,
        double MaxMs,
        string LastSource,
        string LastReason,
        double LastMs);

    /// <summary>
    /// 读取低频采样间隔环境变量
    /// </summary>
    /// <returns>合法的采样间隔毫秒；未配置时返回默认值</returns>
    private static int ReadGpuTimingLowFrequencyMs()
    {
        var text = Environment.GetEnvironmentVariable(GpuTimingIntervalVariable);
        if (!int.TryParse(text, out var value) || value < 0) return DefaultGpuTimingLowFrequencyMs;
        return Math.Min(value, MaximumGpuTimingLowFrequencyMs);
    }

    /// <summary>
    /// 输出一次启动环境摘要，标注首次或后续启动与缓存命中情况
    /// </summary>
    /// <param name="window">编辑器主窗口</param>
    /// <param name="context">完成设备创建的Vulkan窗口上下文</param>
    internal static void LogStartupEnvironment(GameWindow window, VulkanWindowContext context)
    {
        var version = DescribeApplicationVersion();
        MVoxelLog.Info($"启动环境：程序版本 {version}，.NET {RuntimeInformation.FrameworkDescription}，" +
            UiText.Format($"操作系统 {RuntimeInformation.OSDescription}，进程架构 {RuntimeInformation.ProcessArchitecture}，") +
            UiText.Format($"便携模式={AppPaths.IsPortable}"));
        LogDisplayAndWindow(window, context);
        MVoxelLog.Info($"Vulkan实际设备：{context.DeviceName}，厂商 {DescribeVendor(context.DeviceVendorId)}" +
            UiText.Format($"（0x{context.DeviceVendorId:X4}），设备 0x{context.DeviceIdValue:X4}，类型 {context.DeviceTypeText}，") +
            UiText.Format($"Vulkan API {context.ApiVersionText}，驱动版本 {context.DriverVersionText}，") +
            UiText.Format($"驱动名称 {context.DriverName}（{context.DriverIdText}），驱动信息 {context.DriverInfo}，") +
            UiText.Format($"本地显存 {context.DeviceLocalMemoryBytes / (1024L * 1024L)} MB，混合显卡：{context.HybridGraphicsSummary}"));
        MVoxelLog.Info($"硬件查询与启用：加速结构={context.SupportsAccelerationStructure}，" +
            UiText.Format($"光追管线={context.SupportsRayTracingPipeline}，RayQuery={context.SupportsRayQueryCapability}，") +
            UiText.Format($"缓冲设备地址={context.SupportsBufferDeviceAddress}，延迟主机操作={context.SupportsDeferredHostOperations}；") +
            UiText.Format($"实际启用 硬件光追设备={context.HardwareRayTracingEnabled}，硬件光追管线={context.HardwarePipelineEnabled}，") +
            UiText.Format($"硬件RayQuery={context.SupportsHardwareRayQuery}，强制Compute={VulkanWindowContext.ForceComputePath}，") +
            UiText.Format($"RadeonVII兼容例外={context.IsRadeonVII}，回退原因={DescribeFallback(context)}"));
        var startupKind = context.PipelineCacheExisted || context.ShaderCacheFileCount > 0 ? UiText.Get("后续启动") : UiText.Get("首次启动");
        MVoxelLog.Info($"缓存与启动：{startupKind}，管线缓存{DescribePipelineCache(context)}，" +
            UiText.Format($"SPIR-V缓存文件 {context.ShaderCacheFileCount} 个，着色器缓存目录 {AppPaths.ShaderCacheDirectory}"));
    }

    /// <summary>
    /// 读取并输出显示器刷新率、DPI与窗口物理像素
    /// </summary>
    /// <param name="window">编辑器主窗口</param>
    /// <param name="context">Vulkan窗口上下文</param>
    private static void LogDisplayAndWindow(GameWindow window, VulkanWindowContext context)
    {
        string refreshText = UiText.Get("未知");
        string monitorText = UiText.Get("未知");
        string resolutionText = UiText.Get("未知");
        try
        {
            MonitorInfo monitor = Monitors.GetMonitorFromWindow(window);
            monitorText = string.IsNullOrWhiteSpace(monitor.Name) ? UiText.Get("未命名") : monitor.Name;
            VideoMode mode = monitor.CurrentVideoMode;
            resolutionText = $"{mode.Width}x{mode.Height}";
            refreshText = mode.RefreshRate > 0 ? $"{mode.RefreshRate}Hz" : UiText.Get("未知");
        }
        catch (Exception exception)
        {
            MVoxelLog.Warn($"读取显示器信息失败：{exception.Message}");
        }

        float scaleX = 0F, scaleY = 0F;
        float dpiX = 0F, dpiY = 0F;
        var hasScale = window.TryGetCurrentMonitorScale(out scaleX, out scaleY);
        var hasDpi = window.TryGetCurrentMonitorDpi(out dpiX, out dpiY);
        var client = window.ClientSize;
        var framebuffer = window.FramebufferSize;
        var extent = context.Extent;
        MVoxelLog.Info($"显示与窗口：显示器 {monitorText}，分辨率 {resolutionText}，刷新率 {refreshText}，" +
            UiText.Format($"DPI缩放 {(hasScale ? $"{scaleX:0.00}x{scaleY:0.00}" : UiText.Get("未知"))}，") +
            $"DPI {(hasDpi ? $"{dpiX:0}x{dpiY:0}" : UiText.Get("未知"))}，" +
            UiText.Format($"窗口逻辑 {client.X}x{client.Y}，窗口物理 {framebuffer.X}x{framebuffer.Y}，") +
            UiText.Format($"交换链 {extent.Width}x{extent.Height}"));
    }

    /// <summary>
    /// 描述应用程序集版本
    /// </summary>
    /// <returns>版本号文本</returns>
    private static string DescribeApplicationVersion()
    {
        var assembly = typeof(RenderEnvironmentDiagnostics).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = assembly.GetName().Version?.ToString() ?? UiText.Get("未知");
        if (!string.IsNullOrWhiteSpace(informational)) return UiText.Format($"{informational}（程序集 {version}）");
        return version;
    }

    /// <summary>
    /// 输出设备厂商名称
    /// </summary>
    /// <param name="vendorId">Vulkan厂商编号</param>
    /// <returns>厂商名称</returns>
    private static string DescribeVendor(uint vendorId) => vendorId switch
    {
        0x1002 => "AMD",
        0x10DE => "NVIDIA",
        0x8086 => "Intel",
        0x13B5 => "ARM",
        0x5143 => "Qualcomm",
        0x1010 => "Imagination",
        _ => UiText.Get("未知厂商"),
    };

    /// <summary>
    /// 描述设备创建阶段是否回退或受限
    /// </summary>
    /// <param name="context">Vulkan窗口上下文</param>
    /// <returns>回退原因文本</returns>
    private static string DescribeFallback(VulkanWindowContext context)
    {
        if (!string.IsNullOrEmpty(context.HardwareFeatureFallbackReason)) return context.HardwareFeatureFallbackReason;
        return context.HardwareRayTracingEnabled ? UiText.Get("无") : UiText.Get("未启用硬件光追特性");
    }

    /// <summary>
    /// 描述管线缓存命中的启动状态
    /// </summary>
    /// <param name="context">Vulkan窗口上下文</param>
    /// <returns>缓存状态文本</returns>
    private static string DescribePipelineCache(VulkanWindowContext context)
    {
        if (context.PipelineCacheDeviceMismatch) return UiText.Get("不匹配当前设备，已按空缓存启动");
        if (context.PipelineCacheLoadedFromDisk) return UiText.Format($"命中（{context.PipelineCacheInitialBytes / 1024} KB）");
        if (context.PipelineCacheExisted) return UiText.Get("读取或创建失败，已按空缓存启动");
        return UiText.Get("未命中（首次创建）");
    }

    /// <summary>
    /// 开始一次设备级等待计时
    /// </summary>
    /// <returns>起始时间戳</returns>
    internal static long BeginDeviceWaitIdle() => Stopwatch.GetTimestamp();

    /// <summary>
    /// 结束设备级等待计时并累计统计
    /// </summary>
    /// <param name="source">发起等待的组件</param>
    /// <param name="reason">等待原因</param>
    /// <param name="mark">开始时间戳</param>
    /// <param name="alwaysLog">是否总是输出本次等待</param>
    internal static void EndDeviceWaitIdle(string source, string reason, long mark, bool alwaysLog = false)
    {
        var milliseconds = Stopwatch.GetElapsedTime(mark).TotalMilliseconds;
        var now = Environment.TickCount64;
        long count;
        double totalMs;
        double maxMs;
        bool log;
        lock (DeviceWaitGate)
        {
            _deviceWaitCount++;
            _deviceWaitTotalMs += milliseconds;
            if (milliseconds > _deviceWaitMaxMs) _deviceWaitMaxMs = milliseconds;
            _deviceWaitLastSource = source;
            _deviceWaitLastReason = reason;
            _deviceWaitLastMs = milliseconds;
            count = _deviceWaitCount;
            totalMs = _deviceWaitTotalMs;
            maxMs = _deviceWaitMaxMs;
            log = alwaysLog || milliseconds >= SlowDeviceWaitMs || now - _deviceWaitLogAtMs >= 1000;
            if (log) _deviceWaitLogAtMs = now;
        }

        if (!log) return;
        MVoxelLog.Info($"设备空闲等待｜{source}：{reason}，本次 {milliseconds:0.0}ms，" +
            UiText.Format($"累计 {count} 次 {totalMs:0.0}ms，峰值 {maxMs:0.0}ms"));
    }

    /// <summary>
    /// 读取设备级等待统计快照
    /// </summary>
    /// <returns>累计次数、总耗时、峰值与最近一次等待</returns>
    internal static DeviceWaitSnapshot SnapshotDeviceWaitIdle()
    {
        lock (DeviceWaitGate)
        {
            return new DeviceWaitSnapshot(_deviceWaitCount, _deviceWaitTotalMs, _deviceWaitMaxMs,
                _deviceWaitLastSource, _deviceWaitLastReason, _deviceWaitLastMs);
        }
    }
}

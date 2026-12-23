using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Rendering;
using Silk.NET.Vulkan;

namespace MVoxel.Editor;

/// <summary>估算单次导出需要的工作集。驱动预算随系统负载变化，只作提示。</summary>
internal readonly record struct FilmBudget(long EstimatedMiB, long? AvailableMiB, long TemporalRamMiB, int LimitMiB)
{
    internal const int MaximumMiB = 1_048_576;
    internal bool OverLimit => LimitMiB > 0 && EstimatedMiB > LimitMiB;
    internal bool LowMemory => AvailableMiB is long free && free < EstimatedMiB;

    internal static FilmBudget Estimate(FilmSettings film, RenderSettings settings, int width, int height,
        int voxelCount, long? availableMiB)
    {
        const long mib = 1024 * 1024;
        static long RoundUp(long bytes) => (bytes + mib - 1) / mib;
        var pixels = (long)width * height;
        var oidn = settings.VideoOidn && settings.OidnBlend > 0;
        var gpuFilter = oidn && settings.OidnBackend != OidnBackend.Cpu;
        var shutter = film.Shutter > 0;
        var pathTracing = settings.PathTracingEnabled || settings.VideoOidn ||
            film.Grade is { OverrideFocus: true, ApertureRadius: > 0 };
        var history = shutter || (oidn && settings.VideoTemporal && settings.VideoHistoryWeight > 0);
        // 与离线渲染器一致，给固定资源、体素和 BVH 留余量。五张 Vulkan 图像合计 44 字节/像素。
        // 读回缓冲可以位于共享内存，按峰值保守计入。硬编预留八张 NV12，GPU OIDN 另有原地 RGB 和滤波工作区。
        var staging = history ? 16 : pathTracing ? 8 : 4;
        var encoder = string.Equals(film.Encoder, "Software", StringComparison.OrdinalIgnoreCase) ? 0 : 12;
        var bytes = 192 * mib + 96L * Math.Max(0, voxelCount) + pixels * (44 + staging + encoder);
        if (gpuFilter) bytes += 256 * mib + 12 * pixels;
        // 相邻两帧各有 RGB、引导图和物体索引，另计快门输出。它们是托管内存，不挤占独立显存额度。
        var temporalBytes = history ? pixels * (2 * (12 + 16 + 4) + (shutter ? 12 : 0)) : 0;
        return new FilmBudget(RoundUp(bytes), availableMiB, RoundUp(temporalBytes), film.BudgetMiB);
    }

    internal static unsafe long? ReadAvailableMiB(VulkanWindowContext context)
    {
        PhysicalDeviceMemoryBudgetPropertiesEXT budget = new() { SType = StructureType.PhysicalDeviceMemoryBudgetPropertiesExt };
        PhysicalDeviceMemoryProperties2 info = new() { SType = StructureType.PhysicalDeviceMemoryProperties2, PNext = &budget };
        context.Api.GetPhysicalDeviceMemoryProperties2(context.PhysicalDevice, &info);
        long? free = null;
        for (int i = 0; i < info.MemoryProperties.MemoryHeapCount; i++)
        {
            if ((info.MemoryProperties.MemoryHeaps[i].Flags & MemoryHeapFlags.DeviceLocalBit) == 0 ||
                budget.HeapBudget[i] == 0) continue;
            var bytes = (long)budget.HeapBudget[i] - (long)budget.HeapUsage[i];
            free = Math.Max(free ?? 0, bytes / (1024 * 1024));
        }
        return free;
    }
}

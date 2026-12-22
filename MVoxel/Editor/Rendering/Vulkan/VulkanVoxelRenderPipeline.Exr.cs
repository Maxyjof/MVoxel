using System.Diagnostics;
using MVoxel.Core;
using MVoxel.Rendering;

namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    // EXR 直接使用线性累积与配套的导引图。未完成的一轮可能有部分行还停留在上一批。
    internal bool SaveDisplayExr(string path, float[]? denoised = null)
    {
        LastSaveKind = "EXR";
        var watch = Stopwatch.StartNew();
        if (_context is null || _context.IsDeviceLost || _api is not { } api || _editingView ||
            !_accumulationInitialized || _pathRoundOpen || AccumulatedSamples < 1 ||
            _lastParameters is not { } snapshot || snapshot[VoxelRenderParameters.ModePath] < .5F ||
            _accumulationImage.Handle == 0 || !_guideInitialized || _guideImage.Handle == 0)
            throw new InvalidOperationException("EXR requires a complete path tracing pass.");

        int width = checked((int)_outputWidth), height = checked((int)_outputHeight);
        var accumulation = ReadAccumulation(static pixels => pixels.ToArray());
        var guide = _oidnHistory is { } history && ReferenceEquals(history.Rgb, denoised)
            ? history.Guide : ReadTemporalGuide(api);
        LastSaveReadbackMs = watch.Elapsed.TotalMilliseconds;

        // 先用同目录独立文件完成原子写入与校验，再以不覆盖方式提交，避免排队期间的文件名冲突。
        var temp = AtomicFile.BeginTemporary(path);
        try
        {
            AtomicFile.WriteStream(temp, output =>
                ExrEncoder.Write(output, width, height, accumulation, guide, denoised));
            File.Move(temp, path);
        }
        finally { AtomicFile.DiscardTemporary(temp); }
        LastSaveMs = watch.Elapsed.TotalMilliseconds;
        return true;
    }
}

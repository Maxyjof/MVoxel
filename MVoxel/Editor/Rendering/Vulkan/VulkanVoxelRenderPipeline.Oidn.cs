using MVoxel.Rendering;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    private string? _lastOfflineOidnFallback;

    /// <summary>离线线性降噪。PNG 需要再次做显示后处理，EXR 直接保存浮点结果。</summary>
    internal float[] DenoiseOfflineOidn(int targetSamples, string? temporalGroup = null, string? camera = null,
        bool updateDisplay = true, OidnBackend backend = OidnBackend.Auto)
    {
        if (_context is null || _context.IsDeviceLost || _api is not { } api || _editingView ||
            !_accumulationInitialized || _pathRoundOpen || targetSamples < 1 || AccumulatedSamples != targetSamples ||
            _lastParameters is not { } snapshot || snapshot[VoxelRenderParameters.ModePath] < 0.5F ||
            _outputWidth == 0 || _outputHeight == 0 || _accumulationView.Handle == 0 || _postPipeline.Handle == 0)
            throw new InvalidOperationException("OIDN requires a complete path-traced image.");

        int width = checked((int)_outputWidth), height = checked((int)_outputHeight);
        var previous = _oidnHistory;
        ResetOidnHistory();
        bool temporal = !string.IsNullOrWhiteSpace(temporalGroup) && !string.IsNullOrWhiteSpace(camera);
        if (!temporal || previous is null || previous.Group != temporalGroup || previous.Camera != camera ||
            previous.Width != width || previous.Height != height)
            previous = null;
        var source = ReadLinearHdr();
        var rgb = Filter(source, width, height, 1F, backend, out var actual, out var fallback);
        if (fallback != null && fallback != _lastOfflineOidnFallback)
            MVoxel.Core.MVoxelLog.Warn($"OIDN {backend} → {actual}: {fallback}");
        _lastOfflineOidnFallback = fallback;

        TemporalFrame? current = null;
        if (temporal)
        {
            // 复用已送入 OIDN 的源数组作为混合输出，邻域始终取未混合的当前帧。
            current = new TemporalFrame(temporalGroup!, camera!, width, height,
                TemporalProjection.From(snapshot, height), ReadTemporalGuide(api), rgb, Backend: actual);
            if (previous is not null && previous.Backend == actual && current.Projection.Accepts(previous.Projection))
            {
                current.Resolve(previous, source);
                rgb = source;
                current = current with { Rgb = rgb };
            }
        }

        if (!updateDisplay)
        {
            _oidnHistory = current;
            return rgb;
        }

        ShowDenoisedExport(rgb);
        _oidnHistory = current;
        return rgb;
    }

    private static long _nextOidnGeneration;
    internal long OidnGeneration { get; private set; } = Interlocked.Increment(ref _nextOidnGeneration);
    private bool _oidnPreviewReady;
    private float[]? _oidnDisplayParameters;
    private OidnOutput? _oidnRaw, _oidnFiltered;
    internal nint OidnRawTextureId => _oidnPreviewReady ? _oidnRaw!.Texture : 0;
    internal nint OidnPreviewTextureId => _oidnPreviewReady ? _oidnFiltered!.Texture : 0;
    internal bool CanBeginPreviewDenoise => !_disposed && !_editingView && _context is { IsDeviceLost: false } &&
        _imguiRenderer != null && _accumulationInitialized && !_displayRefreshPending && !_pathRoundOpen &&
        AccumulatedSamples > 0 && _postPipeline.Handle != 0 && _lastParameters is { } snapshot &&
        snapshot[VoxelRenderParameters.ModePath] > .5F;

    private void InvalidateOidnPreview()
    {
        OidnGeneration = Interlocked.Increment(ref _nextOidnGeneration);
        _oidnDisplayParameters = null;
        _oidnPreviewReady = false;
    }

    // 原图和滤波图来自同一完整轮。后台计算时允许正常采样，不能重新从正在写入的累积图取原图。
    internal sealed record OidnPreview(float[] Raw, float[] Denoised, long Generation, int Samples, float[] Parameters,
        OidnBackend Actual, string? Fallback);

    internal Task<OidnPreview> BeginPreviewDenoise(float blend, OidnBackend backend)
    {
        if (!CanBeginPreviewDenoise) throw new InvalidOperationException("OIDN requires a complete path-traced image.");
        int width = checked((int)_outputWidth), height = checked((int)_outputHeight);
        var generation = OidnGeneration;
        var samples = AccumulatedSamples;
        var snapshot = (float[])(_oidnDisplayParameters ?? _lastParameters!).Clone();
        var source = ReadLinearHdr();
        return Task.Run(() =>
        {
            var rgb = Filter(source, width, height, blend, backend, out var actual, out var fallback);
            return new OidnPreview(source, rgb, generation, samples, snapshot, actual, fallback);
        });
    }

    internal sealed record OidnExport(float[] Rgb, OidnBackend Actual, string? Fallback, bool TemporalUsed)
    {
        internal TemporalFrame? NextFrame { get; init; }
        internal bool MotionBlurUsed { get; init; }
    }

    // Vulkan 读回由渲染线程完成，后台只持有数组和不可变参数，不接触设备或批次状态。
    internal Task<OidnExport> BeginExportDenoise(int targetSamples, float blend, OidnBackend backend,
        OidnVideoHistory? history, string? camera, int frameIndex, float temporalWeight,
        float shutter = 0, VideoMotionScene? motionScene = null)
    {
        if (!_accumulationInitialized || _pathRoundOpen || targetSamples < 1 || AccumulatedSamples != targetSamples ||
            _api is not { } api || _lastParameters is not { } snapshot || snapshot[VoxelRenderParameters.ModePath] < .5F)
            throw new InvalidOperationException("OIDN requires a complete path-traced image.");
        if (!float.IsFinite(temporalWeight) || temporalWeight < 0 || temporalWeight > 1)
            throw new ArgumentOutOfRangeException(nameof(temporalWeight));
        if (!float.IsFinite(shutter) || shutter < 0 || shutter > 360)
            throw new ArgumentOutOfRangeException(nameof(shutter));
        int width = checked((int)_outputWidth), height = checked((int)_outputHeight);
        var previous = history?.Take(camera, frameIndex, width, height);
        bool temporal = history != null && frameIndex >= 0 && !string.IsNullOrWhiteSpace(camera) &&
            (shutter > 0 || temporalWeight > 0 && blend > 0);
        var source = ReadLinearHdr();
        var guide = temporal ? ReadTemporalGuide(api) : null;
        var projection = temporal ? TemporalProjection.From(snapshot, height) : default;
        return Task.Run(() =>
        {
            var rgb = Filter(source, width, height, blend, backend, out var actual, out var fallback);
            if (guide == null) return new OidnExport(rgb, actual, fallback, false);

            var current = new TemporalFrame(string.Empty, camera!, width, height, projection, guide, rgb, frameIndex, actual)
            {
                Surface = motionScene?.Identify(width, height, projection, guide)
            };
            var display = rgb;
            bool used = false, blurred = false;
            if (previous != null && actual == previous.Backend && projection.Accepts(previous.Projection, zoom: true))
            {
                var vectors = new MotionField(current, previous);
                if (temporalWeight > 0 && blend > 0)
                {
                    used = current.Resolve(previous, source, temporalWeight * blend, vectors);
                    current = current with { Rgb = source };
                    display = source;
                }
                if (shutter > 0)
                {
                    // 未启用 OIDN 时 Filter 原样返回 source，不能原地执行邻域滤波。
                    var scratch = !ReferenceEquals(display, rgb) ? rgb :
                        !ReferenceEquals(display, source) ? source : new float[display.Length];
                    blurred = vectors.Blur(display, scratch, shutter);
                    display = scratch;
                }
            }
            return new OidnExport(display, actual, fallback, used) { NextFrame = current, MotionBlurUsed = blurred };
        });
    }

    private static float[] Filter(float[] source, int width, int height, float blend, OidnBackend backend,
        out OidnBackend actual, out string? fallback)
    {
        if (!float.IsFinite(blend) || blend < 0F || blend > 1F) throw new ArgumentOutOfRangeException(nameof(blend));
        if (blend == 0F)
        {
            actual = OidnBackend.Auto;
            fallback = null;
            return source;
        }
        var result = OidnDenoiser.Denoise(source, width, height, backend, out actual, out fallback);
        if (result.Length != source.Length) throw new InvalidDataException("Unexpected OIDN output size.");
        if (blend < 1F)
            for (var i = 0; i < result.Length; i++) result[i] = float.Lerp(source[i], result[i], blend);
        return result;
    }

    // 两个独立的显示目标按输出尺寸复用，切换比较或继续采样都不改写正常视口。
    private sealed class OidnOutput
    {
        internal Image Image;
        internal DeviceMemory Memory;
        internal ImageView View;
        internal nint Texture;
        internal bool Readable;
    }

    private OidnOutput CreateOidnOutput(Vk api)
    {
        ImageCreateInfo info = new()
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(_outputWidth, _outputHeight, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        OidnOutput? output = new();
        try
        {
            Check(api.CreateImage(_device, in info, null, out var image), "Create OIDN preview");
            output.Image = image;
            api.GetImageMemoryRequirements(_device, image, out var requirements);
            output.Memory = AllocateMemory(requirements, MemoryPropertyFlags.DeviceLocalBit);
            Check(api.BindImageMemory(_device, image, output.Memory, 0), "Bind OIDN preview");
            output.View = CreateImageView(image, info.Format);
            output.Texture = _imguiRenderer!.RegisterExternalTexture(output.View);
            return output;
        }
        catch
        {
            ReleaseOidnOutput(api, ref output);
            throw;
        }
    }

    private void ReleaseOidnOutput(Vk api, ref OidnOutput? output)
    {
        if (output == null) return;
        if (output.Texture != 0) _imguiRenderer?.UnregisterTexture(output.Texture);
        if (output.View.Handle != 0) api.DestroyImageView(_device, output.View, null);
        if (output.Image.Handle != 0) api.DestroyImage(_device, output.Image, null);
        if (output.Memory.Handle != 0) api.FreeMemory(_device, output.Memory, null);
        output = null;
    }

    internal bool ShowDenoisedPreview(OidnPreview result)
    {
        if (_disposed || _context is not { IsDeviceLost: false } || _api is not { } api ||
            result.Generation != OidnGeneration || result.Samples > AccumulatedSamples) return false;
        // 后台滤波期间可能又发出了采样提交，先等环形参数槽和描述符不再被读取。
        WaitForComputeIdle();
        _oidnPreviewReady = false;
        _oidnRaw ??= CreateOidnOutput(api);
        _oidnFiltered ??= CreateOidnOutput(api);
        UploadOidnDisplay(result.Raw, result.Parameters, _oidnRaw);
        UploadOidnDisplay(result.Denoised, result.Parameters, _oidnFiltered);
        _oidnPreviewReady = true;
        return true;
    }

    internal void ShowDenoisedExport(float[] rgb) => UploadOidnDisplay(rgb, _lastParameters, null);

    private void UploadOidnDisplay(float[] rgb, float[]? snapshot, OidnOutput? output)
    {
        if (_api is not { } api || snapshot == null ||
            rgb.LongLength != (long)_outputWidth * _outputHeight * 3)
            throw new InvalidOperationException("Invalid OIDN export target.");
        var size = checked((ulong)_outputWidth * _outputHeight * 8);
        var (staging, memory) = CreateBuffer(size, BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        try
        {
            void* mapped = null;
            Check(api.MapMemory(_device, memory, 0, size, 0, &mapped), "Map OIDN output");
            try
            {
                var pixels = new Span<Half>(mapped, checked((int)(_outputWidth * _outputHeight * 4)));
                for (int src = 0, dst = 0; src < rgb.Length; src += 3, dst += 4)
                {
                    pixels[dst] = ToHdr(rgb[src]);
                    pixels[dst + 1] = ToHdr(rgb[src + 1]);
                    pixels[dst + 2] = ToHdr(rgb[src + 2]);
                    pixels[dst + 3] = (Half)0F;
                }
            }
            finally { api.UnmapMemory(_device, memory); }

            DisplayOidnResult(api, staging, snapshot, output);
        }
        finally
        {
            api.DestroyBuffer(_device, staging, null);
            api.FreeMemory(_device, memory, null);
        }

        static Half ToHdr(float value) => float.IsFinite(value)
            ? (Half)Math.Clamp(value, 0F, (float)Half.MaxValue)
            : throw new InvalidDataException("OIDN returned a non-finite color.");
    }

    private void DisplayOidnResult(Vk api, VkBuffer staging, float[] snapshot, OidnOutput? output)
    {
        ImageCreateInfo info = new()
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R16G16B16A16Sfloat,
            Extent = new Extent3D(_outputWidth, _outputHeight, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.TransferDstBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        Image image = default;
        DeviceMemory memory = default;
        ImageView view = default;
        Check(api.CreateImage(_device, &info, null, &image), "Create OIDN HDR image");
        try
        {
            MemoryRequirements requirements;
            api.GetImageMemoryRequirements(_device, image, &requirements);
            memory = AllocateMemory(requirements, MemoryPropertyFlags.DeviceLocalBit);
            Check(api.BindImageMemory(_device, image, memory, 0), "Bind OIDN HDR image");
            view = CreateImageView(image, info.Format);
            RenderOidnDisplayPass(api, staging, image, view, snapshot, output);
        }
        finally
        {
            if (view.Handle != 0) api.DestroyImageView(_device, view, null);
            api.DestroyImage(_device, image, null);
            if (memory.Handle != 0) api.FreeMemory(_device, memory, null);
        }
    }

    private void RenderOidnDisplayPass(Vk api, VkBuffer staging, Image image, ImageView view, float[] snapshot, OidnOutput? output)
    {
        // 调用者已等待采样提交。只替换空闲槽位的输入和输出，栅栏完成后恢复。
        const int slot = 0;
        var set = _ringSets[slot];
        var parameters = (float[])snapshot.Clone();
        parameters[VoxelRenderParameters.DenoiseEnabled] = 0F;
        parameters[VoxelRenderParameters.DisplayPass] = 1F;
        UploadParameters(slot, parameters);
        BindImage(4, view);
        if (output != null) BindImage(2, output.View);
        try
        {
            _context!.ExecuteImmediate(command =>
            {
                ImageMemoryBarrier barrier = new()
                {
                    SType = StructureType.ImageMemoryBarrier,
                    OldLayout = ImageLayout.Undefined,
                    NewLayout = ImageLayout.TransferDstOptimal,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = image,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                    DstAccessMask = AccessFlags.TransferWriteBit
                };
                api.CmdPipelineBarrier(command, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit,
                    0, 0, null, 0, null, 1, in barrier);
                BufferImageCopy copy = new()
                {
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageExtent = new Extent3D(_outputWidth, _outputHeight, 1)
                };
                api.CmdCopyBufferToImage(command, staging, image, ImageLayout.TransferDstOptimal, 1, in copy);
                barrier.OldLayout = ImageLayout.TransferDstOptimal;
                barrier.NewLayout = ImageLayout.General;
                barrier.SrcAccessMask = AccessFlags.TransferWriteBit;
                barrier.DstAccessMask = AccessFlags.ShaderReadBit;
                api.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
                    0, 0, null, 0, null, 1, in barrier);
                RecordDisplayPass(api, command, set, (int)_outputWidth, (int)_outputHeight, output);
            });
            if (_context.IsDeviceLost) throw new InvalidOperationException("Vulkan device lost during OIDN upload.");
        }
        finally
        {
            BindImage(4, _accumulationView);
            if (output != null) BindImage(2, _outputView);
        }

        void BindImage(uint binding, ImageView target)
        {
            DescriptorImageInfo input = new(default, target, ImageLayout.General);
            WriteDescriptorSet write = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = binding,
                DescriptorType = DescriptorType.StorageImage,
                DescriptorCount = 1,
                PImageInfo = &input
            };
            api.UpdateDescriptorSets(_device, 1, &write, 0, null);
        }
    }
}

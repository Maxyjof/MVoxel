using MVoxel.Rendering;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    /// <summary>离线线性降噪。PNG 需要再次做显示后处理，EXR 直接保存浮点结果。</summary>
    internal float[] DenoiseOfflineOidn(int targetSamples, string? temporalGroup = null, string? camera = null,
        bool updateDisplay = true)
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
        var rgb = OidnDenoiser.Denoise(source, width, height);
        if (rgb.Length != checked(width * height * 3))
            throw new InvalidDataException("Unexpected OIDN output size.");

        TemporalFrame? current = null;
        if (temporal)
        {
            // 复用已送入 OIDN 的源数组作为混合输出，邻域始终取未混合的当前帧。
            current = new TemporalFrame(temporalGroup!, camera!, width, height,
                TemporalProjection.From(snapshot, height), ReadTemporalGuide(api), rgb);
            if (previous is not null && current.Projection.Accepts(previous.Projection))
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

    // 只有 CPU 滤波在工作线程运行。导出管线在结果返回前保留原始累积与辅助通道。
    internal Task<float[]> BeginExportDenoise(int targetSamples)
    {
        if (!_accumulationInitialized || _pathRoundOpen || AccumulatedSamples != targetSamples)
            throw new InvalidOperationException("OIDN requires a complete path-traced image.");
        int width = checked((int)_outputWidth), height = checked((int)_outputHeight);
        var source = ReadLinearHdr();
        return Task.Run(() => OidnDenoiser.Denoise(source, width, height));
    }

    internal void ShowDenoisedExport(float[] rgb)
    {
        if (_api is not { } api || _lastParameters is not { } snapshot ||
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

            DisplayOidnResult(api, staging, snapshot);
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

    private void DisplayOidnResult(Vk api, VkBuffer staging, float[] snapshot)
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
            RenderOidnDisplayPass(api, staging, image, view, snapshot);
        }
        finally
        {
            if (view.Handle != 0) api.DestroyImageView(_device, view, null);
            api.DestroyImage(_device, image, null);
            if (memory.Handle != 0) api.FreeMemory(_device, memory, null);
        }
    }

    private void RenderOidnDisplayPass(Vk api, VkBuffer staging, Image image, ImageView view, float[] snapshot)
    {
        // ReadLinearHdr 的同队列立即提交已等完所有采样和预览提交，离线管线没有并行录制。
        // 只替换一个已空闲槽位的 binding 4，立即提交栅栏完成后恢复，再释放临时图。
        const int slot = 0;
        var set = _ringSets[slot];
        var parameters = (float[])snapshot.Clone();
        parameters[VoxelRenderParameters.DenoiseEnabled] = 0F;
        parameters[VoxelRenderParameters.DisplayPass] = 1F;
        UploadParameters(slot, parameters);
        BindHdr(view);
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
                RecordDisplayPass(api, command, set, (int)_outputWidth, (int)_outputHeight);
            });
            if (_context.IsDeviceLost) throw new InvalidOperationException("Vulkan device lost during OIDN upload.");
        }
        finally { BindHdr(_accumulationView); }

        void BindHdr(ImageView target)
        {
            DescriptorImageInfo input = new(default, target, ImageLayout.General);
            WriteDescriptorSet write = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = set,
                DstBinding = 4,
                DescriptorType = DescriptorType.StorageImage,
                DescriptorCount = 1,
                PImageInfo = &input
            };
            api.UpdateDescriptorSets(_device, 1, &write, 0, null);
        }
    }
}

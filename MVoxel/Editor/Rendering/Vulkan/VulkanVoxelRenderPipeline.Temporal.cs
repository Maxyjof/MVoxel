using System.Numerics;
using System.Runtime.InteropServices;
using MVoxel.Rendering;
using Silk.NET.Vulkan;

namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    // 每个离线工程批次各自持有管线，历史不写盘。ResetAccumulation 仅重置当前镜头的光追。
    private TemporalFrame? _oidnHistory;
    internal void ResetOidnHistory() => _oidnHistory = null;

    // 视频帧可与其他批次交错排队。每个批次只保留自己的上一张成功完成的输出帧。
    // 仅渲染线程取出和提交，后台线程只读已取出的快照，取消/重试不会写坏后续历史。
    internal sealed class OidnVideoHistory
    {
        private TemporalFrame? _previous;
        internal void Clear() => _previous = null;
        internal void Accept(OidnExport result) => _previous = result.NextFrame;

        internal TemporalFrame? Take(string? camera, int frameIndex, int width, int height)
        {
            var previous = _previous;
            Clear();
            return previous is not null && frameIndex > 0 && previous.FrameIndex == frameIndex - 1 &&
                previous.Camera == camera && previous.Width == width && previous.Height == height
                ? previous : null;
        }
    }

    private Vector4[] ReadTemporalGuide(Vk api)
    {
        if (!_guideInitialized || _guideImage.Handle == 0)
            throw new InvalidOperationException("Temporal denoising requires the path tracing guide.");
        var count = checked((int)(_outputWidth * _outputHeight));
        ulong bytes = (ulong)count * 16;
        var (buffer, memory) = CreateBuffer(bytes, BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        try
        {
            _context!.ExecuteImmediate(command =>
            {
                ImageMemoryBarrier barrier = new()
                {
                    SType = StructureType.ImageMemoryBarrier,
                    OldLayout = ImageLayout.General,
                    NewLayout = ImageLayout.General,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = _guideImage,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                    SrcAccessMask = AccessFlags.ShaderWriteBit,
                    DstAccessMask = AccessFlags.TransferReadBit
                };
                api.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit,
                    0, 0, null, 0, null, 1, in barrier);
                BufferImageCopy copy = new()
                {
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageExtent = new Extent3D(_outputWidth, _outputHeight, 1)
                };
                api.CmdCopyImageToBuffer(command, _guideImage, ImageLayout.General, buffer, 1, in copy);
                barrier.SrcAccessMask = AccessFlags.TransferReadBit;
                barrier.DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit;
                api.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
                    0, 0, null, 0, null, 1, in barrier);
            });
            if (_context.IsDeviceLost) throw new InvalidOperationException("Vulkan device lost during guide readback.");
            void* mapped = null;
            Check(api.MapMemory(_device, memory, 0, bytes, 0, &mapped), "Map temporal guide");
            try { return new ReadOnlySpan<Vector4>(mapped, count).ToArray(); }
            finally { api.UnmapMemory(_device, memory); }
        }
        finally
        {
            api.DestroyBuffer(_device, buffer, null);
            api.FreeMemory(_device, memory, null);
        }
    }

    // 与路径着色器一致，正交为固定每像素世界长度，透视为单位深度时的世界长度。
    internal readonly record struct TemporalProjection(Vector3 Origin, Vector3 Forward, Vector3 Right, Vector3 Up,
        float Fov, float PixelSize, float Aperture, float Focus)
    {
        internal static TemporalProjection From(float[] p, int height)
        {
            Vector3 Vector(int first) => new(p[first], p[first + 1], p[first + 2]);
            float fov = p[VoxelRenderParameters.FovDegrees];
            float size = fov < 0 ? -2 * fov / height : fov > 0 ?
                2 * MathF.Tan(Math.Clamp(fov, 20, 120) * MathF.PI / 360) / height :
                1 / MathF.Max(p[VoxelRenderParameters.Focal], 1);
            return new(Vector(VoxelRenderParameters.CamX), Vector(VoxelRenderParameters.ForwardX),
                Vector(VoxelRenderParameters.RightX), Vector(VoxelRenderParameters.UpX),
                fov, size, p[VoxelRenderParameters.Aperture], p[VoxelRenderParameters.FocusDistance]);
        }

        internal float Scale(float depth) => Fov < 0 ? PixelSize : PixelSize * depth;

        internal bool Accepts(TemporalProjection other) =>
            Fov == other.Fov && PixelSize == other.PixelSize && Aperture == other.Aperture &&
            (Aperture <= 0 || Focus == other.Focus) &&
            Vector3.Dot(Forward, other.Forward) >= .97F && Vector3.Dot(Up, other.Up) >= .97F;
    }

    internal sealed record TemporalFrame(string Group, string Camera, int Width, int Height,
        TemporalProjection Projection, Vector4[] Guide, float[] Rgb, int FrameIndex = -1,
        OidnBackend Backend = OidnBackend.Auto)
    {
        internal bool Resolve(TemporalFrame previous, float[] output, float temporalWeight = .6F)
        {
            var current = Projection;
            var prior = previous.Projection;
            var shift = current.Origin - prior.Origin;
            bool fixedCamera = current == prior;
            int reused = 0;
            var weightLimit = current.Aperture > 0 ? Math.Min(.25F, temporalWeight) : temporalWeight;
            var center = new Vector2((Width - 1) * .5F, (Height - 1) * .5F);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
            Parallel.For(0, Height, options, y =>
            {
                bool used = false;
                var colors = MemoryMarshal.Cast<float, Vector3>(Rgb.AsSpan());
                var target = MemoryMarshal.Cast<float, Vector3>(output.AsSpan());
                for (int x = 0; x < Width; x++)
                {
                    int index = y * Width + x;
                    var color = colors[index];
                    target[index] = color;
                    var guide = Guide[index];
                    float depth = guide.W;
                    if (!(depth > 0) || !float.IsFinite(depth)) continue;
                    // 重投影仅补偿相机运动。物体移动和遮挡变化依靠导引图、色差与邻域限幅拒绝。
                    if (shift.LengthSquared() > depth * depth * .04F) continue;
                    var pixel = new Vector2(x, y);
                    float motion = 0, z = depth;
                    if (!fixedCamera)
                    {
                        var offset = pixel - center;
                        var point = shift + current.Forward * depth +
                            (current.Right * offset.X - current.Up * offset.Y) * current.Scale(depth);
                        z = Vector3.Dot(point, prior.Forward);
                        if (!(z > 0) || !float.IsFinite(z)) continue;
                        var projected = new Vector2(Vector3.Dot(point, prior.Right), -Vector3.Dot(point, prior.Up)) / prior.Scale(z);
                        pixel = projected + center;
                        if (!(pixel.X >= 0 && pixel.Y >= 0 && pixel.X <= Width - 1 && pixel.Y <= Height - 1)) continue;
                        motion = Vector2.Distance(projected, offset) / Math.Min(Width, Height);
                        if (motion >= .1F) continue;
                    }

                    // 只混合同一表面上的历史样本。导引深度来自抖动后的首条正式射线。
                    float tolerance = Math.Clamp(prior.Scale(z) * .9F, .01F, .4F);
                    if (!previous.TrySample(pixel, z, tolerance, guide, out var history)) continue;
                    if (history == color) continue;
                    float change = Vector3.Distance(color, history) / (.03F + Math.Max(color.Length(), history.Length()));
                    if (change >= .4F) continue;

                    // 限幅只访问当前帧，防止插值将已离开画面的亮点无限保留下来。
                    Vector3 low = color, high = color;
                    for (int yy = Math.Max(y - 1, 0); yy <= Math.Min(y + 1, Height - 1); yy++)
                    for (int xx = Math.Max(x - 1, 0); xx <= Math.Min(x + 1, Width - 1); xx++)
                    {
                        var neighbor = colors[yy * Width + xx];
                        low = Vector3.Min(low, neighbor);
                        high = Vector3.Max(high, neighbor);
                    }
                    float weight = weightLimit * (1 - motion * 10) * (1 - change * 2.5F);
                    var mixed = Vector3.Lerp(color, Vector3.Clamp(history, low, high), weight);
                    target[index] = mixed;
                    used |= mixed != color;
                }
                if (used) Interlocked.Exchange(ref reused, 1);
            });
            return reused != 0;
        }

        private bool TrySample(Vector2 pixel, float z, float tolerance, Vector4 guide, out Vector3 result)
        {
            int x = (int)pixel.X, y = (int)pixel.Y;
            float dx = pixel.X - x, dy = pixel.Y - y;
            var colors = MemoryMarshal.Cast<float, Vector3>(Rgb.AsSpan());
            result = Vector3.Zero;
            float total = 0;
            for (int j = 0; j <= 1 && y + j < Height; j++)
            for (int i = 0; i <= 1 && x + i < Width; i++)
            {
                float weight = (i == 0 ? 1 - dx : dx) * (j == 0 ? 1 - dy : dy);
                if (weight <= 0) continue;
                int index = (y + j) * Width + x + i;
                var sample = Guide[index];
                if (!(sample.W > 0 && Math.Abs(sample.W - z) <= tolerance) ||
                    !Matches(guide.X, sample.X) || !Matches(guide.Y, sample.Y) || !Matches(guide.Z, sample.Z)) continue;
                result += colors[index] * weight;
                total += weight;
            }
            if (total < .5F) return false;
            result /= total;
            return true;

            // 每通道高位是 (normal+1)*1024，低八位是感知底色。按分量比较避免越过体素面或材质边界。
            static bool Matches(float a, float b) =>
                a is >= 0 and <= 524543 && b is >= 0 and <= 524543 &&
                Math.Abs(((int)a >> 8) - ((int)b >> 8)) <= 128 &&
                Math.Abs(((int)a & 255) - ((int)b & 255)) <= 16;
        }
    }
}

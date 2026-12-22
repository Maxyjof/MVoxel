using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace MVoxel.Editor.Rendering.Vulkan;

/// <summary>OpenEXR 2 单部件、无压缩扫描线。按行写入，目标流无需支持 Seek。</summary>
internal static class ExrEncoder
{
    private enum Plane { Accumulation, Albedo, Normal, Depth, Denoised }
    private readonly record struct Channel(string Name, Plane Source, int Component)
    {
        internal bool IsFloat => Source is Plane.Depth or Plane.Denoised;
    }

    // chlist 与每行数据都按通道名的字节顺序排列。累积的第四个值是亮度标准误，没有透明度含义。
    private static readonly Channel[] Channels =
    [
        new("Albedo.B", Plane.Albedo, 2), new("Albedo.G", Plane.Albedo, 1), new("Albedo.R", Plane.Albedo, 0),
        new("B", Plane.Accumulation, 2),
        new("Denoised.B", Plane.Denoised, 2), new("Denoised.G", Plane.Denoised, 1), new("Denoised.R", Plane.Denoised, 0),
        new("G", Plane.Accumulation, 1),
        new("Normal.X", Plane.Normal, 0), new("Normal.Y", Plane.Normal, 1), new("Normal.Z", Plane.Normal, 2),
        new("R", Plane.Accumulation, 0), new("StdError", Plane.Accumulation, 3), new("Z", Plane.Depth, 3)
    ];

    internal static void Write(Stream output, int width, int height, Half[] accumulation, Vector4[] guide, float[]? denoised)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("EXR requires a little-endian host.");
        if (width <= 0 || height <= 0 || guide.Length != checked(width * height) ||
            accumulation.Length != checked(guide.Length * 4) ||
            denoised != null && denoised.Length != checked(guide.Length * 3))
            throw new InvalidDataException("EXR buffers do not match the image size.");

        var channels = denoised == null ? Channels.Where(c => c.Source != Plane.Denoised).ToArray() : Channels;
        int bytes = checked(width * channels.Sum(c => c.IsFloat ? 4 : 2));
        var row = new byte[checked(8 + bytes)];
        WriteHeader(output, width, height, channels, row.Length);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(4), bytes);
        for (int y = 0; y < height; y++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(row, y);
            int begin = y * width;
            int offset = 8;
            foreach (var channel in channels)
            {
                int component = channel.Component;
                if (channel.IsFloat)
                {
                    var values = MemoryMarshal.Cast<byte, float>(row.AsSpan(offset, width * 4));
                    for (int x = 0; x < width; x++)
                        values[x] = channel.Source == Plane.Depth
                            ? guide[begin + x].W : denoised![(begin + x) * 3 + component];
                    offset += width * 4;
                    continue;
                }

                var halves = MemoryMarshal.Cast<byte, Half>(row.AsSpan(offset, width * 2));
                offset += width * 2;
                if (channel.Source == Plane.Accumulation)
                {
                    for (int x = 0; x < width; x++)
                        halves[x] = accumulation[(begin + x) * 4 + component];
                    continue;
                }

                // 与路径着色器的 primaryNormal 打包对应。未命中时保留零向量。
                for (int x = 0; x < width; x++)
                {
                    var surface = guide[begin + x];
                    int packed = (int)surface[component];
                    float perceptual = (packed & 255) / 255F;
                    halves[x] = (Half)(surface.W <= 0 ? 0 : channel.Source == Plane.Normal
                        ? (packed >> 8) / 1024F - 1F : perceptual * perceptual);
                }
            }
            output.Write(row, 0, row.Length);
        }
    }

    /// <summary>仅预览本编码器的扫描线文件。只读取预览所用行，避免为每个通道展开全尺寸浮点图。</summary>
    internal static (int Width, int Height, bool HasDenoised, byte[] Pixels, int PreviewWidth, int PreviewHeight)
        ReadPreview(string path, string layer)
    {
        using var input = File.OpenRead(path);
        try
        {
            // 先在有限前缀中定位尺寸，再逐字节核对标头、完整偏移表和文件长度。
            Span<byte> prefix = stackalloc byte[(int)Math.Min(1024, input.Length)];
            input.ReadExactly(prefix);
            ReadOnlySpan<byte> marker = "dataWindow\0box2i\0"u8;
            int window = prefix.IndexOf(marker);
            if (window < 0 || window + marker.Length + 20 > prefix.Length)
                throw new InvalidDataException("Not an MVoxel scanline EXR.");
            var bounds = prefix[(window + marker.Length + 12)..];
            int maxX = BinaryPrimitives.ReadInt32LittleEndian(bounds);
            int maxY = BinaryPrimitives.ReadInt32LittleEndian(bounds[4..]);
            if (maxX is < 0 or >= 8192 || maxY is < 0 or >= 8192)
                throw new InvalidDataException("Unsupported EXR dimensions.");
            int width = maxX + 1, height = maxY + 1;
            bool hasDenoised = prefix[..window].IndexOf("Denoised.B\0"u8) >= 0;
            var channels = hasDenoised ? Channels : Channels.Where(c => c.Source != Plane.Denoised).ToArray();
            int stride = 8 + width * channels.Sum(c => c.IsFloat ? 4 : 2);
            using var expected = new MemoryStream();
            WriteHeader(expected, width, height, channels, stride);
            var header = new byte[(int)expected.Length];
            input.Position = 0;
            input.ReadExactly(header);
            if (input.Length != header.Length + (long)stride * height ||
                !header.AsSpan().SequenceEqual(expected.GetBuffer().AsSpan(0, header.Length)))
                throw new InvalidDataException("Unsupported MVoxel EXR header or offset table.");

            var source = layer switch
            {
                "RGB" or "StdError" => Plane.Accumulation,
                "Denoised" when hasDenoised => Plane.Denoised,
                "Normal" => Plane.Normal,
                "Albedo" => Plane.Albedo,
                "Z" => Plane.Depth,
                _ => throw new InvalidDataException($"Unknown or unavailable EXR layer: {layer}")
            };
            Span<int> offsets = stackalloc int[4];
            int cursor = 8;
            foreach (var channel in channels)
            {
                if (channel.Source == source) offsets[channel.Component] = cursor;
                cursor += width * (channel.IsFloat ? 4 : 2);
            }
            double scale = Math.Min(1, 1280d / Math.Max(width, height));
            int w = Math.Max(1, (int)Math.Round(width * scale));
            int h = Math.Max(1, (int)Math.Round(height * scale));
            var pixels = new byte[w * h * 4];
            var row = new byte[stride];
            float[]? depths = source == Plane.Depth ? new float[w * h] : null;
            float near = float.MaxValue, far = 0;
            for (int y = 0; y < h; y++)
            {
                int line = (2 * y + 1) * height / (2 * h);
                input.Position = header.Length + (long)line * stride;
                input.ReadExactly(row);
                if (BinaryPrimitives.ReadInt32LittleEndian(row) != line ||
                    BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(4)) != stride - 8)
                    throw new InvalidDataException("Invalid EXR scanline.");
                for (int x = 0; x < w; x++)
                {
                    int col = (2 * x + 1) * width / (2 * w);
                    int index = y * w + x, dst = index * 4;
                    pixels[dst + 3] = 255;
                    if (depths != null)
                    {
                        float z = BinaryPrimitives.ReadSingleLittleEndian(row.AsSpan(offsets[3] + col * 4));
                        if (!float.IsFinite(z) || z <= 0) continue;
                        depths[index] = MathF.Log(1 + z);
                        near = Math.Min(near, depths[index]);
                        far = Math.Max(far, depths[index]);
                        continue;
                    }
                    if (layer == "StdError")
                    {
                        float error = (float)BinaryPrimitives.ReadHalfLittleEndian(row.AsSpan(offsets[3] + col * 2));
                        pixels[dst] = pixels[dst + 1] = pixels[dst + 2] = Tone(error * 10);
                        continue;
                    }
                    for (int c = 0; c < 3; c++)
                    {
                        float value = source == Plane.Denoised
                            ? BinaryPrimitives.ReadSingleLittleEndian(row.AsSpan(offsets[c] + col * 4))
                            : (float)BinaryPrimitives.ReadHalfLittleEndian(row.AsSpan(offsets[c] + col * 2));
                        pixels[dst + c] = source switch
                        {
                            Plane.Normal => Linear(value * .5F + .5F),
                            Plane.Albedo => Linear(MathF.Pow(Math.Max(0, value), 1F / 2.2F)),
                            _ => Tone(value)
                        };
                    }
                }
            }
            // 深度按可见距离的对数范围归一化，近白远暗；黑色留给未命中像素。
            if (depths != null)
                for (int i = 0; i < depths.Length; i++)
                {
                    if (depths[i] <= 0) continue;
                    float t = far > near ? (depths[i] - near) / (far - near) : 0;
                    pixels[4 * i] = pixels[4 * i + 1] = pixels[4 * i + 2] = Linear(1 - .9F * t);
                }
            return (width, height, hasDenoised, pixels, w, h);
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated EXR.", ex); }

        static byte Linear(float v) => float.IsFinite(v) ? (byte)(Math.Clamp(v, 0F, 1F) * 255 + .5F) : (byte)0;
        static byte Tone(float v) => v > 0 ? Linear(MathF.Pow(v / (1 + v), 1F / 2.2F)) : (byte)0;
    }

    private static void WriteHeader(Stream output, int width, int height, Channel[] channels, int blockSize)
    {
        using var header = new MemoryStream();
        using var writer = new BinaryWriter(header, Encoding.ASCII, leaveOpen: true);
        void Name(string value)
        {
            writer.Write(Encoding.ASCII.GetBytes(value));
            writer.Write((byte)0);
        }
        void Attribute(string name, string type, int size)
        {
            Name(name);
            Name(type);
            writer.Write(size);
        }

        writer.Write(20000630);
        writer.Write(2);
        Attribute("channels", "chlist", channels.Sum(c => c.Name.Length + 17) + 1);
        foreach (var channel in channels)
        {
            Name(channel.Name);
            writer.Write(channel.IsFloat ? 2 : 1);
            writer.Write(0); // pLinear 及三个保留字节
            writer.Write(1);
            writer.Write(1);
        }
        writer.Write((byte)0);
        Attribute("compression", "compression", 1);
        writer.Write((byte)0);
        foreach (var window in new[] { "dataWindow", "displayWindow" })
        {
            Attribute(window, "box2i", 16);
            writer.Write(0);
            writer.Write(0);
            writer.Write(width - 1);
            writer.Write(height - 1);
        }
        Attribute("lineOrder", "lineOrder", 1);
        writer.Write((byte)0);
        Attribute("pixelAspectRatio", "float", 4);
        writer.Write(1F);
        Attribute("screenWindowCenter", "v2f", 8);
        writer.Write(0F);
        writer.Write(0F);
        Attribute("screenWindowWidth", "float", 4);
        writer.Write(1F);
        writer.Write((byte)0);

        long first = header.Position + 8L * height;
        for (int y = 0; y < height; y++) writer.Write(first + (long)y * blockSize);
        header.WriteTo(output);
    }
}

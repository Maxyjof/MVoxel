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

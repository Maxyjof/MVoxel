using System.Numerics;
using MVoxel.Rendering;

namespace MVoxel.Editor;

/// <summary>视频镜头覆盖在光追前生效。调色在 SDR 显示变换后处理，保持降噪历史和静帧原图不变。</summary>
public sealed class FilmGrade
{
    public bool OverrideFocalLength { get; set; }
    public float FocalLength { get; set; } = 50F;
    public float SensorWidth { get; set; } = 36F;
    public bool OverrideFocus { get; set; }
    public float ApertureRadius { get; set; } = .08F;
    public float FocusDistance { get; set; } = 18F;
    public bool Enabled { get; set; }
    public float Exposure { get; set; }
    public float Contrast { get; set; } = 1F;
    public float Saturation { get; set; } = 1F;
    public float Temperature { get; set; }
    public float Tint { get; set; }
    public float Shadows { get; set; }
    public float Highlights { get; set; }
    public float Vignette { get; set; }

    internal FilmGrade Clone() => (FilmGrade)MemberwiseClone();

    internal void Normalize()
    {
        static float Limit(float value, float min, float max, float fallback = 0F) =>
            float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
        FocalLength = Limit(FocalLength, 1F, 500F, 50F);
        SensorWidth = Limit(SensorWidth, 1F, 100F, 36F);
        ApertureRadius = Limit(ApertureRadius, 0F, 1F, .08F);
        FocusDistance = Limit(FocusDistance, 1F, 512F, 18F);
        Exposure = Limit(Exposure, -4F, 4F);
        Contrast = Limit(Contrast, .5F, 2F, 1F);
        Saturation = Limit(Saturation, 0F, 2F, 1F);
        Temperature = Limit(Temperature, -1F, 1F);
        Tint = Limit(Tint, -1F, 1F);
        Shadows = Limit(Shadows, -1F, 1F);
        Highlights = Limit(Highlights, -1F, 1F);
        Vignette = Limit(Vignette, 0F, 1F);
    }

    internal float FieldOfView() =>
        Math.Clamp(2F * MathF.Atan(SensorWidth / (2F * FocalLength)) * (180F / MathF.PI), 20F, 120F);

    internal void ApplyLens(RenderSettings settings)
    {
        if (OverrideFocalLength && settings.CameraProjection == CameraProjectionMode.Perspective)
            settings.CameraFovDegrees = FieldOfView();
        if (!OverrideFocus) return;
        settings.DepthOfField = ApertureRadius > 0F;
        settings.ApertureRadius = ApertureRadius;
        settings.FocusDistance = FocusDistance;
        if (settings.DepthOfField) settings.PathTracingEnabled = true;
    }

    // 预设直接写入可编辑参数。显示名称从当前数值推导，手动调整后不会误报仍在使用预设。
    internal readonly record struct Look(float Exposure, float Contrast, float Saturation,
        float Temperature, float Tint, float Shadows, float Highlights, float Vignette);

    internal static readonly Look[] Looks =
    [
        new(0, 1, 1, 0, 0, 0, 0, 0),
        new(.12F, 1.08F, .94F, .36F, .08F, .22F, -.32F, .22F),
        new(-.22F, 1.13F, 1.12F, -.38F, .07F, .2F, -.25F, .35F),
        new(.13F, .84F, .78F, .12F, -.08F, .3F, -.42F, .12F),
        new(0, 1.24F, 0, 0, 0, .16F, -.2F, .28F)
    ];

    internal Look ColorSettings()
        => new(Exposure, Contrast, Saturation, Temperature, Tint, Shadows, Highlights, Vignette);

    internal void SetLook(Look look)
        => (Exposure, Contrast, Saturation, Temperature, Tint, Shadows, Highlights, Vignette) = look;

    // 线性 sRGB 工作空间。以 18% 灰为锚点调整亮度对比度，避免独立 RGB 曲线改变色相。
    private static readonly Vector3 Luma = new(.2126F, .7152F, .0722F);
    private static readonly float[] Decode = Enumerable.Range(0, 256).Select(i =>
    {
        float x = i / 255F;
        return x <= .04045F ? x / 12.92F : MathF.Pow((x + .055F) / 1.055F, 2.4F);
    }).ToArray();
    private static readonly byte[] Encode = Enumerable.Range(0, 65536).Select(i =>
    {
        float x = i / 65535F;
        return (byte)MathF.Round(255F * (x <= .0031308F ? x * 12.92F : 1.055F * MathF.Pow(x, 1F / 2.4F) - .055F));
    }).ToArray();

    private static byte Quantize(float value) => Encode[(int)(Math.Clamp(value, 0F, 1F) * 65535F + .5F)];

    private float LuminanceGain(float y)
    {
        // 对比度曲线固定黑、白和中灰。超出显示白点时保留原亮度供高光与暗角处理。
        const float grey = .18F;
        float gain = 1F;
        if (Contrast != 1F && y > 0F && y < 1F)
        {
            var odds = grey / (1F - grey) * MathF.Pow((y / (1F - y)) * ((1F - grey) / grey), Contrast);
            gain = odds / (1F + odds) / y;
        }
        var shadow = Math.Max(0F, 1F - y / grey);
        var highlight = Math.Max(0F, (y - grey) / (1F - grey));
        return gain * MathF.Pow(2F, Shadows * shadow * shadow + Highlights * highlight * highlight);
    }

    internal byte[] Apply(byte[] pixels, int width, int height)
    {
        if (!Enabled || ColorSettings() == Looks[0]) return pixels;
        if (width < 1 || height < 1 || pixels.Length != checked(width * height * 4))
            throw new ArgumentException(nameof(pixels));
        var output = GC.AllocateUninitializedArray<byte>(pixels.Length);
        var balance = new Vector3(1F + .4F * Temperature, 1F - .3F * Tint, 1F - .4F * Temperature);
        balance *= MathF.Pow(2F, Exposure) / Vector3.Dot(balance, Luma);

        // 视频帧用非均匀采样表，暗部密度更高。小色卡直接计算，无需为每次 UI 重绘建表。
        const int bins = 4096;
        float[]? curve = null;
        if (pixels.Length >= 65536 && (Contrast != 1F || Shadows != 0F || Highlights != 0F))
        {
            curve = new float[bins + 1];
            for (int i = 0; i <= bins; i++)
            {
                float t = i / (float)bins;
                curve[i] = LuminanceGain(t * t);
            }
        }
        void ProcessRow(int row)
        {
            var dy = (row + .5F) * (2F / height) - 1F;
            for (int x = 0, i = row * width * 4; x < width; x++, i += 4)
            {
                var rgb = new Vector3(Decode[pixels[i]], Decode[pixels[i + 1]], Decode[pixels[i + 2]]) * balance;
                var y = Vector3.Dot(rgb, Luma);
                var gain = 1F;
                if (curve != null)
                    gain = curve[(int)(MathF.Sqrt(Math.Min(1F, y)) * bins + .5F)];
                else if (Contrast != 1F || Shadows != 0F || Highlights != 0F)
                    gain = LuminanceGain(Math.Min(1F, y));
                if (Vignette > 0F)
                {
                    float dx = (x + .5F) * (2F / width) - 1F;
                    float radius = (dx * dx + dy * dy) * .5F;
                    gain *= 1F - Vignette * radius * radius;
                }
                rgb = Vector3.Lerp(new Vector3(y), rgb, Saturation) * gain;
                output[i] = Quantize(rgb.X);
                output[i + 1] = Quantize(rgb.Y);
                output[i + 2] = Quantize(rgb.Z);
                output[i + 3] = pixels[i + 3];
            }
        }
        if (pixels.Length >= 65536)
            Parallel.For(0, height, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, ProcessRow);
        else
            for (int row = 0; row < height; row++) ProcessRow(row);
        return output;
    }
}

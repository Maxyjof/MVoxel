using System.Numerics;

namespace MVoxel.Rendering;

/// <summary>画幅空间天幕，颜色存线性 RGB。值类型使导出与预览快照相互独立。</summary>
public record struct BackdropSettings()
{
    public bool Enabled;
    public Vector3 Zenith = new(.055F, .22F, .52F);
    public Vector3 Horizon = new(.96F, .61F, .37F);
    public Vector3 Lower = new(.16F, .23F, .37F);
    public float Skyline = .32F;
    public float Gradient = .85F;
    public float Exposure;
    public float DiscX = .72F, DiscY = .64F, Radius = .06F, Glow = .45F;
    public Vector3 DiscColor = new(1F, .77F, .38F);
    public float Phase = 1F;
    public float CloudCover = .44F, CloudScale = 4F, CloudStretch = 2.5F, CloudSoftness = .055F;
    public float CloudOpacity = .9F, CloudSpeed, CloudAngle;
    public Vector3 CloudLight = new(1F, .82F, .65F), CloudShade = new(.39F, .42F, .55F);
    public int CloudSeed = 137, Layers = 2, PixelRows = 240;
    public float StarDensity, StarBrightness = 1.5F;
    public int StarSeed = 907;

    public void Normalize()
    {
        static float Limit(float v, float min, float max) => float.IsFinite(v) ? Math.Clamp(v, min, max) : min;
        static Vector3 Color(Vector3 c) => new(Limit(c.X,0,1), Limit(c.Y,0,1), Limit(c.Z,0,1));
        Zenith = Color(Zenith);
        Horizon = Color(Horizon);
        Lower = Color(Lower);
        DiscColor = Color(DiscColor);
        CloudLight = Color(CloudLight);
        CloudShade = Color(CloudShade);
        Skyline = Limit(Skyline, 0, 1);
        Gradient = Limit(Gradient, .15F, 4);
        Exposure = Limit(Exposure, -5, 5);
        DiscX = Limit(DiscX, 0, 1);
        DiscY = Limit(DiscY, 0, 1);
        Radius = Limit(Radius, 0, .35F);
        Glow = Limit(Glow, 0, 3);
        Phase = Limit(Phase, -1, 1);
        CloudCover = Limit(CloudCover, 0, 1);
        CloudScale = Limit(CloudScale, 1, 16);
        CloudStretch = Limit(CloudStretch, 1, 8);
        CloudSoftness = Limit(CloudSoftness, .001F, .3F);
        CloudOpacity = Limit(CloudOpacity, 0, 1);
        CloudSpeed = Limit(CloudSpeed, -1, 1);
        CloudAngle = Limit(CloudAngle, 0, 360);
        CloudSeed = Math.Clamp(CloudSeed, 0, 65535);
        StarSeed = Math.Clamp(StarSeed, 0, 65535);
        Layers = Math.Clamp(Layers, 1, 3);
        PixelRows = Math.Clamp(PixelRows, 0, 1080);
        StarDensity = Limit(StarDensity, 0, 1);
        StarBrightness = Limit(StarBrightness, 0, 8);
    }

    public static BackdropSettings Sunset => new()
    {
        Enabled = true, Zenith = new(.09F, .044F, .21F), Horizon = new(1F, .26F, .054F),
        Lower = new(.12F, .04F, .13F), Skyline = .47F, DiscX = .31F, DiscY = .68F,
        Radius = .086F, Glow = .92F, CloudLight = new(1F, .46F, .19F),
        CloudShade = new(.26F, .065F, .12F), CloudSeed = 425, CloudCover = .43F, PixelRows = 180
    };

    public static BackdropSettings Night => new()
    {
        Enabled = true, Zenith = new(.002F, .004F, .037F), Horizon = new(.078F, .18F, .39F),
        Lower = new(.013F, .023F, .076F), DiscColor = new(.64F, .86F, 1F),
        DiscY = .78F, Glow = .22F, Phase = .32F, StarDensity = .58F, CloudCover = .35F,
        CloudLight = new(.13F, .21F, .4F), CloudShade = new(.015F, .023F, .08F),
        CloudSeed = 391, PixelRows = 360, Gradient = 1.6F
    };
}

public record struct GroundDetailSettings()
{
    public float Height;
    public float Variation;
    public float PatchSize = 24;
    public float CellSize = 1;
    public int Seed = 13;
    public Vector3 Tint = new(.22F, .31F, .18F);

    public void Normalize()
    {
        Height = float.IsFinite(Height) ? Math.Clamp(Height, -100000F, 100000F) : 0;
        Variation = float.IsFinite(Variation) ? Math.Clamp(Variation, 0F, 1F) : 0;
        PatchSize = float.IsFinite(PatchSize) ? Math.Clamp(PatchSize, 1F, 512F) : 24;
        CellSize = float.IsFinite(CellSize) ? Math.Clamp(CellSize, .1F, 32F) : 1;
        Seed = Math.Clamp(Seed, 0, 65535);
        Tint = float.IsFinite(Tint.X + Tint.Y + Tint.Z) ? Vector3.Clamp(Tint, Vector3.Zero, Vector3.One) : Vector3.Zero;
    }
}

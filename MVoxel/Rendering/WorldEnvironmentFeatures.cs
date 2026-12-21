using System.Numerics;

namespace MVoxel.Rendering;

public record struct DayNightSettings()
{
    public bool Enabled, AutoAdvance;
    public float TimeOfDay = 14, DayLengthMinutes = 2, Latitude = 35;
    public float MoonIntensity = .18F, StarVisibility = .8F, AmbientNight = .08F;
    public void Normalize()
    {
        TimeOfDay = Math.Clamp(TimeOfDay, 0, 24);
        DayLengthMinutes = Math.Clamp(DayLengthMinutes, .1F, 240);
        Latitude = Math.Clamp(Latitude, -89, 89);
        MoonIntensity = Math.Clamp(MoonIntensity, 0, 2);
        StarVisibility = Math.Clamp(StarVisibility, 0, 1);
        AmbientNight = Math.Clamp(AmbientNight, 0, 1);
    }
}

public record struct VolumetricCloudSettings()
{
    public bool Enabled;
    public int Altitude = 55, Thickness = 12, Size = 128, Seed = 271, Layers = 2;
    public int CenterX, CenterZ;
    public float Density = .72F, Coverage = .48F, Scale = 24, WindSpeed, ShadowStrength = .65F;
    public void Normalize()
    {
        Altitude = Math.Clamp(Altitude, -10000, 10000);
        Thickness = Math.Clamp(Thickness, 2, 24);
        Size = Math.Clamp(Size, 16, 192);
        CenterX = Math.Clamp(CenterX, -100000, 100000);
        CenterZ = Math.Clamp(CenterZ, -100000, 100000);
        Density = Math.Clamp(Density, 0, 1);
        Coverage = Math.Clamp(Coverage, 0, 1);
        Scale = Math.Clamp(Scale, 2, 128);
        WindSpeed = Math.Clamp(WindSpeed, -12, 12);
        ShadowStrength = Math.Clamp(ShadowStrength, 0, 1);
        Seed = Math.Clamp(Seed, 0, 65535);
        Layers = Math.Clamp(Layers, 1, 3);
    }
}

public record struct ProceduralTerrainSettings()
{
    public bool Enabled;
    public int Seed = 9127, Octaves = 5, Size = 96, Height = 26, Base = -6, CenterX, CenterZ;
    public float Frequency = .026F, IslandFalloff = .82F, Canyon = .15F, BeachLevel = .22F, Snowline = .78F;
    public void Normalize()
    {
        Seed = Math.Clamp(Seed, 0, 65535);
        Octaves = Math.Clamp(Octaves, 1, 8);
        Size = Math.Clamp(Size, 16, 256);
        Height = Math.Clamp(Height, 1, 96);
        Base = Math.Clamp(Base, -10000, 10000);
        CenterX = Math.Clamp(CenterX, -100000, 100000);
        CenterZ = Math.Clamp(CenterZ, -100000, 100000);
        Frequency = Math.Clamp(Frequency, .001F, .3F);
        IslandFalloff = Math.Clamp(IslandFalloff, 0, 2);
        Canyon = Math.Clamp(Canyon, 0, 1);
        BeachLevel = Math.Clamp(BeachLevel, 0, 1);
        Snowline = Math.Clamp(Snowline, 0, 1);
    }
}

public record struct OceanSimulationSettings()
{
    public bool Enabled;
    public float Swell = .65F, SwellLength = 64, Curl = .7F, Spray = .55F, Backwash = .72F;
    public void Normalize()
    {
        Swell = Math.Clamp(Swell, 0, 4);
        SwellLength = Math.Clamp(SwellLength, 2, 512);
        Curl = Math.Clamp(Curl, 0, 1);
        Spray = Math.Clamp(Spray, 0, 1);
        Backwash = Math.Clamp(Backwash, 0, 1);
    }
}

public record struct WeatherInteractionSettings()
{
    public bool Enabled;
    public float Wetness = .8F, SnowAccumulation = .9F, WindGust = .6F, LightningFlash = 1;
    public float Haze, Shafts;
    public void Normalize()
    {
        Wetness = Math.Clamp(Wetness, 0, 1);
        SnowAccumulation = Math.Clamp(SnowAccumulation, 0, 1);
        WindGust = Math.Clamp(WindGust, 0, 2);
        LightningFlash = Math.Clamp(LightningFlash, 0, 4);
        Haze = Math.Clamp(Haze, 0, 1);
        Shafts = Math.Clamp(Shafts, 0, 1);
    }
}

public sealed record EnvironmentRegionSettings
{
    public string Name = "Zone";
    public bool Enabled = true;
    public Vector3 Center;
    public float Radius = 32, Blend = 8;
    public int Biome;
    public void Normalize()
    {
        Name ??= "Zone";
        Center = Vector3.Clamp(Center, new(-100000), new(100000));
        Radius = Math.Clamp(Radius, 1, 10000);
        Blend = Math.Clamp(Blend, 0, Radius);
        Biome = Math.Clamp(Biome, 0, 3);
    }
    public float Weight(Vector3 point)
    {
        if (!Enabled) return 0;
        float t = Math.Clamp((Radius - Vector3.Distance(point, Center)) / Math.Max(.001F, Blend), 0, 1);
        return t*t*(3-2*t);
    }
}

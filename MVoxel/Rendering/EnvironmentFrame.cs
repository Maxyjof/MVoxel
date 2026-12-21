using System.Numerics;

namespace MVoxel.Rendering;

// 仅修改当前帧的独立设置，时间轴倒放、截图和离线导出均由同一采样时刻决定。
internal static class EnvironmentFrame
{
    internal static int Signature(RenderSettings s)
    {
        var h = new HashCode();
        h.Add(s.DayNight); h.Add(s.WeatherInteraction); h.Add(s.VolumetricClouds);
        h.Add(s.ProceduralTerrain); h.Add(s.OceanSimulation);
        foreach (var r in s.Regions) h.Add(r);
        return h.ToHashCode();
    }

    internal static void Resolve(RenderSettings s, Vector3 eye, float time)
    {
        var d = s.DayNight;
        if (d.Enabled)
        {
            float hour = (d.TimeOfDay + (d.AutoAdvance ? time * .4F / d.DayLengthMinutes : 0)) % 24;
            float phase = (hour - 6) * MathF.PI / 12;
            float altitude = MathF.Sin(phase) * MathF.Cos(d.Latitude * MathF.PI / 180);
            float day = Math.Clamp(.5F + altitude * 4, 0, 1);
            float dusk = MathF.Exp(-MathF.Abs(altitude) * 6);
            bool moon = altitude < 0;
            float arc = ((hour + 6) % 12) / 12;
            s.SunEnabled = true;
            s.SunElevationDegrees = Math.Max(2, MathF.Asin(Math.Abs(altitude)) * 180 / MathF.PI);
            s.SunAzimuthDegrees = (90 + 180 * arc + (d.Latitude < 0 ? 180 : 0)) % 360;
            s.SunIntensity = moon ? d.MoonIntensity * MathF.Sqrt(-altitude) : 2.4F * MathF.Sqrt(altitude);
            s.SunColor = moon ? new(.44F,.61F,1) : Vector3.Lerp(new(1,.96F,.87F),new(1,.33F,.09F),dusk);
            s.SkyAmbient = d.AmbientNight + (s.SkyAmbient - d.AmbientNight) * day;
            ref var sky = ref s.Backdrop;
            sky.Enabled = true;
            sky.Zenith = s.SkyTop = Vector3.Lerp(new(.003F,.005F,.035F),new(.06F,.28F,.72F),day);
            sky.Horizon = s.SkyHorizon = Vector3.Lerp(Vector3.Lerp(new(.03F,.065F,.15F),new(.69F,.84F,1),day),
                new(1,.25F,.055F),dusk);
            sky.Lower = sky.Horizon * .5F;
            sky.DiscColor = s.SunColor;
            sky.DiscX = .12F + .76F * arc;
            sky.DiscY = sky.Skyline + (1 - sky.Skyline) * Math.Abs(altitude) * .83F;
            sky.DiscY = Math.Clamp(sky.DiscY, 0, 1);
            sky.Phase = moon ? .58F : 1;
            sky.StarDensity = Math.Clamp(-altitude*6,0,1)*d.StarVisibility;
            sky.CloudLight = Vector3.Lerp(new(.07F,.11F,.23F),s.SunColor,day);
            sky.CloudShade = sky.Zenith * .65F;
            s.FogColor = sky.Horizon;
            s.FogDensity *= 1 + dusk;
            s.FogSunScatterColor = s.SunColor;
        }
        var w = s.WeatherInteraction;
        if (w.Haze > 0 || w.Shafts > 0)
        {
            s.FogDensity = Math.Min(.05F, s.FogDensity + .006F*w.Haze + .002F*w.Shafts);
            s.FogHeightFalloff = Math.Max(s.FogHeightFalloff, .012F*w.Haze);
            s.FogAnisotropy = .32F + .54F*w.Shafts;
            s.FogSkyBlend = .75F;
            s.FogSunScatterStrength = 1 + 3*w.Shafts;
            s.FogSunScatterColor = s.SunColor;
            if (w.Shafts > 0) s.FogVolumetricSteps = Math.Max(16, s.FogVolumetricSteps);
        }
        if (w.Enabled)
        {
            float gustWind = Math.Clamp(s.WeatherWindStrength *
                (1 + .4F*w.WindGust*MathF.Sin(time*1.7F)),0,4);
            s.WaterRoughness = Math.Min(1, s.WaterRoughness + .32F*s.WeatherRainIntensity);
            s.WaterWaveSize = Math.Min(4, s.WaterWaveSize + .3F*gustWind);
            s.WeatherLightningFrequency = Math.Min(4, Math.Max(s.WeatherLightningFrequency,s.WeatherStormIntensity)*w.LightningFlash);
            s.SunIntensity *= 1 - .65F*s.WeatherStormIntensity;
            s.Backdrop.CloudCover = Math.Max(s.Backdrop.CloudCover, .83F*s.WeatherStormIntensity);
            s.Backdrop.CloudSpeed = Math.Clamp(s.Backdrop.CloudSpeed + s.WeatherWindStrength*.015F,-1,1);
            s.Backdrop.CloudAngle = s.WeatherWindDirection;
        }
        foreach (var region in s.Regions)
        {
            var t = region.Weight(eye);
            if (t <= 0) continue;
            var (fog, density, light) = region.Biome switch
            {
                1 => (new Vector3(.12F,.43F,.63F), .004F, 1.12F),
                2 => (new Vector3(.035F,.03F,.05F), .018F, .08F),
                3 => (new Vector3(.72F,.81F,.95F), .009F, .82F),
                _ => (new Vector3(.17F,.34F,.19F), .008F, .68F)
            };
            s.FogColor = Vector3.Lerp(s.FogColor, fog, t);
            s.FogDensity += (density - s.FogDensity)*t;
            s.SunIntensity *= 1 + (light-1)*t;
            s.SkyAmbient *= 1 + (light-1)*t;
            if (region.Biome == 3) s.WeatherSnowIntensity = Math.Max(t,s.WeatherSnowIntensity);
            if (region.Biome == 2)
            {
                s.WeatherSnowIntensity *= 1-t;
                s.WeatherRainIntensity *= 1-t;
                s.Backdrop.Exposure -= 4*t;
            }
        }
    }
}

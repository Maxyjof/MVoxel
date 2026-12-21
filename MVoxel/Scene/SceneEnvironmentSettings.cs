using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using MVoxel.Rendering;

namespace MVoxel.Scene;

public sealed class SceneEnvironmentJsonConverter : JsonConverter<SceneEnvironmentSettings>
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { IncludeFields = true };
    public override SceneEnvironmentSettings? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<SceneEnvironmentSettings>(ref reader, Options);
    public override void Write(Utf8JsonWriter writer, SceneEnvironmentSettings value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, Options);
}

/// <summary>
/// 场景唯一的环境配置，不包含相机、光照和后处理参数
/// </summary>
public sealed class SceneEnvironmentSettings
{
    public bool ShowGround = true;
    public Vector3 SceneBackgroundColor = new(.025F, .035F, .05F);
    public Vector3 GroundColor = Vector3.One;
    public BackdropSettings Backdrop = new();
    public GroundDetailSettings GroundDetail = new();
    public DayNightSettings DayNight = new();
    public VolumetricCloudSettings VolumetricClouds = new();
    public ProceduralTerrainSettings ProceduralTerrain = new();
    public OceanSimulationSettings OceanSimulation = new();
    public WeatherInteractionSettings WeatherInteraction = new();
    public List<EnvironmentRegionSettings> Regions = [];
    public float GroundFade;
    public Vector3 SkyTop = new(.08F, .18F, .35F);
    public Vector3 SkyHorizon = new(.55F, .72F, .95F);
    public float SkyAmbient = .35F;
    public float AmbientTint = .2F;
    public Vector3 FogColor = new(.12F, .16F, .24F);
    public float FogDensity;
    public float FogStart;
    public float FogSkyBlend = .55F;
    public float FogMaxOpacity = .92F;
    public float FogHeight;
    public float FogHeightFalloff;
    public float FogAnisotropy = .6F;
    public float FogSunScatterStrength = 1F;
    public Vector3 FogSunScatterColor = new(1F, .9F, .75F);
    public float FogAlbedo = 1F;
    public float FogInscatterStrength = 1F;
    public float FogSkyFogStrength = .55F;
    public int FogVolumetricSteps;
    public float FogViewDistance;
    public float FogNoiseStrength;
    public float FogNoiseScale = .035F;
    public float FogNoiseSpeed = .6F;
    public bool ShowWater;
    public bool VoxelWater;
    public int WaterBlockSize = 1;
    public int WaterBlockLayers = 2;
    public float WaterBlockFoam = .5F;
    public float WaterShoreFoam = 0F;
    public float WaterShoreWidth = 5F;
    public float WaterSplashHeight = 0F;
    public int WaterBlockFps = 12;
    public bool WaterBlockSync = true;
    public EnvironmentArea WaterArea = new();
    public EnvironmentArea GroundArea = new();
    public EnvironmentArea FogArea = new();
    public EnvironmentArea PrecipitationArea = new();
    public int WaterSeed = 0;
    public float WaterWarp = 1F;
    public float WaterSpread = 1F;
    public float WaterPatchScale = 1F;
    public float WaterVariation = .6F;
    public int FogSeed = 0;
    public float FogStretch = 1F;
    public float PrecipitationVariation = 0F;
    public float PrecipitationScale = 32F;

    public bool WaterScenePreview;
    public float WaterHeight;
    public Vector3 WaterColor = new(.08F, .32F, .42F);
    public float WaterWaveSize = .35F;
    public float WaterWaveLength = 16F;
    public float WaterRoughness = .12F;
    public bool WaterAnimationEnabled = true;
    public float WaterAnimationSpeed = .7F;
    public Vector2 WaterFlowDirection = new(1F, .35F);
    public float WaterDetailStrength = .35F;
    public float WaterSpecularStrength = .8F;
    public float WeatherWindStrength;
    public float WeatherWindDirection;
    public float WeatherRainIntensity;
    public float WeatherSnowIntensity;
    public int SnowShapes = 1;
    public int SnowPattern = 0x6ff6;
    public float SnowSize = 1F;
    public float WeatherStormIntensity;
    public float WeatherHeatHaze;
    public float WeatherLightningFrequency;
    public int WeatherSeed;
    public float WeatherViewDistance = 128F;
    public float NearFade;

    public void Normalize()
    {
        Backdrop.Normalize();
        GroundDetail.Normalize();
        DayNight.Normalize(); VolumetricClouds.Normalize(); ProceduralTerrain.Normalize();
        OceanSimulation.Normalize(); WeatherInteraction.Normalize();
        Regions ??= [];
        Regions.RemoveAll(region => region is null);
        foreach (var region in Regions) region.Normalize();
        GroundFade = Clamp(GroundFade, 0F, 4096F);
        SkyAmbient = Clamp(SkyAmbient, 0F, 2F);
        AmbientTint = Clamp(AmbientTint, 0F, 1F);
        FogDensity = Clamp(FogDensity, 0F, .05F);
        FogStart = Clamp(FogStart, 0F, 100000F);
        FogSkyBlend = Clamp(FogSkyBlend, 0F, 1F);
        FogMaxOpacity = Clamp(FogMaxOpacity, 0F, 1F);
        FogHeight = Clamp(FogHeight, -100000F, 100000F);
        FogHeightFalloff = Clamp(FogHeightFalloff, 0F, .2F);
        FogAnisotropy = Clamp(FogAnisotropy, -.95F, .95F);
        FogSunScatterStrength = Clamp(FogSunScatterStrength, 0F, 4F);
        FogSunScatterColor = Color(FogSunScatterColor, new(1F, .9F, .75F));
        FogAlbedo = Clamp(FogAlbedo, 0F, 1F);
        FogInscatterStrength = Clamp(FogInscatterStrength, 0F, 4F);
        FogSkyFogStrength = Clamp(FogSkyFogStrength, 0F, 1F);
        FogVolumetricSteps = Math.Clamp(FogVolumetricSteps, 0, 64);
        FogViewDistance = Clamp(FogViewDistance, 0F, 100000F);
        FogNoiseStrength = Clamp(FogNoiseStrength, 0F, 1F);
        FogNoiseScale = Clamp(FogNoiseScale, .001F, 1F);
        FogNoiseSpeed = Clamp(FogNoiseSpeed, 0F, 4F);
        WaterArea.Normalize();
        GroundArea.Normalize();
        FogArea.Normalize();
        PrecipitationArea.Normalize();
        WaterSeed = Math.Clamp(WaterSeed, 0, 65535);
        WaterWarp = float.IsFinite(WaterWarp) ? Math.Clamp(WaterWarp, 0F, 2F) : 1F;
        WaterSpread = float.IsFinite(WaterSpread) ? Math.Clamp(WaterSpread, 0F, 2F) : 1F;
        WaterPatchScale = float.IsFinite(WaterPatchScale) ? Math.Clamp(WaterPatchScale, .25F, 4F) : 1F;
        WaterVariation = float.IsFinite(WaterVariation) ? Math.Clamp(WaterVariation, 0F, 1F) : .6F;
        FogSeed = Math.Clamp(FogSeed, 0, 65535);
        FogStretch = float.IsFinite(FogStretch) ? Math.Clamp(FogStretch, .1F, 4F) : 1F;
        PrecipitationVariation = float.IsFinite(PrecipitationVariation) ? Math.Clamp(PrecipitationVariation, 0F, 1F) : 0F;
        PrecipitationScale = float.IsFinite(PrecipitationScale) ? Math.Clamp(PrecipitationScale, 1F, 512F) : 32F;
        WaterBlockSize = Math.Clamp(WaterBlockSize, 1, 16);
        WaterBlockLayers = Math.Clamp(WaterBlockLayers, 0, 8);
        WaterBlockFps = Math.Clamp(WaterBlockFps, 1, 60);
        WaterBlockFoam = float.IsFinite(WaterBlockFoam) ? Math.Clamp(WaterBlockFoam, 0F, 1F) : .5F;
        WaterShoreFoam = float.IsFinite(WaterShoreFoam) ? Math.Clamp(WaterShoreFoam, 0F, 1F) : 0F;
        WaterShoreWidth = float.IsFinite(WaterShoreWidth) ? Math.Clamp(WaterShoreWidth, .5F, 24F) : 5F;
        WaterSplashHeight = float.IsFinite(WaterSplashHeight) ? Math.Clamp(WaterSplashHeight, 0F, 24F) : 0F;
        WaterHeight = Clamp(WaterHeight, -100000F, 100000F);
        WaterWaveSize = Clamp(WaterWaveSize, 0F, 4F);
        WaterWaveLength = Clamp(WaterWaveLength, .1F, 1024F);
        WaterRoughness = Clamp(WaterRoughness, .01F, 1F);
        WaterAnimationSpeed = Clamp(WaterAnimationSpeed, -8F, 8F);
        WaterDetailStrength = Clamp(WaterDetailStrength, 0F, 2F);
        WaterSpecularStrength = Clamp(WaterSpecularStrength, 0F, 4F);
        WeatherWindStrength = Clamp(WeatherWindStrength, 0F, 4F);
        WeatherWindDirection = Clamp(WeatherWindDirection, 0F, 360F);
        WeatherRainIntensity = Clamp(WeatherRainIntensity, 0F, 1F);
        WeatherSnowIntensity = Clamp(WeatherSnowIntensity, 0F, 1F);
        SnowShapes = Math.Clamp(SnowShapes, 1, 63);
        SnowPattern = Math.Clamp(SnowPattern, 1, 65535);
        SnowSize = Clamp(SnowSize, .25F, 3F);
        WeatherStormIntensity = Clamp(WeatherStormIntensity, 0F, 1F);
        WeatherHeatHaze = Clamp(WeatherHeatHaze, 0F, 1F);
        WeatherLightningFrequency = Clamp(WeatherLightningFrequency, 0F, 4F);
        WeatherSeed = Math.Clamp(WeatherSeed, 0, 65535);
        WeatherViewDistance = Clamp(WeatherViewDistance, 1F, 256F);
        NearFade = Clamp(NearFade, 0F, 512F);
        SceneBackgroundColor = Color(SceneBackgroundColor, new(.025F, .035F, .05F));
        GroundColor = Color(GroundColor, Vector3.One);
        SkyTop = Color(SkyTop, new(.08F, .18F, .35F));
        SkyHorizon = Color(SkyHorizon, new(.55F, .72F, .95F));
        FogColor = Color(FogColor, new(.12F, .16F, .24F));
        WaterColor = Color(WaterColor, new(.08F, .32F, .42F));
    }

    public void ApplyWaterTo(RenderSettings settings)
    {
        settings.ShowWater = ShowWater;
        settings.VoxelWater = VoxelWater;
        settings.WaterBlockSize = WaterBlockSize;
        settings.WaterBlockLayers = WaterBlockLayers;
        settings.WaterBlockFoam = WaterBlockFoam;
        settings.WaterShoreFoam = WaterShoreFoam;
        settings.WaterShoreWidth = WaterShoreWidth;
        settings.WaterSplashHeight = WaterSplashHeight;
        settings.WaterBlockFps = WaterBlockFps;
        settings.WaterBlockSync = WaterBlockSync;
        settings.WaterArea = WaterArea;
        settings.WaterSeed = WaterSeed;
        settings.WaterWarp = WaterWarp;
        settings.WaterSpread = WaterSpread;
        settings.WaterPatchScale = WaterPatchScale;
        settings.WaterVariation = WaterVariation;
        settings.WaterScenePreview = WaterScenePreview;
        settings.WaterHeight = WaterHeight;
        settings.WaterColor = WaterColor;
        settings.WaterWaveSize = WaterWaveSize;
        settings.WaterWaveLength = WaterWaveLength;
        settings.WaterRoughness = WaterRoughness;
        settings.WaterAnimationEnabled = WaterAnimationEnabled;
        settings.WaterAnimationSpeed = WaterAnimationSpeed;
        settings.WaterFlowDirection = WaterFlowDirection;
        settings.WaterDetailStrength = WaterDetailStrength;
        settings.WaterSpecularStrength = WaterSpecularStrength;
    }

    public void ApplyTo(RenderSettings settings)
    {
        Normalize();
        settings.ShowGround = ShowGround;
        settings.GroundArea = GroundArea;
        settings.FogArea = FogArea;
        settings.PrecipitationArea = PrecipitationArea;
        settings.FogSeed = FogSeed;
        settings.FogStretch = FogStretch;
        settings.PrecipitationVariation = PrecipitationVariation;
        settings.PrecipitationScale = PrecipitationScale;
        settings.SceneBackgroundColor = SceneBackgroundColor;
        settings.GroundColor = GroundColor;
        settings.Backdrop = Backdrop;
        settings.GroundDetail = GroundDetail;
        settings.DayNight = DayNight; settings.VolumetricClouds = VolumetricClouds;
        settings.ProceduralTerrain = ProceduralTerrain; settings.OceanSimulation = OceanSimulation;
        settings.WeatherInteraction = WeatherInteraction; settings.Regions = Regions;
        settings.GroundFade = GroundFade;
        settings.SkyTop = SkyTop;
        settings.SkyHorizon = SkyHorizon;
        settings.SkyAmbient = SkyAmbient;
        settings.AmbientTint = AmbientTint;
        settings.FogColor = FogColor;
        settings.FogDensity = FogDensity;
        settings.FogStart = FogStart;
        settings.FogSkyBlend = FogSkyBlend;
        settings.FogMaxOpacity = FogMaxOpacity;
        settings.FogHeight = FogHeight;
        settings.FogHeightFalloff = FogHeightFalloff;
        settings.FogAnisotropy = FogAnisotropy;
        settings.FogSunScatterStrength = FogSunScatterStrength;
        settings.FogSunScatterColor = FogSunScatterColor;
        settings.FogAlbedo = FogAlbedo;
        settings.FogInscatterStrength = FogInscatterStrength;
        settings.FogSkyFogStrength = FogSkyFogStrength;
        settings.FogVolumetricSteps = FogVolumetricSteps;
        settings.FogViewDistance = FogViewDistance;
        settings.FogNoiseStrength = FogNoiseStrength;
        settings.FogNoiseScale = FogNoiseScale;
        settings.FogNoiseSpeed = FogNoiseSpeed;
        ApplyWaterTo(settings);
        settings.WeatherWindStrength = WeatherWindStrength;
        settings.WeatherWindDirection = WeatherWindDirection;
        settings.WeatherRainIntensity = WeatherRainIntensity;
        settings.WeatherSnowIntensity = WeatherSnowIntensity;
        settings.SnowShapes = SnowShapes;
        settings.SnowPattern = SnowPattern;
        settings.SnowSize = SnowSize;
        settings.WeatherStormIntensity = WeatherStormIntensity;
        settings.WeatherHeatHaze = WeatherHeatHaze;
        settings.WeatherLightningFrequency = WeatherLightningFrequency;
        settings.WeatherSeed = WeatherSeed;
        settings.WeatherViewDistance = WeatherViewDistance;
        settings.NearFade = NearFade;
    }

    public void CaptureFrom(RenderSettings settings)
    {
        settings.ClampAll();
        ShowGround = settings.ShowGround;
        SceneBackgroundColor = settings.SceneBackgroundColor;
        GroundColor = settings.GroundColor;
        Backdrop = settings.Backdrop;
        GroundDetail = settings.GroundDetail;
        DayNight = settings.DayNight; VolumetricClouds = settings.VolumetricClouds;
        ProceduralTerrain = settings.ProceduralTerrain; OceanSimulation = settings.OceanSimulation;
        WeatherInteraction = settings.WeatherInteraction; Regions = settings.Regions;
        GroundFade = settings.GroundFade;
        SkyTop = settings.SkyTop;
        SkyHorizon = settings.SkyHorizon;
        SkyAmbient = settings.SkyAmbient;
        AmbientTint = settings.AmbientTint;
        FogColor = settings.FogColor;
        FogDensity = settings.FogDensity;
        FogStart = settings.FogStart;
        FogSkyBlend = settings.FogSkyBlend;
        FogMaxOpacity = settings.FogMaxOpacity;
        FogHeight = settings.FogHeight;
        FogHeightFalloff = settings.FogHeightFalloff;
        FogAnisotropy = settings.FogAnisotropy;
        FogSunScatterStrength = settings.FogSunScatterStrength;
        FogSunScatterColor = settings.FogSunScatterColor;
        FogAlbedo = settings.FogAlbedo;
        FogInscatterStrength = settings.FogInscatterStrength;
        FogSkyFogStrength = settings.FogSkyFogStrength;
        FogVolumetricSteps = settings.FogVolumetricSteps;
        FogViewDistance = settings.FogViewDistance;
        FogNoiseStrength = settings.FogNoiseStrength;
        FogNoiseScale = settings.FogNoiseScale;
        FogNoiseSpeed = settings.FogNoiseSpeed;
        ShowWater = settings.ShowWater;
        VoxelWater = settings.VoxelWater;
        WaterBlockSize = settings.WaterBlockSize;
        WaterBlockLayers = settings.WaterBlockLayers;
        WaterBlockFoam = settings.WaterBlockFoam;
        WaterShoreFoam = settings.WaterShoreFoam;
        WaterShoreWidth = settings.WaterShoreWidth;
        WaterSplashHeight = settings.WaterSplashHeight;
        WaterBlockFps = settings.WaterBlockFps;
        WaterBlockSync = settings.WaterBlockSync;
        WaterArea = settings.WaterArea;
        GroundArea = settings.GroundArea;
        FogArea = settings.FogArea;
        PrecipitationArea = settings.PrecipitationArea;
        WaterSeed = settings.WaterSeed;
        WaterWarp = settings.WaterWarp;
        WaterSpread = settings.WaterSpread;
        WaterPatchScale = settings.WaterPatchScale;
        WaterVariation = settings.WaterVariation;
        FogSeed = settings.FogSeed;
        FogStretch = settings.FogStretch;
        PrecipitationVariation = settings.PrecipitationVariation;
        PrecipitationScale = settings.PrecipitationScale;
        WaterScenePreview = settings.WaterScenePreview;
        WaterHeight = settings.WaterHeight;
        WaterColor = settings.WaterColor;
        WaterWaveSize = settings.WaterWaveSize;
        WaterWaveLength = settings.WaterWaveLength;
        WaterRoughness = settings.WaterRoughness;
        WaterAnimationEnabled = settings.WaterAnimationEnabled;
        WaterAnimationSpeed = settings.WaterAnimationSpeed;
        WaterFlowDirection = settings.WaterFlowDirection;
        WaterDetailStrength = settings.WaterDetailStrength;
        WaterSpecularStrength = settings.WaterSpecularStrength;
        WeatherWindStrength = settings.WeatherWindStrength;
        WeatherWindDirection = settings.WeatherWindDirection;
        WeatherRainIntensity = settings.WeatherRainIntensity;
        WeatherSnowIntensity = settings.WeatherSnowIntensity;
        SnowShapes = settings.SnowShapes;
        SnowPattern = settings.SnowPattern;
        SnowSize = settings.SnowSize;
        WeatherStormIntensity = settings.WeatherStormIntensity;
        WeatherHeatHaze = settings.WeatherHeatHaze;
        WeatherLightningFrequency = settings.WeatherLightningFrequency;
        WeatherSeed = settings.WeatherSeed;
        WeatherViewDistance = settings.WeatherViewDistance;
        NearFade = settings.NearFade;
        Normalize();
    }

    private static float Clamp(float value, float min, float max) => float.IsFinite(value) ? Math.Clamp(value, min, max) : min;
    private static Vector3 Color(Vector3 value, Vector3 fallback) => new(
        float.IsFinite(value.X) ? Math.Clamp(value.X, 0F, 4F) : fallback.X,
        float.IsFinite(value.Y) ? Math.Clamp(value.Y, 0F, 4F) : fallback.Y,
        float.IsFinite(value.Z) ? Math.Clamp(value.Z, 0F, 4F) : fallback.Z);
}

using System.Numerics;
using System.Text;

namespace MVoxel.Rendering;

/// <summary>
/// 把 <see cref="RenderSettings"/> 与逐帧相机/区域状态打包成一个扁平 float 块，
/// C# 侧与 GLSL 着色器按同一组命名槽位访问；着色器源码内嵌 <see cref="Defines"/>
/// 生成的常量表，两侧永远不可能漂移
/// </summary>
public sealed class VoxelRenderParameters
{
    /// <summary>
    /// 参数块槽位定义；Vulkan uniform 缓冲按 std140 的 16 字节步长上传。
    /// </summary>

    // 相机基向量与逐帧标量
    /// <summary>相机位置 X</summary>
    public const int CamX = 0, CamY = 1, CamZ = 2, Focal = 3;
    /// <summary>视线方向与帧序号</summary>
    public const int ForwardX = 4, ForwardY = 5, ForwardZ = 6, Frame = 7;
    /// <summary>右方向与视口宽（设备像素）</summary>
    public const int RightX = 8, RightY = 9, RightZ = 10, ViewWidth = 11;
    /// <summary>上方向与视口高（设备像素）</summary>
    public const int UpX = 12, UpY = 13, UpZ = 14, ViewHeight = 15;

    // 体素工作集区域
    /// <summary>工作集最小角与世界坐标原点偏移、步进预算</summary>
    public const int RegionMinX = 16, RegionMinY = 17, RegionMinZ = 18, MaxSteps = 19;
    /// <summary>工作集尺寸与发光灯数量</summary>
    public const int RegionSizeX = 20, RegionSizeY = 21, RegionSizeZ = 22, LightCount = 23;

    // 太阳与阴影
    /// <summary>太阳方向与强度</summary>
    public const int SunX = 24, SunY = 25, SunZ = 26, SunIntensity = 27;
    /// <summary>太阳颜色与半影锥</summary>
    public const int SunColorR = 28, SunColorG = 29, SunColorB = 30, ShadowSoftness = 31;
    /// <summary>阴影采样数、开关、地面淡出与地面显示</summary>
    public const int ShadowSamples = 32, SunEnabled = 33, GroundFade = 34, GroundShown = 35;
    /// <summary>地面颜色与近处淡入</summary>
    public const int GroundR = 36, GroundG = 37, GroundB = 38, NearFade = 39;

    // 天空与补光
    /// <summary>天顶色与天空环境光</summary>
    public const int SkyTopR = 40, SkyTopG = 41, SkyTopB = 42, SkyAmbient = 43;
    /// <summary>地平线色与暖色补光</summary>
    public const int SkyHorizonR = 44, SkyHorizonG = 45, SkyHorizonB = 46, AmbientTint = 47;
    /// <summary>雾色与雾浓度</summary>
    public const int FogR = 48, FogG = 49, FogB = 50, FogDensity = 51;

    // 调色着色
    /// <summary>饱和、色相、对比、明度</summary>
    public const int Saturation = 52, HueShift = 53, Contrast = 54, Brightness = 55;
    /// <summary>调色开关、棱线开关、色相相位、AO 开关</summary>
    public const int PaletteShading = 56, Outlines = 57, HuePhase = 58, AoEnabled = 59;
    /// <summary>AO 强度、曲线与实时采样数</summary>
    public const int AoStrength = 60, AoPower = 61, AoSamples = 62, Reserved2 = 63;

    // 后期
    /// <summary>色调曲线、曝光、Gamma、暗角</summary>
    public const int ToneMode = 64, Exposure = 65, Gamma = 66, Vignette = 67;
    /// <summary>白平衡系数与抖动开关</summary>
    public const int WhiteBalanceR = 68, WhiteBalanceG = 69, WhiteBalanceB = 70, Dither = 71;

    // 路径追踪
    /// <summary>弹射上限、粗糙度、金属度、F0</summary>
    public const int MaxBounces = 72, Roughness = 73, Metalness = 74, SpecularF0 = 75;
    /// <summary>轮盘阈值、截断、每帧样本、已累积样本</summary>
    public const int RouletteThreshold = 76, RadianceClamp = 77, SamplesPerFrame = 78, Accumulated = 79;
    /// <summary>自发光强度、吸收、光圈、对焦距离</summary>
    public const int EmissiveIntensity = 80, Absorption = 81, Aperture = 82, FocusDistance = 83;
    /// <summary>景深开关、MIS 开关、路径模式、视场角</summary>
    public const int DepthOfField = 84, MisEnabled = 85, ModePath = 86, FovDegrees = 87;
    /// <summary>抖动种子、网格步长、网格开关</summary>
    public const int Pixel = 88, GridStep = 89, GridShown = 90, WaterTime = 91;
    /// <summary>路径降噪开关与强度</summary>
    public const int DenoiseEnabled = 92, DenoiseStrength = 93;
    /// <summary>当前 GPU 工作集中的占用体素数量与 BVH 节点数量</summary>
    public const int VoxelCount = 94, BvhNodeCount = 95;
    /// <summary>场景相机近平面与远平面</summary>
    public const int NearClip = 96, FarClip = 97;
    /// <summary>场景背景色的线性 RGB 分量</summary>
    public const int SceneBackgroundR = 98, SceneBackgroundG = 99, SceneBackgroundB = 100;
    /// <summary>Compute 分块起点，避免单次 GPU 调度时间过长</summary>
    public const int TileOffsetX = 101, TileOffsetY = 102, DenoisePass = 103;
    /// <summary>环境贴图开关、经纬图宽高与强度</summary>
    public const int EnvEnabled = 104, EnvWidth = 105, EnvHeight = 106, EnvIntensity = 107;
    /// <summary>Bloom 通道标记（0 主通道，1 辉光合成）、开关、强度、阈值与半径</summary>
    public const int BloomPass = 108, BloomEnabled = 109, BloomIntensity = 110, BloomThreshold = 111, BloomRadius = 112;
    /// <summary>场景视图立体着色开关</summary>
    public const int SceneShading = 113;
    /// <summary>Brick 两级求交开关（1 = cells/bvh 缓冲承载砖结构）</summary>
    public const int BrickMode = 114;
    /// <summary>场景窗口基础体素显示开关（不使用实时特效）</summary>
    public const int ScenePreview = 115;
    /// <summary>参与着色的场景本地光源数量（0 表示关闭本地光源路径）</summary>
    public const int SceneLightCount = 116;
    /// <summary>参数槽总数</summary>
    public const int EmissiveDirectSampling = 117;
    public const int EmissiveLightTree = 118;
    public const int VoxelIndirectStrength = 119, ProbeGiStrength = 120;
    /// <summary>非光追体素间接光的每像素采样方向数</summary>
    public const int VoxelIndirectSamples = 168;
    public const int VolumeWeight = 121, VolumeFogDensity = 122, VolumeBloomIntensity = 123, VolumeExposure = 124;
    public const int RealtimeAntiAliasingSamples = 125;
    public const int RealtimeAntiAliasingPattern = 126, RealtimeAntiAliasingSpread = 127;
    public const int FilmGrainIntensity = 128, FilmGrainSize = 129, PosterizeLevels = 130, PosterizeMix = 131;
    public const int SplitToneShadowR = 132, SplitToneShadowG = 133, SplitToneShadowB = 134;
    public const int SplitToneHighlightR = 135, SplitToneHighlightG = 136, SplitToneHighlightB = 137;
    public const int SplitToneBalance = 138, SplitToneMix = 139;
    public const int FxaaPass = 140, FxaaThreshold = 141, FxaaStrength = 142;
    public const int RealtimeTemporalWeight = 143;
    public const int WaterEnabled = 144, WaterHeight = 145, WaterR = 146, WaterG = 147, WaterB = 148;
    public const int WaterWaveSize = 149, WaterWaveLength = 150, WaterRoughness = 151;
    public const int WaterAnimationEnabled = 155, WaterAnimationSpeed = 156, WaterFlowX = 157, WaterFlowZ = 158;
    public const int WaterDetailStrength = 159, WaterSpecularStrength = 160;
    public const int WeatherWindStrength = 161, WeatherWindDirection = 162, WeatherRain = 163, WeatherSnow = 164;
    public const int WeatherStorm = 165, WeatherHeatHaze = 166, WeatherLightning = 167;
    public const int FogStart = 152, FogSkyBlend = 153, FogMaxOpacity = 154;
    // 注意：168 曾经同时被 WaterTime 和 VoxelIndirectSamples 占用，水面动画时间
    // 会被间接光采样数覆盖。WaterTime 已移到 91，168 专用于实时间接光质量档位。
    /// <summary>
    /// 只重跑收尾通道的标记：采样已完成时用它刷新后处理结果，不重新求交
    /// </summary>
    public const int DisplayPass = 169;
    public const int SunShadowMethod = 170, SunShadowPass = 171, SunShadowMapResolution = 172;
    public const int SunMapCenterX = 173, SunMapCenterY = 174, SunMapCenterZ = 175, SunMapRadius = 176;
    public const int SunRealtimeFrames = 177;
    /// <summary>环境柔光开关、中心、两条半边向量、颜色与强度</summary>
    public const int SoftFillEnabled = 178;
    public const int SoftFillCenterX = 179, SoftFillCenterY = 180, SoftFillCenterZ = 181;
    public const int SoftFillRightX = 182, SoftFillRightY = 183, SoftFillRightZ = 184;
    public const int SoftFillUpX = 185, SoftFillUpY = 186, SoftFillUpZ = 187;
    public const int SoftFillR = 188, SoftFillG = 189, SoftFillB = 190, SoftFillIntensity = 191;
    public const int SunReconstructionAvailable = 192;
    public const int WaterFootprintFiltering = 193;
    /// <summary>雾层基准高度、高度衰减系数、各向异性 g</summary>
    public const int FogHeight = 194, FogHeightFalloff = 195, FogAnisotropy = 196;
    /// <summary>太阳内散射强度与颜色</summary>
    public const int FogSunScatterStrength = 197;
    public const int FogSunScatterR = 198, FogSunScatterG = 199, FogSunScatterB = 200;
    /// <summary>单次散射反照率、内散射亮度、天空雾强度</summary>
    public const int FogAlbedo = 201, FogInscatterStrength = 202, FogSkyFogStrength = 203;
    /// <summary>实时体积步进数、体积距离、噪声强度/频率/速度</summary>
    public const int FogVolumetricSteps = 204, FogViewDistance = 205;
    public const int FogNoiseStrength = 206, FogNoiseScale = 207, FogNoiseSpeed = 208;
    /// <summary>薄板玻璃近似开关与厚度上限（世界格）</summary>
    public const int ThinGlassEnabled = 209, ThinGlassMaxThickness = 210;
    public const int WeatherSeed = 211, WeatherTime = 212, WeatherViewDistance = 213, SurfaceDepositCount = 214, SurfaceReceiverSlots = 215;
    /// <summary>当前加速结构是否与工作集同版本；为 0 时主射线退回软件 BVH，阴影仍走加速结构快照</summary>
    public const int HardwareShadowCurrent = 216;
    /// <summary>加速结构快照覆盖的体素数量，供硬件阴影按快照索引取半透明标记</summary>
    public const int HardwareShadowCellCount = 217;
    /// <summary>
    /// 编辑笔划区域：加速结构停留在笔划开始时的版本，区域内改由当前工作集的软件 BVH 求交，
    /// 区域外继续走硬件加速结构，这样拖动绘制时不必每次提交都重建加速结构
    /// </summary>
    public const int EditRegionActive = 218;
    public const int EditRegionMinX = 219, EditRegionMinY = 220, EditRegionMinZ = 221;
    public const int EditRegionMaxX = 222, EditRegionMaxY = 223, EditRegionMaxZ = 224;
    /// <summary>加速结构使用的体素相对原点；工作集原点变化后仍能正确换算硬件求交坐标</summary>
    public const int ShadowOriginX = 225, ShadowOriginY = 226, ShadowOriginZ = 227;
    /// <summary>描边蒙版是否启用：为 1 时只有蒙版标记的体素绘制棱线，场景预览据此只描边当前编辑模型</summary>
    public const int OutlineMaskActive = 228;
    /// <summary>
    /// 拖动对象实例：加速结构里固定两个实例，实例 1 是正在拖动的对象，
    /// 拖动时只改写它的实例变换并重建 TLAS，不重建整份 BLAS
    /// </summary>
    public const int DragInstanceActive = 229;
    public const int DragOriginX = 230, DragOriginY = 231, DragOriginZ = 232;
    public const int DragOffsetX = 233, DragOffsetY = 234, DragOffsetZ = 235;
    /// <summary>拖动对象实例的体素数量与实例自定义索引</summary>
    public const int DragCellCount = 236;
    /// <summary>拖动对象实例绕枢轴旋转的四元数（已归一化）与枢轴世界坐标</summary>
    public const int DragRotationX = 245, DragRotationY = 246, DragRotationZ = 247, DragRotationW = 248;
    public const int DragPivotX = 249, DragPivotY = 250, DragPivotZ = 251;
    /// <summary>玻璃场景反射开关、太阳高光倍率、透射阴影开关与强度</summary>
    public const int GlassSceneReflection = 237, GlassGlintIntensity = 238;
    public const int GlassTransmissionShadow = 239, GlassTransmissionShadowStrength = 240;
    /// <summary>玻璃反射分段数、发光体反射开关、环境光权重与遮挡权重</summary>
    public const int GlassReflectionBounces = 241, GlassReflectionEmissive = 242;
    public const int GlassReflectionAmbient = 243, GlassReflectionOcclusion = 244;
    /// <summary>
    /// 编辑区域体素数量：笔划进行中工作集不重建，区域内改由这份小缓冲做软件求交，
    /// 每笔只需上传区域内的几十到几百格，不必重传整份体素缓冲与 BVH
    /// </summary>
    public const int EditRegionCellCount = 252;
    public const int SnowShapes = 253, SnowPattern = 254, SnowSize = 255;
    internal static float WavePhase(RenderSettings settings, float time, float duration)
    {
        // 各渲染入口按绝对时刻生成相位。循环按总长均分为整数步，末端与第 0 帧完全相同。
        if (settings.WaterAnimationEnabled)
        {
            double phase;
            if (settings.WaterBlockSync && duration > 0)
            {
                var steps = Math.Max(1, Math.Round((double)duration * settings.WaterBlockFps));
                phase = Math.Floor(time / (double)duration * steps + 1e-5) / steps;
            }
            else
            {
                var seconds = Math.Floor((double)time * settings.WaterBlockFps + 1e-5) / settings.WaterBlockFps;
                phase = seconds * settings.WaterAnimationSpeed / Math.Max(settings.WaterWaveLength, 2 * settings.WaterBlockSize);
            }
            return (float)((phase - Math.Floor(phase)) * Math.Tau);
        }
        return 0F;
    }

    public const int WaterBlockSize = 256, WaterBlockLayers = 257, WaterBlockFoam = 258, WaterBlockPhase = 259;
    public const int WaterArea = 260;
    public const int GroundArea = 264;
    public const int FogArea = 268;
    public const int PrecipitationArea = 272;
    public const int WaterSeed = 276;
    public const int WaterWarp = 277;
    public const int WaterSpread = 278;
    public const int WaterPatchScale = 279;
    public const int WaterVariation = 280;
    public const int FogSeed = 281;
    public const int FogStretch = 282;
    public const int PrecipitationVariation = 283;
    public const int PrecipitationScale = 284;
    public const int WaterShoreFoam = 285, WaterShoreWidth = 286;
    public const int EditWaterOpacity = 287;
    public const int SkyArtEnabled = 288;
    public const int SkyArtZenith = 289;
    public const int SkyArtHorizon = 292;
    public const int SkyArtLower = 295;
    public const int SkyArtSkyline = 298;
    public const int SkyArtGradient = 299;
    public const int SkyArtExposure = 300;
    public const int SkyArtDiscX = 301;
    public const int SkyArtDiscY = 302;
    public const int SkyArtRadius = 303;
    public const int SkyArtGlow = 304;
    public const int SkyArtDiscColor = 305;
    public const int SkyArtPhase = 308;
    public const int SkyArtCloudCover = 309;
    public const int SkyArtCloudScale = 310;
    public const int SkyArtCloudStretch = 311;
    public const int SkyArtCloudSoftness = 312;
    public const int SkyArtCloudOpacity = 313;
    public const int SkyArtCloudSpeed = 314;
    public const int SkyArtCloudAngle = 315;
    public const int SkyArtCloudLight = 316;
    public const int SkyArtCloudShade = 319;
    public const int SkyArtCloudSeed = 322;
    public const int SkyArtLayers = 323;
    public const int SkyArtPixelRows = 324;
    public const int SkyArtStarDensity = 325;
    public const int SkyArtStarBrightness = 326;
    public const int SkyArtStarSeed = 327;
    public const int TerrainHeight = 328;
    public const int TerrainVariation = 329;
    public const int TerrainPatchSize = 330;
    public const int TerrainCellSize = 331;
    public const int TerrainSeed = 332;
    public const int TerrainTint = 333;
    public const int OceanSwell = 336, OceanLength = 337, OceanCurl = 338, OceanReturn = 339;
    public const int RainFilm = 340, SnowCover = 341;
    public const int SliceGhostOpacity = 342, SliceCutEdges = 343;
    public const int PathAdaptiveLimit = 344;
    public const int MotionGuide = 345;
    public const int RainRoughness = 346;
    public const int ExclusionCount = 347;
    public const int ExclusionStart = 348;
    public const int SlotCount = ExclusionStart + 6 * PrecipitationExclusion.MaxCount;

    /// <summary>
    /// 生成 GLSL 的 #define 常量表，保证着色器与 C# 槽位、光源容量常量同源
    /// </summary>
    /// <returns>多行 #define 文本</returns>
    public static string Defines()
    {
        var names = new (string, int)[]
        {
            ("P_OCEAN_SWELL", OceanSwell), ("P_OCEAN_LENGTH", OceanLength),
            ("P_OCEAN_CURL", OceanCurl), ("P_OCEAN_RETURN", OceanReturn),
            ("P_SLICE_GHOST", SliceGhostOpacity), ("P_SLICE_EDGES", SliceCutEdges),
            ("P_PATH_ADAPTIVE_LIMIT", PathAdaptiveLimit),
            ("P_MOTION_GUIDE", MotionGuide),
            ("P_RAIN_ROUGHNESS", RainRoughness),
            ("P_EXCLUSION_COUNT", ExclusionCount),
            ("P_EXCLUSION_START", ExclusionStart),
            ("P_RAIN_FILM", RainFilm), ("P_SNOW_COVER", SnowCover),
            ("P_SKY_ART_ENABLED", SkyArtEnabled),
            ("P_SKY_ART_ZENITH", SkyArtZenith),
            ("P_SKY_ART_HORIZON", SkyArtHorizon),
            ("P_SKY_ART_LOWER", SkyArtLower),
            ("P_SKY_ART_SKYLINE", SkyArtSkyline),
            ("P_SKY_ART_GRADIENT", SkyArtGradient),
            ("P_SKY_ART_EXPOSURE", SkyArtExposure),
            ("P_SKY_ART_DISC_X", SkyArtDiscX),
            ("P_SKY_ART_DISC_Y", SkyArtDiscY),
            ("P_SKY_ART_RADIUS", SkyArtRadius),
            ("P_SKY_ART_GLOW", SkyArtGlow),
            ("P_SKY_ART_DISC_COLOR", SkyArtDiscColor),
            ("P_SKY_ART_PHASE", SkyArtPhase),
            ("P_SKY_ART_CLOUD_COVER", SkyArtCloudCover),
            ("P_SKY_ART_CLOUD_SCALE", SkyArtCloudScale),
            ("P_SKY_ART_CLOUD_STRETCH", SkyArtCloudStretch),
            ("P_SKY_ART_CLOUD_SOFTNESS", SkyArtCloudSoftness),
            ("P_SKY_ART_CLOUD_OPACITY", SkyArtCloudOpacity),
            ("P_SKY_ART_CLOUD_SPEED", SkyArtCloudSpeed),
            ("P_SKY_ART_CLOUD_ANGLE", SkyArtCloudAngle),
            ("P_SKY_ART_CLOUD_LIGHT", SkyArtCloudLight),
            ("P_SKY_ART_CLOUD_SHADE", SkyArtCloudShade),
            ("P_SKY_ART_CLOUD_SEED", SkyArtCloudSeed),
            ("P_SKY_ART_LAYERS", SkyArtLayers),
            ("P_SKY_ART_PIXEL_ROWS", SkyArtPixelRows),
            ("P_SKY_ART_STAR_DENSITY", SkyArtStarDensity),
            ("P_SKY_ART_STAR_BRIGHTNESS", SkyArtStarBrightness),
            ("P_SKY_ART_STAR_SEED", SkyArtStarSeed),
            ("P_TERRAIN_HEIGHT", TerrainHeight),
            ("P_TERRAIN_VARIATION", TerrainVariation),
            ("P_TERRAIN_PATCH_SIZE", TerrainPatchSize),
            ("P_TERRAIN_CELL_SIZE", TerrainCellSize),
            ("P_TERRAIN_SEED", TerrainSeed),
            ("P_TERRAIN_TINT", TerrainTint),
            ("P_PARAMETER_COUNT", SlotCount), ("P_EDIT_WATER_OPACITY", EditWaterOpacity),
            ("P_WATER_AREA", WaterArea),
            ("P_GROUND_AREA", GroundArea),
            ("P_FOG_AREA", FogArea),
            ("P_PRECIPITATION_AREA", PrecipitationArea),
            ("P_WATER_SEED", WaterSeed),
            ("P_WATER_WARP", WaterWarp),
            ("P_WATER_SPREAD", WaterSpread),
            ("P_WATER_PATCH_SCALE", WaterPatchScale),
            ("P_WATER_VARIATION", WaterVariation),
            ("P_FOG_SEED", FogSeed),
            ("P_FOG_STRETCH", FogStretch),
            ("P_PRECIPITATION_VARIATION", PrecipitationVariation),
            ("P_PRECIPITATION_SCALE", PrecipitationScale),

            ("P_EDIT_REGION_CELL_COUNT", EditRegionCellCount),
            ("P_WEATHER_SEED", WeatherSeed), ("P_WEATHER_TIME", WeatherTime),
            ("P_WEATHER_VIEW_DISTANCE", WeatherViewDistance),
            ("P_SURFACE_DEPOSIT_COUNT", SurfaceDepositCount),
            ("P_SURFACE_RECEIVER_SLOTS", SurfaceReceiverSlots),
            ("P_WATER_FOOTPRINT_FILTERING", WaterFootprintFiltering),
            ("P_SUN_RECONSTRUCTION_AVAILABLE", SunReconstructionAvailable),
            ("P_SUN_METHOD", SunShadowMethod), ("P_SUN_PASS", SunShadowPass),
            ("P_SUN_MAP_SIZE", SunShadowMapResolution), ("P_SUN_MAP_X", SunMapCenterX),
            ("P_SUN_MAP_Y", SunMapCenterY), ("P_SUN_MAP_Z", SunMapCenterZ),
            ("P_SUN_MAP_RADIUS", SunMapRadius), ("P_SUN_REALTIME_FRAMES", SunRealtimeFrames),
            ("P_SOFT_ENABLED", SoftFillEnabled), ("P_SOFT_INTENSITY", SoftFillIntensity),
            ("P_SOFT_R", SoftFillR), ("P_SOFT_G", SoftFillG), ("P_SOFT_B", SoftFillB),
            ("P_SOFT_CX", SoftFillCenterX), ("P_SOFT_CY", SoftFillCenterY), ("P_SOFT_CZ", SoftFillCenterZ),
            ("P_SOFT_UX", SoftFillRightX), ("P_SOFT_UY", SoftFillRightY), ("P_SOFT_UZ", SoftFillRightZ),
            ("P_SOFT_VX", SoftFillUpX), ("P_SOFT_VY", SoftFillUpY), ("P_SOFT_VZ", SoftFillUpZ),
            ("P_CAM_X", CamX), ("P_CAM_Y", CamY), ("P_CAM_Z", CamZ), ("P_FOCAL", Focal),
            ("P_FWD_X", ForwardX), ("P_FWD_Y", ForwardY), ("P_FWD_Z", ForwardZ), ("P_FRAME", Frame),
            ("P_RIGHT_X", RightX), ("P_RIGHT_Y", RightY), ("P_RIGHT_Z", RightZ), ("P_VIEW_W", ViewWidth),
            ("P_UP_X", UpX), ("P_UP_Y", UpY), ("P_UP_Z", UpZ), ("P_VIEW_H", ViewHeight),
            ("P_REGION_MIN_X", RegionMinX), ("P_REGION_MIN_Y", RegionMinY), ("P_REGION_MIN_Z", RegionMinZ), ("P_MAX_STEPS", MaxSteps),
            ("P_REGION_SIZE_X", RegionSizeX), ("P_REGION_SIZE_Y", RegionSizeY), ("P_REGION_SIZE_Z", RegionSizeZ), ("P_LIGHT_COUNT", LightCount),
            ("P_SUN_X", SunX), ("P_SUN_Y", SunY), ("P_SUN_Z", SunZ), ("P_SUN_INTENSITY", SunIntensity),
            ("P_SUN_R", SunColorR), ("P_SUN_G", SunColorG), ("P_SUN_B", SunColorB), ("P_SHADOW_SOFTNESS", ShadowSoftness),
            ("P_SHADOW_SAMPLES", ShadowSamples), ("P_SUN_ENABLED", SunEnabled), ("P_GROUND_FADE", GroundFade), ("P_GROUND_SHOWN", GroundShown),
            ("P_GROUND_R", GroundR), ("P_GROUND_G", GroundG), ("P_GROUND_B", GroundB), ("P_NEAR_FADE", NearFade),
            ("P_SKY_TOP_R", SkyTopR), ("P_SKY_TOP_G", SkyTopG), ("P_SKY_TOP_B", SkyTopB), ("P_SKY_AMBIENT", SkyAmbient),
            ("P_SKY_HORIZON_R", SkyHorizonR), ("P_SKY_HORIZON_G", SkyHorizonG), ("P_SKY_HORIZON_B", SkyHorizonB), ("P_AMBIENT_TINT", AmbientTint),
            ("P_FOG_R", FogR), ("P_FOG_G", FogG), ("P_FOG_B", FogB), ("P_FOG_DENSITY", FogDensity),
            ("P_FOG_START", FogStart), ("P_FOG_SKY_BLEND", FogSkyBlend), ("P_FOG_MAX_OPACITY", FogMaxOpacity),
            ("P_FOG_HEIGHT", FogHeight), ("P_FOG_HEIGHT_FALLOFF", FogHeightFalloff),
            ("P_FOG_ANISOTROPY", FogAnisotropy), ("P_FOG_SUN_STRENGTH", FogSunScatterStrength),
            ("P_FOG_SUN_R", FogSunScatterR), ("P_FOG_SUN_G", FogSunScatterG), ("P_FOG_SUN_B", FogSunScatterB),
            ("P_FOG_ALBEDO", FogAlbedo), ("P_FOG_INSCATTER_STRENGTH", FogInscatterStrength),
            ("P_FOG_SKY_STRENGTH", FogSkyFogStrength), ("P_FOG_STEPS", FogVolumetricSteps),
            ("P_FOG_VIEW_DISTANCE", FogViewDistance), ("P_FOG_NOISE_STRENGTH", FogNoiseStrength),
            ("P_FOG_NOISE_SCALE", FogNoiseScale), ("P_FOG_NOISE_SPEED", FogNoiseSpeed),
            ("P_THIN_GLASS_ENABLED", ThinGlassEnabled), ("P_THIN_GLASS_MAX_THICKNESS", ThinGlassMaxThickness),
            ("P_GLASS_SCENE_REFLECTION", GlassSceneReflection), ("P_GLASS_GLINT_INTENSITY", GlassGlintIntensity),
            ("P_GLASS_TRANSMISSION_SHADOW", GlassTransmissionShadow),
            ("P_GLASS_TRANSMISSION_SHADOW_STRENGTH", GlassTransmissionShadowStrength),
            ("P_GLASS_REFLECTION_BOUNCES", GlassReflectionBounces),
            ("P_GLASS_REFLECTION_EMISSIVE", GlassReflectionEmissive),
            ("P_GLASS_REFLECTION_AMBIENT", GlassReflectionAmbient),
            ("P_GLASS_REFLECTION_OCCLUSION", GlassReflectionOcclusion),
            ("P_SATURATION", Saturation), ("P_HUE_SHIFT", HueShift), ("P_CONTRAST", Contrast), ("P_BRIGHTNESS", Brightness),
            ("P_PALETTE_SHADING", PaletteShading), ("P_OUTLINES", Outlines), ("P_HUE_PHASE", HuePhase), ("P_AO_ENABLED", AoEnabled),
            ("P_AO_STRENGTH", AoStrength), ("P_AO_POWER", AoPower), ("P_AO_SAMPLES", AoSamples),
            ("P_TONE_MODE", ToneMode), ("P_EXPOSURE", Exposure), ("P_GAMMA", Gamma), ("P_VIGNETTE", Vignette),
            ("P_WB_R", WhiteBalanceR), ("P_WB_G", WhiteBalanceG), ("P_WB_B", WhiteBalanceB), ("P_DITHER", Dither),
            ("P_MAX_BOUNCES", MaxBounces), ("P_ROUGHNESS", Roughness), ("P_METALNESS", Metalness), ("P_SPECULAR_F0", SpecularF0),
            ("P_ROULETTE_THRESHOLD", RouletteThreshold), ("P_RADIANCE_CLAMP", RadianceClamp), ("P_SAMPLES_PER_FRAME", SamplesPerFrame), ("P_ACCUMULATED", Accumulated),
            ("P_EMISSIVE_INTENSITY", EmissiveIntensity), ("P_ABSORPTION", Absorption), ("P_APERTURE", Aperture), ("P_FOCUS_DISTANCE", FocusDistance),
            ("P_DEPTH_OF_FIELD", DepthOfField), ("P_MIS", MisEnabled), ("P_MODE_PATH", ModePath), ("P_FOV_DEGREES", FovDegrees),
            ("P_PIXEL_SEED", Pixel), ("P_GRID_STEP", GridStep), ("P_GRID_SHOWN", GridShown),
            ("P_DENOISE_ENABLED", DenoiseEnabled), ("P_DENOISE_STRENGTH", DenoiseStrength),
            ("P_DENOISE_PASS", DenoisePass),
            ("P_VOXEL_COUNT", VoxelCount), ("P_BVH_NODE_COUNT", BvhNodeCount),
            ("P_NEAR_CLIP", NearClip), ("P_FAR_CLIP", FarClip),
            ("P_SCENE_BACKGROUND_R", SceneBackgroundR), ("P_SCENE_BACKGROUND_G", SceneBackgroundG),
            ("P_SCENE_BACKGROUND_B", SceneBackgroundB),
            ("P_TILE_OFFSET_X", TileOffsetX), ("P_TILE_OFFSET_Y", TileOffsetY),
            ("P_ENV_ENABLED", EnvEnabled), ("P_ENV_WIDTH", EnvWidth),
            ("P_ENV_HEIGHT", EnvHeight), ("P_ENV_INTENSITY", EnvIntensity),
            ("P_BLOOM_PASS", BloomPass), ("P_BLOOM_ENABLED", BloomEnabled),
            ("P_BLOOM_INTENSITY", BloomIntensity), ("P_BLOOM_THRESHOLD", BloomThreshold),
            ("P_BLOOM_RADIUS", BloomRadius),
            ("P_SCENE_SHADING", SceneShading),
            ("P_BRICK_MODE", BrickMode),
            ("P_SCENE_PREVIEW", ScenePreview),
            ("P_SCENE_LIGHT_COUNT", SceneLightCount),
            ("P_VOXEL_INDIRECT_STRENGTH", VoxelIndirectStrength),
            ("P_VOXEL_INDIRECT_SAMPLES", VoxelIndirectSamples),
            ("P_PROBE_GI_STRENGTH", ProbeGiStrength),
            ("P_VOLUME_WEIGHT", VolumeWeight), ("P_VOLUME_FOG_DENSITY", VolumeFogDensity),
            ("P_VOLUME_BLOOM_INTENSITY", VolumeBloomIntensity), ("P_VOLUME_EXPOSURE", VolumeExposure),
            ("P_REALTIME_AA_SAMPLES", RealtimeAntiAliasingSamples),
            ("P_REALTIME_AA_PATTERN", RealtimeAntiAliasingPattern), ("P_REALTIME_AA_SPREAD", RealtimeAntiAliasingSpread),
            ("P_FILM_GRAIN_INTENSITY", FilmGrainIntensity), ("P_FILM_GRAIN_SIZE", FilmGrainSize),
            ("P_POSTERIZE_LEVELS", PosterizeLevels), ("P_POSTERIZE_MIX", PosterizeMix),
            ("P_SPLIT_SHADOW_R", SplitToneShadowR), ("P_SPLIT_SHADOW_G", SplitToneShadowG), ("P_SPLIT_SHADOW_B", SplitToneShadowB),
            ("P_SPLIT_HIGHLIGHT_R", SplitToneHighlightR), ("P_SPLIT_HIGHLIGHT_G", SplitToneHighlightG), ("P_SPLIT_HIGHLIGHT_B", SplitToneHighlightB),
            ("P_SPLIT_BALANCE", SplitToneBalance), ("P_SPLIT_MIX", SplitToneMix),
            ("P_FXAA_PASS", FxaaPass), ("P_FXAA_THRESHOLD", FxaaThreshold), ("P_FXAA_STRENGTH", FxaaStrength),
            ("P_REALTIME_TEMPORAL_WEIGHT", RealtimeTemporalWeight),
            ("P_WATER_WAVE_SIZE", WaterWaveSize), ("P_WATER_WAVE_LENGTH", WaterWaveLength),
            ("P_WATER_ROUGHNESS", WaterRoughness),
            ("P_WATER_ANIMATION_ENABLED", WaterAnimationEnabled), ("P_WATER_ANIMATION_SPEED", WaterAnimationSpeed),
            ("P_WATER_FLOW_X", WaterFlowX), ("P_WATER_FLOW_Z", WaterFlowZ),
            ("P_WATER_DETAIL_STRENGTH", WaterDetailStrength), ("P_WATER_SPECULAR_STRENGTH", WaterSpecularStrength),
            ("P_WATER_TIME", WaterTime),
            ("P_WATER_BLOCK_SIZE", WaterBlockSize), ("P_WATER_BLOCK_LAYERS", WaterBlockLayers),
            ("P_WATER_SHORE_FOAM", WaterShoreFoam), ("P_WATER_SHORE_WIDTH", WaterShoreWidth),
            ("P_WATER_BLOCK_FOAM", WaterBlockFoam), ("P_WATER_BLOCK_PHASE", WaterBlockPhase),
            ("P_DISPLAY_PASS", DisplayPass),
            ("P_WEATHER_WIND_STRENGTH", WeatherWindStrength), ("P_WEATHER_WIND_DIRECTION", WeatherWindDirection),
            ("P_WEATHER_RAIN", WeatherRain), ("P_WEATHER_SNOW", WeatherSnow),
            ("P_SNOW_SHAPES", SnowShapes), ("P_SNOW_PATTERN", SnowPattern), ("P_SNOW_SIZE", SnowSize),
            ("P_WEATHER_STORM", WeatherStorm), ("P_WEATHER_HEAT_HAZE", WeatherHeatHaze), ("P_WEATHER_LIGHTNING", WeatherLightning),
            ("P_HW_RT_CURRENT", HardwareShadowCurrent), ("P_HW_RT_CELL_COUNT", HardwareShadowCellCount),
            ("P_EDIT_REGION_ACTIVE", EditRegionActive),
            ("P_EDIT_REGION_MIN_X", EditRegionMinX), ("P_EDIT_REGION_MIN_Y", EditRegionMinY),
            ("P_EDIT_REGION_MIN_Z", EditRegionMinZ),
            ("P_EDIT_REGION_MAX_X", EditRegionMaxX), ("P_EDIT_REGION_MAX_Y", EditRegionMaxY),
            ("P_EDIT_REGION_MAX_Z", EditRegionMaxZ),
            ("P_SHADOW_ORIGIN_X", ShadowOriginX), ("P_SHADOW_ORIGIN_Y", ShadowOriginY),
            ("P_SHADOW_ORIGIN_Z", ShadowOriginZ),
            ("P_OUTLINE_MASK_ACTIVE", OutlineMaskActive),
            ("P_DRAG_INSTANCE_ACTIVE", DragInstanceActive),
            ("P_DRAG_ORIGIN_X", DragOriginX), ("P_DRAG_ORIGIN_Y", DragOriginY), ("P_DRAG_ORIGIN_Z", DragOriginZ),
            ("P_DRAG_OFFSET_X", DragOffsetX), ("P_DRAG_OFFSET_Y", DragOffsetY), ("P_DRAG_OFFSET_Z", DragOffsetZ),
            ("P_DRAG_CELL_COUNT", DragCellCount),
            ("P_DRAG_ROT_X", DragRotationX), ("P_DRAG_ROT_Y", DragRotationY),
            ("P_DRAG_ROT_Z", DragRotationZ), ("P_DRAG_ROT_W", DragRotationW),
            ("P_DRAG_PIVOT_X", DragPivotX), ("P_DRAG_PIVOT_Y", DragPivotY), ("P_DRAG_PIVOT_Z", DragPivotZ),
        };

        var builder = new StringBuilder();
        foreach (var (name, index) in names)
        {
            builder.Append("#define ").Append(name).Append(' ').Append(index).Append('\n');
        }

        // 光源容量不是参数槽，但着色器循环上限同样只能有一个来源
        builder.Append("#define SCENE_LIGHT_CAPACITY ").Append(SceneLight.Capacity).Append('\n');

        return builder.ToString();
    }

    /// <summary>
    /// 色温到白平衡乘子（Tanner Helland 近似，6500K 归一为中性）
    /// 供测试与面板预览共用
    /// </summary>
    /// <param name="kelvin">色温，1500 到 12000</param>
    /// <returns>线性 RGB 乘子</returns>
    public static Vector3 WhiteBalanceMultiplier(float kelvin)
    {
        var temp = Math.Clamp(kelvin, 1500F, 12000F) / 100F;
        float r, g;
        if (temp <= 66F)
        {
            r = 255F;
            g = 99.4708025861F * (float)Math.Log(temp) - 161.1195681661F;
        }
        else
        {
            r = 329.698727446F * (float)Math.Pow(temp - 60F, -0.1332047592F);
            g = 288.1223940075F * (float)Math.Pow(temp - 60F, -0.0755148492F);
        }

        var b = temp >= 66F ? 255F
            : temp <= 19F ? 0F
            : 138.5177312231F * (float)Math.Log(temp - 10F) - 305.0447927307F;

        // 以 6500K 为中性基准归一，均值保持在 1 附近
        var raw = new Vector3(r, g, b) / new Vector3(255F, 255F, 255F);
        var reference = new Vector3(1F, 1F, 1F);
        var neutral = RawAt(6500F);
        raw /= neutral;
        return Vector3.Clamp(raw, new Vector3(0.25F), reference * 4F);

        static Vector3 RawAt(float kelvinValue)
        {
            var t = kelvinValue / 100F;
            var rr = 255F;
            var gg = 99.4708025861F * (float)Math.Log(t) - 161.1195681661F;
            var bb = t <= 19F ? 0F : 138.5177312231F * (float)Math.Log(t - 10F) - 305.0447927307F;
            var value = new Vector3(rr, gg, Math.Max(1F, bb)) / 255F;
            return value;
        }
    }

    /// <summary>
    /// 填充三个渲染入口共享的 float 参数块，任何非有限值都会被清零
    /// </summary>
    /// <param name="settings">当前渲染设置</param>
    /// <param name="frame">本帧相机与区域状态</param>
    /// <param name="pixelSeedSalt">抖动种子盐值</param>
    /// <returns>长度为 <see cref="SlotCount"/> 的 float 数组</returns>
    public static float[] Build(RenderSettings settings, in FrameState frame, float pixelSeedSalt)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.ClampAll();
        var parameters = new float[SlotCount];

        parameters[CamX] = frame.CameraPosition.X;
        parameters[CamY] = frame.CameraPosition.Y;
        parameters[CamZ] = frame.CameraPosition.Z;
        parameters[ForwardX] = frame.CameraForward.X;
        parameters[ForwardY] = frame.CameraForward.Y;
        parameters[ForwardZ] = frame.CameraForward.Z;
        parameters[RightX] = frame.CameraRight.X;
        parameters[RightY] = frame.CameraRight.Y;
        parameters[RightZ] = frame.CameraRight.Z;
        parameters[UpX] = frame.CameraUp.X;
        parameters[UpY] = frame.CameraUp.Y;
        parameters[UpZ] = frame.CameraUp.Z;
        parameters[Focal] = frame.FocalPixels;
        parameters[Frame] = frame.FrameIndex;
        parameters[WaterTime] = frame.WaterTime;
        parameters[WeatherTime] = frame.WeatherTime;
        var ocean = settings.OceanSimulation;
        parameters[OceanSwell] = ocean.Enabled ? ocean.Swell : 0;
        parameters[OceanLength] = Math.Max(2,ocean.SwellLength);
        parameters[OceanCurl] = ocean.Enabled ? ocean.Curl : 0;
        parameters[OceanReturn] = ocean.Enabled ? ocean.Backwash : 0;
        var response = settings.WeatherInteraction;
        parameters[RainFilm] = response.Enabled ? settings.WeatherRainIntensity * response.Wetness : 0;
        parameters[SnowCover] = response.Enabled ? settings.WeatherSnowIntensity * response.SnowAccumulation : 0;
        parameters[ViewWidth] = frame.ViewWidthPixels;
        parameters[ViewHeight] = frame.ViewHeightPixels;
        parameters[Pixel] = pixelSeedSalt;

        parameters[RegionMinX] = frame.RegionMin.X;
        parameters[RegionMinY] = frame.RegionMin.Y;
        parameters[RegionMinZ] = frame.RegionMin.Z;
        parameters[RegionSizeX] = frame.RegionSize.X;
        parameters[RegionSizeY] = frame.RegionSize.Y;
        parameters[RegionSizeZ] = frame.RegionSize.Z;
        parameters[MaxSteps] = frame.MaxSteps;
        parameters[LightCount] = frame.EmissiveLightCount;

        var sun = settings.SunDirection;
        parameters[SunX] = sun.X;
        parameters[SunY] = sun.Y;
        parameters[SunZ] = sun.Z;
        parameters[SunIntensity] = settings.SunEnabled ? settings.SunIntensity : 0F;
        parameters[SunColorR] = settings.SunColor.X;
        parameters[SunColorG] = settings.SunColor.Y;
        parameters[SunColorB] = settings.SunColor.Z;
        parameters[ShadowSoftness] = settings.ShadowSoftness;
        parameters[SunShadowMethod] = (float)settings.SunShadowMethod;
        parameters[SunShadowMapResolution] = settings.SunShadowMapResolution;
        // 面板里的 1~8 是半影质量档位，实时通道按 ×2 展开成 2~16 条 any-hit 射线：
        // 档位就是可见度分级数，旧项目保存的 4 档会自动得到 8 级半影，不再留台阶。
        // 实时与路径追踪读取同一质量预算。
        parameters[ShadowSamples] = Math.Clamp(settings.ShadowSamples, 1, 8) * 2F;
        parameters[SunEnabled] = settings.SunEnabled ? 1F : 0F;
        parameters[SkyArtEnabled] = settings.Backdrop.Enabled ? 1F : 0F;
        parameters[SkyArtZenith] = settings.Backdrop.Zenith.X;
        parameters[SkyArtZenith + 1] = settings.Backdrop.Zenith.Y;
        parameters[SkyArtZenith + 2] = settings.Backdrop.Zenith.Z;
        parameters[SkyArtHorizon] = settings.Backdrop.Horizon.X;
        parameters[SkyArtHorizon + 1] = settings.Backdrop.Horizon.Y;
        parameters[SkyArtHorizon + 2] = settings.Backdrop.Horizon.Z;
        parameters[SkyArtLower] = settings.Backdrop.Lower.X;
        parameters[SkyArtLower + 1] = settings.Backdrop.Lower.Y;
        parameters[SkyArtLower + 2] = settings.Backdrop.Lower.Z;
        parameters[SkyArtSkyline] = settings.Backdrop.Skyline;
        parameters[SkyArtGradient] = settings.Backdrop.Gradient;
        parameters[SkyArtExposure] = settings.Backdrop.Exposure;
        parameters[SkyArtDiscX] = settings.Backdrop.DiscX;
        parameters[SkyArtDiscY] = settings.Backdrop.DiscY;
        parameters[SkyArtRadius] = settings.Backdrop.Radius;
        parameters[SkyArtGlow] = settings.Backdrop.Glow;
        parameters[SkyArtDiscColor] = settings.Backdrop.DiscColor.X;
        parameters[SkyArtDiscColor + 1] = settings.Backdrop.DiscColor.Y;
        parameters[SkyArtDiscColor + 2] = settings.Backdrop.DiscColor.Z;
        parameters[SkyArtPhase] = settings.Backdrop.Phase;
        parameters[SkyArtCloudCover] = settings.Backdrop.CloudCover;
        parameters[SkyArtCloudScale] = settings.Backdrop.CloudScale;
        parameters[SkyArtCloudStretch] = settings.Backdrop.CloudStretch;
        parameters[SkyArtCloudSoftness] = settings.Backdrop.CloudSoftness;
        parameters[SkyArtCloudOpacity] = settings.Backdrop.CloudOpacity;
        parameters[SkyArtCloudSpeed] = settings.Backdrop.CloudSpeed;
        parameters[SkyArtCloudAngle] = settings.Backdrop.CloudAngle;
        parameters[SkyArtCloudLight] = settings.Backdrop.CloudLight.X;
        parameters[SkyArtCloudLight + 1] = settings.Backdrop.CloudLight.Y;
        parameters[SkyArtCloudLight + 2] = settings.Backdrop.CloudLight.Z;
        parameters[SkyArtCloudShade] = settings.Backdrop.CloudShade.X;
        parameters[SkyArtCloudShade + 1] = settings.Backdrop.CloudShade.Y;
        parameters[SkyArtCloudShade + 2] = settings.Backdrop.CloudShade.Z;
        parameters[SkyArtCloudSeed] = settings.Backdrop.CloudSeed;
        parameters[SkyArtLayers] = settings.Backdrop.Layers;
        parameters[SkyArtPixelRows] = settings.Backdrop.PixelRows;
        parameters[SkyArtStarDensity] = settings.Backdrop.StarDensity;
        parameters[SkyArtStarBrightness] = settings.Backdrop.StarBrightness;
        parameters[SkyArtStarSeed] = settings.Backdrop.StarSeed;
        parameters[TerrainHeight] = settings.ShowGround ? settings.GroundDetail.Height : 0F;
        parameters[TerrainVariation] = settings.GroundDetail.Variation;
        parameters[TerrainPatchSize] = settings.GroundDetail.PatchSize;
        parameters[TerrainCellSize] = settings.GroundDetail.CellSize;
        parameters[TerrainSeed] = settings.GroundDetail.Seed;
        parameters[TerrainTint] = settings.GroundDetail.Tint.X;
        parameters[TerrainTint + 1] = settings.GroundDetail.Tint.Y;
        parameters[TerrainTint + 2] = settings.GroundDetail.Tint.Z;
        parameters[GroundFade] = settings.GroundFade;
        parameters[GroundShown] = settings.ShowGround ? 1F : 0F;
        parameters[GroundR] = settings.GroundColor.X;
        parameters[GroundG] = settings.GroundColor.Y;
        parameters[GroundB] = settings.GroundColor.Z;
        parameters[NearFade] = settings.NearFade;

        // 环境柔光按相机朝向摆在模型前方，尺寸与距离跟随场景包围盒，
        // 因此换场景不用手调坐标；法线由两条半边向量的叉积得到，指向场景
        bool areaFill = settings.SoftFillEnabled && settings.SoftFillIntensity > 0F;
        parameters[SoftFillEnabled] = areaFill ? 1F : 0F;
        parameters[SoftFillIntensity] = settings.SoftFillIntensity;
        parameters[SoftFillR] = settings.SoftFillColor.X;
        parameters[SoftFillG] = settings.SoftFillColor.Y;
        parameters[SoftFillB] = settings.SoftFillColor.Z;
        if (areaFill)
        {
            var extent = MathF.Max(1F, MathF.Sqrt(
                (float)frame.RegionSize.X * frame.RegionSize.X +
                (float)frame.RegionSize.Y * frame.RegionSize.Y +
                (float)frame.RegionSize.Z * frame.RegionSize.Z));
            // 补光板必须落在场景朝向相机的一侧，否则相机会把灯板甩到模型背后，
            // 模型正面反而收不到光。以场景包围盒中心为锚点，沿相机方向外推
            var sceneCenter = new Vector3(
                frame.RegionMin.X + frame.RegionSize.X * 0.5F,
                frame.RegionMin.Y + frame.RegionSize.Y * 0.5F,
                frame.RegionMin.Z + frame.RegionSize.Z * 0.5F);
            var towardCamera = frame.CameraPosition - sceneCenter;
            if (towardCamera.LengthSquared() < 1e-6F) towardCamera = -frame.CameraForward;
            towardCamera = System.Numerics.Vector3.Normalize(towardCamera);
            var center = sceneCenter + towardCamera * (extent * settings.SoftFillDistance);
            var halfU = frame.CameraRight * (extent * settings.SoftFillSize);
            // 第二条半边取向下的反方向，使叉积得到的法线朝向场景而不是背对场景，
            // 否则补光板整面都会因为背面判定被丢弃
            var halfV = -frame.CameraUp * (extent * settings.SoftFillSize);
            parameters[SoftFillCenterX] = center.X;
            parameters[SoftFillCenterY] = center.Y;
            parameters[SoftFillCenterZ] = center.Z;
            parameters[SoftFillRightX] = halfU.X;
            parameters[SoftFillRightY] = halfU.Y;
            parameters[SoftFillRightZ] = halfU.Z;
            parameters[SoftFillUpX] = halfV.X;
            parameters[SoftFillUpY] = halfV.Y;
            parameters[SoftFillUpZ] = halfV.Z;
        }

        parameters[SkyTopR] = settings.SkyTop.X;
        parameters[SkyTopG] = settings.SkyTop.Y;
        parameters[SkyTopB] = settings.SkyTop.Z;
        parameters[SkyAmbient] = settings.SkyAmbient;
        parameters[SkyHorizonR] = settings.SkyHorizon.X;
        parameters[SkyHorizonG] = settings.SkyHorizon.Y;
        parameters[SkyHorizonB] = settings.SkyHorizon.Z;
        parameters[AmbientTint] = settings.AmbientTint;
        parameters[FogR] = settings.FogColor.X;
        parameters[FogG] = settings.FogColor.Y;
        parameters[FogB] = settings.FogColor.Z;
        parameters[FogDensity] = settings.FogDensity;

        parameters[Saturation] = settings.Saturation;
        parameters[HueShift] = settings.HueShiftDegrees + (settings.HueCycle ? frame.HuePhaseDegrees : 0F);
        parameters[Contrast] = settings.ColorContrast;
        parameters[Brightness] = settings.Brightness;
        parameters[PaletteShading] = settings.PaletteShading ? 1F : 0F;
        parameters[Outlines] = frame.ShowOutlines ? 1F : 0F;
        parameters[HuePhase] = frame.HuePhaseDegrees;
        parameters[AoEnabled] = settings.AmbientOcclusionEnabled ? 1F : 0F;
        parameters[AoStrength] = settings.AoStrength;
        parameters[AoPower] = settings.AoPower;
        parameters[AoSamples] = settings.AoSamples;

        parameters[ToneMode] = (float)(int)settings.Tone;
        parameters[Exposure] = settings.Exposure;
        parameters[Gamma] = settings.Gamma;
        parameters[Vignette] = settings.Vignette;
        var whiteBalance = WhiteBalanceMultiplier(settings.WhiteBalance);
        parameters[WhiteBalanceR] = whiteBalance.X;
        parameters[WhiteBalanceG] = whiteBalance.Y;
        parameters[WhiteBalanceB] = whiteBalance.Z;
        parameters[Dither] = settings.Dither ? 1F : 0F;

        parameters[MaxBounces] = settings.MaxBounces;
        parameters[Roughness] = settings.PathRoughness;
        parameters[Metalness] = settings.PathMetalness;
        parameters[SpecularF0] = settings.PathSpecularF0;
        parameters[RouletteThreshold] = settings.RussianRouletteThreshold;
        parameters[RadianceClamp] = settings.RadianceClamp;
        parameters[SamplesPerFrame] = settings.PathSamplesPerFrame;
        parameters[PathAdaptiveLimit] = frame.PathMode && settings.PathAdaptiveSampling &&
            settings.PathMaxAccumulatedSamples >= 256 ? settings.PathMaxAccumulatedSamples : 0;
        parameters[MotionGuide] = frame.PathMode && (settings.VideoShutter > 0 ||
            settings.VideoOidn && settings.VideoTemporal && settings.VideoHistoryWeight > 0 && settings.OidnBlend > 0) ? 1F : 0F;
        parameters[Accumulated] = frame.AccumulatedSamples;
        parameters[EmissiveIntensity] = settings.EmissiveVoxels ? settings.EmissiveIntensity : 0F;
        parameters[EmissiveDirectSampling] = settings.EmissiveDirectSampling ? 1F : 0F;
        parameters[EmissiveLightTree] = settings.EmissiveLightTree ? 1F : 0F;
        parameters[VoxelIndirectStrength] = settings.VoxelIndirectLightStrength;
        parameters[VoxelIndirectSamples] = Math.Clamp(settings.VoxelIndirectLightSamples, 1, 32);
        parameters[ProbeGiStrength] = settings.ProbeVolumeGiStrength;
        parameters[VolumeWeight] = settings.FogDensity > 0F || settings.BloomIntensity > 0F || MathF.Abs(settings.Exposure) > 0.0001F ? 1F : 0F;
        parameters[VolumeFogDensity] = settings.FogDensity;
        parameters[VolumeBloomIntensity] = settings.BloomIntensity;
        parameters[VolumeExposure] = settings.Exposure;
        parameters[RealtimeAntiAliasingSamples] = settings.RealtimeAntiAliasingSamples switch { 2 => 2F, 4 => 4F, 8 => 8F, 16 => 16F, _ => 1F };
        parameters[RealtimeAntiAliasingPattern] = settings.RealtimeAntiAliasingPattern == 1 ? 1F : 0F;
        parameters[RealtimeAntiAliasingSpread] = float.IsFinite(settings.RealtimeAntiAliasingSpread) ? Math.Clamp(settings.RealtimeAntiAliasingSpread, .25F, 1F) : 1F;
        parameters[FilmGrainIntensity] = float.IsFinite(settings.FilmGrainIntensity) ? Math.Clamp(settings.FilmGrainIntensity, 0F, 1F) : 0F;
        parameters[FilmGrainSize] = float.IsFinite(settings.FilmGrainSize) ? Math.Clamp(settings.FilmGrainSize, 1F, 8F) : 1F;
        parameters[PosterizeLevels] = Math.Clamp(settings.PosterizeLevels, 2, 64);
        parameters[PosterizeMix] = float.IsFinite(settings.PosterizeMix) ? Math.Clamp(settings.PosterizeMix, 0F, 1F) : 0F;
        parameters[SplitToneShadowR] = settings.SplitToneShadows.X;
        parameters[SplitToneShadowG] = settings.SplitToneShadows.Y;
        parameters[SplitToneShadowB] = settings.SplitToneShadows.Z;
        parameters[SplitToneHighlightR] = settings.SplitToneHighlights.X;
        parameters[SplitToneHighlightG] = settings.SplitToneHighlights.Y;
        parameters[SplitToneHighlightB] = settings.SplitToneHighlights.Z;
        parameters[SplitToneBalance] = settings.SplitToneBalance;
        parameters[SplitToneMix] = settings.SplitToneMix;
        parameters[FxaaPass] = 0F;
        parameters[FxaaThreshold] = float.IsFinite(settings.FxaaThreshold) ? Math.Clamp(settings.FxaaThreshold, .0312F, .333F) : .125F;
        parameters[FxaaStrength] = float.IsFinite(settings.FxaaStrength) ? Math.Clamp(settings.FxaaStrength, 0F, 1F) : .75F;
        parameters[WaterFootprintFiltering] = float.IsFinite(settings.WaterFootprintFiltering) ? Math.Clamp(settings.WaterFootprintFiltering, 0F, 2F) : 1F;
        parameters[RealtimeTemporalWeight] =
            float.IsFinite(settings.RealtimeTemporalWeight) ? Math.Clamp(settings.RealtimeTemporalWeight, 0F, .98F) : 0F;
        parameters[Absorption] = settings.TransmissiveAbsorption;
        parameters[Aperture] = settings.DepthOfField ? settings.ApertureRadius : 0F;
        parameters[FocusDistance] = settings.FocusDistance;
        parameters[DepthOfField] = settings.DepthOfField ? 1F : 0F;
        parameters[MisEnabled] = settings.SunDirectLighting ? 1F : 0F;
        parameters[ModePath] = frame.PathMode ? 1F : 0F;
        // 正交投射盒（Unity 语义）：相机位置与朝向完全不变，投射体积是沿视线延伸的
        // 长方体。视场角槽位写负值，绝对值为视口半高（世界格）；GLSL 主射线、
        // 太阳阴影重建、天气粒子场、网格辅助通道都按同一个 worldPerPixel 平移
        // 射线起点并保持方向平行。起点仍位于相机平面，因此雾、雨、雪沿射线
        // 累积的世界距离与透视一致，不会被放大，所有天气效果照常工作。
        parameters[FovDegrees] = settings.CameraProjection == CameraProjectionMode.Orthographic
            ? -Math.Clamp(float.IsFinite(settings.CameraOrthoHalfHeight) ? settings.CameraOrthoHalfHeight : 10F,
                0.001F, 10_000_000F)
            : settings.CameraFovDegrees;
        parameters[GridStep] = frame.GridStep;
        parameters[GridShown] = frame.ShowGrid ? 1F : 0F;
        parameters[DenoiseEnabled] = settings.PathDenoising ? 1F : 0F;
        parameters[DenoiseStrength] = settings.PathDenoiseStrength;
        var nearClip = float.IsFinite(frame.NearClip) ? Math.Clamp(frame.NearClip, 0.001F, 1_000_000F) : 0.05F;
        var farClip = float.IsFinite(frame.FarClip)
            ? Math.Clamp(frame.FarClip, nearClip + 0.001F, 100_000_000F)
            : 100_000_000F;
        parameters[NearClip] = nearClip;
        parameters[FarClip] = farClip;
        parameters[SceneBackgroundR] = settings.SceneBackgroundColor.X;
        parameters[SceneBackgroundG] = settings.SceneBackgroundColor.Y;
        parameters[SceneBackgroundB] = settings.SceneBackgroundColor.Z;
        parameters[DenoisePass] = 0F;
        parameters[BloomPass] = 0F;
        parameters[DisplayPass] = 0F;
        parameters[BloomEnabled] = settings.BloomEnabled ? 1F : 0F;
        parameters[BloomIntensity] = settings.BloomIntensity;
        parameters[BloomThreshold] = settings.BloomThreshold;
        parameters[BloomRadius] = settings.BloomRadius;
        parameters[SceneShading] = settings.SceneShading ? 1F : 0F;
        parameters[ScenePreview] = frame.ScenePreview ? 1F : 0F;
        parameters[WaterEnabled] = settings.ShowWater ? 1F : 0F;
        parameters[SliceGhostOpacity] = frame.ScenePreview ? frame.SliceGhostOpacity : -1F;
        parameters[SliceCutEdges] = frame.ScenePreview && frame.SliceCutEdges ? 1F : 0F;
        parameters[EditWaterOpacity] = frame.ScenePreview ? frame.EditWaterOpacity : 1F;
        parameters[WaterHeight] = settings.WaterHeight;
        void PackArea(int slot, EnvironmentArea area)
        {
            parameters[slot] = area.Shape;
            parameters[slot + 1] = area.Radius;
            parameters[slot + 2] = area.CenterX;
            parameters[slot + 3] = area.CenterZ;
        }
        PackArea(WaterArea, settings.WaterArea);
        PackArea(GroundArea, settings.GroundArea);
        PackArea(FogArea, settings.FogArea);
        PackArea(PrecipitationArea, settings.PrecipitationArea);
        parameters[RainRoughness] = response.Enabled ? .32F * settings.WeatherRainIntensity : 0;
        int boxCount = 0;
        foreach (var box in settings.PrecipitationExclusions)
        {
            if (!box.Enabled) continue;
            int start = ExclusionStart + 6 * boxCount;
            parameters[start] = box.CenterX - box.HalfX;
            parameters[start + 1] = box.CenterY - box.HalfY;
            parameters[start + 2] = box.CenterZ - box.HalfZ;
            parameters[start + 3] = box.CenterX + box.HalfX;
            parameters[start + 4] = box.CenterY + box.HalfY;
            parameters[start + 5] = box.CenterZ + box.HalfZ;
            if (++boxCount == PrecipitationExclusion.MaxCount) break;
        }
        parameters[ExclusionCount] = boxCount;
        parameters[WaterSeed] = settings.WaterSeed;
        parameters[WaterWarp] = settings.WaterWarp;
        parameters[WaterSpread] = settings.WaterSpread;
        parameters[WaterPatchScale] = settings.WaterPatchScale;
        parameters[WaterVariation] = settings.WaterVariation;
        parameters[FogSeed] = settings.FogSeed;
        parameters[FogStretch] = settings.FogStretch;
        parameters[PrecipitationVariation] = settings.PrecipitationVariation;
        parameters[PrecipitationScale] = settings.PrecipitationScale;

        parameters[WaterShoreFoam] = settings.WaterShoreFoam;
        parameters[WaterShoreWidth] = settings.WaterShoreWidth;
        if (settings.ShowWater && settings.VoxelWater)
        {
            parameters[WaterBlockSize] = settings.WaterBlockSize;
            parameters[WaterBlockLayers] = settings.WaterBlockLayers;
            parameters[WaterBlockFoam] = settings.WaterBlockFoam;
            parameters[WaterBlockPhase] = WavePhase(settings, frame.WaterTime, frame.WaterDuration);
        }
        parameters[WaterR] = settings.WaterColor.X;
        parameters[WaterG] = settings.WaterColor.Y;
        parameters[WaterB] = settings.WaterColor.Z;
        parameters[WaterWaveSize] = settings.WaterWaveSize;
        parameters[WaterWaveLength] = settings.WaterWaveLength;
        parameters[WaterRoughness] = settings.WaterRoughness;
        parameters[WaterAnimationEnabled] = settings.WaterAnimationEnabled ? 1F : 0F;
        parameters[WaterAnimationSpeed] = settings.WaterAnimationSpeed;
        parameters[WaterFlowX] = settings.WaterFlowDirection.X;
        parameters[WaterFlowZ] = settings.WaterFlowDirection.Y;
        parameters[WaterDetailStrength] = settings.WaterDetailStrength;
        parameters[WaterSpecularStrength] = settings.WaterSpecularStrength;
        parameters[WeatherWindStrength] = settings.WeatherWindStrength;
        parameters[WeatherWindDirection] = settings.WeatherWindDirection;
        parameters[WeatherRain] = settings.WeatherRainIntensity;
        parameters[WeatherSnow] = settings.WeatherSnowIntensity;
        parameters[SnowShapes] = settings.SnowShapes;
        parameters[SnowPattern] = settings.SnowPattern;
        parameters[SnowSize] = settings.SnowSize;
        parameters[WeatherStorm] = settings.WeatherStormIntensity;
        parameters[WeatherHeatHaze] = settings.WeatherHeatHaze;
        parameters[WeatherLightning] = settings.WeatherLightningFrequency;
        parameters[WeatherSeed] = settings.WeatherSeed;
        parameters[WeatherViewDistance] = settings.WeatherViewDistance;
        parameters[FogStart] = settings.FogStart;
        parameters[FogSkyBlend] = settings.FogSkyBlend;
        parameters[FogMaxOpacity] = settings.FogMaxOpacity;
        parameters[FogHeight] = settings.FogHeight;
        parameters[FogHeightFalloff] = settings.FogHeightFalloff;
        parameters[FogAnisotropy] = settings.FogAnisotropy;
        parameters[FogSunScatterStrength] = settings.FogSunScatterStrength;
        parameters[FogSunScatterR] = settings.FogSunScatterColor.X;
        parameters[FogSunScatterG] = settings.FogSunScatterColor.Y;
        parameters[FogSunScatterB] = settings.FogSunScatterColor.Z;
        parameters[FogAlbedo] = settings.FogAlbedo;
        parameters[FogInscatterStrength] = settings.FogInscatterStrength;
        parameters[FogSkyFogStrength] = settings.FogSkyFogStrength;
        parameters[FogVolumetricSteps] = settings.FogVolumetricSteps;
        parameters[FogViewDistance] = settings.FogViewDistance;
        parameters[FogNoiseStrength] = settings.FogNoiseStrength;
        parameters[FogNoiseScale] = settings.FogNoiseScale;
        parameters[FogNoiseSpeed] = settings.FogNoiseSpeed;
        parameters[ThinGlassEnabled] = settings.ThinGlassApproximation ? 1F : 0F;
        parameters[ThinGlassMaxThickness] = Math.Clamp(settings.ThinGlassMaxThickness, 0F, 16F);
        parameters[GlassSceneReflection] = settings.GlassSceneReflection ? 1F : 0F;
        parameters[GlassGlintIntensity] = Math.Clamp(settings.GlassGlintIntensity, 0F, 64F);
        parameters[GlassTransmissionShadow] = settings.GlassTransmissionShadow ? 1F : 0F;
        parameters[GlassTransmissionShadowStrength] =
            Math.Clamp(settings.GlassTransmissionShadowStrength, 0F, 4F);
        parameters[GlassReflectionBounces] = Math.Clamp(settings.GlassReflectionBounces, 1, 3);
        parameters[GlassReflectionEmissive] = settings.GlassReflectionEmissive ? 1F : 0F;
        parameters[GlassReflectionAmbient] = Math.Clamp(settings.GlassReflectionAmbient, 0F, 2F);
        parameters[GlassReflectionOcclusion] = Math.Clamp(settings.GlassReflectionOcclusion, 0F, 1F);

        for (var index = 0; index < parameters.Length; index++)
        {
            if (!float.IsFinite(parameters[index])) parameters[index] = 0F;
        }

        return parameters;
    }

    /// <summary>
    /// 单帧的相机、区域与模式状态，与可持久化的 RenderSettings 分离
    /// </summary>
    /// <param name="CameraPosition">相机世界位置</param>
    /// <param name="CameraForward">视线单位向量</param>
    /// <param name="CameraRight">右方向单位向量</param>
    /// <param name="CameraUp">上方向单位向量</param>
    /// <param name="FocalPixels">以设备像素计的焦距，与网格投影一致</param>
    /// <param name="ViewWidthPixels">视口宽（设备像素）</param>
    /// <param name="ViewHeightPixels">视口高（设备像素）</param>
    /// <param name="FrameIndex">帧序号，驱动噪声与色相动画</param>
    /// <param name="RegionMin">工作集最小格坐标</param>
    /// <param name="RegionSize">工作集尺寸（格）</param>
    /// <param name="MaxSteps">DDA 步进预算</param>
    /// <param name="EmissiveLightCount">自发光灯数量</param>
    /// <param name="HuePhaseDegrees">色相环当前相位</param>
    /// <param name="ShowOutlines">是否绘制体素棱线</param>
    /// <param name="AccumulatedSamples">路径追踪已累积样本数</param>
    /// <param name="PathMode">true 为渲染视图相机模型</param>
    /// <param name="GridStep">编辑器网格世界步长</param>
    /// <param name="ShowGrid">是否绘制网格</param>
    /// <param name="ScenePreview">是否使用场景窗口的基础体素显示模式</param>
    public readonly record struct FrameState(
        Vector3 CameraPosition,
        Vector3 CameraForward,
        Vector3 CameraRight,
        Vector3 CameraUp,
        float FocalPixels,
        int ViewWidthPixels,
        int ViewHeightPixels,
        int FrameIndex,
        Vector3I RegionMin,
        Vector3I RegionSize,
        int MaxSteps,
        int EmissiveLightCount,
        float HuePhaseDegrees,
        bool ShowOutlines,
        int AccumulatedSamples,
        bool PathMode,
        float GridStep = 0F,
        bool ShowGrid = false,
        bool ScenePreview = false)
    {
        public float SliceGhostOpacity { get; init; } = -1F;
        public bool SliceCutEdges { get; init; }
        public float EditWaterOpacity { get; init; } = 1F;
        public float WaterTime { get; init; }
        public float WaterDuration { get; init; }
        public float WeatherTime { get; init; }
        /// <summary>
        /// 相机近平面距离
        /// </summary>
        public float NearClip { get; init; } = 0.05F;

        /// <summary>
        /// 相机远平面距离
        /// </summary>
        public float FarClip { get; init; } = 100_000_000F;
    }

    /// <summary>
    /// 整数三分量，用于工作集区域描述
    /// </summary>
    /// <param name="X">X 分量</param>
    /// <param name="Y">Y 分量</param>
    /// <param name="Z">Z 分量</param>
    public readonly record struct Vector3I(int X, int Y, int Z);
}

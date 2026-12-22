using System.Numerics;
using System.Text.Json;
using MVoxel.Core;
using MVoxel.Animation;
using MVoxel.Editor.Settings;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor.Templates;

/// <summary>
/// 新项目可使用的内置示例模板
/// </summary>
public enum ProjectTemplateId
{
    /// <summary>
    /// 包含示例场景的新项目
    /// </summary>
    Empty,

    /// <summary>室内餐桌默认场景。</summary>
    DefaultRoom,

    /// <summary>透明与毛玻璃对照。</summary>
    GlassStudy,

    /// <summary>玻璃与镜面综合展台：15 种光学案例同场对照。</summary>
    GlassShowcase,
    /// <summary>康奈尔盒间接光实验。</summary>
    CornellBox,
    /// <summary>玻璃球、金属球与棋盘。</summary>
    SphereOptics,
    /// <summary>体积雾与云朵。</summary>
    CloudAndFog,
    /// <summary>水面与水下观察。</summary>
    WaterStudy,
    WorldOcean,
    WorldMist,
    WorldSunset,
    WeatherRain,
    WeatherSnow,
    WeatherStorm,
    WeatherHeatHaze,

    /// <summary>
    /// 展示基础建模、树木、屋顶、玻璃和自发光
    /// </summary>
    Showcase,

    /// <summary>
    /// 展示不透明、半透明、自发光和材质槽
    /// </summary>
    MaterialLab,

    /// <summary>
    /// 展示调色盘基础色和纯色体素材质
    /// </summary>
    PaletteWorkshop,

    /// <summary>
    /// 展示负坐标、远距离对象和稀疏区块
    /// </summary>
    SparseWorld,

    /// <summary>
    /// 展示不同尺寸和密度的重复建筑，便于观察 LOD
    /// </summary>
    LodPlayground,

    /// <summary>
    /// 展示程序化起伏地形和分层材质
    /// </summary>
    ProceduralTerrain,

    /// <summary>
    /// 展示 Minecraft 风格的分层世界：地形世界与每棵树各自独立文件
    /// </summary>
    MinecraftValley,

    /// <summary>
    /// 展示墙体、拱门、立柱和模块化建筑
    /// </summary>
    Architecture,

    /// <summary>
    /// 展示多相机对象和渲染视图切换
    /// </summary>
    CameraGallery,

    /// <summary>
    /// 展示 1024×1024×1024 的超大型稀疏建筑和长距离视锥
    /// </summary>
    LargeWorld,

    /// <summary>
    /// 展示小型花园、中型建筑群和大型远景塔楼的完整渲染效果
    /// </summary>
    RenderingGallery,

    /// <summary>展示月面基地、穹顶舱、漫游车与太阳能阵列</summary>
    MoonbaseOutpost,

    /// <summary>展示玻璃穹顶、机械骨架与温室植物</summary>
    ClockworkConservatory,

    /// <summary>展示沙漠绿洲、商队驿站、拱廊与夜间灯火</summary>
    DesertCaravanserai,

    /// <summary>
    /// 展示 1024×1024 的完整仙域大陆：六大地形分区、宗门、坊市、浮空仙岛与古迹
    /// </summary>
    XianxiaContinent,

    /// <summary>
    /// 展示不开路径追踪时的探针体积 GI：两层回廊中庭、深壁龛与天窗
    /// </summary>
    ProbeGiAtrium,

    /// <summary>
    /// 展示不开路径追踪时的实时体素间接光：只有洞口进光的洞穴
    /// </summary>
    ProbeGiCave,
    SnowInn,
    SunlitBath,
    EspressoBar,
    TidalPoint,
    NeonStreet,
    RobotArm,
    Humanoid,
}

/// <summary>
/// 模板列表项，供欢迎窗口和新建项目窗口展示
/// </summary>
public sealed record ProjectTemplateDefinition(
    ProjectTemplateId Id,
    string Name,
    string Description,
    string Focus,
    string Scale);

/// <summary>
/// 内置项目模板目录和资源生成器
/// </summary>
public static class ProjectTemplateCatalog
{
    /// <summary>
    /// 模板的原始登记顺序，只在规模分组相同时决定先后
    /// </summary>
    private static readonly ProjectTemplateDefinition[] Definitions =    [
        new(ProjectTemplateId.Empty, "空", "创建没有场景对象的空项目。", "从零开始", "起步"),
        new(ProjectTemplateId.SnowInn, "雪松旅店", "蓝调暮色下的山间旅店。", "灯光 · 雪景 · 景深", "中型"),
        new(ProjectTemplateId.NeonStreet, "雨夜霓虹商业街", "雨中的面馆、唱片店与高架电车。", "雨夜 · 霓虹 · 湿面反射", "中型"),
        new(ProjectTemplateId.Humanoid, "星港领航员", "选中骨盆播放下蹲动作，或选中左手、右手、左脚、右脚调整两节 IK。", "人体骨架 · 四肢 IK · 双脚锁定", "小型"),
        new(ProjectTemplateId.RobotArm, "机械臂工作台", "选中夹爪，以 (12, 10, 0) 为目标、(-18, 40, 0) 为弯向，对准传送带上的工件。", "两节 IK · 父子层级 · 枢轴", "小型"),
        new(ProjectTemplateId.SunlitBath, "晨光浴室", "百叶窗、洗手盆、镜前灯与圆镜。", "镜面 · 水 · 体积光", "中型"),
        new(ProjectTemplateId.EspressoBar, "复古咖啡吧", "双头咖啡机、手摇磨豆机与陶瓷杯。", "金属 · 陶瓷 · 景深", "中型"),
        new(ProjectTemplateId.TidalPoint, "海岸灯塔", "岩石海岸、灯塔、守塔人小屋与浪花。", "海岸 · 暮光 · 远雾", "中型"),
        new(ProjectTemplateId.DefaultRoom, "默认模板", "带有桌椅、纸杯、壁画和风扇的房间。", "室内 · 材质 · 家具", "起步"),
        new(ProjectTemplateId.CornellBox, "康奈尔盒光照", "红绿墙、顶灯、漫反射方块与镜面球构成经典间接光实验。", "间接光 · 颜色溢出 · 软阴影", "小型"),
        new(ProjectTemplateId.SphereOptics, "玻璃球与棋盘", "玻璃球、金属球和棋盘背景展示透射、折射与反射。", "玻璃 · 金属 · 反射 · 折射", "小型"),
        new(ProjectTemplateId.GlassStudy, "玻璃透射对照", "在棋盘背景前比较透明玻璃、有色玻璃和毛玻璃。", "透射 · 折射 · 毛玻璃", "小型"),
        new(ProjectTemplateId.GlassShowcase, "玻璃与镜面综合展台", "同一展厅并排展示 15 种玻璃与镜面案例：薄板、毛玻璃、厚玻璃砖、透镜球、玻璃柱、完美镜面、拉丝金属、半透明、发光玻璃、双层玻璃、棱镜阶梯与四色吸收玻璃。", "玻璃 · 镜面 · 折射 · 透射阴影", "中型"),
        new(ProjectTemplateId.CloudAndFog, "云雾与散射", "在山景中观察漂浮云朵、薄雾和浓雾的体积效果。", "云朵 · 雾气 · 体积散射", "小型"),
        new(ProjectTemplateId.WaterStudy, "水面与池底", "用浅水池、池底棋盘和水中物件观察水体透射与折射。", "水面 · 吸收 · 折射", "小型"),
        new(ProjectTemplateId.WorldOcean, "晴海灯塔", "晴空海面环绕灯塔岛，展示细密水波与海天。", "世界环境 · 海面 · 灯塔", "小型"),
        new(ProjectTemplateId.WorldMist, "雾海群岛", "冷色雾气笼罩群岛与航标，展示距离雾层次。", "世界环境 · 海雾 · 群岛", "小型"),
        new(ProjectTemplateId.WorldSunset, "晚霞海岸", "暖色天空下的海岛与灯塔，展示低角度日光和海面。", "世界环境 · 晚霞 · 水面", "小型"),
        new(ProjectTemplateId.WeatherRain, "季风暴雨", "强风推动的暴雨海岸，展示降雨、风向与雾气联动。", "天气 · 降雨 · 风", "小型"),
        new(ProjectTemplateId.WeatherSnow, "雪原微光", "低温雪原与冷色天空，展示降雪和微风效果。", "天气 · 降雪 · 冷光", "小型"),
        new(ProjectTemplateId.WeatherStorm, "雷暴海湾", "雷云压境的海湾灯塔，展示风暴、闪电和海面动画。", "天气 · 雷暴 · 闪电", "小型"),
        new(ProjectTemplateId.WeatherHeatHaze, "灼热荒岸", "高温荒岸与远方热浪，展示热浪扰动和稀薄雾气。", "天气 · 高温 · 热浪", "小型"),
        new(ProjectTemplateId.ProbeGiAtrium, "探针 GI 中庭", "两层回廊围出天井，顶层只留一个方形天窗，室内不点灯：打开后自动探针会自动烘焙一次，先靠实时体素间接光、再靠探针 GI 把天光带到回廊底部。", "非光追 · 体素间接光 · 探针体积 GI", "中型"),
        new(ProjectTemplateId.ProbeGiCave, "间接光洞穴", "只有洞口进光与一个洞顶竖井，主洞室、连接隧道与内室层层加深：不点灯也不用路径追踪，打开后自动探针自动烘焙一次，靠间接光显示明暗衰减。", "非光追 · 体素间接光 · 遮蔽衰减", "中型"),
        new(ProjectTemplateId.XianxiaContinent, "仙域大陆", "1024×1024 的整块修仙大陆：天柱峰、五方地脉、青云剑宗、长乐坊市、三座浮空仙岛与锁妖塔、剑冢、传送大阵等古迹共同组成可漫游的世界。", "超大型世界 · 地理 · 建筑群 · 浮空岛 · 多层叙事", "超大型"),
        new(ProjectTemplateId.Showcase, "小屋与花园", "一座有生活痕迹的小屋、井台、花圃、林木与夜间提灯。打开即可理解场景组织。", "基础建模 · 材质 · 自发光", "小型"),
        new(ProjectTemplateId.MaterialLab, "材质实验室", "把粗糙度、金属、玻璃、水和自发光样品放在同一间可比较的展厅。", "材质 · 透明 · 发光", "小型"),
        new(ProjectTemplateId.PaletteWorkshop, "调色盘工坊", "用色卡墙、螺旋看台和中央发光展台演示颜色层级，而不是堆叠孤立色块。", "调色盘 · JS / Lua 生成器", "小型"),
        new(ProjectTemplateId.SparseWorld, "灯塔与远方", "一座灯塔岛连接悬索桥与远处信号塔，地标分散在负坐标和远距离位置。", "大世界 · 稀疏存储 · 负坐标", "大型"),
        new(ProjectTemplateId.LodPlayground, "建筑细节展示场", "同一座建筑从完整细节到块状轮廓排列成渐变展廊，距离变化一眼可见。", "LOD · 场景性能 · 批量对象", "中型"),
        new(ProjectTemplateId.ProceduralTerrain, "山地湖泊", "从沙滩、湖盆、雪线到针叶林逐层过渡的山地剖面，适合观察生成结果。", "程序化 · 地形 · 大量体素", "大型"),
        new(ProjectTemplateId.MinecraftValley, "Minecraft 山谷", "湖盆、瀑布、灯笼小径和混交林组成可漫游的山谷，树木作为独立层保存。", "MC 风格 · 分层结构 · 水面 · 发光", "中型"),
        new(ProjectTemplateId.Architecture, "柱廊庭院", "围绕镜水池组织的柱廊、圆拱、台阶和铜皮穹顶，强调比例和轴线。", "建筑 · 对称 · 曲线", "中型"),
        new(ProjectTemplateId.CameraGallery, "摄影构图室", "螺旋雕塑、参照柱和三条不同视线组成小型摄影棚，每台相机都有明确任务。", "相机 · 构图 · 景深 · 关键帧动画", "中型"),
        new(ProjectTemplateId.LargeWorld, "巨塔与圣坛", "阶梯圣坛、空心巨塔、悬链拱桥与环带街区组成真正用于性能验证的远景建筑群。", "大世界 · LOD · 建筑 · 性能压力", "超大型"),
        new(ProjectTemplateId.RenderingGallery, "海湾小镇", "从近处玻璃凉亭、码头船队到远处灯塔和塔楼，形成有前景、中景、远景的海湾小镇。", "小中大规模 · 光照 · AO · 透明 · 发光 · 路径追踪", "小—大型"),
        new(ProjectTemplateId.MoonbaseOutpost, "月球科研站", "玄武岩环形坑、气密穹舱、太阳能阵列、月面车与导航信标构成一座可拆解的月球科研站。", "科幻建模 · 玻璃 · 金属 · 发光 · 分层", "中型"),
        new(ProjectTemplateId.ClockworkConservatory, "机械温室", "黄铜肋骨托起玻璃穹顶，中央古树、环形水渠、花床与机械钟芯形成冷暖交织的展示庭园。", "有机造型 · 玻璃 · 金属 · 自发光 · 剖切", "中型"),
        new(ProjectTemplateId.DesertCaravanserai, "沙漠绿洲驿站", "风蚀岩台上的拱门驿站围绕水池展开，棕榈、织棚、驮队与暖色灯笼铺出一段商路故事。", "建筑 · 地形 · 水体 · 场景叙事 · 发光", "中型"),
    ];

    /// <summary>
    /// 所有可选模板按用途分组，组内按场景规模从小到大排列
    /// </summary>
    public static IReadOnlyList<ProjectTemplateDefinition> All { get; } = Definitions
        .Select((template, index) => (template, index))
        .OrderBy(entry => CategoryRank(CategoryFor(entry.template.Id)))
        .ThenBy(entry => ScaleRank(entry.template.Scale))
        .ThenBy(entry => entry.index)
        .Select(entry => entry.template)
        .ToArray();

    /// <summary>按实际使用目的组织模板；空项目始终位于首组第一项。</summary>
    public static string CategoryFor(ProjectTemplateId id) => id switch
    {
        ProjectTemplateId.Empty or ProjectTemplateId.DefaultRoom => "入门",
        ProjectTemplateId.ProbeGiAtrium or ProjectTemplateId.ProbeGiCave => "非光追 GI",
        ProjectTemplateId.GlassShowcase or ProjectTemplateId.SunlitBath or ProjectTemplateId.MaterialLab or ProjectTemplateId.PaletteWorkshop or ProjectTemplateId.GlassStudy or
            ProjectTemplateId.CornellBox or ProjectTemplateId.SphereOptics or
            ProjectTemplateId.CloudAndFog or ProjectTemplateId.WaterStudy => "材质与渲染",
        ProjectTemplateId.WorldOcean or
            ProjectTemplateId.WorldMist or ProjectTemplateId.WorldSunset or ProjectTemplateId.WeatherRain or ProjectTemplateId.WeatherSnow or ProjectTemplateId.WeatherStorm or ProjectTemplateId.WeatherHeatHaze => "环境与天气",
        ProjectTemplateId.Humanoid or ProjectTemplateId.RobotArm or ProjectTemplateId.NeonStreet or ProjectTemplateId.SnowInn or ProjectTemplateId.EspressoBar or ProjectTemplateId.TidalPoint or
        ProjectTemplateId.Showcase or ProjectTemplateId.Architecture or ProjectTemplateId.MoonbaseOutpost or
            ProjectTemplateId.ClockworkConservatory or ProjectTemplateId.DesertCaravanserai => "建模与场景",
        ProjectTemplateId.ProceduralTerrain or ProjectTemplateId.MinecraftValley or ProjectTemplateId.SparseWorld or
            ProjectTemplateId.LargeWorld or ProjectTemplateId.RenderingGallery or ProjectTemplateId.XianxiaContinent => "地形与大世界",
        ProjectTemplateId.CameraGallery or ProjectTemplateId.LodPlayground => "相机与性能",
        _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };

    private static int CategoryRank(string category) => category switch
    {
        "入门" => 0, "非光追 GI" => 1, "建模与场景" => 2, "材质与渲染" => 3,
        "环境与天气" => 4, "地形与大世界" => 5, "相机与性能" => 6, _ => 7,
    };

    /// <summary>
    /// 规模标签的排序权重：起步最小，超大型最大；跨尺度的展示场景排在大型之后
    /// </summary>
    private static int ScaleRank(string scale) => scale switch
    {
        "起步" or "无" => 0,
        "小型" => 1,
        "中型" => 2,
        "大型" => 3,
        "小—大型" => 4,
        "超大型" => 5,
        _ => 9,
    };

    /// <summary>
    /// 返回指定模板的定义
    /// </summary>
    /// <param name="id">模板 ID</param>
    /// <returns>模板定义</returns>
    public static ProjectTemplateDefinition Get(ProjectTemplateId id) =>
        All.FirstOrDefault(template => template.Id == id) ?? All[0];

    /// <summary>
    /// 模板写盘时同时登记的内存世界，供新建项目后的预读直接复用
    /// </summary>
    /// <param name="World">写入时的世界，坐标就是写盘前的原始世界坐标</param>
    /// <param name="Minimum">写入时的包围盒最小角，读盘正是按它把坐标平移回原始世界</param>
    public readonly record struct TemplateWorldHandoff(VoxelWorld World, VoxelCoord64 Minimum);

    /// <summary>
    /// 写盘并登记内存世界，登记之后新建项目的预读不必再解析同一份文件
    /// </summary>
    /// <param name="path">目标文件</param>
    /// <param name="world">要写入的世界</param>
    /// <param name="handoff">内存世界登记表，为空时只写盘</param>
    private static void WriteWorldFile(string path, VoxelWorld world,
        IDictionary<string, TemplateWorldHandoff>? handoff = null)
    {
        LargeWorldFormat.Write(path, world);
        if (handoff is null || !world.TryGetBounds(out var minimum, out _)) return;
        handoff[Path.GetFullPath(path)] = new TemplateWorldHandoff(world, minimum);
    }

    /// <summary>
    /// 将模板资源写入新项目
    /// </summary>
    /// <param name="project">新项目</param>
    /// <param name="id">模板 ID</param>
    /// <param name="report">进度回调</param>
    /// <param name="handoff">内存世界登记表，预读可直接接管而不必读盘</param>
    public static void Populate(ProjectHandle project, ProjectTemplateId id, Action<string, float, bool>? report = null,
        IDictionary<string, TemplateWorldHandoff>? handoff = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        report?.Invoke(id == ProjectTemplateId.Empty ? "正在创建主场景…" : "正在生成示例体素模型…", .74F, true);
        var settings = CreateSettings(id);
        settings.TemplateId = id.ToString();
        if (id != ProjectTemplateId.Empty)
        {
            var materialSlots = WriteMaterials(project, id);
            WriteProjectPalette(project);
            if (id == ProjectTemplateId.PaletteWorkshop)
            {
                var folder = Path.Combine(project.AssetsPath, "Generators");
                Directory.CreateDirectory(folder);
                new GeneratorAsset { Source = GeneratorAsset.JavaScriptTemplate }
                    .Save(Path.Combine(folder, "ColorBlockJS.mvgenerator"));
                new GeneratorAsset { Language = GeneratorAsset.LuaLanguage, Source = GeneratorAsset.LuaTemplate }
                    .Save(Path.Combine(folder, "ColorBlockLua.mvgenerator"));
            }
            WriteRenderPreset(project, settings);
            if (id == ProjectTemplateId.XianxiaContinent)
            {
                Xianxia.XianxiaWorld.Populate(project, materialSlots, report);
            }
            else if (id == ProjectTemplateId.Humanoid)
            {
                Humanoid.Populate(project, settings.RenderSettings, materialSlots);
            }
            else if (id == ProjectTemplateId.RobotArm)
            {
                RobotArm.Populate(project, settings.RenderSettings, materialSlots);
            }
            else if (id is ProjectTemplateId.NeonStreet or ProjectTemplateId.SnowInn or ProjectTemplateId.SunlitBath or ProjectTemplateId.EspressoBar or ProjectTemplateId.TidalPoint)
            {
                var parts = new List<SceneModelPart>();
                var layers = id switch
                {
                    ProjectTemplateId.NeonStreet => NeonStreet.Build(),
                    ProjectTemplateId.SnowInn => SnowInn.Build(),
                    _ => StudioScenes.Build(id),
                };
                foreach (var (name, world) in layers)
                {
                    string file = name + ".mvmodel";
                    WriteWorldFile(Path.Combine(project.AssetsPath, "Worlds", file), world, handoff);
                    parts.Add(new SceneModelPart(name, name, "Assets/Worlds/" + file,
                        world.OccupiedVoxelCount, GetWorldOrigin(world)));
                }
                WriteScene(project, Get(id), parts.Sum(p => p.VoxelCount), parts[0].ModelAssetPath,
                    modelParts: parts, framingWorld: layers[0].World, materialSlots: materialSlots);
            }
            else if (id == ProjectTemplateId.MinecraftValley)
            {
                var terrain = TemplateScenes.BuildValleyTerrain();
                var trees = TemplateScenes.BuildValleyTrees(terrain);
                var modelParts = WriteTemplateModelParts(project, id, terrain, handoff);
                for (var index = 0; index < trees.Count; index++)
                {
                    var treeFile = $"Minecraft山谷_树{index + 1}.mvmodel";
                    WriteWorldFile(Path.Combine(project.AssetsPath, "Worlds", treeFile), trees[index], handoff);
                    modelParts.Add(new SceneModelPart($"树 {index + 1}", "树木",
                        "Assets/Worlds/" + treeFile, trees[index].OccupiedVoxelCount,
                        GetWorldOrigin(trees[index])));
                }

                WriteScene(project, Get(id), terrain.OccupiedVoxelCount, "Assets/Worlds/山谷分层模型.mvmodel",
                    modelParts: modelParts, framingWorld: terrain, materialSlots: materialSlots);
            }
            else if (id is ProjectTemplateId.LargeWorld or ProjectTemplateId.RenderingGallery)
            {
                var largeFileName = id == ProjectTemplateId.LargeWorld ? "超大型场景.mvworld" : "渲染体验馆.mvworld";
                var largePath = Path.Combine(project.AssetsPath, "Worlds", largeFileName);
                var world = BuildWorld(id, VoxelPalette.Build());
                WriteWorldFile(largePath, world, handoff);
                var modelParts = WriteTemplateModelParts(project, id, world, handoff);
                WriteScene(project, Get(id), world.OccupiedVoxelCount, $"Assets/Worlds/{largeFileName}",
                    cameraCount: id == ProjectTemplateId.RenderingGallery ? 3 : 1,
                    modelParts: modelParts, framingWorld: world, materialSlots: materialSlots);
            }
            else
            {
                var world = BuildWorld(id, VoxelPalette.Build());
                var modelParts = WriteTemplateModelParts(project, id, world, handoff);
                WriteScene(project, Get(id), world.OccupiedVoxelCount,
                    "Assets/Worlds/分层模型.mvmodel",
                    cameraCount: id == ProjectTemplateId.CameraGallery ? 3 : 1,
                    modelParts: modelParts,
                    framingWorld: world, materialSlots: materialSlots);
            }
        }

        ProjectLayout.EnsureDefaultScene(project);
        report?.Invoke("正在写入模板配置…", .91F, false);
        SettingsStore.SaveProject(project, settings);
    }

    /// <summary>
    /// 用外部 MagicaVoxel 单模型文件生成项目内容：写入原生体素资产，并建立只包含该模型的主场景
    /// </summary>
    /// <param name="project">已经创建好的空项目</param>
    /// <param name="voxFilePath">MagicaVoxel .vox 文件绝对路径</param>
    /// <param name="report">进度回调</param>
    /// <param name="handoff">内存世界登记表，预读可直接接管而不必读盘</param>
    /// <returns>导入的体素数</returns>
    public static int PopulateFromVox(ProjectHandle project, string voxFilePath, Action<string, float, bool>? report = null,
        IDictionary<string, TemplateWorldHandoff>? handoff = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(voxFilePath);
        report?.Invoke("正在读取 MagicaVoxel 文件…", .72F, true);
        var document = VoxFormat.ReadDocument(voxFilePath);
        var modelName = Path.GetFileNameWithoutExtension(voxFilePath).Trim();
        if (modelName.Length == 0) modelName = "导入模型";
        var safeName = ToSafeFileName(modelName);
        var multiple = document.Instances.Count > 1 || document.Models.Count > 1;
        var materialSlots = WriteVoxMaterials(project, document, safeName, modelName);
        // _trans 大于 0 的槽在渲染时要走半透明分支，体素标志必须同步，
        // 否则玻璃材质资产虽然写对了，几何仍是实心，透射与折射都不会发生。
        var translucentSlots = document.Materials
            .Where(VoxMaterialExchange.IsGlassMaterial)
            .Select(material => material.Id)
            .ToHashSet();

        report?.Invoke("正在写入项目体素资产…", .82F, true);
        // 一个模型写一份资产，多个实例共享同一份，和 MagicaVoxel 的 Reference 语义一致
        // 当前对象体素加载路径只平移资产，不会在加载时应用场景旋转。
        // 将每种模型/旋转组合烘焙为独立资产，实例仍共享相同组合。
        var baked = new Dictionary<(int Model, VoxTransform Rotation), (string Asset, int Count, VoxelCoord64 Origin, VoxelCoord64 Max)>();
        foreach (var instance in document.Instances)
        {
            var key = (instance.ModelIndex, instance.Rotation);
            if (baked.ContainsKey(key)) continue;
            var world = BuildModelWorld(document.Models[instance.ModelIndex], materialSlots, translucentSlots, instance.Rotation);
            var fileName = (multiple ? $"{safeName}_{baked.Count + 1}" : safeName) + ".mvmodel";
            var absolutePath = Path.Combine(project.AssetsPath, "Worlds", fileName);
            if (world.TryGetBounds(out var min, out var max))
            {
                LargeWorldFormat.Write(absolutePath, world);
                if (handoff is not null) handoff[Path.GetFullPath(absolutePath)] = new TemplateWorldHandoff(world, min);
            }
            else LargeWorldFormat.WriteEmpty(absolutePath);
            AssetMetaStore.EnsureMeta(absolutePath);
            baked[key] = ("Assets/Worlds/" + fileName, world.OccupiedVoxelCount, min, max);
        }

        report?.Invoke("正在生成主场景…", .90F, true);
        var layerIndexById = new Dictionary<int, int>();
        for (var index = 0; index < document.Layers.Count; index++) layerIndexById[document.Layers[index].Id] = index;
        var parts = new List<SceneModelPart>(document.Instances.Count);
        // 模型已烘焙旋转，平移后的占用包围盒并集即可精确取景，无需再合成整个世界。
        (VoxelCoord64 Min, VoxelCoord64 Max)? bounds = null;
        long totalVoxels = 0;
        foreach (var instance in document.Instances)
        {
            var name = document.Instances.Count == 1 ? modelName : instance.Name;
            var asset = baked[(instance.ModelIndex, instance.Rotation)];
            parts.Add(new SceneModelPart(name, "MagicaVoxel 导入", asset.Asset,
                asset.Count, instance.Offset + asset.Origin,
                layerIndexById.GetValueOrDefault(instance.LayerId), instance.Hidden, OrthogonalRotation.Identity,
                document.Models[instance.ModelIndex].Voxels.Select(voxel => (int)voxel.PaletteIndex)
                    .Distinct().Where(materialSlots.ContainsKey).Order()
                    .Select(slot => new MaterialSlotBinding(slot, materialSlots[slot])).ToArray()));
            totalVoxels += asset.Count;
            if (asset.Count == 0) continue;
            var min = instance.Offset + asset.Origin;
            var max = instance.Offset + asset.Max;
            bounds = bounds is { } b
                ? (new VoxelCoord64(Math.Min(b.Min.X, min.X), Math.Min(b.Min.Y, min.Y), Math.Min(b.Min.Z, min.Z)),
                   new VoxelCoord64(Math.Max(b.Max.X, max.X), Math.Max(b.Max.Y, max.Y), Math.Max(b.Max.Z, max.Z)))
                : (min, max);
        }

        var layers = document.Layers.Count == 0
            ? null
            : document.Layers.Select(layer => (layer.Name, layer.Hidden)).ToList();
        var definition = new ProjectTemplateDefinition(ProjectTemplateId.Empty, modelName,
            "由 MagicaVoxel 文件创建", "MagicaVoxel 兼容导入",
            multiple ? $"{parts.Count} 个对象" : "单模型");
        WriteScene(project, definition, (int)Math.Min(totalVoxels, int.MaxValue), baked.Values.First().Asset, cameraCount: 1,
            modelParts: parts, framingBounds: bounds, layers: layers,
            materialSlots: materialSlots);

        ProjectLayout.EnsureDefaultScene(project);
        report?.Invoke("正在写入项目设置…", .94F, false);
        var settings = CreateSettings(ProjectTemplateId.Empty);
        settings.TemplateId = "MagicaVoxel 导入";
        SettingsStore.SaveProject(project, settings);
        return (int)Math.Min(totalVoxels, int.MaxValue);
    }

    /// <summary>
    /// 将VOX材质写成共享资产，返回导入模型本地槽到资产相对路径的绑定
    /// </summary>
    private static Dictionary<int, string> WriteVoxMaterials(ProjectHandle project, VoxDocument document,
        string safeName, string modelName)
    {
        var bindings = new Dictionary<int, string>();
        if (document.Materials.Count == 0) return bindings;
        var directory = Path.Combine(project.AssetsPath, "Materials");
        Directory.CreateDirectory(directory);
        // MagicaVoxel 导出的 .vox 常把整张调色板逐格写成 MATL，其中大量条目参数完全相同；
        // 去重键必须用“生成的材质资产内容”而不是原始 MATL 字段：原始字段里
        // weight 之类不进资产，按原始字段比较会留下内容一模一样的重复文件
        var sharedByDefinition = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in document.Materials)
        {
            var slot = source.Id;
            if (slot is <= 0 or > ushort.MaxValue)
                throw new InvalidDataException($"导入材质槽超出1到65535范围：{slot}");

            // 普通材质必须显式关闭自发光，否则材质表按全局自发光处理会把整个场景照到过曝
            var asset = MaterialAsset.CreateDefault($"{modelName} 材质 {slot}");
            asset.EmissiveScale = 0F;
            if (source.Roughness >= 0F) asset.Roughness = Math.Clamp(source.Roughness, 0.01F, 1F);
            if (source.Specular >= 0F) asset.Specular = Math.Clamp(source.Specular, 0F, 1F);
            else if (source.SpecularLevel >= 0F) asset.Specular = Math.Clamp(source.SpecularLevel / 2F, 0F, 1F);

            var type = source.Type ?? string.Empty;
            var isMetal = type.Equals("_metal", StringComparison.OrdinalIgnoreCase) || source.Metal > 0F;
            // 玻璃只认显式类型或真实透射：MagicaVoxel 会给所有材质写 _ri/_ior 默认值，
            // 按折射率判定会把所有材质都变成玻璃
            var isGlass = !isMetal && (type.Equals("_glass", StringComparison.OrdinalIgnoreCase) ||
                                       source.Transmission > 0F);
            // 0.99.7 起 _ior 是相对 1 的偏移量（常见 0.3），真实折射率写在 _ri（常见 1.3）。
            // 旧文件只有 _ior 时它就是折射率本身，所以仅在缺少 _ri 时按 1 + _ior 解释。
            if (isGlass)
            {
                var refraction = source.RefractionIndex > 0F ? source.RefractionIndex
                    : source.Ior > 0F ? 1F + source.Ior : 1.5F;
                asset.Ior = Math.Clamp(refraction, 1F, 2.5F);
            }
            // _d 是介质密度，与吸收步长同量纲；旧文件的 _att 优先
            if (isGlass && source.Absorption >= 0F) asset.AbsorptionStep = Math.Clamp(source.Absorption, 0F, 8F);
            else if (isGlass && source.Density >= 0F) asset.AbsorptionStep = Math.Clamp(source.Density, 0F, 8F);

            // 半透明与金属优先看参数化字段，_type 只作为旧文件的兜底
            if (source.Metal >= 0F) asset.Metallic = Math.Clamp(source.Metal, 0F, 1F);
            if (source.Transmission >= 0F)
                asset.Opacity = Math.Clamp(1F - source.Transmission, 0F, 1F);
            // 0.99.7 的发光由「归一化强度 _emit（0~1）」乘「通量档位 _flux（1/2/4）」得到最终光输出。
            // 只取 _emit 会让低通量档的灯暗一个量级（room 示例 4 掉到 0.12），只取 _flux 又会把弱灯当成最亮。
            // 两者相乘后：强灯 2~4、弱灯 0.46~0.48，同档位横向可比。
            var emissionStrength = source.Emissive >= 0F
                ? source.Emissive
                : string.Equals(source.Type, "_emit", StringComparison.OrdinalIgnoreCase) ? 1F : -1F;
            if (emissionStrength >= 0F)
            {
                var flux = source.Flux > 0F ? source.Flux : 1F;
                asset.EmissiveScale = Math.Clamp(emissionStrength * flux, 0F, 32F);
            }
            if (string.Equals(source.MediaType, "_scatter", StringComparison.OrdinalIgnoreCase))
                asset.VolumeScattering = 1F;

            switch (type.ToLowerInvariant())
            {
                case "_metal":
                    asset.Metallic ??= 1F;
                    // 没写 _rough 的金属按镜面处理，否则会落到全局粗糙度看起来像漫反射
                    asset.Roughness ??= 0.01F;
                    break;
                case "_glass":
                    asset.Metallic ??= 0F;
                    asset.Ior ??= 1.5F;
                    break;
                case "_emit":
                    // 只有连 _emit 键都没写的老文件才落到这里，按最亮处理
                    asset.EmissiveScale ??= 1F;
                    break;
                case "_diffuse":
                    asset.Metallic ??= 0F;
                    break;
            }

            var savedName = asset.Name;
            asset.Name = string.Empty;
            var signature = JsonSerializer.Serialize(asset, MaterialSignatureJsonOptions);
            asset.Name = savedName;
            if (sharedByDefinition.TryGetValue(signature, out var sharedPath))
            {
                bindings[slot] = sharedPath;
                continue;
            }

            var baseFileName = $"{safeName}_材质{slot:000}";
            var fileName = UniqueMaterialFileName(directory, baseFileName);
            var targetPath = Path.Combine(directory, fileName);
            asset.Save(targetPath);
            var relative = "Materials/" + fileName;
            sharedByDefinition[signature] = relative;
            bindings[slot] = relative;
        }
        return bindings;
    }

    /// <summary>材质去重用的序列化选项，字段与保存格式保持一致，但不缩进以便快速比较</summary>
    private static readonly JsonSerializerOptions MaterialSignatureJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// 生成不覆盖已有文件的材质资产名
    /// </summary>
    private static string UniqueMaterialFileName(string directory, string baseFileName)
    {
        var candidate = baseFileName + ".material";
        for (var suffix = 2; File.Exists(Path.Combine(directory, candidate)); suffix++)
            candidate = $"{baseFileName}_{suffix}.material";
        return candidate;
    }


    private static VoxelWorld BuildModelWorld(VoxModel model, IReadOnlyDictionary<int, string> materialSlots,
        IReadOnlySet<int> translucentSlots, VoxTransform rotation)
    {
        var world = new VoxelWorld();
        var writer = world.CreateBulkWriter();
        foreach (var voxel in model.Voxels)
        {
            // MagicaVoxel 的半透明写在 MATL 的 _trans 里，调色板 alpha 基本都是 255。
            // 只按 alpha 判断会把玻璃导入成实心体素：渲染端不会走半透明分支，
            // 材质资产里的 opacity / ior 全部失效，被玻璃罩住的灯芯也就看不见了。
            var translucent = voxel.Color.A < 255 || translucentSlots.Contains(voxel.PaletteIndex);
            writer.Set(rotation.Apply(new VoxelCoord64(-voxel.X - 1L, voxel.Z, voxel.Y)), new VoxelValue(voxel.Color,
                materialSlots.ContainsKey(voxel.PaletteIndex) ? checked((ushort)voxel.PaletteIndex) : (ushort)0,
                translucent ? VoxelFlags.Translucent : VoxelFlags.None));
        }
        return world;
    }

    /// <summary>
    /// 把用户提供的名字转换为可用于资产文件的安全文件名
    /// </summary>
    private static string ToSafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var character in name)
        {
            builder.Append(Array.IndexOf(invalid, character) >= 0 ? '_' : character);
        }

        var result = builder.ToString().Trim().TrimEnd('.');
        return result.Length == 0 ? "导入模型" : result;
    }

    /// <summary>
    /// 构建模板对应的内存世界，供测试和编辑器初始化使用
    /// </summary>
    /// <param name="id">模板 ID</param>
    /// <param name="palette">当前调色盘</param>
    /// <returns>模板世界</returns>
    public static VoxelWorld BuildWorld(ProjectTemplateId id, Rgba32[] palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        return id switch
        {
            ProjectTemplateId.WorldOcean or ProjectTemplateId.WorldMist or ProjectTemplateId.WorldSunset or
            ProjectTemplateId.WeatherRain or ProjectTemplateId.WeatherSnow or ProjectTemplateId.WeatherStorm or
            ProjectTemplateId.WeatherHeatHaze => TemplateScenes.BuildEnvironmentIsland(id),
            ProjectTemplateId.DefaultRoom => TemplateScenes.BuildDefaultRoom(),
            ProjectTemplateId.SunlitBath or ProjectTemplateId.EspressoBar or ProjectTemplateId.TidalPoint => StudioScenes.Preview(id),
            ProjectTemplateId.SnowInn => SnowInn.Preview(),
            ProjectTemplateId.NeonStreet => NeonStreet.Preview(),
            ProjectTemplateId.Humanoid => Humanoid.Preview(),
            ProjectTemplateId.RobotArm => RobotArm.Preview(),
            ProjectTemplateId.GlassStudy => TemplateScenes.BuildGlassStudy(),
            ProjectTemplateId.GlassShowcase => TemplateScenes.BuildGlassShowcase(),
            ProjectTemplateId.CornellBox => TemplateScenes.BuildCornellBox(),
            ProjectTemplateId.SphereOptics => TemplateScenes.BuildSphereOptics(),
            ProjectTemplateId.CloudAndFog => TemplateScenes.BuildCloudAndFog(),
            ProjectTemplateId.WaterStudy => TemplateScenes.BuildWaterStudy(),
            ProjectTemplateId.Showcase => TemplateScenes.BuildCottageGarden(),
            ProjectTemplateId.MaterialLab => TemplateScenes.BuildMaterialLab(),
            ProjectTemplateId.PaletteWorkshop => TemplateScenes.BuildPaletteWorkshop(palette),
            ProjectTemplateId.SparseWorld => TemplateScenes.BuildSparseWorld(),
            ProjectTemplateId.LodPlayground => TemplateScenes.BuildLodPlayground(),
            ProjectTemplateId.ProceduralTerrain => TemplateScenes.BuildProceduralTerrain(),
            ProjectTemplateId.MinecraftValley => TemplateScenes.BuildValleyTerrain(),
            ProjectTemplateId.Architecture => TemplateScenes.BuildColonnade(),
            ProjectTemplateId.CameraGallery => TemplateScenes.BuildSculptureHall(),
            ProjectTemplateId.LargeWorld => TemplateScenes.BuildMegastructure(),
            ProjectTemplateId.RenderingGallery => TemplateScenes.BuildHarborTown(),
            ProjectTemplateId.MoonbaseOutpost => TemplateScenes.BuildMoonbaseOutpost(),
            ProjectTemplateId.ClockworkConservatory => TemplateScenes.BuildClockworkConservatory(),
            ProjectTemplateId.DesertCaravanserai => TemplateScenes.BuildDesertCaravanserai(),
            ProjectTemplateId.ProbeGiAtrium => TemplateScenes.BuildProbeAtrium(),
            ProjectTemplateId.ProbeGiCave => TemplateScenes.BuildProbeCave(),
            ProjectTemplateId.XianxiaContinent => Xianxia.XianxiaTerrain.Build().Worlds[Xianxia.XianxiaRegion.Summit],
            _ => new VoxelWorld(),
        };
    }

    /// <summary>
    /// 为模板写入配套的 .material 材质定义，槽位与场景构建器约定一致
    /// </summary>
    private static Dictionary<int, string> WriteMaterials(ProjectHandle project, ProjectTemplateId id)
    {
        if (id == ProjectTemplateId.Empty) return [];
        var directory = Path.Combine(project.AssetsPath, "Materials");
        Directory.CreateDirectory(directory);
        static (int Slot, MaterialAsset Asset) At(int slot, MaterialAsset asset) => (slot, asset);
        var materials = new List<(int Slot, MaterialAsset Asset)>
        {
            At(TemplateKit.SlotGlass, new() { Name = "清水玻璃", Roughness = .06F, Metallic = 0F, AbsorptionStep = .8F }),
            At(TemplateKit.SlotWater, new() { Name = "池水", Roughness = .08F, Metallic = 0F, AbsorptionStep = 1.4F,
                AbsorptionColor = new Rgba32(48, 118, 168) }),
            At(TemplateKit.SlotMetal, new() { Name = "抛光金属", Roughness = .12F, Metallic = 1F }),
            At(TemplateKit.SlotGlow, new() { Name = "灯与炉", EmissiveScale = 6F }),
        };
        if (id == ProjectTemplateId.NeonStreet) NeonStreet.Materials(materials);
        if (id is ProjectTemplateId.SunlitBath or ProjectTemplateId.EspressoBar or ProjectTemplateId.TidalPoint)
        {
            materials.Add(At(StudioScenes.Porcelain, new MaterialAsset { Name = "釉面", Roughness = .22F, Metallic = 0 }));
            if (id == ProjectTemplateId.SunlitBath)
            {
                materials.Add(At(StudioScenes.Mirror, new MaterialAsset { Name = "镜面", Metallic = 1, Roughness = .01F }));
                materials[1].Asset.Ior = 1.33F;
                materials[1].Asset.Opacity = .23F;
                materials[1].Asset.AbsorptionStep = .5F;
            }
        }
        if (id == ProjectTemplateId.DefaultRoom)
        {
            materials[0].Asset.Ior = 1.5F;
            materials[0].Asset.Opacity = .08F;
            materials[0].Asset.AbsorptionStep = .25F;
            materials[0].Asset.VolumeScattering = 0F;
            materials.Add(At(TemplateKit.SlotCola, new MaterialAsset { Name = "可乐",
                Roughness = .08F, Metallic = 0F, AbsorptionStep = 3F, Ior = 1.33F,
                Opacity = .8F, VolumeScattering = .08F }));
        }
        if (id is ProjectTemplateId.GlassStudy or ProjectTemplateId.CloudAndFog or ProjectTemplateId.WaterStudy)
        {
            materials.Clear();
            var opticalMaterials = new[]
            {
                At(10, new MaterialAsset { Name = "透明玻璃", Ior = 1.5F, Roughness = .02F,
                    Opacity = .05F, AbsorptionStep = .2F, VolumeScattering = 0F }),
                At(11, new MaterialAsset { Name = "毛玻璃", Ior = 1.5F, Roughness = .8F,
                    Opacity = .22F, AbsorptionStep = .3F, VolumeScattering = .12F, HazeDensity = .06F }),
                At(12, new MaterialAsset { Name = "琥珀玻璃", Ior = 1.5F, Roughness = .04F,
                    Opacity = .85F, AbsorptionStep = 6F, VolumeScattering = 0F,
                    AbsorptionColor = new Rgba32(250, 155, 45) }),
                At(13, new MaterialAsset { Name = "薄雾", Ior = 1F, Roughness = .9F,
                    Opacity = .32F, AbsorptionStep = .05F, HazeDensity = .12F, VolumeScattering = .65F,
                    ScatteringColor = new Rgba32(218, 228, 236) }),
                At(14, new MaterialAsset { Name = "云朵", Ior = 1F, Roughness = 1F,
                    Opacity = .65F, AbsorptionStep = .05F, HazeDensity = .32F, VolumeScattering = .9F,
                    ScatteringColor = new Rgba32(244, 246, 250) }),
                At(16, new MaterialAsset { Name = "浓雾", Ior = 1F, Roughness = 1F,
                    Opacity = .75F, AbsorptionStep = .05F, HazeDensity = .45F, VolumeScattering = .85F,
                    ScatteringColor = new Rgba32(211, 222, 232) }),
                At(15, new MaterialAsset { Name = "清水", Ior = 1.33F, Roughness = .03F,
                    Opacity = .18F, AbsorptionStep = .4F, VolumeScattering = .03F,
                    AbsorptionColor = new Rgba32(155, 218, 229) }),
            };
            materials.AddRange(opticalMaterials.Where(material => id switch
            {
                ProjectTemplateId.GlassStudy => material.Slot is >= 10 and <= 12,
                ProjectTemplateId.CloudAndFog => material.Slot is 13 or 14 or 16,
                _ => material.Slot == 15,
            }));
        }
        if (id == ProjectTemplateId.SphereOptics)
            materials.Add(At(10, new MaterialAsset { Name = "实验玻璃", Ior = 1.5F, Roughness = .02F,
                Opacity = .08F, AbsorptionStep = .3F, VolumeScattering = 0F }));
        if (id == ProjectTemplateId.GlassShowcase)
        {
            // 15 个展品各用一个独立材质槽，方便在场景里逐个对象调参比对
            var showcaseMaterials = new (int Slot, string Name, MaterialAsset Asset)[]
            {
                (20, "透明平板玻璃", new() { Ior = 1.5F, Roughness = .02F, Opacity = .05F, AbsorptionStep = .2F }),
                (21, "毛玻璃", new() { Ior = 1.5F, Roughness = .85F, Opacity = .2F, AbsorptionStep = .3F,
                    VolumeScattering = .15F, HazeDensity = .06F }),
                (22, "厚玻璃砖", new() { Ior = 1.52F, Roughness = .04F, Opacity = .12F, AbsorptionStep = .5F }),
                (23, "玻璃透镜球", new() { Ior = 1.6F, Roughness = .01F, Opacity = .06F, AbsorptionStep = .2F }),
                (24, "玻璃圆柱", new() { Ior = 1.5F, Roughness = .05F, Opacity = .1F, AbsorptionStep = .25F }),
                (25, "完美镜面", new() { Metallic = 1F, Roughness = .005F }),
                (26, "拉丝金属", new() { Metallic = 1F, Roughness = .35F }),
                (27, "半透明玻璃", new() { Ior = 1.5F, Roughness = .05F, Opacity = .5F }),
                (28, "发光玻璃", new() { Ior = 1.5F, Roughness = .08F, Opacity = .2F, EmissiveScale = 3F }),
                (29, "双层玻璃", new() { Ior = 1.5F, Roughness = .02F, Opacity = .05F, AbsorptionStep = .2F }),
                (30, "棱镜阶梯", new() { Ior = 1.7F, Roughness = .02F, Opacity = .1F }),
                (31, "红色吸收玻璃", new() { Ior = 1.5F, Roughness = .04F, Opacity = .85F,
                    AbsorptionStep = 5F, AbsorptionColor = new Rgba32(250, 70, 60) }),
                (32, "绿色吸收玻璃", new() { Ior = 1.5F, Roughness = .04F, Opacity = .85F,
                    AbsorptionStep = 5F, AbsorptionColor = new Rgba32(70, 190, 120) }),
                (33, "琥珀吸收玻璃", new() { Ior = 1.5F, Roughness = .04F, Opacity = .85F,
                    AbsorptionStep = 5F, AbsorptionColor = new Rgba32(240, 170, 70) }),
                (34, "蓝色吸收玻璃", new() { Ior = 1.5F, Roughness = .04F, Opacity = .85F,
                    AbsorptionStep = 5F, AbsorptionColor = new Rgba32(80, 140, 235) }),
            };
            foreach (var (slot, name, asset) in showcaseMaterials)
            {
                asset.Name = name;
                materials.Add(At(slot, asset));
            }
        }
        if (id == ProjectTemplateId.MaterialLab)
        {
            materials.AddRange(MaterialPresetLibrary.LabMaterials());
            for (var step = 0; step < 5; step++)
            {
                materials.Add(At(5 + step, new MaterialAsset
                {
                    Name = $"粗糙度阶梯 {step + 1}",
                    Roughness = .05F + step * .22F,
                    Metallic = .2F,
                }));
            }
        }

        var bindings = new Dictionary<int, string>();
        foreach (var (slot, material) in materials)
        {
            var fileName = $"{material.Name}.material";
            material.Save(Path.Combine(directory, fileName));
            bindings[slot] = "Materials/" + fileName;
        }
        return bindings;
    }

    private static void WriteProjectPalette(ProjectHandle project)
    {
        PaletteFormat.Save(Path.Combine(project.AssetsPath, "Palettes", EditorPalettes.ProjectPaletteName),
            VoxelPalette.Build());
    }

    private static void WriteRenderPreset(ProjectHandle project, ProjectSettingsDocument settings)
    {
        var fileName = string.IsNullOrWhiteSpace(settings.DefaultRenderPreset)
            ? "默认.mvrenderpreset"
            : SanitizeFileName(settings.DefaultRenderPreset) + ".mvrenderpreset";
        settings.RenderSettings.SaveTo(Path.Combine(project.AssetsPath, "RenderPresets", fileName));
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value.Trim().Select(character => invalid.Contains(character) ? '_' : character).ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? "默认" : sanitized;
    }

    /// <summary>
    /// 创建模板对应的项目级配置
    /// </summary>
    /// <param name="id">模板 ID</param>
    /// <returns>项目配置</returns>
    private static ProjectSettingsDocument CreateSettings(ProjectTemplateId id)
    {
        var settings = ProjectSettingsDocument.CreateDefault();
        settings.TemplateId = id.ToString();
        switch (id)
        {
            // 两个非光追 GI 模板共用一套配置：不开路径追踪与硬件光追，
            // 照明完全交给天光、实时体素间接光与探针体积 GI
            case ProjectTemplateId.ProbeGiAtrium:
            case ProjectTemplateId.ProbeGiCave:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderSettings.PathTracingEnabled = false;
                // 模板要展示纯 Compute 的非光追链路，显式退出自动硬件加速
                settings.RenderSettings.HardwareRayTracingAuto = false;
                settings.RenderSettings.UseHardwareRayTracing = false;
                settings.RenderSettings.SunDirectLighting = true;
                settings.RenderSettings.SunEnabled = true;
                settings.RenderSettings.SunElevationDegrees = id == ProjectTemplateId.ProbeGiCave ? 46F : 62F;
                settings.RenderSettings.SunAzimuthDegrees = 210F;
                settings.RenderSettings.SunIntensity = 1.35F;
                // 环境光压低一些，实时体素间接光与探针 GI 的补光才有可比的差别
                settings.RenderSettings.SkyAmbient = id == ProjectTemplateId.ProbeGiCave ? .34F : .4F;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .9F;
                settings.RenderSettings.AoPower = 1.3F;
                // 实时通道的 AO 与体素间接光都是每帧少量射线估计，采样数给足才不毛糙
                settings.RenderSettings.AoSamples = 8;
                settings.RenderSettings.VoxelIndirectLightSamples = 4;
                settings.RenderSettings.ShadowSamples = 6;
                settings.RenderSettings.RealtimeAntiAliasingSamples = 4;
                // 探针按高画质烘焙：方向翻倍、探针更密、平滑两次
                settings.RenderSettings.ProbeBakeRays = 96;
                settings.RenderSettings.ProbeBakeMaxProbes = 98304;
                settings.RenderSettings.ProbeBakeSmoothing = 2;
                settings.RenderSettings.EmissiveVoxels = false;
                settings.RenderSettings.ShowWater = false;
                settings.RenderSettings.ShowGround = false;
                settings.RenderSettings.FogDensity = 0F;
                settings.RenderSettings.SceneBackgroundColor = new Vector3(.03F, .035F, .042F);
                settings.RenderSettings.Tone = ToneCurve.AcesNarkowicz;
                settings.RenderSettings.Exposure = .15F;
                settings.RenderSettings.Brightness = 1.02F;
                settings.RenderSettings.ColorContrast = 1.06F;
                // 抖动是为断带准备的逐像素噪声，观察间接光时只会让画面更像噪点
                settings.RenderSettings.Dither = false;
                settings.RenderSettings.CameraFovDegrees = 62F;
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.WorldOcean:
            case ProjectTemplateId.WorldMist:
            case ProjectTemplateId.WorldSunset:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderSettings.ShowGround = false;
                settings.RenderSettings.ShowWater = true;
                settings.RenderSettings.WaterHeight = 2F;
                settings.RenderSettings.WaterWaveSize = id == ProjectTemplateId.WorldMist ? .2F : .6F;
                settings.RenderSettings.WaterWaveLength = id == ProjectTemplateId.WorldSunset ? 12F : 18F;
                settings.RenderSettings.WaterRoughness = .12F;
                settings.RenderSettings.WaterColor = id == ProjectTemplateId.WorldSunset
                    ? new Vector3(.18F, .28F, .36F) : new Vector3(.07F, .32F, .42F);
                settings.RenderSettings.SunElevationDegrees = id == ProjectTemplateId.WorldSunset ? 12F : 38F;
                if (id == ProjectTemplateId.WorldMist)
                {
                    settings.RenderSettings.FogDensity = .012F;
                    settings.RenderSettings.FogStart = 12F;
                    settings.RenderSettings.FogColor = new Vector3(.68F, .76F, .78F);
                    settings.RenderSettings.FogMaxOpacity = .8F;
                    // 雾海群岛作为高度雾与体积散射的示范：低处浓、高处淡，
                    // 太阳方向有前向光晕，实时通道用 8 步抖动步进得到体积光柱。
                    settings.RenderSettings.FogHeight = 4F;
                    settings.RenderSettings.FogHeightFalloff = .035F;
                    settings.RenderSettings.FogAnisotropy = .7F;
                    settings.RenderSettings.FogSunScatterStrength = 1.2F;
                    settings.RenderSettings.FogSkyFogStrength = .65F;
                    settings.RenderSettings.FogVolumetricSteps = 8;
                    settings.RenderSettings.FogNoiseStrength = .35F;
                    settings.RenderSettings.FogNoiseScale = .05F;
                    settings.RenderSettings.FogNoiseSpeed = .4F;
                }
                if (id == ProjectTemplateId.WorldSunset)
                {
                    settings.RenderSettings.SkyTop = new Vector3(.22F, .27F, .48F);
                    settings.RenderSettings.SkyHorizon = new Vector3(.95F, .55F, .34F);
                    settings.RenderSettings.SunColor = new Vector3(1F, .68F, .43F);
                    settings.RenderSettings.AmbientTint = .3F;
                }
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.WeatherRain:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderSettings.ShowGround = false;
                settings.RenderSettings.ShowWater = true;
                settings.RenderSettings.WaterHeight = 2F;
                settings.RenderSettings.WaterAnimationEnabled = true;
                settings.RenderSettings.WaterAnimationSpeed = 1.35F;
                settings.RenderSettings.WaterFlowDirection = new Vector2(-.9F, .4F);
                settings.RenderSettings.WaterDetailStrength = .72F;
                settings.RenderSettings.SunElevationDegrees = 28F;
                settings.RenderSettings.SunAzimuthDegrees = 205F;
                settings.RenderSettings.FogDensity = .006F;
                settings.RenderSettings.FogStart = 10F;
                settings.RenderSettings.FogColor = new Vector3(.46F, .52F, .58F);
                settings.RenderSettings.FogMaxOpacity = .72F;
                settings.RenderSettings.WeatherWindStrength = 2.2F;
                settings.RenderSettings.WeatherWindDirection = 205F;
                settings.RenderSettings.WeatherRainIntensity = .9F;
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.WeatherSnow:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderSettings.ShowGround = true;
                settings.RenderSettings.ShowWater = false;
                settings.RenderSettings.SunElevationDegrees = 18F;
                settings.RenderSettings.SunAzimuthDegrees = 120F;
                settings.RenderSettings.SkyTop = new Vector3(.34F, .42F, .58F);
                settings.RenderSettings.SkyHorizon = new Vector3(.72F, .8F, .9F);
                settings.RenderSettings.SunColor = new Vector3(.72F, .82F, 1F);
                settings.RenderSettings.AmbientTint = .62F;
                settings.RenderSettings.FogDensity = .004F;
                settings.RenderSettings.FogColor = new Vector3(.72F, .8F, .9F);
                settings.RenderSettings.WeatherWindStrength = .7F;
                settings.RenderSettings.WeatherWindDirection = 120F;
                settings.RenderSettings.WeatherSnowIntensity = .85F;
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.WeatherStorm:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderSettings.ShowGround = false;
                settings.RenderSettings.ShowWater = true;
                settings.RenderSettings.WaterHeight = 2F;
                settings.RenderSettings.WaterAnimationEnabled = true;
                settings.RenderSettings.WaterAnimationSpeed = 1.8F;
                settings.RenderSettings.WaterFlowDirection = new Vector2(-.75F, .66F);
                settings.RenderSettings.WaterDetailStrength = .95F;
                settings.RenderSettings.WaterSpecularStrength = .88F;
                settings.RenderSettings.SunEnabled = true;
                settings.RenderSettings.SunElevationDegrees = 22F;
                settings.RenderSettings.SunAzimuthDegrees = 240F;
                settings.RenderSettings.SkyTop = new Vector3(.06F, .08F, .14F);
                settings.RenderSettings.SkyHorizon = new Vector3(.25F, .29F, .36F);
                settings.RenderSettings.SunColor = new Vector3(.5F, .58F, .72F);
                settings.RenderSettings.FogDensity = .014F;
                settings.RenderSettings.FogStart = 8F;
                settings.RenderSettings.FogColor = new Vector3(.2F, .24F, .3F);
                settings.RenderSettings.FogMaxOpacity = .88F;
                settings.RenderSettings.WeatherWindStrength = 3.2F;
                settings.RenderSettings.WeatherWindDirection = 240F;
                settings.RenderSettings.WeatherRainIntensity = 1F;
                settings.RenderSettings.WeatherStormIntensity = .95F;
                settings.RenderSettings.WeatherLightningFrequency = 1.8F;
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.WeatherHeatHaze:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderSettings.ShowGround = true;
                settings.RenderSettings.ShowWater = true;
                settings.RenderSettings.WaterHeight = 1.5F;
                settings.RenderSettings.WaterAnimationEnabled = true;
                settings.RenderSettings.WaterAnimationSpeed = .55F;
                settings.RenderSettings.WaterFlowDirection = new Vector2(.8F, .2F);
                settings.RenderSettings.SunElevationDegrees = 72F;
                settings.RenderSettings.SunAzimuthDegrees = 148F;
                settings.RenderSettings.SkyTop = new Vector3(.34F, .55F, .82F);
                settings.RenderSettings.SkyHorizon = new Vector3(.96F, .72F, .42F);
                settings.RenderSettings.SunColor = new Vector3(1F, .72F, .38F);
                settings.RenderSettings.AmbientTint = .38F;
                settings.RenderSettings.FogDensity = .002F;
                settings.RenderSettings.FogStart = 24F;
                settings.RenderSettings.FogColor = new Vector3(.86F, .64F, .42F);
                settings.RenderSettings.WeatherWindStrength = .45F;
                settings.RenderSettings.WeatherWindDirection = 148F;
                settings.RenderSettings.WeatherHeatHaze = .85F;
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.CornellBox:
                settings.DefaultRenderPreset = "康奈尔盒光照";
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.ShowGround = false;
                settings.RenderSettings.SunEnabled = false;
                settings.RenderSettings.EmissiveVoxels = true;
                settings.RenderSettings.EmissiveIntensity = 12F;
                settings.RenderSettings.PathMaxAccumulatedSamples = 256;
                settings.RenderSettings.MaxBounces = 8;
                break;
            case ProjectTemplateId.SphereOptics:
            case ProjectTemplateId.GlassStudy:
            case ProjectTemplateId.CloudAndFog:
            case ProjectTemplateId.WaterStudy:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.TransmissiveAbsorption = 1F;
                break;
            case ProjectTemplateId.SparseWorld:
                settings.DefaultRenderPreset = "大世界稀疏预览";
                settings.RenderSettings.SunElevationDegrees = 26F;
                settings.RenderSettings.SunAzimuthDegrees = 118F;
                settings.RenderSettings.SkyAmbient = .5F;
                settings.RenderSettings.EmissiveIntensity = 14F;
                break;
            case ProjectTemplateId.MinecraftValley:
                settings.DefaultRenderPreset = "Minecraft 山谷";
                settings.RenderSettings.SunElevationDegrees = 34F;
                settings.RenderSettings.SunAzimuthDegrees = 128F;
                settings.RenderSettings.ShadowSoftness = .1F;
                settings.RenderSettings.ShadowSamples = 4;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .82F;
                settings.RenderSettings.AoPower = 1.2F;
                settings.RenderSettings.SkyAmbient = .5F;
                settings.RenderSettings.EmissiveIntensity = 12F;
                settings.RenderSettings.TransmissiveAbsorption = .3F;
                settings.RenderSettings.Tone = ToneCurve.Reinhard;
                settings.RenderSettings.Exposure = .12F;
                break;
            case ProjectTemplateId.LodPlayground:
                settings.DefaultRenderPreset = Get(id).Name;
                break;
            case ProjectTemplateId.Humanoid:
                settings.DefaultRenderPreset = Get(id).Name;
                Humanoid.Light(settings.RenderSettings);
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.RobotArm:
                settings.DefaultRenderPreset = Get(id).Name;
                RobotArm.Light(settings.RenderSettings);
                settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                break;
            case ProjectTemplateId.SunlitBath:
            case ProjectTemplateId.EspressoBar:
            case ProjectTemplateId.TidalPoint:
            case ProjectTemplateId.NeonStreet:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderAspectPresets.Add(new() { Id = "studio32", Name = "3:2", Width = 3, Height = 2 });
                settings.RenderAspectPresetId = "studio32";
                settings.RenderResolutionPresets.Add(new() { Id = "studio", Name = "1500 × 1000", Width = 1500, Height = 1000 });
                settings.RenderResolutionPresetId = "studio";
                if (id == ProjectTemplateId.NeonStreet)
                {
                    NeonStreet.Light(settings.RenderSettings);
                    settings.ExportRenderSettings = settings.RenderSettings.CloneForExport();
                }
                else StudioScenes.Light(id, settings.RenderSettings);
                break;
            case ProjectTemplateId.SnowInn:
                settings.DefaultRenderPreset = Get(id).Name;
                settings.RenderAspectPresets.Add(new() { Id = "portrait34", Name = "3:4", Width = 3, Height = 4 });
                settings.RenderAspectPresetId = "portrait34";
                settings.RenderResolutionPresets.Add(new() { Id = "snow", Name = "1200 × 1600", Width = 1200, Height = 1600 });
                settings.RenderResolutionPresetId = "snow";
                SnowInn.Light(settings.RenderSettings);
                break;
            case ProjectTemplateId.Showcase:
                settings.DefaultRenderPreset = "基础展示";
                settings.RenderSettings.SunElevationDegrees = 38F;
                settings.RenderSettings.SunAzimuthDegrees = 132F;
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathSamplesPerFrame = 2;
                settings.RenderSettings.PathMaxAccumulatedSamples = 384;
                settings.RenderSettings.ShadowSoftness = .08F;
                settings.RenderSettings.ShadowSamples = 4;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .78F;
                settings.RenderSettings.AoPower = 1.15F;
                settings.RenderSettings.SkyAmbient = .48F;
                settings.RenderSettings.Tone = ToneCurve.Reinhard;
                settings.RenderSettings.Exposure = .15F;
                settings.RenderSettings.PathDenoising = true;
                settings.RenderSettings.PathDenoiseStrength = .62F;
                settings.RenderSettings.EmissiveIntensity = 14F;
                settings.RenderSettings.TransmissiveAbsorption = .6F;
                break;
            case ProjectTemplateId.MaterialLab:
                settings.DefaultRenderPreset = "材质实验";
                settings.RenderSettings.SunElevationDegrees = 44F;
                settings.RenderSettings.SunAzimuthDegrees = 150F;
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathSamplesPerFrame = 2;
                settings.RenderSettings.PathMaxAccumulatedSamples = 512;
                settings.RenderSettings.ShadowSoftness = .04F;
                settings.RenderSettings.ShadowSamples = 4;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .88F;
                settings.RenderSettings.AoPower = 1.25F;
                settings.RenderSettings.SkyAmbient = .36F;
                settings.RenderSettings.AmbientTint = .12F;
                settings.RenderSettings.PathRoughness = .3F;
                settings.RenderSettings.PathMetalness = .28F;
                settings.RenderSettings.PathSpecularF0 = .08F;
                settings.RenderSettings.TransmissiveAbsorption = .42F;
                settings.RenderSettings.EmissiveIntensity = 3F;
                settings.RenderSettings.PathDenoiseStrength = .65F;
                break;
            case ProjectTemplateId.PaletteWorkshop:
                settings.DefaultRenderPreset = "调色盘材质展示";
                settings.RenderSettings.PathMaxAccumulatedSamples = 256;
                settings.RenderSettings.PaletteShading = true;
                settings.RenderSettings.Saturation = 1.12F;
                settings.RenderSettings.ColorContrast = 1.08F;
                settings.RenderSettings.Brightness = 1.02F;
                settings.RenderSettings.HueShiftDegrees = 6F;
                settings.RenderSettings.Tone = ToneCurve.Linear;
                break;
            case ProjectTemplateId.ProceduralTerrain:
                settings.DefaultRenderPreset = "山地湖泊";
                settings.RenderSettings.SunElevationDegrees = 30F;
                settings.RenderSettings.SunAzimuthDegrees = 118F;
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathMaxAccumulatedSamples = 384;
                settings.RenderSettings.ShadowSoftness = .1F;
                settings.RenderSettings.ShadowSamples = 5;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .9F;
                settings.RenderSettings.SkyAmbient = .52F;
                settings.RenderSettings.Tone = ToneCurve.Filmic;
                settings.RenderSettings.Exposure = -.15F;
                settings.RenderSettings.PathDenoiseStrength = .64F;
                settings.RenderSettings.TransmissiveAbsorption = .4F;
                break;
            case ProjectTemplateId.Architecture:
                settings.DefaultRenderPreset = "建筑光照";
                settings.RenderSettings.SunElevationDegrees = 42F;
                settings.RenderSettings.SunAzimuthDegrees = 140F;
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathMaxAccumulatedSamples = 448;
                settings.RenderSettings.ShadowSoftness = .07F;
                settings.RenderSettings.ShadowSamples = 5;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .95F;
                settings.RenderSettings.AoPower = 1.4F;
                settings.RenderSettings.PathRoughness = .24F;
                settings.RenderSettings.PathMetalness = .08F;
                settings.RenderSettings.Tone = ToneCurve.AcesNarkowicz;
                settings.RenderSettings.PathDenoiseStrength = .66F;
                settings.RenderSettings.TransmissiveAbsorption = .5F;
                break;
            case ProjectTemplateId.CameraGallery:
                settings.DefaultRenderPreset = "多相机景深";
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathMaxAccumulatedSamples = 384;
                settings.RenderSettings.CameraFovDegrees = 42F;
                settings.RenderSettings.DepthOfField = true;
                settings.RenderSettings.ApertureRadius = .06F;
                settings.RenderSettings.FocusDistance = 24F;
                settings.RenderSettings.Tone = ToneCurve.Reinhard;
                settings.RenderSettings.PathDenoiseStrength = .68F;
                settings.RenderSettings.EmissiveIntensity = 16F;
                break;
            case ProjectTemplateId.LargeWorld:
                settings.DefaultRenderPreset = "超大型场景性能验证";
                settings.RenderSettings.PathMaxAccumulatedSamples = 128;
                settings.RenderSettings.EmissiveIntensity = 12F;
                break;
            case ProjectTemplateId.MoonbaseOutpost:
                settings.DefaultRenderPreset = "月面冷光";
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathMaxAccumulatedSamples = 512;
                settings.RenderSettings.SunElevationDegrees = 28F;
                settings.RenderSettings.SunAzimuthDegrees = 208F;
                settings.RenderSettings.SkyAmbient = .26F;
                settings.RenderSettings.AmbientTint = .16F;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .48F;
                settings.RenderSettings.EmissiveIntensity = 10F;
                settings.RenderSettings.TransmissiveAbsorption = .32F;
                settings.RenderSettings.Tone = ToneCurve.AcesNarkowicz;
                settings.RenderSettings.Exposure = .18F;
                break;
            case ProjectTemplateId.ClockworkConservatory:
                settings.DefaultRenderPreset = "温室午后";
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathMaxAccumulatedSamples = 512;
                settings.RenderSettings.SunElevationDegrees = 48F;
                settings.RenderSettings.SunAzimuthDegrees = 136F;
                settings.RenderSettings.SkyAmbient = .48F;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .78F;
                settings.RenderSettings.EmissiveIntensity = 16F;
                settings.RenderSettings.TransmissiveAbsorption = .25F;
                settings.RenderSettings.Tone = ToneCurve.Reinhard;
                break;
            case ProjectTemplateId.DesertCaravanserai:
                settings.DefaultRenderPreset = "绿洲蓝调时刻";
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathMaxAccumulatedSamples = 512;
                settings.RenderSettings.SunElevationDegrees = 8F;
                settings.RenderSettings.SunAzimuthDegrees = 252F;
                settings.RenderSettings.SkyTop = new Vector3(.055F, .09F, .2F);
                settings.RenderSettings.SkyHorizon = new Vector3(.72F, .39F, .23F);
                settings.RenderSettings.SkyAmbient = .36F;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .9F;
                settings.RenderSettings.EmissiveIntensity = 22F;
                settings.RenderSettings.TransmissiveAbsorption = .24F;
                settings.RenderSettings.Tone = ToneCurve.Filmic;
                settings.RenderSettings.Exposure = .28F;
                break;
            case ProjectTemplateId.XianxiaContinent:
                settings.DefaultRenderPreset = "仙域 · 九霄晨曦";
                settings.RenderSettings.ShowGround = false;
                settings.RenderSettings.SunElevationDegrees = 38F;
                settings.RenderSettings.SunAzimuthDegrees = 116F;
                settings.RenderSettings.SunIntensity = 1.28F;
                settings.RenderSettings.SunColor = new Vector3(1F, .87F, .72F);
                settings.RenderSettings.SkyTop = new Vector3(.30F, .48F, .72F);
                settings.RenderSettings.SkyHorizon = new Vector3(.72F, .82F, .92F);
                settings.RenderSettings.SkyAmbient = .8F;
                settings.RenderSettings.AmbientTint = .2F;
                settings.RenderSettings.ShadowSoftness = .1F;
                settings.RenderSettings.ShadowSamples = 6;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .9F;
                settings.RenderSettings.AoPower = 1.32F;
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathSamplesPerFrame = 2;
                settings.RenderSettings.PathMaxAccumulatedSamples = 640;
                settings.RenderSettings.MaxBounces = 6;
                settings.RenderSettings.PathDenoising = true;
                settings.RenderSettings.PathDenoiseStrength = .66F;
                settings.RenderSettings.PathRoughness = .2F;
                settings.RenderSettings.PathMetalness = .1F;
                settings.RenderSettings.PathSpecularF0 = .05F;
                settings.RenderSettings.EmissiveVoxels = true;
                settings.RenderSettings.EmissiveIntensity = 6F;
                settings.RenderSettings.TransmissiveAbsorption = .34F;
                settings.RenderSettings.BloomEnabled = true;
                settings.RenderSettings.BloomIntensity = .2F;
                settings.RenderSettings.BloomThreshold = 1.05F;
                settings.RenderSettings.BloomRadius = 14F;
                settings.RenderSettings.Tone = ToneCurve.AcesNarkowicz;
                settings.RenderSettings.Exposure = .24F;
                settings.RenderSettings.Saturation = 1.12F;
                settings.RenderSettings.ColorContrast = 1F;
                settings.RenderSettings.Brightness = 1.02F;
                settings.RenderSettings.WhiteBalance = 5200F;
                settings.RenderSettings.Vignette = .18F;
                settings.RenderSettings.CameraFovDegrees = 46F;
                settings.RenderSettings.Dither = true;
                settings.RenderSettings.RadianceClamp = 8F;
                settings.RenderSettings.SunDirectLighting = true;
                settings.RenderSettings.AutoPerformanceScaling = false;
                break;
            case ProjectTemplateId.RenderingGallery:
                settings.DefaultRenderPreset = "全效果展示";
                settings.RenderSettings.ShowGround = true;
                settings.RenderSettings.GroundColor = new Vector3(.18F, .24F, .30F);
                settings.RenderSettings.SunElevationDegrees = 24F;
                settings.RenderSettings.SunAzimuthDegrees = 122F;
                settings.RenderSettings.SkyTop = new Vector3(.08F, .18F, .38F);
                settings.RenderSettings.SkyHorizon = new Vector3(.62F, .72F, .88F);
                settings.RenderSettings.SkyAmbient = .55F;
                settings.RenderSettings.AmbientOcclusionEnabled = true;
                settings.RenderSettings.AoStrength = .95F;
                settings.RenderSettings.AoPower = 1.35F;
                settings.RenderSettings.ShadowSoftness = .12F;
                settings.RenderSettings.ShadowSamples = 5;
                settings.RenderSettings.PathTracingEnabled = true;
                settings.RenderSettings.PathMaxAccumulatedSamples = 768;
                settings.RenderSettings.MaxBounces = 7;
                settings.RenderSettings.PathDenoising = true;
                settings.RenderSettings.PathDenoiseStrength = .68F;
                settings.RenderSettings.EmissiveVoxels = true;
                settings.RenderSettings.EmissiveIntensity = 20F;
                settings.RenderSettings.TransmissiveAbsorption = .28F;
                settings.RenderSettings.DepthOfField = true;
                settings.RenderSettings.ApertureRadius = .045F;
                settings.RenderSettings.FocusDistance = 36F;
                settings.RenderSettings.SceneBackgroundColor = new Vector3(.02F, .025F, .05F);
                settings.RenderSettings.Saturation = 1.08F;
                settings.RenderSettings.ColorContrast = 1.12F;
                settings.RenderSettings.Brightness = 1.02F;
                settings.RenderSettings.HueShiftDegrees = -3F;
                settings.RenderSettings.Tone = ToneCurve.AcesNarkowicz;
                settings.RenderSettings.Exposure = .2F;
                settings.RenderSettings.WhiteBalance = 5600F;
                settings.RenderSettings.Vignette = .22F;
                settings.RenderSettings.Dither = true;
                settings.RenderSettings.PathSamplesPerFrame = 2;
                settings.RenderSettings.PathRoughness = .2F;
                settings.RenderSettings.PathMetalness = .15F;
                settings.RenderSettings.PathSpecularF0 = .06F;
                settings.RenderSettings.RussianRouletteThreshold = .003F;
                settings.RenderSettings.RadianceClamp = 28F;
                settings.RenderSettings.SunDirectLighting = true;
                settings.RenderSettings.CameraFovDegrees = 48F;
                break;
        }

        settings.Normalize();
        return settings;
    }

    /// <summary>
    /// 保存模板的场景索引文件
    /// </summary>
    /// <param name="project">项目句柄</param>
    /// <param name="template">模板定义</param>
    /// <param name="voxelCount">体素数量</param>
    private static void WriteScene(ProjectHandle project, ProjectTemplateDefinition template, int voxelCount,
        string modelAssetPath = "Assets/Worlds/主世界.mvmodel", int cameraCount = 1,
        IReadOnlyList<(string Name, string ModelAssetPath, int VoxelCount, VoxelCoord64 Position)>? layerParts = null,
        IReadOnlyList<SceneModelPart>? modelParts = null,
        VoxelWorld? framingWorld = null,
        (VoxelCoord64 Min, VoxelCoord64 Max)? framingBounds = null,
        IReadOnlyList<(string Name, bool Hidden)>? layers = null,
        IReadOnlyDictionary<int, string>? materialSlots = null)
    {
        var bindings = materialSlots?.OrderBy(item => item.Key)
            .Select(item => new MaterialSlotBinding(item.Key, item.Value)).ToArray() ?? [];
        var scene = new SceneDocument { Name = template.Name };
        scene.Environment.CaptureFrom(CreateSettings(template.Id).RenderSettings);
        var graph = new SceneGraph(scene);
        if (modelParts is not null)
        {
            ApplyImportLayers(scene, layers);
            foreach (var modelPart in modelParts)
            {
                var modelObject = graph.Add(modelPart.Name,
                    transform: TransformComponent.FromGrid(new GridTransform(
                        modelPart.Position, modelPart.Rotation ?? OrthogonalRotation.Identity)));
                modelObject.LayerIndex = Math.Clamp(modelPart.LayerIndex, 0, Math.Max(0, scene.LayerNames.Count - 1));
                modelObject.Visible = !modelPart.Hidden;
                modelObject.Components.Add(CreateModelComponent(
                    modelPart.ModelAssetPath, modelPart.VoxelCount, template.Id.ToString(), modelPart.Part,
                    modelPart.MaterialSlots ?? bindings));
            }
            if (template.Id == ProjectTemplateId.DefaultRoom)
            {
                // 父子关系仅整理对象与可见性，模型体素仍各自保存在独立资产中。
                var byName = scene.Objects.ToDictionary(item => item.Name, StringComparer.Ordinal);
                foreach (var (childName, parentName) in new[]
                {
                    ("纸杯", "桌子"), ("可乐", "纸杯"),
                    ("碟子", "桌子"), ("饼干", "碟子"),
                    ("壁画", "地板与墙壁"), ("墙壁插座", "地板与墙壁"),
                    ("插排与电线", "墙壁插座"),
                })
                {
                    if (byName.TryGetValue(childName, out var child) && byName.TryGetValue(parentName, out var parent))
                        graph.SetParent(child.Id, parent.Id);
                }
            }
        }
        else
        {
            var parts = GetTemplateParts(template.Id);
            var modelOrigin = GetWorldOrigin(framingWorld);
            for (var index = 0; index < parts.Count; index++)
            {
                var (name, part, position) = parts[index];
                var placement = new VoxelCoord64(
                    position.X + modelOrigin.X,
                    position.Y + modelOrigin.Y,
                    position.Z + modelOrigin.Z);
                var modelObject = graph.Add(name,
                    transform: TransformComponent.FromGrid(new GridTransform(placement, OrthogonalRotation.Identity)));
                modelObject.Components.Add(CreateModelComponent(
                    modelAssetPath, voxelCount, template.Id.ToString(), part, bindings));
            }
        }

        if (layerParts is not null)
        {
            foreach (var (name, assetPath, count, position) in layerParts)
            {
                var layerObject = graph.Add(name,
                    transform: TransformComponent.FromGrid(new GridTransform(position, OrthogonalRotation.Identity)));
                layerObject.Components.Add(CreateModelComponent(
                    assetPath, count, template.Id.ToString(), "分层对象", bindings));
            }
        }

        if (framingBounds is null && framingWorld is not null && framingWorld.TryGetBounds(out var min, out var max))
            framingBounds = (min, max);
        var (center, distance) = GetFraming(framingBounds);
        var lightObject = graph.Add("主光照", transform: TransformComponent.FromFree(new FreeTransform(
            new Double3(center.X, center.Y + distance * .8D, center.Z), Quaternion.Identity)));
        lightObject.Components.Add(SceneComponentTypes.CreateLight(LightComponentData.Default));
        var positions = new[]
        {
            new Double3(center.X + distance * .38D, center.Y + distance * .48D, center.Z + distance),
            new Double3(center.X - distance * 1.05D, center.Y + distance * .32D, center.Z + distance * .25D),
            new Double3(center.X + distance * .18D, center.Y + distance * .72D, center.Z - distance * 1.1D),
        };
        if (template.Id == ProjectTemplateId.CornellBox)
            positions[0] = new Double3(center.X, center.Y, center.Z + distance * 1.25D);
        var target = new Vector3((float)center.X, (float)center.Y, (float)center.Z);
        // 两个非光追 GI 模板要站在室内看间接光，不能像其他模板那样从外部俯视
        if (template.Id == ProjectTemplateId.ProbeGiAtrium)
        {
            positions[0] = new Double3(20D, 15D, 20D);
            target = new Vector3(-8F, 8F, -12F);
        }
        else if (template.Id == ProjectTemplateId.ProbeGiCave)
        {
            // 站在主洞室后壁朝洞口看：竖井与洞口两处光源，地面亮度离它们越远越暗
            positions[0] = new Double3(center.X - 2D, 11D, 32D);
            target = new Vector3((float)center.X, 9F, (float)(center.Z + 24D));
        }
        if (template.Id == ProjectTemplateId.SunlitBath)
        {
            positions[0] = new Double3(67, 98, 148);
            target = new Vector3(-2, 81, 1);
        }
        if (template.Id == ProjectTemplateId.NeonStreet)
        {
            positions[0] = new Double3(3, 15, 112);
            target = new Vector3(0, 18, 3);
        }
        if (template.Id == ProjectTemplateId.EspressoBar)
        {
            positions[0] = new Double3(47, 89, 176);
            target = new Vector3(-3, 32, 8);
        }
        if (template.Id == ProjectTemplateId.TidalPoint)
        {
            positions[0] = new Double3(0, 112, 244);
            target = new Vector3(0, 56, 0);
        }
        if (template.Id == ProjectTemplateId.SnowInn)
        {
            positions[0] = new Double3(119, 104, 181);
            target = new Vector3(0, 26, 6);
        }
        if (template.Id == ProjectTemplateId.GlassShowcase)
        {
            // 展台是横向长厅，默认斜俯视会把两侧展品挤出画面，改为正面略高机位一次看完
            positions[0] = new Double3(center.X, center.Y + distance * .12D, center.Z + distance * .62D);
            target = new Vector3((float)center.X, (float)(center.Y - 2D), (float)(center.Z - 6D));
        }

        for (var index = 0; index < Math.Clamp(cameraCount, 1, positions.Length); index++)
        {
            var position = positions[index];
            var cameraPosition = new Vector3((float)position.X, (float)position.Y, (float)position.Z);
            var forward = target - cameraPosition;
            if (forward.LengthSquared() < 0.0001F)
                forward = -Vector3.UnitZ;
            else
                forward = Vector3.Normalize(forward);
            var cameraObject = graph.Add(index == 0 ? "主相机" : $"相机 {index + 1}",
                transform: TransformComponent.FromFree(new FreeTransform(
                    position, CreateCameraRotation(forward, Vector3.UnitY))));
            if (index == 0 && template.Id == ProjectTemplateId.CameraGallery)
            {
                const string asset = "Assets/Animations/CameraSlide.mvanim.json";
                var clip = new AnimationClip { Name = "CameraSlide", LengthFrames = 120 };
                clip.VisibleParameters.Add("Transform.Position");
                var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
                foreach (int frame in new[] { 0, 60, 120 })
                {
                    var offset = frame == 60 ? (float)distance * .14F : 0F;
                    clip.Keyframes.Add(new AnimationKeyframe
                    {
                        ObjectId = cameraObject.Id.ToString(), ComponentType = "Transform", Parameter = "Position",
                        Frame = frame, Values = AnimationValueCodec.FromVector(cameraPosition + right * offset),
                        LeftCurve = new() { Mode = AnimationInterpolation.Smooth },
                        RightCurve = new() { Mode = AnimationInterpolation.Smooth }
                    });
                }
                var path = Path.Combine(project.RootPath, asset);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                AtomicFile.WriteText(path, JsonSerializer.Serialize(clip));
                cameraObject.Components.Add(SceneComponentTypes.CreateAnimation(new AnimationComponentData { ClipAsset = asset }));
            }
            cameraObject.Components.Add(template.Id is ProjectTemplateId.ProbeGiAtrium or ProjectTemplateId.ProbeGiCave
                ? SceneComponentTypes.CreateCamera(CameraComponentData.Default with
                {
                    FieldOfViewDegrees = 62F,
                    PostProcess = CreateProbeGiPostProcess(),
                })
                : template.Id is ProjectTemplateId.NeonStreet or ProjectTemplateId.SnowInn or ProjectTemplateId.SunlitBath or ProjectTemplateId.EspressoBar or ProjectTemplateId.TidalPoint
                    ? SceneComponentTypes.CreateCamera(CameraComponentData.Default with { FieldOfViewDegrees = 40F })
                    : SceneComponentTypes.CreateCamera());
        }
        if (template.Id is ProjectTemplateId.ProbeGiAtrium or ProjectTemplateId.ProbeGiCave)
        {
            // 探针体积盖住整个可游览范围并打开自动烘焙，进入项目后即可直接烘焙
            var probeCenter = center;
            var spanX = 32D;
            var spanY = 32D;
            var spanZ = 32D;
            if (framingBounds is (var probeMin, var probeMax))
            {
                spanX = Math.Max(8D, probeMax.X - probeMin.X + 1D);
                spanY = Math.Max(8D, probeMax.Y - probeMin.Y + 1D);
                spanZ = Math.Max(8D, probeMax.Z - probeMin.Z + 1D);
                probeCenter = new Double3(
                    (probeMin.X + probeMax.X + 1) * .5D,
                    (probeMin.Y + probeMax.Y + 1) * .5D,
                    (probeMin.Z + probeMax.Z + 1) * .5D);
            }

            var probeObject = graph.Add("自动探针",
                transform: TransformComponent.FromFree(new FreeTransform(probeCenter, Quaternion.Identity)));
            probeObject.Components.Add(SceneComponentTypes.CreateProbeVolume(new ProbeVolumeComponentData(
                0F, 0F, 0F, (float)spanX, (float)spanY, (float)spanZ, 1F, AutoBake: true, Editing: false, "")));
        }
        SceneSerializer.Save(Path.Combine(project.AssetsPath, ProjectLayout.DefaultScenePath), scene);
    }

    /// <summary>
    /// 非光追 GI 模板的相机后处理栈：把体素间接光与探针 GI 调到一眼可见的强度
    /// </summary>
    /// <remarks>
    /// 覆盖项目默认值，只保留与本主题相关的效果；景深等会干扰观察的项一律关闭
    /// </remarks>
    /// <returns>带 GI 强化的后处理栈</returns>
    private static CameraPostProcessStack CreateProbeGiPostProcess()
    {
        var stack = new CameraPostProcessStack { OverrideProjectDefaults = true };
        stack.Effects.Clear();
        stack.Effects.Add(new CameraPostProcessEffect
        {
            Type = CameraPostProcessEffectType.AmbientOcclusion, Intensity = .85F, Radius = 2F, Samples = 8,
        });
        stack.Effects.Add(new CameraPostProcessEffect
        {
            Type = CameraPostProcessEffectType.VoxelIndirectLight, Intensity = 1.15F, Radius = 9F, Samples = 4,
        });
        stack.Effects.Add(new CameraPostProcessEffect
        {
            Type = CameraPostProcessEffectType.ProbeVolumeGi, Intensity = 1.25F, Radius = 12F, Samples = 1,
        });
        stack.Effects.Add(new CameraPostProcessEffect
        {
            Type = CameraPostProcessEffectType.Vignette, Enabled = true, Intensity = .1F, Radius = .8F,
        });
        stack.Effects.Add(new CameraPostProcessEffect
        {
            Type = CameraPostProcessEffectType.DepthOfField, Enabled = false,
        });
        return stack;
    }

    private readonly record struct SceneModelPart(
        string Name, string Part, string ModelAssetPath, int VoxelCount, VoxelCoord64 Position,
        int LayerIndex = 0, bool Hidden = false, OrthogonalRotation? Rotation = null,
        MaterialSlotBinding[]? MaterialSlots = null);

    /// <summary>
    /// 创建模型组件并保存本地槽绑定，材质参数仅由共享资产提供
    /// </summary>
    internal static ComponentRecord CreateModelComponent(string model, int voxelCount, string template,
        string part, MaterialSlotBinding[] materialSlots)
    {
        var component = SceneComponentTypes.CreateVoxelModel(model, voxelCount, template, part);
        SceneComponentTypes.WriteVoxelModel(component,
            SceneComponentTypes.ReadVoxelModel(component) with { MaterialSlots = materialSlots });
        return component;
    }

    /// <summary>
    /// 写入模板拆分后的独立模型，并返回场景层级所需的模型组件数据。
    /// 主世界完整文件仍保留在 Worlds 下作为可导出/备份资产，但场景不再让多个对象重复引用它。
    /// </summary>
    /// <param name="id">模板 ID</param>
    /// <param name="world">要拆分的完整世界</param>
    /// <param name="handoff">内存世界登记表，预读可直接接管而不必读盘</param>
    private static List<SceneModelPart> WriteTemplateModelParts(ProjectHandle project,
        ProjectTemplateId id, VoxelWorld world, IDictionary<string, TemplateWorldHandoff>? handoff = null)
    {
        var result = new List<SceneModelPart>();
        var prefix = id == ProjectTemplateId.Showcase ? "小屋与花园" : Get(id).Name;
        long totalVoxels = 0;
        foreach (var (name, part, partWorld) in TemplateScenes.BuildParts(id, world))
        {
            if (partWorld.OccupiedVoxelCount == 0) continue;
            var fileName = $"{prefix}_{name}.mvmodel";
            var path = Path.Combine(project.AssetsPath, "Worlds", fileName);
            WriteWorldFile(path, partWorld, handoff);
            totalVoxels += partWorld.OccupiedVoxelCount;
            result.Add(new SceneModelPart(name, part, "Assets/Worlds/" + fileName,
                partWorld.OccupiedVoxelCount, GetWorldOrigin(partWorld)));
        }

        // 模板的层级必须是真正的分件，而不是写出一个完整模型再复制多个对象。
        // 这里在生成阶段硬失败，避免以后新增模板时悄悄退化成单体引用。
        if (result.Count < 2)
            throw new InvalidOperationException($"模板 {id} 未生成至少两个独立模型层");
        if (totalVoxels != world.OccupiedVoxelCount)
            throw new InvalidOperationException(
                $"模板 {id} 的分件体素数量不守恒：分件 {totalVoxels:N0}，原世界 {world.OccupiedVoxelCount:N0}");
        if (result.Select(item => item.ModelAssetPath)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count)
            throw new InvalidOperationException($"模板 {id} 生成了重复的模型资产路径");

        return result;
    }

    private static (Double3 Center, double Distance) GetFraming((VoxelCoord64 Min, VoxelCoord64 Max)? bounds)
    {
        if (bounds is not (var minimum, var maximum))
            return (new Double3(0D, 4D, 0D), 24D);

        var center = new Double3(
            (minimum.X + maximum.X) * .5D,
            (minimum.Y + maximum.Y) * .5D,
            (minimum.Z + maximum.Z) * .5D);
        var span = Math.Max(maximum.X - minimum.X, Math.Max(maximum.Y - minimum.Y, maximum.Z - minimum.Z));
        return (center, Math.Max(24D, span * 1.35D));
    }

    /// <summary>
    /// 获取模型文件局部坐标对应的世界原点。
    /// 大世界格式把负坐标平移到从零开始保存，场景对象必须用此偏移恢复原始世界位置。
    /// </summary>
    private static VoxelCoord64 GetWorldOrigin(VoxelWorld? world)
    {
        return world is not null && world.TryGetBounds(out var minimum, out _)
            ? minimum
            : VoxelCoord64.Zero;
    }

    /// <summary>
    /// 把 MagicaVoxel 的图层映射成场景图层：第 0 层固定为默认层，
    /// 被隐藏的图层一并记入 HiddenLayerNames，保留原文件的显隐意图。
    /// </summary>
    private static void ApplyImportLayers(SceneDocument scene, IReadOnlyList<(string Name, bool Hidden)>? layers)
    {
        if (layers is not { Count: > 0 }) return;
        scene.LayerNames = ["默认", .. layers.Skip(1).Select(layer => layer.Name)];
        scene.HiddenLayerNames = [.. scene.LayerNames.Where((_, index) => index < layers.Count && layers[index].Hidden)];
    }

    private static IReadOnlyList<(string Name, string Part, VoxelCoord64 Position)> GetTemplateParts(ProjectTemplateId id)
    {
        return id switch
        {
            ProjectTemplateId.Showcase =>
            [
                ("小屋", "房屋", new VoxelCoord64(0, 0, 0)),
                ("左侧树木", "左侧树木", new VoxelCoord64(-6, 0, 5)),
                ("右侧树木", "右侧树木", new VoxelCoord64(8, 0, -5)),
                ("石板小路", "小路", new VoxelCoord64(0, 0, 12)),
                ("门口提灯", "提灯", new VoxelCoord64(3, 0, 8)),
            ],
            ProjectTemplateId.MaterialLab => [("材质实验区", "材质实验区", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.PaletteWorkshop => [("调色盘展示台", "调色盘展示台", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.SparseWorld => [("远距离地标群", "地标群", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.LodPlayground => [("LOD 建筑组", "建筑组", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.ProceduralTerrain => [("山地湖泊", "地形", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.MinecraftValley => [("地形", "地形", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.Architecture => [("柱廊庭院", "建筑", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.CameraGallery => [("多相机构图场景", "场景", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.LargeWorld => [("超大型建筑群", "建筑群", new VoxelCoord64(0, 0, 0))],
            ProjectTemplateId.RenderingGallery => [("渲染体验馆", "全效果展示", new VoxelCoord64(0, 0, 0))],
            _ => [],
        };
    }

    /// <summary>
    /// 为模板相机创建朝向指定视线的自由旋转
    /// </summary>
    /// <param name="forward">相机视线方向</param>
    /// <param name="up">相机上方向</param>
    /// <returns>相机自由旋转</returns>
    internal static Quaternion CreateCameraRotation(Vector3 forward, Vector3 up)
    {
        forward = Vector3.Normalize(forward);
        up = Vector3.Normalize(up);
        var right = Vector3.Normalize(Vector3.Cross(forward, up));
        up = Vector3.Normalize(Vector3.Cross(right, forward));
        return Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero, forward, up));
    }
}

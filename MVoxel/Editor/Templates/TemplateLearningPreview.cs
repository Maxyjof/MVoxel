using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Editor.Templates;

/// <summary>模板实际几何的正交色彩缩略图；后台串行生成，缓存像素，不保留大型世界。</summary>
internal static class TemplateLearningPreview
{
    private const int Width = 180;
    private const int Height = 108;
    private static readonly Dictionary<ProjectTemplateId, Task<uint[]>> Cache = [];
    private static readonly SemaphoreSlim Builder = new(1, 1);

    internal static void Draw(ProjectTemplateId id)
    {
        if (id != ProjectTemplateId.Empty)
        {
            if (!Cache.TryGetValue(id, out var task))
            {
                task = Task.Run(async () =>
                {
                    await Builder.WaitAsync().ConfigureAwait(false);
                    try { return Build(id); }
                    catch (Exception exception)
                    {
                        MVoxelLog.Error($"模板缩略图生成失败：{id}", exception);
                        return Array.Empty<uint>();
                    }
                    finally { Builder.Release(); }
                });
                Cache[id] = task;
            }
            var origin = ImGui.GetCursorScreenPos();
            var size = new Vector2(Math.Clamp(ImGui.GetContentRegionAvail().X, 1F, ImGui.GetFontSize() * 18), 0F);
            size.Y = size.X * Height / Width;
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(origin, origin + size, 0xff25201b, 4F);
            if (task.IsCompletedSuccessfully && task.Result.Length == Width * Height)
            {
                var pixels = task.Result;
                var step = size / new Vector2(Width, Height);
                for (var y = 0; y < Height; y++)
                for (var x = 0; x < Width; x++)
                {
                    if (pixels[y * Width + x] == 0) continue;
                    var start = origin + new Vector2(x, y) * step;
                    draw.AddRectFilled(start, start + step, pixels[y * Width + x]);
                }
            }
            else draw.AddText(origin + new Vector2(12F, 12F), 0xffdddddd,
                task.IsCompleted ? UiText.Get("预览不可用，仍可创建项目") : UiText.Get("正在后台生成模板预览…"));
            ImGui.Dummy(size);
        }
        DrawSteps(id);
    }

    internal static void DrawSteps(ProjectTemplateId id)
    {
        ImGui.SeparatorText(UiText.Get("三步练习"));
        var steps = Steps(id);
        for (var index = 0; index < steps.Length; index++) ImGui.TextWrapped($"{index + 1}. {steps[index]}");
        ImGui.SeparatorText(UiText.Get("进阶练习"));
        ImGui.TextWrapped(FollowUp(id));
    }

    internal static string FollowUp(ProjectTemplateId id) => id switch
    {
        ProjectTemplateId.Empty => UiText.Get("导入 OBJ、STL、GLB 或 glTF，比较实体体素化与表面壳。"),
        ProjectTemplateId.DefaultRoom => UiText.Get("在层级移动桌子，检查纸杯和饼干是否跟随，再用 Ctrl+Z 撤销。"),
        ProjectTemplateId.Showcase => UiText.Get("把小屋导出为 .mvmodel，导入另一个项目时一并复制材质定义。"),
        ProjectTemplateId.SnowInn => UiText.Get("在时间轴为降雪强度添加关键帧，预览从晴到雪的变化。"),
        ProjectTemplateId.SunlitBath => UiText.Get("关闭镜前灯模型，比较自发光与太阳光对脸部的影响。"),
        ProjectTemplateId.EspressoBar => UiText.Get("在物理相机中调整光圈与对焦距离，对比景深和曝光。"),
        ProjectTemplateId.TidalPoint => UiText.Get("将云层移到独立图层，用相机的图层遮罩排除它。"),
        ProjectTemplateId.CornellBox => UiText.Get("保持主相机不动，比较不同反弹次数下的墙面染色。"),
        ProjectTemplateId.SphereOptics => UiText.Get("改变金属球的粗糙度，对比高光的面积与亮度。"),
        ProjectTemplateId.GlassStudy => UiText.Get("在同一角度比较实时透明近似和路径追踪折射。"),
        ProjectTemplateId.GlassShowcase => UiText.Get("固定相机和曝光，只改一个材质槽，比较相邻展品。"),
        ProjectTemplateId.CloudAndFog => UiText.Get("保持环境雾不变，单独修改云朵材质的体积散射。"),
        ProjectTemplateId.WaterStudy => UiText.Get("比较水体的吸收颜色与体素基础色对池底的不同影响。"),
        ProjectTemplateId.WorldOcean => UiText.Get("打开水面动画，改变流向，观察波峰与倒影。"),
        ProjectTemplateId.WorldMist => UiText.Get("比较距离雾与高度衰减，观察同一座塔的塔顶和塔基。"),
        ProjectTemplateId.WorldSunset => UiText.Get("用当前相机分别导出 PNG 和 HDR，比较后期调整空间。"),
        ProjectTemplateId.WeatherRain => UiText.Get("试着给模型增加积水投射组件，对比迎雨面和遮挡处。"),
        ProjectTemplateId.WeatherSnow => UiText.Get("添加积雪投射组件，检查斜屋顶与平地上的覆盖差异。"),
        ProjectTemplateId.WeatherStorm => UiText.Get("把雷暴强度变化放到时间轴，导出一段 MP4。"),
        ProjectTemplateId.WeatherHeatHaze => UiText.Get("保持画面比例不变，比较不同热浪强度下的远景轮廓。"),
        ProjectTemplateId.ProbeGiAtrium => UiText.Get("移动遮挡物后重新烘焙，比较天窗下与走廊中的亮度。"),
        ProjectTemplateId.ProbeGiCave => UiText.Get("添加带阴影的聚光灯，改变锥角和配光曲线。"),
        ProjectTemplateId.XianxiaContinent => UiText.Get("将一处分区保存为独立项目副本，再练习跨层级整理。"),
        ProjectTemplateId.MaterialLab => UiText.Get("用仅换色模式重绘不同材质，确认透明和发光标记保留。"),
        ProjectTemplateId.PaletteWorkshop => UiText.Get("在教学文档打开插件开发，比较生成器、一次性脚本和常驻插件的用途。"),
        ProjectTemplateId.SparseWorld => UiText.Get("导出 .mvworld 保留原生体素，另导出 .vox 比较分区文件。"),
        ProjectTemplateId.LodPlayground => UiText.Get("在副本中调整 LOD 距离和预烘焙选项，比较切换位置。"),
        ProjectTemplateId.ProceduralTerrain => UiText.Get("用布尔减法切出隧道，再用切面检查内部。"),
        ProjectTemplateId.MinecraftValley => UiText.Get("导入自己的 Minecraft Java 存档或 .schem 结构，与示例的树木分层比较。"),
        ProjectTemplateId.Architecture => UiText.Get("创建曲线，沿路径布置重复构件，比较间距与朝向。"),
        ProjectTemplateId.CameraGallery => UiText.Get("将相机片段加入时间轴，比较线性、平滑和贝塞尔插值，再导出 MP4。"),
        ProjectTemplateId.LargeWorld => UiText.Get("框选一处细节，按颜色筛选后移动选区，检查撤销和重做。"),
        ProjectTemplateId.RenderingGallery => UiText.Get("为不同相机覆盖后处理设置，对比辉光和色调映射。"),
        ProjectTemplateId.MoonbaseOutpost => UiText.Get("在副本中给月面车添加动画组件，录制两帧体素变化。"),
        ProjectTemplateId.ClockworkConservatory => UiText.Get("新建独立对象添加树生成器，调整树冠并与展厅植株比较。"),
        ProjectTemplateId.DesertCaravanserai => UiText.Get("用瓷砖铺设组件制作重复地砖，再通过兼容导出比较 .qb 与 .vox。"),
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    internal static string[] Steps(ProjectTemplateId id) => id switch
    {
        ProjectTemplateId.CornellBox => [UiText.Get("观察红绿墙、顶灯和中性方块"), UiText.Get("比较墙面附近的间接光与阴影"), UiText.Get("提高采样并观察噪声收敛")],
        ProjectTemplateId.SphereOptics => [UiText.Get("观察玻璃球后的棋盘变化"), UiText.Get("比较金属球和玻璃球的反射"), UiText.Get("调整材质参数并等待采样收敛")],
        ProjectTemplateId.GlassStudy => [UiText.Get("观察透明、有色和毛玻璃后的棋盘"), UiText.Get("选择材质资产调整粗糙度和折射率"), UiText.Get("切到渲染视图等待采样并比较")],
        ProjectTemplateId.CloudAndFog => [UiText.Get("选择薄雾或云朵并观察背景"), UiText.Get("在材质中调整雾化密度和散射色"), UiText.Get("切换渲染视图观察体积效果")],
        ProjectTemplateId.WaterStudy => [UiText.Get("观察浅水和深水下的棋盘"), UiText.Get("选择清水材质调整吸收和折射率"), UiText.Get("切换渲染视图比较池底与水面")],
        ProjectTemplateId.DefaultRoom => [UiText.Get("在层级中选择桌椅、杯子或壁画"), UiText.Get("展开纸杯对象并选择可乐"), UiText.Get("切换渲染视图，Ctrl+S 保存项目")],
        ProjectTemplateId.XianxiaContinent => [UiText.Get("在层级中选择山体、宗门或浮空岛并聚焦"), UiText.Get("锁定一个分件，取色并修改局部体素"), UiText.Get("切换场景相机，保存项目并导出画面")],
        ProjectTemplateId.MaterialLab => [UiText.Get("选择玻璃、金属与发光样品并取色"), UiText.Get("从笔刷材质进入共享材质，比较粗糙度与透明度"), UiText.Get("切到渲染视图，保存并导出 PNG")],
        ProjectTemplateId.SparseWorld => [UiText.Get("在层级中选择远距离地标并聚焦"), UiText.Get("锁定地标，观察远近移动与编辑归属"), UiText.Get("打开信息统计，保存并导出选中地标")],
        ProjectTemplateId.LodPlayground => [UiText.Get("比较不同建筑的细节层级"), UiText.Get("手动开关场景 LOD 并移动相机比较"), UiText.Get("通过信息统计比较工作集，再保存配置")],
        ProjectTemplateId.ProceduralTerrain => [UiText.Get("切面查看地形内部的材质层"), UiText.Get("锁定地形模型，使用球形笔刷修改局部"), UiText.Get("关闭切面，保存并导出地形模型")],
        ProjectTemplateId.MinecraftValley => [UiText.Get("在层级中隐藏一棵独立树木"), UiText.Get("显示并锁定树木，添加树叶方块"), UiText.Get("对比地形与树木归属，保存并导出树模型")],
        ProjectTemplateId.Architecture => [UiText.Get("选择立柱或拱廊，观察对象组织"), UiText.Get("锁定部件，用直线或长方体工具补建"), UiText.Get("切换渲染观察材质，保存并导出")],
        ProjectTemplateId.LargeWorld => [UiText.Get("从层级聚焦中央圣坛或高塔"), UiText.Get("开信息统计，比较导航和局部编辑的耗时"), UiText.Get("锁定一个模型进行小范围编辑，再保存导出")],
        ProjectTemplateId.RenderingGallery => [UiText.Get("分别选择近景船只、中景建筑和远景灯塔"), UiText.Get("取样透明或发光体素并观察材质"), UiText.Get("切换相机，保存并导出最终画面")],
        ProjectTemplateId.MoonbaseOutpost => [UiText.Get("隐藏穹舱，观察内部与太阳能阵列"), UiText.Get("锁定月面车或阵列，取色后局部搭建"), UiText.Get("恢复显隐，保存并导出相机画面")],
        ProjectTemplateId.ClockworkConservatory => [UiText.Get("用切面查看玻璃穹顶与机械骨架"), UiText.Get("选择花床，取样颜色并修改局部植物"), UiText.Get("退出切面，比较玻璃与黄铜的渲染并导出")],
        ProjectTemplateId.DesertCaravanserai => [UiText.Get("选择拱廊、棕榈与织棚并逐一隐藏"), UiText.Get("锁定建筑，用相同材质增添一个模块"), UiText.Get("调整渲染构图，保存并导出绿洲场景")],
        ProjectTemplateId.ProbeGiAtrium => [UiText.Get("切到渲染视图，等自动烘焙跑完再看室内亮度"), UiText.Get("打开窗口 → 渲染 → 探针体积，比较自动烘焙与手动重烘"), UiText.Get("调整体素间接光强度与半径，观察补光差别")],
        ProjectTemplateId.ProbeGiCave => [UiText.Get("沿着洞穴向深处移动，比较地面亮度衰减"), UiText.Get("在渲染配置中调整体素间接光强度与半径"), UiText.Get("在探针体积窗口手动重烘一次，比较探针 GI 的补光效果")],
        ProjectTemplateId.SnowInn => [UiText.Get("切换主相机，选择 3:4 画幅"), UiText.Get("调整环境中的雪花形状和风向"), UiText.Get("对焦门廊，比较前景松枝的虚化")],
        ProjectTemplateId.SunlitBath => [UiText.Get("在渲染窗口启用路径追踪"), UiText.Get("增大镜面粗糙度，观察眼睛的倒影"), UiText.Get("转动太阳，比较窗影与雾中光束")],
        ProjectTemplateId.EspressoBar => [UiText.Get("用吸管比较金属和釉面材质"), UiText.Get("按材质槽批量修改杯子颜色"), UiText.Get("移动焦点，比较杯沿和后排咖啡罐")],
        ProjectTemplateId.TidalPoint => [UiText.Get("隐藏浪花模型，辨认静态体素海面"), UiText.Get("调整雾起点，比较远礁与海崖"), UiText.Get("切换晴海灯塔模板，比较动态水面")],
        ProjectTemplateId.GlassShowcase => [UiText.Get("在展台找到平板、棱镜和镜面"), UiText.Get("分别调整两种玻璃的吸收色"), UiText.Get("开关透射阴影，比较地面颜色")],
        ProjectTemplateId.WorldOcean => [UiText.Get("打开环境中的水面设置"), UiText.Get("提高水位，观察栈桥台阶被淹没"), UiText.Get("改变波长和粗糙度，观察倒影")],
        ProjectTemplateId.WorldMist => [UiText.Get("对比灯塔与远处航标的清晰度"), UiText.Get("把雾起点移到两个地标之间"), UiText.Get("改变密度，保留近景的对比度")],
        ProjectTemplateId.WorldSunset => [UiText.Get("降低太阳高度，观察塔影方向"), UiText.Get("调整地平线颜色与水面反射"), UiText.Get("降低曝光，保留高光层次")],
        ProjectTemplateId.WeatherRain => [UiText.Get("对照栈桥立柱观察雨线"), UiText.Get("改变风向，比较雨线倾角"), UiText.Get("降低降雨强度，观察航标能见度")],
        ProjectTemplateId.WeatherSnow => [UiText.Get("观察松树上的静态积雪"), UiText.Get("在环境中混合两种雪花形状"), UiText.Get("改变风力，观察飘雪与屋顶积雪的区别")],
        ProjectTemplateId.WeatherStorm => [UiText.Get("在渲染窗口观察海湾与塔灯"), UiText.Get("调节闪电频率和风暴强度"), UiText.Get("改变水面流向与动画速度")],
        ProjectTemplateId.WeatherHeatHaze => [UiText.Get("用远处航标作为轮廓参照"), UiText.Get("从零逐渐提高热浪强度"), UiText.Get("关闭热浪，区分折射扰动和雾气")],
        ProjectTemplateId.CameraGallery => [UiText.Get("选择主相机，打开动画窗口"), UiText.Get("播放 CameraSlide，修改第 60 帧的位置"), UiText.Get("比较三台相机，批量导出 PNG")],
        ProjectTemplateId.PaletteWorkshop => [UiText.Get("从色卡取样，用 Shift+B 保存笔刷"), UiText.Get("新建模型，在生成器窗口打开 ColorBlockJS"), UiText.Get("修改颜色并运行，撤销后换用 Lua 示例")],
        ProjectTemplateId.Showcase => [UiText.Get("选择小屋并展开层级"), UiText.Get("把一个部件保存为预制体并重复放置"), UiText.Get("比较实例修改、应用和还原")],
        ProjectTemplateId.Empty => [UiText.Get("创建模型，按 H 放置几何体"), UiText.Get("按 T 展开表面，用 P 绘制曲线"), UiText.Get("添加相机和光照，按 Ctrl+S 保存")],
        _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };

    private static uint[] Build(ProjectTemplateId id)
    {
        // 室内场景的正交全景会被外墙遮住。优先使用随程序打包的主相机图。
        var file = Path.Combine(AppContext.BaseDirectory, "Editor", "Brand", $"Preview{id}.png");
        if (File.Exists(file) && AppBranding.TryLoadPngPixels(file, out var rgba, out var w, out var h)
            && w <= Width && h <= Height)
        {
            var image = new uint[Width * Height];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                image[(y + (Height - h) / 2) * Width + x + (Width - w) / 2] =
                    BitConverter.ToUInt32(rgba, (y * w + x) * 4);
            return image;
        }
        var world = ProjectTemplateCatalog.BuildWorld(id, VoxelPalette.Build());
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var cell in world.EnumerateOccupied())
        {
            var p = cell.Coordinate;
            var x = (p.X - (double)p.Z) * .7071;
            var y = (p.X + (double)p.Z) * .35355 - p.Y * .866;
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        var pixels = new uint[Width * Height];
        if (!double.IsFinite(minX)) return pixels;
        var scale = Math.Min((Width - 12) / Math.Max(1, maxX - minX), (Height - 12) / Math.Max(1, maxY - minY));
        var depths = Enumerable.Repeat(double.NegativeInfinity, Width * Height).ToArray();
        var offsetX = (Width - (maxX - minX) * scale) / 2;
        var offsetY = (Height - (maxY - minY) * scale) / 2;
        var radius = Math.Clamp((int)Math.Ceiling(scale * .65), 1, 6);
        foreach (var cell in world.EnumerateOccupied())
        {
            var p = cell.Coordinate;
            var x = (int)Math.Round(((p.X - (double)p.Z) * .7071 - minX) * scale + offsetX);
            var y = (int)Math.Round(((p.X + (double)p.Z) * .35355 - p.Y * .866 - minY) * scale + offsetY);
            var depth = p.X + (double)p.Z + p.Y;
            var c = cell.Value.Color;
            var color = (uint)(c.R | c.G << 8 | c.B << 16) | 0xff000000U;
            for (var dy = -radius; dy <= radius; dy++)
            for (var dx = -radius; dx <= radius; dx++)
            {
                var px = x + dx; var py = y + dy;
                if (px < 0 || px >= Width || py < 0 || py >= Height) continue;
                var index = py * Width + px;
                if (depth < depths[index]) continue;
                depths[index] = depth;
                pixels[index] = color;
            }
        }
        return pixels;
    }
}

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
            var size = new Vector2(Math.Min(360F, ImGui.GetContentRegionAvail().X), 0F);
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
        ImGui.SeparatorText(UiText.Get("三步练习"));
        var steps = Steps(id);
        for (var index = 0; index < steps.Length; index++) ImGui.TextWrapped($"{index + 1}. {steps[index]}");
    }

    internal static string[] Steps(ProjectTemplateId id) => id switch
    {
        ProjectTemplateId.Empty => [UiText.Get("在层级中创建模型对象"), UiText.Get("绘制体素并添加光照和相机"), UiText.Get("Ctrl+S 保存项目")],
        ProjectTemplateId.CornellBox => [UiText.Get("观察红绿墙、顶灯和中性方块"), UiText.Get("比较墙面附近的间接光与阴影"), UiText.Get("提高采样并观察噪声收敛")],
        ProjectTemplateId.SphereOptics => [UiText.Get("观察玻璃球后的棋盘变化"), UiText.Get("比较金属球和玻璃球的反射"), UiText.Get("调整材质参数并等待采样收敛")],
        ProjectTemplateId.GlassStudy => [UiText.Get("观察透明、有色和毛玻璃后的棋盘"), UiText.Get("选择材质资产调整粗糙度和折射率"), UiText.Get("切到渲染视图等待采样并比较")],
        ProjectTemplateId.CloudAndFog => [UiText.Get("选择薄雾或云朵并观察背景"), UiText.Get("在材质中调整雾化密度和散射色"), UiText.Get("切换渲染视图观察体积效果")],
        ProjectTemplateId.WaterStudy => [UiText.Get("观察浅水和深水下的棋盘"), UiText.Get("选择清水材质调整吸收和折射率"), UiText.Get("切换渲染视图比较池底与水面")],
        ProjectTemplateId.DefaultRoom => [UiText.Get("在层级中选择桌椅、杯子或壁画"), UiText.Get("展开纸杯对象并选择可乐"), UiText.Get("切换渲染视图，Ctrl+S 保存项目")],
        ProjectTemplateId.XianxiaContinent => [UiText.Get("在层级中选择山体、宗门或浮空岛并聚焦"), UiText.Get("锁定一个分件，取色并修改局部体素"), UiText.Get("切换场景相机，保存项目并导出画面")],
        ProjectTemplateId.MaterialLab => [UiText.Get("选择玻璃、金属与发光样品并取色"), UiText.Get("从笔刷材质进入共享材质，比较粗糙度与透明度"), UiText.Get("切到渲染视图，保存并导出 PNG")],
        ProjectTemplateId.PaletteWorkshop => [UiText.Get("取样色卡并在空白处绘制"), UiText.Get("在项目设置中创建与保存调色盘副本"), UiText.Get("比较新笔刷颜色与已有方块，再保存项目")],
        ProjectTemplateId.SparseWorld => [UiText.Get("在层级中选择远距离地标并聚焦"), UiText.Get("锁定地标，观察远近移动与编辑归属"), UiText.Get("打开信息统计，保存并导出选中地标")],
        ProjectTemplateId.LodPlayground => [UiText.Get("比较不同建筑的细节层级"), UiText.Get("手动开关场景 LOD 并移动相机比较"), UiText.Get("通过信息统计比较工作集，再保存配置")],
        ProjectTemplateId.ProceduralTerrain => [UiText.Get("切面查看地形内部的材质层"), UiText.Get("锁定地形模型，使用球形笔刷修改局部"), UiText.Get("关闭切面，保存并导出地形模型")],
        ProjectTemplateId.MinecraftValley => [UiText.Get("在层级中隐藏一棵独立树木"), UiText.Get("显示并锁定树木，添加树叶方块"), UiText.Get("对比地形与树木归属，保存并导出树模型")],
        ProjectTemplateId.Architecture => [UiText.Get("选择立柱或拱廊，观察对象组织"), UiText.Get("锁定部件，用直线或长方体工具补建"), UiText.Get("切换渲染观察材质，保存并导出")],
        ProjectTemplateId.CameraGallery => [UiText.Get("依次切换场景中的渲染相机"), UiText.Get("改变构图与景深，比较观察结果"), UiText.Get("保存项目，批量导出全部相机 PNG")],
        ProjectTemplateId.LargeWorld => [UiText.Get("从层级聚焦中央圣坛或高塔"), UiText.Get("开信息统计，比较导航和局部编辑的耗时"), UiText.Get("锁定一个模型进行小范围编辑，再保存导出")],
        ProjectTemplateId.RenderingGallery => [UiText.Get("分别选择近景船只、中景建筑和远景灯塔"), UiText.Get("取样透明或发光体素并观察材质"), UiText.Get("切换相机，保存并导出最终画面")],
        ProjectTemplateId.MoonbaseOutpost => [UiText.Get("隐藏穹舱，观察内部与太阳能阵列"), UiText.Get("锁定月面车或阵列，取色后局部搭建"), UiText.Get("恢复显隐，保存并导出相机画面")],
        ProjectTemplateId.ClockworkConservatory => [UiText.Get("用切面查看玻璃穹顶与机械骨架"), UiText.Get("选择花床，取样颜色并修改局部植物"), UiText.Get("退出切面，比较玻璃与黄铜的渲染并导出")],
        ProjectTemplateId.DesertCaravanserai => [UiText.Get("选择拱廊、棕榈与织棚并逐一隐藏"), UiText.Get("锁定建筑，用相同材质增添一个模块"), UiText.Get("调整渲染构图，保存并导出绿洲场景")],
        ProjectTemplateId.ProbeGiAtrium => [UiText.Get("切到渲染视图，等自动烘焙跑完再看室内亮度"), UiText.Get("打开窗口 → 渲染 → 探针体积，比较自动烘焙与手动重烘"), UiText.Get("调整体素间接光强度与半径，观察补光差别")],
        ProjectTemplateId.ProbeGiCave => [UiText.Get("沿着洞穴向深处移动，比较地面亮度衰减"), UiText.Get("在渲染配置中调整体素间接光强度与半径"), UiText.Get("在探针体积窗口手动重烘一次，比较探针 GI 的补光效果")],
        _ => [UiText.Get("选择小屋并观察场景部件"), UiText.Get("锁定目标，取色并添加门口或屋顶方块"), UiText.Get("Ctrl+S 保存，导出模型或相机画面")],
    };

    private static uint[] Build(ProjectTemplateId id)
    {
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

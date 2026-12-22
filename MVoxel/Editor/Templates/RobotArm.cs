using System.Numerics;
using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Scene;
using MVoxel.Voxels;
using static MVoxel.Editor.Templates.TemplateKit;

namespace MVoxel.Editor.Templates;

/// <summary>工作台以世界格保存独立部件，三个变换原点分别落在肩、肘、腕的轴心。</summary>
internal static class RobotArm
{
    private const int Ink = 0x142137, Steel = 0x65778b, Silver = 0xc4dae3, Ivory = 0xf3f0db,
        Yellow = 0xffb215, Orange = 0xe5621e, Cyan = 0x14dce9;
    private static readonly VoxelCoord64 Shoulder = new(-18, 10, 0);
    private static readonly VoxelCoord64 Elbow = new(-11, 34, 0);
    private static readonly VoxelCoord64 Wrist = new(13, 27, 0);
    private readonly record struct Part(string Name, VoxelCoord64 Pivot, VoxelWorld World, string? Parent = null);

    internal static void Populate(ProjectHandle project, RenderSettings settings, Dictionary<int, string> slots)
    {
        var scene = new SceneDocument { Name = ProjectTemplateCatalog.Get(ProjectTemplateId.RobotArm).Name };
        scene.Environment.CaptureFrom(settings);
        var graph = new SceneGraph(scene);
        var objects = new Dictionary<string, SceneObject>();
        var bindings = slots.Select(p => new MaterialSlotBinding(p.Key, p.Value)).ToArray();
        foreach (var part in Build())
        {
            // 普通外置模型加载时以包围盒最小角定位。内嵌体素保留世界坐标，允许枢轴在旋转轴心。
            var item = graph.Add(part.Name, transform: TransformComponent.FromGrid(
                new GridTransform(part.Pivot, OrthogonalRotation.Identity)));
            var component = ProjectTemplateCatalog.CreateModelComponent(string.Empty, part.World.OccupiedVoxelCount,
                nameof(ProjectTemplateId.RobotArm), part.Name, bindings);
            EmbeddedVoxelData.Write(component, part.World);
            item.Components.Add(component);
            if (part.Parent is not null) graph.SetParent(item.Id, objects[part.Parent].Id);
            objects.Add(part.Name, item);
        }

        objects["上臂"].IsRigRoot = true;
        var position = new Double3(31, 44, 83);
        var rotation = ProjectTemplateCatalog.CreateCameraRotation(new Vector3(-33, -28, -83), Vector3.UnitY);
        var camera = graph.Add("主相机", transform: TransformComponent.FromFree(new FreeTransform(position, rotation)));
        camera.Components.Add(SceneComponentTypes.CreateCamera(CameraComponentData.Default with { FieldOfViewDegrees = 37F }));
        SceneSerializer.Save(Path.Combine(project.AssetsPath, ProjectLayout.DefaultScenePath), scene);
    }

    internal static void Light(RenderSettings settings)
    {
        settings.ShowGround = true;
        settings.GroundDetail.Height = -6F;
        settings.GroundColor = new(.085F, .137F, .205F);
        settings.SkyTop = new(.37F, .55F, .76F);
        settings.SkyHorizon = new(.68F, .82F, .92F);
        settings.SkyAmbient = .72F;
        settings.SunEnabled = true;
        settings.SunAzimuthDegrees = 320;
        settings.SunElevationDegrees = 48;
        settings.SunIntensity = 2.8F;
        settings.ShadowSoftness = .09F;
        settings.EmissiveIntensity = .7F;
        settings.CameraFovDegrees = 37;
        settings.Tone = ToneCurve.AcesNarkowicz;
        settings.Exposure = -.48F;
        settings.BloomIntensity = .18F;
        settings.DepthOfField = false;
        settings.PathTracingEnabled = true;
        settings.PathMaxAccumulatedSamples = 256;
        settings.MaxBounces = 4;
        settings.PathDenoising = true;
    }

    internal static VoxelWorld Preview()
    {
        var combined = new VoxelWorld();
        foreach (var part in Build())
            foreach (var (cell, value) in part.World.EnumerateOccupied()) combined.Set(cell, value);
        return combined;
    }

    private static List<Part> Build()
    {
        List<Part> parts = [];
        VoxelWorld world = new();
        void Start(string name, VoxelCoord64 pivot, string? parent = null)
        {
            world = new VoxelWorld();
            parts.Add(new Part(name, pivot, world, parent));
        }

        void B(int x, int y, int z, int a, int b, int c, int rgb, ushort slot = 0) =>
            Box(world, x, y, z, a, b, c, new VoxelValue(
                new Rgba32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), slot,
                slot == SlotGlow ? VoxelFlags.Emissive : VoxelFlags.None));

        void Motor(int x, int y, int radius)
        {
            for (int i = -radius; i <= radius; i++)
            for (int j = -radius; j <= radius; j++)
            {
                int d = i * i + j * j;
                if (d > radius * radius + 1) continue;
                B(x + i, y + j, -4, x + i, y + j, 4, Ink);
                int rim = d >= (radius - 1) * (radius - 1) ? Steel : Silver;
                B(x + i, y + j, 5, x + i, y + j, 5, rim, SlotMetal);
                if (d <= 4) B(x + i, y + j, 6, x + i, y + j, 6, d == 0 ? Cyan : Ink,
                    d == 0 ? SlotGlow : (ushort)0);
            }
        }

        Start("工作台", new(0, 0, 0));
        B(-32, -6, -19, 31, -1, 19, Ink);
        B(-31, 0, -18, 30, 0, 18, Steel);
        for (int x = -30; x <= 27; x += 6)
        for (int z = -17; z <= 15; z += 6)
            B(x, 0, z, x + 4, 0, z + 4, 0x8597a7);
        B(-30, -2, 20, 29, -2, 20, Yellow);
        for (int x = -29; x <= 25; x += 6)
            B(x, -5, 20, x + 3, -4, 20, Steel, SlotMetal);

        Start("回转底座", new(-18, 0, 0));
        for (int i = -9; i <= 9; i++)
        {
            int span = (int)Math.Sqrt(85 - i * i);
            B(-18 + i, 1, -span, -18 + i, 2, span, Ink);
            if (Math.Abs(i) <= 7)
            {
                int bearing = (int)Math.Sqrt(53 - i * i);
                B(-18 + i, 3, -bearing, -18 + i, 4, bearing, Orange);
                B(-18 + i, 5, -bearing, -18 + i, 5, bearing, Silver, SlotMetal);
            }
        }
        B(-22, 6, -6, -14, 11, -5, Steel, SlotMetal);
        B(-19, 6, -1, -17, 6, 1, Ink);

        Start("滚轮传送带", new(12, 1, 0));
        for (int z = -21; z <= 21; z++)
            B(6, 1, z, 18, 2, z, z % 3 == 0 ? Ink : Silver, SlotMetal);
        foreach (int x in new[] { 4, 19 })
        {
            B(x, 1, -22, x + 1, 3, 22, Ink);
            for (int z = -20; z <= 20; z += 5)
                B(x, 3, z, x + 1, 3, z + 1, Yellow);
            B(x, 3, -2, x + 1, 3, 2, Cyan, SlotGlow);
        }
        Start("待抓工件", new(12, 4, 0));
        B(10, 3, -2, 14, 6, 2, 0x23c6c5);
        B(11, 4, 2, 13, 5, 2, Ink);
        B(12, 4, 3, 12, 5, 3, Cyan, SlotGlow);

        Start("控制箱", new(-5, 1, 13));
        B(-12, 1, 11, 1, 7, 16, Ink);
        B(-11, 8, 11, 0, 8, 15, Silver);
        B(-10, 9, 12, -5, 9, 14, 0x10516c);
        B(-9, 10, 13, -6, 10, 13, Cyan, SlotGlow);
        B(-3, 9, 12, -1, 9, 14, Yellow);
        B(-2, 10, 13, -2, 11, 13, 0xf73224);
        for (int y = 2; y <= 6; y += 2) B(-10, y, 17, -4, y, 17, Steel, SlotMetal);

        // 两段出厂姿势分别沿 (7,24,0) 与 (24,-7,0)，长度均为 25 格。
        // 轴承由远端对象持有，手部保持世界朝向。两个臂段在关节前收窄。
        Start("上臂", Shoulder);
        Motor(-18, 10, 4);
        for (int i = 3; i <= 20; i++)
        {
            int x = -18 + (i * 7 + 12) / 24;
            int y = 10 + i;
            B(x - 3, y, -3, x + 3, y, 3, i is 5 or 18 ? Orange : Yellow);
            B(x - 1, y, 3, x + 1, y, 3, i is > 7 and < 16 ? Ink : Ivory);
            B(x - 4, y, -1, x - 4, y, 1, Steel, SlotMetal);
            if (i is 9 or 11 or 13) B(x, y, 4, x, y, 4, Cyan, SlotGlow);
        }

        Start("前臂", Elbow, "上臂");
        Motor(-11, 34, 4);
        for (int i = 3; i <= 21; i++)
        {
            int x = -11 + i;
            int y = 34 - (i * 7 + 12) / 24;
            B(x, y - 2, -2, x, y + 2, 2, i is 6 or 18 ? Orange : Ivory);
            B(x, y, 3, x, y + 1, 3, i is >= 7 and <= 15 ? Ink : Yellow);
            B(x, y - 3, -1, x, y - 3, 1, Steel, SlotMetal);
            if (i is 8 or 10 or 12) B(x, y, 4, x, y, 4, Orange);
        }

        Start("夹爪", Wrist, "前臂");
        Motor(13, 27, 3);
        B(9, 24, -2, 17, 25, 2, Yellow);
        foreach (int side in new[] { -1, 1 })
        {
            int x = 13 + side * 4;
            B(x, 19, -1, x, 23, 1, Steel, SlotMetal);
            B(x - side, 19, -1, x - side, 21, 1, Ink);
            B(x, 22, 2, x, 23, 2, Orange);
        }
        return parts;
    }
}

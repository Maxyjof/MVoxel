using System.Numerics;
using System.Text.Json;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Scene;
using MVoxel.Voxels;
using static MVoxel.Editor.Templates.TemplateKit;

namespace MVoxel.Editor.Templates;

/// <summary>全身分件领航员。面向 +Z，人体左侧为 +X；每个模型都以近端关节为枢轴。</summary>
internal static class Humanoid
{
    private const int Ink = 0x12243B, Blue = 0x21436B, Steel = 0x62859F, White = 0xF0ECDC,
        Frost = 0xB8D4D4, Red = 0xEC542B, Gold = 0xFFA93B, Cyan = 0x3BDBE9, Sea = 0x087895;

    private sealed record Part(string Name, VoxelCoord64 Pivot, string? Parent, VoxelWorld World);
    private static readonly string[] Sides = ["左", "右"];

    internal static void Populate(ProjectHandle project, RenderSettings settings, Dictionary<int, string> slots)
    {
        var scene = new SceneDocument { Name = ProjectTemplateCatalog.Get(ProjectTemplateId.Humanoid).Name };
        scene.Environment.CaptureFrom(settings);
        var graph = new SceneGraph(scene);
        var nodes = new Dictionary<string, SceneObject>();
        var bindings = slots.Select(p => new MaterialSlotBinding(p.Key, p.Value)).ToArray();
        var parts = Build();
        foreach (var part in parts)
        {
            var item = graph.Add(part.Name, transform: TransformComponent.FromGrid(
                new GridTransform(part.Pivot, OrthogonalRotation.Identity)));
            var component = ProjectTemplateCatalog.CreateModelComponent(string.Empty, part.World.OccupiedVoxelCount,
                nameof(ProjectTemplateId.Humanoid), part.Name, bindings);
            EmbeddedVoxelData.Write(component, part.World);
            item.Components.Add(component);
            if (part.Parent is not null) graph.SetParent(item.Id, nodes[part.Parent].Id);
            nodes.Add(part.Name, item);
        }

        nodes["骨盆"].IsRigRoot = true;
        var byName = parts.ToDictionary(p => p.Name);
        foreach (var side in Sides)
        {
            Bind(side + "手");
            Bind(side + "脚");
        }

        WriteLanding(project, nodes);
        var eye = new Double3(43, 62, 163);
        var view = ProjectTemplateCatalog.CreateCameraRotation(new Vector3(-43, -14, -163), Vector3.UnitY);
        var camera = graph.Add("主相机", transform: TransformComponent.FromFree(new FreeTransform(eye, view)));
        camera.Components.Add(SceneComponentTypes.CreateCamera(CameraComponentData.Default with { FieldOfViewDegrees = settings.CameraFovDegrees }));
        SceneSerializer.Save(Path.Combine(project.AssetsPath, ProjectLayout.DefaultScenePath), scene);

        void Bind(string endName)
        {
            var end = byName[endName];
            var lower = byName[end.Parent!];
            var upper = byName[lower.Parent!];
            nodes[endName].IkBinding = new TwoBoneBinding(nodes[upper.Name].Id, nodes[lower.Name].Id,
                lower.Pivot - upper.Pivot, end.Pivot - lower.Pivot, default, default, Center(upper), Center(lower));
        }

        static Double3 Center(Part part)
        {
            if (!part.World.TryGetBounds(out var a, out var b)) throw new InvalidDataException(part.Name);
            return new((a.X + b.X) * .5 - part.Pivot.X, (a.Y + b.Y) * .5 - part.Pivot.Y,
                (a.Z + b.Z) * .5 - part.Pivot.Z);
        }
    }

    // 位置轨为世界格。上半身同步下移，髋从骨盆取得位移；只锁双脚，脚尖保持在地面。
    private static void WriteLanding(ProjectHandle project, Dictionary<string, SceneObject> nodes)
    {
        const string asset = "Assets/Animations/Landing.mvanim.json";
        var root = nodes["骨盆"];
        var clip = new AnimationClip { Name = "Landing", RootObjectId = root.Id.ToString(), LengthFrames = 60 };
        clip.VisibleParameters.Add("Transform.Position");
        var legs = new HashSet<StableId>();
        foreach (string side in Sides)
        {
            var thigh = nodes[side + "大腿"];
            var shin = nodes[side + "小腿"];
            var foot = nodes[side + "脚"];
            legs.UnionWith([thigh.Id, shin.Id, foot.Id, nodes[side + "脚尖"].Id]);
            clip.IkContacts.Add(new(thigh.Id, shin.Id, foot.Id, 0, clip.LengthFrames, shin.Transform.Grid.Position));
        }
        foreach (var item in nodes.Values)
        {
            if (legs.Contains(item.Id)) continue;
            var p = item.Transform.Grid.Position;
            foreach (var (frame, drop) in new[] { (0, 0), (30, 8), (60, 0) })
            {
                var y = p.Y - drop;
                clip.Keyframes.Add(new AnimationKeyframe
                {
                    Frame = frame, ObjectId = item.Id.ToString(), ComponentType = "Transform", Parameter = "Position",
                    GridPosition = [p.X, y, p.Z], Values = [p.X, y, p.Z],
                    LeftCurve = new() { Mode = AnimationInterpolation.Smooth },
                    RightCurve = new() { Mode = AnimationInterpolation.Smooth }
                });
            }
        }
        var path = Path.Combine(project.RootPath, asset);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteText(path, JsonSerializer.Serialize(clip));
        root.Components.Add(SceneComponentTypes.CreateAnimation(new AnimationComponentData { ClipAsset = asset }));
    }

    internal static void Light(RenderSettings settings)
    {
        RobotArm.Light(settings);
        settings.GroundDetail.Height = 0;
        settings.GroundColor = new(.17F, .27F, .39F);
        settings.SkyTop = new(.24F, .46F, .81F);
        settings.SkyHorizon = new(.68F, .86F, .99F);
        settings.SunElevationDegrees = 40;
        settings.ShadowSoftness = .15F;
        settings.EmissiveIntensity = .45F;
        settings.CameraFovDegrees = 39;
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
        var world = new VoxelWorld();
        void Start(string name, VoxelCoord64 pivot, string? parent = null)
        {
            world = new VoxelWorld();
            parts.Add(new(name, pivot, parent, world));
        }

        void B(int x0, int y0, int z0, int x1, int y1, int z1, int rgb, ushort slot = 0) =>
            Box(world, Math.Min(x0, x1), y0, z0, Math.Max(x0, x1), y1, z1,
                new VoxelValue(new Rgba32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), slot,
                    slot == SlotGlow ? VoxelFlags.Emissive : VoxelFlags.None));

        // 切角截面。每个关节间的斜向肢段逐层铺设，保留整数格，避免预旋转采样。
        void Ring(int x, int y, int z, int rx, int rz, int color)
        {
            for (int dz = -rz; dz <= rz; dz++)
            {
                var span = rx - Math.Max(0, Math.Abs(dz) - rz + Math.Min(2, rx - 1));
                B(x - span, y, z + dz, x + span, y, z + dz, color);
            }
        }

        Start("骨盆", new(0, 46, 0));
        for (int y = 44; y <= 51; y++) Ring(0, y, 0, y < 46 ? 8 : 10, 5, y is 48 or 51 ? Steel : Ink);
        B(-3, 48, 5, 3, 51, 6, Gold);
        B(-2, 49, 7, 2, 50, 7, Ink);
        B(-1, 49, 8, 1, 49, 8, Cyan, SlotGlow);
        Start("脊柱", new(0, 52, 0), "骨盆");
        for (int y = 52; y <= 59; y++) Ring(0, y, 0, 8, 5, y % 3 == 0 ? Blue : Ink);
        B(-4, 52, 5, 4, 59, 5, Frost);
        for (int y = 53; y <= 59; y += 3) B(-3, y, 6, 3, y, 6, Steel);
        Start("胸腔", new(0, 60, 0), "脊柱");
        for (int y = 60; y <= 69; y++) Ring(0, y, 0, y < 64 ? 9 : 10, 6, y < 62 ? Red : White);
        B(-5, 62, 6, 5, 68, 7, Blue);
        B(-4, 63, 8, 4, 67, 8, Ink);
        B(-3, 64, 9, -1, 66, 9, Cyan, SlotGlow);
        B(1, 64, 9, 3, 64, 9, Gold);
        B(1, 66, 9, 3, 66, 9, Red);
        B(-6, 56, -10, 6, 69, -6, Blue);
        B(-4, 57, -11, 4, 68, -11, Red);
        for (int y = 59; y <= 66; y += 2) B(-3, y, -12, 3, y, -12, Ink);
        Start("颈部", new(0, 70, 0), "胸腔");
        for (int y = 70; y <= 76; y++) Ring(0, y, 0, 5, 5, y switch { 70 or 71 => Red, 74 => Steel, _ => Ink });
        Start("头部", new(0, 77, 0), "颈部");
        for (int y = 77; y <= 95; y++)
        {
            int inset = Math.Max(0, Math.Abs(y - 86) - 6);
            Ring(0, y, 0, 9 - inset, 8 - inset, y <= 78 ? Frost : White);
        }
        // 双层遮光面罩、航标灯、横贯头盔的橙色条纹。
        B(-2, 91, -6, 2, 95, 6, Red);
        for (int y = 80; y <= 91; y++)
        {
            int inset = Math.Max(0, Math.Abs(2 * y - 171) / 2 - 3);
            B(-9 + inset, y, 4, 9 - inset, y, 8, Ink);
            B(-8 + inset, y, 9, 8 - inset, y, 9, y >= 89 ? Sea : Blue);
            if (y is >= 82 and <= 88) B(-6, y, 10, 6, y, 10, Ink);
        }
        B(-6, 89, 10, -3, 89, 10, Frost);
        B(-7, 88, 10, -7, 88, 10, Cyan);
        B(-3, 78, 6, 3, 79, 8, Red);
        B(-1, 78, 9, 1, 78, 9, Ink);
        foreach (int s in new[] { -1, 1 })
        {
            B(3 * s, 84, 11, 4 * s, 87, 11, Cyan, SlotGlow);
            B(9 * s, 81, -4, 10 * s, 89, 3, Blue);
            B(11 * s, 82, -3, 11 * s, 88, 2, Red);
            B(12 * s, 84, -2, 12 * s, 86, 1, Gold);
        }
        B(-11, 89, -2, -11, 96, -2, Steel, SlotMetal);
        B(-11, 97, -2, -11, 98, -2, Gold, SlotGlow);

        foreach (int s in new[] { 1, -1 })
        {
            string side = s == 1 ? "左" : "右";
            Start(side + "锁骨", new(6 * s, 70, 0), "胸腔");
            B(6 * s, 70, -4, 9 * s, 72, 4, Red);
            B(6 * s, 73, -3, 9 * s, 73, 3, Gold);
            Start(side + "上臂", new(13 * s, 70, 0), side + "锁骨");
            for (int y = 56; y <= 73; y++)
            {
                int x = 13 + Math.Max(0, (71 - y) / 2);
                int z = -Math.Max(0, (72 - y) / 7);
                int radius = y switch { >= 72 => 3, >= 66 => 4, _ => 3 };
                // 肩甲避开锁骨与胸腔。
                x = Math.Max(x, (y <= 69 ? 11 : 10) + radius);
                Ring(x * s, y, z, radius, radius, y switch
                {
                    >= 70 => Red, >= 68 => Gold, >= 61 => White, >= 59 => Steel, _ => Ink
                });
            }
            B(17 * s, 68, 4, 17 * s, 69, 4, Ink);
            Start(side + "前臂", new(21 * s, 55, -2), side + "上臂");
            for (int y = 42; y <= 55; y++)
            {
                int x = 21 + ((55 - y) * 8 + 7) / 14;
                int z = -2 + ((55 - y) * 5 + 7) / 14;
                Ring(x * s, y, z, 3, 3, y switch { >= 53 => Ink, >= 47 => White, 46 => Red, 45 => Gold, _ => Blue });
                if (y is >= 48 and <= 51) B(s * (x - 1), y, z + 3, s * (x + 1), y, z + 3, Sea);
            }
            Start(side + "手", new(29 * s, 41, 3), side + "前臂");
            B(27 * s, 37, 0, 31 * s, 41, 6, Ink);
            B(31 * s, 38, 1, 32 * s, 40, 5, Frost);
            Start(side + "拇指", new(27 * s, 39, 7), side + "手");
            B(26 * s, 36, 7, 27 * s, 39, 8, Blue);
            B(26 * s, 35, 7, 27 * s, 35, 8, Gold);
            string[] fingers = ["食指", "中指", "无名指", "小指"];
            for (int i = 0; i < fingers.Length; i++)
            {
                int z = 6 - 2 * i;
                int end = i switch { 1 => 31, 3 => 33, _ => 32 };
                Start(side + fingers[i], new(29 * s, 36, z), side + "手");
                B(28 * s, end + 1, z, 30 * s, 36, z, Blue);
                B(28 * s, end, z, 30 * s, end, z, Gold);
            }

            Start(side + "大腿", new(6 * s, 46, 0), "骨盆");
            for (int y = 26; y <= 43; y++)
            {
                int x = (y >= 36 ? 6 : 7) * s;
                int z = (46 - y) / 8;
                Ring(x, y, z, 4, 4, y switch { >= 41 => Ink, >= 32 => White, 31 or 30 => Red, _ => Blue });
                if (y is >= 34 and <= 39) B(x + 4 * s, y, z - 2, x + 5 * s, y, z + 2, Steel);
            }
            Start(side + "小腿", new(7 * s, 25, 2), side + "大腿");
            for (int y = 6; y <= 25; y++)
            {
                int x = (y >= 16 ? 7 : 8) * s;
                int z = (y - 5) / 9;
                Ring(x, y, z, 4, 4, y switch { >= 22 => Ink, >= 11 => White, 9 or 10 => Gold, _ => Blue });
                if (y >= 21) B(x - 2, y, z + 4, x + 2, y, z + 5, Red);
                if (y is >= 13 and <= 18) B(x - 1, y, z + 4, x + 1, y, z + 4, Steel);
            }
            Start(side + "脚", new(8 * s, 5, 0), side + "小腿");
            int heel = 8 * s;
            B(heel - 4, 0, -4, heel + 4, 1, 4, Ink);
            B(heel - 4, 2, -4, heel + 4, 5, 4, Blue);
            B(heel - 2, 3, -5, heel + 2, 4, -5, Cyan, SlotGlow);
            Start(side + "脚尖", new(heel, 2, 5), side + "脚");
            B(heel - 4, 0, 5, heel + 4, 1, 10, Ink);
            B(heel - 4, 2, 5, heel + 4, 3, 9, Red);
            B(heel - 3, 4, 5, heel + 3, 4, 8, Gold);
        }
        return parts;
    }
}

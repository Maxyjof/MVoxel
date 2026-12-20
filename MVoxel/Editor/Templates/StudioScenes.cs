using MVoxel.Core;
using MVoxel.Rendering;
using MVoxel.Voxels;
using static MVoxel.Editor.Templates.TemplateKit;

namespace MVoxel.Editor.Templates;

/// <summary>陈列场景以可单独编辑的模型部件构建，预览和新建项目使用同一份几何。</summary>
internal sealed class StudioScenes
{
    internal const ushort Mirror = 6, Porcelain = 7;
    private const int Brass = 0xeab76c, Ink = 0x23303c, Cream = 0xfff0d6, Oak = 0x985339;
    private readonly List<(string Name, VoxelWorld World)> _parts = [];
    private VoxelWorld _world = null!;

    internal static List<(string Name, VoxelWorld World)> Build(ProjectTemplateId id)
    {
        var scene = new StudioScenes();
        switch (id)
        {
            case ProjectTemplateId.SunlitBath: scene.Bath(); break;
            case ProjectTemplateId.EspressoBar: scene.Coffee(); break;
            case ProjectTemplateId.TidalPoint: scene.Coast(); break;
            default: throw new ArgumentOutOfRangeException(nameof(id));
        }
        return scene._parts;
    }

    internal static VoxelWorld Preview(ProjectTemplateId id)
    {
        var combined = new VoxelWorld();
        foreach (var (_, part) in Build(id))
            foreach (var (p, value) in part.EnumerateOccupied()) combined.Set(p, value);
        return combined;
    }

    internal static void Light(ProjectTemplateId id, RenderSettings r)
    {
        bool coast = id == ProjectTemplateId.TidalPoint, bath = id == ProjectTemplateId.SunlitBath;
        r.ShowGround = false;
        r.PathTracingEnabled = true;
        r.PathMaxAccumulatedSamples = 2048;
        r.MaxBounces = bath ? 9 : 4;
        r.PathDenoising = true;
        r.ShadowSoftness = bath ? .036F : coast ? .075F : .035F;
        r.SunElevationDegrees = coast ? 15 : bath ? 18 : 38;
        r.SunAzimuthDegrees = coast ? 307 : bath ? 295 : 320;
        r.SunIntensity = coast ? 3 : bath ? 4.1F : 3.6F;
        r.SunColor = coast ? new(1, .69F, .42F) : new(1, .86F, .68F);
        r.SkyTop = new(.21F, .47F, .74F);
        r.SkyHorizon = coast ? new(1, .67F, .47F) : new(.88F, .94F, 1);
        r.SkyAmbient = coast ? .56F : .83F;
        r.EmissiveIntensity = bath ? .95F : 1.4F;
        if (bath)
        {
            r.SkyAmbient = 1.2F;
            r.PathDenoiseStrength = .48F;
            r.ShadowSamples = 8;
            r.EmissiveDirectSampling = true;
            r.EmissiveLightTree = true;
        }
        r.RadianceClamp = 24;
        r.Tone = ToneCurve.AcesNarkowicz;
        r.Exposure = bath ? -.14F : -.55F;
        r.BloomEnabled = true;
        r.BloomThreshold = 1.25F;
        r.BloomIntensity = bath ? .16F : .32F;
        r.BloomRadius = 18;
        r.Vignette = bath ? .18F : .31F;
        r.DepthOfField = !coast;
        r.ApertureRadius = bath ? .28F : 1.1F;
        r.FocusDistance = bath ? 203 : 161;
        r.FogDensity = coast ? .0043F : bath ? .00032F : 0;
        r.FogStart = coast ? 265 : 83;
        r.FogColor = coast ? new(.6F, .72F, .85F) : new(.92F, .84F, .69F);
        r.FogSunScatterStrength = bath ? .55F : .24F;
        r.FogSkyFogStrength = coast ? .27F : .55F;
        r.FogSkyBlend = coast ? .26F : .55F;
        r.FogNoiseStrength = coast ? .29F : 0;
        r.FogNoiseScale = .017F;
        r.FogVolumetricSteps = bath ? 4 : 0;
    }

    private void Part(string name)
    {
        _world = new VoxelWorld();
        _parts.Add((name, _world));
    }

    private void Block(int x, int y, int z, int a, int b, int c, int rgb, ushort slot = 0)
    {
        var color = new Rgba32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        var flags = slot switch
        {
            SlotWater or SlotGlass => VoxelFlags.Translucent,
            SlotGlow => VoxelFlags.Emissive,
            _ => VoxelFlags.None
        };
        Box(_world, x, y, z, a, b, c, new VoxelValue(color, slot, flags));
    }

    private void Dot(int x, int y, int z, int rgb, ushort slot = 0) => Block(x, y, z, x, y, z, rgb, slot);

    private void Round(int x, int y, int z, int radius, int height, int rgb, ushort slot = 0)
    {
        for (int i = -radius; i <= radius; i++)
        {
            int d = (int)Math.Sqrt(radius * radius - i * i);
            Block(x + i, y, z - d, x + i, y + height - 1, z + d, rgb, slot);
        }
    }

    private void Plant(int x, int y, int z, int size)
    {
        Round(x, y, z, 5, 8, 0xad5638);
        Round(x, y + 6, z, 6, 2, 0xe08e5b);
        Round(x, y + 8, z, 5, 1, 0x533a2d);
        int[] leaves = [0x23735c, 0x5e9b55, 0x347d48, 0x9bb546];
        for (int i = 0; i < 19; i++)
        {
            double angle = i * 2.4, length = size * (.35 + .65 * (i % 7) / 6);
            for (int k = 0; k <= 32; k++)
            {
                double t = k / 32d;
                int dx = (int)(length * t * Math.Cos(angle)), dz = (int)(length * t * Math.Sin(angle));
                int h = (int)(size * t * (2.4 - t * length / size * 2.1));
                int w = (int)(2.9 * Math.Sin(t * Math.PI));
                Block(x + dx - w, y + 9 + h, z + dz - w, x + dx + w, y + 9 + h + 1, z + dz + w, leaves[i % 4]);
            }
        }
    }

    private void Bath()
    {
        Part("青瓷砖与石地面");
        Block(-77, 0, -13, 84, 0, 193, 0xc4b7a1);
        for (int x = -77; x < 84; x += 12)
            for (int z = -13; z < 193; z += 12)
                Block(x, 1, z, x + 10, 1, z + 10, Hash(x, 2, z, 5) % 3 == 0 ? 0xe6d4bc : 0xf2e4cc);
        Block(-76, 1, -12, 84, 142, -12, 0x627d76);
        int[] tile = [0x387675, 0x508b86, 0x367473, 0x538c83, 0x48807e];
        for (int y = 2; y < 140; y += 9)
            for (int x = -84 + (y / 9 % 2) * 9; x < 84; x += 18)
                Block(Math.Max(-74, x), y, -11, Math.Min(x + 16, 83), y + 7, -11, tile[Hash(x, y, 0, 13) % 5], Porcelain);
        Block(84, 1, -11, 84, 140, 191, 0xe6d4bc);
        // 封闭外壳，仅保留百叶窗洞口。独立顶板可在层级中隐藏，便于从上方编辑。
        Part("天花板与檐口");
        Block(-76, 141, -12, 84, 142, 192, 0xeee5da);
        Block(-73, 136, -10, 83, 140, -5, 0xf2e1c4);
        Block(-73, 135, -10, 83, 135, -7, 0xad7955);
        Block(-73, 136, -4, -70, 140, 191, 0xe6d8bf);
        Block(80, 136, -4, 83, 140, 191, 0xe6d8bf);
        Part("间接照明");
        // 灯带向顶板出光，挡板遮住直接可见的发光面。
        Block(-68, 132, -6, 78, 132, 2, 0x825038);
        Block(-68, 133, 2, 78, 135, 2, 0xa76d48);
        Block(-66, 133, -3, 76, 133, -2, 0xffbf83, SlotGlow);
        Block(-48, 140, 46, 48, 140, 78, 0x636973);
        Block(-46, 139, 48, 46, 139, 76, 0xb5cdef, SlotGlow);
        Part("窗框与遮阳叶片");
        for (int z = -11; z < 192; z++)
        {
            int top = z is >= 3 and <= 100 ? 39 : 140;
            Block(-75, 1, z, -74, top, z, 0xf1dfbb);
            if (top == 39) Block(-75, 119, z, -74, 140, z, 0xf1dfbb);
        }
        for (int z = 2; z <= 101; z += 33) Block(-74, 38, z, -71, 120, z + 2, Oak);
        for (int y = 40; y <= 119; y += 10) Block(-75, y, 3, -71, y + 1, 101, 0xbb8654);
        Block(-76, 38, 0, -65, 40, 105, Cream);
        Part("胡桃木浴室柜");
        Block(-58, 11, -10, 58, 41, 33, 0x502d24);
        for (int x = -57; x < 57; x += 38)
            for (int y = 12; y < 40; y += 15)
            {
                for (int j = 0; j < 37; j++)
                    Block(x + j, y, 34, x + j, y + 13, 35, j % 3 == 0 ? 0x763e2b : Oak);
                Block(x + 10, y + 10, 36, x + 26, y + 11, 37, Brass, SlotMetal);
            }
        Block(-60, 42, -10, 60, 45, 38, 0xffedd1, Porcelain);
        Block(-59, 40, 36, 59, 41, 37, Brass, SlotMetal);
        Part("陶瓷洗手盆");
        for (int y = 0; y <= 11; y++)
            for (int x = -25; x <= 25; x++)
                for (int z = -16; z <= 16; z++)
                {
                    double d = x * x / 625d + z * z / 256d;
                    if (d <= .54 + y * .045 && (y < 2 || d > .34 + y * .045))
                        Dot(x, 46 + y, 17 + z, 0xfff9ed, Porcelain);
                }
        Part("池水与水流");
        for (int y = 2; y <= 7; y++)
            for (int x = -21; x <= 21; x++)
                for (int z = -14; z <= 14; z++)
                    if (x * x / 625d + z * z / 256d <= .34 + y * .045) Dot(x, 46 + y, 17 + z, 0x62d7df, SlotWater);
        Round(0, 54, 12, 1, 12, 0x8ddbeb, SlotWater);
        Part("黄铜水龙头");
        Round(0, 46, -4, 3, 3, Brass, SlotMetal);
        Round(0, 49, -4, 2, 20, Brass, SlotMetal);
        Block(-1, 67, -4, 1, 69, 13, Brass, SlotMetal);
        Round(0, 65, 12, 2, 3, Brass, SlotMetal);
        foreach (int x in new[] { -11, 11 }) Round(x, 46, -4, 3, 7, Brass, SlotMetal);
        Part("圆镜");
        for (int x = -30; x <= 30; x++)
            for (int y = -30; y <= 30; y++)
            {
                int d = x * x + y * y;
                if (d <= 900) Block(x, 93 + y, -10, x, 93 + y, -7, d > 760 ? Brass : 0xf6fcff, d > 760 ? SlotMetal : Mirror);
            }
        Part("镜前灯");
        foreach (int x in new[] { -41, 41 })
        {
            Block(x - 2, 89, -10, x + 2, 93, -4, Brass, SlotMetal);
            Round(x, 77, -3, 3, 28, Brass, SlotMetal);
            Round(x, 80, -3, 3, 22, 0xffbc74, SlotGlow);
        }
        Part("置物架与小物");
        Block(52, 71, -10, 82, 73, 2, Oak);
        Block(52, 73, 3, 82, 73, 3, Brass, SlotMetal);
        foreach (int x in new[] { 56, 77 })
            Block(x, 64, -10, x + 1, 70, -8, Brass, SlotMetal);
        foreach (int x in new[] { 58, 69 })
        {
            int h = x == 58 ? 9 : 13;
            Round(x, 74, -4, 4, h, x == 58 ? 0xeac892 : 0x154754, Porcelain);
            Round(x, 74 + h, -4, 4, 2, Brass, SlotMetal);
            Block(x - 2, 76, 0, x + 2, 80, 0, Cream);
        }
        Part("窗边绿植");
        Plant(-44, 46, 12, 14);
        Part("香氛与洗护");
        foreach (int x in new[] { 32, 43 })
        {
            int h = x == 32 ? 13 : 18;
            Round(x, 46, 7, 4, h, 0x763522, Porcelain);
            Round(x, 49, 7, 4, 6, Cream);
            Round(x, 46 + h, 7, 2, 3, Ink, SlotMetal);
            Block(x, 49 + h, 6, x + 5, 49 + h, 8, Ink);
        }
        Part("叠放浴巾");
        for (int i = 0; i < 3; i++)
        {
            int y = 46 + i * 4;
            Block(30 + i, y, 18, 53 - i, y + 3, 32, i == 1 ? 0xb76849 : Cream);
            Block(34, y, 18, 35, y + 3, 32, 0x275961);
            Block(37, y, 18, 37, y + 3, 32, 0x427783);
            Block(30 + i, y, 33, 53 - i, y, 33, i == 1 ? 0x793d35 : 0xc0b299);
        }
        Part("浴室地毯");
        for (int x = -46; x <= 46; x++)
            for (int z = 49; z < 97; z++)
                Dot(x, 2, z, (Math.Abs(x) + z) % 16 < 3 ? Cream : 0xbc6951);
        Part("对墙与挂巾");
        Block(-76, 0, 192, 84, 140, 192, 0xe7dbc1);
        Block(-69, 77, 186, 63, 79, 188, Brass, SlotMetal);
        for (int x = -60; x < 50; x += 42)
            Block(x, 30, 184, x + 23, 80, 187, x == -18 ? 0xb45b42 : 0x296865);
        Part("睡衣与衣领");
        const int skin = 0xf2ab82, hair = 0x482b32, pajama = 0x265067;
        const int cx = -10, cz = 57;
        for (int y = 3; y <= 74; y++)
        {
            int width = y < 39 ? 12 : y > 67 ? 19 - (y - 67) : 16;
            int depth = y < 38 ? 6 : 10;
            for (int x = -width; x <= width; x++)
            {
                if (y < 38 && Math.Abs(x) < 2) continue;
                int r = depth - Math.Abs(x) * 3 / width;
                Block(cx + x, y, cz - r, cx + x, y, cz + r, y < 7 ? Ink : y is 38 or 39 || x % 7 == 0 ? 0x527c85 : pajama);
            }
        }
        foreach (int sign in new[] { -1, 1 })
        {
            for (int i = 0; i < 24; i++)
                Round(cx + sign * (16 + i / 5), 67 - i, cz - i / 2, 5, 1, i > 20 ? Cream : pajama);
            Round(cx + sign * 20, 46, 40, 4, 5, skin);
        }
        Round(cx, 71, cz, 7, 9, skin);
        Round(cx, 73, cz, 11, 3, Cream);
        Round(cx, 75, cz, 10, 2, 0x427189);
        Part("睡眼与乱发");
        // 五官朝向镜面。眼睑压住虹膜上部，镜中表情由场景光线反射得到。
        for (int y = -15; y <= 19; y++)
            for (int x = -19; x <= 19; x++)
            {
                int a = Math.Abs(x);
                if (a > Math.Min(18, 11 + (y + 15) * 2) || y > 17 && a > 12) continue;
                int fringe = 7 + (int)(3 * Math.Sin(x * .62)) + (x > 5 ? 2 : 0);
                int z = cz - 14 + Math.Max(0, a - 12) / 2 + Math.Max(0, -y - 11);
                int back = cz + 15 - Math.Max(0, a - 12) - Math.Max(0, -y - 6);
                Block(cx + x, 93 + y, z, cx + x, 93 + y, back, skin);
                if (y >= fringe || a > 15)
                    Block(cx + x, 93 + y, z - 2, cx + x, 93 + y, cz, hair);
                if (y > -10 + Math.Abs(x % 5))
                    Block(cx + x, 93 + y, cz + 1, cx + x, 93 + y, back + 2,
                        y > 10 && (x + y / 3) % 7 is 1 or 2 ? 0x764238 : hair);
            }
        foreach (int sign in new[] { -1, 1 })
        {
            int x = cx + sign * 8;
            Block(x - 4, 91, 42, x + 4, 93, 42, 0xffe7ce);
            Block(x - 2, 91, 41, x + 1, 93, 41, 0x342332);
            Dot(x, 92, 40, 0xffedc9);
            Block(x - 5, 94, 41, x + 5, 94, 42, 0x44212b);
            Block(x - 3, 89, 42, x + 3, 89, 42, 0xc67667);
            Block(x - 4, 98, 42, x + 4, 99, 42, hair);
            Block(x - 3, 87, 42, x + 2, 88, 42, 0xed8b73);
        }
        Block(cx - 1, 87, 40, cx + 1, 90, 42, 0xe69873);
        Block(cx - 3, 83, 42, cx + 2, 83, 42, 0x9a5249);
        for (int i = 0; i < 10; i++)
            Block(cx - 5 + i, 110 + i / 2, cz - 7, cx + i, 113 + i / 2, cz + 2, hair);
        Block(cx + 4, 115, cz - 7, cx + 10, 117, cz - 3, hair);
    }

    private void Coffee()
    {
        const int enamel = 0xb42c27, steel = 0xd2dbd9;
        Part("橡木吧台与墙砖");
        int[] wood = [0x8b4a2d, 0xa5613d, 0xa95433, 0xbc6b42];
        for (int z = -55; z < 160; z += 10)
            for (int x = -260; x < 160; x++)
                Block(x, 0, z, x, 2, z + 9, wood[Hash(x / 28, 0, z, 27) % 4]);
        Block(-260, 0, -56, 155, 134, -56, 0x586864);
        for (int y = 3; y < 134; y += 8)
            for (int x = -260 + (y / 8 % 2) * 8; x < 160; x += 16)
                Block(x, y, -55, x + 14, y + 6, -55, 0x174142 + Hash(x, y, 1) % 14 * 0x010202, Porcelain);
        Part("层板与咖啡罐");
        Block(-260, 49, -54, 130, 52, -36, Oak);
        Block(-260, 48, -42, 130, 48, -41, 0xffbd63, SlotGlow);
        for (int i = -13; i <= 6; i++)
        {
            int x = i * 16, h = 13 + Hash(i, 1, 27) % 13;
            Round(x, 53, -45, 6, h, i % 2 == 0 ? 0x482a26 : 0x154242, Porcelain);
            Round(x, 53 + h, -45, 6, 2, Brass, SlotMetal);
            Block(x - 3, 57, -39, x + 3, 63, -39, Cream);
            Block(x - 2, 60, -38, x + 2, 60, -38, Oak);
        }
        Part("复古咖啡机");
        Block(-37, 3, -20, 28, 6, 22, Ink);
        Block(-37, 7, -20, 28, 10, 22, enamel, Porcelain);
        Block(-37, 11, -20, 28, 38, -6, enamel, Porcelain);
        Block(-33, 11, -5, 24, 37, -5, steel, SlotMetal);
        Block(-37, 38, -20, 28, 59, 17, enamel, Porcelain);
        Block(-35, 60, -19, 26, 61, 15, Ink);
        for (int x = -36; x <= 27; x += 63) Block(x, 10, -20, x + 1, 37, -2, Brass, SlotMetal);
        foreach (int y in new[] { 39, 57 }) Block(-36, y, 18, 27, y + 1, 18, Brass, SlotMetal);
        for (int x = -31; x < 25; x += 3) Block(x, 11, 0, x + 1, 11, 21, steel, SlotMetal);
        Part("压力表与控制键");
        for (int x = -8; x <= 8; x++)
            for (int y = -8; y <= 8; y++)
            {
                int d = x * x + y * y;
                if (d <= 64) Block(x - 5, y + 48, 18, x - 5, y + 48, 20, d > 42 ? Brass : d > 34 ? Ink : Cream, d > 42 ? SlotMetal : (ushort)0);
            }
        for (int i = 0; i < 5; i++) Dot(-5 + i, 48 + i, 21, enamel);
        for (int x = -29; x <= 20; x += 7)
        {
            if (Math.Abs(x + 5) < 11) continue;
            Block(x, 46, 18, x + 4, 51, 20, Ink);
            Block(x + 1, 48, 21, x + 3, 50, 21, x % 2 == 0 ? 0xffb349 : 0x52ecb1, SlotGlow);
        }
        Part("冲煮头与蒸汽棒");
        foreach (int x in new[] { -20, 10 })
        {
            Round(x, 34, 9, 7, 4, steel, SlotMetal);
            Round(x, 32, 9, 6, 2, Ink);
            Round(x, 30, 9, 4, 2, Brass, SlotMetal);
            Block(x - 1, 32, 14, x + 1, 34, 25, steel, SlotMetal);
            Block(x - 2, 31, 26, x + 2, 35, 40, Ink);
            Block(x - 2, 31, 39, x + 2, 35, 40, Brass, SlotMetal);
            Round(x, 24, 9, 1, 6, 0x723116);
        }
        Block(26, 24, 14, 27, 37, 15, steel, SlotMetal);
        Block(26, 23, 14, 34, 24, 15, steel, SlotMetal);
        Block(33, 14, 14, 34, 23, 15, steel, SlotMetal);
        Part("咖啡杯与拉花");
        void Cup(int x, int y, int z, int r, int color)
        {
            Round(x, y, z, r + 2, 1, color, Porcelain);
            for (int i = 1; i <= r + 3; i++) Round(x, y + i, z, r - 2 + i * 2 / (r + 3), 1, color, Porcelain);
            Round(x, y + r + 3, z, r - 1, 1, 0xb16232);
            for (int i = -r / 2; i <= r / 2; i++)
            {
                int w = (r / 2 - Math.Abs(i)) / 2 + 1;
                Block(x - w, y + r + 3, z + i, x + w, y + r + 3, z + i, Cream);
            }
            for (int i = 0; i < 18; i++)
            {
                int u = (int)(Math.Sin(i * .18) * 4), v = (int)(Math.Cos(i * .18) * 3);
                Block(x + r - 2 + u, y + r - 1 + v, z - 1, x + r + u, y + r + v, z + 1, color, Porcelain);
            }
        }
        Cup(-20, 12, 9, 7, Cream); Cup(10, 12, 9, 7, Cream);
        Cup(41, 3, 29, 10, 0x2b8884);
        for (int i = -1; i <= 1; i++) Cup(-8 + i * 19, 62, -3, 7, i == 0 ? 0x339591 : Cream);
        Part("手摇磨豆机");
        Block(-67, 3, 0, -46, 21, 21, Oak);
        Block(-65, 5, 22, -48, 17, 23, 0x6a3724);
        Round(-56, 22, 10, 10, 3, Brass, SlotMetal);
        for (int i = 0; i < 11; i++) Round(-56, 25 + i, 10, 5 + i / 2, 1, Ink, SlotMetal);
        Block(-57, 36, 9, -55, 42, 11, Brass, SlotMetal);
        Block(-72, 41, 9, -56, 42, 11, Brass, SlotMetal);
        Round(-71, 43, 10, 3, 5, Oak);
        Part("散落咖啡豆");
        for (int i = 0; i < 24; i++)
        {
            int x = -62 + Hash(i, 0, 4) % 52, z = 27 + Hash(i, 1, 4) % 18;
            Block(x, 3, z, x + 2, 4, z + 1, i % 2 == 0 ? 0x4d2b21 : 0x321b18);
            Dot(x + 1, 4, z, 0x9b5d36);
        }
        Part("吧台绿植");
        Plant(52, 3, -16, 20);
    }

    private void Coast()
    {
        const int red = 0xb62e2c, slate = 0x334153;
        Part("潮汐与浪花");
        int[] sea = [0x103455, 0x125170, 0x116585, 0x15869a, 0x37a5aa, 0x8ad0bc];
        double Shore(int x, int z) => Math.Sqrt(x * x + z * z * 1.4) + 4 * Math.Sin(x * .24) + 3 * Math.Cos(z * .32) + 2 * Math.Sin(x * .34 + z * .18);
        // 海平线与镜头水平轴平行。涌浪沿近岸等深线弯折，在浅滩生成破碎白沫。
        for (int x = -365; x <= 365; x++)
            for (int z = -318; z <= 124; z++)
            {
                double d = Shore(x, z);
                if (d < 22) continue;
                double noise = Fbm(x, z, 93, 4, .054F);
                double phase = z * .29 + x * .042 + noise * 5 + Math.Sin(x * .12 + z * .07);
                double swell = Math.Sin(phase) + .45 * Math.Cos(z * .47 - x * .06) + noise;
                double breaker = Math.Sin(d * .51 + noise * 4);
                int h = (int)Math.Clamp(1.4 + swell + Math.Max(0, breaker) * (d < 72 ? 2 : 0), 0, 6);
                int k = Math.Clamp((int)(noise * 3 + swell * .72 + Math.Max(0, 80 - d) * .061), 0, 5);
                bool foam = d < 55 + noise * 8 || (d < 78 && breaker > .66 && noise > .4) || swell > 2.03;
                if (foam && Hash(x, 0, z) % 7 != 0) Block(x, h - 1, z, x, h, z, noise > .5 ? 0xfffcec : 0xbce6df);
                else Block(x, h - 1, z, x, h, z, sea[k], Porcelain);
            }
        Part("海蚀崖与草坡");
        int[] stone = [0x35394b, 0x505064, 0x655869, 0x806969, 0x534961];
        for (int x = -67; x <= 67; x++)
            for (int z = -56; z <= 56; z++)
            {
                double d = Shore(x, z);
                if (d > 52) continue;
                int h = Math.Clamp((int)((53 - d) * 1.9) + Hash(x / 4, 0, z / 4) % 5, 2, 26);
                for (int y = 0; y < h; y++)
                    if (d >= 23 || y >= 24) Dot(x, y, z, stone[Hash(x / 4, y / 6, z / 4) % 5]);
                bool path = z > 0 && Math.Abs(x - 11 * Math.Sin(z * .12)) < 4;
                Dot(x, h, z, h < 15 ? 0x95857b : path ? 0xd59d64 : Hash(x / 2, 4, z / 2) % 2 == 0 ? 0x5f813f : 0x90aa4b);
                if (h >= 22 && !path && d > 24 && Hash(x, 3, z) % 8 == 1)
                    Block(x, h + 1, z, x, h + 1 + Hash(x, 7, z) % 3, z, Hash(x, 4, z) % 4 == 0 ? 0xffd363 : 0x8d9c39);
            }
        Part("灯塔与螺旋窗");
        for (int i = 0; i < 66; i++)
        {
            int r = 14 - i / 12;
            Round(-9, 27 + i, -4, r, 1, i < 6 ? slate : i is >= 18 and < 31 or >= 44 and < 56 ? red : Cream);
            if (i % 13 == 0 && i < 65) Round(-9, 27 + i, -4, r + 1, 1, i == 0 ? Ink : 0x9e7b5b);
            if (i % 12 is >= 5 and <= 10)
            {
                if (i / 12 % 2 == 0) Block(-10, 27 + i, r - 4, -8, 27 + i, r - 4, Ink);
                else Block(r - 9, 27 + i, -5, r - 9, 27 + i, -3, Ink);
            }
        }
        Block(-13, 27, 9, -5, 40, 11, slate);
        Block(-14, 40, 9, -4, 41, 14, Ink);
        foreach (int x in new[] { -15, -3 })
        {
            Block(x, 34, 10, x, 39, 11, Ink);
            Block(x, 35, 12, x, 38, 12, 0xffc065, SlotGlow);
        }
        for (int j = 0; j < 5; j++) Block(-14, 26, 13 + j, -4, 30 - j, 13 + j, slate);
        Block(-9, 123, -4, 4, 125, -4, red);
        Block(-11, 27, 12, -7, 37, 12, red);
        Dot(-8, 32, 13, Brass);
        Part("灯室与环形栈道");
        Round(-9, 93, -4, 13, 3, Ink);
        Round(-9, 96, -4, 9, 2, red);
        Round(-9, 98, -4, 6, 11, 0xffb44c, SlotGlow);
        for (int i = 0; i < 96; i++)
        {
            double a = Math.Tau * i / 96;
            int x = -9 + (int)Math.Round(Math.Cos(a) * 12), z = -4 + (int)Math.Round(Math.Sin(a) * 12);
            Block(x, i % 6 == 0 ? 96 : 101, z, x, 101, z, Ink);
            if (i % 12 == 0)
            {
                x = -9 + (int)Math.Round(Math.Cos(a) * 8); z = -4 + (int)Math.Round(Math.Sin(a) * 8);
                Block(x, 98, z, x, 109, z, Ink);
            }
        }
        for (int y = 0; y < 10; y++) Round(-9, 109 + y, -4, 11 - y, 1, y == 0 ? Ink : red);
        Round(-9, 119, -4, 1, 7, Ink);
        Part("守塔人小屋");
        Block(7, 27, -16, 32, 43, 6, 0xf2d5ad);
        for (int i = 0; i <= 12; i++)
        {
            Block(7, 44 + i, -16 + i, 32, 44 + i, 6 - i + 2, Cream);
            foreach (int z in new[] { -18 + i, 8 - i }) Block(5, 43 + i, z, 34, 44 + i, z, red);
        }
        Block(11, 46, -13, 14, 58, -10, slate);
        Block(10, 58, -14, 15, 59, -9, Ink);
        for (int i = 0; i < 13; i++)
            for (int x = 5; x <= 34; x++)
                Block(x, 43 + i, 8 - i, x, 44 + i, 9 - i, Hash(x / 3, i, 3) % 2 == 0 ? 0x314766 : 0x3e5371);
        Block(5, 55, -5, 34, 56, -3, Ink);
        Block(6, 42, 8, 33, 43, 9, Oak);
        for (int x = 9; x <= 30; x += 16)
        {
            Block(x, 46, 6, x + 7, 51, 8, 0xebc28b);
            Block(x + 2, 47, 9, x + 5, 50, 9, 0xffb565, SlotGlow);
            for (int j = 0; j <= 4; j++) Block(x - 1 + j, 52 + j, 3, x + 8 - j, 52 + j, 10, slate);
        }
        Block(7, 27, 6, 32, 30, 7, slate);
        for (int x = 10; x < 33; x += 8)
        {
            Block(x, 32, 7, x + 5, 39, 7, Ink);
            Block(x + 1, 33, 8, x + 4, 38, 8, 0xffac45, SlotGlow);
            Block(x + 2, 33, 9, x + 2, 38, 9, Oak);
        }
        Part("白色木围栏");
        for (int x = -26; x <= 25; x++)
        {
            int z = 23 - Math.Abs(x) / 4;
            if (Math.Abs(x - 6) < 5) continue;
            Block(x, Hash(x, 0, 1) % 2 + 30, z, x, 32, z, Cream);
            if (x % 5 == 0) Block(x, 25, z, x, 35, z, Cream);
        }
        Part("礁石与野花");
        for (int i = 0; i < 58; i++)
        {
            double angle = i * 2.4;
            int distance = 48 + Hash(i, 2, 3) % 21;
            int x = (int)(distance * Math.Cos(angle)), z = (int)(distance * .84 * Math.Sin(angle));
            int r = 2 + Hash(i, 8, 3) % 6;
            for (int j = 1; j <= r + 1; j++) Round(x, j, z, r - j / 2, 1, stone[(i + j / 4) % 5]);
        }
        for (int i = 0; i < 26; i++)
        {
            int x = Hash(i, 2, 11) % 64 - 32, z = Hash(i, 6, 13) % 15 + 10;
            if (Shore(x, z) > 37 || Math.Abs(x - 6) < 6) continue;
            Round(x, 25, z, 3, 4, 0x486334);
            Round(x, 29, z, 2, 2, 0x779449);
            Dot(x, 31, z, i % 2 == 0 ? 0xf8b443 : 0xf9e8bb);
        }
        Part("帆船与海鸟");
        foreach (int x in new[] { -94, 112 })
        {
            int z = x < 0 ? -69 : -123;
            Block(x - 13, 3, z - 3, x + 13, 6, z + 3, Oak);
            Block(x - 15, 6, z - 3, x + 15, 7, z + 3, Ink);
            Block(x, 7, z, x, 37, z, Oak);
            for (int j = 0; j < 27; j++)
            {
                Block(x - 13 + j / 2, 9 + j, z, x - 1, 9 + j, z, Cream);
                if (j < 22) Block(x + 1, 9 + j, z, x + 12 - j / 2, 9 + j, z, 0xd45c36);
            }
        }
        for (int i = 0; i < 7; i++)
        {
            int x = 39 + i * 8, y = 89 + Hash(i, 1, 9) % 24;
            for (int j = -4; j <= 4; j++) Dot(x + j, y + Math.Abs(j) / 2, -20 - i * 4, Ink);
        }
        Part("夕阳与层云");
        // 使用独立的体素布景构成远处的日轮和云层，实际照明仍由太阳控制。
        for (int x = -24; x <= 24; x++)
            for (int y = -24; y <= 24; y++)
                if (x * x + y * y <= 576) Dot(x - 153, y + 87, -237, 0xffcc78, SlotGlow);
        for (int i = 0; i < 19; i++)
        {
            int cx = Hash(i, 2, 5) % 560 - 280, cy = 69 + Hash(i, 3, 9) % 74;
            int radius = 16 + Hash(i, 0, 2) % 52;
            for (int x = -radius; x <= radius; x++)
            {
                float n = Fbm(x, cy, 61, 3, .06F);
                int height = (int)((n * 14 - 3) * (1 - Math.Abs(x) / (float)radius));
                if (height < 1) continue;
                Block(cx + x, cy, -216 + i, cx + x, cy + height, -216 + i, 0xf4b7a0);
                Dot(cx + x, cy, -215 + i, 0xffdfad);
            }
        }
        Part("远海礁群");
        for (int i = 0; i < 24; i++)
        {
            int x = Hash(i, 7, 9) % 310 - 180, z = -90 - Hash(i, 4, 5) % 82;
            int r = 8 + Hash(i, 3, 8) % 18;
            for (int j = 0; j < r; j++) Round(x, j, z, r - j * 3 / 4, 1, stone[i % 5]);
        }
    }
}

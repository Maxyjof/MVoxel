using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Voxels;
using static MVoxel.Editor.Templates.TemplateKit;

namespace MVoxel.Editor.Templates;

/// <summary>夜班电车。沿负 Z 轴取景，前后街区间保留巷道，近景倒影来自实际招牌。</summary>
internal sealed class NeonStreet
{
    private const ushort WetStone = 5, Puddle = 6, Window = 7;
    private const int Ink = 0x15172d, Steel = 0x455675, Jade = 0x10dbe9, Rose = 0xff165a,
        Amber = 0xff9631, Warm = 0xffcc87, Violet = 0x914eff, Porcelain = 0xfce6c7;
    private readonly List<(string Name, VoxelWorld World)> _parts = [];
    private VoxelWorld _world = null!;

    internal static void Materials(List<(int Slot, MaterialAsset Asset)> materials)
    {
        materials.Clear();
        materials.Add((SlotGlass, new() { Name = "临街橱窗", Roughness = .035F, Metallic = 0, Ior = 1.48F,
            Opacity = .055F, AbsorptionStep = .2F, VolumeScattering = 0 }));
        materials.Add((SlotMetal, new() { Name = "拉丝钢板", Metallic = .86F, Roughness = .25F }));
        materials.Add((SlotGlow, new() { Name = "霓虹灯管", EmissiveScale = 4F }));
        materials.Add((WetStone, new() { Name = "湿路砖", Metallic = .28F, Roughness = .23F, Specular = 1.5F }));
        materials.Add((Puddle, new() { Name = "路面积水", Metallic = .54F, Roughness = .055F, Specular = 1.8F }));
        materials.Add((Window, new() { Name = "楼窗灯光", EmissiveScale = .62F }));
    }

    internal static void Light(RenderSettings r)
    {
        r.ShowGround = false;
        r.ShowWater = false;
        r.CameraFovDegrees = 40;
        r.PathTracingEnabled = true;
        r.PathMaxAccumulatedSamples = 512;
        r.PathSamplesPerFrame = 3;
        r.PathAdaptiveSampling = true;
        r.PathDenoising = true;
        r.PathDenoiseStrength = .64F;
        r.MaxBounces = 6;
        r.RadianceClamp = 25;
        r.EmissiveVoxels = r.EmissiveDirectSampling = r.EmissiveLightTree = true;
        r.EmissiveIntensity = 1.75F;
        r.SunEnabled = true;
        r.SunColor = new(.4F, .58F, 1);
        r.SunElevationDegrees = 62;
        r.SunAzimuthDegrees = 308;
        r.SunIntensity = .42F;
        r.ShadowSoftness = .16F;
        r.SkyTop = new(.012F, .014F, .066F);
        r.SkyHorizon = new(.18F, .09F, .3F);
        r.SkyAmbient = .55F;
        r.FogColor = new(.09F, .095F, .26F);
        r.FogStart = 88;
        r.FogDensity = .007F;
        r.FogMaxOpacity = .74F;
        r.FogSunScatterStrength = .02F;
        r.WeatherRainIntensity = .13F;
        r.WeatherWindDirection = 112;
        r.WeatherWindStrength = 1.6F;
        r.WeatherViewDistance = 142;
        r.WeatherSeed = 83;
        r.BloomEnabled = true;
        r.BloomIntensity = .36F;
        r.BloomThreshold = .82F;
        r.BloomRadius = 19;
        r.Vignette = .26F;
        r.DepthOfField = false;
        r.Tone = ToneCurve.AcesNarkowicz;
        r.Exposure = -.12F;
    }

    internal static VoxelWorld Preview()
    {
        var world = new VoxelWorld();
        foreach (var (_, part) in Build())
            foreach (var (position, value) in part.EnumerateOccupied()) world.Set(position, value);
        return world;
    }

    internal static List<(string Name, VoxelWorld World)> Build()
    {
        var scene = new NeonStreet();
        scene.Street();
        scene.Skyline();
        scene.Rail();
        scene.Shop(-1, 12);
        scene.Shop(1, 5);
        scene.Lamps();
        scene.Traveller();
        return scene._parts;
    }

    private void Part(string name)
    {
        _world = new VoxelWorld();
        _parts.Add((name, _world));
    }

    private void B(int x, int y, int z, int a, int b, int c, int rgb, ushort slot = 0)
    {
        var flags = slot switch
        {
            SlotGlass => VoxelFlags.Translucent,
            SlotGlow or Window => VoxelFlags.Emissive,
            _ => VoxelFlags.None
        };
        var value = new VoxelValue(new Rgba32((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb), slot, flags);
        Box(_world, Math.Min(x, a), y, z, Math.Max(x, a), b, c, value);
    }

    private void P(int x, int y, int z, int rgb, ushort slot = 0) => B(x, y, z, x, y, z, rgb, slot);

    private void Street()
    {
        Part("湿路面与斑马线");
        int[] stones = [0x475069, 0x403f5a, 0x373d54, 0x3f485d];
        for (int z = -132; z <= 105; z++)
        for (int x = -60; x <= 60; x++)
        {
            int edge = Math.Abs(x);
            bool sidewalk = edge >= 16;
            int tile = Hash((x + 60) / 5, 9, (z + 132) / 3) % 4;
            bool zebra = z is >= 34 and <= 42 && edge < 16 && (x + 16) % 5 < 3;
            bool paint = edge is 13 or 14 && z < 30 || x == 0 && (z + 140) % 21 < 8 && z < 30;
            bool pool = Fbm(x, z * .59F, 984, 4, .11F) > .46F;
            int rgb = sidewalk ? edge == 16 ? 0x9594a2 : stones[tile]
                : zebra ? 0x9ea1aa : paint ? 0xffac39 : pool ? 0x4d5871 : stones[tile];
            B(x, 0, z, x, sidewalk ? 1 : 0, z, rgb, pool && !sidewalk ? Puddle : WetStone);
            if (edge == 15 && (z + 137) % 23 < 5) P(x, 0, z, z % 2 == 0 ? Ink : Steel, SlotMetal);
        }

        // 两侧路桩与反光条。
        foreach (int x in new[] { -17, 17 })
        for (int z = 25; z <= 61; z += 12)
        {
            B(x, 2, z, x, 6, z, Steel, SlotMetal);
            P(x, 5, z, Amber, Window);
            P(x, 7, z, Ink);
        }
    }

    private void Skyline()
    {
        Part("远城与巷口");
        int[] lit = [0xffb15a, 0x55b4ed, 0x937ee4, 0xace9ff];
        for (int i = -5; i <= 5; i++)
        {
            int x = i * 18, z = -118 + Hash(i, 7, 4) % 28;
            int height = 40 + Hash(i, 9, 6) % 66;
            B(x - 9, 1, z, x + 8, height, z, i % 2 == 0 ? 0x273357 : 0x291f4b);
            B(x - 6, height + 1, z, x + 4, height + 4, z, Ink);
            B(x, height + 5, z, x, height + 13, z, Steel);
            P(x, height + 14, z, Rose, SlotGlow);
            for (int y = 4; y < height - 2; y += 5)
            for (int dx = -7; dx <= 6; dx += 4)
            {
                int shade = Hash(i, y, dx);
                if (shade % 5 < 2)
                    B(x + dx, y, z + 1, x + dx + 1, y + 2, z + 1, lit[shade % 4], Window);
            }
        }
        foreach (int side in new[] { -1, 1 })
        {
            for (int i = 0; i < 4; i++)
            {
                int z = -25 - i * 17;
                int height = 45 + Hash(side, i, 19) % 29;
                int x = side * (19 + i % 2 * 4);
                B(x, 2, z - 16, x, height, z, i % 2 == 0 ? 0x353953 : 0x463552);
                B(x, 2, z, side * 52, height, z, Ink);
                for (int y = 5; y < height - 4; y += 8)
                {
                    for (int dz = 2; dz < 16; dz += 5)
                        if (Hash(dz, side, y + i) % 3 != 0)
                            B(x - side, y, z - dz - 2, x - side, y + 3, z - dz, lit[Hash(dz, i, y) % 4], Window);
                }
                B(x - side, 19, z, x - 4 * side, 43, z + 1, Ink);
                int tint = lit[Hash(z, 12, side) % 4];
                for (int y = 21; y <= 41; y += 4)
                    B(x - 3 * side, y, z + 2, x - 2 * side, y + 1, z + 2, tint, SlotGlow);
            }
        }
    }

    private void Rail()
    {
        Part("高架钢梁");
        B(-54, 24, -50, 54, 26, -39, 0x353757);
        B(-54, 27, -47, 54, 27, -42, Steel, SlotMetal);
        foreach (int x in new[] { -12, 12 })
        {
            B(x - 1, 1, -48, x + 1, 23, -41, 0x4f5273);
            B(x - 3, 21, -48, x + 3, 23, -41, Steel);
            B(x - 1, 3, -40, x + 1, 4, -40, Amber);
            B(x, 9, -40, x, 19, -40, Jade, Window);
        }
        for (int x = -52; x < 51; x += 6)
        {
            B(x, 24, -38, x + 1, 26, -38, Steel);
            B(x + 1, 23, -41, x + 4, 23, -40, Warm, SlotGlow);
        }

        Part("夜班电车");
        for (int x = -49; x < 49; x += 34)
        {
            B(x, 28, -46, x + 31, 29, -42, Ink);
            B(x, 30, -47, x + 31, 38, -41, 0xb6c6df, SlotMetal);
            B(x, 31, -40, x + 31, 32, -40, 0x005977);
            B(x + 1, 39, -46, x + 30, 39, -42, Steel);
            for (int dx = 2; dx < 31; dx += 5)
            {
                B(x + dx, 34, -40, x + dx + 2, 36, -40, (dx + x) % 3 == 0 ? 0x7ac3da : Warm, Window);
                if (dx is 2 or 27)
                {
                    B(x + dx - 1, 30, -40, x + dx - 1, 37, -40, Ink);
                    B(x + dx + 3, 30, -40, x + dx + 3, 37, -40, Ink);
                }
                else if (dx == 12) P(x + dx + 1, 34, -39, Ink);
            }
        }
    }

    private void Shop(int side, int z)
    {
        bool noodles = side < 0;
        int accent = noodles ? Rose : Jade;
        int trim = noodles ? 0x9d4235 : 0x236673;
        Part(noodles ? "深夜面馆" : "蓝调唱片店");
        // 门面从巷口向两边展开。局部坐标沿外墙递增，商铺内部留出橱窗空间。
        void Wall(int u, int y, int d, int a, int b, int c, int rgb, ushort material = 0) =>
            B(side * u, y, z + d, side * a, b, z + c, rgb, material);

        Wall(18, 2, -26, 56, 56, -26, Ink);
        Wall(18, 2, -26, 18, 56, -1, trim);
        Wall(56, 2, -26, 56, 56, 0, Ink);
        Wall(18, 19, -26, 56, 19, 1, Ink);
        Wall(18, 20, 0, 56, 56, 0, noodles ? 0x56304a : 0x263655);
        Wall(18, 57, -26, 56, 57, 0, Steel);
        Wall(18, 2, 0, 56, 4, 0, trim);
        Wall(18, 5, 0, 56, 18, 0, 0xb6e4f6, SlotGlass);
        Wall(19, 3, -9, 55, 18, -9, noodles ? 0x9f5151 : 0x235775);
        Wall(20, 17, -6, 54, 17, -6, noodles ? Warm : Jade, SlotGlow);
        for (int u = 18; u <= 56; u += 7)
        {
            Wall(u, 2, 0, u, 19, 1, Ink);
            Wall(u, 14, 1, u + 6, 14, 1, Steel);
            // 面馆吧台、碗盏与唱片店分格货架分开布置。
            if (noodles)
            {
                Wall(u + 1, 2, -5, u + 5, 7, -3, 0x622f38);
                Wall(u, 8, -6, u + 6, 8, -2, 0xdf834a);
                Wall(u + 2, 9, -4, u + 4, 9, -3, Porcelain);
                Wall(u + 1, 10, -4, u + 5, 10, -3, 0xef5242);
                Wall(u + 3, 11, -4, u + 5, 11, -3, Porcelain);
                Wall(u + 1, 14, 2, u + 5, 18, 2, 0xad1535);
                Wall(u + 3, 15, 3, u + 3, 17, 3, Warm);
                Wall(u + 2, 16, 3, u + 4, 16, 3, Warm);
            }
            else
            {
                for (int y = 5; y < 16; y += 5)
                {
                    Wall(u, y, -5, u + 6, y, -3, Ink);
                    for (int i = 0; i < 6; i++)
                        Wall(u + i, y + 1, -5, u + i, y + 3, -4, Hash(i, y, u) % 3 == 0 ? Rose : Jade);
                    Wall(u + 2, y + 1, -3, u + 4, y + 3, -3, Ink);
                    Wall(u + 3, y + 2, -3, u + 3, y + 2, -3, Amber, Window);
                }
            }
        }
        Wall(18, 2, 0, 24, 3, 1, Ink);
        Wall(20, 7, 1, 20, 10, 1, Porcelain, SlotMetal);

        for (int y = 31; y < 56; y += 10)
        {
            Wall(18, y - 1, 1, 56, y - 1, 2, Ink);
            for (int u = 20; u < 54; u += 7)
            {
                Wall(u, y, 1, u + 4, y + 6, 1, Ink);
                if (Hash(u, y, z) % 4 == 0)
                {
                    Wall(u, y + 1, 2, u + 4, y + 5, 2, 0x68758d, SlotMetal);
                    for (int dy = 2; dy <= 4; dy += 2) Wall(u + 1, y + dy, 3, u + 3, y + dy, 3, Ink);
                }
                else
                {
                    bool lit = Hash(y, u, side) % 3 != 0;
                    int color = lit ? noodles ? Amber : 0x638ee9 : Steel;
                    Wall(u, y + 1, 2, u + 4, y + 5, 2, color, lit ? Window : (ushort)0);
                    Wall(u + 2, y, 2, u + 2, y + 6, 2, Ink);
                    Wall(u, y + 4, 2, u + 4, y + 4, 2, Ink);
                }
            }
        }

        Part(noodles ? "暖帘与汤碗招牌" : "唱片灯箱与雨棚");
        Wall(18, 20, 1, 56, 29, 2, Ink);
        Wall(18, 20, 3, 56, 20, 3, accent, SlotGlow);
        Wall(18, 29, 3, 56, 29, 3, accent, SlotGlow);
        for (int i = 0; i < 5; i++)
            Wall(18, 18 - i / 2, 4 + i, 56, 18 - i / 2, 4 + i, i == 4 ? accent : trim, i == 4 ? Window : (ushort)0);
        Wall(18, 18, 1, 56, 18, 3, Ink);
        Wall(19, 15, 7, 55, 15, 7, noodles ? Warm : Jade, SlotGlow);
        Word(noodles ? "RAMEN" : "VINYL", noodles ? -42 : 22, 22, z + 3, noodles ? Warm : Jade);

        // 双支架悬挑招牌。用体素描线保留从街道两端看到的厚度。
        Wall(13, 30, 0, 17, 30, 1, Steel, SlotMetal);
        Wall(13, 42, 0, 17, 42, 1, Steel, SlotMetal);
        int cx = side * 13;
        for (int dx = -7; dx <= 7; dx++)
        for (int dy = -7; dy <= 7; dy++)
        {
            int r = dx * dx + dy * dy;
            if (r > 54) continue;
            B(cx + dx, 36 + dy, z + 2, cx + dx, 36 + dy, z + 3, Ink);
            if (r >= 41) P(cx + dx, 36 + dy, z + 4, accent, SlotGlow);
            if (noodles)
            {
                if (dy is >= -4 and <= -1 && Math.Abs(dx) <= 5 + dy)
                    P(cx + dx, 36 + dy, z + 4, Amber, SlotGlow);
                if (dy is >= 1 and <= 4 && (dx is -3 or 0 or 3))
                    P(cx + dx + (dy == 3 ? 1 : 0), 36 + dy, z + 4, Warm, Window);
            }
            else if (r is >= 19 and <= 25 or >= 3 and <= 8)
                P(cx + dx, 36 + dy, z + 4, r > 10 ? Violet : Rose, SlotGlow);
        }
        if (noodles)
        {
            for (int u = 21; u < 48; u += 8)
            {
                Wall(u, 13, 8, u, 15, 8, Ink);
                Wall(u - 1, 9, 7, u + 1, 13, 9, Rose, SlotGlow);
                Wall(u - 1, 8, 7, u + 1, 8, 9, Ink);
                Wall(u - 1, 13, 7, u + 1, 13, 9, Ink);
                Wall(u, 10, 10, u, 11, 10, Amber, SlotGlow);
            }
        }
        else
        {
            Part("自动售货机");
            Wall(20, 2, 4, 28, 14, 9, 0x842453);
            Wall(21, 7, 10, 27, 13, 10, 0x98c8f1, Window);
            Wall(22, 3, 10, 26, 4, 10, Ink);
            for (int u = 21; u <= 27; u += 2)
            for (int y = 8; y <= 11; y += 3)
                Wall(u, y, 11, u, y + 1, 11, (u + y) % 4 == 1 ? Amber : Rose);
            Wall(26, 6, 10, 27, 6, 10, Jade, SlotGlow);
        }
    }

    // 按行记录五格高像素字，左列为高位，斜笔画较多的 M、N 使用加宽字形。
    private void Word(string text, int x, int y, int z, int color)
    {
        foreach (char letter in text)
        {
            int[] rows = letter switch
            {
                'R' => [6, 5, 6, 5, 5], 'A' => [2, 5, 7, 5, 5], 'M' => [17, 27, 21, 17, 17],
                'E' => [7, 4, 6, 4, 7], 'N' => [17, 25, 21, 19, 17], 'V' => [5, 5, 5, 5, 2],
                'I' => [7, 2, 2, 2, 7], 'Y' => [5, 5, 2, 2, 2], 'L' => [4, 4, 4, 4, 7],
                _ => throw new ArgumentOutOfRangeException(nameof(text))
            };
            int width = letter is 'M' or 'N' ? 5 : 3;
            for (int i = 0; i < 5; i++)
            for (int j = 0; j < width; j++)
                if ((rows[i] & (1 << (width - 1 - j))) != 0) P(x + j, y + 4 - i, z, color, SlotGlow);
            x += width + 1;
        }
    }

    private void Lamps()
    {
        Part("街灯与架空线");
        foreach (int side in new[] { -1, 1 })
        {
            int z = side < 0 ? 31 : 28;
            int x = side * 35;
            B(x - 1, 2, z - 1, x + 1, 5, z + 1, Steel, SlotMetal);
            B(x, 6, z, x, 38, z, Steel, SlotMetal);
            B(x, 29, z, x - side * 8, 29, z, Ink, SlotMetal);
            for (int i = 0; i < 4; i++)
                P(x - i * side, 25 + i, z, Steel, SlotMetal);
            B(x - side * 5, 28, z - 1, x - side * 9, 28, z + 1, Ink);
            B(x - side * 6, 27, z - 1, x - side * 8, 27, z + 1, Warm, SlotGlow);
            for (int y = 7; y <= 11; y += 2) P(x, y, z, Amber, Window);
        }
        for (int x = -35; x <= 35; x++)
        {
            int z = 28 + (35 - x) * 3 / 70;
            int sag = (1225 - x * x) / 250;
            P(x, 38 - sag, z, Ink);
            P(x, 37 - sag / 2, z, Ink);
        }
    }

    private void Traveller()
    {
        Part("红伞行人");
        const int x = 4, z = 17;
        B(x - 1, 1, z, x - 1, 5, z, Ink);
        B(x + 1, 1, z - 1, x + 1, 5, z - 1, Ink);
        B(x - 1, 1, z - 1, x - 1, 1, z, 0x723343);
        B(x + 1, 1, z - 2, x + 1, 1, z - 1, 0x723343);
        B(x - 2, 5, z - 1, x + 2, 6, z + 1, 0xe97225);
        B(x - 1, 7, z - 1, x + 1, 10, z + 1, 0xffb732);
        B(x - 2, 7, z, x + 2, 9, z, 0xffb732);
        B(x - 1, 10, z, x + 1, 12, z + 1, Ink);
        B(x - 1, 7, z + 2, x + 1, 9, z + 2, 0x246a85);
        B(x + 2, 8, z, x + 2, 15, z, Steel, SlotMetal);
        for (int i = -7; i <= 7; i++)
        for (int j = -7; j <= 7; j++)
        {
            int d = i * i + j * j;
            if (d > 53) continue;
            int y = d > 36 ? 13 : d > 13 ? 14 : 15;
            int rgb = i == 0 || j == 0 || Math.Abs(i) == Math.Abs(j) ? 0x912045 : 0xff174c;
            P(x + 2 + i, y, z + j, rgb);
            if (d > 36) P(x + 2 + i, 12, z + j, 0xdc1d47);
        }
        P(x + 2, 16, z, Ink, SlotMetal);
    }
}

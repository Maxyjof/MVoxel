using MVoxel.Editor.Templates;
using MVoxel.Project;
using MVoxel.Voxels;

namespace MVoxel.Editor;

// 颜色、半透明与发光标记属于体素。资产只保存表面与介质参数。
internal sealed record MaterialPreset(string Id, string Title, Rgba32 Sample, float Roughness,
    float Metallic, float Specular, float? Ior = null, Rgba32? Absorption = null,
    float? Opacity = null, float? Scatter = null, float? Haze = null, float? Emission = null)
{
    internal byte Flags => Emission.HasValue ? VoxelFlags.Emissive :
        Sample.A < 255 ? VoxelFlags.Translucent : VoxelFlags.None;

    internal void Apply(MaterialAsset asset)
    {
        asset.Roughness = Roughness;
        asset.Metallic = Metallic;
        asset.Specular = Specular;
        asset.EmissiveScale = Emission;
        asset.Ior = Ior;
        asset.AbsorptionColor = Absorption;
        asset.AbsorptionStep = Ior.HasValue ? 1F : null;
        asset.Opacity = Opacity;
        asset.VolumeScattering = Scatter;
        asset.HazeDensity = Haze;
        asset.ScatteringColor = Scatter > 0 ? Rgba32.OpaqueWhite : null;
    }
}

internal static class MaterialPresetLibrary
{
    // 槽 1–4 为通用模板材质，5–9 保留给原有粗糙度阶梯。
    private const int FirstSlot = 10;
    // 实验室的两排固定台座只展示最初十种。新增预设不占用模板槽或覆盖前排样件。
    private const int LabSampleCount = 10;
    internal static readonly MaterialPreset[] Items =
    [
        new("sea-glass", "海蓝彩玻", new(102, 202, 226, 94), .035F, 0, 1, 1.51F, new(88, 200, 228), .28F, 0, 0),
        new("frosted-glass", "磨砂玻璃", new(221, 232, 238, 130), .43F, 0, 1, 1.5F, new(226, 236, 244), .32F, .23F, .12F),
        new("amber-glass", "蜜糖彩玻", new(255, 173, 72, 112), .07F, 0, 1, 1.52F, new(255, 165, 64), .35F, 0, 0),
        new("crystal", "无色水晶", new(245, 251, 255, 52), .015F, 0, 1, 1.64F, Rgba32.OpaqueWhite, .05F, 0, 0),
        new("neon", "霓虹灯管", new(255, 53, 109), .21F, 0, .72F, Emission: 1.6F),
        new("gold", "抛光黄金", new(246, 193, 83), .085F, 1, 1),
        new("steel", "缎面钢", new(169, 184, 199), .32F, 1, 1),
        new("ceramic", "釉面陶瓷", new(235, 229, 209), .17F, 0, .9F),
        new("plastic", "半光塑料", new(43, 129, 147), .37F, 0, .63F),
        new("rubber", "哑光橡胶", new(45, 49, 57), .87F, 0, .24F),
        new("patina", "氧化铜", new(68, 151, 136), .72F, .18F, .55F),
        new("jade", "青玉", new(133, 202, 164, 204), .24F, 0, .78F, 1.61F, new(128, 205, 158), .55F, .62F, .18F),
        new("beeswax", "蜂蜡", new(251, 196, 88, 219), .48F, 0, .45F, 1.44F, new(255, 186, 73), .62F, .83F, .25F),
        new("car-paint", "汽车漆", new(179, 22, 41), .13F, .32F, 1),
        new("water", "浅水", new(154, 217, 226, 51), .045F, 0, .95F, 1.33F, new(152, 224, 236), .08F, .02F, .01F),
        new("blue-ice", "蓝冰", new(191, 223, 249, 144), .19F, 0, .92F, 1.31F, new(167, 212, 255), .28F, .26F, .09F),
        new("snow", "新雪", new(238, 245, 254), .91F, 0, .38F),
        new("screen", "发光屏幕", new(130, 218, 255), .18F, 0, .64F, Emission: .85F),
    ];

    internal static IEnumerable<(int Slot, MaterialAsset Asset)> LabMaterials()
    {
        for (var i = 0; i < LabSampleCount; i++)
        {
            var preset = Items[i];
            var asset = MaterialAsset.CreateDefault(preset.Title);
            preset.Apply(asset);
            yield return (FirstSlot + i, asset);
        }
    }

    internal static void AddLabSamples(VoxelWorld world)
    {
        for (var i = 0; i < LabSampleCount; i++)
        {
            var preset = Items[i];
            var value = new VoxelValue(preset.Sample, (ushort)(FirstSlot + i), preset.Flags);
            var x = -16 + i % 5 * 8;
            if (i < 5)
            {
                // 后排架在原有阶梯上，玻璃厚度从一格到三格，便于比较消光。
                for (var j = 0; j < 3; j++)
                    TemplateKit.Box(world, x - 2 + j * 2, 6, -7, x - 2 + j * 2, 8 + j, -7 + j, value);
                TemplateKit.Box(world, x - 2, 6, -7, x + 2, 6, -7, value);
            }
            else
            {
                TemplateKit.Box(world, x - 2, 1, 9, x + 2, 2, 13, new VoxelValue(TemplateScenes.Slate));
                TemplateKit.Ellipsoid(world, x + .5, 5.5, 11.5, 2.4, 2.4, 2.4, value);
            }
        }
    }
}

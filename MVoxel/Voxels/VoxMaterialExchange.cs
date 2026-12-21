using MVoxel.Project;

namespace MVoxel.Voxels;

/// <summary>
/// 原生材质到VOX参数的独立有损适配，不改变项目材质或体素
/// </summary>
public static class VoxMaterialExchange
{
    public static VoxExportPlan PrepareExport(IReadOnlyList<VoxFormat.VoxScenePart> parts,
        IReadOnlyDictionary<ushort, MaterialAsset> materials)
    {
        var contextual = new Dictionary<(int Part, ushort Slot), MaterialAsset>();
        for (var index = 0; index < parts.Count; index++)
        foreach (var item in materials)
            contextual[(index, item.Key)] = item.Value;
        return PrepareExport(parts, contextual);
    }

    /// <summary>
    /// 按模型段和本地槽位建立VOX导出材质，避免不同组件的同号槽位合并
    /// </summary>
    public static VoxExportPlan PrepareExport(IReadOnlyList<VoxFormat.VoxScenePart> parts,
        IReadOnlyDictionary<(int Part, ushort Slot), MaterialAsset> materials)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(materials);
        var used = parts.SelectMany((part, index) => part.World.EnumerateOccupied()
            .Where(item => item.Value.MaterialSlot != 0)
            .Select(item => (Part: index, Slot: item.Value.MaterialSlot))).ToHashSet();
        var converted = new List<VoxMaterial>();
        var warnings = new List<string>();
        var remap = new Dictionary<(int Part, ushort Slot), ushort>();
        var shared = new Dictionary<MaterialAsset, ushort>();
        foreach (var key in used.OrderBy(item => item.Part).ThenBy(item => item.Slot))
        {
            if (!materials.TryGetValue(key, out var asset)) continue;
            if (shared.TryGetValue(asset, out var existing))
            {
                remap[key] = existing;
                continue;
            }
            if (converted.Count == ushort.MaxValue)
                throw new InvalidOperationException(UiText.Get("材质种类超过VOX的255项容量，需要进一步确认材质简化策略"));
            var slot = (ushort)(converted.Count + 1);
            shared[asset] = remap[key] = slot;
            converted.Add(ToVoxMaterial(slot, asset));
            if (asset.EmissiveScale.HasValue || asset.AbsorptionStep.HasValue || asset.Ior.HasValue ||
                asset.Metallic.HasValue || asset.Specular.HasValue || asset.Roughness.HasValue)
                warnings.Add(UiText.Format($"模型段{key.Part}槽{key.Slot}的表面参数映射到MATL，外观只能近似"));
            if (asset.AbsorptionColor.HasValue || asset.Opacity.HasValue || asset.VolumeScattering.HasValue ||
                asset.HazeDensity.HasValue || asset.ScatteringColor.HasValue)
                warnings.Add(UiText.Format($"模型段{key.Part}槽{key.Slot}的吸收色、不透明度或体积散射参数不能由当前VOX出口完整表示"));
        }

        return VoxFormat.PrepareSceneExport(parts, converted, remap, used.Count(key => !materials.ContainsKey(key)),
            Array.AsReadOnly(warnings.ToArray()));
    }

    /// <summary>
    /// 把项目材质元数据反向映射成 .vox 的 MATL 列表：导出时保留金属、玻璃与发光参数，
    /// 否则镜面材质在导出后会被 MagicaVoxel 当成普通漫反射
    /// </summary>
    /// <param name="metadata">体素资产内的材质元数据</param>
    /// <returns>按槽号排序的 MATL 列表；没有可用材质时为空</returns>
    public static IReadOnlyList<VoxMaterial> BuildExportMaterials(MaterialExchangeMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var result = new List<VoxMaterial>(metadata.Bindings.Count);
        foreach (var (slot, id) in metadata.Bindings.OrderBy(pair => pair.Key))
        {
            if (slot == 0 || !metadata.Definitions.TryGetValue(id, out var asset)) continue;
            result.Add(ToVoxMaterial(slot, asset));
        }

        return result;
    }

    private static VoxMaterial ToVoxMaterial(ushort slot, MaterialAsset asset)
    {
        var metallic = Math.Clamp(asset.Metallic ?? 0F, 0F, 1F);
        var emission = Math.Max(0F, asset.EmissiveScale ?? 0F);
        var glass = asset.Ior.HasValue || asset.Opacity is < 1F || asset.VolumeScattering is > 0F;
        var type = emission > 0 ? "_emit" : metallic > 0 ? "_metal" : glass ? "_glass" : "_diffuse";
        var transmission = type == "_glass" && asset.Opacity is { } opacity ? Math.Clamp(1F - opacity, 0F, 1F) : -1F;
        var ri = type == "_glass" ? asset.Ior ?? 1.5F : -1F;
        // 新版本同时写 _ri 和相对 1 的 _ior。发光拆为归一化强度和通量倍率。
        var flux = emission > 0 ? Math.Max(1F, MathF.Ceiling(emission)) : -1F;
        return new VoxMaterial(slot, type, type == "_metal" ? metallic : 1F,
            asset.Roughness ?? -1F, asset.Specular ?? -1F, ri >= 1 ? ri - 1F : -1F,
            asset.AbsorptionStep ?? -1F, flux,
            Metal: type == "_metal" ? metallic : -1F, Transmission: transmission,
            Emissive: emission > 0 ? emission / flux : -1F, RefractionIndex: ri,
            Density: type == "_glass" ? asset.HazeDensity ?? asset.AbsorptionStep ?? -1F : -1F,
            SpecularLevel: asset.Specular.HasValue ? asset.Specular.Value * 2F : -1F,
            MediaType: asset.VolumeScattering > 0F ? "_scatter" : null);
    }

    /// <summary>
    /// 把 .vox 的 MATL 材质转成项目材质元数据：材质按调色板索引绑定，
    /// 导入时随世界一起写入，渲染视图才能拿到金属度与粗糙度做镜面反射
    /// </summary>
    /// <param name="document">解析后的 .vox 文档</param>
    /// <param name="baseName">素材名，用于生成材质显示名</param>
    /// <param name="usedSlots">体素实际使用的材质槽；省略时保留全部模型（包括动画后续帧）使用的槽。</param>
    /// <returns>可直接写入世界文件的材质元数据</returns>
    public static MaterialExchangeMetadata BuildImportMetadata(VoxDocument document, string baseName,
        IReadOnlySet<ushort>? usedSlots = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var metadata = new MaterialExchangeMetadata();
        usedSlots ??= document.Models.SelectMany(model => model.Voxels).Select(voxel => (ushort)voxel.PaletteIndex).ToHashSet();
        var index = 0;
        foreach (var material in document.Materials)
        {
            if (material.Id <= 0 || material.Id >= MaterialAsset.TableSlots) continue;
            // MagicaVoxel 会给整张色板的每个槽都写 MATL，只有体素真正用到的槽才需要建材质，
            // 否则项目里会凭空多出两百多个没用的材质资产
            if (!usedSlots.Contains((ushort)material.Id)) continue;
            var id = $"vox-material-{material.Id}";
            // 显示名按导入顺序连续编号，避免直接暴露色板索引导致序号跳跃
            index++;
            metadata.Definitions[id] = ConvertToAsset(material, $"{baseName} 材质 {index:D3}");
            metadata.Bindings[(ushort)material.Id] = id;
        }

        return metadata;
    }

    /// <summary>
    /// 单个 MATL 材质到项目材质的映射：金属走金属度与粗糙度，玻璃走折射率与通透度，发光走自发光
    /// </summary>
    private static MaterialAsset ConvertToAsset(VoxMaterial material, string displayName)
    {
        var type = material.Type ?? string.Empty;
        var isMetal = type.Contains("metal", StringComparison.OrdinalIgnoreCase) || material.Metal > 0F;
        // 玻璃只认显式类型或真实透射：MagicaVoxel 会给所有材质写 _ri 和 _ior 默认值，
        // 按折射率判定会把整场景都当成玻璃，发光材质也会被跳过
        var isGlass = IsGlassMaterial(material);
        // 只有显式发光类型或 _emit 强度大于 0 才算自发光：
        // MagicaVoxel 会给所有材质写 _flux=1 的倍率，按 _flux 判断会让整个场景过曝
        var isEmissive = !isMetal && !isGlass && (type.Contains("emit", StringComparison.OrdinalIgnoreCase) ||
                                                  material.Emissive > 0F);
        // 普通材质必须显式把自发光关掉：材质表里未设置会按全局自发光 1.0 处理，
        // 不关的话整个场景每个表面都在发光，画面直接过曝
        var asset = new MaterialAsset { Name = displayName, EmissiveScale = 0F };
        if (material.Roughness >= 0F) asset.Roughness = material.Roughness;
        if (material.Specular >= 0F) asset.Specular = material.Specular;
        else if (material.SpecularLevel >= 0F) asset.Specular = Math.Clamp(material.SpecularLevel / 2, 0, 1);
        if (isMetal)
        {
            // MagicaVoxel 的金属材质用 _metal 做权重、_rough 做粗糙度；
            // 缺省 _metal 时按满金属处理，粗糙度缺省取 0 得到镜面反射
            var metallic = material.Metal >= 0F ? material.Metal : Math.Max(material.Weight, 0F);
            asset.Metallic = Math.Clamp(metallic <= 0F ? 1F : metallic, 0F, 1F);
            asset.Roughness = material.Roughness >= 0F ? material.Roughness : 0F;
            return asset;
        }

        if (isGlass)
        {
            asset.Ior = material.RefractionIndex > 0F
                ? material.RefractionIndex
                : material.Ior > 0F ? 1F + material.Ior : 1.5F;
            if (material.Transmission >= 0F) asset.Opacity = 1F - Math.Clamp(material.Transmission, 0F, 1F);
            if (material.Absorption >= 0F) asset.AbsorptionStep = material.Absorption;
            else if (material.Density >= 0F) asset.AbsorptionStep = material.Density;
            if (material.MediaType == "_scatter") asset.VolumeScattering = 1;
            return asset;
        }

        if (isEmissive)
        {
            // 同步项目导入的发光强度与通量换算。
            asset.EmissiveScale = Math.Clamp((material.Emissive >= 0F ? material.Emissive : 1F) *
                (material.Flux > 0F ? material.Flux : 1F), 0F, 32F);
            return asset;
        }

        return asset;
    }

    /// <summary>识别 VOX 玻璃槽；显式发光或金属类型不因附带的透射字段被误判。</summary>
    internal static bool IsGlassMaterial(VoxMaterial material)
    {
        var type = material.Type ?? string.Empty;
        if (type.Contains("metal", StringComparison.OrdinalIgnoreCase) || material.Metal > 0F ||
            type.Contains("emit", StringComparison.OrdinalIgnoreCase)) return false;
        return type.Contains("glass", StringComparison.OrdinalIgnoreCase) || material.Transmission > 0F;
    }
}

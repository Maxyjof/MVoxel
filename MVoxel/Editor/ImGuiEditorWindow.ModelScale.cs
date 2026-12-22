using System.Text.Json;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

/// <summary>
/// 体素模型对象的倍数缩放。缩放基准是“最近一次编辑后的模型”：
/// 只改倍数、不再雕刻时基准保持不变，所以在 1x / 2x / 0.5x 之间来回切换都不会累积精度损失；
/// 在非 1x 尺寸上继续雕刻时，当前形态会升级为新的基准，倍数回到 1x。
/// 放大只接受整数倍，缩小接受小数倍，结果按体素格对齐。
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    /// <summary>
    /// 缩放基准元数据：记录离散朝向与基准快照在世界里的摆放原点，
    /// 后者保证多次旋转后仍能回到同一份原始模型，不会被当前包围盒带着漂移
    /// </summary>
    private sealed record ScaleBaseMeta(int[]? Rotation = null, long? OriginX = null, long? OriginY = null,
        long? OriginZ = null);

    /// <summary>
    /// 读取缩放基准的结果：区分快照缺失、元数据损坏与正常可用
    /// </summary>
    private enum ScaleBaseReadResult
    {
        /// <summary>快照文件不存在，对象还没有建立过基准</summary>
        Missing,

        /// <summary>快照或元数据损坏，无法安全恢复局部坐标</summary>
        Corrupted,

        /// <summary>快照与元数据可正常使用</summary>
        Available,
    }

    private static readonly JsonSerializerOptions ScaleMetaJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    /// <summary>基准快照目录；沿用历史目录名，老项目里的快照继续可用</summary>
    private string ScaleBaseDirectory => Path.Combine(_project!.RootPath, "ProjectSettings", "ModelOriginals");

    // 烘焙后的缩放基准属于新的源几何。撤销恢复组件时也切回原来的磁盘基准。
    private const string ScaleGenerationKey = "scaleBaseGeneration";
    private static Guid ScaleGeneration(SceneObject obj)
    {
        var model = obj.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
        return model?.Data.ValueKind == JsonValueKind.Object &&
            model.Data.TryGetProperty(ScaleGenerationKey, out var value) &&
            value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : Guid.Empty;
    }

    private static string ScaleBaseStem(SceneObject obj)
    {
        var generation = ScaleGeneration(obj);
        return generation == Guid.Empty ? obj.Id.ToString() : $"{obj.Id}-{generation:N}";
    }

    private string ScaleBaseModelPath(SceneObject sceneObject) =>
        Path.Combine(ScaleBaseDirectory, ScaleBaseStem(sceneObject) + ".mvmodel");

    private string ScaleBaseMetaPath(SceneObject sceneObject) =>
        Path.Combine(ScaleBaseDirectory, ScaleBaseStem(sceneObject) + ".json");

    /// <summary>对象是否处在基准尺寸（三轴都是 1）</summary>
    /// <param name="sceneObject">目标对象</param>
    /// <returns>三轴都等于 1 时为 true</returns>
    private static bool IsAtBaseScale(SceneObject sceneObject)
    {
        var component = sceneObject.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
        if (component is null) return true;
        var data = SceneComponentTypes.ReadVoxelModel(component);
        return ModelScaleRule.IsIdentity(data.ScaleX) && ModelScaleRule.IsIdentity(data.ScaleY) &&
               ModelScaleRule.IsIdentity(data.ScaleZ);
    }

    /// <summary>
    /// 读取基准快照：内容按包围盒最小角为零保存，另存缩放时的对象朝向与基准摆放原点
    /// 元数据损坏时保留原文件并记录对象、原因与路径，不会用单位矩阵顶替
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="local">局部坐标基准</param>
    /// <param name="rotation">记录时的朝向</param>
    /// <param name="origin">记录时的基准摆放原点；旧版快照没有该字段时为空</param>
    /// <returns>区分缺失、损坏与可用</returns>
    private ScaleBaseReadResult ReadScaleBaseLocal(SceneObject sceneObject, out VoxelWorld local,
        out OrthogonalRotation rotation, out VoxelCoord64? origin)
    {
        local = new VoxelWorld();
        rotation = OrthogonalRotation.Identity;
        origin = null;
        var modelPath = ScaleBaseModelPath(sceneObject);
        if (!File.Exists(modelPath)) return ScaleBaseReadResult.Missing;
        var metaPath = ScaleBaseMetaPath(sceneObject);
        try
        {
            local = LargeWorldFormat.Read(modelPath, VoxelCoord64.Zero);
            if (!File.Exists(metaPath)) return ScaleBaseReadResult.Available;
            var meta = JsonSerializer.Deserialize<ScaleBaseMeta>(File.ReadAllText(metaPath), ScaleMetaJson);
            if (meta is null)
            {
                ReportScaleBaseCorruption(sceneObject, UiText.Get("元数据内容为空"), metaPath);
                return ScaleBaseReadResult.Corrupted;
            }

            var status = OrthogonalRotation.TryParse(meta.Rotation, out rotation);
            if (status is not (RotationParseStatus.Valid or RotationParseStatus.Missing))
            {
                ReportScaleBaseCorruption(sceneObject, DescribeRotationParseStatus(status), metaPath);
                return ScaleBaseReadResult.Corrupted;
            }

            if (meta is { OriginX: { } x, OriginY: { } y, OriginZ: { } z })
                origin = new VoxelCoord64(x, y, z);
            return ScaleBaseReadResult.Available;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or
            InvalidOperationException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            MVoxelLog.Error($"读取缩放基准失败：对象 {sceneObject.Name}（{sceneObject.Id}），路径 {metaPath}", exception);
            SetStatus(UiText.Format($"读取缩放基准失败：{exception.Message}"));
            return ScaleBaseReadResult.Corrupted;
        }
    }

    /// <summary>
    /// 记录基准元数据损坏的对象、原因与路径，原文件保持不动
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="reason">损坏原因</param>
    /// <param name="metaPath">元数据文件路径</param>
    private void ReportScaleBaseCorruption(SceneObject sceneObject, string reason, string metaPath)
    {
        MVoxelLog.Warn($"缩放基准元数据损坏：对象 {sceneObject.Name}（{sceneObject.Id}），原因：{reason}，路径 {metaPath}");
        SetStatus(UiText.Format($"缩放基准元数据损坏（{reason}），已保留原文件：{metaPath}"));
    }

    /// <summary>
    /// 把旋转解析分类转成可读的损坏原因
    /// </summary>
    /// <param name="status">解析分类</param>
    /// <returns>原因文本</returns>
    private static string DescribeRotationParseStatus(RotationParseStatus status) => status switch
    {
        RotationParseStatus.InvalidLength => UiText.Get("旋转元素数量不是 9"),
        RotationParseStatus.InvalidElement => UiText.Get("旋转元素超出 -1 到 1 的范围"),
        RotationParseStatus.InvalidLayout => UiText.Get("旋转矩阵不是每行每列恰有一个非零元素"),
        RotationParseStatus.Mirrored => UiText.Get("旋转矩阵是镜像矩阵，行列式为 -1"),
        _ => UiText.Get("旋转矩阵无效"),
    };

    /// <summary>
    /// 把模型保存为缩放基准。基准只记录编辑结果，不参与渲染，也不改动资产文件
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="snapshot">当前模型</param>
    /// <returns>写入成功时为 true</returns>
    private bool TryWriteScaleBase(SceneObject sceneObject, VoxelWorld snapshot)
    {
        try
        {
            // 已有元数据损坏时保留原文件，不能借建立新基准把它静默覆盖
            var metaPath = ScaleBaseMetaPath(sceneObject);
            if (File.Exists(metaPath) && !CanRewriteScaleBaseMeta(sceneObject, metaPath)) return false;
            if (!snapshot.TryGetBounds(out var minimum, out _))
            {
                SetStatus(UiText.Get("模型为空，无法建立缩放基准"));
                return false;
            }

            Directory.CreateDirectory(ScaleBaseDirectory);
            LargeWorldFormat.Write(ScaleBaseModelPath(sceneObject), ModelScaleRule.ToLocal(snapshot));
            var meta = new ScaleBaseMeta(RotationValues(sceneObject.Transform.Grid.Rotation),
                minimum.X, minimum.Y, minimum.Z);
            AtomicFile.WriteText(metaPath, JsonSerializer.Serialize(meta, ScaleMetaJson));
            _scaleBaseOrigin = minimum;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or OverflowException)
        {
            MVoxelLog.Error($"写入缩放基准失败：{sceneObject.Name}", exception);
            SetStatus(UiText.Format($"写入缩放基准失败：{exception.Message}"));
            return false;
        }
    }

    /// <summary>
    /// 给旧版基准快照补记摆放原点：老元数据只存了朝向，没有原点会让旋转以当前包围盒为基准而漂移
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="rotation">快照记录时的朝向</param>
    /// <param name="origin">推断出的摆放原点</param>
    private void TryUpdateScaleBaseOrigin(SceneObject sceneObject, OrthogonalRotation rotation, VoxelCoord64 origin)
    {
        try
        {
            if (!Directory.Exists(ScaleBaseDirectory)) return;
            if (!rotation.IsValid)
            {
                MVoxelLog.Warn($"跳过补记缩放基准原点：对象 {sceneObject.Name} 的朝向无效");
                return;
            }

            var metaPath = ScaleBaseMetaPath(sceneObject);
            if (File.Exists(metaPath) && !CanRewriteScaleBaseMeta(sceneObject, metaPath)) return;
            var meta = new ScaleBaseMeta(RotationValues(rotation), origin.X, origin.Y, origin.Z);
            AtomicFile.WriteText(metaPath, JsonSerializer.Serialize(meta, ScaleMetaJson));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            MVoxelLog.Warn($"补记缩放基准原点失败：{sceneObject.Name}，{exception.Message}");
        }
    }

    /// <summary>
    /// 补记原点前确认现有元数据没有损坏，避免把损坏的旋转悄悄覆盖掉
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="metaPath">元数据文件路径</param>
    /// <returns>现有元数据缺失或旋转合法时为 true</returns>
    private bool CanRewriteScaleBaseMeta(SceneObject sceneObject, string metaPath)
    {
        try
        {
            var meta = JsonSerializer.Deserialize<ScaleBaseMeta>(File.ReadAllText(metaPath), ScaleMetaJson);
            if (meta is null)
            {
                ReportScaleBaseCorruption(sceneObject, UiText.Get("元数据内容为空"), metaPath);
                return false;
            }

            var status = OrthogonalRotation.TryParse(meta.Rotation, out _);
            if (status is RotationParseStatus.Valid or RotationParseStatus.Missing) return true;
            ReportScaleBaseCorruption(sceneObject, DescribeRotationParseStatus(status), metaPath);
            return false;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            MVoxelLog.Warn($"读取缩放基准元数据失败：对象 {sceneObject.Name}，路径 {metaPath}，{exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// 收集对象当前在世界中的体素；主模型对象取不属于任何分层对象的体素
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <returns>当前模型的副本</returns>
    private VoxelWorld CaptureObjectVoxels(SceneObject sceneObject) =>
        _objectVoxels.GetOrCreate(sceneObject.Id).Clone();

    /// <summary>
    /// 应用模型缩放。基准永远是最近一次编辑后的模型，只改倍数不会掉精度；
    /// 每个轴放大只接受整数倍，缩小接受小数倍，结果对齐回对象原来的最小角。
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="scaleX">X 轴目标倍数</param>
    /// <param name="scaleY">Y 轴目标倍数</param>
    /// <param name="scaleZ">Z 轴目标倍数</param>
    private void ApplyModelScale(SceneObject sceneObject, float scaleX, float scaleY, float scaleZ)
    {
        if (_project is null || _sceneDocument is null) return;
        if (sceneObject.Transform.Mode != TransformMode.Grid)
        {
            SetStatus(UiText.Get("只有体素模型对象支持倍数缩放"));
            return;
        }

        var component = sceneObject.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
        if (component is null)
        {
            SetStatus(UiText.Get("对象没有体素模型组件"));
            return;
        }

        var notes = new List<string>();
        if (!TryNormalizeAxis(scaleX, out var factorX, notes, "X") ||
            !TryNormalizeAxis(scaleY, out var factorY, notes, "Y") ||
            !TryNormalizeAxis(scaleZ, out var factorZ, notes, "Z"))
        {
            SetStatus(notes.Count > 0 ? notes[0] : UiText.Get("缩放倍数无效"));
            return;
        }

        var world = _objectVoxels.GetOrCreate(sceneObject.Id);
        if (!world.TryGetBounds(out var origin, out _))
        {
            SetStatus(UiText.Get("模型为空，无法缩放"));
            return;
        }

        if (ModelScaleRule.IsIdentity(factorX) && ModelScaleRule.IsIdentity(factorY) && ModelScaleRule.IsIdentity(factorZ))
        {
            RestoreModelScale(sceneObject, component);
            return;
        }

        var source = ResolveScaleBase(sceneObject, world, origin);
        if (source is null) return;

        if (!ModelScaleRule.TryResample(source, factorX, factorY, factorZ, origin, out var scaled, out var error,
                _scaleCancellation.Token))
        {
            SetStatus(UiText.Format($"缩放失败：{error}"));
            return;
        }

        // 已有浮点旋转时先缩放再按同一角度旋转，保证先转后缩与先缩后转得到同一形态
        var modelRotation = ReadModelRotation(sceneObject);
        if (MathF.Abs(modelRotation.X) > .001F || MathF.Abs(modelRotation.Y) > .001F ||
            MathF.Abs(modelRotation.Z) > .001F)
        {
            if (!ModelRotationRule.TryResample(scaled, RotationFromDegrees(modelRotation), origin, out var oriented,
                    out var rotateError))
            {
                SetStatus(UiText.Format($"缩放失败：{rotateError}"));
                return;
            }

            scaled = oriented;
        }

        if (!ReplaceObjectVoxels(sceneObject, scaled, origin,
                scale: (factorX, factorY, factorZ)))
        {
            SetStatus(UiText.Get("缩放结果无法应用到对象"));
            return;
        }

        MarkSceneDocumentDirty();
        ResetAfterVoxelTransform();
        var factorText = ModelScaleRule.IsUniform(factorX, factorY, factorZ)
            ? $"{factorX:0.###}x"
            : $"{factorX:0.###}×{factorY:0.###}×{factorZ:0.###}";
        var note = notes.Count > 0 ? string.Join("；", notes) + "，" : string.Empty;
        SetStatus(UiText.Format($"{note}已缩放为 {factorText}：{scaled.OccupiedVoxelCount:N0} 体素"));
    }

    /// <summary>
    /// 没有体素模型组件时的整数缩放：0 允许（隐藏对象），每次都以重新生成的基准缩放，反复调整不累积失真
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="x">X 倍率</param>
    /// <param name="y">Y 倍率</param>
    /// <param name="z">Z 倍率</param>
    private void ApplyObjectScale(SceneObject sceneObject, float x, float y, float z)
    {
        var transform = sceneObject.Transform;
        // 缩放不能为负，无上限；0 表示隐藏
        x = MathF.Max(0F, x);
        y = MathF.Max(0F, y);
        z = MathF.Max(0F, z);
        if (transform.ScaleX == x && transform.ScaleY == y && transform.ScaleZ == z) return;
        transform.ScaleX = x;
        transform.ScaleY = y;
        transform.ScaleZ = z;
        // 先清掉当前世界并按参数重生成一份基准，再按绝对倍率缩放，避免反复缩放累积误差
        _objectVoxels.Remove(sceneObject.Id);
        EnsureGeneratedVoxelWorlds();
        if (x > 0F && y > 0F && z > 0F && _objectVoxels.TryGetWorld(sceneObject.Id, out var world))
        {
            var anchor = world.TryGetBounds(out var minimum, out _) ? minimum : VoxelCoord64.Zero;
            if (ModelScaleRule.TryResample(world, x, y, z, anchor, out var scaled, out var error,
                    _scaleCancellation.Token))
                _objectVoxels.SetWorld(sceneObject.Id, scaled);
            else SetStatus(UiText.Format($"对象缩放失败：{error}"));
        }

        MarkSceneDocumentDirty();
        UpdateTransformMarker(sceneObject);
        RebuildObjectVoxelWorld();
        _pipeline?.ResetAccumulation();
    }

    /// <summary>
    /// 规范化单轴倍数：放大取整数倍，缩小保留小数；失败时把原因写进说明列表
    /// </summary>
    /// <param name="requested">用户填写的倍数</param>
    /// <param name="factor">实际使用的倍数</param>
    /// <param name="notes">倍数被调整或不可用的说明</param>
    /// <param name="axis">轴名，用于说明文案</param>
    /// <returns>该轴倍数可用时为 true</returns>
    private static bool TryNormalizeAxis(float requested, out float factor, List<string> notes, string axis)
    {
        if (ModelScaleRule.TryNormalize(requested, out factor, out var note))
        {
            if (note.Length > 0) notes.Add(UiText.Format($"{axis} 轴{note}"));
            return true;
        }

        notes.Add(UiText.Format($"{axis} 轴：{note}"));
        factor = 1F;
        return false;
    }

    /// <summary>
    /// 恢复基准尺寸：把最近一次编辑后的模型原样放回对象当前位置，不做任何重采样
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="component">模型组件</param>
    /// <param name="note">附带说明，可为空</param>
    private void RestoreModelScale(SceneObject sceneObject, ComponentRecord component)
    {
        var readResult = ReadScaleBaseLocal(sceneObject, out var local, out var recordedRotation, out _);
        if (readResult != ScaleBaseReadResult.Available)
        {
            // 元数据损坏时已经记录原因并保留原文件，取消这次恢复，避免用单位矩阵顶替
            if (readResult == ScaleBaseReadResult.Corrupted) return;
            // 还没缩放过的模型本来就在基准尺寸，不需要提示
            if (IsAtBaseScale(sceneObject)) return;
            SetStatus(UiText.Get("找不到缩放基准，无法恢复到 1x"));
            return;
        }

        var world = _objectVoxels.GetOrCreate(sceneObject.Id);
        var origin = world.TryGetBounds(out var minimum, out _) ? minimum : VoxelCoord64.Zero;
        var restored = ModelScaleRule.Align(
            OrientScaleBase(local, recordedRotation, sceneObject.Transform.Grid.Rotation), origin);
        if (!ReplaceObjectVoxels(sceneObject, restored, origin, scale: (1F, 1F, 1F)))
        {
            SetStatus(UiText.Get("恢复结果无法应用到对象"));
            return;
        }

        MarkSceneDocumentDirty();
        ResetAfterVoxelTransform();
        SetStatus(UiText.Format($"已恢复基准尺寸：{restored.OccupiedVoxelCount:N0} 体素"));
    }

    /// <summary>
    /// 在非基准尺寸上继续编辑前，把当前形态写成新的基准并把倍数归 1，
    /// 这样新画的方块会成为后续缩放的参考，不会被旧基准覆盖掉
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    private void BakeScaleForEditing(SceneObject sceneObject)
    {
        if (_project is null) return;
        var component = sceneObject.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
        if (component is null) return;
        var data = SceneComponentTypes.ReadVoxelModel(component);
        if (IsAtBaseScale(sceneObject)) return;
        var current = CaptureObjectVoxels(sceneObject);
        if (current.OccupiedVoxelCount == 0) return;
        if (!TryWriteScaleBase(sceneObject, current)) return;
        SceneComponentTypes.WriteVoxelModel(component, data with
        {
            ScaleX = 1F, ScaleY = 1F, ScaleZ = 1F,
            RotationX = 0F, RotationY = 0F, RotationZ = 0F,
        });
        RememberScaleBase(sceneObject);
        var baseRotation = sceneObject.Transform.Grid.Rotation;
        _scaleBaseRotation = baseRotation.IsValid ? baseRotation : OrthogonalRotation.Identity;
        _scaleBaseWorld = ModelScaleRule.ToLocal(current);
        var size = ModelScaleRule.IsUniform(data.ScaleX, data.ScaleY, data.ScaleZ)
            ? $"{data.ScaleX:0.###}x"
            : $"{data.ScaleX:0.###}×{data.ScaleY:0.###}×{data.ScaleZ:0.###}";
        SetStatus(UiText.Format($"已在 {size} 尺寸上继续编辑，当前形态成为新的基准"));
    }

    /// <summary>
    /// 取得缩放基准：对象在基准尺寸时基准就是它自己（最近一次编辑的结果），
    /// 非基准尺寸时用缓存或磁盘快照；都没有时把当前尺寸反算回 1x 补一份。
    /// 基准按它自己的摆放原点复位，而不是当前包围盒最小角，
    /// 否则对象旋转后包围盒会移动，下一次旋转就会以移动过的基准重新采样而漂移
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="current">对象当前体素</param>
    /// <param name="origin">对象当前包围盒最小角</param>
    /// <returns>摆在原始位置、可直接重采样的基准；无法建立时为空</returns>
    private VoxelWorld? ResolveScaleBase(SceneObject sceneObject, VoxelWorld current, VoxelCoord64 origin)
    {
        if (_scaleBaseObjectId == sceneObject.Id && _scaleBaseGeneration != ScaleGeneration(sceneObject))
            InvalidateScaleBase(sceneObject.Id);
        // 旧场景可能留下全零的离散旋转，按单位旋转参与运算，避免把整份基准乘成零
        var rotation = sceneObject.Transform.Grid.Rotation;
        if (!rotation.IsValid) rotation = OrthogonalRotation.Identity;
        var modelRotation = ReadModelRotation(sceneObject);
        var hasModelRotation = MathF.Abs(modelRotation.X) > .001F || MathF.Abs(modelRotation.Y) > .001F ||
                               MathF.Abs(modelRotation.Z) > .001F;
        if (IsAtBaseScale(sceneObject) && !hasModelRotation)
        {
            // 基准尺寸且没有浮点旋转时，模型数据就是基准；已有旋转或缓存时不能覆盖，
            // 否则当前这份“已经旋转过的体素”会被当成基准，导致反复旋转层层糊掉
            if (_scaleBaseObjectId == sceneObject.Id && _scaleBaseWorld is { } cachedBase)
                return ModelScaleRule.Align(OrientScaleBase(cachedBase, _scaleBaseRotation, rotation),
                    ResolveBasePlacement(sceneObject));
            var readResult = ReadScaleBaseLocal(sceneObject, out var storedBase, out var storedBaseRotation,
                out var storedOrigin);
            // 元数据损坏时保留原文件并取消这次变换，不能落到下面的补写路径把损坏静默覆盖
            if (readResult == ScaleBaseReadResult.Corrupted) return null;
            if (readResult == ScaleBaseReadResult.Missing || storedBase.OccupiedVoxelCount == 0)
            {
                if (!TryWriteScaleBase(sceneObject, current)) return null;
                storedBase = current;
                storedBaseRotation = rotation;
                storedOrigin = _scaleBaseOrigin;
            }

            RememberScaleBase(sceneObject);
            _scaleBaseRotation = storedBaseRotation;
            _scaleBaseWorld = ModelScaleRule.ToLocal(storedBase);
            AdoptBaseOrigin(sceneObject, storedBaseRotation, storedOrigin);
            return ModelScaleRule.Align(OrientScaleBase(storedBase, storedBaseRotation, rotation),
                ResolveBasePlacement(sceneObject));
        }

        if (_scaleBaseObjectId == sceneObject.Id && _scaleBaseWorld is { } cached)
            return ModelScaleRule.Align(OrientScaleBase(cached, _scaleBaseRotation, rotation),
                ResolveBasePlacement(sceneObject));

        var storedResult = ReadScaleBaseLocal(sceneObject, out var stored, out var storedRotation,
            out var storedOrigin2);
        // 损坏的基准不能进入下面的反算补写路径，否则会把损坏元数据覆盖成看似正常的单位旋转
        if (storedResult == ScaleBaseReadResult.Corrupted) return null;
        if (storedResult == ScaleBaseReadResult.Available && stored.OccupiedVoxelCount > 0)
        {
            RememberScaleBase(sceneObject);
            _scaleBaseRotation = storedRotation;
            _scaleBaseWorld = stored;
            AdoptBaseOrigin(sceneObject, storedRotation, storedOrigin2);
            return ModelScaleRule.Align(OrientScaleBase(stored, storedRotation, rotation),
                ResolveBasePlacement(sceneObject));
        }

        // 老项目没有基准快照：把当前尺寸反算回 1x 作为基准，之后的缩放都基于它
        var currentScale = SceneComponentTypes.ReadVoxelModel(
            sceneObject.Components.First(SceneComponentTypes.IsVoxelModel));
        var approximate = VoxelRescaler.Scale(current,
            1F / MathF.Max(ModelScaleRule.Minimum, currentScale.ScaleX),
            1F / MathF.Max(ModelScaleRule.Minimum, currentScale.ScaleY),
            1F / MathF.Max(ModelScaleRule.Minimum, currentScale.ScaleZ),
            origin, out _, _scaleCancellation.Token);
        if (approximate.OccupiedVoxelCount == 0)
        {
            SetStatus(UiText.Get("无法还原缩放基准，缩放已取消"));
            return null;
        }

        if (!TryWriteScaleBase(sceneObject, approximate)) return null;
        RememberScaleBase(sceneObject);
        _scaleBaseRotation = rotation;
        _scaleBaseWorld = ModelScaleRule.ToLocal(approximate);
        return approximate;
    }

    /// <summary>
    /// 基准摆放位置：优先用快照记录的原点；旧快照缺失时先按对象当前位置补记一次
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <returns>基准摆放原点</returns>
    private VoxelCoord64 ResolveBasePlacement(SceneObject sceneObject) =>
        _scaleBaseOrigin ?? sceneObject.Transform.Grid.Position;

    /// <summary>
    /// 采纳快照的摆放原点并缓存；旧版快照没有原点时按对象当前位置补记，
    /// 保证之后的旋转都从同一份原始模型重新采样
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="rotation">快照记录时的朝向</param>
    /// <param name="origin">快照记录的原点，旧版为空</param>
    private void AdoptBaseOrigin(SceneObject sceneObject, OrthogonalRotation rotation, VoxelCoord64? origin)
    {
        _scaleBaseOrigin = origin ?? sceneObject.Transform.Grid.Position;
        if (origin is null) TryUpdateScaleBaseOrigin(sceneObject, rotation, _scaleBaseOrigin.Value);
    }

    /// <summary>
    /// 把基准从记录时的朝向转到对象当前朝向，保证先旋转再缩放的结果和当前模型一致
    /// </summary>
    /// <param name="local">局部坐标基准</param>
    /// <param name="captured">记录时的朝向</param>
    /// <param name="current">对象当前朝向</param>
    /// <returns>当前朝向的局部坐标基准</returns>
    private static VoxelWorld OrientScaleBase(VoxelWorld local, OrthogonalRotation captured, OrthogonalRotation current)
    {
        if (captured.Equals(current)) return local;
        var delta = current.Compose(captured.Inverse());
        var rotated = new VoxelWorld();
        foreach (var cell in local.EnumerateOccupied()) rotated.Set(delta.Apply(cell.Coordinate), cell.Value);
        return ModelScaleRule.ToLocal(rotated);
    }

    /// <summary>
    /// 用缩放或旋转结果替换对象当前体素；主模型对象保留无归属体素语义，分层对象更新所有权集合
    /// </summary>
    /// <param name="sceneObject">目标对象</param>
    /// <param name="replacement">替换后的体素世界</param>
    /// <param name="origin">替换后对象格变换的位置</param>
    /// <param name="newRotation">新的离散朝向，为空时保持原值</param>
    /// <param name="scale">新的倍数，为空时保持原值</param>
    /// <param name="modelAfter">操作完成后的模型组件数据；为空时沿用命令创建时的数据</param>
    private bool ReplaceObjectVoxels(SceneObject sceneObject, VoxelWorld replacement, VoxelCoord64 origin,
        OrthogonalRotation? newRotation = null, (float X, float Y, float Z)? scale = null,
        VoxelModelComponentData? modelAfter = null)
    {
        if (_sceneDocument is null) return false;
        var world = _objectVoxels.GetOrCreate(sceneObject.Id);
        var before = sceneObject.Transform.Grid;
        var after = new GridTransform(origin, newRotation ?? before.Rotation);
        var component = sceneObject.Components.First(SceneComponentTypes.IsVoxelModel);
        var previousScale = SceneComponentTypes.ReadVoxelModel(component);
        var changes = world.EnumerateOccupied().ToDictionary(cell => cell.Coordinate, _ => default(VoxelValue));
        foreach (var cell in replacement.EnumerateOccupied()) changes[cell.Coordinate] = cell.Value;
        _voxelHistory.Execute(new VoxelStrokeCommand(modelAfter is not null || scale is null ? UiText.Get("旋转模型") : UiText.Get("缩放模型"), world,
            changes.Select(cell => (cell.Key, cell.Value)), ObjectEditCallback(sceneObject.Id, forward =>
            {
                sceneObject.Transform.SetGrid(forward ? after : before);
                UpdateTransformMarker(sceneObject);
                if (modelAfter is { } target && forward)
                    SceneComponentTypes.WriteVoxelModel(component, target);
                if (scale is { } factor)
                    SceneComponentTypes.WriteVoxelModel(component, SceneComponentTypes.ReadVoxelModel(component) with
                    {
                        ScaleX = forward ? factor.X : previousScale.ScaleX,
                        ScaleY = forward ? factor.Y : previousScale.ScaleY,
                        ScaleZ = forward ? factor.Z : previousScale.ScaleZ,
                    });
            })));
        return true;
    }

    private void ResetAfterVoxelTransform()
    {
        _selectedVoxel = null;
        InvalidateComposedWorldCache();
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
        _renderViewNeedsInitialRender = true;
        _pickVersion++;
    }

    /// <summary>本次缩放复用的基准模型所属对象，避免反复读快照文件</summary>
    private StableId? _scaleBaseObjectId;
    private Guid _scaleBaseGeneration;

    private void RememberScaleBase(SceneObject obj)
    {
        _scaleBaseObjectId = obj.Id;
        _scaleBaseGeneration = ScaleGeneration(obj);
    }
    /// <summary>本次缩放复用的基准模型，坐标已归一到原点</summary>
    private VoxelWorld? _scaleBaseWorld;
    /// <summary>基准模型记录时对象的朝向，重采样前先转到当前朝向</summary>
    private OrthogonalRotation _scaleBaseRotation = OrthogonalRotation.Identity;
    /// <summary>基准模型在世界里的摆放原点，旋转重采样始终以它为准，避免跟着包围盒漂移</summary>
    private VoxelCoord64? _scaleBaseOrigin;

    /// <summary>
    /// 把旋转写成九个整数，供基准元数据持久化；非法旋转按单位旋转保存
    /// </summary>
    /// <param name="rotation">离散旋转</param>
    /// <returns>行优先的九个元素</returns>
    private static int[] RotationValues(OrthogonalRotation rotation)
    {
        var valid = rotation.IsValid ? rotation : OrthogonalRotation.Identity;
        return
        [
            valid.M00, valid.M01, valid.M02, valid.M10, valid.M11, valid.M12, valid.M20, valid.M21, valid.M22,
        ];
    }

    /// <summary>
    /// 丢弃缓存的基准，模型数据被整体替换后调用
    /// </summary>
    /// <param name="sceneObjectId">目标对象</param>
    private void InvalidateScaleBase(StableId sceneObjectId)
    {
        if (_scaleBaseObjectId != sceneObjectId) return;
        _scaleBaseObjectId = null;
        _scaleBaseWorld = null;
        _scaleBaseRotation = OrthogonalRotation.Identity;
        _scaleBaseOrigin = null;
    }

    private readonly CancellationTokenSource _scaleCancellation = new();
}

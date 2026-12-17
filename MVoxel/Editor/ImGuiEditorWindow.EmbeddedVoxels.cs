using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private void AddVoxelAssetReferenceToScene(string relativePath)
    {
        if (_project is null || _sceneDocument is null) return;
        if (IsAssetStage) { SetStatus(UiText.Get("请先返回场景，再添加体素资产引用")); return; }
        if (_worldLoadFailed) { SetStatus(UiText.Get("当前场景数据尚无法安全添加模型引用")); return; }
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_project.AssetsPath)) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                !(path.EndsWith(".mvmodel", StringComparison.OrdinalIgnoreCase) ||
                  path.EndsWith(".mvworld", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(UiText.Get("体素数据路径无效"));
            if (LargeWorldFormat.IsObjectDocument(path))
            {
                var document = LargeWorldFormat.ReadObjects(path);
                if (document.Objects.Select(segment => segment.ObjectId).Distinct(StringComparer.Ordinal).Count() != document.Objects.Count)
                    throw new InvalidDataException(UiText.Get("体素资产包含重复的对象标识"));
                foreach (var segment in document.Objects)
                {
                    var part = CreateHierarchyObject(string.IsNullOrWhiteSpace(segment.Name) ? UiText.Get("体素对象") : segment.Name, null, true);
                    part.Transform = TransformComponent.FromGrid(new GridTransform(segment.Origin, OrthogonalRotation.Identity));
                    var partComponent = part.Components.First(SceneComponentTypes.IsVoxelModel);
                    var partData = SceneComponentTypes.ReadVoxelModel(partComponent);
                    SceneComponentTypes.WriteVoxelModel(partComponent, partData with
                    {
                        Model = "Assets/" + relativePath.Replace('\\', '/'), SourceSegment = segment.ObjectId, SourceOrigin = segment.Origin,
                        VoxelCount = segment.World.OccupiedVoxelCount,
                    });
                    _objectVoxels.SetWorld(part.Id, segment.World);
                }
                RebuildObjectVoxelWorld();
                SetStatus(UiText.Format($"已添加 {document.Objects.Count} 个体素资产对象引用"));
                return;
            }
            // 在修改场景前完成读取，损坏或缺失的资产不会留下空对象。
            var world = LargeWorldFormat.Read(path);
            var item = CreateHierarchyObject(Path.GetFileNameWithoutExtension(path), null, true);
            var component = item.Components.First(SceneComponentTypes.IsVoxelModel);
            var data = SceneComponentTypes.ReadVoxelModel(component);
            SceneComponentTypes.WriteVoxelModel(component, data with
            { Model = "Assets/" + relativePath.Replace('\\', '/'), VoxelCount = world.OccupiedVoxelCount });
            _objectVoxels.SetWorld(item.Id, world);
            RebuildObjectVoxelWorld();
            SetStatus(UiText.Format($"已添加体素资产引用：{item.Name}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or OverflowException)
        { SetStatus(UiText.Format($"添加体素资产引用失败：{exception.Message}")); }
    }

    private void ApplyVoxelModelReference(SceneObject sceneObject, ComponentRecord component, string reference)
    {
        if (_project is null || _sceneDocument is null) return;
        var current = SceneComponentTypes.ReadVoxelModel(component);
        if (string.Equals(current.Model, reference, StringComparison.OrdinalIgnoreCase)) return;
        if (_worldLoadFailed)
        {
            SetStatus(UiText.Get("当前场景数据尚无法安全切换模型引用"));
            return;
        }
        try
        {
            var loaded = new VoxelWorld();
            if (!string.IsNullOrWhiteSpace(reference))
            {
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_project.AssetsPath));
                var path = Path.GetFullPath(Path.Combine(_project.RootPath,
                    reference.Replace('/', Path.DirectorySeparatorChar)));
                if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    !(path.EndsWith(".mvmodel", StringComparison.OrdinalIgnoreCase) ||
                      path.EndsWith(".mvworld", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException(UiText.Get("体素数据路径无效"));
                loaded = LargeWorldFormat.Read(path, GetSceneModelOrigin(sceneObject));
            }
            var world = _objectVoxels.GetOrCreate(sceneObject.Id);
            var before = component.Data.Clone();
            var beforeScale = (sceneObject.Transform.ScaleX, sceneObject.Transform.ScaleY, sceneObject.Transform.ScaleZ);
            var changes = world.EnumerateOccupied().ToDictionary(cell => cell.Coordinate, _ => default(VoxelValue));
            foreach (var cell in loaded.EnumerateOccupied()) changes[cell.Coordinate] = cell.Value;
            _voxelHistory.Execute(new VoxelStrokeCommand(UiText.Get("更换体素数据"), world,
                changes.Select(cell => (cell.Key, cell.Value)), forward =>
                {
                    var active = sceneObject.Components.First(SceneComponentTypes.IsVoxelModel);
                    active.Data = before.Clone();
                    if (forward)
                    {
                        SceneComponentTypes.WriteVoxelModel(active, current with
                        { Model = reference, SourceSegment = string.Empty, SourceOrigin = null, VoxelCount = loaded.OccupiedVoxelCount, MirrorX = false, MirrorY = false, MirrorZ = false });
                        EmbeddedVoxelData.Remove(active);
                    }
                    //新模型按 1x 载入，重置缩放标记并丢弃旧基准，避免下次缩放拿旧基准替换掉刚载入的模型
                    var target = sceneObject.Transform;
                    target.ScaleX = forward ? 1 : beforeScale.ScaleX;
                    target.ScaleY = forward ? 1 : beforeScale.ScaleY;
                    target.ScaleZ = forward ? 1 : beforeScale.ScaleZ;
                    InvalidateScaleBase(sceneObject.Id);
                    RebuildObjectVoxelWorld();
                }));
            ResetAfterVoxelTransform();
            MarkSceneDocumentDirty();
            SetStatus(UiText.Get("已更新模型的体素数据引用"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or OverflowException)
        {
            SetStatus(UiText.Format($"加载体素数据失败：{exception.Message}"));
        }
    }

    private void StripEmbeddedVoxelData(SceneObject sceneObject, ComponentRecord component)
    {
        if (_project is null || _sceneDocument is null) return;
        if (_worldLoadFailed)
        {
            SetStatus(UiText.Get("当前场景数据尚无法安全剥离"));
            return;
        }
        var objectWorld = CaptureObjectVoxels(sceneObject);
        if (objectWorld.OccupiedVoxelCount == 0)
        {
            SetStatus(UiText.Get("没有可剥离的体素"));
            return;
        }
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(sceneObject.Name.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
        var path = NativeDialogs.SaveFile(UiText.Get("剥离为独立资产"), UiText.Get("MVoxel模型\0*.mvmodel\0"), "mvmodel",
            string.IsNullOrWhiteSpace(name) ? "体素模型.mvmodel" : name + ".mvmodel");
        if (path is null) return;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_project.AssetsPath));
            var requested = Path.GetFullPath(path);
            if (!requested.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !requested.EndsWith(".mvmodel", StringComparison.OrdinalIgnoreCase))
            {
                SetStatus(UiText.Get("请选择项目Assets内的.mvmodel文件"));
                return;
            }
            var target = FindUniqueModelTarget(_project, sceneObject, requested);
            var targetReference = ToAssetRelativePath(_project, target);
            LargeWorldFormat.Write(target, objectWorld);
            AssetMetaStore.EnsureMeta(target);
            var beforeData = component.Data.Clone();
            var beforeTransform = sceneObject.Transform;
            var strippedData = SceneComponentTypes.ReadVoxelModel(component) with
            {
                Model = targetReference, SourceSegment = string.Empty, SourceOrigin = null, VoxelCount = objectWorld.OccupiedVoxelCount,
            };
            // 撤销只回退组件引用与原点，已写出的资产文件保留在磁盘上，重做时若文件被删除会重新写出
            void Apply(bool forward)
            {
                component.Data = beforeData.Clone();
                if (forward)
                {
                    if (!File.Exists(target)) LargeWorldFormat.Write(target, objectWorld);
                    SceneComponentTypes.WriteVoxelModel(component, strippedData);
                    AlignModelOriginToBounds(sceneObject, objectWorld);
                    SetStatus(Path.GetFileName(target) == Path.GetFileName(requested)
                        ? UiText.Get("已剥离体素数据，请保存项目以保存引用")
                        : UiText.Format($"目标名称已存在，已自动改用 {Path.GetFileName(target)}；请保存项目以保存引用"));
                }
                else
                {
                    sceneObject.Transform = beforeTransform;
                    SetStatus(UiText.Format($"已撤销剥离：模型恢复为内嵌体素，资产文件 {Path.GetFileName(target)} 保留"));
                }

                _voxelModelReferenceCacheRoot = null;
                RebuildObjectVoxelWorld();
                MarkSceneDocumentDirty();
            }

            _voxelHistory.Execute(new VoxelAssetStripCommand(Path.GetFileName(target),
                () => Apply(true), () => Apply(false)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or OverflowException)
        {
            SetStatus(UiText.Format($"剥离失败：{exception.Message}"));
        }
    }

    /// <summary>
    /// 同目录已有同名文件或已被其他模型引用时，自动追加递增序号。
    /// </summary>
    /// <param name="project">当前项目</param>
    /// <param name="sceneObject">正在剥离的对象</param>
    /// <param name="requested">用户选择的完整路径</param>
    /// <returns>可安全写入的完整路径</returns>
    private string FindUniqueModelTarget(ProjectHandle project, SceneObject sceneObject, string requested)
    {
        var directory = Path.GetDirectoryName(requested)
            ?? throw new InvalidDataException(UiText.Get("目标路径缺少目录"));
        var stem = Path.GetFileNameWithoutExtension(requested);
        for (var index = 1; index <= 10_000; index++)
        {
            var candidate = index == 1
                ? requested
                : Path.Combine(directory, $"{stem}_{index}.mvmodel");
            if (!File.Exists(candidate) && !IsModelReferenceUsed(project, sceneObject, candidate)) return candidate;
        }
        throw new InvalidDataException(UiText.Get("同名资产过多，无法生成可用文件名"));
    }

    private bool IsModelReferenceUsed(ProjectHandle project, SceneObject sceneObject, string candidatePath)
    {
        if (_sceneDocument is null) return false;
        var reference = ToAssetRelativePath(project, candidatePath);
        return _sceneDocument.Objects.Where(item => item.Id != sceneObject.Id)
            .SelectMany(item => item.Components).Where(SceneComponentTypes.IsVoxelModel)
            .Any(item => string.Equals(SceneComponentTypes.ReadVoxelModel(item).Model, reference,
                StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 剥离体素资产的撤销记录：正向切换为外部资产引用，撤销恢复内嵌体素与原原点；
    /// 已写出的资产文件不随撤销删除，避免误删用户文件
    /// </summary>
    private sealed class VoxelAssetStripCommand : IEditorCommand, IHistoryWarning
    {
        private readonly string _assetName;
        private readonly Action _execute;
        private readonly Action _undo;

        public VoxelAssetStripCommand(string assetName, Action execute, Action undo)
        {
            _assetName = assetName;
            _execute = execute;
            _undo = undo;
        }

        public string Name => UiText.Get("剥离为独立资产");

        public void Execute() => _execute();

        public void Undo() => _undo();

        public string? GetWarning(bool forward) => forward
            ? null
            : UiText.Format($"撤销只把模型改回内嵌体素，已写出的资产文件 {_assetName} 会保留在项目 Assets 中。");
    }
}

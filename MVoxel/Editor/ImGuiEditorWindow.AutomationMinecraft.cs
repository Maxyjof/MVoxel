using System.Text.Json;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using MVoxel.Voxels.Minecraft;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static EditorCommandEntry[] MinecraftCommands()
    {
        const string category = "Minecraft";
        var save = Param("path", "string", true, UiText.Get("Java 版存档目录的完整路径，目录内需有 level.dat"));
        var dimension = Param("dimension", "string", false, "overworld (default) / the_nether / the_end");
        var position = Param("position", "integer[3]", false, UiText.Get("放置原点 [x,y,z]，默认 [0,0,0]"));
        var name = Param("name", "string", false, UiText.Get("对象名称"));
        return
        [
            new("minecraft.inspect", category, UiText.Get("检查 Minecraft 存档"),
                UiText.Get("读取版本、可用维度、区域文件覆盖范围和已生成区块数。"), [save, dimension]),
            new("minecraft.import", category, UiText.Get("导入 Minecraft 方块范围"),
                UiText.Get("按 Java 世界方块坐标闭区间读取，将 min 放在 position，追加到当前场景。用 minecraft.status 查询。"),
                [save, dimension, Param("min", "integer[3]", true, "[x,y,z]"),
                 Param("max", "integer[3]", true, "[x,y,z]"), position, name,
                 Param("splitTrees", "boolean", false, UiText.Get("树木单独分层，默认 true"))]),
            new("minecraft.importSchem", category, UiText.Get("导入 Minecraft 结构"),
                UiText.Get("追加到当前场景，保留结构偏移。用 minecraft.status 查询。"),
                [Param("path", "string", true, UiText.Get(".schem 或 .nbt 文件的完整路径")), position, name]),
            new("minecraft.status", category, UiText.Get("Minecraft 导入状态"),
                UiText.Get("读取最近一次导入进度、错误和新对象标识。"), []),
            new("minecraft.cancel", category, UiText.Get("取消 Minecraft 导入"),
                UiText.Get("取消正在读取的存档或结构。"), [])
        ];
    }

    private long _minecraftJob;
    private string _minecraftPhase = "idle";
    private string? _minecraftFailure;
    private object? _minecraftResult;

    private object MinecraftStatus()
    {
        var running = _minecraftPhase == "running";
        var snapshot = running ? _projectOperation.Snapshot : null;
        return new
        {
            jobId = _minecraftJob, phase = _minecraftPhase, running, error = _minecraftFailure,
            detail = snapshot?.Detail, cancelRequested = snapshot?.CancelRequested ?? false, result = _minecraftResult
        };
    }

    private object ExecuteMinecraftCommand(string id, JsonElement args) => RunOnUi(() =>
    {
        if (id is "minecraft.status" or "minecraft.cancel")
        {
            RequireAutomationArguments(args, id, "commandId");
            if (id == "minecraft.cancel" && _minecraftPhase == "running") _projectOperation.RequestCancel();
            return MinecraftStatus();
        }
        RequireAutomationArguments(args, id, id switch
        {
            "minecraft.inspect" => ["path", "dimension"],
            "minecraft.import" => ["path", "dimension", "min", "max", "position", "name", "splitTrees"],
            "minecraft.importSchem" => ["path", "position", "name"],
            _ => throw new ArgumentException(id)
        });
        var path = CellString(args, "path");
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(UiText.Get("请提供完整路径"));
        path = Path.GetFullPath(path);
        var dimension = CellString(args, "dimension", "overworld");
        if (id == "minecraft.inspect")
        {
            var info = MinecraftSaveScanner.Inspect(path, dimension);
            return new
            {
                path, dimension, levelName = info.LevelName, version = info.MinecraftVersion, dataVersion = info.DataVersion,
                dimensions = MinecraftSaveScanner.ListDimensions(path).Select(d => d.Id).ToArray(),
                regionFiles = info.RegionFileCount, chunks = info.ChunkCount,
                regionMin = new[] { info.MinChunkX * 16, info.MinBlockY, info.MinChunkZ * 16 },
                regionMax = new[] { info.MaxChunkX * 16 + 15, info.MaxBlockY, info.MaxChunkZ * 16 + 15 },
                maxChunks = McWorldImporter.MaximumSelectionChunks
            };
        }

        var project = RequireProject();
        var scene = RequireScene();
        if (_mcImportActive || _projectOperation.IsRunning || _worldLoadFailed || IsAssetStage)
            throw new InvalidOperationException(UiText.Get("请先回到场景并完成当前项目操作"));
        EnsureCellCommitReady();
        var schematic = id == "minecraft.importSchem";
        var position = args.TryGetProperty("position", out var p) ? CellPoint(p) : VoxelCoord64.Zero;
        var source = schematic ? default : ReadCellBox(args);
        var splitTrees = CellBoolean(args, "splitTrees", true);
        var name = args.TryGetProperty("name", out _) ? CellString(args, "name") : null;
        if (schematic)
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not (".schem" or ".nbt") || !File.Exists(path))
                throw new ArgumentException(UiText.Get("请选择有效的 .schem 或 .nbt 文件"));
        }
        else
        {
            if (!MinecraftSaveScanner.IsMinecraftSave(path)) throw new ArgumentException(UiText.Get("所选文件夹不是 Minecraft 存档：缺少 level.dat"));
            if (CellArray(source.Min).Concat(CellArray(source.Max)).Any(axis => axis is < int.MinValue or > int.MaxValue))
                throw new ArgumentException(UiText.Get("Minecraft 方块坐标超出范围"));
            var count = ((source.Max.X >> 4) - (source.Min.X >> 4) + 1) * ((source.Max.Z >> 4) - (source.Min.Z >> 4) + 1);
            if (count > McWorldImporter.MaximumSelectionChunks)
                throw new ArgumentException(UiText.Format($"选中区块数 {count} 超出单次导入上限 {McWorldImporter.MaximumSelectionChunks}"));
        }
        var shift = new VoxelCoord64(checked(position.X - source.Min.X), checked(position.Y - source.Min.Y), checked(position.Z - source.Min.Z));
        var started = _projectOperation.TryStart(UiText.Get("导入 Minecraft 存档"), path,
            (token, report) =>
            {
                McImportResult result;
                string label;
                if (schematic)
                {
                    label = name ?? Path.GetFileNameWithoutExtension(path);
                    result = new McImportResult(SchematicFormat.Read(path), [], []);
                }
                else
                {
                    var info = MinecraftSaveScanner.Inspect(path, dimension);
                    label = name ?? info.LevelName;
                    result = McWorldImporter.ConvertBlocks(info, source.Min, source.Max, splitTrees,
                        message => report(new BlockingOperationProgress(message, .4F, true)), token);
                }
                token.ThrowIfCancellationRequested();
                var layers = new List<McImportLayer>();
                void Place(string title, VoxelWorld world)
                {
                    token.ThrowIfCancellationRequested();
                    if (world.OccupiedVoxelCount == 0) return;
                    var placed = shift == VoxelCoord64.Zero ? world : world.CloneShifted(shift.X, shift.Y, shift.Z);
                    layers.Add(new McImportLayer(title, placed));
                }
                Place(label, result.Terrain);
                foreach (var layer in result.Layers) Place($"{label} · {layer.Name}", layer.World);
                if (layers.Count == 0) throw new InvalidDataException(UiText.Get("指定范围内没有可导入的非空气方块"));
                return layers;
            },
            layers =>
            {
                try
                {
                    if (!ReferenceEquals(project, _project) || !ReferenceEquals(scene, _sceneDocument))
                        throw new InvalidOperationException(UiText.Get("场景已切换，已停止导入"));
                    EnsureCellCommitReady();
                    _minecraftResult = AppendMinecraftLayers(scene, layers, position);
                    _minecraftPhase = "completed";
                    SetStatus(UiText.Format($"已导入 {layers.Count} 个 Minecraft 模型"));
                }
                catch (Exception ex) { Failed(ex); }
            },
            Failed, () => { _minecraftPhase = "cancelled"; SetStatus(UiText.Get("已取消导入")); });
        if (!started) throw new InvalidOperationException(UiText.Get("请等待当前项目操作完成后再导入"));
        ++_minecraftJob;
        _minecraftPhase = "running";
        _minecraftResult = _minecraftFailure = null;
        return MinecraftStatus();

        void Failed(Exception error)
        {
            _minecraftPhase = "failed";
            _minecraftFailure = error.GetBaseException().Message;
            SetStatus(UiText.Format($"导入失败：{_minecraftFailure}"));
        }
    });

    // 直接追加内嵌模型，不替换当前场景或改写已有资产。各层共享同一放置基准。
    private object AppendMinecraftLayers(SceneDocument scene, List<McImportLayer> layers, VoxelCoord64 position)
    {
        var graph = new SceneGraph(scene);
        var created = new List<SceneObject>();
        var objects = new List<object>();
        BeginEditorHistory();
        try
        {
            foreach (var layer in layers)
            {
                var model = graph.Add(layer.Name, transform: TransformComponent.FromGrid(new GridTransform(position, OrthogonalRotation.Identity)));
                created.Add(model);
                var world = layer.World;
                model.Components.Add(SceneComponentTypes.CreateVoxelModel("", world.OccupiedVoxelCount, "Minecraft", layer.Name));
                _objectVoxels.AssignWorld(model.Id, world);
                world.TryGetBounds(out var min, out var max);
                objects.Add(new { id = model.Id.ToString(), name = model.Name, voxels = world.OccupiedVoxelCount, min = CellArray(min), max = CellArray(max) });
            }
            RebuildObjectVoxelWorld();
            MarkSceneDocumentDirty();
        }
        catch
        {
            foreach (var item in created)
            {
                scene.Objects.Remove(item);
                _objectVoxels.Remove(item.Id);
            }
            InvalidateComposedWorldCache();
            throw;
        }
        finally { EndEditorHistory(force: true); }
        return new { position = CellArray(position), objects, voxels = layers.Sum(layer => (long)layer.World.OccupiedVoxelCount) };
    }
}

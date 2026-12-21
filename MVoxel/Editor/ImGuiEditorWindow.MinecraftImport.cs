using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Editor.Templates;
using MVoxel.Project;
using MVoxel.Scene;
using MVoxel.Voxels;
using MVoxel.Voxels.Minecraft;
using Vector2 = System.Numerics.Vector2;

namespace MVoxel.Editor;

/// <summary>
/// 编辑器主窗口的 Minecraft 存档导入向导：
/// 选存档、俯视区块预览、框选范围、后台转换并落成地形加树分层的场景
/// </summary>
internal partial class ImGuiEditorWindow
{
    private bool _mcImportActive;
    private string _mcImportSavePath = string.Empty;
    private MinecraftSaveInfo? _mcImportInfo;
    private IReadOnlyList<MinecraftDimension>? _mcImportDimensions;
    private string _mcImportSelectedDimensionId = string.Empty;
    private int _mcStrideX = 1;
    private int _mcStrideZ = 1;
    private List<(long X, long Z)> _mcDisplayChunks = new();
    private readonly Dictionary<(long X, long Z), uint> _mcChunkColors = new();
    private readonly Dictionary<(int X, int Z), AnvilRegionFile> _mcRegions = new();
    private int _mcColorCursor;
    private bool _mcSelValid;
    private bool _mcDragging;
    private long _mcAnchorChunkX;
    private long _mcAnchorChunkZ;
    private long _mcSelMinChunkX;
    private long _mcSelMinChunkZ;
    private long _mcSelMaxChunkX;
    private long _mcSelMaxChunkZ;
    private int _mcImportGeneration;
    private volatile bool _mcImportBusy;
    private volatile bool _mcImportDone;
    private string _mcImportProgress = string.Empty;
    private string? _mcImportError;
    private PreparedMcImport? _mcImportPrepared;
    private IEditorCommand? _mcImportFiles;
    private CancellationTokenSource? _mcImportCancellation;

    /// <summary>
    /// 后台线程完成转换、文件写入与回填后的可应用导入结果
    /// </summary>
    private sealed class PreparedMcImport
    {
        /// <summary>
        /// 已回填树体素的地形世界，直接用作场景工作世界
        /// </summary>
        public required McImportResult Result { get; init; }

        /// <summary>
        /// 存档显示名，用于状态栏
        /// </summary>
        public required string LevelName { get; init; }

        /// <summary>
        /// 地形模型文件名
        /// </summary>
        public required string TerrainFileName { get; init; }

        /// <summary>
        /// 回填树体素之前的地形规模，与地形模型文件记录数一致
        /// </summary>
        public required int TerrainVoxelCount { get; init; }

        /// <summary>
        /// 与分层一一对应的树模型文件名
        /// </summary>
        public required string[] LayerFileNames { get; init; }

        /// <summary>
        /// 与分层一一对应的树体素归属集合
        /// </summary>
        public required HashSet<VoxelCoord64>[] LayerOwnership { get; init; }
    }

    /// <summary>
    /// 弹出文件夹选择并初始化导入向导，存档非法时在状态栏说明原因
    /// </summary>
    private void ShowMinecraftImportDialog()
    {
        if (_project is null)
        {
            return;
        }

        var path = NativeDialogs.PickFolder(UiText.Get("选择 Minecraft 存档文件夹"));
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (!MinecraftSaveScanner.IsMinecraftSave(path))
            {
                SetStatus(UiText.Get("所选文件夹不是 Minecraft 存档：缺少 level.dat"));
                return;
            }

            var dimensions = MinecraftSaveScanner.ListDimensions(path);
            if (dimensions.Count == 0)
            {
                SetStatus(UiText.Get("存档中没有包含区块数据的维度"));
                return;
            }

            _mcImportSavePath = path;
            _mcImportDimensions = dimensions;
            _mcImportSelectedDimensionId =
                dimensions.Any(item => item.Id == "overworld") ? "overworld" : dimensions[0].Id;
            RefreshMcImportInfo();
            _mcImportActive = true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
        {
            SetStatus(UiText.Format($"读取存档失败：{exception.Message}"));
        }
    }

    /// <summary>
    /// 重新检查当前维度并重置预览缓存、显示步长与默认选区
    /// </summary>
    private void RefreshMcImportInfo()
    {
        foreach (var region in _mcRegions.Values) region.Dispose();
        _mcRegions.Clear();
        _mcImportInfo = MinecraftSaveScanner.Inspect(_mcImportSavePath, _mcImportSelectedDimensionId);
        _mcChunkColors.Clear();
        _mcColorCursor = 0;
        _mcSelValid = false;
        _mcDragging = false;
        _mcImportBusy = false;
        _mcImportDone = false;
        _mcImportError = null;
        _mcImportPrepared = null;
        _mcImportProgress = string.Empty;
        var info = _mcImportInfo;
        var viewWidth = info.MaxChunkX - info.MinChunkX + 1;
        var viewDepth = info.MaxChunkZ - info.MinChunkZ + 1;
        _mcStrideX = Math.Max(1, (int)Math.Ceiling(viewWidth / 128.0));
        _mcStrideZ = Math.Max(1, (int)Math.Ceiling(viewDepth / 128.0));
        _mcDisplayChunks = new List<(long X, long Z)>();
        for (var chunkZ = info.MinChunkZ; chunkZ <= info.MaxChunkZ; chunkZ += _mcStrideZ)
        {
            for (var chunkX = info.MinChunkX; chunkX <= info.MaxChunkX; chunkX += _mcStrideX)
            {
                _mcDisplayChunks.Add((chunkX, chunkZ));
            }
        }

        var centerX = (info.MinChunkX + info.MaxChunkX) / 2;
        var centerZ = (info.MinChunkZ + info.MaxChunkZ) / 2;
        var halfWidth = Math.Min(16, viewWidth / 2);
        var halfDepth = Math.Min(16, viewDepth / 2);
        _mcSelMinChunkX = Math.Max(info.MinChunkX, centerX - halfWidth);
        _mcSelMaxChunkX = Math.Min(info.MaxChunkX, centerX + halfWidth);
        _mcSelMinChunkZ = Math.Max(info.MinChunkZ, centerZ - halfDepth);
        _mcSelMaxChunkZ = Math.Min(info.MaxChunkZ, centerZ + halfDepth);
        _mcSelValid = true;
    }

    /// <summary>
    /// 每帧绘制导入向导窗口，包含区块俯视网格、框选交互与导入进度
    /// </summary>
    private void DrawMinecraftImportWindow()
    {
        if (!_mcImportActive)
        {
            return;
        }

        var open = true;
        var displaySize = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(displaySize / 2F, ImGuiCond.Appearing, new Vector2(0.5F, 0.5F));
        ImGui.SetNextWindowSize(new Vector2(920F, 640F), ImGuiCond.Appearing);
        if (!ImGui.Begin(UiText.Get("导入 Minecraft 存档"), ref open, ImGuiWindowFlags.NoCollapse))
        {
            ImGui.End();
            if (!open) CloseMcImport();
            return;
        }

        if (_mcImportInfo is not { } info || _mcImportDimensions is null)
        {
            ImGui.End();
            CloseMcImport();
            return;
        }

        ImGui.TextUnformatted(
            $"{info.LevelName}    {info.MinecraftVersion}    DataVersion {info.DataVersion}");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160F);
        ImGui.BeginDisabled(_mcImportBusy);
        if (ImGui.BeginCombo("##mc维度", DimensionLabel(info.Dimension.Id, _mcImportDimensions)))
        {
            foreach (var dimension in _mcImportDimensions)
            {
                if (ImGui.Selectable(DimensionLabel(dimension.Id, _mcImportDimensions),
                        dimension.Id == info.Dimension.Id))
                {
                    _mcImportSelectedDimensionId = dimension.Id;
                    RefreshMcImportInfo();
                    info = _mcImportInfo!;
                }
            }

            ImGui.EndCombo();
        }
        ImGui.EndDisabled();

        ImGui.TextDisabled(
            UiText.Format($"区块范围 {info.MinChunkX}..{info.MaxChunkX} × {info.MinChunkZ}..{info.MaxChunkZ}，") +
            UiText.Format($"共 {info.ChunkCount:N0} 个，Y 范围 {info.MinBlockY}..{info.MaxBlockY}，") +
            UiText.Get($"表层采样每帧加载 12 个区块"));
        ImGui.Separator();
        LoadChunkColorsBudgeted(12);
        DrawMcChunkGrid(info);
        ImGui.Separator();
        DrawMcSelectionFooter(info);
        ImGui.End();
        if (!open) CloseMcImport();
    }

    /// <summary>
    /// 绘制区块俯视网格并处理拖拽框选
    /// </summary>
    private void DrawMcChunkGrid(MinecraftSaveInfo info)
    {
        var columns = (int)((info.MaxChunkX - info.MinChunkX) / _mcStrideX) + 1;
        var rows = (int)((info.MaxChunkZ - info.MinChunkZ) / _mcStrideZ) + 1;
        const float cell = 12F;
        var gridSize = new Vector2(columns * cell, rows * cell);
        ImGui.BeginChild("##mc区块网格", new Vector2(-1F, -ImGui.GetFrameHeightWithSpacing() * 4F),
            ImGuiChildFlags.Borders);
        var cursor = ImGui.GetCursorScreenPos();
        var draw = ImGui.GetWindowDrawList();
        var emptyColor = ImGui.ColorConvertFloat4ToU32(new Vector4(0.16F, 0.17F, 0.20F, 1F));
        foreach (var (chunkX, chunkZ) in _mcDisplayChunks)
        {
            var column = (int)((chunkX - info.MinChunkX) / _mcStrideX);
            var row = (int)((chunkZ - info.MinChunkZ) / _mcStrideZ);
            var min = cursor + new Vector2(column * cell, row * cell);
            var color = _mcChunkColors.TryGetValue((chunkX, chunkZ), out var sampled) && sampled != 0
                ? sampled
                : emptyColor;
            draw.AddRectFilled(min, min + new Vector2(cell, cell), color);
        }

        if (_mcSelValid)
        {
            var minColumn = (int)((_mcSelMinChunkX - info.MinChunkX) / _mcStrideX);
            var minRow = (int)((_mcSelMinChunkZ - info.MinChunkZ) / _mcStrideZ);
            var maxColumn = (int)((_mcSelMaxChunkX - info.MinChunkX) / _mcStrideX);
            var maxRow = (int)((_mcSelMaxChunkZ - info.MinChunkZ) / _mcStrideZ);
            var min = cursor + new Vector2(minColumn * cell, minRow * cell);
            var max = cursor + new Vector2((maxColumn + 1) * cell, (maxRow + 1) * cell);
            draw.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(new Vector4(1F, .72F, .25F, 1F)), 0F,
                ImDrawFlags.None, 2F);
            draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(new Vector4(1F, .72F, .25F, .12F)));
        }

        ImGui.InvisibleButton("##mc区块拖选", gridSize);
        if (ImGui.IsItemHovered())
        {
            var mouse = ImGui.GetIO().MousePos - cursor;
            var column = Math.Clamp((int)(mouse.X / cell), 0, columns - 1);
            var row = Math.Clamp((int)(mouse.Y / cell), 0, rows - 1);
            var chunkX = info.MinChunkX + (long)column * _mcStrideX;
            var chunkZ = info.MinChunkZ + (long)row * _mcStrideZ;
            if (ImGui.IsItemActive())
            {
                if (!_mcDragging)
                {
                    _mcDragging = true;
                    _mcAnchorChunkX = chunkX;
                    _mcAnchorChunkZ = chunkZ;
                }

                _mcSelMinChunkX = Math.Min(_mcAnchorChunkX, chunkX);
                _mcSelMaxChunkX = Math.Max(_mcAnchorChunkX, chunkX);
                _mcSelMinChunkZ = Math.Min(_mcAnchorChunkZ, chunkZ);
                _mcSelMaxChunkZ = Math.Max(_mcAnchorChunkZ, chunkZ);
                _mcSelValid = true;
            }
        }

        if (!ImGui.IsItemActive() && _mcDragging)
        {
            _mcDragging = false;
        }

        ImGui.EndChild();
    }

    /// <summary>
    /// 绘制选区信息、导入进度与操作按钮
    /// </summary>
    private void DrawMcSelectionFooter(MinecraftSaveInfo info)
    {
        if (_mcSelValid)
        {
            var width = _mcSelMaxChunkX - _mcSelMinChunkX + 1;
            var depth = _mcSelMaxChunkZ - _mcSelMinChunkZ + 1;
            var chunkCount = width * depth;
            ImGui.TextUnformatted(
                UiText.Format($"已选 {width}×{depth} 区块（{chunkCount:N0} 个），对应世界 {width * 16}×{depth * 16} 方块，") +
                $"Y {info.MinBlockY}..{info.MaxBlockY}");
            ImGui.TextDisabled(UiText.Get("导入后地形与检测到的树将分层写入 Worlds 目录，并合并显示在场景中"));
        }
        else
        {
            ImGui.TextDisabled(UiText.Get("在网格上按住鼠标拖动，框选要导入的区块范围"));
        }

        if (_mcImportBusy)
        {
            ImGui.Text(UiText.Format($"正在导入：{_mcImportProgress}"));
        }

        if (_mcImportDone && _historyConfirmation is null)
        {
            if (_mcImportFiles is { } importedFiles)
            {
                _voxelHistory.RecordExecuted(importedFiles);
                _mcImportFiles = null;
            }
            if (_mcImportError is { } error)
            {
                ImGui.TextColored(new Vector4(1F, .4F, .35F, 1F), UiText.Format($"导入失败：{error}"));
            }
            else if (_mcImportPrepared is { } prepared)
            {
                _mcImportDone = false;
                _mcImportBusy = false;
                ApplyImportResult(prepared);
                return;
            }
        }

        var selected = _mcSelValid ? (_mcSelMaxChunkX - _mcSelMinChunkX + 1) * (_mcSelMaxChunkZ - _mcSelMinChunkZ + 1) : 0;
        var canImport = _project is not null && _mcSelValid && !_mcImportBusy &&
                        selected is > 0 and <= McWorldImporter.MaximumSelectionChunks;
        if (UiScale.Button(UiText.Get("开始导入"), 120F, 32F) && canImport)
        {
            StartMcImport();
        }

        ImGui.SameLine();
        if (ImGui.Button(_mcImportBusy ? UiText.Get("取消导入") : UiText.Get("取消"), UiScale.Size(100F, 32F)))
        {
            CloseMcImport();
        }
    }

    /// <summary>
    /// 限制每帧解析的区块数量，把表层颜色缓存逐步填满
    /// </summary>
    private void LoadChunkColorsBudgeted(int budget)
    {
        var processed = 0;
        while (_mcColorCursor < _mcDisplayChunks.Count && processed < budget)
        {
            var (chunkX, chunkZ) = _mcDisplayChunks[_mcColorCursor++];
            if (_mcChunkColors.ContainsKey((chunkX, chunkZ)))
            {
                continue;
            }

            _mcChunkColors[(chunkX, chunkZ)] = SampleChunkColor(chunkX, chunkZ);
            processed++;
        }
    }

    /// <summary>
    /// 采样一个区块的表层平均颜色，未生成或全空返回 0
    /// </summary>
    private uint SampleChunkColor(long chunkX, long chunkZ)
    {
        try
        {
            var root = GetMcRegion(chunkX, chunkZ)?.ReadChunk((int)(chunkX - FloorDiv32(chunkX) * 32),
                (int)(chunkZ - FloorDiv32(chunkZ) * 32));
            if (root is null)
            {
                return 0;
            }

            AnvilSection? top = null;
            foreach (var section in AnvilChunk.FromNbt(root).Sections)
            {
                if (section.Palette.Count == 0 ||
                    (section.Palette.Count == 1 && section.Palette[0] == "minecraft:air"))
                {
                    continue;
                }

                if (top is null || section.BaseY > top.BaseY)
                {
                    top = section;
                }
            }

            if (top is null)
            {
                return 0;
            }

            double red = 0;
            double green = 0;
            double blue = 0;
            var counted = 0;
            for (var z = 0; z < 16; z++)
            {
                for (var x = 0; x < 16; x++)
                {
                    for (var y = 15; y >= 0; y--)
                    {
                        var name = top.BlockAt(x, y, z);
                        if (name is "minecraft:air" or "minecraft:cave_air" or "minecraft:void_air")
                        {
                            continue;
                        }

                        var color = MinecraftBlockColors.ColorOf(name);
                        red += color.R;
                        green += color.G;
                        blue += color.B;
                        counted++;
                        break;
                    }
                }
            }

            if (counted == 0)
            {
                return 0;
            }

            return ImGui.ColorConvertFloat4ToU32(new Vector4(
                (float)(red / counted / 255.0),
                (float)(green / counted / 255.0),
                (float)(blue / counted / 255.0), 1F));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            return 0;
        }
    }

    /// <summary>
    /// 取缓存中的 region 文件，缺失时按需打开
    /// </summary>
    private AnvilRegionFile? GetMcRegion(long chunkX, long chunkZ)
    {
        if (_mcImportInfo is not { } info)
        {
            return null;
        }

        var regionX = (int)Math.Floor((double)chunkX / 32);
        var regionZ = (int)Math.Floor((double)chunkZ / 32);
        if (_mcRegions.TryGetValue((regionX, regionZ), out var cached))
        {
            return cached;
        }

        var path = Path.Combine(info.RootPath,
            info.Dimension.RegionDirectory.Replace('/', Path.DirectorySeparatorChar),
            $"r.{regionX}.{regionZ}.mca");
        if (!File.Exists(path))
        {
            return null;
        }

        var region = AnvilRegionFile.Open(path);
        _mcRegions.Add((regionX, regionZ), region);
        return region;
    }

    /// <summary>
    /// 计算区块所在的 region 坐标
    /// </summary>
    private static long FloorDiv32(long value)
    {
        return (long)Math.Floor((double)value / 32);
    }

    /// <summary>
    /// 在后台线程执行范围转换、模型写入与树体素回填，结果由每帧绘制时回收，UI 线程不再承担任何重活
    /// </summary>
    private void StartMcImport()
    {
        if (_mcImportBusy || !_mcSelValid || _mcImportInfo is not { } info || _project is not { } project)
        {
            return;
        }

        var (minChunkX, minChunkZ) = (_mcSelMinChunkX, _mcSelMinChunkZ);
        var (maxChunkX, maxChunkZ) = (_mcSelMaxChunkX, _mcSelMaxChunkZ);
        var worldsDirectory = Path.Combine(project.AssetsPath, "Worlds");
        _mcImportBusy = true;
        _mcImportDone = false;
        _mcImportError = null;
        _mcImportPrepared = null;
        _mcImportProgress = UiText.Get("准备导入…");
        _mcImportCancellation?.Dispose();
        _mcImportCancellation = new CancellationTokenSource();
        var generation = ++_mcImportGeneration;
        var cancellationToken = _mcImportCancellation.Token;
        Task.Run(() =>
        {
            var history = new FileEditHistory(path => path.StartsWith(
                Path.GetFullPath(worldsDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            using var fileScope = history.Activate();
            try
            {
                var result = McWorldImporter.ConvertRange(info, minChunkX, minChunkZ, maxChunkX, maxChunkZ,
                    progress => _mcImportProgress = progress, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(worldsDirectory);
                var baseName = SanitizeFileName(
                    string.IsNullOrWhiteSpace(info.LevelName) ? UiText.Get("Minecraft地图") : info.LevelName);
                _mcImportProgress = UiText.Get("正在写入地形模型…");
                var terrainFileName = UniqueAssetFileName(worldsDirectory,
                    $"{baseName}_{minChunkX}_{minChunkZ}", ".mvmodel");
                var terrainPath = Path.Combine(worldsDirectory, terrainFileName);
                LargeWorldFormat.Write(terrainPath, result.Terrain);
                AssetMetaStore.EnsureMeta(terrainPath);
                var layerFileNames = new string[result.Layers.Count];
                var layerOwnership = new HashSet<VoxelCoord64>[result.Layers.Count];
                for (var index = 0; index < result.Layers.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var layer = result.Layers[index];
                    _mcImportProgress = UiText.Format($"正在写入树分层 {index + 1}/{result.Layers.Count}…");
                    layerFileNames[index] = UniqueAssetFileName(worldsDirectory,
                        UiText.Format($"{baseName}_树{index + 1}"), ".mvmodel");
                    var layerPath = Path.Combine(worldsDirectory, layerFileNames[index]);
                    LargeWorldFormat.Write(layerPath, layer.World);
                    AssetMetaStore.EnsureMeta(layerPath);
                    // 树分层的体素归属各自对象：保存时主世界只写地形，各树分别写回自己的文件
                    layerOwnership[index] = new HashSet<VoxelCoord64>(
                        layer.World.EnumerateOccupied().Select(item => item.Coordinate));
                }

                _mcImportProgress = UiText.Get("正在合并工作世界…");
                var terrainVoxelCount = result.Terrain.OccupiedVoxelCount;
                // 树体量远小于地形，直接回填进地形对象使其成为完整工作世界，免去整世界复制
                foreach (var layer in result.Layers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var item in layer.World.EnumerateOccupied())
                    {
                        result.Terrain.Set(item.Coordinate, item.Value);
                    }
                }

                _mcImportPrepared = new PreparedMcImport
                {
                    Result = result,
                    LevelName = info.LevelName,
                    TerrainFileName = terrainFileName,
                    TerrainVoxelCount = terrainVoxelCount,
                    LayerFileNames = layerFileNames,
                    LayerOwnership = layerOwnership,
                };
            }
            catch (OperationCanceledException)
            {
                _mcImportError = UiText.Get("用户已取消导入");
            }
            catch (Exception exception)
            {
                _mcImportError = exception.Message;
            }
            finally
            {
                var files = history.Complete();
                _pendingActions.Enqueue(() =>
                {
                    if (generation != _mcImportGeneration || !ReferenceEquals(_project, project)) { (files as IDisposable)?.Dispose(); return; }
                    _mcImportFiles = files;
                    if (!_mcImportActive && files is not null)
                    {
                        _voxelHistory.RecordExecuted(files);
                        _mcImportFiles = null;
                    }
                    _mcImportDone = true;
                });
            }
        });
    }

    /// <summary>
    /// 把后台准备好的导入结果挂进场景层级并设为主世界，此处只做轻量的场景与渲染状态更新
    /// </summary>
    private void ApplyImportResult(PreparedMcImport prepared)
    {
        if (_project is null)
        {
            CloseMcImport();
            return;
        }

        var result = prepared.Result;
        try
        {
            _layerOwnership.Clear();
            var document = _sceneDocument ??= new SceneDocument { Name = "主场景" };
            for (var index = document.Objects.Count - 1; index >= 0; index--)
            {
                if (document.Objects[index].Components.Any(SceneComponentTypes.IsVoxelModel))
                {
                    document.Objects.RemoveAt(index);
                }
            }

            var graph = new SceneGraph(document);
            var terrainObject = graph.Add(UiText.Get("地形"), transform: TransformComponent.FromGrid(GridTransform.Identity));
            AddMcModelComponent(terrainObject, "Assets/Worlds/" + prepared.TerrainFileName,
                prepared.TerrainVoxelCount, UiText.Get("地形"));
            for (var index = 0; index < result.Layers.Count; index++)
            {
                var layer = result.Layers[index];
                var layerObject = graph.Add(layer.Name, transform: TransformComponent.FromGrid(GridTransform.Identity));
                AddMcModelComponent(layerObject, "Assets/Worlds/" + prepared.LayerFileNames[index],
                    layer.World.OccupiedVoxelCount, UiText.Get("树木分层"));
                _layerOwnership[layerObject.Id] = prepared.LayerOwnership[index];
            }

            _sceneDocument = document;
            // 地形对象已在后台完成树体素回填，直接就是完整工作世界，免去整世界复制
            LoadObjectVoxelWorlds(_project!);
            _selectedVoxel = null;
            // 渲染视图按实际相机遮罩在需要时同步完整工作集，避免先上传一份采样结果。
            _pipeline?.ResetAccumulation();
            _accumulationSignature = string.Empty;
            FrameCameraOnWorld();
            MarkSceneDocumentDirty();
            SetStatus(UiText.Format($"已导入 {prepared.LevelName}：地形 {prepared.TerrainVoxelCount:N0} 体素，") +
                      UiText.Format($"拆出 {result.Layers.Count} 个树分层"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MVoxelLog.Error("Minecraft 导入结果写入失败", exception);
            SetStatus(UiText.Format($"导入结果写入失败：{exception.Message}"));
        }
        finally
        {
            CloseMcImport();
        }
    }

    /// <summary>
    /// 给场景对象挂上指向世界文件的模型组件
    /// </summary>
    private static void AddMcModelComponent(SceneObject sceneObject, string assetPath, int voxelCount, string part)
    {
        sceneObject.Components.Add(new ComponentRecord
        {
            TypeId = SceneComponentTypes.VoxelModel,
            SchemaVersion = 1,
            Data = JsonSerializer.SerializeToElement(new
            {
                model = assetPath,
                voxelCount,
                part,
            }),
        });
    }

    /// <summary>
    /// 把存档名与坐标整理成安全的文件名
    /// </summary>
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder();
        foreach (var character in name)
        {
            builder.Append(Array.IndexOf(invalid, character) >= 0 ? '_' : character);
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? UiText.Get("Minecraft地图") : result;
    }

    /// <summary>
    /// 关闭向导并释放 region 缓存
    /// </summary>
    private void CloseMcImport()
    {
        ++_mcImportGeneration;
        if (_mcImportFiles is { } files)
        {
            _voxelHistory.RecordExecuted(files);
            _mcImportFiles = null;
        }
        _mcImportCancellation?.Cancel();
        _mcImportCancellation?.Dispose();
        _mcImportCancellation = null;
        _mcImportActive = false;
        _mcImportBusy = false;
        _mcImportDone = false;
        foreach (var region in _mcRegions.Values)
        {
            region.Dispose();
        }

        _mcRegions.Clear();
        _mcChunkColors.Clear();
        _mcColorCursor = 0;
        _mcSelValid = false;
        _mcDragging = false;
    }

    /// <summary>
    /// 选择外部 .vox / .qb / .schem / .nbt 文件并转换为项目世界文件，随后作为当前工作世界打开
    /// </summary>
    private void ImportVoxAsWorld(bool native = false)
    {
        if (_project is null)
        {
            return;
        }

        var path = NativeDialogs.PickFile(UiText.Get("选择体素模型"), native
            ? UiText.Get("MVoxel 原生体素数据\0*.mvmodel;*.mvworld\0全部文件\0*.*\0\0")
            : UiText.Get("兼容体素模型\0*.vox;*.qb;*.schem;*.nbt\0MagicaVoxel 模型\0*.vox\0Qubicle 模型\0*.qb\0Minecraft 结构\0*.schem;*.nbt\0全部文件\0*.*\0\0"));
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!path.EndsWith(".vox", StringComparison.OrdinalIgnoreCase))
        {
            ImportVoxFromPath(path);
            return;
        }

        var project = _project;
        if (!_projectOperation.TryStart(UiText.Get("导入 MagicaVoxel 模型"), Path.GetFileName(path),
            (token, report) => PrepareVoxImport(path, token, report),
            prepared =>
            {
                if (ReferenceEquals(project, _project)) ImportVoxFromPath(path, prepared);
            },
            error => SetStatus(UiText.Format($"导入 .vox 失败：{error.Message}")),
            () => SetStatus(UiText.Get("已取消导入"))))
            SetStatus(UiText.Get("请等待当前项目操作完成后再导入"));
    }

    private sealed record PreparedVoxImport(VoxelWorld World, MaterialExchangeMetadata? Materials, VoxDocument Document);

    private static PreparedVoxImport PrepareVoxImport(string path, CancellationToken token,
        Action<BlockingOperationProgress>? report = null)
    {
        report?.Invoke(new BlockingOperationProgress(UiText.Get("正在读取 MagicaVoxel 文件…"), .1F, true));
        var document = VoxFormat.ReadDocument(path);
        token.ThrowIfCancellationRequested();
        report?.Invoke(new BlockingOperationProgress(UiText.Get("正在合并模型实例…"), .4F, true));
        var world = VoxFormat.Compose(document);
        token.ThrowIfCancellationRequested();
        report?.Invoke(new BlockingOperationProgress(UiText.Get("正在整理材质…"), .8F, true));
        // 重叠实例可能覆盖材质，只保留最终世界中实际使用的槽。
        var usedSlots = new HashSet<ushort>();
        foreach (var (_, value) in world.EnumerateOccupied())
            if (value.MaterialSlot != 0) usedSlots.Add(value.MaterialSlot);
        var materials = VoxMaterialExchange.BuildImportMetadata(document,
            Path.GetFileNameWithoutExtension(path), document.FrameIndices.Count > 1 ? null : usedSlots);
        token.ThrowIfCancellationRequested();
        return new PreparedVoxImport(world, materials, document);
    }

    /// <summary>
    /// 按具体路径导入一个兼容体素模型到当前项目并打开
    /// </summary>
    /// <remarks>
    /// 从导入菜单抽出，让自动化与命令行能不经文件对话框直接导入
    /// </remarks>
    /// <param name="path">体素模型路径</param>
    /// <param name="prepared">菜单导入时已在后台准备的模型和材质</param>
    /// <returns>导入结果，失败时带 error</returns>
    private object? ImportVoxFromPath(string path, PreparedVoxImport? prepared = null)
    {
        if (_project is null) return new { error = UiText.Get("没有打开项目") };
        var extension = Path.GetExtension(path).ToLowerInvariant();
        try
        {
            VoxelWorld world;
            MaterialExchangeMetadata? materials = null;
            VoxDocument? animated = null;
            if (extension == ".vox")
            {
                var (first, metadata, document) = prepared ?? PrepareVoxImport(path, CancellationToken.None);
                world = first;
                materials = metadata;
                if (document.FrameIndices.Count > 1)
                {
                    long work = 0;
                    if (document.FrameIndices.Count > 4096 || document.FrameIndices[^1] >= 1_000_000)
                        throw new InvalidDataException(UiText.Get("VOX 动画超出快照导入范围"));
                    foreach (var frame in document.FrameIndices)
                    foreach (var instance in document.InstancesAt(frame))
                    {
                        work += document.Models[instance.ModelIndex].Voxels.Count;
                        if (work > 8_000_000) throw new InvalidDataException(UiText.Get("VOX 动画超出快照导入范围"));
                    }
                    animated = document;
                }
            }
            else
            {
                world = extension switch
                {
                    ".mvmodel" or ".mvworld" => LargeWorldFormat.Read(path),
                    ".qb" => QubicleFormat.Read(path),
                    ".schem" or ".nbt" => SchematicFormat.Read(path),
                    _ => throw new InvalidDataException(UiText.Format($"不支持导入的体素格式：{extension}"))
                };
            }
            var worldsDirectory = Path.Combine(_project.AssetsPath, "Worlds");
            Directory.CreateDirectory(worldsDirectory);
            var baseName = SanitizeFileName(Path.GetFileNameWithoutExtension(path));
            // 从 .vox 重新导入同名模型时原地更新：场景对象引用的是这个路径，
            // 生成新文件会导致旧对象拿不到新材质，镜面就永远是漫反射
            var samePath = Path.Combine(worldsDirectory, baseName + ".mvmodel");
            var overwrite = extension == ".vox" && File.Exists(samePath);
            var fileName = overwrite
                ? baseName + ".mvmodel"
                : UniqueAssetFileName(worldsDirectory, baseName, ".mvmodel");
            var worldPath = Path.Combine(worldsDirectory, fileName);
            if (overwrite)
            {
                // 覆盖前留一份备份，误导入时还能找回原文件
                var backupDirectory = Path.Combine(_project.RootPath, "Backup");
                Directory.CreateDirectory(backupDirectory);
                var backup = Path.Combine(backupDirectory,
                    $"{baseName}-{DateTime.Now:yyyyMMdd-HHmmss}.mvmodel");
                File.Copy(worldPath, backup, overwrite: true);
                MVoxelLog.Info($"重新导入 .vox：已备份旧资产到 {backup}");
            }

            if (world.OccupiedVoxelCount == 0) LargeWorldFormat.WriteEmpty(worldPath, materials);
            else LargeWorldFormat.Write(worldPath, world, materials);
            AssetMetaStore.EnsureMeta(worldPath);
            if (overwrite)
            {
                // 场景对象上显式绑定的材质文件优先于资产默认材质，必须先把它们刷新成本次导入的参数，
                // 否则旧的漫反射材质会继续盖住镜面，旧的自发光默认值还会让场景过曝
                var refreshed = RefreshBoundMaterialFiles("Worlds/" + fileName, materials);
                if (refreshed > 0) MVoxelLog.Info($"重新导入 .vox：已刷新 {refreshed} 个场景引用的材质文件");
                // 没被任何场景引用的旧材质文件才移到 Backup，被引用的不能挪走
                var referenced = CollectReferencedMaterialPaths();
                var moved = MoveStaleGeneratedMaterials(baseName, materials, referenced);
                if (moved > 0) MVoxelLog.Info($"重新导入 .vox：已把 {moved} 个未引用材质文件移到 Backup");
                RefreshReferencedVoxelAsset(_project, worldPath);
                // 材质文件变了要立刻重建运行时材质表
                ReloadMaterialTable();
            }
            // 兼容导入按“新建一个场景”的方式落地：不覆盖当前场景，
            // 生成 Assets/Scenes/<模型名>.mvox 并切换过去
            var sceneRelative = CreateSceneForImportedAsset(baseName, fileName, world, animated);
            SetStatus(sceneRelative is not null
                ? UiText.Format($"已导入 {Path.GetFileName(path)} 并创建场景 {sceneRelative}：{world.OccupiedVoxelCount:N0} 个体素")
                : UiText.Format($"已导入 {Path.GetFileName(path)}：{world.OccupiedVoxelCount:N0} 个体素"));
            return new
            {
                asset = "Worlds/" + fileName,
                scene = sceneRelative,
                animationKeys = animated?.FrameIndices.Count ?? 0,
                voxels = world.OccupiedVoxelCount,
                bounds = world.TryGetBounds(out var minimum, out var maximum)
                    ? new[] { maximum.X - minimum.X + 1, maximum.Y - minimum.Y + 1, maximum.Z - minimum.Z + 1 }
                    : new long[] { 0, 0, 0 },
            };
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
        {
            SetStatus(UiText.Format($"导入 {extension} 失败：{exception.Message}"));
            return new { error = exception.Message };
        }
    }

    /// <summary>
    /// 把旧导入生成、这次已不再使用且没有任何场景引用的材质文件移到 Backup，保留可恢复而不直接删除
    /// </summary>
    /// <param name="baseName">导入资产主名，用于识别同名生成的材质</param>
    /// <param name="materials">本次导入的材质元数据</param>
    /// <param name="referenced">场景里仍在引用的材质相对路径</param>
    /// <returns>被移动的文件数量</returns>
    private int MoveStaleGeneratedMaterials(string baseName, MaterialExchangeMetadata? materials,
        IReadOnlySet<string> referenced)
    {
        if (_project is not { } project || materials is null) return 0;
        var directory = Path.Combine(project.AssetsPath, "Materials");
        if (!Directory.Exists(directory)) return 0;
        var keep = materials.Definitions.Values
            .Select(asset => asset.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prefixes = new[] { baseName + UiText.Get(" 材质"), baseName + UiText.Get("_材质") };
        var backupDirectory = Path.Combine(project.RootPath, "Backup", "Materials",
            DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        var moved = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.material"))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (!prefixes.Any(prefix => stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
            if (keep.Contains(stem)) continue;
            // 仍被场景对象显式引用的文件不能挪走，否则绑定会断
            if (referenced.Contains("Materials/" + Path.GetFileName(file))) continue;
            Directory.CreateDirectory(backupDirectory);
            File.Move(file, Path.Combine(backupDirectory, Path.GetFileName(file)), overwrite: true);
            var meta = file + ".meta";
            if (File.Exists(meta)) File.Move(meta, Path.Combine(backupDirectory, Path.GetFileName(meta)), overwrite: true);
            moved++;
        }

        return moved;
    }

    /// <summary>
    /// 收集当前场景、挂起场景与预制体场景里显式引用的材质相对路径
    /// </summary>
    /// <returns>形如 Materials/xxx.material 的路径集合</returns>
    private HashSet<string> CollectReferencedMaterialPaths()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Collect(_sceneDocument);
        Collect(_voxelStage?.Scene);
        Collect(_prefabStage?.Scene);
        return result;

        void Collect(SceneDocument? scene)
        {
            if (scene is null) return;
            foreach (var sceneObject in scene.Objects)
            {
                foreach (var component in sceneObject.Components)
                {
                    if (!SceneComponentTypes.IsVoxelModel(component)) continue;
                    var data = SceneComponentTypes.ReadVoxelModel(component);
                    foreach (var binding in data.MaterialSlots ?? [])
                    {
                        var path = (binding.MaterialAsset ?? string.Empty).Replace('\\', '/').TrimStart('/');
                        if (path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)) path = path["Assets/".Length..];
                        if (path.Length > 0) result.Add(path);
                    }
                }
            }
        }
    }

    /// <summary>
    /// 用本次导入的材质定义刷新场景对象显式引用的材质文件，显式绑定优先，
    /// 文件内容不刷新的话镜面与自发光参数都不会生效
    /// </summary>
    /// <param name="relativePath">相对 Assets 的模型资产路径</param>
    /// <param name="materials">本次导入的材质元数据</param>
    /// <returns>被刷新的材质文件数量</returns>
    private int RefreshBoundMaterialFiles(string relativePath, MaterialExchangeMetadata? materials)
    {
        if (_project is not { } project || materials is null) return 0;
        var target = relativePath.Replace('\\', '/').TrimStart('/');
        var refreshed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Refresh(_sceneDocument);
        Refresh(_voxelStage?.Scene);
        Refresh(_prefabStage?.Scene);
        return refreshed.Count;

        void Refresh(SceneDocument? scene)
        {
            if (scene is null) return;
            foreach (var sceneObject in scene.Objects)
            {
                var component = sceneObject.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
                if (component is null) continue;
                var data = SceneComponentTypes.ReadVoxelModel(component);
                var model = (data.Model ?? string.Empty).Replace('\\', '/').TrimStart('/');
                var matches = string.Equals(model, target, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(model, "Assets/" + target, StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;
                foreach (var binding in data.MaterialSlots ?? [])
                {
                    if (!materials.Bindings.TryGetValue((ushort)binding.Slot, out var id)) continue;
                    if (!materials.Definitions.TryGetValue(id, out var definition)) continue;
                    var assetPath = (binding.MaterialAsset ?? string.Empty).Replace('\\', '/').TrimStart('/');
                    if (assetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                        assetPath = assetPath["Assets/".Length..];
                    if (assetPath.Length == 0) continue;
                    var absolute = Path.GetFullPath(Path.Combine(project.AssetsPath,
                        assetPath.Replace('/', Path.DirectorySeparatorChar)));
                    if (!absolute.StartsWith(Path.GetFullPath(project.AssetsPath) + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
                    definition.Save(absolute);
                    AssetMetaStore.EnsureMeta(absolute);
                    refreshed.Add(assetPath);
                }
            }
        }
    }

    /// <summary>
    /// 为导入的体素资产新建一个场景文件并切换过去，当前场景保持原样
    /// </summary>
    /// <param name="baseName">导入文件主名，用于场景命名</param>
    /// <param name="worldFile">Worlds 目录下的文件名</param>
    /// <param name="world">导入后的体素世界，用于计算取景</param>
    /// <returns>新场景的相对路径；无法创建时返回 null</returns>
    private string? CreateSceneForImportedAsset(string baseName, string worldFile, VoxelWorld world, VoxDocument? animated)
    {
        if (_project is not { } project) return null;
        var voxelCount = world.OccupiedVoxelCount;
        var scenesDirectory = Path.Combine(project.AssetsPath, "Scenes");
        Directory.CreateDirectory(scenesDirectory);
        var fileName = UniqueAssetFileName(scenesDirectory, baseName, ".mvox");
        var sceneName = Path.GetFileNameWithoutExtension(fileName);
        SceneDocument scene;
        if (_sceneDocument is not null)
        {
            // 复制当前场景但去掉其中的体素对象：相机、灯光与环境保留，新场景仍然是干净的一份
            scene = SceneSerializer.LoadFromJson(SceneSerializer.ToJson(_sceneDocument));
            scene.Objects.RemoveAll(item =>
                item.Components.Any(component => SceneComponentTypes.IsVoxelModel(component)));
            scene.Name = sceneName;
        }
        else
        {
            scene = new SceneDocument { Name = sceneName };
        }

        var graph = new SceneGraph(scene);
        var imported = graph.Add(sceneName, transform: TransformComponent.FromGrid(GridTransform.Identity));
        imported.Components.Add(SceneComponentTypes.CreateVoxelModel(
            "Assets/Worlds/" + worldFile, voxelCount, "Empty", UiText.Get("MagicaVoxel 导入")));

        // 相机按导入模型的包围盒重新取景，避免沿用旧场景机位而看不到新模型
        var hasBounds = world.TryGetBounds(out var minimum, out var maximum);
        if (hasBounds)
        {
            // 单模型资产读取时以包围盒最小点重新定基，再叠加资产的原点偏移。
            // 相机必须对准场景实际加载的坐标，而不是导入前的 VOX 坐标。
            var assetOrigin = LargeWorldFormat.ReadMaterials(Path.Combine(project.AssetsPath, "Worlds", worldFile)).OriginOffset;
            var center = new OpenTK.Mathematics.Vector3(
                (float)(assetOrigin.X + (maximum.X - minimum.X) / 2.0),
                (float)(assetOrigin.Y + (maximum.Y - minimum.Y) / 2.0),
                (float)(assetOrigin.Z + (maximum.Z - minimum.Z) / 2.0));
            var diagonal = MathF.Max(16F, new OpenTK.Mathematics.Vector3(
                (float)(maximum.X - minimum.X + 1),
                (float)(maximum.Y - minimum.Y + 1),
                (float)(maximum.Z - minimum.Z + 1)).Length);
            var cameraObject = scene.Objects.FirstOrDefault(item =>
                item.Components.Any(component => SceneComponentTypes.IsCamera(component)));
            if (cameraObject is null)
            {
                cameraObject = graph.Add(UiText.Get("主相机"));
                cameraObject.Components.Add(SceneComponentTypes.CreateCamera());
            }

            // MVoxel 场景坐标里体素 X 轴是反向的，房间开口朝 +X；相机放在 -X 一侧才能看到室内
            var position = center + new OpenTK.Mathematics.Vector3(-0.9F, 0.7F, 0.9F) * (diagonal * 0.8F);
            WriteCameraTransform(cameraObject, position, center - position, OpenTK.Mathematics.Vector3.UnitY);
        }

        if (animated is not null)
        {
            // 所有快照共用首帧基点，否则每帧单独归零会抹掉平移动画。
            var clip = new AnimationClip
            {
                Name = sceneName, RootObjectId = imported.Id.ToString(),
                LengthFrames = animated.FrameIndices[^1] + 1
            };
            var basis = new GridTransform(hasBounds ? minimum : VoxelCoord64.Zero, OrthogonalRotation.Identity);
            foreach (var frame in animated.FrameIndices)
            {
                var sample = frame == 0 ? world : VoxFormat.Compose(animated, frame);
                var key = WriteVoxelSnapshot(sample, frame, true, basis);
                key.ObjectId = clip.RootObjectId;
                clip.Keyframes.Add(key);
            }
            var clipPath = NewClipPath(imported);
            SaveAnimationAsset(clipPath, clip);
            imported.Components.Add(SceneComponentTypes.CreateAnimation(new AnimationComponentData
            {
                ClipAsset = Path.GetRelativePath(project.RootPath, clipPath).Replace('\\', '/'),
                Loop = animated.Loop
            }));
        }
        SceneSerializer.Save(Path.Combine(scenesDirectory, fileName), scene);

        _activeSceneRelativePath = "Scenes/" + fileName;
        // 复用刚写出的世界，按资产加载规则重新定基，省去读盘、解压与解码。
        Dictionary<string, ProjectTemplateCatalog.TemplateWorldHandoff>? handoff = null;
        if (hasBounds && worldFile.EndsWith(".mvmodel", StringComparison.OrdinalIgnoreCase))
        {
            var assetPath = Path.GetFullPath(Path.Combine(project.AssetsPath, "Worlds", worldFile));
            handoff = new(StringComparer.OrdinalIgnoreCase) { [assetPath] = new(world, minimum) };
        }
        LoadWorldForProject(project, handoff: handoff);
        FrameCameraOnWorld();
        _sceneDocumentDirty = false;
        return _activeSceneRelativePath;
    }

    /// <summary>
    /// 把资产浏览器中的体素世界导出为 MagicaVoxel .vox 交换文件，写入 Assets/Exports
    /// </summary>
    /// <param name="relativePath">相对 Assets 的世界文件路径</param>
    private void ExportVoxAsset(string relativePath) => WriteVoxAsset(relativePath);

    private string[] WriteVoxAsset(string relativePath)
    {
        if (_project is not { } project)
        {
            SetStatus(UiText.Get("请先打开项目再导出 .vox"));
            return [];
        }
        if (relativePath.Length == 0)
        {
            SetStatus(UiText.Get("未选择可导出的体素数据"));
            return [];
        }

        var absolute = Path.GetFullPath(Path.Combine(project.AssetsPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(absolute))
        {
            SetStatus(UiText.Format($"体素数据文件不存在：{relativePath}"));
            return [];
        }

        try
        {
            var world = ReadVoxelAsset(absolute);
            var exportDirectory = Path.Combine(project.AssetsPath, "Exports");
            Directory.CreateDirectory(exportDirectory);
            var target = Path.Combine(exportDirectory, UniqueAssetFileName(exportDirectory,
                Path.GetFileNameWithoutExtension(absolute), ".vox"));
            // 带材质导出：读回资产内的材质元数据反向映射成 MATL，
            // 否则金属/镜面材质在导出后会被当成普通漫反射
            var materials = Path.GetExtension(absolute).ToLowerInvariant() is ".mvmodel" or ".mvworld"
                ? VoxMaterialExchange.BuildExportMaterials(LargeWorldFormat.ReadMaterials(absolute)) : [];
            var files = VoxFormat.WriteSceneFiles(target, [new VoxFormat.VoxScenePart(
                Path.GetFileNameWithoutExtension(absolute), world, VoxelCoord64.Zero)], materials);
            SetStatus(files.Count > 1
                ? UiText.Format($"已导出 {files.Count} 个 VOX 分区：{exportDirectory}")
                : UiText.Format($"已导出 .vox：Exports/{Path.GetFileName(files[0])}（{world.OccupiedVoxelCount:N0} 体素）"));
            return files.Select(file => "Exports/" + Path.GetFileName(file)).ToArray();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            SetStatus(UiText.Format($"导出 .vox 失败：{exception.Message}"));
            return [];
        }
    }

    /// <summary>
    /// 把资产浏览器中的体素世界导出为 Qubicle .qb 交换文件，写入 Assets/Exports
    /// </summary>
    /// <param name="relativePath">相对 Assets 的世界文件路径</param>
    private void ExportQubicleAsset(string relativePath)
    {
        if (_project is not { } project)
        {
            SetStatus(UiText.Get("请先打开项目再导出 .qb"));
            return;
        }
        if (relativePath.Length == 0)
        {
            SetStatus(UiText.Get("未选择可导出的体素数据"));
            return;
        }

        var absolute = Path.GetFullPath(Path.Combine(project.AssetsPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!File.Exists(absolute))
        {
            SetStatus(UiText.Format($"体素数据文件不存在：{relativePath}"));
            return;
        }

        try
        {
            var world = ReadVoxelAsset(absolute);
            var exportDirectory = Path.Combine(project.AssetsPath, "Exports");
            Directory.CreateDirectory(exportDirectory);
            var target = Path.Combine(exportDirectory, UniqueAssetFileName(exportDirectory,
                Path.GetFileNameWithoutExtension(absolute), ".qb"));
            QubicleFormat.Write(target, world);
            SetStatus(UiText.Format($"已导出 .qb：Exports/{Path.GetFileName(target)}（{world.OccupiedVoxelCount:N0} 体素）"));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
        {
            SetStatus(UiText.Format($"导出 .qb 失败：{exception.Message}"));
        }
    }

    /// <summary>
    /// 读取资产浏览器中的体素文件。外部交换格式与项目原生格式走各自解析器，
    /// 避免把 .vox 误当成 .mvmodel 读取。
    /// </summary>
    private static NativeVoxelDocument ReadNativeVoxelDocument(string path, VoxelCoord64 origin = default)
    {
        return LargeWorldFormat.ReadDocument(path, origin);
    }

    private static VoxelWorld ReadVoxelAsset(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".vox" => VoxFormat.Read(path),
            ".qb" => QubicleFormat.Read(path),
            ".schem" or ".nbt" => SchematicFormat.Read(path),
            ".mvmodel" or ".mvworld" => ReadNativeVoxelDocument(path).World,
            _ => throw new InvalidDataException(UiText.Format($"不支持读取的体素文件：{Path.GetExtension(path)}")),
        };
    }

    /// <summary>
    /// 导入和导出均不覆盖已有资产，重复名称自动增加序号。
    /// </summary>
    private static string UniqueAssetFileName(string directory, string baseName, string extension)
    {
        var safeBaseName = SanitizeFileName(baseName);
        var safeExtension = extension.StartsWith('.') ? extension : "." + extension;
        var candidate = safeBaseName + safeExtension;
        for (var index = 2; File.Exists(Path.Combine(directory, candidate)); index++)
            candidate = $"{safeBaseName}_{index}{safeExtension}";
        return candidate;
    }

    /// <summary>
    /// 维度下拉框的显示文本
    /// </summary>
    private static string DimensionLabel(string id, IReadOnlyList<MinecraftDimension> dimensions)
    {
        return dimensions.FirstOrDefault(item => item.Id == id)?.DisplayName ?? id;
    }
}

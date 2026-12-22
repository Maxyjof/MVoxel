using System.Text.Json;
using MVoxel.Core;
using MVoxel.Project;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Cli;

internal static partial class Program
{
    private static int RunOfflineScript(string folder, string script, string sceneAsset)
    {
        var project = ProjectLayout.Open(folder, ensureDirectories: false);
        var language = Path.GetExtension(script).ToLowerInvariant() switch
        {
            ".js" => "JavaScript", ".lua" => "Lua",
            _ => throw new ArgumentException("Expected a .js or .lua script")
        };
        var scenePath = Path.GetFullPath(sceneAsset, project.AssetsPath);
        if (!scenePath.StartsWith(project.AssetsPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || !scenePath.EndsWith(".mvox", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a scene under Assets, e.g. Scenes/Main.mvox");
        var source = File.ReadAllText(script);
        var scene = SceneSerializer.Load(scenePath);
        var count = scene.Objects.SelectMany(o => o.Components).Where(SceneComponentTypes.IsVoxelModel)
            .Sum(c => (long)SceneComponentTypes.ReadVoxelModel(c).VoxelCount);
        var result = OneShotScriptRunner.Execute(new OneShotScriptRequest(Path.GetFullPath(script),
            language, source, TimeSpan.FromSeconds(5), project.Manifest.Name, project.RootPath,
            scene.Objects.Count, count, 0, PluginManager.ListEnabled(project).Count));
        Console.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
        return result.Success ? 0 : 1;
    }

    // 逐部件编码为原生内嵌数据，不建立窗口、GPU 工作集、撤销历史或运行时合成世界。
    private static int BuildOfflineScene(string source, string destination)
    {
        var root = Path.GetFullPath(destination);
        if (File.Exists(root) || Directory.Exists(root)) throw new IOException($"Destination already exists: {root}");
        using var input = source == "-" ? Console.OpenStandardInput() : File.OpenRead(source);
        using var document = JsonDocument.Parse(input);
        var parts = document.RootElement.GetProperty("objects");
        if (parts.GetArrayLength() == 0) throw new InvalidDataException("Expected at least one object");
        var scene = new SceneDocument { Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(root)) };
        var graph = new SceneGraph(scene);
        var ids = new Dictionary<string, StableId>(StringComparer.Ordinal);
        long total = 0;
        foreach (var part in parts.EnumerateArray())
        {
            var name = part.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(name) || ids.ContainsKey(name))
                throw new InvalidDataException($"Missing or duplicate object name: {name}");
            StableId? parent = null;
            if (part.TryGetProperty("parent", out var parentName))
                parent = ids.TryGetValue(parentName.GetString() ?? "", out var id) ? id :
                    throw new InvalidDataException($"{name}: define the parent first");
            var pivot = part.TryGetProperty("pivot", out var point) ? ReadCellPoint(point) : VoxelCoord64.Zero;
            var item = graph.Add(name, parent, TransformComponent.FromGrid(new GridTransform(pivot, OrthogonalRotation.Identity)));
            ids.Add(name, item.Id);
            var world = new VoxelWorld();
            foreach (var cell in part.GetProperty("cells").EnumerateArray())
            {
                var at = ReadCellPoint(cell.GetProperty("at"));
                var rgba = cell.GetProperty("rgba");
                if (rgba.GetArrayLength() is not (3 or 4)) throw new InvalidDataException($"{name}: expected RGB or RGBA bytes");
                var value = new VoxelValue(new Rgba32(rgba[0].GetByte(), rgba[1].GetByte(), rgba[2].GetByte(),
                    rgba.GetArrayLength() == 4 ? rgba[3].GetByte() : (byte)255),
                    cell.TryGetProperty("slot", out var slot) ? slot.GetUInt16() : (ushort)0,
                    cell.TryGetProperty("flags", out var flags) ? flags.GetByte() : (byte)0);
                var end = cell.TryGetProperty("to", out var to) ? ReadCellPoint(to) : at;
                if (end.X < at.X || end.Y < at.Y || end.Z < at.Z)
                    throw new InvalidDataException($"{name}: box end must be >= start");
                for (var z = at.Z; ; z++)
                {
                    for (var y = at.Y; ; y++)
                    {
                        for (var x = at.X; ; x++)
                        {
                            world.Set(new VoxelCoord64(x, y, z), value);
                            if (x == end.X) break;
                        }
                        if (y == end.Y) break;
                    }
                    if (z == end.Z) break;
                }
            }
            item.Components.Add(SceneComponentTypes.CreateEmbeddedModel(world));
            total += world.OccupiedVoxelCount;
        }

        var project = ProjectLayout.Create(root, scene.Name);
        var path = Path.Combine(project.AssetsPath, ProjectLayout.DefaultScenePath);
        SceneSerializer.Save(path, scene);
        Console.WriteLine(JsonSerializer.Serialize(new { project = root, scene = path, objects = ids.Count, voxels = total }));
        return 0;
    }

    private static VoxelCoord64 ReadCellPoint(JsonElement point)
    {
        if (point.GetArrayLength() != 3) throw new InvalidDataException("Expected [x,y,z]");
        return new VoxelCoord64(point[0].GetInt64(), point[1].GetInt64(), point[2].GetInt64());
    }
}

using System.Text.Json;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private const int CellPageSize = 4096;

    private static EditorCommandEntry[] CellCommands()
    {
        var category = UiText.Get("体素");
        var commit = Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"));
        var min = Param("min", "integer[3]", false, UiText.Get("闭区间最小角 [x,y,z]，与 max 同时指定"));
        var max = Param("max", "integer[3]", false, UiText.Get("闭区间最大角 [x,y,z]，每轴不小于 min"));
        var limit = Param("limit", "integer", false, UiText.Get("返回明细上限 0–4096，不影响实际操作范围"));
        CommandParameter[] common =
        [
            Param("id", "string", false, UiText.Get("模型对象标识，优先使用")),
            Param("name", "string", false, UiText.Get("省略 id 时必须给出唯一的对象名称")),
            Param("space", "string", false, UiText.Get("world 世界格坐标（默认）或 local 模型局部格坐标")),
            Param("filter", "object", false, UiText.Get("按修改前的 occupied、rgba、materialSlot、flags 精确匹配，可组合")),
            Param("expectedVersion", "integer", false, UiText.Get("可选，模型内容版本与上次读取不符时拒绝操作"))
        ];
        CommandParameter[] query =
        [
            ..common, min, max,
            Param("points", "integer[3][]", false, UiText.Get("按输入顺序查询格坐标，不可与 min/max 同用")),
            Param("includeEmpty", "boolean", false, UiText.Get("是否包含空气格，点列默认包含，区域默认不含，全模型仅查询已占用格"))
        ];
        return
        [
            new("voxel.cells.create", category, UiText.Get("新建空模型"), UiText.Get("创建带体素模型组件的网格对象，提交后返回 id"),
            [
                Param("name", "string", true, UiText.Get("对象名称")),
                Param("parentId", "string", false, UiText.Get("父对象标识，缺省挂到场景根")),
                Param("position", "integer[3]", false, UiText.Get("模型原点的世界格坐标，默认 [0,0,0]")), commit
            ]),
            new("voxel.cells.read", category, UiText.Get("读取体素格"), UiText.Get("读取坐标、RGBA 字节、本地材质槽和标志位。省略范围时分页列出全模型已占用格"),
                [..query, Param("offset", "integer", false, UiText.Get("跳过的匹配格数，默认 0")), limit]),
            new("voxel.cells.stats", category, UiText.Get("体素格统计"), UiText.Get("统计匹配格的包围盒、占用、空气、透明和发光数量"), query),
            new("voxel.cells.write", category, UiText.Get("批量写入体素格"), UiText.Get("逐格修改，省略字段保留原值。新增格需提供 rgba 或 paletteIndex，重复坐标拒绝整批"),
            [
                ..common, Param("cells", "object[]", true, UiText.Get("每项含 at:[x,y,z]，可附 rgba:[r,g,b,a]、paletteIndex、materialSlot、flags 或单独 erase:true")),
                limit, commit
            ]),
            new("voxel.cells.fill", category, UiText.Get("填充体素区域"), UiText.Get("按闭区间统一写入、换色、改材质或擦除，最多 600000 格"),
            [
                ..common, min with { Required = true }, max with { Required = true },
                Param("value", "object", true, UiText.Get("可含 rgba 字节数组、paletteIndex、materialSlot 0–65535、flags 0–255 或单独 erase:true")),
                Param("hollow", "boolean", false, UiText.Get("仅修改长方体表面，默认 false")), limit, commit
            ])
        ];
    }

    private object ExecuteCellCommand(string id, JsonElement args) => RunOnUi(() =>
    {
        var scene = RequireScene();
        RequireProject();
        if (_projectOperation.IsRunning || _worldLoadFailed)
            throw new InvalidOperationException(UiText.Get("请先完成项目和体素数据加载"));
        if (id == "voxel.cells.create") return CreateCellModel(scene, args);
        string[] common = ["id", "name", "space", "filter", "expectedVersion"];
        string[] query = [..common, "points", "min", "max", "includeEmpty"];
        RequireAutomationArguments(args, id, id switch
        {
            "voxel.cells.read" => [..query, "offset", "limit"],
            "voxel.cells.stats" => query,
            "voxel.cells.write" => [..common, "cells", "limit", "commit"],
            "voxel.cells.fill" => [..common, "min", "max", "value", "hollow", "limit", "commit"],
            _ => throw new ArgumentException(id)
        });

        if (!args.TryGetProperty("id", out _))
        {
            var name = CellString(args, "name");
            if (scene.Objects.Count(o => o.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        }
        else CellString(args, "id");
        var target = RequireObject(args);
        var model = target.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
        if (model is null && GetGeneratedVoxelComponent(target) is null)
            throw new InvalidOperationException(UiText.Get("对象没有体素来源"));
        if (!_objectVoxels.TryGetWorld(target.Id, out var world))
            throw new InvalidOperationException(UiText.Get("当前对象的体素数据尚未加载"));

        var local = CellString(args, "space", "world") switch
        {
            "world" => false, "local" when target.Transform.Mode == TransformMode.Grid => true,
            _ => throw new ArgumentException(UiText.Get("space 必须是 world 或网格对象的 local"))
        };
        if (args.TryGetProperty("expectedVersion", out var expected) &&
            CellInteger(expected, "expectedVersion", int.MinValue, int.MaxValue) != world.ContentVersion)
            throw new InvalidOperationException(UiText.Get("模型内容版本已变化，请重新读取后再编辑"));

        var grid = local ? target.Transform.Grid : GridTransform.Identity;
        if (!grid.Rotation.IsValid) throw new InvalidOperationException(UiText.Get("格旋转无效"));
        var filter = ParseCellFilter(args);
        if (id is "voxel.cells.read" or "voxel.cells.stats")
            return QueryModelCells(args, target, world, local, grid, filter, id == "voxel.cells.stats");

        if (model is not { Enabled: true } || target.Locked || !scene.IsLayerVisible(target.LayerIndex) ||
            !IsSceneObjectAncestorsVisible(target, scene.Objects.ToDictionary(o => o.Id)))
            throw new InvalidOperationException(UiText.Get("请解锁并显示编辑目标和图层，启用模型组件后再编辑"));
        return WriteModelCells(args, target, world, local, grid, filter, id == "voxel.cells.fill");
    });

    private void EnsureCellCommitReady()
    {
        if (_historyConfirmation is not null || _liveBrush is not null || _leftStrokeErase is not null ||
            _toolDragAnchor is not null || _pulling || _sceneGizmoDragging || _pendingFloodCells is not null ||
            _sceneMouseCaptured || _historyReplaying || _historyCommitting)
            throw new InvalidOperationException(UiText.Get("请先结束当前编辑或处理撤销确认"));
    }

    private object CreateCellModel(SceneDocument scene, JsonElement args)
    {
        RequireAutomationArguments(args, "voxel.cells.create", "name", "position", "parentId", "commit");
        var name = CellString(args, "name");
        var position = args.TryGetProperty("position", out var value) ? CellPoint(value) : VoxelCoord64.Zero;
        StableId? parentId = null;
        if (args.TryGetProperty("parentId", out _))
        {
            if (!StableId.TryParse(CellString(args, "parentId"), out var parent) || !scene.Objects.Any(o => o.Id == parent))
                throw new ArgumentException(UiText.Get("父对象不存在"));
            parentId = parent;
        }
        var commit = CellBoolean(args, "commit");
        SceneObject? created = null;
        if (commit)
        {
            EnsureCellCommitReady();
            BeginEditorHistory();
            using (_historyFiles.Activate())
            {
                var first = GetVoxelWorldObject() is null;
                created = new SceneGraph(scene).Add(name, parentId,
                    TransformComponent.FromGrid(new GridTransform(position, OrthogonalRotation.Identity)));
                created.Components.Add(SceneComponentTypes.CreateVoxelModel(string.Empty, 0, UiText.Get("手动创建"), name));
                _objectVoxels.GetOrCreate(created.Id);
                if (!first) _layerOwnership[created.Id] = [];
                InvalidateComposedWorldCache();
                MarkSceneDocumentDirty();
            }
            EndEditorHistory(force: true);
        }
        return new { id = created?.Id.ToString(), name, parentId = parentId?.ToString(), position = CellArray(position), commit };
    }

    private static string CellString(JsonElement args, string key, string? fallback = null)
    {
        if (!args.TryGetProperty(key, out _) && fallback is not null) return fallback;
        var value = ReadString(args, key);
        return !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException($"{key}: string");
    }

    private static bool CellBoolean(JsonElement args, string key, bool fallback = false) =>
        !args.TryGetProperty(key, out _) ? fallback : ReadBoolean(args, key) ?? throw new ArgumentException($"{key}: boolean");

    private static int CellInteger(JsonElement value, string key, int min, int max) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max
            ? n : throw new ArgumentException($"{key}: {min}..{max}");

    private static int CellLimit(JsonElement args, int fallback) => args.TryGetProperty("limit", out var limit)
        ? CellInteger(limit, "limit", 0, CellPageSize) : fallback;

    private static VoxelCoord64 CellPoint(JsonElement p)
    {
        static long Axis(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n)
            ? n : throw new ArgumentException(UiText.Get("格坐标必须是 64 位整数"));
        if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() != 3)
            throw new ArgumentException(UiText.Get("格坐标必须为 [x,y,z]"));
        return new(Axis(p[0]), Axis(p[1]), Axis(p[2]));
    }

    private static long[] CellArray(VoxelCoord64 p) => [p.X, p.Y, p.Z];

    // 先用更宽的整数完成旋转、平移，再检查输出。避免负坐标取反溢出或大坐标经浮点损失精度。
    private static VoxelCoord64 MapCell(VoxelCoord64 p, GridTransform grid, bool inverse)
    {
        if (grid == GridTransform.Identity) return p;
        var r = inverse ? grid.Rotation.Inverse() : grid.Rotation;
        var d = inverse ? grid.Position : VoxelCoord64.Zero;
        var t = inverse ? VoxelCoord64.Zero : grid.Position;
        Int128 x = (Int128)p.X - d.X, y = (Int128)p.Y - d.Y, z = (Int128)p.Z - d.Z;
        long Axis(int row, long offset)
        {
            var n = x * r[row, 0] + y * r[row, 1] + z * r[row, 2] + offset;
            if (n < long.MinValue || n > long.MaxValue)
                throw new ArgumentException(UiText.Get("坐标转换超出 64 位整数范围"));
            return (long)n;
        }
        return new(Axis(0, t.X), Axis(1, t.Y), Axis(2, t.Z));
    }

    private readonly record struct CellBox(VoxelCoord64 Min, VoxelCoord64 Max)
    {
        internal bool Contains(VoxelCoord64 p) =>
            p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y && p.Z >= Min.Z && p.Z <= Max.Z;

        internal bool Fits(long limit)
        {
            var dx = (Int128)Max.X - Min.X + 1;
            var dy = (Int128)Max.Y - Min.Y + 1;
            var dz = (Int128)Max.Z - Min.Z + 1;
            // 逐轴除去预算，避免极大世界坐标的跨度乘积溢出。
            return dx <= limit && dy <= limit / dx && dz <= limit / dx / dy;
        }

        internal IEnumerable<VoxelCoord64> Enumerate(bool hollow)
        {
            if (!Fits(ProceduralVoxelBudget)) throw new ArgumentException(DragBudgetMessage());
            for (var z = 0; z <= Max.Z - Min.Z; z++)
            for (var y = 0; y <= Max.Y - Min.Y; y++)
            for (var x = 0; x <= Max.X - Min.X; x++)
            {
                var p = new VoxelCoord64(Min.X + x, Min.Y + y, Min.Z + z);
                if (!hollow || p.X == Min.X || p.X == Max.X || p.Y == Min.Y || p.Y == Max.Y || p.Z == Min.Z || p.Z == Max.Z)
                    yield return p;
            }
        }
    }

    private static CellBox ReadCellBox(JsonElement args)
    {
        if (!args.TryGetProperty("min", out var a) || !args.TryGetProperty("max", out var b))
            throw new ArgumentException(UiText.Get("请同时提供 min 和 max"));
        var box = new CellBox(CellPoint(a), CellPoint(b));
        if (!box.Contains(box.Min)) throw new ArgumentException(UiText.Get("每一轴的 min 必须不大于 max"));
        return box;
    }

    private static Rgba32 CellColor(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is not (3 or 4))
            throw new ArgumentException("rgba: [r,g,b] / [r,g,b,a]");
        byte Channel(int i) => (byte)CellInteger(value[i], "rgba", 0, 255);
        return new(Channel(0), Channel(1), Channel(2), value.GetArrayLength() == 4 ? Channel(3) : byte.MaxValue);
    }

    private readonly record struct CellFilter(bool? Occupied, Rgba32? Color, int? Slot, int? Flags)
    {
        internal bool Matches(VoxelValue value) =>
            (Occupied is null || Occupied == !value.IsEmpty) && (Color is null || Color == value.Color) &&
            (Slot is null || Slot == value.MaterialSlot) && (Flags is null || Flags == value.Flags);
    }

    private static CellFilter ParseCellFilter(JsonElement args)
    {
        if (!args.TryGetProperty("filter", out var f)) return default;
        RequireAutomationArguments(f, "filter", "occupied", "rgba", "materialSlot", "flags");
        return new(f.TryGetProperty("occupied", out _) ? CellBoolean(f, "occupied") : null,
            f.TryGetProperty("rgba", out var rgba) ? CellColor(rgba) : null,
            f.TryGetProperty("materialSlot", out var slot) ? CellInteger(slot, "materialSlot", 0, ushort.MaxValue) : null,
            f.TryGetProperty("flags", out var flags) ? CellInteger(flags, "flags", 0, byte.MaxValue) : null);
    }

    private static int[] CellChannels(Rgba32 color) => [color.R, color.G, color.B, color.A];

    private static object QueryModelCells(JsonElement args, SceneObject target, VoxelWorld world,
        bool local, GridTransform grid, CellFilter filter, bool stats)
    {
        var hasPoints = args.TryGetProperty("points", out var points);
        var hasBox = args.TryGetProperty("min", out _) || args.TryGetProperty("max", out _);
        var includeEmpty = CellBoolean(args, "includeEmpty", hasPoints);
        if ((hasPoints && hasBox) || (includeEmpty && !hasPoints && !hasBox))
            throw new ArgumentException(UiText.Get("请在点列和区域中选择一种，查询空气格必须指定范围"));
        var box = hasBox ? ReadCellBox(args) : default;
        var limit = stats ? 0 : CellLimit(args, 512);
        var offset = args.TryGetProperty("offset", out var skip) ? CellInteger(skip, "offset", 0, int.MaxValue) : 0;
        var cells = new List<object>(limit);
        long matched = 0, occupied = 0, translucent = 0, emissive = 0;
        var min = new VoxelCoord64(long.MaxValue, long.MaxValue, long.MaxValue);
        var max = new VoxelCoord64(long.MinValue, long.MinValue, long.MinValue);

        void Visit(VoxelCoord64 p, VoxelValue value)
        {
            if ((!includeEmpty && value.IsEmpty) || !filter.Matches(value)) return;
            if (matched >= offset && cells.Count < limit)
                cells.Add(new { at = CellArray(p), occupied = !value.IsEmpty, rgba = CellChannels(value.Color),
                    materialSlot = value.MaterialSlot, flags = value.Flags });
            matched++;
            if (!value.IsEmpty) occupied++;
            if (VoxelFlags.Has(value.Flags, VoxelFlags.Translucent)) translucent++;
            if (VoxelFlags.Has(value.Flags, VoxelFlags.Emissive)) emissive++;
            min = new(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
            max = new(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
        }

        void Probe(VoxelCoord64 p)
        {
            world.TryGet(MapCell(p, grid, false), out var value);
            Visit(p, value);
        }

        if (hasPoints)
        {
            if (points.ValueKind != JsonValueKind.Array || points.GetArrayLength() > ProceduralVoxelBudget)
                throw new ArgumentException($"points: [x,y,z][] (0..{ProceduralVoxelBudget})");
            foreach (var p in points.EnumerateArray()) Probe(CellPoint(p));
        }
        else if (includeEmpty || (hasBox && box.Fits(Math.Min(ProceduralVoxelBudget, world.OccupiedVoxelCount))))
        {
            foreach (var p in box.Enumerate(false)) Probe(p);
        }
        else
        {
            foreach (var (coordinate, value) in world.EnumerateOccupied())
            {
                var p = MapCell(coordinate, grid, true);
                if (!hasBox || box.Contains(p)) Visit(p, value);
            }
        }

        return new
        {
            id = target.Id.ToString(), name = target.Name, space = local ? "local" : "world", version = world.ContentVersion,
            matched, occupied, empty = matched - occupied, translucent, emissive,
            min = matched == 0 ? null : CellArray(min), max = matched == 0 ? null : CellArray(max),
            offset, returned = cells.Count, nextOffset = cells.Count > 0 && offset + (long)cells.Count < matched
                ? offset + (long)cells.Count : (long?)null, cells
        };
    }

    private readonly record struct CellPatch(bool Erase, Rgba32? Color, ushort? Slot, byte? Flags)
    {
        internal VoxelValue Apply(VoxelValue old)
        {
            if (Erase) return default;
            if (old.IsEmpty && Color is null)
                throw new ArgumentException(UiText.Get("新增格需提供 rgba 或 paletteIndex，仅修改已有体素请用 filter.occupied=true"));
            var value = new VoxelValue(Color ?? old.Color, Slot ?? old.MaterialSlot, Flags ?? old.Flags);
            if (value.IsEmpty)
                throw new ArgumentException(UiText.Get("该值会成为空气格，擦除请明确指定 erase:true"));
            return value;
        }
    }

    private CellPatch ParseCellPatch(JsonElement item, bool withPoint)
    {
        if (withPoint) RequireAutomationArguments(item, "cells", "at", "rgba", "paletteIndex", "materialSlot", "flags", "erase");
        else RequireAutomationArguments(item, "value", "rgba", "paletteIndex", "materialSlot", "flags", "erase");
        var erase = CellBoolean(item, "erase");
        Rgba32? color = item.TryGetProperty("rgba", out var rgba) ? CellColor(rgba) : null;
        if (item.TryGetProperty("paletteIndex", out var index))
        {
            if (color.HasValue) throw new ArgumentException(UiText.Get("rgba 和 paletteIndex 只能指定一种"));
            color = _palette[CellInteger(index, "paletteIndex", 0, _palette.Length - 1)];
        }
        ushort? slot = item.TryGetProperty("materialSlot", out var s) ? (ushort)CellInteger(s, "materialSlot", 0, ushort.MaxValue) : null;
        byte? flags = item.TryGetProperty("flags", out var f) ? (byte)CellInteger(f, "flags", 0, byte.MaxValue) : null;
        if (erase == (color.HasValue || slot.HasValue || flags.HasValue))
            throw new ArgumentException(UiText.Get("请指定待写入字段或单独指定 erase:true"));
        return new(erase, color, slot, flags);
    }

    private object WriteModelCells(JsonElement args, SceneObject target, VoxelWorld world,
        bool local, GridTransform grid, CellFilter filter, bool fill)
    {
        var commit = CellBoolean(args, "commit");
        if (commit) EnsureCellCommitReady();
        var limit = CellLimit(args, 32);
        var details = new List<object>(limit);
        var changes = new List<(VoxelCoord64, VoxelValue)>();
        var version = world.ContentVersion;
        int examined = 0, matched = 0, added = 0, erased = 0;
        static object Describe(VoxelValue v) => new { occupied = !v.IsEmpty, rgba = CellChannels(v.Color),
            materialSlot = v.MaterialSlot, flags = v.Flags };

        void Stage(VoxelCoord64 p, CellPatch patch)
        {
            examined++;
            var coordinate = MapCell(p, grid, false);
            world.TryGet(coordinate, out var before);
            if (!filter.Matches(before)) return;
            matched++;
            var after = patch.Apply(before);
            if (before == after) return;
            if (before.IsEmpty) added++;
            if (after.IsEmpty) erased++;
            changes.Add((coordinate, after));
            if (details.Count < limit)
                details.Add(new { at = CellArray(p), before = Describe(before), after = Describe(after) });
        }

        // 先验证并计算整个请求的差异，绝不边解析边写入或因响应分页截断提交。
        if (fill)
        {
            if (!args.TryGetProperty("value", out var value)) throw new ArgumentException("value: object");
            var patch = ParseCellPatch(value, false);
            var hollow = CellBoolean(args, "hollow");
            foreach (var p in ReadCellBox(args).Enumerate(hollow)) Stage(p, patch);
        }
        else
        {
            if (!args.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array ||
                cells.GetArrayLength() is < 1 or > ProceduralVoxelBudget)
                throw new ArgumentException($"cells: object[] (1..{ProceduralVoxelBudget})");
            var seen = new HashSet<VoxelCoord64>();
            foreach (var item in cells.EnumerateArray())
            {
                var patch = ParseCellPatch(item, true);
                if (!item.TryGetProperty("at", out var at)) throw new ArgumentException("at: [x,y,z]");
                var p = CellPoint(at);
                if (!seen.Add(p)) throw new ArgumentException(UiText.Get("cells 中存在重复坐标"));
                Stage(p, patch);
            }
        }

        if (commit && changes.Count != 0)
        {
            BeginEditorHistory();
            using (_historyFiles.Activate())
            {
                if (ApplyModelChanges(target, UiText.Get("批量写入体素格"), changes) != changes.Count)
                    throw new InvalidOperationException(UiText.Get("写入体素格失败"));
            }
            EndEditorHistory(force: true);
        }
        return new
        {
            id = target.Id.ToString(), name = target.Name, space = local ? "local" : "world",
            commit, beforeVersion = version, version = world.ContentVersion, examined, matched, changed = changes.Count,
            added, erased, updated = changes.Count - added - erased, truncated = details.Count < changes.Count, details
        };
    }
}

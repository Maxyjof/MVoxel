using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 只收藏动作和参考枢轴，不持有场景对象、体素数据、材质或原工程路径。
    private sealed record ActionJoint(StableId Id, StableId? Parent, string Name, VoxelCoord64? Grid);
    private sealed record LibraryAction(int Version, ActionJoint[] Joints, AnimationClip Clip);
    private const string ActionSuffix = ".mvaction.json";
    private string _libraryName = "", _libraryQuery = "", _libraryChoice = "", _libraryError = "";
    private string[] _libraryAssets = [];
    private ActionPlan? _libraryPreview;
    private bool _libraryScale = true, _libraryHuman = true;

    private static string ActionRole(string name, string prefix)
    {
        var local = name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : name;
        var normalized = string.Concat(local.Where(char.IsLetterOrDigit));
        foreach (var role in HumanRig.Roles)
            if (normalized == role.Label || normalized.Equals(role.Key, StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals(role.Alias, StringComparison.OrdinalIgnoreCase)) return "role/" + role.Key;
        return "name/" + name;
    }

    private string ActionDirectory()
    {
        var directory = Path.Combine(RequireProject().AssetsPath, "Actions");
        if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException(UiText.Get("动作库只读取项目内的普通文件。"));
        return directory;
    }

    private string ActionFile(string asset)
    {
        if (asset.EndsWith(ActionSuffix, StringComparison.OrdinalIgnoreCase)) asset = asset[..^ActionSuffix.Length];
        if (string.IsNullOrWhiteSpace(asset) || asset != asset.Trim() || asset.EndsWith('.') ||
            asset.IndexOfAny(Path.GetInvalidFileNameChars()) != -1)
            throw new ArgumentException(UiText.Get("动作名称不能包含路径或无效文件名字符。"));
        var path = Path.Combine(ActionDirectory(), asset + ActionSuffix);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException(UiText.Get("动作库只读取项目内的普通文件。"));
        return path;
    }

    private string[] ListActions()
    {
        var directory = ActionDirectory();
        return !Directory.Exists(directory) ? [] :
            Directory.EnumerateFiles(directory, "*" + ActionSuffix, new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false
            }).Select(path => Path.GetFileName(path)[..^ActionSuffix.Length]).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private string StoreAction(SceneObject root, AnimationComponentData animation, string asset)
    {
        var path = ActionFile(asset);
        if (Path.Exists(path) || Path.Exists(path + ".meta"))
            throw new IOException(UiText.Format($"动画片段已存在：{asset}"));
        var clip = LoadAnimationClip(animation.ClipAsset) ?? throw new InvalidOperationException(UiText.Get("请选择动画片段"));
        if (clip.Keyframes.Any(k => k.Parameter == "VoxelData"))
            throw new InvalidOperationException(UiText.Get("含体素快照的片段暂不支持复用。"));
        if (clip.Keyframes.Count == 0 && clip.IkContacts.Count == 0)
            throw new InvalidOperationException(UiText.Get("动画片段内容为空"));
        var joints = EnumerateAnimationObjects(root).Select(o => new ActionJoint(o.Id, o == root ? null : o.ParentId,
            o.Name, o.Transform.Mode == TransformMode.Grid ? o.Transform.Grid.Position : null)).ToArray();
        var json = JsonSerializer.Serialize(new LibraryAction(1, joints, clip), AnimationJsonOptions);
        CreateActionAsset(path, json);
        return Path.GetFileName(path)[..^ActionSuffix.Length];
    }

    private ActionPlan PlanLibraryAction(string asset, SceneObject target, string? path, bool scale, bool human)
    {
        using var stream = File.OpenRead(ActionFile(asset));
        var data = JsonSerializer.Deserialize<LibraryAction>(stream, AnimationJsonOptions);
        static InvalidDataException Invalid() => new(UiText.Get("动作文件版本、关节层级或片段无效。"));
        if (data is not { Version: 1, Clip: not null, Joints.Length: > 0 }) throw Invalid();
        var ids = new HashSet<StableId>();
        var nodes = new SceneObject[data.Joints.Length];
        for (int i = 0; i < nodes.Length; i++)
        {
            var joint = data.Joints[i];
            if (joint is null || joint.Name is null || joint.Id == StableId.Empty ||
                (i == 0 ? joint.Parent.HasValue : joint.Parent is not { } parent || !ids.Contains(parent)) ||
                !ids.Add(joint.Id)) throw Invalid();
            nodes[i] = new SceneObject
            {
                Id = joint.Id, Name = joint.Name, ParentId = joint.Parent, Components = [],
                Transform = joint.Grid is { } pos
                    ? TransformComponent.FromGrid(new(pos, OrthogonalRotation.Identity))
                    : TransformComponent.FromFree(FreeTransform.Identity)
            };
        }
        data.Clip.Normalize();
        return MapAction(nodes, data.Clip, target, path, scale, human);
    }

    private object ExecuteActionLibrary(JsonElement args) => RunOnUi(() =>
    {
        var op = CellString(args, "op");
        if (op == "list")
        {
            RequireAutomationArguments(args, "clip.library", "op", "commandId");
            var assets = ListActions();
            return new { assets, count = assets.Length };
        }
        var asset = CellString(args, "asset");
        if (op == "save")
        {
            RequireAutomationArguments(args, "clip.library", "op", "commandId", "id", "name", "asset");
            if (args.TryGetProperty("id", out _)) CellString(args, "id");
            else
            {
                var name = CellString(args, "name");
                if (RequireScene().Objects.Count(o => o.Name == name) > 1)
                    throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
            }
            var root = RequireObject(args);
            var component = root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation)
                ?? throw new ArgumentException(UiText.Get("请选择带动画组件的对象"));
            CommitClipCommand(() => asset = StoreAction(root, SceneComponentTypes.ReadAnimation(component), asset));
            return new { asset, path = "Assets/Actions/" + asset + ActionSuffix };
        }
        if (op != "apply") throw new ArgumentException("op");
        RequireAutomationArguments(args, "clip.library", "op", "commandId", "asset", "targetId", "path", "scaleBones",
            "humanoid", "preview", "bind");
        if (!StableId.TryParse(CellString(args, "targetId"), out var id)) throw new ArgumentException("targetId");
        var target = RequireScene().Objects.FirstOrDefault(o => o.Id == id) ?? throw new ArgumentException("targetId");
        var scaleBones = CellBoolean(args, "scaleBones", true);
        var humanoid = CellBoolean(args, "humanoid", true);
        var preview = CellBoolean(args, "preview", true);
        var bind = CellBoolean(args, "bind");
        var output = args.TryGetProperty("path", out _) ? CellString(args, "path") : null;
        var plan = PlanLibraryAction(asset, target, output, scaleBones, humanoid);
        if (!preview) CommitClipCommand(() => SaveActionCopy(plan, target, bind));
        return new { preview, scaleBones, humanoid, contacts = plan.Copy.IkContacts.Count, links = plan.Copy.DynamicsLinks?.Count ?? 0,
            bound = !preview && bind, path = plan.Asset, plan.PreviousAsset, plan.Mapping, keyCount = plan.Copy.Keyframes.Count };
    });

    private void DrawActionLibrary(SceneObject root, AnimationComponentData? animation)
    {
        if (ClipButton(UiText.Get("动作库"))) ImGui.OpenPopup("##actionLibrary");
        var font = ImGui.GetFontSize();
        var maxSize = ImGui.GetIO().DisplaySize * .85f;
        ImGui.SetNextWindowSizeConstraints(Vector2.Zero, maxSize);
        if (!ImGui.BeginPopup("##actionLibrary"))
        {
            _libraryPreview = null;
            return;
        }
        try
        {
            var width = Math.Min(font * 24, maxSize.X * .65f);
            if (ImGui.IsWindowAppearing())
            {
                _libraryChoice = _libraryQuery = _libraryError = "";
                _libraryPreview = null;
                _libraryName = animation == null ? "" : Path.GetFileName(animation.ClipAsset);
                if (_libraryName.EndsWith(ClipExtension, StringComparison.OrdinalIgnoreCase))
                    _libraryName = _libraryName[..^ClipExtension.Length];
                _libraryAssets = [];
                _libraryAssets = ListActions();
            }
            ImGui.TextUnformatted(UiText.Get("目标根对象") + " · " + root.Name);
            if (animation != null && !string.IsNullOrWhiteSpace(animation.ClipAsset))
            {
                ImGui.SetNextItemWidth(width);
                ImGui.InputTextWithHint("##actionName", UiText.Get("动作名称"), ref _libraryName, 256);
                if (ClipButton(UiText.Get("收藏当前片段")))
                {
                    _libraryChoice = StoreAction(root, animation, _libraryName);
                    _libraryQuery = _libraryError = "";
                    _libraryPreview = null;
                    _libraryAssets = ListActions();
                    SetStatus("Assets/Actions/" + _libraryChoice + ActionSuffix);
                }
            }
            ImGui.SetNextItemWidth(width);
            ImGui.InputTextWithHint("##filterActions", UiText.Get("搜索动作"), ref _libraryQuery, 256);
            if (ClipButton(UiText.Get("刷新")))
            {
                _libraryPreview = null;
                _libraryChoice = _libraryError = "";
                _libraryAssets = ListActions();
            }
            if (_libraryAssets.Length == 0) ImGui.TextDisabled(UiText.Get("先收藏片段，或将动作文件放入 Assets/Actions。"));
            else
            {
                ImGui.BeginChild("##libraryList", new Vector2(Math.Min(font * 36, maxSize.X * .9f),
                    Math.Min(maxSize.Y * .27f, Math.Min(6, _libraryAssets.Length) * ImGui.GetFrameHeightWithSpacing() + font)),
                    ImGuiChildFlags.Borders);
                try
                {
                    foreach (var item in _libraryAssets)
                    {
                        if (!item.Contains(_libraryQuery, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!ImGui.Selectable(item, item == _libraryChoice)) continue;
                        _libraryChoice = item;
                        _libraryError = "";
                        _libraryPreview = null;
                    }
                }
                finally { ImGui.EndChild(); }
            }
            if (_libraryChoice.Length > 0 && _libraryChoice.Contains(_libraryQuery, StringComparison.OrdinalIgnoreCase))
            {
                ImGui.TextUnformatted(_libraryChoice);
                if (ImGui.Checkbox(UiText.Get("按骨长缩放位移"), ref _libraryScale) |
                    ImGui.Checkbox(UiText.Get("按人体部位匹配"), ref _libraryHuman))
                {
                    _libraryError = "";
                    _libraryPreview = null;
                }
                if (_libraryError.Length == 0)
                {
                    var plan = _libraryPreview ??= PlanLibraryAction(_libraryChoice, root, null, _libraryScale, _libraryHuman);
                    ImGui.TextUnformatted($"{plan.Copy.FrameRate} fps · {plan.Copy.LengthFrames} f · {plan.Copy.Keyframes.Count} " + UiText.Get("关键帧"));
                    ImGui.BeginChild("##libraryMap", new Vector2(0, maxSize.Y * .2f), ImGuiChildFlags.Borders);
                    try
                    {
                        foreach (var row in plan.Mapping)
                            ImGui.TextWrapped($"{row.SourcePath} → {row.TargetPath} × {row.Keys}  ({row.LengthRatio:P0})");
                    }
                    finally { ImGui.EndChild(); }
                    ImGui.TextWrapped(plan.Asset);
                    if (plan.PreviousAsset.Length > 0)
                        ImGui.TextWrapped(UiText.Get("绑定后替换当前引用，保留原文件") + " · " + plan.PreviousAsset);
                    bool bind = ImGui.Button(UiText.Get("生成并绑定到目标"));
                    if (bind || ClipButton(UiText.Get("仅生成新片段")))
                    {
                        var current = PlanLibraryAction(_libraryChoice, root, plan.Asset, _libraryScale, _libraryHuman);
                        if (!current.Mapping.SequenceEqual(plan.Mapping) || current.PreviousAsset != plan.PreviousAsset ||
                            JsonSerializer.Serialize(current.Copy) != JsonSerializer.Serialize(plan.Copy))
                            throw new InvalidOperationException(UiText.Get("映射已变化，请重新核对。"));
                        SaveActionCopy(current, root, bind);
                        SetStatus(UiText.Format($"动画片段：{plan.Asset}"));
                        ImGui.CloseCurrentPopup();
                    }
                }
            }
        }
        catch (Exception ex) when (AnimationEditError(ex)) { _libraryError = ex.Message; }
        finally
        {
            if (_libraryError.Length > 0) ImGui.TextWrapped(_libraryError);
            ImGui.EndPopup();
        }
    }
}

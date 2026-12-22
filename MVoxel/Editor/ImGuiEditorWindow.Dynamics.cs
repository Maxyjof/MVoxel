using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private const int MaxDynamicParts = 64;
    private sealed record SpringPreset(string Id, string Label, int Stiffness, int Damping, int Gravity, int Wind);
    private static readonly SpringPreset[] SpringPresets =
    [
        new("default", "通用摆动", 14, 3, 90, 55),
        new("hair", "轻柔发束", 22, 7, 65, 70),
        new("ponytail", "束紧马尾", 55, 5, 150, 35),
        new("ribbon", "飘带发饰", 6, 4, 40, 110)
    ];
    private int _springFrames = 60, _springForce = 14, _springDrag = 3, _springGravity = 90, _springWind = 55;
    private bool _springGround, _springSurface;
    private int _springFloor, _springRadius;
    private StableId? _springOwner, _springCollider;

    private static EditorCommandEntry[] DynamicsCommands() =>
    [
        new("rig.dynamics", UiText.Get("动画片段"), UiText.Get("物理骨骼"),
            UiText.Get("从链根烘焙弹簧摆动，默认仅预览。"),
            [..TargetIdOrName, Param("frames", "integer", false, "1–600"),
                Param("preset", "string", false, "default|hair|ponytail|ribbon"),
                Param("collision", "string", false, "box|surface"),
                Param("segmentRadius", "integer", false, UiText.Get("0 只检查关节。1–4 格让整段避开身体和地面。")),
                Param("stiffness", "integer", false, "0–300"), Param("damping", "integer", false, "0–60"),
                Param("gravity", "integer", false, "0–500"), Param("wind", "integer", false, "-500–500"),
                Param("floor", "integer", false, UiText.Get("地面高度")),
                Param("colliderId", "string", false, UiText.Get("身体碰撞模型标识")),
                Param("colliderName", "string", false, UiText.Get("身体碰撞模型名称")),
                Param("path", "string", false, UiText.Get("项目 Assets 内的 .mvanim.json 路径")),
                Param("bind", "boolean", false, UiText.Get("生成并绑定到目标")),
                Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))])
    ];

    private object ExecuteDynamics(JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "rig.dynamics", "name", "id", "commandId", "frames", "stiffness",
            "damping", "gravity", "wind", "floor", "path", "bind", "commit", "colliderId", "colliderName",
            "preset", "collision", "segmentRadius");
        if (!args.TryGetProperty("id", out _))
        {
            var name = CellString(args, "name");
            if (RequireScene().Objects.Count(o => o.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        }
        else CellString(args, "id");
        int Number(string key, int fallback) => !args.TryGetProperty(key, out var value) ? fallback :
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : throw new ArgumentException(key);
        var commit = CellBoolean(args, "commit");
        var bind = CellBoolean(args, "bind", true);
        var root = RequireObject(args);
        SceneObject? collider = null;
        if (args.TryGetProperty("colliderId", out _))
        {
            if (args.TryGetProperty("colliderName", out _)) throw new ArgumentException("colliderName");
            collider = FindSceneObject(CellString(args, "colliderId"), null) ?? throw new ArgumentException("colliderId");
        }
        else if (args.TryGetProperty("colliderName", out _))
        {
            var name = CellString(args, "colliderName");
            if (RequireScene().Objects.Count(o => o.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
            collider = FindSceneObject(id: null, name: name) ?? throw new ArgumentException("colliderName");
        }
        var presetId = args.TryGetProperty("preset", out _) ? CellString(args, "preset") : "default";
        var preset = SpringPresets.FirstOrDefault(p => p.Id == presetId) ?? throw new ArgumentException("preset");
        var collision = args.TryGetProperty("collision", out _) ? CellString(args, "collision") : "box";
        if (collision is not ("box" or "surface")) throw new ArgumentException("collision");
        if (collision == "surface" && collider is null)
            throw new ArgumentException(UiText.Get("体素表面碰撞需要指定身体碰撞模型。"));
        int stiffness = Number("stiffness", preset.Stiffness), damping = Number("damping", preset.Damping);
        int gravity = Number("gravity", preset.Gravity), wind = Number("wind", preset.Wind);
        int segmentRadius = Number("segmentRadius", 0);
        var plan = PlanDynamics(root, Number("frames", 60), stiffness, damping, gravity, wind,
            args.TryGetProperty("floor", out _) ? Number("floor", 0) : null,
            args.TryGetProperty("path", out _) ? CellString(args, "path") : null, collider, collision == "surface",
            segmentRadius, out var body);
        if (commit) CommitClipCommand(() => SaveActionCopy(plan, root, bind));
        var clip = plan.Copy;
        return new { commit, bound = commit && bind, path = plan.Asset, plan.PreviousAsset,
            clip.FrameRate, clip.LengthFrames, links = clip.DynamicsLinks, keyCount = clip.Keyframes.Count,
            lastTip = clip.Keyframes[^1].GridPosition, colliderId = collider?.Id.ToString(),
            preset = preset.Id, stiffness, damping, gravity, wind, collision = body is null ? null : collision,
            segmentRadius, movingCollider = body?.Moving ?? false, bodyContacts = body?.Contacts ?? 0,
            gridCorrections = body?.GridCorrections ?? 0 };
    });

    private BoneDynamics.BodyCollider SpringBodyCollider(SceneObject body, VoxelCoord64 origin, int frames, int fps, bool surface)
    {
        var scene = RequireScene();
        if (body.Transform.Mode != TransformMode.Grid || EnabledModel(body) is null ||
            _objectVoxels.ModifierError(body, scene) != null ||
            _objectVoxels.GetEvaluatedWorld(body, scene) is not { OccupiedVoxelCount: > 0 } world ||
            !world.TryGetBounds(out var min, out var max))
            throw new InvalidOperationException(UiText.Get("碰撞模型必须是另一个已加载的非空模型。"));
        var offsets = new Vec[frames + 1];
        // 位置键使用世界格。优先部件自己的轨道，其次查找祖先动作中针对该部件的轨道。
        SceneObject? owner = body;
        for (int depth = 0; owner is not null && depth < MaxVisibilityChainDepth; ++depth)
        {
            var component = owner.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
            if (component is { Enabled: true } &&
                SceneComponentTypes.ReadAnimation(component).ClipAsset is { Length: > 0 } path &&
                LoadAnimationClip(path) is { } clip &&
                AnimationSampling.Tracks(clip).ForTarget(owner.Id, body.Id)
                    .FirstOrDefault(t => t.Component == "Transform" && t.Parameter == "Position") is { } track)
            {
                for (int i = 0; i <= frames; ++i)
                {
                    double frame = Math.Min(clip.LengthFrames, (double)i * clip.FrameRate / fps);
                    offsets[i] = TwoBoneIk.Difference(track.SampleGridPosition(frame), body.Transform.Grid.Position);
                }
                break;
            }
            owner = owner.ParentId is { } parent ? scene.Objects.FirstOrDefault(o => o.Id == parent) : null;
        }
        return new(TwoBoneIk.Difference(min, origin) - Vec.One, TwoBoneIk.Difference(max, origin) + Vec.One,
            offsets, origin, surface ? world : null);
    }

    private ActionPlan PlanDynamics(SceneObject root, int frames, int stiffness, int damping, int gravity,
        int wind, int? floor, string? path, SceneObject? collider, bool surface, int segmentRadius,
        out BoneDynamics.BodyCollider? body)
    {
        var project = RequireProject();
        if (frames is < 1 or > 600 || stiffness is < 0 or > 300 || damping is < 0 or > 60 ||
            gravity is < 0 or > 500 || wind is < -500 or > 500 || segmentRadius is < 0 or > 4)
            throw new ArgumentException(UiText.Get("物理骨骼参数超出范围。"));
        if (segmentRadius > 0 && collider is null && floor is null)
            throw new ArgumentException(UiText.Get("请先选择身体碰撞模型或开启地面碰撞。"));
        if (_voxelStage is not null || _voxelEditTargetId.HasValue || _clipPlaying || _activeExport is not null ||
            _projectOperation.IsRunning || _worldLoadFailed)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        var children = RequireScene().Objects.ToLookup(o => o.ParentId);
        var parts = new List<SceneObject>();
        var node = root;
        while (true)
        {
            if (parts.Count >= MaxDynamicParts || parts.Contains(node))
                throw new InvalidOperationException(UiText.Get("物理骨骼需要 2–64 个不分叉的网格模型。"));
            if (node.Locked || node.Transform.Mode != TransformMode.Grid || EnabledModel(node) is null ||
                GetGeneratedVoxelComponent(node) is not null)
                throw new InvalidOperationException(UiText.Format($"请检查部件锁定、可见性和模型组件：{node.Name}"));
            IkWorld(node);
            parts.Add(node);
            var next = children[node.Id].Take(2).ToArray();
            if (next.Length == 0) break;
            if (next.Length > 1)
                throw new InvalidOperationException(UiText.Get("物理骨骼需要 2–64 个不分叉的网格模型。"));
            node = next[0];
        }
        if (parts.Count < 2)
            throw new InvalidOperationException(UiText.Get("物理骨骼需要 2–64 个不分叉的网格模型。"));
        if (collider is not null && parts.Contains(collider))
            throw new InvalidOperationException(UiText.Get("身体碰撞模型不能是当前骨链的部件。"));
        var component = root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        var data = component is null ? new AnimationComponentData() : SceneComponentTypes.ReadAnimation(component);
        if (data.Recording) throw new InvalidOperationException(UiText.Get("请先停止目标对象的录制。"));
        var driver = string.IsNullOrWhiteSpace(data.ClipAsset) ? null : LoadAnimationClip(data.ClipAsset);
        var motion = driver is null ? null : AnimationSampling.Tracks(driver).ForTarget(root.Id, root.Id)
            .FirstOrDefault(t => t.Component == "Transform" && t.Parameter == "Position");
        var fullPath = path is null ? NewClipPath(root) : ResolveAnimationAssetPath(project.RootPath,
            path.EndsWith(ClipExtension, StringComparison.OrdinalIgnoreCase) ? path : path + ClipExtension);
        if (Path.Exists(fullPath) || Path.Exists(fullPath + ".meta"))
            throw new IOException(UiText.Format($"动画片段已存在：{path ?? Path.GetFileName(fullPath)}"));
        var asset = Path.GetRelativePath(project.RootPath, fullPath).Replace('\\', '/');
        var rest = parts.Select(o => o.Transform.Grid.Position).ToArray();
        var ids = parts.Select(o => o.Id.ToString()).ToArray();
        var links = new List<DynamicsLink>();
        for (int i = 1; i < rest.Length; ++i)
        {
            var a = rest[i - 1];
            var b = rest[i];
            links.Add(new(ids[i - 1], ids[i], [checked(b.X - a.X), checked(b.Y - a.Y), checked(b.Z - a.Z)]));
        }
        var clip = new AnimationClip
        {
            Name = Path.GetFileName(fullPath)[..^ClipExtension.Length], FrameRate = driver?.FrameRate ?? 30,
            LengthFrames = frames, RootObjectId = ids[0], DynamicsLinks = links
        };
        var anchors = new VoxelCoord64[frames + 1];
        for (int n = 0; n <= frames; n++) anchors[n] = motion?.SampleGridPosition(n) ?? rest[0];
        body = collider is null ? null : SpringBodyCollider(collider, anchors[0], frames, clip.FrameRate, surface);
        int frame = 0;
        foreach (var pose in BoneDynamics.Bake(rest, anchors, clip.FrameRate, stiffness, damping, gravity, wind, floor,
                     body, segmentRadius))
        {
            for (int i = 0; i < pose.Length; ++i)
            {
                var p = pose[i];
                clip.Keyframes.Add(new AnimationKeyframe { Frame = frame, ObjectId = ids[i], ComponentType = "Transform",
                    Parameter = "Position", GridPosition = [p.X, p.Y, p.Z], Values = [p.X, p.Y, p.Z] });
            }
            frame++;
        }
        return new(clip, asset, [], data.ClipAsset);
    }

    private sealed record DynamicPose(int Version, VoxelCoord64 Pivot, Quaternion Rotation, WeakReference<VoxelWorld> Result);
    private readonly ConditionalWeakTable<VoxelWorld, DynamicPose> _dynamicPoses = new();

    // 仅在采样副本上旋转。反复拖帧复用同一位置和方向的体素，随源模型释放缓存。
    private void ApplyDynamicsRotations(SceneObject root, List<DynamicsLink> links, ILookup<StableId?, SceneObject>? children)
    {
        if (links.Count >= MaxDynamicParts) return;
        children ??= RequireScene().Objects.ToLookup(o => o.ParentId);
        var parent = root;
        var delta = Quaternion.Identity;
        foreach (var link in links)
        {
            if (link?.RestVector is not [var x, var y, var z] || !StableId.TryParse(link.ParentId, out var id) ||
                parent.Id != id || !StableId.TryParse(link.ChildId, out var childId) ||
                children[parent.Id].FirstOrDefault(o => o.Id == childId) is not { } child ||
                parent.Transform.Mode != TransformMode.Grid || child.Transform.Mode != TransformMode.Grid) return;
            delta = BoneDynamics.Swing(new Vec(x, y, z),
                TwoBoneIk.Difference(child.Transform.Grid.Position, parent.Transform.Grid.Position));
            RotatePart(parent, delta);
            parent = child;
        }
        RotatePart(parent, delta);

        void RotatePart(SceneObject item, Quaternion rotation)
        {
            if (rotation == Quaternion.Identity || !_objectVoxels.TryGetWorld(item.Id, out var world) ||
                world.OccupiedVoxelCount == 0) return;
            var pivot = item.Transform.Grid.Position;
            if (_dynamicPoses.TryGetValue(world, out var cached) && cached.Version == world.ContentVersion &&
                cached.Pivot == pivot && cached.Rotation == rotation && cached.Result.TryGetTarget(out var prior))
            {
                _objectVoxels.AssignWorld(item.Id, prior);
                return;
            }
            var center = TwoBoneIk.Rotate(IkCenter(world, pivot), rotation);
            if (!ModelRotationRule.TryResample(ModelScaleRule.ToLocal(world), rotation, default, out var sampled, out var error))
                throw new InvalidOperationException(error);
            var result = PlaceIkPart(sampled, TwoBoneIk.Offset(pivot, center - IkCenter(sampled, default)));
            _dynamicPoses.AddOrUpdate(world, new(world.ContentVersion, pivot, rotation, new(result)));
            _objectVoxels.AssignWorld(item.Id, result);
        }
    }

    private void DrawBoneDynamics(SceneObject root)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("物理骨骼"))) return;
        ImGui.PushID("boneDynamics");
        try
        {
            ImGui.TextWrapped(UiText.Get("选择发束、尾巴或挂饰的链根。根沿当前位置轨运动，其他关节按骨长摆动。"));
            var current = SpringPresets.FirstOrDefault(p => p.Stiffness == _springForce && p.Damping == _springDrag &&
                p.Gravity == _springGravity && p.Wind == _springWind);
            BeginInspectorField(UiText.Get("摆动预设"), UiText.Get("套用弹簧、阻尼、重力和风力。可再逐项微调。"));
            if (ImGui.BeginCombo("##SpringPreset", current is null ? UiText.Get("自定义") : UiText.Get(current.Label)))
            {
                foreach (var preset in SpringPresets)
                    if (ImGui.Selectable(UiText.Get(preset.Label), current == preset))
                        (_springForce, _springDrag, _springGravity, _springWind) =
                            (preset.Stiffness, preset.Damping, preset.Gravity, preset.Wind);
                ImGui.EndCombo();
            }
            ImGui.PushItemWidth(ImGui.GetFontSize() * 6);
            InlineInt(UiText.Get("末帧"), ref _springFrames, 1, 1, 600);
            InlineInt(UiText.Get("弹簧强度"), ref _springForce, 1, 0, 300);
            InlineInt(UiText.Get("阻尼系数"), ref _springDrag, 1, 0, 60);
            InlineInt(UiText.Get("重力强度"), ref _springGravity, 1, 0, 500);
            InlineInt(UiText.Get("侧向风力"), ref _springWind, 1, -500, 500);
            ImGui.Checkbox(UiText.Get("关节地面碰撞"), ref _springGround);
            if (_springGround) InlineInt(UiText.Get("地面高度"), ref _springFloor, 1, int.MinValue, int.MaxValue);
            ImGui.PopItemWidth();
            if (_springOwner != root.Id)
            {
                _springOwner = root.Id;
                _springCollider = null;
                _springSurface = false;
                _springRadius = 0;
            }
            var scene = RequireScene();
            var body = _springCollider is { } id ? scene.Objects.FirstOrDefault(o => o.Id == id) : null;
            BeginInspectorField(UiText.Get("身体碰撞模型"), UiText.Get("关节避开此模型，碰撞形状跟随位置轨移动。"));
            if (ImGui.BeginCombo("##Body", body?.Name ?? UiText.Get("无")))
            {
                if (ImGui.Selectable(UiText.Get("无"), body is null)) body = null;
                body = SelectModifierOperand(root, scene, body) ?? body;
                _springCollider = body?.Id;
                ImGui.EndCombo();
            }
            if (body is not null)
            {
                ImGui.Checkbox(UiText.Get("体素表面碰撞"), ref _springSurface);
                ImGui.TextWrapped(_springSurface ? UiText.Get("沿关节轨迹检查实心格，允许穿过孔洞。") :
                    UiText.Get("关节避开此模型的包围盒，盒子跟随位置轨移动。"));
            }
            if (body is not null || _springGround)
                InspectorDragIntField(UiText.Get("骨段碰撞半径"), UiText.Get("0 只检查关节。1–4 格让整段避开身体和地面。"),
                    ref _springRadius, 1, 0, 4);
            ImGui.TextWrapped(UiText.Get("绑定后替换当前引用，保留原文件"));
            var bind = ImGui.Button(UiText.Get("烘焙并绑定摆动"));
            if (bind || ImGui.Button(UiText.Get("仅生成新片段")))
            {
                var plan = PlanDynamics(root, _springFrames, _springForce, _springDrag, _springGravity,
                    _springWind, _springGround ? _springFloor : null, null, body, _springSurface,
                    body is not null || _springGround ? _springRadius : 0, out _);
                SaveActionCopy(plan, root, bind);
                SetStatus(UiText.Format($"动画片段：{plan.Asset}"));
            }
        }
        catch (Exception ex) when (AnimationEditError(ex)) { SetStatus(ex.Message); }
        finally { ImGui.PopID(); }
    }
}

using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _clothFrames = 30;
    private float _clothWind = 60, _clothGravity = 40;
    private bool _clothCape, _clothGround, _clothFollow, _clothSelfCollision, _clothSurfaceCollision;
    private string _clothFloor = "0";
    private StableId? _clothCollider, _clothOwner, _clothDriver;

    private static EditorCommandEntry[] ClothCommands() =>
    [
        new("cloth.bake", UiText.Get("动画片段"), UiText.Get("布料烘焙"),
            UiText.Get("为单层 XY 矩形烘焙 30 帧/秒的体素快照，默认仅检查参数。"),
            [.. TargetIdOrName, Param("frames", "integer", false, UiText.Get("末帧范围 1–120，包含第 0 帧。")),
                Param("wind", "number", false, UiText.Get("沿 Z 轴的风加速度，范围 −300 至 300 格/秒²。")),
                Param("gravity", "number", false, UiText.Get("向下加速度，范围 0 至 300 格/秒²。")),
                Param("floor", "integer", false, UiText.Get("地面的世界格 Y 坐标，留空不碰撞。")),
                Param("cape", "boolean", false, UiText.Get("披风模式（只固定双肩）")),
                Param("selfCollision", "boolean", false, UiText.Get("布片自碰撞")),
                Param("surfaceCollision", "boolean", false, UiText.Get("加强布面碰撞（需要碰撞模型）")),
                Param("rootId", "string", false, UiText.Get("挂点跟随的角色根对象标识")),
                Param("rootName", "string", false, UiText.Get("挂点跟随的角色根对象名称")),
                Param("colliderId", "string", false, UiText.Get("碰撞模型标识")),
                Param("colliderName", "string", false, UiText.Get("碰撞模型名称")),
                Param("colliderFollowsRoot", "boolean", false, UiText.Get("碰撞模型跟随挂点根对象")),
                Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))])
    ];

    private object ExecuteClothBake(JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "cloth.bake", "commandId", "id", "name", "frames", "wind", "gravity",
            "floor", "cape", "colliderName", "colliderId", "rootId", "rootName", "colliderFollowsRoot",
            "selfCollision", "surfaceCollision", "commit");
        var scene = RequireScene();
        SceneObject Resolve(string idKey, string nameKey)
        {
            if (args.TryGetProperty(idKey, out _))
            {
                if (args.TryGetProperty(nameKey, out _) || !StableId.TryParse(CellString(args, idKey), out var id))
                    throw new ArgumentException(idKey);
                return scene.Objects.FirstOrDefault(o => o.Id == id) ?? throw new ArgumentException(idKey);
            }
            var name = CellString(args, nameKey);
            var items = scene.Objects.Where(o => o.Name == name).Take(2).ToArray();
            if (items.Length > 1) throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
            return items.Length == 1 ? items[0] : throw new ArgumentException(nameKey);
        }
        float Acceleration(string key, float fallback, int min)
        {
            if (!args.TryGetProperty(key, out _)) return fallback;
            var number = ReadNumber(args, key);
            if (number is not { } value || !double.IsFinite(value) || value < min || value > 300)
                throw new ArgumentException(key);
            return (float)value;
        }
        var target = Resolve("id", "name");
        var driver = args.TryGetProperty("rootId", out _) || args.TryGetProperty("rootName", out _)
            ? Resolve("rootId", "rootName") : null;
        var body = args.TryGetProperty("colliderId", out _) || args.TryGetProperty("colliderName", out _)
            ? Resolve("colliderId", "colliderName") : null;
        int frames = args.TryGetProperty("frames", out var count) ? CellInteger(count, "frames", 1, 120) : 30;
        long? floor = null;
        if (args.TryGetProperty("floor", out var height))
            floor = height.ValueKind == JsonValueKind.Number && height.TryGetInt64(out var y) ? y : throw new ArgumentException("floor");
        var wind = Acceleration("wind", 60, -300);
        var gravity = Acceleration("gravity", 40, 0);
        var cape = CellBoolean(args, "cape");
        var commit = CellBoolean(args, "commit");
        var follow = args.TryGetProperty("colliderFollowsRoot", out _)
            ? CellBoolean(args, "colliderFollowsRoot") : body != null && body == driver;
        var contacts = new FlagCloth.Contacts(CellBoolean(args, "selfCollision"), CellBoolean(args, "surfaceCollision"));
        var plan = PrepareCloth(target, body, driver, floor, frames, follow, contacts);
        if (commit) CommitClipCommand(() => BakeCloth(plan, target, frames, wind, gravity, floor, cape));
        return new { commit, path = plan.Asset, plan.PreviousAsset, frameRate = 30, frames, keys = frames + 1,
            cells = plan.Source.OccupiedVoxelCount, wind, gravity, floor, cape, colliderId = body?.Id.ToString(),
            rootId = driver?.Id.ToString(), colliderFollowsRoot = plan.Follow,
            selfCollision = contacts.Self, surfaceCollision = contacts.Surface,
            selfContacts = commit ? (int?)contacts.SelfContacts : null,
            sweptSelfContacts = commit ? (int?)contacts.SweptSelfContacts : null,
            surfaceContacts = commit ? (int?)contacts.SurfaceContacts : null,
            endOffset = plan.Poses is null ? null : AnimationValueCodec.FromVector(plan.Poses[^1].Offset),
            endLeftOffset = plan.Poses is null ? null : AnimationValueCodec.FromVector(Vector3.Round(plan.Poses[^1].Move(Vector3.Zero))),
            endRightOffset = plan.Poses is null ? null : AnimationValueCodec.FromVector(Vector3.Round(plan.Poses[^1].Move(plan.Right) - plan.Right)) };
    });

    private sealed record ClothPlan(VoxelWorld Source, VoxelWorld? Body, string Asset, string PreviousAsset,
        FlagCloth.Pose[]? Poses, Vector3 Right, bool Follow, FlagCloth.Contacts Contacts);

    private FlagCloth.Pose[] ClothAnchorPoses(SceneObject root, int frames, VoxelCoord64 origin, Vector3 right, long? floor)
    {
        var component = root.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        var clip = component is { Enabled: true } ? LoadAnimationClip(SceneComponentTypes.ReadAnimation(component).ClipAsset) : null;
        var tracks = clip is null ? null : AnimationSampling.Tracks(clip).ForTarget(root.Id, root.Id);
        var position = tracks?.FirstOrDefault(t => t.Component == "Transform" && t.Parameter == "Position");
        var rotation = tracks?.FirstOrDefault(t => t.Component == "Transform" && t.Parameter == "GridRotation");
        if (root.Transform.Mode != TransformMode.Grid || clip is null || (position is null && rotation is null))
            throw new InvalidOperationException(UiText.Get("挂点跟随需要已绑定位置轨或格旋转轨的网格根对象。"));

        static Vector3 Difference(VoxelCoord64 a, VoxelCoord64 b) => new((float)((decimal)a.X - b.X),
            (float)((decimal)a.Y - b.Y), (float)((decimal)a.Z - b.Z));
        OrthogonalRotation Orientation(double at) => rotation is null ? OrthogonalRotation.Identity :
            ReadAnimationGridRotation(rotation.Sample(at)) ?? throw new ArgumentException("GridRotation");
        var first = position?.SampleGridPosition(0) ?? root.Transform.Grid.Position;
        var inverse = Orientation(0).Inverse();
        var pivot = Difference(first, origin);
        var poses = new FlagCloth.Pose[frames + 1];
        for (int frame = 0; frame <= frames; frame++)
        {
            var at = Math.Min(clip.LengthFrames, frame * clip.FrameRate / 30d);
            var delta = Difference(position?.SampleGridPosition(at) ?? first, first);
            if (frame > 0 && Vector3.DistanceSquared(poses[frame - 1].Offset, delta) > 16)
                throw new InvalidOperationException(UiText.Get("挂点每帧移动不能超过 4 格，请放慢根对象动作。"));
            var r = Orientation(at).Compose(inverse);
            if (!r.Equals(OrthogonalRotation.Identity) && pivot.LengthSquared() > 128 * 128)
                throw new InvalidOperationException(UiText.Get("旋转枢轴距布片左上角不能超过 128 格，请移近挂点。"));
            // System.Numerics 使用行向量，格旋转的列向量矩阵需要转置。
            var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                r.M00, r.M10, r.M20, 0, r.M01, r.M11, r.M21, 0, r.M02, r.M12, r.M22, 0, 0, 0, 0, 1)));
            var pose = poses[frame] = new FlagCloth.Pose(pivot, delta, q);
            if (floor is { } level && MathF.Min(pose.Move(Vector3.Zero).Y, pose.Move(right).Y) + .0001f <
                (float)((decimal)level - origin.Y))
                throw new InvalidOperationException(UiText.Get("挂点运动时低于地面，请调整根对象轨道。"));
        }
        return poses;
    }

    private ClothPlan PrepareCloth(SceneObject target, SceneObject? body, SceneObject? driver, long? floor, int frames,
        bool follow, FlagCloth.Contacts contacts)
    {
        var project = RequireProject();
        if (_worldLoadFailed || _projectOperation.IsRunning || _voxelEditTargetId.HasValue ||
            _voxelStage is not null || _clipPlaying || _timelineWeatherPlaying || _activeExport is not null)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        if (target.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
        if (target.Transform.Mode != TransformMode.Grid || EnabledModel(target) is null ||
            GetGeneratedVoxelComponent(target) != null || !_objectVoxels.TryGetWorld(target.Id, out var source))
            throw new InvalidOperationException(UiText.Get("请先启用并载入体素模型。"));
        if (VoxelModifiers.Read(target).Length != 0)
            throw new InvalidOperationException(UiText.Get("请先应用或移除布片上的修改器。"));
        if (source.OccupiedVoxelCount is < 4 or > 4096 || !source.TryGetBounds(out var min, out var max) ||
            min.Z != max.Z || (decimal)max.X - min.X is < 1 or > 63 || (decimal)max.Y - min.Y is < 1 or > 63 ||
            (max.X - min.X + 1) * (max.Y - min.Y + 1) != source.OccupiedVoxelCount)
            throw new InvalidOperationException(UiText.Get("需要在世界 XY 平面中填满单层矩形，宽高各 2–64 格。"));
        if (frames is < 1 or > 120 || source.OccupiedVoxelCount * frames > 131072)
            throw new InvalidOperationException(UiText.Get("布片格数乘末帧不能超过 131072，请缩短片段或缩小布片。"));
        if (body != null && source.OccupiedVoxelCount * frames > 65536)
            throw new InvalidOperationException(UiText.Get("指定碰撞模型时，布片格数乘末帧不能超过 65536。"));
        if (follow && (driver == null || body == null))
            throw new InvalidOperationException(UiText.Get("动态碰撞需要同时选择挂点跟随对象和碰撞模型。"));
        if (contacts.Surface && body is null)
            throw new InvalidOperationException(UiText.Get("加强布面碰撞需要先选择碰撞模型。"));
        if (driver != null && (driver == target || (driver == body && !follow)))
            throw new InvalidOperationException(UiText.Get("跟随对象不能是布片自身或静态碰撞模型。"));
        if (floor > max.Y) throw new InvalidOperationException(UiText.Get("地面不能高于布片上沿。"));
        VoxelWorld? obstacle = null;
        if (body is not null)
        {
            var scene = RequireScene();
            if (body == target || EnabledModel(body) is null || _objectVoxels.ModifierError(body, scene) != null ||
                (obstacle = _objectVoxels.GetEvaluatedWorld(body, scene)) is not { OccupiedVoxelCount: > 0 })
                throw new InvalidOperationException(UiText.Get("碰撞模型必须是另一个已加载的非空模型。"));
            foreach (var (cell, _) in source.EnumerateOccupied())
            {
                var start = floor is { } y && cell.Y < y ? new VoxelCoord64(cell.X, y, checked(cell.Z + (y - cell.Y))) : cell;
                if (obstacle.TryGet(cell, out _) || obstacle.TryGet(start, out _))
                    throw new InvalidOperationException(UiText.Get("布片或落地折边与碰撞模型重叠，请分开后再烘焙。"));
            }
        }
        var component = target.Components.FirstOrDefault(SceneComponentTypes.IsAnimation);
        var animation = component is null ? new AnimationComponentData() : SceneComponentTypes.ReadAnimation(component);
        if (animation.Recording) throw new InvalidOperationException(UiText.Get("请先停止目标对象的录制。"));
        if (component is { Enabled: false }) throw new InvalidOperationException(UiText.Get("请先启用动画组件。"));
        var fullPath = NewClipPath(target);
        var asset = Path.GetRelativePath(project.RootPath, fullPath).Replace('\\', '/');
        var right = new Vector3(max.X - min.X, 0, 0);
        var poses = driver is null ? null : ClothAnchorPoses(driver, frames, new VoxelCoord64(min.X, max.Y, min.Z), right, floor);
        contacts.CheckBudget(source.OccupiedVoxelCount, frames, poses);
        return new(source, obstacle, asset, animation.ClipAsset, poses, right, follow, contacts);
    }

    private void BakeCloth(ClothPlan plan, SceneObject target, int frames, float wind, float gravity, long? floor, bool cape)
    {
        var root = RequireProject().RootPath;
        var clip = new AnimationClip { Name = Path.GetFileName(plan.Asset)[..^ClipExtension.Length],
            RootObjectId = target.Id.ToString(), FrameRate = 30, LengthFrames = frames };
        try
        {
            foreach (var world in FlagCloth.Bake(plan.Source, frames, wind, gravity, floor, cape,
                         plan.Body, plan.Poses, plan.Follow, plan.Contacts))
            {
                // 序列化局部格前排除相对坐标溢出。
                if (world.TryGetBounds(out var min, out var max))
                {
                    MapCell(min, target.Transform.Grid, true);
                    MapCell(max, target.Transform.Grid, true);
                }
                var key = WriteVoxelSnapshot(world, clip.Keyframes.Count, true, target.Transform.Grid);
                key.ObjectId = clip.RootObjectId;
                clip.Keyframes.Add(key);
            }
            SaveActionCopy(new ActionPlan(clip, plan.Asset, [], plan.PreviousAsset), target, true);
        }
        catch
        {
            foreach (var key in clip.Keyframes) FileEditHistory.Delete(Path.Combine(root, key.SnapshotAsset));
            throw;
        }
        var animation = SceneComponentTypes.ReadAnimation(target.Components.First(SceneComponentTypes.IsAnimation));
        animation.Loop = false;
        animation.Speed = 1;
        SceneComponentTypes.WriteAnimation(target.Components.First(SceneComponentTypes.IsAnimation), animation);
        FocusCommandClip(target, animation);
        SetStatus(UiText.Format($"动画片段：{plan.Asset}"));
    }

    private void DrawFlagCloth(SceneObject target)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("布料烘焙"))) return;
        if (_clothOwner != target.Id)
        {
            _clothOwner = target.Id;
            _clothCollider = _clothDriver = null;
            _clothFollow = false;
            _clothSurfaceCollision = false;
        }
        ImGui.PushID("FlagCloth");
        try
        {
            ImGui.Checkbox(UiText.Get("披风模式（只固定双肩）"), ref _clothCape);
            if (!_clothCape) ImGui.TextWrapped(UiText.Get("旗帜模式固定整条上沿。"));
            ImGui.Checkbox(UiText.Get("布片自碰撞"), ref _clothSelfCollision);
            InspectorSliderIntField(UiText.Get("末帧"), UiText.Get("末帧范围 1–120，包含第 0 帧。"), ref _clothFrames, 1, 120);
            InspectorSliderFloatField(UiText.Get("风力 Z"), UiText.Get("沿 Z 轴的风加速度，范围 −300 至 300 格/秒²。"),
                ref _clothWind, -300, 300);
            InspectorSliderFloatField(UiText.Get("重力"), UiText.Get("向下加速度，范围 0 至 300 格/秒²。"),
                ref _clothGravity, 0, 300);
            ImGui.Checkbox(UiText.Get("地面碰撞"), ref _clothGround);
            long? floor = null;
            if (_clothGround)
            {
                BeginInspectorField(UiText.Get("地面高度"), UiText.Get("地面的世界格 Y 坐标，留空不碰撞。"));
                ImGui.InputText("##Floor", ref _clothFloor, 22);
                if (!string.IsNullOrWhiteSpace(_clothFloor))
                {
                    if (!long.TryParse(_clothFloor, out var y))
                    {
                        ImGui.TextWrapped(UiText.Get("格坐标必须是 64 位整数"));
                        return;
                    }
                    floor = y;
                }
            }
            var scene = RequireScene();
            var body = _clothCollider.HasValue ? scene.Objects.FirstOrDefault(o => o.Id == _clothCollider) : null;
            var none = UiText.Get("无");
            var driver = _clothDriver.HasValue ? scene.Objects.FirstOrDefault(o => o.Id == _clothDriver) : null;
            BeginInspectorField(UiText.Get("挂点跟随"), UiText.Get("按角色根对象相对首帧的位置和格旋转烘焙。"));
            if (ImGui.BeginCombo("##Driver", driver?.Name ?? none))
            {
                if (ImGui.Selectable(none, driver is null)) driver = null;
                foreach (var item in scene.Objects)
                {
                    if (item == target || item.Transform.Mode != TransformMode.Grid ||
                        item.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is not { Enabled: true }) continue;
                    if (ImGui.Selectable($"{item.Name} · {item.Id.ToString()[..8]}##{item.Id}", item == driver)) driver = item;
                }
                _clothDriver = driver?.Id;
                ImGui.EndCombo();
            }
            BeginInspectorField(UiText.Get("碰撞模型"), UiText.Get("默认使用静态形状。开启跟随后，模型随根对象平移和旋转。"));
            if (ImGui.BeginCombo("##Collider", body?.Name ?? none))
            {
                if (ImGui.Selectable(none, body is null)) body = null;
                body = SelectModifierOperand(target, scene, body) ?? body;
                _clothCollider = body?.Id;
                ImGui.EndCombo();
            }
            if (driver != null && body != null)
            {
                if (driver == body) _clothFollow = true;
                ImGui.BeginDisabled(driver == body);
                ImGui.Checkbox(UiText.Get("碰撞模型跟随挂点根对象"), ref _clothFollow);
                ImGui.EndDisabled();
            }
            else _clothFollow = false;
            if (body != null) ImGui.Checkbox(UiText.Get("加强布面碰撞"), ref _clothSurfaceCollision);
            else _clothSurfaceCollision = false;
            ImGui.TextWrapped(UiText.Get("需要在世界 XY 平面中填满单层矩形，宽高各 2–64 格。"));
            if (target.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is { } component &&
                SceneComponentTypes.ReadAnimation(component).ClipAsset is { Length: > 0 } previous)
                ImGui.TextWrapped(UiText.Get("绑定后替换当前引用，保留原文件") + " · " + previous);
            if (ImGui.Button(UiText.Get("烘焙并绑定新片段")))
            {
                var plan = PrepareCloth(target, body, driver, floor, _clothFrames, _clothFollow,
                    new FlagCloth.Contacts(_clothSelfCollision, _clothSurfaceCollision));
                BakeCloth(plan, target, _clothFrames, _clothWind, _clothGravity, floor, _clothCape);
            }
        }
        catch (Exception ex) when (AnimationEditError(ex)) { SetStatus(ex.Message); ImGui.TextWrapped(ex.Message); }
        finally { ImGui.PopID(); }
    }
}

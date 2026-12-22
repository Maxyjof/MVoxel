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
    private sealed record ContactPose(IkContact Range, IkChain Chain, VoxelCoord64 Root,
        VoxelCoord64 Anchor, TwoBoneIk.Pose Pose, VoxelCoord64 OriginalTip, bool Keyed = false, VoxelCoord64 TrackedDelta = default);

    private static ContactPose SolveContact(SceneObject owner, IkChain chain, IkContact range,
        AnimationSampling.Index tracks, double frame, IReadOnlyDictionary<StableId, SceneObject> objects)
    {
        AnimationSampling.Track? Position(SceneObject item) =>
            tracks.ForTarget(owner.Id, item.Id).FirstOrDefault(t => t.Component == "Transform" && t.Parameter == "Position");
        static VoxelCoord64 Sample(AnimationSampling.Track track, double at)
        {
            if (track.HasGridPosition) return track.SampleGridPosition(at);
            var v = track.Sample(at);
            return new(checked((long)MathF.Round(v[0])), checked((long)MathF.Round(v[1])), checked((long)MathF.Round(v[2])));
        }
        VoxelCoord64 Start(SceneObject item) => Position(item) is { } track ?
            Sample(track, range.From) : item.Transform.Grid.Position;
        static VoxelCoord64 Diff(VoxelCoord64 a, VoxelCoord64 b) =>
            new(checked(a.X - b.X), checked(a.Y - b.Y), checked(a.Z - b.Z));
        var first = Start(chain.Upper);
        var joint = Start(chain.Lower);
        var anchor = Start(chain.End);
        var root = first;
        // 位置轨为世界坐标。若肩或髋没有轨道，则沿最近带位置轨的祖先补偿位移，避免重复叠加。
        var parent = chain.Upper;
        for (var i = 0; i < objects.Count; i++)
        {
            if (Position(parent) is { } track)
            {
                var delta = Diff(Sample(track, frame), Sample(track, range.From));
                root = new(checked(first.X + delta.X), checked(first.Y + delta.Y), checked(first.Z + delta.Z));
                break;
            }
            if (parent == owner || parent.ParentId is not { } id || !objects.TryGetValue(id, out var next)) break;
            parent = next;
        }
        var binding = new TwoBoneBinding(chain.Upper.Id, chain.Lower.Id, Diff(joint, first), Diff(anchor, joint),
            default, default, default, default);
        var pose = TwoBoneIk.Solve(binding, root, anchor, range.Pole ?? joint);
        if (pose.Clamped)
        {
            // 保持末端在接触点。过伸时把整条链移回可达边界，不拉长关节。
            var correction = Diff(anchor, pose.End);
            VoxelCoord64 Move(VoxelCoord64 p) => new(checked(p.X + correction.X), checked(p.Y + correction.Y),
                checked(p.Z + correction.Z));
            root = Move(root);
            pose = pose with { Joint = Move(pose.Joint), End = anchor };
        }
        return new(range, chain, root, anchor, pose, chain.Tip);
    }

    private Dictionary<StableId, ContactPose>? ActiveContacts(SceneObject owner, AnimationClip clip, double frame,
        AnimationSampling.Index tracks, ILookup<StableId?, SceneObject>? children)
    {
        if (clip.IkContacts.Count == 0 && tracks.IkEnds.Count == 0) return null;
        Dictionary<StableId, SceneObject>? objects = null;
        Dictionary<StableId, ContactPose>? active = null;
        foreach (var range in clip.IkContacts)
        {
            if (range is null || !range.Valid || frame < range.From || frame > range.To) continue;
            objects ??= EnumerateAnimationObjects(owner, children).ToDictionary(o => o.Id);
            if (!objects.TryGetValue(range.End, out var end) || FindIkChain(end) is not { } chain ||
                chain.Upper.Id != range.Upper || chain.Lower.Id != range.Lower ||
                !objects.ContainsKey(range.Upper)) continue;
            active ??= [];
            if (active.ContainsKey(range.Upper) || active.ContainsKey(range.Lower) || active.ContainsKey(range.End)) continue;
            var contact = SolveContact(owner, chain, range, tracks, frame, objects);
            active[range.Upper] = active[range.Lower] = active[range.End] = contact;
        }
        if (tracks.IkEnds.Count > 0)
        {
            objects ??= EnumerateAnimationObjects(owner, children).ToDictionary(o => o.Id);
            foreach (var id in tracks.IkEnds)
            {
                if (!objects.TryGetValue(id, out var end) || FindIkChain(end) is not { } chain ||
                    !objects.ContainsKey(chain.Upper.Id) || active?.ContainsKey(chain.Upper.Id) == true ||
                    active?.ContainsKey(chain.Lower.Id) == true || active?.ContainsKey(id) == true) continue;
                var channels = tracks.ForTarget(owner.Id, id);
                var target = channels.FirstOrDefault(t => t.Parameter == "IkTarget");
                if (target is null || target.Keys[0].Frame > frame) continue;
                var pole = channels.FirstOrDefault(t => t.Parameter == "IkPole")?.SampleGridPosition(frame) ?? chain.Joint;
                var solution = SolveKeyedPose(owner, chain, tracks, frame, objects, target.SampleGridPosition(frame), pole);
                active ??= [];
                active[chain.Upper.Id] = active[chain.Lower.Id] = active[id] = solution;
            }
        }
        return active;
    }

    // 仅在动画采样场景中执行。复用首帧的实际体素，不向基准缓存、磁盘或场景历史写入。
    private void ApplyContactPose(ContactPose contact, Dictionary<StableId, ContactPose> active,
        SceneObject owner, AnimationSampling.Index tracks, ILookup<StableId?, SceneObject>? children)
    {
        void MovePart(SceneObject item, VoxelCoord64 position, Quaternion rotation)
        {
            var grid = item.Transform.Grid;
            if (grid.Position == position && Math.Abs(rotation.W) >= 1f) return;
            var world = IkWorld(item);
            VoxelWorld placed;
            if (Math.Abs(rotation.W) >= 1f)
                placed = TransformAnimationWorld(world, grid, grid with { Position = position });
            else
            {
                var center = TwoBoneIk.Rotate(IkCenter(world, grid.Position), rotation);
                if (!ModelRotationRule.TryResample(ModelScaleRule.ToLocal(world), rotation, default, out var sampled, out var error))
                    throw new InvalidOperationException(error);
                placed = PlaceIkPart(sampled, TwoBoneIk.Offset(position, center - IkCenter(sampled, default)));
            }
            _objectVoxels.AssignWorld(item.Id, placed);
            item.Transform.SetGrid(grid with { Position = position });
        }
        var chain = contact.Chain;
        if (SkinRadius(chain) > 0)
        {
            // 当前世界已按接触起始帧取样，始终从该姿态求解，不重复变形上一帧结果。
            var joint = chain.Joint;
            void SkinPart(SceneObject item, VoxelCoord64 position, bool lower)
            {
                var grid = item.Transform.Grid;
                var world = TwoBoneSkin.Deform(IkWorld(item), grid.Position, joint, contact.Pose, lower,
                    SkinRadius(chain), chain.End.IkWeights);
                _objectVoxels.AssignWorld(item.Id, world);
                item.Transform.SetGrid(grid with { Position = position });
            }
            SkinPart(chain.Upper, contact.Root, false);
            SkinPart(chain.Lower, contact.Pose.Joint, true);
        }
        else
        {
            MovePart(chain.Upper, contact.Root, contact.Pose.UpperDelta);
            MovePart(chain.Lower, contact.Pose.Joint, contact.Pose.LowerDelta);
        }
        MovePart(chain.End, contact.Anchor, Quaternion.Identity);

        // 无轨附件从静止姿势跟随。带位置轨的手指保留自身弯曲，只补偿 IK 相对原动画的位移。
        if (contact.Anchor == contact.OriginalTip && contact.TrackedDelta == default) return;
        var offset = TwoBoneIk.Difference(contact.Anchor, contact.OriginalTip);
        children ??= RequireScene().Objects.ToLookup(item => item.ParentId);
        var pending = new Stack<SceneObject>(children[chain.End.Id]);
        var visited = new HashSet<StableId>();
        while (pending.TryPop(out var child))
        {
            if (!visited.Add(child.Id) || active.ContainsKey(child.Id)) continue;
            bool tracked = tracks.ForTarget(owner.Id, child.Id).Any(t => t.Parameter == "Position");
            if (tracked && !contact.Keyed) continue;
            if (child.Transform.Mode == TransformMode.Grid)
            {
                var grid = child.Transform.Grid;
                var next = grid with { Position = TwoBoneIk.Offset(grid.Position,
                    tracked ? TwoBoneIk.Difference(contact.TrackedDelta, default) : offset) };
                if (_objectVoxels.TryGetWorld(child.Id, out var world))
                    _objectVoxels.AssignWorld(child.Id, TransformAnimationWorld(world, grid, next));
                child.Transform.SetGrid(next);
            }
            foreach (var part in children[child.Id]) pending.Push(part);
        }
    }

    private (SceneObject Root, AnimationComponentData Animation, AnimationClip Clip)? ContactClip(IkChain chain)
    {
        var scene = RequireScene();
        var item = chain.Upper;
        for (var i = 0; i < scene.Objects.Count; i++)
        {
            if (item.Components.FirstOrDefault(SceneComponentTypes.IsAnimation) is { Enabled: true } component)
            {
                var animation = SceneComponentTypes.ReadAnimation(component);
                if (LoadAnimationClip(animation.ClipAsset) is { } clip) return (item, animation, clip);
            }
            if (item.ParentId is not { } id || scene.Objects.FirstOrDefault(o => o.Id == id) is not { } parent) break;
            item = parent;
        }
        return null;
    }

    private static EditorCommandEntry[] ContactCommands() =>
    [
        new("rig.contacts", UiText.Get("动画片段"), UiText.Get("读取接触区间"), UiText.Get("指定手或脚，列出锁定区间和指定帧的姿势"),
            [..TargetIdOrName, Param("frame", "number", false, UiText.Get("帧号，可用小数"))]),
        new("rig.contact", UiText.Get("动画片段"), UiText.Get("编辑接触区间"), UiText.Get("按起始帧锁定手或脚，闭区间，默认预览"),
            [..TargetIdOrName, Param("from", "integer", true, UiText.Get("起始帧")), Param("to", "integer", true, UiText.Get("结束帧")),
             Param("op", "string", false, "set | remove"), Param("pole", "integer[3]", false, UiText.Get("关节弯向的参考点，默认使用当前中间关节")),
             Param("commit", "boolean", false, UiText.Get("默认预览，true 提交为一次可撤销操作"))])
    ];

    private ContactPose? ChangeContact(SceneObject owner, AnimationComponentData animation, AnimationClip source,
        IkChain chain, int from, int to, VoxelCoord64? pole, bool remove, bool commit)
    {
        if (owner.Locked || chain.Upper.Locked || chain.Lower.Locked || chain.End.Locked)
            throw new InvalidOperationException(UiText.Get("对象已锁定"));
        if (from < 0 || to < from || (!remove && to > source.LengthFrames))
            throw new ArgumentException(UiText.Get("请在片段内选择起止帧。"));
        var next = new IkContact(chain.Upper.Id, chain.Lower.Id, chain.End.Id, from, to, pole);
        var copy = JsonSerializer.Deserialize<AnimationClip>(JsonSerializer.Serialize(source))!;
        var deleted = copy.IkContacts.RemoveAll(c => c.End == next.End && c.From == from && c.To == to);
        ContactPose? preview = null;
        if (remove)
        {
            if (deleted == 0) throw new ArgumentException(UiText.Get("没有匹配的接触区间。"));
        }
        else
        {
            if (copy.IkContacts.Any(c => c.From <= to && c.To >= from &&
                (c.Includes(next.Upper) || c.Includes(next.Lower) || c.Includes(next.End))))
                throw new InvalidOperationException(UiText.Get("此区间与已有锁定共用关节，请先移除重叠区间。"));
            var objects = RequireScene().Objects.ToDictionary(o => o.Id);
            IkWorld(chain.Upper);
            IkWorld(chain.Lower);
            IkWorld(chain.End);
            preview = SolveContact(owner, chain, next, AnimationSampling.Tracks(source), to, objects);
            copy.IkContacts.Add(next);
        }
        if (commit)
        {
            if (_projectOperation.IsRunning || _worldLoadFailed)
                throw new InvalidOperationException(UiText.Get("请先完成项目和体素数据加载"));
            var path = ResolveAnimationAssetPath(RequireProject().RootPath, animation.ClipAsset);
            SaveAnimationAsset(path, copy);
            _animationClips.Remove(path);
            _timelinePreviewSignature = string.Empty;
            SetStatus(UiText.Get(remove ? "已移除接触区间" : "已锁定接触区间"));
        }
        return preview;
    }

    private object ExecuteContactCommand(IkChain chain, string id, JsonElement args)
    {
        var (owner, animation, clip) = ContactClip(chain) ??
            throw new InvalidOperationException(UiText.Get("请先给上段或其祖先绑定动画片段。"));
        static object? Pose(ContactPose? p) => p is null ? null : new
        {
            root = CellArray(p.Root), joint = CellArray(p.Pose.Joint), end = CellArray(p.Pose.End), clamped = p.Pose.Clamped
        };
        if (id == "rig.contacts")
        {
            var frame = ReadNumber(args, "frame") ?? AnimationEditFrame(owner, animation);
            if (!double.IsFinite(frame) || frame < 0 || frame > clip.LengthFrames)
                throw new ArgumentOutOfRangeException("frame");
            var pose = ActiveContacts(owner, clip, frame, AnimationSampling.Tracks(clip), null)?.GetValueOrDefault(chain.End.Id);
            if (pose?.Chain.End.Id != chain.End.Id || pose.Keyed) pose = null;
            return new { path = animation.ClipAsset, frame, pose = Pose(pose),
                contacts = clip.IkContacts.Where(c => c.End == chain.End.Id).Select(c => new
                {
                    from = c.From, to = c.To, pole = c.Pole is { } pole ? CellArray(pole) : null
                }).ToArray() };
        }
        if (!args.TryGetProperty("from", out var start) || !args.TryGetProperty("to", out var finish))
            throw new ArgumentException("from, to");
        var from = CellInteger(start, "from", 0, 1_000_000);
        var to = CellInteger(finish, "to", 0, 1_000_000);
        var remove = CellString(args, "op", "set") switch
        {
            "set" => false, "remove" => true, _ => throw new ArgumentException("op")
        };
        var hint = args.TryGetProperty("pole", out var p) ? CellPoint(p) : (VoxelCoord64?)null;
        var commit = CellBoolean(args, "commit");
        ContactPose? result = null;
        void Change() => result = ChangeContact(owner, animation, clip, chain, from, to, hint, remove, commit);
        if (commit) CommitClipCommand(Change);
        else Change();
        return new { path = animation.ClipAsset, from, to, commit, removed = remove, pose = Pose(result) };
    }

    private AnimationClip? _contactClip;
    private int _contactFirst, _contactLast;

    private void DrawContactRanges(IkChain chain)
    {
        if (!ImGui.TreeNode(UiText.Get("手脚接触区间"))) return;
        try
        {
            if (ContactClip(chain) is not { } context)
            {
                ImGui.TextWrapped(UiText.Get("请先给上段或其祖先绑定动画片段。"));
                return;
            }
            var (owner, animation, clip) = context;
            if (clip != _contactClip)
            {
                _contactClip = clip;
                _contactFirst = Math.Clamp(AnimationEditFrame(owner, animation), 0, clip.LengthFrames);
                _contactLast = Math.Min(_contactFirst + 6, clip.LengthFrames);
            }
            ImGui.TextWrapped(animation.ClipAsset);
            ImGui.SetNextItemWidth(ImGui.GetFontSize() * 7);
            InlineInt(UiText.Get("起始帧"), ref _contactFirst, 1, 0, clip.LengthFrames);
            ImGui.SetNextItemWidth(ImGui.GetFontSize() * 7);
            InlineInt(UiText.Get("结束帧"), ref _contactLast, 1, 0, clip.LengthFrames);
            if (ImGui.Button(UiText.Get("锁定接触区间")))
            {
                EnsureCellCommitReady();
                var pole = new VoxelCoord64(checked((long)_ikPole[0]), checked((long)_ikPole[1]), checked((long)_ikPole[2]));
                ChangeContact(owner, animation, clip, chain, _contactFirst, _contactLast, pole, false, true);
                return;
            }
            foreach (var c in clip.IkContacts.Where(c => c.End == chain.End.Id))
            {
                ImGui.TextUnformatted($"{c.From} – {c.To}");
                ImGui.SameLine();
                if (ImGui.SmallButton(UiText.Get("移除") + $"##contact-{c.From}-{c.To}"))
                {
                    EnsureCellCommitReady();
                    ChangeContact(owner, animation, clip, chain, c.From, c.To, null, true, true);
                    return;
                }
            }
        }
        finally { ImGui.TreePop(); }
    }
}

using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Animation;

/// <summary>分件人偶的拓扑。关节枢轴由模型作者设置，绑定仅修改父子关系。</summary>
internal static class HumanRig
{
    internal sealed record Role(string Key, string Label, string Parent, bool Optional = false,
        string? Alias = null, bool Joint = false);
    internal sealed record Link(Role Role, SceneObject? Model, SceneObject? Parent, string? Error,
        string? Warning, StableId? PreviousParent)
    {
        public bool Reparent => Model != null && Parent != null && Parent.Id != PreviousParent;
    }
    internal sealed record Plan(SceneObject Root, List<Link> Links, List<string> Issues)
    {
        public readonly Dictionary<string, SceneObject[]> Ambiguous = new();
        public int Changes => Links.Count(link => link.Reparent);
        public bool Ready => Issues.Count == 0;
    }

    internal static readonly Role[] Roles = BuildRoles().ToArray();

    private static IEnumerable<Role> BuildRoles()
    {
        yield return new("spine", "脊柱", "pelvis", true);
        yield return new("chest", "胸腔", "spine", Alias: "torso");
        yield return new("neck", "颈部", "chest", true);
        yield return new("head", "头部", "neck");
        foreach (var (side, label) in new[] { ("left", "左"), ("right", "右") })
        {
            yield return new(side + "Clavicle", label + "锁骨", "chest", true, side + "Shoulder");
            yield return new(side + "UpperArm", label + "上臂", side + "Clavicle", Alias: side + "Arm");
            yield return new(side + "Forearm", label + "前臂", side + "UpperArm", Alias: side + "LowerArm", Joint: true);
            yield return new(side + "Hand", label + "手", side + "Forearm", Joint: true);
            foreach (var (key, finger) in new[] { ("Thumb", "拇指"), ("Index", "食指"), ("Middle", "中指"),
                         ("Ring", "无名指"), ("Little", "小指") })
                yield return new(side + key, label + finger, side + "Hand", true);
            yield return new(side + "Thigh", label + "大腿", "pelvis", Alias: side + "UpperLeg");
            yield return new(side + "Shin", label + "小腿", side + "Thigh", Alias: side + "LowerLeg", Joint: true);
            yield return new(side + "Foot", label + "脚", side + "Shin", Joint: true);
            yield return new(side + "Toe", label + "脚尖", side + "Foot", true, side + "Toes");
        }
    }

    private static string Key(string name) => string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    // 绑定与动作库使用同一张词表。只认完整词，不将 Hand_End 或 Headpiece 等附件猜成骨骼。
    private static readonly Dictionary<string, string> RoleNames = BuildNames();

    private static Dictionary<string, string> BuildNames()
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var role in Roles)
        {
            void Add(string name) => names[Key(name)] = role.Key;
            Add(role.Label);
            Add(role.Key);
            if (role.Alias != null) Add(role.Alias);
            var side = role.Key.StartsWith("left", StringComparison.Ordinal) ? "left" :
                role.Key.StartsWith("right", StringComparison.Ordinal) ? "right" : "";
            var stem = role.Key[side.Length..];
            string[] extra = stem switch
            {
                "spine" => ["脊椎"],
                "chest" => ["胸部", "上身", "spine2"],
                "neck" => ["脖子"],
                "head" => ["头"],
                "Clavicle" => ["肩膀"],
                "UpperArm" => ["大臂"],
                "Forearm" => ["小臂"],
                "Hand" => ["手掌", "palm"],
                "Little" => ["pinky"],
                "Thigh" => ["UpLeg"],
                "Shin" => ["Leg", "Calf"],
                "Foot" => ["足"],
                "Toe" => ["ToeBase", "脚趾"],
                _ => []
            };
            if (side.Length == 0)
            {
                foreach (var word in extra) Add(word);
                continue;
            }
            foreach (var word in extra.Append(stem).Append(role.Alias?[side.Length..] ?? stem))
            {
                if (word[0] > 127) { Add(role.Label[0] + word); continue; }
                Add(side + word);
                Add(word + side);
                Add(side[0] + word);
                Add(word + side[0]);
            }
        }
        return names;
    }

    internal static string? MatchRole(string localName) => RoleNames.GetValueOrDefault(Key(localName));

    internal static string Prefix(string name)
    {
        foreach (var suffix in new[] { "骨盆", "髋部", "pelvis", "hips" })
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return name[..^suffix.Length];
        return "";
    }

    // 显式指定按 ID 或完整名称匹配；自动匹配忽略大小写和分隔符，绝不猜测歧义对象。
    internal static Plan Resolve(SceneObject root, SceneObject[] models, string prefix,
        IReadOnlyDictionary<string, string?> overrides, HashSet<StableId> foreign, bool detachedOnly)
    {
        var ids = models.ToDictionary(model => model.Id);
        var exact = models.ToLookup(model => model.Name, StringComparer.Ordinal);
        var automatic = models.Where(m => m != root && !foreign.Contains(m.Id) &&
                m.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToLookup(m => MatchRole(m.Name[prefix.Length..]));
        var resolved = new Dictionary<string, SceneObject?> { ["pelvis"] = root };
        var used = new HashSet<StableId> { root.Id };
        var plan = new Plan(root, [], []);
        foreach (var role in Roles)
        {
            var parent = resolved[role.Parent];
            SceneObject? model = null;
            string? error = null;
            string? warning = null;
            if (overrides.TryGetValue(role.Key, out var manual))
            {
                if (manual != null)
                {
                    if (StableId.TryParse(manual, out var id)) model = ids.GetValueOrDefault(id);
                    else
                    {
                        var named = exact[manual].ToArray();
                        if (named.Length == 1) model = named[0];
                        if (named.Length > 1)
                        {
                            plan.Ambiguous[role.Key] = named;
                            error = UiText.Get("同名部件，请指定对象 ID");
                        }
                    }
                    if (model is null) error ??= UiText.Get("找不到指定部件");
                    else if (MatchRole(model.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? model.Name[prefix.Length..] : model.Name) is { } actual && actual != role.Key)
                        warning = UiText.Get("命名与部位不符，请核对映射");
                }
            }
            else
            {
                var candidates = automatic[role.Key].ToArray();
                if (candidates.Length > 1)
                {
                    plan.Ambiguous[role.Key] = candidates;
                    error = UiText.Get("同名部件，请指定对象 ID");
                }
                else if (candidates.Length == 1) model = candidates[0];
            }

            if (model is null && !role.Optional) error ??= UiText.Get("缺少必需部件");
            if (model != null)
            {
                if (!used.Add(model.Id)) error = UiText.Get("同一对象不能绑定多个部位");
                else if (role.Joint && parent != null && model.Transform.Grid.Position == parent.Transform.Grid.Position)
                    error = UiText.Get("相邻 IK 枢轴重合，请先调整枢轴");
                else if (detachedOnly && model.ParentId.HasValue && parent != null && model.ParentId != parent.Id)
                    error = UiText.Get("已有父级，请核对后关闭保护或调整映射");
            }
            if (error != null) plan.Issues.Add(UiText.Get(role.Label) + " · " + error);
            resolved[role.Key] = model ?? (role.Optional ? parent : null);
            plan.Links.Add(new(role, model, parent, error, warning, model?.ParentId));
        }
        return plan;
    }
}

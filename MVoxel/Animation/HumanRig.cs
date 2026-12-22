using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Animation;

/// <summary>分件人偶的拓扑。关节枢轴由模型作者设置，绑定仅修改父子关系。</summary>
internal static class HumanRig
{
    internal sealed record Role(string Key, string Label, string Parent, bool Optional = false,
        string? Alias = null, bool Joint = false);
    internal sealed record Link(Role Role, SceneObject? Model, SceneObject? Parent, string? Error);
    internal sealed record Plan(SceneObject Root, List<Link> Links, List<string> Issues)
    {
        public int Changes => Links.Count(link => link.Model is not null && link.Parent?.Id != link.Model.ParentId);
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

    internal static string Prefix(string name)
    {
        foreach (var suffix in new[] { "骨盆", "pelvis", "hips" })
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return name[..^suffix.Length];
        return "";
    }

    // 显式指定按 ID 或完整名称匹配；自动匹配忽略大小写和分隔符，绝不猜测歧义对象。
    internal static Plan Resolve(SceneObject root, SceneObject[] models, string prefix,
        IReadOnlyDictionary<string, string?> overrides)
    {
        var ids = models.ToDictionary(model => model.Id);
        var exact = models.ToLookup(model => model.Name, StringComparer.Ordinal);
        var automatic = models.Where(m => m != root && m.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToLookup(m => Key(m.Name[prefix.Length..]));
        var resolved = new Dictionary<string, SceneObject?> { ["pelvis"] = root };
        var used = new HashSet<StableId> { root.Id };
        var plan = new Plan(root, [], []);
        foreach (var role in Roles)
        {
            var parent = resolved[role.Parent];
            SceneObject? model = null;
            string? error = null;
            if (overrides.TryGetValue(role.Key, out var manual))
            {
                if (manual != null)
                {
                    if (StableId.TryParse(manual, out var id)) model = ids.GetValueOrDefault(id);
                    else
                    {
                        var named = exact[manual].Take(2).ToArray();
                        if (named.Length == 1) model = named[0];
                        if (named.Length > 1) error = UiText.Get("同名部件，请指定对象 ID");
                    }
                    if (model is null) error ??= UiText.Get("找不到指定部件");
                }
            }
            else
            {
                var matches = automatic[role.Label].Concat(automatic[Key(role.Key)]);
                if (role.Alias is { } alias) matches = matches.Concat(automatic[Key(alias)]);
                var candidates = matches.Take(2).ToArray();
                if (candidates.Length > 1) error = UiText.Get("同名部件，请指定对象 ID");
                else if (candidates.Length == 1) model = candidates[0];
            }

            if (model is null && !role.Optional) error ??= UiText.Get("缺少必需部件");
            if (model != null)
            {
                if (!used.Add(model.Id)) error = UiText.Get("同一对象不能绑定多个部位");
                else if (role.Joint && parent != null && model.Transform.Grid.Position == parent.Transform.Grid.Position)
                    error = UiText.Get("相邻 IK 枢轴重合，请先调整枢轴");
            }
            if (error != null) plan.Issues.Add(UiText.Get(role.Label) + " · " + error);
            resolved[role.Key] = model ?? (role.Optional ? parent : null);
            plan.Links.Add(new(role, model, parent, error));
        }
        return plan;
    }
}

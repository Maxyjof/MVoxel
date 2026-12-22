using System.Numerics;
using System.Text.Json.Serialization;

namespace MVoxel.Animation;

public enum AnimationInterpolation
{
    Step,
    Linear,
    Smooth,
    Bezier
}

public enum AnimationTransitionSide
{
    Left,
    Right,
    Both
}

public sealed class AnimationCurve
{
    public AnimationInterpolation Mode { get; set; } = AnimationInterpolation.Linear;
    public float LeftTangent { get; set; } = 1F;
    public float RightTangent { get; set; } = 1F;

    internal void Normalize()
    {
        if (!Enum.IsDefined(Mode)) Mode = AnimationInterpolation.Linear;
        LeftTangent = float.IsFinite(LeftTangent) ? Math.Clamp(LeftTangent, -4F, 4F) : 1F;
        RightTangent = float.IsFinite(RightTangent) ? Math.Clamp(RightTangent, -4F, 4F) : 1F;
    }
}

public sealed class AnimationKeyframe
{
    public int Frame { get; set; }
    public string ObjectId { get; set; } = string.Empty;
    public string ComponentType { get; set; } = string.Empty;
    public string Parameter { get; set; } = string.Empty;
    public float[] Values { get; set; } = [];
    // 保留整数格的精确坐标，避免大场景远离原点后相邻帧落到同一格。
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long[]? GridPosition { get; set; }
    public string SnapshotAsset { get; set; } = string.Empty;
    public bool SnapshotLocal { get; set; }
    public AnimationCurve LeftCurve { get; set; } = new();
    public AnimationCurve RightCurve { get; set; } = new();
    public AnimationTransitionSide TransitionSide { get; set; } = AnimationTransitionSide.Both;
}

public sealed class AnimationClip
{
    public string Name { get; set; } = UiText.Get("动画片段");
    public string RootObjectId { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DynamicsLink>? DynamicsLinks { get; set; }
    public const int DefaultFrameRate = 30;
    public int FrameRate { get; set; } = DefaultFrameRate;
    public int LengthFrames { get; set; } = DefaultFrameRate * 2;
    public List<AnimationKeyframe> Keyframes { get; set; } = [];
    public List<IkContact> IkContacts { get; set; } = [];
    public HashSet<string> VisibleParameters { get; set; } = new(StringComparer.Ordinal);

    public void Normalize()
    {
        Name ??= UiText.Get("动画片段");
        RootObjectId ??= string.Empty;
        Keyframes ??= [];
        IkContacts ??= [];
        IkContacts.RemoveAll(contact => contact is null || !contact.Valid);
        VisibleParameters ??= new HashSet<string>(StringComparer.Ordinal);
        FrameRate = Math.Clamp(FrameRate, 1, 240);
        LengthFrames = Math.Clamp(LengthFrames, 1, 1_000_000);
        // 缩短片段只改变播放区间。长度以外的关键帧保留在资产中，再次延长即可恢复。
        Keyframes.RemoveAll(key => key is null || key.Frame is < 0 or > 1_000_000);
        foreach (var key in Keyframes)
        {
            key.ObjectId ??= string.Empty;
            key.ComponentType ??= string.Empty;
            key.Parameter ??= string.Empty;
            key.Values ??= [];
            key.SnapshotAsset = key.SnapshotAsset?.Replace('\\', '/') ?? string.Empty;
            key.LeftCurve ??= new AnimationCurve();
            key.RightCurve ??= new AnimationCurve();
            key.LeftCurve.Normalize();
            key.RightCurve.Normalize();
            if (!Enum.IsDefined(key.TransitionSide)) key.TransitionSide = AnimationTransitionSide.Both;
        }
        VisibleParameters.RemoveWhere(string.IsNullOrWhiteSpace);
    }
}

public sealed record AnimationComponentData
{
    public string ClipAsset { get; set; } = string.Empty;
    public bool Playing { get; set; }
    public bool Loop { get; set; } = true;
    public float Speed { get; set; } = 1F;
    public int CurrentFrame { get; set; }
    public bool Recording { get; set; }
    public double PlaybackTimeSeconds { get; set; }

    public AnimationComponentData Normalize()
    {
        ClipAsset = ClipAsset?.Replace('\\', '/') ?? string.Empty;
        Speed = float.IsFinite(Speed) ? Math.Clamp(Speed, -8F, 8F) : 1F;
        CurrentFrame = Math.Clamp(CurrentFrame, 0, 1_000_000);
        if (!double.IsFinite(PlaybackTimeSeconds) || PlaybackTimeSeconds < 0) PlaybackTimeSeconds = 0;
        return this;
    }
}

public static class AnimationValueCodec
{
    public static float[] FromVector(Vector3 value) => [value.X, value.Y, value.Z];
    public static Vector3 ToVector(IReadOnlyList<float> values) => new(values.Count > 0 ? values[0] : 0F, values.Count > 1 ? values[1] : 0F, values.Count > 2 ? values[2] : 0F);
}

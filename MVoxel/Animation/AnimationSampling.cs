using System.Numerics;
using System.Runtime.CompilerServices;
using MVoxel.Core;

namespace MVoxel.Animation;

/// <summary>轨道按帧排序并缓存到只读片段的生命周期，随机拖帧与顺序播放走同一条采样路径。</summary>
internal static class AnimationSampling
{
    private static readonly ConditionalWeakTable<AnimationClip, Index> Indices = new();

    internal static Index Tracks(AnimationClip clip) => Indices.GetValue(clip, static source => new Index(source));

    internal sealed class Index
    {
        private readonly Dictionary<StableId, Track[]> _byObject = [];
        private StableId Root { get; }
        internal IEnumerable<Track> AllTracks => _byObject.Values.SelectMany(tracks => tracks);
        internal List<StableId> IkEnds { get; } = [];

        internal Index(AnimationClip clip)
        {
            foreach (var group in clip.Keyframes.Where(key => key.Frame <= clip.LengthFrames && IsUsable(key))
                         .GroupBy(key => StableId.TryParse(key.ObjectId, out var id) ? id : StableId.Empty))
            {
                if (group.Key == StableId.Empty) continue;
                if (group.Any(k => k.Parameter == "IkTarget")) IkEnds.Add(group.Key);
                _byObject.Add(group.Key, group.GroupBy(key => (key.ComponentType, key.Parameter))
                    .Select(keys => new Track(keys.Key.ComponentType, keys.Key.Parameter,
                        keys.GroupBy(key => key.Frame).OrderBy(frame => frame.Key).Select(frame => frame.Last()).ToArray())).ToArray());
            }
            if (StableId.TryParse(clip.RootObjectId, out var root)) Root = root;
        }

        internal Track[] ForTarget(StableId root, StableId id)
        {
            if (root != id && id == Root) return [];
            return _byObject.GetValueOrDefault(root == id && Root != StableId.Empty ? Root : id) ?? [];
        }

        private static bool IsUsable(AnimationKeyframe key)
        {
            var count = (key.ComponentType, key.Parameter) switch
            {
                ("VoxelModel", "VoxelData") => 0,
                ("IK", "IkTarget" or "IkPole") when key.GridPosition is { Length: 3 } => 3,
                ("Transform", "Position" or "Rotation") or ("Light", "Color") or ("VoxelModel", "Scale") => 3,
                ("Transform", "Quaternion") => 4,
                ("Transform", "GridRotation") => 9,
                ("Object", "Visible") or ("Light", "Intensity") or ("Camera", "FieldOfView" or "FocalLength") => 1,
                _ => -1
            };
            if (count == 0) return !string.IsNullOrWhiteSpace(key.SnapshotAsset);
            if (count != key.Values.Length || !key.Values.All(float.IsFinite)) return false;
            if (key.Parameter != "Quaternion") return true;
            var length = ReadQuaternion(key.Values).LengthSquared();
            return float.IsFinite(length) && length >= 1e-8F;
        }
    }

    internal sealed record Track(string Component, string Parameter, AnimationKeyframe[] Keys)
    {
        internal bool HasGridPosition { get; } = (Parameter is "Position" or "IkTarget" or "IkPole") &&
            Keys.Any(k => k.GridPosition is { Length: 3 });

        // 上界查找，同一帧重复写入时采用最后一个键，离散轨道永远不提前切换。
        internal AnimationKeyframe? At(double frame, out AnimationKeyframe next)
        {
            var lo = 0;
            var hi = Keys.Length;
            while (lo < hi)
            {
                var mid = lo + (hi - lo) / 2;
                if (Keys[mid].Frame <= frame) lo = mid + 1;
                else hi = mid;
            }
            next = Keys[Math.Min(lo, Keys.Length - 1)];
            return lo == 0 ? null : Keys[lo - 1];
        }

        internal VoxelCoord64 SampleGridPosition(double frame)
        {
            var a = At(frame, out var b) ?? b;
            var t = a.Frame == b.Frame ? 0 : Progress(a, b, (float)((frame - a.Frame) / (b.Frame - a.Frame)));
            static long Read(AnimationKeyframe key, int axis) => key.GridPosition is { Length: 3 } exact
                ? exact[axis] : checked((long)MathF.Round(key.Values[axis]));
            long Axis(int i)
            {
                var from = Read(a, i);
                if (t == 0) return from;
                var to = Read(b, i);
                if (t == 1) return to;
                return checked((long)decimal.Round(from + ((decimal)to - from) * (decimal)(double)t));
            }
            return new VoxelCoord64(Axis(0), Axis(1), Axis(2));
        }

        internal float[] Sample(double frame)
        {
            var previous = At(frame, out var next) ?? next;
            if (previous.Frame == next.Frame || Parameter is "GridRotation" or "Visible") return previous.Values;
            var t = Progress(previous, next, (float)((frame - previous.Frame) / (next.Frame - previous.Frame)));
            var from = previous.Values;
            var to = next.Values;
            if (t == 0) return from;
            if (t == 1) return to;
            if (Parameter == "Quaternion")
            {
                var rotation = Quaternion.Normalize(Quaternion.Slerp(
                    Quaternion.Normalize(ReadQuaternion(from)), Quaternion.Normalize(ReadQuaternion(to)), t));
                return [rotation.X, rotation.Y, rotation.Z, rotation.W];
            }
            var result = new float[from.Length];
            for (var i = 0; i < result.Length; i++)
            {
                var value = from[i] + ((double)to[i] - from[i]) * t;
                result[i] = (float)Math.Clamp(value, -float.MaxValue, float.MaxValue);
            }
            return result;
        }
    }

    internal static Quaternion ReadQuaternion(float[] v) => new(v[0], v[1], v[2], v[3]);

    private static AnimationInterpolation Outgoing(AnimationKeyframe key) =>
        key.TransitionSide == AnimationTransitionSide.Left ? AnimationInterpolation.Linear : key.RightCurve.Mode;

    private static AnimationInterpolation Incoming(AnimationKeyframe key) =>
        key.TransitionSide == AnimationTransitionSide.Right ? AnimationInterpolation.Linear : key.LeftCurve.Mode;

    internal static bool CanMatchSpeed(AnimationKeyframe a, AnimationKeyframe b, AnimationKeyframe c) =>
        b.Parameter is not ("GridRotation" or "Visible" or "VoxelData") &&
        Outgoing(a) != AnimationInterpolation.Step && Incoming(b) != AnimationInterpolation.Step &&
        Outgoing(b) != AnimationInterpolation.Step && Incoming(c) != AnimationInterpolation.Step;

    // 仅对可编辑副本求值。采样器已经过滤播放范围外的键，并按同帧最后一个有效键建立轨道。
    internal static int MatchSpeeds(AnimationClip copy, Func<AnimationKeyframe, bool> selected)
    {
        var count = 0;
        foreach (var track in new Index(copy).AllTracks)
        {
            var keys = track.Keys;
            for (var i = 1; i < keys.Length - 1; i++)
            {
                var a = keys[i - 1];
                var b = keys[i];
                var c = keys[i + 1];
                if (!selected(b) || !CanMatchSpeed(a, b, c)) continue;
                var left = Displacement(a, b);
                var right = Displacement(b, c);
                static double Dot(Double3 x, Double3 y) => x.X * y.X + x.Y * y.Y + x.Z * y.Z;
                var incoming = Math.Sqrt(Dot(left, left)) / (b.Frame - a.Frame);
                var outgoing = Math.Sqrt(Dot(right, right)) / (c.Frame - b.Frame);
                // 两侧平均速率的调和平均值除以各自速率，进度斜率始终在 0–2。停顿或急转处平滑停下。
                var factor = Dot(left, right) > 0 ? 2 / (incoming + outgoing) : 0;
                b.TransitionSide = AnimationTransitionSide.Both;
                b.LeftCurve.Mode = b.RightCurve.Mode = AnimationInterpolation.Bezier;
                b.LeftCurve.RightTangent = (float)(factor * outgoing);
                b.RightCurve.LeftTangent = (float)(factor * incoming);
                count++;
            }
        }
        return count;
    }

    private static Double3 Displacement(AnimationKeyframe a, AnimationKeyframe b)
    {
        if (a.Parameter == "Quaternion")
        {
            // 以最短弧的旋转向量衡量角位移，与 Slerp 的四元数符号约定一致。
            var start = Quaternion.Normalize(ReadQuaternion(a.Values));
            var end = Quaternion.Normalize(ReadQuaternion(b.Values));
            if (Quaternion.Dot(start, end) < 0) end = -end;
            var delta = end * Quaternion.Conjugate(start);
            var axis = new Vector3(delta.X, delta.Y, delta.Z);
            var length = axis.Length();
            if (length == 0) return Double3.Zero;
            var scale = 2 * Math.Atan2(length, delta.W) / length;
            return new(axis.X * scale, axis.Y * scale, axis.Z * scale);
        }
        if (a.Parameter == "Position" && a.GridPosition is { Length: 3 } from && b.GridPosition is { Length: 3 } to)
        {
            // 先在精确坐标上作差，避免远离原点时相邻两格得到零距离。
            double Axis(int i) => (double)((decimal)to[i] - from[i]);
            return new(Axis(0), Axis(1), Axis(2));
        }
        double Difference(int i) => (double)b.Values[i] - a.Values[i];
        return a.Values.Length == 1 ? new(Difference(0), 0, 0) : new(Difference(0), Difference(1), Difference(2));
    }

    /// <summary>横坐标取等分控制点的三次贝塞尔，端点斜率可独立控制。负切线允许越过端点。</summary>
    internal static float Progress(AnimationKeyframe previous, AnimationKeyframe next, float t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        var outgoing = Outgoing(previous);
        var incoming = Incoming(next);
        if (outgoing == AnimationInterpolation.Step || incoming == AnimationInterpolation.Step) return 0;
        if (outgoing == AnimationInterpolation.Linear && incoming == AnimationInterpolation.Linear) return t;

        static float Slope(AnimationInterpolation mode, float tangent) => mode switch
        {
            AnimationInterpolation.Smooth => 0,
            AnimationInterpolation.Bezier => tangent,
            _ => 1
        };
        var start = Slope(outgoing, previous.RightCurve.LeftTangent);
        var end = Slope(incoming, next.LeftCurve.RightTangent);
        var u = 1 - t;
        return t * (u * u * start + u * t * (3 - end) + t * t);
    }
}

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

        internal Index(AnimationClip clip)
        {
            foreach (var group in clip.Keyframes.Where(key => key.Frame <= clip.LengthFrames && IsUsable(key))
                         .GroupBy(key => StableId.TryParse(key.ObjectId, out var id) ? id : StableId.Empty))
            {
                if (group.Key == StableId.Empty) continue;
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
        internal bool HasGridPosition { get; } = Parameter == "Position" && Keys.Any(k => k.GridPosition is { Length: 3 });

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

    /// <summary>横坐标取等分控制点的三次贝塞尔，端点斜率可独立控制。负切线允许越过端点。</summary>
    internal static float Progress(AnimationKeyframe previous, AnimationKeyframe next, float t)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;
        var outgoing = previous.TransitionSide == AnimationTransitionSide.Left ? AnimationInterpolation.Linear : previous.RightCurve.Mode;
        var incoming = next.TransitionSide == AnimationTransitionSide.Right ? AnimationInterpolation.Linear : next.LeftCurve.Mode;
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

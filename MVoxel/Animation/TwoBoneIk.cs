using System.Numerics;
using MVoxel.Core;
using MVoxel.Scene;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Animation;

/// <summary>用世界格坐标求两段刚性链的目标姿势。只在最终放置时吸附到整格。</summary>
internal static class TwoBoneIk
{
    internal readonly record struct Pose(VoxelCoord64 Joint, VoxelCoord64 End,
        Quaternion UpperDelta, Quaternion LowerDelta, bool Clamped);

    internal static Vec Difference(VoxelCoord64 a, VoxelCoord64 b) =>
        new((double)((decimal)a.X - b.X), (double)((decimal)a.Y - b.Y), (double)((decimal)a.Z - b.Z));

    internal static VoxelCoord64 Offset(VoxelCoord64 p, Vec delta) =>
        new(checked(p.X + (long)Math.Round(delta.X)), checked(p.Y + (long)Math.Round(delta.Y)),
            checked(p.Z + (long)Math.Round(delta.Z)));

    internal static Vec Rotate(Vec v, Quaternion q)
    {
        var axis = new Vec(q.X, q.Y, q.Z);
        var t = 2.0 * Vec.Cross(axis, v);
        return v + q.W * t + Vec.Cross(axis, t);
    }

    private static Vec Perpendicular(Vec direction, Vec preferred, Vec rest = default)
    {
        var projected = preferred - direction * Vec.Dot(direction, preferred);
        if (projected.LengthSquared > 1e-16 * preferred.LengthSquared) return projected.Normalized();
        // 弯向点落在目标轴上时优先保留原来的肘平面，避免弯曲突跳到世界轴。
        projected = rest - direction * Vec.Dot(direction, rest);
        if (projected.LengthSquared > 1e-16 * rest.LengthSquared) return projected.Normalized();
        var axis = Math.Abs(direction.Y) < .9 ? Vec.UnitY : Vec.UnitX;
        return (axis - direction * Vec.Dot(direction, axis)).Normalized();
    }

    private static Quaternion Swing(Vec from, Vec to, Vec bend)
    {
        var a = from.Normalized();
        var b = to.Normalized();
        var axis = Vec.Cross(a, b);
        var cos = Math.Clamp(Vec.Dot(a, b), -1, 1);
        if (axis.LengthSquared < 1e-22)
        {
            if (cos > 0) return Quaternion.Identity;
            axis = Perpendicular(a, bend);
            return new Quaternion((float)axis.X, (float)axis.Y, (float)axis.Z, 0);
        }
        var angle = Math.Atan2(axis.Length, cos);
        axis = axis.Normalized();
        return Quaternion.CreateFromAxisAngle(new Vector3((float)axis.X, (float)axis.Y, (float)axis.Z), (float)angle);
    }

    internal static Pose Solve(TwoBoneBinding binding, VoxelCoord64 root, VoxelCoord64 target, VoxelCoord64 pole)
    {
        var upper = Difference(binding.UpperVector, default);
        var lower = Difference(binding.LowerVector, default);
        double a = upper.Length, b = lower.Length;
        if (a == 0 || b == 0)
            throw new InvalidOperationException(UiText.Get("相邻关节不能重合，请调整模型枢轴。"));
        var goal = Difference(target, root);
        var direction = goal.LengthSquared > 0 ? goal.Normalized() :
            (upper + lower).LengthSquared > 0 ? (upper + lower).Normalized() : upper.Normalized();
        var side = Perpendicular(direction, Difference(pole, root), upper);
        double d = Math.Clamp(goal.Length, Math.Abs(a - b), a + b);
        // 目标在根部且两段等长时可完全折叠，弯曲参考点直接决定肘部方向。
        var along = d == 0 ? 0 : Math.Clamp(((a - b) * (a + b) / d + d) * .5, -a, a);
        var joint = d == 0 && pole != root ? Difference(pole, root).Normalized() * a :
            direction * along + side * Math.Sqrt(Math.Max(0, (a - along) * (a + along)));
        var end = direction * d;
        var first = Swing(upper, joint, side);
        var second = Quaternion.Normalize(Swing(Rotate(lower, first), end - joint, side) * first);
        bool clamped = d != goal.Length;
        return new(Offset(root, joint), clamped ? Offset(root, end) : target, first, second, clamped);
    }
}

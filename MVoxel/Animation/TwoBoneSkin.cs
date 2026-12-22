using System.Numerics;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Animation;

/// <summary>以中间关节为共同旋转中心。保留原始体素值，不对颜色和材质槽做数值插值。</summary>
internal static class TwoBoneSkin
{
    internal const int MaxRadius = 64;

    internal static double AutomaticWeight(double distance, int radius)
    {
        if (radius <= 0 || distance >= radius) return 0;
        var t = 1 - distance / radius;
        return .5 * t * t * (3 - 2 * t);
    }

    // 输入坐标相对静止姿势部件枢轴；输出相对求解后的中间关节。
    // 共用球面插值避免直线混合矩阵在大角度弯曲时压扁关节。
    internal static VoxelWorld Deform(VoxelWorld rest, VoxelCoord64 pivot, VoxelCoord64 restJoint,
        TwoBoneIk.Pose pose, bool lower, int radius, IkWeightPoint[]? painted)
    {
        var overrides = new Dictionary<VoxelCoord64, float>();
        if (painted != null)
            foreach (var point in painted)
                if (point.Lower == lower && float.IsFinite(point.OtherWeight))
                    overrides[point.Offset] = Math.Clamp(point.OtherWeight, 0, 1);
        var output = new VoxelWorld();
        var distances = new Dictionary<VoxelCoord64, (double Distance, VoxelCoord64 Source)>(rest.OccupiedVoxelCount);
        var own = lower ? pose.LowerDelta : pose.UpperDelta;
        var other = lower ? pose.UpperDelta : pose.LowerDelta;
        foreach (var (point, value) in rest.EnumerateOccupied())
        {
            var offset = new VoxelCoord64(checked(point.X - pivot.X), checked(point.Y - pivot.Y), checked(point.Z - pivot.Z));
            var v = TwoBoneIk.Difference(point, restJoint);
            var weight = overrides.TryGetValue(offset, out var manual) ? manual : (float)AutomaticWeight(v.Length, radius);
            var rotation = weight > 0 ? Quaternion.Normalize(Quaternion.Slerp(own, other, weight)) : own;
            var moved = TwoBoneIk.Rotate(v, rotation);
            var nearest = TwoBoneIk.Offset(pose.Joint, moved);
            // 最近格保留细线。再回采旋转小立方体覆盖的其余格心，减少斜边断裂。
            var difference = TwoBoneIk.Difference(nearest, pose.Joint) - moved;
            Put(nearest, difference.LengthSquared, point, value);
            if (difference.LengthSquared < 1e-12) continue;
            var inverse = Quaternion.Conjugate(rotation);
            for (int n = 1; n < 8; n++)
            {
                int x = (n & 1) == 0 ? 0 : -Math.Sign(difference.X);
                int y = (n & 2) == 0 ? 0 : -Math.Sign(difference.Y);
                int z = (n & 4) == 0 ? 0 : -Math.Sign(difference.Z);
                if (((n & 1) != 0 && x == 0) || ((n & 2) != 0 && y == 0) || ((n & 4) != 0 && z == 0)) continue;
                var delta = difference + new Vec(x, y, z);
                if (delta.LengthSquared > .750001) continue;
                var local = TwoBoneIk.Rotate(delta, inverse);
                if (Math.Abs(local.X) > .500001 || Math.Abs(local.Y) > .500001 || Math.Abs(local.Z) > .500001) continue;
                Put(new(checked(nearest.X + x), checked(nearest.Y + y), checked(nearest.Z + z)),
                    delta.LengthSquared, point, value);
            }
        }
        return output;

        void Put(VoxelCoord64 dest, double distance, VoxelCoord64 source, VoxelValue value)
        {
            if (distances.TryGetValue(dest, out var old) && (old.Distance < distance ||
                (old.Distance == distance && (old.Source.X, old.Source.Y, old.Source.Z).CompareTo((source.X, source.Y, source.Z)) <= 0)))
                return;
            distances[dest] = (distance, source);
            output.Set(dest, value);
        }
    }
}

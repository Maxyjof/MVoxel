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
    private static readonly VoxelCoord64[] Faces =
    [
        new(1, 0, 0), new(-1, 0, 0), new(0, 1, 0), new(0, -1, 0), new(0, 0, 1), new(0, 0, -1)
    ];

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
        if (pose.UpperDelta == Quaternion.Identity && pose.LowerDelta == Quaternion.Identity)
            return rest.CloneShifted(checked(pose.Joint.X - restJoint.X), checked(pose.Joint.Y - restJoint.Y),
                checked(pose.Joint.Z - restJoint.Z));

        var overrides = new Dictionary<VoxelCoord64, float>();
        if (painted != null)
            foreach (var point in painted)
                if (point.Lower == lower && float.IsFinite(point.OtherWeight))
                    overrides[point.Offset] = Math.Clamp(point.OtherWeight, 0, 1);
        var output = new VoxelWorld();
        var writer = output.CreateBulkWriter();
        var distances = new Dictionary<VoxelCoord64, (int Distance, VoxelCoord64 Source)>(rest.OccupiedVoxelCount);
        var own = lower ? pose.LowerDelta : pose.UpperDelta;
        var other = lower ? pose.UpperDelta : pose.LowerDelta;
        // 同一整数距离平方的自动权重和转动相同。缓存仅在这次采样内有效。
        radius = Math.Clamp(radius, 0, MaxRadius);
        int radiusSquared = radius * radius;
        var rotations = new Quaternion[radiusSquared];
        bool blended = false;
        foreach (var (point, value) in rest.EnumerateOccupied())
        {
            var v = TwoBoneIk.Difference(point, restJoint);
            Quaternion rotation;
            if (overrides.Count > 0 && overrides.TryGetValue(Offset(point), out var manual))
                rotation = Blend(manual);
            else
            {
                blended |= v.LengthSquared < radiusSquared;
                rotation = AutomaticRotation(v.LengthSquared);
            }
            var moved = TwoBoneIk.Rotate(v, rotation);
            var nearest = TwoBoneIk.Offset(pose.Joint, moved);
            // 最近格保留细线。再回采旋转小立方体覆盖的其余格心，减少斜边断裂。
            var difference = new Vec(Math.Round(moved.X), Math.Round(moved.Y), Math.Round(moved.Z)) - moved;
            var inverse = Quaternion.Conjugate(rotation);
            // 确实覆盖目标格心的源格优先，最近格兜底只在没有覆盖时保留细线。
            var distance = difference.LengthSquared;
            bool covered = distance <= .25 || Inside(TwoBoneIk.Rotate(difference, inverse));
            Put(nearest, covered ? distance : 1 + distance, point, value);
            if (distance < 1e-12) continue;
            for (int n = 1; n < 8; n++)
            {
                int x = (n & 1) == 0 ? 0 : -Math.Sign(difference.X);
                int y = (n & 2) == 0 ? 0 : -Math.Sign(difference.Y);
                int z = (n & 4) == 0 ? 0 : -Math.Sign(difference.Z);
                if (((n & 1) != 0 && x == 0) || ((n & 2) != 0 && y == 0) || ((n & 4) != 0 && z == 0)) continue;
                var delta = difference + new Vec(x, y, z);
                if (delta.LengthSquared > .750001) continue;
                var local = TwoBoneIk.Rotate(delta, inverse);
                if (!Inside(local)) continue;
                Put(new(checked(nearest.X + x), checked(nearest.Y + y), checked(nearest.Z + z)),
                    delta.LengthSquared, point, value);
            }
        }
        if (blended && own != other)
        {
            // 自动过渡只依赖关节距离，旋转不改变该距离，所以可从目标格心精确反求静止位置。
            // 只看首轮覆盖边缘的一层空格，不向新填的格子继续扩张，也不连接分离的部件。
            foreach (var dest in distances.Keys)
            {
                // 只处理关节附近的格子。先做整格减法，避免绝对坐标过大造成的精度损失。
                var d = new Vec(checked(dest.X - pose.Joint.X), checked(dest.Y - pose.Joint.Y),
                    checked(dest.Z - pose.Joint.Z));
                if (d.LengthSquared > (radius + 1) * (radius + 1)) continue;
                foreach (var face in Faces)
                {
                    var relative = d + new Vec(face.X, face.Y, face.Z);
                    if (relative.LengthSquared >= radiusSquared ||
                        !TryOffset(dest, face, out var neighbor) || output.TryGet(neighbor, out _)) continue;
                    var inverse = Quaternion.Conjugate(AutomaticRotation(relative.LengthSquared));
                    var delta = TwoBoneIk.Offset(default, TwoBoneIk.Rotate(relative, inverse));
                    if (TryOffset(restJoint, delta, out var source) && rest.TryGet(source, out var value) &&
                        (overrides.Count == 0 || !overrides.ContainsKey(Offset(source))))
                        writer.Set(neighbor, value);
                }
            }
        }
        return output;

        static bool Inside(Vec v) => Math.Abs(v.X) <= .500001 && Math.Abs(v.Y) <= .500001 && Math.Abs(v.Z) <= .500001;

        // 越过世界边界的回采位置视为空，不能从 long.MaxValue 绕到 long.MinValue。
        static bool TryOffset(VoxelCoord64 p, VoxelCoord64 delta, out VoxelCoord64 result)
        {
            result = p + delta;
            return (result.X < p.X) == (delta.X < 0) && (result.Y < p.Y) == (delta.Y < 0)
                && (result.Z < p.Z) == (delta.Z < 0);
        }

        VoxelCoord64 Offset(VoxelCoord64 p) =>
            new(checked(p.X - pivot.X), checked(p.Y - pivot.Y), checked(p.Z - pivot.Z));

        Quaternion Blend(float weight) => weight > 0 ? Quaternion.Normalize(Quaternion.Slerp(own, other, weight)) : own;

        Quaternion AutomaticRotation(double squared)
        {
            if (squared >= radiusSquared) return own;
            ref var rotation = ref rotations[(int)squared];
            if (rotation == default) rotation = Blend((float)AutomaticWeight(Math.Sqrt(squared), radius));
            return rotation;
        }

        void Put(VoxelCoord64 dest, double distance, VoxelCoord64 source, VoxelValue value)
        {
            // 量化浮点尾差，保持几何等距时的颜色归属与枚举顺序无关。
            int rank = (int)(distance * 1_000_000 + .5);
            if (distances.TryGetValue(dest, out var old) && (old.Distance < rank ||
                (old.Distance == rank && (old.Source.X, old.Source.Y, old.Source.Z).CompareTo((source.X, source.Y, source.Z)) <= 0)))
                return;
            distances[dest] = (rank, source);
            writer.Set(dest, value);
        }
    }
}

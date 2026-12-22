using System.Numerics;
using MVoxel.Core;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Animation;

/// <summary>静止姿势的骨段。位置键决定关节，方向差决定部件旋转，不需要每帧保存模型。</summary>
public sealed record DynamicsLink(string ParentId, string ChildId, long[] RestVector);

internal static class BoneDynamics
{
    // 连续求解使用双精度相对坐标，只在生成位置键时取整。根沿原轨道的相邻采样点插值。
    internal static IEnumerable<VoxelCoord64[]> Bake(VoxelCoord64[] rest, VoxelCoord64[] anchors,
        int fps, int stiffness, int damping, int gravity, int wind, long? floor)
    {
        var steps = Math.Max(1, (120 + fps - 1) / fps);
        var dt = 1d / (steps * fps);
        var drag = Math.Exp(-damping * dt);
        var origin = anchors[0];
        var ground = floor.HasValue ? (double)((decimal)floor.Value - origin.Y) : double.NegativeInfinity;
        var points = rest.Select(p => TwoBoneIk.Difference(p, rest[0])).ToArray();
        var previous = points.ToArray();
        var bones = new Vec[rest.Length];
        for (int i = 1; i < points.Length; ++i)
        {
            bones[i] = points[i] - points[i - 1];
            if (bones[i].LengthSquared < 1)
                throw new InvalidOperationException(UiText.Get("相邻关节不能重合，请调整模型枢轴。"));
        }
        if (points.Any(p => p.Y < ground) || anchors.Any(p => floor.HasValue && p.Y < floor.Value))
            throw new InvalidOperationException(UiText.Get("请将地面设在初始关节和根轨迹下方。"));

        for (int frame = 0; frame < anchors.Length; ++frame)
        {
            if (frame > 0)
            {
                var from = TwoBoneIk.Difference(anchors[frame - 1], origin);
                var delta = TwoBoneIk.Difference(anchors[frame], anchors[frame - 1]);
                for (int step = 1; step <= steps; step++)
                {
                    points[0] = from + delta * ((double)step / steps);
                    var time = (frame - 1d) / fps + step * dt;
                    var external = new Vec(wind * (.65 + .35 * Math.Cos(4 * time)), -gravity, wind * .5 * Math.Sin(5 * time));
                    for (int i = 1; i < points.Length; ++i)
                    {
                        var p = points[i];
                        var parent = points[i - 1];
                        var spring = (parent + bones[i] - p) * stiffness;
                        var predicted = p + (p - previous[i]) * drag + (spring + external) * (dt * dt);
                        previous[i] = p;
                        // 自根向末端单向施加定长约束。碰地时将关节投影到球面与地面的交圆上。
                        var ray = predicted - parent;
                        var radius = bones[i].Length;
                        var offset = ray.LengthSquared < 1e-15 ? bones[i] : ray.Normalized() * radius;
                        if (parent.Y + offset.Y < ground)
                        {
                            var h = ground - parent.Y;
                            var horizontal = new Vec(offset.X, 0, offset.Z);
                            var dir = horizontal.LengthSquared < 1e-15 ? Vec.UnitX : horizontal.Normalized();
                            offset = dir * Math.Sqrt(Math.Max(0, radius * radius - h * h)) + Vec.UnitY * h;
                        }
                        points[i] = parent + offset;
                    }
                }
            }
            var pose = new VoxelCoord64[points.Length];
            pose[0] = anchors[frame];
            for (int i = 1; i < pose.Length; ++i)
            {
                pose[i] = TwoBoneIk.Offset(origin, points[i]);
                if (pose[i] == pose[i - 1])
                    pose[i] = TwoBoneIk.Offset(pose[i - 1], points[i] - points[i - 1]);
            }
            yield return pose;
        }
    }

    internal static Quaternion Swing(Vec rest, Vec pose)
    {
        if (pose.LengthSquared < 1 || rest.LengthSquared < 1) return Quaternion.Identity;
        var from = rest.Normalized();
        var to = pose.Normalized();
        var axis = Vec.Cross(from, to);
        var dot = Math.Clamp(Vec.Dot(from, to), -1, 1);
        if (axis.LengthSquared < 1e-18)
        {
            if (dot > 0) return Quaternion.Identity;
            axis = Vec.Cross(from, Math.Abs(from.Y) < .9 ? Vec.UnitY : Vec.UnitX);
        }
        axis = axis.Normalized();
        return Quaternion.CreateFromAxisAngle(new Vector3((float)axis.X, (float)axis.Y, (float)axis.Z),
            (float)Math.Acos(dot));
    }
}

using System.Numerics;
using MVoxel.Core;
using MVoxel.Voxels;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Animation;

/// <summary>静止姿势的骨段。位置键决定关节，方向差决定部件旋转，不需要每帧保存模型。</summary>
public sealed record DynamicsLink(string ParentId, string ChildId, long[] RestVector);

internal static class BoneDynamics
{
    // 碰撞体和关节共用相对坐标系。边界在最外层体素中心外一格，给落格留足空间。
    internal sealed class BodyCollider(Vec minimum, Vec maximum, Vec[] offsets, VoxelCoord64 origin, VoxelWorld? surface)
    {
        internal int Contacts { get; private set; }
        internal bool Moving => offsets.Any(p => p != offsets[0]);
        internal bool UsesSurface => surface is not null;
        private int _remainingQueries = 4_000_000;

        internal Vec At(int frame, double fraction) => frame == 0 ? offsets[0] :
            offsets[frame - 1] + (offsets[frame] - offsets[frame - 1]) * fraction;

        internal bool Contains(Vec point)
        {
            if (point.X <= minimum.X || point.X >= maximum.X || point.Y <= minimum.Y ||
                point.Y >= maximum.Y || point.Z <= minimum.Z || point.Z >= maximum.Z) return false;
            if (surface is null) return true;
            if (--_remainingQueries < 0)
                throw new InvalidOperationException(UiText.Get("表面碰撞查询超过 400 万次，请缩短片段或减少关节。"));
            return surface.TryGet(TwoBoneIk.Offset(origin, point), out _);
        }

        // 在碰撞体原始网格内逐格检查关节扫过的线段。交叉面次序按 X、Y、Z 固定，
        // 只查询穿过的格子。移动过大时明确中止，不跳过中间障碍。
        private bool Hit(Vec start, Vec end, out Vec center, bool candidate = false)
        {
            center = default;
            for (int k = 0; k < 3; k++)
                if (Math.Max(start[k], end[k]) <= minimum[k] || Math.Min(start[k], end[k]) >= maximum[k])
                    return false;
            center = new Vec(Math.Round(start.X), Math.Round(start.Y), Math.Round(start.Z));
            var last = new Vec(Math.Round(end.X), Math.Round(end.Y), Math.Round(end.Z));
            var ray = end - start;
            for (int n = 0; n <= 96; n++)
            {
                if (Contains(center)) return true;
                if (center == last) return false;
                int axis = -1;
                double t = double.PositiveInfinity;
                for (int k = 0; k < 3; k++)
                {
                    if (center[k] == last[k]) continue;
                    double boundary = center[k] + Math.CopySign(.5, ray[k]);
                    double cross = (boundary - start[k]) / ray[k];
                    if (cross < t) (t, axis) = (cross, k);
                }
                if (axis < 0) break;
                center[axis] += Math.Sign(ray[axis]);
            }
            if (candidate) return true;
            throw new InvalidOperationException(UiText.Get("关节相对碰撞体移动过快，请放慢动作或缩短骨段。"));
        }

        internal Vec Constrain(Vec parent, Vec offset, Vec translation, Vec start, double radius, double ground)
        {
            var basePoint = parent - translation;
            var low = minimum - basePoint;
            var high = maximum - basePoint;
            if (surface is not null)
            {
                if (!Hit(start, basePoint + offset, out var center)) return offset;
                // 退回首个命中体素的外表面，留少量间隔，避免取整时再次落入实体。
                low = center - basePoint - Vec.One * .501;
                high = center - basePoint + Vec.One * .501;
            }
            else if (!Contains(basePoint + offset)) return offset;

            // 在定长球面上，盒外是六个半空间的并集。对每个面求最近的可达圆周点。
            var best = double.PositiveInfinity;
            var result = offset;
            for (int axis = 0; axis < 3; axis++)
            for (int side = 0; side < 2; side++)
            {
                double h = side == 0 ? low[axis] : high[axis];
                if (Math.Abs(h) > radius) continue;
                var r2 = Math.Max(0, radius * radius - h * h);
                var tangent = offset;
                tangent[axis] = 0;
                if (tangent.LengthSquared < 1e-16) tangent = axis == 0 ? Vec.UnitZ : Vec.UnitX;
                var candidate = tangent.Normalized() * Math.Sqrt(r2);
                candidate[axis] = h;
                if (parent.Y + candidate.Y < ground)
                {
                    if (axis == 1) continue;
                    double height = ground - parent.Y;
                    if (height * height > r2) continue;
                    candidate.Y = height;
                    candidate[2 - axis] = Math.CopySign(Math.Sqrt(r2 - height * height), offset[2 - axis]);
                }
                double error = (candidate - offset).LengthSquared;
                if (error >= best) continue;
                if (surface is not null && Hit(start, basePoint + candidate, out _, candidate: true)) continue;
                best = error;
                result = candidate;
            }
            if (surface is not null && !double.IsFinite(best))
            {
                // 窄槽里投影可能同时被相邻格挡住，尝试保留关节相对碰撞体的原先方向。
                var prior = start - basePoint;
                if (prior.LengthSquared > 1e-16)
                {
                    var held = prior.Normalized() * radius;
                    if (parent.Y + held.Y >= ground && !Hit(start, basePoint + held, out _, candidate: true))
                    {
                        Contacts++;
                        return held;
                    }
                }
                throw new InvalidOperationException(UiText.Get("关节无法避开体素表面，请移开碰撞模型或调整骨长。"));
            }
            if (!double.IsFinite(best))
                throw new InvalidOperationException(UiText.Get("关节无法避开碰撞盒，请调整碰撞模型或骨长。"));
            Contacts++;
            return result;
        }
    }

    // 连续求解使用双精度相对坐标，只在生成位置键时取整。根沿原轨道的相邻采样点插值。
    internal static IEnumerable<VoxelCoord64[]> Bake(VoxelCoord64[] rest, VoxelCoord64[] anchors,
        int fps, int stiffness, int damping, int gravity, int wind, long? floor, BodyCollider? body = null)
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
        if (body is not null)
        {
            for (int i = 1; i < points.Length; i++)
                if (body.Contains(points[i] - body.At(0, 0)))
                    throw new InvalidOperationException(body.UsesSurface
                        ? UiText.Get("初始关节位于身体体素内，请先分开。")
                        : UiText.Get("初始关节位于身体碰撞盒内，请先分开。"));
        }

        for (int frame = 0; frame < anchors.Length; ++frame)
        {
            if (frame > 0)
            {
                var from = TwoBoneIk.Difference(anchors[frame - 1], origin);
                var delta = TwoBoneIk.Difference(anchors[frame], anchors[frame - 1]);
                for (int step = 1; step <= steps; step++)
                {
                    points[0] = from + delta * ((double)step / steps);
                    var translation = body?.At(frame, (double)step / steps) ?? default;
                    var priorTranslation = body?.At(frame, (double)(step - 1) / steps) ?? default;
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
                        if (body is not null)
                            offset = body.Constrain(parent, offset, translation, p - priorTranslation, radius, ground);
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
                if (body is { UsesSurface: true } &&
                    body.Contains(TwoBoneIk.Difference(pose[i], origin) - body.At(frame, 1)))
                    throw new InvalidOperationException(UiText.Get("关节无法避开体素表面，请移开碰撞模型或调整骨长。"));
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

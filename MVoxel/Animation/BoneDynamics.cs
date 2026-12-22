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
        internal int GridCorrections { get; private set; }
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

        // 正半径使用体素坐标下的方形余量。线段与扩张盒相切允许通过，穿入才算接触。
        private static bool Clip(double p, double v, double lo, double hi, ref double enter, ref double exit)
        {
            if (v == 0) return p > lo && p < hi;
            double a = (lo - p) / v, b = (hi - p) / v;
            enter = Math.Max(enter, Math.Min(a, b));
            exit = Math.Min(exit, Math.Max(a, b));
            return enter < exit;
        }

        internal bool LinkHit(Vec a, Vec b, int width)
        {
            var v = b - a;
            double enter = 0, exit = 1;
            double margin = surface is null ? width : width - .5;
            int major = 0;
            for (int i = 0; i < 3; i++)
            {
                if (!Clip(a[i], v[i], minimum[i] - margin, maximum[i] + margin, ref enter, ref exit))
                    return false;
                if (Math.Abs(v[i]) > Math.Abs(v[major])) major = i;
            }
            if (surface is null) return true;

            // 沿主轴逐层求交。长斜骨段只检查靠近中心线的窄带，不扫描整块外接盒。
            int u = (major + 1) % 3, w = (major + 2) % 3;
            double h = width + .5;
            static long First(double x, double y, double bound, double pad) =>
                checked((long)Math.Max(bound + 1, Math.Ceiling(Math.Min(x, y) - pad)));
            static long Last(double x, double y, double bound, double pad) =>
                checked((long)Math.Min(bound - 1, Math.Floor(Math.Max(x, y) + pad)));
            double from = a[major] + enter * v[major], to = a[major] + exit * v[major];
            long upper = Last(from, to, maximum[major], h);
            var center = Vec.Zero;
            for (long x = First(from, to, minimum[major], h); x <= upper; x++)
            {
                double minX = enter, maxX = exit;
                if (!Clip(a[major], v[major], x - h, x + h, ref minX, ref maxX)) continue;
                center[major] = x;
                double y0 = a[u] + minX * v[u], y1 = a[u] + maxX * v[u];
                long yMax = Last(y0, y1, maximum[u], h);
                for (long y = First(y0, y1, minimum[u], h); y <= yMax; y++)
                {
                    double minY = minX, maxY = maxX;
                    if (!Clip(a[u], v[u], y - h, y + h, ref minY, ref maxY)) continue;
                    center[u] = y;
                    double z0 = a[w] + minY * v[w], z1 = a[w] + maxY * v[w];
                    long zMax = Last(z0, z1, maximum[w], h);
                    for (long z = First(z0, z1, minimum[w], h); z <= zMax; z++)
                    {
                        double minZ = minY, maxZ = maxY;
                        if (!Clip(a[w], v[w], z - h, z + h, ref minZ, ref maxZ)) continue;
                        center[w] = z;
                        if (Contains(center)) return true;
                    }
                }
            }
            return false;
        }

        internal Vec ConstrainLink(Vec parent, Vec desired, Vec translation, Vec oldParent, Vec oldTip,
            double length, double ground, int width)
        {
            var root = parent - translation;
            if (LinkHit(oldParent, root, width)) throw LinkBlocked();
            bool Clear(Vec offset, bool proposed = false)
            {
                var tip = root + offset;
                // 大幅度转动时在相邻姿势之间加采，避免仅检查两端漏掉中间的障碍。
                double travel = Math.Max((root - oldParent).Length, (tip - oldTip).Length);
                if (travel > 96)
                {
                    if (!proposed) return false;
                    throw new InvalidOperationException(UiText.Get("关节相对碰撞体移动过快，请放慢动作或缩短骨段。"));
                }
                if (parent.Y + offset.Y < ground || LinkHit(root, tip, width) || LinkHit(oldTip, tip, width))
                    return false;
                int count = (int)Math.Ceiling(travel);
                for (int j = 1; j < count; j++)
                {
                    double t = (double)j / count;
                    if (LinkHit(oldParent + (root - oldParent) * t, oldTip + (tip - oldTip) * t, width))
                        return false;
                }
                return true;
            }
            if (Clear(desired, proposed: true)) return desired;
            // 先尝试上一姿势。挂点随身体移动时原方向可能受阻，改从可达方向中选择最近的。
            var safe = oldTip - oldParent;
            if (!Clear(safe))
            {
                double best = double.PositiveInfinity;
                for (int i = -1; i <= 1; ++i)
                for (int j = -1; j <= 1; ++j)
                for (int k = -1; k <= 1; ++k)
                {
                    if (i == 0 && j == 0 && k == 0) continue;
                    var option = new Vec(i, j, k).Normalized() * length;
                    var error = (option - desired).LengthSquared;
                    if (error >= best || !Clear(option)) continue;
                    safe = option;
                    best = error;
                }
                if (!double.IsFinite(best)) throw LinkBlocked();
            }
            var blocked = desired;
            for (int i = 0; i < 10 && (safe - blocked).LengthSquared > .0001; i++)
            {
                var middle = safe + blocked;
                if (middle.LengthSquared < 1e-16) break;
                middle = middle.Normalized() * length;
                if (Clear(middle)) safe = middle;
                else blocked = middle;
            }
            Contacts++;
            return safe;
        }

        internal VoxelCoord64 SnapLink(VoxelCoord64 parent, VoxelCoord64 rounded, Vec target, Vec translation,
            int width, double ground)
        {
            var root = TwoBoneIk.Difference(parent, origin) - translation;
            var tip = TwoBoneIk.Difference(rounded, origin);
            if (rounded != parent && tip.Y >= ground && !LinkHit(root, tip - translation, width)) return rounded;
            double best = double.PositiveInfinity;
            var result = rounded;
            for (int i = -1; i <= 1; ++i)
            for (int j = -1; j <= 1; ++j)
            for (int k = -1; k <= 1; ++k)
            {
                var candidate = tip + new Vec(i, j, k);
                double error = (candidate - target).LengthSquared;
                if (candidate.Y < ground || error >= best || candidate - translation == root ||
                    LinkHit(root, candidate - translation, width)) continue;
                result = TwoBoneIk.Offset(origin, candidate);
                best = error;
            }
            if (!double.IsFinite(best)) throw LinkBlocked();
            GridCorrections++;
            return result;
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

    private static InvalidOperationException LinkBlocked() =>
        new(UiText.Get("骨段无法避开身体，请减小半径、调整挂点或放慢动作。"));

    // 连续求解使用双精度相对坐标，只在生成位置键时取整。根沿原轨道的相邻采样点插值。
    internal static IEnumerable<VoxelCoord64[]> Bake(VoxelCoord64[] rest, VoxelCoord64[] anchors,
        int fps, int stiffness, int damping, int gravity, int wind, long? floor, BodyCollider? body = null,
        int segmentRadius = 0)
    {
        var steps = Math.Max(1, (120 + fps - 1) / fps);
        var dt = 1d / (steps * fps);
        var drag = Math.Exp(-damping * dt);
        var origin = anchors[0];
        var ground = floor.HasValue ? (double)((decimal)floor.Value - origin.Y) + segmentRadius : double.NegativeInfinity;
        var points = rest.Select(p => TwoBoneIk.Difference(p, rest[0])).ToArray();
        var previous = points.ToArray();
        var bones = new Vec[rest.Length];
        for (int i = 1; i < points.Length; ++i)
        {
            bones[i] = points[i] - points[i - 1];
            if (bones[i].LengthSquared < 1)
                throw new InvalidOperationException(UiText.Get("相邻关节不能重合，请调整模型枢轴。"));
        }
        if (points.Any(p => p.Y < ground) || anchors.Any(p => floor.HasValue && p.Y < floor.Value + (decimal)segmentRadius))
            throw new InvalidOperationException(UiText.Get("请将地面设在初始关节和根轨迹下方。"));
        if (body is not null)
        {
            for (int i = 1; i < points.Length; i++)
                if (segmentRadius > 0)
                {
                    var translation = body.At(0, 0);
                    if (body.LinkHit(points[i - 1] - translation, points[i] - translation, segmentRadius))
                        throw LinkBlocked();
                }
                else if (body.Contains(points[i] - body.At(0, 0)))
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
                    var priorParent = points[0];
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
                            offset = segmentRadius == 0
                                ? body.Constrain(parent, offset, translation, p - priorTranslation, radius, ground)
                                : body.ConstrainLink(parent, offset, translation, priorParent - priorTranslation,
                                    p - priorTranslation, radius, ground, segmentRadius);
                        priorParent = p;
                        points[i] = parent + offset;
                    }
                }
            }
            var pose = new VoxelCoord64[points.Length];
            pose[0] = anchors[frame];
            for (int i = 1; i < pose.Length; ++i)
            {
                pose[i] = TwoBoneIk.Offset(origin, points[i]);
                if (pose[i] == pose[i - 1] && (segmentRadius == 0 || body is null))
                {
                    pose[i] = TwoBoneIk.Offset(pose[i - 1], points[i] - points[i - 1]);
                    if (segmentRadius > 0 && floor.HasValue && pose[i].Y < floor.Value + (decimal)segmentRadius)
                        pose[i] = TwoBoneIk.Offset(pose[i - 1], Vec.UnitY);
                }
                if (segmentRadius > 0 && body is not null)
                    pose[i] = body.SnapLink(pose[i - 1], pose[i], points[i], body.At(frame, 1), segmentRadius, ground);
                else if (body is { UsesSurface: true } &&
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

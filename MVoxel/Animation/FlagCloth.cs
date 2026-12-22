using System.Numerics;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Animation;

/// <summary>单层 XY 布片。每个体素中心对应一个质点，固定整条上沿或两肩。</summary>
internal static class FlagCloth
{
    private const int Substeps = 3;
    private const float Step = 1f / (30 * Substeps);
    private readonly record struct Link(int A, int B, float Length, float Stiffness);

    internal static IEnumerable<VoxelWorld> Bake(VoxelWorld source, int frames, float wind, float gravity, long? floor,
        bool cape = false, VoxelWorld? collider = null, Vector3[]? offsets = null)
    {
        if (!source.TryGetBounds(out var min, out var max)) throw new ArgumentException(nameof(source));
        var width = checked((int)(max.X - min.X + 1));
        var height = checked((int)(max.Y - min.Y + 1));
        if (width is < 2 or > 64 || height is < 2 or > 64 || min.Z != max.Z ||
            source.OccupiedVoxelCount != width * height) throw new ArgumentException(nameof(source));
        var origin = new VoxelCoord64(min.X, max.Y, min.Z);
        // 先用整数差换到固定边左端的局部坐标，保证远离原点时仍能分辨相邻体素。
        var ground = floor is { } level ? (float)((decimal)level - origin.Y) : float.NegativeInfinity;
        if (ground > 0) throw new ArgumentOutOfRangeException(nameof(floor));
        var pos = new Vector3[width * height];
        var anchors = new int[pos.Length];
        var radii = new float[pos.Length];
        int shoulder = width >= 8 ? 2 : 1;
        var colors = new VoxelValue[pos.Length];
        var links = new List<Link>(pos.Length * 6);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = x + y * width;
            // 地面高于下摆时，多余的行沿 +Z 铺开，避免所有行初始堆在同一排。
            pos[i] = new Vector3(x, MathF.Max(-y, ground), MathF.Max(0, y + ground));
            int anchor = cape && x >= shoulder && x < width - shoulder
                ? (x * 2 < width ? shoulder - 1 : width - shoulder) : x;
            anchors[i] = anchor;
            radii[i] = MathF.Sqrt((x - anchor) * (x - anchor) + y * y);
            source.TryGet(new VoxelCoord64(min.X + x, max.Y - y, min.Z), out colors[i]);
            // 经纬向抗拉、两条对角线抗剪、隔点弱约束抗弯。
            if (x > 0) links.Add(new(i - 1, i, 1, 1));
            if (y > 0) links.Add(new(i - width, i, 1, 1));
            if (x > 0 && y > 0)
            {
                links.Add(new(i - width - 1, i, MathF.Sqrt(2), .75f));
                links.Add(new(i - width, i - 1, MathF.Sqrt(2), .75f));
            }
            if (x > 1) links.Add(new(i - 2, i, 2, .15f));
            if (y > 1) links.Add(new(i - 2 * width, i, 2, .15f));
        }

        var previous = (Vector3[])pos.Clone();
        var safe = collider is not null ? (Vector3[])pos.Clone() : null;
        var constraints = links.ToArray();
        var distances = new Dictionary<VoxelCoord64, float>(pos.Length);
        yield return Rasterize(origin, width, height, pos, colors, distances, collider);
        for (int frame = 0; frame < frames; frame++)
        {
            for (int step = 0; step < Substeps; step++)
            {
                float time = (frame * Substeps + step) * Step;
                if (offsets != null)
                {
                    // 仅挂点直接随动。自由质点沿用世界坐标中的前一子步速度，由布面约束传递拉力。
                    var offset = Vector3.Lerp(offsets[frame], offsets[frame + 1], (step + 1f) / Substeps);
                    for (int x = 0; x < width; x++)
                    {
                        if (radii[x] != 0) continue;
                        var next = new Vector3(x, 0, 0) + offset;
                        if (collider is not null && Slide(collider, origin, pos[x], next) != next)
                            throw new InvalidOperationException(UiText.Get("挂点路径穿过碰撞模型，请调整角色轨道或碰撞模型。"));
                        pos[x] = next;
                    }
                }
                for (int i = 0; i < pos.Length; i++)
                {
                    if (radii[i] == 0) continue;
                    var p = pos[i];
                    var velocity = (p - previous[i]) * .989f;
                    previous[i] = p;
                    // 阵风沿布面传播，使用静止格位置计算相位，保证逐次烘焙一致。
                    float gust = 1 + .55f * MathF.Sin(time * 5 - i % width * .38f)
                                   + .32f * MathF.Sin(time * 8 - i / width * .53f);
                    pos[i] = p + velocity + new Vector3(0, -gravity, wind * gust) * (Step * Step);
                    // 先限制积分位置，再扫掠障碍；滑动回退的起点也不能位于地面下。
                    if (pos[i].Y < ground)
                    {
                        pos[i].Y = ground;
                        previous[i].Y = ground;
                    }
                    if (collider != null) safe![i] = pos[i] = Slide(collider, origin, p, pos[i]);
                }

                // 交替约束方向，减轻长布片向扫描末端偏移。固定边的逆质量为零。
                for (int pass = 0; pass < 6; pass++)
                {
                    for (int n = 0; n < constraints.Length; n++)
                    {
                        var link = constraints[(pass & 1) == 0 ? n : constraints.Length - 1 - n];
                        bool moveA = radii[link.A] > 0, moveB = radii[link.B] > 0;
                        if (!moveA && !moveB) continue;
                        var delta = pos[link.B] - pos[link.A];
                        float length = delta.Length();
                        if (length < 1e-6f) continue;
                        var correction = delta * ((length - link.Length) / length * link.Stiffness);
                        if (moveA && moveB) correction *= .5f;
                        if (moveA) pos[link.A] += correction;
                        if (moveB) pos[link.B] -= correction;
                    }
                    for (int i = 0; i < pos.Length; i++)
                    {
                        // 限制质点与最近挂点的最大距离，避免迭代次数有限时长布下垂拉长。
                        float radius = radii[i];
                        if (radius == 0) continue;
                        var anchor = pos[anchors[i]];
                        var d = pos[i] - anchor;
                        if (d.LengthSquared() > radius * radius) pos[i] = anchor + Vector3.Normalize(d) * radius;
                        if (pos[i].Y < ground)
                        {
                            pos[i].Y = ground;
                            previous[i].Y = ground;
                        }
                        if (collider != null) safe![i] = pos[i] = Slide(collider, origin, safe![i], pos[i]);
                    }
                }
            }
            yield return Rasterize(origin, width, height, pos, colors, distances, collider);
        }
    }

    private static Vector3 Cell(Vector3 point) =>
        new(MathF.Floor(point.X + .5f), MathF.Floor(point.Y + .5f), MathF.Floor(point.Z + .5f));

    private static VoxelCoord64 WorldCell(VoxelCoord64 origin, Vector3 cell) =>
        new(checked(origin.X + (long)cell.X), checked(origin.Y + (long)cell.Y), checked(origin.Z + (long)cell.Z));

    // 沿线段依次查询质点跨过的格。碰到实体时去掉朝向碰撞面的位移，保留切向分量重试。
    // 每次碰撞至少固定一个轴，不遍历障碍世界，也不在大坐标上做浮点运算。
    private static Vector3 Slide(VoxelWorld collider, VoxelCoord64 origin, Vector3 start, Vector3 end)
    {
        var first = Cell(start);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var cell = first;
            var last = Cell(end);
            while (true)
            {
                if (cell == last) return end;
                int axis = -1;
                float t = float.PositiveInfinity;
                for (int k = 0; k < 3; k++)
                {
                    if (cell[k] == last[k]) continue;
                    float boundary = cell[k] + (last[k] > cell[k] ? .5f : -.5f);
                    float crossing = (boundary - start[k]) / (end[k] - start[k]);
                    if (crossing < t) (axis, t) = (k, crossing);
                }
                if (axis < 0) return start;
                cell[axis] += last[axis] > cell[axis] ? 1 : -1;
                if (!collider.TryGet(WorldCell(origin, cell), out _)) continue;
                end[axis] = start[axis];
                break;
            }
        }
        return start;
    }

    private static VoxelWorld Rasterize(VoxelCoord64 origin, int width, int height, Vector3[] pos,
        VoxelValue[] colors, Dictionary<VoxelCoord64, float> distances, VoxelWorld? collider)
    {
        var result = new VoxelWorld();
        distances.Clear();
        // 双线性细分覆盖斜向格间隙。重叠时取最靠近目标体素中心的样本，颜色、材质与标志整体转移。
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int i = x + y * width;
            int dx = x + 1 < width ? 1 : 0;
            int dy = y + 1 < height ? width : 0;
            for (int v = 0; v < (dy == 0 ? 1 : 3); v++)
            {
                var left = Vector3.Lerp(pos[i], pos[i + dy], v / 3f);
                var right = Vector3.Lerp(pos[i + dx], pos[i + dx + dy], v / 3f);
                for (int u = 0; u < (dx == 0 ? 1 : 3); u++)
                {
                    var sample = Vector3.Lerp(left, right, u / 3f);
                    var cell = Cell(sample);
                    var coord = WorldCell(origin, cell);
                    var distance = Vector3.DistanceSquared(cell, sample);
                    if (distances.TryGetValue(coord, out var old) && old <= distance) continue;
                    if (collider != null && collider.TryGet(coord, out _)) continue;
                    distances[coord] = distance;
                    result.Set(coord, colors[i + (u == 2 ? dx : 0) + (v == 2 ? dy : 0)]);
                }
            }
        }
        return result;
    }
}

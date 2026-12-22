using System.Numerics;
using MVoxel.Core;
using MVoxel.Voxels;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Animation;

/// <summary>一次绑定，多次按世界格姿势采样。每个源格保存至多四段骨骼的影响。</summary>
internal sealed class FullSkin
{
    private const int Limit = 4;
    private readonly record struct Segment(int Parent, int Child, Vec Start, Vec Axis, double InvLength2);
    private readonly record struct Influence(int Bone, double Along, double Weight);
    private readonly record struct Sample(VoxelCoord64 Source, Vec Local, VoxelValue Value);
    private readonly record struct Motion(Rotor Rotation, Vec Translation, Vec Stretch);
    private readonly record struct Rotor(Vec V, double W)
    {
        internal Vec Rotate(Vec point) => point + 2 * Vec.Cross(V, W * point + Vec.Cross(V, point));

        internal static Rotor Align(Vec rest, Vec current, Quaternion twist)
        {
            // 保留出发关节绕轴的扭转，再以两端的实际位置校正骨轴。
            if (twist.LengthSquared() < 1e-12f) twist = Quaternion.Identity;
            var q = Quaternion.Normalize(twist);
            var a = TwoBoneIk.Rotate(rest, q);
            if (current.LengthSquared > 0)
                q = Quaternion.Normalize(BoneDynamics.Swing(2 * a, 2 * current) * q);
            var v = new Vec(q.X, q.Y, q.Z);
            var scale = 1 / Math.Sqrt(v.LengthSquared + (double)q.W * q.W);
            return new(v * scale, q.W * scale);
        }
    }

    private readonly Segment[] _segments;
    private readonly Sample[] _samples;
    private readonly Influence[] _weights;
    private readonly (int A, int B)[] _neighbors;
    private readonly int _jointCount;
    private readonly VoxelCoord64 _origin;
    private readonly Dictionary<VoxelCoord64, int> _occupied;
    private readonly int[] _segmentForChild;
    private readonly int[] _usage;
    private readonly int _radius;

    public int BlendedCells { get; private set; }
    public int UsedBones => _usage.Count(n => n != 0);

    public FullSkin(VoxelWorld rest, VoxelCoord64[] joints, int[] parents, int radius)
    {
        if (radius is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(radius));
        if (joints.Length == 0 || parents.Length != joints.Length || parents[0] != -1)
            throw new ArgumentException(nameof(parents));
        _jointCount = joints.Length;
        _radius = radius;
        _origin = joints[0];
        var segments = new List<Segment>();
        for (int i = 1; i < joints.Length; i++)
        {
            int parent = parents[i];
            if (parent < 0 || parent >= i) throw new ArgumentException(nameof(parents));
            var axis = TwoBoneIk.Difference(joints[i], joints[parent]);
            if (axis.LengthSquared == 0) continue;
            var start = TwoBoneIk.Difference(joints[parent], joints[0]);
            segments.Add(new(parent, i, start, axis, 1 / axis.LengthSquared));
        }
        if (segments.Count == 0)
            throw new InvalidOperationException(UiText.Get("相邻关节不能重合，请调整模型枢轴。"));
        _segments = segments.ToArray();
        _segmentForChild = Enumerable.Repeat(-1, joints.Length).ToArray();
        for (int i = 0; i < _segments.Length; i++) _segmentForChild[_segments[i].Child] = i;
        _usage = new int[_segments.Length];

        _samples = new Sample[rest.OccupiedVoxelCount];
        _weights = new Influence[checked(_samples.Length * Limit)];
        var occupied = _occupied = new Dictionary<VoxelCoord64, int>(_samples.Length);
        int count = 0;
        foreach (var (source, value) in rest.EnumerateOccupied())
        {
            // 先做整数差再转双精度。远离世界原点时仍能分清相邻体素。
            var local = TwoBoneIk.Difference(source, joints[0]);
            _samples[count] = new(source, local, value);
            occupied.Add(source, count);
            var row = _weights.AsSpan(count * Limit, Limit);
            Bind(local, radius, row);
            Track(row, 1);
            count++;
        }

        // 只在静止姿势本来相连的两个体素之间补缝，不能把指缝和空腔封上。
        var neighbors = new List<(int, int)>();
        foreach (var (p, i) in occupied)
        {
            if (p.X < long.MaxValue && occupied.TryGetValue(new(p.X + 1, p.Y, p.Z), out var x)) neighbors.Add((i, x));
            if (p.Y < long.MaxValue && occupied.TryGetValue(new(p.X, p.Y + 1, p.Z), out var y)) neighbors.Add((i, y));
            if (p.Z < long.MaxValue && occupied.TryGetValue(new(p.X, p.Y, p.Z + 1), out var z)) neighbors.Add((i, z));
        }
        _neighbors = neighbors.ToArray();
    }

    private void Track(ReadOnlySpan<Influence> row, int delta)
    {
        foreach (var influence in row)
            if (influence.Weight > 0) _usage[influence.Bone] += delta;
        if (row[1].Weight > 0) BlendedCells += delta;
    }

    private void Bind(Vec point, int radius, Span<Influence> target)
    {
        // 只保留四个最小的点到线段距离，等距按骨架次序决定。
        Span<double> distances = stackalloc double[Limit];
        int count = 0;
        for (int i = 0; i < _segments.Length; i++)
        {
            ref readonly var bone = ref _segments[i];
            var delta = point - bone.Start;
            double t = Math.Clamp(Vec.Dot(delta, bone.Axis) * bone.InvLength2, 0, 1);
            double distance = (delta - t * bone.Axis).LengthSquared;
            if (count == Limit && distance >= distances[^1]) continue;
            int k = Math.Min(count, Limit - 1);
            while (k > 0 && distances[k - 1] > distance)
            {
                distances[k] = distances[k - 1];
                target[k] = target[k - 1];
                k--;
            }
            distances[k] = distance;
            target[k] = new(i, t, 0);
            count = Math.Min(count + 1, Limit);
        }

        // 最邻近骨段总有影响。以距离差平滑截止，并降低远骨跨越肢体的影响。
        double nearest = Math.Sqrt(distances[0]), sum = 0;
        int contributors = 0;
        for (int i = 0; i < count; i++)
        {
            double u = 1 - (Math.Sqrt(distances[i]) - nearest) / radius;
            if (u <= 0) break;
            double w = u * u * (3 - 2 * u) * (1 + distances[0]) / (1 + distances[i]);
            if (w < 1e-6) break;
            target[i] = target[i] with { Weight = w };
            sum += w;
            contributors++;
        }
        for (int i = 0; i < contributors; i++) target[i] = target[i] with { Weight = target[i].Weight / sum };
        target[contributors..].Clear();
    }

    internal readonly record struct Share(int Child, double Weight);

    public bool HasBone(int child) => child > 0 && child < _jointCount && _segmentForChild[child] >= 0;

    public double Weight(VoxelCoord64 cell, int child)
    {
        if (!_occupied.TryGetValue(cell, out int i)) return 0;
        foreach (var t in _weights.AsSpan(i * Limit, Limit))
            if (_segments[t.Bone].Child == child) return t.Weight;
        return 0;
    }

    public Share[] Read(VoxelCoord64 cell)
    {
        if (!_occupied.TryGetValue(cell, out int i)) return [];
        var row = _weights.AsSpan(i * Limit, Limit);
        int n = 0;
        while (n < Limit && row[n].Weight > 0) n++;
        var shares = new Share[n];
        for (int j = 0; j < n; j++) shares[j] = new(_segments[row[j].Bone].Child, row[j].Weight);
        return shares;
    }

    public void Write(VoxelCoord64 cell, ReadOnlySpan<Share> shares)
    {
        int i = _occupied[cell];
        var local = _samples[i].Local;
        var row = _weights.AsSpan(i * Limit, Limit);
        Track(row, -1);
        row.Clear();
        if (shares.Length == 0) Bind(local, _radius, row);
        for (int j = 0; j < shares.Length; j++)
        {
            var index = _segmentForChild[shares[j].Child];
            var bone = _segments[index];
            var along = Math.Clamp(Vec.Dot(local - bone.Start, bone.Axis) * bone.InvLength2, 0, 1);
            row[j] = new(index, along, shares[j].Weight);
        }
        Track(row, 1);
    }

    // 固定当前骨段的份额，最多保留其余三根最强影响，保持相对比例。
    public Share[] Paint(VoxelCoord64 cell, int child, double weight)
    {
        if (!HasBone(child)) throw new ArgumentException(nameof(child));
        if (_segments.Length == 1 && weight < 1)
            throw new InvalidOperationException(UiText.English ? "A single bone needs full weight." : "仅有一根骨段时权重必须为 1。");
        if (weight == 1) return [new(child, 1)];
        var others = Read(cell).Where(s => s.Child != child && s.Weight > 1e-12)
            .OrderByDescending(s => s.Weight).Take(3).ToArray();
        if (others.Length == 0)
        {
            // 原来 100% 刚性跟随时，把剩余影响交给距离最近的另一根骨段。
            var local = _samples[_occupied[cell]].Local;
            double best = double.PositiveInfinity;
            int next = -1;
            foreach (var bone in _segments)
            {
                if (bone.Child == child) continue;
                var d = local - bone.Start;
                double distance = (d - Math.Clamp(Vec.Dot(d, bone.Axis) * bone.InvLength2, 0, 1) * bone.Axis).LengthSquared;
                if (distance >= best) continue;
                best = distance;
                next = bone.Child;
            }
            others = [new(next, 1)];
        }
        double total = others.Sum(s => s.Weight);
        var result = new Share[others.Length + (weight > 0 ? 1 : 0)];
        for (int i = 0; i < others.Length; i++)
            result[i] = new(others[i].Child, (others[i].Weight / total) * (1 - weight));
        if (weight > 0) result[^1] = new(child, weight);
        // 用最强骨段确定四元数半球，避免极小份额主导混合方向。
        Array.Sort(result, (a, b) => b.Weight.CompareTo(a.Weight));
        return result;
    }

    public VoxelWorld Deform(VoxelCoord64[] pose) => Deform(pose, null);

    public VoxelWorld Deform(VoxelCoord64[] pose, Quaternion[]? rotations)
    {
        if (pose.Length != _jointCount || (rotations != null && rotations.Length != _jointCount))
            throw new ArgumentException(nameof(pose));
        var motion = new Motion[_segments.Length];
        bool translationOnly = true;
        for (int i = 0; i < _segments.Length; i++)
        {
            ref readonly var bone = ref _segments[i];
            var axis = TwoBoneIk.Difference(pose[bone.Child], pose[bone.Parent]);
            var start = TwoBoneIk.Difference(pose[bone.Parent], pose[0]);
            var rotation = Rotor.Align(bone.Axis, axis, rotations?[bone.Parent] ?? Quaternion.Identity);
            motion[i] = new(rotation, start - rotation.Rotate(bone.Start), axis - rotation.Rotate(bone.Axis));
            translationOnly &= rotation.V.LengthSquared == 0 && axis == bone.Axis && start == bone.Start;
        }

        var world = new VoxelWorld();
        var writer = world.CreateBulkWriter();
        if (translationOnly)
        {
            // 平移不经浮点，源格即使与骨架相隔超过 2^53 格也能逐格往返。
            var x = (Int128)pose[0].X - _origin.X;
            var y = (Int128)pose[0].Y - _origin.Y;
            var z = (Int128)pose[0].Z - _origin.Z;
            foreach (ref readonly var cell in _samples.AsSpan())
                writer.Set(new(checked((long)(cell.Source.X + x)), checked((long)(cell.Source.Y + y)),
                    checked((long)(cell.Source.Z + z))), cell.Value);
            return world;
        }

        var moved = new Vec[_samples.Length];
        var winners = new Dictionary<VoxelCoord64, (int Rank, int Index)>(_samples.Length);
        for (int i = 0; i < moved.Length; i++)
        {
            var point = Blend(_samples[i].Local, _weights.AsSpan(i * Limit, Limit), motion, out var rotation);
            moved[i] = point;
            var nearest = TwoBoneIk.Offset(pose[0], point);
            var error = Round(point) - point;
            var inverse = new Rotor(-rotation.V, rotation.W);
            // 细线至少保留最近格；若同一格心被别的源立方体实际覆盖，后者优先。
            double d2 = error.LengthSquared;
            Put(nearest, d2 <= .25 || Inside(inverse.Rotate(error)) ? d2 : 1 + d2, i);
            if (d2 < 1e-12) continue;
            for (int mask = 1; mask < 8; mask++)
            {
                int x = (mask & 1) == 0 ? 0 : -Math.Sign(error.X);
                int y = (mask & 2) == 0 ? 0 : -Math.Sign(error.Y);
                int z = (mask & 4) == 0 ? 0 : -Math.Sign(error.Z);
                if (((mask & 1) != 0 && x == 0) || ((mask & 2) != 0 && y == 0) || ((mask & 4) != 0 && z == 0))
                    continue;
                var delta = error + new Vec(x, y, z);
                if (delta.LengthSquared > .750001 || !Inside(inverse.Rotate(delta))) continue;
                Put(new(checked(nearest.X + x), checked(nearest.Y + y), checked(nearest.Z + z)), delta.LengthSquared, i);
            }
        }
        foreach (var (a, b) in _neighbors)
        {
            var delta = moved[b] - moved[a];
            // 原本相邻的格子在过渡带可能被拉开。只填局部小缝，避免跨越脱开的关节。
            if (delta.LengthSquared is <= 1.000001 or > 9) continue;
            var midpoint = (moved[a] + moved[b]) * .5;
            var dest = TwoBoneIk.Offset(pose[0], midpoint);
            var center = Round(midpoint);
            double da = (center - moved[a]).LengthSquared, db = (center - moved[b]).LengthSquared;
            Put(dest, 2 + Math.Min(da, db), da <= db ? a : b);
        }
        return world;

        static Vec Round(Vec v) => new(Math.Round(v.X), Math.Round(v.Y), Math.Round(v.Z));
        static bool Inside(Vec v) => Math.Abs(v.X) <= .500001 && Math.Abs(v.Y) <= .500001 && Math.Abs(v.Z) <= .500001;

        void Put(VoxelCoord64 dest, double score, int index)
        {
            int rank = (int)(score * 1_000_000 + .5);
            if (winners.TryGetValue(dest, out var old))
            {
                if (old.Rank < rank) return;
                if (old.Rank == rank)
                {
                    var a = _samples[old.Index].Source;
                    var b = _samples[index].Source;
                    if ((a.X, a.Y, a.Z).CompareTo((b.X, b.Y, b.Z)) <= 0) return;
                }
            }
            winners[dest] = (rank, index);
            writer.Set(dest, _samples[index].Value);
        }
    }

    private static Vec Blend(Vec point, ReadOnlySpan<Influence> influences, Motion[] motion, out Rotor rotation)
    {
        // 双四元数混合。平移对偶部在此省去 1/2，求位置时相应省去 2。
        // 各骨段额外按投影位置补回整格取整、伸缩造成的末端差，避免端点漂移。
        var reference = motion[influences[0].Bone].Rotation;
        Vec real = default, dual = default;
        double rw = 0, dw = 0;
        foreach (ref readonly var influence in influences)
        {
            if (influence.Weight == 0) break;
            ref readonly var bone = ref motion[influence.Bone];
            var q = bone.Rotation;
            var t = bone.Translation + influence.Along * bone.Stretch;
            if (influence.Weight == 1)
            {
                rotation = q;
                return q.Rotate(point) + t;
            }
            double w = Vec.Dot(reference.V, q.V) + reference.W * q.W < 0 ? -influence.Weight : influence.Weight;
            real += w * q.V;
            rw += w * q.W;
            dual += w * (q.W * t + Vec.Cross(t, q.V));
            dw -= w * Vec.Dot(t, q.V);
        }
        double invNorm2 = 1 / (real.LengthSquared + rw * rw);
        double invNorm = Math.Sqrt(invNorm2);
        rotation = new(real * invNorm, rw * invNorm);
        return rotation.Rotate(point) + (rw * dual - dw * real + Vec.Cross(real, dual)) * invNorm2;
    }
}

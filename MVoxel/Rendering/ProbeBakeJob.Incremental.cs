using System.Numerics;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Rendering;

internal sealed partial class ProbeBakeJob
{
    // 只缓存上一轮。保留原始辐照度，不能把已经平滑过的结果再和新样本平滑一次。
    internal sealed record Cache(Vector3 Origin, Vector3 Size, int X, int Y, int Z,
        ProbeBakeQuality Quality, ProbeBakeLighting Lighting, VoxelCoord64 Minimum, VoxelCoord64 Maximum,
        Dictionary<ChunkCoord64, SparseVoxelChunk> Chunks, List<ProbeSample> Raw, SceneLight[] Lights, Dependency[] Dependencies,
        WeakReference<VoxelWorld> Source, int SourceVersion);

    private Cache? _prior;
    private IEnumerator<bool>? _capture;
    private bool _hasChanges;
    private Vector3 _dirtyMin;
    private Vector3 _dirtyMax;
    internal Cache? CompletedCache { get; private set; }
    internal int Reused { get; private set; }

    private void PrepareCache(ProbeBakeQuality quality, Cache? previous)
    {
        // 超大或极稀疏场景不额外持有世界副本。长距离和超大坐标走完整 DDA，
        // 避免因单精度步进误差超出保守边界而漏算。
        if (_world.OccupiedVoxelCount > 524288 || _world.LoadedChunkCount > 8192 ||
            _maximumDistance > 1024F || Vector3.Abs(_origin).Length() + _size.Length() > 65536F) return;
        var cache = new Cache(_origin, _size, _countX, _countY, _countZ, quality, _lighting,
            _minimum, _maximum, new(), _samples, _lights, new Dependency[_total], new(_world), WorldVersion);
        if (previous is { } p && p.Origin == _origin && p.Size == _size &&
            p.X == _countX && p.Y == _countY && p.Z == _countZ && p.Raw.Count == _total &&
            p.Quality == quality && p.Lighting == _lighting && p.Minimum == _minimum && p.Maximum == _maximum)
        {
            _prior = p;
            // 包含灯光移动之前和之后的范围，确保关闭和移走灯光时也能清除旧反弹。
            for (var i = 0; i < Math.Max(p.Lights.Length, _lights.Length); i++)
            {
                if (i < p.Lights.Length && i < _lights.Length && p.Lights[i] == _lights[i]) continue;
                if (i < p.Lights.Length) _changedLights.Add(p.Lights[i]);
                if (i < _lights.Length) _changedLights.Add(_lights[i]);
            }
            // 灯光动画会复用组合世界。上一轮区块副本在完成后只读，原世界引用和内容版本
            // 都不变时可直接沿用，避免每次换灯都拷贝和逐格比对全部几何。
            if (p.SourceVersion == WorldVersion && p.Source.TryGetTarget(out var source) &&
                ReferenceEquals(source, _world))
            {
                CompletedCache = cache with { Chunks = p.Chunks };
                return;
            }
        }
        cache.Chunks.EnsureCapacity(_world.LoadedChunkCount);
        _capture = CaptureChanges(cache).GetEnumerator();
    }

    // 独立保留每个稀疏区块，不能消费 GPU 正在使用的脏区块集合，也不能引用会原位改写的组合世界。
    private IEnumerable<bool> CaptureChanges(Cache cache)
    {
        foreach (var (cell, chunk) in _world.SnapshotChunks())
        {
            var copy = chunk.Clone();
            cache.Chunks.Add(cell, copy);
            if (_prior is not null)
            {
                _prior.Chunks.TryGetValue(cell, out var old);
                foreach (var (key, value) in copy.Snapshot)
                    if (old is null || !old.Snapshot.TryGetValue(key, out var before) || value != before)
                        IncludeDirty(cell, key);
                if (old is not null)
                    foreach (var key in old.Snapshot.Keys)
                        if (!copy.Snapshot.ContainsKey(key)) IncludeDirty(cell, key);
            }
            yield return true;
        }
        if (_prior is not null)
        {
            foreach (var (cell, old) in _prior.Chunks)
            {
                if (!cache.Chunks.ContainsKey(cell))
                    foreach (var key in old.Snapshot.Keys) IncludeDirty(cell, key);
                yield return true;
            }
        }
        CompletedCache = cache;
    }

    private void IncludeDirty(ChunkCoord64 chunk, int index)
    {
        var cell = SparseVoxelChunk.FromIndex(index);
        var p = new Vector3(chunk.X * VoxelWorld.ChunkSize + cell.X,
            chunk.Y * VoxelWorld.ChunkSize + cell.Y, chunk.Z * VoxelWorld.ChunkSize + cell.Z);
        // 变化格的两侧各加一格，包容掠过边界时的 DDA 步进误差和起点偏移。
        var low = p - Vector3.One;
        var high = p + new Vector3(2F);
        _dirtyMin = _hasChanges ? Vector3.Min(_dirtyMin, low) : low;
        _dirtyMax = _hasChanges ? Vector3.Max(_dirtyMax, high) : high;
        _hasChanges = true;
    }

    private bool CanReuse(int index, Vector3 position)
    {
        ref readonly var prior = ref _prior!.Dependencies[index];
        foreach (var light in _changedLights)
            if (prior.Faces.InRange(light)) return false;
        if (!_hasChanges) return true;
        // 体素可能只遮住命中面到灯的路径，不遮住探针到表面。
        if (prior.Shadows.Overlaps(_dirtyMin, _dirtyMax)) return false;
        // 检查整条射线，不以旧命中点截断。删掉墙面或在空处加入遮挡都能命中改动区。
        foreach (var direction in _directions)
        {
            var enter = 0F;
            var exit = _maximumDistance + 1F;
            if (ClipAxis(position.X, direction.X, _dirtyMin.X, _dirtyMax.X, ref enter, ref exit) &&
                ClipAxis(position.Y, direction.Y, _dirtyMin.Y, _dirtyMax.Y, ref enter, ref exit) &&
                ClipAxis(position.Z, direction.Z, _dirtyMin.Z, _dirtyMax.Z, ref enter, ref exit))
                return false;
        }
        return true;
    }
}

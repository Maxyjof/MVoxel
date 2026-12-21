using System.Numerics;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Rendering;

/// <summary>在渲染快照上生成有体积的碎浪。相位不变时，全部路径样本复用同一工作集。</summary>
internal sealed class ShoreBreakers
{
    private readonly record struct Key(int Version, float Height, float Width, float Water, int Layers,
        float Phase, int Seed, Vector2 Flow, float Length, float Warp, EnvironmentArea Area, OceanSimulationSettings Ocean);

    private VoxelWorld? _source, _result;
    private Key _key;

    internal void Clear() => _result = _source = null;

    internal VoxelWorld SourceOf(VoxelWorld world) => world == _result ? _source! : world;

    internal VoxelWorld Apply(VoxelWorld source, RenderSettings settings, float time, float duration)
    {
        if (!settings.ShowWater || settings.WaterSplashHeight <= 0 || source.OccupiedVoxelCount == 0)
        {
            _result = _source = null;
            return source;
        }

        var key = new Key(source.ContentVersion, settings.WaterSplashHeight, settings.WaterShoreWidth,
            settings.WaterHeight, settings.VoxelWater ? settings.WaterBlockLayers * settings.WaterBlockSize : 0,
            VoxelRenderParameters.WavePhase(settings, time, duration), settings.WaterSeed,
            settings.WaterFlowDirection, settings.WaterWaveLength, settings.WaterWarp, settings.WaterArea, settings.OceanSimulation);
        if (_source == source && _key == key && _result is not null) return _result;
        var result = Build(source, key);
        _key = key;
        _source = source;
        return _result = result;
    }

    private static readonly (int X, int Z)[] Faces = [(1,0), (-1,0), (0,1), (0,-1)];

    private static float Random(long x, long z, int seed)
    {
        uint h = unchecked((uint)x * 0x9e3779b9U + (uint)z * 0x85ebca6bU + (uint)seed);
        h = unchecked((h ^ (h >> 16)) * 0x7feb352dU);
        h = unchecked((h ^ (h >> 15)) * 0x846ca68bU);
        return (h ^ (h >> 16)) / 4294967296f;
    }

    private static VoxelWorld Build(VoxelWorld source, Key k)
    {
        var spray = new Dictionary<VoxelCoord64,VoxelValue>();
        bool Inside(long x, long z)
        {
            double u = x + .5 - k.Area.CenterX, v = z + .5 - k.Area.CenterZ;
            return k.Area.Shape switch
            {
                1 => Math.Max(Math.Abs(u),Math.Abs(v)) <= k.Area.Radius,
                2 => u*u + v*v <= k.Area.Radius*k.Area.Radius,
                _ => true
            };
        }

        var white = new VoxelValue(new Rgba32(245, 255, 255));
        var mist = new VoxelValue(new Rgba32(159, 226, 234));
        var surge = new VoxelValue(new Rgba32(65, 176, 196));
        int level = (int)MathF.Floor(k.Water + k.Layers * .5f);
        var chunkY = VoxelWorld.FloorDiv(level,VoxelWorld.ChunkSize);
        // 只检查水线所在区块的一层，流向决定迎浪侧；横向相位把相邻面组织成一簇。
        foreach (var chunkPos in source.LoadedChunks)
        {
            if (chunkPos.Y != chunkY || !source.TryGetChunk(chunkPos,out var chunk)) continue;
            foreach (var (index, value) in chunk.Snapshot)
            {
                var pos = SparseVoxelChunk.FromIndex(index);
                if (pos.Y != level - chunkY*VoxelWorld.ChunkSize || value.Color.A == 0 ||
                    VoxelFlags.Has(value.Flags,VoxelFlags.Translucent)) continue;
                long x = chunkPos.X * VoxelWorld.ChunkSize + pos.X;
                long z = chunkPos.Z * VoxelWorld.ChunkSize + pos.Z;
                if (!Inside(x,z)) continue;
                foreach (var (dx,dz) in Faces)
                {
                    if (source.TryGet(new(x+dx,level,z+dz),out _) || !Inside(x+dx,z+dz)) continue;
                    var along = (x+.5)*k.Flow.X + (z+.5)*k.Flow.Y;
                    var cross = (z+.5)*k.Flow.X - (x+.5)*k.Flow.Y;
                    var phase = along*Math.Tau/Math.Max(k.Length,2) - k.Phase +
                        k.Warp*Math.Sin(.24*cross+k.Seed) + .53*Math.Sin(.43*cross-k.Phase);
                    if (k.Ocean.Enabled)
                        phase += k.Ocean.Swell*Math.Sin(along*Math.Tau/k.Ocean.SwellLength-k.Phase);
                    var pulse = Math.Max(0, .34 + .66*Math.Cos(phase));
                    var r = Random(x,z,k.Seed);
                    var impact = .76 - .24*(dx*k.Flow.X + dz*k.Flow.Y);
                    var height = k.Height * impact * pulse * (.63 + .37*r);
                    if (k.Ocean.Enabled && k.Ocean.Backwash > 0)
                    {
                        double retreat = (1-Math.Cos(phase))*.5*k.Ocean.Backwash;
                        int distance = (int)Math.Round(retreat*k.Width);
                        for (int a=1; a<=distance; a++)
                        {
                            var tail = new VoxelCoord64(x+a*dx,level,z+a*dz);
                            if (Inside(tail.X,tail.Z) && !source.TryGet(tail,out _) &&
                                Random(tail.X,tail.Z,k.Seed+17)<retreat*(.3+.6*a/distance))
                                spray[tail] = a==distance ? white : mist;
                        }
                    }
                    if (height < .65) continue;
                    // 浪脚向外铺开，上部回卷，浪头外沿甩出沿抛物线下落的水珠。
                    var reach = Math.Min(k.Width, 1 + .66*height);
                    int peak = (int)Math.Round(height);
                    for (int y=0; y<=peak; ++y)
                    {
                        double t = y / (double)peak;
                        int lip = 1 + (int)Math.Round((reach-1)*(.68*(1-t)*(1-t)+.66*t*t*t));
                        int inner = t < .55 ? 1 : Math.Max(1,lip-1);
                        for (int a=inner; a<=lip; ++a)
                        {
                            var p = new VoxelCoord64(x+a*dx,level+y,z+a*dz);
                            if (!Inside(p.X,p.Z) || source.TryGet(p,out _)) continue;
                            spray[p] = y == peak || (t > .6 && a == lip) ? white : t > .35 ? mist : surge;
                        }
                    }
                    if (k.Ocean.Enabled)
                    {
                        int length = (int)Math.Round(reach*k.Ocean.Curl);
                        for (int a=0;a<length;a++)
                        {
                            double u = (a+1.0)/length;
                            int offset = (int)Math.Round(1+.66*(reach-1)+length*Math.Sin(u*2.4));
                            var lip = new VoxelCoord64(x+offset*dx,level+peak-(int)Math.Round(u*u*peak*.43),z+offset*dz);
                            if (Inside(lip.X,lip.Z) && !source.TryGet(lip,out _)) spray[lip] = u>.45 ? white : mist;
                        }
                        if (peak < 2 || r >= k.Ocean.Spray) continue;
                    }
                    else if (peak < 2 || r < .48f) continue;
                    var age = .5 + .5*Math.Sin(phase+r*4);
                    var step = 1 + (int)Math.Round(reach*(.65+.75*age));
                    var drop = new VoxelCoord64(x+step*dx,level+peak+1+(int)Math.Round(4*age*(1-age)*height*.44),z+step*dz);
                    if (Inside(drop.X,drop.Z) && !source.TryGet(drop,out _)) spray[drop] = white;
                }
            }
        }
        if (spray.Count == 0) return source;

        // 只复制将被写入的区块。其余只读快照与原场景共享，不写入项目或撤销历史。
        var touched = new HashSet<ChunkCoord64>();
        foreach (var p in spray.Keys) touched.Add(VoxelWorld.Split(p).Chunk);
        var output = new VoxelWorld();
        foreach (var coord in source.LoadedChunks)
            if (source.TryGetChunk(coord,out var chunk))
                output.AdoptChunk(coord,touched.Contains(coord) ? chunk.Clone() : chunk);
        foreach (var (p,value) in spray) output.Set(p,value);
        return output;
    }
}

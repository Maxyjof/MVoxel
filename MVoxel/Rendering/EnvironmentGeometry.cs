using System.Numerics;
using MVoxel.Voxels;
using MVoxel.Core;

namespace MVoxel.Rendering;

/// <summary>非破坏式渲染几何。云移动时复用地形，固定帧全部样本共享同一份世界。</summary>
internal sealed class EnvironmentGeometry
{
    private VoxelWorld? _source, _land, _result;
    private (int Version, ProceduralTerrainSettings Terrain, int Zones) _terrainKey;
    private (VolumetricCloudSettings Cloud, int X, int Z) _cloudKey;
    internal void Clear() => _source = _land = _result = null;
    internal VoxelWorld SourceOf(VoxelWorld world) => world == _result ? _source! : world;

    internal VoxelWorld Apply(VoxelWorld source, RenderSettings settings, float time)
    {
        var t = settings.ProceduralTerrain;
        var c = settings.VolumetricClouds;
        if (!t.Enabled && !c.Enabled) { Clear(); return source; }

        var regions = new HashCode();
        foreach (var region in settings.Regions) regions.Add(region);
        var key = (source.ContentVersion, t, regions.ToHashCode());
        if (_land == null || _source != source || key != _terrainKey)
        {
            _land = t.Enabled ? Terrain(source,t,settings.Regions) : source;
            _terrainKey = key;
            _source = source;
            _result = null;
        }
        float wind = settings.WeatherInteraction.Enabled ? settings.WeatherWindStrength : 0;
        float angle = settings.WeatherWindDirection * MathF.PI/180;
        float gust = settings.WeatherInteraction.WindGust;
        float travel = time*(c.WindSpeed + wind) + wind*gust*(1-MathF.Cos(1.7F*time))*.24F;
        var drift = ((int)MathF.Round(MathF.Cos(angle)*travel), (int)MathF.Round(MathF.Sin(angle)*travel));
        var cloudKey = (c, drift.Item1, drift.Item2);
        if (_result != null && cloudKey == _cloudKey) return _result;
        _cloudKey = cloudKey;
        return _result = c.Enabled ? Clouds(_land,c,drift.Item1,drift.Item2) : _land;
    }

    // 共享只读区块，首次写入时脱离。用户体素始终优先。
    private sealed class Overlay
    {
        private readonly VoxelWorld _source;
        private readonly HashSet<ChunkCoord64> _written = [];
        internal readonly VoxelWorld World = new();
        internal Overlay(VoxelWorld source) => _source = source;
        internal VoxelWorld Finish()
        {
            foreach (var key in _source.LoadedChunks)
                if (!_written.Contains(key) && _source.TryGetChunk(key, out var chunk)) World.AdoptChunk(key,chunk);
            return World;
        }
        internal void Add(VoxelCoord64 point, VoxelValue value)
        {
            if (_source.TryGet(point, out _)) return;
            var key = VoxelWorld.Split(point).Chunk;
            if (_written.Add(key) && _source.TryGetChunk(key,out var chunk))
                World.AdoptChunk(key,chunk.Clone());
            World.Set(point,value);
        }
    }

    private static float Noise(float x, float z, int seed)
    {
        static float Hash(int x, int z, int seed)
        {
            uint v = unchecked((uint)x*0x9e3779b9u ^ (uint)z*0x85ebca6bu ^ (uint)seed);
            v = unchecked((v ^ v>>16)*0x7feb352du);
            v = unchecked((v ^ v>>15)*0x846ca68bu);
            return (v ^ v>>16)/4294967296F;
        }
        int i = (int)MathF.Floor(x), j = (int)MathF.Floor(z);
        x -= i; z -= j;
        x *= x*(3-2*x); z *= z*(3-2*z);
        float a = Hash(i,j,seed), b = Hash(i,j+1,seed);
        return (a + x*(Hash(i+1,j,seed)-a))*(1-z) + (b+x*(Hash(i+1,j+1,seed)-b))*z;
    }

    private static Rgba32 Color(Vector3 color) => new((byte)Math.Clamp(color.X,0,255),
        (byte)Math.Clamp(color.Y,0,255),(byte)Math.Clamp(color.Z,0,255));

    private static VoxelWorld Terrain(VoxelWorld source, ProceduralTerrainSettings t, List<EnvironmentRegionSettings> regions)
    {
        var layer = new Overlay(source);
        int n = t.Size, half = n/2;
        var heights = new int[n,n];
        for (int i=0;i<n;i++)
        for (int j=0;j<n;j++)
        {
            float x = i-half, z = j-half, f=t.Frequency;
            float sum=0, weight=1, norm=0;
            for (int k=0;k<t.Octaves;k++)
            {
                float v = Noise(x*f,z*f,t.Seed+37*k);
                sum += (1-Math.Abs(2*v-1))*weight;
                norm += weight;
                f *= 2.11F; weight *= .52F;
            }
            float radial = (x*x+z*z)/(half*half);
            float canyon = Math.Abs(x/half + .22F*MathF.Sin(z*.1F) + .18F*(Noise(x*.05F,z*.05F,t.Seed)-.5F));
            float h = sum/norm - t.IslandFalloff * radial - t.Canyon*MathF.Exp(-canyon*canyon*80);
            heights[i,j] = (int)MathF.Round(Math.Clamp(h,0,1)*t.Height);
        }
        int At(int i,int j) => i<0 || j<0 || i>=n || j>=n ? 0 : heights[i,j];
        for (int i=0;i<n;i++)
        for (int j=0;j<n;j++)
        {
            int h=heights[i,j];
            if (h == 0) continue;
            int x=i-half+t.CenterX,z=j-half+t.CenterZ;
            int bottom = Math.Min(Math.Min(At(i-1,j),At(i+1,j)),Math.Min(At(i,j-1),At(i,j+1)));
            float level = h/(float)t.Height;
            Vector3 surface = level >= t.Snowline ? new(229,242,254) : level <= t.BeachLevel ? new(233,202,142)
                : h-bottom > 3 ? new(130,119,108) : new(95,153,68);
            foreach (var region in regions)
            {
                Vector3 biome = region.Biome switch
                {
                    1 => new(224,195,132), 2 => new(73,65,82), 3 => new(231,243,255), _ => new(36,106,64)
                };
                surface = Vector3.Lerp(surface,biome,region.Weight(new(x,t.Base+h,z)));
            }
            surface *= .8F + .31F*Noise(x*.41F,z*.41F,t.Seed+9);
            // 封闭顶部、外露崖壁和底面，省去内部不可见体素。
            for (int y=h;y>=Math.Max(1,Math.Min(h,bottom+1));y--)
                layer.Add(new(x,t.Base+y,z),new(Color(y==h ? surface : new Vector3(118,98,86)*(.8F+.18F*MathF.Cos(y)))));
            layer.Add(new(x,t.Base,z),new(new Rgba32(85,69,60)));
        }
        return layer.Finish();
    }

    private static VoxelWorld Clouds(VoxelWorld source, VolumetricCloudSettings c, int dx, int dz)
    {
        if (c.Coverage <= 0 || c.Density <= 0) return source;
        var layer = new Overlay(source);
        int half=c.Size/2;
        for (int k=0;k<c.Layers;k++)
        for (int i=-half;i<c.Size-half;i++)
        for (int j=-half;j<c.Size-half;j++)
        {
            float x=(i-dx*(1+.28F*k))/c.Scale,z=(j-dz*(1+.28F*k))/c.Scale;
            int seed=c.Seed+97*k;
            float bank=.65F*Noise(x,z,seed)+.25F*Noise(x*2.3F,z*2.3F,seed+1)+.1F*Noise(x*5,z*5,seed+2);
            float edge=Math.Clamp((half-Math.Max(Math.Abs(i),Math.Abs(j)))/(half*.22F),0,1);
            float body=(bank+c.Coverage-.96F)*2.2F*edge;
            int baseLift = (int)MathF.Round(c.Thickness * (.42F*Noise(x*.7F,z*.7F,seed+6)
                + .12F*Noise(x*2.7F,z*2.7F,seed+9) - .24F));
            if (body<=0) continue;
            int height=(int)MathF.Round(c.Thickness*Math.Min(1,body));
            float depth=0;
            for (int y=height-1;y>=0;y--)
            {
                float turbulence=Noise(x*4+y*.15F,z*4-y*.11F,seed+4);
                float density=c.Density*(body+.52F*(turbulence-.5F));
                if (density<.085F || Noise(i+y*23,j-y*17,seed+3)>Math.Min(1,.25F+density*1.4F)) continue;
                float light=1-c.ShadowStrength*(1-MathF.Exp(-depth*.36F));
                var color=Vector3.Lerp(new(108,132,169),new(252,250,241),light);
                var p=new VoxelCoord64(i+c.CenterX,c.Altitude+baseLift+k*(c.Thickness+4)+y,j+c.CenterZ);
                layer.Add(p,new(Color(color)));
                depth+=density;
            }
        }
        return layer.Finish();
    }
}

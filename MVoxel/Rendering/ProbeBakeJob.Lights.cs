using System.Numerics;
using MVoxel.Voxels;

namespace MVoxel.Rendering;

internal sealed partial class ProbeBakeJob
{
    private SceneLight[] _lights = [];
    private readonly List<SceneLight> _changedLights = [];
    internal int LightCount => _lights.Length;
    internal int LitProbes { get; private set; }

    // 每探针两个保守包围盒，不保留逐方向的命中或逐灯的遮挡记录。
    internal struct Dependency
    {
        internal Footprint Faces;
        internal Footprint Shadows;
        internal bool Lit;
    }

    internal struct Footprint
    {
        private Vector3 _low, _high;
        private bool _valid;

        internal void Include(Vector3 point)
        {
            _low = _valid ? Vector3.Min(_low, point) : point;
            _high = _valid ? Vector3.Max(_high, point) : point;
            _valid = true;
        }

        internal readonly bool Overlaps(Vector3 low, Vector3 high) =>
            _valid && _low.X <= high.X && _low.Y <= high.Y && _low.Z <= high.Z &&
            _high.X >= low.X && _high.Y >= low.Y && _high.Z >= low.Z;

        internal readonly bool InRange(in SceneLight light)
        {
            if (!_valid) return false;
            if (light.Kind is SceneLightKind.Area or SceneLightKind.Directional) return true;
            var closest = Vector3.Clamp(light.Position, _low, _high);
            return Vector3.DistanceSquared(closest, light.Position) <= light.Range * light.Range;
        }
    }

    // 沿用实时着色器的范围、锥角与配光。面积灯只取中心，固定所有采样以便局部重烘。
    private Vector3 IncidentLight(in VoxelDda.Hit hit, ref Dependency dependency)
    {
        var normal = new Vector3(hit.Normal.X, hit.Normal.Y, hit.Normal.Z);
        var result = Vector3.Zero;
        foreach (ref readonly var lamp in _lights.AsSpan())
        {
            var toLight = -lamp.Direction;
            var attenuation = 1F;
            var shadowDistance = _maximumDistance;
            if (lamp.Kind != SceneLightKind.Directional)
            {
                var delta = lamp.Position - hit.Point;
                var d2 = MathF.Max(delta.LengthSquared(), .0001F);
                if (!float.IsFinite(d2)) continue;
                var distance = MathF.Sqrt(d2);
                toLight = delta / distance;
                shadowDistance = distance - .05F;
                var cosine = Vector3.Dot(-toLight, lamp.Direction);
                if (lamp.Kind == SceneLightKind.Area)
                {
                    if (cosine <= 0F) continue;
                    attenuation = 4F * lamp.HalfWidth * lamp.HalfHeight * cosine / (MathF.PI * d2);
                }
                else
                {
                    if (distance >= lamp.Range) continue;
                    var ratio2 = d2 / (lamp.Range * lamp.Range);
                    var window = 1F - ratio2 * ratio2;
                    attenuation = window * window / d2;
                    if (lamp.Kind == SceneLightKind.Spot)
                    {
                        var outer = MathF.Cos(lamp.SpotAngleDegrees * (MathF.PI / 180F));
                        var inner = MathF.Cos(lamp.InnerSpotAngleDegrees * (MathF.PI / 180F));
                        var t = Math.Clamp((cosine - outer) / MathF.Max(.0001F, inner - outer), 0F, 1F);
                        attenuation *= t * t * (3F - 2F * t);
                    }
                    var axis = Math.Clamp(cosine, 0F, 1F);
                    attenuation *= lamp.Profile switch
                    {
                        1 => MathF.Pow(axis, 6F),
                        2 => MathF.Pow(axis, .35F),
                        3 => Math.Clamp(.25F + 1.5F * (1F - axis * axis), 0F, 1F),
                        _ => 1F
                    };
                }
            }
            var ndl = Vector3.Dot(normal, toLight);
            if (ndl <= 0F || attenuation <= 0F) continue;
            if ((lamp.CastShadows || lamp.Kind == SceneLightKind.Area) && shadowDistance > 0F)
            {
                var start = hit.Point + normal * .05F + toLight * .02F;
                if (CompletedCache is not null)
                {
                    dependency.Shadows.Include(start);
                    dependency.Shadows.Include(start + toLight * shadowDistance);
                }
                if (VoxelDda.HasHitInBounds(_world, start, toLight, shadowDistance, _minimum, _maximum))
                    continue;
            }
            result += lamp.Color * (lamp.Intensity * ndl * attenuation);
        }
        return result;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MVoxel.Core;
using MVoxel.Voxels;

namespace MVoxel.Scene;

[JsonConverter(typeof(JsonStringEnumConverter<GeometryShape>))]
public enum GeometryShape
{
    Box, Sphere, Ellipsoid, Cylinder, Cone, Frustum, Pyramid, Prism, Capsule, Torus, Pipe
}

/// <summary>尺寸以格为单位，原点在底面中心，默认沿 Y 轴向上。</summary>
public sealed record GeometryParameters
{
    public const int MaxSize = 128;
    public GeometryShape Shape { get; init; }
    public int Width { get; init; } = 16;
    public int Height { get; init; } = 16;
    public int Depth { get; init; } = 16;
    public int Radius { get; init; } = 8;
    public int TopRadius { get; init; } = 4;
    public int TubeRadius { get; init; } = 2;
    public int Sides { get; init; } = 6;
    public int Axis { get; init; } = 1;
    public bool Hollow { get; init; }
    public int Thickness { get; init; } = 1;
    public Rgba32 Color { get; init; } = new(160, 192, 226, 255);
    public ushort MaterialSlot { get; init; }
    public bool Emissive { get; init; }

    [JsonIgnore]
    public VoxelValue Value => new(Color, MaterialSlot, (byte)((Emissive ? VoxelFlags.Emissive : 0) |
        (Color.A < 255 ? VoxelFlags.Translucent : 0)));

    public GeometryParameters Normalize()
    {
        var shape = Enum.IsDefined(Shape) ? Shape : GeometryShape.Box;
        int radius = Math.Clamp(Radius, shape is GeometryShape.Pipe or GeometryShape.Torus ? 2 : 1, shape == GeometryShape.Torus ? MaxSize / 2 - 1 : MaxSize / 2);
        return this with
        {
            Shape = shape, Radius = radius, Axis = Math.Clamp(Axis, 0, 2),
            Width = Math.Clamp(Width, 1, MaxSize), Depth = Math.Clamp(Depth, 1, MaxSize),
            Height = Math.Clamp(Height, shape == GeometryShape.Capsule ? radius * 2 : 1, MaxSize),
            TopRadius = Math.Clamp(TopRadius, 0, MaxSize / 2),
            TubeRadius = Math.Clamp(TubeRadius, 1, Math.Max(1, Math.Min(radius - 1, MaxSize / 2 - radius))),
            Sides = Math.Clamp(Sides, 3, 32),
            Thickness = Math.Clamp(Thickness, 1, shape == GeometryShape.Pipe ? radius - 1 : MaxSize / 2)
        };
    }

    internal ulong Signature()
    {
        ulong hash = 14695981039346656037UL;
        foreach (int n in new int[] { 1, (int)Shape, Width, Height, Depth, Radius, TopRadius, TubeRadius,
                     Sides, Axis, Hollow ? 1 : 0, Thickness, Color.R, Color.G, Color.B, Color.A, MaterialSlot, Emissive ? 1 : 0 })
            hash = unchecked((hash ^ (uint)n) * 1099511628211UL);
        return hash;
    }

    internal (int W, int H, int D) Dimensions => Shape switch
    {
        GeometryShape.Box or GeometryShape.Pyramid or GeometryShape.Ellipsoid => (Width, Height, Depth),
        GeometryShape.Sphere => (2 * Radius, 2 * Radius, 2 * Radius),
        GeometryShape.Frustum => (2 * Math.Max(Radius, TopRadius), Height, 2 * Math.Max(Radius, TopRadius)),
        GeometryShape.Torus => (2 * (Radius + TubeRadius), 2 * TubeRadius, 2 * (Radius + TubeRadius)),
        _ => (2 * Radius, Height, 2 * Radius)
    };

    // 按格心采样。壳层使用六邻域到外部的距离，斜面和尖端也保留至少一层。
    internal VoxelWorld Generate(int budget, out bool truncated)
    {
        var (w, h, d) = Dimensions;
        if (Shape == GeometryShape.Box)
        {
            int inner = Hollow ? Math.Max(0, w - 2 * Thickness) * Math.Max(0, h - 2 * Thickness) *
                                 Math.Max(0, d - 2 * Thickness) : 0;
            if (w * h * d - inner > budget)
            {
                truncated = true;
                return new VoxelWorld();
            }
        }
        int stride = w + 2, plane = stride * (d + 2);
        var mask = new byte[plane * (h + 2)];
        int Index(int x, int y, int z) => (y + 1) * plane + (z + 1) * stride + x + 1;
        bool shell = Hollow && Shape != GeometryShape.Pipe;
        double sector = Math.Tau / Sides, apothem = Radius * Math.Cos(sector / 2);
        int solidCount = 0;
        for (int y = 0; y < h; y++)
        {
            double v = y + .5 - h * .5;
            double t = h == 1 ? 0 : (double)y / (h - 1);
            double r = Radius + ((Shape == GeometryShape.Frustum ? TopRadius : 0) - Radius) * t;
            for (int z = 0; z < d; z++)
            for (int x = 0; x < w; x++)
            {
                double u = x + .5 - w * .5, q = z + .5 - d * .5;
                double radial = u * u + q * q;
                bool inside = Shape switch
                {
                    GeometryShape.Box => true,
                    GeometryShape.Ellipsoid => u*u/(w*w) + v*v/(h*h) + q*q/(d*d) <= .25,
                    GeometryShape.Sphere => radial + v*v <= Radius*Radius,
                    GeometryShape.Capsule => radial + Square(Math.Max(0, Math.Abs(v) - (h * .5 - Radius))) <= Radius*Radius,
                    GeometryShape.Cone or GeometryShape.Frustum => radial <= Math.Max(.5, r*r),
                    GeometryShape.Pyramid => Math.Abs(u) <= Math.Max(.5, w * (1-t) * .5) &&
                                             Math.Abs(q) <= Math.Max(.5, d * (1-t) * .5),
                    GeometryShape.Prism => Math.Sqrt(radial) * Math.Cos(Math.IEEERemainder(Math.Atan2(q, u), sector)) <= apothem,
                    GeometryShape.Torus => Square(Math.Sqrt(radial) - Radius) + v*v <= TubeRadius*TubeRadius,
                    GeometryShape.Pipe => radial <= Radius*Radius && radial >= Square(Radius - Thickness),
                    _ => radial <= Radius*Radius
                };
                if (!inside) continue;
                if (!shell && ++solidCount > budget)
                {
                    truncated = true;
                    return new VoxelWorld();
                }
                int i = Index(x,y,z);
                mask[i] = shell ? (byte)(1 + Math.Min(mask[i-1], Math.Min(mask[i-stride], mask[i-plane]))) : (byte)1;
            }
        }

        var world = new VoxelWorld();
        var writer = world.CreateBulkWriter();
        int count = 0;
        var value = Value;
        for (int y = h-1; y >= 0; y--)
        for (int z = d-1; z >= 0; z--)
        for (int x = w-1; x >= 0; x--)
        {
            int i = Index(x,y,z);
            if (mask[i] == 0) continue;
            if (shell)
            {
                mask[i] = (byte)Math.Min(mask[i], 1 + Math.Min(mask[i+1], Math.Min(mask[i+stride], mask[i+plane])));
                if (mask[i] > Thickness) continue;
            }
            if (++count > budget)
            {
                truncated = true;
                return new VoxelWorld();
            }
            int a = x - w/2, b = z - d/2;
            writer.Set(Axis switch
            {
                0 => new VoxelCoord64(y, -a, b),
                2 => new VoxelCoord64(a, -b, y),
                _ => new VoxelCoord64(a, y, b)
            }, value);
        }
        truncated = false;
        return world;
        static double Square(double x) => x*x;
    }
}

public static partial class SceneComponentTypes
{
    public const string GeometryRenderer = "mvoxel.geometryrenderer";
    public static bool IsGeometryRenderer(ComponentRecord? component) => component?.TypeId == GeometryRenderer;

    public static ComponentRecord CreateGeometryRenderer(GeometryParameters parameters)
    {
        var component = new ComponentRecord { TypeId = GeometryRenderer, SchemaVersion = 1 };
        WriteGeometryRenderer(component, parameters);
        return component;
    }

    public static GeometryParameters ReadGeometryRenderer(ComponentRecord component)
    {
        if (component.Data.ValueKind == JsonValueKind.Object && component.Data.TryGetProperty("geometry", out var data))
        {
            try { return (data.Deserialize<GeometryParameters>() ?? new()).Normalize(); }
            catch (JsonException) { }
        }
        return new();
    }

    public static void WriteGeometryRenderer(ComponentRecord component, GeometryParameters parameters)
    {
        if (!IsGeometryRenderer(component)) throw new ArgumentException(nameof(component));
        var root = component.Data.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(component.Data.GetRawText())!.AsObject() : new JsonObject();
        root["geometry"] = JsonSerializer.SerializeToNode(parameters.Normalize());
        component.Data = JsonSerializer.SerializeToElement(root);
    }
}

namespace MVoxel.Rendering;

/// <summary>世界 XZ 平面上的区域。0 无限，1 方形，2 圆形。距离是半边长或半径。</summary>
public record struct EnvironmentArea
{
    public int Shape;
    public float Radius = 50F;
    public float CenterX;
    public float CenterZ;

    public EnvironmentArea() { }

    public void Normalize()
    {
        Shape = Math.Clamp(Shape, 0, 2);
        Radius = float.IsFinite(Radius) ? Math.Clamp(Radius, 1F, 100000F) : 50F;
        CenterX = float.IsFinite(CenterX) ? CenterX : 0F;
        CenterZ = float.IsFinite(CenterZ) ? CenterZ : 0F;
    }
}

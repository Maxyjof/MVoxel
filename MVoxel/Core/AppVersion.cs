namespace MVoxel.Core;

internal static class AppVersion
{
    public static readonly string Current = typeof(AppVersion).Assembly.GetName().Version!.ToString(3);
}

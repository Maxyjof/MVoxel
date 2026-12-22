using System.Text.Json;
using MVoxel.Project;

namespace MVoxel.Cli;

internal static partial class Program
{
    private static int RunPluginPreflight(string folder, string pluginId)
    {
        var project = ProjectLayout.Open(folder, ensureDirectories: false);
        var report = PluginManager.Preflight(project, pluginId);
        Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
        return report.Ok ? 0 : 2;
    }
}

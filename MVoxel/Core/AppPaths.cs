namespace MVoxel.Core;

/// <summary>
/// 编辑器本地数据路径与便携模式
/// </summary>
public static class AppPaths
{
    public static string BaseDirectory { get; } = ResolveBaseDirectory();

    private static string ResolveBaseDirectory()
    {
        var binary = new DirectoryInfo(AppContext.BaseDirectory);
        // 打包入口位于 Runtime 的上一级。常规开发输出仍使用自己的目录。
        return binary.Name.Equals("Runtime", StringComparison.OrdinalIgnoreCase) &&
            binary.Parent is { } root && Environment.ProcessPath is { } exe &&
            string.Equals(Path.GetDirectoryName(exe), root.FullName, StringComparison.OrdinalIgnoreCase)
            ? root.FullName : AppContext.BaseDirectory;
    }

    public static string LogDirectory => Path.Combine(DataDirectory, "Logs");
    public static bool IsPortable => true;
    private static string PortableData => Path.Combine(BaseDirectory, "MVoxelData");
    // 只接受由 CLI 创建的会话编号，不能通过环境变量将数据写入任意路径。
    public static string DataDirectory { get; } =
        Environment.GetEnvironmentVariable("MVOXEL_HEADLESS") == "1" &&
        Guid.TryParseExact(Environment.GetEnvironmentVariable("MVOXEL_SESSION"), "N", out var session)
            ? Path.Combine(PortableData, "Temp", session.ToString("N")) : PortableData;
    public static string TemporaryDirectory => Path.Combine(DataDirectory, "Temp");

    public static void ConfigureProcessTemp()
    {
        Directory.CreateDirectory(TemporaryDirectory);
        Environment.SetEnvironmentVariable("TEMP", TemporaryDirectory);
        Environment.SetEnvironmentVariable("TMP", TemporaryDirectory);
    }

    /// <summary>编辑器配置目录</summary>
    public static string ConfigDirectory => Path.Combine(DataDirectory, "Config");

    /// <summary>编辑器级插件目录</summary>
    public static string PluginDirectory => Path.Combine(PortableData, "Plugins");

    /// <summary>可重建的Vulkan SPIR-V编译缓存</summary>
    public static string ShaderCacheDirectory => Path.Combine(PortableData, "Cache", "Shaders");

    /// <summary>运行中编辑器的本机控制端点文件</summary>
    public static string EditorEndpointPath => Path.Combine(DataDirectory, "editor.endpoint");

    /// <summary>运行期间使用的当前日志文件</summary>
    public static string LogFilePath => Path.Combine(LogDirectory, "log");

    /// <summary>已关闭日志文件</summary>
    public static string OldLogFilePath => Path.Combine(LogDirectory, "old_log");

    /// <summary>
    /// 崩溃报告专用文件。运行日志在下次启动时会被归档覆盖，崩溃报告必须单独保留，
    /// 否则连续两次启动后现场就丢了
    /// </summary>
    public static string CrashLogFilePath => Path.Combine(LogDirectory, "crash_log");

    /// <summary>返回指定名称的编辑器配置文件路径</summary>
    public static string ConfigPath(string fileName) => Path.Combine(ConfigDirectory, fileName);

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(PluginDirectory);
    }
}

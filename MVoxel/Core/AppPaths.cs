namespace MVoxel.Core;

/// <summary>
/// 编辑器本地数据路径与便携模式
/// </summary>
public static class AppPaths
{
    public static string BaseDirectory => AppContext.BaseDirectory;
    public static bool IsPortable => true;
    public static string DataDirectory => Path.Combine(BaseDirectory, "MVoxelData");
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
    public static string PluginDirectory => Path.Combine(DataDirectory, "Plugins");

    /// <summary>可重建的Vulkan SPIR-V编译缓存</summary>
    public static string ShaderCacheDirectory => Path.Combine(DataDirectory, "Cache", "Shaders");

    /// <summary>运行中编辑器的本机控制端点文件</summary>
    public static string EditorEndpointPath => Path.Combine(DataDirectory, "editor.endpoint");

    /// <summary>运行期间使用的当前日志文件</summary>
    public static string LogFilePath => Path.Combine(DataDirectory, "log");

    /// <summary>已关闭日志文件</summary>
    public static string OldLogFilePath => Path.Combine(DataDirectory, "old_log");

    /// <summary>
    /// 崩溃报告专用文件。运行日志在下次启动时会被归档覆盖，崩溃报告必须单独保留，
    /// 否则连续两次启动后现场就丢了
    /// </summary>
    public static string CrashLogFilePath => Path.Combine(DataDirectory, "crash_log");

    /// <summary>返回指定名称的编辑器配置文件路径</summary>
    public static string ConfigPath(string fileName) => Path.Combine(ConfigDirectory, fileName);

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(PluginDirectory);
    }
}

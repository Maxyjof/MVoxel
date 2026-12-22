using MVoxel.Core;
using MVoxel.Editor;

namespace MVoxel;

/// <summary>
/// 应用入口，直接启动体素编辑器
/// </summary>
internal static class Program
{
    /// <summary>
    /// 进程主入口，把控制权完整交给编辑器应用
    /// </summary>
    /// <param name="args">命令行参数，支持 --project 指定启动项目</param>
    private static void Main(string[] args)
    {
        if (args is ["--package-shaders"])
        {
            try { Editor.Rendering.Vulkan.VulkanVoxelRenderPipeline.PackageShaders(); }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                Environment.ExitCode = 1;
            }
            return;
        }
        // 先按调用者的工作目录解析相对工程路径，再将原生库产生的相对文件收进数据目录。
        try
        {
            for (int i = 0; i < args.Length; i++)
                if (!args[i].StartsWith('-')) args[i] = Path.GetFullPath(args[i]);
            AppPaths.ConfigureProcessTemp();
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Directory.SetCurrentDirectory(AppPaths.LogDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"无法初始化便携目录，请解压到可写位置。{ex.Message}");
            Environment.ExitCode = 1;
            return;
        }
        MVoxelLog.Initialize();
        MVoxelLog.Info($"启动 MVoxel，程序目录：{AppPaths.BaseDirectory}");
        try
        {
            EditorApplication.Run(args);
        }
        catch (Exception exception)
        {
            MVoxelLog.RecordCrash("应用主循环异常结束", exception);
            Console.Error.WriteLine(exception);
            Environment.ExitCode = 1;
        }
        finally
        {
            MVoxelLog.Shutdown();
        }
    }
}

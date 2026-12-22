namespace MVoxel.Editor;

/// <summary>
/// 编辑器应用生命周期入口，负责创建 Vulkan 主窗口
/// </summary>
public static class EditorApplication
{
    // 仍用同一套 Vulkan 交换链和 ImGui 帧循环，只禁止原生窗口显示及桌面交互。
    internal static bool Headless { get; } = Environment.GetEnvironmentVariable("MVOXEL_HEADLESS") == "1";

    internal static int FrameDimension(string key, int fallback, int minimum)
    {
        var raw = Environment.GetEnvironmentVariable(key);
        if (raw is null) return fallback;
        if (!int.TryParse(raw, out var value) || value < minimum || value > 8192)
            throw new ArgumentException($"{key}: {minimum}..8192");
        return value;
    }

    private static System.Diagnostics.Process? OpenOwner()
    {
        if (!Headless || Environment.GetEnvironmentVariable("MVOXEL_PARENT_PID") is not { } raw)
            return null;
        if (!int.TryParse(raw, out var pid) || pid <= 0 || pid == Environment.ProcessId)
            throw new ArgumentException("Invalid MVOXEL_PARENT_PID");
        return System.Diagnostics.Process.GetProcessById(pid);
    }

    /// <summary>
    /// 启动主编辑器循环
    /// 独立欢迎窗口由主窗口持有，以便关闭项目后重新打开并统一施加模态输入拦截
    /// </summary>
    /// <param name="args">命令行参数，透传给主窗口</param>
    public static void Run(string[] args)
    {
        using var owner = OpenOwner();
        // 部分 Windows 环境无法初始化 DirectInput 手柄，仍可正常使用键鼠。
        OpenTK.Windowing.Desktop.GLFWProvider.SetErrorCallback((code, message) =>
        {
            if (message == "Win32: Failed to create interface")
                Core.MVoxelLog.Info(message);
            else
                // 不能让托管异常跨越 GLFW 的原生回调边界，否则可能直接终止进程。
                // 初始化与设备创建仍由调用方检查返回值并报告失败。
                Core.MVoxelLog.Warn($"GLFW {code}: {message}");
        });
        using (var editor = ImGuiEditorWindow.Create(args))
        {
            if (owner is not null)
            {
                owner.Exited += (_, _) => editor.RequestWorkerStop();
                owner.EnableRaisingEvents = true;
                if (owner.HasExited) return;
            }
            editor.Run();
        }
    }
}

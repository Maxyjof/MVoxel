using System.Diagnostics;
using System.Text.Json;
using MVoxel.Project;

namespace MVoxel.Cli;

internal static partial class Program
{
    private static bool _headless;

    private static int RunHeadless(string[] args)
    {
        if (args.Length < 3) throw new ArgumentException("--headless <project> [--size WxH] <command>");
        var project = ProjectLayout.Open(args[1], ensureDirectories: false);
        args = args[2..];
        int width = 1920, height = 1080;
        if (args[0] == "--size")
        {
            if (args.Length < 3 || args[1].Split('x', 'X') is not [var w, var h] ||
                !int.TryParse(w, out width) || !int.TryParse(h, out height) ||
                width is < 320 or > 8192 || height is < 240 or > 8192)
                throw new ArgumentException("--size expects WxH (320x240 to 8192x8192)");
            args = args[2..];
        }
        string? language = null;
        if (args[0] == "--language")
        {
            if (args.Length < 3 || args[1] is not ("en" or "zh")) throw new ArgumentException("--language en|zh");
            language = args[1];
            args = args[2..];
        }
        if (args[0] == "--mcp" && args is not (["--mcp"] or ["--mcp", "--compact"]))
            throw new ArgumentException("Expected --mcp [--compact]");

        var data = Path.GetDirectoryName(_editorEndpointPath)!;
        var exe = Path.Combine(Path.GetDirectoryName(data)!, "MVoxel.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException($"Missing {exe}. Use --editor-directory.");
        var id = Guid.NewGuid().ToString("N");
        var session = Path.Combine(data, "Temp", id);
        _editorEndpointPath = Path.Combine(session, "editor.endpoint");
        _headless = true;
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--project", project.RootPath }
        };
        start.Environment["MVOXEL_HEADLESS"] = "1";
        start.Environment["MVOXEL_SESSION"] = id;
        start.Environment["MVOXEL_PARENT_PID"] = Environment.ProcessId.ToString();
        start.Environment["MVOXEL_WIDTH"] = width.ToString();
        start.Environment["MVOXEL_HEIGHT"] = height.ToString();
        if (language != null)
        {
            var config = Directory.CreateDirectory(Path.Combine(session, "Config"));
            File.WriteAllText(Path.Combine(config.FullName, "language.txt"), language);
        }
        using var worker = Process.Start(start) ?? throw new IOException("Cannot start MVoxel");
        worker.StandardInput.Close();
        // Native libraries can print on stdout. Keep the JSON-RPC stream exclusively for CLI responses.
        worker.BeginOutputReadLine();
        worker.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine(e.Data); };
        worker.BeginErrorReadLine();
        bool ready = false;
        try
        {
            WaitForProject(worker);
            ready = true;
            if (args[0] != "--mcp") return RunHumanCommand(args);
            _compact = args.Length == 2;
            RunMcp();
            return 0;
        }
        finally
        {
            if (!worker.HasExited && ready)
            {
                try { CallEditor("editor.exitEditor", JsonSerializer.SerializeToElement(new { discard = true })); }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
                {
                    if (!worker.WaitForExit(500)) Console.Error.WriteLine(ex.Message);
                }
            }
            if (!worker.WaitForExit(ready ? 15000 : 500))
            {
                worker.Kill(entireProcessTree: true);
                worker.WaitForExit();
                Console.Error.WriteLine("MVoxel worker stopped before a clean shutdown.");
            }
            if (Directory.Exists(session))
            {
                if (!ready || worker.ExitCode != 0 || Directory.Exists(Path.Combine(session, "Recovery")) ||
                    File.Exists(Path.Combine(session, "Logs", "crash_log")) ||
                    Directory.EnumerateFiles(Path.Combine(session, "Logs")).Any(file =>
                        Path.GetFileName(file) is not ("log" or "old_log" or "imgui.ini")))
                    Console.Error.WriteLine($"Worker data retained at {session}");
                else
                {
                    try { Directory.Delete(session, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { Console.Error.WriteLine($"Worker cleanup: {ex.Message}"); }
                }
            }
        }
    }

    private static void WaitForProject(Process worker)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromMinutes(3))
        {
            if (worker.WaitForExit(80)) throw new IOException($"MVoxel exited during startup ({worker.ExitCode}).");
            if (!File.Exists(_editorEndpointPath)) continue;
            var status = (JsonElement)CallEditor("editor.status", JsonSerializer.SerializeToElement(new { }));
            if (status.GetProperty("processId").GetInt32() != worker.Id ||
                !status.GetProperty("headless").GetBoolean() || status.GetProperty("windowVisible").GetBoolean())
                throw new InvalidOperationException("Unexpected worker identity or visible editor.");
            if (status.GetProperty("projectBusy").GetBoolean()) continue;
            if (!status.GetProperty("hasProject").GetBoolean()) throw new IOException("Cannot open project.");
            return;
        }
        throw new TimeoutException("MVoxel project startup exceeded 180 seconds.");
    }
}

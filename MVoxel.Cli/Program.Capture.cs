using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using MVoxel.Editor;

namespace MVoxel.Cli;

internal static partial class Program
{
    private static void PrintCaptureHelp()
    {
        Console.WriteLine("  --screenshot <new.png> [--view] [--timeline <asset>] [--frame N]");
        Console.WriteLine("  --record <new.mp4> [--view] [--timeline <asset>] [--frame N] [--frames 90] [--fps 30] [--events file.json]");
        Console.WriteLine("      Default: editor UI without OS chrome. --view: render only, 1920x1080 realtime.");
        Console.WriteLine("      View options: --width W --height H --camera <name> --samples N (path tracing, required for .exr).");
        Console.WriteLine("      Timeline paths are relative to Assets. Each output frame advances one source frame.");
        Console.WriteLine("      --clip <root name> instead of --timeline records the bound animation in the hidden UI.");
        Console.WriteLine("      UI timeline assets and event scripts require --headless. Events: [{\"frame\":0,\"commandId\":\"...\",\"arguments\":{}}].");
    }

    // MCP 与便捷命令共用完成条件。入队成功并不等于文件已经写完。
    private static JsonElement WaitForCapture(string name, JsonElement arguments, JsonElement result)
    {
        var video = name is "editor.exportVideo" or "video.export";
        if (!video && name is not ("editor.captureView" or "editor.captureWindow")) return result;
        var path = result.TryGetProperty(video ? "outputPath" : "path", out var output)
            ? output.GetString() : arguments.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("Missing capture path.");
        var query = JsonSerializer.SerializeToElement(new { path });
        var timeout = video ? 86400 : arguments.TryGetProperty("timeoutSeconds", out var seconds) ? seconds.GetInt32() + 30 : 330;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < timeout)
        {
            var reply = (JsonElement)CallEditor(video ? "editor.exportStatus" : "editor.captureStatus", query);
            var state = video ? reply.GetProperty("export") : reply;
            var phase = state.GetProperty(video ? "phase" : "status").GetString();
            if (phase == "completed")
            {
                if (new FileInfo(path) is not { Exists: true, Length: > 0 })
                    throw new IOException($"Capture produced no data: {path}");
                return reply;
            }
            if (phase is not ("queued" or "preparing" or "rendering" or "encoding"))
            {
                var message = video ? state.GetProperty("message").GetString() : phase;
                throw new IOException($"{name}: {message} ({path})");
            }
            Thread.Sleep(video ? 250 : clock.ElapsedMilliseconds < 200 ? 5 : 50);
        }
        throw new TimeoutException($"{name} timed out: {path}");
    }

    private static int RunCapture(string[] args)
    {
        var recording = args[0] == "--record";
        if (args.Length < 2 || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--"))
            throw new ArgumentException($"{args[0]} requires a new output path.");
        var path = Path.GetFullPath(args[1]);
        if (File.Exists(path) || Directory.Exists(path)) throw new IOException($"Output already exists: {path}");
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < args.Length; i++)
        {
            var key = args[i];
            if (key is not ("--view" or "--timeline" or "--clip" or "--frame" or "--width" or "--height" or "--camera" or "--samples")
                && !(recording && key is ("--frames" or "--fps" or "--events")))
                throw new ArgumentException($"Unsupported {args[0]} option: {key}");
            if (key != "--view" && (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--")))
                throw new ArgumentException($"Missing value: {key}");
            if (!options.TryAdd(key, args[i])) throw new ArgumentException($"Repeated option: {key}");
        }
        int Number(string key, int fallback, int min, int max)
        {
            if (!options.TryGetValue(key, out var raw)) return fallback;
            if (!int.TryParse(raw, out var value) || value < min || value > max)
                throw new ArgumentException($"{key} must be {min}–{max}.");
            return value;
        }

        var view = options.ContainsKey("--view");
        var timeline = options.GetValueOrDefault("--timeline");
        var clip = options.GetValueOrDefault("--clip");
        if (clip != null && (!_headless || view || timeline != null))
            throw new ArgumentException("--clip requires --headless and cannot be combined with --view or --timeline.");
        var seek = clip == null && (timeline != null || options.ContainsKey("--frame"));
        var first = Number("--frame", 0, 0, 10_000_000);
        var count = Number("--frames", recording ? 90 : 1, 1, 1_000_000);
        var fps = Number("--fps", 30, 1, 240);
        var samples = Number("--samples", 0, 1, 16384);
        var width = Number("--width", 1920, 16, 8192);
        var height = Number("--height", 1080, 16, 8192);
        if (!view && options.Keys.Any(k => k is "--width" or "--height" or "--camera" or "--samples"))
            throw new ArgumentException("Only --view accepts --width, --height, --camera and --samples.");
        if (recording && view && (width % 2 != 0 || height % 2 != 0))
            throw new ArgumentException("MP4 requires even dimensions.");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (recording ? ext != ".mp4" : ext != ".png" && !(ext == ".exr" && samples > 0))
            throw new ArgumentException("Expected .mp4 for recordings, .png for screenshots or .exr with --view --samples N.");
        if (!_headless && ((!view && timeline != null) || options.ContainsKey("--events")))
            throw new ArgumentException("UI timeline assets and event scripts require --headless.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        static JsonElement Exec(string commandId, object arguments) =>
            (JsonElement)CallEditor("editor.exec", JsonSerializer.SerializeToElement(new { commandId, arguments }));
        if (clip != null)
        {
            var state = Exec("clip.state", new { name = clip });
            var last = state.GetProperty("LengthFrames").GetInt32();
            if (recording && !options.ContainsKey("--frames")) count = last - first + 1;
            if (count is < 1 or > 1000000 || first + count - 1 > last)
                throw new ArgumentException($"Animation range must be within 0..{last}.");
        }
        if (seek)
        {
            var asset = timeline == null ? default : Exec("timeline.get", new { path = timeline }).GetProperty("timeline");
            static int ReadLength(JsonElement value) => value.TryGetProperty("lengthFrames", out var lower)
                ? lower.GetInt32() : value.GetProperty("LengthFrames").GetInt32();
            var length = timeline == null ? ReadLength(Exec("timeline.state", new { }))
                : ReadLength(asset);
            if (first + count - 1 > length)
                throw new ArgumentException($"Requested frame {first + count - 1} exceeds timeline end {length}. Reduce --frame or --frames.");
            if (!view && timeline != null)
                Exec("timeline.set", new { timeline = asset, save = false });
        }

        var events = ReadCaptureEvents(options.GetValueOrDefault("--events"), count);
        JsonElement CaptureFrame(int index, string destination)
        {
            if (events.TryGetValue(index, out var commands))
                foreach (var command in commands) CallEditor("editor.exec", command);
            if (clip != null) Exec("clip.seek", new { name = clip, frame = first + index });
            else if (!view && seek) Exec("timeline.seek", new { frame = first + index });
            var fields = new Dictionary<string, object> { ["path"] = destination };
            if (view)
            {
                fields["width"] = width;
                fields["height"] = height;
                fields["pathTracing"] = samples > 0;
                if (samples > 0) fields["samples"] = samples;
                if (options.TryGetValue("--camera", out var camera)) fields["cameraName"] = camera;
                if (timeline != null) fields["timelinePath"] = timeline;
                if (seek) fields["timelineFrame"] = first + index;
            }
            var parameters = JsonSerializer.SerializeToElement(fields);
            var method = view ? "editor.captureView" : "editor.captureWindow";
            return WaitForCapture(method, parameters, (JsonElement)CallEditor(method, parameters));
        }

        if (!recording)
        {
            Console.WriteLine(CaptureFrame(0, path).GetRawText());
            return 0;
        }
        var folder = Directory.CreateTempSubdirectory("MVoxel-Recording-").FullName;
        string FramePath(int index) => Path.Combine(folder, $"帧-{index:000000}.png");
        using var cancel = new CancellationTokenSource();
        void OnCancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; cancel.Cancel(); }
        Console.CancelKeyPress += OnCancel;
        var started = Stopwatch.StartNew();
        var captured = 0;
        try
        {
            for (var index = 0; index < count; index++)
            {
                // 未指定时间轴时按真实时间节拍抓取，慢帧不丢弃，保证脚本中的事件全部执行。
                if (!seek && clip == null)
                {
                    var delay = (int)(1000L * index / fps - started.ElapsedMilliseconds);
                    if (delay > 0) cancel.Token.WaitHandle.WaitOne(delay);
                }
                cancel.Token.ThrowIfCancellationRequested();
                var file = FramePath(index);
                CaptureFrame(index, file);
                captured++;
                using var input = File.OpenRead(file);
                Span<byte> header = new byte[24];
                input.ReadExactly(header);
                var w = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
                var h = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
                if (index == 0 && !view) (width, height) = (w, h);
                if ((w | h) % 2 != 0 || w != width || h != height)
                    throw new IOException($"MP4 requires fixed even dimensions, got {w}x{h} at frame {index}.");
            }
            cancel.Token.ThrowIfCancellationRequested();
            VideoEncoder.EncodeAsync(folder, path, 0, count, fps, cancel.Token).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(new { status = "completed", path, width, height, frameCount = count, fps,
                durationSeconds = (double)count / fps, source = view ? "view" : "window" }));
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
            // 仅移除本次确实生成的帧，不递归删除未知内容。
            try
            {
                for (var i = 0; i < captured; i++) File.Delete(FramePath(i));
                Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Recording cleanup: {folder}: {ex.Message}");
            }
        }
    }

    private static Dictionary<int, List<JsonElement>> ReadCaptureEvents(string? path, int count)
    {
        var events = new Dictionary<int, List<JsonElement>>();
        if (path == null) return events;
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.EnumerateObject().Any(p => p.Name is not ("frame" or "commandId" or "arguments")))
                throw new ArgumentException("Expected event fields: frame, commandId, arguments.");
            var frame = item.GetProperty("frame").GetInt32();
            var commandId = item.GetProperty("commandId").GetString();
            var arguments = item.TryGetProperty("arguments", out var fields) ? fields : JsonSerializer.SerializeToElement(new { });
            if (frame < 0 || frame >= count || string.IsNullOrWhiteSpace(commandId) || arguments.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"Invalid event at frame {frame}: {commandId}.");
            if (!events.TryGetValue(frame, out var commands)) events[frame] = commands = [];
            commands.Add(JsonSerializer.SerializeToElement(new { commandId, arguments }));
        }
        return events;
    }
}

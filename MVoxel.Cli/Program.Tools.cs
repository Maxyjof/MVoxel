using System.Text.Json;
using System.Text.Json.Nodes;

namespace MVoxel.Cli;

internal static partial class Program
{
    private static void PrintToolsHelp()
    {
        Console.WriteLine("  --tools [name-prefix]   List MCP tools and their JSON input schemas.");
        Console.WriteLine("  --call <name> [arguments.json|JSON|-]   Run one tool. Default arguments: {}.");
        Console.WriteLine("  --batch <steps.json|JSON|->   Run 1..256 tools in order, one JSON result per line.");
        Console.WriteLine("""      Example: [{"name":"editor.status"},{"name":"editor.saveProject"}]""");
        Console.WriteLine("""      Use {"$ref":"0.id"} inside arguments for prior results. Use - for stdin or @path for a file.""");
        Console.WriteLine("      Stops on error. No rollback or implicit project save. Direct captures, video.export and ui.input wait for completion.");
    }

    private static int RunTools(string[] args)
    {
        int index = 0;
        string? name = null;
        try
        {
            if (args is ["--tools"] or ["--tools", _])
            {
                var prefix = args.Length == 2 ? args[1] : "";
                var tools = EnumerateTools().Select(tool => JsonSerializer.SerializeToElement(tool, JsonOptions))
                    .Where(tool => tool.GetProperty("name").GetString()!.StartsWith(prefix, StringComparison.Ordinal));
                Console.WriteLine(JsonSerializer.Serialize(new { tools }, JsonOptions));
                return 0;
            }

            var plan = new List<(string Name, JsonElement Arguments)>();
            if (args[0] == "--call" && args.Length is 2 or 3)
            {
                name = args[1];
                plan.Add((name, args.Length == 3 ? ReadToolInput(args[2]) : EmptyArguments));
            }
            else if (args is ["--batch", var source])
            {
                var steps = ReadToolInput(source);
                if (steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() is < 1 or > 256)
                    throw new ArgumentException("Expected an array of 1..256 tool calls.");
                // 先检查整份调用单，避免格式错误或工具名拼错时已经执行了前面的写入。
                var names = EnumerateTools().Select(tool => JsonSerializer.SerializeToElement(tool, JsonOptions)
                    .GetProperty("name").GetString()!).ToHashSet(StringComparer.Ordinal);
                foreach (var step in steps.EnumerateArray())
                {
                    index = plan.Count;
                    name = null;
                    if (step.ValueKind != JsonValueKind.Object ||
                        step.EnumerateObject().Any(p => p.Name is not ("name" or "arguments")) ||
                        !step.TryGetProperty("name", out var key) || key.ValueKind != JsonValueKind.String)
                        throw new ArgumentException("Each step needs a name and optional arguments object.");
                    name = key.GetString()!;
                    if (!names.Contains(name)) throw new ArgumentException($"Unknown tool: {name}");
                    var input = step.TryGetProperty("arguments", out var payload) ? payload : EmptyArguments;
                    if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an arguments object.");
                    plan.Add((name, input));
                }
            }
            else throw new ArgumentException("Expected --tools [prefix], --call <name> [arguments] or --batch <steps>.");

            var results = new Dictionary<int, JsonElement>();
            var budget = 16 * 1024 * 1024;
            for (index = 0; index < plan.Count; index++)
            {
                name = plan[index].Name;
                var input = plan[index].Arguments;
                // editor.batch 的引用编号由内层步骤解析，不能提前套用外层编号。
                if (args[0] == "--batch" && name != "editor.batch")
                {
                    int remaining = 4 * 1024 * 1024;
                    input = JsonSerializer.SerializeToElement(Resolve(input, results, ref remaining));
                }
                if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an arguments object.");
                var result = RunCliTool(name, input);
                if (name is "editor.undo" or "editor.redo" &&
                    result.TryGetProperty("confirmation", out var confirmation) && confirmation.GetBoolean() &&
                    (index + 1 >= plan.Count || plan[index + 1].Name is not ("editor.pendingDialog" or "editor.answerDialog")))
                {
                    var dialog = CallEditor("editor.pendingDialog", EmptyArguments);
                    Console.WriteLine(JsonSerializer.Serialize(new { index, name, ok = false, result, dialog,
                        error = "Confirmation required. Use editor.answerDialog in the same session." }, JsonOptions));
                    return 1;
                }
                Console.WriteLine(JsonSerializer.Serialize(new { index, name, ok = true, result }, JsonOptions));
                Console.Out.Flush();
                if (index + 1 == plan.Count) break;
                if ((budget -= result.GetRawText().Length) < 0)
                {
                    index++;
                    name = plan[index].Name;
                    throw new InvalidOperationException("Result budget exceeded. Split the batch.");
                }
                // 不长期持有 MCP 响应里重复的文本内容。
                results.Add(index, result.Clone());
            }
            return 0;
        }
        catch (Exception exception)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { index, name, ok = false, error = exception.Message }, JsonOptions));
            return 1;
        }
    }

    private static JsonElement ReadToolInput(string source)
    {
        var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
        if (source.TrimStart().StartsWith('{') || source.TrimStart().StartsWith('['))
        {
            using var inline = JsonDocument.Parse(source, options);
            return inline.RootElement.Clone();
        }
        using var stream = source == "-" ? Console.OpenStandardInput() :
            File.OpenRead(source.StartsWith('@') ? source[1..] : source);
        using var document = JsonDocument.Parse(stream, options);
        return document.RootElement.Clone();
    }

    private static JsonElement RunCliTool(string name, JsonElement arguments)
    {
        // editor.exec 的异步命令也要等待，否则退出独立会话会中断正在生成的文件。
        if (name == "editor.exec" && arguments.TryGetProperty("commandId", out var id) &&
            id.GetString() is "ui.input" or "video.export" or "video.status" or "video.cancel")
        {
            name = id.GetString()!;
            var payload = JsonNode.Parse(arguments.GetRawText())!.AsObject();
            payload.Remove("commandId");
            arguments = arguments.TryGetProperty("arguments", out var nested) ? nested : JsonSerializer.SerializeToElement(payload);
        }
        if (name == "ui.input")
        {
            // 复用 MCP 批处理的输入序列检查、等待与超时取消。
            var batch = JsonSerializer.SerializeToElement(new { timeoutMs = 300000, steps = new[] { new { commandId = name, arguments } } });
            var step = JsonSerializer.SerializeToElement(RunBatch(batch), JsonOptions).GetProperty("steps")[0];
            if (!step.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(step.GetProperty("error").GetString());
            return step.GetProperty("result");
        }

        var capture = name is "editor.captureWindow" or "editor.captureView" or "editor.exportVideo" or "video.export";
        if ((capture || name is "editor.captureStatus" or "editor.exportStatus" or "editor.cancelExport" or "video.status" or "video.cancel")
            && arguments.TryGetProperty("path", out var path) && !string.IsNullOrWhiteSpace(path.GetString()))
        {
            // 相对磁盘路径以 CLI 调用目录为准，不能把成片写到编辑器的临时日志目录。
            var payload = JsonNode.Parse(arguments.GetRawText())!.AsObject();
            payload["path"] = Path.GetFullPath(path.GetString()!);
            arguments = JsonSerializer.SerializeToElement(payload);
        }

        var response = JsonSerializer.SerializeToElement(CallTool(JsonSerializer.SerializeToElement(new { name, arguments })), JsonOptions);
        if (response.TryGetProperty("isError", out var failed) && failed.GetBoolean())
            throw new InvalidOperationException(response.GetProperty("content")[0].GetProperty("text").GetString());
        // editor.snapshot 返回内嵌 PNG，其余工具使用 MCP 的结构化结果。
        if (!response.TryGetProperty("structuredContent", out var result)) return response;
        return capture ? WaitForCapture(name, arguments, result) : result;
    }
}

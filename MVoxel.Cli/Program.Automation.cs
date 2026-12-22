using System.Text.Json;
using System.Text.Json.Nodes;
using MVoxel.Editor;

namespace MVoxel.Cli;

internal static partial class Program
{
    private static bool _compact;
    private static readonly JsonElement EmptyArguments = JsonSerializer.SerializeToElement(new { });
    private static readonly Lazy<Dictionary<string, JsonElement>> Catalog = new(() =>
        JsonSerializer.SerializeToElement(EditorCommandCatalog.Describe(), JsonOptions)
            .GetProperty("commands").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetString()!));

    private static JsonObject Schema(string type)
    {
        if (type.EndsWith('?'))
            return new JsonObject { ["anyOf"] = new JsonArray(Schema(type[..^1]), new JsonObject { ["type"] = "null" }) };
        if (type.EndsWith(']') && type.LastIndexOf('[') is var i && i > 0)
        {
            var array = new JsonObject { ["type"] = "array", ["items"] = Schema(type[..i]) };
            if (int.TryParse(type[(i + 1)..^1], out var length))
            {
                array["minItems"] = length;
                array["maxItems"] = length;
            }
            return array;
        }
        return type switch
        {
            "color" => new JsonObject { ["anyOf"] = new JsonArray(Schema("number[]"), Schema("string")) },
            "number" or "integer" or "string" or "boolean" or "object" => new JsonObject { ["type"] = type },
            _ => new JsonObject()
        };
    }

    private static IEnumerable<object> EnumerateTools()
    {
        foreach (var tool in ToolDefinitions) yield return tool;
        yield return new { name = "editor.snapshot", description = "Return the current editor window as an inline PNG image, including panels.",
            inputSchema = new { type = "object", properties = new { } } };
        yield return new { name = "editor.batch", description = "Run up to 256 live commands in order. Use {\"$ref\":\"0.id\"} for earlier results. Stops on error by default. Completed steps remain applied. Waits for ui.input.",
            inputSchema = new { type = "object", required = new[] { "steps" }, properties = new {
                steps = new { type = "array", minItems = 1, maxItems = 256, items = new { type = "object",
                    properties = new { commandId = new { type = "string" }, arguments = new { type = "object" } }, required = new[] { "commandId" } } },
                continueOnError = new { type = "boolean" }, summaryOnly = new { type = "boolean" },
                timeoutMs = new { type = "integer", minimum = 100, maximum = 300000 }
            } } };
        foreach (var (name, entry) in Catalog.Value)
        {
            // project.info already describes an offline project. The live variant remains available via editor.exec.
            if (name is "editor.history" or "editor.undo" or "editor.redo" or "voxel.brush" or "project.info") continue;
            if (_compact && !name.StartsWith("ui.input", StringComparison.Ordinal) && name != "ui.inspect") continue;
            var properties = new Dictionary<string, JsonObject>();
            var required = new HashSet<string>();
            foreach (var p in entry.GetProperty("parameters").EnumerateArray())
            {
                var key = p.GetProperty("name").GetString()!;
                var schema = Schema(p.GetProperty("type").GetString()!);
                schema["description"] = p.GetProperty("description").GetString();
                properties[key] = schema;
                if (p.GetProperty("required").GetBoolean()) required.Add(key);
            }
            yield return new { name, description = entry.GetProperty("description").GetString(),
                inputSchema = new { type = "object", properties, required } };
        }
    }

    private static JsonElement ExecuteLive(string commandId, JsonElement arguments) =>
        (JsonElement)CallEditor("editor.exec", JsonSerializer.SerializeToElement(new { commandId, arguments }));

    private static JsonElement Inspect(JsonElement args)
    {
        var options = JsonNode.Parse(args.GetRawText())!.AsObject();
        options.Remove("after");
        var start = ExecuteLive("ui.inspect", JsonSerializer.SerializeToElement(options));
        options["after"] = start.GetProperty("frame").GetInt32();
        var deadline = Environment.TickCount64 + 5000;
        do
        {
            Thread.Sleep(20);
            var result = ExecuteLive("ui.inspect", JsonSerializer.SerializeToElement(options));
            if (!result.GetProperty("pending").GetBoolean()) return result;
        } while (Environment.TickCount64 < deadline);
        throw new TimeoutException("No new UI frame in 5 seconds.");
    }

    private static object Snapshot()
    {
        var folder = Path.Combine(Path.GetDirectoryName(_editorEndpointPath)!, "Cache", "Snapshots");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"mvoxel-{Guid.NewGuid():N}.png");
        var args = JsonSerializer.SerializeToElement(new { path });
        CallEditor("editor.captureWindow", args);
        try
        {
            var deadline = Environment.TickCount64 + 15000;
            do
            {
                Thread.Sleep(50);
                var status = ((JsonElement)CallEditor("editor.captureStatus", args)).GetProperty("status").GetString();
                if (status == "queued") continue;
                if (status != "completed") throw new IOException(status);
                var data = Convert.ToBase64String(File.ReadAllBytes(path));
                return new { content = new[] { new { type = "image", mimeType = "image/png", data } } };
            } while (Environment.TickCount64 < deadline);
            throw new TimeoutException("Window capture timed out.");
        }
        finally { File.Delete(path); }
    }

    // Resolve only a whole {"$ref":"0.id"} object. Literal strings and user-entered text are never interpolated.
    private static JsonNode? Resolve(JsonElement item, Dictionary<int, JsonElement> results, ref int remaining)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            if (item.TryGetProperty("$ref", out var token) && item.EnumerateObject().Count() == 1)
            {
                var fields = token.GetString()!.Split('.');
                if (!int.TryParse(fields[0], out var index) || !results.TryGetValue(index, out var value))
                    throw new ArgumentException($"Unknown result {fields[0]}");
                foreach (var field in fields.Skip(1))
                    value = value.ValueKind == JsonValueKind.Array ? value[int.Parse(field)] : value.GetProperty(field);
                var raw = value.GetRawText();
                if ((remaining -= raw.Length) < 0) throw new ArgumentException("Reference expansion exceeds 4 MiB");
                return JsonNode.Parse(raw);
            }
            var obj = new JsonObject();
            foreach (var p in item.EnumerateObject()) obj.Add(p.Name, Resolve(p.Value, results, ref remaining));
            return obj;
        }
        if (item.ValueKind == JsonValueKind.Array)
        {
            var array = new JsonArray();
            foreach (var element in item.EnumerateArray()) array.Add(Resolve(element, results, ref remaining));
            return array;
        }
        return JsonNode.Parse(item.GetRawText());
    }

    private static object RunBatch(JsonElement args)
    {
        var steps = args.GetProperty("steps");
        if (steps.GetArrayLength() is < 1 or > 256) throw new ArgumentException("steps: 1..256");
        var keepGoing = args.TryGetProperty("continueOnError", out var c) && c.GetBoolean();
        var summary = args.TryGetProperty("summaryOnly", out var s) && s.GetBoolean();
        var timeout = args.TryGetProperty("timeoutMs", out var t) ? t.GetInt32() : 60000;
        if (timeout is < 100 or > 300000) throw new ArgumentException("timeoutMs: 100..300000");
        var plan = steps.EnumerateArray().Select(step =>
        {
            var id = step.GetProperty("commandId").GetString()!;
            var payload = step.TryGetProperty("arguments", out var p) ? p : EmptyArguments;
            if (!Catalog.Value.ContainsKey(id) || payload.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"Invalid live command or arguments: {id}");
            return (id, payload);
        }).ToArray();
        var results = new Dictionary<int, JsonElement>();
        var report = new List<object>();
        var deadline = Environment.TickCount64 + timeout;
        var budget = 16 * 1024 * 1024;
        foreach (var (commandId, payload) in plan)
        {
            int index = report.Count;
            try
            {
                if (Environment.TickCount64 >= deadline) throw new TimeoutException("Batch deadline reached");
                int remaining = 4 * 1024 * 1024;
                var input = JsonSerializer.SerializeToElement(Resolve(payload, results, ref remaining));
                if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected an arguments object");
                var result = commandId == "ui.inspect" ? Inspect(input) : ExecuteLive(commandId, input);
                if (commandId == "ui.input")
                {
                    var sequenceId = result.GetProperty("sequenceId").GetInt64();
                    while (result.GetProperty("running").GetBoolean())
                    {
                        if (Environment.TickCount64 >= deadline)
                        {
                            ExecuteLive("ui.input.cancel", JsonSerializer.SerializeToElement(new { sequenceId }));
                            throw new TimeoutException("Input sequence timed out");
                        }
                        Thread.Sleep(20);
                        result = ExecuteLive("ui.input.status", EmptyArguments);
                        if (result.GetProperty("sequenceId").GetInt64() != sequenceId)
                            throw new InvalidOperationException("Input sequence changed");
                    }
                    if (result.GetProperty("phase").GetString() != "completed")
                        throw new InvalidOperationException(result.GetProperty("reason").GetString() ?? "Input cancelled");
                }
                results[index] = result;
                report.Add(new { index, commandId, ok = true, result = summary ? (JsonElement?)null : result });
                if ((budget -= result.GetRawText().Length) < 0 && index + 1 < plan.Length)
                    return new { ok = false, completed = results.Count, steps = report, error = "Result budget reached. Split the batch." };
            }
            catch (Exception ex)
            {
                report.Add(new { index, commandId, ok = false, error = ex.Message });
                if (!keepGoing || ex is TimeoutException) break;
            }
        }
        return new { ok = results.Count == plan.Length, completed = results.Count, steps = report };
    }
}

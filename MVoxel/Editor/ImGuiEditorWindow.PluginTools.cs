using System.Text.Json;
using MVoxel.Core;
using MVoxel.Project;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private JsonElement InvokePluginCommand(PluginScriptRuntime runtime, string id, JsonElement payload)
    {
        var timeout = TimeSpan.FromSeconds(10);
        if (!runtime.Commands.Any(command => command.Id == id && command.IsVoxelTool))
            return runtime.InvokeCommand(id, payload, timeout);

        if (_selectedSceneObjectId is not { } selected || HasMultipleSelection)
            throw new InvalidOperationException(UiText.Get("请先选择一个体素模型"));
        if (payload.ValueKind != JsonValueKind.Object) throw new ArgumentException("payload: object");

        // 只有用户输入能确定提交、目标与版本，脚本返回值只作为局部格列表。
        var request = new Dictionary<string, object>
        {
            ["id"] = selected.ToString(),
            ["space"] = "local",
            ["limit"] = 12,
            ["commit"] = CellBoolean(payload, "commit")
        };
        if (payload.TryGetProperty("expectedVersion", out var version))
            request["expectedVersion"] = CellInteger(version, "expectedVersion", int.MinValue, int.MaxValue);
        if (payload.TryGetProperty("targetId", out _) && CellString(payload, "targetId") != selected.ToString())
            throw new InvalidOperationException(UiText.Get("请先选择一个体素模型"));

        // 先完整执行脚本，再走体素命令的整批预检和单步撤销。普通命令没有此写入路径。
        request["cells"] = runtime.InvokeCommand(id, payload, timeout);
        return JsonSerializer.SerializeToElement(ExecuteCellCommand("voxel.cells.write",
            JsonSerializer.SerializeToElement(request)));
    }
}

using System.Runtime.InteropServices;
using System.Numerics;
using System.Text.Json;

namespace MVoxel.Editor;

/// <summary>共用编辑器登记表，离线列出工具时无需启动窗口。</summary>
public static class EditorCommandCatalog
{
    public static object Describe() => ImGuiEditorWindow.ListEditorCommands(JsonSerializer.SerializeToElement(new { }));
}

internal sealed partial class ImGuiEditorWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ControlInfo
    {
        public uint Id;
        public float Left, Top, Right, Bottom;
        public int Disabled, Active;
        public fixed byte Window[192];
        public fixed byte Label[320];
    }

    [DllImport("cimgui", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int mvInspect(int request, out int count, out ControlInfo* items);

    [DllImport("cimgui", EntryPoint = "igGetHoveredID", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint HoveredControlId();

    private static unsafe void RequestInputInspection() => mvInspect(1, out _, out _);

    // 每个点击步骤单独持有定位结果，按下与释放共享坐标，不因菜单关闭而重新查找。
    private sealed class InputControl(string label, string? window, string? id)
    {
        public Vector2 Center { get; private set; }
        public uint Id { get; private set; }

        public static InputControl Parse(JsonElement step)
        {
            var label = ReadString(step, "label");
            var window = ReadString(step, "window");
            var id = ReadString(step, "id");
            if (string.IsNullOrWhiteSpace(label)) throw new ArgumentException("label: non-empty string");
            if (step.TryGetProperty("window", out _) && string.IsNullOrWhiteSpace(window))
                throw new ArgumentException("window: non-empty string");
            if (step.TryGetProperty("id", out _) && (id is not { Length: 8 } || !id.All(char.IsAsciiHexDigit)))
                throw new ArgumentException("id: 8 hex digits from ui.inspect");
            return new InputControl(label, window, id);
        }

        public unsafe string? Resolve()
        {
            mvInspect(0, out var count, out var items);
            if (count == 4096) return "controlListTruncated";
            ControlInfo* match = null;
            for (var i = 0; i < count; i++)
            {
                var item = items + i;
                if (id != null && !id.Equals(item->Id.ToString("X8"), StringComparison.OrdinalIgnoreCase)) continue;
                if (Marshal.PtrToStringUTF8((IntPtr)item->Label) != label) continue;
                if (window != null && Marshal.PtrToStringUTF8((IntPtr)item->Window) != window) continue;
                if (match != null) return "controlAmbiguous";
                match = item;
            }
            if (match == null) return "controlNotFound";
            if (match->Disabled != 0) return "controlDisabled";
            Id = match->Id;
            Center = new Vector2((match->Left + match->Right) / 2, (match->Top + match->Bottom) / 2);
            return null;
        }
    }

    private unsafe object InspectControls(JsonElement args)
    {
        var after = ReadInteger(args, "after");
        var frame = mvInspect(after.HasValue ? 0 : 1, out var count, out var items);
        if (!after.HasValue || frame == after) return new { pending = true, frame };
        var query = ReadString(args, "query") ?? "";
        var window = ReadString(args, "window") ?? "";
        var offset = Math.Max(0, ReadInteger(args, "offset") ?? 0);
        var limit = Math.Clamp(ReadInteger(args, "limit") ?? 200, 1, 1000);
        var result = new List<object>();
        var total = 0;
        for (var n = 0; n < count; n++)
        {
            var item = items + n;
            var label = Marshal.PtrToStringUTF8((IntPtr)item->Label)!;
            var panel = Marshal.PtrToStringUTF8((IntPtr)item->Window)!;
            if (!label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                !panel.Contains(window, StringComparison.OrdinalIgnoreCase)) continue;
            if (total++ < offset || result.Count >= limit) continue;
            result.Add(new
            {
                id = item->Id.ToString("X8"), label, window = panel,
                x = (item->Left + item->Right) / 2, y = (item->Top + item->Bottom) / 2,
                bounds = new[] { item->Left, item->Top, item->Right, item->Bottom },
                disabled = item->Disabled != 0, active = item->Active != 0
            });
        }
        return new { pending = false, frame, total, offset, truncated = count == 4096, items = result };
    }
}

using System.Runtime.InteropServices;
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

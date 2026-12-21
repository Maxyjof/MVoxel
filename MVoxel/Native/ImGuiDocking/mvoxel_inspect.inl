// Docked windows in separate tab bars cannot all own keyboard focus.
// Schedule each choice after the host has submitted its tabs.
extern "C" __declspec(dllexport) void mvSelectDockTab(const char* name)
{
    ImGuiWindow* window = ImGui::FindWindowByName(name);
    if (!window || !window->Active || !window->DockNode) return;
    ImGuiDockNode* node = window->DockNode;
    node->SelectedTabId = window->TabId;
    if (node->TabBar) node->TabBar->NextSelectedTabId = window->TabId;
}

// One requested frame only. All access is on the editor UI thread.
namespace MVInspect
{
    struct Item
    {
        ImGuiID id;
        float left, top, right, bottom;
        int disabled, active;
        char window[192], label[320];
    };
    struct Name { ImGuiID id; char text[320]; };
    static Name names[256];
    static Item items[4096];
    static bool pending, recording;
    static int generation, count;

    static void NewFrame()
    {
        recording = pending;
        pending = false;
        if (!recording) return;
        count = 0;
        memset(names, 0, sizeof(names));
        generation = generation == INT_MAX ? 1 : generation + 1;
    }

    static void Label(ImGuiID id, const char* str, const char* end)
    {
        Name& name = names[id % IM_ARRAYSIZE(names)];
        name.id = id;
        const size_t size = end ? (size_t)(end - str) : strlen(str);
        const size_t bytes = ImMin(size, sizeof(name.text) - 1);
        memcpy(name.text, str, bytes);
        name.text[bytes] = 0;
    }

    static void Add(ImGuiContext& g, ImGuiWindow* window, ImGuiID id, ImRect rect)
    {
        if (count >= IM_ARRAYSIZE(items)) return;
        rect.ClipWith(window->ClipRect);
        if (rect.GetWidth() <= 0 || rect.GetHeight() <= 0) return;
        Item& item = items[count++];
        item.id = id;
        item.left = rect.Min.x;
        item.top = rect.Min.y;
        item.right = rect.Max.x;
        item.bottom = rect.Max.y;
        item.disabled = (g.LastItemData.ItemFlags & ImGuiItemFlags_Disabled) != 0;
        item.active = id == g.ActiveId;
        ImStrncpy(item.window, window->Name, sizeof(item.window));
        const Name& name = names[id % IM_ARRAYSIZE(names)];
        ImStrncpy(item.label, name.id == id ? name.text : "", sizeof(item.label));
    }
}

extern "C" __declspec(dllexport) int mvInspect(int request, int* count, const MVInspect::Item** items)
{
    if (request) MVInspect::pending = true;
    *count = MVInspect::count;
    *items = MVInspect::items;
    return MVInspect::generation;
}

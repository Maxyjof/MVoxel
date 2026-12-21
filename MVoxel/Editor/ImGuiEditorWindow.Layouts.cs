using ImGuiNET;
using System.Runtime.InteropServices;
using MVoxel.Core;
using Vector2 = System.Numerics.Vector2;

namespace MVoxel.Editor;

/// <summary>
/// 布局预设与自定义布局管理：保存当前停靠布局、覆盖、删除、导入导出布局文件。
/// 布局文件使用 ImGui 的 ini 格式，保存在编辑器配置目录的 Layouts 下。
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    private string LayoutDirectory => Path.Combine(AppPaths.ConfigDirectory, "Layouts");
    private string LayoutSelectionPath => Path.Combine(LayoutDirectory, "current.txt");

    private string? _activeLayoutFile;
    private string _activeLayoutName = string.Empty;
    private bool _layoutNameDialogOpen;
    private string _layoutNameInput = string.Empty;

    private string LayoutFileName(string name) =>
        Path.Combine(LayoutDirectory, SanitizeLayoutName(name) + ".layout.ini");

    private static string SanitizeLayoutName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Trim());
        foreach (var character in invalid) builder.Replace(character, '_');
        return builder.Length == 0 ? UiText.Get("布局") : builder.ToString();
    }

    /// <summary>从配置目录读取上次选中的自定义布局名；布局本身由自动保存的 ini 恢复</summary>
    private void LoadLayoutSelection()
    {
        try
        {
            if (!File.Exists(LayoutSelectionPath)) return;
            var name = File.ReadAllText(LayoutSelectionPath).Trim();
            if (name.Length == 0) return;
            if (name.StartsWith("@builtin:", StringComparison.Ordinal))
            {
                if (Enum.TryParse<LayoutPreset>(name[9..], out var preset) && Enum.IsDefined(preset) && preset != LayoutPreset.Custom)
                {
                    _layoutPreset = preset;
                    // 启动恢复布局只恢复停靠结构，诊断窗口仍需由用户主动打开
                    ApplyPresetPanels(preset, openDiagnostics: false);
                }
                return;
            }
            var path = LayoutFileName(name);
            if (!File.Exists(path)) return;
            _activeLayoutName = name;
            _activeLayoutFile = path;
            _layoutPreset = LayoutPreset.Custom;
            RestoreLayoutPanels(File.ReadAllText(path), startup: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void SaveLayoutSelection(string? name)
    {
        try
        {
            Directory.CreateDirectory(LayoutDirectory);
            AtomicFile.WriteText(LayoutSelectionPath, name ?? string.Empty);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus(UiText.Format($"布局选择无法保存：{exception.Message}"));
        }
    }

    private IReadOnlyList<(string Name, string Path)> GetCustomLayouts()
    {
        try
        {
            if (!Directory.Exists(LayoutDirectory)) return Array.Empty<(string, string)>();
            return Directory.EnumerateFiles(LayoutDirectory, "*.layout.ini")
                .Select(path => (Path: path, Name: Path.GetFileName(path)[..^".layout.ini".Length]))
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(item => (item.Name, item.Path))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<(string, string)>();
        }
    }

    /// <summary>
    /// 在 ImGui 帧外应用排队的布局 ini。加载 ini 会清空并重建整个 DockContext，
    /// 若放在新帧开始之后执行，本帧已提交的窗口会失去停靠节点而全部变成浮动窗口。
    /// 调用点在上一帧 Render 之后、下一帧 NewFrame 之前。
    /// </summary>
    private void ApplyPendingDockLayout()
    {
        if (_pendingDockLayoutIni is not { } ini) return;
        _pendingDockLayoutIni = null;
        _resetDockLayoutRequested = false;
        ImGui.LoadIniSettingsFromMemory(LocalizeLayout(ini));
        _workspaceFrames = 0;
        _applyPreset = _layoutPreset != LayoutPreset.Custom;
        if (_layoutPreset != LayoutPreset.Custom) FocusLayout(_layoutPreset);
    }

    [DllImport("cimgui", CallingConvention = CallingConvention.Cdecl)]
    private static extern void mvSelectDockTab([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    private int _workspaceFrames;

    private void SelectWorkspaceTabs()
    {
        if (_layoutPreset == LayoutPreset.Custom) _workspaceFrames = 0;
        if (_workspaceFrames <= 0 || _resetDockLayoutRequested) return;
        --_workspaceFrames;
        var preset = _layoutPreset;
        mvSelectDockTab(UiText.Get(preset is LayoutPreset.Lighting or LayoutPreset.Rendering
            ? "渲染##渲染窗口" : "场景##场景窗口"));
        if (preset == LayoutPreset.Focus) return;
        mvSelectDockTab(UiText.Get(preset == LayoutPreset.Painting ? "调色盘##建模工具窗口" : "层级##层级面板"));
        mvSelectDockTab(UiText.Get(preset switch
        {
            LayoutPreset.Modeling => "调色盘##建模工具窗口",
            LayoutPreset.Lighting => "环境配置##EnvironmentWindow",
            LayoutPreset.Rendering => "渲染配置##渲染配置窗口",
            LayoutPreset.Generator => "生成器##生成器面板",
            LayoutPreset.Analysis => "性能分析器",
            _ => "检查器##检查器窗口"
        }));
        mvSelectDockTab(UiText.Get(preset switch
        {
            LayoutPreset.Animation => "动画##AnimationWindow",
            LayoutPreset.Timeline => "时间轴##TimelineWindow",
            LayoutPreset.Analysis => "体素度量",
            _ => "项目资产##资源浏览器"
        }));
    }

    private void FocusLayout(LayoutPreset preset)
    {
        // 刚打开的窗口会在下一帧加入标签栏，等新增标签完成后再确认一次。
        _workspaceFrames = 2;
        _requestedCenterTab = preset is LayoutPreset.Rendering or LayoutPreset.Lighting ? 1 : 0;
        _requestedInspectorTab = preset switch
        {
            LayoutPreset.Rendering => 1,
            LayoutPreset.Modeling or LayoutPreset.Lighting or LayoutPreset.Generator or LayoutPreset.Analysis => null,
            _ => 0
        };
        _focusEnvironmentWindow = preset == LayoutPreset.Lighting;
        _focusModelingTools = preset is LayoutPreset.Modeling or LayoutPreset.Painting;
    }

    // 以 1440×840 为比例基准。停靠树、浮动面板默认尺寸和两个布局入口共用这张表。
    private sealed record Workspace(LayoutPreset Id, string Title, int Left, int Right, int Bottom);
    private static readonly Workspace[] Workspaces =
    [
        new(LayoutPreset.Default, "默认布局", 300, 360, 225),
        new(LayoutPreset.Modeling, "建模布局", 320, 360, 250),
        new(LayoutPreset.Painting, "配色布局", 320, 340, 180),
        new(LayoutPreset.Animation, "动画布局", 250, 340, 345),
        new(LayoutPreset.Timeline, "时间轴布局", 235, 305, 365),
        new(LayoutPreset.Lighting, "布光布局", 280, 420, 210),
        new(LayoutPreset.Rendering, "渲染布局", 270, 400, 300),
        new(LayoutPreset.Assets, "资产布局", 270, 320, 380),
        new(LayoutPreset.Generator, "生成器布局", 250, 440, 260),
        new(LayoutPreset.Analysis, "分析布局", 260, 400, 310),
        new(LayoutPreset.Focus, "专注布局", 260, 320, 200)
    ];

    private static Workspace WorkspaceFor(LayoutPreset preset) =>
        Array.Find(Workspaces, w => w.Id == preset) ?? Workspaces[0];

    private static string GetPresetDockLayout(LayoutPreset preset)
    {
        var (_, _, left, right, bottom) = WorkspaceFor(preset);
        var top = 840 - bottom;
        var palette = preset == LayoutPreset.Painting ? "3003,1" : "3006,1";
        var layout = $$"""
[Docking][Data]
DockSpace ID=0x6A3C3001 Pos=0,24 Size=1440,840 Split=Y
  DockNode ID=0x6A3C3002 Parent=0x6A3C3001 SizeRef=1440,{{top}} Split=X
    DockNode ID=0x6A3C3003 Parent=0x6A3C3002 SizeRef={{left}},{{top}}
    DockNode ID=0x6A3C3004 Parent=0x6A3C3002 SizeRef={{1440-left}},{{top}} Split=X
      DockNode ID=0x6A3C3005 Parent=0x6A3C3004 SizeRef={{1440-left-right}},{{top}} CentralNode=1
      DockNode ID=0x6A3C3006 Parent=0x6A3C3004 SizeRef={{right}},{{top}}
  DockNode ID=0x6A3C3007 Parent=0x6A3C3001 SizeRef=1440,{{bottom}}
[Window][层级##层级面板]
DockId=0x6A3C3003,0
[Window][场景##场景窗口]
DockId=0x6A3C3005,0
[Window][渲染##渲染窗口]
DockId=0x6A3C3005,1
[Window][检查器##检查器窗口]
DockId=0x6A3C3006,0
[Window][调色盘##建模工具窗口]
DockId=0x6A3C{{palette}}
[Window][渲染配置##渲染配置窗口]
DockId=0x6A3C3006,2
[Window][项目资产##资源浏览器]
DockId=0x6A3C3007,0
[Window][动画##AnimationWindow]
DockId=0x6A3C3007,1
[Window][时间轴##TimelineWindow]
DockId=0x6A3C3007,2
[Window][环境配置##EnvironmentWindow]
DockId=0x6A3C3006,3
[Window][探针体积##ProbeVolumeWindow]
DockId=0x6A3C3003,2
[Window][生成器##生成器面板]
DockId=0x6A3C3006,4
[Window][体素度量]
DockId=0x6A3C3007,3
[Window][性能分析器]
DockId=0x6A3C3006,5

""";
        return LocalizeLayout(layout);
    }

    // Translate only known panel headers when opening a layout saved in the other language.
    private static string LocalizeLayout(string ini)
    {
        string[] panels = ["层级##层级面板", "场景##场景窗口", "渲染##渲染窗口", "检查器##检查器窗口",
            "调色盘##建模工具窗口", "渲染配置##渲染配置窗口", "项目资产##资源浏览器", "生成器##生成器面板",
            "体素度量", "性能分析器", "动画##AnimationWindow", "时间轴##TimelineWindow",
            "环境配置##EnvironmentWindow", "探针体积##ProbeVolumeWindow"];
        foreach (var panel in panels)
        {
            var english = UiText.Translate(panel);
            var from = UiText.English ? panel : english;
            var to = UiText.English ? english : panel;
            ini = ini.Replace($"[Window][{from}]", $"[Window][{to}]", StringComparison.Ordinal);
        }
        return ini;
    }

    private object ControlWorkspace(System.Text.Json.JsonElement args)
    {
        RequireAutomationArguments(args, "ui.layout", "preset", "custom", "saveAs", "commandId");
        var keys = new[] { "preset", "custom", "saveAs" }.Where(key => args.TryGetProperty(key, out _)).ToArray();
        if (keys.Length > 1) throw new ArgumentException("Choose one of preset, custom, saveAs");
        if (keys.Length == 1)
        {
            EnsureCellCommitReady();
            if (_resetDockLayoutRequested || _timelineCloseConfirmation || (keys[0] == "saveAs" && _workspaceFrames > 0)) throw new InvalidOperationException("Layout change pending");
            var value = ReadString(args, keys[0]);
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException(keys[0]);
            if (keys[0] == "preset")
            {
                var workspace = Array.Find(Workspaces, w => w.Id.ToString().Equals(value, StringComparison.OrdinalIgnoreCase));
                SelectLayout(workspace?.Id ?? throw new ArgumentException("Unknown layout preset"));
            }
            else if (keys[0] == "custom")
            {
                var layout = GetCustomLayouts().FirstOrDefault(x => x.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
                if (layout.Path is null) throw new ArgumentException("Unknown custom layout");
                ApplyCustomLayout(layout.Path, layout.Name);
                if (!_resetDockLayoutRequested) throw new InvalidOperationException(_statusText);
            }
            else
            {
                if (value.Length > 64 || value != SanitizeLayoutName(value) || value.Contains("##"))
                    throw new ArgumentException("Invalid layout name");
                var path = LayoutFileName(value);
                if (File.Exists(path)) throw new IOException("Layout already exists");
                SaveCurrentLayoutTo(path, value);
                if (_activeLayoutFile != path) throw new IOException(_statusText);
            }
        }
        return new
        {
            active = _layoutPreset.ToString(), custom = _activeLayoutFile is null ? null : _activeLayoutName,
            pending = _resetDockLayoutRequested || _workspaceFrames > 0,
            presets = Workspaces.Select(w => new { id = w.Id.ToString(), title = UiText.Get(w.Title) }).ToArray(),
            saved = GetCustomLayouts().Select(x => x.Name).ToArray(),
            panels = new { hierarchy = _showHierarchy, inspector = _showInspector, palette = _showModelingTools,
                assets = _showProjectAssets, animation = _showAnimationWindow, timeline = _showTimelineWindow,
                environment = _showEnvironmentWindow, probes = _showProbeVolumeWindow, renderConfig = _showRenderConfig }
        };
    }

    private void DrawLayoutMenu()
    {
        if (!ImGui.BeginMenu(UiText.Get("布局"))) return;
        foreach (var workspace in Workspaces)
            if (ImGui.MenuItem(UiText.Get(workspace.Title), null, _layoutPreset == workspace.Id))
                SelectLayout(workspace.Id);

        var layouts = GetCustomLayouts();
        if (layouts.Count > 0)
        {
            ImGui.Separator();
            foreach (var (name, path) in layouts)
            {
                if (ImGui.MenuItem(name, null, string.Equals(_activeLayoutFile, path, StringComparison.OrdinalIgnoreCase)))
                    ApplyCustomLayout(path, name);
            }
        }

        ImGui.Separator();
        if (ImGui.MenuItem(UiText.Get("保存当前布局为")))
        {
            _layoutNameInput = UiText.Format($"自定义布局 {layouts.Count + 1}");
            _layoutNameDialogOpen = true;
        }

        if (!string.IsNullOrEmpty(_activeLayoutFile))
        {
            if (ImGui.MenuItem(UiText.Get("覆盖当前布局"))) SaveCurrentLayoutTo(_activeLayoutFile);
            if (ImGui.MenuItem(UiText.Get("删除当前布局")))
            {
                DeleteActiveLayout();
                ImGui.EndMenu();
                return;
            }
        }

        if (ImGui.MenuItem(UiText.Get("导入布局"))) ImportLayout();
        if (ImGui.MenuItem(UiText.Get("导出当前布局"))) ExportLayout();
        if (ImGui.MenuItem(UiText.Get("重置当前布局"))) ResetCurrentLayout();
        ImGui.Separator();
        if (ImGui.MenuItem(_editPanelLayout ? UiText.Get("完成面板布局编辑") : UiText.Get("编辑面板布局")))
        {
            _editPanelLayout = !_editPanelLayout;
            SetStatus(_editPanelLayout ? UiText.Get("面板布局编辑已开启：可拖拽标题栏进行停靠") : UiText.Get("面板布局编辑已完成"));
        }

        ImGui.EndMenu();
    }

    private void DrawLayoutNameDialog()
    {
        if (!_layoutNameDialogOpen) return;
        var display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowPos(display / 2F, ImGuiCond.Appearing, new Vector2(0.5F, 0.5F));
        ImGui.SetNextWindowSize(new Vector2(380F, 0F), ImGuiCond.Appearing);
        var open = true;
        if (ImGui.Begin(UiText.Get("保存布局"), ref open, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextWrapped(UiText.Get("把当前窗口停靠、位置和尺寸保存为自定义布局。"));
            ImGui.SetNextItemWidth(-1F);
            ImGui.InputTextWithHint("##布局名称", UiText.Get("布局名称"), ref _layoutNameInput, 64, ImGuiInputTextFlags.AutoSelectAll);
            if (UiScale.Button(UiText.Get("保存"), 120F, 0F))
            {
                var name = SanitizeLayoutName(_layoutNameInput);
                var path = LayoutFileName(name);
                if (File.Exists(path))
                {
                    SetStatus(UiText.Format($"布局“{name}”已存在，请换一个名称或使用覆盖"));
                }
                else
                {
                    SaveCurrentLayoutTo(path, name);
                    _layoutNameDialogOpen = false;
                }
            }

            ImGui.SameLine();
            if (UiScale.Button(UiText.Get("取消"), 100F, 0F)) _layoutNameDialogOpen = false;
        }

        ImGui.End();
        if (!open) _layoutNameDialogOpen = false;
    }

    private void SaveCurrentLayoutTo(string path, string? name = null)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.WriteText(path, CaptureLayout());
            _activeLayoutFile = path;
            _activeLayoutName = name ?? Path.GetFileName(path)[..^".layout.ini".Length];
            _layoutPreset = LayoutPreset.Custom;
            SaveLayoutSelection(_activeLayoutName);
            SetStatus(UiText.Format($"布局已保存：{_activeLayoutName}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus(UiText.Format($"布局保存失败：{exception.Message}"));
        }
    }

    private void ApplyCustomLayout(string path, string name)
    {
        try
        {
            var contents = File.ReadAllText(path);
            ValidateLayout(contents);
            _pendingDockLayoutIni = MigrateLayoutWindowNames(contents);
            _layoutPreset = LayoutPreset.Custom;
            _resetDockLayoutRequested = true;
            RestoreLayoutPanels(contents);
            _activeLayoutFile = path;
            _activeLayoutName = name;
            SaveLayoutSelection(name);
            SetStatus(UiText.Format($"已应用布局：{name}"));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SetStatus(UiText.Format($"布局读取失败：{exception.Message}"));
        }
    }

    private static string MigrateLayoutWindowNames(string contents)
    {
        // 历史布局可能把单标签栏保存为隐藏；只恢复标签栏，不重置用户的停靠位置。
        contents = System.Text.RegularExpressions.Regex.Replace(contents,
            @"(?m)^([ \t]*DockNode\b[^\r\n]*?)[ \t]+HiddenTabBar=1(?=[ \t\r\n]|$)", "$1");
        contents = contents.Replace("[Window][颜色与笔刷##建模工具窗口]", "[Window][调色盘##建模工具窗口]", StringComparison.Ordinal);
        const string toolHeader = "[Window][工具##建模工具箱]";
        var sections = System.Text.RegularExpressions.Regex.Matches(contents,
            @"(?ms)^\[Window\]\[(?<name>[^\r\n]*)\]\r?\n.*?(?=^\[|\z)");
        var toolbar = sections.Cast<System.Text.RegularExpressions.Match>()
            .FirstOrDefault(section => section.Value.StartsWith(toolHeader, StringComparison.Ordinal));
        var toolbarOwnsNode = toolbar is not null && toolbar.Value.Contains("DockId=0x6A3C3008", StringComparison.OrdinalIgnoreCase) &&
            sections.Cast<System.Text.RegularExpressions.Match>().Count(section =>
                section.Value.Contains("DockId=0x6A3C3008", StringComparison.OrdinalIgnoreCase)) == 1;
        if (toolbar is not null) contents = contents.Remove(toolbar.Index, toolbar.Length);
        if (!toolbarOwnsNode) return contents;

        var parent = @"(?m)^(?<node>\s*DockNode ID=0x6A3C3003 Parent=0x6A3C3002 SizeRef=\d+,\d+) Split=Y\s*$";
        var children = @"(?m)^\s*DockNode ID=0x6A3C300[89] Parent=0x6A3C3003[^\r\n]*\r?\n";
        if (!System.Text.RegularExpressions.Regex.IsMatch(contents, parent) ||
            System.Text.RegularExpressions.Regex.Matches(contents, children).Count != 2) return contents;
        contents = System.Text.RegularExpressions.Regex.Replace(contents, parent, "${node}");
        contents = System.Text.RegularExpressions.Regex.Replace(contents, children, "");
        return contents.Replace("DockId=0x6A3C3009,", "DockId=0x6A3C3003,", StringComparison.OrdinalIgnoreCase);
    }

    private string CaptureLayout()
    {
        var panels = string.Concat(_showHierarchy ? "1" : "0", _showModelingTools ? "1" : "0",
            _showInspector ? "1" : "0", _showProjectAssets ? "1" : "0", _showGeneratorPanel ? "1" : "0",
            _showRenderConfig ? "1" : "0", _showSceneWindow ? "1" : "0", _showRenderWindow ? "1" : "0",
            _showAnimationWindow ? "1" : "0", _showTimelineWindow ? "1" : "0", _showEnvironmentWindow ? "1" : "0",
            _showProbeVolumeWindow ? "1" : "0", _showVoxelMeasurements ? "1" : "0", _showPerformanceAnalyzer ? "1" : "0");
        return $";MVoxelPanels={panels}\n" + ImGui.SaveIniSettingsToMemory();
    }

    private void RestoreLayoutPanels(string contents, bool startup = false)
    {
        const string marker = ";MVoxelPanels=";
        var line = contents.Split('\n').FirstOrDefault(value => value.StartsWith(marker, StringComparison.Ordinal));
        if (line is null) return;
        var panels = line[marker.Length..].Trim();
        if (panels.Length is not (5 or 6 or 14) || panels.Any(value => value is not ('0' or '1'))) return;
        _showHierarchy = panels[0] == '1';
        _showModelingTools = panels[1] == '1';
        _showInspector = panels[2] == '1';
        _showProjectAssets = panels[3] == '1';
        _showGeneratorPanel = panels[4] == '1';
        _showPaletteWindow = _showModelingTools;
        _showRenderConfig = panels.Length >= 6 && panels[5] == '1';
        if (panels.Length < 14) return;
        _showSceneWindow = panels[6] == '1';
        _showRenderWindow = panels[7] == '1';
        if (!_showSceneWindow && !_showRenderWindow) _showSceneWindow = true;
        SetWorkspaceAnimation(panels[8] == '1', panels[9] == '1');
        _showEnvironmentWindow = panels[10] == '1';
        _showProbeVolumeWindow = panels[11] == '1';
        _showVoxelMeasurements = !startup && panels[12] == '1';
        _showPerformanceAnalyzer = !startup && panels[13] == '1';
    }

    private void SetWorkspaceAnimation(bool animation, bool timeline)
    {
        if (_showAnimationWindow && !animation) StopAnimationPreview();
        _showAnimationWindow = animation;
        // 切换布局不会丢弃尚未保存的时间轴或遮住确认框。
        _showTimelineWindow = timeline || _timelineCloseConfirmation || (_showTimelineWindow && TimelineIsDirty);
        if (!_showTimelineWindow) _timelineWeatherPlaying = false;
    }

    // ImGui 保存时会用多个空格对齐 DockSpace 与 ID。
    private static bool HasWorkspaceDock(string contents) =>
        System.Text.RegularExpressions.Regex.IsMatch(contents, @"(?m)^[ \t]*DockSpace[ \t]+ID=0x6A3C3001\b");

    private static void ValidateLayout(string contents)
    {
        if (contents.Length > 4_000_000 || !contents.Contains("[Docking][Data]", StringComparison.Ordinal) ||
            !HasWorkspaceDock(contents))
            throw new InvalidDataException(UiText.Get("布局文件无效或不属于 MVoxel"));
    }

    private void DeleteActiveLayout()
    {
        if (string.IsNullOrEmpty(_activeLayoutFile)) return;
        try
        {
            var name = _activeLayoutName;
            MVoxel.Core.FileEditHistory.Delete(_activeLayoutFile);
            _activeLayoutFile = null;
            _activeLayoutName = string.Empty;
            SaveLayoutSelection(null);
            SelectLayout(LayoutPreset.Default);
            SetStatus(UiText.Format($"已删除布局：{name}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus(UiText.Format($"布局删除失败：{exception.Message}"));
        }
    }

    private void ImportLayout()
    {
        var source = NativeDialogs.PickFile(UiText.Get("导入 MVoxel 布局"), UiText.Get("布局文件\0*.ini;*.layout.ini\0全部文件\0*.*\0"));
        if (string.IsNullOrWhiteSpace(source)) return;
        try
        {
            Directory.CreateDirectory(LayoutDirectory);
            var baseName = SanitizeLayoutName(Path.GetFileNameWithoutExtension(source));
            if (baseName.EndsWith(".layout", StringComparison.OrdinalIgnoreCase))
                baseName = baseName[..^".layout".Length];
            var name = baseName;
            var path = LayoutFileName(name);
            for (var suffix = 2; File.Exists(path); suffix++)
            {
                name = $"{baseName} {suffix}";
                path = LayoutFileName(name);
            }

            var contents = File.ReadAllText(source);
            ValidateLayout(contents);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false))) writer.Write(contents);
            ApplyCustomLayout(path, name);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus(UiText.Format($"布局导入失败：{exception.Message}"));
        }
    }

    private void ExportLayout()
    {
        var suggested = string.IsNullOrWhiteSpace(_activeLayoutName) ? UiText.Get("MVoxel 布局") : _activeLayoutName;
        var target = NativeDialogs.SaveFile(UiText.Get("导出 MVoxel 布局"), UiText.Get("布局文件\0*.ini\0全部文件\0*.*\0"),
            "ini", suggested + ".ini");
        if (string.IsNullOrWhiteSpace(target)) return;
        try
        {
            AtomicFile.WriteText(target, CaptureLayout());
            SetStatus(UiText.Format($"布局已导出：{target}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus(UiText.Format($"布局导出失败：{exception.Message}"));
        }
    }

    private void ResetCurrentLayout()
    {
        if (!string.IsNullOrEmpty(_activeLayoutFile))
            ApplyCustomLayout(_activeLayoutFile, _activeLayoutName);
        else
            SelectLayout(_layoutPreset);
    }
}

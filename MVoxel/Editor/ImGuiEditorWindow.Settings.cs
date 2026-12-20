using ImGuiNET;
using MVoxel.Editor.Settings;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Voxels;
using System.Text.Json;
using Vector2 = System.Numerics.Vector2;
using Vector4 = System.Numerics.Vector4;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private EditorSettingsDocument _editorSettings = EditorSettingsDocument.CreateDefault();
    private ProjectSettingsDocument _projectSettings = ProjectSettingsDocument.CreateDefault();
    private bool _showSettingsWindow;
    private bool _editorSettingsTabOpen;
    private bool _projectSettingsTabOpen;
    private int _settingsScope;
    private bool _settingsScopeSelectionPending;
    private string? _requestedSettingsSubTab;
    private int _editorSettingsCategory;
    private int _projectSettingsCategory;
    private int _selectedShortcutScheme;
    private string _shortcutNotice = string.Empty;
    private string _newShortcutSchemeName = string.Empty;
    private string _renameShortcutScheme = string.Empty;
    private string _shortcutSearch = string.Empty;
    private string _selectedProjectPalettePath = EditorPalettes.ProjectPaletteRelativePath;
    private string _newProjectPaletteName = UiText.Get("新调色盘");
    private string _newRenderPresetName = UiText.Get("自定义画面");
    private string _lastEditorSettingsSnapshot = string.Empty;
    private string _lastProjectSettingsSnapshot = string.Empty;
    private bool _configurationAutoSavePending;
    private long _configurationAutoSaveDeadlineMs;

    /// <summary>
    /// 获取当前场景实际使用的画面配置
    /// </summary>
    /// <returns>项目配置优先，未打开项目时返回编辑器默认配置</returns>
    private RenderSettings CurrentSceneRenderSettings =>
        _project is null ? _editorSettings.SceneRenderSettings : _projectSettings.SceneRenderSettings;

    private void LoadEditorSettings()
    {
        _editorSettings = SettingsStore.LoadEditor();
        ApplyEditorSettingsToUi();
        _lastEditorSettingsSnapshot = SettingsStore.Snapshot(_editorSettings);
        _selectedShortcutScheme = Math.Clamp(
            _editorSettings.ShortcutSchemes.FindIndex(scheme => string.Equals(
                scheme.Name, _editorSettings.ActiveShortcutScheme, StringComparison.OrdinalIgnoreCase)),
            0, Math.Max(0, _editorSettings.ShortcutSchemes.Count - 1));
    }

    private void SaveEditorSettings()
    {
        try
        {
            SettingsStore.SaveEditor(_editorSettings);
        }
        catch (IOException)
        {
            // 设置写入失败不阻断正在编辑的场景，启动时使用默认值
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void LoadProjectSettings(ProjectHandle project)
    {
        _projectSettings = SettingsStore.LoadProject(project);
        _selectedProjectPalettePath = EditorPalettes.NormalizeProjectPalettePath(_projectSettings.ActivePalettePath);
        ApplyProjectSettingsToUi();
        _lastProjectSettingsSnapshot = SettingsStore.Snapshot(_projectSettings);
    }

    private void ApplyProjectSettingsToUi()
    {
        _showGrid = _projectSettings.ShowGrid;
        _showVoxelOutlines = _projectSettings.ShowVoxelOutlines;
        _renderSettings = _projectSettings.RenderSettings;
        _sceneMoveSpeed = _projectSettings.SceneMoveSpeed;
        _sceneNearClip = _projectSettings.SceneNearClip;
        _sceneFarClip = _projectSettings.SceneFarClip;
        _sceneFieldOfView = _projectSettings.SceneFieldOfView;
        SyncSettingsToggles();
    }

    /// <summary>
    /// 将编辑器级场景设置应用到未打开项目时的运行状态
    /// </summary>
    private void ApplyEditorSettingsToUi()
    {
        _showGrid = _editorSettings.ShowSceneGrid;
        _showVoxelOutlines = _editorSettings.ShowVoxelOutlines;
        _sceneMoveSpeed = _editorSettings.SceneMoveSpeed;
        _sceneNearClip = _editorSettings.SceneNearClip;
        _sceneFarClip = _editorSettings.SceneFarClip;
        _sceneFieldOfView = _editorSettings.SceneFieldOfView;
        _renderSettings = _editorSettings.RenderViewSettings;
    }

    private void CaptureProjectSettingsFromUi()
    {
        _projectSettings.ShowGrid = _showGrid;
        _projectSettings.ShowVoxelOutlines = _showVoxelOutlines;
        _projectSettings.SceneMoveSpeed = _sceneMoveSpeed;
        _projectSettings.SceneNearClip = _sceneNearClip;
        _projectSettings.SceneFarClip = _sceneFarClip;
        _projectSettings.SceneFieldOfView = _sceneFieldOfView;
        _projectSettings.RenderSettings = _renderSettings;
        _projectSettings.Normalize();
    }

    private void SaveProjectSettings()
    {
        if (_project is null) return;
        CaptureProjectSettingsFromUi();
        try
        {
            SettingsStore.SaveProject(_project, _projectSettings);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 配置编辑采用变更即自动保存，不依赖设置窗口中的手动保存按钮。
    /// 使用很短的防抖时间，避免拖动滑条时每一帧都写磁盘。
    /// </summary>
    private void TrackConfigurationChanges()
    {
        if (_project is null)
        {
            _editorSettings.ShowSceneGrid = _showGrid;
            _editorSettings.ShowVoxelOutlines = _showVoxelOutlines;
            _editorSettings.SceneMoveSpeed = _sceneMoveSpeed;
            _editorSettings.SceneNearClip = _sceneNearClip;
            _editorSettings.SceneFarClip = _sceneFarClip;
            _editorSettings.SceneFieldOfView = _sceneFieldOfView;
            _editorSettings.RenderViewSettings = _renderSettings;
            _editorSettings.Normalize();
            _lastProjectSettingsSnapshot = string.Empty;
        }
        else
        {
            CaptureProjectSettingsFromUi();
            var projectSnapshot = SettingsStore.Snapshot(_projectSettings);
            if (_lastProjectSettingsSnapshot.Length > 0 &&
                !string.Equals(projectSnapshot, _lastProjectSettingsSnapshot, StringComparison.Ordinal))
            {
                QueueConfigurationAutoSave();
            }

            _lastProjectSettingsSnapshot = projectSnapshot;
        }

        var editorSnapshot = SettingsStore.Snapshot(_editorSettings);
        if (_lastEditorSettingsSnapshot.Length > 0 &&
            !string.Equals(editorSnapshot, _lastEditorSettingsSnapshot, StringComparison.Ordinal))
        {
            QueueConfigurationAutoSave();
        }

        _lastEditorSettingsSnapshot = editorSnapshot;
    }

    private void QueueConfigurationAutoSave()
    {
        _configurationAutoSavePending = true;
        _configurationAutoSaveDeadlineMs = Environment.TickCount64 + 250L;
    }

    private void ProcessConfigurationAutoSave()
    {
        if (!_configurationAutoSavePending ||
            Environment.TickCount64 < _configurationAutoSaveDeadlineMs)
            return;

        _configurationAutoSavePending = false;
        SaveEditorSettings();
        if (_project is not null) SaveProjectSettings();
    }

    private static string RenderPresetKey(ProjectHandle project, string path)
    {
        var relative = Path.GetRelativePath(project.AssetsPath, path).Replace('\\', '/');
        var withoutExtension = relative[..^Path.GetExtension(relative).Length];
        return withoutExtension.StartsWith("RenderPresets/", StringComparison.OrdinalIgnoreCase) &&
               !withoutExtension["RenderPresets/".Length..].Contains('/')
            ? withoutExtension["RenderPresets/".Length..] : withoutExtension;
    }

    private IReadOnlyList<string> GetProjectRenderPresetNames()
    {
        var names = new List<string> { "默认" };
        if (_project is null)
            return names;

        try
        {
            var directory = _project.AssetsPath;
            if (Directory.Exists(directory))
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
                             .Where(path => string.Equals(Path.GetExtension(path), ".mvrenderpreset", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(Path.GetExtension(path), ".mvrender", StringComparison.OrdinalIgnoreCase))
                             .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    var name = RenderPresetKey(_project, path);
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                        names.Add(name);
                }
            }
        }
        catch (IOException)
        {
            // 资产目录暂时不可读时仍保留“默认”，避免设置面板失效。
        }
        catch (UnauthorizedAccessException)
        {
        }

        if (!names.Contains(_projectSettings.DefaultRenderPreset, StringComparer.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(_projectSettings.DefaultRenderPreset))
            names.Add(_projectSettings.DefaultRenderPreset);

        return names;
    }

    private void ApplyProjectRenderPreset(string name)
    {
        if (_project is null)
            return;

        try
        {
            RenderSettings settings;
            if (string.Equals(name, "默认", StringComparison.OrdinalIgnoreCase))
            {
                settings = new RenderSettings();
            }
            else
            {
                var directory = _project.AssetsPath;
                var path = Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true })
                    .Where(candidate => string.Equals(Path.GetExtension(candidate), ".mvrenderpreset", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(Path.GetExtension(candidate), ".mvrender", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault(candidate => string.Equals(RenderPresetKey(_project, candidate), name, StringComparison.OrdinalIgnoreCase));
                if (path is null)
                {
                    SetStatus(UiText.Format($"渲染预设不存在：{name}"));
                    return;
                }

                settings = RenderSettings.FromJson(File.ReadAllText(path));
            }

            ApplyRenderPresetSettings(settings, name);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SetStatus(UiText.Format($"渲染预设加载失败：{exception.Message}"));
        }
    }

    private void ApplyRenderPresetSettings(RenderSettings settings, string? name)
    {
        if (name is not null) _projectSettings.DefaultRenderPreset = name;
        _projectSettings.RenderSettings = settings;
        _renderSettings = settings;
        if (_sceneDocument is not null)
        {
            _sceneDocument.Environment.CaptureFrom(settings);
            MarkSceneDocumentDirty();
        }
        SyncSettingsToggles();
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
        SaveProjectSettings();
        SetStatus(UiText.Format($"已应用画面方案：{name ?? "资产"}"));
    }

    private void DrawProjectRenderPresets()
    {
        if (_project is null) return;
        ImGui.SeparatorText(UiText.Get("项目画面方案"));
        ImGui.SetNextItemWidth(Math.Max(80F, Math.Min(300F, ImGui.GetContentRegionAvail().X * .6F)));
        if (ImGui.BeginCombo(UiText.Get("当前方案"), _projectSettings.DefaultRenderPreset))
        {
            foreach (var name in GetProjectRenderPresetNames())
                if (ImGui.Selectable(name, name == _projectSettings.DefaultRenderPreset)) ApplyProjectRenderPreset(name);
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("应用方案会替换渲染窗口配置，手动修改不回写方案"));
        ImGui.SetNextItemWidth(Math.Max(80F, Math.Min(300F, ImGui.GetContentRegionAvail().X * .6F)));
        ImGui.InputText(UiText.Get("新方案名称"), ref _newRenderPresetName, 96, ImGuiInputTextFlags.AutoSelectAll);
        if (ImGui.Button(UiText.Get("保存当前画面为新方案"))) SaveNewProjectRenderPreset();
    }

    private void SaveNewProjectRenderPreset()
    {
        if (_project is null) return;
        var name = _newRenderPresetName.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            string.Equals(name, "默认", StringComparison.OrdinalIgnoreCase))
        {
            SetStatus(UiText.Get("方案名称无效或已保留，请更换名称"));
            return;
        }
        try
        {
            var directory = Path.Combine(_project.AssetsPath, "RenderPresets");
            Directory.CreateDirectory(directory);
            if (Directory.EnumerateFiles(directory).Any(path =>
                (string.Equals(Path.GetExtension(path), ".mvrenderpreset", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Path.GetExtension(path), ".mvrender", StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase)))
            {
                SetStatus(UiText.Format($"画面方案已存在：{name}"));
                return;
            }
            var path = Path.Combine(directory, name + ".mvrenderpreset");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
                writer.Write(_projectSettings.RenderSettings.ToJson());
            _projectSettings.DefaultRenderPreset = name;
            SaveProjectSettings();
            SetStatus(UiText.Format($"已保存画面方案：{name}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetStatus(UiText.Format($"保存画面方案失败：{exception.Message}"));
        }
    }

    private void OpenSettings(int scope, int category = 0, string? subTab = null)
    {
        if (scope == 1 && _project is null)
            scope = 0;

        _settingsScope = scope;
        if (scope == 0) _editorSettingsTabOpen = true;
        else _projectSettingsTabOpen = true;
        if (scope == 0) _editorSettingsCategory = category;
        else _projectSettingsCategory = category;
        _settingsScopeSelectionPending = true;
        _requestedSettingsSubTab = subTab;
        _showSettingsWindow = true;
    }

    private bool BeginSettingsSubTab(string label, string key)
    {
        var select = string.Equals(_requestedSettingsSubTab, key, StringComparison.Ordinal);
        var tabOpen = true;
        var opened = ImGui.BeginTabItem(label, ref tabOpen,
            select ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None);
        if (select && opened)
            _requestedSettingsSubTab = null;
        return opened;
    }

    private void DrawSettingsWindow()
    {
        if (!_showSettingsWindow) return;
        if (_project is null) _projectSettingsTabOpen = false;
        if (!_editorSettingsTabOpen && !_projectSettingsTabOpen) _editorSettingsTabOpen = true;

        var requestedScope = _settingsScope;
        var focusRequested = _settingsScopeSelectionPending;
        DrawSettingsDockTab(UiText.Get("编辑器设置##EditorSettingsDock"), 0, ref _editorSettingsTabOpen,
            focusRequested && requestedScope == 0, DrawEditorSettingsSurface);
        if (_project is not null)
            DrawSettingsDockTab(UiText.Get("项目设置##ProjectSettingsDock"), 1, ref _projectSettingsTabOpen,
                focusRequested && requestedScope == 1, DrawProjectSettingsSurface);
        _settingsScopeSelectionPending = false;

        if (!_editorSettingsTabOpen && !_projectSettingsTabOpen)
        {
            _showSettingsWindow = false;
            _requestedSettingsSubTab = null;
            SaveEditorSettings();
            SaveProjectSettings();
        }
    }

    private void DrawSettingsDockTab(string title, int scope, ref bool open, bool focus, Action drawContent)
    {
        if (!open) return;
        ImGui.SetNextWindowPos(ImGui.GetIO().DisplaySize * .5F, ImGuiCond.FirstUseEver, new Vector2(.5F, .5F));
        ImGui.SetNextWindowSize(new Vector2(1080F, 760F), ImGuiCond.FirstUseEver);
        if (focus) ImGui.SetNextWindowFocus();
        // ref 参数不能进 lambda，先拷到局部变量：标题栏叉号改它，画完再写回
        var openState = open;
        if (BeginToolWindow(title, PanelWindowFlags, () => openState = false))
        {
            if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows)) _settingsScope = scope;
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(UiScale.Px(9F), UiScale.Px(7F)));
            drawContent();
            ImGui.PopStyleVar();
            if (scope == 1 && _projectSettingsCategory == 1 &&
                ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.IsAnyItemActive())
                _renderSettingsInteractionAt = Environment.TickCount64;
        }
        ImGui.End();
        open = openState;
    }
    private void DrawEditorSettingsSurface()
    {
        var categories = new[] { UiText.Get("常规"), UiText.Get("布局"), UiText.Get("输入"), UiText.Get("画面"), UiText.Get("外观"), UiText.Get("性能") };
        DrawSettingsSidebar(categories, ref _editorSettingsCategory, "##编辑器设置分类", () =>
        {
            switch (_editorSettingsCategory)
            {
                case 0: DrawEditorGeneralSettings(); break;
                case 1: DrawEditorLayoutSettings(); break;
                case 2: DrawEditorInputSettings(); break;
                case 3: DrawEditorVisualSettings(); break;
                case 4: DrawEditorAppearanceSettings(); break;
                default: DrawEditorPerformanceSettings(); break;
            }
        });
        _editorSettings.Normalize();
        if (_project is null) ApplyEditorSettingsToUi();
    }

    private void DrawProjectSettingsSurface()
    {
        var categories = new[] { UiText.Get("项目"), UiText.Get("画面"), "资产", UiText.Get("调色盘"), UiText.Get("主题管理") };
        DrawSettingsSidebar(categories, ref _projectSettingsCategory, "##项目设置分类", () =>
        {
            switch (_projectSettingsCategory)
            {
                case 0: DrawProjectGeneralSettings(); break;
                case 1: DrawProjectVisualSettings(); break;
                case 2: DrawProjectAssetSettings(); break;
                case 3: DrawProjectPaletteSettings(); break;
                default: DrawThemeManager(); break;
            }
        });
        _projectSettings.ShowGrid = _showGrid;
        _projectSettings.ShowVoxelOutlines = _showVoxelOutlines;
        _projectSettings.SceneMoveSpeed = _sceneMoveSpeed;
        _projectSettings.SceneNearClip = _sceneNearClip;
        _projectSettings.SceneFarClip = _sceneFarClip;
        _projectSettings.SceneFieldOfView = _sceneFieldOfView;
        _projectSettings.Normalize();
        ApplyProjectSettingsToUi();
    }

    private static void DrawSettingsSidebar(IReadOnlyList<string> categories, ref int selected,
        string id, Action drawContent)
    {
        var contentHeight = Math.Max(1F, ImGui.GetContentRegionAvail().Y);
        ImGui.BeginChild(id, new Vector2(202F, contentHeight), ImGuiChildFlags.Borders);
        ImGui.TextColored(ToColor(EditorPalette.Accent), UiText.Get("设置分类"));
        for (var index = 0; index < categories.Count; index++)
        {
            var isSelected = selected == index;
            ImGui.PushID(index);
            if (isSelected)
            {
                ImGui.PushStyleColor(ImGuiCol.Header, ToColor(EditorPalette.AccentSoft));
                ImGui.PushStyleColor(ImGuiCol.HeaderHovered, ToColor(EditorPalette.SelectedHover));
            }

            if (ImGui.Selectable(categories[index], isSelected, ImGuiSelectableFlags.None,
                    new Vector2(ImGui.GetContentRegionAvail().X, 34F)))
                selected = index;

            if (isSelected)
            {
                ImGui.PopStyleColor(2);
            }

            ImGui.PopID();
        }

        ImGui.EndChild();
        ImGui.SameLine();
        ImGui.BeginChild(id + UiText.Get("内容"), new Vector2(0F, contentHeight), ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar);
        drawContent();
        ImGui.EndChild();
    }

    /// <summary>
    /// 设置页标题，description 参数仅为兼容既有调用保留，标题不显示悬停提示
    /// </summary>
    private static void DrawSettingsPageHeader(string title, string description)
    {
        ImGui.TextColored(ToColor(EditorPalette.Accent), title);
        ImGui.Separator();
    }

    /// <summary>
    /// 设置页分组标题，description 参数仅为兼容既有调用保留，标题不显示悬停提示
    /// </summary>
    private static void DrawSettingsSectionHeader(string title, string? description = null)
    {
        ImGui.Spacing();
        ImGui.TextColored(ToColor(EditorPalette.Accent), title);

        ImGui.Separator();
    }

    private void DrawEditorGeneralSettings()
    {
        DrawSettingsPageHeader(UiText.Get("常规"), UiText.Get("决定新项目、撤回和启动时的默认行为"));
        if (ImGui.BeginTabBar("##EditorGeneralTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("基本"), "editor.general.basic"))
            {
                ImGui.TextUnformatted("Language / 语言");
                ImGui.SetNextItemWidth(-1F);
                if (ImGui.BeginCombo("##EditorLanguage", UiText.NextEnglish ? "English" : "简体中文"))
                {
                    if (ImGui.Selectable("简体中文", !UiText.NextEnglish)) UiText.Select(false);
                    if (ImGui.Selectable("English", UiText.NextEnglish)) UiText.Select(true);
                    ImGui.EndCombo();
                }
                if (UiText.SaveError is not null || UiText.English != UiText.NextEnglish)
                    ImGui.TextWrapped(UiText.SaveError ?? (UiText.NextEnglish ? "Restart to apply" : "重启后生效"));
                ImGui.Spacing();
                ImGui.SetNextItemWidth(-1F);
                ImGui.InputText(UiText.Get("项目根目录"), ref _editorSettings.ProjectRootPath, 2048, ImGuiInputTextFlags.AutoSelectAll);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("新建项目的默认保存位置，打开或创建项目后自动更新"));

                if (ImGui.Button(UiText.Get("恢复默认项目根目录")))
                {
                    _editorSettings.ProjectRootPath = EditorSettingsDocument.DefaultProjectRootPath;
                }
                ImGui.SameLine();
                ImGui.TextDisabled(EditorSettingsDocument.DefaultProjectRootPath);
                ImGui.Checkbox(UiText.Get("启用显卡诊断输出"), ref _editorSettings.EnableGpuDiagnostics);
                ImGui.TextWrapped(UiText.Get("硬件光追加速属于项目级设置：新项目默认跟随设备能力自动开启，用户关闭后记在当前项目里，不影响其他项目。"));
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("自动保存"), "editor.general.autosave"))
            {
                var changed = ImGui.Checkbox(UiText.Get("启用自动保存"), ref _editorSettings.AutoSave);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("场景有未保存修改时按设定周期自动保存"));
                ImGui.BeginDisabled(!_editorSettings.AutoSave);
                ImGui.Text(UiText.Get("保存方式：正式项目（与手动保存相同）"));
                SetSettingsSliderWidth(UiText.Get("间隔（秒）"));
                changed |= ImGui.SliderInt(UiText.Get("间隔（秒）"), ref _editorSettings.AutoSaveSeconds, 10, 3600);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(UiText.Get("默认 600 秒，修改后从当前时间重新计时"));
                ImGui.EndDisabled();
                if (changed)
                {
                    _editorSettings.Normalize();
                    _autoSaveDeadlineMs = Environment.TickCount64 + _editorSettings.AutoSaveSeconds * 1000L;
                }
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("撤回"), "editor.general.undo"))
            {
                var changed = false;
                SetSettingsSliderWidth(UiText.Get("持续撤回间隔（毫秒）"));
                changed |= ImGui.SliderInt(UiText.Get("开始持续撤回延迟（毫秒）"), ref _editorSettings.UndoRepeatDelayMs, 100, 2000);
                SetSettingsSliderWidth(UiText.Get("开始持续撤回延迟（毫秒）"));
                changed |= ImGui.SliderInt(UiText.Get("持续撤回间隔（毫秒）"), ref _editorSettings.UndoRepeatIntervalMs, 20, 500);
                _editorSettings.Normalize();
                ImGui.TextDisabled(UiText.Format($"当前速度：{1000F / _editorSettings.UndoRepeatIntervalMs:0.0} 次/秒"));
                if (changed) SaveEditorSettings();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawEditorLayoutSettings()
    {
        DrawSettingsPageHeader(UiText.Get("布局"), UiText.Get("工作区预设只改变面板摆布，不会修改项目数据"));
        if (ImGui.BeginTabBar("##EditorLayoutTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("面板"), "editor.layout.panels"))
            {
                ImGui.TextDisabled(UiText.Get("选择一个适合当前任务的工作区，之后仍可手动拖拽面板调整。"));
                foreach (var (name, preset) in new[]
                {
                    (UiText.Get("默认布局"), LayoutPreset.Default),
                    (UiText.Get("建模布局"), LayoutPreset.Modeling),
                    (UiText.Get("渲染布局"), LayoutPreset.Rendering),
                    (UiText.Get("资产布局"), LayoutPreset.Assets),
                    (UiText.Get("生成器布局"), LayoutPreset.Generator),
                    (UiText.Get("分析布局"), LayoutPreset.Analysis),
                })
                {
                    if (ImGui.Button(name, new Vector2(-1F, 0F))) SelectLayout(preset);
                }
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("停靠"), "editor.layout.docking"))
            {
                if (ImGui.Button(_editPanelLayout ? UiText.Get("完成面板布局编辑") : UiText.Get("编辑面板布局")))
                    _editPanelLayout = !_editPanelLayout;
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawEditorVisualSettings()
    {
        DrawSettingsPageHeader(UiText.Get("画面默认值"), UiText.Get("未打开项目时使用；新项目会继承其中的场景与渲染初始值"));
        if (ImGui.BeginTabBar("##EditorVisualTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("场景画面"), "editor.visual.scene"))
            {
                DrawSettingsSectionHeader(UiText.Get("场景辅助显示"), UiText.Get("网格与体素轮廓"));
                ImGui.Checkbox(UiText.Get("显示场景网格"), ref _editorSettings.ShowSceneGrid);
                ImGui.Checkbox(UiText.Get("显示体素轮廓"), ref _editorSettings.ShowVoxelOutlines);
                ImGui.Checkbox(UiText.Get("变换数值立即应用"), ref _editorSettings.ApplyTransformImmediately);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("开启后拖动即重建场景，关闭时松开或输入结束才应用"));
                DrawSettingsSectionHeader(UiText.Get("场景 LOD"), UiText.Get("远距离显示策略"));
                DrawLodSection(_editorSettings.SceneRenderSettings.SceneLod, _editorSettings.RenderViewSettings.RenderLod);
                DrawSettingsSectionHeader(UiText.Get("场景相机"), UiText.Get("视口导航和裁剪范围"));
                SliderFloat(UiText.Get("移动速度"), ref _editorSettings.SceneMoveSpeed, 0.1F, 256F, UiText.Get("%.1f 格/秒"));
                SliderFloat(UiText.Get("近处裁剪"), ref _editorSettings.SceneNearClip, 0.001F, 1000F, UiText.Get("%.3f 格"));
                SliderFloat(UiText.Get("远处裁剪"), ref _editorSettings.SceneFarClip, 1F, 100000000F, UiText.Get("%.0f 格"));
                SliderFloat(UiText.Get("视场角 FOV"), ref _editorSettings.SceneFieldOfView, 20F, 120F, "%.0f°");
                DrawSettingsSectionHeader(UiText.Get("场景背景"), UiText.Get("未打开项目时的预览底色"));
                DrawColorSlider(UiText.Get("场景背景色"), ref _editorSettings.SceneRenderSettings.SceneBackgroundColor);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("未打开项目时使用此颜色，新项目会继承"));
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("渲染画面"), "editor.visual.render"))
            {
                DrawEditorRenderConfiguration(_editorSettings.RenderViewSettings, "渲染窗口");
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("渲染导出画面"), "editor.visual.export"))
            {
                DrawEditorRenderConfiguration(_editorSettings.ExportRenderSettings, UiText.Get("导出画面"));
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawEditorRenderConfiguration(RenderSettings settings, string context)
    {
        DrawFullRenderConfiguration(settings, context);
    }

    private void DrawFullRenderConfiguration(RenderSettings settings, string context)
    {
        ImGui.PushID(context);

        DrawSettingsPageHeader(context, settings.Backend == RenderBackend.Gpu
            ? UiText.Get("显卡计算 · 修改后实时生效")
            : UiText.Get("CPU 计算 · 适合调试和无显卡环境"));

        if (context == "渲染窗口")
        {
            var selected = RenderQualityPresets.Identify(settings);
            var selectedLabel = selected switch { RenderQualityPreset.Low => UiText.Get("低"), RenderQualityPreset.Medium => UiText.Get("中"), RenderQualityPreset.High => UiText.Get("高"), RenderQualityPreset.Ultra => UiText.Get("超高"), _ => UiText.Get("自定义") };
            ImGui.SetNextItemWidth(Math.Min(240F, Math.Max(80F, ImGui.GetContentRegionAvail().X * .55F)));
            if (ImGui.BeginCombo(UiText.Get("画质方案"), selectedLabel))
            {
                var options = new[] { (UiText.Get("低"), RenderQualityPreset.Low), (UiText.Get("中"), RenderQualityPreset.Medium),
                    (UiText.Get("高"), RenderQualityPreset.High), (UiText.Get("超高"), RenderQualityPreset.Ultra) };
                foreach (var (label, quality) in options)
                {
                    if (!ImGui.Selectable(label, selected == quality)) continue;
                    RenderQualityPresets.Apply(settings, quality);
                    if (ReferenceEquals(settings, _renderSettings))
                    {
                        SyncSettingsToggles(settings);
                        _pipeline?.ResetAccumulation();
                        _accumulationSignature = string.Empty;
                    }
                }
                ImGui.EndCombo();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("低与中用实时光照，高与超高用路径追踪，应用后可手动微调"));
        }

        DrawRenderSettingsAccordion("backend", UiText.Get("后端"), () =>
        {
                DrawSettingsSectionHeader(UiText.Get("计算后端"), UiText.Get("决定实时预览使用的计算路径"));
                var backend = (int)settings.Backend;
                if (ImGui.Combo(UiText.Get("计算后端"), ref backend, UiText.Get("显卡计算\0CPU\0"), 2))
                    settings.Backend = (RenderBackend)Math.Clamp(backend, 0, 1);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(settings.Backend == RenderBackend.Gpu
                    ? UiText.Get("优先使用显卡计算")
                    : UiText.Get("使用 CPU 计算，适合调试或没有可用显卡时使用"));
                // 硬件加速默认跟随设备能力；用户手动关闭后本项目记住“关闭”，
                // 设备不支持时整项灰显并且不能被误点成开启
                var hardwareAvailable = !settings.ForceComputePath && _vulkan?.SupportsHardwareRayQuery == true;
                var hardwareRayTracing = settings.HardwareRayTracingAuto
                    ? hardwareAvailable : settings.UseHardwareRayTracing;
                var hardwareDisabled = settings.Backend == RenderBackend.Cpu || !hardwareAvailable;
                ImGui.BeginDisabled(hardwareDisabled);
                if (ImGui.Checkbox(UiText.Get("启用硬件光追加速"), ref hardwareRayTracing))
                {
                    // 只要用户动过开关，就退出自动模式并把这个项目里的选择记下来
                    settings.HardwareRayTracingAuto = false;
                    settings.UseHardwareRayTracing = hardwareRayTracing;
                }
                ImGui.EndDisabled();
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    var description = hardwareAvailable
                        ? UiText.Get("硬件 Ray Query 加速体素与太阳遮挡求交，工作集过大或初始化失败时回退软件 BVH")
                        : UiText.Get("设备未启用 Ray Query 或已强制 Compute，改用软件 BVH；刚关闭强制 Compute 需重启编辑器后才检测");
                    if (_pipeline is not null) description += UiText.Get("\n当前渲染视口：") + _pipeline.HardwareShadowStatus;
                    ImGui.SetTooltip(description);
                }
        });

        DrawRenderSettingsAccordion("lighting", UiText.Get("光照与阴影"), () => DrawLightingSection(settings));

        DrawRenderSettingsAccordion("color", UiText.Get("色彩输出"), () =>
        {
                DrawSettingsSectionHeader(UiText.Get("颜色与输出"), UiText.Get("调色盘、色调映射和输出观感"));
                ImGui.Checkbox(UiText.Get("调色盘着色"), ref settings.PaletteShading);
                SliderFloat(UiText.Get("饱和度"), ref settings.Saturation, 0F, 2.5F, "%.2f");
                SliderFloat(UiText.Get("色相偏移"), ref settings.HueShiftDegrees, 0F, 360F, "%.0f°");
                SliderFloat(UiText.Get("颜色对比度"), ref settings.ColorContrast, 0.2F, 2.5F, "%.2f");
                SliderFloat(UiText.Get("颜色明度"), ref settings.Brightness, 0.1F, 3F, "%.2f");
                ImGui.Checkbox(UiText.Get("色相环动画"), ref settings.HueCycle);
                SliderFloat(UiText.Get("色相环速度"), ref settings.HueCycleSpeed, 0F, 90F, UiText.Get("%.0f°/秒"));
                var tone = (int)settings.Tone;
                if (ImGui.Combo(UiText.Get("色调曲线"), ref tone, UiText.Get("线性截断\0Reinhard\0ACES（Narkowicz）\0Filmic（HV）\0"), 4))
                    settings.Tone = (ToneCurve)Math.Clamp(tone, 0, 3);
                SliderFloat(UiText.Get("曝光"), ref settings.Exposure, -6F, 6F, "%.2f EV");
                SliderFloat("Gamma", ref settings.Gamma, 1F, 3.5F, "%.2f");
                SliderFloat(UiText.Get("白平衡色温"), ref settings.WhiteBalance, 2000F, 12000F, "%.0f K");
                SliderFloat(UiText.Get("暗角"), ref settings.Vignette, 0F, 1F, "%.2f");
                ImGui.Checkbox(UiText.Get("输出抖动"), ref settings.Dither);
                DrawSettingsSectionHeader(UiText.Get("辉光 Bloom"), UiText.Get("高亮体素的后期扩散"));
                ImGui.Checkbox(UiText.Get("Bloom 辉光"), ref settings.BloomEnabled);
                SliderFloat(UiText.Get("辉光强度"), ref settings.BloomIntensity, 0F, 2F, "%.2f");
                SliderFloat(UiText.Get("辉光阈值"), ref settings.BloomThreshold, 0F, 8F, "%.2f");
                SliderFloat(UiText.Get("辉光半径"), ref settings.BloomRadius, 1F, 64F, "%.0f px");
        });

        DrawRenderSettingsAccordion("path", UiText.Get("路径追踪"), () =>
        {
                DrawSettingsSectionHeader(UiText.Get("路径追踪质量"), UiText.Get("只在启用路径追踪时产生明显影响"));
                ImGui.Checkbox(UiText.Get("启用路径追踪"), ref settings.PathTracingEnabled);
                SliderInt(UiText.Get("每帧样本数"), ref settings.PathSamplesPerFrame, 1, 8);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("导出时每帧写入的路径样本数，渲染窗口交互预览固定每帧 1 个"));
                SliderInt(UiText.Get("累积样本上限"), ref settings.PathMaxAccumulatedSamples, 64, 8192);
                SliderFloat(UiText.Get("内部分辨率倍率"), ref settings.ResolutionScale, 0.25F, 1F, "%.2f×");
                SliderInt(UiText.Get("最大弹射次数"), ref settings.MaxBounces, 1, 12);
                SliderFloat(UiText.Get("俄罗斯轮盘阈值"), ref settings.RussianRouletteThreshold, 0.0005F, 0.05F, "%.4f");
                SliderFloat(UiText.Get("辐射度截断"), ref settings.RadianceClamp, 1F, 200F, "%.1f");
                ImGui.Checkbox(UiText.Get("快速降噪"), ref settings.PathDenoising);
                SliderFloat(UiText.Get("降噪强度"), ref settings.PathDenoiseStrength, 0F, 1F, "%.2f");
        });

        DrawRenderSettingsAccordion("material", UiText.Get("全局材质"), () =>
        {
                SliderFloat(UiText.Get("材质粗糙度"), ref settings.PathRoughness, 0.01F, 1F, "%.3f");
                SliderFloat(UiText.Get("材质金属度"), ref settings.PathMetalness, 0F, 1F, "%.2f");
                SliderFloat(UiText.Get("介电反射率 F0"), ref settings.PathSpecularF0, 0F, 0.2F, "%.3f");
                SliderFloat(UiText.Get("半透明吸收浓度"), ref settings.TransmissiveAbsorption, 0F, 6F, "%.2f");
                ImGui.Checkbox(UiText.Get("薄板玻璃近似"), ref settings.ThinGlassApproximation);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("薄壁透明壳只做透射与吸收，不按界面法线折射"));
                SliderFloat(UiText.Get("薄板厚度上限##thin"), ref settings.ThinGlassMaxThickness, 0F, 8F, UiText.Get("%.1f 格"));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("介质长度不超过该值按薄板处理，0 表示关闭判定"));
                ImGui.Checkbox(UiText.Get("玻璃反射追踪场景"), ref settings.GlassSceneReflection);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("玻璃反射真实场景，关闭后只反射天空"));
                SliderFloat(UiText.Get("玻璃太阳高光强度"), ref settings.GlassGlintIntensity, 0F, 24F, "%.1f");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("玻璃界面太阳高光倍率，默认 6"));
                ImGui.Checkbox(UiText.Get("透射阴影染色"), ref settings.GlassTransmissionShadow);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("太阳穿过半透明体素时按 Beer 吸收累积颜色"));
                SliderFloat(UiText.Get("透射阴影强度"), ref settings.GlassTransmissionShadowStrength, 0F, 1F, "%.2f");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("0 为不挡光，1 按实际透射率衰减"));
                SliderInt(UiText.Get("玻璃反射分段数"), ref settings.GlassReflectionBounces, 1, 3, UiText.Get("%d 段"));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("2 段以上允许反射到金属表面后继续反射"));
                ImGui.Checkbox(UiText.Get("反射包含发光体"), ref settings.GlassReflectionEmissive);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("反射到灯面时带上灯光颜色，关闭按天空近似"));
                SliderFloat(UiText.Get("反射环境光权重"), ref settings.GlassReflectionAmbient, 0F, 2F, "%.2f");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("反射点环境光强度，默认 0.5"));
                SliderFloat(UiText.Get("反射遮挡权重"), ref settings.GlassReflectionOcclusion, 0F, 1F, "%.2f");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("按反射点半球遮挡比例压暗环境光"));
                ImGui.Checkbox(UiText.Get("拖动视角时降低采样"), ref settings.NavigationSamplingRelief);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("转视角时临时降低阴影、反射射线与抗锯齿采样，光照和分辨率不变，松手恢复完整质量"));
                ImGui.Checkbox(UiText.Get("自发光体素参与照明"), ref settings.EmissiveVoxels);
                ImGui.Checkbox(UiText.Get("发光面直接采样"), ref settings.EmissiveDirectSampling);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("主动采样不透明发光面并与反弹命中做 MIS 合并，关闭后仅靠反弹命中"));
                ImGui.Checkbox(UiText.Get("光源树重要性采样"), ref settings.EmissiveLightTree);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("超过 32 个发光面时按功率与距离选灯，关闭后均匀采样"));
                SliderFloat(UiText.Get("自发光强度"), ref settings.EmissiveIntensity, 0F, 40F, "%.1f");
                ImGui.Checkbox(UiText.Get("太阳直接光采样"), ref settings.SunDirectLighting);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("路径追踪中对太阳直接采样，不影响本地光源与自发光体素"));
        });

        DrawRenderSettingsAccordion("performance", UiText.Get("大型场景性能"), () =>
        {
            ImGui.Checkbox(UiText.Get("自动限制视口采样"), ref settings.AutoPerformanceScaling);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("大型工作集限制实时 AO 与阴影采样，不改分辨率或导出设置"));
        });

        DrawRenderSettingsAccordion("lod", UiText.Get("渲染距离 LOD"), () =>
        {
            DrawLodGroup("渲染窗口", settings.RenderLod);
        });

        DrawRenderSettingsAccordion("camera", UiText.Get("相机"), () =>
        {
                DrawSettingsSectionHeader(UiText.Get("渲染相机"), UiText.Get("仅影响渲染画面，不改变场景相机"));
                int projection = settings.CameraProjection == CameraProjectionMode.Orthographic ? 1 : 0;
                if (ImGui.Combo(UiText.Get("投影方式"), ref projection, UiText.Get("透视 Perspective\0正交 Orthographic\0"), 2))
                {
                    settings.CameraProjection = projection == 1
                        ? CameraProjectionMode.Orthographic : CameraProjectionMode.Perspective;
                    _pipeline?.ResetAccumulation();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("正交主射线平行无近大远小，用半高控制取景范围"));
                if (projection == 1)
                    SliderFloat(UiText.Get("正交半高"), ref settings.CameraOrthoHalfHeight, 0.5F, 4096F, UiText.Get("%.1f 格"));
                else
                    SliderFloat(UiText.Get("视场角 FOV"), ref settings.CameraFovDegrees, 20F, 120F, "%.0f°");
                ImGui.Checkbox(UiText.Get("景深"), ref settings.DepthOfField);
                SliderFloat(UiText.Get("光圈半径"), ref settings.ApertureRadius, 0F, 0.5F, "%.3f");
                SliderFloat(UiText.Get("对焦距离"), ref settings.FocusDistance, 1F, 256F, UiText.Get("%.1f 格"));
        });

        _requestedRenderSettingsSection = null;
        ImGui.PopID();
    }

    private void DrawEditorInputSettings()
    {
        DrawSettingsPageHeader(UiText.Get("输入"), UiText.Get("快捷键方案与鼠标操作彼此独立，修改后立即生效"));
        if (ImGui.BeginTabBar("##EditorInputTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("快捷键方案"), "editor.input.shortcuts"))
            {
                DrawShortcutSchemes();
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("鼠标与视角"), "editor.input.mouse"))
            {
                ImGui.Checkbox(UiText.Get("MC 模式（交换左右键）"), ref _editorSettings.McMode);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(_editorSettings.McMode
                    ? UiText.Get("Caps Lock 下左键破坏，右键放置；Shift 加速，中键平移，鼠标转向")
                    : UiText.Get("Caps Lock 下左键放置，右键破坏；Shift 加速，中键平移，鼠标转向"));
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawShortcutSchemes()
    {
        _editorSettings.Normalize();
        var schemes = _editorSettings.ShortcutSchemes;
        _selectedShortcutScheme = Math.Clamp(_selectedShortcutScheme, 0, schemes.Count - 1);
        var scheme = schemes[_selectedShortcutScheme];
        if (_renameShortcutScheme.Length == 0) _renameShortcutScheme = scheme.Name;

        ImGui.BeginChild("##快捷键方案列表", new Vector2(190F, 0F), ImGuiChildFlags.Borders);
        ImGui.TextDisabled(UiText.Get("方案"));
        ImGui.Separator();
        for (var index = 0; index < schemes.Count; index++)
        {
            var selected = index == _selectedShortcutScheme;
            if (ImGui.Selectable(schemes[index].Name, selected))
            {
                _selectedShortcutScheme = index;
                scheme = schemes[index];
                _renameShortcutScheme = scheme.Name;
            }
        }

        ImGui.Separator();
        ImGui.InputTextWithHint("##新方案名称", UiText.Get("新方案名称"), ref _newShortcutSchemeName, 64, ImGuiInputTextFlags.AutoSelectAll);
        if (ImGui.Button(UiText.Get("新增方案"), new Vector2(-1F, 0F)))
        {
            var name = string.IsNullOrWhiteSpace(_newShortcutSchemeName)
                ? UiText.Format($"方案 {schemes.Count + 1}") : _newShortcutSchemeName.Trim();
            var unique = name;
            var suffix = 2;
            while (schemes.Any(item => string.Equals(item.Name, unique, StringComparison.OrdinalIgnoreCase)))
                unique = $"{name} {suffix++}";
            schemes.Add(scheme.Clone(unique));
            _selectedShortcutScheme = schemes.Count - 1;
            scheme = schemes[_selectedShortcutScheme];
            _renameShortcutScheme = scheme.Name;
            _newShortcutSchemeName = string.Empty;
            SaveEditorSettings();
        }

        ImGui.EndChild();
        ImGui.SameLine();
        ImGui.BeginChild("##快捷键方案内容", new Vector2(0F, 0F), ImGuiChildFlags.Borders, ImGuiWindowFlags.HorizontalScrollbar);
        ImGui.TextColored(ToColor(EditorPalette.Accent), UiText.Format($"当前方案 · {scheme.Name}"));
        ImGui.SameLine();
        ImGui.TextDisabled(string.Equals(_editorSettings.ActiveShortcutScheme, scheme.Name, StringComparison.OrdinalIgnoreCase)
            ? UiText.Get("正在使用")
            : UiText.Get("未启用"));
        if (ImGui.Button(UiText.Get("设为当前使用")))
        {
            _editorSettings.ActiveShortcutScheme = scheme.Name;
            SaveEditorSettings();
        }

        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("恢复默认绑定")))
        {
            if (_shortcutNotice.Length > 0) ImGui.TextWrapped(_shortcutNotice);
        foreach (var group in ShortcutCommands.All.GroupBy(c => c.Category))
        {
            bool heading = false;
            foreach (var command in group)
            {
                var binding = scheme.Bindings.GetValueOrDefault(command.Id) ?? "";
                if (_shortcutSearch.Length > 0 &&
                    !command.DisplayName.Contains(_shortcutSearch, StringComparison.OrdinalIgnoreCase) &&
                    !command.Category.Contains(_shortcutSearch, StringComparison.OrdinalIgnoreCase) &&
                    !binding.Contains(_shortcutSearch, StringComparison.OrdinalIgnoreCase) &&
                    !command.Id.Contains(_shortcutSearch, StringComparison.OrdinalIgnoreCase)) continue;
                if (!heading) ImGui.SeparatorText(group.Key);
                heading = true;
                ImGui.PushID(command.Id);
                var clear = UiText.Get("清除");
                var reset = UiText.Get("恢复默认");
                var caption = binding.Length == 0 ? UiText.Get("未绑定") : binding;
                var width = Math.Max(MaterialButtonWidth(caption), ImGui.GetFontSize() * 8);
                float room = ImGui.GetContentRegionAvail().X;
                float controls = width + MaterialButtonWidth(clear) + MaterialButtonWidth(reset) + 2 * ImGui.GetStyle().ItemSpacing.X;
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(command.DisplayName);
                if (room - controls > ImGui.CalcTextSize(command.DisplayName).X + ImGui.GetStyle().ItemSpacing.X)
                    ImGui.SameLine(ImGui.GetCursorPosX() + room - controls - 1);
                if (ImGui.Button(caption, new Vector2(Math.Min(room, width), 0)))
                {
                    _shortcutNotice = string.Empty;
                    ImGui.OpenPopup("##record");
                }
                if (ImGui.BeginPopup("##record"))
                {
                    ImGui.TextUnformatted(command.DisplayName);
                    ImGui.TextUnformatted(UiText.Get("按下组合键，Esc 取消"));
                    if (ShortcutBindingRouter.Capture() is { } chord)
                    {
                        if (!ImGui.IsKeyPressed(ImGuiKey.Escape, false))
                            SetShortcut(scheme, command, chord);
                        ImGui.CloseCurrentPopup();
                    }
                    ImGui.EndPopup();
                }
                if (room >= controls) ImGui.SameLine();
                if (ImGui.Button(clear)) SetShortcut(scheme, command, "");
                if (room >= MaterialButtonWidth(clear) + MaterialButtonWidth(reset) + ImGui.GetStyle().ItemSpacing.X) ImGui.SameLine();
                if (ImGui.Button(reset)) SetShortcut(scheme, command, command.DefaultBinding);
                if (binding.Length > 0 && !ShortcutBindingRouter.Valid(binding))
                    ImGui.TextWrapped(UiText.Get("无效键位，请重新绑定"));
                else if (ShortcutBindingRouter.Conflict(scheme, command.Id, binding) is { } other)
                    ImGui.TextWrapped(UiText.Format($"与「{other.DisplayName}」冲突"));
                ImGui.PopID();
            }
        }

        ImGui.EndChild();
            return;
        }
        ImGui.EndDisabled();

        ImGui.InputText(UiText.Get("方案名称"), ref _renameShortcutScheme, 64, ImGuiInputTextFlags.AutoSelectAll);
        if (ImGui.IsItemDeactivatedAfterEdit())
        {
            var newName = _renameShortcutScheme.Trim();
            if (newName.Length > 0 && !schemes.Any(item => !ReferenceEquals(item, scheme) &&
                    string.Equals(item.Name, newName, StringComparison.OrdinalIgnoreCase)))
            {
                var wasActive = string.Equals(_editorSettings.ActiveShortcutScheme, scheme.Name, StringComparison.OrdinalIgnoreCase);
                scheme.Name = newName;
                if (wasActive) _editorSettings.ActiveShortcutScheme = newName;
                SaveEditorSettings();
            }
        }

        DrawSettingsSectionHeader(UiText.Get("按命令修改绑定"), UiText.Get("点击键位后按下组合键，Esc 取消。绘制工具和场景变换可共用键位。"));
        ImGui.SetNextItemWidth(-1F);
        ImGui.InputTextWithHint("##快捷键搜索", UiText.Get("搜索命令、分类或按键"), ref _shortcutSearch, 128, ImGuiInputTextFlags.AutoSelectAll);
        foreach (var command in ShortcutCommands.All)
        {
            scheme.Bindings.TryGetValue(command.Id, out var binding);
            binding ??= command.DefaultBinding;
            if (_shortcutSearch.Length > 0 &&
                !command.DisplayName.Contains(_shortcutSearch, StringComparison.OrdinalIgnoreCase) &&
                !command.Category.Contains(_shortcutSearch, StringComparison.OrdinalIgnoreCase) &&
                !binding.Contains(_shortcutSearch, StringComparison.OrdinalIgnoreCase)) continue;
            ImGui.PushID(command.Id);
            ImGui.Text(command.DisplayName);
            ImGui.SetNextItemWidth(Math.Max(80F, Math.Min(240F, ImGui.GetContentRegionAvail().X)));
            if (ImGui.InputText("##绑定", ref binding, 32, ImGuiInputTextFlags.AutoSelectAll))
            {
                scheme.Bindings[command.Id] = binding.Trim();
                SaveEditorSettings();
            }

            ImGui.TextDisabled(command.Category);
            ImGui.PopID();
        }

        ImGui.EndChild();
    }

    private void SetShortcut(ShortcutScheme scheme, ShortcutCommandDefinition command, string binding)
    {
        if (ShortcutBindingRouter.Conflict(scheme, command.Id, binding) is { } other)
            _shortcutNotice = UiText.Format($"{binding} 已用于「{other.DisplayName}」，请先清除原绑定。");
        else if (binding is "Enter" or "Escape" or "Tab" or "Alt+F4")
            _shortcutNotice = UiText.Get("该按键由界面或系统保留。");
        else
        {
            _shortcutNotice = string.Empty;
            scheme.Bindings[command.Id] = binding;
            SaveEditorSettings();
        }
        if (_shortcutNotice.Length > 0) SetStatus(_shortcutNotice);
    }

    private void DrawEditorAppearanceSettings()
    {
        DrawSettingsPageHeader(UiText.Get("外观"), UiText.Get("控制编辑器的视觉层级，不会改变项目渲染结果"));
        if (ImGui.BeginTabBar("##EditorAppearanceTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("字体"), "editor.appearance.font"))
            {
                SliderFloat(UiText.Get("界面缩放"), ref _editorSettings.UiScale, 0.75F, 2F, "%.2fx");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("按 DPI 整数倍缩放字体，降低文字发虚"));
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("主题"), "editor.appearance.theme"))
            {
                DrawThemeManager();
                var theme = _editorSettings.Theme;
                if (ImGui.BeginCombo(UiText.Get("主题"), EditorPalette.ThemeLabel(theme)))
                {
                    foreach (var item in EditorPalette.ThemeNames)
                    {
                        if (ImGui.Selectable(EditorPalette.ThemeLabel(item), theme == item))
                        {
                            _editorSettings.Theme = item;
                            EditorPalette.ApplyTheme(item);
                            ApplyImGuiStyle();
                            SaveEditorSettings();
                        }
                    }

                    ImGui.EndCombo();
                }

                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("主题切换立即生效并自动保存"));
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawEditorPerformanceSettings()
    {
        DrawSettingsPageHeader(UiText.Get("性能"), UiText.Get("控制编辑器工作方式与诊断，不直接改变体素数据"));
        DrawSettingsSectionHeader(UiText.Get("导出队列"), UiText.Get("预留并行度上限，当前 GPU 管线仍按单任务安全执行"));
        SetSettingsSliderWidth(UiText.Get("同时执行的导出数"));
        if (ImGui.SliderInt(UiText.Get("同时执行的导出数"), ref _editorSettings.ExportParallelism, 1, 4))
        {
            _editorSettings.Normalize();
            SaveEditorSettings();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("当前 GPU 管线按单任务执行，此项为多管线并行预留上限"));
        if (ImGui.BeginTabBar("##EditorPerformanceTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("性能策略"), "editor.performance.strategy"))
            {
                ImGui.TextUnformatted(UiText.Get("LOD 与稀疏数据"));
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("诊断"), "editor.performance.diagnostics"))
            {
                ImGui.TextUnformatted(UiText.Get("显卡诊断"));
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawProjectGeneralSettings()
    {
        DrawSettingsPageHeader(UiText.Get("项目"), UiText.Get("项目身份与默认画面预设"));
        if (ImGui.BeginTabBar("##ProjectGeneralTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("基本信息"), "project.general.info"))
            {
                ImGui.Text(UiText.Get("项目名称"));
                ImGui.SameLine(120F);
                ImGui.Text(_project?.Manifest.Name ?? UiText.Get("未打开项目"));
                ImGui.Text(UiText.Get("项目路径"));
                ImGui.SameLine(120F);
                ImGui.TextWrapped(_project?.RootPath ?? string.Empty);
                ImGui.Text(UiText.Get("体素单位"));
                ImGui.SameLine(120F);
                ImGui.InputText("##体素单位", ref _projectSettings.VoxelUnit, 64, ImGuiInputTextFlags.AutoSelectAll);
                ImGui.Text(UiText.Get("项目模板"));
                ImGui.SameLine(120F);
                ImGui.TextDisabled(_projectSettings.TemplateId);
                ImGui.Text(UiText.Get("默认渲染预设"));
                ImGui.SameLine(120F);
                var preset = _projectSettings.DefaultRenderPreset;
                if (ImGui.BeginCombo("##默认渲染预设", preset))
                {
                    foreach (var option in GetProjectRenderPresetNames())
                    {
                        if (ImGui.Selectable(option, option == preset))
                            ApplyProjectRenderPreset(option);
                    }

                    ImGui.EndCombo();
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("来自 Assets/RenderPresets，选择后立即应用并保存"));
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    private void DrawProjectVisualSettings()
    {
        DrawSettingsPageHeader(UiText.Get("项目画面"), UiText.Get("项目级配置覆盖编辑器默认值，并随项目保存"));
        if (ImGui.BeginTabBar("##ProjectVisualTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("场景画面"), "project.visual.scene"))
            {
                DrawSettingsSectionHeader(UiText.Get("场景辅助显示"), UiText.Get("网格与体素轮廓"));
                ImGui.Checkbox(UiText.Get("显示场景网格"), ref _showGrid);
                ImGui.Checkbox(UiText.Get("显示体素轮廓"), ref _showVoxelOutlines);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("只在绘制模式下描边正在编辑的模型，远处棱线按屏幕尺寸淡出"));
                DrawSettingsSectionHeader(UiText.Get("场景相机"), UiText.Get("视口导航和裁剪范围"));
                SliderFloat(UiText.Get("移动速度"), ref _sceneMoveSpeed, 0.1F, 256F, UiText.Get("%.1f 格/秒"));
                SliderFloat(UiText.Get("近处裁剪"), ref _sceneNearClip, 0.001F, 1000F, UiText.Get("%.3f 格"));
                SliderFloat(UiText.Get("远处裁剪"), ref _sceneFarClip, 1F, 100000000F, UiText.Get("%.0f 格"));
                SliderFloat(UiText.Get("视场角 FOV"), ref _sceneFieldOfView, 20F, 120F, "%.0f°");
                DrawSettingsSectionHeader(UiText.Get("场景抗锯齿"), UiText.Get("只在项目里开启，不影响渲染窗口与导出"));
                var sceneRender = _projectSettings.SceneRenderSettings;
                ImGui.Checkbox(UiText.Get("实时抗锯齿##SceneAntiAliasing"), ref sceneRender.SceneAntiAliasingEnabled);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(UiText.Get("默认关闭，转视角最流畅；开启后静止画面边缘更平滑，相机移动时临时按单采样渲染"));
                if (sceneRender.SceneAntiAliasingEnabled)
                {
                    var sampleIndex = sceneRender.RealtimeAntiAliasingSamples switch
                    {
                        2 => 0,
                        4 => 1,
                        8 => 2,
                        _ => 3,
                    };
                    ImGui.SetNextItemWidth(120F);
                    if (ImGui.Combo(UiText.Get("采样数##SceneAntiAliasingSamples"), ref sampleIndex, "2\0" + "4\0" + "8\0" + "16\0"))
                        sceneRender.RealtimeAntiAliasingSamples = sampleIndex switch { 0 => 2, 1 => 4, 2 => 8, _ => 16 };
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(UiText.Get("每像素求交次数，采样越多边缘越平滑，单帧耗时按倍数增长"));
                    SliderFloat(UiText.Get("采样强度##SceneAntiAliasingSpread"), ref sceneRender.RealtimeAntiAliasingSpread,
                        0.25F, 1F, "%.2f");
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(UiText.Get("抖动网格的铺开范围，越大边缘越平滑、远处细节越容易发软"));
                }
                DrawSettingsSectionHeader(UiText.Get("场景背景"), UiText.Get("项目打开后的预览底色"));
                ImGui.TextDisabled(UiText.Get("场景背景色由编辑器设置统一控制"));
                DrawSettingsSectionHeader(UiText.Get("场景 LOD"), UiText.Get("远距离显示策略"));
                DrawLodSection(_projectSettings.SceneRenderSettings.SceneLod, _projectSettings.RenderSettings.RenderLod);
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("渲染画面"), "project.visual.render"))
            {
                DrawProjectRenderPresets();
                DrawFullRenderConfiguration(_projectSettings.RenderSettings, "渲染窗口");
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("渲染导出画面"), "project.visual.export"))
            {
                DrawFullRenderConfiguration(_projectSettings.ExportRenderSettings, UiText.Get("导出画面"));
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    /// <summary>
    /// 图层管理界面：新增、重命名、上移下移与删除，显示每层占用对象数；
    /// 第 0 层为默认层不可删除，上限 32 层与相机遮罩位宽一致
    /// </summary>
    private void DrawLayerManager()
    {
        if (_sceneDocument is not { } document)
        {
            ImGui.TextDisabled(UiText.Get("打开项目后即可管理当前场景的图层。"));
            return;
        }

        ImGui.TextUnformatted(UiText.Get("场景图层"));
        var usage = document.LayerUsageCounts();
        for (var layerIndex = 0; layerIndex < document.LayerNames.Count; layerIndex++)
        {
            ImGui.PushID($"LayerRow{layerIndex}");
            var name = document.LayerNames[layerIndex];
            ImGui.SetNextItemWidth(160F);
            if (ImGui.InputText("##名", ref name, 32, ImGuiInputTextFlags.AutoSelectAll) && name.Trim().Length > 0 &&
                document.RenameLayer(layerIndex, name))
            {
                MarkSceneDocumentDirty();
            }

            ImGui.SameLine();
            ImGui.TextDisabled(UiText.Format($"{usage[layerIndex]} 个对象"));
            ImGui.SameLine();
            ImGui.BeginDisabled(layerIndex == 0);
            if (ImGui.SmallButton("↑") && document.MoveLayer(layerIndex, -1))
            {
                MarkSceneDocumentDirty();
            }

            ImGui.SameLine(0F, 4F);
            if (ImGui.SmallButton("↓") && document.MoveLayer(layerIndex, 1))
            {
                MarkSceneDocumentDirty();
            }

            ImGui.SameLine(0F, 4F);
            if (ImGui.SmallButton(UiText.Get("删除")) && document.RemoveLayer(layerIndex))
            {
                MarkSceneDocumentDirty();
            }

            ImGui.EndDisabled();
            if (layerIndex == 0 && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(UiText.Get("默认层不可删除"));
            ImGui.PopID();
        }

        var newLayerName = _newLayerName;
        ImGui.SetNextItemWidth(160F);
        ImGui.InputText("##新图层名", ref _newLayerName, 32, ImGuiInputTextFlags.AutoSelectAll);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.Get("新增图层")))
        {
            if (document.AddLayer(_newLayerName) >= 0)
            {
                _newLayerName = string.Empty;
                MarkSceneDocumentDirty();
            }
            else
            {
                SetStatus(UiText.Get("新增图层失败：名称为空、重复或已达 32 层上限"));
            }
        }

        _ = newLayerName;
        ImGui.Separator();
        ImGui.TextUnformatted(UiText.Get("排序图层"));
        for (var i = 0; i < document.SortingLayerNames.Count; i++)
        {
            ImGui.PushID($"SortingLayer{i}");
            var name = document.SortingLayerNames[i];
            ImGui.SetNextItemWidth(160F);
            if (ImGui.InputText("##排序图层名", ref name, 32, ImGuiInputTextFlags.AutoSelectAll) && document.RenameSortingLayer(i, name))
                MarkSceneDocumentDirty();
            ImGui.SameLine();
            if (ImGui.SmallButton("↑") && document.MoveSortingLayer(i, -1)) MarkSceneDocumentDirty();
            ImGui.SameLine();
            if (ImGui.SmallButton("↓") && document.MoveSortingLayer(i, 1)) MarkSceneDocumentDirty();
            ImGui.SameLine();
            ImGui.BeginDisabled(document.SortingLayerNames[i] == "默认");
            if (ImGui.SmallButton(UiText.Get("删除")) && document.RemoveSortingLayer(i)) MarkSceneDocumentDirty();
            ImGui.EndDisabled();
            ImGui.PopID();
        }
        ImGui.SetNextItemWidth(160F);
        ImGui.InputText("##新排序图层名", ref _newSortingLayerName, 32, ImGuiInputTextFlags.AutoSelectAll);
        ImGui.SameLine();
        if (ImGui.SmallButton(UiText.Get("新增排序图层")))
        {
            if (document.AddSortingLayer(_newSortingLayerName))
            {
                _newSortingLayerName = string.Empty;
                MarkSceneDocumentDirty();
            }
            else SetStatus(UiText.Get("新增排序图层失败：名称为空或重复"));
        }
    }

    private string _newLayerName = string.Empty;
    private string _newSortingLayerName = string.Empty;

    private void DrawProjectAssetSettings()
    {
        DrawSettingsPageHeader("资产", UiText.Get("目录、导入格式和场景图层的职责说明"));
        if (ImGui.BeginTabBar("##ProjectAssetTabs"))
        {
            if (BeginSettingsSubTab(UiText.Get("目录"), "project.asset.directory"))
            {
                ImGui.TextUnformatted(UiText.Get("项目资源目录"));
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("导入"), "project.asset.import"))
            {
                ImGui.TextUnformatted(UiText.Get("导入与导出格式"));
                ImGui.EndTabItem();
            }

            if (BeginSettingsSubTab(UiText.Get("图层"), "project.asset.layers"))
            {
                DrawLayerManager();
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    /// <summary>
    /// 项目级调色盘管理：一个项目可以拥有多个调色盘资产，项目设置只指定当前使用项。
    /// 颜色编辑、创建、切换和保存集中在这里，不再混入渲染参数页面。
    /// </summary>
    private void DrawProjectPaletteSettings()
    {
        DrawSettingsPageHeader(UiText.Get("调色盘"), UiText.Get("管理项目内的多个调色盘，并指定建模笔刷当前使用的调色盘"));
        if (_project is null)
        {
            ImGui.TextDisabled(UiText.Get("打开项目后即可管理项目调色盘。"));
            return;
        }

        var paths = EditorPalettes.EnumerateProjectPalettePaths(_project);
        if (paths.Count == 0)
        {
            ImGui.TextDisabled(UiText.Get("项目中还没有调色盘资产。"));
            ImGui.InputText(UiText.Get("新调色盘名称"), ref _newProjectPaletteName, 96, ImGuiInputTextFlags.AutoSelectAll);
            if (UiScale.Button(UiText.Get("创建默认调色盘"), 170F, 30F))
                CreateProjectPaletteAsset(VoxelPalette.Build());
            return;
        }

        var activePath = EditorPalettes.NormalizeProjectPalettePath(_projectSettings.ActivePalettePath);
        if (!paths.Contains(activePath, StringComparer.OrdinalIgnoreCase))
        {
            activePath = paths[0];
            _projectSettings.ActivePalettePath = activePath;
            _selectedProjectPalettePath = activePath;
            _ = TryLoadProjectPalette(activePath, true);
        }

        if (!paths.Contains(_selectedProjectPalettePath, StringComparer.OrdinalIgnoreCase))
            _selectedProjectPalettePath = activePath;

        ImGui.TextUnformatted(UiText.Get("当前调色盘"));
        ImGui.SetNextItemWidth(-1F);
        if (ImGui.BeginCombo("##当前项目调色盘", PaletteDisplayName(_selectedProjectPalettePath)))
        {
            foreach (var path in paths)
            {
                var selected = string.Equals(path, _selectedProjectPalettePath, StringComparison.OrdinalIgnoreCase);
                if (ImGui.Selectable(PaletteDisplayName(path), selected))
                {
                    _selectedProjectPalettePath = path;
                    TryLoadProjectPalette(path, true);
                }

                if (selected) ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGui.TextDisabled(UiText.Format($"项目配置当前指向：{_projectSettings.ActivePalettePath}"));
        ImGui.Separator();
        ImGui.InputText(UiText.Get("新调色盘名称"), ref _newProjectPaletteName, 96, ImGuiInputTextFlags.AutoSelectAll);
        if (UiScale.Button(UiText.Get("新建当前调色盘副本"), 180F, 30F))
            CreateProjectPaletteAsset(_palette);
        ImGui.SameLine();
        if (UiScale.Button(UiText.Get("保存调色盘"), 128F, 30F))
        {
            SetStatus(EditorPalettes.SaveProjectPalette(_project, _selectedProjectPalettePath, _palette)
                ? UiText.Format($"已保存调色盘：{PaletteDisplayName(_selectedProjectPalettePath)}")
                : UiText.Get("调色盘保存失败"));
        }

        ImGui.SameLine();
        if (UiScale.Button(UiText.Get("重新载入"), 112F, 30F))
            TryLoadProjectPalette(_selectedProjectPalettePath, false);

        ImGui.SameLine();
        ImGui.BeginDisabled(paths.Count <= 1);
        if (UiScale.Button(UiText.Get("删除调色盘"), 128F, 30F))
            DeleteSelectedProjectPalette(paths);
        ImGui.EndDisabled();

        ImGui.SeparatorText(UiText.Format($"颜色（{VoxelPalette.EntryCount} 色）"));
        DrawPaletteSelector();
        var paletteColor = _palette[Math.Clamp(_paletteIndex, 0, VoxelPalette.EntryCount - 1)];
        var editableColor = new Vector4(
            paletteColor.R / 255F, paletteColor.G / 255F,
            paletteColor.B / 255F, paletteColor.A / 255F);
        if (DrawColorField(UiText.Format($"编辑颜色 #{_paletteIndex}"), ref editableColor))
        {
            _palette[_paletteIndex] = new Rgba32(
                (byte)Math.Clamp((int)MathF.Round(editableColor.X * 255F), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(editableColor.Y * 255F), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(editableColor.Z * 255F), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(editableColor.W * 255F), 0, 255));
            SetStatus(UiText.Format($"已修改调色盘颜色 #{_paletteIndex}，请点击“保存调色盘”写入项目资产"));
        }
    }

    private static string PaletteDisplayName(string relativePath) =>
        Path.GetFileNameWithoutExtension(relativePath.Replace('/', Path.DirectorySeparatorChar));

    private bool TryLoadProjectPalette(string relativePath, bool activate)
    {
        if (_project is null) return false;
        var normalized = EditorPalettes.NormalizeProjectPalettePath(relativePath);
        try
        {
            _palette = PaletteFormat.Load(EditorPalettes.ProjectPaletteFilePath(_project, normalized));
            _paletteIsProjectLevel = true;
            _selectedProjectPalettePath = normalized;
            if (activate)
            {
                _projectSettings.ActivePalettePath = normalized;
                SaveProjectSettings();
            }

            _pipeline?.ResetAccumulation();
            SetStatus(UiText.Format($"已载入项目调色盘：{PaletteDisplayName(normalized)}"));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus(UiText.Format($"调色盘载入失败：{exception.Message}"));
            return false;
        }
    }

    private void CreateProjectPaletteAsset(Rgba32[] source)
    {
        if (_project is null) return;
        var name = _newProjectPaletteName.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        if (name.Length == 0) name = UiText.Get("新调色盘");
        if (!name.EndsWith(".palette", StringComparison.OrdinalIgnoreCase) &&
            !name.EndsWith(".pal", StringComparison.OrdinalIgnoreCase))
            name += ".palette";

        var relativePath = $"Palettes/{name}";
        var absolutePath = EditorPalettes.ProjectPaletteFilePath(_project, relativePath);
        if (File.Exists(absolutePath))
        {
            SetStatus(UiText.Format($"调色盘已存在：{name}"));
            return;
        }

        try
        {
            PaletteFormat.Save(absolutePath, (Rgba32[])source.Clone());
            AssetMetaStore.EnsureMeta(absolutePath);
            _selectedProjectPalettePath = relativePath;
            _projectSettings.ActivePalettePath = relativePath;
            SaveProjectSettings();
            _assetBrowser.Reset();
            TryLoadProjectPalette(relativePath, false);
            SetStatus(UiText.Format($"已创建项目调色盘：{name}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus(UiText.Format($"创建调色盘失败：{exception.Message}"));
        }
    }

    private void DeleteSelectedProjectPalette(IReadOnlyList<string> paths)
    {
        if (_project is null || paths.Count <= 1) return;
        var deletedPath = _selectedProjectPalettePath;
        var path = EditorPalettes.ProjectPaletteFilePath(_project, deletedPath);
        try
        {
            MVoxel.Core.FileEditHistory.Delete(path);
            AssetMetaStore.DeleteMeta(path);
            var next = paths.FirstOrDefault(item => !string.Equals(item, _selectedProjectPalettePath,
                StringComparison.OrdinalIgnoreCase));
            if (next is not null)
            {
                _selectedProjectPalettePath = next;
                _projectSettings.ActivePalettePath = next;
                SaveProjectSettings();
                _assetBrowser.Reset();
                TryLoadProjectPalette(next, false);
            }

            SetStatus(UiText.Format($"已删除调色盘：{PaletteDisplayName(deletedPath)}"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus(UiText.Format($"删除调色盘失败：{exception.Message}"));
        }
    }
}

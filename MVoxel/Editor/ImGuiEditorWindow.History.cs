using System.Reflection;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Editor.Settings;
using MVoxel.Project;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _historyRepeatDirection;
    private (IEditorCommand Command, bool Forward, string Warning)? _historyConfirmation;
    private bool _openHistoryConfirmation;
    /// <summary>自动化已回答，下一帧在弹窗作用域内补关弹窗</summary>
    private bool _historyConfirmationResolved;
    private bool _historyAwaitKeyRelease;
    private bool _historyPriming = true;
    private long _historySceneRevision;
    private bool _historyInitialized, _historyReplaying, _historyCommitting;
    private EditorHistoryState? _historyBefore;
    private readonly List<IEditorCommand> _historyCommands = [];
    private FileEditHistory? _fileEditHistory;
    private sealed record HistoryEnvironment(float[] Pixels, int Width, int Height);
    private HistoryEnvironment _historyEnvironment = new([], 0, 0);
    private FileEditHistory _historyFiles => _fileEditHistory ??= new FileEditHistory(AcceptsHistoryFile);

    private object HandleHistoryCommand(string method) => RunOnUi(() =>
    {
        var changed = method switch
        {
            "editor.undo" => ApplyUndo(),
            "editor.redo" => ApplyRedo(),
            _ => false,
        };
        return new
        {
            changed,
            undoCount = _voxelHistory.UndoCount,
            redoCount = _voxelHistory.RedoCount,
            undoName = _voxelHistory.PeekUndo()?.Name,
            redoName = _voxelHistory.PeekRedo()?.Name,
            pendingCommands = _historyCommands.Count,
            confirmation = _historyConfirmation is not null,
            strokeActive = _liveBrush is not null || _leftStrokeErase is not null || _pulling || _toolDragAnchor is not null,
            remoteBrush = _liveBrush?.Remote == true,
            previewCells = _liveBrush?.Cells.Count ?? 0,
            viewport = new { width = _lastVoxelViewportSize.X, height = _lastVoxelViewportSize.Y },
            targetId = _voxelEditTargetId?.ToString(),
            voxelCount = _voxelEditTargetId is { } id && _objectVoxels.TryGetWorld(id, out var world)
                ? world.OccupiedVoxelCount : (long?)null,
        };
    });

    private void DrawHistoryConfirmationDialog()
    {
        var title = UiText.Get("确认撤销或重做##HistoryWarning");
        if (_openHistoryConfirmation)
        {
            ImGui.OpenPopup(title);
            _openHistoryConfirmation = false;
        }
        if (_historyConfirmation is not { } pending)
        {
            //自动化回答后弹窗还开着，补一帧把它关掉，避免空弹窗挡住输入
            if (_historyConfirmationResolved && CenteredModal.Begin(title, ImGuiWindowFlags.AlwaysAutoResize))
            {
                _historyConfirmationResolved = false;
                ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
            return;
        }
        var displayWidth = ImGui.GetIO().DisplaySize.X;
        // 提示内容通常只有一两行，窗口宽度按字号取，过宽会把画面完全挡住
        var dialogWidth = Math.Min(ImGui.GetFontSize() * 24F, Math.Max(1F, displayWidth * .9F));
        ImGui.SetNextWindowSize(new System.Numerics.Vector2(dialogWidth, 0F), ImGuiCond.Appearing);
        ImGui.SetNextWindowSizeConstraints(new System.Numerics.Vector2(Math.Min(dialogWidth, ImGui.GetFontSize() * 16F), 0F), ImGui.GetIO().DisplaySize * .9F);
        if (!CenteredModal.Begin(title, ImGuiWindowFlags.AlwaysAutoResize)) return;
        ImGui.TextWrapped(UiText.Format($"即将{(pending.Forward ? UiText.Get("重做") : UiText.Get("撤销"))}：{pending.Command.Name}"));
        ImGui.Separator();
        var warningHeight = Math.Min(ImGui.GetIO().DisplaySize.Y * .5F,
            ImGui.CalcTextSize(pending.Warning, false, Math.Max(1F, ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ScrollbarSize)).Y + ImGui.GetStyle().WindowPadding.Y * 2F);
        ImGui.BeginChild("##HistoryWarningDetails", new System.Numerics.Vector2(0F, warningHeight), ImGuiChildFlags.Borders);
        ImGui.TextWrapped(pending.Warning);
        ImGui.EndChild();
        ImGui.Spacing();
        ImGui.TextWrapped(UiText.Get("取消将保留当前数据和历史记录。"));
        ImGui.Spacing();
        var confirm = ImGui.Button(UiText.Get("确认执行"));
        ImGui.SameLine();
        var cancel = ImGui.Button(UiText.Get("取消")) || ImGui.IsKeyPressed(ImGuiKey.Escape, false);
        ImGui.SetItemDefaultFocus();
        if (confirm || cancel)
        {
            _historyConfirmation = null;
            _historyRepeatDirection = 0;
            _undoHeldSeconds = _undoRepeatAccumulator = 0F;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
        if (confirm) ExecuteHistory(pending.Command, pending.Forward);
    }

    // 只记录用户可撤销的编辑器值；自动活动相机、停靠布局、资产选择和场景加载上下文不进入历史。
    private static readonly FieldInfo[] HistoryUiFields = new[]
    {
        nameof(_activeTool), nameof(_voxelEditTargetId), nameof(_inspectorLockedObjectId), nameof(_selectedSceneObjectId), nameof(_pinnedVoxelModelId),
        nameof(_sceneGizmoMode), nameof(_brushShape), nameof(_brushRadius), nameof(_paletteIndex), nameof(_brushEmissive), nameof(_brushMaterialSlot),
        nameof(_showGrid),
        nameof(_generatorSource), nameof(_generatorRelativePath), nameof(_generatorDirty), nameof(_paletteIsProjectLevel), nameof(_selectedProjectPalettePath),
        nameof(_sampledBrushColor), nameof(_hollowBox), nameof(_sceneSliceEnabled), nameof(_sceneSliceAxis), nameof(_slicePositions),
        nameof(_sliceMode), nameof(_sliceThickness), nameof(_slicePins), nameof(_sliceOffset),
        nameof(_sliceOblique), nameof(_sliceYaw), nameof(_slicePitch), nameof(_worldLoadFailed),
        nameof(_editingMaterialPath),
    }.Select(name => typeof(ImGuiEditorWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic))
        .Select(field => field ?? throw new InvalidOperationException(UiText.Get("撤销状态字段不存在"))).ToArray();

    private bool AcceptsHistoryFile(string path)
    {
        if (_historyReplaying) return false;
        if (string.Equals(path, SettingsStore.EditorSettingsPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, _project?.ProjectSettingsPath, StringComparison.OrdinalIgnoreCase)) return false;
        static bool Within(string path, string root) => path.StartsWith(
            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        return (_project is not null && Within(path, _project.AssetsPath)) || Within(path, AppPaths.ConfigDirectory);
    }

    private void BeginEditorHistory()
    {
        if (!_historyInitialized)
        {
            _historyInitialized = true;
            _voxelHistory.RecordHandler = command =>
            {
                if (_historyCommitting || _historyReplaying) return false;
                _historyCommands.Add(command);
                return true;
            };
            _voxelHistory.Cleared += ResetEditorHistory;
        }
        _historyBefore ??= CaptureEditorHistory(null);
    }

    private void ResetEditorHistory()
    {
        if (_liveBrush is { } stroke) EndLiveBrush(stroke, cancel: true);
        CancelShapeDrag();
        CancelPull();
        ClearPendingStroke();
        _simulatedStrokeHold = false;
        _historyRepeatDirection = 0;
        _undoHeldSeconds = _undoRepeatAccumulator = 0F;
        _historyConfirmation = null;
        _historyConfirmationResolved = false;
        _openHistoryConfirmation = false;
        foreach (var command in _historyCommands) (command as IDisposable)?.Dispose();
        _historyCommands.Clear();
        _historyFiles.Reset();
        _historyBefore = null;
        _historyPriming = true;
    }

    private EditorHistoryState CaptureEditorHistory(EditorHistoryState? previous, string? verifiedSceneJson = null)
    {
        _editingMaterial?.Normalize();
        var sameScene = previous is not null && ReferenceEquals(previous.Scene, _sceneDocument) &&
            previous.Revision == _historySceneRevision && _historyCommands.Count == 0;
        CaptureRecordingBaseline(sameScene);
        return new EditorHistoryState(_sceneDocument,
            sameScene ? previous!.SceneJson : _sceneDocument is null ? null : verifiedSceneJson ?? SceneSerializer.ToJson(_sceneDocument),
            _sceneDocument?.Objects.ToDictionary(item => item.Id) ?? [], _objectVoxels.CaptureReferences(),
            SettingsStore.Snapshot(_editorSettings), SettingsStore.Snapshot(_projectSettings),
            HistoryUiFields.Select(field => field.GetValue(this)).ToArray(), (Rgba32[])_palette.Clone(),
            new Dictionary<string, object?>(_generatorParameters), _historySceneRevision,
            _generatorAsset is null ? null : SettingsStore.Snapshot(_generatorAsset),
            _selectedSceneObjectIds.ToArray(), SettingsStore.Snapshot(_extraInspectors), _visiblePluginPanels.ToArray(),
            _editingMaterial is null ? null : SettingsStore.Snapshot(_editingMaterial),
            _assetBrowser.SelectedAssetPath, _assetBrowser.EditingAssetPath, _historyEnvironment);
    }

    private void EndEditorHistory(bool force = false)
    {
        if (_historyReplaying) return;
        BeginEditorHistory();
        TrackConfigurationChanges();
        // 截图等排队操作也会请求强制结算，不能在模型拖动尚未提交时截取中间坐标。
        if (_sceneGizmoDragging && _sceneGizmoGridDragObjectId.HasValue) return;
        if (!force && (ImGui.IsAnyItemActive() || ImGui.IsMouseDown(ImGuiMouseButton.Left) ||
            ImGui.IsMouseDown(ImGuiMouseButton.Right) || ImGui.IsMouseDown(ImGuiMouseButton.Middle) || _sceneGizmoDragging || _sceneMouseCaptured || _resetDockLayoutRequested ||
            _sceneFocusAnimation is not null || _renderFocusAnimation is not null)) return;
        var before = _historyBefore!;
        if (!_historyPriming && ReferenceEquals(before.Scene, _sceneDocument) &&
            (before.Revision != _historySceneRevision || _historyCommands.Count > 0) && before.SceneJson is not null)
        {
            using (_historyFiles.Activate()) RecordAnimationChanges();
        }
        var captureWatch = System.Diagnostics.Stopwatch.StartNew();
        var after = CaptureEditorHistory(before);
        var captureMs = captureWatch.Elapsed.TotalMilliseconds;
        if (captureMs >= 20.0) MVoxelLog.Info($"历史快照捕获耗时 {captureMs:0.0}ms");
        IEditorCommand? files;
        try { files = _historyFiles.Complete(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 磁盘操作已经落地，不能继续重试或跨过缺失的文件记录回放更早的场景。
            MVoxelLog.Error("无法保存文件撤销副本", ex);
            _voxelHistory.Clear();
            _statusText = UiText.Get("无法保存文件撤销副本，当前编辑已保留，撤销历史已重置");
            return;
        }
        var changed = before.SceneJson != after.SceneJson || HistoryUiChanged(before, after) || WorldReferencesChanged(before, after);
        if ((changed && !_historyPriming) || files is not null || _historyCommands.Count > 0 || before.SceneJson != after.SceneJson)
        {
            var created = after.Objects.Keys.Count(id => !before.Objects.ContainsKey(id));
            var removed = before.Objects.Keys.Count(id => !after.Objects.ContainsKey(id));
            var name = _historyCommands.FirstOrDefault()?.Name ?? (created > 0 && removed > 0 ? UiText.Get("导入或替换场景对象") :
                created > 0 ? UiText.Format($"创建对象（{created}）") : removed > 0 ? UiText.Format($"移除对象（{removed}）") : files is not null ? UiText.Get("资产与配置修改") :
                before.SceneJson != after.SceneJson ? UiText.Get("场景属性与层级修改") :
                before.EditorSettings != after.EditorSettings || before.ProjectSettings != after.ProjectSettings ? UiText.Get("配置修改") : UiText.Get("编辑器操作"));
            _historyCommitting = true;
            try { _voxelHistory.RecordExecuted(new EditorTransaction(this, name, before, after, _historyCommands.ToArray(), files)); }
            finally { _historyCommitting = false; }
        }
        _historyCommands.Clear();
        _historyBefore = after;
        _historyPriming = false;
    }

    private sealed record EditorHistoryState(SceneDocument? Scene, string? SceneJson,
        Dictionary<StableId, SceneObject> Objects, Dictionary<StableId, VoxelWorld> Worlds,
        string EditorSettings, string ProjectSettings, object?[] Ui, Rgba32[] Palette,
        Dictionary<string, object?> Parameters, long Revision, string? Generator,
        StableId[] SelectedSceneObjectIds, string Inspectors, string[] PluginPanels, string? Material, string AssetSelection,
        string EditingAssetPath, HistoryEnvironment Environment);

    private static bool HistoryUiChanged(EditorHistoryState before, EditorHistoryState after) =>
            before.EditorSettings != after.EditorSettings ||
            before.Generator != after.Generator || before.Inspectors != after.Inspectors ||
            !before.SelectedSceneObjectIds.SequenceEqual(after.SelectedSceneObjectIds) ||
            before.Material != after.Material || before.AssetSelection != after.AssetSelection ||
            before.EditingAssetPath != after.EditingAssetPath ||
            !ReferenceEquals(before.Environment, after.Environment) ||
            !before.PluginPanels.SequenceEqual(after.PluginPanels) ||
            before.ProjectSettings != after.ProjectSettings || !before.Ui.SequenceEqual(after.Ui) ||
            !before.Palette.SequenceEqual(after.Palette) || !before.Parameters.OrderBy(pair => pair.Key).SequenceEqual(after.Parameters.OrderBy(pair => pair.Key));

    private static bool WorldReferencesChanged(EditorHistoryState before, EditorHistoryState after) =>
        before.Worlds.Keys.Union(after.Worlds.Keys).Any(id =>
        {
            before.Worlds.TryGetValue(id, out var oldWorld);
            after.Worlds.TryGetValue(id, out var newWorld);
            return !ReferenceEquals(oldWorld, newWorld) &&
                ((oldWorld?.OccupiedVoxelCount ?? 0) > 0 || (newWorld?.OccupiedVoxelCount ?? 0) > 0);
        });

    private void RestoreHistoryScene(EditorHistoryState state)
    {
        _sceneDocument = state.Scene;
        if (state.Scene is not null && state.SceneJson is not null)
        {
            var source = SceneSerializer.LoadFromJson(state.SceneJson);
            state.Scene.SceneId = source.SceneId;
            state.Scene.FormatVersion = source.FormatVersion;
            state.Scene.Name = source.Name;
            state.Scene.Environment = source.Environment;
            if (!source.HasSerializedEnvironment) state.Scene.MarkEnvironmentMissing();
            state.Scene.LayerNames = source.LayerNames;
            state.Scene.HiddenLayerNames = source.HiddenLayerNames;
            state.Scene.SortingLayerNames = source.SortingLayerNames;
            state.Scene.Objects = source.Objects.Select(item =>
            {
                var target = state.Objects[item.Id];
                SceneObjectStateCommand.Copy(target, item);
                return target;
            }).ToList();
        }
        _objectVoxels.RestoreReferences(state.Worlds);
        // 曲线渲染器与树生成器的体素由组件参数生成，历史快照里的世界引用可能来自另一时刻；
        // 先摘掉这些对象的世界，让 RebuildObjectVoxelWorld 按恢复后的组件重新生成，
        // 否则会出现组件参数已撤销、画面上的体素却停在撤销前的情况
        if (_sceneDocument is not null)
        {
            foreach (var sceneObject in _sceneDocument.Objects)
            {
                if (GetGeneratedVoxelComponent(sceneObject) is not null) _objectVoxels.Remove(sceneObject.Id);
            }
        }
    }

    private void RestoreHistoryUi(EditorHistoryState state, bool sceneChanged, bool assetsChanged)
    {
        // 撤销或重做会恢复场景与工具状态，旧的进入绘制请求必须作废
        CancelPendingDrawModeRequest();
        if (sceneChanged) DiscardPendingSceneSettle();
        _editorSettings = SettingsStore.Restore<EditorSettingsDocument>(state.EditorSettings);
        _projectSettings = SettingsStore.Restore<ProjectSettingsDocument>(state.ProjectSettings);
        ApplyEditorSettingsToUi();
        if (_project is not null) ApplyProjectSettingsToUi();
        for (var index = 0; index < HistoryUiFields.Length; index++) HistoryUiFields[index].SetValue(this, state.Ui[index]);
        _selectedSceneObjectIds.Clear();
        _selectedSceneObjectIds.AddRange(state.SelectedSceneObjectIds);
        _palette = (Rgba32[])state.Palette.Clone();
        _editingMaterial = state.Material is null ? null : SettingsStore.Restore<MaterialAsset>(state.Material);
        if (_editingMaterial is not null) _editingMaterial.SourcePath = _editingMaterialPath;
        if (!ReferenceEquals(_historyEnvironment, state.Environment))
        {
            _historyEnvironment = state.Environment;
            _pipeline?.SetEnvironment(state.Environment.Pixels, state.Environment.Width, state.Environment.Height);
        }
        _generatorParameters.Clear();
        foreach (var pair in state.Parameters) _generatorParameters.Add(pair.Key, pair.Value);
        var generatorChanged = (_generatorAsset is null ? null : SettingsStore.Snapshot(_generatorAsset)) != state.Generator;
        _generatorAsset = state.Generator is null ? null : SettingsStore.Restore<GeneratorAsset>(state.Generator);
        if (generatorChanged && _generatorAsset is not null) DescribeGeneratorForUi(_generatorAsset);
        if (_generatorAsset is null) _generatorDefinition = null;
        _requestedCenterTab = _centerTab;
        _extraInspectors.Clear();
        _extraInspectors.AddRange(SettingsStore.Restore<List<ExtraInspector>>(state.Inspectors));
        _visiblePluginPanels.Clear();
        foreach (var panel in state.PluginPanels) _visiblePluginPanels.Add(panel);
        _lastEditorSettingsSnapshot = state.EditorSettings;
        _lastProjectSettingsSnapshot = state.ProjectSettings;
        QueueConfigurationAutoSave();
        EditorPalette.ReloadThemes();
        EditorPalette.ApplyTheme(_editorSettings.Theme);
        ApplyImGuiStyle();
        _voxelModelReferenceCacheRoot = null;
        _assetPreviewPath = string.Empty;
        _assetBrowser.SelectAsset(state.AssetSelection);
        _assetBrowser.EditingAssetPath = state.EditingAssetPath;
        _prefabCache.Clear();
        if (assetsChanged) ReloadMaterialTable();
        _selectedVoxel = null;
        _sceneGizmoDragging = false;
        _toolDragAnchor = null;
        _toolDragCurrent = null;
        _toolDragTargetId = null;
        _sceneFocusAnimation = null;
        _renderFocusAnimation = null;
        if (sceneChanged) RebuildObjectVoxelWorld();
        ResetAfterVoxelTransform();
    }

    private sealed class EditorTransaction(ImGuiEditorWindow editor, string name, EditorHistoryState before,
        EditorHistoryState after, IEditorCommand[] commands, IEditorCommand? files) : IEditorCommand, IDisposable, IHistoryWarning
    {
        public string Name => name;
        public string? GetWarning(bool forward)
        {
            var warnings = new List<string>();
            if (files is IHistoryWarning warning && warning.GetWarning(forward) is { } fileWarning) warnings.Add(fileWarning);
            foreach (var child in commands.OfType<IHistoryWarning>())
                if (child.GetWarning(forward) is { } childWarning) warnings.Add(childWarning);
            var source = forward ? before : after;
            var target = forward ? after : before;
            var removed = source.Objects.Keys.Count(id => !target.Objects.ContainsKey(id));
            if (removed > 0) warnings.Add(UiText.Format($"此操作会从场景移除 {removed} 个对象及其组件和模型数据。"));
            // 体素数据的撤销重做属于日常编辑，直接用新的世界引用覆盖旧引用即可，不再弹窗确认；
            // 只有对象增删和磁盘文件冲突这类真正不可逆的后果才需要提醒。
            return warnings.Count == 0 ? null : string.Join("\n\n", warnings);
        }
        public void Execute() => Apply(true);
        public void Undo() => Apply(false);
        // 只有仍绑定在原模型上的普通笔划可以直接回放。跨场景、资产和录制事务保留完整恢复。
        private bool CanReplayStrokes()
        {
            if (files is not null || commands.Length == 0 || before.Scene is null ||
                editor._sceneDocument != before.Scene || before.Scene != after.Scene ||
                editor._voxelAssetsChangedDuringSession.Count != 0 || HistoryUiChanged(before, after) ||
                before.Objects.Count != after.Objects.Count || WorldReferencesChanged(before, after)) return false;
            foreach (var command in commands)
            {
                if (command is not VoxelStrokeCommand { IncrementalTarget: { } id } stroke ||
                    !before.Worlds.TryGetValue(id, out var world) || world != stroke.EditedWorld ||
                    !editor._objectVoxels.TryGetWorld(id, out var current) || current != world ||
                    !before.Objects.TryGetValue(id, out var obj) || !after.Objects.TryGetValue(id, out var other) ||
                    obj != other || !before.Scene.Objects.Contains(obj)) return false;
            }
            return true;
        }

        private void Apply(bool forward)
        {
            using var suspended = FileEditHistory.Suspend();
            var direct = CanReplayStrokes();
            string? verifiedSceneJson = null;
            var target = forward ? after : before;
            var completed = new List<IEditorCommand>();
            var filesApplied = false;
            var sceneChanged = before.SceneJson != after.SceneJson || commands.Any(command => command is VoxelStrokeCommand or SceneObjectStateCommand) ||
                WorldReferencesChanged(before, after);
            var assetsChanged = files is not null || commands.Any(command => command is IHistoryWarning);
            try
            {
                editor._historyReplaying = true;
                MVoxelLog.Info($"历史恢复：{commands.Length} 条命令，增量笔划={direct}");
                // Check/restore disk first; conflicts cannot leave model state half-reverted.
                if (files is not null) { if (forward) files.Execute(); else files.Undo(); filesApplied = true; }
                // New/deleted objects must exist while the retained voxel callbacks run.
                if (sceneChanged && !direct) editor.RestoreHistoryScene(after);
                if (sceneChanged && !direct && editor._sceneDocument is not null)
                    foreach (var item in before.Objects.Values.Where(item => !after.Objects.ContainsKey(item.Id)))
                        editor._sceneDocument.Objects.Add(item);
                foreach (var command in forward ? commands : commands.Reverse())
                {
                    // 笔划先写格子再通知合成世界，回调异常时也必须逆转已写入的格子。
                    if (command is VoxelStrokeCommand { IncrementalTarget: not null } stroke)
                    {
                        completed.Add(stroke);
                        stroke.Apply(forward, notify: direct);
                    }
                    else
                    {
                        if (forward) command.Execute(); else command.Undo();
                        completed.Add(command);
                    }
                }
                // 缩放烘焙等操作可能同时修改了组件，核对序列化结果后再决定是否跳过全量恢复。
                if (direct && SceneSerializer.ToJson(editor._sceneDocument!) == target.SceneJson)
                {
                    verifiedSceneJson = target.SceneJson;
                    editor.CancelPendingDrawModeRequest();
                    editor._selectedVoxel = null;
                    editor._brushPreview = null;
                    editor._renderViewNeedsInitialRender = true;
                    editor.MarkSceneDocumentDirty();
                    return;
                }
                if (sceneChanged) editor.RestoreHistoryScene(target);
                if (sceneChanged) editor.RefreshEditedVoxelAssetsAfterHistory();
                editor.RestoreHistoryUi(target, sceneChanged, assetsChanged);
                if (sceneChanged)
                    editor.MarkSceneDocumentDirty();

            }
            catch
            {
                verifiedSceneJson = null;
                // 发生异常时不再次触发失败的合成回调，数据回滚后只重建一次。
                foreach (var command in completed.AsEnumerable().Reverse())
                {
                    if (command is VoxelStrokeCommand { IncrementalTarget: not null } stroke)
                        stroke.Apply(!forward, notify: false);
                    else if (forward) command.Undo();
                    else command.Execute();
                }
                if (filesApplied) { if (forward) files!.Undo(); else files!.Execute(); }
                if (sceneChanged) editor.RestoreHistoryScene(forward ? before : after);
                editor.RestoreHistoryUi(forward ? before : after, sceneChanged, assetsChanged);
                throw;
            }
            finally
            {
                editor._historyReplaying = false;
                try { editor._historyBefore = editor.CaptureEditorHistory(null, verifiedSceneJson); }
                catch (Exception exception)
                {
                    // 命令已经完成，快照失败不能使同一条命令留在原栈并再次执行。
                    editor._historyBefore = null;
                    MVoxelLog.Error("历史基线捕获失败，将在下一帧重建", exception);
                }
            }
        }
        public void Dispose()
        {
            foreach (var command in commands) (command as IDisposable)?.Dispose();
            (files as IDisposable)?.Dispose();
        }
    }
}

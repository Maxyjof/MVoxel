using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Project;
using MVoxel.Editor.Assets;
using MVoxel.Core;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private string _timelineAssetPath = string.Empty;
    private TimelineAsset _timelineAsset = new();
    private int _timelineFrame;
    private bool _timelineWeatherPlaying;
    private double _timelineWeatherFrame;
    private string _timelineSavedState = JsonSerializer.Serialize(new TimelineAsset());
    private bool _timelineCloseConfirmation;
    /// <summary>确认框已得到结论，等待在弹窗作用域内关闭</summary>
    private bool _timelineConfirmationResolved;
    /// <summary>取消时保留时间轴窗口，不执行后续动作</summary>
    private bool _timelineConfirmationKeepWindow;
    private Action? _afterTimelineConfirmation;
    private bool TimelineIsDirty => TimelineState != _timelineSavedState;

    /// <summary>时间轴绝对时间约定：第0帧为0秒，采样时刻等于帧号除以时间轴帧率</summary>
    private static float TimelineSampleTime(TimelineAsset timeline, int frame) =>
        frame / (float)Math.Max(1, timeline.FrameRate);

    private float TimelineWeatherTime => TimelineSampleTime(_timelineAsset, _timelineFrame);

    /// <summary>当前预览或截图使用的统一采样时刻，水面、雾噪声与天气共用</summary>
    private float CurrentSamplingTime =>
        _capturePath is not null ? _captureWeatherTime : _animationPreviewTime ?? TimelineWeatherTime;

    /// <summary>当前预览或截图使用的水面采样时刻，截图按指定时间轴帧对齐</summary>
    private float CurrentWaterSamplingTime =>
        _capturePath is not null ? _captureWaterTime : _animationPreviewTime ?? TimelineWeatherTime;

    private void ResetTimelineWeather()
    {
        _timelineAssetPath = string.Empty;
        _timelineAsset = new TimelineAsset();
        ResetTimelineEditing();
        _timelineFrame = 0;
        _timelineWeatherFrame = 0;
        _timelineWeatherPlaying = false;
        _timelineSavedState = _timelineState = JsonSerializer.Serialize(_timelineAsset);
        _timelineCloseConfirmation = false;
        _afterTimelineConfirmation = null;
    }

    private void ConfirmTimelineChangesBefore(Action continuation)
    {
        _afterTimelineConfirmation = continuation;
        _timelineWeatherPlaying = false;
        _showTimelineWindow = true;
        _timelineCloseConfirmation = true;
        //新的确认从干净状态开始
        _timelineConfirmationResolved = false;
        _timelineConfirmationKeepWindow = false;
    }

    private void FinishTimelineConfirmation()
    {
        var continuation = _afterTimelineConfirmation;
        _afterTimelineConfirmation = null;
        _showTimelineWindow = false;
        if (continuation is not null) _pendingActions.Enqueue(continuation);
    }

    /// <summary>保存时间轴后继续；path 为明确目标，saveAs 为让用户选择位置</summary>
    private bool TryConfirmTimelineSave(bool saveAs = false, string? path = null, bool overwrite = false)
    {
        var saved = path is null ? SaveTimelineAsset(saveAs) : SaveTimelineAsset(saveAs: true, explicitPath: path, allowOverwrite: overwrite);
        if (!saved) return false;
        //只有确实存在待处理确认时才登记结论，避免污染后续弹窗
        if (_afterTimelineConfirmation is not null || _timelineCloseConfirmation)
        {
            _timelineConfirmationResolved = true;
            _timelineConfirmationKeepWindow = false;
        }
        return true;
    }

    /// <summary>放弃时间轴修改并继续原操作</summary>
    private void ConfirmTimelineDiscard()
    {
        var continuation = _afterTimelineConfirmation;
        var open = _timelineCloseConfirmation;
        ResetTimelineWeather();
        _afterTimelineConfirmation = continuation;
        _timelineCloseConfirmation = open;
        _timelineConfirmationResolved = true;
        _timelineConfirmationKeepWindow = false;
    }

    /// <summary>取消本次操作，保留时间轴窗口与修改</summary>
    private void CancelTimelineConfirmation()
    {
        _afterTimelineConfirmation = null;
        _timelineConfirmationResolved = true;
        _timelineConfirmationKeepWindow = true;
    }

    private void RequestTimelineSwitch(string relativePath, bool forceReload = false)
    {
        _showTimelineWindow = true;
        if (!forceReload && string.Equals(relativePath, _timelineAssetPath, StringComparison.OrdinalIgnoreCase)) return;
        void Switch()
        {
            _showTimelineWindow = true;
            if (string.IsNullOrWhiteSpace(relativePath)) ResetTimelineWeather();
            else LoadTimelineAsset(relativePath);
        }
        if (TimelineIsDirty) ConfirmTimelineChangesBefore(Switch);
        else Switch();
    }

    /// <summary>关闭时间轴：有未保存修改时先弹确认，避免直接丢掉改动</summary>
    private void CloseTimelineWindow()
    {
        if (TimelineIsDirty)
        {
            ConfirmTimelineChangesBefore(() => { });
            return;
        }

        _timelineWeatherPlaying = false;
        _showTimelineWindow = false;
    }

    private void DrawTimelineWindow()
    {
        if (!_showTimelineWindow) return;
        ImGui.SetNextWindowSize(Vector2.Min(new Vector2(49, 30) * ImGui.GetFontSize(), ImGui.GetIO().DisplaySize * .9F), ImGuiCond.FirstUseEver);
        if (_applyPreset && _layoutPreset == LayoutPreset.Timeline) ImGui.SetNextWindowFocus();
        if (_timelineCloseConfirmation)
        {
            //确认框在时间轴窗口内，关窗或退出时把它显式抬到前面，避免提示被其他面板挡住
            ImGui.SetNextWindowCollapsed(false, ImGuiCond.Always);
            ImGui.SetNextWindowFocus();
        }
        if (!BeginToolWindow(UiText.Get("时间轴##TimelineWindow"), PanelWindowFlags, CloseTimelineWindow))
        {
            ImGui.End();
            return;
        }
        if (_project is null)
        {
            ImGui.TextDisabled(UiText.Get("请先打开项目"));
            ImGui.End();
            return;
        }

        if (ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
            _timelineFocusedFrame = ImGui.GetFrameCount();
        DrawTimelineToolbar();
        DrawTimelineTracks();
        DrawTimelineInspector();
        if (!ImGui.IsAnyItemActive()) _timelineCoalescing = false;
        if (_timelineCloseConfirmation)
        {
            ImGui.OpenPopup(UiText.Get("保存时间轴修改？##TimelineClose"));
            _timelineCloseConfirmation = false;
        }
        if (CenteredModal.Begin(UiText.Get("保存时间轴修改？##TimelineClose"), ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.TextUnformatted(UiText.Get("时间轴有未保存的修改，继续前是否保存？"));
            if (ImGui.Button(UiText.Get("保存"))) TryConfirmTimelineSave();
            ImGui.SameLine();
            if (ImGui.Button(UiText.Get("另存为"))) TryConfirmTimelineSave(saveAs: true);
            ImGui.SameLine();
            if (ImGui.Button(UiText.Get("不保存"))) ConfirmTimelineDiscard();
            ImGui.SameLine();
            if (ImGui.Button(UiText.Get("取消"))) CancelTimelineConfirmation();
            //按钮只登记结果，弹窗在本帧作用域内统一关闭并执行后续动作
            if (_timelineConfirmationResolved)
            {
                _timelineConfirmationResolved = false;
                ImGui.CloseCurrentPopup();
                if (_timelineConfirmationKeepWindow) _timelineConfirmationKeepWindow = false;
                else FinishTimelineConfirmation();
            }
            ImGui.EndPopup();
        }
        //Esc 或点外部关闭弹窗按取消处理，避免确认状态一直挂着
        if (_afterTimelineConfirmation is not null && !_timelineCloseConfirmation && !_timelineConfirmationResolved &&
            !ImGui.IsPopupOpen(UiText.Get("保存时间轴修改？##TimelineClose")))
            _afterTimelineConfirmation = null;
        ImGui.End();
    }

    private void LoadTimelineAsset(string relativePath)
    {
        if (_project is null) return;
        try
        {
            var fullPath = ResolveTimelinePath(relativePath);
            var loaded = JsonSerializer.Deserialize<TimelineAsset>(File.ReadAllText(fullPath), TimelineAutomationJson)
                ?? throw new InvalidDataException(UiText.Get("时间轴内容为空"));
            loaded.Normalize();
            _timelineAsset = loaded;
            ResetTimelineEditing();
            StopAnimationPreview();
            _timelineAssetPath = Path.GetRelativePath(_project.AssetsPath, fullPath).Replace('\\', '/');
            _timelineFrame = Math.Clamp(_timelineFrame, 0, _timelineAsset.LengthFrames);
            _timelineWeatherFrame = _timelineFrame;
            _timelineWeatherPlaying = false;
            _timelineSavedState = _timelineState = JsonSerializer.Serialize(_timelineAsset);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            SetStatus(UiText.Format($"加载时间轴失败：{exception.Message}"));
        }
    }

    private bool SaveTimelineAsset(bool saveAs = false, string? explicitPath = null, bool allowOverwrite = false)
    {
        if (_project is null) return false;
        try
        {
            string fullPath;
            //临时时间轴或显式另存时先确定位置，保存后后续保存沿用新路径
            var newAsset = saveAs || string.IsNullOrWhiteSpace(_timelineAssetPath) || !string.IsNullOrWhiteSpace(explicitPath);
            if (newAsset)
            {
                if (!string.IsNullOrWhiteSpace(explicitPath))
                {
                    //自动化给出明确目标，存在冲突时要求显式覆盖
                    fullPath = Path.GetFullPath(explicitPath, _project.AssetsPath);
                    if (!fullPath.EndsWith(".mvtimeline.json", StringComparison.OrdinalIgnoreCase)) fullPath += ".mvtimeline.json";
                    var currentFullPath = string.IsNullOrWhiteSpace(_timelineAssetPath)
                        ? null
                        : Path.GetFullPath(Path.Combine(_project.AssetsPath, _timelineAssetPath.Replace('/', Path.DirectorySeparatorChar)));
                    if (File.Exists(fullPath) && !allowOverwrite &&
                        !string.Equals(fullPath, currentFullPath, StringComparison.OrdinalIgnoreCase))
                    {
                        SetStatus(UiText.Get("目标时间轴已存在，如需覆盖请传 overwrite=true"));
                        return false;
                    }
                }
                else
                {
                    var suggestedName = string.IsNullOrWhiteSpace(_timelineAssetPath)
                        ? "时间轴.mvtimeline.json" : Path.GetFileName(_timelineAssetPath);
                    var selected = NativeDialogs.SaveFile(UiText.Get("保存时间轴资产"), UiText.Get("时间轴资产\0*.mvtimeline.json\0全部文件\0*.*\0\0"), "",
                        suggestedName);
                    if (string.IsNullOrWhiteSpace(selected)) return false;
                    fullPath = Path.GetFullPath(selected);
                    if (!fullPath.EndsWith(".mvtimeline.json", StringComparison.OrdinalIgnoreCase))
                    {
                        fullPath += ".mvtimeline.json";
                        if (File.Exists(fullPath))
                        {
                            SetStatus(UiText.Get("目标时间轴已存在，请使用完整文件名重新选择并确认覆盖"));
                            return false;
                        }
                    }
                }
                var root = Path.GetFullPath(_project.AssetsPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    SetStatus(UiText.Get("时间轴资产必须保存在当前项目的 Assets 文件夹内"));
                    return false;
                }
            }
            else fullPath = ResolveTimelinePath(_timelineAssetPath);
            var savedTimeline = JsonSerializer.Deserialize<TimelineAsset>(JsonSerializer.Serialize(_timelineAsset))
                ?? throw new InvalidDataException(UiText.Get("无法复制时间轴"));
            savedTimeline.Normalize();
            //另存为新资产时用文件名作为时间轴名称，避免出现一堆同名“时间轴”
            if (newAsset)
            {
                var name = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(fullPath));
                if (!string.IsNullOrWhiteSpace(name)) savedTimeline.Name = name;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            AtomicFile.WriteText(fullPath, JsonSerializer.Serialize(savedTimeline, new JsonSerializerOptions { WriteIndented = true }));
            AssetMetaStore.EnsureMeta(fullPath);
            _timelineAsset = savedTimeline;
            _timelineCoalescing = false;
            _timelineAssetPath = Path.GetRelativePath(_project.AssetsPath, fullPath).Replace('\\', '/');
            _timelineSavedState = _timelineState = JsonSerializer.Serialize(_timelineAsset);
            SetStatus(UiText.Format($"已保存时间轴：{_timelineAssetPath}"));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            SetStatus(UiText.Format($"保存时间轴失败：{exception.Message}"));
            return false;
        }
    }
}

using System.Numerics;
using ImGuiNET;
using MVoxel.Editor.Settings;
using MVoxel.Animation;
using MVoxel.Rendering;
using MVoxel.Scene;

namespace MVoxel.Editor;

/// <summary>
/// 渲染窗口的画面比例与输出分辨率选择。两者都按项目管理，
/// 比例决定视图里留黑边的有效矩形，分辨率决定实际渲染与导出像素数。
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    private bool _showFramePresetManager;
    private bool _showExportDialog;
    private TimelineAsset? _clipExport;
    private int _clipOutputRate = AnimationClip.DefaultFrameRate;
    private SceneDocument? _clipExportScene;

    private void OpenClipVideoExport(SceneObject root, AnimationComponentData animation, AnimationClip clip)
    {
        if (_projectSettings is null) return;
        _clipExportScene = _sceneDocument;
        _clipExport = new TimelineAsset
        {
            Name = clip.Name, FrameRate = clip.FrameRate, LengthFrames = clip.LengthFrames,
            Clips = [new TimelineClipPlacement
            {
                ObjectId = root.Id.ToString(), ClipAsset = animation.ClipAsset, EndFrame = clip.LengthFrames
            }]
        };
        _projectSettings.ExportDialogFormat = "video";
        _clipOutputRate = clip.FrameRate;
        _showExportDialog = true;
    }

    /// <summary>
    /// 绘制渲染窗口顶部的画面比例与分辨率选择器
    /// </summary>
    private void DrawRenderFrameSelector()
    {
        if (_projectSettings is not { } settings) return;

        // 接在渲染相机选择器后面，两者共处工具栏同一行
        ImGui.SameLine(0F, 18F);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(UiText.Get("画面比例"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120F);
        var aspectName = settings.FindAspectPreset()?.Name ?? UiText.Get("自由");
        if (ImGui.BeginCombo("##RenderAspectCombo", aspectName))
        {
            if (ImGui.Selectable(UiText.Get("自由"), settings.RenderAspectPresetId.Length == 0))
            {
                settings.RenderAspectPresetId = string.Empty;
                ApplyRenderFrameChange();
            }

            foreach (var preset in settings.RenderAspectPresets)
            {
                if (!ImGui.Selectable(preset.Name, preset.Id == settings.RenderAspectPresetId)) continue;
                settings.RenderAspectPresetId = preset.Id;
                ApplyRenderFrameChange();
            }

            ImGui.EndCombo();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("自由比例铺满视图，选定比例后视图按该比例留黑边"));

        ImGui.SameLine();
        if (ImGui.Button(UiText.Get("管理##RenderFramePresets"))) _showFramePresetManager = true;

        if (_showFramePresetManager) DrawFramePresetManager(settings);
    }

    /// <summary>
    /// 按导出对话框里的设置算出实际出图尺寸：自定义宽高优先，其次预设分辨率，
    /// 都没选就按当前画面比例从视图尺寸推算。
    /// </summary>
    private (Vector2 Size, float Scale) ResolveExportCanvas()
    {
        var viewport = _lastRenderViewportSize.X > 0 && _lastRenderViewportSize.Y > 0
            ? _lastRenderViewportSize
            : new Vector2(1280, 720);
        if (_projectSettings is { } settings)
        {
            if (settings.ExportDialogCustomSize)
                return (new Vector2(settings.ExportDialogWidth, settings.ExportDialogHeight), 1F);
            if (settings.RenderResolutionPresets.FirstOrDefault(preset =>
                    preset.Id == settings.ExportDialogResolutionId) is { } preset)
                return (new Vector2(preset.Width, preset.Height), 1F);
        }

        return (ResolveRenderFrameRect(viewport).Size, MathF.Max(0.5F, ImGui.GetIO().DisplayFramebufferScale.X));
    }

    /// <summary>
    /// 导出对话框：格式、比例、分辨率；确认后按这些设置入队，下次打开沿用上次的选择
    /// </summary>
    private void DrawExportDialog()
    {
        if (!_showExportDialog || _clipExportScene != _sceneDocument)
        {
            _clipExport = null;
            _clipExportScene = null;
            if (!_showExportDialog) return;
        }
        if (_projectSettings is not { } settings)
        {
            _showExportDialog = false;
            return;
        }

        // 图像和视频参数高度不同，切换时按内容重新布局。
        ImGui.SetNextWindowSize(new Vector2(Math.Min(ImGui.GetFontSize() * (settings.ExportDialogFormat == "video" ? 36 : 30), ImGui.GetIO().DisplaySize.X * .9F), 0F), ImGuiCond.Always);
        var display = ImGui.GetIO().DisplaySize;
        ImGui.SetNextWindowSizeConstraints(Vector2.Zero, new Vector2(display.X * .95F, display.Y * .90F));
        if (!ImGui.Begin(UiText.Get("导出"), ref _showExportDialog, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize))
        {
            ImGui.End();
            return;
        }

        ImGui.TextUnformatted(UiText.Get("导出类型"));
        if (ImGui.RadioButton(UiText.Get("图像"), settings.ExportDialogFormat != "video")) settings.ExportDialogFormat = "png";
        ImGui.SameLine();
        if (ImGui.RadioButton(UiText.Get("视频"), settings.ExportDialogFormat == "video")) settings.ExportDialogFormat = "video";
        if (settings.ExportDialogFormat == "video")
        {
            ImGui.TextDisabled(UiText.Get("按时间轴逐帧渲染并编码 MP4。"));
            var direct = _clipExport;
            ImGui.SetNextItemWidth(-1F);
            var timelineLabel = direct is not null ? UiText.Format($"动画片段 · {direct.Name}") :
                string.IsNullOrWhiteSpace(settings.ExportDialogTimelineAsset) ? UiText.Get("当前时间轴") : settings.ExportDialogTimelineAsset;
            if (ImGui.BeginCombo("##ExportTimeline", timelineLabel))
            {
                try
                {
                    if (ImGui.Selectable(UiText.Get("当前时间轴"), direct is null && string.IsNullOrWhiteSpace(settings.ExportDialogTimelineAsset)))
                    {
                        _clipExport = direct = null;
                        settings.ExportDialogTimelineAsset = string.Empty;
                    }
                    if (ImGui.IsWindowAppearing()) _timelinePaths = FindTimelineAssets(false);
                    foreach (var timeline in _timelinePaths)
                    {
                        if (!ImGui.Selectable(timeline, direct is null && timeline == settings.ExportDialogTimelineAsset)) continue;
                        _clipExport = direct = null;
                        settings.ExportDialogTimelineAsset = timeline;
                    }
                }
                catch (Exception ex) when (AnimationEditError(ex)) { ImGui.TextWrapped(ex.Message); }
                finally { ImGui.EndCombo(); }
            }
            var frameRate = direct is not null ? _clipOutputRate : settings.ExportDialogVideoFrameRate;
            if (InlineInt(UiText.Get("视频帧率"), ref frameRate, 1, 1, 240))
            {
                frameRate = Math.Clamp(frameRate, 1, 240);
                if (direct is not null) _clipOutputRate = frameRate;
                else settings.ExportDialogVideoFrameRate = frameRate;
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("视频帧率，时长由所选时间轴决定"));
            if (direct is not null || string.IsNullOrWhiteSpace(settings.ExportDialogTimelineAsset))
            {
                var source = direct ?? _timelineAsset;
                if (direct is not null) ImGui.TextDisabled(UiText.Get("按片段原速正向导出一次"));
                var frames = (long)Math.Ceiling(source.LengthFrames * (double)frameRate /
                    Math.Max(1, source.FrameRate));
                ImGui.TextDisabled(UiText.Format($"当前时间轴将渲染 {frames} 帧，约 {frames / (double)Math.Max(1, frameRate):0.00} 秒"));
            }
            if (direct is null && string.IsNullOrWhiteSpace(settings.ExportDialogTimelineAsset) && TimelineIsDirty)
                ImGui.TextDisabled(UiText.Get("当前时间轴有未保存修改，导出使用窗口中的最新内容"));
            DrawVideoDenoiseSettings(settings.ExportRenderSettings, dialog: true);
            DrawFilmSettings(settings.Film);
        }
        else
        {
            ImGui.TextUnformatted(UiText.Get("图像格式"));
            foreach (var (id, label) in new[] { ("png", UiText.Get("当前相机 · PNG")), ("hdr", UiText.Get("当前相机 · HDR")),
                         ("exr", UiText.Get("当前相机 · EXR")), ("all", UiText.Get("全部相机 · PNG")) })
                if (ImGui.RadioButton(label, settings.ExportDialogFormat == id)) settings.ExportDialogFormat = id;

            if (settings.ExportDialogFormat is "png" or "exr" or "all")
                DrawStillDenoiseOptions(settings.ExportDialogFormat == "exr");
        }

        ImGui.Separator();
        ImGui.TextUnformatted(UiText.Get("画面比例"));
        ImGui.SetNextItemWidth(-1F);
        var aspectName = settings.FindAspectPreset()?.Name ?? UiText.Get("自由（跟随视图）");
        if (ImGui.BeginCombo("##ExportAspectCombo", aspectName))
        {
            if (ImGui.Selectable(UiText.Get("自由（跟随视图）"), settings.RenderAspectPresetId.Length == 0))
            {
                settings.RenderAspectPresetId = string.Empty;
                ApplyRenderFrameChange();
            }

            foreach (var preset in settings.RenderAspectPresets)
            {
                if (!ImGui.Selectable(preset.Name, preset.Id == settings.RenderAspectPresetId)) continue;
                settings.RenderAspectPresetId = preset.Id;
                ApplyRenderFrameChange();
            }

            ImGui.EndCombo();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.Get("同时改变渲染视图取景，便于边调边看"));

        ImGui.TextUnformatted(UiText.Get("分辨率"));
        ImGui.SetNextItemWidth(-1F);
        var selectedResolution = settings.RenderResolutionPresets
            .FirstOrDefault(preset => preset.Id == settings.ExportDialogResolutionId);
        var resolutionLabel = settings.ExportDialogCustomSize
            ? UiText.Format($"自定义 {settings.ExportDialogWidth} × {settings.ExportDialogHeight}")
            : selectedResolution?.Name ?? UiText.Get("按比例从视图推算");
        if (ImGui.BeginCombo("##ExportResolutionCombo", resolutionLabel))
        {
            if (ImGui.Selectable(UiText.Get("按比例从视图推算"), !settings.ExportDialogCustomSize && selectedResolution is null))
            {
                settings.ExportDialogCustomSize = false;
                settings.ExportDialogResolutionId = string.Empty;
            }

            foreach (var preset in settings.RenderResolutionPresets)
            {
                var selected = !settings.ExportDialogCustomSize && preset.Id == settings.ExportDialogResolutionId;
                if (!ImGui.Selectable(preset.Name, selected)) continue;
                settings.ExportDialogCustomSize = false;
                settings.ExportDialogResolutionId = preset.Id;
            }

            if (ImGui.Selectable(UiText.Get("自定义"), settings.ExportDialogCustomSize))
            {
                settings.ExportDialogCustomSize = true;
                // 从当前推算值起步，避免一上来就是占位数字
                var (current, currentScale) = ResolveExportCanvas();
                settings.ExportDialogWidth = Math.Clamp((int)(current.X * currentScale), 16, 8192);
                settings.ExportDialogHeight = Math.Clamp((int)(current.Y * currentScale), 16, 8192);
            }

            ImGui.EndCombo();
        }

        if (settings.ExportDialogCustomSize)
        {
            ImGui.SetNextItemWidth(110F);
            var width = settings.ExportDialogWidth;
            if (InlineInt(UiText.Get("宽"), ref width, 1, 16, 8192)) settings.ExportDialogWidth = Math.Clamp(width, 16, 8192);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110F);
            var height = settings.ExportDialogHeight;
            if (InlineInt(UiText.Get("高"), ref height, 1, 16, 8192)) settings.ExportDialogHeight = Math.Clamp(height, 16, 8192);
        }

        var (canvas, canvasScale) = ResolveExportCanvas();
        ImGui.TextDisabled(UiText.Format($"输出 {(int)(canvas.X * canvasScale)} × {(int)(canvas.Y * canvasScale)} 像素"));
        if (settings.ExportDialogFormat == "video")
        {
            ImGui.TextDisabled(UiText.Get("MP4 · H.264，宽高需为偶数。"));
        }
        else if (settings.ExportDialogFormat == "all")
            ImGui.TextDisabled(UiText.Get("每个相机各出一张，尺寸同上，构图按各自相机取景"));

        ImGui.Separator();
        // 导出入口与工具栏、批量相机、视频共用同一可用性判定，排队与立即出图分开提示
        var exportGate = EvaluateExportGate(settings.ExportRenderSettings);
        ImGui.BeginDisabled(!exportGate.CanQueue);
        if (UiScale.Button(UiText.Get("导出"), 110F, 0F))
        {
            SaveProjectSettings();
            if (settings.ExportDialogFormat == "video")
            {
                var timeline = _clipExport ?? (string.IsNullOrWhiteSpace(settings.ExportDialogTimelineAsset)
                    ? _timelineAsset : LoadTimelineRuntimeAsset(settings.ExportDialogTimelineAsset));
                if (timeline is null)
                {
                    SetStatus(UiText.Get("时间轴资产无法读取，请重新选择"));
                    ImGui.EndDisabled();
                    ImGui.End();
                    return;
                }
                var outputPath = NativeDialogs.SaveFile(UiText.Get("保存视频"), UiText.Get("MP4 视频\0*.mp4\0\0"), "mp4", UiText.Format($"视频-{DateTime.Now:yyyyMMdd-HHmmss}.mp4"));
                if (string.IsNullOrWhiteSpace(outputPath)) { ImGui.EndDisabled(); ImGui.End(); return; }
                var export = StartVideoExport(outputPath, timeline, _clipExport is not null ? _clipOutputRate : settings.ExportDialogVideoFrameRate,
                    _clipExport is not null || string.IsNullOrWhiteSpace(settings.ExportDialogTimelineAsset) ? null : settings.ExportDialogTimelineAsset);
                if (!export.Started) { ImGui.EndDisabled(); ImGui.End(); return; }
            }
            else
            {
                SubmitDialogImage();
            }

            _showExportDialog = false;
        }
        ImGui.EndDisabled();
        if (!exportGate.CanQueue)
        {
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(exportGate.Reason);
            ImGui.PushTextWrapPos(0F);
            ImGui.TextDisabled(exportGate.Reason);
            ImGui.PopTextWrapPos();
        }
        else if (exportGate.Availability == GpuExportAvailability.QueueOnly)
        {
            ImGui.PushTextWrapPos(0F);
            ImGui.TextDisabled(exportGate.Reason);
            ImGui.PopTextWrapPos();
        }

        ImGui.SameLine();
        if (UiScale.Button(UiText.Get("取消"), 110F, 0F)) _showExportDialog = false;

        ImGui.End();
    }

    /// <summary>
    /// 预设管理弹窗：比例与分辨率两张列表，支持改名、改数值、排序与删除
    /// </summary>
    private void DrawFramePresetManager(ProjectSettingsDocument settings)
    {
        ImGui.SetNextWindowPos(ImGui.GetIO().DisplaySize * .5F, ImGuiCond.FirstUseEver, new Vector2(.5F, .5F));
        ImGui.SetNextWindowSize(new Vector2(460F, 520F), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin(UiText.Get("画面比例与分辨率"), ref _showFramePresetManager))
        {
            ImGui.End();
            return;
        }

        DrawPresetSection(UiText.Get("比例"), settings.RenderAspectPresets, isAspect: true, ref settings.RenderAspectPresetId);
        ImGui.Separator();
        DrawPresetSection(UiText.Get("分辨率"), settings.RenderResolutionPresets, isAspect: false,
            ref settings.RenderResolutionPresetId);

        ImGui.End();
    }

    /// <summary>
    /// 单张预设列表：每行改名、改数值、上移下移与删除
    /// </summary>
    private void DrawPresetSection(string title, List<RenderFramePreset> presets, bool isAspect,
        ref string selection)
    {
        ImGui.PushID(isAspect ? "AspectPresets" : "ResolutionPresets");
        ImGui.TextUnformatted(UiText.Format($"{title}预设"));

        var removeIndex = -1;
        var moveFrom = -1;
        var moveDelta = 0;
        for (var index = 0; index < presets.Count; index++)
        {
            var preset = presets[index];
            ImGui.PushID($"{title}{index}");
            ImGui.SetNextItemWidth(140F);
            var name = preset.Name;
            if (ImGui.InputText("##name", ref name, 32, ImGuiInputTextFlags.AutoSelectAll))
            {
                preset.Name = name;
                ApplyRenderFrameChange();
            }

            ImGui.SameLine();
            ImGui.SetNextItemWidth(70F);
            var width = preset.Width;
            if (ImGui.InputInt("##width", ref width, 0))
            {
                preset.Width = Math.Clamp(width, 1, 16384);
                ApplyRenderFrameChange();
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("×");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(70F);
            var height = preset.Height;
            if (ImGui.InputInt("##height", ref height, 0))
            {
                preset.Height = Math.Clamp(height, 1, 16384);
                ApplyRenderFrameChange();
            }

            ImGui.SameLine();
            ImGui.BeginDisabled(index == 0);
            if (ImGui.ArrowButton("##moveUp", ImGuiDir.Up)) { moveFrom = index; moveDelta = -1; }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(UiText.Get("上移"));
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(index == presets.Count - 1);
            if (ImGui.ArrowButton("##moveDown", ImGuiDir.Down)) { moveFrom = index; moveDelta = 1; }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(UiText.Get("下移"));
            ImGui.EndDisabled();
            ImGui.SameLine();
            if (ImGui.SmallButton(UiText.Get("删除"))) removeIndex = index;
            ImGui.PopID();
        }

        if (ImGui.Button(UiText.Format($"添加{(isAspect ? UiText.Get("比例") : UiText.Get("分辨率"))}")))
        {
            var preset = new RenderFramePreset
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                Name = isAspect ? UiText.Get("自定义比例") : UiText.Get("自定义分辨率"),
                Width = isAspect ? 16 : 1920,
                Height = isAspect ? 9 : 1080,
            };
            presets.Add(preset);
            ApplyRenderFrameChange();
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(presets.Count == 0);
        if (ImGui.Button(UiText.Get("全部重置")))
        {
            presets.Clear();
            presets.AddRange(isAspect
                ? ProjectSettingsDocument.CreateDefaultAspectPresets()
                : ProjectSettingsDocument.CreateDefaultResolutionPresets());
            ApplyRenderFrameChange();
        }

        ImGui.EndDisabled();

        if (moveFrom >= 0)
        {
            var target = Math.Clamp(moveFrom + moveDelta, 0, presets.Count - 1);
            if (target != moveFrom)
            {
                (presets[moveFrom], presets[target]) = (presets[target], presets[moveFrom]);
                ApplyRenderFrameChange();
            }
        }

        if (removeIndex >= 0)
        {
            var removedId = presets[removeIndex].Id;
            presets.RemoveAt(removeIndex);
            if (selection == removedId) selection = string.Empty;
            ApplyRenderFrameChange();
        }
        ImGui.PopID();
    }

    /// <summary>
    /// 画面比例或分辨率变化后重置累积并保存项目设置；旧画面不能停留在错误的裁切上
    /// </summary>
    private void ApplyRenderFrameChange()
    {
        _projectSettings?.Normalize();
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
        _renderViewNeedsInitialRender = true;
        SaveProjectSettings();
    }

    private bool HasDialogRenderOverrides => _projectSettings.DialogRenderOverride is not null;

    // 初次编辑才分离副本。关闭再打开时保留对照实验的参数，不写回工程或快捷导出。
    private RenderSettings GetDialogRenderSettings(bool edit = false)
    {
        if (edit) _projectSettings.DialogRenderOverride ??= _projectSettings.ExportRenderSettings.CloneForExport();
        return _projectSettings.DialogRenderOverride ?? _projectSettings.ExportRenderSettings;
    }

    private void ResetDialogRenderSettings() => _projectSettings.DialogRenderOverride = null;

    private void DrawStillDenoiseOptions(bool exr)
    {
        ImGui.Separator();
        ImGui.AlignTextToFramePadding();
        var title = HasDialogRenderOverrides
            ? UiText.Get("采样与降噪 · 临时调整")
            : UiText.Get("采样与降噪 · 项目设置");
        var reset = UiText.Get("恢复项目设置");
        var width = ImGui.GetContentRegionAvail().X;
        var style = ImGui.GetStyle();
        ImGui.TextWrapped(title);
        if (!HasDialogRenderOverrides)
        {
            var edit = UiText.Get("配置导出降噪");
            if (ImGui.CalcTextSize(title).X + style.ItemSpacing.X + ImGui.CalcTextSize(edit).X + 2 * style.FramePadding.X <= width)
                ImGui.SameLine();
            if (ImGui.Button(edit))
            {
                _showExportDialog = false;
                OpenDenoiseSettings(export: true);
            }
        }
        else
        {
            if (ImGui.CalcTextSize(title).X + style.ItemSpacing.X + ImGui.CalcTextSize(reset).X + 2 * style.FramePadding.X <= width)
                ImGui.SameLine();
            if (ImGui.Button(reset)) ResetDialogRenderSettings();
        }

        var render = GetDialogRenderSettings();
        var oidn = render.PathOidn;
        var path = render.PathTracingEnabled;
        var fast = render.PathDenoising;
        var hint = UiText.Get("光追完成后运行 OIDN，跳过快速降噪。");
        if (!exr)
        {
            var pathLabel = UiText.Get("启用路径追踪");
            var fastLabel = UiText.Get("快速降噪");
            ImGui.BeginDisabled(oidn);
            var showPath = oidn || path;
            if (ImGui.Checkbox(pathLabel, ref showPath)) GetDialogRenderSettings(true).PathTracingEnabled = path = showPath;
            if (oidn && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(hint);
            if (2 * (ImGui.GetFrameHeight() + style.ItemInnerSpacing.X) + style.ItemSpacing.X +
                ImGui.CalcTextSize(pathLabel).X + ImGui.CalcTextSize(fastLabel).X <= width)
                ImGui.SameLine();
            ImGui.BeginDisabled(!path);
            var showFast = !oidn && path && fast;
            if (ImGui.Checkbox(fastLabel, ref showFast)) GetDialogRenderSettings(true).PathDenoising = fast = showFast;
            if ((oidn || !path) && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(oidn ? hint : UiText.Get("只在启用路径追踪时产生明显影响"));
            ImGui.EndDisabled();
            ImGui.EndDisabled();
        }
        if (ImGui.Checkbox(UiText.Get("OIDN 降噪"), ref oidn)) GetDialogRenderSettings(true).PathOidn = oidn;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
        if (!path && !oidn && !exr) return;

        var samples = render.PathMaxAccumulatedSamples;
        if (InlineInt(UiText.Get("采样数"), ref samples, 1, 16, 16384))
            GetDialogRenderSettings(true).PathMaxAccumulatedSamples = Math.Clamp(samples, 16, 16384);
        if (oidn)
        {
            var backend = render.OidnBackend;
            if (DrawOidnBackend(ref backend)) GetDialogRenderSettings(true).OidnBackend = backend;
            var blend = render.OidnBlend;
            if (DrawOidnBlend(ref blend))
                GetDialogRenderSettings(true).OidnBlend = blend;
        }
        else if (!exr && fast)
        {
            var strength = render.PathDenoiseStrength;
            if (SliderFloat(UiText.Get("降噪强度"), ref strength, 0F, 1F, "%.2f"))
                GetDialogRenderSettings(true).PathDenoiseStrength = strength;
        }
        if (exr) ImGui.TextWrapped(oidn
            ? UiText.Get("多通道 EXR · 原始 RGB、辅助通道和 Denoised RGB")
            : UiText.Get("多通道 EXR · 原始 RGB 和辅助通道"));
    }

    private void SubmitDialogImage()
    {
        switch (_projectSettings.ExportDialogFormat)
        {
            case "all": ExportPreviewImage(() => QueueAllCamerasPng(_projectSettings.DialogRenderOverride)); break;
            case "hdr": ExportRenderHdr(); break;
            case "png":
            case "exr":
                var format = _projectSettings.ExportDialogFormat == "exr" ? ExportImageFormat.Exr : ExportImageFormat.Png;
                ExportPreviewImage(() => QueueCameraImage(format, _projectSettings.DialogRenderOverride));
                break;
        }
    }
}

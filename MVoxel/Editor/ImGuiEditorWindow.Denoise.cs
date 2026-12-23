using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Rendering;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private string _oidnView = "result";
    private float _oidnSplit = .5F;
    private MVoxel.Project.ProjectHandle? _oidnRequestProject;
    private bool _oidnRequested;
    private int _oidnSamples;
    private long _oidnStartTicks;
    private double _oidnElapsedMs;
    private string? _oidnFailure, _reportedFallback;
    private string? _oidnActual, _oidnFallback;
    private string? _lastExportBackend, _lastExportFallback;
    private long _oidnRevision;
    private long _oidnWorkerRevision;
    private Task<VulkanVoxelRenderPipeline.OidnPreview>? _oidnWorker;
    private (long Generation, bool Enabled, float Blend, OidnTrigger Trigger, int Start, int Interval, OidnBackend Backend) _oidnInput;

    private void RequestPreviewDenoise()
    {
        _oidnRequestProject = _project;
        _oidnRequested = true;
        _oidnFailure = null;
    }

    private bool HasOidnPreview => _renderSettings.PathTracingEnabled && _renderSettings.PathOidn &&
        _renderSettings.OidnBackend == _oidnInput.Backend && _renderSettings.OidnBlend == _oidnInput.Blend && _renderSettings.OidnTrigger == _oidnInput.Trigger &&
        _renderSettings.OidnStartSamples == _oidnInput.Start && _renderSettings.OidnInterval == _oidnInput.Interval &&
        _oidnSamples > 0 && _pipeline is { OidnPreviewTextureId: not 0 } pipeline &&
        pipeline.OidnGeneration == _oidnInput.Generation;

    private object DescribeOidnPreview() => new
    {
        ready = HasOidnPreview, samples = HasOidnPreview ? _oidnSamples : 0,
        running = _oidnWorker is not null && _oidnWorkerRevision == _oidnRevision,
        requested = _oidnRequested, elapsedMs = _oidnElapsedMs, error = _oidnFailure,
        actualBackend = HasOidnPreview ? _oidnActual : null, fallback = HasOidnPreview ? _oidnFallback : null,
        generation = _pipeline?.OidnGeneration, accumulated = _pipeline?.AccumulatedSamples,
        view = _oidnView, split = _oidnSplit
    };

    // 只在当前渲染页处理完整轮次。旧工作仍由后台收尾，期间不再启动另一份预览。
    private void UpdatePreviewDenoise(VulkanVoxelRenderPipeline pipeline, RenderSettings settings, bool interacting)
    {
        if (!settings.PathOidn || !ReferenceEquals(_oidnRequestProject, _project)) _oidnRequested = false;
        var input = (pipeline.OidnGeneration, settings.PathOidn, settings.OidnBlend, settings.OidnTrigger,
            settings.OidnStartSamples, settings.OidnInterval, settings.OidnBackend);
        if (input != _oidnInput)
        {
            _oidnInput = input;
            _oidnRevision++;
            _oidnSamples = 0;
            _oidnElapsedMs = 0;
            _oidnFailure = null;
        }
        try
        {
            if (_oidnWorker is { } worker)
            {
                if (!worker.IsCompleted) return;
                _oidnWorker = null;
                if (_oidnWorkerRevision != _oidnRevision)
                    _ = worker.Exception;
                else
                {
                    var result = worker.GetAwaiter().GetResult();
                    if (pipeline.ShowDenoisedPreview(result))
                    {
                        _oidnSamples = result.Samples;
                        _oidnActual = result.Actual.ToString();
                        _oidnFallback = result.Fallback;
                        if (_oidnFallback != null && !string.Equals(_oidnFallback, _reportedFallback))
                        {
                            _reportedFallback = _oidnFallback;
                            MVoxelLog.Warn($"OIDN: {_oidnFallback}");
                        }
                        _oidnElapsedMs = Math.Round(Stopwatch.GetElapsedTime(_oidnStartTicks).TotalMilliseconds, 1);
                    }
                }
            }
            if (!settings.PathOidn || interacting || _clipPlaying || _timelineWeatherPlaying ||
                _oidnFailure != null || !pipeline.CanBeginPreviewDenoise) return;
            int samples = pipeline.AccumulatedSamples;
            bool final = samples >= settings.PathMaxAccumulatedSamples;
            bool interval = settings.OidnTrigger == OidnTrigger.Progressive &&
                samples >= (_oidnSamples == 0 ? settings.OidnStartSamples : _oidnSamples + settings.OidnInterval);
            if (!_oidnRequested && (settings.OidnTrigger == OidnTrigger.Manual ||
                samples <= _oidnSamples || (!final && !interval) || _activeExport != null)) return;
            _oidnRequested = false;
            _oidnWorkerRevision = _oidnRevision;
            _oidnRequestProject = null;
            _oidnStartTicks = Stopwatch.GetTimestamp();
            _oidnWorker = pipeline.BeginPreviewDenoise(settings.OidnBlend, settings.OidnBackend);
        }
        catch (Exception error) when (error is not OutOfMemoryException && _vulkan is { IsDeviceLost: false })
        {
            // 可选降噪组件失败不能让正常工作的 Vulkan 视图进入设备恢复。
            _oidnFailure = error.Message;
            SetStatus(UiText.Get("OIDN 降噪失败") + " · " + error.Message);
            MVoxelLog.Warn($"OIDN: {error}");
        }
    }

    private void DrawDenoiseImage(ImDrawListPtr draw, VulkanVoxelRenderPipeline pipeline, Vector2 origin, Vector2 size)
    {
        if (!HasOidnPreview || _capturePath != null)
        {
            DrawPipelineImage(draw, pipeline, origin, size);
            return;
        }
        var raw = pipeline.OidnRawTextureId;
        var filtered = pipeline.OidnPreviewTextureId;
        draw.AddImage(_oidnView == "original" ? raw : filtered, origin, origin + size);
        if (_oidnView != "split") return;
        var grip = ImGui.GetFontSize();
        var top = origin.Y + ImGui.GetFrameHeightWithSpacing() * 2;
        var height = size.Y - ImGui.GetFrameHeightWithSpacing() * 4;
        if (height > grip)
        {
            var cursor = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(new Vector2(origin.X + size.X * _oidnSplit - grip / 2, top));
            ImGui.InvisibleButton("##OidnDivider", new Vector2(grip, height));
            if (ImGui.IsItemActive() || ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
            if (ImGui.IsItemActive()) _oidnSplit = Math.Clamp((ImGui.GetIO().MousePos.X - origin.X) / size.X, .02F, .98F);
            if (ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) _oidnSplit = .5F;
            ImGui.SetCursorScreenPos(cursor);
        }
        var x = origin.X + size.X * _oidnSplit;
        draw.AddImage(raw, origin, new Vector2(x, origin.Y + size.Y), Vector2.Zero, new Vector2(_oidnSplit, 1F));
        var center = new Vector2(x, origin.Y + size.Y / 2);
        var inset = grip * .8F;
        var left = UiText.Get("原图");
        var right = UiText.Get("降噪结果");
        if (x - origin.X > ImGui.CalcTextSize(left).X + 3 * inset &&
            origin.X + size.X - x > ImGui.CalcTextSize(right).X + 3 * inset && height > grip * 3)
        {
            DrawDenoiseBadge(new Vector2(x - ImGui.CalcTextSize(left).X - inset, top), left);
            DrawDenoiseBadge(new Vector2(x + inset, top), right);
        }
        draw.AddLine(new Vector2(x, origin.Y), new Vector2(x, origin.Y + size.Y), 0xEEFFFFFF, 1.5F);
        draw.AddCircleFilled(center, grip * .66F, 0xEB30261E);
        draw.AddCircle(center, grip * .66F, 0xFFFFFFFF);
        draw.AddTriangleFilled(center + new Vector2(-.44F,0)*grip, center + new Vector2(-.12F,-.25F)*grip, center + new Vector2(-.12F,.25F)*grip, 0xFFFFFFFF);
        draw.AddTriangleFilled(center + new Vector2(.44F,0)*grip, center + new Vector2(.12F,-.25F)*grip, center + new Vector2(.12F,.25F)*grip, 0xFFFFFFFF);
    }

    private static void DrawDenoiseBadge(Vector2 at, string text)
    {
        var draw = ImGui.GetWindowDrawList();
        var padding = ImGui.GetStyle().FramePadding;
        draw.AddRectFilled(at - padding, at + ImGui.CalcTextSize(text) + padding, 0xDE251C15, padding.Y);
        draw.AddText(at, 0xFFFFFFFF, text);
    }

    private void DrawDenoiseToolbar(Vector2 origin, Vector2 size, RenderSettings settings, bool gpuRendered)
    {
        if (_project == null || size.Y < ImGui.GetFrameHeight() * 4 || _capturePath != null) return;
        var margin = ImGui.GetStyle().WindowPadding;
        ImGui.SetCursorScreenPos(origin + new Vector2(margin.X, size.Y - ImGui.GetFrameHeight() - margin.Y));
        if (ImGui.Button(UiText.Get("降噪设置"))) OpenDenoiseSettings();
        if (!gpuRendered || !settings.PathTracingEnabled || !settings.PathOidn) return;
        bool busy = _oidnRequested || _oidnWorker != null && _oidnRevision == _oidnWorkerRevision;
        var button = UiText.Get(busy ? "降噪中…" : "立即降噪");
        bool Fits(string text) => ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X +
            ImGui.CalcTextSize(text).X + ImGui.GetStyle().FramePadding.X * 2 < origin.X + size.X - margin.X;
        if (!Fits(button)) return;
        ImGui.SameLine();
        ImGui.BeginDisabled(busy);
        if (ImGui.Button(button)) RequestPreviewDenoise();
        ImGui.EndDisabled();
        if (_oidnFailure != null && Fits(UiText.Get("OIDN 降噪失败")))
        {
            ImGui.SameLine();
            ImGui.TextUnformatted(UiText.Get("OIDN 降噪失败"));
        }
        if (!HasOidnPreview) return;
        string Label(string view) => UiText.Get(view switch { "split" => "分屏对比", "original" => "原图", _ => "降噪结果" });
        var label = Label(_oidnView);
        var width = Math.Max(ImGui.CalcTextSize(Label("result")).X, ImGui.CalcTextSize(Label("split")).X)
            + ImGui.GetFrameHeight() + margin.X * 2;
        if (ImGui.GetItemRectMax().X + width + 2 * margin.X >= origin.X + size.X) return;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        if (ImGui.BeginCombo("##OidnView", label))
        {
            foreach (string view in new[] { "result", "original", "split" })
                if (ImGui.Selectable(Label(view), _oidnView == view)) _oidnView = view;
            ImGui.EndCombo();
        }
        var device = _oidnFallback != null ? UiText.Get("回退 CPU") : _oidnActual == "Auto" ? UiText.Get("原图") : _oidnActual?.ToUpperInvariant();
        string info = $"OIDN {device} · {_oidnSamples} spp · {_oidnElapsedMs:0} ms";
        if (Fits(info))
        {
            ImGui.SameLine();
            DrawDenoiseBadge(ImGui.GetCursorScreenPos() + ImGui.GetStyle().FramePadding, info);
        }
    }
}

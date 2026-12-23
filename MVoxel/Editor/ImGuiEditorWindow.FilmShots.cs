using System.Numerics;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private SceneObject? _filmPreviewCamera;
    private List<FilmShot>? _previewFilmShots;
    private bool FilmPreviewActive => _previewFilmShots is { Count: > 0 } &&
        ReferenceEquals(_previewFilmShots, _projectSettings?.Film.Shots) && _timelineScenePreview &&
        _captureTimelineAsset is null && _captureTimelineFrame is null && _animationPreviewRootId is null;

    private void DrawFilmShots(List<FilmShot> shots)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("镜头编排"))) return;
        var cameras = GetRenderCameraObjects();
        var current = GetActiveRenderCameraObject();
        var source = _clipExport ?? _timelineAsset;
        var currentTimeline = _clipExport is null && string.IsNullOrWhiteSpace(_projectSettings?.ExportDialogTimelineAsset);
        if (current is null)
            ImGui.TextWrapped(UiText.Get("请先在场景中启用相机。"));
        ImGui.BeginDisabled(current is null);
        if (ImGui.Button(UiText.Get("添加镜头")) && current is not null)
        {
            var start = currentTimeline ? Math.Min(_timelineFrame, source.LengthFrames - 1) : 0;
            var occupied = shots.Select(s => s.StartFrame).ToHashSet();
            if (occupied.Contains(start))
                start = (int)Math.Clamp((long)occupied.Max() + Math.Max(1, source.FrameRate), 0, TimelineAsset.MaxFrame - 1);
            if (occupied.Contains(start) || (currentTimeline && start >= source.LengthFrames))
            {
                start = 0;
                while (occupied.Contains(start) && start < TimelineAsset.MaxFrame - 1) start++;
            }
            if (occupied.Contains(start) || (currentTimeline && start >= source.LengthFrames))
                SetStatus(UiText.Get("时间轴没有空余切点，请先增加长度。"));
            else
                shots.Add(new FilmShot { CameraId = current.Id.ToString(), StartFrame = start });
        }
        ImGui.EndDisabled();
        if (shots.Count == 0) return;
        if (shots.Count > 1 && TimelineButton("按起始帧排序"))
            shots.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        if (currentTimeline)
        {
            var preview = FilmPreviewActive;
            if (InspectorToggle(UiText.Get("预览镜头"), ref preview))
            {
                _previewFilmShots = preview ? shots : null;
                if (preview)
                {
                    StopAnimationPreview();
                    _timelineScenePreview = true;
                }
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(UiText.Get("让渲染视图跟随当前时间轴的镜头。关闭时间轴场景预览时暂停跟随。"));
        }
        ImGui.TextWrapped(UiText.Get("按源时间轴的帧号切换相机。推移帧数为 0 时硬切。"));
        int remove = -1;
        for (int i = 0; i < shots.Count; i++)
        {
            ImGui.PushID(i);
            var shot = shots[i];
            ImGui.Separator();
            StableId.TryParse(shot.CameraId, out var id);
            var selected = cameras.FirstOrDefault(camera => camera.Id == id);
            string Label(SceneObject camera) => cameras.Any(c => c.Id != camera.Id && c.Name == camera.Name)
                ? $"{camera.Name} · {camera.Id.ToString()[..8]}" : camera.Name;
            ImGui.SetNextItemWidth(-1F);
            if (ImGui.BeginCombo("##ShotCamera", selected is null ? UiText.Get("请选择镜头相机") : Label(selected)))
            {
                foreach (var camera in cameras)
                {
                    if (ImGui.Selectable($"{Label(camera)}##{camera.Id}", camera.Id == id))
                        shot.CameraId = camera.Id.ToString();
                }
                ImGui.EndCombo();
            }
            var start = shot.StartFrame;
            if (InspectorDragIntField(UiText.Get("起始帧"), null, ref start, 0, TimelineAsset.MaxFrame - 1))
                shot.StartFrame = start;
            var transition = shot.TransitionFrames;
            if (InspectorDragIntField(UiText.Get("推移帧数"), UiText.Get("从上一台相机平滑移动到此机位，需在下个镜头前抵达。"),
                    ref transition, 0, TimelineAsset.MaxFrame - 1))
                shot.TransitionFrames = transition;
            if (ImGui.Button(UiText.Get("移除镜头"))) remove = i;
            if (currentTimeline && TimelineButton("定位起点"))
            {
                _timelineScenePreview = true;
                _previewFilmShots = shots;
                SeekTimelineFrame(shot.StartFrame);
            }
            ImGui.PopID();
        }
        if (remove >= 0) shots.RemoveAt(remove);
    }

    private List<FilmShot> PrepareFilmShots(List<FilmShot> shots, int length)
    {
        if (shots.Count == 0) return [];
        length = Math.Min(length, TimelineAsset.MaxFrame);
        var ids = GetRenderCameraObjects().Select(c => c.Id).ToHashSet();
        var ordered = new List<FilmShot>(shots.Count);
        foreach (var s in shots)
        {
            if (s is null || !StableId.TryParse(s.CameraId, out var id) || !ids.Contains(id))
                throw new InvalidOperationException(UiText.Get("镜头相机不存在或不可用，请在镜头编排中重新选择。"));
            if (s.StartFrame < 0 || s.StartFrame >= length)
                throw new InvalidOperationException(UiText.Format($"镜头起始帧 {s.StartFrame} 超出时间轴范围。"));
            ordered.Add(new FilmShot { StartFrame = s.StartFrame, CameraId = id.ToString(), TransitionFrames = s.TransitionFrames });
        }
        ordered.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        for (var i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            var end = i + 1 < ordered.Count ? ordered[i + 1].StartFrame : length;
            if (s.StartFrame == end)
                throw new InvalidOperationException(UiText.Format($"第 {s.StartFrame} 帧有多个镜头起点，请错开。"));
            if (s.TransitionFrames < 0 || s.TransitionFrames >= end - s.StartFrame)
                throw new InvalidOperationException(UiText.Format($"第 {s.StartFrame} 帧的镜头推移帧数应为 0 到 {end - s.StartFrame - 1}。"));
        }
        return ordered;
    }

    // 同一套取样规则供预览和离线导出使用。编辑中的列表允许乱序，不改写用户的显示顺序。
    private static SceneObject? FilmCameraAt(SceneDocument scene, List<FilmShot> shots, double frame,
        StableId? fallback, out int start)
    {
        FilmShot? current = null, previous = null;
        foreach (var shot in shots)
        {
            if (shot is null || shot.StartFrame > frame) continue;
            if (current is null || shot.StartFrame > current.StartFrame)
            {
                previous = current;
                current = shot;
            }
            else if (previous is null || shot.StartFrame > previous.StartFrame) previous = shot;
        }
        start = current?.StartFrame ?? -1;
        SceneObject? FindCamera(StableId? id) => scene.Objects.FirstOrDefault(item => item.Id == id &&
            item.Components.Any(c => c.Enabled && SceneComponentTypes.IsCamera(c)));
        if (current is null || !StableId.TryParse(current.CameraId, out var id)) return null;
        var target = FindCamera(id);
        if (target is null || current.TransitionFrames <= 0 || frame - start >= current.TransitionFrames) return target;
        var from = FindCamera(StableId.TryParse(previous?.CameraId, out var previousId) ? previousId : fallback);
        if (from is null || from == target) return target;

        // 两个机位都取当前时刻的动画姿态。最短弧球面插值避免俯仰越过垂直方向时发生翻转。
        var t = (float)((frame - start) / current.TransitionFrames);
        t = t * t * (3F - 2F * t);
        float Mix(float a, float b) => a + (b - a) * t;
        static FreeTransform Pose(SceneObject obj)
        {
            if (obj.Transform.Mode == TransformMode.Free) return obj.Transform.Free;
            var p = obj.Transform.Grid.Position;
            return new FreeTransform(new Double3(p.X, p.Y, p.Z), Quaternion.Identity);
        }
        static CameraComponentData Lens(SceneObject obj) =>
            SceneComponentTypes.ReadCamera(obj.Components.First(c => c.Enabled && SceneComponentTypes.IsCamera(c)));
        static float Fov(CameraComponentData lens) => lens.PhysicalCamera
            ? 360F / MathF.PI * MathF.Atan(lens.SensorWidthMillimeters / (2F * lens.FocalLengthMillimeters))
            : lens.FieldOfViewDegrees;
        var a = Pose(from);
        var b = Pose(target);
        var point = new Double3(a.Position.X + (b.Position.X - a.Position.X) * t,
            a.Position.Y + (b.Position.Y - a.Position.Y) * t, a.Position.Z + (b.Position.Z - a.Position.Z) * t);
        var rotation = Quaternion.Slerp(a.Rotation, b.Rotation, t);
        var first = Lens(from);
        var last = Lens(target);
        var fov = Mix(Fov(first), Fov(last));
        var lens = last with
        {
            NearClip = Mix(first.NearClip, last.NearClip), FarClip = Mix(first.FarClip, last.FarClip),
            FieldOfViewDegrees = fov,
            FocalLengthMillimeters = last.SensorWidthMillimeters / (2F * MathF.Tan(fov * MathF.PI / 360F)),
            FocusDistance = Mix(first.FocusDistance, last.FocusDistance),
            ApertureFStop = Mix(first.ApertureFStop, last.ApertureFStop),
            ShutterSpeed = Mix(first.ShutterSpeed, last.ShutterSpeed),
            Iso = Mix(first.Iso, last.Iso)
        };
        return new SceneObject
        {
            Id = target.Id, Name = target.Name,
            Transform = TransformComponent.FromFree(new FreeTransform(point, rotation)),
            Components = [SceneComponentTypes.CreateCamera(lens)]
        };
    }

    private void ApplyFilmCamera(ExportJob job, VideoExportBatch batch, SceneDocument scene, double sample)
    {
        var camera = FilmCameraAt(scene, batch.Shots, sample, batch.CameraId, out var start);
        if (camera is null)
        {
            if (start >= 0) throw new InvalidOperationException(UiText.Get("镜头相机不存在或不可用，请在镜头编排中重新选择。"));
            if (batch.CameraId is null) return;
            camera = scene.Objects.FirstOrDefault(c => c.Id == batch.CameraId);
            if (camera is null) return;
        }
        // 即使输出帧率低于源时间轴、切点不恰好落在输出帧上，也不能混入上一镜头的历史。
        var previous = (batch.Completed - 1) * (double)batch.Timeline.FrameRate / batch.FrameRate;
        if (start >= 0 && previous < start) batch.History?.Clear();
        job.CameraName = camera.Name;
        job.Camera = ToSceneCamera(camera);
        job.CullingMask = SceneComponentTypes.ReadCamera(camera.Components.First(c =>
            c.Enabled && SceneComponentTypes.IsCamera(c))).CullingMask;
        var settings = ResolveRenderSettings(camera, batch.BaseSettings);
        settings.VideoShutter = batch.Film.Shutter;
        settings.PathSamplesPerFrame = 1;
        settings.PathOidn = settings.VideoOidn;
        if (settings.VideoOidn || batch.Film.Shutter > 0)
        {
            settings.PathTracingEnabled = true;
            settings.PathDenoising = false;
        }
        job.Settings = settings;
    }
}

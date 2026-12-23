using System.Runtime.InteropServices;
using ImGuiNET;
using MVoxel.Core;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _audioTrackIndex;
    private float _audioPreviewSeconds;
    private string? _audioProjectRoot;
    private CancellationTokenSource? _audioPreview;

    private void DrawFilmAudio(List<FilmAudioTrack> tracks)
    {
        if (_project is not { } project) return;
        if (_audioProjectRoot != project.RootPath)
        {
            _audioPreview?.Cancel();
            _audioTrackIndex = 0;
            _audioPreviewSeconds = 0;
            _audioProjectRoot = project.RootPath;
        }
        var title = UiText.Format($"音轨混音 · {tracks.Count}");
        if (!ImGui.CollapsingHeader(title + "###FilmAudio")) return;
        ImGui.PushID("FilmAudio");
        try
        {
            ImGui.BeginDisabled(tracks.Count >= FilmAudio.MaxTracks);
            if (ImGui.Button(UiText.Get("添加音轨")) && PickFilmAudio(project.RootPath) is { } file)
            {
                tracks.Add(new FilmAudioTrack { Asset = file });
                _audioTrackIndex = tracks.Count - 1;
            }
            ImGui.EndDisabled();
            if (tracks.Count >= FilmAudio.MaxTracks && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(UiText.Format($"最多支持 {FilmAudio.MaxTracks} 条音轨"));
            if (tracks.Count == 0)
            {
                ImGui.TextDisabled("WAV · MP3 · M4A · AAC · FLAC");
                return;
            }

            ImGui.SameLine();
            if (_audioPreview is { } playback)
            {
                if (ImGui.Button(UiText.Get("停止试听"))) playback.Cancel();
            }
            else
            {
                bool audio = FilmAudio.HasAudio(tracks);
                ImGui.BeginDisabled(!audio);
                if (ImGui.Button(UiText.Get("试听混音 8 秒"))) PreviewFilmAudio(project.RootPath, tracks);
                ImGui.EndDisabled();
                if (!audio && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(UiText.Get("请添加音频并取消静音"));
            }
            InspectorDragFloatField(UiText.Get("试听起点"), ref _audioPreviewSeconds, .05f, 0, 86400, "%.3f s");

            static string Role(string role) => role switch
            {
                "Voice" => UiText.Get("配音"),
                "Effect" => UiText.Get("音效"),
                _ => UiText.Get("音乐")
            };
            string Label(int i)
            {
                var item = tracks[i];
                var mute = item.Muted ? UiText.Get("静音") + " · " : "";
                return $"{i + 1} · {mute}{Role(item.Role)} · {item.StartSeconds:0.###} s · {Path.GetFileName(item.Asset)}";
            }
            _audioTrackIndex = Math.Clamp(_audioTrackIndex, 0, tracks.Count - 1);
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##FilmAudioTrack", Label(_audioTrackIndex)))
            {
                for (int i = 0; i < tracks.Count; i++)
                {
                    ImGui.PushID(i);
                    if (ImGui.Selectable(Label(i), _audioTrackIndex == i)) _audioTrackIndex = i;
                    if (ImGui.IsItemHovered() && ImGui.CalcTextSize(Label(i)).X > ImGui.GetItemRectSize().X)
                        ImGui.SetTooltip(tracks[i].Asset);
                    ImGui.PopID();
                }
                ImGui.EndCombo();
            }
            var track = tracks[_audioTrackIndex];
            if (ImGui.IsItemHovered() && ImGui.CalcTextSize(Label(_audioTrackIndex)).X > ImGui.GetItemRectSize().X - ImGui.GetFrameHeight())
                ImGui.SetTooltip(track.Asset);
            ImGui.PushID(_audioTrackIndex);
            try
            {
                if (BeginInspectorCombo(UiText.Get("音轨类型"), Role(track.Role)))
                {
                    foreach (string role in new[] { "Music", "Effect", "Voice" })
                        if (ImGui.Selectable(Role(role), role == track.Role)) track.Role = role;
                    ImGui.EndCombo();
                }
                var mute = track.Muted;
                if (ImGui.Checkbox(UiText.Get("静音"), ref mute)) track.Muted = mute;
                ImGui.SameLine();
                var loop = track.Loop;
                if (ImGui.Checkbox(UiText.Get("循环音频"), ref loop)) track.Loop = loop;
                var gain = track.Gain;
                if (InspectorSliderFloatField(UiText.Get("音量增益"), UiText.Get("1 为原始音量，多轨叠加过响时请降低增益。"), ref gain, 0, 4, "%.2f x"))
                    track.Gain = gain;

                static float Seconds(string label, float value, string? tip = null)
                {
                    InspectorDragFloatField(label, ref value, .01f, 0, 86400, "%.3f s", tip);
                    return value;
                }
                track.StartSeconds = Seconds(UiText.Get("入场时间"), track.StartSeconds, UiText.Get("相对导出视频开头的秒数。"));
                track.TrimSeconds = Seconds(UiText.Get("源音频起点"), track.TrimSeconds, UiText.Get("跳过素材开头的秒数，每次循环也从这里开始。"));
                track.DurationSeconds = Seconds(UiText.Get("播放时长"), track.DurationSeconds,
                    UiText.Get("0 表示播放至素材结束，循环时持续到片尾。"));
                track.FadeInSeconds = Seconds(UiText.Get("淡入时长"), track.FadeInSeconds);
                track.FadeOutSeconds = Seconds(UiText.Get("淡出时长"), track.FadeOutSeconds);

                if (ImGui.Button(UiText.Get("替换音频")) && PickFilmAudio(project.RootPath) is { } replacement)
                    track.Asset = replacement;
                ImGui.SameLine();
                if (ImGui.Button(UiText.Get("移除音轨")))
                {
                    _audioPreview?.Cancel();
                    tracks.RemoveAt(_audioTrackIndex);
                }
            }
            finally { ImGui.PopID(); }
        }
        finally { ImGui.PopID(); }
    }

    // 已有项目素材直接引用，外部音频复制进 Assets/Audio，不覆盖同名文件。
    private string? PickFilmAudio(string projectRoot)
    {
        try
        {
            var input = NativeDialogs.PickFile(UiText.Get("选择音频"),
                "WAV, MP3, M4A, AAC, FLAC\0*.wav;*.mp3;*.m4a;*.aac;*.flac\0");
            if (input is null) return null;
            if (!FilmAudio.Supported(input)) throw new InvalidDataException(UiText.Get("不支持该音频格式"));
            string relative = Path.GetRelativePath(projectRoot, input).Replace('\\', '/');
            if (relative.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                FilmAudio.Validate(projectRoot, [new FilmAudioTrack { Asset = relative }]);
                return relative;
            }

            string stem = Path.GetFileNameWithoutExtension(input), extension = Path.GetExtension(input);
            string target;
            int suffix = 0;
            do
            {
                relative = $"Assets/Audio/{stem}{(suffix == 0 ? "" : "-" + suffix)}{extension}";
                target = FilmAudio.ResolveAsset(projectRoot, relative);
                suffix++;
            } while (Path.Exists(target));

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.Copy(input, temp, overwrite: false);
                File.Move(temp, target, overwrite: false);
            }
            finally { FilmAudio.RemoveTemporary(temp); }
            RefreshProjectAssets();
            return relative;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus(UiText.Format($"导入音频失败：{ex.Message}"));
            return null;
        }
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool PlayFilmMix(string? file, nint module, uint flags);

    private void PreviewFilmAudio(string projectRoot, List<FilmAudioTrack> tracks)
    {
        var snapshot = tracks.Select(t => t.Clone()).ToList();
        var start = _audioPreviewSeconds;
        var cancel = _audioPreview = new CancellationTokenSource();
        _ = Task.Run(() =>
        {
            var path = Path.Combine(AppPaths.TemporaryDirectory, $"preview-{Guid.NewGuid():N}.wav");
            string? error = null;
            try
            {
                Directory.CreateDirectory(AppPaths.TemporaryDirectory);
                FilmAudio.Preview(projectRoot, snapshot, path, start, cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                // 在工作线程同步播放，停止时中断，同步返回后才移除混音文件。
                using var stop = cancel.Token.Register(() => PlayFilmMix(null, 0, 0));
                cancel.Token.ThrowIfCancellationRequested();
                if (!PlayFilmMix(path, 0, 0x00020002) && !cancel.IsCancellationRequested)
                    error = UiText.Get("无法试听，请检查音频设备");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex.Message; }
            finally
            {
                FilmAudio.RemoveTemporary(path);
                _pendingActions.Enqueue(() =>
                {
                    if (_audioPreview == cancel) _audioPreview = null;
                    if (error is not null && _project?.RootPath == projectRoot)
                        SetStatus(UiText.Format($"试听失败：{error}"));
                    cancel.Dispose();
                });
            }
        });
    }
}

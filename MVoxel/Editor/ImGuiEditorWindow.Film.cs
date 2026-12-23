using System.Text.Json;
using System.Text.Json.Serialization;
using ImGuiNET;
using MVoxel.Core;

namespace MVoxel.Editor;

public sealed class FilmSettings
{
    public string Encoder { get; set; } = "Auto";
    public int BudgetMiB { get; set; }
    public float Shutter { get; set; }
    public bool KeepFrames { get; set; }
    public string ResumeDirectory { get; set; } = "";
    public List<FilmAudioTrack> Audio { get; set; } = [];
    public List<FilmShot> Shots { get; set; } = [];
    public FilmGrade Grade { get; set; } = new();

    internal void Normalize()
    {
        if (Encoder is not ("Auto" or "Hardware" or "Software")) Encoder = "Auto";
        BudgetMiB = Math.Clamp(BudgetMiB, 0, 1048576);
        Shutter = float.IsFinite(Shutter) ? Math.Clamp(Shutter, 0, 360) : 0;
        ResumeDirectory ??= "";
        (Audio ??= []).RemoveAll(t => t is null);
        (Shots ??= []).RemoveAll(s => s is null);
        (Grade ??= new()).Normalize();
    }

    internal FilmSettings Snapshot() => JsonSerializer.Deserialize<FilmSettings>(JsonSerializer.Serialize(this))!;
}

internal sealed partial class ImGuiEditorWindow
{
    private void DrawFilmSettings(FilmSettings film)
    {
        if (ImGui.CollapsingHeader(UiText.Get("编码与显存")))
        {
            var index = film.Encoder switch { "Hardware" => 1, "Software" => 2, _ => 0 };
            if (InspectorCombo("H.264", ref index, UiText.Get("自动（硬件优先）\0仅硬件\0仅软件\0"), 3))
                film.Encoder = index switch { 1 => "Hardware", 2 => "Software", _ => "Auto" };
            DrawFilmBudget(film);
        }
        DrawFilmShots(film.Shots);
        if (ImGui.CollapsingHeader(UiText.Get("运动模糊、景深与调色")))
        {
            var angle = film.Shutter;
            if (InspectorSliderFloatField(UiText.Get("快门角度（°）"),
                UiText.Get("0 关闭运动模糊。180° 对应半帧曝光，开启后使用光追。"), ref angle, 0, 360))
                film.Shutter = angle;
            DrawFilmGrade(film.Grade);
        }
        DrawFilmAudio(film.Audio);
        DrawFilmResume(film);
    }

    private static readonly JsonSerializerOptions FilmJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private object ControlFilm(JsonElement args) => RunOnUi(() =>
    {
        RequireProject();
        RequireAutomationArguments(args, "video.film", "commandId", "encoder", "budgetMiB", "shutter",
            "keepFrames", "resumeDirectory", "audio", "shots", "grade");
        var film = _projectSettings.Film.Snapshot();
        if (args.TryGetProperty("encoder", out var mode))
            film.Encoder = mode.GetString()?.ToLowerInvariant() switch
            {
                "auto" => "Auto", "hardware" => "Hardware", "software" => "Software",
                _ => throw new ArgumentException("encoder: Auto / Hardware / Software")
            };
        film.BudgetMiB = RenderInteger(args, "budgetMiB", 0, 1048576) ?? film.BudgetMiB;
        film.Shutter = RenderRatio(args, "shutter", 0, 360) ?? film.Shutter;
        film.KeepFrames = RenderFlag(args, "keepFrames") ?? film.KeepFrames;
        if (args.TryGetProperty("resumeDirectory", out var resume))
            film.ResumeDirectory = resume.GetString() ?? "";
        if (args.TryGetProperty("shots", out var shots))
        {
            var list = shots.Deserialize<List<FilmShot>>(FilmJson) ?? throw new ArgumentException("shots");
            if (list.Any(s => s is null)) throw new ArgumentException("shots");
            film.Shots = PrepareFilmShots(list, int.MaxValue);
        }
        if (args.TryGetProperty("audio", out var audio))
        {
            film.Audio = audio.Deserialize<List<FilmAudioTrack>>(FilmJson) ?? throw new ArgumentException("audio");
            if (film.Audio.Any(t => t is null)) throw new ArgumentException("audio");
            FilmAudio.Validate(_project!.RootPath, film.Audio);
        }
        if (args.TryGetProperty("grade", out var grade))
        {
            var merged = JsonSerializer.SerializeToNode(film.Grade, FilmJson)!.AsObject();
            foreach (var field in grade.EnumerateObject()) merged[field.Name] = JsonSerializer.SerializeToNode(field.Value);
            film.Grade = merged.Deserialize<FilmGrade>(FilmJson)!;
        }
        film.Normalize();
        if (args.EnumerateObject().Any(p => p.Name != "commandId"))
        {
            _projectSettings.Film = film;
            SaveProjectSettings(propagateErrors: true);
        }
        return new { film = JsonSerializer.SerializeToElement(film, FilmJson), budget = DescribeFilmBudget(film) };
    });

    private static async Task<string> EncodeFilmAsync(VideoExportBatch batch, CancellationToken token)
    {
        string? wav = null;
        try
        {
            if (FilmAudio.HasAudio(batch.Film.Audio))
            {
                wav = Path.Combine(batch.FramesDirectory, $"mix-{Guid.NewGuid():N}.wav");
                await Task.Run(() => FilmAudio.Mix(batch.ProjectRoot, batch.Film.Audio, wav,
                    batch.FrameCount, batch.FrameRate, token), token).ConfigureAwait(false);
            }
            return await VideoEncoder.EncodeAsync(batch.FramesDirectory, batch.OutputPath, 0,
                batch.FrameCount, batch.FrameRate, token, batch.Film.Encoder, wav).ConfigureAwait(false);
        }
        finally
        {
            if (wav != null)
                try { File.Delete(wav); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MVoxelLog.Warn(e.Message); }
        }
    }
}

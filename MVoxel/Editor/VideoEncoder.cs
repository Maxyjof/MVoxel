using System.Diagnostics;
using System.Globalization;
using MVoxel.Core;

namespace MVoxel.Editor;

/// <summary>在独立进程中把帧序列编码到临时文件，成功后才提交最终视频</summary>
public static class VideoEncoder
{
    public static Task EncodeAsync(string framesDirectory, string outputPath, int startFrame,
        int frameCount, int frameRate, CancellationToken cancellation) =>
        EncodeAsync(framesDirectory, outputPath, startFrame, frameCount, frameRate, cancellation, "Auto", null);

    /// <summary>Auto 在硬件编码器不可用或失败时重新启动软件编码进程。显式指定的模式不会自动更换。</summary>
    public static async Task<string> EncodeAsync(string framesDirectory, string outputPath, int startFrame,
        int frameCount, int frameRate, CancellationToken cancellation, string mode, string? audioPath)
    {
        cancellation.ThrowIfCancellationRequested();
        if (mode is not ("Auto" or "Hardware" or "Software")) throw new ArgumentOutOfRangeException(nameof(mode));
        if (audioPath is not null)
        {
            audioPath = Path.GetFullPath(audioPath);
            if (!File.Exists(audioPath)) throw new FileNotFoundException(null, audioPath);
        }
        ArgumentOutOfRangeException.ThrowIfNegative(startFrame);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);
        if (frameRate is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(frameRate));
        var encoder = Path.Combine(AppContext.BaseDirectory, "mvoxel_video_encoder.exe");
        if (!File.Exists(encoder)) throw new FileNotFoundException(UiText.Get("缺少视频编码程序，请重新编译或修复 MVoxel"), encoder);
        var finalPath = Path.GetFullPath(outputPath);
        if (File.Exists(finalPath)) throw new IOException(UiText.Get("目标视频已存在，请选择其他文件名"));
        var directory = Path.GetDirectoryName(finalPath) ?? throw new IOException(UiText.Get("视频输出路径无效"));
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileNameWithoutExtension(finalPath)}-{Guid.NewGuid():N}.partial.mp4");
        var source = Path.GetFullPath(framesDirectory);
        async Task RunAsync(string selected)
        {
            cancellation.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(encoder)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(source);
            start.ArgumentList.Add(temporaryPath);
            start.ArgumentList.Add(startFrame.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(frameCount.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(frameRate.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(selected);
            if (audioPath is not null) start.ArgumentList.Add(audioPath);
            using var process = Process.Start(start) ?? throw new IOException(UiText.Get("无法启动视频编码程序"));
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                try { await errors.ConfigureAwait(false); } catch (Exception) { }
                throw;
            }
            var detail = (await errors.ConfigureAwait(false)).Trim();
            if (selected == "Hardware" && process.ExitCode != 0 && detail.EndsWith("0xC00D5212", StringComparison.Ordinal))
                throw new IOException(UiText.Get("未找到可用的 H.264 硬件编码器，请尝试自动或软件编码。") + " (0xC00D5212)");
            if (process.ExitCode != 0)
                throw new IOException(string.IsNullOrWhiteSpace(detail)
                    ? UiText.Format($"视频编码失败（退出代码 {process.ExitCode}）")
                    : UiText.Format($"视频编码失败（退出代码 {process.ExitCode}）：{detail}"));
            cancellation.ThrowIfCancellationRequested();
            //只有确认临时成片存在且非空才提交，绝不把空文件或半成品当结果
            var produced = new FileInfo(temporaryPath);
            if (!produced.Exists) throw new IOException(UiText.Get("视频编码没有生成输出文件"));
            if (produced.Length <= 0) throw new IOException(UiText.Get("视频编码生成的文件为空"));
        }

        //目标路径在编码期间被别人占用时保留临时成片，交给用户自行改名，避免白跑一遍编码
        var keepTemporary = false;
        try
        {
            var actual = mode == "Auto" ? "Hardware" : mode;
            try
            {
                await RunAsync(actual).ConfigureAwait(false);
            }
            catch (IOException exception) when (mode == "Auto" && !cancellation.IsCancellationRequested)
            {
                MVoxelLog.Info($"视频硬件编码失败，切换到软件编码：{exception.Message}");
                TryDeleteFile(temporaryPath);
                actual = "Software";
                await RunAsync(actual).ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
            try
            {
                //不覆盖已有用户文件
                File.Move(temporaryPath, finalPath, overwrite: false);
            }
            catch (IOException) when (File.Exists(finalPath))
            {
                keepTemporary = true;
                throw new IOException(UiText.Format($"目标视频在编码期间被占用，成片已保留在：{temporaryPath}"));
            }
            catch (UnauthorizedAccessException)
            {
                keepTemporary = true;
                throw new IOException(UiText.Format($"无法写入目标视频，成片已保留在：{temporaryPath}"));
            }
            return actual;
        }
        catch
        {
            //失败或取消时不留下半成品；完整帧序列保留在帧目录，可再次导出
            if (!keepTemporary) TryDeleteFile(temporaryPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MVoxelLog.Error($"删除半成品视频失败：{exception.Message}");
        }
    }
}

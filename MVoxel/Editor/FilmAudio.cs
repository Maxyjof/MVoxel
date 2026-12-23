using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using MVoxel.Core;

namespace MVoxel.Editor;

/// <summary>时间均以秒为单位。DurationSeconds 为零时播放至素材结尾，循环轨播放至影片结尾。</summary>
public sealed class FilmAudioTrack
{
    public string Asset { get; set; } = "";
    public string Role { get; set; } = "Music";
    public float StartSeconds { get; set; }
    public float TrimSeconds { get; set; }
    public float DurationSeconds { get; set; }
    public float Gain { get; set; } = 1;
    public float FadeInSeconds { get; set; }
    public float FadeOutSeconds { get; set; }
    public bool Muted { get; set; }
    public bool Loop { get; set; }
    public FilmAudioTrack Clone() => (FilmAudioTrack)MemberwiseClone();
}

/// <summary>离线混音。解码临时文件仅存活于一次任务中，每个读取器仅保留一个源采样块。</summary>
internal static class FilmAudio
{
    internal const int MaxTracks = 64;
    private const int Rate = 48000;
    internal static bool HasAudio(List<FilmAudioTrack> tracks) =>
        tracks.Any(t => t is { Muted: false } && !string.IsNullOrWhiteSpace(t.Asset));

    internal static bool Supported(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".wav" or ".mp3" or ".m4a" or ".aac" or ".flac";

    internal static string ResolveAsset(string projectRoot, string asset)
    {
        if (string.IsNullOrWhiteSpace(asset) || Path.IsPathRooted(asset) || asset.Contains(':') || !Supported(asset))
            throw new InvalidDataException(UiText.Format($"音频资产路径无效：{asset}"));
        var parts = asset.Replace('\\', '/').Split('/');
        if (parts.Length < 2 || !parts[0].Equals("Assets", StringComparison.OrdinalIgnoreCase) ||
            parts.Any(p => p.Length == 0 || p.EndsWith('.') || p.EndsWith(' ')))
            throw new InvalidDataException(UiText.Format($"音频必须位于项目 Assets 内：{asset}"));
        var path = Path.GetFullPath(projectRoot);
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            if (Path.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(UiText.Format($"音频不能使用链接路径：{asset}"));
        }
        return path;
    }

    internal static void Validate(string projectRoot, List<FilmAudioTrack> tracks)
    {
        if (tracks.Count > MaxTracks)
            throw new InvalidDataException(UiText.Format($"最多支持 {MaxTracks} 条音轨"));
        static bool Time(float v) => v is >= 0 and <= 86400;
        foreach (var track in tracks)
        {
            if (track is null || track.Role is not ("Music" or "Effect" or "Voice") ||
                track.Gain is not (>= 0 and <= 4) || !Time(track.StartSeconds) || !Time(track.TrimSeconds) ||
                !Time(track.DurationSeconds) || !Time(track.FadeInSeconds) || !Time(track.FadeOutSeconds))
                throw new InvalidDataException(UiText.Get("音轨参数无效"));
            if (string.IsNullOrWhiteSpace(track.Asset)) continue;
            var path = ResolveAsset(projectRoot, track.Asset);
            if (track.Muted) continue;
            if (!File.Exists(path)) throw new FileNotFoundException(UiText.Format($"找不到音频：{track.Asset}"), path);
            if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                using var source = new WaveReader(path);
                source.CheckTrim(track);
            }
        }
    }

    // 文件头、样本数与原生 AAC 输入严格一致，取到最接近片长的采样点。
    internal static void Mix(string projectRoot, List<FilmAudioTrack> tracks, string wavPath, int frameCount, int fps,
        CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        var samples = (frameCount * (long)Rate + fps / 2) / fps;
        MixRange(projectRoot, tracks, wavPath, 0, samples, samples, token);
    }

    internal static void Preview(string projectRoot, List<FilmAudioTrack> tracks, string wavPath, float start,
        CancellationToken token) =>
        MixRange(projectRoot, tracks, wavPath, Ticks(start), Rate * 8, 172800L * Rate, token);

    private static void MixRange(string projectRoot, List<FilmAudioTrack> tracks, string wavPath,
        long offset, long samples, long total, CancellationToken token)
    {
        if (samples > (uint.MaxValue - 36L) / 4)
            throw new InvalidDataException(UiText.Get("混音超过 WAV 4 GiB 上限，请分段导出"));
        token.ThrowIfCancellationRequested();
        Validate(projectRoot, tracks);
        var sources = new List<(FilmAudioTrack Track, WaveReader Source)>();
        var decoded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var track in tracks)
            {
                token.ThrowIfCancellationRequested();
                if (track.Muted || string.IsNullOrWhiteSpace(track.Asset) || Ticks(track.StartSeconds) >= offset + samples) continue;
                var path = ResolveAsset(projectRoot, track.Asset);
                if (!path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
                {
                    if (!decoded.TryGetValue(path, out var wav))
                    {
                        Directory.CreateDirectory(AppPaths.TemporaryDirectory);
                        wav = Path.Combine(AppPaths.TemporaryDirectory, $"mix-{Guid.NewGuid():N}.wav");
                        decoded.Add(path, wav);
                        Decode(path, wav, token);
                    }
                    path = wav;
                }
                var source = new WaveReader(path);
                sources.Add((track, source));
                source.CheckTrim(track);
            }

            using var file = new FileStream(wavPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new BinaryWriter(file);
            writer.Write("RIFF"u8);
            writer.Write((uint)(36 + samples * 4));
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((ushort)1);
            writer.Write((ushort)2);
            writer.Write(Rate);
            writer.Write(Rate * 4);
            writer.Write((ushort)4);
            writer.Write((ushort)16);
            writer.Write("data"u8);
            writer.Write((uint)(samples * 4));
            var sum = new Vector2[4096];
            var output = new short[sum.Length * 2];
            for (long first = 0; first < samples; first += sum.Length)
            {
                token.ThrowIfCancellationRequested();
                var block = sum.AsSpan(0, (int)Math.Min(sum.Length, samples - first));
                block.Clear();
                foreach (var (track, source) in sources)
                    source.Accumulate(track, offset + first, total, block);
                for (int i = 0; i < block.Length; i++)
                {
                    output[2 * i] = Quantize(block[i].X);
                    output[2 * i + 1] = Quantize(block[i].Y);
                }
                writer.Write(MemoryMarshal.AsBytes(output.AsSpan(0, block.Length * 2)));
            }
        }
        finally
        {
            foreach (var (_, source) in sources) source.Dispose();
            foreach (var file in decoded.Values) RemoveTemporary(file);
        }
    }

    private static short Quantize(float v) =>
        (short)Math.Clamp(MathF.Round(v * 32768f), short.MinValue, short.MaxValue);
    private static long Ticks(float seconds) => (long)Math.Round(seconds * (double)Rate);

    internal static void RemoveTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MVoxelLog.Warn(ex.Message); }
    }

    private static void Decode(string input, string output, CancellationToken token)
    {
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "mvoxel_video_encoder.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "--decode", input, output }
        };
        using var process = Process.Start(start) ?? throw new IOException(UiText.Get("无法启动音频解码程序"));
        var errors = process.StandardError.ReadToEndAsync();
        using var cancel = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        process.WaitForExit();
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidDataException(UiText.Format($"音频解码失败：{Path.GetFileName(input)} · {errors.GetAwaiter().GetResult().Trim()}"));
    }

    private sealed class WaveReader : IDisposable
    {
        private readonly FileStream _stream;
        private readonly int _rate, _channels, _bits, _stride;
        private readonly long _offset, _count;
        private readonly bool _float;
        private readonly byte[] _bytes;
        private readonly Vector2[] _cache = new Vector2[4097];
        private long _base = -1, _end;
        private const int Phases = 256;
        private float[]? _coefficients;
        private int _radius;

        internal WaveReader(string path)
        {
            _stream = File.OpenRead(path);
            try
            {
                using var r = new BinaryReader(_stream, System.Text.Encoding.UTF8, leaveOpen: true);
                InvalidDataException Invalid() => new(UiText.Format($"不支持或损坏的 WAV：{Path.GetFileName(path)}"));
                if (r.ReadUInt32() != 0x46464952) throw Invalid(); // RIFF
                // 管道输出的 WAV 在写入时不知道长度，RIFF 与最后一个 data 块会以全 1 占位。
                uint riffSize = r.ReadUInt32();
                long end = riffSize == uint.MaxValue ? _stream.Length : 8L + riffSize;
                if (end > _stream.Length || r.ReadUInt32() != 0x45564157) throw Invalid(); // WAVE
                long size = 0;
                while (_stream.Position + 8 <= end)
                {
                    uint tag = r.ReadUInt32(), length = r.ReadUInt32();
                    if (tag == 0x61746164 && length == uint.MaxValue && riffSize == uint.MaxValue)
                        length = checked((uint)(end - _stream.Position));
                    var next = _stream.Position + length;
                    if (next > end) throw Invalid();
                    if (tag == 0x20746D66) // fmt
                    {
                        if (length < 16 || _stride != 0) throw Invalid();
                        var format = r.ReadUInt16();
                        _channels = r.ReadUInt16();
                        _rate = r.ReadInt32();
                        r.ReadUInt32();
                        _stride = r.ReadUInt16();
                        _bits = r.ReadUInt16();
                        if (format == 0xFFFE)
                        {
                            if (length < 40 || r.ReadUInt16() < 22) throw Invalid();
                            r.ReadUInt16();
                            r.ReadUInt32();
                            var sub = new Guid(r.ReadBytes(16));
                            format = sub == new Guid("00000001-0000-0010-8000-00aa00389b71") ? (ushort)1 :
                                sub == new Guid("00000003-0000-0010-8000-00aa00389b71") ? (ushort)3 : throw Invalid();
                        }
                        _float = format == 3;
                        if (_rate is < 8000 or > 384000 || _channels is not (1 or 2) ||
                            (_float ? _bits != 32 : format != 1 || _bits is not (8 or 16 or 24 or 32)) ||
                            _stride != _channels * _bits / 8) throw Invalid();
                    }
                    else if (tag == 0x61746164 && size == 0) // data
                    {
                        _offset = _stream.Position;
                        size = length;
                    }
                    _stream.Position = next + (length & 1);
                    if (size > 0 && _stride > 0) break;
                }
                if (_stride == 0 || size == 0 || size % _stride != 0) throw Invalid();
                _count = size / _stride;
                _bytes = new byte[_cache.Length * _stride];
            }
            catch { _stream.Dispose(); throw; }
        }

        public void Dispose() => _stream.Dispose();

        private long Trim(FilmAudioTrack track) => (long)Math.Round(track.TrimSeconds * (double)_rate);
        internal void CheckTrim(FilmAudioTrack track)
        {
            if (Trim(track) >= _count)
                throw new InvalidDataException(UiText.Format($"裁切起点超出音频长度：{track.Asset}"));
        }

        internal void Accumulate(FilmAudioTrack track, long first, long total, Span<Vector2> block)
        {
            long start = Ticks(track.StartSeconds), trim = Trim(track);
            long duration = total - start;
            if (track.DurationSeconds > 0) duration = Math.Min(duration, Ticks(track.DurationSeconds));
            long length = _count - trim;
            if (!track.Loop) duration = Math.Min(duration, (length * Rate + _rate - 1) / _rate);
            long stop = Math.Min(first + block.Length, start + duration);
            long fadeIn = Ticks(track.FadeInSeconds), fadeOut = Ticks(track.FadeOutSeconds);
            for (long n = Math.Max(first, start); n < stop; n++)
            {
                long t = n - start;
                long pos = t * _rate;
                long index = trim + pos / Rate % length;
                var value = _rate == Rate ? Read(index) : Resample(index, (int)(pos % Rate), trim);
                var gain = track.Gain;
                if (t < fadeIn) gain *= t / (float)fadeIn;
                if (duration - t <= fadeOut) gain *= (duration - t - 1) / (float)fadeOut;
                block[(int)(n - first)] += value * gain;
            }
        }

        // 非 48 kHz 素材使用多相低通，尤其避免 96/192 kHz 音源直接抽点导致高频折叠。
        // 各相位归一化维持原电平，系数仅按实际参与混音的素材分配。
        private Vector2 Resample(long index, int fraction, long trim)
        {
            if (_coefficients is null)
            {
                var cutoff = Math.Min(1d, Rate / (double)_rate);
                _radius = (int)Math.Ceiling(12 / cutoff);
                _coefficients = new float[2 * _radius * (Phases + 1)];
                for (int p = 0; p <= Phases; p++)
                {
                    var row = _coefficients.AsSpan(p * 2 * _radius, 2 * _radius);
                    float sum = 0;
                    for (int i = 0; i < row.Length; i++)
                    {
                        var x = i + 1 - _radius - p / (double)Phases;
                        var a = Math.PI * x * cutoff;
                        var window = .5 + .5 * Math.Cos(Math.PI * x / _radius);
                        row[i] = (float)(window * (a == 0 ? 1 : Math.Sin(a) / a));
                        sum += row[i];
                    }
                    for (int i = 0; i < row.Length; i++) row[i] /= sum;
                }
            }
            var phase = (fraction * Phases + Rate / 2) / Rate;
            var coeff = _coefficients.AsSpan(phase * 2 * _radius, 2 * _radius);
            var value = Vector2.Zero;
            for (int i = 0; i < coeff.Length; i++)
                value += Read(Math.Clamp(index + i + 1 - _radius, trim, _count - 1)) * coeff[i];
            return value;
        }

        private Vector2 Read(long index)
        {
            if (index < _base || index >= _end)
            {
                // 重新填充时保留滤波器左翼，避免采样跨块时反复读盘。
                _base = Math.Max(0, index - 2 * _radius);
                var count = (int)Math.Min(_cache.Length, _count - _base);
                _end = _base + count;
                _stream.Position = _offset + _base * _stride;
                _stream.ReadExactly(_bytes.AsSpan(0, count * _stride));
                for (int i = 0; i < count; i++)
                {
                    var raw = _bytes.AsSpan(i * _stride, _stride);
                    float left = Sample(raw);
                    _cache[i] = new Vector2(left, _channels == 1 ? left : Sample(raw[(_stride / 2)..]));
                }
            }
            return _cache[(int)(index - _base)];
        }

        private float Sample(ReadOnlySpan<byte> bytes)
        {
            if (_float)
            {
                var value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
                return float.IsFinite(value) ? Math.Clamp(value, -1, 1) : 0;
            }
            return _bits switch
            {
                8 => (bytes[0] - 128) / 128f,
                16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768f,
                24 => ((bytes[0] << 8) | (bytes[1] << 16) | (bytes[2] << 24)) / 2147483648f,
                _ => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648f
            };
        }
    }
}

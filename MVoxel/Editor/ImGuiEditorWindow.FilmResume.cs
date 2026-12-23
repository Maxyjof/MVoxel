using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Rendering;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private const string FrameManifest = "MVoxel.frames.json";
    private const string FrameChecksums = "MVoxel.frames.sha256";
    private sealed record FrameSequence(int Version, int Width, int Height, int FrameRate, int FrameCount, string Fingerprint);

    private void DrawFilmResume(FilmSettings film)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("PNG 帧序列与断点续渲"))) return;
        bool keep = film.KeepFrames;
        if (ImGui.Checkbox(UiText.Get("成功导出后保留 PNG 帧序列"), ref keep)) film.KeepFrames = keep;
        ImGui.TextWrapped(UiText.Get("中断时自动保留。续渲会复制匹配帧到新目录，补渲缺失或损坏的帧。"));
        if (ImGui.Button(UiText.Get("选择续渲目录")))
        {
            var selected = NativeDialogs.PickFolder(UiText.Get("选择包含 MVoxel.frames.json 的目录"));
            if (!string.IsNullOrWhiteSpace(selected)) film.ResumeDirectory = selected;
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(string.IsNullOrWhiteSpace(film.ResumeDirectory));
        if (ImGui.Button(UiText.Get("清除选择"))) film.ResumeDirectory = string.Empty;
        ImGui.EndDisabled();
        if (!string.IsNullOrWhiteSpace(film.ResumeDirectory))
            ImGui.TextWrapped(UiText.Format($"续渲来源：{film.ResumeDirectory}"));

        if (_videoExportInfos.Count == 0 || !ImGui.TreeNode(UiText.Get("最近的帧序列"))) return;
        foreach (var item in _videoExportInfos.AsEnumerable().Reverse())
        {
            if (item.Phase == "preparing" || (item.Phase == "completed" && !item.KeepFrames)) continue;
            ImGui.PushID(item.FramesDirectory);
            ImGui.TextWrapped($"{Path.GetFileName(item.OutputPath)} · {item.Completed}/{item.FrameCount}");
            if (ImGui.SmallButton(UiText.Get("打开所在目录"))) OpenPathInExplorer(item.FramesDirectory);
            ImGui.SameLine();
            if (ImGui.SmallButton(UiText.Get("复制路径"))) ImGui.SetClipboardText(item.FramesDirectory);
            ImGui.SameLine();
            ImGui.BeginDisabled(item.Phase is "rendering" or "encoding");
            if (ImGui.SmallButton(UiText.Get("用于续渲"))) film.ResumeDirectory = item.FramesDirectory;
            ImGui.EndDisabled();
            ImGui.PopID();
        }
        ImGui.TreePop();
    }

    // 只在后台准备阶段计算。相机向量含 OpenTK 派生属性，直接写数值避免递归序列化。
    private static string SequenceFingerprint(VideoExportBatch batch, RenderSettings settings, SceneCamera camera,
        uint mask, float[] materials, CancellationToken cancellation)
    {
        using var sha = SHA256.Create();
        using var digest = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using var buffer = new BufferedStream(digest, 65536);
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(typeof(ImGuiEditorWindow).Assembly.GetName().Version!.ToString());
        writer.Write(batch.SceneJson);
        writer.Write(settings.ToJson());
        // 其他镜头可能沿用项目基础参数而忽略当前相机覆盖值。
        if (batch.Shots.Count != 0) writer.Write(batch.BaseSettings.ToJson());
        writer.Write(JsonSerializer.Serialize(batch.Timeline));
        writer.Write(JsonSerializer.Serialize(batch.Clips, AnimationJsonOptions));
        writer.Write(batch.VoxelSnapshots.Count);
        foreach (var (path, snapshot) in batch.VoxelSnapshots)
        {
            cancellation.ThrowIfCancellationRequested();
            writer.Write(path);
            writer.Write(snapshot);
        }
        // 帧文件位置和最终编码参数不影响 PNG 内容。
        var film = JsonSerializer.SerializeToNode(batch.Film, new JsonSerializerOptions { IncludeFields = true })!.AsObject();
        film.Remove(nameof(FilmSettings.KeepFrames));
        film.Remove(nameof(FilmSettings.ResumeDirectory));
        film.Remove(nameof(FilmSettings.Encoder));
        film.Remove(nameof(FilmSettings.Audio));
        film.Remove(nameof(FilmSettings.BudgetMiB));
        writer.Write(film.ToJsonString());
        writer.Write(batch.CameraId?.ToString() ?? "");
        writer.Write(mask);
        foreach (var vector in new[] { camera.Position, camera.Target, camera.Forward, camera.Right, camera.Up })
        {
            writer.Write(vector.X);
            writer.Write(vector.Y);
            writer.Write(vector.Z);
        }
        writer.Write(camera.NearClip);
        writer.Write(camera.FarClip);
        writer.Write(camera.FieldOfViewDegrees);
        writer.Write(camera.Orthographic);
        writer.Write(materials.Length);
        writer.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(materials.AsSpan()));
        // 内存中还没保存的体素也可能影响画面。按区块排序，排序空间最多为一个区块的体素数。
        foreach (var (key, world) in batch.Worlds.OrderBy(pair => pair.Key.Value))
        {
            writer.Write(key.Value.ToByteArray());
            writer.Write(world.LoadedChunkCount);
            foreach (var (position, chunk) in world.SnapshotChunks()
                         .OrderBy(c => c.Coordinate.X).ThenBy(c => c.Coordinate.Y).ThenBy(c => c.Coordinate.Z))
            {
                cancellation.ThrowIfCancellationRequested();
                writer.Write(position.X);
                writer.Write(position.Y);
                writer.Write(position.Z);
                writer.Write(chunk.Snapshot.Count);
                foreach (var (index, value) in chunk.Snapshot.OrderBy(cell => cell.Key))
                {
                    writer.Write(index);
                    writer.Write(value.Color.R);
                    writer.Write(value.Color.G);
                    writer.Write(value.Color.B);
                    writer.Write(value.Color.A);
                    writer.Write(value.MaterialSlot);
                    writer.Write(value.Flags);
                }
            }
        }
        writer.Flush();
        digest.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash!);
    }

    private static void PrepareVideoSequence(VideoExportBatch batch, RenderSettings settings, SceneCamera camera,
        uint mask, int width, int height, float[] materials, CancellationToken cancellation, Action<float> report)
    {
        report(0);
        var expected = new FrameSequence(1, width, height, batch.FrameRate, batch.FrameCount,
            SequenceFingerprint(batch, settings, camera, mask, materials, cancellation));
        string? source = null;
        if (!string.IsNullOrWhiteSpace(batch.Film.ResumeDirectory))
        {
            source = Path.GetFullPath(batch.Film.ResumeDirectory, batch.ProjectRoot);
            var manifest = new FileInfo(Path.Combine(source, FrameManifest));
            if (!manifest.Exists || manifest.Length > 16384)
                throw new InvalidDataException(UiText.Get("所选目录缺少有效的 MVoxel 帧序列记录"));
            if (JsonSerializer.Deserialize<FrameSequence>(File.ReadAllText(manifest.FullName)) != expected)
                throw new InvalidDataException(UiText.Get("帧序列与当前场景、时间轴或渲染设置不匹配，请恢复原设置或清除选择"));
        }
        cancellation.ThrowIfCancellationRequested();
        var directory = batch.FramesDirectory;
        if (Directory.Exists(directory)) throw new IOException(UiText.Get("帧序列目录已存在，请重新导出"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, FrameManifest), JsonSerializer.Serialize(expected));
            using var output = File.Open(Path.Combine(directory, FrameChecksums), FileMode.CreateNew, FileAccess.Write);
            if (source is null || !File.Exists(Path.Combine(source, FrameChecksums))) return;
            using var checksums = File.OpenRead(Path.Combine(source, FrameChecksums));
            var checksummed = Math.Min(batch.FrameCount, checksums.Length / SHA256.HashSizeInBytes);
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            for (int i = 0; i < checksummed; i++)
            {
                if (i % 32 == 0) report((float)i / checksummed);
                cancellation.ThrowIfCancellationRequested();
                checksums.ReadExactly(hash);
                var fileName = $"帧-{i:000000}.png";
                var original = new FileInfo(Path.Combine(source, fileName));
                if (!original.Exists || (original.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using var input = original.OpenRead();
                if (!hash.SequenceEqual(SHA256.HashData(input))) continue;
                input.Position = 0;
                using var copy = File.Open(Path.Combine(directory, fileName), FileMode.CreateNew, FileAccess.Write);
                input.CopyTo(copy);
                output.Position = (long)i * SHA256.HashSizeInBytes;
                output.Write(hash);
                batch.Reused.Add(i);
            }
        }
        catch
        {
            TryDeleteVideoFrames(directory);
            throw;
        }
    }

    // 成功落盘后才提交对应的散列。进程被强行终止时，不完整的最后一帧不会被复用。
    private static void RecordVideoFrame(string directory, int index, string path)
    {
        using var frame = File.OpenRead(path);
        using var file = File.Open(Path.Combine(directory, FrameChecksums), FileMode.Open, FileAccess.Write);
        file.Position = (long)index * SHA256.HashSizeInBytes;
        file.Write(SHA256.HashData(frame));
    }
}

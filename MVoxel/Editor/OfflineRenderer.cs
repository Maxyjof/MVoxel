using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Project;
using Silk.NET.Vulkan;

namespace MVoxel.Editor;

/// <summary>跨进程共享离线 GPU 槽位。磁盘清单和输出均由调用者指定。</summary>
public static class OfflineRenderer
{
    internal sealed record Shot(string Camera, string Path, int Width = 1280, int Height = 720,
        int Samples = 128, bool PathTracing = true, bool Denoise = true, string? Project = null, int ReserveMiB = 256,
        bool AdaptiveSampling = false, bool Oidn = false, string? TemporalGroup = null,
        float[]? Position = null, float[]? Target = null)
    {
        [JsonIgnore] internal bool Exr => Path.EndsWith(".exr", StringComparison.OrdinalIgnoreCase);
    }
    private sealed record Receipt(Guid Renderer, Shot Shot, string ProjectSha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PngSha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExrSha256);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    private static readonly string Folder = System.IO.Path.Combine(
        Core.AppPaths.TemporaryDirectory, "RenderJobs");

    public static string Status()
    {
        if (!Directory.Exists(Folder)) return """{"gpuSlots":1,"jobs":[]}""";
        var jobs = new List<JsonElement>();
        foreach (var file in Directory.EnumerateFiles(Folder, "*.json"))
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var job = JsonSerializer.Deserialize<JsonElement>(stream);
                using var process = Process.GetProcessById(job.GetProperty("pid").GetInt32());
                if (process.StartTime.ToUniversalTime().Ticks == job.GetProperty("started").GetInt64()) jobs.Add(job);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
                or KeyNotFoundException or System.ComponentModel.Win32Exception or JsonException) { }
        }
        return JsonSerializer.Serialize(new { gpuSlots = 1, jobs }, Json);
    }

    private static string ReceiptPath(Shot shot) => shot.Path + ".mvoxel.json";

    private static byte[] FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    // 按稳定顺序计入整个资产目录，外部引用的模型或材质变化也会让完成记录失效。
    private static string ProjectHash(string root, Action? poll)
    {
        var project = ProjectLayout.Open(root, ensureDirectories: false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string path)
        {
            poll?.Invoke();
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(Path.GetRelativePath(project.RootPath, path)));
            hash.AppendData(FileHash(path));
        }
        void AddDirectory(string folder)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.Ordinal))
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"Cannot verify linked assets with --resume: {path}");
                if (attributes.HasFlag(FileAttributes.Directory)) AddDirectory(path);
                else Add(path);
            }
        }
        Add(Path.Combine(project.RootPath, ProjectLayout.ProjectFileName));
        if (File.Exists(project.ProjectSettingsPath)) Add(project.ProjectSettingsPath);
        AddDirectory(project.AssetsPath);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static Receipt Completion(Shot shot, string projectHash)
    {
        var hash = Convert.ToHexString(FileHash(shot.Path));
        return new(typeof(OfflineRenderer).Module.ModuleVersionId, shot with { ReserveMiB = 0 },
            projectHash, shot.Exr ? null : hash, shot.Exr ? hash : null);
    }

    private static void RecordCompletion(Shot shot, string projectHash)
    {
        var receipt = ReceiptPath(shot);
        var temp = Core.AtomicFile.BeginTemporary(receipt);
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(Completion(shot, projectHash), Json));
            File.Move(temp, receipt); // 并发写入也不覆盖已有文件。
        }
        finally { Core.AtomicFile.DiscardTemporary(temp); }
    }

    /// <summary>一个顺序工作进程的设备缓存。清单、工程、管线与显存预算都按次读取。</summary>
    public sealed class RenderSession : IDisposable
    {
        private readonly object _sync = new();
        private VulkanWindowContext? _context;
        private bool _disposed;
        private bool _running;

        public enum Result { Completed, HigherPriority, MemoryPressure, Control, Sampling }

        public int? VerifiedPrefix { get; internal set; }
        public int? ShotCount { get; internal set; }

        /// <summary>镜头间检查优先级。采样中可请求快速暂停或取消，常规暂停等当前镜头完成。</summary>
        public Result RenderQueued(string project, string manifest, Func<Result, int, bool> shouldYield, Guid? queueJobId = null)
        {
            ArgumentNullException.ThrowIfNull(shouldYield);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_running) throw new InvalidOperationException("The render session is busy.");
                _running = true;
                VerifiedPrefix = ShotCount = null;
                try
                {
                    RenderCore(project, manifest, true, this, shouldYield, queueJobId);
                    return Result.Completed;
                }
                catch (YieldRequest request) { return request.Reason; }
                catch
                {
                    // 清单解析、校验等发生在分配 GPU 之前的错误也会令上次设备失效。
                    ReleaseContext();
                    throw;
                }
                finally { _running = false; }
            }
        }

        internal bool CanReuse => _context is { IsDeviceLost: false };

        internal VulkanWindowContext GetContext()
        {
            if (!CanReuse) ReleaseContext();
            return _context ??= new VulkanWindowContext();
        }

        internal void ReleaseContext()
        {
            var context = _context;
            _context = null;
            if (context?.IsDeviceLost == true) context.Abandon();
            else context?.Dispose();
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_running) throw new InvalidOperationException("The render session is busy.");
                _disposed = true;
                ReleaseContext();
            }
        }
    }

    private sealed class YieldRequest(RenderSession.Result reason) : Exception
    {
        internal RenderSession.Result Reason { get; } = reason;
    }

    public static void Render(string project, string manifest, bool resume = false)
    {
        using var session = new RenderSession();
        RenderCore(project, manifest, resume, session, null);
    }

    private static void RenderCore(string project, string manifest, bool resume, RenderSession session,
        Func<RenderSession.Result, int, bool>? shouldYield, Guid? queueJobId = null)
    {
        var shots = JsonSerializer.Deserialize<Shot[]>(File.ReadAllText(manifest), Json);
        if (shots is not { Length: > 0 }) throw new ArgumentException("Expected a nonempty array of shots.");
        session.ShotCount = shots.Length;
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < shots.Length; i++)
        {
            var s = shots[i];
            if (s is null || string.IsNullOrWhiteSpace(s.Camera) || string.IsNullOrWhiteSpace(s.Path) ||
                s.ReserveMiB is < 0 or > 131072 || s.Width is < 16 or > 8192 || s.Height is < 16 or > 8192 || s.Samples is < 1 or > 16384 ||
                (!s.Exr && !s.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Invalid camera, PNG/EXR path, size or samples at index {i}.");
            if (s.Exr && !s.PathTracing)
                throw new ArgumentException($"EXR requires path tracing at index {i}.");
            if (s.TemporalGroup != null && (resume || !s.Oidn || string.IsNullOrWhiteSpace(s.TemporalGroup)))
                throw new ArgumentException($"Temporal groups require OIDN without --resume at index {i}.");
            if (s.Position != null || s.Target != null)
            {
                if (s.Position is not [var x, var y, var z] || s.Target is not [var tx, var ty, var tz] ||
                    System.Numerics.Vector3.DistanceSquared(new(x,y,z), new(tx,ty,tz)) is not (>= .0001f and < float.PositiveInfinity))
                    throw new ArgumentException($"Invalid camera position or target at index {i}.");
            }
            if (s.Oidn && !s.PathTracing)
                throw new ArgumentException($"OIDN requires path tracing at index {i}.");
            var path = Path.GetFullPath(s.Path, root);
            if (!paths.Add(path) || (!resume && File.Exists(path))) throw new IOException($"Output already exists or repeated: {path}");
            shots[i] = s with { Path = path, Project = s.Project is null ? Path.GetFullPath(project) : Path.GetFullPath(s.Project, root) };
        }
        var skip = new bool[shots.Length];
        var verifiedProjects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var self = Process.GetCurrentProcess();
        var started = self.StartTime.ToUniversalTime().Ticks;
        var file = Path.Combine(Folder, $"{self.Id}-{started}.json");
        using var slot = new Mutex(false, @"Local\MVoxel.OfflineGpu");
        var index = 0;
        bool acquired = false;
        bool publish = true;
        long? lastFree = null, lastNeed = null;
        long sampleStarted = 0;
        void CheckControl(RenderSession.Result point = RenderSession.Result.Control)
        {
            if (shouldYield?.Invoke(point, index) == true)
                throw new YieldRequest(point);
        }
        long nextPoll = 0;
        void PollVerification()
        {
            // 大型工程和长清单的核验可能持续数分钟。限制队列锁频率，避免逐文件读取队列。
            var now = Environment.TickCount64;
            if (now < nextPoll) return;
            nextPoll = now + 500;
            CheckControl();
        }
        Action? poll = shouldYield is null ? null : PollVerification;
        void Acquire(bool betweenLists = false)
        {
            try
            {
                acquired = slot.WaitOne(0);
                if (!acquired)
                {
                    // 其他进程已开始渲染。只在两份清单之间释放闲置设备，不能拆掉当前镜头的管线。
                    if (betweenLists) session.ReleaseContext();
                    if (shouldYield is null) acquired = slot.WaitOne(TimeSpan.FromHours(2));
                    else
                    {
                        var timer = Stopwatch.StartNew();
                        while (timer.Elapsed < TimeSpan.FromHours(2))
                        {
                            CheckControl();
                            if (slot.WaitOne(1000)) { acquired = true; break; }
                        }
                    }
                }
            }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("GPU queue timeout");
        }
        void Report(string state, long? availableMiB = null, long? neededMiB = null, int? samples = null)
        {
            var shot = shots[index];
            if (samples is null)
            {
                lastFree = availableMiB;
                lastNeed = neededMiB;
                if (state == "rendering") sampleStarted = Environment.TickCount64;
            }
            // 只估计本镜头采样，包含该镜头的初始化成本，不把降噪和写盘算入预计剩余时间。
            long? samplingSecondsLeft = shot.PathTracing && samples is > 0
                ? (long)Math.Ceiling((Environment.TickCount64 - sampleStarted) / 1000d *
                    Math.Max(0, shot.Samples - samples.Value) / samples.Value)
                : null;
            var line = JsonSerializer.Serialize(new { pid = self.Id, started, queueJobId, state, index, count = shots.Length,
                shot.Project, shot.Camera, shot.Path, shot.Width, shot.Height, shot.ReserveMiB, shot.PathTracing, shot.AdaptiveSampling, shot.Oidn, shot.TemporalGroup,
                availableMiB = lastFree, neededMiB = lastNeed, samples, target = shot.PathTracing ? shot.Samples : 0,
                samplingSecondsLeft }, Json);
            if (publish)
            {
                try
                {
                    Directory.CreateDirectory(Folder);
                    File.WriteAllText(file + ".tmp", line);
                    File.Move(file + ".tmp", file, true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    publish = false;
                    Console.Error.WriteLine($"Live status unavailable: {ex.Message}");
                }
            }
            if (samples is null) Console.WriteLine(line);
        }
        void AdvanceCompleted()
        {
            while (index < shots.Length && skip[index])
            {
                Report("skipped");
                index++;
            }
            session.VerifiedPrefix = index;
        }
        try
        {
            if (resume)
            {
                var assetRoots = shots.Select(s => Path.Combine(s.Project!, "Assets") + Path.DirectorySeparatorChar)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                for (; index < shots.Length; index++)
                {
                    poll?.Invoke();
                    var shot = shots[index];
                    if (assetRoots.Any(rootPath => shot.Path.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase)))
                        throw new IOException($"Use an output folder outside project Assets with --resume: {shot.Path}");
                    var receipt = ReceiptPath(shot);
                    if (!File.Exists(shot.Path) && !File.Exists(receipt)) continue;
                    if (!File.Exists(shot.Path) || !File.Exists(receipt))
                        throw new IOException($"Incomplete output pair. Move the existing image or receipt aside: {shot.Path}");
                    if (!verifiedProjects.TryGetValue(shot.Project!, out var hash))
                        verifiedProjects[shot.Project!] = hash = ProjectHash(shot.Project!, poll);
                    var saved = JsonSerializer.Deserialize<Receipt>(File.ReadAllText(receipt), Json);
                    if (JsonSerializer.Serialize(saved, Json) != JsonSerializer.Serialize(Completion(shot, hash), Json))
                        throw new IOException($"Shot, renderer, project or image changed. Choose a new output: {shot.Path}");
                    skip[index] = true;
                }
                index = 0;
                AdvanceCompleted();
                if (index == shots.Length) return;
            }
            Report("queued");
            Acquire(betweenLists: true);
            // 锁等待期间队列可能已调整。镜头边界也重新检查，不打断已提交的镜头。
            CheckControl(RenderSession.Result.HigherPriority);
            Report(session.CanReuse ? "reusingContext" : "initializing");
            var context = session.GetContext();
            var budget = VulkanHardwareRayTracing.EnumerateExtensions(context.Api, context.PhysicalDevice)
                .Contains("VK_EXT_memory_budget");
            while (index < shots.Length)
            {
                var first = shots[index];
                int end = index + 1;
                while (end < shots.Length && string.Equals(shots[end].Project, first.Project, StringComparison.OrdinalIgnoreCase)) end++;
                Report("loading");
                string? hash = null;
                if (resume)
                {
                    hash = ProjectHash(first.Project!, poll);
                    if (verifiedProjects.TryGetValue(first.Project!, out var previous) && hash != previous)
                        throw new IOException($"Project changed during this render job: {first.Project}");
                    verifiedProjects[first.Project!] = hash;
                }
                var batch = resume ? Enumerable.Range(index, end - index).Where(i => !skip[i]).Select(i => shots[i]).ToArray()
                    : shots[index..end];
                ImGuiEditorWindow.RenderOffline(context, batch, (voxels, shot) =>
                {
                    long need = 192L + shot.ReserveMiB + (shot.Width * (long)shot.Height * (shot.TemporalGroup != null ? 128 : shot.Oidn ? 112 : 96) + voxels * 96) / 1048576;
                    var wait = Stopwatch.StartNew();
                    long? free = budget ? AvailableMiB(context) : null;
                    while (free < need)
                    {
                        Report("waitingForMemory", free, need);
                        if (wait.Elapsed.TotalMinutes >= 5) throw new TimeoutException("Insufficient GPU budget");
                        if (shouldYield?.Invoke(RenderSession.Result.MemoryPressure, index) == true)
                            throw new YieldRequest(RenderSession.Result.MemoryPressure);
                        // 大任务让出槽位，显存较小的其他批次仍有机会执行。
                        slot.ReleaseMutex();
                        acquired = false;
                        Thread.Sleep(2000);
                        Acquire();
                        free = AvailableMiB(context);
                    }
                    CheckControl();
                    Report("rendering", free, need);
                }, samples =>
                {
                    Report("rendering", samples: samples);
                    // 约每秒一次，在写图前退出。已开始写文件时先让图片与完成记录成对落盘。
                    CheckControl(RenderSession.Result.Sampling);
                }, () =>
                {
                    if (hash is not null) RecordCompletion(shots[index], hash);
                    Report("completed");
                    index++;
                    AdvanceCompleted();
                    if (index < shots.Length) CheckControl(RenderSession.Result.HigherPriority);
                }, () => CheckControl(RenderSession.Result.Sampling));
            }
        }
        catch (YieldRequest request)
        {
            // 暂停、取消与显存让位都应归还设备。仅优先级切换时继续复用。
            if (request.Reason != RenderSession.Result.HigherPriority) session.ReleaseContext();
            throw;
        }
        catch (Exception error)
        {
            session.ReleaseContext();
            Console.WriteLine(JsonSerializer.Serialize(new { state = "failed", index,
                path = index < shots.Length ? shots[index].Path : null, error = error.Message }, Json));
            throw;
        }
        finally
        {
            try
            {
                if (shouldYield is null) session.ReleaseContext();
            }
            finally
            {
                if (acquired) slot.ReleaseMutex();
            }
            try
            {
                File.Delete(file);
                File.Delete(file + ".tmp");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static unsafe long? AvailableMiB(VulkanWindowContext context)
    {
        PhysicalDeviceMemoryBudgetPropertiesEXT budget = new() { SType = StructureType.PhysicalDeviceMemoryBudgetPropertiesExt };
        PhysicalDeviceMemoryProperties2 info = new() { SType = StructureType.PhysicalDeviceMemoryProperties2, PNext = &budget };
        context.Api.GetPhysicalDeviceMemoryProperties2(context.PhysicalDevice, &info);
        long? free = null;
        for (int i = 0; i < info.MemoryProperties.MemoryHeapCount; i++)
        {
            if ((info.MemoryProperties.MemoryHeaps[i].Flags & MemoryHeapFlags.DeviceLocalBit) == 0) continue;
            long remaining = ((long)budget.HeapBudget[i] - (long)budget.HeapUsage[i]) / 1048576;
            free = Math.Max(free ?? 0, remaining);
        }
        return free;
    }
}

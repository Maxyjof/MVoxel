using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using MVoxel.Editor.Rendering.Vulkan;
using Silk.NET.Vulkan;

namespace MVoxel.Editor;

/// <summary>跨进程共享离线 GPU 槽位。磁盘清单和输出均由调用者指定。</summary>
public static class OfflineRenderer
{
    internal sealed record Shot(string Camera, string Path, int Width = 1280, int Height = 720,
        int Samples = 128, bool PathTracing = true, bool Denoise = true, string? Project = null, int ReserveMiB = 256);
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

    public static void Render(string project, string manifest)
    {
        var shots = JsonSerializer.Deserialize<Shot[]>(File.ReadAllText(manifest), Json);
        if (shots is not { Length: > 0 }) throw new ArgumentException("Expected a nonempty array of shots.");
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < shots.Length; i++)
        {
            var s = shots[i];
            if (s is null || string.IsNullOrWhiteSpace(s.Camera) || string.IsNullOrWhiteSpace(s.Path) ||
                s.ReserveMiB is < 0 or > 131072 || s.Width is < 16 or > 8192 || s.Height is < 16 or > 8192 || s.Samples is < 1 or > 16384 ||
                !s.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Invalid camera, PNG path, size or samples at index {i}.");
            var path = Path.GetFullPath(s.Path, root);
            if (!paths.Add(path) || File.Exists(path)) throw new IOException($"Output already exists or repeated: {path}");
            shots[i] = s with { Path = path, Project = s.Project is null ? Path.GetFullPath(project) : Path.GetFullPath(s.Project, root) };
        }
        using var self = Process.GetCurrentProcess();
        var started = self.StartTime.ToUniversalTime().Ticks;
        var file = Path.Combine(Folder, $"{self.Id}-{started}.json");
        using var slot = new Mutex(false, @"Local\MVoxel.OfflineGpu");
        var index = 0;
        bool acquired = false;
        bool publish = true;
        long? lastFree = null, lastNeed = null;
        void Acquire()
        {
            try { acquired = slot.WaitOne(TimeSpan.FromHours(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("GPU queue timeout");
        }
        void Report(string state, long? availableMiB = null, long? neededMiB = null, int? samples = null)
        {
            var shot = shots[index];
            if (samples is null) { lastFree = availableMiB; lastNeed = neededMiB; }
            var line = JsonSerializer.Serialize(new { pid = self.Id, started, state, index, count = shots.Length,
                shot.Project, shot.Camera, shot.Path, shot.Width, shot.Height, shot.ReserveMiB, shot.PathTracing,
                availableMiB = lastFree, neededMiB = lastNeed, samples, target = shot.PathTracing ? shot.Samples : 0 }, Json);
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
        try
        {
            Report("queued");
            Acquire();
            Report("initializing");
            using var context = new VulkanWindowContext();
            var budget = VulkanHardwareRayTracing.EnumerateExtensions(context.Api, context.PhysicalDevice)
                .Contains("VK_EXT_memory_budget");
            while (index < shots.Length)
            {
                var first = shots[index];
                int end = index + 1;
                while (end < shots.Length && string.Equals(shots[end].Project, first.Project, StringComparison.OrdinalIgnoreCase)) end++;
                Report("loading");
                ImGuiEditorWindow.RenderOffline(context, shots[index..end], (voxels, shot) =>
                {
                    long need = 192L + shot.ReserveMiB + (shot.Width * (long)shot.Height * 96 + voxels * 96) / 1048576;
                    var wait = Stopwatch.StartNew();
                    long? free = budget ? AvailableMiB(context) : null;
                    while (free < need)
                    {
                        Report("waitingForMemory", free, need);
                        if (wait.Elapsed.TotalMinutes >= 5) throw new TimeoutException("Insufficient GPU budget");
                        // 大任务让出槽位，显存较小的其他批次仍有机会执行。
                        slot.ReleaseMutex();
                        acquired = false;
                        Thread.Sleep(2000);
                        Acquire();
                        free = AvailableMiB(context);
                    }
                    Report("rendering", free, need);
                }, samples => Report("rendering", samples: samples), () => { Report("completed"); index++; });
            }
        }
        catch (Exception error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { state = "failed", index,
                path = index < shots.Length ? shots[index].Path : null, error = error.Message }, Json));
            throw;
        }
        finally
        {
            if (acquired) slot.ReleaseMutex();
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

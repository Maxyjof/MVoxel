using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MVoxel.Core;
using MVoxel.Editor;
using RenderResult = MVoxel.Editor.OfflineRenderer.RenderSession.Result;

namespace MVoxel.Cli;

internal static partial class Program
{
    private static void PrintQueueHelp()
    {
        Console.WriteLine("  --queue add <project> <shots.json> [priority]   Queue a render list. Larger integers run first.");
        Console.WriteLine("  --queue list | run [--watch] | stop   Process queued lists with --resume. Stop after this list.");
        Console.WriteLine("  --queue priority <id> <priority> | cancel <id> | retry <id> | prune <id>");
    }

    private static int RunQueue(string[] args)
    {
        if (args is [_] or [_, "--help" or "-h"])
        {
            PrintQueueHelp();
            return 0;
        }
        return RenderQueue.Execute(args);
    }

    private static class RenderQueue
    {
        private static readonly string Folder = Path.Combine(AppPaths.DataDirectory, "RenderQueue");
        private static readonly string FileName = Path.Combine(Folder, "queue.json");
        private sealed record Job(Guid Id, string Project, string Manifest, int Priority, DateTimeOffset Created,
            string State = "queued", int Attempts = 0, DateTimeOffset? Started = null,
            DateTimeOffset? Finished = null, string? Error = null);
        private sealed class QueueData
        {
            public int Version { get; init; } = 1;
            public List<Job> Jobs { get; init; } = [];
            public bool StopRequested { get; set; }
        }

        // 锁文件仅用作内核句柄，崩溃后由系统释放。不能按文件是否存在判断工作进程存活。
        private static FileStream? TryLock(string name)
        {
            try { return File.Open(Path.Combine(Folder, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { return null; } // ERROR_SHARING_VIOLATION
        }

        private static FileStream LockState()
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (TryLock("state.lock") is { } gate) return gate;
                Thread.Sleep(25);
            }
            throw new IOException("Render queue is busy. Try again.");
        }

        private static QueueData Read()
        {
            if (!File.Exists(FileName)) return new();
            var data = JsonSerializer.Deserialize<QueueData>(File.ReadAllText(FileName), JsonOptions);
            if (data is not { Version: 1, Jobs: not null })
                throw new InvalidDataException($"Unknown render queue format: {FileName}");
            return data;
        }

        private static void Save(QueueData data) =>
            AtomicFile.WriteText(FileName, JsonSerializer.Serialize(data, JsonOptions));

        private static void Report(object result) => Console.WriteLine(JsonSerializer.Serialize(result, JsonOptions));

        // 持有工作锁时才可判定上次运行已中断。以原清单顺序重新排队，成图交给 --resume 复核。
        private static void Recover(QueueData data)
        {
            if (!data.StopRequested && !data.Jobs.Any(job => job.State == "running")) return;
            data.StopRequested = false;
            for (var i = 0; i < data.Jobs.Count; i++)
                if (data.Jobs[i].State == "running")
                    data.Jobs[i] = data.Jobs[i] with { State = "queued", Started = null };
            Save(data);
        }

        private static int Priority(string text) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : throw new ArgumentException("Priority must be a signed 32-bit integer.");

        private static bool IsActive(Job job) => job.State is "queued" or "running";

        private static Job? ActiveCopy(QueueData data, string project, string manifest) =>
            data.Jobs.Find(job => IsActive(job) &&
                string.Equals(job.Project, project, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(job.Manifest, manifest, StringComparison.OrdinalIgnoreCase));

        internal static int Execute(string[] args)
        {
            Directory.CreateDirectory(Folder);
            if (args is [_, "run"] or [_, "run", "--watch"])
                return ProcessLists(args.Length == 3);

            using var gate = LockState();
            using var idle = TryLock("worker.lock");
            var data = Read();
            if (idle is not null) Recover(data);
            switch (args)
            {
                case [_, "list"]:
                    Report(new { workerActive = idle is null, data.StopRequested, data.Jobs });
                    break;
                case [_, "stop"]:
                    data.StopRequested = idle is null;
                    Save(data);
                    Report(new { data.StopRequested });
                    break;
                case [_, "add", _, _] or [_, "add", _, _, _]:
                {
                    var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
                    var manifest = Path.GetFullPath(args[3]);
                    var priority = args.Length == 5 ? Priority(args[4]) : 0;
                    if (!Directory.Exists(project)) throw new DirectoryNotFoundException(project);
                    if (!File.Exists(manifest)) throw new FileNotFoundException($"Manifest not found: {manifest}");
                    if (ActiveCopy(data, project, manifest) is { } existing)
                    {
                        Report(new { added = false, job = existing });
                        break;
                    }
                    var job = new Job(Guid.NewGuid(), project, manifest, priority, DateTimeOffset.UtcNow);
                    data.Jobs.Add(job);
                    Save(data);
                    Report(new { added = true, job });
                    break;
                }
                case [_, "cancel" or "retry" or "prune", _] or [_, "priority", _, _]:
                {
                    var index = data.Jobs.FindIndex(j => j.Id.ToString().Equals(args[2], StringComparison.OrdinalIgnoreCase));
                    if (index < 0) throw new ArgumentException($"Unknown queue job: {args[2]}");
                    var job = data.Jobs[index];
                    if (args[1] == "prune" && !IsActive(job))
                    {
                        data.Jobs.RemoveAt(index);
                        Save(data);
                        Report(new { pruned = job.Id });
                        break;
                    }
                    var updated = args[1] switch
                    {
                        "cancel" when job.State == "queued" => job with { State = "cancelled", Finished = DateTimeOffset.UtcNow },
                        "priority" when job.State == "queued" => job with { Priority = Priority(args[3]) },
                        "retry" when job.State is "failed" or "cancelled" &&
                            ActiveCopy(data, job.Project, job.Manifest) is null =>
                            job with { State = "queued", Started = null, Finished = null, Error = null },
                        _ => throw new InvalidOperationException($"Cannot {args[1]} job {job.Id} in its current queue state.")
                    };
                    data.Jobs[index] = updated;
                    Save(data);
                    Report(updated);
                    break;
                }
                default: throw new ArgumentException("Unknown render queue arguments. See --queue --help.");
            }
            return 0;
        }

        private static FileStream StartWorker()
        {
            using var gate = LockState();
            var worker = TryLock("worker.lock") ?? throw new IOException("A worker already owns this render queue.");
            try
            {
                Recover(Read());
                return worker;
            }
            catch
            {
                worker.Dispose();
                throw;
            }
        }

        private static int ProcessLists(bool watch)
        {
            using var worker = StartWorker();
            // 每个 ID 的冷却期只在本次 worker 内有效。中断重启后立刻重新检查设备预算。
            var delayed = new Dictionary<Guid, (int Shot, long FirstWait, long RetryAfter)>();
            OfflineRenderer.RenderSession? session = null;
            int failures = 0;

            bool Ready(Job candidate) => candidate.State == "queued" &&
                (!delayed.TryGetValue(candidate.Id, out var wait) || Environment.TickCount64 >= wait.RetryAfter);

            try
            {
                while (true)
                {
                    Job? job;
                    bool waiting;
                    using (LockState())
                    {
                        var data = Read();
                        if (data.StopRequested)
                        {
                            data.StopRequested = false;
                            Save(data);
                            break;
                        }
                        // MaxBy 在优先级相同时保留首项，列表顺序即入队顺序。
                        job = data.Jobs.Where(Ready).MaxBy(j => j.Priority);
                        waiting = job is null && data.Jobs.Any(j => j.State == "queued");
                        if (job is not null)
                        {
                            var index = data.Jobs.IndexOf(job);
                            job = job with { State = "running", Started = DateTimeOffset.UtcNow, Attempts = job.Attempts + 1 };
                            data.Jobs[index] = job;
                            Save(data);
                        }
                    }
                    if (job is null)
                    {
                        // 常驻仅保留调度器。队列空闲时释放 GPU，不在状态锁内等待设备。
                        session?.Dispose();
                        session = null;
                        if (!watch && !waiting) break;
                        Thread.Sleep(1000);
                        continue;
                    }

                    bool ShouldYield(RenderResult reason, int shot)
                    {
                        using var gate = LockState();
                        var data = Read();
                        if (reason == RenderResult.HigherPriority)
                            return data.Jobs.Any(other => Ready(other) && other.Priority > job.Priority);

                        long now = Environment.TickCount64;
                        long first = delayed.TryGetValue(job.Id, out var wait) && wait.Shot == shot ? wait.FirstWait : now;
                        if (now - first >= 300_000) throw new TimeoutException("Insufficient GPU budget");
                        // 仅在有其他可运行清单时重新调度，避免空队列反复创建设备。
                        bool defer = data.Jobs.Any(Ready);
                        delayed[job.Id] = (shot, first, defer ? now + 5000 : now);
                        return defer;
                    }

                    Report(new { queueJob = job });
                    string? error = null;
                    var outcome = RenderResult.Completed;
                    try
                    {
                        session ??= new OfflineRenderer.RenderSession();
                        outcome = session.RenderQueued(job.Project, job.Manifest, ShouldYield);
                    }
                    catch (Exception ex)
                    {
                        error = ex.Message;
                        failures++;
                    }

                    // 渲染期间允许其他进程增删待处理项。重新读取并按 ID 合并，不能覆盖同期提交。
                    using (LockState())
                    {
                        var data = Read();
                        int index = data.Jobs.FindIndex(j => j.Id == job.Id && j.State == "running");
                        if (index < 0) throw new InvalidDataException($"Lost render queue entry: {job.Id}");
                        if (outcome == RenderResult.Completed)
                        {
                            delayed.Remove(job.Id);
                            job = job with { State = error is null ? "completed" : "failed", Finished = DateTimeOffset.UtcNow, Error = error };
                        }
                        else job = job with { State = "queued", Started = null };
                        data.Jobs[index] = job;
                        Save(data);
                    }
                    if (outcome == RenderResult.Completed) Report(new { queueJob = job });
                    else Report(new { queueJob = job, deferred = outcome.ToString() });
                }
            }
            finally { session?.Dispose(); }
            return failures == 0 ? 0 : 1;
        }
    }
}

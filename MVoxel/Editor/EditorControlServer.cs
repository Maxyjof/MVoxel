using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using MVoxel.Core;

namespace MVoxel.Editor;

/// <summary>
/// 为本机 CLI 提供受控的编辑器命令通道
/// </summary>
internal sealed class EditorControlServer : IDisposable
{
    private const int MaximumRequestChars = 4 * 1024 * 1024;
    private const int MaximumResponseChars = 4 * 1024 * 1024;
    private static readonly JsonDocumentOptions RequestJsonOptions = new() { MaxDepth = 32 };
    private readonly string _pipeName = $"MVoxel.Editor.{Environment.ProcessId}";
    private readonly Func<JsonElement, object?> _handler;
    private sealed record PendingRequest(JsonElement Request, TaskCompletionSource<object?> Completion);
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _worker;
    private readonly AutoResetEvent _requestReady = new(false);

    // 后台窗口休眠时，管道命令无需等到下一次低频刷新。
    internal void WaitForRequest(int milliseconds) => _requestReady.WaitOne(milliseconds);
    private readonly ConcurrentQueue<PendingRequest> _pendingRequests = new();


    /// <summary>
    /// 创建编辑器命令服务
    /// </summary>
    /// <param name="handler">主线程安全的命令处理器</param>
    public EditorControlServer(Func<JsonElement, object?> handler)
    {
        _handler = handler;
    }

    /// <summary>
    /// 启动本机命名管道服务
    /// </summary>
    public void Start()
    {
        try
        {
            AtomicFile.WriteText(AppPaths.EditorEndpointPath, _pipeName, backupExtension: null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MVoxelLog.Warn($"无法写入本机控制端点，已跳过 CLI 服务：{exception.Message}");
            return;
        }
        _worker = Task.Run(RunAsync);
        MVoxelLog.Info($"编辑器 CLI 通道已启动：{_pipeName}");
    }

    internal void PumpOnMainThread()
    {
        while (_pendingRequests.TryDequeue(out var pending))
        {
            if (pending.Completion.Task.IsCanceled)
                continue;
            try { pending.Completion.TrySetResult(_handler(pending.Request)); }
            catch (Exception exception) { pending.Completion.TrySetException(exception); }
        }
    }

    /// </summary>
    private async Task RunAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_cancellation.Token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                try
                {
                    var line = await reader.ReadLineAsync(_cancellation.Token);
                    if (line is null || line.Length > MaximumRequestChars) throw new InvalidDataException(UiText.Get("编辑器命令请求过大"));
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    using var document = JsonDocument.Parse(line, RequestJsonOptions);
                    var completion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pendingRequests.Enqueue(new PendingRequest(document.RootElement.Clone(), completion));
                    _requestReady.Set();
                    object? result;
                    try { result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(30), _cancellation.Token); }
                    catch (TimeoutException)
                    {
                        // 队列中的编辑超时后不能在用户重试时又执行一次。
                        completion.TrySetCanceled();
                        throw;
                    }
                    var response = JsonSerializer.Serialize(new { ok = true, result });
                    if (response.Length > MaximumResponseChars) throw new InvalidDataException(UiText.Get("编辑器命令响应过大"));
                    await writer.WriteLineAsync(response);
                }
                catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    MVoxelLog.Warn($"编辑器 CLI 命令失败：{exception.Message}");
                    var error = exception.Message.Length > 1024 ? exception.Message[..1024] : exception.Message;
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { ok = false, error }));
                }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                MVoxelLog.Warn($"编辑器 CLI 命令处理失败：{exception.Message}");
            }
        }
    }

    /// <summary>
    /// 停止本机命名管道服务
    /// </summary>
    public void Dispose()
    {
        _cancellation.Cancel();
        while (_pendingRequests.TryDequeue(out var pending))
            pending.Completion.TrySetCanceled();
        try { _worker?.Wait(TimeSpan.FromSeconds(1)); } catch (Exception) { }
        if (_worker is null || _worker.IsCompleted) _requestReady.Dispose();
        _cancellation.Dispose();
        if (_worker is null) return;
        try
        {
            if (File.Exists(AppPaths.EditorEndpointPath) &&
                File.ReadAllText(AppPaths.EditorEndpointPath).Trim() == _pipeName)
                File.Delete(AppPaths.EditorEndpointPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MVoxelLog.Warn($"清理编辑器控制端点失败：{exception.Message}");
        }
    }
}

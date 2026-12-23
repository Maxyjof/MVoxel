using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MVoxel.Rendering;

/// <summary>OIDN 2.5.1 RT。首个请求才加载运行时，滤波参数和缓冲只在同一设备、同一尺寸下复用。</summary>
internal static class OidnDenoiser
{
    private const int Cpu = 1, Sycl = 2, Cuda = 3, Hip = 4, Float3 = 3, DeviceStorage = 2;
    private const int IdleMs = 15_000;
    private static readonly Lazy<Api> Library = new(Load);
    private static readonly object Gate = new();
    private static readonly System.Threading.Timer IdleTimer = new(ReleaseIdle, null, Timeout.Infinite, Timeout.Infinite);
    private static Session? _session;
    private static long _lastUse;

    internal static void EnsureAvailable() => _ = Library.Value;

    internal static float[] Denoise(float[] rgb, int width, int height) =>
        Denoise(rgb, width, height, OidnBackend.Cpu, out _, out _);

    internal static float[] Denoise(float[] rgb, int width, int height, OidnBackend backend,
        out OidnBackend actual, out string? fallback)
    {
        if (width <= 0 || height <= 0 || rgb.LongLength != (long)width * height * 3)
            throw new ArgumentException("OIDN requires packed RGB float pixels.", nameof(rgb));
        if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
        foreach (var component in rgb)
            if (!float.IsFinite(component) || component < 0)
                throw new InvalidOperationException("OIDN requires non-negative finite linear HDR input.");

        var api = Library.Value;
        var output = GC.AllocateUninitializedArray<float>(rgb.Length);
        // 预览和视频可以来自不同线程。不能在某一帧的上传、执行、下载之间改绑图像或销毁设备。
        lock (Gate)
        {
            if (_session is not null && !_session.Matches(backend, width, height))
                ReleaseSession();
            try
            {
                if (_session is { } cached)
                {
                    try
                    {
                        cached.Process(rgb, output);
                        actual = cached.Backend;
                        fallback = cached.Fallback;
                        return output;
                    }
                    catch (InvalidOperationException ex) when (cached.Backend != OidnBackend.Cpu)
                    {
                        fallback = $"{cached.Backend}: {ex.Message}";
                        ReleaseSession();
                    }
                }
                else
                {
                    fallback = null;
                    if (backend != OidnBackend.Cpu)
                    {
                        // 物理设备按 OIDN 估计速度排序。显式指定后端时只尝试该类 GPU。
                        foreach (var gpu in api.Gpus)
                        {
                            if (backend != OidnBackend.Auto && gpu.Backend != backend) continue;
                            try
                            {
                                _session = new Session(api, backend, gpu.Backend, gpu.Id, width, height, null);
                                _session.Process(rgb, output);
                                actual = gpu.Backend;
                                fallback = null;
                                return output;
                            }
                            catch (InvalidOperationException ex)
                            {
                                ReleaseSession();
                                fallback = $"{gpu.Backend}: {ex.Message}";
                            }
                        }
                        fallback ??= api.GpuError;
                        fallback ??= backend == OidnBackend.Auto
                            ? "No supported OIDN GPU found."
                            : $"No compatible {backend} device or driver found.";
                    }
                }

                // 使用完整原始输入再跑一遍 CPU，不能重用失败的 GPU 缓冲或省略降噪。
                actual = OidnBackend.Cpu;
                _session = new Session(api, backend, actual, -1, width, height, fallback);
                _session.Process(rgb, output);
                return output;
            }
            catch
            {
                ReleaseSession();
                throw;
            }
            finally
            {
                _lastUse = Environment.TickCount64;
                IdleTimer.Change(IdleMs, Timeout.Infinite);
            }
        }
    }

    private static void ReleaseIdle(object? state)
    {
        lock (Gate)
        {
            long remaining = IdleMs - (Environment.TickCount64 - _lastUse);
            if (remaining > 0) IdleTimer.Change((int)remaining, Timeout.Infinite);
            else ReleaseSession();
        }
    }

    private static void ReleaseSession()
    {
        _session?.Dispose();
        _session = null;
    }

    private sealed class Session : IDisposable
    {
        private readonly Api _api;
        private readonly OidnBackend _requested;
        private readonly int _width, _height;
        private readonly nuint _bytes;
        private nint _device, _buffer, _filter;
        internal OidnBackend Backend { get; }
        internal string? Fallback { get; }

        internal Session(Api api, OidnBackend requested, OidnBackend backend, int physicalId,
            int width, int height, string? fallback)
        {
            _api = api;
            _requested = requested;
            Backend = backend;
            Fallback = fallback;
            _width = width;
            _height = height;
            _bytes = checked((nuint)width * (nuint)height * 3 * sizeof(float));
            try
            {
                _device = api.CreateDevice(physicalId);
                // OIDN RT 支持原地滤波。显存中只保留一幅 float3 图；原始图始终在调用方手里。
                _buffer = api.NewBuffer(_device, _bytes, DeviceStorage);
                api.Check(_device, "allocate image buffer", _buffer == 0);
                _filter = api.NewFilter(_device, "RT");
                api.Check(_device, "create RT filter", _filter == 0);
                api.Image(_filter, "color", _buffer, Float3, (nuint)width, (nuint)height, 0, 0, 0);
                api.Image(_filter, "output", _buffer, Float3, (nuint)width, (nuint)height, 0, 0, 0);
                api.FilterBool(_filter, "hdr", 1);
                // maxMemoryMB 是滤波器分块预算，不包含输入输出和驱动本身的占用。
                api.FilterInt(_filter, "maxMemoryMB", backend == OidnBackend.Cpu ? 1024 : 256);
                api.Check(_device, "configure linear HDR images");
                api.CommitFilter(_filter);
                api.Check(_device, "commit RT filter");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool Matches(OidnBackend backend, int width, int height) =>
            backend == _requested && width == _width && height == _height;

        internal unsafe void Process(float[] source, float[] output)
        {
            fixed (float* src = source)
                _api.WriteBuffer(_buffer, 0, _bytes, (nint)src);
            _api.Check(_device, "upload color");
            _api.ExecuteFilter(_filter);
            _api.Check(_device, "execute RT filter");
            fixed (float* dst = output)
                _api.ReadBuffer(_buffer, 0, _bytes, (nint)dst);
            _api.Check(_device, "read filtered color");
            foreach (var component in output)
                if (!float.IsFinite(component))
                    throw new InvalidOperationException("OIDN returned a non-finite color.");
        }

        public void Dispose()
        {
            if (_filter != 0) _api.ReleaseFilter(_filter);
            if (_buffer != 0) _api.ReleaseBuffer(_buffer);
            if (_device != 0) _api.ReleaseDevice(_device);
            _filter = _buffer = _device = 0;
        }
    }

    private static Api Load()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !System.Runtime.Intrinsics.X86.Sse41.IsSupported)
            throw new PlatformNotSupportedException("MVoxel OIDN requires Windows x64 and SSE4.1.");

        var directory = Path.Combine(AppContext.BaseDirectory, "OIDN");
        // OIDN 首次枚举时会自动查找设备插件。加载主库前核对所有随包模块，即使本次只选 CPU。
        (string File, string Sha256)[] modules =
        [
            ("OpenImageDenoise_core.dll", "18557E4424297ED892F2A0285DD565EC9065234A84BAC1B84D16FD995371A422"),
            ("OpenImageDenoise_device_cpu.dll", "E22617F115AE4056C3417983545AEBED1D75AC7C1BACA086C39D18A84BF47D78"),
            ("OpenImageDenoise_device_cuda.dll", "2216A1F96AE5C1C0B0A879B6A1F6C5FDAEE409473DAFB96751B1C27C29D321BA"),
            ("OpenImageDenoise_device_hip.dll", "8EECA7E5D2A1A07E48D1B7D52821C1D3FB7B51A6A87DECFA400545250E1B1385"),
            ("OpenImageDenoise_device_sycl.dll", "EFDC2CC3ED34F3E2A3CF121BBB30971C189DF1860B3EEF5E22032EBCA13ACF4C"),
            ("OpenImageDenoise.dll", "64CEB78B1E10342A5323EAD6F346D7F2B2E1C69FE17C399BEBBCEF3DF26BED16"),
            ("sycl9.dll", "284F530EA2628B82AC390F7A3FBD9F59C0AC49441D99014533C5142B21A4E05B"),
            ("tbb12.dll", "454EA95817CD33B837540BBFE21F6BF415F6FBF2AD712C2353896D17492E763D"),
            ("tbbbind_2_0.dll", "079C0B806DEB20F25373DC8CCEC25E7177B1C0122D4DE62581511E3E2AD62A10"),
            ("tbbbind_2_5.dll", "F6E5705D2958C6469613631AC204395E2EB323BF21208BB407D1AB5B0DBE95DA"),
            ("tbbbind.dll", "613A327BB40BBB94DE51BF44E340CD3507F69BD756AF78F65AA68A56ACBE24A3"),
            ("ur_adapter_level_zero_v2.dll", "CE584F1FE8CF15B8B4C761819D3E00A1E621BBDA461CCF97475209121919CEB3"),
            ("ur_adapter_level_zero.dll", "7C3D21ADC1A43C6FFA9A2D6D9332DEC3DC8BE0A14882D1BF3668B0584B9CFEEC"),
            ("ur_loader.dll", "BD41294460D41EABF1E25A58CD924B02148F569251167398C2B60E65ECFC3A50"),
            ("ur_win_proxy_loader.dll", "1B84F40BE694C2046C1BFB79454F02E73B32ED6F0EFC649C00207CD9A8DA7B8A")
        ];
        foreach (var (name, expected) in modules)
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path))
            {
                // 兼容最初只分发 CPU 后端的安装目录。GPU 组件缺失时不能阻断 CPU。
                if (name is "tbb12.dll" or "OpenImageDenoise_core.dll" or
                    "OpenImageDenoise_device_cpu.dll" or "OpenImageDenoise.dll")
                    throw new InvalidOperationException($"Missing OIDN component: {path}.");
                continue;
            }
            using var stream = File.OpenRead(path);
            if (Convert.ToHexString(SHA256.HashData(stream)) != expected)
                throw new InvalidOperationException($"Unexpected OIDN binary: {path}. Restore the bundled OIDN 2.5.1 files.");
        }

        // 只按绝对路径加载，依赖在本包目录及 System32 内解析。各插件所需的显卡驱动并不随程序分发。
        nint LoadModule(string name) => NativeLibrary.Load(Path.Combine(directory, name), typeof(OidnDenoiser).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        foreach (var name in new[] { "tbb12.dll", "OpenImageDenoise_core.dll", "OpenImageDenoise_device_cpu.dll" })
            LoadModule(name);
        foreach (var name in new[] { "OpenImageDenoise_device_cuda.dll", "OpenImageDenoise_device_hip.dll",
            "ur_win_proxy_loader.dll", "ur_loader.dll", "sycl9.dll", "OpenImageDenoise_device_sycl.dll" })
        {
            if (!File.Exists(Path.Combine(directory, name))) continue;
            try { LoadModule(name); }
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException)
            {
                // 当前 Windows 缺少对应驱动或驱动版本不兼容，随后由物理设备枚举判断。
            }
        }
        var api = new Api(LoadModule("OpenImageDenoise.dll"));
        try { api.DiscoverGpus(); }
        catch (InvalidOperationException error)
        {
            api.Gpus.Clear();
            api.GpuError = error.Message;
        }
        api.ReleaseDevice(api.CreateDevice(-1));
        return api;
    }

    // Windows x64 使用统一调用约定。名称均为 ASCII，C bool 占 1 字节，size_t 为无符号指针宽度。
    private delegate nint Create(int type);
    private delegate int DeviceCount();
    private delegate int DeviceType(int id, string name);
    private delegate nint BufferCreate(nint device, nuint bytes, int storage);
    private delegate void BufferTransfer(nint buffer, nuint offset, nuint bytes, nint host);
    private delegate nint Filter(nint device, string type);
    private delegate void Operation(nint handle);
    private delegate void SetBool(nint handle, string name, byte value);
    private delegate void SetInt(nint handle, string name, int value);
    private delegate int Error(nint device, out nint message);
    private delegate void SetImage(nint filter, string name, nint data, int format, nuint width, nuint height,
        nuint byteOffset, nuint pixelStride, nuint rowStride);

    private sealed class Api(nint library)
    {
        private static T Bind<T>(nint dll, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(dll, name));

        private readonly Create _newDevice = Bind<Create>(library, "oidnNewDevice");
        private readonly Create _newDeviceById = Bind<Create>(library, "oidnNewDeviceByID");
        internal readonly BufferCreate NewBuffer = Bind<BufferCreate>(library, "oidnNewBufferWithStorage");
        internal readonly BufferTransfer WriteBuffer = Bind<BufferTransfer>(library, "oidnWriteBuffer");
        internal readonly BufferTransfer ReadBuffer = Bind<BufferTransfer>(library, "oidnReadBuffer");
        internal readonly Operation ReleaseBuffer = Bind<Operation>(library, "oidnReleaseBuffer");
        private readonly SetInt _deviceInt = Bind<SetInt>(library, "oidnSetDeviceInt");
        private readonly SetBool _deviceBool = Bind<SetBool>(library, "oidnSetDeviceBool");
        private readonly Operation _commitDevice = Bind<Operation>(library, "oidnCommitDevice");
        private readonly Error _getError = Bind<Error>(library, "oidnGetDeviceError");
        internal readonly Operation ReleaseDevice = Bind<Operation>(library, "oidnReleaseDevice");
        internal readonly Filter NewFilter = Bind<Filter>(library, "oidnNewFilter");
        internal readonly SetImage Image = Bind<SetImage>(library, "oidnSetFilterImage");
        internal readonly SetBool FilterBool = Bind<SetBool>(library, "oidnSetFilterBool");
        internal readonly SetInt FilterInt = Bind<SetInt>(library, "oidnSetFilterInt");
        internal readonly Operation CommitFilter = Bind<Operation>(library, "oidnCommitFilter");
        internal readonly Operation ExecuteFilter = Bind<Operation>(library, "oidnExecuteFilter");
        internal readonly Operation ReleaseFilter = Bind<Operation>(library, "oidnReleaseFilter");

        internal readonly List<(int Id, OidnBackend Backend)> Gpus = new();
        internal string? GpuError;

        internal void DiscoverGpus()
        {
            var count = Bind<DeviceCount>(library, "oidnGetNumPhysicalDevices")();
            var getType = Bind<DeviceType>(library, "oidnGetPhysicalDeviceInt");
            for (int id = 0; id < count; id++)
            {
                var backend = getType(id, "type") switch
                {
                    Cuda => OidnBackend.Cuda,
                    Hip => OidnBackend.Hip,
                    Sycl => OidnBackend.Sycl,
                    _ => OidnBackend.Cpu
                };
                if (backend != OidnBackend.Cpu) Gpus.Add((id, backend));
            }
            Check(0, "enumerate devices");
        }

        internal nint CreateDevice(int physicalId)
        {
            var device = physicalId < 0 ? _newDevice(Cpu) : _newDeviceById(physicalId);
            try
            {
                Check(device, "create device", device == 0);
                if (physicalId < 0)
                {
                    _deviceInt(device, "numThreads", Math.Max(1, Environment.ProcessorCount - 1));
                    _deviceBool(device, "setAffinity", 0);
                    Check(device, "configure CPU device");
                }
                _commitDevice(device);
                Check(device, "commit device");
                return device;
            }
            catch
            {
                if (device != 0) ReleaseDevice(device);
                throw;
            }
        }

        internal void Check(nint device, string stage, bool missingHandle = false)
        {
            int code = _getError(device, out var text);
            if (code != 0 || missingHandle)
                throw new InvalidOperationException($"OIDN failed to {stage} ({code}): {Marshal.PtrToStringUTF8(text) ?? "no handle"}");
        }
    }
}

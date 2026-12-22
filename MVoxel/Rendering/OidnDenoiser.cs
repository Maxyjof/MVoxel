using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MVoxel.Rendering;

/// <summary>离线 CPU RT 滤波。只在显式请求时加载 OIDN，不改变进程的 DLL 搜索路径。</summary>
internal static class OidnDenoiser
{
    private const int Cpu = 1, Float3 = 3; // OpenImageDenoise/oidn.h, 2.5.1
    private static readonly Lazy<Api> Library = new(Load);

    internal static void EnsureAvailable() => _ = Library.Value;

    internal static unsafe float[] Denoise(float[] rgb, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgb.LongLength != (long)width * height * 3)
            throw new ArgumentException("OIDN requires packed RGB float pixels.", nameof(rgb));
        foreach (var component in rgb)
            if (!float.IsFinite(component) || component < 0)
                throw new InvalidOperationException("OIDN requires non-negative finite linear HDR input.");

        var api = Library.Value;
        var output = GC.AllocateUninitializedArray<float>(rgb.Length);
        var device = api.CreateDevice();
        try
        {
            // 过滤器保存调用方的指针，在释放过滤器之前两个数组均不可被 GC 移动。
            fixed (float* src = rgb, dst = output)
            {
                var filter = api.NewFilter(device, "RT");
                try
                {
                    api.Check(device, "create RT filter", filter == 0);
                    api.Image(filter, "color", (nint)src, Float3, (nuint)width, (nuint)height, 0, 0, 0);
                    api.Image(filter, "output", (nint)dst, Float3, (nuint)width, (nuint)height, 0, 0, 0);
                    api.FilterBool(filter, "hdr", 1);
                    api.FilterInt(filter, "maxMemoryMB", 1024);
                    api.Check(device, "configure linear HDR images");
                    api.CommitFilter(filter);
                    api.Check(device, "commit RT filter");
                    api.ExecuteFilter(filter);
                    api.Check(device, "execute RT filter");
                }
                finally
                {
                    if (filter != 0) api.ReleaseFilter(filter);
                }
            }
        }
        finally { api.ReleaseDevice(device); }

        foreach (var component in output)
            if (!float.IsFinite(component))
                throw new InvalidOperationException("OIDN returned a non-finite color.");
        return output;
    }

    private static Api Load()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            !System.Runtime.Intrinsics.X86.Sse41.IsSupported)
            throw new PlatformNotSupportedException("MVoxel OIDN requires Windows x64 and SSE4.1.");

        var directory = Path.Combine(AppContext.BaseDirectory, "OIDN");
        (string File, string Sha256)[] modules =
        [
            ("tbb12.dll", "454EA95817CD33B837540BBFE21F6BF415F6FBF2AD712C2353896D17492E763D"),
            ("OpenImageDenoise_core.dll", "18557E4424297ED892F2A0285DD565EC9065234A84BAC1B84D16FD995371A422"),
            ("OpenImageDenoise_device_cpu.dll", "E22617F115AE4056C3417983545AEBED1D75AC7C1BACA086C39D18A84BF47D78"),
            ("OpenImageDenoise.dll", "64CEB78B1E10342A5323EAD6F346D7F2B2E1C69FE17C399BEBBCEF3DF26BED16")
        ];
        foreach (var (name, expected) in modules)
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path))
                throw new InvalidOperationException($"OIDN 2.5.1 CPU component missing: {path}. Restore the OIDN folder or omit oidn.");
            using var stream = File.OpenRead(path);
            if (Convert.ToHexString(SHA256.HashData(stream)) != expected)
                throw new InvalidOperationException($"Unexpected OIDN binary: {path}. Restore the bundled OIDN 2.5.1 CPU files.");
        }

        // 依赖先载入，句柄在 CLI 进程内常驻，避免多镜头期间卸载线程运行时。
        nint library = 0;
        foreach (var (name, _) in modules)
        {
            try
            {
                library = NativeLibrary.Load(Path.Combine(directory, name), typeof(OidnDenoiser).Assembly,
                    DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
            {
                throw new InvalidOperationException($"Cannot load OIDN component {name}. Check the Windows x64 C++ runtime. {ex.Message}", ex);
            }
        }

        var api = new Api(library);
        // 在采样前确认 CPU 设备能初始化。实际处理时设备只存活一个镜头，及时释放工作区。
        api.ReleaseDevice(api.CreateDevice());
        return api;
    }

    // Windows x64 使用统一调用约定。名称均为 ASCII，C bool 占 1 字节，size_t 为无符号指针宽度。
    private delegate nint Create(int type);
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
        private readonly SetInt _deviceInt = Bind<SetInt>(library, "oidnSetDeviceInt");
        private readonly SetBool _deviceBool = Bind<SetBool>(library, "oidnSetDeviceBool");
        private readonly Operation _commitDevice = Bind<Operation>(library, "oidnCommitDevice");
        private readonly Error _getError = Bind<Error>(library, "oidnGetDeviceError");
        internal readonly Operation ReleaseDevice = Bind<Operation>(library, "oidnReleaseDevice");
        internal readonly Filter NewFilter = Bind<Filter>(library, "oidnNewFilter");
        internal readonly SetImage Image = Bind<SetImage>(library, "oidnSetSharedFilterImage");
        internal readonly SetBool FilterBool = Bind<SetBool>(library, "oidnSetFilterBool");
        internal readonly SetInt FilterInt = Bind<SetInt>(library, "oidnSetFilterInt");
        internal readonly Operation CommitFilter = Bind<Operation>(library, "oidnCommitFilter");
        internal readonly Operation ExecuteFilter = Bind<Operation>(library, "oidnExecuteFilter");
        internal readonly Operation ReleaseFilter = Bind<Operation>(library, "oidnReleaseFilter");

        internal nint CreateDevice()
        {
            var device = _newDevice(Cpu);
            try
            {
                Check(device, "create CPU device", device == 0);
                _deviceInt(device, "numThreads", Math.Max(1, Environment.ProcessorCount - 1));
                _deviceBool(device, "setAffinity", 0);
                Check(device, "configure CPU device");
                _commitDevice(device);
                Check(device, "commit CPU device");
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

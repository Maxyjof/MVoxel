using System.Diagnostics;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MVoxel.Core;
using Silk.NET.Shaderc;

namespace MVoxel.Editor.Rendering.Vulkan;

/// <summary>
/// Vulkan GLSL 到 SPIR-V 的运行时编译器
/// </summary>
internal static unsafe class VulkanShaderCompiler
{
    /// <summary>
    /// 把 GLSL 源码编译为 Vulkan 可加载的 SPIR-V 字节码
    /// </summary>
    internal static uint[] Compile(string source, ShaderKind shaderKind, string sourceName, bool rayTracing = false,
        bool vulkan11 = false, bool package = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(sourceName);
        byte[] sourceBytes = Encoding.UTF8.GetBytes(source);
        var cachePath = GetCachePath(sourceBytes, sourceName, shaderKind, rayTracing, vulkan11);
        var bundled = Path.Combine(AppContext.BaseDirectory, "Shaders", Path.GetFileName(cachePath));
        if (!package && TryReadCache(bundled, out var precompiled))
        {
            MVoxelLog.Info($"加载预编译着色器：{sourceName}");
            return precompiled;
        }
        if (!package && TryReadCache(cachePath, out var cached))
        {
            MVoxelLog.Info($"Vulkan Shader SPIR-V 缓存命中：{sourceName}");
            return cached;
        }

        var watch = Stopwatch.StartNew();
        Shaderc compilerApi = Shaderc.GetApi();
        Compiler* compiler = compilerApi.CompilerInitialize();
        if (compiler is null)
        {
            throw new InvalidOperationException(UiText.Get("无法创建 shaderc 编译器"));
        }

        CompileOptions* options = compilerApi.CompileOptionsInitialize();
        if (options is null)
        {
            compilerApi.CompilerRelease(compiler);
            throw new InvalidOperationException(UiText.Get("无法创建 shaderc 编译选项"));
        }

        try
        {
            compilerApi.CompileOptionsSetTargetEnv(options, TargetEnv.Vulkan,
                (uint)(rayTracing ? (vulkan11 ? EnvVersion.Vulkan11 : EnvVersion.Vulkan12) : EnvVersion.Vulkan10));
            // 硬件 RT 扩展需要 SPIR-V 1.4，普通 Compute 保持基础目标版本
            compilerApi.CompileOptionsSetTargetSpirv(options,
                rayTracing ? SpirvVersion.Shaderc14 : SpirvVersion.Shaderc10);
            // Vulkan 1.1 + VK_KHR_spirv_1_4 支持 1.4，但 shaderc 优化器按 1.3 校验。
            // 此变体交给驱动优化，保留 Ray Query 需要的 SPIR-V 1.4。
            if (!rayTracing || !vulkan11)
                compilerApi.CompileOptionsSetOptimizationLevel(options,
                    CompactViewport(sourceName) ? OptimizationLevel.Size : OptimizationLevel.Performance);
            fixed (byte* sourcePointer = sourceBytes)
            {
                CompilationResult* result = compilerApi.CompileIntoSpv(
                    compiler,
                    sourcePointer,
                    (nuint)sourceBytes.Length,
                    shaderKind,
                    sourceName,
                    "main",
                    options);
                if (result is null)
                {
                    throw new InvalidOperationException(UiText.Format($"shaderc 没有返回编译结果：{sourceName}"));
                }

                try
                {
                    CompilationStatus status = compilerApi.ResultGetCompilationStatus(result);
                    if (status != CompilationStatus.Success)
                    {
                        string message = compilerApi.ResultGetErrorMessageS(result) ?? UiText.Get("未知 shaderc 错误");
                        throw new InvalidOperationException(UiText.Format($"Vulkan Shader 编译失败 {sourceName}：{message}"));
                    }

                    nuint byteLength = compilerApi.ResultGetLength(result);
                    byte* resultBytes = compilerApi.ResultGetBytes(result);
                    if (resultBytes is null || byteLength == 0 || byteLength % sizeof(uint) != 0)
                    {
                        throw new InvalidOperationException(UiText.Format($"Vulkan Shader 编译结果无效：{sourceName}"));
                    }

                    var byteSpan = new ReadOnlySpan<byte>(resultBytes, checked((int)byteLength));
                    var words = MemoryMarshal.Cast<byte, uint>(byteSpan).ToArray();
                    if (package)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(bundled)!);
                        File.WriteAllBytes(bundled, byteSpan);
                    }
                    else TryWriteCache(cachePath, words);
                    MVoxelLog.Info($"Vulkan Shader 编译完成：{sourceName}，{watch.ElapsedMilliseconds}ms");
                    return words;
                }
                finally
                {
                    compilerApi.ResultRelease(result);
                }
            }
        }
        finally
        {
            compilerApi.CompileOptionsRelease(options);
            compilerApi.CompilerRelease(compiler);
        }
    }

    private static bool CompactViewport(string name) =>
        name.StartsWith("MVoxel.Path.", StringComparison.Ordinal) ||
        name.StartsWith("MVoxel.Realtime.", StringComparison.Ordinal);

    private static string GetCachePath(byte[] sourceBytes, string sourceName, ShaderKind shaderKind, bool rayTracing, bool vulkan11)
    {
        var sourceHash = Convert.ToHexString(SHA256.HashData(sourceBytes));
        var compilerVersion = typeof(Shaderc).Assembly.GetName().Version?.ToString() ?? "unknown";
        var identity = $"MVoxel-SPIRV-v1|{compilerVersion}|{shaderKind}|{rayTracing}|{vulkan11}|{sourceName}|{sourceHash}";
        if (CompactViewport(sourceName) && !vulkan11) identity += "|size";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return Path.Combine(AppPaths.ShaderCacheDirectory, key + ".spv");
    }

    private static bool TryReadCache(string path, out uint[] words)
    {
        words = [];
        try
        {
            if (!File.Exists(path)) return false;
            var bytes = File.ReadAllBytes(path);
            // Cache files are little-endian SPIR-V words. Decode explicitly so cache
            // validity does not depend on the host's native byte order.
            if (bytes.Length < 5 * sizeof(uint) || bytes.Length % sizeof(uint) != 0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(bytes) != 0x07230203U ||
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(3 * sizeof(uint))) == 0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4 * sizeof(uint))) != 0)
                return false;

            words = new uint[bytes.Length / sizeof(uint)];
            for (int i = 0; i < words.Length; i++)
                words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryWriteCache(string path, uint[] words)
    {
        try
        {
            var bytes = new byte[checked(words.Length * sizeof(uint))];
            for (int i = 0; i < words.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * sizeof(uint)), words[i]);
            AtomicFile.WriteBytes(path, bytes, backupExtension: null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MVoxelLog.Warn($"无法保存 Vulkan Shader 缓存：{exception.Message}");
        }
    }
}

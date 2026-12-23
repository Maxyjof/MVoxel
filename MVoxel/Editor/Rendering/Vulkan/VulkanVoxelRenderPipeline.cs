using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using MVoxel.Core;
using MVoxel.Rendering;
using MVoxel.Voxels;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Shaderc;
using VkBuffer = Silk.NET.Vulkan.Buffer;

namespace MVoxel.Editor.Rendering.Vulkan;

/// <summary>
/// Vulkan 体素视口管线的资源边界
/// </summary>
/// <remarks>
/// ImGui 与交换链使用 Vulkan
/// 稀疏体素工作集和设备本地 Storage Buffer 在本边界内同步
/// Scene View 使用 Vulkan Compute 只进行体素求交和原色显示
/// 路径追踪和渲染导出继续沿用同一资源边界逐步接入
/// </remarks>
internal sealed unsafe partial class VulkanVoxelRenderPipeline : IDisposable
{
    internal const int PackedCellSize = 48;

    /// <summary>
    /// 单次路径追踪 dispatch 覆盖的最大像素样本数，控制单次 GPU 调度时长
    /// </summary>
    private const int PathDispatchPixelBudget = 1_000_000;

    /// <summary>
    /// 单条横带的目标像素样本数：一轮采样会被切成多条横条跨帧推进，
    /// 数值越小界面帧越轻、单位时间的样本吞吐略低
    /// </summary>
    private const int PathStripPixelBudget = 32_768;

    /// <summary>
    /// 每帧最多提交多少条路径横条：一条一帧会把样本推进速度压到帧率的十几分之一
    /// </summary>
    private const int PathStripsPerFrame = 4;

    /// <summary>
    /// 两次路径重置间隔不超过该毫秒数时视为连续交互：连续重置期间下一轮整幅一帧完成，
    /// 避免移动相机或连续改参数时每帧重跑第一条横条导致画面停在旧图
    /// </summary>
    private const int PathTransientResetWindowMs = 1000;

    /// <summary>
    /// 分块起点 push constant 的字节数，对应着色器里的 ivec2
    /// </summary>
    private const int TilePushConstantBytes = 8;
    /// <summary>探针体积缓冲的初始容量：3 个 vec4 头 + 若干探针，未上传时全零</summary>
    private const ulong InitialProbeVolumeBytes = 512UL;

    private readonly VulkanWindowContext? _context;
    private readonly Vk? _api;
    private readonly Device _device;
    private readonly VulkanImGuiRenderer? _imguiRenderer;
    private VulkanHardwareRayTracingPipeline? _hardwareRayTracingPipeline;
    // Ray Query 阴影加速：加速结构只服务 TraceShadow，完整着色、后处理与
    // A/B/C 三种太阳方案仍走同一份 Compute 着色器，因此所有效果都保持一致
    private VulkanHardwareRayTracingPipeline? _shadowAcceleration;
    private bool _hardwareShadowsActive;
    // 加速结构是否与当前工作集同版本。编辑中工作集每笔都变，而加速结构要等稳定后才重建；
    // 此时阴影继续用加速结构 + 同序体素快照，主射线则按当前体素走软件 BVH
    private bool _hardwareShadowGeometryCurrent;
    private int _hardwareShadowCellCount;
    // 加速结构快照对应的世界与 LOD。切换场景/模型/视图时世界实例或 LOD 会变，
    // 这时旧快照的几何完全是另一个场景，不能拿来投阴影
    private VoxelWorld? _shadowSnapshotSource;
    private long _shadowSnapshotLodSignature = -1;
    // 拖动对象实例：场景视口拖动网格对象时，静态世界固定不变，被拖对象单独建
    // 一份 BLAS 挂在 TLAS 实例 1 上；每步只改写实例平移并重建 TLAS
    private bool _dragPreviewActive;
    private IReadOnlyList<VoxelGpuCell> _dragPreviewCells = Array.Empty<VoxelGpuCell>();
    private VoxelCoord64 _dragPreviewOrigin;
    private VoxelCoord64 _dragPreviewOffset;
    private VoxelWorld? _dragPreviewSource;
    private int _dragPreviewSourceVersion = -1;
    /// <summary>拖动对象实例绕枢轴的旋转；旋转只改实例变换，不重建 BLAS</summary>
    private System.Numerics.Quaternion _dragPreviewRotation = System.Numerics.Quaternion.Identity;
    private System.Numerics.Vector3 _dragPreviewPivot;
    private int _dragPreviewGeometryVersion = -1;
    private int _dragPreviewAccelerationVersion = -1;
    private bool _dragPreviewAccelerationCurrent;
    /// <summary>窗口连续缩放时输出图像重建的最小间隔，避免每帧重建造成长帧</summary>
    private const long OutputRecreateThrottleMs = 120;
    /// <summary>上次成功重建输出图像的时间戳</summary>
    private long _lastOutputRecreateMs;
    private double _lastComputeIdleWaitMs;
    /// <summary>AMD 调度诊断日志的节流时间戳，避免每帧刷屏</summary>
    private long _amdSchedulingLogMs;
    // 只根据实际完成的路径采样调整每次提交量，不碰分辨率、反弹次数或每像素样本。
    private const double AmdBatchTargetMs = 8;
    private const int AmdMaxStrips = 8;
    private int _amdBatchLimit = PathStripsPerFrame;
    private int _lastBatchStrips;
    private long _timedBatchSamples, _timedStripSamples;
    private bool _amdAdaptive;
    private bool _timedHardware;
    private double _amdSampleNs;
    private int _amdTimingCount;
    private readonly bool _fixedPathBatch =
        Environment.GetEnvironmentVariable("MVOXEL_FIXED_PATH_BATCH") == "1";
    private double _lastShadowAccelerationBuildMs;
    private bool? _lastHardwareBackend;
    private bool _hardwareAccelerationDisabledByUser;

    /// <summary>
    /// 渲染视图是否优先使用硬件 ray query：设备不支持或驱动异常时由编辑器关闭
    /// </summary>
    internal bool HardwareRayTracingPreferred { get; set; } = true;

    /// <summary>
    /// 导航帧把整幅图作为一条横条提交：一轮采样在一帧内完成，画面每帧都能完整刷新
    /// </summary>
    internal bool PathFullFramePerRound { get; set; }

    /// <summary>
    /// 单个界面帧最多提交的路径横条数上限：后台导出等低频管线可调低以让出提交时间，
    /// 默认与交互视口一致，不改变分辨率、每轮样本数和最终画面
    /// </summary>
    internal int PathStripsPerFrameBudget { get; set; } = PathStripsPerFrame;

    private bool _pathViewHardwareActive;
    private int _shadowAccelerationSeenVersion = -1;
    private int _shadowAccelerationBuiltVersion = -1;
    private bool _shadowAccelerationBuildValid;
    private long _shadowAccelerationSeenAtMs;
    private long _shadowAccelerationRetryAtMs;
    private long _shadowAccelerationLastBuildAtMs;
    private double _shadowAccelerationLastCostMs;
    private bool _shadowAccelerationUnsupportedLogged;
    // 笔划编辑区域：拖动绘制期间加速结构有意停留在笔划开始时的版本，
    // 区域内改由当前工作集的软件 BVH 求交，区域外继续用加速结构，
    // 这样每次提交都不必重建整份 BLAS（重建要 40ms 以上，拖动时每笔一次会把帧率压到 40 帧）
    private bool _editRegionActive;
    private VoxelCoord64 _editRegionMinimum;
    private VoxelCoord64 _editRegionMaximum;
    // 区域建立时加速结构已经追平工作集：只有这种情况才允许区域外继续信任加速结构
    private bool _editRegionAnchored;
    // 加速结构是从哪个工作集原点构建的：区域回退要求两者的相对坐标一致
    private VoxelCoord64 _shadowAccelerationOrigin;
    private bool _shadowAccelerationOriginValid;
    // 笔划结束或区域失效时请求一次立即重建，避免笔划结束后长时间停留在软件回退
    private bool _shadowRebuildRequested;
    /// <summary>工作集停止变化后等待多久再建 BLAS，避免连续编辑时反复重建</summary>
    private const int ShadowAccelerationStableMs = 320;

    /// <summary>
    /// 连续编辑中强制刷新加速结构的最短间隔。只有上次重建足够便宜才启用，
    /// 这样小场景的阴影不会被一整笔拖拽拖成几十秒前的样子，大场景仍保持原来的重建节奏
    /// </summary>
    private const int ContinuousEditRebuildIntervalMs = 800;

    /// <summary>上次重建耗时低于该值时，才允许在连续编辑中强制刷新，避免大场景反复卡顿</summary>
    private const double ContinuousEditRebuildBudgetMs = 35;
    private VkBuffer _voxelBuffer;
    private DeviceMemory _voxelMemory;
    private ulong _voxelBufferCapacity;
    private VkBuffer _bvhBuffer;
    private DeviceMemory _bvhMemory;
    private ulong _bvhBufferCapacity;
    private int _bvhNodeCount;
    private VkBuffer _brickTableBuffer;
    private DeviceMemory _brickTableMemory;
    private ulong _brickTableCapacity;
    // 烘焙探针体积（binding 7）：3 个 vec4 头 + 逐探针 vec4(辐照度 RGB, 天空可见度)
    private VkBuffer _probeVolumeBuffer;
    private DeviceMemory _probeVolumeMemory;
    private ulong _probeVolumeCapacity;
    private float[]? _probeVolumePacked;

    /// <summary>
    /// 当前工作集是否承载砖结构（cells = BrickCells，bvh = 区块粒度粗树）
    /// </summary>
    private bool _usingBrickPath;

    /// <summary>
    /// 砖驻留（可变常驻，跨同步保留以支持增量更新）
    /// </summary>
    private BrickResidency? _brickResidency;

    /// <summary>
    /// 可见区块常驻池：实时渲染视口只驻留可见与保守贡献范围内的区块
    /// </summary>
    private BrickResidencyPool? _brickPool;

    /// <summary>
    /// 可见区块常驻池当前对应的世界实例
    /// </summary>
    private VoxelWorld? _poolSourceWorld;

    /// <summary>
    /// 可见区块常驻池是否还有受每帧加载预算限制的待驻留区块
    /// </summary>
    private bool PoolAdmissionPending => _brickPool is { AwaitingAdmission: true };

    /// <summary>
    /// 最近一次砖路径同步是否走了增量（诊断用）
    /// </summary>
    internal bool LastSyncUsedIncrementalBrick { get; private set; }

    /// <summary>
    /// 最近一次砖增量被拒绝的原因（诊断用）
    /// </summary>
    internal string LastBrickRejectReason { get; private set; } = string.Empty;

    /// <summary>
    /// 单次增量允许的最大脏区块数，超出走全量重排
    /// </summary>
    private const int MaxIncrementalChunks = 64;

    /// <summary>
    /// 是否走砖驻留路径
    /// </summary>
    /// <remarks>
    /// 早先默认关闭的两个原因都已被后续提交修掉：砖内线性扫描换成了区块对齐的两级 BVH，
    /// 格图元也改用与传统路径同一套贪心合并；因此现在默认开启，
    /// 仍可用 <see cref="DisableBrickPath"/> 强制走传统全量路径做 A/B 对比
    /// </remarks>
    internal static bool EnableBrickPath { get; set; } = true;

    /// <summary>
    /// 强制走传统全量路径（渲染台架 A/B 对比用）
    /// </summary>
    internal static bool DisableBrickPath { get; set; }
    private DescriptorSetLayout _computeDescriptorLayout;
    private DescriptorPool _computeDescriptorPool;
    private PipelineLayout _computePipelineLayout;
    private VkBuffer _materialTableBuffer;
    private DeviceMemory _materialTableMemory;
    private ulong _materialTableBufferBytes;
    private const int SurfaceDepositFloats = 32;
    private static readonly ulong MaterialTableBytes = (ulong)MVoxel.Project.MaterialAsset.TableSlots *
        MVoxel.Project.MaterialAsset.FloatsPerSlot * sizeof(float);
    private float[] _surfaceDepositPacked = [];
    private uint[] _surfaceReceiverWords = [];
    private float[] _materialTable = MVoxel.Project.MaterialAsset.PackTable(new Dictionary<int, MVoxel.Project.MaterialAsset>());
    private bool _materialTableUploadPending;
    private int MaterialTableSlotCount => Math.Max(1, _materialTable.Length / MVoxel.Project.MaterialAsset.FloatsPerSlot);
    // 上传暂存缓冲持久复用：切换视图会触发工作集重传，
    // 每次同步都新建再销毁缓冲会让驱动分配器频繁抖动，也放大了驱动异常的概率
    private VkBuffer _stagingBuffer;
    private DeviceMemory _stagingMemory;
    private ulong _stagingCapacity;
    // 编辑区域体素缓冲：笔划进行中工作集与 BVH 保持不动，区域内改由这份小缓冲求交。
    // 每笔只需上传区域内的几十到几百格，避免重传整份体素与 BVH
    private VkBuffer _regionCellBuffer;
    private DeviceMemory _regionCellMemory;
    private ulong _regionCellCapacity;
    private int _regionCellCount;
    private bool _editRegionFrozen;
    /// <summary>区域缓冲的持久映射指针：笔划期间直接写主机可见内存，不走命令提交，避免阻塞帧</summary>
    private unsafe byte* _regionCellMapped;
    private VkBuffer _environmentBuffer;
    private DeviceMemory _environmentMemory;
    private int _environmentWidth;
    private int _environmentHeight;
    private const int EnvironmentCapacity = 256 * 256;

    // 场景本地光源按固定容量打包成 Storage Buffer，每盏 4 个 vec4：
    // 位置与类型、方向与启用标记、颜色与强度、范围与聚光角度
    private VkBuffer _sceneLightBuffer;
    private DeviceMemory _sceneLightMemory;
    private int _sceneLightCount;
    private float[]? _sceneLightPacked;
    // 7 个 vec4：位置/类型、方向/启用、颜色/强度、范围/聚光、配光、
    // 面积灯右轴/半宽、面积灯上轴/半高
    private const int SceneLightFloatsPerLight = 28;
    private const int SceneLightBufferBytes = SceneLight.Capacity * SceneLightFloatsPerLight * sizeof(float);

    // 分块提交环形队列：每槽拥有独立的参数缓冲、命令缓冲、栅栏与描述符集，
    // 分块一提交就走，槽位复用时才等自己的栅栏，GPU 分块之间不再被 CPU 等待打断
    // 深度与单帧提交上限匹配：一帧内的提交都能落到空槽，帧与帧之间才可能等待
    private const int TileRingDepth = 8;
    private readonly VkBuffer[] _ringParameterBuffers = new VkBuffer[TileRingDepth];
    private readonly DeviceMemory[] _ringParameterMemory = new DeviceMemory[TileRingDepth];
    private readonly nint[] _mappedParameters = new nint[TileRingDepth];
    private readonly DescriptorSet[] _ringSets = new DescriptorSet[TileRingDepth];
    private readonly CommandBuffer[] _ringCommands = new CommandBuffer[TileRingDepth];
    private readonly Fence[] _ringFences = new Fence[TileRingDepth];
    private readonly bool[] _ringInFlight = new bool[TileRingDepth];
    private CommandPool _ringCommandPool;
    private int _ringNext;

    // GPU 时间戳采样：开始与结束各用一条极短命令缓冲，夹住整帧 Compute 提交。
    // 只在性能分析器打开时启用，结束时间戳的栅栏由编辑器异步轮询，不阻塞渲染
    private QueryPool _gpuTimestampPool;
    private CommandBuffer _gpuTimestampEnd;
    private Fence _gpuTimestampFence;
    private bool _gpuTimestampFenceSignaled = true;
    private bool _gpuTimingPending;
    private bool _gpuTimingEndSubmitted;
    private bool _gpuTimingBroken;
    private long _gpuTimingToken;
    private double _lastGpuFrameMs;
    private double _lastGpuSamplingMs;
    private double _lastGpuFinishMs;
    // 采样段结束时间戳是否已经写入本帧的采样命令缓冲；
    // 没写时由结束时间戳缓冲补一条，保证三段查询始终有值
    private bool _gpuSampleEndWritten;
    // GPU 时间戳样本的归属与年龄：静止帧会复用上一张画面而不派发，
    // 记录序号与完成时刻，避免把同一份测量当成每个静止帧的新样本
    private long _lastGpuSampleAtTimestamp;
    private long _gpuTimingSequence;
    private long _lastGpuTimingRequestMs;
    private long _gpuTimingLastSampleAtMs;
    private long _dispatchFrameSequence;
    private long _lastGpuSampleFrame;

    /// <summary>重建工作集时的触发原因，供性能日志区分相机、内容与设置变化</summary>
    internal string LastSyncReason { get; private set; } = string.Empty;

    /// <summary>最近一次重建对应的工作集源内容版本</summary>
    internal int LastSyncSourceVersion { get; private set; } = -1;

    /// <summary>最近一次重建前后的工作集格数差值，负数表示减少</summary>
    internal int LastSyncCellDelta { get; private set; }

    /// <summary>最近一次重建实际走的分支：砖驻留、后台预建或主线程现建</summary>
    internal string LastSyncBranch { get; private set; } = string.Empty;

    /// <summary>B6历史图命中的清图次数，权重为零时不应增长</summary>
    internal long RealtimeHistoryClearCount { get; private set; }

    /// <summary>最近一次实时提交是否实际使用了时间混合历史图；权重为零时为 false</summary>
    internal bool LastRealtimeHistoryUsed { get; private set; }

    /// <summary>B6历史图交换读写角色前等待计算空闲的次数</summary>
    internal long RealtimeHistorySwapWaitCount { get; private set; }

    /// <summary>B6历史图交换读写角色的次数</summary>
    internal long RealtimeHistorySwapCount { get; private set; }

    /// <summary>B7路径追踪完成的采样轮数</summary>
    internal long PathRoundCompletedCount { get; private set; }

    /// <summary>B7路径追踪累计提交的横条数</summary>
    internal long PathStripSubmittedCount { get; private set; }

    /// <summary>当前路径轮是否仍在推进</summary>
    internal bool PathRoundOpen => _pathRoundOpen;

    /// <summary>当前路径轮已提交横条数</summary>
    internal int PathRoundNextStrip => _pathRoundNextStrip;

    /// <summary>当前路径轮总横条数</summary>
    internal int PathRoundTotalStrips => _pathRoundTotalStrips;

    /// <summary>当前路径轮条带高度</summary>
    internal int PathRoundStripHeight => _pathRoundStripHeight;

    /// <summary>当前路径轮每像素样本数</summary>
    internal int PathRoundSamplesPerPixel => _pathRoundSamplesPerPixel;

    /// <summary>最近一次加速结构构建的总耗时毫秒</summary>
    internal double HardwareAccelerationBuildMs => _shadowAcceleration?.LastBuildMs ?? 0;

    /// <summary>最近一次加速结构构建中等待设备空闲的耗时毫秒</summary>
    internal double HardwareAccelerationBuildIdleMs => _shadowAcceleration?.LastBuildIdleMs ?? 0;

    /// <summary>最近一次加速结构构建中几何准备耗时毫秒</summary>
    internal double HardwareAccelerationBuildGeometryMs => _shadowAcceleration?.LastGeometryMs ?? 0;

    /// <summary>最近一次加速结构构建中BLAS耗时毫秒</summary>
    internal double HardwareAccelerationBuildBlasMs => _shadowAcceleration?.LastBlasMs ?? 0;

    /// <summary>最近一次加速结构构建中TLAS耗时毫秒</summary>
    internal double HardwareAccelerationBuildTlasMs => _shadowAcceleration?.LastTlasMs ?? 0;

    /// <summary>最近一次加速结构构建的体素格数</summary>
    internal int HardwareAccelerationBuildCells => _shadowAcceleration?.LastBuildCellCount ?? 0;

    /// <summary>最近一次GPU时间戳样本距今的毫秒数；未采样时为0</summary>
    internal double LastGpuSampleAgeMs => _lastGpuSampleAtTimestamp == 0
        ? 0 : Stopwatch.GetElapsedTime(_lastGpuSampleAtTimestamp).TotalMilliseconds;

    /// <summary>最近一次GPU时间戳样本的序号，0表示尚未采样</summary>
    internal long LastGpuSampleSequence => _gpuTimingSequence;

    /// <summary>当前尚未回读的GPU样本年龄毫秒；没有待回读样本时为0</summary>
    internal double PendingGpuSampleAgeMs => _gpuTimingPending && _gpuTimingLastSampleAtMs != 0
        ? Environment.TickCount64 - _gpuTimingLastSampleAtMs : 0;

    /// <summary>最近一次成功回读的GPU时间戳样本序号</summary>
    internal long LastTakenGpuSampleSequence { get; private set; }

    /// <summary>最近一次GPU时间戳样本对应的派发帧号</summary>
    internal long LastGpuSampleFrame => _lastGpuSampleFrame;

    /// <summary>当前派发帧号，用于判断GPU样本是否属于本帧</summary>
    internal long DispatchFrameSequence => _dispatchFrameSequence;

    /// <summary>分析器可见或强制采样时是否每帧采集GPU时间戳</summary>
    internal bool GpuTimingEveryFrame { get; set; }

    /// <summary>等待分块计算空闲的累计次数</summary>
    internal long WaitForComputeIdleCount { get; private set; }

    /// <summary>等待分块计算空闲的累计毫秒，CPU等待与GPU执行会重叠</summary>
    internal double WaitForComputeIdleTotalMs { get; private set; }

    /// <summary>最近一次等待分块计算空闲的毫秒数</summary>
    internal double LastWaitForComputeIdleMs { get; private set; }

    /// <summary>最近一次保存显示结果的总耗时毫秒</summary>
    internal double LastSaveMs { get; private set; }

    /// <summary>最近一次保存显示结果的回读耗时毫秒</summary>
    internal double LastSaveReadbackMs { get; private set; }

    /// <summary>最近一次保存显示结果的类型：PNG、HDR 或 EXR</summary>
    internal string LastSaveKind { get; private set; } = string.Empty;

    /// <summary>最近一次工作集上传前等待计算空闲的毫秒数</summary>
    internal double LastUploadWaitMs { get; private set; }

    private Image _outputImage;
    private DeviceMemory _outputMemory;
    private ImageView _outputView;
    private Image _accumulationImage;
    private DeviceMemory _accumulationMemory;
    private ImageView _accumulationView;
    private Image _guideImage;
    private DeviceMemory _guideMemory;
    private ImageView _guideView;
    private bool _guideInitialized;
    private Image _realtimeHistoryImage;
    private DeviceMemory _realtimeHistoryMemory;
    private ImageView _realtimeHistoryView;
    private Image _realtimeHistoryImageB;
    private DeviceMemory _realtimeHistoryMemoryB;
    private ImageView _realtimeHistoryViewB;
    private bool _realtimeHistoryAInitialized;
    private bool _realtimeHistoryBInitialized;
    private bool _realtimeHistoryReadIsA = true;
    private nint _displayTextureId;
    private uint _outputWidth;
    private uint _outputHeight;
    private bool _outputIsShaderReadOnly;
    private bool _accumulationInitialized;
    private bool _clearAccumulationPending = true;
    // 采样已完成但后处理参数变化时的显示刷新请求：只重跑收尾通道，
    // 复用已有 HDR 累积和引导图，不再重新求交
    private bool _displayRefreshPending;
    // 跨帧推进中的采样轮：固定参数快照、横条进度与每像素样本数，
    // 只有整轮跑完才推进样本计数并刷新显示图
    private bool _pathRoundOpen;
    private int _pathRoundNextStrip;
    private int _pathRoundStripHeight;
    private int _pathRoundTotalStrips;
    private int _pathRoundSamplesPerPixel;
    private float[]? _pathRoundParameters;
    private int _pathRoundWidth;
    private int _pathRoundHeight;
    // 连续重置时下一轮整幅一帧完成，只影响推进方式，不改变分辨率与最终样本数
    private bool _pathFullFramePending;
    // 连续重置计数与最近一次重置时刻，用于识别相机或采样参数连续变化
    private int _pathRoundResetStreak;
    private long _pathRoundResetAtMs;
    // 本轮开始时的累积样本数，轮结束按它推进，避免中途改样本上限造成计数与权重错位
    private int _pathRoundAccumulatedBase;
    private int _adaptivePathLimit;
    private float[]? _lastParameters;
    private long _realtimeHistorySignature;
    private bool _realtimeHistoryInvalid = true;
    private VoxelGpuWorkset _workset = VoxelGpuWorkset.Empty;
    private IReadOnlyList<VoxelGpuCell> _sceneOrderedCells = Array.Empty<VoxelGpuCell>();
    private VoxelCoord64 _sceneOrderedOrigin;
    private VoxelWorld? _sceneSelection;
    private int _sceneSelectionVersion = -1;
    private bool _sceneSelectionDirty = true;
    private bool _sceneSelectionActive;
    // 描边蒙版：场景预览在绘制模式下只给它标记的体素画棱线，
    // 没进绘制模式时描边整体关闭。与选中标记共用同一次标记上传
    private VoxelWorld? _outlineMask;
    private int _outlineMaskVersion = -1;
    private bool _outlineMaskActive;
    private bool _cellFlagsAllZero = true;
    // 描边蒙版与工作集的匹配数：为 0 说明蒙版坐标与工作集对不上，
    // 这时描边会整体消失，需要回落成“全部体素描边”保证仍能看到棱线
    private int _outlineMaskMatchCount;
    private bool _outlineMaskLogPending;
    private long _outlineMaskLogAtMs;
    // 加速结构构建时使用的体素列表与标记缓冲：编辑期间主射线按这份列表取格数据，
    // 逐格标记必须同步写进快照，否则选中外轮廓与体素描边会消失
    private IReadOnlyList<VoxelGpuCell>? _shadowAccelerationCells;
    private uint[] _shadowMarkSelection = [];
    private uint[] _shadowMarkOutline = [];
    private bool _disposed;

    // 两种模式仅分开保留管线和编译任务，共享布局、图像、加速结构和工作集。
    private sealed class ViewVariant
    {
        internal Pipeline ComputePipeline;
        internal Pipeline HardwareShadowPipeline;
        internal bool HardwareShadowPipelineFailed;
        internal string? HardwareShadowFailure;
        internal Task<Pipeline>? ComputePipelineCreation;
        internal Task<Pipeline>? HardwarePipelineCreation;
        internal string? ComputePipelineError;
    }

    private Task<Pipeline>? _postCreation;
    private Pipeline _postPipeline;
    private string? _postError;

    private readonly ViewVariant _realtime = new();
    private readonly ViewVariant _path = new();
    private ViewVariant _variant;

    internal void SelectMode(bool pathMode)
    {
        var next = pathMode ? _path : _realtime;
        if (next == _variant) return;
        _variant = next;
        if (next.ComputePipeline.Handle == 0 && next.ComputePipelineCreation is null && next.ComputePipelineError is null)
            next.ComputePipelineCreation = Task.Run(() => CreateComputePipeline(pathMode));
        ResetAccumulation();
    }

    // 仅在当前模式的驱动任务完成后才准备另一种模式。后台任务不切换正在使用的句柄或采样历史。
    internal void WarmOtherMode()
    {
        if (_editingView || _disposed || _context?.IsDeviceLost != false ||
            _variant.ComputePipelineCreation is { IsCompletedSuccessfully: false } ||
            _variant.HardwarePipelineCreation is { IsCompleted: false } ||
            _postCreation is { IsCompletedSuccessfully: false } || InitializationError is not null) return;
        bool pathMode = _variant == _realtime;
        var next = pathMode ? _path : _realtime;
        if (next.ComputePipeline.Handle == 0 && next.ComputePipelineError is null)
            next.ComputePipelineCreation ??= Task.Run(() => CreateComputePipeline(pathMode));
        if (HardwareRayTracingPreferred && _context.SupportsHardwareRayQuery &&
            next.HardwareShadowPipeline.Handle == 0 && !next.HardwareShadowPipelineFailed)
            next.HardwarePipelineCreation ??= Task.Run(() => CreateHardwareShadowPipeline(pathMode));
    }
    private bool _usingHardwareRayTracing;
    private int _worksetMaximumCells;

    /// <summary>
    /// 当前工作集是否按贪心合并构建（场景视图 false），纳入同步跳过判定
    /// </summary>
    private bool _worksetGreedyMerge = true;
    private bool _worksetIncludesInterior;

    /// <summary>
    /// 区块可见性重建签名，相机位姿量化变化时触发场景视口工作集重建
    /// </summary>
    private long _worksetVisibilitySignature;
    private VoxelWorld? _lastSyncSource;
    private VoxelLodSettings? _activeLod;
    private System.Numerics.Vector3? _lodCamera;
    private VoxelModelLodView? _activeModelLod;
    private long _worksetLodSignature;

    /// <summary>
    /// 创建体素 Vulkan 资源边界
    /// </summary>
    /// <param name="context">窗口 Vulkan 上下文，测试和纯数据验证可以省略</param>
    /// <param name="imguiRenderer">用于注册输出图像的 ImGui Vulkan 后端</param>
    /// <param name="editingView">仅供始终关闭路径追踪的场景编辑视口使用</param>
    /// <param name="pathMode">初始使用路径追踪</param>
    internal VulkanVoxelRenderPipeline(VulkanWindowContext? context = null, VulkanImGuiRenderer? imguiRenderer = null,
        bool editingView = false, bool pathMode = false)
    {
        _editingView = editingView;
        _variant = pathMode ? _path : _realtime;
        _context = context;
        _api = context?.Api;
        _device = context?.Device ?? default;
        _imguiRenderer = imguiRenderer;
        if (_context is not null)
        {
            InitializeComputeResources();
        }
    }

    /// <summary>
    /// 获取当前体素 GPU 绘制管线是否已经可以呈现视图
    /// </summary>
    internal bool IsAvailable
    {
        get
        {
            CompleteComputePipelineCreation();
            CompletePostCreation();
            return (_editingView || _postPipeline.Handle != 0) && (_context is null || !_context.IsDeviceLost) &&
                _variant.ComputePipelineError is null && _variant.ComputePipeline.Handle != 0 && GpuWorksetUploaded && _bvhBuffer.Handle != 0;
        }
    }

    internal bool IsInitializing
    {
        get
        {
            CompleteComputePipelineCreation();
            CompletePostCreation();
            return _variant.ComputePipelineCreation is not null || _postCreation is not null;
        }
    }
    internal string? InitializationError => _variant.ComputePipelineError ?? _postError;

    private void CompletePostCreation(bool wait = false)
    {
        var task = _postCreation;
        if (task is null || (!wait && !task.IsCompleted)) return;
        _postCreation = null;
        try { _postPipeline = task.GetAwaiter().GetResult(); }
        catch (Exception exception)
        {
            if (exception.ToString().Contains("ErrorDeviceLost", StringComparison.OrdinalIgnoreCase))
                _context?.MarkDeviceLost();
            _postError = exception.Message;
            MVoxelLog.Error("后处理管线初始化失败", exception);
        }
    }

    // Only the UI thread adopts the result. The worker owns the returned pipeline
    // until this method or Dispose joins it; the device must outlive that worker.
    private void CompleteComputePipelineCreation(bool wait = false)
    {
        var task = _variant.ComputePipelineCreation;
        if (task is null || (!wait && !task.IsCompleted)) return;
        _variant.ComputePipelineCreation = null;
        try
        {
            _variant.ComputePipeline = task.GetAwaiter().GetResult();
            if (_materialTableUploadPending && !_disposed)
            {
                _materialTableUploadPending = false;
                SetMaterialTable(_materialTable);
            }
        }
        catch (Exception exception)
        {
            if (exception.ToString().Contains("ErrorDeviceLost", StringComparison.OrdinalIgnoreCase))
                _context?.MarkDeviceLost();
            _variant.ComputePipelineError = exception.Message;
            MVoxelLog.Error("Vulkan Compute 管线后台初始化失败", exception);
        }
    }

    /// <summary>
    /// 当前软件 BVH 的遍历形态，用于日志归因；全部设备共用同一份着色器
    /// </summary>
    internal string SoftwareBvhVariantName => UiText.Get("遮挡专用遍历");

    /// <summary>
    /// 获取显示纹理句柄
    /// </summary>
    internal IntPtr DisplayTextureId => _displayTextureId;

    /// <summary>
    /// 获取最近一次渲染是否实际使用硬件 RT
    /// </summary>
    internal bool UsingHardwareRayTracing => _usingHardwareRayTracing;

    /// <summary>
    /// 获取当前显示结果是否支持 PNG 回读
    /// </summary>
    internal bool CanSaveDisplayPng => IsAvailable && _outputImage.Handle != 0 && _outputIsShaderReadOnly;

    /// <summary>
    /// 获取硬件 RT 最近一次错误
    /// </summary>
    internal string? HardwareRayTracingError => _hardwareRayTracingPipeline?.LastError;

    /// <summary>当前设备是否支持 ray query 阴影加速</summary>
    internal bool SupportsHardwareRayQuery => _context?.SupportsHardwareRayQuery == true;

    /// <summary>当前帧的太阳阴影是否真的由硬件光追加速</summary>
    internal bool HardwareShadowsActive => _hardwareShadowsActive;

    /// <summary>
    /// 笔划编辑期间主射线是否走“加速结构 + 区域软件回退”：此路径不重建 BLAS，
    /// 代价是区域内每条射线多一次限区域遍历，性能日志据此判断拖动绘制是否受益
    /// </summary>
    internal bool EditRegionPrimaryActive => _editRegionActive && _editRegionAnchored;

    /// <summary>描边蒙版是否生效：为真时场景预览只描边被标记的体素</summary>
    internal bool OutlineMaskInUse => _outlineMaskActive;

    /// <summary>硬件阴影加速的状态说明，供自动化与状态栏显示</summary>
    internal string HardwareShadowStatus => _context is null ? UiText.Get("无 Vulkan 设备")
        : _hardwareAccelerationDisabledByUser ? UiText.Get("已由用户关闭硬件加速")
        : !_context.SupportsHardwareRayQuery ? UiText.Get("设备未启用 ray query")
        : _hardwareShadowsActive ? UiText.Get("ray query 求交已启用")
        : _variant.HardwareShadowFailure is { Length: > 0 } failure ? UiText.Format($"硬件加速不可用：{failure}")
        : _shadowAcceleration?.LastError is { Length: > 0 } error ? UiText.Format($"加速结构不可用：{error}")
        : _workset.Cells.Count > (_shadowAcceleration?.MaxAccelerationVoxels ??
            VulkanHardwareRayTracingPipeline.MaxHardwareRayTracingVoxels)
            ? UiText.Format($"工作集 {_workset.Cells.Count:N0} 格超过本机硬件加速上限 {(_shadowAcceleration?.MaxAccelerationVoxels ?? VulkanHardwareRayTracingPipeline.MaxHardwareRayTracingVoxels):N0}")
            : UiText.Get("等待工作集稳定后建立加速结构");

    /// <summary>
    /// 获取显示纹理有效区域
    /// </summary>
    internal Vector2 DisplayUvMax => Vector2.One;

    /// <summary>
    /// 获取已累积的路径追踪样本数
    /// </summary>
    /// <summary>非光追通道在参数不变后仍继续渲染的帧数上限</summary>
    /// <remarks>
    /// 实时着色改为确定性解析估计后，静止画面逐帧完全一致，不再需要几十帧的
    /// 噪声收敛窗口；保留两帧只是为了给历史图与描述符交换留出稳定的过渡。
    /// </remarks>
    private const int RealtimeConvergeFrameBudget = 2;

    private int _realtimeConvergedFrames;

    internal int AccumulatedSamples { get; private set; }

    /// <summary>
    /// 非光追通道的历史混合当前是否真正生效
    /// </summary>
    /// <remarks>
    /// 时间累积权重非零但历史被判失效时画面不会有任何收敛，状态接口暴露这一项便于核对
    /// </remarks>
    internal bool RealtimeHistoryActive => _realtimeHistoryAInitialized && !_realtimeHistoryInvalid;

    /// <summary>参数不变后已连续渲染的帧数，达到预算即停止重绘</summary>
    internal int RealtimeConvergedFrames => _realtimeConvergedFrames;

    /// <summary>
    /// 获取体素工作集的最小坐标
    /// </summary>
    internal VoxelRenderParameters.Vector3I RegionMin => _workset.IsEmpty
        ? default
        : _workset.ToParameterOrigin();

    /// <summary>
    /// 获取体素工作集尺寸
    /// </summary>
    internal VoxelRenderParameters.Vector3I RegionSize => _workset.IsEmpty
        ? default
        : _workset.ToParameterSize();

    /// <summary>
    /// 获取当前遍历步数预算
    /// </summary>
    internal int StepBudget => 8192;

    /// <summary>
    /// 获取发光体素数量
    /// </summary>
    internal int EmissiveLightCount => _workset.EmissiveCount;

    /// <summary>
    /// 获取当前工作集是否已经上传到 Vulkan Storage Buffer
    /// </summary>
    internal bool GpuWorksetUploaded => _voxelBuffer.Handle != 0;

    // 首帧后台准备和实际同步共用同一个判定，砖驻留不消费传统 BVH 和打包字节。
    internal bool CanUseBrickResidency(VoxelWorld world, bool filtered) =>
        EnableBrickPath && !DisableBrickPath && !_usingHardwareRayTracing &&
        !(HardwareRayTracingPreferred && SupportsHardwareRayQuery && _context?.IsDeviceLost == false) &&
        (filtered || world.OccupiedVoxelCount <= MaxFullWorksetCells);

    /// <summary>当前 GPU 工作集是否来自此世界的当前版本；其他设置仍由 SyncWorld 核对。</summary>
    internal bool HasCurrentWorld(VoxelWorld world) => GpuWorksetUploaded &&
        ReferenceEquals(_lastSyncSource, world) && _workset.SourceVersion == world.ContentVersion;

    /// <summary>
    /// 获取最后一次 Vulkan 着色器诊断信息
    /// </summary>
    internal string? ShaderLog => _workset.IsEmpty
        ? UiText.Get("Vulkan 体素工作集为空，等待场景数据")
        : IsAvailable
            ? UiText.Format($"Vulkan GPU BVH 路径追踪已就绪，工作集 {_workset.Cells.Count:N0} 个体素，节点 {_bvhNodeCount:N0} 个")
            : UiText.Format($"已同步 {_workset.Cells.Count:N0} 个体素，等待 Vulkan Compute 资源初始化");

    /// <summary>
    /// 砖路径当前支持的最大源体素数
    /// </summary>
    internal const int MaxFullWorksetCells = 8_000_000;

    /// <summary>
    /// 后台预建的工作集输入：BVH 与打包字节都在工作线程算好，主线程只做上传
    /// </summary>
    internal sealed class PreparedWorkset(VoxelGpuWorkset workset, byte[] cellBytes, VoxelGpuBvh bvh)
    {
        /// <summary>源工作集</summary>
        internal VoxelGpuWorkset Workset { get; } = workset;

        /// <summary>已打包的体素字节</summary>
        internal byte[] CellBytes { get; } = cellBytes;

        /// <summary>已构建的 GPU BVH</summary>
        internal VoxelGpuBvh Bvh { get; } = bvh;
    }

    /// <summary>
    /// 在任意线程预建工作集的 BVH 与打包字节，供固定工作集在后台预热
    /// </summary>
    /// <param name="workset">待预建的工作集</param>
    /// <returns>可直接上传的预建数据</returns>
    internal static PreparedWorkset PrepareWorkset(VoxelGpuWorkset workset)
    {
        ArgumentNullException.ThrowIfNull(workset);
        var bvh = VoxelGpuBvh.Build(workset);
        var bytes = bvh.OrderedCells.Count == 0 ? Array.Empty<byte>() : PackCells(bvh.OrderedCells);
        return new PreparedWorkset(workset, bytes, bvh);
    }

    /// <summary>
    /// 同步稀疏体素世界到 Vulkan 工作集
    /// </summary>
    /// <param name="world">体素世界</param>
    /// <param name="maximumCells">显存预算格数，0 为不采样</param>
    /// <param name="lod">距离 LOD 配置</param>
    /// <param name="camera">LOD 判距相机</param>
    /// <param name="greedyMerge">是否贪心盒体合并：场景视图 false，渲染与导出 true</param>
    /// <param name="includeInterior">是否保留完全被包围的内部体素；仅用于相机进入模型内部的场景编辑预览</param>
    /// <param name="chunkFilter">区块可见性过滤；场景与实时视口按视锥剔除，路径追踪与导出传 null 保留完整世界</param>
    /// <param name="visibilitySignature">过滤对应的相机位姿签名，变化时重建工作集</param>
    /// <param name="modelLod">模型级 LOD 视图；场景与渲染视口传入，编辑类同步可省略以沿用上次视图</param>
    /// <param name="prebuilt">后台已建好的工作集；源版本匹配时直接复用</param>
    /// <param name="prepared">与 prebuilt 配套的 BVH 与打包数据；匹配时上传不再重算</param>
    internal void SyncWorld(VoxelWorld world, int maximumCells = 0,
        VoxelLodSettings? lod = null, System.Numerics.Vector3? camera = null, bool greedyMerge = true,
        bool includeInterior = false, Func<ChunkCoord64, bool>? chunkFilter = null,
        long visibilitySignature = 0, VoxelModelLodView? modelLod = null,
        VoxelGpuWorkset? prebuilt = null, PreparedWorkset? prepared = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        // 设备已经丢失时不再构建和上传工作集：故障设备上的每个原生调用都可能再次触发驱动异常
        if (_context?.IsDeviceLost == true)
        {
            return;
        }

        // 编辑类同步不带相机与 LOD：沿用上一次的活动配置，避免笔刷提交把 LOD 分档重置
        if (lod is not null)
        {
            _activeLod = lod;
            // 视图同步会显式给出本次模型级 LOD 视图；lod 非空而 modelLod 为 null 表示本次不做模型分档
            _activeModelLod = modelLod;
        }

        if (camera.HasValue)
        {
            _lodCamera = camera;
        }

        var lodSignature = _activeModelLod is { } view
            ? Math.Max(view.Signature, 1L)
            : LodGroupSignature();
        // 引用一致 + 版本一致才跳过：渲染世界按图层遮罩重组后是新实例，
        // 必须靠引用差异触发重建，仅比版本号会让两次不同遮罩的组成撞车
        if (ReferenceEquals(_lastSyncSource, world) && world.ContentVersion == _workset.SourceVersion &&
            maximumCells == _worksetMaximumCells && lodSignature == _worksetLodSignature &&
            greedyMerge == _worksetGreedyMerge && includeInterior == _worksetIncludesInterior &&
            visibilitySignature == _worksetVisibilitySignature && !PoolAdmissionPending)
        {
            return;
        }

        // 笔划冻结：区域内新几何由 SetEditRegionCells 单独上传，工作集与 BVH 保持不动，
        // 因此内容版本每帧变化也不再重建
        if (_editRegionFrozen && _voxelBuffer.Handle != 0 && ReferenceEquals(_lastSyncSource, world))
        {
            return;
        }

        // 砖路径资格：无采样预算、无 LOD、开启贪心合并（砖恒合并，场景视图不走砖）、硬件 RT 关闭。
        // 区块级可见性过滤时改走可见区块常驻池，因此不再受整份世界格数上限约束
        using var syncPhase = StartupTimeline.Begin(UiText.Get("同步工作集"));
        // 能上硬件 ray query 时不再走砖驻留：砖路径的索引无法喂给加速结构
        var brickEligible = maximumCells == 0 && lodSignature == 0 && greedyMerge &&
            CanUseBrickResidency(world, chunkFilter is not null);
        // 真正发生重建才计数，视口性能采样据此区分本帧是否同步过工作集
        SyncCompletedCount++;
        var previousCells = _workset.Cells.Count;
        LastSyncReason = DescribeSyncReason(world, maximumCells, lodSignature, greedyMerge, includeInterior,
            visibilitySignature, prebuilt, prepared);
        var branchWatch = System.Diagnostics.Stopwatch.StartNew();
        if (brickEligible)
        {
            var brickEmissiveWatch = System.Diagnostics.Stopwatch.StartNew();
            RefreshEmissiveCatalog(world, true);
            var emissiveMs = brickEmissiveWatch.Elapsed.TotalMilliseconds;
            if (chunkFilter is not null)
            {
                _brickResidency = null;
                SyncBrickWindow(world, lodSignature, maximumCells, chunkFilter, camera, visibilitySignature);
            }
            else
            {
                _brickPool = null;
                _poolSourceWorld = null;
                SyncBrick(world, lodSignature, maximumCells, greedyMerge, includeInterior);
            }

            var brickMs = branchWatch.Elapsed.TotalMilliseconds;
            UploadEmissiveFaces();
            if (brickMs + emissiveMs >= 20.0)
            {
                MVoxelLog.Info($"工作集同步分支=砖驻留：总计 {branchWatch.Elapsed.TotalMilliseconds:0.0}ms，" +
                    UiText.Format($"发光索引 {emissiveMs:0.0}ms，砖同步 {brickMs - emissiveMs:0.0}ms，") +
                    UiText.Format($"硬件求交 {_usingHardwareRayTracing}，格数 {world.OccupiedVoxelCount:N0}，") +
                    UiText.Format($"原因 {LastSyncReason}，版本 {world.ContentVersion}，变更格 {DeltaCells(previousCells, SyncTotalCells)}"));
            }

            LastSyncBranch = UiText.Get("砖驻留");
            LastSyncSourceVersion = world.ContentVersion;
            RecordSyncCompleted(previousCells);
            return;
        }

        _brickResidency = null;
        _brickPool = null;
        _poolSourceWorld = null;
        _usingBrickPath = false;
        var phaseWatch = System.Diagnostics.Stopwatch.StartNew();
        // 后台线程已经建好的工作集直接复用：松手后切换时只需要上传，
        // 不再在主线程里付一次整份构建
        VoxelGpuWorkset next;
        if (prebuilt is not null && prebuilt.SourceVersion == world.ContentVersion)
        {
            next = prebuilt;
            WorksetBuildTiming = default;
            SyncWorksetBuildMs = 0;
        }
        else
        {
            next = VoxelGpuWorkset.Build(world, maximumCells, _activeLod, _lodCamera, greedyMerge, includeInterior,
                chunkFilter, _activeModelLod, out var buildTiming);
            WorksetBuildTiming = buildTiming;
            SyncWorksetBuildMs = phaseWatch.Elapsed.TotalMilliseconds;
        }
        // 索引刷新放在构建之后：工作集已经给出本轮发光体素数，
        // 为零时可以直接清空索引，省掉一次整份世界的扫描
        var emissiveWatch = System.Diagnostics.Stopwatch.StartNew();
        RefreshEmissiveCatalog(world, maximumCells == 0 && lodSignature == 0, next.EmissiveCount);
        SyncEmissiveCatalogMs = emissiveWatch.Elapsed.TotalMilliseconds;
        SyncPackMs = 0;
        SyncUploadMs = 0;
        if (_context is not null)
        {
            var uploadWatch = System.Diagnostics.Stopwatch.StartNew();
            var usablePrepared = prepared is not null && ReferenceEquals(prepared.Workset, next) ? prepared : null;
            if (usablePrepared is not null)
                MVoxelLog.Info($"工作集上传复用后台预建：{next.Cells.Count:N0} 格，跳过 BVH 与打包");
            UploadWorkset(next, usablePrepared);
            SyncUploadMs = uploadWatch.Elapsed.TotalMilliseconds;
        }

        // 构建、发光索引、上传三项分开记：松手后掉帧时能直接看出是哪一段在花时间
        if (branchWatch.Elapsed.TotalMilliseconds >= 20.0)
        {
            MVoxelLog.Info($"工作集同步分支=逐格：总计 {branchWatch.Elapsed.TotalMilliseconds:0.0}ms，" +
                UiText.Format($"构建 {SyncWorksetBuildMs:0.0}ms（{(SyncWorksetBuildMs <= 0.001 ? UiText.Get("后台预建") : UiText.Get("本帧现建"))}），") +
                UiText.Format($"发光索引 {SyncEmissiveCatalogMs:0.0}ms，上传 {SyncUploadMs:0.0}ms，") +
                UiText.Format($"格数 {next.Cells.Count:N0}，原因 {LastSyncReason}，版本 {next.SourceVersion}，") +
                UiText.Format($"变更格 {DeltaCells(previousCells, next.Cells.Count)}"));
        }

        LastSyncBranch = SyncWorksetBuildMs <= 0.001 ? UiText.Get("后台预建") : UiText.Get("主线程现建");
        _workset = next;
        UploadEmissiveFaces();
        _lastSyncSource = world;
        _worksetMaximumCells = maximumCells;
        _worksetLodSignature = lodSignature;
        _worksetGreedyMerge = greedyMerge;
        _worksetIncludesInterior = includeInterior;
        _worksetVisibilitySignature = visibilitySignature;
        SyncTotalCells = next.Cells.Count;
        LastSyncSourceVersion = next.SourceVersion;
        RecordSyncCompleted(previousCells);
        ResetAccumulation();
    }

    /// <summary>
    /// 记录本次工作集重建的原因、版本与格数变化
    /// </summary>
    /// <param name="previousCells">重建前工作集格数</param>
    private void RecordSyncCompleted(int previousCells)
    {
        LastSyncCellDelta = DeltaCells(previousCells, SyncTotalCells);
    }

    /// <summary>
    /// 计算工作集格数差值
    /// </summary>
    /// <param name="before">重建前格数</param>
    /// <param name="after">重建后格数</param>
    /// <returns>格数差值</returns>
    private static int DeltaCells(int before, int after) => after - before;

    /// <summary>
    /// 推断本次工作集重建的触发原因，只读取已有状态，不改变同步判定
    /// </summary>
    private string DescribeSyncReason(VoxelWorld world, int maximumCells, long lodSignature, bool greedyMerge,
        bool includeInterior, long visibilitySignature, VoxelGpuWorkset? prebuilt, PreparedWorkset? prepared)
    {
        if (!ReferenceEquals(_lastSyncSource, world)) return UiText.Get("切换世界");
        if (world.ContentVersion != _workset.SourceVersion) return UiText.Get("内容版本变化");
        if (maximumCells != _worksetMaximumCells) return UiText.Get("显存预算变化");
        if (lodSignature != _worksetLodSignature) return UiText.Get("LOD配置变化");
        if (greedyMerge != _worksetGreedyMerge) return UiText.Get("合并方式变化");
        if (includeInterior != _worksetIncludesInterior) return UiText.Get("内部体素设置变化");
        if (visibilitySignature != _worksetVisibilitySignature) return UiText.Get("相机可见区块变化");
        if (PoolAdmissionPending) return UiText.Get("常驻池准入变化");
        if (prebuilt is not null || prepared is not null) return UiText.Get("后台预建复用");
        return UiText.Get("其他状态变化");
    }

    /// <summary>当前设备是否支持拖动实例路径（需要 Ray Query）</summary>
    internal bool SupportsDragPreviewInstance => _context?.SupportsHardwareRayQuery == true;

    /// <summary>
    /// 拖动对象是否能单独放进加速结构：静态世界之外还要容纳对象体素。
    /// 放不下时调用方应退回整份世界合成，避免拖动期间对象从画面里消失
    /// </summary>
    internal bool CanUseDragPreview(int voxelCount)
    {
        // 只有当前帧已经确认走硬件路径时，才能把目标对象从静态世界中排除。
        // 设备支持 ray query 不等于拖动实例一定创建成功；软件 BVH、强制 Compute、
        // 管线初始化失败或加速结构容量不足时必须保留完整场景世界。
        // 场景视图的主射线可以走 Ray Query，但不会开启路径追踪视图的 _usingHardwareRayTracing。
        if (!SupportsDragPreviewInstance || !_hardwareShadowsActive || !_hardwareShadowGeometryCurrent ||
            voxelCount <= 0) return false;
        var capacity = _shadowAcceleration?.MaxAccelerationVoxels ??
            VulkanHardwareRayTracingPipeline.MaxHardwareRayTracingVoxels;
        // 拖动时静态世界会排除被拖对象，所以占用是“对象格数 + 其余对象格数”，
        // 约等于 max(整份工作集, 对象格数)；直接按整份 + 对象相加会把单对象大模型误判为放不下
        var staticCount = Math.Max(0, _sceneOrderedCells.Count - voxelCount);
        return voxelCount + staticCount <= capacity;
    }

    /// <summary>
    /// 同步拖动预览：静态世界按正常流程同步（内容不变时跳过），被拖对象单独
    /// 准备体素快照，交给加速结构实例 1；每步只有平移变化
    /// </summary>
    /// <param name="staticWorld">排除被拖对象后的场景世界</param>
    /// <param name="dragWorld">被拖对象的体素世界</param>
    /// <param name="offset">相对拖动起始位置的整格平移</param>
    /// <param name="staticPrepared">静态世界的后台预建数据；为空时按普通流程构建</param>
    internal void SyncWorldDragPreview(VoxelWorld staticWorld, VoxelWorld dragWorld, VoxelCoord64 offset,
        int maximumCells = 0, VoxelLodSettings? lod = null, System.Numerics.Vector3? camera = null,
        bool greedyMerge = false, bool includeInterior = false,
        System.Numerics.Quaternion? rotation = null, System.Numerics.Vector3? pivot = null,
        PreparedWorkset? staticPrepared = null)
    {
        ArgumentNullException.ThrowIfNull(staticWorld);
        ArgumentNullException.ThrowIfNull(dragWorld);
        var dragChanged = !ReferenceEquals(_dragPreviewSource, dragWorld) ||
            _dragPreviewSourceVersion != dragWorld.ContentVersion;
        if (dragChanged)
        {
            // 对象在拖动期间不会改动体素，这里只在拖动开始时付一次构建成本；
            // 后续每步复用同一份快照，只换实例变换
            var workset = VoxelGpuWorkset.Build(dragWorld, 0, null, null, greedyMerge: false, includeInterior: false);
            _dragPreviewCells = workset.Cells;
            _dragPreviewOrigin = workset.Origin;
            _dragPreviewSource = dragWorld;
            _dragPreviewSourceVersion = dragWorld.ContentVersion;
            unchecked
            {
                _dragPreviewGeometryVersion = (int)((uint)System.Runtime.CompilerServices.RuntimeHelpers
                    .GetHashCode(dragWorld) * 397U) ^ dragWorld.ContentVersion;
            }
        }

        SyncWorld(staticWorld, maximumCells, lod, camera, greedyMerge, includeInterior,
            prebuilt: staticPrepared?.Workset, prepared: staticPrepared);
        _dragPreviewActive = true;
        var nextRotation = rotation ?? System.Numerics.Quaternion.Identity;
        var nextPivot = pivot ?? System.Numerics.Vector3.Zero;
        if (offset.X != _dragPreviewOffset.X || offset.Y != _dragPreviewOffset.Y ||
            offset.Z != _dragPreviewOffset.Z || !nextRotation.Equals(_dragPreviewRotation) ||
            nextPivot != _dragPreviewPivot)
        {
            _dragPreviewOffset = offset;
            _dragPreviewRotation = nextRotation;
            _dragPreviewPivot = nextPivot;
            ResetAccumulation();
        }
    }

    /// <summary>结束拖动实例预览，下一帧由普通同步恢复整份世界</summary>
    internal void ClearDragPreview()
    {
        if (!_dragPreviewActive) return;
        MVoxelLog.Info($"结束拖动实例预览：拖动源版本 {_dragPreviewSourceVersion}，" +
            UiText.Format($"预览格数 {_dragPreviewCells.Count:N0}"));
        _dragPreviewActive = false;
        _dragPreviewSource = null;
        _dragPreviewSourceVersion = -1;
        _dragPreviewGeometryVersion = -1;
        _dragPreviewAccelerationVersion = -1;
        _dragPreviewAccelerationCurrent = false;
    }

    /// <summary>
    /// LOD 分组指纹：相机按 16 格量化（跨区块界才变）与活动 LOD 配置的组合哈希，
    /// 未启用 LOD 时恒为 0，保证不启用时行为与旧版一致
    /// </summary>
    private long LodGroupSignature()
    {
        if (_activeLod is not { Enabled: true } || _lodCamera is not { } camera)
        {
            return 0;
        }

        var lod = _activeLod;
        lod.ClampAll();
        unchecked
        {
            var hash = (long)HashCameraAxis(camera.X) * 31 + HashCameraAxis(camera.Y);
            hash = hash * 31 + HashCameraAxis(camera.Z);
            hash = hash * 131 + lod.LevelCount;
            foreach (var distance in lod.Distances)
            {
                hash = hash * 131 + distance.GetHashCode();
            }

            return hash;
        }
    }

    private static int HashCameraAxis(float value) => (int)MathF.Floor(value / 16F);

    /// <summary>
    /// 获取当前同步完成的体素工作集
    /// </summary>
    internal VoxelGpuWorkset Workset => _workset;

    /// <summary>
    /// 上传材质槽表：长度为 TableSlots × FloatsPerSlot 的打包数组，
    /// 着色器按体素 MaterialSlot 寻址覆盖全局表面属性
    /// </summary>
    /// <param name="table">打包后的槽位表</param>
    internal void SetMaterialTable(float[] table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var stride = MVoxel.Project.MaterialAsset.FloatsPerSlot;
        if (table.Length == 0 || table.Length % stride != 0 || table.Length / stride > MVoxel.Project.MaterialAsset.TableSlots)
            throw new ArgumentException(UiText.Get("材质槽表长度无效"), nameof(table));
        var normalizedTable = table.Length == MVoxel.Project.MaterialAsset.TableSlots * stride
            ? table
            : PadMaterialTable(table, MVoxel.Project.MaterialAsset.TableSlots * stride);
        table = normalizedTable;
        if (_variant.ComputePipelineCreation is not null)
        {
            _materialTable = (float[])table.Clone();
            _materialTableUploadPending = true;
            ResetAccumulation();
            return;
        }
        if (_context is null || _api is not { } api || _materialTableBuffer.Handle == 0)
        {
            _materialTable = (float[])table.Clone();
            ResetAccumulation();
            return;
        }

        void* mapped = null;
        WaitForComputeIdle();
        var byteCount = (ulong)(table.Length * sizeof(float));
        Check(api.MapMemory(_device, _materialTableMemory, 0, byteCount, 0, &mapped), UiText.Get("映射材质槽表缓冲"));
        try
        {
            fixed (float* source = table)
            {
                System.Buffer.MemoryCopy(source, mapped, (long)byteCount, (long)byteCount);
            }
        }
        finally
        {
            api.UnmapMemory(_device, _materialTableMemory);
        }

        var materialChanged = !_materialTable.AsSpan().SequenceEqual(table);
        _materialTable = (float[])table.Clone();
        if (materialChanged)
        {
            if (EmissiveFaceCount > 0) UploadEmissiveFaces();
            ResetAccumulation();
        }
    }

    /// <summary>
    /// 将动态材质表补齐到GPU固定容量，槽位数据本身仍按原生16位编号保存
    /// </summary>
    private static float[] PadMaterialTable(float[] source, int length)
    {
        var result = new float[length];
        Array.Fill(result, MVoxel.Project.MaterialAsset.FollowGlobal);
        source.AsSpan().CopyTo(result);
        return result;
    }

    /// <summary>
    /// 上传投射体数据到材质表之后的独立区域。原生 65536 个材质槽保持原样；
    /// 不截断投射体数量，缓冲不足时扩容，设备范围不足时明确报错。
    /// </summary>
    internal void SetSurfaceDeposits(float[] packed, SurfaceReceiverLayerTable? receiverTable = null)
    {
        ArgumentNullException.ThrowIfNull(packed);
        if (packed.Length % SurfaceDepositFloats != 0) throw new ArgumentException(UiText.Get("表面投射数据长度无效"), nameof(packed));
        // 编辑中工作集原点可能随包围盒变化，旧接收图层表按别的原点编码，继续使用会把图层标记
        // 套到错的格子上。这里丢弃该表让本帧退化为“无接收图层”，下一帧按新原点重建，
        // 而不是抛异常把整帧显卡预览停掉
        if (receiverTable is not null && receiverTable.Origin != _workset.Origin) receiverTable = null;
        var receiverWords = receiverTable?.Words ?? [];
        if (MemoryMarshal.AsBytes(_surfaceDepositPacked.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(packed.AsSpan())) &&
            _surfaceReceiverWords.AsSpan().SequenceEqual(receiverWords)) return;
        if (IsInitializing) throw new InvalidOperationException(UiText.Get("渲染管线尚在初始化"));
        if (_context is null || _api is not { } api || _materialTableBuffer.Handle == 0)
        {
            _surfaceDepositPacked = (float[])packed.Clone();
            _surfaceReceiverWords = (uint[])receiverWords.Clone();
            ResetAccumulation();
            return;
        }

        var required = MaterialTableBytes + (ulong)Math.Max(packed.Length + (long)receiverWords.Length, SurfaceDepositFloats) * sizeof(float);
        PhysicalDeviceProperties properties = default;
        api.GetPhysicalDeviceProperties(_context.PhysicalDevice, &properties);
        if (required > properties.Limits.MaxStorageBufferRange)
            throw new InvalidOperationException(UiText.Get("表面投射组件数据超出设备存储缓冲区上限"));

        WaitForComputeIdle();
        if (required > _materialTableBufferBytes)
        {
            // Allocate and fill before releasing the old table, so an allocation error
            // leaves all existing material data and descriptors intact.
            var newBytes = Math.Min(NextCapacity(required), properties.Limits.MaxStorageBufferRange);
            var (newBuffer, newMemory) = CreateBuffer(newBytes, BufferUsageFlags.StorageBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
            try
            {
                WriteMaterialBuffer(api, newMemory, _materialTable, packed, receiverWords);
            }
            catch
            {
                api.DestroyBuffer(_device, newBuffer, null);
                api.FreeMemory(_device, newMemory, null);
                throw;
            }
            api.DestroyBuffer(_device, _materialTableBuffer, null);
            api.FreeMemory(_device, _materialTableMemory, null);
            _materialTableBuffer = newBuffer;
            _materialTableMemory = newMemory;
            _materialTableBufferBytes = newBytes;
            UpdateComputeDescriptors();
        }
        else if (packed.Length > 0 || receiverWords.Length > 0)
        {
            WriteMaterialBuffer(api, _materialTableMemory, null, packed, receiverWords);
        }
        _surfaceDepositPacked = (float[])packed.Clone();
        _surfaceReceiverWords = (uint[])receiverWords.Clone();
        ResetAccumulation();
        _lastParameters = null;
        _realtimeHistoryInvalid = true;
    }

    private void WriteMaterialBuffer(Vk api, DeviceMemory memory, float[]? materials, float[] deposits, uint[] receiverWords)
    {
        void* mapped = null;
        var offset = materials is null ? MaterialTableBytes : 0UL;
        var bytes = (materials is null ? 0UL : MaterialTableBytes) + ((ulong)deposits.Length + (ulong)receiverWords.Length) * sizeof(float);
        if (bytes == 0) return;
        Check(api.MapMemory(_device, memory, offset, bytes, 0, &mapped), UiText.Get("映射材质与表面投射缓冲"));
        try
        {
            if (materials is not null)
            {
                fixed (float* source = materials)
                    System.Buffer.MemoryCopy(source, mapped, (long)MaterialTableBytes, (long)MaterialTableBytes);
            }
            if (deposits.Length > 0)
            {
                var destination = materials is null ? mapped : (byte*)mapped + MaterialTableBytes;
                var depositBytes = (long)deposits.Length * sizeof(float);
                fixed (float* source = deposits)
                    System.Buffer.MemoryCopy(source, destination, depositBytes, depositBytes);
            }
            if (receiverWords.Length > 0)
            {
                var destination = (byte*)mapped + (materials is null ? 0UL : MaterialTableBytes) + (ulong)deposits.Length * sizeof(float);
                var receiverBytes = (long)receiverWords.Length * sizeof(uint);
                fixed (uint* source = receiverWords)
                    System.Buffer.MemoryCopy(source, destination, receiverBytes, receiverBytes);
            }
        }
        finally { api.UnmapMemory(_device, memory); }
    }

    /// <summary>
    /// 上传线性RGB环境经纬图到固定容量缓冲；宽高为0表示关闭环境贴图
    /// </summary>
    /// <param name="linearRgb">每像素3个float的线性RGB数据</param>
    /// <param name="width">经纬图宽度</param>
    /// <param name="height">经纬图高度</param>
    /// <param name="intensity">环境强度</param>
    internal void SetEnvironment(float[] linearRgb, int width, int height, float intensity = 1F)
    {
        ArgumentNullException.ThrowIfNull(linearRgb);
        if (width == 0 || height == 0)
        {
            if (_environmentWidth != 0 || _environmentHeight != 0) ResetAccumulation();
            _environmentWidth = 0;
            _environmentHeight = 0;
            return;
        }

        if (width * height > EnvironmentCapacity)
            throw new ArgumentException(UiText.Format($"环境图 {width}×{height} 超出容量 {EnvironmentCapacity} 像素"), nameof(width));
        if (linearRgb.Length < width * height * 3)
            throw new ArgumentException(UiText.Get("环境图像素数据长度不足"), nameof(linearRgb));
        if (_context is null || _api is not { } api || _environmentBuffer.Handle == 0)
        {
            _environmentWidth = width;
            _environmentHeight = height;
            return;
        }

        var packed = new float[width * height * 4];
        for (var pixel = 0; pixel < width * height; pixel++)
        {
            packed[pixel * 4] = linearRgb[pixel * 3];
            packed[pixel * 4 + 1] = linearRgb[pixel * 3 + 1];
            packed[pixel * 4 + 2] = linearRgb[pixel * 3 + 2];
        }

        void* mapped = null;
        WaitForComputeIdle();
        var byteCount = (ulong)(packed.Length * sizeof(float));
        Check(api.MapMemory(_device, _environmentMemory, 0, byteCount, 0, &mapped), UiText.Get("映射环境贴图缓冲"));
        try
        {
            fixed (float* source = packed)
            {
                System.Buffer.MemoryCopy(source, mapped, (long)byteCount, (long)byteCount);
            }
        }
        finally
        {
            api.UnmapMemory(_device, _environmentMemory);
        }

        _environmentWidth = width;
        _environmentHeight = height;
        _environmentIntensity = Math.Clamp(intensity, 0F, 16F);
        ResetAccumulation();
    }

    /// <summary>
    /// 把 CPU 烘焙好的探针体积上传到 GPU，供实时通道做三线性辐照度取样
    /// </summary>
    /// <param name="packed">3 个 vec4 头 + 逐探针 vec4 的浮点数组；null 或空表示清除</param>
    /// <remarks>
    /// 数据变化只发生在烘焙完成或探针体积参数改变时，不逐帧上传。
    /// 调用方交出独立的打包快照。仅等待本管线在途计算，同尺寸增量按块写入。
    /// </remarks>
    internal void SetProbeVolume(float[]? packed)
    {
        if (_context is null || _api is not { } api || _context.IsDeviceLost ||
            _probeVolumeBuffer.Handle == 0) return;

        if (packed is { Length: 0 }) packed = null;
        var previous = _probeVolumePacked;
        if (previous.AsSpan().SequenceEqual(packed)) return;
        var writeBytes = (ulong)(packed?.Length ?? 12) * sizeof(float);
        WaitForComputeIdle();
        var oldCapacity = _probeVolumeCapacity;
        EnsureProbeVolumeBuffer(writeBytes);
        void* mapped = null;
        Check(api.MapMemory(_device, _probeVolumeMemory, 0, writeBytes, 0, &mapped), UiText.Get("映射探针体积缓冲"));
        try
        {
            var target = new Span<float>(mapped, packed?.Length ?? 12);
            if (packed is null) target.Clear();
            else if (previous is null || previous.Length != packed.Length || oldCapacity != _probeVolumeCapacity)
                packed.AsSpan().CopyTo(target);
            else
            {
                // 每块 16 个 vec4，避免为不连续的少量变更反复映射或读取显存。
                const int block = 16 * 4;
                for (var start = 0; start < packed.Length; start += block)
                {
                    var count = Math.Min(block, packed.Length - start);
                    var next = packed.AsSpan(start, count);
                    if (!next.SequenceEqual(previous.AsSpan(start, count)))
                        next.CopyTo(target[start..]);
                }
            }
        }
        finally
        {
            api.UnmapMemory(_device, _probeVolumeMemory);
        }

        // 探针数据不在参数块里，仅清计数会让参数比较误判为相同，
        // 下一帧把旧辐照度混进新的渐进太阳累积；同时使旧参数签名失效。
        _probeVolumePacked = packed;
        _realtimeHistoryInvalid = true;
        _realtimeConvergedFrames = 0;
        _lastParameters = null;
        if (oldCapacity != _probeVolumeCapacity) UpdateComputeDescriptors();
    }

    private void ZeroProbeVolumeHeader()
    {
        if (_api is not { } api || _probeVolumeBuffer.Handle == 0) return;
        void* mapped = null;
        Check(api.MapMemory(_device, _probeVolumeMemory, 0, 48UL, 0, &mapped), UiText.Get("初始化探针体积缓冲"));
        try
        {
            var zeros = new float[12];
            fixed (float* source = zeros)
            {
                System.Buffer.MemoryCopy(source, mapped, 48L, 48L);
            }
        }
        finally
        {
            api.UnmapMemory(_device, _probeVolumeMemory);
        }
    }

    private void EnsureProbeVolumeBuffer(ulong required)
    {
        if (_api is not { } api || _probeVolumeBuffer.Handle == 0) return;
        var needed = NextCapacity(Math.Max(required, InitialProbeVolumeBytes));
        if (_probeVolumeCapacity >= needed) return;
        var replacement = CreateBuffer(
            needed,
            BufferUsageFlags.StorageBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        DestroyProbeVolumeBuffer(api);
        (_probeVolumeBuffer, _probeVolumeMemory) = replacement;
        _probeVolumeCapacity = needed;
    }

    private void DestroyProbeVolumeBuffer(Vk api)
    {
        if (_probeVolumeBuffer.Handle == 0) return;
        api.DestroyBuffer(_device, _probeVolumeBuffer, null);
        api.FreeMemory(_device, _probeVolumeMemory, null);
        _probeVolumeBuffer = default;
        _probeVolumeMemory = default;
        _probeVolumeCapacity = 0;
        _probeVolumePacked = null;
    }

    /// <summary>
    /// 上传场景本地光源，固定容量 Storage Buffer，只有启用且强度大于 0 的光源参与着色
    /// </summary>
    /// <param name="lights">场景光源集合，超出容量的部分忽略</param>
    /// <remarks>
    /// 当前限制：本地光源只投射硬阴影，没有面积光源因此不做软阴影；太阳软阴影逻辑保持不变。
    /// 数据未变化时直接返回，避免逐帧重置路径追踪累积
    /// </remarks>
    internal void SetSceneLights(IReadOnlyList<SceneLight> lights)
    {
        ArgumentNullException.ThrowIfNull(lights);
        var packed = new float[SceneLight.Capacity * SceneLightFloatsPerLight];
        var packedCount = 0;
        for (var index = 0; index < lights.Count && packedCount < SceneLight.Capacity; index++)
        {
            var light = lights[index].Clamped();
            if (!light.IsActive) continue;
            var offset = packedCount * SceneLightFloatsPerLight;
            packed[offset] = light.Position.X;
            packed[offset + 1] = light.Position.Y;
            packed[offset + 2] = light.Position.Z;
            packed[offset + 3] = (int)light.Kind;
            packed[offset + 4] = light.Direction.X;
            packed[offset + 5] = light.Direction.Y;
            packed[offset + 6] = light.Direction.Z;
            packed[offset + 7] = 1F;
            packed[offset + 8] = light.Color.X;
            packed[offset + 9] = light.Color.Y;
            packed[offset + 10] = light.Color.Z;
            packed[offset + 11] = light.Intensity;
            packed[offset + 12] = light.Range;
            packed[offset + 13] = light.SpotAngleDegrees;
            packed[offset + 14] = light.InnerSpotAngleDegrees;
            packed[offset + 15] = light.CastShadows ? 1F : 0F;
            packed[offset + 16] = Math.Clamp(light.Profile, 0, 3);
            packed[offset + 17] = 0F;
            packed[offset + 18] = 0F;
            packed[offset + 19] = 0F;
            packed[offset + 20] = light.Right.X;
            packed[offset + 21] = light.Right.Y;
            packed[offset + 22] = light.Right.Z;
            packed[offset + 23] = light.HalfWidth;
            packed[offset + 24] = light.Up.X;
            packed[offset + 25] = light.Up.Y;
            packed[offset + 26] = light.Up.Z;
            packed[offset + 27] = light.HalfHeight;
            packedCount++;
        }

        if (packedCount == _sceneLightCount &&
            PrefixEquals(_sceneLightPacked, packed, packedCount * SceneLightFloatsPerLight))
        {
            return;
        }

        _sceneLightCount = packedCount;
        _sceneLightPacked = packed;
        if (_context is not null && _api is { } api && _sceneLightBuffer.Handle != 0)
        {
            // 避免上一帧的反射和阴影查询读到正在上传的新灯光。
            WaitForComputeIdle();
            void* mapped = null;
            Check(api.MapMemory(_device, _sceneLightMemory, 0, (ulong)SceneLightBufferBytes, 0, &mapped),
                UiText.Get("映射场景光源缓冲"));
            try
            {
                fixed (float* source = packed)
                {
                    System.Buffer.MemoryCopy(source, mapped, SceneLightBufferBytes, SceneLightBufferBytes);
                }
            }
            finally
            {
                api.UnmapMemory(_device, _sceneLightMemory);
            }
        }

        // 光源变化必须让路径追踪重新收敛，并让实时模式丢弃上一帧复用判定
        ResetAccumulation();
    }

    /// <summary>
    /// 比较缓存的光源打包数据前 count 项是否与本次一致
    /// </summary>
    /// <param name="cached">上一次打包的数据</param>
    /// <param name="current">本次打包的数据</param>
    /// <param name="count">需要比较的 float 个数</param>
    /// <returns>完全一致时返回 true</returns>
    private static bool PrefixEquals(float[]? cached, float[] current, int count)
    {
        if (cached is null || cached.Length < count) return false;
        for (var index = 0; index < count; index++)
        {
            if (cached[index] != current[index]) return false;
        }

        return true;
    }

    private float _environmentIntensity = 1F;

    /// <summary>
    /// 获取当前环境贴图是否启用
    /// </summary>
    internal bool HasEnvironment => _environmentWidth > 0 && _environmentHeight > 0;

    /// <summary>
    /// 获取最近一次同步中工作集构建耗时毫秒
    /// </summary>
    internal double SyncWorksetBuildMs { get; private set; }

    /// <summary>
    /// 最近一次同步里发光体索引刷新的耗时毫秒
    /// </summary>
    internal double SyncEmissiveCatalogMs { get; private set; }

    /// <summary>
    /// 最近一次工作集构建的分阶段耗时，用于定位构建热点
    /// </summary>
    internal VoxelGpuWorkset.VoxelWorksetBuildTiming WorksetBuildTiming { get; private set; }

    /// <summary>
    /// 获取最近一次同步中 BVH 构建耗时毫秒
    /// </summary>
    internal double SyncBvhBuildMs { get; private set; }

    /// <summary>
    /// 获取最近一次同步中体素打包耗时毫秒
    /// </summary>
    internal double SyncPackMs { get; private set; }

    /// <summary>
    /// 获取最近一次同步中显存上传耗时毫秒
    /// </summary>
    internal double SyncUploadMs { get; private set; }

    /// <summary>
    /// 获取最近一次同步的工作集体素数
    /// </summary>
    internal int SyncTotalCells { get; private set; }
    internal int LastDispatchCount { get; private set; }
    internal long LastWorkgroupCount { get; private set; }

    /// <summary>
    /// 获取体素与 BVH 显存缓冲的容量字节数
    /// </summary>
    internal (ulong VoxelBytes, ulong BvhBytes) GpuBufferCapacity => (_voxelBufferCapacity, _bvhBufferCapacity);

    /// <summary>
    /// 获取队列异步提交累计次数，供视口性能采样换算每帧提交量
    /// </summary>
    internal long SubmitCount => _context?.AsyncSubmitCount ?? 0;

    /// <summary>
    /// 获取栅栏等待累计毫秒，供视口性能采样定位 CPU 等待 GPU 的耗时
    /// </summary>
    internal double FenceWaitTotalMs => _context?.FenceWaitMs ?? 0;

    /// <summary>
    /// 获取工作集同步的合计耗时（构建、BVH、打包与上传）
    /// </summary>
    internal double SyncTotalMs => SyncWorksetBuildMs + SyncBvhBuildMs + SyncPackMs + SyncUploadMs;

    /// <summary>
    /// 获取工作集累计重建次数，供视口性能采样判断某一帧是否真的重建过工作集
    /// </summary>
    internal int SyncCompletedCount { get; private set; }

    /// <summary>诊断：当前是否走砖驻留路径</summary>
    internal bool DiagnosticUsingBrickPath => _usingBrickPath;

    /// <summary>诊断：拖动实例预览是否处于激活状态</summary>
    internal bool DiagnosticDragPreviewActive => _dragPreviewActive;

    /// <summary>诊断：拖动实例变换是否已经生效</summary>
    internal bool DiagnosticDragPreviewAccelerationCurrent => _dragPreviewAccelerationCurrent;

    /// <summary>诊断：拖动实例的体素数</summary>
    internal int DiagnosticDragPreviewCells => _dragPreviewCells.Count;

    /// <summary>诊断：拖动实例几何版本与已生效的加速结构版本</summary>
    internal long DiagnosticDragPreviewGeometryVersion => _dragPreviewGeometryVersion;

    /// <summary>诊断：拖动实例已生效的加速结构版本</summary>
    internal long DiagnosticDragPreviewAccelerationVersion => _dragPreviewAccelerationVersion;

    /// <summary>诊断：拖动实例的当前工作集原点</summary>
    internal VoxelCoord64 DiagnosticDragPreviewOrigin => _dragPreviewOrigin;

    /// <summary>诊断：拖动实例叠加的残差旋转</summary>
    internal System.Numerics.Quaternion DiagnosticDragPreviewRotation => _dragPreviewRotation;

    /// <summary>诊断：拖动实例的旋转枢轴</summary>
    internal System.Numerics.Vector3 DiagnosticDragPreviewPivot => _dragPreviewPivot;

    /// <summary>诊断：硬件加速结构里是否已有拖动实例</summary>
    internal bool DiagnosticDragAccelerationAvailable => _shadowAcceleration?.HasDragAcceleration ?? false;

    /// <summary>诊断：硬件加速结构里拖动实例的体素数</summary>
    internal int DiagnosticDragAccelerationCells => _shadowAcceleration?.DragAccelerationCellCount ?? 0;

    /// <summary>诊断：硬件加速结构里拖动实例的局部原点</summary>
    internal VoxelCoord64 DiagnosticDragAccelerationOrigin => _shadowAcceleration?.DragAccelerationOrigin ?? default;

    /// <summary>诊断：拖动实例的 TLAS 是否有效</summary>
    internal bool DiagnosticDragHasTlas => _shadowAcceleration?.DiagnosticHasTlas ?? false;

    /// <summary>诊断：拖动实例 BLAS 是否有效</summary>
    internal bool DiagnosticDragHasBlas => _shadowAcceleration?.DiagnosticHasDragBlas ?? false;

    /// <summary>诊断：实例 1 是否标记为可见</summary>
    internal bool DiagnosticDragInstanceVisible => _shadowAcceleration?.DiagnosticDragInstanceVisible ?? false;

    /// <summary>诊断：最近写入实例缓冲的拖动对象平移</summary>
    internal System.Numerics.Vector3 DiagnosticDragTranslation =>
        _shadowAcceleration?.DiagnosticLastDragTranslation ?? default;

    /// <summary>诊断：加速结构使用的静态工作集原点</summary>
    internal VoxelCoord64 DiagnosticDragStaticOrigin =>
        _shadowAcceleration?.DiagnosticStaticOrigin ?? default;

    /// <summary>诊断：着色器用于平移射线的加速结构原点</summary>
    internal VoxelCoord64 DiagnosticShadowOrigin => _shadowAccelerationOrigin;

    /// <summary>诊断：主射线是否绑定硬件 ray query</summary>
    internal bool DiagnosticHardwareShadowsActive => _hardwareShadowsActive;

    /// <summary>诊断：当前工作集原点</summary>
    internal VoxelCoord64 DiagnosticWorksetOrigin => _workset.Origin;

    /// <summary>诊断：当前工作集格数</summary>
    internal int DiagnosticWorksetCells => _workset.Cells.Count;

    /// <summary>诊断：当前工作集源内容版本</summary>
    internal int DiagnosticWorksetSourceVersion => _workset.SourceVersion;

    /// <summary>诊断：累计真正派发 Compute 的帧数</summary>
    internal long DiagnosticDispatchFrames { get; private set; }
    private bool _loggedFirstAmdDispatch;

    /// <summary>诊断：当前连续复用旧画面的帧数</summary>
    internal int DiagnosticConvergedFrames => _realtimeConvergedFrames;

    /// <summary>场景视口当前求交后端，取值为「硬件 ray query」或「软件 BVH」</summary>
    internal string RayBackendStatus => _rayBackendStatus;

    /// <summary>回退软件求交时的原因，硬件生效时为空</summary>
    internal string RayFallbackReason => _rayFallbackReason;

    private string _rayBackendStatus = UiText.Get("未初始化");
    private string _rayFallbackReason = string.Empty;
    private string _rayFallbackLogged = string.Empty;

    /// <summary>
    /// 记录一次软件回退，并在原因变化时写日志：AMD 驱动问题排查主要依赖这条记录
    /// </summary>
    /// <param name="reason">回退原因</param>
    private void SetRayFallback(string reason)
    {
        _rayBackendStatus = UiText.Get("软件 BVH");
        _rayFallbackReason = reason;
        if (string.Equals(_rayFallbackLogged, reason, StringComparison.Ordinal)) return;
        _rayFallbackLogged = reason;
        MVoxelLog.Warn($"场景视口求交回退软件 BVH：{reason}；设备 {_context?.DeviceName ?? "未知设备"}，" +
            UiText.Format($"工作集 {_workset.Cells.Count:N0} 格，同步序号 {SyncCompletedCount}"));
    }

    /// <summary>
    /// 记录硬件求交已生效：从软件回退恢复到硬件时写一条日志，便于确认恢复时机
    /// </summary>
    private void SetRayHardwareActive()
    {
        if (string.Equals(_rayBackendStatus, UiText.Get("硬件 ray query"), StringComparison.Ordinal) &&
            _rayFallbackReason.Length == 0) return;
        _rayBackendStatus = UiText.Get("硬件 ray query");
        _rayFallbackReason = string.Empty;
        _rayFallbackLogged = string.Empty;
        MVoxelLog.Info($"场景视口求交使用硬件 ray query；设备 {_context?.DeviceName ?? "未知设备"}，" +
            UiText.Format($"加速结构 {_hardwareShadowCellCount:N0} 格，同步序号 {SyncCompletedCount}"));
    }

    /// <summary>诊断：主射线是否使用硬件加速结构</summary>
    internal bool DiagnosticHardwareCurrent => _hardwareShadowGeometryCurrent;

    /// <summary>诊断：加速结构构建时对应的工作集同步序号</summary>
    internal long DiagnosticAccelerationBuiltVersion => _shadowAccelerationBuiltVersion;

    /// <summary>诊断：加速结构已看到的同步序号</summary>
    internal long DiagnosticAccelerationSeenVersion => _shadowAccelerationSeenVersion;

    /// <summary>诊断：加速结构中的格数</summary>
    internal int DiagnosticAccelerationCells => _shadowAcceleration?.AccelerationCellCount ?? 0;

    /// <summary>诊断：加速结构原点是否有效及原点</summary>
    internal VoxelCoord64? DiagnosticAccelerationOrigin =>
        _shadowAccelerationOriginValid ? _shadowAccelerationOrigin : null;

    /// <summary>诊断：当前帧参数里 P_HW_RT_CURRENT 的实际取值</summary>
    internal float DiagnosticHardwareFlag
    {
        get
        {
            if (_lastParameters is null) return -1F;
            return _lastParameters[VoxelRenderParameters.HardwareShadowCurrent];
        }
    }

    /// <summary>诊断：前三个格的世界坐标，用于确认几何是否真的移动</summary>
    internal IReadOnlyList<VoxelCoord64> DiagnosticFirstCells()
    {
        var cells = _workset.Cells;
        var origin = _workset.Origin;
        var count = Math.Min(3, cells.Count);
        var result = new VoxelCoord64[count];
        for (var index = 0; index < count; index++)
            result[index] = new VoxelCoord64(origin.X + cells[index].X, origin.Y + cells[index].Y, origin.Z + cells[index].Z);
        return result;
    }


    /// <summary>
    /// 是否启用 GPU 时间戳采样。视口性能日志用它区分 CPU 等待与 GPU 计算，
    /// 性能分析器另有自己的帧标识；采样异步回读，不阻塞 GPU
    /// </summary>
    internal bool GpuProfilingEnabled { get; set; }

    /// <summary>
    /// 当前帧标识，GPU 结果回读后据此写回对应帧样本
    /// </summary>
    internal long GpuTimingToken { get; set; }

    /// <summary>
    /// 最近一次成功回读的 GPU 计算耗时毫秒
    /// </summary>
    internal double LastGpuFrameMs => _lastGpuFrameMs;

    /// <summary>
    /// 最近一次成功回读的采样段耗时毫秒：路径求交与着色，不含收尾通道
    /// </summary>
    internal double LastGpuSamplingMs => _lastGpuSamplingMs;

    /// <summary>
    /// 最近一次成功回读的收尾段耗时毫秒：降噪、Bloom、选中描边与 FXAA
    /// </summary>
    internal double LastGpuFinishMs => _lastGpuFinishMs;

    /// <summary>
    /// 当前设备是否支持 GPU 时间戳采样
    /// </summary>
    internal bool GpuTimingSupported => _context?.SupportsTimestamps == true && !_gpuTimingBroken;

    /// <summary>本帧重建硬件阴影前等待已提交 Compute 完成的耗时毫秒</summary>
    internal double LastComputeIdleWaitMs => _lastComputeIdleWaitMs;

    /// <summary>本帧硬件阴影加速结构重建（含工作集快照）的耗时毫秒</summary>
    internal double LastShadowAccelerationBuildMs => _lastShadowAccelerationBuildMs;

    /// <summary>当前渲染设备名称，用于日志归因</summary>
    internal string DeviceName => _context?.DeviceName ?? UiText.Get("未知设备");

    /// <summary>
    /// 重置渐进渲染累积
    /// </summary>
    internal void ResetAccumulation()
    {
        InvalidateOidnPreview();
        // 丢掉未完成的轮或短时间内再次重置，说明相机或采样参数在连续变化：
        // 连续两次才把下一轮升级为整幅一帧，单次编辑仍按横条推进，避免每次改参数都付整帧开销
        var now = Environment.TickCount64;
        var continuousReset = _pathRoundOpen ||
            (_pathRoundResetAtMs != 0 && now - _pathRoundResetAtMs <= PathTransientResetWindowMs);
        _pathRoundResetStreak = continuousReset ? _pathRoundResetStreak + 1 : 0;
        _pathRoundResetAtMs = now;
        if (_pathRoundResetStreak >= 2) _pathFullFramePending = true;
        AccumulatedSamples = 0;
        _adaptivePathLimit = 0;
        _realtimeConvergedFrames = 0;
        _lastParameters = null;
        _clearAccumulationPending = true;
        _realtimeHistoryInvalid = true;
        _displayRefreshPending = false;
        ClosePathRound();
    }

    /// <summary>
    /// 结束进行中的采样轮，下一次采样会从新一轮的横条零重新开始
    /// </summary>
    private void ClosePathRound()
    {
        _pathRoundOpen = false;
        _pathRoundNextStrip = 0;
        _pathRoundTotalStrips = 0;
        _pathRoundParameters = null;
        _pathRoundAccumulatedBase = 0;
    }

    /// <summary>
    /// 请求只在已有采样结果上重跑收尾通道，用于曝光、色调映射、降噪和 Bloom
    /// 这类只影响显示的参数变化，避免丢弃已经完成的路径样本
    /// </summary>
    internal void RequestDisplayRefresh()
    {
        InvalidateOidnPreview();
        _displayRefreshPending = true;
    }

    /// <summary>
    /// 采样达到上限后把累积计数收敛到新上限，用于降低样本上限时保留已有画面
    /// </summary>
    /// <param name="maximumSamples">新的累积样本上限</param>
    internal void LimitAccumulatedSamples(int maximumSamples)
    {
        var limit = Math.Max(0, maximumSamples);
        // 自适应预算按上限确定；改变上限后不能再用全局进度解释已停止的像素。
        if (_adaptivePathLimit > 0 && _adaptivePathLimit != limit) ResetAccumulation();
        if (AccumulatedSamples > limit)
        {
            InvalidateOidnPreview();
            AccumulatedSamples = limit;
        }
    }

    /// <summary>
    /// 尝试绘制 Vulkan 场景视图
    /// </summary>
    internal bool RenderSceneView(RenderSettings settings, in VoxelRenderParameters.FrameState frameState,
        int widthPixels, int heightPixels)
    {
        if (_lastParameters is { } previous && previous[VoxelRenderParameters.ModePath] > .5F)
            InvalidateOidnPreview();
        _usingHardwareRayTracing = false;
        if (_context?.IsDeviceLost == true) return false;
        // 实时模式会把累积图当作 Bloom 的 HDR 输入整张改写，
        // 进行中的采样轮必须先作废，否则下次继续采样会读到被覆盖的旧样本
        if (_pathRoundOpen || _adaptivePathLimit > 0)
        {
            ClosePathRound();
            _clearAccumulationPending = true;
            AccumulatedSamples = 0;
            _adaptivePathLimit = 0;
        }

        return DispatchCompute(settings, frameState, widthPixels, heightPixels, pathMode: false);
    }

    /// <summary>
    /// 尝试绘制 Vulkan 渐进式路径追踪视图
    /// </summary>
    internal bool RenderPathView(RenderSettings settings, in VoxelRenderParameters.FrameState frameState,
        int widthPixels, int heightPixels, int displayInterval = 1)
    {
        // 渲染视图同样优先走硬件 ray query：软件 BVH 在主射线上是数量级的差距。
        // 设备不支持或已被判定需要回退时退回软件，着色与光照完全一致
        var hardwareAvailable = _context?.SupportsHardwareRayQuery == true && _context.IsDeviceLost == false;
        _usingHardwareRayTracing = HardwareRayTracingPreferred && hardwareAvailable;
        if (_usingHardwareRayTracing != _pathViewHardwareActive)
        {
            _pathViewHardwareActive = _usingHardwareRayTracing;
            MVoxelLog.Info(_usingHardwareRayTracing
                ? UiText.Format($"渲染视图求交使用硬件 ray query；设备 {_context?.DeviceName ?? UiText.Get("未知设备")}")
                : UiText.Format($"渲染视图求交使用软件 BVH；设备 {_context?.DeviceName ?? UiText.Get("未知设备")}，") +
                  UiText.Format($"原因 {(HardwareRayTracingPreferred ? UiText.Get("设备不支持或已丢失") : UiText.Get("本会话已回退软件"))}"));
        }

        if (_context?.IsDeviceLost == true) return false;
        // 硬件加速只替换 TraceShadow 的求交后端，完整着色、光源、自发光、
        // 相机效果与三种太阳方案都走同一份 Compute 着色器，因此这里不再有
        // “基础颜色专用”分支，也就不会因为切到硬件而漏掉任何效果
        return DispatchCompute(settings, frameState, widthPixels, heightPixels, pathMode: true, displayInterval: displayInterval);
    }

    /// <summary>
    /// 尝试使用当前 Vulkan 累积结果执行呈现
    /// </summary>
    internal bool Present(RenderSettings settings, in VoxelRenderParameters.FrameState frameState,
        int widthPixels, int heightPixels)
    {
        if (DisplayTextureId == IntPtr.Zero) return false;
        // 采样已完成时，只有后处理参数变化才需要刷新；其余情况直接复用现有纹理
        return !_displayRefreshPending ||
               DispatchDisplayRefresh(settings, frameState, widthPixels, heightPixels);
    }

    /// <summary>
    /// 构造本帧参数块并补齐工作集、环境贴图和场景光源等运行期字段
    /// </summary>
    /// <param name="settings">当前渲染设置</param>
    /// <param name="frameState">相机与工作集状态</param>
    private float[] BuildParameters(RenderSettings settings, in VoxelRenderParameters.FrameState frameState)
    {
        var parameters = VoxelRenderParameters.Build(settings, frameState, frameState.FrameIndex);
        parameters[VoxelRenderParameters.SurfaceDepositCount] = _surfaceDepositPacked.Length / SurfaceDepositFloats;
        parameters[VoxelRenderParameters.SurfaceReceiverSlots] = _surfaceReceiverWords.Length / SurfaceReceiverLayerTable.WordsPerSlot;
        parameters[VoxelRenderParameters.VoxelCount] = _workset.Cells.Count;
        parameters[VoxelRenderParameters.BvhNodeCount] = _bvhNodeCount;
        parameters[VoxelRenderParameters.BrickMode] = _usingBrickPath ? 1F : 0F;
        // 笔划编辑期间加速结构落后于工作集，但仍可用：差异全部落在编辑区域内，
        // 着色器在区域内退回当前工作集的软件 BVH，区域外继续用加速结构
        var editRegion = _editRegionActive && _hardwareShadowsActive;
        // 防御：加速结构必须确实对应本帧工作集。同步序号或格数对不上时，
        // 主射线一律退回当前 cells[] 的软件求交，杜绝按旧几何出画面
        var accelerationMatchesWorkset = _hardwareShadowGeometryCurrent &&
            _shadowAccelerationBuiltVersion == SyncCompletedCount &&
            _shadowAcceleration is { } acceleration && acceleration.AccelerationCellCount == _workset.Cells.Count;
        parameters[VoxelRenderParameters.HardwareShadowCurrent] =
            accelerationMatchesWorkset || editRegion || _dragPreviewAccelerationCurrent ? 1F : 0F;
        parameters[VoxelRenderParameters.EditRegionActive] = editRegion ? 1F : 0F;
        if (editRegion)
        {
            parameters[VoxelRenderParameters.EditRegionMinX] = _editRegionMinimum.X;
            parameters[VoxelRenderParameters.EditRegionMinY] = _editRegionMinimum.Y;
            parameters[VoxelRenderParameters.EditRegionMinZ] = _editRegionMinimum.Z;
            parameters[VoxelRenderParameters.EditRegionMaxX] = _editRegionMaximum.X + 1;
            parameters[VoxelRenderParameters.EditRegionMaxY] = _editRegionMaximum.Y + 1;
            parameters[VoxelRenderParameters.EditRegionMaxZ] = _editRegionMaximum.Z + 1;
        }

        // 区域体素数量大于零时，区域求交改读独立缓冲，工作集可以保持冻结
        parameters[VoxelRenderParameters.EditRegionCellCount] = _regionCellCount;

        if (_shadowAccelerationOriginValid)
        {
            parameters[VoxelRenderParameters.ShadowOriginX] = _shadowAccelerationOrigin.X;
            parameters[VoxelRenderParameters.ShadowOriginY] = _shadowAccelerationOrigin.Y;
            parameters[VoxelRenderParameters.ShadowOriginZ] = _shadowAccelerationOrigin.Z;
        }

        parameters[VoxelRenderParameters.HardwareShadowCellCount] = _hardwareShadowCellCount;
        // 拖动实例：着色器按实例自定义索引 1 读拖动对象的体素快照，
        // 再叠加实例平移把盒体放回世界坐标
        var dragInstance = _dragPreviewActive && _dragPreviewAccelerationCurrent;
        parameters[VoxelRenderParameters.DragInstanceActive] = dragInstance ? 1F : 0F;
        parameters[VoxelRenderParameters.DragOriginX] = _dragPreviewOrigin.X;
        parameters[VoxelRenderParameters.DragOriginY] = _dragPreviewOrigin.Y;
        parameters[VoxelRenderParameters.DragOriginZ] = _dragPreviewOrigin.Z;
        parameters[VoxelRenderParameters.DragOffsetX] = _dragPreviewOffset.X;
        parameters[VoxelRenderParameters.DragOffsetY] = _dragPreviewOffset.Y;
        parameters[VoxelRenderParameters.DragOffsetZ] = _dragPreviewOffset.Z;
        parameters[VoxelRenderParameters.DragRotationX] = _dragPreviewRotation.X;
        parameters[VoxelRenderParameters.DragRotationY] = _dragPreviewRotation.Y;
        parameters[VoxelRenderParameters.DragRotationZ] = _dragPreviewRotation.Z;
        parameters[VoxelRenderParameters.DragRotationW] = _dragPreviewRotation.W;
        parameters[VoxelRenderParameters.DragPivotX] = _dragPreviewPivot.X;
        parameters[VoxelRenderParameters.DragPivotY] = _dragPreviewPivot.Y;
        parameters[VoxelRenderParameters.DragPivotZ] = _dragPreviewPivot.Z;
        parameters[VoxelRenderParameters.DragCellCount] = _dragPreviewCells.Count;
        parameters[VoxelRenderParameters.OutlineMaskActive] = _outlineMaskActive ? 1F : 0F;
        parameters[VoxelRenderParameters.EnvEnabled] = HasEnvironment ? 1F : 0F;
        parameters[VoxelRenderParameters.EnvWidth] = _environmentWidth;
        parameters[VoxelRenderParameters.EnvHeight] = _environmentHeight;
        parameters[VoxelRenderParameters.EnvIntensity] = _environmentIntensity;
        parameters[VoxelRenderParameters.SceneLightCount] = _sceneLightCount;
        return parameters;
    }

    /// <summary>
    /// 只重跑收尾通道：用已有 HDR 累积和引导图刷新显示，不重新求交也不推进样本计数
    /// </summary>
    /// <param name="settings">当前渲染设置</param>
    /// <param name="frameState">相机与工作集状态</param>
    /// <param name="widthPixels">输出宽度</param>
    /// <param name="heightPixels">输出高度</param>
    /// <returns>是否成功提交显示刷新</returns>
    private bool DispatchDisplayRefresh(RenderSettings settings,
        in VoxelRenderParameters.FrameState frameState, int widthPixels, int heightPixels)
    {
        _displayRefreshPending = false;
        // 软件 BVH 与硬件 Ray Query 共用计算管线和 HDR 累积图。
        if (!IsAvailable || _context is null || _api is not { } api || widthPixels <= 0 || heightPixels <= 0)
        {
            return false;
        }

        // 尺寸变化会让累积失效，此时保留上一张纹理，交给下一轮正常采样重建
        if (_accumulationImage.Handle == 0 || _outputImage.Handle == 0 ||
            _outputWidth != (uint)widthPixels || _outputHeight != (uint)heightPixels)
        {
            return true;
        }

        if (!_accumulationInitialized || AccumulatedSamples <= 0) return true;
        // 一轮采样还没跑完时累积图里是新旧样本混在一起的，不能拿来刷新显示
        if (_pathRoundOpen) return true;
        var parameters = BuildParameters(settings, frameState);
        DispatchDisplayPass(api, parameters, widthPixels, heightPixels);
        // 这里只构造了显示参数，不替换保存太阳阴影及采样状态的上轮完整参数。
        _oidnDisplayParameters = parameters;
        return true;
    }

    /// <summary>
    /// 提交一次纯显示刷新通道：读取现有 HDR 累积与引导图，按当前后处理参数写回输出图像
    /// </summary>
    /// <param name="api">Vulkan API</param>
    /// <param name="parameters">渲染参数块</param>
    /// <param name="widthPixels">输出宽度</param>
    /// <param name="heightPixels">输出高度</param>
    private void DispatchDisplayPass(Vk api, float[] parameters, int widthPixels, int heightPixels)
    {
        parameters[VoxelRenderParameters.DisplayPass] = 1F;
        var slot = AcquireRingSlot();
        UploadParameters(slot, parameters);
        var commandBuffer = _ringCommands[slot];
        TransitionAccumulationToGeneral(commandBuffer);
        RecordDisplayPass(api, commandBuffer, _ringSets[slot], widthPixels, heightPixels);
        CommitRingSlot(slot);
        parameters[VoxelRenderParameters.DisplayPass] = 0F;
    }

    // 调用方保证 binding 4 指向可读取的线性 HDR 图，来源可以是累积或离线降噪结果。
    private void RecordDisplayPass(Vk api, CommandBuffer commandBuffer, DescriptorSet set, int widthPixels, int heightPixels,
        OidnOutput? output = null)
    {
        TransitionOutputToGeneral(commandBuffer, output);
        TransitionGuideToGeneral(commandBuffer);
        BindComputeTile(commandBuffer, set, 0, 0, post: !_editingView);
        var groupX = ((uint)widthPixels + 7U) / 8U;
        var groupY = ((uint)heightPixels + 7U) / 8U;
        api.CmdDispatch(commandBuffer, groupX, groupY, 1);
        LastDispatchCount++;
        LastWorkgroupCount += (long)groupX * groupY;
        TransitionOutputToShaderRead(commandBuffer, output);
    }

    /// <summary>
    /// 尝试保存当前 Vulkan 显示结果
    /// </summary>
    /// <param name="path">输出文件路径</param>
    /// <returns>当前是否保存成功</returns>
    internal bool SaveDisplayPng(string path, bool propagateErrors = false, FilmGrade? grade = null)
    {
        var saveWatch = Stopwatch.StartNew();
        LastSaveKind = "PNG";
        if (_context is null || _api is not { } api ||
            _outputImage.Handle == 0 || !_outputIsShaderReadOnly || _outputWidth == 0 || _outputHeight == 0)
        {
            return false;
        }

        var byteCount = checked((ulong)_outputWidth * _outputHeight * 4);
        var logAmdReadback = _context.IsAmdDevice;
        var readbackWatch = logAmdReadback ? Stopwatch.StartNew() : null;
        if (logAmdReadback) MVoxelLog.Info("AMD PNG GPU 回读开始");
        var (stagingBuffer, stagingMemory) = CreateBuffer(
            byteCount,
            BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        try
        {
            byte[] pixels = new byte[checked((int)byteCount)];
            _context.ExecuteImmediate(commandBuffer =>
            {
                ImageMemoryBarrier toTransfer = new()
                {
                    SType = StructureType.ImageMemoryBarrier,
                    OldLayout = ImageLayout.ShaderReadOnlyOptimal,
                    NewLayout = ImageLayout.TransferSrcOptimal,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = _outputImage,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                    SrcAccessMask = AccessFlags.ShaderReadBit,
                    DstAccessMask = AccessFlags.TransferReadBit
                };
                api.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.FragmentShaderBit,
                    PipelineStageFlags.TransferBit, 0, 0, null, 0, null, 1, in toTransfer);

                BufferImageCopy copy = new()
                {
                    BufferOffset = 0,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageOffset = default,
                    ImageExtent = new Extent3D(_outputWidth, _outputHeight, 1)
                };
                api.CmdCopyImageToBuffer(commandBuffer, _outputImage, ImageLayout.TransferSrcOptimal,
                    stagingBuffer, 1, in copy);

                ImageMemoryBarrier backToShader = new()
                {
                    SType = StructureType.ImageMemoryBarrier,
                    OldLayout = ImageLayout.TransferSrcOptimal,
                    NewLayout = ImageLayout.ShaderReadOnlyOptimal,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = _outputImage,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                    SrcAccessMask = AccessFlags.TransferReadBit,
                    DstAccessMask = AccessFlags.ShaderReadBit
                };
                api.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.TransferBit,
                    PipelineStageFlags.FragmentShaderBit, 0, 0, null, 0, null, 1, in backToShader);
            });
            if (logAmdReadback) MVoxelLog.Info($"AMD PNG GPU 回读复制返回：{readbackWatch!.Elapsed.TotalMilliseconds:0.0} ms");
            LastSaveReadbackMs = readbackWatch?.Elapsed.TotalMilliseconds ?? 0;

            void* mapped = null;
            Check(api.MapMemory(_device, stagingMemory, 0, byteCount, 0, &mapped), UiText.Get("映射渲染导出暂存缓冲"));
            try
            {
                Marshal.Copy((nint)mapped, pixels, 0, pixels.Length);
            }
            finally
            {
                api.UnmapMemory(_device, stagingMemory);
            }

            if (grade is not null) pixels = grade.Apply(pixels, (int)_outputWidth, (int)_outputHeight);
            AtomicFile.WriteBytes(path, PngEncoder.EncodeRgba8(pixels, (int)_outputWidth, (int)_outputHeight));
            if (logAmdReadback) MVoxelLog.Info($"AMD PNG 写盘完成：{readbackWatch!.Elapsed.TotalMilliseconds:0.0} ms");
            LastSaveMs = saveWatch.Elapsed.TotalMilliseconds;
            return true;
        }
        catch (Exception exception)
        {
            MVoxelLog.Error("导出 Vulkan 渲染图像失败", exception);
            if (propagateErrors) throw;
            return false;
        }
        finally
        {
            api.DestroyBuffer(_device, stagingBuffer, null);
            api.FreeMemory(_device, stagingMemory, null);
        }
    }

    /// <summary>
    /// 尝试把路径追踪 HDR 累积缓冲导出为 Radiance .hdr 文件。
    /// 从 rgba16f 累积图像读回线性浮点值，不做色调映射，保留全部动态范围
    /// </summary>
    /// <param name="path">输出 .hdr 文件路径</param>
    /// <returns>当前是否保存成功</returns>
    internal bool SaveDisplayHdr(string path)
    {
        var saveWatch = Stopwatch.StartNew();
        LastSaveKind = "HDR";
        if (_context is null || _api is null ||
            _accumulationImage.Handle == 0 || _outputWidth == 0 || _outputHeight == 0)
        {
            return false;
        }

        try
        {
            var rgb = ReadLinearHdr();
            LastSaveReadbackMs = saveWatch.Elapsed.TotalMilliseconds;
            var rgbe = RadianceImage.EncodeRgbe(rgb);
            AtomicFile.WriteBytes(path, RadianceImage.ComposeRadiance((int)_outputWidth, (int)_outputHeight, rgbe));
            LastSaveMs = saveWatch.Elapsed.TotalMilliseconds;
            return true;
        }
        catch (Exception exception)
        {
            MVoxelLog.Error("导出 Vulkan HDR 图像失败", exception);
            return false;
        }
    }

    // 直接从映射的 RGBA16F 解包为连续 RGB32F。A 为标准误，既不是颜色也不是透明度。
    private float[] ReadLinearHdr() => ReadAccumulation(static source =>
    {
        var pixels = source.Length / 4;
        var rgb = new float[checked(pixels * 3)];
        for (int i = 0; i < pixels; i++)
        {
            rgb[i * 3] = (float)source[i * 4];
            rgb[i * 3 + 1] = (float)source[i * 4 + 1];
            rgb[i * 3 + 2] = (float)source[i * 4 + 2];
        }
        return rgb;
    });

    private T ReadAccumulation<T>(Func<ReadOnlySpan<Half>, T> unpack)
    {
        var api = _api!;
        var pixels = checked((int)(_outputWidth * _outputHeight));
        var byteCount = checked((ulong)pixels * 8);
        var (stagingBuffer, stagingMemory) = CreateBuffer(
            byteCount,
            BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        try
        {
            _context!.ExecuteImmediate(commandBuffer =>
            {
                // 累积图像常驻 General 布局，只需访问掩码屏障
                ImageMemoryBarrier toTransfer = new()
                {
                    SType = StructureType.ImageMemoryBarrier,
                    OldLayout = ImageLayout.General,
                    NewLayout = ImageLayout.General,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = _accumulationImage,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                    SrcAccessMask = AccessFlags.ShaderWriteBit,
                    DstAccessMask = AccessFlags.TransferReadBit
                };
                api.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.ComputeShaderBit,
                    PipelineStageFlags.TransferBit, 0, 0, null, 0, null, 1, in toTransfer);

                BufferImageCopy copy = new()
                {
                    BufferOffset = 0,
                    BufferRowLength = 0,
                    BufferImageHeight = 0,
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageOffset = default,
                    ImageExtent = new Extent3D((uint)_outputWidth, (uint)_outputHeight, 1)
                };
                api.CmdCopyImageToBuffer(commandBuffer, _accumulationImage, ImageLayout.General,
                    stagingBuffer, 1, in copy);

                ImageMemoryBarrier backToShader = new()
                {
                    SType = StructureType.ImageMemoryBarrier,
                    OldLayout = ImageLayout.General,
                    NewLayout = ImageLayout.General,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = _accumulationImage,
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                    SrcAccessMask = AccessFlags.TransferReadBit,
                    DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit
                };
                api.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.TransferBit,
                    PipelineStageFlags.ComputeShaderBit, 0, 0, null, 0, null, 1, in backToShader);
            });
            if (_context.IsDeviceLost) throw new InvalidOperationException("Vulkan device lost during HDR readback.");
            void* mapped = null;
            Check(api.MapMemory(_device, stagingMemory, 0, byteCount, 0, &mapped), UiText.Get("映射 HDR 导出暂存缓冲"));
            try
            {
                return unpack(new ReadOnlySpan<Half>(mapped, checked(pixels * 4)));
            }
            finally
            {
                api.UnmapMemory(_device, stagingMemory);
            }
        }
        finally
        {
            api.DestroyBuffer(_device, stagingBuffer, null);
            api.FreeMemory(_device, stagingMemory, null);
        }
    }

    /// <summary>
    /// 释放 Vulkan 体素资源
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        InvalidateOidnPreview();
        // A pending vkCreateComputePipelines uses this device and pipeline layout.
        // Join before destroying either, including on the device-lost path.
        CompletePostCreation(wait: true);
        foreach (var variant in new[] { _realtime, _path })
        {
            _variant = variant;
            CompleteComputePipelineCreation(wait: true);
            CompleteHardwarePipelineCreation(wait: true);
        }
        if (_api is { } api)
        {
            // 设备已丢失后，继续等待队列或逐项销毁原生资源可能再次触发驱动异常。
            // 此时放弃管线的原生清理，最终由 Vulkan 设备销毁统一回收。
            if (_context?.IsDeviceLost == true)
            {
                _hardwareRayTracingPipeline = null;
                _shadowAcceleration = null;
                _variant.HardwareShadowPipeline = default;
                // 只清理纯托管的句柄记录，不再调用故障设备上的描述符释放
                _displayTextureId = IntPtr.Zero;
                return;
            }

            api.DeviceWaitIdle(_device);
            _hardwareRayTracingPipeline?.Dispose();
            _hardwareRayTracingPipeline = null;
            _shadowAcceleration?.Dispose();
            _shadowAcceleration = null;
            foreach (var variant in new[] { _realtime, _path })
            {
                if (variant.HardwareShadowPipeline.Handle != 0) api.DestroyPipeline(_device, variant.HardwareShadowPipeline, null);
                if (variant.ComputePipeline.Handle != 0) api.DestroyPipeline(_device, variant.ComputePipeline, null);
            }
            if (_displayTextureId != IntPtr.Zero)
            {
                _imguiRenderer?.UnregisterTexture(_displayTextureId);
                _displayTextureId = IntPtr.Zero;
            }

            DestroyOutputImage(api);
            if (_postPipeline.Handle != 0) api.DestroyPipeline(_device, _postPipeline, null);
            if (_computePipelineLayout.Handle != 0) api.DestroyPipelineLayout(_device, _computePipelineLayout, null);
            if (_computeDescriptorPool.Handle != 0) api.DestroyDescriptorPool(_device, _computeDescriptorPool, null);
            if (_computeDescriptorLayout.Handle != 0) api.DestroyDescriptorSetLayout(_device, _computeDescriptorLayout, null);
            for (var slot = 0; slot < TileRingDepth; slot++)
            {
                if (_ringFences[slot].Handle != 0) api.DestroyFence(_device, _ringFences[slot], null);
                if (_ringParameterBuffers[slot].Handle != 0)
                {
                    if (_mappedParameters[slot] != 0)
                    {
                        api.UnmapMemory(_device, _ringParameterMemory[slot]);
                        _mappedParameters[slot] = 0;
                    }
                    api.DestroyBuffer(_device, _ringParameterBuffers[slot], null);
                    api.FreeMemory(_device, _ringParameterMemory[slot], null);
                }
            }

            if (_gpuTimestampPool.Handle != 0) api.DestroyQueryPool(_device, _gpuTimestampPool, null);
            if (_gpuTimestampEnd.Handle != 0)
            {
                var timestampBuffer = _gpuTimestampEnd;
                api.FreeCommandBuffers(_device, _ringCommandPool, 1, &timestampBuffer);
            }

            if (_gpuTimestampFence.Handle != 0) api.DestroyFence(_device, _gpuTimestampFence, null);
            if (_ringCommandPool.Handle != 0) api.DestroyCommandPool(_device, _ringCommandPool, null);
            if (_materialTableBuffer.Handle != 0)
            {
                api.DestroyBuffer(_device, _materialTableBuffer, null);
                api.FreeMemory(_device, _materialTableMemory, null);
            }

            if (_environmentBuffer.Handle != 0)
            {
                api.DestroyBuffer(_device, _environmentBuffer, null);
                api.FreeMemory(_device, _environmentMemory, null);
            }

            if (_sceneLightBuffer.Handle != 0)
            {
                api.DestroyBuffer(_device, _sceneLightBuffer, null);
                api.FreeMemory(_device, _sceneLightMemory, null);
            }

            DestroyProbeVolumeBuffer(api);
            DestroySunDepthBuffer();

            if (_stagingBuffer.Handle != 0)
            {
                api.DestroyBuffer(_device, _stagingBuffer, null);
                api.FreeMemory(_device, _stagingMemory, null);
                _stagingBuffer = default;
                _stagingMemory = default;
                _stagingCapacity = 0;
            }

            DestroyBvhBuffer(api);
            DestroyVoxelBuffer(api);
            DestroyBrickTableBuffer(api);
            DestroyEmissiveBuffer();
        }
    }

    /// <summary>
    /// 创建计算着色器、参数缓冲和描述符资源
    /// </summary>
    private void InitializeComputeResources()
    {
        try
        {
            ValidateComputeImageFormats();
            _computeDescriptorLayout = CreateComputeDescriptorLayout();
            _computeDescriptorPool = CreateComputeDescriptorPool();
            AllocateComputeDescriptorSets();
            var parameterBytes = (ulong)(VoxelRenderParameters.SlotCount * 4 * sizeof(float));
            for (var slot = 0; slot < TileRingDepth; slot++)
            {
                (_ringParameterBuffers[slot], _ringParameterMemory[slot]) = CreateBuffer(
                    parameterBytes,
                    BufferUsageFlags.UniformBufferBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
                void* mapped = null;
                Check(_api!.MapMemory(_device, _ringParameterMemory[slot], 0, parameterBytes, 0, &mapped),
                    UiText.Get("映射体素 Compute 参数缓冲"));
                _mappedParameters[slot] = (nint)mapped;
            }

            CreateRingCommands();
            if (_context is not null)
            {
                var tableBytes = MaterialTableBytes + SurfaceDepositFloats * sizeof(float);
                _materialTableBufferBytes = tableBytes;
                (_materialTableBuffer, _materialTableMemory) = CreateBuffer(
                    tableBytes,
                    BufferUsageFlags.StorageBufferBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
                 SetMaterialTable(MVoxel.Project.MaterialAsset.PackTable(new Dictionary<int, MVoxel.Project.MaterialAsset>()));
                (_environmentBuffer, _environmentMemory) = CreateBuffer(
                    (ulong)(EnvironmentCapacity * 4 * sizeof(float)),
                    BufferUsageFlags.StorageBufferBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
                // 固定容量：光源数量变化只改参数槽，不需要重建缓冲
                (_sceneLightBuffer, _sceneLightMemory) = CreateBuffer(
                    (ulong)SceneLightBufferBytes,
                    BufferUsageFlags.StorageBufferBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
                // 探针体积缓冲恒存在，头 12 个 float 全零表示“场景里没有探针”
                (_probeVolumeBuffer, _probeVolumeMemory) = CreateBuffer(
                    InitialProbeVolumeBytes,
                    BufferUsageFlags.StorageBufferBit,
                    MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
                _probeVolumeCapacity = InitialProbeVolumeBytes;
                ZeroProbeVolumeHeader();
            }

            EnsureSunDepthBuffer(16);
            _computePipelineLayout = CreateComputePipelineLayout();
            if (!_editingView) _postCreation = Task.Run(() => CreateComputePipeline(false, post: true));
            var pathMode = _variant == _path;
            _variant.ComputePipelineCreation = Task.Run(() => CreateComputePipeline(pathMode));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private readonly bool _editingView;

    // 在生成 SPIR-V 前固定模式，消除不可能执行的反弹和后处理分支。
    private static uint[] CompileViewportShader(bool editing, bool pathMode, bool hardware, bool legacy = false, bool package = false)
    {
        var source = hardware ? HardwareSceneComputeShader : SceneComputeShader;
        string path = pathMode ? "1.0" : "0.0";
        string preview = editing ? "1.0" : "0.0";
        source = source.Replace("values[P_SCENE_PREVIEW]", preview).Replace("values[115]", preview)
            .Replace("values[P_MODE_PATH]", path).Replace("values[86]", path);
        if (!editing)
            source = source.Replace("#version 450", "#version 450\n#define SAMPLE_ONLY 1")
                           .Replace("#version 460", "#version 460\n#define SAMPLE_ONLY 1")
                           // 笔划区域和拖动 TLAS 实例只绑定到编辑视口。渲染/导出固定为零，
                           // 使每处内联的最近交点查询都能剔除区域 BVH 和第二份实例变换。
                           .Replace("values[P_EDIT_REGION_ACTIVE]", "0.0")
                           .Replace("values[P_DRAG_INSTANCE_ACTIVE]", "0.0")
                           .Replace("values[63]", "0.0");
        var name = editing ? "MVoxel.Edit" : pathMode ? "MVoxel.Path" : "MVoxel.Realtime";
        return VulkanShaderCompiler.Compile(source, ShaderKind.ComputeShader, name + (hardware ? ".rt.comp" : ".comp"),
            rayTracing: hardware, vulkan11: legacy, package: package);
    }

    // 显示通道不做光线求交，实时与路径追踪、软件与硬件后端只需一份。
    private static uint[] CompilePostShader(bool package = false) =>
        VulkanShaderCompiler.Compile(SceneComputeShader.Replace("#version 450", "#version 450\n#define POST_ONLY 1"),
            ShaderKind.ComputeShader, "MVoxel.Post.comp", package: package);

    internal static void PackageShaders()
    {
        CompilePostShader(package: true);
        foreach (var (editing, pathMode) in new[] { (true, false), (false, false), (false, true) })
        {
            CompileViewportShader(editing, pathMode, false, package: true);
            foreach (var legacy in new[] { false, true })
                CompileViewportShader(editing, pathMode, true, legacy, package: true);
        }
    }

    private Pipeline CreateComputePipeline(bool pathMode, bool post = false)
    {
        lock (_context!.VoxelBuildGate(_editingView, pathMode, hardware: false, post: post))
            return BuildComputePipeline(pathMode, post);
    }

    private Pipeline BuildComputePipeline(bool pathMode, bool post = false)
    {
        var pipelineWatch = Stopwatch.StartNew();
        var words = post ? CompilePostShader() : CompileViewportShader(_editingView, pathMode, false);
        MVoxelLog.Info("体素 Compute 管线阶段：开始创建 ShaderModule");
        var shaderModule = CreateShaderModule(words);
        nint entryPoint = SilkMarshal.StringToPtr("main");
        try
        {
            PipelineShaderStageCreateInfo stage = new()
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.ComputeBit,
                Module = shaderModule,
                PName = (byte*)entryPoint
            };
            ComputePipelineCreateInfo createInfo = new()
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = stage,
                Layout = _computePipelineLayout,
                BasePipelineIndex = -1,
                Flags = _context?.IsRadeonVII == true ? (PipelineCreateFlags)1 : 0
            };
            bool disableOptimization = createInfo.Flags != 0;
            var nativeWatch = Stopwatch.StartNew();
            MVoxelLog.Info($"体素 Compute 管线阶段：开始调用 vkCreateComputePipelines（DisableOptimizationBit={disableOptimization}）");
            var pipelineResult = _api!.CreateComputePipelines(_device, _context?.PipelineCacheHandle ?? default, 1, in createInfo, null, out var pipeline);
            MVoxelLog.Info($"体素 Compute 管线阶段：vkCreateComputePipelines 返回 {pipelineResult}，native 耗时 {nativeWatch.Elapsed.TotalMilliseconds:0.0} ms");
            Check(pipelineResult, UiText.Get("创建 Vulkan 体素 Compute 管线"));
            pipelineWatch.Stop();
            MVoxelLog.Info($"体素 Compute 管线创建完成（后处理={post}，编辑={_editingView}，光追={pathMode}）：{pipelineWatch.Elapsed.TotalMilliseconds:0.0} ms");
            _context?.QueuePipelineCacheSave();
            return pipeline;
        }
        finally
        {
            SilkMarshal.Free(entryPoint);
            _api!.DestroyShaderModule(_device, shaderModule, null);
        }
    }

    /// <summary>
    /// 创建 Ray Query 阴影加速使用 Compute 管线变体
    /// </summary>
    /// <remarks>
    /// 和软件管线共用同一份着色器源码与管线布局，只在编译期打开 P_HW_RT，
    /// 让 TraceShadow 改走 rayQueryEXT；其余着色、后处理与 A/B/C 阴影方案完全一致
    /// </remarks>
    internal void QueueHardwarePipeline()
    {
        if (!HardwareRayTracingPreferred || _context?.IsDeviceLost != false) return;
        if (_variant.HardwareShadowPipeline.Handle != 0 || _variant.HardwareShadowPipelineFailed) return;
        if (_context?.SupportsHardwareRayQuery != true || _computePipelineLayout.Handle == 0 || _api is null) return;
        var pathMode = _variant == _path;
        _variant.HardwarePipelineCreation ??= Task.Run(() => CreateHardwareShadowPipeline(pathMode));
    }

    private void EnsureHardwareShadowPipeline()
    {
        CompleteHardwarePipelineCreation();
        QueueHardwarePipeline();
    }

    private void CompleteHardwarePipelineCreation(bool wait = false)
    {
        var task = _variant.HardwarePipelineCreation;
        if (task is null || (!wait && !task.IsCompleted)) return;
        _variant.HardwarePipelineCreation = null;
        try
        {
            _variant.HardwareShadowPipeline = task.GetAwaiter().GetResult();
            MVoxelLog.Info("硬件光追加速结构已就绪，视口求交改由 ray query（场景窗口不渲染阴影）");
        }
        catch (Exception exception)
        {
            if (_context?.IsDeviceLost == true || exception.ToString().Contains("ErrorDeviceLost", StringComparison.OrdinalIgnoreCase))
            {
                _context?.MarkDeviceLost();
                if (!wait) throw;
            }
            _variant.HardwareShadowPipelineFailed = true;
            _variant.HardwareShadowFailure = exception.Message;
            _variant.HardwareShadowPipeline = default;
            MVoxelLog.Warn($"硬件光追阴影管线创建失败，保持 Compute 路径：{exception.Message}");
        }
    }

    private Pipeline CreateHardwareShadowPipeline(bool pathMode)
    {
        lock (_context!.VoxelBuildGate(_editingView, pathMode, hardware: true))
            return BuildHardwareShadowPipeline(pathMode);
    }

    private Pipeline BuildHardwareShadowPipeline(bool pathMode)
    {
        var pipelineWatch = Stopwatch.StartNew();
        var words = CompileViewportShader(_editingView, pathMode, true, _context!.HardwareShadersTargetVulkan11);
        var shaderModule = CreateShaderModule(words);
        nint entryPoint = SilkMarshal.StringToPtr("main");
        try
        {
            PipelineShaderStageCreateInfo stage = new()
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.ComputeBit,
                Module = shaderModule,
                PName = (byte*)entryPoint
            };
            ComputePipelineCreateInfo createInfo = new()
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = stage,
                Layout = _computePipelineLayout,
                BasePipelineIndex = -1,
                Flags = 0
            };
            var nativeWatch = Stopwatch.StartNew();
            Check(_api!.CreateComputePipelines(_device, _context?.PipelineCacheHandle ?? default, 1, in createInfo, null, out var pipeline),
                UiText.Get("创建 Ray Query 阴影加速管线"));
            pipelineWatch.Stop();
            MVoxelLog.Info($"Ray Query 阴影加速管线创建完成（编辑={_editingView}，光追={pathMode}）：{pipelineWatch.Elapsed.TotalMilliseconds:0.0} ms，驱动 {nativeWatch.Elapsed.TotalMilliseconds:0.0} ms，SPIR-V {words.Length * 4} 字节");
            _context?.QueuePipelineCacheSave();
            return pipeline;
        }
        finally
        {
            SilkMarshal.Free(entryPoint);
            _api!.DestroyShaderModule(_device, shaderModule, null);
        }
    }

    /// <summary>检查当前 Vulkan 设备的存储图像格式能力，不按显卡厂商推断支持情况。</summary>
    private void ValidateComputeImageFormats()
    {
        if (_context is null || _api is null) return;
        PhysicalDeviceProperties deviceProperties = default;
        _api.GetPhysicalDeviceProperties(_context.PhysicalDevice, &deviceProperties);
        // binding 0、1、5、6、7、9、10、14 共 8 个存储缓冲，光追设备再加 15（加速结构
        // 同序体素快照）；3 为 uniform 缓冲，2、4、8、11、12 共 5 个存储图。
        // 低于限制时提前给出明确错误并交由上层回退，不能创建无效布局。
        uint resourceCount = _context.SupportsHardwareRayQuery ? 16U : 14U;
        uint requiredStorageBuffers = _context.SupportsHardwareRayQuery ? 9U : 8U;
        var limits = deviceProperties.Limits;
        if (limits.MaxPerStageDescriptorStorageBuffers < requiredStorageBuffers ||
            limits.MaxDescriptorSetStorageBuffers < requiredStorageBuffers ||
            limits.MaxPerStageDescriptorUniformBuffers < 1 || limits.MaxDescriptorSetUniformBuffers < 1 ||
            limits.MaxUniformBufferRange < VoxelRenderParameters.SlotCount * 4 * sizeof(float) ||
            limits.MaxPerStageDescriptorStorageImages < 5 || limits.MaxDescriptorSetStorageImages < 5 ||
            limits.MaxPerStageResources < resourceCount)
            throw new InvalidOperationException(UiText.Format($"Vulkan 设备 {_context.DeviceName} 的 Compute 描述符上限不足：需要 {requiredStorageBuffers} 个存储缓冲、1 个 uniform 缓冲、5 个存储图和 {resourceCount} 个阶段资源；当前缓冲 {limits.MaxPerStageDescriptorStorageBuffers}/{limits.MaxDescriptorSetStorageBuffers}，存储图 {limits.MaxPerStageDescriptorStorageImages}/{limits.MaxDescriptorSetStorageImages}，阶段资源 {limits.MaxPerStageResources}"));
        foreach (var (format, required) in new[]
        {
            (Format.R8G8B8A8Unorm, FormatFeatureFlags.StorageImageBit | FormatFeatureFlags.SampledImageBit),
            (Format.R16G16B16A16Sfloat, FormatFeatureFlags.StorageImageBit),
            (Format.R16G16B16A16Sfloat, FormatFeatureFlags.StorageImageBit | FormatFeatureFlags.SampledImageBit),
            (Format.R32G32B32A32Sfloat, FormatFeatureFlags.StorageImageBit),
        })
        {
            _api.GetPhysicalDeviceFormatProperties(_context.PhysicalDevice, format, out var properties);
            if ((properties.OptimalTilingFeatures & required) != required)
                throw new InvalidOperationException(UiText.Format($"Vulkan 设备 {_context.DeviceName} 不支持所需图像格式 {format}（需要 {required}）"));
        }
    }

    /// <summary>
    /// 设置或结束笔划编辑区域
    /// </summary>
    /// <param name="active">笔划是否仍在进行</param>
    /// <param name="minimum">区域内最小格坐标（含）</param>
    /// <param name="maximum">区域内最大格坐标（含）</param>
    /// <remarks>
    /// 笔划进行中保留笔划开始时的加速结构，区域内改由当前工作集的软件 BVH 求交，
    /// 因此每次提交都不必重建 40ms 以上的 BLAS；笔划结束时立即请求一次重建，
    /// 让主射线尽快回到整帧硬件求交
    /// </remarks>
    internal void SetEditRegion(bool active, VoxelCoord64 minimum, VoxelCoord64 maximum)
    {
        if (!active)
        {
            if (_editRegionActive) _shadowRebuildRequested = true;
            _editRegionActive = false;
            _editRegionAnchored = false;
            return;
        }

        if (!_editRegionActive || !_editRegionAnchored)
        {
            // 区域建立（或笔划中途加速结构追上来）时，加速结构必须已追平当时的工作集；
            // 否则区域外还留着尚未反映到加速结构的旧改动，只能沿用原来的软件回退。
            // 中途追平时重建用的是含当前笔划的工作集，此后只剩区域内新增的格子
            _editRegionAnchored = _shadowAccelerationBuiltVersion == SyncCompletedCount &&
                CanUseEditRegionAcceleration();
        }

        _editRegionActive = true;
        _editRegionMinimum = minimum;
        _editRegionMaximum = maximum;
    }

    /// <summary>
    /// 上传编辑区域内的当前体素。笔划期间工作集与加速结构保持不动，
    /// 区域求交改读这份小缓冲，每笔只传几十到几百格
    /// </summary>
    /// <param name="cells">区域内的体素，坐标相对工作集原点</param>
    internal void SetEditRegionCells(IReadOnlyList<VoxelGpuCell>? cells)
    {
        var count = cells?.Count ?? 0;
        if (_context is null || _api is null || _context.IsDeviceLost) return;
        if (count == 0)
        {
            _regionCellCount = 0;
            return;
        }

        var required = checked((ulong)count * PackedCellSize);
        var created = EnsureRegionCellBuffer(required);
        var bytes = new byte[count * PackedCellSize];
        // 区域内的格子都属于当前编辑目标，标记位直接写描边，笔划期间新方块也会带棱线
        var outlinedMark = 1u;
        for (var index = 0; index < count; index++)
        {
            PackCellInto(bytes, index * PackedCellSize, cells![index]);
            MemoryMarshal.Write(bytes.AsSpan(index * PackedCellSize + 40, 4), in outlinedMark);
        }

        // 直接写持久映射的主机可见内存：笔划每帧都要更新，走命令提交会把帧率拖到个位数
        unsafe
        {
            if (_regionCellMapped is not null)
            {
                fixed (byte* source = bytes)
                {
                    System.Buffer.MemoryCopy(source, _regionCellMapped, (long)_regionCellCapacity, bytes.Length);
                }
            }
        }

        if (created) UpdateComputeDescriptors();
        if (_regionCellCount != count)
        {
            var first = cells![0];
            MVoxelLog.Info($"笔划区域体素：{count} 格，首格 ({first.X},{first.Y},{first.Z})，" +
                UiText.Format($"区域 {_editRegionMinimum}..{_editRegionMaximum}"));
        }

        _regionCellCount = count;
        // 区域内容变了必须重渲染：参数比较若判定无变化会整帧跳过，画面就会停在旧几何上
        _lastParameters = null;
        if (created) UpdateComputeDescriptors();
    }

    /// <summary>
    /// 冻结工作集同步：笔划进行中内容版本每帧都在变，冻结后不再重建整份工作集与 BVH，
    /// 区域内的新几何改由 <see cref="SetEditRegionCells"/> 提供
    /// </summary>
    /// <param name="frozen">是否冻结</param>
    internal void SetEditRegionFrozen(bool frozen) => _editRegionFrozen = frozen;

    /// <summary>
    /// 确认编辑区域体素缓冲容量，不足时重建
    /// </summary>
    /// <param name="required">需要的字节数</param>
    /// <returns>是否新建了缓冲</returns>
    private bool EnsureRegionCellBuffer(ulong required)
    {
        var api = _api!;
        if (_regionCellBuffer.Handle != 0 && _regionCellCapacity >= required) return false;
        WaitForComputeIdle();
        if (_regionCellBuffer.Handle != 0)
        {
            unsafe
            {
                if (_regionCellMapped is not null)
                {
                    api.UnmapMemory(_device, _regionCellMemory);
                    _regionCellMapped = null;
                }
            }

            api.DestroyBuffer(_device, _regionCellBuffer, null);
            api.FreeMemory(_device, _regionCellMemory, null);
            _regionCellBuffer = default;
            _regionCellMemory = default;
        }

        var capacity = NextCapacity(required);
        // 主机可见且一致性内存：笔划期间直接 memcpy，不需要上传命令与 GPU 等待
        (_regionCellBuffer, _regionCellMemory) = CreateBuffer(capacity,
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        _regionCellCapacity = capacity;
        unsafe
        {
            void* mapped = null;
            Check(api.MapMemory(_device, _regionCellMemory, 0, capacity, 0, &mapped), UiText.Get("映射笔划区域体素缓冲"));
            _regionCellMapped = (byte*)mapped;
        }

        return true;
    }

    /// <summary>
    /// 加速结构是否足以配合编辑区域使用：必须来自同一个工作集原点，
    /// 且当前不是砖驻留路径（砖池索引与加速结构不一致）
    /// </summary>
    private bool CanUseEditRegionAcceleration() =>        !_usingBrickPath && _worksetMaximumCells == 0 &&
        _shadowAcceleration is { HasAccelerationStructure: true, AccelerationCellCount: > 0 } &&
        _shadowAccelerationOriginValid;

    /// <summary>
    /// 决定本帧是否绑定 ray query 求交管线，并在工作集稳定后建立加速结构
    /// </summary>
    /// <remarks>
    /// 加速结构要整份重建，不能在每次笔刷提交时都做：只有工作集版本停下
    /// 约 320 毫秒才动手，连续编辑期间主射线继续用 Compute 的软件 BVH，
    /// 因此默认开启不会把编辑手感拖慢。工作集超过硬件上限时同样自动回退。
    /// 场景窗口不渲染阴影，但主射线仍优先走 ray query，AMD 与 NVIDIA 共用同一判定
    /// </remarks>
    private void UpdateShadowAcceleration(RenderSettings settings)
    {
        _hardwareShadowsActive = false;
        _hardwareShadowGeometryCurrent = false;
        _hardwareShadowCellCount = 0;
        _lastComputeIdleWaitMs = 0;
        _lastShadowAccelerationBuildMs = 0;
        // 场景窗口按设计不渲染任何阴影（着色器里由 P_SCENE_PREVIEW 拦掉全部阴影查询），
        // 但主射线求交仍然优先用 ray query：能开硬件光追就开，AMD 与 NVIDIA 走同一判定
        _hardwareAccelerationDisabledByUser = settings.ForceComputePath ||
            (!settings.HardwareRayTracingAuto && !settings.UseHardwareRayTracing);
        if (_hardwareAccelerationDisabledByUser)
        {
            SetRayFallback(settings.ForceComputePath ? UiText.Get("用户强制Compute路径") : UiText.Get("用户关闭硬件光追"));
            return;
        }
        // 渲染视图本轮已回退软件求交时，不能因为设置仍允许硬件就再次启用加速结构
        if (!HardwareRayTracingPreferred)
        {
            SetRayFallback(UiText.Get("本会话已回退软件求交"));
            return;
        }
        if (_context is null)
        {
            SetRayFallback(UiText.Get("渲染设备不可用"));
            return;
        }
        if (!_context.SupportsHardwareRayQuery)
        {
            SetRayFallback(UiText.Get("设备不支持 Ray Query"));
            return;
        }
        // 砖驻留与可见区块池包含预留槽或空洞，其索引必须与 GPU 池一致。
        var hardwareCellCount = _brickPool?.Cells.Length ?? _brickResidency?.Cells.Length ?? _sceneOrderedCells.Count;
        // 拖动实例路径允许静态世界为空（场景只有一个被拖对象时静态工作集没有体素）
        var dragCells = _dragPreviewActive && _dragPreviewCells.Count > 0 ? _dragPreviewCells : null;
        if (_usingBrickPath)
        {
            SetRayFallback(UiText.Get("砖驻留索引与加速结构不通用"));
            return;
        }
        if (hardwareCellCount == 0 && dragCells is null)
        {
            SetRayFallback(UiText.Get("工作集为空"));
            return;
        }
        if (hardwareCellCount > VulkanHardwareRayTracingPipeline.MaxHardwareRayTracingVoxels)
        {
            SetRayFallback(UiText.Format($"格数 {hardwareCellCount:N0} 超过硬件上限 ") +
                $"{VulkanHardwareRayTracingPipeline.MaxHardwareRayTracingVoxels:N0}");
            return;
        }

        // 不同世界/LOD 可以有相同 ContentVersion；以工作集重建序号区分实际几何。
        var version = SyncCompletedCount;
        var now = Environment.TickCount64;
        if (_shadowAccelerationSeenVersion != version)
        {
            _shadowAccelerationSeenVersion = version;
            _shadowAccelerationSeenAtMs = now;
        }

        // 显存压力可能只是暂时的；保持软件渲染期间定期重试，设备容量等固定失败则不重试。
        if (_shadowAccelerationBuiltVersion == version && !_shadowAccelerationBuildValid &&
            _shadowAccelerationRetryAtMs != 0 && now >= _shadowAccelerationRetryAtMs)
        {
            _shadowAccelerationBuiltVersion = -1;
            _shadowAccelerationRetryAtMs = 0;
        }
        // 拖动实例的几何在拖动开始时就建好，之后每个跨格位移都不需要重建 BLAS；
        // 只有静态版本或拖动对象内容变化时才重新构建一次
        // 该版本已经构建失败且未到退避时间时，拖动实例缺失不能绕过失败判定逐帧重建 BLAS
        var accelerationBuildFailedForVersion =
            _shadowAccelerationBuiltVersion == version && !_shadowAccelerationBuildValid;
        var dragNeedsRebuild = dragCells is not null && !accelerationBuildFailedForVersion &&
            (_shadowAccelerationBuiltVersion != version ||
             _dragPreviewAccelerationVersion != _dragPreviewGeometryVersion ||
             _shadowAcceleration?.HasDragAcceleration != true);
        if (_shadowAccelerationBuiltVersion != version || dragNeedsRebuild)
        {
            // 笔划进行中：加速结构有意停留在笔划开始时的版本，差异全部落在编辑区域内，
            // 由区域软件求交补齐。这里不能重建 BLAS，否则每 120ms 一次的提交都要付 40ms 以上
            if (_editRegionActive && _editRegionAnchored && CanUseEditRegionAcceleration())
            {
                EnsureHardwareShadowPipeline();
                if (_variant.HardwareShadowPipeline.Handle != 0)
                {
                    _hardwareShadowsActive = true;
                    _hardwareShadowCellCount = _shadowAcceleration!.AccelerationCellCount;
                    return;
                }
            }

            // 工作集还在连续变化：沿用上一份加速结构与同序体素快照。
            // 阴影只延迟到下一次重建，但不再整帧退回软件 BVH，AMD 上编辑期间也不会掉到秒级。
            // 若上一次重建足够便宜，即使一直在拖拽也按固定间隔强制刷新一次，
            // 避免长笔触把阴影拖成整笔之前的几何；笔划结束时无条件立即重建一次
            // 拖动实例在拖动开始时立即重建一次，不等工作集稳定窗口
            var forcedRefresh = dragCells is not null || _shadowRebuildRequested ||
                _shadowAccelerationLastBuildAtMs > 0 &&
                now - _shadowAccelerationLastBuildAtMs >= ContinuousEditRebuildIntervalMs &&
                _shadowAccelerationLastCostMs <= ContinuousEditRebuildBudgetMs;
            // 只有连续笔划才等稳定窗口：笔划期间每 120ms 就会提交一次，重建会把编辑手感拖慢。
            // 普通编辑（移动对象、改参数、撤销）必须立即重建，主射线才能一直走硬件；
            // 否则 AMD 上这 320ms 里每一帧都要退回软件 BVH，单帧会掉到秒级
            if (_editRegionActive && now - _shadowAccelerationSeenAtMs < ShadowAccelerationStableMs &&
                !forcedRefresh)
            {
                SetRayFallback(UiText.Format($"笔划编辑中加速结构滞后 {now - _shadowAccelerationSeenAtMs}ms，区域内软件补交"));
                ActivateHardwareShadowSnapshot();
                return;
            }

            var idleWatch = Stopwatch.StartNew();
            WaitForComputeIdle();
            _lastComputeIdleWaitMs = idleWatch.Elapsed.TotalMilliseconds;
            _shadowAccelerationBuildValid = false;
            _shadowAccelerationRetryAtMs = 0;
            if (!_variant.HardwareShadowPipelineFailed) _variant.HardwareShadowFailure = null;
            var buildWatch = Stopwatch.StartNew();
            try
            {
                _shadowAcceleration ??= new VulkanHardwareRayTracingPipeline(_context, _imguiRenderer);
            }
            catch (Exception exception) when (!_context.IsDeviceLost &&
                !exception.ToString().Contains("ErrorDeviceLost", StringComparison.OrdinalIgnoreCase))
            {
                _shadowAccelerationBuiltVersion = version;
                _variant.HardwareShadowFailure = exception.Message;
                if (IsTransientHardwareMemoryFailure(exception.ToString()))
                    _shadowAccelerationRetryAtMs = now + 5000;
                MVoxelLog.Warn($"初始化硬件阴影失败，回退软件 BVH：{exception.Message}");
                return;
            }
            // 空槽在增量编辑后可能保留旧数据：快照清除空槽，同时保留所有有效格的索引。
            IReadOnlyList<VoxelGpuCell> hardwareCells;
            try
            {
                hardwareCells = _brickPool is { } pool
                    ? pool.CreateHardwareCellSnapshot()
                    : _brickResidency is { } residency
                        ? residency.CreateHardwareCellSnapshot()
                        : _sceneOrderedCells;
            }
            catch (OutOfMemoryException exception)
            {
                _shadowAccelerationBuiltVersion = version;
                _shadowAccelerationRetryAtMs = now + 5000;
                _variant.HardwareShadowFailure = UiText.Get("硬件求交工作集快照内存不足，暂用软件 BVH");
                MVoxelLog.Warn($"{_variant.HardwareShadowFailure}：{exception.Message}");
                return;
            }
            // 拖动实例把对象快照、局部原点、累计平移一起交给加速结构；
            // 之后同一拖动的后续帧不会走到这里，只更新 TLAS 实例变换
            // 加速结构必须用当前工作集原点：砖路径不会更新 _sceneOrderedOrigin，
            // 用旧原点配当前相对格坐标会让整个模型偏移到旧位置
            var worksetOrigin = _workset.Origin;
            var built = _shadowAcceleration.EnsureShadowAcceleration(hardwareCells, version, dragCells,
                _dragPreviewOrigin, _dragPreviewOffset,
                dragCells is not null ? _dragPreviewGeometryVersion : -1, worksetOrigin,
                _dragPreviewRotation, _dragPreviewPivot);
            _lastShadowAccelerationBuildMs = buildWatch.Elapsed.TotalMilliseconds;
            if (!built)
            {
                // 记住失败版本避免逐帧重建；临时内存不足会延迟重试。
                _shadowAccelerationBuiltVersion = version;
                if (IsTransientHardwareMemoryFailure(_shadowAcceleration.LastError))
                    _shadowAccelerationRetryAtMs = now + 5000;
                if (!_shadowAccelerationUnsupportedLogged)
                {
                    _shadowAccelerationUnsupportedLogged = true;
                    MVoxelLog.Warn($"硬件阴影加速不可用：{_shadowAcceleration.LastError ?? "未知原因"}");
                }
                return;
            }
            _shadowAccelerationBuiltVersion = version;
            _shadowAccelerationBuildValid = true;
            _shadowAccelerationLastBuildAtMs = now;
            _shadowAccelerationLastCostMs = _lastShadowAccelerationBuildMs;
            // 加速结构用的是本次工作集的相对坐标，区域回退必须保持同一个原点
            _shadowAccelerationOrigin = worksetOrigin;
            _shadowAccelerationOriginValid = true;
            // 快照与加速结构同序，逐格标记需要按这份列表补写；
            // 体素缓冲里的标记先前已经上传过时只补写新快照，避免每次都整份重打包和重传体素
            _shadowAccelerationCells = hardwareCells;
            if (_cellFlagsAllZero) _sceneSelectionDirty = true;
            else PatchAccelerationCellMarks();
            // 本次重建已经追平工作集，笔划结束时挂起的重建请求到此完成
            _shadowRebuildRequested = false;
            if (!_variant.HardwareShadowPipelineFailed) _variant.HardwareShadowFailure = null;
            // 加速结构句柄变了，binding 13 必须重写
            UpdateComputeDescriptors();
            _dragPreviewAccelerationVersion = dragCells is not null ? _dragPreviewGeometryVersion : -1;
        }

        if (!_shadowAccelerationBuildValid || _context.IsDeviceLost) return;
        EnsureHardwareShadowPipeline();
        if (_variant.HardwareShadowPipeline.Handle == 0 || _shadowAcceleration?.HasAccelerationStructure != true) return;
        if (dragCells is not null)
        {
            // 同一拖动内只有实例变换变化：这一步约 2ms，替换掉每次跨格重建整份 BLAS
            if (!_shadowAcceleration.UpdateDragInstance(_dragPreviewOffset, _dragPreviewRotation,
                    _dragPreviewPivot))
            {
                _dragPreviewAccelerationCurrent = false;
                return;
            }

            _dragPreviewAccelerationCurrent = true;
        }
        else if (_dragPreviewAccelerationCurrent)
        {
            // 拖动结束但静态版本恰好未变：只隐藏实例 1，不重建静态 BLAS
            _shadowAcceleration.EnsureShadowAcceleration(_shadowAccelerationCells ?? _sceneOrderedCells,
                version, null, default, default, -1, _workset.Origin);
            _dragPreviewAccelerationCurrent = false;
        }

        _hardwareShadowsActive = true;
        _hardwareShadowGeometryCurrent = true;
        _hardwareShadowCellCount = _shadowAcceleration.AccelerationCellCount;
        SetRayHardwareActive();
        _shadowSnapshotSource = _lastSyncSource;
        _shadowSnapshotLodSignature = _worksetLodSignature;
    }

    /// <summary>
    /// 加速结构还没跟上当前工作集时，仍用上一份加速结构与同序快照做阴影
    /// </summary>
    /// <remarks>
    /// 阴影读的是快照里的半透明标记，因此图元索引不会和新工作集错位；
    /// 主射线由 <see cref="VoxelRenderParameters.HardwareShadowCurrent"/> 判定退回软件 BVH，
    /// 保证刚画上去的方块立即可见。重建会在工作集稳定后照原节奏进行。
    /// 只有同一个世界与同一个 LOD 的连续编辑才沿用快照，切换场景/模型/视图时仍走软件 BVH
    /// </remarks>
    private void ActivateHardwareShadowSnapshot()
    {
        if (_context is null || _context.IsDeviceLost) return;
        if (!ReferenceEquals(_lastSyncSource, _shadowSnapshotSource) ||
            _worksetLodSignature != _shadowSnapshotLodSignature) return;
        if (_shadowAcceleration is not { } acceleration) return;
        if (!acceleration.HasAccelerationStructure ||
            acceleration.AccelerationCellBuffer.Handle == 0 ||
            acceleration.AccelerationCellCount <= 0) return;
        EnsureHardwareShadowPipeline();
        if (_variant.HardwareShadowPipeline.Handle == 0) return;
        _hardwareShadowsActive = true;
        _hardwareShadowCellCount = acceleration.AccelerationCellCount;
    }

    private static bool IsTransientHardwareMemoryFailure(string? error) => error is not null &&
        (error.Contains("ErrorOutOfDeviceMemory", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("ErrorOutOfHostMemory", StringComparison.OrdinalIgnoreCase) ||
         error.Contains("OutOfMemoryException", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 执行一次体素 Compute 绘制并准备 ImGui 采样图像
    /// </summary>
    /// <param name="settings">当前渲染设置</param>
    /// <param name="frameState">相机与工作集状态</param>
    /// <param name="widthPixels">输出宽度</param>
    /// <param name="heightPixels">输出高度</param>
    /// <returns>是否成功完成计算绘制</returns>
    private bool DispatchCompute(RenderSettings settings, in VoxelRenderParameters.FrameState frameState,
        int widthPixels, int heightPixels, bool pathMode, int displayInterval = 1)
    {
        LastDispatchCount = 0;
        LastWorkgroupCount = 0;
        _dispatchFrameSequence++;
        if (!IsAvailable || _context is null || _api is not { } api || widthPixels <= 0 || heightPixels <= 0)
        {
            return false;
        }

        if (!EnsureOutputImage((uint)widthPixels, (uint)heightPixels)) return true;
        UpdateShadowAcceleration(settings);
        bool backendChanged = _lastHardwareBackend.HasValue && _lastHardwareBackend.Value != _hardwareShadowsActive;
        _lastHardwareBackend = _hardwareShadowsActive;
        if (backendChanged)
        {
            _amdBatchLimit = PathStripsPerFrame;
            _amdTimingCount = 0;
            _amdSampleNs = 0;
            _timedBatchSamples = 0;
            // 软硬求交的边界精度可能不同，不能将两种结果混入同一渐进帧。
            ResetAccumulation();
            _sunDepthKey = null;
            _sunReconstructionKey = null;
        }
        var parameters = BuildParameters(settings, frameState);
        if (backendChanged)
        {
            // FrameState 在进入管线前生成，此时其旧样本计数已经失效。
            parameters[VoxelRenderParameters.Frame] = 0F;
            parameters[VoxelRenderParameters.Accumulated] = 0F;
        }
        PrepareSunDepthMap(settings, parameters);
        // B/C 可能从资源回退恢复，或反向进入回退；路径采样不能混合两种估计器。
        if (pathMode && _lastParameters is not null &&
            _lastParameters[VoxelRenderParameters.SunShadowMethod] == parameters[VoxelRenderParameters.SunShadowMethod] &&
            (_lastParameters[VoxelRenderParameters.SunReconstructionAvailable] != parameters[VoxelRenderParameters.SunReconstructionAvailable] ||
             (_lastParameters[VoxelRenderParameters.SunMapRadius] > 0F) != (parameters[VoxelRenderParameters.SunMapRadius] > 0F)))
        {
            ResetAccumulation();
            parameters[VoxelRenderParameters.Frame] = 0F;
            parameters[VoxelRenderParameters.Accumulated] = 0F;
        }
        bool selectionActive = !pathMode && frameState.ScenePreview && _sceneSelectionActive;
        parameters[VoxelRenderParameters.Reserved2] = selectionActive ? 1F : 0F;
        // 时间混合权重为零时历史读写对画面没有任何影响，整段历史机制都可以跳过：
        // 不再每帧全图清零、不再交换读写角色，也不再每帧重写描述符
        bool historyUsed = !pathMode && parameters[VoxelRenderParameters.RealtimeTemporalWeight] > 0F;
        LastRealtimeHistoryUsed = historyUsed;
        bool historyCleared = false;
        if (!pathMode)
        {
            if (!historyUsed)
            {
                // 历史长期未使用，下次真正启用前必须先清零，避免读到过期内容
                _realtimeHistoryInvalid = true;
            }
            else
            {
                var realtimeSignature = ComputeRealtimeHistorySignature(parameters, widthPixels, heightPixels, _workset.SourceVersion);
                if (_realtimeHistorySignature != realtimeSignature)
                {
                    _realtimeHistorySignature = realtimeSignature;
                    _realtimeHistoryInvalid = true;
                }

                if (_realtimeHistoryInvalid)
                {
                    ClearRealtimeHistory();
                    historyCleared = true;
                }
            }

            // 参数不变时继续重绘的帧数：确定性方案只需两帧稳定描述符与历史图；
            // 渐进太阳阴影则要跑满用户设定的累积帧数，静止后才能收敛半影
            var convergeBudget = RealtimeConvergeFrameBudget;
            if (!frameState.ScenePreview && settings.SunEnabled &&
                settings.SunShadowMethod == SunShadowMethod.Progressive && settings.ShadowSoftness > 0.0001F)
            {
                convergeBudget = Math.Max(convergeBudget, settings.SunAccumulationFrames);
            }

            if (!historyCleared && ParametersEqualForDisplay(parameters) &&
                _realtimeConvergedFrames >= convergeBudget)
            {
                return true;
            }

            if (!historyCleared && ParametersEqualForDisplay(parameters)) _realtimeConvergedFrames++;
            else _realtimeConvergedFrames = 0;
            // 已累积帧数（不含本帧），着色器按 1/(n+1) 混合上一帧结果
            parameters[VoxelRenderParameters.SunRealtimeFrames] = _realtimeConvergedFrames;

            if (historyUsed && !historyCleared)
            {
                // 描述符由整个环形队列共享，交换历史读写角色前必须确认没有命令缓冲仍在引用
                RealtimeHistorySwapWaitCount++;
                WaitForComputeIdle();
                _realtimeHistoryReadIsA = !_realtimeHistoryReadIsA;
                RealtimeHistorySwapCount++;
                UpdateComputeDescriptors();
            }
        }

        // 实时模式整帧一次调度；路径追踪按像素样本预算切成横条跨帧推进
        bool realtimePost = !pathMode && !frameState.ShowOutlines;
        bool bloomActive = settings.BloomEnabled && settings.BloomIntensity > 0F &&
                           (pathMode || realtimePost);
        // 渲染窗口的非光追通道恒走收尾通道：采样阶段只写线性 HDR 与导引图，
        // 降噪、泛光与色调映射都在收尾通道完成，对应 Render 视图的出片顺序
        bool realtimeFinish = !pathMode && !frameState.ScenePreview;
        bool roundComplete = true;
        bool logFirstAmdDispatch = _context.IsAmdDevice && !_loggedFirstAmdDispatch;
        var firstDispatchWatch = logFirstAmdDispatch ? Stopwatch.StartNew() : null;
        if (logFirstAmdDispatch) MVoxelLog.Info("AMD 首次 DispatchCompute 开始");
        if (!pathMode)
        {
            DiagnosticDispatchFrames++;
            DispatchRealtimeFrame(api, parameters, historyUsed, bloomActive, selectionActive,
                realtimeFinish, widthPixels, heightPixels);
        }

        else
        {
            // 实时 GI 和路径追踪互斥。光追复用两张历史图保存试采样统计和量化残差。
            _realtimeHistoryInvalid = true;
            int limit = (int)parameters[VoxelRenderParameters.PathAdaptiveLimit];
            if (_adaptivePathLimit != limit && (AccumulatedSamples > 0 || _pathRoundOpen))
                ResetAccumulation();
            _adaptivePathLimit = limit;
            // 构造 FrameState 后仍可能因切换估计器、调整上限、重建图像而重置。
            parameters[VoxelRenderParameters.Accumulated] = AccumulatedSamples;
            var batch = Math.Clamp(settings.PathMaxAccumulatedSamples - AccumulatedSamples,
                1, Math.Clamp(settings.PathSamplesPerFrame, 1, 64));
            // 试采样结束时统一切轮。最小预算是 256 的一半，下一轮才允许像素停止。
            if (limit > 0 && AccumulatedSamples < 128) batch = Math.Min(batch, 128 - AccumulatedSamples);
            parameters[VoxelRenderParameters.SamplesPerFrame] = batch;
            roundComplete = DispatchPathRoundStrips(api, parameters, widthPixels, heightPixels, batch, displayInterval > 1);
        }
        if (logFirstAmdDispatch)
        {
            _loggedFirstAmdDispatch = true;
            MVoxelLog.Info($"AMD 首次 DispatchCompute 返回：{firstDispatchWatch!.Elapsed.TotalMilliseconds:0.0} ms");
        }

        // 收尾通道必须在整轮采样完成后执行。路径追踪先降噪再参与 Bloom；
        // 实时收尾通道复用同一套联合双边降噪，不依赖路径开关。
        bool denoiseActive = pathMode && settings.PathDenoising && settings.PathDenoiseStrength > 0F;
        bool fxaaActive = !pathMode && !frameState.ScenePreview && settings.RealtimeAntiAliasingPattern == 2 && settings.FxaaStrength > 0F;
        var finishPassDispatched = false;
        // 批量出图只在完整轮更新预览，末轮始终完成全部后处理。普通视口每轮刷新。
        var endSample = _pathRoundAccumulatedBase + _pathRoundSamplesPerPixel;
        var refresh = roundComplete && (!pathMode || displayInterval <= 1 || _pathRoundAccumulatedBase == 0 ||
            _displayRefreshPending || endSample >= settings.PathMaxAccumulatedSamples ||
            endSample / displayInterval != _pathRoundAccumulatedBase / displayInterval);
        if (refresh && (realtimeFinish || bloomActive || denoiseActive || selectionActive || fxaaActive))
        {
            void DispatchFinalPass(int modeSlot, float modeValue)
            {
                parameters[VoxelRenderParameters.TileOffsetX] = 0F;
                parameters[VoxelRenderParameters.TileOffsetY] = 0F;
                parameters[modeSlot] = modeValue;
                var slot = AcquireRingSlot();
                UploadParameters(slot, parameters);
                var commandBuffer = _ringCommands[slot];
                TransitionOutputToGeneral(commandBuffer);
                if (!pathMode) TransitionRealtimeHistoryToGeneral(commandBuffer);
                if (pathMode || bloomActive || selectionActive || fxaaActive || realtimeFinish)
                {
                    // 收尾通道读取整张中间图，等待所有分块写入。
                    TransitionAccumulationToGeneral(commandBuffer);
                    if (pathMode || selectionActive || realtimeFinish) TransitionGuideToGeneral(commandBuffer);
                }
                BindComputeTile(commandBuffer, _ringSets[slot], 0, 0, post: !_editingView);
                api.CmdDispatch(commandBuffer, ((uint)widthPixels + 7U) / 8U,
                    ((uint)heightPixels + 7U) / 8U, 1);
                LastDispatchCount++;
                LastWorkgroupCount += ((widthPixels + 7L) / 8L) * ((heightPixels + 7L) / 8L);
                TransitionOutputToShaderRead(commandBuffer);
                CommitRingSlot(slot);
                parameters[modeSlot] = 0F;
            }

            if (realtimeFinish)
            {
                DispatchFinalPass(VoxelRenderParameters.DisplayPass, 2F);
            }
            else if (selectionActive)
            {
                DispatchFinalPass(VoxelRenderParameters.Reserved2, 2F);
                parameters[VoxelRenderParameters.Reserved2] = 1F;
            }
            else if (bloomActive)
            {
                DispatchFinalPass(VoxelRenderParameters.BloomPass, 1F);
            }
            else if (denoiseActive)
            {
                DispatchFinalPass(VoxelRenderParameters.DenoisePass, 1F);
            }
            if (fxaaActive)
            {
                DispatchFinalPass(VoxelRenderParameters.FxaaPass, 1F);
                DispatchFinalPass(VoxelRenderParameters.FxaaPass, 2F);
            }

            finishPassDispatched = true;
        }

        // 路径轮完成但没有启用的收尾通道时补一次纯显示刷新：采样阶段已经不写显示图，
        // 这一轮新增的样本必须经过色调映射才能看到，否则画面会停在上一条完整轮的结果上。
        // 相机导航时每帧都会重置累积，采样轮永远完不成，必须允许用当前部分样本刷新显示，
        // 否则拖动过程中画面会完全冻结
        if (pathMode && refresh && !finishPassDispatched)
        {
            DispatchDisplayPass(api, parameters, widthPixels, heightPixels);
        }

        // 收尾通道和所有分块都已提交，结束时间戳排在队列最后
        EndGpuTiming();
        parameters[VoxelRenderParameters.TileOffsetX] = 0F;
        parameters[VoxelRenderParameters.TileOffsetY] = 0F;
        parameters[VoxelRenderParameters.DenoisePass] = 0F;
        if (pathMode && roundComplete)
        {
            // 全局进度按本轮预算推进，跨帧分块期间保持不变。自适应像素只累积一个连续前缀；
            // 以本轮开始时的计数为基准，避免中途调整上限造成计数与着色器权重错位
            AccumulatedSamples = Math.Min(settings.PathMaxAccumulatedSamples,
                _pathRoundAccumulatedBase + _pathRoundSamplesPerPixel);
            _accumulationInitialized = true;
            _clearAccumulationPending = false;
            // 本轮结束后的显示图已经带上当前后处理参数，挂起的显示刷新不再需要
            _displayRefreshPending = false;
        }

        // AMD 驱动对光线查询与管线创建的表现和 N 卡差异大，按固定间隔记录调度形状，
        // 便于对照"空场景也慢""拖动掉帧"这类问题；仅 AMD 输出，避免影响 N 卡日志
        if (_context?.IsAmdDevice == true && Environment.TickCount64 - _amdSchedulingLogMs >= 3000)
        {
            _amdSchedulingLogMs = Environment.TickCount64;
            MVoxelLog.Info(
                (pathMode ? $"AMD 采样批次：横条 {_lastBatchStrips}，自适应 {_amdAdaptive}，上限 {(_amdAdaptive ? _amdBatchLimit : PathStripsPerFrameBudget)}，像素样本均耗 {_amdSampleNs:F2} ns，计时次数 {_amdTimingCount}，" : "") +
                UiText.Format($"AMD 调度：{(pathMode ? UiText.Get("路径追踪") : UiText.Get("实时场景"))}，输出 {widthPixels}x{heightPixels}，") +
                UiText.Format($"条带高 {_pathRoundStripHeight}，条带进度 {_pathRoundNextStrip}/{_pathRoundTotalStrips}，") +
                UiText.Format($"每像素样本 {_pathRoundSamplesPerPixel}，本帧派发 {LastDispatchCount} 次，") +
                UiText.Format($"累计工作组 {LastWorkgroupCount}，求交 {(_hardwareShadowsActive ? UiText.Get("硬件 ray query") : UiText.Get("软件 BVH"))}，") +
                UiText.Format($"环形槽 {TileRingDepth}，设备 {_context.DeviceName}"));
        }

        _lastParameters = parameters;
        _oidnDisplayParameters = null;
        return true;
    }

    /// <summary>
    /// 实时模式整帧一次调度：所有像素共用同一份参数，一次提交完成
    /// </summary>
    /// <remarks>
    /// 实时着色每个像素的计算量固定，不需要像路径追踪那样按分块拆分提交
    /// 环形槽位一次只占用一个，连续多帧都能与 GPU 并行，不再出现每帧等待全部在途提交
    /// </remarks>
    private void DispatchRealtimeFrame(Vk api, float[] parameters, bool historyUsed, bool bloomActive,
        bool selectionActive, bool realtimeFinish, int widthPixels, int heightPixels)
    {
        var slot = AcquireRingSlot();
        UploadParameters(slot, parameters);
        var commandBuffer = _ringCommands[slot];
        BeginGpuTiming(commandBuffer);
        TransitionOutputToGeneral(commandBuffer);
        // 关闭时间混合时，实时渲染可借用空闲的 A/B 图保存本像素的确定性倒影。
        if (historyUsed || realtimeFinish)
            TransitionRealtimeHistoryToGeneral(commandBuffer, perPixelScratch: !historyUsed);
        // 渲染窗口实时通道恒写线性 HDR 累积图与法线/深度导引图，收尾通道才能读
        if (bloomActive || selectionActive || realtimeFinish)
        {
            TransitionAccumulationToGeneral(commandBuffer);
            if (selectionActive || realtimeFinish) TransitionGuideToGeneral(commandBuffer);
        }

        BindComputeTile(commandBuffer, _ringSets[slot], 0, 0);
        var groupX = ((uint)widthPixels + 7U) / 8U;
        var groupY = ((uint)heightPixels + 7U) / 8U;
        api.CmdDispatch(commandBuffer, groupX, groupY, 1);
        LastDispatchCount = 1;
        LastWorkgroupCount = (long)groupX * (long)groupY;
        MarkGpuSamplingEnd(commandBuffer);
        TransitionOutputToShaderRead(commandBuffer);
        CommitRingSlot(slot);
    }

    // GPU 时间戳异步返回，按实际提交的像素样本数归一化，排除降噪、显示和短尾条。
    private void UpdateAmdBatch(double ms)
    {
        if (!double.IsFinite(ms) || ms <= 0 || _timedStripSamples <= 0) return;
        double cost = ms * 1_000_000 / _timedBatchSamples;
        _amdSampleNs = _amdTimingCount++ == 0 ? cost : _amdSampleNs * .75 + cost * .25;
        double projected = _amdSampleNs * _timedStripSamples * _amdBatchLimit / 1_000_000;
        // 慢帧优先降低队列压力。连续的低耗时样本才允许逐步扩批。
        if (ms > 2 * AmdBatchTargetMs || projected > 1.25 * AmdBatchTargetMs)
            _amdBatchLimit = Math.Max(1, _amdBatchLimit / 2);
        else if (_amdTimingCount >= 2 && projected < .75 * AmdBatchTargetMs)
            _amdBatchLimit = Math.Min(AmdMaxStrips, _amdBatchLimit + 1);
    }

    /// <summary>
    /// 将本帧的相邻横条合并为一次派发，保留跨帧进度和整轮参数快照，
    /// 让界面帧在收敛过程中也能刷新；清空或换相机后的第一轮也分帧推进，
    /// 完整一轮结束后再更新显示图，避免同时出现不同轮次的横条。
    /// </summary>
    /// <param name="api">Vulkan API</param>
    /// <param name="currentParameters">本帧按当前设置构造的参数块</param>
    /// <param name="widthPixels">输出宽度</param>
    /// <param name="heightPixels">输出高度</param>
    /// <param name="samplesPerPixel">新一轮每像素样本数</param>
    /// <returns>本轮是否已经在这一帧跑完</returns>
    private bool DispatchPathRoundStrips(Vk api, float[] currentParameters,
        int widthPixels, int heightPixels, int samplesPerPixel, bool deferredDisplay)
    {
        if (!_pathRoundOpen)
        {
            // 新一轮必须从干净的累积开始：重置后残留的部分写入不能带进新参数
            if (_clearAccumulationPending)
            {
                ClearAccumulation();
                _clearAccumulationPending = false;
            }

            _pathRoundParameters = (float[])currentParameters.Clone();
            _pathRoundWidth = widthPixels;
            _pathRoundHeight = heightPixels;
            _pathRoundSamplesPerPixel = Math.Max(1, samplesPerPixel);
            _pathRoundAccumulatedBase = AccumulatedSamples;
            var pixelsPerStrip = Math.Clamp(PathStripPixelBudget / _pathRoundSamplesPerPixel,
                1, PathDispatchPixelBudget);
            // 本地工作组高度为 8；除最后一条外必须对齐，避免相邻横条覆盖同一像素。
            var rows = Math.Max(8, pixelsPerStrip / Math.Max(1, widthPixels));
            // 导航或连续参数变化时整幅图作为一条横条：一轮在一帧内完成，避免只显示旧结果或未采样的区域
            _pathRoundStripHeight = PathFullFramePerRound || _pathFullFramePending
                ? heightPixels
                : Math.Min(heightPixels, Math.Max(8, rows / 8 * 8));
            _pathRoundTotalStrips = (heightPixels + _pathRoundStripHeight - 1) / _pathRoundStripHeight;
            _pathRoundNextStrip = 0;
            _pathFullFramePending = false;
            _pathRoundOpen = true;
        }

        // 横条在 Y 方向连续且起点按 8 行对齐，着色器按全图坐标生成随机种子。
        // 整批只需一个槽、一次参数写入、一次图像同步和一个 dispatch。
        long stripSamples = (long)_pathRoundWidth * _pathRoundStripHeight * _pathRoundSamplesPerPixel;
        var budget = Math.Max(1, PathStripsPerFrameBudget);
        // 固定机位截图合并相邻横条。视频专用预算、AMD 自适应和手动限制优先。
        if (deferredDisplay && !_context!.IsAmdDevice && !_fixedPathBatch && budget == PathStripsPerFrame)
            budget *= 2;
        bool tune = _context!.IsAmdDevice && !_context.IsRadeonVII && !_fixedPathBatch &&
            budget == PathStripsPerFrame && GpuProfilingEnabled && GpuTimingSupported &&
            _pathRoundTotalStrips > 1;
        _amdAdaptive = tune;
        if (tune) budget = _amdBatchLimit;
        // 整幅导航仍保留单帧完成语义。稳态批次限制总像素样本，避免高分辨率多采样放大单次工作量。
        int batch = Math.Min(budget, _pathRoundTotalStrips - _pathRoundNextStrip);
        batch = Math.Min(batch, (int)Math.Max(1L, PathDispatchPixelBudget / stripSamples));
        var stripY = _pathRoundNextStrip * _pathRoundStripHeight;
        var rowsThisBatch = Math.Min(batch * _pathRoundStripHeight, _pathRoundHeight - stripY);
        var slot = AcquireRingSlot();
        UploadParameters(slot, _pathRoundParameters!);
        var commandBuffer = _ringCommands[slot];
        var sequence = _gpuTimingSequence;
        BeginGpuTiming(commandBuffer);
        if (tune && sequence != _gpuTimingSequence && rowsThisBatch >= _pathRoundStripHeight)
        {
            _timedStripSamples = stripSamples;
            _timedBatchSamples = (long)rowsThisBatch * _pathRoundWidth * _pathRoundSamplesPerPixel;
            _timedHardware = _hardwareShadowsActive;
        }

        TransitionAccumulationToGeneral(commandBuffer);
        TransitionGuideToGeneral(commandBuffer);
        TransitionRealtimeHistoryToGeneral(commandBuffer, perPixelScratch: true);
        BindComputeTile(commandBuffer, _ringSets[slot], 0, stripY);
        var groupsX = ((uint)_pathRoundWidth + 7U) / 8U;
        var groupsY = ((uint)rowsThisBatch + 7U) / 8U;
        api.CmdDispatch(commandBuffer, groupsX, groupsY, 1);
        MarkGpuSamplingEnd(commandBuffer);
        CommitRingSlot(slot);
        LastDispatchCount++;
        LastWorkgroupCount += (long)groupsX * groupsY;
        _lastBatchStrips = batch;
        _pathRoundNextStrip += batch;
        PathStripSubmittedCount += batch;

        if (_pathRoundNextStrip < _pathRoundTotalStrips) return false;
        PathRoundCompletedCount++;
        _pathRoundOpen = false;
        _pathRoundParameters = null;
        return true;
    }

    /// <summary>
    /// 清零渐进路径追踪的 GPU 累积图像，作为环形队列中的第一条命令保证顺序
    /// </summary>
    private void ClearAccumulation()
    {
        if (_context is null || _api is not { } api || _accumulationImage.Handle == 0)
        {
            return;
        }

        var slot = AcquireRingSlot();
        var commandBuffer = _ringCommands[slot];
        ImageMemoryBarrier barrier = new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = _accumulationInitialized ? ImageLayout.General : ImageLayout.Undefined,
            NewLayout = ImageLayout.General,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _accumulationImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            SrcAccessMask = _accumulationInitialized
                ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit : 0,
            DstAccessMask = AccessFlags.TransferWriteBit
        };
        api.CmdPipelineBarrier(commandBuffer,
            _accumulationInitialized ? PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit : PipelineStageFlags.TopOfPipeBit,
            PipelineStageFlags.TransferBit, 0, 0, null, 0, null, 1, in barrier);
        ClearColorValue clear = new(0F, 0F, 0F, 0F);
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        api.CmdClearColorImage(commandBuffer, _accumulationImage, ImageLayout.General, in clear, 1, in range);
        CommitRingSlot(slot);
        _accumulationInitialized = true;
    }

    /// <summary>
    /// 清零实时GI历史图像，避免相机、场景或参数变化后继续采样旧历史
    /// </summary>
    private void ClearRealtimeHistory()
    {
        if (_context is null || _api is not { } api || _realtimeHistoryImage.Handle == 0)
        {
            return;
        }

        RealtimeHistoryClearCount++;
        var slot = AcquireRingSlot();
        var commandBuffer = _ringCommands[slot];
        ImageMemoryBarrier barrierA = new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = _realtimeHistoryAInitialized ? ImageLayout.General : ImageLayout.Undefined,
            NewLayout = ImageLayout.General,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _realtimeHistoryImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            SrcAccessMask = _realtimeHistoryAInitialized
                ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit : 0,
            DstAccessMask = AccessFlags.TransferWriteBit
        };
        ImageMemoryBarrier barrierB = barrierA;
        barrierB.OldLayout = _realtimeHistoryBInitialized ? ImageLayout.General : ImageLayout.Undefined;
        barrierB.Image = _realtimeHistoryImageB;
        barrierB.SrcAccessMask = _realtimeHistoryBInitialized
            ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit : 0;
        ImageMemoryBarrier* historyBarriers = stackalloc ImageMemoryBarrier[2] { barrierA, barrierB };
        api.CmdPipelineBarrier(commandBuffer,
            (_realtimeHistoryAInitialized || _realtimeHistoryBInitialized)
                ? PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit
                : PipelineStageFlags.TopOfPipeBit,
            PipelineStageFlags.TransferBit, 0, 0, null, 0, null, 2, historyBarriers);
        ClearColorValue clear = new(0F, 0F, 0F, 0F);
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        api.CmdClearColorImage(commandBuffer, _realtimeHistoryImage, ImageLayout.General, in clear, 1, in range);
        api.CmdClearColorImage(commandBuffer, _realtimeHistoryImageB, ImageLayout.General, in clear, 1, in range);
        CommitRingSlot(slot);
        _realtimeHistoryAInitialized = true;
        _realtimeHistoryBInitialized = true;
        _realtimeHistoryInvalid = false;
    }

    private static long ComputeRealtimeHistorySignature(float[] parameters, int width, int height, int sourceVersion)
    {
        unchecked
        {
            long hash = width * 397L + height;
            hash = hash * 31 + sourceVersion;
            for (var index = 0; index < parameters.Length; index++)
            {
                if (index is VoxelRenderParameters.Frame or VoxelRenderParameters.Pixel or
                    VoxelRenderParameters.SunRealtimeFrames) continue;
                hash = hash * 31 + BitConverter.SingleToInt32Bits(parameters[index]);
            }
            return hash;
        }
    }

    /// </summary>
    /// <param name="parameters">待比较的参数块</param>
    /// <returns>参数相同时返回 true</returns>
    private bool ParametersEqualForDisplay(float[] parameters)
    {
        if (_lastParameters is null || _lastParameters.Length != parameters.Length)
        {
            return false;
        }

        for (var index = 0; index < parameters.Length; index++)
        {
            if (index is VoxelRenderParameters.Frame or VoxelRenderParameters.Pixel or
                VoxelRenderParameters.SunRealtimeFrames)
            {
                continue;
            }

            if (_lastParameters[index] != parameters[index])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 创建或重建 Compute 输出图像
    /// </summary>
    /// <param name="width">图像宽度</param>
    /// <param name="height">图像高度</param>
    /// <summary>
    /// 确保输出图像尺寸与当前视口一致；缩放防抖期间返回 false，调用方复用上一帧纹理
    /// </summary>
    /// <param name="width">图像宽度</param>
    /// <param name="height">图像高度</param>
    /// <returns>尺寸已就绪返回 true；本次因防抖暂缓重建返回 false</returns>
    private bool EnsureOutputImage(uint width, uint height)
    {
        if (_outputImage.Handle != 0 && _outputWidth == width && _outputHeight == height)
        {
            return true;
        }

        // 缩放防抖：窗口连续拖动时最多每 120ms 重建一次输出图像，
        // 中间帧复用上一张纹理，避免每帧 20~50ms 的重建成为长帧
        if (_outputImage.Handle != 0 &&
            Environment.TickCount64 - _lastOutputRecreateMs < OutputRecreateThrottleMs)
        {
            return false;
        }
        _lastOutputRecreateMs = Environment.TickCount64;

        var api = _api!;
        var recreateWatch = System.Diagnostics.Stopwatch.StartNew();
        // 输出图像可能仍被上一帧的 ImGui 命令缓冲引用，重建前必须等设备空闲。
        // 不能用帧栅栏代替：这里就在当前帧的录制过程中，帧栅栏已经为本帧复位过，
        // 等它只会等一个尚未提交的信号，直接卡死
        api.DeviceWaitIdle(_device);
        if (_displayTextureId != IntPtr.Zero)
        {
            _imguiRenderer!.UnregisterTexture(_displayTextureId);
            _displayTextureId = IntPtr.Zero;
        }

        DestroyOutputImage(api);
        ImageCreateInfo createInfo = new()
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = Format.R8G8B8A8Unorm,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        Image outputImage = default;
        Check(api.CreateImage(_device, &createInfo, null, &outputImage), UiText.Get("创建体素 Compute 输出图像"));
        _outputImage = outputImage;
        MemoryRequirements requirements = default;
        api.GetImageMemoryRequirements(_device, _outputImage, &requirements);
        _outputMemory = AllocateMemory(requirements, MemoryPropertyFlags.DeviceLocalBit);
        try
        {
            Check(api.BindImageMemory(_device, _outputImage, _outputMemory, 0), UiText.Get("绑定体素 Compute 输出图像"));
            _outputView = CreateImageView(_outputImage, Format.R8G8B8A8Unorm);
            ImageCreateInfo accumulationCreateInfo = createInfo;
            accumulationCreateInfo.Format = Format.R16G16B16A16Sfloat;
            // 累积图需支持清零和 SaveDisplayHdr 的图像到缓冲区拷贝。
            accumulationCreateInfo.Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit;
            Check(api.CreateImage(_device, &accumulationCreateInfo, null, out _accumulationImage),
                UiText.Get("创建路径追踪累积图像"));
            MemoryRequirements accumulationRequirements = default;
            api.GetImageMemoryRequirements(_device, _accumulationImage, &accumulationRequirements);
            _accumulationMemory = AllocateMemory(accumulationRequirements, MemoryPropertyFlags.DeviceLocalBit);
            Check(api.BindImageMemory(_device, _accumulationImage, _accumulationMemory, 0),
                UiText.Get("绑定路径追踪累积图像"));
            _accumulationView = CreateImageView(_accumulationImage, Format.R16G16B16A16Sfloat);
            var guideCreateInfo = accumulationCreateInfo;
            guideCreateInfo.Format = Format.R32G32B32A32Sfloat;
            Check(api.CreateImage(_device, &guideCreateInfo, null, out _guideImage), UiText.Get("创建降噪辅助图像"));
            MemoryRequirements guideRequirements = default;
            api.GetImageMemoryRequirements(_device, _guideImage, &guideRequirements);
            _guideMemory = AllocateMemory(guideRequirements, MemoryPropertyFlags.DeviceLocalBit);
            Check(api.BindImageMemory(_device, _guideImage, _guideMemory, 0), UiText.Get("绑定降噪辅助图像"));
            _guideView = CreateImageView(_guideImage, Format.R32G32B32A32Sfloat);
            var historyCreateInfo = createInfo;
            // 历史值经过色调映射后再混合；使用浮点精度避免每帧反复量化。
            historyCreateInfo.Format = Format.R16G16B16A16Sfloat;
            historyCreateInfo.Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.TransferDstBit;
            Check(api.CreateImage(_device, &historyCreateInfo, null, out _realtimeHistoryImage), UiText.Get("创建实时GI历史图像"));
            MemoryRequirements historyRequirements = default;
            api.GetImageMemoryRequirements(_device, _realtimeHistoryImage, &historyRequirements);
            _realtimeHistoryMemory = AllocateMemory(historyRequirements, MemoryPropertyFlags.DeviceLocalBit);
            Check(api.BindImageMemory(_device, _realtimeHistoryImage, _realtimeHistoryMemory, 0), UiText.Get("绑定实时GI历史图像"));
            _realtimeHistoryView = CreateImageView(_realtimeHistoryImage, Format.R16G16B16A16Sfloat);
             Check(api.CreateImage(_device, &historyCreateInfo, null, out _realtimeHistoryImageB), UiText.Get("创建实时GI历史图像B"));
             MemoryRequirements historyRequirementsB = default;
             api.GetImageMemoryRequirements(_device, _realtimeHistoryImageB, &historyRequirementsB);
             _realtimeHistoryMemoryB = AllocateMemory(historyRequirementsB, MemoryPropertyFlags.DeviceLocalBit);
             Check(api.BindImageMemory(_device, _realtimeHistoryImageB, _realtimeHistoryMemoryB, 0), UiText.Get("绑定实时GI历史图像B"));
             _realtimeHistoryViewB = CreateImageView(_realtimeHistoryImageB, Format.R16G16B16A16Sfloat);
            _guideInitialized = false;
             _realtimeHistoryAInitialized = false;
             _realtimeHistoryBInitialized = false;
             _realtimeHistoryReadIsA = true;
             _realtimeHistoryInvalid = true;
             _displayTextureId = _imguiRenderer?.RegisterExternalTexture(_outputView) ?? 0;
            _outputWidth = width;
            _outputHeight = height;
            _outputIsShaderReadOnly = false;
            _accumulationInitialized = false;
            _clearAccumulationPending = true;
            // 新累积图从零开始，样本计数必须同步归零，否则着色器权重会与图像内容错位
            AccumulatedSamples = 0;
            UpdateComputeDescriptors();
            MVoxelLog.Info($"重建视口输出图像 {width}x{height}，用时 {recreateWatch.Elapsed.TotalMilliseconds:0.0}ms");
            return true;
        }
        catch
        {
            DestroyOutputImage(api);
            throw;
        }
    }

    /// <summary>
    /// 把当前图像转换为计算着色器可写布局
    /// </summary>
    /// <param name="commandBuffer">当前命令缓冲</param>
    /// <param name="output">比较预览使用独立纹理，默认写入普通视口。</param>
    private void TransitionOutputToGeneral(CommandBuffer commandBuffer, OidnOutput? output = null)
    {
        var api = _api!;
        var readable = output?.Readable ?? _outputIsShaderReadOnly;
        ImageMemoryBarrier barrier = new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = readable ? ImageLayout.ShaderReadOnlyOptimal : ImageLayout.Undefined,
            NewLayout = ImageLayout.General,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = output?.Image ?? _outputImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            SrcAccessMask = readable ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit : 0,
            DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit
        };
        var sourceStage = readable ? PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.ComputeShaderBit : PipelineStageFlags.TopOfPipeBit;
        api.CmdPipelineBarrier(commandBuffer, sourceStage, PipelineStageFlags.ComputeShaderBit,
            0, 0, null, 0, null, 1, in barrier);
    }

    /// <summary>
    /// 把计算结果转换为 ImGui 采样布局
    /// </summary>
    /// <param name="commandBuffer">当前命令缓冲</param>
    /// <param name="output">与本次计算写入的目标一致。</param>
    private void TransitionOutputToShaderRead(CommandBuffer commandBuffer, OidnOutput? output = null)
    {
        var api = _api!;
        ImageMemoryBarrier barrier = new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = ImageLayout.General,
            NewLayout = ImageLayout.ShaderReadOnlyOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = output?.Image ?? _outputImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            SrcAccessMask = AccessFlags.ShaderWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit
        };
        api.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.ComputeShaderBit,
            PipelineStageFlags.FragmentShaderBit, 0, 0, null, 0, null, 1, in barrier);
        if (output is null) _outputIsShaderReadOnly = true;
        else output.Readable = true;
    }

    /// <summary>
    /// 把累积图像转换为 Compute 可读写布局，并建立分块之间的写后读屏障。
    /// </summary>
    /// <param name="commandBuffer">当前命令缓冲</param>
    private void TransitionAccumulationToGeneral(CommandBuffer commandBuffer)
    {
        var api = _api!;
        var initialized = _accumulationInitialized;
        ImageMemoryBarrier barrier = new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = initialized ? ImageLayout.General : ImageLayout.Undefined,
            NewLayout = ImageLayout.General,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _accumulationImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            SrcAccessMask = initialized
                ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit
                : 0,
            DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit
        };
        api.CmdPipelineBarrier(commandBuffer,
            initialized ? PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit : PipelineStageFlags.TopOfPipeBit,
            PipelineStageFlags.ComputeShaderBit, 0, 0, null, 0, null, 1, in barrier);
        _accumulationInitialized = true;
    }

    private void TransitionRealtimeHistoryToGeneral(CommandBuffer commandBuffer, bool perPixelScratch = false)
    {
        var readIsA = _realtimeHistoryReadIsA;
        ImageMemoryBarrier barrierA = new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = _realtimeHistoryAInitialized ? ImageLayout.General : ImageLayout.Undefined,
            NewLayout = ImageLayout.General,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _realtimeHistoryImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            SrcAccessMask = _realtimeHistoryAInitialized
                ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit : 0,
            DstAccessMask = readIsA ? AccessFlags.ShaderReadBit : AccessFlags.ShaderWriteBit
        };
        ImageMemoryBarrier barrierB = barrierA;
        barrierB.OldLayout = _realtimeHistoryBInitialized ? ImageLayout.General : ImageLayout.Undefined;
        barrierB.Image = _realtimeHistoryImageB;
        barrierB.SrcAccessMask = _realtimeHistoryBInitialized
            ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit : 0;
        barrierB.DstAccessMask = readIsA ? AccessFlags.ShaderWriteBit : AccessFlags.ShaderReadBit;
        if (perPixelScratch)
        {
            // 不交换描述符。仅访问本像素的试采样统计与残差，或实时反射缓存。
            barrierA.DstAccessMask = barrierB.DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit;
        }
        ImageMemoryBarrier* historyBarriers = stackalloc ImageMemoryBarrier[2] { barrierA, barrierB };
        _api!.CmdPipelineBarrier(commandBuffer,
            (_realtimeHistoryAInitialized || _realtimeHistoryBInitialized)
                ? PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit
                : PipelineStageFlags.TopOfPipeBit,
            PipelineStageFlags.ComputeShaderBit, 0, 0, null, 0, null, 2, historyBarriers);
        _realtimeHistoryAInitialized = true;
        _realtimeHistoryBInitialized = true;
    }

    private void TransitionGuideToGeneral(CommandBuffer commandBuffer)
    {
        ImageMemoryBarrier barrier = new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = _guideInitialized ? ImageLayout.General : ImageLayout.Undefined,
            NewLayout = ImageLayout.General,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = _guideImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
            SrcAccessMask = _guideInitialized ? AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit : 0,
            DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit
        };
        _api!.CmdPipelineBarrier(commandBuffer, _guideInitialized ? PipelineStageFlags.ComputeShaderBit : PipelineStageFlags.TopOfPipeBit,
            PipelineStageFlags.ComputeShaderBit, 0, 0, null, 0, null, 1, in barrier);
        _guideInitialized = true;
    }

    /// <summary>
    /// 更新 Compute 的 std140 uniform 参数缓冲。
    /// </summary>
    /// <param name="parameters">渲染参数块</param>
    private void UploadParameters(int slot, float[] parameters)
    {
        if (parameters.Length != VoxelRenderParameters.SlotCount)
            throw new ArgumentException(UiText.Format($"Compute 参数槽数应为 {VoxelRenderParameters.SlotCount}，实际为 {parameters.Length}"), nameof(parameters));
        // 每槽独立的 HOST_COHERENT 映射，AcquireRingSlot 的栅栏保证上一轮读取已经完成。
        // std140 中 float 数组每项占 16 字节。
        var destination = (float*)_mappedParameters[slot];
        for (var index = 0; index < parameters.Length; index++) destination[index * 4] = parameters[index];
    }

    /// <summary>
    /// 领取一个环形槽位并让其命令缓冲进入录制状态，槽位仍在使用时先等它的栅栏
    /// </summary>
    private int AcquireRingSlot()
    {
        var slot = _ringNext;
        _ringNext = (_ringNext + 1) % TileRingDepth;
        if (_ringInFlight[slot])
        {
            _context!.WaitAndResetFence(_ringFences[slot]);
        }

        _ringInFlight[slot] = true;
        var api = _api!;
        api.ResetCommandBuffer(_ringCommands[slot], 0);
        CommandBufferBeginInfo begin = new() { SType = StructureType.CommandBufferBeginInfo };
        Check(api.BeginCommandBuffer(_ringCommands[slot], in begin), UiText.Get("录制体素分块计算命令"));
        return slot;
    }

    /// <summary>
    /// 结束槽位录制并异步提交，不等待 GPU 完成
    /// </summary>
    private void CommitRingSlot(int slot)
    {
        var commandBuffer = _ringCommands[slot];
        Check(_api!.EndCommandBuffer(commandBuffer), UiText.Get("结束体素分块计算命令"));
        _context!.SubmitAsync(commandBuffer, _ringFences[slot]);
    }

    /// <summary>
    /// 按需创建 GPU 时间戳查询池、开始与结束命令缓冲和回读栅栏
    /// </summary>
    /// <returns>资源可用时返回 true，当前设备不支持时间戳时退化为不采样</returns>
    private bool EnsureGpuTimingResources()
    {
        if (_gpuTimingBroken) return false;
        if (_gpuTimestampPool.Handle != 0) return true;
        if (_context is null || !_context.SupportsTimestamps)
        {
            _gpuTimingBroken = true;
            return false;
        }

        try
        {
            var api = _api!;
            QueryPoolCreateInfo poolInfo = new()
            {
                SType = StructureType.QueryPoolCreateInfo,
                QueryType = QueryType.Timestamp,
                // 0 采样开始，1 采样结束，2 整帧结束
                QueryCount = 4
            };
            QueryPool pool = default;
            Check(api.CreateQueryPool(_device, &poolInfo, null, &pool), UiText.Get("创建 GPU 时间戳查询池"));
            _gpuTimestampPool = pool;
            CommandBufferAllocateInfo allocateInfo = new()
            {
                SType = StructureType.CommandBufferAllocateInfo,
                CommandPool = _ringCommandPool,
                Level = CommandBufferLevel.Primary,
                CommandBufferCount = 1
            };
            CommandBuffer* buffers = stackalloc CommandBuffer[1];
            Check(api.AllocateCommandBuffers(_device, &allocateInfo, buffers), UiText.Get("分配 GPU 时间戳命令缓冲"));
            _gpuTimestampEnd = buffers[0];
            FenceCreateInfo fenceInfo = new()
            {
                SType = StructureType.FenceCreateInfo,
                Flags = FenceCreateFlags.SignaledBit
            };
            Fence fence = default;
            Check(api.CreateFence(_device, &fenceInfo, null, &fence), UiText.Get("创建 GPU 时间戳回读栅栏"));
            _gpuTimestampFence = fence;
            _gpuTimestampFenceSignaled = true;
            return true;
        }
        catch (Exception exception)
        {
            _gpuTimingBroken = true;
            _gpuTimingPending = false;
            MVoxelLog.Warn($"GPU 时间戳采样初始化失败，性能分析器将只显示 CPU 数据：{exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// 在第一帧实际计算命令缓冲开头写入开始时间戳，避免把 CPU 等待算进 GPU 耗时
    /// </summary>
    /// <param name="commandBuffer">已开始录制的分块命令缓冲</param>
    private void BeginGpuTiming(CommandBuffer commandBuffer)
    {
        if (!GpuProfilingEnabled || _gpuTimingPending || !EnsureGpuTimingResources()) return;
        var now = Environment.TickCount64;
        if (!GpuTimingEveryFrame)
        {
            var interval = RenderEnvironmentDiagnostics.GpuTimingLowFrequencyMs;
            if (interval > 0 && _gpuTimingLastSampleAtMs != 0 && now - _gpuTimingLastSampleAtMs < interval) return;
        }
        try
        {
            var api = _api!;
            api.CmdResetQueryPool(commandBuffer, _gpuTimestampPool, 0, 3);
            api.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.TopOfPipeBit, _gpuTimestampPool, 0);
            _gpuTimingPending = true;
            _gpuTimingEndSubmitted = false;
            _gpuSampleEndWritten = false;
            // 低频采样没有对应的分析器帧号，置零避免把结果写到旧帧槽位；
            // 分析器逐帧采样时仍使用编辑器传入的样本序号
            _gpuTimingToken = GpuTimingEveryFrame ? GpuTimingToken : 0;
            _timedBatchSamples = 0;
            _gpuTimingSequence++;
            _lastGpuTimingRequestMs = now;
            _gpuTimingLastSampleAtMs = now;
            _lastGpuSampleFrame = _dispatchFrameSequence;
        }
        catch (Exception exception)
        {
            _gpuTimingBroken = true;
            _gpuTimingPending = false;
            MVoxelLog.Warn($"GPU 开始时间戳写入失败，停止 GPU 计时：{exception.Message}");
        }
    }

    /// <summary>
    /// 在最后一条采样命令缓冲末尾写入采样段结束时间戳，用于把路径求交与收尾通道分开计时
    /// </summary>
    /// <param name="commandBuffer">仍在录制中的采样命令缓冲</param>
    private void MarkGpuSamplingEnd(CommandBuffer commandBuffer)
    {
        if (!_gpuTimingPending || _gpuTimingEndSubmitted || _gpuTimingBroken || _gpuSampleEndWritten) return;
        try
        {
            // BottomOfPipe 保证时间戳落在此前所有采样派发之后
            _api!.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.BottomOfPipeBit, _gpuTimestampPool, 1);
            _gpuSampleEndWritten = true;
        }
        catch (Exception exception)
        {
            _gpuTimingBroken = true;
            _gpuTimingPending = false;
            MVoxelLog.Warn($"GPU 采样段结束时间戳写入失败，停止 GPU 计时：{exception.Message}");
        }
    }

    /// <summary>
    /// 在整帧 Compute 提交之后写入结束时间戳并提交回读栅栏
    /// </summary>
    private void EndGpuTiming()
    {
        if (!_gpuTimingPending || _gpuTimingEndSubmitted || _gpuTimingBroken) return;
        try
        {
            var api = _api!;
            var commandBuffer = _gpuTimestampEnd;
            Check(api.ResetCommandBuffer(commandBuffer, 0), UiText.Get("重置 GPU 结束时间戳命令缓冲"));
            CommandBufferBeginInfo begin = new() { SType = StructureType.CommandBufferBeginInfo };
            Check(api.BeginCommandBuffer(commandBuffer, in begin), UiText.Get("录制 GPU 结束时间戳"));
            // 采样段没有独立收尾时在这里补一条，让三段查询都有有效值
            if (!_gpuSampleEndWritten)
            {
                api.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.BottomOfPipeBit, _gpuTimestampPool, 1);
                _gpuSampleEndWritten = true;
            }

            api.CmdWriteTimestamp(commandBuffer, PipelineStageFlags.BottomOfPipeBit, _gpuTimestampPool, 2);
            Check(api.EndCommandBuffer(commandBuffer), UiText.Get("结束 GPU 结束时间戳"));
            Fence fence = _gpuTimestampFence;
            if (_gpuTimestampFenceSignaled)
            {
                Check(api.ResetFences(_device, 1, in fence), UiText.Get("复位 GPU 时间戳回读栅栏"));
                _gpuTimestampFenceSignaled = false;
            }

            CommandBuffer local = commandBuffer;
            SubmitInfo submit = new()
            {
                SType = StructureType.SubmitInfo,
                CommandBufferCount = 1,
                PCommandBuffers = &local
            };
            Check(api.QueueSubmit(_context!.GraphicsQueue, 1, in submit, fence), UiText.Get("提交 GPU 结束时间戳"));
            _gpuTimingEndSubmitted = true;
        }
        catch (Exception exception)
        {
            _gpuTimingBroken = true;
            _gpuTimingPending = false;
            MVoxelLog.Warn($"GPU 结束时间戳写入失败，停止 GPU 计时：{exception.Message}");
        }
    }

    /// <summary>
    /// 异步尝试回读最近一帧的 GPU 时间戳，不等待 GPU
    /// </summary>
    /// <param name="token">开始采样时记录的帧标识</param>
    /// <param name="milliseconds">GPU 计算总耗时毫秒</param>
    /// <param name="samplingMilliseconds">采样段耗时毫秒</param>
    /// <param name="finishMilliseconds">收尾段耗时毫秒</param>
    /// <returns>成功取得结果时返回 true</returns>
    internal bool TryTakeGpuTiming(out long token, out double milliseconds,
        out double samplingMilliseconds, out double finishMilliseconds)
    {
        token = 0;
        milliseconds = 0;
        samplingMilliseconds = 0;
        finishMilliseconds = 0;
        if (!_gpuTimingPending || !_gpuTimingEndSubmitted) return false;
        if (_gpuTimingBroken)
        {
            _gpuTimingPending = false;
            return false;
        }

        try
        {
            var api = _api!;
            var status = api.GetFenceStatus(_device, _gpuTimestampFence);
            if (status == Result.NotReady) return false;
            if (status != Result.Success)
            {
                _gpuTimingBroken = true;
                _gpuTimingPending = false;
                return false;
            }

            _gpuTimestampFenceSignaled = true;
            ulong* timestamps = stackalloc ulong[3];
            var result = api.GetQueryPoolResults(_device, _gpuTimestampPool, 0, 3,
                (nuint)(3 * sizeof(ulong)), timestamps, sizeof(ulong), QueryResultFlags.Result64Bit);
            if (result == Result.NotReady) return false;
            if (result != Result.Success)
            {
                _gpuTimingBroken = true;
                _gpuTimingPending = false;
                MVoxelLog.Warn($"GPU 时间戳回读失败：{result}");
                return false;
            }

            var validBits = _context!.TimestampValidBits;
            var mask = validBits >= 64 ? ulong.MaxValue : (1UL << (int)validBits) - 1;
            var start = timestamps[0] & mask;
            var sampleEnd = timestamps[1] & mask;
            var end = timestamps[2] & mask;
            var nanosecondPerTick = _context.TimestampPeriodNanoseconds;
            samplingMilliseconds = ((sampleEnd - start) & mask) * nanosecondPerTick / 1_000_000D;
            finishMilliseconds = ((end - sampleEnd) & mask) * nanosecondPerTick / 1_000_000D;
            milliseconds = ((end - start) & mask) * nanosecondPerTick / 1_000_000D;
            _lastGpuFrameMs = milliseconds;
            _lastGpuSamplingMs = samplingMilliseconds;
            if (_timedBatchSamples > 0 && _timedHardware == _hardwareShadowsActive)
                UpdateAmdBatch(samplingMilliseconds);
            _lastGpuFinishMs = finishMilliseconds;
            _lastGpuSampleAtTimestamp = Stopwatch.GetTimestamp();
            LastTakenGpuSampleSequence = _gpuTimingSequence;
            token = _gpuTimingToken;
            _gpuTimingPending = false;
            return true;
        }
        catch (Exception exception)
        {
            _gpuTimingBroken = true;
            _gpuTimingPending = false;
            MVoxelLog.Warn($"GPU 时间戳回读异常，停止 GPU 计时：{exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// 创建 Compute 描述符布局
    /// </summary>
    /// <remarks>
    /// 设备支持 Ray Query 时多出 binding 13 的顶层加速结构。软件着色器不声明
    /// 该绑定，因此同一条布局可以同时服务软件与硬件两个管线变体
    /// </remarks>
    /// <returns>Compute 描述符布局</returns>
    private DescriptorSetLayout CreateComputeDescriptorLayout()
    {
        var bindingCount = 18;
        DescriptorSetLayoutBinding* bindings = stackalloc DescriptorSetLayoutBinding[18];
        bindings[0] = new(0, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[1] = new(1, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[2] = new(2, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        bindings[3] = new(3, DescriptorType.UniformBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[4] = new(4, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        bindings[5] = new(5, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[6] = new(6, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[7] = new(7, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[8] = new(8, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        bindings[9] = new(9, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[10] = new(10, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        bindings[11] = new(11, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        bindings[12] = new(12, DescriptorType.StorageImage, 1, ShaderStageFlags.ComputeBit);
        bindings[13] = new(14, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        if (_context?.SupportsHardwareRayQuery == true)
        {
            bindings[14] = new(13, DescriptorType.AccelerationStructureKhr, 1, ShaderStageFlags.ComputeBit);
            // binding 15 是与加速结构同序的体素快照，硬件阴影按它取半透明标记；
            // binding 16 是拖动对象实例的体素快照，二者都只在光追设备上加入布局
            bindings[15] = new(15, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
            bindings[16] = new(16, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
            // binding 17 是笔划编辑区域内的当前体素：工作集冻结期间用它做区域求交
            bindings[17] = new(17, DescriptorType.StorageBuffer, 1, ShaderStageFlags.ComputeBit);
        }
        else bindingCount = 15;
        DescriptorSetLayoutCreateInfo createInfo = new()
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = (uint)bindingCount,
            PBindings = bindings
        };
        DescriptorSetLayout layout = default;
        Check(_api!.CreateDescriptorSetLayout(_device, &createInfo, null, &layout), UiText.Get("创建体素 Compute 描述符布局"));
        return layout;
    }

    /// <summary>
    /// 创建 Compute 描述符池
    /// </summary>
    /// <returns>Compute 描述符池</returns>
    private DescriptorPool CreateComputeDescriptorPool()
    {
        var hardwareRayQuery = _context?.SupportsHardwareRayQuery == true;
        DescriptorPoolSize* sizes = stackalloc DescriptorPoolSize[4]
        {
            // 0、1、5、6、7、9、10、14，光追设备再多一个 15（加速结构同序体素快照）、
            // 16（拖动对象实例体素快照）与 17（编辑区域当前体素）
            new(DescriptorType.StorageBuffer, 11 * TileRingDepth),
            new(DescriptorType.StorageImage, 5 * TileRingDepth),
            new(DescriptorType.UniformBuffer, TileRingDepth),
            new(DescriptorType.AccelerationStructureKhr, hardwareRayQuery ? (uint)TileRingDepth : 0U)
        };
        DescriptorPoolCreateInfo createInfo = new()
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = TileRingDepth,
            PoolSizeCount = hardwareRayQuery ? 4U : 3U,
            PPoolSizes = sizes
        };
        DescriptorPool pool = default;
        Check(_api!.CreateDescriptorPool(_device, &createInfo, null, &pool), UiText.Get("创建体素 Compute 描述符池"));
        return pool;
    }

    /// <summary>
    /// 分配 Compute 描述符集
    /// </summary>
    /// <returns>Compute 描述符集</returns>
    private void AllocateComputeDescriptorSets()
    {
        var api = _api!;
        var layouts = stackalloc DescriptorSetLayout[TileRingDepth];
        for (var slot = 0; slot < TileRingDepth; slot++)
        {
            layouts[slot] = _computeDescriptorLayout;
        }

        DescriptorSetAllocateInfo allocateInfo = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _computeDescriptorPool,
            DescriptorSetCount = TileRingDepth,
            PSetLayouts = layouts,
        };
        fixed (DescriptorSet* sets = _ringSets)
        {
            Check(api.AllocateDescriptorSets(_device, &allocateInfo, sets), UiText.Get("分配体素 Compute 描述符集环"));
        }
    }

    /// <summary>
    /// 创建环形队列使用的命令池、命令缓冲与栅栏
    /// </summary>
    private void CreateRingCommands()
    {
        var api = _api!;
        CommandPoolCreateInfo poolInfo = new()
        {
            SType = StructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = _context!.QueueFamilyIndex,
        };
        Check(api.CreateCommandPool(_device, &poolInfo, null, out _ringCommandPool), UiText.Get("创建分块命令池"));
        CommandBufferAllocateInfo allocateInfo = new()
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _ringCommandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = TileRingDepth,
        };
        fixed (CommandBuffer* buffers = _ringCommands)
        {
            Check(api.AllocateCommandBuffers(_device, &allocateInfo, buffers), UiText.Get("分配分块命令缓冲"));
        }

        for (var slot = 0; slot < TileRingDepth; slot++)
        {
            FenceCreateInfo fenceInfo = new() { SType = StructureType.FenceCreateInfo };
            Check(api.CreateFence(_device, &fenceInfo, null, out _ringFences[slot]), UiText.Get("创建分块栅栏"));
        }
    }

    /// <summary>
    /// 创建 Compute 管线布局
    /// </summary>
    /// <returns>Compute 管线布局</returns>
    private PipelineLayout CreateComputePipelineLayout()
    {
        var descriptorLayout = _computeDescriptorLayout;
        // 分块起点用 push constant 传递：8 字节足够，且不需要为每个分块准备独立参数缓冲
        PushConstantRange pushRange = new()
        {
            StageFlags = ShaderStageFlags.ComputeBit,
            Offset = 0,
            Size = TilePushConstantBytes
        };
        PipelineLayoutCreateInfo createInfo = new()
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &descriptorLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushRange
        };
        PipelineLayout layout = default;
        Check(_api!.CreatePipelineLayout(_device, &createInfo, null, &layout), UiText.Get("创建体素 Compute 管线布局"));
        return layout;
    }

    /// <summary>
    /// 绑定 Compute 管线、描述符集与分块起点
    /// </summary>
    /// <param name="commandBuffer">正在录制的命令缓冲</param>
    /// <param name="descriptorSet">该槽位的描述符集</param>
    /// <param name="tileX">分块左上角 X</param>
    /// <param name="tileY">分块左上角 Y</param>
    private void BindComputeTile(CommandBuffer commandBuffer, DescriptorSet descriptorSet, int tileX, int tileY, bool post = false)
    {
        var api = _api!;
        // 笔划区域体素写在主机可见内存里，提交前必须让 GPU 看到最新内容；
        // 少了这一步，着色器会一直读缓冲初值，区域内就看不到新方块
        if (_regionCellCount > 0 && _regionCellBuffer.Handle != 0 && _regionCellCapacity > 0)
        {
            BufferMemoryBarrier regionBarrier = new()
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.HostWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = _regionCellBuffer,
                Offset = 0,
                Size = _regionCellCapacity
            };
            api.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.HostBit,
                PipelineStageFlags.ComputeShaderBit, 0, 0, null, 1, in regionBarrier, 0, null);
        }

        // 两个变体共用管线布局与描述符集；硬件变体加速部分求交，着色和后处理共用。
        var pipeline = post ? _postPipeline : _hardwareShadowsActive && _variant.HardwareShadowPipeline.Handle != 0
            ? _variant.HardwareShadowPipeline : _variant.ComputePipeline;
        api.CmdBindPipeline(commandBuffer, PipelineBindPoint.Compute, pipeline);
        api.CmdBindDescriptorSets(commandBuffer, PipelineBindPoint.Compute, _computePipelineLayout,
            0, 1, in descriptorSet, 0, null);
        int* tileOffset = stackalloc int[2] { tileX, tileY };
        api.CmdPushConstants(commandBuffer, _computePipelineLayout, ShaderStageFlags.ComputeBit, 0,
            TilePushConstantBytes, tileOffset);
    }

    /// <summary>
    /// 更新 Compute 描述符中的缓冲和输出图像
    /// </summary>
    private void UpdateComputeDescriptors()
    {
        if (_context?.IsDeviceLost == true) return;
        if (_voxelBuffer.Handle == 0 || _bvhBuffer.Handle == 0 ||
            _outputView.Handle == 0 || _accumulationView.Handle == 0 || _guideView.Handle == 0) return;
        // 砖表绑定在布局中恒存在（着色器静态引用），即使传统路径也要绑定最小缓冲
        EnsureBrickTableBuffer(1);
        EnsureEmissiveBuffer(16);
        DescriptorBufferInfo voxelInfo = new(_voxelBuffer, 0, _voxelBufferCapacity);
        DescriptorBufferInfo bvhInfo = new(_bvhBuffer, 0, _bvhBufferCapacity);
        DescriptorImageInfo imageInfo = new(default, _outputView, ImageLayout.General);
        DescriptorImageInfo accumulationInfo = new(default, _accumulationView, ImageLayout.General);
        DescriptorImageInfo guideInfo = new(default, _guideView, ImageLayout.General);
        // 写描述符数组在栈上分配一次，循环内复用，避免 stackalloc-in-loop 的栈溢出隐患
        WriteDescriptorSet* writes = stackalloc WriteDescriptorSet[18];
        // binding 13 只有设备支持 Ray Query 时才出现在布局里；加速结构尚未建好时
        // 不写该绑定，软件管线本来也不读取它
        AccelerationStructureKHR accelerationStructure = _shadowAcceleration?.AccelerationStructure ?? default;
        WriteDescriptorSetAccelerationStructureKHR accelerationWrite = new()
        {
            SType = StructureType.WriteDescriptorSetAccelerationStructureKhr,
            AccelerationStructureCount = 1,
            PAccelerationStructures = &accelerationStructure
        };
        var writeAcceleration = _context?.SupportsHardwareRayQuery == true;
        // binding 15 是与加速结构同序的体素快照；加速结构重建时它一起换新，
        // 编辑期加速结构滞后时硬件阴影仍读这份快照，不会出现索引错位
        VkBuffer shadowCellBuffer = _shadowAcceleration?.AccelerationCellBuffer ?? default;
        var shadowCellCount = _shadowAcceleration?.AccelerationCellCount ?? 0;
        var withShadowCells = writeAcceleration && shadowCellBuffer.Handle != 0 && shadowCellCount > 0;
        DescriptorBufferInfo placeholderCellInfo = _voxelBuffer.Handle != 0
            ? new DescriptorBufferInfo(_voxelBuffer, 0, _voxelBufferCapacity) : default;
        DescriptorBufferInfo shadowCellInfo = withShadowCells
            ? new(shadowCellBuffer, 0, (ulong)shadowCellCount * PackedCellSize) : placeholderCellInfo;
        // binding 16 是拖动对象实例的体素快照；没有拖动时绑定一个有效缓冲占位，
        // 着色器按 P_DRAG_CELL_COUNT 为 0 直接跳过
        VkBuffer dragCellBuffer = _shadowAcceleration?.DragAccelerationCellBuffer ?? default;
        var dragCellCount = _shadowAcceleration?.DragAccelerationCellCount ?? 0;
        var withDragCells = writeAcceleration && dragCellBuffer.Handle != 0 && dragCellCount > 0;
        DescriptorBufferInfo dragCellInfo = withDragCells
            ? new(dragCellBuffer, 0, (ulong)dragCellCount * PackedCellSize) : shadowCellInfo;
        // binding 17 只在冻结笔划时才有内容；无区域缓冲时沿用同序快照占位
        var regionCellInfo = _regionCellBuffer.Handle != 0 && _regionCellCapacity > 0
            ? new DescriptorBufferInfo(_regionCellBuffer, 0, _regionCellCapacity) : shadowCellInfo;
        if (writeAcceleration)
        {
            writes[14] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = default,
                DstBinding = 13,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.AccelerationStructureKhr,
                PNext = &accelerationWrite
            };
            // binding 15/16 在光追布局里始终存在，没有对应快照时绑定占位缓冲
            writes[15] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = default,
                DstBinding = 15,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &shadowCellInfo
            };

            // binding 16 必须始终写入（布局里存在），无拖动时用占位缓冲
            writes[16] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = default,
                DstBinding = 16,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &dragCellInfo
            };
            // binding 17 是笔划编辑区域体素；没有区域缓冲时用体素缓冲占位，
            // 着色器按 P_EDIT_REGION_CELL_COUNT 为 0 直接跳过
            writes[17] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = default,
                DstBinding = 17,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &regionCellInfo
            };
        }
        for (var slot = 0; slot < TileRingDepth; slot++)
        {
            if (_ringSets[slot].Handle == 0) return;
            DescriptorBufferInfo parameterInfo = new(_ringParameterBuffers[slot], 0,
                (ulong)(VoxelRenderParameters.SlotCount * 4 * sizeof(float)));
            DescriptorBufferInfo materialTableInfo = new(_materialTableBuffer, 0, _materialTableBufferBytes);
            writes[0] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &voxelInfo
            };
            writes[1] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 1,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &bvhInfo
            };
            writes[2] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 2,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageImage,
                PImageInfo = &imageInfo
            };
            writes[3] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 3,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.UniformBuffer,
                PBufferInfo = &parameterInfo
            };
            writes[4] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 4,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageImage,
                PImageInfo = &accumulationInfo
            };
            writes[5] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 5,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &materialTableInfo
            };
            DescriptorBufferInfo environmentInfo = new(_environmentBuffer, 0,
                (ulong)(EnvironmentCapacity * 4 * sizeof(float)));
            writes[6] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 6,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &environmentInfo
            };
            // binding 7 现在承载 CPU 烘焙的探针体积；砖表缓冲仍按布局存在但
            // 着色器不再声明它，避免为探针数据新增一整套描述符布局与池预算
            DescriptorBufferInfo probeVolumeInfo = new(_probeVolumeBuffer, 0,
                Math.Max(_probeVolumeCapacity, InitialProbeVolumeBytes));
            writes[7] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 7,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &probeVolumeInfo
            };
            writes[8] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _ringSets[slot],
                DstBinding = 8, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &guideInfo };
            // 本地光源缓冲容量固定，沿用同一个描述符信息即可
            DescriptorBufferInfo sceneLightInfo = new(_sceneLightBuffer, 0, (ulong)SceneLightBufferBytes);
            writes[9] = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _ringSets[slot],
                DstBinding = 9,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &sceneLightInfo
            };
            DescriptorBufferInfo emissiveInfo = new(_emissiveBuffer, 0, _emissiveCapacity);
            writes[10] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _ringSets[slot],
                DstBinding = 10, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &emissiveInfo };
            DescriptorImageInfo historyReadInfo = new(default, _realtimeHistoryReadIsA ? _realtimeHistoryView : _realtimeHistoryViewB, ImageLayout.General);
            DescriptorImageInfo historyWriteInfo = new(default, _realtimeHistoryReadIsA ? _realtimeHistoryViewB : _realtimeHistoryView, ImageLayout.General);
            writes[11] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _ringSets[slot],
                DstBinding = 11, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage,
                PImageInfo = &historyReadInfo };
            writes[12] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _ringSets[slot],
                DstBinding = 12, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage,
                PImageInfo = &historyWriteInfo };
            DescriptorBufferInfo sunDepthInfo = new(_sunDepthBuffer, 0, _sunDepthCapacity);
            writes[13] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _ringSets[slot],
                DstBinding = 14, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &sunDepthInfo };
            var withAcceleration = writeAcceleration && accelerationStructure.Handle != 0;
            if (withAcceleration) writes[14].DstSet = _ringSets[slot];
            if (withAcceleration) writes[15].DstSet = _ringSets[slot];
            // binding 16 与布局同生：有加速结构时始终写入，没有拖动对象时绑定占位缓冲
            if (withAcceleration) writes[16].DstSet = _ringSets[slot];
            // binding 17 是笔划编辑区域体素，和 15/16 一样只在光追布局里存在
            if (withAcceleration) writes[17].DstSet = _ringSets[slot];
            // 加速结构可用时 binding 15/16/17 必须一起写入：硬件着色器会引用它们
            var writeCount = withAcceleration ? 18U : 14U;
            _api!.UpdateDescriptorSets(_device, writeCount, writes, 0, null);
        }
    }

    /// <summary>
    /// 创建 Vulkan ShaderModule
    /// </summary>
    /// <param name="words">SPIR-V 字节码</param>
    /// <returns>ShaderModule</returns>
    private ShaderModule CreateShaderModule(uint[] words)
    {
        fixed (uint* code = words)
        {
            ShaderModuleCreateInfo createInfo = new()
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)(words.Length * sizeof(uint)),
                PCode = code
            };
            ShaderModule module = default;
            Check(_api!.CreateShaderModule(_device, &createInfo, null, &module), UiText.Get("创建体素 Compute ShaderModule"));
            return module;
        }
    }

    /// <summary>
    /// 创建 RGBA8 图像视图
    /// </summary>
    /// <param name="image">目标图像</param>
    /// <param name="format">图像格式</param>
    /// <returns>图像视图</returns>
    private ImageView CreateImageView(Image image, Format format)
    {
        ImageViewCreateInfo createInfo = new()
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = format,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        ImageView view = default;
        Check(_api!.CreateImageView(_device, &createInfo, null, &view), UiText.Get("创建体素 Compute 图像视图"));
        return view;
    }

    /// <summary>
    /// 释放 Compute 输出图像
    /// </summary>
    /// <param name="api">Vulkan API</param>
    private void DestroyOutputImage(Vk api)
    {
        InvalidateOidnPreview();
        ReleaseOidnOutput(api, ref _oidnRaw);
        ReleaseOidnOutput(api, ref _oidnFiltered);
        if (_realtimeHistoryView.Handle != 0) api.DestroyImageView(_device, _realtimeHistoryView, null);
        if (_realtimeHistoryImage.Handle != 0) api.DestroyImage(_device, _realtimeHistoryImage, null);
        if (_realtimeHistoryMemory.Handle != 0) api.FreeMemory(_device, _realtimeHistoryMemory, null);
        if (_realtimeHistoryViewB.Handle != 0) api.DestroyImageView(_device, _realtimeHistoryViewB, null);
        if (_realtimeHistoryImageB.Handle != 0) api.DestroyImage(_device, _realtimeHistoryImageB, null);
        if (_realtimeHistoryMemoryB.Handle != 0) api.FreeMemory(_device, _realtimeHistoryMemoryB, null);
        _realtimeHistoryView = default;
        _realtimeHistoryImage = default;
        _realtimeHistoryMemory = default;
        _realtimeHistoryViewB = default;
        _realtimeHistoryImageB = default;
        _realtimeHistoryMemoryB = default;
        if (_guideView.Handle != 0) api.DestroyImageView(_device, _guideView, null);
        if (_guideImage.Handle != 0) api.DestroyImage(_device, _guideImage, null);
        if (_guideMemory.Handle != 0) api.FreeMemory(_device, _guideMemory, null);
        _guideView = default;
        _guideImage = default;
        _guideMemory = default;
        _guideInitialized = false;
        _realtimeHistoryAInitialized = false;
        _realtimeHistoryBInitialized = false;
        _realtimeHistoryReadIsA = true;
        api.DestroyImageView(_device, _accumulationView, null);
        if (_accumulationImage.Handle != 0) api.DestroyImage(_device, _accumulationImage, null);
        if (_accumulationMemory.Handle != 0) api.FreeMemory(_device, _accumulationMemory, null);
        if (_outputView.Handle != 0) api.DestroyImageView(_device, _outputView, null);
        if (_outputImage.Handle != 0) api.DestroyImage(_device, _outputImage, null);
        if (_outputMemory.Handle != 0) api.FreeMemory(_device, _outputMemory, null);
        _outputView = default;
        _outputImage = default;
        _outputMemory = default;
        _accumulationView = default;
        _accumulationImage = default;
        _accumulationMemory = default;
        _outputWidth = 0;
        _outputHeight = 0;
        _outputIsShaderReadOnly = false;
        _accumulationInitialized = false;
        _lastParameters = null;
        _displayRefreshPending = false;
        ClosePathRound();
    }

    // #version 必须是第一条有效指令，因此参数槽位与光源容量的 #define 放在版本行之后注入，
    // GLSL 侧只读 P_ 开头的宏，不再硬编码新增槽位号
    private static readonly string SceneComputeShader =
        "#version 450\n\n" + VoxelRenderParameters.Defines() + "\n" +
        SceneShaderBody.Replace("/* EMISSIVE_SAMPLING */", EmissiveSamplingShader)
            .Replace("/* BACKDROP */", BackdropShader)
            .Replace("/* BLOCK_SEA */", BlockSeaShader)
            .Replace("/* SUN_DEPTH */", SunDepthShader)
            .Replace("/* SUN_RECONSTRUCTION */", SunReconstructionShader);

    // 与软件变体共用同一份着色器正文，只多一个扩展与编译期开关：
    // 硬件变体加速部分光线求交；光照、阴影方案与后处理仍共用同一份源码
    private static readonly string HardwareSceneComputeShader =
        "#version 460\n#extension GL_EXT_ray_query : require\n\n" +
        VoxelRenderParameters.Defines() + "\n#define P_HW_RT 1\n" +
        SceneShaderBody.Replace("/* EMISSIVE_SAMPLING */", EmissiveSamplingShader)
            .Replace("/* BACKDROP */", BackdropShader)
            .Replace("/* BLOCK_SEA */", BlockSeaShader)
            .Replace("/* SUN_DEPTH */", SunDepthShader)
            .Replace("/* SUN_RECONSTRUCTION */", SunReconstructionShader);

    private const string SceneShaderBody = """
        layout(local_size_x = 8, local_size_y = 8, local_size_z = 1) in;

        // 分块起点走 push constant，同一帧的多个分块共用同一份参数缓冲与描述符集，
        // 因此整帧只需要一次参数上传，提交次数也不再受分块数量支配
        layout(push_constant) uniform TilePushConstants
        {
            ivec2 tileOffset;
        } tilePush;

        struct VoxelCell
        {
            ivec4 position;
            vec4 color;
            uvec4 metadata;
        };

        struct BvhNode
        {
            ivec4 minimum;
            ivec4 maximum;
            ivec4 links;
        };

        layout(set = 0, binding = 0, std430) readonly buffer VoxelBuffer
        {
            VoxelCell cells[];
        };

        layout(set = 0, binding = 1, std430) readonly buffer BvhBuffer
        {
            BvhNode nodes[];
        };

        layout(set = 0, binding = 2, rgba8) uniform coherent image2D outputImage;

        layout(set = 0, binding = 3, std140) uniform ParameterBuffer
        {
            float values[P_PARAMETER_COUNT];
        };

        layout(set = 0, binding = 4, rgba16f) uniform coherent image2D accumulationImage;
        layout(set = 0, binding = 8, rgba32f) uniform coherent image2D guideImage;
        layout(set = 0, binding = 11, rgba16f) uniform image2D realtimeHistoryRead;
        layout(set = 0, binding = 12, rgba16f) uniform image2D realtimeHistoryWrite;
        #ifdef P_HW_RT
        // 只有硬件光追变体声明该绑定；软件变体的描述符布局里它是未使用的槽位
        layout(set = 0, binding = 13) uniform accelerationStructureEXT shadowTopLevel;
        // 与加速结构同序的体素快照。编辑期工作集已变、加速结构尚未重建时，
        // 图元索引必须按这份快照取半透明标记，不能读新的 cells[]
        layout(set = 0, binding = 15, std430) readonly buffer HardwareCellBuffer
        {
            VoxelCell hardwareCells[];
        };
        // 拖动对象实例的体素快照，与 TLAS 实例自定义索引 1 的图元同序
        layout(set = 0, binding = 16, std430) readonly buffer HardwareDragCellBuffer
        {
            VoxelCell hardwareDragCells[];
        };
        // 笔划编辑区域内的当前体素：工作集与加速结构冻结期间，区域求交改读这份小缓冲，
        // 每笔只传区域内的几十到几百格，不必重传整份体素与 BVH
        layout(set = 0, binding = 17, std430) readonly buffer EditRegionCellBuffer
        {
            VoxelCell editRegionCells[];
        };
        #endif

        struct MaterialSlotData
        {
            vec4 scalars;
            vec4 absorption;
            // x 折射率，y 镜面强度，z 不透明度覆盖，w 体积散射强度
            vec4 optics;
            // rgb 散射色（r < 0 表示跟随体素），w 额外雾化密度
            vec4 haze;
        };

        layout(set = 0, binding = 5, std430) readonly buffer MaterialTable
        {
            MaterialSlotData materialSlots[];
        };

        layout(set = 0, binding = 6, std430) readonly buffer EnvironmentMap
        {
            vec4 envTexels[];
        };

        // CPU 烘焙好的探针体积。布局与 C# 端 SetProbeVolume 一致：
        // info[0] = (原点 xyz, X 方向探针数)，info[1] = (体积尺寸 xyz, Y 方向探针数)，
        // info[2] = (Z 方向探针数, 样本总数, 0, 0)；其后每个 vec4 是一个探针。
        // 探针索引 X 最快。count = 0 表示当前场景没有可用探针。
        layout(set = 0, binding = 7, std430) readonly buffer ProbeVolumeBuffer
        {
            vec4 probeInfo[3];
            vec4 probeSamples[];
        };

        struct SceneLightData
        {
            // xyz 为位置，w 为类型（0 方向光，1 点光，2 聚光）
            vec4 positionKind;
            // xyz 为光线传播方向，w 为启用标记（1 参与着色）
            vec4 directionEnabled;
            // rgb 为线性颜色，w 为强度
            vec4 colorIntensity;
            // x 为范围，y 为外角（度），z 为内角（度），w 为是否投射阴影
            vec4 rangeSpot;
            // x 为配光曲线预设（0 默认，1 窄束，2 宽束，3 蝴蝶结）
            vec4 profileExtra;
            // xyz 为面积灯右轴，w 为半宽
            vec4 areaRight;
            // xyz 为面积灯上轴，w 为半高
            vec4 areaUp;
        };

        layout(set = 0, binding = 9, std430) readonly buffer SceneLightBuffer
        {
            SceneLightData sceneLights[];
        };

        // 拖动实例的旋转四元数按行主序；这里只做向量旋转，长度不变，
        // 因此把射线转回物体局部空间后求得的距离可以直接与其它命中比较。
        vec3 RotateVectorByQuaternion(vec3 vector, vec4 rotation)
        {
            vec3 axis = rotation.xyz;
            float scalar = rotation.w;
            return 2.0 * dot(axis, vector) * axis +
                (scalar * scalar - dot(axis, axis)) * vector +
                2.0 * scalar * cross(axis, vector);
        }

        vec3 InverseRotateVectorByQuaternion(vec3 vector, vec4 rotation)
        {
            return RotateVectorByQuaternion(vector, vec4(-rotation.xyz, rotation.w));
        }

        bool IntersectBox(vec3 rayOrigin, vec3 rayDirection, vec3 boxMin, vec3 boxMax,
            out float distance, out vec3 normal, bool computeNormal)
        {
            // 方向分量为 0 时 1/0=±Inf 会在“起点恰与该轴平面共面”时算出 0*Inf=NaN，
            // 污染全部 max/min 比较，命中判定逐像素随机翻转（探针与主光线都可能轴向对齐）。
            // 用钳最小绝对值的倒数：轴向分量 0 时平面距离 ±1e8，比较仍正确，
            // 只有起点恰在平面上才可能 NaN；边界起点在下面单独按射线方向处理。
            vec3 safeDirection = mix(rayDirection, vec3(1e-8), equal(rayDirection, vec3(0.0)));
            vec3 inverseDirection = 1.0 / safeDirection;
            vec3 nearPoint = (boxMin - rayOrigin) * inverseDirection;
            vec3 farPoint = (boxMax - rayOrigin) * inverseDirection;
            vec3 lower = min(nearPoint, farPoint);
            vec3 upper = max(nearPoint, farPoint);
            if (!(max(max(lower.x, lower.y), lower.z) < 1e7)) return false;
            if (!(min(min(upper.x, upper.y), upper.z) > -1e7)) return false;
            float nearDistance = max(max(lower.x, lower.y), lower.z);
            float farDistance = min(min(upper.x, upper.y), upper.z);
            if (farDistance < max(nearDistance, 0.0)) return false;

            // 相机或上一段射线经常会落在两个相邻体素共用的平面上。
            // 旧逻辑用 nearDistance <= 0 判断“盒内”，会把共面且向盒内的射线
            // 当成从内部出发，直接取 farDistance，近侧面就被跳过，贴近模型时
            // 表面遮挡会出现翻转。边界上按射线方向决定当前盒是否是入射盒：
            // 离开当前面的盒拒绝，进入当前面的盒从 t=0 命中；只有严格在盒内
            // 才取出口面。
            // 推进距离沿射线计算；各轴的边界容差也必须随方向分量缩放，
            // 否则掠射时已经进入相邻盒的起点仍被误认作共面，形成假界面。
            vec3 boundaryTolerance = max(abs(rayDirection) * 0.00001, vec3(0.0000001));
            bool onMinX = abs(rayOrigin.x - boxMin.x) <= boundaryTolerance.x;
            bool onMaxX = abs(rayOrigin.x - boxMax.x) <= boundaryTolerance.x;
            bool onMinY = abs(rayOrigin.y - boxMin.y) <= boundaryTolerance.y;
            bool onMaxY = abs(rayOrigin.y - boxMax.y) <= boundaryTolerance.y;
            bool onMinZ = abs(rayOrigin.z - boxMin.z) <= boundaryTolerance.z;
            bool onMaxZ = abs(rayOrigin.z - boxMax.z) <= boundaryTolerance.z;
            if ((onMinX && rayDirection.x < 0.0) || (onMaxX && rayDirection.x > 0.0) ||
                (onMinY && rayDirection.y < 0.0) || (onMaxY && rayDirection.y > 0.0) ||
                (onMinZ && rayDirection.z < 0.0) || (onMaxZ && rayDirection.z > 0.0))
                return false;

            // 平行于盒面的方向允许起点恰在该面上；否则从介质内沿网格面行进时，
            // 交点会被误判成零距离入射，导致出口法线错误和透明物体内部出现暗条。
            bool insideX = abs(rayDirection.x) < 1e-8 ||
                (rayOrigin.x > boxMin.x + boundaryTolerance.x && rayOrigin.x < boxMax.x - boundaryTolerance.x);
            bool insideY = abs(rayDirection.y) < 1e-8 ||
                (rayOrigin.y > boxMin.y + boundaryTolerance.y && rayOrigin.y < boxMax.y - boundaryTolerance.y);
            bool insideZ = abs(rayDirection.z) < 1e-8 ||
                (rayOrigin.z > boxMin.z + boundaryTolerance.z && rayOrigin.z < boxMax.z - boundaryTolerance.z);
            bool fromInside = insideX && insideY && insideZ;
            distance = fromInside ? farDistance : max(nearDistance, 0.0);
            // 法线必须按参数距离选轴，绝不能用“命中点到六面的欧氏距离挑最小”：
            // 命中点由 distance 重建、自带 fp 误差，共面像素到入射面的距离并不严格为 0，
            // 亚体素相位靠近体素边界时顶面与侧面的距离比较随机翻转，法线在 +Y 与 ±X/±Z
            // 之间按 1 体素周期跳变，菲涅尔从 0.04 跳到 1.0，水面出现规则点阵棋盘。
            // 参数距离没有重建误差：正面命中取入口轴（lower 最大者，法线逆着射线），
            // 起点在盒内取出口轴（upper 最小者，法线顺着射线）
            // 遮挡查询只要知道“有没有更近的命中”，不会用到法线，
            // 这里跳过法线选轴与正负号计算；距离与命中判定和完整路径完全一致
            if (!computeNormal)
            {
                normal = vec3(0.0, 1.0, 0.0);
                return true;
            }

            int normalAxis = 0;
            if (fromInside)
            {
                if (upper.y < upper[normalAxis]) normalAxis = 1;
                if (upper.z < upper[normalAxis]) normalAxis = 2;
            }
            else
            {
                if (lower.y > lower[normalAxis]) normalAxis = 1;
                if (lower.z > lower[normalAxis]) normalAxis = 2;
            }
            vec3 axisVector = normalAxis == 0 ? vec3(1.0, 0.0, 0.0)
                : (normalAxis == 1 ? vec3(0.0, 1.0, 0.0) : vec3(0.0, 0.0, 1.0));
            float axisOutward = fromInside ? sign(rayDirection[normalAxis])
                : -sign(rayDirection[normalAxis]);
            normal = axisVector * axisOutward;
            return true;
        }

        bool IntersectBounds(vec3 rayOrigin, vec3 rayDirection, vec3 regionOrigin, BvhNode node,
            out float distance)
        {
            // BVH 返回区间的下界，不能复用实体表面求交的出口距离。
            // 起点在节点内时下界必须为零，否则已有远处命中会错误剔除近处几何。
            // 区域原点由调用方按射线读一次后传入，避免每个子节点都去参数缓冲重读
            vec3 boxMin = vec3(node.minimum.xyz) + regionOrigin;
            vec3 boxMax = vec3(node.maximum.xyz) + regionOrigin;
            float entry = 0.0;
            float exitDistance = 3.402823e+38;
            for (int axis = 0; axis < 3; axis++)
            {
                if (rayDirection[axis] == 0.0)
                {
                    if (rayOrigin[axis] < boxMin[axis] || rayOrigin[axis] > boxMax[axis])
                        return false;
                    continue;
                }
                float a = (boxMin[axis] - rayOrigin[axis]) / rayDirection[axis];
                float b = (boxMax[axis] - rayOrigin[axis]) / rayDirection[axis];
                entry = max(entry, min(a, b));
                exitDistance = min(exitDistance, max(a, b));
                if (exitDistance < entry) return false;
            }
            distance = entry;
            return true;
        }

        // 每条调用线程只保留一个私有遍历栈，避免驱动内联每处射线查询时复制局部数组。
        // 硬件查询先完成编辑区求交，再走 Ray Query，不会与软件 BVH 同时使用栈。
        #ifndef P_SOFT_BVH_STACK
        #define P_SOFT_BVH_STACK 32
        #endif
        ivec2 stack[P_SOFT_BVH_STACK];
        int stackNodes[64];

        // 编辑笔划期间加速结构停留在笔划开始时的版本，笔划改动全部落在编辑区域内，
        // 因此区域内改由当前工作集的软件 BVH 求交，区域外的几何和加速结构完全一致。
        // 这样拖动绘制时既能看到刚放下的方块，也不必每次提交都重建整份加速结构
        bool TraceRegionClosest(vec3 rayOrigin, vec3 rayDirection, out float closestDistance,
            out vec3 hitNormal, out vec4 hitColor, out uint hitFlags, out uint hitSlot,
            out ivec3 hitCell, out ivec3 hitExtent, bool ignoreTranslucent, float maxDistance, bool anyHit)
        {
            int stackSize = 1;
            stack[0] = ivec2(0, floatBitsToInt(0.0));
            closestDistance = maxDistance;
            hitNormal = vec3(0.0, 1.0, 0.0);
            hitColor = vec4(0.0);
            hitFlags = 0u;
            hitSlot = 0u;
            hitCell = ivec3(0);
            hitExtent = ivec3(1);
            int voxelCount = int(values[94]);
            int nodeCount = int(values[95]);
            vec3 regionOrigin = vec3(values[16], values[17], values[18]);
            vec3 editMin = vec3(values[P_EDIT_REGION_MIN_X], values[P_EDIT_REGION_MIN_Y], values[P_EDIT_REGION_MIN_Z]);
            vec3 editMax = vec3(values[P_EDIT_REGION_MAX_X], values[P_EDIT_REGION_MAX_Y], values[P_EDIT_REGION_MAX_Z]);
            // 冻结笔划时区域体素单独上传，这里直接遍历它：区域内格子数量很小，
            // 先用区域包围盒把射线之外的像素挡掉，再逐格求交
            // 冻结笔划的区域体素缓冲只存在于硬件变体，软件变体继续走 BVH 区域求交
            #ifdef P_HW_RT
            int regionCellCount = int(values[P_EDIT_REGION_CELL_COUNT]);
            if (regionCellCount > 0)
            {
                float regionDistance;
                vec3 regionNormal;
                if (!IntersectBox(rayOrigin, rayDirection, editMin, editMax, regionDistance, regionNormal, true))
                    return false;
                for (int index = 0; index < regionCellCount; index++)
                {
                    VoxelCell cell = editRegionCells[index];
                    if (cell.color.a <= 0.0) continue;
                    ivec3 packedExtent = ivec3(
                        max(cell.position.w & 0xFF, 1),
                        max((cell.position.w >> 8) & 0xFF, 1),
                        max((cell.position.w >> 16) & 0xFF, 1));
                    vec3 voxelMin = vec3(cell.position.xyz);
                    vec3 voxelMax = voxelMin + vec3(packedExtent);
                    float distance;
                    vec3 normal;
                    bool intersects = IntersectBox(rayOrigin, rayDirection, voxelMin, voxelMax,
                        distance, normal, !anyHit);
                    if (intersects && distance < closestDistance &&
                        !(ignoreTranslucent && (cell.metadata.x >> 16 & (values[P_SCENE_PREVIEW] > 0.5 && values[P_SLICE_GHOST] >= 0.0 ? 128u : 1u)) != 0u))
                    {
                        closestDistance = distance;
                        hitNormal = normal;
                        hitColor = cell.color;
                        hitFlags = (cell.metadata.x >> 16) | (cell.metadata.y != 0u ? 256u : 0u) |
                            (cell.metadata.z != 0u ? 512u : 0u);
                        hitSlot = cell.metadata.x & 0xFFFFu;
                        // 描边等后续逻辑按"相对工作集原点"的 hitCell 还原世界坐标，
                        // 区域缓冲存的是绝对世界坐标，这里换回同一口径
                        hitCell = ivec3(vec3(cell.position.xyz) - regionOrigin);
                        hitExtent = packedExtent;
                        if (anyHit && hitColor.a > 0.0) return true;
                    }
                }

                return hitColor.a > 0.0;
            }
            #endif
            while (stackSize > 0)
            {
                ivec2 pendingNode = stack[--stackSize];
                int nodeIndex = pendingNode.x;
                if (nodeIndex < 0 || nodeIndex >= nodeCount) continue;
                if (intBitsToFloat(pendingNode.y) > closestDistance) continue;
                BvhNode node = nodes[nodeIndex];
                if (node.links.x < 0)
                {
                    int endIndex = min(node.links.z + node.links.w, voxelCount);
                    for (int index = node.links.z; index < endIndex; index++)
                    {
                        VoxelCell cell = cells[index];
                        if (cell.color.a <= 0.0) continue;
                        ivec3 packedExtent = ivec3(
                            max(cell.position.w & 0xFF, 1),
                            max((cell.position.w >> 8) & 0xFF, 1),
                            max((cell.position.w >> 16) & 0xFF, 1));
                        vec3 voxelMin = regionOrigin + vec3(cell.position.xyz);
                        vec3 voxelMax = voxelMin + vec3(packedExtent);
                        // 只处理编辑区域内的格子，区域外交给加速结构
                        if (!all(greaterThan(voxelMax, editMin)) || !all(lessThan(voxelMin, editMax))) continue;
                        float distance;
                        vec3 normal;
                        bool intersects = IntersectBox(rayOrigin, rayDirection, voxelMin, voxelMax,
                            distance, normal, !anyHit);
                        if (intersects &&
                            distance < closestDistance &&
                            !(ignoreTranslucent && (cell.metadata.x >> 16 & (values[P_SCENE_PREVIEW] > 0.5 && values[P_SLICE_GHOST] >= 0.0 ? 128u : 1u)) != 0u))
                        {
                            closestDistance = distance;
                            hitNormal = normal;
                            hitColor = cell.color;
                            hitFlags = (cell.metadata.x >> 16) | (cell.metadata.y != 0u ? 256u : 0u) |
                                (cell.metadata.z != 0u ? 512u : 0u);
                            hitSlot = cell.metadata.x & 0xFFFFu;
                            hitCell = cell.position.xyz;
                            hitExtent = packedExtent;
                            if (anyHit && hitColor.a > 0.0) return true;
                        }
                    }
                }
                else
                {
                    // 节点包围盒与编辑区域不重叠就整枝跳过，保证每条射线只多花很少遍历
                    vec3 nodeMin = regionOrigin + vec3(node.minimum.xyz);
                    vec3 nodeMax = regionOrigin + vec3(node.maximum.xyz);
                    if (!all(greaterThan(nodeMax, editMin)) || !all(lessThan(nodeMin, editMax))) continue;
                    if (stackSize + 2 <= P_SOFT_BVH_STACK)
                    {
                        float leftDistance;
                        float rightDistance;
                        bool leftHit = IntersectBounds(rayOrigin, rayDirection, regionOrigin, nodes[node.links.x], leftDistance) && leftDistance <= closestDistance;
                        bool rightHit = IntersectBounds(rayOrigin, rayDirection, regionOrigin, nodes[node.links.y], rightDistance) && rightDistance <= closestDistance;
                        if (leftHit && rightHit)
                        {
                            stack[stackSize++] = leftDistance < rightDistance
                                ? ivec2(node.links.y, floatBitsToInt(rightDistance))
                                : ivec2(node.links.x, floatBitsToInt(leftDistance));
                            stack[stackSize++] = leftDistance < rightDistance
                                ? ivec2(node.links.x, floatBitsToInt(leftDistance))
                                : ivec2(node.links.y, floatBitsToInt(rightDistance));
                        }
                        else if (leftHit) stack[stackSize++] = ivec2(node.links.x, floatBitsToInt(leftDistance));
                        else if (rightHit) stack[stackSize++] = ivec2(node.links.y, floatBitsToInt(rightDistance));
                    }
                }
            }
            return hitColor.a > 0.0;
        }

        #ifdef P_HW_RT
        // 仅在候选图元属于拖动实例时转换射线，静态场景无需读取拖动参数。
        void DragLocalRay(vec3 rayOrigin, vec3 rayDirection, out vec4 dragRotation,
            out vec3 dragLocalOrigin, out vec3 dragLocalDirection)
        {
            dragRotation = normalize(vec4(values[P_DRAG_ROT_X], values[P_DRAG_ROT_Y],
                values[P_DRAG_ROT_Z], values[P_DRAG_ROT_W]));
            vec3 dragPivot = vec3(values[P_DRAG_PIVOT_X], values[P_DRAG_PIVOT_Y], values[P_DRAG_PIVOT_Z]);
            vec3 dragOriginWorld = vec3(values[P_DRAG_ORIGIN_X], values[P_DRAG_ORIGIN_Y],
                values[P_DRAG_ORIGIN_Z]);
            vec3 dragTranslation = dragPivot + RotateVectorByQuaternion(dragOriginWorld - dragPivot,
                dragRotation) + vec3(values[P_DRAG_OFFSET_X], values[P_DRAG_OFFSET_Y],
                values[P_DRAG_OFFSET_Z]);
            dragLocalOrigin = InverseRotateVectorByQuaternion(rayOrigin - dragTranslation, dragRotation);
            dragLocalDirection = InverseRotateVectorByQuaternion(rayDirection, dragRotation);
        }
        #endif

        bool TraceClosestWithin(vec3 rayOrigin, vec3 rayDirection, out float closestDistance,
            out vec3 hitNormal, out vec4 hitColor, out uint hitFlags, out uint hitSlot,
            out ivec3 hitCell, out ivec3 hitExtent, bool ignoreTranslucent, float maxDistance, bool anyHit, bool preferContaining)
        {
            // 32 层私有栈对全部设备生效：工作集上限 250k 体素时 BVH 深度不超过 20。
            // 私有栈越短，编译器越不容易把它落到私有内存/scratch，AMD 上尤其明显
            int stackSize = 1;
            stack[0] = ivec2(0, floatBitsToInt(0.0));
            closestDistance = maxDistance;
            hitNormal = vec3(0.0, 1.0, 0.0);
            hitColor = vec4(0.0);
            hitFlags = 0u;
            hitSlot = 0u;
            hitCell = ivec3(0);
            hitExtent = ivec3(1);
            int voxelCount = int(values[94]);
            int nodeCount = int(values[95]);
            vec3 regionOrigin = vec3(values[16], values[17], values[18]);
            #ifdef P_HW_RT
            // 从根包围盒外进入时，候选三角形可以安全筛出受射线影响的体素；
            // 室内路径也可查询三角形，贴面、介质连续性、编辑和拖动仍走原边界逻辑。
            // 加速结构落后于当前工作集时（编辑笔划进行中）主射线并不整帧退回软件 BVH，
            // 而是先把笔划改动的编辑区域交给当前工作集的软件 BVH，区域外继续用加速结构
            // 区域回退与整帧硬件路径的边界精度略有差异，两种结果不混进同一次累积
            // 新画上去的方块先由区域软件求交负责，等加速结构重建后再交给硬件路径
            // 软件 BVH 因此只承担编辑区域，不再随加速结构滞后而覆盖整帧
            bool dragInstance = values[P_DRAG_INSTANCE_ACTIVE] > 0.5;
            if (!preferContaining && values[P_HW_RT_CURRENT] > 0.5 &&
                (dragInstance || (nodeCount > 0 && voxelCount > 0)))
            {
                // 拖动实例路径下静态世界可以是空的，此时没有根包围盒可判断，
                // 全部交给加速结构（只含拖动对象）求交
                bool outside = true;
                if (nodeCount > 0 && voxelCount > 0)
                {
                    vec3 rootMin = regionOrigin + vec3(nodes[0].minimum.xyz);
                    vec3 rootMax = regionOrigin + vec3(nodes[0].maximum.xyz);
                    outside = any(lessThan(rayOrigin, rootMin - vec3(0.001))) ||
                              any(greaterThan(rayOrigin, rootMax + vec3(0.001)));
                }
                // 静态体素盒的面都在整数网格上。远离网格面时，盒内起点可命中
                // 出口三角形，候选仍用 IntersectBox 计算距离和法线。
                vec3 gridOffset = abs(rayOrigin - round(rayOrigin));
                bool interiorRay = values[86] > 0.5 && !dragInstance &&
                    values[P_EDIT_REGION_ACTIVE] < 0.5 &&
                    all(greaterThan(gridOffset, vec3(0.0001)));
                if ((outside || interiorRay) && maxDistance > 0.0)
                {
                    bool editRegion = values[P_EDIT_REGION_ACTIVE] > 0.5;
                    vec3 editMin = vec3(values[P_EDIT_REGION_MIN_X], values[P_EDIT_REGION_MIN_Y], values[P_EDIT_REGION_MIN_Z]);
                    vec3 editMax = vec3(values[P_EDIT_REGION_MAX_X], values[P_EDIT_REGION_MAX_Y], values[P_EDIT_REGION_MAX_Z]);
                    if (editRegion && TraceRegionClosest(rayOrigin, rayDirection, closestDistance,
                            hitNormal, hitColor, hitFlags, hitSlot, hitCell, hitExtent,
                            ignoreTranslucent, maxDistance, anyHit) && anyHit)
                    {
                        return true;
                    }

                    float rayLimit = editRegion ? closestDistance : maxDistance;
                    int hardwareCount = int(values[P_HW_RT_CELL_COUNT]);
                    // 加速结构按其构建时的体素原点存放相对坐标，工作集原点此后可能改动
                    vec3 shadowOrigin = vec3(values[P_SHADOW_ORIGIN_X], values[P_SHADOW_ORIGIN_Y], values[P_SHADOW_ORIGIN_Z]);
                    rayQueryEXT query;
                    rayQueryInitializeEXT(query, shadowTopLevel, gl_RayFlagsNoOpaqueEXT, 0xFF,
                        rayOrigin - shadowOrigin, 0.0, rayDirection, rayLimit);
                    while (rayQueryProceedEXT(query))
                    {
                        if (rayQueryGetIntersectionTypeEXT(query, false) != gl_RayQueryCandidateIntersectionTriangleEXT) continue;
                        int index = rayQueryGetIntersectionPrimitiveIndexEXT(query, false) / 12;
                        // 实例 1 是正在拖动的对象：它的快照独立、局部原点独立，
                        // 世界位置 = 局部原点 + 局部格坐标 + 实例平移
                        uint instanceIndex = rayQueryGetIntersectionInstanceCustomIndexEXT(query, false);
                        bool dragHit = instanceIndex == 1u && values[P_DRAG_INSTANCE_ACTIVE] > 0.5;
                        VoxelCell candidate;
                        vec3 cellOrigin;
                        vec3 minimum;
                        if (dragHit)
                        {
                            int dragCount = int(values[P_DRAG_CELL_COUNT]);
                            if (index < 0 || index >= dragCount) continue;
                            candidate = hardwareDragCells[index];
                            cellOrigin = vec3(values[P_DRAG_ORIGIN_X], values[P_DRAG_ORIGIN_Y], values[P_DRAG_ORIGIN_Z]) +
                                vec3(values[P_DRAG_OFFSET_X], values[P_DRAG_OFFSET_Y], values[P_DRAG_OFFSET_Z]);
                            minimum = cellOrigin + vec3(candidate.position.xyz);
                        }
                        else
                        {
                            if (index < 0 || index >= hardwareCount) continue;
                            // 图元索引来自加速结构，必须读与它同序的体素快照；
                            // 编辑期间当前 cells[] 的顺序已经变化，不能按它取颜色
                            // 加速结构与工作集同版本时两者顺序一致，优先读当前 cells[]，
                            // 这样逐格选中标记与描边蒙版标记都能立即生效
                            candidate = editRegion ? hardwareCells[index] : cells[index];
                            cellOrigin = shadowOrigin;
                            minimum = shadowOrigin + vec3(candidate.position.xyz);
                        }
                        // 完全透明的格子不能占据最近命中，否则会挡住后方实体。
                        if (candidate.color.a <= 0.0) continue;
                        if (ignoreTranslucent && (candidate.metadata.x >> 16 & (values[P_SCENE_PREVIEW] > 0.5 && values[P_SLICE_GHOST] >= 0.0 ? 128u : 1u)) != 0u) continue;
                        ivec3 extent = ivec3(max(candidate.position.w & 0xFF,1),
                            max((candidate.position.w >> 8) & 0xFF,1), max((candidate.position.w >> 16) & 0xFF,1));
                        // 编辑区域内的几何由上面的软件求交负责，加速结构里的旧结果必须跳过
                        if (!dragHit && editRegion && all(greaterThan(minimum + vec3(extent), editMin)) &&
                            all(lessThan(minimum, editMax))) continue;
                        float distance; vec3 normal;
                        if (dragHit)
                        {
                            // 拖动实例的盒体在实例局部空间里仍是轴对齐的，
                            // 法线再转回世界空间供着色使用
                            vec4 dragRotation; vec3 dragLocalOrigin, dragLocalDirection;
                            DragLocalRay(rayOrigin, rayDirection, dragRotation, dragLocalOrigin, dragLocalDirection);
                            vec3 localMinimum = vec3(candidate.position.xyz);
                            if (!IntersectBox(dragLocalOrigin, dragLocalDirection, localMinimum,
                                    localMinimum + vec3(extent), distance, normal, !anyHit)) continue;
                            normal = RotateVectorByQuaternion(normal, dragRotation);
                        }
                        else if (!IntersectBox(rayOrigin, rayDirection, minimum, minimum + vec3(extent),
                                     distance, normal, !anyHit)) continue;
                        if (distance >= closestDistance) continue;
                        closestDistance = distance;
                        hitNormal = normal;
                        hitColor = candidate.color;
                        hitFlags = (candidate.metadata.x >> 16) | (candidate.metadata.y != 0u ? 256u : 0u) |
                            (candidate.metadata.z != 0u ? 512u : 0u);
                        hitSlot = candidate.metadata.x & 0xFFFFu;
                        // 加速结构的格坐标相对它自己的原点；描边与其它按 regionOrigin 计算的
                        // 逻辑需要统一到当前工作集原点，原点变化时加上差值
                        hitCell = candidate.position.xyz + ivec3(cellOrigin - regionOrigin);
                        hitExtent = extent;
                        // 必须提交交点：用 NoOpaque 只拿候选时，如果从不确认，
                        // 查询里就没有"已确定的最近命中"，遍历无法用最近距离收窄 tMax，
                        // 会把整棵树沿射线的全部候选三角形逐条吐出来——这正是硬件路径
                        // 反而比软件 BVH 慢的原因。确认后遍历才能提前剔除更远的节点。
                        rayQueryConfirmIntersectionEXT(query);
                        if (anyHit && hitColor.a > 0.0)
                        {
                            // 任意命中查询拿到第一个可接受交点就可以停止遍历
                            rayQueryTerminateEXT(query);
                            return true;
                        }
                    }
                    return hitColor.a > 0.0;
                }
            }
            #endif
            while (stackSize > 0)
            {
                ivec2 pendingNode = stack[--stackSize];
                int nodeIndex = pendingNode.x;
                if (nodeIndex < 0 || nodeIndex >= nodeCount) continue;
                if (intBitsToFloat(pendingNode.y) > closestDistance) continue;
                BvhNode node = nodes[nodeIndex];
                if (node.links.x < 0)
                {
                    int endIndex = min(node.links.z + node.links.w, voxelCount);
                    for (int index = node.links.z; index < endIndex; index++)
                    {
                        VoxelCell cell = cells[index];
                        if (cell.color.a <= 0.0) continue;
                        // position.w 打包盒体三维格数（各 8 位，0 兼容为 1），
                        // 贪心合并与 LOD 大块都以一个盒图元表达
                        ivec3 packedExtent = ivec3(
                            max(cell.position.w & 0xFF, 1),
                            max((cell.position.w >> 8) & 0xFF, 1),
                            max((cell.position.w >> 16) & 0xFF, 1));
                        vec3 voxelMin = regionOrigin + vec3(cell.position.xyz);
                        vec3 voxelMax = voxelMin + vec3(packedExtent);
                        float distance;
                        vec3 normal;
                        bool intersects = IntersectBox(rayOrigin, rayDirection, voxelMin, voxelMax,
                            distance, normal, !anyHit);
                        // 介质连续性查询要找起点所在盒，而不是最近的表面。
                        // 所在盒的出口可能比旁边盒的入口更远，按表面距离排序会制造假空气缝。
                        if (intersects && preferContaining && all(greaterThanEqual(rayOrigin, voxelMin)) &&
                            all(lessThan(rayOrigin, voxelMax))) distance = 0.0;
                        if (intersects &&
                            distance < closestDistance &&
                            !(ignoreTranslucent && (cell.metadata.x >> 16 & (values[P_SCENE_PREVIEW] > 0.5 && values[P_SLICE_GHOST] >= 0.0 ? 128u : 1u)) != 0u))
                        {
                            closestDistance = distance;
                            hitNormal = normal;
                            hitColor = cell.color;
                            hitFlags = (cell.metadata.x >> 16) | (cell.metadata.y != 0u ? 256u : 0u) |
                                (cell.metadata.z != 0u ? 512u : 0u);
                            hitSlot = cell.metadata.x & 0xFFFFu;
                            hitCell = cell.position.xyz;
                            hitExtent = packedExtent;
                            if (anyHit && hitColor.a > 0.0) return true;
                        }
                    }
                }
                else
                {
                    if (stackSize + 2 <= P_SOFT_BVH_STACK)
                    {
                        float leftDistance;
                        float rightDistance;
                        bool leftHit = IntersectBounds(rayOrigin, rayDirection, regionOrigin, nodes[node.links.x], leftDistance) && leftDistance <= closestDistance;
                        bool rightHit = IntersectBounds(rayOrigin, rayDirection, regionOrigin, nodes[node.links.y], rightDistance) && rightDistance <= closestDistance;
                        //先访问近节点，让最近命中尽早排除远节点
                        if (leftHit && rightHit)
                        {
                            stack[stackSize++] = leftDistance < rightDistance
                                ? ivec2(node.links.y, floatBitsToInt(rightDistance))
                                : ivec2(node.links.x, floatBitsToInt(leftDistance));
                            stack[stackSize++] = leftDistance < rightDistance
                                ? ivec2(node.links.x, floatBitsToInt(leftDistance))
                                : ivec2(node.links.y, floatBitsToInt(rightDistance));
                        }
                        else if (leftHit) stack[stackSize++] = ivec2(node.links.x, floatBitsToInt(leftDistance));
                        else if (rightHit) stack[stackSize++] = ivec2(node.links.y, floatBitsToInt(rightDistance));
                    }
                }
            }
            return hitColor.a > 0.0;
        }

        bool TraceClosestWithin(vec3 rayOrigin, vec3 rayDirection, out float closestDistance,
            out vec3 hitNormal, out vec4 hitColor, out uint hitFlags, out uint hitSlot,
            out ivec3 hitCell, out ivec3 hitExtent, bool ignoreTranslucent, float maxDistance, bool anyHit)
        {
            return TraceClosestWithin(rayOrigin, rayDirection, closestDistance, hitNormal,
                hitColor, hitFlags, hitSlot, hitCell, hitExtent, ignoreTranslucent, maxDistance, anyHit, false);
        }

        bool TraceClosest(vec3 rayOrigin, vec3 rayDirection, out float closestDistance,
            out vec3 hitNormal, out vec4 hitColor, out uint hitFlags, out uint hitSlot,
            out ivec3 hitCell, out ivec3 hitExtent, bool ignoreTranslucent, bool preferContaining)
        {
            return TraceClosestWithin(rayOrigin, rayDirection, closestDistance, hitNormal,
                hitColor, hitFlags, hitSlot, hitCell, hitExtent, ignoreTranslucent, 3.402823e+38, false, preferContaining);
        }

        bool TraceClosest(vec3 rayOrigin, vec3 rayDirection, out float closestDistance,
            out vec3 hitNormal, out vec4 hitColor, out uint hitFlags, out uint hitSlot,
            out ivec3 hitCell, out ivec3 hitExtent, bool ignoreTranslucent)
        {
            return TraceClosest(rayOrigin, rayDirection, closestDistance, hitNormal,
                hitColor, hitFlags, hitSlot, hitCell, hitExtent, ignoreTranslucent, false);
        }

        // 阴影遮挡查询只要“有没有更近的不透明命中”。
        // 和 TraceClosestWithin(anyHit=true) 的判定完全一致，但去掉 7 个 out 参数，
        // 避免每条阴影射线都把法线、颜色、槽位、格子等结果压进寄存器/私有内存
        bool TraceAnyHitOccluder(vec3 rayOrigin, vec3 rayDirection, float maxDistance)
        {
            int stackSize = 1;
            stack[0] = ivec2(0, floatBitsToInt(0.0));
            float closestDistance = maxDistance;
            int voxelCount = int(values[94]);
            int nodeCount = int(values[95]);
            vec3 regionOrigin = vec3(values[16], values[17], values[18]);
            while (stackSize > 0)
            {
                ivec2 pendingNode = stack[--stackSize];
                int nodeIndex = pendingNode.x;
                if (nodeIndex < 0 || nodeIndex >= nodeCount) continue;
                if (intBitsToFloat(pendingNode.y) > closestDistance) continue;
                BvhNode node = nodes[nodeIndex];
                if (node.links.x < 0)
                {
                    int endIndex = min(node.links.z + node.links.w, voxelCount);
                    for (int index = node.links.z; index < endIndex; index++)
                    {
                        VoxelCell cell = cells[index];
                        if (cell.color.a <= 0.0) continue;
                        // 阴影只被不透明体素遮挡，半透明格与完全透明格都放行
                        if ((cell.metadata.x >> 16 & 1u) != 0u) continue;
                        ivec3 packedExtent = ivec3(
                            max(cell.position.w & 0xFF, 1),
                            max((cell.position.w >> 8) & 0xFF, 1),
                            max((cell.position.w >> 16) & 0xFF, 1));
                        vec3 voxelMin = regionOrigin + vec3(cell.position.xyz);
                        vec3 voxelMax = voxelMin + vec3(packedExtent);
                        float distance;
                        vec3 normal;
                        if (IntersectBox(rayOrigin, rayDirection, voxelMin, voxelMax,
                            distance, normal, false) && distance < closestDistance)
                            return true;
                    }
                }
                else
                {
                    if (stackSize + 2 <= P_SOFT_BVH_STACK)
                    {
                        float leftDistance;
                        float rightDistance;
                        bool leftHit = IntersectBounds(rayOrigin, rayDirection, regionOrigin, nodes[node.links.x], leftDistance) && leftDistance <= closestDistance;
                        bool rightHit = IntersectBounds(rayOrigin, rayDirection, regionOrigin, nodes[node.links.y], rightDistance) && rightDistance <= closestDistance;
                        // 先访问近节点，让最近命中尽早排除远节点
                        if (leftHit && rightHit)
                        {
                            stack[stackSize++] = leftDistance < rightDistance
                                ? ivec2(node.links.y, floatBitsToInt(rightDistance))
                                : ivec2(node.links.x, floatBitsToInt(leftDistance));
                            stack[stackSize++] = leftDistance < rightDistance
                                ? ivec2(node.links.x, floatBitsToInt(leftDistance))
                                : ivec2(node.links.y, floatBitsToInt(rightDistance));
                        }
                        else if (leftHit) stack[stackSize++] = ivec2(node.links.x, floatBitsToInt(leftDistance));
                        else if (rightHit) stack[stackSize++] = ivec2(node.links.y, floatBitsToInt(rightDistance));
                    }
                }
            }
            return false;
        }

        bool TraceShadow(vec3 rayOrigin, vec3 rayDirection, float maxDistance)
        {
            // 场景窗口（编辑视口）按设计不渲染任何阴影：太阳、局部灯与天空遮挡全部视为无遮挡，
            // 只保留受光方向带来的明暗，方便看清模型结构
            if (values[P_SCENE_PREVIEW] > 0.5) return false;
            #ifdef P_HW_RT
            // 阴影只需要“是否有不透明遮挡”。硬件光追的加速结构用工作集相对坐标，
            // 因此射线起点先减去区域原点；命中图元号除以 12 得到体素索引，
            // 再按与 Compute 路径相同的规则跳过半透明格。
            // 索引与半透明标记都取加速结构同序快照：编辑期加速结构滞后时也不会错位
            // 加速结构按其构建时的体素原点存放相对坐标；工作集原点变化后仍要按原原点换算
            vec3 relativeOrigin = rayOrigin - vec3(values[P_SHADOW_ORIGIN_X],
                values[P_SHADOW_ORIGIN_Y], values[P_SHADOW_ORIGIN_Z]);
            int hardwareCount = int(values[P_HW_RT_CELL_COUNT]);
            rayQueryEXT query;
            rayQueryInitializeEXT(query, shadowTopLevel, gl_RayFlagsNoOpaqueEXT, 0xFF,
                relativeOrigin, 0.0, rayDirection, maxDistance);
            while (rayQueryProceedEXT(query))
            {
                if (rayQueryGetIntersectionTypeEXT(query, false) != gl_RayQueryCandidateIntersectionTriangleEXT)
                    continue;
                int cellIndex = rayQueryGetIntersectionPrimitiveIndexEXT(query, false) / 12;
                uint instanceIndex = rayQueryGetIntersectionInstanceCustomIndexEXT(query, false);
                bool dragHit = instanceIndex == 1u && values[P_DRAG_INSTANCE_ACTIVE] > 0.5;
                VoxelCell candidate;
                vec3 minimum;
                if (dragHit)
                {
                    int dragCount = int(values[P_DRAG_CELL_COUNT]);
                    if (cellIndex < 0 || cellIndex >= dragCount) continue;
                    candidate = hardwareDragCells[cellIndex];
                    minimum = vec3(values[P_DRAG_ORIGIN_X], values[P_DRAG_ORIGIN_Y], values[P_DRAG_ORIGIN_Z]) +
                        vec3(values[P_DRAG_OFFSET_X], values[P_DRAG_OFFSET_Y], values[P_DRAG_OFFSET_Z]) +
                        vec3(candidate.position.xyz);
                }
                else
                {
                    if (cellIndex < 0 || cellIndex >= hardwareCount) continue;
                    candidate = hardwareCells[cellIndex];
                    minimum = vec3(values[16], values[17], values[18]) + vec3(candidate.position.xyz);
                }
                if ((candidate.metadata.x >> 16 & 1u) != 0u || candidate.color.a <= 0.0) continue;
                ivec3 extent = ivec3(max(candidate.position.w & 255, 1),
                    max((candidate.position.w >> 8) & 255, 1), max((candidate.position.w >> 16) & 255, 1));
                float distance; vec3 normal;
                if (dragHit)
                {
                    vec4 dragRotation; vec3 dragLocalOrigin, dragLocalDirection;
                    DragLocalRay(rayOrigin, rayDirection, dragRotation, dragLocalOrigin, dragLocalDirection);
                    vec3 localMinimum = vec3(candidate.position.xyz);
                    if (IntersectBox(dragLocalOrigin, dragLocalDirection, localMinimum,
                        localMinimum + vec3(extent), distance, normal, false) &&
                        distance < maxDistance) return true;
                }
                else if (IntersectBox(rayOrigin, rayDirection, minimum, minimum + vec3(extent),
                             distance, normal, false) && distance < maxDistance) return true;
            }
            return false;
            #else
            // 遮挡专用遍历：语义与下面的 anyHit 查询一致，但不携带 7 个 out 参数
            return TraceAnyHitOccluder(rayOrigin, rayDirection, maxDistance);
            #endif
        }

        float Random(inout uint state);
        // 解析邻域光照要用到后面定义的色彩/天空函数；实时通道的前向声明让
        // 新函数可以紧挨着求交代码摆放，不必把整份着色器重排
        vec3 SrgbToLinear(vec3 color);
        vec3 Sky(vec3 rayDirection);

        // 太阳圆盘的切平面基。方向固定后基也固定，采样盘不会逐帧漂移；
        // 需要的随机/蓝噪声相位由调用方传入，三种阴影方案共用同一套几何。
        void SunDiskBasis(vec3 rayDirection, out vec3 tangent, out vec3 bitangent)
        {
            tangent = normalize(abs(rayDirection.y) < 0.9 ? cross(rayDirection, vec3(0.0, 1.0, 0.0))
                : cross(rayDirection, vec3(1.0, 0.0, 0.0)));
            bitangent = cross(rayDirection, tangent);
        }

        // 方案 A 出片优先：在太阳圆锥内按立体角做分层随机采样，
        // 方位由 RNG 给出。路径追踪按样本累积、实时通道按帧累积，单帧允许
        // 噪点，静止后收敛到正确半影；不追求单帧确定性。
        /* BLOCK_SEA */
        /* SUN_DEPTH */

        float SunVisibilityProgressive(vec3 rayOrigin, vec3 tangent, vec3 bitangent,
            vec3 rayDirection, float softness, int sampleCount, float maxDistance, inout uint state)
        {
            float visible = 0.0;
            float rotation = 6.28318530718 * Random(state);
            for (int index = 0; index < 16; index++)
            {
                if (index >= sampleCount) break;
                // softness 保持旧参数的 tan(角半径) 含义，改为均匀立体角采样。
                float cosMax = inversesqrt(1.0 + softness * softness);
                float cosTheta = mix(1.0, cosMax, (float(index) + Random(state)) / float(sampleCount));
                float sinTheta = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
                float angle = rotation + 6.28318530718 * Random(state);
                vec3 sampleDirection = rayDirection * cosTheta +
                    sinTheta * (tangent * cos(angle) + bitangent * sin(angle));
                visible += TraceShadow(rayOrigin, sampleDirection, maxDistance) ? 0.0 : 1.0;
            }
            return visible / float(sampleCount);
        }

        // 方案 B/C 的确定性圆盘面积积分：Vogel 螺旋在单位圆内近似均匀铺开，
        // 每像素相位由伪随机序列旋转，相邻像素的残余量化被打散成细颗粒，
        // 由收尾通道的联合双边降噪抹平；相位不含帧号，静止画面逐帧一致。
        float SunVisibilityArea(vec3 rayOrigin, vec3 tangent, vec3 bitangent,
            vec3 rayDirection, float softness, int sampleCount, float maxDistance, float phase)
        {
            float visible = 0.0;
            for (int index = 0; index < 64; index++)
            {
                if (index >= sampleCount) break;
                float radius = sqrt((float(index) + 0.5) / float(sampleCount));
                float angle = phase + float(index) * 2.39996322973;
                vec3 sampleDirection = normalize(rayDirection + softness *
                    (tangent * (cos(angle) * radius) + bitangent * (sin(angle) * radius)));
                visible += TraceShadow(rayOrigin, sampleDirection, maxDistance) ? 0.0 : 1.0;
            }
            return visible / float(sampleCount);
        }

        // 实时通道与路径追踪共用的太阳软阴影入口。方案：
        // 0 渐进圆锥采样，1 屏幕空间半影重建，2 PCSS 太阳深度图。
        // 无有效导引或超出贴图时回退直接太阳采样。
        // 质量档位 1~8 在参数层展开成 2~16 条射线的预算。
        float TraceSoftShadow(vec3 rayOrigin, vec3 surfaceNormal, vec3 rayDirection, float maxDistance, inout uint state)
        {
            // 场景窗口不渲染任何阴影，直接返回完全受光，省掉整段采样循环
            if (values[P_SCENE_PREVIEW] > 0.5) return 1.0;
            // 太阳贴图只记录场景模型，方块浪峰的遮挡从当前时刻的列高补入。
            if (values[P_WATER_BLOCK_SIZE] > 0.5 && rayDirection.y > 0.0 &&
                rayOrigin.y <= values[145] + values[P_WATER_BLOCK_SIZE]*values[P_WATER_BLOCK_LAYERS])
            {
                vec3 seaNormal;
                vec2 seaColumn;
                if (SeaIntersection(rayOrigin,rayDirection,maxDistance,seaNormal,seaColumn) < maxDistance) return 0.0;
            }
            float softness = max(values[31], 0.0);
            if (softness <= 0.0001)
                return TraceShadow(rayOrigin, rayDirection, maxDistance) ? 0.0 : 1.0;
            vec3 configuredSunDirection = normalize(vec3(values[24], values[25], values[26]));
            if (int(values[P_SUN_METHOD] + 0.5) == 2 && values[P_SUN_MAP_RADIUS] > 0.0 &&
                dot(rayDirection, configuredSunDirection) > 0.99999)
            {
                float mapped = SunPcss(rayOrigin, surfaceNormal, rayDirection, maxDistance);
                if (mapped >= 0.0) return mapped;
            }
            int budget = clamp(int(values[32]), 2, 16);
            // 路径追踪每个着色点都要做直接光，保留旧上限避免反弹成本翻倍
            bool pathMode = values[86] > 0.5;
            if (pathMode) budget = min(budget, 8);
            if (budget <= 1)
                return TraceShadow(rayOrigin, rayDirection, maxDistance) ? 0.0 : 1.0;

            vec3 tangent;
            vec3 bitangent;
            SunDiskBasis(rayDirection, tangent, bitangent);
            int method = int(values[P_SUN_METHOD] + 0.5);
            if (method == 0)
                return SunVisibilityProgressive(rayOrigin, tangent, bitangent, rayDirection, softness,
                    budget, maxDistance, state);

            float phase = 6.28318530718 * Random(state);
            if (method == 1)
            {
                vec3 configuredSun = normalize(vec3(values[24], values[25], values[26]));
                // 重建只对应太阳直射方向；镜面闪光等其他方向必须单独求交。
                float reconstructed = values[P_SUN_RECONSTRUCTION_AVAILABLE] > 0.5 && values[115] < 0.5 && dot(rayDirection, configuredSun) > 0.99999
                    ? ReconstructedSun(rayOrigin, surfaceNormal) : -1.0;
                if (reconstructed >= 0.0) return reconstructed;
                // 屏外、水面或反射折射点没有可信导引，用均匀太阳盘采样避免随机样本扎堆。
                return SunVisibilityArea(rayOrigin, tangent, bitangent, rayDirection, softness,
                    budget, maxDistance, phase);
            }
            return SunVisibilityArea(rayOrigin, tangent, bitangent, rayDirection, softness,
                clamp(budget, 3, 12), maxDistance, phase);
        }

        float gFirstExitSample;

        // 非偏振介质菲涅尔。由真实入射角和折射率求 s、p 两个偏振分量的平均反射率。
        // 以几何临界角判断全反射，不允许材质高光倍率使内部射线穿出临界面。
        float DielectricReflectance(float cosIncident, float eta, float specularScale)
        {
            float ci = clamp(cosIncident, 0.0, 1.0);
            float sinTransmitted2 = eta * eta * (1.0 - ci * ci);
            if (sinTransmitted2 >= 1.0) return 1.0;
            float ct = sqrt(1.0 - sinTransmitted2);
            float rs = (eta * ci - ct) / max(eta * ci + ct, 1e-7);
            float rp = (ci - eta * ct) / max(ci + eta * ct, 1e-7);
            float f = 0.5 * (rs * rs + rp * rp);
            return clamp(f * (specularScale >= 0.0 ? specularScale : 1.0), 0.0, 1.0);
        }

        // 盒只是 BVH 的压缩单元。沿入射面法线测量连续同材质的厚度，
        // 不让相机角度、掠过棱角的短弦或一格宽的分块改变实心玻璃的分类。
        bool IsThinGlass(vec3 point, vec3 normal, ivec3 cell, ivec3 extent,
            uint slot, vec4 color, float limit)
        {
            if (limit < 1.0) return false;
            vec3 axis = abs(normal);
            float thickness = dot(vec3(extent), axis);
            if (thickness > limit) return false;
            vec3 regionOrigin = vec3(values[16], values[17], values[18]);
            vec3 boxMin = regionOrigin + vec3(cell);
            vec3 boxMax = boxMin + vec3(extent);
            // 固定切向坐标到同一体素列的中心，规避刚好落在内部网格面上的舍入。
            vec3 column = floor(clamp(point, boxMin, boxMax - 0.5)) + 0.5;
            for (int stepIndex = 0; stepIndex < 16; ++stepIndex)
            {
                vec3 probe = column * (1.0 - axis)
                    + axis * mix(boxMax, boxMin, greaterThan(normal, vec3(0.0))) - normal * 0.5;
                float distance;
                vec3 nextNormal;
                vec4 nextColor;
                uint nextFlags, nextSlot;
                ivec3 nextCell, nextExtent;
                if (!TraceClosestWithin(probe, -normal, distance, nextNormal, nextColor,
                    nextFlags, nextSlot, nextCell, nextExtent, false, 0.001, false, true)
                    || distance > 0.0 || (nextFlags & 1u) == 0u || nextSlot != slot
                    || any(greaterThan(abs(nextColor - color), vec4(0.001)))) return true;
                thickness += dot(vec3(nextExtent), axis);
                if (thickness > limit) return false;
                boxMin = regionOrigin + vec3(nextCell);
                boxMax = boxMin + vec3(nextExtent);
            }
            return false;
        }

        // 一段射线在 BVH 盒内的真实弦长。入射和背面命中只计一次，沿原方向推进到出口。
        float GlassChord(vec3 origin, vec3 direction, ivec3 cell, ivec3 extent,
            float hitDistance, vec3 hitNormal, out float exitDistance)
        {
            vec3 boxMin = vec3(values[16], values[17], values[18]) + vec3(cell);
            vec3 farFace = mix(boxMin, boxMin + vec3(extent), greaterThan(direction, vec3(0.0)));
            vec3 travel = mix(vec3(3.402823e+38),
                abs(farFace - origin) / max(abs(direction), vec3(1e-8)),
                greaterThan(abs(direction), vec3(1e-8)));
            exitDistance = max(hitDistance, min(min(travel.x, travel.y), travel.z));
            return dot(hitNormal, direction) > 0.0 ? exitDistance : exitDistance - hitDistance;
        }

        vec3 GlassExtinction(MaterialSlotData mat, vec3 albedo, float alpha)
        {
            vec3 absorbColor = mat.absorption.w > 0.5
                ? SrgbToLinear(clamp(mat.absorption.rgb, vec3(0.0), vec3(1.0))) : albedo;
            float opacity = clamp(mat.optics.z >= 0.0 ? mat.optics.z : alpha, 0.0, 1.0);
            float stepScale = mat.scalars.w >= 0.0 ? mat.scalars.w : 1.0;
            return opacity * (max(values[81], 0.0) * 0.25 * stepScale *
                (vec3(1.0) - clamp(absorbColor, vec3(0.0), vec3(1.0)) + vec3(0.1)) + vec3(max(mat.haze.w, 0.0)));
        }

        // 玻璃界面反射：优先追踪真实场景，未命中才回退天空。
        // 支持最多 N 段反射（金属表面可继续反射）、发光体反射与环境光遮挡权重。
        vec3 GlassSceneReflection(vec3 rayOrigin, vec3 rayDirection, inout uint state, int maxSegments)
        {
            vec3 accumulated = vec3(0.0);
            vec3 weight = vec3(1.0);
            vec3 origin = rayOrigin;
            vec3 direction = rayDirection;
            float ambientWeight = values[P_GLASS_REFLECTION_AMBIENT];
            float occlusionWeight = values[P_GLASS_REFLECTION_OCCLUSION];
            bool reflectEmissive = values[P_GLASS_REFLECTION_EMISSIVE] > 0.5;
            vec3 sunDirection = normalize(vec3(values[24], values[25], values[26]));
            int metalSegments = 0;
            for (int segment = 0; segment < maxSegments + 8; segment++)
            {
                float distance;
                vec3 normal;
                vec4 color;
                uint flags;
                uint slot;
                ivec3 cell;
                ivec3 extent;
                if (!TraceClosest(origin + direction * 0.002, direction, distance, normal, color,
                        flags, slot, cell, extent, false))
                {
                    accumulated += weight * Sky(direction);
                    break;
                }
                vec3 hitPoint = origin + direction * (distance + 0.002);
                MaterialSlotData mat = materialSlots[int(slot)];
                vec3 albedo = SrgbToLinear(clamp(color.rgb, vec3(0.0), vec3(1.0)));
                bool translucent = (flags & 1u) != 0u;
                // 反射进发光体时按自发光强度计入，否则按天空近似
                if ((flags & 2u) != 0u && reflectEmissive)
                {
                    float emissionScale = mat.scalars.z >= 0.0 ? mat.scalars.z : 1.0;
                    accumulated += weight * albedo * min(values[80] * emissionScale, 8.0);
                    break;
                }
                if (translucent)
                {
                    // 次级反射遇到另一块玻璃时作直线透射近似，不能把它当作天空。
                    float exitDistance;
                    float chord = GlassChord(origin + direction * 0.002, direction, cell, extent,
                        distance, normal, exitDistance);
                    weight *= exp(-GlassExtinction(mat, albedo, color.a) * chord);
                    origin += direction * (exitDistance + 0.002);
                    continue;
                }
                if (dot(normal, direction) > 0.0) normal = -normal;
                // 遮挡近似：在反射点半球方向探测两条例外射线，按遮挡比例压暗环境项
                float blocked = 0.0;
                if (occlusionWeight > 0.001)
                {
                    vec3 upHint = abs(normal.y) < 0.9 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0);
                    vec3 probeA = normalize(normal + upHint);
                    vec3 probeB = normalize(normal + cross(normal, upHint));
                    vec3 probeOrigin = hitPoint + normal * 0.002;
                    blocked += TraceAnyHitOccluder(probeOrigin, probeA, 16.0) ? 0.5 : 0.0;
                    blocked += TraceAnyHitOccluder(probeOrigin, probeB, 16.0) ? 0.5 : 0.0;
                }
                float sunVisibility = values[33] > 0.5 && dot(normal, sunDirection) > 0.0
                    ? TraceSoftShadow(hitPoint + normal * 0.002, normal, sunDirection, 10000.0, state)
                    : 0.0;
                vec3 sun = vec3(values[28], values[29], values[30]) * values[27] *
                    max(dot(normal, sunDirection), 0.0) * sunVisibility;
                vec3 ambient = (vec3(values[43]) * ambientWeight + vec3(0.02)) *
                    (1.0 - clamp(blocked * occlusionWeight, 0.0, 1.0));
                accumulated += weight * albedo * (sun + ambient);
                // 金属表面视为镜面，继续下一段反射；其他材质到此结束
                bool isMetal = mat.scalars.y > 0.5;
                if (!isMetal || ++metalSegments >= maxSegments) break;
                weight *= albedo;
                origin = hitPoint;
                direction = normalize(reflect(direction, normal));
            }
            return accumulated;
        }

        // 透射阴影：沿太阳方向穿过半透明体素时按 Beer 吸收累积颜色，
        // 命中不透明体素即视为被遮挡；步数上限防止穿过多层介质时开销失控
        vec3 TraceShadowTransmission(vec3 rayOrigin, vec3 rayDirection, float maxDistance)
        {
            vec3 tint = vec3(1.0);
            vec3 cursor = rayOrigin;
            for (int step = 0; step < 8; step++)
            {
                float distance;
                vec3 normal;
                vec4 color;
                uint flags;
                uint slot;
                ivec3 cell;
                ivec3 extent;
                if (!TraceClosest(cursor, rayDirection, distance, normal, color, flags, slot, cell, extent, false))
                    return tint;
                if (distance > maxDistance) return tint;
                // 不透明遮挡已由太阳圆盘采样计算。中心射线只累积玻璃透射色，
                // 否则中心被挡时会把整个半影再次乘成黑色。
                if ((flags & 1u) == 0u) return tint;
                MaterialSlotData mat = materialSlots[int(slot)];
                vec3 sigma = GlassExtinction(mat, SrgbToLinear(clamp(color.rgb, 0.0, 1.0)), color.a);
                float exitDistance;
                float chord = GlassChord(cursor, rayDirection, cell, extent, distance, normal, exitDistance);
                tint *= exp(-sigma * max(0.0, chord - max(0.0, exitDistance - maxDistance)));
                if (exitDistance >= maxDistance) return tint;
                maxDistance -= exitDistance + 0.002;
                cursor += rayDirection * (exitDistance + 0.002);
                if (max(max(tint.r, tint.g), tint.b) < 0.01) return vec3(0.0);
            }
            return tint;
        }

        // 用光滑核在长方体上的解析积分替代逐点查询。沿表面法线仅接收外侧半空间；
        // 三个轴的积分可分离，相同材质的合并盒或离散格给出相同的占用权重。
        float RealtimeBoxWeight(vec3 lo, vec3 hi, vec3 axis, float radius)
        {
            vec3 low = -(1.0 - axis) * radius;
            vec3 integral = smoothstep(-radius, radius, max(hi, low)) -
                smoothstep(-radius, radius, max(lo, low));
            return 2.0 * integral.x * integral.y * integral.z;
        }

        void RealtimeVoxelEnvironment(vec3 hitPoint, vec3 normal, vec3 sky,
            out float visibility, out vec3 bounce)
        {
            // 方块面取实际法线；连续水面取水平截面，避免波峰运动引起轴向切换。
            vec3 n = max(max(abs(normal.x), abs(normal.y)), abs(normal.z)) > 0.99999
                ? round(normal) : vec3(0.0, 1.0, 0.0);
            vec3 axis = abs(n);
            vec3 flip = min(n, vec3(0.0));
            float aoRadius = 1.05 + 1.35 * clamp(values[P_AO_SAMPLES] / 64.0, 0.0, 1.0);
            float giRadius = 1.5 + 2.5 * clamp(values[P_VOXEL_INDIRECT_SAMPLES] / 32.0, 0.0, 1.0);
            bool ao = values[P_AO_ENABLED] > 0.5;
            bool gi = values[P_VOXEL_INDIRECT_STRENGTH] > 0.0001;
            float radius = max(ao ? aoRadius : 0.0, gi ? giRadius : 0.0);
            vec3 point = hitPoint - vec3(values[16], values[17], values[18]);
            vec3 regionMin = point - (1.0 - max(n, vec3(0.0))) * radius;
            vec3 regionMax = point + (1.0 + flip) * radius;
            int voxelCount = int(values[94]);
            int nodeCount = int(values[95]);
            float covered = 0.0;
            float occupied = 0.0;
            vec3 reflected = vec3(0.0);
            vec3 emitted = vec3(0.0);
            // 只遍历一次近场节点，同时积分接触阴影和范围较大的漫反射。
            int stackSize = 1;
            stackNodes[0] = 0;
            while (stackSize > 0)
            {
                int nodeIndex = stackNodes[--stackSize];
                if (nodeIndex < 0 || nodeIndex >= nodeCount) continue;
                BvhNode node = nodes[nodeIndex];
                if (any(greaterThanEqual(vec3(node.minimum.xyz), regionMax)) ||
                    any(lessThanEqual(vec3(node.maximum.xyz), regionMin))) continue;
                if (node.links.x >= 0)
                {
                    if (stackSize + 2 <= 64)
                    {
                        stackNodes[stackSize++] = node.links.x;
                        stackNodes[stackSize++] = node.links.y;
                    }
                    continue;
                }
                int endIndex = min(node.links.z + node.links.w, voxelCount);
                for (int index = max(node.links.z, 0); index < endIndex; index++)
                {
                    VoxelCell cell = cells[index];
                    uint flags = cell.metadata.x >> 16;
                    if (cell.color.a <= 0.0 || (flags & 1u) != 0u) continue;
                    vec3 lo = vec3(cell.position.xyz);
                    vec3 hi = lo + vec3(max(cell.position.w & 255, 1),
                        max((cell.position.w >> 8) & 255, 1), max((cell.position.w >> 16) & 255, 1));
                    if (any(greaterThanEqual(lo, regionMax)) || any(lessThanEqual(hi, regionMin))) continue;
                    lo -= point;
                    hi -= point;
                    vec3 offset = (lo + hi) * flip;
                    if (ao) covered += RealtimeBoxWeight(lo + offset, hi + offset, axis, aoRadius);
                    if (!gi) continue;
                    float weight = RealtimeBoxWeight(lo + offset, hi + offset, axis, giRadius);
                    if (weight <= 0.0) continue;
                    occupied += weight;
                    MaterialSlotData mat = materialSlots[int(cell.metadata.x & 0xFFFFu)];
                    vec3 albedo = SrgbToLinear(clamp(cell.color.rgb, vec3(0.0), vec3(1.0)));
                    float metal = clamp(mat.scalars.y >= 0.0 ? mat.scalars.y : values[74], 0.0, 1.0);
                    reflected += albedo * (weight * (1.0 - metal));
                    if ((flags & 2u) != 0u && weight > 0.0001)
                    {
                        // 灯体透过邻域核会穿墙。只对实际参与补光的灯查询最近可见点，
                        // TraceShadow 使用独立的射线栈，不改写当前包围体遍历栈。
                        vec3 toward = clamp(n * 0.05, lo, hi) - n * 0.002;
                        float distance = length(toward);
                        if (distance > 0.004 && TraceShadow(hitPoint + n * 0.002, toward / distance, distance - 0.002))
                            continue;
                        float scale = mat.scalars.z >= 0.0 ? mat.scalars.z : 1.0;
                        emitted += albedo * weight * clamp(values[80] * scale, 0.0, 6.0);
                    }
                }
            }
            visibility = clamp(1.0 - covered, 0.0, 1.0);
            // 近场有遮挡时由邻面反照率夺取相应天光份额，不把暗室中的彩墙当作灯体。
            bounce = sky * (0.35 * max(1.0 - occupied, 0.0)) +
                reflected * (sky * 0.52 + vec3(0.045)) + emitted;
        }

        uint Hash(uint value)
        {
            value ^= value >> 16;
            value *= 0x7feb352du;
            value ^= value >> 15;
            value *= 0x846ca68bu;
            return value ^ (value >> 16);
        }

        float Random(inout uint state)
        {
            state = Hash(state + 0x9e3779b9u);
            return float(state & 0x00ffffffu) / 16777216.0;
        }

        vec3 CosineHemisphere(vec3 normal, inout uint state)
        {
            float radius = sqrt(Random(state));
            float angle = 6.28318530718 * Random(state);
            vec3 tangent = normalize(abs(normal.y) < 0.9 ? cross(normal, vec3(0.0, 1.0, 0.0))
                : cross(normal, vec3(1.0, 0.0, 0.0)));
            vec3 bitangent = cross(normal, tangent);
            return normalize(tangent * (cos(angle) * radius) + bitangent * (sin(angle) * radius)
                + normal * sqrt(max(0.0, 1.0 - radius * radius)));
        }

        // 面板中的天空颜色按 sRGB 显示值保存，参与光照前必须转为线性空间；
        // 环境贴图由 SetEnvironment 明确按线性 RGB 上传，因此不经过此转换。
        vec3 SrgbToLinear(vec3 color)
        {
            vec3 low = color / 12.92;
            vec3 high = pow((color + 0.055) / 1.055, vec3(2.4));
            return mix(low, high, step(vec3(0.04045), color));
        }

        // 场景预览的反色描边权重：逐样本累积后取平均，最后由 PostProcess 在显示空间反色，
        // 与 MC 准星的反色叠加同一思路（输出像素 = 1 - 最终显示色），而不是按面色调互补色
        float gSceneOutlineMask = 0.0;

        vec3 Sky(vec3 rayDirection)
        {
            if (values[104] > 0.5)
            {
                int envWidth = int(values[105]);
                int envHeight = int(values[106]);
                float u = atan(rayDirection.x, -rayDirection.z) / 6.28318530718 + 0.5;
                float v = acos(clamp(rayDirection.y, -1.0, 1.0)) / 3.14159265359;
                float fx = u * float(envWidth) - 0.5;
                float fy = v * float(envHeight) - 0.5;
                int x0 = int(floor(fx));
                int y0 = int(floor(fy));
                vec2 blend = vec2(fx - float(x0), fy - float(y0));
                int x0w = ((x0 % envWidth) + envWidth) % envWidth;
                int x1w = ((x0 + 1) % envWidth + envWidth) % envWidth;
                int y0c = clamp(y0, 0, envHeight - 1);
                int y1c = clamp(y0 + 1, 0, envHeight - 1);
                vec3 c00 = envTexels[y0c * envWidth + x0w].rgb;
                vec3 c10 = envTexels[y0c * envWidth + x1w].rgb;
                vec3 c01 = envTexels[y1c * envWidth + x0w].rgb;
                vec3 c11 = envTexels[y1c * envWidth + x1w].rgb;
                vec3 sampled = mix(mix(c00, c10, blend.x), mix(c01, c11, blend.x), blend.y);
                return sampled * max(values[107], 0.0);
            }

            vec3 skyTop = SrgbToLinear(clamp(vec3(values[40], values[41], values[42]),
                vec3(0.0), vec3(1.0)));
            vec3 skyHorizon = SrgbToLinear(clamp(vec3(values[44], values[45], values[46]),
                vec3(0.0), vec3(1.0)));
            vec3 sky = mix(skyHorizon, skyTop, clamp(rayDirection.y * 0.5 + 0.5, 0.0, 1.0));
            return sky * max(values[43], 0.0) + vec3(values[47] * 0.08, values[47] * 0.06, values[47] * 0.03);
        }

        // ================= 全局雾 / 参与介质 =================
        // 密度模型参考 Inigo Quilez 的解析指数高度雾积分与 UE/Crytek 的
        // ExponentialHeightFog；散射项参考 Frostbite 的单次内散射模型与 PBRT 的
        // 透射率重要性采样。实时通道使用确定性解析积分（可选抖动步进求体积阴影），
        // 路径追踪则对每一个弹射段做 Beer–Lambert 消光与单次散射估计，
        // 因此间接光、自发光和镜面反射穿过雾时也会被正确衰减。

        float FogNoiseHash(vec3 cell)
        {
            uint h = uint(int(cell.x)) * 1973u + uint(int(cell.y)) * 9277u
                + uint(int(cell.z)) * 26699u + 0x68bc21ebu;
            return float(Hash(h) & 0x00ffffffu) / 16777216.0;
        }

        // 三维值噪声：沿风向与时间漂移，让雾团有空间起伏而不产生帧间闪烁
        float FogDensityScale(vec3 point)
        {
            float strength = clamp(values[P_FOG_NOISE_STRENGTH], 0.0, 1.0);
            if (strength <= 0.0) return 1.0;
            float windAngle = radians(values[P_WEATHER_WIND_DIRECTION]);
            vec2 wind = vec2(cos(windAngle), sin(windAngle)) * values[P_WEATHER_WIND_STRENGTH];
            float drift = values[P_WEATHER_TIME] * values[P_FOG_NOISE_SPEED];
            vec3 p = (point - vec3(wind.x, 0.0, wind.y) * drift) * max(values[P_FOG_NOISE_SCALE], 0.0001);
            p.y /= values[P_FOG_STRETCH];
            p += vec3((uint(values[P_FOG_SEED])*uvec3(2654435761u,2246822519u,3266489917u)) >> 16u)/64.0;
            vec3 cell = floor(p);
            vec3 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            float n000 = FogNoiseHash(cell);
            float n100 = FogNoiseHash(cell + vec3(1.0, 0.0, 0.0));
            float n010 = FogNoiseHash(cell + vec3(0.0, 1.0, 0.0));
            float n110 = FogNoiseHash(cell + vec3(1.0, 1.0, 0.0));
            float n001 = FogNoiseHash(cell + vec3(0.0, 0.0, 1.0));
            float n101 = FogNoiseHash(cell + vec3(1.0, 0.0, 1.0));
            float n011 = FogNoiseHash(cell + vec3(0.0, 1.0, 1.0));
            float n111 = FogNoiseHash(cell + vec3(1.0, 1.0, 1.0));
            float noise = mix(mix(mix(n000, n100, f.x), mix(n010, n110, f.x), f.y),
                mix(mix(n001, n101, f.x), mix(n011, n111, f.x), f.y), f.z);
            return max(0.0, 1.0 + (noise - 0.5) * 2.0 * strength);
        }

        // 世界点的消光系数 σt = σ0 · exp(-b·(y - 基准高度)) · 噪声
        float FogSigmaAt(vec3 point)
        {
            float sigma = max(values[P_FOG_DENSITY], 0.0);
            if (sigma <= 0.0) return 0.0;
            float b = max(values[P_FOG_HEIGHT_FALLOFF], 0.0);
            if (b > 0.000001)
            {
                float height = (point.y - values[P_FOG_HEIGHT]) * b;
                sigma *= exp(-clamp(height, -2.0, 32.0));
            }
            return sigma * FogDensityScale(point);
        }

        // 沿射线 [t0,t1] 对指数高度密度做解析积分（Inigo Quilez / Crytek）。
        // 噪声以三点平均的整体乘子参与，保证解析路径零方差、无条带。
        float FogOpticalDepth(vec3 ro, vec3 rd, float t0, float t1)
        {
            if (t1 <= t0) return 0.0;
            float sigma = max(values[P_FOG_DENSITY], 0.0);
            if (sigma <= 0.0) return 0.0;
            float scale = 1.0;
            if (values[P_FOG_NOISE_STRENGTH] > 0.0)
            {
                vec3 mid = ro + rd * (t0 + t1) * 0.5;
                scale = (FogDensityScale(ro + rd * t0) + 4.0 * FogDensityScale(mid)
                    + FogDensityScale(ro + rd * t1)) / 6.0;
            }
            float segmentLength = t1 - t0;
            float b = max(values[P_FOG_HEIGHT_FALLOFF], 0.0);
            if (b <= 0.000001) return sigma * scale * segmentLength;
            float h0 = (ro.y - values[P_FOG_HEIGHT]) * b;
            float k = b * rd.y;
            float base = sigma * scale * exp(-clamp(h0, -2.0, 32.0));
            float x = -k * segmentLength;
            // (exp(x)-1)/x 的小量展开，避免 0/0 与除零
            float ratio = abs(x) < 0.01
                ? 1.0 + x * 0.5 + x * x / 6.0
                : (exp(clamp(x, -20.0, 20.0)) - 1.0) / x;
            float start = exp(clamp(-k * t0, -20.0, 20.0));
            return max(0.0, base * segmentLength * ratio * start);
        }

        float FogLimitDistance(float hitDistance)
        {
            float limit = values[P_FOG_VIEW_DISTANCE];
            return limit > 0.0 ? min(hitDistance, limit) : hitDistance;
        }

        float FogSkyDistance()
        {
            float limit = values[P_FOG_VIEW_DISTANCE];
            if (limit > 0.0) return limit;
            return min(4096.0, 3.0 / max(values[P_FOG_DENSITY], 0.00001));
        }

        // 归一化的 Henyey–Greenstein 相函数
        float FogPhase(float cosTheta)
        {
            float g = clamp(values[P_FOG_ANISOTROPY], -0.95, 0.95);
            float g2 = g * g;
            float denominator = max(1.0 + g2 - 2.0 * g * cosTheta, 0.0001);
            return (1.0 - g2) / (12.566370614 * denominator * sqrt(denominator));
        }

        // 相对各向同性散射的增益，限幅避免正对太阳时过曝
        float FogPhaseGain(vec3 rd)
        {
            vec3 sunDirection = normalize(vec3(values[24], values[25], values[26]));
            return min(FogPhase(dot(rd, sunDirection)) * 12.566370614, 8.0);
        }

        // 天空光与用户雾色构成的环境内散射
        vec3 FogAmbientRadiance(vec3 rd)
        {
            vec3 userColor = SrgbToLinear(clamp(vec3(values[P_FOG_R], values[P_FOG_G], values[P_FOG_B]),
                vec3(0.0), vec3(1.0)));
            return mix(Sky(rd), userColor, clamp(values[P_FOG_SKY_BLEND], 0.0, 1.0))
                * max(values[P_FOG_INSCATTER_STRENGTH], 0.0);
        }

        // 太阳单次散射：相函数决定朝向太阳时的前向光晕
        vec3 FogSunRadiance(vec3 rd)
        {
            float strength = max(values[P_FOG_SUN_STRENGTH], 0.0);
            if (strength <= 0.0 || values[33] <= 0.5) return vec3(0.0);
            vec3 tint = SrgbToLinear(clamp(vec3(values[P_FOG_SUN_R], values[P_FOG_SUN_G], values[P_FOG_SUN_B]),
                vec3(0.0), vec3(1.0)));
            vec3 sunColor = max(vec3(values[28], values[29], values[30]), vec3(0.0));
            return tint * sunColor * (values[27] * strength * 0.15) * FogPhaseGain(rd);
        }

        vec3 FogRadiance(vec3 rd)
        {
            vec3 result = FogAmbientRadiance(rd);
            float albedo = clamp(values[P_FOG_ALBEDO], 0.0, 1.0);
            return result * albedo + FogSunRadiance(rd) * albedo;
        }

        // 未命中几何时把天空/背景融入雾色，避免地平线出现硬边。
        // 高度雾让近地平线更浓、天顶更清，因此不需要额外的高度遮罩。
        vec3 ApplySkyFog(vec3 ro, vec3 rd, vec3 skyColor, float startDistance)
        {
            if (max(values[P_FOG_DENSITY], 0.0) <= 0.0) return skyColor;
            float strength = clamp(values[P_FOG_SKY_STRENGTH], 0.0, 1.0);
            if (strength <= 0.0) return skyColor;
            float t0 = max(startDistance, 0.0);
            float t1 = max(t0 + 0.001, FogSkyDistance());
            if (!ClipArea(P_FOG_AREA,ro,rd,t0,t1)) return skyColor;
            float tau = FogOpticalDepth(ro, rd, t0, t1);
            float amount = clamp((1.0 - exp(-tau)) * strength, 0.0,
                clamp(values[P_FOG_MAX_OPACITY], 0.0, 1.0));
            return mix(skyColor, FogRadiance(rd), amount);
        }

        // 实时体积步进：交错梯度噪声做逐像素固定抖动，静止画面无闪烁；
        // 每个采样点查询太阳可见性，阴影区缺少太阳内散射即形成体积光柱。
        // 返回 rgb = 累积内散射，a = 剩余透射率。
        vec4 FogMarch(vec3 ro, vec3 rd, float t0, float t1, int steps, inout uint state)
        {
            vec3 scattered = vec3(0.0);
            float transmittance = 1.0;
            float dt = (t1 - t0) / float(steps);
            vec2 pixelCoordinate = vec2(float(gl_GlobalInvocationID.x), float(gl_GlobalInvocationID.y));
            float jitter = fract(52.9829189 * fract(dot(pixelCoordinate, vec2(0.06711056, 0.00583715))));
            vec3 sunDirection = normalize(vec3(values[24], values[25], values[26]));
            bool sunActive = values[33] > 0.5 && values[P_FOG_SUN_STRENGTH] > 0.0;
            float albedo = clamp(values[P_FOG_ALBEDO], 0.0, 1.0);
            vec3 sunRad = FogSunRadiance(rd) * albedo;
            vec3 ambient = FogAmbientRadiance(rd) * albedo;
            for (int i = 0; i < 64; i++)
            {
                if (i >= steps) break;
                float t = t0 + (float(i) + jitter) * dt;
                vec3 point = ro + rd * t;
                float sliceAlpha = 1.0 - exp(-FogSigmaAt(point) * dt);
                vec3 lighting = ambient;
                if (sunActive)
                {
                    float visibility = TraceShadow(point + sunDirection * 0.02, sunDirection, 10000.0) ? 0.0 : 1.0;
                    lighting += sunRad * visibility;
                }
                scattered += transmittance * sliceAlpha * lighting;
                transmittance *= 1.0 - sliceAlpha;
                if (transmittance < 0.002) break;
            }
            return vec4(scattered, transmittance);
        }

        // 实时渲染：解析高度雾（默认）或抖动体积步进，二者共用同一组参数。
        vec3 ApplyFogRealtime(vec3 color, vec3 ro, vec3 rd, float surfaceDistance, inout uint state)
        {
            if (max(values[P_FOG_DENSITY], 0.0) <= 0.0) return color;
            float t0 = clamp(values[P_FOG_START], 0.0, surfaceDistance);
            float t1 = FogLimitDistance(surfaceDistance);
            if (!ClipArea(P_FOG_AREA,ro,rd,t0,t1) || t1 <= t0) return color;
            float maxOpacity = clamp(values[P_FOG_MAX_OPACITY], 0.0, 1.0);
            int steps = clamp(int(values[P_FOG_STEPS] + 0.5), 0, 64);
            if (steps > 0)
            {
                vec4 marched = FogMarch(ro, rd, t0, t1, steps, state);
                float effective = max(marched.a, 1.0 - maxOpacity);
                float compensation = (1.0 - effective) / max(1.0 - marched.a, 0.0001);
                return color * effective + marched.rgb * compensation;
            }
            float tau = FogOpticalDepth(ro, rd, t0, t1);
            float amount = clamp(1.0 - exp(-tau), 0.0, maxOpacity);
            return color * (1.0 - amount) + FogRadiance(rd) * amount;
        }

        // 路径追踪：按透射率分布重要性采样一个散射位置，估计该段的单次内散射。
        // 调用方在累加内散射之后再把 throughput 乘以透射率，表面与后续反弹
        // 因此自动获得 Beer–Lambert 消光；散射点的太阳可见性由几何阴影决定。
        vec3 FogPathInscatter(vec3 ro, vec3 rd, float t0, float t1, float transmittance, inout uint state)
        {
            float albedo = clamp(values[P_FOG_ALBEDO], 0.0, 1.0);
            float weight = (1.0 - transmittance) * albedo;
            if (weight <= 0.00001) return vec3(0.0);
            float xi = min(Random(state), 0.999999);
            float sampledTau = -log(max(1.0 - xi * (1.0 - transmittance), 0.000001));
            float totalTau = max(-log(max(transmittance, 0.000001)), 0.000001);
            float scatterT = t0 + (t1 - t0) * clamp(sampledTau / totalTau, 0.0, 1.0);
            vec3 point = ro + rd * scatterT;
            vec3 lighting = FogAmbientRadiance(rd) * albedo;
            vec3 sunRad = FogSunRadiance(rd);
            if (max(max(sunRad.r, sunRad.g), sunRad.b) > 0.0)
            {
                vec3 sunDirection = normalize(vec3(values[24], values[25], values[26]));
                float visibility = TraceShadow(point + sunDirection * 0.02, sunDirection, 10000.0) ? 0.0 : 1.0;
                lighting += sunRad * visibility;
            }
            return lighting * weight;
        }

        // MagicaVoxel 的成片着色器把背景色 Lb 加在曝光之后再做色调映射，
        // 因此背景亮度不随曝光变化。这里等量折算回辐射空间，让主射线未命中时的
        // 背景与后续 PostProcess 的曝光相乘正好抵消；背景不参与间接照明，
        // 二次射线打空时继续使用 Sky 计算环境光。
        vec3 BackgroundRadiance()
        {
            float exposureScale = exp2(clamp(values[65], -20.0, 20.0));
            vec3 background = max(vec3(values[98], values[99], values[100]), vec3(0.0));
            return background / max(exposureScale, 1e-6);
        }

        /* BACKDROP */

        vec3 Ground(vec3 rayOrigin, vec3 rayDirection, float hitDistance, bool pathMode)
        {
            vec3 point = rayOrigin + rayDirection * hitDistance;
            // 两种模式都在 PostProcess 的最后一步转为显示空间；实时模式不能提前
            // LinearToDisplay，否则背景和地面会被 Gamma/色调曲线重复处理而发灰。
            vec3 groundColor = vec3(values[36], values[37], values[38]);
            if (values[P_TERRAIN_VARIATION] > 0.0 && values[35] > 0.5)
            {
                vec2 cell = floor(point.xz / values[P_TERRAIN_CELL_SIZE]);
                uint seed = uint(values[P_TERRAIN_SEED]);
                vec2 uv = (cell+.5)*values[P_TERRAIN_CELL_SIZE]/values[P_TERRAIN_PATCH_SIZE];
                float patchValue = ArtNoise(uv,seed)*.72+ArtNoise(uv*2.13,seed+7u)*.28;
                float speckle = ArtHash(ivec2(cell),seed+17u);
                float amount = smoothstep(.23,.78,patchValue+.23*(speckle-.5));
                groundColor = mix(groundColor,ArtColor(P_TERRAIN_TINT),amount*values[P_TERRAIN_VARIATION]);
            }
            float groundHorizonTransition = max(values[34], 0.0);
            if (groundHorizonTransition > 0.0)
            {
                // 地面是无限平面，不能按命中点的 XZ 半径淡出；那会制造一个以相机为中心的
                // 白色圆盘，并在拉远镜头时让地面看起来消失。只在视线接近地平线时做可选过渡。
                float horizonBand = clamp(0.05 + groundHorizonTransition / 4096.0 * 0.45,
                    0.05, 0.50);
                float horizonFade = 1.0 - smoothstep(0.0, horizonBand, abs(rayDirection.y));
                float groundFade = horizonFade * clamp(groundHorizonTransition / 1024.0, 0.0, 1.0);
                vec3 horizon = pathMode || values[115] < 0.5
                    ? Sky(rayDirection)
                    : vec3(values[98], values[99], values[100]);
                groundColor = mix(groundColor, horizon, groundFade);
            }
            if (values[90] > 0.5)
            {
                float gridStep = max(values[89], 0.001);
                float radialDistance = length(point.xz - rayOrigin.xz);
                float level = floor(log2(max(1.0, radialDistance / (gridStep * 32.0))));
                float localStep = gridStep * exp2(clamp(level, 0.0, 12.0));
                vec2 gridPosition = point.xz / localStep;
                vec2 fractional = fract(gridPosition);
                vec2 distanceToLine = min(fractional, 1.0 - fractional) * localStep;
                float lineAmount = 1.0 - smoothstep(0.0, 0.045, min(distanceToLine.x, distanceToLine.y));
                float pixelSpacing = localStep * values[3] / max(length(point - rayOrigin), 1.0);
                lineAmount *= smoothstep(0.85, 1.75, pixelSpacing);
                lineAmount *= 1.0 - smoothstep(0.0, 12.0, level) * 0.18;
                groundColor = mix(groundColor, groundColor * 0.52 + vec3(0.16, 0.20, 0.28), lineAmount);
            }
            return groundColor;
        }

        // 点光与聚光的范围窗口：距离平方衰减再乘范围末端平滑归零的窗口，
        // 避免在 range 处出现硬切的圆形亮斑
        float SceneLightWindow(float distanceSquared, float range)
        {
            float distance = sqrt(distanceSquared);
            float ratio = distance / max(range, 0.01);
            float window = clamp(1.0 - ratio * ratio * ratio * ratio, 0.0, 1.0);
            return window * window / max(distanceSquared, 1e-4);
        }

        // 求第 index 盏本地光源对表面的入射方向与已含强度、衰减的辐照颜色。
        // 点光与聚光按距离平方衰减并投射一条硬阴影射线；面积灯在矩形上采样一点，
        // 采样点随样本变化，半影靠多帧累积自然形成
        bool SceneLightSample(int index, vec3 hitPoint, vec3 hitNormal,
            out vec3 lightDirection, out vec3 radiance, inout uint state, bool areaCenter)
        {
            SceneLightData light = sceneLights[index];
            lightDirection = vec3(0.0, 1.0, 0.0);
            radiance = vec3(0.0);
            if (light.directionEnabled.w < 0.5) return false;
            int kind = int(light.positionKind.w + 0.5);
            float attenuation = 1.0;
            float shadowDistance = 1.0e30;
            if (kind == 0)
            {
                // Direction 是光线传播方向，表面指向光源要取反
                lightDirection = normalize(-light.directionEnabled.xyz);
            }
            else if (kind == 3)
            {
                // 面积灯：在矩形面上均匀采一点。面积灯没有范围窗口，
                // 衰减完全由采样点到表面的几何关系决定
                vec3 right = normalize(light.areaRight.xyz);
                vec3 up = normalize(light.areaUp.xyz);
                float halfWidth = max(light.areaRight.w, 0.0);
                float halfHeight = max(light.areaUp.w, 0.0);
                float area = max(4.0 * halfWidth * halfHeight, 1e-6);
                vec3 samplePoint = light.positionKind.xyz;
                if (!areaCenter)
                {
                    samplePoint += (Random(state) * 2.0 - 1.0) * right * halfWidth;
                    samplePoint += (Random(state) * 2.0 - 1.0) * up * halfHeight;
                }
                vec3 offset = samplePoint - hitPoint;
                float distanceSquared = max(dot(offset, offset), 1e-4);
                lightDirection = offset * inversesqrt(distanceSquared);
                shadowDistance = sqrt(distanceSquared) - 0.05;
                // 发光面法线与传播方向相反，只从正面发光
                float cosLight = dot(normalize(light.directionEnabled.xyz), -lightDirection);
                if (cosLight <= 0.0) return false;
                // 与自发光面光源同口径：入射辐亮度 × 面积 × cos / (π d²)
                attenuation = area * cosLight / (3.14159265 * distanceSquared);
            }
            else
            {
                vec3 offset = light.positionKind.xyz - hitPoint;
                float distanceSquared = max(dot(offset, offset), 1e-4);
                lightDirection = offset * inversesqrt(distanceSquared);
                attenuation = SceneLightWindow(distanceSquared, light.rangeSpot.x);
                shadowDistance = sqrt(distanceSquared) - 0.05;
                if (kind == 2)
                {
                    // 聚光锥轴就是光线传播方向，表面到光源的向量与其反向夹角
                    float outerDegrees = clamp(light.rangeSpot.y, 0.0, 179.0);
                    float innerDegrees = clamp(light.rangeSpot.z, 0.0, outerDegrees);
                    float cosOuter = cos(radians(outerDegrees));
                    float cosInner = cos(radians(innerDegrees));
                    float cosAngle = dot(-lightDirection, normalize(light.directionEnabled.xyz));
                    attenuation *= smoothstep(cosOuter, max(cosInner, cosOuter + 1e-4), cosAngle);
                }
            }

            // 配光曲线预设：围绕对象朝向的轴向亮度分布，模拟常见的 IES 轮廓。
            // 面积灯本身有明确朝向，不套用点光的配光曲线
            if (kind != 0 && kind != 3)
            {
                int profile = int(light.profileExtra.x + 0.5);
                if (profile > 0)
                {
                    float cosAxis = clamp(dot(-lightDirection, normalize(light.directionEnabled.xyz)), 0.0, 1.0);
                    if (profile == 1) attenuation *= pow(cosAxis, 6.0);
                    else if (profile == 2) attenuation *= pow(cosAxis, 0.35);
                    else if (profile == 3)
                    {
                        float sinTheta = sqrt(max(1.0 - cosAxis * cosAxis, 0.0));
                        attenuation *= clamp(0.25 + 1.5 * sinTheta * sinTheta, 0.0, 1.0);
                    }
                }
            }

            // 两个调用方的直接光响应都包含 max(N·L, 0)，零贡献无需投射阴影射线。
            if (dot(hitNormal, lightDirection) <= 0.0 || attenuation <= 0.0 ||
                light.colorIntensity.w <= 0.0 ||
                all(lessThanEqual(light.colorIntensity.rgb, vec3(0.0)))) return false;

            // 面积灯没有点光源那种"是否投射阴影"的余地：采样点被遮挡就该判黑，
            // 否则整块灯板会穿墙漏光，因此面积灯始终投射遮挡射线
            if ((light.rangeSpot.w > 0.5 || kind == 3) && shadowDistance > 0.0)
            {
                // 沿法线离开表面半个体素，避免阴影射线从实体内部出发命中自身
                vec3 shadowOrigin = hitPoint + normalize(hitNormal) * 0.05 + lightDirection * 0.02;
                if (TraceShadow(shadowOrigin, lightDirection, shadowDistance)) return false;
            }

            radiance = max(light.colorIntensity.rgb, vec3(0.0)) *
                max(light.colorIntensity.w, 0.0) * attenuation;
            return true;
        }

        // 场景本地光源对表面的直接光辐照度（未乘 BRDF），光源数为 0 时返回零向量
        vec3 SceneLocalLightIrradiance(vec3 hitPoint, vec3 hitNormal, inout uint state, bool areaCenter)
        {
            int lightCount = clamp(int(values[P_SCENE_LIGHT_COUNT]), 0, SCENE_LIGHT_CAPACITY);
            vec3 irradiance = vec3(0.0);
            for (int index = 0; index < SCENE_LIGHT_CAPACITY; index++)
            {
                if (index >= lightCount) break;
                vec3 lightDirection;
                vec3 radiance;
                if (!SceneLightSample(index, hitPoint, hitNormal, lightDirection, radiance, state, areaCenter)) continue;
                irradiance += radiance * max(dot(hitNormal, lightDirection), 0.0);
            }
            return irradiance;
        }

        // AA 只能复用同一表面附近的补光。轮廓、玻璃后方和远景不能沿用首个命中的结果。
        bool realtimeEnvironmentReady = false;
        vec3 realtimeEnvironmentPoint = vec3(0.0);
        vec3 realtimeEnvironmentNormal = vec3(0.0);
        float realtimeEnvironmentAo = 1.0;
        vec3 realtimeEnvironmentIndirect = vec3(0.0);

        vec4 ProbeSampleAt(ivec3 coordinate, int countX, int countY, int count)
        {
            int index = coordinate.x + coordinate.y * countX + coordinate.z * countX * countY;
            return probeSamples[clamp(index, 0, max(count - 1, 0))];
        }

        // 三线性读取 CPU 烘焙好的探针辐照度：8 次缓冲读取，不发射任何射线。
        // rgb 为线性辐照度，a 为「是否确实取到有效探针」（体积外为 0）。
        // 注意：烘焙样本的 a 是天空可见度，不能直接拿来当有效性标记，
        // 否则室内深处可见度接近 0 的表面会被误判成"没有探针"而完全不补光。
        vec4 ProbeIrradiance(vec3 worldPoint)
        {
            int countX = int(probeInfo[0].w + 0.5);
            int countY = int(probeInfo[1].w + 0.5);
            int countZ = int(probeInfo[2].x + 0.5);
            int count = int(probeInfo[2].y + 0.5);
            if (countX < 1 || countY < 1 || countZ < 1 || count < countX * countY * countZ)
                return vec4(0.0);
            vec3 size = max(probeInfo[1].xyz, vec3(0.001));
            vec3 uv = (worldPoint - probeInfo[0].xyz) / size;
            if (any(lessThan(uv, vec3(-0.02))) || any(greaterThan(uv, vec3(1.02))))
                return vec4(0.0);
            vec3 grid = clamp(uv, vec3(0.0), vec3(1.0)) *
                vec3(float(countX - 1), float(countY - 1), float(countZ - 1));
            ivec3 base = ivec3(floor(grid));
            ivec3 next = min(base + ivec3(1), ivec3(countX - 1, countY - 1, countZ - 1));
            vec3 f = fract(grid);
            vec4 c000 = ProbeSampleAt(ivec3(base.x, base.y, base.z), countX, countY, count);
            vec4 c100 = ProbeSampleAt(ivec3(next.x, base.y, base.z), countX, countY, count);
            vec4 c010 = ProbeSampleAt(ivec3(base.x, next.y, base.z), countX, countY, count);
            vec4 c110 = ProbeSampleAt(ivec3(next.x, next.y, base.z), countX, countY, count);
            vec4 c001 = ProbeSampleAt(ivec3(base.x, base.y, next.z), countX, countY, count);
            vec4 c101 = ProbeSampleAt(ivec3(next.x, base.y, next.z), countX, countY, count);
            vec4 c011 = ProbeSampleAt(ivec3(base.x, next.y, next.z), countX, countY, count);
            vec4 c111 = ProbeSampleAt(ivec3(next.x, next.y, next.z), countX, countY, count);
            vec4 bottom = mix(mix(c000, c100, f.x), mix(c010, c110, f.x), f.y);
            vec4 top = mix(mix(c001, c101, f.x), mix(c011, c111, f.x), f.y);
            vec4 probeValue = mix(bottom, top, f.z);
            // 烘焙值是天空色/反照率的球面平均（sRGB 量级），转线性后会明显变暗，
            // 因此这里重新标定到与实时环境补光同一量级；天空可见度只做温和调制，
            // 不再当作整体衰减系数，否则室内探针 GI 几乎看不见。
            float skyVisibility = clamp(probeValue.a, 0.0, 1.0);
            vec3 irradiance = SrgbToLinear(clamp(probeValue.rgb, vec3(0.0), vec3(1.0))) * 1.45
                * mix(0.65, 1.0, skyVisibility);
            return vec4(irradiance, 1.0);
        }

        // 实时通道的全部间接光：解析邻域遮蔽 + 邻域一次反弹 + 烘焙探针辐照度。
        // 三项都是确定性估计，逐像素方差为零，因此不需要时间累积或降噪。
        void RealtimeEnvironment(vec3 hitPoint, vec3 normal, vec3 sky, out float ao, out vec3 indirect)
        {
            vec3 delta = hitPoint - realtimeEnvironmentPoint;
            if (!realtimeEnvironmentReady || dot(normal, realtimeEnvironmentNormal) < 0.999 ||
                dot(delta, delta) > 0.16 || abs(dot(delta, normal)) > 0.01)
            {
                float visibility = 1.0;
                vec3 bounce = vec3(0.0);
                if (values[59] > 0.5 || values[119] > 0.0001)
                    RealtimeVoxelEnvironment(hitPoint, normal, sky, visibility, bounce);
                float aoValue = values[59] > 0.5
                    ? pow(visibility, max(values[61], 0.05)) * values[60] + (1.0 - values[60])
                    : 1.0;
                vec3 indirectValue = bounce * max(values[119], 0.0);
                // 探针只照亮真正烘焙过的体积；辐照度按法线朝上程度加权，
                // 局部可见度只做温和压制，避免把室内补光整体吃掉
                vec4 probe = values[P_PROBE_GI_STRENGTH] > 0.0
                    ? ProbeIrradiance(hitPoint + normal * 0.5) : vec4(0.0);
                if (probe.a > 0.0)
                {
                    float normalWeight = 0.65 + 0.35 * max(normal.y, 0.0);
                    indirectValue += probe.rgb * normalWeight * mix(0.5, 1.0, visibility)
                        * max(values[120], 0.0);
                }
                realtimeEnvironmentAo = aoValue;
                realtimeEnvironmentIndirect = indirectValue;
                realtimeEnvironmentPoint = hitPoint;
                realtimeEnvironmentNormal = normal;
                realtimeEnvironmentReady = true;
            }
            ao = realtimeEnvironmentAo;
            indirect = realtimeEnvironmentIndirect;
        }

        // 一次确定性场景反射。反射点仅求一次太阳可见性，不递归进入主材质或软阴影管线。
        // 玻璃层由透射通道处理，反射查询穿过它们，避免在薄壳内部反复弹射。
        vec3 TraceRealtimeReflection(vec3 origin, vec3 direction, vec3 sky, bool glass)
        {
            float limit = values[P_FAR_CLIP];
            bool ground = false;
            if (values[P_GROUND_SHOWN] > 0.5 && direction.y < -0.00001)
            {
                float t = (values[P_TERRAIN_HEIGHT] - origin.y) / direction.y;
                if (t > 0.001 && t < limit && InsideArea(P_GROUND_AREA, origin.xz + direction.xz * t))
                {
                    limit = t;
                    ground = true;
                }
            }
            float distance;
            vec3 normal;
            vec4 color;
            uint flags;
            uint slot;
            ivec3 cell, extent;
            vec3 albedo;
            vec3 emission = vec3(0.0);
            if (TraceClosestWithin(origin, direction, distance, normal, color,
                flags, slot, cell, extent, true, limit, false))
            {
                if (dot(normal, direction) > 0.0) normal = -normal;
                albedo = SrgbToLinear(clamp(color.rgb, vec3(0.0), vec3(1.0)));
                if ((flags & 2u) != 0u)
                {
                    if (glass && values[P_GLASS_REFLECTION_EMISSIVE] < 0.5) return sky;
                    float scale = materialSlots[int(slot)].scalars.z;
                    emission = albedo * clamp(values[80] * (scale >= 0.0 ? scale : 1.0), 0.0, 4.5);
                }
            }
            else if (ground)
            {
                distance = limit;
                normal = vec3(0.0, 1.0, 0.0);
                albedo = Ground(origin, direction, distance, false);
            }
            else return sky;
            vec3 point = origin + direction * distance;
            vec3 light = Sky(normal) * 0.72 + vec3(0.06);
            if (glass) light *= values[P_GLASS_REFLECTION_AMBIENT];
            if (values[P_PROBE_GI_STRENGTH] > 0.0)
                light += ProbeIrradiance(point + normal * 0.5).rgb * values[P_PROBE_GI_STRENGTH];
            // 反射只取面积灯中心，保持确定性，不消耗主射线的随机序列。
            uint unusedState = 0u;
            light += SceneLocalLightIrradiance(point, normal, unusedState, true);
            if (values[P_SUN_ENABLED] > 0.5)
            {
                vec3 sun = normalize(vec3(values[24], values[25], values[26]));
                float facing = dot(sun, normal);
                if (facing > 0.0 && !TraceShadow(point + normal * 0.002, sun, 10000.0))
                    light += vec3(values[28], values[29], values[30]) * (values[27] * facing);
            }
            return albedo * light + emission;
        }

        // 仅渐进太阳阴影改变采样盘，实时 AA 射线和反射点的硬阴影均固定。
        // 每个像素的前两次反射各用一张图，不跨像素、不合并子样本或透射层。
        // 相机、AA、几何和照明变化均将 P_SUN_REALTIME_FRAMES 归零，重算覆盖。
        int reflectionSlot = 2;
        vec3 RealtimeReflection(vec3 origin, vec3 direction, vec3 sky, bool glass)
        {
            int slot = reflectionSlot++;
            ivec2 pixel = ivec2(gl_GlobalInvocationID.xy) + tilePush.tileOffset;
            bool reuse = values[P_SUN_REALTIME_FRAMES] >= 1.0;
            if (slot < 2 && reuse)
            {
                vec4 stored = slot == 0 ? imageLoad(realtimeHistoryRead, pixel)
                                       : imageLoad(realtimeHistoryWrite, pixel);
                if (stored.a > 0.0) return stored.rgb;
            }
            vec3 result = TraceRealtimeReflection(origin, direction, sky, glass);
            if (slot >= 2 || reuse) return result;
            // 超出半精度范围的 HDR 源继续逐帧求交，不在反射缓存内钳制亮度。
            vec4 stored = all(lessThanEqual(abs(result), vec3(65504.0)))
                ? vec4(result, 1.0) : vec4(0.0);
            if (slot == 0) imageStore(realtimeHistoryRead, pixel, stored);
            else imageStore(realtimeHistoryWrite, pixel, stored);
            return result;
        }

        // 实时渲染路径：对应 Eevee 的职责，使用确定性的直接光、软阴影、AO、
        // 环境补光、材质高光和自发光，不做随机反弹，也不依赖累积样本。
        vec3 RealtimeShade(vec3 hitPoint, vec3 hitNormal, vec3 rayDirection,
            vec3 baseColor, uint hitFlags, MaterialSlotData material, bool water, inout uint state)
        {
            // 使用已处理过雨膜与积雪的线性颜色，避免再次解码原始调色板。
            // 场景窗口（编辑视口）完全没有任何光照明暗：不计算太阳方向光、局部灯、
            // 环境遮蔽、高光与环境反射，直接输出体素本色，避免任何像阴影的暗部干扰读图
            if (values[P_SCENE_PREVIEW] > 0.5) return baseColor;
            vec3 skyAmbient = Sky(hitNormal);
            // 给背光面保留稳定的环境填充，避免实时模式像只开了一盏聚光灯；
            // 这不是把阴影抹平，而是把最低亮度托到可读范围，接近 Eevee 的世界光照。
            vec3 ambientFill = mix(vec3(0.14, 0.16, 0.20), skyAmbient, 0.72);
            ambientFill *= 0.82 + values[43] * 0.55;
            ambientFill += vec3(0.035, 0.040, 0.050) * (0.5 + max(hitNormal.y, 0.0));
            // AO 只衰减环境补光；太阳已经有可见度阴影，不能被重复压暗。
            // 解析遮蔽、邻域反弹与探针辐照度共用一次确定性邻域查询，
            // 既没有逐像素随机估计，也不需要为每一条 AA 子射线重算。
            float ao;
            vec3 indirect;
            RealtimeEnvironment(hitPoint, hitNormal, skyAmbient, ao, indirect);
            vec3 diffuse = baseColor * ambientFill * mix(1.0, ao, 0.60);
            diffuse += baseColor * indirect;
            vec3 sunDirection = normalize(vec3(values[24], values[25], values[26]));
            // SunDirection 表示从表面指向太阳，正方向才是受光方向。
            vec3 lightDirection = sunDirection;
            float directAmount = max(dot(hitNormal, lightDirection), 0.0);
            float shadowVisibility = 0.0;
            if (values[33] > 0.5 && directAmount > 0.0)
            {
                // 每个 AA 子样本继续消耗同一个 RNG：方案 A 因此每帧拿到
                // 多个独立太阳样本；B/C 在导引有效时使用对应重建或贴图。
                shadowVisibility = TraceSoftShadow(
                    hitPoint + hitNormal * 0.002, hitNormal, lightDirection, 10000.0, state);
                diffuse += baseColor * vec3(values[28], values[29], values[30]) *
                    values[27] * directAmount * shadowVisibility;
            }

            // 场景本地光源直接光，只有启用且强度大于 0 的光源参与；
            // 光源数为 0 时辐照度为零向量，输出与改动前一致
            diffuse += baseColor * SceneLocalLightIrradiance(hitPoint, hitNormal, state, false);

            float metallic = clamp(material.scalars.y >= 0.0 ? material.scalars.y : values[74], 0.0, 1.0);
            float roughness = clamp(material.scalars.x >= 0.0 ? material.scalars.x : values[73], 0.04, 1.0);
            // 材质镜面强度只缩放电介质部分的 F0：金属的反射色由基色决定，不参与缩放
            float specularScale = material.optics.y >= 0.0 ? material.optics.y : 1.0;
            vec3 f0 = mix(vec3(clamp(values[75] * specularScale, 0.0, 1.0)), baseColor, metallic);
            vec3 viewDirection = normalize(-rayDirection);
            vec3 halfVector = lightDirection + viewDirection;
            vec3 halfDirection = halfVector * inversesqrt(max(dot(halfVector, halfVector), 1e-10));
            float specular = pow(clamp(dot(hitNormal, halfDirection), 0.0, 1.0),
                mix(12.0, 192.0, 1.0 - roughness));
            float viewFacing = clamp(dot(viewDirection, hitNormal), 0.0, 1.0);
            vec3 fresnel = f0 + (vec3(1.0) - f0) * pow(1.0 - viewFacing, 5.0);
            vec3 highlight = vec3(specular * directAmount * values[27] * shadowVisibility) * fresnel *
                vec3(values[28], values[29], values[30]);
            vec3 reflected = reflect(rayDirection, hitNormal);
            vec3 reflectedLight = Sky(reflected);
            // 普通哑光体素不额外发射射线。水面、湿面、金属按粗糙度衰减清晰倒影。
            float polished = max(metallic, water ? 1.0 : 1.0 - smoothstep(0.08, 0.2, roughness));
            float sharp = polished * (1.0 - smoothstep(0.08, 0.62, roughness));
            if (sharp > 0.001 && specularScale + metallic > 0.0)
            {
                vec3 scene = RealtimeReflection(hitPoint + hitNormal * 0.002, reflected, reflectedLight, false);
                reflectedLight = mix(reflectedLight, scene, sharp);
            }
            vec3 environmentSpecular = reflectedLight * fresnel * mix(0.18, 1.0, polished);
            vec3 result = diffuse * (1.0 - metallic * 0.78) + environmentSpecular + highlight;
            if ((hitFlags & 2u) != 0u)
            {
                float emissiveScale = material.scalars.z >= 0.0 ? material.scalars.z : 1.0;
                // 实时 Bloom 需要 HDR 亮部，但限制极端亮度避免单个灯把整个画面冲成白块。
                result += baseColor * min(values[80] * emissiveScale, 4.5);
            }
            float cameraDistance = length(hitPoint - vec3(values[0], values[1], values[2]));
            float nearFadeDistance = max(values[39], 0.0);
            if (nearFadeDistance > 0.0)
            {
                float nearVisibility = smoothstep(0.0, nearFadeDistance, cameraDistance);
                result = mix(Sky(rayDirection), result, nearVisibility);
            }
            result = ApplyFogRealtime(result, vec3(values[0], values[1], values[2]),
                rayDirection, cameraDistance, state);
            return max(result, vec3(0.0));
        }

        vec3 SunSurfaceResponse(vec3 baseColor, float metalness, float roughness,
            vec3 normal, vec3 viewDir, vec3 lightDir)
        {
            float nDotL = max(dot(normal, lightDir), 0.0);
            float nDotV = max(dot(normal, viewDir), 0.0);
            if (nDotL <= 0.0 || nDotV <= 0.0) return vec3(0.0);
            vec3 halfVector = normalize(viewDir + lightDir);
            float nDotH = max(dot(normal, halfVector), 0.0);
            float vDotH = max(dot(viewDir, halfVector), 0.0);
            float alpha = max(roughness * roughness, 0.002);
            float alphaSquared = alpha * alpha;
            float denominator = nDotH * nDotH * (alphaSquared - 1.0) + 1.0;
            float distribution = alphaSquared / max(3.14159265 * denominator * denominator, 1e-12);
            float gView = 2.0 * nDotV / max(nDotV + sqrt(alphaSquared + (1.0 - alphaSquared) * nDotV * nDotV), 1e-6);
            float gLight = 2.0 * nDotL / max(nDotL + sqrt(alphaSquared + (1.0 - alphaSquared) * nDotL * nDotL), 1e-6);
            vec3 f0 = mix(vec3(clamp(values[75], 0.0, 1.0)), baseColor, metalness);
            vec3 fresnel = f0 + (vec3(1.0) - f0) * pow(1.0 - vDotH, 5.0);
            vec3 specular = fresnel * distribution * gView * gLight / max(4.0 * nDotL * nDotV, 1e-6);
            vec3 diffuse = baseColor * (1.0 - metalness) * (vec3(1.0) - fresnel);
            return (diffuse + specular * 3.14159265) * nDotL;
        }

        // 场景本地光源在路径追踪中的直接光响应，复用太阳表面响应保持材质一致
        vec3 SceneLocalLightResponse(vec3 hitPoint, vec3 hitNormal, vec3 viewDirection,
            vec3 baseColor, float metalness, float roughness, inout uint state)
        {
            int lightCount = clamp(int(values[P_SCENE_LIGHT_COUNT]), 0, SCENE_LIGHT_CAPACITY);
            vec3 response = vec3(0.0);
            for (int index = 0; index < SCENE_LIGHT_CAPACITY; index++)
            {
                if (index >= lightCount) break;
                vec3 lightDirection;
                vec3 radiance;
                if (!SceneLightSample(index, hitPoint, hitNormal, lightDirection, radiance, state, false)) continue;
                response += SunSurfaceResponse(baseColor, metalness, roughness,
                    hitNormal, viewDirection, lightDirection) * radiance;
            }
            return response;
        }

        // 环境柔光的直接光采样：矩形均匀采样一条阴影射线，
        // 对应 MagicaVoxel Render 面板的 Area 灯；补光板是虚拟光源，
        // 不参与几何求交，因此不会和 BSDF 采样重复计能
        vec3 SoftFillResponse(vec3 hitPoint, vec3 hitNormal, vec3 viewDirection,
            vec3 baseColor, float metalness, float roughness, inout uint state)
        {
            if (values[P_SOFT_ENABLED] < 0.5 || values[P_SOFT_INTENSITY] <= 0.0) return vec3(0.0);
            vec3 center = vec3(values[P_SOFT_CX], values[P_SOFT_CY], values[P_SOFT_CZ]);
            vec3 halfU = vec3(values[P_SOFT_UX], values[P_SOFT_UY], values[P_SOFT_UZ]);
            vec3 halfV = vec3(values[P_SOFT_VX], values[P_SOFT_VY], values[P_SOFT_VZ]);
            vec3 lightNormal = cross(halfU, halfV);
            float area = length(lightNormal) * 4.0;
            if (area <= 1e-6) return vec3(0.0);
            lightNormal = normalize(lightNormal);
            vec3 samplePoint = center + (Random(state) * 2.0 - 1.0) * halfU
                + (Random(state) * 2.0 - 1.0) * halfV;
            vec3 offset = samplePoint - hitPoint;
            float distanceSquared = dot(offset, offset);
            if (distanceSquared <= 1e-6) return vec3(0.0);
            float distance = sqrt(distanceSquared);
            vec3 direction = offset / distance;
            float surfaceCosine = dot(hitNormal, direction);
            float lightCosine = dot(lightNormal, -direction);
            if (surfaceCosine <= 0.0 || lightCosine <= 0.0) return vec3(0.0);
            float pdf = distanceSquared / max(lightCosine * area, 1e-6);
            float shadowDistance;
            vec3 shadowNormal;
            vec4 shadowColor;
            uint shadowFlags;
            uint shadowSlot;
            ivec3 shadowCell;
            ivec3 shadowExtent;
            if (TraceClosestWithin(hitPoint + hitNormal * 0.002, direction, shadowDistance,
                shadowNormal, shadowColor, shadowFlags, shadowSlot, shadowCell, shadowExtent,
                false, max(distance - 0.002, 0.0), true)) return vec3(0.0);
            vec3 emission = SrgbToLinear(clamp(vec3(values[P_SOFT_R], values[P_SOFT_G],
                values[P_SOFT_B]), vec3(0.0), vec3(1.0))) * values[P_SOFT_INTENSITY];
            return emission * SunSurfaceResponse(baseColor, metalness, roughness,
                hitNormal, viewDirection, direction) / (3.14159265 * pdf);
        }

        /* EMISSIVE_SAMPLING */

        // 平滑插值的世界空间扰动：固定输入始终得到相同结果，不引入逐帧噪点。
        float EnvironmentNoise(vec2 p)
        {
            vec2 cell = floor(p), f = fract(p);
            vec2 u = f * f * (3.0 - 2.0 * f);
            float a = fract(sin(dot(cell, vec2(127.1, 311.7))) * 43758.5453);
            float b = fract(sin(dot(cell + vec2(1,0), vec2(127.1, 311.7))) * 43758.5453);
            float c = fract(sin(dot(cell + vec2(0,1), vec2(127.1, 311.7))) * 43758.5453);
            float d = fract(sin(dot(cell + vec2(1,1), vec2(127.1, 311.7))) * 43758.5453);
            return mix(mix(a,b,u.x), mix(c,d,u.x), u.y);
        }

        // 按像素在水面上的两个方向足迹衰减高频波纹，保留沿掠射方向的各向异性。
        float WaterFootprintFilter(vec2 direction, float frequency, vec2 dx, vec2 dy)
        {
            float x = dot(direction, dx) * frequency;
            float y = dot(direction, dy) * frequency;
            return exp(-0.125 * max(values[P_WATER_FOOTPRINT_FILTERING], 0.0) * (x*x + y*y));
        }

        // Two appended material-table records form one projector. The first three
        // vec4s transform world position to projector-local coordinates; the rest
        // contain extents, masks and material responses. CPU submission sorts them.
        uint SurfaceReceiverLayer(ivec3 cell)
        {
            uint slots = uint(values[P_SURFACE_RECEIVER_SLOTS]);
            if (slots == 0u) return 0u;
            uint hash = uint(cell.x) * 73856093u ^ uint(cell.y) * 19349663u ^ uint(cell.z) * 83492791u;
            hash ^= hash >> 16; hash *= 0x7feb352du;
            hash ^= hash >> 15; hash *= 0x846ca68bu; hash ^= hash >> 16;
            uint index = hash & (slots - 1u);
            int baseIndex = 65536 + int(values[P_SURFACE_DEPOSIT_COUNT]) * 2;
            for (uint probe = 0u; probe < slots; ++probe)
            {
                MaterialSlotData record = materialSlots[baseIndex + int(index / 4u)];
                uint part = index & 3u;
                vec4 entry = part == 0u ? record.scalars : part == 1u ? record.absorption :
                    part == 2u ? record.optics : record.haze;
                uvec4 bits = floatBitsToUint(entry);
                if (bits.w == 0u) return 0u;
                if (all(equal(bits.xyz, uvec3(cell)))) return bits.w;
                index = (index + 1u) & (slots - 1u);
            }
            return 0u;
        }

        void ApplySurfaceDeposits(vec3 hitPoint, inout vec3 hitNormal,
            inout vec3 hitColor, inout MaterialSlotData material, bool groundHit)
        {
            int count = int(values[P_SURFACE_DEPOSIT_COUNT]);
            uint receiverLayer = 0u;
            bool receiverLayerRead = false;
            for (int i = 0; i < count; ++i)
            {
                MaterialSlotData transform = materialSlots[65536 + i * 2];
                MaterialSlotData appearance = materialSlots[65537 + i * 2];
                uint receiverMask = floatBitsToUint(appearance.haze.w);
                if (receiverMask != 0xffffffffu)
                {
                    if (!receiverLayerRead)
                    {
                        // 解析地面不属于对象图层；查不到归属时保守地不接收受限投射。
                        ivec3 cell = ivec3(floor(hitPoint - hitNormal * 0.001 - vec3(values[16], values[17], values[18])));
                        receiverLayer = groundHit ? 0u : SurfaceReceiverLayer(cell);
                        receiverLayerRead = true;
                    }
                    if (receiverLayer == 0u || receiverLayer > 32u ||
                        (receiverMask & (1u << (receiverLayer - 1u))) == 0u) continue;
                }
                vec4 point = vec4(hitPoint, 1.0);
                vec3 local = vec3(dot(transform.scalars, point), dot(transform.absorption, point),
                    dot(transform.optics, point));
                vec3 halfSize = max(transform.haze.xyz, vec3(0.005));
                vec3 remaining = vec3(1.0) - abs(local) / halfSize;
                if (min(remaining.x, min(remaining.y, remaining.z)) <= 0.0) continue;
                vec3 localUp = normalize(transform.absorption.xyz);
                float facing = dot(hitNormal, localUp);
                // 相同起止角是硬阈值；尤其 0° 时不能把上边界推到 1 以上，
                // 否则朝上的表面也永远无法接收投射。
                float angleWeight = appearance.optics.x - appearance.optics.y < 0.0001
                    ? step(appearance.optics.y - 0.000001, facing)
                    : smoothstep(appearance.optics.y, appearance.optics.x, facing);
                float edge = min(remaining.x, remaining.z);
                float edgeWeight = transform.haze.w > 0.0 ? smoothstep(0.0, transform.haze.w, edge) : 1.0;
                float depthWeight = appearance.absorption.w > 0.0
                    ? smoothstep(0.0, appearance.absorption.w, remaining.y) : 1.0;
                float amount = clamp(appearance.optics.z, 0.0, 1.0);
                float scale = max(appearance.optics.w, 0.001);
                vec2 patternPoint = local.xz * scale + vec2(appearance.haze.y * 0.17, appearance.haze.y * 0.31);
                float pattern = EnvironmentNoise(patternPoint);
                float softness = max(appearance.haze.x, 0.001);
                float mask = amount <= 0.0 ? 0.0 : amount >= 1.0 ? 1.0
                    : smoothstep(1.0 - amount - softness, 1.0 - amount + softness, pattern);
                float weight = clamp(appearance.scalars.w * angleWeight * edgeWeight * depthWeight * mask, 0.0, 1.0);
                if (weight <= 0.0) continue;
                hitColor = mix(hitColor, SrgbToLinear(clamp(appearance.scalars.rgb, vec3(0.0), vec3(1.0))),
                    weight * clamp(appearance.absorption.z, 0.0, 1.0));
                float oldRoughness = material.scalars.x >= 0.0 ? material.scalars.x : values[P_ROUGHNESS];
                material.scalars.x = mix(oldRoughness, clamp(appearance.absorption.x, 0.01, 1.0),
                    weight * clamp(appearance.absorption.y, 0.0, 1.0));
                if (appearance.haze.z > 0.0)
                {
                    float dx = EnvironmentNoise(patternPoint + vec2(0.05, 0.0)) - pattern;
                    float dz = EnvironmentNoise(patternPoint + vec2(0.0, 0.05)) - pattern;
                    vec3 tangentX = normalize(transform.scalars.xyz);
                    vec3 tangentZ = normalize(transform.optics.xyz);
                    hitNormal = normalize(hitNormal - (tangentX * dx + tangentZ * dz) *
                        weight * appearance.haze.z * 2.0);
                }
            }
        }

        vec3 TracePath(vec3 rayOrigin, vec3 rayDirection, inout uint state, bool pathMode, vec2 screenUV,
            out bool primarySurfaceHit, out float primarySurfaceDistance, out vec3 primaryNormal,
            out bool primarySelected)
        {
            // 编辑水面只作颜色参考，保留水下模型的深度、描边和选择标记。
            vec4 editSea = vec4(0.0);
            vec4 sliceGhost = vec4(0.0);
            primarySelected = false;
            primarySurfaceHit = false;
            primarySurfaceDistance = 3.402823e+38;
            primaryNormal = vec3(0.0);
            vec3 radiance = vec3(0.0);
            vec3 throughput = vec3(1.0);
            float previousBsdfPdf = 0.0;
            vec3 previousVertex = rayOrigin;
            int translucentPasses = 0;
            vec3 pendingInterface = vec3(0.0);
            vec3 pendingInterfaceNormal = vec3(0.0, 1.0, 0.0);
            bool hasPendingInterface = false;
            int bounceLimit = pathMode ? min(int(values[72]), 16) : 1;
            int surfaceBounces = 0;
            // 上限 32：半透明逐体素穿透与表面弹射共享迭代次数，
            // 深水“下穿若干层、湖底反射、再上浮若干层”就要十几次迭代，
            // 旧上限 16 会让路径在触及湖底前被硬截断，湖底贡献按体素相位忽有忽无，
            // 水面因此长出与深度周期锁定的规则点阵
            for (int bounce = 0; bounce < 32; bounce++)
            {
                if (surfaceBounces >= bounceLimit) break;
                float hitDistance;
                vec3 hitNormal;
                vec4 hitColor;
                uint hitFlags;
                uint hitSlot;
                ivec3 hitCell;
                ivec3 hitExtent;
                bool groundHit = false;
                bool waterHit = false;
                bool voxelHit;
                bool skipShell = false;
                // 只合成最近一层外壳，第二次查询直接穿过所有幽灵格，保留实体的深度。
                for (;;)
                {
                    voxelHit = TraceClosest(rayOrigin, rayDirection, hitDistance, hitNormal, hitColor, hitFlags, hitSlot, hitCell, hitExtent, skipShell, hasPendingInterface);
                    if (values[P_SCENE_PREVIEW] < 0.5 || values[P_SLICE_GHOST] < 0.0 ||
                        !voxelHit || (hitFlags & 128u) == 0u || skipShell) break;
                    vec3 shell = mix(SrgbToLinear(hitColor.rgb), vec3(0.15, 0.48, 0.83), 0.45);
                    sliceGhost = vec4(shell * (0.65 + 0.35 * abs(dot(rayDirection, hitNormal))), values[P_SLICE_GHOST]);
                    skipShell = true;
                }
                float groundDistance = (values[35] > 0.5 || (!pathMode && values[90] > 0.5 && values[115] < 0.5)) && abs(rayDirection.y) > 0.00001
                    ? (values[P_TERRAIN_HEIGHT]-rayOrigin.y) / rayDirection.y : 3.402823e+38;
                if (groundDistance <= 0.001 || (groundDistance < seaMiss &&
                    !InsideArea(P_GROUND_AREA,rayOrigin.xz+rayDirection.xz*groundDistance))) groundDistance = seaMiss;
                vec3 seaNormal;
                vec2 seaColumn;
                float waterDistance = SeaIntersection(rayOrigin, rayDirection,
                    min(groundDistance,voxelHit ? min(hitDistance,values[97]) : values[97]), seaNormal, seaColumn);
                if (values[P_SCENE_PREVIEW] > 0.5 && bounce == 0 && values[P_EDIT_WATER_OPACITY] < 1.0 &&
                    waterDistance < values[97] && (!voxelHit || waterDistance < hitDistance))
                {
                    vec3 tint = SrgbToLinear(clamp(vec3(values[146],values[147],values[148]),0.0,1.0));
                    if (values[P_WATER_BLOCK_SIZE] > 0.5)
                        tint = BlockSeaColor(tint, seaNormal, seaColumn);
                    editSea = vec4(tint, values[P_EDIT_WATER_OPACITY]);
                    waterDistance = seaMiss;
                }
                float planeDistance = min(groundDistance, waterDistance);
                if (!voxelHit || planeDistance < hitDistance)
                {
                    if (planeDistance < values[97])
                    {
                        if (bounce == 0)
                        {
                            primarySurfaceHit = true;
                            primarySurfaceDistance = planeDistance;
                        }
                        // 把无限地面作为真正的表面命中，而不是背景颜色。
                        // 这样它会复用体素表面的太阳阴影、AO、环境高光和路径弹射，
                        // 远离模型时也不会出现只剩一块背景色的假地面。
                        groundHit = true;
                        waterHit = waterDistance <= groundDistance;
                        hitDistance = planeDistance;
                        hitNormal = vec3(0.0, 1.0, 0.0);
                        if (waterHit && values[P_WATER_BLOCK_SIZE] > 0.5)
                            hitNormal = seaNormal;
                        else if (waterHit)
                        {
                             vec3 wp = rayOrigin + rayDirection * hitDistance;
                             float wavelength = max(values[P_WATER_WAVE_LENGTH], 0.1);
                             float k = 6.28318530718 / wavelength;
                             float animationTime = values[P_WATER_ANIMATION_ENABLED] > 0.5 ? values[P_WATER_TIME] * values[P_WATER_ANIMATION_SPEED] : 0.0;
                             vec2 flowInput = vec2(values[P_WATER_FLOW_X], values[P_WATER_FLOW_Z]);
                             vec2 flow = length(flowInput) > 0.0001 ? normalize(flowInput) : vec2(1.0, 0.0);
                             vec2 p = wp.xz;
                             float detail = values[P_WATER_DETAIL_STRENGTH];
                             vec2 crossFlow = vec2(-flow.y, flow.x);
                             // 低频域扭曲与独立相位打散平行波列，插值保持跨网格连续。
                             vec2 q = p / wavelength;
                             vec2 field = q / values[P_WATER_PATCH_SCALE] + SeaOffset();
                             vec2 driftNoise = flow * animationTime / wavelength * 0.12;
                             vec2 warped = q + vec2(
                                 EnvironmentNoise(field * 0.17 - driftNoise),
                                 EnvironmentNoise(field * 0.17 + vec2(13.7, 29.1) - driftNoise)) * (1.6*values[P_WATER_WARP]);
                             float group = EnvironmentNoise(field * 0.29 + vec2(7.3, 19.4) - driftNoise) - 0.5;
                             float phase = group * 3.0;
                             vec2 d1 = normalize(flow + crossFlow * (0.37*values[P_WATER_SPREAD]));
                             vec2 d2 = normalize(flow - crossFlow * (0.68*values[P_WATER_SPREAD]));
                             vec2 d3 = normalize(flow * 0.29 + crossFlow);
                             vec2 d4 = normalize(flow * -0.54 + crossFlow);
                             float t = animationTime * k;
                             float focal = pathMode && values[87] > 0.0
                                 ? values[15] / (2.0 * tan(radians(clamp(values[87],20.0,120.0)) * 0.5)) : max(values[3],1.0);
                             float dySafe = sign(rayDirection.y) * max(abs(rayDirection.y), 0.01);
                             vec3 right = vec3(values[8],values[9],values[10]);
                             vec3 up = vec3(values[12],values[13],values[14]);
                             // 正交下像素足迹恒定，与命中距离无关。
                             float pixelFootprint = values[87] < 0.0
                                 ? -values[87] * 2.0 / max(values[15],1.0) : hitDistance / focal;
                             vec2 dx = (right - rayDirection * right.y / dySafe).xz * pixelFootprint;
                             vec2 dy = (up - rayDirection * up.y / dySafe).xz * pixelFootprint;
                             vec2 gradient = d1 * cos(dot(warped, d1) * 6.2831853 - t + phase) * 0.36 * WaterFootprintFilter(d1,k,dx,dy)
                                 + d2 * cos(dot(warped, d2) * 4.5867253 - t * 0.81 - phase * 0.7 + 1.7) * 0.31 * WaterFootprintFilter(d2,k*0.73,dx,dy)
                                 + d3 * cos(dot(warped, d3) * 8.230087 - t * 1.13 + phase * 0.4 + 3.1) * 0.21 * WaterFootprintFilter(d3,k*1.31,dx,dy)
                                 + d4 * cos(dot(warped, d4) * 12.12655 - t * 1.37 - phase + 0.8) * 0.12 * detail * WaterFootprintFilter(d4,k*1.93,dx,dy);
                             gradient *= values[P_WATER_WAVE_SIZE] * k * (1.0+group*values[P_WATER_VARIATION]);
                             hitNormal = normalize(vec3(-gradient.x, 1.0, -gradient.y));
                        }
                        hitColor = vec4(0.0, 0.0, 0.0, 1.0);
                        hitFlags = 0u;
                        hitSlot = 0u;
                        hitCell = ivec3(0);
                        hitExtent = ivec3(1);
                    }
                    else
                    {
                        vec3 skyRadiance = values[P_SCENE_PREVIEW] < .5 && bounce == 0 && values[P_SKY_ART_ENABLED] > .5
                            ? PaintedSky(screenUV) : pathMode
                            ? BackgroundRadiance()
                            : values[115] < 0.5
                                ? Sky(rayDirection)
                                : vec3(values[98], values[99], values[100]);
                        if (pathMode || values[115] < 0.5)
                        {
                            skyRadiance = ApplySkyFog(rayOrigin, rayDirection, skyRadiance,
                                bounce == 0 ? values[P_FOG_START] : 0.0);
                        }
                        radiance += throughput * skyRadiance;
                        break;
                    }
                }

                if (bounce == 0 && (hitDistance < values[96] || hitDistance > values[97]))
                {
                    if (!pathMode && values[115] > 0.5)
                    {
                        radiance += vec3(values[98], values[99], values[100]);
                    }
                    else
                    {
                        vec3 skyRadiance = values[P_SCENE_PREVIEW] < .5 && values[P_SKY_ART_ENABLED] > .5
                            ? PaintedSky(screenUV) : pathMode ? BackgroundRadiance() : Sky(rayDirection);
                        skyRadiance = ApplySkyFog(rayOrigin, rayDirection, skyRadiance, values[P_FOG_START]);
                        radiance += throughput * skyRadiance;
                    }
                    break;
                }

                vec3 hitPoint = rayOrigin + rayDirection * hitDistance;
                bool backfaceHit = dot(hitNormal, rayDirection) > 0.0;
                // 半透明出口推进的 epsilon 可能让射线起点落进下一个实心体素内部，
                // 此时盒求交返回背面交点、法线与射线同向。翻回入射界面法线，并把
                // 着色点精确锚回射线进入该体素的界面点（命中点沿射线回退 far-near 段）：
                // 锚点若仍留在实心内部，阴影射线被自身体素遮挡与否随亚体素相位翻转，
                // 湖底上方会浮出与体素网格锁定的规则点阵
                bool atInterface = pathMode && hasPendingInterface && !groundHit && hitDistance == 0.0;
                if (atInterface)
                {
                    // 上一段已在这里完成介质折射。贴着玻璃的底座必须在入口着色，
                    // 不能因 epsilon 落在实体内而跳过底座的整块几何。
                    hitPoint = pendingInterface;
                    hitNormal = pendingInterfaceNormal;
                    backfaceHit = (hitFlags & 1u) != 0u;
                }
                else if (backfaceHit)
                {
                    // 单面渲染：从实心体素内部看到的背面不是可见表面，直接透过模型看到背景
                    float backfaceOpacity = materialSlots[int(hitSlot)].optics.z >= 0.0
                        ? materialSlots[int(hitSlot)].optics.z : hitColor.a;
                    if (backfaceOpacity >= 0.999)
                    {
                        // 实心背面不参与着色，把射线推过这个面继续前进，看到模型后方的真实表面或背景
                        rayOrigin = hitPoint + rayDirection * max(0.0005, abs(hitDistance) * 1e-4);
                        hasPendingInterface = false;
                        continue;
                    }

                    hitNormal = -hitNormal;
                }
                hasPendingInterface = false;
                vec3 geometricNormal = hitNormal;
                // 「两个实心体素之间的交界面不可见」的跳过条件已移除：
                // 用局部格坐标查世界坐标时它几乎从不成立，等于长期空转；
                // 换成正确的世界坐标后，它会在正常外表面上大面积误命中，
                // 把射线推进实心内部并逐格穿透，表现为模型半透明、能看到内部，帧率也塌了。
                // 射线从实心内部出发时命中的是背面，已由上面的背面分支处理，因此这里直接着色。

                if (bounce == 0)
                {
                    primarySurfaceHit = true;
                    primarySurfaceDistance = hitDistance;
                    primaryNormal = hitNormal;
                    primarySelected = (hitFlags & 256u) != 0u;
                }
                MaterialSlotData material = materialSlots[int(hitSlot)];
                if (waterHit)
                {
                    float rainRoughness = values[P_RAIN_ROUGHNESS];
                    if (rainRoughness > 0.0 && !PrecipitationAllowed(hitPoint)) rainRoughness = 0.0;
                    material.scalars.x = clamp(values[P_WATER_ROUGHNESS] + rainRoughness, 0.01, 1.0);
                    material.scalars.y = 0.0;
                     material.optics.y = values[P_WATER_SPECULAR_STRENGTH];
                }
                vec3 hitLinearColor = waterHit
                    ? SrgbToLinear(clamp(vec3(values[146], values[147], values[148]), vec3(0.0), vec3(1.0)))
                    : groundHit ? Ground(rayOrigin, rayDirection, hitDistance, pathMode)
                    : SrgbToLinear(clamp(hitColor.rgb, vec3(0.0), vec3(1.0)));
                if (waterHit && values[P_WATER_BLOCK_SIZE] > 0.5)
                    hitLinearColor = BlockSeaColor(hitLinearColor, hitNormal, seaColumn);
                if (waterHit && values[P_WATER_SHORE_FOAM] > 0.0 && hitNormal.y >= 0.0)
                {
                    float foam = ShoreFoam(hitPoint,hitNormal,seaColumn.y,hitLinearColor);
                    material.scalars.x = mix(material.scalars.x,0.86,foam);
                    material.optics.y *= 1.0-0.86*foam;
                }
                if (!waterHit && hitNormal.y > 0.0 && values[P_SCENE_PREVIEW] < .5 &&
                    (values[P_RAIN_FILM] + values[P_SNOW_COVER]) > 0.0 && PrecipitationAllowed(hitPoint))
                {
                    float patchNoise = EnvironmentNoise(hitPoint.xz*.23);
                    float wet = values[P_RAIN_FILM]*hitNormal.y*(.6+.4*patchNoise);
                    float snow = smoothstep(.0,.45,values[P_SNOW_COVER]*1.4 - patchNoise)*hitNormal.y;
                    hitLinearColor = mix(hitLinearColor*(1.0-.42*wet),vec3(.81,.89,.98),snow);
                    float rough = material.scalars.x >= 0.0 ? material.scalars.x : values[P_ROUGHNESS];
                    material.scalars.x = mix(mix(rough,.035,wet),.87,snow);
                }
                if (!waterHit && values[P_SURFACE_DEPOSIT_COUNT] > 0.0)
                    ApplySurfaceDeposits(hitPoint, hitNormal, hitLinearColor, material, groundHit);
                // 法线和底色的整数部分保持不变。单精度在此范围还可精确表示四个二进制小数位，
                // 用来恢复实际命中的世界格（包含亚像素抖动与镜头偏移），零留给解析表面。
                if (pathMode && bounce == 0)
                {
                    primaryNormal = round((primaryNormal + 1.0) * 1024.0) * 256.0
                        + round(sqrt(clamp(hitLinearColor, 0.0, 1.0)) * 255.0);
                    if (values[P_MOTION_GUIDE] > 0.5 && !groundHit && !waterHit)
                    {
                        vec3 cell = floor(hitPoint - geometricNormal * 0.001);
                        primaryNormal += (mod(cell, 15.0) + 1.0) * 0.0625;
                    }
                }
                // 描边开启时若还带描边蒙版，只有被蒙版标记的体素（当前编辑模型）画棱线；
                // 其余体素退回普通场景预览着色，避免整场景铺满网格线
                bool outlineSelected = !waterHit && values[57] > 0.5 &&
                    (values[P_OUTLINE_MASK_ACTIVE] <= 0.5 || (hitFlags & 512u) != 0u);
                bool sliceEdge = values[P_SCENE_PREVIEW] > 0.5 && values[P_SLICE_EDGES] > 0.5 &&
                    !waterHit && !groundHit && (hitFlags & 64u) != 0u;
                outlineSelected = outlineSelected || sliceEdge;
                if (!pathMode && values[115] > 0.5 && !outlineSelected)
                {
                    // 场景窗口的 GPU 基础显示：只做确定性的面向明暗，不进入实时特效路径。
                    vec3 faceColor = hitLinearColor;
                    if (values[113] > 0.5 && values[33] > 0.5)
                    {
                        vec3 sceneSun = normalize(vec3(values[24], values[25], values[26]));
                        float sunFace = max(dot(hitNormal, -sceneSun), 0.0);
                        faceColor *= 0.52 + 0.38 * sunFace + 0.14 * max(hitNormal.y, 0.0);
                    }
                    radiance += faceColor;
                    break;
                }
                if (!pathMode && outlineSelected)
                {
                    // 只有编辑器场景预览显式要求描边时才绘制纯色体素轮廓；
                    // 渲染视图关闭描边时必须继续执行下方完整的实时光照路径。
                    vec3 outlineBoxMin = vec3(values[16], values[17], values[18]) + vec3(hitCell);
                    vec3 outlineExtent = vec3(hitExtent);
                    vec3 localPoint = clamp(hitPoint - outlineBoxMin, vec3(0.0), outlineExtent);
                    vec3 remainPoint = outlineExtent - localPoint;
                    float edgeDistance;
                    if (abs(hitNormal.x) > 0.5)
                        edgeDistance = min(min(localPoint.y, remainPoint.y), min(localPoint.z, remainPoint.z));
                    else if (abs(hitNormal.y) > 0.5)
                        edgeDistance = min(min(localPoint.x, remainPoint.x), min(localPoint.z, remainPoint.z));
                    else
                        edgeDistance = min(min(localPoint.x, remainPoint.x), min(localPoint.y, remainPoint.y));
                    // 相邻体素的两侧描边会并排出现，每侧按半个屏幕像素计算；
                    // 不设置世界单位下限，否则相机靠近时黑线会突然变粗。
                    // 宽度取约 1.6 个世界像素：太细会被抗锯齿采样稀释成半透明灰边
                    float orthoPixel = -values[87] * 2.0 / max(values[15], 1.0);
                    float worldPixel = values[87] < 0.0 ? orthoPixel : hitDistance / max(values[3], 1.0);
                    float outlineWidth = max(1e-6, worldPixel * 1.6);
                    float outlineAmount = 1.0 - smoothstep(0.0, outlineWidth, edgeDistance);
                    // 再走一遍 smoothstep，让面色到描边色是连续过渡而不是一条硬线
                    outlineAmount = outlineAmount * outlineAmount * (3.0 - 2.0 * outlineAmount);
                    // 一格体素缩到几个像素时，固定像素宽的四周棱线会盖住整个面。
                    // 使用命中面的最小世界跨度换算到屏幕像素，远处逐渐减弱描边，
                    // 避免大场景俯视时所有体素叠成一片黑色。
                    float faceSpan = abs(hitNormal.x) > 0.5
                        ? min(outlineExtent.y, outlineExtent.z)
                        : abs(hitNormal.y) > 0.5
                            ? min(outlineExtent.x, outlineExtent.z)
                            : min(outlineExtent.x, outlineExtent.y);
                    float projectedSpan = values[87] < 0.0 ? faceSpan / orthoPixel
                        : faceSpan * max(values[3], 1.0) / max(hitDistance, 1.0);
                    outlineAmount *= smoothstep(2.0, 9.0, projectedSpan);
                    vec3 faceColor = hitLinearColor;
                    if (values[113] > 0.5)
                    {
                        vec3 sceneSun = normalize(vec3(values[24], values[25], values[26]));
                        float sunFace = max(dot(hitNormal, -sceneSun), 0.0);
                        faceColor *= 0.52 + 0.38 * sunFace + 0.14 * max(hitNormal.y, 0.0);
                    }
                    // 描边只记录权重，由显示空间的 PostProcess 做反色：
                    // 和 MC 准星一样对最终画面取反，深色方块得到浅色棱线，浅色方块得到深色棱线
                    gSceneOutlineMask = sliceEdge ? 0.0 : outlineAmount;
                    if (sliceEdge) faceColor = mix(faceColor, vec3(1.0, 0.48, 0.07), 0.14 + 0.84 * outlineAmount);
                    radiance += faceColor;
                    break;
                }

                // 路径追踪按参与介质处理雾：当前射线段（相机→表面，或上一表面→下一
                // 表面）先累加单次内散射，再把 Beer–Lambert 透射率乘进 throughput。
                // 间接反弹、自发光与镜面反射因此同样受雾衰减；散射点的太阳可见性
                // 由几何阴影决定，阴影区自然形成体积光柱。实时通道由 RealtimeShade
                // 一次完成，不在这里重复计雾。
                if (pathMode && values[P_FOG_DENSITY] > 0.0)
                {
                    float fogT0 = bounce == 0 ? clamp(values[P_FOG_START], 0.0, hitDistance) : 0.0;
                    float fogT1 = FogLimitDistance(min(hitDistance, values[97]));
                    if (ClipArea(P_FOG_AREA,rayOrigin,rayDirection,fogT0,fogT1) && fogT1 > fogT0)
                    {
                        float fogTransmittance = exp(-FogOpticalDepth(rayOrigin, rayDirection, fogT0, fogT1));
                        radiance += throughput * FogPathInscatter(rayOrigin, rayDirection,
                            fogT0, fogT1, fogTransmittance, state);
                        throughput *= fogTransmittance;
                        if (max(max(throughput.r, throughput.g), throughput.b) < 0.004) break;
                    }
                }

                if (!pathMode)
                {
                    vec3 accumulated = vec3(0.0);
                    vec3 remaining = vec3(1.0);
                    bool shadeSurface = true;
                    if ((hitFlags & 1u) != 0u)
                    {
                        // 第一层玻璃只承担界面反射，不能将它当作不透明面再混入透射颜色。
                        // 漫反射、探针和接触阴影只在后方真正可见的表面上计算一次。
                        float ior = material.optics.x >= 1.0 ? material.optics.x : 1.5;
                        float facing = clamp(dot(-rayDirection, hitNormal), 0.0, 1.0);
                        float fresnel = ior > 1.001 && !backfaceHit
                            ? DielectricReflectance(facing, 1.0 / ior, material.optics.y) : 0.0;
                        vec3 reflected = reflect(rayDirection, hitNormal);
                        vec3 reflection = Sky(reflected);
                        float rough = material.scalars.x >= 0.0 ? material.scalars.x : values[P_ROUGHNESS];
                        float sharp = 1.0 - smoothstep(0.12, 0.75, rough);
                        if (values[P_GLASS_SCENE_REFLECTION] > 0.5 && sharp * fresnel > 0.0001)
                        {
                            vec3 scene = RealtimeReflection(hitPoint + hitNormal * 0.002, reflected, reflection, true);
                            reflection = mix(reflection, scene, sharp);
                        }
                        if (values[P_SUN_ENABLED] > 0.5 && fresnel > 0.0)
                        {
                            vec3 sun = normalize(vec3(values[24], values[25], values[26]));
                            float exponent = clamp(2.0 / max(rough * rough, 0.001) - 2.0, 24.0, 1024.0);
                            float glint = pow(clamp(dot(reflected, sun), 0.0, 1.0), exponent);
                            if (glint > 0.001 && dot(hitNormal, sun) > 0.0 &&
                                !TraceShadow(hitPoint + hitNormal * 0.002, sun, 10000.0))
                                reflection += vec3(values[28], values[29], values[30]) *
                                    (glint * values[27] * values[P_GLASS_GLINT_INTENSITY]);
                        }
                        accumulated = fresnel * ApplyFogRealtime(reflection, rayOrigin, rayDirection, hitDistance, state);
                        remaining = vec3(1.0 - fresnel);
                        shadeSurface = false;
                        // 逐段合成透明物体，不能跳过杯壁后面的液体或其他透明层。
                        // 实时只为首个实心介质计算折射，同材质盒的内部接缝不改变方向。
                        // 未设置折射率的旧透明材质及薄板沿用直透，避免薄窗扭曲背景。
                        bool bend = material.optics.x > 1.001 && !backfaceHit &&
                            !(values[P_THIN_GLASS_ENABLED] > 0.5 && IsThinGlass(hitPoint,
                                geometricNormal, hitCell, hitExtent, hitSlot, hitColor, values[P_THIN_GLASS_MAX_THICKNESS]));
                        if (bend) rayDirection = normalize(refract(rayDirection, geometricNormal, 1.0 / ior));
                        int internalBounces = 0;
                        vec3 cursor = (backfaceHit ? rayOrigin : hitPoint) + rayDirection * 0.001;
                        ivec3 currentCell = hitCell;
                        ivec3 currentExtent = hitExtent;
                        vec4 currentColor = hitColor;
                        uint currentSlot = hitSlot;
                        for (int layer = 0; layer < 128; layer++)
                        {
                            vec3 boxMin = vec3(values[16], values[17], values[18]) + vec3(currentCell);
                            vec3 boxMax = boxMin + vec3(currentExtent);
                            float segment;
                            vec3 segmentNormal;
                            if (!IntersectBox(cursor, rayDirection, boxMin, boxMax, segment, segmentNormal, true)) break;
                            MaterialSlotData layerMaterial = materialSlots[int(currentSlot)];
                            // 分段透射率相乘等于整段透射率。将进入时的偏移计入介质长度。
                            vec3 tint = SrgbToLinear(clamp(currentColor.rgb, vec3(0.0), vec3(1.0)));
                            vec3 sigma = GlassExtinction(layerMaterial, tint, currentColor.a);
                            vec3 transmission = exp(-sigma * (segment + 0.001));
                            vec3 scatterColor = layerMaterial.haze.x >= 0.0
                                ? SrgbToLinear(clamp(layerMaterial.haze.rgb, vec3(0.0), vec3(1.0))) : tint;
                            float scatter = clamp(layerMaterial.optics.w >= 0.0 ? layerMaterial.optics.w : 0.15, 0.0, 1.0);
                            accumulated += remaining * scatterColor * (1.0 - transmission) * scatter;
                            remaining *= transmission;
                            if (max(max(remaining.r, remaining.g), remaining.b) < 0.0001) break;
                            vec3 exitPoint = clamp(cursor + rayDirection * segment, boxMin, boxMax);
                            cursor = exitPoint + rayDirection * 0.001;
                            float nextDistance;
                            vec3 nextNormal;
                            vec4 nextColor;
                            uint nextFlags;
                            uint nextSlot;
                            ivec3 nextCell;
                            ivec3 nextExtent;
                            bool nextHit = TraceClosestWithin(cursor, rayDirection, nextDistance, nextNormal, nextColor,
                                nextFlags, nextSlot, nextCell, nextExtent, false, bend ? 0.001 : values[97], false, true);
                            if (bend && (!nextHit || nextDistance > 0.0))
                            {
                                // 真正离开厚玻璃才折射回空气。侧壁达到临界角时向内部反射，
                                // 继续追踪当前盒，避免把旁边的彩条直接透到玻璃正面。
                                vec3 outgoing = refract(rayDirection, -segmentNormal, ior);
                                if (dot(outgoing, outgoing) < 1e-6)
                                {
                                    rayDirection = reflect(rayDirection, segmentNormal);
                                    if (++internalBounces > 4)
                                    {
                                        accumulated += remaining * Sky(rayDirection);
                                        break;
                                    }
                                    cursor = exitPoint + rayDirection * 0.001;
                                    continue;
                                }
                                rayDirection = normalize(outgoing);
                                cursor = exitPoint + rayDirection * 0.001;
                                nextHit = TraceClosestWithin(cursor, rayDirection, nextDistance, nextNormal, nextColor,
                                    nextFlags, nextSlot, nextCell, nextExtent, false, values[97], false, true);
                                bend = false;
                            }
                            if (nextHit && nextSlot != currentSlot) bend = false;
                            if (values[P_GROUND_SHOWN] > 0.5 && rayDirection.y < -0.00001)
                            {
                                float t = (values[P_TERRAIN_HEIGHT] - cursor.y) / rayDirection.y;
                                if (t > 0.001 && t < nextDistance && InsideArea(P_GROUND_AREA, cursor.xz + rayDirection.xz * t))
                                {
                                    hitPoint = cursor + rayDirection * t;
                                    hitNormal = vec3(0.0, 1.0, 0.0);
                                    hitLinearColor = Ground(cursor, rayDirection, t, false);
                                    hitFlags = 0u;
                                    material = materialSlots[0];
                                    shadeSurface = true;
                                    break;
                                }
                            }
                            if (!nextHit)
                            {
                                accumulated += remaining * Sky(rayDirection);
                                break;
                            }
                            if ((nextFlags & 1u) == 0u)
                            {
                                // 起点处于紧贴的不透明盒中时，盒求交返回出口法线。
                                // 共面入口的正确法线与刚离开的透明层出口相反。
                                hitNormal = nextDistance == 0.0 ? -segmentNormal : nextNormal;
                                if (dot(hitNormal, rayDirection) > 0.0) hitNormal = -hitNormal;
                                hitPoint = cursor + rayDirection * (nextDistance == 0.0 ? -0.001 : nextDistance);
                                hitLinearColor = SrgbToLinear(clamp(nextColor.rgb, vec3(0.0), vec3(1.0)));
                                hitFlags = nextFlags;
                                material = materialSlots[int(nextSlot)];
                                shadeSurface = true;
                                break;
                            }
                            if (nextDistance > 0.0) cursor += rayDirection * (nextDistance + 0.001);
                            currentCell = nextCell;
                            currentExtent = nextExtent;
                            currentColor = nextColor;
                            currentSlot = nextSlot;
                        }
                    }
                    if (shadeSurface)
                        accumulated += remaining * RealtimeShade(hitPoint, hitNormal, rayDirection,
                            hitLinearColor, hitFlags, material, waterHit, state);
                    radiance += accumulated;
                    break;
                }

                float emissiveScale = material.scalars.z >= 0.0 ? material.scalars.z : 1.0;
                if ((hitFlags & 2u) != 0u)
                {
                    // 仿 MagicaVoxel 的材质语义：相机直接看到的发光面用显示亮度，
                    // 间接照明才使用完整辐射强度。灯体因此不会被 48×倍率冲成白块，
                    // 而它照亮房间的能量保持不变。
                    if (bounce == 0)
                    {
                        radiance += throughput * hitLinearColor * min(values[80] * emissiveScale, 2.0);
                    }
                    else
                    {
                        // 发光辐射保留真实强度与色比，路径最终统一执行辐射钳制。
                        float lampPdf = previousBsdfPdf > 0.0
                            ? EmissiveHitPdf(previousVertex, hitPoint, hitNormal) : 0.0;
                        float hitWeight = previousBsdfPdf > 0.0
                            ? previousBsdfPdf / (previousBsdfPdf + lampPdf) : 1.0;
                        radiance += throughput * hitLinearColor * values[80] * emissiveScale * hitWeight;
                    }
                }

                // 路径追踪的随机半球反弹已经通过实际几何自然积分间接遮挡；
                // 再乘一次实时 AO 会重复压暗每个体素表面，并把接触阴影烙成块状脏色。
                // AO 仅由 RealtimeShade 使用，路径追踪不做额外 AO 乘权。

                if ((hitFlags & 1u) != 0u)
                {
                    // 直接光阴影不穿过介质；经过介质的路径仅由 BSDF 命中承担。
                    previousBsdfPdf = 0.0;
                    // 每次从空气进入都按同一菲涅尔权重分配反射和透射能量。
                    // 全反射续段、介质贴合处和内部起点没有新的空气入射面。
                    if (!backfaceHit)
                    {
                        vec3 reflected = reflect(rayDirection, hitNormal);
                        float interfaceIor = material.optics.x >= 1.0 ? material.optics.x : 1.5;
                        float fresnel = DielectricReflectance(-dot(rayDirection, hitNormal),
                            1.0 / interfaceIor, material.optics.y);
                        // 玻璃反射默认追踪真实场景，室内玻璃边缘才能反射身后物体；
                        // 关闭后回退为只采样天空的旧行为
                        if (fresnel > 0.0)
                        {
                            vec3 reflectionRadiance = values[P_GLASS_SCENE_REFLECTION] > 0.5
                                ? GlassSceneReflection(hitPoint + geometricNormal * 0.002, reflected, state,
                                    max(int(values[P_GLASS_REFLECTION_BOUNCES]), 1))
                                : Sky(reflected);
                            radiance += throughput * reflectionRadiance * fresnel;
                        }
                        if (values[33] > 0.5 && fresnel > 0.0)
                        {
                            float interfaceRoughness = clamp(material.scalars.x >= 0.0
                                ? material.scalars.x : values[73], 0.01, 1.0);
                            float glintExponent = clamp(2.0 / (interfaceRoughness * interfaceRoughness) - 2.0, 32.0, 1024.0);
                            vec3 sunGlint = normalize(vec3(values[24], values[25], values[26]));
                            float glint = pow(max(dot(reflected, sunGlint), 0.0), glintExponent);
                            if (glint > 0.001)
                            {
                                float glintVisibility = TraceSoftShadow(
                                    hitPoint + hitNormal * 0.002, hitNormal, sunGlint, 10000.0, state);
                                radiance += throughput * vec3(1.0, 0.97, 0.92) * glint * values[27]
                                    * max(values[P_GLASS_GLINT_INTENSITY], 0.0) * glintVisibility;
                            }
                        }
                        throughput *= 1.0 - fresnel;
                        if (fresnel >= 1.0) break;
                    }
                    translucentPasses++;
                    if (translucentPasses >= 24)
                        break; // 防御上限：一条路径的水气界面进入至多几次

                    // 沿折射方向逐段穿过相邻的同种半透明盒体，直到真正的外表面。
                    // 不能把任意球体或薄玻璃近似成垂直水柱，否则会在内部虚构出口。
                    vec3 sigma = GlassExtinction(material, hitLinearColor, hitColor.a);
                    float scattering = clamp(material.optics.w >= 0.0 ? material.optics.w : 0.15, 0.0, 1.0);
                    float mediumIor = material.optics.x > 1.001 ? material.optics.x : 1.0;
                    bool thinGlass = values[P_THIN_GLASS_ENABLED] > 0.5 && !backfaceHit && mediumIor > 1.0
                        && IsThinGlass(hitPoint, geometricNormal, hitCell, hitExtent, hitSlot, hitColor,
                            values[P_THIN_GLASS_MAX_THICKNESS]);
                    vec3 mediumDirection = rayDirection;
                    if (!thinGlass && mediumIor > 1.0 && !backfaceHit)
                    {
                        vec3 refracted = refract(rayDirection, hitNormal, 1.0 / mediumIor);
                        if (dot(refracted, refracted) > 1e-6)
                        {
                            mediumDirection = normalize(refracted);
                            // 粗糙介质界面扩散透射方向；连续体内部不重复扰动，避免逐格出现噪斑。
                            float interfaceRoughness = clamp(material.scalars.x >= 0.0 ? material.scalars.x : values[73], 0.01, 1.0);
                            float spread = interfaceRoughness * interfaceRoughness * 0.28;
                            if (pathMode && spread > 0.002)
                            {
                                vec3 tangent = normalize(abs(mediumDirection.y) < 0.9
                                    ? cross(mediumDirection, vec3(0.0, 1.0, 0.0))
                                    : cross(mediumDirection, vec3(1.0, 0.0, 0.0)));
                                vec3 bitangent = cross(mediumDirection, tangent);
                                float angle = 6.28318530718 * Random(state);
                                float radius = spread * sqrt(Random(state));
                                vec3 candidate = normalize(mediumDirection + radius *
                                    (cos(angle) * tangent + sin(angle) * bitangent));
                                if (dot(candidate, hitNormal) < -0.0001) mediumDirection = candidate;
                            }
                        }
                    }

                    const float mediumEpsilon = 0.001;
                    vec3 segmentStart = backfaceHit ? rayOrigin : hitPoint;
                    vec3 cursor = segmentStart + mediumDirection * mediumEpsilon;
                    ivec3 mediumCell = hitCell;
                    ivec3 mediumExtent = hitExtent;
                    vec3 exitPoint = segmentStart;
                    vec3 exitNormal = -hitNormal;
                    float chord = 0.0;
                    bool foundExit = false;
                    int internalReflections = 0;
                    for (int mediumStep = 0; mediumStep < 512; mediumStep++)
                    {
                        vec3 boxMin = vec3(values[16], values[17], values[18]) + vec3(mediumCell);
                        vec3 boxMax = boxMin + vec3(mediumExtent);
                        // 起点已知在当前介质盒内，只求三个远面的最小正距离。
                        // 入射点重建到边界时也不会把入口法线错当成出口法线。
                        vec3 farFace = mix(boxMin, boxMax, greaterThan(mediumDirection, vec3(0.0)));
                        vec3 component = abs(mediumDirection);
                        vec3 travel = mix(vec3(3.402823e+38),
                            abs(farFace - clamp(cursor, boxMin, boxMax)) / max(component, vec3(1e-8)),
                            greaterThan(component, vec3(1e-8)));
                        int axis = travel.y < travel.x ? 1 : 0;
                        if (travel.z < travel[axis]) axis = 2;
                        float segmentDistance = travel[axis];
                        exitPoint = clamp(cursor + mediumDirection * segmentDistance, boxMin, boxMax);
                        exitPoint[axis] = farFace[axis];
                        exitNormal = vec3(0.0);
                        exitNormal[axis] = sign(mediumDirection[axis]);
                        chord += segmentDistance + mediumEpsilon;
                        vec3 nextOrigin = exitPoint + mediumDirection * mediumEpsilon;
                        float nextDistance;
                        vec3 nextNormal;
                        vec4 nextColor;
                        uint nextFlags;
                        uint nextSlot;
                        ivec3 nextCell;
                        ivec3 nextExtent;
                        // 只需确定出口紧邻的介质。包含起点的盒按零距离命中，
                        // 不追踪场景远处的表面，直线出盒后也不能再次进入同一凸盒。
                        bool nextHit = TraceClosestWithin(nextOrigin, mediumDirection, nextDistance, nextNormal,
                            nextColor, nextFlags, nextSlot, nextCell, nextExtent, false, mediumEpsilon, false, true);
                        vec3 nextMin = vec3(values[16], values[17], values[18]) + vec3(nextCell);
                        vec3 nextMax = nextMin + vec3(nextExtent);
                        bool insideNext = nextHit && any(notEqual(nextCell, mediumCell)) &&
                            all(greaterThanEqual(nextOrigin, nextMin)) &&
                            all(lessThanEqual(nextOrigin, nextMax));
                        if (!insideNext || (nextFlags & 1u) == 0u || nextSlot != hitSlot ||
                            any(greaterThan(abs(nextColor - hitColor), vec4(0.001))))
                        {
                            // 介质直接贴着不透明池底时并不存在水到空气的出口；
                            // 不应在这里发生全内反射，否则池底会出现黑色块状缺口。
                            float nextMediumIor = insideNext ? mediumIor : 1.0;
                            if (insideNext && (nextFlags & 1u) != 0u)
                            {
                                float nextIor = materialSlots[int(nextSlot)].optics.x;
                                nextMediumIor = nextIor > 1.001 ? nextIor : 1.0;
                            }
                            if (!thinGlass && abs(mediumIor - nextMediumIor) > 0.001)
                            {
                                float eta = mediumIor / nextMediumIor;
                                float f = DielectricReflectance(dot(mediumDirection, exitNormal), eta, material.optics.y);
                                vec3 transmitted = refract(mediumDirection, -exitNormal, eta);
                                bool reflectInside = f >= 1.0 || dot(transmitted, transmitted) < 1e-6;
                                if (!reflectInside && f > 0.0)
                                {
                                    // 按实际菲涅尔概率分支。无需再乘权重，也不扩展第二棵路径树。
                                    float u = gFirstExitSample >= 0.0 ? gFirstExitSample : Random(state);
                                    gFirstExitSample = -1.0;
                                    reflectInside = u < f;
                                }
                                if (reflectInside)
                                {
                                    // 反射后仍在同一盒，不回到场景根节点重复追踪。
                                    if (++internalReflections >= 24) return radiance;
                                    mediumDirection = reflect(mediumDirection, exitNormal);
                                    cursor = exitPoint + mediumDirection * mediumEpsilon;
                                    continue;
                                }
                                mediumDirection = normalize(transmitted);
                            }
                            hasPendingInterface = insideNext;
                            foundExit = true;
                            break;
                        }
                        mediumCell = nextCell;
                        mediumExtent = nextExtent;
                        cursor = nextOrigin;
                    }
                    // 薄板按法向厚度衰减：掠射时若沿用真实弦长，指数衰减会发散成黑边
                    float attenuationChord = thinGlass ? min(chord, values[P_THIN_GLASS_MAX_THICKNESS] * 6.0) : chord;
                    vec3 layerTransmittance = exp(-sigma * attenuationChord);
                    vec3 scatterColor = material.haze.x >= 0.0
                        ? SrgbToLinear(clamp(material.haze.rgb, vec3(0.0), vec3(1.0))) : hitLinearColor;
                    vec3 bodyAmbient = scatterColor * (Sky(vec3(0.0, 1.0, 0.0))
                        + (values[33] > 0.5 ? vec3(values[27] * 0.35) : vec3(0.0)));
                    radiance += throughput * (vec3(1.0) - layerTransmittance) * bodyAmbient * scattering;
                    throughput *= layerTransmittance;
                    if (max(max(throughput.r, throughput.g), throughput.b) < 0.004) break;
                    if (foundExit && hasPendingInterface)
                    {
                        pendingInterface = exitPoint;
                        pendingInterfaceNormal = -exitNormal;
                    }
                    rayDirection = mediumDirection;
                    rayOrigin = exitPoint + rayDirection * mediumEpsilon;
                    continue;
                }

                vec3 sunDirection = normalize(vec3(values[24], values[25], values[26]));
                vec3 lightDirection = sunDirection;
                float metalness = clamp(material.scalars.y >= 0.0 ? material.scalars.y : values[74], 0.0, 1.0);
                float roughness = clamp(material.scalars.x >= 0.0 ? material.scalars.x : values[73], 0.01, 1.0);
                float lightAmount = values[33] > 0.5 ? max(dot(hitNormal, lightDirection), 0.0) : 0.0;
                if (values[85] > 0.5 && lightAmount > 0.0)
                {
                    vec3 shadowVisibility = vec3(TraceSoftShadow(
                        hitPoint + hitNormal * 0.002, hitNormal, lightDirection, 10000.0, state));
                    // 有色玻璃应当把影子染色：按透射率累积后与遮挡混合
                    if (shadowVisibility.x > 0.0 && values[P_GLASS_TRANSMISSION_SHADOW] > 0.5 &&
                        values[P_GLASS_TRANSMISSION_SHADOW_STRENGTH] > 0.0)
                    {
                        vec3 transmissionTint = TraceShadowTransmission(
                            hitPoint + hitNormal * 0.002, lightDirection, 10000.0);
                        shadowVisibility *= mix(vec3(1.0), transmissionTint,
                            clamp(values[P_GLASS_TRANSMISSION_SHADOW_STRENGTH], 0.0, 1.0));
                    }
                    vec3 response = SunSurfaceResponse(hitLinearColor, metalness, roughness, hitNormal, -rayDirection, lightDirection);
                    radiance += throughput * response * vec3(values[28], values[29], values[30]) * values[27] * shadowVisibility;
                }

                // 本地光源没有可被 BSDF 采样命中的几何，直接光采样是唯一可见途径，
                // 因此不受太阳直接光开关影响；该开关只控制太阳直接采样，
                // 本地光源目前只做硬阴影，太阳继续使用软阴影
                radiance += throughput * SceneLocalLightResponse(hitPoint, hitNormal,
                    -rayDirection, hitLinearColor, metalness, roughness, state);

                // 环境柔光只做直接光采样：补光板是虚拟光源，路径不会命中它，
                // 因此不存在与 BSDF 采样重复计能的问题
                radiance += throughput * SoftFillResponse(hitPoint, hitNormal, -rayDirection,
                    hitLinearColor, metalness, roughness, state);

                vec3 samplingOrigin = hitPoint + hitNormal * 0.002;
                radiance += throughput * EmissiveNextEvent(samplingOrigin, hitNormal, -rayDirection,
                    hitLinearColor, metalness, roughness,
                    surfaceBounces + 1 < bounceLimit && bounce + 1 < 32, state);

                // GGX NDF 法线采样与余弦半球采样的混合；两分支使用完整混合 PDF。
                float alpha = max(roughness * roughness, 0.002);
                float hitSpecularScale = material.optics.y >= 0.0 ? material.optics.y : 1.0;
                vec3 f0 = mix(vec3(clamp(values[75] * hitSpecularScale, 0.0, 1.0)), hitLinearColor, metalness);
                vec3 viewDir = -rayDirection;
                float xi1 = min(Random(state), 0.99999994);
                float xi2 = Random(state);
                // 分支概率只依赖当前材质，不能依赖尚未选用的随机微表面法线。
                float fresnelStrength = clamp(max(max(f0.r, f0.g), f0.b), 0.05, 0.95);
                if (Random(state) < fresnelStrength)
                {
                    float cosThetaH = sqrt((1.0 - xi1) / (1.0 + (alpha * alpha - 1.0) * xi1));
                    float sinThetaH = sqrt(max(0.0, 1.0 - cosThetaH * cosThetaH));
                    float azimuth = 6.28318530718 * xi2;
                    vec3 tangentBasisX = normalize(cross(hitNormal,
                        abs(hitNormal.y) < 0.9 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0)));
                    vec3 tangentBasisY = cross(hitNormal, tangentBasisX);
                    vec3 microfacetNormal = normalize(tangentBasisX * sinThetaH * cos(azimuth)
                        + tangentBasisY * sinThetaH * sin(azimuth) + hitNormal * cosThetaH);
                    vec3 specularCandidate = normalize(reflect(rayDirection, microfacetNormal));
                    //镜面采样落到表面下方时该样本贡献为零，不能改走漫反射分支
                    if (dot(specularCandidate, hitNormal) <= 0.0) break;
                    rayDirection = specularCandidate;
                }
                else
                {
                    rayDirection = CosineHemisphere(hitNormal, state);
                }

                // 两个采样分支共用完整混合 PDF 与 BRDF；SunSurfaceResponse 返回 pi*f*cos。
                float mixturePdf = SurfaceSamplingPdf(hitLinearColor, metalness, roughness,
                    hitNormal, viewDir, rayDirection);
                if (mixturePdf <= 0.0 || isnan(mixturePdf) || isinf(mixturePdf)) break;
                throughput *= SunSurfaceResponse(hitLinearColor, metalness, roughness,
                    hitNormal, viewDir, rayDirection) / (3.14159265 * mixturePdf);

                rayOrigin = hitPoint + hitNormal * 0.002;
                previousVertex = rayOrigin;
                previousBsdfPdf = mixturePdf;
                surfaceBounces++;
                if (surfaceBounces >= 2)
                {
                    float survival = clamp(max(max(throughput.r, throughput.g), throughput.b),
                        max(values[76], 0.001), 0.98);
                    if (Random(state) > survival) break;
                    throughput /= survival;
                }
            }
            if (values[P_SCENE_PREVIEW] > 0.5 && editSea.a > 0.0)
            {
                // 无实体时仍要输出混色，否则网格合成会用纯背景覆盖水面。
                // 保留原深度，水面本身不挡住网格或水下模型。
                primarySurfaceHit = true;
                radiance = mix(radiance, editSea.rgb, editSea.a);
            }
            if (values[P_SCENE_PREVIEW] > 0.5 && sliceGhost.a > 0.0)
            {
                primarySurfaceHit = true;
                radiance = mix(radiance, sliceGhost.rgb, sliceGhost.a);
            }
            return min(radiance, vec3(max(values[77], 0.001)));
        }

        vec3 PostProcess(vec3 color, ivec2 pixel, int width, int height, float surfaceDistance);

        // 降噪的 5x5 邻域会与同工作组内相邻像素大量重叠，整组协作预取一次即可：
        // 8x8 工作组需要 12x12 的环形边界，每像素从 50 次 imageLoad 降到约 2.3 次
        const int DenoiseTileSize = 12;
        shared vec4 denoiseColorTile[DenoiseTileSize * DenoiseTileSize];
        shared vec3 denoiseAlbedoTile[DenoiseTileSize * DenoiseTileSize];
        shared vec4 denoiseGuideTile[DenoiseTileSize * DenoiseTileSize];

        // 只有会执行降噪的收尾通道才预取：采样通道里不能出现 barrier，
        // 否则图像边界外的线程提前 return 会让整个工作组卡在屏障上
        bool DenoiseShadingRequested()
        {
            bool pathMode = values[P_MODE_PATH] > 0.5;
            bool denoiseEnabled = values[P_DENOISE_ENABLED] > 0.5;
            bool denoiseBranch = values[P_DISPLAY_PASS] > 0.5 || values[P_DENOISE_PASS] > 0.5 ||
                int(values[P_BLOOM_PASS]) == 1;
            // 实时收尾通道（DisplayPass == 2）复用同一套联合双边降噪：
            // 对应 MagicaVoxel Render 视图的「累积图 → 降噪 → ACES → 泛光」链路
            bool realtimeFinish = !pathMode && values[P_DISPLAY_PASS] > 1.5;
            return denoiseBranch && (realtimeFinish || (pathMode && denoiseEnabled));
        }

        void PrefetchDenoiseTile(ivec2 pixel, int width, int height)
        {
            ivec2 local = ivec2(gl_LocalInvocationID.xy);
            // 组起点由当前像素反推，分块 push constant 偏移因此自动生效
            ivec2 groupOrigin = pixel - local - ivec2(2, 2);
            int threadIndex = local.y * 8 + local.x;
            for (int index = threadIndex; index < DenoiseTileSize * DenoiseTileSize; index += 64)
            {
                ivec2 offset = groupOrigin + ivec2(index % DenoiseTileSize, index / DenoiseTileSize);
                ivec2 clampedPixel = clamp(offset, ivec2(0), ivec2(width - 1, height - 1));
                denoiseColorTile[index] = imageLoad(accumulationImage, clampedPixel);
                vec4 guide = imageLoad(guideImage, clampedPixel);
                if (values[P_MODE_PATH] > 0.5)
                {
                    denoiseAlbedoTile[index] = mod(floor(guide.xyz), 256.0) / 255.0;
                    guide.xyz = floor(guide.xyz / 256.0) / 1024.0 - 1.0;
                }
                denoiseGuideTile[index] = guide;
            }
            barrier();
        }

        vec3 DenoiseAt(ivec2 pixel, int width, int height)
        {
            // pixel 与 width/height 只用于保持调用签名一致，邻域数据来自工作组共享缓冲，
            // 越界坐标已在预取阶段夹紧到图像内
            float strength = clamp(values[93], 0.0, 1.0);
            // 实时通道本身是确定性着色，没有蒙特卡洛噪声，只需轻度平滑
            // 抗锯齿残差与色带；强度过大反而会抹平体素棱线
            if (values[P_MODE_PATH] < 0.5) strength *= 0.55;
            ivec2 local = ivec2(gl_LocalInvocationID.xy) + ivec2(2, 2);
            int ci = local.y * DenoiseTileSize + local.x;
            vec3 center = denoiseColorTile[ci].rgb;
            bool path = values[P_MODE_PATH] > 0.5;
            float noise = denoiseColorTile[ci].a;
            vec3 filtered = vec3(0.0);
            float weightSum = 0.0;
            float centerWeight = 0.0;
            float centerLuma = dot(center, vec3(0.2126, 0.7152, 0.0722));
            vec4 centerGuide = denoiseGuideTile[local.y * DenoiseTileSize + local.x];
            for (int oy = -2; oy <= 2; oy++)
            {
                for (int ox = -2; ox <= 2; ox++)
                {
                    int tileIndex = (local.y + oy) * DenoiseTileSize + (local.x + ox);
                    vec3 neighbor = denoiseColorTile[tileIndex].rgb;
                    float spatial = exp(-float(ox * ox + oy * oy) / (path ? 5.0 : 3.5));
                    float neighborLuma = dot(neighbor, vec3(0.2126, 0.7152, 0.0722));
                    float edge = exp(-abs(neighborLuma - centerLuma) * 10.0);
                    vec4 neighborGuide = denoiseGuideTile[tileIndex];
                    if ((centerGuide.w > 0.0) != (neighborGuide.w > 0.0)) continue;
                    if (path)
                    {
                        vec3 delta = denoiseAlbedoTile[ci] - denoiseAlbedoTile[tileIndex];
                        float other = denoiseColorTile[tileIndex].a;
                        float sigma = sqrt(noise * noise + other * other);
                        float scale = 0.001 + 0.012 * min(centerLuma, neighborLuma) + 2.0 * sigma;
                        // 先扣除估计误差，再比较亮度与色度，保护同色材质上的彩色光影边界。
                        vec3 rgbDiff = (neighbor - center) / scale;
                        float diff = max(abs(neighborLuma - centerLuma) - sigma, 0.0) / scale;
                        edge = exp(-0.5 * diff * diff - 100.0 * dot(delta, delta)
                            - 0.06 * min(dot(rgbDiff, rgbDiff), 64.0) * (1.0 - smoothstep(0.2, 0.8, noise / scale)));
                        // 异常高方差样本可向稳定邻居取色，但不向平滑表面扩散。
                        float floorError = 0.0005 + min(centerLuma, neighborLuma) * 0.005;
                        float reliability = (noise + floorError) / (other + floorError);
                        edge *= clamp(reliability, 0.04, 1.0);
                    }
                    if (centerGuide.w > 0.0)
                    {
                        edge *= pow(max(dot(centerGuide.xyz, neighborGuide.xyz), 0.0), 16.0);
                        edge *= exp(-abs(centerGuide.w - neighborGuide.w) / max(centerGuide.w * 0.02, 0.5));
                    }
                    // 景深边缘的首条射线只代表一个样本，减少它对整幅累积图的影响。
                    if (path && values[P_APERTURE] > 0.0 && centerGuide.w > 0.0)
                    {
                        float coc = values[P_APERTURE] * values[3] *
                            abs(1.0 / centerGuide.w - 1.0 / max(values[P_FOCUS_DISTANCE], 0.01));
                        float d = (neighborLuma - centerLuma) / (0.002 + noise + denoiseColorTile[tileIndex].a);
                        edge = mix(edge, exp(-0.5 * d * d), 0.7 * smoothstep(0.6, 3.0, coc));
                    }
                    float weight = spatial * edge;
                    if (ox == 0 && oy == 0) centerWeight = weight;
                    filtered += neighbor * weight;
                    weightSum += weight;
                }
            }
            // 孤立高方差亮点不能靠自己的中心权重留在图上。仅在邻居充分支持时降低中心票数。
            if (path && weightSum > 3.0)
            {
                float relativeError = noise / max(centerLuma, 0.003);
                float discount = smoothstep(0.25, 0.85, relativeError) * 0.9 * centerWeight;
                filtered -= center * discount;
                weightSum -= discount;
            }
            vec3 color = weightSum > 0.0 ? filtered / weightSum : center;
            return mix(center, max(color, vec3(0.0)), path ? 1.0 - pow(1.0 - strength, 3.0) : strength);
        }

        // 使用独立的 HDR 累积图作为只读输入，避免在同一个派发中读写输出图造成竞争。
        // 对降噪后的基色叠加原图位移差，保留基色的降噪结果和后续 Bloom/曝光。
        vec3 HeatHazeAt(vec3 baseColor, ivec2 pixel, int width, int height)
        {
            float strength = clamp(values[P_WEATHER_HEAT_HAZE], 0.0, 1.0);
            if (strength <= 0.0) return baseColor;
            vec2 uv = (vec2(pixel) + 0.5) / float(height);
            float clock = values[P_WEATHER_TIME];
            float seed = values[P_WEATHER_SEED];
            vec2 phase = vec2(seed * 0.17, seed * 0.31);
            float x = EnvironmentNoise(uv * vec2(4.0, 9.0) + phase + vec2(0.16, -0.65) * clock) - 0.5;
            float y = EnvironmentNoise(uv * vec2(6.0, 5.0) + phase.yx + vec2(-0.12, -0.48) * clock + 19.0) - 0.5;
            vec2 offset = vec2(x * 7.0, y * 3.5) * strength;
            vec2 target = clamp(vec2(pixel) + offset, vec2(0.0), vec2(width - 1, height - 1));
            ivec2 low = ivec2(floor(target));
            ivec2 high = min(low + ivec2(1), ivec2(width - 1, height - 1));
            vec2 fraction = fract(target);
            vec3 a = mix(imageLoad(accumulationImage, low).rgb,
                imageLoad(accumulationImage, ivec2(high.x, low.y)).rgb, fraction.x);
            vec3 b = mix(imageLoad(accumulationImage, ivec2(low.x, high.y)).rgb,
                imageLoad(accumulationImage, high).rgb, fraction.x);
            vec3 displaced = mix(a, b, fraction.y);
            vec3 source = imageLoad(accumulationImage, pixel).rgb;
            return max(baseColor + displaced - source, vec3(0.0));
        }

        vec3 BloomGather(ivec2 pixel, int width, int height)
        {
            float radius = max(values[112], 1.0);
            float threshold = max(values[111], 0.0);
            vec3 sum = vec3(0.0);
            float weightSum = 0.0;
            for (int tap = 0; tap < 32; tap++)
            {
                float t = (float(tap) + 0.5) / 32.0;
                float angle = float(tap) * 2.39996323;
                // 中心密集、外圈稀疏，让小面积光源也有连续的光晕。
                float diskRadius = t * radius;
                ivec2 samplePixel = clamp(pixel + ivec2(int(cos(angle) * diskRadius),
                    int(sin(angle) * diskRadius)), ivec2(0), ivec2(width - 1, height - 1));
                vec4 source = imageLoad(accumulationImage, samplePixel);
                vec3 sampleColor = source.rgb;
                float luminance = dot(sampleColor, vec3(0.2126, 0.7152, 0.0722));
                float signal = luminance;
                if (values[P_MODE_PATH] > 0.5 && values[P_DENOISE_ENABLED] > 0.5)
                    signal -= min(luminance, source.a * values[P_DENOISE_STRENGTH]);
                float knee = max(0.4 * threshold, 0.0001);
                float soft = clamp(signal - threshold + knee, 0.0, 2.0 * knee);
                float over = max(signal - threshold, soft * soft / (4.0 * knee)) / max(luminance, 1e-4);
                float weight = 1.0 - t * 0.6;
                sum += sampleColor * over * weight;
                weightSum += weight;
            }
            return sum / max(weightSum, 1e-4);
        }

        float GridCoverage(vec2 point, vec2 footprint, float stepSize)
        {
            vec2 distanceToLine = abs(fract(point / stepSize + 0.5) - 0.5) * stepSize;
            vec2 coverage = 1.0 - smoothstep(footprint * 0.05, footprint * 1.05, distanceToLine);
            return max(coverage.x, coverage.y);
        }

        void StoreSceneOutput(ivec2 pixel, vec4 value)
        {
            vec4 temporalValue = value;
            float temporalWeight = clamp(values[P_REALTIME_TEMPORAL_WEIGHT], 0.0, 0.98);
            // 时间混合权重为零时不读写历史：结果与直接输出完全一致，
            // 同时省掉整帧一次全图历史清零，也避免为历史图像切换描述符
            if (values[86] < 0.5 && temporalWeight > 0.0)
            {
                vec4 previousValue = imageLoad(realtimeHistoryRead, pixel);
                // 清空后的历史透明度为0，首帧直接使用当前结果，避免黑帧污染
                if (previousValue.a > 0.0)
                    temporalValue.rgb = mix(value.rgb, previousValue.rgb, temporalWeight);
                imageStore(realtimeHistoryWrite, pixel, vec4(temporalValue.rgb, value.a));
            }
            if (values[63] > 0.5 && values[63] < 1.5)
                imageStore(accumulationImage, pixel, temporalValue);
            else
                imageStore(outputImage, pixel, temporalValue);
        }

        // Storage image 没有硬件线性采样，手动插值以保留 FXAA 的亚像素方向。
        vec3 FxaaSample(vec2 position, ivec2 limit)
        {
            vec2 bounded = clamp(position, vec2(0.0), vec2(limit));
            ivec2 base = ivec2(floor(bounded));
            ivec2 next = min(base + ivec2(1), limit);
            vec2 f = fract(bounded);
            vec3 top = mix(imageLoad(outputImage, base).rgb, imageLoad(outputImage, ivec2(next.x, base.y)).rgb, f.x);
            vec3 bottom = mix(imageLoad(outputImage, ivec2(base.x, next.y)).rgb, imageLoad(outputImage, next).rgb, f.x);
            return mix(top, bottom, f.y);
        }

        // 32 条独立试射线只用于选择预算，正式样本不参与停止判定。
        // RGB 存试采样均值，A 存离差平方和的平方根，避免 half 在暗部过早下溢。
        int AdaptiveBudget(vec4 pilot, int limit)
        {
            float signal = length(pilot.rgb);
            // 极暗或溢出的估计不可靠，保留全额以免漏掉稀少的亮路径。
            if (signal < 0.01 || any(isnan(pilot)) || any(isinf(pilot)) ||
                any(greaterThanEqual(abs(pilot), vec4(65504.0)))) return limit;
            // 按 RGB 均值标准误不超过信号的 0.5% 估算所需样本数。
            float ratio = pilot.a / (0.005 * signal);
            float needed = ratio * ratio / 31.0;
            int halfBudget = (limit + 1) / 2;
            int solidBudget = (limit * 3 + 3) / 4;
            return needed <= float(halfBudget) ? halfBudget :
                needed <= float(solidBudget) ? solidBudget : limit;
        }

        void main()
        {
            ivec2 pixel = ivec2(gl_GlobalInvocationID.xy) + tilePush.tileOffset;
            gSceneOutlineMask = 0.0;
            #ifndef POST_ONLY
            if (values[P_SUN_PASS] > 0.5)
            {
                if (values[P_SUN_PASS] < 1.5) BuildSunDepth(pixel);
                else if (values[P_SUN_PASS] < 2.5) BuildSunReconstruction(pixel);
                else FilterSunReconstruction(pixel);
                return;
            }
            #endif
            int width = int(values[11]);
            int height = int(values[15]);
            bool pathMode = values[86] > 0.5;
            bool bloomRequested = values[109] > 0.5 && values[110] > 0.0 &&
                (pathMode || values[57] < 0.5);
            #ifndef SAMPLE_ONLY
            // 降噪通道要整工作组协作预取邻域，barrier 之前不能让任何线程提前退出，
            // 因此这一步必须排在图像边界判断之前，组内所有线程都会到达
            if (DenoiseShadingRequested()) PrefetchDenoiseTile(pixel, width, height);
            if (pixel.x >= width || pixel.y >= height) return;

            // 先从完整显示图检测边缘并写入中间图，再复制回输出，避免同一通道读写竞争。
            if (values[P_FXAA_PASS] > 1.5)
            {
                imageStore(outputImage, pixel, imageLoad(accumulationImage, pixel));
                return;
            }
            if (values[P_FXAA_PASS] > 0.5)
            {
                ivec2 limit = ivec2(width - 1, height - 1);
                vec4 center = imageLoad(outputImage, pixel);
                vec3 nw = imageLoad(outputImage, clamp(pixel + ivec2(-1, -1), ivec2(0), limit)).rgb;
                vec3 ne = imageLoad(outputImage, clamp(pixel + ivec2(1, -1), ivec2(0), limit)).rgb;
                vec3 sw = imageLoad(outputImage, clamp(pixel + ivec2(-1, 1), ivec2(0), limit)).rgb;
                vec3 se = imageLoad(outputImage, clamp(pixel + ivec2(1, 1), ivec2(0), limit)).rgb;
                vec3 luma = vec3(0.299, 0.587, 0.114);
                float m = dot(center.rgb, luma), a = dot(nw, luma), b = dot(ne, luma), c = dot(sw, luma), d = dot(se, luma);
                float lo = min(m, min(min(a, b), min(c, d)));
                float hi = max(m, max(max(a, b), max(c, d)));
                vec3 result = center.rgb;
                if (hi - lo >= max(0.0312, hi * values[P_FXAA_THRESHOLD]))
                {
                    vec2 direction = vec2(-((a + b) - (c + d)), (a + c) - (b + d));
                    float reduce = max((a + b + c + d) * 0.03125, 0.0078125);
                    direction = clamp(direction / (min(abs(direction.x), abs(direction.y)) + reduce), vec2(-2.0), vec2(2.0));
                    vec2 pos = vec2(pixel);
                    vec3 inner = 0.5 * (FxaaSample(pos - direction / 6.0, limit) + FxaaSample(pos + direction / 6.0, limit));
                    vec3 wide = inner * 0.5 + 0.25 * (FxaaSample(pos - direction * 0.5, limit) + FxaaSample(pos + direction * 0.5, limit));
                    float wideLuma = dot(wide, luma);
                    vec3 filtered = wideLuma < lo || wideLuma > hi ? inner : wide;
                    result = mix(center.rgb, filtered, clamp(values[P_FXAA_STRENGTH], 0.0, 1.0));
                }
                imageStore(accumulationImage, pixel, vec4(result, center.a));
                return;
            }

            // 显示刷新通道：采样已经完成，只按当前后处理参数重算显示颜色，
            // 因此曝光、色调映射、降噪和 Bloom 的变化不需要重新求交。
            // DisplayPass == 2 是非光追实时通道的收尾：线性 HDR → 联合双边降噪
            // → 泛光 → ACES/曝光 → 显示，与 MagicaVoxel Render 视图同一套顺序
            if (values[P_DISPLAY_PASS] > 0.5)
            {
                bool realtimeFinish = values[P_MODE_PATH] < 0.5 && values[P_DISPLAY_PASS] > 1.5;
                bool displayDenoise = realtimeFinish ||
                    (values[P_MODE_PATH] > 0.5 &&
                     values[P_DENOISE_ENABLED] > 0.5 && values[P_DENOISE_STRENGTH] > 0.0);
                vec3 displayBase = displayDenoise ? DenoiseAt(pixel, width, height)
                    : imageLoad(accumulationImage, pixel).rgb;
                displayBase = HeatHazeAt(displayBase, pixel, width, height);
                if (values[P_BLOOM_ENABLED] > 0.5 && values[P_BLOOM_INTENSITY] > 0.0)
                {
                    displayBase += BloomGather(pixel, width, height) *
                        clamp(values[P_BLOOM_INTENSITY], 0.0, 2.0);
                }
                StoreSceneOutput(pixel, vec4(PostProcess(displayBase, pixel, width, height, -1.0), 1.0));
                return;
            }

            if (values[63] > 1.5)
            {
                vec4 base = imageLoad(accumulationImage, pixel);
                if (imageLoad(guideImage, pixel).x > 0.5)
                {
                    bool edge = false;
                    const ivec2 offsets[8] = ivec2[8](ivec2(2, 0), ivec2(-2, 0), ivec2(0, 2), ivec2(0, -2),
                        ivec2(1, 1), ivec2(-1, 1), ivec2(1, -1), ivec2(-1, -1));
                    for (int i = 0; i < 8; i++)
                    {
                        ivec2 neighbor = pixel + offsets[i];
                        if (neighbor.x < 0 || neighbor.y < 0 || neighbor.x >= width || neighbor.y >= height)
                        { edge = true; break; }
                        // Compare view-space depths: a surface behind the selected pixel is
                        // a valid silhouette background; a foreground occluder is not.
                        if (imageLoad(guideImage, neighbor).x < 0.5 &&
                            (imageLoad(guideImage, neighbor).y <= 0.0 ||
                             imageLoad(guideImage, neighbor).y >= imageLoad(guideImage, pixel).y))
                        { edge = true; break; }
                    }
                    if (edge) base = vec4(1.0, 0.784, 0.235, 1.0);
                }
                imageStore(outputImage, pixel, base);
                return;
            }
            bool useDenoise = pathMode && values[92] > 0.5;
            if (values[103] > 0.5 && useDenoise)
            {
                vec3 color = DenoiseAt(pixel, width, height);
                StoreSceneOutput(pixel, vec4(PostProcess(color, pixel, width, height, -1.0), 1.0));
                return;
            }

            // Bloom 合成通道：以（可选降噪后的）HDR 累积为基色，叠加过曝亮部的宽核辉光再统一色调映射
            if (int(values[108]) == 1)
            {
                vec3 base = useDenoise ? DenoiseAt(pixel, width, height)
                    : imageLoad(accumulationImage, pixel).rgb;
                vec3 color = base + BloomGather(pixel, width, height) * clamp(values[110], 0.0, 2.0);
                StoreSceneOutput(pixel, vec4(PostProcess(color, pixel, width, height, -1.0), 1.0));
                return;
            }

            #else
            if (pixel.x >= width || pixel.y >= height) return;
            #endif
            #ifndef POST_ONLY
            int samples = pathMode ? max(int(values[78]), 1) : clamp(int(values[P_REALTIME_AA_SAMPLES]), 1, 16);
            int accumulatedSamples = max(int(values[79]), 0);
            int adaptiveLimit = int(values[P_PATH_ADAPTIVE_LIMIT]);
            int pilotCount = 0;
            int pilotBatch = 0;
            vec4 pilot = vec4(0.0);
            if (adaptiveLimit > 0)
            {
                // 每 4 个正式样本追加 1 条试射线。前 128 个正式样本不早停，
                // 之后试采样图冻结，像素一旦完成就不再访问累积图、导引图与补偿图。
                if (accumulatedSamples >= 128)
                {
                    int budget = AdaptiveBudget(imageLoad(realtimeHistoryRead, pixel), adaptiveLimit);
                    samples = min(samples, budget - accumulatedSamples);
                    if (samples <= 0) return;
                }
                else
                {
                    pilotCount = accumulatedSamples / 4;
                    pilotBatch = (accumulatedSamples + samples) / 4 - pilotCount;
                    if (pilotBatch > 0 && pilotCount > 0)
                    {
                        pilot = imageLoad(realtimeHistoryRead, pixel);
                        pilot.a *= pilot.a;
                    }
                }
            }
            // 渐进太阳阴影需要逐帧变化的采样盘：把帧号混入实时通道的种子；
            // 半影重建与快速预览是确定性的，种子不含帧号，静止画面逐帧一致。
            // 路径追踪始终混入帧号，配合累积缓冲收敛。
            int sunMethod = int(values[P_SUN_METHOD] + 0.5);
            bool progressiveRealtime = !pathMode && sunMethod == 0 && values[115] < 0.5 &&
                values[33] > 0.5 && values[31] > 0.0001;
            if (progressiveRealtime && values[P_REALTIME_TEMPORAL_WEIGHT] == 0.0)
                reflectionSlot = 0;
            uint state = Hash(uint(pixel.x) * 1973u + uint(pixel.y) * 9277u +
                (pathMode ? uint(values[7]) * 26699u + uint(values[88]) :
                    progressiveRealtime ? uint(values[P_SUN_REALTIME_FRAMES]) * 26699u : 0u));
            vec3 origin = vec3(values[0], values[1], values[2]);
            float focalPixels = max(values[3], 1.0);
            vec3 forward = vec3(values[4], values[5], values[6]);
            vec3 right = vec3(values[8], values[9], values[10]);
            vec3 up = vec3(values[12], values[13], values[14]);
            vec3 sampleColor = vec3(0.0);
            bool primarySurfaceHit = false;
            const vec3 lumaWeights = vec3(0.2126, 0.7152, 0.0722);
            float batchM2 = 0.0;
            bool selectedPixel = false;
            float primarySurfaceDistance = 3.402823e+38;
            vec4 guide = vec4(0.0);
            float outlineMaskSum = 0.0;
            for (int sampleIndex = 0; sampleIndex < 80; sampleIndex++)
            {
                if (sampleIndex >= samples + pilotBatch) break;
                bool trial = sampleIndex >= samples;
                // 像素静态分层抖动：每像素固定基准保证网格分层（低样本无团簇颗粒），
                // 帧间黄金比旋转去相关（累积仍收敛到均匀覆盖）
                vec2 jitter = vec2(0.0);
                if (trial)
                {
                    // 试射线在批末用独立种子，不能消耗正式采样的随机序列或改写导引图。
                    state = Hash(Hash(uint(pixel.x) + uint(width) * uint(pixel.y)) ^
                        Hash(0x85ebca6bu + uint(pilotCount)));
                    jitter.x = Random(state) - 0.5;
                    jitter.y = Random(state) - 0.5;
                    gFirstExitSample = Random(state);
                }
                else if (pathMode)
                {
                    float saltX = float(Hash(uint(pixel.x) * 1973u + uint(pixel.y) * 42317u + 11u)) / 4294967296.0;
                    float saltY = float(Hash(uint(pixel.x) * 7393u + uint(pixel.y) * 15211u + 47u)) / 4294967296.0;
                    float sampleNumber = float(accumulatedSamples + sampleIndex);
                    // 独立于像素抖动的加扰基二序列。每个像素的首次非全反射出口分层取样。
                    uint exitScramble = Hash(uint(pixel.x) * 12582917u ^ uint(pixel.y) * 4256249u ^ 0x93215a9bu);
                    gFirstExitSample = float((bitfieldReverse(uint(accumulatedSamples + sampleIndex))
                        ^ exitScramble) >> 8) / 16777216.0;
                    jitter = vec2(fract(saltX + sampleNumber * 0.6180339887),
                        fract(saltY + sampleNumber * 0.7548776662)) - 0.5;
                }
                if (!pathMode && samples > 1)
                {
                    int columns = samples >= 8 ? 4 : 2;
                    int rows = samples / columns;
                    vec2 grid = (vec2(float(sampleIndex % columns) + 0.5, float(sampleIndex / columns) + 0.5)
                        / vec2(float(columns), float(rows))) - 0.5;
                    if (values[P_REALTIME_AA_PATTERN] > 0.5)
                        grid = vec2(grid.x - grid.y, grid.x + grid.y) * 0.70710678;
                    jitter = grid * clamp(values[P_REALTIME_AA_SPREAD], 0.25, 1.0);
                }
                vec2 screenPosition = ((vec2(pixel) + 0.5 + jitter) / vec2(width, height)) * 2.0 - 1.0;
                vec3 sampleOrigin = origin;
                bool orthographic = values[87] < 0.0;
                vec3 direction;
                if (orthographic)
                {
                    // 正交投射盒：相机位置不动，射线起点沿相机平面按屏幕坐标平移，
                    // 所有主射线彼此平行（forward）。每世界格对应的像素数由视口半高给出。
                    float halfHeight = max(-values[87], 0.001);
                    float worldPerPixel = 2.0 * halfHeight / max(float(height), 1.0);
                    vec2 screenPixels = (vec2(pixel) + 0.5 + jitter) - vec2(width, height) * 0.5;
                    sampleOrigin = origin + right * (screenPixels.x * worldPerPixel)
                        - up * (screenPixels.y * worldPerPixel);
                    direction = normalize(forward);
                }
                else
                {
                    if (pathMode && values[87] > 0.0)
                        focalPixels = float(height) / (2.0 * tan(radians(clamp(values[87], 20.0, 120.0)) * 0.5));
                    direction = normalize(forward + right * screenPosition.x * float(width) * 0.5 / focalPixels
                        + up * -screenPosition.y * float(height) * 0.5 / focalPixels);
                }
                if (!orthographic && pathMode && values[84] > 0.5 && values[82] > 0.0)
                {
                    // 每像素旋转的低差异圆盘采样，镜头维度独立于亚像素抖动。
                    uint seq = uint(accumulatedSamples + sampleIndex);
                    uint seed = Hash(uint(pixel.x) + uint(pixel.y) * uint(width));
                    float radius = sqrt(float(bitfieldReverse(seq) ^ seed) / 4294967296.0) * values[82];
                    float angle = 6.28318530718 * fract(float(Hash(seed)) / 4294967296.0 + float(seq) * 0.41421356);
                    if (trial)
                    {
                        radius = sqrt(Random(state)) * values[82];
                        angle = 6.28318530718 * Random(state);
                    }
                    vec2 lens = vec2(cos(angle), sin(angle)) * radius;
                    // 焦距沿相机前向测量：屏幕各处射线应落在同一焦平面上。
                    float focusRayDistance = max(values[83], 0.01) / max(dot(direction, forward), 0.0001);
                    vec3 focusPoint = sampleOrigin + direction * focusRayDistance;
                    vec3 lensOrigin = sampleOrigin + right * lens.x + up * lens.y;
                    sampleOrigin = lensOrigin;
                    direction = normalize(focusPoint - lensOrigin);
                }
                bool sampleSurfaceHit = false;
                float sampleSurfaceDistance = 3.402823e+38;
                vec3 sampleNormal;
                bool sampleSelected;
                gSceneOutlineMask = 0.0;
                vec3 tracedColor = TracePath(sampleOrigin, direction, state, pathMode, screenPosition*.5+.5,
                    sampleSurfaceHit, sampleSurfaceDistance, sampleNormal, sampleSelected);
                if (pathMode && sampleSurfaceHit && values[39] > 0.0 && sampleSurfaceDistance < values[39])
                    tracedColor = mix(Sky(direction), tracedColor, smoothstep(0.0, values[39], sampleSurfaceDistance));
                if (trial)
                {
                    pilotCount++;
                    vec3 delta = tracedColor - pilot.rgb;
                    pilot.rgb += delta / float(pilotCount);
                    pilot.a += dot(delta, delta) * float(pilotCount - 1) / float(pilotCount);
                    continue;
                }
                outlineMaskSum += gSceneOutlineMask;
                // 雾已在 TracePath 的每个弹射段按参与介质处理（实时通道由
                // RealtimeShade 处理），这里不再对主射线做画面近似叠色，避免重复计雾。
                if (pathMode && sampleIndex > 0)
                {
                    float d = dot(tracedColor - sampleColor / float(sampleIndex), lumaWeights);
                    batchM2 += d * d * float(sampleIndex) / float(sampleIndex + 1);
                }
                sampleColor += tracedColor;
                if (sampleIndex == 0) selectedPixel = sampleSelected;
                if (sampleIndex == 0 && sampleSurfaceHit)
                    guide = vec4(sampleNormal, max(sampleSurfaceDistance * dot(direction, forward), 0.0001));
                primarySurfaceHit = primarySurfaceHit || sampleSurfaceHit;
                primarySurfaceDistance = min(primarySurfaceDistance, sampleSurfaceDistance);
            }
            if (pilotBatch > 0)
                imageStore(realtimeHistoryRead, pixel, vec4(pilot.rgb, sqrt(pilot.a)));
            sampleColor /= float(samples);
            gSceneOutlineMask = outlineMaskSum / float(samples);
            if (values[63] > 0.5 && values[63] < 1.5)
                imageStore(guideImage, pixel, vec4(selectedPixel ? 1.0 : 0.0, guide.w, 0.0, 1.0));

            vec3 color = sampleColor;
            if (pathMode)
            {
                imageStore(guideImage, pixel, guide);
                // 只在第二轮开始读补偿项。首轮覆盖历史，旧场景的值不能参与运算。
                vec4 previous = vec4(0.0);
                if (accumulatedSamples > 0)
                    previous = imageLoad(accumulationImage, pixel) + imageLoad(realtimeHistoryWrite, pixel);
                float totalSamples = float(accumulatedSamples + samples);
                color = previous.rgb + (sampleColor - previous.rgb) * (float(samples) / totalSamples);
                // 合并批内与批间方差。复用 HDR 的 alpha 存均值标准误，RGB 仍为未滤波辐射度。
                float n = float(accumulatedSamples);
                float delta = dot(sampleColor - previous.rgb, lumaWeights);
                float m2 = previous.a * previous.a * n * max(n - 1.0, 0.0) + batchM2
                    + delta * delta * n * float(samples) / totalSamples;
                float error = totalSamples > 1.0 ? sqrt(m2 / (totalSamples * (totalSamples - 1.0)))
                    : 0.5 * dot(color, lumaWeights) + 0.02;
                // 显式拆成高低两个 half，防止 2048+ 样本时小增量被反复舍掉。
                // 低位只在下一轮累积时读取；后处理和 HDR 读回继续使用已正确舍入的高位。
                vec4 mean = clamp(vec4(color, error), vec4(-65504.0), vec4(65504.0));
                vec4 rounded = vec4(unpackHalf2x16(packHalf2x16(mean.xy)),
                                    unpackHalf2x16(packHalf2x16(mean.zw)));
                imageStore(accumulationImage, pixel, rounded);
                imageStore(realtimeHistoryWrite, pixel, mean - rounded);
                // 采样阶段只写累积图与导引图：显示图由每轮结束后的显示通道统一写。
                // 跨帧分块时一轮会分几帧提交，若这里顺手写显示图，
                // 已处理横条会和上一轮残留的横条混在同一张图上，收敛过程中出现横向色带
                return;
            }
            // 渲染窗口的非光追通道把尾部拆成两段：这里只写线性 HDR 与法线/深度导引图，
            // 由 DisplayPass == 2 的收尾通道统一降噪、泛光、ACES 并写显示图。
            // 场景窗口（ScenePreview）与选中描边通道仍保持原来的单次出图，不受影响。
            bool realtimeRenderView = values[115] < 0.5 && values[63] < 0.5;
            if (realtimeRenderView)
            {
                // 方案 A 在渲染窗口把逐帧样本累加进 HDR 累积图，权重 1/(n+1)；
                // 参数或相机一变，CPU 侧计数归零，这里自然跳过混合，不会拖影。
                if (progressiveRealtime)
                {
                    float previousFrames = values[P_SUN_REALTIME_FRAMES];
                    if (previousFrames >= 1.0)
                    {
                        vec3 previousColor = imageLoad(accumulationImage, pixel).rgb;
                        color = mix(previousColor, color, 1.0 / (previousFrames + 1.0));
                    }
                }
                imageStore(guideImage, pixel, guide);
                imageStore(accumulationImage, pixel, vec4(color, 1.0));
                return;
            }
            else if (bloomRequested)
            {
                // 实时模式没有路径累积，但 Bloom 仍需要一份当前帧 HDR 输入。
                imageStore(accumulationImage, pixel, vec4(color, 1.0));
            }
            if (!pathMode && values[115] > 0.5 && values[90] > 0.5)
            {
                // 无限解析平面；像素足迹决定局部层级，不依赖有限补丁或整屏线数预算。
                vec2 offset = vec2(pixel) + 0.5 - vec2(width, height) * 0.5;
                vec3 gridOrigin = origin;
                vec3 ray;
                if (values[87] < 0.0)
                {
                    float wpp = -values[87] * 2.0 / max(float(height), 1.0);
                    gridOrigin += right * (offset.x * wpp) - up * (offset.y * wpp);
                    ray = normalize(forward);
                }
                else ray = forward + right * offset.x / focalPixels - up * offset.y / focalPixels;
                if (abs(ray.y) > 1e-7 && -gridOrigin.y / ray.y > 0.0)
                {
                    float t = -gridOrigin.y / ray.y;
                    // 网格是 y=0 上的真实辅助平面：只有它比该像素的体素命中更近时才覆盖模型。
                    // 用射线的空间距离与 TracePath 的归一化射线距离比较，避免相机角度变化
                    // 时参数化射线造成的深度不一致；模型在网格前方时则保持模型颜色。
                    float gridDistance = t * length(ray);
                    if (gridDistance >= primarySurfaceDistance - max(1e-4, gridDistance * 1e-5))
                    {
                        float outputAlpha = primarySurfaceHit ? 1.0 : 0.0;
                        StoreSceneOutput(pixel, vec4(PostProcess(color, pixel, width, height, primarySurfaceDistance), outputAlpha));
                        return;
                    }
                    vec2 p = (gridOrigin + t * ray).xz;
                    // 正交投影偏移射线起点，只有透视射线的方向差会随距离放大。
                    float gridWpp = values[87] < 0.0
                        ? -values[87] * 2.0 / max(float(height), 1.0) : t / focalPixels;
                    vec3 dx = right * gridWpp;
                    vec3 dy = -up * gridWpp;
                    vec2 dpdx = (dx - ray * dx.y / ray.y).xz;
                    vec2 dpdy = (dy - ray * dy.y / ray.y).xz;
                    vec2 footprint = max(abs(dpdx) + abs(dpdy), vec2(1e-6));
                    float baseStep = max(values[P_GRID_STEP], 0.001);
                    float level = max(0.0, log2(max(footprint.x, footprint.y) * 8.0 / baseStep));
                    float stepSize = baseStep * exp2(floor(level));
                    float blend = smoothstep(0.0, 1.0, fract(level));
                    float fine = GridCoverage(p, footprint, stepSize);
                    float coarse = GridCoverage(p, footprint, stepSize * 2.0);
                    float fade = 1.0 / (1.0 + level * 0.16);
                    float horizon = abs(normalize(ray).y) / (abs(normalize(ray).y) + 0.004);
                    float alpha = mix(fine, coarse, blend) * fade * horizon * 0.72;
                    // 网格只在实际线条覆盖到的像素参与遮挡；不能将无限地面当作
                    // 不透明色板，否则相机位于地面下方时整座模型会被背景色盖住。
                    vec3 background = max(vec3(values[98], values[99], values[100]), vec3(0.0));
                    background = mix(1.055 * pow(background, vec3(1.0 / 2.4)) - 0.055,
                        background * 12.92, lessThanEqual(background, vec3(0.0031308)));
                    vec3 baseColor = primarySurfaceHit
                        ? PostProcess(color, pixel, width, height, primarySurfaceDistance)
                        : background;
                    vec3 composite = mix(baseColor, vec3(0.38, 0.47, 0.59), alpha);
                    StoreSceneOutput(pixel, vec4(composite, 1.0));
                    return;
                }
            }
            // 场景预览允许背景透明，让场景视图绘制自己的底色；渲染视图
            // 必须始终不透明，否则关闭 Bloom 后天空像素 alpha 为 0，会透出视口底色发黑
            float outputAlpha = pathMode || values[115] < 0.5 || primarySurfaceHit ? 1.0 : 0.0;
            StoreSceneOutput(pixel, vec4(PostProcess(color, pixel, width, height, primarySurfaceDistance), outputAlpha));
            #endif
        }

        // 以固定世界网格定义粒子，时间只平移粒子场。DDA 只访问射线经过的网格。
        // 形状、倾角和大小只取决于粒子编号，不随屏幕坐标或采样轮次跳变。
        float SnowMask(vec2 p, float aa, uint id)
        {
            uint mask = uint(clamp(values[P_SNOW_SHAPES], 1.0, 63.0));
            int pick = int(Hash(id + 5u) % uint(bitCount(mask)));
            for (int n = 0; n < pick; ++n) mask &= mask - 1u;
            int shape = findLSB(mask);
            float turn = float(Hash(id + 6u) & 65535u) / 65535.0;
            float a = shape == 3 ? (turn - 0.5) * 0.65 : turn * 6.2831853;
            p = mat2(cos(a), sin(a), -sin(a), cos(a)) * p;
            vec2 q = abs(p);
            float d = length(p) - 1.0;
            if (shape == 1) d = q.x + 0.68*q.y - 0.82;
            if (shape == 2)
            {
                vec2 arm = vec2(dot(q, vec2(0.5,0.8660254)), abs(dot(q,vec2(0.8660254,-0.5))));
                if (arm.y < q.y) q = arm;
                d = min(max(q.y - 0.12, q.x - 1.1),
                    max(abs(q.y - q.x + 0.48) - 0.10, q.x - 0.84));
            }
            if (shape == 3) d = length(vec2(q.x, max(q.y - 1.04, 0.0))) - 0.39;
            if (shape == 4) d = max(q.x,q.y) - 0.81;
            if (shape == 5)
            {
                ivec2 cell = ivec2(floor(vec2(p.x,-p.y)*2.0+2.0));
                if (any(lessThan(cell,ivec2(0))) || any(greaterThan(cell,ivec2(3)))) return 0.0;
                return float((uint(values[P_SNOW_PATTERN]) >> (cell.y*4+cell.x)) & 1u);
            }
            return 1.0 - smoothstep(-aa, aa, d);
        }

        float WeatherField(vec3 camera, vec3 ray, float first, float rayLimit, vec3 velocity,
            float time, float density, uint salt, float focal, bool snow)
        {
            const float cellSize = 2.0;
            vec3 origin = camera - velocity * time;
            ivec3 cell = ivec3(floor((origin + first * ray) / cellSize));
            ivec3 stepCell = ivec3(sign(ray));
            vec3 absRay = max(abs(ray), vec3(1e-7));
            vec3 stepDistance = vec3(cellSize) / absRay;
            vec3 boundary = (vec3(cell) + max(vec3(stepCell), vec3(0.0))) * cellSize;
            vec3 nextDistance = abs((boundary - origin) / absRay);
            if (abs(ray.x) < 1e-7) nextDistance.x = 1e30;
            if (abs(ray.y) < 1e-7) nextDistance.y = 1e30;
            if (abs(ray.z) < 1e-7) nextDistance.z = 1e30;
            vec3 axis = normalize(-velocity);
            float coverage = 0.0;
            // 单位射线三个分量绝对值之和不超过 sqrt(3)，另留起点和轴边界余量。
            int maxCells = int(ceil((rayLimit - first) * 0.867)) + 4;
            for (int i = 0; i < maxCells; ++i)
            {
                uint id = Hash(uint(cell.x) * 73856093u ^ uint(cell.y) * 19349663u ^
                    uint(cell.z) * 83492791u ^ salt);
                float present = float(id & 65535u) / 65535.0;
                if (present < density)
                {
                    vec3 randomCenter = vec3(float(Hash(id + 1u) & 65535u),
                        float(Hash(id + 2u) & 65535u), float(Hash(id + 3u) & 65535u)) / 65535.0;
                    vec3 center = (vec3(cell) + mix(vec3(0.25), vec3(0.75), randomCenter)) * cellSize;
                    vec3 offset = origin - center;
                    float parallel = dot(ray, axis);
                    float axisOffset = snow ? 0.0 : clamp((dot(axis, offset) - parallel * dot(ray, offset)) /
                        max(1.0 - parallel * parallel, 0.001), -0.30, 0.30);
                    vec3 particlePoint = center + axis * axisOffset;
                    float alongRay = dot(particlePoint - origin, ray);
                    if (alongRay > max(first, 0.02) && alongRay < rayLimit)
                    {
                        float separation = length(origin + ray * alongRay - particlePoint);
                        float radius = snow ? mix(0.045, 0.09, float(Hash(id+4u)&65535u)/65535.0)
                            * clamp(values[P_SNOW_SIZE],0.25,3.0) : mix(0.015, 0.03, randomCenter.x);
                        // 正交下每个像素的世界足迹恒定，不随射线行进距离放大。
                        float footprint = values[87] < 0.0
                            ? max(-values[87] * 2.0 / max(values[15], 1.0), 0.001)
                            : max(alongRay / max(focal, 1.0), 0.001);
                        float alpha = (1.0 - smoothstep(radius, radius + footprint, separation)) *
                            min(1.0, radius * 2.0 / footprint);
                        if (snow)
                        {
                            float blur = values[87] < 0.0 || values[P_MODE_PATH] < 0.5 ? 0.0 :
                                values[P_APERTURE] * abs(1.0 - alongRay * dot(ray, vec3(values[4], values[5], values[6]))
                                    / max(values[P_FOCUS_DISTANCE], 0.01));
                            // 粒子中心距网格边界至少半格，避免虚焦盘被格边切断。
                            float spread = min(0.32, sqrt(radius * radius + 0.16 * blur * blur));
                            if (separation > spread * 1.5 + footprint) alpha = 0.0;
                            else
                            {
                                vec3 delta = origin + ray * alongRay - particlePoint;
                                vec2 p = vec2(dot(delta,vec3(values[8],values[9],values[10])),
                                    dot(delta,vec3(values[12],values[13],values[14]))) / spread;
                                float aa = clamp((0.55*footprint + blur*0.14)/spread,0.025,1.0);
                                float disk = 1.0-smoothstep(1.0-aa,1.0+aa,length(p));
                                float unresolved = smoothstep(0.65,1.6,footprint / spread);
                                alpha = mix(SnowMask(p,aa,id),disk,unresolved)
                                    * min(1.0,radius/max(spread,footprint)) * mix(0.55,1.0,randomCenter.z);
                            }
                            alpha *= 1.0 - smoothstep(0.72, 1.0, alongRay / max(values[P_WEATHER_VIEW_DISTANCE], 1.0));
                        }
                        // 镜头附近的粒子渐隐，避免单滴雨在近裁剪面放大成遮住视野的巨条。
                        alpha *= smoothstep(1.0, 5.0, alongRay);
                        float variation = values[P_PRECIPITATION_VARIATION];
                        if (alpha > 0.0 && variation > 0.0)
                        {
                            float patchNoise = EnvironmentNoise(center.xz / values[P_PRECIPITATION_SCALE] + float(salt & 1023u));
                            if (present > density*mix(1.0,smoothstep(0.12,0.74,patchNoise),variation)) alpha = 0.0;
                        }
                        if (alpha > coverage && PrecipitationAllowed(camera + ray * alongRay) &&
                            PrecipitationAllowed(center + velocity * time)) coverage = alpha;
                    }
                }
                float exitDistance = min(nextDistance.x, min(nextDistance.y, nextDistance.z));
                if (exitDistance >= rayLimit || coverage >= 0.98) break;
                if (nextDistance.x <= nextDistance.y && nextDistance.x <= nextDistance.z)
                { cell.x += stepCell.x; nextDistance.x += stepDistance.x; }
                else if (nextDistance.y <= nextDistance.z)
                { cell.y += stepCell.y; nextDistance.y += stepDistance.y; }
                else
                { cell.z += stepCell.z; nextDistance.z += stepDistance.z; }
            }
            return coverage;
        }

        vec3 PostProcess(vec3 color, ivec2 pixel, int width, int height, float surfaceDistance)
        {
            color *= exp2(values[65]);
            color *= vec3(values[68], values[69], values[70]);
            if (values[56] > 0.5)
            {
                float luminance = dot(color, vec3(0.2126, 0.7152, 0.0722));
                color = mix(vec3(luminance), color, max(values[52], 0.0));
                color *= max(values[55], 0.0);
                float angle = radians(values[53]);
                float cs = cos(angle);
                float sn = sin(angle);
                mat3 hue = mat3(
                    0.213 + cs * 0.787 - sn * 0.213, 0.715 - cs * 0.715 - sn * 0.715, 0.072 - cs * 0.072 + sn * 0.928,
                    0.213 - cs * 0.213 + sn * 0.143, 0.715 + cs * 0.285 + sn * 0.140, 0.072 - cs * 0.072 - sn * 0.283,
                    0.213 - cs * 0.213 - sn * 0.787, 0.715 - cs * 0.715 + sn * 0.715, 0.072 + cs * 0.928 + sn * 0.072);
                color = hue * color;
            }
            if (values[67] > 0.0)
            {
                vec2 uv = (vec2(pixel) + 0.5) / vec2(width, height) * 2.0 - 1.0;
                color *= 1.0 - clamp(dot(uv, uv) * values[67], 0.0, 0.85);
            }
            color = max(color, vec3(0.0));
            // 雨雪是世界坐标中的粒子场；收尾通道从导引图取得首表面深度。
            vec2 weatherUv = (vec2(pixel) + 0.5) / vec2(height);
            float weatherTime = values[P_WEATHER_TIME];
            float weatherSeed = values[P_WEATHER_SEED];
            vec2 windDirection = vec2(cos(radians(values[P_WEATHER_WIND_DIRECTION])), sin(radians(values[P_WEATHER_WIND_DIRECTION])));
            float windStrength = max(values[P_WEATHER_WIND_STRENGTH], 0.0);
            float stormStrength = clamp(values[P_WEATHER_STORM], 0.0, 1.0);
            float rainDrop = 0.0;
            float snowDrop = 0.0;
            if (values[P_WEATHER_RAIN] > 0.0 || values[P_WEATHER_SNOW] > 0.0)
            {
                vec3 camera = vec3(values[0], values[1], values[2]);
                vec3 forward = vec3(values[4], values[5], values[6]);
                vec3 right = vec3(values[8], values[9], values[10]);
                vec3 up = vec3(values[12], values[13], values[14]);
                float focal = max(values[3], 1.0);
                if (values[P_MODE_PATH] > 0.5 && values[87] > 0.0)
                    focal = float(height) / (2.0 * tan(radians(clamp(values[87], 20.0, 120.0)) * 0.5));
                vec2 screen = vec2(pixel) + 0.5 - vec2(width, height) * 0.5;
                vec3 ray;
                if (values[87] < 0.0)
                {
                    // 正交：雨雪粒子场从该像素对应的相机平面位置出发，方向平行；
                    // 世界距离与透视一致，粒子密度、雾浓度都不会被放大。
                    float wpp = -values[87] * 2.0 / max(float(height), 1.0);
                    camera += right * (screen.x * wpp) - up * (screen.y * wpp);
                    ray = normalize(forward);
                }
                else ray = normalize(forward + right * screen.x / focal - up * screen.y / focal);
                float maxDistance = min(values[P_FAR_CLIP], values[P_WEATHER_VIEW_DISTANCE]);
                if (surfaceDistance < 0.0)
                {
                    float viewDepth = imageLoad(guideImage, pixel).w;
                    if (viewDepth > 0.0) maxDistance = min(maxDistance, viewDepth / max(dot(ray, forward), 1e-5));
                }
                else maxDistance = min(maxDistance, surfaceDistance);
                vec3 wind = vec3(windDirection.x, 0.0, windDirection.y) * windStrength;
                uint weatherHash = uint(weatherSeed) * 2654435761u;
                float first = 0.0;
                bool visible = ClipArea(P_PRECIPITATION_AREA, camera, ray, first, maxDistance);
                if (visible) first = PrecipitationStart(camera, ray, first);
                if (visible && first < maxDistance && values[P_WEATHER_RAIN] > 0.0)
                    rainDrop = WeatherField(camera, ray, first, maxDistance, vec3(wind.x, -8.0, wind.z),
                        weatherTime, clamp(values[P_WEATHER_RAIN], 0.0, 1.0) * 0.12, weatherHash, focal, false);
                if (visible && first < maxDistance && values[P_WEATHER_SNOW] > 0.0)
                    snowDrop = WeatherField(camera, ray, first, maxDistance, vec3(wind.x * 0.4, -1.2, wind.z * 0.4),
                        weatherTime, clamp(values[P_WEATHER_SNOW], 0.0, 1.0) * 0.22, weatherHash ^ 0x9e3779b9u, focal, true);
            }
            color = mix(color, vec3(0.75, 0.86, 0.98), rainDrop * 0.5);
            color = mix(color, vec3(0.94, 0.97, 1.0), snowDrop * 0.9);
            color *= 1.0 - stormStrength * 0.18;
            float lightningRate = max(values[P_WEATHER_LIGHTNING], 0.0);
            float lightningClock = weatherTime * lightningRate * 0.42;
            float lightningCell = floor(lightningClock);
            float lightningOffset = fract(sin(lightningCell * 91.73 + 17.0 + weatherSeed * 0.31) * 43758.5453);
            float lightningPhase = abs(fract(lightningClock) - lightningOffset);
            float flash = (1.0 - smoothstep(0.0, 0.08, lightningPhase)) * step(0.001, lightningRate);
            color += vec3(0.8, 0.85, 1.0) * flash * stormStrength * 0.5;
            // 场景基础预览没有独立收尾输入，保留轻微色偏提示；渲染视图在收尾通道采样位移。
            if (surfaceDistance >= 0.0 && values[P_SCENE_PREVIEW] > 0.5)
            {
                float heatNoise = EnvironmentNoise(weatherUv * vec2(9.0, 17.0) + vec2(0.3, -0.8) * weatherTime + weatherSeed * vec2(0.17, 0.31));
                color = mix(color, color * vec3(1.04, 1.01, 0.95), values[P_WEATHER_HEAT_HAZE] * heatNoise * 0.25);
            }
            if (values[64] > 0.5)
            {
                if (int(values[64]) == 1)
                    color = color / (vec3(1.0) + color);
                else if (int(values[64]) == 2)
                    color = (color * (2.51 * color + 0.03)) / (color * (2.43 * color + 0.59) + 0.14);
                else
                    color = clamp((color * (color * 0.6 + 0.2)) / (color * (color * 0.6 + 0.5) + 0.06), 0.0, 1.0);
            }
            float gamma = max(values[66], 0.01);
            color = pow(color, vec3(1.0 / gamma));
            if (values[56] > 0.5)
                color = (color - 0.5) * max(values[54], 0.0) + 0.5;
            if (values[P_SPLIT_MIX] > 0.0)
            {
                float luminance = dot(clamp(color, 0.0, 1.0), vec3(0.2126, 0.7152, 0.0722));
                float balance = clamp(values[P_SPLIT_BALANCE], 0.05, 0.95);
                float highlightWeight = smoothstep(max(0.0, balance - 0.25), min(1.0, balance + 0.25), luminance);
                vec3 shadowTint = vec3(values[P_SPLIT_SHADOW_R], values[P_SPLIT_SHADOW_G], values[P_SPLIT_SHADOW_B]);
                vec3 highlightTint = vec3(values[P_SPLIT_HIGHLIGHT_R], values[P_SPLIT_HIGHLIGHT_G], values[P_SPLIT_HIGHLIGHT_B]);
                color = mix(color, color * mix(shadowTint, highlightTint, highlightWeight), clamp(values[P_SPLIT_MIX], 0.0, 1.0));
            }
            if (values[P_POSTERIZE_MIX] > 0.0)
            {
                float levels = max(values[P_POSTERIZE_LEVELS], 2.0) - 1.0;
                vec3 quantized = floor(clamp(color, 0.0, 1.0) * levels + 0.5) / levels;
                color = mix(color, quantized, clamp(values[P_POSTERIZE_MIX], 0.0, 1.0));
            }
            if (values[P_FILM_GRAIN_INTENSITY] > 0.0)
            {
                vec2 grainPixel = floor(vec2(pixel) / max(values[P_FILM_GRAIN_SIZE], 1.0));
                float grain = fract(sin(dot(grainPixel, vec2(12.9898, 78.233))) * 43758.5453) - 0.5;
                color += grain * values[P_FILM_GRAIN_INTENSITY] * 0.25;
            }
            if (values[71] > 0.5)
            {
                float noise = fract(sin(dot(vec2(pixel), vec2(12.9898, 78.233))) * 43758.5453) - 0.5;
                color += noise / 255.0;
            }
            color = clamp(color, 0.0, 1.0);
            // MC 准星式反色：描边像素取最终显示色的反色，与底色亮度无关，
            // 这样深色方块自然是浅色棱线、浅色方块自然是深色棱线
            color = mix(color, vec3(1.0) - color, clamp(gSceneOutlineMask, 0.0, 1.0));
            return color;
        }
        """;

    /// <summary>
    /// 把工作集编码为固定布局的 Storage Buffer 字节流
    /// </summary>
    /// <param name="workset">待编码的工作集</param>
    /// <returns>每个体素占用 48 字节的 GPU 数据</returns>
    internal static byte[] PackWorkset(VoxelGpuWorkset workset)
    {
        ArgumentNullException.ThrowIfNull(workset);
        return PackCells(workset.Cells);
    }

    /// <summary>
    /// 按指定顺序编码体素 GPU 数据
    /// </summary>
    /// <param name="cells">待编码体素</param>
    /// <returns>固定布局的体素字节流</returns>
    private static byte[] PackCells(IReadOnlyList<VoxelGpuCell> cells)
    {
        var bytes = new byte[checked(cells.Count * PackedCellSize)];
        if (cells.Count < 100_000)
        {
            PackCellRange(cells, bytes, 0, cells.Count);
            return bytes;
        }

        var rangeSize = Math.Max(655_360, cells.Count / 64);
        System.Threading.Tasks.Parallel.For(0, (cells.Count + rangeSize - 1) / rangeSize,
            new System.Threading.Tasks.ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount - 1, 1, 16),
            },
            rangeIndex =>
            {
                var from = rangeIndex * rangeSize;
                PackCellRange(cells, bytes, from, Math.Min(from + rangeSize, cells.Count));
            });
        return bytes;
    }

    /// <summary>
    /// 打包指定区间的体素记录
    /// </summary>
    private static void PackCellRange(IReadOnlyList<VoxelGpuCell> cells, byte[] bytes, int from, int to)
    {
        for (var index = from; index < to; index++)
        {
            PackCellInto(bytes, index * PackedCellSize, cells[index]);
        }
    }

    /// <summary>
    /// 打包指定区间的格为独立字节流（相对偏移从 0 开始），供增量上传到设备缓冲的对应偏移
    /// </summary>
    private static byte[] PackCellsRange(IReadOnlyList<VoxelGpuCell> cells, int start, int count)
    {
        var bytes = new byte[count * PackedCellSize];
        for (var index = 0; index < count; index++)
        {
            PackCellInto(bytes, index * PackedCellSize, cells[start + index]);
        }

        return bytes;
    }

    /// <summary>
    /// 把单个格图元按 std430 布局写入字节数组指定偏移
    /// </summary>
    private static void PackCellInto(byte[] bytes, int offset, VoxelGpuCell cell)
    {
        var x = cell.X;
        var y = cell.Y;
        var z = cell.Z;
        var materialSlot = cell.Value.MaterialSlot;
        var red = cell.Value.Color.R / 255F;
        var green = cell.Value.Color.G / 255F;
        var blue = cell.Value.Color.B / 255F;
        var alpha = cell.Value.Color.A / 255F;
        var extent = cell.ExtentX | (cell.ExtentY << 8) | (cell.ExtentZ << 16);
        MemoryMarshal.Write(bytes.AsSpan(offset + 0, 4), in x);
        MemoryMarshal.Write(bytes.AsSpan(offset + 4, 4), in y);
        MemoryMarshal.Write(bytes.AsSpan(offset + 8, 4), in z);
        MemoryMarshal.Write(bytes.AsSpan(offset + 12, 4), in extent);
        MemoryMarshal.Write(bytes.AsSpan(offset + 16, 4), in red);
        MemoryMarshal.Write(bytes.AsSpan(offset + 20, 4), in green);
        MemoryMarshal.Write(bytes.AsSpan(offset + 24, 4), in blue);
        MemoryMarshal.Write(bytes.AsSpan(offset + 28, 4), in alpha);
        MemoryMarshal.Write(bytes.AsSpan(offset + 32, 2), in materialSlot);
        var metadata = (uint)materialSlot | ((uint)cell.Value.Flags << 16);
        MemoryMarshal.Write(bytes.AsSpan(offset + 32, 4), in metadata);
    }

    /// <summary>
    /// 创建或扩容设备本地体素缓冲并上传工作集
    /// </summary>
    /// <param name="workset">待上传的工作集</param>
    /// <param name="prepared">后台预建的 BVH 与打包数据；匹配时跳过主线程构建</param>
    private void UploadWorkset(VoxelGpuWorkset workset, PreparedWorkset? prepared = null)
    {
        if (_context is null || _api is not { } api || _context.IsDeviceLost)
        {
            return;
        }

        // 描述符和缓冲会在本次同步里改写，必须等上一轮分块计算结束
        var uploadWaitWatch = Stopwatch.StartNew();
        WaitForComputeIdle();
        LastUploadWaitMs = uploadWaitWatch.Elapsed.TotalMilliseconds;
        var phaseWatch = System.Diagnostics.Stopwatch.StartNew();
        var bvh = prepared?.Bvh ?? VoxelGpuBvh.Build(workset);
        SyncBvhBuildMs = prepared is null ? phaseWatch.Elapsed.TotalMilliseconds : 0;
        phaseWatch.Restart();
        var bytes = prepared?.CellBytes ?? PackCells(bvh.OrderedCells);
        _sceneOrderedCells = bvh.OrderedCells;
        _sceneOrderedOrigin = workset.Origin;
        _sceneSelectionDirty = true;
        // 新上传的体素缓冲里标记位全为零，已有标记需要重新写入
        _cellFlagsAllZero = true;
        // 空场景也要绘制无限网格；描述符保持有效，计数为零时着色器不访问这些占位数据。
        if (bytes.Length == 0) bytes = new byte[PackedCellSize];
        var nodeBytes = bvh.NodeBytes.Length == 0 ? new byte[VoxelGpuBvh.PackedNodeSize] : bvh.NodeBytes;
        SyncPackMs = phaseWatch.Elapsed.TotalMilliseconds;
        phaseWatch.Restart();
        EnsureWorksetBuffers(api, bytes.Length, nodeBytes.Length);

        // 体素与 BVH 合并成一次提交：分开上传会各等一次 GPU 完成，笔刷提交时延迟翻倍
        UploadBytesBatch(new[]
        {
            (bytes, _voxelBuffer, 0L),
            (nodeBytes, _bvhBuffer, 0L),
        });

        _bvhNodeCount = bvh.NodeCount;
        _usingBrickPath = false;
        UpdateComputeDescriptors();
        SyncUploadMs = phaseWatch.Elapsed.TotalMilliseconds;
    }

    /// <summary>只在选中子树或工作集变化时更新 GPU 标记，不在相机导航期间遍历像素。</summary>
    internal void SetSceneSelection(VoxelWorld? selection)
    {
        var version = selection?.ContentVersion ?? -1;
        if (!ReferenceEquals(selection, _sceneSelection) || version != _sceneSelectionVersion)
        {
            _sceneSelection = selection;
            _sceneSelectionVersion = version;
            _sceneSelectionActive = selection is { OccupiedVoxelCount: > 0 } && _sceneOrderedCells.Count > 0;
            _sceneSelectionDirty = true;
        }
    }

    /// <summary>
    /// 设置描边蒙版：只有蒙版里的体素参与棱线描边，场景预览按当前编辑模型传入
    /// </summary>
    /// <param name="mask">描边目标世界；null 表示不限制（配合关闭描边时不会生效）</param>
    internal void SetOutlineMask(VoxelWorld? mask)
    {
        var version = mask?.ContentVersion ?? -1;
        if (!ReferenceEquals(mask, _outlineMask) || version != _outlineMaskVersion)
        {
            _outlineMask = mask;
            _outlineMaskVersion = version;
            _outlineMaskActive = mask is { OccupiedVoxelCount: > 0 } && _sceneOrderedCells.Count > 0;
            _outlineMaskLogPending = true;
            // 复用选中标记的脏标记：两者共用同一次标记打包与上传
            _sceneSelectionDirty = true;
        }
    }

    /// <summary>
    /// 打包并上传逐格标记：偏移 36 为选中标记，偏移 40 为描边蒙版标记。
    /// 两张表都为空且上次上传的标记已经全零时直接跳过，避免每次工作集同步都重传整份体素缓冲
    /// </summary>
    internal void FlushCellMarks()
    {
        if (!_sceneSelectionDirty) return;
        _sceneSelectionDirty = false;
        var needsWrite = !(_sceneSelection is null && _outlineMask is null && _cellFlagsAllZero);
        _cellFlagsAllZero = _sceneSelection is null && _outlineMask is null;
        if (!needsWrite) return;
        if (_context is null || _api is null || _voxelBuffer.Handle == 0) return;
        var bytes = PackCells(_sceneOrderedCells);
        var matched = 0;
        for (var index = 0; index < _sceneOrderedCells.Count; index++)
        {
            var cell = _sceneOrderedCells[index];
            var coordinate = new VoxelCoord64(_sceneOrderedOrigin.X + cell.X,
                _sceneOrderedOrigin.Y + cell.Y, _sceneOrderedOrigin.Z + cell.Z);
            uint selected = _sceneSelection is not null && _sceneSelection.TryGet(coordinate, out var value) && value == cell.Value ? 1u : 0u;
            // 描边蒙版只按坐标归属判断：工作集里的体素经过运行时材质重映射，值比较会漏判
            var outlinedCell = _outlineMask is not null && _outlineMask.TryGet(coordinate, out _);
            uint outlined = outlinedCell ? 1u : 0u;
            if (outlinedCell) matched++;
            MemoryMarshal.Write(bytes.AsSpan(index * PackedCellSize + 36, 4), in selected);
            MemoryMarshal.Write(bytes.AsSpan(index * PackedCellSize + 40, 4), in outlined);
        }
        _outlineMaskMatchCount = matched;
        // 蒙版有体素却一格都没命中，说明蒙版坐标与当前工作集对不上；这时若仍按蒙版描边，
        // 画面会完全没有棱线。回落到“整份体素描边”，至少保证绘制模式始终能看到方块边界
        if (_outlineMaskActive && _outlineMask is { OccupiedVoxelCount: > 0 } && matched == 0 && _sceneOrderedCells.Count > 0)
        {
            _outlineMaskActive = false;
            _outlineMaskLogPending = true;
        }
        if (_outlineMaskLogPending)
        {
            _outlineMaskLogPending = false;
            var now = Environment.TickCount64;
            if (now - _outlineMaskLogAtMs > 2000)
            {
                _outlineMaskLogAtMs = now;
                var message = UiText.Format($"描边蒙版：目标 {_outlineMask?.OccupiedVoxelCount ?? 0:N0} 格，") +
                    UiText.Format($"工作集 {_sceneOrderedCells.Count:N0} 格，命中 {matched:N0} 格，按蒙版描边={_outlineMaskActive}");
                if (!_outlineMaskActive) MVoxelLog.Warn(message + "（已回落到整份体素描边）");
                else MVoxelLog.Info(message);
            }
        }
        if (bytes.Length > 0)
        {
            WaitForComputeIdle();
            UploadBytes(bytes, _voxelBuffer, 0);
        }
        // 编辑期间主射线读的是加速结构同序快照，标记必须一起写进去
        PatchAccelerationCellMarks();
        _lastParameters = null;
    }

    /// <summary>
    /// 把逐格选中与描边蒙版标记补写进与加速结构同序的体素快照。
    /// 正常情况下主射线读当前 cells[]，标记已随体素缓冲一起更新；
    /// 只有笔划进行中加速结构落后时才读快照，那时必须单独补写
    /// </summary>
    private void PatchAccelerationCellMarks()
    {
        var cells = _shadowAccelerationCells;
        var acceleration = _shadowAcceleration;
        if (cells is null || acceleration is null || !_shadowAccelerationOriginValid) return;
        var count = cells.Count;
        if (count <= 0 || acceleration.AccelerationCellCount != count) return;
        if (_shadowMarkSelection.Length < count)
        {
            _shadowMarkSelection = new uint[count];
            _shadowMarkOutline = new uint[count];
        }

        var origin = _shadowAccelerationOrigin;
        for (var index = 0; index < count; index++)
        {
            var cell = cells[index];
            var coordinate = new VoxelCoord64(origin.X + cell.X, origin.Y + cell.Y, origin.Z + cell.Z);
            _shadowMarkSelection[index] = _sceneSelection is not null &&
                _sceneSelection.TryGet(coordinate, out var value) && value == cell.Value ? 1u : 0u;
            _shadowMarkOutline[index] = _outlineMask is not null && _outlineMask.TryGet(coordinate, out _) ? 1u : 0u;
        }

        acceleration.WriteCellFlags(_shadowMarkSelection, _shadowMarkOutline, count);
    }

    /// <summary>
    /// 砖路径同步：优先按脏区块增量更新驻留并只上传脏区间；
    /// 首次、结构变化、容量溢出或脏区块超阈值时全量重建驻留并整体上传
    /// </summary>
    private void SyncBrick(VoxelWorld world, long lodSignature, int maximumCells,
        bool greedyMerge, bool includeInterior)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var hasDirty = world.TryTakeDirty(out var dirty);
        BrickResidency.UploadPlan? plan = null;
        var incremental = false;
        if (ReferenceEquals(_lastSyncSource, world) &&
            _brickResidency is { IsEmpty: false } && hasDirty && dirty.Count <= MaxIncrementalChunks)
        {
            incremental = _brickResidency.TryUpdate(world, dirty, out plan, greedyMerge, includeInterior);
        }

        BrickResidency residency;
        if (!incremental)
        {
            LastBrickRejectReason = _brickResidency?.LastRejectReason ?? "first/no-residency";
            residency = _brickResidency = BrickResidency.BuildFull(world, greedyMerge, includeInterior);
            plan = null;
        }
        else
        {
            LastBrickRejectReason = string.Empty;
            residency = _brickResidency!;
        }

        LastSyncUsedIncrementalBrick = incremental;

        SyncWorksetBuildMs = watch.Elapsed.TotalMilliseconds;
        SyncPackMs = 0;
        SyncUploadMs = 0;
        if (_context is not null && _api is { } api)
        {
            if (residency.IsEmpty)
            {
                // 空静态世界在拖动预览里很常见（场景只有一个被拖对象）：此时主几何来自
                // 加速结构的拖动实例，GPU 路径必须保持可用，否则会掉回无深度的 CPU 预览
                UploadWorkset(VoxelGpuWorkset.Empty);
                _sceneOrderedCells = Array.Empty<VoxelGpuCell>();
            }
            else if (incremental && plan is not null)
            {
                UploadBrickRanges(plan);
            }
            else
            {
                UploadBrickFull(residency);
            }
        }

        if (hasDirty)
        {
            world.MarkChunksSynced(dirty);
        }

        _usingBrickPath = false;
        _sceneOrderedCells = Array.Empty<VoxelGpuCell>();
        _sceneSelectionActive = false;
        _workset = VoxelGpuWorkset.CreateForBricks(world.ContentVersion, residency.Anchor,
            residency.Size, residency.Cells, residency.EmissiveCount);
        _lastSyncSource = world;
        _worksetMaximumCells = maximumCells;
        _worksetLodSignature = lodSignature;
        _worksetGreedyMerge = greedyMerge;
        _worksetIncludesInterior = includeInterior;
        _worksetVisibilitySignature = 0;
        SyncTotalCells = residency.OccupiedCount;
        ResetAccumulation();
    }

    /// <summary>
    /// 可见区块常驻池同步：只驻留可见与保守贡献范围内的区块，
    /// 可见性变化时释放不可见区块、补入新可见区块，并只上传变化的池区间
    /// </summary>
    /// <param name="world">体素世界</param>
    /// <param name="lodSignature">LOD 分组签名（池路径恒为 0）</param>
    /// <param name="maximumCells">显存预算格数（池路径恒为 0）</param>
    /// <param name="chunkFilter">区块可见性谓词</param>
    /// <param name="camera">判距相机位置</param>
    /// <param name="visibilitySignature">可见性签名</param>
    private void SyncBrickWindow(VoxelWorld world, long lodSignature, int maximumCells,
        Func<ChunkCoord64, bool> chunkFilter, System.Numerics.Vector3? camera, long visibilitySignature)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        if (_brickPool is null || !ReferenceEquals(_poolSourceWorld, world))
        {
            _brickPool = BrickResidencyPool.Create(world, MaxFullWorksetCells);
            _poolSourceWorld = world;
        }

        var pool = _brickPool;
        var plan = pool.Update(world, chunkFilter, camera);
        SyncWorksetBuildMs = watch.Elapsed.TotalMilliseconds;
        SyncPackMs = 0;
        SyncUploadMs = 0;
        var uploadWatch = System.Diagnostics.Stopwatch.StartNew();
        if (_context is not null && _api is { } api)
        {
            if (pool.IsEmpty)
            {
                // 与 SyncBrick 一致：空静态世界也要保留占位资源，拖动实例才能继续走 GPU
                UploadWorkset(VoxelGpuWorkset.Empty);
                _sceneOrderedCells = Array.Empty<VoxelGpuCell>();
            }
            else if (plan.FullRebuild)
            {
                UploadPoolFull(pool);
            }
            else if (plan.Changed)
            {
                UploadPoolRanges(pool, plan);
            }
        }

        SyncUploadMs = uploadWatch.Elapsed.TotalMilliseconds;

        _usingBrickPath = false;
        _sceneOrderedCells = Array.Empty<VoxelGpuCell>();
        _sceneSelectionActive = false;
        _workset = VoxelGpuWorkset.CreateForBricks(world.ContentVersion, pool.Anchor,
            pool.Size, pool.Cells, pool.EmissiveCount);
        _lastSyncSource = world;
        _worksetMaximumCells = maximumCells;
        _worksetLodSignature = lodSignature;
        _worksetGreedyMerge = true;
        _worksetIncludesInterior = false;
        _worksetVisibilitySignature = visibilitySignature;
        SyncTotalCells = pool.OccupiedCount;
        if (plan.Changed || plan.FullRebuild) ResetAccumulation();
    }

    // 三个调用方均已通过 WaitForComputeIdle 等完本管线的环形栅栏。
    // 工作集缓冲只被这些槽和同步上传命令引用，扩容无需再让窗口和导出队列一起停下。
    private void EnsureWorksetBuffers(Vk api, int cellBytes, int nodeBytes)
    {
        var cells = (ulong)Math.Max(cellBytes, PackedCellSize);
        var nodes = (ulong)Math.Max(nodeBytes, VoxelGpuBvh.PackedNodeSize);
        const BufferUsageFlags usage = BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit;
        if (_voxelBuffer.Handle == 0 || _voxelBufferCapacity < cells)
        {
            DestroyVoxelBuffer(api);
            var size = NextCapacity(cells);
            (_voxelBuffer, _voxelMemory) = CreateBuffer(size, usage, MemoryPropertyFlags.DeviceLocalBit);
            _voxelBufferCapacity = size;
        }
        if (_bvhBuffer.Handle == 0 || _bvhBufferCapacity < nodes)
        {
            DestroyBvhBuffer(api);
            var size = NextCapacity(nodes);
            (_bvhBuffer, _bvhMemory) = CreateBuffer(size, usage, MemoryPropertyFlags.DeviceLocalBit);
            _bvhBufferCapacity = size;
        }
    }

    private void UploadResidencyData(byte[] cells, byte[] nodes)
    {
        // 大型常驻池避免为了合批额外扩容暂存区，在小显存设备上保持原峰值。
        ulong total = (ulong)cells.Length + (ulong)nodes.Length;
        if (total <= _stagingCapacity || total <= 16UL * 1024 * 1024)
            UploadBytesBatch([(cells, _voxelBuffer, 0L), (nodes, _bvhBuffer, 0L)]);
        else
        {
            UploadBytes(cells, _voxelBuffer, 0);
            UploadBytes(nodes, _bvhBuffer, 0);
        }
    }

    /// <summary>
    /// 整份上传常驻池（首次、池容量变化或回退时）
    /// </summary>
    private void UploadPoolFull(BrickResidencyPool pool)
    {
        var api = _api!;
        WaitForComputeIdle();
        var cellBytes = PackCells(pool.Cells);
        if (cellBytes.Length == 0) cellBytes = new byte[PackedCellSize];
        var nodeBytes = pool.Nodes.Length == 0 ? new byte[48] : PackResidencyNodes(pool.Nodes, 0, pool.Nodes.Length);
        EnsureWorksetBuffers(api, cellBytes.Length, nodeBytes.Length);
        EnsureBrickTableBuffer(1);
        UploadResidencyData(cellBytes, nodeBytes);
        _bvhNodeCount = pool.Nodes.Length;
        UpdateComputeDescriptors();
    }

    /// <summary>
    /// 增量上传常驻池中发生变化的格片与节点区间
    /// </summary>
    private void UploadPoolRanges(BrickResidencyPool pool, BrickResidencyPool.WindowUploadPlan plan)
    {
        var cellBytesNeeded = checked((ulong)Math.Max(pool.Cells.Length, 1) * PackedCellSize);
        var nodeBytesNeeded = checked((ulong)Math.Max(pool.Nodes.Length, 1) * 48);
        // 池数组扩容会让 GPU 缓冲长度不足，此时退回整份上传
        if (_voxelBuffer.Handle == 0 || _voxelBufferCapacity < cellBytesNeeded ||
            _bvhBuffer.Handle == 0 || _bvhBufferCapacity < nodeBytesNeeded)
        {
            UploadPoolFull(pool);
            return;
        }

        WaitForComputeIdle();
        var batches = new List<(byte[] Bytes, VkBuffer Destination, long DestinationOffset)>();
        foreach (var (start, count) in plan.CellRanges)
        {
            if (count <= 0) continue;
            batches.Add((PackCellsRange(pool.Cells, start, count), _voxelBuffer, (long)start * PackedCellSize));
        }

        foreach (var (start, count) in plan.NodeRanges)
        {
            if (count <= 0) continue;
            batches.Add((PackResidencyNodes(pool.Nodes, start, count), _bvhBuffer, (long)start * 48));
        }

        // 多段区间合并成一次立即提交，避免每一段都单独等待 GPU 完成
        UploadBytesBatch(batches);
        _bvhNodeCount = pool.Nodes.Length;
    }

    /// <summary>
    /// 全量上传驻留格池与节点池（首次或回退时）
    /// </summary>
    private void UploadBrickFull(BrickResidency residency)
    {
        var api = _api!;
        WaitForComputeIdle();
        var cellBytes = PackCells(residency.Cells);
        var nodeBytes = PackResidencyNodes(residency.Nodes, 0, residency.Nodes.Length);
        EnsureWorksetBuffers(api, cellBytes.Length, nodeBytes.Length);
        EnsureBrickTableBuffer(1);
        UploadResidencyData(cellBytes, nodeBytes);
        _bvhNodeCount = residency.Nodes.Length;
        UpdateComputeDescriptors();
    }

    /// <summary>
    /// 增量上传脏区间：外层节点区间总在计划内，格片与内层子树按脏区块定界
    /// </summary>
    private void UploadBrickRanges(BrickResidency.UploadPlan plan)
    {
        WaitForComputeIdle();
        var batches = new List<(byte[] Bytes, VkBuffer Destination, long DestinationOffset)>();
        foreach (var (start, count) in plan.CellRanges)
        {
            if (count <= 0)
            {
                continue;
            }

            batches.Add((PackCellsRange(_brickResidency!.Cells, start, count), _voxelBuffer,
                (long)start * PackedCellSize));
        }

        foreach (var (start, count) in plan.NodeRanges)
        {
            if (count <= 0)
            {
                continue;
            }

            batches.Add((PackResidencyNodes(_brickResidency!.Nodes, start, count), _bvhBuffer,
                (long)start * 48));
        }

        // 多段区间合并成一次立即提交，避免每一段都单独等待 GPU 完成
        UploadBytesBatch(batches);
        _bvhNodeCount = _brickResidency!.Nodes.Length;
    }

    /// <summary>
    /// 打包节点区间为 std430 字节流
    /// </summary>
    private static byte[] PackResidencyNodes(VoxelBrickWorkset.Node[] nodes, int start, int count)
    {
        var bytes = new byte[count * 48];
        for (var index = 0; index < count; index++)
        {
            var node = nodes[start + index];
            var offset = index * 48;
            WriteInt(bytes, offset + 0, node.MinX);
            WriteInt(bytes, offset + 4, node.MinY);
            WriteInt(bytes, offset + 8, node.MinZ);
            WriteInt(bytes, offset + 12, 0);
            WriteInt(bytes, offset + 16, node.MaxX);
            WriteInt(bytes, offset + 20, node.MaxY);
            WriteInt(bytes, offset + 24, node.MaxZ);
            WriteInt(bytes, offset + 28, 0);
            WriteInt(bytes, offset + 32, node.LinkX);
            WriteInt(bytes, offset + 36, node.LinkY);
            WriteInt(bytes, offset + 40, node.LinkZ);
            WriteInt(bytes, offset + 44, node.LinkW);
        }

        return bytes;
    }

    /// <summary>
    /// 把主机端字节上传到设备缓冲指定字节偏移处
    /// </summary>
    /// <remarks>
    /// 暂存缓冲按最大需求扩容后长期复用
    /// 每次上传都等待立即提交栅栏返回，所以连续上传可以安全复用同一块暂存内存
    /// </remarks>
    private void UploadBytes(byte[] bytes, VkBuffer destination, long destinationByteOffset)
    {
        if (bytes.Length == 0 || _context is null || _api is not { } api || _context.IsDeviceLost)
        {
            return;
        }

        EnsureStagingCapacity((ulong)bytes.Length);
        void* mapped = null;
        Check(api.MapMemory(_device, _stagingMemory, 0, (ulong)bytes.Length, 0, &mapped), UiText.Get("映射上传暂存缓冲"));
        try
        {
            fixed (byte* source = bytes)
            {
                System.Buffer.MemoryCopy(source, mapped, bytes.Length, bytes.Length);
            }
        }
        finally
        {
            api.UnmapMemory(_device, _stagingMemory);
        }

        _context.ExecuteImmediate(commandBuffer =>
            RecordUploadRange(commandBuffer, _stagingBuffer, destination, bytes.Length, destinationByteOffset));
    }

    /// <summary>
    /// 把多段数据合并成一次暂存写入与一次提交。
    /// 每段单独走 UploadBytes 会各等一次 GPU 完成，笔刷提交时体素与 BVH 两段叠加起来就是双倍等待
    /// </summary>
    /// <param name="batches">各段数据、目标缓冲与目标偏移</param>
    private void UploadBytesBatch(IReadOnlyList<(byte[] Bytes, VkBuffer Destination, long DestinationOffset)> batches)
    {
        if (batches.Count == 0 || _context is null || _api is not { } api || _context.IsDeviceLost) return;
        var total = 0L;
        foreach (var item in batches)
        {
            if (item.Bytes.Length > 0) total += item.Bytes.Length;
        }

        if (total <= 0) return;
        EnsureStagingCapacity((ulong)total);
        void* mapped = null;
        Check(api.MapMemory(_device, _stagingMemory, 0, (ulong)total, 0, &mapped), UiText.Get("映射上传暂存缓冲"));
        try
        {
            var stagingOffset = 0L;
            foreach (var item in batches)
            {
                if (item.Bytes.Length == 0) continue;
                fixed (byte* source = item.Bytes)
                {
                    System.Buffer.MemoryCopy(source, (byte*)mapped + stagingOffset,
                        total - stagingOffset, item.Bytes.Length);
                }

                stagingOffset += item.Bytes.Length;
            }
        }
        finally
        {
            api.UnmapMemory(_device, _stagingMemory);
        }

        _context.ExecuteImmediate(commandBuffer =>
        {
            var stagingOffset = 0L;
            foreach (var item in batches)
            {
                if (item.Bytes.Length == 0) continue;
                RecordUploadRange(commandBuffer, _stagingBuffer, item.Destination, item.Bytes.Length,
                    item.DestinationOffset, stagingOffset);
                stagingOffset += item.Bytes.Length;
            }
        });
    }

    /// <summary>
    /// 确保上传暂存缓冲容量足够，不足时扩容复用
    /// </summary>
    /// <param name="required">本次上传需要的字节数</param>
    private void EnsureStagingCapacity(ulong required)
    {
        if (_stagingBuffer.Handle != 0 && _stagingCapacity >= required)
        {
            return;
        }

        var api = _api!;
        WaitForComputeIdle();
        if (_stagingBuffer.Handle != 0)
        {
            api.DestroyBuffer(_device, _stagingBuffer, null);
            api.FreeMemory(_device, _stagingMemory, null);
            _stagingBuffer = default;
            _stagingMemory = default;
            _stagingCapacity = 0;
        }

        _stagingCapacity = NextCapacity(required);
        (_stagingBuffer, _stagingMemory) = CreateBuffer(
            _stagingCapacity,
            BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
    }

    /// <summary>
    /// 等待所有分块计算提交完成并回收环形槽位
    /// </summary>
    /// <remarks>
    /// 描述符集、设备缓冲和输出图像在改写或销毁前必须确认没有命令缓冲仍在引用
    /// 在部分显卡驱动上，改写使用中的描述符会直接导致设备丢失
    /// </remarks>
    private void WaitForComputeIdle()
    {
        if (_context is null || _context.IsDeviceLost)
        {
            return;
        }

        var waitWatch = Stopwatch.StartNew();
        for (var slot = 0; slot < TileRingDepth; slot++)
        {
            if (!_ringInFlight[slot])
            {
                continue;
            }

            _context.WaitAndResetFence(_ringFences[slot]);
            _ringInFlight[slot] = false;
        }

        var elapsed = waitWatch.Elapsed.TotalMilliseconds;
        LastWaitForComputeIdleMs = elapsed;
        WaitForComputeIdleTotalMs += elapsed;
        WaitForComputeIdleCount++;
    }

    /// <summary>
    /// 向字节数组写入一个有符号 32 位整数
    /// </summary>
    private static void WriteInt(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)value;
        bytes[offset + 1] = (byte)(value >> 8);
        bytes[offset + 2] = (byte)(value >> 16);
        bytes[offset + 3] = (byte)(value >> 24);
    }

    /// <summary>
    /// 记录暂存缓冲到目标 Storage Buffer 指定偏移的复制与同步
    /// </summary>
    /// <param name="commandBuffer">当前命令缓冲</param>
    /// <param name="stagingBuffer">主机可见暂存缓冲</param>
    /// <param name="destination">目标设备缓冲</param>
    /// <param name="byteCount">复制字节数</param>
    /// <param name="destinationByteOffset">目标字节偏移</param>
    private void RecordUploadRange(CommandBuffer commandBuffer, VkBuffer stagingBuffer, VkBuffer destination,
        int byteCount, long destinationByteOffset, long stagingByteOffset = 0)
    {
        var api = _api!;
        var copy = new BufferCopy((ulong)stagingByteOffset, (ulong)destinationByteOffset, (ulong)byteCount);
        api.CmdCopyBuffer(commandBuffer, stagingBuffer, destination, 1, in copy);
        BufferMemoryBarrier barrier = new()
        {
            SType = StructureType.BufferMemoryBarrier,
            SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Buffer = destination,
            Offset = (ulong)destinationByteOffset,
            Size = (ulong)byteCount
        };
        api.CmdPipelineBarrier(commandBuffer, PipelineStageFlags.TransferBit,
            PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.FragmentShaderBit,
            0, 0, null, 1, in barrier, 0, null);
    }

    /// <summary>
    /// 创建带有指定用途的 Vulkan 缓冲
    /// </summary>
    /// <param name="size">缓冲字节数</param>
    /// <param name="usage">缓冲用途</param>
    /// <param name="properties">内存属性</param>
    /// <returns>缓冲和对应内存</returns>
    private (VkBuffer Buffer, DeviceMemory Memory) CreateBuffer(ulong size, BufferUsageFlags usage,
        MemoryPropertyFlags properties)
    {
        var api = _api!;
        BufferCreateInfo createInfo = new()
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = usage,
            SharingMode = SharingMode.Exclusive
        };
        VkBuffer buffer = default;
        Check(api.CreateBuffer(_device, &createInfo, null, &buffer), UiText.Get("创建体素工作集缓冲"));
        MemoryRequirements requirements = default;
        api.GetBufferMemoryRequirements(_device, buffer, &requirements);
        DeviceMemory memory = default;
        try
        {
            memory = AllocateMemory(requirements, properties);
            Check(api.BindBufferMemory(_device, buffer, memory, 0), UiText.Get("绑定体素工作集缓冲"));
            return (buffer, memory);
        }
        catch
        {
            api.DestroyBuffer(_device, buffer, null);
            if (memory.Handle != 0) api.FreeMemory(_device, memory, null);
            throw;
        }
    }

    /// <summary>
    /// 按设备内存属性分配工作集内存
    /// </summary>
    /// <param name="requirements">缓冲内存需求</param>
    /// <param name="properties">所需内存属性</param>
    /// <returns>已分配的设备内存</returns>
    private DeviceMemory AllocateMemory(MemoryRequirements requirements, MemoryPropertyFlags properties)
    {
        var api = _api!;
        PhysicalDeviceMemoryProperties memoryProperties = default;
        api.GetPhysicalDeviceMemoryProperties(_context!.PhysicalDevice, &memoryProperties);
        uint index = 0;
        for (; index < memoryProperties.MemoryTypeCount; index++)
        {
            var type = memoryProperties.MemoryTypes[(int)index];
            // 跳过受保护内存：未启用受保护设备特性时使用它属于无效用法
            if ((requirements.MemoryTypeBits & (1u << (int)index)) != 0 &&
                (type.PropertyFlags & MemoryPropertyFlags.ProtectedBit) == 0 &&
                (type.PropertyFlags & properties) == properties)
            {
                break;
            }
        }

        if (index >= memoryProperties.MemoryTypeCount)
        {
            throw new InvalidOperationException(UiText.Format($"没有满足体素工作集内存属性的 Vulkan 内存类型：{properties}"));
        }

        MemoryAllocateInfo allocateInfo = new()
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = requirements.Size,
            MemoryTypeIndex = index
        };
        DeviceMemory memory = default;
        Check(api.AllocateMemory(_device, &allocateInfo, null, &memory), UiText.Get("分配体素工作集内存"));
        return memory;
    }

    /// <summary>
    /// 释放当前体素 Storage Buffer
    /// </summary>
    /// <param name="api">Vulkan API</param>
    private void DestroyVoxelBuffer(Vk api)
    {
        if (_voxelBuffer.Handle == 0)
        {
            return;
        }

        api.DestroyBuffer(_device, _voxelBuffer, null);
        api.FreeMemory(_device, _voxelMemory, null);
        _voxelBuffer = default;
        _voxelMemory = default;
        _voxelBufferCapacity = 0;
    }

    /// <summary>
    /// 释放当前体素 BVH Storage Buffer
    /// </summary>
    /// <param name="api">Vulkan API</param>
    private void DestroyBvhBuffer(Vk api)
    {
        if (_bvhBuffer.Handle == 0)
        {
            return;
        }

        api.DestroyBuffer(_device, _bvhBuffer, null);
        api.FreeMemory(_device, _bvhMemory, null);
        _bvhBuffer = default;
        _bvhMemory = default;
        _bvhBufferCapacity = 0;
        _bvhNodeCount = 0;
    }

    /// <summary>
    /// 销毁砖表缓冲
    /// </summary>
    private void DestroyBrickTableBuffer(Vk api)
    {
        if (_brickTableBuffer.Handle == 0)
        {
            return;
        }

        api.DestroyBuffer(_device, _brickTableBuffer, null);
        api.FreeMemory(_device, _brickTableMemory, null);
        _brickTableBuffer = default;
        _brickTableMemory = default;
        _brickTableCapacity = 0;
    }

    /// <summary>
    /// 确保砖表缓冲存在且容量足够；砖表项为两个 ivec4（区域最小格 + 占用数、格池起始下标），32 字节
    /// </summary>
    /// <param name="entries">所需砖表项数</param>
    private void EnsureBrickTableBuffer(int entries)
    {
        var api = _api!;
        var required = checked((ulong)Math.Max(entries * 32, 512));
        if (_brickTableBuffer.Handle != 0 && _brickTableCapacity >= required)
        {
            return;
        }

        if (_brickTableBuffer.Handle != 0) WaitForComputeIdle();
        DestroyBrickTableBuffer(api);
        (_brickTableBuffer, _brickTableMemory) = CreateBuffer(
            NextCapacity(required),
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.DeviceLocalBit);
        _brickTableCapacity = NextCapacity(required);
    }

    /// <summary>
    /// 计算下一档缓冲容量，减少连续编辑时的重新分配
    /// </summary>
    /// <param name="required">所需最小字节数</param>
    /// <returns>不小于需求的容量</returns>
    private static ulong NextCapacity(ulong required)
    {
        var capacity = 64UL * 1024UL;
        while (capacity < required)
        {
            capacity = checked(capacity * 2UL);
        }

        return capacity;
    }

    /// <summary>
    /// 检查 Vulkan 调用结果
    /// </summary>
    /// <param name="result">Vulkan 返回值</param>
    /// <param name="operation">操作名称</param>
    private static void Check(Result result, string operation)
    {
        if (result != Result.Success)
        {
            throw new InvalidOperationException(UiText.Format($"{operation}失败：{result}"));
        }
    }
}

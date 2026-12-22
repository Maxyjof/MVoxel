using System.Numerics;
using MVoxel.Core;
using MVoxel.Rendering;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 预览是独立的、仅驻内存的一条流水线。播放时不排队：每次发布后直接采样最新姿势。
    // 组合世界是不可变快照，若被原位更新，WorldChanged 会在续算前废弃该轮。
    private sealed class PreviewProbes(StableId owner, long revision, ProbeVolumeComponentData data,
        ProbeBakeQuality quality, ProbeBakeLighting lighting)
    {
        public readonly StableId Owner = owner;
        public readonly long Revision = revision;
        public readonly ProbeVolumeComponentData Data = data;
        public readonly ProbeBakeQuality Quality = quality;
        public readonly ProbeBakeLighting Lighting = lighting;
        public ProbeBakeJob? Job;
        public ProbeBakeJob.Cache? Cache;
        public ProbeVolumeBakeData? Result;
        public WeakReference<VoxelWorld>? World;
        public int Version;
        public Vector3 Position;
        public SceneLight[] Lights = [];
        public long NextCheck;
        public double SampleFrame, PublishedFrame;
        public int Updates, Reused, Lit, PublishedLights;
        public bool Empty;
    }

    private PreviewProbes? _previewProbes;
    private bool _previewProbeTick;
    private bool _animateProbes = true;

    private (SceneObject? Owner, ProbeVolumeComponentData Data) ActiveProbeVolume()
    {
        if (_sceneDocument is { } scene)
        {
            foreach (var item in scene.Objects)
            foreach (var component in item.Components)
            {
                if (!component.Enabled || !SceneComponentTypes.IsProbeVolume(component) || !IsSceneObjectVisible(item))
                    continue;
                return (item, SceneComponentTypes.ReadProbeVolume(component));
            }
        }
        return default;
    }

    private bool InProbePreview => _animateProbes && HasAnimationPreview && _captureTimelineAsset is null &&
        _captureTimelineFrame is null && _samplingVideoBatch is null && _timelinePreviewSource == _probeSessionScene &&
        _sceneDocument != null && ReferenceEquals(_sceneDocument, _timelinePreviewScene);

    // 仅在临时场景、动画体素都已装入时调用。两个视口同帧绘制也只消耗一次时间片。
    private void UpdatePreviewProbes()
    {
        if (!_previewProbeTick || !InProbePreview || _projectOperation.IsRunning || _historyConfirmation != null)
            return;
        _previewProbeTick = false;
        var (owner, data) = ActiveProbeVolume();
        if (owner is null || !data.AutoBake || data.Editing)
        {
            _previewProbes = null;
            return;
        }
        var quality = new ProbeBakeQuality(_renderSettings.ProbeBakeRays, _renderSettings.ProbeBakeMaxProbes,
            _renderSettings.ProbeBakeSmoothing, _renderSettings.ProbeBakeDistance);
        var lighting = BuildProbeLighting();
        var state = _previewProbes;
        if (state is null || state.Owner != owner.Id || state.Data != data || state.Revision != _historySceneRevision ||
            state.Quality != quality || state.Lighting != lighting)
        {
            _previewProbes = state = new(owner.Id, _historySceneRevision, data, quality, lighting)
            {
                Cache = _liveProbeBakeObjectId == owner.Id ? _probeCache : null
            };
        }

        if (state.Job is { WorldChanged: true })
        {
            state.Job = null;
            state.World = null;
        }
        if (state.Job is null)
        {
            var now = Environment.TickCount64;
            if (now < state.NextCheck) return;
            state.NextCheck = now + 100;
            var world = GetRenderWorld(uint.MaxValue, sceneVisibility: true);
            var p = GetObjectWorldPosition(owner);
            var position = new Vector3(p.X, p.Y, p.Z);
            var lights = CollectProbeLights(_sceneDocument!);
            if (state.World is { } reference && reference.TryGetTarget(out var previous) &&
                ReferenceEquals(world, previous) && world.ContentVersion == state.Version &&
                state.Position == position && state.Lights.AsSpan().SequenceEqual(lights))
                return;

            state.World = new(world);
            state.Version = world.ContentVersion;
            state.Position = position;
            state.Lights = lights;
            state.SampleFrame = _animationPreviewRootId.HasValue ? _animationPreviewFrame : _timelineFrame;
            state.Job = ProbeBakeJob.TryCreate(world, position, data, lighting, _historySceneRevision,
                quality, lights, state.Cache);
            if (state.Job is null)
            {
                state.Result = null;
                state.Empty = true;
                state.Cache = null;
                return;
            }
        }

        var job = state.Job;
        if (job.Step(2.5) is not { } result) return;
        // 光源范围未覆盖任何反弹面时沿用原结果引用，避免两条 GPU 管线重复等待和上传。
        if (job.Reused != job.ProbeCount || state.Result is null) state.Result = result;
        state.Cache = job.CompletedCache;
        state.PublishedFrame = state.SampleFrame;
        state.PublishedLights = job.LightCount;
        state.Lit = job.LitProbes;
        state.Reused = job.Reused;
        state.Updates++;
        state.Empty = false;
        state.Job = null;
    }

    private SceneLight[] CollectProbeLights(SceneDocument scene) =>
        CollectSceneLights(scene, uint.MaxValue, o => scene.IsLayerVisible(o.LayerIndex) && IsSceneObjectVisible(o))
            .Select(l => l.Clamped()).Where(l => l.IsActive && l.Color != Vector3.Zero).ToArray();

    // 离开动画预览后立即使用编辑场景的烘焙。临时结果不写入场景、资产或离线序列。
    private ProbeVolumeBakeData? ResolvePreviewProbeBake(SceneObject? owner, ProbeVolumeComponentData data,
        ProbeVolumeBakeData? fallback)
    {
        if (owner is null) return fallback;
        if (InProbePreview && _previewProbes is { } preview && preview.Owner == owner.Id && preview.Data == data &&
            preview.Revision == _historySceneRevision)
        {
            if (preview.Empty) return null;
            if (preview.Result != null) return preview.Result;
        }
        // 手动烘焙写入 Assets/Lighting，组件保存相对 Assets 的路径。
        if (fallback is null && _project != null && !string.IsNullOrWhiteSpace(data.BakedAsset) &&
            data.BakedAsset.StartsWith("Lighting/", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(data.BakedAsset) == data.BakedAsset["Lighting/".Length..])
        {
            var path = Path.Combine(_project.AssetsPath, data.BakedAsset);
            if (File.Exists(path)) fallback = ReadCachedProbeAsset(path);
        }
        return fallback;
    }

    private void PushSceneProbeVolume()
    {
        var (owner, data) = ActiveProbeVolume();
        var bake = owner != null && owner.Id == _liveProbeBakeObjectId ? _liveProbeBake : null;
        PushProbeVolumeGpu(owner, data, ResolvePreviewProbeBake(owner, data, bake), sceneView: true);
    }

    private object? PreviewProbeStatus(StableId id) =>
        HasAnimationPreview && _previewProbes is { } state && state.Owner == id
        ? new
        {
            updates = state.Updates,
            frame = state.Updates == 0 ? (double?)null : state.PublishedFrame,
            pendingFrame = state.Job is null ? (double?)null : state.SampleFrame,
            progress = state.Job?.Progress ?? 1F,
            probeCount = state.Result?.Samples.Count ?? 0,
            reused = state.Reused,
            recomputed = (state.Result?.Samples.Count ?? 0) - state.Reused,
            lights = state.PublishedLights,
            litProbes = state.Lit
        }
        : null;
}

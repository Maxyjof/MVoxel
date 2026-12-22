using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Rendering;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private int _probeFitPadding = 2;
    private ProbeFitPlan? _probeFitPreview;

    private sealed record ProbeFitPlan(StableId ProbeId, StableId? SourceId, int Padding,
        ProbeVolumeComponentData Previous, ProbeVolumeComponentData Next,
        int GridX, int GridY, int GridZ, int Directions)
    {
        public int ProbeCount => GridX * GridY * GridZ;
        public long RayCount => (long)ProbeCount * Directions;
    }

    // 与烘焙共用可见世界和探针网格计算。包围盒上端是最后一个实心格，需包含该格的外表面。
    private ProbeFitPlan PlanProbeFit(SceneObject owner, ComponentRecord component, SceneObject? source, int padding)
    {
        if (padding is < 0 or > 4096) throw new ArgumentOutOfRangeException(nameof(padding));
        if (source is not null && (!IsSceneObjectVisible(source) || !RequireScene().IsLayerVisible(source.LayerIndex) ||
            !source.Components.Any(c => c.Enabled && (SceneComponentTypes.IsVoxelModel(c) ||
                SceneComponentTypes.IsGeneratedVoxelComponent(c)))))
            throw new InvalidOperationException(UiText.Get("请选择可见且启用的体素模型"));
        var world = source is null ? GetRenderWorld(uint.MaxValue, sceneVisibility: true)
            : _objectVoxels.GetEvaluatedWorld(source, RequireScene());
        if (world is null || !world.TryGetBounds(out var min, out var max))
            throw new InvalidOperationException(UiText.Get("范围内没有可用的体素"));

        var position = GetObjectWorldPosition(owner);
        (float Offset, float Size) Axis(long lo, long hi, float pivot)
        {
            var start = (decimal)lo - padding;
            var end = (decimal)hi + padding + 1;
            float size = (float)(end - start);
            float center = (float)((start + end) / 2);
            float offset = center - pivot;
            // 超出浮点精度时宁可明确拒绝，也不让贴边的模型被静默裁掉。
            if (!float.IsFinite(offset) || MathF.Abs(offset) > 1_000_000F || size > 100000F ||
                start < -16777216M || end > 16777216M ||
                Math.Abs((double)(pivot + offset - size * .5F) - (double)start) > .001 ||
                Math.Abs((double)(pivot + offset + size * .5F) - (double)end) > .001)
                throw new InvalidOperationException(UiText.Get("超出探针体积范围或精度，请缩小范围或移动探针对象"));
            return (offset, size);
        }

        var x = Axis(min.X, max.X, position.X);
        var y = Axis(min.Y, max.Y, position.Y);
        var z = Axis(min.Z, max.Z, position.Z);
        var previous = SceneComponentTypes.ReadProbeVolume(component);
        var next = previous with
        {
            OffsetX = x.Offset, OffsetY = y.Offset, OffsetZ = z.Offset,
            SizeX = x.Size, SizeY = y.Size, SizeZ = z.Size
        };
        if (next != previous) next = next with { BakedAsset = string.Empty };
        var grid = ProbeBakeJob.ResolveGrid(next, _renderSettings.ProbeBakeMaxProbes);
        return new(owner.Id, source?.Id, padding, previous, next, grid.X, grid.Y, grid.Z,
            Math.Clamp(_renderSettings.ProbeBakeRays, 8, 256));
    }

    private bool ApplyProbeFit(SceneObject owner, ComponentRecord component, ProbeFitPlan plan)
    {
        if (plan.Previous == plan.Next) return false;
        if (owner.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
        if (_probeBakeJob is not null && _probeBakeObjectId == owner.Id && _probeBakePersist)
            throw new InvalidOperationException(UiText.Get("请等待手动烘焙完成"));
        var id = owner.Id;
        void Invalidate()
        {
            if (_probeBakeObjectId == id)
            {
                _probeBakeJob = null;
                _probeBakeComponent = null;
            }
            if (_liveProbeBakeObjectId == id)
            {
                _liveProbeBakeObjectId = StableId.Empty;
                _liveProbeBake = null;
                _probeCache = null;
            }
            _probeBakedSceneSignature = long.MinValue;
            _probeAutoBakeSeenAt = Environment.TickCount64;
            _probeSceneSignatureDirty = true;
            MarkSceneDocumentDirty();
            _pipeline?.ResetAccumulation();
            _accumulationSignature = string.Empty;
        }
        var before = SceneSerializer.CloneObject(owner);
        SceneComponentTypes.WriteProbeVolume(component, plan.Next);
        _voxelHistory.RecordExecuted(new SceneObjectStateCommand(owner, before, SceneSerializer.CloneObject(owner), Invalidate));
        Invalidate();
        _probeFitPreview = null;
        return true;
    }

    private void DrawProbeFit(SceneObject owner, ComponentRecord component)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("匹配体素范围"))) return;
        SliderInt(UiText.Get("各面留边（格）"), ref _probeFitPadding, 0, 4096);
        var selected = GetSelectedSceneObject();
        // 只在显式预览和应用时求值，避免每帧重组整座场景。
        try
        {
            if (ImGui.Button(UiText.Get("预览可见场景"), new Vector2(-1F, 0F)))
                _probeFitPreview = PlanProbeFit(owner, component, null, _probeFitPadding);
            ImGui.BeginDisabled(selected is null);
            var previewModel = ImGui.Button(UiText.Get("预览所选模型"), new Vector2(-1F, 0F));
            ImGui.EndDisabled();
            if (selected is null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(UiText.Get("请选择可见且启用的体素模型"));
            if (previewModel && selected is not null)
                _probeFitPreview = PlanProbeFit(owner, component, selected, _probeFitPadding);

            if (_probeFitPreview is not { } plan || plan.ProbeId != owner.Id || plan.Padding != _probeFitPadding ||
                plan.SourceId is not null && plan.SourceId != selected?.Id ||
                plan.Previous != SceneComponentTypes.ReadProbeVolume(component))
            {
                _probeFitPreview = null;
                return;
            }
            var size = plan.Next;
            ImGui.TextWrapped(plan.SourceId is null ? UiText.Get("可见场景") : selected!.Name);
            ImGui.TextWrapped(UiText.Format($"拟用尺寸 {size.SizeX:0} × {size.SizeY:0} × {size.SizeZ:0}"));
            ImGui.TextWrapped(UiText.Format($"网格 {plan.GridX} × {plan.GridY} × {plan.GridZ} · {plan.ProbeCount:N0} 个探针 · {plan.RayCount:N0} 条采样射线"));
            var disabled = owner.Locked ? UiText.Get("对象已锁定") :
                plan.Next == plan.Previous ? UiText.Get("探针已匹配该范围") :
                _probeBakeJob is not null && _probeBakePersist && _probeBakeObjectId == owner.Id
                    ? UiText.Get("请等待手动烘焙完成") : null;
            ImGui.BeginDisabled(disabled is not null);
            var apply = ImGui.Button(UiText.Get("应用探针范围"), new Vector2(-1F, 0F));
            ImGui.EndDisabled();
            if (disabled is not null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(disabled);
            if (apply)
            {
                var fresh = PlanProbeFit(owner, component, plan.SourceId is null ? null : selected, _probeFitPadding);
                if (fresh != plan)
                {
                    _probeFitPreview = fresh;
                    SetStatus(UiText.Get("范围或预算已变化，请核对新预览后再次应用"));
                }
                else ApplyProbeFit(owner, component, plan);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException)
        {
            _probeFitPreview = null;
            SetStatus(ex.Message);
        }
    }

    private static EditorCommandEntry[] ProbeFitCommands() =>
    [
        SceneLightCommand(),
        new("probe.fit", UiText.Get("渲染"), UiText.Get("匹配体素范围"),
            UiText.Get("预览探针范围和预算，指定 commit 才应用。默认使用可见场景。"),
            [.. TargetIdOrName,
             Param("sourceId", "string", false, UiText.Get("范围来源模型标识")),
             Param("sourceName", "string", false, UiText.Get("范围来源模型名称")),
             Param("padding", "integer", false, UiText.Get("各面留边 0–4096 格，默认 2")),
             Param("commit", "boolean", false, UiText.Get("应用探针范围"))])
    ];

    private object ExecuteProbeFit(JsonElement args) => RunOnUi(() =>
    {
        RequireAutomationArguments(args, "probe.fit", "commandId", "id", "name", "sourceId", "sourceName", "padding", "commit");
        var scene = RequireScene();
        string? Text(string key) => !args.TryGetProperty(key, out var input) ? null :
            input.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(input.GetString())
                ? input.GetString() : throw new ArgumentException(key);
        SceneObject? Resolve(string? id, string? name)
        {
            if (id is null && name is null) return null;
            if (id is null && scene.Objects.Count(o => o.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
            return FindSceneObject(id, name) ?? throw new ArgumentException(id ?? name);
        }
        var owner = Resolve(Text("id"), Text("name"));
        var source = Resolve(Text("sourceId"), Text("sourceName"));
        var probes = scene.Objects.Where(o => owner is null || o == owner)
            .SelectMany(o => o.Components.Where(SceneComponentTypes.IsProbeVolume).Select(c => (Owner: o, Component: c)))
            .Take(2).ToArray();
        if (probes.Length != 1)
            throw new ArgumentException(UiText.Get("请指定只有一个探针体积的对象"));
        var padding = 2;
        if (args.TryGetProperty("padding", out var p) && (p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out padding)))
            throw new ArgumentException("padding");
        var commit = args.TryGetProperty("commit", out _)
            ? ReadBoolean(args, "commit") ?? throw new ArgumentException("commit") : false;
        var (target, component) = probes[0];
        var plan = PlanProbeFit(target, component, source, padding);
        var next = plan.Next;
        var lastBake = target.Id == _liveProbeBakeObjectId && _liveProbeBake is { } baked
            ? new { probeCount = baked.Samples.Count, reused = _probeLastReused, recomputed = baked.Samples.Count - _probeLastReused,
                lights = _probeLastLights, litProbes = _probeLastLit }
            : null;
        var changed = commit && ApplyProbeFit(target, component, plan);
        return new
        {
            id = target.Id.ToString(), name = target.Name, sourceId = source?.Id.ToString(), padding, changed,
            wouldChange = plan.Previous != next,
            lastBake,
            previewBake = PreviewProbeStatus(target.Id),
            previousSize = new[] { plan.Previous.SizeX, plan.Previous.SizeY, plan.Previous.SizeZ },
            size = new[] { next.SizeX, next.SizeY, next.SizeZ },
            offset = new[] { next.OffsetX, next.OffsetY, next.OffsetZ },
            grid = new[] { plan.GridX, plan.GridY, plan.GridZ },
            probeCount = plan.ProbeCount, rayCount = plan.RayCount, directions = plan.Directions
        };
    });
}

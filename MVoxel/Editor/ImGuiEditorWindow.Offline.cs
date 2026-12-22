using System.Diagnostics;
using CameraVector = OpenTK.Mathematics.Vector3;
using System.Numerics;
using MVoxel.Editor.Rendering;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Editor.Settings;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    // 仅复用场景解析和相机逻辑。此入口不构造 GameWindow、ImGui、交换链或控制服务器。
    internal static void RenderOffline(VulkanWindowContext context, OfflineRenderer.Shot[] shots,
        Action<long, OfflineRenderer.Shot> reserve, Action<int> progress, Action complete, Action? beforeWrite)
    {
        var project = ProjectLayout.Open(shots[0].Project!, ensureDirectories: false);
        var data = PreloadProjectModels(project, CancellationToken.None, _ => { },
            materials: MaterialAsset.LoadFromProject(project));
        if (data.LoadFailed || data.Scene is not { } scene || data.MaterialMap is not { } map)
            throw new InvalidDataException("Cannot load startup scene, voxel models or materials");
        var store = new ObjectVoxelStore();
        store.RestoreReferences(data.ObjectWorlds);
        var byId = scene.Objects.ToDictionary(o => o.Id);
        var defaults = SettingsStore.LoadProject(project).RenderSettings;
        var nature = new EnvironmentGeometry();
        var breakers = new ShoreBreakers();
        var materials = MaterialAsset.PackTable(map.Materials);
        using var pipeline = new VulkanVoxelRenderPipeline(context, pathMode: shots[0].PathTracing);
        uint? previousMask = null;
        MVoxel.Voxels.VoxelWorld? composed = null;
        foreach (var shot in shots)
        {
            var obj = scene.Objects.SingleOrDefault(o => o.Name == shot.Camera &&
                o.Components.Any(c => c.Enabled && SceneComponentTypes.IsCamera(c)))
                ?? throw new InvalidDataException($"Camera not found: {shot.Camera}");
            var mask = SceneComponentTypes.ReadCamera(obj.Components.First(c => c.Enabled && SceneComponentTypes.IsCamera(c))).CullingMask;
            var settings = defaults.CloneForExport();
            scene.Environment.ApplyTo(settings);
            ApplyCameraStack(obj, settings);
            settings.PathTracingEnabled = shot.PathTracing;
            settings.PathMaxAccumulatedSamples = shot.Samples;
            settings.PathSamplesPerFrame = 1;
            if (shot.Oidn) OidnDenoiser.EnsureAvailable();
            settings.PathDenoising = shot.Denoise && !shot.Oidn && !shot.Exr;
            settings.PathAdaptiveSampling = shot.AdaptiveSampling;
            var camera = ToSceneCamera(obj) with { FieldOfViewDegrees = settings.CameraFovDegrees, Orthographic = false };
            if (shot.Position is [var x, var y, var z] && shot.Target is [var tx, var ty, var tz])
            {
                var eye = new CameraVector(x, y, z);
                var target = new CameraVector(tx, ty, tz);
                var forward = (target - eye).Normalized();
                var axis = MathF.Abs(forward.Y) > .9999f ? CameraVector.UnitZ : CameraVector.UnitY;
                var right = CameraVector.Cross(forward, axis).Normalized();
                camera = camera with { Position = eye, Target = target, Forward = forward,
                    Right = right, Up = CameraVector.Cross(right, forward) };
            }
            static Vector3 V(OpenTK.Mathematics.Vector3 v) => new(v.X, v.Y, v.Z);
            var pos = V(camera.Position);
            EnvironmentFrame.Resolve(settings, pos, 0);
            if (previousMask != mask || composed is null)
            {
                foreach (var entry in ObjectVoxelStore.GetVisibleEntries(scene, mask, false))
                    if (entry.Recipe.ValueKind != System.Text.Json.JsonValueKind.Undefined &&
                        store.ModifierError(byId[entry.ObjectId], scene) is { } issue)
                        throw new InvalidDataException($"{byId[entry.ObjectId].Name}: {issue}");
                previousMask = mask;
                composed = store.Compose(scene, mask, false,
                    remap: (id, value) => RemapRuntimeMaterial(map.SlotsByObject, map.Materials, id, value));
            }
            var world = breakers.Apply(nature.Apply(composed, settings, 0), settings, 0, 0);
            reserve(pipeline.HasCurrentWorld(world) ? 0 : world.OccupiedVoxelCount, shot);
            pipeline.SelectMode(shot.PathTracing);
            pipeline.HardwareRayTracingPreferred = !settings.ForceComputePath &&
                (settings.HardwareRayTracingAuto || settings.UseHardwareRayTracing);
            var timer = Stopwatch.StartNew();
            while (pipeline.IsInitializing)
            {
                if (timer.Elapsed.TotalMinutes > 5) throw new TimeoutException("Vulkan pipeline initialization timeout");
                Thread.Sleep(5);
            }
            if (pipeline.InitializationError is { } error) throw new InvalidOperationException(error);
            pipeline.ResetAccumulation();
            pipeline.SetMaterialTable(materials);
            pipeline.SetSceneLights(CollectSceneLights(scene, mask, o => IsSceneObjectVisible(o, byId)));
            pipeline.SyncWorld(world, 0, settings.RenderLod, pos);
            if (!pipeline.IsAvailable) throw new InvalidOperationException(pipeline.InitializationError ?? "GPU workset unavailable");
            int w = shot.Width, h = shot.Height;
            var frame = new VoxelRenderParameters.FrameState(pos, V(camera.Forward), V(camera.Right), V(camera.Up),
                SceneProjection.FocalLength(new Vector2(w, h), camera), w, h, 0, pipeline.RegionMin, pipeline.RegionSize,
                pipeline.StepBudget, pipeline.EmissiveLightCount, 0, false, 0, shot.PathTracing)
                { NearClip = camera.NearClip, FarClip = float.IsFinite(camera.FarClip) ? camera.FarClip : 100_000_000F };
            var update = Stopwatch.StartNew();
            bool progressive = settings.SunEnabled && settings.SunShadowMethod == SunShadowMethod.Progressive &&
                settings.ShadowSoftness > .0001F;
            do
            {
                int n = pipeline.AccumulatedSamples;
                frame = frame with { FrameIndex = n, AccumulatedSamples = n };
                bool submitted = shot.PathTracing
                    ? pipeline.RenderPathView(settings, frame, w, h, displayInterval: shot.Samples)
                    : pipeline.RenderSceneView(settings, frame, w, h);
                if (!submitted) throw new InvalidOperationException("Vulkan render failed");
                if (update.ElapsedMilliseconds >= 1000)
                {
                    progress(pipeline.AccumulatedSamples);
                    update.Restart();
                    if (timer.Elapsed.TotalHours > 2) throw new TimeoutException("Render timeout");
                }
            } while (shot.PathTracing ? pipeline.AccumulatedSamples < shot.Samples :
                progressive && pipeline.RealtimeConvergedFrames < settings.SunAccumulationFrames - 1);
            // 一次 GPU 提交可能持续较长时间。进入降噪和写盘前确认有无快速暂停或取消请求。
            beforeWrite?.Invoke();
            float[]? denoised = null;
            if (shot.Oidn) denoised = pipeline.DenoiseOfflineOidn(shot.Samples, shot.TemporalGroup, shot.Camera,
                updateDisplay: !shot.Exr);
            else pipeline.ResetOidnHistory();
            Directory.CreateDirectory(Path.GetDirectoryName(shot.Path)!);
            if (shot.Exr)
            {
                pipeline.SaveDisplayExr(shot.Path, denoised);
                complete();
                continue;
            }
            var temp = shot.Path + "." + Guid.NewGuid().ToString("N") + ".png";
            try
            {
                if (!pipeline.SaveDisplayPng(temp, propagateErrors: true)) throw new IOException("Cannot read back Vulkan image");
                File.Move(temp, shot.Path);
            }
            finally { File.Delete(temp); }
            complete();
        }
    }
}

using System.Numerics;
using System.Runtime.InteropServices;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor.Rendering.Vulkan;

internal sealed unsafe partial class VulkanVoxelRenderPipeline
{
    // 与动画采样器的 BuildAnimationWorld 保持同一约定。格坐标是体素左下角，
    // 把表面位置还原到上一姿态时旋转中心要加半格。
    internal readonly record struct MotionPose(StableId Id, GridTransform Grid);
    internal sealed record MotionSurface(MotionPose[] Poses, int[] Owners);

    internal sealed class VideoMotionScene
    {
        private readonly List<(MotionPose Pose, VoxelWorld World)> _objects = [];

        internal static VideoMotionScene Capture(SceneDocument scene, ObjectVoxelStore store, uint mask)
        {
            var snapshot = new VideoMotionScene();
            var objects = scene.Objects.ToDictionary(item => item.Id);
            // 先查最上层。稳定排序保留同层同序时场景树的覆盖顺序。
            foreach (var entry in ObjectVoxelStore.GetVisibleEntries(scene, mask, false)
                         .OrderBy(item => item.SortingLayer).ThenBy(item => item.SortingOrder).Reverse())
            {
                var item = objects[entry.ObjectId];
                if (store.GetEvaluatedWorld(item, scene) is not { } world) continue;
                var transform = item.Transform.Mode == TransformMode.Grid ? item.Transform.Grid : GridTransform.Identity;
                snapshot._objects.Add((new MotionPose(item.Id, transform), world));
            }
            return snapshot;
        }

        // 只索引已有区块，不展开整个世界。后台只读当前批次的冻结快照。
        internal MotionSurface Identify(int width, int height, TemporalProjection view, Vector4[] guide)
        {
            var chunks = new Dictionary<ChunkCoord64, List<(int Owner, SparseVoxelChunk Chunk)>>();
            var poses = new MotionPose[_objects.Count + 1];
            poses[0] = new MotionPose(StableId.Empty, GridTransform.Identity);
            for (int i = 0; i < _objects.Count; i++)
            {
                var (pose, world) = _objects[i];
                poses[i + 1] = pose;
                foreach (var key in world.LoadedChunks)
                {
                    if (!world.TryGetChunk(key, out var chunk)) continue;
                    if (!chunks.TryGetValue(key, out var list)) chunks.Add(key, list = []);
                    list.Add((i + 1, chunk));
                }
            }
            var center = new Vector2((width - 1) * .5F, (height - 1) * .5F);
            var owners = new int[guide.Length];
            Parallel.For(0, height, MotionWorkers, y =>
            {
                for (int x = 0; x < width; x++)
                {
                    var index = y * width + x;
                    var g = guide[index];
                    if (!(g.W > 0) || g.X == MathF.Floor(g.X)) continue;
                    owners[index] = -1;
                    // 抖动和景深可能落在别的格内。超过半个编码周期时不猜测归属。
                    var scale = view.Scale(g.W);
                    var radius = view.Fov < 0 ? 0 : view.Aperture * Math.Abs(1 - g.W / Math.Max(.01F, view.Focus));
                    if (!float.IsFinite(scale) || scale * .71F + radius >= 6.9F) continue;
                    var p = view.Origin + view.Forward * g.W +
                        (view.Right * (x - center.X) - view.Up * (y - center.Y)) * scale;
                    var cell = new VoxelCoord64(Cell(p.X, g.X), Cell(p.Y, g.Y), Cell(p.Z, g.Z));
                    var (key, local) = VoxelWorld.Split(cell);
                    if (!chunks.TryGetValue(key, out var candidates)) continue;
                    foreach (var candidate in candidates)
                    {
                        if (!candidate.Chunk.TryGet(local, out _)) continue;
                        owners[index] = candidate.Owner;
                        break;
                    }
                }
            });
            return new MotionSurface(poses, owners);

            static long Cell(float position, float code)
            {
                int residue = (int)((code - MathF.Floor(code)) * 16) - 1;
                return 15L * (long)Math.Round(((double)position - .5 - residue) / 15) + residue;
            }
        }
    }

    private static readonly ParallelOptions MotionWorkers = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };

    private readonly record struct MotionLink(int PreviousOwner, Matrix4x4 Transform, bool Moving);

    internal sealed class MotionField(TemporalFrame frame, TemporalFrame previous)
    {
        private readonly Vector2 _center = new((frame.Width - 1) * .5F, (frame.Height - 1) * .5F);
        private readonly bool _sameCamera = frame.Projection == previous.Projection;
        private readonly MotionLink[] _links = Match(frame.Surface, previous.Surface);

        private static MotionLink[] Match(MotionSurface? current, MotionSurface? prior)
        {
            if (current is null && prior is null) return [new(0, Matrix4x4.Identity, false)];
            if (current is null || prior is null) return [];
            var last = prior.Poses.Select((pose, i) => (pose.Id, i)).ToDictionary(item => item.Id, item => item.i);
            var result = new MotionLink[current.Poses.Length];
            for (var i = 0; i < result.Length; i++)
            {
                var pose = current.Poses[i];
                if (!last.TryGetValue(pose.Id, out var j))
                {
                    result[i] = new(-1, default, false);
                    continue;
                }
                var prev = prior.Poses[j].Grid;
                var now = pose.Grid;
                var r = prev.Rotation.Compose(now.Rotation.Inverse());
                var rotation = new Matrix4x4(r.M00, r.M10, r.M20, 0, r.M01, r.M11, r.M21, 0,
                    r.M02, r.M12, r.M22, 0, 0, 0, 0, 1);
                result[i] = new(j, Matrix4x4.CreateTranslation(-Pivot(now)) * rotation *
                    Matrix4x4.CreateTranslation(Pivot(prev)), now != prev);
            }
            return result;

            static Vector3 Pivot(GridTransform grid) => new(grid.Position.X + .5F, grid.Position.Y + .5F, grid.Position.Z + .5F);
        }

        internal bool Project(int x, int y, int index, out Vector2 pixel, out float z,
            out float motion, out int priorOwner, out Vector4 guide)
        {
            var current = frame.Projection;
            var prior = previous.Projection;
            guide = frame.Guide[index];
            z = guide.W;
            pixel = new Vector2(x, y);
            motion = 0;
            priorOwner = -1;
            int owner = frame.Surface?.Owners[index] ?? 0;
            if (!(z > 0) || !float.IsFinite(z) || (uint)owner >= (uint)_links.Length) return false;
            var link = _links[owner];
            priorOwner = link.PreviousOwner;
            if (priorOwner < 0) return false;
            if (_sameCamera && !link.Moving) return true;
            var shift = current.Origin - prior.Origin;
            if (shift.LengthSquared() > z * z * .04F) return false;
            var offset = pixel - _center;
            var point = current.Forward * z + (current.Right * offset.X - current.Up * offset.Y) * current.Scale(z);
            if (link.Moving)
            {
                point = Vector3.Transform(point + current.Origin, link.Transform) - prior.Origin;
                var normal = Vector3.TransformNormal(new Vector3(N(guide.X), N(guide.Y), N(guide.Z)), link.Transform);
                guide = new Vector4(Pack(normal.X, guide.X), Pack(normal.Y, guide.Y), Pack(normal.Z, guide.Z), z);
            }
            else point += shift;
            z = Vector3.Dot(point, prior.Forward);
            if (!(z > 0) || !float.IsFinite(z)) return false;
            var projected = new Vector2(Vector3.Dot(point, prior.Right), -Vector3.Dot(point, prior.Up)) / prior.Scale(z);
            pixel = projected + _center;
            motion = Vector2.Distance(projected, offset) / Math.Min(frame.Width, frame.Height);
            return motion < .1F && pixel.X >= 0 && pixel.Y >= 0 && pixel.X <= frame.Width - 1 && pixel.Y <= frame.Height - 1;

            static float N(float packed) => ((int)packed >> 8) - 1024;
            static float Pack(float n, float packed) => (n + 1024) * 256 + ((int)packed & 255);
        }

        // 屏幕空间快门以当前帧为中心，双向采样当前线性颜色。历史只提供速度，
        // 不把模糊后的颜色再写回降噪历史，以免静止后仍留下拖尾。
        internal bool Blur(float[] source, float[] output, float shutter)
        {
            int used = 0;
            Parallel.For(0, frame.Height, MotionWorkers, y =>
            {
                var colors = MemoryMarshal.Cast<float, Vector3>(source.AsSpan());
                var target = MemoryMarshal.Cast<float, Vector3>(output.AsSpan());
                bool changed = false;
                for (int x = 0; x < frame.Width; x++)
                {
                    int i = y * frame.Width + x;
                    var color = colors[i];
                    target[i] = color;
                    if (!Project(x, y, i, out var pixel, out _, out var motion, out _, out _) || motion == 0) continue;
                    var delta = (pixel - new Vector2(x, y)) * (shutter / 720);
                    float radius = delta.Length();
                    if (radius < .5F) continue;
                    if (radius > 24) delta *= 24 / radius;
                    int taps = Math.Min(12, (int)Math.Ceiling(radius));
                    var step = delta / taps;
                    var depth = frame.Guide[i].W;
                    var threshold = Math.Max(.05F, frame.Projection.Scale(depth) * 2);
                    var sum = color;
                    int count = 1;
                    for (int direction = -1; direction <= 1; direction += 2)
                    for (int t = 1; t <= taps; t++)
                    {
                        var tx = x + (int)MathF.Round(step.X * t * direction);
                        var ty = y + (int)MathF.Round(step.Y * t * direction);
                        if ((uint)tx >= (uint)frame.Width || (uint)ty >= (uint)frame.Height) break;
                        int j = ty * frame.Width + tx;
                        float d = frame.Guide[j].W;
                        if (!(d > 0) || Math.Abs(d - depth) > threshold * t ||
                            frame.Surface is { } surface && surface.Owners[j] != surface.Owners[i]) break;
                        sum += colors[j];
                        count++;
                    }
                    if (count == 1) continue;
                    target[i] = sum / count;
                    changed = true;
                }
                if (changed) Interlocked.Exchange(ref used, 1);
            });
            return used != 0;
        }
    }
}

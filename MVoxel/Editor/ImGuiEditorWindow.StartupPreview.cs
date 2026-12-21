using System.Diagnostics;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Voxels;
using Vector2 = System.Numerics.Vector2;
using Vector3 = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private readonly StartupPreview _sceneStartup = new(), _renderStartup = new();

    // 首次创建驱动管线时按帧投影体素。只在 UI 线程访问世界，避免和编辑操作并发枚举。
    // 临时构图图像不进入路径追踪累积、截图或导出。
    private sealed class StartupPreview
    {
        private VoxelWorld? _world;
        private int _version;
        private long _stamp;
        private SceneCamera _camera;
        private Vector2 _size;
        private IEnumerator<(VoxelCoord64 Coordinate, VoxelValue Value)>? _cells;
        private byte[] _pixels = [];
        private float[] _depth = [];
        private nint _texture;
        private VulkanImGuiRenderer? _owner;
        private long _started;
        internal long Seconds => _started == 0 ? 0 : (Environment.TickCount64 - _started) / 1000;

        internal void Clear(VulkanImGuiRenderer? renderer)
        {
            if (_owner is null) { _started = 0; return; }
            if (_texture != 0 && renderer == _owner) renderer?.UnregisterTexture(_texture);
            _texture = 0;
            _cells?.Dispose();
            _cells = null;
            _world = null;
            _owner = null;
            _pixels = [];
            _depth = [];
            _started = 0;
        }

        internal void Draw(VulkanImGuiRenderer? renderer, ImDrawListPtr list, VoxelWorld world,
            SceneCamera camera, Vector2 origin, Vector2 size)
        {
            if (renderer is null || size.X < 1 || size.Y < 1) return;
            int width = (int)size.X, height = (int)size.Y;
            if ((long)width * height > 16777216) return;
            if (_started == 0) _started = Environment.TickCount64;
            if (Environment.TickCount64 - _started < 180) return;
            if (_owner != renderer || _world != world || _version != world.ContentVersion || _stamp != world.StructureStamp ||
                _camera != camera || _size != size)
            {
                if (_texture != 0 && _owner == renderer) renderer.UnregisterTexture(_texture);
                _texture = 0;
                _owner = renderer;
                _world = world;
                _version = world.ContentVersion;
                _stamp = world.StructureStamp;
                _camera = camera;
                _size = size;
                _cells?.Dispose();
                _cells = world.EnumerateOccupied().GetEnumerator();
                if (_depth.Length != width * height)
                {
                    _pixels = new byte[width * height * 4];
                    _depth = new float[width * height];
                }
                else Array.Clear(_pixels);
                Array.Fill(_depth, float.PositiveInfinity);
            }
            if (_cells != null)
            {
                long start = Stopwatch.GetTimestamp();
                float focal = SceneProjection.FocalLength(size, camera);
                float orthoScale = camera.Orthographic ? focal / SceneProjection.OrthographicDistance(camera) : 0F;
                int count = 0;
                while (_cells.MoveNext())
                {
                    var (p, value) = _cells.Current;
                    var v = SceneProjection.ToCameraSpace(new Vector3(p.X + .5f, p.Y + .5f, p.Z + .5f), camera);
                    if (v.Z >= SceneProjection.NearPlaneOf(camera) && (camera.FarClip <= 0 || v.Z < camera.FarClip))
                    {
                        float scale = camera.Orthographic ? orthoScale : focal / v.Z;
                        float x = width * .5f + scale * v.X, y = height * .5f - scale * v.Y;
                        float r = scale * .63f;
                        int right = Math.Min(width, (int)MathF.Ceiling(x + r));
                        int bottom = Math.Min(height, (int)MathF.Ceiling(y + r));
                        for (int j = Math.Max(0, (int)(y - r)); j < bottom; j++)
                        for (int i = Math.Max(0, (int)(x - r)); i < right; i++)
                        {
                            int k = j * width + i;
                            if (_depth[k] <= v.Z) continue;
                            _depth[k] = v.Z;
                            _pixels[4*k] = value.Color.R;
                            _pixels[4*k+1] = value.Color.G;
                            _pixels[4*k+2] = value.Color.B;
                            _pixels[4*k+3] = 255;
                        }
                    }
                    if ((++count & 127) == 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 3) return;
                }
                _cells.Dispose();
                _cells = null;
                _texture = renderer.RegisterTexture(_pixels, width, height);
            }
            if (_texture != 0) list.AddImage(_texture, origin, origin + size, Vector2.Zero, Vector2.One);
        }
    }
}

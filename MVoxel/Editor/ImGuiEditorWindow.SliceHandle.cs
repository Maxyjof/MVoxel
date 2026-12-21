using ImGuiNET;
using MVoxel.Core;
using Vector2 = System.Numerics.Vector2;
using Vector3 = OpenTK.Mathematics.Vector3;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private uint SliceTint => ToPackedColor(_sliceOblique
        ? System.Drawing.Color.FromArgb(187, 136, 255) : AxisColor(_sceneSliceAxis));
    private bool _sliceDragging, _sliceHot;
    private Vector2 _sliceStartMouse, _sliceCellsPerPixel;
    private long _sliceStart;

    // 平面与包围盒的 12 条边相交。穿过顶点时可能有重复交点。
    private bool SlicePolygon(Vector2 origin, Vector2 size, SceneCamera camera, Span<Vector3> points,
        out int count, out Vector2 grip, out Vector2 direction, out float scale)
    {
        count = 0;
        grip = direction = default;
        scale = 1;
        float font = ImGui.GetFontSize();
        if (!_sceneSliceEnabled || !_sliceHandle || SlicePosition is not { } position ||
            size.X < font * 10 || size.Y < font * 8 ||
            !TryGetSceneSliceBounds(SceneViewportWorld(), out var min, out var max)) return false;
        var n = SliceNormal;
        var normal = new Vector3(n.X, n.Y, n.Z);
        var pivot = new Vector3(_slicePivot.X, _slicePivot.Y, _slicePivot.Z) + new Vector3(.5F);
        float offset = _sliceOblique ? position : (float)((decimal)position - SliceComponent(_slicePivot));
        offset += _sliceMode switch { SliceMode.Negative => .5F, SliceMode.Positive => -.5F, _ => 0F };
        var center = pivot + normal * offset;
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < 8; i++)
            corners[i] = new((i & 1) == 0 ? min.X : max.X + 1F,
                (i & 2) == 0 ? min.Y : max.Y + 1F, (i & 4) == 0 ? min.Z : max.Z + 1F);
        var sum = Vector3.Zero;
        for (int bit = 1; bit <= 4; bit *= 2)
        for (int i = 0; i < 8; i++)
        {
            if ((i & bit) != 0) continue;
            var a = corners[i];
            var edge = corners[i | bit] - a;
            float length = Vector3.Dot(edge, normal);
            if (MathF.Abs(length) < 1e-6F) continue;
            float t = Vector3.Dot(center - a, normal) / length;
            if (t < 0 || t > 1) continue;
            var point = a + edge * t;
            bool duplicate = false;
            for (int j = 0; j < count; j++) duplicate |= (points[j] - point).LengthSquared < 1e-8F;
            if (duplicate) continue;
            points[count++] = point;
            sum += point;
        }
        if (count > 0) center = sum / count;
        var u = Vector3.Cross(normal, Math.Abs(normal.Y) > .9F ? Vector3.UnitZ : Vector3.UnitY);
        var v = Vector3.Cross(normal, u);
        Span<float> angles = stackalloc float[12];
        var anchor = center;
        float best = float.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            var point = points[i];
            var d = point - center;
            float score = Vector3.Dot(d, camera.Up + camera.Right * .35F);
            if (score > best) { best = score; anchor = point; }
            float angle = MathF.Atan2(Vector3.Dot(d, v), Vector3.Dot(d, u));
            int j = i;
            while (j > 0 && angles[j - 1] > angle)
            {
                points[j] = points[j - 1];
                angles[j] = angles[j - 1];
                j--;
            }
            points[j] = point;
            angles[j] = angle;
        }
        if (!SceneProjection.Project(anchor, origin, size, camera, out grip, out var depth)) return false;
        var margin = new Vector2(font * 3);
        grip = Vector2.Clamp(grip, origin + margin, origin + size - margin);
        var axis = new Vector2(Vector3.Dot(normal, camera.Right), -Vector3.Dot(normal, camera.Up));
        float projected = axis.Length();
        direction = projected < .15F ? -Vector2.UnitY : axis / projected;
        scale = SceneProjection.WorldPerPixel(size, camera, depth) / (projected < .15F ? 1 : projected);
        return true;
    }

    private bool HandleSliceInput(Vector2 origin, Vector2 size, SceneCamera camera, bool available)
    {
        _sliceHot = false;
        if (!_sceneSliceEnabled || !_sliceHandle || !EditorInputFocused)
        {
            _sliceDragging = false;
            return false;
        }
        var mouse = ImGui.GetMousePos();
        if (!_sliceDragging)
        {
            if (!available || _sceneGizmoDragging || _toolDragAnchor != null || _pulling ||
                !SlicePolygon(origin, size, camera, stackalloc Vector3[12], out _, out var grip, out var dir, out float scale))
                return false;
            float radius = ImGui.GetFontSize();
            var delta = mouse - grip;
            if ((delta - dir * Math.Clamp(Vector2.Dot(dir, delta), -radius * 1.65F, radius * 1.65F)).Length() > radius * .8F)
                return false;
            _sliceHot = true;
            if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return true;
            _sliceDragging = true;
            _sliceStart = SlicePosition ?? 0;
            _sliceStartMouse = mouse;
            _sliceCellsPerPixel = dir * scale;
        }
        bool cancel = ImGui.IsKeyPressed(ImGuiKey.Escape);
        var target = cancel ? _sliceStart : SliceClamp(_sliceStart +
            (decimal)MathF.Round(Vector2.Dot(mouse - _sliceStartMouse, _sliceCellsPerPixel)), _sliceLow, _sliceHigh);
        if (target != SlicePosition)
        {
            SlicePosition = target;
            if (!_sliceOblique && Pinned != null) Pin(SliceRange);
            DiscardPendingSceneSettle();
        }
        if (cancel || !ImGui.IsMouseDown(ImGuiMouseButton.Left)) _sliceDragging = false;
        return true;
    }

    private void DrawSliceHandle(ImDrawListPtr draw, Vector2 origin, Vector2 size, SceneCamera camera)
    {
        Span<Vector3> points = stackalloc Vector3[12];
        if (!SlicePolygon(origin, size, camera, points, out int count, out var grip, out var dir, out _)) return;
        draw.PushClipRect(origin, origin + size, true);
        bool hot = _sliceHot || _sliceDragging;
        float f = ImGui.GetFontSize();
        uint tint = SliceTint, ink = 0xFF261F19;
        for (int i = 0; i < count; i++)
            DrawWorldLine(draw, origin, size, camera, points[i], points[(i + 1) % count],
                hot ? tint : (tint & 0x00FFFFFF) | 0x99000000, f * (hot ? .13F : .08F));
        var cross = new Vector2(-dir.Y, dir.X) * f * .32F;
        for (int sign = -1; sign <= 1; sign += 2)
        {
            var end = grip + dir * (sign * f * 1.5F);
            draw.AddLine(grip, end, ink, f * .34F);
            draw.AddLine(grip, end, tint, f * .19F);
            draw.AddTriangleFilled(end + cross, end - cross, end + dir * (sign * f * .66F), tint);
        }
        draw.AddCircleFilled(grip, f * .76F, ink);
        draw.AddCircleFilled(grip, f * .63F, hot ? 0xFFFFFFFF : tint);
        draw.AddCircleFilled(grip, f * .24F, ink);
        draw.PopClipRect();
    }
}

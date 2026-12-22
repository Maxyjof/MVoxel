using ImGuiNET;
using System.Numerics;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static unsafe void HierarchyDragSource(SceneObject item)
    {
        if (!ImGui.BeginDragDropSource()) return;
        var id = item.Id;
        ImGui.SetDragDropPayload("MVoxelHierarchy", (nint)(&id), (uint)sizeof(StableId));
        ImGui.TextUnformatted(item.Name);
        ImGui.EndDragDropSource();
    }

    private unsafe void HierarchyDropTarget(StableId? parent)
    {
        if (_sceneDocument is null || !ImGui.BeginDragDropTarget()) return;
        var payload = ImGui.AcceptDragDropPayload("MVoxelHierarchy");
        if (payload.NativePtr != null && payload.DataSize == sizeof(StableId))
        {
            var id = *(StableId*)payload.Data;
            var child = new SceneGraph(_sceneDocument).Find(id);
            if (child is not null && child.Id != parent && child.ParentId != parent)
            {
                try
                {
                    ReparentObject(child, parent);
                    _revealHierarchySelection = child.Id;
                }
                catch (InvalidOperationException exception) { SetStatus(exception.Message); }
            }
        }
        ImGui.EndDragDropTarget();
    }

    private void ReparentObject(SceneObject child, StableId? parent)
    {
        new SceneGraph(_sceneDocument!).SetParent(child.Id, parent);
        MarkSceneDocumentDirty();
        RebuildObjectVoxelWorld();
        ResetAfterVoxelTransform();
    }

    // 模型体素保存在世界空间。只对每个后代应用一次父级增量，不能逐层重复乘。
    private List<SceneObject> ModelDescendants(SceneObject root)
    {
        var result = new List<SceneObject>();
        if (_sceneDocument is null || !_sceneDocument.Objects.Any(item => item.ParentId == root.Id))
            return result;
        var children = _sceneDocument.Objects.Where(item => item.ParentId.HasValue)
            .ToLookup(item => item.ParentId!.Value);
        var stack = new Stack<StableId>();
        var seen = new HashSet<StableId> { root.Id };
        stack.Push(root.Id);
        while (stack.TryPop(out var id))
        {
            foreach (var child in children[id])
            {
                if (!seen.Add(child.Id)) continue;
                stack.Push(child.Id);
                if (child.Transform.Mode == TransformMode.Grid &&
                    child.Components.Any(SceneComponentTypes.IsVoxelModel)) result.Add(child);
            }
        }
        return result;
    }

    private sealed record RotationEdit(SceneObject Item, VoxelWorld World, VoxelCoord64 Position,
        VoxelModelComponentData Model);

    private bool PrepareChildRotations(List<SceneObject> children, Quaternion delta, Vector3 pivot,
        List<RotationEdit> edits)
    {
        foreach (var child in children)
        {
            var component = child.Components.First(SceneComponentTypes.IsVoxelModel);
            var data = SceneComponentTypes.ReadVoxelModel(component);
            var world = _objectVoxels.GetOrCreate(child.Id);
            if (!world.TryGetBounds(out var min, out var max)) continue;
            var source = PrepareRotationSource(child, component, min, world);
            if (source is null) return false;
            var rotation = Quaternion.Normalize(delta * RotationFromDegrees(ReadModelRotation(child)));
            if (!ModelRotationRule.TryResample(source, rotation, VoxelCoord64.Zero, out var rotated, out var error))
            {
                SetStatus(UiText.Format($"旋转失败：{error}"));
                return false;
            }

            // 按实际占用的包围盒对齐，避免不对称模型的空角使整个子件跳动。
            if (!rotated.TryGetBounds(out var low, out var high)) return false;
            static Vector3 Center(VoxelCoord64 a, VoxelCoord64 b) =>
                new((a.X + b.X + 1) * .5f, (a.Y + b.Y + 1) * .5f, (a.Z + b.Z + 1) * .5f);
            static VoxelCoord64 Round(Vector3 v) =>
                new((long)MathF.Round(v.X), (long)MathF.Round(v.Y), (long)MathF.Round(v.Z));
            Vector3 Orbit(Vector3 point) => pivot + Vector3.Transform(point - pivot, delta);
            var anchor = Round(Orbit(Center(min, max)) - Center(low, high));
            var point = GetObjectPivot(child);
            var position = Round(Orbit(new Vector3(point.X, point.Y, point.Z)) - new Vector3(.5f));
            var degrees = ToEulerDegrees(rotation);
            edits.Add(new(child, ModelScaleRule.Align(rotated, anchor), position, data with
            {
                Model = string.Empty, SourceSegment = string.Empty, SourceOrigin = null,
                VoxelCount = rotated.OccupiedVoxelCount,
                RotationX = degrees.X, RotationY = degrees.Y, RotationZ = degrees.Z,
            }));
        }
        return true;
    }

    private bool _deferRotationRebuild;
    private bool _rotatingSubtreePreview;
}

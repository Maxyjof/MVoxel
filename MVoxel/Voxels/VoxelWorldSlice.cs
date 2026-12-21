namespace MVoxel.Voxels;

/// <summary>Non-destructive axis-aligned voxel slice used by editor inspection views.</summary>
public static class VoxelWorldSlice
{
    /// <summary>
    /// Copies the selected half-space into a new world. Axis is 0=X, 1=Y, 2=Z.
    /// </summary>
    public static VoxelWorld CreateHalfSpace(VoxelWorld source, int axis, long plane, bool keepGreater)
        => keepGreater ? CreateRange(source, axis, plane, long.MaxValue)
                       : CreateRange(source, axis, long.MinValue, plane);

    /// <summary>闭区间。跳过外部区块，完整区块独立克隆，仅在边界区块逐格筛选。</summary>
    public static VoxelWorld CreateRange(VoxelWorld source, int axis, long minimum, long maximum)
    {
        ArgumentNullException.ThrowIfNull(source);
        if ((uint)axis > 2) throw new ArgumentOutOfRangeException(nameof(axis));
        var result = new VoxelWorld();
        if (minimum > maximum) return result;
        foreach (var key in source.LoadedChunks)
        {
            var start = (axis switch { 0 => key.X, 1 => key.Y, _ => key.Z }) * VoxelWorld.ChunkSize;
            var end = start + (VoxelWorld.ChunkSize - 1);
            if (end < minimum || start > maximum || !source.TryGetChunk(key, out var chunk)) continue;
            if (start >= minimum && end <= maximum)
            {
                result.AdoptChunk(key, chunk.Clone());
                continue;
            }

            var clipped = new SparseVoxelChunk();
            foreach (var (index, value) in chunk.Snapshot)
            {
                var local = SparseVoxelChunk.FromIndex(index);
                long layer = start + (axis switch { 0 => local.X, 1 => local.Y, _ => local.Z });
                if (layer >= minimum && layer <= maximum) clipped.Set(local, value);
            }
            if (clipped.OccupiedCount > 0) result.AdoptChunk(key, clipped);
        }
        return result;
    }
}

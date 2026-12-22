using MVoxel.Core;

namespace MVoxel.Scene;

/// <summary>末端保存首次摆姿的关节向量及模型中心偏移。父链变化后自动从新姿势绑定。</summary>
public sealed record TwoBoneBinding(StableId UpperId, StableId LowerId,
    VoxelCoord64 UpperVector, VoxelCoord64 LowerVector, Double3 UpperRotation, Double3 LowerRotation,
    Double3 UpperCenter, Double3 LowerCenter);

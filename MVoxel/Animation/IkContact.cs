using MVoxel.Core;

namespace MVoxel.Animation;

/// <summary>在片段帧区间内固定末端。坐标和体素来自区间首帧，编辑关键帧后自动重新采样。</summary>
public sealed record IkContact(StableId Upper, StableId Lower, StableId End, int From, int To, VoxelCoord64? Pole)
{
    internal bool Valid => Upper != StableId.Empty && Lower != StableId.Empty && End != StableId.Empty &&
        Upper != Lower && Lower != End && Upper != End && From >= 0 && To >= From && To <= 1_000_000;

    internal bool Includes(StableId id) => id == Upper || id == Lower || id == End;
}

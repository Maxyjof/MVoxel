namespace MVoxel.Editor;

/// <summary>时间轴上的相机切换点。使用源时间轴帧号，改变输出帧率不改变切点。</summary>
public sealed class FilmShot
{
    public int StartFrame { get; set; }
    public string CameraId { get; set; } = string.Empty;
    /// <summary>零为硬切。正值从起始帧开始推移，经过指定帧数抵达目标机位。</summary>
    public int TransitionFrames { get; set; }
}

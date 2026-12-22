using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Animation;
using MVoxel.Core;
using MVoxel.Scene;
using MVoxel.Voxels;
using Vec = OpenTK.Mathematics.Vector3d;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static int SkinRadius(IkChain chain) => Math.Clamp(chain.End.IkSkinRadius, 0, TwoBoneSkin.MaxRadius);

    private static void CheckSkinEdit(IkChain chain)
    {
        if (chain.End.Locked || chain.Upper.Locked || chain.Lower.Locked)
            throw new InvalidOperationException(UiText.Get("对象已锁定"));
    }

    private void ApplySkinRadius(IkChain chain, int radius)
    {
        CheckSkinEdit(chain);
        if (HasAnimationPreview || _clipPlaying || _timelineWeatherPlaying || _activeExport != null ||
            _voxelEditTargetId.HasValue || _projectOperation.IsRunning || _worldLoadFailed)
            throw new InvalidOperationException(UiText.Get("请先结束绘制、播放或导出，并等待项目加载完成。"));
        if (chain.End.IkSkinRadius == radius) return;
        chain.End.IkSkinRadius = radius;
        MarkSceneDocumentDirty();
    }

    private object ExecuteSkin(IkChain chain, JsonElement args)
    {
        var radius = args.TryGetProperty("radius", out var r)
            ? CellInteger(r, "radius", 0, TwoBoneSkin.MaxRadius) : SkinRadius(chain);
        var commit = CellBoolean(args, "commit");
        if (commit && radius != chain.End.IkSkinRadius) CommitClipCommand(() => ApplySkinRadius(chain, radius));
        return new { radius, appliedRadius = SkinRadius(chain), commit, painted = chain.End.IkWeights.Length };
    }

    private void DrawSkin(IkChain chain)
    {
        var radius = SkinRadius(chain);
        var active = radius > 0;
        if (ImGui.Checkbox(UiText.Get("两骨柔性蒙皮"), ref active))
        {
            radius = active ? 6 : 0;
            CommitClipCommand(() => ApplySkinRadius(chain, radius));
        }
        if (active)
        {
            ImGui.SetNextItemWidth(ImGui.GetFontSize() * 7);
            if (InlineInt(UiText.Get("过渡半径"), ref radius, 1, 1, TwoBoneSkin.MaxRadius))
                CommitClipCommand(() => ApplySkinRadius(chain, Math.Clamp(radius, 1, TwoBoneSkin.MaxRadius)));
        }
        DrawSkinPaint(chain);
    }

    private static VoxelWorld DeformRestPart(IkChain chain, TwoBoneBinding binding, TwoBoneIk.Pose pose,
        VoxelWorld source, bool lower)
    {
        var angles = lower ? binding.LowerRotation : binding.UpperRotation;
        var center = lower ? binding.LowerCenter : binding.UpperCenter;
        var rotation = RotationFromDegrees(new Vector3((float)angles.X, (float)angles.Y, (float)angles.Z));
        if (!ModelRotationRule.TryResample(ModelScaleRule.ToLocal(source), rotation, default, out var rest, out var error))
            throw new InvalidOperationException(error);
        var pivot = TwoBoneIk.Offset(default, IkCenter(rest, default) - new Vec(center.X, center.Y, center.Z));
        var joint = lower ? pivot : TwoBoneIk.Offset(pivot, TwoBoneIk.Difference(binding.UpperVector, default));
        return TwoBoneSkin.Deform(rest, pivot, joint, pose, lower, SkinRadius(chain), chain.End.IkWeights);
    }
}

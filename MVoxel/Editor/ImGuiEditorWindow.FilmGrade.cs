using System.Numerics;
using ImGuiNET;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private void DrawFilmGrade(FilmGrade grade)
    {
        ImGui.PushID("FilmGrade");
        try
        {
            DrawSettingsSectionHeader(UiText.Get("视频镜头"));
            var focal = grade.OverrideFocalLength;
            if (InspectorToggle(UiText.Get("覆盖焦距"), ref focal)) grade.OverrideFocalLength = focal;
            if (focal)
            {
                var length = grade.FocalLength;
                var sensor = grade.SensorWidth;
                if (InspectorDragFloatField(UiText.Get("焦距（mm）"), null, ref length, .2F, 1F, 500F))
                    grade.FocalLength = length;
                if (InspectorDragFloatField(UiText.Get("传感器宽度（mm）"), null, ref sensor, .1F, 1F, 100F))
                    grade.SensorWidth = sensor;
                ImGui.TextWrapped(UiText.Format($"透视视角 {grade.FieldOfView():F1}°，覆盖所有镜头的焦距动画。"));
            }
            var focus = grade.OverrideFocus;
            if (InspectorToggle(UiText.Get("覆盖景深"), ref focus)) grade.OverrideFocus = focus;
            if (focus)
            {
                grade.ApertureRadius = Slider(UiText.Get("光圈半径"), grade.ApertureRadius, 0F, 1F,
                    UiText.Get("半径越大，焦平面以外越模糊。设为零可关闭景深。"), "%.3f");
                if (grade.ApertureRadius > 0F)
                {
                    var distance = grade.FocusDistance;
                    if (InspectorDragFloatField(UiText.Get("对焦距离"), UiText.Get("沿相机前向到焦平面的距离。"),
                        ref distance, .1F, 1F, 512F)) grade.FocusDistance = distance;
                    ImGui.TextWrapped(UiText.Get("视频景深会启用路径追踪。"));
                }
            }

            DrawSettingsSectionHeader(UiText.Get("视频调色"));
            var enabled = grade.Enabled;
            if (InspectorToggle(UiText.Get("启用调色"), ref enabled)) grade.Enabled = enabled;
            if (!enabled) return;
            string[] names = [UiText.Get("中性原色"), UiText.Get("琥珀暖光"), UiText.Get("冷夜霓虹"),
                UiText.Get("柔和褪色"), UiText.Get("银盐黑白")];
            var selected = Array.IndexOf(FilmGrade.Looks, grade.ColorSettings());
            if (BeginInspectorCombo(UiText.Get("调色预设"), selected >= 0 ? names[selected] : UiText.Get("自定义")))
            {
                try
                {
                    for (var i = 0; i < names.Length; i++)
                        if (ImGui.Selectable(names[i], selected == i)) grade.SetLook(FilmGrade.Looks[i]);
                }
                finally { ImGui.EndCombo(); }
            }
            DrawGradeReference(grade);
            grade.Exposure = Slider(UiText.Get("曝光补偿（EV）"), grade.Exposure, -4F, 4F,
                UiText.Get("对显示变换后的画面调节亮度。已剪切的高光无法恢复。"));
            grade.Contrast = Slider(UiText.Get("对比度"), grade.Contrast, .5F, 2F);
            grade.Saturation = Slider(UiText.Get("饱和度"), grade.Saturation, 0F, 2F);
            grade.Temperature = Slider(UiText.Get("冷暖"), grade.Temperature, -1F, 1F, UiText.Get("向左偏蓝，向右偏暖。"));
            grade.Tint = Slider(UiText.Get("绿与洋红"), grade.Tint, -1F, 1F, UiText.Get("向左偏绿，向右偏洋红。"));
            grade.Shadows = Slider(UiText.Get("暗部"), grade.Shadows, -1F, 1F);
            grade.Highlights = Slider(UiText.Get("亮部"), grade.Highlights, -1F, 1F);
            grade.Vignette = Slider(UiText.Get("暗角"), grade.Vignette, 0F, 1F);
        }
        finally { ImGui.PopID(); }

        static float Slider(string label, float value, float min, float max, string? tip = null, string format = "%.2f")
        {
            InspectorSliderFloatField(label, tip, ref value, min, max, format);
            return value;
        }
    }

    private static readonly byte[] FilmReference =
    [
        20,20,20,255, 52,52,52,255, 92,92,92,255, 118,118,118,255, 167,167,167,255, 212,212,212,255,
        248,248,248,255, 218,82,65,255, 231,155,99,255, 225,209,79,255, 100,180,108,255,
        54,179,198,255, 71,115,211,255, 169,91,171,255
    ];

    private static void DrawGradeReference(FilmGrade grade)
    {
        ImGui.TextDisabled(UiText.Get("色卡上排为原色，下排为调色结果"));
        var pos = ImGui.GetCursorScreenPos();
        var width = Math.Max(1F, ImGui.GetContentRegionAvail().X);
        var height = ImGui.GetFontSize();
        ImGui.Dummy(new Vector2(width, height * 2F));
        if (!ImGui.IsItemVisible()) return;
        var draw = ImGui.GetWindowDrawList();
        const int channels = 4;
        var count = FilmReference.Length / channels;
        var result = grade.Apply(FilmReference, count, 1);
        for (int row = 0; row < 2; row++)
        {
            var data = row == 0 ? FilmReference : result;
            for (int i = 0; i < count; i++)
            {
                var offset = i * channels;
                var color = new Vector4(data[offset], data[offset + 1], data[offset + 2], 255) / 255F;
                draw.AddRectFilled(pos + new Vector2(width * i / count, height * row),
                    pos + new Vector2(width * (i + 1) / count, height * (row + 1)), ImGui.GetColorU32(color));
            }
        }
    }
}

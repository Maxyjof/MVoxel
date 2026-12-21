using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Scene;
using MVoxel.Rendering;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static readonly JsonSerializerOptions EnvironmentJsonOptions = new(JsonSerializerDefaults.Web) { IncludeFields = true };

    /// <summary>
    /// 打开独立的环境配置窗口并把它提到最前：渲染配置和“窗口”菜单都走这一个入口，
    /// 避免窗口被前面的大面板压住而看起来“点了没反应”。
    /// </summary>
    private void OpenEnvironmentWindow()
    {
        _showEnvironmentWindow = true;
        _focusEnvironmentWindow = true;
    }

    private void DrawEnvironmentWindow()
    {
        if (!_showEnvironmentWindow) return;
        if (_focusEnvironmentWindow)
        {
            ImGui.SetNextWindowFocus();
            _focusEnvironmentWindow = false;
        }
        ImGui.SetNextWindowSize(new Vector2(34, 42) * ImGui.GetFontSize(), ImGuiCond.FirstUseEver);
        var environmentVisible = BeginToolWindow(UiText.Get("环境配置##EnvironmentWindow"), PanelWindowFlags,
            () => _showEnvironmentWindow = false);
        if (environmentVisible)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(UiText.Get("场景环境"));
            ImGui.SameLine();
            var resetWidth = ImGui.CalcTextSize(UiText.Get("恢复默认")).X + 2 * ImGui.GetStyle().FramePadding.X;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0, ImGui.GetContentRegionAvail().X - resetWidth));
            if (ImGui.SmallButton(UiText.Get("恢复默认")))
            {
                _sceneDocument?.Environment = new SceneEnvironmentSettings();
                _sceneDocument?.Environment.Normalize();
                if (_sceneDocument is not null)
                {
                    _sceneDocument.Environment.ApplyTo(_renderSettings);
                    MarkSceneDocumentDirty();
                    _pipeline?.ResetAccumulation();
                }
            }
            ImGui.Separator();
            if (_sceneDocument is null)
            {
                ImGui.TextDisabled(UiText.Get("当前没有打开的场景"));
            }
            else
            {
                var environment = _sceneDocument.Environment;
                var before = JsonSerializer.Serialize(environment, EnvironmentJsonOptions);
                if (ImGui.BeginTabBar("##EnvironmentTabs"))
                {
                    void Page(string title, string id, Action<SceneEnvironmentSettings> draw)
                    {
                        if (!ImGui.BeginTabItem(UiText.Get(title))) return;
                        if (ImGui.BeginChild(id, Vector2.Zero, ImGuiChildFlags.AlwaysUseWindowPadding))
                        {
                            var style = ImGui.GetStyle();
                            float font = ImGui.GetFontSize();
                            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(style.ItemSpacing.X, MathF.Ceiling(font * .18F)));
                            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(style.FramePadding.X, MathF.Ceiling(font * .10F)));
                            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, font * .14F);
                            draw(environment);
                            ImGui.PopStyleVar(3);
                        }
                        ImGui.EndChild();
                        ImGui.EndTabItem();
                    }
                    Page("水面", "##water", DrawEnvironmentWater);
                    Page("天幕", "##backdrop", DrawBackdrop);
                    Page("天空与地面", "##sky", DrawSkyAndGround);
                    Page("雾气", "##fog", DrawEnvironmentFog);
                    Page("天气", "##weather", DrawEnvironmentWeather);
                    ImGui.EndTabBar();
                }
                environment.Normalize();
                environment.ApplyTo(_renderSettings);
                var after = JsonSerializer.Serialize(environment, EnvironmentJsonOptions);
                if (!string.Equals(before, after, StringComparison.Ordinal))
                {
                    MarkSceneDocumentDirty();
                    _pipeline?.ResetAccumulation();
                }
            }
        }
        ImGui.End();
    }

    private static bool EnvironmentSection(string title)
    {
        ImGui.PushStyleColor(ImGuiCol.Header, ToPackedColor(EditorPalette.PanelHeader));
        bool open = ImGui.CollapsingHeader(UiText.Get(title), ImGuiTreeNodeFlags.DefaultOpen);
        ImGui.PopStyleColor();
        return open;
    }

    private static void EnvironmentToggle(string label, ref bool value)
    {
        BeginInspectorField(label);
        ImGui.Checkbox("##" + label, ref value);
    }

    private static void DrawEnvironmentWeather(SceneEnvironmentSettings environment)
    {
        if (EnvironmentSection("风与天气"))
        {
            DrawEnvironmentSeed("天气种子", ref environment.WeatherSeed);
            InspectorSliderFloatField(UiText.Get("雨雪可见距离"), null, ref environment.WeatherViewDistance, 1F, 256F, "%.0f");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("雨雪在相机周围的最大显示距离，越大绘制开销越高"));
            InspectorSliderFloatField(UiText.Get("风强度"), null, ref environment.WeatherWindStrength, 0F, 4F, "%.2f");
            InspectorSliderFloatField(UiText.Get("风向"), null, ref environment.WeatherWindDirection, 0F, 360F, "%.0f°");
        }
        DrawEnvironmentArea(ref environment.PrecipitationArea, "雨雪范围");
        InspectorSliderFloatField(UiText.Get("雨雪疏密变化"), null, ref environment.PrecipitationVariation, 0F, 1F, "%.2f");
        if (environment.PrecipitationVariation > 0)
            InspectorSliderFloatField(UiText.Get("雨雪团尺度"), null, ref environment.PrecipitationScale, 1F, 512F, UiText.Get("%.1f 格"));
        if (EnvironmentSection("降水"))
        {
            InspectorSliderFloatField(UiText.Get("降雨强度"), null, ref environment.WeatherRainIntensity, 0F, 1F, "%.2f");
            InspectorSliderFloatField(UiText.Get("降雪强度"), null, ref environment.WeatherSnowIntensity, 0F, 1F, "%.3f");
            if (environment.WeatherSnowIntensity > 0)
            {
                string[] names = ["圆粒", "菱形雪片", "六角冰晶", "细长雪片", "方形雪片", "自绘雪片"];
                int mask = Math.Clamp(environment.SnowShapes, 1, 63);
                var preview = BitOperations.IsPow2(mask) ? UiText.Get(names[BitOperations.Log2((uint)mask)]) :
                    UiText.Format($"随机混合 · {BitOperations.PopCount((uint)mask)}");
                BeginInspectorField(UiText.Get("雪花形状"));
                if (ImGui.BeginCombo("##雪花形状", preview))
                {
                    for (int i = 0; i < names.Length; i++)
                    {
                        int bit = 1 << i;
                        bool on = (mask & bit) != 0;
                        ImGui.BeginDisabled(mask == bit);
                        if (ImGui.Checkbox(UiText.Get(names[i]), ref on))
                        {
                            mask ^= bit;
                            environment.SnowShapes = mask;
                        }
                        ImGui.EndDisabled();
                    }
                    ImGui.EndCombo();
                }
                if ((mask & 32) != 0)
                {
                    var side = ImGui.GetFrameHeight();
                    ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(ImGui.GetFontSize() * .12F));
                    for (int i = 0; i < 16; i++)
                    {
                        if (i % 4 != 0) ImGui.SameLine();
                        int bit = 1 << i;
                        bool on = (environment.SnowPattern & bit) != 0;
                        ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetStyle().Colors[(int)(on ? ImGuiCol.CheckMark : ImGuiCol.FrameBg)]);
                        if (ImGui.Button($"##flake{i}", new Vector2(side)) && environment.SnowPattern != bit)
                            environment.SnowPattern ^= bit;
                        ImGui.PopStyleColor();
                    }
                    ImGui.PopStyleVar();
                }
                InspectorSliderFloatField(UiText.Get("雪花大小"), null, ref environment.SnowSize, .25F, 3F, "%.2f×");
            }
        }
        if (EnvironmentSection("雷暴与热浪"))
        {
            InspectorSliderFloatField(UiText.Get("雷暴强度"), null, ref environment.WeatherStormIntensity, 0F, 1F, "%.2f");
            InspectorSliderFloatField(UiText.Get("热浪强度"), null, ref environment.WeatherHeatHaze, 0F, 1F, "%.2f");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("屏幕空间位移模拟热浪，不是物理折射"));
            InspectorSliderFloatField(UiText.Get("闪电频率"), null, ref environment.WeatherLightningFrequency, 0F, 4F, "%.2f");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("需要雷暴强度大于零，亮度为画面近似"));
        }
    }

    private static void DrawEnvironmentArea(ref EnvironmentArea area, string label)
    {
        if (!EnvironmentSection(label)) return;
        var style = ImGui.GetStyle();
        float width = MathF.Max(1, (ImGui.GetContentRegionAvail().X - 2 * style.ItemSpacing.X) / 3);
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) ImGui.SameLine();
            var active = area.Shape == i;
            if (active) ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));
            if (ImGui.Button(UiText.Get(i switch { 1 => "方形", 2 => "圆形", _ => "无限" }), new Vector2(width, 0)))
                area.Shape = i;
            if (active) ImGui.PopStyleColor();
        }
        if (area.Shape == 0) return;
        string extent = UiText.Get(area.Shape == 1 ? "半边长" : "半径");
        InspectorDragFloatField(extent, ref area.Radius, .5F, 1F, 100000F, UiText.Get("%.1f 格"));
        EnvironmentPair(UiText.Get("中心 X / Z"), UiText.Get("世界坐标，固定在场景中，不跟随相机移动。"),
            ref area.CenterX, ref area.CenterZ, .5F, float.MaxValue, "%.1f");
    }

    private static void EnvironmentPair(string label, string tip, ref float x, ref float z,
        float speed, float limit, string format)
    {
        BeginInspectorField(label, tip);
        ImGui.PushID(label);
        float width = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * .5F;
        Axis("X", ref x);
        ImGui.SameLine();
        Axis("Z", ref z);
        ImGui.PopID();

        void Axis(string axis, ref float value)
        {
            float left = ImGui.GetCursorPosX();
            float grip = ImGui.GetFontSize() * 1.5F;
            var origin = ImGui.GetCursorScreenPos();
            ImGui.InvisibleButton("##axis" + axis, new Vector2(grip, ImGui.GetFrameHeight()));
            bool active = ImGui.IsItemActive();
            bool hover = ImGui.IsItemHovered();
            if (active || hover) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEW);
            if (active && !ImGui.IsItemActivated() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
            {
                var io = ImGui.GetIO();
                value = Math.Clamp(value + io.MouseDelta.X * speed * (io.KeyShift ? .1F : 1F), -limit, limit);
            }
            ImGui.GetWindowDrawList().AddText(origin + ImGui.GetStyle().FramePadding,
                ToPackedColor(active || hover ? EditorPalette.Accent : EditorPalette.MutedText), axis);
            ImGui.SameLine(left + grip);
            ImGui.SetNextItemWidth(MathF.Max(1, width - grip));
            if (ImGui.InputFloat("##" + axis, ref value, 0, 0, format)) value = Math.Clamp(value, -limit, limit);
        }
    }

    private static void EnvironmentColor(string label, ref Vector3 color)
    {
        BeginInspectorField(label);
        DrawColorSlider("##" + label, ref color);
    }

    private static void DrawEnvironmentSeed(string title, ref int seed)
    {
        var label = UiText.Get(title);
        var button = UiText.Get("换一组");
        float pixels = BeginInspectorField(label, draggable: true);
        seed = Math.Clamp(seed + LabelSteps(pixels, 1F), 0, 65535);
        var style = ImGui.GetStyle();
        float width = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(button).X
            - style.ItemSpacing.X - style.FramePadding.X * 2;
        var inline = width >= ImGui.GetFontSize() * 5;
        if (inline) ImGui.SetNextItemWidth(width);
        if (ImGui.InputInt("##" + label, ref seed, 0, 0)) seed = Math.Clamp(seed, 0, 65535);
        if (inline) ImGui.SameLine();
        if (ImGui.Button(button)) seed = (seed + Random.Shared.Next(1, 65536)) & 65535;
    }

    private static void DrawBackdrop(SceneEnvironmentSettings environment)
    {
        ref var sky = ref environment.Backdrop;
        InspectorToggle(UiText.Get("启用天幕"), ref sky.Enabled);
        ImGui.TextWrapped(UiText.Get("天幕只改变渲染背景，不改变光照与反射。"));
        BeginInspectorField(UiText.Get("天幕预设"), UiText.Get("选择后替换本页参数，其余环境设置保持不变。"));
        float gap = ImGui.GetStyle().ItemInnerSpacing.X;
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        float width = MathF.Floor((ImGui.GetContentRegionAvail().X - gap * 2) / 3);
        for (int i = 0; i < 3; i++)
        {
            var name = UiText.Get(i switch { 1 => "暮霞", 2 => "月夜", _ => "晴昼" });
            var buttonWidth = Math.Max(width, ImGui.CalcTextSize(name).X + ImGui.GetStyle().FramePadding.X * 2);
            if (i > 0 && ImGui.GetItemRectMax().X + gap + buttonWidth <= right) ImGui.SameLine(0, gap);
            if (ImGui.Button(name, new Vector2(buttonWidth, 0)))
                sky = i switch { 1 => BackdropSettings.Sunset, 2 => BackdropSettings.Night, _ => new() { Enabled = true } };
        }
        if (!sky.Enabled) return;
        if (EnvironmentSection("天际渐变"))
        {
            EnvironmentColor(UiText.Get("高空色"), ref sky.Zenith);
            EnvironmentColor(UiText.Get("天际色"), ref sky.Horizon);
            EnvironmentColor(UiText.Get("下半球色"), ref sky.Lower);
            InspectorSliderFloatField(UiText.Get("天际线高度"), UiText.Get("从画面底部向上计，0.5 位于画面中央。不会改变水面或地面的实际高度。"), ref sky.Skyline, 0, 1, "%.2f");
            InspectorSliderFloatField(UiText.Get("渐变曲线"), null, ref sky.Gradient, .15F, 4, "%.2f");
            InspectorSliderFloatField(UiText.Get("天幕曝光"), null, ref sky.Exposure, -5, 5, "%.2f");
            InspectorSliderIntField(UiText.Get("像素化行数"), UiText.Get("0 为平滑显示。数值越小，天幕色块越大。"), ref sky.PixelRows, 0, 1080, "%d");
        }
        if (EnvironmentSection("日月与辉光"))
        {
            InspectorSliderFloatField(UiText.Get("水平位置"), null, ref sky.DiscX, 0, 1, "%.2f");
            InspectorSliderFloatField(UiText.Get("垂直位置"), null, ref sky.DiscY, 0, 1, "%.2f");
            InspectorSliderFloatField(UiText.Get("日月半径"), UiText.Get("按画面高度的比例计算，设为 0 隐藏。"), ref sky.Radius, 0, .35F, "%.3f");
            InspectorSliderFloatField(UiText.Get("月相"), UiText.Get("绝对值为 1 时显示完整圆盘，0 隐藏，正负控制亮面朝向。"), ref sky.Phase, -1, 1, "%.2f");
            EnvironmentColor(UiText.Get("日月颜色"), ref sky.DiscColor);
            InspectorSliderFloatField(UiText.Get("光晕强度"), null, ref sky.Glow, 0, 3, "%.2f");
        }
        if (EnvironmentSection("分层云海"))
        {
            DrawEnvironmentSeed("云层种子", ref sky.CloudSeed);
            InspectorSliderIntField(UiText.Get("云层数量"), null, ref sky.Layers, 1, 3, "%d");
            InspectorSliderFloatField(UiText.Get("云量"), null, ref sky.CloudCover, 0, 1, "%.2f");
            InspectorSliderFloatField(UiText.Get("云团频率"), null, ref sky.CloudScale, 1, 16, "%.2f");
            InspectorSliderFloatField(UiText.Get("横向拉伸"), null, ref sky.CloudStretch, 1, 8, "%.2f");
            InspectorSliderFloatField(UiText.Get("云层不透明度"), null, ref sky.CloudOpacity, 0, 1, "%.2f");
            InspectorSliderFloatField(UiText.Get("边缘柔和度"), null, ref sky.CloudSoftness, .001F, .3F, "%.3f");
            EnvironmentColor(UiText.Get("云层亮面"), ref sky.CloudLight);
            EnvironmentColor(UiText.Get("云层暗面"), ref sky.CloudShade);
            InspectorSliderFloatField(UiText.Get("漂移方向"), null, ref sky.CloudAngle, 0, 360, "%.0f°");
            InspectorSliderFloatField(UiText.Get("云层漂移速度"), UiText.Get("随时间轴或动画播放，单位为画面高度每秒。0 保持静止。"), ref sky.CloudSpeed, -1, 1, "%.3f");
        }
        if (EnvironmentSection("星空"))
        {
            DrawEnvironmentSeed("星空种子", ref sky.StarSeed);
            InspectorSliderFloatField(UiText.Get("星点密度"), null, ref sky.StarDensity, 0, 1, "%.2f");
            InspectorSliderFloatField(UiText.Get("星光亮度"), null, ref sky.StarBrightness, 0, 8, "%.2f");
        }
    }

    private static void DrawSkyAndGround(SceneEnvironmentSettings environment)
    {
        if (EnvironmentSection("天空与光照"))
        {
            EnvironmentColor(UiText.Get("背景颜色"), ref environment.SceneBackgroundColor);
            EnvironmentColor(UiText.Get("天顶色"), ref environment.SkyTop);
            EnvironmentColor(UiText.Get("地平线色"), ref environment.SkyHorizon);
            InspectorSliderFloatField(UiText.Get("天空环境光"), null, ref environment.SkyAmbient, 0F, 2F, "%.2f");
            InspectorSliderFloatField(UiText.Get("暖色补光"), null, ref environment.AmbientTint, 0F, 1F, "%.2f");
            InspectorSliderFloatField(UiText.Get("近处淡入距离"), null, ref environment.NearFade, 0F, 512F, UiText.Get("%.0f 格"));
        }
        if (EnvironmentSection("地面"))
        {
            EnvironmentToggle(UiText.Get("显示地面平面"), ref environment.ShowGround);
            EnvironmentColor(UiText.Get("地面颜色"), ref environment.GroundColor);
            ref var terrain = ref environment.GroundDetail;
            InspectorDragFloatField(UiText.Get("地面高度"), ref terrain.Height, .1F, -100000F, 100000F);
            InspectorSliderFloatField(UiText.Get("地表斑驳"), null, ref terrain.Variation, 0, 1, "%.2f");
            if (terrain.Variation > 0)
            {
                DrawEnvironmentSeed("地表种子", ref terrain.Seed);
                EnvironmentColor(UiText.Get("地表副色"), ref terrain.Tint);
                InspectorSliderFloatField(UiText.Get("斑块尺度"), null, ref terrain.PatchSize, 1, 512, "%.1f");
                InspectorSliderFloatField(UiText.Get("地表格尺寸"), null, ref terrain.CellSize, .1F, 32);
            }
            InspectorSliderFloatField(UiText.Get("地面过渡"), null, ref environment.GroundFade, 0F, 4096F, UiText.Get("%.0f 格"));
        }
        DrawEnvironmentArea(ref environment.GroundArea, "地面范围");
    }

    private static void DrawEnvironmentFog(SceneEnvironmentSettings environment)
    {
        DrawEnvironmentArea(ref environment.FogArea, "雾气范围");

        static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }

        if (EnvironmentSection("基础"))
        {
            EnvironmentColor(UiText.Get("雾颜色"), ref environment.FogColor);
            Tip(UiText.Get("雾的内散射基色，与天空色按天空混合加权"));
            InspectorSliderFloatField(UiText.Get("雾浓度"), null, ref environment.FogDensity, 0F, .05F, "%.4f");
            Tip(UiText.Get("消光系数，每格；0 关闭雾"));
            InspectorSliderFloatField(UiText.Get("雾起始距离"), null, ref environment.FogStart, 0F, 100000F, UiText.Get("%.0f 格"));
            Tip(UiText.Get("从相机起算的雾起始距离"));
            InspectorSliderFloatField(UiText.Get("天空混合"), null, ref environment.FogSkyBlend, 0F, 1F, "%.2f");
            Tip(UiText.Get("0 用天空色作雾色，1 用上方雾颜色"));
            InspectorSliderFloatField(UiText.Get("最大不透明度"), null, ref environment.FogMaxOpacity, 0F, 1F, "%.2f");
            Tip(UiText.Get("雾的最大遮蔽量"));
            InspectorSliderFloatField(UiText.Get("内散射亮度"), null, ref environment.FogInscatterStrength, 0F, 4F, "%.2f");
            Tip(UiText.Get("雾被环境光照亮的倍率，不改变消光"));
        }
        if (EnvironmentSection("高度与分布"))
        {
            InspectorSliderFloatField(UiText.Get("雾层基准高度"), null, ref environment.FogHeight, -512F, 1024F, UiText.Get("%.1f 格"));
            Tip(UiText.Get("世界 Y 高度，此处密度等于雾浓度"));
            InspectorSliderFloatField(UiText.Get("高度衰减"), null, ref environment.FogHeightFalloff, 0F, .2F, "%.4f");
            Tip(UiText.Get("沿高度方向的密度衰减，0 为均匀雾"));
            InspectorSliderFloatField(UiText.Get("体积计算距离"), null, ref environment.FogViewDistance, 0F, 8192F, UiText.Get("%.0f 格"));
            Tip(UiText.Get("0 表示跟随命中距离，非零时限制体积雾积分范围"));
            InspectorSliderFloatField(UiText.Get("密度起伏"), null, ref environment.FogNoiseStrength, 0F, 1F, "%.2f");
            Tip(UiText.Get("三维噪声对密度的扰动幅度"));
            DrawEnvironmentSeed("雾团种子", ref environment.FogSeed);
            InspectorSliderFloatField(UiText.Get("雾团纵向比例"), null, ref environment.FogStretch, .1F, 4F, "%.2f");
            InspectorSliderFloatField(UiText.Get("噪声频率"), null, ref environment.FogNoiseScale, .001F, .5F, "%.3f");
            Tip(UiText.Get("噪声空间频率，越小雾团越大"));
            InspectorSliderFloatField(UiText.Get("噪声漂移"), null, ref environment.FogNoiseSpeed, 0F, 4F, "%.2f");
            Tip(UiText.Get("噪声随风与时间流动的速度，0 为静止"));
        }
        if (EnvironmentSection("散射与光照"))
        {
            InspectorSliderFloatField(UiText.Get("各向异性 g"), null, ref environment.FogAnisotropy, -.95F, .95F, "%.2f");
            Tip(UiText.Get("相函数，正值越大前向散射光晕越集中"));
            InspectorSliderFloatField(UiText.Get("单次散射反照率"), null, ref environment.FogAlbedo, 0F, 1F, "%.2f");
            Tip(UiText.Get("1 为纯散射雾，0 为纯吸收雾"));
            InspectorSliderFloatField(UiText.Get("太阳内散射"), null, ref environment.FogSunScatterStrength, 0F, 4F, "%.2f");
            Tip(UiText.Get("太阳在雾中形成的光晕强度"));
            EnvironmentColor(UiText.Get("太阳内散射色"), ref environment.FogSunScatterColor);
            Tip(UiText.Get("叠加在太阳颜色上的色比"));
            InspectorSliderFloatField(UiText.Get("天空雾强度"), null, ref environment.FogSkyFogStrength, 0F, 1F, "%.2f");
            Tip(UiText.Get("天空与背景融入雾色的比例"));
        }
        if (EnvironmentSection("体积质量"))
        {
            InspectorSliderIntField(UiText.Get("体积采样步数（实时）"), null, ref environment.FogVolumetricSteps, 0, 64);
            Tip(UiText.Get("0 使用解析高度雾；大于 0 时抖动步进并查询太阳阴影，步数越高开销越大"));
        }
    }

    private void DrawEnvironmentWater(SceneEnvironmentSettings environment)
    {
        if (EnvironmentSection("显示与外观"))
        {
            EnvironmentToggle(UiText.Get("显示水面"), ref environment.ShowWater);
            EnvironmentToggle(UiText.Get("在场景视图显示水面"), ref environment.WaterScenePreview);
            var style = environment.VoxelWater ? 1 : 0;
            BeginInspectorField(UiText.Get("水面样式"));
            if (ImGui.Combo("##水面样式", ref style, UiText.Get("连续波面\0体素方块\0")))
                environment.VoxelWater = style == 1;
            InspectorDragFloatField(UiText.Get("水面高度"), ref environment.WaterHeight, .1F, -100000F, 100000F, UiText.Get("%.1f 格"));
            EnvironmentColor(UiText.Get("水面颜色"), ref environment.WaterColor);
        }
        DrawEnvironmentArea(ref environment.WaterArea, "水面范围");
        if (EnvironmentSection("海岸与礁石"))
        {
            InspectorSliderFloatField(UiText.Get("贴岸白沫"), null, ref environment.WaterShoreFoam, 0F, 1F, "%.2f");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("在水面与实体体素接触处生成碎浪，设为 0 关闭。"));
            InspectorSliderFloatField(UiText.Get("白沫宽度"), null, ref environment.WaterShoreWidth, .5F, 24F, UiText.Get("%.1f 格"));
            InspectorSliderFloatField(UiText.Get("拍岸浪高"), null, ref environment.WaterSplashHeight, 0F, 24F, UiText.Get("%.1f 格"));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("渲染和导出时在岸边生成卷起的浪头和水珠。设为 0 关闭。"));
        }
        if (EnvironmentSection("波形"))
        {
            if (environment.VoxelWater)
            {
                InspectorSliderIntField(UiText.Get("水方块边长"), null, ref environment.WaterBlockSize, 1, 16, UiText.Get("%d 格"));
                InspectorSliderIntField(UiText.Get("波峰层数"), null, ref environment.WaterBlockLayers, 0, 8);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("以水面高度为最低面，每层升高一个方块。设为 0 时海面保持水平。"));
                InspectorSliderFloatField(UiText.Get("浪尖白沫"), null, ref environment.WaterBlockFoam, 0F, 1F, "%.2f");
            }
            else InspectorSliderFloatField(UiText.Get("波浪大小"), null, ref environment.WaterWaveSize, 0F, 4F, "%.2f");
            InspectorSliderFloatField(UiText.Get("波长"), null, ref environment.WaterWaveLength, .1F, 1024F, UiText.Get("%.1f 格"));
            InspectorSliderFloatField(UiText.Get("水面粗糙度"), null, ref environment.WaterRoughness, .01F, 1F, "%.2f");
            EnvironmentPair(UiText.Get("流向"), UiText.Get("波浪沿世界 X、Z 轴的流动方向"),
                ref environment.WaterFlowDirection.X, ref environment.WaterFlowDirection.Y, .01F, 1F, "%.2f");
            InspectorSliderFloatField(UiText.Get("细节强度"), null, ref environment.WaterDetailStrength, 0F, 2F, "%.2f");
            InspectorSliderFloatField(UiText.Get("高光强度"), null, ref environment.WaterSpecularStrength, 0F, 4F, "%.2f");
        }
        if (EnvironmentSection("波群与随机变化"))
        {
            DrawEnvironmentSeed("海浪种子", ref environment.WaterSeed);
            InspectorSliderFloatField(UiText.Get("波群尺度"), null, ref environment.WaterPatchScale, .25F, 4F, "%.2f");
            InspectorSliderFloatField(UiText.Get("浪线弯曲"), null, ref environment.WaterWarp, 0F, 2F, "%.2f");
            InspectorSliderFloatField(UiText.Get("方向分散"), null, ref environment.WaterSpread, 0F, 2F, "%.2f");
            InspectorSliderFloatField(UiText.Get("浪高变化"), null, ref environment.WaterVariation, 0F, 1F, "%.2f");
        }
        if (EnvironmentSection("动画"))
        {
            EnvironmentToggle(UiText.Get("水面动画"), ref environment.WaterAnimationEnabled);
            if (environment.VoxelWater)
            {
                InspectorSliderIntField(UiText.Get("波浪帧率"), null, ref environment.WaterBlockFps, 1, 60, "%d FPS");
                EnvironmentToggle(UiText.Get("跟随片段或时间轴循环"), ref environment.WaterBlockSync);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("按当前片段或时间轴总时长完成一个波浪循环。关闭后按动画速度流动。"));
                if (ImGui.Button(UiText.Get("打开时间轴"))) _showTimelineWindow = true;
            }
            if (!environment.VoxelWater || !environment.WaterBlockSync)
                InspectorSliderFloatField(UiText.Get("动画速度"), null, ref environment.WaterAnimationSpeed, -8F, 8F, "%.2f");
        }
    }
}

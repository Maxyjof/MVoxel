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
                            draw(environment);
                        ImGui.EndChild();
                        ImGui.EndTabItem();
                    }
                    Page("水面", "##water", DrawEnvironmentWater);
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

    private static void DrawEnvironmentWeather(SceneEnvironmentSettings environment)
    {
        ImGui.SeparatorText(UiText.Get("风与天气"));
        DrawEnvironmentSeed("天气种子", ref environment.WeatherSeed);
        SliderFloat(UiText.Get("雨雪可见距离"), ref environment.WeatherViewDistance, 1F, 256F, "%.0f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("雨雪在相机周围的最大显示距离，越大绘制开销越高"));
        SliderFloat(UiText.Get("风强度"), ref environment.WeatherWindStrength, 0F, 4F, "%.2f");
        SliderFloat(UiText.Get("风向"), ref environment.WeatherWindDirection, 0F, 360F, "%.0f°");
        DrawEnvironmentArea(ref environment.PrecipitationArea, "雨雪范围");
        SliderFloat(UiText.Get("雨雪疏密变化"), ref environment.PrecipitationVariation, 0F, 1F, "%.2f");
        if (environment.PrecipitationVariation > 0)
            SliderFloat(UiText.Get("雨雪团尺度"), ref environment.PrecipitationScale, 1F, 512F, UiText.Get("%.1f 格"));
        ImGui.SeparatorText(UiText.Get("降水"));
        SliderFloat(UiText.Get("降雨强度"), ref environment.WeatherRainIntensity, 0F, 1F, "%.2f");
        SliderFloat(UiText.Get("降雪强度"), ref environment.WeatherSnowIntensity, 0F, 1F, "%.3f");
        if (environment.WeatherSnowIntensity > 0)
        {
            string[] names = ["圆粒", "菱形雪片", "六角冰晶", "细长雪片", "方形雪片", "自绘雪片"];
            int mask = Math.Clamp(environment.SnowShapes, 1, 63);
            var preview = BitOperations.IsPow2(mask) ? UiText.Get(names[BitOperations.Log2((uint)mask)]) :
                UiText.Format($"随机混合 · {BitOperations.PopCount((uint)mask)}");
            if (ImGui.BeginCombo(UiText.Get("雪花形状"), preview))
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
            SliderFloat(UiText.Get("雪花大小"), ref environment.SnowSize, .25F, 3F, "%.2f×");
        }
        ImGui.SeparatorText(UiText.Get("雷暴与热浪"));
        SliderFloat(UiText.Get("雷暴强度"), ref environment.WeatherStormIntensity, 0F, 1F, "%.2f");
        SliderFloat(UiText.Get("热浪强度"), ref environment.WeatherHeatHaze, 0F, 1F, "%.2f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("屏幕空间位移模拟热浪，不是物理折射"));
        SliderFloat(UiText.Get("闪电频率"), ref environment.WeatherLightningFrequency, 0F, 4F, "%.2f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("需要雷暴强度大于零，亮度为画面近似"));
    }

    private static void DrawEnvironmentArea(ref EnvironmentArea area, string label)
    {
        ImGui.SeparatorText(UiText.Get(label));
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
        SetSettingsSliderWidth(extent);
        ImGui.DragFloat(extent, ref area.Radius, .5F, 1F, 100000F, UiText.Get("%.1f 格"));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("从中心到边界的距离。按住 Ctrl 单击可输入数值。"));
        var center = new Vector2(area.CenterX, area.CenterZ);
        string position = UiText.Get("中心 X / Z");
        SetSettingsSliderWidth(position);
        if (ImGui.DragFloat2(position, ref center, .5F, 0F, 0F, "%.1f"))
            (area.CenterX, area.CenterZ) = (center.X, center.Y);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("世界坐标，固定在场景中，不跟随相机移动。"));
    }

    private static void DrawEnvironmentSeed(string title, ref int seed)
    {
        var label = UiText.Get(title);
        var button = UiText.Get("换一组");
        var style = ImGui.GetStyle();
        float width = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(button).X
            - ImGui.CalcTextSize(label).X - style.ItemSpacing.X - style.ItemInnerSpacing.X - style.FramePadding.X * 2;
        var inline = width >= ImGui.GetFontSize() * 5;
        if (inline) ImGui.SetNextItemWidth(width);
        else SetSettingsSliderWidth(label);
        ImGui.DragInt(label, ref seed, 1F, 0, 65535);
        if (inline) ImGui.SameLine();
        if (ImGui.Button(button)) seed = (seed + Random.Shared.Next(1, 65536)) & 65535;
    }

    private static void DrawSkyAndGround(SceneEnvironmentSettings environment)
    {
        ImGui.SeparatorText(UiText.Get("天空与光照"));
        DrawColorSlider(UiText.Get("背景颜色"), ref environment.SceneBackgroundColor);
        DrawColorSlider(UiText.Get("天顶色"), ref environment.SkyTop);
        DrawColorSlider(UiText.Get("地平线色"), ref environment.SkyHorizon);
        SliderFloat(UiText.Get("天空环境光"), ref environment.SkyAmbient, 0F, 2F, "%.2f");
        SliderFloat(UiText.Get("暖色补光"), ref environment.AmbientTint, 0F, 1F, "%.2f");
        SliderFloat(UiText.Get("近处淡入距离"), ref environment.NearFade, 0F, 512F, UiText.Get("%.0f 格"));
        ImGui.SeparatorText(UiText.Get("地面"));
        ImGui.Checkbox(UiText.Get("显示地面平面"), ref environment.ShowGround);
        DrawColorSlider(UiText.Get("地面颜色"), ref environment.GroundColor);
        SliderFloat(UiText.Get("地面过渡"), ref environment.GroundFade, 0F, 4096F, UiText.Get("%.0f 格"));
        DrawEnvironmentArea(ref environment.GroundArea, "地面范围");
    }

    private static void DrawEnvironmentFog(SceneEnvironmentSettings environment)
    {
        DrawEnvironmentArea(ref environment.FogArea, "雾气范围");

        static void Tip(string text) { if (ImGui.IsItemHovered()) ImGui.SetTooltip(text); }

        ImGui.SeparatorText(UiText.Get("基础"));
        DrawColorSlider(UiText.Get("雾颜色"), ref environment.FogColor);
        Tip(UiText.Get("雾的内散射基色，与天空色按天空混合加权"));
        SliderFloat(UiText.Get("雾浓度"), ref environment.FogDensity, 0F, .05F, "%.4f");
        Tip(UiText.Get("消光系数，每格；0 关闭雾"));
        SliderFloat(UiText.Get("雾起始距离"), ref environment.FogStart, 0F, 100000F, UiText.Get("%.0f 格"));
        Tip(UiText.Get("从相机起算的雾起始距离"));
        SliderFloat(UiText.Get("天空混合"), ref environment.FogSkyBlend, 0F, 1F, "%.2f");
        Tip(UiText.Get("0 用天空色作雾色，1 用上方雾颜色"));
        SliderFloat(UiText.Get("最大不透明度"), ref environment.FogMaxOpacity, 0F, 1F, "%.2f");
        Tip(UiText.Get("雾的最大遮蔽量"));
        SliderFloat(UiText.Get("内散射亮度"), ref environment.FogInscatterStrength, 0F, 4F, "%.2f");
        Tip(UiText.Get("雾被环境光照亮的倍率，不改变消光"));

        ImGui.SeparatorText(UiText.Get("高度与分布"));
        SliderFloat(UiText.Get("雾层基准高度"), ref environment.FogHeight, -512F, 1024F, UiText.Get("%.1f 格"));
        Tip(UiText.Get("世界 Y 高度，此处密度等于雾浓度"));
        SliderFloat(UiText.Get("高度衰减"), ref environment.FogHeightFalloff, 0F, .2F, "%.4f");
        Tip(UiText.Get("沿高度方向的密度衰减，0 为均匀雾"));
        SliderFloat(UiText.Get("体积计算距离"), ref environment.FogViewDistance, 0F, 8192F, UiText.Get("%.0f 格"));
        Tip(UiText.Get("0 表示跟随命中距离，非零时限制体积雾积分范围"));
        SliderFloat(UiText.Get("密度起伏"), ref environment.FogNoiseStrength, 0F, 1F, "%.2f");
        Tip(UiText.Get("三维噪声对密度的扰动幅度"));
        DrawEnvironmentSeed("雾团种子", ref environment.FogSeed);
        SliderFloat(UiText.Get("雾团纵向比例"), ref environment.FogStretch, .1F, 4F, "%.2f");
        SliderFloat(UiText.Get("噪声频率"), ref environment.FogNoiseScale, .001F, .5F, "%.3f");
        Tip(UiText.Get("噪声空间频率，越小雾团越大"));
        SliderFloat(UiText.Get("噪声漂移"), ref environment.FogNoiseSpeed, 0F, 4F, "%.2f");
        Tip(UiText.Get("噪声随风与时间流动的速度，0 为静止"));

        ImGui.SeparatorText(UiText.Get("散射与光照"));
        SliderFloat(UiText.Get("各向异性 g"), ref environment.FogAnisotropy, -.95F, .95F, "%.2f");
        Tip(UiText.Get("相函数，正值越大前向散射光晕越集中"));
        SliderFloat(UiText.Get("单次散射反照率"), ref environment.FogAlbedo, 0F, 1F, "%.2f");
        Tip(UiText.Get("1 为纯散射雾，0 为纯吸收雾"));
        SliderFloat(UiText.Get("太阳内散射"), ref environment.FogSunScatterStrength, 0F, 4F, "%.2f");
        Tip(UiText.Get("太阳在雾中形成的光晕强度"));
        DrawColorSlider(UiText.Get("太阳内散射色"), ref environment.FogSunScatterColor);
        Tip(UiText.Get("叠加在太阳颜色上的色比"));
        SliderFloat(UiText.Get("天空雾强度"), ref environment.FogSkyFogStrength, 0F, 1F, "%.2f");
        Tip(UiText.Get("天空与背景融入雾色的比例"));

        ImGui.SeparatorText(UiText.Get("体积质量"));
        SliderInt(UiText.Get("体积采样步数（实时）"), ref environment.FogVolumetricSteps, 0, 64);
        Tip(UiText.Get("0 使用解析高度雾；大于 0 时抖动步进并查询太阳阴影，步数越高开销越大"));
    }

    private void DrawEnvironmentWater(SceneEnvironmentSettings environment)
    {
        ImGui.SeparatorText(UiText.Get("显示与外观"));
        ImGui.Checkbox(UiText.Get("显示水面"), ref environment.ShowWater);
        ImGui.Checkbox(UiText.Get("在场景视图显示水面"), ref environment.WaterScenePreview);
        var style = environment.VoxelWater ? 1 : 0;
        if (ImGui.Combo(UiText.Get("水面样式"), ref style, UiText.Get("连续波面\0体素方块\0")))
            environment.VoxelWater = style == 1;
        SetSettingsSliderWidth(UiText.Get("水面高度"));
        ImGui.DragFloat(UiText.Get("水面高度"), ref environment.WaterHeight, .1F, -100000F, 100000F, UiText.Get("%.1f 格"));
        DrawColorSlider(UiText.Get("水面颜色"), ref environment.WaterColor);
        DrawEnvironmentArea(ref environment.WaterArea, "水面范围");
        ImGui.SeparatorText(UiText.Get("海岸与礁石"));
        SliderFloat(UiText.Get("贴岸白沫"), ref environment.WaterShoreFoam, 0F, 1F, "%.2f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("在水面与实体体素接触处生成碎浪，设为 0 关闭。"));
        SliderFloat(UiText.Get("白沫宽度"), ref environment.WaterShoreWidth, .5F, 24F, UiText.Get("%.1f 格"));
        SliderFloat(UiText.Get("拍岸浪高"), ref environment.WaterSplashHeight, 0F, 24F, UiText.Get("%.1f 格"));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("渲染和导出时在岸边生成卷起的浪头和水珠。设为 0 关闭。"));
        ImGui.SeparatorText(UiText.Get("波形"));
        if (environment.VoxelWater)
        {
            ImGui.SliderInt(UiText.Get("水方块边长"), ref environment.WaterBlockSize, 1, 16, UiText.Get("%d 格"));
            ImGui.SliderInt(UiText.Get("波峰层数"), ref environment.WaterBlockLayers, 0, 8);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("以水面高度为最低面，每层升高一个方块。设为 0 时海面保持水平。"));
            SliderFloat(UiText.Get("浪尖白沫"), ref environment.WaterBlockFoam, 0F, 1F, "%.2f");
        }
        else SliderFloat(UiText.Get("波浪大小"), ref environment.WaterWaveSize, 0F, 4F, "%.2f");
        SliderFloat(UiText.Get("波长"), ref environment.WaterWaveLength, .1F, 1024F, UiText.Get("%.1f 格"));
        SliderFloat(UiText.Get("水面粗糙度"), ref environment.WaterRoughness, .01F, 1F, "%.2f");
        var flow = environment.WaterFlowDirection;
        BeginInspectorField(UiText.Get("流向"), UiText.Get("波浪沿世界 X、Z 轴的流动方向"));
        if (ImGui.DragFloat2("##EnvironmentWaterFlow", ref flow, .01F, -1F, 1F, "%.2f")) environment.WaterFlowDirection = flow;
        SliderFloat(UiText.Get("细节强度"), ref environment.WaterDetailStrength, 0F, 2F, "%.2f");
        SliderFloat(UiText.Get("高光强度"), ref environment.WaterSpecularStrength, 0F, 4F, "%.2f");
        ImGui.SeparatorText(UiText.Get("波群与随机变化"));
        DrawEnvironmentSeed("海浪种子", ref environment.WaterSeed);
        SliderFloat(UiText.Get("波群尺度"), ref environment.WaterPatchScale, .25F, 4F, "%.2f");
        SliderFloat(UiText.Get("浪线弯曲"), ref environment.WaterWarp, 0F, 2F, "%.2f");
        SliderFloat(UiText.Get("方向分散"), ref environment.WaterSpread, 0F, 2F, "%.2f");
        SliderFloat(UiText.Get("浪高变化"), ref environment.WaterVariation, 0F, 1F, "%.2f");
        ImGui.SeparatorText(UiText.Get("动画"));
        ImGui.Checkbox(UiText.Get("水面动画"), ref environment.WaterAnimationEnabled);
        if (environment.VoxelWater)
        {
            ImGui.SliderInt(UiText.Get("波浪帧率"), ref environment.WaterBlockFps, 1, 60, "%d FPS");
            ImGui.Checkbox(UiText.Get("跟随片段或时间轴循环"), ref environment.WaterBlockSync);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("按当前片段或时间轴总时长完成一个波浪循环。关闭后按动画速度流动。"));
            if (ImGui.Button(UiText.Get("打开时间轴"))) _showTimelineWindow = true;
        }
        if (!environment.VoxelWater || !environment.WaterBlockSync)
            SliderFloat(UiText.Get("动画速度"), ref environment.WaterAnimationSpeed, -8F, 8F, "%.2f");

    }
}

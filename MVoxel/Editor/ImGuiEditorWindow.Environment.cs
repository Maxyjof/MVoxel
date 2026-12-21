using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Scene;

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
        ImGui.SetNextWindowSize(new Vector2(520F, 620F), ImGuiCond.FirstUseEver);
        var environmentVisible = BeginToolWindow(UiText.Get("环境配置##EnvironmentWindow"), PanelWindowFlags,
            () => _showEnvironmentWindow = false);
        if (environmentVisible)
        {
            ImGui.TextDisabled(UiText.Get("当前场景唯一环境配置"));
            ImGui.SameLine();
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
                DrawSkyAndGround(environment);
                DrawEnvironmentFog(environment);
                DrawEnvironmentWater(environment);
                DrawEnvironmentWeather(environment);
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
        if (!ImGui.CollapsingHeader(UiText.Get("天气"), ImGuiTreeNodeFlags.DefaultOpen)) return;
        ImGui.DragInt(UiText.Get("天气种子"), ref environment.WeatherSeed, 1F, 0, 65535);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("改变雨雪、闪电与热浪的随机分布，同种子同帧结果一致"));
        SliderFloat(UiText.Get("雨雪可见距离"), ref environment.WeatherViewDistance, 1F, 256F, "%.0f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("雨雪在相机周围的最大显示距离，越大绘制开销越高"));
        SliderFloat(UiText.Get("风强度"), ref environment.WeatherWindStrength, 0F, 4F, "%.2f");
        SliderFloat(UiText.Get("风向"), ref environment.WeatherWindDirection, 0F, 360F, "%.0f°");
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
        SliderFloat(UiText.Get("雷暴强度"), ref environment.WeatherStormIntensity, 0F, 1F, "%.2f");
        SliderFloat(UiText.Get("热浪强度"), ref environment.WeatherHeatHaze, 0F, 1F, "%.2f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("屏幕空间位移模拟热浪，不是物理折射"));
        SliderFloat(UiText.Get("闪电频率"), ref environment.WeatherLightningFrequency, 0F, 4F, "%.2f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(UiText.Get("需要雷暴强度大于零，亮度为画面近似"));
    }

    private static void DrawSkyAndGround(SceneEnvironmentSettings environment)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("天空与地面"), ImGuiTreeNodeFlags.DefaultOpen)) return;
        ImGui.Checkbox(UiText.Get("显示地面平面"), ref environment.ShowGround);
        DrawColorSlider(UiText.Get("背景颜色"), ref environment.SceneBackgroundColor);
        DrawColorSlider(UiText.Get("地面颜色"), ref environment.GroundColor);
        SliderFloat(UiText.Get("地面过渡"), ref environment.GroundFade, 0F, 4096F, UiText.Get("%.0f 格"));
        DrawColorSlider(UiText.Get("天顶色"), ref environment.SkyTop);
        DrawColorSlider(UiText.Get("地平线色"), ref environment.SkyHorizon);
        SliderFloat(UiText.Get("天空环境光"), ref environment.SkyAmbient, 0F, 2F, "%.2f");
        SliderFloat(UiText.Get("暖色补光"), ref environment.AmbientTint, 0F, 1F, "%.2f");
        SliderFloat(UiText.Get("近处淡入距离"), ref environment.NearFade, 0F, 512F, UiText.Get("%.0f 格"));
    }

    private static void DrawEnvironmentFog(SceneEnvironmentSettings environment)
    {
        if (!ImGui.CollapsingHeader(UiText.Get("雾气"), ImGuiTreeNodeFlags.DefaultOpen)) return;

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
        if (!ImGui.CollapsingHeader(UiText.Get("水面"), ImGuiTreeNodeFlags.DefaultOpen)) return;
        ImGui.Checkbox(UiText.Get("显示水面"), ref environment.ShowWater);
        ImGui.Checkbox(UiText.Get("在场景视图显示水面"), ref environment.WaterScenePreview);
        var style = environment.VoxelWater ? 1 : 0;
        if (ImGui.Combo(UiText.Get("水面样式"), ref style, UiText.Get("连续波面\0体素方块\0")))
            environment.VoxelWater = style == 1;
        SliderFloat(UiText.Get("水面高度"), ref environment.WaterHeight, -100000F, 100000F, UiText.Get("%.1f 格"));
        DrawColorSlider(UiText.Get("水面颜色"), ref environment.WaterColor);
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
        var flow = environment.WaterFlowDirection;
        BeginInspectorField(UiText.Get("流向"), UiText.Get("波浪沿世界 X、Z 轴的流动方向"));
        if (ImGui.DragFloat2("##EnvironmentWaterFlow", ref flow, .01F, -1F, 1F, "%.2f")) environment.WaterFlowDirection = flow;
        SliderFloat(UiText.Get("细节强度"), ref environment.WaterDetailStrength, 0F, 2F, "%.2f");
        SliderFloat(UiText.Get("高光强度"), ref environment.WaterSpecularStrength, 0F, 4F, "%.2f");
    }
}

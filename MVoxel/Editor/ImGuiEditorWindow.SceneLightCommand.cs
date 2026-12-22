using System.Text.Json;
using MVoxel.Core;
using MVoxel.Scene;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static EditorCommandEntry SceneLightCommand() => new("light.set", UiText.Get("渲染"),
        UiText.Get("设置场景灯"), UiText.Get("在已有对象上添加或更新灯光，位置和朝向使用对象变换。"),
        [
            .. TargetIdOrName,
            Param("shape", "string", false, "Point / Spot / Directional / Area"),
            Param("intensity", "number", false, UiText.Get("灯光强度") + " 0–1000"),
            Param("color", "number[3]", false, "sRGB 0–1"),
            Param("range", "number", false, UiText.Get("范围") + " 0.01–100000"),
            Param("enabled", "boolean", false, UiText.Get("是否启用")),
            Param("castShadows", "boolean", false, UiText.Get("投射阴影")),
            Param("profile", "string", false, "Default / Narrow / Wide / Batwing"),
            Param("spotAngleDegrees", "number", false, UiText.Get("聚光锥的外角，边缘衰减到零。")),
            Param("innerSpotAngleDegrees", "number", false, UiText.Get("聚光锥的完整亮度范围，从内角到外角逐渐衰减。")),
            Param("areaWidth", "number", false, UiText.Get("宽度") + " 0.1–4096"),
            Param("areaHeight", "number", false, UiText.Get("高度") + " 0.1–4096")
        ]);

    private object SetSceneLight(JsonElement args) => RunOnUi(() =>
    {
        var scene = RequireScene();
        var entry = CommandTable.First(c => c.Id == "light.set");
        RequireAutomationArguments(args, entry.Id, [.. entry.Parameters.Select(p => p.Name), "commandId"]);
        if (args.TryGetProperty("id", out _)) CellString(args, "id");
        else
        {
            var name = CellString(args, "name");
            if (scene.Objects.Count(o => o.Name == name) > 1)
                throw new ArgumentException(UiText.Get("对象名称重复，请使用 id 指定模型"));
        }
        var target = RequireObject(args);
        if (target.Locked) throw new InvalidOperationException(UiText.Get("对象已锁定"));
        var component = target.Components.FirstOrDefault(SceneComponentTypes.IsLight);
        var current = component is null ? LightComponentData.Default : SceneComponentTypes.ReadLight(component);
        var enabled = CellBoolean(args, "enabled", component?.Enabled ?? true);

        float Number(string key, float original, float min, float max)
        {
            if (!args.TryGetProperty(key, out _)) return original;
            if (ReadNumber(args, key) is not { } n || !double.IsFinite(n) || (float)n < min || (float)n > max)
                throw new ArgumentOutOfRangeException(key);
            return (float)n;
        }

        T Option<T>(string key, T original) where T : struct, Enum
        {
            if (!args.TryGetProperty(key, out _)) return original;
            var choice = CellString(args, key);
            foreach (var value in Enum.GetValues<T>())
                if (string.Equals(value.ToString(), choice, StringComparison.OrdinalIgnoreCase)) return value;
            throw new ArgumentException(key);
        }

        var outer = Number("spotAngleDegrees", current.SpotAngleDegrees, .1F, 179F);
        var next = current with
        {
            Shape = Option("shape", current.Shape),
            Profile = Option("profile", current.Profile),
            Intensity = Number("intensity", current.Intensity, 0, 1000),
            Range = Number("range", current.Range, .01F, 100000),
            CastShadows = CellBoolean(args, "castShadows", current.CastShadows),
            SpotAngleDegrees = outer,
            InnerSpotAngleDegrees = Number("innerSpotAngleDegrees", Math.Min(outer, current.InnerSpotAngleDegrees), 0, outer),
            AreaWidth = Number("areaWidth", current.AreaWidth, .1F, 4096),
            AreaHeight = Number("areaHeight", current.AreaHeight, .1F, 4096)
        };
        if (args.TryGetProperty("color", out _))
        {
            if (ReadVector(args, "color") is not { } rgb || rgb.Any(v => !double.IsFinite(v) || v < 0 || v > 1))
                throw new ArgumentException("color");
            next = next with { ColorR = (float)rgb[0], ColorG = (float)rgb[1], ColorB = (float)rgb[2] };
        }
        var changed = component is null || current != next || component.Enabled != enabled;
        if (changed) CommitClipCommand(() =>
        {
            if (component is null)
            {
                var added = SceneComponentTypes.CreateLight(next);
                added.Enabled = enabled;
                target.Components.Add(added);
            }
            else
            {
                SceneComponentTypes.WriteLight(component, next);
                component.Enabled = enabled;
            }
            MarkSceneDocumentDirty();
            _pipeline?.ResetAccumulation();
            _accumulationSignature = string.Empty;
        });
        return new
        {
            id = target.Id.ToString(), target.Name, changed, enabled, shape = next.Shape.ToString(),
            color = new[] { next.ColorR, next.ColorG, next.ColorB }, intensity = next.Intensity,
            range = next.Range, castShadows = next.CastShadows, profile = next.Profile.ToString(),
            spotAngleDegrees = next.SpotAngleDegrees, innerSpotAngleDegrees = next.InnerSpotAngleDegrees,
            areaWidth = next.AreaWidth, areaHeight = next.AreaHeight
        };
    });
}

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using MVoxel.Core;
using MVoxel.Animation;
using MVoxel.Editor.Assets;
using MVoxel.Editor.Settings;
using MVoxel.Project;
using MVoxel.Rendering;
using MVoxel.Scene;
using MVoxel.Voxels;
using OpenTK.Mathematics;
using NumQuaternion = System.Numerics.Quaternion;
using NumVector3 = System.Numerics.Vector3;

namespace MVoxel.Editor;

/// <summary>
/// 编辑器命令总线：把界面里能做的主要操作登记成可枚举、可调用的命令，
/// MCP 不需要模拟鼠标键盘也能完成同样的编辑，并且能自行发现全部可用命令
/// </summary>
internal sealed partial class ImGuiEditorWindow
{
    /// <summary>命令参数描述，供 MCP 自行拼参数</summary>
    private sealed record CommandParameter(string Name, string Type, bool Required, string Description);

    /// <summary>命令登记项：编号、分类、标题、说明与参数表</summary>
    private sealed record EditorCommandEntry(string Id, string Category, string Title, string Description,
        CommandParameter[] Parameters);

    private static CommandParameter Param(string name, string type, bool required, string description) =>
        new(name, type, required, description);

    private static readonly CommandParameter[] TargetIdOrName =
    [
        Param("id", "string", false, UiText.Get("对象标识，优先使用")),
        Param("name", "string", false, UiText.Get("对象名称，id 缺省时按名称精确匹配")),
    ];

    /// <summary>全部可调用命令的登记表，editor.commands 原样返回</summary>
    private static readonly EditorCommandEntry[] CommandTable =
    [
        .. CellCommands(),
        .. MinecraftCommands(),
        .. ClipCommands(),
        .. ActionReuseCommands(),
        .. ClothCommands(),
        .. FullSkinCommands(),
        .. DynamicsCommands(),
        .. HumanRigCommands(),
        new("rig.skeleton", UiText.Get("动画片段"), UiText.Get("全身骨架"), UiText.Get("按角色层级显示完整骨架"),
            [Param("enabled", "boolean", false, UiText.Get("全身骨架"))]),
        .. TwoBoneIkCommands(),
        .. ModifierCommands(),
        .. ProbeFitCommands(),
        .. MaterialPresetCommands(),
        .. InputCommands(),
        new("ui.windowState", "UI", "Window state", "Read or minimize and restore the editor window.",
            [Param("action", "string", false, "minimize or restore")]),
        new("ui.inspect", "UI", "Inspect visible controls", "Capture one ImGui frame. Filter visible items by label or window. Coordinates are client pixels.",
            [Param("query", "string", false, "Label substring"), Param("window", "string", false, "Window substring"),
             Param("offset", "integer", false, "First item"), Param("limit", "integer", false, "Page size, 1–1000")]),
        new("ui.layout", "UI", "Workspace layouts", "List or apply a built-in preset or a saved layout. Inspect again after the next frame.",
            [Param("preset", "string", false, "Built-in preset ID"), Param("custom", "string", false, "Saved layout name"),
             Param("saveAs", "string", false, "Save the current workspace under a new name")]),
        new("ui.panels", "UI", "List panels", "Panel identifiers for ui.setPanel", []),
        new("editor.history", UiText.Get("编辑动作"), UiText.Get("撤销历史"), UiText.Get("读取编辑器撤销和重做步数、栈顶操作、笔划与确认状态"), []),
        new("editor.undo", UiText.Get("编辑动作"), UiText.Get("撤销"), UiText.Get("撤销一次编辑器操作"), []),
        new("editor.redo", UiText.Get("编辑动作"), UiText.Get("重做"), UiText.Get("重做一次编辑器操作"), []),
        new("voxel.brush", UiText.Get("编辑动作"), UiText.Get("连续画笔"), UiText.Get("在当前绘制模型上开始、延长、提交或取消实时笔划"),
            [Param("phase", "string", true, "begin / move / commit / cancel"),
             Param("windowSpace", "boolean", false, UiText.Get("使用窗口坐标，默认使用场景视口内坐标")),
             Param("points", "number[][]", false, UiText.Get("屏幕坐标点列，相对场景视口左上角"))]),
        new("scene.list", UiText.Get("场景"), UiText.Get("列出场景对象"), UiText.Get("按文档顺序列出全部对象的父子关系、可见性、图层与模型摘要"), []),
        new("scene.create", UiText.Get("场景"), UiText.Get("新建对象"), UiText.Get("在场景根或指定父级下新建对象"),
            [Param("name", "string", true, UiText.Get("对象名称")), Param("parentId", "string", false, UiText.Get("父对象标识，缺省挂到场景根")),
             Param("visible", "boolean", false, UiText.Get("是否可见，默认 true"))]),
        new("scene.rename", UiText.Get("场景"), UiText.Get("重命名对象"), UiText.Get("按 id 或名称修改对象显示名"),
            [.. TargetIdOrName, Param("newName", "string", true, UiText.Get("新名称"))]),
        new("scene.delete", UiText.Get("场景"), UiText.Get("删除对象"), UiText.Get("删除对象及其全部子对象"),
            [.. TargetIdOrName]),
        new("scene.setParent", UiText.Get("场景"), UiText.Get("改变父级"), UiText.Get("把对象挂到新父级或移回场景根"),
            [.. TargetIdOrName, Param("parentId", "string", false, UiText.Get("新父对象标识，null 或省略表示场景根"))]),
        new("scene.setVisible", UiText.Get("场景"), UiText.Get("设置可见性"), UiText.Get("隐藏或显示对象"),
            [.. TargetIdOrName, Param("visible", "boolean", true, UiText.Get("是否可见"))]),
        new("scene.setLocked", UiText.Get("场景"), UiText.Get("设置锁定"), UiText.Get("锁定后对象不可在界面中选中编辑"),
            [.. TargetIdOrName, Param("locked", "boolean", true, UiText.Get("是否锁定"))]),
        new("scene.setLayer", UiText.Get("场景"), UiText.Get("设置图层"), UiText.Get("把对象移到指定图层"),
            [.. TargetIdOrName, Param("layer", "integer", true, UiText.Get("图层索引，从 0 开始"))]),
        new("scene.setTransform", UiText.Get("场景"), UiText.Get("设置变换"), UiText.Get("设置对象的自由变换位置与欧拉旋转（度）"),
            [.. TargetIdOrName, Param("position", "number[3]", false, UiText.Get("世界位置 x/y/z")),
             Param("rotation", "number[3]", false, UiText.Get("欧拉角 x/y/z，单位为度"))]),
        new("scene.setModelRotation", UiText.Get("场景"), UiText.Get("设置模型旋转"), UiText.Get("按浮点角度对体素模型重新采样，对象位置保持不变；可选绕世界枢轴旋转"),
            [.. TargetIdOrName, Param("rotation", "number[3]", true, UiText.Get("欧拉角 x/y/z，单位为度，可为任意浮点值")),
             Param("pivot", "number[3]", false, UiText.Get("绕该世界坐标旋转，省略时绕模型包围盒中心"))]),
        new("scene.select", UiText.Get("场景"), UiText.Get("选中对象"), UiText.Get("选中对象并打开检查器，等同在层级里点选"),
            TargetIdOrName),
        new("scene.components.get", UiText.Get("环境交互"), UiText.Get("读取环境交互组件"), UiText.Get("读取对象上的局部后处理、风场、风力接收器、积水和积雪投射参数"), [.. TargetIdOrName]),
        new("scene.components.set", UiText.Get("环境交互"), UiText.Get("写入环境交互组件"), UiText.Get("创建或更新对象上的环境交互组件参数"), [.. TargetIdOrName,
             Param("postProcessOverride", "object", false, UiText.Get("局部后处理覆盖字段")), Param("windField", "object", false, UiText.Get("局部风场字段")), Param("windReceiver", "object", false, UiText.Get("风力接收器字段")),
             Param("puddleDecal", "object", false, UiText.Get("积水投射字段")), Param("snowDecal", "object", false, UiText.Get("积雪投射字段"))]),
        new("layer.list", UiText.Get("图层"), UiText.Get("列出图层"), UiText.Get("列出全部图层名称与显隐状态"), []),
        new("layer.create", UiText.Get("图层"), UiText.Get("新建图层"), UiText.Get("追加一个新图层并返回索引"),
            [Param("name", "string", true, UiText.Get("图层名称"))]),
        new("layer.setVisible", UiText.Get("图层"), UiText.Get("设置图层显隐"), UiText.Get("整体隐藏或显示某个图层"),
            [Param("layer", "integer", true, UiText.Get("图层索引")), Param("visible", "boolean", true, UiText.Get("是否可见"))]),
        new("camera.list", UiText.Get("相机"), UiText.Get("列出相机"), UiText.Get("列出场景中挂载相机组件的对象"), []),
        new("camera.create", UiText.Get("相机"), UiText.Get("新建相机"), UiText.Get("新建带相机组件的对象"),
            [Param("name", "string", true, UiText.Get("相机对象名称")), Param("position", "number[3]", false, UiText.Get("相机位置 x/y/z")),
             Param("target", "number[3]", false, UiText.Get("注视点 x/y/z，缺省时沿 -Z 方向"))]),
        new("camera.setTransform", UiText.Get("相机"), UiText.Get("设置相机位姿"), UiText.Get("写入相机对象的位置与注视点"),
            [.. TargetIdOrName, Param("position", "number[3]", true, UiText.Get("相机位置 x/y/z")),
             Param("target", "number[3]", true, UiText.Get("注视点 x/y/z"))]),
        new("camera.setParams", UiText.Get("相机"), UiText.Get("设置相机参数"), UiText.Get("写入视场角、裁剪面与投影方式"),
            [.. TargetIdOrName, Param("fieldOfView", "number", false, UiText.Get("视场角（度）")),
             Param("nearClip", "number", false, UiText.Get("近裁剪面")), Param("farClip", "number", false, UiText.Get("远裁剪面")),
             Param("projection", "string", false, UiText.Get("投影方式：perspective 或 orthographic")),
             Param("orthoHalfHeight", "number", false, UiText.Get("正交投影视口半高（世界格，横向按宽高比自动推导）"))]),
        new("camera.setActive", UiText.Get("相机"), UiText.Get("设为渲染相机"), UiText.Get("让渲染窗口使用指定相机"),
            [.. TargetIdOrName]),
        new("view.setCamera", UiText.Get("相机"), UiText.Get("设置视口轨道相机"), UiText.Get("直接把视口/渲染视图的观察点与机位放到指定位姿，供脚本取图与画面对比"),
            [Param("position", "number[3]", true, UiText.Get("机位 x/y/z")),
             Param("target", "number[3]", true, UiText.Get("注视点 x/y/z")),
             Param("fieldOfView", "number", false, UiText.Get("视场角（度），20 到 120"))]),
        new("material.list", UiText.Get("材质"), UiText.Get("列出材质"), UiText.Get("列出项目内全部 .material 资产"), []),
        new("material.get", UiText.Get("材质"), UiText.Get("读取材质"), UiText.Get("按资产路径读取材质参数，路径相对项目Assets目录"),
            [Param("path", "string", true, UiText.Get("材质资产路径，以.material结尾"))]),
        new("material.create", UiText.Get("材质"), UiText.Get("新建材质"), UiText.Get("创建默认材质资产，不覆盖已有文件，参数可用 material.set 修改"),
            [Param("path", "string", true, UiText.Get("相对Assets目录的.material路径")), Param("name", "string", false, UiText.Get("材质名称"))]),
        new("material.set", UiText.Get("材质"), UiText.Get("修改材质"), UiText.Get("按路径修改共享材质并立即写入资产。省略的参数保持原值，数值和颜色传 null 恢复默认或跟随。"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的 .material 文件路径")),
             Param("name", "string", false, UiText.Get("显示名称，不改变文件路径")),
             Param("roughness", "number?", false, UiText.Get("粗糙度 0.01–1")),
             Param("metallic", "number?", false, UiText.Get("金属度 0–1")),
             Param("emissive", "number?", false, UiText.Get("发光倍率 0–32")),
             Param("opacity", "number?", false, UiText.Get("不透明度 0–1")),
             Param("volumeScattering", "number?", false, UiText.Get("体积散射 0–1")),
             Param("hazeDensity", "number?", false, UiText.Get("雾化密度 0–8")),
             Param("scatteringColor", "integer[3]?", false, UiText.Get("散射色 RGB，每通道 0–255")),
             Param("absorptionStep", "number?", false, UiText.Get("吸收步长 0–8")),
             Param("absorptionColor", "integer[3]?", false, UiText.Get("吸收色 RGB，每通道 0–255")),
             Param("ior", "number?", false, UiText.Get("折射率 1–2.5")),
             Param("specular", "number?", false, UiText.Get("镜面强度 0–1"))]),
        new("material.remove", UiText.Get("材质"), UiText.Get("删除材质"), UiText.Get("按路径删除材质资产，保留组件中的失效引用，不改体素编号"),
            [Param("path", "string", true, UiText.Get("相对Assets目录的.material路径"))]),
        new("material.references", UiText.Get("材质"), UiText.Get("查询材质引用"), UiText.Get("查询当前场景引用此路径的模型组件，资产删除后仍可查询失效引用"),
            [Param("path", "string", true, UiText.Get("相对Assets目录的.material路径"))]),
        new("model.materials.get", UiText.Get("材质"), UiText.Get("读取组件材质槽"), UiText.Get("读取指定模型组件的本地槽位引用；槽0始终为默认材质"),
            [Param("objectId", "string", true, UiText.Get("场景对象标识"))]),
        new("model.materials.bind", UiText.Get("材质"), UiText.Get("绑定组件材质"), UiText.Get("绑定或替换本地槽位的资产引用，影响该组件使用此槽的全部体素，不修改体素编号"),
            [Param("objectId", "string", true, UiText.Get("场景对象标识")), Param("localSlot", "integer", true, UiText.Get("本地槽位1至65535，槽0不可绑定")),
             Param("path", "string", true, UiText.Get("相对Assets目录的.material路径"))]),
        new("environment.preset", UiText.Get("渲染"), UiText.Get("环境预设库"), UiText.Get("导入预设"),
            [Param("action", "string", true, "export / import / apply"), Param("path", "string", true, "*.mvenv"),
             Param("name", "string", false, UiText.Get("预设名称")), Param("cover", "string", false, "PNG")]),
        new("render.denoise", UiText.Get("渲染"), UiText.Get("OIDN 降噪"), "Preview / Export · GPU / OIDN",
            [Param("target", "string", false, "preview / export"),
             Param("pathTracing", "boolean", false, UiText.Get("启用路径追踪")),
             Param("maxSamples", "integer", false, "16–16384 spp"),
             Param("denoise", "boolean", false, UiText.Get("快速降噪")),
             Param("strength", "number", false, "GPU · 0–1"),
             Param("oidn", "boolean", false, "Intel Open Image Denoise"),
             Param("backend", "string", false, "OIDN · Auto / Cpu / Cuda / Hip / Sycl"),
             Param("videoOidn", "boolean", false, "export · MP4 · OIDN"),
             Param("videoTemporal", "boolean", false, "export · MP4 · temporal stabilization"),
             Param("historyWeight", "number", false, "export · MP4 · 0–0.9"),
             Param("blend", "number", false, "OIDN · 0–1"),
             Param("trigger", "string", false, "preview · Final / Progressive / Manual"),
             Param("startSamples", "integer", false, "preview · 1–16384 spp"),
             Param("interval", "integer", false, "preview · 1–16384 spp"),
             Param("view", "string", false, "preview · result / original / split"),
             Param("split", "number", false, "preview · 0.02–0.98"),
             Param("now", "boolean", false, "preview · OIDN")]),
        new("render.exportDialog", UiText.Get("渲染"), UiText.Get("导出对话框"), "PNG / EXR · OIDN",
            [Param("format", "string", false, "png / exr"),
             Param("oidn", "boolean", false, "Intel Open Image Denoise"),
             Param("backend", "string", false, "OIDN · Auto / Cpu / Cuda / Hip / Sycl"),
             Param("pathTracing", "boolean", false, UiText.Get("启用路径追踪")),
             Param("denoise", "boolean", false, "PNG · GPU"),
             Param("blend", "number", false, "OIDN · 0–1"),
             Param("strength", "number", false, "GPU · 0–1"),
             Param("reset", "boolean", false, UiText.Get("恢复项目设置")),
             Param("samples", "integer", false, "16–16384 spp"),
             Param("width", "integer", false, "16–8192 px"),
             Param("height", "integer", false, "16–8192 px"),
             Param("visible", "boolean", false, UiText.Get("是否显示")),
             Param("submit", "boolean", false, UiText.Get("导出"))]),
        new("render.settings.get", UiText.Get("渲染"), UiText.Get("读取渲染设置"), UiText.Get("读取当前场景的渲染设置"), []),
        new("render.settings.set", UiText.Get("渲染"), UiText.Get("写入渲染设置"), UiText.Get("逐字段修改渲染设置，未给出的字段保持原值"),
            [Param("pathTracing", "boolean", false, UiText.Get("是否开启路径追踪")),
             Param("backdrop", "object", false, UiText.Get("天幕参数")),
             Param("dayNight", "object", false, UiText.Get("昼夜系统")),
             Param("volumetricClouds", "object", false, UiText.Get("三维体素云")),
             Param("proceduralTerrain", "object", false, UiText.Get("程序化地形")),
             Param("oceanSimulation", "object", false, UiText.Get("海洋模拟")),
             Param("weatherInteraction", "object", false, UiText.Get("天气响应")),
             Param("regions", "object[]", false, UiText.Get("局部环境区域")),
             Param("groundDetail", "object", false, UiText.Get("地表细节参数")),
             Param("maxSamples", "integer", false, UiText.Get("最大累积样本数")), Param("maxBounces", "integer", false, UiText.Get("最大反弹次数")),
             Param("exposure", "number", false, UiText.Get("曝光")), Param("gamma", "number", false, UiText.Get("伽马")),
             Param("saturation", "number", false, UiText.Get("饱和度")), Param("brightness", "number", false, UiText.Get("亮度")),
             Param("contrast", "number", false, UiText.Get("对比度")),
             Param("sunEnabled", "boolean", false, UiText.Get("是否启用太阳光")),
             Param("sunAzimuth", "number", false, UiText.Get("太阳方位角（度）")),
             Param("sunElevation", "number", false, UiText.Get("太阳高度角（度）")),
             Param("sunIntensity", "number", false, UiText.Get("太阳强度")),
             Param("skyAmbient", "number", false, UiText.Get("天空环境光强度")),
             Param("skyTop", "color", false, UiText.Get("天空顶部颜色，[r,g,b] 或 \"r,g,b\"，取值 0 到 1")),
             Param("skyHorizon", "color", false, UiText.Get("天空地平线颜色，[r,g,b] 或 \"r,g,b\"，取值 0 到 1")),
             Param("sceneBackgroundColor", "color", false, UiText.Get("渲染背景色，[r,g,b] 或 \"r,g,b\"，路径追踪按 MagicaVoxel 的 Lb 语义画在曝光之后")),
             Param("ambientOcclusion", "boolean", false, UiText.Get("是否启用环境光遮蔽")),
             Param("aoStrength", "number", false, UiText.Get("环境光遮蔽强度")),
             Param("aoSamples", "integer", false, UiText.Get("AO 解析邻域精度档位，4 到 64，不发射射线")),
             Param("voxelIndirectLightSamples", "integer", false, UiText.Get("体素间接光邻域范围，1 到 32，越大覆盖越远")),
             Param("shadowSamples", "integer", false, UiText.Get("阴影半影质量档位，1 到 8；实时通道按档位×2 条射线采样")),
             Param("realtimeAntiAliasingSamples", "integer", false, UiText.Get("实时通道抗锯齿采样数，1、2、4、8、16")),
             Param("realtimeAntiAliasingPattern", "integer", false, UiText.Get("抗锯齿模式，0 多采样，1 旋转网格，2 FXAA")),
             Param("probeBakeRays", "integer", false, UiText.Get("每个探针的烘焙方向数，8 到 256")),
             Param("probeBakeMaxProbes", "integer", false, UiText.Get("单个体积的探针数量上限，1024 到 262144")),
             Param("probeBakeSmoothing", "integer", false, UiText.Get("烘焙结果平滑次数，0 到 4")),
             Param("probeVolumeGiStrength", "number", false, UiText.Get("探针 GI 补光强度")),
             Param("realtimeTemporalWeight", "number", false, UiText.Get("非光追实时历史平滑权重，0 到 0.98；确定性光照下默认 0")),
             Param("fogDensity", "number", false, UiText.Get("雾浓度，即消光系数")),
             Param("fogHeight", "number", false, UiText.Get("雾层基准高度（世界 Y）")),
             Param("fogHeightFalloff", "number", false, UiText.Get("雾密度随高度的指数衰减系数，0 为均匀雾")),
             Param("fogAnisotropy", "number", false, UiText.Get("Henyey–Greenstein 相函数各向异性 g，-0.95 到 0.95")),
             Param("fogSunScatterStrength", "number", false, UiText.Get("太阳内散射强度")),
             Param("fogSunScatterColor", "string", false, UiText.Get("太阳内散射色，格式为 R,G,B")),
             Param("fogAlbedo", "number", false, UiText.Get("单次散射反照率，0 到 1")),
             Param("fogInscatterStrength", "number", false, UiText.Get("雾内散射亮度倍率")),
             Param("fogSkyFogStrength", "number", false, UiText.Get("天空融入雾色的强度，0 到 1")),
             Param("fogVolumetricSteps", "integer", false, UiText.Get("实时体积步进采样数，0 到 64，0 为解析积分")),
             Param("fogViewDistance", "number", false, UiText.Get("体积雾计算最远距离，0 为跟随命中距离")),
             Param("fogNoiseStrength", "number", false, UiText.Get("雾密度噪声起伏强度，0 到 1")),
             Param("fogNoiseScale", "number", false, UiText.Get("雾密度噪声空间频率")),
             Param("fogNoiseSpeed", "number", false, UiText.Get("雾密度噪声漂移速度")),
             Param("showGround", "boolean", false, UiText.Get("是否显示地面")),
              Param("fogStart", "number", false, UiText.Get("雾起始距离")),
              Param("fogSkyBlend", "number", false, UiText.Get("雾颜色与天空颜色混合权重")),
              Param("fogMaxOpacity", "number", false, UiText.Get("雾最大不透明度")),
              Param("showWater", "boolean", false, UiText.Get("是否显示水面")),
              Param("voxelWater", "boolean", false, UiText.Get("体素方块海")),
              Param("waterShape", "number", false, UiText.Get("范围 0 无限、1 方形、2 圆形")),
              Param("waterRadius", "number", false, UiText.Get("半边长或半径（格）")),
              Param("waterCenterX", "number", false, UiText.Get("中心 X")),
              Param("waterCenterZ", "number", false, UiText.Get("中心 Z")),
              Param("groundShape", "number", false, UiText.Get("范围 0 无限、1 方形、2 圆形")),
              Param("groundRadius", "number", false, UiText.Get("半边长或半径（格）")),
              Param("groundCenterX", "number", false, UiText.Get("中心 X")),
              Param("groundCenterZ", "number", false, UiText.Get("中心 Z")),
              Param("fogShape", "number", false, UiText.Get("范围 0 无限、1 方形、2 圆形")),
              Param("fogRadius", "number", false, UiText.Get("半边长或半径（格）")),
              Param("fogCenterX", "number", false, UiText.Get("中心 X")),
              Param("fogCenterZ", "number", false, UiText.Get("中心 Z")),
              Param("precipitationShape", "number", false, UiText.Get("范围 0 无限、1 方形、2 圆形")),
              Param("precipitationRadius", "number", false, UiText.Get("半边长或半径（格）")),
              Param("precipitationCenterX", "number", false, UiText.Get("中心 X")),
              Param("precipitationCenterZ", "number", false, UiText.Get("中心 Z")),
              Param("precipitationExclusions", "object[]", false, UiText.Get("雨雪排除盒数组，最多 8 个，传空数组清除")),
              Param("waterSeed", "number", false, UiText.Get("海浪种子")),
              Param("waterWarp", "number", false, UiText.Get("浪线弯曲")),
              Param("waterSpread", "number", false, UiText.Get("方向分散")),
              Param("waterPatchScale", "number", false, UiText.Get("波群尺度")),
              Param("waterVariation", "number", false, UiText.Get("浪高变化")),
              Param("fogSeed", "number", false, UiText.Get("雾团种子")),
              Param("fogStretch", "number", false, UiText.Get("雾团纵向比例")),
              Param("precipitationVariation", "number", false, UiText.Get("雨雪疏密变化")),
              Param("precipitationScale", "number", false, UiText.Get("雨雪团尺度")),
              Param("waterBlockSize", "number", false, UiText.Get("水方块边长")),
              Param("waterBlockLayers", "number", false, UiText.Get("波峰层数")),
              Param("waterBlockFoam", "number", false, UiText.Get("浪尖白沫")),
              Param("waterShoreFoam", "number", false, UiText.Get("贴岸白沫")),
              Param("waterShoreWidth", "number", false, UiText.Get("白沫宽度")),
              Param("waterSplashHeight", "number", false, UiText.Get("拍岸浪高")),
              Param("waterBlockFps", "number", false, UiText.Get("波浪帧率")),
              Param("waterBlockSync", "boolean", false, UiText.Get("跟随片段或时间轴循环")),
              Param("waterScenePreview", "boolean", false, UiText.Get("在场景视图显示水面")),
              Param("waterHeight", "number", false, UiText.Get("水面高度")),
              Param("waterColor", "string", false, UiText.Get("水面颜色，格式为R,G,B")),
              Param("waterWaveSize", "number", false, UiText.Get("水面波浪大小")),
              Param("waterWaveLength", "number", false, UiText.Get("水面波长")),
              Param("waterRoughness", "number", false, UiText.Get("水面粗糙度")),
              Param("waterAnimationEnabled", "boolean", false, UiText.Get("是否启用实时水面动画")),
              Param("waterAnimationSpeed", "number", false, UiText.Get("水面动画速度")),
              Param("waterFlowX", "number", false, UiText.Get("水面流向X")),
              Param("waterFlowZ", "number", false, UiText.Get("水面流向Z")),
              Param("waterDetailStrength", "number", false, UiText.Get("水面细节扰动")),
              Param("waterSpecularStrength", "number", false, UiText.Get("水面高光强度")),
              Param("weatherWindStrength", "number", false, UiText.Get("风强度")), Param("weatherWindDirection", "number", false, UiText.Get("风向")),
              Param("weatherRain", "number", false, UiText.Get("降雨强度")), Param("weatherSnow", "number", false, UiText.Get("降雪强度")),
              Param("weatherStorm", "number", false, UiText.Get("雷暴强度")), Param("weatherHeatHaze", "number", false, UiText.Get("热浪折射散射")),
              Param("weatherLightning", "number", false, UiText.Get("雷电频率")),
              Param("weatherSeed", "number", false, UiText.Get("天气随机种子，0 至 65535")),
              Param("weatherViewDistance", "number", false, UiText.Get("雨雪可见距离（世界单位，1 至 1024）")),
             Param("transmissiveAbsorption", "number", false, UiText.Get("半透明吸收浓度")),
             Param("thinGlassApproximation", "boolean", false, UiText.Get("薄板保留表面反射和吸收，透射方向不变")),
             Param("thinGlassMaxThickness", "number", false, UiText.Get("沿入射面法线向内测量同种介质的厚度，0 关闭薄板判定")),
             Param("glassSceneReflection", "boolean", false, UiText.Get("玻璃界面是否追踪真实场景作为反射来源")),
             Param("glassGlintIntensity", "number", false, UiText.Get("玻璃界面太阳高光强度倍率")),
             Param("glassTransmissionShadow", "boolean", false, UiText.Get("是否让半透明体素按透射率给太阳阴影染色")),
             Param("glassTransmissionShadowStrength", "number", false, UiText.Get("透射阴影强度：0 完全透光，1 按实际透射率")),
             Param("glassReflectionBounces", "integer", false, UiText.Get("玻璃反射分段数 1-3")),
             Param("glassReflectionEmissive", "boolean", false, UiText.Get("玻璃反射是否包含发光体")),
             Param("glassReflectionAmbient", "number", false, UiText.Get("玻璃反射环境光权重 0-2")),
             Param("glassReflectionOcclusion", "number", false, UiText.Get("玻璃反射遮挡权重 0-1")),
             Param("navigationSamplingRelief", "boolean", false, UiText.Get("转视角时是否临时降低阴影与反射采样")),
             Param("emissiveIntensity", "number", false, UiText.Get("发光体素辐射强度，0 表示关闭发光照明")),
             Param("emissiveVoxels", "boolean", false, UiText.Get("是否把发光体素作为光源")),
             Param("softFillEnabled", "boolean", false, UiText.Get("是否启用环境柔光（对应 MagicaVoxel 的 Area 灯）")),
             Param("softFillIntensity", "number", false, UiText.Get("环境柔光强度")),
             Param("softFillColor", "color", false, UiText.Get("环境柔光颜色，[r,g,b] 或 \"r,g,b\"，取值 0 到 1")),
             Param("softFillSize", "number", false, UiText.Get("柔光板半边长相对场景包围盒的倍率")),
             Param("softFillDistance", "number", false, UiText.Get("柔光板到相机的距离相对包围盒的倍率")),
             Param("cameraProjection", "string", false, UiText.Get("投影方式：perspective 或 orthographic，正交时视场角不参与主射线")),
             Param("orthoHalfHeight", "number", false, UiText.Get("正交投影视口半高（世界格，横向按宽高比自动推导）")),
             Param("adaptiveSampling", "boolean", false, UiText.Get("自适应采样")),
             Param("denoise", "boolean", false, UiText.Get("是否降噪"))]),
        new("render.resetAccumulation", UiText.Get("渲染"), UiText.Get("重置累积"), UiText.Get("丢弃已累积样本，重新开始采样"), []),
        new("model.scale", UiText.Get("模型"), UiText.Get("设置模型缩放"), UiText.Get("按三轴倍率重采样体素模型"),
            [.. TargetIdOrName, Param("scaleX", "number", true, UiText.Get("X 轴倍率")),
             Param("scaleY", "number", true, UiText.Get("Y 轴倍率")), Param("scaleZ", "number", true, UiText.Get("Z 轴倍率"))]),
        new("model.mirrorX", UiText.Get("模型"), UiText.Get("设置 X 镜像"), UiText.Get("绕模型局部 X 轴镜像；缩放须为 1，可撤销"),
            [.. TargetIdOrName, Param("enabled", "boolean", true, UiText.Get("是否镜像"))]),
        new("model.mirror", UiText.Get("模型"), UiText.Get("设置模型镜像"), UiText.Get("按轴绕模型局部包围盒中心镜像；缩放须为 1，可撤销"),
            [.. TargetIdOrName, Param("axis", "integer", true, UiText.Get("局部轴：0 为 X、1 为 Y、2 为 Z")),
             Param("enabled", "boolean", true, UiText.Get("是否镜像"))]),
        new("voxel.stroke", UiText.Get("编辑动作"), UiText.Get("模拟体素笔画"),
            UiText.Get("按屏幕点列复现一次绘制，默认只计算落格不写入；返回平面法线、层值与格子明细，便于验证一笔是否锁在同一平面"),
            [Param("points", "number[][]", true, UiText.Get("屏幕坐标点列，相对场景视口左上角")),
             Param("windowSpace", "boolean", false, UiText.Get("使用窗口坐标，默认使用场景视口内坐标")),
             Param("tool", "string", false, UiText.Get("draw、erase、recolor、line、box、boxErase、geometry 或 curve，默认 draw")),
             Param("shift", "boolean", false, UiText.Get("按住 Shift 反转操作")),
             Param("depth", "integer", false, UiText.Get("框选层数")),
             Param("hollow", "boolean", false, UiText.Get("空心长方体")),
             Param("commit", "boolean", false, UiText.Get("是否真正写入，默认 false 只计算")),
             Param("radius", "integer", false, UiText.Get("笔刷半径，默认用当前笔刷设置")),
             Param("target", "string", false, UiText.Get("目标对象标识或名称，省略时用当前绘制目标"))]),
        new("timeline.list", UiText.Get("时间轴"), UiText.Get("列出时间轴"), UiText.Get("列出Assets目录下的时间轴资产"), []),
        new("timeline.get", UiText.Get("时间轴"), UiText.Get("读取时间轴"), UiText.Get("读取一个时间轴资产"), [Param("path", "string", true, UiText.Get("相对Assets目录的.mvtimeline.json路径"))]),
        new("timeline.create", UiText.Get("时间轴"), UiText.Get("新建时间轴"), UiText.Get("创建默认时间轴资产，不覆盖已有文件"), [Param("path", "string", true, UiText.Get("相对Assets目录的.mvtimeline.json路径")), Param("name", "string", false, UiText.Get("时间轴名称"))]),
        new("timeline.set", UiText.Get("时间轴"), UiText.Get("写入时间轴"), UiText.Get("用给出的时间轴对象替换窗口内容，可保存为资产；覆盖其他已有资产需显式确认"),
            [Param("timeline", "object", true, UiText.Get("时间轴对象，结构同 timeline.get 返回的 timeline")),
             Param("path", "string", false, UiText.Get("相对Assets目录的.mvtimeline.json路径，省略时只改窗口内容")),
             Param("save", "boolean", false, UiText.Get("是否写入资产，默认 true；没有 path 时写回当前资产")),
             Param("overwrite", "boolean", false, UiText.Get("目标已存在且不是当前资产时需显式传 true"))]),
        new("timeline.update", UiText.Get("时间轴"), UiText.Get("局部更新时间轴"), UiText.Get("改帧率、总时长与名称，或整体替换、追加、按索引删除三类轨道"),
            [Param("frameRate", "integer", false, UiText.Get("帧率 1–240")), Param("lengthFrames", "integer", false, UiText.Get("总帧数")),
             Param("durationSeconds", "number", false, UiText.Get("总时长秒数，按当前帧率换算总帧数")),
             Param("name", "string", false, UiText.Get("时间轴名称")),
             Param("activationRanges", "object[]", false, UiText.Get("整体替换对象启用轨道")),
             Param("clips", "object[]", false, UiText.Get("整体替换动画片段轨道")),
             Param("events", "object[]", false, UiText.Get("整体替换条件事件轨道")),
             Param("addActivation", "object", false, UiText.Get("追加一条对象启用轨道")),
             Param("addClip", "object", false, UiText.Get("追加一条动画片段轨道")),
             Param("addEvent", "object", false, UiText.Get("追加一条条件事件")),
             Param("removeActivation", "integer", false, UiText.Get("按索引删除对象启用轨道，从 0 开始")),
             Param("removeClip", "integer", false, UiText.Get("按索引删除动画片段轨道")),
             Param("removeEvent", "integer", false, UiText.Get("按索引删除条件事件")),
             Param("save", "boolean", false, UiText.Get("是否写回当前资产，默认 false")),
             Param("path", "string", false, UiText.Get("另存到该资产路径")),
             Param("overwrite", "boolean", false, UiText.Get("目标已存在且不是当前资产时需显式传 true"))]),
        new("timeline.state", UiText.Get("时间轴"), UiText.Get("读取时间轴状态"), UiText.Get("读取窗口时间轴路径、脏标记、帧率、帧数与播放头"), []),
        new("timeline.seek", UiText.Get("时间轴"), UiText.Get("定位播放头"), UiText.Get("设置播放头帧或秒数并暂停预览，画面对齐该帧"),
            [Param("frame", "integer", false, UiText.Get("目标帧")), Param("seconds", "number", false, UiText.Get("目标秒数，按当前帧率换算"))]),
        new("timeline.play", UiText.Get("时间轴"), UiText.Get("播放预览"), UiText.Get("打开时间轴窗口并按时间轴帧率推进天气与对象轨道"), []),
        new("timeline.pause", UiText.Get("时间轴"), UiText.Get("暂停预览"), UiText.Get("停在当前帧并保持画面，不改变时间轴内容"), []),
        new("timeline.validate", UiText.Get("时间轴"), UiText.Get("校验时间轴"), UiText.Get("按视频导出同一套判定检查轨道完整性"),
            [Param("path", "string", false, UiText.Get("相对Assets目录的时间轴路径，省略则校验窗口内容")),
             Param("timeline", "object", false, UiText.Get("直接校验给出的时间轴对象"))]),
        new("video.film", UiText.Get("视频"), UiText.Get("影视设置"), UiText.Get("读取或更新镜头、音轨、调色和编码配置"),
            [Param("encoder", "string", false, "Auto / Hardware / Software"),
             Param("budgetMiB", "integer", false, "0–1048576 MiB"),
             Param("shutter", "number", false, "0–360°"),
             Param("keepFrames", "boolean", false, "PNG"),
             Param("resumeDirectory", "string", false, "PNG sequence directory"),
             Param("shots", "array", false, "startFrame, cameraId, transitionFrames"),
             Param("audio", "array", false, "asset, role, gain, startSeconds, trimSeconds, durationSeconds, loop, muted, fadeInSeconds, fadeOutSeconds"),
             Param("grade", "object", false, "Lens and color grading")]),
        new("video.export", UiText.Get("视频"), UiText.Get("导出视频"), UiText.Get("按时间轴逐帧渲染并编码 MP4；先后台准备快照，再进入导出队列"),
            [Param("path", "string", true, UiText.Get("输出视频绝对路径，不能已存在")),
             Param("timelinePath", "string", false, UiText.Get("相对Assets目录的时间轴资产，省略时用窗口当前时间轴")),
             Param("frameRate", "integer", false, UiText.Get("输出帧率 1–240，默认取导出设置"))]),
        new("video.status", UiText.Get("视频"), UiText.Get("读取视频导出状态"), UiText.Get("按路径读取单个任务状态，或列出最近任务"),
            [Param("path", "string", false, UiText.Get("输出视频路径，省略时列出最近任务"))]),
        new("video.cancel", UiText.Get("视频"), UiText.Get("取消视频导出"), UiText.Get("取消准备、排队、渲染或编码中的视频任务"),
            [Param("path", "string", true, UiText.Get("输出视频路径"))]),

        new("ui.setPanel", UiText.Get("界面"), UiText.Get("开关面板"), UiText.Get("显示或隐藏指定界面面板"),
            [Param("panel", "string", true, UiText.Get("面板标识，见 ui.panels")), Param("visible", "boolean", true, UiText.Get("是否显示"))]),
        new("asset.list", "资产", UiText.Get("列出资产"), UiText.Get("列出项目资产，可按目录、类型筛选并选择是否递归子目录"),
            [Param("folder", "string", false, UiText.Get("相对 Assets 的目录，缺省为根目录")),
             Param("kind", "string", false, UiText.Get("只看某种类型：可用 Scene/VoxelModel/Material 等枚举名，也可用 voxel/scene/material 等创建简写")),
             Param("recursive", "boolean", false, UiText.Get("是否递归子目录，默认 false"))]),
        new("asset.create", "资产", UiText.Get("新建资产"), UiText.Get("等同资产面板右键创建：体素数据、场景、调色盘、材质、渲染预设、动画片段、时间轴、文本、Markdown 与生成器"),
            [Param("kind", "string", true,
                 "voxel/scene/palette/material/renderpreset/animationclip/timeline/document/markdown/generator.js/generator.lua"),
             Param("folder", "string", false, UiText.Get("目标目录，缺省为 Assets 根目录")),
             Param("name", "string", false, UiText.Get("不含扩展名的文件名，缺省按类型自动编号")),
             Param("open", "boolean", false, UiText.Get("创建后立刻进入体素编辑空间或打开生成器面板，默认 false"))]),
        new("asset.createFolder", "资产", UiText.Get("新建文件夹"), UiText.Get("在指定目录创建资产文件夹"),
            [Param("folder", "string", false, UiText.Get("父目录，缺省为 Assets 根目录")), Param("name", "string", true, UiText.Get("文件夹名称"))]),
        new("asset.rename", "资产", UiText.Get("重命名资产"), UiText.Get("重命名资产并让场景与预制体中的引用跟随；name 只给主名时自动保留原扩展名"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的原路径")), Param("name", "string", true, UiText.Get("新名称"))]),
        new("asset.move", "资产", UiText.Get("移动资产"), UiText.Get("把资产移动到 Assets 下的另一个目录并让引用跟随"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的原路径")), Param("folder", "string", true, UiText.Get("目标目录"))]),
        new("asset.duplicate", "资产", UiText.Get("创建资产副本"), UiText.Get("复制资产文件并生成独立的资源元数据，可指定目标目录"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的原资产路径")), Param("folder", "string", false, UiText.Get("目标目录，缺省与原资产同目录"))]),
        new("asset.delete", "资产", UiText.Get("删除资产"), UiText.Get("删除资产文件，组件中的引用保留为失效引用"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的路径"))]),
        new("asset.references", "资产", UiText.Get("查询资产引用"), UiText.Get("查询资产被当前场景对象和项目内场景、预制体文件引用的位置，删除前可据此判断断链"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的资产路径"))]),
        new("asset.info", "资产", UiText.Get("读取资产信息"), UiText.Get("读取资产类型、大小与修改时间；体素数据额外给出体素数量、包围盒、对象片段数与材质定义数"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的资产路径"))]),
        new("asset.materials", "资产", UiText.Get("读取资产材质"), UiText.Get("读取体素资产文件内的材质定义与槽位绑定，包含金属度、粗糙度、折射率等参数，用于核对导入结果"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的资产路径"))]),
        new("asset.exportSchem", "Minecraft", UiText.Get("导出 Minecraft 结构"), UiText.Get("导出 Sponge v2 结构到 Assets/Exports"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的体素资产路径"))]),
        new("asset.exportVox", "资产", UiText.Get("导出体素资产为vox"), UiText.Get("把项目内体素资产导出成 MagicaVoxel .vox（含 MATL 材质），写入 Assets/Exports"),
            [Param("path", "string", true, UiText.Get("相对 Assets 的体素资产路径"))]),
        new("asset.stage.status", "资产", UiText.Get("读取编辑空间状态"), UiText.Get("返回是否在资产编辑空间、编辑的资产路径、脏标记与状态栏文本"), []),
        new("asset.stage.save", "资产", UiText.Get("保存编辑空间资产"), UiText.Get("保存当前编辑空间中的资产，等价顶栏“保存资产”与 Ctrl+S"), []),
        new("asset.stage.saveAsCopy", "资产", UiText.Get("另存副本并切换"), UiText.Get("把当前编辑的资产另存为副本并切换到副本继续编辑，未保存修改先写回原资产"), []),
        new("asset.openStage", "资产", UiText.Get("打开资产编辑空间"), UiText.Get("打开项目内体素数据或预制体的独立编辑空间"),
            [Param("path", "string", true, UiText.Get("相对项目 Assets 目录的资产路径"))]),
        new("asset.returnScene", "资产", UiText.Get("返回场景"), UiText.Get("返回原场景；有未保存修改时需带 save=true 保存或 discard=true 放弃"),
            [Param("save", "boolean", false, UiText.Get("返回前先保存资产，默认 false")),
             Param("discard", "boolean", false, UiText.Get("返回前放弃未保存修改，默认 false"))]),
        new("ui.openRenderSection", UiText.Get("界面"), UiText.Get("展开渲染配置分组"), UiText.Get("打开渲染配置面板并独占展开指定分组，供截图与文档取证使用"),
            [Param("section", "string", true, UiText.Get("分组标识：lighting/palette/color/path/material/camera/lod；environment 会打开独立的环境配置窗口"))]),
        new("perf.profile", UiText.Get("性能"), UiText.Get("强制性能采样"), UiText.Get("不打开分析器窗口也开启 GPU 时间戳采样，供命令行取证"),
            [Param("enabled", "boolean", true, UiText.Get("是否开启"))]),
        new("project.importVox", UiText.Get("项目"), UiText.Get("导入体素模型"), UiText.Get("按路径导入 .vox/.qb/.schem/.nbt/.mvmodel 到项目并打开，返回资产路径与体素统计"),
            [Param("path", "string", true, UiText.Get("体素模型文件路径"))]),
        new("project.createFromVox", UiText.Get("项目"), UiText.Get("从vox新建项目"), UiText.Get("按欢迎界面“从 MagicaVoxel 文件创建项目”的同一路径生成项目文件，供脚本复现该流程"),
            [Param("folder", "string", true, UiText.Get("新项目目录，必须不存在或为空")),
             Param("vox", "string", true, UiText.Get("MagicaVoxel .vox 文件路径"))]),
        new("project.createFromTemplate", UiText.Get("项目"), UiText.Get("按模板新建项目"), UiText.Get("用内置示例模板（如 GlassShowcase）生成项目文件，供脚本复现并验收模板场景"),
            [Param("folder", "string", true, UiText.Get("新项目目录，必须不存在或为空")),
             Param("template", "string", true, UiText.Get("模板 Id 或模板名称"))]),
        new("perf.stats", UiText.Get("性能"), UiText.Get("读取性能汇总"), UiText.Get("返回最近若干帧的 GPU 采样与视口耗时的均值、P95 与峰值"), []),
        new("camera.setPostProcess", UiText.Get("相机"), UiText.Get("设置相机后处理效果"), UiText.Get("开关相机后处理栈里的效果并写入强度与采样数，用于非光追画质标定"),
            [Param("name", "string", false, UiText.Get("相机对象名")), Param("effect", "string", true, UiText.Get("效果类型，如 AmbientOcclusion 或 VoxelIndirectLight")), Param("enabled", "boolean", false, UiText.Get("是否启用")), Param("intensity", "number", false, UiText.Get("强度")), Param("samples", "integer", false, UiText.Get("采样数"))]),
        new("render.captureDisplay", UiText.Get("渲染"), UiText.Get("保存当前显示结果"), UiText.Get("把当前最终显示图直接存成 PNG，不做重新渲染，用于核对非光追通道的画面"),
            [Param("path", "string", true, UiText.Get("输出 PNG 路径"))]),
        new("ui.setCenterTab", UiText.Get("界面"), UiText.Get("切换中央页面"), UiText.Get("把中央区域切到场景或渲染页面，等同点击页签"),
            [Param("tab", "string", true, UiText.Get("scene 或 render"))]),
        new("ui.curvePage", UiText.Get("界面"), UiText.Get("曲线渲染器"), UiText.Get("切换曲线检查器页面"),
            [Param("page", "string", true, "Shape / Points / Output")]),
        new("ui.status", UiText.Get("界面"), UiText.Get("读取状态栏"), UiText.Get("读取编辑器状态栏文本"), []),
        new("project.info", UiText.Get("项目"), UiText.Get("读取项目信息"), UiText.Get("读取当前项目的路径、场景与统计"), []),
        new("scene.components.list", UiText.Get("场景"), UiText.Get("列出对象组件"), UiText.Get("列出对象上全部组件的类型、启用状态、体素数量与生成器待更新状态"),
            [.. TargetIdOrName]),
        new("curve.get", UiText.Get("程序化体素"), UiText.Get("读取曲线渲染器"), UiText.Get("读取曲线控制点、生成参数与体素统计"),
            [.. TargetIdOrName]),
        new("curve.set", UiText.Get("程序化体素"), UiText.Get("写入曲线渲染器"), UiText.Get("写入曲线参数或整体替换控制点，默认立即重建体素"),
            [.. TargetIdOrName,
             Param("points", "object[]", false, UiText.Get("控制点数组：position/tangentIn/tangentOut/rotation 或 euler/tangentMode/width")),
             Param("closed", "boolean", false, UiText.Get("是否闭合")),
             Param("interpolation", "string", false, UiText.Get("Bezier 或 Linear")),
             Param("shape", "string", false, UiText.Get("截面形状：Square/Round/Beads/Cross")),
             Param("radius", "number", false, UiText.Get("截面半径（格）")),
             Param("step", "number", false, UiText.Get("沿曲线的采样间距（格）")),
             Param("resolution", "integer", false, UiText.Get("每段采样数，4 到 64")),
             Param("color", "color", false, UiText.Get("体素颜色，[r,g,b] 或 \"r,g,b\"，取值 0 到 1")),
             Param("alpha", "number", false, UiText.Get("体素透明度，0 到 1")),
             Param("emissive", "boolean", false, UiText.Get("体素是否带自发光")),
             Param("materialSlot", "integer", false, UiText.Get("生成体素的本地材质槽")),
             Param("sortingLayer", "string", false, UiText.Get("排序图层")),
             Param("sortingOrder", "integer", false, UiText.Get("排序顺序")),
             Param("editing", "boolean", false, UiText.Get("是否处于曲线编辑模式")),
             Param("output", "string", false, UiText.Get("输出方式：Tube 或 Scatter")),
             Param("sourceKind", "string", false, UiText.Get("沿曲线摆放的体素源：ModelAsset/PrefabAsset")),
             Param("sourcePath", "string", false, UiText.Get("体素源资产路径")),
             Param("spacingMode", "string", false, UiText.Get("Distance 或 Count")),
             Param("spacing", "number", false, UiText.Get("沿弧长的摆放间距（格）")),
             Param("scatterCount", "integer", false, UiText.Get("按数量均分时的物件数量")),
             Param("scatterAlign", "string", false, "Tangent/Horizontal/Fixed"),
             Param("scatterPivot", "string", false, UiText.Get("Center 或 Bottom")),
             Param("roll", "number", false, UiText.Get("绕朝向轴的滚转角（度）")),
             Param("jitterDistance", "number", false, UiText.Get("沿切线的间距抖动上限（格）")),
             Param("jitterAngle", "number", false, UiText.Get("朝向抖动上限（度）")),
             Param("startOffset", "number", false, UiText.Get("起点留空弧长")),
             Param("endOffset", "number", false, UiText.Get("终点留空弧长")),
             Param("groundSnap", "boolean", false, UiText.Get("是否沿竖直方向贴地")),
             Param("groundOffset", "integer", false, UiText.Get("贴地后的上下偏移格数")),
             Param("scatterSeed", "integer", false, UiText.Get("抖动随机种子")),
             Param("closedWrap", "boolean", false, UiText.Get("闭合曲线是否首尾相连")),
             Param("generate", "boolean", false, UiText.Get("是否立即重建体素，默认 true"))]),
        new("curve.generate", UiText.Get("程序化体素"), UiText.Get("重建曲线体素"), UiText.Get("按当前曲线参数重新生成体素"),
            [.. TargetIdOrName]),
        new("curve.create", UiText.Get("程序化体素"), UiText.Get("新建曲线对象"), UiText.Get("新建带曲线渲染器的对象并生成体素"),
            [Param("name", "string", false, UiText.Get("对象名称，默认“曲线渲染器”")),
             Param("parentId", "string", false, UiText.Get("父对象标识，缺省挂到场景根")),
             Param("position", "integer[3]", false, UiText.Get("对象格位置"))]),
        new("tree.get", UiText.Get("程序化体素"), UiText.Get("读取树生成器"), UiText.Get("读取树的风格、树干、枝条、树冠、颜色参数与体素统计"),
            [.. TargetIdOrName]),
        new("tree.set", UiText.Get("程序化体素"), UiText.Get("写入树生成器"), UiText.Get("写入树参数，默认立即生成新树"),
            [.. TargetIdOrName,
             Param("style", "string", false, "Broadleaf/Conifer/Bush/Palm/Willow/Cherry/Dead"),
             Param("seed", "integer", false, UiText.Get("随机种子")),
             Param("trunkHeight", "integer", false, UiText.Get("树干高度（格）")),
             Param("trunkRadius", "number", false, UiText.Get("树干半径（格）")),
             Param("trunkLean", "number", false, UiText.Get("树干倾斜角（度）")),
             Param("trunkBend", "number", false, UiText.Get("树干弯曲强度 0 到 1")),
             Param("trunkTaper", "number", false, UiText.Get("树干收缩比例 0 到 0.95")),
             Param("rootFlare", "number", false, UiText.Get("树根外扩强度 0 到 1")),
             Param("branchCount", "integer", false, UiText.Get("主枝数量 0 到 24")),
             Param("branchLength", "number", false, UiText.Get("主枝长度（格）")),
             Param("branchThickness", "number", false, UiText.Get("主枝粗细（格）")),
             Param("branchAngle", "number", false, UiText.Get("主枝上扬角（度）")),
             Param("branchDroop", "number", false, UiText.Get("枝条下垂程度 -1 到 1")),
             Param("branchDepth", "integer", false, UiText.Get("分叉层数 0 到 3")),
             Param("crownStart", "number", false, UiText.Get("树冠起始高度比例 0.05 到 1")),
             Param("crownRadius", "number", false, UiText.Get("树冠水平半径（格）")),
             Param("crownHeight", "number", false, UiText.Get("树冠高度（格）")),
             Param("crownShape", "string", false, "Sphere/Ellipsoid/Cone/Umbrella/Layered/None"),
             Param("leafDensity", "number", false, UiText.Get("树叶密度 0.05 到 1")),
             Param("leafSize", "number", false, UiText.Get("叶团半径（格）")),
             Param("barkColor", "color", false, UiText.Get("树皮颜色，[r,g,b] 或 \"r,g,b\"，取值 0 到 1")),
             Param("leafColor", "color", false, UiText.Get("树叶主色，取值 0 到 1")),
             Param("leaf2Color", "color", false, UiText.Get("树叶辅色，取值 0 到 1")),
             Param("colorVariation", "number", false, UiText.Get("辅色混入比例 0 到 1")),
             Param("emissiveLeaves", "boolean", false, UiText.Get("树叶是否自发光")),
             Param("materialSlot", "integer", false, UiText.Get("生成体素的本地材质槽")),
             Param("sortingLayer", "string", false, UiText.Get("排序图层")),
             Param("sortingOrder", "integer", false, UiText.Get("排序顺序")),
             Param("generate", "boolean", false, UiText.Get("是否立即生成新树，默认 true"))]),
        new("tree.generate", UiText.Get("程序化体素"), UiText.Get("生成树体素"), UiText.Get("按当前参数重新生成一棵树，替换组件里的体素数据"),
            [.. TargetIdOrName]),
        new("generator.bake", UiText.Get("程序化体素"), UiText.Get("烘焙为可编辑模型"), UiText.Get("将选中对象的生成结果转换为可绘制体素"),
            [.. TargetIdOrName]),
        new("model.boolean", UiText.Get("模型"), UiText.Get("布尔运算"), UiText.Get("按模型格坐标执行布尔运算"),
            [.. TargetIdOrName, Param("operand", "string", true, UiText.Get("运算对象")),
             Param("operation", "string", true, "Union / Difference / Intersection"),
             Param("hide", "boolean", false, UiText.Get("应用后隐藏运算对象"))]),
        new("model.extrude", UiText.Get("模型"), UiText.Get("展开"), UiText.Get("沿外露面展开，负深度向内擦除"),
            [.. TargetIdOrName, Param("cell", "integer[3]", true, "XYZ"), Param("normal", "integer[3]", true, "XYZ"),
             Param("depth", "integer", true, UiText.Get("深度"))]),
        new("model.tool", UiText.Get("模型"), UiText.Get("选择绘制工具"), UiText.Get("进入指定模型的绘制模式并选择工具"),
            [.. TargetIdOrName, Param("tool", "string", true, "Draw / Erase / Recolor / Eyedropper / Line / Box / BoxErase / Fill / Geometry / Curve / Extrude")]),
        new("tree.instantiate", UiText.Get("程序化体素"), UiText.Get("实例化树为模型"), UiText.Get("把树生成器替换成体素模型组件：之后可以进入绘制模式，撤销可恢复生成器"),
            [.. TargetIdOrName]),
        new("tree.create", UiText.Get("程序化体素"), UiText.Get("新建树对象"), UiText.Get("新建带树生成器的对象并生成一棵树"),
            [Param("name", "string", false, UiText.Get("对象名称，默认“树生成器”")),
             Param("parentId", "string", false, UiText.Get("父对象标识，缺省挂到场景根")),
             Param("position", "integer[3]", false, UiText.Get("对象格位置")),
             Param("style", "string", false, UiText.Get("树风格，默认 Broadleaf"))]),
        new("tilelayer.create", UiText.Get("程序化体素"), UiText.Get("新建瓷砖对象"), UiText.Get("新建带瓷砖铺设组件的对象；需要已有模型对象提供墙面"),
            [Param("name", "string", false, UiText.Get("对象名称，默认“瓷砖铺设”")),
             Param("parentId", "string", false, UiText.Get("父对象标识，缺省挂到场景根")),
             Param("position", "integer[3]", false, UiText.Get("对象格位置")),
             Param("origin", "integer[3]", false, UiText.Get("盒体最小角，对象局部坐标")),
             Param("size", "integer[3]", false, UiText.Get("盒体三轴格数")),
             Param("facing", "string", false, UiText.Get("朝向：NegZ/PosZ/PosX/NegX/PosY/NegY，默认 NegZ")),
             Param("sourceKind", "string", false, UiText.Get("体素源：ModelAsset/PrefabAsset/Embedded")),
             Param("sourcePath", "string", false, "体素源资产路径，形如 Assets/Worlds/瓷砖.mvmodel"),
             Param("sourceOffset", "integer[3]", false, UiText.Get("从源的哪一角开始取瓷砖")),
             Param("tileWidth", "integer", false, UiText.Get("瓷砖 U 方向格数，0 表示跟随源")),
             Param("tileHeight", "integer", false, UiText.Get("瓷砖 V 方向格数，0 表示跟随源")),
             Param("tileDepth", "integer", false, UiText.Get("瓷砖 W 方向取源的前几层，默认 1")),
             Param("gap", "integer", false, UiText.Get("缝宽格数")),
             Param("stagger", "boolean", false, UiText.Get("是否错缝")),
             Param("rotation", "string", false, "None/QuarterRandom/RowAlternate"),
             Param("variantCount", "integer", false, UiText.Get("沿源 U 等分的变体数")),
             Param("seed", "integer", false, UiText.Get("随机种子")),
             Param("jitterU", "integer", false, UiText.Get("横向抖动上限")),
             Param("jitterV", "integer", false, UiText.Get("纵向抖动上限")),
             Param("fit", "string", false, "PerColumn/BlockFront/BlockBack"),
             Param("surfaceTolerance", "integer", false, UiText.Get("共面容差格数")),
             Param("maxDepth", "integer", false, UiText.Get("沿朝向往里找墙的最大格数")),
             Param("offset", "integer", false, UiText.Get("整体外凸格数，可为负")),
             Param("edge", "string", false, "Clip/SkipTile"),
             Param("sourceObjectId", "string", false, UiText.Get("把该模型对象的体素抓成内嵌瓷砖源")),
             Param("fitObjectId", "string", false, UiText.Get("把该模型对象的包围盒外扩一格作为盒体")),
             Param("generate", "boolean", false, UiText.Get("是否立即生成，默认 true"))]),
        new("tilelayer.get", UiText.Get("程序化体素"), UiText.Get("读取瓷砖组件"), UiText.Get("读取盒体、朝向、体素源、排布参数与生成统计"),
            [.. TargetIdOrName]),
        new("tilelayer.set", UiText.Get("程序化体素"), UiText.Get("写入瓷砖组件"), UiText.Get("写入瓷砖参数，默认立即重新生成"),
            [.. TargetIdOrName,
             Param("origin", "integer[3]", false, UiText.Get("盒体最小角，对象局部坐标")),
             Param("size", "integer[3]", false, UiText.Get("盒体三轴格数")),
             Param("facing", "string", false, UiText.Get("朝向：NegZ/PosZ/PosX/NegX/PosY/NegY")),
             Param("sourceKind", "string", false, UiText.Get("体素源：ModelAsset/PrefabAsset/Embedded")),
             Param("sourcePath", "string", false, UiText.Get("体素源资产路径")),
             Param("sourceOffset", "integer[3]", false, UiText.Get("从源的哪一角开始取瓷砖")),
             Param("tileWidth", "integer", false, UiText.Get("瓷砖 U 方向格数，0 表示跟随源")),
             Param("tileHeight", "integer", false, UiText.Get("瓷砖 V 方向格数，0 表示跟随源")),
             Param("tileDepth", "integer", false, UiText.Get("瓷砖 W 方向取源的前几层，默认 1")),
             Param("gap", "integer", false, UiText.Get("缝宽格数")),
             Param("stagger", "boolean", false, UiText.Get("是否错缝")),
             Param("rotation", "string", false, "None/QuarterRandom/RowAlternate"),
             Param("variantCount", "integer", false, UiText.Get("变体数")),
             Param("seed", "integer", false, UiText.Get("随机种子")),
             Param("jitterU", "integer", false, UiText.Get("横向抖动上限")),
             Param("jitterV", "integer", false, UiText.Get("纵向抖动上限")),
             Param("fit", "string", false, "PerColumn/BlockFront/BlockBack"),
             Param("surfaceTolerance", "integer", false, UiText.Get("共面容差格数")),
             Param("maxDepth", "integer", false, UiText.Get("最大探测深度")),
             Param("offset", "integer", false, UiText.Get("整体外凸格数")),
             Param("edge", "string", false, "Clip/SkipTile"),
             Param("autoRebuild", "boolean", false, UiText.Get("参数改动后是否自动重算")),
             Param("sourceObjectId", "string", false, UiText.Get("把该模型对象的体素抓成内嵌瓷砖源")),
             Param("fitObjectId", "string", false, UiText.Get("把该模型对象的包围盒外扩一格作为盒体")),
             Param("generate", "boolean", false, UiText.Get("是否立即重新生成，默认 true"))]),
        new("tilelayer.generate", UiText.Get("程序化体素"), UiText.Get("重新生成瓷砖"), UiText.Get("按当前参数重新贴着墙生成瓷砖"),
            [.. TargetIdOrName]),
        new("tilelayer.instantiate", UiText.Get("程序化体素"), UiText.Get("实例化瓷砖为模型"), UiText.Get("把瓷砖组件替换成体素模型组件，之后可以进入绘制模式"),
            [.. TargetIdOrName]),
        new("tilelayer.captureSource", UiText.Get("程序化体素"), UiText.Get("抓取瓷砖源"), UiText.Get("把场景中另一个模型对象的体素抓成组件的内嵌瓷砖源"),
            [.. TargetIdOrName, Param("sourceId", "string", false, UiText.Get("提供体素的模型对象标识或名称"))]),
        new("scene.array.get", UiText.Get("编辑动作"), UiText.Get("读取对象阵列设定"), UiText.Get("读取阵列方式、份数、间距与选中对象的包围盒，并预估副本份数"),
            [Param("ids", "string[]", false, UiText.Get("参与阵列的对象标识或名称，省略时用当前选择"))]),
        new("scene.array.apply", UiText.Get("编辑动作"), UiText.Get("执行对象阵列"), UiText.Get("按方式复制选中对象：副本是独立对象，一步撤销可全退回"),
            [Param("mode", "string", false, "Rectangular/Ring/Mirror"),
             Param("counts", "integer[3]", false, UiText.Get("矩形三轴份数，含原件")),
             Param("steps", "integer[3]", false, UiText.Get("矩形三轴间距（格）")),
             Param("gap", "integer", false, UiText.Get("按包围盒间距时的额外空隙")),
             Param("spacing", "string", false, UiText.Get("间距口径：Cells/BoundingBox")),
             Param("axis", "integer", false, UiText.Get("环形与镜像的轴，0 为 X、1 为 Y、2 为 Z")),
             Param("ringCount", "integer", false, UiText.Get("环形份数，含原件")),
             Param("center", "number[3]", false, UiText.Get("环形与镜像的中心点，省略时按选中内容自动")),
             Param("group", "boolean", false, UiText.Get("是否把副本打到一个新建父对象下")),
             Param("ids", "string[]", false, UiText.Get("参与阵列的对象标识或名称，省略时用当前选择"))]),
    ];

    /// <summary>
    /// 列出全部可调用命令，供 MCP 自行发现能力
    /// </summary>
    /// <param name="request">命令 JSON</param>
    /// <returns>命令登记表</returns>
    internal static object ListEditorCommands(JsonElement request)
    {
        var args = Unwrap(request);
        var category = ReadString(args, "category");
        var query = ReadString(args, "query") ?? "";
        var prefix = ReadString(args, "prefix") ?? "";
        var offset = Math.Max(0, ReadInteger(args, "offset") ?? 0);
        var limit = Math.Clamp(ReadInteger(args, "limit") ?? CommandTable.Length, 1, CommandTable.Length);
        var matches = CommandTable.Where(item =>
            (string.IsNullOrWhiteSpace(category) || string.Equals(item.Category, category, StringComparison.OrdinalIgnoreCase))
            && item.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && $"{item.Id} {item.Title} {item.Description}".Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var entries = matches.Skip(offset).Take(limit).ToArray();
        return new
        {
            total = matches.Length, offset,
            count = entries.Length,
            commands = entries.Select(item => new
            {
                id = item.Id,
                category = item.Category,
                title = item.Title,
                description = item.Description,
                parameters = item.Parameters.Select(parameter => new
                {
                    name = parameter.Name,
                    type = parameter.Type,
                    required = parameter.Required,
                    description = parameter.Description,
                }).ToArray(),
            }).ToArray(),
        };
    }

    /// <summary>
    /// 按编号执行一条登记命令
    /// </summary>
    /// <param name="request">命令 JSON，带 commandId 与 arguments</param>
    /// <returns>命令结果</returns>
    private object ExecuteEditorCommand(JsonElement request)
    {
        var arguments = Unwrap(request);
        var commandId = ReadString(arguments, "commandId") ?? ReadString(request, "commandId");
        if (string.IsNullOrWhiteSpace(commandId)) throw new ArgumentException(UiText.Get("缺少 commandId"));
        var payload = arguments.TryGetProperty("arguments", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested : arguments;
        if (commandId.StartsWith("material.", StringComparison.Ordinal) || commandId.StartsWith("model.materials.", StringComparison.Ordinal))
            RejectLegacyMaterialSlot(payload);
        return commandId switch
        {
            "editor.undo" or "editor.redo" or "editor.history" => HandleHistoryCommand(commandId),
            "voxel.brush" => ControlLiveBrush(payload),
            "ui.layout" => ControlWorkspace(payload),
            "ui.panels" => new { panels = PanelIds.Select(x => new { id = x.Id, title = x.Title }).ToArray() },
            "ui.windowState" => RunOnUi(() =>
            {
                if (EditorApplication.Headless && ReadString(payload, "action") is not null)
                    throw new InvalidOperationException("A hidden worker cannot minimize or restore a desktop window.");
                switch (ReadString(payload, "action"))
                {
                    case null: break;
                    case "minimize":
                        if (WindowState != OpenTK.Windowing.Common.WindowState.Minimized)
                        {
                            _beforeMinimize = WindowState;
                            WindowState = OpenTK.Windowing.Common.WindowState.Minimized;
                        }
                        break;
                    case "restore":
                        if (WindowState == OpenTK.Windowing.Common.WindowState.Minimized)
                            WindowState = _beforeMinimize;
                        break;
                    default: throw new ArgumentException("Expected minimize or restore");
                }
                return new { state = WindowState.ToString(), focused = IsFocused, samples = _pipeline?.AccumulatedSamples ?? 0 };
            }),
            "ui.inspect" => InspectControls(payload),
            _ when commandId.StartsWith("ui.input", StringComparison.Ordinal) => ExecuteInputCommand(commandId, payload),
            "probe.fit" => ExecuteProbeFit(payload),
            "light.set" => SetSceneLight(payload),
            "rig.skeleton" => ExecuteRigSkeleton(payload),
            "cloth.bake" => ExecuteClothBake(payload),
            "rig.fullSkin" => ExecuteFullSkin(payload),
            "rig.dynamics" => ExecuteDynamics(payload),
            "rig.humanoid" => ExecuteHumanRig(payload),
            "rig.skin" or "rig.paint" or "rig.display" or "rig.solve" or "rig.inspect" or "rig.contacts" or "rig.contact" => ExecuteTwoBoneIk(commandId, payload),
            "model.modifiers.get" or "model.modifiers.set" or "model.modifiers.apply" => HandleModifierCommand(commandId, payload),
            "material.presets" => DescribeMaterialPresets(),
            "material.createPreset" => CreatePresetMaterial(payload),
            "clip.retarget" => ExecuteActionReuse(payload),
            "clip.library" => ExecuteActionLibrary(payload),
            _ when commandId.StartsWith("clip.", StringComparison.Ordinal) => ExecuteClipCommand(commandId, payload),
            _ when commandId.StartsWith("voxel.cells.", StringComparison.Ordinal) => ExecuteCellCommand(commandId, payload),
            _ when commandId.StartsWith("minecraft.", StringComparison.Ordinal) => ExecuteMinecraftCommand(commandId, payload),
            "scene.list" => ListSceneObjects(),
            "scene.create" => CreateSceneObject(payload),
            "scene.rename" => RenameSceneObject(payload),
            "scene.delete" => DeleteSceneObject(payload),
            "scene.setParent" => SetSceneObjectParent(payload),
            "scene.setVisible" => SetSceneObjectFlag(payload, visible: true),
            "scene.setLocked" => SetSceneObjectFlag(payload, visible: false),
            "scene.setLayer" => SetSceneObjectLayer(payload),
            "scene.setTransform" => SetSceneObjectTransform(payload),
        "scene.setModelRotation" => SetSceneModelRotation(payload),
            "scene.select" => QueueSelectObject(WrapArguments(payload)),
            "scene.selection" => DescribeSelection(),
            "scene.components.get" => GetEnvironmentComponents(payload),
            "scene.components.set" => SetEnvironmentComponents(payload),
            "layer.list" => ListLayers(),
            "layer.create" => CreateLayer(payload),
            "layer.setVisible" => SetLayerVisible(payload),
            "camera.list" => ListCameras(),
            "camera.create" => CreateCamera(payload),
            "camera.setTransform" => SetCameraTransform(payload),
            "camera.setParams" => SetCameraParameters(payload),
            "camera.setActive" => SetActiveCamera(payload),
            "view.setCamera" => SetViewportCamera(payload),
            "scene.worldState" => DescribeWorldState(),
            "material.list" => ListMaterials(),
            "material.get" => GetMaterial(payload),
            "material.create" => CreateMaterial(payload),
            "material.set" => SetMaterial(payload),
            "material.remove" => RemoveMaterial(payload),
            "material.references" => GetMaterialReferences(payload),
            "model.materials.get" => GetModelMaterials(payload),
            "model.materials.bind" => BindModelMaterial(payload),
            "environment.preset" => ManageEnvironmentPreset(payload),
            "render.denoise" => ControlDenoising(payload),
            "render.exportDialog" => ControlImageExportDialog(payload),
            "render.settings.get" => DescribeRenderSettings(),
            "render.effectiveSettings" => DescribeEffectiveRenderSettings(),
            "render.settings.set" => ApplyRenderSettings(payload),
            "render.resetAccumulation" => ResetRenderAccumulation(),
            "model.scale" => SetModelScale(payload),
            "model.mirrorX" => SetModelMirrorX(payload),
            "model.mirror" => SetModelMirrorAxis(payload),
            "voxel.stroke" => ExecuteVoxelStroke(payload),
            "timeline.list" => ListTimelineAssets(),
            "timeline.get" => GetTimelineAsset(payload),
            "timeline.create" => CreateTimelineAsset(payload),
            "timeline.set" => SetTimelineAsset(payload),
            "timeline.update" => UpdateTimelineAsset(payload),
            "timeline.state" => DescribeTimelineState(),
            "timeline.seek" => SeekTimeline(payload),
            "timeline.play" => SetTimelinePlaying(true),
            "timeline.pause" => SetTimelinePlaying(false),
            "timeline.validate" => ValidateTimelineAsset(payload),
            "video.film" => ControlFilm(payload),
            "video.export" => ExportVideoFromArguments(payload),
            "video.status" => DescribeVideoExports(payload),
            "video.cancel" => CancelVideoExportFromArguments(payload),

            "perf.profile" => SetForcedProfiling(payload),
            "camera.setPostProcess" => SetCameraPostProcess(payload),
            "render.captureDisplay" => RunOnUi(() =>
            {
                var path = Path.GetFullPath(ReadString(payload, "path") ?? throw new ArgumentException("missing path"));
                var saved = _pipeline?.SaveDisplayPng(path) == true;
                return new { path, saved };
            }),
            "project.importVox" => RunOnUi(() =>
                ImportVoxFromPath(ReadString(payload, "path") ?? throw new ArgumentException(UiText.Get("缺少 path")))),
            "project.createFromVox" => CreateProjectFromVox(payload),
            "project.createFromTemplate" => CreateProjectFromTemplate(payload),
            "perf.stats" => DescribePerformanceStats(),
            "ui.setPanel" => SetPanel(payload),            "ui.setCenterTab" => SetCenterTab(payload),
            "asset.list" => ListProjectAssets(payload),
            "asset.create" => CreateProjectAsset(payload),
            "asset.createFolder" => CreateProjectFolder(payload),
            "asset.rename" => RenameProjectAsset(payload),
            "asset.move" => MoveProjectAsset(payload),
            "asset.delete" => DeleteProjectAsset(payload),
            "asset.duplicate" => DuplicateProjectAsset(payload),
            "asset.references" => DescribeAssetReferences(payload),
            "asset.info" => DescribeAssetInfo(payload),
            "asset.materials" => DescribeAssetMaterials(payload),
            "asset.exportSchem" => ExportAssetVox(payload, true),
            "asset.exportVox" => ExportAssetVox(payload),
            "asset.stage.status" => DescribeAssetStage(),
            "asset.stage.save" => SaveAssetStageFromAutomation(),
            "asset.stage.saveAsCopy" => SaveAssetStageCopyFromAutomation(),
            "asset.openStage" => RunOnUi(() =>
            {
                var path = ReadString(payload, "path") ?? throw new ArgumentException(UiText.Get("缺少 path"));
                if (IsAssetStage)
                {
                    var editingPath = _voxelStage?.RelativePath ?? _prefabStage?.RelativePath;
                    if (string.Equals(editingPath, path, StringComparison.OrdinalIgnoreCase))
                        return new { opened = true, name = ActiveEditingName, status = UiText.Format($"当前已在编辑空间打开该资产：{path}") };
                    throw new InvalidOperationException(UiText.Get("请先返回场景，再打开其他资产"));
                }
                if (path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) OpenPrefabAssetStage(path);
                else OpenVoxelAssetStage(path);
                return new { opened = IsAssetStage, name = ActiveEditingName, status = _statusText };
            }),
            "asset.returnScene" => RunOnUi(() =>
            {
                if (!IsAssetStage) return new { returned = true, status = UiText.Get("当前已在场景中") };
                var save = ReadBoolean(payload, "save") ?? false;
                var discard = ReadBoolean(payload, "discard") ?? false;
                if (save && discard) throw new InvalidOperationException(UiText.Get("save 与 discard 不能同时为 true"));
                var wasDirty = _sceneDocumentDirty;
                if (wasDirty)
                {
                    if (save)
                    {
                        if (!SaveAssetStage()) throw new InvalidOperationException(_statusText);
                    }
                    else if (!discard)
                    {
                        throw new InvalidOperationException(
                            UiText.Get("资产有未保存修改；带 save=true 保存后返回，或带 discard=true 放弃修改后返回"));
                    }
                }

                if (_prefabStage is not null) ReturnFromPrefabAssetStage(); else ReturnFromVoxelAssetStage(false);
                return new { returned = !IsAssetStage, saved = save && wasDirty, discarded = discard && wasDirty, status = _statusText };
            }),
            "ui.openRenderSection" => OpenRenderSection(payload),
            "ui.curvePage" => RunOnUi(() =>
            {
                var selected = GetSelectedSceneObject();
                if (selected is null || !selected.Components.Any(SceneComponentTypes.IsCurveRenderer) ||
                    !Enum.TryParse<CurvePage>(ReadString(payload, "page"), true, out var page) || !Enum.IsDefined(page))
                    throw new ArgumentException(UiText.Get("请选中曲线并指定有效页面"));
                _curvePageOwner = selected.Id;
                _curvePage = page;
                return new { page = page.ToString() };
            }),
            "ui.status" => new { status = _statusText },
            "project.info" => DescribeProject(),
            "scene.components.list" => DescribeSceneComponents(payload),
            "curve.get" => DescribeCurveRenderer(payload),
            "curve.set" => SetCurveRenderer(payload),
            "curve.generate" => GenerateCurveRenderer(payload),
            "curve.create" => CreateCurveObject(payload),
            "tree.get" => DescribeTreeGenerator(payload),
            "tree.set" => SetTreeGenerator(payload),
            "tree.generate" => GenerateTreeGenerator(payload),
            "generator.bake" => RunOnUi(() =>
            {
                var target = RequireObject(payload);
                var component = GetGeneratedVoxelComponent(target);
                if (component is null || !_objectVoxels.TryGetWorld(target.Id, out var world) || world.OccupiedVoxelCount == 0)
                    throw new InvalidOperationException(UiText.Get("启用组件并生成体素后才能烘焙。"));
                InstantiateGeneratedVoxels(target, component, UiText.Get("体素模型"));
                return new { baked = target.Components.Any(SceneComponentTypes.IsVoxelModel), count = world.OccupiedVoxelCount };
            }),
            "model.boolean" => RunOnUi(() =>
            {
                var target = RequireObject(payload);
                var other = FindSceneObject(RequireScene(), ReadString(payload, "operand") ?? "");
                if (other is null || !Enum.TryParse<ModelOperation>(ReadString(payload, "operation"), true, out var op) || !Enum.IsDefined(op))
                    throw new ArgumentException(UiText.Get("布尔运算参数无效"));
                return new { changed = ApplyBoolean(target, other, op, ReadBoolean(payload, "hide") ?? true) };
            }),
            "model.extrude" => RunOnUi(() =>
            {
                var target = RequireObject(payload);
                VoxelCoord64 Coord(string key)
                {
                    var v = payload.GetProperty(key);
                    return new VoxelCoord64(v[0].GetInt64(), v[1].GetInt64(), v[2].GetInt64());
                }
                var normal = Coord("normal");
                var depth = ReadInteger(payload, "depth") ?? 0;
                if (Math.Abs((double)normal.X) + Math.Abs((double)normal.Y) + Math.Abs((double)normal.Z) != 1 ||
                    !_objectVoxels.TryGetWorld(target.Id, out var world) ||
                    ModelFace.Find(world, Coord("cell"), normal) is not { } face || depth == 0 ||
                    Math.Abs((long)depth) > ProceduralVoxelBudget / face.Cells.Count) throw new ArgumentException(UiText.Get("展开参数无效"));
                return new { area = face.Cells.Count, changed = ApplyModelChanges(target, UiText.Get("展开"), face.Extrude(depth)) };
            }),
            "model.tool" => RunOnUi(() =>
            {
                var target = RequireObject(payload);
                if (!target.Components.Any(c => SceneComponentTypes.IsVoxelModel(c) && c.Enabled) ||
                    !Enum.TryParse<EditorTool>(ReadString(payload, "tool"), true, out var tool) ||
                    !Enum.IsDefined(tool) || tool is EditorTool.Camera or EditorTool.Pick)
                    throw new InvalidOperationException(UiText.Get("请选择启用的模型和有效的绘制工具。"));
                EnsureCellCommitReady();
                RequestEnterVoxelDrawMode(target);
                if (_voxelEditTargetId == target.Id) _activeTool = tool;
                return new { active = _voxelEditTargetId == target.Id, tool = _activeTool.ToString() };
            }),
            "tree.instantiate" => InstantiateTreeGenerator(payload),
            "tree.create" => CreateTreeObject(payload),
            "tilelayer.create" => CreateTileObject(payload),
            "tilelayer.get" => DescribeTileLayer(payload),
            "tilelayer.set" => SetTileLayer(payload),
            "tilelayer.generate" => GenerateTileLayer(payload),
            "tilelayer.instantiate" => InstantiateTileLayer(payload),
            "tilelayer.captureSource" => CaptureTileSource(payload),
            "scene.array.get" => DescribeObjectArray(payload),
            "scene.array.apply" => ApplyObjectArrayCommand(payload),
            _ => throw new InvalidOperationException(UiText.Format($"不支持的编辑器命令：{commandId}")),
        };
    }

    /// <summary>
    /// 把会改动界面的操作投递到窗口线程并等待结果，保证与界面操作走同一条代码路径
    /// </summary>
    /// <param name="action">要执行的操作</param>
    /// <returns>操作返回值，没有返回值时返回 ok</returns>
    private readonly int _automationUiThreadId = Environment.CurrentManagedThreadId;

    private object RunOnUi(Func<object?> action)
    {
        // 控制服务器已在窗口线程 Pump；再次排队并阻塞会让窗口等待自己。
        if (Environment.CurrentManagedThreadId == _automationUiThreadId)
            return action() ?? new { ok = true };
        using var completed = new ManualResetEventSlim(false);
        object? result = null;
        Exception? failure = null;
        _pendingActions.Enqueue(() =>
        {
            try { result = action(); }
            catch (Exception exception) { failure = exception; }
            finally { completed.Set(); }
        });
        if (!completed.Wait(TimeSpan.FromSeconds(30)))
            throw new TimeoutException(UiText.Get("编辑器界面线程 30 秒内没有执行该操作"));
        if (failure is not null) throw new InvalidOperationException(failure.Message, failure);
        return result ?? new { ok = true };
    }

    /// <summary>
    /// 把参数重新包成 { arguments: ... }，复用只认 arguments 的旧命令入口
    /// </summary>
    private static JsonElement WrapArguments(JsonElement arguments)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { arguments }));
        return document.RootElement.Clone();
    }

    /// <summary>取出命令里的参数节点，兼容直接把参数写在请求根节点上的写法</summary>
    private static JsonElement Unwrap(JsonElement request) =>
        request.ValueKind == JsonValueKind.Object && request.TryGetProperty("arguments", out var value)
            ? value : request;

    private static string? ReadString(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? ReadBoolean(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False) ? value.GetBoolean() : null;

    private static double? ReadNumber(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static double[]? ReadVector(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
            return null;
        return [value[0].GetDouble(), value[1].GetDouble(), value[2].GetDouble()];
    }

    /// <summary>
    /// 读取颜色参数，同时接受 "r,g,b" 文本与 [r,g,b] 数组两种写法
    /// </summary>
    private static System.Numerics.Vector3? ReadColor(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 3)
            return new System.Numerics.Vector3((float)value[0].GetDouble(),
                (float)value[1].GetDouble(), (float)value[2].GetDouble());
        if (value.ValueKind != JsonValueKind.String) return null;
        var parts = (value.GetString() ?? string.Empty).Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 3 ||
            !float.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var red) ||
            !float.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var green) ||
            !float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var blue))
            return null;
        return new System.Numerics.Vector3(red, green, blue);
    }

    private SceneDocument RequireScene() =>
        _sceneDocument ?? throw new InvalidOperationException(UiText.Get("当前没有打开的场景"));

    private ProjectHandle RequireProject() =>
        _project ?? throw new InvalidOperationException(UiText.Get("当前没有打开的项目"));

    /// <summary>按 id 或名称解析目标对象，找不到时抛错</summary>
    private SceneObject RequireObject(JsonElement arguments)
    {
        var target = FindSceneObject(ReadString(arguments, "id"), ReadString(arguments, "name"));
        return target ?? throw new InvalidOperationException(
            UiText.Format($"找不到对象：{ReadString(arguments, "name") ?? ReadString(arguments, "id")}"));
    }

    private static readonly JsonSerializerOptions ComponentFieldJsonOptions = new(JsonSerializerDefaults.Web) { IncludeFields = true };

    private object GetEnvironmentComponents(JsonElement arguments) => RunOnUi(() => DescribeEnvironmentComponents(RequireObject(arguments)));

    private object DescribeEnvironmentComponents(SceneObject target) => new
    {
        objectId = target.Id.ToString(),
        name = target.Name,
        postProcessOverride = target.Components.FirstOrDefault(SceneComponentTypes.IsPostProcessOverride) is { } postProcess
            ? SceneComponentTypes.ReadPostProcessOverride(postProcess) : null,
        windField = target.Components.FirstOrDefault(SceneComponentTypes.IsWindField) is { } windField
            ? SceneComponentTypes.ReadWindField(windField) : null,
        windReceiver = target.Components.FirstOrDefault(SceneComponentTypes.IsWindReceiver) is { } windReceiver
            ? SceneComponentTypes.ReadWindReceiver(windReceiver) : null,
        puddleDecal = target.Components.FirstOrDefault(SceneComponentTypes.IsPuddleDecal) is { } puddle
            ? SceneComponentTypes.ReadSurfaceDeposit(puddle) : null,
        snowDecal = target.Components.FirstOrDefault(SceneComponentTypes.IsSnowDecal) is { } snow
            ? SceneComponentTypes.ReadSurfaceDeposit(snow) : null,
    };


    private object SetEnvironmentComponents(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var changed = false;
        if (arguments.TryGetProperty("postProcessOverride", out var postProcess) && postProcess.ValueKind == JsonValueKind.Object)
        {
            var component = target.Components.FirstOrDefault(SceneComponentTypes.IsPostProcessOverride);
            if (component is null)
            {
                component = SceneComponentTypes.CreatePostProcessOverride(new PostProcessOverrideComponentData());
                target.Components.Add(component);
            }
            SceneComponentTypes.WritePostProcessOverride(component, JsonSerializer.Deserialize<PostProcessOverrideComponentData>(MergeComponentFields(component.Data, postProcess).GetRawText(), ComponentFieldJsonOptions) ?? new PostProcessOverrideComponentData());
            changed = true;
        }
        if (arguments.TryGetProperty("windField", out var windField) && windField.ValueKind == JsonValueKind.Object)
        {
            var component = target.Components.FirstOrDefault(SceneComponentTypes.IsWindField);
            if (component is null)
            {
                component = SceneComponentTypes.CreateWindField(new WindFieldComponentData());
                target.Components.Add(component);
            }
            SceneComponentTypes.WriteWindField(component, JsonSerializer.Deserialize<WindFieldComponentData>(MergeComponentFields(component.Data, windField).GetRawText(), ComponentFieldJsonOptions) ?? new WindFieldComponentData());
            changed = true;
        }
        if (arguments.TryGetProperty("windReceiver", out var windReceiver) && windReceiver.ValueKind == JsonValueKind.Object)
        {
            var component = target.Components.FirstOrDefault(SceneComponentTypes.IsWindReceiver);
            if (component is null)
            {
                component = SceneComponentTypes.CreateWindReceiver(new WindReceiverComponentData());
                target.Components.Add(component);
            }
            SceneComponentTypes.WriteWindReceiver(component, JsonSerializer.Deserialize<WindReceiverComponentData>(MergeComponentFields(component.Data, windReceiver).GetRawText(), ComponentFieldJsonOptions) ?? new WindReceiverComponentData());
            changed = true;
        }
        foreach (var (name, isSnow) in new[] { ("puddleDecal", false), ("snowDecal", true) })
        {
            if (!arguments.TryGetProperty(name, out var patch) || patch.ValueKind != JsonValueKind.Object) continue;
            var component = target.Components.FirstOrDefault(isSnow ? SceneComponentTypes.IsSnowDecal : SceneComponentTypes.IsPuddleDecal);
            if (component is null)
            {
                component = isSnow ? SceneComponentTypes.CreateSnowDecal() : SceneComponentTypes.CreatePuddleDecal();
                target.Components.Add(component);
            }
            var data = JsonSerializer.Deserialize<SurfaceDepositComponentData>(MergeComponentFields(component.Data, patch).GetRawText(), ComponentFieldJsonOptions)
                ?? (isSnow ? SurfaceDepositComponentData.CreateSnow() : SurfaceDepositComponentData.CreatePuddle());
            SceneComponentTypes.WriteSurfaceDeposit(component, data);
            changed = true;
        }
        if (!changed) throw new ArgumentException(UiText.Get("至少提供一个环境交互组件对象字段"));
        MarkSceneDocumentDirty();
        return DescribeEnvironmentComponents(target);
    });

    private static JsonElement MergeComponentFields(JsonElement current, JsonElement patch)
    {
        var currentNode = current.ValueKind == JsonValueKind.Object ? JsonNode.Parse(current.GetRawText())!.AsObject() : new JsonObject();
        MergeObject(currentNode, patch);
        return JsonSerializer.SerializeToElement(currentNode, ComponentFieldJsonOptions);

        static void MergeObject(JsonObject target, JsonElement update)
        {
            foreach (var property in update.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Object && target[property.Name] is JsonObject existing)
                    MergeObject(existing, property.Value);
                else
                    target[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
        }
    }

    private object DescribeSceneObject(SceneObject item)
    {
        var model = item.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel);
        var modelData = model is null ? VoxelModelComponentData.Default : SceneComponentTypes.ReadVoxelModel(model);
        var camera = item.Components.FirstOrDefault(SceneComponentTypes.IsCamera);
        var layerName = _sceneDocument is not null && item.LayerIndex >= 0 && item.LayerIndex < _sceneDocument.LayerNames.Count
            ? _sceneDocument.LayerNames[item.LayerIndex] : null;
        var mode = item.Transform.Mode;
        var grid = item.Transform.Grid;
        var free = item.Transform.Free;
        return new
        {
            id = item.Id.ToString(),
            name = item.Name,
            parentId = item.ParentId?.ToString(),
            visible = item.Visible,
            locked = item.Locked,
            layerIndex = item.LayerIndex,
            layerName,
            isCamera = camera is not null,
            hasModel = model is not null,
            modelAsset = modelData.Model,
            voxelCount = modelData.VoxelCount,
            scaleX = modelData.ScaleX,
            scaleY = modelData.ScaleY,
            scaleZ = modelData.ScaleZ,
            mode = mode.ToString(),
            // position 是当前生效模式的位置；两套原始值同时给出，避免诊断只看 Free 而误判 Grid 对象
            position = mode == TransformMode.Grid
                ? new[] { (double)grid.Position.X, grid.Position.Y, grid.Position.Z }
                : new[] { free.Position.X, free.Position.Y, free.Position.Z },
            gridPosition = new[] { (double)grid.Position.X, grid.Position.Y, grid.Position.Z },
            freePosition = new[] { free.Position.X, free.Position.Y, free.Position.Z },
        };
    }

    private object ListSceneObjects()
    {
        var scene = RequireScene();
        return new
        {
            sceneName = scene.Name,
            count = scene.Objects.Count,
            objects = scene.Objects.Select(DescribeSceneObject).ToArray(),
        };
    }

    private object CreateSceneObject(JsonElement arguments)
    {
        var name = ReadString(arguments, "name");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException(UiText.Get("对象名称不能为空"));
        var parentId = ReadString(arguments, "parentId");
        var visible = ReadBoolean(arguments, "visible") ?? true;
        return RunOnUi(() =>
        {
            var scene = RequireScene();
            StableId? parent = null;
            if (!string.IsNullOrWhiteSpace(parentId))
            {
                parent = StableId.TryParse(parentId, out var parsed)
                    ? parsed
                    : scene.Objects.FirstOrDefault(item => string.Equals(item.Name, parentId, StringComparison.Ordinal))?.Id;
                if (parent is null) throw new InvalidOperationException(UiText.Format($"找不到父对象：{parentId}"));
            }

            var created = new SceneGraph(scene).Add(name, parent);
            created.Visible = visible;
            MarkSceneDocumentDirty();
            SetStatus(UiText.Format($"已新建对象：{created.Name}"));
            return new { created = DescribeSceneObject(created) };
        });
    }

    private object RenameSceneObject(JsonElement arguments)
    {
        var newName = ReadString(arguments, "newName");
        if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException(UiText.Get("新名称不能为空"));
        return RunOnUi(() =>
        {
            var target = RequireObject(arguments);
            var before = SceneSerializer.CloneObject(target);
            target.Name = newName;
            var after = SceneSerializer.CloneObject(target);
            _voxelHistory.RecordExecuted(new SceneObjectStateCommand(target, before, after,
                () => { MarkSceneDocumentDirty(); _pipeline?.ResetAccumulation(); }));
            MarkSceneDocumentDirty();
            SetStatus(UiText.Format($"已重命名为：{newName}"));
            return new { id = target.Id.ToString(), name = target.Name };
        });
    }

    private object DeleteSceneObject(JsonElement arguments) => RunOnUi(() =>
    {
        var scene = RequireScene();
        var target = RequireObject(arguments);
        var removed = new List<StableId> { target.Id };
        // 子对象随父对象一起删除，避免留下孤儿层级
        for (var index = 0; index < removed.Count; index++)
            foreach (var item in scene.Objects.Where(item => item.ParentId == removed[index]))
                removed.Add(item.Id);
        scene.Objects.RemoveAll(item => removed.Contains(item.Id));
        if (_selectedSceneObjectId is { } selected && removed.Contains(selected)) _selectedSceneObjectId = null;
        MarkSceneDocumentDirty();
        _pipeline?.ResetAccumulation();
        SetStatus(UiText.Format($"已删除 {removed.Count} 个对象：{target.Name}"));
        return new { removed = removed.Select(item => item.ToString()).ToArray() };
    });

    private object SetSceneObjectParent(JsonElement arguments) => RunOnUi(() =>
    {
        var scene = RequireScene();
        var target = RequireObject(arguments);
        var parentId = ReadString(arguments, "parentId");
        StableId? parent = null;
        if (!string.IsNullOrWhiteSpace(parentId) &&
            !string.Equals(parentId, "null", StringComparison.OrdinalIgnoreCase))
        {
            parent = StableId.TryParse(parentId, out var parsed)
                ? parsed
                : scene.Objects.FirstOrDefault(item => string.Equals(item.Name, parentId, StringComparison.Ordinal))?.Id;
            if (parent is null) throw new InvalidOperationException(UiText.Format($"找不到父对象：{parentId}"));
        }

        ReparentObject(target, parent);
        return new { id = target.Id.ToString(), parentId = target.ParentId?.ToString() };
    });

    /// <summary>设置可见性或锁定标记，两者共用同一套撤销记录</summary>
    private object SetSceneObjectFlag(JsonElement arguments, bool visible) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var enabled = (visible ? ReadBoolean(arguments, "visible") : ReadBoolean(arguments, "locked"))
                      ?? throw new ArgumentException(visible ? UiText.Get("缺少 visible") : UiText.Get("缺少 locked"));
        var before = SceneSerializer.CloneObject(target);
        if (visible) target.Visible = enabled; else target.Locked = enabled;
        var after = SceneSerializer.CloneObject(target);
        _voxelHistory.RecordExecuted(new SceneObjectStateCommand(target, before, after,
            () => { MarkSceneDocumentDirty(); _pipeline?.ResetAccumulation(); }));
        MarkSceneDocumentDirty();
        _pipeline?.ResetAccumulation();
        return DescribeSceneObject(target);
    });

    private object SetSceneObjectLayer(JsonElement arguments) => RunOnUi(() =>
    {
        var scene = RequireScene();
        var layer = (int?)ReadNumber(arguments, "layer") ?? throw new ArgumentException(UiText.Get("缺少 layer"));
        if (layer < 0 || layer >= scene.LayerNames.Count)
            throw new ArgumentException(UiText.Format($"图层索引超出范围：{layer}，当前共 {scene.LayerNames.Count} 个图层"));
        var target = RequireObject(arguments);
        var before = SceneSerializer.CloneObject(target);
        target.LayerIndex = layer;
        var after = SceneSerializer.CloneObject(target);
        _voxelHistory.RecordExecuted(new SceneObjectStateCommand(target, before, after,
            () => { MarkSceneDocumentDirty(); _pipeline?.ResetAccumulation(); }));
        MarkSceneDocumentDirty();
        _pipeline?.ResetAccumulation();
        return DescribeSceneObject(target);
    });

    private object SetSceneObjectTransform(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var position = ReadVector(arguments, "position");
        var rotation = ReadVector(arguments, "rotation");
        if (position is null && rotation is null) throw new ArgumentException(UiText.Get("position 与 rotation 至少给一个"));

        // 格模式对象必须同时移动对象体素；只改 Transform 会让模型停在旧坐标
        if (target.Transform.Mode == TransformMode.Grid)
        {
            if (rotation is not null)
                throw new ArgumentException(UiText.Get("网格模式对象的位置与旋转分开设置：位置用 position，旋转用 scene.setModelRotation"));
            ApplyObjectPosition(target, new Double3(position![0], position[1], position[2]));
            return DescribeSceneObject(target);
        }

        if (rotation is not null)
        {
            target.Transform.SetFreeEuler(target.Transform.Free.Position,
                new Double3(rotation[0], rotation[1], rotation[2]));
            MarkSceneDocumentDirty();
        }
        if (position is { } value)
            ApplyObjectPosition(target, new Double3(value[0], value[1], value[2]));
        UpdateTransformMarker(target);
        _pipeline?.ResetAccumulation();
        return DescribeSceneObject(target);
    });

    /// <summary>
    /// 自动化：按浮点角度重新生成体素模型，对象位置保持不变
    /// </summary>
    private object SetSceneModelRotation(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var rotation = ReadVector(arguments, "rotation") ?? throw new ArgumentException(UiText.Get("缺少 rotation（欧拉角 x/y/z，单位度）"));
        var component = target.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel) ??
                        throw new InvalidOperationException(UiText.Get("对象没有体素模型组件，浮点旋转只支持体素模型"));
        if (target.Transform.Mode != TransformMode.Grid)
            throw new InvalidOperationException(UiText.Get("浮点旋转只支持网格模式的对象"));
        var degrees = new System.Numerics.Vector3((float)rotation[0], (float)rotation[1], (float)rotation[2]);
        var pivot = ReadVector(arguments, "pivot");
        ApplyModelRotation(target, component, RotationFromDegrees(degrees), degrees,
            pivot is null
                ? null
                : new System.Numerics.Vector3((float)pivot[0], (float)pivot[1], (float)pivot[2]));
        var data = SceneComponentTypes.ReadVoxelModel(component);
        var position = target.Transform.Grid.Position;
        return new
        {
            id = target.Id.ToString(),
            rotation = new[] { data.RotationX, data.RotationY, data.RotationZ },
            position = new[] { position.X, position.Y, position.Z },
        };
    });

    private object ListLayers()
    {
        var scene = RequireScene();
        return new
        {
            count = scene.LayerNames.Count,
            layers = scene.LayerNames.Select((name, index) => new
            {
                index,
                name,
                visible = scene.IsLayerVisible(index),
                objectCount = scene.Objects.Count(item => item.LayerIndex == index),
            }).ToArray(),
        };
    }

    private object CreateLayer(JsonElement arguments)
    {
        var name = ReadString(arguments, "name");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException(UiText.Get("图层名称不能为空"));
        return RunOnUi(() =>
        {
            var scene = RequireScene();
            var index = scene.AddLayer(name);
            MarkSceneDocumentDirty();
            return new { index, name };
        });
    }

    private object SetLayerVisible(JsonElement arguments) => RunOnUi(() =>
    {
        var scene = RequireScene();
        var layer = (int?)ReadNumber(arguments, "layer") ?? throw new ArgumentException(UiText.Get("缺少 layer"));
        var visible = ReadBoolean(arguments, "visible") ?? throw new ArgumentException(UiText.Get("缺少 visible"));
        if (layer < 0 || layer >= scene.LayerNames.Count)
            throw new ArgumentException(UiText.Format($"图层索引超出范围：{layer}"));
        scene.SetLayerVisible(layer, visible);
        MarkSceneDocumentDirty();
        _pipeline?.ResetAccumulation();
        return new { index = layer, name = scene.LayerNames[layer], visible };
    });

    private object ListCameras()
    {
        var cameras = GetRenderCameraObjects();
        // 没有显式指定渲染相机时，渲染窗口实际用的是场景里的第一台相机
        var active = cameras.FirstOrDefault(item => item.Id == _renderCameraId) ?? cameras.FirstOrDefault();
        return new
        {
            count = cameras.Count,
            activeId = active?.Id.ToString(),
            cameras = cameras.Select(item =>
            {
                var data = SceneComponentTypes.ReadCamera(item.Components.First(SceneComponentTypes.IsCamera));
                var free = item.Transform.Free;
                // 相机朝自身 -Z 方向看，这里取负 Z 才是真实的注视方向
                var forward = NumVector3.Transform(-NumVector3.UnitZ, free.Rotation);
                return new
                {
                    id = item.Id.ToString(),
                    name = item.Name,
                    position = new[] { free.Position.X, free.Position.Y, free.Position.Z },
                    target = new[]
                    {
                        free.Position.X + forward.X,
                        free.Position.Y + forward.Y,
                        free.Position.Z + forward.Z,
                    },
                    fieldOfView = data.FieldOfViewDegrees,
                    nearClip = data.NearClip,
                    farClip = data.FarClip,
                };
            }).ToArray(),
        };
    }

    private object CreateCamera(JsonElement arguments)
    {
        var name = ReadString(arguments, "name");
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException(UiText.Get("相机名称不能为空"));
        var position = ReadVector(arguments, "position") ?? [0D, 8D, 24D];
        var target = ReadVector(arguments, "target");
        return RunOnUi(() =>
        {
            var scene = RequireScene();
            var created = new SceneGraph(scene).Add(name);
            created.Components.Add(SceneComponentTypes.CreateCamera());
            WriteCameraTransform(created,
                new Vector3((float)position[0], (float)position[1], (float)position[2]),
                target is null
                    ? -Vector3.UnitZ
                    : new Vector3((float)(target[0] - position[0]), (float)(target[1] - position[1]), (float)(target[2] - position[2])),
                Vector3.UnitY);
            MarkSceneDocumentDirty();
            SetStatus(UiText.Format($"已新建相机：{created.Name}"));
            return new { id = created.Id.ToString(), name = created.Name };
        });
    }

    private object SetCameraTransform(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var camera = target.Components.FirstOrDefault(SceneComponentTypes.IsCamera)
                     ?? throw new InvalidOperationException(UiText.Format($"对象不是相机：{target.Name}"));
        _ = camera;
        var position = ReadVector(arguments, "position") ?? throw new ArgumentException(UiText.Get("缺少 position"));
        var lookAt = ReadVector(arguments, "target") ?? throw new ArgumentException(UiText.Get("缺少 target"));
        WriteCameraTransform(target,
            new Vector3((float)position[0], (float)position[1], (float)position[2]),
            new Vector3((float)(lookAt[0] - position[0]), (float)(lookAt[1] - position[1]), (float)(lookAt[2] - position[2])),
            Vector3.UnitY);
        MarkSceneDocumentDirty();
        return new { id = target.Id.ToString(), name = target.Name };
    });

    /// <summary>解析投影方式文本，兼容 MagicaVoxel 的 ortho/pers 缩写</summary>
    private static bool IsOrthographic(string text) =>
        string.Equals(text, "orthographic", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(text, "orthogonal", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(text, "ortho", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(text, "orth", StringComparison.OrdinalIgnoreCase) ||
        text == "1";

    private object SetCameraParameters(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var camera = target.Components.FirstOrDefault(SceneComponentTypes.IsCamera)
                     ?? throw new InvalidOperationException(UiText.Format($"对象不是相机：{target.Name}"));
        var data = SceneComponentTypes.ReadCamera(camera);
        var fieldOfView = ReadNumber(arguments, "fieldOfView");
        var nearClip = ReadNumber(arguments, "nearClip");
        var farClip = ReadNumber(arguments, "farClip");
        var projectionText = ReadString(arguments, "projection");
        var orthoHalfHeight = ReadNumber(arguments, "orthoHalfHeight");
        if (fieldOfView is null && nearClip is null && farClip is null &&
            projectionText is null && orthoHalfHeight is null)
            throw new ArgumentException(UiText.Get("fieldOfView、nearClip、farClip、projection、orthoHalfHeight 至少给一个"));
        if (fieldOfView is not null || nearClip is not null || farClip is not null)
        {
            SceneComponentTypes.WriteCamera(camera, new CameraComponentData(
                (float)(fieldOfView ?? data.FieldOfViewDegrees),
                (float)(nearClip ?? data.NearClip),
                (float)(farClip ?? data.FarClip), data.CullingMask));
            MarkSceneDocumentDirty();
        }
        // 投影方式属于渲染窗口设置，与视场角同一层级；相机命令直接写入以便脚本一次调用完成
        if (projectionText is not null)
            _renderSettings.CameraProjection = IsOrthographic(projectionText)
                ? CameraProjectionMode.Orthographic : CameraProjectionMode.Perspective;
        if (orthoHalfHeight is not null)
            _renderSettings.CameraOrthoHalfHeight = (float)Math.Clamp((double)orthoHalfHeight.Value, 0.01, 10_000_000);
        _pipeline?.ResetAccumulation();
        return new
        {
            id = target.Id.ToString(),
            fieldOfView = (float)(fieldOfView ?? data.FieldOfViewDegrees),
            nearClip = (float)(nearClip ?? data.NearClip),
            farClip = (float)(farClip ?? data.FarClip),
            projection = _renderSettings.CameraProjection.ToString().ToLowerInvariant(),
            orthoHalfHeight = _renderSettings.CameraOrthoHalfHeight,
        };
    });

    private object SetActiveCamera(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        if (target.Components.FirstOrDefault(SceneComponentTypes.IsCamera) is null)
            throw new InvalidOperationException(UiText.Format($"对象不是相机：{target.Name}"));
        _renderCameraId = target.Id;
        _renderOrbitAnchor = null;
        _renderCameraInitialFramePending = true;
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
        return new { activeId = target.Id.ToString(), name = target.Name };
    });

    /// <summary>
    /// 诊断：列出对象体素世界、合并世界与场景视图组合世界的包围盒
    /// 用于排查“改了对象位置但画面不动”这类世界不同步问题
    /// </summary>
    /// <returns>各层世界的占用数与包围盒</returns>
    private object DescribeWorldState()
    {
        static object Bounds(VoxelWorld? world)
        {
            if (world is null) return new { exists = false };
            var hasBounds = world.TryGetBounds(out var minimum, out var maximum);
            return new
            {
                exists = true,
                occupied = world.OccupiedVoxelCount,
                version = world.ContentVersion,
                hasBounds,
                minimum = hasBounds ? new[] { (double)minimum.X, minimum.Y, minimum.Z } : null,
                maximum = hasBounds ? new[] { (double)maximum.X, maximum.Y, maximum.Z } : null,
            };
        }

        var objects = (_sceneDocument?.Objects ?? []).Select(item =>
        {
            _objectVoxels.TryGetWorld(item.Id, out var world);
            var transform = item.Transform;
            return new
            {
                id = item.Id.ToString(),
                name = item.Name,
                mode = transform.Mode.ToString(),
                gridPosition = new[] { (double)transform.Grid.Position.X, transform.Grid.Position.Y, transform.Grid.Position.Z },
                voxelOrigin = new[] { (double)transform.VoxelOrigin.X, transform.VoxelOrigin.Y, transform.VoxelOrigin.Z },
                world = Bounds(world),
            };
        }).ToArray();
        return new
        {
            merged = Bounds(_world),
            sceneView = Bounds(GetSceneInspectionWorld(GetRenderWorld(uint.MaxValue, sceneVisibility: true))),
            composedCacheCount = _composedWorlds.Count,
            sceneWorksetSyncCount = _scenePipeline?.SyncCompletedCount ?? 0,
            sceneWorksetCells = _scenePipeline?.SyncTotalCells ?? 0,
            pipelineWorksetCells = _scenePipeline?.DiagnosticWorksetCells ?? 0,
            pipelineWorksetOrigin = _scenePipeline is null ? null : new[]
            {
                (double)_scenePipeline.DiagnosticWorksetOrigin.X,
                _scenePipeline.DiagnosticWorksetOrigin.Y,
                _scenePipeline.DiagnosticWorksetOrigin.Z,
            },
            pipelineFirstCells = _scenePipeline?.DiagnosticFirstCells()
                .Select(point => new[] { (double)point.X, point.Y, point.Z }).ToArray(),
            pipelineUsesBrickPath = _scenePipeline?.DiagnosticUsingBrickPath ?? false,
            pipelineHardwareRayQuery = _scenePipeline?.DiagnosticHardwareShadowsActive ?? false,
            pipelineSourceVersion = _scenePipeline?.DiagnosticWorksetSourceVersion ?? -1,            pipelineDispatchFrames = _scenePipeline?.DiagnosticDispatchFrames ?? 0,
            pipelineConvergedFrames = _scenePipeline?.DiagnosticConvergedFrames ?? 0,
            lastComposeMs = _lastComposeMs,
            sceneWorksetBuildMs = _scenePipeline?.SyncWorksetBuildMs ?? 0,
            sceneBvhBuildMs = _scenePipeline?.SyncBvhBuildMs ?? 0,
            scenePackMs = _scenePipeline?.SyncPackMs ?? 0,
            sceneUploadMs = _scenePipeline?.SyncUploadMs ?? 0,
            sceneEmissiveSyncCpuMs = _scenePipeline?.EmissiveSyncMilliseconds ?? 0,
            hardwareCurrent = _scenePipeline?.DiagnosticHardwareCurrent ?? false,
            hardwareFlag = _scenePipeline?.DiagnosticHardwareFlag ?? -1F,
            accelerationBuiltVersion = _scenePipeline?.DiagnosticAccelerationBuiltVersion ?? -1,
            accelerationSeenVersion = _scenePipeline?.DiagnosticAccelerationSeenVersion ?? -1,
            accelerationCells = _scenePipeline?.DiagnosticAccelerationCells ?? 0,
            accelerationOrigin = _scenePipeline?.DiagnosticAccelerationOrigin is { } origin
                ? new[] { (double)origin.X, origin.Y, origin.Z }
                : null,
            rayBackend = _scenePipeline?.RayBackendStatus ?? UiText.Get("未初始化"),
            rayFallbackReason = _scenePipeline?.RayFallbackReason ?? string.Empty,
            dragPreview = _scenePipeline is { } dragPipeline
                ? new
                {
                    active = dragPipeline.DiagnosticDragPreviewActive,
                    accelerationCurrent = dragPipeline.DiagnosticDragPreviewAccelerationCurrent,
                    cells = dragPipeline.DiagnosticDragPreviewCells,
                    geometryVersion = dragPipeline.DiagnosticDragPreviewGeometryVersion,
                    accelerationVersion = dragPipeline.DiagnosticDragPreviewAccelerationVersion,
                    origin = new[]
                    {
                        (double)dragPipeline.DiagnosticDragPreviewOrigin.X,
                        dragPipeline.DiagnosticDragPreviewOrigin.Y,
                        dragPipeline.DiagnosticDragPreviewOrigin.Z,
                    },
                    rotation = new[]
                    {
                        dragPipeline.DiagnosticDragPreviewRotation.X,
                        dragPipeline.DiagnosticDragPreviewRotation.Y,
                        dragPipeline.DiagnosticDragPreviewRotation.Z,
                        dragPipeline.DiagnosticDragPreviewRotation.W,
                    },
                    pivot = new[]
                    {
                        dragPipeline.DiagnosticDragPreviewPivot.X,
                        dragPipeline.DiagnosticDragPreviewPivot.Y,
                        dragPipeline.DiagnosticDragPreviewPivot.Z,
                    },
                    accelerationAvailable = dragPipeline.DiagnosticDragAccelerationAvailable,
                    accelerationCells = dragPipeline.DiagnosticDragAccelerationCells,
                    accelerationOrigin = new[]
                    {
                        (double)dragPipeline.DiagnosticDragAccelerationOrigin.X,
                        dragPipeline.DiagnosticDragAccelerationOrigin.Y,
                        dragPipeline.DiagnosticDragAccelerationOrigin.Z,
                    },
                    hasTlas = dragPipeline.DiagnosticDragHasTlas,
                    hasBlas = dragPipeline.DiagnosticDragHasBlas,
                    instanceVisible = dragPipeline.DiagnosticDragInstanceVisible,
                    instanceTranslation = new[]
                    {
                        (double)dragPipeline.DiagnosticDragTranslation.X,
                        dragPipeline.DiagnosticDragTranslation.Y,
                        dragPipeline.DiagnosticDragTranslation.Z,
                    },
                    staticOrigin = new[]
                    {
                        (double)dragPipeline.DiagnosticDragStaticOrigin.X,
                        dragPipeline.DiagnosticDragStaticOrigin.Y,
                        dragPipeline.DiagnosticDragStaticOrigin.Z,
                    },
                    shadowOrigin = new[]
                    {
                        (double)dragPipeline.DiagnosticShadowOrigin.X,
                        dragPipeline.DiagnosticShadowOrigin.Y,
                        dragPipeline.DiagnosticShadowOrigin.Z,
                    },
                }
                : null,
            previewWorld = Bounds(_dragInstanceObjectWorld),
            objects,
        };
    }

    /// <summary>
    /// 把视口轨道相机直接放到指定位姿，供脚本取图与画面对比
    /// </summary>
    /// <param name="arguments">position、target 与可选 fieldOfView</param>
    /// <returns>实际生效的机位、注视点与视场角</returns>
    private object SetViewportCamera(JsonElement arguments) => RunOnUi(() =>
    {
        var position = ReadVector(arguments, "position") ?? throw new ArgumentException(UiText.Get("缺少 position"));
        var lookAt = ReadVector(arguments, "target") ?? throw new ArgumentException(UiText.Get("缺少 target"));
        var eye = new System.Numerics.Vector3((float)position[0], (float)position[1], (float)position[2]);
        var target = new System.Numerics.Vector3((float)lookAt[0], (float)lookAt[1], (float)lookAt[2]);
        var delta = eye - target;
        var distance = MathF.Max(delta.Length(), 0.01F);
        var direction = delta / distance;
        _sceneOrbitPitch = Math.Clamp(MathF.Asin(Math.Clamp(direction.Y, -1F, 1F)), -1.35F, 1.35F);
        _sceneOrbitYaw = MathF.Atan2(direction.X, direction.Z);
        _sceneCameraDistance = ClampSceneDistance(distance);
        _scenePan = new System.Numerics.Vector2(target.X, target.Z);
        _sceneFreeMoveHeight = target.Y;
        if (ReadNumber(arguments, "fieldOfView") is { } fieldOfView)
            _sceneFieldOfView = Math.Clamp((float)fieldOfView, 20F, 120F);
        _renderOrbitAnchor = null;
        _accumulationSignature = string.Empty;
        _pipeline?.ResetAccumulation();
        return new
        {
            position = new[] { eye.X, eye.Y, eye.Z },
            target = new[] { target.X, target.Y, target.Z },
            fieldOfView = _sceneFieldOfView,
        };
    });

    private object ListTimelineAssets() => RunOnUi(() =>
    {
        var project = RequireProject();
        var assets = Directory.Exists(project.AssetsPath)
            ? Directory.GetFiles(project.AssetsPath, "*.mvtimeline.json", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(project.AssetsPath, path).Replace('\\', '/')).OrderBy(path => path).ToArray()
            : Array.Empty<string>();
        return new { count = assets.Length, assets };
    });

    private object GetTimelineAsset(JsonElement arguments) => RunOnUi(() =>
    {
        RequireTimelineArguments(arguments, "path");
        var path = ResolveTimelinePath(ReadString(arguments, "path")!);
        if (!File.Exists(path)) throw new FileNotFoundException(UiText.Get("未找到时间轴资产"), path);
        var timeline = JsonSerializer.Deserialize<TimelineAsset>(File.ReadAllText(path), TimelineAutomationJson) ?? new TimelineAsset();
        timeline.Normalize();
        return new { path = Path.GetRelativePath(RequireProject().AssetsPath, path).Replace('\\', '/'), timeline };
    });

    private object CreateTimelineAsset(JsonElement arguments) => RunOnUi(() =>
    {
        RequireTimelineArguments(arguments, "path", "name");
        var path = ResolveTimelinePath(ReadString(arguments, "path")!);
        if (File.Exists(path)) throw new InvalidOperationException(UiText.Get("时间轴资产已存在，不允许覆盖"));
        var timeline = new TimelineAsset { Name = ReadString(arguments, "name") ?? Path.GetFileNameWithoutExtension(path) };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(timeline, new JsonSerializerOptions { WriteIndented = true }));
        AssetMetaStore.EnsureMeta(path);
        SetStatus(UiText.Format($"已新建时间轴：{timeline.Name}"));
        return new { path = Path.GetRelativePath(RequireProject().AssetsPath, path).Replace('\\', '/'), timeline };
    });

    private static void RequireTimelineArguments(JsonElement arguments, params string[] allowed)
    {
        if (arguments.ValueKind != JsonValueKind.Object) throw new ArgumentException(UiText.Get("参数必须是对象"));
        foreach (var property in arguments.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal)) throw new ArgumentException(UiText.Format($"不支持的时间轴参数：{property.Name}"));
    }

    private string ResolveTimelinePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) throw new ArgumentException("Provide path relative to Assets, e.g. Timelines/Walk.mvtimeline.json");
        var project = RequireProject();
        if (!relativePath.EndsWith(".mvtimeline.json", StringComparison.OrdinalIgnoreCase)) relativePath += ".mvtimeline.json";
        var fullPath = Path.GetFullPath(Path.Combine(project.AssetsPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var root = Path.GetFullPath(project.AssetsPath) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException(UiText.Get("时间轴路径必须位于Assets目录内"));
        return fullPath;
    }

    private object ListMaterials()
    {
        var project = RequireProject();
        var materials = MaterialAsset.LoadFromProject(project);
        return new
        {
            count = materials.Count,
            materials = materials.OrderBy(item => item.SourcePath, StringComparer.OrdinalIgnoreCase).Select(DescribeMaterial).ToArray(),
        };
    }

    private object DescribeMaterial(MaterialAsset material) => new
    {
        name = material.Name,
        path = Path.GetRelativePath(RequireProject().AssetsPath, material.SourcePath).Replace('\\', '/'),
        roughness = material.Roughness,
        metallic = material.Metallic,
        emissive = material.EmissiveScale,
        opacity = material.Opacity,
        volumeScattering = material.VolumeScattering,
        hazeDensity = material.HazeDensity,
        scatteringColor = material.ScatteringColor is { } scatteringColor ? new int[] { scatteringColor.R, scatteringColor.G, scatteringColor.B } : null,
        absorptionStep = material.AbsorptionStep,
        absorptionColor = material.AbsorptionColor is { } color ? new int[] { color.R, color.G, color.B } : null,
        ior = material.Ior,
        specular = material.Specular,
    };

    private object GetMaterial(JsonElement arguments) => RunOnUi(() =>
    {
        var path = RequireMaterialPath(arguments);
        return File.Exists(path)
            ? new { material = DescribeMaterial(MaterialAsset.Load(path)), exists = true }
            : (object)new { path = MaterialRelativePath(path), exists = false };
    });

    private object CreateMaterial(JsonElement arguments) => RunOnUi(() =>
    {
        //仅允许资产标识和名称，不能通过创建接口注入材质参数
        RequireMaterialArguments(arguments, "path", "name");
        if (ReadString(arguments, "path")?.Replace('\\', '/').StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) == true)
            throw new ArgumentException("Use an Assets-relative path such as Materials/Glow.material, without the Assets/ prefix.");
        var path = RequireMaterialPath(arguments);
        if (File.Exists(path)) throw new InvalidOperationException(UiText.Get("材质资产已存在，请用 material.set 修改参数"));
        var name = ReadString(arguments, "name");
        var material = MaterialAsset.CreateDefault(string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name);
        SaveAutomationMaterial(path, material);
        SetStatus(UiText.Format($"已新建材质：{material.Name}"));
        return DescribeMaterial(material);
    });

    private void SaveAutomationMaterial(string path, MaterialAsset material) => CommitClipCommand(() =>
    {
        material.Save(path);
        if (string.Equals(_editingMaterialPath, path, StringComparison.OrdinalIgnoreCase))
            _editingMaterial = material;
        ReloadMaterialTable();
        _pipeline?.ResetAccumulation();
    });

    private object SetMaterial(JsonElement arguments) => RunOnUi(() =>
    {
        var path = RequireMaterialPath(arguments);
        var material = MaterialAsset.Load(path);
        var before = SettingsStore.Snapshot(material);
        if (string.Equals(_editingMaterialPath, path, StringComparison.OrdinalIgnoreCase) &&
            _editingMaterial is not null && SettingsStore.Snapshot(_editingMaterial) != before)
            throw new InvalidOperationException(UiText.Get("检查器中的材质与磁盘不一致，请先保存或重新读取"));

        // 全部参数在独立副本上验证，失败不写文件、不改检查器。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            var key = property.Name;
            if (!seen.Add(key)) throw new ArgumentException(UiText.Format($"重复参数：{key}"));
            var value = property.Value;
            float? Number(float min, float max)
            {
                if (value.ValueKind == JsonValueKind.Null) return null;
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetSingle(out var number) ||
                    !float.IsFinite(number) || number < min || number > max)
                    throw new ArgumentException(UiText.Format($"{key} 必须为 {min} 到 {max} 的数值或 null"));
                return number;
            }
            Rgba32? Color()
            {
                if (value.ValueKind == JsonValueKind.Null) return null;
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3 ||
                    value.EnumerateArray().Any(channel => channel.ValueKind != JsonValueKind.Number || !channel.TryGetByte(out _)))
                    throw new ArgumentException(UiText.Format($"{key} 必须为 RGB 数组，每通道为 0 到 255 的整数，或传 null"));
                return new Rgba32(value[0].GetByte(), value[1].GetByte(), value[2].GetByte());
            }
            switch (key)
            {
                case "path" or "commandId": break;
                case "name":
                    var name = ReadString(arguments, key);
                    if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
                        throw new ArgumentException(UiText.Get("材质名称不能为空或包含控制字符"));
                    material.Name = name;
                    break;
                case "roughness": material.Roughness = Number(.01F, 1); break;
                case "metallic": material.Metallic = Number(0, 1); break;
                case "emissive": material.EmissiveScale = Number(0, 32); break;
                case "opacity": material.Opacity = Number(0, 1); break;
                case "volumeScattering": material.VolumeScattering = Number(0, 1); break;
                case "hazeDensity": material.HazeDensity = Number(0, 8); break;
                case "scatteringColor": material.ScatteringColor = Color(); break;
                case "absorptionStep": material.AbsorptionStep = Number(0, 8); break;
                case "absorptionColor": material.AbsorptionColor = Color(); break;
                case "ior": material.Ior = Number(1, 2.5F); break;
                case "specular": material.Specular = Number(0, 1); break;
                default: throw new ArgumentException(UiText.Format($"不支持的材质参数：{key}"));
            }
        }
        if (!seen.Any(key => key is not ("path" or "commandId")))
            throw new ArgumentException(UiText.Get("请提供至少一个要修改的材质参数"));
        var changed = SettingsStore.Snapshot(material) != before;
        if (changed) SaveAutomationMaterial(path, material);
        return new { changed, material = DescribeMaterial(material) };
    });

    private object RemoveMaterial(JsonElement arguments) => RunOnUi(() =>
    {
        var path = RequireMaterialPath(arguments);
        var exists = File.Exists(path);
        if (exists) CommitClipCommand(() =>
        {
            // 只删除资产文件，组件引用保留以便查询和重新绑定。
            FileEditHistory.Delete(path);
            ReloadMaterialTable();
            _pipeline?.ResetAccumulation();
        });
        return new { path = MaterialRelativePath(path), removed = exists, referencesPreserved = true };
    });

    private object GetMaterialReferences(JsonElement arguments) => RunOnUi(() =>
    {
        var path = RequireMaterialPath(arguments);
        var relative = MaterialRelativePath(path);
        var references = RequireScene().Objects.SelectMany(item => item.Components
            .Where(SceneComponentTypes.IsVoxelModel)
            .SelectMany(component => SceneComponentTypes.ReadVoxelModel(component).MaterialSlots ?? [])
            .Where(binding => string.Equals(binding.MaterialAsset.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase))
            .Select(binding => new { objectId = item.Id.ToString(), name = item.Name, localSlot = binding.Slot })).ToArray();
        return new { path = relative, exists = File.Exists(path), scope = "currentScene", count = references.Length, references };
    });

    private object GetModelMaterials(JsonElement arguments) => RunOnUi(() =>
    {
        RejectLegacyMaterialSlot(arguments);
        var (target, component) = RequireMaterialModel(arguments);
        var bindings = SceneComponentTypes.ReadVoxelModel(component).MaterialSlots ?? [];
        var materials = MaterialAsset.LoadFromProject(RequireProject())
            .Select(material => MaterialRelativePath(material.SourcePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new
        {
            objectId = target.Id.ToString(), defaultLocalSlot = 0,
            bindings = bindings.Select(binding => new
            {
                localSlot = binding.Slot, path = binding.MaterialAsset,
                exists = materials.Contains(binding.MaterialAsset.Replace('\\', '/')),
            }).ToArray(),
        };
    });

    private object BindModelMaterial(JsonElement arguments) => RunOnUi(() =>
    {
        RequireMaterialArguments(arguments, "objectId", "localSlot", "path");
        var (target, component) = RequireMaterialModel(arguments);
        if (!arguments.TryGetProperty("localSlot", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var slot) || slot <= 0 || slot >= MaterialAsset.TableSlots)
            throw new ArgumentException(UiText.Get("localSlot必须为1至65535的整数；槽0始终使用默认材质，不能绑定资产"));
        var path = RequireMaterialPath(arguments);
        if (!File.Exists(path)) throw new FileNotFoundException(UiText.Get("材质资产不存在，请先用material.create创建"), path);
        _ = MaterialAsset.Load(path);
        var data = SceneComponentTypes.ReadVoxelModel(component);
        var bindings = (data.MaterialSlots ?? []).ToDictionary(item => item.Slot);
        var previousPath = bindings.TryGetValue(slot, out var previous) ? previous.MaterialAsset : null;
        var relative = MaterialRelativePath(path);
        bindings[slot] = new MaterialSlotBinding(slot, relative);
        //只更新组件引用，体素存储及其本地槽位编号保持不变
        SaveModelMaterialBindings(target, component, data, bindings);
        return new { objectId = target.Id.ToString(), localSlot = slot, path = relative, previousPath };
    });

    private (SceneObject Target, ComponentRecord Component) RequireMaterialModel(JsonElement arguments)
    {
        var objectId = ReadString(arguments, "objectId");
        if (!StableId.TryParse(objectId ?? string.Empty, out var id))
            throw new ArgumentException(UiText.Get("需要有效的objectId；请先用scene.list查询对象标识，不能仅提供slot"));
        var target = RequireScene().Objects.FirstOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException(UiText.Format($"找不到对象：{objectId}"));
        var components = target.Components.Where(SceneComponentTypes.IsVoxelModel).ToArray();
        if (components.Length != 1) throw new InvalidOperationException(UiText.Get("对象必须恰好包含一个体素模型组件，否则objectId无法唯一确定绑定目标"));
        return (target, components[0]);
    }

    private string RequireMaterialPath(JsonElement arguments)
    {
        RejectLegacyMaterialSlot(arguments);
        var path = ReadString(arguments, "path");
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path))
            throw new ArgumentException(UiText.Get("需要相对项目Assets目录的材质path，不支持全局slot或绝对路径"));
        var root = Path.GetFullPath(RequireProject().AssetsPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(root, path));
        if (!fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(fullPath), ".material", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(UiText.Get("path必须指向项目Assets目录内的.material资产"));
        return fullPath;
    }

    private string MaterialRelativePath(string path) =>
        Path.GetRelativePath(RequireProject().AssetsPath, path).Replace('\\', '/');

    private static void RejectLegacyMaterialSlot(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) throw new ArgumentException(UiText.Get("材质命令参数必须是对象"));
        if (arguments.TryGetProperty("slot", out _))
            throw new ArgumentException(UiText.Get("不再支持全局slot；资产请用material.get/create/remove(path)，组件绑定请用model.materials.bind(objectId,localSlot,path)"));
    }

    private static void RequireMaterialArguments(JsonElement arguments, params string[] allowed)
    {
        RejectLegacyMaterialSlot(arguments);
        foreach (var property in arguments.EnumerateObject())
            if (property.Name != "commandId" && !allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new ArgumentException(UiText.Format($"不支持参数：{property.Name}，材质参数请用 material.set 修改"));
    }

    // 先验证完整请求，再更新项目或会话临时设置。缺省与传入无效值需要区分。
    private static bool? RenderFlag(JsonElement args, string name) =>
        !args.TryGetProperty(name, out _) ? null : ReadBoolean(args, name) ?? throw new ArgumentException($"{name}: boolean");

    private static int? RenderInteger(JsonElement args, string name, int min, int max)
    {
        if (!args.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n) || n < min || n > max)
            throw new ArgumentException($"{name}: {min}–{max}");
        return n;
    }

    private static float? RenderRatio(JsonElement args, string name, double min = 0, double max = 1)
    {
        if (!args.TryGetProperty(name, out _)) return null;
        if (ReadNumber(args, name) is not { } n || !double.IsFinite(n) || n < min || n > max)
            throw new ArgumentException($"{name}: {min}–{max}");
        return (float)n;
    }

    private static OidnBackend? ReadOidnBackend(JsonElement args)
    {
        if (!args.TryGetProperty("backend", out _)) return null;
        return ReadString(args, "backend")?.ToLowerInvariant() switch
        {
            "auto" => OidnBackend.Auto,
            "cpu" => OidnBackend.Cpu,
            "cuda" => OidnBackend.Cuda,
            "hip" => OidnBackend.Hip,
            "sycl" => OidnBackend.Sycl,
            _ => throw new ArgumentException("backend: Auto / Cpu / Cuda / Hip / Sycl")
        };
    }

    private object ControlDenoising(JsonElement args) => RunOnUi(() =>
    {
        RequireProject();
        var target = args.TryGetProperty("target", out _) ? ReadString(args, "target") : "preview";
        if (target is not ("preview" or "export")) throw new ArgumentException("target: preview / export");
        var preview = target == "preview";
        if (preview)
            RequireAutomationArguments(args, "render.denoise", "commandId", "target", "pathTracing", "maxSamples",
                "oidn", "denoise", "strength", "blend", "backend", "trigger", "startSamples", "interval", "view", "split", "now");
        else
            RequireAutomationArguments(args, "render.denoise", "commandId", "target", "pathTracing", "maxSamples",
                "oidn", "denoise", "strength", "blend", "backend", "videoOidn", "videoTemporal", "historyWeight");
        var render = preview ? _renderSettings : _projectSettings.ExportRenderSettings;
        var backend = ReadOidnBackend(args);
        var videoOidn = RenderFlag(args, "videoOidn");
        var videoTemporal = RenderFlag(args, "videoTemporal");
        var historyWeight = RenderRatio(args, "historyWeight", 0, .9);
        var pathTracing = RenderFlag(args, "pathTracing");
        var samples = RenderInteger(args, "maxSamples", 16, 16384);
        var oidn = RenderFlag(args, "oidn");
        var denoise = RenderFlag(args, "denoise");
        var strength = RenderRatio(args, "strength");
        var blend = RenderRatio(args, "blend");
        OidnTrigger? trigger = args.TryGetProperty("trigger", out _) ? ReadString(args, "trigger")?.ToLowerInvariant() switch
        {
            "final" => OidnTrigger.Final,
            "progressive" => OidnTrigger.Progressive,
            "manual" => OidnTrigger.Manual,
            _ => throw new ArgumentException("trigger: Final / Progressive / Manual")
        } : null;
        var startSamples = RenderInteger(args, "startSamples", 1, 16384);
        var interval = RenderInteger(args, "interval", 1, 16384);
        var view = ReadString(args, "view");
        if (args.TryGetProperty("view", out _) && view is not ("result" or "original" or "split"))
            throw new ArgumentException("view: result / original / split");
        var split = RenderRatio(args, "split", .02, .98);
        var now = RenderFlag(args, "now") ?? false;
        if (now && (!(pathTracing ?? render.PathTracingEnabled) || !(oidn ?? render.PathOidn)))
            throw new ArgumentException("now: pathTracing=true + oidn=true");

        if (pathTracing.HasValue || samples.HasValue || oidn.HasValue || denoise.HasValue ||
            strength.HasValue || blend.HasValue || trigger.HasValue || startSamples.HasValue || interval.HasValue ||
            backend.HasValue || videoOidn.HasValue || videoTemporal.HasValue || historyWeight.HasValue)
        {
            render.PathTracingEnabled = pathTracing ?? render.PathTracingEnabled;
            render.PathMaxAccumulatedSamples = samples ?? render.PathMaxAccumulatedSamples;
            render.PathOidn = oidn ?? render.PathOidn;
            render.PathDenoising = denoise ?? render.PathDenoising;
            render.PathDenoiseStrength = strength ?? render.PathDenoiseStrength;
            render.OidnBlend = blend ?? render.OidnBlend;
            render.OidnBackend = backend ?? render.OidnBackend;
            render.VideoOidn = videoOidn ?? render.VideoOidn;
            render.VideoTemporal = videoTemporal ?? render.VideoTemporal;
            render.VideoHistoryWeight = historyWeight ?? render.VideoHistoryWeight;
            render.OidnTrigger = trigger ?? render.OidnTrigger;
            render.OidnStartSamples = startSamples ?? render.OidnStartSamples;
            render.OidnInterval = interval ?? render.OidnInterval;
            if (preview) SyncSettingsToggles();
            else ResetDialogRenderSettings();
            SaveProjectSettings(propagateErrors: true);
        }
        if (view is not null) _oidnView = view;
        if (split.HasValue) _oidnSplit = split.Value;
        if (now) RequestPreviewDenoise();
        return new
        {
            target, pathTracing = render.PathTracingEnabled, maxSamples = render.PathMaxAccumulatedSamples,
            oidn = render.PathOidn, denoise = render.PathDenoising, strength = render.PathDenoiseStrength, blend = render.OidnBlend,
            backend = render.OidnBackend.ToString(),
            videoOidn = preview ? (bool?)null : render.VideoOidn,
            videoTemporal = preview ? (bool?)null : render.VideoTemporal,
            historyWeight = preview ? (float?)null : render.VideoHistoryWeight,
            trigger = preview ? render.OidnTrigger.ToString() : null,
            startSamples = preview ? render.OidnStartSamples : (int?)null,
            interval = preview ? render.OidnInterval : (int?)null,
            view = preview ? _oidnView : null, split = preview ? _oidnSplit : (float?)null,
            preview = preview ? DescribeOidnPreview() : null
        };
    });

    private object ControlImageExportDialog(JsonElement args) => RunOnUi(() =>
    {
        RequireProject();
        RequireScene();
        RequireAutomationArguments(args, "render.exportDialog", "commandId", "format", "oidn", "pathTracing",
            "denoise", "samples", "width", "height", "visible", "submit", "reset", "blend", "strength", "backend");
        var settings = _projectSettings ?? throw new InvalidOperationException(UiText.Get("请先打开项目"));
        var format = ReadString(args, "format");
        var submit = RenderFlag(args, "submit") ?? false;
        if ((args.TryGetProperty("format", out _) && format is not ("png" or "exr")) ||
            (submit && (format ?? settings.ExportDialogFormat) is not ("png" or "exr")))
            throw new ArgumentException("format: png / exr");
        var width = RenderInteger(args, "width", 16, 8192);
        var height = RenderInteger(args, "height", 16, 8192);
        if (width.HasValue != height.HasValue) throw new ArgumentException("width + height");
        var samples = RenderInteger(args, "samples", 16, 16384);
        var visible = RenderFlag(args, "visible");
        var oidn = RenderFlag(args, "oidn");
        var pathTracing = RenderFlag(args, "pathTracing");
        var denoise = RenderFlag(args, "denoise");
        var blend = RenderRatio(args, "blend");
        var strength = RenderRatio(args, "strength");
        var backend = ReadOidnBackend(args);
        if (RenderFlag(args, "reset") == true) ResetDialogRenderSettings();
        var render = GetDialogRenderSettings(oidn.HasValue || samples.HasValue || pathTracing.HasValue ||
            denoise.HasValue || blend.HasValue || strength.HasValue || backend.HasValue);
        if (backend.HasValue) render.OidnBackend = backend.Value;
        if (strength.HasValue) render.PathDenoiseStrength = strength.Value;
        if (blend.HasValue) render.OidnBlend = blend.Value;
        if (format is not null) settings.ExportDialogFormat = format;
        if (width.HasValue && height.HasValue)
        {
            settings.ExportDialogCustomSize = true;
            settings.ExportDialogWidth = width.Value;
            settings.ExportDialogHeight = height.Value;
        }
        if (samples.HasValue) render.PathMaxAccumulatedSamples = samples.Value;
        if (pathTracing.HasValue) render.PathTracingEnabled = pathTracing.Value;
        if (denoise.HasValue) render.PathDenoising = denoise.Value;
        if (oidn.HasValue) render.PathOidn = oidn.Value;
        if (visible.HasValue) _showExportDialog = visible.Value;
        string? path = null;
        if (submit)
        {
            int waiting = _exportQueue.Count;
            SubmitDialogImage();
            if (_exportQueue.Count <= waiting) throw new InvalidOperationException(_statusText);
            path = _exportQueue.Last().Path;
            _showExportDialog = false;
        }
        var (size, scale) = ResolveExportCanvas();
        return new
        {
            format = settings.ExportDialogFormat, oidn = render.PathOidn, blend = render.OidnBlend,
            backend = render.OidnBackend.ToString(), lastExportBackend = _lastExportBackend, lastExportFallback = _lastExportFallback,
            overrides = HasDialogRenderOverrides, strength = render.PathDenoiseStrength,
            pathTracing = render.PathTracingEnabled, denoise = render.PathDenoising,
            samples = render.PathMaxAccumulatedSamples, visible = _showExportDialog,
            width = Math.Max(16, (int)(size.X * scale)), height = Math.Max(16, (int)(size.Y * scale)),
            path, activePath = _activeExport?.Path, queued = _exportQueue.Count,
            paused = _exportQueueStatus.Paused, status = _statusText
        };
    });

    private object DescribeRenderSettings() => DescribeRenderSettings(_renderSettings);

    /// <summary>
    /// 输出实际参与渲染的设置：项目配置与场景环境合并后的结果
    /// </summary>
    private object DescribeEffectiveRenderSettings() => RunOnUi(() =>
        DescribeRenderSettings(ResolveRenderSettings(GetActiveRenderCameraObject())));

    private object DescribeRenderSettings(RenderSettings settings)
    {
        return new
        {
            pathTracing = settings.PathTracingEnabled,
            hardwareRayTracing = settings.HardwareRayTracingAuto
                ? (_vulkan?.SupportsHardwareRayQuery == true)
                : settings.UseHardwareRayTracing,
            hardwareRayTracingAuto = settings.HardwareRayTracingAuto,
            hardwareRayTracingAvailable = _vulkan?.SupportsHardwareRayQuery == true,
            hardwareRayTracingActive = _pipeline?.HardwareShadowsActive ?? false,
            sunShadowMethod = settings.SunShadowMethod.ToString(),
            backend = settings.Backend.ToString(),
            maxSamples = settings.PathMaxAccumulatedSamples,
            maxBounces = settings.MaxBounces,
            resolutionScale = settings.ResolutionScale,
            exposure = settings.Exposure,
            gamma = settings.Gamma,
            saturation = settings.Saturation,
            brightness = settings.Brightness,
            contrast = settings.ColorContrast,
            tone = settings.Tone.ToString(),
            sunEnabled = settings.SunEnabled,
            sunAzimuth = settings.SunAzimuthDegrees,
            sunElevation = settings.SunElevationDegrees,
            sunIntensity = settings.SunIntensity,
            cameraProjection = settings.CameraProjection.ToString().ToLowerInvariant(),
            orthoHalfHeight = settings.CameraOrthoHalfHeight,
            backdrop = JsonSerializer.SerializeToElement(settings.Backdrop, EnvironmentJsonOptions),
            groundDetail = JsonSerializer.SerializeToElement(settings.GroundDetail, EnvironmentJsonOptions),
            dayNight = JsonSerializer.SerializeToElement(settings.DayNight, EnvironmentJsonOptions),
            volumetricClouds = JsonSerializer.SerializeToElement(settings.VolumetricClouds, EnvironmentJsonOptions),
            proceduralTerrain = JsonSerializer.SerializeToElement(settings.ProceduralTerrain, EnvironmentJsonOptions),
            oceanSimulation = JsonSerializer.SerializeToElement(settings.OceanSimulation, EnvironmentJsonOptions),
            weatherInteraction = JsonSerializer.SerializeToElement(settings.WeatherInteraction, EnvironmentJsonOptions),
            regions = JsonSerializer.SerializeToElement(settings.Regions, EnvironmentJsonOptions),
            skyAmbient = settings.SkyAmbient,
            skyTop = settings.SkyTop,
            skyHorizon = settings.SkyHorizon,
            sceneBackgroundColor = settings.SceneBackgroundColor,
            ambientOcclusion = settings.AmbientOcclusionEnabled,
            aoStrength = settings.AoStrength,
            fogDensity = settings.FogDensity,
            fogHeight = settings.FogHeight,
            fogHeightFalloff = settings.FogHeightFalloff,
            fogAnisotropy = settings.FogAnisotropy,
            fogSunScatterStrength = settings.FogSunScatterStrength,
            fogSunScatterColor = settings.FogSunScatterColor,
            fogAlbedo = settings.FogAlbedo,
            fogInscatterStrength = settings.FogInscatterStrength,
            fogSkyFogStrength = settings.FogSkyFogStrength,
            fogVolumetricSteps = settings.FogVolumetricSteps,
            fogViewDistance = settings.FogViewDistance,
            fogNoiseStrength = settings.FogNoiseStrength,
            fogNoiseScale = settings.FogNoiseScale,
            fogNoiseSpeed = settings.FogNoiseSpeed,
             fogStart = settings.FogStart,
             fogSkyBlend = settings.FogSkyBlend,
             fogMaxOpacity = settings.FogMaxOpacity,
             showWater = settings.ShowWater,
             voxelWater = settings.VoxelWater,
             waterShape = settings.WaterArea.Shape,
             waterRadius = settings.WaterArea.Radius,
             waterCenterX = settings.WaterArea.CenterX,
             waterCenterZ = settings.WaterArea.CenterZ,
             groundShape = settings.GroundArea.Shape,
             groundRadius = settings.GroundArea.Radius,
             groundCenterX = settings.GroundArea.CenterX,
             groundCenterZ = settings.GroundArea.CenterZ,
             fogShape = settings.FogArea.Shape,
             fogRadius = settings.FogArea.Radius,
             fogCenterX = settings.FogArea.CenterX,
             fogCenterZ = settings.FogArea.CenterZ,
             precipitationShape = settings.PrecipitationArea.Shape,
             precipitationRadius = settings.PrecipitationArea.Radius,
             precipitationCenterX = settings.PrecipitationArea.CenterX,
             precipitationCenterZ = settings.PrecipitationArea.CenterZ,
             precipitationExclusions = JsonSerializer.SerializeToElement(settings.PrecipitationExclusions, EnvironmentJsonOptions),
             waterSeed = settings.WaterSeed,
             waterWarp = settings.WaterWarp,
             waterSpread = settings.WaterSpread,
             waterPatchScale = settings.WaterPatchScale,
             waterVariation = settings.WaterVariation,
             fogSeed = settings.FogSeed,
             fogStretch = settings.FogStretch,
             precipitationVariation = settings.PrecipitationVariation,
             precipitationScale = settings.PrecipitationScale,
             waterBlockSize = settings.WaterBlockSize,
             waterBlockLayers = settings.WaterBlockLayers,
             waterBlockFoam = settings.WaterBlockFoam,
             waterShoreFoam = settings.WaterShoreFoam,
             waterShoreWidth = settings.WaterShoreWidth,
             waterSplashHeight = settings.WaterSplashHeight,
             waterBlockFps = settings.WaterBlockFps,
             waterBlockSync = settings.WaterBlockSync,
             waterScenePreview = settings.WaterScenePreview,
             waterHeight = settings.WaterHeight,
             waterColor = settings.WaterColor,
             waterWaveSize = settings.WaterWaveSize,
             waterWaveLength = settings.WaterWaveLength,
             waterRoughness = settings.WaterRoughness,
             waterAnimationEnabled = settings.WaterAnimationEnabled,
             waterAnimationSpeed = settings.WaterAnimationSpeed,
             waterFlowX = settings.WaterFlowDirection.X,
             waterFlowZ = settings.WaterFlowDirection.Y,
             waterDetailStrength = settings.WaterDetailStrength,
             waterSpecularStrength = settings.WaterSpecularStrength,
             weatherWindStrength = settings.WeatherWindStrength,
             weatherWindDirection = settings.WeatherWindDirection,
             weatherRain = settings.WeatherRainIntensity,
             weatherSnow = settings.WeatherSnowIntensity,
             weatherStorm = settings.WeatherStormIntensity,
             weatherHeatHaze = settings.WeatherHeatHaze,
             weatherLightning = settings.WeatherLightningFrequency,
             weatherSeed = settings.WeatherSeed,
             weatherViewDistance = settings.WeatherViewDistance,
            showGround = settings.ShowGround,
            transmissiveAbsorption = settings.TransmissiveAbsorption,
            thinGlassApproximation = settings.ThinGlassApproximation,
            thinGlassMaxThickness = settings.ThinGlassMaxThickness,
            glassSceneReflection = settings.GlassSceneReflection,
            glassGlintIntensity = settings.GlassGlintIntensity,
            glassTransmissionShadow = settings.GlassTransmissionShadow,
            glassTransmissionShadowStrength = settings.GlassTransmissionShadowStrength,
            glassReflectionBounces = settings.GlassReflectionBounces,
            glassReflectionEmissive = settings.GlassReflectionEmissive,
            glassReflectionAmbient = settings.GlassReflectionAmbient,
            glassReflectionOcclusion = settings.GlassReflectionOcclusion,
            navigationSamplingRelief = settings.NavigationSamplingRelief,
            emissiveIntensity = settings.EmissiveIntensity,
            emissiveVoxels = settings.EmissiveVoxels,
            softFillEnabled = settings.SoftFillEnabled,
            softFillIntensity = settings.SoftFillIntensity,
            softFillSize = settings.SoftFillSize,
            softFillDistance = settings.SoftFillDistance,
            adaptiveSampling = settings.PathAdaptiveSampling,
            denoise = settings.PathDenoising,
            strength = settings.PathDenoiseStrength,
            oidn = settings.PathOidn,
            oidnBackend = settings.OidnBackend.ToString(),
            blend = settings.OidnBlend,
            trigger = settings.OidnTrigger.ToString(),
            startSamples = settings.OidnStartSamples,
            interval = settings.OidnInterval,
        };
    }

    private static List<PrecipitationExclusion>? ReadPrecipitationExclusions(JsonElement arguments)
    {
        const string key = "precipitationExclusions";
        if (!arguments.TryGetProperty(key, out var array)) return null;
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > PrecipitationExclusion.MaxCount)
            throw new ArgumentException($"{key}: object[0–{PrecipitationExclusion.MaxCount}]");

        var boxes = new List<PrecipitationExclusion>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            var path = $"{key}[{boxes.Count}]";
            RequireAutomationArguments(item, path, "enabled", "centerX", "centerY", "centerZ", "halfX", "halfY", "halfZ");
            float Required(string name, double min, double max) =>
                ReadNumber(item, name) is { } n && n >= min && n <= max
                    ? (float)n : throw new ArgumentException($"{path}.{name}: {min}–{max}");
            boxes.Add(new PrecipitationExclusion
            {
                Enabled = RenderFlag(item, "enabled") ?? true,
                CenterX = Required("centerX", -10_000_000, 10_000_000),
                CenterY = Required("centerY", -10_000_000, 10_000_000),
                CenterZ = Required("centerZ", -10_000_000, 10_000_000),
                HalfX = Required("halfX", 0.01, 1_000_000),
                HalfY = Required("halfY", 0.01, 1_000_000),
                HalfZ = Required("halfZ", 0.01, 1_000_000)
            });
        }
        return boxes;
    }

    private object ApplyRenderSettings(JsonElement arguments) => RunOnUi(() =>
    {
        var exclusions = ReadPrecipitationExclusions(arguments);
        var settings = _renderSettings;
        T PatchEnvironment<T>(string key, T current) where T : struct
        {
            if (!arguments.TryGetProperty(key, out var patch)) return current;
            if (patch.ValueKind != JsonValueKind.Object) throw new ArgumentException(key);
            var fields = JsonSerializer.SerializeToElement(current, EnvironmentJsonOptions);
            return MergeComponentFields(fields, patch).Deserialize<T>(EnvironmentJsonOptions);
        }
        var backdrop = PatchEnvironment("backdrop", settings.Backdrop);
        var groundDetail = PatchEnvironment("groundDetail", settings.GroundDetail);
        var dayNight = PatchEnvironment("dayNight", settings.DayNight);
        var volumetricClouds = PatchEnvironment("volumetricClouds", settings.VolumetricClouds);
        var proceduralTerrain = PatchEnvironment("proceduralTerrain", settings.ProceduralTerrain);
        var oceanSimulation = PatchEnvironment("oceanSimulation", settings.OceanSimulation);
        var weatherInteraction = PatchEnvironment("weatherInteraction", settings.WeatherInteraction);
        if (arguments.TryGetProperty("regions",out var zones))
            settings.Regions = zones.Deserialize<List<EnvironmentRegionSettings>>(EnvironmentJsonOptions)
                ?? throw new ArgumentException("regions");
        backdrop.Normalize();
        groundDetail.Normalize(); dayNight.Normalize(); volumetricClouds.Normalize();
        proceduralTerrain.Normalize(); oceanSimulation.Normalize(); weatherInteraction.Normalize();
        settings.Backdrop = backdrop;
        settings.GroundDetail = groundDetail; settings.DayNight = dayNight;
        settings.VolumetricClouds = volumetricClouds; settings.ProceduralTerrain = proceduralTerrain;
        settings.OceanSimulation = oceanSimulation; settings.WeatherInteraction = weatherInteraction;
        if (ReadBoolean(arguments, "pathTracing") is { } pathTracing) settings.PathTracingEnabled = pathTracing;
        if (ReadNumber(arguments, "maxSamples") is { } samples)
            settings.PathMaxAccumulatedSamples = (int)Math.Clamp((int)samples, 1, 16384);
        if (ReadNumber(arguments, "maxBounces") is { } bounces)
            settings.MaxBounces = (int)Math.Clamp((int)bounces, 1, 64);
        if (ReadNumber(arguments, "exposure") is { } exposure) settings.Exposure = (float)exposure;
        if (ReadNumber(arguments, "gamma") is { } gamma) settings.Gamma = (float)gamma;
        if (ReadNumber(arguments, "saturation") is { } saturation) settings.Saturation = (float)saturation;
        if (ReadNumber(arguments, "brightness") is { } brightness) settings.Brightness = (float)brightness;
        if (ReadNumber(arguments, "contrast") is { } contrast) settings.ColorContrast = (float)contrast;
        if (ReadBoolean(arguments, "sunEnabled") is { } sunEnabled) settings.SunEnabled = sunEnabled;
        if (ReadNumber(arguments, "sunAzimuth") is { } azimuth) settings.SunAzimuthDegrees = (float)azimuth;
        if (ReadNumber(arguments, "sunElevation") is { } elevation) settings.SunElevationDegrees = (float)elevation;
        if (ReadNumber(arguments, "sunIntensity") is { } intensity) settings.SunIntensity = (float)intensity;
        if (ReadString(arguments, "cameraProjection") is { } projection)
            settings.CameraProjection = IsOrthographic(projection)
                ? CameraProjectionMode.Orthographic : CameraProjectionMode.Perspective;
        if (ReadNumber(arguments, "orthoHalfHeight") is { } orthoHalfHeight)
            settings.CameraOrthoHalfHeight = (float)Math.Clamp((double)orthoHalfHeight, 0.01, 10_000_000);
        if (ReadNumber(arguments, "skyAmbient") is { } ambient) settings.SkyAmbient = (float)ambient;
        if (ReadColor(arguments, "skyTop") is { } skyTop) settings.SkyTop = skyTop;
        if (ReadColor(arguments, "skyHorizon") is { } skyHorizon) settings.SkyHorizon = skyHorizon;
        if (ReadColor(arguments, "sceneBackgroundColor") is { } backgroundColor)
            settings.SceneBackgroundColor = backgroundColor;
        if (ReadBoolean(arguments, "ambientOcclusion") is { } ao) settings.AmbientOcclusionEnabled = ao;
        if (ReadNumber(arguments, "aoStrength") is { } aoStrength) settings.AoStrength = (float)aoStrength;
        if (ReadNumber(arguments, "aoSamples") is { } aoSamples) settings.AoSamples = (int)aoSamples;
        if (ReadNumber(arguments, "voxelIndirectLightSamples") is { } indirectSamples)
            settings.VoxelIndirectLightSamples = (int)indirectSamples;
        if (ReadNumber(arguments, "shadowSamples") is { } shadowSamples) settings.ShadowSamples = (int)shadowSamples;
        if (ReadNumber(arguments, "realtimeAntiAliasingSamples") is { } aaSamples) settings.RealtimeAntiAliasingSamples = (int)aaSamples;
        if (ReadNumber(arguments, "realtimeAntiAliasingPattern") is { } aaPattern) settings.RealtimeAntiAliasingPattern = (int)aaPattern;
        if (ReadNumber(arguments, "probeBakeRays") is { } probeRays) settings.ProbeBakeRays = (int)probeRays;
        if (ReadNumber(arguments, "probeBakeMaxProbes") is { } probeMaxProbes)
            settings.ProbeBakeMaxProbes = (int)probeMaxProbes;
        if (ReadNumber(arguments, "probeBakeSmoothing") is { } probeSmoothing)
            settings.ProbeBakeSmoothing = (int)probeSmoothing;
        if (ReadNumber(arguments, "probeVolumeGiStrength") is { } probeGi)
            settings.ProbeVolumeGiStrength = (float)probeGi;
        if (ReadNumber(arguments, "realtimeTemporalWeight") is { } temporal)
            settings.RealtimeTemporalWeight = (float)temporal;
         if (ReadNumber(arguments, "fogDensity") is { } fog) settings.FogDensity = (float)fog;
         if (ReadNumber(arguments, "fogHeight") is { } fogHeight) settings.FogHeight = (float)fogHeight;
         if (ReadNumber(arguments, "fogHeightFalloff") is { } fogFalloff) settings.FogHeightFalloff = (float)fogFalloff;
         if (ReadNumber(arguments, "fogAnisotropy") is { } fogAnisotropy) settings.FogAnisotropy = (float)fogAnisotropy;
         if (ReadNumber(arguments, "fogSunScatterStrength") is { } fogSunStrength) settings.FogSunScatterStrength = (float)fogSunStrength;
         if (ReadColor(arguments, "fogSunScatterColor") is { } fogSunColor) settings.FogSunScatterColor = fogSunColor;
         if (ReadNumber(arguments, "fogAlbedo") is { } fogAlbedo) settings.FogAlbedo = (float)fogAlbedo;
         if (ReadNumber(arguments, "fogInscatterStrength") is { } fogInscatter) settings.FogInscatterStrength = (float)fogInscatter;
         if (ReadNumber(arguments, "fogSkyFogStrength") is { } fogSkyFog) settings.FogSkyFogStrength = (float)fogSkyFog;
         if (ReadNumber(arguments, "fogVolumetricSteps") is { } fogSteps) settings.FogVolumetricSteps = (int)fogSteps;
         if (ReadNumber(arguments, "fogViewDistance") is { } fogDistance) settings.FogViewDistance = (float)fogDistance;
         if (ReadNumber(arguments, "fogNoiseStrength") is { } fogNoise) settings.FogNoiseStrength = (float)fogNoise;
         if (ReadNumber(arguments, "fogNoiseScale") is { } fogNoiseScale) settings.FogNoiseScale = (float)fogNoiseScale;
         if (ReadNumber(arguments, "fogNoiseSpeed") is { } fogNoiseSpeed) settings.FogNoiseSpeed = (float)fogNoiseSpeed;
         if (ReadNumber(arguments, "fogStart") is { } fogStart) settings.FogStart = (float)fogStart;
         if (ReadNumber(arguments, "fogSkyBlend") is { } fogSkyBlend) settings.FogSkyBlend = (float)fogSkyBlend;
         if (ReadNumber(arguments, "fogMaxOpacity") is { } fogMaxOpacity) settings.FogMaxOpacity = (float)fogMaxOpacity;
         if (ReadBoolean(arguments, "showWater") is { } showWater) settings.ShowWater = showWater;
         if (ReadBoolean(arguments, "voxelWater") is { } voxelWater) settings.VoxelWater = voxelWater;
         if (ReadNumber(arguments, "waterShape") is { } waterShape) settings.WaterArea.Shape = (int)waterShape;
         if (ReadNumber(arguments, "waterRadius") is { } waterRadius) settings.WaterArea.Radius = (float)waterRadius;
         if (ReadNumber(arguments, "waterCenterX") is { } waterCenterX) settings.WaterArea.CenterX = (float)waterCenterX;
         if (ReadNumber(arguments, "waterCenterZ") is { } waterCenterZ) settings.WaterArea.CenterZ = (float)waterCenterZ;
         if (ReadNumber(arguments, "groundShape") is { } groundShape) settings.GroundArea.Shape = (int)groundShape;
         if (ReadNumber(arguments, "groundRadius") is { } groundRadius) settings.GroundArea.Radius = (float)groundRadius;
         if (ReadNumber(arguments, "groundCenterX") is { } groundCenterX) settings.GroundArea.CenterX = (float)groundCenterX;
         if (ReadNumber(arguments, "groundCenterZ") is { } groundCenterZ) settings.GroundArea.CenterZ = (float)groundCenterZ;
         if (ReadNumber(arguments, "fogShape") is { } fogShape) settings.FogArea.Shape = (int)fogShape;
         if (ReadNumber(arguments, "fogRadius") is { } fogRadius) settings.FogArea.Radius = (float)fogRadius;
         if (ReadNumber(arguments, "fogCenterX") is { } fogCenterX) settings.FogArea.CenterX = (float)fogCenterX;
         if (ReadNumber(arguments, "fogCenterZ") is { } fogCenterZ) settings.FogArea.CenterZ = (float)fogCenterZ;
         if (ReadNumber(arguments, "precipitationShape") is { } precipitationShape) settings.PrecipitationArea.Shape = (int)precipitationShape;
         if (ReadNumber(arguments, "precipitationRadius") is { } precipitationRadius) settings.PrecipitationArea.Radius = (float)precipitationRadius;
         if (ReadNumber(arguments, "precipitationCenterX") is { } precipitationCenterX) settings.PrecipitationArea.CenterX = (float)precipitationCenterX;
         if (ReadNumber(arguments, "precipitationCenterZ") is { } precipitationCenterZ) settings.PrecipitationArea.CenterZ = (float)precipitationCenterZ;
         if (exclusions is not null) settings.PrecipitationExclusions = exclusions;
         if (ReadNumber(arguments, "waterSeed") is { } waterSeed) settings.WaterSeed = (int)waterSeed;
         if (ReadNumber(arguments, "waterWarp") is { } waterWarp) settings.WaterWarp = (float)waterWarp;
         if (ReadNumber(arguments, "waterSpread") is { } waterSpread) settings.WaterSpread = (float)waterSpread;
         if (ReadNumber(arguments, "waterPatchScale") is { } waterPatchScale) settings.WaterPatchScale = (float)waterPatchScale;
         if (ReadNumber(arguments, "waterVariation") is { } waterVariation) settings.WaterVariation = (float)waterVariation;
         if (ReadNumber(arguments, "fogSeed") is { } fogSeed) settings.FogSeed = (int)fogSeed;
         if (ReadNumber(arguments, "fogStretch") is { } fogStretch) settings.FogStretch = (float)fogStretch;
         if (ReadNumber(arguments, "precipitationVariation") is { } precipitationVariation) settings.PrecipitationVariation = (float)precipitationVariation;
         if (ReadNumber(arguments, "precipitationScale") is { } precipitationScale) settings.PrecipitationScale = (float)precipitationScale;
         if (ReadNumber(arguments, "waterBlockSize") is { } waterBlockSize) settings.WaterBlockSize = (int)waterBlockSize;
         if (ReadNumber(arguments, "waterBlockLayers") is { } waterBlockLayers) settings.WaterBlockLayers = (int)waterBlockLayers;
         if (ReadNumber(arguments, "waterBlockFoam") is { } waterBlockFoam) settings.WaterBlockFoam = (float)waterBlockFoam;
         if (ReadNumber(arguments, "waterShoreFoam") is { } waterShoreFoam) settings.WaterShoreFoam = (float)waterShoreFoam;
         if (ReadNumber(arguments, "waterShoreWidth") is { } waterShoreWidth) settings.WaterShoreWidth = (float)waterShoreWidth;
         if (ReadNumber(arguments, "waterSplashHeight") is { } waterSplashHeight) settings.WaterSplashHeight = (float)waterSplashHeight;
         if (ReadNumber(arguments, "waterBlockFps") is { } waterBlockFps) settings.WaterBlockFps = (int)waterBlockFps;
         if (ReadBoolean(arguments, "waterBlockSync") is { } waterBlockSync) settings.WaterBlockSync = waterBlockSync;
         if (ReadBoolean(arguments, "waterScenePreview") is { } waterScenePreview) settings.WaterScenePreview = waterScenePreview;
         if (ReadColor(arguments, "waterColor") is { } waterColor) settings.WaterColor = waterColor;
         if (ReadNumber(arguments, "waterHeight") is { } waterHeight) settings.WaterHeight = (float)waterHeight;
         if (ReadNumber(arguments, "waterWaveSize") is { } waterWaveSize) settings.WaterWaveSize = (float)waterWaveSize;
         if (ReadNumber(arguments, "waterWaveLength") is { } waterWaveLength) settings.WaterWaveLength = (float)waterWaveLength;
         if (ReadNumber(arguments, "waterRoughness") is { } waterRoughness) settings.WaterRoughness = (float)waterRoughness;
         if (ReadBoolean(arguments, "waterAnimationEnabled") is { } animationEnabled) settings.WaterAnimationEnabled = animationEnabled;
         if (ReadNumber(arguments, "waterAnimationSpeed") is { } animationSpeed) settings.WaterAnimationSpeed = (float)animationSpeed;
         if (ReadNumber(arguments, "waterFlowX") is { } flowX) settings.WaterFlowDirection.X = (float)flowX;
         if (ReadNumber(arguments, "waterFlowZ") is { } flowZ) settings.WaterFlowDirection.Y = (float)flowZ;
         if (ReadNumber(arguments, "waterDetailStrength") is { } detailStrength) settings.WaterDetailStrength = (float)detailStrength;
         if (ReadNumber(arguments, "waterSpecularStrength") is { } specularStrength) settings.WaterSpecularStrength = (float)specularStrength;
         if (ReadNumber(arguments, "weatherWindStrength") is { } windStrength) settings.WeatherWindStrength = (float)windStrength;
         if (ReadNumber(arguments, "weatherWindDirection") is { } windDirection) settings.WeatherWindDirection = (float)windDirection;
         if (ReadNumber(arguments, "weatherRain") is { } rainIntensity) settings.WeatherRainIntensity = (float)rainIntensity;
         if (ReadNumber(arguments, "weatherSnow") is { } snowIntensity) settings.WeatherSnowIntensity = (float)snowIntensity;
         if (ReadNumber(arguments, "weatherStorm") is { } stormIntensity) settings.WeatherStormIntensity = (float)stormIntensity;
         if (ReadNumber(arguments, "weatherHeatHaze") is { } heatHaze) settings.WeatherHeatHaze = (float)heatHaze;
         if (ReadNumber(arguments, "weatherLightning") is { } lightningFrequency) settings.WeatherLightningFrequency = (float)lightningFrequency;
         if (ReadNumber(arguments, "weatherSeed") is { } weatherSeed && double.IsFinite(weatherSeed)) settings.WeatherSeed = (int)Math.Clamp(weatherSeed, 0, 65535);
         if (ReadNumber(arguments, "weatherViewDistance") is { } weatherViewDistance) settings.WeatherViewDistance = (float)weatherViewDistance;
         if (ReadBoolean(arguments, "showGround") is { } ground) settings.ShowGround = ground;
        if (ReadNumber(arguments, "transmissiveAbsorption") is { } absorption)
            settings.TransmissiveAbsorption = (float)absorption;
        if (ReadBoolean(arguments, "thinGlassApproximation") is { } thinGlass)
            settings.ThinGlassApproximation = thinGlass;
        if (ReadNumber(arguments, "thinGlassMaxThickness") is { } thinGlassThickness)
            settings.ThinGlassMaxThickness = (float)thinGlassThickness;
        if (ReadBoolean(arguments, "glassSceneReflection") is { } glassReflection)
            settings.GlassSceneReflection = glassReflection;
        if (ReadNumber(arguments, "glassGlintIntensity") is { } glassGlint)
            settings.GlassGlintIntensity = (float)glassGlint;
        if (ReadBoolean(arguments, "glassTransmissionShadow") is { } glassShadow)
            settings.GlassTransmissionShadow = glassShadow;
        if (ReadNumber(arguments, "glassTransmissionShadowStrength") is { } glassShadowStrength)
            settings.GlassTransmissionShadowStrength = (float)glassShadowStrength;
        if (ReadNumber(arguments, "glassReflectionBounces") is { } glassBounces)
            settings.GlassReflectionBounces = (int)glassBounces;
        if (ReadBoolean(arguments, "glassReflectionEmissive") is { } glassReflectEmissive)
            settings.GlassReflectionEmissive = glassReflectEmissive;
        if (ReadNumber(arguments, "glassReflectionAmbient") is { } glassReflectAmbient)
            settings.GlassReflectionAmbient = (float)glassReflectAmbient;
        if (ReadNumber(arguments, "glassReflectionOcclusion") is { } glassReflectOcclusion)
            settings.GlassReflectionOcclusion = (float)glassReflectOcclusion;
        if (ReadBoolean(arguments, "navigationSamplingRelief") is { } navigationRelief)
            settings.NavigationSamplingRelief = navigationRelief;
        if (ReadNumber(arguments, "emissiveIntensity") is { } emissive) settings.EmissiveIntensity = (float)emissive;
        if (ReadBoolean(arguments, "emissiveVoxels") is { } emissiveVoxels) settings.EmissiveVoxels = emissiveVoxels;
        if (ReadBoolean(arguments, "softFillEnabled") is { } softFill) settings.SoftFillEnabled = softFill;
        if (ReadNumber(arguments, "softFillIntensity") is { } areaIntensity)
            settings.SoftFillIntensity = (float)areaIntensity;
        if (ReadColor(arguments, "softFillColor") is { } areaColor) settings.SoftFillColor = areaColor;
        if (ReadNumber(arguments, "softFillSize") is { } areaSize) settings.SoftFillSize = (float)areaSize;
        if (ReadNumber(arguments, "softFillDistance") is { } areaDistance)
            settings.SoftFillDistance = (float)areaDistance;
        if (ReadBoolean(arguments, "adaptiveSampling") is { } adaptive) settings.PathAdaptiveSampling = adaptive;
        if (ReadBoolean(arguments, "denoise") is { } denoise) settings.PathDenoising = denoise;
        // 天空、雾、水、天气、地面属于场景环境资产：渲染前会用场景环境覆盖这些字段，
        // 只改 _renderSettings 会在下一帧被冲掉，因此同时回写到场景文档
        if (_sceneDocument is not null)
        {
            _sceneDocument.Environment.CaptureFrom(settings);
            MarkSceneDocumentDirty();
        }
        ApplyRenderPresetSettings(settings, null);
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
        SetStatus(UiText.Get("已更新渲染设置"));
        return DescribeRenderSettings();
    });

    private object ResetRenderAccumulation() => RunOnUi(() =>
    {
        _pipeline?.ResetAccumulation();
        _accumulationSignature = string.Empty;
        return new { reset = true };
    });

    private object SetModelScale(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var scaleX = ReadNumber(arguments, "scaleX") ?? throw new ArgumentException(UiText.Get("缺少 scaleX"));
        var scaleY = ReadNumber(arguments, "scaleY") ?? throw new ArgumentException(UiText.Get("缺少 scaleY"));
        var scaleZ = ReadNumber(arguments, "scaleZ") ?? throw new ArgumentException(UiText.Get("缺少 scaleZ"));
        ApplyModelScale(target, (float)scaleX, (float)scaleY, (float)scaleZ);
        MarkSceneDocumentDirty();
        return DescribeSceneObject(target);
    });

    private object SetModelMirrorX(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var component = target.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel)
            ?? throw new InvalidOperationException(UiText.Get("对象没有体素模型组件"));
        var enabled = ReadBoolean(arguments, "enabled") ?? throw new ArgumentException(UiText.Get("缺少 enabled"));
        if (SceneComponentTypes.ReadVoxelModel(component).MirrorX != enabled)
            MirrorModelLocalAxis(target, component, 0, enabled);
        return new { enabled = SceneComponentTypes.ReadVoxelModel(component).MirrorX };
    });

    /// <summary>命令入口：按轴设置模型镜像，轴 0 为 X、1 为 Y、2 为 Z</summary>
    private object SetModelMirrorAxis(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var component = target.Components.FirstOrDefault(SceneComponentTypes.IsVoxelModel)
            ?? throw new InvalidOperationException(UiText.Get("对象没有体素模型组件"));
        var axis = ReadInteger(arguments, "axis") ?? throw new ArgumentException(UiText.Get("缺少 axis"));
        if (axis is < 0 or > 2) throw new ArgumentException(UiText.Get("axis 只能是 0、1、2"));
        var enabled = ReadBoolean(arguments, "enabled") ?? throw new ArgumentException(UiText.Get("缺少 enabled"));
        var data = SceneComponentTypes.ReadVoxelModel(component);
        var current = axis switch { 0 => data.MirrorX, 1 => data.MirrorY, _ => data.MirrorZ };
        if (current != enabled) MirrorModelLocalAxis(target, component, axis, enabled);
        data = SceneComponentTypes.ReadVoxelModel(component);
        return new { axis, enabled = axis switch { 0 => data.MirrorX, 1 => data.MirrorY, _ => data.MirrorZ } };
    });

    private static readonly (string Id, string Title)[] PanelIds =
    [
        ("hierarchy", UiText.Get("层级")), ("assets", UiText.Get("项目资产")), ("inspector", UiText.Get("检查器")),
        ("renderConfig", UiText.Get("渲染配置")), ("settings", UiText.Get("设置")), ("modelingTools", UiText.Get("建模工具")),
        ("grid", UiText.Get("网格")), ("outlines", UiText.Get("体素表面格线")), ("statistics", UiText.Get("场景统计")),
        ("renderStatistics", UiText.Get("渲染统计")), ("generator", UiText.Get("生成器")), ("framePreset", UiText.Get("画面预设")),
        ("exportDialog", UiText.Get("导出对话框")), ("performance", UiText.Get("性能分析")), ("guide", UiText.Get("入门指引")),
        ("pluginManager", UiText.Get("插件管理")), ("scriptRunner", UiText.Get("脚本运行器")),
        ("array", UiText.Get("阵列填充")),
    ];

    private bool GetPanelVisible(string id) => id switch
    {
        "hierarchy" => _showHierarchy,
        "assets" => _showProjectAssets,
        "inspector" => _showInspector,
        "renderConfig" => _showRenderConfig,
        "settings" => _showSettingsWindow,
        "modelingTools" => _showModelingTools,
        "grid" => _showGrid,
        "outlines" => _editorSettings.ShowVoxelSurfaceGrid,
        "statistics" => _showSceneStatistics,
        "renderStatistics" => _showRenderStatistics,
        "generator" => _showGeneratorPanel,
        "framePreset" => _showFramePresetManager,
        "exportDialog" => _showExportDialog,
        "performance" => _showPerformanceAnalyzer,
        "guide" => _showGettingStarted,
        "pluginManager" => _showPluginManagerWindow,
        "scriptRunner" => _showScriptRunnerWindow,
        "array" => _showArrayWindow,
        _ => throw new ArgumentException(UiText.Format($"未知面板：{id}")),
    };

    private void SetPanelVisible(string id, bool visible)
    {
        switch (id)
        {
            case "hierarchy": _showHierarchy = visible; break;
            case "assets": _showProjectAssets = visible; break;
            case "inspector": _showInspector = visible; break;
            case "renderConfig": _showRenderConfig = visible; break;
            case "settings": _showSettingsWindow = visible; break;
            case "modelingTools": _showModelingTools = visible; break;
            case "grid": _showGrid = visible; break;
            case "outlines": _editorSettings.ShowVoxelSurfaceGrid = visible; break;
            case "statistics": _showSceneStatistics = visible; break;
            case "renderStatistics": _showRenderStatistics = visible; break;
            case "generator": _showGeneratorPanel = visible; break;
            case "framePreset": _showFramePresetManager = visible; break;
            case "exportDialog": _showExportDialog = visible; break;
            case "performance": _showPerformanceAnalyzer = visible; break;
            case "guide": _showGettingStarted = visible; break;
            case "pluginManager":
                if (visible) OpenPluginManagerWindow();
                else _showPluginManagerWindow = false;
                break;
            case "scriptRunner":
                if (visible) OpenScriptRunnerWindow();
                else _showScriptRunnerWindow = false;
                break;
            case "array":
                _showArrayWindow = visible;
                break;
            default: throw new ArgumentException(UiText.Format($"未知面板：{id}"));
        }
    }

    private object ListPanels() => new
    {
        count = PanelIds.Length,
        panels = PanelIds.Select(item => new { id = item.Id, title = item.Title, visible = GetPanelVisible(item.Id) }).ToArray(),
    };

    /// <summary>
    /// 切换中央页面：与菜单里的“场景/渲染”走同一个请求字段，下一帧聚焦对应窗口
    /// </summary>
    /// <param name="arguments">命令参数，tab 取 scene 或 render</param>
    /// <returns>目标页面编号</returns>
    private object SetCenterTab(JsonElement arguments) => RunOnUi(() =>
    {
        var tab = ReadString(arguments, "tab") ?? throw new ArgumentException(UiText.Get("缺少 tab"));
        var target = tab.Equals("render", StringComparison.OrdinalIgnoreCase) ? 1
            : tab.Equals("scene", StringComparison.OrdinalIgnoreCase) ? 0
            : throw new ArgumentException(UiText.Get("tab 只能是 scene 或 render"));
        _requestedCenterTab = target;
        return new { centerTab = target };
    });

    /// <summary>
    /// 开关强制性能采样：不打开分析器窗口也能取 GPU 时间戳
    /// </summary>
    /// <param name="arguments">参数，enabled</param>
    /// <returns>当前强制采样状态</returns>
    private object SetForcedProfiling(JsonElement arguments) => RunOnUi(() =>
    {
        _forcedProfiling = ReadBoolean(arguments, "enabled") ?? throw new ArgumentException(UiText.Get("缺少 enabled"));
        _analysisPaused = false;
        return new { forcedProfiling = _forcedProfiling, active = PerformanceProbeActive };
    });

    /// <summary>
    /// 设置相机后处理栈里某个效果
    /// </summary>
    /// <remarks>
    /// 模板相机开着覆盖项目默认后处理，画质标定必须改相机栈上的字段才生效
    /// </remarks>
    /// <param name="arguments">参数，name、effect、enabled、intensity、samples</param>
    /// <returns>写入后的效果状态</returns>
    private object SetCameraPostProcess(JsonElement arguments) => RunOnUi(() =>
    {
        var target = RequireObject(arguments);
        var component = target.Components.FirstOrDefault(SceneComponentTypes.IsCamera)
            ?? throw new InvalidOperationException(UiText.Get("对象没有相机组件"));
        var data = SceneComponentTypes.ReadCamera(component);
        var stack = data.PostProcess ?? throw new InvalidOperationException(UiText.Get("相机没有后处理栈"));
        var effectName = ReadString(arguments, "effect") ?? throw new ArgumentException(UiText.Get("缺少 effect"));
        if (!Enum.TryParse<CameraPostProcessEffectType>(effectName, true, out var type))
            throw new ArgumentException(UiText.Format($"未知后处理效果：{effectName}"));
        var effect = stack.Find(type) ?? throw new InvalidOperationException(UiText.Format($"后处理栈里没有 {type}"));
        if (ReadBoolean(arguments, "enabled") is { } enabled) effect.Enabled = enabled;
        if (ReadNumber(arguments, "intensity") is { } intensity) effect.Intensity = (float)intensity;
        if (ReadNumber(arguments, "samples") is { } samples) effect.Samples = (int)samples;
        SceneComponentTypes.WriteCamera(component, data);
        MarkSceneDocumentDirty();
        _pipeline?.ResetAccumulation();
        return new { effect = type.ToString(), enabled = effect.Enabled, intensity = effect.Intensity, samples = effect.Samples };
    });
    private object SetPanel(JsonElement arguments) => RunOnUi(() =>    {
        var id = ReadString(arguments, "panel") ?? throw new ArgumentException(UiText.Get("缺少 panel"));
        var visible = ReadBoolean(arguments, "visible") ?? throw new ArgumentException(UiText.Get("缺少 visible"));
        SetPanelVisible(id, visible);
        return new { panel = id, visible };
    });

    /// <summary>
    /// 展开渲染配置里的指定分组：先打开面板，再把定位请求交给下一帧的折叠头绘制，
    /// 该请求会让目标分组展开、其余分组收起，方便脚本稳定截取单个分组。
    /// </summary>
    /// <param name="arguments">命令参数，section 取分组标识</param>
    /// <returns>接受的分组标识与面板可见状态</returns>
    private object OpenRenderSection(JsonElement arguments) => RunOnUi(() =>
    {
        var section = ReadString(arguments, "section") ?? throw new ArgumentException(UiText.Get("缺少 section"));
        // 环境是独立窗口，不在渲染配置里，定位到它时直接打开那个窗口
        if (string.Equals(section, "environment", StringComparison.Ordinal))
        {
            OpenEnvironmentWindow();
            return new { section, visible = true, window = "environment" };
        }

        _showRenderConfig = true;
        _requestedRenderSettingsSection = section;
        return new { section, visible = true };
    });

    private OpenTK.Windowing.Common.WindowState _beforeMinimize = OpenTK.Windowing.Common.WindowState.Normal;

    private object DescribeProject()
    {
        var project = RequireProject();
        return new
        {
            name = project.Manifest.Name,
            rootPath = project.RootPath,
            assetsPath = project.AssetsPath,
            sceneName = _sceneDocument?.Name,
            scenePath = _activeSceneRelativePath,
            objectCount = _sceneDocument?.Objects.Count ?? 0,
            layerCount = _sceneDocument?.LayerNames.Count ?? 0,
            cameraCount = GetRenderCameraObjects().Count,
            materialCount = MaterialAsset.LoadFromProject(project).Count,
            dirty = _sceneDocumentDirty,
            renderSamples = _pipeline?.AccumulatedSamples ?? 0,
        };
    }
}

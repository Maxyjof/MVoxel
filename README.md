# MVoxel

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/Platform-Windows%20x64-0078D4)](#构建与发布)

MVoxel 是一个面向创作者的体素建模与渲染编辑器。它使用纯色体素和材质属性构建场景，并提供场景编辑、实时渲染、项目模板、插件和命令行工具。

**[Android 手机与平板 0.19.0](Android/README.md)**　[English guide](Android/README.en.md) · 支持中英文切换、触屏建模、分件动画、移动工程、PNG 出图和 MP4 导出。用原生 .mvmodel 文件与桌面交换单个模型。

Windows 绿色包请完整解压到可写目录。个人数据位于程序旁的 `MVoxelData`，新工程默认在 `Projects`。升级前请备份这两个目录及另存的项目。

**Windows 0.23.0 · [让雨雪留在窗外](Handbook/automation/MCP.md#保持室内干燥)**　在世界环境的天气页添加雨雪排除盒，以中心和半尺寸标出室内范围。可以单独启用或停用最多八个区域。

**[从多机位时间轴导出有声视频](MVoxel/Editor/Guide/Docs/动画.md#导出视频)**　在「渲染 → 导出 → 视频」按时间轴帧号安排切镜和推移，调整快门、景深与调色，试听音乐、配音与音效。导出前检查显存预算，选择 H.264 编码器。中断后可用保留的 PNG 帧序列续渲。[English guide](MVoxel/Editor/Guide/Docs/en/动画.md#export-video) · [MCP 影视设置](Handbook/automation/MCP.md#视频镜头混音与续渲)

**[GPU 降噪与视频时域稳定](Handbook/engineering/rendering/OIDN.md)**　从「渲染 → 降噪设置」选择 Intel OIDN，设备默认优先用可用的 GPU，也可指定 CPU、NVIDIA CUDA、AMD HIP 或 Intel SYCL。点击「立即降噪」，在「分屏对比」中拖动分隔线查看差异。要处理动画，在「渲染 → 导出 → 视频」单独开启「视频 OIDN」。平滑运镜有闪烁时，试用「时域稳定」。

**[在编辑器中降噪与导出多通道 EXR](MVoxel/Editor/Guide/Docs/资产与渲染.md#雨夜霓虹降噪与分层合成)**　在「雨夜霓虹商业街」打开「渲染 → 导出 → 图像」，选择当前相机的 PNG 或 EXR，勾选「OIDN 降噪」并设置采样数。在「项目资产 → 导出」选中成图，可在检查器中预览 PNG，或用 EXR 的「预览通道」切换 RGB 和 Denoised，对比同一次采样的原图和降噪图。

**[用 CLI 隐藏编辑器并录制动画](Handbook/automation/CLI.md)**　运行 `MVoxel.Cli.exe --tools` 查看 AI 可调用的工具。用 `--headless 项目目录 --screenshot 界面.png` 抓取完整界面，或用 `--record 动作.mp4 --clip 骨盆` 逐帧录制角色动作。

**0.18.0 · 角色动画与物理烘焙**　打开[星港领航员](MVoxel/Editor/Guide/Docs/人体骨架.md)，选中任一身体部件查看全身骨架，选择骨盆播放下蹲动作。选中左手，打开检查器的「骨骼与变形 → 摆姿」调整手腕目标。绑定、蒙皮和物理工具在同一分区。自己的分件角色可用[人体绑定](MVoxel/Editor/Guide/Docs/人体绑定.md)建立层级，按关节选择刚性或[柔性蒙皮和权重笔刷](MVoxel/Editor/Guide/Docs/权重.md)。在[两节 IK 摆姿](MVoxel/Editor/Guide/Docs/骨骼.md)中给手脚打目标和弯向关键帧。在[全身蒙皮](MVoxel/Editor/Guide/Docs/全身蒙皮.md)中逐格调整骨段权重，保存绑定并烘焙动作副本。原骨架的动作可在动画窗口收藏和重定向。用[物理骨骼](MVoxel/Editor/Guide/Docs/物理骨骼.md)烘焙发束、尾巴与挂饰，用[布料](MVoxel/Editor/Guide/Docs/布料.md)制作旗帜和披风。

**0.17.0 · 布尔建模与动作复用**　用隐藏工具体切孔、取交集或烘焙堆栈。动画支持接触区间和同名层级动作复用。连续镜头可用[时域 OIDN](Handbook/engineering/rendering/OIDN.md#连续运镜的时域降噪)，局部编辑可复用部分光照探针。

　在「机械臂工作台」中用[两节 IK](MVoxel/Editor/Guide/Docs/骨骼.md)给夹爪摆姿，用[修改器](MVoxel/Editor/Guide/Docs/修改器.md)排列工件。动画片段可叠加前后帧关节。用[材质预设](MVoxel/Editor/Guide/Docs/材质预设.md)和[探针布置](MVoxel/Editor/Guide/Docs/探针布置.md)调整场景。[持久渲染队列](Handbook/automation/任务队列.md)支持优先级、常驻处理和重试。

**0.15.0 · 自适应采样与镜头续做**　在路径追踪中开启自适应采样，设置至少 256 个样本。[离线清单](Handbook/automation/MCP.md#从未完成的镜头继续)从首次运行起加 `--resume`，中断后可跳过已核对的成图。动画片段可匹配关键帧两侧速率，插件管理可查看依赖版本与启用状态。

**0.14.1 · 便携目录整理**　启动入口留在顶层，运行库与内置资源集中在 Runtime。参阅[目录说明与升级步骤](Handbook/releases/版本与发布.md#便携目录)。

**无窗口批量出图与玻璃修复**　用 [CLI 渲染清单](Handbook/automation/MCP.md) 处理多个工程，查询离线任务的采样和显存等待状态。查看[光追玻璃](Handbook/engineering/rendering/光追玻璃.md)和[实时间接光](Handbook/engineering/rendering/实时间接光.md)。

**光追降噪与循环动画**　光追保留高采样累积余量，按局部误差过滤噪点。动画片段可一键补齐缺失的末帧。[离线脚本与插件诊断](Handbook/automation/MCP.md) 可直接读取已保存的项目。

**角色组装与离线建模**　把手脚拖到身体下，转动身体即可带动整组体素部件。用 [CLI](Handbook/automation/MCP.md) 从 JSON 直接生成可编辑工程。后台空闲窗口降低刷新频率，收到 MCP 命令时唤醒。

| [![七号泊位，机甲给维修工递上一只小黄鸭](Showcase/itch/Dock-07.jpg)](Showcase/itch/Dock-07.jpg) | [![红伞下的客人走向雨夜的味噌面馆](Showcase/itch/Midnight-Miso.jpg)](Showcase/itch/Midnight-Miso.jpg) |
| :---: | :---: |
| 七号泊位 · 机甲材质与发光指示灯 | 雨夜的味噌面馆 · 降雨与路面反射 |

**0.11.2 · 空场景与动画预览**　新建空项目后，在主场景下点「创建」，从与右键相同的菜单选择模型、相机或光源。逐帧动画预览中的世界坐标轴按当前帧的模型轮廓显示和遮挡。

**0.11.1 · 模型图标**　层级面板的体素模型和绘制模式的几何体工具使用相同的立方体图标，修正了顶面两侧突出的小尖角。

**0.11.0 · 切面查看**　在场景视图拖动三维手柄，固定多个轴并叠加斜切，用幽灵外壳和金色描边对照模型内部。

**世界生成**　打开环境配置的世界生成页，在渲染视图中组合体素地形、云、昼夜、海浪与天气，保存为可分享的环境预设。

**0.6.1 · 环境参数编辑**　横拖左侧参数名或其右边的空白调值，按住 Shift 微调。拖动细轨道上的圆柄或单击右侧数字框输入。

**0.6.0 · 贴岸白沫预览**　在「环境配置 → 水面 → 海岸与礁石」调高贴岸白沫，让碎浪沿穿过水面的体素自动生成。调高「拍岸浪高」可在渲染窗口看见卷起的浪头和飞溅水珠。白沫宽度按世界格数设置。

**0.5.0 · 局部环境预览**　在「窗口 → 渲染 → 环境配置」分别设置水面、地面、雾和雨雪的边界。用海浪种子、波群尺度和浪高变化调整构图。[环境配置指南](MVoxel/Editor/Guide/Docs/参考资料/世界环境.md)

**0.4.2 · 体素海浪**　在「窗口 → 渲染 → 环境配置」打开水面，选择「体素方块」。调节波长、细节强度和浪尖白沫，制作起伏的海面。

**0.4.1 · 场景工具栏**　场景左侧的五个工具依次是选择（Q）、移动（W）、旋转（E）、缩放（R）和综合变换（T）。按 T 可以同时使用三种变换手柄。悬停查看当前快捷键。[下载 Windows 绿色版](https://maxyjof.itch.io/mvoxel) · [更新日志](https://maxyjof.itch.io/mvoxel/devlog/1888071/mvoxel-041-new-transform-icons-in-the-scene-view)

**0.4.0 · 体素交换**　[MagicaVoxel 迁移](MVoxel/Editor/Guide/Docs/MagicaVoxel迁移.md) 介绍独立实例、材质与快照动画的导入方式。[Minecraft 结构与存档](MVoxel/Editor/Guide/Docs/资产与渲染.md) 介绍 Java 存档、.nbt 与 Sponge .schem 的导入及结构导出。

**0.3.0 · 动画编辑**　在“窗口 → 布局 → 动画布局”选好对象，新建片段。在第 0 帧和第 30 帧分别记录位置，就做出了一秒动画。拖动菱形调整时间，双击编辑数值和过渡。[动画入门](MVoxel/Editor/Guide/Docs/动画.md) · [版本记录](Handbook/releases/发布记录.md)

## 快速开始

欢迎页横幅下方显示当前版本。从顶部“帮助 → 关于 MVoxel”可查看版本号、显卡、运行环境和贡献者名单。点击“复制版本信息”可复制版本号、显卡和运行环境，方便反馈问题。

**界面语言 / Language**

首次启动跟随 Windows 显示语言，中文系统使用简体中文，其余系统使用英文。可在欢迎界面点击语言按钮，或在“编辑器设置 → 常规 → 基本 → Language / 语言”中选择语言。保存工作并重启后生效。语言偏好保存在本机配置目录的 `language.txt`，不随项目共享。现有对象、文件和第三方插件的名称保留原文。

On Windows x64, extract the entire ZIP and run `MVoxel.exe`. Select **English** on the welcome screen or in **Editor Settings → General → Basic → Language / 语言**, then restart the editor. Choose **New Project**, pick a template and open **Help → User Guide** for the English walkthrough. Press **Ctrl+S** to save.

1. 下载并解压绿色版，双击 `MVoxel.exe`。绿色版自带 .NET 运行时，不需要另装 .NET。
2. 在欢迎界面选择“新建项目”或“打开项目”。
3. 进入场景后，在层级中选择对象；右侧检查器用于编辑对象名称、坐标和组件。
4. 在场景中使用左键放置、右键环绕、中键平移；绘制模式下使用 `Shift+左键` 反转当前工具的操作。开启大小写锁定后，左键放置、右键破坏、`Shift` 加速，鼠标移动视角，中键仍用于平移；编辑器设置中的 MC 模式会反转大小写锁定后的左右键功能。
5. 使用“项目 → 保存项目”保存场景和项目配置。

第一次使用可以从欢迎界面的引导开始，十分钟走完建项目、画方块、出渲染图、保存的完整流程；Minecraft 存档、`.vox`、`.schem` 和 `.nbt` 可从“项目 → 导入”打开。

从“项目 → 导入”打开 `.vox` 时，编辑器会在后台读取文件、合并实例并整理材质，准备期间可取消。需要分别编辑模型时，可从欢迎页用 `.vox` 创建项目。对于不超过 200 万个占用体素且不超过 1024 个区块的场景，场景和实时渲染视口会保留全部区块，减少转动相机时的重复上传。此优化保留当前分辨率、模型精度和光照设置。渲染视图左上角显示当前 Vulkan 设备型号。比如“渲染中 36/128 RTX 4050”表示该显卡已累计 36 个样本，目标为 128 个。

## 入门图文教程

以下英文教程发布在 [itch.io 社区](https://maxyjof.itch.io/mvoxel/community)。第一次建模可以从第 01 课开始，已有模型可以直接从第 02 课练习动画，或从第 07 课导入角色。

| 课次 | 英文图文 | 练习内容 |
| --- | --- | --- |
| 01 | [搭一台复古掌机](https://itch.io/t/7852477/build-a-retro-handheld-in-mvoxel-beginner-tutorial-with-a-24-36-grid) | 按 24 × 36 网格画外壳、屏幕和按钮 |
| 02 | [让 Pip 弹起来](https://itch.io/t/7852763/animate-a-bouncing-cube-in-mvoxel-smooth-and-bezier-easing-with-three-keys) | 用三个位置键和左右过渡曲线调整起落速度 |
| 03 | [给 Pip 搭摄影棚](https://itch.io/t/7853599/light-a-jumping-character-in-mvoxel-camera-sun-and-fill) | 固定机位，通过落影和补光表现离地高度 |
| 04 | [让 Pip 眨眼](https://itch.io/t/7853609/animate-a-blink-in-mvoxel-with-five-voxel-snapshots) | 用五张体素快照控制闭眼时长 |
| 05 | [编排双人表演](https://itch.io/t/7853618/mvoxel-05-a-conversation-in-six-frames-of-silence) | 错开两个跳跃片段，在六帧停顿里加入反应，再导出视频 |
| 06 | [把摄影棚搬到海边](https://itch.io/t/7853620/a-sunset-in-voxels-two-ways-to-make-an-ocean-in-mvoxel) | 对比连续波面与方块浪，设置日落和远雾 |
| 07 | [导入自己的角色](https://itch.io/t/7853630/bring-a-magicavoxel-vox-character-into-mvoxel-what-survives-a-round-trip) | 检查 MagicaVoxel `.vox` 形状动画，回读静态导出件 |
| 08 | [搭一栋海边小屋](https://itch.io/t/7858900/mvoxel-08-build-a-seaside-cabin-with-a-centered-roof) | 从奇数宽地板搭出对称屋顶 |
| 09 | [用切面查看室内](https://itch.io/t/7858902/mvoxel-09-look-inside-your-cabin-with-slice-view) | 切开屋顶后调整窗框，退出切面看全貌 |
| 10 | [小屋家具布局](https://itch.io/t/7858903/mvoxel-10-furnish-a-tiny-cabin-and-keep-the-doorway-clear) | 安排桌椅与书架，给门口留出通道 |
| 11 | [金属、玻璃与灯](https://itch.io/t/7858904/mvoxel-11-make-metal-glass-and-a-lamp-with-three-equal-cubes) | 同一机位比较粗糙度、透光和发光 |
| 12 | [点亮夜景](https://itch.io/t/7858908/mvoxel-12-light-the-way-home-with-moonlight-and-lanterns) | 给暖色窗灯配冷色月光 |
| 13 | [从一棵树到一片林](https://itch.io/t/7858909/mvoxel-13-turn-one-tree-into-a-grove-with-array-fill) | 用阵列和种子打破重复 |
| 14 | [雪山与方块海](https://itch.io/t/7858911/mvoxel-14-shape-an-island-with-block-waves-water-and-snow) | 调海岸线、雪线和方块浪 |
| 15 | [导入 Minecraft 存档](https://itch.io/t/7858912/mvoxel-15-import-a-minecraft-java-world-and-hide-one-tree) | 选择区块并单独隐藏一棵树 |
| 16 | [沿弯路排灯笼](https://itch.io/t/7860069/mvoxel-16-curve-an-island-path-and-line-it-with-lanterns) | 平滑贝塞尔曲线，沿路径布置四盏灯 |
| 17 | [同一机位四种天气](https://itch.io/t/7860156/mvoxel-17-four-kinds-of-weather-one-island-and-a-fixed-camera) | 固定相机比较晴、雾、雨、雪 |
| 18 | [七秒看日出日落](https://itch.io/t/7860560/mvoxel-18-fit-sunrise-and-sunset-into-seven-seconds) | 把昼夜变化绑定到时间轴并导出视频 |
| 19 | [给 Pip 装手脚](https://itch.io/t/7860640/mvoxel-19-give-pip-a-wave-with-a-shoulder-pivot) | 拖放建立父子层级，绕肩膀挥手 |
| 20 | [第一次走路](https://itch.io/t/7860686/mvoxel-20-animate-pips-first-walk-cycle-in-four-poses) | 用四个姿势和位置轨制作循环步态 |

第 19 课从 0.12.0 开始支持层级拖放。先给 Pip 装上四肢，再用第 20 课的四个姿势制作走路循环。

## 文档

| 想做什么 | 从这里开始 |
| --- | --- |
| 学习编辑器 | [快速入门](MVoxel/Editor/Guide/Docs/快速入门.md) · [English](MVoxel/Editor/Guide/Docs/en/快速入门.md) · [面板布局](MVoxel/Editor/Guide/Docs/对象与图层.md#调整面板布局) |
| 建模、配色与动画 | [建模与绘制快捷键](Handbook/creation/建模与绘制.md) · [动画](MVoxel/Editor/Guide/Docs/动画.md) · [世界环境](MVoxel/Editor/Guide/Docs/参考资料/世界环境.md) |
| 接入编辑器 | [MCP 工具与批处理](Handbook/automation/MCP.md) · [脚本生成器](MVoxel/Editor/Guide/Docs/脚本生成器.md) · [插件开发](MVoxel/Editor/Guide/Docs/插件开发.md) |
| 参与开发 | [功能清单](Handbook/engineering/功能清单.md) · [编辑器设计记录](Handbook/engineering/editor/) · [移动端交互提案](Handbook/engineering/editor/移动端.md) · [渲染研究](Handbook/engineering/rendering/) · [贡献指南](CONTRIBUTING.md) |
| 维护版本 | [版本与发布](Handbook/releases/版本与发布.md) · [发布记录与实测](Handbook/releases/发布记录.md) · [itch 主题素材](Showcase/itch/) |

编辑器内置帮助随程序发布，在欢迎页或“帮助”菜单打开。更详细的参数说明见[参考资料](MVoxel/Editor/Guide/Docs/参考资料/)。

## 构建与发布

在仓库根目录运行 `dotnet build MVoxel.sln -c Release` 编译。双击 `打包绿色版.bat` 可同时更新 `构建/最新版/MVoxel.exe` 和 Windows x64 绿色包。请先保存工作，脚本会关闭本仓库的 Release 编辑器。

## 开源协议

本项目以 [MIT 许可证](LICENSE) 开源，Copyright (c) 2026 Maxyjof。你可以自由使用、修改、分发和商业使用，只需保留版权与许可声明。

项目内嵌的第三方组件、字体与生成代码各自遵循其原有许可证，清单见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。分发绿色版时请一并保留这些许可文本。

## 参与贡献

欢迎提交 Issue 反馈问题、提出功能建议或分享作品。提交 Pull Request 前请注意：

- 保持现有代码风格与中文注释习惯，改动聚焦、说明清楚
- 构建通过后描述改动了什么、为什么改；功能行为由项目所有者实际验收
- 不要提交个人项目、配置、缓存、日志或与改动无关的格式化

## 致谢

感谢 Dear ImGui、Silk.NET、OpenTK、MoonSharp、Jint 等开源项目，以及更纱黑体与得意黑字体作者提供的字体。

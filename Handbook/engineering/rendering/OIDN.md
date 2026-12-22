# OIDN 光追预览与静帧导出

Windows x64 绿色版在 `Runtime/OIDN` 中附带 Intel Open Image Denoise 2.5.1 的 CPU 组件。普通渲染沿用原设置，开启 OIDN 时才加载这些组件。

## 在渲染视图比较降噪效果

1. 在“渲染”视图底部点击“降噪设置”。将“降噪算法”设为 Intel OIDN (CPU)，编辑器会启用路径追踪。
2. 初次尝试可把“执行时机”设为“手动”。回到视图，等相机静止后点击“立即降噪”。结果就绪后，在底部选择“原图”“降噪结果”或“分屏对比”。
3. 分屏左侧是原图，右侧是降噪结果，两侧使用同一批采样。左右拖动分隔线检查招牌和水面，双击分隔线恢复居中。若招牌细线变软，降低“OIDN 混合强度”后重新降噪。0 保留原图，1 使用完整降噪结果。

![雨夜霓虹街道的同轮光追对比，左侧原图，右侧 OIDN](images/oidn/preview.jpg)

底部的 spp 表示这次降噪使用的每像素采样数。ms 是从读回图像、CPU 滤波到结果显示的总耗时，包含等待显示的时间。视图较窄时，可加宽视图查看对比选项和耗时。

希望自动更新时，选择“采样完成后”或“渐进”。渐进模式从“起始采样数”开始，按“采样间隔”尝试更新，采样完成后再处理最终画面。起始值达到或超过采样上限时只处理最终画面。开启“交互快速降噪”可在等待期间用 GPU 预览，OIDN 仍处理原始采样。

## 分开设置预览和导出

项目设置中的“渲染画面”控制预览，“渲染导出画面”控制出图。点击“复制降噪到导出”可将预览的降噪设置用于导出，保留导出的采样上限并清除临时调整。静帧 OIDN 始终在采样完成后运行，支持当前相机 PNG、全部相机 PNG 和当前相机 EXR。HDR 和视频不使用 OIDN。

打开“渲染 → 导出 → 图像”后，点击“配置导出降噪”可以直达项目的导出设置。在导出对话框内直接改动采样与降噪参数后，标题会变为“采样与降噪 · 临时调整”。关掉对话框再打开，调整仍在，仅对本次打开的当前项目有效。点击“恢复项目设置”可清除临时调整。“项目 → 导出”快捷菜单直接使用项目导出配置。

## 在编辑器中导出单张图

[English illustrated tutorial](OIDN.en.md)

在“渲染”视图选择相机，点击“导出 → 图像”。选择“当前相机 · PNG”或“当前相机 · EXR”，勾选“OIDN 降噪”，设置采样数并点击“导出”。结果写入项目的 `Assets/Exports`。可以跟着[雨夜霓虹示例](../../../MVoxel/Editor/Guide/Docs/资产与渲染.md#雨夜霓虹降噪与分层合成)试渲。

勾选 OIDN 后，PNG 自动使用路径追踪并跳过快速降噪。若要导出未降噪的对照图，请取消勾选“OIDN 降噪”，勾选“启用路径追踪”，关闭“快速降噪”，保持相同的机位、采样数和分辨率。

勾选 OIDN 时，多通道 EXR 同时写入原始线性 `R/G/B` 和降噪后的 `Denoised.R/G/B`。两组通道来自同一次采样。

在“项目资产 → 导出”选中 PNG 即可在检查器中预览。选中 MVoxel 导出的多通道 EXR，打开检查器的“多通道 EXR → 预览通道”，切换 RGB 和 Denoised 对比降噪前后。只有文件包含降噪层时才显示 Denoised。Albedo、Normal、Z 和 StdError 分别展示底色、世界法线、深度和噪声估计。预览使用显示映射，文件中的线性值不变。

[第 32 期视频教程](https://www.bilibili.com/video/BV1YJU2zdEGK/)使用雨夜霓虹商业街，在 1280 × 720 下分别导出 32 采样的两张图。对比倒影时也看看招牌笔画和细小雨线。如果细节被抹平，保持构图不变，试着提高到 128 采样再比较。

![32 采样雨夜倒影降噪对照和编辑器操作步骤](images/oidn-editor.jpg)

## 用[离线渲染清单](../../automation/MCP.md#多工程无窗口渲染)批量比较

准备一份已保存的工程，将下列清单存为 UTF-8 的 `shots.json`，替换为场景中唯一的相机名。在程序目录执行 `MVoxel.Cli.exe --render Lab shots.json`，其中 `Lab` 换为工程目录。三个 PNG 分别保留未降噪、内置降噪和 CPU 降噪的结果。

```json
[
  {"camera":"主相机","path":"out/raw.png","samples":128,"denoise":false},
  {"camera":"主相机","path":"out/fast.png","samples":128,"denoise":true},
  {"camera":"主相机","path":"out/oidn.png","samples":128,"oidn":true}
]
```

以原尺寸观察暗部颗粒、玻璃边缘、细小发光体和重复纹理。如果小灯或细线被抹掉，增加采样后再对比。OIDN 针对单张图像，无法保证连续帧间的稳定性。可搭配自适应采样，后者只在样本上限至少为 256 时生效。

## 连续运镜的时域降噪

为同一段运镜的相邻条目指定相同的 `temporalGroup`，并为每一帧开启 `oidn`。例如，在「玻璃透射对照」模板中让相机沿 X 轴小幅移动，第三帧换组切到侧面。按清单顺序一次渲染整段，不使用 `--resume`。初次尝试可以把分辨率设为 640×360。

```json
[
  {"camera":"主相机","path":"out/001.png","width":640,"height":360,"samples":64,"oidn":true,"temporalGroup":"slide","position":[0,15,52],"target":[0,9,0]},
  {"camera":"主相机","path":"out/002.png","width":640,"height":360,"samples":64,"oidn":true,"temporalGroup":"slide","position":[0.4,15,52],"target":[0.4,9,0]},
  {"camera":"主相机","path":"out/003.png","width":640,"height":360,"samples":64,"oidn":true,"temporalGroup":"side","position":[35,18,35],"target":[0,9,0]}
]
```

`position` 和 `target` 成对设置，分别为世界坐标中的相机位置和注视点。每个条目仍需指定工程中的相机。第一帧只做单帧 OIDN，后续帧可复用上一帧的线性颜色。组名区分大小写。省略组名、插入普通镜头、切换工程或相机、改变分辨率或视场角都会断开历史。历史只留在本次进程的内存中。剪切或跳帧时主动更换组名，即使镜头角度很接近。

MVoxel 从当前像素的首表面深度重建世界位置，投回前一帧。仅当深度、法线和表面底色相符时才插值历史颜色，并将结果限制在当前帧附近 3×3 像素的颜色范围内。天空、新露出的遮挡区域、大幅位移和强烈变色会跳过或减弱混合。静止表面的历史权重最高为 60%，开启有效景深后最高为 25%。

这适合静态场景中的平滑运镜。没有物体运动矢量，镜面反射、透明物体后的景物、细线和虚焦边缘仍可能闪烁或拖影。遇到这些情况，可移除 `temporalGroup` 单独出图对照。若要补一帧并保持前后一致，请从该组第一帧起重渲到新目录。

## 渲染顺序与资源

1. GPU 完成路径追踪。CPU 滤波仍需要支持 Vulkan 的显卡完成渲染。实时镜头不能使用 OIDN。
2. 从累积图读取曝光前的线性 HDR 颜色，交给 CPU 上的 RT 滤波器。只传颜色，忽略误差通道，保留超过 1 的高光。此镜头跳过内置快速降噪。
3. 设置时域组后，MVoxel 另外读取深度、法线和底色用于重投影。3840×2160 的连续帧额外需要约 348 MiB 的当前和历史数据，读回导引图时还需约 127 MiB 暂存空间。
4. 导出 PNG 时将结果送回临时 HDR 图，再执行显示后处理和 PNG 编码。导出 EXR 时直接写入线性降噪结果。滤波不改变源工程，也不会降低分辨率。

CPU 需要支持 SSE4.1。MVoxel 默认请求保留一个逻辑处理器的余量，最少使用一个线程，线程亲和性关闭。OIDN 工作区目标为 1024 MB，实际值可能更高。3840×2160 时，输入和输出两份 RGB 浮点数组合计约 190 MiB，另有设备、暂存和后处理开销。[OIDN 环境变量](https://www.openimagedenoise.org/documentation.html)可能覆盖设备参数。

缺少组件、版本不匹配或滤波失败时，当前镜头报错。请完整解压绿色包，检查系统的 Visual C++ x64 运行库，或在导出对话框中取消勾选“OIDN 降噪”。使用离线清单时，可以移除 `oidn` 后改用内置降噪。

## 个人构建与第三方许可

日常开发构建可不安装 OIDN。在仓库根目录执行以下命令可为 CLI Release 输出安装组件。

```powershell
.\tools\package-oidn.ps1 -Destination .\MVoxel.Cli\bin\Release\net10.0-windows\OIDN
```

脚本使用[官方 Windows x64 发行包](https://github.com/OpenImageDenoise/oidn/releases/download/v2.5.1/oidn-2.5.1.x64.windows.zip)。离线环境可预先放入 `构建/Dependencies/oidn-2.5.1.x64.windows.zip`，SHA-256 应为 `f11f91bc072a5e3a564515724cb72ab8fcfbc445c84a84c197ff9b16cc01396f`。

只分发原版 `OpenImageDenoise.dll`、`OpenImageDenoise_core.dll`、`OpenImageDenoise_device_cpu.dll` 和 `tbb12.dll`。OIDN 采用 Apache License 2.0。再分发请保留同目录下 `doc/LICENSE.txt`、`doc/third-party-programs.txt`、`doc/third-party-programs-oneTBB.txt`，按各组件的许可条件使用。更新 OIDN 时需同时复核脚本中的归档摘要、加载器中的四个 DLL 摘要及原生接口。

# OIDN 离线光追降噪

Windows x64 绿色版在 `Runtime/OIDN` 中附带 Intel Open Image Denoise 2.5.1 的 CPU 组件。普通渲染沿用原设置，只有在[离线渲染清单](../../automation/MCP.md#多工程无窗口渲染)中指定 `"oidn": true` 的镜头才加载这些组件。

## 用同一机位比较

准备一份已保存的工程，将下列清单存为 UTF-8 的 `shots.json`，替换为场景中唯一的相机名。在程序目录执行 `MVoxel.Cli.exe --render Lab shots.json`，其中 `Lab` 换为工程目录。三个 PNG 分别保留未降噪、内置降噪和 CPU 降噪的结果。

```json
[
  {"camera":"主相机","path":"out/raw.png","samples":128,"denoise":false},
  {"camera":"主相机","path":"out/fast.png","samples":128,"denoise":true},
  {"camera":"主相机","path":"out/oidn.png","samples":128,"oidn":true}
]
```

以原尺寸观察暗部颗粒、玻璃边缘、细小发光体和重复纹理。如果小灯或细线被抹掉，增加采样后再对比。OIDN 针对单张图像，无法保证连续帧间的稳定性。可搭配自适应采样，后者只在样本上限至少为 256 时生效。

## 渲染顺序与资源

1. GPU 完成路径追踪。CPU 滤波仍需要支持 Vulkan 的显卡完成渲染。实时镜头不能使用 OIDN。
2. 从累积图读取曝光前的线性 HDR 颜色，交给 CPU 上的 RT 滤波器。只传颜色，忽略误差通道，保留超过 1 的高光。此镜头跳过内置快速降噪。
3. 将结果送回临时 HDR 图，再执行原有显示后处理和 PNG 编码。滤波不改变源工程，也不会降低分辨率。

CPU 需要支持 SSE4.1。MVoxel 默认请求保留一个逻辑处理器的余量，最少使用一个线程，线程亲和性关闭。OIDN 工作区目标为 1024 MB，实际值可能更高。3840×2160 时，输入和输出两份 RGB 浮点数组合计约 190 MiB，另有设备、暂存和后处理开销。[OIDN 环境变量](https://www.openimagedenoise.org/documentation.html)可能覆盖设备参数。

缺少组件、版本不匹配或滤波失败时，当前镜头报错。请完整解压绿色包，检查系统的 Visual C++ x64 运行库，或移除清单里的 `oidn` 后改用内置降噪。若想同时保留原始图，请像示例一样给它单独的路径。

## 个人构建与第三方许可

日常开发构建可不安装 OIDN。在仓库根目录执行以下命令可为 CLI Release 输出安装组件。

```powershell
.\tools\package-oidn.ps1 -Destination .\MVoxel.Cli\bin\Release\net10.0-windows\OIDN
```

脚本使用[官方 Windows x64 发行包](https://github.com/OpenImageDenoise/oidn/releases/download/v2.5.1/oidn-2.5.1.x64.windows.zip)。离线环境可预先放入 `构建/Dependencies/oidn-2.5.1.x64.windows.zip`，SHA-256 应为 `f11f91bc072a5e3a564515724cb72ab8fcfbc445c84a84c197ff9b16cc01396f`。

只分发原版 `OpenImageDenoise.dll`、`OpenImageDenoise_core.dll`、`OpenImageDenoise_device_cpu.dll` 和 `tbb12.dll`。OIDN 采用 Apache License 2.0。再分发请保留同目录下 `doc/LICENSE.txt`、`doc/third-party-programs.txt`、`doc/third-party-programs-oneTBB.txt`，按各组件的许可条件使用。更新 OIDN 时需同时复核脚本中的归档摘要、加载器中的四个 DLL 摘要及原生接口。

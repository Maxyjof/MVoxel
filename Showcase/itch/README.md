# MVoxel 的 itch 主题素材

在 Edit theme 的 Images 面板预览。两套方案的 Background 均使用 Center、Fixed 和 Repeat None，按 1920 像素宽的桌面浏览器构图。

- A 保留蓝色标志横幅，背景选择 NightValley.png。
- B 横幅选择 CastleBanner.jpg，背景选择 StudioWings.jpg。城堡、雪松旅店和灯塔取自 2048 采样成图。

预览时检查左右裁切与正文重复图片，选定后再保存。

## 0.1.15 发布记录

[项目主页](https://maxyjof.itch.io/mvoxel) 使用 CastleBanner.jpg 和 NightValley.png，背景居中、固定、不重复。下载区提供 Windows x64 绿色版。正文开头说明 MagicaVoxel 双向 .vox 交换，配图对比在 MVoxel 内重新导入后的结果。相机示例的体素数不代表所有素材都能无损转换。

- [版本更新日志](https://maxyjof.itch.io/mvoxel/devlog/1887485/mvoxel-0115-indoor-lighting-gpu-startup-and-template-updates)
- [社区反馈与建议](https://itch.io/t/7841015/welcome-to-mvoxel-what-are-you-building-and-what-could-work-better)

## 0.1.16 发布记录

[项目主页](https://maxyjof.itch.io/mvoxel) 的 Windows 下载项已更新为 MVoxel-v0.1.16-win-x64.zip，旧版已隐藏并保留。本文对应的绿色版包含实时画笔、正交视图、体素表面格线偏好与启动修复。

- [更新日志与下载附件](https://maxyjof.itch.io/mvoxel/devlog/1887654/mvoxel-0116-live-brush-strokes-and-orthographic-views)
- 发布包 SHA-256 为 `7ea248abc610b320716b19c13bf1349151a3e6a488c3ccb1932de4167f2ef921`。

## 0.1.19 发布记录

[项目主页](https://maxyjof.itch.io/mvoxel) 的 Windows 下载区只列出 MVoxel-v0.1.19-win-x64.zip。已删除 itch.io 上的 0.1.16。此次英文日志合并介绍 0.1.17 至 0.1.19 的动画轨道、方块海、绘制工具和撤销改动。

- [更新日志与下载附件](https://maxyjof.itch.io/mvoxel/devlog/1887789/mvoxel-0119-box-tools-animation-tracks-and-voxel-waves)
- 绿色版为 66,623,700 字节。本地与浏览器上传前的 SHA-256 均为 `01e2625dfb7a275b3374d70c729b4159135fb882b6213ea8f45de017e94b1bba`。

## 0.1.20 发布记录

[项目主页](https://maxyjof.itch.io/mvoxel) 下载区只保留 MVoxel-v0.1.20-win-x64.zip，确认新版公开后已删除线上 0.1.19。[英文日志](https://maxyjof.itch.io/mvoxel/devlog/1887871/mvoxel-0120-undo-after-a-brush-stroke) 已发布并核对正文和附件。

- 通过 Kimi WebBridge 2.0.44 的 upload 直接上传。绿色包 66,745,655 字节，本地 SHA-256 为 `8812e47d8819032b221b1716e6060fbf4615757da4acbbadf594779b1a73ea82`。
- 解压交付包，使用随包 MCP 在 MorningBathFinal 副本的青瓷砖与石地面上连续画三笔，格数依次为 134110、134123、134141、134163。撤销三次再重做三次，格数逐步吻合。预览中撤销未修改历史。框选填充、框选擦除和直线分别撤销成功。未复现原闪退，未覆盖实体键盘长按及松手同帧按键。

## 0.1.21 发布记录

[项目主页](https://maxyjof.itch.io/mvoxel) 只列出 MVoxel-v0.1.21-win-x64.zip。核对新版可见后删除了线上 0.1.20。[英文开发日志](https://maxyjof.itch.io/mvoxel/devlog/1887910/mvoxel-0121-build-and-animate-a-model-in-one-mcp-batch) 已发布，附件为同版 ZIP。逐篇检查此前七篇日志，移除了 0.1.19 和 0.1.20 的问题征集段落。

- 绿色版为 66,802,419 字节，本地 SHA-256 为 `ef803d022f82c2ef90f39f1f3dfd30a522f578bcec08a3d978c95979d941b048`。
- 使用交付包自带 MCP 操作 MorningBathFinal 副本。完整与精简模式分别列出 164、46 个工具。画笔拖动增加 5 格，虚拟 Ctrl+Z 恢复原计数。再次拖动后用 Shift 原路擦除，连续两次 Ctrl+Z 恢复至 134110 格。窗口截图、控件定位和中文层级搜索都已实测。
- 创建 3×3×3 空心模型，预览及提交均为 26 格。批量改两格并撤销，核对中心为空、角格颜色和材质槽 301。创建片段，在 0、30 帧打位置关键帧，第 15 帧采样 [15,0,0]。
- 首包发现撤销后局部坐标无效、系统临时目录拒绝写入导致历史记录异常退出。修正后重新打包并重复上述操作成功，未确认与早先用户绘制闪退同源。未遍历所有命令、平台对话框或设备配置。

## 后续发布

确认新版 Windows 绿色版已出现在公开下载区后，直接删除 itch.io 上的旧版绿色包。发布日志只附新版 ZIP，再核对主页、日志正文和附件。本地继续保留最近三个版本。

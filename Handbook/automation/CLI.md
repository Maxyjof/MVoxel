# 用 CLI 操作隐藏的 MVoxel

Windows 绿色版解压后，在含有 MVoxel.Cli.exe 的可写目录打开 PowerShell。下例在一个新的示例工程上操作，输出文件名请勿重复。

```powershell
$cli = ".\MVoxel.Cli.exe"
& $cli --create-project .\Pilot Pilot Humanoid
& $cli --headless .\Pilot --size 1440x900 --screenshot .\界面.png
& $cli --headless .\Pilot --screenshot .\成图.png --view --width 1280 --height 720
& $cli --headless .\Pilot --size 1440x900 --record .\下蹲.mp4 --clip 骨盆 --fps 30
```

## 选择运行方式

- 查模板、读磁盘工程、构建场景、运行离线脚本和清单渲染，直接用原命令。用 `--help` 看列表。
- `--headless <项目目录>` 在后台启动真实编辑器。独立的控制端点、临时配置与日志不会替换桌面窗口的端点和布局。需要 Windows 图形环境和 Vulkan 驱动。界面默认 1920×1080，`--size 宽x高` 放在工程后面，范围 320×240 到 8192×8192。过小的界面可能放不下所有面板。
- 需要指定截图界面语言时，在工程和可选的尺寸后加 `--language en` 或 `--language zh`，只影响当前隐藏会话。
- 省略 `--headless` 时，编辑器命令连接已运行的窗口。分目录部署可在前面加 `--editor-directory D:\MVoxel`。
- 需要多轮查看和调整时，将 MCP 客户端的程序设为 MVoxel.Cli.exe，参数设为 `--headless D:\Scenes\Pilot --mcp`，保持标准输入打开。结束输入会关闭专属进程。调用 `editor.status` 查看 headless、windowVisible、clientWidth、clientHeight 和 projectBusy。
- 隐藏进程与桌面共享项目文件和已安装插件。避免同时编辑同一项目。场景编辑要在会话结束前调用 `editor.saveProject`。时间轴、动画和模型等按各工具的保存规则处理。[材质修改](材质.md)等直接写盘的操作即时生效。命令失败、进程退出都不会回滚已经写出的文件，建议先用副本。

## AI 发现工具并批量操作

```powershell
& $cli --tools
& $cli --tools rig.
& $cli --headless .\Pilot --call editor.commands '{"prefix":"clip.","limit":10}'
& $cli --headless .\Pilot --batch '[
  {"name":"scene.select","arguments":{"name":"骨盆"}},
  {"name":"clip.seek","arguments":{"name":"骨盆","frame":30}},
  {"name":"editor.captureWindow","arguments":{"path":"姿势.png"}}
]'
```

`--tools` 返回工具名、说明和参数结构。单次调用的参数对象和批处理数组都可以直接传 UTF-8 JSON 文件名或用 `-` 读标准输入。批处理的 1–256 步共享同一个编辑器，按行输出 JSON。用 `{"$ref":"0.id"}` 引用第 0 步结果中的 id。先检查工具名与步骤结构，执行时遇错停止。查看 ok 和退出码，也要检查结果内的 changed、queued 和 pendingDialog。撤销覆盖资产时需先判断警告，再在同一会话中用 editor.answerDialog 确认或取消。不要默认接受所有确认框。

工具没有直接覆盖的界面操作，可结合 [ui.inspect、ui.input 和文件选择队列](MCP.md) 操作。隐藏模式不读取桌面颜色，不操作系统对话框，也不能代替外部程序。

## 截图与录像

默认抓取编辑器客户区，不含系统标题栏和其他程序。`--view` 只输出渲染画面，默认实时 1920×1080，支持 `--camera 名称`、`--width`、`--height`。加 `--samples 128` 使用路径追踪，可将静帧保存为 EXR。

录像为无声 H.264 MP4，要求宽高为偶数，使用内置编码器。默认 90 帧、30 fps。先写临时 PNG，再编码，请为长片预留空间。未指定逐帧来源时按目标帧率抓取，机器较慢时不丢帧，成片与实际操作可能不同速。

- `--clip 骨盆` 逐帧显示指定根对象绑定的动作，只用于隐藏编辑器的界面画面。省略帧数会录到片段末帧。
- `--timeline Animations/Shot.mvtimeline.json --frame 10 --frames 60 --fps 30` 从 Assets 下的时间轴第 10 帧开始，每帧前进一个源帧。帧率控制成片播放速度。截图只需指定起始帧。
- `--events actions.json` 在隐藏录制期间按输出帧号触发编辑器命令。文件示例为 `[{"frame":0,"commandId":"scene.select","arguments":{"name":"骨盆"}}]`。界面输入可能持续多个编辑器刷新帧，需为操作留时间。

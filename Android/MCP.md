# Android 编辑器调试接口

仅 Debug 变体在编辑器活动期间动态注册广播，要求发送者持有系统 DUMP 权限。Release 的 MobileMcp 为空实现，不注册接收器。使用获授权的 ADB 连接，在独立项目副本上操作。以下示例针对单台设备，多台设备时给 adb 添加 -s 选择目标。

这是应用内 MCP 工具的 Android 广播传输，公开 editor.exec。没有常驻网络端口。命令会直接作用于编辑器，单指手势从窗口根视图分发。保持编辑器前台可见，打开弹窗时使用 window=true 在弹窗内定位，操作视口前先关闭弹窗。触摸返回 handled 仅表示事件已分发，请在界面刷新后查询状态或查看截图。

## 直接调用

```powershell
adb shell am broadcast -p io.mvoxel.mobile -a io.mvoxel.mobile.MCP --es command status
```

控件定位使用当前语言的名称。可用 status 获取 controls 列表。英文界面示例为 `click --es text Animate` 和 `input --es text Frame --es value 15`。简体中文界面示例如下。

保留上面的命令前缀，用下表内容替换最后一个 status。坐标在 0 到 1 之间，原点位于视口左上，横向向右、纵向向下。添加 `--ez window true` 可让 tap 或 swipe 相对整个应用窗口定位。

| 操作 | 命令尾部 |
| --- | --- |
| 查询视口像素范围、相机、体素数、部件、当前帧和可见控件 | status 或 studio |
| 新建领航员、方块或空白，分别传 0、1、2，会替换当前草稿 | template --ei index 0 --ez confirm true |
| 在当前选择下新增部件 | child --es name Helmet |
| 点击当前窗口（含编辑器弹窗）内文字或辅助名称匹配的首个可见按钮 | click --es text 建模 |
| 按辅助名称替换可见输入框的内容并完成编辑 | input --es text 当前帧 --es value 15 |
| 点击视口中心 | tap --ef x 0.5 --ef y 0.5 |
| 在视口拖动 | swipe --ef x 0.5 --ef y 0.5 --ef toX 0.65 --ef toY 0.4 |
| 双指围绕视口中心缩放，比例 0.25 到 4 | pinch --ef scale 1.5 |
| 保存当前窗口截图（有编辑器弹窗时仅截弹窗）到 cache/mcp.png | capture |
| 导出无辅助线的视口图到 cache/render.png，最多 4194304 像素 | render --ei width 1280 --ei height 720 |
| 按当前工程快照导出无声 H.264 动画 | video --ei width 1920 --ei height 1080 |
| 查询编码进度，completed 后读取 cache/animation.mp4 | videoStatus |
| 导出当前姿势为原生静态模型到 cache/export.mvmodel | export |
| 读取 cache/import.mvmodel 并替换当前模型，先保存项目 | import --ez confirm true |

调试文件名固定在应用私有缓存中，重复操作覆盖同名文件。capture 优先取编辑器活动弹窗，否则截取当前 Activity 主窗口，不含系统状态栏和输入法。video 需偶数宽高，最多 4194304 像素，同时只接受一次编码。编码完成前不要读取文件。模型交换使用编辑器本身的读写逻辑，遵守单模型格式和容量限制，静态模型不包含动画和绑定。

PowerShell 7.4 及以上可直接保留二进制输出。以下命令将调试截图取到电脑。

```powershell
adb exec-out run-as io.mvoxel.mobile cat cache/mcp.png > mcp.png
```

静态模型可用同样方式读取 cache/export.mvmodel。导入前可在设备应用沙盒中用 `adb shell run-as io.mvoxel.mobile cp cache/export.mvmodel cache/import.mvmodel` 准备副本。

## JSON-RPC

也可将完整 JSON 请求编码为 UTF-8 后用标准 Base64 传给广播的 rpc 字符串字段，替代 command 及其他字段。返回值在广播的 data 中，成功时 result 为 0。支持 initialize、notifications/initialized、ping、tools/list 与 tools/call，单条 Base64 请求不超过 32768 个字符。

```powershell
$request = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"editor.exec","arguments":{"commandId":"status","arguments":{}}}}'
$payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($request))
adb shell am broadcast -p io.mvoxel.mobile -a io.mvoxel.mobile.MCP --es rpc $payload
```

若广播没有返回 data，先核对包名、Debug 变体和编辑器前台状态。status 应返回窗口宽高与当前体素数。不要把空响应当成成功。

# MVoxel MCP 操作指南

若希望 AI 独立启动后台编辑器，请先看[隐藏模式、截图、录屏和 CLI 批处理](CLI.md)。共享材质的参数见[材质读写](材质.md)。

启动 MVoxel，再把同目录的 `MVoxel.Cli.exe` 配置为 MCP stdio 程序，参数用 `--mcp`。跨目录连接时用 `--editor-directory "D:\MVoxel" --mcp`，目录换成当前 MVoxel.exe 所在目录。多个编辑器并行工作时使用不同便携目录，先用 `editor.status` 看进程号和项目名。改动直接作用于该编辑器，批量修改前建议使用项目副本。

完整模式用 `tools/list` 获取工具及参数。客户端工具数量受限时加 `--compact`，用 `editor.commands` 查询，再通过 `editor.exec` 调用。例如查询 `{"prefix":"clip.","limit":10,"offset":0}`，再调用 `{"commandId":"clip.list","arguments":{}}`。可按 category 分类或用 query 搜索编号、标题和描述。离线 project.info 读取磁盘项目，当前编辑器的同名命令从 editor.exec 进入。

## 摆姿、建模与布光

- 使用 `editor.captureView` 时可同时指定 width、height。切帧后若管线仍持有不同尺寸的旧视口图像，截图会等待请求尺寸就绪。以 `editor.captureStatus` 返回的 completed 和 metadata 中的宽高为准；超时请核查当前渲染状态。
- 用 scene.select 选择对象，选择角色任一部件均显示所属完整骨架。用 `rig.display {"name":"夹爪","enabled":false}` 关闭辅助线。切换对象不保留上一条链。
- 在「机械臂工作台」调用 `rig.inspect {"name":"夹爪"}`。用 `rig.solve {"name":"夹爪","target":[12,10,0],"pole":[-18,40,0]}` 预览坐标，增加 `"commit":true` 应用。选择动画片段后用 `clip.onionSkin {"enabled":true,"gap":2}` 叠加前后帧枢轴。
- `model.modifiers.set {"name":"待抓工件","items":[{"kind":"array","axis":"Z","count":3,"gap":1},{"kind":"mirror","axis":"X"}]}` 替换堆栈。`model.modifiers.get` 按同一名称查询源与结果。传空 items 清空。
- 在星港领航员上用 `rig.solve {"name":"左手","target":[37,77,5],"pole":[32,44,3],"keyframe":true,"frame":24,"commit":true}` 保存 IK 目标与弯向。用 `rig.inspect {"name":"左手","frame":12}` 查询中间姿势，用 `clip.seek {"name":"骨盆","frame":24}` 预览。多个角色同名时用 id 替换 name。
- 对已有片段用 `rig.contact {"name":"夹爪","from":0,"to":10,"pole":[-18,40,0],"commit":true}` 锁定末端，用 `rig.contacts {"name":"夹爪","frame":10}` 查看实际姿势。
- `clip.retarget` 传源对象 id 和独立目标层级 targetId，先检查预览映射。指定 preview=false、bind=true 生成并绑定新片段。接触区间和物理骨骼链会随对象映射，scaleBones=true 按骨长调整子节点位置轨。体素快照暂不支持复用。
- 在 Humanoid 模板选中骨盆，`rig.skeleton {"enabled":true}` 显示全身。用 `rig.humanoid {"name":"骨盆"}` 检查命名和层级，传 detachedOnly=true 可保护已有父级。核对 ready 与 mapping 后加 commit=true 绑定。
- 在星港领航员上用 `rig.fullSkin {"name":"骨盆","radius":5,"from":0,"to":30,"step":5}` 查看权重统计。加 commit=true 烘焙独立副本。单体模型用 name 指向模型并提供 rootName。
- `rig.fullSkin {"name":"骨盆","op":"get"}` 返回首格 center 及 shares。op=paint 传该 center、boneId、weight 与 brush=0–12。bind 保存驱动和半径，erase 局部恢复，clear 清空手绘。写入均需 commit=true。
- `clip.library {"op":"save","name":"骨盆","asset":"Landing"}` 收藏层级动作，op=list 查看。op=apply 时提供 asset 和 targetId 先检查映射，再加 preview=false、bind=true 保存。体素快照不能入库。
- `rig.dynamics` 支持 preset=hair、ponytail、ribbon。指定碰撞模型后加 collision=surface 扫掠关节路径。segmentRadius=1–4 时整段参与碰撞。`cloth.bake` 可用 selfCollision=true 开启自碰撞；提供碰撞体后用 surfaceCollision=true 增加边和面采样。动画预览光照由 probe.fit 的 previewBake 查看，停止后回落静态结果。
- 在静止姿势用 `rig.skin {"name":"左手","radius":6,"commit":true}` 打开两骨自动权重，半径 0 切回刚性。选中左手后用 `rig.paint {"name":"左手","lower":true,"center":[21,55,-2],"radius":2,"weight":0.65,"heat":true,"commit":true}` 绘制。用 op=get 查询，erase 恢复自动，clear 清空手绘。两骨笔刷的 strength 取 0–1，默认 1。soft=true 启用柔边。
- `rig.dynamics {"name":"上臂","frames":60,"gravity":90,"wind":55}` 预览非分叉链。用 `cloth.bake {"name":"Flag","frames":30,"wind":60,"gravity":40,"cape":true}` 检查 XY 平面矩形布片。两条命令均需 commit=true 才生成片段。物理骨骼可用 colliderName 或 colliderId 指定一个随位置轨平移的碰撞盒，返回 bodyContacts 和 movingCollider。布料可用 rootName 或 rootId 指定带位置轨或格旋转轨的根，另设 colliderName 或 colliderId 并开启 colliderFollowsRoot 可让碰撞模型和挂点一起转身。
- `light.set {"name":"Lamp","shape":"Point","range":16,"intensity":240}` 为已有对象设置点光。自动烘焙完成后查询 probe.fit 的 lastBake。
- `model.modifiers.set {"name":"墙","items":[{"kind":"difference","operandName":"工具"}]}` 跟随工具堆栈挖孔，intersection 取交集。可嵌套，禁止循环引用。只取源体素时在布尔项中加 `"useStack":false`。用 `model.modifiers.apply {"name":"墙"}` 烘焙并清空堆栈，空结果需显式 confirmEmpty=true。
- `material.presets` 列出可用预设。`material.createPreset {"preset":"frosted-glass","path":"Materials/Frost.material"}` 新建磨砂玻璃，路径相对 Assets。
- 在「探针 GI 中庭」使用 `probe.fit {"padding":3}` 预览覆盖范围和射线数，附加 `"commit":true` 应用。多个探针时指定 id 或 name。

## 预览与导出降噪配置

打开项目后，使用 `editor.exec` 调用 `render.denoise`。默认目标 `preview` 是项目渲染窗口，`export` 是项目静帧和视频导出配置。只传目标即可查询，修改参数会保存到当前项目。以下请求各自独立执行。

```json
{"commandId":"render.denoise","arguments":{"target":"preview","pathTracing":true,"maxSamples":128,"denoise":true,"strength":0.65,"oidn":true,"backend":"Auto","blend":1,"trigger":"Progressive","startSamples":32,"interval":32}}
```

```json
{"commandId":"render.denoise","arguments":{"target":"export","pathTracing":true,"maxSamples":256,"oidn":true,"blend":0.9}}
```

两种目标都接受 `maxSamples`（16–16384）、`pathTracing`、`denoise`（快速降噪）、`strength`（快速降噪强度，0–1）、`oidn` 和 `blend`（OIDN 混合比例，0 为原图，1 为完全降噪）。开启 OIDN 后，预览累积期间可以使用快速降噪，静帧导出跳过快速降噪。

`backend` 指定 OIDN 设备，接受 `Auto`（优先 GPU）、`Cpu`、`Cuda`、`Hip`、`Sycl`，忽略大小写。指定 GPU 不可用时会尝试 CPU。处理完成后查看 `preview.actualBackend` 和 `preview.fallback`，确认实际设备和回退原因。在 `render.settings.get` 和 `render.effectiveSettings` 的结果中，`oidnBackend` 表示降噪设备偏好，`backend` 仍表示渲染后端。

预览专用的 `trigger` 接受 `Final`（采样结束）、`Progressive`（从 `startSamples` 开始、每隔 `interval` 个样本）或 `Manual`（手动）。起始样本数和间隔均为 1–16384 的整数。先用 `ui.setCenterTab` 切到 `render`，启用路径追踪和 OIDN，再请求立即处理并查看分屏。

```json
{"commandId":"render.denoise","arguments":{"now":true,"view":"split","split":0.5}}
```

`view` 可选 `original`、`result` 或 `split`，`split` 为分隔线相对位置（0.02–0.98）。只切换显示或移动分隔线不会修改项目配置。发送空参数 `{}` 后检查返回的 `preview` 状态。`requested` 表示等待处理，`running` 表示后台处理中，`error` 为失败原因。确认 `ready=true` 后再截图。渐进模式下 `samples` 是预览图的采样数，可能落后于正在累积的 `accumulated`。要取最终结果，请等待 `samples` 达到 `maxSamples`。

## 编辑器静帧导出

在已打开的项目中用 `editor.exec` 配置当前相机的导出对话框。下面的请求会显示窗口，便于确认出图设置。

```json
{"commandId":"render.exportDialog","arguments":{"format":"exr","oidn":true,"samples":32,"width":1280,"height":720,"visible":true}}
```

再次调用同一命令，传入 `{"submit":true}` 即可按当前设置排队。返回的 `path` 是项目 `Assets/Exports` 下的预定路径。用空参数 `{}` 查看当前设置、等待数量 `queued`、正在导出的 `activePath`、暂停标志 `paused` 和状态栏 `status`。提交成功仅表示进入队列，交付前请确认已生成文件。

默认继承项目静帧导出配置。传入 `oidn`、`backend`、`blend`、`strength`、`samples`、`pathTracing` 或 `denoise` 会产生会话临时覆盖，返回 `overrides` 表明是否启用。传 `{"reset":true}` 恢复继承，格式和尺寸仍保留。同一次请求设置新的临时参数时，先恢复继承再应用新值。`lastExportBackend` 和 `lastExportFallback` 表示上次导出的降噪设备和回退原因，提交新任务时不能用它们判断新任务的结果。

格式可选 `png` 或 `exr`，采样上限为 16–16384。自定义尺寸需同时提供宽和高，各为 16–8192 像素。其余参数按需修改。要导出未降噪的光追 PNG 作为对照，可传入 `{"format":"png","pathTracing":true,"denoise":false,"oidn":false,"submit":true}`。

## MP4 视频降噪与时域稳定

先在项目导出配置中设置视频降噪，再调用 `video.export`。以下示例使用当前时间轴，输出路径应为不存在的 MP4 文件，宽高需为偶数。通过 `editor.exec` 依次传入下面三个请求。

```json
{"commandId":"render.denoise","arguments":{"target":"export","backend":"Auto","maxSamples":32,"blend":1,"videoOidn":true,"videoTemporal":true,"historyWeight":0.5}}
```

```json
{"commandId":"video.export","arguments":{"path":"D:/Shots/street.mp4","frameRate":30}}
```

```json
{"commandId":"video.status","arguments":{"path":"D:/Shots/street.mp4"}}
```

仅 `target=export` 接受视频参数。`videoOidn` 独立于静帧 `oidn`，开启后视频使用光追和逐帧 OIDN。两者共用项目级 `backend`、`maxSamples`、`blend`，视频不读取静帧对话框的临时参数。`videoTemporal` 在视频 OIDN 启用时允许复用有效历史。`historyWeight` 的范围为 0–0.9，0 禁用历史混合。运动边缘出现残影时，先调低此值。

按路径查询返回 `export`，省略路径返回 `exports` 数组。每项包含 `oidn`、`temporal`、`historyWeight`、`requestedBackend`、`actualBackend`、`fallback` 和计数 `denoisedFrames`、`temporalFrames`。首帧没有历史，切换相机等情况也会中断复用，因此两个计数可以不同。等待 `phase=completed` 再使用成片，若为 `failed` 或 `canceled` 请查看 `message`。

## 视频镜头、混音与续渲

在 Windows 编辑器或隐藏编辑器中用 `editor.exec` 调用 `video.film`。空参数查询当前项目的 `film` 和 `budget`。修改会保存到项目，后续 `video.export` 入队时取一份快照。省略的字段保持原值，`grade` 按字段更新，`shots` 和 `audio` 各自整体替换，传空数组可清除。先查询并保存现有配置。

```json
{"commandId":"video.film","arguments":{}}
```

假设源时间轴为 24 帧/秒、至少 3 秒。用 `scene.list` 找到两个可用相机对象的 ID，替换示例中的占位值，音频路径换成项目 Assets 中的实际文件。以下设置先拍远景，第 2 秒开始推向近景，同时播放音效，半秒后抵达近景。

```json
{
  "commandId": "video.film",
  "arguments": {
    "shots": [
      {"cameraId":"WIDE_CAMERA_ID","startFrame":0,"transitionFrames":0},
      {"cameraId":"CLOSE_CAMERA_ID","startFrame":48,"transitionFrames":12}
    ],
    "audio": [
      {"asset":"Assets/Audio/bed.wav","role":"Music","loop":true,"gain":0.35,"fadeOutSeconds":0.5},
      {"asset":"Assets/Audio/bell.wav","role":"Effect","startSeconds":2,"gain":0.8}
    ],
    "shutter":180,
    "grade":{"enabled":true,"temperature":0.1,"vignette":0.15},
    "encoder":"Auto","budgetMiB":0,"keepFrames":true,"resumeDirectory":""
  }
}
```

- **镜头**　`startFrame` 按源时间轴计数，从 0 开始，不能重复。首个镜头之前使用当前渲染相机。`transitionFrames` 为 0 时硬切，否则从起始帧开始平滑推移。两者之和必须小于下个起点和时间轴总帧数。
- **音轨**　最多 64 条。`role` 为 `Music`、`Voice` 或 `Effect`。`asset` 使用以 `Assets/` 开头的工程相对路径，支持 WAV，系统可解码时也支持 MP3、M4A、AAC 和 FLAC。`startSeconds` 是入场时间，`trimSeconds` 是素材起点。`durationSeconds` 为 0 时播到素材末尾，`loop` 打开后循环到片尾。`fadeInSeconds` 和 `fadeOutSeconds` 控制淡入淡出。时间范围 0–86400 秒，`gain` 为 0–4 的线性增益，1 保持原音量。`muted` 可静音。导出混成一条 48 kHz 立体声 AAC 音轨。
- **运动模糊**　`shutter` 为 0–360 度，0 关闭，180 近似半帧曝光。非零会启用路径追踪，可独立于视频 OIDN 使用。运动方向取自相机和刚性体素对象。首帧、硬切和续渲后需要重建历史。
- **镜头覆盖**　`grade.overrideFocalLength` 启用后用 `focalLength`（1–500 mm）和 `sensorWidth`（1–100 mm）覆盖各镜头透视视角。`overrideFocus` 启用后使用 `focusDistance`（1–512）和 `apertureRadius`（0–1，正值启用光追）。两项独立于调色开关。
- **SDR 调色**　`grade.enabled` 控制调色。`exposure` 为 −4 至 4 EV，`contrast` 为 0.5–2，`saturation` 为 0–2，`temperature`、`tint`、`shadows`、`highlights` 为 −1 至 1，`vignette` 为 0–1。
- **编码和显存**　`encoder` 可设 `Auto`（硬编失败后尝试软件）、`Hardware` 或 `Software`（强制指定方式）。`budgetMiB` 默认 0，仅提示。设为 1–1048576 的整数后，单次导出估算超限时不入队。返回的 `budget` 包含 `estimatedMiB`、`availableMiB`（驱动未报告时为空）、`limitMiB`、`overLimit`、`lowMemory` 和额外的系统内存估算 `temporalRamMiB`。估算不限制驱动实际分配。

按上节调用 `video.export` 和 `video.status`。状态中的 `encoder` 和 `actualEncoder` 分别为所选和实际编码方式，`audioTracks` 是参与混音的源轨数，`motionBlurFrames` 统计使用运动模糊的帧，`reusedFrames` 统计从旧序列复用的帧。`keepFrames` 决定成功后是否保留 PNG，中断后已生成的帧会保留。

续渲时，将以下目录换成上次状态返回的 `framesDirectory`，保持版本、场景、时间轴、镜头、分辨率、帧率和画面设置一致。然后再次调用 `video.export`，使用尚不存在的 MP4 路径。MVoxel 读取原目录的清单和逐帧校验记录，复制有效 PNG 到新目录，补渲损坏或缺失的帧。完整序列直接编码，可更换编码方式或音轨。开始其他任务前用 `{"commandId":"video.film","arguments":{"resumeDirectory":""}}` 清除续渲来源。

```json
{"commandId":"video.film","arguments":{"resumeDirectory":"D:/Shots/previous-frames","encoder":"Software"}}
```

## 多工程无窗口渲染

需要按优先级执行多个清单、重启后继续或保持后台等待时，参阅[持久渲染队列](任务队列.md)。

需要支持 Vulkan 的 GPU。把下列数组保存为 UTF-8 的 shots.json。把相机名换成启动场景里唯一的、启用了相机组件的对象名称。输出不会覆盖已有文件。

```json
[
  {"camera":"Studio","path":"out/glass.png","width":1280,"height":720,"samples":512},
  {"camera":"Studio","path":"out/preview.png","pathTracing":false},
  {"camera":"Studio","path":"out/composite.exr","samples":256},
  {"project":"Dock","camera":"Dock 07","path":"out/dock.png","samples":2048,"reserveMiB":512}
]
```

```powershell
.\MVoxel.Cli.exe --render Lab shots.json
.\MVoxel.Cli.exe --render-status
```

命令行默认项目 Lab 相对当前工作目录。清单中的 project 和 path 相对清单目录，也可用绝对路径。默认光追、降噪开启、1280×720、128 采样，可设 denoise 为 false。宽高各 16–8192，采样 1–16384。可在光追镜头中加入 `"adaptiveSampling":true` 开启自适应采样，默认关闭。按数组顺序执行，相邻同工程镜头复用场景与管线。命令逐行输出 JSON，出错停止，保留已完成图片。

- 读磁盘启动场景，按静态相机出 PNG 或 EXR。没有编辑器窗口、时间轴播放或未保存修改。烘焙探针、动态天气时间和交互预览可能与编辑器不同。需要指定时间轴帧或查看未保存现场时，用 editor.captureView。需要带面板的截图时，用 editor.snapshot。
- 同一 Windows 会话的离线渲染进程共用一个 GPU 槽位。脚本、诊断和工程生成可另起进程。编辑器及其他程序不受此锁控制。多个清单可并发提交，不保证先后顺序。
- 支持 VK_EXT_memory_budget 时，按本地堆预算扣减使用量，结合分辨率、体素数和额外预留 reserveMiB（默认 256）估算。预算不足让出槽位，间隔两秒重新排队。显存等待约五分钟、单次排队两小时超时。不支持时仅串行，availableMiB 为 null。估算不能保证分配成功，不自动降低画质。
- 在另一个终端用 --render-status 或 MCP 的 `render.status`（无参数）查询同一份程序目录下的离线作业。绿色包的任务状态位于 MVoxelData/Temp/RenderJobs。不同解压目录的程序仍共用 GPU 槽位，各自显示本目录的任务。queued 表示等待槽位，loading 表示读工程，waitingForMemory 时可根据 availableMiB 和 neededMiB 改排轻量工作。rendering 包含管线准备，开始采样后约每秒更新 samples。index 从 0 开始。进程退出后条目消失，完成情况以命令输出的 completed、skipped、failed 和退出码为准。

自适应采样只对上限至少 256 的路径追踪生效。render.settings.set 和 editor.captureView 均支持 adaptiveSampling，后者只覆盖本次截图。editor.captureStatus 返回实际启用状态。samples 是全图进度，每像素正式样本数可为上限的一半、四分之三或全额。

光追镜头可设 `"oidn":true` 使用 [Intel Open Image Denoise](../engineering/rendering/OIDN.md)。它优先于 denoise，只在最终出图时执行。实时镜头不支持此项。

### 多通道 EXR

离线清单与 `editor.captureView` 按 path 的扩展名选择格式。实时只支持 PNG，光追支持 PNG 与 EXR。要取动画中的一帧，可传 `{"path":"D:/Shots/pose-024.exr","timelineFrame":24,"width":1920,"height":1080,"samples":256}`，再用同一路径查询 `editor.captureStatus`。输出目录应有足够的可用空间，已有文件不会被覆盖。

EXR 主图保存线性 RGB，不应用显示用降噪、辉光或色调映射。另有 Albedo.R/G/B、Normal.X/Y/Z、Z 和 StdError。仅离线清单可加 `"oidn":true`，额外保存线性 Denoised.R/G/B，保留原始 RGB。通道含义与占用空间见[资产与渲染](../../MVoxel/Editor/Guide/Docs/参考资料/资产与渲染.md)。

### 从未完成的镜头继续

从第一次出图就使用以下命令，中断后重复执行。未完成的镜头从头采样。

```powershell
.\MVoxel.Cli.exe --render Lab shots.json --resume
```

每张成图旁会生成完成记录，例如 `glass.png.mvoxel.json`。再次执行时会核对渲染程序构建、镜头参数（允许调整 reserveMiB）、工程路径及内容、PNG 或 EXR 内容。匹配的镜头输出 `skipped`，保留原图和清单序号。全部匹配时无需排队使用 GPU。可修正失败镜头的相机名后重试。

- 将图片和清单放在各工程的 Assets 之外。校验会读取 Project.mvoxproj、项目设置和整个 Assets，未使用的资产有改动也会影响校验。Assets 内的链接文件和目录不支持续做。排队和渲染期间请保持工程、图片与记录不变。
- 缺少图片或记录中的任一个、校验不符时会停止。换用新的输出路径，或将旧图片和记录一同移到备份目录再重试。记录含本机绝对路径，对外分享成图时只需发送图片。
- 不带 `--resume` 时不会写入完成记录，已有输出仍会阻止执行。此时重试可从清单中移除已完成条目。

## 批量出图前检查工程

离线命令直接读取磁盘，无需启动编辑器。把以下脚本分别保存为 UTF-8 文本。用你的工程目录替换 Robot。

- stats.js 打印工程规模，便于给镜头归档。

```js
console.log(mvoxel.projectName, mvoxel.sceneObjectCount, mvoxel.voxelCount)
```

- stats.lua 同时列出启用的插件数量。

```lua
print(mvoxel.projectName, mvoxel.sceneObjectCount, mvoxel.voxelCount, mvoxel.enabledPluginCount)
```

```powershell
.\MVoxel.Cli.exe --run-script Robot stats.js
.\MVoxel.Cli.exe --run-script Robot stats.lua Scenes/主场景.mvox
.\MVoxel.Cli.exe --plugin-diagnostics Robot --json
```

场景路径相对 Assets，省略时读取默认主场景。脚本使用单次只读环境，执行限时 5 秒，选中数为零。体素数按模型组件求和，重叠位置不去重。结果中的 success 表示执行是否成功，lines 是日志。插件诊断返回 JSON 数组，不加载插件代码。

已打开的动画可用 MCP 调用 `clip.completeLoop`，参数如 `{"name":"Pip"}`。先用 `clip.get` 确认绑定和长度。只为第 0 帧有键、末帧缺键的轨道复制完整姿势键，写入片段资产。撤销前用 `editor.pendingDialog` 核对文件覆盖提示。

## 不启动窗口，用 CLI 组装原生场景

把以下内容保存为 UTF-8 的 arm.json，运行 `MVoxel.Cli.exe --build-scene arm.json Robot`。也可用 `-` 代替输入文件，从标准输入读取 JSON。目标必须是新目录。命令直接写入可编辑的主场景，返回项目路径、对象数和体素数。打开 Robot 可继续摆姿势。

```json
{"objects":[
  {"name":"Body","pivot":[0,2,0],"cells":[{"at":[-2,0,-1],"to":[2,4,1],"rgba":[34,110,150]}]},
  {"name":"Arm","parent":"Body","pivot":[3,3,0],"cells":[{"at":[3,0,0],"to":[3,3,0],"rgba":[248,175,48]}]},
  {"name":"Hand","parent":"Arm","pivot":[3,0,0],"cells":[{"at":[3,-1,0],"rgba":[249,233,196]}]}
]}
```

每个对象名称唯一，父对象排在子对象之前。pivot 是枢轴所在的格子，默认原点。at、to 是整数世界坐标，包含两端，省略 to 只写一格。后写覆盖先写。rgba 接受 RGB 或 RGBA 字节，可选 slot 和 flags 保存材质槽号及标记。材质资产需另行绑定。

批量准备可直接用 --create-project、--import-mesh、--build-scene、--scene-info 和 --project-info。需要正在编辑的场景、撤销、交互或出图时再连接 MCP。后台空闲窗口会等待命令，导出和播放继续正常运行。

用 scene.setParent 设置父对象，scene.setModelRotation 传入绝对欧拉角和可选的世界坐标 pivot。旋转父模型时子孙体素模型跟随此次角度变化。timeline.get 需要 path。material.create 的 path 从 Assets 内开始，如 Materials/Glow.material，省略 Assets/ 前缀。

## 交换体素文件与 Minecraft 结构

- `project.importVox {"path":"D:/Models/sample.vox"}` 在项目里新建场景并切换，返回模型资产路径和 animationKeys。同名 .vox 会备份并更新已有同名模型。需要保留独立实例时，用 `project.createFromVox` 指定 vox 和空目录 folder。
- `asset.exportVox {"path":"Worlds/sample.mvmodel"}` 输出静态 .vox，files 列出此次写出的全部分区，path 为第一份。把命令改为 `asset.exportSchem` 可导出 Sponge v2 .schem。文件在 Assets/Exports 下。
- `minecraft.inspect {"path":"D:/Worlds/Example"}` 检查 Java 版存档与维度。用 `minecraft.import {"path":"D:/Worlds/Example","min":[-17,40,-17],"max":[17,100,17],"position":[0,0,0],"splitTrees":false}` 追加指定区域，min、max 均包含边界。可选 dimension 为 overworld、the_nether 或 the_end。
- `minecraft.importSchem {"path":"D:/Models/tower.nbt","position":[80,0,0]}` 将 .nbt 或 .schem 追加为模型。两种 minecraft 导入均在后台执行，调用 `minecraft.status` 查看 phase 和 result，运行中可用 `minecraft.cancel`。完成后保存项目。

## 从画面到操作

1. `editor.snapshot` 直接返回含面板的 PNG，不包含桌面或系统标题栏。需要保存文件时用 editor.captureWindow 或 editor.captureView，再查 editor.captureStatus。
2. `ui.inspect` 按需读取一帧 ImGui 控件。query 匹配标签，window 匹配窗口，offset 和 limit 控制分页。返回的 x 和 y 是裁剪后中心，bounds 为左、上、右、下。检查 disabled 和遮挡后再操作。自绘画布、纯文本和部分图标没有可读标签。窗口变化后重新定位。最多记录 4096 项。
3. `ui.input.status` 给出窗口、视口、鼠标、按键及输入序列进度。坐标以客户区逻辑像素计，按截图定位时用窗口逻辑宽高除以帧缓冲宽高换算。space 可取 window、scene、render、viewport，后者相对当前视口。每步可以单独指定 space。
4. 用 `ui.input` 逐帧输入。下面在场景内拖动一次，松手后等待两帧，再按 Ctrl+Z。请先选择可编辑模型和画笔，根据视口调整坐标。

```json
{"space":"scene","steps":[
  {"type":"drag","x":120,"y":120,"toX":200,"toY":180,"frames":12},
  {"type":"wait","frames":2},
  {"type":"press","key":"Ctrl+Z"}
]}
```

鼠标支持 move、down、up、click、doubleClick、drag、wheel。首次定位使用 x 和 y，或按下面的标签点击。button 支持 left、middle、right、x1、x2。滚轮用 dx 和 dy。反向拖动给 drag 加 `"modifiers":["Shift"]`。跨步按键用 keyDown、keyUp；press 可给 frames 控制按住时长。文本框获取焦点后用 `{"type":"text","text":"蓝色方块"}`。每次最多 1024 步、16384 帧，结束自动释放。用 `ui.input.cancel` 和 sequenceId 中止余下操作。

click 和 doubleClick 可以按控件文字定位。例如 `{"steps":[{"type":"click","label":"确定"}]}`。从 `ui.inspect` 原样复制 label，保留 `##` 后缀。重名时在同一步加 window 或八位十六进制 id 精确筛选。该步不要混用 x、y 或 space。每次点击前会重新读取一帧并核对悬停目标。未找到、匹配多项、禁用、被遮挡或控件列表截断时会取消后续操作，查看 `ui.input.status` 的 stepIndex 和 reason。已经执行的步骤仍然生效。

输入只进入 MVoxel 主窗口的 ImGui。原生文件对话框和桌面不接收输入。用项目、资产命令直接指定路径。真实用户按键或鼠标按下可能中断序列。completed 表示已投递，请结合 editor.history、场景查询或截图确认操作结果。

## 从空模型到空心方块

把下面的参数传给 `editor.batch`。每个 commandId 取自 editor.commands。结果从 0 编号，引用保留数据类型，可以沿字段和数组下标读取，例如 `{"$ref":"0.items.1.id"}`。此例会创建模型，先预览，再按预览时的版本提交，最后统计。

```json
{"steps":[
  {"commandId":"voxel.cells.create","arguments":{"name":"蓝色空心方块","position":[11,90,11],"commit":true}},
  {"commandId":"voxel.cells.fill","arguments":{"id":{"$ref":"0.id"},"space":"local","min":[0,0,0],"max":[2,2,2],"hollow":true,"value":{"rgba":[12,35,106,255],"materialSlot":301},"limit":0}},
  {"commandId":"voxel.cells.fill","arguments":{"id":{"$ref":"0.id"},"space":"local","min":[0,0,0],"max":[2,2,2],"hollow":true,"value":{"rgba":[12,35,106,255],"materialSlot":301},"expectedVersion":{"$ref":"1.version"},"commit":true,"limit":0}},
  {"commandId":"voxel.cells.stats","arguments":{"id":{"$ref":"0.id"}}}
]}
```

每批 1 至 256 步。开始前校验命令编号和参数对象，逐步执行，ui.input 自动等待结束。视频导出等排队任务须另查状态。默认遇错停止，continueOnError 可继续独立步骤，summaryOnly 省略成功返回值。timeoutMs 默认 60000，在步骤间和等待输入时检查。报错后看 steps 中的 index 和 error，已完成的操作会保留，不要整批盲目重试。各命令保留自己的历史，单次 fill 或 write 可整体撤销。

无窗口 CLI 需要操作文件选择器时，先调用 `ui.input.files` 传入按顺序消费的绝对路径，例如 `{"choices":[{"kind":"open","path":"D:\\work\\mesh.glb"},{"kind":"save","path":"D:\\out\\layout.ini"}]}`。`kind` 可为 `open`、`save` 或 `folder`，可选 `title` 用来核对具体选择器。省略 `choices` 读取队列状态，传入空数组清空。此接口只在 `MVOXEL_HEADLESS=1` 的编辑器中工作，保存目标必须不存在，来源路径必须存在。路径顺序或类型不匹配会清空余下队列并让操作失败，避免把文件交给错误的窗口。无窗口模式不会打开系统文件对话框、系统消息框或桌面取色器。

体素操作以 id 或唯一 name 指定对象。默认 world，网格对象可选 local。min 和 max 均包含端点。read 支持 points、区域或全模型，点列默认包含空格。用 filter 组合 occupied、rgba、materialSlot、flags，用 offset、limit、nextOffset 分页。write 和 fill 默认只给差异，commit 为 true 才写入。limit 只限制明细。expectedVersion 比较当前加载模型的内容版本，重新载入项目后应重新读取。

```json
{"name":"蓝色空心方块","space":"local","cells":[
  {"at":[0,0,0],"erase":true},
  {"at":[1,1,1],"rgba":[255,180,60,255],"materialSlot":0}
],"commit":true}
```

## 让方块移动

用 clip.create 创建并绑定片段，已有片段用 clip.bind。以下依次为 clip.create、clip.keys 和 clip.sample 的参数。

```json
{"name":"蓝色空心方块","path":"Animations/蓝色方块","frameRate":30,"lengthFrames":60}
```
```json
{"name":"蓝色空心方块","edits":[
  {"parameter":"Position","frame":0,"values":[0,0,0],"mode":"Smooth"},
  {"parameter":"Position","frame":30,"values":[30,0,0],"mode":"Smooth"}
]}
```
```json
{"name":"蓝色空心方块","frame":15}
```

clip.keys 支持 set、capture、move、copy、remove、curve。capture 从编辑场景取样。targetId 指向子对象，默认根对象。Position 的网格坐标为整数，GridRotation 使用行优先的九个矩阵元素并省略 mode（离散键），Quaternion 按 xyzw 排列，Rotation 用弧度，VoxelData 用 capture。插值支持 Step、Linear、Smooth、Bezier。clip.track 按轨道移帧、复制、删除、调曲线和改绑。clip.track 可用 op=matchSpeed 匹配中间键两侧的速率，from 和 to 限定修改范围，邻键从完整播放区间读取，跳过端点、离散键和阶梯段。clip.update 调整帧率、长度、循环和录制。clip.seek 和 clip.sample 支持小数帧或秒。用 clip.play、pause、stop 控制预览，clip.state 读取播放头和轨道。

## 布局和画笔

调用 `ui.layout` 查看 active、presets、saved 和 panels。用 `{"preset":"Animation"}` 切到动画布局，`{"saveAs":"我的动画工作区"}` 新建自定义布局，`{"custom":"我的动画工作区"}` 恢复。切换会在下一帧生效，等待 pending 为 false 后再操作控件或保存。面板切换后重新执行 ui.inspect。

### 用 MCP 查看笔划和历史

1. 在模型组件进入绘制模式，选择画笔。也可以用 `editor.exec` 调用 `model.tool`，参数为模型的 `id` 或 `name` 及 `tool: "Draw"`。
2. 调用 `editor.history` 查看当前模型格数、场景视口宽高、撤销与重做步数、下一步名称及预览状态。
3. 调用 `voxel.brush`，依次发送 `{"phase":"begin","points":[[100,120]]}` 和 `{"phase":"move","points":[[130,125],[160,140]]}`。确认预览后发送 `{"phase":"commit"}`，或用 `{"phase":"cancel"}` 放弃。每次最多 4096 个点，单笔最多 60 万格。实时笔划和 `voxel.stroke` 默认以场景视口左上角为原点，沿用旧窗口坐标时传 `windowSpace: true`。
4. `editor.undo` 和 `editor.redo` 每次只执行一步。若返回 `confirmation: true`，先用 `editor.pendingDialog` 读取警告。新编辑会清空重做分支。

## 环境范围与波群

`ui.windowState` 不传参读取窗口状态、焦点和累积样本数，传 `{"action":"minimize"}` 或 `{"action":"restore"}` 最小化或恢复主窗口。

环境预设命令 `environment.preset` 的 `action` 支持 export、import 和 apply。path 指定 .mvenv 文件。export 将当前环境写入新文件，可传 name 和本地 PNG 路径 cover。import 将文件加入库，apply 直接替换当前场景环境。导出不覆盖已有文件。

世界生成使用 `render.settings.set` 的 `dayNight`、`volumetricClouds`、`proceduralTerrain`、`oceanSimulation`、`weatherInteraction` 对象，支持局部修改。`regions` 按整个列表替换，biome 0～3 依次为森林、海岸、洞穴、雪原。通过 `render.settings.get` 查看当前基础值，昼夜与局部光照只在采样时计算。以下示例可用于空项目，在渲染视图中将相机对准原点。

```json
{"showGround":false,"showWater":true,"voxelWater":true,"waterSplashHeight":3,"dayNight":{"enabled":true,"timeOfDay":16},"proceduralTerrain":{"enabled":true,"size":96},"volumetricClouds":{"enabled":true,"altitude":48,"layers":1},"oceanSimulation":{"enabled":true},"weatherInteraction":{"enabled":true,"haze":0.2},"regions":[{"name":"Snow","center":{"x":12,"y":6,"z":8},"radius":18,"blend":5,"biome":3}]}
```

用 `render.settings.get` 查看天幕 `backdrop` 和地表 `groundDetail`。通过 `render.settings.set` 局部修改，未指定的字段保持原值。例如 `{"backdrop":{"enabled":true,"discX":0.35,"discY":0.74,"phase":0.4,"layers":2,"cloudSeed":42,"starDensity":0.5},"showGround":true,"groundDetail":{"height":2,"variation":0.8,"cellSize":1,"patchSize":24,"seed":68}}`。颜色按线性 RGB 的 x、y、z 分量传入，范围 0～1。天幕仅用于渲染背景。

`render.settings.set` 的 `waterShoreFoam` 控制贴岸白沫强度（0～1，默认 0 关闭），`waterShoreWidth` 控制最大范围（0.5～24 格，默认 5）。例如 `{"waterShoreFoam":0.95,"waterShoreWidth":6}`。另用 `waterSplashHeight` 控制渲染和导出时的立体浪头（0～24 格，默认 0）。两种水面都支持，独立于浪尖白沫 `waterBlockFoam`。

用 `render.settings.get` 读取，`render.settings.set` 修改。水面、地面、雾、雨雪分别使用前缀 `water`、`ground`、`fog`、`precipitation`。每个前缀都有 `Shape`（0 无限、1 方形、2 圆形）、`Radius`（半边长或半径，1～100000 格）、`CenterX` 和 `CenterZ`（世界坐标）。例如以下配置在世界原点生成半径 50 格的体素水面。

```json
{"showWater":true,"voxelWater":true,"waterShape":2,"waterRadius":50,"waterCenterX":0,"waterCenterZ":0,"waterSeed":781}
```

海浪由 `waterWarp`、`waterSpread`（0～2）、`waterPatchScale`（0.25～4）、`waterVariation`（0～1）控制。雾使用 `fogSeed`、`fogStretch`（0.1～4）。种子取 0～65535 的整数。雨雪使用 `precipitationVariation`（0～1）和 `precipitationScale`（1～512 格）。区域不改变相机裁剪距离或原有雨雪可见距离。

### 保持室内干燥

用 `precipitationShape` 在 XZ 平面划定降水范围，再用 `precipitationExclusions` 排除室内空间。下例通过 `editor.exec` 在室外下雪，排除 X 为 −12～12、Y 为 0～16、Z 为 −20～20 的房间。雨雪可见距离 `weatherViewDistance` 从相机算起，范围为 1～1024 世界单位。

```json
{"commandId":"render.settings.set","arguments":{"weatherRain":0,"weatherSnow":0.35,"weatherViewDistance":128,"precipitationShape":0,"precipitationExclusions":[{"centerX":0,"centerY":8,"centerZ":0,"halfX":12,"halfY":8,"halfZ":20,"enabled":true}]}}
```

每个盒子沿世界坐标轴对齐，必须指定三个中心坐标（各为 −10000000～10000000）与三个半尺寸（各为 0.01～1000000），单位均为世界单位。`enabled` 默认开启。最多 8 个盒子，包含已禁用的盒子。传入数组会替换整个列表，传 `[]` 清空，省略该字段保留原值。启用的盒子同时排除雨雪粒子和天气形成的湿润、积雪着色。用 `render.settings.get` 读取列表，用 `render.effectiveSettings` 核对生效值，最后用 `editor.saveProject` 保存。

# Faber 0.1.3 · 打印机相机与持续监看设计

**状态**　提案，待审阅。已确定使用本机 FFmpeg 与 ffplay。以下接口、默认值和限制是本次设计建议。实现和验证进度以[系列验收记录](../../versions/0.1.x-printer-routes.md#v013)为准。

## 使用场景与范围

用户在本机按已登记的打印机别名选择镜头，保存一张能与现场对照的照片，或打开一个前台实况窗口。打印过程中，另一个终端能持续看到进度、温度和设备告警的变化。两条路径可以单独运行。先在拓竹 X2D 上验收，Moonraker 保留现有查询并支持轮询监看。

沿用 0.1.2 的登记、凭据、单次查询和九项 X2D section。相机有独立命令。0.1.3 不改打印机设置、不切换设备的实况源、不启动打印、不录制视频、不访问云服务。后台订阅和事件恢复留给 [0.2.x](../../versions/0.2.x-serve-api.md)。

```powershell
faber printer camera list --printerName home
faber printer camera snapshot --printerName home --save before.jpg
faber printer camera live --printerName home
faber printer watch --printerName home --output json
```

## 方案取舍

| 选择 | 收益 | 代价 |
|---|---|---|
| 本机 FFmpeg 截图、ffplay 播放，驱动负责认证与取流（已选） | 主包保持轻量，媒体工具只从管道读取视频，单次查询与监看无媒体依赖 | 用户需自行提供相应工具，驱动要处理 RTSPS 和 H.264 分包 |
| 各平台随包提供媒体运行库与播放界面 | 安装后即可使用相机 | 需要维护多平台原生依赖、分发许可、包体和更新 |
| 每次监看都重新调用单查 | 能复用现有第三方驱动 | 短告警可能在两次查询间消失，拓竹失去同一连接内的解除依据 |

建议拓竹在一个 MQTT 会话中连续接收报告。没有持续读取接口的驱动沿用单次查询，明确显示轮询的能力边界。

## 相机命令与结果

`list` 需要成功读取设备报告，无需本机播放器。以下为模拟返回。两个能力标记表示当前设备允许尝试的操作，实际连通性、解码能力和本机工具在操作时验证。

```json
{
  "observedAt": "2026-12-12T10:00:00.0000000+08:00",
  "coverage": "partial",
  "cameras": [
    { "id": "default", "current": true, "snapshot": true, "live": true, "reason": null }
  ]
}
```

- `complete` 的空数组只用于驱动确认没有相机。`partial` 的空数组表示信息不足。没有相机接口、认证失败、查询超时分别返回中文错误和非零退出码。能识别镜头但实况关闭时保留该行，两个能力为 `false`，给出中文原因及检查 LAN Only Liveview 的提示。
- `snapshot` 和 `live` 均先发现镜头。可传 `--camera <ID>` 精确选择。省略时优先唯一的当前镜头，其次是清单中唯一的镜头。存在歧义时提示可选 ID。指定了不可用或不存在的 ID 时拒绝取流，绝不替换为其他镜头。
- `snapshot` 要求 `--save` 指向新建的 `.jpg` 或 `.jpeg` 文件。每次重新取流，采集时间是本机收到本次完整关键帧的时间。成功时返回 `cameraId`、`observedAt`、`save`，例如 `{"cameraId":"default","observedAt":"2026-12-12T10:01:00.0000000+08:00","save":"before.jpg"}`。先检查目录和冲突，在目标目录写独占临时文件，再以不覆盖方式改名。失败清理临时文件，原文件保持不变。
- `live` 在前台打开 ffplay，播放开始后关闭窗口或按 q 正常退出。Ctrl+C 取消返回 130。断流、缺少工具、解码或播放器启动失败时给出可操作的中文诊断，返回非零。标准输出不混入视频字节、日志或进程参数。

### 拓竹如何判断可取流的镜头

沿用 MQTT 的设备校验、订阅和一次 `pushall` 请求。最多等待 20 秒取得完整报告，只有有效增量时按部分覆盖返回。按连接合并 `print.ipcam`，完整报告重置遗漏项，增量只更新上报字段。相机字段单独出现也能用于发现，不改变 `status` 单查对任务状态的要求。

| 设备证据 | 处理 |
|---|---|
| `support_liveview_cams`、`current_liveview` | 保留有效非负整数的十进制 ID，去重并标出当前项。完整有效列表且与当前 ID 一致时可报完整的实况镜头清单。非当前镜头提示需先在设备端选中。只要有编号，必须有明确匹配的当前项才可取流。即使只列出一个编号，缺少当前项或当前值为 `-1` 时也标 `partial`，保留编号并禁用取流。 |
| 未提供镜头编号或当前值为 `-1` | 未得到其他有效 ID 且有实况源证据（含明确关闭的实况设置）时提供 `default`，标 `partial`。不可从录像清单、机型、工具头传感器数推算可用视频流。冲突或畸形信息保留部分覆盖，无法确认身份时拒绝按编号抓取。 |
| `rtsp_url` 是有效的 `rtsps` 地址 | 仅用作协议证据。该字段缺失时可采用 `liveview.local=rtsps`。使用已登记目标和固定路径。明确禁用、相机未就绪、协议未知或不支持时，分别说明原因。缺字段与空数组均不足以证明无相机。 |

拓竹在同一次相机命令中从发现到取帧结束持续订阅 MQTT。开始取流前、截图返回前复核当前源，实况期间监听变化。一旦上报切换、当前源信息相互矛盾、完整报告丢失确认依据、实况被关闭或 MQTT 断开，立即停止，丢弃尚未交付的照片并报告原因。增量未提及相机时保留上次观测。此保证以设备已送达的报告为限，视频帧本身没有可独立核实的镜头身份。`default` 只表示无编号的当前源。

`ipcam_dev` 为 `"1"` 表示就绪，为 `"2"` 表示当前已释放，其他明确的非就绪值不允许取流。字段缺失时按实况证据判断。该字段本身不足以确认无相机。参见 [Studio 相机状态解析](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceCore/DevCamera.cpp#L5-L22)。

其他依据为 [Studio 的实况字段](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3423-L3469)、[取流路径](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/MediaPlayCtrl.cpp#L551-L560)和[镜头切换请求](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L2249-L2258)。[第三方 X2D 实测](https://github.com/ClusterM/open-bamboo-networking/issues/105)记录了局域网实况开关对 RTSPS 的影响。本机 X2D 的固件、镜头编号、证书、视频编码和可用性仍需实际确认。

### 从打印机到媒体工具

1. 拓竹驱动只连接已登记主机的 TCP 322 端口和 `/streaming/live/1`。用 `SslStream`、内置拓竹根证书和登记序列号校验设备。拒绝证书错误、明文回退、重定向和指向其他主机的 SDP 控制地址。凭据经 `ICurrentPrinter` 按需读取。
2. 在 TLS 内实现 RTSP 的 OPTIONS、DESCRIBE、SETUP、PLAY、保活和尽力 TEARDOWN。按设备挑战处理 Digest，限定一次认证重试，校验 CSeq、Session、视频轨道和交错通道。限制头部、SDP 和帧的长度。允许 PLAY 应答前到达的交错数据，成功确认前不展示。以[公开客户端握手记录](https://github.com/ClusterM/open-bamboo-networking/blob/master/stubs/rtsp_client.cpp#L829-L918)为联调参考。
3. 仅支持 H.264。按 [RFC 6184](https://www.rfc-editor.org/rfc/rfc6184.html#section-5) 处理单一 NAL、STAP-A 和 FU-A，使用 SDP 或流内 SPS/PPS，重组为 Annex B。首个可解码关键帧到达再开始输出。序号缺口或损坏分片使当前帧作废，等待下一完整关键帧。发现超限、断流或长期无可解码帧时结束。媒体握手至首个完整关键帧上限 20 秒，之后每 20 秒内须有新完整帧。
4. 工具由本机 PATH 的可信绝对目录解析，Windows 只启动对应 `.exe`，不使用 shell，不从当前目录隐式查找。隔离子进程环境，排除凭据变量及 FFREPORT。只向[标准输入管道](https://ffmpeg.org/ffmpeg-protocols.html#pipe)写 H.264。截图时调用 ffmpeg 将本次关键帧解码为单张 JPEG，限制输出 8 MiB、解码 10 秒。实况流直接送入 [ffplay](https://ffmpeg.org/ffplay.html)，独立监视进程退出和网络读写。并发排空重定向输出，不转发原始诊断。取消或失败时关闭管道、终止仍在运行的本次子进程并等待回收。

## 持续监看

- 拓竹在一个作用域内连接一次、订阅一次、请求一次完整报告。过滤保留消息、错误主题和无关回执。首个有效状态、温度或告警报告在 20 秒内到达即可开始，缺读数保持未知，随后补齐基线。监看中即使任务状态缺失也处理 HMS。正常静默依靠 MQTT 保活检测连接，不因数值长期不变退出。
- 每帧一起投影 `status`、`temperatures`、`errors`，包括多喷嘴、热床与舱体。显示初始观测，随后只显示读数、覆盖度、活动或解除清单有变化的观测。忽略纯时间戳刷新和清单重排。按来源及 `attr`、`code` 区分 HMS。初始记录仅代表当时仍在上报，缺失或损坏数据不能证明解除。沿用 [0.1.2 的告警规则](../../versions/0.1.x-printer-routes.md#查询设备报错)。
- 拓竹使用容量为 64 的有界队列按顺序传递不可变观测，队列满时明确报告消费者滞后并退出。断连后读完已接收的变化再报错，无自动重连。重新执行命令新建告警基线。
- 缺少持续读取接口时，宿主立即调用一次 `ReadAsync`，上次读取结束 2 秒后再采样，禁止重叠。保留驱动给出的 `unsupported`。Moonraker 可显示状态和摘要温度，不能据此证明两次轮询间没有告警。
- JSON 模式每行一份完整观测，字段与 `inspect --section` 的 `observedAt`、`sections`、`entities`、`relations` 相同，行末刷新。Markdown 模式先显示时间、状态、进度与摘要温度，再列各范围覆盖和部件读数。Ctrl+C 返回 130。驱动中断、内部超时或输出失败返回非零，诊断写标准错误。

## 驱动与宿主边界

保留 `IPrinterDriver` 和 `PrinterObservation`。新增两个按相同 `driver/via` 导出的可选服务。宿主只解析同一插件清单中的匹配导出，拒绝重复、孤立或跨插件的能力声明。一次命令使用一个 SuperCli 作用域，绑定一次登记，沿用凭据脱敏、取消优先和异步清理。每次调用前后校验输入和返回值。

| 服务 | 约定 |
|---|---|
| `IPrinterWatchDriver.NextAsync(CancellationToken)` | 返回 `Task<PrinterObservation>`。首次建立会话，后续串行等待下一份变化，作用域销毁时断开。宿主对轮询结果忽略顶层采集时间做内容比较，拓竹驱动负责协议特有的去重。 |
| `IPrinterCameraDriver.ListAsync(CancellationToken)` | 返回 `Task<CameraList>`。宿主检查时间、覆盖度、ID 唯一性、当前项和能力，再按用户输入选择。 |
| `SnapshotAsync(string cameraId, CancellationToken)`、`LiveAsync(string cameraId, CancellationToken)` | 分别返回 `Task<CameraSnapshot>` 和 `Task`。拓竹驱动复核所选 ID 与当前源，负责媒体进程。截图以限定长度的 Base64 JPEG 跨越插件边界，宿主验证返回 ID、时间、大小和 JPEG 边界后保存。实况视频留在驱动与播放器之间。 |

CLI、SDK、随包驱动与测试插件的 SDK 引用同步到 0.1.3。用纯单查插件和可选能力插件分别验证原生加载。已有插件二进制兼容性以实际加载结果为准。README 在功能实现时同步安装、依赖、命令和迁移说明。

## 验收与合并

自动化使用临时 `FABER_HOME`、假访问码、回环 MQTT、TLS/RTSP 和模拟媒体进程。分别验证错误脱敏、原生代理、连续事件、时间、取消、坏帧、断连和文件保护。用真实媒体工具与本机 X2D 复核。当设备开关关闭或缺工具时记录具体限制，保留未验项。

按[系列计划](../../versions/0.1.x-printer-routes.md#v013)在机旁对照灯光前后截图、实况与正常打印中的状态变化。告警出现与解除可用脱敏回放。保存脱敏结论，截图和原始报告留在本机。代码与文档完成后将同一 [PR #6](https://github.com/fengb3/Faber/pull/6) 转为可评审。完成本地验收、处理评审意见并确认最终提交的 Code quality 通过，方可通过 PR 合入 main。发布单独进行。

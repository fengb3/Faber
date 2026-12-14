# Faber 0.1.3 · 打印机相机与持续监看设计

**状态**　2026-12-13 修订并确认，已实现。镜头发现并入 `inspect`，`printer camera` 只提供 `snapshot` 和 `live`。使用本机 FFmpeg 与 ffplay。实现和验证进度见[系列验收记录](../../versions/0.1.x-printer-routes.md#v013)。

## 使用场景与范围

用户在本机按已登记的打印机别名选择镜头，保存一张能与现场对照的照片，或打开一个前台实况窗口。打印过程中，另一个终端能持续看到进度、温度和设备告警的变化。两条路径可以单独运行。先在拓竹 X2D 上验收，Moonraker 保留现有查询并支持轮询监看。

沿用 0.1.2 的登记、凭据和单次查询。保留 X2D 原有九项 section，按设备证据决定是否增加 `cameras`。0.1.3 不改打印机设置、不切换设备的实况源、不启动打印、不录制视频、不访问云服务。后台订阅和事件恢复当时计划在 0.2.x 提供。[0.3.1 的订阅方案](../../versions/0.3.x-serve.md#v031)采用重连后重新同步当前快照的方式。

```powershell
faber printer inspect --printerName home
faber printer inspect --printerName home --section cameras
faber printer camera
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

拓竹在一个 MQTT 会话中连续接收报告。没有持续读取接口的驱动沿用单次查询，明确显示轮询的能力边界。

## 通过 inspect 发现镜头

`printer inspect` 沿用现有三字段发现结果。驱动根据当前打印机决定是否在 `availableSections` 加入 `cameras`。默认结果不带镜头详情。`printer inspect --section cameras` 复用 `IPrinterDriver.ReadAsync` 和标准组件快照。两个查询都不连接媒体端口，不依赖 FFmpeg 或 ffplay。

| 驱动掌握的证据 | 默认发现 | 显式单查 `cameras` |
|---|---|---|
| 确认有相机，实况可用 | 列出 | 返回镜头实体及各自可执行的操作 |
| 确认有相机，实况关闭、暂不可用或只支持一种操作 | 列出 | 保留已识别镜头，标出受限操作和原因 |
| 确认当前设备没有相机 | 省略 | `complete`，仅有 `printer` 根实体，没有镜头和关系 |
| 当前驱动未实现相机查询 | 省略 | `unsupported`，仅有根实体。现有 Moonraker 驱动走此路径 |
| 有效报告不足以确定是否有相机 | 省略，`availableSectionsCoverage` 为 `partial` | `partial`，不能由缺少镜头推断没有硬件 |
| 已知有相机，镜头清单或当前源不明 | 列出 | `partial`，只返回有证据的镜头，身份不明时禁用取流 |

发现覆盖度说明 section 是否列全，单查覆盖度说明该范围的证据是否完整。实况关闭本身不降低清单覆盖度。以上单查均为成功观测，退出码为 0。连接失败、认证失败或超时且无有效报告时报告查询错误，退出码为 1，不生成空清单。

每个镜头是 `printer` 通过 `contains` 关联的子实体，ID 为 `cameras/<镜头标识>`。`faber.camera` v1 的 `current` 表示是否为当前源，`available` 表示当前能否取流，未知时可为 `null`。`snapshot` 和 `live` 分别表示驱动在当前条件下是否允许尝试该操作。受限时用 `reason` 说明原因。驱动依据结构化状态判断可用性，宿主无需解析原因文字。`name` 和 `resolution` 没有依据时为 `null`。不输出媒体地址、访问码或认证报文。

以下模拟一台已识别镜头但关闭了局域网实况的设备。`--camera` 和截图结果的 `cameraId` 都使用完整实体 ID，例如 `cameras/4`。

```json
{
  "observedAt": "2026-12-13T10:00:00.0000000+08:00",
  "sections": [{ "section": "cameras", "coverage": "complete" }],
  "entities": [
    { "id": "printer", "components": [] },
    {
      "id": "cameras/4",
      "components": [{
        "type": "faber.camera",
        "schemaVersion": 1,
        "payload": {
          "name": null, "resolution": null, "current": true,
          "available": false, "snapshot": false, "live": false,
          "reason": "局域网实况已关闭，请在打印机上开启后重试。"
        }
      }]
    }
  ],
  "relations": [{ "from": "printer", "kind": "contains", "to": "cameras/4" }]
}
```

## 常驻命令与设备能力检查

`printer camera` 始终出现在帮助中。单独调用和加 `--help` 都显示中文帮助，列出 `snapshot`、`live`，提示用 `printer inspect --printerName <别名> --section cameras` 查看镜头，返回 0。无需别名、登记、凭据、网络或媒体工具。只有两个操作子命令要求 `--printerName`。

1. 宿主解析别名，绑定登记并按 `driver/via` 查找可选相机服务。缺少该服务时提示“当前驱动不支持相机操作。”，不推断硬件状况。驱动可只实现相机查询，此时两个操作标记均为 `false`。未安装登记所需的基础驱动时，沿用原有的缺少驱动提示。
2. 驱动结合机型和附件、当前报告、连接权限，复用 `inspect` 的同一套能力判断。用户可直接执行操作。宿主不预调 `ReadAsync`，不缓存先前的 `inspect` 输出。拓竹在本次操作的同一 MQTT 会话中获取和复核证据。
3. 显式 `--camera` 必须精确匹配实体 ID（区分大小写），禁止回退。省略时优先选唯一的当前源，其次考虑唯一且可确认身份的镜头。歧义时提示指定 ID。清单不全时，不能把未列出的 ID 判定为不存在。
4. 检查所选镜头对应的 `snapshot` 或 `live`。只有允许时才检查所需媒体工具并打开媒体连接。能力检查失败时，向标准错误写中文原因并返回 1，不连接 RTSPS、不启动媒体进程、不创建图片或临时文件。

| 直接执行操作时的结果 | 示例诊断 |
|---|---|
| 确认无相机 | 打印机 office 不支持相机功能。 |
| 已有镜头，实况关闭 | 打印机 home 的局域网实况已关闭，请在打印机上开启后重试。 |
| 无法确认设备能力 | 暂时无法确认打印机 home 的相机能力，请稍后重试。 |
| 镜头存在但不支持所选操作 | 镜头 cameras/4 不支持截图。 |
| 报告完整但找不到所选 ID | 未找到镜头 cameras/5，请运行 `printer inspect --printerName home --section cameras` 核对镜头 ID。 |

连接、认证和媒体工具错误按实际失败阶段报告。相机检查不会阻止 `watch`。后续 `set`、`invoke` 也可沿用常驻入口、驱动检查和执行前复核的原则。

### 截图与实况

- `snapshot` 要求 `--save` 指向新建的 `.jpg` 或 `.jpeg` 文件。每次重新取流，采集时间是本机收到本次完整关键帧的时间。成功时返回 `cameraId`、`observedAt`、`save`，例如 `{"cameraId":"cameras/default","observedAt":"2026-12-13T10:01:00.0000000+08:00","save":"before.jpg"}`。先检查目录和冲突，在目标目录写独占临时文件，再以不覆盖方式改名。失败清理临时文件，原文件保持不变。
- `live` 在前台打开 ffplay，播放开始后关闭窗口或按 q 正常退出。Ctrl+C 取消返回 130。断流、缺少工具、解码或播放器启动失败时给出可操作的中文诊断，返回非零。标准输出不混入视频字节、日志或进程参数。

### 拓竹如何判断可取流的镜头

已确认机型为 X2D 时，依据[厂商规格中的内置实况相机](https://store.bblcdn.eu/s8/default/df93e9699b6f4b6ca26f9bf408e8ef7b/X2D_spec.pdf#page=2)在原九项后列出 `cameras`。缺少实况报告时，单查为 `partial`，不从规格推算可访问镜头、分辨率或第二路视频。其他机型按可靠的机型、选配及设备证据判断。仅缺少 `ipcam` 字段不能证明没有相机。

沿用 MQTT 的设备校验、订阅和一次 `pushall` 请求。最多等待 20 秒取得完整报告，只有有效增量时按部分覆盖返回。按连接合并 `print.ipcam`，完整报告重置遗漏项，增量只更新上报字段。相机字段单独出现也能用于发现，不改变 `status` 单查对任务状态的要求。

| 设备证据 | 处理 |
|---|---|
| `support_liveview_cams`、`current_liveview` | 有效非负整数按十进制映射为 `cameras/<编号>`，去重并标出当前项。完整有效列表且与当前 ID 一致时可报完整的实况镜头清单。非当前镜头提示需先在设备端选中。只要有编号，必须有明确匹配的当前项才可取流。即使只列出一个编号，缺少当前项或当前值为 `-1` 时也标 `partial`，保留编号并禁用取流。 |
| 未提供镜头编号或当前值为 `-1` | 未得到其他有效 ID 且有实况源证据（含明确关闭的实况设置）时提供 `cameras/default`，标 `partial`。不可从录像清单、机型、工具头传感器数推算可用视频流。冲突或畸形信息保留部分覆盖，无法确认身份时拒绝按编号抓取。 |
| `rtsp_url` 是有效的 `rtsps` 地址 | 仅用作协议证据。该字段缺失时可采用 `liveview.local=rtsps`。使用已登记目标和固定路径。明确禁用、相机未就绪、协议未知或不支持时，分别说明原因。缺字段与空数组均不足以证明无相机。 |

拓竹在一次截图或实况操作中从能力检查到取流结束持续订阅 MQTT。开始取流前、截图返回前复核当前源，实况期间监听变化。一旦上报切换、当前源信息相互矛盾、完整报告丢失确认依据、实况被关闭或 MQTT 断开，立即停止，丢弃尚未交付的照片并报告原因。增量未提及相机时保留上次观测。此保证以设备已送达的报告为限，视频帧本身没有可独立核实的镜头身份。`cameras/default` 只表示无编号的当前源。

`ipcam_dev` 为 `"1"` 表示就绪，为 `"2"` 表示当前已释放，其他明确的非就绪值不允许取流。字段缺失时按实况证据判断。该字段本身不足以确认无相机。参见 [Studio 相机状态解析](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceCore/DevCamera.cpp#L5-L22)。

其他依据为 [Studio 的实况字段](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3423-L3469)、[取流路径](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/MediaPlayCtrl.cpp#L551-L560)和[镜头切换请求](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L2249-L2258)。[第三方 X2D 实测](https://github.com/ClusterM/open-bamboo-networking/issues/105)记录了局域网实况开关对 RTSPS 的影响。本机 X2D 实测结果见[硬件记录](../../../src/Faber.Drivers.Bambu/hardware-reports.md#013-x2d-相机与监看)。

### 从打印机到媒体工具

1. 拓竹驱动只连接已登记主机的 TCP 322 端口和 `/streaming/live/1`。用 `SslStream`、内置拓竹根证书和登记序列号校验设备。拒绝证书错误、明文回退、重定向和指向其他主机的 SDP 控制地址。凭据经 `ICurrentPrinter` 按需读取。设备只发送叶证书时，将同次已验证的 MQTT 证书链中的中间证书作为构链候选。仅同一主机的 `rtsps` 地址可以省略标准端口 322。
2. 在 TLS 内实现 RTSP 的 OPTIONS、DESCRIBE、SETUP、PLAY、保活和尽力 TEARDOWN。按设备挑战处理 Digest，限定一次认证重试，校验 CSeq、Session、视频轨道和交错通道。限制头部、SDP 和帧的长度。允许 PLAY 应答前到达的交错数据，保留收包时间，成功确认前不展示。流期间通过协商通道发送 RTCP 接收报告。以[公开客户端握手记录](https://github.com/ClusterM/open-bamboo-networking/blob/master/stubs/rtsp_client.cpp#L829-L918)为联调参考。
3. 仅支持 H.264。按 [RFC 6184](https://www.rfc-editor.org/rfc/rfc6184.html#section-5) 处理单一 NAL、STAP-A 和 FU-A，使用 SDP 或流内 SPS/PPS，重组为 Annex B。首个可解码关键帧到达再开始输出。序号缺口或损坏分片使当前帧作废，等待下一完整关键帧。发现超限、断流或长期无可解码帧时结束。媒体握手至首个完整关键帧上限 20 秒，之后每 20 秒内须有新完整帧。
4. 工具由本机 PATH 的可信绝对目录解析，Windows 只启动对应 `.exe`，不使用 shell，不从当前目录隐式查找。隔离子进程环境，排除凭据变量及 FFREPORT。只向[标准输入管道](https://ffmpeg.org/ffmpeg-protocols.html#pipe)写 H.264。截图时调用 ffmpeg 严格解码本次关键帧，限制单张 JPEG 为 8 MiB、解码 10 秒。解码器报告错误时丢弃输出，防止容错解码掩盖画面损坏。实况流直接送入 [ffplay](https://ffmpeg.org/ffplay.html)，独立监视进程退出和网络读写。并发排空重定向输出，不转发原始诊断。取消或失败时关闭管道、终止仍在运行的本次子进程并等待回收。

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
| `IPrinterDriver.ReadAsync` | 请求的 section 数组为空时发现范围，包含 `cameras` 时通过 `PrinterObservation` 返回组件和关系。无需单独的镜头清单服务。 |
| `IPrinterCameraDriver.SnapshotAsync(string? cameraId, CancellationToken)`、`LiveAsync(string? cameraId, CancellationToken)` | 分别返回 `Task<CameraSnapshot>` 和 `Task`。`null` 表示让驱动按上述规则选择。驱动检查能力并管理媒体进程。截图返回实际镜头 ID、时间和限定长度的 Base64 JPEG。宿主校验非空 ID、显式指定时的一致性、时间、大小和 JPEG 边界后保存。实况视频留在驱动与播放器之间。 |

CLI、SDK、随包驱动与测试插件的 SDK 引用同步到 0.1.3。用纯单查插件和可选能力插件分别验证原生加载。已有插件二进制兼容性以实际加载结果为准。README 在功能实现时同步安装、依赖、命令和迁移说明。

## 验收与合并

自动化使用临时 `FABER_HOME`、假访问码、回环 MQTT、TLS/RTSP 和模拟媒体进程。分别验证错误脱敏、原生代理、连续事件、时间、取消、坏帧、断连和文件保护。用真实媒体工具与本机 X2D 复核。当设备开关关闭或缺工具时记录具体限制，保留未验项。

按[系列计划](../../versions/0.1.x-printer-routes.md#v013)在机旁对照灯光前后截图、实况与正常打印中的状态变化。告警出现与解除可用脱敏回放。保存脱敏结论，截图和原始报告留在本机。代码与文档完成后将同一 [PR #6](https://github.com/fengb3/Faber/pull/6) 转为可评审。完成本地验收、处理评审意见并确认最终提交的 Code quality 通过，方可通过 PR 合入 main。发布单独进行。

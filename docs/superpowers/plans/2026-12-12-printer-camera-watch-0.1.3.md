# Faber 0.1.3 · 相机与持续监看实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**目标**　通过 `printer inspect` 按别名发现 `cameras` 并查看镜头、保存一张新 JPEG、观看实况，以及单独监看状态、温度和告警。

**架构**　通过已有单查接口返回 `faber.camera` 组件。两个可选服务分别处理媒体操作和监看。宿主绑定打印机、校验输出、保存文件。拓竹驱动维护 MQTT 会话，完成 RTSPS 取流并通过管道使用本机 FFmpeg 或 ffplay。

**技术栈**　.NET SDK 10.0.405 或后续 10.0 版本、Native AOT、SuperCli 0.2.2、MQTTnet 5.2.0.1603、System.Text.Json 源生成、xUnit、Python 3。

**设计依据**　[0.1.3 设计提案](../specs/2026-12-12-printer-camera-watch-0.1.3-design.md)与[系列验收](../../versions/0.1.x-printer-routes.md#v013)。2026-12-13 复审后实施。X2D 现场核对已完成，合并状态见 [PR #6](https://github.com/fengb3/Faber/pull/6)。

## 全局约束

- 在 `codex/printer-routes-0.1.3` 的独立工作树开发。只提交任务涉及的文件，每次提交后 `git push` 同步到 [WIP PR #6](https://github.com/fengb3/Faber/pull/6)。评审期间保持目标版本 0.1.3。每项完成后再勾选。
- 使用中文帮助与错误，保留 `--printerName`、现有登记格式、单查与凭据脱敏。只读，测试使用隔离 `FABER_HOME`、假凭据和回环服务。截图、原始地址、序列号和认证数据不得进入仓库或 PR。
- 下文 CLI、SDK、Bambu 分别指 `src/Faber.Cli/`、`src/Faber.Sdk/`、`src/Faber.Drivers.Bambu/`。测试类位于 `tests/Faber.Tests/<类名>.cs`。每项先运行新增测试确认预期的失败，最小实现后重跑该组至全绿。单类命令为 `dotnet test tests/Faber.Tests -c Release -p:FaberBuildPlugins=false --filter "FullyQualifiedName~类名"`。涉及原生插件的测试去掉 `-p:FaberBuildPlugins=false`。

## 重点复查

1. 跨清单冒用其他驱动的键时，宿主应在解析服务和发放凭据前拒绝加载。原生插件仍须来自可信来源。
2. 两条 HMS 先后出现、重排、部分损坏再解除时，不丢事件、不误报。
3. 默认清单省略 `cameras` 时区分无硬件、驱动未实现与信息不足。取流前后来源变更不能交付错误镜头的照片。
4. 分片丢失、交错数据抢在 PLAY 响应前到达或握手超时，不交付损坏帧。
5. 子进程阻塞、窗口先退出、并发创建目标文件及 Ctrl+C 均需正确收尾。

---

### 1. 可选驱动契约与作用域

- [x] 扩展 `PluginDirectoryTests`、`PrinterScopeTests`。在 `RejectsForeignCapability` 中断言 `Assert.Throws<InvalidOperationException>`，覆盖跨清单、重复和无主导出。纯单查驱动应有 `Assert.Null(camera)`。取消与清理同时失败时断言保留调用者令牌，异常隐藏假访问码。运行这两类测试。
- [x] 在 SDK 的 `StandardComponents.cs` 增加 `FaberComponents.Camera`（`faber.camera` v1）、`PrinterCamera(string? Name, string? Resolution, bool? Current, bool? Available, bool Snapshot, bool Live, string? Reason)` 及 `ComponentJson` 源生成元数据。实体 ID 由 `SnapshotBuilder.Root.AddChild` 指定。扩展 `SnapshotBuilderTests` 断言组件版本、可空字段及 `contains` 关系。沿用 `IPrinterDriver.ReadAsync` 和 `PrinterObservation`。
- [x] 新增 SDK 的 `IPrinterWatchDriver.cs`，声明 `Task<PrinterObservation> NextAsync(CancellationToken token)`。`IPrinterCameraDriver.cs` 只声明 `Task<CameraSnapshot> SnapshotAsync(string? cameraId, CancellationToken token)` 和 `Task LiveAsync(string? cameraId, CancellationToken token)`。省略 ID 时传 `null`，由驱动选择。定义 `CameraSnapshot(string CameraId, string ObservedAt, string JpegBase64)`，时间带偏移并采用 `O` 格式。
- [x] 修改 CLI 的 `DriverCatalog.cs`、`PrinterApplication.cs`、`PrinterDrivers.cs`。同一清单内先收集主驱动，再校验可选服务。导入可选接口，按键解析，禁止将原生代理强制转换为另一接口。把 `PrinterCommands.cs` 的作用域逻辑抽到 `PrinterSession.cs`，统一绑定、异常脱敏和异步释放。
- [x] 同步 `src/` 下 CLI、SDK、两个驱动的项目版本、`tests/fixtures/StatusPlugin/StatusPlugin.csproj` 的 SDK 版本、`README.md` 安装示例和 SDK 的 `README.md`。跑上述测试、`SnapshotBuilderTests`、`InspectionTests` 及严格构建。通过后提交 `✨ Add optional watch and camera driver contracts`。

### 2. 前台监看与无相机设备

- [x] 新建 `PrinterWatchTests`，用可控时间和模拟驱动依次返回进度 10、10、11。断言 `Assert.Equal([10, 11], progress)`，每行可单独解析，首行无需等待。检查缺失别名、轮询间隔、读取不重叠、每帧校验、Markdown、取消、断连、读取异常与清理失败。用原生子进程验证下游关闭管道后，下一次输出报错并结束监看。运行该类。
- [x] 在 CLI 的 `PrinterCommands.cs` 添加 `Watch(string printername, CancellationToken cancellationToken)`，新建 `PrinterWatch.cs`。一次绑定，串行等待 `NextAsync`。没有对应导出时按 `["status","temperatures","errors"]` 调用 `ReadAsync`，每次结束后等待 2 秒，比较轮询结果时忽略顶层时间，按实体、组件及关系的标识整理顺序，比较内容与覆盖度。
- [x] 复用 `ObservationValidation.cs`、`ObservationOutput.cs` 的校验和详情投影。JSON 逐行输出完整观测并刷新，Markdown 先显示摘要。扩展 `MoonrakerDriverTests` 与 `CliTests`，断言额外两项均为 `unsupported`，无媒体工具仍可读状态。重跑本组，提交 `✨ Watch printer observations in the foreground`。

### 3. 拓竹连续报告与告警

- [x] 扩展 `BrokerPrinter.cs`，公开只读 `ConnectCount` 和 `RequestCount` 计数。新建 `BambuWatchTests`，依次投递保留消息、有效状态、HMS A/B、B/A、坏行、仅 A、空表、再次 A。断言 `Assert.Equal(1, broker.ConnectCount)` 和 `Assert.Equal(1, broker.RequestCount)`，重排无输出，坏行不解除，后续有效清单依次解除 B、A。覆盖其他主题、无关回执、仅部件温度改变、仅 HMS 首帧、静默、队列满、首帧超时、取消与断线。运行该类。
- [x] 在 Bambu 的 `BambuLanReader.cs` 复用证书、连接选项、订阅与请求逻辑，保留单查超时语义。新建 `BambuWatch.cs` 实现作用域级 `NextAsync` 和 `IAsyncDisposable`，在 `PluginServices.cs` 按 `bambu/lan` 导出。过滤非目标、保留消息与无关回执。首帧超时 20 秒，变化队列容量 64，满时显式失败。
- [x] 通过 `BambuReports.cs`、`BambuErrors.cs` 的合并结果比较任务、各温区、覆盖和各来源的活动及解除身份集合。明确区分 `unknown`、`active` 和 `clear`，保留原始观测时间。运行本组、`BrokerReaderTests`、`BambuErrorsTests`、`BambuTemperatureTests`，通过后提交 `✨ Stream Bambu telemetry and alarm changes over one MQTT session`。

### 4. 通过 inspect 发现镜头，共用设备能力判断

- [x] 扩展 `InspectionTests` 和 `MoonrakerDriverTests`，用无相机、信息不足、驱动未实现查询、已关闭实况四组输入验证[设计中的判定表](../specs/2026-12-12-printer-camera-watch-0.1.3-design.md#通过-inspect-发现镜头)。前三组断言 `Assert.DoesNotContain("cameras", discovery.AvailableSections)`。显式单查依次为 `complete`、`partial`、`unsupported`，仅有根实体。已关闭实况时仍列出 `cameras` 并返回受限原因。无媒体服务的只读驱动仍可提供镜头详情。先运行新增用例。
- [x] 扩展 `BambuDiscoveryTests`、`BambuLanSnapshotTests` 的发现回归，重跑 `BambuLightsTests`。已识别 X2D 的原九项后追加 `cameras`。用含 `ipcam` 的完整样本同时更新 `X2dSections` 和 `expectedComponents`，在 `Zip` 前断言长度一致。缺少镜头报告时可发现该范围，详情为 `partial`。未知机型没有证据时不公布该范围。
- [x] 在 Bambu 新建 `BambuCameraState.cs`，由 `BambuReports.cs` 的 `Merge`、`SetDiscovery` 和 `Observe` 复用。按设计合并 `print.ipcam`，输出 `cameras/<编号>` 或 `cameras/default`。只含相机字段的报告可完成相机查询，不能放宽单查 `status` 的任务状态要求，也不能触发无关的监看事件。CLI 复用 `ObservationValidation.cs`、`ObservationOutput.cs` 的原有结构。验证默认发现无镜头详情，单查 JSON 和 Markdown 只含所需组件与关系。
- [x] 新建 `BambuCameraTests`。复用同一设备状态生成 `faber.camera` 并判断本次操作。用 `[4,5]` 且当前为 4 验证显式指定 `cameras/5` 不回退、不发送切换指令。检查仅有一个编号但当前源不明、缺编号的默认源、清单冲突、部分清单里找不到 ID、只允许某一种操作和权限变化。身份无法确认时断言 `Assert.False(camera.Live)`。
- [x] 使用 `BambuLanReader.cs` 的连接、订阅与单次请求逻辑，新增 `BambuCameraSession.cs`。一个操作只发一次 `pushall`，在同一会话内按第 7 项传入的可选 ID 选择并复核来源。发现期限 20 秒。区分增量遗漏、完整报告重置、来源切换与断连。仅连接登记主机，禁止使用报告中的主机和凭据。重跑本组、`BambuLanReportsTests` 及 `BambuWatchTests`，提交 `✨ Discover camera components through printer inspect`。

### 5. RTSPS 认证与会话

- [x] 新建测试端 `RtspPrinter.cs` 和 `BambuRtspTests`。复用 `BrokerPrinter.cs` 的测试证书签发逻辑。模拟证书不匹配、认证挑战、错误凭据、错误 CSeq、跨主机控制地址、超长响应和提前抵达的 RTP。断言 `Assert.Equal(1, server.AuthenticatedDescribeCount)`，凭据不在请求地址和异常中。运行该类。
- [x] Bambu 新建 `BambuRtspSession.cs`、`RtspMessages.cs`、`RtspDigest.cs`。用登记主机、序列号和内置根建立 TLS，固定 322 端口与 `/streaming/live/1`。实现设计约定的握手，只在已验证设备证书的同一连接内回应 Digest 挑战，支持无 qop 及 `auth`。若固件要求 MD5，仅在协议计算处说明分析器例外。
- [x] 限定响应头 32 KiB、SDP 256 KiB。读取 H.264 视频轨道和协商的 TCP 交错通道，确认 PLAY 成功后才转交缓存的早到数据，分离 RTCP、保活响应与 RTP。由 `ReadRtpAsync` 传递单个视频 RTP 包，保留提前收包的原始时间。握手、读取、保活和释放共用受控生命周期。用假时钟覆盖握手超时和播放中断，重跑测试。提交 `✨ Open authenticated Bambu camera sessions over TLS`。

### 6. H.264 重组与本机媒体工具

- [x] 新建 `H264FramesTests`、`CameraMediaTests`。用小型合成包逐字节比较单包、STAP-A、FU-A 的 Annex B 结果。覆盖序号回绕、丢包、截断、超限、SPS/PPS 缺失与下一关键帧恢复。断言 `Assert.Null(incompleteFrame)`。模拟工具未安装、stderr 堵塞、进程先退出、解码挂起、非 JPEG 返回和取消。运行两类测试。
- [x] Bambu 新建 `H264Frames.cs`，以 `VideoFrame? Push(byte[] packet, DateTimeOffset receivedAt)` 交付完整帧，记录帧数据、关键帧标记和接收时间。限定单帧 8 MiB，损坏时重新同步。首个关键帧和后续无有效帧的超时均为 20 秒。
- [x] Bambu 新建 `CameraMedia.cs`，提供 `Task<byte[]> DecodeAsync(VideoFrame frame, CancellationToken token)` 和 `Task PlayAsync(IAsyncEnumerable<VideoFrame> frames, CancellationToken token)`。异步枚举仅用于驱动内部。从 PATH 中的绝对目录解析工具，禁用 shell，排除凭据与 FFREPORT。以 `ffmpeg -nostdin -hide_banner -loglevel error -xerror -err_detect explode -f h264 -i pipe:0 -frames:v 1 -c:v mjpeg -f image2pipe pipe:1` 和 `ffplay -hide_banner -loglevel error -autoexit -f h264 -i pipe:0` 为测试基准。截图仅写入当前关键帧，关闭输入，最多 10 秒取得单张 8 MiB 以内 JPEG。播放期间同时等待窗口和媒体管道。
- [x] 检查进程参数及环境不存在假访问码、媒体地址和报告文件设置。模拟卡死与断流，断言进程退出、读写任务完成。重跑本组，提交 `✨ Decode fresh camera frames and play H.264 through local tools`。

### 7. 常驻相机命令、截图落盘与前台实况

- [x] 扩展 `CliTests`，分别在无插件和带插件时断言 `printer camera` 和 `printer camera --help` 均返回 0，只列 `snapshot`、`live` 两个子命令，包含查询镜头的提示。组入口不要求别名，不读凭据、不连接打印机。断言 `list` 为未知子命令。两项操作均要求 `--printerName`，截图还需 `--save`。先运行该组确认失败。
- [x] 在 CLI 的 `PrinterCommands.cs` 中常驻注册 `camera` 组。仅给两个操作应用 `PrinterNameFilter`。如 SuperCli 对无子命令的组未显示帮助，在 `Program.cs` 中只对精确的两段命令补充帮助参数。保留未知子命令和缺参错误。`--camera` 取完整实体 ID，显式空值拒绝，省略传 `null`。
- [x] 新建 `CameraCommandTests` 并扩展 `BambuCameraTests`。对 `snapshot`、`live` 分别覆盖驱动未导出操作服务、已确认无相机、实况关闭、能力未知、镜头不支持所选操作及 ID 无效。按[能力检查](../specs/2026-12-12-printer-camera-watch-0.1.3-design.md#常驻命令与设备能力检查)核对中文标准错误与退出码 1。断言没有媒体连接、子进程或新文件。用计数驱动断言宿主额外的 `ReadAsync` 调用为 0，回环验证拓竹单次操作只建一个 MQTT 会话。
- [x] 新建 Bambu 的 `BambuCameraDriver.cs`，实现第 1 项的操作接口，在 `PluginServices.cs` 导出。先用第 4 项的状态检查驱动、机型、镜头和操作权限，再启动第 5、6 项的媒体路径。持续观察 MQTT，来源失效时取消取流，返回 JPEG 前再次复核。验证切换镜头、用户关窗、Ctrl+C 和断流。
- [x] 新建 CLI 的 `CameraSnapshotFile.cs`。检查返回的实际 ID、显式请求的精确匹配、时间、长度、Base64 和 JPEG 边界。仅接受新的 `.jpg` 或 `.jpeg` 文件，验证返回值后才写入同目录临时文件，改名时禁止覆盖。测试损坏帧、超限、错误 ID、并发创建及写入失败，断言 `Assert.Equal(original, File.ReadAllBytes(path))`。失败或取消不输出成功结果。重跑本组与 `PrinterScopeTests`，提交 `✨ Save printer snapshots and open live camera views`。

### 8. 原生包与本地验收

- [x] 扩展 `scripts/smoke_bundle.py`、`tests/fixtures/StatusPlugin/Driver.cs`、`tests/plugins/third_party_smoke.py`，在有无插件两种模式验证离线组帮助。用 Moonraker 验证单查 `cameras` 为 `unsupported` 和操作失败。用测试插件验证 `inspect` 发现及单查、完整 ID 与省略 ID 的截图、模拟实况退出和连续两次观测后断连。先确认新断言失败再补测试插件，逐行解析 JSON，所有进程测试设置超时。另用 0.1.2 的原生单查插件验证兼容性。提交 `✅ Exercise camera and watch services across native plugins`。
- [x] 运行下列命令。要求严格构建零警告、全部测试通过，确认原生主包、.NET tool、随包两驱动与使用本次 SDK 的插件可用。记录平台和提交号。

```powershell
dotnet build Faber.slnx -c Release -warnaserror -p:FaberBuildPlugins=false -p:FaberStrictBuild=true
dotnet test tests/Faber.Tests
python -B -m unittest discover -s tests/release -v
$env:FaberStrictBuild = 'true'
python -B scripts/publish_bundle.py --rid win-x64 --verify
```

- [x] 核对 `ffmpeg -version` 和 `ffplay -version`，用合成 H.264 片段验证工具实际解码与窗口退出。使用原生测试包按[系列计划](../../versions/0.1.x-printer-routes.md#v013)对照 X2D。先核对 `inspect` 清单和 `--section cameras` 中的镜头 ID。现场由操作者通过面板切换舱灯，记录两张新帧和实况变化。正常打印中核对进度或温度，回放告警出现、解除与断连。未执行项保持待验。
- [x] 更新 `README.md`、`src/Faber.Sdk/README.md`、`src/Faber.Drivers.Bambu/hardware-reports.md`、`ROADMAP.md`、`docs/versions/0.1.x-printer-routes.md`。区分实现、回环与现场结论。核对本地链接和锚点，运行 `git diff --check`，提交 `📝 Document Faber 0.1.3 setup and acceptance results`。
- [x] 审查整个分支，修复后重跑相关验证。PR 补充脱敏输出和实际验收结果，完成开发后去掉 WIP 并转为可评审。

合并条件保持不变。确认本地验收完成、评审问题已处理及最终提交的 Code quality 通过，再经 [PR #6](https://github.com/fengb3/Faber/pull/6) 合并。不要执行发布。

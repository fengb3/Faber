# Faber 0.1.4 相机原始数据输出实施计划

> **For agentic workers** — REQUIRED SUB-SKILL — Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**目标**　让没有安装媒体工具的用户也能从 `snapshot` 取得一个完整关键帧，从 `live` 取得连续 H.264 流。保存、解码、播放由调用方决定。

**架构**　相机驱动在一个作用域内核实镜头，逐帧返回受限数据。宿主检查帧与输出目标，按序写二进制标准输出。旧插件可继续查询，宿主不会回退到自动播放或自动截图。

**技术栈**　.NET 10 SDK 10.0.405 或同一 10.0 系列更高补丁、C#、SuperCli 0.2.2、Native AOT、MQTTnet、RTSPS、xUnit 和 Python 3。

**状态**　任务 1 至 6 已通过独立审查。`ae21228` 已通过 X2D 原始取流功能验收。实况间歇断流仍待排查。

**依据**　[设计稿](../specs/2026-12-13-camera-raw-output-design.md) · [系列验收](../../versions/0.1.x-printer-routes.md#v014) · [PR #7](https://github.com/fengb3/Faber/pull/7)

## 全局约束

- 目标版本固定为 0.1.4。0.1.3 的命令和验收是迁移基线。部件控制顺延至 0.1.5。相机 URL 当时留给 0.2.x 的 `faber serve`，现随服务[延后排期](../../versions/unscheduled.md#serve-api)。
- 保留 `--printerName`、可选 `--camera`、镜头发现和独立 `watch`。不新增 `camera list`、HTTP 监听或媒体程序依赖。保留身份、权限和来源检查。示例、错误和日志不得暴露凭据、原始地址或认证报文。
- 每个访问单元最多 8 MiB，握手到首帧、后续等待完整帧、单帧写入各限 20 秒。只输出 H.264 Annex B 原始字节。中文诊断走 stderr。退出码按[设计约定](../specs/2026-12-13-camera-raw-output-design.md#输出与退出)。
- 每项先观察针对性的失败，修复后复跑。CLI 测试用临时 `FABER_HOME`、假凭据和回环设备。命令均从仓库根目录运行。只提交本项列出的文件，逐次同步到草稿 PR。测试需要原生插件，只有静态构建关闭插件发布。

## 审阅重点

| 容易漏掉的场景 | 预期 | 任务 |
|---|---|---|
| 旧驱动宣称能播放，或只支持查询并附带原因 | 不调用旧服务，不覆盖已有禁用原因 | 1、4B |
| 关键帧标志为真但缺参数集，或单帧中有多片 IDR | 前者拒绝，后者原样交付 | 2 |
| 接收方尚未收完首帧就退出，或文件写满 | 不误报正常结束 | 3 |
| 输出受阻期间 MQTT 换源后又切回 | 丢弃未交付帧，下一次取帧报错 | 4A |
| 二进制含零字节和无效 UTF-8，或采用实际原生插件 | 字节不变，输出无文本前缀，工具未启动 | 5 |

## Task 1 · 可选驱动服务与旧插件兼容

**文件**　新增 `src/Faber.Sdk/IPrinterCameraStreamDriver.cs`。修改 `src/Faber.Cli/DriverCatalog.cs`、`PrinterApplication.cs`、`PrinterSession.cs`。测试位于 `tests/Faber.Tests/PluginDirectoryTests.cs`、`PrinterScopeTests.cs`。

- [x] 给 `IndexExports` 的现有理论测试补同清单合法导出、跨清单同键、重复项。新增 `ResolvesRawCameraInPrinterScope`，断言同键仅解析一次、跨键为 null、新旧契约共存且作用域退出只释放一次。旧服务测试继续保留。

```csharp
Assert.NotNull(target.CameraStream);
Assert.Same(target.CameraStream, target.CameraStream);
Assert.Equal(0, legacy.PlayCalls);
```

- [x] 运行 `dotnet test tests/Faber.Tests --filter "FullyQualifiedName~PluginDirectoryTests|FullyQualifiedName~PrinterScopeTests"`，先观察新服务缺失或重复导出未被拒绝。
- [x] 新增以下 SDK 公共类型。保持 `IPrinterDriver`、`IPrinterCameraDriver`、`IPrinterWatchDriver` 及原 DTO 不变。Base64 仅用于原生代理边界。

```csharp
public sealed record CameraStreamFrame(string CameraId, string ObservedAt,
    string Format, bool IsKeyFrame, string DataBase64);

public interface IPrinterCameraStreamDriver
{
    Task<CameraStreamFrame> SnapshotAsync(string? cameraId, CancellationToken token);
    Task<CameraStreamFrame> NextAsync(string? cameraId, CancellationToken token);
}
```

- [x] 在清单索引加入 `Faber.Sdk::Faber.Sdk.IPrinterCameraStreamDriver`，复用同清单同键规则。注册导入，通过 `BoundPrinter.CameraStream` 取得可空的作用域代理。两种操作分开授权，连续读取使用同一个实例。
- [x] 复跑上述测试，全部通过。提交 `✨ Add an optional raw camera stream contract`。

## Task 2 · 宿主校验单帧和连续流

**文件**　新增 `src/Faber.Cli/CameraFrameValidation.cs` 和 `tests/Faber.Tests/CameraFrameValidationTests.cs`。输入使用任务 1 的 `CameraStreamFrame`。

- [x] 新增 `PreservesMultiSliceIdr`、`RejectsBadFrameBeforeOutput`。用三字节和四字节起始码组合 SPS、PPS、多片 IDR，保留原字节。覆盖空载荷、错误时间、畸形 Base64、错误编码、ID 不匹配、伪关键帧、参数集顺序、首帧为 P 帧、恰好 8 MiB 和超一字节。

```csharp
Assert.Equal(bytes, CameraFrameValidation.Decode(frame, "cameras/4", true));
Assert.Throws<IOException>(() => CameraFrameValidation.Decode(frame, "cameras/5", true));
```

- [x] 运行 `dotnet test tests/Faber.Tests --filter FullyQualifiedName~CameraFrameValidationTests`，确认缺少校验器。
- [x] 实现 `internal static byte[] Decode(CameraStreamFrame frame, string? expectedId, bool first)`。限定 `h264-annex-b`、完整镜头 ID、带偏移的往返时间。先限制编码文本长度至 11,184,812，再解码并检查实际大小。按 NAL 边界校验类型，首帧要求 IDR 前含 SPS 和 PPS。后续帧可引用已有参数集。保留原始起始码，不做图像解码。
- [x] 同一命令通过，确认报错不包含数据或凭据。提交 `✨ Validate Annex B camera frames at the host boundary`。

## Task 3 · 可取消的二进制输出

**文件**　新增 `src/Faber.Cli/CameraOutput.cs`、`tests/Faber.Tests/CameraOutputTests.cs`。参照 `src/Faber.Cli/WatchOutput.cs` 的句柄所有权，保留监看的文本逻辑。

- [x] 用可控的慢写、断管和拒绝写入的流，测试 `StopsOnlyOnLiveReaderCloseAfterFirstFrame`、`CancelsBlockedWrite`、`RejectsTerminalBeforeConnecting`。断管前后、写满、超时分别断言。使用可控时钟验证边界，禁止每次等待 20 秒。

```csharp
Assert.False(await output.WriteAsync(bytes, allowClosedPipe: true, token));
await Assert.ThrowsAsync<IOException>(() => fullDisk.WriteAsync(bytes, true, token));
```

- [x] 运行 `dotnet test tests/Faber.Tests --filter FullyQualifiedName~CameraOutputTests`，先确认缺少输出实现。
- [x] 实现 `static CameraOutput Open()` 和 `Task<bool> WriteAsync(ReadOnlyMemory<byte> bytes, bool allowClosedPipe, CancellationToken token)`。只接受已重定向的 stdout，不用文本写入器。每次仅允许一次写入，写完立即刷新。用可取消的等待隔离底层阻塞，保证超时和取消能释放打印机会话。不得关闭进程借用的原始句柄。
- [x] Windows 与 Unix 分别识别真实断管，只有允许正常关闭时返回 false。其他 I/O 错误抛脱敏的 `IOException`，用户取消保留原令牌。复跑测试通过，提交 `✨ Write cancellable binary camera output`。

## Task 4A · 拓竹驱动逐帧交付

**文件**　修改 `src/Faber.Drivers.Bambu/BambuCameraDriver.cs`、`BambuCameraSession.cs`、`PluginServices.cs`，测试位于 `tests/Faber.Tests/BambuCameraSessionTests.cs`、`RtspPrinter.cs` 和 `H264FramesTests.cs`。先并行导出新旧契约，下一项切换宿主时移除旧导出。

- [x] 扩展回环会话。用 `RawFramesShareOneVerifiedSource` 验证两帧只握手一次。用 `SwitchWhileConsumerPausedIsTerminal` 在首帧返回后先切换再恢复，后续读取仍失败。补初次交付前断连、只允许一种操作、丢包恢复、等待首帧超时和取消后释放测试。

```csharp
Assert.Equal("cameras/4", first.CameraId);
Assert.Equal(1, rtsp.AuthenticatedDescribeCount);
await Assert.ThrowsAsync<IOException>(() => stream.NextAsync(null, limit.Token));
```

- [x] 运行 `dotnet test tests/Faber.Tests --filter "FullyQualifiedName~BambuCamera|FullyQualifiedName~H264Frames|FullyQualifiedName~BambuRtsp"`，确认新服务缺失。
- [x] 让 `BambuCameraDriver` 实现任务 1 的两个方法和 `IAsyncDisposable`。旧接口中的同名截图方法用显式实现临时隔离。用 `AddScoped` 登记实例，按基础驱动的键导出。复用 `FramesAsync`、`BambuCameraState.Select` 和现有身份校验。单次与实况分别传入对应的权限标志。首帧使用收到媒体包时的时间，禁止用写出时间代替。
- [x] 让一次实况保持一次 MQTT 订阅与一次 RTSPS 连接，串行请求下一帧，最多缓存一帧，禁止并发或中途改镜头。每次交付前在来源状态锁内复核。将会话失败记为终态，取消媒体读取，清掉尚未交付的帧。即使停止调用 `NextAsync` 也能收到来源失效通知。设备读超时与下游等待分开计时。作用域释放时取消、等待并清理全部会话。
- [x] 复跑上述测试通过。提交 `✨ Stream authenticated Bambu camera frames`。

## Task 4B · 切换命令并移除自动调用

**文件**　修改 `src/Faber.Cli/PrinterCommands.cs`、`Program.cs`、`PrinterApplication.cs`、`PrinterSession.cs`，新增 `src/Faber.Cli/CameraPipeline.cs`。修改任务 4A 的驱动和注册。移除 `src/Faber.Cli/CameraSnapshotFile.cs` 和 `src/Faber.Drivers.Bambu/CameraMedia.cs`。改写 `tests/Faber.Tests/CameraCommandTests.cs`、`CameraMediaTests.cs`、`BambuCameraSessionTests.cs`、`InspectionTests.cs`、`CliTests.cs`。同步 `README.md` 和 `src/Faber.Sdk/README.md`。

- [x] 将原先的 JPEG 路径测试换成 `SnapshotWritesOneAccessUnit`，给 CLI 注入二进制接收端。覆盖连续帧拼接、终端、显式 `--output` 在命令前后、旧 `--save`、帮助、缺相机、镜头冲突、缺服务、已禁用及新旧服务共存。断言旧服务调用次数和失败前输出均为零。

```csharp
Assert.Equal(0, await app.RunAsync(["printer", "camera", "snapshot", "--printerName", "bench"]));
Assert.Equal(firstBytes, received.ToArray());
Assert.Null(Assert.Single(driver.Requests));
```

- [x] 运行 `dotnet test tests/Faber.Tests --filter "FullyQualifiedName~Camera|FullyQualifiedName~Inspection|FullyQualifiedName~CliTests"`，确认旧命令仍要求保存路径或调用播放器。
- [x] 在媒体命令中校验参数、输出目标和格式。解析实际选项，保留 `--help` 与其他命令的文本格式化。旧参数给出迁移提示。为 `static Task RunAsync(IPrinterCameraStreamDriver driver, string? cameraId, bool live, CameraOutput output, CancellationToken token)` 接入任务 1–3，入口位于 `CameraPipeline.cs`。单帧只调一次。实况固定首帧返回的 ID 并逐次核对，仅首帧成功刷新后允许正常断管。保留宿主取消和清理规则。
- [x] 在 `PrinterCommands.Read` 的驱动作用域内处理 `cameras` 详情。缺少新服务时只把已有的真值操作标志改为假，并给出升级提示。保留原有禁用原因、未知字段、覆盖度和发现结果。没有流服务时操作失败，禁止调用旧服务。保留旧契约的 ABI 和清单识别。
- [x] 移除内置驱动旧导出、媒体工具解析、启动和自动写文件路径。将旧媒体测试替换为无工具和替身零调用断言。更新帮助、迁移说明、二进制 shell 示例及 SDK 导出方法，保留 0.1.3 历史记录。
- [x] 复跑上述测试，再运行 `dotnet test tests/Faber.Tests -c Release`，全部通过。提交 `💥 Send raw camera data to standard output`。

## Task 5 · 原生包与跨进程回归

**文件**　修改 `tests/fixtures/StatusPlugin/Driver.cs`、`StatusPlugin.csproj`、`tests/plugins/third_party_smoke.py`、`scripts/smoke_bundle.py` 和 `scripts/publish_bundle.py`。

- [x] 将媒体调用改为捕获 bytes，帮助与诊断单独解码。为已知镜头检查二进制相等、8 MiB 跨代理传输、断管、停读、取消以及没有工具时的成功路径。测试用目录放置可记录调用的媒体替身，确认没有启动。保持现有无相机、旧查询、凭据脱敏和 `watch` 覆盖。

```python
assert result.returncode == 0
assert result.stdout == expected_annex_b
assert result.stderr == b""
assert not marker.exists()
```

- [x] 在对应平台执行 `python -B scripts/publish_bundle.py --rid win-x64 --verify`，先确认旧夹具无法提供二进制帧。
- [x] 用独立输出目录构建同一夹具的新旧服务变体，分别安装至隔离的临时主目录。新变体使用本次打包的 SDK，返回含零字节及非 UTF-8 数据的确定样本。旧变体只导出既有相机、查询和监看服务，检查仍可查询、原始流不可用。另用实际 0.1.3 旧插件复测，单列证据，避免把条件编译的变体当作已验证的旧二进制。
- [x] 复跑原生包验证，确认工具包、SDK、两个原生驱动、外部插件和无媒体工具场景均通过。保留包来源校验。其余平台使用相应 RID，未运行的平台写明未验证。提交 `✅ Verify raw camera pipelines across native plugins`。

## Task 6 · 发布前验证与 X2D 验收

**文件**　记录到 `docs/versions/0.1.x-printer-routes.md` 的 `v014`、`src/Faber.Drivers.Bambu/hardware-reports.md`、`ROADMAP.md` 和本计划。同步[常驻服务提案](../../proposals/serve-api.md#camera-urls)对取帧能力的引用。无需重新执行 0.1.3 的自动播放流程。

- [x] 运行 `dotnet build Faber.slnx -c Release -warnaserror -p:FaberBuildPlugins=false -p:FaberStrictBuild=true`，确认零警告零错误。再启用原生插件运行 `dotnet test tests/Faber.Tests -c Release` 和 `python -B -m unittest discover -s tests/release -q`，全部通过。
- [x] 用独立解码器检查已知有效单帧只能还原一幅图像，连续流能播放。另用结构完整、内容损坏的样本区分组帧成功与外部解码失败。
- [x] 记录原生终端拒绝直写和测试插件断管、阻塞的退出码。用回环验证 RTSP `TEARDOWN` 和连接关闭。真机分别记录 Ctrl+C、关闭接收端和写入超时的退出码及 Windows 进程的 TCP 连接数。真机未抓包，X2D 是否收到 RTSP `TEARDOWN` 和 TLS `close_notify` 尚未核实。
- [x] 使用任务 5 的 Windows 原生包，在 Faber 自身无法找到 FFmpeg 和 ffplay 的环境里读取 X2D。由调用方独立解码开灯时的单帧和实况。并行运行 `watch`，分两轮先后中止其中一项，确认另一项继续。只保留脱敏结论。
- [x] 同一镜头关灯和开灯时各取一帧，独立解码并对照画面。操作者确认实况随舱灯变化，`watch` 读数与面板相符。从启动外接播放器起约 18.8 秒，实况中断，已记录为已知问题。
- [x] 在[版本验收记录](../../versions/0.1.x-printer-routes.md#v014)中分别标注模拟、实际解码、原生包和真机结果。核对链接和版本，执行 `git diff --check`。
- [x] 已提交 `📝 Record raw camera pipeline acceptance` 并推送到 PR #7。`ae21228` 的两项默认检查均已通过。

合并前核对 PR 最新提交的检查结果。发布单独进行。

# Faber.Sdk

本版 SDK 仅按 GNU AGPL 第 3 版（`AGPL-3.0-only`）提供。许可、历史 MIT 声明和对应源码获取方式见包内 `LICENSE`、`licenses/Faber-MIT.txt` 和 `SOURCE.md`。分发插件时请核实与 SDK 组合后的适用条款。

Faber.Sdk 0.5.0 提供 Faber 打印机驱动的公共接口和组件类型。驱动插件同时引用 `SuperCli.PluginSdk` 0.2.2，按宿主的运行时标识（RID）发布为 Native AOT 原生库。

实现 `IPrinterDriver`，通过 `CheckConnection` 离线校验登记参数，通过 `ReadAsync` 返回一次观测。在插件服务注册入口导入 `ICurrentPrinter`，将驱动以 `driver/via` 为 key 导出。品牌命令和驱动服务可以解析同一个 scoped 协议客户端。在实际查询时以该 key 调用 `GetTarget`，需要凭据时再调用 `ReadCredential`。

登记和品牌命令还需导入 `IPrinterCommandHost`。插件在 `printer register` 下声明自己的登记子命令和连接参数，调用 `RegisterAsync` 时传入固定的驱动 key。宿主按该驱动的 `CredentialInput` 读取凭据、保存登记并输出结果。品牌查询命令声明本地 `--printerName` 选项，先调用 `SelectPrinter` 选定本次命令的设备，再通过协议客户端查询。通用状态查询由宿主为每台设备绑定独立的作用域。

使用 SuperCli 0.2.2 时，请在命令方法签名和 XML 参数文档中把打印机别名写作 `printername`（全小写）。框架对选项名的大小写不敏感，用户可以输入 `--printerName`。如果把方法参数写成 `printerName`，框架会生成 `--printer-name`。这个约定仅适用于命令入口，调用 SDK 时仍使用常规的 C# 命名。

驱动只在需要连接设备时读取凭据。异常消息、命令输出、日志和组件载荷中都不能包含访问码、API Key 或认证报文。原生插件与宿主同权限运行，用户应只安装信任的包。

`ReadAsync` 收到空的 `Sections` 时只发现当前设备可查询的范围。用 `SetAvailableSections` 提供 ID 和 `complete` 或 `partial`，并返回含 `printer` 根实体、空 `Sections` 的快照。ID 区分大小写，必须非空白且唯一。默认的空清单带 `partial`，表示可查询的范围尚未确定。`complete` 的空清单表示已确认无可查范围。

```csharp
using Faber.Sdk;

var discovery = new SnapshotBuilder(DateTimeOffset.UtcNow.ToString("O"));
discovery.SetAvailableSections(["status", "toolheads"], "complete");
PrinterObservation available = discovery.Build();
```

```csharp
using Faber.Sdk;

var snapshot = new SnapshotBuilder(DateTimeOffset.UtcNow.ToString("O"));
snapshot.SetCoverage("toolheads", "partial");
var head = snapshot.Root.AddChild("head-0", FaberComponents.Toolhead);
var nozzle = head.AddChild("nozzle-left", FaberComponents.Nozzle);
nozzle.Add(FaberComponents.Temperature, new Temperature(215));
PrinterObservation observation = snapshot.Build();
```

`Sections` 非空时，`ReadAsync` 为每个请求的范围返回 `complete`、`partial` 或 `unsupported`。通用 `status` 在根实体上使用 `FaberComponents.PrintStatus`。插件自定义组件应使用自己的命名空间、正整数版本和源生成的 `JsonTypeInfo<T>`。载荷必须是 JSON 对象。

`PrinterObservation` 增加发现字段后，服务指纹已更新。为 0.1.2 宿主重新发布各 RID 的原生库和清单，并整体替换旧插件。

## 0.3.5 可选部件

探测可按 section 附带 v1 只读组件，包括 `temperatures` 的 `faber.thermal-zone` 或 `faber.temperature`、`fans` 的 `faber.fan`、`lights` 的 `faber.light`，以及已有的供料器、料槽和相机组件。使用稳定实体 ID。省略 section 保留上次整项读数，空清单显式返回。字段见[服务协议](../../docs/proposals/serve-api.md#部件状态)。

## 0.3.4 可选告警

探测可附带额外 section。根实体的 `faber.alerts` v1 提供固定来源列表和按接收顺序排列的 `AlertReport`。仅完整清单可解除缺项，增量未提供的来源不生成记录。驱动过滤取消码，宿主按登记分配告警 ID。

## 0.3.3 可选任务证据

[PrintStatus.Job](StandardComponents.cs) 是 v1 组件的可选字段，无需新服务或额外设备请求。省略时宿主只展示已有字段。驱动解析设备协议，宿主核实跨报告关联。不要从文件名推测任务编号、来源或结果。

- `Phase` 在 `Active=true` 时可为 `preparing`、`running`、`paused`，在 `Active=false` 时可为 `idle`、`ended`。其他情况使用 `unknown`。
- `Plate` 为盘号。`SkippedObjectIds` 只含本单本盘确认跳过的正整数编号，不能核实时传 `null`，确定无跳件传空数组。`ErrorCode` 为设备当前报告的整数码。
- 可选 `Constraints` 给出同一观察内已核实的 `Title`、`Plate` 和 `ProjectKey`。缺测填 `null`。提供时以这里的标题作关联约束，避免将 `JobName` 中用于显示的回退文件名误作标题。`ProjectKey` 只接受规范路径 UTF-8 字节的 SHA-256 大写十六进制摘要，禁止传原路径。它只供比较，不能证明来源或单独认领任务。
- `Constraints.Interrupted` 表示本次观测内出现了不可沿用原关联的切换，例如另一活动单接手后又报原编号。孤立的异号、异盘结束增量不能单独证明切换。`NumberGap` 表示任务编号曾缺失，恢复后需要新的肯定证据。
- 可选的 `Constraints.AfterIdle` 表示本轮在当前读数之前明确见过空闲。撤销空闲前的关联和跳件，之后的完整活动报告可重新分配编号。`Interrupted` 和 `NumberGap` 从最近一次空闲后重新计算。这些标记只针对当前观测。旧驱动可省略整个 `Constraints`，组件版本及原有构造参数保持不变。
- `EndEvidence` 须关联当前任务。完整证据确认正常结束用 `finish`，明确取消用 `cancel`，明确故障结束用 `fault`，只能确认停止用 `stop`，证据冲突用 `conflict`。缺少当前任务的有效完整基线时，可用 `Phase=unknown` 和 `partialStop` 或 `partialFinish` 表示仅在增量看到停止或完成，供复核冲突。这两种值不能确认结束。已有完整基线核实的停止原因和错误码不会因可选身份字段缺测或错误码清零而消失。此时仍应隐藏失效的跳件清单。缺少判断能力时留空。所有字段不得含凭据或诊断文本。
- `EndHints` 为可选的同轮结束增量候选。按设备任务号、盘号分组，附标题、工程摘要、已知错误码及 `partialStop`、`partialFinish`、`partialFault`、`partialCancel` 或 `conflict`。不得传原始文件路径。只有增量时，服务可用匹配项排除矛盾结论，不能据此确认结束。完整停止帧缺盘号时，驱动先保守报告冲突。仅在有独立核实的盘号时，服务才可用同轮候选和完整帧本身的证据（`EndEvidenceWithoutHints`）重新核对原因。该数组不写入登记，也不发布到订阅。

## 0.3.2 可选连接探测

0.5.0 新增可选 [IPrinterStatusPolicy](IPrinterStatusPolicy.cs)。在与基础驱动相同的键上导出后，服务根据 `RequiresDeviceId` 判断是否缺设备标识，并按 `TimeoutSeconds` 提前取消查询，最长 19 秒。缺少该服务的旧驱动仍可使用，默认不额外要求设备标识，超时为 19 秒。插件应自行校验连接和控制实际传输超时。

在基础驱动相同的键上导出 [IPrinterProbeDriver](IPrinterProbeDriver.cs)。`ProbeAsync` 每次主动读取当前目标。成功返回已核实身份的全新 `status` 观测，失败只返回 `ProbeFailure` 类别。即使读数相同也要返回新的报告。宿主统一处理退避和脱敏。未导出此服务的插件继续使用 `IPrinterDriver.ReadAsync`，宿主无法从原生异常文字可靠判断认证等具体原因。

## 0.2.0 单机打印任务

用基础驱动相同的 `driver/via` 键独立导出 [三个可选服务](IPrinterJobDriver.cs)。在基础驱动发现结果中列出本机支持的 `storage` 和 `print-options` 查询。

- `IPrinterStorageDriver` 发现目标和推荐值，在设备上确定无冲突路径，并校验存储结果。宿主传入本次命令的本地文件副本。回执 `stored` 必须提供最终设备路径，失败分别标记为 `notSent`、`failed` 或 `unknown`。
- `IPrinterJobDriver` 声明开打选项，上传前校验，在开打前用最新报告复核。控制当前任务及开打都只发一次。匹配回执后可返回 `accepted`，后续观测填入 `Readback`。唯一提交标题与旧设备编号可用于补全延迟出现的编号。
- `IPrinterJobObjectDriver` 读取同一任务、同一盘的对象与可选图，跳件时重新核对身份、已跳清单和剩余件数。

`FilamentSlot.Color` 可为空。`PrintStatus.DeviceTaskId` 保留设备编号，`Active` 由驱动解释当前状态。旧插件省略这些字段时仍可查询，宿主仅在有足够证据时关联任务。[命令和文件格式](../../docs/versions/0.2.x-print-jobs.md#v020)

## 0.1.5 可选控制服务

只读驱动继续实现 `IPrinterDriver`。支持控制的插件在同一清单以相同的 `driver/via` 键导出 `IPrinterControlDriver`。若 `AcmeDriver` 同时实现这两个接口，可在基础服务注册后增加以下导出。

```csharp
services.ExportScoped<IPrinterControlDriver>(
    sp => sp.GetRequiredService<AcmeDriver>(), key: "acme/lan");
```

在单查结果的目标实体上附加一份 `FaberComponents.Controls`，声明属性和动作。示例中的 `fan` 是已创建的 `SnapshotBuilder.Node`。

```csharp
fan.Add(FaberComponents.Controls, new PrinterControls(
    Properties: [new("speedPercent", "integer", true, Unit: "%", Minimum: 0, Maximum: 100, Step: 10)],
    Actions: []));
```

使用 `Values` 指定离散的允许值，动作通过 `Argument` 声明一个参数名。操作暂时锁定时保留描述，将 `Available` 设为 `false`，用 `Reason` 说明限制。位移方向等机型相关语义写在 `Description` 中。

`ExecuteAsync` 接收一次 `PrinterControlRequest`。`Target` 为完整实体 ID，`Name` 为属性或动作名。`Operation` 为 `set` 时 `Argument` 为空，为 `invoke` 时传入参数名。`Value` 保留输入字符串。驱动必须用当前设备的新报告检查同一组约束，精确匹配目标并校验参数，每次最多下发一次控制指令。

返回 `PrinterControlResult`，用 `Source` 标明 `driver`、`transport` 或 `printer`，用 `Message` 解释结果。发送前失败返回 `notSent`。只有关联到本次请求的设备回执能返回 `accepted` 或 `rejected`，两者的来源均为 `printer`。发出后证据不足返回 `unknown`。用 `Command` 和 `Fields` 保留命令及脱敏后的原始回码和原因。接受后可用新观测填充 `Readback`，无法判断是否匹配时 `Matches` 为 `null`。读取失败时仍须保留已取得的回执。

## 持续监看与镜头发现

从 0.1.3 起，可在导出 `IPrinterDriver` 的同一清单用相同键导出 `IPrinterWatchDriver`，在同一作用域串行返回初始观测和后续变化，范围为 `status`、`temperatures`、`errors`。未实现持续监看时，宿主轮询 `ReadAsync`，一次请求这三个范围，未支持的范围要逐项标为 `unsupported`。

镜头发现沿用 `ReadAsync`。已确认存在相机时，在发现结果中列出 `cameras`，详查时在 `printer` 下添加 `cameras/<标识>` 实体和 `FaberComponents.Camera`。确认没有相机时省略发现项，单查返回空的完整范围。证据不足使用 `partial`，未实现查询使用 `unsupported`。仅支持查询的驱动仍可返回镜头详情，将两个操作字段均设为 `false` 并说明原因。

## 0.1.4 相机原始数据

0.1.3 的 `IPrinterCameraDriver` 约定返回 JPEG 或启动播放器。该接口保留兼容性，0.1.4 宿主只调用 `IPrinterCameraStreamDriver`。缺少新服务时，宿主仍可查询镜头，详情中会禁用原先允许的操作并提示更新驱动。已有禁用原因会保留。

在 `SuperCli.PluginServices.Configure` 中用同一个 `driver/via` 键导出基础服务和流服务。以下示例假定 `AcmeDriver` 实现了两个接口，也可以为相机单独注册作用域服务。

```csharp
services.ImportService<ICurrentPrinter>();
services.AddScoped<AcmeDriver>();
services.ExportScoped<IPrinterDriver>(
    sp => sp.GetRequiredService<AcmeDriver>(), key: "acme/lan");
services.ExportScoped<IPrinterCameraStreamDriver>(
    sp => sp.GetRequiredService<AcmeDriver>(), key: "acme/lan");
```

- `SnapshotAsync(string? cameraId, CancellationToken token)` 返回本次请求新采集的一个完整关键帧。交付前复核来源。
- `NextAsync(string? cameraId, CancellationToken token)` 每次返回一个实况帧。宿主在同一作用域串行调用，首次请求固定镜头，后续传入首帧返回的完整 ID。第一帧及丢包恢复后的第一帧均需包含 SPS、PPS 和完整 IDR 图像。
- 两个方法均返回 `Task<CameraStreamFrame>`。ID 为 `null` 时由驱动选择，指定了 ID 就只能使用该镜头。每次操作都要核验设备身份、当前来源及对应的操作权限，不能依赖此前的查询结果。

`CameraStreamFrame` 携带实际镜头的完整 ID、带偏移量的 `DateTimeOffset` 往返格式时间（`"O"`）、格式 `h264-annex-b`、关键帧标志和 `DataBase64`。每次只传一个 Annex B 访问单元，原始数据最多 8 MiB。Base64 仅用于插件传输，宿主校验结构并将原始字节写到标准输出。驱动无需解码、保存文件或启动外部程序。

握手至首帧、随后每次等候完整帧和宿主每帧写入各限 20 秒。宿主写完一帧才会再次读取。此间驱动应继续监测来源，避免无限缓存。来源失效后立即停止接收并丢弃未交付的帧，下一次读取报告错误。即使来源恢复也不要自动重连。响应取消令牌，作用域释放时关闭连接并等待后台任务结束。

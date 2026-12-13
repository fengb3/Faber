# Faber.Sdk

Faber.Sdk 0.1.4 提供 Faber 打印机驱动的公共接口和组件类型。驱动插件同时引用 `SuperCli.PluginSdk` 0.2.2，按宿主的运行时标识（RID）发布为 Native AOT 原生库。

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

## 自 0.1.3 起的可选服务

镜头发现沿用 `ReadAsync`，详查 `cameras` 时在 `printer` 下添加 `cameras/<标识>` 实体和 `FaberComponents.Camera`。确认没有相机时省略发现项，单查返回空的完整范围。证据不足使用 `partial`，未实现查询使用 `unsupported`。

可以在导出 `IPrinterDriver` 的同一清单用相同键导出 `IPrinterWatchDriver` 或 `IPrinterCameraDriver`。前者在同一作用域串行返回初始观测和后续变化，范围为 `status`、`temperatures`、`errors`。后者按完整镜头实体 ID 截图或播放，传入 `null` 时由驱动选择。驱动应在本次操作中重新核实能力，禁止回退到用户没有选择的其他镜头。

未实现持续监看时，宿主轮询 `ReadAsync`，一次请求 `status`、`temperatures`、`errors`，未支持的范围要逐项标为 `unsupported`。持续会话需要释放连接时，先用 `AddScoped` 注册实现，再通过 `ExportScoped` 从相同作用域解析该实例。

相机驱动的 `SnapshotAsync` 返回 `CameraSnapshot`，包含实际镜头的完整 ID、带偏移量的 `DateTimeOffset` 往返格式时间和 Base64 JPEG（解码后最多 8 MiB）。宿主负责写文件。`LiveAsync` 在播放器关闭后完成。仅支持查询的驱动仍可返回镜头详情，两个操作字段均设为 `false` 并说明原因。

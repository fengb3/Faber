# Faber 打印机驱动 SDK 与组件快照设计

**已确认并进入实现 · 2026-12-09**　适用于 Faber CLI、Faber.Sdk、随包驱动和第三方驱动作者。改造前的基线为 Faber `7781600`，插件机制以 SuperCli 0.2.2 正式包为准。[实施记录](../plans/2026-12-09-printer-driver-plugins.md)列出实现范围和验收结果。

## 1. 用户和驱动作者会得到什么

用户安装对应平台的 Faber CLI 主包，解压即有拓竹 LAN 和 Moonraker 两个驱动。手动安装第三方驱动时，将兼容的插件包解压到 `~/.faber/plugins/<插件 ID>/`。下次启动可用 `printer register --help` 查看插件提供的注册命令，用 `printer status` 查询设备。插件还可以添加品牌专属命令。移除插件后，用户仍能查看、改名或删除已有登记。

驱动作者实现一个协议客户端。它可以只提供通用状态，也可以返回若干喷嘴、供料单元和槽位的详细观测，或提供品牌命令。同一品牌的多种型号可由同一个驱动处理。新增配件或品牌专有数据无需给公共状态对象增加字段。首版聚焦本机登记和只读查询，插件由用户手动安装和移除。`faber plugin` 系列管理命令留待后续设计。打印控制、长期遥测存储、在线插件市场、pip 和 npm 发布留给独立需求。

**本次交付范围。** 目标版本为 `0.1.1`。拓竹和 Moonraker 通过同一套驱动接口返回打印机基础信息、单次打印状态和已支持的部件信息。保留 `printer status` 既有的进度百分比、层数和预计剩余分钟，以及设备未提供读数时的 `null` 语义。

**后续需求。** 内置相机枚举、单帧拍照、实时视频和持续观察打印进度留到后续版本，由驱动按设备能力提供。0.1.0 初版源码（`dd3ad88`）没有 `printer camera` 或 `printer watch` 命令。[命令路由评审稿](../../printer-routes.md)保留了这些候选路由和拓竹示例。本次主程序和随包插件不注册这些命令，SDK 也不增加相机或持续订阅接口。第 5 节的组件快照仅记录一次查询得到的设备数据。

## 2. 方案选择

| 方案 | 对 Faber 的影响 | 结论 |
|---|---|---|
| 普通 .NET 宿主动态加载托管驱动 | 可以直接在宿主 DI 注册第三方对象，纯托管 DLL 可以跨平台。宿主需要支持动态加载，品牌命令还需要托管分派入口。 | 与主程序必须 Native AOT 的要求冲突。 |
| Faber 自定义原生驱动入口，并复用 SuperCli 的命令入口 | 可以保留 Native AOT。Faber 需要自行维护状态传递、宿主回调、作用域、错误和取消。 | 在核对 SuperCli 0.2.2 后放弃。 |
| **SuperCli 0.2.2 双向服务代理** | 宿主导入驱动，插件导入本次选定的设备。服务和品牌命令可在同一插件中注册，也支持纯服务插件。 | **采用。** Faber 定义业务接口，SuperCli 生成原生代理。 |

主程序和插件都按操作系统及 CPU 架构分别 Native AOT 发布。宿主与插件引用同一版 Faber 契约程序集，插件另引用匹配的 `SuperCli.PluginSdk`。驱动与命令之间共享的是插件自己的 DI 实现，不跨原生边界传递 CLR 对象。有关 ABI v2、服务指纹和作用域，见 [SuperCli 发布说明](https://github.com/fengb3/SuperCli/blob/0e03e172f4396391d9a31fbf76db3fd8b217fe36/README.md#upgrading-existing-hosts-and-plugins-to-service-abi-v2)和[服务注册示例](https://github.com/fengb3/SuperCli/blob/0e03e172f4396391d9a31fbf76db3fd8b217fe36/tests/PluginFixtures/ExporterB/Services.cs)。

## 3. 发现、登记和目标选择

| 插件来源 | 宿主从哪里加载 | 谁负责更新 |
|---|---|---|
| 随包的拓竹 LAN、Moonraker | 当前这份 Faber 安装包内的 `plugins/<插件 ID>/` | 随主程序安装、升级和回退。并存的 Faber 版本各用各自的随包驱动，无需复制到用户目录。 |
| 手动安装的第三方驱动 | 默认 `~/.faber/plugins/<插件 ID>/`。Windows 对应 `%USERPROFILE%\.faber\plugins\<插件 ID>`。显式设置 `FABER_HOME` 时改用该目录下的 `plugins/`。 | 用户退出 Faber 后，在这里解压、整包替换或移除插件，下次启动生效。各安装渠道共用同一用户路径，插件仍需匹配运行中的宿主契约和平台。 |

主发布物是按 RID 构建的自包含二进制主包，同一版本的多平台产物可由 CI 一起发布。`.NET tool` 和未来的 pip、npm 封装都应保留随包驱动，并沿用上表中的用户路径。插件布局不改变现有登记和凭据的存储位置。

- **发现。** Faber 将安装包内的插件目录和用户插件目录交给同一个 SuperCli 加载器。两处沿用同一套 SDK 和包结构，每个插件子目录都包含同一次发布生成的 `*.supercli.json`、匹配当前 RID 的原生库及其依赖。用户目录尚不存在时跳过该目录，随包驱动照常可用。
- **路由。** 保留登记中的 `driver`、`via` 两个字段。两段标识使用规范小写，不含 `/`，服务以 `driver/via` 为 DI key，例如 `bambu/lan`。处理用户输入和历史登记时沿用不区分大小写的匹配，再生成规范 key。宿主按 manifest 中的服务声明建立索引，SuperCli 按清单合并命令帮助。所有已发现插件均参与冲突检查。同一驱动 key 或同一命令路径被两个插件声明时，报出冲突项和双方清单路径。扫描顺序不决定优先级。
- **当前打印机。** 需要指定设备的命令声明局部选项 `--printerName`。品牌查询在本次命令的作用域中选定设备，宿主核对驱动 key 后才返回连接或凭据。遍历全部打印机时，每条登记创建独立作用域，在读取完成或取消后释放。加载的原生插件拥有宿主进程的权限。
- **卸载。** `list`、`info`、`rename`、`remove` 只依赖登记格式及宿主凭据库。登记文件加载时检查字段、ID 和别名完整性，`printer register <驱动>` 和 `printer connection set` 使用驱动校验连接。这样一条失去驱动的登记不会妨碍另一台设备。查询该设备时报告缺少的 key。重新安装兼容驱动后沿用原登记。此行为覆盖正常移除完整插件包。残留或损坏的清单属于插件配置错误。[现有登记加载逻辑](../../../src/Faber.Cli/Registry/PrinterRegistry.cs)

## 4. SDK 服务契约

宿主导出 scoped 的 `ICurrentPrinter` 和 `IPrinterCommandHost` 并导入 `IPrinterDriver`。注册命令通过 `IPrinterCommandHost.RegisterAsync` 保存登记，品牌命令通过 `SelectPrinter` 选择设备。驱动构造函数可以注入当前设备服务，构造时不取设备，因登记校验发生在设备绑定之前。

```mermaid
flowchart LR
    status["宿主 printer status / inspect"] -->|"按 driver/via 解析"| proxy["IPrinterDriver 代理"]
    proxy --> client["插件的协议客户端"]
    command["插件品牌命令"] -->|"构造函数注入"| client
    client -->|"GetTarget / ReadCredential"| current["宿主 ICurrentPrinter"]
    current --> registry["本次作用域绑定的登记和凭据"]
    client --> device["设备 MQTT / HTTP"]
```

```csharp
public interface IPrinterDriver
{
    CredentialInput? CredentialInput { get; }
    ConnectionCheck CheckConnection(PrinterConnection connection);
    Task<PrinterObservation> ReadAsync(
        PrinterReadRequest request, CancellationToken cancellationToken);
}

public interface ICurrentPrinter
{
    PrinterTarget GetTarget(string expectedDriverKey);
    string? ReadCredential(string expectedDriverKey);
}

public sealed record PrinterConnection(string Host, string? DeviceId = null);
public sealed record PrinterTarget(string Name, PrinterConnection Connection);
public sealed record ConnectionCheck(string? Error, string? CredentialEndpoint);
public sealed record CredentialInput(
    string EnvironmentVariable, string Prompt,
    string EmptyInputMessage, string? MissingForStatusMessage);
public sealed record PrinterReadRequest(string[] Sections);
```

`CheckConnection` 离线校验候选参数，可在尚无登记时调用。成功返回 `Error = null`，失败返回可显示的中文原因。`CredentialEndpoint` 表示驱动视为同一凭据适用对象的规范端点，由宿主在更新连接时比较。`CredentialInput = null` 表示驱动没有通过 Faber 录入凭据的需求。

`GetTarget` 和 `ReadCredential` 都限定到已绑定的设备和匹配的 key，调用者不能传其他别名去取凭据。单机命令未选设备或驱动不匹配时，在联网前失败。驱动在需要使用凭据时才调用 `ReadCredential`。宿主保留现有连接版本及凭据读前读后核对，防止并发修改期间把旧调用的凭据用于新端点。一个作用域内复用选中的目标和连接版本，不能在读取凭据时悄悄改选同名的新登记。

旧 SDK 的 `ReadStatusAsync(connection, Func<string?>, token)` 和快照中的 `DateTimeOffset` 已在正式包上做过编译对照。前者的委托参数触发 SCGEN204，后者作为服务 DTO 字段触发 SCGEN205。新 SDK 用宿主服务方法保留按需读取的语义，并将观测时间以文本传过边界。内置驱动要迁移到新接口并重新发布。现有单机状态查询、登记数据和凭据继续兼容。新增登记改用 `printer register <驱动>`，旧脚本中的 `printer add` 需要迁移。

### 内置驱动兼容行为

| 项目 | 拓竹 LAN | Moonraker |
|---|---|---|
| 登记和读状态 | 登记时可省略序列号，读状态时先要求序列号，再取 LAN 访问码。保留 MQTT、TLS 证书及序列号校验。 | 登记支持 IP、主机名和 HTTP(S) 服务根地址，保留现有端口和规范化规则。受信任客户端可匿名查询。 |
| 凭据输入 | `FABER_BAMBU_ACCESS_CODE`、隐藏输入和缺失提示沿用现有行为。 | `FABER_MOONRAKER_API_KEY` 和隐藏输入沿用现有行为。缺 Key 可继续查询。 |
| 更新连接 | 返回空的凭据端点。单纯改变地址沿用现有规则。 | 返回包含协议、主机和有效端口的规范值。等价写法保留 Key，换端点清除 Key。 |

两者共用宿主的保存和删除逻辑。状态查询先读已保存凭据，再按驱动配置读环境变量。`printer register <驱动> --prompt` 使用隐藏输入，未指定时按现有方式从环境变量读取。`auth set` 保留原有输入优先级。宿主继续按连接方式变化、已登记序列号变化及端点变化决定是否清除旧凭据，并保持登记写锁、回滚和文件权限语义。改名保留登记 ID，移除登记时删除其凭据。凭据不属于组件载荷或正常输出。[输入规则](../../../src/Faber.Cli/PrinterAccessCodeInput.cs) · [凭据存储](../../../src/Faber.Cli/Credentials/PrinterCredentialStore.cs)

## 5. 一次读取返回一份组件快照

`ReadAsync` 接收去重后的范围名，一次调用可以读取多个范围。驱动决定用一次 MQTT 报告、若干 HTTP 查询或其他手段完成这一轮采集。摘要和硬件一起请求时，从同一轮观测产生结果。`ObservedAt` 是这次观测的带偏移时间，使用 .NET 的往返格式 `O`。

```csharp
public sealed record PrinterObservation(
    string ObservedAt, SectionResult[] Sections,
    PrinterEntity[] Entities, PrinterRelation[] Relations);

public sealed record SectionResult(string Section, string Coverage);
public sealed record PrinterEntity(string Id, PrinterComponent[] Components);
public sealed record PrinterComponent(string Type, int SchemaVersion, string PayloadJson);
public sealed record PrinterRelation(string From, string Kind, string To);
```

**实体。** 每份快照都包含一个 ID 为 `printer` 的根实体。可独立辨识、可挂数据或需要被引用的部件使用独立实体，例如 `head-0`、`nozzle-left` 和 `ams-1/slot-0`。ID 在本机内唯一，对同一可辨识部件应跨查询稳定。SDK 将 ID 作为不透明字符串。调用者不依赖数组位置或拆分 ID 推导结构。

**组件。** 实体可以没有组件，也可以挂多个不同类型的组件。同一实体同一类型最多一份。公共类型归入 `faber.*`，品牌类型使用自己的命名空间。协议用 `(Type, SchemaVersion)` 辨识载荷，版本为正整数。不兼容的字段或含义变化使用新版本。作者侧用泛型 helper 和源生成的 `JsonTypeInfo<T>` 写入组件。跨边界载荷为一个 JSON 对象的文本。面向用户的详细 JSON 将其作为 `payload` 对象写出，保留未知类型、未知版本和未知属性的 JSON 数据。这个承诺针对兼容的 ABI 与服务指纹。改变服务接口或外层 DTO 形状需要协同升级。

**关系。** `contains` 表示父实体包含子实体，`feeds` 从供料单元指向确认可供料的喷嘴。关系两端必须出现在本次快照，按 ID 关联。`AddChild` 自动生成包含关系，跨设备连接、由 ID 前缀猜测父子关系和悬空引用均不属于本协议。只请求供料器时可以省略指向未请求喷嘴的边。需要完整接线图时同时请求两个硬件范围。

**完整性。** 对请求的每个范围返回一个结果。未请求的范围省略。`complete` 表示驱动已经获得该范围定义的清单或摘要，允许可选数值未知。`partial` 表示驱动支持该范围但本次只能确认部分信息。`unsupported` 表示驱动对当前目标无法提供该范围。因而 `feeders=complete` 且无供料单元表示确认没有供料器，`partial` 且无实体表示尚无法确认。设备离线或请求被取消由调用失败表达。拓竹完整报告可以建立基线，增量省略的字段沿用本次已知观测。不能据此推断部件已移除。硬件型号的理论最大配置也不能代替实际观测。[现有拓竹报告合并](../../../src/Faber.Drivers.Bambu/BambuReports.cs)

### 首批公共范围和组件

| 范围 | v1 组件及 JSON 载荷 | 语义 |
|---|---|---|
| `status` | 根实体的 `faber.print-status`，含 `state`、`jobName`、`progressPercent`、`layer`、`totalLayers`、`remainingMinutes`、`nozzleCelsius`、`bedCelsius` | 通用驱动必备。成功时返回一份摘要，各项允许沿用旧约定返回 `null`。采集时间取顶层 `observedAt`。 |
| `toolheads` | `faber.toolhead`、`faber.nozzle` 为标记组件，载荷为 `{}`。`faber.temperature` 为 `{"celsius":215.0}` | 可选。打印头与喷嘴分别建模。实际观测到的温度挂在对应实体上。 |
| `feeders` | `faber.filament-feeder` 为标记组件。`faber.filament-slot` 含 `occupied` 和 `material` | 可选。空槽仍是槽位实体。`occupied` 可为 true、false 或 null。无法识别材料时 `material` 为 null。 |

不要求为每种型号注册一个服务。两台相同型号的打印机也可以产生不同的部件清单。如果只知道拓竹 MQTT 的整机 `nozzle_temper`，就填写旧摘要。若仅知道两个喷嘴各自的读数，就分别挂温度组件。禁止从第一个喷嘴或均值猜测旧字段。Moonraker 原有摘要继续映射 `print_stats`、`display_status` 等对象。扩展详情时由驱动发现配置的对象再查询。[Moonraker 状态映射](../../../src/Faber.Drivers.Moonraker/MoonrakerStatus.cs)

## 6. 作者示例和调用路径

拓竹插件在 SuperCli 生成的注册入口导入宿主服务，将一个 scoped 的协议客户端按 key 导出。纯服务插件可以没有任何命令。

```csharp
// namespace SuperCli;  PluginServices.Configure(IServiceCollection services)
services.ImportService<ICurrentPrinter>();
services.AddScoped<BambuLanClient>();
services.ExportScoped<IPrinterDriver>(
    sp => sp.GetRequiredService<BambuLanClient>(), key: "bambu/lan");
```

`faber printer inspect --printerName bench` 经 keyed 代理调用 `ReadAsync`。`faber bambu ams list --printerName bench` 则由插件的命令类在构造函数注入 `BambuLanClient`。两条路径共用目标校验、凭据读取和协议解析。通用查询把设备报告转为公共组件，品牌命令可直接使用协议客户端的品牌方法。在同一作用域内解析到同一实例。分别运行 CLI 会有新的进程和作用域。Moonraker 可用同样的注册方式，让通用状态和品牌 `moonraker server-info` 共用 HTTP 客户端及 API Key 选择逻辑。

```csharp
var head = snapshot.Root.AddChild("head-0", FaberComponents.Toolhead);
var nozzle = head.AddChild("nozzle-left", FaberComponents.Nozzle);
nozzle.Add(FaberComponents.Temperature, new Temperature(215));
var ams = snapshot.Root.AddChild("ams-0", FaberComponents.Feeder);
ams.AddChild("ams-0/slot-0", FaberComponents.Slot, new FilamentSlot(true, "PLA"));
ams.ConnectTo(nozzle, "feeds");
```

上述值仅用于说明作者 API。实际驱动遍历已经确认的部件。举例说，双喷嘴、两台四槽 AMS 的完整示例共有 14 个实体，包括根实体、一个打印头、两个喷嘴、两台 AMS、八个槽位。13 条包含边描述设备结构，两条供料边描述左右喷嘴的接线。宿主沿供料边及包含边即可找到某个喷嘴可用的已装载材料，无需解析品牌 MQTT 字段。

## 7. CLI 输出和失败行为

| 调用 | 行为 |
|---|---|
| `printer status --printerName bench` | 只请求 `status`。维持既有单对象输出，包括 `printerName`、`source`、`observedAt` 和上述八个状态字段。字段名、单位、null 及既有输出格式选项均兼容。 |
| `printer status` | 新的多机形式。建议按现有别名排序查询每条登记并返回数组，空登记返回 `[]`。每台一个作用域，其中一台失败仍返回其他设备的结果。具体错误包和退出码见下文。 |
| `printer inspect --printerName bench` | 新的详情入口。首版默认请求 `toolheads` 和 `feeders`，输出 `observedAt`、`sections`、`entities`、`relations`。适用于通用及品牌组件。 |
| `printer inspect --printerName bench --section acme.chamber` | 建议提供可选的单值 `--section`。指定后只请求该范围，宿主原样转交范围名。驱动不支持时可正常返回 `unsupported`。插入已有公共范围的品牌组件会随默认详情直接出现。 |
| 品牌命令 | 由插件声明命令树和输出。需要设备别名的命令声明局部选项 `--printerName`。需要已登记设备的命令在实际获取目标时校验。无需目标的品牌操作无需读取当前设备。 |

范围名与组件类型分别标识“查什么”和“读到了什么”。例如 AMS 干燥状态可以作为 `bambu.ams-drying` 组件随 `feeders` 返回。若驱动新增独立的机箱湿度查询，可以在驱动说明中公布 `acme.chamber`，用户通过上述选项请求它。首版按已知名称查询，自动列举插件全部可查范围留待后续需求。

**拟定的多机输出约定。** 数组每项固定为 `{printerName, status, error}`。成功时 `status` 是对应单机命令的完整 JSON 对象、`error` 为 null。失败时 `status` 为 null，`error` 为 `{code,message}`。首版约定缺驱动为 `driver_unavailable`，其余设备查询失败为 `query_failed`。全部成功或空登记返回 0，存在设备失败时输出完整数组并返回 1。显式取消按当前 CLI 约定返回 130，不承诺输出未完成的数组。现有带别名的命令维持原错误流和退出行为。跨边界业务异常在宿主映射为可读错误，配置错误与用户取消分别处理，避免将凭据或原始认证报文写进错误输出。

## 8. 验收依据与尚待验证的边界

| 场景 | 通过条件 |
|---|---|
| 基础信息与命令范围 | 在仅安装主程序和两个随包驱动的环境检查命令帮助和分派。`printer camera` 和 `printer watch` 均为未知命令。分别用拓竹、Moonraker 的固定输入验证单次 `printer status` 保留进度、层数和剩余时间字段，读数和空值与原驱动一致。 |
| 升级和兼容 | 将旧版创建的拓竹及 Moonraker 登记和凭据放到隔离的 `FABER_HOME`，通过**发布后的 Native AOT 主程序**执行原有命令。检查单机 JSON、空值、中文错误、访问码输入优先级、端点切换、旧登记兼容和并发修改保护。登记及凭据 JSON 读写需经过 AOT 验证。[现有 CLI 用例](../../../tests/Faber.Tests/CliTests.cs) · [登记用例](../../../tests/Faber.Tests/PrinterRegistryTests.cs) |
| 随包驱动与多版本共存 | 在没有用户插件目录的环境运行发布包，拓竹和 Moonraker 均可用。让两份独立安装的 Faber 共用同一用户目录，确认两者各自加载包内的驱动，均能发现兼容的用户插件。升级或回退其中一份，另一份随包驱动和用户插件文件保持不变。 |
| 手动安装与移除 | 将独立发布、RID 匹配的纯驱动和带命令驱动解压到默认用户插件目录，重启后可查状态，帮助可见品牌命令。设置 `FABER_HOME` 时仅从其 `plugins/` 发现用户插件，随包驱动仍可用。移除用户插件后，其登记可列举、查看、改名、移除，其他驱动照常查询。保留原登记并重装可恢复查询。 |
| 跨目录冲突 | 分别构造用户插件与随包插件声明相同驱动 key、相同命令路径的情况。两种情况均报告冲突项及双方清单路径，交换扫描顺序也不能静默覆盖。 |
| Moonraker 双向调用 | 两个登记分别指向不同端点和 Key，逐机查询及品牌命令都命中正确设备。纯驱动在命令清单为空时也可被调用。核对取消、错误端点、缺凭据、换端点及作用域之间的数据隔离。 |
| 拓竹组件与品牌复用 | 固定双喷嘴、双 AMS 样本验证 14 个实体、15 条关系、八个槽位、正确材料与温度。品牌 AMS 明细与通用组件一致。错选 Moonraker 设备要在读取访问码前被拒绝。真机或可信原始 MQTT 录制用来确认型号、部件稳定 ID 和实际接线。缺失依据时相应范围返回部分或不支持。 |
| 开放组件与发布包 | 给已有插件新增未知品牌组件及未知版本，旧宿主的详细 JSON 能保留载荷对象，已知状态仍可读。验证默认公共范围附带的品牌组件、按名称请求的新增范围，以及不受支持的范围。检查清单/原生库配对、重复 driver key、服务指纹不匹配、命令路径冲突和实际发布的每个 RID。 |

此前的 **Windows x64 独立验证**使用 NuGet 正式版 SuperCli 0.2.2。Moonraker 验证使用真实驱动代码和回环 HTTP 服务。拓竹验证使用已归一化的模拟报告及内存登记。它们验证了代理、组件及命令复用。拓竹示例没有实测双喷嘴或 AMS 的真机 MQTT 字段，也没有对其他平台、完整 Faber CLI 和各发行渠道执行验收。

**实施状态。** 本轮采用上述 SDK 契约、插件目录、多机查询和组件详情设计。主包配置了 `win-x64`、`linux-x64`、`osx-arm64` 三个发布目标。本机验证、CI 验收范围和设备验证限制见[实施记录](../plans/2026-12-09-printer-driver-plugins.md)。

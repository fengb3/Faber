# Faber 0.1.1 打印机驱动插件实施记录

本记录对应 0.1.1 的只读驱动改造。用户解压兼容插件后即可查询已登记打印机，随包的拓竹和 Moonraker 通过同一接口工作。该版本的兼容要求见[0.1.1 SDK 设计](../specs/2026-12-09-faber-printer-driver-sdk-design.md)。各系列的规划入口见[项目路线图](../../../ROADMAP.md)。

## 公共约束与重点检查

.NET 10，SuperCli 与 SuperCli.PluginSdk 固定为 0.2.2。宿主和插件都发布为当前 RID 的 Native AOT 产物。既有登记与凭据文件留在原地。主包与用户插件目录合并发现，重复路由明确报错。保留单机命令参数、JSON、Markdown 和取消语义。相机和持续监看不在交付范围。版本采用用户给出的第一个候选 0.1.1，不自动发布。

重点检查移除插件后加载旧登记，跨设备作用域读取凭据，增量报告中省略的部件，未知组件的 JSON，以及多目录同名路由。各项分别在下面的任务中验证。

## 1. Faber.Sdk

- [x] 在 SDK 测试覆盖重复部件、跨快照关系、非对象载荷和未知类型。验证旧 SDK 无法满足契约。
- [x] 在 `src/Faber.Sdk` 定义设计稿第 4、5 节的 DTO、`ICurrentPrinter` 与 `IPrinterDriver`，加入 `SnapshotBuilder` 和基于 `JsonTypeInfo<T>` 的公共组件。保留供协议解析器内部复用的旧状态记录。
- [x] 构建 SDK 并运行组件测试，检查 Native AOT 序列化不依赖反射。

## 2. 两个独立的官方插件

- [x] 拓竹在 `tests/Faber.Tests` 用固定报告和回环 MQTT 验证摘要、增量、组件完整性与缺凭据顺序。Moonraker 用回环 HTTP 验证请求路径、端点、匿名和 API Key，以及枚举对象之后的部件状态。
- [x] 分别改造 `src/Faber.Drivers.Bambu` 与 `src/Faber.Drivers.Moonraker`，通过 `PluginServices.Configure` 导入当前设备，导出 keyed scoped 驱动。沿用现有 MQTT/TLS 和 HTTP 协议。品牌只读命令复用同一 scoped 客户端。只映射可证实的数据，未知范围返回 unsupported。
- [x] 单独发布两个插件，核对清单中的 key、命令、原生文件。协议测试不得依赖真实打印机。

## 3. 宿主、登记与凭据

- [x] 扩展 `PrinterRegistryTests`、`AccessCodeSelectionTests` 和 CLI 测试，覆盖驱动缺失、用户目录隔离、同名机器替换、大小写与端点更改。
- [x] 修改 `src/Faber.Cli/Program.cs`、`PrinterDrivers.cs`、`Registry/PrinterRegistry.cs` 与凭据序列化。导入按 key 选择的驱动，导出 scoped 当前设备。绑定登记 ID 和连接版本。宿主没有官方驱动项目引用。保留写锁、文件权限和原错误处理。
- [x] 修改 `PrinterCommands.cs` 返回兼容的单机状态、排序的多机结果及可指定范围的 inspect。用源生成元数据输出并保留未知组件。运行既有和新增测试。

## 4. 发布与验收

- [x] 为发布脚本和 CI 加入各 RID 的编译、两处插件目录和重复 key/命令检查。主包产物包含原生可执行文件、配套插件和清单。`.NET tool` 使用同一套随包驱动。更新 README 的安装命令、版本、升级行为与驱动作者示例。
- [x] 运行 `dotnet test tests/Faber.Tests`、`python -B -m unittest discover -s tests/release -v`，用临时 FABER_HOME 和实际发布包测试单机、多机、品牌命令、兼容旧登记、移除插件及帮助。非本机平台由对应 CI runner 执行。
- [x] 独立审查最终差异，修复可复现问题。记录已实测平台、未验证的设备数据与发布包路径。

## 验收记录

- Windows x64，.NET 10。全部 132 项 .NET 测试、23 项发布规则测试通过。用本地的 `.NET tool` 安装和实际解压的原生 ZIP 运行过状态、凭据和品牌命令。产物位于 `artifacts/release/win-x64/`。
- [纯服务第三方插件](../../../tests/fixtures/StatusPlugin/Driver.cs)只引用打包后的 SDK。通过[原生宿主验收脚本](../../../tests/plugins/third_party_smoke.py)验证按设备选取目标、未知组件、目录冲突、移除及重装。驱动提前结束、无效快照和含已发凭据的错误均按设备隔离。
- 拓竹使用回环 MQTT/TLS 和[公开诊断的脱敏部件样本](../../../src/Faber.Drivers.Bambu/hardware-reports.md)。Moonraker 使用回环 HTTP 服务。未连接实际打印机。Linux x64 和 macOS arm64 的验证已纳入 CI，本地未运行这两个平台的发布包。

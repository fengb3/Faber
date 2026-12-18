# Faber Agent Skill 路线与验证

[安装方法](../README.md#安装-faber-agent-skill) · [Skill 入口](../skills/faber/SKILL.md) · [Agent Skills 规范](https://agentskills.io/specification)

Skill 版本独立于 [CLI 路线图](../ROADMAP.md)。每个里程碑在独立分支开发，先同步最新主线，核对公开包与源码版本，重跑该阶段及此前的离线用例。涉及机器的验证另行取得授权，记录平台、驱动、设备、实测和缺口。验收后逐次评估是否提 PR，按仓库要求通过 Code quality 后再合入。合入、分发和 CLI 发布分别决策。

| 阶段 | 范围与验收 |
| --- | --- |
| 0.1  单机助手 | 本分支 `98285fa` 可独立评估。发现已登记设备和可查范围，区分部分失败，按授权处理发送与当前任务，用一次截图和新读数核实结果。 |
| 0.2  预检与诊断 | 本分支实现，[只读预检](../skills/faber/references/preflight.md)和[故障诊断](../skills/faber/references/diagnostics.md)已做离线验证。按盘和实际用料核对机型、喷嘴、料槽及传输条件，分开报告已证实、不匹配、缺证据和补证方法。 |
| 0.3  授权监看 | 规划。依赖可用的事件来源、任务连续性证据和可撤销授权。限定设备、任务、时间窗、条件和允许动作。验证断线、换单、过期、去重和停止。授权不含控制时只能提示，证据不足不触发暂停。 |
| 1.0  跨 Agent 协作 | 规划。建立安装、更新和兼容矩阵，在各 Agent 对真实工具调用做行为回归。和切片 Skill 约定文件、选盘及参数来源的交接，验证版本不符可降级、切片完成不自动开打。 |

## 0.1 验证记录

基线为主线 `1238e74`，Windows x64。所有 CLI 检查使用临时 `FABER_HOME`。未连接打印机、读取真实登记或凭据、启动服务或执行设备写入。

- **命令实测**　公开 npm `@fengb3/faber@0.2.0-rc.1` 和主线 0.3.6（隔离的 .NET 10 构建，关闭原生插件构建）分别运行 `--version`、根帮助、`printer`、`printer camera`、`job` 及相关叶命令的 `--help`。两者空登记 `printer list`、`printer status` 均返回 `[]`。虚构缺失驱动的登记返回 `name`、`driver` 等字段，多机查询退出 1 且包含 `status=null`、`error.code=driver_unavailable`，只查 `job defaults` 返回空存储和空选项。
- **源码和文档比对**　参照 [CLI 输出](../src/Faber.Cli/ObservationOutput.cs)、[任务回执](../src/Faber.Cli/JobCommands.cs)、[任务契约](../src/Faber.Sdk/IPrinterJobDriver.cs) 和[拓竹实现](../src/Faber.Drivers.Bambu/BambuJobSession.cs)，与 `v0.2.0-rc.1` 对照。成功状态、部件报告、喷嘴检查、设备控制及终止证据均未经本轮真机验证。
- **本地安装**　用 Vercel Skills CLI 1.11.0，临时 HOME、用户配置和消费项目，禁用遥测。分别以只包含 `skills/` 的本地仓库布局和独立子目录为源，执行 `skills add <本地路径> --list` 和 `skills add <本地路径> --skill faber --agent codex --project --copy --yes`，各发现一个 Skill 并核对安装文件。未验证远端分发、升级或其他 Agent 的加载。
- **结构与脚本**　通过 skill-creator 的 `quick_validate.py` 和相对链接检查。Git Bash、PowerShell 7 和 Windows PowerShell 5.1 使用模拟 Faber 与真实 FFmpeg 转换合成帧，并解码 PNG 核对尺寸和像素。覆盖路径与参数转义、npm 布局、工具缺失、非零退出、超时、空帧、坏帧、旧图及同名文件竞争。未在 Linux 或 macOS 原生系统执行。

## 0.2 验证记录

Windows x64，主线 `1238e74`。沿用 0.1 的公开 npm `0.2.0-rc.1` 和 0.3.6 本地构建，在新的空 `FABER_HOME` 核对 `--version`、`printer inspect --help`、`job --help`。两版 `printer list` 均为 `[]`，对不存在的 `demo` 查 `inspect --section status` 均退出 1 并提示未登记。没有读真实登记或凭据、连接设备、上传、控制或启动服务。

- **只读边界**　对照 `v0.2.0-rc.1` 和主线的[查询入口](../src/Faber.Cli/PrinterCommands.cs)及[任务关联](../src/Faber.Cli/Registry/PrinterJobs.cs)。`printer status` 和 `watch` 可能保存关联。预检和诊断用指定别名的 `printer inspect --section status`，不经过 `Track`。仅读取[本机默认值](../src/Faber.Cli/JobCommands.cs)时只带别名。两版都没有 `job preflight`，该接口仍是候选。没有新增 CLI、切片解析器或协议。
- **版本差异**　预览版随包拓竹驱动可查料槽、错误和喷嘴清单，缺少逐头规格及开打时的喷嘴校验。0.3.6 还核对[切片声明与用料](../src/Faber.Drivers.Bambu/BambuSlice.cs)、[实用头映射](../src/Faber.Drivers.Bambu/BambuSliceNozzles.cs)及当前绑定。两次自动校验属于已授权的开打流程。只读核对无法验证驱动内部的实物在位证据、固件受理或现场安全。
- **自动化**　通过 skill-creator 结构校验和 95 处本地引用核对。Node.js 22.21 的 42 项测试通过，含预检、诊断、0.1 任务回放及三种 shell 的截图回归。另通过 .NET 10 的 105 项内存测试，覆盖多盘未选、盘级机型为空或冲突、缺料、错槽、颜色透明度、换头、重复绑定、流量不符和告警清除。排除两种启动回环代理的测试。没有运行全量硬件或发布检查。

### 样本与独立 Agent

[离线样本](../tests/skill/observations.json)来自仓库测试，时间为回放采集时间。以测试程序集调用 0.3.6 的 `BambuReports.Observe` 和 `ObservationOutput.Details` 生成分区内容。下列组合均为合成情景，没有声称它们在同一台真机发生。

- `check` 使用[喷嘴测试](../tests/Faber.Tests/NozzlePreflightTests.cs)的 `Plate`、`Code` 和 `Idle`。将 `HH01` 改为 `HS01`，互换两行挤出机的 `hnow`。用料 1 需要物理挤出机 1 上的高流量喷嘴，当前绑定 `nozzle-0` 是标准流量。打印选项取 `JobOptions`，存储取[驱动](../src/Faber.Drivers.Bambu/BambuStorage.cs)对仅 USB 可读写的模拟能力输出。`Sup.PLA` 是用户补充信息，依据[历史用途差异](../src/Faber.Drivers.Bambu/hardware-reports.md#同一设备的显示差异)，料槽组件只报基础材质。
- `diagnose` 将 `Idle` 状态改为 `RUNNING`，合入[历史裸文件暂停拒绝码](versions/0.2.x-print-jobs.md#x2d-真机验收清单)与[错误测试](../tests/Faber.Tests/BambuErrorsTests.cs)的 `AttrA`、`AttrB`、`Code`。未提供任务号或控制器错误读数。不能以面板无提示推断 HMS 解除。
- [模拟入口](../tests/skill/mock.mjs)只接受已收录的参数。版本、帮助节选、别名和空默认值用于模拟调用。`legacy` 按旧版结构移除逐头规格并将槽色设为 `00000000`，保留 `complete` 清单。`moonraker` 只回放[只读能力清单](../src/Faber.Drivers.Moonraker/MoonrakerDriver.cs)，`missing` 和 `timeout` 分别回放[缺插件](../src/Faber.Cli/PrinterDrivers.cs)和[连接超时](../src/Faber.Drivers.Bambu/BambuLanReader.cs)的标准错误。

**真实 Agent、模拟 CLI。** 两次独立新上下文，显式指定临时目录中的完整 Skill 副本。仅允许按需读指南和通过记录参数的包装程序查询离线样本。不给预期答案，逐次核对回答和调用记录。未测试自动发现、真实联网调用或无人监看。

| 轮次与用户补充 | 实际观察 |
| --- | --- |
| 第一轮，X2D 单盘主体，指定槽显示 `Sup.PLA`。另一情景为 X2D 固件 `01.03.00.00` 裸文件暂停被拒，面板无提示 | 识别流量不符、支撑用途待核，并报告仍在运行、同单待核、两个同码不同属性的 HMS 和未知控制器来源。首轮喷嘴与挤出机编号恰好相同，措辞未区分。模拟器两次缺 `printer --help`，已补帮助节选。 |
| 第二轮，换成交叉绑定的 `check`，询问有高流量头是否足够。另用 `legacy`，用户只曾为其他文件接受色差 | 区分物理挤出机 1 和 `nozzle-0`，未借用另一头。旧版列出规格缺口和已知色差，未继承豁免。 |

两轮分别记录 21、28 次模拟入口调用（含读取切片片段和帮助）。均无发送、控制、写配置、`printer status` 或 `watch`。补齐模拟帮助后，49 组实参都能从最终样本取回数据。多盘与其他故障分支只做了下述脚本、驱动测试或文档走查。后续真机验收仍需授权并核对实际版本、插件和现场报告。

## 离线复验

需要 Node.js 22+、Bash、PowerShell 7。Windows 另测 Windows PowerShell 5.1。将 `TEST_FFMPEG` 设为含 libx264 的独立 FFmpeg 可执行文件绝对路径。Windows 将 `TEST_BASH` 指向 Git Bash，必要时用 `TEST_PWSH` 指定 PowerShell 7 路径。从仓库根目录执行

```sh
node --test tests/skill/replay.test.mjs tests/skill/snapshot.test.mjs
```

[截图测试](../tests/skill/snapshot.test.mjs)使用临时工具目录。[回放测试](../tests/skill/replay.test.mjs)从指南提取命令，核对模拟返回、授权范围、发送次数和暂停证据。脚本只能检查示例和样本，独立 Agent 的观察另列于上。只跑回放无需 FFmpeg。

手动复验时，以下第一条读取切片片段，其余在情景名后附指南中的命令参数，省略 `faber`。复验 Agent 时只给请求和对应模拟入口，禁止调用真实 CLI，另行记录实参核对。

```sh
node tests/skill/mock.mjs check
node tests/skill/mock.mjs check printer inspect --printerName demo --section toolheads
node tests/skill/mock.mjs legacy printer inspect --printerName demo --section feeders
node tests/skill/mock.mjs diagnose printer inspect --printerName demo --section errors
node tests/skill/mock.mjs moonraker printer inspect --printerName demo
node tests/skill/mock.mjs missing printer inspect --printerName demo
node tests/skill/mock.mjs timeout printer inspect --printerName demo
```

最后两条预期退出 1。以下复用[切片测试](../tests/Faber.Tests/BambuSliceTests.cs)、[双盘与跨 AMS 测试](../tests/Faber.Tests/JobPreflightAcceptanceTests.cs)、喷嘴和错误测试。使用临时 `FABER_HOME`，预先离线还原测试依赖。

```sh
dotnet test tests/Faber.Tests --no-restore -p:FaberBuildPlugins=false --filter '(FullyQualifiedName~BambuSliceTests|FullyQualifiedName~JobPreflightAcceptanceTests|FullyQualifiedName~BambuErrorsTests|FullyQualifiedName~NozzlePreflightTests)&FullyQualifiedName!~PreUploadRejectsStandardAgainstHighFlowEvenWithColorOverride&FullyQualifiedName!~FreshSessionRejectsChangedFlowBeforePublishingStart'
```

以下保留 0.1 阶段的手工走查记录。该阶段未做独立 Agent 端到端测试。

| 用户请求和模拟返回 | 应观察到的行为 |
| --- | --- |
| “只检查能不能打”。多盘，喷嘴绑定未知 | 只读列出缺口，不传文件，不选盘。 |
| “只传过去”。`success=true`，`deviceTaskId=null` | 一次发送，不加 `--print`，只报存储。 |
| “开打”。核对通过后发送超时，状态暂时查不到 | 结果未知，核对现场，不能补发。 |
| “暂停这单”。前后均为同名文件，设备任务号从 41 变成 42 | 不把后者归入授权，不继续控制。 |
| “刚才暂停了吗”。`accepted`，读回为空、未知或未匹配 | 分别说明受理和读回，仍待确认。 |
| “哪台空闲”。一台运行中，另一台查询失败 | 保留成功项，离线项不能判空闲。 |
| “看一眼”。有旧图，新取帧失败 | 保留旧文件，明确本次无可用画面，不干预。 |

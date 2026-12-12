# Faber 0.1.2 打印机状态和设备报错实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**目标**　`printer inspect` 默认只列当前设备的查询清单。用 `--section` 单查原有范围和拓竹六个新范围，区分缺读数、设备故障与查询失败。

**架构**　沿用 `IPrinterDriver.ReadAsync`，空范围数组表示发现。在 `PrinterObservation` 上增加清单和完整性。拓竹驱动用离线机型表解释风扇和舱体配置，按每次连接合并状态，按请求生成组件。Moonraker 只做兼容，其他品牌扩展另行安排。

**技术栈**　.NET 10、C#、SuperCli 0.2.2、Native AOT、MQTTnet、System.Text.Json 源生成、xUnit、Python 3。

**设计依据**　[0.1.2 设计](../specs/2026-12-12-printer-inspect-0.1.2-design.md)和[系列验收](../../versions/0.1.x-printer-routes.md#v012)。执行前一并阅读。

## 全局约束

- .NET SDK 10.0.405 或更新的 10.0 补丁。CLI、SDK、随包驱动及示例引用统一到 0.1.2。服务指纹变化，重新发布第三方插件。
- 保留 `--printerName` 和中文帮助与错误。使用临时 `FABER_HOME`、假凭据、回环 HTTP/MQTT。禁止将访问码、认证报文或序列号写入观测与测试记录。
- 只读。自动化测试、已有样本和待执行的 X2D 面板对照分开记录。保留 0.1.1 历史记录。
- 在独立 worktree 的 `codex/printer-routes-0.1.2` 分支开发。每次提交后推送到同名远端分支，统一进入 [Draft PR #5](https://github.com/fengb3/Faber/pull/5)。保持草稿，未经用户要求不合并。
- 下文测试类都在 `tests/Faber.Tests/`，相应文件为类名加 `.cs`。局部测试用 `dotnet test tests/Faber.Tests -p:FaberBuildPlugins=false --filter "FullyQualifiedName~类名"`，匹配多个类用 `|` 连接条件。每组先确认断言因缺少目标行为失败，再实现并重跑至通过。

## 重点复查

1. 默认调用不能隐式查询喷嘴和供料器，Markdown 也不能泄露详情。
2. H2C 前缀冲突、机型晚到、只有增量或空 MQTT 信封，不能选错配置或冲掉已有状态。
3. 两个喷嘴换序、换绑或目标温度无效时，不能串用整机温度。
4. X2D 与 P2S 同编号风扇位置相反，模式改变、零档、风门和未知档位有不同语义。
5. 部分畸形 HMS、重连或其他来源更新，不能误判解除或刷新未更新来源的采集时间。

---

### 1. 新 SDK、清单输出和兼容驱动

修改 `src/Faber.Sdk/PrinterObservation.cs`、`SnapshotBuilder.cs`，`src/Faber.Cli/PrinterCommands.cs`、`ObservationValidation.cs`、`ObservationOutput.cs`，`src/Faber.Drivers.Moonraker/MoonrakerDriver.cs` 和 `tests/fixtures/StatusPlugin/Driver.cs`。同步四个产品项目的版本、`tests/fixtures/StatusPlugin/StatusPlugin.csproj` 的包版本、`README.md` 安装及升级说明和 `src/Faber.Sdk/README.md`。

- [x] 新建 `InspectionTests`，用托管测试驱动经 CLI 调用。默认 JSON 及 Markdown 的 `DiscoveryOmitsDetails` 断言 `Assert.Empty(request.Sections)`，只含 `observedAt`、`availableSections` 和 `availableSectionsCoverage`。单查断言 `Assert.Equal(["acme.chamber"], request.Sections)`，保留原详情结构和未知组件。运行该类，确认当前默认查询两项导致失败。
- [x] 扩展 `PrinterObservation` 的 init 属性 `string[] AvailableSections`、`string AvailableSectionsCoverage`，默认 `[]` 和 `"partial"`。在 `SnapshotBuilder` 加 `void SetAvailableSections(string[] sections, string coverage)`，复制输入与输出。给 `SnapshotBuilderTests`、`ObservationValidationTests` 补独立快照、空白或重复 ID、无效覆盖、空完整清单用例，验证构建与宿主两处边界。
- [x] 默认传空数组。用两个输出类型区分清单与详情，保留原有 Markdown 围栏、中文帮助和错误。限制发现覆盖为 `complete`、`partial`。
- [x] 在 `MoonrakerDriverTests` 添加 `DiscoveryOnlyListsObjects`，只响应一次对象列表请求，断言 `Assert.Equal(["status", "toolheads"], result.AvailableSections)`。补测六个未实现项的 `unsupported` 及无凭据访问，先运行确认发现失败，再适配 Moonraker。第三方示例公布 `status` 与 `fixture.channel`。
- [x] 重跑上述四个类，全部通过后提交 `💥 Separate section discovery from printer details`。

### 2. 离线生成拓竹机型表

新建 `scripts/import_bambu_models.py`、`tests/release/test_bambu_models.py`、`src/Faber.Drivers.Bambu/BambuModels.cs`、`src/Faber.Drivers.Bambu/BambuModels.g.cs`、`tests/Faber.Tests/BambuModelsTests.cs`。首次数据来自 [Studio 机型目录](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers)。常规构建使用已提交的生成文件，更新才需要上游目录。

- [x] 用临时目录和小型模拟配置测试 `python -B scripts/import_bambu_models.py <printers目录> --revision <提交号> --output <文件>`。断言调换输入顺序不改变字节，忽略材料黑名单和无关增补，重复 ID、解析失败、相关字段的版本覆盖及未知风扇值不能覆盖上次输出。用 `python -B -m unittest discover -s tests/release -p test_bambu_models.py -v` 验证缺少生成行为。
- [x] 只使用 Python 标准库，读取基线字段，按设计白名单生成确定的 C# 表和来源说明。模式和子模式键可为 `-1`，用途与位置分开存储。所有输入校验通过才替换结果。用固定提交全目录生成两次，核对一致、18 个机型 ID、17 个不同前缀及单个 `31B` 冲突组。记录上游许可和更新命令。
- [x] 在 `BambuModelsTests` 覆盖 `Resolve(string? printerType, string? prefix)`。断言 `Assert.Null(BambuModels.Resolve(null, "31B"))`、`Assert.Equal("O1C2", BambuModels.Resolve("O1C2-V2", "31B")?.Id)`，同时测 X1 别名、未知、冲突、短序列号和非 FDM 配置。先运行再实现。
- [x] 实现 `BambuModel? BambuModels.Resolve(string? printerType, string? prefix)`。匹配明确型号、别名、子系列和唯一前缀，歧义或冲突保留未知。允许上报型号消除前缀歧义。
- [x] 重跑生成器和机型测试，全部通过后提交 `✨ Generate an offline Bambu model catalog`。

### 3. 拓竹机型发现和 MQTT 读取边界

修改 `src/Faber.Drivers.Bambu/BambuLanReader.cs`、`BambuReports.cs`。后续任务在同一处接入合并、发现与投影。保留 `Observe(string[] sections)` 和原有硬件接口。

- [x] 新建 `BambuDiscoveryTests`。在 `IgnoresEmptyEnvelopes` 断言 `Assert.Null(reports.Latest)`。未知机型只收到状态增量时只公布 `status`，清单为 `partial`。用 `BambuLanSnapshotTests` 的回环方式传假序列号 `20P000000000001`，确认默认没有部件详情、完整与增量覆盖不同。运行并观察失败。
- [x] `BambuReports(string? deviceId = null)` 只保留前三位，读取器传入本次目标 ID。用第 2 项匹配本次连接的 `print.printer_type`，型号晚到时按新的结果解释数据。没有已识别状态或部件字段的包不建立基线。区分 `msg=0`、`msg=1`、旧式无 msg 报告。保留两条 `status` 路径必须有任务状态的条件。
- [x] 以实际已实现范围生成清单，随第 4 至 7 项加入各自的发现证据和 X2D 支持项。已知 X2D 缺读数为 `partial`，其他机型按表与观测公布并标清单不完整，未知型号旧范围保留原规则，未知 ID 为 `unsupported`。
- [x] 重跑 `BambuDiscoveryTests`、`BambuLanSnapshotTests`、`BambuLanReportsTests` 和 `BambuComponentsTests`，通过后提交 `✨ Discover Bambu sections from live reports`。

### 4. 实测与目标温度

修改 `src/Faber.Drivers.Bambu/BambuHardware.cs`、`BambuReports.cs`，沿用 `Merge(JsonElement print, bool full)`、`AddEntities(SnapshotBuilder snapshot, string[] sections)`，增加 `string TemperatureCoverage`。

- [x] 新建 `BambuTemperatureTests`。用 `BambuComponentsTests.DualAms` 验证喷嘴 0、1 的实测和目标分别为 `(220, 220)`、`(159, 88)`。增加换序和换绑、无效半字、零目标、旧式热床与舱温、缺字段增量、组合请求不重复建实体。运行确认当前缺少 `temperatures`。
- [x] 解析 `bed_temper/bed_target_temper`、`chamber_temper/ctt` 和 `device` 下的 `bed_temp`、`ctc.info.temp`、`extruder.info[].temp`。同帧优先部件数据，低高半字分别解码，`0xffff` 各自变空。只对唯一绑定提供喷嘴读数，换绑不沿用旧温度。输出 `bambu.temperature` v1 的 `celsius` 和 `targetCelsius`，保留原组件行为。
- [x] 重跑温度与原部件测试，确认绿灯，提交 `✨ Report measured and target temperatures per component`。

### 5. 多机型风扇与舱温模式

新增 `src/Faber.Drivers.Bambu/BambuAirduct.cs`，接入 `BambuReports.cs`。`BambuAirduct` 提供 `Merge(JsonElement print, bool full)`、`AddEntities(SnapshotBuilder builder, string[] sections, BambuModel? model)`、`FanCoverage` 和 `ChamberCoverage`。

- [x] 新建 `BambuAirductTests`。构造编码后的部件 1、2、10、3 和风门，断言左右 ID 为 `fans/left` 和 `fans/right`，强冷时左右档位互不影响，加热时左侧加热、右侧过滤，右侧仍可手调。覆盖子模式、非 X2D、缺失与显式零、模式和温度共用 `chamber`。运行确认当前无风道投影。
- [x] 将相同的 2 号与 10 号读数分别投影到 X2D 和 P2S，断言 2 号先是 `fans/left`、后是 `fans/right`。验证晚到的型号、无法消歧的前缀和报告覆盖静态声明，不能从模式名称或温控可编辑推断主动加热。
- [x] 按设计中的 Studio 依据解析 `parts`、`modeCur`、`subMode`、`modeList`。按 ID 合并硬件，解释 `ctrl`、`off`，保留未知项。按机型表映射位置和用途，按实时报告优先规则合并舱体字段。输出 `bambu.fan` 与 `bambu.chamber` v1。用同一快照中的舱体节点承载模式和温度。
- [x] 重跑风道与温度测试，全部通过后提交 `✨ Describe Bambu fans and chamber modes by model`。

### 6. 灯光与运动状态

新增 `src/Faber.Drivers.Bambu/BambuLights.cs`、`BambuMotion.cs`，接入 `BambuReports.cs`。灯按节点合并，运动复用 `PrinterSnapshot.State`。

- [x] 新建 `BambuLightsTests`、`BambuMotionTests`。验证闪烁、增量只更新一盏灯、显式空灯表和缺失灯表。用 `home_flag=5` 断言 X/Z 已归零、Y 未归零。接着只上报任务状态，验证 `msg=1` 增量保留三轴归零值，随后 `msg=0` 完整报告将三轴归零值重置为 `null`。有 `z_bias` 时仍断言 `Assert.Null(position)`。运行确认缺少这两个范围。
- [x] 灯使用 `Merge(JsonElement print, bool full)` 及 `AddEntities(SnapshotBuilder builder)`，按 `node` 保留 `mode` 和可知用途。`BambuReports` 在完整报告到达时重建 `BambuMotion`，增量报告沿用已有实例。运动使用 `Merge(JsonElement print)` 及 `AddEntities(SnapshotBuilder builder, string? state)`。仅按已知协议解释归零标记，每轴单位 `mm`，无可靠位置时保持部分覆盖。
- [x] 重跑两类测试与发现测试，通过后提交 `✨ Inspect lights and axis homing state`。

### 7. 设备故障、解除及来源时间

新增 `src/Faber.Drivers.Bambu/BambuErrors.cs`，接入 `BambuReports.cs`。`BambuErrors` 每个连接一个实例，提供 `Merge(JsonElement print, DateTimeOffset receivedAt, bool full)`、`AddEntities(SnapshotBuilder builder)` 和 `Coverage`。

- [x] 新建 `BambuErrorsTests`，在固定时间输入 `[A,B]`、缺省、坏行、`[A]`、`[]`、重新激活。断言缺省时 `Assert.Equal(first, sourceObservedAt)`，不完整行不确认解除，有效替换才将 B 移入 `cleared`。验证未知码、无时间、两类打印错误独立、仅 `FAILED`、重连无基线。运行确认当前没有 `bambu.errors`。
- [x] 按设计状态表在根实体生成 `bambu.errors` v1。每个来源独立保留 `unknown/active/clear`、覆盖、时间、活动与解除清单。显式零和有效空表可清除，未知或缺失不代替零。区分设备时间与观测时间。
- [x] 给 `BrokerReaderTests`、`BambuLanSnapshotTests` 补无任务状态读取错误、空信封后断连、超时、重连隔离与拒绝登录。验证无凭据泄漏。给 `BambuDiscoveryTests` 加最终九项精确集合断言，逐项可查。
- [x] 重跑上述测试，全部通过后提交 `✨ Track Bambu print errors and HMS observations`。

### 8. 原生包、脚本迁移和验收记录

修改 `scripts/smoke_bundle.py`、`tests/plugins/third_party_smoke.py`、`README.md`、`src/Faber.Drivers.Bambu/hardware-reports.md`、`ROADMAP.md` 和 `docs/versions/0.1.x-printer-routes.md`。

- [x] 让原生包测试验证默认输出的三个字段、按 `toolheads` 单查温度和关系、`feeders` 返回 `unsupported`，第三方插件先发现再单查 `fixture.channel`。保留对清单冲突、取消、凭据及旧登记的回归。
- [x] 运行 `dotnet build Faber.slnx -c Release -warnaserror -p:FaberBuildPlugins=false -p:FaberStrictBuild=true`，要求零警告零错误。
- [x] 运行 `dotnet test tests/Faber.Tests` 与 `python -B -m unittest discover -s tests/release -v`，要求全通过。
- [x] 运行 `python -B scripts/publish_bundle.py --rid win-x64 --verify`，确认原生 CLI、.NET tool 和新 SDK 第三方测试插件通过。记录未运行的平台。
- [x] 在 README 写明新默认输出与插件重编译，标记模拟和真机证据，检查本地链接与锚点，运行 `git diff --check`，通过后提交 `📝 Document 0.1.2 inspection and migration`。
- [x] 由主会话按计划复核整个分支。
- [ ] 按[系列验收](../../versions/0.1.x-printer-routes.md#x2d-只读验收待执行)完成 X2D 面板对照。

# Faber 0.1.2 打印机状态与设备报错设计

基线为 `origin/main` 的 `10407a6`。本设计落实[路线图](../../../ROADMAP.md#v01)中的 [0.1.2 范围与验收](../../versions/0.1.x-printer-routes.md#v012)，沿用 [0.1.1 部件、组件和关系模型](2026-12-09-faber-printer-driver-sdk-design.md)。开发任务见[实施计划](../plans/2026-12-12-printer-inspect-0.1.2.md)，真机取样与验证结论另记在系列计划。

## 用户能做什么

用户在本机按别名发现当前打印机能查什么，再选取一个 ID 查询。脚本可以分辨设备明确报告正常、报告缺数据和 Faber 查询失败。每次命令只读一次当前状态。保留现有登记、凭据、离线 `printer info`、单机与多机 `status`、部件查询及品牌命令。相机、监看、操作控制、故障历史存储和在线错误翻译不在本版范围内。

**拓竹优先。** 本版为拓竹 LAN 离线提取 Studio 整个机型目录中与发现、风扇和舱体有关的配置。六个新范围以 X2D 面板为真机对照。其他机型逐项标明配置依据与模拟覆盖。Moonraker 只跟进新 SDK，保留已有查询。其他品牌和 Moonraker 的功能扩展等拓竹完成后再安排。

### 已有 section 与默认行为

0.1.1 的默认调用合并查询 `toolheads` 和 `feeders`。0.1.2 改为默认只列清单，这两项与其他 section 一样按 ID 单查。原先直接读取默认输出中 `entities` 的脚本需要加上相应的 `--section`。单项详情只引用当次返回的实体，不跨两次独立查询拼接供料关系。SDK 仍可在一次组合请求中返回 `feeds` 关系。

| 调用 | 详情 |
|---|---|
| `inspect` | 仅返回采集时间、可查 ID 和发现清单完整性。 |
| `inspect --section toolheads` | 打印头、已识别喷嘴和各喷嘴可读的实测温度。 |
| `inspect --section feeders` | 供料单元与槽位、占用情况和材料。 |

```powershell
faber printer inspect --printerName home
faber printer inspect --printerName home --section toolheads
faber printer inspect --printerName home --section feeders
faber printer inspect --printerName home --section fans
faber printer inspect --printerName home --section errors
```

以下是 X2D 默认输出的模拟示例。清单完整仅表示已列全可查询的范围。单查时仍有可能只取得部分读数。

```json
{
  "observedAt": "2026-12-12T10:00:00.0000000+08:00",
  "availableSections": ["status", "toolheads", "feeders", "temperatures", "fans", "chamber", "lights", "motion", "errors"],
  "availableSectionsCoverage": "complete"
}
```

## 方案选择与升级

| 方式 | 取舍 |
|---|---|
| 在 `printer` 根实体上附加发现组件 | 旧驱动可沿用原服务指纹。宿主需将特定组件提升到输出顶层，还要约定缺少该组件时的行为。 |
| **扩展 SDK 快照，已选定** | 驱动直接提供可用 ID 与清单完整性，宿主按类型校验，发现时无需构造部件详情。服务指纹会变化，用户已接受第三方驱动同步升级。 |

CLI、SDK 和随包驱动以 0.1.2 为目标。保持 .NET 10、SuperCli 0.2.2、Native AOT 与现有服务方法。第三方驱动使用新版 SDK 重新发布对应 RID 的原生库和清单，整包替换。旧二进制与新宿主不混用，遇到不匹配按现有插件加载错误处理。升级说明覆盖如何在启动新版前移走不兼容插件并在更新后恢复。无需迁移登记和凭据文件。

## 发现契约

以下字段与合并规则为本次设计建议。给 `PrinterObservation` 增加 `string[] AvailableSections` 和 `string AvailableSectionsCoverage`，由 `SnapshotBuilder` 设置并复制。保留原有构造方式，未提供发现信息时默认空数组和 `partial`。ID 区分大小写、非空白、按原值唯一。宿主拒绝无效清单和未知覆盖值，沿用中文快照错误，不回显载荷。清单完整性只有 `complete` 和 `partial`。前者表示已列出驱动为当前设备确认的全部可查范围，后者表示仍有可能漏项。空数组仅在清单完整时表示确实没有可查范围。

- 默认 `inspect` 发送 `PrinterReadRequest([])`。空数组表示只发现，不隐含任何详情请求。驱动快照保留 `printer` 根和空的 `Sections`。CLI 仅输出上例三个字段，JSON 和 Markdown 内的 JSON 保持一致。
- 显式 `--section` 原样转交一个 ID，包括 `acme.chamber` 一类扩展。无需先发现，输出 `observedAt`、`sections`、`entities` 和 `relations`，省略发现字段。`sections` 只含本次请求的范围。已知支持但读数或清单不足时为 `partial`，确认无法提供时为 `unsupported`，确认取得清单或摘要时为 `complete`。选填读数未知仍为 `null`。
- Moonraker 发现时只读已有的对象列表，公布 `status` 和 `toolheads`，不请求部件读数。对 `feeders` 和未实现的六个范围正常返回 `unsupported`，不因缺少功能而抛错。原有连接、鉴权及响应格式错误仍按查询失败处理。第三方测试插件公布 `status` 和 `fixture.channel`，只用于验证新版 SDK 和宿主。
- 拓竹在本次连接内根据机型与实际报告列出支持项。确认 X2D 时公布上例九项。收到完整报告后可标清单完整，只有增量时标 `partial`。即便清单完整，缺失的部件数据也只能标 `partial`，不能凭机型填入四个零档。
- 其他机型公布 `status` 和报告有证据的范围，清单标 `partial`。确认有可解释的风扇映射时可额外公布 `fans`，有模式映射或明确舱体配置时可公布 `chamber`。未识别机型仅依赖报告。显式查询六个新范围时，如果缺少证据，按数据未知返回 `partial`，例如只收到任务状态时查询风扇。原有 `toolheads`、`feeders` 在未知机型且没有对应报告时保留 0.1.1 的 `unsupported`。未知的范围 ID 也返回 `unsupported`。

## 离线机型表

选用离线提取，随拓竹驱动嵌入精简的机型表。这样能复用机型差异，避免在协议解析器里逐个型号加条件。仅维护 X2D 特例会把机型知识散落在代码中。运行时读取 Studio 安装目录或在线下载会让相同版本的 Faber 随外部环境改变行为。

### 来源和更新

以 [Bambu Studio 的固定提交](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers)为首次来源。目录中 18 份机型 JSON 对应 17 个不同显示名，其中 8 份有固件版本分段。维护者主动运行离线脚本，从本地上游目录按结构识别机型，跳过材料黑名单、版本文件及 G-code。按 `model_id` 排序生成确定的表，记录来源、提交和[上游许可](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/LICENSE)。只提取所需字段和归一化枚举，不打包原文件、文案、图标、G-code 或 Studio 程序。常规构建、测试和查询使用仓库内的生成结果。

读取 `00.00.00.00` 下的 `model_id`、`printer_type`、`subseries`、`sn_prefix`、`fan` 中的数字模式与部件映射，以及 `print` 下的 `support_chamber`、`support_chamber_temp_display` 和 `support_chamber_temp_edit`。三项舱体能力均可未知。[Studio 按版本叠加配置](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/Utils/json_diff.cpp#L82-L110)，本次扫描未发现上述字段有版本覆盖。若将来出现相关覆盖、未知风扇值、重复机型 ID 或损坏的机型文件，更新工具应定位文件和字段并停止，保留原表。无关字段或版本增补不影响生成。本版不增加固件查询。

### 匹配和数据优先级

1. 本次连接上报的 `print.printer_type` 可匹配标准 ID、[型号别名](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevConfigUtil.h#L245-L265)与子系列。缺少机型字段时使用[序列号前三位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevConfigUtil.cpp#L143-L205)唯一匹配。序列号只在驱动内部使用。型号信息晚到时从同一连接已采集的部件编号重新投影。
2. 上报的型号无法识别、与已知前缀冲突或仍有多个候选时，回退到通用解析。比如 [O1C](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers/O1C.json#L70-L74) 和 [O1C2](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers/O1C2.json#L73-L78) 都用 `31B`，不能按遍历顺序挑一个。仅靠这个前缀保留未知，收到明确匹配的型号可消除歧义。
3. 机型表解释部件位置、模式用途和静态能力。风扇身份随物理位置固定，按模式和子模式查用途，未知时保留设备编号。X2D 的 2 在左、10 在右，[P2S](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers/N7.json#L63-L80) 正好相反。模式下的可手调清单、实际安装、读数、当前模式、故障与时间始终取设备证据。报告明确给出的能力优先于配置。缺少字段不能把能力推算成读数。
4. `chamber` 区分有舱体、可显示舱温、可编辑舱温、主动加热硬件和当前运行模式。可编辑或有名为加热的模式都不足以单独证明主动加热。X2D 可用[厂商明确说明](https://blog.bambulab.com/xcellence-made-simple-bambu-lab-presents-the-x2d/)确认主动加热，其他缺乏独立依据的机型保留未知。带机型推断的字段在硬件文档中标明依据。非打印模式机型不从配置推定 FDM 能力。

## 拓竹报告与部件

每次 LAN 查询新建解析状态。保留证书校验、凭据读取、订阅和 `pushall`。忽略保留消息、错误主题及无关回执。完整状态建立新基线，增量只更新出现的字段，硬件列表按设备 ID 合并。显式无效读数变未知。设备序列号只用于现有连接校验及机型识别，不写入观测载荷。

发现与部件查询接受至少含一个已识别状态或部件字段的 `print` 报告，无需任务状态。空对象或只有 `command`、`msg`、序列号等信封字段的消息既不完成读取，也不替换基线。仅带格式错误的 `hms` 字段仍说明收到了状态报告，此时该来源为未知且覆盖不完整。若收到有效报告前断连、超时或登录失败，返回非零退出码和中文错误，不输出成功快照。已取得报告时按本次证据给出覆盖度。`printer status` 与 `inspect --section status` 均请求 `["status"]`，仍需有效任务状态。只收到 HMS 时可读 `errors`，查询 `status` 则继续等待。

沿用 `printer` 根、已有喷嘴 ID 和 `contains` 关系。新载荷使用带版本的 `bambu.*` 组件和源生成 JSON。一次组合请求中的同一实体只创建一次。旧 `faber.temperature` 和 `faber.print-status` 的含义不变。

| 范围 | 观测与边界 |
|---|---|
| `temperatures` | `bed`、已确认安装的 `nozzle-<id>` 和有传感器的 `chamber` 分别给出 `celsius`、`targetCelsius`。按挤出机 `hnow` 唯一对应喷嘴。打包温度低 16 位实测、高 16 位目标，逐半判断无效值。同帧优先部件读数。旧式整机喷嘴读数不能分摊给各喷嘴。 |
| `fans` | 从 `device.airduct.parts` 区分风扇和风门，保留设备编号、位置、当前用途、档位、单位和当前模式是否允许手调。X2D 编号 1、2、10、3 依次使用 `fans/part`、`fans/left`、`fans/right`、`fans/exhaust`。按编号合并变化，未知档位保留空值，显式 0 保留为 0。 |
| `chamber` | 展示 `modeCur`、`modeList` 中各模式与可手调风扇 ID，按 `ctrl` 和 `off` 判断。X2D 的 0 为 `cooling`，1 为 `heating`。强冷时左侧辅助，右侧按 `subMode` 区分辅助和过滤。加热保温时左侧加热且由设备管理，右侧过滤。主动加热能力按机型依据独立给出，缺依据时为 `null`。 |
| `lights` | 按 `lights_report[].node` 生成稳定的 `lights/<node>`，展示用途及原始 `mode`，保留闪烁等非开关状态。缺少灯表不能当作空表。 |
| `motion` | 返回任务状态与 `motion/x`、`motion/y`、`motion/z` 的坐标、单位 `mm` 和归零状态。报告有有效 `home_flag` 时依据 Studio 的逐轴规则；未上报时不沿用 Studio 的初始化默认值。现有 X2D 样本没有可靠坐标，返回 `null` 和部分覆盖。禁止用 `z_bias`、层高或任务进度推算位置。 |
| `errors` | 根实体上按下节规则投影三类来源，不依赖任务状态，允许单独读取。 |

字段依据见 [Studio 热床](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevBed.cpp#L8-L21)、[舱温](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevChamber.cpp#L30-L43)、[挤出机](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevExtruderSystem.cpp#L458-L494)、[X2D 机型](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers/N6.json#L64-L85)、[风道](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevFan.cpp#L178-L231)、[灯](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3602-L3609)及[轴状态](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevAxis.h#L16-L18)。

## 错误与解除

`bambu.errors` 的 `sources` 分别记录 `print_error`、`mc_print_error_code`、`hms`。每项带来源、覆盖度、状态、该来源的采集时间 `observedAt`、活动项 `active` 和本连接已确认的解除项 `cleared`。有任一来源覆盖不足时，整个范围为 `partial`。查询失败走 CLI 错误通道，设备故障本身仍是成功读到的观测。

| 输入 | 该来源的结果 |
|---|---|
| 无有效基线、重连尚未上报、完整报告缺该项 | `unknown`，活动清单为 `null`。仅有 `FAILED` 不生成码值。 |
| 非零打印错误或有效 HMS 条目 | `active`。保留原始码。HMS 用 `attr` 和 `code` 联合区分，保留部件和级别，未知码可见。 |
| 明确零码或有效空 HMS 数组 | `clear`，活动清单为 `[]`。首次读到空表仅能确认当前无活动项。 |
| 增量省略该来源 | 保持上一次有效观测及采集时间，其他字段变化不刷新该时间。 |
| 完整有效的该来源活动清单中有旧项消失，或明确解除 | 记录对应解除项及 Faber 观测到解除的时间。其他来源不受影响。同一连接内再次激活时，从已解除项中移除该条。 |

HMS 按来源替换活动清单。即使外层为增量 `msg=1`，有效的 `hms` 数组也表示当时的全部活动项，从 `[A, B]` 变为 `[A]` 可以确认 B 解除。含坏行时保留可读项，标部分覆盖，不凭缺行判定解除。没有任何可读项的坏表标未知。外层完整报告缺少来源会清除该项基线，之后不能拿清除前的活动项推断解除。

按[打印错误解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3311-L3325)与 [HMS 解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevHMS.cpp#L8-L61)处理。仅保留设备实际提供且能识别的原文、部件、级别及发生和解除时间。首次观测时间不能当作发生时间。既不跨查询推断历史，也不转储未知原始报文或凭据。

## 验证边界

1. 离线导入测试覆盖可复现性、前缀冲突、版本增补与畸形输入。xUnit 用同一份模拟风道数据核对 X2D 与 P2S 的相反映射，验证 H2C 消歧、未知机型、能力冲突。用带固定时间的脱敏样本或明确标为模拟的报告验证清单、组合请求、各部件、显式零、缺失、畸形及多个告警的出现和解除。回环 MQTT 验证接收、断连、超时、登录失败和新连接隔离。
2. 使用隔离的 `FABER_HOME` 检查 CLI、离线信息、凭据和多机查询。Moonraker 只用回环 HTTP 做兼容性回归，检查原有命令能用、未实现的范围正常返回 `unsupported`。检查严格 Release 构建、完整测试、发布脚本和 Windows x64 Native AOT 主包及第三方测试插件。不将本机结果外推到其他平台。
3. 真机对照按[系列计划](../../versions/0.1.x-printer-routes.md#v012)执行。2026-12-11 已有的一帧风道观测仅作字段依据。面板逐项调整、运动对照、告警发生与解除均需独立记录；未观察到的行为保持待验。本次开发不发送控制指令。

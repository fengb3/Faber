# Faber 0.1.2 打印机状态与设备报错设计

基线为 `origin/main` 的 `10407a6`。本设计落实[路线图](../../../ROADMAP.md#v01)中的 [0.1.2 范围与验收](../../versions/0.1.x-printer-routes.md#v012)，沿用 [0.1.1 部件、组件和关系模型](2026-12-09-faber-printer-driver-sdk-design.md)。下文描述拟交付行为，真机取样与验证结论另记在系列计划。

## 用户能做什么

用户在本机按别名发现当前打印机能查什么，再选取一个 ID 查询。脚本可以分辨设备明确报告正常、报告缺数据和 Faber 查询失败。每次命令只读一次当前状态。保留现有登记、凭据、离线 `printer info`、单机与多机 `status`、默认部件及品牌命令。相机、监看、操作控制、故障历史存储和在线错误翻译不在本版范围内。

**拓竹优先。** 本版六个新范围的开发与功能验收聚焦拓竹 LAN，以 X2D 面板为对照。Moonraker 只跟进新 SDK，保留已有查询。其他品牌和 Moonraker 的功能扩展等拓竹完成后再安排。

### 已有 section 与默认行为

0.1.1 已经把 `toolheads` 和 `feeders` 定义为两个独立 section。0.1.2 把它们和新增范围一起放进拓竹的发现清单。默认调用仍一次查询两项，保留两种部件之间的供料关系。只查其中一项时，结果不会引用本次没返回的实体。

| 调用 | 详情 |
|---|---|
| `inspect` | 采集时间 `observedAt`、本次两项的完整性 `sections`、部件和读数 `entities`、包含与供料关系 `relations`。0.1.2 增加可查 ID 与清单完整性。 |
| `inspect --section toolheads` | 打印头、已识别喷嘴和各喷嘴可读的实测温度。 |
| `inspect --section feeders` | 供料单元与槽位、占用情况和材料。 |

```powershell
faber printer inspect --printerName home
faber printer inspect --printerName home --section toolheads
faber printer inspect --printerName home --section feeders
faber printer inspect --printerName home --section fans
faber printer inspect --printerName home --section errors
```

以下是默认输出的模拟节选。即使已经查明可以读哪些范围，本次也可能只取得部分供料器数据。

```json
{
  "availableSections": ["status", "toolheads", "feeders", "temperatures", "fans", "chamber", "lights", "motion", "errors"],
  "availableSectionsCoverage": "complete",
  "sections": [
    { "section": "toolheads", "coverage": "complete" },
    { "section": "feeders", "coverage": "partial" }
  ]
}
```

## 方案选择与升级

| 方式 | 取舍 |
|---|---|
| 在 `printer` 根实体上附加发现组件 | 旧驱动可沿用原服务指纹。宿主需将特定组件提升到输出顶层，还要约定缺少该组件时的行为。 |
| **扩展 SDK 快照，已选定** | 驱动直接提供可用 ID 与清单完整性，宿主按类型校验，一轮采集就能返回详情和发现结果。服务指纹会变化，用户已接受第三方驱动同步升级。 |

CLI、SDK 和随包驱动以 0.1.2 为目标。保持 .NET 10、SuperCli 0.2.2、Native AOT 与现有服务方法。第三方驱动使用新版 SDK 重新发布对应 RID 的原生库和清单，整包替换。旧二进制与新宿主不混用，遇到不匹配按现有插件加载错误处理。升级说明覆盖如何在启动新版前移走不兼容插件并在更新后恢复。无需迁移登记和凭据文件。

## 发现契约

以下字段与合并规则为本次设计建议。给 `PrinterObservation` 增加 `string[] AvailableSections` 和 `string AvailableSectionsCoverage`，由 `SnapshotBuilder` 设置并复制。保留原有构造方式，未提供发现信息时默认空数组和 `partial`。ID 区分大小写、非空白、按原值唯一。宿主拒绝无效清单和未知覆盖值，沿用中文快照错误，不回显载荷。清单完整性只有 `complete` 和 `partial`。前者表示已列出驱动为当前设备确认的全部可查范围，后者表示仍有可能漏项。空数组仅在清单完整时表示确实没有可查范围。

- 默认 `inspect` 仍只请求 `toolheads`、`feeders`。驱动随同一次快照返回发现信息，CLI 在原有字段之外输出上例两个顶层字段。JSON 和 Markdown 内的 JSON 保持一致。
- 显式 `--section` 原样转交一个 ID，包括 `acme.chamber` 一类扩展。无需先发现，输出省略发现字段。`sections` 始终只含请求的各项。已知支持但读数或清单不足时为 `partial`，确认无法提供时为 `unsupported`，确认取得清单或摘要时为 `complete`。选填读数未知仍为 `null`。
- Moonraker 复用已有读取结果公布 `status` 和 `toolheads`，不增加 HTTP 请求。对 `feeders` 和未实现的六个范围正常返回 `unsupported`，不因缺少功能而抛错。原有连接、鉴权及响应格式错误仍按查询失败处理。第三方测试插件公布 `status` 和 `fixture.channel`，只用于验证新版 SDK 和宿主。
- 拓竹在本次连接内根据机型与实际报告列出支持项。按 [N6 机型定义](https://github.com/bambulab/BambuStudio/blob/master/resources/printers/N6.json#L82-L85)以序列号前缀 `20P` 识别 X2D，公布上例九项。收到完整报告后可标清单完整，只有增量时标 `partial`。即便清单完整，缺失的部件数据也只能标 `partial`，不能凭机型填入四个零档。
- 未识别机型公布 `status` 和报告有证据的范围，发现标 `partial`，不套用 X2D 左右位置。显式查询六个新范围时，如果缺少证据，按数据未知返回 `partial`，例如只收到任务状态时查询风扇。原有 `toolheads`、`feeders` 在未知机型且没有对应报告时保留 0.1.1 的 `unsupported`。未知的范围 ID 也返回 `unsupported`。

## 拓竹报告与部件

每次 LAN 查询新建解析状态。保留证书校验、凭据读取、订阅和 `pushall`。忽略保留消息、错误主题及无关回执。完整状态建立新基线，增量只更新出现的字段，硬件列表按设备 ID 合并。显式无效读数变未知。设备序列号只用于现有连接校验及机型识别，不写入观测载荷。

`inspect` 接受至少含一个已识别状态或部件字段的 `print` 报告，无需任务状态。空对象或只有 `command`、`msg`、序列号等信封字段的消息既不完成读取，也不替换基线。仅带格式错误的 `hms` 字段仍说明收到了状态报告，此时该来源为未知且覆盖不完整。若收到有效报告前断连、超时或登录失败，返回非零退出码和中文错误，不输出成功快照。已取得报告时按本次证据给出覆盖度。`status` 仍需有效任务状态。

沿用 `printer` 根、已有喷嘴 ID 和 `contains` 关系。新载荷使用带版本的 `bambu.*` 组件和源生成 JSON。一次组合请求中的同一实体只创建一次。旧 `faber.temperature` 和 `faber.print-status` 的含义不变。

| 范围 | 观测与边界 |
|---|---|
| `temperatures` | `bed`、已确认安装的 `nozzle-<id>` 和有传感器的 `chamber` 分别给出 `celsius`、`targetCelsius`。按挤出机 `hnow` 唯一对应喷嘴。打包温度低 16 位实测、高 16 位目标，逐半判断无效值。同帧优先部件读数。旧式整机喷嘴读数不能分摊给各喷嘴。 |
| `fans` | 从 `device.airduct.parts` 区分风扇和风门，保留设备编号、位置、当前用途、档位、单位和当前模式是否允许手调。X2D 编号 1、2、10、3 依次使用 `fans/part`、`fans/left`、`fans/right`、`fans/exhaust`。按编号合并变化，未知档位保留空值，显式 0 保留为 0。 |
| `chamber` | 展示 `modeCur`、`modeList` 中各模式与可手调风扇 ID，按 `ctrl` 和 `off` 判断。X2D 的 0 为 `cooling`，1 为 `heating`。强冷时左侧辅助，右侧按 `subMode` 区分辅助和过滤。加热保温时左侧加热且由设备管理，右侧过滤。主动加热能力按机型依据独立给出，缺依据时为 `null`。 |
| `lights` | 按 `lights_report[].node` 生成稳定的 `lights/<node>`，展示用途及原始 `mode`，保留闪烁等非开关状态。缺少灯表不能当作空表。 |
| `motion` | 返回任务状态与 `motion/x`、`motion/y`、`motion/z` 的坐标、单位 `mm` 和归零状态。报告有有效 `home_flag` 时依据 Studio 的逐轴规则；未上报时不沿用 Studio 的初始化默认值。现有 X2D 样本没有可靠坐标，返回 `null` 和部分覆盖。禁止用 `z_bias`、层高或任务进度推算位置。 |
| `errors` | 根实体上按下节规则投影三类来源，不依赖任务状态，允许单独读取。 |

字段依据见 [Studio 热床](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceCore/DevBed.cpp)、[舱温](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceCore/DevChamber.cpp)、[挤出机](https://github.com/bambulab/BambuStudio/blob/2273faba1db5df289d62bb06884547c632bb9768/src/slic3r/GUI/DeviceCore/DevExtruderSystem.cpp#L418-L419)、[X2D 机型](https://github.com/bambulab/BambuStudio/blob/master/resources/printers/N6.json)、[风道](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceCore/DevFan.cpp)、[灯](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceManager.cpp#L3336-L3342)及[轴状态](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceCore/DevAxis.h#L15-L17)。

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

按[打印错误解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3311-L3325)与 [HMS 解析](https://github.com/bambulab/BambuStudio/blob/master/src/slic3r/GUI/DeviceCore/DevHMS.cpp)处理。仅保留设备实际提供且能识别的原文、部件、级别及发生和解除时间。首次观测时间不能当作发生时间。既不跨查询推断历史，也不转储未知原始报文或凭据。

## 验证边界

1. xUnit 用带固定时间的脱敏样本或明确标为模拟的报告验证清单、组合请求、各部件、显式零、缺失、畸形及多个告警的出现和解除。回环 MQTT 验证接收、断连、超时、登录失败和新连接隔离。
2. 使用隔离的 `FABER_HOME` 检查 CLI、离线信息、凭据和多机查询。Moonraker 只用回环 HTTP 做兼容性回归，检查原有命令能用、未实现的范围正常返回 `unsupported`。检查严格 Release 构建、完整测试、发布脚本和 Windows x64 Native AOT 主包及第三方测试插件。不将本机结果外推到其他平台。
3. 真机对照按[系列计划](../../versions/0.1.x-printer-routes.md#v012)执行。2026-12-11 已有的一帧风道观测仅作字段依据。面板逐项调整、运动对照、告警发生与解除均需独立记录；未观察到的行为保持待验。本次开发不发送控制指令。

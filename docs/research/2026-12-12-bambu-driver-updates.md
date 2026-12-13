# 驱动如何跟踪上游更新 · 拓竹调研

**规划阶段** · 2026-12-12 调研 · 对照 Faber 0.1.2（`b132257`） · [返回待排期计划](../versions/unscheduled.md#driver-updates)

**新机型看正式发布和机型清单，新功能要同时看固件记录和设备解析代码。** 对比 Bambu Studio 2.9.1.70 和 2.9.2.62 的机型文件，可以发现新增的 P3C，却看不到同期 X2D 固件新增的 E1 净化器支持。

本次核对了公开资料、上游版本差异和 Faber 源码。文中的自动检查与提单流程待实现。实机证据引用仓库已有的 [X2D 只读验收](../versions/0.1.x-printer-routes.md#x2d-只读验收)，本次没有新增真机采样或回放。

## 拓竹的信息源

| 来源 | 跟踪内容 | 判断边界 |
|---|---|---|
| [官方新品公告](https://blog.bambulab.com/tag/press-release/)与 [Studio 正式版](https://github.com/bambulab/BambuStudio/releases) | 产品名、发布日期、硬件配置、软件支持范围 | 区分预告、正式发布和销售套餐。公告可以确认硬件规格，LAN 能力需另验。 |
| [Studio 机型清单](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/resources/profiles/BBL.json)与[设备配置](https://github.com/bambulab/BambuStudio/tree/v02.09.02.62/resources/printers) | 按机型 ID 比较子系列、喷嘴、风扇、舱体与通信能力 | 比较默认配置和各固件版本下的配置。区分字段缺失、明确关闭、明确开启。 |
| [各机型固件记录，以 X2D 为例](https://wiki.bambulab.com/zh/x2d/manual/x2d-firmware-release-history)与[官方公测帖](https://forum.bambulab.com/c/bambu-lab-x-series/bambu-x-series-public-beta-testing/153) | 新附件、告警、操作权限、已知问题和配套版本 | 公测以官方账号首帖为准，记录正式版是否落地。此次[英文页](https://wiki.bambulab.com/en/x2d/manual/x2d-firmware-release-history)与中文页快照进度不同，按机型和固件版本合并，保留来源。 |
| [DeviceManager.cpp](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/src/slic3r/GUI/DeviceManager.cpp) 与 [DeviceCore](https://github.com/bambulab/BambuStudio/tree/v02.09.02.62/src/slic3r/GUI/DeviceCore) | 状态字段、位掩码、部件绑定、命令与回执 | 客户端如何解释数据可以指导采样。核实具体机型、固件和连接模式下实际可读、可写的内容。 |
| [Home Assistant 拓竹集成的 H2D 诊断案例](https://github.com/greghesp/ha-bambulab/issues/1238) | 社区报告的兼容性问题与原始读数 | 交叉核实机型和固件，按[已有样本的处理方式](../../src/Faber.Drivers.Bambu/hardware-reports.md)脱敏。单条反馈先作为线索。 |

## 哪些变化值得开 Issue

### 新机型 · P3C 和 AMS 3P

对比 [2.9.1.70 的清单](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/resources/profiles/BBL.json#L7-L68)与 [2.9.2.62 的清单](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/resources/profiles/BBL.json#L7-L72)，`machine_model_list` 从 15 项增加到 16 项，唯一新增的是 P3C。按以下路径能找到新版全部 16 个机型的设备配置。

1. 从 `resources/profiles/BBL.json` 读取 `machine_model_list[].sub_path`，相对于 `resources/profiles/BBL/` 打开机型文件。统计机型时排除喷嘴孔径、耗材和工艺预设。
2. 从 [P3C 机型文件](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/resources/profiles/BBL/machine/Bambu%20Lab%20P3C.json)取得 `model_id=N11`，按 `resources/printers/<model_id>.json` 找到 [N11.json](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/resources/printers/N11.json)。`N11-V2` 是子系列。配置值为 `default_nozzle_count=7`，[官方公告](https://blog.bambulab.com/bambu-lab-p3c-brings-home-its-h3c-technology-at-half-the-price/)说明七个槽位中标配五个打印工具。
3. 对照 [Faber 离线机型表](../../src/Faber.Drivers.Bambu/BambuModels.g.cs)和[部件解析](../../src/Faber.Drivers.Bambu/BambuHardware.cs)。0.1.2 已收录 N11，但只枚举确认安装在打印头上的喷嘴，尚未映射工具架。当前槽位规则覆盖常规 AMS 和 AMS HT。Studio 还区分 [AMS 3P 类型](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/src/slic3r/GUI/DeviceCore/DevFilaSystem.cpp#L533-L540)和[槽位占用位](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/src/slic3r/GUI/DeviceCore/DevFilaSystem.cpp#L626-L635)。

**建议将同一机型的公告、配置和协议线索合并为一条兼容性评估 Issue。** 首次建立基线时只在报告中列出已有的适配缺口。以下为 Issue 示例。

> **[Bambu] 核查 P3C（N11）的工具架与 AMS 3P 映射**
>
> [2026-11-24 发布的 Studio 2.9.2](https://github.com/bambulab/BambuStudio/releases/tag/v02.09.02.62)支持 P3C。Faber 机型表已收录 N11，工具架与供料关系待验证。当前依据为厂商公告、配置与客户端源码。
>
> - [ ] 记录固件、连接模式和实际安装的工具。核对 LAN 状态推送与主动请求的完整报告。
> - [ ] 对照 `toolheads` 和 `temperatures`，核查换头前后的喷嘴 ID 和温度，区分工具在架、已挂载、空槽和未上报。
> - [ ] 对照 `feeders` 核查 AMS 3P 占用位、耗材和供料关系。无法证明的绑定保持未知。
> - [ ] 保存脱敏的完整与增量报告，补充回放测试，分别列明实测结果和仍缺的证据。

### 已有机型 · X2D 净化器与告警

**E1 净化器值得开适配评估 Issue。** [X2D 固件 01.03.00.00](https://wiki.bambulab.com/zh/x2d/manual/x2d-firmware-release-history)于 2026-11-25 列出 E1 支持，要求 Studio 2.9.1.70 和 Handy 4.4.0 或更高版本。Studio [2.9.1.70](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/resources/printers/N6.json) 与 [2.9.2.62](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/resources/printers/N6.json) 的 X2D 配置文件相同，但[净化器解析代码](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceCore/DevAirPurifier.cpp#L9-L37)已读取 `print.aux` 的位 37 和 `print.device.aps` 下的 `type`、`pm`、`gear`、`rpm`。

Faber 的[风道解析](../../src/Faber.Drivers.Bambu/BambuAirduct.cs)能识别风扇的过滤用途，[查询清单](../../src/Faber.Drivers.Bambu/BambuReports.cs)还没有独立净化器。现有 X2D 验收未覆盖 E1。应比较有无附件时的脱敏 LAN 报告，确认安装状态、读数单位与缺值语义。档位控制还需单独核实授权和回执。

**异常切换检测先核查告警覆盖。** [2026-05-15 公测版 01.01.00.65](https://forum.bambulab.com/t/x2d-firmware-v01-01-00-65-now-in-public-beta/252871)和[5 月 20 日正式版 01.01.01.00](https://wiki.bambulab.com/zh/x2d/manual/x2d-firmware-release-history)都提到打印中的异常切换检测和 Z 轴电机降噪。同一检测只跟踪一次。[现有错误解析](../../src/Faber.Drivers.Bambu/BambuErrors.cs)已保留未知码，先检查新事件是否通过 HMS 或打印错误上报、是否丢失信息。降噪若只改变电机行为，跳过。

### H2D 混合孔径打印与 X1 系列授权变化

- **混合孔径打印先观察。** H2D 从[旧配置](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/resources/printers/O1D.json)到[新配置](https://github.com/bambulab/BambuStudio/blob/v02.09.02.62/resources/printers/O1D.json)新增 `support_multi_diameter_calibration=true`。[发布说明](https://github.com/bambulab/BambuStudio/releases/tag/v02.09.02.62)确认 Studio 支持混合孔径打印。若只有切片策略改变，跳过。发现喷嘴标识、温度或供料映射变化时再立项。
- **授权变化优先检查回归。** [X1/X1C 固件 01.08.05.00](https://wiki.bambulab.com/zh/x1/manual/X1-X1C-firmware-release-history)引入控制指令授权。[官方说明](https://blog.bambulab.com/firmware-update-introducing-new-authorization-control-system-2/)区分状态推送与受限操作。对照 [LAN 读取流程](../../src/Faber.Drivers.Bambu/BambuLanReader.cs)分别核实订阅和主动 `pushall`。视频、写控制及其他机型各自验证。

## 其他驱动如何复用

每个驱动交付时记录下表四项。按厂商机型识别的驱动可沿用拓竹的方式。对接通用协议的驱动可以直接按接口和对象跟踪。

| 要记录的内容 | 拓竹 LAN | Moonraker 示例 |
|---|---|---|
| 上游来源和发布阶段 | 固件、Studio 正式版、官方公测 | Moonraker HTTP API、Klipper 状态对象及其发布记录 |
| 识别同一变化的依据 | 机型 ID、附件、具体能力或字段 | 接口、对象类型、字段及语义 |
| Faber 已依赖的行为 | 状态推送、喷嘴温度、AMS 槽位、告警 | [对象枚举与挤出机温度](../../src/Faber.Drivers.Moonraker/MoonrakerToolheads.cs) |
| 需要跟进和可忽略的例子 | 跟进新槽位编码，跳过套餐和纯切片预设 | 跟进温度字段改名。新增 `extruder1` 这类已能枚举的实例无需开单。 |

### 建议的检查流程

1. **保存可复查的差异。** GitHub Actions 定期按来源取数。首次只建基线，失败或数据不完整时保留上次成功记录。按版本标签或提交直接读取关键文件。[GitHub Compare](https://docs.github.com/en/rest/commits/commits#compare-two-commits) 整次比较最多列出 300 个变更文件，本次两版比较已达到上限。
2. **对照驱动判断影响。** 程序比较标识和字段，过滤纯文案、翻译和无关预设。可让 AI 结合发布说明、源码和测试解释差异，给出证据链接和待验证项。拓竹机型表变更可按[导入说明](../../src/Faber.Drivers.Bambu/hardware-reports.md#012-离线机型表)复核生成差异。
3. **决定是否提单。** 建议按下表分类，优先处理可能导致已发布功能失效的变化。
4. **合并同一变化。** 用驱动、机型或接口、具体能力查找已开放和已关闭的 Issue。将公告链接、版本号和发布时间作为证据。公测转正式、跨语言转载和重复运行只补充新证据。已修复后再次出现的回归需说明新的受影响版本并关联旧单。
5. **先验证再启用自动提单。** 用历史快照生成报告。预期 P3C 只出现一次，能从固件和源码发现 E1，异常切换检测合并公测与正式记录，混合孔径只有切片证据时保持观察。重跑相同输入不产生新 Issue，来源中断恢复后能补查遗漏。

| 建议优先级 | 判断依据 | 处理 |
|---|---|---|
| P0 | 认证、信任根、连接方式或已使用字段的类型、含义改变，可能导致连接失败或读数错误 | 开回归检查 Issue，列出受影响的查询和复现条件。 |
| P1 | 新机型正式发布，或新附件、新功能有明确的驱动适配需求 | 开兼容性或适配评估 Issue，附上游依据、支持缺口和验证清单。 |
| P2 | 只有预告、公测或社区反馈，或尚不清楚能否通过驱动接口访问 | 先在报告中跟踪，注明还缺什么证据。 |
| 忽略 | 纯界面、翻译、切片参数或现有驱动已覆盖的实例变化 | 不创建 Issue。 |

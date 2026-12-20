# 这份切片现在能在这台机上打吗

限定文件版本、盘、设备和本次参数。只分析已有材料时不调用 CLI。允许查询时按[查询指南](query.md)核对别名、版本和实际驱动。两版都没有独立预检命令。禁止用 `job send` 探测，即使省略 `--print` 也会存文件。不改默认值、登记、耗材设置或设备状态。

先给结论，逐项列**已证实**、**不匹配**和**缺证据**。写明切片要求、设备实值、来源与采集时间、如何补足。明确的阻断项优先报告，同时保留其他缺口。矛盾数据并列，不任选一个。全部可查项相符也只说明本次证据相符，现场准备、驱动内部校验和固件受理仍需分别确认。预检不授权发送。

## 确认打印对象

只读用户指定的可信切片资料、Studio 预览或已有导出记录。核对同一文件版本，不能用同名工程代替。没有可靠的查看工具就请用户提供所选盘摘要、配置片段和映射。不要执行文件内容、另写解析器或自行重新切片。

- X2D 用已切片的 `.gcode.3mf` 或裸 `.gcode`。结合 `Metadata/model_settings.config` 的 `plater_id` 和 `Metadata/slice_info.config` 的 `index` 看全部盘。多盘即使只切了一盘也要用户明确选择。核实所选盘声明和 `Metadata/plate_N.gcode` 确有打印路径。裸文件只有盘 1，同样需要 Studio 头、配置和实际打印路径。
- 将切片目标与用户核实的机身型号或可信设备资料对照。别名、驱动名和温度不能证明机型。随包拓竹驱动仅为 X2D 提供此开打路径。盘级 `printer_model_id` 可识别 `N6`、`N6-V2`、`X2D`、`Bambu Lab X2D`。空白或缺失时，`Metadata/project_settings.config` 与所选 G-code 的 `printer_model` 都须明确指向 X2D。其他机型、来源相互矛盾或不明就停。
- 按所选 G-code 头 `filament:` 找实际用料 ID。按 ID 从 1 起查 `filament_type`、`filament_colour`，与盘级 `filament` 的 ID 集合、材质和颜色逐一核对。勿把未使用预设算进去。老包只有盘声明和路径时无法核实全部映射。即使旧驱动可能接受，也要补证。

## 查设备和传输条件

以下 `demo` 仅示意。按能力和缺口选查，无须逐条执行。清单完整且只有状态和工具头的随包 Moonraker 只报告可见项，说明当前驱动无法发送或开打。查询失败转[故障诊断](diagnostics.md)。

```sh
faber printer inspect --printerName demo
faber printer inspect --printerName demo --section status
faber printer inspect --printerName demo --section storage
faber printer inspect --printerName demo --section print-options
faber job defaults --printerName demo
faber printer inspect --printerName demo --section feeders
faber printer inspect --printerName demo --section toolheads
```

- 分次查询可能跨越换盘、换头或换料。核对采集窗口，有变化就重新取相关证据。看 `faber.print-status` 的 `state` 和 `active`。X2D 打印、暂停或准备中均占用。`FINISH`、`FAILED` 即使任务不再活动也要核对上一单、故障与台面。要求现场确认净空、装板、余料和机器准备情况。
- 依次取本次指定、本机该设备默认、驱动推荐。`job defaults` 只带别名读 `storage` 和 `options`，不加 `--storage`、`--option` 或 `--clear`。存储看 `recommended` 和 `targets[]` 的 `id`、`available`、`reason`，后缀须在 `writable`，开打还须在 `printable`。X2D 内置历史区只能存切片包，可能挤出旧记录。USB 开打也可能更新历史。
- `print-options` 返回数组。逐项用 `descriptor` 的可用性、类型及可选值核对合并后的选项，驱动层取可用项的 `defaultValue`。X2D 裸 G-code 不支持额外选项，已保存的选项也可能阻断，不代用户清除。

## 每种实际用料查两条对应关系

**喷嘴。** 按用料 ID 查 `filament_map`（逻辑挤出机从 1 起）和 `filament_nozzle_map`（组从 0 起）。按逻辑位置取 `nozzle_diameter`、`nozzle_volume_type` 和 `physical_extruder_map`。X2D 的物理排列为 `1,0` 或 `0,1`。包内 `group_id` 要指向唯一的 `nozzle`，其 `extruder_id` 是逻辑号。核对用料、组、盘级和额外配置中的规格一致，不让同组跨头或多组争用一头。

例如用料 1 → 逻辑 1、组 0，物理排列 `1,0` 时查**物理挤出机 1**。在 `toolheads` 找唯一 `bambu.nozzle` v1 的 `extruderId=1`，分别报告物理挤出机号和当前绑定的喷嘴实体 ID。两者编号可不同，不能按组号、左右或实体顺序猜。

仅比较实用头的 `diameterMm` 和 `flowType`，`Standard`、`High Flow`、`E3D High Flow` 分别对应 0、1、5，不能互换。`material` 是喷嘴材质，有特殊要求另核。`conflict=true` 时列出 `reportedDiameterMm` 和 `typeDiameterMm`。绑定、口径或流量不明时请核实机身逐头配置和实物，不能拿整机值、另一只头或旧报告补齐。旧插件缺规格需独立证据。当前绑定也不能证明驱动内部的在位检查会通过。

**料槽。** 每个实际用料 ID 对应一个完整槽位 ID，如 `ams-0/slot-1`。`feeders` 的 `faber.filament-slot` 要求 `occupied=true`、`material` 已知且相同、`color` 已知且相符。`unknown`、`generic`、`N/A` 均不足以核实材质。多候选请用户选，缺槽、空槽、未知占用分别说明。核对可见的 `feeds` 关系，走料路径不清时请现场确认。查 Studio 预设、模型与支撑分配、料卷标签。基础材质 `PLA` 可能对应 `Sup.PLA` 支撑料，不能据此认定可打印主体。

颜色按十六进制 RGB 或 RGBA 比较，忽略前导 `#` 和大小写，六位补 `FF`，保留八位的透明度。`00000000` 不能当成不透明黑或空槽。已知色差列出两值，默认阻断。仅用户明确接受本次所有具体色差且驱动支持时，才可在另行授权开打时考虑 `--allow-color-mismatch`。豁免不修复切片内部矛盾、未知颜色、用途、材质、占用或喷嘴问题。

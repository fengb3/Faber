# 单机任务与回执

以下 `demo`、文件、盘号和映射仅示意。先读[查询指南](query.md)，按实际返回值替换，不能照抄。当前任务命令操作执行时的那一单，不能用本地编号锁单。

## 只检查

对照用户指定的文件和设备做只读核对。只查相关且可用的项。

```sh
faber printer status --printerName demo
faber printer inspect --printerName demo
faber printer inspect --printerName demo --section storage
faber printer inspect --printerName demo --section print-options
faber job defaults --printerName demo
faber printer inspect --printerName demo --section feeders
faber printer inspect --printerName demo --section toolheads
```

- 存储返回 `recommended` 和 `targets[]`。按 `id`、`available`、`reason`、`writable`（可存后缀）和 `printable`（可打后缀）核对。确认目标及覆盖历史的风险。只查默认值时不带 `--storage`、`--option` 或 `--clear`。打印选项是数组，读 `descriptor` 和 `defaultValue`，按本次参数、本机该设备的 `storage` / `options`、驱动默认值的顺序核对。
- 需要开打时确认设备空闲、现场已准备、文件来源可信且已切片。对照切片元数据或切片软件的可核实记录检查目标机型、选盘、耗材编号和实际使用的挤出机。多盘必须明确盘号。按 `faber.filament-slot` 的 `occupied`、`material`、`color` 匹配每种用料和完整槽位 ID。有多个候选就询问。不可按颜色或序号猜测。只有用户单独接受具体已知色差且驱动允许时才考虑 `--allow-color-mismatch`，不能放宽未知值、材质或喷嘴。
- 按用料到喷嘴、物理挤出机的映射逐一比对。若有 `bambu.nozzle`，查 `extruderId`、`diameterMm`、`flowType`、`material`、`conflict`。不按顺序猜左右。规格或绑定缺失、冲突、不符时停止开打，要求现场核实或重新切片。旧驱动缺少自动把关时同样需要可靠证据。
- 仅检查时列出匹配项、冲突和未核实项。上述检查无法证明固件会接受。不得上传、开打或更改配置来补证。

## 发送一次

用户只授权传文件时仅核实设备、文件、存储及其副作用。只传不验证可打印性，不附加盘号、用料、开打或打印选项。

```sh
faber job send --printerName demo --file ./sample.gcode.3mf
```

只有明确允许在这台机器上开打且上述核对通过，才选用带 `--print` 的形式。两条命令二选一。单盘可省略盘号。按实际用料重复 `--filament`，按需显式选 `--storage` 和已批准的 `--option 名称=值`。

```sh
faber job send --printerName demo --file ./sample.gcode.3mf --print --plate 2 --filament 1=ams-0/slot-1 --filament 2=ams-0/slot-0
```

读标准输出的 `success`、`jobId`、`deviceTaskId`，结合退出码及标准错误里的存储阶段。仅传的 `true` 表示存储或复用成功，带开打的 `true` 只表示接受启动。用新状态核对实际开打。`false` 表示失败，启动前复查失败时文件可能已存。`null`、超时或缺回执按结果未知处理。勿重复提交或自行清理设备文件。

## 当前任务与操作归属

执行前和读回后立即读同机 `printer status`。比较采集时间、状态、设备任务号、可用的本地关联、名称、盘号及工程证据。`jobId` 标识一次发送，不能替代 `deviceTaskId`。后者可能延迟、为空或在任务结束后保留。外部任务可能无本地关联。只凭同名、相同进度或同一对象编号不能认定同单。编号中断、证据冲突、换单或换盘后又切回均保留不确定性，停止后续控制。需要操作新任务时重新确认授权。

- 明确暂停或恢复才执行 `faber job pause --printerName demo` 或 `faber job resume --printerName demo`。X2D 暂停前应为 `RUNNING`，恢复前应为 `PAUSE`，确认仍为原暂停任务且现场允许继续。暂停被拒时查状态和错误，不升级为终止。
- 明确要终止这单且用户理解不能继续时才执行 `faber job terminate --printerName demo`。取消等待、暂停和取消打印含义不同。X2D 须核对同一任务的 `FAILED` 和取消码 `0x0300400C`，结合 `readback.printError` 与 `errors`。仅失败、码缺失、其他故障或归属冲突均不能确认取消。
- 先用 `faber job objects --printerName demo` 查 `plate`、`objects[].id/name/skipped`。选件图可用时按 `image.decoding` 和原尺寸 `pngBase64` 核对，不能用相机坐标代替。确认当前盘归属、用户指定对象唯一且未跳过，至少保留一件。不能核实清单归属（如裸 G-code）就停。获明确授权才执行 `faber job skip --printerName demo --object-id 444`，再查同盘对象和已跳清单。

## 部件与结果

只在对应实体的 `faber.controls` 中查 `payload.properties` 或 `payload.actions`，核对 `available`、`reason`、单位、上下限、步长和枚举。用完整实体 ID。按 `faber printer set --help` 或 `faber printer invoke --help` 组装一次请求。

- 温度需明确部件、绑定、目标和现场安全条件，不能代选温度。设定 `targetCelsius` 后查 `temperatures` 的实际 `celsius`。目标匹配不等于到温，关闭加热也可能仍烫。
- 点动 `jog` 需明确轴、方向和单次 `deltaMm`，确认空闲、已归零、有人在机旁核实净空与剩余行程。不自动归零、连续点动或补发。位置不明时由现场核对。
- 任务控制及部件请求的 `outcome=accepted` 仅表示受理。`notSent` 未发送，`rejected` 被拒，`unknown` 未知。失败可能只有标准错误。即使非零退出也保留已有回执。
- `readback=null` 尚无读回，`matches=null` 无法判断，`false` 表示当时未匹配。只有 `readback.matches=true` 且归属、时序与目标一致才能报告对应状态已匹配。任务看 `state`、`deviceTaskId`、`skipped` 或 `printError`，部件看 `actual`、`observedAt`。证据不足只读复查，仍不明确就报告待确认，不重发。

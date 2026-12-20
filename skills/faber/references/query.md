# 发现设备和读取状态

以下用 `demo` 代表用户已登记的别名。命令默认输出 JSON，分别保留退出码、标准输出和标准错误。先确认可信的 `faber`，只查用户指定的范围。

```sh
faber --version
faber printer --help
faber printer inspect --help
faber printer list
```

`list` 是本机登记，按 `name` 和 `driver` 选设备，不代表在线。无需扫描局域网。空数组表示当前环境没有登记。只知道机型而有多台匹配时请用户选别名。不要贴出完整登记。

## 进度和能力

预检、诊断或要求不写本机登记时，先读[只读预检](preflight.md)或[故障诊断](diagnostics.md)。用 `faber printer inspect --printerName demo --section status` 查根实体 `printer` 的 `faber.print-status` v1，读取 `payload.state` 等字段。它不提供宿主追踪的本地任务号。下方常规进度查询中的 `printer status` 和持续查询 `printer watch` 可能写回本机任务关联。

```sh
faber printer status --printerName demo
faber printer inspect --printerName demo
faber printer inspect --printerName demo --section toolheads
```

- 单机状态看 `printerName`、`source`、`observedAt`、`state`、`jobName`、`progressPercent`、`layer`、`totalLayers`、`remainingMinutes`、`nozzleCelsius`、`bedCelsius`。剩余时间是估计值。按需核对 `jobId` 和 `deviceTaskId`。查询失败看标准错误，不用旧状态填补。缺失或 `null` 表示未知，不能当作零、空闲或已完成。
- 只有用户询问全体时才省略别名运行 `faber printer status`。逐项读取 `printerName`、`status` 和 `error`。退出码 1 时仍解析有效数组，分别报告成功结果和 `error.code`、脱敏原因。失联的机器不能列入空闲候选。
- 默认 `inspect` 看 `observedAt`、`availableSections`、`availableSectionsCoverage`。按需用 `--section` 一次查一项。`partial` 可能漏项，可针对相关范围只读单查。清单 `complete` 时不假定额外能力。随包 Moonraker 仅查询状态和工具头，不能传文件、开打、控制或截图。
- 常规单查按 `sections[].section` 和 `coverage` 判断范围。按 `entities[].id`、`components[].type`、`schemaVersion`、`payload` 和 `relations` 识别部件，保留完整 ID 和大小写。`complete` 仍可能缺字段，`partial` 只陈述有证据的项，`unsupported` 表示驱动无法提供该范围。存储与打印选项的特殊结构见[只读预检](preflight.md)。

## 版本边界

以安装版本及匹配驱动为准。依次查看命令组和子命令帮助，例如 `faber job --help`、`faber job send --help`。帮助中存在命令不代表设备支持。

| CLI 基准 | 对当前判断的影响 |
| --- | --- |
| 公开预览 0.2.0-rc.1 | 已有单机任务、原始相机帧、拓竹料槽和错误来源。随包驱动没有 `bambu.nozzle` 规格和启动喷嘴校验。盘级机型明确的包只查盘声明和打印路径，不能依赖它发现 G-code 用料冲突。 |
| 主线 0.3.6 | 随包拓竹驱动新增逐头规格，X2D 开打在上传前、发启动指令前两次核对用料所需喷嘴，强化任务关联及终止证据。旧插件可能缺字段。服务不在本 Skill 的执行范围。 |

不要调用未核实的 `job preflight`、`snapshot --format jpeg`、`schema` 或 `skill install`。版本或插件不匹配时说明无法确认的能力，不自行换用底层协议。

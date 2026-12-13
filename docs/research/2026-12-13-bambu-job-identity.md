# 拓竹打印任务编号与 Faber 的任务关联

2026-12-13 · Faber 0.1.5（`c2f3bec`）· [0.2.0 任务关联提案](../versions/0.2.x-print-jobs.md#job-identity)

**X2D 实测可以通过局域网暂停、继续、跳件和终止从 Studio 发起的当前任务。** 本机没有使用该任务的切片文件，从打印机读到了两个对象。设备的 `print.task_id` 在这次打印、暂停、继续和查询重连期间保持一致，主动终止后仍保留。编号有值不能证明机器还在打印，也不能证明由谁发起。[完整验证记录](#verification)

<a id="x2d"></a>

## 这台 X2D 实际返回了什么

通过临时只读程序复用 Faber [登记与凭据读取](../../src/Faber.Cli/Registry/PrinterRegistry.cs)和 [LAN 证书验证、订阅与状态请求](../../src/Faber.Drivers.Bambu/BambuLanReader.cs)。两次独立连接各请求一次 `pushall`，分别检查 `print.command=push_status`、`msg=0` 的完整报告。对照字段如下，已省略设备标识、文件名、路径和实际任务编号。

| `print` 字段 | 第一次 | 重新连接后 |
|---|---|---|
| `gcode_state`、`print_type` | `FINISH`、`local` | 相同 |
| `task_id` | 非零十进制字符串 | 同一个值 |
| `job_id`、`lan_task_id`、`subtask_id` | 均为字符串 `"0"` | 相同 |
| `project_id`、`profile_id` | 均为字符串 `"0"` | 相同 |
| `subtask_name`、`gcode_file` | 均为非空字符串 | 相同 |
| `gcode_start_time` | 未上报 | 未上报 |

首轮两次采样间隔数秒，未发生任务切换。`local` 是设备报告的任务类型，不能据此判定具体由哪个客户端发起或是否开启了仅局域网模式。随后补读的整机固件版本为 `01.03.00.00`。后续试验见[验证记录](#verification)。

## 为什么现在只看得到名称

Faber 0.1.5 的[拓竹解析器](../../src/Faber.Drivers.Bambu/BambuReports.cs)将 `subtask_name` 作为 `jobName`，缺少名称时回退到 `gcode_file`。[状态摘要](../../src/Faber.Sdk/PrinterSnapshot.cs)与 [CLI 输出](../../src/Faber.Cli/ObservationOutput.cs)尚无任务编号。[持续监看](../../src/Faber.Drivers.Bambu/BambuWatch.cs)还会按快照内容去重。接入任务编号时，要让只含编号变化的增量也能更新状态并触发监看输出。

## 其他证据可以说明什么

| 来源 | 观察与限制 |
|---|---|
| 官方 Bambu Studio | [状态解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3417-L3513)分别读取 `gcode_state`、`job_id`、`task_id`、`subtask_id` 和名称。查切片信息时会[跳过空值或零值](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L4338-L4346)。这些字段用途不同。 |
| 官方 Studio 发送路径 | [发送等待逻辑](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Jobs/PrintJob.cpp#L587-L619)含比对 `job_id` 的分支，也能在设备进入打印状态时返回。[云端与 LAN 直接发送](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Jobs/PrintJob.cpp#L768-L822)传入的回调不同，不能推断 LAN 必定提供可用的 `job_id`。 |
| [另一台 X2D 的公开报告](https://github.com/DrozmotiX/ioBroker.bambulab/issues/258) | 同样在 `local`、`FINISH` 状态保留了非零 `task_id`。`job_id`、`lan_task_id` 为零，`subtask_id` 为空。报告中的名称为 `Untitled`，路径指向盘内 G-code。这两个值都可能重复。 |
| [H2C 的第三方 LAN 实测](https://github.com/ClusterM/open-bamboo-networking/blob/09e98c8f1d34104a036ba4678e911d9d5e83a865/research/12.01.01-fields-job.md#L51-L59) | 固件 01.02.00.00 的开打回执中 `task_id` 仍为零，约两秒后新状态才带上新编号。任务之间仍可见上一次编号。该记录明确将 X2D 列为待验证，不能照搬两秒时限。 |

<a id="scope"></a>

## 设备编号是否跨机器唯一

现有证据不足以确认 X2D 固件是否为每台机器独立计数，也未找到拓竹对 LAN 任务编号跨设备唯一的保证。本次只测一台 X2D。Studio 任务终止后，先后从[裸 G-code 和切片包重新开打](2026-12-13-bambu-job-send.md#从本地文件开打)，三次打印的非零 `task_id` 各不相同。H2C 的实测支持该机在本地分配 `task_id`，[相应客户端按打印机分别记录近期编号](https://github.com/ClusterM/open-bamboo-networking/pull/138)。这不能证明不同机器的编号必然重复或永不重复。

Faber 按设备隔离这些编号。先定位打印机登记和当前连接，再核对编号来源、编号值与本次打印过程。即便在同一台机器上，也不能把设备编号当作永久唯一的历史记录键。跨机器引用任务用 Faber 自行分配的 `jobId`。

<a id="external-jobs"></a>

## Studio 或机身发起的打印

[社区在 X2D 上的观察](https://github.com/ClusterM/open-bamboo-networking/blob/09e98c8f1d34104a036ba4678e911d9d5e83a865/research/12.01.01-fields-job.md#L40-L43)显示，机身开打时名称可能到后续状态报告才出现，显示的可能是项目标题或文件名。Faber 可以从打印机报告中发现正在执行的任务，无需取得发起端的文件。仅凭 `print_type=local` 或名称无法可靠区分具体发起端。

[X2D 手册 §7.3.2](https://csm.bblcdn.com/hub/7c58718aaa2e40edab56efb87419a96a.pdf#page=102)说明仅局域网模式下的开发者模式允许第三方管理打印任务。[Studio 设备页](https://csm.bblcdn.com/hub/7c58718aaa2e40edab56efb87419a96a.pdf#page=46)提供当前任务的暂停、继续、停止和跳件操作。是否接受 Faber 的具体指令，仍需按固件、权限和发起方式核实。[当前任务命令提案](../versions/0.2.x-print-jobs.md#external-jobs)

<a id="controls"></a>

## 任务编号能否约束控制指令

[Studio 的普通暂停、继续、停止与跳件指令](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L1460-L1511)中，`sequence_id` 用于关联请求与回执，跳件还传入对象列表。这几条普通指令没有携带 `task_id`。另有带 `job_id` 的取消路径，不能据此假设每种控制都支持按打印任务编号执行。

0.2.0 按所选机器的当前任务操作，用户不传任务编号。驱动发送前复查状态，跳件时还要核对当前盘和对象。若核对之后、设备执行之前恰好换单，仍有误操作风险。应分别记录发出前的目标、回执和后续状态。发现换单或无法归属时，不把回执当成原任务已按要求执行的证明。

## 没有本地切片文件时如何找到打印件

1. [设备报告解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L2828-L2848)读取 `plate_idx` 和 `s_obj`。前者是盘号，后者是已跳过的对象编号。Studio 还读取 [`fun` 的第 49 位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L4887)判断设备能力。单凭这些字段无法列出全部打印件。
2. [Studio 跳件对话框](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/PartSkipDialog.cpp#L431-L453)在本地缺少资料时，通过[当前工程文件请求](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Printer/PrinterFileSystem.cpp#L292-L350)获取 `Metadata/slice_info.config` 等文件。可从设备直接请求这份元数据，无需先按名字猜存储里的 3MF。
3. [清单解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/SkipPartCanvas.cpp#L689-L738)按盘匹配 `index`，检查 `label_object_enabled`，读取每件的 `identify_id` 和名称，再[叠加已跳清单](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/PartSkipDialog.cpp#L735-L747)。对象编号与任务编号独立。清单中出现对象只说明存在这件，能否再跳需按实际状态核对。

<a id="object-positions"></a>

## 如何从选件图还原打印件俯视轮廓

**同一编号的全部像素就是该件在选件图中的俯视区域。** 下图用简单几何图形和测得的中心位置重绘，便于核对两件间距。图中的编号、坐标轴和尺寸线仅用于说明。实际轮廓从原始像素提取，反映切片布局，不能据此判断实物是否移位或脱落。

![第 1 盘布局示意，444 和 480 的中心间距约 74 mm](x2d-object-positions.svg)

### 设备只读验证

在[切片包试打](2026-12-13-bambu-job-send.md#已切片的-3mf)终止后，通过 X2D 的当前工程接口读取第 1 盘。读前读后均为 `FAILED`，任务编号、名称和盘号不变。未发起新任务。设备返回 `Metadata/pick_1.png`（1,426 字节）、`slice_info.config` 和 `model_settings.config`，传输校验通过，三份文件的 SHA-256 均与本地切片包对应成员一致。同一接口请求 `plate_1.json` 和 `top_1.png` 时均返回 `result=1`，此次没有取得这两份文件。

Studio [获取选件图和清单](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/PartSkipDialog.cpp#L431-L446)后，按[像素颜色](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/SkipPartCanvas.cpp#L456-L467)和[通道顺序](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/SkipPartCanvas.hpp#L32-L57)还原对象编号。对本次 512 × 512 原图按 `R + 256 × G + 65536 × B` 解码，忽略背景 0，得到的两个编号与该盘的 `identify_id` 集合完全一致。必须在缩放、插值、着色之前解码。

### 从像素提取轮廓

按编号取出全部像素即可得到每件的二值掩码。需要描边时，检查每个像素的上、下、左、右四个邻居。只要有一个邻居的编号不同或超出图片边界，就保留该像素作为边界。这样可以保留孔洞和同一编号的多个分离区域。仅还原轮廓无需解析 G-code 或换算毫米。

本地复核使用与设备回读 SHA-256 一致的选件图。对象 `444` 共 2,601 个像素，其中 200 个边界像素。对象 `480` 共 2,060 个像素，其中 143 个边界像素。边界像素数取决于分辨率和邻居判定方式。以下坐标仅用于核对结果，不属于 CLI 需要输出的字段。

| 跳件编号 | 选件图 RGB | 像素列范围 | 像素行范围 | 俯视投影中心估计 (X, Y) | 首层路径包围框中心 (X, Y) |
|---|---|---|---|---|---|
| 444 | 188, 1, 0 | 159–209 | 229–279 | (92.25, 128.75) mm | (92.25, 128.71) mm |
| 480 | 224, 1, 0 | 307–357 | 228–278 | (166.16, 129.11) mm | (166.14, 129.09) mm |

图像像素从左上角的 0 起算，表中含两端。切片记录的打印区域为 256 × 256 mm，结合[俯视投影方向](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/GLCanvas3D.cpp#L12775-L12786)，本例取每件像素中心的平均值，按 `X = (列 + 0.5) / 2`、`Y = (511.5 − 行) / 2` 换算。其他盘面需另核对可打印范围、留白和方向。仅区分相对位置无需换算成毫米。

### 本地文件交叉核对

- 切片包的 `plate_1.json` 里，`bbox_objects.id` 实际为 `474`、`510`。[Studio 写入首层框时使用打印对象编号](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Plater.cpp#L21138-L21168)，与[切片清单中的实例标识](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/libslic3r/Format/bbs_3mf.cpp#L9248-L9281)不同。不能把框编号传给跳件命令，也不能按顺序或固定差值转换。
- 此次裸 G-code 保留了 `start printing object, unique label id` 和对应结束注释，首层先打印右侧的 `480`。在绝对 XY、相对挤出的区段，按对象分别统计首层有正向挤出的平面移动，排除空驶和原地进料。两件路径包围框的中心与俯视图估计的距离均小于 0.1 mm。这是本例的交叉核对结果，不代表一般精度，也未验证裸 G-code 的跳件权限。

### 用于跳件时的限制

这次验证了终止后读取选件图。此前 Studio 打印中验证了获取对象清单并跳件，未同时读取选件图。正在打印时取得正确的图、切换任务时排除旧图仍需验证。无法核实图的归属时不提供该图。若无法确认编号属于当前任务，不能据此发送跳件指令。

<a id="verification"></a>

## 三项限制的验证记录

以下使用 Faber 0.1.5 的登记、凭据与 LAN 连接代码和临时验证程序。正式 CLI 仍未实现 `job`。实测只记录核对结果，不保存文件名、模型、访问码或设备原始报文。

| 验证问题 | 结论 | 尚待核对 |
|---|---|---|
| 能否避免给同一次打印重复编号 | 这次 Studio 打印在重连、暂停、继续与跳件期间保持相同的设备编号，与上一单不同。并发分配本机编号已通过独立模拟。 | 同一文件连续重打、跨重启编号复用与正式 CLI 的持久化行为。 |
| 外部启动后能否控制 | 这台 X2D 接受了从 LAN 发出的四种控制请求。每种仅发送一次，均有成功回执和状态读回。 | 机身面板启动的任务、不同权限配置、从暂停状态直接终止。 |
| 无本地切片文件能否取得跳件清单 | 已直接从当前工程读到两个独立对象，单件跳过后另一件继续打印，操作者已现场确认。 | 未标记对象的切片和裸 G-code 是否有可用清单。 |

### X2D 结束状态与对象读取

同一台 X2D，整机固件 `01.03.00.00`。完整报告为 `FINISH`、第 1 盘、85/85 层，`fun` 第 49 位为 1，`s_obj=[]`，未见 `obj_list`。独立连接复查时设备任务编号未变。临时程序把该状态判为无活动任务，返回“没有正在打印的任务，操作不了”，未下发控制。

通过设备证书和序列号验证后，按 [Studio 当前工程请求](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Printer/PrinterFileSystem.cpp#L302-L330)在 TLS 文件通道读取 `Metadata/slice_info.config`。参考[社区记录的通道封装](https://github.com/ClusterM/open-bamboo-networking/blob/09e98c8f1d34104a036ba4678e911d9d5e83a865/research/06.04-port-6000.md#L175-L198)。已收到 2,528 字节，文件 MD5 与设备报告相符。只有一盘，盘号匹配，已开启对象标记，共 5 件，每件有名称，标识互不重复。读取前后均为 `FINISH`，盘号和任务编号未变。**任务结束后仍能读到清单，因此不能用清单存在来判断正在打印。**

文件服务报告 API 版本 3，可下载内置模型，列出内置和 USB 两种上传目标。本轮只读取能力与元数据。后续的[文件传输与开打试验](2026-12-13-bambu-job-send.md)单独核对了 USB 存储、实际文件内容和新任务编号。

### 从 Bambu Studio 启动的双件测试

操作者确认从 Studio 启动双件测试。首份完整报告为 `RUNNING`、`local`、第 1 盘、第 0/85 层。与上一单相比，盘号和总层数完全相同，非零 `task_id` 已改变。`job_id`、`lan_task_id`、`subtask_id` 仍均为 `"0"`。这说明设备进入 `RUNNING` 时可能还在准备，不能仅凭该状态断言正在挤出材料。

没有使用本地 3MF，从打印机当前工程取得 1,840 字节的切片元数据，文件 MD5 与回包相符。盘号为 1，对象标记已开启，读出两个带名称的独立对象 `444`、`480`，初始已跳列表为空。读取前后状态、设备任务编号和盘号一致。由此验证该固件在这次 Studio 任务中可以直接提供跳件清单。

准备期间两次独立连接各连续观察 110 份报告，任务编号没有变化。第 0 层曾报告 19%，进入第 1 层时为 20%。以下操作只针对操作者指定的这次双件测试。测试程序在本机复核当前设备、任务和状态，每次操作单独连接，设备请求不传任务编号。按操作名与 `sequence_id` 匹配回执，另取完整报告核对结果。

| 操作 | 真机回执和读回 |
|---|---|
| 暂停 | 第 1/85 层、20% 时发送一次 `pause`，收到成功回执，读回 `PAUSE`，层数和任务编号未变。 |
| 继续 | 重连后仍为 `PAUSE`。发送一次 `resume`，收到成功回执，读回 `RUNNING`。同一任务随后推进到第 3 层，未重新传文件。 |
| 跳过一件 | 第 3/85 层、25% 时重新读取当前工程清单，两件标识仍为 `444` 和 `480`。发送一次 `skip_objects`，仅选择 `444`。收到成功回执，读回 `s_obj=[444]`。重连后任务编号未变，继续到第 9/85 层、29%，已跳数量仍为 1。操作者确认只有一件继续打印。 |
| 直接终止 | 第 12/85 层、32% 时处于 `RUNNING`，直接发送一次 `stop`，收到成功回执。首次读回为 `FAILED`、12 层、33%，`print_error=0`。两次独立重连都读到 `FAILED`、0 层、0%，`print_error=50348044`。原任务编号仍在。 |

十进制 `50348044` 对应十六进制 `0300400C`，与 [Studio X2D 中文码表](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/hms/hms_zh-cn_20P.json#L19982-L19985)的“任务已取消”一致。这里依据本次停止回执和随后出现的取消码确认终止。单独的 `FAILED` 不足以说明是谁终止或发生了什么故障。重连后执行空任务预检两次，都返回“没有正在打印的任务，操作不了”，没有再次发送控制。

### 离线模拟

**现有驱动回放。** 用 0.1.5 的 `BambuReports.Merge` 合入一份模拟的 `RUNNING` 完整报告，再仅把 `task_id` 从 `701` 改为 `702`。只含编号变化的增量返回 `false`。随后传入同名、同进度、新编号的完整报告，解析返回 `true`，但固定采集时间后两个状态摘要相同。单独改变状态时能依次读到 `PAUSE`、`RUNNING`、`FINISH`。因此现有解析器能反映状态变化，无法单靠编号变化区分同名任务。

用独立的本地模拟验证拟议规则，20 项通过。25 次连续观察只分配一个编号，8 个进程并发首次观察也只分配一个。覆盖同名换单、跨机重号、重复发现、活跃任务没有编号、无活动任务、权限不足、对象清单缺失和取清单期间换单。使用临时数据库模拟并发，本机编号、身份可信条件、权限与设备输入均由实验提供。此结果无法证明设备编号唯一，也不代表真实固件已接受控制请求。

### 剩余验证

1. **同文件重打。** 在同一台机器上连续打印同一文件两次。分别记录发送前、开打回执、准备、打印和结束时的状态与编号。比较每次 `task_id` 首次出现的时点、是否变化和结束后是否残留。
2. **正式命令与并发。** 0.2.0 实现后，用不同 CLI 进程同时运行 `printer status` 和 `watch`，验证暂停、继续及重新连接后本机编号一致。用脱敏回放覆盖延迟、漏帧、零值和断连。
3. **其他来源和换单。** 从机身面板启动打印，检查控制权限和跳件清单。补测暂停状态终止和跨重启打印。检查编号是否复用、旧报告是否可能混入新任务。

验收时分别记录机型、固件、任务来源及连接模式。对外用一致的代号替换非零编号，保留相等关系和缺失、空串、零值之间的区别。

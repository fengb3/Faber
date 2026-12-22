# Faber 已知问题与待验证事项

截至 2026-12-16，[0.2.0 实现](https://github.com/fengb3/Faber/pull/12)已合并，正式 CLI 在一台 X2D 上完成[五项主流程实测](versions/0.2.x-print-jobs.md#x2d-真机验收清单)。[三平台原生包复验](versions/0.2.x-print-jobs.md#本机自动验证)已完成，[四渠道已发布 v0.2.0-rc.1 预览版](versions/0.2.x-print-jobs.md#合并与发布记录)。稳定版尚未发布。下列异常和能力限制尚未安排修复版本。

## 已观察到的异常

| 问题 | 现场证据与影响 | 后续如何核对 |
|---|---|---|
| X2D 文件服务握手中断 | 0.2.0 在 Windows x64 连接固件 `01.03.00.00`。文件端口 6000 建连后约 20 秒断开，未收到 TLS 数据，同时仍能查状态、从面板浏览 USB。操作者重启后传输恢复。[第 2 步记录](versions/0.2.x-print-jobs.md#x2d-真机验收清单) | 区分握手前断开和证书链不完整。记录断开前最后一次请求、TLS 关闭过程与恢复条件。正常关闭已在回环中验证，尚未确认中断原因。 |
| 相机实况间歇断流 | X2D 在 Windows x64 上运行 `camera live` 时曾在约 18.8 秒和 113 秒后中断。单独取流也出现过。部分诊断捕获到解密失败，尚不能据此解释所有断流。[取流记录](../src/Faber.Drivers.Bambu/hardware-reports.md#014-x2d-原始取流) | 分别长时间运行单独取流和与 `watch` 并行取流，记录先断开的连接、持续时间、驱动与播放器各自的退出状态。真机已观察到 TCP 连接关闭，尚未确认设备是否收到协议关闭通知。 |
| 状态查询与持续监看偶发断连 | X2D 的 `status` 曾查询失败，`inspect` 和 `watch` 曾在读取状态期间断开。重新查询能恢复。高温补测首轮因监看中断而主动关热。[查询记录](versions/0.1.x-printer-routes.md#v015-hardware) · [监看记录](versions/0.1.x-printer-routes.md#v015-thermal) | 对照单次查询、持续监看和并行连接，定位断连阶段。将 MQTT 与相机媒体连接分开记录，避免因读取失败重复下发控制。 |
| 空闲加热时舱温目标归零 | X2D 已切换至 `heating` 并读回 60 °C 目标。约 5 分钟后实测 37 °C、目标已为 0，早于脚本关热请求。关热后仍读到 `heating`。停热原因未确认。[独立查询记录](versions/0.1.x-printer-routes.md#v015-thermal) | 在 [Issue #9](https://github.com/fengb3/Faber/issues/9) 跟踪固件、面板提示和控制时间线。保留设备停热行为，不自动续热。 |

## 当前能力限制

| 项目 | 已知边界 | 后续如何核对 |
|---|---|---|
| X2D 裸 G-code 暂停 | 0.2.0 在 Windows x64 通过 USB 启动裸文件。固件 `01.03.00.00` 在第 2 层拒绝暂停，随后报告 `0502C012`，任务继续至自然完成。同机切片包暂停、继续均成功。[两单实测](versions/0.2.x-print-jobs.md#x2d-真机验收清单) | 对照相同模型的两种格式和面板可用操作，区分格式、任务来源和阶段的影响。拒绝后先查询实际状态，避免重复发送。 |
| XYZ 坐标与剩余行程 | X2D 能读到各轴归零标记。当前 `motion` 的 `position` 为 `null`，不能推算剩余行程。单次允许步长也不能说明还有多少移动空间。[运动字段](../src/Faber.Drivers.Bambu/hardware-reports.md#012-温度灯光运动和设备报错) | 查找可靠的位置和轴限位数据，与机身实测对照。无证据时维持未知。 |
| HMS 告警的设备时间 | 已记录 Faber 看到告警和确认解除的时间。设备时间字段语义、时区还未核实，`occurredAt` 和 `clearedAt` 保持 `null`。[告警字段](versions/0.1.x-printer-routes.md#查询设备报错) | 对照脱敏报告和面板时间，区分设备事件发生时间与 Faber 采集时间。 |
| AMS 支撑料用途 | 一份 X2D 样本中，Faber 显示基础材质 `PLA`，Studio 和 OrcaSlicer 还标出了支撑用途 `Sup.PLA`。[显示差异](../src/Faber.Drivers.Bambu/hardware-reports.md#同一设备的显示差异) | 对照普通料与支撑料的预设和上报字段，确认哪些机型能可靠识别用途。 |

## 待补验证

| 项目 | 已验证 | 仍需的证据 |
|---|---|---|
| XYZ 实际点动（暂缓） | 已验证归零状态和无效步长的拦截，实机未发送移动指令。[锁定记录](versions/0.1.x-printer-routes.md#v015-hardware) | 机旁确认可用行程后，逐轴核对实际方向和毫米数。截图可辅助判断方向。 |
| 喷嘴和风扇的物理位置 | 双喷嘴目标可分别设置，四路风扇的百分比档位可独立读回。[温区与风扇实测](versions/0.1.x-printer-routes.md#v015-hardware) | 从机身逐一操作，对照喷嘴编号、风扇 ID 和物理左右位置。当前未测量 RPM。 |
| 舱灯现场对照 | 面板开灯已对照画面。Faber 开关舱灯已核对状态与相机亮度。[相机与面板](versions/0.1.x-printer-routes.md#机旁对照与并行复测) · [控制实测](versions/0.1.x-printer-routes.md#v015-hardware) | 补充由 Faber 开关舱灯时的机旁目视确认。 |
| Dashboard 相机与常驻监看 | 人工合成视频用于浏览器回放，回环服务覆盖实况请求、中断、恢复和撤销授权。 | 用 X2D 核对舱灯变化和画面新鲜度。在实体手机、平板和受信局域网记录常亮支持、观看时长和断流恢复。[联合验收步骤](versions/0.4.x-dashboard.md#联合验收步骤) |
| Dashboard 第三方集成 | 独立回环宿主覆盖整页、组件授权、共享订阅和直接供数。相机画面使用合成关键帧，后端撤权使用回环 HTTP 与 WebSocket。 | 用同一 X2D 候选包在受信网络、桌面与实体移动端联验嵌入、实况、断线恢复和单端撤权。[0.4.6 联合验收](versions/0.4.x-dashboard.md#046-x2d-与移动端联合验收) |
| HMS 告警出现与解除 | 回环测试覆盖出现、重排、解除和再次出现。真机上读到两条面板未显示的内部记录。[HMS 记录](../src/Faber.Drivers.Bambu/hardware-reports.md#hms-记录与界面显示) | 待正常使用中自然出现可见告警时，对照出现与解除前后的面板、设备码、`inspect` 和 `watch`。 |
| 固件拒绝与授权条件 | 回环 MQTT 已验证拒绝、超时和未知回执。真机控制仅覆盖一台 X2D 在任务结束后的 LAN 配置。[控制条件](versions/0.1.x-printer-routes.md#操作锁定与命令回执) | 在正常使用中遇到拒绝时，记录机型、固件、授权条件和脱敏回执，区分驱动拦截与设备拒绝。 |
| Bambu Studio 发起的任务 | 0.2.0 正式 CLI 已验证面板和 OrcaSlicer 发起的任务。Studio 发起的任务仅有[临时程序记录](research/2026-12-13-bambu-job-identity.md#verification)。 | 用正式 CLI 核对任务识别、选件图、暂停、继续、跳件及运行中和暂停后两种终止路径。分开记录请求受理和后续取消码。[补验步骤](versions/0.2.x-print-jobs.md#x2d-待补验项目) |
| X2D 同单多耗材 | 棕色和透明 PETG 已分单验证实际进料。同单组合仅有[回环与回放证据](versions/0.2.x-print-jobs.md#本机自动验证)。 | 用同一盘实际使用两种耗材的切片，逐项核对槽位映射、设备报告、实际进料和成品位置。[补验步骤](versions/0.2.x-print-jobs.md#x2d-待补验项目) |
| USB 文件可见性与内置区开打 | 面板可打开 USB 双盘包，裸 G-code 经 CLI 传输并自然打完。内置历史区仅验证切片包写入和完整回读。 | 核对面板是否列出 USB 裸文件、内置区能否读写裸文件及支持哪些开打格式。[存储限制](versions/0.2.x-print-jobs.md#x2d-待补验项目) |

0.2.x 的 [Studio、同单多耗材和存储三组补验](versions/0.2.x-print-jobs.md#x2d-待补验项目)仍待验收。回环能复现文件通道的关闭过程和暂停被拒后的处理，无法确定现场握手中断的原因或裸文件暂停限制的适用条件。空闲加热时舱温目标归零来自 [0.1.5 的独立观测](versions/0.1.x-printer-routes.md#v015-thermal)，继续由 [#9](https://github.com/fengb3/Faber/issues/9) 跟踪。

## 开发与测试环境

- **相机回环测试。** 0.2.0 在 WSL 首次执行时，模拟 MQTT 和相机的两个测试根证书同名，OpenSSL 选错签发者。给测试根分配独立名称后，Linux x64 Release 完整复跑通过。Windows 上 `BambuRtspTests` 的 `early-overflow` 在 Release 和 Debug 全套并发执行时各有一次超过 12 秒。保留原超时限制，单独复跑该组 17 项通过，当时完整 Release 和串行 Debug 各 921 项也通过。后续新增同名重打和跳件用例的[两轮串行测试](versions/0.2.x-print-jobs.md#本机自动验证)分别通过 922、925 项。并发超时原因仍待核对。

- **PowerShell 实况管道。** Windows 上使用 PowerShell 7.7.0 和测试插件时，接收方提前退出可能触发 `NativeCommandFailed`，即使发送方已成功。改用 `cmd /d /c` 或直接连接进程已通过复测。后续按终端版本对照两端退出码。[管道实测](versions/0.1.x-printer-routes.md#自动化与原生包回归)

- **监看测试偶发超时。** 0.1.5 整套测试中，[`BambuWatchTests.Initial_timeout_ignores_irrelevant_reports`](../tests/Faber.Tests/BambuWatchTests.cs) 曾两次在等待回环请求时超时，单项和整套复跑通过。[PR #8](https://github.com/fengb3/Faber/pull/8) 保留了验证结果。后续记录连接、订阅和首次请求的时序，单独排查测试偶发失败。

## 维护方式

新增条目时写清发现版本、环境、实际现象和复核方法，附上脱敏证据或已有 Issue。修复或验证完成后，记录版本、提交或 PR 和复测结论。新功能想法放在[待排期清单](versions/unscheduled.md)，排期与验收标准见[项目路线图](../ROADMAP.md)和各系列计划。

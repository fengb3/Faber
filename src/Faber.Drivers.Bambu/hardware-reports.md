# 拓竹 LAN 硬件字段依据

[H2D 用户的 MQTT 诊断与读数核对](https://github.com/greghesp/ha-bambulab/issues/1238)包含同时观察到的两种喷嘴温度，以及对应的打印机原始字段。[原始诊断文件](https://github.com/user-attachments/files/19945247/config_entry-bambu_lab-01JS3XQ0SN4KQPHKG2NK8QCT3B.2.json)包含四个 AMS。仓库测试只保留两个 AMS 的部件字段，并将两个存在掩码裁剪到这两组。样本没有保留设备标识、用户信息或任务文件名。

| 字段 | 如何解释 |
|---|---|
| `device.nozzle.info[].id` 与 `device.nozzle.exist` | 核对实际存在的头部喷嘴。地址高半字节标为料架的喷嘴暂不映射到打印头。[DevNozzleSystem](https://github.com/bambulab/BambuStudio/blob/2273faba1db5df289d62bb06884547c632bb9768/src/slic3r/GUI/DeviceCore/DevNozzleSystem.cpp) |
| `device.extruder.info[].hnow` 与 `temp` | 前者标识该挤出机当前的喷嘴。后者的低 16 位为当前摄氏温度。整机摘要继续取独立的 `nozzle_temper`。[DevExtruderSystem](https://github.com/bambulab/BambuStudio/blob/2273faba1db5df289d62bb06884547c632bb9768/src/slic3r/GUI/DeviceCore/DevExtruderSystem.cpp) |
| `ams.ams_exist_bits` | 第 0 至 3 位对应常规 AMS 的 ID 0–3，第 4 至 11 位对应 AMS HT 的 ID 128–135。对应位清零时移除该单元和槽位。遇到无法对应的型号或置位时保留部分覆盖。[拓竹 Fleet Hub 技术文档 §4.1.4、§5.3](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf) |
| `ams.ams[].info`、`tray[].id`、`tray_exist_bits` | 十六进制 info 的第 8 至 11 位给出挤出机绑定。直连时可由挤出机追到喷嘴。槽位占用取存在位，材料取该槽位的 `tray_type`。驱动保留未知绑定和未知占用，不为换料器、未验证的单元类型猜测连接。[DevFilaSystem](https://github.com/bambulab/BambuStudio/blob/2273faba1db5df289d62bb06884547c632bb9768/src/slic3r/GUI/DeviceCore/DevFilaSystem.cpp) |

每次查询独立采集。完整报告替换基线，增量按 AMS、槽位、挤出机和喷嘴的设备 ID 合并。仅有增量或掩码与清单冲突时会报告部分覆盖。旧打印机只上报整机喷嘴温度时，读数仍在 `printer status` 返回，不创建虚拟喷嘴。

<a id="nozzle-specs"></a>

## 逐头规格与 X2D 打印预检

`toolheads` 的每个 `faber.nozzle` 实体附加 `bambu.nozzle` v1。按 [Studio 的逐头解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevNozzleSystem.cpp#L1078-L1104) 读取 `device.nozzle.info[]` 的编号、口径及类型。独立的 `print.nozzle_diameter` 和 `print.nozzle_type` 无法证明各个喷嘴的规格，不能填补逐头缺失。

- `reportedDiameterMm` 来自数值或字符串 `diameter`，`invalidDiameter` 表示上报了无法解析的值。`typeCode` 保留可识别格式的类型编码。[编码的第二位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevNozzleSystem.cpp#L791-L871) 对应流量档，后两位对应材质，可选口径后缀提供 `typeDiameterMm`。两种口径不同则 `conflict=true`。冲突或无效时有效口径 `diameterMm` 为空。
- `extruderId` 按当前唯一的 `hnow` 绑定给出。打印前还要核对 [挤出机 info 第 3 位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevExtruderSystem.cpp#L403-L449) 的在位证据。清单 `complete` 不保证所有字段已知。协议配置不能代替对实物的检查。
- 以所选盘 G-code 的实际用料编号，分别查 `filament_map`（逻辑挤出机，从 1 开始）及 `filament_nozzle_map`（喷嘴组，从 0 开始）。[Studio 的切片包读取](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/libslic3r/Format/bbs_3mf.cpp#L4939-L4949) 将 XML 的 `extruder_id` 减 1。用此逻辑索引查询口径、流量和 `physical_extruder_map`。设备端按物理挤出机再找当前绑定的喷嘴。组编号不当作设备编号。切片包还须核对用料组、喷嘴记录和盘级规格。只比较实用头。
- `job send --print` 在存储前的 ValidateAsync 与启动前的 StartCommand 两次调用 Prepare。缺失、冲突或不一致时拒绝。仅存储不调用。旧版本不核对这些规格，系列联合验收中发现了开打后才出现配置告警的情况。修复用[合成数据](../../tests/Faber.Tests/NozzlePreflightTests.cs)和[回环 CLI](../../tests/Faber.Tests/X2DSubmissionTests.cs)验证，不代表已完成真机打印。

挤出机首次报告绑定、切换或失去绑定时，先清除变更涉及的喷嘴旧规格，再合入同帧新规格。无效的挤出机列表会清除所有旧规格。即使 `hnow` 先重置、热端移除标志后到，重新绑定也不能恢复旧值。若同一帧明确报告另一挤出机接手并给出在位与新规格，则保留接手后的证据，不依赖记录顺序。缺少新证据时仍拒绝启动。

若所选盘包含 [`filament_maps`](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/libslic3r/Format/bbs_3mf.cpp#L9222-L9229)，按实际耗材 ID 核对对应的逻辑挤出机。Studio [只写入使用的喷嘴组](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/libslic3r/Format/bbs_3mf.cpp#L9318-L9326)，声明组和实际组必须一一对应。盘级流量按 [Studio 枚举](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/libslic3r/PrintConfig.hpp#L383-L390) 识别，`5` 代表 E3D High Flow，与普通 High Flow 分开核验。

## 0.1.2 离线机型表

机型 ID、型号别名、子系列、三字符前缀、数字风扇映射和舱体能力取自 Bambu Studio 提交 `58a36385bf78ae1583071c22d962dd5bc1c915c7`。明确的非 FDM 配置仅用于识别机型。风扇映射和舱体能力是配置依据，实际安装、运行模式与读数仍以设备报告为准。[上游机型目录](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers) · [GNU AGPL v3 上游许可](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/LICENSE)

常规构建使用 [已提交的生成表](BambuModels.g.cs)。更新时检出上游对应提交，从 Faber 仓库根目录运行以下命令。若选用不同提交，将目录和 `--revision` 同步更换，并核对新生成表的差异。

```powershell
python -B scripts/import_bambu_models.py "path/to/BambuStudio/resources/printers" --revision 58a36385bf78ae1583071c22d962dd5bc1c915c7 --output src/Faber.Drivers.Bambu/BambuModels.g.cs
```

## 0.1.2 风道与舱体

- 风扇来自 `device.airduct.parts`。部件类型取 `id` 的低 4 位，编号取紧接的 8 位。风扇档位取 `state` 的低 8 位，以百分比表示。仅投影风扇类型。报告的 0 为有效档位，缺失或无效档位为 `null`。设备编号保留在 `bambu.fan` 中。[Studio 风道协议解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevFan.cpp#L178-L231) · [Studio 风道类型与模式定义](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevFan.h)
- 模式的 `ctrl`、`off` 项分别右移 4 位得到部件编号，`off` 优先。风扇的 `manualControl` 和 `forcedOff` 描述当前模式，不覆盖设备上报的档位。X2D 强冷的 `subMode` 为 1 时，右侧风扇用于过滤，为 0 或 -1 时用于辅助。位置由机型配置确定并在模式切换后保留。X2D 编号 1 和 3 的用途来自已有 LAN 采样说明。[Studio 风扇控制显示逻辑](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Widgets/FanControl.cpp#L517-L543) · [X2D 机型配置](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers/N6.json) · [X2D 实机只读记录](../../docs/versions/0.1.x-printer-routes.md#x2d-实机只读记录)
- 舱体、舱温显示和舱温可编辑的静态能力来自随包机型表。顶层 `print` 的 `support_chamber`、`support_chamber_temp_display`、`support_chamber_temp_edit` 若明确报告布尔值，则采用该值。字段由 Studio 读取，LAN 实际出现情况待验。主动加热能力依据厂商对 X2D 的独立说明。其他机型保留未知。[Studio 舱体配置解析](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevConfig.cpp#L19-L48) · [Bambu Lab X2D 发布说明](https://blog.bambulab.com/xcellence-made-simple-bambu-lab-presents-the-x2d/)

## 0.1.2 温度、灯光、运动和设备报错

- 热床取 `device.bed_temp`，舱温取 `device.ctc.info.temp`，同一帧优先于 `bed_temper` / `bed_target_temper` 和 `chamber_temper` / `ctt`。喷嘴取唯一绑定的 `device.extruder.info[].temp`。压缩值的低、高 16 位分别为实测与目标温度，`0xffff` 在对应字段表示未知。目标 `0` 有效。`chamber` 与 `temperatures` 均可读取已上报的舱温。组合查询在同一舱体实体上保留一份温度与一份模式组件。[温度投影](BambuHardware.cs)
- 灯光来自 `lights_report[].node` 和 `mode`，以 `lights/<node>` 为 ID。`chamber_light` 的用途为 `chamber`，未知节点保留原 ID 和原模式。有效空灯表表示没有灯。缺表或坏行按报告完整性处理。[灯光投影](BambuLights.cs)
- 运动的归零状态取 `home_flag`。有效零值表示三轴均归零，其他值的第 0、1、2 位分别对应 X、Y、Z。缺少有效标记时，归零状态未知。位置仍为 `null`。12 月 11 日实机样本中的 `z_bias` 是偏移量。[运动投影](BambuMotion.cs)
- `print_error`、`mc_print_error_code` 独立保留原始整数，零为明确正常。`hms` 按 `attr` 和 `code` 识别活动项，并从两者解码模块、部件和级别。有效空表明确清空，畸形表不足以确认解除。每个来源保留各自的采集时间。在同一连接内确认解除时，记录 Faber 观察到解除的时间。0.1.2 未将设备时间映射到 `occurredAt` 或 `clearedAt`。[设备报错投影](BambuErrors.cs)

2026-12-11 的 X2D LAN 样本提供实际风扇编号、零档与模式控制清单。当日样本未见可用的 X、Y、Z 位置。2026-12-12 使用 0.1.2 测试包从 X2D 读到独立温区、不同风扇档位和两条持续上报的 HMS 记录。模式切换及告警解除仅有自动化验证。[实机只读记录](../../docs/versions/0.1.x-printer-routes.md#x2d-实机只读记录) · [自动化验证](../../docs/versions/0.1.x-printer-routes.md#012-自动化验证) · [X2D 只读验收](../../docs/versions/0.1.x-printer-routes.md#x2d-只读验收)

### HMS 记录与界面显示

0.1.2 保留设备上报的所有可解码 HMS 项。X2D 在纯局域网模式下的两份新完整报告中，仍包含两条机身面板未显示的记录。临时只读诊断发现两条记录各自的 `ts_unix` 和 `ts_boot` 均未变化。`ts_unix` 看起来是早于采样日的 14 位日历时间，未标注时区。采集时间不能用作故障发生时间，面板没有提示也不足以确认解除。

两条码均收录在 [Studio 的 X2D 中文词表](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/hms/hms_zh-cn_20P.json) 中，且 `intro` 为空。Studio 将这种条目标为内部项，词表加载成功后在 HMS 面板中隐藏。词表中查不到的码不会因此归为内部项。下列链接对应导入机型表所用的上游修订，机身固件的筛选规则尚未确认。[内部项判定](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevHMSQuery.cpp#L266-L294) · [HMS 面板过滤](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/HMSPanel.cpp#L18-L39)

### 同一设备的显示差异

- 本次实测用的是 Studio 2.9.1.70。该版本[按长码去重后显示角标](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/Monitor.cpp#L434-L451)，[详情跳过查询就绪且文案为空的条目](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/HMSPanel.cpp#L205-L258)。实机角标为 2，详情为空。角标可对照数量，无法验证具体码值。OrcaSlicer 2.5.3 的 HMS 页也没有可见明细。
- [Faber 的耗材槽](BambuHardware.cs)取 `tray_type` 作为基础材质。实机一槽为 `PLA`，同时上报了支撑料预设。Studio 会结合[预设与上报类型](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceCore/DevFilaSystem.cpp#L1702-L1719)，按[支撑标记](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/libslic3r/PrintConfig.cpp#L9009-L9052)显示 `Sup.PLA`。0.1.2 的 `material` 未区分支撑用途。
- [Studio 的舱灯图标](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/StatusPanel.cpp#L4716-L4723)区分关闭与开启，[常亮和闪烁](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceCore/DevLamp.h#L25-L26)都显示开启。设备页此次的灰色图标与 `chamber_light: off` 一致，不能据此核对工作灯。

## 0.1.3 X2D 相机与监看

2026-12-13，Windows x64 原生测试包 `f0f0eda` 和 `c0cec70`，一台 X2D。固件版本未在面板核对。以下是本次连接的结果，其他机型和固件需单独核实。

- 默认发现包含 `cameras`。单查识别出当前源 `cameras/default`，清单为 `partial`，无可核对的数字 ID。实测截图为 1920 × 1080，该尺寸来自 JPEG 文件，单查中的 `resolution` 仍为 `null`。
- 设备的 MQTT 和 RTSPS 端口出示相同叶证书，序列号匹配。RTSPS 仅出示叶证书，单用内置根无法构建完整链。驱动从本次已验证的 MQTT 连接复制中间证书到 `ExtraStore`，根信任仍限定为内置拓竹根，继续校验序列号。回环另测了错误根和错误序列号。
- 本机取流使用 TCP 322、TLS、RTSP Digest 和 H.264 交错传输。设备的 `Content-Base` 省略了 RTSPS 标准端口，驱动保持已登记主机和原 TLS 连接。旧式挑战未声明算法时省略响应中的算法字段，兼容[只解析带引号参数的 live555 实现](https://github.com/rgaufman/live555/blob/master/liveMedia/RTSPServer.cpp#L1003-L1055)。保活和 RTCP 接收报告参考[公开客户端实现](https://github.com/ClusterM/open-bamboo-networking/blob/master/stubs/rtsp_client.cpp#L1-L22)，未在真机上单独禁用保活做对比。
- 操作者用机身面板打开舱灯后，`c0cec70` 读到 `lights/chamber_light` 从 `off` 变为 `on`，截图和实况都变亮了。面板核对使用 `watch` 的 `nozzle-0`、`nozzle-1` 和 `bed` 温度。两个喷嘴均为 18 °C 时，热床为 17 °C。
- 实况关闭、编号冲突和切换镜头由回环模拟。真机出现过一次媒体连接中断和一次状态连接中断，重试及并行复测成功。打印过程中真机持续上报两条 HMS。解除、重复与再次出现用模拟报告核对。详见[版本验收记录](../../docs/versions/0.1.x-printer-routes.md#v013)。

## 0.1.4 X2D 原始取流

2026-12-13，Windows x64 原生包 `ae21228`，一台 X2D。操作者在机身打开舱灯，`inspect` 前后读到 `off` 和 `on`，外接 ffplay 的画面同步变亮。同一 `cameras/default` 的两幅 1920 × 1080 图像平均亮度值（YAVG）从 21.684 升至 108.275。操作者核对了 `watch` 和面板读数，确认原始取流功能通过验收。[版本验收记录](../../docs/versions/0.1.x-printer-routes.md#v014)

从启动外接播放器起约 18.8 秒，实况中断，Faber 返回 1，ffplay 返回 0。本次未确定原因，无法确认与早先诊断中的解密失败有关。间歇断流和长时间运行稳定性仍需跟踪。

同日早先使用 Windows x64 原生包 `b8321ba` 复测。`inspect` 显示 `cameras/default` 为当前可用镜头，`snapshot` 和 `live` 均可用。舱灯开启时，调用方用 ffprobe 和 FFmpeg 确认单帧为 1920 × 1080，平均亮度值（YAVG）为 108.668。实况与 `watch` 并行时，两种退出顺序均已复测。

早先的 `d254257` 实测中，单独取流也出现过相机连接中断。一次外接 ffplay 的实况约 113 秒后中断，Faber 返回 1，诊断已脱敏。另用临时诊断构建分别测试 TLS 1.3 和 TLS 1.2，两次读取媒体分别在约 22 秒和 38 秒时遇到 Windows 解密失败（`0x80090330`）。这两次诊断无法确定其他断连的原因。驱动不会自动降级或重连，长时间运行稳定性尚待验证。

## 0.1.5 X2D 控制请求

[控制编码](BambuControlCommands.cs)依据与机型表相同修订的 Bambu Studio 源码和 [X2D 的 N6 配置](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers/N6.json)。下表记录客户端行为和 Faber 的限制。本次只在一台 X2D 上验证了设置请求，其他授权配置和点动回执尚未验证。

[拓竹安全白皮书 §2.3.4](https://cdn1.bambulab.com/trust-center/file/bambulab-security-whitepaper-en.pdf#page=14)说明，启用授权控制时，打印机校验关键命令的签名。Faber 通过局域网 MQTT 直连，未使用 Studio 网络插件签名。即使能读取状态，固件仍可能拒绝控制。

Studio 用[字符串或整数序号](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevCtrlToken.cpp#L48-L72)关联回执。Faber 同时核对设备、命令组、命令及子命令。成功判定参考[社区记录的 `result` 和 `reason` 字段](https://github.com/Doridian/OpenBambuAPI/blob/main/mqtt.md#overview)，遇到错误码冲突或只收到请求回显时保留未知结果。

### 2026-12-13 X2D 实机回执

Windows x64 原生包 `92ac5b0` 经 LAN 发送设置，每次调用结束后另开 CLI 连接查询同一部件。对照[实机记录](../../docs/versions/0.1.x-printer-routes.md#v015-hardware)和如下协议差异，修正了直接回执判定、读回等待和归零标记解析。

- `ledctrl` 收到 `result=success` 和空 `reason`。`set_bed_temp`、`set_nozzle_temp`、`set_airduct`、`set_ctt` 还收到 `errno=0`。收到成功回执时，紧随其后的完整报告仍可能是旧值。
- `set_fan` 在设置与关闭时均无 `result`，实机返回数值 `errno=0`、空字符串 `reason`、`is_from_mqtt=true` 和对应的 `fan_index`、`speed`。首版将它判成 `unknown`。修复后仅在命令和序列号关联、以上字段匹配且无其他结果或错误字段时接受这种回执。其他命令不套用该规则。风扇百分比可能先高于或低于请求值，`matches` 只代表一次采样。
- 本机 `print.home_flag` 为 `-1066969697`，32 位位模式为 `0xC067559F`。旧代码只读无符号整数，丢失了这项数据。Studio [按有符号整数读取](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3330)，[分别判断低三位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevAxis.h#L16-L34)。Faber 兼容两种表示，沿用原有 `-1` 视为未知的限制。归零标记无法提供坐标或剩余行程。

### X2D 命令与取值依据

设备明确上报[热床与喷嘴温度范围](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3099-L3115)或[舱温范围](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevConfig.cpp#L38-L47)时，Faber 取设备范围与下表限制的交集。增量报告可以单独更新范围。无法解析或交集为空时，锁定对应温区。若挤出机上报的 [`info` 第 3 位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevExtruderSystem.cpp#L453-L456)为零或该字段无效，驱动拒绝修改对应喷嘴温度。[Studio 安装检查](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/StatusPanel.cpp#L5794-L5801)。

| 操作 | 发送依据 |
|---|---|
| 热床、双喷嘴 | 热床 0–120 °C。[十六进制 `fun`](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevUtil.cpp#L9-L18) 的[第 39 位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L4883)为 1 时用 `set_bed_temp`，否则将整数目标格式化为一条固定的 `M140`。喷嘴 0–300 °C，按当前喷嘴绑定的[挤出机编号 0 或 1](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevDefs.h#L161-L163)发送 `set_nozzle_temp`，不将[料架地址](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevNozzleSystem.cpp#L311-L319)当作挤出机编号。[温度命令](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L1623-L1682) |
| 舱温 | [`set_ctt`](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevChamberCtrl.cpp#L7-L16) 使用 `ctt_val`。Studio 会[提示切换加热](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/StatusPanel.cpp#L5854-L5878)，并在[处理回执](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceManager.cpp#L3251-L3262)时提示低于 40 °C 的目标可能归零。Faber 要求先切到加热模式，再设置 40–65 °C 或 0。 |
| 风扇、模式 | [`set_fan` 和 `set_airduct`](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevFan.cpp#L81-L126) 分别指定一个风扇编号和一个模式。左右风扇的 `fan_index` 按 [N6 配置](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers/N6.json#L64-L81)取 2 和 10，按[每档 10%](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Widgets/FanControl.cpp#L456-L469)发送。强冷和加热的 `modeId` 为 0 和 1，[默认 `submode` 为 −1](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/Widgets/FanControl.hpp#L300)。 |
| 舱灯 | [`system.ledctrl`](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevLampCtrl.cpp#L39-L64) 每次只发往所选且已上报的 `chamber_light` 或 `chamber_light2`，使用 [Studio 默认时序](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevLamp.h#L35-L36)。 |
| 点动 | 仅对 `IDLE` 或 `FINISH`、所选轴已归零且 [`fun` 第 38 位](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevAxis.cpp#L9-L17)为 1 的设备启用。X2D 是 CoreXY，[一条 `xyz_ctrl`](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/DeviceCore/DevAxisCtrl.cpp#L26-L44) 指定轴和方向，模式 0、1 对应 [1、10 mm](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/src/slic3r/GUI/StatusPanel.cpp#L5608-L5701)。Faber 不自动归零或改发点动 G-code。 |

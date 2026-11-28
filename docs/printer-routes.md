# Faber printer 命令路由评审稿

2026 年 11 月 28 日 · 79 条候选命令 · 首个品牌适配器为拓竹

`faber printer <操作> --printerName <名称>`。设备名称始终通过命名选项传入。命令表定义 Faber 希望提供的行为。「拓竹入口」记录已有的官方依据。本文是产品设计，实际适配状态需按机型、固件、附件和连接方式验证。

## 怎么读这张表

- **设备范围**　单机命令必须传 `--printerName bench`。发现和列举设备可以省略名称。`status` 和 `watch` 允许用 `--all` 代替单机名，二者互斥。写操作一次指向一台机器。
- **参数**　方括号表示可选。表中列出每条命令的专用参数，右列给出包含设备参数的完整示例。使用 SuperCli 的显式全局选项保留大小写 `--printerName`。查询结果可加 `--output json` 供脚本读取。文件、槽位、工具和对象 ID 使用对应列表的返回值，`bench` 是设备别名示例。不同示例展示不同机型的能力。
- **拓竹入口**　**本地** 指 Faber 自己执行。**Hub** 指官方 Fleet Hub 有对应程序接口，需要兼容硬件与授权。**监控** 指官方确认第三方可以获取的基本遥测。**设备** 指厂商定义了该上报数据，可读字段依连接而异。**界面** 指 Studio 或 Handy 有对应操作，CLI 直连仍待按接入方式验证。**机身** 指手册给出了触屏或现场操作入口。同一行有多个入口时，分别适用。
- **执行结果**　`capabilities` 应给出「可直接执行」「需要官方客户端」「需要到机身」「这台设备不支持」「尚未验证」以及原因。需要用户操作时，命令明确返回待操作状态。请求被设备接受后，`status` 或 `watch` 再反映设备实际上报的变化。
- **连接方式**　普通云连接适合状态监控。直播、绑定、开印和升级有独立授权条件。Bambu Connect 支持把切片文件交给官方客户端发起打印。Fleet Hub 连接需要相应硬件和授权，国内还有面向合作方的本地 HTTP 服务及 SDK。家庭用户接入一台打印机不应以拥有 Fleet Hub 为前提。[拓竹云接入说明](https://forum.bambulab.com/t/a-postmortem-on-this-weeks-cloud-traffic-anomaly/262567) · [Bambu Connect 说明](https://blog.bambulab.com/updates-and-third-party-integration-with-bambu-connect/) · [拓竹第三方集成项目](https://bambulab.cn/zh-cn/trust-center/collaboration) · [Fleet Hub 开发者中心](https://bambulab.cn/zh-cn/fleet-hub/developer)

| 顺序 | 命令组 | 条数 |
|---|---|---:|
| 1 | 设备登记与连接 | 12 |
| 2 | 状态与告警 | 5 |
| 3 | 当前打印与清盘 | 8 |
| 4 | 温控与运动 | 12 |
| 5 | 供料系统与烘干 | 11 |
| 6 | 摄像头与设备存储 | 13 |
| 7 | 校准、设备设置与固件 | 13 |
| 8 | 拓竹专有操作与现场维护 | 5 |

## 1 设备登记与连接

`--printerName` 是 Faber 本机保存的唯一别名。绑定、解绑是设备侧操作。`add` 和 `remove` 只改变本机登记。`--via` 拟支持 `lan`、`cloud` 和 `fleet-hub`，其中 `lan` 指按机型与授权模式接入局域网。交互录入或从凭据存储读取连接凭据。

Fleet Hub 对发现、绑定、解绑和设备改名分别提供接口。云账号绑定可在 Handy 完成。[Fleet Hub API 第 3 章](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf#page=5) · [Handy 版本说明](https://bambulab.cn/zh-cn/app-release-note)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `discover` · `[--driver 驱动] [--via 方式] [--host 地址]` | **设备／Hub**　发现可访问的设备，显示机型和设备 ID。Hub 模式通过已授权的 Hub 发现。 | `faber printer discover --driver bambu --via lan` |
| `add` · `--driver 驱动 --via 方式 [--host 地址] [--device-id ID]` | **本地**　用指定别名登记设备。LAN 需设备地址或发现结果。云连接需设备 ID。Fleet Hub 需 Hub 地址及设备 ID。 | `faber printer add --printerName bench --driver bambu --via lan --host 192.168.1.40` |
| `list` · `[--driver 驱动]` | **本地**　列出已登记设备的别名、机型与连接方式。设备断线时仍保留登记。 | `faber printer list` |
| `info` | **本地／设备**　查看身份资料、实际设备名、型号、连接方式、上次联系时间和已识别附件。 | `faber printer info --printerName bench` |
| `connection test` | **设备**　检查当前连接是否能认证、能否读取状态，指出失败环节。 | `faber printer connection test --printerName bench` |
| `connection set` · `--via 方式 [--host 地址] [--device-id ID]` | **本地**　更新已有设备的接入方式或地址，保留原来的设备身份和任务关联。各模式所需参数与 add 相同。 | `faber printer connection set --printerName bench --via lan --host 192.168.1.41` |
| `rename` · `--new-name 新别名` | **本地**　修改 Faber 的设备别名。任务和耗材记录继续关联同一台设备。 | `faber printer rename --printerName bench --new-name workshop` |
| `device-name set` · `--value 设备名` | **Hub**　修改拓竹设备显示名称。Faber 别名保持独立。 | `faber printer device-name set --printerName bench --value "工作台一号"` |
| `bind` · `--to 绑定目标` | **Hub／界面**　向已登记连接发起绑定。fleet-hub 对应 Hub 接管，cloud 对应拓竹账号绑定流程。机型要求现场确认时显示所需操作。 | `faber printer bind --printerName bench --to fleet-hub` |
| `unbind` · `--from 当前绑定目标` | **Hub／界面**　解除指定的 Hub 或云账号绑定。相关远程服务和调度会受影响。 | `faber printer unbind --printerName bench --from fleet-hub` |
| `remove` | **本地**　移除本机登记，保留任务历史。要解除厂商绑定，另用 unbind。 | `faber printer remove --printerName bench` |
| `capabilities` · `[--operation 操作名]` | **本地／设备**　结合型号、固件、配件、连接方式列出能力以及执行入口。操作名使用表中路由，空格换为点。 | `faber printer capabilities --printerName bench --operation camera.live` |

## 2 状态与告警

`status --all` 把正在打印、空闲、离线和等待清盘的机器列在同一张表里。单机状态包括任务阶段、层数、进度、预计剩余时间和最后更新时间。数据过期时显示时间，设备未上报的数值显示为未知。

在支持本地状态上报的机型和固件上，打印机可以保持云连接，Faber 使用内网 IP 和访问码读取进度与温度，Handy 继续可用。机身的「仅局域网」开关控制打印机是否连接云端。Faber 的状态来源按本次实际使用的连接显示。云端监控另受合理用量限制。[本地状态读取与云绑定并用](https://github.com/greghesp/ha-bambulab/blob/main/docs/setup.mdx#bambu-lab-cloud-setup) · [拓竹云端接入说明](https://forum.bambulab.com/t/a-postmortem-on-this-weeks-cloud-traffic-anomaly/262567)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `status` · `单机或 --all` | **监控／Hub**　读取状态，显示采集时间和来源（内网直连、拓竹云或 Fleet Hub）。--all 按设备汇总。 | `faber printer status --printerName bench` |
| `watch` · `单机或 --all [--interval 秒]` | **监控／Hub**　持续显示状态变化，示例每 10 秒刷新显示。底层复用订阅或缓存，避免为每次刷新重新连接。 | `faber printer watch --all --interval 10` |
| `alerts list` | **设备／Hub**　查看当前打印错误与健康管理系统 HMS 告警，返回代码和可用处理动作。 | `faber printer alerts list --printerName bench` |
| `alerts explain` · `--code 告警码` | **设备／Hub**　查看该 HMS 或错误码的官方含义与处理建议。 | `faber printer alerts explain --printerName bench --code 0300120000020001` |
| `alerts respond` · `--code 告警码 --action 动作` | **界面**　回应设备当前提示，如确认、重试、继续或停止。动作以该条告警实际列出的选项为准。示例变量指代接受 acknowledge 的当前告警。 | `faber printer alerts respond --printerName bench --code $alertCode --action acknowledge` |

## 3 当前打印与清盘

`printer` 操作此刻在机器上运行的任务，即使它由 Handy 或机身启动。提交新任务、重打历史任务和队列排序属于[后续规划](../ROADMAP.md)中的 `job` 和 `queue`。

开印权限独立于状态和直播能力。Studio 对云连接的设备能在特定条件下回退到内网开印。Faber 的无人值守队列应按自身接入方式验证开印能力。经 Bambu Connect 交给用户发送时，任务先标为「等待用户发送」，取得设备接受任务的回报后再标为「已下发」。[Studio 发送逻辑](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/Jobs/PrintJob.cpp) · [拓竹授权说明](https://blog.bambulab.com/firmware-update-introducing-new-authorization-control-system-2/)

官方设备页包含任务、跳过对象和速度控制。Hub 接口区分暂停、继续、停止和取件确认。Handy 有多盘打印与打印历史等入口。[H2D 用户手册设备页](https://csm.bblcdn.com/hub/4668d0ca43994ff3bff4b37f1a65c2e7.pdf#page=48) · [Fleet Hub 打印控制](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf#page=17) · [Handy 版本说明](https://bambulab.cn/zh-cn/app-release-note)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `start` · `--file-id 文件ID [--plate 盘号] [--options 参数文件]` | **界面**　从打印机存储中选择已切片文件开印。文件 ID 来自 storage list。可选参数文件保存本次料槽映射、调平、流量校准、喷嘴偏移和延时摄影选项，按机型校验。 | `faber printer start --printerName bench --file-id model-12 --plate 1` |
| `pause` | **Hub／界面**　暂停当前正在打印的任务。 | `faber printer pause --printerName bench` |
| `resume` | **Hub／界面**　继续当前已暂停且可恢复的任务。 | `faber printer resume --printerName bench` |
| `stop` | **Hub／界面**　终止这台机器的当前任务，并保留终止结果。 | `faber printer stop --printerName bench` |
| `objects` | **界面**　列出当前盘可以单独跳过的对象及其 ID。 | `faber printer objects --printerName bench` |
| `skip-object` · `--object-id 对象ID` | **界面**　跳过本盘选定的失败件，其余对象继续打印。需切片文件和机型支持。 | `faber printer skip-object --printerName bench --object-id 3` |
| `speed set` · `--mode 速度档` | **界面**　切换 silent、standard、sport 或 ludicrous 等机型支持的速度档。当前档位在 status 中查看。 | `faber printer speed set --printerName bench --mode silent` |
| `bed confirm-clear` | **Hub／界面**　操作者取走成品并确认盘面清空后，向设备报告已清盘。Hub 对应 bed_clean，供队列判断是否可继续。 | `faber printer bed confirm-clear --printerName bench` |

## 4 温控与运动

可用的加热器、风扇、灯和工具头标识由各自的列表或 `capabilities` 返回。`nozzle-left`、`chamber` 等名字只在设备有对应部件时出现。温度用摄氏度、行程用毫米、风量用百分比。

H2D 的 Studio 设备页分别显示目标温度与当前温度，支持空闲时手动移动和挤出。Handy 设备页还列出风扇、灯光与速度操作。[H2D 手册第 4、5 章](https://csm.bblcdn.com/hub/4668d0ca43994ff3bff4b37f1a65c2e7.pdf#page=42) · [Studio 设备控制源码](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceManager.hpp)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `temperature list` | **设备／Hub**　列出设备上报的喷嘴、热床和腔体温度，以及可获得的目标温度。 | `faber printer temperature list --printerName bench` |
| `temperature set` · `--heater 部件 --celsius 温度` | **界面**　设定加热器目标温度。只有具备主动腔温控制的机器才能设置腔温。 | `faber printer temperature set --printerName bench --heater bed --celsius 55` |
| `fan list` | **设备／Hub**　查询部件冷却、辅助、机箱等实际风扇及上报转速或档位。 | `faber printer fan list --printerName bench` |
| `fan set` · `--fan 风扇 --percent 百分比` | **界面**　调整所选风扇，按设备支持的精度换算。 | `faber printer fan set --printerName bench --fan part --percent 60` |
| `light list` | **设备／界面**　列出灯的标识、用途及可获取的开关状态。 | `faber printer light list --printerName bench` |
| `light set` · `--light 灯 --state 状态` | **界面**　开关机箱照明，state 取 on 或 off。可用灯和可读状态由 capabilities 或 settings list 列出。 | `faber printer light set --printerName bench --light chamber --state on` |
| `motion home` · `[--axis 轴或轴组]` | **界面**　让支持的轴归零。默认按机器的完整归零流程执行。 | `faber printer motion home --printerName bench --axis all` |
| `motion move` · `--axis 轴 --mm 相对位移` | **界面**　空闲时按给定方向相对点动。正负值表示方向，设备能力限定步长。 | `faber printer motion move --printerName bench --axis x --mm 10` |
| `toolhead list` | **设备／界面**　查看工具头、挤出机、喷嘴类型和口径，以及机型可报告的在位状态。 | `faber printer toolhead list --printerName bench` |
| `toolhead extrude` · `--tool 工具 --mm 长度` | **界面**　手动向前挤出指定长度。按机型检查温度、装料和允许的步长。 | `faber printer toolhead extrude --printerName bench --tool left --mm 10` |
| `toolhead retract` · `--tool 工具 --mm 长度` | **界面**　手动回抽指定长度。装卸整根耗材使用 feeder load 或 unload。 | `faber printer toolhead retract --printerName bench --tool left --mm 10` |
| `toolhead configure` · `--tool 工具 [--diameter-mm 口径] [--type 类型]` | **界面／机身**　把已装喷嘴的实际口径或类型登记到机器，至少提供一项。仅手动可编辑的喷嘴支持。 | `faber printer toolhead configure --printerName bench --tool left --diameter-mm 0.4` |

## 5 供料系统与烘干

`feeder` 面向物理供料系统。库存建档、采购和消耗统计属于 `spool`。`--unit A` 指一个供料单元，`--slot A2` 指唯一槽位。外置料架采用列表返回的标识，如 `external` 或 `external-right`。下面的槽位、烘干模式及可写字段均由设备能力决定。

Studio 的设备页支持 AMS、外置料架、进退料与 RFID 设置。Hub 可以写部分槽位资料。手册列明带 RFID 的 AMS 料卷不可经该接口改写。不同 AMS 的湿度可能是等级或百分比。[H2D 设备页](https://csm.bblcdn.com/hub/4668d0ca43994ff3bff4b37f1a65c2e7.pdf#page=48) · [Fleet Hub 料槽接口](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf#page=18) · [Studio 2.9.1](https://github.com/bambulab/BambuStudio/releases/tag/v02.09.01.70) · [AMS 2 Pro 说明书](https://csm.bblcdn.com/hub/default/5802624bcf8644fe809a6541818d884f.pdf)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `feeder list` | **设备／Hub**　列出 AMS、AMS Lite、支持烘干的 AMS 和外置供料位，记录可报告的温湿度及其单位。 | `faber printer feeder list --printerName bench` |
| `feeder slots` · `[--unit 单元]` | **设备／Hub**　列出各槽材料、颜色、标签、余量及当前供料状态。缺失的克数显示未知。余量估计注明来源。 | `faber printer feeder slots --printerName bench --unit A` |
| `feeder slot set` · `--slot 槽位 [--material-id 材料ID] [--color 色值] [--total-g 克数 --remaining-g 克数]` | **Hub／界面**　编辑指定槽的耗材资料，至少提供一种修改。Hub 的 AMS 资料写入限未带 RFID 的料卷。Studio 还支持在兼容设备上成对设置总克数和剩余克数。[Studio 料槽控制](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceCore/DevFilaSystemCtrl.cpp) | `faber printer feeder slot set --printerName bench --slot A2 --material-id GFA00 --color '#111111'` |
| `feeder load` · `--slot 槽位或槽位列表 [--tool 工具]` | **界面**　从指定料位进料，在多挤出机机型上指定进料目标。有联动装料能力的设备可接受以逗号分隔的多槽位。 | `faber printer feeder load --printerName bench --slot A2 --tool left` |
| `feeder unload` · `--slot 槽位 [--tool 工具]` | **界面**　将当前已装入指定路径的耗材退出。命令核对实际出料路径。 | `faber printer feeder unload --printerName bench --slot A2 --tool left` |
| `feeder backup show` | **界面**　查看自动续料是否启用，以及哪些料槽可以互相接替。 | `faber printer feeder backup show --printerName bench` |
| `feeder backup set` · `--state 状态 [--group 槽位列表]` | **界面**　开关自动续料。可编辑分组的机型可以显式指定组成员。不支持手动分组的机型只接受开关。 | `faber printer feeder backup set --printerName bench --state on --group A1,A3` |
| `feeder dry status` · `--unit 单元` | **设备／界面**　查询烘干阶段、目标温度、剩余时间及可报告的温湿度和不可启动原因。 | `faber printer feeder dry status --printerName bench --unit A` |
| `feeder dry start` · `--unit 单元 --preset 预设 [--minutes 分钟] [--celsius 温度]` | **界面**　按该设备公布的材料预设启动烘干。温度、时长是否可调，以及边打边烘能力取决于机型、供电与固件。 | `faber printer feeder dry start --printerName bench --unit A --preset pla` |
| `feeder dry stop` · `--unit 单元` | **界面**　停止所选单元正在运行的烘干任务。 | `faber printer feeder dry stop --printerName bench --unit A` |
| `bambu ams rfid-read` · `--slot 槽位 或 --unit 单元` | **界面**　触发指定槽重新读取 RFID。整单元重读需固件支持。只想看现有资料时用 feeder slots。 | `faber printer bambu ams rfid-read --printerName bench --slot A2` |

## 6 摄像头与设备存储

`camera snapshot` 获取单张图片，`camera live` 打开实时画面。`timelapse` 指一次打印的延时视频，`recording` 指监控录像。三种媒体在拓竹端有不同的开启位置、存储和访问条件。

在 X1C、P2S、H2D、H2S 等适用机型上，可单独开启「局域网模式实况（LAN Only Liveview）」，保持「仅局域网」关闭，让 Faber 通过内网看直播，同时保留 Handy 远程查看。P1S 的摄像头规格为 0.5 帧/秒，Dashboard 可直接标注约每两秒一帧。[本地摄像头接入条件](https://github.com/greghesp/ha-bambulab/blob/main/docs/setup.mdx#printer-requirements) · [P1S 官方规格](https://store.bblcdn.com/s7/default/9e9c1948dd61491199a52c3f1497b9c7/bambu-lab-P1S-tech-specs.pdf)

Fleet Hub 的公开接口提供定期上传的 JPEG 快照。Studio 区分模型、录像、延时文件，部分模型下载和存储选项有独立能力标志。仅部分机型或入口开放某一文件操作。[Fleet Hub 相机快照](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf#page=17) · [Studio 媒体文件面板](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/MediaFilePanel.cpp) · [Studio 设备控制](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceManager.hpp) · [H2C 手册第 7 章](https://csm.bblcdn.com/hub/eff78da43720461787dc8bbe5fa0372d.pdf)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `camera list` | **设备／界面**　列出可用镜头、分辨率和该连接提供的快照或直播能力。 | `faber printer camera list --printerName bench` |
| `camera snapshot` · `--save 文件 [--camera 镜头]` | **Hub／界面**　将最新可用快照保存到本地并返回拍摄或上报时间。支持选择镜头时可传 --camera。 | `faber printer camera snapshot --printerName bench --save bench.jpg` |
| `camera live` · `[--camera 镜头]` | **内网直连／界面**　优先打开本地直播。需要单独开启局域网实况时指出对应开关。 | `faber printer camera live --printerName bench --camera chamber` |
| `camera recording set` · `--state 状态 [--camera 镜头] [--resolution 分辨率]` | **界面**　开启或停止所选摄像头的监控录像。分辨率和独立镜头录像按机型开放。 | `faber printer camera recording set --printerName bench --state on --camera chamber` |
| `camera timelapse set` · `--state 状态` | **界面**　在支持的设备上下发相机延时录制开关。本次任务的拍摄选项仍可在开印时指定。 | `faber printer camera timelapse set --printerName bench --state on` |
| `timelapse list` · `[--limit 数量]` | **界面**　列出已生成的延时视频及其文件 ID。开印时是否拍延时属于本次打印选项。传统或平滑模式属于切片配置。 | `faber printer timelapse list --printerName bench --limit 10` |
| `timelapse download` · `--file-id 文件ID --save 路径` | **界面**　将已生成的延时视频保存到本地。 | `faber printer timelapse download --printerName bench --file-id video-08 --save bracket.mp4` |
| `timelapse space` · `[--media 介质]` | **界面**　查询指定存储是否有足够空间保存当前任务的延时摄影，按支持的机型提供。 | `faber printer timelapse space --printerName bench --media usb` |
| `storage info` · `[--file-id 文件ID]` | **设备／界面**　查看 SD、USB 或内置存储是否存在、状态及可报告的剩余容量。传入文件 ID 时显示该文件的大小、时间和可用的模型、盘号、缩略图信息。 | `faber printer storage info --printerName bench` |
| `storage list` · `[--media 介质] [--kind 分类]` | **界面**　浏览设备实际开放的分类，如 model、timelapse、recording。返回文件 ID。Fleet Hub 模型缓存属于 Hub 本身。 | `faber printer storage list --printerName bench --media usb --kind model` |
| `storage upload` · `--file 本地文件 [--media 介质]` | **界面**　把已切片的文件发送到设备存储，留待稍后选择开印。 | `faber printer storage upload --printerName bench --file bracket.gcode.3mf --media usb` |
| `storage download` · `--file-id 文件ID --save 路径` | **界面**　下载机器允许导出的文件。能列出模型，不一定能下载该模型。 | `faber printer storage download --printerName bench --file-id model-12 --save bracket.gcode.3mf` |
| `storage delete` · `--file-id 文件ID` | **界面**　删除指定设备文件，内置示例或只读项按设备实际权限处理。 | `faber printer storage delete --printerName bench --file-id video-08` |

## 7 校准、设备设置与固件

设置和校准项目随型号变化。`settings list` 应返回键、当前值、类型、允许值和执行入口。`calibration list` 应返回项目、所需配件及可通过当前连接执行的方式。允许值从这台设备的列表获取。

H2C 手册列出调平、振动补偿、降噪、喷嘴偏移等项目，并说明 Studio 和 Handy 提供其中一部分。Studio 还有流量校准及打印检测配置。Hub 支持读取固件状态、上传对应固件并对空闲设备触发升级。[H2C 手册第 6、7 章](https://csm.bblcdn.com/hub/eff78da43720461787dc8bbe5fa0372d.pdf#page=94) · [Studio 打印检测选项](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceCore/DevPrintOptions.h) · [Fleet Hub 固件接口](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf#page=26) · [拓竹固件下载与离线更新](https://bambulab.cn/zh-cn/support/firmware-download/faq)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `calibration list` | **界面／机身**　列出可用项目，如调平、振动补偿、主动降噪、喷嘴偏移、流量动态校准，以及 H2C 的相机校准和运动精度校准。 | `faber printer calibration list --printerName bench` |
| `calibration run` · `--type 项目 [--tool 工具] [--slot 槽位]` | **界面／机身**　请求单独运行一个校准项目。仅提供机身入口的项目返回现场步骤。开印前的校准选项随打印任务提交。 | `faber printer calibration run --printerName bench --type bed-leveling` |
| `calibration status` | **设备／界面**　查询当前校准项目、阶段、可用的结果 ID 或设备等待用户完成的步骤，按机型返回。 | `faber printer calibration status --printerName bench` |
| `calibration profiles list` · `[--type 项目] [--tool 工具]` | **界面**　列出该工具可用的流量动态校准记录与 K 值。 | `faber printer calibration profiles list --printerName bench --type flow-dynamics --tool left` |
| `calibration profiles select` · `--id 记录ID [--slot 槽位]` | **界面**　选择已有的流量动态校准记录，关联到指定耗材槽位。 | `faber printer calibration profiles select --printerName bench --id k-03 --slot A2` |
| `calibration profiles save` · `--result-id 结果ID --label 名称` | **界面**　将本次校准结果保存为设备可复用的记录。 | `faber printer calibration profiles save --printerName bench --result-id result-03 --label black-pla` |
| `calibration profiles delete` · `--id 记录ID` | **界面**　删除指定的设备校准记录。 | `faber printer calibration profiles delete --printerName bench --id k-03` |
| `settings list` · `[--group 类别]` | **界面／机身**　列出支持的设置。可涵盖首层、炒面、裹头、空打、板型与异物检测，AMS 自动识别，自动恢复、净化、提示音或低功率模式。 | `faber printer settings list --printerName bench --group detection` |
| `settings get` · `--key 设置键` | **界面／机身**　读取一个具体设置的值、灵敏度选项和来源。 | `faber printer settings get --printerName bench --key detection.spaghetti` |
| `settings set` · `--key 设置键 --value 值` | **界面／机身**　修改单一设备设置。布尔型用 on 或 off。带灵敏度或枚举的设置使用该键列出的取值。 | `faber printer settings set --printerName bench --key detection.spaghetti --value on` |
| `firmware status` | **设备／Hub**　查看打印机及可识别附件的当前版本、升级进度或上次升级结果。 | `faber printer firmware status --printerName bench` |
| `firmware check` | **界面**　检查适配当前机型的官方版本或已配置升级源，区分可用版本与当前版本。 | `faber printer firmware check --printerName bench` |
| `firmware update` · `[--package 本地官方固件文件]` | **Hub／界面／机身**　通过支持的方式安装适配固件。示例中的 PowerShell 变量指向真实固件文件。Hub 路径包含上传包和向空闲设备下发升级。机身离线更新使用官方指定介质。 | `faber printer firmware update --printerName bench --package $firmwareFile` |

## 8 拓竹专有操作与现场维护

通用路由表达各品牌都能理解的操作。`bambu` 下保留需要拓竹产品术语才能准确表达的功能。即使一项操作只支持从机身发起，也应能查到它的入口与条件。

H2C 手册列有热端识别、取放与归架、挂架控制、日志及设备维护说明。Studio 也实现了热端重读、换头和挂架移动。[H2C 用户手册](https://csm.bblcdn.com/hub/eff78da43720461787dc8bbe5fa0372d.pdf) · [Studio 热端架控制](https://github.com/bambulab/BambuStudio/blob/v02.09.01.70/src/slic3r/GUI/DeviceCore/DevNozzleRackCtrl.cpp)

| 路由与专用参数 | 拓竹入口与操作 | 完整调用示例 |
|---|---|---|
| `bambu hotend inspect` · `[--bay 仓位] [--rescan]` | **界面／机身**　默认查看指定热端或整架的已有规格、在位及历史信息。显式传 --rescan 会请求设备重新识别，可能触发运动。仓位 ID 由 toolhead list 返回。 | `faber printer bambu hotend inspect --printerName bench --bay R1` |
| `bambu hotend change` · `--action 动作 --bay 仓位` | **界面／机身**　请求取用或归还感应热端。pick、return 和可用仓位由机型决定。 | `faber printer bambu hotend change --printerName bench --action pick --bay R1` |
| `bambu hotend rack` · `--action 动作 [--row 排号]` | **界面／机身**　支持该机构的设备可用 center 回中，或用 raise、lower 升降指定排。 | `faber printer bambu hotend rack --printerName bench --action center` |
| `maintenance list` | **设备／界面／机身**　查看当前保养提醒，如清洁、润滑及对应说明，区分设备实际上报和 Faber 本地记录。 | `faber printer maintenance list --printerName bench` |
| `guide` · `[--topic 主题]` | **本地指引**　显示该机型的官方操作路径。主题可包含弹出或格式化介质、离线更新、导出日志、网络或开发者模式设置、拆装清洁与恢复出厂。返回指引不会改变机器状态。省略主题时列出适用主题。 | `faber printer guide --printerName bench --topic storage-format` |

## 开印参数示例

对于已保存在机器上的切片文件，使用 `faber printer start --printerName bench --file-id model-12 --plate 2 --options plate2.json`。从本地文件、Hub 缓存或 HTTPS 地址提交新任务的入口留到 `job` 阶段讨论。

下面是 Faber 拟采用的 `plate2.json` 格式。映射键表示切片内的耗材编号，值采用 `feeder slots` 返回的槽位 ID。未指定的设置继承切片或设备默认值。适配器应指出不支持的显式选项。Hub 已公开盘、耗材映射、调平、流量动态校准、喷嘴偏移和延时摄影参数，其他连接逐项验证。[Fleet Hub 打印选项](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf#page=21)

```json
{
  "filamentMap": { "1": "A1", "2": "A3" },
  "bedLeveling": "auto",
  "flowDynamicsCalibration": "auto",
  "nozzleOffsetCalibration": "auto",
  "timelapse": true
}
```

## 本轮需要拍板的命令语义

1. **登记和绑定是否分开。** `add` 给 Faber 增加一个定位这台设备的别名。`bind` 改变厂商账号或 Hub 的绑定。两者拆开可以让用户知道改动的是本地配置还是设备绑定。
2. **机内文件开印。** `printer start` 的候选行为是从机器上已有的切片文件立即开印。暂停、继续、停止作用于设备当前实际任务。
3. **需要现场确认时返回什么。** 建议显示要去哪个客户端或哪一层机身菜单，并在脚本输出里保留「需要用户操作」。例如 `bed confirm-clear` 是取件后的显式确认。打印完成与盘面已清空分别记录。

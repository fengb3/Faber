# Faber 项目路线图

每个版本系列在各自的文档中维护范围和验收标准。下列三级标题对应已明确的小版本。尚未分配版本的功能保留在[待排期清单](docs/versions/unscheduled.md)，开发和验收中的遗留问题汇总在[已知问题与待验证事项](docs/known-issues.md)。

<a id="v01"></a>

## 0.1.x · 打印机管理

本机 CLI 的查询、监看与控制先以拓竹 X2D 验收。[系列规划与收尾标准](docs/versions/0.1.x-printer-routes.md#v01-exit)

### 0.1.0 · 拓竹登记与基础状态查询

已实现。可按本机登记的别名读取拓竹 LAN 状态。[首版范围](docs/versions/0.1.x-printer-routes.md#v010)

### 0.1.1 · 打印机驱动与只读查询

已实现。拓竹 LAN 与 Moonraker 通过驱动插件提供状态与部件查询。[已实现命令](docs/versions/0.1.x-printer-routes.md#v011)

### 0.1.2 · 机器状态与设备报错

已通过自动化验证和 [X2D 只读验收](docs/versions/0.1.x-printer-routes.md#x2d-只读验收)。九项单查成功，与 Bambu Studio 和 OrcaSlicer 设备页的可比读数一致。`inspect` 默认只列当前设备的 section，用 `--section` 单查。拓竹驱动结合离线机型表与设备报告读取部件状态、打印错误和告警。Moonraker 已适配新版 SDK。[查询范围与验收](docs/versions/0.1.x-printer-routes.md#v012)

### 0.1.3 · 相机与持续监看

已实现。通过 `inspect` 发现 `cameras`，用 `printer camera` 截图和查看实况，用 `watch` 持续观察状态和告警变化。已在 X2D 上对照舱灯变化、实况画面和面板读数，完成现场验收。[命令与验收](docs/versions/0.1.x-printer-routes.md#v013)

### 0.1.4 · 相机原始数据输出

已通过 X2D 现场功能验收。`snapshot` 输出单个关键帧，`live` 输出连续 H.264 流。已核对舱灯变化、外部解码画面和 `watch` 读数。实况间歇断流仍是已知问题。[命令迁移与验收](docs/versions/0.1.x-printer-routes.md#v014)

### 0.1.5 · 部件设置与一次性动作

0.1.5 开发已完成。`inspect` 可发现控制能力，`set` 设置部件，`invoke` 请求空闲点动。X2D 已核对温度目标、四路风扇、舱温模式、舱灯和点动拦截。实际位移留待机旁验证，舱温目标归零由 [#9](https://github.com/fengb3/Faber/issues/9) 跟踪。[控制范围与验收](docs/versions/0.1.x-printer-routes.md#v015)

<a id="v02"></a>

## 0.2.x · 单机打印任务

优先让用户在本机 CLI 上把任务发到指定打印机并控制打印过程。[系列规划](docs/versions/0.2.x-print-jobs.md) · [0.3.x 常驻服务与打印机状态同步](#v03)

### 0.2.0 · 发送、暂停、继续、终止与跳过打印件

[实现已合并](https://github.com/fengb3/Faber/pull/12)。[v0.2.0-rc.1](https://github.com/fengb3/Faber/releases/tag/v0.2.0-rc.1)（`2e3ed5c`）已通过 [Windows x64、Linux x64 和 macOS arm64 复验](docs/versions/0.2.x-print-jobs.md#本机自动验证)，[四渠道预览包已发布](docs/versions/0.2.x-print-jobs.md#合并与发布记录)。0.2.0 稳定版尚未发布，发布决定待定。

正式 CLI 已在一台 X2D 上实测[五项主流程](docs/versions/0.2.x-print-jobs.md#x2d-真机验收清单)，外部任务覆盖机身面板和 OrcaSlicer。Bambu Studio 发起的任务、同单多耗材、USB 裸文件可见性与内置存储能力仍[待验收](docs/versions/0.2.x-print-jobs.md#x2d-待补验项目)。

`job send` 默认只传文件，加 `--print` 后按所选打印盘和手动耗材映射开打。驱动探测存储目标和打印选项，用户可为每台机器保存默认值。暂停、继续、终止和跳件直接操作当前任务，无需传任务编号。通过 `printer status` 和 `watch` 核对状态。Moonraker 保持只读。[命令与验收标准](docs/versions/0.2.x-print-jobs.md#v020) · [X2D 发送与开打](docs/research/2026-12-13-bambu-job-send.md) · [任务编号与控制](docs/research/2026-12-13-bambu-job-identity.md)

<a id="v03"></a>

## 0.3.x · 常驻服务与打印机状态同步

[#13](https://github.com/fengb3/Faber/pull/13) 已合并本系列和 [0.4.x](#v04) 的规划。0.3.0 实现单次查询。0.3.1 支持按主题订阅。0.3.2 持续监看所有登记设备，恢复连接后发送新快照。0.3.3 同步任务，0.3.4 同步告警，0.3.5 同步部件。0.3.6 开发版提供授权媒体。系列尚未发布，仍待实机验收。[系列规划与验收](docs/versions/0.3.x-serve.md) · [HTTP API 与后续提案](docs/proposals/serve-api.md)

### 0.3.0 · 常驻服务与只读 HTTP API

已实现，未发布，待跨平台与 X2D 局域网验收。管理 `faber serve` 的运行和客户端授权，查询登记列表、设备资料和当前状态。[服务命令与验收](docs/versions/0.3.x-serve.md#v030)

### 0.3.1 · WebSocket 状态同步

开发版已实现，未发布，待 [X2D 双端验收](docs/versions/x2d-serve-acceptance.md#v031)。按设备订阅打印进度，同机多端共享采集。[快照与增量更新](docs/versions/0.3.x-serve.md#v031)

### 0.3.2 · 打印机连接管理

开发版已实现，未发布，待 [X2D 断线恢复验收](docs/versions/x2d-serve-acceptance.md#v032)。可查询或订阅全部登记设备的连接状态，失联后清除过期进度。[状态与恢复条件](docs/versions/0.3.x-serve.md#v032)

### 0.3.3 · 打印任务状态

开发版已实现，未发布，待 [X2D 任务验收](docs/versions/x2d-serve-acceptance.md#v033)。按同一任务的报告同步阶段、已跳打印件和结束结果。[任务判定与验收](docs/versions/0.3.x-serve.md#v033)

### 0.3.4 · 告警状态

开发版已同步当前告警清单，X2D 告警发生、解除与重连变化待验。[告警识别与验收](docs/versions/0.3.x-serve.md#v034)

### 0.3.5 · 部件状态同步

开发版已按主题同步温度、风扇、灯光、料槽和镜头状态，X2D 待验。[部件范围与验收](docs/versions/0.3.x-serve.md#v035)

### 0.3.6 · 相机服务

开发版已提供授权截图和实时视频 URL，支持同一镜头共享实况与断流恢复，X2D 待验。[媒体访问与验收](docs/versions/0.3.x-serve.md#v036)

<a id="v04"></a>

## 0.4.x · Dashboard

0.4.0 至 0.4.6 开发版已实现单机页面、任务监看、部件与耗材读数、相机常驻监看、当前告警、多机概览、离线主题和第三方集成，待联合验收。可在手机上查看设备，平板和副屏可常驻监看。Dashboard 使用 [0.3.x](#v03) 的只读接口。[系列规划与验收](docs/versions/0.4.x-dashboard.md)

### 0.4.0 · Dashboard 基础框架

由 `faber serve` 托管前端。浏览器在本机或显式共享的受信网段内通过共享客户端在单机页面查看状态。[查看范围与状态同步](docs/versions/0.4.x-dashboard.md#v040)

### 0.4.1 · 打印任务与设备状态

查看连接状态、打印阶段、进度、层数、剩余时间和结束结果。断线时明确标记最后读数已经失效。[任务展示与重连](docs/versions/0.4.x-dashboard.md#v041)

### 0.4.2 · 部件与耗材

按设备能力展示温区、风扇、灯光、供料器和料槽，支持单个部件和整组面板。[部件范围与验收](docs/versions/0.4.x-dashboard.md#v042)

### 0.4.3 · 相机与常驻监看

开发版支持默认单帧、点击实况、加载策略、全屏叠加、屏幕常亮和媒体独立恢复。X2D、实体手机和平板待联合验收。[观看模式与现场步骤](docs/versions/0.4.x-dashboard.md#v043)

### 0.4.4 · 告警与多机概览

开发版已实现当前告警、标签页提示、全屏叠加和多机概览。登记清单变化时，其他卡片继续监看。浏览器按登记 ID 恢复上次页面。X2D 告警及实体手机、受信局域网联验待完成。[告警与首页行为](docs/versions/0.4.x-dashboard.md#v044)

### 0.4.5 · 主题系统

开发版提供内置浅色、深色和跟随系统，支持离线单 CSS、带本地资源的主题包和个人覆盖。浏览器可预览、保存、刷新和恢复默认。X2D 与实体移动设备待联合验收。[安装、样式接口与验收](docs/versions/0.4.x-dashboard.md#v045)

### 0.4.6 · 第三方集成

开发版提供可离线运行的 iframe、独立 Web Components 和浏览器 SDK。经授权的组件共享订阅，也可由宿主直接供数。X2D 和实体移动设备待联合验收。[接口与宿主页示例](docs/dashboard-integration.md) · [集成验收](docs/versions/0.4.x-dashboard.md#v046)

<a id="v05"></a>

## 0.5.x · 核心与插件独立交付

[0.5.x 系列文档](docs/versions/0.5.x-plugins.md)

### 0.5.0 · 按需安装插件

开发版将核心和驱动分包，支持 GitHub Releases 默认源、本地清单、可信 HTTPS 源和旧版迁移。尚未发布。[交付范围与验收](docs/versions/0.5.x-plugins.md#v050)

<a id="v06"></a>

## 0.6.x · 待规划

[0.6.x 系列文档](docs/versions/0.6.x.md)

<a id="v10"></a>

## 1.0 · 首个正式版

### 1.0.0 · 正式发布目标

暂以 0.5.x 或 0.6.x 之后进入首个正式版为目标。具体收录范围和发布条件待定。[1.0 正式版规划](docs/versions/1.0.md)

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

优先让用户在本机 CLI 上把任务发到指定打印机并控制打印过程。[系列规划](docs/versions/0.2.x-print-jobs.md) · [常驻服务与 API 延后，版本待定](docs/versions/unscheduled.md#serve-api)

### 0.2.0 · 发送、暂停、继续、终止与跳过打印件

已实现，正式 CLI 已在 X2D 上实测[五项主流程](docs/versions/0.2.x-print-jobs.md#x2d-真机验收清单)，外部任务覆盖机身面板和 OrcaSlicer。Moonraker 保持只读。`job send` 默认只传文件，加 `--print` 后按所选打印盘和手动耗材映射开打。驱动探测存储目标和打印选项，用户可为每台机器保存默认值。暂停、继续、终止和跳件直接操作当前任务，无需传任务编号。通过 `printer status` 和 `watch` 核对状态。[命令与验收标准](docs/versions/0.2.x-print-jobs.md#v020) · [X2D 发送与开打](docs/research/2026-12-13-bambu-job-send.md) · [任务编号与控制](docs/research/2026-12-13-bambu-job-identity.md)

<a id="v03"></a>

## 0.3.x · 待规划

[0.3.x 系列文档](docs/versions/0.3.x.md)

<a id="v04"></a>

## 0.4.x · 待规划

[0.4.x 系列文档](docs/versions/0.4.x.md)

<a id="v05"></a>

## 0.5.x · 待规划

[0.5.x 系列文档](docs/versions/0.5.x.md)

<a id="v06"></a>

## 0.6.x · 待规划

[0.6.x 系列文档](docs/versions/0.6.x.md)

<a id="v10"></a>

## 1.0 · 首个正式版

### 1.0.0 · 正式发布目标

暂以 0.5.x 或 0.6.x 之后进入首个正式版为目标。具体收录范围和发布条件待定。[1.0 正式版规划](docs/versions/1.0.md)

# Faber 常驻服务与 API 提案

**待排期。** [0.2.x](../versions/0.2.x-print-jobs.md) 优先支持单机打印任务，常驻服务的交付版本待定。[待排期清单](../versions/unscheduled.md#serve-api) · [项目路线图](../../ROADMAP.md) · [现有 CLI 用法](../../README.md)

本提案将早期的 `notification` 构想扩展为常驻服务 `faber serve`，为客户端提供统一的查询与事件接口。首批数据来自本机登记和实际观测到的打印机状态。下文定义拟议的运行方式、授权、HTTP 查询、WebSocket 订阅与事件恢复。

<a id="camera-urls"></a>

## 相机 URL（已定方向，接口待设计）

由 `faber serve` 向授权客户端提供相机 URL。服务复用[镜头发现](../versions/0.1.x-printer-routes.md#v013)和[0.1.4 的原始取帧能力](../versions/0.1.x-printer-routes.md#v014)，沿用服务的客户端认证。URL 不包含打印机访问码或客户端令牌。具体路径、媒体封装、有效期和并发策略待设计。CLI 不监听端口。

## 查询与事件

单次查状态用 HTTP `GET /api/v1/printers/{id}/status`。实时页面可直接通过 WebSocket 订阅进度或温度，由服务先发当前快照，再推送变化，无需先发 GET。两条路径使用相同的 LAN 读数定义、单位和采集时间语义。`observedAt` 都指 Faber 收到相应设备报告的时间，两次独立采样的读数可以不同。

## 运行与授权

```sh
faber serve                                      # 后台运行，默认 127.0.0.1:8787
faber serve --foreground                         # 前台运行，同一默认地址
faber serve --host 192.168.1.10 --port 8787       # 显式监听运行 Faber 的电脑的局域网地址
```

本机默认使用 `http://127.0.0.1:8787/api/v1` 和 `ws://127.0.0.1:8787/api/v1/events`。显式绑定 LAN 地址时，HTTP 和 WebSocket 共用该主机和端口。明文 HTTP/WS 会在链路上传送授权令牌，适用范围为本机和受信局域网。将来的 Dashboard 可独立开发，构建后由同一服务在 `/` 托管，与手机、桌面客户端共用此接口。公网部署留待后续版本。

1. 首次配对时，操作者在运行服务的电脑上执行拟议命令 `faber serve pair --client-name "工作台手机"`。该本机命令显示一个随机的一次性配对码，5 分钟有效，交给指定客户端。每个客户端独立配对。
2. 客户端向 `POST /api/v1/pair` 发送配对码。即使同时提交同一个码，也只有一次兑换成功。下例依次为请求体和成功响应体，示例值均为占位符。`clientId` 标识此次授权，`accessToken` 可跨服务重启使用。

```json
{"code":"PAIRING_CODE"}
```

```json
{"clientId":"phone-7","accessToken":"CLIENT_TOKEN"}
```

3. 后续 HTTP 请求携带 `Authorization: Bearer CLIENT_TOKEN`。浏览器和原生客户端均可在 WebSocket 的首个文本帧提交令牌，详见下文。令牌只放在请求头或认证帧，配对码和令牌均不写入 URL 或日志。
4. 本机执行 `faber serve revoke --client-id phone-7` 撤销授权，同时关闭其连接并删除其订阅游标。再次连接需重新配对。服务授权和打印机 LAN 访问码分别管理，API 只公开是否已保存访问码。

## HTTP 查询

下表路径相对于 `/api/v1`。请求体和响应体采用 UTF-8 JSON，成功响应直接返回表中所述对象。时间均为带 `Z` 的 UTC 时间。除配对外，端点均需认证。首版远程业务接口只读，登记、改名、更新凭据和打印任务控制仍在本机通过 CLI 操作。

| 方法与路径 | 成功响应 | 含义 |
|---|---|---|
| `POST /pair` | `201`，授权对象 | 用本机授予的配对码换取令牌 |
| `GET /printers` | `200`，`items` 为登记对象数组 | 含离线设备，支持 `?driver=bambu`。没有匹配项时返回 `{"items":[]}` |
| `GET /printers/{id}` | `200`，单个登记对象 | 按登记 ID 读取资料 |
| `GET /printers/{id}/status` | `200`，单个状态对象 | 读取本次 LAN 采样，响应带 `Cache-Control: no-store`，取不到新报告时返回错误 |
| `GET /topics` | `200`，`items` 为主题对象数组 | 返回本实例可订阅的主题，每项含 `topic`、`delivery`。加 `?printerId={id}` 可查询该机适用的子集 |
| `GET /events`（WebSocket Upgrade） | `101` 后在连接内认证 | 全局事件入口，每条连接可建立多个订阅 |

路径和过滤器用登记 UUID（登记对象的 `id`，状态和事件中的 `printerId`）。改别名保留此 ID，删除后重新登记会产生新 ID。`deviceId` 为可空的机身序列号，`host` 为打印机地址。单台登记响应沿用现有 `faber printer info --printerName bench` 的字段。

```json
{
  "id":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","name":"bench","driver":"bambu","via":"lan",
  "host":"192.168.1.40","deviceId":"YOURSERIAL","hasSavedAccessCode":true
}
```

取得登记 ID 后可查询状态，结果沿用 `faber printer status --printerName bench` 的字段，另加 `printerId`。

```http
GET /api/v1/printers/bb646f75-a8cf-4315-92f0-1cb8c933b8aa/status HTTP/1.1
Host: 127.0.0.1:8787
Authorization: Bearer CLIENT_TOKEN
```

```json
{
  "printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","printerName":"bench",
  "source":"lan","observedAt":"2026-11-28T02:00:00Z","state":"RUNNING","jobName":"bracket.3mf",
  "progressPercent":40,"layer":8,"totalLayers":20,"remainingMinutes":12,
  "nozzleCelsius":213.5,"bedCelsius":null
}
```

`state` 保留设备上报的字符串，未上报的遥测字段取 `null`，包括层数、任务名和温度。进度为 0–100 的整数，剩余时长以分钟计，温度以摄氏度计。登记与遥测字段分别对应登记模型和 LAN 报告解析。[登记模型](../../src/Faber.Cli/Registry/PrinterRegistry.cs) · [LAN 报告解析](../../src/Faber.Drivers.Bambu/BambuReports.cs)

普通 HTTP 错误统一用 `{"error":{"code":"printer_not_found","message":"找不到已登记的打印机。"}}`。客户端依据状态码和稳定的 `code` 分支处理。

| HTTP | `code` | 条件 |
|---|---|---|
| 400 | `invalid_request` | JSON、UUID 或过滤参数格式错误 |
| 401 | `unauthorized` / `invalid_pairing_code` | 令牌缺失、无效或已撤销 / 配对码错误、过期或已用 |
| 404 | `printer_not_found` | 登记不存在 |
| 409 | `printer_not_configured` | 读取状态所需的机身序列号或打印机凭据缺失 |
| 429 | `rate_limited` | 配对尝试过于频繁，按 `Retry-After` 秒数重试 |
| 503 / 504 | `printer_unavailable` / `printer_timeout` | 设备连接或认证失败 / 等待报告超时 |

## 主题目录

主题描述“发生什么”，`delivery` 描述“怎样投递”。每个客户端自行选择主题和设备，认证成功时订阅集为空。目录中的“基础”以现有登记或状态字段为数据源，“可选”取决于实例采集能力。实例通过 `GET /topics` 公布已启用的主题。例如，只启用基础主题的实例可返回下列目录。

```json
{"items":[{"topic":"printer.progress","delivery":"state"},{"topic":"printer.temperature","delivery":"state"},{"topic":"printer.registry","delivery":"durable"}]}
```

| `topic` | `delivery` | 来源与 `data` 内容 |
|---|---|---|
| `printer.progress` | `state` | 基础。LAN 报告的 `state`、`jobName`、`progressPercent`、`layer`、`totalLayers`、`remainingMinutes` |
| `printer.temperature` | `state` | 基础。LAN 报告的 `nozzleCelsius`、`bedCelsius` |
| `printer.registry` | `durable` | 基础。本机提交登记变更。`action` 取 `added`、`renamed`、`connectionChanged`、`credentialSet`、`removed`。`printer` 为操作后的登记对象，移除时为移除前的登记对象 |
| `printer.operation` | `live` | 可选。每次成功的显式状态查询发一条 `statusRead`。本机 `printer status` 的 `data` 为 `{"action":"statusRead","origin":"cli"}`，HTTP `GET /printers/{id}/status` 为 `{"action":"statusRead","origin":"http"}` |
| `printer.job.phase` / `printer.job.completed` | `durable` | 可选。适配器可可靠识别同一次任务及其阶段或完成信号时启用。两者均含 `jobId`、可空的 `jobName`，阶段事件另含 `state` |
| `printer.alert` | `durable` | 可选。适配器可辨识告警实例及其生命周期时启用。`action` 取 `raised` 或 `cleared`，同一发生与解除共用 `alertId`，`code` 为设备告警码 |

例如，手机连续三次显式 GET 同一台打印机的状态，三次都成功，进度等字段始终相同。启用操作主题时，订阅该机 `printer.operation` 的客户端收到三条查询操作，每条的 `origin` 都是 `http`，进度主题不会因此多发更新。操作事件只在外部查询成功时生成一次。服务内部采样、读取登记或主题目录、建立事件会话、发送快照、订阅、补发和确认都不会触发查询事件，消费操作通知本身也不会生成下一条通知。

任务完成和告警解除都需要可辨识的设备信号。仅凭同名文件、进度 100% 或设备重连无法确认这些事件。单机任务见 [0.2.0 规划](../versions/0.2.x-print-jobs.md#v020)。库存、打印历史和队列见[待排期清单](../versions/unscheduled.md)。

## WebSocket 消息

一条 WebSocket 文本消息承载一个 UTF-8 JSON 对象。下列 `jsonl` 示例每行代表一条消息，按交互顺序排列。`op` 为客户端命令，`type` 为服务端消息，命令的 `requestId` 在直接响应中原样返回。升级后 5 秒内发送 `auth`，收到 `ready` 后可发命令。认证失败或超时以关闭码 `1008` 结束连接。

```jsonl
{"op":"auth","requestId":"1","accessToken":"CLIENT_TOKEN"}
{"type":"ready","requestId":"1","clientId":"phone-7"}
{"op":"subscribe","requestId":"2","subId":"screen","topics":["printer.progress"],"printerIds":["bb646f75-a8cf-4315-92f0-1cb8c933b8aa"]}
{"type":"subscribed","requestId":"2","subId":"screen"}
{"type":"snapshot","subId":"screen","topic":"printer.progress","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","source":"lan","observedAt":"2026-11-28T01:55:00Z","data":{"state":"RUNNING","jobName":"bracket.3mf","progressPercent":20,"layer":4,"totalLayers":20,"remainingMinutes":17}}
{"op":"unsubscribe","requestId":"3","subId":"screen"}
{"type":"unsubscribed","requestId":"3","subId":"screen"}
```

- **过滤。** `subId` 由客户端选定，在该授权下唯一标识一个订阅。`topics` 是非空的精确主题名数组，单个订阅内的主题须有相同的 `delivery`。`printerIds` 省略表示所有适用设备（含以后新增的），非空数组表示这些登记 ID。两个条件取交集。格式错误、空数组、未知主题或混合投递类型均整条拒绝。能力只覆盖部分设备时，仅为适用设备投递。
- **动态选择。** 同一连接可随时新增或取消订阅。需要单独开关的设备或主题可使用不同的 `subId`。取消确认发出后，该订阅不再有任何帧。其他订阅及其他客户端各自继续。普通命令错误示例为 `{"type":"error","requestId":"2","code":"unknown_topic","message":"未知主题。"}`，连接及已建立的订阅继续有效。
- **当前值（`state`）。** 服务确认订阅后，先为每个匹配的设备与主题发送一份 `snapshot`，再按观测顺序发送 `update`。两种消息均携带 `source` 和 `observedAt`，`data` 总是该主题的完整字段，可整体替换。建立订阅期间发生的变化排在基线快照之后。新纳入的设备也先给快照。无可用采样时，`source`、`observedAt` 及 `data` 内各字段均为 `null`。设备失联和恢复采样都会触发更新，只有采样时间改变时不推送。
- **离开再返回。** 上例在 20% 取消。再次订阅时，若最新观测已到 40%，首帧数据就是 40% 的快照，中间百分比没有回放。温度同理。意外断线后，`state` 也通过新建订阅取得当前值。
- **即时通知（`live`）。** 只推送订阅生效期间新发生的 `event`，含 `subId`、`topic`、`printerId`、`occurredAt` 和 `data`。该模式没有快照或补收，重连后可重新选择。

## 持久事件与恢复

`durable` 使用同一本地持久日志。每条记录分配稳定的 `eventId`，为全局严格递增的十进制整数字符串，可超过 JavaScript 安全整数范围。按日志提交顺序投递，经过过滤的编号允许跳号。`occurredAt` 记录本机提交变更或实际观测到设备事件的 UTC 时间。下例订阅登记变更，连接意外中断后接续同一订阅。

```jsonl
{"op":"subscribe","requestId":"4","subId":"registry-feed","topics":["printer.registry"]}
{"type":"subscribed","requestId":"4","subId":"registry-feed","cursor":"470"}
{"type":"event","subId":"registry-feed","eventId":"471","topic":"printer.registry","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","occurredAt":"2026-11-28T02:05:00Z","data":{"action":"renamed","printer":{"id":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","name":"workshop","driver":"bambu","via":"lan","host":"192.168.1.40","deviceId":"YOURSERIAL","hasSavedAccessCode":true}}}
{"op":"ack","requestId":"5","subId":"registry-feed","cursor":"471"}
{"type":"acked","requestId":"5","subId":"registry-feed","cursor":"471"}
```

- **开始。** 首次 `subscribe` 固定主题和设备过滤器，服务将此刻日志末尾作为初始游标持久保存，并在 `subscribed` 中返回。随后只发该位置之后的匹配记录。需跨多个持久主题观察总顺序时，可在同一订阅选择这些主题。
- **确认。** 客户端先处理并保存结果，再 `ack` 该订阅的 `eventId` 或服务给出的 `checkpoint.cursor`。确认覆盖截至该位置的匹配记录。服务按 `(clientId, subId)` 持久保存已确认位置，再回复 `acked`。重复或较早的确认返回当前游标，超出已交付位置的确认返回 `invalid_cursor`。一个客户端确认不影响其他客户端。
- **断线。** 重新认证后发 `resume`。服务恢复原过滤器，从已确认位置之后按序补收，追到恢复时的日志末尾后发送 `checkpoint`，随后继续实时投递。服务也可在无匹配记录时发送扫描进度 `checkpoint`。至少一次投递允许断线前已处理、尚未确认的记录再次出现，客户端可用 `eventId` 去重。同一持久订阅同时只允许一条连接消费，占用时返回 `subscription_in_use`。

```jsonl
{"op":"resume","requestId":"6","subId":"registry-feed"}
{"type":"resumed","requestId":"6","subId":"registry-feed","cursor":"471"}
{"type":"gap","subId":"registry-feed","after":"471","through":"490","reason":"retention_expired"}
{"type":"event","subId":"registry-feed","eventId":"493","topic":"printer.registry","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","occurredAt":"2027-01-02T03:00:00Z","data":{"action":"removed","printer":{"id":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","name":"workshop","driver":"bambu","via":"lan","host":"192.168.1.40","deviceId":"YOURSERIAL","hasSavedAccessCode":true}}}
{"type":"checkpoint","subId":"registry-feed","cursor":"495"}
```

- **过期。** 持久事件默认从各自的 `occurredAt` 起保留 30 天，可用拟议参数 `--event-retention-days <正整数>` 配置。到期立即失去补收资格，之后清理记录。服务停机期间同样计时。若无法保证某段日志完整，先发 `gap` 指明可能遗漏的区间 `(after, through]`，再继续投递后续仍保留的匹配记录。上例中客户端可标记历史缺口、处理 493，到达 495 后用 `GET /printers` 重新核对当前登记。日志保留期独立于业务历史和客户端确认位置。
- **主动取消。** `unsubscribe` 删除该持久订阅及其游标后才回复 `unsubscribed`，也可在重连后直接取消已断开的订阅。之后 `resume` 返回 `subscription_not_found`。重新 `subscribe` 总是从当时的日志末尾开始。对仍存在的 `subId` 重发 `subscribe` 返回 `subscription_exists`，以免覆盖断线游标。
- **数据边界。** 本机 CLI 在服务运行或停止时都可独立查询和修改登记。引入持久事件时，CLI 应把关键变更与对应日志记录作为一次可恢复的本地提交，成功返回即能在服务重启后按原顺序补发仍在保留期内的事件。停机期间即使先登记又删除，两条记录也可分别补收。机器侧的进度、温度、任务阶段和告警仅以实际观测为准。服务重启后重新采样，空窗期内的机器事件无法由两端快照还原。

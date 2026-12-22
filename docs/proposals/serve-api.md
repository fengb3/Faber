# Faber 0.3.x · 只读 HTTP API 与 WebSocket

0.3.0 开发版已实现配对和三个打印机查询接口，尚未发布。0.3.1 增加主题发现与 WebSocket 打印进度订阅。0.3.2 增加连接查询与订阅。0.3.3 增加只读任务订阅。0.3.4 增加告警。0.3.5 增加部件订阅。0.3.6 开发版增加授权相机接口。各小版本的功能范围、验收标准和真机验证进度见[常驻服务与打印机状态同步](../versions/0.3.x-serve.md)。[项目路线图](../../ROADMAP.md#v03) · [当前 CLI 用法](../../README.md)

## 查询与订阅

单次查状态用 HTTP `GET /api/v1/printers/{id}/status`。从 0.3.1 起支持通过 WebSocket 订阅。每次订阅都从当前快照开始，随后仅推送变化的主题。观察目标是打印机当前状态，客户端自行决定是否记录变化或提醒用户。登记列表通过 HTTP 查询。

两种接口共用读数定义和单位。`observedAt` 指 Faber 收到对应设备报告的时间，独立采样的读数可能不同。

## 运行与授权

```sh
faber serve                                      # 后台运行，默认 127.0.0.1:8787
faber serve --foreground                         # 前台运行，同一默认地址
faber serve --host 192.168.1.10 --port 8787       # 显式监听运行 Faber 的电脑的局域网地址
```

0.3.0 默认使用 `http://127.0.0.1:8787/api/v1`。0.3.1 WebSocket 使用同一主机和端口上的 `/api/v1/events`。明文 HTTP/WS 会在链路上传送授权令牌，适用范围为本机和受信局域网。[0.4.x Dashboard](../versions/0.4.x-dashboard.md#v040) 从 0.4.0 开发版起由同一服务在 `/` 托管，与手机、桌面客户端共用此接口。公网部署留待后续版本。

1. 首次配对时，操作者在运行服务的电脑上执行 `faber serve pair --client-name "工作台手机"`。本机 JSON 输出中的 `code` 为随机一次性配对码，`expiresAt` 为 UTC 到期时间。有效期为 5 分钟，服务退出后失效。每个客户端独立配对。
2. 客户端向 `POST /api/v1/pair` 发送配对码。即使同时提交同一个码，也只有一次兑换成功。下例依次为请求体和成功响应体，示例值均为占位符。`clientId` 标识此次授权，`accessToken` 可跨服务重启使用。

```json
{"code":"PAIRING_CODE"}
```

```json
{"clientId":"11223344-5566-4788-99aa-bbccddeeff00","accessToken":"CLIENT_TOKEN"}
```

3. 后续 HTTP 请求携带 `Authorization: Bearer CLIENT_TOKEN`。WebSocket 在升级后发认证帧。令牌只放在请求头或认证帧，配对码和令牌均不写入 URL 或日志。
4. 本机执行 `faber serve clients` 查看授权 ID 和名称，用 `faber serve revoke --client-id 11223344-5566-4788-99aa-bbccddeeff00` 撤销指定授权并中止其正在处理的请求。再次连接需重新配对。令牌仅在兑换成功时返回，服务保存摘要。打印机访问码单独管理，API 只公开是否已保存访问码。

普通 HTTP 响应设置 `Cache-Control: no-store` 和 `Connection: close`，每个查询独立认证。配对请求体上限 4096 字节，服务每分钟最多接受 30 次格式有效的兑换尝试。WebSocket 升级请求不接受查询参数。

## HTTP 查询

下表路径相对于 `/api/v1`。请求体和响应体采用 UTF-8 JSON，成功响应直接返回表中所述对象。时间均为带 `Z` 的 UTC 时间。除配对外，端点均需认证。0.3.x 的远程业务接口只读，登记、改名、更新凭据和打印任务控制仍在本机通过 CLI 操作。

| 方法与路径 | 成功响应 | 含义 |
|---|---|---|
| `POST /pair` | `201`，授权对象 | 用本机授予的配对码换取令牌 |
| `GET /printers` | `200`，`items` 为登记对象数组 | 含离线设备，支持 `?driver=bambu`。没有匹配项时返回 `{"items":[]}` |
| `GET /printers/{id}` | `200`，单个登记对象 | 按登记 ID 读取资料 |
| `GET /printers/{id}/status` | `200`，单个状态对象 | 读取本次 LAN 采样，响应带 `Cache-Control: no-store`，取不到新报告时返回错误 |
| `GET /printers/{id}/connection` | `200`，单个连接对象 | 0.3.2 起返回监看结果，含未配置和离线设备。不会触发独立探测。[状态与错误](#连接异常) |
| `GET /topics` | `200`，`items` 为主题对象数组 | 0.3.1 起提供主题目录，每项含 `topic`。加 `?printerId={id}` 查询指定设备支持的主题 |
| `GET /events`（WebSocket Upgrade） | `101` 后在连接内认证 | 0.3.1 起提供状态同步入口，每条连接可建立多个订阅 |

路径和过滤器用登记 UUID（登记对象的 `id`，状态响应和订阅消息中的 `printerId`）。改别名保留此 ID，删除后重新登记会产生新 ID。`deviceId` 为可空的机身序列号，`host` 为打印机地址。单台登记响应沿用现有 `faber printer info --printerName bench` 的字段。

```json
{
  "id":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","name":"bench","driver":"bambu","via":"lan",
  "host":"192.168.1.40","deviceId":"YOURSERIAL","hasSavedAccessCode":true
}
```

取得登记 ID 后可查询状态，返回与 `faber printer status --printerName bench` 一致的单次遥测和登记 `printerId`。查询不写回任务关联，0.3.0 HTTP 不返回 `jobId` 或 `deviceTaskId`。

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

自动监看和 HTTP 查询仅使用当前登记及目标的已保存凭据。必填凭据缺失时不发起设备请求，凭据可选时允许匿名查询。服务不使用进程环境变量补齐打印机凭据。单次查询在发送成功响应前复核登记 ID、驱动、连接目标、凭据状态和连接版本。读取期间仅改名时返回最新名称。原 ID 已删除时返回 404，同 ID 更换连接或凭据时返回 503。

状态、任务名、进度百分比、当前层、总层数、剩余分钟、喷嘴或热床温度任一有效即可作为本轮读数。文本须非空白，数值 0 有效。完全空白的状态查询返回 503，监看按无效报告处理。

状态查询在 Moonraker 上限时 9 秒，其他驱动限时 19 秒。服务仅返回本次报告，失败时不会回退到缓存。应用层 HTTP 错误统一用 `{"error":{"code":"printer_not_found","message":"找不到已登记的打印机。"}}`。客户端依据状态码和稳定的 `code` 分支处理。

| HTTP | `code` | 条件 |
|---|---|---|
| 400 | `invalid_request` | JSON、UUID 或过滤参数格式错误 |
| 401 | `unauthorized` / `invalid_pairing_code` | 令牌缺失、无效或已撤销 / 配对码错误、过期或已用 |
| 404 | `printer_not_found` | 登记不存在 |
| 404 | `not_found` | 已认证但路径或方法未开放 |
| 409 | `printer_not_configured` | 读取状态所需的机身序列号或打印机凭据缺失 |
| 429 | `rate_limited` | 配对尝试过于频繁，按 `Retry-After` 秒数重试 |
| 503 / 504 | `printer_unavailable` / `printer_timeout` | 设备连接或认证失败、无可用读数或采样期间目标或凭据变化 / 等待报告超时 |

## 主题目录

以下是 0.3.5 对 `GET /api/v1/topics?printerId=bb646f75-a8cf-4315-92f0-1cb8c933b8aa` 的示例响应。省略过滤参数时返回全局目录。当前开放以下九个主题。过滤参数必须是唯一的登记 UUID，格式错误返回 400，未登记返回 404。

```json
{"items":[{"topic":"printer.progress"},{"topic":"printer.connection"},{"topic":"printer.job"},{"topic":"printer.alert"},{"topic":"printer.temperature"},{"topic":"printer.fans"},{"topic":"printer.lights"},{"topic":"printer.feeders"},{"topic":"printer.cameras"}]}
```

| 主题 | 快照中的键 | 内容与版本 |
|---|---|---|
| `printer.progress` | `progress` | [0.3.1](../versions/0.3.x-serve.md#v031) · `percent` 对应 HTTP 的 `progressPercent`，另含当前层、总层数与剩余分钟数 |
| `printer.connection` | `connection` | [0.3.2](../versions/0.3.x-serve.md#v032) · 服务观察到的连接状态及错误原因 |
| `printer.job` | `job` | [0.3.3](../versions/0.3.x-serve.md#v033) · 任务标识、阶段、结束结果与已跳打印件 |
| `printer.alert` | `alert` | [0.3.4](../versions/0.3.x-serve.md#v034) · 各来源的当前告警、覆盖度和观测时间 |
| `printer.temperature`、`printer.fans`、`printer.lights` | `temperature`、`fans`、`lights` | [0.3.5](../versions/0.3.x-serve.md#v035) · 各温区、风扇和灯光读数 |
| `printer.feeders`、`printer.cameras` | `feeders`、`cameras` | [0.3.5](../versions/0.3.x-serve.md#v035) · 料槽状态与镜头信息 |

## WebSocket 消息

连接 `ws://127.0.0.1:8787/api/v1/events`。一条 WebSocket 文本消息承载一个 UTF-8 JSON 对象。升级后 5 秒内发送 `auth`，收到 `ready` 后提交订阅。认证失败或超时以关闭码 `1008` 结束连接。以下为 0.3.1 交互，每行一条消息。

```jsonl
{"op":"auth","requestId":"1","accessToken":"CLIENT_TOKEN"}
{"type":"ready","requestId":"1","clientId":"11223344-5566-4788-99aa-bbccddeeff00"}
{"op":"subscribe","requestId":"2","subId":"screen","topics":["printer.progress"],"printerIds":["bb646f75-a8cf-4315-92f0-1cb8c933b8aa"]}
{"type":"subscribed","requestId":"2","subId":"screen"}
{"type":"snapshot","subId":"screen","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"progress":{"observedAt":"2026-12-14T01:55:00Z","percent":30,"layer":60,"totalLayers":200,"remainingMinutes":70}}}
{"type":"update","subId":"screen","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"progress":{"observedAt":"2026-12-14T01:56:00Z","percent":31,"layer":62,"totalLayers":200,"remainingMinutes":69}}}
{"op":"unsubscribe","requestId":"3","subId":"screen"}
{"type":"unsubscribed","requestId":"3","subId":"screen"}
```

- **订阅范围**　`subId` 由客户端选定，在当前连接内唯一。`topics` 是非空主题名数组。`printerIds` 省略表示全部适用设备（含以后新增的），指定时为非空登记 ID 数组。按设备与主题取交集。新纳入的设备先给快照。
- **快照与更新**　客户端按 `subId` 和 `printerId` 保存状态。`snapshot` 替换这台打印机在该订阅下的全部数据。`update` 中每个出现的键整体替换对应主题，省略的键保留原值。只有时间戳变化时保持静默。上例中，客户端用整份新进度替换原进度。
- **不可用读数**　已支持的主题暂无有效采样时，其键显式取 `null`，如 `{"progress":null}`。单项缺测时对应字段取 `null`。打印机失联时将失去时效的读数标为不可用，恢复采样后给仍在订阅该机的客户端发送新快照。
- **设备退出订阅**　登记被移除时，每个收到过该登记快照的活动订阅各收到一次带原 `printerId` 和 `"data":{}` 的空快照，客户端据此清除该机状态。换机后进度已置为 `null` 的订阅仍需清除，尚在等待首份快照的新订阅不会收到空快照。其他设备继续更新。同名重新登记后，订阅全部设备的客户端收到新 ID 的快照，指定旧 ID 的订阅只匹配旧 ID。
- **重新连接**　订阅随 WebSocket 断开结束。手机在 31% 时离线，65% 时重新连接、认证并订阅，收到的第一份进度快照为 65%。服务继续按新快照之后的变化推送。
- **多订阅与错误**　直接响应带原 `requestId`，无法解码或超长时省略。认证后单条命令的 `requestId` 无法解码时返回 `invalid_request`，保留已有订阅。同一连接可以新增或取消独立订阅。取消确认是该订阅最后一帧。空数组、格式错误、未知主题或重复订阅 ID 导致本次命令失败，其他订阅继续。如 `{"type":"error","requestId":"4","code":"unknown_topic","message":"未知主题。"}`。

**同一登记换机**　服务在轮询、用缓存建立订阅和发布采集结果时核对连接版本、驱动、路径、地址及设备标识。检测到切换后，已有读数的订阅先收到 `update` 将 `progress` 置为 `null`，新订阅不会收到旧机缓存。旧读取结束后才采集新目标，首份结果用 `snapshot` 发送，即使新旧进度相同。仅改别名不会重置进度。

**0.3.1 历史行为**　同一登记 ID 的全部订阅共享采集，每 2 秒检查一次，上一轮未结束时跳过。首次采样前等待结果，有缓存时先发最近观测。最后一份订阅释放后取消在途读取并清除缓存。HTTP 状态查询仍独立采样。未采到的短暂变化不会补发。

**0.3.2 采集与恢复**　服务为每台登记设备维护一份连接状态及进度，零订阅时仍主动采样。每秒检查登记和到期探测。全局目录与单机目录都可发现两个主题。仅订阅进度时仍等待首次结果。同时订阅两个主题时，在首读完成前可先收到 `unknown` 与空进度。改名保留当前观测。连接参数或访问码变更会使旧样本失效，重新核实时连接变为 `unknown`。新订阅若已收到含 `unknown` 的快照，删除该登记时也会收到清除快照。服务重启后重新探测。[时间与身份边界](../versions/0.3.x-serve.md#v032)

每条入站文本消息的 UTF-8 载荷合计最多 16 KiB，允许在达到上限后用空分片结束。`requestId` 和 `subId` 各为 1 至 128 个字符，每连接至多 32 个有效订阅。省略可选参数时直接移除该键，显式 `null` 无效。订阅参数错误返回 `invalid_request`，未知主题返回 `unknown_topic`。二进制、超长消息、发送超过 10 秒或待发送队列超过 64 帧时结束该连接。撤销授权同时中止该客户端的连接，其他授权继续有效。[双端操作示例](../versions/x2d-serve-acceptance.md#v031)

## 任务状态

0.3.3 的 `printer.job` 与连接和进度共享同一轮探测。单独订阅任务时等待首轮结果。订阅还包含连接时，可以先收到连接未知、其余主题为空的快照。未订阅的键不会出现。以下是认证后只订阅任务的示例。

```jsonl
{"op":"subscribe","requestId":"3","subId":"task","topics":["printer.job"]}
{"type":"subscribed","requestId":"3","subId":"task"}
{"type":"snapshot","subId":"task","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"job":{"observedAt":"2026-12-16T01:00:00Z","jobId":"job-0123456789abcdef0123456789abcdef","deviceTaskId":"71","jobName":"pair","plate":1,"state":"RUNNING","phase":"running","result":null,"errorCode":0,"skippedObjectIds":[3],"endedAt":null}}}
{"type":"update","subId":"task","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"job":{"observedAt":"2026-12-16T01:05:00Z","jobId":"job-0123456789abcdef0123456789abcdef","deviceTaskId":"71","jobName":"pair","plate":1,"state":"FINISH","phase":"ended","result":"completed","errorCode":0,"skippedObjectIds":[3],"endedAt":null}}}
```

| 字段 | 解释 |
|---|---|
| `observedAt`、`endedAt` | UTC 观测时间和实际结束时间。当前未获得后者，固定为 `null`。 |
| `jobId`、`deviceTaskId` | 本机编号与设备任务编号，均为可空字符串。设备编号只在本机登记和设备范围内比较。同名不代表同一单。 |
| `jobName`、`plate` | 可空任务名和整数盘号。发起软件无法从标题可靠识别。 |
| `state`、`phase` | 可空原始状态和阶段。阶段为 `idle`、`preparing`、`running`、`paused`、`ended` 或 `unknown`。X2D 的 `RUNNING` 可能仍在准备。 |
| `result`、`errorCode` | 结果取 `completed`、`terminated`、`failed`、`endedUnknown` 或 `null`。错误码为十进制整数或空值。首个无原因的 `FAILED` 暂留空，复查仍无原因才给 `endedUnknown`，若同单随后报告 50348044 则更新为 `terminated`。详见[判定依据](../versions/0.3.x-serve.md#v033)。 |
| `skippedObjectIds` | 已跳打印件编号数组。已确认无跳件为 `[]`，无法核实为 `null`。 |

同一活动单暂缺标题、盘号或跳件时，本次字段可以为空。再次提供标题或盘号时仍须与已核实的值一致。冲突时 `jobId` 和 `result` 为空。同单同盘结束时即使清单已清空，仍保留此前最后确认的跳件。X2D 未取得本单有效完整报告时，结束增量只能显示原始状态，`phase=unknown`、`result=null`。后续完整证据与增量矛盾时须复查。

设备在线也可能返回迟到的旧单报告。登记拒收时不发布旧单数据，已展示的 `job` 和 `progress` 一起置空，连接仍可为 `online`。下次有效读数重新发快照。无任务号的结束帧不能给出本机编号或结果。原单再次报告时，仍可核实结束或补全取消、故障原因。仅观测时间变化不会触发推送。

失联时 `job` 整体为 `null`，恢复后先收新快照。进入空闲时保留阶段和原始状态，清空任务标识及结果。改名保留观测，换机或变更连接配置使缓存失效。旧插件和 Moonraker 可提供原始状态或名称，未给阶段时返回 `unknown`，不能由宿主套用 X2D 码表。HTTP 单次查询保持原字段，远程不提供任务控制。

## 连接异常

`GET /api/v1/printers/{id}/connection` 直接返回如 `{"state":"online","error":null}` 的对象。尚未核实为 `unknown`，初次缺配置为 `unconfigured`，新报告有效为 `online`。失联转为 `reconnecting`，持续 30 秒转为 `offline`。明确异常为 `error`。无法通信时不再展示旧进度。以下省略订阅确认帧，演示短断和恢复，第一次失败会立即重试。

```jsonl
{"op":"subscribe","requestId":"3","subId":"screen","topics":["printer.connection","printer.progress"],"printerIds":["bb646f75-a8cf-4315-92f0-1cb8c933b8aa"]}
{"type":"snapshot","subId":"screen","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"connection":{"state":"online","error":null},"progress":{"observedAt":"2026-12-16T01:00:00Z","percent":30,"layer":6,"totalLayers":20,"remainingMinutes":10}}}
{"type":"update","subId":"screen","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"connection":{"state":"reconnecting","error":null},"progress":null}}
{"type":"snapshot","subId":"screen","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"connection":{"state":"online","error":null},"progress":{"observedAt":"2026-12-16T01:00:06Z","percent":30,"layer":6,"totalLayers":20,"remainingMinutes":10}}}
```

[0.3.2](../versions/0.3.x-serve.md#v032) 起，`connection.state` 为 `error` 时，`connection.error` 提供稳定的 `code` 和脱敏的 `message`。其余状态下 `error` 取 `null`。例如打印机拒绝登录时，可收到以下主题更新。

```json
{
  "type": "update",
  "subId": "screen",
  "printerId": "bb646f75-a8cf-4315-92f0-1cb8c933b8aa",
  "data": {
    "connection": {
      "state": "error",
      "error": {"code": "authenticationFailed", "message": "打印机拒绝登录，请核对访问码或 API Key。"}
    }
  }
}
```

拓竹遇到无效状态后仍等待同轮有效替代报告。连续两轮仅收到无效状态才报 `protocolError`。无关消息、保留帧和静默不构成协议错误。缺少可选探测接口的旧原生驱动，未分类的读取失败按通信中断重试，持续 30 秒未恢复转为 `offline`。已分类的认证、权限和证书错误仍每 30 秒复查。

错误码覆盖配置缺失或无效（`missingCredential`、`invalidConfiguration`）、登录或授权失败（`authenticationFailed`、`permissionDenied`）、证书校验失败（`certificateError`）、持续协议异常（`protocolError`）、驱动不可用（`driverUnavailable`）及原因未知（`unknown`）。首次登记仍待补齐必要资料的设备用 `unconfigured` 表示。本次运行已连通的设备丢失访问码则返回 `error` 和 `missingCredential`。客户端只按状态与错误码分支。

## 告警状态

订阅 `printer.alert`，按整份 `data.alert` 替换。失联或无兼容证据时为 `null`。`sources` 逐项返回 `source`、`coverage`、`observedAt`、`active` 和该来源最近一批确认解除的 `cleared`。增量省略来源时保留其时间。完整报告缺字段或畸形时标为 `partial`，未复核的活动项标为 `confirmed: false`。完整空清单才确认 HMS 全部解除。

每项有 `alertId`、`code`、`attr`、`firstObservedAt`、`observedAt`、`confirmed` 与 `clearedObservedAt`。设备未给出真实时间时 `occurredAt` 和 `clearedAt` 均为 `null`。以 ID 去重，已解除批次可重复出现在后续快照。换序和单纯观测时间变化不推送。拓竹 `print_error` 的两种已知取消码只参与任务判定。

## 部件状态

用 [PowerShell 客户端](../../scripts/serve-check.ps1) 的 `-Parts temperature,fans,lights,feeders,cameras` 选择主题。每项以 `observedAt`、`coverage` 和 `items` 组成，变化时整项替换。失联或无该主题读数返回 `null`。只收到增量时，未涉及的主题沿用原值及时间，重连后不复用旧读数。服务不向镜头订阅发送媒体或打印机取流地址。

从 0.4.2 起，`feeders.items` 的料槽只有在驱动报告唯一供料器包含关系时才带 `parentId`。该字段引用同一主题里的供料器实体 ID。客户端可继续显示归属未知的料槽。

```json
{"type":"update","subId":"screen","printerId":"bb646f75-a8cf-4315-92f0-1cb8c933b8aa","data":{"lights":{"observedAt":"2026-12-16T12:00:00.0000000+00:00","coverage":"complete","items":[{"id":"lights/chamber_light","type":"faber.light","values":{"node":"chamber_light","purpose":"chamber","mode":"on"}}]}}}
```

`id` 与 `inspect` 相同。`values` 中温区使用 `celsius`、`targetCelsius`，风扇使用 `speedPercent`、`forcedOff` 等可读字段。供料单元和料槽分列，料槽如 `ams-0/slot-0`，`occupied` 的 `null` 表示未知，`false` 表示空槽。另有 `material` 和 `color`。镜头如 `cameras/4`，以 `current`、`available`、`snapshot`、`live` 核对选择和能力。旧插件和 Moonraker 仅保留原先支持的主题读数。

<a id="camera-urls"></a>

## 相机 URL

[0.3.6 开发版](../versions/0.3.x-serve.md#v036)在镜头 `values` 里按能力给出同源相对 URL。镜头 `cameras/4` 的例子如下，其中 UUID 为登记 ID。镜头短名允许 1 至 128 个 ASCII 字母、数字、点、下划线或连字符，排除单独的 `.` 和 `..`。不能映射的镜头不生成 URL。

```json
{"current":true,"available":true,"snapshot":true,"live":true,"snapshotUrl":"/api/v1/printers/bb646f75-a8cf-4315-92f0-1cb8c933b8aa/cameras/4/snapshot","liveUrl":"/api/v1/printers/bb646f75-a8cf-4315-92f0-1cb8c933b8aa/cameras/4/live"}
```

每次 GET 都要带 `Authorization: Bearer CLIENT_TOKEN`，禁止查询参数。URL 没有独立时效，登记、镜头可用性和授权决定当前能否访问。撤销会中断该客户端的现有请求。响应禁止缓存。服务只读已保存的设备凭据，驱动复核所选镜头。打印机连接或凭据变化后重新发现能力再请求。

| 操作 | 响应 |
|---|---|
| `snapshot` | `video/h264`，一张含 SPS、PPS 的 Annex B 关键帧，`X-Observed-At` 为采集时间。每次单独请求驱动截图，限时 25 秒。可用 README 中的 FFmpeg 方法解码。 |
| `live` | `multipart/mixed`，用响应头的 boundary 和各部分的 Content-Length 分帧。每个视频部分为 `video/h264`，含 `X-Observed-At` 和 `X-Frame-Type: key` 或 `delta`。首次与中断恢复均从含参数集的关键帧开始。 |

使用支持 H.264 的客户端逐帧解码。浏览器客户端可在支持 WebCodecs 的安全上下文用 fetch 读取响应流，按上述边界与字节数组装独立视频帧，再交给 VideoDecoder。不能直接把带授权的 multipart URL 作为 video 标签的播放源。明文局域网和不同浏览器的解码支持仍需实测。

媒体中断后，已在播放的客户端会收到 `application/json` 部分 `{"state":"reconnecting"}`，最后画面应标成历史。服务每次失败后等待 2 秒再开新驱动会话。媒体恢复时重置解码器。打印机连接状态继续独立更新。HTTP 断开后客户端需重新 GET。

服务最多同时接受 32 个媒体请求、8 路不同实况，每路最多 8 位观看者。每位观看者缓冲 8 帧，溢出或单帧写入超过 5 秒时断开慢端。单次驱动读帧限时 25 秒，首次订阅等待可用关键帧最多 30 秒。初始失败或镜头不可用返回 503 `camera_unavailable`。超限返回 429 `camera_busy`，未授权返回 401，登记不存在返回 404。

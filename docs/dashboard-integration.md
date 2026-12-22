# Dashboard 第三方集成

Faber 0.4.6 随 CLI 提供整页嵌入、Web Components 和独立的浏览器 SDK。示例使用本机资源，无需 CDN、外网或前端构建工具。

## 运行独立宿主页

在仓库根目录使用与候选 CLI 对应的源码。示例的宿主地址为 `http://127.0.0.1:8790`，Faber 地址为 `http://127.0.0.1:8787`。更换端口时在 [host.js](../examples/dashboard-integration/host.js) 中同步 Faber 地址。

在一个 PowerShell 窗口启动 Faber。需要空白登记环境时，先设置独立的 `FABER_HOME`，后续的配对、客户端查询、撤权命令都使用同一个目录。

```powershell
$env:FABER_DASHBOARD_ORIGINS = 'http://127.0.0.1:8790'
faber serve --host 127.0.0.1 --port 8787
```

在另一个窗口启动独立的静态宿主。

```powershell
python -m http.server 8790 --bind 127.0.0.1 --directory examples/dashboard-integration
```

打开 `http://127.0.0.1:8790/`。先查看宿主提供的 68% 和温度样例，切换深色观察组件样式。服务登记了设备时，用两份配对码分别在组件区和 iframe 内配对。按实际目录运行授权管理命令。

```powershell
faber serve pair --client-name dashboard-widgets
faber serve pair --client-name dashboard-frame
faber serve clients
faber serve revoke --client-id <需要撤权的客户端 ID>
```

分别撤销组件和 iframe 的独立授权。被撤销的一端应清空状态和画面，并提示重新配对；另一端应继续更新。切回「使用宿主读数」时，独立组件应显示原示例，当前页面的组件不再请求状态或媒体。

## 嵌入整页

```html
<iframe src="http://127.0.0.1:8787/embed" title="Faber Dashboard"
        allow="fullscreen; screen-wake-lock" referrerpolicy="no-referrer"></iframe>
```

嵌入页隐藏品牌页眉和页脚，保留设备导航、主题设置、配对和常驻监看。配对码在 iframe 内输入，令牌只在当前嵌入页内存中使用，刷新或重新挂载需重新配对。原有根页面继续使用浏览器保存的授权。主题、相机策略和最近设备沿用站点原有偏好，第三方存储受限时按浏览器可用能力工作。宿主无需消息通道，嵌入页没有处理宿主发来的配对或令牌消息。

## 来源和授权

`FABER_DASHBOARD_ORIGINS` 在服务启动时读取。用逗号分隔浏览器序列化后的 HTTP(S) 来源，包含实际端口，省略默认端口和尾随斜杠。每个来源应由可信操作者控制，配置变更后停止并重新启动服务。路径、通配符、来源 `null` 和包含用户信息的地址会被拒绝。

- 未配置时，跨源浏览器 API 请求和 iframe 嵌入默认关闭。根页面始终禁止嵌入。`/embed` 用响应的 `frame-ancestors` 检查整条祖先链，遵循浏览器的 CSP 来源匹配规则，包括 HTTP 到 HTTPS 的安全升级规则。[CSP 来源规则](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Content-Security-Policy)
- API 对携带 `Origin` 的 HTTP 和 WebSocket 请求核对服务自身来源或所配置的确切来源。跨源 HTTP 通过 CORS 开放配对及授权读取。原生客户端仍按原协议认证。浏览器来源许可只允许发起请求，仍需一次性配对码和有效客户端授权。
- IPv6 地址需保留方括号，例如 `http://[::1]:8790` 可用于跨源 API 许可。整页嵌入优先用主机名配置宿主页来源，各浏览器对 CSP 中 IP 字面地址的支持存在差异。[CSP 主机匹配规则](https://www.w3.org/TR/CSP3/#match-hosts)
- 令牌通过 HTTP Authorization 和 WebSocket 认证帧发送，配对码通过 POST 请求体发送。组件和 SDK 不读凭据属性、不注册消息凭据入口、不写日志或浏览器存储。直接使用 SDK 时，宿主 JavaScript 属于信任范围，配对输入与会话应交由可信代码管理。
- `/sdk.js` 和 `/integration.js` 是无凭据的公开静态模块，可从服务导入或复制到宿主静态目录。内网明文 HTTP 的网络边界与 `faber serve` 相同，浏览器的混合内容、权限委派和本地网络访问策略仍适用。嵌入和 SDK 使用只读客户端授权，其范围覆盖服务公开的登记设备状态和媒体。

## SDK

`/sdk.js` 可独立加载，无需注册元素。类型可从[源码入口](../src/Faber.Dashboard/src/sdk.ts)引用。[读数模型](../src/Faber.Dashboard/src/client.ts)与 [服务协议](proposals/serve-api.md)使用相同字段。

```js
import { DashboardSession } from 'http://127.0.0.1:8787/sdk.js';

const session = await DashboardSession.pair(origin, codeFromInput, abortController.signal);
try {
    const [printer] = await session.printers();
    if (printer) {
        const stop = session.source(printer.id).watch(display => updateView(display));
        // 宿主卸载时调用 stop()。
    }
} catch (error) {
    session.close();
    throw error;
}
```

| 接口 | 行为 |
| --- | --- |
| `DashboardSession.pair(origin, code, signal)` | 兑换一次性配对码，返回内存会话。配对失败时拒绝 Promise。 |
| `new DashboardSession(origin, accessToken)` | 接收宿主已有的授权。构造和调用 `source` 均不会建立连接。 |
| `session.printers()` | 获取登记列表。详情只读取已经配对的设备。 |
| `session.source(printerId).watch(listener)` | 监听 `Display`，返回幂等的释放函数。一份会话为所有设备共享一条 socket，每台设备共享一个订阅，收到快照前没有设备读数。最后一个监听退出时取消订阅，最后一台设备退出时关闭连接。 |
| `session.state` / `statechange` | 状态为 `idle`、`connecting`、`ready`、`disconnected`、`unauthorized` 或 `closed`。断连时清除读数并重试，恢复后使用新快照。服务在撤权时中止连接，重新验证得到 401 时会话清除令牌并停止重试。 |
| `session.camera(printerId, lens, operation, signal)` | 已连接会话可显式获取 `snapshot` 或 `live` 响应。调用者负责消费和释放响应。使用相机组件时，由组件管理解码、界面和清理。 |
| `session.close()` | 清空读数、释放连接和媒体请求、停掉重试并丢弃本机会话。服务端撤销由 `faber serve revoke` 完成。 |

`Display.sample` 为读取到的 `Readings`。离线时使用 `loss` 指示服务或打印机中断。设备移除时 `removed` 为真。读取者应将每次通知当成完整的当前显示状态。自行解码媒体的宿主在收到中断通知时也应清除已经绘制的画面。

## 组件输入

```html
<script type="module" src="http://127.0.0.1:8787/integration.js"></script>

<faber-progress value="68"></faber-progress>
<faber-provider>
    <faber-printer printer-id="00000000-0000-0000-0000-000000000001">
        <faber-part kind="temperature" entity-id="bed"></faber-part>
        <faber-job></faber-job>
        <faber-media></faber-media>
    </faber-printer>
</faber-provider>
```

用 JavaScript 设置 `provider.session = session`，登记 ID 取自 `session.printers()`。多个设备各用一个 `faber-printer`，可组合为单机卡片、详情或多机总览。组件的 JS 属性不反射至 HTML。以下是公共接口。

| 元素 | 输入 | CSS Parts | 插槽 |
| --- | --- | --- | --- |
| `faber-value` | `value`、`unit`、`label` | `label`、`value` | `label` |
| `faber-progress` | `value`、`.sample` 或实时进度 | `dial`、`value` | |
| `faber-meter` | `value`、`label`、`.sample` 或实时进度 | `bar`、`value` | |
| `faber-state` | `kind="connection"` 或 `"job"`、`value`、`.sample` 或实时状态 | `status` | |
| `faber-job` / `faber-readings` | `.sample` 或实时连接、任务和进度 | `list`、`observed` | |
| `faber-part` | `kind`（`temperature`、`fans`、`lights`、`feeders`）、`entity-id`、`.sample` 或实时读数 | `reading` | |
| `faber-parts` | `.sample` 或实时部件和耗材 | `section`、`reading` | |
| `faber-alert-panel` | `.sample` 或实时告警 | | |
| `faber-media` | `.frame`（`ImageBitmap` 或空值）、`.context`（`{ source, camera }`）或设备上下文 | `picture`（宿主画面） | `empty` |
| `faber-provider` | `.session` | | 默认 |
| `faber-printer` | `printer-id` / `.printerId`、可选的 `.session` | | 默认 |

读数组件还可设置 `.feed = session.source(id)` 来替代设备上下文。设置 `.sample = readings` 进入直接供数模式，覆盖现有订阅。设置 `.sample = null` 清空直接读数，设置 `.sample = undefined` 恢复继承的订阅。可直接接收 `value` 的读数组件优先显示这个值，包括进度 0。直接设值的组件不会订阅。

`faber-media.frame = bitmap` 绘制宿主提供的位图，`null` 清屏并禁止自动取帧，`undefined` 恢复设备上下文。宿主负责取消自己的取帧任务并释放 `ImageBitmap`。组件离开文档时清除画面，直接供数重挂后须提供新帧。服务模式仅在存在设备上下文、镜头可用且会话有效时请求媒体。

## 主题接口

宿主可用 CSS 自定义属性设置组件配色和排版。设置宿主的 `color-scheme: light dark` 以跟随系统，或设成单个模式。整页 iframe 内的主题从 iframe 自身的「外观」切换。离线主题安装、变量全表和安全限制见 [0.4.5 主题系统](versions/0.4.x-dashboard.md#v045)。

```css
faber-printer { --faber-accent: #7545b6; --faber-track: #e3d2f2; --faber-font: system-ui; }
faber-progress::part(value) { color: var(--faber-accent); }
faber-part::part(reading) { border-width: 2px; }
```

组件常用变量包括 `--faber-text`、`--faber-muted`、`--faber-accent`、`--faber-track`、`--faber-border`、`--faber-font`、`--faber-focus`。相机和告警面板也读取适用的 `--faber-surface`、`--faber-space` 和 `--faber-radius`。部件和耗材颜色来自设备读数。表内列出的 Parts 和插槽是宿主可用的样式接口，内部标签和类名随实现演进。

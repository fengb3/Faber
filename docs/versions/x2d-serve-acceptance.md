# Faber 常驻服务 · X2D 验收

<a id="v030"></a>

[0.3.0 局域网 HTTP 双客户端验收](0.3.x-serve.md#x2d-http)保留原步骤。单独验收 0.3.0 时使用[对应源码](https://github.com/fengb3/Faber/tree/f0cf90c748957db1db8c08d51feab95c16cc2dcb)，该版本没有 WebSocket。

<a id="v031"></a>

## 0.3.1 · WebSocket 打印进度

**X2D 尚未实测。** 以下由现场操作者在受信网络执行。自动化只用临时登记、假凭据及回环打印机。[版本范围](0.3.x-serve.md#v031) · [协议和 JSON 示例](../proposals/serve-api.md#websocket-消息) · [验收客户端](../../scripts/serve-check.ps1)

### 构建和启动

准备一台已经登记 X2D 的 Windows x64 服务电脑，按[本地构建说明](../../README.md#打包和安装)安装工具。以下在该版源码根目录、PowerShell 7.4 以上执行。使用正常登记的同一 Windows 用户和登记目录。先确认没有另一实例运行。使用正在正常打印且进度会变化的任务，整个验收只读，不下发打印指令。

```powershell
git rev-parse HEAD
$env:FaberStrictBuild = 'true'
python -B scripts/publish_bundle.py --rid win-x64 --verify
if ($LASTEXITCODE) { throw '原生包检查失败' }
$dir = "./artifacts/x2d-031-$([guid]::NewGuid())"
Expand-Archive ./artifacts/release/win-x64/faber-0.3.1-win-x64.zip $dir
$cli = (Resolve-Path "$dir/faber.exe").Path
& $cli --version
& $cli serve status
$name = Read-Host 'X2D 已登记别名'
$id = (& $cli printer info --printerName $name | ConvertFrom-Json).id
if (-not $id) { throw '请检查登记目录和别名' }
$id
& $cli printer status --printerName $name
$ip = Read-Host '服务电脑受信局域网 IPv4 地址'
& $cli serve --host $ip --port 8787
& $cli serve status
```

版本应为 `0.3.1`，启动前 `running` 应为 `false`，启动后应为 `true` 且地址和端口正确。有其他实例时先停下验收，避免干扰。若只在本机演练，把地址填为 `127.0.0.1`，另记跨机验收未完成。HTTP 和 WS 明文传输，勿开放公网或使用不受信的链路。

### 配对和订阅

保留服务终端。在两个独立终端 A、B 各准备同版 `scripts/serve-check.ps1`，至少一端在另一台电脑上。在服务终端为每端分别生成一次性配对码，生成后 5 分钟内使用。逐端操作，先启动 A 再启动 B。

```powershell
& $cli serve pair --client-name x2d-031-A
& $cli serve pair --client-name x2d-031-B
```

A、B 分别执行以下命令，填入同一服务地址与上面的登记 UUID，按提示输入各自的码。不要把配对码或令牌放进命令行、URL 或录屏。脚本用配对结果查询主题目录，在连接内认证并订阅 `printer.progress`，令牌仅供本次进程重连使用。

```powershell
$ip = Read-Host '服务电脑 IPv4 地址'
$id = Read-Host 'X2D 登记 UUID'
pwsh -NoProfile -File ./scripts/serve-check.ps1 -Server "http://${ip}:8787" -PrinterId $id
```

### 操作与通过标准

每次输入一个字母并回车。每条连接在等待键盘或管道输入时也会持续接收并应答心跳，最多缓冲 64 条消息。`n` 按顺序显示下一次 `update`，最多等 120 秒。期间出现恢复 `snapshot` 时会先显示快照并继续等待真正的更新。长时间观察中请定期读取，队列溢出、超时或授权撤销时脚本退出，重新配对再试。空闲时没有变化不能算更新验收通过。

| 动作 | 通过标准 |
|---|---|
| A、B 启动 | 各自依次显示 `ready`、`subscribed`、`snapshot`。首份进度包含 UTC 观测时间、百分比、当前层、总层和剩余分钟。单项未报为 `null`。 |
| 两端反复输入 `n` | 用相同 `observedAt` 对齐至少两次共同的 `update`。核对全部进度字段相同，变化时整份替换。只有采样时间变化时没有更新。两端加入时刻不同，初始快照可能不同。 |
| 面板对照 | 同时记录机身进度、当前层、总层及剩余时间，按时间对齐。首层按机身读数核对。记录刷新延迟与缺测，持续不符或进度一直不可用需调查，不能判通过。 |
| A 输入 `u`，B 输入 `n`，待 B 有新进度后 A 输入 `s` | A 在 `unsubscribed` 前可能读到在途更新。确认后无旧更新，重新订阅依次收到 `subscribed` 和最新 `snapshot`。B 持续收到进度。 |
| A 输入 `d`，B 连续读到两次变化后 A 输入 `r` | A 清空旧连接的消息，重新认证、订阅，先得到当前快照，跳过断线期间的中间读数。B 保持原连接。 |
| 撤销 A，再让两端读取 | 在服务终端执行下方撤销命令。A 即使停在输入提示也应中止并退出，B 仍收到新的进度。 |

同机共享采集要同时核对双端观测时间和服务端采集次数。现场关闭其他监看程序，暂停 HTTP 状态查询。可在服务机用系统网络跟踪工具仅记录该服务进程到 X2D MQTT 端点的建连时间和次数。在任务稳定推进时分别记录 A 单端、A+B 双端、仅 B 和全部退出后各 60 秒。两端共存时采集频率应与单端相近，同机无并行采集，最后退出后不再发起读取。每 2 秒检查一次，有在途读取就跳过。连接失败重试或读数停滞时单独记录。只有相同进度不足以证明共享，缺少连接记录时把现场共享结论标为待核对。[自动化测试](../../tests/Faber.Tests/StateHubTests.cs)另用驱动调用计数核对同一轮读取次数。

### 撤销、清理和留证

服务终端查看授权。若存在同名旧授权，按本轮新增 ID 区分，只撤销本轮的 A、B。

```powershell
& $cli serve clients
$a = Read-Host '本轮 A 的 clientId'
& $cli serve revoke --client-id $a
# 此时核对 A 断开、B 仍可读取。随后在仍运行的客户端输入 q。
$b = Read-Host '本轮 B 的 clientId'
& $cli serve revoke --client-id $b
& $cli serve clients
& $cli serve stop
& $cli serve status
& $cli printer status --printerName $name
```

确认测试授权均已消失、服务停止、独立 CLI 仍可读。重试产生的额外测试授权也按 ID 清除。保留原打印机登记与凭据。留证只记录提交、包版本、系统、固件、客户端代号、观测时间、四项进度、面板差异、各阶段连接次数及逐项通过或待查结论。省略地址、设备名、序列号、登记和授权 UUID、任务文件名、配对码、令牌、打印机访问码及原始网络数据。

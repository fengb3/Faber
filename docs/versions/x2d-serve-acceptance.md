# Faber 常驻服务 · X2D 验收

> 以下配对、认证和撤销步骤仅适用于对应的 0.3.x 历史版本。当前开发版请用[只读共享和迁移说明](../../README.md#常驻服务)与[Dashboard 验收步骤](0.4.x-dashboard.md#v040)，使用同版脚本。

[0.3.0 HTTP](#v030) · [0.3.1 双端](#v031) · [0.3.2 连接](#v032) · [0.3.3 打印任务](#v033)

<a id="v030"></a>

[0.3.0 局域网 HTTP 双客户端验收](0.3.x-serve.md#x2d-http)保留原步骤。单独验收 0.3.0 时使用[对应源码](https://github.com/fengb3/Faber/tree/f0cf90c748957db1db8c08d51feab95c16cc2dcb)，该版本没有 WebSocket。

<a id="v031"></a>

## 0.3.1 · WebSocket 打印进度

复现本节请用 [0.3.1 系列合入点](https://github.com/fengb3/Faber/tree/f288e7bce6a27d0f5bbbe547c723aaaa3580db2c) 的源码和脚本。0.3.2 起零订阅也会采集，验收见 [v032](#v032)。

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

<a id="v032"></a>

## 0.3.2 · 打印机连接管理

**待 X2D 实机验收。** [版本与时序](0.3.x-serve.md#v032) · [连接报文](../proposals/serve-api.md#连接异常) · [双端客户端](../../scripts/serve-check.ps1)

### 准备独立测试实例

使用本版 PR 的固定提交、Windows x64、PowerShell 7.4+、[本地构建工具](../../README.md#打包和安装)和已允许 LAN 读取的 X2D。先在机旁确认打印机空闲，核对机身序列号、当前 IPv4 和访问码。准备两个客户端，至少一个在受信局域网的另一台电脑上。只有本机时把跨机检查留待补验。HTTP/WS 明文传输，仅在受信网络使用。全程关闭录屏、终端转录和命令跟踪。

用新开的普通权限终端在源码根目录执行以下命令。保留此终端到清理结束。不要复用常用的登记目录、服务端口或程序路径，不复制现有凭据文件。若日常服务也在监看同一台设备，记录这一情况，必要时改在空闲时段测试，不停止日常服务。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
git rev-parse HEAD
$env:FaberStrictBuild = 'true'
$env:FABER_BAMBU_ACCESS_CODE = $null
$env:FABER_MOONRAKER_API_KEY = $null
$lab = New-Item -ItemType Directory -Path (Join-Path $env:TEMP "faber-032-$([guid]::NewGuid())")
$env:FABER_HOME = Join-Path $lab.FullName home
python -B scripts/publish_bundle.py --rid win-x64 --verify
Expand-Archive ./artifacts/release/win-x64/faber-0.3.2-win-x64.zip (Join-Path $lab.FullName bin)
$cli = (Resolve-Path (Join-Path $lab.FullName bin/faber.exe)).Path
if ((& $cli --version) -ne '0.3.2') { throw '版本不符' }
if ((& $cli serve status | ConvertFrom-Json).running) { throw '已有服务，停止验收' }
$device = [ipaddress](Read-Host 'X2D 的 IPv4 地址')
$serial = Read-Host '机身序列号' -MaskInput
$ip = Read-Host '服务电脑受信局域网 IPv4 或 127.0.0.1'
$name = 'x2d-032'
$id = (& $cli printer register bambu --printerName $name --host $device | ConvertFrom-Json).id
if (-not $id) { throw '未取得临时登记 UUID' }
& $cli serve --host $ip --port 18787
& $cli serve status
$id
$cli
```

确认服务监听指定地址和端口。只在本机私下核对 PID、测试程序绝对路径和临时登记 UUID。此时尚未登记序列号和访问码。服务端分别执行以下两行，每次只生成一端的码，5 分钟内兑换。

```powershell
& $cli serve pair --client-name x2d-032-A
& $cli serve pair --client-name x2d-032-B
```

在 A、B 各自的终端用同版脚本执行下列命令，按提示隐藏输入对应配对码。

```powershell
$ip = Read-Host '服务电脑 IPv4'
$id = Read-Host '临时登记 UUID'
pwsh -NoProfile -File ./scripts/serve-check.ps1 -Server "http://${ip}:18787" -PrinterId $id -Connection
```

确认依次为 `ready`、`subscribed`、`snapshot`。用 `f` 逐帧读取更新或恢复快照，最长等待 120 秒。用 `h` 单独查询当前 HTTP 连接状态，不消费队列。两端及时读取，队列超过 64 帧或超时退出时重新配对。每个 `snapshot` 应同时含 `connection` 和 `progress`，更新只替换出现的键。若首帧为 `unknown`，继续读到确定结果。正常状态的 `error` 应为 `null`。

### 空闲时核对身份、访问码和无订阅采样

1. 两端核对 `unconfigured` 和 `progress:null`。服务终端执行下列命令，补录正确序列号和机身访问码。每次都用隐藏输入，操作后确认 UUID 不变。

```powershell
& $cli printer connection set --printerName $name --via lan --host $device --device-id $serial
& $cli printer auth set --printerName $name
if ((& $cli printer info --printerName $name | ConvertFrom-Json).id -ne $id) { throw '登记已变更' }
```

2. A、B 用 `f` 读到 `online` 新快照，`h` 结果一致。核对机身空闲、进度各字段和 UTC 观测时间。进度字段可缺测，收到新报告时进度对象仍有 `observedAt`。保持空闲至少 60 秒，值相同应保持静默，`h` 仍为 `online`。两端输入 `u` 取消订阅，等 60 秒后先用 `h`，再输入 `s`。应仍在线，首份进度时间应在零订阅期间刷新。可只统计测试 PID 到目标 TCP 8883 的连接时间与次数，比较零端、单端、双端各 60 秒，确认同机无并行监看。
3. 仅在空闲、允许错误登录且不会触发锁定时操作。先准备好正确码，服务每 30 秒复查一次，须在下次复查前修复或停止临时服务。用上面的 `printer auth set` 仅给临时登记输入一次错误访问码。两端见旧进度失效，经 `unknown` 到 `error`，错误码为 `authenticationFailed`。立即用同一命令输入正确码，不必重启服务或重订阅。应在下一轮扫描重新验证，收到带新时间的 `online` 完整快照。若固件只断开而未明确拒绝，记录实际状态，不能按认证通过。
4. 仅在空闲时验证身份不符。下列命令仅修改临时登记，换序列号会清除其凭据。错误序列号阶段在隐藏提示中只输入测试用假码。预期先为 `unconfigured`，补测试码后为 `error/certificateError`，不得出现旧进度或在线误报。随后还原真实序列号并隐藏输入正确码，核对原临时 UUID 和新快照。若无法核实地址仍属于目标 X2D，停止验收。

```powershell
& $cli printer connection set --printerName $name --via lan --host $device --device-id TEST032INVALID
```

**先停在这里。** A、B 都收到 `unconfigured`、`progress:null` 后，才单独执行下一行并隐藏输入假码。两次变更若落在同一轮扫描内，可能跳过中间状态。两端都核对 `certificateError` 后，才执行最后两行恢复。

```powershell
& $cli printer auth set --printerName $name   # 仅测试用假码
```

```powershell
& $cli printer connection set --printerName $name --via lan --host $device --device-id $serial
& $cli printer auth set --printerName $name   # 目标 X2D 的正确码
```

### 短断、空闲掉线与打印中掉线

仅在有本机管理员权限且允许临时出站规则时执行。在服务电脑另开管理员 PowerShell，只阻断**测试包的 faber.exe** 到这一台 X2D 的 TCP 8883，保留 18787 和其他程序的通信。不要断电、改打印机网络、关闭整机网络或防火墙。先在空闲阶段验证规则能自动撤销。无权限、已有同名规则或目标不明时跳过并记待验。

```powershell
$exe = (Resolve-Path (Read-Host '本轮临时 bin/faber.exe 的绝对路径')).Path
$target = [ipaddress](Read-Host '本轮 X2D IPv4')
$ruleLog = Join-Path (Split-Path $exe) 'faber032-rules.txt'
function Test-FaberReadInterruption([int]$Seconds) {
    $rule = "Faber032-$([guid]::NewGuid())"
    $rule
    # 创建前把完整名称留在本轮私有临时目录，异常退出后仍可找回。
    Add-Content -LiteralPath $ruleLog -Value $rule -ErrorAction Stop
    New-NetFirewallRule -Name $rule -DisplayName $rule -Direction Outbound -Action Block -Program $exe -Protocol TCP -RemoteAddress $target -RemotePort 8883 -ErrorAction Stop | Out-Null
    try {
        [DateTime]::UtcNow
        Start-Sleep -Seconds $Seconds
    } finally {
        Remove-NetFirewallRule -Name $rule -ErrorAction Stop
        [DateTime]::UtcNow
    }
}
Test-FaberReadInterruption 8
# 确认恢复后单独执行 Test-FaberReadInterruption 55，下次测试前也先确认规则已移除
```

| 阶段 | 操作和通过标准 |
|---|---|
| 空闲短断 | 先执行 8 秒一行。两端读到 `reconnecting` 与 `progress:null`，不进入 `offline`。恢复后同一订阅先收到完整 `online` 快照，观测时间更新。没命中探测时记录未覆盖，待稳定后再试。 |
| 空闲持续失联 | 在两端都恢复后执行 `Test-FaberReadInterruption 55`。首个失败清除读数，立即重试。自首次失败探测开始约 30 秒进入 `offline`，此时进度仍不可用，`h` 也为离线。放行后等待退避和在途超时结束，再核对两端新快照。 |
| 打印中持续失联 | 等操作者原本安排的独立打印稳定进行，确认已在机身本地执行、无文件传输或远程控制依赖，现场有人看护。先记录两端和面板进度，再执行 `Test-FaberReadInterruption 55`。面板应继续打印，客户端清空过期进度，不应推断任务结束。放行后两端首份恢复快照直接反映新进度、层数和剩余时间，与面板对齐，不回放中间进度。无合适任务时留待下次，不为验收开打、暂停或终止。 |
| 客户端重连 | 在稳定阶段 A 输入 `d`，B 保持连接。等进度变化后 A 输入 `r`，核对首帧为当前快照，B 不受影响。若另有已获准监看的模拟设备，同时确认它在 X2D 掉线期间仍有更新。 |

持续断线时后续等待间隔为 1、2、4、8、15、30 秒，封顶 30 秒。时间从每次失败返回后算，另计扫描和 X2D 单次最长 19 秒的读取时间。记录首次探测、失联、离线、放行和恢复时刻。以设备连接变化为准，客户端自身断线应另记。若出现意外，先恢复规则，回到机旁确认设备和任务情况。

### 复原和留证

在本机私下核查本次每个完整规则名。管理员终端异常退出后，重新打开管理员 PowerShell，从本轮临时包 `bin/faber032-rules.txt` 找回名称。若记录丢失，只用 `Get-NetFirewallRule -Name 'Faber032-*'` 列出候选，逐条核对。将下面的名称替换为选定的完整名称，只运行查询。

```powershell
$one = Get-NetFirewallRule -Name (Read-Host '本轮完整规则名') -ErrorAction Stop
$one | Select-Object Name, Direction, Action
$one | Get-NetFirewallApplicationFilter | Select-Object Program
$one | Get-NetFirewallAddressFilter | Select-Object RemoteAddress
$one | Get-NetFirewallPortFilter | Select-Object Protocol, RemotePort
```

仅在查到唯一规则，确认方向和动作为出站阻断、程序绝对路径为本轮临时包、目标为本轮 X2D 且端口为 TCP 8883 时，用 `Remove-NetFirewallRule -InputObject $one -ErrorAction Stop` 单独移除。禁止按前缀批量删除。按完整名称复查无残留后再清理临时包。普通服务终端确认临时登记已恢复正确序列号、正确访问码和在线状态。A、B 输入 `q`，在原服务终端执行以下清理。

```powershell
if ($env:FABER_HOME -ne (Join-Path $lab.FullName home)) { throw '已离开测试目录' }
if ((& $cli printer info --printerName $name | ConvertFrom-Json).id -ne $id) { throw '临时登记不匹配' }
& $cli serve clients
# 只处理本轮授权，含重试产生的新增 ID，每个执行一次
& $cli serve revoke --client-id (Read-Host '本轮要撤销的 clientId')
# 重复上行直到本轮授权清空
& $cli serve clients
& $cli serve stop
if ((& $cli serve status | ConvertFrom-Json).running) { throw '服务未停止' }
& $cli printer remove --printerName $name
& $cli printer list
```

确认临时登记已空、测试进程无新连接、日常服务和机身任务不受影响。关闭专用终端以还原环境，按本轮唯一路径清理临时目录。异常中断也要清理规则、临时授权和凭据。留证用提交 SHA、包版本、系统与固件、A/B 代号、UTC 时间线、状态和错误码、快照类型、进度四项、机身差异和各项通过或待查结论。禁止附原始报文、终端截图、网络包、文件名、地址、机器名、序列号、各类 UUID、配对码、令牌、访问码或凭据文件。

<a id="v033"></a>

## 0.3.3 · 打印任务状态

**待用户在 X2D 上验收。** 本版验证 Faber、Bambu Studio、机身面板三种发起方式。至少留出三次小打印的时间。服务只读，打印动作由机旁操作者逐项决定。设备故障、迟到取消码和断线换单用[自动回放](#v033-replay)，无需故意制造异常或改变网络规则。[结果依据](0.3.x-serve.md#v033) · [任务报文](../proposals/serve-api.md#任务状态)

### 现场记录注意事项

- 保留连接主题的实际 `state`、脱敏错误类别和各端接收时间。任务主题为空时单列任务不可用，不能把它当成连接主题的 `unknown`。分别记录最后有效样本、缺口首帧与第一份恢复快照。恢复时按原任务编号、名称、盘号和设备任务号重新核对。记录采样空白，不补推缺口中的暂停或恢复时刻。
- 新任务报告 0% 和多层任务的最后一层时，当前层以未知展示。记录首份有依据的当前层及出现时间。百分比、层数和任务身份分别核对，不用进度推定同单完成。
- 终止时分别记录发出、受理、同单首次停止及取消码的时刻。即使读回或订阅结果暂未确定，也不重发控制。保留 `endedUnknown` 到 `terminated` 的变化。仅当收到同单结束证据后，才记录终止结论。
- 只读对象查询失败时保留脱敏阶段、退出码及同期连接状态。镜头另记单帧 HTTP 状态、观测帧龄、解码结果和实况重连次数。不能从外层脚本断言判断是哪一环失败，也不能用截图可用证明直播连续。

### 准备与复用

- 复用 [0.3.2](#v032) 的环境检查、双端布置和清理方法。在本版固定提交下重新构建并使用同版脚本。可以在本版同时核对前版的进度、连接、订阅恢复和撤销，分开记录源码版本。不要接用旧服务、令牌或日常登记目录。
- Windows x64、PowerShell 7.4+、[构建工具](../../README.md#打包和安装)，两台受信客户端 A、B，至少一台通过受信局域网访问。只能本机双窗口时将跨机项标成待验。HTTP/WS 明文，关闭录屏、终端转录和跟踪。不要开放公网访问。
- 机旁确认设备空闲、允许 LAN 访问，核对地址、序列号、USB 空间及实际料槽。准备适配本机喷嘴、打印板和耗材的单盘单色双件 `.gcode.3mf`，左右形状可区分、独立打印、保留一件也能正常完成。预览切片路径和第一层，预留操作时间。USB 开打也可能挤出内置历史，提前保全需要的文件。每单前确认上一单已停止、取件并清盘。不要用曾拒绝暂停的裸 G-code 代验。
- 可复用 [0.2.0 双件测试设计](0.2.x-print-jobs.md#x2d-待补验项目)。Studio 必须实际发起，不能用 OrcaSlicer 替代。前版跳件后终止和本版跳件后完成是不同用例。

### 构建、启动和订阅

从本版 PR 的固定提交进入源码根目录，保留这个新开的普通权限服务终端直到清理完成。命令中的地址、路径、料槽及对象编号仅在现场核对。

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
git rev-parse HEAD
dotnet --version
$env:FaberStrictBuild = 'true'
$env:FABER_BAMBU_ACCESS_CODE = $null
$env:FABER_MOONRAKER_API_KEY = $null
$lab = New-Item -ItemType Directory -Path (Join-Path $env:TEMP "faber-033-$([guid]::NewGuid())")
$env:FABER_HOME = Join-Path $lab.FullName home
python -B scripts/publish_bundle.py --rid win-x64 --verify
Expand-Archive ./artifacts/release/win-x64/faber-0.3.3-win-x64.zip (Join-Path $lab.FullName bin)
$cli = (Resolve-Path (Join-Path $lab.FullName bin/faber.exe)).Path
if ((& $cli --version) -ne '0.3.3') { throw '版本不符' }
if ((& $cli serve status | ConvertFrom-Json).running) { throw '已有服务' }
$device = [ipaddress](Read-Host 'X2D IPv4')
$serial = Read-Host '机身序列号' -MaskInput
$ip = Read-Host '服务电脑受信 IPv4 或本机 127.0.0.1'
$name = 'x2d-033'
$id = (& $cli printer register bambu --printerName $name --host $device | ConvertFrom-Json).id
if (-not $id) { throw '未取得临时登记 UUID' }
& $cli printer connection set --printerName $name --via lan --host $device --device-id $serial
& $cli printer auth set --printerName $name
& $cli printer status --printerName $name
& $cli printer inspect --printerName $name --section storage
& $cli printer inspect --printerName $name --section feeders
& $cli serve --host $ip --port 18788
& $cli serve status
$id
```

按隐藏提示输入机身访问码。核对设备和监听地址，若端口占用请另选空闲端口并同步客户端。按 A、B 顺序单独执行，每次让对应端在 5 分钟内兑换后再生成下一份。

```powershell
& $cli serve pair --client-name x2d-033-A
& $cli serve pair --client-name x2d-033-B
```

A、B 各在同版源码根目录运行，按提示输入各自的配对码。

```powershell
$ip = Read-Host '服务电脑 IPv4'
$id = Read-Host '临时登记 UUID'
pwsh -NoProfile -File ./scripts/serve-check.ps1 -Server "http://${ip}:18788" -PrinterId $id -Connection -Job
```

预期依次收到 `ready`、`subscribed` 和含 `connection`、`progress`、`job` 的 `snapshot`。用 `f` 持续逐帧读取，等到在线。每个 `update` 只替换出现的主题。按 `h` 单查连接，`d` 断开，`r` 重连取得新快照。只见旧 `FINISH` 时 `result` 应为空。每单活动期间用服务终端的 `& $cli printer status --printerName $name` 对照两端和面板。不要把一次非零层数、100% 或命令受理当作结论。

### 三单实机步骤

**第一单 · Faber 正常完成。** 确认单盘为第 1 盘、只用切片耗材 1，并把真实已核对的完整料槽 ID 输入变量。使用含喷嘴预检修复的候选包时，先执行 `& $cli printer inspect --printerName $name --section toolheads`。逐一核对本盘实际使用的挤出机、口径和流量档与机身配置。未知或不符先停下查证，不要沿用旧切片或手动跳过告警。下列发送命令会实际开打，只执行一次。

```powershell
$file = (Resolve-Path (Read-Host '本次切片包路径')).Path
$slot = Read-Host '对应料槽 ID，例如 ams-0/slot-1'
$receipt = & $cli job send --printerName $name --file $file --storage usb --print --plate 1 --filament "1=$slot" | ConvertFrom-Json
if ($receipt.success -ne $true -or -not $receipt.jobId) { throw '发送未确认，请查面板，勿重发' }
$receipt.jobId
```

等设备报告本单的新 `deviceTaskId`。核实关联后，发送回执的 `$receipt.jobId`、独立 `printer status` 的 `jobId`、A 与 B 的 `job.jobId` **四者必须相等**。设备编号另行比对，回执里暂缺时等后续活动报告。核对两端任务名和盘号。若仍在准备，记录实际状态。漏采、无法关联或编号不符时保留待查，不重发。确认首层正常后让 B 输入 `d`，A 继续收进度。进度变化后 B 输入 `r`，应直接看到当前任务。保持两端在线，让打印自然完成。核对两件成品、同单 `FINISH`、`phase=ended` 和 `result=completed`。这是必验项。记录从最后活动报告到结束的时间线，`endedAt` 应为空。若直接回到空闲且漏采结束，记待复验。

**第二单 · 机身面板同名重打，暂停、继续和直接终止。** 面板选择第一单保存在 USB 的同一文件同一盘。核实设备新编号后，CLI、A、B 的活动 `jobId` 应彼此相同且与第一单不同，无旧结果和跳件。名称可能去掉后缀。每行命令分开执行，每步用面板和两端复查同一活动单后再继续。

```powershell
& $cli printer status --printerName $name
& $cli job pause --printerName $name
# 等面板和双端都确认 PAUSE / paused
& $cli job resume --printerName $name
# 确认 RUNNING / running 且恢复出料，操作者决定结束这次重打后才执行
& $cli job terminate --printerName $name
& $cli printer status --printerName $name
& $cli printer inspect --printerName $name --section errors
```

暂停、继续应保留同一编号。终止后面板确认停止，独立 CLI 的活动编号可清空。订阅保留同单结束关联。只有 `FAILED` 时先等新报告，原因仍不明时为 `endedUnknown`。若同单报告 50348044 则应变为 `terminated`。分别记录首次读回和后续帧，未采到取消码就保留未知，不重复终止。

**第三单 · Studio 开打，跳件后正常完成。** 清盘后在 Bambu Studio 直接发起双件任务，不执行 Faber 发送命令。核实设备新编号后，CLI、A、B 的活动 `jobId` 应彼此相同，且与前两单都不同。确认没有上单的结果和跳件，再按[选件图说明](0.2.x-print-jobs.md#还原打印件俯视轮廓)比对当前盘的清单、左右位置和编号。图不可信、归属不明、仅剩一件或已经换单时停止跳件测试。

```powershell
& $cli job objects --printerName $name
$object = [int](Read-Host '核实后要跳过的一件的编号')
& $cli printer status --printerName $name
# 复核同单，在安全阶段仅跳过这一件
& $cli job skip --printerName $name --object-id $object
& $cli job objects --printerName $name
```

对照实物、面板和两端。已确认无跳件时清单为 `[]`，无法核实时为 `null`。确认被跳件不再打印，另一件继续，双端 `skippedObjectIds` 包含所选编号。让剩余件自然完成，核对同单 `completed` 和已跳编号，不能把跳件记为整单终止。

<a id="v033-replay"></a>

### 回放、异常恢复与清理

在源码根目录用合成报告和回环复查失败、迟到码、换单和撤销。这条命令不需要打印机。

```powershell
dotnet test tests/Faber.Tests -c Release --filter 'FullyQualifiedName~JobMonitorTests|FullyQualifiedName~JobTrackingTests|FullyQualifiedName~Service_reuses_submission|FullyQualifiedName~Job_only_peers|FullyQualifiedName~Cancelled_probe_does_not_commit'
```

核对测试无失败、无跳过。以下反例只用模拟数据验证。

- 同号先见盘 1，再缺盘号，最后盘 2 结束，两端都不能报原单完成。缺标题后换标题、暂停时换盘同样不能沿用旧编号。
- 旧单完整报告接新单结束增量，或仅见 `FAILED` 增量后出现同单完整 `FINISH`，不能判成功。夹入异号或无号结束帧之后，原单仍可核对完成、迟到取消码或故障码。
- 新单已确认后旧探测才返回，或旧 CLI 读数晚写入，不能回滚新单。等待登记写锁时取消，不能留下新关联。验证同盘 `[3] → 缺测 → FINISH []` 最终保留 `[3]`，换单后清除。

若断开，先看面板和独立状态。服务采不到报告时任务和进度应置空，恢复后应先给当前快照。脚本等待超过 120 秒或队列满会退出，重新配对并记录新增授权。遇到发送结果不明、故障、证书异常或任务不符时停止后续命令，按设备提示处置，确认现场状态后再决定是否继续。不要为验证故障码制造故障。停止服务不会终止打印。

最后确认设备安全、任务已结束。撤销 A，核对 A 断开而 B 输入 `h` 仍在线，B 输入 `q`。在原服务终端仅清理本轮授权和登记，包含重试产生的授权。

```powershell
if ($env:FABER_HOME -ne (Join-Path $lab.FullName home)) { throw '已离开测试目录' }
if ((& $cli printer info --printerName $name | ConvertFrom-Json).id -ne $id) { throw '登记不匹配' }
& $cli serve clients
& $cli serve revoke --client-id (Read-Host '本轮 A 的 clientId')
# 核对 B 后执行下一行，每个剩余的本轮授权执行一次
& $cli serve revoke --client-id (Read-Host '本轮剩余 clientId')
& $cli serve clients
& $cli serve stop
if ((& $cli serve status | ConvertFrom-Json).running) { throw '服务未停止' }
& $cli printer remove --printerName $name
& $cli printer list
$lab.FullName
```

确认临时列表为空，再按显示的唯一路径清理本轮临时目录并关闭专用终端。中断时按实际完成的步骤清理，不操作日常登记、USB 文件或历史记录。留证仅记提交 SHA、系统、固件、来源、UTC 时间、A/B、用代号区分的任务与设备、盘号、阶段、结果、错误码、已跳编号、成品和面板差异、通过或待查项。文件名、地址、机器名、序列号、各类真实 ID、密钥、令牌、配对码、原始报文和截图不入记录。

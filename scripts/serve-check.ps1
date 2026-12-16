#requires -Version 7.4
param(
    [Parameter(Mandatory)][guid]$PrinterId,
    [uri]$Server = 'http://127.0.0.1:8787'
)
$ErrorActionPreference = 'Stop'
if ($Server.Scheme -ne 'http' -or $Server.UserInfo -or $Server.Query -or $Server.Fragment -or $Server.AbsolutePath -ne '/') {
    throw '请提供受信网络上的 http://主机:端口。'
}
$api = "$($Server.GetLeftPart([UriPartial]::Authority))/api/v1"
$events = [uri]($api.Replace('http://', 'ws://') + '/events')
$utf8 = [Text.Encoding]::UTF8
$socket = $null
$inputPipe = [Console]::IsInputRedirected

function Send-EventCommand([hashtable]$Command) {
    $bytes = $utf8.GetBytes(($Command | ConvertTo-Json -Compress))
    $limit = [Threading.CancellationTokenSource]::new(10000)
    try {
        $socket.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $limit.Token).GetAwaiter().GetResult() | Out-Null
    } finally { $limit.Dispose() }
}

function Receive-EventFrame([string]$Expected) {
    $limit = [Threading.CancellationTokenSource]::new(120000)
    $bytes = [byte[]]::new(16384)
    try {
        do {
            $size = 0
            do {
                if ($size -eq $bytes.Length) { throw '帧过长' }
                $segment = [ArraySegment[byte]]::new($bytes, $size, $bytes.Length - $size)
                $part = $socket.ReceiveAsync($segment, $limit.Token).GetAwaiter().GetResult()
                if ($part.MessageType -ne 'Text') { throw '连接已关闭' }
                $size += $part.Count
            } until ($part.EndOfMessage)
            $frame = $utf8.GetString($bytes, 0, $size) | ConvertFrom-Json -AsHashtable
            if ($frame.type -in 'snapshot', 'update') {
                if ($frame.printerId -ne $PrinterId.ToString() -or $frame.subId -ne 'screen') { throw '订阅不匹配' }
                [Console]::WriteLine((@{type=$frame.type; progress=$frame.data.progress} | ConvertTo-Json -Compress))
            } elseif ($frame.type -eq $Expected) {
                [Console]::WriteLine($frame.type)
            }
            if ($frame.type -eq $Expected -or ($Expected -eq 'update' -and $frame.type -eq 'snapshot')) { return }
            if ($Expected -ne 'unsubscribed' -or $frame.type -notin 'snapshot', 'update') { throw '响应不匹配' }
        } while ($true)
    } finally { $limit.Dispose() }
}

function Start-ProgressSubscription {
    Send-EventCommand @{op='subscribe'; requestId='2'; subId='screen'; topics=@('printer.progress'); printerIds=@($PrinterId.ToString())}
    Receive-EventFrame 'subscribed'
    Receive-EventFrame 'snapshot'
}

try {
    $code = if ($inputPipe) { [Console]::ReadLine() } else { Read-Host '一次性配对码' -MaskInput }
    $options = @{NoProxy=$true; MaximumRedirection=0; TimeoutSec=10}
    $grant = Invoke-RestMethod "$api/pair" -Method Post -Body (@{code=$code} | ConvertTo-Json) -ContentType 'application/json' @options
    $headers = @{Authorization="Bearer $($grant.accessToken)"}
    $topics = Invoke-RestMethod "$api/topics?printerId=$PrinterId" -Headers $headers @options
    if ('printer.progress' -notin $topics.items.topic) { throw '缺少进度主题' }
    $action = 'r'
    while ($true) {
        switch ($action) {
            'r' {
                if ($socket) { $socket.Dispose() }
                $socket = [Net.WebSockets.ClientWebSocket]::new()
                $socket.Options.Proxy = $null
                $limit = [Threading.CancellationTokenSource]::new(10000)
                try { $socket.ConnectAsync($events, $limit.Token).GetAwaiter().GetResult() | Out-Null }
                finally { $limit.Dispose() }
                Send-EventCommand @{op='auth'; requestId='1'; accessToken=$grant.accessToken}
                Receive-EventFrame 'ready'
                Start-ProgressSubscription
            }
            'n' { Receive-EventFrame 'update' }
            'u' {
                Send-EventCommand @{op='unsubscribe'; requestId='3'; subId='screen'}
                Receive-EventFrame 'unsubscribed'
            }
            's' { Start-ProgressSubscription }
            'd' { $socket.Dispose(); $socket = $null }
            'q' { return }
        }
        $action = if ($inputPipe) { [Console]::ReadLine() } else { Read-Host 'n 下一次更新 / u 取消 / s 订阅 / d 断开 / r 重连订阅 / q 退出' }
        if ($null -eq $action) { return }
    }
} catch {
    [Console]::Error.WriteLine('验收中断，请核对地址、配对、设备 ID、连接及命令顺序。等待更新最多 120 秒。')
    exit 1
} finally {
    if ($socket) { $socket.Dispose() }
}

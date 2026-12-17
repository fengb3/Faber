#requires -Version 7.4
param(
    [Parameter(Mandatory)][guid]$PrinterId,
    [uri]$Server = 'http://127.0.0.1:8787',
    [switch]$Connection,
    [switch]$Job,
    [switch]$Alert,
    [ValidateSet('temperature','fans','lights','feeders','cameras')][string[]]$Parts = @(),
    [switch]$TraceReady
)
$ErrorActionPreference = 'Stop'
$Parts = @($Parts | ForEach-Object { $_.ToLowerInvariant() } | Select-Object -Unique)
if ($Server.Scheme -ne 'http' -or $Server.UserInfo -or $Server.Query -or $Server.Fragment -or $Server.AbsolutePath -ne '/') {
    throw '请提供受信网络上的 http://主机:端口。'
}
$api = "$($Server.GetLeftPart([UriPartial]::Authority))/api/v1"
$events = [uri]($api.Replace('http://', 'ws://') + '/events')
$utf8 = [Text.Encoding]::UTF8
$socket = $null
$inbox = $null
$sequence = 0
$inputPipe = [Console]::IsInputRedirected

# The package smoke test opts into fixed markers only. No arguments or payloads.
function Write-ReadyStage([string]$Stage) {
    if ($TraceReady) { [Console]::WriteLine("@stage $Stage") }
}

# Keep exactly one ReceiveAsync pending even while the operator is reading the panel.
# The pump runs without a PowerShell runspace and owns only this connection's queue.
Write-ReadyStage 'compile'
Add-Type -TypeDefinition '
using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

public sealed class FaberEventInbox : IDisposable
{
    readonly ClientWebSocket socket;
    readonly Channel<string> frames = Channel.CreateBounded<string>(64);
    readonly Task pump;

    public FaberEventInbox(ClientWebSocket socket)
    {
        this.socket = socket;
        pump = PumpAsync();
    }

    async Task PumpAsync()
    {
        var buffer = new byte[16385];
        try
        {
            while (true)
            {
                int count = 0;
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(count), CancellationToken.None).ConfigureAwait(false);
                    count += part.Count;
                    if (part.MessageType != WebSocketMessageType.Text || count >= buffer.Length) return;
                } while (!part.EndOfMessage);
                if (!frames.Writer.TryWrite(Encoding.UTF8.GetString(buffer, 0, count))) return;
            }
        }
        catch (WebSocketException) { }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            frames.Writer.TryComplete();
            socket.Abort();
        }
    }

    public string Read(CancellationToken token) =>
        frames.Reader.ReadAsync(token).AsTask().GetAwaiter().GetResult();

    public string ReadAction()
    {
        var line = Task.Run(Console.ReadLine);
        if (Task.WhenAny(line, pump).GetAwaiter().GetResult() == pump)
            throw new InvalidOperationException();
        return line.GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        socket.Abort();
        pump.GetAwaiter().GetResult();
    }
}
'

function Send-EventCommand([hashtable]$Command) {
    $bytes = $utf8.GetBytes(($Command | ConvertTo-Json -Compress))
    $limit = [Threading.CancellationTokenSource]::new(10000)
    try {
        $socket.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $limit.Token).GetAwaiter().GetResult() | Out-Null
    } finally { $limit.Dispose() }
}

function Receive-EventFrame([string]$Expected, [string]$RequestId) {
    $limit = [Threading.CancellationTokenSource]::new(120000)
    try {
        do {
            $frame = $inbox.Read($limit.Token) | ConvertFrom-Json -AsHashtable
            if ($frame.type -cin 'snapshot', 'update') {
                if ($frame.printerId -ne $PrinterId.ToString() -or $frame.subId -cne 'screen') { throw '订阅不匹配' }
                $outputFrame = @{type=$frame.type}
                if ($frame.data.Contains('progress')) { $outputFrame.progress = $frame.data.progress }
                if ($Connection -and $frame.data.Contains('connection')) { $outputFrame.connection = $frame.data.connection }
                if ($Job -and $frame.data.Contains('job')) { $outputFrame.job = $frame.data.job }
                if ($Alert -and $frame.data.Contains('alert')) { $outputFrame.alert = $frame.data.alert }
                foreach ($part in $Parts) {
                    if ($frame.data.Contains($part)) { $outputFrame[$part] = $frame.data[$part] }
                }
                [Console]::WriteLine(($outputFrame | ConvertTo-Json -Depth 10 -Compress))
                if ($Expected -eq 'frame' -or $frame.type -ceq $Expected) { return }
                # Print recovery snapshots, but n must still observe a real update.
                if ($Expected -in 'update', 'unsubscribed') { continue }
                throw '数据顺序不匹配'
            }
            if ($frame.type -cne $Expected -or $frame.requestId -isnot [string] -or $frame.requestId -cne $RequestId) {
                throw '响应不匹配'
            }
            if ($Expected -eq 'ready') {
                if ($frame.clientId -ne $grant.clientId) { throw '授权不匹配' }
            } elseif ($frame.subId -cne 'screen') { throw '订阅不匹配' }
            [Console]::WriteLine($frame.type)
            return
        } while ($true)
    } finally { $limit.Dispose() }
}

function Start-ProgressSubscription {
    $request = (++$script:sequence).ToString()
    $selected = @('printer.progress')
    if ($Job) { $selected += 'printer.job' }
    foreach ($part in $Parts) { $selected += "printer.$part" }
    if ($Alert) { $selected += 'printer.alert' }
    if ($Connection) { $selected += 'printer.connection' }
    Send-EventCommand @{op='subscribe'; requestId=$request; subId='screen'; topics=$selected; printerIds=@($PrinterId.ToString())}
    Receive-EventFrame 'subscribed' $request
    Receive-EventFrame 'snapshot'
}

function Close-EventConnection {
    if ($inbox) { $inbox.Dispose(); $script:inbox = $null }
    if ($socket) { $socket.Dispose(); $script:socket = $null }
}

try {
    Write-ReadyStage 'input'
    $code = if ($inputPipe) { [Console]::ReadLine() } else { Read-Host '一次性配对码' -MaskInput }
    Write-ReadyStage 'pair'
    $options = @{NoProxy=$true; MaximumRedirection=0; TimeoutSec=10}
    $grant = Invoke-RestMethod "$api/pair" -Method Post -Body (@{code=$code} | ConvertTo-Json) -ContentType 'application/json' @options
    $headers = @{Authorization="Bearer $($grant.accessToken)"}
    Write-ReadyStage 'topics'
    $topics = Invoke-RestMethod "$api/topics?printerId=$PrinterId" -Headers $headers @options
    if ('printer.progress' -notin $topics.items.topic) { throw '缺少进度主题' }
    if ($Connection -and 'printer.connection' -notin $topics.items.topic) { throw '缺少连接主题' }
    if ($Job -and 'printer.job' -notin $topics.items.topic) { throw '缺少任务主题' }
    foreach ($part in $Parts) {
        if ("printer.$part" -notin $topics.items.topic) { throw "缺少部件主题 $part" }
    }
    if ($Alert -and 'printer.alert' -notin $topics.items.topic) { throw '缺少告警主题' }
    $action = 'r'
    while ($true) {
        switch ($action) {
            'r' {
                Write-ReadyStage 'upgrade'
                Close-EventConnection
                $socket = [Net.WebSockets.ClientWebSocket]::new()
                $socket.Options.Proxy = $null
                $limit = [Threading.CancellationTokenSource]::new(10000)
                try { $socket.ConnectAsync($events, $limit.Token).GetAwaiter().GetResult() | Out-Null }
                finally { $limit.Dispose() }
                Write-ReadyStage 'auth'
                $inbox = [FaberEventInbox]::new($socket)
                $request = (++$sequence).ToString()
                Send-EventCommand @{op='auth'; requestId=$request; accessToken=$grant.accessToken}
                Write-ReadyStage 'reply'
                Receive-EventFrame 'ready' $request
                Start-ProgressSubscription
            }
            'n' { Receive-EventFrame 'update' }
            'f' { Receive-EventFrame 'frame' }
            'h' {
                $reading = Invoke-RestMethod "$api/printers/$PrinterId/connection" -Headers $headers @options
                [Console]::WriteLine(($reading | ConvertTo-Json -Depth 4 -Compress))
            }
            'u' {
                $request = (++$sequence).ToString()
                Send-EventCommand @{op='unsubscribe'; requestId=$request; subId='screen'}
                Receive-EventFrame 'unsubscribed' $request
            }
            's' { Start-ProgressSubscription }
            'd' { Close-EventConnection }
            'q' { return }
        }
        if (-not $inputPipe) { [Console]::Write('f 下一帧 / h 连接查询 / n 下一次更新 / u 取消 / s 订阅 / d 断开 / r 重连订阅 / q 退出 > ') }
        $action = if ($inbox) { $inbox.ReadAction() } else { [Console]::ReadLine() }
        if ($null -eq $action) { return }
    }
} catch {
    [Console]::Error.WriteLine('验收中断，请核对地址、配对、设备 ID、连接及命令顺序。等待更新最多 120 秒。')
    exit 1
} finally {
    Close-EventConnection
}

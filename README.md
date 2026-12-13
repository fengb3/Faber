# Faber CLI

Faber CLI 可以在本机登记 3D 打印机，通过局域网查询部件、持续监看打印状态，并在支持的设备上截图和观看实况。每个平台的安装包均附带拓竹 LAN 和 Klipper / Moonraker 两个驱动，也可以安装第三方驱动。

本分支的目标版本为 **0.1.4**。[相机原始数据输出](docs/versions/0.1.x-printer-routes.md#v014)尚待实现。下方相机命令仍按 0.1.3 的实际行为说明。

## 从源码运行

使用 .NET 10 SDK 10.0.405 或更高的 10.0 补丁版本，以及本机的 [Native AOT 构建工具](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)。首次运行或测试会编译两个原生插件，后续构建复用未变化的产物。

向 `main` 提交 PR 时，**Code quality** 会构建解决方案并运行代码分析，任何警告都会使检查失败。原生插件和安装包的三平台验证可在 GitHub Actions 中手动运行 **Driver bundles**，其中裁剪和 AOT 编译警告同样会使验证失败。

### 拓竹 LAN

在仓库根目录运行以下命令。将地址和 `YOURSERIAL` 换成打印机的内网 IP 和机身序列号。`--prompt` 在登记时隐藏输入一次机身网络设置中的 LAN 访问码。

```powershell
dotnet run --project src/Faber.Cli -- printer register bambu --printerName home --host 192.168.1.40 --device-id YOURSERIAL --prompt
dotnet run --project src/Faber.Cli -- printer status --printerName home
```

电脑需要能访问打印机的 TCP 8883 端口。对于已经登记的设备，运行 `printer auth set --printerName home` 即可补录或更新访问码。脚本在运行 `printer register bambu` 或 `auth set` 前可以通过进程环境变量 `FABER_BAMBU_ACCESS_CODE` 提供访问码。保存成功后即可清除该变量。

`status` 优先读取该设备已保存的访问码。没有保存过访问码时，可通过上述环境变量完成本次查询。缺少两种来源时，命令立即返回错误。`status`、`rename` 和 `remove` 均无需终端输入。

### Klipper / Moonraker

```powershell
dotnet run --project src/Faber.Cli -- printer register moonraker --printerName klipper --host 192.168.1.41
dotnet run --project src/Faber.Cli -- printer status --printerName klipper --output json
```

`--host` 可填 IP 或主机名，默认连接 HTTP 7125 端口。也可填 `192.168.1.41:7126` 或 `https://klipper.local` 这样的服务根地址。Moonraker 使用地址查找设备，登记命令只需别名和地址。

受信任的客户端可直接查询。需要 API Key 时，可在登记时加 `--prompt`，或在设置 `FABER_MOONRAKER_API_KEY` 后运行 `printer auth set --printerName klipper` 保存。查询优先使用已保存的 Key，再读取环境变量。切换 Moonraker 的服务端点后，需要重新保存该端点对应的 Key。同一端点的等价写法会保留 Key。

Moonraker 会在 Klipper 上报层数和温度时填充相应字段。剩余时间 `remainingMinutes` 当前为 `null`。

### 状态输出

默认输出 JSON，支持 `--output markdown`。指定 `--printerName` 时返回单台设备的采集时间、来源、打印状态、任务名、进度、层数、预计剩余分钟以及喷嘴和热床温度。设备未上报的值为 `null`。单机查询失败时，错误信息写到标准错误，命令返回非零退出码。

省略设备名时，`faber printer status` 按别名返回所有登记，每项包含 `printerName`、`status` 和 `error`。没有登记时返回 `[]`。全部成功返回 0，有设备失败仍输出其余设备的结果，并返回 1。

从 0.1.2 起，`printer inspect` 默认只返回 `observedAt`、`availableSections` 和 `availableSectionsCoverage`，JSON 和 Markdown 使用相同字段。`complete` 表示已列出驱动确认的全部可查范围，`partial` 表示清单可能漏项。原先直接读取默认输出中 `entities` 的脚本需加 `--section`，每次查询一个范围。

```powershell
faber printer inspect --printerName home
faber printer inspect --printerName home --section toolheads
faber printer inspect --printerName home --section errors
```

单查返回 `observedAt`、`sections`、`entities` 和 `relations`。`sections` 中的 `complete` 表示已取得所查范围的清单或摘要，`partial` 表示只确认了部分信息，`unsupported` 表示驱动无法提供该范围。用 `--section feeders` 查看供料器，拓竹用户也可运行 `faber bambu ams list --printerName home --output markdown`。Moonraker 支持 `status` 和 `toolheads`。

拓竹新增 `temperatures`、`fans`、`chamber`、`lights`、`motion` 和 `errors`。`errors` 按来源列出设备上报的错误和 HMS 记录，查询失败仍通过命令的错误通道返回。HMS 的 `active` 表示设备仍在上报，可能包含面板不显示的内部项。已在一台 X2D 上读到完整清单并逐项查询，运动和报错数据仅部分可用。[查询范围、样本与验收](docs/versions/0.1.x-printer-routes.md#v012)

### 相机

先用 `inspect` 查看当前设备能提供哪些信息。已确认有相机时，`availableSections` 中会出现 `cameras`。用 `--section cameras` 查询镜头 ID、是否为当前源、能否截图或播放以及限制原因。

```powershell
faber printer inspect --printerName home --section cameras
faber printer camera snapshot --printerName home --save before.jpg
faber printer camera live --printerName home
```

`printer camera` 始终提供离线帮助。可直接执行上面的两个操作，驱动会重新检查本次连接的能力。省略 `--camera` 时由驱动选择镜头，也可传入查询结果中的完整 ID，例如 `--camera cameras/default`。ID 区分大小写。拓竹只读取当前实况源，切换镜头需在设备上完成。

| 查询结果 | 如何处理 |
|---|---|
| `complete` 且只有打印机根实体 | 已确认没有相机。该设备不能执行截图和实况。 |
| `unsupported` | 驱动未提供相机查询。随包的 Moonraker 驱动也未提供媒体操作。 |
| `partial` | 信息不足以确认完整清单。按已返回镜头的 `snapshot`、`live` 和 `reason` 判断可执行的操作。 |
| 镜头可见但操作受限 | 检查当前源、设备实况开关和权限。失败时命令输出中文原因，返回 1。 |

在拓竹打印机上启用局域网实况，并确保本机能访问 TCP 8883 和 322。当前支持 RTSPS 的 H.264 视频。截图需要本机的 `ffmpeg`，实况需要 `ffplay` 和图形桌面。请将所需工具所在的可信绝对目录加入 PATH，用 `ffmpeg -version` 或 `ffplay -version` 检查。工具单独安装。驱动验证设备身份，仅将视频通过标准输入交给媒体进程。

截图只新建 `.jpg` 或 `.jpeg` 文件，成功后返回 `cameraId`、`observedAt` 和 `save`。实况窗口按 q 或关窗正常退出。来源切换、实况关闭或连接中断时，拓竹驱动会停止本次操作。重新查询后再试。

### 持续监看

```powershell
faber printer watch --printerName home --output json
faber printer watch --printerName home --output markdown
```

`watch` 不需要相机或媒体工具。首次输出当前状态，随后显示进度、温度、告警或覆盖度的变化。JSON 模式每行是一份完整观测，字段与单查相同。Markdown 模式先显示时间和状态摘要。按 Ctrl+C 取消时退出码为 130。断开后需重新运行。

拓竹在一条 MQTT 连接上接收报告，告警解除依据同一会话中后续的有效清单判断。只有单次查询接口的驱动会在每次读取结束 2 秒后再次查询。Moonraker 可提供状态和摘要温度，`temperatures` 与 `errors` 标为 `unsupported`。两次采样间的短暂变化可能被遗漏。

## 当前可用命令

| 命令 | 用途 |
|---|---|
| `printer register bambu --printerName home --host <地址> [--device-id <序列号>] [--prompt]` | 登记打印机，保存环境变量或隐藏输入提供的访问码 |
| `printer register moonraker --printerName klipper --host <地址> [--prompt]` | 登记装有 Moonraker 的 Klipper 打印机，可选保存 API Key |
| `printer auth set --printerName home` | 为已有登记保存或更新访问码或 API Key |
| `printer list [--driver <驱动>]` | 列出本机登记，可按 `bambu` 或 `moonraker` 筛选 |
| `printer info --printerName home` | 查看别名、登记 ID、地址和机身序列号 |
| `printer connection set --printerName home --via lan --host <地址> [--device-id <序列号>]` | 更新地址或补录序列号 |
| `printer rename --printerName home --new-name bench` | 修改别名，保留登记 ID |
| `printer remove --printerName bench` | 清除该设备已保存的凭据并删除本机登记 |
| `printer status --printerName home` | 认证并读取当前状态 |
| `printer status` | 逐台查询登记，返回各自的状态或错误。任一台失败时，仍输出其他设备的结果，并返回非零退出码 |
| `printer inspect --printerName home [--section toolheads]` | 列出当前设备可查的范围。使用 `--section` 查看一个范围的详情 |
| `printer camera` | 显示截图、实况和查询镜头的帮助 |
| `printer camera snapshot --printerName home --save before.jpg [--camera <镜头ID>]` | 保存新截图 |
| `printer camera live --printerName home [--camera <镜头ID>]` | 前台播放所选镜头 |
| `printer watch --printerName home` | 持续监看进度、温度和告警 |
| `bambu ams list --printerName home` | 读取拓竹打印机报告的 AMS 和槽位 |
| `moonraker server-info --printerName klipper` | 读取 Moonraker 版本和 Klipper 连接状态 |

### 数据保存在何处

登记文件使用当前用户的本地应用数据目录，Windows 默认是 `%LOCALAPPDATA%\Faber\printers.json`。从不同工作目录运行 Faber 时共享这份登记。设置 `FABER_HOME` 可指定其他登记目录。文件中保存设备 ID、别名、驱动、连接方式、地址、序列号，以及是否已保存访问码的标记。

访问码和 API Key 单独保存在登记目录的 `credentials.json` 中，以设备登记 ID 为键。Faber 创建文件时将读写权限限制为当前用户。文件内容是明文，备份和分享时应将它视为密码文件。改别名会沿用原凭据，移除登记会删除对应的凭据。

从 0.1.0 升级时，原有打印机登记可继续使用。脚本中的 `printer add --driver bambu --via lan` 改为 `printer register bambu`，Moonraker 改为 `printer register moonraker`。保留别名和地址参数。此前将访问码保存在系统凭据库中的用户，可用 `printer auth set --printerName <别名>` 补录一次。

从 0.1.1 升级时，原先从默认 `printer inspect` 输出读取 `entities` 的脚本要加上 `--section toolheads` 或 `--section feeders`，按需分别查询。已有登记和凭据可继续使用。

从 0.1.2 升级时，现有登记与凭据可继续使用。`inspect` 可能多出 `cameras`，脚本请按名称读取。已在 Windows x64 用 0.1.2 的 Moonraker 插件验证单查兼容性。其他第三方插件请按各自版本核对，增加可选服务时使用与宿主匹配的 SDK 重新构建。

状态查询会验证拓竹的设备证书和机身序列号，并通过 MQTT 请求一份状态报告。证书来自 [Bambu Studio 的打印机 CA 集合](https://github.com/bambulab/BambuStudio/blob/master/resources/cert/printer.cer)。

## 打包和安装

下载或构建与平台对应的原生主包（`win-x64`、`linux-x64` 或 `osx-arm64`），将整个压缩包解压到同一目录。可执行文件和 `plugins/` 需保持相邻。在解压目录内，Windows 运行 `.\faber.exe printer --help`，Linux 和 macOS 运行 `./faber printer --help`。无需另行安装 .NET 运行时。升级时将新版本解压到新目录，切换可执行文件即可。已有登记和凭据保留在原处。

在对应平台从源码构建本地分发包，需要 Python 3、.NET 10 SDK 和 Native AOT 构建工具。在 Windows x64 上可运行下列命令。Linux 或 macOS 将 `win-x64` 换成本机 RID。

```powershell
dotnet test tests/Faber.Tests
python -B scripts/publish_bundle.py --rid win-x64 --verify
dotnet tool install Faber.Cli --version 0.1.4 --framework net10.0 --add-source ./artifacts/release/win-x64/packages --tool-path ./artifacts/tools
.\artifacts\tools\faber printer --help
```

脚本在 `artifacts/release/<rid>/` 输出 ZIP（Windows）或 tar.gz（Linux、macOS）。其中的 `packages/` 包含 `Faber.Sdk`、.NET tool 索引包 `Faber.Cli` 和对应的 `Faber.Cli.<rid>` 实现包。工具安装需要 .NET 10 SDK 和本机对应的实现包。三个平台的包进入同一包源后，`dotnet tool install Faber.Cli --framework net10.0` 会按平台选择实现包。在 Apple Silicon 上显式指定框架可避免 .NET 10 SDK 尝试从包源下载旧的 x64 启动器。已有安装使用 `dotnet tool update`。构建和验证不会向任何包源发布。

## 安装第三方驱动

将同一次发布的原生库、`*.supercli.json` 和随附依赖一起解压到 `~/.faber/plugins/<插件 ID>/`（Windows 为 `%USERPROFILE%\.faber\plugins\<插件 ID>\`）。如果设置了 `FABER_HOME`，则使用 `$FABER_HOME/plugins/<插件 ID>/`。只安装信任的插件，原生库以当前用户的权限运行。插件须匹配 Faber 的 RID 和 SDK 服务契约。

运行 `faber printer register --help` 可查看已安装插件提供的登记命令，运行 `faber --help` 可查看品牌命令。通用查询仍使用 `faber printer status --printerName <别名>`。更新或卸载时退出 Faber，替换或移除整个插件目录。插件缺失期间可以 `list`、`info`、`rename` 或 `remove` 原登记，装回兼容插件即可恢复查询。同一驱动 key 或命令不能在用户目录和随包目录中重复安装。

升级到 0.1.2 前，将每个现用的第三方插件目录整体移出 `plugins/`。服务指纹随 SDK 更新，第三方插件需引用 Faber.Sdk 0.1.2，为对应 RID 重新编译、发布，再将新版原生库、清单和随附依赖整套装回。已有登记和凭据可继续使用。

### 编写驱动

插件项目面向 `net10.0`，设置 `PublishAot=true`，引用 `Faber.Sdk` 0.1.4 和 `SuperCli.PluginSdk` 0.2.2。实现 `IPrinterDriver` 后，在 `SuperCli.PluginServices.Configure` 中注册客户端。以下代码用 `AcmeDriver` 演示 `acme/lan` 的按设备作用域注册。

```csharp
services.ImportService<ICurrentPrinter>();
services.ImportService<IPrinterCommandHost>();
services.AddScoped<AcmeDriver>();
services.ExportScoped<IPrinterDriver>(
    sp => sp.GetRequiredService<AcmeDriver>(), key: "acme/lan");
```

插件在 `printer register` 下提供自己的子命令，将别名、连接参数及是否提示输入凭据传给 `IPrinterCommandHost.RegisterAsync`。宿主负责登记和保存凭据。品牌命令通过构造函数接收 `IPrinterCommandHost` 和同一作用域中的 `AcmeDriver`，先调用 `SelectPrinter("acme/lan", printerName)` 绑定本次命令的设备。实际查询时，客户端调用 `ICurrentPrinter.GetTarget("acme/lan")` 取得目标，按需调用 `ReadCredential("acme/lan")`。用 `dotnet publish -c Release -r <rid>` 为各目标分别生成原生库和清单。可从 [Moonraker 注册入口](src/Faber.Drivers.Moonraker/Registration.cs)、[品牌命令](src/Faber.Drivers.Moonraker/MoonrakerCommands.cs)和 [SDK 组件示例](src/Faber.Sdk/README.md)开始。

## 后续版本

各版本的规划与进度见[项目路线图](ROADMAP.md)。0.1.x 的拟议命令和 X2D 验收步骤见[打印机路由](docs/versions/0.1.x-printer-routes.md)。

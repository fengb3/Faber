# Faber CLI

Faber 可以在本机登记拓竹打印机，记住每台的 LAN 访问码，并通过局域网读取实时状态。命令行使用 .NET 10 和 SuperCli。

## 从源码运行

在仓库根目录运行以下命令。将地址和 `YOURSERIAL` 换成打印机的内网 IP 和机身序列号。`--prompt` 在登记时隐藏输入一次机身网络设置中的 LAN 访问码。

```powershell
dotnet run --project src/Faber.Cli -- printer add --printerName home --driver bambu --via lan --host 192.168.1.40 --device-id YOURSERIAL --prompt
dotnet run --project src/Faber.Cli -- printer status --printerName home
```

电脑需要能访问打印机的 TCP 8883 端口。对于已经登记的设备，运行 `printer auth set --printerName home` 即可补录或更新访问码。脚本在运行 `add` 或 `auth set` 前可以通过进程环境变量 `FABER_BAMBU_ACCESS_CODE` 提供访问码。保存成功后即可清除该变量。

`status` 优先读取该设备已保存的访问码。没有保存过访问码时，可通过上述环境变量完成本次查询。缺少两种来源时，命令立即返回错误。`status`、`rename` 和 `remove` 均无需终端输入。

默认输出 JSON，支持 `--output markdown`。状态包含实际采集时间、来源 `lan`、打印状态、任务名、进度、层数、预计剩余分钟以及喷嘴和热床温度。设备未上报的值显示为 JSON `null`。查询失败时，错误信息写到标准错误，命令返回非零退出码。

## 本机登记

| 命令 | 用途 |
|---|---|
| `printer add --printerName home --driver bambu --via lan --host <地址> [--device-id <序列号>] [--prompt]` | 登记打印机，保存环境变量或隐藏输入提供的访问码 |
| `printer auth set --printerName home` | 为已有登记保存或更新访问码 |
| `printer list [--driver bambu]` | 列出本机登记 |
| `printer info --printerName home` | 查看别名、登记 ID、地址和机身序列号 |
| `printer connection set --printerName home --via lan --host <地址> [--device-id <序列号>]` | 更新地址或补录序列号 |
| `printer rename --printerName home --new-name bench` | 修改别名，保留登记 ID |
| `printer remove --printerName bench` | 清除该设备已保存的凭据并删除本机登记 |
| `printer status --printerName home` | 认证并读取当前状态 |

### 数据保存在何处

登记文件使用当前用户的本地应用数据目录，Windows 默认是 `%LOCALAPPDATA%\Faber\printers.json`。从不同工作目录运行 Faber 时共享这份登记。设置 `FABER_HOME` 可指定其他登记目录。文件中保存设备 ID、别名、驱动、连接方式、地址、序列号，以及是否已保存访问码的标记。

访问码单独保存在登记目录的 `credentials.json` 中，以设备登记 ID 为键。Faber 创建文件时将读写权限限制为当前用户。文件内容是明文，备份和分享时应将它视为密码文件。改别名会沿用原访问码，移除登记会删除对应的访问码。

原有打印机登记可继续使用。此前将访问码保存在系统凭据库中的用户，可用 `printer auth set --printerName <别名>` 补录一次。

状态查询会验证拓竹的设备证书和机身序列号，并通过 MQTT 请求一份状态报告。证书来自 [Bambu Studio 的打印机 CA 集合](https://github.com/bambulab/BambuStudio/blob/master/resources/cert/printer.cer)。

## 打包和安装

以下操作在仓库内生成 NuGet 工具包和可执行命令。

```powershell
dotnet test tests/Faber.Tests
dotnet pack src/Faber.Cli -c Release -o artifacts/packages
dotnet tool update Faber.Cli --version 0.1.0 --allow-downgrade --source ./artifacts/packages --tool-path ./artifacts/tools
.\artifacts\tools\faber.exe printer --help
```

完整候选命令及后续规划见[打印机路由稿](docs/printer-routes.md)和[路线图](ROADMAP.md)。

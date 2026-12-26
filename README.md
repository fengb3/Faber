# Faber CLI

[![GitHub Release](https://img.shields.io/github/v/release/fengb3/Faber?include_prereleases&label=Release&logo=github)](https://github.com/fengb3/Faber/releases)
[![NuGet](https://img.shields.io/nuget/vpre/Faber.Cli?logo=nuget&label=NuGet)](https://www.nuget.org/packages/Faber.Cli/0.2.0-rc.1)
[![npm](https://img.shields.io/npm/v/@fengb3/faber/rc?logo=npm&label=npm)](https://www.npmjs.com/package/@fengb3/faber)
[![PyPI](https://img.shields.io/pypi/v/faber-cli?logo=pypi&label=PyPI)](https://pypi.org/project/faber-cli/)
[![Code quality](https://img.shields.io/github/actions/workflow/status/fengb3/Faber/code-quality.yml?event=pull_request&label=Code%20quality)](https://github.com/fengb3/Faber/actions/workflows/code-quality.yml)
[![License](https://img.shields.io/badge/license-AGPL--3.0--only-blue)](LICENSE)

**Faber 是一款通过局域网查看和控制 3D 打印机的命令行工具。** 在终端里，你可以一次查看多台打印机的进度和温度，持续监看任务变化，或把切片文件发送到支持的打印机。默认输出 JSON，方便脚本处理。加上 `--output markdown` 可以直接阅读状态。

[安装](#安装) · [连接第一台打印机](#连接第一台打印机) · [发送与控制任务](#单机打印任务) · [命令速查](#当前可用命令) · [路线图](ROADMAP.md)

| 驱动插件 | 可以做什么 |
| --- | --- |
| 拓竹 Bambu LAN | 在 X2D 上查看状态、AMS 和相机画面，调节温度与风扇，发送切片、启动打印、暂停、继续、跳件或终止任务。[实机验证范围](docs/versions/0.2.x-print-jobs.md#x2d-真机验收清单) |
| Klipper / Moonraker | 只读查询打印状态、进度、温度和工具头信息，持续监看变化。 |

**0.5.0 尚未发布。** 该版本的核心不带驱动。使用本地候选包时，请先[安装所需插件](#安装驱动插件)。[常驻服务和 Dashboard](#常驻服务)已在源码中实现。要试用，请按[本地构建与安装](#打包和安装)操作。下列公开预览包仍为 0.2.0-rc.1。

## 安装

当前公开版本为 **0.2.0-rc.1 预览版**，支持 Windows x64、Linux x64 和 macOS Apple Silicon。以下四种方式任选一种，安装后都使用 `faber` 命令。

### 直接下载

无需安装 .NET、Node.js 或 Python。下载对应的原生包，用 [SHA256SUMS](https://github.com/fengb3/Faber/releases/download/v0.2.0-rc.1/SHA256SUMS) 核对文件，完整解压并保留可执行文件旁的 `plugins/` 目录。

| 平台 | 下载 | 在解压目录中验证 |
| --- | --- | --- |
| Windows x64 | [ZIP](https://github.com/fengb3/Faber/releases/download/v0.2.0-rc.1/faber-0.2.0-rc.1-win-x64.zip) | `.\faber.exe --version` |
| Linux x64 | [tar.gz](https://github.com/fengb3/Faber/releases/download/v0.2.0-rc.1/faber-0.2.0-rc.1-linux-x64.tar.gz) | `./faber --version` |
| macOS arm64 | [tar.gz](https://github.com/fengb3/Faber/releases/download/v0.2.0-rc.1/faber-0.2.0-rc.1-osx-arm64.tar.gz) | `./faber --version` |

将解压目录加入 `PATH`，或在下文中将 `faber` 换成表中的可执行文件路径。

> 预览版未做 Windows 发行者签名或 macOS Developer ID 签名与公证。系统可能阻止程序或驱动运行。请保留系统保护。SHA-256 可核对文件内容，不能证明发行者身份。

### .NET Tool · NuGet

使用 .NET 10 SDK。已全局安装时，将 `install` 换成 `update`。

```sh
dotnet tool install --global Faber.Cli --framework net10.0 --version 0.2.0-rc.1
```

### Node.js · npm

使用 Node.js 22 或更高版本。请保留可选依赖，主包会据此安装当前平台的原生程序。

```sh
npm install --global @fengb3/faber@0.2.0-rc.1 --include=optional
```

### Python · PyPI

使用 Python 3.9 或更高版本，建议在已激活的虚拟环境中安装。Linux wheel 要求 glibc 2.34 或更高版本，macOS wheel 要求 macOS 15 或更高版本。

```sh
python -m pip install faber-cli==0.2.0rc1
```

### 安装 Faber Agent Skill

[Faber Skill 0.2](skills/faber/SKILL.md) 可让 Agent 查询已登记的设备、[只读核对切片与机器](skills/faber/references/preflight.md)、[排查故障和 HMS 告警](skills/faber/references/diagnostics.md)、按授权处理单机任务和查看单帧画面。[分阶段计划与验证](docs/faber-skill.md)独立于 CLI 版本。

从含有此目录的本地仓库安装到当前项目，可用 [Vercel Skills CLI](https://github.com/vercel-labs/skills) 运行 `npx skills add ./skills/faber --skill faber --project`。仅在 Skill 合入默认分支后，有仓库读取权限的用户才能使用 `npx skills add fengb3/Faber --skill faber`。

安装 Skill 不会安装 Faber 或登记打印机。请先按上文任选一种方式安装 CLI。截图另需 Node.js 22+ 和 FFmpeg，详见[单帧截图](skills/faber/references/snapshot.md)。

### 安装驱动插件

0.2.0-rc.1 预览包已带两个驱动，可跳过此步。0.5.0 开发版默认从 [fengb3/Faber 的 GitHub Releases](https://github.com/fengb3/Faber/releases) 按短名查找兼容插件。**目前公开预发布没有 `catalog.json`**，以下在线命令会返回 `catalog_unavailable`。目录发布后无需预先配源。现在可[自行构建](docs/plugin-install.md#本地构建)，将可信清单和 ZIP 放在同一目录，运行 `faber plugin source ./feed/catalog.json` 后使用相同命令。

```sh
faber plugin search bambu
faber plugin install bambu
# 使用 Klipper 时安装 Moonraker
faber plugin install moonraker
faber plugin list
faber printer register --help
```

从旧版升级时先停服务、备份登记与凭据，把新核心解压到新目录，沿用原用户或原 `FABER_HOME`。兼容的手装驱动会显示为 `unmanaged`。迁移到托管安装前，请把同一驱动的旧文件整套移出搜索目录。用 `plugin source --reset` 清除已保存的源。只有显式搜索、安装和更新会访问在线插件源，`--offline` 限定只读本机源。参见[可信 HTTPS 源、离线安装与迁移](docs/plugin-install.md)。

## 连接第一台打印机

先运行 `faber --version` 和 `faber printer --help` 检查安装，无需连接设备。然后按打印机类型选择下面一组命令。登记只需做一次，后续用别名即可查询。

### 拓竹 LAN

将地址和 `YOURSERIAL` 换成打印机的内网 IP 和机身序列号。`--prompt` 在登记时隐藏输入一次机身网络设置中的 LAN 访问码。

```powershell
faber printer register bambu --printerName home --host 192.168.1.40 --device-id YOURSERIAL --prompt
faber printer status --printerName home
```

电脑需要能访问打印机的 TCP 8883 端口。对于已经登记的设备，运行 `printer auth set --printerName home` 即可补录或更新访问码。脚本在运行 `printer register bambu` 或 `auth set` 前可以通过进程环境变量 `FABER_BAMBU_ACCESS_CODE` 提供访问码。保存成功后即可清除该变量。

`status` 优先读取该设备已保存的访问码。没有保存过访问码时，可通过上述环境变量完成本次查询。缺少两种来源时，命令立即返回错误。`status`、`rename` 和 `remove` 均无需终端输入。

### Klipper / Moonraker

```powershell
faber printer register moonraker --printerName klipper --host 192.168.1.41
faber printer status --printerName klipper --output json
```

`--host` 可填 IP 或主机名，默认连接 HTTP 7125 端口。也可填 `192.168.1.41:7126` 或 `https://klipper.local` 这样的服务根地址。Moonraker 使用地址查找设备，登记命令只需别名和地址。

受信任的客户端可直接查询。需要 API Key 时，可在登记时加 `--prompt`，或在设置 `FABER_MOONRAKER_API_KEY` 后运行 `printer auth set --printerName klipper` 保存。查询优先使用已保存的 Key，再读取环境变量。切换 Moonraker 的服务端点后，需要重新保存该端点对应的 Key。同一端点的等价写法会保留 Key。

Moonraker 会在 Klipper 上报层数和温度时填充相应字段。剩余时间 `remainingMinutes` 当前为 `null`。

## 查询与控制

```sh
# 一次查看所有已登记的打印机
faber printer status --output markdown

# 持续监看一台打印机，按 Ctrl+C 退出
faber printer watch --printerName home --output markdown
```

下文以 `home` 为例，请换成你登记的别名。[发送切片](#单机打印任务)时默认只传文件，显式添加 `--print` 才会请求开打。

### 状态输出

默认输出 JSON，支持 `--output markdown`。指定 `--printerName` 时返回单台设备的采集时间、来源、打印状态、任务名、进度、层数、预计剩余分钟以及喷嘴和热床温度。设备未上报的值为 `null`。单机查询失败时，错误信息写到标准错误，命令返回非零退出码。

省略设备名时，`faber printer status` 按别名返回所有登记，每项包含 `printerName`、`status` 和 `error`。没有登记时返回 `[]`。全部成功返回 0，有设备失败仍输出其余设备的结果，并返回 1。

从 0.1.2 起，`printer inspect` 默认只返回 `observedAt`、`availableSections` 和 `availableSectionsCoverage`，JSON 和 Markdown 使用相同字段。`complete` 表示已列出驱动确认的全部可查范围，`partial` 表示清单可能漏项。原先直接读取默认输出中 `entities` 的脚本需加 `--section`，每次查询一个范围。

```powershell
faber printer inspect --printerName home
faber printer inspect --printerName home --section toolheads
faber printer inspect --printerName home --section errors
```

部件单查返回 `observedAt`、`sections`、`entities` 和 `relations`。`sections` 中的 `complete` 表示已取得所查范围的清单或摘要，`partial` 表示只确认了部分信息，`unsupported` 表示驱动无法提供该范围。用 `--section feeders` 查看供料器，拓竹用户也可运行 `faber bambu ams list --printerName home --output markdown`。Moonraker 支持 `status` 和 `toolheads`。

拓竹 `toolheads` 保留原有 `faber.nozzle` 和温度组件，另在每个已列出的喷嘴上提供 `bambu.nozzle`。查看 `extruderId`（当前绑定）、`diameterMm`、`typeCode`、`material` 和 `flowType`。例如 `HH01` 代表硬化钢、高流量。字段未知时为 `null`。清单完整也可能缺少规格。两种口径证据冲突时 `conflict=true`，请核对 `reportedDiameterMm`、`typeDiameterMm` 和机身设置。不要按清单顺序推断左右或将整机读数套用到两头。[字段和映射依据](src/Faber.Drivers.Bambu/hardware-reports.md#nozzle-specs)

拓竹新增 `temperatures`、`fans`、`chamber`、`lights`、`motion` 和 `errors`。`errors` 按来源列出设备上报的错误和 HMS 记录，查询失败仍通过命令的错误通道返回。HMS 的 `active` 表示设备仍在上报，可能包含面板不显示的内部项。已在一台 X2D 上读到完整清单并逐项查询，运动和报错数据仅部分可用。[查询范围、样本与验收](docs/versions/0.1.x-printer-routes.md#v012)

### 单机打印任务

从 0.1.5 升级后可沿用原有登记和凭据。第三方驱动要提供任务命令，请引用 Faber.Sdk 0.2.0，按目标平台重新构建，并一起替换原生库和清单。X2D 使用 MQTT/TLS 8883 查询状态和发送控制，通过 TLS 6000 探测存储、传输文件和读取当前工程。Moonraker 提供只读查询。

```powershell
faber printer inspect --printerName home --section storage
faber printer inspect --printerName home --section feeders
faber printer inspect --printerName home --section print-options

faber job send --printerName home --file ./parts.gcode.3mf
faber job send --printerName home --file ./parts.gcode.3mf --print --plate 2 --filament 1=ams-0/slot-1 --filament 2=ams-0/slot-0
```

第一条发送命令只传文件。X2D 默认存到 USB，支持 `.gcode.3mf` 和 `.gcode`。内置历史区只开放切片包存储，写入可能挤出旧记录，使用 USB 开打也可能更新内置历史。驱动按完整路径回读校验，同内容复用，不同内容保留原件并在复合扩展名前加序号。

开打时，单盘自动选择，多盘用 `--plate`。每种实际使用的切片耗材都要指定完整料槽 ID。材质、颜色或占用情况未知时无法开打。只放宽本次已知颜色差异可加 `--allow-color-mismatch`。X2D 额外开打选项目前仅用于切片包。裸 G-code 需要 Studio 的机型、实际使用的耗材编号、材质、颜色及打印路径。

部分 Bambu Studio 切片包的盘级机型编号为空。这时 Faber 会查验项目配置和所选盘的 G-code，两者均须明确指向 X2D，并且所用耗材的编号、材质和颜色须一致。

X2D 的 `job send --print` 在上传前及发送启动指令前，都会将所选盘实际使用的每个挤出机对应的喷嘴口径、流量档与设备报告比较。切片包和裸 G-code 需要 Studio 写入用料到喷嘴的映射、物理挤出机映射和规格。缺失、冲突、无法确定绑定或规格不同都会阻止开打，颜色豁免不适用。请按机身实际配置重新切片。若在第二次核对时失败，文件可能已存入 USB，请先核对现场。省略 `--print` 仍只传文件，不做喷嘴匹配。

`job defaults --printerName home` 查看该机默认值，用 `--storage usb` 和可重复的 `--option 名称=值` 保存，用 `--clear` 清除。选项按本次命令、该机配置、驱动默认值的顺序逐项取值。可设置的名称、值和当前限制以 `print-options` 为准。存储详情的 `writable` 和 `printable` 列出已支持的后缀，其余组合的能力待核实。

发送回执的 `success` 为 `true`、`false` 或 `null`（发出后结果未知）。加 `--print` 时成功表示设备接受了开打请求。每次发送都有独立 `jobId`，只传文件或尚未核实设备编号时 `deviceTaskId` 为空。用 `printer status` 和 `watch` 查看设备报告及任务关联。切片包开打标题带本次发送编号，便于后续进程核对延迟到达的设备编号。

```powershell
faber job objects --printerName home
faber job skip --printerName home --object-id 444
faber job pause --printerName home
faber job resume --printerName home
faber job terminate --printerName home
```

这些命令直接操作所选打印机的当前任务。本轮实测的外部任务由机身面板和 OrcaSlicer 发起。跳件使用当前盘的对象标识，需要保留至少一件。若 `image` 可用，按原分辨率解码其 `pngBase64`，左上角为原点，背景编号为 0。裸 G-code 任务无法核实设备缓存清单的归属。暂停、继续、跳件和终止的回执与后续状态读回分别报告。[0.2.0 范围与真机验收](docs/versions/0.2.x-print-jobs.md#v020)

X2D 固件 `01.03.00.00` 在本次裸 G-code 试打中拒绝了暂停请求。若遇到“打印机拒绝”，用 `faber printer inspect --printerName home --section errors` 查看设备错误，并用 `printer status` 确认打印是否仍在继续。错误码 `84066322`（`0502C012`）表示当前任务无法暂停。

`outcome=accepted` 只表示设备已受理请求。判断控制是否生效时，请区分以下读回结果。

| 结果 | 含义 |
|---|---|
| `readback=null` | 等待期间未取得可用读回。 |
| `readback.matches=false` | 有读回，当时的状态尚未符合预期。 |
| `readback.matches=null` | 有读回，但无法判断是否生效。例如跳件后缺少可用的已跳清单，或[无法核实清单归属](docs/versions/0.2.x-print-jobs.md#external-jobs)。 |
| `readback.matches=true` | 读回结果与请求相符。 |

X2D 受理跳件后，若任务、盘号、工程路径或本次连接内的工程修订号发生变化，驱动保留 `accepted`，并在读回时返回 `readback.matches=null`。即使换盘后又切回，已跳清单里也有同一对象编号，仍无法确认原盘跳件成功。

X2D 终止命令的 `accepted` 只表示受理。读回先等最多 5 秒。若同单先报 `FAILED` 且取消码为 0 或缺失，驱动在原连接上从这次报告起再观察最多 5 秒，总时限仍为 25 秒。只发一次控制，不补发请求。读到同单 `FAILED` 与 `0300400C` 才确认本次终止。报告中途换任务、改名或换盘后，即使切回，也不能确认归属。起初缺失的名称、盘号和文件路径从首次读到时开始比对，不能代替设备任务号。盘号与盘内路径冲突，或已读到明确故障停止时，后续取消码也不能确认本次终止。

X2D 多层任务在准备或运行中同时报告 0% 与最后一层时，当前层暂列为 `null`。总层数和原始百分比仍可用，等新的层数报告再显示当前层。

先用 `printer status` 核对是否仍是同一单。跳件时再用 `job objects` 核对盘号、对象和已跳清单，终止后用 `printer inspect --section errors` 核对取消码。查询时都要指定 `--printerName`。不要因读回滞后或归属不明就重复发送控制请求。

### 部件设置和一次性动作

从 0.1.4 升级后可继续使用已有登记和凭据。单查某个范围时，部件可能多出 `faber.controls` 组件。按组件类型读取 `payload.properties` 和 `payload.actions`，用所在实体的完整 `id` 指定目标。请先检查 `available`、限制原因 `reason`、单位、范围、步长和允许值。打印机状态可能变化，驱动会在发送前重新检查。

下面以当前允许手调的左风扇为例。第二条命令会实际请求调速，请在确认目标和允许值后执行。

```powershell
faber printer inspect --printerName home --section fans
faber printer set --printerName home --target fans/left --property speedPercent --value 30
faber printer inspect --printerName home --section fans
```

| 单查范围 | 可用操作 |
|---|---|
| `temperatures` | 用 `targetCelsius` 设置热床或已确认绑定的单个喷嘴的目标温度。 |
| `chamber` | 空闲时用 `mode` 切换 `heating` 或 `cooling`。加热模式下按允许值设置 `targetCelsius`。 |
| `fans` | 用 `speedPercent` 调整当前可手调的风扇。切换舱温模式后重新查询。 |
| `lights` | 对可控舱灯用 `mode` 设置 `on` 或 `off`。 |
| `motion` | 用动作 `jog` 和参数 `deltaMm` 点动所选轴。方向与单次位移见动作说明。 |

**点动前请在机旁核对方向和剩余行程。** 仅在设备声明支持点动、确认空闲且所选轴已归零时可用。驱动不会自动归零。若 `position` 未知，需现场确认实际位移。可先运行 `faber printer inspect --printerName home --section motion`，再参照[点动示例和验收步骤](docs/versions/0.1.x-printer-routes.md#v015-examples)。

默认返回 JSON。正常收到 `accepted` 回执时写标准输出，退出码为 0。检查 `readback.actual`、`matches` 和 `observedAt` 核对新报告。温度比较的是目标值，风扇比较的是百分比档位。首次读回可能仍是旧值或调速中的中间值。拓竹驱动会在同一连接等后续更新，风扇最多再等 10 秒，其他设置最多 2 秒，总时限 20 秒。读回仍未匹配时，先用 `inspect` 复查。

**温度目标匹配不代表已经到温。** 用 `printer inspect --printerName home --section temperatures` 对照 `targetCelsius` 和 `celsius`。目标设为 0 表示关闭加热，喷嘴仍可能短暂升温。[X2D 高温实测](docs/versions/0.1.x-printer-routes.md#v015-thermal)中，两只喷嘴先后达到 150°C，舱温设为 60°C 后实际最高读到 37°C。

`notSent`（驱动未发送）、`rejected`（打印机拒绝）和 `unknown`（执行结果未知）写标准错误，退出码为 1。可用 `source`、`command` 和 `fields` 核对来源、命令和原始回码。取消等待或驱动清理失败时也会向标准错误报告已知结果，退出码分别为 130 或 1。**结果未知或等待中断时，请先核对设备，避免重复执行。** 只读驱动（包括 Moonraker）不下发控制指令。

### 相机

**从 0.1.3 升级时**，请从 `snapshot` 命令中删除 `--save before.jpg`，改用重定向或管道。脚本也要停止读取 JPEG 保存回执。`live` 不再自动打开播放器。两条命令均无需安装媒体工具，已有登记和凭据可继续使用。旧相机插件仍可提供查询，取流需更新到支持原始数据的驱动。

`snapshot` 向标准输出写入一个新采集的 H.264 Annex B 访问单元，包含 SPS、PPS 和完整的 IDR 关键帧。`live` 从同样的关键帧开始，连续输出同一镜头的数据。每帧最多 8 MiB。单帧写入超过 20 秒时命令会停止并报错。数据中没有音频、容器、时间戳或 JSON。修改文件扩展名无法将它转为 JPEG。

在 Bash 等保留原始字节的 shell 中，可直接保存单帧。需要 JPEG 或播放时，再单独安装并接入自己选择的工具。下例使用已登记的打印机别名 `home`。

```sh
faber printer camera snapshot --printerName home > frame.h264
faber printer camera snapshot --printerName home | ffmpeg -n -f h264 -i pipe:0 -frames:v 1 photo.jpg
faber printer camera live --printerName home | ffplay -f h264 -i pipe:0
```

在 Windows 上使用 PowerShell 时，可用 `cmd /d /c` 执行整条命令。特别是播放器或解码器会提前退出时，建议让两个进程直接连接，避免 PowerShell 转送数据时报告断管。

```powershell
cmd /d /c 'faber printer camera snapshot --printerName home > frame.h264'
cmd /d /c 'faber printer camera live --printerName home | ffplay -f h264 -i pipe:0'
```

请用新文件名。即使命令失败，shell 的 `>` 也可能已创建或清空文件。两条命令拒绝直接向终端写入二进制数据，也不接受 `--output`。中文诊断写到标准错误，请勿将它合并到媒体管道。自动化脚本应分别检查发送端和接收端的退出状态，接收端负责解码并确认画面有效。

| Faber 退出码 | 含义 |
|---|---|
| 0 | 单帧已完整写出，或实况至少写完首帧后接收端关闭了管道。 |
| 1 | 取流失败、来源变化、首帧写完前断管或写入出错。写入中断时应丢弃不完整的输出。 |
| 130 | 用户按 Ctrl+C 取消。 |

#### 选择镜头

`printer camera` 可离线查看帮助。直接执行相机操作时，驱动会重新检查设备和权限。也可以先查询镜头 ID、当前源、可用操作和限制原因。

```sh
faber printer inspect --printerName home --section cameras --output json
faber printer camera snapshot --printerName home --camera cameras/4 > lens4.h264
```

省略 `--camera` 时由驱动选择镜头。指定时请使用查询结果中的完整 ID，区分大小写。拓竹只读取当前实况源。请在设备上开启局域网实况、选择镜头，并确保本机能访问 TCP 8883 和 322。驱动验证设备身份，通过 RTSPS 读取视频。来源切换、实况关闭或连接中断时会停止取流，需重新查询后再试。`watch` 可独立运行。

| 查询结果 | 如何处理 |
|---|---|
| `complete` 且只有打印机根实体 | 已确认没有相机。默认发现会省略 `cameras`。 |
| `unsupported` | 驱动未提供相机查询。Moonraker 驱动也未提供媒体操作。 |
| `partial` | 信息不足以确认完整清单。按已返回镜头的 `snapshot`、`live` 和 `reason` 判断可执行的操作。 |
| 镜头可见但操作受限 | 根据 `reason` 检查当前源、设备实况开关、权限和驱动版本。 |

### 持续监看

```powershell
faber printer watch --printerName home --output json
faber printer watch --printerName home --output markdown
```

`watch` 不需要相机或媒体工具。首次输出当前状态，随后显示进度、温度、告警或覆盖度的变化。JSON 模式每行是一份完整观测，字段与单查相同。Markdown 模式先显示时间和状态摘要。按 Ctrl+C 取消时退出码为 130。断开后需重新运行。

拓竹在一条 MQTT 连接上接收报告，告警解除依据同一会话中后续的有效清单判断。只有单次查询接口的驱动会在每次读取结束 2 秒后再次查询。Moonraker 可提供状态和摘要温度，`temperatures` 与 `errors` 标为 `unsupported`。两次采样间的短暂变化可能被遗漏。

## 常驻服务

默认只有本机能查看。执行 `faber serve` 后，直接打开 <http://127.0.0.1:8787/>。新浏览器、无痕窗口和刷新页面都无需配对。服务在后台监看全部登记设备，关闭页面后仍会读取，停止服务才会结束。加 `--foreground` 可在前台运行，按 Ctrl+C 停止。每个登记目录只运行一个实例，不注册开机自启。

```sh
faber serve
faber serve status
faber serve stop
# 明确共享给本机指定私有 IPv4 所在的受信网段，按实际网络替换两项
faber serve --host 192.168.1.10 --share-lan 192.168.1.0/24 --port 8787
faber serve restart                          # 重新校验并沿用当前共享范围
faber serve stop
faber serve                                  # 关闭共享后仅限本机
```

**共享范围**　上例同时保留本机入口和手机入口 `http://192.168.1.10:8787/`。指定处于启用状态的单个接口地址，网段须为规范的 RFC 1918 私有 IPv4 CIDR，包含该地址且不大于接口子网。仅填写非回环 `--host`、通配地址、公网地址或跨网段范围都会被拒绝。服务按连接对端和 Host 校验，忽略转发头。防火墙也应仅放行所选接口、端口和受信网段。切换网络前停止共享。

**谁能看**　本机进程及共享范围内所有能连上的设备均可查看全部登记名称、设备标识与地址、任务、告警、部件、截图和实况。没有逐台浏览器授权或撤销。只在可信环境使用明文 HTTP，不要直接暴露到公网、转发端口或无认证代理。需要远程访问时，部署方须在反向代理等外层对页面、API、WebSocket 和媒体统一认证并终止 TLS，后端保持回环，代理设置与后端匹配的 Host，仅显式信任受控浏览器来源。打印机 LAN 访问码、驱动认证和本地凭据存储不变。设备登记、配置、凭据管理与打印控制仍仅通过本机 CLI。

Dashboard 显示当前打印机的连接状态、任务名、阶段、进度、层数、预计剩余时间和结束结果。展开「任务详情」可查看原始状态、盘号、已跳打印件和错误码。进度达到 100% 仍需等待服务确认结束结果。列表为空时先用本机 CLI [登记打印机](#连接第一台打印机)，再点「重新加载」。

第三方宿主可嵌入 `/embed`，使用独立 Web Components，或直接加载浏览器 SDK。默认关闭跨源嵌入和 API 访问。示例用独立回环宿主页验证来源配置和两种数据输入。[集成文档与运行命令](docs/dashboard-integration.md)

在任务下方查看温区、风扇、灯光和耗材料槽。登记多台设备时，可用页面顶部的「打印机」列表切换。部件读数按设备上报能力显示，耗材色块保留报告的颜色。断线时保留带观测时间且标记失效的读数，恢复后以新快照替换。[部件与耗材验收清单](docs/versions/0.4.x-dashboard.md#v042)

浏览器与服务断开或打印机失联时，页面标明中断位置，将最后的任务和进度读数淡化并标为失效。观测时间按浏览器本地时间显示。旧读数仅保留在当前页面内存中，重连后按首份快照刷新。服务拒绝访问时清空读数并提示检查范围。

支持取帧的相机默认获取一帧截图，点「播放实况」进入连续观看。可在「加载策略」中选定时截图、自动实况或仅打印中自动实况。相机全屏可叠加进度、剩余时间和活动告警，闲置后可用触摸、鼠标或键盘唤回控件。实况中断时标注历史画面并重试，仍可切回截图。屏幕常亮依赖浏览器和当前地址支持，受信 LAN 的普通 HTTP 地址可使用设备的屏幕超时设置。[相机与联合验收](docs/versions/0.4.x-dashboard.md#v043)

在「外观」中预览浅色、深色或跟随系统，也可切换服务主目录 `themes/` 下的单 CSS 和本地主题包。点「保留外观」保存到当前浏览器，替换文件后点「刷新主题列表」即可重新加载。可随时「恢复默认」，遇到样式遮挡时直接打开 `http://127.0.0.1:8787/?theme=default`，按实际服务地址替换。[离线安装示例与样式接口](docs/versions/0.4.x-dashboard.md#v045)

服务只使用为当前登记和连接目标保存的凭据，前台、后台、自动监看和 HTTP 单次查询遵循同一规则。需要认证时用 `faber printer auth set --printerName <别名>` 为指定设备保存凭据。独立 CLI 查询仍可在没有已保存凭据时使用驱动指定的环境变量。

用 `GET /api/v1/printers` 获取列表，再用登记 UUID 查询 `GET /api/v1/printers/{id}` 和 `GET /api/v1/printers/{id}/status`。列表包含离线设备。状态每次重新采样，失败时返回[明确的错误码](docs/proposals/serve-api.md#http-查询)。请勿将密钥写进 URL 或日志。

用 `GET /api/v1/topics?printerId=<UUID>` 发现主题，连接 `ws://127.0.0.1:8787/api/v1/events`，收到 `ready` 后直接订阅 `printer.progress`。同机共享采样，先收快照，后按主题替换。重连时重新等待就绪并订阅。参见[协议示例](docs/proposals/serve-api.md#websocket-消息)、[PowerShell 客户端](scripts/serve-check.ps1)和[X2D 双客户端验收](docs/versions/x2d-serve-acceptance.md#v031)。

0.3.2 新增 `GET /api/v1/printers/{id}/connection` 和 `printer.connection`。可与 `printer.progress` 一起订阅。失联时进度为 `null`，恢复时用新快照替换全部订阅读数。[连接状态和错误码](docs/proposals/serve-api.md#连接异常) · [X2D 断线恢复验收](docs/versions/x2d-serve-acceptance.md#v032)

0.3.3 新增只读 WebSocket 主题 `printer.job`。用 `scripts/serve-check.ps1 -PrinterId <登记UUID> -Connection -Job` 查看连接、进度和任务。服务与本机 CLI 共用任务编号，外部开打也能跟踪。设备只报文件名时无法确认是哪次打印。已有插件仍可读状态，更新内置驱动和清单后才能取得新版任务证据。[任务报文](docs/proposals/serve-api.md#任务状态) · [X2D 三种来源验收](docs/versions/x2d-serve-acceptance.md#v033)

0.3.4 增加 `printer.alert`。在上面的脚本加 `-Alert`，用同版拓竹插件查看[当前告警](docs/proposals/serve-api.md#告警状态)。按来源和告警 ID 核对变化，覆盖不足时保留待核项。旧插件和 Moonraker 返回空值。

0.3.5 增加[五个部件主题](docs/proposals/serve-api.md#部件状态)。在 PowerShell 中给脚本加 `-Parts temperature,fans,lights,feeders,cameras`，或单选 `-Parts cameras`。需更新同版拓竹插件，镜头状态订阅不会启动视频。

0.3.6 增加[只读相机接口](docs/proposals/serve-api.md#camera-urls)。从 `printer.cameras` 的 `items[].values` 读取 `snapshotUrl` 或 `liveUrl`，向同一服务直接发送 GET。截图返回一个 H.264 关键帧，实况是逐帧 `multipart/mixed`。同一镜头共享实况，断流后自动重新取流。只在受信网络使用。

**升级与回退**　升级前先停止旧服务，退出使用相同登记目录的 CLI 和监看进程。在本机安全备份原登记目录和凭据，勿上传备份。新版可沿用旧登记。跟踪打印时，除盘号和上一设备任务号外，还可能写入工程路径摘要 `projectKey` 和任务号缺测时间 `lastNumberGap`。旧 CLI 严格检查登记格式，可能提示“打印机登记文件格式无效或内容损坏”。即使版本号相同，不同验收构建也可能有此差异。

服务应使用同一版 CLI。驱动可独立更新，须与宿主的平台及 SDK 契约兼容。试用时另设临时 `FABER_HOME`。回退前先停服务并退出新版 CLI，切回旧构建及升级前备份的配套登记和凭据。没有备份时，用独立空目录重新登记并授权。不要让旧版直接读写新版登记，也不要手工删字段或覆盖新版目录。

**旧客户端迁移**　新版忽略并保留 `serve/clients.json` 及浏览器原有 `faber.accessToken`，不兑换、不读取、不发送。回退旧版本时这些授权可能重新生效。移除旧脚本中的 `serve pair/clients/revoke`、`POST /api/v1/pair`、Bearer 和 WebSocket `auth`，同时更新页面、SDK 和轮询脚本。旧服务没有网段声明时，用新版重启会退回本机。旧 `FABER_DASHBOARD_ORIGINS` 不会自动启用免配对跨域读取，核对后改用 [受信宿主配置](docs/dashboard-integration.md)。

## 当前可用命令

| 命令 | 用途 |
|---|---|
| `plugin source [路径或 HTTPS URL] [--sha256 <摘要>]` | 查看或保存插件源，可固定摘要。单独加 `--reset` 清除保存的配置 |
| `plugin search [短名] [--driver <driver/via>] [--source <清单>] [--offline] [--preview]` | 列出当前平台可用插件 |
| `plugin install <短名> [--version <版本>] [--source <清单>] [--offline] [--preview]` | 安装或指定版本回退 |
| `plugin list` | 列出托管和手装插件 |
| `plugin update <短名> [--source <清单>] [--offline] [--preview]` | 升级已托管插件 |
| `plugin uninstall <短名>` | 卸载托管插件，保留登记与凭据 |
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
| `printer set --printerName home --target <实体ID> --property <属性> --value <值>` | 设置一个部件属性并核对状态读回 |
| `printer invoke --printerName home --target <实体ID> --action <动作> --arg <参数名=值>` | 请求执行一次动作，禁止自动重发 |
| `printer camera` | 显示单帧、实况和查询镜头的帮助 |
| `printer camera snapshot --printerName home [--camera <镜头ID>]` | 向标准输出写入一个 H.264 关键帧 |
| `printer camera live --printerName home [--camera <镜头ID>]` | 向标准输出连续写入所选镜头的 H.264 数据 |
| `printer watch --printerName home` | 持续监看进度、温度和告警 |
| `job send --printerName home --file <文件> [--print]` | 发送文件，可选存储、打印盘、料槽映射和驱动选项 |
| `job defaults --printerName home [--clear] [--storage <目标>] [--option <名称=值>]` | 查看或更新该机默认值 |
| `job pause / resume / terminate --printerName home` | 暂停、继续或终止当前打印 |
| `job objects --printerName home` | 列出已核实的当前盘对象及可用的选件图 |
| `job skip --printerName home --object-id <编号>` | 跳过当前盘中指定的打印件 |
| `bambu ams list --printerName home` | 读取拓竹打印机报告的 AMS 和槽位 |
| `moonraker server-info --printerName klipper` | 读取 Moonraker 版本和 Klipper 连接状态 |

### 数据保存在何处

登记文件使用当前用户的本地应用数据目录，Windows 默认是 `%LOCALAPPDATA%\Faber\printers.json`。从不同工作目录运行 Faber 时共享这份登记。设置 `FABER_HOME` 可指定其他登记目录。文件中保存设备 ID、别名、驱动、连接方式、地址、序列号，以及是否已保存访问码的标记。

访问码和 API Key 单独保存在登记目录的 `credentials.json` 中，以设备登记 ID 为键。Faber 创建文件时将读写权限限制为当前用户。文件内容是明文，备份和分享时应将它视为密码文件。改别名会沿用原凭据，移除登记会删除对应的凭据。

从 0.1.0 升级时，原有打印机登记可继续使用。脚本中的 `printer add --driver bambu --via lan` 改为 `printer register bambu`，Moonraker 改为 `printer register moonraker`。保留别名和地址参数。此前将访问码保存在系统凭据库中的用户，可用 `printer auth set --printerName <别名>` 补录一次。

从 0.1.1 升级时，原先从默认 `printer inspect` 输出读取 `entities` 的脚本要加上 `--section toolheads` 或 `--section feeders`，按需分别查询。已有登记和凭据可继续使用。

从 0.1.2 升级时，现有登记与凭据可继续使用。`inspect` 可能多出 `cameras`，脚本请按名称读取。已在 Windows x64 用 0.1.2 的 Moonraker 插件验证单查兼容性。其他第三方插件请按各自版本核对，增加可选服务时使用与宿主匹配的 SDK 重新构建。

状态查询会验证拓竹的设备证书和机身序列号，并通过 MQTT 请求一份状态报告。证书来自 [Bambu Studio 的打印机 CA 集合](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/cert/printer.cer)。

## 从源码运行

使用 .NET 10 SDK 10.0.405 或更高的 10.0 补丁版本，以及本机的 [Native AOT 构建工具](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites)。直接构建 `src/Faber.Cli` 只构建核心。`dotnet test tests/Faber.Tests` 默认只在测试目录放置原生驱动。

从 0.4.0 起，构建 CLI 还要准备 Node.js 22.13+ 和 npm。首次构建或前端变化时，MSBuild 在 `src/Faber.Dashboard` 执行锁定依赖还原、TypeScript 检查和 Vite 构建，将页面嵌入 CLI。构建后可在仓库根运行 `npm --prefix src/Faber.Dashboard test` 检查共享订阅。浏览器回归命令见[版本计划](docs/versions/0.4.x-dashboard.md#v040)。

向 `main` 或 `0.4.x` 提交 PR 时，**Code quality** 会构建解决方案并运行代码分析，任何警告都会使检查失败。原生插件和安装包的三平台验证可在 GitHub Actions 中手动运行 **Driver bundles**，其中裁剪和 AOT 编译警告同样会使验证失败。

在仓库根目录执行 `dotnet run --project src/Faber.Cli -- printer --help`。要运行其他示例，将开头的 `faber` 替换为 `dotnet run --project src/Faber.Cli --`。

## 打包和安装

本地候选包只包含核心。将对应平台的压缩包解压到新目录，用 `faber printer --help` 检查命令。另取可信的本地插件清单和目标平台 ZIP 后，可运行 `faber plugin install bambu --source <catalog.json>`。四渠道构建、本地安装、升级和迁移见[核心与驱动插件](docs/plugin-install.md)。

在对应平台从源码构建本地分发包，需要 Python 3、Node.js 22.13+、npm、.NET 10 SDK 和 Native AOT 构建工具。在 Windows x64 上可运行下列命令。Linux 或 macOS 将 `win-x64` 换成本机 RID。

```powershell
dotnet test tests/Faber.Tests
python -B scripts/publish_bundle.py --rid win-x64 --verify
dotnet tool install Faber.Cli --version 0.5.0 --framework net10.0 --add-source ./artifacts/release/win-x64/packages --tool-path ./artifacts/tools
.\artifacts\tools\faber printer --help
```

脚本在 `artifacts/release/<rid>/` 输出 ZIP（Windows）或 tar.gz（Linux、macOS）。其中的 `packages/` 包含 `Faber.Sdk`、.NET tool 索引包 `Faber.Cli` 和对应的 `Faber.Cli.<rid>` 实现包。工具安装需要 .NET 10 SDK 和本机对应的实现包。三个平台的包进入同一包源后，`dotnet tool install Faber.Cli --framework net10.0` 会按平台选择实现包。在 Apple Silicon 上显式指定框架可避免 .NET 10 SDK 尝试从包源下载旧的 x64 启动器。已有安装使用 `dotnet tool update`。构建和验证不会向任何包源发布。

### 在本机演练四种发行包

以下是 **0.5.0 本地候选包** 的构建与安装方法。这些命令用于开发验证。安装公开预览版请使用[上方的发行包](#安装)。

在上述工具之外准备 Python 3.13（含 pip 和 venv）、Node.js 22 和 npm。Linux x64 先在专用 Python 环境运行 `python -m pip install --only-binary=:all: --require-hashes -r scripts/auditwheel-requirements.txt`。从仓库根目录运行以下命令，替换为当前平台的 RID，每次使用新的空输出目录。

```powershell
python -B -m scripts.rehearse_release --rid win-x64 --output ./artifacts/candidate
```

脚本先验证原生核心包和 .NET Tool，再把同一份原生文件封装到 npm 和 Python 包。它在临时目录离线安装本次生成的包，核对主程序和许可文件，验证没有随包驱动，最后写入并复核 `SHA256SUMS`。构建工具和依赖还原可能联网。演练不创建标签、Release 或上传包。

| 渠道 | 候选文件 | 本地安装或检查 |
| --- | --- | --- |
| GitHub Release | `faber-0.5.0-<rid>.zip` 或 `.tar.gz` | 核对 SHA-256，完整解压，按上文运行。 |
| NuGet | `packages/` 中的索引包、RID 包和 SDK | 使用上文的工具安装命令，包源改为本次输出的 `packages/`。演练使用隔离的 NuGet 配置和缓存。 |
| npm | `faber-cli-<os>-<cpu>-0.5.0.tgz` | 在空目录执行 `npm install --offline --ignore-scripts --no-audit <本地tgz路径>`，运行 `node_modules/.bin/faber printer --help`，Windows 使用 `faber.cmd`。 |
| PyPI | `faber_cli-0.5.0-py3-none-<平台>.whl` | 在新虚拟环境执行 `python -m pip install --no-index --no-deps <本地whl路径>`，运行 `faber printer --help`。 |

npm 候选包设为私有，平台后缀分别为 `win32-x64`、`linux-x64`、`darwin-arm64`。wheel 使用 `win_amd64`、由 [auditwheel](https://pypi.org/project/auditwheel/) 检出的 manylinux 标签或构建机 macOS 主版本的 arm64 标签。安装脚本不下载原生文件。每个 RID 单独保留校验清单。在该输出目录用 `sha256sum -c SHA256SUMS` 或 `shasum -a 256 -c SHA256SUMS` 复核，Windows 可用 `Get-FileHash -Algorithm SHA256` 逐项比对。

[正式候选的汇集和复验](docs/plugin-install.md#发行候选)会选取一份公共索引和 SDK、三个 RID 实现包，生成独立插件 ZIP、`catalog.json`、`SOURCE.md` 和 `SHA256SUMS`。渠道、包名归属、签名和最终发行决定见[发布记录](docs/versions/0.2.x-print-jobs.md#合并与发布记录)。

### 单独准备未签名预览包

以下记录仅适用于 0.2.0-rc.1 对应源码。0.5.0 开发版请使用上节本地演练命令或现行发行候选流程。

在同一提交的干净工作区，按当前平台运行下列命令。将两处 `win-x64` 一起换成 `linux-x64` 或 `osx-arm64`。工具要求和上节相同。此路径只生成本地文件，覆盖本次构建的版本，不改项目的正式版本。

```powershell
python -B -m scripts.preview_release build --rid win-x64 --output artifacts/preview/win-x64
```

CLI、NuGet、GitHub 归档和 npm 使用 `0.2.0-rc.1`，Python 使用 `0.2.0rc1`。npm 主包 `@fengb3/faber` 依赖对应平台的同版本可选包，安装时须保留可选依赖。上节的私有演练包不能用于分发。所有者可以[通过 Actions 汇集和复验](docs/preview-release.md#通过-actions-汇集和复验)。单机检查和各渠道要求见[预览操作说明](docs/preview-release.md)。

预览包未做 Windows 发行者签名或 macOS Developer ID 签名与公证。系统策略可能阻止启动或加载驱动。请保留系统保护，并核对可信来源的校验清单。SHA-256 可比对文件，不能证明发行者身份。

## 安装第三方驱动

兼容的 SuperCli 插件均可通过[本地清单](docs/plugin-install.md#插件作者)按需安装。现有手装方式也可继续使用。

将同一次发布的原生库、`*.supercli.json` 和随附依赖一起解压到 `~/.faber/plugins/<插件 ID>/`（Windows 为 `%USERPROFILE%\.faber\plugins\<插件 ID>\`）。如果设置了 `FABER_HOME`，则使用 `$FABER_HOME/plugins/<插件 ID>/`。只安装信任的插件，原生库以当前用户的权限运行。插件须匹配 Faber 的 RID 和 SDK 服务契约。

运行 `faber printer register --help` 可查看已安装插件提供的登记命令，运行 `faber --help` 可查看品牌命令。通用查询仍使用 `faber printer status --printerName <别名>`。手装插件更新或卸载时退出 Faber，替换或移除整个手装目录。托管插件用 `plugin update` 和 `plugin uninstall`。插件缺失期间可以 `list`、`info`、`rename` 或 `remove` 原登记，装回兼容插件即可恢复查询。同一驱动 key 或命令不能在用户目录和随包目录中重复安装。

升级到 0.1.2 前，将每个现用的第三方插件目录整体移出 `plugins/`。服务指纹随 SDK 更新，第三方插件需引用 Faber.Sdk 0.1.2，为对应 RID 重新编译、发布，再将新版原生库、清单和随附依赖整套装回。已有登记和凭据可继续使用。

### 编写驱动

插件项目面向 `net10.0`，设置 `PublishAot=true`，引用 `Faber.Sdk` 0.5.0 和 `SuperCli.PluginSdk` 0.2.2。实现 `IPrinterDriver` 后，在 `SuperCli.PluginServices.Configure` 中注册客户端。以下代码用 `AcmeDriver` 演示 `acme/lan` 的按设备作用域注册。

```csharp
services.ImportService<ICurrentPrinter>();
services.ImportService<IPrinterCommandHost>();
services.AddScoped<AcmeDriver>();
services.ExportScoped<IPrinterDriver>(
    sp => sp.GetRequiredService<AcmeDriver>(), key: "acme/lan");
```

插件在 `printer register` 下提供自己的子命令，将别名、连接参数及是否提示输入凭据传给 `IPrinterCommandHost.RegisterAsync`。宿主负责登记和保存凭据。品牌命令通过构造函数接收 `IPrinterCommandHost` 和同一作用域中的 `AcmeDriver`，先调用 `SelectPrinter("acme/lan", printerName)` 绑定本次命令的设备。实际查询时，客户端调用 `ICurrentPrinter.GetTarget("acme/lan")` 取得目标，按需调用 `ReadCredential("acme/lan")`。用 `dotnet publish -c Release -r <rid>` 为各目标分别生成原生库和清单。可从 [Moonraker 注册入口](src/Faber.Drivers.Moonraker/Registration.cs)、[品牌命令](src/Faber.Drivers.Moonraker/MoonrakerCommands.cs)和 [SDK 组件示例](src/Faber.Sdk/README.md)开始。

## 许可证

Copyright (c) 2026 Bohan Feng。Faber 项目及其原创代码和文档仅采用 [GNU Affero General Public License 第 3 版](LICENSE)（`AGPL-3.0-only`），包括 CLI、SDK、官方驱动和各渠道包装器。此前按 MIT 授权的副本仍适用[当时的声明](licenses/Faber-MIT.txt)。

各渠道候选包（含工具索引包和 `Faber.Sdk`）附带 `LICENSE`、[对应源码说明](SOURCE.md) 和历史 MIT 声明。从干净 Git 工作区运行打包脚本会将完整提交号和源码归档链接写入 `SOURCE.md`。分发时须提供匹配的完整对应源码。修改版支持网络远程交互时，参见许可第 13 节。

[核心声明](CORE-NOTICES.md)、[完整源码的第三方声明](THIRD-PARTY-NOTICES.md)和 `licenses/` 保留各组件的条款。SuperCli 0.2.2、SuperCli.PluginSdk 0.2.2 及其生成代码仍采用 MIT。对应源码获取方式见 [SOURCE.md](SOURCE.md)。按 [2026-12-26 维护者决定](THIRD-PARTY-NOTICES.md#bambu-studio)，固定版本的机型表和 5 张公开 CA 证书按 AGPL-3.0 处理，开发、验包、分发无需再等拓竹回函。这不代表拓竹专项许可或背书。

## 后续版本

各版本的规划与进度见[项目路线图](ROADMAP.md)。开发和实机验收中发现的异常、能力限制与复测记录见[已知问题与待验证事项](docs/known-issues.md)。0.1.x 的命令和 X2D 验收步骤见[打印机路由](docs/versions/0.1.x-printer-routes.md)。

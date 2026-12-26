# Faber 核心与驱动插件

Faber 0.5.0 是尚未发布的开发版本。原生包、.NET Tool、npm 平台包和 Python wheel 共用轻量核心。核心源码可单独归档。拓竹和 Moonraker 各自构建成 ZIP，插件库和 SuperCli 清单保持成套。公开的 0.2.0-rc.1 仍按该版本的安装文档使用。

## 按短名安装

全新用户默认使用 [fengb3/Faber 的 GitHub Releases](https://github.com/fengb3/Faber/releases)，首个稳定目录公开后可以直接运行以下命令。当前只有 0.2.0-rc.1，尚无插件目录，在线操作会返回 `catalog_unavailable`。本地试用时先按[本地构建](#本地构建)生成清单和 ZIP，运行 `faber plugin source ./artifacts/plugin-install/feed/catalog.json`。

```powershell
faber plugin search moonraker
faber plugin install bambu
faber plugin install moonraker --version 0.5.0
faber plugin list
faber plugin update bambu
faber plugin uninstall moonraker
faber printer register --help
```

配置 HTTPS 时，把本机路径换成你明确选定的静态清单 URL，例如 `faber plugin source https://plugins.example.org/releases/catalog.json`（示意地址）。地址不能含账号密码、查询参数、片段或百分号编码。自定义源使用系统 TLS 验证，不跟随任何重定向。清单中的 ZIP 文件名只在清单同源、同目录解析。配置时可加 `--sha256 <可信清单摘要>` 固定清单内容。固定后，分发者换清单时需要用新摘要重新配置。

官方源匿名读取 GitHub Releases API 的前两页，每页 10 项，跳过草稿和没有目录的发行。默认只读稳定版，搜索、安装和更新加 `--preview` 可同时选用预发布及 `x.y.z-rc.N`。按插件版本排序，正式版优先于同版本 RC。目录和 ZIP 地址仅由固定仓库、单段标签和文件名组成。每次附件下载只允许一次 302 跳转到 `release-assets.githubusercontent.com` 的 HTTPS 默认端口及该仓库的附件路径。没有账号、Cookie 或授权头，签名查询串不写入配置、安装记录或报错。用 API 的附件 SHA-256 校验目录并核对 ZIP 摘要，再校验实际 ZIP。API 不可用、限流或校验失败时停止，可显式改用可信离线清单。

Agent 走同一 CLI 路径，保持 stdin 关闭。默认源优先级从高到低为单次 `--source`、`FABER_PLUGIN_SOURCE`、已保存的自定义源、官方源。选中源后不回退，配置损坏也不改用公网。`--offline` 要求本机源。清单摘要仅绑定已保存的源。使用覆盖选项时不会沿用该摘要。环境变量里的本机清单路径必须为绝对路径。用 `faber plugin source` 查看生效源，`faber plugin source --reset` 删除 `FABER_HOME/plugin-source.json` 中的自定义配置和摘要。要恢复官方源，还要取消环境变量覆盖。

```powershell
faber --output json plugin search --driver bambu/lan
faber plugin install bambu --output json
# 单次离线使用，覆盖默认源
faber plugin install bambu --offline --source ./artifacts/plugin-install/feed/catalog.json --output json
```

运行结果是单个 JSON 对象，字段为 `action`、`plugins` 和 `error`，查看或保存配置时还可返回 `source`。成功退出码为 0，插件操作错误为 1，取消为 130。程序解析参数和提供帮助时沿用 SuperCli 的输出约定。对同一内容重复安装返回 `unchanged`，重复卸载返回 `absent`。默认选择当前平台符合 SDK 和 ABI 声明的最高兼容版本，`update` 只升版，显式 `install --version` 可以回退。更新使用本次提供的可信清单。

## 本地构建

准备 .NET 10 SDK、当前平台 Native AOT 工具链与 Python 3.13。核心内嵌 Dashboard，需 Node.js 22.13+ 和 npm，Linux wheel 检查使用 auditwheel。

```powershell
python -B -m scripts.rehearse_release --rid win-x64 --output artifacts/plugin-install/core
python -B -m scripts.publish_plugin bambu --rid win-x64 --output artifacts/plugin-install/feed
python -B -m scripts.publish_plugin moonraker --rid win-x64 --output artifacts/plugin-install/feed
python -B -m scripts.package_core_source --output artifacts/plugin-install/faber-core-source.zip
```

可分别运行各插件打包命令。两条命令依次运行时会合入同一份本地清单。Linux x64 和 macOS arm64 需分别在本机将 RID 换成 `linux-x64` 和 `osx-arm64`。在解压后的核心源码目录，可运行 `dotnet build src/Faber.Cli` 或上面的核心发行演练。在完整仓库中，`dotnet test tests/Faber.Tests` 默认把原生驱动放到测试目录。核心源码归档不包含驱动项目、机型表或证书。

在仓库根目录验证分包与迁移时，先用 `python -B -m scripts.rehearse_release --rid win-x64` 生成默认路径的核心包，再运行 `python -B -m tests.plugins.verify_delivery`。该检查单独打包每个插件，使用临时用户目录和回环设备。若按上面示例使用自选输出目录，把核心 ZIP 解压到仓库根目录下的 `core/` 后可执行以下回归，浏览器测试需要 Playwright 的 Chromium。

```powershell
python -B -m tests.plugins.install_smoke --feed artifacts/plugin-install/feed -- (Resolve-Path ./core/faber.exe).Path
node src/Faber.Dashboard/tests/browser.mjs ./core/faber.exe artifacts/plugin-install/feed/catalog.json
node src/Faber.Dashboard/tests/integration-browser.mjs ./core/faber.exe artifacts/plugin-install/feed/catalog.json
```

## 插件作者

新增同仓驱动时，使用 `src/Faber.Drivers.Acme/Faber.Drivers.Acme.csproj` 这样的目录与项目名。后缀转小写即清单短名，使用小写字母开头以及字母、数字或连字符。项目独立声明三段数字 `Version`，引用 Faber.Sdk 和 SuperCli.PluginSdk，按现有项目引入运行时声明目标。随插件提供的额外声明用项目中的 `FaberPluginNotice` 列出相对仓库根目录的文件。把项目加入解决方案，补充协议测试和命令文档，运行 `python -B -m scripts.publish_plugin acme --rid win-x64 --output artifacts/feed` 即可。核心、打包器和安装器无需新增品牌分支。

插件负责登记子命令、协议与设备行为，用相同的 `driver/via` 键导出基础和可选服务。详见仓库的 [SDK 契约](../src/Faber.Sdk/README.md)。两个现有项目默认引用同仓 SDK，也可通过 `dotnet publish src/Faber.Drivers.Moonraker -c Release -r win-x64 -p:FaberSdkPackageVersion=0.5.0` 等命令引用已配置包源里的 SDK 包。若以后要分仓，保留共享的选项过滤器、构建目标及许可材料，单独维护测试与兼容矩阵即可。只在团队、权限或发布流程需独立治理时考虑拆仓。

独立包使用原有 Faber.Sdk 和 SuperCli PluginSdk。打包同一次发布的原生库、其 `*.supercli.json` 和随附文件，清单与库放在 ZIP 根目录。软件包单独分发即可，无需更改插件代码。为每个版本和目标 RID 生成一条清单记录。

```json
{
  "schemaVersion": 1,
  "packages": [
    {
      "id": "example",
      "version": "1.0.0",
      "rid": "win-x64",
      "sdkVersion": "0.5.0",
      "abiVersion": 2,
      "file": "example-1.0.0-win-x64.zip",
      "sha256": "<替换为 ZIP 的小写 SHA-256>",
      "drivers": ["example/lan"]
    }
  ]
}
```

官方目录须声明与宿主内置 Faber.Sdk 程序集匹配的三段 `sdkVersion` 和 `abiVersion`。第三方分发者可沿用旧 schema 1，省略这两个字段时安装阶段仍检查原生清单与实际契约指纹。`id` 是清单短名，原生插件 ID 仍取自 SuperCli 清单。纯命令插件用空 `drivers` 数组。ZIP 最多 256 项，压缩包及解压文件总大小各限 256 MiB。路径按跨平台文件名规则校验，库文件与原生清单同目录。创建相同版本的安装源时应保留同一份 ZIP。发布不同内容时，应由分发者使用新插件版本。

## 迁移与权限

从带驱动的旧版迁移时，先停止旧服务，再把轻量核心安装到新目录，从新命令显式安装所需驱动。继续使用原有 `FABER_HOME` 或同一用户目录。原来的打印机别名、登记、凭据和手装插件可继续使用。程序旁的 `plugins/` 和用户插件目录仍会搜索根目录及一级子目录。已手装的同一插件在 `plugin list` 中显示为 `unmanaged`。若要交由安装命令管理，先将原手装插件文件完整移出搜索目录。同一原生插件 ID、驱动标识或命令的冲突会被拒绝。新核心和旧捆绑版若同时读取同一个 `FABER_HOME`，应避免混用。

安装器读取生效源。自定义 HTTPS 模式只请求清单和所选 ZIP，同版本无需重新下载 ZIP。清单和 ZIP 分别限 1 MiB 与 256 MiB，HTTPS 请求分别限 15 秒和 60 秒。安装器先核对 ZIP 摘要，再检查路径、RID、原生库文件头、SuperCli ABI、导入及宿主已知导出的 SDK 指纹和命令冲突。文件头检查只覆盖 Windows x64 PE、Linux x64 ELF 和 macOS arm64 单架构 Mach-O，不能证明库一定可以运行。成功后才切换安装记录。Faber 在发现已管理的插件时复核其文件摘要，插件库首次实际使用时由 SuperCli 协商原生入口与其余运行时契约。原生代码继承当前用户的权限，因此清单本身应经可信路径取得，并保护其所在目录和 `FABER_HOME` 的写权限。ZIP 的 SHA-256 校验以该清单为信任起点。

同一 `FABER_HOME` 下，加载插件的 CLI 和服务与管理操作使用排他协调。收到 `plugin_busy` 时结束占用的命令，必要时用 `faber serve stop`，再重试。进程异常终止或系统暂时占用文件可能留下未激活的文件。它们位于 `plugins/.faber-managed-v1` 内，正常搜索只使用已提交的安装记录。

只有显式搜索、安装和更新会访问配置的 HTTPS 插件源。打印、设备查询、服务启动和未知命令期间没有自动安装和重放。Bambu 仍仅通过 LAN 直连，校验设备证书链和序列号，不使用拓竹云或闭源插件。固定版本的机型表与公开 CA 适用[维护者决定](../THIRD-PARTY-NOTICES.md#bambu-studio)。签名、公证及正式发布另行决定。

## 发行候选

从同一干净提交在三个原生平台各运行一次 `build`，替换 RID。准备工具见[四渠道演练](../README.md#在本机演练四种发行包)。这里使用正式 npm 主包与可选依赖布局，只在临时目录离线试装。`build`、`stage-delivery`、`collect`、`verify` 均不创建标签、Release 或向注册中心发包。预览演练在每个子命令前加 `--preview`，从项目版本派生首个 RC，Python 使用 `rc1`。

```sh
python -B -m scripts.preview_release build --rid win-x64 --output artifacts/inputs/win-x64
python -B -m scripts.preview_release collect --inputs artifacts/inputs --output artifacts/combined
python -B -m scripts.preview_release verify --directory artifacts/combined --manifest <汇集日志中的SHA256SUMS摘要>
```

1. 仅从受信任构建机收集原始目录，分别放在 `win-x64`、`linux-x64`、`osx-arm64` 下。先核对构建日志中的摘要，再执行一次 `collect`。公共 NuGet 索引、SDK 与 npm 主包取 Linux 构建。将同一份汇总目录和独立记录的清单摘要交给三台主机运行 `verify`。核对四渠道实际安装、第三方驱动、兼容性、失败回退和卸载。三平台均成功后再考虑分发。
2. [Driver bundles](../.github/workflows/driver-bundles.yml) 默认只在各平台执行构建和测试，不上传。公开仓库只有在明确批准公开候选后才允许所有者选 `deliver`，此模式上传公开 Actions 附件并自动汇集复验。非公开演练可改填一次性 RSA 证书的公开 DER 的 Base64 到 `recipient`，与 `deliver` 互斥。仅上传加密的 `transfer.cms` 一天。用 OpenSSL 3 在本地执行 `openssl cms -decrypt -binary -inform DER -in transfer.cms -inkey key.pem -out transfer.zip`，核对该任务日志中的 ZIP SHA-256 后再解压到相应 RID 目录。此方式和手工使用 `stage-delivery` 时在 `collect` 后加 `--delivery`。私钥始终留在本机。

   要在三台原构建机上复装同批汇总包，所有者可单选 `sealed_verify`（需要预览版本时另选 `preview`），不要选 `deliver` 或填写 `recipient`。三台机器各自生成一次性密钥，只上传公开证书和加密的输入包，保留一天。私钥留在各自的临时目录，解密后删除。三端分别执行 `collect --delivery` 和完整 `verify`，对照同一次运行同一次尝试中的三份传输摘要及汇总 `SHA256SUMS` 摘要。任一不一致即停止验收。若等待超时或构建失败，重新运行全部平台。此模式不会上传明文候选，不能代替正式发布后的匿名下载验收。

3. 组合共 23 个文件及总清单。三个原生包、五个 NuGet 包、四个 npm 包、三个 wheel、六个插件 ZIP、`catalog.json` 和 `SOURCE.md`。检查对应提交和固定上游源码可匿名取得，核对 [声明与摘要](../THIRD-PARTY-NOTICES.md#bambu-studio)、许可、生成脚本和修改记录。核对签名状态、系统保护下的安装体验、包名及版本。历史 PyPI 入口仅适用于其原审核清单。
4. 取得具体版本的发布授权后，使用完整单段标签，将原生包、目录、插件 ZIP、源码说明与校验清单作为同一 GitHub Release 的同级附件，核对 GitHub 生成的 `sha256:` 摘要，预览标为预发布。清单也列出其他渠道的文件，NuGet 文件保留 `packages/` 相对路径。新建空 `FABER_HOME`，移除源覆盖，再用开头的按名命令验证匿名下载和安装。未正式发布前不能用模拟结果代替此项。
5. 仅发布某一插件时，提升其项目版本，分别在三个原生平台运行 `scripts.publish_plugin` 输出到对应 RID 子目录，再运行 `python -B -m scripts.plugin_release --inputs artifacts/inputs --output artifacts/plugin-only --plugin moonraker`。这会单独汇集该驱动的三个 ZIP、目录、源码说明及摘要。用目标核心复验，再按相同授权流程单独发布，无需重发核心。仅更新核心时可不附插件目录。保持可用目录在发现窗口内，同版本复用原始 ZIP，不要重建同版本覆盖旧摘要。

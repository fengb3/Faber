# Faber 核心与驱动插件

当前工作树提供本地候选方案。原生包、.NET Tool、npm 平台包和 Python wheel 共用轻量核心。核心源码可单独归档。拓竹和 Moonraker 各自构建成 ZIP，插件库和 SuperCli 清单保持成套。公开的 0.2.0-rc.1 仍按该版本的安装文档使用。

## 配置一次，再按短名安装

向可信的分发者取得 HTTPS 静态清单地址，或取得包含 `catalog.json` 和 ZIP 的本机源目录。先保存默认源，随后可在任意目录按短名操作。以下 PowerShell 示例使用本地构建的源目录。

```powershell
faber plugin source (Resolve-Path ./artifacts/plugin-install/feed/catalog.json).Path
faber plugin search
faber plugin install bambu
faber plugin install moonraker --version 0.3.6
faber plugin list
faber plugin update bambu
faber plugin uninstall moonraker
faber printer register --help
```

配置 HTTPS 时，把本机路径换成你明确选定的静态清单 URL。Faber 使用系统 TLS 验证，不跟随重定向。清单中的 ZIP 文件名只在清单同源、同目录解析。配置时可加 `--sha256 <可信清单摘要>` 固定清单内容。固定后，分发者换清单时需要用新摘要重新配置。Faber 没有预设源。

Agent 走同一 CLI 路径，保持 stdin 关闭。默认源优先级从高到低为单次 `--source`、`FABER_PLUGIN_SOURCE`、保存的默认源。环境变量里的本机清单路径必须为绝对路径。用 `faber plugin source` 查看保存的配置。若需撤销，移除 `FABER_HOME/plugin-source.json`，默认位置为用户目录下的 `.faber/plugin-source.json`。

```powershell
faber --output json plugin search --driver bambu/lan
faber plugin install bambu --output json
# 单次离线使用，覆盖默认源
faber plugin install bambu --source ./artifacts/plugin-install/feed/catalog.json --output json
```

运行结果是单个 JSON 对象，字段为 `action`、`plugins` 和 `error`。成功退出码为 0，插件操作错误为 1，取消为 130。程序解析参数和提供帮助时沿用 SuperCli 的输出约定。对同一内容重复安装返回 `unchanged`，重复卸载返回 `absent`。默认选择当前平台最高版本，`update` 只升版，显式 `install --version` 可以回退。更新使用本次提供的可信清单。

## 本地构建

在拥有 .NET 10 SDK 和当前平台 Native AOT 工具链的机器上运行。发行演练还需 Python 3 和 Node.js，Linux wheel 检查使用 auditwheel。

```powershell
python -B -m scripts.rehearse_release --rid win-x64 --output artifacts/plugin-install/core
python -B -m scripts.publish_plugin bambu --rid win-x64 --output artifacts/plugin-install/feed
python -B -m scripts.publish_plugin moonraker --rid win-x64 --output artifacts/plugin-install/feed
python -B -m scripts.package_core_source --output artifacts/plugin-install/faber-core-source.zip
```

可分别运行各插件打包命令。两条命令依次运行时会合入同一份本地清单。Linux x64 和 macOS arm64 需分别在本机将 RID 换成 `linux-x64` 和 `osx-arm64`。在解压后的核心源码目录，可运行 `dotnet build src/Faber.Cli` 或上面的核心发行演练。完整仓库的开发测试仍可用 `dotnet test tests/Faber.Tests -p:FaberBuildPlugins=true` 启用旧式测试驱动布局。

## 插件作者

独立包使用原有 Faber.Sdk 和 SuperCli PluginSdk。打包同一次发布的原生库、其 `*.supercli.json` 和随附文件，清单与库放在 ZIP 根目录。软件包单独分发即可，无需更改插件代码。为每个版本和目标 RID 生成一条清单记录。

```json
{
  "schemaVersion": 1,
  "packages": [
    {
      "id": "example",
      "version": "1.0.0",
      "rid": "win-x64",
      "file": "example-1.0.0-win-x64.zip",
      "sha256": "<替换为 ZIP 的小写 SHA-256>",
      "drivers": ["example/lan"]
    }
  ]
}
```

`id` 是清单短名，原生插件 ID 仍取自 SuperCli 清单。纯命令插件用空 `drivers` 数组。ZIP 最多 256 项，压缩包及解压文件总大小各限 256 MiB。路径按跨平台文件名规则校验，库文件与原生清单同目录。创建相同版本的安装源时应保留同一份 ZIP。发布不同内容时，应由分发者使用新插件版本。

## 迁移与权限

从带驱动的旧版迁移时，先停止旧服务，再把轻量核心安装到新目录，从新命令显式安装所需驱动。继续使用原有 `FABER_HOME` 或同一用户目录。原来的打印机别名、登记、凭据和手装插件可继续使用。已手装的同一插件在 `plugin list` 中显示为 `unmanaged`。若要交由安装命令管理，先将原手装插件文件完整移出搜索目录。同一原生插件 ID、驱动标识或命令的冲突会被拒绝。新核心和旧捆绑版若同时读取同一个 `FABER_HOME`，应避免混用。

安装器读取用户明确选择的可信清单。HTTPS 模式只请求清单和所选 ZIP，同版本无需重新下载 ZIP。清单和 ZIP 分别限 1 MiB 与 256 MiB，HTTPS 请求分别限 15 秒和 60 秒。安装器先核对 ZIP 摘要，再检查路径、平台、SuperCli ABI、宿主可检查的 SDK 契约和命令冲突。成功后才切换安装记录。Faber 在发现已管理的插件时复核其文件摘要，插件库首次实际使用时由 SuperCli 协商原生入口与其余运行时契约。原生代码继承当前用户的权限，因此清单本身应经可信路径取得，并保护其所在目录和 `FABER_HOME` 的写权限。ZIP 的 SHA-256 校验以该清单为信任起点。

同一 `FABER_HOME` 下，加载插件的 CLI 和服务与管理操作使用排他协调。收到 `plugin_busy` 时结束占用的命令，必要时用 `faber serve stop`，再重试。进程异常终止或系统暂时占用文件可能留下未激活的文件。它们位于 `plugins/.faber-managed-v1` 内，正常搜索只使用已提交的安装记录。

只有显式搜索、安装和更新会访问配置的 HTTPS 插件源。打印、设备查询、服务启动和未知命令期间没有自动安装和重放。官方在线来源、签名和公证、跨平台候选组合与正式分发仍待安排。拓竹侧机型表、CA 集合的资源级再分发依据及 AGPL 对插件和组合发行的义务仍需核查。现有 TLS 和设备身份验证遵循原驱动实现。

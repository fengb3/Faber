# Faber 许可与对应源码

Copyright (c) 2026 Bohan Feng

SPDX-License-Identifier: AGPL-3.0-only

自 2026-12-15 本次许可变更起，Faber 项目及其原创部分（包括 CLI、SDK、官方驱动、脚本、包装器和文档）仅按 GNU Affero General Public License 第 3 版提供，允许依该版条款修改和再分发，不提供担保。完整条款见同包的 `LICENSE`。许可附录中的示例不授予使用后续版本的选项。

此前以 MIT 提供的副本仍可按原条款使用。保留的 `licenses/Faber-MIT.txt` 是[变更前的完整声明](https://github.com/fengb3/Faber/blob/47928737916292994f937c01f1545b7d39c29848/LICENSE)，仅适用于此前获得 MIT 授权的内容。第三方组件和资源保留各自条款，详见源码中的 `THIRD-PARTY-NOTICES.md`。

## 取得与构建

从本文件末尾的提交归档获取 [Faber 源码](https://github.com/fengb3/Faber)，或在仓库检出该完整提交。若没有提交号、链接不可用或构建含本地修改，请向提供该副本的分发者索取匹配源码。相同版本号可能对应多个构建。

解压后在根目录按 `global.json` 和 [CLI 手册](docs/cli.md#打包和安装)准备 .NET 10 SDK、Native AOT 工具链和包装工具。用 `dotnet pack src/Faber.Sdk -c Release` 构建 SDK。用 `python -B -m scripts.rehearse_release --rid win-x64` 构建并离线试装四种候选包，Linux 和 macOS 分别换成 `linux-x64` 和 `osx-arm64`。依赖还原需要联网。包装器源码在 `scripts/rehearse_release.py`，驱动构建见 `scripts/publish_plugin.py`，机型转换见 `scripts/import_bambu_models.py`。

重建未签名发行候选时，在该提交的干净 Git 检出中运行 `python -B -m scripts.preview_release build --rid win-x64 --output artifacts/preview/win-x64`。将命令中的两处 RID 换成构建平台。预览构建在 `build` 前加 `--preview`。npm 入口、版本映射和组合复验步骤见源码的 `docs/plugin-install.md`。

独立分发方案的核心源码归档、插件 ZIP 以及本地安装步骤见源码中的 [核心与驱动插件](docs/plugin-install.md)。核心归档含构建核心和包装器所需的项目源文件，插件 ZIP 的对应源码还需匹配完整仓库中各自的驱动和构建材料。

## 分发前核查

上述归档仅含 Faber 仓库。按 `LICENSE` 第 1、4–6 节核对修改记录、声明和完整对应源码，包括构建、安装和运行所需脚本、接口定义、生成输入及应覆盖的链接组件。对每个分发渠道，应在二进制下载处清楚标明如何免费取得匹配源码，验证匿名访问并持续维护。若修改版支持通过计算机网络远程交互，须按第 13 节向远程交互用户显著提供免费获取该版本对应源码的机会。

原生 CLI 和驱动使用的 [SuperCli 0.2.2 对应源码](https://github.com/fengb3/SuperCli/archive/0e03e172f4396391d9a31fbf76db3fd8b217fe36.tar.gz) 包含 SuperCli、SuperCli.SourceGenerator、SuperCli.PluginSdk 和 `SuperCli.slnx`。其生成代码保留 MIT 条款。另须核实 Native AOT 实际链接依赖和所需生成材料。2026-12-26 维护者决定，对固定 Bambu Studio 版本的 18 份机型配置衍生表与 5 张公开 CA 证书按 AGPL-3.0 处理。来源、修改与校验值见完整源码和 Bambu 插件内的 THIRD-PARTY-NOTICES.md。此决定不代表拓竹专项许可或背书。

# Faber 0.4.3 第三方声明

Faber 项目及其原创部分仅采用 GNU AGPL 第 3 版（`AGPL-3.0-only`）。历史 MIT 声明和对应源码说明见 [SOURCE.md](SOURCE.md)。以下组件和数据的权利归各自权利人所有。各渠道的原生程序旁均保留 `licenses/` 目录。工具索引包只负责选择平台，独立的 Faber.Sdk 包只提供驱动契约。

## .NET 和 Microsoft.Extensions

- 只读服务使用 ASP.NET Core 10 Kestrel。随包的 `licenses/aspnetcore/LICENSE.txt` 和 `licenses/aspnetcore/THIRD-PARTY-NOTICES.TXT` 来自对应平台的 Microsoft.AspNetCore.App 运行时包。

- .NET 10 Native AOT 运行时采用 MIT 许可。Copyright (c) .NET Foundation and Contributors. All rights reserved. 随包的 `licenses/dotnet/LICENSE.TXT` 和 `licenses/dotnet/THIRD-PARTY-NOTICES.TXT` 来自本次构建解析的 Microsoft.NETCore.App 运行时包。
- Microsoft.Extensions.DependencyInjection、Microsoft.Extensions.DependencyInjection.Abstractions、Microsoft.Extensions.Logging.Abstractions 10.0.15 均声明 MIT。© Microsoft Corporation. All rights reserved. MIT 条款见上述 `LICENSE.TXT`。这三个 NuGet 包附带相同的第三方声明，随包保留一份 `licenses/Microsoft.Extensions/THIRD-PARTY-NOTICES.TXT`。

## Lit

Dashboard 内含 Lit、lit-html、lit-element 和 @lit/reactive-element。版本见[前端依赖锁文件](src/Faber.Dashboard/package-lock.json)，随包附上 [BSD 3-Clause 许可](licenses/Lit.txt)。

## MP4Box.js

Dashboard 使用 MP4Box.js 2.6.0 将 H.264 访问单元封装为浏览器可播放的 MP4。随包附上 [BSD 3-Clause 许可](licenses/MP4Box.txt)，固定版本见[前端依赖锁文件](src/Faber.Dashboard/package-lock.json)。

## MQTTnet

拓竹驱动使用 [MQTTnet 5.2.0.1603](https://www.nuget.org/packages/MQTTnet/5.2.0.1603)。版权声明和 MIT 全文取自该包的 `LICENSE`，见 [licenses/MQTTnet.txt](licenses/MQTTnet.txt)。

## SuperCli

宿主和驱动使用 SuperCli 0.2.2。SuperCli.PluginSdk 0.2.2 在构建时生成插件清单。权利人已于 2026-12-15 确认 Faber 可以按 MIT 使用和分发这两个版本及其生成代码。[随附的 MIT 条款](licenses/SuperCli-MIT.txt)适用于上述范围。

SuperCli 包内 README 标注 MIT。两个包的作者字段均为 SuperCli，元数据无许可表达式，包内无独立版权声明。随附文本按已确认的范围列明组件，不另行推定上游版权署名。

2026-12-15 已核对 [SuperCli](https://www.nuget.org/packages/SuperCli/0.2.2) 和 [SuperCli.PluginSdk](https://www.nuget.org/packages/SuperCli.PluginSdk/0.2.2) 的 NuGet 包。上游公开后，[v0.2.2](https://github.com/fengb3/SuperCli/tree/v0.2.2) 指向 SuperCli 包记录的提交 `0e03e172f4396391d9a31fbf76db3fd8b217fe36`。[固定源码归档](https://github.com/fengb3/SuperCli/archive/0e03e172f4396391d9a31fbf76db3fd8b217fe36.tar.gz) 可匿名下载，含运行库、源生成器、插件 SDK 和构建目标。版本文件 `src/SuperCli.Version.props` 标明 0.2.2。

## Bambu Studio

拓竹驱动使用 [Bambu Studio 固定版本](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7) 中的两类资源。

- `scripts/import_bambu_models.py` 从 [打印机配置](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers) 提取机型标识、别名、序列号前缀、风扇映射和舱体能力等字段，归一化后生成 `src/Faber.Drivers.Bambu/BambuModels.g.cs`，随驱动编译。
- 驱动嵌入 [printer.cer](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/cert/printer.cer) 中的打印机 CA 证书集合，用于核验局域网设备证书。仓库文件与该版本按 LF 统一换行后内容一致。

2026-12-15 对照上述提交，核对了 18 份机型 JSON、5 张证书组成的 PEM 文件及上游根目录的 [GNU AGPL v3 许可全文](licenses/BambuStudio-AGPL-3.0.txt)。机型表还包含 FDM 模式和调平能力。重新生成后与仓库内容一致。以下 SHA-256 均按 LF 换行计算。

| 文件 | SHA-256 |
| --- | --- |
| BambuModels.g.cs | `be8ae4ca6877f8a0c2e68f9767df756750ca0e33518c5bda1256610fb61169c9` |
| printer.cer | `36f2bcee347ec7adce719b5fd350099591a4d3d0ec4e039c7019890d78e152a0` |
| Bambu Studio LICENSE | `57c8ff33c9c0cfc3ef00e650a1cc910d7ee479a8bc509f6c9209a7c2a11399d6` |

该提交的 [README](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/README.md#license) 声明 Bambu Studio 采用 GNU AGPL 第 3 版，根目录 [LICENSE](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/LICENSE) 提供条款。在上游 `resources/`、`resources/printers/` 和[证书目录](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/cert) 的直接文件中未找到这两类资源的单独许可或例外。Faber 采用同版许可不改变上游各项资源的权属及许可范围。

**2026-12-26 维护者决定。** Faber 维护者决定将该固定提交的 18 份机型配置衍生表和 5 张公开 CA 证书按上游 AGPL-3.0 处理，继续随 Bambu 驱动使用和分发。开发、打包、验收与分发无需等待拓竹额外回函。此决定仅适用于上述资源，不代表拓竹出具了专项许可或提供背书。上游版权及其他权利归原权利人，保留上游声明和许可全文。2026-12-14 生成机型表时筛选并转换了上述字段，证书内容未修改。

驱动仅通过 LAN 直连打印机，校验设备证书链与机身序列号，不接入拓竹云或闭源网络插件。发行时核对上表摘要、版权与修改记录，随包保留生成脚本和对应源码获取方式。固定提交中的生成输入、构建材料及完整 Faber 源码见上方链接和同包的 SOURCE.md。更换上游版本或新增资源时另行复核适用条款。

**历史记录。** 2026-12-15 核查时未见两类资源的单独授权声明，当时将数据编排与证书集合的分发依据列为待确认项。当前分发按以上维护者决定执行。

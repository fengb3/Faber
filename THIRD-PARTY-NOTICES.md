# Faber 0.2.0 第三方声明

根目录的 `LICENSE` 适用于 Faber 的原创部分。以下组件和数据的权利归各自权利人所有。原生压缩包和 .NET Tool 平台实现包在可执行文件旁的 `licenses/` 目录附带许可文本及上游声明。工具索引包只负责选择平台，独立的 Faber.Sdk 包只提供驱动契约。

## .NET 和 Microsoft.Extensions

- .NET 10 Native AOT 运行时采用 MIT 许可。Copyright (c) .NET Foundation and Contributors. All rights reserved. 随包的 `licenses/dotnet/LICENSE.TXT` 和 `licenses/dotnet/THIRD-PARTY-NOTICES.TXT` 来自本次构建解析的 Microsoft.NETCore.App 运行时包。
- Microsoft.Extensions.DependencyInjection、Microsoft.Extensions.DependencyInjection.Abstractions、Microsoft.Extensions.Logging.Abstractions 10.0.15 均声明 MIT。© Microsoft Corporation. All rights reserved. MIT 条款见上述 `LICENSE.TXT`。这三个 NuGet 包附带相同的第三方声明，随包保留一份 `licenses/Microsoft.Extensions/THIRD-PARTY-NOTICES.TXT`。

## MQTTnet

拓竹驱动使用 [MQTTnet 5.2.0.1603](https://www.nuget.org/packages/MQTTnet/5.2.0.1603)。版权声明和 MIT 全文取自该包的 `LICENSE`，见 [licenses/MQTTnet.txt](licenses/MQTTnet.txt)。

## SuperCli

宿主和驱动使用 SuperCli 0.2.2。SuperCli.PluginSdk 0.2.2 在构建时生成插件清单。两者的包作者均为 SuperCli。[该版本的项目说明](https://github.com/fengb3/SuperCli/blob/0e03e172f4396391d9a31fbf76db3fd8b217fe36/README.md#license)和 SuperCli 包内 README 标注 MIT，许可条款见随附 `LICENSE`。两个包的元数据均未声明许可证，未附独立版权及许可文本。公开发行前须向上游确认两包及生成代码的授权范围和应保留的版权声明。

## Bambu Studio

拓竹驱动使用 [Bambu Studio 固定版本](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7) 中的两类资源。

- `scripts/import_bambu_models.py` 从 [打印机配置](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers) 提取机型标识、别名、序列号前缀、风扇映射和舱体能力等字段，归一化后生成 `src/Faber.Drivers.Bambu/BambuModels.g.cs`，随驱动编译。
- 驱动嵌入 [printer.cer](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/cert/printer.cer) 中的打印机 CA 证书集合，用于核验局域网设备证书。仓库文件与该版本按 LF 统一换行后内容一致。

上游仓库的 [GNU AGPL v3 许可全文](licenses/BambuStudio-AGPL-3.0.txt) 随包提供。公开源码或分发二进制前须分别核实机型数据和证书的再分发依据、适用条款，以及对驱动和组合发行物的影响。若适用 AGPL，须核实对应源码的提供方式及其他义务。仅附上许可文本不能解决这些问题。

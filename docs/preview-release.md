# Faber 0.2.0-rc.1 未签名预览

> 2026-12-26 补注。以下是 0.2.0-rc.1 的历史流程。现行分包、汇集和复验见[插件交付](plugin-install.md)。[维护者决定](../THIRD-PARTY-NOTICES.md#bambu-studio)已解除下文当时的资源授权等待项，验包和分发仍需核对声明、来源、摘要与对应源码。

此版已在四个渠道发布。实际下载结果见[合并与发布记录](versions/0.2.x-print-jobs.md#合并与发布记录)。下文保留当时的准备步骤和检查要求。2026-12-16 核对时，npm 主包和三个平台包的 `rc` 与 `latest` 均指向 `0.2.0-rc.1`，与下文只设置 `rc` 的预期有差异。安装时请[指定版本](../README.md#安装)。

只允许操作员手动准备和检查。本地脚本不推送、不打标签、不上传，无需发布凭据。常规 [发行演练](../README.md#在本机演练四种发行包)保留私有 npm 包。预览命令才会生成可公开发布的 npm 包。正式 CLI 和 SDK 项目保持 0.2.0，预览使用单独的构建目录和 MSBuild 版本覆盖。

## 通过 Actions 汇集和复验

在 [Driver bundles](https://github.com/fengb3/Faber/actions/workflows/driver-bundles.yml) 选择已审阅的提交所在分支。只勾选 `preview` 时在各自机器演练，不上传。只有仓库所有者同时选择 `preview` 和 `deliver` 才会上传可公开下载的发行候选文件。不要将非公开内容放入本流程。

三平台各自通过验包后只传入分发清单选中的文件。Linux x64 提供七件，Windows x64 和 macOS arm64 各四件，各带本组校验清单，保留一天。汇集任务从同一运行取得这些文件，核对文件清单、SHA-256、许可、版本和源码提交，生成 `faber-0.2.0-rc.1` 附件，保留 14 天。三个复验任务分别下载同一附件，用其五包源复验。

只接受整次运行成功、三台机器记录的 `SHA256SUMS` 摘要相同且校验通过的 15 件文件。下载后独立复核清单，保留实际文件和运行链接，不混用重建的同名包。此工作流不创建 Release、不打标签、不向注册中心发包。

## 单机构建与手动汇集

1. 固定一个可公开取得的提交。三台受信任的主机使用同一提交的干净检出及相同的 .NET 10 SDK 补丁。按照 [README](../README.md#单独准备未签名预览包) 安装工具，在 Windows x64、Linux x64 和 macOS arm64 各执行一次 `build`。每次使用空目录，保留日志和单机 `SHA256SUMS`。
2. 也可以手动运行 **Driver bundles**，选择预览分支并只勾选 `preview`。检查运行的 head SHA。该工作流每台主机独立验包，只有日志，不保存或上传文件。需留存实际产物时，在受控主机上运行本地命令。
3. 从三台主机将每份通过检查的原始输出目录安全汇集到同一主机的 `artifacts/preview/{win-x64,linux-x64,osx-arm64}`。传输前后独立比对可信日志记录的哈希。不要执行第三方提供的未验证文件。运行以下汇总命令。

```sh
python -B -m scripts.preview_release collect --inputs artifacts/preview --output artifacts/combined
```

每个输入目录要求七件产物和一份校验清单。脚本校验输入清单、版本、许可、源码提交、NuGet 三平台映射和 npm 依赖。公共工具索引、SDK 和 npm 主包统一取 Linux x64 构建，平台专用文件各取一份。输出是 15 个文件和一份新的 `SHA256SUMS`，不得用其他同名包覆盖。

4. 把同一份 `artifacts/combined` 复制到三台原构建机，保留构建时的 .NET 依赖缓存用作第三方插件的离线依赖源。各自核对汇总清单后执行以下命令。

```sh
python -B -m scripts.preview_release verify --directory artifacts/combined
```

工具安装使用隔离配置及空缓存，从五包源按本机 RID 选择实现。插件样例显式引用选定的 SDK，校验还原包与源包的字节。npm 本地试装同时指定主包和本平台依赖，不访问远端 registry。Python 用隔离环境安装相应 wheel。三平台都要通过驱动测试、许可、原生文件逐项比对和回环测试。还需在默认系统保护下验证实际下载体验。未签名文件可能受 [Windows SmartScreen](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation) 或 [macOS Gatekeeper](https://support.apple.com/en-us/102445) 限制。不要关闭系统保护。

## 操作员分发前检查

- 对照 [SOURCE.md](../SOURCE.md) 和 [第三方声明](../THIRD-PARTY-NOTICES.md) 核实完整对应源码可免费获得，确认 Bambu 机型数据和 CA 集合可再分发。当时要求未核清前只在受控环境验包，此项已由文首补注更新。确认各包名、作用域和版本可用，审核最终哈希及可信构建来源。只有操作员在明确批准后才可使用发布凭据。
- **NuGet** 使用同一组五个包。三个 `Faber.Cli.<rid>` 与 `Faber.Sdk` 可用后再放出 `Faber.Cli` 索引。固定 `0.2.0-rc.1` 复测三平台安装和插件消费。
- **npm** 三个同版本 `@fengb3/faber-{win32-x64,linux-x64,darwin-arm64}` 就绪后再放出 `@fengb3/faber`。先核实 `@fengb3` 作用域的写入权限，逐件确认公开访问和 [rc 标签](https://docs.npmjs.com/cli/v11/commands/npm-dist-tag/)，不移动 `latest`。用空缓存仅安装主包验证可选依赖分派，不省略可选包。手工试装必须在新建临时目录内先创建独立的私有 `package.json`，显式指定该目录为 `--prefix`，使用 `--no-save --package-lock=false --ignore-scripts`。禁止依赖 npm 自动寻找上层项目。Linux x64 面向 glibc，其他架构及 musl 未验收。
- **PyPI** 仅选择 `faber-cli` 的三个 `0.2.0rc1` wheel。Windows 使用 win_amd64，Linux 按本次 auditwheel 输出，macOS 以实测主版本标记 arm64。复测限定版本的安装。
- **GitHub** 预览标识为 `v0.2.0-rc.1`。核对目标提交、三份原生归档、对应源码、各渠道版本和校验清单，显著注明未签名与公证限制。标记为预发布，不替代正式最新版。记录实发文件与下载位置，任何文件变化都需重新验包。

## PyPI 受信发布入口

首次创建项目时，按 [PyPI 的 Pending Publisher 指引](https://docs.pypi.org/trusted-publishers/creating-a-project-through-oidc/) 设置项目 `faber-cli`、GitHub 所有者 `fengb3`、仓库 `Faber`、工作流文件名 `publish-pypi.yml`、环境 `pypi`。项目已存在时由项目所有者设置同样的 Trusted Publisher。保留 GitHub 环境的 `main` 分支限制及所有者审批。

[发布工作流](../.github/workflows/publish-pypi.yml) 只接受仓库所有者在 `main` 手动发起的新运行。入口无参数，禁止选择其他运行或任意文件。[审核清单](../.github/pypi-preview.json) 固定构建运行、提交、附件 ID、附件散列及三个 wheel 的文件名和 SHA-256。变更清单需要重新审核。来源必须是同仓库由所有者触发的 Driver bundles，首次运行的三项构建、一次汇集及三项复验须全部成功。

准备作业只读取并校验已固定的附件。清单中附件 ID 或哈希为空时禁止发布。只有审批后的发布作业可申请 [OIDC 令牌](https://docs.pypi.org/trusted-publishers/using-a-publisher/)，该作业不检出仓库或执行包内代码。触发前须核对环境、发行决定、附件有效期和目标版本状态。若运行中途失败，先查 PyPI 实际已有文件，禁止盲目重试或重用已有版本号。

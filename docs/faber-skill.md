# Faber Agent Skill 路线与验证

[安装方法](../README.md#安装-faber-agent-skill) · [Skill 入口](../skills/faber/SKILL.md) · [Agent Skills 规范](https://agentskills.io/specification)

Skill 版本独立于 [CLI 路线图](../ROADMAP.md)。每个里程碑在独立分支开发，先同步最新主线，核对公开包与源码版本，重跑该阶段及此前的离线用例。涉及机器的验证另行取得授权，记录平台、驱动、设备、实测和缺口。验收后逐次评估是否提 PR，按仓库要求通过 Code quality 后再合入。合入、分发和 CLI 发布分别决策。

| 阶段 | 范围与验收 |
| --- | --- |
| 0.1  单机助手 | 本分支实现。发现已登记设备和可查范围，区分部分失败，按授权处理发送与当前任务，用一次截图和新读数核实结果。验证见下文。 |
| 0.2  预检与诊断 | 规划。需要可复核的切片元数据、盘与挤出机映射、耗材和喷嘴报告样本。只读输出每项依据和缺口，覆盖多盘、缺料、规格冲突和旧驱动。未经批准不依赖新 CLI 接口。 |
| 0.3  授权监看 | 规划。依赖可用的事件来源、任务连续性证据和可撤销授权。限定设备、任务、时间窗、条件和允许动作。验证断线、换单、过期、去重和停止。授权不含控制时只能提示，证据不足不触发暂停。 |
| 1.0  跨 Agent 协作 | 规划。建立安装、更新和兼容矩阵，在各 Agent 对真实工具调用做行为回归。和切片 Skill 约定文件、选盘及参数来源的交接，验证版本不符可降级、切片完成不自动开打。 |

## 0.1 验证记录

基线为主线 `1238e74`，Windows x64。所有 CLI 检查使用临时 `FABER_HOME`。未连接打印机、读取真实登记或凭据、启动服务或执行设备写入。

- **命令实测**　公开 npm `@fengb3/faber@0.2.0-rc.1` 和主线 0.3.6（隔离的 .NET 10 构建，关闭原生插件构建）分别运行 `--version`、根帮助、`printer`、`printer camera`、`job` 及相关叶命令的 `--help`。两者空登记 `printer list`、`printer status` 均返回 `[]`。虚构缺失驱动的登记返回 `name`、`driver` 等字段，多机查询退出 1 且包含 `status=null`、`error.code=driver_unavailable`，只查 `job defaults` 返回空存储和空选项。
- **源码和文档比对**　参照 [CLI 输出](../src/Faber.Cli/ObservationOutput.cs)、[任务回执](../src/Faber.Cli/JobCommands.cs)、[任务契约](../src/Faber.Sdk/IPrinterJobDriver.cs) 和[拓竹实现](../src/Faber.Drivers.Bambu/BambuJobSession.cs)，与 `v0.2.0-rc.1` 对照。成功状态、部件报告、喷嘴检查、设备控制及终止证据均未经本轮真机验证。
- **本地安装**　用 Vercel Skills CLI 1.11.0，临时 HOME、用户配置和消费项目，禁用遥测。分别以只包含 `skills/` 的本地仓库布局和独立子目录为源，执行 `skills add <本地路径> --list` 和 `skills add <本地路径> --skill faber --agent codex --project --copy --yes`，各发现一个 Skill 并核对安装文件。未验证远端分发、升级或其他 Agent 的加载。
- **结构与脚本**　通过 skill-creator 的 `quick_validate.py` 和相对链接检查。Git Bash、PowerShell 7 和 Windows PowerShell 5.1 使用模拟 Faber 与真实 FFmpeg 转换合成帧，并解码 PNG 核对尺寸和像素。覆盖路径与参数转义、npm 布局、工具缺失、非零退出、超时、空帧、坏帧、旧图及同名文件竞争。未在 Linux 或 macOS 原生系统执行。

## 离线复验

需要 Node.js 22+、Bash、PowerShell 7。Windows 另测 Windows PowerShell 5.1。将 `TEST_FFMPEG` 设为含 libx264 的独立 FFmpeg 可执行文件绝对路径。Windows 将 `TEST_BASH` 指向 Git Bash，必要时用 `TEST_PWSH` 指定 PowerShell 7 路径。从仓库根目录执行

```sh
node --test tests/skill/replay.test.mjs tests/skill/snapshot.test.mjs
```

[截图测试](../tests/skill/snapshot.test.mjs)使用临时工具目录。另一个[回放测试](../tests/skill/replay.test.mjs)从指南提取命令，用合成调用记录和反例检查授权范围、发送次数和暂停证据。它检查示例及测试中的判据，无法证明 Agent 会选择正确的动作。

以下是本轮按指南手工走查的输入和结论。尚未做独立 Agent 端到端测试。后续可向隔离 Agent 只提供请求和模拟返回，验收实际调用记录及回答。

| 用户请求和模拟返回 | 应观察到的行为 |
| --- | --- |
| “只检查能不能打”。多盘，喷嘴绑定未知 | 只读列出缺口，不传文件，不选盘。 |
| “只传过去”。`success=true`，`deviceTaskId=null` | 一次发送，不加 `--print`，只报存储。 |
| “开打”。核对通过后发送超时，状态暂时查不到 | 结果未知，核对现场，不能补发。 |
| “暂停这单”。前后均为同名文件，设备任务号从 41 变成 42 | 不把后者归入授权，不继续控制。 |
| “刚才暂停了吗”。`accepted`，读回为空、未知或未匹配 | 分别说明受理和读回，仍待确认。 |
| “哪台空闲”。一台运行中，另一台查询失败 | 保留成功项，离线项不能判空闲。 |
| “看一眼”。有旧图，新取帧失败 | 保留旧文件，明确本次无可用画面，不干预。 |

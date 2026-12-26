# 从根 Issue 发起看板任务

[任务 #62](https://github.com/fengb3/Faber/issues/62) · [个人项目 #4](https://github.com/users/fengb3/projects/4/views/2) · [工作流](../.github/workflows/board-intake.yml) · [脚本](../scripts/board_intake.py)

接收通知后的认领、去重与恢复见[协调者手册](board-coordination.md)。

## 提交和撤回

由 **fengb3** 在 **fengb3/Faber** 新建普通 Issue，写清目标、范围、验收条件。Bug 补充复现步骤、预期和实际结果，先脱敏。提交前在侧栏选择 `agent:ready`，再点一次创建即可。已有根 Issue 也可以由本人检查内容后加这个标签。[GitHub 创建带标签的 Issue 时会逐个发送加标事件](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/trigger-a-workflow)，入口只监听 `issues.labeled`，避免和 `opened` 重复处理。普通草稿、子任务、第三方 Issue、评论和看板状态变化都不能启动任务。

| 标记或字段 | 用途 |
| --- | --- |
| `agent:ready` | 维护者本人授权当前范围。移除可撤回尚未消费的授权。 |
| `agent:paused` | 暂停。解除后需要重新授权。 |
| `acceptance:blocked` | 验收阻塞，同样停止接单。停止类标签忽略大小写，曾暂停后解除也需重新授权。 |
| `agent:running` | 协调者已认领。先核对现有任务，勿为补发而清除此标签。 |
| Status、版本、类别 | 入口不写这些字段。新卡遵循项目默认规则，协调者按仓库约定维护。 |

通知已发出或任务已开始时，撤标不能撤销已完成的操作。需要中止时同时联系协调者确认暂停。

## 启用

1. 经评审将入口合入默认分支 `main`。确认上述三个仓库标签存在，检查项目内置自动化和仓库工作流写入权限。只允许受信任的维护者修改工作流和接触仓库 Secrets。
2. 沿用 [Dashboard 的项目凭据](dashboard-coordination.md) `FABER_PROJECT_TOKEN`，需要读取本仓 Issue 和读写 fengb3 的个人 Projects。仅项目查询与添加卡片使用此令牌。内置 `GITHUB_TOKEN` 只读 Contents、Issues 和 Actions，分别用于检出默认分支脚本、核验当前状态和查询本工作流运行记录。
3. 核对仓库外已有的 Orca `webhook.call` 自动化。过滤 `body.kind = faber.board.ready.v1` 和 `body.repo = fengb3/Faber`，仅选 `pick=body.kind,body.repo,body.issue`，按 `subject-from=body.issue` 分组，`runs-in chat`、`results-to chat` 指向负责协调的同一 Bot 聊天。确认使用[协调提示和持久目录](board-coordination.md)，不要为同一入口再建一份自动化。
4. 由所有者在本机 Orca 自动化卡片点 **Copy URL**，亲自在 GitHub **Settings → Secrets and variables → Actions → Repository secrets** 设置 `FABER_ORCA_BOARD_URL`。CLI 不能显示或推导该地址。不要把地址发给 Agent、写到命令行、日志或 Issue。确认 **Actions → Board intake** 已启用。缺少任一密钥时在加卡前失败。

## 授权、去重和投递

- 仓库 ID 必须为 `1475297083`，仓库所有者、Issue 作者、运行发起人、事件发送者、当前授权的加标人均需匹配 fengb3（用户 ID `45181245`）。脚本核验 Issue 和标签节点 ID、开放状态、原生父项、最近编辑者和时间线。只接受一个小时内的首次运行。Issue 更新和加标时间允许相差最多 5 秒，以较早者为界，同秒或此后发生的编辑、改标题、撤标、暂停、认领、关闭重开、转移或父项变化均使授权失效。已有编辑需由本人最后编辑。
- 每个 Issue 串行处理。工作流查询[运行记录](https://docs.github.com/en/rest/actions/workflow-runs#list-workflow-runs-for-a-workflow)，同一编号和事件更新时间仅最早的授权运行可以继续。Actions 记录和相关时间线从事件前一分钟起查询。任一列表超过 100 条、数据不全或权限不足均停止，需人工核对。
- 按 Issue 节点查询含归档项的项目关联。只复用唯一有效的 #4 卡。缺卡时先分页遍历全项目（含草稿、旧主项和归档），核对总数和唯一 ID。标题经 Unicode 规范化、忽略大小写和标点后相互包含或序列相似度至少 0.8、清单不完整或不可见时停下。由维护者核对范围，明确复用或手动关联正确 Issue 后再授权。标题比较不能识别所有同义改写，协调者仍须按范围复查。不会转换或覆盖草稿。无歧义时重新核权后[添加到项目](https://docs.github.com/en/issues/planning-and-tracking-with-projects/automating-your-project/using-the-api-to-manage-projects)，已有卡和新卡都回读核对卡片 ID。
- 通知前再次核对同一授权。只向密钥指定的 HTTPS 地址 POST 一次 JSON，例如 `{"kind":"faber.board.ready.v1","repo":"fengb3/Faber","issue":91}`。不转发正文、标题、令牌、日志或运行参数。连接和读写超时设为 10 秒，不跟随重定向，不输出响应正文。HTTP 2xx 只证明端点回应，不能证明已入队、唤醒或认领。
- GitHub 与接收端之间没有事务。运行记录可能延迟、被删除，排队运行可能被替换，最后一次读取后仍可能撤回或重复通知。**协调者必须独立回查当前授权和任务状态，按根 Issue 去重并认领后才能派工。** 接收成功无法证明已经认领、合并或验收。

## 排查、重投和回退

在 **Actions → Board intake** 找到对应编号和时间的运行。区分任务被跳过、脚本拒绝、配置或 API 失败、卡片回读不符和通知错误。失败时核对卡片和协调者记录。投递超时也可能已送达，工作流会保留已加入的卡片。

确认尚未认领、范围无误且故障已修复后，由 fengb3 移除 `agent:ready`，等到下一秒再重新添加。相同操作也适用于过期、编辑、解除暂停和漏投。**Re-run jobs** 会被跳过。不要批量为积压任务加标。

停用时先在 Actions 禁用 **Board intake**，取消尚在进行的运行，复核已投递任务。需要撤销入口凭据时只移除或轮换专用地址，保留 Dashboard 共用的项目令牌。代码回退通过 PR 撤回本入口文件，保留历史卡片与原字段，按实际认领情况人工处理未完成任务。

## 验证

在仓库根目录运行 `python -B -m unittest discover -s tests/board_intake -v` 和 `actionlint .github/workflows/board-intake.yml`。本地模拟覆盖授权、撤回、重复、补发、项目权限、回读、超时与脱敏。只读 API 已核对原生父项、事件时间线和项目关联查询。

合入并配置后，由维护者另行授权一次真实验收。提交一张明确范围的测试根 Issue，对照 Actions、项目卡和协调者认领记录，再验证重复通知不会重复开工。实际事件、密钥权限、项目写入和端到端投递仍待验证。

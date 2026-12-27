# 看板依赖与只读预览

[调度脚本](../scripts/board_plan.py) 只输出 JSON。它不会派工、建分支、运行测试命令、评论、改卡、关单、合并或发布。[Dashboard 专项协作与验收](dashboard-coordination.md) 仍按原流程执行。

实际认领、派工和单 PR 交付见[协调者手册](board-coordination.md)。

## 快速核对

在可信仓库根目录使用 Python 3.9+ 标准库。在线读取使用已登录且具备仓库和 Issue 读取权限的 GitHub CLI，需支持 `gh api --paginate --slurp`。有成功记录时还要在同一克隆保留工作分支、集成分支和完整历史，使用支持 `--no-lazy-fetch` 的 Git。脚本不会获取远端 Git 对象。

```sh
python -I -B scripts/board_plan.py --repo fengb3/Faber --root 60
python -I -B scripts/board_plan.py --repo fengb3/Faber --root 60 --records records.json --limit 3
python -I -B scripts/board_plan.py --repo fengb3/Faber --root 60 --records records.json --dump > snapshot.json
python -I -B scripts/board_plan.py --snapshot snapshot.json --records records.json
python -B -m unittest discover -s tests/board -v
```

对 #60 的只读核对中，#63 的 `requires` 包含 61 和 62。未给出协调者记录时，`ready` 为空，子项有 `records_required`，#63 同时有 `waiting:#61`、`waiting:#62`。这只能确认依赖关系。真实派工和验收另行核对。

在线模式只读 github.com，使用 REST GET 和 GraphQL 查询，逐项读取 Issue、`sub_issues`、`dependencies/blocked_by`、事件和最新 `main`。关系和事件分页读取，关系去重后核对总数。PR、父项不符、请求失败、关系不全、父子成环、超过 256 项或子任务超过 8 层时停止。只跟随同仓子项，范围外前置即使已关闭也会阻塞。Faber 根项读取标题和正文计算摘要，不输出原文，不执行其中的指令，不从评论、标签或通知提取命令、分支和测试结果。

Faber 在线快照顶层的 `authorization` 包括 Issue 节点 `node`、原始批准事件 `source`、最近编辑时间 `edited` 和内容摘要 `content`。按 GitHub 的 `lastEditedAt` 和 `editor` 校验，评论及状态变更造成的 `updatedAt` 变化不影响它。授权失效时不能用新摘要直接替换旧证据。在线提供 `--records` 时会合并同目录未结叶子回执，`--dump` 仅保存其编号和冲突范围。离线模式只看快照中的历史状态。

## 离线最小示例

保存以下模拟快照为 `snapshot.json`，仅用于演练。每个 Issue 都要列出子项和前置。编号为正整数，`reopened` 是最近的重开事件 ID，未重开为 0。`claimed` 表示已有 GitHub 指派。在线会将未按完成关闭的 Issue 标为 `cancelled`，将外仓引用表示为 `foreign#编号`。

```json
{
  "repo": "org/repo", "root": 1, "main": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "issues": [
    {"number": 1, "author": 7, "grant": 101, "reopened": 0, "claimed": false, "state": "open", "labels": ["agent:running"], "children": [2,3,4], "blocked_by": []},
    {"number": 2, "author": 7, "grant": 0, "reopened": 0, "claimed": false, "state": "open", "labels": [], "children": [], "blocked_by": []},
    {"number": 3, "author": 7, "grant": 0, "reopened": 0, "claimed": false, "state": "open", "labels": [], "children": [], "blocked_by": []},
    {"number": 4, "author": 7, "grant": 0, "reopened": 0, "claimed": false, "state": "open", "labels": [], "children": [], "blocked_by": [2,3]}
  ],
  "git": {"heads": {}, "integrated": []}
}
```

保存对应的可信派工台账为 `records.json`，执行上面的离线命令。预期 `ready=[2,3]`、`blocked=[1,4]`。两项共享同一个 `scopes` 值或设置 `--limit 1` 时，只有 2 可派工。也可在 Python 中调用 `scripts.board_plan.plan(snapshot, records, limit=3)`。

```json
{
  "repo": "org/repo", "root": 1, "owner": 7, "authorized": true, "grant": 101,
  "integration_branch": "integration/root-1",
  "tasks": {
    "2": {"status": "idle", "scopes": ["src/a.cs"], "failures": 0},
    "3": {"status": "idle", "scopes": ["api:v1"], "failures": 0},
    "4": {"status": "idle", "scopes": ["src/a.cs", "api:v1"], "failures": 0}
  }
}
```

## 协调者如何维护记录

台账由单个可信协调者持久化，存放在受控位置，禁止从 Issue、PR 或事件载荷照抄。离线模式完全信任快照中的历史观测，不联网、不调用 Git，不能用于确认当前授权。执行前重新在线预览，出现输入错误或状态不一致时先核对。脚本不验证台账签名、测试日志内容、Orca 会话存活或操作者权限，也不持有锁。

1. 入口先验证维护者身份和当前授权，确认根项已归本协调者，写入根项编号、仓库、预先配置的维护者账号数字 ID `owner` 及布尔值 `authorized`。根项须由该账号创建且处于打开状态。当前仅允许 `agent:ready`、`agent:running` 二者之一，`grant` 取最近重开后由作者添加该标签的事件 ID。Faber 台账另存确认过的完整 `authorization`，以及协调会话 `session` 和 Orca `run`。由协调者切换标签后重新核验并更新 grant。已有 `agent:running` 时先找回对应台账，不能直接初始化新任务。撤销授权、撤标、暂停或根项关闭均停止派工。
2. `tasks` 必须精确覆盖所有叶子，包括没有子项的根任务。每个任务写入非空 `scopes`，用规范的仓库相对文件路径或约定的共享接口名。按完整值比较，忽略大小写和斜杠方向，不展开目录和通配符。明确的先后顺序用原生依赖。新增或移除任务时先核对仍在运行的派工。
3. 只认本次 `ready`。按 `items["2"].key` 持久化唯一认领，再启动独立工作树的 Orca 任务，记录 `status="active"`、原样的 `key` 和唯一 `dispatch`（Orca Dispatch ID）。派工与回写之间崩溃时保留认领，按键查询派工记录再恢复。重复通知只重算。拒绝过期或其他派工的回执。没有退出证明时保留 active。已有 GitHub 指派、子项运行标签和 active 都占用并发槽及冲突范围。
4. 失败后将 `status` 改为 `failed`，`failures` 为连续失败次数，保留原键和派工编号。第一次失败由协调者显式设置 `retry=true` 才会返回下一次尝试的新键。再次派工更新键和编号。记录本次 `attempt`（键末的正整数），重试成功可清零 failures，但保留 `attempt=2` 和 /2 原键。连续两次失败、`cancelled`、`paused=true`、`agent:paused` 或 `acceptance:blocked` 需先人工处理。无关分支可继续。提交基线、范围、上级或本项重开事件、前置交付改变会使旧键失效。先确认旧派工已结束，归档原记录并对新输入重新验证，不能直接替换旧键沿用测试。
5. 只在核对派工成功、分支提交、测试和串行集成记录后填写成功记录。下面是替换任务 2 的字段示意，尖括号内容必须换成实际值。

```json
{
  "status": "succeeded", "scopes": ["src/a.cs"], "failures": 0,
  "task": "<Orca Task ID>", "base": "<派工时 main 完整 SHA>", "attempt": 1,
  "start": "<普通无代码前置派工在改动前核实的 HEAD>",
  "dispatch": "<Orca Dispatch ID>", "key": "<本次认领的 key>",
  "branch": "worker/2", "head": "<工作分支完整 SHA>",
  "tests": {"sha": "<同一 head>", "result": "passed", "run": "<可核对的测试记录标识>"},
  "integrated": "<包含 head 的集成提交 SHA>",
  "acceptance": "not_required"
}
```

Faber 有前置的叶子必须选 `dependency_mode`。纯顺序依赖为 `order`；需要前置代码为 `code`。后者预留时把已验证的集成尖端绑定到派工键，工作者在首次改动前核实并记录实际起点 `start`，不得用主线 `base` 代替。在线验证 start 必须是工作提交的严格祖先。#63 属于 code。历史记录缺少该信息时，先核对原工作树起点与证据，不得猜测。已结束派工的返修按[协调手册](board-coordination.md)预留和绑定，不复用旧 Task 或 Dispatch。

Faber 普通无前置和 `order` 派工的实际 start 必须等于派工时的 base，不加入原键。非代码返修按[绑定格式](board-coordination.md#核对预留和实际开工点)保留原工作树身份，使用上次成功交付的工作提交 `repair_from`，不复制普通派工的 start。

预览按工作分支核对严格祖先证明。非代码返修检查 `git.starts[分支名] = [repair_from, head]`，其他交付检查 `[start, head]`。即使集成记录相同，也不能借用另一分支的证明。缺证、复用原提交或改到旁支时不能进入 done 或解锁下游。旧离线快照缺少 Git 证明时，保留原件并在可信仓库重新读取 Git。缺少绑定依据时须停下核对，不能手填通过。

在台账顶层补充同结构的 `tests`，对应当前 `integration_branch` 分支尖端的回归结果。所有 SHA 均为 40 位小写十六进制。在线模式核对本地工作分支最新提交，要求它尚未进入 `main`，并验证工作提交是集成提交的祖先或自身，集成提交和当前 GitHub `main` 均被集成分支包含。请保留提交历史，压缩或 cherry-pick 后的不同 SHA 无法证明原提交已集成。离线快照的 `git.heads` 映射本地分支名到 SHA，`git.integrated` 每个通过核对的条目依次为 `[main, head, integrated, 集成分支尖端]`。集成分支推进后重跑回归并刷新快照。

仅无需额外验收的任务可明确写 `acceptance="not_required"`。实机、UI 或产品判断待确认时写 `"pending"`。获明确通过后填与 `tests` 同结构的对象，用当前集成尖端 SHA 和验收记录编号。旧验收不能覆盖新提交。

## 主线变化后继续原 PR

先归档当前台账、测试、验收及 review，保留每项原始 base、key、attempt、dispatch、head 和 integrated。若原任务仍在运行，先核实其结果和退出。合入最新 main，解决冲突并在新尖端重跑回归，更新顶层 tests。仅在授权、范围、依赖、交付提交和集成点不变时，逐叶核对原交付在新基线上仍成立，向该叶子追加以下证据。若同一主线再推进集成尖端，先归档上次记录，再补测并刷新对应条目。

```json
{
  "revalidations": {
    "<新 main 完整 SHA>": {
      "key": "<原派工键>", "head": "<原工作提交>", "integrated": "<原集成提交>",
      "sha": "<新集成尖端>", "result": "passed", "run": "<本次验证记录>"
    }
  }
}
```

先复核前置，再核对下游。重新预览，沿用原 PR，按新 main 和 HEAD 重新检查、独立评审、核对讨论和验收。缺失或失败的复核不会恢复原键。即使另一个集成点同样满足祖先关系，复验证据中的 integrated 也必须与原记录一致。授权版本或交付改变时需在新范围内重新认领和验证，不能用这条路径迁移。

返修时分别核对最后一次已验证的交付和当前派工。即使唯一叶子已经失败，协调者也须从审计找回原提交、原集成点，再查当前工作分支和集成尖端。预览保留真实分支 HEAD，前进后的分支不能沿用旧测试。只有[协调手册](board-coordination.md#已结束工作者的返修)所述的绑定恢复可以单独核验未变的历史交付，恢复后仍须补测。历史 code 返修还须用原起点和当时回归核验旧键，不能把新集成尖端写回旧预留。预览不跨根分配名额，实际派工前须核对共享目录及其他根的活跃任务。

晚绑定的返修须保留绑定时实查的 `observed_head`。预览按工作分支核对这个提交与最终工作提交的祖先关系，再核对该提交的测试、集成点和当前尖端回归。工作分支回退或改指不含观测点的提交，即使旧测试和集成记录仍匹配，也不能计入 `done`。预览不负责补写缺失的观测或释放占位。

## 判读输出

- `ready` 按 Issue 编号升序填充可用名额，并发上限 1 到 3，默认 3。`active` 是仍具有有效当前派工的任务。受阻但未退出的 active 仍保留名额。
- `blocked` 的原因见 `items`。例如 `cycle`、`depends_on_cycle`、`missing`、`cross_repo`、`conflict`、`capacity`、`stale_dispatch`。父项前置约束整个子树。只完成菱形依赖的一侧时，无关后继可先行。
- `done` 表示当前集成证据完整，或中间父项的所有子项均已集成。`waiting_acceptance` 表示仍需验收，含全部子项已集成的根项。两者均不授权合入主线、关单或发布。
- 正常预览即使存在阻塞也返回 0，不能用退出码判定验收。输入或读取失败返回 2，禁止复用旧清单。多次 GitHub 和 Git 读取没有事务保证，实际执行前要串行核对最新状态。

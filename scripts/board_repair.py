"""Validate trusted Home projections. Never contact Orca or run commands from evidence."""
import re

from scripts import board_plan as board
from scripts.board_plan import positive, require


def reference(value):
    return isinstance(value, str) and bool(value.strip())


def unique(records, audits, pending, task, dispatch):
    known = list(records["tasks"].values()) + [a["record"] for a in audits] + pending
    for receipt in [*audits, *pending]:
        if receipt.get("lineage"):
            link = receipt["lineage"]["publication"]["link"]
            known.append(dict(task=link["task_id"], dispatch=link["id"]))
    require(all(t.get("task") != task and t.get("dispatch") != dispatch for t in known),
            "任务或派工已经用于其他预留、提交 PR 或结清记录")


def check_link(link, run, task, dispatch, parent):
    require(re.fullmatch(r"task_[\w-]+", task) and re.fullmatch(r"ctx_[\w-]+", dispatch)
            and re.fullmatch(r"run_[\w-]+", run)
            and link == dict(run_id=run, task_id=task, id=dispatch, follow_up_of_dispatch_id=parent),
            "dispatch-show 身份、Run 或直接前序不符")


def sent(response, link, run, parent):
    result = response.get("result", response)
    require(("result" not in response or set(response) <= {"result", "ok"})
            and set(result) <= {"ok", "taskId", "dispatchId", "runId", "followUpOf"}
            and response.get("ok", True) is True and result.get("ok", True) is True
            and result.get("runId", run) == run and result["followUpOf"] == parent,
            "需原始成功 send 投影，结果未知或关联不符")
    check_link(link, run, result["taskId"], result["dispatchId"], parent)


def completed(step, records, outcome):
    link, exit_record = step["link"], step["exit"]
    require(set(step) == {"creator", "worker", "started", "finished", "outcome", "evidence", "link", "exit"}
            and set(exit_record) == {"state", "task", "dispatch", "run", "observed", "evidence"}
            and step["creator"] == records["session"] and reference(step["worker"])
            and step["outcome"] == outcome and reference(step["evidence"])
            and exit_record["state"] == "exited" and reference(exit_record["evidence"])
            and exit_record["evidence"] != step["evidence"]
            and exit_record["run"] == link["run_id"] == records["run"]
            and exit_record["task"] == link["task_id"] and exit_record["dispatch"] == link["id"]
            and all(map(positive, (step["started"], step["finished"], exit_record["observed"])))
            and step["started"] < step["finished"] <= exit_record["observed"],
            "缺少匹配的 Task 结果、执行者身份、实际退出或有序时间证据")
    return exit_record["observed"]


def unchanged(trace, link, old, tip):
    head = old["head"]
    require(board.sha(head) and reference(old["worktree"]) and board.sha(tip), "缺少工作树或交付 SHA")
    tree = board.git("rev-parse", "--verify", head + "^{tree}")
    oid = tree.stdout.decode().strip()
    require(tree.returncode == 0 and board.sha(oid), "无法核实原工作提交的树")
    state = dict(branch=old["branch"], worktree=old["worktree"], head=head, tip=tip, tree=oid, status=[])
    require(set(trace) == {"before", "after", "changes", "evidence", "link"}
            and trace["before"] == trace["after"] == state and trace["changes"] == []
            and trace["link"] == link and reference(trace["evidence"]),
            "缺少该派工前后干净快照或全程无改动记录")


def check_tip(old, tip, current):
    require(board.sha(tip) and board.sha(current) and board.sha(old["integrated"])
            and all(a == b or board.git("merge-base", "--is-ancestor", a, b).returncode == 0
                    for a, b in ((old["integrated"], tip), (tip, current))),
            "原交付、预留尖端与现 PR 不在同一集成历史")


def publication_refs(lineage):
    origin, step = lineage["origin"], lineage["publication"]
    return {origin["evidence"], origin["exit"]["evidence"], step["evidence"], step["exit"]["evidence"],
            lineage["instruction"]["evidence"], lineage["git"]["evidence"]}


def publication(lineage, records, audit, pr, reservation):
    old, origin, step = audit["record"], lineage["origin"], lineage["publication"]
    require(set(lineage) == {"delivery", "origin", "publication", "instruction", "send", "git"}
            and old["status"] == "succeeded" and old.get("repairs", 0) == 0, "只支持原开发后唯一的提交 PR 步骤")
    check_link(origin["link"], records["run"], old["task"], old["dispatch"], None)
    end = completed(origin, records, "succeeded")
    require(origin["evidence"] == audit["evidence"], "开发退出证据与原审计不符")
    branch, tip = records["integration_branch"], reservation["head"]
    check_tip(old, tip, pr["head"]["sha"])
    delivery = dict(root=records["root"], issue=audit["issue"], key=old["key"], branch=old["branch"],
                    worktree=old["worktree"], head=old["head"], integrated=old["integrated"],
                    integration_branch=branch, tip=tip, pr=pr["number"])
    instruction = lineage["instruction"]
    require(set(instruction) == {"kind", "target", "delivery", "sent", "evidence"}
            and reservation["branch"] == branch and instruction["kind"] == "create_pr"
            and instruction["target"] == old["dispatch"] and reference(instruction["evidence"])
            and instruction["delivery"] == lineage["delivery"] == delivery
            and positive(instruction["sent"]) and end < instruction["sent"] <= step["started"]
            and origin["worker"] == step["worker"], "中间步骤与原交付、PR 预留、作者或顺序不符")
    sent(lineage["send"], step["link"], records["run"], old["dispatch"])
    completed(step, records, "succeeded")
    unchanged(lineage["git"], step["link"], old, tip)
    require(len(publication_refs(lineage)) == 6, "中间步骤证据重复")
    return step["link"]


def check_send(receipt, records, audit, delivery, failure):
    proof, link, lineage = receipt["proof"], receipt["link"], receipt["lineage"]
    previous = receipt["previous"]["dispatch"]
    parent = lineage["publication"]["link"]["id"] if lineage else previous
    sent(receipt["response"], link, records["run"], parent)
    require(link["id"] == receipt["dispatch"] and link["task_id"] == receipt["task"]
            and link["id"] != parent and (not lineage or link["task_id"] != lineage["publication"]["link"]["task_id"]),
            "返修身份重复或成环")
    if not lineage and proof is None and failure is None:
        return  # Original direct bind contract.
    require(proof, "缺少原发送记录")
    previous_exit = 0
    if lineage:
        previous_exit = lineage["publication"]["exit"]["observed"]
        require(proof["worker"] == lineage["origin"]["worker"] and proof["evidence"] not in publication_refs(lineage),
                "缺少独立的原作者返修发送记录")
    elif failure is not None:
        require(failure.get("origin"), "缺少直接前序退出记录")
        previous_exit = direct_exit(failure["origin"], records, audit, proof)
    elif "failure" in audit:
        previous_exit = audit["failure"]["completion"]["exit"]["observed"]
    require(set(proof) == {"target", "key", "reason", "run", "task", "dispatch", "worker", "creator",
                           "evidence", "sent", "reserved", "pr", "head", "integrated", "tip"}
            and proof["creator"] == receipt["session"] and reference(proof["worker"])
            and proof["pr"] == receipt["pr"] and proof["head"] == delivery["head"]
            and proof["integrated"] == delivery["integrated"] and proof["tip"] == receipt["previous_tests"]["sha"]
            and proof["target"] == previous and proof["key"] == receipt["key"]
            and proof["reason"] == receipt["reason"] and proof["run"] == link["run_id"]
            and proof["task"] == link["task_id"] and proof["dispatch"] == link["id"]
            and reference(proof["evidence"]) and positive(proof["sent"]) and positive(proof["reserved"])
            and previous_exit < proof["reserved"] < proof["sent"],
            "原发送记录与预留、目标、派工或时间不符")
    if failure is not None:
        failure_exit(failure, records, receipt, delivery)


def direct_exit(origin, records, audit, proof):
    old = audit["record"]
    parent = audit.get("link", {}).get("follow_up_of_dispatch_id")
    check_link(origin["link"], records["run"], old["task"], old["dispatch"], parent)
    require(origin["worker"] == proof["worker"] and origin["evidence"] == audit["evidence"],
            "返修发送记录与原派工不符")
    return completed(origin, records, old["status"])


def failure_exit(failure, records, receipt, old):
    step, proof = failure["completion"], receipt["proof"]
    completed(step, records, "failed")
    fields = {"completion", "git"} if receipt.get("lineage") else {"completion", "git", "origin"}
    require(set(failure) == fields and step["link"] == receipt["link"]
            and proof["sent"] <= step["started"]
            and step["worker"] == proof["worker"], "失败派工与原发送记录不符")
    unchanged(failure["git"], step["link"], old, receipt["previous_tests"]["sha"])
    refs = [step["evidence"], step["exit"]["evidence"], failure["git"]["evidence"], proof["evidence"]]
    if receipt.get("lineage"):
        refs.extend(publication_refs(receipt["lineage"]))
    else:
        refs.extend([failure["origin"]["evidence"], failure["origin"]["exit"]["evidence"]])
    require(len(set(refs)) == len(refs), "返修证据重复")

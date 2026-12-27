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


def shared_claims(directory, records, issue, snapshot, link, lineage):
    """Read all roots while holding the shared coordinator lock. Never edit another root."""
    root = records["root"]
    task = records["tasks"][str(issue)]
    identities = [task]
    if link:
        identities.append(dict(task=link["task_id"], dispatch=link["id"]))
    occupied = {}
    foreign = []
    for path in directory.glob("faber-*-leaf-*.json"):
        receipt = board.load(path)
        other_root = int(path.name.split("-")[1])
        n = receipt["issue"]
        require(board.positive(other_root) and board.positive(n) and isinstance(receipt["scopes"], list)
                and receipt["scopes"] and all(reference(scope) and scope.strip() == scope for scope in receipt["scopes"])
                and path.name == f"faber-{other_root}-leaf-{n}.json", "未结预留身份或范围不明")
        if (other_root, n) == (root, issue):
            lineage = receipt.get("lineage") or lineage
            identities.extend([receipt, receipt.get("previous", {}), receipt.get("verified_source", {})])
            continue
        occupied[other_root, n] = board.conflict_scopes(receipt)
        if other_root != root:
            require(n != issue, "其他根已预留同一任务")
            foreign.append(receipt)
    for n, t in records["tasks"].items():
        if int(n) != issue and t["status"] == "active":
            occupied.setdefault((root, int(n)), set()).update(board.conflict_scopes(t))
    if snapshot:
        for row in snapshot["issues"]:
            n = row["number"]
            claimed = row["claimed"] or (n != root and board.RUNNING in row["labels"])
            if n != issue and str(n) in records["tasks"] and claimed:
                occupied.setdefault((root, n), set()).update(board.conflict_scopes(records["tasks"][str(n)]))
    require(len(occupied) < 3 and all(board.conflict_scopes(task).isdisjoint(s) for s in occupied.values()),
            "跨任务占位已满或范围冲突")
    for path in directory.glob("faber-*-audit-*.json"):
        if not path.name.startswith(f"faber-{root}-"):
            foreign.append(board.load(path))
        elif task.get("repairs"):
            audit = board.load(path)
            if audit["issue"] == issue:
                identities.extend(audit_identities(audit))
    if lineage:
        step = lineage["publication"]["link"]
        identities.append(dict(task=step["task_id"], dispatch=step["id"]))
    for entry in foreign:
        known = audit_identities(entry)
        for identity in identities:
            require(not any(identity.get(k) and identity[k] == t.get(k)
                            for t in known for k in ("task", "dispatch")), "跨根任务或派工身份重复")


def audit_identities(entry):
    identities = [entry, entry.get("record", {}), entry.get("previous", {}), entry.get("verified_source", {})]
    if entry.get("lineage"):
        step = entry["lineage"]["publication"]["link"]
        identities.append(dict(task=step["task_id"], dispatch=step["id"]))
    return identities


def check_link(link, run, task, dispatch, parent):
    require(re.fullmatch(r"task_[\w-]+", task) and re.fullmatch(r"ctx_[\w-]+", dispatch)
            and re.fullmatch(r"run_[\w-]+", run)
            and link == dict(run_id=run, task_id=task, id=dispatch, follow_up_of_dispatch_id=parent),
            "dispatch-show 身份、Run 或直接前序不符")


def sent(response, link, run, parent):
    result = response.get("result", response)
    require(("result" not in response or set(response) == {"result", "ok"})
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


def advanced_snapshot(snapshot, delivery, advance):
    """Verify the old delivery for this bind only. Never promote the later commit to tested."""
    facts = snapshot["git"]
    branch, head = delivery["branch"], delivery["head"]
    live = facts["heads"][branch]
    require(set(advance) == {"link", "worker", "worktree", "branch", "start", "head", "evidence", "key", "observed"}
            and reference(advance["evidence"]) and reference(delivery["worktree"])
            and advance["branch"] == branch and advance["worktree"] == delivery["worktree"]
            and advance["start"] == head and advance["head"] == live and live != head
            and board.sha(live) and board.sha(head) and board.sha(snapshot["main"])
            and board.git("merge-base", "--is-ancestor", live, snapshot["main"]).returncode == 1
            and board.git("merge-base", "--is-ancestor", head, live).returncode == 0,
            "未能核实原工作树、分支与返修快进历史")
    return dict(snapshot, git=dict(facts, heads={**facts["heads"], branch: head}))


def check_tip(old, tip, current):
    require(board.sha(tip) and board.sha(current) and board.sha(old["integrated"])
            and all(a == b or board.git("merge-base", "--is-ancestor", a, b).returncode == 0
                    for a, b in ((old["integrated"], tip), (tip, current))),
            "原交付、预留尖端与现 PR 不在同一集成历史")


def publication_refs(lineage):
    origin, step = lineage["origin"], lineage["publication"]
    return {origin["evidence"], origin["exit"]["evidence"], step["evidence"], step["exit"]["evidence"],
            lineage["instruction"]["evidence"], lineage["git"]["evidence"]}


def publication(lineage, records, audit, number, current_tip, reservation):
    old, origin, step = audit["record"], lineage["origin"], lineage["publication"]
    require(set(lineage) == {"delivery", "origin", "publication", "instruction", "send", "git"}
            and old["status"] == "succeeded" and old.get("repairs", 0) == 0, "只支持原开发后唯一的提交 PR 步骤")
    check_link(origin["link"], records["run"], old["task"], old["dispatch"], None)
    end = completed(origin, records, "succeeded")
    require(origin["evidence"] == audit["evidence"], "开发退出证据与原审计不符")
    branch, tip = records["integration_branch"], reservation["head"]
    check_tip(old, tip, current_tip)
    delivery = dict(root=records["root"], issue=audit["issue"], key=old["key"], branch=old["branch"],
                    worktree=old["worktree"], head=old["head"], integrated=old["integrated"],
                    integration_branch=branch, tip=tip, pr=number)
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


def enhanced(receipt):
    # A legacy reservation can acquire stronger evidence at bind time.
    return ("protocol" in receipt or receipt.get("requires_completion") is True
            or any(receipt.get(k) is not None for k in ("lineage", "proof", "advance", "origin")))


def check_observations(history):
    """Each observation belongs to one dispatch and purpose. Repeating an origin is a reference."""
    owners, refs = {}, {}

    def add(dispatch, purpose, ref):
        slot = (dispatch, purpose)
        require(reference(dispatch) and reference(ref) and ref.strip() == ref
                and owners.setdefault(ref, slot) == slot and refs.setdefault(slot, ref) == ref,
                "派工证据缺失、重复使用或与原用途冲突")

    def terminal(step, dispatch):
        require(step["link"]["id"] == dispatch, "完结证据派工错误")
        add(dispatch, "result", step["evidence"])
        add(dispatch, "exit", step["exit"]["evidence"])

    for entry in history:
        dispatch = entry.get("dispatch") or entry["record"]["dispatch"]
        if "evidence" in entry:
            add(dispatch, "result", entry["evidence"])
        for purpose in ("proof", "advance"):
            if entry.get(purpose):
                add(dispatch, purpose, entry[purpose]["evidence"])
        for record in (entry.get("active", {}), entry.get("record", {})):
            if "observed_head" in record:
                require(entry.get("advance") and record["observed_head"] == entry["advance"]["head"],
                        "缺少对应的快进观测原件")
        if entry.get("advance"):
            advance = entry["advance"]
            require(advance["link"] == entry["link"] and advance["key"] == entry["key"]
                    and advance["worker"] == entry["proof"]["worker"], "快进观测与派工不符")
        if entry.get("completion"):
            terminal(entry["completion"], dispatch)
        failure = entry.get("failure") or {}
        if failure:
            terminal(failure["completion"], dispatch)
            add(dispatch, "trace", failure["git"]["evidence"])
        lineage = entry.get("lineage") or {}
        for source in (lineage, failure, entry):
            if source.get("origin"):
                terminal(source["origin"], entry["previous"]["dispatch"])
        if lineage:
            publication = lineage["publication"]
            parent = publication["link"]["id"]
            terminal(publication, parent)
            add(parent, "instruction", lineage["instruction"]["evidence"])
            add(parent, "trace", lineage["git"]["evidence"])


def verify_final_head(receipt, task, records):
    advance = receipt.get("advance")
    if advance:
        require(task.get("observed_head") == advance["head"] and task["branch"] == advance["branch"]
                and task["worktree"] == advance["worktree"]
                and records["integration_branch"] == receipt["integration_branch"]
                and task["base"] == receipt["base"] and task.get("head") != receipt["verified_source"]["head"],
                "晚绑定的工作树、分支、基线或快进记录不符")
    facts = board.git_evidence(records, receipt["base"])
    snapshot = dict(main=receipt["base"], git=facts)
    require(board.evidence(task, records, snapshot) in (None, "acceptance_pending"),
            "返修提交未延续原交付，或测试、集成记录与当前引用不符")
    tip = facts["heads"][records["integration_branch"]]
    prior = receipt["previous_tests"]["sha"]
    require(board.sha(prior) and tip != prior
            and board.git("merge-base", "--is-ancestor", task["head"], prior).returncode == 1
            and board.git("merge-base", "--is-ancestor", prior, tip).returncode == 0,
            "返修不得复用旧交付或丢失原集成历史")


def check_send(receipt, records, audit, delivery, failure):
    proof, link, lineage = receipt["proof"], receipt["link"], receipt["lineage"]
    previous = receipt["previous"]["dispatch"]
    parent = lineage["publication"]["link"]["id"] if lineage else previous
    sent(receipt["response"], link, records["run"], parent)
    require(link["id"] == receipt["dispatch"] and link["task_id"] == receipt["task"]
            and link["id"] != parent and (not lineage or link["task_id"] != lineage["publication"]["link"]["task_id"]),
            "返修身份重复或成环")
    require(not ("completion" in audit and "failure" in audit), "前序完结记录不唯一")
    archived = audit.get("completion") or audit.get("failure", {}).get("completion")
    origin = receipt.get("origin")
    if failure is not None and not lineage:
        require(failure.get("origin") and (origin is None or origin == failure["origin"]), "缺少或冲突的直接前序")
        origin = failure["origin"]
    if not enhanced(receipt) and failure is None and not (
            {"verified_source", "integration_branch"} & receipt.keys()):
        require(not archived and not audit.get("proof") and origin is None and not receipt.get("advance"),
                "已有加强审计，禁止按旧版简化绑定")
        return
    require(proof, "缺少原发送记录")
    if lineage:
        require(origin is None, "提交 PR 路径不能另给直接前序")
        previous_exit = lineage["publication"]["exit"]["observed"]
        require(proof["worker"] == lineage["origin"]["worker"] and proof["evidence"] not in publication_refs(lineage),
                "缺少独立的原作者返修发送记录")
    else:
        require(not archived or origin is None or origin == archived, "不可改写已归档的前序执行记录")
        require(archived or origin, "缺少直接前序的执行与退出记录")
        previous_exit = direct_exit(archived or origin, records, audit, proof)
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
    require(origin["worker"] == proof["worker"] and origin["evidence"] == audit["evidence"]
            and proof["evidence"] not in (origin["evidence"], origin["exit"]["evidence"]),
            "返修发送记录与原派工不符")
    if audit.get("proof"):
        check_execution(audit, origin)
    return completed(origin, records, old["status"])


def check_execution(receipt, completion):
    proof = receipt["proof"]
    require(completion["link"] == receipt["link"] and completion["worker"] == proof["worker"]
            and proof["sent"] <= completion["started"]
            and proof["evidence"] not in (completion["evidence"], completion["exit"]["evidence"]),
            "实际执行身份、时序或退出证据与绑定记录不符")
    advance = receipt.get("advance")
    if advance is not None:
        # The start is known only at completion. Observation may be after exit.
        require(isinstance(advance, dict) and positive(advance.get("observed"))
                and completion["started"] < advance["observed"],
                "快进观测时间须明确晚于本次返修的开工时间")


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

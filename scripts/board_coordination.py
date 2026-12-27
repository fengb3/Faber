"""Local reservations for the single Faber coordinator. Never dispatch, push or merge."""
import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
from uuid import uuid4

from scripts import board_plan as board
from scripts import board_repair as repair
from scripts.board_intake import OWNER_ID, REPO

REVIEW_QUERY = """
query($number:Int!) {
  repository(owner:"fengb3", name:"Faber") {
    pullRequest(number:$number) {
      headRefOid baseRefOid updatedAt reviewDecision
      comments(last:1){totalCount nodes{id updatedAt}}
      reviews(last:1){totalCount nodes{id state updatedAt}}
      reviewThreads(first:100){pageInfo{hasNextPage} nodes{id isResolved}}
      commits(last:1){nodes{commit{oid statusCheckRollup{state}}}}
    }
  }
}
"""


def reserve(directory, root, action, identity):
    # Keep the receipt even if the coordinator crashes before recording the result.
    path = directory / f"faber-{root}-{action}.json"
    try:
        with path.open("x", encoding="utf-8") as stream:
            json.dump(identity, stream, sort_keys=True)
    except FileExistsError:
        return {"next": "reconcile", "receipt": path.name}
    return {"next": "reserved", "receipt": path.name}


def check_root(snapshot, records, label):
    root = snapshot["root"]
    issue = next(i for i in snapshot["issues"] if i["number"] == root)
    labels = {name.casefold() for name in issue["labels"]}
    board.require(snapshot["repo"] == records["repo"] == REPO and records["root"] == root
                  and issue["author"] == records["owner"] == OWNER_ID and issue["state"] == "open"
                  and not issue["claimed"] and records["authorized"] is True
                  and board.positive(records["grant"]) and records["grant"] == issue["grant"]
                  and snapshot.get("authorization") and snapshot["authorization"] == records.get("authorization")
                  and labels.intersection({board.READY, board.RUNNING, board.PAUSED, "acceptance:blocked"})
                  == {label}, "根任务身份、授权或认领状态不符")


def receive(directory, session, message):
    board.require(set(message) == {"kind", "repo", "issue"} and message["kind"] == "faber.board.ready.v1"
                  and message["repo"] == REPO and board.positive(message["issue"]), "无效定位信息")
    result = reserve(directory, message["issue"], "received", dict(message, session=session))
    if result["next"] == "reserved":
        result["next"] = "inspect"
    return result


def settle(directory, records, issue, key, outcome, evidence):
    root = records["root"]
    path = directory / f"faber-{root}-leaf-{issue}.json"
    receipt = board.load(path)
    task = records["tasks"][str(issue)]
    if "previous" in receipt:
        board.require(outcome == "exited" and receipt.get("dispatch")
                      and receipt["dispatch"] == task.get("dispatch")
                      and receipt["attempt"] == task.get("attempt") and receipt["repairs"] == task.get("repairs"),
                      "返修尚未绑定或新派工不符，保留预留并核对")
    board.require(receipt["session"] == records["session"] and receipt["run"] == records["run"]
                  and receipt["task"] == task["task"] and receipt["key"] == key
                  and evidence and evidence.strip(), "需核对原会话、Run、Task、键和退出证据")
    if outcome == "exited":
        board.require(task["status"] in ("failed", "cancelled", "succeeded") and task["key"] == key
                      and task["dispatch"], "派工尚未结清")
        if task["status"] == "succeeded" and receipt.get("start"):
            board.require(task.get("start") == receipt["start"] and task.get("dependency_mode") == "code",
                          "工作树实际起点与已验证集成点不同")
    else:
        board.require(outcome == "not_started" and task["status"] in ("idle", "failed")
                      and task.get("key") != key, "须确认该尝试从未启动")
    # Archive first. An interrupted write leaves the original reservation in force.
    result = reserve(directory, root, "audit-" + uuid4().hex,
                     dict(receipt, outcome=outcome, evidence=evidence, record=task))
    board.require(result["next"] == "reserved", "归档失败")
    path.unlink()
    return dict(result, next="settled")


def replace_json(path, data):
    staging = path.with_name(path.name + "." + uuid4().hex)
    with staging.open("x", encoding="utf-8") as stream:
        json.dump(data, stream, sort_keys=True, indent=2)
    staging.replace(path)


def original_fields(task):
    return {k: v for k, v in task.items() if k not in ("revalidations", "acceptance")}


def repair_audit(directory, records, issue, old):
    root = records["root"]
    audits = [board.load(p) for p in directory.glob(f"faber-{root}-audit-*.json")]
    matches = [a for a in audits if a["outcome"] == "exited" and a["key"] == old["key"]]
    board.require(len(matches) == 1, "缺少唯一的原退出审计")
    audit = matches[0]
    # Revalidation is appended after settlement and must itself pass the current plan.
    board.require(audit["issue"] == issue and audit["session"] == records["session"]
                  and audit["run"] == records["run"] and audit["authorization"] == records["authorization"]
                  and audit.get("grant", records["grant"]) == records["grant"]
                  and audit["task"] == old["task"] and audit["base"] == old["base"]
                  and audit["scopes"] == old["scopes"] and audit.get("start") == old.get("start")
                  and repair.reference(audit["evidence"]) and original_fields(audit["record"]) == original_fields(old)
                  and board.positive(old["attempt"]) and old["key"].endswith("/" + str(old["attempt"]))
                  and old["status"] in ("succeeded", "failed") and type(old["failures"]) is int
                  and 0 <= old["failures"] < 2 and type(old.get("repairs", 0)) is int and 0 <= old.get("repairs", 0) < 2
                  and all(a is audit or a["outcome"] != "exited" or a["record"]["dispatch"] != old["dispatch"]
                          for a in audits)
                  and board.sha(old["base"]), "原任务、预留、起点或交付与审计不符")
    return audit, audits


def source_delivery(audit, old):
    # A verified no-change failure is never itself a successful delivery.
    if "failure" in audit:
        delivery = audit["delivery"]
        board.require(old["status"] == "failed" and old["failures"] == old["repairs"] == 1
                      and original_fields(audit["previous"]) == original_fields(delivery)
                      and delivery["status"] == "succeeded"
                      and audit["attempt"] == old["attempt"] == delivery["attempt"] + 1
                      and audit["dispatch"] == old["dispatch"] and audit["repairs"] == 1,
                      "失败审计与原交付不符")
        return dict(delivery, revalidations=old.get("revalidations", delivery.get("revalidations", {})))
    return old


def check_source(snapshot, records, directory, issue, old, pending, lineage, review, strict):
    audit, audits = repair_audit(directory, records, issue, old)
    delivery = source_delivery(audit, old)
    tasks = {**records["tasks"], str(issue): delivery}
    plan = board.plan(snapshot, dict(records, tasks=tasks), pending=pending)
    item = plan["items"][str(issue)]
    board.require(item.get("key") == delivery["key"] and
                  (item["state"] in ("done", "waiting_acceptance") or
                   (delivery["status"] == "failed" and item["reasons"] == ["retry_required"])),
                  "原键、集成点、起点或当前基线未经验证")
    branch = records["integration_branch"]
    pr = pull_request(records["root"], branch)
    if pr or strict or lineage is not None or review or audit.get("pr"):
        tip = snapshot["git"]["heads"].get(branch)
        board.require(pr and pr["state"] == "open" and board.positive(pr["number"])
                      and pr["base"]["sha"] == snapshot["main"] and pr["head"]["sha"] == tip
                      and board.tested(records.get("tests"), tip)
                      and (not review or review["pr"] == pr["number"])
                      and (not audit.get("pr") or audit["pr"] == pr["number"]), "原 PR 或当前集成尖端不符")
    parent = old["dispatch"]
    if "failure" in audit:
        original, _ = repair_audit(directory, records, issue, delivery)
        if audit["lineage"]:
            reservation = board.load(directory / f"faber-{records['root']}-pr.json")
            repair.publication(audit["lineage"], records, original, pr, reservation)
        repair.check_send(audit, records, original, delivery, audit["failure"])
    if lineage is not None:
        reservation = board.load(directory / f"faber-{records['root']}-pr.json")
        link = repair.publication(lineage, records, audit, pr, reservation)
        repair.unique(records, audits, pending, link["task_id"], link["id"])
        parent = link["id"]
    return audits, audit, delivery, parent, pr and pr["number"]


def prepare_repair(snapshot, records, directory, issue, previous_key, reason, pending, lineage):
    root = records["root"]
    old = records["tasks"][str(issue)]
    board.require(repair.reference(reason) and old["status"] in ("succeeded", "failed")
                  and old["key"] == previous_key and old["failures"] < 2 and old.get("repairs", 0) < 2
                  and not old.get("paused"), "返修依据、尝试次数或旧任务不符")
    audits, _, _, parent, pr = check_source(snapshot, records, directory, issue, old, pending, lineage,
                                            records.get("review"), False)
    if any(a.get("previous", {}).get("dispatch") == old["dispatch"] for a in audits):
        return {"next": "reconcile"}
    candidate = dict(status="idle", scopes=old["scopes"], failures=0, dependency_mode=old.get("dependency_mode"))
    tasks = {**records["tasks"], str(issue): candidate}
    plan = board.plan(snapshot, dict(records, tasks=tasks), pending=pending)
    board.require(issue in plan["ready"], "返修不可派工")
    item = plan["items"][str(issue)]
    attempt = old["attempt"] + 1
    key = item["key"].rsplit("/", 1)[0] + "/" + str(attempt)
    if any(a["key"] == key and a["outcome"] == "exited" for a in audits):
        return {"next": "reconcile"}
    receipt = dict(session=records["session"], run=records["run"], authorization=records["authorization"],
                   grant=records["grant"], issue=issue, key=key, attempt=attempt, repairs=old.get("repairs", 0) + 1,
                   scopes=old["scopes"], base=snapshot["main"], start=item.get("start"),
                   previous=old, previous_tests=records.get("tests"), review=records.get("review"), reason=reason,
                   pr=pr)
    if lineage is not None:
        receipt["lineage"] = lineage
    result = reserve(directory, root, f"leaf-{issue}", receipt)
    if result["next"] == "reserved":
        records.pop("review", None)
        result.update(key=key, target=old["dispatch"], followUpOf=parent, attempt=attempt)
    return result


def bind_repair(snapshot, records, directory, issue, pending, response, link, ledger, action, resolution):
    root, key = records["root"], resolution["key"]
    path = directory / f"faber-{root}-leaf-{issue}.json"
    failing = action == "fail-repair"
    if not path.exists() or not response or not link:
        return {"next": "reconcile"}
    receipt = board.load(path)
    if receipt.get("dispatch"):
        return {"next": "reconcile"}
    old = records["tasks"][str(issue)]
    moved = receipt["base"] != snapshot["main"]
    previous = receipt["previous"]
    if moved:
        # Only reconcile an already exited failure. A changed code start cannot be reconstructed.
        board.require(failing and old["status"] == "succeeded" and old.get("dependency_mode") != "code"
                      and receipt["base"] == old["base"] and snapshot["main"] in old.get("revalidations", {})
                      and key == old["key"].rsplit("/", 1)[0] + "/" + str(receipt["attempt"])
                      and board.tested(receipt["previous_tests"], receipt["previous_tests"]["sha"]),
                      "主线变化，须先复验原交付，无法证明原起点时保留预留")
        previous = dict(previous, revalidations=old["revalidations"])
    board.require(previous == old and receipt["issue"] == issue and key == receipt["key"]
                  and receipt["run"] == records["run"] and receipt["session"] == records["session"]
                  and receipt["authorization"] == records["authorization"] and receipt["grant"] == records["grant"]
                  and receipt["scopes"] == old["scopes"] and receipt["attempt"] == old["attempt"] + 1
                  and board.positive(receipt["repairs"]) and receipt["repairs"] == old.get("repairs", 0) + 1 <= 2
                  and repair.reference(receipt["reason"]) and not old.get("paused")
                  and not records.get("review"), "返修预留或原派工不符")
    others = [p for p in pending if p["issue"] != issue]
    board.require(len(pending) == len(others) + 1, "同一任务存在多个预留")
    lineage = resolution.get("lineage")
    if "lineage" in receipt:
        board.require(lineage is None or lineage == receipt["lineage"], "不可替换已预留的提交 PR 证据")
        lineage = receipt["lineage"]
    audits, audit, delivery, _, pr = check_source(snapshot, records, directory, issue, old, others,
                                                  lineage, receipt["review"], failing)
    board.require(receipt.get("pr", pr) == pr and (moved or receipt["previous_tests"] == records.get("tests")),
                  "预留后 PR 或回归变化，需复核")
    if moved:
        repair.check_tip(delivery, receipt["previous_tests"]["sha"], records["tests"]["sha"])
    board.require(not any(a["key"] == key or a.get("previous", {}).get("dispatch") == old["dispatch"]
                          for a in audits), "返修已经归档，请核对")
    task, dispatch = link["task_id"], link["id"]
    repair.unique(records, audits, pending, task, dispatch)
    failure = resolution.get("failure")
    board.require(failing == (failure is not None), "失败退出必须使用 fail-repair 并提供完整证据")
    bound = dict(receipt, task=task, dispatch=dispatch, lineage=lineage, pr=pr,
                 response=response, link=link, proof=resolution.get("proof"))
    repair.check_send(bound, records, audit, delivery, failure)
    active = dict(status="active", task=task, dispatch=dispatch, key=key, scopes=receipt["scopes"],
                  base=receipt["base"], attempt=receipt["attempt"], repairs=receipt["repairs"],
                  failures=old["failures"], dependency_mode=old.get("dependency_mode"))
    if receipt.get("start"):
        active["start"] = receipt["start"]
    for field in ("branch", "worktree"):
        if field in old:
            active[field] = old[field]
    expected = records["tests"]["sha"] if old.get("dependency_mode") == "code" else None
    board.require(receipt["start"] == expected, "返修起点已失效")
    if not moved:
        tasks = {**records["tasks"], str(issue): active}
        plan = board.plan(snapshot, dict(records, tasks=tasks), pending=others)
        board.require(issue in plan["active"], "返修键或范围已失效")
    bound["active"] = active
    if failing:
        board.require(ledger and delivery["status"] == "succeeded", "缺少失败退出与原交付证据")
        failed = dict(active, status="failed", failures=old["failures"] + 1)
        archive = dict(bound, outcome="exited", evidence=failure["completion"]["evidence"],
                       record=failed, failure=failure, delivery=delivery)
        # Leave the slot occupied on any interruption. The deterministic archive fences later binds.
        result = reserve(directory, root, "audit-" + board.fingerprint(key), archive)
        board.require(result["next"] == "reserved", "失败返修已归档，请核对台账和预留")
        records["tasks"][str(issue)] = failed
        replace_json(ledger, records)
        path.unlink()
        return dict(result, next="failed", key=key)
    replace_json(path, bound)
    records["tasks"][str(issue)] = active
    return {"next": "bound", "key": key}


def valid_reference(pr, root):
    body = pr["body"] or ""
    references = re.findall(r"(?im)^\s*refs\s+#\d+\s*$", body)
    closing = r"\b(?:close[sd]?|fix(?:es|ed)?|resolve[sd]?)\s*:?\s*(?:(?:[\w.-]+/[\w.-]+)?#|https?://)"
    return (len(references) == 1 and f"Refs #{root}" in body.splitlines()
            and not re.search(closing, body + "\n" + pr.get("title", ""), re.I))


def pull_request(root, branch):
    # Include closed PRs. A missing/edited reference or reused branch needs reconciliation.
    matches = []
    for pr in board.github(f"repos/{REPO}/pulls?base=main&state=all&per_page=100", True):
        referenced = re.search(rf"(?im)^\s*refs\s+#{root}\s*$", pr["body"] or "")
        same_branch = pr["head"]["ref"] == branch
        if referenced or same_branch:
            board.require(referenced and valid_reference(pr, root) and same_branch and pr["head"]["repo"]
                          and pr["head"]["repo"]["full_name"] == REPO, "PR 来源或关联不一致")
            matches.append(pr["number"])
    board.require(len(matches) <= 1, "同一根任务关联了多个 PR")
    if matches:
        pr = board.github(f"repos/{REPO}/pulls/{matches[0]}")
        board.require(pr["number"] == matches[0] and pr["base"]["ref"] == "main"
                      and pr["head"]["ref"] == branch and pr["head"]["repo"]["full_name"] == REPO
                      and valid_reference(pr, root), "PR 关联已变更")
        return pr


def follow(pr, records, main, tip):
    # The coordinator records checks and independent review after verifying their source.
    result = {"pr": pr["number"]}
    board.require(pr["state"] == "open", "PR 状态异常")
    if pr["base"]["sha"] != main or pr["head"]["sha"] != tip:
        return dict(result, next="refresh")
    if pr["mergeable"] is not True or pr["draft"] is not False:
        return dict(result, next="check_conflict_or_draft")
    live = board.query(REVIEW_QUERY, pr["number"])["pullRequest"]
    threads = live["reviewThreads"]
    head = live["commits"]["nodes"][0]["commit"]
    if live["baseRefOid"] != main or live["headRefOid"] != tip or head["oid"] != tip:
        return dict(result, next="refresh")
    if (threads["pageInfo"]["hasNextPage"] is not False or live["reviewDecision"] == "CHANGES_REQUESTED"
            or any(t["isResolved"] is not True for t in threads["nodes"])):
        return dict(result, next="discussions")
    if (head["statusCheckRollup"] or {}).get("state") != "SUCCESS":
        return dict(result, next="checks")
    result["discussion_version"] = board.fingerprint(live)
    proof = records.get("review", {})
    if (proof.get("pr") != pr["number"] or proof.get("main") != main
            or proof.get("authorization") != records["authorization"] or proof.get("grant") != records["grant"]):
        return dict(result, next="recheck")
    if proof.get("discussion_version") != result["discussion_version"]:
        return dict(result, next="discussions")
    for gate in ("checks", "independent", "discussions", "acceptance"):
        if not board.tested(proof.get(gate), tip):
            return dict(result, next=gate)
    if pr.get("mergeable_state") != "clean":
        return dict(result, next="recheck")
    return dict(result, next="coordinator_decision")


def coordinate(snapshot, records, directory, action, issue=None, ledger=None, response=None, link=None, **resolution):
    # Serialize the short local read/allocate/write interval, including different leaf keys.
    board.require(board.positive(records["root"]), "根编号无效")
    lock = directory / f"faber-{records['root']}.lock"
    try:
        lock.mkdir()
    except FileExistsError:
        return {"next": "reconcile", "receipt": lock.name}
    try:
        if ledger and board.load(ledger) != records:
            return {"next": "reconcile", "reason": "records_changed"}
        if action == "settle":
            return settle(directory, records, issue, **resolution)
        result = decide(snapshot, records, directory, action, issue, resolution, response, link, ledger)
        if ledger and action in ("bind", "repair") and result["next"] in ("reserved", "bound"):
            replace_json(ledger, records)
        return result
    finally:
        lock.rmdir()


def decide(snapshot, records, directory, action, issue, resolution, response, link, ledger):
    root = snapshot["root"]
    check_root(snapshot, records, board.READY if action in ("claim", "renew") else board.RUNNING)
    identity = dict(session=records["session"], authorization=records["authorization"])
    if action in ("claim", "adopt"):
        if action == "adopt":
            board.require(records.get("assignment") and records["authorization"]["source"] == records["grant"],
                          "仅允许已核实直接交办的运行中任务")
        return reserve(directory, root, "claim", dict(identity, grant=records["grant"]))
    path = directory / f"faber-{root}-claim.json"
    claim = board.load(path)
    if action == "renew":
        board.require(claim["session"] == records["session"] and claim["authorization"] != records["authorization"]
                      and all(task["status"] != "active" for task in records.get("tasks", {}).values())
                      and not board.pending_claims(directory, root) and records.get("assignment")
                      and not records.get("review"), "先核对旧授权、派工和复审记录")
        path.rename(directory / f"faber-{root}-prior-{uuid4().hex}.json")
        return reserve(directory, root, "claim", dict(identity, grant=records["grant"]))
    board.require(all(claim[k] == v for k, v in identity.items()), "原认领与会话或授权不符，请核对")
    if action in ("repair", "bind", "fail-repair"):
        board.require(claim["grant"] == records["authorization"]["source"], "原授权事件与认领不符")
    pending = board.pending_claims(directory, root)
    if action in ("bind", "fail-repair"):
        return bind_repair(snapshot, records, directory, issue, pending, response, link, ledger, action, resolution)
    if action in ("dispatch", "repair") and any(r["issue"] == issue for r in pending):
        return {"next": "reconcile", "issue": issue}
    if action == "repair":
        return prepare_repair(snapshot, records, directory, issue, resolution.get("key"),
                              resolution.get("evidence"), pending, resolution.get("lineage"))

    if action == "pr":
        branch = records["integration_branch"]
        pr = pull_request(root, branch)
        if pr and pr["state"] == "closed":
            return {"pr": pr["number"], "next": "verify_main" if pr["merged"] is True else "closed"}
    plan = board.plan(snapshot, records, pending=pending)
    if action == "dispatch":
        board.require(issue in plan["ready"], "本轮不可派工")
        key = plan["items"][str(issue)]["key"]
        task = records["tasks"][str(issue)]
        board.require(records["run"] and task["task"], "缺少 Run 或 Task")
        board.require(not task.get("repairs"), "已结束的返修必须续接原派工")
        for path in directory.glob(f"faber-{root}-audit-*.json"):
            audit = board.load(path)
            if audit["outcome"] == "exited" and (audit["key"] == key or
                    (audit["record"]["status"] == "succeeded" and audit["task"] == task["task"])):
                return {"next": "reconcile", "receipt": path.name}
        return reserve(directory, root, f"leaf-{issue}",
                       dict(identity, issue=issue, key=key, scopes=task["scopes"],
                            start=plan["items"][str(issue)].get("start"),
                            base=snapshot["main"], run=records["run"], task=task["task"]))

    leaves = {int(n) for n in records["tasks"]}
    integrated = set(plan["done"]) | set(plan["waiting_acceptance"])
    # A leaf awaiting human acceptance may also be the only blocker of downstream work.
    waiting = leaves.intersection(plan["waiting_acceptance"])
    for _ in range(len(plan["blocked"])):
        before = len(waiting)
        for n in plan["blocked"]:
            reasons = plan["items"][str(n)]["reasons"]
            if reasons and all(r.startswith("waiting:#") and int(r[9:]) in waiting for r in reasons):
                waiting.add(n)
        if len(waiting) == before:
            break
    if pending or not leaves.issubset(integrated | waiting):
        if pr:
            return {"next": "reconcile", "pr": pr["number"]}
        raise ValueError("仍有未集成任务或未结认领")
    tip = snapshot["git"]["heads"][branch]
    if pr:
        result = follow(pr, records, snapshot["main"], tip)
        if result["next"] == "coordinator_decision" and leaves.intersection(plan["waiting_acceptance"]):
            result["next"] = "acceptance"
        return result
    board.require(not records.get("review"), "已记录的 PR 未找到")
    return reserve(directory, root, "pr", {"branch": branch, "head": tip})


def main(argv=None):
    parser = argparse.ArgumentParser(description="协调者本地认领及主线 PR 核对")
    parser.add_argument("action", choices=["receive", "claim", "renew", "adopt", "dispatch",
                                           "repair", "bind", "fail-repair", "settle", "pr"])
    parser.add_argument("--session", required=True, help="实际协调会话标识")
    parser.add_argument("--records", type=Path, help="受控目录下的可信台账")
    parser.add_argument("--message", type=Path, help="受控目录下仅含定位信息的 JSON 文件")
    parser.add_argument("--issue", type=int, help="本轮要派工的叶子编号")
    parser.add_argument("--outcome", choices=["exited", "not_started"])
    parser.add_argument("--key")
    parser.add_argument("--evidence", help="已核实退出、从未启动或返修依据的记录编号")
    parser.add_argument("--receipt", type=Path, help="原 send 续接回执 JSON")
    parser.add_argument("--link", type=Path, help="dispatch-show 的身份字段 JSON")
    parser.add_argument("--lineage", type=Path, help="原开发和提交 PR 的受信记录")
    parser.add_argument("--proof", type=Path, help="原协调者发送记录与返修键的对应证据")
    parser.add_argument("--failure", type=Path, help="失败、实际退出及全程无改动的证据")
    args = parser.parse_args(argv)
    try:
        source = args.message if args.action == "receive" else args.records
        board.require(source, "缺少定位文件或台账")
        directory = source.parent
        board.require(args.session.strip() and board.load(directory / "coordinator.json")["session"] == args.session,
                      "协调会话不匹配")
        if args.action == "receive":
            result = receive(directory, args.session, board.load(source))
        else:
            records = board.load(source)
            board.require(records["session"] == args.session, "台账属于其他会话")
            snapshot = None
            binding = args.action in ("bind", "fail-repair")
            board.require(not args.lineage or binding or args.action == "repair", "来源证据仅用于返修")
            board.require(binding or not (args.proof or args.receipt or args.link), "发送证据仅用于绑定或失败对账")
            board.require(not args.failure or args.action == "fail-repair", "失败证据仅用于 fail-repair")
            if args.action != "settle":
                view = records if binding or args.action in ("dispatch", "repair", "pr") else None
                if binding or args.action == "repair":
                    old = records["tasks"][str(args.issue)]
                    if old["status"] == "failed" and old.get("repairs") == 1:
                        audit, _ = repair_audit(directory, records, args.issue, old)
                        view = dict(records, tasks={**records["tasks"], str(args.issue): source_delivery(audit, old)})
                snapshot = board.read_snapshot(REPO, records["root"], view)
            extra = {name: board.load(path) for name, path in
                     (("lineage", args.lineage), ("proof", args.proof), ("failure", args.failure)) if path}
            board.require(all(isinstance(value, dict) and value for value in extra.values()), "返修证据不能为空")
            result = coordinate(snapshot, records, directory, args.action, args.issue, ledger=source,
                                response=board.load(args.receipt) if binding and args.receipt else None,
                                link=board.load(args.link) if binding and args.link else None,
                                outcome=args.outcome, key=args.key, evidence=args.evidence, **extra)
        print(json.dumps(result))
        return 0
    except KeyError as error:
        field = str(error.args[0])
        known = {"origin", "completion", "publication", "instruction", "delivery", "git", "exit", "link", "send",
                 "evidence", "worktree", "task", "dispatch", "run", "previous", "attempt", "head", "integrated",
                 "key", "worker", "creator", "before", "after", "tip", "pr", "reserved", "sent", "target"}
        safe = field if field in known else "身份或编号"
        print(f"记录缺少必要字段 {safe}，请核对原始证据", file=sys.stderr)
        return 2
    except (OSError, ValueError, TypeError, AttributeError, RecursionError,
            subprocess.TimeoutExpired, StopIteration, IndexError) as error:
        print(str(error) if type(error) is ValueError else "读取失败，请核对权限、台账与远端状态", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())

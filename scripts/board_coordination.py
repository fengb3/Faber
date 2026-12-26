"""Local reservations for the single Faber coordinator. Never dispatch, push or merge."""
import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
from uuid import uuid4

from scripts import board_plan as board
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
    board.require(receipt["session"] == records["session"] and receipt["run"] == records["run"]
                  and receipt["task"] == task["task"] and receipt["key"] == key
                  and evidence and evidence.strip(), "需核对原会话、Run、Task、键和退出证据")
    if outcome == "exited":
        board.require(task["status"] in ("failed", "cancelled", "succeeded") and task["key"] == key
                      and task["dispatch"], "派工尚未结清")
    else:
        board.require(outcome == "not_started" and task["status"] in ("idle", "failed")
                      and task.get("key") != key, "须确认该尝试从未启动")
    # Archive first. An interrupted write leaves the original reservation in force.
    result = reserve(directory, root, "audit-" + uuid4().hex,
                     dict(receipt, outcome=outcome, evidence=evidence, record=task))
    board.require(result["next"] == "reserved", "归档失败")
    path.unlink()
    return dict(result, next="settled")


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


def coordinate(snapshot, records, directory, action, issue=None, ledger=None, **resolution):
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
        return decide(snapshot, records, directory, action, issue)
    finally:
        lock.rmdir()


def decide(snapshot, records, directory, action, issue):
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
    pending = board.pending_claims(directory, root)
    if action == "dispatch" and any(r["issue"] == issue for r in pending):
        return {"next": "reconcile", "issue": issue}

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
        for path in directory.glob(f"faber-{root}-audit-*.json"):
            audit = board.load(path)
            if audit["key"] == key and audit["outcome"] == "exited":
                return {"next": "reconcile", "receipt": path.name}
        return reserve(directory, root, f"leaf-{issue}",
                       dict(identity, issue=issue, key=key, scopes=task["scopes"],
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
    parser.add_argument("action", choices=["receive", "claim", "renew", "adopt", "dispatch", "settle", "pr"])
    parser.add_argument("--session", required=True, help="实际协调会话标识")
    parser.add_argument("--records", type=Path, help="受控目录下的可信台账")
    parser.add_argument("--message", type=Path, help="受控目录下仅含定位信息的 JSON 文件")
    parser.add_argument("--issue", type=int, help="本轮要派工的叶子编号")
    parser.add_argument("--outcome", choices=["exited", "not_started"])
    parser.add_argument("--key")
    parser.add_argument("--evidence", help="已核实退出或从未启动的记录编号")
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
            if args.action != "settle":
                snapshot = board.read_snapshot(REPO, records["root"],
                                               records if args.action in ("dispatch", "pr") else None)
            result = coordinate(snapshot, records, directory, args.action, args.issue, ledger=source,
                                outcome=args.outcome, key=args.key, evidence=args.evidence)
        print(json.dumps(result))
        return 0
    except (OSError, ValueError, KeyError, TypeError, AttributeError, RecursionError,
            subprocess.TimeoutExpired, StopIteration, IndexError) as error:
        print(str(error) if type(error) is ValueError else "读取失败，请核对权限、台账与远端状态", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())

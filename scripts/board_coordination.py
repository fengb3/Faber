"""Local reservations for the single Faber coordinator. Never dispatch, push or merge."""
import argparse
import json
from pathlib import Path
import subprocess
import sys

from scripts import board_plan as board
from scripts.board_intake import OWNER_ID, REPO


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
    labels = set(issue["labels"])
    board.require(snapshot["repo"] == records["repo"] == REPO and records["root"] == root
                  and issue["author"] == records["owner"] == OWNER_ID and issue["state"] == "open"
                  and not issue["claimed"] and records["authorized"] is True
                  and board.positive(records["grant"]) and records["grant"] == issue["grant"]
                  and labels.intersection({board.READY, board.RUNNING, board.PAUSED, "acceptance:blocked"})
                  == {label}, "根任务身份、授权或认领状态不符")


def check_history(root, grant):
    # A pause followed by an unpause between two previews still cancels the old grant.
    events = board.github(f"repos/{REPO}/issues/{root}/events?per_page=100", True)
    position = next(i for i, event in enumerate(events) if event["id"] == grant)
    for event in events[position + 1:]:
        kind = event["event"]
        changed = kind in ("closed", "reopened", "renamed", "transferred",
                           "parent_issue_added", "parent_issue_removed")
        if kind in ("labeled", "unlabeled"):
            name = event["label"]["name"].casefold()
            changed = name in (board.PAUSED, "acceptance:blocked", board.RUNNING, board.READY)
        board.require(not changed, "授权后发生变更，请重新核对并授权")


def pull_request(root, branch):
    # Include closed PRs. A missing/edited reference or reused branch needs reconciliation.
    marker = f"Refs #{root}"
    matches = []
    for pr in board.github(f"repos/{REPO}/pulls?base=main&state=all&per_page=100", True):
        referenced = marker in (pr["body"] or "").splitlines()
        same_branch = pr["head"]["ref"] == branch
        if referenced or same_branch:
            board.require(referenced and same_branch and pr["head"]["repo"]
                          and pr["head"]["repo"]["full_name"] == REPO, "PR 来源或关联不一致")
            matches.append(pr["number"])
    board.require(len(matches) <= 1, "同一根任务关联了多个 PR")
    if matches:
        pr = board.github(f"repos/{REPO}/pulls/{matches[0]}")
        board.require(pr["number"] == matches[0] and pr["base"]["ref"] == "main"
                      and pr["head"]["ref"] == branch and pr["head"]["repo"]["full_name"] == REPO
                      and marker in (pr["body"] or "").splitlines(), "PR 关联已变更")
        return pr


def follow(pr, records, main, tip):
    # The coordinator records checks and independent review after verifying their source.
    result = {"pr": pr["number"]}
    board.require(pr["state"] == "open", "PR 状态异常")
    if pr["base"]["sha"] != main or pr["head"]["sha"] != tip:
        return dict(result, next="refresh")
    if pr["mergeable"] is not True or pr["draft"] is not False:
        return dict(result, next="check_conflict_or_draft")
    proof = records.get("review", {})
    if proof.get("pr") != pr["number"] or proof.get("main") != main:
        return dict(result, next="recheck")
    for gate in ("checks", "independent", "discussions", "acceptance"):
        if not board.tested(proof.get(gate), tip):
            return dict(result, next=gate)
    if pr.get("mergeable_state") != "clean":
        return dict(result, next="recheck")
    return dict(result, next="coordinator_decision")


def coordinate(snapshot, records, directory, action, issue=None):
    root = snapshot["root"]
    check_root(snapshot, records, board.READY if action == "claim" else board.RUNNING)
    if action == "claim":
        return reserve(directory, root, "claim", {"grant": records["grant"]})

    if action == "pr":
        branch = records["integration_branch"]
        pr = pull_request(root, branch)
        if pr and pr["state"] == "closed":
            return {"pr": pr["number"], "next": "verify_main" if pr["merged"] is True else "closed"}
    plan = board.plan(snapshot, records)
    if action == "dispatch":
        board.require(issue in plan["ready"], "本轮不可派工")
        key = plan["items"][str(issue)]["key"]
        return reserve(directory, root, board.fingerprint(key), {"issue": issue, "key": key})

    board.require(action == "pr" and not (plan["blocked"] or plan["active"] or plan["ready"])
                  and plan["waiting_acceptance"] in ([], [root]) and plan["done"],
                  "仍有未集成或待验收任务")
    tip = snapshot["git"]["heads"][branch]
    if pr:
        return follow(pr, records, snapshot["main"], tip)
    board.require(not records.get("review"), "已记录的 PR 未找到")
    return reserve(directory, root, "pr", {"branch": branch, "head": tip})


def main():
    parser = argparse.ArgumentParser(description="协调者本地认领及主线 PR 核对")
    parser.add_argument("action", choices=["claim", "dispatch", "pr"])
    parser.add_argument("--records", required=True, type=Path, help="受控目录下的可信台账")
    parser.add_argument("--issue", type=int, help="本轮要派工的叶子编号")
    args = parser.parse_args()
    try:
        records = board.load(args.records)
        snapshot = board.read_snapshot(REPO, records["root"], None if args.action == "claim" else records)
        check_history(records["root"], records["grant"])
        result = coordinate(snapshot, records, args.records.parent, args.action, args.issue)
        print(json.dumps(result))
        return 0
    except (OSError, ValueError, KeyError, TypeError, AttributeError, RecursionError,
            subprocess.TimeoutExpired, StopIteration) as error:
        print(str(error) if type(error) is ValueError else "读取失败，请核对权限、台账与远端状态", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())

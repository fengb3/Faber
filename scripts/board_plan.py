"""Read-only GitHub / Orca board planner. See docs/board-plan.md."""
import argparse
from collections import deque
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys

MAX_ISSUES = 256
MAX_DEPTH = 8
READY, RUNNING, PAUSED = "agent:ready", "agent:running", "agent:paused"
FABER = "fengb3/Faber"
OWNER_ID = 45181245
ROOT_QUERY = """
query($number:Int!) {
  repository(owner:"fengb3", name:"Faber") {
    databaseId nameWithOwner defaultBranchRef{name} owner{...person}
    issue(number:$number) {
      id number title body state parent{id} lastEditedAt editor{...person} author{...person}
      labels(first:100){pageInfo{hasNextPage} nodes{name}}
    }
  }
}
fragment person on User { login databaseId }
"""


def require(condition, message):
    if not condition:
        raise ValueError(message)


def positive(value):
    return type(value) is int and value > 0


def sha(value):
    return isinstance(value, str) and re.fullmatch("[0-9a-f]{40}", value) is not None


def check_repo(repo):
    require(re.fullmatch(r"[A-Za-z0-9-]+/[A-Za-z0-9_][A-Za-z0-9_.-]*", repo), "仓库名无效")


def github(path, pages=False):
    command = ["gh", "api", "--hostname", "github.com", "--method", "GET", path]
    if pages:
        command += ["--paginate", "--slurp"]
    result = subprocess.run(command, capture_output=True, timeout=60)
    require(result.returncode == 0, f"GitHub 读取失败，请核对权限和限流 ({path})")
    data = json.loads(result.stdout)
    if not pages:
        return data
    require(isinstance(data, list) and data and all(isinstance(p, list) for p in data),
            "GitHub 分页响应不完整")
    return [item for page in data for item in page]


def query(text, number):
    result = subprocess.run(["gh", "api", "--hostname", "github.com", "graphql",
                             "-f", "query=" + text, "-F", f"number={number}"],
                            capture_output=True, timeout=60)
    require(result.returncode == 0, "GitHub 只读查询失败")
    response = json.loads(result.stdout)
    require(not response.get("errors"), "GitHub 查询不完整")
    return response["data"]["repository"]


def authorization(row, root, events):
    """Bind the actual text and edit epoch, ignoring incidental updatedAt changes."""
    repo = query(ROOT_QUERY, root["number"])
    issue = repo["issue"]
    owner = {"login": "fengb3", "databaseId": OWNER_ID}
    require(repo["databaseId"] == 1475297083 and repo["nameWithOwner"] == FABER
            and repo["defaultBranchRef"]["name"] == "main" and repo["owner"] == owner
            and issue["id"] == row["node_id"] and issue["number"] == root["number"]
            and issue["parent"] is None and issue["state"].lower() == row["state"]
            and issue["labels"]["pageInfo"]["hasNextPage"] is False
            and sorted(i["name"].casefold() for i in issue["labels"]["nodes"]) == root["labels"],
            "根项身份或状态已变化")
    if not root["grant"] or issue["author"] != owner or root["author"] != OWNER_ID:
        return None
    changes = [e for e in events if e["event"] in ("closed", "reopened", "renamed", "transferred",
                                                   "parent_issue_added", "parent_issue_removed")
               or (e["event"] in ("labeled", "unlabeled")
                   and e["label"]["name"].casefold() in (READY, RUNNING, PAUSED, "acceptance:blocked"))]
    if (not changes or changes[-1]["id"] != root["grant"] or changes[-1]["event"] != "labeled"
            or (changes[-1]["actor"] or {}).get("id") != OWNER_ID):
        return None
    grant = changes[-1]
    # Only the owner's contiguous ready -> remove ready -> running handoff carries approval.
    if (len(changes) >= 2 and grant["label"]["name"].casefold() == RUNNING
            and changes[-2]["event"] == "unlabeled" and changes[-2]["label"]["name"].casefold() == READY):
        if (len(changes) < 3 or changes[-3]["event"] != "labeled" or changes[-3]["label"]["name"].casefold() != READY
                or any((e["actor"] or {}).get("id") != OWNER_ID for e in changes[-3:])):
            return None
        grant = changes[-3]
    edited = issue["lastEditedAt"]
    if edited is not None and (issue["editor"] != owner or edited >= grant["created_at"]):
        return None
    return dict(node=issue["id"], source=grant["id"], edited=edited,
                content=fingerprint([issue["title"], issue["body"]]))


def git(*args):
    return subprocess.run(["git", "--no-replace-objects", "--no-lazy-fetch", *args],
                          capture_output=True, timeout=30)


def branch_head(branch):
    require(isinstance(branch, str) and branch and not branch.startswith("-"), "分支名无效")
    ref = "refs/heads/" + branch
    require(git("check-ref-format", ref).returncode == 0, "分支名无效")
    result = git("rev-parse", "--verify", ref + "^{commit}")
    return result.stdout.decode().strip() if result.returncode == 0 else None


def strict_ancestor(start, head):
    return (sha(start) and sha(head) and start != head
            and git("merge-base", "--is-ancestor", start, head).returncode == 0)


def git_evidence(records, main):
    """Read local integration and worker refs. Never fetch or check out a branch."""
    facts = {"heads": {}, "integrated": []}
    if not records or not any(task["status"] == "succeeded" or task.get("repairs")
                              for task in records["tasks"].values()):
        return facts
    branch = records["integration_branch"]
    tip = branch_head(branch)
    facts["heads"][branch] = tip
    for task in records["tasks"].values():
        if task["status"] != "succeeded":
            continue
        worker = task.get("branch")
        if not worker:
            continue
        # Preserve the live ref even when only the original audited commit was integrated.
        # evidence() still requires equality outside the coordinator's verified late bind.
        facts["heads"][worker] = branch_head(worker)
        head = task.get("head", facts["heads"][worker])
        commit = task.get("integrated")
        if not all(map(sha, (tip, head, commit))):
            continue
        if "observed_head" in task:
            observed = task["observed_head"]
            if not sha(observed) or git("merge-base", "--is-ancestor", observed, head).returncode != 0:
                continue
            # Different leaves may share an integration tuple. Keep this proof branch-specific.
            facts.setdefault("advances", {})[worker] = [observed, head]
        if task.get("dependency_mode") == "code" or "start" in task or task.get("repairs"):
            start = work_base(task)
            if not strict_ancestor(start, head):
                continue
            facts.setdefault("starts", {})[worker] = [start, head]
        # A main-only commit cannot prove that a worker delivered a change.
        if (git("merge-base", "--is-ancestor", head, main).returncode == 1
                and all(git("merge-base", "--is-ancestor", a, b).returncode == 0
                        for a, b in [(head, commit), (commit, tip), (main, tip)])):
            facts["integrated"].append([main, head, commit, tip])
    return facts


def read_snapshot(repo, root, records=None):
    check_repo(repo)
    require(positive(root), "根 Issue 编号无效")
    prefix = f"repos/{repo}"
    repository_url = f"https://api.github.com/{prefix}".lower()
    url = repository_url + "/issues/"
    queue = deque([(root, None, 0)])
    seen = set()
    issues = []

    def identity(row):
        n = row["number"]
        require(positive(n) and "pull_request" not in row, "Issue 编号无效或指向 PR")
        if row["repository_url"].lower() != repository_url:
            return f"foreign#{n}"
        return n

    while queue:
        number, parent, depth = queue.popleft()
        require(depth <= MAX_DEPTH and len(seen) < MAX_ISSUES, "子任务超出深度或数量限制")
        require(number not in seen, "父子关系重复或成环")
        seen.add(number)
        path = f"{prefix}/issues/{number}"
        row = github(path)
        require(identity(row) == number and (row.get("parent_issue_url") or "").lower()
                == (url + str(parent) if parent else ""), f"#{number} 父项或仓库不符")

        def links(endpoint, count):
            items = [identity(i) for i in github(f"{path}/{endpoint}?per_page=100", True)]
            require(type(count) is int and len(set(items)) == len(items) == count,
                    f"#{number} 关系不完整或已变化")
            return items

        children = links("sub_issues", row["sub_issues_summary"]["total"])
        blockers = links("dependencies/blocked_by", row["issue_dependencies_summary"]["total_blocked_by"])
        queue.extend((n, number, depth + 1) for n in children if positive(n))
        require(isinstance(row["labels"], list) and isinstance(row["assignees"], list),
                f"#{number} 标签或认领信息不完整")
        labels = sorted(label["name"].casefold() for label in row["labels"])
        author = row["user"]["id"]
        reopened = grant = 0
        events = github(f"{path}/events?per_page=100", True)
        if number == root:
            original = row
        for event in events:
            kind = event["event"]
            if kind == "reopened":
                require(positive(event["id"]), "缺少重开事件编号")
                reopened = event["id"]
                grant = 0
            if kind in ("labeled", "unlabeled"):
                name = event["label"]["name"].casefold()
                if name in (READY, RUNNING) and name in labels:
                    grant = (event["id"] if kind == "labeled"
                             and (event["actor"] or {}).get("id") == author else 0)

        state = row["state"]
        if state == "closed" and row["state_reason"] != "completed":
            state = "cancelled"
        issues.append(dict(number=number, author=author, state=state, labels=labels,
                           claimed=bool(row["assignees"]), reopened=reopened, grant=grant,
                           children=children, blocked_by=blockers))
    main = github(f"{prefix}/commits/main")["sha"]
    require(sha(main), "主线提交无效")
    snapshot = dict(repo=repo, root=root, main=main, issues=issues, git=git_evidence(records, main))
    if repo.casefold() == FABER.casefold():
        # A large graph may take time. Recheck the event sequence before trusting the original grant.
        latest = github(f"{prefix}/issues/{root}/events?per_page=100", True)
        snapshot["authorization"] = authorization(original, issues[0], latest)
    return snapshot


def graph(snapshot):
    """Aggregate parents depend on children. Parent prerequisites gate every descendant."""
    check_repo(snapshot["repo"])
    root = snapshot["root"]
    nodes = {row["number"]: row for row in snapshot["issues"]}
    require(positive(root) and root in nodes and len(snapshot["issues"]) == len(nodes) <= MAX_ISSUES
            and sha(snapshot["main"]), "快照缺少根项、重复、过大或主线提交无效")
    dependencies, lineage, errors = {}, {}, {}
    queue = deque([(root, ())])
    while queue:
        n, parents = queue.popleft()
        require(n not in lineage and len(parents) <= MAX_DEPTH, "父子关系重复、成环或超出深度限制")
        row = nodes[n]
        require(positive(row["number"]) and positive(row["author"])
                and type(row["claimed"]) is bool and row["state"] in ("open", "closed", "cancelled")
                and isinstance(row["labels"], list) and all(isinstance(s, str) for s in row["labels"])
                and all(type(row[k]) is int and row[k] >= 0 for k in ("reopened", "grant")),
                f"#{n} 元数据无效")
        lineage[n] = parents + (n,)
        errors[n] = []
        dependencies[n] = set()
        for field in ("children", "blocked_by"):
            require(isinstance(row[field], list), f"#{n} 缺少关系")
            for other in row[field]:
                if isinstance(other, str) and re.fullmatch(r"foreign#[0-9]+", other):
                    errors[n].append(f"cross_repo:{other}")
                elif not positive(other) or other not in nodes:
                    require(positive(other), "关系编号无效")
                    errors[n].append(f"missing:#{other}")
                else:
                    dependencies[n].add(other)
                    if field == "children":
                        queue.append((other, lineage[n]))
    require(nodes.keys() == lineage.keys(), "快照含范围外 Issue")
    for n in nodes:
        for parent in lineage[n][:-1]:
            dependencies[n].update(b for b in nodes[parent]["blocked_by"] if b in nodes)
            errors[n].extend(errors[parent])
    return nodes, dependencies, lineage, errors


def cyclic(start, edges):
    seen = set()
    stack = list(edges[start])
    while stack:
        n = stack.pop()
        if n == start:
            return True
        if n not in seen:
            seen.add(n)
            stack.extend(edges[n])
    return False


def validate_records(records, leaves):
    tasks = records["tasks"]
    require(isinstance(tasks, dict) and set(tasks) == {str(n) for n in leaves},
            "必须为每个叶子提供唯一的派工状态和冲突范围，请核对新增或移出的任务")
    dispatches = set()
    branches = set()
    for task in tasks.values():
        status = task["status"]
        require(status in ("idle", "active", "failed", "cancelled", "succeeded")
                and isinstance(task["scopes"], list) and task["scopes"]
                and all(isinstance(s, str) and s.strip() == s and s for s in task["scopes"])
                and type(task.get("paused", False)) is bool
                and type(task["failures"]) is int and task["failures"] >= 0, "派工记录无效")
        if status == "idle":
            require(task["failures"] == 0 and not ({"dispatch", "key", "head", "integrated"} & task.keys()),
                    "空闲任务带有旧派工记录")
        else:
            dispatch = task["dispatch"]
            require(isinstance(dispatch, str) and dispatch.strip() and dispatch not in dispatches,
                    "派工编号缺失或重复")
            dispatches.add(dispatch)
        if status == "failed":
            require(task["failures"] > 0, "失败次数无效")
        if status == "succeeded" and task.get("branch"):
            require(task["branch"] not in branches, "多个任务共用交付分支")
            branches.add(task["branch"])
    return {int(n): t for n, t in tasks.items()}


def tested(test, commit):
    return (isinstance(test, dict) and test.get("sha") == commit and test.get("result") == "passed"
            and isinstance(test.get("run"), str) and bool(test["run"].strip()))


def work_base(task):
    """A resumed worker must extend its last delivery, even without a code dependency."""
    if task.get("repairs") and task.get("dependency_mode") != "code":
        return task.get("repair_from")
    return task.get("start")


def valid_start(task):
    if not sha(task.get("base")):
        return False
    mode = task.get("dependency_mode")
    if "repair_from" in task and (not task.get("repairs") or mode == "code" or not sha(task["repair_from"])):
        return False
    if mode == "code":
        return sha(task.get("start"))
    if mode not in (None, "order"):
        return False
    # Old failed repairs may lack a source head. They cannot count as a delivery.
    if task.get("repairs"):
        return (positive(task["repairs"]) and "start" not in task
                and (task.get("status") != "succeeded" or "repair_from" in task))
    return task.get("start") == task["base"]


def evidence(task, records, snapshot):
    facts = snapshot["git"]
    branch = records["integration_branch"]
    worker = task.get("branch")
    head, commit = task.get("head"), task.get("integrated")
    tip = facts["heads"].get(branch)
    if (not worker or worker in (branch, "main") or branch == "main"
            or not all(map(sha, (head, commit, tip))) or facts["heads"].get(worker) != head):
        return "missing_or_stale_commit"
    if not tested(task.get("tests"), head):
        return "worker_tests"
    if records.get("repo", "").casefold() == FABER.casefold():
        start = work_base(task)
        if not valid_start(task) or start == head or facts.get("starts", {}).get(worker) != [start, head]:
            return "start_unverified"
    if "observed_head" in task and facts.get("advances", {}).get(worker) != [task["observed_head"], head]:
        return "integration_unverified"
    if [snapshot["main"], head, commit, tip] not in facts["integrated"]:
        return "integration_unverified"
    if not tested(records.get("tests"), tip):
        return "integration_tests"
    acceptance = task.get("acceptance")
    if acceptance != "not_required" and not tested(acceptance, tip):
        return "acceptance_pending"
    return None


def fingerprint(data):
    canonical = json.dumps(data, sort_keys=True, separators=(",", ":"))
    return hashlib.sha256(canonical.encode()).hexdigest()


def conflict_scopes(task):
    return {s.replace("\\", "/").casefold() for s in task.get("scopes", [])}


def evaluate_attempt(result, task, prefix, records, snapshot):
    # A retry has a new key. Replays of the same attempt retain the original key.
    status = task["status"]
    failures = task["failures"]
    attempt = failures if status == "failed" else failures + 1
    if status == "succeeded" or task.get("repairs"):
        attempt = task.get("attempt", attempt)
        repairs = task.get("repairs", 0)
        require(type(repairs) is int and 0 <= repairs <= 2 and positive(attempt)
                and repairs < attempt <= 2 + repairs, "尝试序号无效")
    key = prefix + str(attempt)
    result["key"] = key
    if status != "idle" and task.get("key") != key:
        result["reasons"].append("stale_dispatch")
    elif failures >= 2:
        result["reasons"].append("repair_limit")
    elif status == "active":
        result["state"] = "active"
    elif status == "cancelled":
        result["reasons"].append("cancelled")
    elif status == "succeeded":
        problem = evidence(task, records, snapshot)
        if problem:
            result["reasons"].append(problem)
            if problem == "acceptance_pending":
                result["state"] = "waiting_acceptance"
        else:
            result["state"] = "done"
    elif status == "failed" and task.get("retry") is not True:
        result["reasons"].append("retry_required")
    else:
        result["key"] = prefix + str(failures + 1)
        result["state"] = "candidate"


def allocate(results, tasks, occupied, limit):
    for n in sorted(results):
        result = results[n]
        if result["state"] != "candidate":
            continue
        scopes = conflict_scopes(tasks[n])
        conflicts = sorted(i for i, used in occupied.items() if scopes & used)
        if conflicts:
            result["reasons"].extend(f"conflict:#{i}" for i in conflicts)
        elif len(occupied) >= limit:
            result["reasons"].append("capacity")
        else:
            occupied[n] = scopes
        result["state"] = "blocked" if result["reasons"] else "ready"


def plan(snapshot, records=None, limit=3, pending=(), *, verify_reservation=None):
    require(positive(limit) and limit <= 3, "并发上限必须为 1 到 3")
    nodes, edges, lineage, errors = graph(snapshot)
    leaves = {n for n in nodes if not nodes[n]["children"]}
    root = snapshot["root"]
    parent = nodes[root]
    repo = snapshot["repo"].lower()
    tasks = validate_records(records, leaves) if records is not None else {}
    gates = []
    if not records:
        gates.append("records_required")
    elif (records["repo"].lower() != repo or not positive(records["root"]) or records["root"] != root
          or not positive(records["owner"]) or records["owner"] != parent["author"]
          or records["authorized"] is not True or not positive(records["grant"])
          or records["grant"] != parent["grant"]):
        gates.append("unauthorized")
    if records and repo == FABER.casefold() and (not snapshot.get("authorization")
            or records.get("authorization") != snapshot["authorization"] or parent["author"] != OWNER_ID):
        gates.append("scope_unverified")
    if len({READY, RUNNING}.intersection(parent["labels"])) != 1 or not parent["grant"]:
        gates.append("authorization_missing")
    if parent["state"] != "open":
        gates.append("root_closed")

    occupied = {}
    for n in leaves:
        task = tasks.get(n, {})
        if (task.get("status") == "active" or nodes[n]["claimed"]
                or (n != root and RUNNING in nodes[n]["labels"])):
            occupied[n] = conflict_scopes(task)
    for receipt in [*snapshot.get("pending", []), *pending]:
        n = receipt["issue"]
        require(n in leaves and receipt["scopes"], "存在已移除或无范围的未结认领，请核对")
        occupied.setdefault(n, set()).update(conflict_scopes(receipt))

    results, receipts = {}, {}
    # Resolve a node only after all its predecessors, without recursive traversal.
    remaining = set(nodes)
    while remaining:
        batch = sorted(n for n in remaining if edges[n].isdisjoint(remaining))
        if not batch:
            for n in remaining:
                reason = "cycle" if cyclic(n, edges) else "depends_on_cycle"
                results[n] = dict(state="blocked", reasons=[reason])
            break
        for n in batch:
            remaining.remove(n)
            row = nodes[n]
            reasons = list(gates) + errors[n]
            for ancestor in lineage[n]:
                item = nodes[ancestor]
                if PAUSED in item["labels"] or "acceptance:blocked" in item["labels"]:
                    reasons.append(f"paused:#{ancestor}")
                if item["state"] == "cancelled":
                    reasons.append(f"cancelled:#{ancestor}")
                if ancestor not in leaves and (item["state"] != "open" or item["claimed"]
                                                or (ancestor != root and RUNNING in item["labels"])):
                    reasons.append(f"parent_unavailable:#{ancestor}")
            reasons.extend(f"waiting:#{b}" for b in sorted(edges[n]) if b not in receipts)
            result = results[n] = dict(state="blocked", reasons=sorted(set(reasons)))
            inputs = {b: receipts[b] for b in edges[n] if b in receipts}
            if n not in leaves:
                if not reasons:
                    result["state"] = "waiting_acceptance" if n == root else "done"
                    receipts[n] = fingerprint(inputs)
                continue
            if not tasks:
                continue
            task = tasks[n]
            status = task["status"]
            if status != "idle":
                result["dispatch"] = task["dispatch"]
            if task.get("paused"):
                result["reasons"].append("paused")
            if n in occupied and status != "active":
                result["reasons"].append("already_claimed")
            if row["state"] == "closed" and status != "succeeded":
                result["reasons"].append("closed_without_evidence")
            if result["reasons"]:
                continue

            scopes = sorted(conflict_scopes(task))
            epochs = [(i, nodes[i]["reopened"]) for i in lineage[n]]
            base = snapshot["main"]
            if status == "succeeded" and task.get("base", base) != base:
                proof = task.get("revalidations", {}).get(base)
                tip = snapshot["git"]["heads"].get(records["integration_branch"])
                if (tested(proof, tip) and proof.get("key") == task.get("key")
                        and proof.get("head") == task.get("head") and proof.get("integrated") == task.get("integrated")
                        and sha(task["base"])):
                    base = task["base"]
                else:
                    result["reasons"].append("stale_dispatch")
                    continue
            identity = [base, snapshot.get("authorization"), parent["grant"], epochs, scopes, inputs]
            mode = task.get("dependency_mode")
            if mode not in (None, "order", "code") or (repo == FABER.casefold() and inputs and not mode):
                result["reasons"].append("dependency_mode_required")
                continue
            if verify_reservation is not None and verify_reservation["issue"] == n:
                # Recompute an earlier repair key from today's verified dependency receipts.
                # The current plan still evaluates the original worker with its own start.
                prior = verify_reservation
                historical = [prior["base"], *identity[1:]]
                if mode == "code":
                    require(sha(prior["start"]) and tested(prior["previous_tests"], prior["start"]),
                            "旧返修缺少已测代码起点")
                    historical.append(prior["start"])
                else:
                    require(prior["start"] is None, "非代码依赖携带了代码起点")
                require(sha(prior["base"]) and positive(prior["attempt"])
                        and prior["key"] == f"{repo}#{root}/{n}/{fingerprint(historical)}/{prior['attempt']}",
                        "历史返修键、依赖、范围或起点不符")
            if mode == "code":
                tip = snapshot["git"]["heads"].get(records["integration_branch"])
                start = tip if status == "idle" else task.get("start")
                if not inputs or not sha(start) or (status == "idle" and not tested(records.get("tests"), start)):
                    result["reasons"].append("start_unverified")
                    continue
                result["start"] = start
                identity.append(start)
            digest = fingerprint(identity)
            prefix = f"{repo}#{root}/{n}/{digest}/"
            evaluate_attempt(result, task, prefix, records, snapshot)
            if result["state"] == "done":
                receipts[n] = fingerprint([result["key"], task["dispatch"], task["head"], task["integrated"]])

    allocate(results, tasks, occupied, limit)
    output = dict(repo=repo, root=root, main=snapshot["main"], grant=parent["grant"], limit=limit)
    for state in ("ready", "active", "blocked", "waiting_acceptance", "done"):
        output[state] = sorted(n for n in results if results[n]["state"] == state)
    output["items"] = {str(n): dict(results[n], requires=sorted(edges[n])) for n in sorted(nodes)}
    return output


def unique_object(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "JSON 字段重复")
    return result


def load(path):
    return json.loads(path.read_bytes(), object_pairs_hook=unique_object)


def pending_claims(directory, root):
    return [load(path) for path in directory.glob(f"faber-{root}-leaf-*.json")]


def main(argv=None):
    parser = argparse.ArgumentParser(description="只读预览 GitHub 子任务依赖和 Orca 派工状态")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--root", type=int, help="在线读取根 Issue 编号")
    source.add_argument("--snapshot", type=Path, help="离线快照 JSON")
    parser.add_argument("--repo", help="在线仓库 owner/name")
    parser.add_argument("--records", type=Path, help="协调者维护的派工和验收记录 JSON")
    parser.add_argument("--limit", type=int, default=3, help="并发任务数，默认 3")
    parser.add_argument("--dump", action="store_true", help="仅输出在线快照")
    args = parser.parse_args(argv)
    try:
        records = load(args.records) if args.records else None
        if args.snapshot:
            require(not args.repo and not args.dump, "离线模式仅使用 --snapshot")
            snapshot = load(args.snapshot)
        else:
            require(args.repo, "在线模式需要 --repo")
            snapshot = read_snapshot(args.repo, args.root, records)
        if args.records and args.root:
            snapshot["pending"] = [dict(issue=r["issue"], scopes=r["scopes"])
                                   for r in pending_claims(args.records.parent, args.root)]
        output = snapshot if args.dump else plan(snapshot, records, args.limit)
        print(json.dumps(output, indent=2))
        return 0
    except (ValueError, OSError, subprocess.TimeoutExpired, RecursionError, KeyError,
            TypeError, AttributeError) as error:
        message = str(error) if type(error) is ValueError else "快照、派工记录或读取结果无效"
        print(json.dumps(dict(ready=[], error=message), ensure_ascii=False))
        return 2


if __name__ == "__main__":
    sys.exit(main())

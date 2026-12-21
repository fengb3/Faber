"""Reconcile Faber's seven Dashboard issues from live GitHub metadata."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys

REPO = "fengb3/Faber"
SERIES = "0.4.x"
PROJECT = "PVT_kwHOArFpPc4Bv0ck"
PARENT = 42
CHILDREN = range(35, 42)
OWNER = 45181245
PASSED = "acceptance:passed"
BLOCKED = "acceptance:blocked"
TODO, DEV, REVIEW, WAIT, DONE = "待开发", "开发中", "评审中", "待验收", "已完成"

BOARD = """
query($ids:[ID!]!) {
  user(login:"fengb3"){projectV2(number:4){
    id closed viewerCanUpdate
    field(name:"Status"){... on ProjectV2SingleSelectField{id options{id name}}}
  }}
  nodes(ids:$ids){... on Issue {
    id number projectItems(first:100) {
      pageInfo{hasNextPage}
      nodes{id isArchived project{id}
        status:fieldValueByName(name:"Status"){... on ProjectV2ItemFieldSingleSelectValue{name}}
        version:fieldValueByName(name:"版本"){... on ProjectV2ItemFieldSingleSelectValue{name}}
        category:fieldValueByName(name:"类别"){... on ProjectV2ItemFieldSingleSelectValue{name}}
      }
    }
  }}
}"""
UPDATE = """
mutation($input:UpdateProjectV2ItemFieldValueInput!){
  updateProjectV2ItemFieldValue(input:$input){projectV2Item{id}}
}"""
PULLS = """
query($cursor:String){
  repository(owner:"fengb3",name:"Faber"){
    id pullRequests(first:100,after:$cursor,baseRefName:"0.4.x"){
      pageInfo{hasNextPage endCursor}
      nodes{number body baseRefName headRepository{id} state isDraft
        author{login} editor{login} lastEditedAt mergedBy{login} mergedAt}
    }
  }
}"""


def require(ok, reason):
    if not ok:
        raise RuntimeError(reason)


def report(line):
    print(line, flush=True)
    if path := os.getenv("GITHUB_STEP_SUMMARY"):
        with open(path, "a", encoding="utf-8") as file:
            print("-", line, file=file)


class GitHub:
    def __init__(self, mode):
        self.mode = mode

    def request(self, path, data=None, *, project=False, write=False):
        if write:
            require(self.mode == "accept" or (project and self.mode == "sync"), "只读模式禁止写入")
        env = os.environ.copy()
        secret = env.pop("FABER_PROJECT_TOKEN", None)
        if project and secret:
            env["GH_TOKEN"] = secret
        args = ["gh", "api", "--hostname", "github.com", path]
        if data is not None:
            args += ["--input", "-"]
            if path != "graphql" and not path.endswith("/comments"):
                args += ["--method", "PATCH"]
        result = subprocess.run(args, env=env, capture_output=True, timeout=45,
                                input=json.dumps(data).encode() if data is not None else None)
        require(result.returncode == 0, "GitHub API 请求失败，请检查令牌权限、限流和运行记录")
        value = json.loads(result.stdout)
        if path == "graphql":
            require(not value.get("errors"), "GraphQL 返回不完整，请检查项目与仓库权限")
            return value["data"]
        return value

    def rest(self, path, data=None):
        return self.request(f"repos/{REPO}/{path}", data, write=data is not None)

    def pages(self, path):
        page = 1
        while True:
            items = self.rest(f"{path}?per_page=100&page={page}")
            yield from items
            if len(items) < 100:
                return
            page += 1

    def board(self, issues):
        ids = [i["node_id"] for i in issues.values()]
        result = self.request("graphql", {"query": BOARD, "variables": {"ids": ids}}, project=True)
        project = result["user"]["projectV2"]
        require(project["id"] == PROJECT and not project["closed"], "Project #4 不匹配或已关闭")
        require(self.mode == "check" or project["viewerCanUpdate"], "缺少 Project 写权限")
        self.field = project["field"]["id"]
        self.options = {o["name"]: o["id"] for o in project["field"]["options"]}
        require({TODO, DEV, REVIEW, WAIT, DONE} <= self.options.keys(), "缺少 Status 选项")
        cards = {}
        for node in result["nodes"]:
            n = node["number"]
            connection = node["projectItems"]
            require(node["id"] == issues[n]["node_id"] and not connection["pageInfo"]["hasNextPage"],
                    "Issue 身份不匹配或项目列表不完整")
            matches = [c for c in connection["nodes"] if c["project"]["id"] == PROJECT]
            require(len(matches) == 1, f"#{n} 看板项缺失或不唯一")
            card = matches[0]
            category = "实机验证" if n == PARENT else "版本开发"
            require(not card["isArchived"] and card["version"]["name"] == SERIES
                    and card["category"]["name"] == category, f"#{n} 版本、类别或归档状态异常")
            cards[n] = (card["id"], card["status"]["name"])
        require(cards.keys() == issues.keys(), "看板不完整")
        return cards

    def move(self, issue, old, target):
        n = issue["number"]
        if old[1] == target:
            return
        current = self.board({n: issue})[n]
        if current == (old[0], target):
            return
        require(current == old, f"#{n} 看板已变化，停止覆盖")
        change = {"projectId": PROJECT, "itemId": old[0], "fieldId": self.field,
                  "value": {"singleSelectOptionId": self.options[target]}}
        self.request("graphql", {"query": UPDATE, "variables": {"input": change}},
                     project=True, write=True)
        require(self.board({n: issue})[n] == (old[0], target), f"#{n} Status 回读失败")

    def permission(self, login):
        require(re.fullmatch(r"[a-zA-Z0-9-]+", login), "账号类型不支持")
        return self.rest(f"collaborators/{login}/permission")["permission"]

    def pulls(self):
        cursor = None
        permissions = {}
        result = {n: [] for n in CHILDREN}
        while True:
            repo = self.request("graphql", {"query": PULLS, "variables": {"cursor": cursor}})["repository"]
            connection = repo["pullRequests"]
            for pr in connection["nodes"]:
                n = reference(pr)
                if not n or (pr["headRepository"] or {}).get("id") != repo["id"]:
                    continue
                actors = [pr["author"]]
                if pr["lastEditedAt"]:
                    actors.append(pr["editor"])
                if pr["state"] == "MERGED":
                    actors.append(pr["mergedBy"])
                trusted = True
                for actor in actors:
                    login = (actor or {}).get("login", "")
                    if not re.fullmatch(r"[a-zA-Z0-9-]+", login):
                        trusted = False
                        break
                    if login not in permissions:
                        permissions[login] = self.permission(login)
                    if permissions[login] not in ("admin", "maintain", "write"):
                        trusted = False
                        break
                if trusted:
                    result[n].append(pr)
                elif pr["state"] == "OPEN":
                    # An unverified PR cannot advance a card or authorize closure.
                    result[n].append(dict(pr, state="UNKNOWN"))
            info = connection["pageInfo"]
            if not info["hasNextPage"]:
                return result
            cursor = info["endCursor"]

    def snapshot(self):
        parent = self.rest("issues/42")
        children = list(self.pages("issues/42/sub_issues"))
        require(len(children) == 7 and {i["number"] for i in children} == set(CHILDREN),
                "#42 的真实子项与 #35–#41 不一致")
        issues = {i["number"]: i for i in [parent, *children]}
        for n, issue in issues.items():
            version = SERIES if n == PARENT else f"0.4.{n - 35}"
            milestone = issue["milestone"] or {}
            require(issue["url"] == f"https://api.github.com/repos/{REPO}/issues/{n}"
                    and "pull_request" not in issue and issue["title"].startswith(version + " · ")
                    and milestone.get("number") == 1 and milestone.get("title") == SERIES,
                    f"#{n} 仓库、版本或里程碑不匹配")
        return issues, self.board(issues), self.pulls()


def reference(pr):
    if pr["baseRefName"] != SERIES:
        return None
    refs = re.findall(r"(?im)^[ \t]*Refs[ \t]+#(\d+)[ \t]*\r?$", pr["body"] or "")
    if len(refs) == 1 and refs[0] in {str(n) for n in CHILDREN}:
        return int(refs[0])
    return None


def desired(prs):
    opened = [p for p in prs if p["state"] == "OPEN"]
    if opened:
        return REVIEW if any(not p["isDraft"] for p in opened) else DEV
    if any(p["state"] == "MERGED" for p in prs):
        return WAIT
    return TODO


def labeled(issue, name):
    return any(label["name"] == name for label in issue["labels"])


def sync(api):
    issues, cards, pulls = api.snapshot()
    targets = {}
    for n in CHILDREN:
        old = cards[n][1]
        prs = pulls[n]
        if issues[n]["state"] != "open" or old not in (TODO, DEV, REVIEW, WAIT):
            report(f"#{n} 已关闭或人工状态，保留")
            continue
        if not prs or any(p["state"] == "UNKNOWN" for p in prs):
            report(f"#{n} 缺少明确可信的 PR，保留")
            continue
        target = desired(prs)
        if old == WAIT and target == TODO:
            report(f"#{n} 缺少可核对的合并记录，保留待验收")
            continue
        targets[n] = target
    states = {targets.get(n, cards[n][1]) for n in CHILDREN}
    if targets and issues[PARENT]["state"] == "open" and cards[PARENT][1] in (TODO, DEV, REVIEW, WAIT):
        if DONE in states:
            states.add(WAIT)
        targets[PARENT] = next(s for s in (WAIT, REVIEW, DEV, TODO) if s in states)
    for n, target in targets.items():
        report(f"#{n} {cards[n][1]} → {target}")
        if api.mode == "sync":
            api.move(issues[n], cards[n], target)


def approval(api, event, parent):
    require(event["sender"]["id"] == OWNER and event["issue"]["node_id"] == parent["node_id"]
            and api.permission("fengb3") == "admin", "负责人身份或当前管理权限不匹配")
    require(labeled(parent, PASSED), "#42 未通过")
    history = list(api.pages("issues/42/events"))
    events = [e for e in history
              if e["event"] in ("labeled", "unlabeled") and e["label"]["name"] == PASSED]
    require(events and events[-1]["event"] == "labeled" and events[-1]["actor"]["id"] == OWNER
            and events[-1]["created_at"] <= event["issue"]["updated_at"], "验收标签已更换或授权失效")
    stamp = events[-1]["created_at"]
    require(not invalidated(history, stamp) and sum(e["created_at"] == stamp for e in events) == 1,
            "父项重开、阻塞变化或授权时间有歧义，请重新授权")
    approval_id = events[-1]["id"]
    require(not labeled(parent, BLOCKED) and PARENT not in exclusions(api, approval_id), "父项存在阻塞")
    if blocked(parent):
        exclude(api, approval_id, PARENT, "父项存在依赖阻塞")
        raise RuntimeError("父项存在依赖阻塞，请重新授权")
    body = (event["issue"]["body"] or "").partition("## 本轮记录")[2].strip()
    record = body and "尚未开始验收" not in body
    if not record:
        record = any(c["user"]["id"] == OWNER and c["updated_at"] <= stamp
                     and "验收" in c["body"] for c in api.pages("issues/42/comments"))
    require(record, "请先在 #42 本轮记录或负责人验收评论中记录结论")
    return events[-1]["id"], stamp


def reason(issue, status, prs, stamp):
    if labeled(issue, BLOCKED):
        return "标有 acceptance:blocked"
    if issue["state"] == "closed":
        if issue["state_reason"] != "completed" or status not in (WAIT, DONE):
            return "关闭原因或看板状态异常"
    elif status != WAIT:
        return "当前不在待验收"
    if blocked(issue):
        return "尚有 Issue 依赖阻塞"
    return pr_reason(prs, stamp)


def pr_reason(prs, stamp):
    if any(p["state"] in ("OPEN", "UNKNOWN") for p in prs):
        return "仍有未合并 PR 或身份未核实"
    merged = [p for p in prs if p["state"] == "MERGED"]
    if not merged:
        return "没有可信的已合入 PR"
    if any(p["mergedAt"] > stamp or (p["lastEditedAt"] or "") > p["mergedAt"] for p in merged):
        return "合入晚于验收或合入后编辑了 PR"
    return None


def actions_bot(user):
    return user and user["id"] == 41898282 and user["login"] == "github-actions[bot]"


def blocked(issue):
    return labeled(issue, BLOCKED) or (issue.get("issue_dependencies_summary") or {}).get("blocked_by", 0)


def invalidated(events, stamp):
    return any(e["created_at"] >= stamp and (
        e["event"] in ("reopened", "milestoned", "demilestoned", "blocked_by_added", "blocked_by_removed")
        or (e["event"] in ("labeled", "unlabeled") and e["label"]["name"] == BLOCKED))
        for e in events)


def trusted(comment):
    return actions_bot(comment["user"]) and comment["created_at"] == comment["updated_at"]


def exclusions(api, approval_id):
    prefix = f"<!-- faber-04-exclude:{approval_id}:"
    excluded = set()
    for c in api.pages("issues/42/comments"):
        if c["body"].startswith(prefix):
            match = re.fullmatch(r"(\d+) -->", c["body"].splitlines()[0][len(prefix):])
            require(match and trusted(c), "排除记录无效，请重新授权")
            excluded.add(int(match[1]))
    return excluded


def exclude(api, approval_id, n, why):
    if n not in exclusions(api, approval_id):
        body = f"<!-- faber-04-exclude:{approval_id}:{n} -->\n#{n} 本轮退出验收，{why}。请重新授权。"
        api.rest("issues/42/comments", {"body": body})
    report(f"#{n} 跳过，{why}")


def scope_record(comments, approval_id):
    marker = f"<!-- faber-04-scope:{approval_id} -->"
    records = [c for c in comments if c["body"].startswith(marker)]
    if not records:
        return None
    require(len(records) == 1 and trusted(records[0]), "验收范围记录重复或已修改")
    body = records[0]["body"]
    run = re.search(r"^本轮联合验收范围，运行 (\d+)$", body, re.M)
    require(run, "验收范围记录缺失运行号")
    return run[1], set(map(int, re.findall(r"^- #(\d+) 纳入核验$", body, re.M)))


def approved_scope(api, approval_id, issues, cards, pulls, stamp):
    run = os.environ["GITHUB_RUN_ID"]
    record = scope_record(api.pages("issues/42/comments"), approval_id)
    if record:
        require(record[0] == run, "授权范围与运行不匹配")
        return record[1] - exclusions(api, approval_id)
    require(os.getenv("GITHUB_RUN_ATTEMPT", "1") == "1", "原运行缺少授权范围，请重新加标签")
    scope = set()
    lines = [f"<!-- faber-04-scope:{approval_id} -->", f"本轮联合验收范围，运行 {run}"]
    for n in CHILDREN:
        skip = reason(issues[n], cards[n][1], pulls[n], stamp)
        if not skip:
            scope.add(n)
        lines.append(f"- {n} 跳过，{skip}" if skip else f"- #{n} 纳入核验")
    api.rest("issues/42/comments", {"body": "\n".join(lines)})
    require(scope_record(api.pages("issues/42/comments"), approval_id) == (run, scope),
            "授权范围回读失败")
    return scope


def exclude_changed_evidence(api, approval_id, scope, n, evidence):
    if scope[n] is None or scope[n] == evidence:
        return False
    exclude(api, approval_id, n, "已关闭子项的可信合入 PR 编号与回执不符")
    del scope[n]
    return True


def narrow_scope(api, approval_id, scope, issues, cards, pulls, stamp):
    # Pre-close reads refresh only one issue, but the PR response covers all children.
    records = None
    for n in sorted(scope):
        skip = (reason(issues[n], cards[n][1], pulls[n], stamp) if n in issues
                else pr_reason(pulls[n], stamp))
        if skip:
            exclude(api, approval_id, n, skip)
            del scope[n]
            continue
        if scope[n] is None and n in issues and issues[n]["state"] == "closed":
            if records is None:
                records = list(api.pages("issues/42/comments"))
            scope[n] = closure_evidence(api, n, api.pages(f"issues/{n}/events"), records)
        exclude_changed_evidence(api, approval_id, scope, n, evidence_for(pulls[n]))


def evidence_for(prs):
    refs = "、".join(f"#{number}" for number in sorted(p["number"] for p in prs if p["state"] == "MERGED"))
    return f"已合入 {refs}。"


def receipt(n, approval_id, evidence, run):
    return (f"<!-- faber-04:{n}:{approval_id} -->\n#42 联合验收待关单，负责人 fengb3，标签事件 {approval_id}。"
            f"{evidence} [运行记录](https://github.com/{REPO}/actions/runs/{run})")


def receipt_candidates(comments, n, approval_id, run):
    marker = rf"^<!-- faber-04:{n}:{approval_id}(?!\d)"
    link = rf"/actions/runs/{run}(?!\d)"
    return [c for c in comments if re.match(marker, c["body"])
            or (actions_bot(c["user"]) and re.search(link, c["body"]))]


def valid_receipt(comments, n, approval_id, evidence, run):
    matches = receipt_candidates(comments, n, approval_id, run)
    return (len(matches) == 1 and trusted(matches[0])
            and matches[0]["body"] == receipt(n, approval_id, evidence, run))


def closure_evidence(api, n, events, records):
    """Return only evidence from a complete, trusted receipt for the latest close."""
    changes = [e for e in events if e["event"] in ("reopened", "closed")]
    if not changes or changes[-1]["event"] != "closed" or not actions_bot(changes[-1]["actor"]):
        return None
    reopened = max((e["created_at"] for e in changes if e["event"] == "reopened"), default="")
    comments = [c for c in api.pages(f"issues/{n}/comments")
                if c["body"].startswith(f"<!-- faber-04:{n}:") and c["created_at"] > reopened]
    if not comments or comments[-1]["created_at"] > changes[-1]["created_at"]:
        return None
    match = re.fullmatch(rf"<!-- faber-04:{n}:(\d+) -->", comments[-1]["body"].splitlines()[0])
    if not match:
        return None
    approval_id = int(match[1])
    record = scope_record(records, approval_id)
    if record is None or (n != PARENT and n not in record[1]):
        return None
    if n == PARENT:
        evidence = "#35–#41 全部完成。"
    else:
        refs = re.search(r"已合入 #[0-9]+(?:、#[0-9]+)*。", comments[-1]["body"])
        if not refs:
            return None
        evidence = refs[0]
    return evidence if valid_receipt(comments, n, approval_id, evidence, record[0]) else None


def confirm_close(api, n, evidence, events, records, approval_id, scope):
    recorded = closure_evidence(api, n, events, records)
    if recorded is None:
        return False
    if n == PARENT:
        return recorded == evidence
    scope[n] = recorded
    return not exclude_changed_evidence(api, approval_id, scope, n, evidence)


def verify_children(api, event, approval_id, stamp, scope):
    issues, cards, pulls = api.snapshot()
    require(approval(api, event, issues[PARENT]) == (approval_id, stamp), "父项授权已变化")
    narrow_scope(api, approval_id, scope, issues, cards, pulls, stamp)
    records = list(api.pages("issues/42/comments"))
    failed = set(CHILDREN) - scope.keys()
    for n in sorted(scope):
        events = list(api.pages(f"issues/{n}/events"))
        valid = confirm_close(api, n, evidence_for(pulls[n]), events, records, approval_id, scope)
        if not valid or cards[n][1] != DONE or issues[n]["state"] != "closed" or invalidated(events, stamp):
            failed.add(n)
    failed.update(exclusions(api, approval_id))
    require(not failed, f"子项 {sorted(failed)} 状态、关闭人或回执变化，保留父项")
    return issues[PARENT], cards[PARENT]


def complete(api, issue, card, approval_id, evidence, event, stamp, scope):
    n = issue["number"]
    if issue["state"] == "open":
        run = os.environ["GITHUB_RUN_ID"]
        comments = list(api.pages(f"issues/{n}/comments"))
        if not receipt_candidates(comments, n, approval_id, run):
            api.rest(f"issues/{n}/comments", {"body": receipt(n, approval_id, evidence, run)})
        if n == PARENT:
            verify_children(api, event, approval_id, stamp, scope)
        else:
            parent = api.rest("issues/42")
            require(approval(api, event, parent) == (approval_id, stamp) and parent["state"] == "open",
                    "父项授权已变化")
            require(not invalidated(api.pages(f"issues/{n}/events"), stamp), f"#{n} 关单前状态变化")
        current = api.rest(f"issues/{n}")
        if blocked(current):
            exclude(api, approval_id, n, "关闭前发现阻塞")
            return False
        require(current["state"] == "open" and current["node_id"] == issue["node_id"],
                f"#{n} 验收期间发生变化")
        if n == PARENT:
            require(api.board({n: current})[n] == card, "父卡状态变化")
            require(approval(api, event, current) == (approval_id, stamp), "父项授权已变化")
            comments = api.pages(f"issues/{n}/comments")
            require(valid_receipt(comments, n, approval_id, evidence, run), "父项回执缺失、冲突或已改写")
        else:
            # PR edits and new PRs do not appear in the child's issue event stream.
            cards = api.board({n: current, PARENT: parent})
            pulls = api.pulls()
            narrow_scope(api, approval_id, scope, {n: current}, cards, pulls, stamp)
            if n not in scope:
                return False
            latest = evidence_for(pulls[n])
            if cards[n] != card or cards[PARENT][1] != WAIT:
                exclude(api, approval_id, n, "关单前看板状态变化")
                return False
            comments = api.pages(f"issues/{n}/comments")
            if latest != evidence or not valid_receipt(comments, n, approval_id, latest, run):
                exclude(api, approval_id, n, "关单前合入 PR 依据变化或回执异常")
                return False
        closed = api.rest(f"issues/{n}", {"state": "closed", "state_reason": "completed"})
        require(closed["state"] == "closed" and closed["state_reason"] == "completed",
                f"#{n} 关闭失败")
    events = list(api.pages(f"issues/{n}/events"))
    if not confirm_close(api, n, evidence, events, list(api.pages("issues/42/comments")), approval_id, scope):
        report(f"#{n} 关闭事件或验收回执未通过核验，请人工核对")
        return False
    api.move(issue, card, DONE)
    report(f"#{n} 已通过，{evidence}")
    return True


def accept(api, event):
    issues, cards, pulls = api.snapshot()
    parent = issues[PARENT]
    approval_id, stamp = approval(api, event, parent)
    if parent["state"] == "closed":
        require(parent["state_reason"] == "completed" and cards[PARENT][1] in (WAIT, DONE)
                and all(issues[n]["state"] == "closed" and cards[n][1] == DONE for n in CHILDREN),
                "#42 已提前关闭，请人工核对")
    else:
        require(cards[PARENT][1] == WAIT, "#42 未待验收")
    # Remember verified receipts across full PR reads, including sibling pre-close checks.
    scope = dict.fromkeys(approved_scope(api, approval_id, issues, cards, pulls, stamp))
    narrow_scope(api, approval_id, scope, issues, cards, pulls, stamp)
    passed = set()
    for n in CHILDREN:
        if n not in scope:
            report(f"#{n} 跳过，{reason(issues[n], cards[n][1], pulls[n], stamp) or '不在授权范围'}")
            continue
        if invalidated(api.pages(f"issues/{n}/events"), stamp):
            report(f"#{n} 验收后重新打开、变更里程碑或变更阻塞，请重新确认")
            continue
        issues, cards, pulls = api.snapshot()
        require(approval(api, event, issues[PARENT]) == (approval_id, stamp)
                and issues[PARENT]["state"] == parent["state"]
                and (parent["state"] == "closed" or cards[PARENT][1] == WAIT), "验收期间父项发生变化")
        narrow_scope(api, approval_id, scope, issues, cards, pulls, stamp)
        if n not in scope:
            continue
        if complete(api, issues[n], cards[n], approval_id, evidence_for(pulls[n]), event, stamp, scope):
            passed.add(n)
    passed.intersection_update(scope)
    if passed != set(CHILDREN):
        report(f"#42 保留，已通过 {len(passed)}/7。补测后请重新加标签")
        return
    current, card = verify_children(api, event, approval_id, stamp, scope)
    require(card[1] == WAIT or current["state"] == "closed", "父卡状态变化")
    require(complete(api, current, card, approval_id, "#35–#41 全部完成。", event, stamp, scope),
            "父项关闭或回执核验失败")


def main():
    if sys.argv[1:] == ["--check"]:
        sync(GitHub("check"))
        return
    require(len(sys.argv) == 1 and os.getenv("GITHUB_ACTIONS") == "true", "本地仅支持 --check")
    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
    repo = event["repository"]
    require(repo["id"] == 1475297083 and repo["full_name"] == REPO and repo["default_branch"] == "main",
            "仅适用于 fengb3/Faber 默认分支 main")
    require(os.getenv("FABER_PROJECT_TOKEN") and os.getenv("GH_TOKEN"), "缺少 FABER_PROJECT_TOKEN 或 GH_TOKEN，未写入")
    name = os.environ["GITHUB_EVENT_NAME"]
    require(os.environ["GITHUB_REF"] == "refs/heads/main", "仅允许 main")
    if name == "workflow_run":
        # The signal only wakes us. Never consume artifacts or infer PR state from this event.
        run = event["workflow_run"]
        require(event["action"] == "completed" and run["event"] == "pull_request"
                and run["path"] == ".github/workflows/dashboard-pr.yml" and run["conclusion"] == "success"
                and (run["head_repository"] or {}).get("id") == repo["id"], "忽略非本仓 Dashboard PR 通知")
        sync(GitHub("sync"))
    elif name == "workflow_dispatch":
        sync(GitHub("check"))
    else:
        require(name == "issues" and event["action"] == "labeled" and event["issue"]["number"] == PARENT
                and event["label"]["name"] == PASSED and event["sender"]["id"] == OWNER
                and os.environ["GITHUB_TRIGGERING_ACTOR"] == "fengb3", "未获负责人授权")
        accept(GitHub("accept"), event)


if __name__ == "__main__":
    try:
        main()
    except RuntimeError as error:
        report(str(error))
        sys.exit(1)
    except Exception:
        report("请求失败或数据异常，停止后续写入，请核对 GitHub 数据及权限")
        sys.exit(1)

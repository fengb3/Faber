"""Validate one owner label event, ensure Project membership and notify Orca."""
from datetime import datetime, timedelta, timezone
from difflib import SequenceMatcher
from http.client import HTTPSConnection
import json
import os
from pathlib import Path
import sys
import unicodedata
from urllib.parse import urlencode, urlsplit

REPO = "fengb3/Faber"
REPO_ID = 1475297083
OWNER = "fengb3"
OWNER_ID = 45181245
PROJECT = "PVT_kwHOArFpPc4Bv0ck"
READY = "agent:ready"
STOP = {"agent:paused", "agent:running", "acceptance:blocked"}
RETRY = "核对认领状态后，由 fengb3 移除并重新添加 agent:ready。"

ISSUE = """
query($number:Int!, $since:DateTime!) {
  repository(owner:"fengb3", name:"Faber") {
    databaseId nameWithOwner defaultBranchRef{name} owner{...identity}
    issue(number:$number) {
      id number state author{...identity} editor{...identity} lastEditedAt parent{id}
      labels(first:100){pageInfo{hasNextPage} nodes{id name}}
      timelineItems(first:100, since:$since, itemTypes:[
        LABELED_EVENT, UNLABELED_EVENT, CLOSED_EVENT, REOPENED_EVENT, RENAMED_TITLE_EVENT,
        TRANSFERRED_EVENT, PARENT_ISSUE_ADDED_EVENT, PARENT_ISSUE_REMOVED_EVENT
      ]) {
        pageInfo{hasNextPage}
        nodes {
          __typename
          ...on LabeledEvent{id createdAt actor{...identity} label{id name}}
          ...on UnlabeledEvent{createdAt label{id name}}
          ...on ClosedEvent{createdAt}
          ...on ReopenedEvent{createdAt}
          ...on RenamedTitleEvent{createdAt}
          ...on TransferredEvent{createdAt}
          ...on ParentIssueAddedEvent{createdAt}
          ...on ParentIssueRemovedEvent{createdAt}
        }
      }
    }
  }
}
fragment identity on User { __typename login databaseId }
"""
BOARD = """
query($id:ID!) {
  user(login:"fengb3"){databaseId projectV2(number:4){id closed viewerCanUpdate}}
  node(id:$id){...on Issue {
    id parent{id} projectItems(first:100, includeArchived:true) {
      pageInfo{hasNextPage}
      nodes{id isArchived project{id}}
    }
  }}
}
"""
INVENTORY = """
query($cursor:String) {
  user(login:"fengb3"){databaseId projectV2(number:4){
    id items(first:100, after:$cursor, archivedStates:[ARCHIVED, NOT_ARCHIVED]){
      totalCount pageInfo{hasNextPage endCursor}
      nodes{id content{
        ... on DraftIssue{title}
        ... on Issue{title}
        ... on PullRequest{title}
      }}
    }
  }}
}
"""
ADD = """
mutation($project:ID!, $issue:ID!) {
  addProjectV2ItemById(input:{projectId:$project,contentId:$issue}){item{id}}
}
"""


class Failure(Exception):
    """Only static, safe messages may be shown to the runner."""


class Skip(Exception):
    """The event is ineligible or its authorization is no longer current."""


def require(ok, message):
    if not ok:
        raise Failure(message)


def eligible(ok, message):
    if not ok:
        raise Skip(message)


def timestamp(value):
    return datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=timezone.utc)


def iso(value):
    return value.strftime("%Y-%m-%dT%H:%M:%SZ")


def nodes(connection):
    require(connection["pageInfo"]["hasNextPage"] is False and isinstance(connection["nodes"], list),
            "GitHub 返回的列表不完整，请人工核对。")
    return connection["nodes"]


def github(token, path="/graphql", data=None):
    connection = HTTPSConnection("api.github.com", timeout=20)
    try:
        headers = {"Authorization": "Bearer " + token, "User-Agent": "Faber-board-intake",
                   "Content-Type": "application/json"}
        body = json.dumps(data).encode() if data is not None else None
        connection.request("POST" if body else "GET", path, body, headers)
        response = connection.getresponse()
        if response.status != 200:
            raise Failure("GitHub 请求失败。")
        result = json.load(response)
        if data is None:
            return result
        require(not result.get("errors"), "GitHub 查询失败。")
        return result["data"]
    except Exception:
        scope = "Actions 运行记录" if data is None else "Issue" if data["query"] == ISSUE else "Project #4"
        raise Failure(f"{scope} 请求失败，请核对权限与限流。") from None
    finally:
        connection.close()


def endpoint(url):
    try:
        target = urlsplit(url)
        if (url.startswith("https://") and target.hostname and "@" not in target.netloc
                and "#" not in url and "\\" not in url and all(32 < ord(c) < 127 for c in url)
                and target.port != 0):
            return target
    except ValueError:
        pass
    raise Failure("请仓库主人在 Actions Secrets 设置有效的 HTTPS 地址 FABER_ORCA_BOARD_URL。")


def notify(target, number):
    # A single direct HTTPS request. Never follow redirects or log response text.
    payload = {"kind": "faber.board.ready.v1", "repo": REPO, "issue": number}
    path = target.path or "/"
    if target.query:
        path += "?" + target.query
    try:
        connection = HTTPSConnection(target.hostname, target.port, timeout=10)
        try:
            connection.request("POST", path, json.dumps(payload, separators=(",", ":")).encode(),
                               {"Content-Type": "application/json"})
            status = connection.getresponse().status
        finally:
            connection.close()
    except Exception:
        raise Failure("Orca 通知连接失败或超时，送达状态未知。") from None
    require(200 <= status < 300, "Orca 未返回 2xx，请核对接收端与密钥。")


def owner(user):
    return bool(user and user.get("__typename") == "User" and user["login"] == OWNER
                and user["databaseId"] == OWNER_ID)


def validate_event(event, env):
    repo, issue = event["repository"], event["issue"]
    eligible(env["GITHUB_EVENT_NAME"] == "issues" and env["GITHUB_REF"] == "refs/heads/main"
             and env["GITHUB_RUN_ATTEMPT"] == "1" and env["GITHUB_ACTOR"] == OWNER
             and env["GITHUB_ACTOR_ID"] == str(OWNER_ID) and env["GITHUB_REPOSITORY"] == REPO
             and repo["full_name"] == REPO and repo["id"] == REPO_ID and repo["default_branch"] == "main"
             and event["action"] == "labeled" and event["label"]["name"] == READY
             and issue["state"] == "open" and "pull_request" not in issue
             and not issue.get("parent_issue_url") and not issue.get("performed_via_github_app")
             and not event.get("performed_via_github_app")
             and type(issue["number"]) is int and issue["number"] > 0, "来源或事件不符合要求。")
    for actor in (event["sender"], issue["user"]):
        eligible(actor["type"] == "User" and actor["login"] == OWNER and actor["id"] == OWNER_ID,
                 "授权人或作者不符。")
    eligible(event["label"]["node_id"] and any(
        label["name"] == READY and label["node_id"] == event["label"]["node_id"]
        for label in issue["labels"]), "事件没有匹配的授权标签。")
    eligible(not STOP.intersection(label["name"].casefold() for label in issue["labels"]), "事件已暂停或已认领。")
    stamp = timestamp(issue["updated_at"])
    eligible(timedelta(0) <= datetime.now(timezone.utc) - stamp <= timedelta(hours=1),
             "事件过期或时间异常。")
    return iso(stamp - timedelta(minutes=1))


def check_run(token, issue, since, run_id):
    # Multiple deliveries have the same run-name. Elect the first run under the issue lock.
    params = urlencode({"actor": OWNER, "event": "issues", "created": ">=" + since, "per_page": 100})
    result = github(token, f"/repos/{REPO}/actions/workflows/board-intake.yml/runs?{params}")
    runs = result["workflow_runs"]
    title = f"Ready #{issue['number']} @ {issue['updated_at']}"
    matches = [run for run in runs if run["display_title"] == title]
    require(len(runs) == result["total_count"] and any(run["id"] == run_id for run in matches),
            "无法完整确认当前运行，请核对 Actions 记录。")
    eligible(min(matches, key=lambda run: run["run_number"])["id"] == run_id, "重复事件。")


def approval(token, event, since):
    original, label_id = event["issue"], event["label"]["node_id"]
    variables = {"number": original["number"], "since": since}
    repo = github(token, data={"query": ISSUE, "variables": variables})["repository"]
    issue = repo["issue"]
    eligible(repo["databaseId"] == REPO_ID and repo["nameWithOwner"] == REPO
             and owner(repo["owner"]) and repo["defaultBranchRef"]["name"] == "main"
             and issue and issue["id"] == original["node_id"] and issue["number"] == original["number"]
             and issue["state"] == "OPEN" and issue["parent"] is None and owner(issue["author"]),
             "仓库、作者或根 Issue 状态已变化。")
    labels = {label["name"].casefold(): label["id"] for label in nodes(issue["labels"])}
    eligible(labels.get(READY) == label_id and STOP.isdisjoint(labels), "已撤回、暂停或认领。")

    history = nodes(issue["timelineItems"])
    changes = [item for item in history if item["__typename"] not in ("LabeledEvent", "UnlabeledEvent")
               or item["label"]["name"].casefold() in STOP | {READY}]
    grants = [item for item in changes if item["__typename"] == "LabeledEvent"
              and item["label"]["id"] == label_id]
    require(grants, "未读到授权记录，请核对标签时间线。")
    grant = max(grants, key=lambda item: item["createdAt"])
    # The issue update and label event can straddle a second. Reject any intervening change,
    # including an ambiguous same-second withdrawal, edit, claim or reopen.
    applied, updated = timestamp(grant["createdAt"]), timestamp(original["updated_at"])
    stamp = min(applied, updated)
    eligible(grant["id"] and owner(grant["actor"]) and abs(applied - updated) <= timedelta(seconds=5)
             and all(item is grant or timestamp(item["createdAt"]) < stamp for item in changes),
             "加标人不符或授权已变化。")
    eligible(issue["lastEditedAt"] is None or
             (owner(issue["editor"]) and timestamp(issue["lastEditedAt"]) < stamp),
             "内容已编辑，请由维护者复核。")
    return grant["id"]


def card(token, issue_id):
    result = github(token, data={"query": BOARD, "variables": {"id": issue_id}})
    user, issue = result["user"], result["node"]
    project = user["projectV2"]
    require(user["databaseId"] == OWNER_ID and project["id"] == PROJECT and project["closed"] is False
            and project["viewerCanUpdate"] is True and issue["id"] == issue_id,
            "项目身份、状态或权限不符，请检查 FABER_PROJECT_TOKEN。")
    eligible(issue["parent"] is None, "项目查询发现父项。")
    matches = [item for item in nodes(issue["projectItems"]) if item["project"]["id"] == PROJECT]
    require(len(matches) <= 1 and all(item["isArchived"] is False for item in matches),
            "卡片重复或已归档，请人工核对。")
    return matches[0]["id"] if matches else None


def scope_title(title):
    return "".join(c for c in unicodedata.normalize("NFKC", title).casefold() if c.isalnum())


def check_inventory(token, issue):
    """Use titles only to stop for human reconciliation, never to choose an item."""
    target = scope_title(issue["title"])
    require(target, "无法判断任务范围，请人工核对。")
    cursor = total = None
    seen = set()
    while True:
        user = github(token, data={"query": INVENTORY, "variables": {"cursor": cursor}})["user"]
        project = user["projectV2"]
        page = project["items"]
        if total is None:
            total = page["totalCount"]
        require(user["databaseId"] == OWNER_ID and project["id"] == PROJECT and total == page["totalCount"],
                "项目清单已变化，请重新核对。")
        for item in page["nodes"]:
            require(item["id"] not in seen and item["content"], "项目卡片重复或不可见，请人工核对。")
            seen.add(item["id"])
            other = scope_title(item["content"]["title"])
            require(other and target not in other and other not in target
                    and SequenceMatcher(None, target, other).ratio() < 0.8,
                    "项目已有相近任务或草稿，请协调者人工核对。")
        info = page["pageInfo"]
        if info["hasNextPage"] is False:
            require(len(seen) == total, "项目清单不完整，请人工核对。")
            return
        require(page["nodes"] and info["endCursor"] and info["endCursor"] != cursor and len(seen) < total,
                "项目分页不完整，请人工核对。")
        cursor = info["endCursor"]


def intake(event, env):
    since = validate_event(event, env)
    token, project = env.get("GH_TOKEN"), env.get("FABER_PROJECT_TOKEN")
    require(token, "缺少仓库读取令牌。")
    require(project and project.strip(), "请检查 Actions Secrets 中的 FABER_PROJECT_TOKEN。")
    target = endpoint(env.get("FABER_ORCA_BOARD_URL", ""))
    issue = event["issue"]
    check_run(token, issue, since, int(env["GITHUB_RUN_ID"]))
    granted = approval(token, event, since)
    issue_id = issue["node_id"]
    item = card(project, issue_id)
    if item is None:
        check_inventory(project, issue)
        eligible(approval(token, event, since) == granted, "加入前授权已变化。")
        variables = {"project": PROJECT, "issue": issue_id}
        result = github(project, data={"query": ADD, "variables": variables})
        item = result["addProjectV2ItemById"]["item"]["id"]
    require(item and card(project, issue_id) == item, "卡片回读不符，请检查 Project #4。")
    eligible(approval(token, event, since) == granted, "通知前授权已变化。")
    notify(target, issue["number"])


def main():
    try:
        event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text(encoding="utf-8"))
        intake(event, os.environ)
    except Skip as exc:
        print("跳过通知。", exc)
        return 0
    except Failure as exc:
        print(exc, RETRY, file=sys.stderr)
        return 1
    except Exception:
        print("事件或 API 响应异常。", RETRY, file=sys.stderr)
        return 1
    print("已确认 Project #4 卡片，通知端返回 2xx，仍需核对认领回执。")
    return 0


if __name__ == "__main__":
    sys.exit(main())

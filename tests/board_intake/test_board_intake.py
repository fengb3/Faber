"""Offline fixtures only. All network access goes through the fake HTTPS connection."""
from contextlib import redirect_stderr, redirect_stdout
from datetime import datetime, timedelta, timezone
import io
import json
import os
from pathlib import Path
import unittest
from unittest.mock import patch

from scripts import board_intake as intake


def connection(*items):
    return {"pageInfo": {"hasNextPage": False}, "nodes": list(items)}


def response(value, status=200):
    stream = io.BytesIO(json.dumps(value).encode())
    stream.status = status
    return stream


class BoardIntakeTests(unittest.TestCase):
    def setUp(self):
        self.now = datetime.now(timezone.utc) - timedelta(seconds=15)
        self.stamp = intake.iso(self.now)
        self.env = {
            "GITHUB_EVENT_PATH": "fake-event", "GITHUB_EVENT_NAME": "issues",
            "GITHUB_REF": "refs/heads/main", "GITHUB_RUN_ATTEMPT": "1", "GITHUB_RUN_ID": "28",
            "GITHUB_ACTOR": "fengb3", "GITHUB_ACTOR_ID": "45181245", "GITHUB_REPOSITORY": intake.REPO,
            "GH_TOKEN": "private-github", "FABER_PROJECT_TOKEN": "private-project",
            "FABER_ORCA_BOARD_URL": "https://secret.invalid:8443/private-path?k=private-key",
        }
        user = {"login": "fengb3", "id": 45181245, "type": "User"}
        label = {"name": "agent:ready", "node_id": "L"}
        self.event = {
            "repository": {"full_name": "fengb3/Faber", "id": 1475297083, "default_branch": "main"},
            "sender": user.copy(), "label": label.copy(), "action": "labeled",
            "issue": {"number": 91, "node_id": "I", "state": "open", "updated_at": self.stamp,
                      "user": user.copy(), "labels": [label], "body": "private-text $(command)",
                      "title": "::error::private-text"},
        }
        self.run = {"id": 28, "run_number": 7, "display_title": f"Ready #91 @ {self.stamp}"}
        self.runs = {"total_count": 1, "workflow_runs": [self.run]}
        actor = {"__typename": "User", "login": "fengb3", "databaseId": 45181245}
        ready = {"name": "agent:ready", "id": "L"}
        self.grant = {"__typename": "LabeledEvent", "id": "G", "createdAt": self.stamp,
                      "label": ready.copy(), "actor": actor.copy()}
        self.issue = {"id": "I", "number": 91, "parent": None, "state": "OPEN",
                      "author": actor.copy(), "editor": None, "lastEditedAt": None,
                      "labels": connection(ready), "timelineItems": connection(self.grant)}
        self.repo = {"nameWithOwner": "fengb3/Faber", "databaseId": 1475297083,
                     "defaultBranchRef": {"name": "main"}, "owner": actor, "issue": self.issue}
        self.project = {"id": intake.PROJECT, "closed": False, "viewerCanUpdate": True}
        self.item = {"id": "card", "isArchived": False, "project": {"id": intake.PROJECT}}
        self.items = connection()
        self.inventory = [dict(totalCount=0, **connection())]
        self.board_parent = None
        self.requests, self.posts = [], []
        self.status = 204
        self.fail = None
        self.on_board = None
        self.on_issue = None
        self.adds = self.reads = self.checks = 0
        self.https = self.enterContext(patch.object(intake, "HTTPSConnection", side_effect=self.connect))

    def connect(self, host, port=None, *, timeout):
        case = self

        class Fake:
            def request(self, method, path, body, headers):
                case.requests.append((host, port, method, path, body, headers, timeout))
                self.path, self.body = path, body

            def getresponse(self):
                if host != "api.github.com":
                    case.posts.append(case.requests[-1])
                    if case.fail:
                        raise case.fail
                    return response({"echo": "private-text"}, case.status)
                if self.path.startswith("/repos/"):
                    return response(case.runs)
                data = json.loads(self.body)
                if data["query"] == intake.ISSUE:
                    case.checks += 1
                    if case.on_issue:
                        case.on_issue()
                    return response({"data": {"repository": case.repo}})
                if data["query"] == intake.BOARD:
                    case.reads += 1
                    if case.on_board:
                        case.on_board()
                    return response({"data": {"user": {"databaseId": 45181245, "projectV2": case.project},
                                              "node": {"id": "I", "parent": case.board_parent,
                                                       "projectItems": case.items}}})
                if data["query"] == intake.INVENTORY:
                    page = case.inventory.pop(0) if len(case.inventory) > 1 else case.inventory[0]
                    return response({"data": {"user": {"databaseId": 45181245,
                                                        "projectV2": dict(case.project, items=page)}}})
                if data["query"] == intake.ADD:
                    case.adds += 1
                    case.items["nodes"].append(case.item)
                    return response({"data": {"addProjectV2ItemById": {"item": {"id": "card"}}}})
                raise AssertionError("unexpected query")

            def close(self):
                pass

        return Fake()

    def execute(self, expected=0):
        output = io.StringIO()
        with patch.dict(os.environ, self.env, clear=True), patch.object(
                Path, "read_text", return_value=json.dumps(self.event)), redirect_stderr(output), redirect_stdout(output):
            code = intake.main()
        log = output.getvalue()
        self.assertEqual(code, expected, log)
        self.assertNotRegex(log, "private-|secret.invalid|Traceback|::error::")
        return log

    def test_add_then_read_back_and_send_only_locator(self):
        self.execute()
        self.assertEqual((self.adds, self.reads, self.checks), (1, 2, 3))
        self.assertEqual(self.posts, [("secret.invalid", 8443, "POST", "/private-path?k=private-key",
                                     b'{"kind":"faber.board.ready.v1","repo":"fengb3/Faber","issue":91}',
                                     {"Content-Type": "application/json"}, 10)])
        for host, _, method, path, body, headers, timeout in self.requests[:-1]:
            self.assertEqual((host, timeout), ("api.github.com", 20))
            if method == "GET":
                self.assertTrue(path.startswith("/repos/fengb3/Faber/actions/workflows/board-intake.yml/runs?"))
                self.assertIn("actor=fengb3&event=issues", path)
                expected = "private-github"
            else:
                self.assertEqual(path, "/graphql")
                data = json.loads(body)
                expected = "private-github" if data["query"] == intake.ISSUE else "private-project"
                if data["query"] == intake.ADD:
                    self.assertEqual(data["variables"], {"project": intake.PROJECT, "issue": "I"})
                self.assertNotIn("private-text", str(data))
            self.assertEqual(headers["Authorization"], "Bearer " + expected)

    def test_existing_card_keeps_all_fields(self):
        self.items = connection(dict(self.item, status="待验收"), {"id": "other", "project": {"id": "P"}})
        self.execute()
        self.assertEqual((self.adds, self.reads, len(self.posts)), (0, 2, 1))
        self.assertNotIn("updateProject", str(self.requests))
        self.assertNotIn(intake.INVENTORY, [json.loads(r[4])["query"] for r in self.requests
                                            if r[0] == "api.github.com" and r[4]])

    def test_inventory_checks_later_pages_drafts_archives_and_missing_content_before_add(self):
        self.event["issue"]["title"] = "修正看板通知重复"
        for content in (dict(title="修正 看板通知重复！"), dict(title="旧版：修正看板通知重复"),
                        dict(title="修正看板通知重发"), None):
            self.inventory = [
                dict(totalCount=2, nodes=[dict(id="A", content=dict(title="打印机"))],
                     pageInfo=dict(hasNextPage=True, endCursor="next")),
                dict(totalCount=2, **connection(dict(id="B", content=content)))]
            self.execute(1)
        self.inventory = [dict(totalCount=2, **connection())]
        self.execute(1)
        self.assertEqual((self.adds, self.posts), (0, []))

    def test_stop_labels_are_case_insensitive_at_every_stage(self):
        for name in ("Agent:Paused", "Acceptance:Blocked", "AGENT:RUNNING"):
            label = dict(name=name, id="stop")
            self.event["issue"]["labels"].append(label)
            self.execute()
            self.event["issue"]["labels"].pop()
            self.issue["labels"]["nodes"].append(label)
            self.execute()
            self.issue["labels"]["nodes"].pop()
            history = self.issue["timelineItems"]["nodes"]
            history.append({"__typename": "UnlabeledEvent", "label": label, "createdAt": self.stamp})
            self.execute()
            history.pop()
        self.assertEqual((self.adds, self.posts), (0, []))

    def test_rejects_untrusted_events_before_network(self):
        for source, changes in (
                (self.env, {"GITHUB_REF": "refs/heads/topic", "GITHUB_RUN_ATTEMPT": "2",
                            "GITHUB_REPOSITORY": "fork/Faber", "GITHUB_EVENT_NAME": "pull_request",
                            "GITHUB_ACTOR_ID": "7", "GITHUB_ACTOR": "other"}),
                (self.event, {"action": "opened", "performed_via_github_app": {"id": 1}}),
                (self.event["label"], {"name": "agent:paused", "node_id": "replaced"}),
                (self.event["sender"], {"id": 7, "type": "Bot", "login": "other"}),
                (self.event["issue"]["user"], {"id": 7, "type": "Bot"}),
                (self.event["repository"], {"id": 7, "full_name": "fork/Faber", "default_branch": "dev"}),
                (self.event["issue"], {"state": "closed", "number": True, "pull_request": {},
                                       "parent_issue_url": "private-parent", "performed_via_github_app": {"id": 1},
                                       "labels": [self.event["label"], {"name": "agent:running"}],
                                       "updated_at": intake.iso(self.now - timedelta(hours=2))})):
            for key, value in changes.items():
                with self.subTest(key=key), patch.dict(source, {key: value}):
                    self.execute()
                    self.https.assert_not_called()

    def test_untrusted_live_metadata_blocks_even_if_event_was_valid(self):
        for source, changes in (
                (self.repo, {"databaseId": 7, "nameWithOwner": "other/Faber", "owner": {}}),
                (self.issue, {"id": "other", "number": 92, "author": None, "state": "CLOSED",
                              "parent": {"id": "root"}, "labels": connection(),
                              "lastEditedAt": self.stamp}),
                (self.issue["author"], {"databaseId": 7, "__typename": "Bot", "login": "other"}),
                (self.grant, {"actor": None, "createdAt": intake.iso(self.now + timedelta(seconds=10))}),
                (self.grant["actor"], {"databaseId": 7, "__typename": "Bot", "login": "other"})):
            for key, value in changes.items():
                with self.subTest(key=key), patch.dict(source, {key: value}):
                    self.execute()
        for name in intake.STOP:
            labels = connection(*self.issue["labels"]["nodes"], {"name": name, "id": "S"})
            with patch.dict(self.issue, labels=labels):
                self.execute()
        self.assertEqual((self.adds, self.reads, self.posts), (0, 0, []))

    def test_rejects_an_edit_even_by_owner_at_or_after_approval(self):
        for offset, editor in ((0, self.repo["owner"]), (1, self.repo["owner"]), (-1, {"__typename": "Bot"})):
            with patch.dict(self.issue, editor=editor, lastEditedAt=intake.iso(self.now + timedelta(seconds=offset))):
                self.assertIn("编辑", self.execute())
        self.assertEqual((self.adds, self.reads, self.posts), (0, 0, []))

    def test_previous_event_cannot_borrow_a_new_grant_seconds_later(self):
        self.issue["timelineItems"]["nodes"].extend([
            dict(self.grant, __typename="UnlabeledEvent", createdAt=intake.iso(self.now + timedelta(seconds=1))),
            dict(self.grant, id="new", createdAt=intake.iso(self.now + timedelta(seconds=2)))])
        self.assertIn("授权已变化", self.execute())
        self.assertEqual((self.adds, self.reads, self.posts), (0, 0, []))

    def test_reopened_reparented_changed_or_retracted_grant_is_invalid(self):
        for kind in ("ClosedEvent", "ReopenedEvent", "ParentIssueAddedEvent", "ParentIssueRemovedEvent",
                     "RenamedTitleEvent", "TransferredEvent", "UnlabeledEvent", "LabeledEvent"):
            for label in ("agent:ready", "agent:running", "agent:paused"):
                change = {"__typename": kind, "createdAt": self.stamp, "label": {"name": label, "id": "S"}}
                with self.subTest(kind=kind, label=label), patch.dict(
                        self.issue, timelineItems=connection(self.grant, change)):
                    self.execute()
        self.assertEqual((self.adds, self.reads, self.posts), (0, 0, []))

    def test_approval_changed_immediately_before_add_or_notify(self):
        def invalidate():
            if self.checks == 2:
                self.grant["id"] = "other"

        self.on_issue = invalidate
        self.execute()
        self.assertEqual((self.adds, self.posts), (0, []))
        self.on_issue = None
        self.on_board = lambda: self.issue.update(parent={"id": "root"}) if self.reads == 3 else None
        self.execute()
        self.assertEqual((self.adds, self.posts), (1, []))

    def test_withdrawal_after_readback_stops_notification_on_existing_card(self):
        self.items = connection(self.item)
        self.on_board = lambda: self.issue.update(labels=connection()) if self.reads == 2 else None
        self.assertIn("撤回", self.execute())
        self.assertEqual((self.adds, self.reads, self.posts), (0, 2, []))

    def test_duplicate_delivery_and_explicit_reauthorization(self):
        self.execute()
        self.runs["workflow_runs"].append(dict(self.run, id=29, run_number=8))
        self.runs["total_count"] = 2
        self.env["GITHUB_RUN_ID"] = "29"
        self.assertIn("重复", self.execute())
        self.assertEqual((self.adds, len(self.posts)), (1, 1))
        later = intake.iso(self.now + timedelta(seconds=10))
        self.event["issue"]["updated_at"] = later
        self.runs["workflow_runs"][-1]["display_title"] = f"Ready #91 @ {later}"
        self.issue["timelineItems"]["nodes"].extend([
            dict(self.grant, __typename="UnlabeledEvent", createdAt=intake.iso(self.now + timedelta(seconds=3))),
            dict(self.grant, id="new", createdAt=later)])
        self.issue.update(editor=self.repo["owner"], lastEditedAt=self.stamp)
        self.execute()
        self.assertEqual((self.adds, len(self.posts)), (1, 2))

    def test_missing_configuration_and_invalid_urls_fail_before_network(self):
        for key in ("GH_TOKEN", "FABER_PROJECT_TOKEN", "FABER_ORCA_BOARD_URL"):
            with patch.dict(self.env, {key: ""}):
                log = self.execute(1)
                self.assertIn("重新添加", log)
                if key != "GH_TOKEN":
                    self.assertIn(key, log)
        for url in ("http://secret.invalid", "https:///private-path", "https://x@secret.invalid",
                    "https://secret.invalid#a", "https://secret.invalid:99999/", "https://secret.invalid/\n"):
            with patch.dict(self.env, FABER_ORCA_BOARD_URL=url):
                self.execute(1)
        self.https.assert_not_called()

    def test_incomplete_history_permissions_archival_and_ambiguous_cards_fail_closed(self):
        for obj, changes in (
                (self.runs, {"total_count": 2, "workflow_runs": []}),
                (self.issue["labels"]["pageInfo"], {"hasNextPage": True}),
                (self.issue["timelineItems"], {"nodes": [], "pageInfo": {"hasNextPage": True}}),
                (self.project, {"id": "other", "viewerCanUpdate": False, "closed": True}),
                (self.items["pageInfo"], {"hasNextPage": True})):
            for key, value in changes.items():
                with self.subTest(key=key), patch.dict(obj, {key: value}):
                    self.execute(1)
        for items in ([self.item, self.item], [dict(self.item, isArchived=True)]):
            with patch.dict(self.items, nodes=items):
                self.execute(1)
        self.assertEqual((self.adds, self.posts), (0, []))

    def test_card_readback_mismatch_stops_delivery(self):
        self.on_board = lambda: self.items.update(nodes=[])
        self.assertIn("回读", self.execute(1))
        self.assertEqual((self.adds, self.posts), (1, []))

    def test_parent_visible_only_to_project_token_also_blocks_intake(self):
        self.board_parent = {"id": "other"}
        self.assertIn("父项", self.execute())
        self.assertEqual((self.adds, self.posts), (0, []))

    def test_redirect_error_and_timeout_never_leak_or_retry(self):
        for code in (301, 302, 307, 308, 401, 503):
            self.status = code
            self.execute(1)
        self.fail = TimeoutError("secret.invalid/private-key")
        self.execute(1)
        self.assertEqual(len(self.posts), 7)
        self.assertEqual(self.adds, 1)

    def test_github_errors_are_redacted(self):
        with patch.object(intake, "HTTPSConnection") as https:
            https.return_value.getresponse.return_value = response({"errors": ["private-text"]})
            with self.assertRaises(intake.Failure) as exc:
                intake.github("private-github", data={"query": intake.ISSUE})
            self.assertNotIn("private-text", str(exc.exception))
            https.return_value.getresponse.side_effect = ValueError("secret.invalid/private-path")
            self.execute(1)
        self.assertEqual(self.posts, [])

    def test_workflow_limits_permissions_and_uses_trusted_code_only(self):
        workflow = (Path(__file__).resolve().parents[2] / ".github/workflows/board-intake.yml").read_text()
        for required in ("types: [labeled]", "permissions: {}", "actions: read", "contents: read",
                         "issues: read", "ref: refs/heads/main", "persist-credentials: false",
                         "github.event.sender.id == 45181245", "github.repository_id == '1475297083'",
                         "github.ref == 'refs/heads/main'", "github.event.issue.user.id == 45181245",
                         "github.run_attempt == '1'", "cancel-in-progress: false",
                         "group: faber-board-intake-${{ github.event.issue.number }}"):
            self.assertIn(required, workflow)
        self.assertRegex(workflow, r"uses: actions/checkout@[0-9a-f]{40}")
        self.assertNotRegex(workflow, r"pull_request|workflow_dispatch|: write|write-all|github.event.issue.body")
        self.assertEqual([line.strip() for line in workflow.splitlines() if "run:" in line],
                         ["- run: python3 -I scripts/board_intake.py"])

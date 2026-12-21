import copy
import os
from pathlib import Path
import unittest
from unittest.mock import patch

from scripts import dashboard_coordination as d


def pr(state="MERGED", **kwargs):
    return dict({"number": 81, "baseRefName": "0.4.x", "body": "Refs #35",
                 "state": state, "isDraft": False, "mergedAt": "01", "lastEditedAt": None,
                 "author": {"login": "fengb3"}, "mergedBy": {"login": "fengb3"},
                 "headRepository": {"id": "R"}}, **kwargs)


class Fake(d.GitHub):
    def __init__(self):
        super().__init__("accept")
        self.issues = {n: {"number": n, "node_id": str(n), "labels": [], "state": "open",
                           "url": f"https://api.github.com/repos/fengb3/Faber/issues/{n}",
                           "milestone": {"number": 1, "title": "0.4.x"},
                           "title": f"0.4.{n-35 if n<42 else 'x'} · Title"}
                       for n in range(35, 43)}
        self.issues[42].update(labels=[{"name": d.PASSED}], updated_at="03",
                               body="## 本轮记录\n候选版本测试通过")
        self.event = {"sender": {"id": d.OWNER}, "issue": copy.deepcopy(self.issues[42])}
        self.cards = {n: (str(n), d.WAIT) for n in self.issues}
        self.prs = {n: [pr()] for n in d.CHILDREN}
        self.events = {42: [{"id": 1, "event": "labeled", "label": {"name": d.PASSED},
                             "actor": {"id": d.OWNER}, "created_at": "03"}]}
        self.comments = {n: [] for n in self.issues}
        self.writes = []
        self.role = "admin"

    def permission(self, login):
        return self.role

    def pulls(self):
        return self.prs

    def board(self, issues):
        return {n: self.cards[n] for n in issues}

    def move(self, issue, card, target):
        n = issue["number"]
        if self.cards[n][1] != target:
            self.writes.append((n, target))
            self.cards[n] = (str(n), target)

    def pages(self, path):
        _, n, kind = path.split("/")
        if kind == "sub_issues":
            return [self.issues[i] for i in d.CHILDREN]
        return (self.events if kind == "events" else self.comments).get(int(n), [])

    def rest(self, path, data=None):
        n = int(path.split("/")[1])
        if data:
            self.writes.append((n, data))
            bot = {"id": 41898282, "login": "github-actions[bot]"}
            if path.endswith("/comments"):
                self.comments[n].append(dict(data, user=bot, created_at="04", updated_at="04"))
            else:
                self.issues[n].update(data)
                self.events.setdefault(n, []).append({"event": "closed", "created_at": "05", "actor": bot})
        return self.issues[n]


@patch.dict(os.environ, GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1")
class Acceptance(unittest.TestCase):
    def setUp(self):
        self.api = Fake()
        self.report = patch.object(d, "report").start()
        self.addCleanup(patch.stopall)

    def run_accept(self):
        d.accept(self.api, self.api.event)

    def test_retry_requires_unmodified_scope(self):
        with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"):
            self.assertRaisesRegex(RuntimeError, "缺少授权范围", self.run_accept)
        self.assertEqual([], self.api.writes)
        self.api.prs[35] = []
        self.run_accept()
        self.api.comments[42][0]["updated_at"] = "07"
        self.api.writes.clear()
        self.assertRaisesRegex(RuntimeError, "已修改", self.run_accept)
        self.assertEqual([], self.api.writes)

    def test_partial_retry_then_repeat(self):
        a = self.api
        a.issues[35]["labels"] = [{"name": d.BLOCKED}]
        a.prs[36].append(pr("OPEN", isDraft=True))
        a.prs[37] = []
        a.cards[38] = ("38", d.REVIEW)
        a.prs[39] = [pr(mergedAt="04")]
        a.issues[40]["issue_dependencies_summary"] = {"blocked_by": 1}
        self.run_accept()
        self.assertEqual([41], [n for n, i in a.issues.items() if i["state"] == "closed"])
        a.issues[35]["labels"] = []
        a.events[35] = [{"event": "unlabeled", "label": {"name": d.BLOCKED}, "created_at": "04"}]
        a.prs[36] = a.prs[37] = [pr()]
        a.cards[38] = ("38", d.WAIT)
        a.issues[40]["issue_dependencies_summary"] = {"blocked_by": 0}
        self.run_accept()
        self.assertEqual("open", a.issues[35]["state"])
        self.assertEqual("open", a.issues[40]["state"])
        self.assertEqual("open", a.issues[38]["state"])
        a.events[42][0].update(id=2, created_at="05")
        a.event["issue"]["updated_at"] = "05"
        self.run_accept()
        self.assertTrue(all(c[1] == d.DONE for c in a.cards.values()))
        a.writes.clear()
        self.run_accept()
        self.assertEqual([], a.writes)
        self.assertTrue(all(len(a.comments[n]) == 1 for n in d.CHILDREN))
        self.assertEqual(3, len(a.comments[42]))

    def test_old_receipt_does_not_authorize_manual_reclosure(self):
        a = self.api
        a.prs[36] = []
        self.run_accept()
        a.events[35].extend([{"event": "reopened", "created_at": "06"},
                             {"event": "closed", "created_at": "07", "actor": {"id": 1}}])
        a.prs[36] = [pr()]
        a.events[42][0].update(id=2, created_at="08")
        a.event["issue"]["updated_at"] = "08"
        self.run_accept()
        self.assertEqual("open", a.issues[42]["state"])
        a.events[35][-1]["actor"] = a.comments[35][0]["user"]
        self.run_accept()
        self.assertEqual("open", a.issues[42]["state"])

    def test_interrupt_after_comment_or_close(self):
        a = self.api
        with patch.object(a, "board", side_effect=[a.cards, a.cards, RuntimeError()]):
            self.assertRaises(RuntimeError, self.run_accept)
        self.assertEqual(1, len(a.comments[35]))
        with patch.object(a, "move", side_effect=RuntimeError()):
            self.assertRaises(RuntimeError, self.run_accept)
        self.run_accept()
        self.assertEqual(1, len(a.comments[35]))
        self.assertEqual(d.DONE, a.cards[42][1])

    def test_fail_closed(self):
        for change in (
            lambda a: setattr(a, "role", "read"),
            lambda a: a.event["sender"].update(id=0),
            lambda a: a.event["issue"].update(body="## 本轮记录\n尚未开始验收。"),
            lambda a: a.events[42][0].update(created_at="04"),
            lambda a: a.events[42][0]["actor"].update(id=0),
            lambda a: a.issues[42].update(labels=[]),
            lambda a: a.issues[42].update(state="closed", state_reason="completed"),
            lambda a: a.issues[42]["labels"].append({"name": d.BLOCKED}),
            lambda a: a.cards.update({42: ("42", d.DEV)}),
            lambda a: a.issues[35]["milestone"].update(number=2),
            lambda a: a.issues[36].update(url="https://example.com"),
            lambda a: a.issues[37].update(number=38),
        ):
            self.api = Fake()
            change(self.api)
            self.assertRaises(RuntimeError, self.run_accept)
            self.assertEqual([], self.api.writes)

    def test_manual_close_cannot_complete_parent(self):
        self.api.issues[35].update(state="closed", state_reason="completed")
        self.api.comments[35].append({"user": {"id": 1}, "body": "<!-- faber-04:35:1 -->"})
        self.run_accept()
        self.assertEqual("open", self.api.issues[42]["state"])

    def test_read_only(self):
        self.api.mode = "check"
        d.sync(self.api)
        self.assertFalse(self.api.writes)
        self.assertRaises(RuntimeError, d.GitHub("check").rest, "issues/42", {"state": "closed"})

    def test_current_pr_state_wins(self):
        a = self.api
        a.mode = "sync"
        a.cards[35] = ("35", d.TODO)
        draft = pr("OPEN", isDraft=True)
        for prs, state in (([draft], d.DEV), ([draft, pr("OPEN")], d.REVIEW),
                           ([pr(), pr("CLOSED")], d.WAIT), ([pr(), draft], d.DEV),
                           ([pr()], d.WAIT)):
            a.prs[35] = prs
            d.sync(a)
            self.assertEqual(state, a.cards[35][1])
        self.assertEqual(d.TODO, d.desired([pr("CLOSED")]))
        a.cards[35] = ("35", d.DONE)
        d.sync(a)
        self.assertEqual(d.DONE, a.cards[35][1])


class Boundaries(unittest.TestCase):
    def test_only_single_reference(self):
        self.assertEqual(35, d.reference(pr(body="说明\r\nRefs #35\r\n")))
        for body in ("#35", "Fixes #35", "Refs #42", "Refs #35 and #36", "Refs #35\nRefs #36"):
            self.assertIsNone(d.reference(pr(body=body)))
        self.assertIsNone(d.reference(pr(baseRefName="main")))

    def test_pull_scope_and_permissions(self):
        a = Fake()
        nodes = [pr(), pr(headRepository={"id": "fork"}), pr(baseRefName="main"),
                 pr(author=None), pr(editor=None, lastEditedAt="02")]
        result = {"repository": {"id": "R", "pullRequests": {
            "nodes": nodes, "pageInfo": {"hasNextPage": False}}}}
        with patch.object(a, "request", return_value=result):
            self.assertEqual([pr()], d.GitHub.pulls(a)[35])
            a.role = "read"
            self.assertFalse(d.GitHub.pulls(a)[35])
        self.assertTrue(d.reason(a.issues[35], d.WAIT, [pr(lastEditedAt="02")], "03"))

    def test_board_conflict_and_permissions(self):
        a = d.GitHub("sync")
        with patch.object(a, "board", return_value={35: ("a", d.DONE)}):
            self.assertRaises(RuntimeError, a.move, {"number": 35}, ("a", d.TODO), d.DEV)
        with patch.object(a, "request", return_value={"user": {"projectV2": {
                "id": d.PROJECT, "closed": False, "viewerCanUpdate": False}}}):
            self.assertRaises(RuntimeError, a.board, {})

    def test_workflow_boundary(self):
        workflow = Path(".github/workflows/dashboard-coordination.yml").read_text(encoding="utf-8")
        self.assertEqual(2, workflow.count("ref: refs/heads/main"))
        self.assertEqual(2, workflow.count("persist-credentials: false"))
        self.assertEqual(1, workflow.count("issues: write"))
        self.assertNotIn("contents: write", workflow)
        self.assertNotIn("pull_request.head.sha", workflow)
        self.assertNotIn("github.event.pull_request.body", workflow)
        self.assertNotIn("secrets.", Path(".github/workflows/dashboard-tests.yml").read_text())

    def test_missing_secret(self):
        with patch.dict(os.environ, {"GITHUB_ACTIONS": "true", "GITHUB_EVENT_PATH": "event"}, clear=True), \
                patch.object(Path, "read_text", return_value='{"repository":{"id":1475297083,'
                             '"full_name":"fengb3/Faber","default_branch":"main"}}'), \
                patch.object(d.sys, "argv", ["script"]), patch.object(d.subprocess, "run") as run:
            self.assertRaisesRegex(RuntimeError, "FABER_PROJECT_TOKEN", d.main)
            run.assert_not_called()

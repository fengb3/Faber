import copy
import json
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
            stamp = int(self.event["issue"]["updated_at"])
            if path.endswith("/comments"):
                created = f"{stamp + 1:02}"
                self.comments[n].append(dict(data, user=bot, created_at=created, updated_at=created))
            else:
                self.issues[n].update(data)
                self.events.setdefault(n, []).append({"event": "closed", "created_at": f"{stamp + 2:02}",
                                                      "actor": bot})
        return self.issues[n]


class PullSnapshotFake(Fake):
    """Exercise the real PR filter with independent GraphQL responses."""
    pulls = d.GitHub.pulls

    def __init__(self):
        super().__init__()
        self.nodes = [pr(number=81 + n - 35, body=f"Refs #{n}") for n in d.CHILDREN]
        self.nodes.append(pr(number=92))

    def request(self, path, data=None):
        assert path == "graphql" and data["query"] == d.PULLS
        return {"repository": {"id": "R", "pullRequests": {
            "nodes": copy.deepcopy(self.nodes), "pageInfo": {"hasNextPage": False}}}}


@patch.dict(os.environ, GITHUB_RUN_ID="123", GITHUB_RUN_ATTEMPT="1")
class Acceptance(unittest.TestCase):
    def setUp(self):
        self.api = Fake()
        self.report = patch.object(d, "report").start()
        self.addCleanup(patch.stopall)

    def run_accept(self):
        d.accept(self.api, self.api.event)

    def interrupt_after_receipt(self):
        api = self.api
        original = api.rest

        def interrupt(path, data=None):
            result = original(path, data)
            if path == "issues/35/comments" and data:
                raise RuntimeError("interrupted")
            return result

        with patch.object(api, "rest", side_effect=interrupt):
            self.assertRaisesRegex(RuntimeError, "interrupted", self.run_accept)
        os.environ["GITHUB_RUN_ATTEMPT"] = "2"

    def during_comment(self, n, change):
        original = self.api.rest

        def mutate(path, data=None):
            result = original(path, data)
            if path == f"issues/{n}/comments" and data:
                change()
            return result

        with patch.object(self.api, "rest", side_effect=mutate):
            self.run_or_stop()

    def run_or_stop(self):
        try:
            self.run_accept()
        except RuntimeError as exc:
            self.assertRegex(str(exc), "阻塞|变化|记录|回执|授权|重新|核验")

    def test_dependency_seen_during_retry_permanently_excludes_child(self):
        a = self.api
        self.interrupt_after_receipt()
        a.issues[35]["issue_dependencies_summary"] = {"blocked_by": 1}
        self.run_accept()
        self.assertEqual("closed", a.issues[41]["state"])
        a.issues[35]["issue_dependencies_summary"]["blocked_by"] = 0
        os.environ["GITHUB_RUN_ATTEMPT"] = "3"
        self.run_accept()
        self.assertEqual("open", a.issues[35]["state"])
        self.assertEqual("open", a.issues[42]["state"])
        self.reauthorize()
        self.run_accept()
        self.assertEqual("closed", a.issues[42]["state"])

    def reauthorize(self):
        os.environ["GITHUB_RUN_ATTEMPT"] = "1"
        os.environ["GITHUB_RUN_ID"] = "456"
        a = self.api
        a.events[42].append(dict(a.events[42][0], id=2, created_at="08"))
        a.event["issue"]["updated_at"] = "08"

    def test_dependency_added_while_writing_receipt(self):
        a = self.api
        self.during_comment(35, lambda: a.issues[35].update(issue_dependencies_summary={"blocked_by": 1}))
        self.assertEqual("open", a.issues[35]["state"])
        self.assertEqual("open", a.issues[42]["state"])
        self.assertNotIn("验收通过", a.comments[35][0]["body"])
        a.issues[35]["issue_dependencies_summary"]["blocked_by"] = 0
        self.run_accept()
        self.assertEqual("open", a.issues[35]["state"])

    def check_sibling_exclusion(self, interrupt):
        self.api = a = PullSnapshotFake()
        original = a.rest
        observed = []

        def inject(path, data=None):
            if path == "issues/35" and data:
                observed.append(d.exclusions(a, 1))
                a.nodes[-1].update(state="CLOSED")
                if interrupt:
                    raise RuntimeError("stop before close")
            result = original(path, data)
            if path == "issues/35/comments" and data:
                a.nodes.append(pr("OPEN", number=93, body="Refs #36", mergedAt=None, mergedBy=None))
            return result

        with patch.object(a, "rest", side_effect=inject):
            if interrupt:
                self.assertRaisesRegex(RuntimeError, "stop before close", self.run_accept)
            else:
                self.run_accept()
                self.assertEqual("closed", a.issues[41]["state"])
        os.environ["GITHUB_RUN_ATTEMPT"] = "2"
        self.run_accept()
        self.assertEqual("open", a.issues[36]["state"])
        self.assertEqual("open", a.issues[42]["state"])
        self.assertEqual(("36", d.WAIT), a.cards[36])
        self.assertEqual([], a.comments[36])
        self.assertEqual([{36}], observed)
        self.assertEqual({36}, d.exclusions(a, 1))
        self.assertTrue(all(a.cards[n][1] == d.DONE for n in d.CHILDREN if n != 36))
        self.reauthorize()
        self.run_accept()
        self.assertEqual("closed", a.issues[42]["state"])
        a.writes.clear()
        self.run_accept()
        self.assertEqual([], a.writes)

    def test_sibling_pr_seen_before_close_excludes_it_in_same_run(self):
        self.check_sibling_exclusion(interrupt=False)

    def test_sibling_pr_exclusion_survives_interrupted_close(self):
        self.check_sibling_exclusion(interrupt=True)

    def test_final_snapshot_records_all_ineligible_children_before_stopping(self):
        self.api = a = PullSnapshotFake()

        def change():
            if a.comments[42][-1]["body"].startswith("<!-- faber-04:42:"):
                a.nodes.append(pr("OPEN", number=93, mergedAt=None, mergedBy=None))
                a.nodes[1].update(lastEditedAt="04", editor={"login": "fengb3"})

        self.during_comment(42, change)
        self.assertEqual({35, 36}, d.exclusions(a, 1))
        self.assertEqual("open", a.issues[42]["state"])

    def test_closed_children_lose_evidence_before_or_after_parent_receipt(self):
        for phase in ("sibling", "before", "after", "retry"):
            with self.subTest(phase=phase):
                os.environ.update(GITHUB_RUN_ATTEMPT="1", GITHUB_RUN_ID="123")
                self.api = a = PullSnapshotFake()
                a.nodes[-1]["author"] = {"login": "writer"}
                a.nodes.append(pr(number=94, body="Refs #36", author={"login": "writer"}))
                lost = False
                a.permission = lambda login: "read" if login == "writer" and lost else "admin"

                def lose_permission():
                    nonlocal lost
                    if phase != "after" or a.comments[42][-1]["body"].startswith("<!-- faber-04:42:"):
                        lost = True

                approval = 1
                if phase == "retry":
                    a.nodes.append(pr("OPEN", number=95, body="Refs #41"))
                    self.run_accept()
                    a.nodes.pop()
                    self.reauthorize()
                    lost = True
                    self.run_or_stop()
                    approval = 2
                elif phase == "before":
                    original = a.move

                    def move(issue, card, target):
                        original(issue, card, target)
                        if issue["number"] == 41:
                            lose_permission()

                    with patch.object(a, "move", side_effect=move):
                        self.run_or_stop()
                else:
                    self.during_comment(41 if phase == "sibling" else 42, lose_permission)
                self.assertTrue(lost)
                self.assertIn("#81、#92", a.comments[35][0]["body"])
                self.assertEqual("已合入 #81。", d.evidence_for(a.pulls()[35]))
                self.assertEqual("open", a.issues[42]["state"])
                lost = False
                os.environ["GITHUB_RUN_ATTEMPT"] = "2"
                a.writes.clear()
                self.run_accept()
                self.assertEqual("open", a.issues[42]["state"])
                self.assertEqual({35, 36}, d.exclusions(a, approval))
                self.assertEqual([], a.writes)
                os.environ.update(GITHUB_RUN_ATTEMPT="1", GITHUB_RUN_ID="789")
                a.events[42].append(dict(a.events[42][0], id=3, created_at="12"))
                a.event["issue"]["updated_at"] = "12"
                self.run_accept()
                self.assertEqual("closed", a.issues[42]["state"])
                a.writes.clear()
                self.run_accept()
                self.assertEqual([], a.writes)

    def test_missing_closed_receipt_does_not_prove_a_number_change(self):
        a = self.api
        self.during_comment(41, lambda: a.comments[35].clear())
        self.assertEqual("open", a.issues[42]["state"])
        self.assertEqual(set(), d.exclusions(a, 1))

    def test_unavailable_closed_receipt_pauses_without_claiming_pr_changes(self):
        a = self.api
        original = a.pages

        def unavailable(path):
            if path == "issues/35/comments" and a.issues[41]["state"] == "closed":
                raise RuntimeError("temporary API failure")
            return original(path)

        with patch.object(a, "pages", side_effect=unavailable):
            self.assertRaisesRegex(RuntimeError, "temporary API failure", self.run_accept)
        self.assertEqual("open", a.issues[42]["state"])
        self.assertEqual(set(), d.exclusions(a, 1))
        os.environ["GITHUB_RUN_ATTEMPT"] = "2"
        self.run_accept()
        self.assertEqual("closed", a.issues[42]["state"])

    def test_changed_prs_after_receipt_permanently_exclude_child(self):
        for mode in ("open", "edit", "remove", "retry_remove"):
            with self.subTest(mode=mode):
                os.environ.update(GITHUB_RUN_ATTEMPT="1", GITHUB_RUN_ID="123")
                self.api = a = PullSnapshotFake()
                original = copy.deepcopy(a.nodes)

                def change():
                    if mode == "open":
                        a.nodes.append(pr("OPEN", number=93, mergedAt=None, mergedBy=None))
                    elif mode == "edit":
                        a.nodes[0].update(body="edit\nRefs #35", lastEditedAt="04", editor={"login": "fengb3"})
                    else:
                        a.nodes[-1].update(body="removed", lastEditedAt="04", editor={"login": "fengb3"})

                if mode == "retry_remove":
                    self.interrupt_after_receipt()
                    change()
                    self.run_or_stop()
                else:
                    self.during_comment(35, change)
                if "remove" in mode:
                    self.assertIsNone(d.reason(a.issues[35], d.WAIT, a.pulls()[35], "03"))
                    self.assertEqual("已合入 #81。", d.evidence_for(a.pulls()[35]))
                self.assertIn("#81、#92", a.comments[35][0]["body"])
                self.assertEqual("open", a.issues[35]["state"])
                self.assertIn(35, d.exclusions(a, 1))
                a.nodes = original
                os.environ["GITHUB_RUN_ATTEMPT"] = "3"
                self.run_accept()
                self.assertEqual("open", a.issues[35]["state"])
                self.assertEqual(("35", d.WAIT), a.cards[35])
                self.assertEqual("open", a.issues[42]["state"])
                self.assertEqual(1, len([w for n, w in a.writes if n == 35]))
                self.reauthorize()
                self.run_accept()
                self.assertEqual("closed", a.issues[42]["state"])

    def test_unchanged_prs_can_reuse_receipt_and_repeat_without_writes(self):
        self.api = a = PullSnapshotFake()
        self.interrupt_after_receipt()
        a.nodes.reverse()
        self.run_accept()
        self.assertEqual(1, len(a.comments[35]))
        self.assertTrue(all(card[1] == d.DONE for card in a.cards.values()))
        a.writes.clear()
        self.run_accept()
        self.assertEqual([], a.writes)

    def test_parent_card_change_during_receipt_blocks_child(self):
        a = self.api
        self.during_comment(35, lambda: a.cards.update({42: ("42", d.DEV)}))
        self.assertIn(35, d.exclusions(a, 1))
        a.cards[42] = ("42", d.WAIT)
        self.run_accept()
        self.assertEqual("open", a.issues[35]["state"])
        self.assertEqual(("35", d.WAIT), a.cards[35])

    def test_tampered_or_conflicting_receipt_never_authorizes_close(self):
        for mutation in ("edited", "truncated", "no_marker", "duplicate", "wrong_run", "wrong_actor", "wrong_pr"):
            with self.subTest(mutation=mutation):
                self.api = a = Fake()
                os.environ["GITHUB_RUN_ATTEMPT"] = "1"
                self.interrupt_after_receipt()
                c = a.comments[35][0]
                if mutation == "edited":
                    c["updated_at"] = "07"
                elif mutation == "truncated":
                    c["body"] = c["body"].splitlines()[0]
                elif mutation == "no_marker":
                    c["body"] = c["body"].splitlines()[1]
                elif mutation == "duplicate":
                    a.comments[35].append(copy.deepcopy(c))
                elif mutation == "wrong_run":
                    c["body"] = c["body"].replace("/runs/123", "/runs/999")
                elif mutation == "wrong_actor":
                    c["user"]["id"] = 1
                else:
                    c["body"] = c["body"].replace("#81", "#99")
                self.run_or_stop()
                self.assertEqual("open", a.issues[35]["state"])
                self.assertEqual("open", a.issues[42]["state"])
                self.assertEqual(2 if mutation == "duplicate" else 1, len(a.comments[35]))

    def test_reopened_parent_needs_fresh_authorization(self):
        a = self.api
        self.run_accept()
        a.issues[42].update(state="open", state_reason="reopened")
        a.cards[42] = ("42", d.WAIT)
        a.events[42].append({"event": "reopened", "created_at": "06"})
        a.writes.clear()
        self.run_or_stop()
        self.assertEqual("open", a.issues[42]["state"])
        self.assertEqual([], a.writes)
        self.reauthorize()
        self.run_accept()
        self.assertEqual("closed", a.issues[42]["state"])

    def test_parent_blocked_after_receipt_cannot_retry_without_authorization(self):
        a = self.api

        def block_parent():
            if a.comments[42][-1]["body"].startswith("<!-- faber-04:42:"):
                a.issues[42]["issue_dependencies_summary"] = {"blocked_by": 1}

        self.during_comment(42, block_parent)
        self.assertEqual("open", a.issues[42]["state"])
        a.issues[42]["issue_dependencies_summary"]["blocked_by"] = 0
        self.run_or_stop()
        self.assertEqual("open", a.issues[42]["state"])
        self.reauthorize()
        self.run_accept()
        self.assertEqual("closed", a.issues[42]["state"])

    def test_transient_blocker_on_later_child_is_remembered(self):
        a = self.api
        self.interrupt_after_receipt()
        a.issues[41]["issue_dependencies_summary"] = {"blocked_by": 1}
        self.during_comment(36, lambda: a.issues[41].update(issue_dependencies_summary={"blocked_by": 0}))
        self.assertEqual("open", a.issues[41]["state"])
        self.run_accept()
        self.assertEqual("open", a.issues[41]["state"])

    def test_parent_blocked_or_unblocked_since_approval(self):
        for mode in ("dependency", "unblocked"):
            with self.subTest(mode=mode):
                self.api = a = Fake()
                if mode == "dependency":
                    a.issues[42]["issue_dependencies_summary"] = {"blocked_by": 1}
                else:
                    a.events[42].append({"event": "unlabeled", "label": {"name": d.BLOCKED},
                                         "created_at": "06"})
                self.run_or_stop()
                self.assertEqual("open", a.issues[42]["state"])
                self.assertEqual("open", a.issues[35]["state"])

    def test_final_recheck_catches_reclosure_and_edited_receipts(self):
        for mode in ("manual", "receipt"):
            with self.subTest(mode=mode):
                self.api = a = Fake()

                def change():
                    if mode == "manual":
                        a.events[35].extend([{"event": "reopened", "created_at": "06"},
                                             {"event": "closed", "created_at": "07", "actor": {"id": 1}}])
                    else:
                        a.comments[35][0]["body"] = a.comments[35][0]["body"].splitlines()[0]

                self.during_comment(41, change)
                self.assertEqual("open", a.issues[42]["state"])
                self.assertEqual(1, len(a.comments[42]))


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
    def test_only_successful_same_repo_pr_signal_can_request_sync_on_main(self):
        repo = {"id": 1475297083, "full_name": "fengb3/Faber", "default_branch": "main"}
        run = {"event": "pull_request", "path": ".github/workflows/dashboard-pr.yml",
               "conclusion": "success", "head_repository": repo, "pull_requests": []}
        env = {"GITHUB_ACTIONS": "true", "GITHUB_EVENT_PATH": "event", "GH_TOKEN": "fake",
               "FABER_PROJECT_TOKEN": "fake", "GITHUB_EVENT_NAME": "workflow_run",
               "GITHUB_REF": "refs/heads/main"}

        def deliver(**changes):
            event = {"action": "completed", "repository": repo, "workflow_run": {**run, **changes}}
            with patch.object(Path, "read_text", return_value=json.dumps(event)):
                d.main()

        with patch.dict(os.environ, env, clear=True), patch.object(d.sys, "argv", ["script"]), \
                patch.object(d, "sync") as sync, patch.object(d, "accept") as accept:
            for change in ({"event": "push"}, {"path": ".github/workflows/other.yml"},
                           {"conclusion": "cancelled"}, {"head_repository": {"id": 1}},
                           {"head_repository": None}):
                self.assertRaises(RuntimeError, deliver, **change)
            with patch.dict(os.environ, GITHUB_REF="refs/heads/0.4.x"):
                self.assertRaises(RuntimeError, deliver)
            sync.assert_not_called()
            # GitHub can omit PR associations after closure. Re-read all PRs from GitHub.
            deliver()
            sync.assert_called_once()
            self.assertEqual("sync", sync.call_args.args[0].mode)
            accept.assert_not_called()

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
        self.assertNotIn("pull_request_target", workflow)
        signal = Path(".github/workflows/dashboard-pr.yml").read_text(encoding="utf-8")
        self.assertNotIn("secrets.", signal)
        self.assertNotIn("uses:", signal)
        self.assertIn("permissions: {}", signal)
        self.assertIn("branches: [0.4.x]", signal)
        self.assertIn("workflows: [Dashboard PR]", workflow)
        self.assertNotIn("download-artifact", workflow)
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

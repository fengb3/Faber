"""Exercise the coordinator with synthetic events and a disposable Git repository."""
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from scripts import board_coordination as coordinator
from scripts import board_plan as board


def passed(sha):
    return dict(sha=sha, result="passed", run="test-run")


def issue(n):
    return dict(number=n, author=coordinator.OWNER_ID, state="open", claimed=False,
                labels=[], reopened=0, grant=0, children=[], blocked_by=[])


class CoordinationTests(unittest.TestCase):
    def setUp(self):
        self.directory = Path(self.enterContext(TemporaryDirectory()))
        self.nodes = {i: issue(i) for i in range(60, 64)}
        self.nodes[60].update(labels=[board.READY], grant=1, children=[61, 62, 63])
        self.nodes[63]["blocked_by"] = [61, 62]
        self.snapshot = dict(repo=coordinator.REPO, root=60, main="a" * 40,
                             issues=list(self.nodes.values()), git=dict(heads={}, integrated=[]))
        self.tasks = {str(n): dict(status="idle", failures=0, scopes=[str(n)]) for n in (61, 62, 63)}
        self.records = dict(repo=coordinator.REPO, owner=coordinator.OWNER_ID, root=60, grant=1,
                            authorized=True, integration_branch="stage", tasks=self.tasks)
        self.github = self.enterContext(patch.object(board, "github", return_value=[]))

    def step(self, action, n=None):
        return coordinator.coordinate(self.snapshot, self.records, self.directory, action, n)["next"]

    def start(self):
        self.assertEqual(self.step("claim"), "reserved")
        self.nodes[60].update(labels=[board.RUNNING], grant=2)
        self.records["grant"] = 2

    def dispatch(self, n):
        self.assertEqual(self.step("dispatch", n), "reserved")
        key = board.plan(self.snapshot, self.records)["items"][str(n)]["key"]
        self.tasks[str(n)].update(status="active", key=key, dispatch=f"ctx_{n}")

    def test_ready_is_only_a_claim_and_replay_cannot_relaunch_after_crash(self):
        with self.assertRaises(ValueError):
            self.step("dispatch", 61)
        with ThreadPoolExecutor(max_workers=4) as executor:
            self.assertCountEqual(executor.map(self.step, ["claim"] * 4),
                                  ["reserved", "reconcile", "reconcile", "reconcile"])
        self.nodes[60].update(labels=[board.RUNNING], grant=2)
        with self.assertRaises(ValueError):
            self.step("dispatch", 61)
        self.records["grant"] = 2
        self.assertEqual(self.step("dispatch", 61), "reserved")
        self.records = json.loads(json.dumps(self.records))
        self.assertEqual(self.step("dispatch", 61), "reconcile")
        self.assertEqual(self.step("dispatch", 62), "reserved")
        with self.assertRaises(ValueError):
            self.step("dispatch", 63)
        self.github.assert_not_called()

    def test_third_party_withdrawal_and_pause_fail_closed(self):
        for change in (dict(author=7), dict(claimed=True), dict(state="closed"),
                       dict(grant=0), dict(labels=[]), dict(labels=[board.READY, board.PAUSED])):
            with self.subTest(change=change), patch.dict(self.nodes[60], change), self.assertRaises(ValueError):
                self.step("claim")
        self.start()
        self.dispatch(61)
        for labels in ([], [board.RUNNING, board.PAUSED], [board.READY, board.RUNNING]):
            with patch.dict(self.nodes[60], labels=labels), self.assertRaises(ValueError):
                self.step("dispatch", 62)
        self.nodes[60]["grant"] = 3
        with self.assertRaises(ValueError):
            self.step("dispatch", 62)
        self.records["grant"] = 3
        self.assertEqual(self.step("dispatch", 62), "reserved")
        self.assertEqual(board.plan(self.snapshot, self.records)["active"], [61])

    def test_removing_pause_does_not_restore_old_grant(self):
        self.github.return_value = [
            dict(id=1, event="labeled", label=dict(name=board.READY)),
            dict(id=2, event="labeled", label=dict(name=board.PAUSED)),
            dict(id=3, event="unlabeled", label=dict(name=board.PAUSED)),
            dict(id=4, event="unlabeled", label=dict(name=board.READY)),
            dict(id=5, event="labeled", label=dict(name=board.READY)),
        ]
        with self.assertRaises(ValueError):
            coordinator.check_history(60, 1)
        coordinator.check_history(60, 5)

    def test_failure_requires_retry_and_manual_close_does_not_unlock(self):
        self.start()
        self.dispatch(61)
        self.tasks["61"].update(status="failed", failures=1)
        with self.assertRaises(ValueError):
            self.step("dispatch", 61)
        self.tasks["61"]["retry"] = True
        self.dispatch(61)
        self.tasks["61"].update(status="failed", failures=2)
        self.nodes[62]["state"] = "closed"
        for n in (61, 62, 63):
            with self.assertRaises(ValueError):
                self.step("dispatch", n)
        self.github.assert_not_called()
        with self.assertRaises(ValueError):
            self.step("pr")

    def git(self, *args):
        return subprocess.check_output(["git", "-C", str(self.directory), *args],
                                       stderr=subprocess.PIPE, text=True).strip()

    def commit(self, branch, base, text):
        self.git("switch", "-c", branch, base)
        (self.directory / "shared").write_text(text)
        self.git("add", "shared")
        self.git("commit", "-m", branch)
        return self.git("rev-parse", "HEAD")

    def test_real_git_conflict_failed_tests_reentry_and_moved_refs(self):
        self.git("init", "-b", "main")
        self.git("config", "user.name", "Test")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        self.git("config", "core.hooksPath", "unused-hooks")
        self.git("commit", "--allow-empty", "-m", "base")
        base = self.snapshot["main"] = self.git("rev-parse", "HEAD")
        self.start()
        for n in (61, 62):
            self.dispatch(n)
            head = self.commit(f"work/{n}", base, str(n))
            self.tasks[str(n)].update(status="succeeded", branch=f"work/{n}", head=head,
                                      tests=passed(head), integrated=head, acceptance="not_required")
        self.git("switch", "-c", "stage", "work/61")
        with self.assertRaises(subprocess.CalledProcessError):
            self.git("merge", "--no-edit", "work/62")
        self.assertEqual(self.git("diff", "--name-only", "--diff-filter=U"), "shared")
        raw_git = board.git

        def preview():
            with patch.object(board, "git", lambda *args: raw_git("-C", str(self.directory), *args)):
                self.snapshot["git"] = board.git_evidence(self.records, self.snapshot["main"])
            return board.plan(self.snapshot, self.records)

        self.records["tests"] = passed(self.git("rev-parse", "HEAD"))
        self.assertEqual(preview()["done"], [61])
        self.assertFalse(preview()["ready"])
        (self.directory / "shared").write_text("61+62")
        self.git("add", "shared")
        self.git("commit", "-m", "resolve shared file")
        tip = self.tasks["62"]["integrated"] = self.git("rev-parse", "HEAD")
        self.assertFalse(preview()["ready"])
        self.records["tests"] = passed(tip)
        self.tasks["62"]["tests"]["result"] = "failed"
        self.assertFalse(preview()["ready"])
        self.tasks["62"]["tests"]["result"] = "passed"
        self.assertEqual(preview()["ready"], [63])
        self.tasks["61"]["acceptance"] = "pending"
        self.assertFalse(preview()["ready"])
        self.tasks["61"]["acceptance"] = passed(tip)
        self.assertEqual(preview()["ready"], [63])
        self.git("switch", "work/61")
        self.git("commit", "--allow-empty", "-m", "new work")
        self.assertFalse(preview()["ready"])
        self.git("switch", "main")
        self.git("commit", "--allow-empty", "-m", "new main")
        self.snapshot["main"] = self.git("rev-parse", "HEAD")
        self.assertFalse(preview()["done"])

    def prepare_pr(self):
        self.start()
        tip = "f" * 40
        self.records["tests"] = passed(tip)
        self.snapshot["git"]["heads"]["stage"] = tip
        for n in (61, 62, 63):
            self.dispatch(n)
            head = f"{n:040x}"
            self.tasks[str(n)].update(status="succeeded", branch=str(n), head=head,
                                      tests=passed(head), integrated=tip, acceptance="not_required")
            self.snapshot["git"]["heads"][str(n)] = head
            self.snapshot["git"]["integrated"].append([self.snapshot["main"], head, tip, tip])
        self.pr = dict(number=90, body="Refs #60", state="open", mergeable=True, draft=False,
                       mergeable_state="clean",
                       base=dict(ref="main", sha=self.snapshot["main"]),
                       head=dict(ref="stage", sha=tip, repo=dict(full_name=coordinator.REPO)))

    def test_one_parent_one_pr_even_after_crash_or_manual_closure(self):
        self.prepare_pr()
        self.assertEqual(self.step("pr"), "reserved")
        self.assertEqual(self.step("pr"), "reconcile")
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        self.assertEqual(self.step("pr"), "recheck")
        self.pr.update(state="closed", merged=False)
        self.assertEqual(self.step("pr"), "closed")
        self.pr["merged"] = True
        self.snapshot["main"] = "d" * 40
        self.assertEqual(self.step("pr"), "verify_main")
        self.pr["head"]["repo"]["full_name"] = "fork/Faber"
        with self.assertRaises(ValueError):
            self.step("pr")
        self.github.side_effect = None
        self.github.return_value = [self.pr, self.pr]
        self.pr["head"]["repo"]["full_name"] = coordinator.REPO
        with self.assertRaises(ValueError):
            self.step("pr")

    def test_ci_retry_conflicts_discussions_acceptance_and_latest_review(self):
        self.prepare_pr()
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        tip = self.pr["head"]["sha"]
        review = self.records["review"] = dict(pr=90, main=self.snapshot["main"])
        for gate in ("checks", "independent", "discussions", "acceptance"):
            review[gate] = dict(passed(tip), result="failed")
            self.assertEqual(self.step("pr"), gate)
            review[gate] = passed(tip)
        self.assertEqual(self.step("pr"), "coordinator_decision")
        for state in ("blocked", "unstable", "behind", "unknown", None):
            with patch.dict(self.pr, mergeable_state=state):
                self.assertEqual(self.step("pr"), "recheck")
        for mergeable in (False, None):
            with patch.dict(self.pr, mergeable=mergeable):
                self.assertEqual(self.step("pr"), "check_conflict_or_draft")
        with patch.dict(self.pr["base"], sha="b" * 40):
            self.assertEqual(self.step("pr"), "refresh")
        with patch.dict(self.pr["head"], sha="d" * 40):
            self.assertEqual(self.step("pr"), "refresh")
        review["independent"]["sha"] = "c" * 40
        self.assertEqual(self.step("pr"), "independent")

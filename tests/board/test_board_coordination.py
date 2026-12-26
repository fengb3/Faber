"""Exercise the coordinator with synthetic events and a disposable Git repository."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import redirect_stderr, redirect_stdout
import io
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
        self.tasks = {str(n): dict(status="idle", failures=0, scopes=[str(n)], task=f"task_{n}") for n in (61, 62, 63)}
        self.records = dict(repo=coordinator.REPO, owner=coordinator.OWNER_ID, root=60, grant=1,
                            authorized=True, integration_branch="stage", tasks=self.tasks)
        approval = dict(node="root", source=1, edited=None, content="confirmed")
        self.snapshot["authorization"] = approval
        self.records.update(authorization=approval.copy(), session="owner-chat", run="run_1")
        self.live = dict(baseRefOid=self.snapshot["main"], headRefOid="f" * 40, reviewDecision=None,
                         reviewThreads=dict(pageInfo=dict(hasNextPage=False), nodes=[]),
                         comments=dict(totalCount=0, nodes=[]),
                         commits=dict(nodes=[dict(commit=dict(oid="f" * 40, statusCheckRollup=dict(state="SUCCESS")))]))
        self.query = self.enterContext(patch.object(board, "query", return_value=dict(pullRequest=self.live)))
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
        task = self.tasks[str(n)]
        task.update(status="active", key=key, base=self.snapshot["main"], attempt=task["failures"] + 1,
                    dispatch=f"ctx_{n}_{task['failures']}")

    def finish(self, n, **changes):
        task = self.tasks[str(n)]
        task.update(**changes)
        result = coordinator.coordinate(None, self.records, self.directory, "settle", n,
                                        key=task["key"], outcome="exited", evidence="worker_done")
        self.assertEqual(result["next"], "settled")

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
        self.assertIn("stale_dispatch", board.plan(self.snapshot, self.records)["items"]["61"]["reasons"])

    def test_failure_requires_retry_and_manual_close_does_not_unlock(self):
        self.start()
        self.dispatch(61)
        self.finish(61, status="failed", failures=1)
        with self.assertRaises(ValueError):
            self.step("dispatch", 61)
        self.tasks["61"]["retry"] = True
        self.dispatch(61)
        self.finish(61, status="failed", failures=2)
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
            self.finish(n, status="succeeded", branch=f"work/{n}", head=head,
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
            self.finish(n, status="succeeded", branch=str(n), head=head,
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
        review = self.records["review"] = dict(pr=90, main=self.snapshot["main"], grant=2,
                                                authorization=self.records["authorization"],
                                                discussion_version=board.fingerprint(self.live))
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

    def test_content_edit_handoff_pause_and_grant_identity(self):
        owner = dict(login="fengb3", databaseId=coordinator.OWNER_ID)
        row = dict(node_id="root", state="open")
        root = self.nodes[60]
        live = dict(id="root", number=60, state="OPEN", title="Bug", body="Scope", author=owner,
                    labels=dict(nodes=[dict(name=board.READY)], pageInfo=dict(hasNextPage=False)),
                    parent=None, editor=None, lastEditedAt=None)
        self.query.return_value = dict(databaseId=1475297083, nameWithOwner=coordinator.REPO, owner=owner,
                                       defaultBranchRef=dict(name="main"), issue=live)

        def event(i, name, kind="labeled"):
            return dict(id=i, event=kind, label=dict(name=name), actor=dict(id=coordinator.OWNER_ID),
                        created_at=f"2026-01-01T12:00:0{i}Z")

        events = [event(1, board.READY)]

        def read():
            self.snapshot["authorization"] = board.authorization(row, root, events)
            return self.snapshot["authorization"]

        original = self.records["authorization"] = read()
        live["updatedAt"] = "progress only"
        events.append(dict(id=50, event="project_v2_item_status_changed"))
        self.assertEqual(read(), original)
        for change in (dict(body="edit"), dict(title="edit"), dict(author=dict(login="other")),
                       dict(lastEditedAt=events[0]["created_at"], editor=owner)):
            with patch.dict(live, change):
                read()
                with self.assertRaises(ValueError):
                    self.step("claim")
        with patch.dict(live, id="different"), self.assertRaises(ValueError):
            read()
        read()
        self.assertEqual(self.step("claim"), "reserved")
        events.extend([event(2, board.READY, "unlabeled"), event(3, board.RUNNING)])
        live["labels"]["nodes"] = [dict(name=board.RUNNING)]
        root.update(grant=3, labels=[board.RUNNING])
        self.records["grant"] = 3
        self.assertEqual(read(), original)
        for second in (2, 4):
            with patch.dict(live, editor=owner, lastEditedAt=f"2026-01-01T12:00:0{second}Z"):
                self.assertIsNone(read())
                with self.assertRaises(ValueError):
                    self.step("dispatch", 61)
        with patch.dict(events[2], actor=dict(id=7)):
            self.assertIsNone(read())
        self.assertEqual(read(), original)
        events.extend([event(4, "Agent:Paused"), event(5, "Agent:Paused", "unlabeled")])
        self.assertIsNone(read())
        events.extend([event(6, board.RUNNING, "unlabeled"), event(7, board.READY)])
        live["labels"]["nodes"] = [dict(name=board.READY)]
        root.update(grant=7, labels=[board.READY])
        self.records.update(grant=7, assignment="confirmed", authorization=read())
        self.assertEqual(self.step("renew"), "reserved")
        self.assertEqual(len(list(self.directory.glob("*-prior-*.json"))), 1)

    def test_pending_claim_survives_new_key_and_blocks_conflicts_and_capacity(self):
        self.start()
        with ThreadPoolExecutor(max_workers=4) as executor:
            results = list(executor.map(lambda _: self.step("dispatch", 61), range(4)))
        self.assertCountEqual(results, ["reserved", "reconcile", "reconcile", "reconcile"])
        original = board.pending_claims(self.directory, 60)[0]
        self.snapshot["main"] = "b" * 40
        self.tasks["61"]["scopes"] = ["moved"]
        self.tasks["62"]["scopes"] = original["scopes"]
        self.nodes[61]["blocked_by"] = [62]
        self.assertEqual(self.step("dispatch", 61), "reconcile")
        with self.assertRaises(ValueError):
            self.step("dispatch", 62)
        self.tasks["62"]["scopes"] = ["other"]
        plan = board.plan(self.snapshot, self.records, limit=1, pending=[original])
        self.assertIn("capacity", plan["items"]["62"]["reasons"])
        for key, evidence in (("wrong", "exit"), (original["key"], "")):
            with self.assertRaises(ValueError):
                coordinator.coordinate(None, self.records, self.directory, "settle", 61,
                                       key=key, outcome="not_started", evidence=evidence)
        self.assertEqual(coordinator.coordinate(None, self.records, self.directory, "settle", 61,
                         key=original["key"], outcome="not_started", evidence="verified-run")["next"], "settled")
        self.assertEqual(self.step("dispatch", 62), "reserved")

    def test_success_after_retry_keeps_attempt_and_preserves_receipts(self):
        self.start()
        old = self.tasks["61"].copy()
        self.dispatch(61)
        self.finish(61, status="failed", failures=1)
        with patch.dict(self.tasks, {"61": old}):
            self.assertEqual(self.step("dispatch", 61), "reconcile")
        self.tasks["61"]["retry"] = True
        self.dispatch(61)
        tip = "f" * 40
        self.records["tests"] = passed(tip)
        self.snapshot["git"] = dict(heads={"stage": tip, "work": tip},
                                    integrated=[[self.snapshot["main"], tip, tip, tip]])
        self.finish(61, status="succeeded", failures=0, head=tip, tests=passed(tip),
                    branch="work", integrated=tip, acceptance="not_required")
        self.assertEqual(board.plan(self.snapshot, self.records)["done"], [61])
        self.assertEqual(len(list(self.directory.glob("*-audit-*.json"))), 2)
        self.tasks["61"]["attempt"] = 1
        self.assertNotIn(61, board.plan(self.snapshot, self.records)["done"])

    def review(self):
        tip = self.pr["head"]["sha"]
        self.records["review"] = dict(pr=90, main=self.snapshot["main"], grant=self.records["grant"],
                                      authorization=self.records["authorization"],
                                      discussion_version=board.fingerprint(self.live),
                                      checks=passed(tip), discussions=passed(tip),
                                      independent=passed(tip), acceptance=passed(tip))

    def test_main_advance_revalidates_same_delivery_and_same_pr(self):
        self.prepare_pr()
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        self.review()
        self.assertEqual(self.step("pr"), "coordinator_decision")
        original = json.loads(json.dumps(self.tasks))
        main, tip = "d" * 40, "e" * 40
        self.snapshot["main"] = self.pr["base"]["sha"] = self.live["baseRefOid"] = main
        self.pr["head"]["sha"] = self.live["headRefOid"] = self.snapshot["git"]["heads"]["stage"] = tip
        self.live["commits"]["nodes"][0]["commit"]["oid"] = tip
        for row in self.snapshot["git"]["integrated"]:
            row[0], row[3] = main, tip
        self.records["tests"] = passed(tip)
        self.assertEqual(self.step("pr"), "reconcile")
        for task in self.tasks.values():
            task["revalidations"] = {main: dict(passed(tip), key=task["key"], head=task["head"])}
        self.assertEqual(self.step("pr"), "recheck")
        self.review()
        self.assertEqual(self.step("pr"), "coordinator_decision")
        for n, task in self.tasks.items():
            self.assertEqual(original[n], {k: v for k, v in task.items() if k != "revalidations"})
        self.tasks["61"]["revalidations"][main]["key"] = "different"
        self.assertEqual(self.step("pr"), "reconcile")

    def test_same_head_discussions_reapproval_and_closing_keywords(self):
        self.prepare_pr()
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        self.review()
        self.assertEqual(self.step("pr"), "coordinator_decision")
        with patch.dict(self.records["review"], grant=1):
            self.assertEqual(self.step("pr"), "recheck")
        with patch.dict(self.records["review"], authorization=dict(content="old")):
            self.assertEqual(self.step("pr"), "recheck")
        self.live["comments"]["nodes"].append(dict(id="comment"))
        self.assertEqual(self.step("pr"), "discussions")
        self.review()
        self.live["reviewThreads"]["nodes"].append(dict(isResolved=False))
        self.assertEqual(self.step("pr"), "discussions")
        self.live["reviewThreads"]["nodes"][0]["isResolved"] = True
        self.assertEqual(self.step("pr"), "discussions")
        self.review()
        self.assertEqual(self.step("pr"), "coordinator_decision")
        for text in ("Closes #60", "fix: fengb3/Faber#60", "Resolved https://github.com/example", "Refs #61"):
            with patch.dict(self.pr, body="Refs #60\n" + text), self.assertRaises(ValueError):
                self.step("pr")
        self.nodes[60]["grant"] = self.records["grant"] = 9
        self.assertEqual(self.step("pr"), "reconcile")
        self.assertFalse(board.plan(self.snapshot, self.records)["done"])

    def test_pending_acceptance_allows_pr_but_neither_delivery_nor_dispatch(self):
        self.prepare_pr()
        self.tasks["61"]["acceptance"] = "pending"
        self.assertEqual(self.step("pr"), "reserved")
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        self.review()
        self.assertEqual(self.step("pr"), "acceptance")
        self.assertNotIn(63, board.plan(self.snapshot, self.records)["done"])
        with self.assertRaises(ValueError):
            self.step("dispatch", 63)

    def test_single_bug_can_open_pr_while_waiting_for_acceptance(self):
        self.nodes[60]["children"] = []
        self.snapshot["issues"] = [self.nodes[60]]
        self.tasks = self.records["tasks"] = {"60": self.tasks["61"]}
        self.start()
        self.dispatch(60)
        tip = "f" * 40
        self.records["tests"] = passed(tip)
        self.snapshot["git"] = dict(heads={"stage": tip, "work": tip},
                                    integrated=[[self.snapshot["main"], tip, tip, tip]])
        self.finish(60, status="succeeded", head=tip, tests=passed(tip),
                    branch="work", integrated=tip, acceptance="pending")
        self.assertEqual(self.step("pr"), "reserved")

    def test_offline_orca_handoff(self):
        """No Orca CLI or network. A fake executor reports only after the simulated reboot."""
        message = self.directory / "locator.json"
        ledger = self.directory / "records.json"
        (self.directory / "coordinator.json").write_text(json.dumps(dict(session="owner-chat")))
        locator = dict(kind="faber.board.ready.v1", repo=coordinator.REPO, issue=60)
        self.enterContext(patch.object(board, "read_snapshot", return_value=self.snapshot))
        process = self.enterContext(patch.object(subprocess, "run"))

        def run(action, *args, session="owner-chat", expected=0):
            output = io.StringIO()
            with redirect_stdout(output), redirect_stderr(output):
                code = coordinator.main([action, "--session", session, "--message", str(message),
                                         "--records", str(ledger), *args])
            self.assertEqual(code, expected, output.getvalue())
            if not code:
                return json.loads(output.getvalue())["next"]

        for bad in (dict(locator, issue=True), dict(locator, repo="fork/Faber"),
                    dict(locator, text="untrusted"), dict(locator, kind="worker_done")):
            message.write_text(json.dumps(bad))
            run("receive", expected=2)
        message.write_text(json.dumps(locator))
        run("receive", session="other", expected=2)
        self.assertEqual(run("receive"), "inspect")
        self.assertFalse(list(self.directory.glob("*-claim.json")))
        self.assertEqual(run("receive"), "reconcile")
        ledger.write_text(json.dumps(self.records))
        self.assertEqual(run("claim"), "reserved")
        self.nodes[60].update(labels=[board.RUNNING], grant=2)
        self.records["grant"] = 2
        tip = "f" * 40
        self.snapshot["git"]["heads"]["stage"] = tip
        self.records["tests"] = passed(tip)
        workers = {}

        def dispatch(n):
            ledger.write_text(json.dumps(self.records))
            args = ("--issue", str(n))
            self.assertEqual(run("dispatch", *args), "reserved")
            receipt = board.load(self.directory / f"faber-60-leaf-{n}.json")
            workers[n] = dict(key=receipt["key"], dispatch=f"fake-{n}", status="active", base=receipt["base"])
            # Reconstruct from disk after launch but before the active write.
            self.assertEqual(run("dispatch", *args), "reconcile")
            self.tasks[str(n)].update(workers[n])

        def worker_done(n):
            task = self.tasks[str(n)]
            self.assertEqual(task["dispatch"], workers.pop(n)["dispatch"])
            task.update(status="succeeded")
            self.assertNotIn(n, board.plan(self.snapshot, self.records)["done"])
            head = f"{n:040x}"
            task.update(branch=str(n), head=head, integrated=tip, tests=passed(head), acceptance="not_required")
            self.snapshot["git"]["heads"][str(n)] = head
            self.snapshot["git"]["integrated"].append([self.snapshot["main"], head, tip, tip])
            ledger.write_text(json.dumps(self.records))
            self.assertEqual(run("settle", "--issue", str(n), "--outcome", "exited",
                                 "--key", task["key"], "--evidence", "fake-exit"), "settled")

        dispatch(61)
        dispatch(62)
        self.assertEqual(run("receive"), "reconcile")
        worker_done(61)
        run("dispatch", "--issue", "63", expected=2)
        worker_done(62)
        dispatch(63)
        worker_done(63)
        self.assertEqual(run("pr"), "reserved")
        self.pr = dict(number=90, body="Refs #60", state="open", mergeable=True, draft=False,
                       mergeable_state="clean", base=dict(ref="main", sha=self.snapshot["main"]),
                       head=dict(ref="stage", sha=tip, repo=dict(full_name=coordinator.REPO)))
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        rollup = self.live["commits"]["nodes"][0]["commit"]["statusCheckRollup"]
        rollup["state"] = "PENDING"
        self.assertEqual(run("pr"), "checks")
        rollup["state"] = "SUCCESS"
        self.assertEqual(run("pr"), "recheck")
        self.review()
        ledger.write_text(json.dumps(self.records))
        self.assertEqual(run("pr"), "coordinator_decision")
        self.live["comments"]["nodes"].append(dict(id="new"))
        self.assertEqual(run("pr"), "discussions")
        self.review()
        ledger.write_text(json.dumps(self.records))
        self.assertEqual(run("pr"), "coordinator_decision")
        process.assert_not_called()

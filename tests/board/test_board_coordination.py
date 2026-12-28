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


def completion(link, started, outcome, evidence, creator="owner-chat"):
    return dict(link=link, creator=creator, worker="author", started=started,
                finished=started + 1, outcome=outcome, evidence=evidence,
                exit=dict(task=link["task_id"], dispatch=link["id"], run=link["run_id"],
                          state="exited", observed=started + 2, evidence="exit-" + link["id"]))

class CoordinationTests(unittest.TestCase):
    def setUp(self):
        self.directory = Path(self.enterContext(TemporaryDirectory()))
        self.nodes = {i: issue(i) for i in range(60, 64)}
        self.nodes[60].update(labels=[board.READY], grant=1, children=[61, 62, 63])
        self.nodes[63]["blocked_by"] = [61, 62]
        self.snapshot = dict(repo=coordinator.REPO, root=60, main="a" * 40,
                             issues=list(self.nodes.values()), git=dict(heads={}, integrated=[]))
        self.tasks = {str(n): dict(status="idle", failures=0, scopes=[str(n)], task=f"task_{n}") for n in (61, 62, 63)}
        self.tasks["63"]["dependency_mode"] = "order"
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
        if task.get("dependency_mode") != "code":
            task["start"] = self.snapshot["main"]

    def finish(self, n, **changes):
        task = self.tasks[str(n)]
        task.update(**changes)
        result = coordinator.coordinate(None, self.records, self.directory, "settle", n,
                                        key=task["key"], outcome="exited", evidence="worker_done")
        self.assertEqual(result["next"], "settled")

    def synthetic_start(self, branch, start, head):
        facts = self.snapshot["git"]
        if "starts" not in facts:
            facts["starts"] = {}

            def git(*args):
                self.assertEqual(args[:2], ("merge-base", "--is-ancestor"))
                return subprocess.CompletedProcess(args, int(list(args[2:]) not in facts["starts"].values()))

            self.enterContext(patch.object(board, "git", git))
        facts["starts"][branch] = [start, head]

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

    def init_git(self):
        self.git("init", "-b", "main")
        self.git("config", "user.name", "Test")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        self.git("config", "core.hooksPath", "unused-hooks")
        self.git("commit", "--allow-empty", "-m", "base")
        base = self.snapshot["main"] = self.git("rev-parse", "HEAD")
        raw_git = board.git
        self.enterContext(patch.object(board, "git", lambda *args: raw_git("-C", str(self.directory), *args)))
        return base

    def test_real_git_conflict_failed_tests_reentry_and_moved_refs(self):
        base = self.init_git()
        self.start()
        for n in (61, 62):
            self.dispatch(n)
            head = self.commit(f"work/{n}", base, str(n))
            # Identical tree, no ancestry from the recorded launch.
            unrelated = self.git("commit-tree", "HEAD^{tree}", "-m", "unrelated")
            before = self.saved_json()
            with self.assertRaises(ValueError):
                self.finish(n, status="succeeded", branch=f"work/{n}", head=unrelated,
                            tests=passed(unrelated), integrated=unrelated, acceptance="not_required")
            self.assertEqual(before, self.saved_json())
            self.finish(n, status="succeeded", branch=f"work/{n}", head=head,
                                      tests=passed(head), integrated=head, acceptance="not_required")
        self.git("switch", "-c", "stage", "work/61")
        with self.assertRaises(subprocess.CalledProcessError):
            self.git("merge", "--no-edit", "work/62")
        self.assertEqual(self.git("diff", "--name-only", "--diff-filter=U"), "shared")

        def preview():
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
            self.synthetic_start(str(n), self.tasks[str(n)]["start"], head)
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
        self.synthetic_start("work", self.snapshot["main"], tip)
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
            task["revalidations"] = {main: dict(passed(tip), key=task["key"], head=task["head"],
                                                 integrated=task["integrated"])}
        self.assertEqual(self.step("pr"), "recheck")
        self.review()
        self.assertEqual(self.step("pr"), "coordinator_decision")
        for n, task in self.tasks.items():
            self.assertEqual(original[n], {k: v for k, v in task.items() if k != "revalidations"})
        leaf = self.tasks["63"]
        self.snapshot["git"]["integrated"].append([main, leaf["head"], tip, tip])
        with patch.dict(leaf, integrated=tip):
            self.assertEqual(self.step("pr"), "reconcile")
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
        self.synthetic_start("work", self.snapshot["main"], tip)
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
            workers[n] = dict(key=receipt["key"], dispatch=f"fake-{n}", status="active", base=receipt["base"],
                              start=self.snapshot["main"])
            # Reconstruct from disk after launch but before the active write.
            self.assertEqual(run("dispatch", *args), "reconcile")
            self.tasks[str(n)].update(workers[n])

        def worker_done(n):
            task = self.tasks[str(n)]
            self.assertEqual(task["dispatch"], workers.pop(n)["dispatch"])
            task.update(status="succeeded")
            self.assertNotIn(n, board.plan(self.snapshot, self.records)["done"])
            head = f"{n:040x}"
            self.synthetic_start(str(n), self.snapshot["main"], head)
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

    def test_finished_worker_repair_recovers_without_resend_and_rechecks_same_pr(self):
        # A synthetic Home Chat and an absolute, isolated state directory. No Orca calls.
        self.records["session"] = "chat:00000000-0000-4000-8000-000000000001"
        self.prepare_pr()
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        self.review()
        old = self.tasks["63"]
        review = self.records["review"]
        ledger = self.directory / "records.json"
        ledger.write_text(json.dumps(self.records))
        (self.directory / "coordinator.json").write_text(json.dumps(dict(session=self.records["session"])))
        leaf = self.directory / "faber-60-leaf-63.json"
        receipt, link = self.directory / "send.json", self.directory / "link.json"
        self.enterContext(patch.object(board, "read_snapshot", return_value=self.snapshot))
        process = self.enterContext(patch.object(subprocess, "run"))

        def run(action, *args, code=0):
            output = io.StringIO()
            with redirect_stdout(output), redirect_stderr(output):
                status = coordinator.main([action, "--session", self.records["session"], "--records", str(ledger),
                                           "--issue", "63", *args])
            self.assertEqual(status, code, output.getvalue())
            if not code:
                return json.loads(output.getvalue())

        self.assertTrue(ledger.is_absolute())
        self.assertEqual(run("pr")["next"], "coordinator_decision")
        self.assertFalse(leaf.exists())
        repair = ("repair", "--key", old["key"], "--evidence", "review-1")
        prepared = run(*repair)
        self.assertEqual(prepared["next"], "reserved")
        self.assertEqual(prepared["followUpOf"], old["dispatch"])
        self.assertEqual(prepared["attempt"], 2)
        key = prepared["key"]
        prior = board.load(leaf)
        self.assertEqual(prior["previous"], old)
        self.assertEqual(prior["review"], review)
        self.assertNotIn("review", board.load(ledger))
        self.assertEqual(run("pr")["next"], "reconcile")
        pending = board.pending_claims(self.directory, 60)
        self.assertNotIn(63, board.plan(self.snapshot, board.load(ledger), pending=pending)["done"])
        # Crash after the one send, before writing back its result.
        self.snapshot["main"] = "d" * 40
        self.assertEqual(run(*repair)["next"], "reconcile")
        self.assertEqual(run("dispatch")["next"], "reconcile")
        self.snapshot["main"] = self.live["baseRefOid"]
        settle = ("settle", "--key", key, "--evidence", "exit-2", "--outcome")
        self.assertEqual(run("bind", "--key", key)["next"], "reconcile")
        for outcome in ("not_started", "exited"):
            run(*settle, outcome, code=2)
        answer = dict(taskId="task_next", dispatchId="ctx_next", followUpOf=old["dispatch"])
        identity = dict(run_id=self.records["run"], task_id="task_next", id="ctx_next",
                        follow_up_of_dispatch_id=old["dispatch"])
        session = self.records["session"]
        proof = dict(target=old["dispatch"], key=key, reason="review-1", reserved=4, sent=5,
                     creator=session, pr=90, head=old["head"], integrated="f" * 40, tip="f" * 40,
                     task="task_next", dispatch="ctx_next", run="run_1", worker="author", evidence="send-c")
        origin = dict(identity, id=old["dispatch"], task_id=old["task"], follow_up_of_dispatch_id=None)
        proof_path, done = self.directory / "proof.json", self.directory / "done.json"
        proof_path.write_text(json.dumps(proof))
        done.write_text(json.dumps(completion(origin, 1, "succeeded", "worker_done", session)))
        bind = ("bind", "--key", key, "--receipt", str(receipt), "--link", str(link),
                "--proof", str(proof_path), "--origin", str(done))
        run(*bind, code=2)
        for bad, wrong_link in ((dict(followUpOf="other"), {}), (dict(runId="other"), {}),
                                ({}, dict(run_id="other")), ({}, dict(follow_up_of_dispatch_id="other")),
                                (dict(taskId=old["task"]), dict(task_id=old["task"])),
                                (dict(dispatchId=old["dispatch"]), dict(id=old["dispatch"])),
                                (dict(taskId="task_bogus"), {}), (dict(dispatchId="ctx_bogus"), {})):
            receipt.write_text(json.dumps(dict(ok=True, result=dict(answer, **bad))))
            link.write_text(json.dumps(dict(identity, **wrong_link)))
            run(*bind, code=2)
            self.assertEqual(board.load(leaf), prior)
        receipt.write_text(json.dumps(dict(ok=True, result=answer)))
        link.write_text(json.dumps(identity))
        self.assertEqual(run(*bind)["next"], "bound")
        self.assertEqual(run(*bind)["next"], "reconcile")
        self.assertEqual(run(*repair)["next"], "reconcile")
        active = board.load(ledger)
        task = active["tasks"]["63"]
        self.assertEqual((task["task"], task["dispatch"], task["attempt"]), ("task_next", "ctx_next", 2))
        self.assertEqual(board.plan(self.snapshot, active)["active"], [63])
        self.assertNotIn("tests", task)
        done.write_text(json.dumps(completion(identity, 6, "succeeded", "exit-2", session)))
        settle = (*settle[:-1], "--completion", str(done), "--outcome")
        run(*settle, "exited", code=2)
        head, tip = "b" * 40, "c" * 40
        self.synthetic_start("63", old["head"], head)
        task.update(status="succeeded", branch="63", head=head, tests=passed(head),
                    integrated=tip, acceptance="not_required")
        active["tests"] = passed(tip)
        for change in (dict(dispatch=old["dispatch"]), dict(task=old["task"]), dict(key=old["key"])):
            with patch.dict(task, change):
                ledger.write_text(json.dumps(active))
                run(*settle, "exited", code=2)
        ledger.write_text(json.dumps(active))
        self.snapshot["git"]["heads"].update({"stage": tip, "63": head})
        for row in self.snapshot["git"]["integrated"]:
            row[3] = tip
        self.snapshot["git"]["integrated"].append([self.snapshot["main"], head, tip, tip])
        # The worker delivered a new commit and the tested integration still contains the old tip.
        with patch.object(board, "git_evidence", return_value=self.snapshot["git"]), patch.object(
                board, "git", side_effect=[subprocess.CompletedProcess([], c) for c in (1, 0)]):
            self.assertEqual(run(*settle, "exited")["next"], "settled")
        self.assertFalse(leaf.exists())
        self.assertEqual(len(list(self.directory.glob("*-audit-*.json"))), 4)
        self.pr["head"]["sha"] = self.live["headRefOid"] = self.live["commits"]["nodes"][0]["commit"]["oid"] = tip
        self.assertEqual(run("pr")["next"], "recheck")
        active["review"] = review
        ledger.write_text(json.dumps(active))
        self.assertNotEqual(run("pr")["next"], "coordinator_decision")
        self.records = active
        self.review()
        ledger.write_text(json.dumps(self.records))
        result = run("pr")
        self.assertEqual((result["pr"], result["next"]), (90, "coordinator_decision"))
        run(*repair, code=2)
        # A second fix targets the new Dispatch. Neither the previous link nor a third fix is valid.
        second = run("repair", "--key", key, "--evidence", "review-2")
        self.assertEqual((second["followUpOf"], second["attempt"]), ("ctx_next", 3))
        proof_path.write_text(json.dumps(dict(proof, target="ctx_next", key=second["key"], reason="review-2",
                                              reserved=9, sent=10, head=head, integrated=tip, tip=tip,
                                              task="task_last", dispatch="ctx_last", evidence="send-d")))
        again = ("bind", "--key", second["key"], "--receipt", str(receipt), "--link", str(link),
                 "--proof", str(proof_path))
        run(*again, code=2)
        receipt.write_text(json.dumps(dict(taskId="task_last", dispatchId="ctx_last", followUpOf="ctx_next")))
        link.write_text(json.dumps(dict(identity, task_id="task_last", id="ctx_last",
                                        follow_up_of_dispatch_id="ctx_next")))
        self.assertEqual(run(*again)["next"], "bound")
        last = board.load(ledger)
        self.assertEqual(board.plan(self.snapshot, last)["active"], [63])
        self.assertEqual(last["tasks"]["63"]["repair_from"], head)
        last["tasks"]["63"].update(status="failed", failures=1)
        ledger.write_text(json.dumps(last))
        done.write_text(json.dumps(completion(board.load(link), 11, "failed", "exit-3", session)))
        self.assertEqual(run("settle", "--key", second["key"], "--evidence", "exit-3",
                             "--outcome", "exited", "--completion", str(done))["next"], "settled")
        run("repair", "--key", second["key"], "--evidence", "review-3", code=2)
        process.assert_not_called()

    def publication(self):
        self.tasks["63"]["worktree"] = "workspace-63"
        self.prepare_pr()
        self.enterContext(patch.object(board, "git", return_value=subprocess.CompletedProcess([], 0, b"b" * 40)))
        self.assertEqual(self.step("pr"), "reserved")
        self.github.side_effect = lambda *args: [self.pr] if len(args) == 2 else self.pr
        self.review()
        self.old = self.tasks["63"]
        self.leaf = self.directory / "faber-60-leaf-63.json"
        self.ledger = self.directory / "ledger.json"
        self.ledger.write_text(json.dumps(self.records))
        self.delivery = dict(root=60, issue=63, key=self.old["key"], branch="63", worktree="workspace-63",
                             head=self.old["head"], integrated=self.old["integrated"],
                             integration_branch="stage", tip="f" * 40, pr=90)

        def link(task, dispatch, parent):
            return dict(task_id=task, id=dispatch, run_id="run_1", follow_up_of_dispatch_id=parent)

        def completed(identity, start, outcome, evidence):
            return dict(link=identity, creator="owner-chat", worker="author", started=start,
                        finished=start + 1, outcome=outcome, evidence=evidence,
                        exit=dict(task=identity["task_id"], dispatch=identity["id"], run="run_1",
                                  state="exited", observed=start + 2, evidence="exit-" + identity["id"]))

        def unchanged(identity):
            state = dict(branch="63", worktree="workspace-63", head=self.old["head"], tip="f" * 40,
                         tree="b" * 40, status=[])
            return dict(link=identity.copy(), before=state, after=state.copy(), changes=[],
                        evidence="trace-" + identity["id"])

        a = link(self.old["task"], self.old["dispatch"], None)
        b = link("task_pr", "ctx_pr", a["id"])
        self.lineage = dict(delivery=self.delivery, origin=completed(a, 1, "succeeded", "worker_done"),
                            publication=completed(b, 5, "succeeded", "done-b"),
                            instruction=dict(kind="create_pr", target=a["id"], delivery=self.delivery.copy(),
                                             sent=4, evidence="create-only"),
                            send=dict(taskId="task_pr", dispatchId="ctx_pr", followUpOf=a["id"]),
                            git=unchanged(b))
        self.link = link("task_fix", "ctx_fix", b["id"])
        self.send = dict(taskId="task_fix", dispatchId="ctx_fix", followUpOf=b["id"])
        self.failure = dict(completion=completed(self.link.copy(), 9, "failed", "done-c"),
                            git=unchanged(self.link))

    def repair_step(self, action, **kwargs):
        return coordinator.coordinate(self.snapshot, board.load(self.ledger), self.directory, action, 63,
                                      ledger=self.ledger, **kwargs)

    def reserve_fix(self, **kwargs):
        result = self.repair_step("repair", key=self.old["key"], evidence="finding", **kwargs)
        self.assertEqual(result["next"], "reserved")
        if "lineage" in kwargs:
            self.assertEqual((result["target"], result["followUpOf"]), (self.old["dispatch"], "ctx_pr"))
        self.key = result["key"]
        self.proof = dict(target=self.old["dispatch"], key=self.key, reason="finding", reserved=8, sent=9,
                          creator="owner-chat", pr=90, head=self.old["head"], integrated="f" * 40, tip="f" * 40,
                          task="task_fix", dispatch="ctx_fix", run="run_1", worker="author", evidence="send-c")

    def test_reserved_start_order_preserves_original_through_legacy_publication(self):
        self.publication()
        archive = next(p for p in self.directory.glob("*-audit-*.json") if board.load(p)["issue"] == 63)
        audit = board.load(archive)
        self.assertIsNone(audit["start"])
        self.assertEqual(audit["record"]["start"], audit["base"])
        self.assertEqual(audit["record"], board.load(self.ledger)["tasks"]["63"])
        legacy = archive.with_name("faber-60-audit-" + "1" * 32 + ".json")
        archive.rename(legacy)
        original = legacy.read_bytes()
        self.reserve_fix()
        self.legacy_leaf()
        self.assertIsNone(board.load(self.leaf)["start"])
        self.assertEqual(self.fail_fix()["next"], "failed")
        before = self.saved_json()
        self.assertEqual(self.fail_fix()["next"], "reconcile")
        self.assertEqual(before, self.saved_json())
        self.assertEqual(legacy.read_bytes(), original)
        self.assertNotIn(63, board.plan(self.snapshot, board.load(self.ledger))["done"])

    def test_reserved_start_conflicts_do_not_settle_or_unlock(self):
        self.start()
        self.dispatch(61)
        path = self.directory / "faber-60-leaf-61.json"
        receipt = board.load(path)
        task = self.tasks["61"]
        head = "b" * 40
        task.update(status="succeeded", branch="work", head=head, tests=passed(head),
                    integrated=head, acceptance="not_required")
        self.synthetic_start("work", task["base"], head)
        for key, value in (("start", None), ("start", head), ("start", False),
                           ("base", head), ("dependency_mode", "code"), ("tests", passed(task["base"])),
                           ("head", "e" * 40)):
            with self.subTest(field=key, value=value), patch.dict(task, {key: value}):
                before = self.saved_json()
                with self.assertRaises(ValueError):
                    self.finish(61)
                self.assertEqual(before, self.saved_json())
        for invalid in ({k: v for k, v in receipt.items() if k != "start"},
                        dict(receipt, start=task["base"]), dict(receipt, start="")):
            path.write_text(json.dumps(invalid))
            before = self.saved_json()
            with self.assertRaises(ValueError):
                self.finish(61)
            self.assertEqual(before, self.saved_json())
            pending = board.pending_claims(self.directory, 60)
            plan = board.plan(self.snapshot, self.records, pending=pending)
            self.assertIn("already_claimed", plan["items"]["61"]["reasons"])
            self.assertIn("waiting:#61", plan["items"]["63"]["reasons"])

    def test_reserved_start_missing_or_forged_audit_preserves_pending_repair(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        path = next(p for p in self.directory.glob("*-audit-*.json") if board.load(p)["issue"] == 63)
        audit = board.load(path)
        missing = {k: v for k, v in audit.items() if k != "start"}
        for invalid in (missing, dict(audit, start=self.old["start"]), dict(audit, start=False),
                        dict(audit, protocol=2), dict(audit, base=self.old["integrated"]),
                        dict(audit, record=dict(self.old, start=None)), dict(audit, evidence="")):
            path.write_text(json.dumps(invalid))
            before = self.saved_json()
            for _ in range(2):
                with self.assertRaises(ValueError):
                    self.fail_fix()
                self.assertEqual(before, self.saved_json())
        # Even matching copies cannot turn a missing or unrelated launch into proof.
        missing = {k: v for k, v in self.old.items() if k != "start"}
        for forged in (missing, dict(self.old, start=None), dict(self.old, start="short"),
                       dict(self.old, start=self.old["head"]), dict(self.old, start=self.old["integrated"]),
                       dict(self.old, start="e" * 40)):
            path.write_text(json.dumps(dict(audit, record=forged)))
            with self.subTest(start=forged.get("start")), self.assertRaises(ValueError):
                coordinator.repair_audit(self.directory, self.records, 63, forged)

    def test_reserved_start_repair_cannot_inherit_an_initial_start(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        args = self.failed_binding(dict(key=self.key, response=self.send, link=self.link, proof=self.proof))
        records = board.load(self.ledger)
        task = records["tasks"]["63"]
        self.assertNotIn("start", task)
        for start in (None, self.old["base"], self.old["head"], self.proof["tip"]):
            with self.subTest(start=start), patch.dict(task, start=start):
                self.ledger.write_text(json.dumps(records))
                before = self.saved_json()
                with self.assertRaises(ValueError):
                    self.repair_step("settle", **args)
                self.assertEqual(before, self.saved_json())

    def bind_ordinary_repair(self):
        # A real Git graph, with an order-only successor still waiting for acceptance.
        self.nodes[60]["children"] = [61, 63]
        self.nodes[63]["blocked_by"] = [61]
        self.snapshot["issues"].remove(self.nodes[62])
        del self.tasks["62"]
        base = self.init_git()
        self.start()
        self.dispatch(61)
        head = self.commit("work", base, "original")
        self.git("switch", "main")
        tip = self.git("commit-tree", "work^{tree}", "-p", head, "-m", "prior integration")
        self.git("branch", "stage", tip)
        self.records["tests"] = passed(tip)
        self.finish(61, status="succeeded", branch="work", worktree="wt", head=head, tests=passed(head),
                    integrated=tip, acceptance="pending")
        self.snapshot["git"] = board.git_evidence(self.records, base)
        self.assertEqual(self.step("pr"), "reserved")
        pr = dict(number=90, body="Refs #60", state="open", base=dict(ref="main", sha=base),
                  head=dict(ref="stage", sha=tip, repo=dict(full_name=coordinator.REPO)))
        self.github.side_effect = lambda *args: [pr] if len(args) == 2 else pr
        old = self.tasks["61"]
        key = coordinator.coordinate(self.snapshot, self.records, self.directory, "repair", 61,
                                     key=old["key"], evidence="finding")["key"]
        link = dict(run_id="run_1", task_id="task_c", id="ctx_c", follow_up_of_dispatch_id=old["dispatch"])
        origin = dict(link, task_id=old["task"], id=old["dispatch"], follow_up_of_dispatch_id=None)
        proof = dict(target=old["dispatch"], key=key, reason="finding", reserved=4, sent=5,
                     creator="owner-chat", pr=90, head=head, integrated=tip, tip=tip, task="task_c",
                     dispatch="ctx_c", run="run_1", worker="author", evidence="send-c")
        response = dict(taskId="task_c", dispatchId="ctx_c", followUpOf=old["dispatch"])
        bound = coordinator.coordinate(self.snapshot, self.records, self.directory, "bind", 61,
                                       key=key, response=response, link=link, proof=proof,
                                       origin=completion(origin, 1, "succeeded", "worker_done"))
        self.assertEqual(bound["next"], "bound")
        return head, tip, dict(key=key, outcome="exited", evidence="done-c",
                               completion=completion(link, 6, "succeeded", "done-c"))

    def deliver_ordinary_repair(self, prior, head):
        tip = self.git("commit-tree", head + "^{tree}", "-p", prior, "-p", head, "-m", "merge")
        self.git("branch", "-f", "work", head)
        self.git("branch", "-f", "stage", tip)
        self.tasks["61"].update(status="succeeded", head=head, tests=passed(head), integrated=tip,
                                acceptance="not_required")
        self.records["tests"] = passed(tip)
        self.snapshot["git"] = board.git_evidence(self.records, self.snapshot["main"])
        return board.plan(self.snapshot, self.records)

    def test_ordinary_repair_ancestry_required_before_settlement_and_dispatch(self):
        original, prior, args = self.bind_ordinary_repair()
        base = self.snapshot["main"]
        tree = self.git("rev-parse", "work^{tree}")
        orphan = self.git("commit-tree", tree, "-m", "other root")
        sibling = self.git("commit-tree", tree, "-p", base, "-m", "sibling")
        child = self.git("commit-tree", tree, "-p", original, "-m", "repair")

        def settle():
            return coordinator.coordinate(None, self.records, self.directory, "settle", 61, **args)["next"]

        before = self.saved_json()
        # A merge containing both histories must not substitute for a worker fast-forward.
        for head in (orphan, sibling, original):
            plan = self.deliver_ordinary_repair(prior, head)
            with self.subTest(preview=head):
                self.assertNotIn(61, plan["done"])
                self.assertNotIn(63, plan["ready"])
            for _ in range(2):
                with self.assertRaises(ValueError):
                    settle()
                with self.assertRaises(ValueError):
                    self.step("dispatch", 63)
                self.assertEqual(before, self.saved_json())
        # Neither the ledger nor the bound copy can replace the audited delivery with main.
        self.deliver_ordinary_repair(prior, sibling)
        leaf = self.directory / "faber-60-leaf-61.json"
        bound = board.load(leaf)
        bound["active"]["repair_from"] = base
        leaf.write_text(json.dumps(bound))
        with patch.dict(self.tasks["61"], repair_from=base), self.assertRaises(ValueError):
            settle()
        leaf.write_bytes(before[leaf.name])
        self.assertIn(63, self.deliver_ordinary_repair(prior, child)["ready"])
        with patch.dict(self.records, tests=passed(prior)), self.assertRaises(ValueError):
            settle()
        self.git("branch", "-f", "work", sibling)
        with self.assertRaises(ValueError):
            settle()
        self.assertEqual(before, self.saved_json())
        self.git("branch", "-f", "work", child)
        self.assertEqual(settle(), "settled")
        self.assertEqual(self.step("dispatch", 63), "reserved")
        self.assertEqual(self.step("dispatch", 63), "reconcile")

    def check_invalid_repair_history(self, **fields):
        original, prior, args = self.bind_ordinary_repair()
        child = self.git("commit-tree", "work^{tree}", "-p", original, "-m", "repair")
        self.assertIn(63, self.deliver_ordinary_repair(prior, child)["ready"])

        # Only the prior regression changes after binding. Both new test runs are valid.
        leaf = self.directory / "faber-60-leaf-61.json"
        bound = board.load(leaf)
        self.assertEqual(bound["previous_tests"], passed(prior))
        bound["previous_tests"] = dict(sha=prior, **fields)
        leaf.write_text(json.dumps(bound))
        before = self.saved_json()
        for _ in range(2):
            with self.assertRaises(ValueError):
                coordinator.coordinate(None, self.records, self.directory, "settle", 61, **args)
            pending = board.pending_claims(self.directory, 60)
            self.assertNotIn(63, board.plan(self.snapshot, self.records, pending=pending)["ready"])
            with self.assertRaises(ValueError):
                self.step("dispatch", 63)
            self.assertEqual(before, self.saved_json())

    def test_repair_history_failed_result(self):
        self.check_invalid_repair_history(result="failed", run="test-run")

    def test_repair_history_missing_result(self):
        self.check_invalid_repair_history(run="test-run")

    def test_repair_history_missing_run(self):
        self.check_invalid_repair_history(result="passed")

    def test_repair_history_blank_run(self):
        self.check_invalid_repair_history(result="passed", run=" \t ")

    def test_repair_history_rechecked_before_another_attempt(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        path = self.directory / self.fail_fix()["receipt"]
        audit = board.load(path)
        del audit["previous_tests"]["run"]
        path.write_text(json.dumps(audit))
        before = self.saved_json()
        with self.assertRaises(ValueError):
            self.repair_step("repair", key=self.key, evidence="confirmed-again")
        self.assertEqual(before, self.saved_json())

    def test_ordinary_repair_ancestry_cannot_reuse_an_integrated_commit(self):
        original, prior, args = self.bind_ordinary_repair()
        tree = self.git("rev-parse", "work^{tree}")
        child = self.git("commit-tree", tree, "-p", original, "-m", "new work")
        tip = self.git("commit-tree", tree, "-p", prior, "-p", child, "-m", "new integration")
        before = self.saved_json()
        # Each pair passes a naive strict ancestor check from the original work commit.
        for head, stage in ((prior, tip), (child, child)):
            self.git("branch", "-f", "work", head)
            self.git("branch", "-f", "stage", stage)
            self.records["tests"] = passed(stage)
            self.tasks["61"].update(status="succeeded", head=head, tests=passed(head), integrated=stage)
            with self.subTest(head=head), self.assertRaises(ValueError):
                coordinator.coordinate(None, self.records, self.directory, "settle", 61, **args)
            self.assertEqual(before, self.saved_json())

    def test_publication_repair_legacy_reservation_keeps_real_parent(self):
        self.publication()
        self.reserve_fix()
        self.legacy_leaf()
        result = self.repair_step("bind", key=self.key, response=self.send, link=self.link,
                                  lineage=self.lineage, proof=self.proof)
        self.assertEqual(result["next"], "bound")
        leaf = board.load(self.leaf)
        self.assertEqual(leaf["link"], self.link)
        self.assertEqual(leaf["previous"], self.old)
        self.assertEqual(leaf["lineage"], self.lineage)

    def legacy_leaf(self):
        receipt = board.load(self.leaf)
        for name in ("lineage", "pr", "protocol", "verified_source", "integration_branch"):
            receipt.pop(name, None)
        self.leaf.write_text(json.dumps(receipt))

    def test_publication_repair_preflight_before_send(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        self.assertEqual(board.load(self.leaf)["lineage"], self.lineage)
        self.assertEqual(self.repair_step("repair", key=self.old["key"], evidence="duplicate",
                                          lineage=self.lineage)["next"], "reconcile")
        self.assertEqual(self.repair_step("bind", key=self.key, response=self.send, link=self.link,
                                          proof=self.proof)["next"], "bound")
        self.assertEqual(self.fail_fix()["next"], "reconcile")
        self.assertEqual(board.load(self.ledger)["tasks"]["63"]["status"], "active")

    def test_publication_repair_ambiguous_or_stale_audit_and_duplicate_task(self):
        self.publication()
        path = next(p for p in self.directory.glob("*-audit-*.json") if board.load(p)["issue"] == 63)
        original = board.load(path)
        duplicate = self.directory / "faber-60-audit-copy.json"
        duplicate.write_bytes(path.read_bytes())
        with self.assertRaises(ValueError):
            self.reserve_fix(lineage=self.lineage)
        duplicate.unlink()
        for change in (dict(attempt=2), dict(head="a" * 40), dict(integrated="e" * 40), dict(worktree="other")):
            path.write_text(json.dumps(dict(original, record=dict(original["record"], **change))))
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.reserve_fix(lineage=self.lineage)
        path.write_text(json.dumps(original))
        other = self.tasks["61"]["task"]
        publication = self.lineage["publication"]
        publication["link"]["task_id"] = publication["exit"]["task"] = other
        self.lineage["send"]["taskId"] = self.lineage["git"]["link"]["task_id"] = other
        with self.assertRaisesRegex(ValueError, "已经用于"):
            self.reserve_fix(lineage=self.lineage)
        self.assertFalse(self.leaf.exists())

    def fail_fix(self):
        return self.repair_step("fail-repair", key=self.key, response=self.send, link=self.link,
                                lineage=self.lineage, proof=self.proof, failure=self.failure)

    def test_publication_repair_failed_exit_once_then_explicit_final_attempt(self):
        self.publication()
        self.reserve_fix()
        self.legacy_leaf()
        original = board.load(self.leaf)
        result = self.fail_fix()
        self.assertEqual(result["next"], "failed")
        self.assertFalse(self.leaf.exists())
        audit = board.load(self.directory / result["receipt"])
        self.assertEqual({k: audit[k] for k in original}, original)
        self.assertEqual(audit["failure"], self.failure)
        self.assertEqual(audit["response"], self.send)
        self.assertEqual(audit["link"], self.link)
        self.assertEqual(audit["lineage"], self.lineage)
        self.assertEqual(audit["outcome"], "exited")
        saved = self.ledger.read_bytes()
        self.assertEqual(self.fail_fix()["next"], "reconcile")
        self.assertEqual(self.ledger.read_bytes(), saved)
        self.assertEqual(len(list(self.directory.glob("*-audit-*.json"))), 4)
        records = board.load(self.ledger)
        self.assertNotIn("review", records)
        for n in ("61", "62"):
            self.assertEqual(records["tasks"][n], self.tasks[n])
        failed = records["tasks"]["63"]
        self.assertEqual(failed, audit["record"])
        self.assertEqual((failed["status"], failed["repairs"], failed["attempt"], failed["failures"]),
                         ("failed", 1, 2, 1))
        self.assertNotIn("acceptance", failed)
        self.assertNotIn("tests", failed)
        self.assertEqual(board.plan(self.snapshot, records)["blocked"], [60, 63])
        self.assertEqual(self.repair_step("pr")["next"], "reconcile")
        with self.assertRaises(ValueError):
            self.repair_step("dispatch")
        second = self.repair_step("repair", key=self.key, evidence="confirmed-again")
        self.assertEqual((second["next"], second["target"], second["attempt"]), ("reserved", "ctx_fix", 3))
        with self.assertRaises(ValueError):
            self.fail_fix()
        for task, dispatch in (("task_pr", "ctx_other"), ("task_other", "ctx_pr")):
            with self.assertRaises(ValueError):
                self.repair_step("bind", key=second["key"],
                                 response=dict(taskId=task, dispatchId=dispatch, followUpOf="ctx_fix"),
                                 link=dict(self.link, task_id=task, id=dispatch, follow_up_of_dispatch_id="ctx_fix"))
        proof = dict(self.proof, target="ctx_fix", key=second["key"], reason="confirmed-again",
                     reserved=12, sent=13, task="task_last", dispatch="ctx_last", evidence="send-d")
        self.assertEqual(self.repair_step("bind", key=second["key"], proof=proof,
                         response=dict(taskId="task_last", dispatchId="ctx_last", followUpOf="ctx_fix"),
                         link=dict(self.link, task_id="task_last", id="ctx_last",
                                   follow_up_of_dispatch_id="ctx_fix"))["next"], "bound")
        records = board.load(self.ledger)
        self.assertEqual(records["tasks"]["63"]["repair_from"], self.old["head"])
        records["tasks"]["63"].update(status="failed", failures=2)
        self.ledger.write_text(json.dumps(records))
        self.repair_step("settle", key=second["key"], evidence="exit-last", outcome="exited",
                         completion=completion(board.load(self.leaf)["link"], 14, "failed", "exit-last"))
        with self.assertRaises(ValueError):
            self.repair_step("repair", key=second["key"], evidence="third")

    def test_publication_repair_conflicting_publication_cannot_reserve(self):
        self.publication()
        origin, step = self.lineage["origin"], self.lineage["publication"]
        for target, changes in (
            (self.lineage, dict(extra=step)), (self.lineage["instruction"], dict(kind="edit")),
            (self.lineage["instruction"], dict(sent=2)), (self.delivery, dict(pr=91)),
            (self.delivery, dict(key="other")), (self.delivery, dict(integrated="a" * 40)),
            (origin["link"], dict(id="ctx_other")), (origin["link"], dict(run_id="run_other")),
            (origin, dict(evidence="other")), (origin, dict(outcome="failed")),
            (step["link"], dict(follow_up_of_dispatch_id="ctx_pr")), (step["link"], dict(id="ctx_other")),
            (step["exit"], dict(state="unknown")), (step["exit"], dict(task="task_other")),
            (step, dict(creator="other")), (step, dict(worker="other")), (step, dict(outcome="failed")),
            (self.lineage["send"], dict(runId="run_other")), (self.lineage["send"], dict(ok=False)),
            (self.lineage["git"], dict(changes=["edit", "restore"])),
            (self.lineage["git"]["before"], dict(status=["modified"])),
            (self.lineage["git"]["after"], dict(tree="c" * 40)),
            (self.pr["head"], dict(sha="c" * 40)), (self.pr, dict(state="closed")),
        ):
            with self.subTest(changes=changes), patch.dict(target, changes), self.assertRaises(ValueError):
                self.reserve_fix(lineage=self.lineage)
            self.assertFalse(self.leaf.exists())
        self.github.side_effect = None
        self.github.return_value = [self.pr, self.pr]
        with self.assertRaises(ValueError):
            self.reserve_fix(lineage=self.lineage)
        self.assertIn("review", board.load(self.ledger))

    def test_publication_repair_missing_conflicting_or_unknown_keeps_slot(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        leaf, ledger = self.leaf.read_bytes(), self.ledger.read_bytes()
        step = self.failure["completion"]
        for target, changes in (
            (self.nodes[60], dict(labels=[board.PAUSED, board.RUNNING])), (self.nodes[60], dict(grant=3)),
            (self.snapshot, dict(authorization={})), (self.snapshot, dict(main="d" * 40)),
            (self.proof, dict(key=self.old["key"])), (self.proof, dict(target="ctx_pr")),
            (self.proof, dict(pr=91)), (self.proof, dict(integrated="a" * 40)),
            (self.proof, dict(reserved=7)), (self.proof, dict(evidence="create-only")),
            (self.proof, dict(sent=6)), (self.proof, dict(worker="other")),
            (self.link, dict(run_id="run_other")), (self.link, dict(follow_up_of_dispatch_id=self.old["dispatch"])),
            (self.send, dict(ok=False)), (self.send, dict(outcome_unknown=True)), (self.send, dict(taskId="task_pr")),
            (step, dict(outcome="outcome_unknown")), (step, dict(outcome="succeeded")), (step, dict(started=5)),
            (step["exit"], dict(state="lost")), (step["exit"], dict(observed=9)),
            (step["exit"], dict(dispatch="ctx_pr")), (step["exit"], dict(evidence="")),
            (self.failure["git"], dict(changes=["edit"])), (self.failure["git"], dict(evidence="trace-ctx_pr")),
            (self.failure["git"]["after"], dict(head="c" * 40)), (self.lineage["delivery"], dict(pr=91)),
        ):
            with self.subTest(changes=changes), patch.dict(target, changes), self.assertRaises(ValueError):
                self.fail_fix()
            self.assertEqual(self.leaf.read_bytes(), leaf)
            self.assertEqual(self.ledger.read_bytes(), ledger)
        for name in ("response", "link", "failure", "proof"):
            args = dict(response=self.send, link=self.link, proof=self.proof, failure=self.failure)
            del args[name]
            try:
                self.assertEqual(self.repair_step("fail-repair", key=self.key, **args)["next"], "reconcile")
            except ValueError:
                pass
            self.assertTrue(self.leaf.exists())
        with self.assertRaises(ValueError):
            self.repair_step("settle", key=self.key, outcome="not_started", evidence="invalid")
        with self.assertRaises(ValueError):
            self.repair_step("bind", key=self.key, response=dict(self.send, followUpOf=self.old["dispatch"]),
                             link=dict(self.link, follow_up_of_dispatch_id=self.old["dispatch"]))
        self.assertEqual(self.repair_step("repair", key=self.old["key"], evidence="again")["next"], "reconcile")
        self.assertEqual(self.repair_step("pr")["next"], "reconcile")

    def test_publication_repair_racing_failure_is_archived_once(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        with ThreadPoolExecutor(max_workers=4) as executor:
            results = list(executor.map(lambda _: self.fail_fix()["next"], range(4)))
        self.assertCountEqual(results, ["failed", "reconcile", "reconcile", "reconcile"])
        self.assertFalse(self.leaf.exists())
        self.assertEqual(len(list(self.directory.glob("*-audit-*.json"))), 4)

    def test_publication_repair_preserves_unbound_reservation_if_archive_interrupted(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        leaf, ledger = self.leaf.read_bytes(), self.ledger.read_bytes()
        with patch.object(coordinator, "replace_json", side_effect=OSError), self.assertRaises(OSError):
            self.fail_fix()
        for action in ("bind", "fail-repair"):
            with self.assertRaises(ValueError):
                self.repair_step(action, key=self.key, response=self.send, link=self.link, proof=self.proof,
                                 failure=self.failure if action == "fail-repair" else None)
        self.assertEqual(self.leaf.read_bytes(), leaf)
        self.assertEqual(self.ledger.read_bytes(), ledger)
        self.assertEqual(len(list(self.directory.glob("*-audit-*.json"))), 4)
        self.assertEqual(self.repair_step("pr")["next"], "reconcile")

    def test_publication_repair_rechecks_original_key_and_baseline(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        receipt = board.load(self.leaf)
        for change in (dict(key=self.old["key"]), dict(attempt=3), dict(repairs=True), dict(scopes=["61"]),
                       dict(grant=1), dict(run="run_other"), dict(start="d" * 40), dict(base="d" * 40)):
            self.leaf.write_text(json.dumps(dict(receipt, **change)))
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.fail_fix()
        self.leaf.write_text(json.dumps(receipt))
        main, tip = "c" * 40, "d" * 40
        self.snapshot["main"] = self.pr["base"]["sha"] = main
        self.snapshot["git"]["heads"]["stage"] = self.pr["head"]["sha"] = tip
        for row in self.snapshot["git"]["integrated"]:
            row[0], row[3] = main, tip
        records = board.load(self.ledger)
        records["tests"] = passed(tip)
        self.ledger.write_text(json.dumps(records))
        with self.assertRaises(ValueError):
            self.fail_fix()
        for task in records["tasks"].values():
            task["revalidations"] = {main: dict(passed(tip), key=task["key"], head=task["head"],
                                               integrated=task["integrated"])}
        proof = records["tasks"]["63"]["revalidations"][main]
        with patch.dict(proof, integrated=tip), self.assertRaises(ValueError):
            self.ledger.write_text(json.dumps(records))
            self.fail_fix()
        self.ledger.write_text(json.dumps(records))
        with self.assertRaises(ValueError):
            self.repair_step("bind", key=self.key, response=self.send, link=self.link, proof=self.proof)
        result = self.fail_fix()
        audit = board.load(self.directory / result["receipt"])
        self.assertEqual(audit["previous"], self.old)
        self.assertEqual(audit["base"], "a" * 40)
        self.assertEqual(audit["delivery"]["revalidations"][main], proof)
        second = self.repair_step("repair", key=self.key, evidence="current-review")
        self.assertEqual(second["attempt"], 3)
        self.assertEqual(board.load(self.leaf)["base"], main)
        self.assertNotEqual(second["key"].rsplit("/", 1)[0], self.key.rsplit("/", 1)[0])

    def test_publication_repair_direct_failure_requires_original_exit(self):
        self.publication()
        self.reserve_fix()
        self.link["follow_up_of_dispatch_id"] = self.send["followUpOf"] = self.old["dispatch"]
        self.failure["completion"]["link"] = self.failure["git"]["link"] = self.link
        args = dict(key=self.key, response=self.send, link=self.link, proof=self.proof, failure=self.failure)
        with self.assertRaises(ValueError):
            self.repair_step("fail-repair", **args)
        self.failure["origin"] = self.lineage["origin"]
        self.assertEqual(self.repair_step("fail-repair", **args)["next"], "failed")

    def test_publication_repair_cli_failure_and_duplicate_projection(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        session = self.records["session"]
        (self.directory / "coordinator.json").write_text(json.dumps(dict(session=session)))
        self.enterContext(patch.object(board, "read_snapshot", return_value=self.snapshot))
        args = ["fail-repair", "--session", session, "--records", str(self.ledger), "--issue", "63", "--key", self.key]
        for name, data in (("link", self.link), ("failure", self.failure), ("proof", self.proof), ("receipt", self.send)):
            path = self.directory / (name + ".json")
            path.write_text(json.dumps(data))
            args.extend(["--" + name, str(path)])
        path.write_text('{"ok":false,"ok":true}')
        with redirect_stderr(io.StringIO()):
            self.assertEqual(coordinator.main(args), 2)
        self.assertTrue(self.leaf.exists())
        path.write_text(json.dumps(dict(ok=True, result=self.send)))
        for expected in ("failed", "reconcile"):
            with redirect_stdout(io.StringIO()) as output:
                self.assertEqual(coordinator.main(args), 0)
            self.assertEqual(json.loads(output.getvalue())["next"], expected)

    def last_fix(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        self.fail_fix()
        second = self.repair_step("repair", key=self.key, evidence="final")
        link = dict(self.link, task_id="task_d", id="ctx_d", follow_up_of_dispatch_id="ctx_fix")
        proof = dict(self.proof, key=second["key"], target="ctx_fix", reason="final", task="task_d",
                     dispatch="ctx_d", evidence="send-d", reserved=12, sent=13)
        return dict(key=second["key"], response=dict(taskId="task_d", dispatchId="ctx_d", followUpOf="ctx_fix"),
                    link=link, proof=proof)

    def saved_json(self):
        return {p.name: p.read_bytes() for p in self.directory.glob("*.json")}

    def failed_binding(self, args):
        self.assertEqual(self.repair_step("bind", **args)["next"], "bound")
        records = board.load(self.ledger)
        task = records["tasks"]["63"]
        task.update(status="failed", failures=task["failures"] + 1)
        self.ledger.write_text(json.dumps(records))
        done = completion(args["link"], 14, "failed", "done-final")
        return dict(key=args["key"], evidence=done["evidence"], outcome="exited", completion=done)

    def test_final_repair_send_cannot_recycle_prior_observations(self):
        args = self.last_fix()
        before = self.saved_json()
        for ref in ("send-c", "trace-ctx_fix", "create-only", "trace-ctx_pr", "done-b", "exit-ctx_pr"):
            with self.subTest(ref=ref), self.assertRaises(ValueError):
                self.repair_step("bind", **dict(args, proof=dict(args["proof"], evidence=ref)))
            self.assertEqual(before, self.saved_json())

    def test_final_repair_unbound_failure_cannot_reuse_old_trace(self):
        args = self.last_fix()
        trace = dict(self.failure["git"], link=args["link"])
        done = completion(args["link"], 14, "failed", "done-final")
        failure = dict(completion=done, origin=self.failure["completion"], git=trace)
        before = self.saved_json()
        fresh = dict(failure, git=dict(trace, evidence="trace-d"))
        with self.assertRaises(ValueError):
            self.repair_step("fail-repair", **dict(args, proof=dict(args["proof"], evidence="send-c")), failure=fresh)
        self.assertEqual(before, self.saved_json())
        for ref in ("trace-ctx_fix", "send-c", "exit-ctx_63_0", "trace-ctx_pr"):
            with self.subTest(ref=ref), self.assertRaises(ValueError):
                self.repair_step("fail-repair", **args, failure=dict(failure, git=dict(trace, evidence=ref)))
            self.assertEqual(before, self.saved_json())
        self.assertEqual(self.repair_step("fail-repair", **args, failure=fresh)["next"], "failed")

    def test_final_repair_bound_exit_cannot_reuse_prior_exit_or_send(self):
        args = self.failed_binding(self.last_fix())
        before = self.saved_json()
        done = args["completion"]
        for ref in ("exit-ctx_fix", "send-c", "trace-ctx_fix", "done-b", "create-only", "worker_done"):
            with self.subTest(ref=ref), self.assertRaises(ValueError):
                forged = dict(done, exit=dict(done["exit"], evidence=ref))
                self.repair_step("settle", **dict(args, completion=forged))
            self.assertEqual(before, self.saved_json())
        self.assertEqual(self.repair_step("settle", **args)["next"], "settled")

    def test_final_repair_mixed_upgrade_requires_completion(self):
        self.publication()
        self.reserve_fix()
        self.legacy_leaf()
        args = self.failed_binding(dict(key=self.key, response=self.send, link=self.link,
                                        proof=self.proof, lineage=self.lineage))
        before = self.saved_json()
        done = args["completion"]
        for invalid in (None, dict(done, outcome="outcome_unknown"), dict(done, worker="other"),
                        dict(done, exit=dict(done["exit"], state="released"))):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                self.repair_step("settle", **dict(args, completion=invalid))
            self.assertEqual(before, self.saved_json())
        self.assertEqual(self.repair_step("settle", **args)["next"], "settled")

    def test_final_repair_archive_interruption_never_writes_twice(self):
        args = self.failed_binding(self.last_fix())
        with patch.object(Path, "unlink", side_effect=OSError), self.assertRaises(OSError):
            self.repair_step("settle", **args)
        before = self.saved_json()
        self.assertTrue(self.leaf.exists())
        self.assertEqual(self.repair_step("settle", **args)["next"], "reconcile")
        self.assertEqual(before, self.saved_json())
        archive = next(p for p in self.directory.glob("*-audit-*.json") if board.load(p)["key"] == args["key"])
        archive.rename(self.directory / ("faber-60-audit-" + "1" * 32 + ".json"))
        before = self.saved_json()
        self.assertEqual(self.repair_step("settle", **args)["next"], "reconcile")
        self.assertEqual(before, self.saved_json())

    def test_final_repair_concurrent_settlement_is_unique(self):
        args = self.failed_binding(self.last_fix())

        def settle(_):
            return self.repair_step("settle", **args)["next"]

        with ThreadPoolExecutor(max_workers=4) as executor:
            self.assertCountEqual(executor.map(settle, range(4)), ["settled"] + ["reconcile"] * 3)
        self.assertFalse(self.leaf.exists())
        audits = [board.load(p) for p in self.directory.glob("*-audit-*.json")]
        self.assertEqual(sum(a["key"] == args["key"] for a in audits), 1)
        self.assertEqual(board.load(self.ledger)["tasks"]["63"]["failures"], 2)

    def test_final_repair_cannot_lose_earlier_trace_after_bind(self):
        args = self.failed_binding(self.last_fix())
        prior = next(p for p in self.directory.glob("*-audit-*.json") if board.load(p).get("failure"))
        old = board.load(prior)
        for invalid in (dict(old, failure=None), dict(old, evidence="other-result"),
                        dict(old, lineage=dict(old["lineage"], publication=dict(self.lineage["publication"], worker="x"))),
                        dict(old, proof=dict(old["proof"], evidence="done-final"))):
            prior.write_text(json.dumps(invalid))
            before = self.saved_json()
            with self.assertRaises(ValueError):
                self.repair_step("settle", **args)
            self.assertEqual(before, self.saved_json())

    def test_final_repair_upgrade_direct_preserves_requirement_across_reload(self):
        self.publication()
        self.reserve_fix()
        self.legacy_leaf()
        self.link["follow_up_of_dispatch_id"] = self.send["followUpOf"] = self.old["dispatch"]
        args = self.failed_binding(dict(key=self.key, response=self.send, link=self.link,
                                        proof=self.proof, origin=self.lineage["origin"]))
        bound = board.load(self.leaf)
        self.assertIs(bound["requires_completion"], True)
        for marker in (True, None):
            if marker is None:
                bound.pop("requires_completion")
            self.leaf.write_text(json.dumps(bound))
            before = self.saved_json()
            with self.assertRaises(ValueError):
                self.repair_step("settle", **dict(args, completion=None))
            self.assertEqual(before, self.saved_json())
        self.assertEqual(self.repair_step("settle", **args)["next"], "settled")

    def test_final_repair_direct_requires_open_pr_before_reservation(self):
        self.publication()
        records = board.load(self.ledger)
        records.pop("review")
        self.ledger.write_text(json.dumps(records))
        self.github.side_effect = None
        self.github.return_value = []
        before = self.saved_json()
        with self.assertRaises(ValueError):
            self.reserve_fix()
        self.assertEqual(before, self.saved_json())

    def test_final_repair_late_success_direct(self):
        self.late_success(False)

    def test_final_repair_late_success_with_publication(self):
        self.late_success(True)

    def test_late_bind_checks_start_on_direct_repair(self):
        self.single_leaf_repair(observed=13)
        self.check_late_timing()

    def test_late_bind_checks_start_after_publication(self):
        self.single_leaf_repair(publication=True, observed=13)
        self.check_late_timing()

    def check_late_timing(self):
        leaf = board.load(self.directory / "faber-60-leaf-60.json")
        head = leaf["advance"]["head"]
        self.git("branch", "-f", "stage", head)
        self.records["tests"] = passed(head)
        self.tasks["60"].update(status="succeeded", head=head, tests=passed(head), integrated=head,
                                acceptance="not_required")
        self.snapshot["git"] = board.git_evidence(self.records, self.snapshot["main"])

        def settle(done):
            return coordinator.coordinate(None, self.records, self.directory, "settle", 60, key=leaf["key"],
                                          outcome="exited", completion=done, evidence=done["evidence"])

        observed = leaf["advance"]["observed"]
        late = completion(leaf["link"], observed + 28_000, "succeeded", "done-c")
        before = self.saved_json()
        for started in (late["started"], observed):
            with self.assertRaisesRegex(ValueError, "快进观测"):
                settle(dict(late, started=started))
            self.assertEqual(before, self.saved_json())
            pending = board.pending_claims(self.directory, 60)
            self.assertEqual(pending, [leaf])
            self.assertNotIn(60, board.plan(self.snapshot, self.records, pending=pending)["done"])

        # An independent observer can read the work branch after the worker has exited.
        valid = completion(leaf["link"], 10, "succeeded", "done-c")
        self.assertLess(valid["exit"]["observed"], observed)
        result = settle(valid)
        self.assertEqual(result["next"], "settled")
        audit = board.load(self.directory / result["receipt"])
        coordinator.check_history(self.directory, self.records, 60, audit)
        for timestamp in (valid["started"] - 1, valid["started"], float(observed), None):
            with self.subTest(timestamp=timestamp), self.assertRaisesRegex(ValueError, "快进观测"):
                coordinator.check_history(self.directory, self.records, 60,
                                          dict(audit, advance=dict(audit["advance"], observed=timestamp)))

    def late_success(self, publication):
        self.single_leaf_repair(publication=publication, observed=11)
        leaf = board.load(self.directory / "faber-60-leaf-60.json")
        task = self.tasks["60"]
        original, observed = leaf["previous"]["head"], leaf["advance"]["head"]
        done = completion(leaf["link"], 10, "succeeded", "done-c")
        args = dict(key=leaf["key"], evidence="done-c", outcome="exited", completion=done)

        def settle():
            return coordinator.coordinate(None, self.records, self.directory, "settle", 60, **args)

        def deliver(head):
            self.git("branch", "-f", "work", head)
            self.git("branch", "-f", "stage", head)
            self.records["tests"] = passed(head)
            task.update(status="succeeded", head=head, tests=passed(head), integrated=head, acceptance="not_required")

        sibling = self.commit("sibling", original, "not the observed repair")
        final = self.commit("final", observed, "completed repair")
        before = self.saved_json()
        for rejected in (original, sibling):
            deliver(rejected)
            with self.assertRaises(ValueError):
                settle()
            self.assertEqual(before, self.saved_json())
            self.snapshot["git"] = board.git_evidence(self.records, self.snapshot["main"])
            self.assertNotIn(60, board.plan(self.snapshot, self.records)["done"])
        deliver(final if publication else observed)
        path = self.directory / "faber-60-leaf-60.json"
        saved = path.read_bytes()
        path.write_text(json.dumps(dict(leaf, advance=None)))
        missing = self.saved_json()
        with self.assertRaises(ValueError):
            settle()
        self.assertEqual(missing, self.saved_json())
        path.write_bytes(saved)
        for change in (dict(tests=passed(original)), dict(integrated=original), dict(head=sibling)):
            with patch.dict(task, change), self.assertRaises(ValueError):
                settle()
            self.assertEqual(before, self.saved_json())
        with patch.dict(self.records, tests=passed(original)), self.assertRaises(ValueError):
            settle()
        self.assertEqual(settle()["next"], "settled")
        self.snapshot["git"] = board.git_evidence(self.records, self.snapshot["main"])
        self.assertIn(60, board.plan(self.snapshot, self.records)["done"])

    def test_recheck_repair_archived_worker_and_order_before_binding(self):
        args = self.last_fix()
        before = self.leaf.read_bytes()
        for change in (dict(worker="other"), dict(reserved=10), dict(creator="other")):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.repair_step("bind", **dict(args, proof=dict(args["proof"], **change)))
            self.assertEqual(self.leaf.read_bytes(), before)
        with self.assertRaises(ValueError):
            self.repair_step("bind", **dict(args, proof=None))
        self.assertEqual(self.repair_step("bind", **args)["next"], "bound")

    def test_recheck_repair_rejects_rewritten_prior_exit(self):
        args = self.last_fix()
        exit_record = dict(task="task_d", dispatch="ctx_d", run="run_1", state="exited", observed=16, evidence="exit-d")
        completion = dict(self.failure["completion"], link=args["link"], started=14, finished=15,
                          evidence="done-d", exit=exit_record)
        failure = dict(origin=self.failure["completion"], completion=completion,
                       git=dict(self.failure["git"], link=args["link"], evidence="trace-d"))
        before = self.leaf.read_bytes()
        for changes in (dict(worker="other"), dict(finished=11),
                        dict(exit=dict(self.failure["completion"]["exit"], observed=10))):
            worker = changes.get("worker", "author")
            forged = dict(failure, origin=dict(failure["origin"], **changes), completion=dict(completion, worker=worker))
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                self.repair_step("fail-repair", **dict(args, proof=dict(args["proof"], worker=worker)), failure=forged)
            self.assertEqual(self.leaf.read_bytes(), before)
        self.assertEqual(self.repair_step("fail-repair", **args, failure=failure)["next"], "failed")
        with self.assertRaises(ValueError):
            self.repair_step("repair", key=args["key"], evidence="third")

    def test_recheck_repair_direct_mode_cannot_change_after_reservation(self):
        self.publication()
        self.reserve_fix()
        with self.assertRaises(ValueError):
            self.fail_fix()
        self.assertTrue(self.leaf.exists())

    def test_recheck_repair_send_envelope_requires_explicit_success(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        self.send = dict(result=self.send)
        with self.assertRaises(ValueError):
            self.fail_fix()
        self.assertTrue(self.leaf.exists())

    def test_recheck_repair_foreign_root_conflict(self):
        self.publication()
        other = self.directory / "faber-70-leaf-71.json"
        other.write_text(json.dumps(dict(issue=71, scopes=["63"], run="run_1", task="task_fix", dispatch="ctx_fix")))
        with self.assertRaises(ValueError):
            self.reserve_fix(lineage=self.lineage)
        other.write_text(json.dumps(dict(issue=71, scopes=["71"], run="run_1", task="task_fix", dispatch="ctx_fix")))
        self.reserve_fix(lineage=self.lineage)
        with self.assertRaises(ValueError):
            self.fail_fix()
        self.assertTrue(self.leaf.exists())

    def test_recheck_repair_late_bind_preserves_verified_delivery(self):
        self.bind_after_advance()
        self.assertEqual(board.load(self.leaf)["previous"], self.old)

    def test_late_bind_checks_start_on_failed_code_repair(self):
        self.tasks["63"].update(dependency_mode="code", start="f" * 40)
        self.bind_after_advance()
        records = board.load(self.ledger)
        self.assertEqual(records["tasks"]["63"]["start"], self.proof["tip"])
        records["tasks"]["63"].update(status="failed", failures=1)
        self.ledger.write_text(json.dumps(records))
        before = self.saved_json()
        with self.assertRaisesRegex(ValueError, "快进观测"):
            self.repair_step("settle", key=self.key, outcome="exited", evidence="done-c",
                             completion=completion(self.link, 13, "failed", "done-c"))
        self.assertEqual(before, self.saved_json())

    def bind_after_advance(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        self.snapshot["git"]["heads"]["63"] = "e" * 40
        advance = dict(link=self.link, worker="author", worktree="workspace-63", branch="63", observed=12, key=self.key,
                       start=self.old["head"], head="e" * 40, evidence="verified-history")
        args = dict(key=self.key, response=self.send, link=self.link, proof=self.proof)
        with self.assertRaises(ValueError):
            self.repair_step("bind", **args)
        with self.assertRaises(ValueError):
            self.repair_step("bind", **args, advance=dict(advance, branch="other"))
        with patch.object(board, "branch_head", return_value="e" * 40), patch.object(
                board, "git", side_effect=lambda *a: subprocess.CompletedProcess(
                a, int(a[-1] in (self.snapshot["main"], "f" * 40)), b"b" * 40)):
            self.assertEqual(self.repair_step("bind", **args, advance=advance)["next"], "bound")
        self.assertEqual(board.load(self.leaf)["advance"], advance)

    def test_reserved_start_direct_rechecks_actual_git_base_after_failed_repair(self):
        self.single_leaf_repair()
        leaf = board.load(self.directory / "faber-60-leaf-60.json")
        self.assertIsNone(leaf["start"])
        self.assertNotIn("start", leaf["previous"])
        self.assertEqual(leaf["verified_source"]["start"], self.git("rev-parse", "main"))
        self.assertNotEqual(leaf["previous_tests"]["sha"], leaf["verified_source"]["start"])
        self.assertEqual(leaf["previous"]["status"], "failed")

    def test_recheck_repair_single_leaf_bound_failure_keeps_delivery(self):
        self.single_leaf_repair()

    def test_recheck_repair_single_leaf_bound_failure_after_publication(self):
        self.single_leaf_repair(publication=True)

    def test_recheck_repair_real_git_late_bind_and_unrelated_history(self):
        self.single_leaf_repair(observed=11)

    def single_leaf_repair(self, publication=False, observed=None):
        self.nodes[60]["children"] = []
        self.snapshot["issues"] = [self.nodes[60]]
        self.tasks = self.records["tasks"] = {"60": self.tasks["61"]}
        self.git("init", "-b", "main")
        self.git("config", "user.name", "Test")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        self.git("config", "core.hooksPath", "unused-hooks")
        self.git("commit", "--allow-empty", "-m", "main")
        base = self.snapshot["main"] = self.git("rev-parse", "HEAD")
        raw_git = board.git
        self.enterContext(patch.object(board, "git", lambda *a: raw_git("-C", str(self.directory), *a)))
        self.start()
        self.dispatch(60)
        self.assertIsNone(board.pending_claims(self.directory, 60)[0]["start"])
        self.tasks["60"]["start"] = self.git("rev-parse", "HEAD")
        tip = self.commit("work", base, "original")
        self.git("branch", "stage", tip)
        self.records["tests"] = passed(tip)
        self.finish(60, status="succeeded", head=tip, tests=passed(tip), worktree="wt",
                    branch="work", integrated=tip, acceptance="not_required")
        self.snapshot["git"] = board.git_evidence(self.records, base)
        self.assertEqual(self.step("pr"), "reserved")
        pr = dict(number=90, body="Refs #60", state="open", base=dict(ref="main", sha=self.snapshot["main"]),
                  head=dict(ref="stage", sha=tip, repo=dict(full_name=coordinator.REPO)))
        self.github.side_effect = lambda *args: [pr] if len(args) == 2 else pr

        def step(action, **kwargs):
            return coordinator.coordinate(self.snapshot, self.records, self.directory, action, 60, **kwargs)

        old = self.tasks["60"]
        link = dict(run_id="run_1", task_id="task_c", id="ctx_c", follow_up_of_dispatch_id=old["dispatch"])
        origin = dict(link, task_id=old["task"], id=old["dispatch"], follow_up_of_dispatch_id=None)
        prior = completion(origin, 1, "succeeded", "worker_done")
        lineage = None
        if publication:
            b = dict(link, id="ctx_b", task_id="task_b")
            state = dict(branch="work", worktree="wt", head=tip, tip=tip, status=[],
                         tree=self.git("rev-parse", "HEAD^{tree}"))
            delivery = dict(root=60, issue=60, key=old["key"], branch="work", worktree="wt", head=tip,
                            integrated=tip, integration_branch="stage", tip=tip, pr=90)
            lineage = dict(delivery=delivery, origin=prior, publication=completion(b, 5, "succeeded", "done-b"),
                           instruction=dict(kind="create_pr", target=old["dispatch"], sent=4,
                                            evidence="create-pr", delivery=delivery),
                           send=dict(taskId="task_b", dispatchId="ctx_b", followUpOf=old["dispatch"]),
                           git=dict(link=b, before=state, after=state, evidence="trace-b", changes=[]))
            link["follow_up_of_dispatch_id"] = "ctx_b"
        result = step("repair", key=old["key"], evidence="review", lineage=lineage)
        proof = dict(target=old["dispatch"], key=result["key"], reason="review", reserved=8, sent=9,
                     creator="owner-chat", pr=90, head=tip, integrated=tip, tip=tip, task="task_c",
                     dispatch="ctx_c", run="run_1", worker="author", evidence="send-c")
        send = dict(taskId="task_c", dispatchId="ctx_c", followUpOf=link["follow_up_of_dispatch_id"])
        args = dict(key=result["key"], response=send, link=link, proof=proof, origin=None if publication else prior)
        if observed is not None:
            self.git("commit", "--allow-empty", "-m", "first repair commit")
            live = self.git("rev-parse", "HEAD")
            advance = dict(link=link, worker="author", worktree="wt", branch="work", key=result["key"],
                           observed=observed, start=tip, head=live, evidence="verified-history")
            self.git("switch", "main")
            self.git("branch", "-f", "work", base)
            self.snapshot["git"] = board.git_evidence(self.records, base)
            with self.assertRaises(ValueError):
                step("bind", **args, advance=dict(advance, head=base))
            self.git("branch", "-f", "work", live)
            self.snapshot["git"] = board.git_evidence(self.records, base)
            self.assertNotIn(60, board.plan(self.snapshot, self.records)["done"])
            with self.assertRaises(ValueError):
                step("bind", **args)
            self.assertEqual(step("bind", **args, advance=advance)["next"], "bound")
            self.assertEqual(step("bind", **args, advance=advance)["next"], "reconcile")
            self.assertEqual(self.snapshot["git"]["heads"]["work"], live)
            self.assertNotIn("tests", self.tasks["60"])
            return
        self.assertEqual(step("bind", **args)["next"], "bound")
        self.tasks["60"].update(status="failed", failures=1)
        step("settle", key=result["key"], evidence="done-c", outcome="exited",
             completion=completion(link, 10, "failed", "done-c"))
        ledger = self.directory / "ledger.json"
        ledger.write_text(json.dumps(self.records))
        (self.directory / "coordinator.json").write_text(json.dumps(dict(session="owner-chat")))

        def observe(repo, root, view):
            self.snapshot["git"] = board.git_evidence(view, self.snapshot["main"])
            return self.snapshot

        with patch.object(board, "read_snapshot", observe), redirect_stdout(io.StringIO()) as output:
            self.assertEqual(coordinator.main(["repair", "--session", "owner-chat", "--records", str(ledger),
                                               "--issue", "60", "--key", result["key"], "--evidence", "again"]), 0)
        self.assertEqual(json.loads(output.getvalue())["attempt"], 3)

    def test_recheck_repair_legacy_direct_only_when_no_stronger_audit(self):
        self.publication()
        self.reserve_fix()
        self.link["follow_up_of_dispatch_id"] = self.send["followUpOf"] = self.old["dispatch"]
        args = dict(key=self.key, response=self.send, link=self.link)
        with self.assertRaises(ValueError):
            self.repair_step("bind", **args)
        self.legacy_leaf()
        self.assertEqual(self.repair_step("bind", **args)["next"], "bound")

    def test_recheck_repair_conflicting_envelopes_cannot_drop_identity(self):
        self.publication()
        self.reserve_fix(lineage=self.lineage)
        for outer, inner in ((dict(ok=False), {}), (dict(ok=True, worker="other"), {}),
                             (dict(ok=True), dict(ok=False)), (dict(ok=True), dict(outcome_unknown=True)),
                             (dict(ok=True), dict(delivery="started_fresh"))):
            with self.assertRaises(ValueError):
                self.repair_step("bind", key=self.key, response=dict(outer, result=dict(self.send, **inner)),
                                 link=self.link, proof=self.proof)
        with self.assertRaises(ValueError):
            self.repair_step("bind", key=self.key, response=self.send, proof=self.proof,
                             link=dict(self.link, assignee_orca_session_id="other"))
        self.assertNotIn("active", board.load(self.leaf))

    def test_recheck_repair_shared_capacity_and_archived_identity(self):
        self.publication()
        for n in (71, 81, 91):
            path = self.directory / f"faber-{n-1}-leaf-{n}.json"
            path.write_text(json.dumps(dict(issue=n, scopes=[str(n)], task=f"task_{n}")))
        with self.assertRaisesRegex(ValueError, "占位"):
            self.reserve_fix(lineage=self.lineage)
        path.unlink()
        self.reserve_fix(lineage=self.lineage)
        archived = self.directory / "faber-90-audit-exit.json"
        archived.write_text(json.dumps(dict(record=dict(dispatch="ctx_fix"))))
        before = {p: p.read_bytes() for p in self.directory.glob("*.json")}
        with self.assertRaisesRegex(ValueError, "跨根"):
            self.fail_fix()
        self.assertEqual(before, {p: p.read_bytes() for p in self.directory.glob("*.json")})

    def test_recheck_repair_shared_lock_prevents_concurrent_root_dispatch(self):
        self.publication()
        root = issue(70)
        root.update(labels=[board.RUNNING], grant=2)
        records = dict(self.records, root=70, tasks={"70": dict(status="idle", failures=0, scopes=["63"],
                                                                task="task_70")})
        snapshot = dict(self.snapshot, root=70, issues=[root])
        coordinator.reserve(self.directory, 70, "claim", dict(session="owner-chat", grant=1,
                                                              authorization=self.records["authorization"]))

        def reserve(first):
            try:
                if first:
                    return self.repair_step("repair", key=self.old["key"], evidence="fix", lineage=self.lineage)["next"]
                return coordinator.coordinate(snapshot, records, self.directory, "dispatch", 70)["next"]
            except ValueError as error:
                self.assertIn("范围冲突", str(error))
                return "reconcile"

        with ThreadPoolExecutor(max_workers=2) as executor:
            self.assertCountEqual(executor.map(reserve, [True, False]), ["reserved", "reconcile"])
        self.assertEqual(len(list(self.directory.glob("*-leaf-*.json"))), 1)
        self.assertFalse(list(self.directory.glob("*.lock")))

    def test_code_dependency_uses_verified_start_and_not_just_integration_ancestry(self):
        self.git("init", "-b", "main")
        self.git("config", "user.name", "Test")
        self.git("config", "user.email", "test@example.invalid")
        self.git("config", "commit.gpgsign", "false")
        self.git("config", "core.hooksPath", "unused-hooks")
        self.git("commit", "--allow-empty", "-m", "main")
        base = self.snapshot["main"] = self.git("rev-parse", "HEAD")
        self.start()
        raw_git = board.git
        self.enterContext(patch.object(board, "git", lambda *args: raw_git("-C", str(self.directory), *args)))

        def preview():
            self.snapshot["git"] = board.git_evidence(self.records, self.snapshot["main"])
            return board.plan(self.snapshot, self.records)

        self.git("switch", "-c", "stage")
        for n in (61, 62):
            self.dispatch(n)
            self.git("switch", "-c", f"work/{n}", base)
            (self.directory / str(n)).write_text("dependency")
            self.git("add", str(n))
            self.git("commit", "-m", str(n))
            head = self.git("rev-parse", "HEAD")
            self.git("switch", "stage")
            self.git("merge", "--no-ff", "--no-edit", f"work/{n}")
            start = self.git("rev-parse", "HEAD")
            self.finish(n, status="succeeded", branch=f"work/{n}", head=head, tests=passed(head),
                        integrated=start, acceptance="not_required")
            self.records["tests"] = passed(start)
            preview()
        task = self.tasks["63"]
        self.assertNotIn("start", preview()["items"]["63"])
        del task["dependency_mode"]
        self.assertNotIn(63, preview()["ready"])
        task["dependency_mode"] = "code"
        self.assertEqual(preview()["items"]["63"]["start"], start)
        self.dispatch(63)
        self.assertEqual(board.pending_claims(self.directory, 60)[0]["start"], start)
        self.assertNotEqual(base, start)
        wrong = self.commit("wrong", base, "without dependencies")
        self.git("switch", "stage")
        self.git("merge", "--no-ff", "--no-edit", "wrong")
        tip = self.git("rev-parse", "HEAD")
        self.records["tests"] = passed(tip)
        task.update(status="succeeded", branch="wrong", start=base, head=wrong, tests=passed(wrong),
                    integrated=tip, acceptance="not_required")
        leaf = self.directory / "faber-60-leaf-63.json"
        reserved = board.load(leaf)
        for invalid in (dict(reserved, start=None), {k: v for k, v in reserved.items() if k != "start"}):
            leaf.write_text(json.dumps(invalid))
            before = self.saved_json()
            with self.assertRaises(ValueError):
                self.finish(63)
            self.assertEqual(before, self.saved_json())
        leaf.write_text(json.dumps(reserved))
        with self.assertRaises(ValueError):
            self.finish(63)
        task["start"] = start
        self.assertNotIn(63, preview()["done"])
        head = self.commit("work/63", start, "with dependencies")
        self.assertTrue(all((self.directory / str(n)).is_file() for n in (61, 62)))
        self.git("switch", "stage")
        self.git("merge", "--no-ff", "-s", "ort", "-X", "theirs", "--no-edit", "work/63")
        tip = self.git("rev-parse", "HEAD")
        self.records["tests"] = passed(tip)
        self.finish(63, branch="work/63", head=head, tests=passed(head), integrated=tip, worktree="workspace")
        self.assertIn(63, preview()["done"])
        self.assertEqual(self.step("pr"), "reserved")
        pr = dict(number=90, body="Refs #60", state="open", base=dict(ref="main", sha=base),
                  head=dict(ref="stage", sha=tip, repo=dict(full_name=coordinator.REPO)))
        self.github.side_effect = lambda *args: [pr] if len(args) == 2 else pr
        self.ledger = self.directory / "ledger.json"
        self.ledger.write_text(json.dumps(self.records))
        self.leaf = self.directory / "faber-60-leaf-63.json"
        result = self.repair_step("repair", key=task["key"], evidence="review")
        self.legacy_leaf()
        self.assertEqual(board.load(self.leaf)["start"], tip)
        link = dict(run_id="run_1", task_id="task_c", id="ctx_c", follow_up_of_dispatch_id=task["dispatch"])
        source = dict(link, task_id=task["task"], id=task["dispatch"], follow_up_of_dispatch_id=None)
        proof = dict(target=task["dispatch"], key=result["key"], reason="review", reserved=8, sent=9,
                     creator="owner-chat", pr=90, head=head, integrated=tip, tip=tip, task="task_c",
                     dispatch="ctx_c", run="run_1", worker="author", evidence="send-c")
        state = dict(branch="work/63", head=head, worktree="workspace", tree=self.git("rev-parse", head + "^{tree}"),
                     tip=tip, status=[])
        trace = dict(link=link, before=state, after=state, evidence="trace-c", changes=[])
        failure = dict(origin=completion(source, 1, "succeeded", "worker_done"),
                       completion=completion(link, 10, "failed", "done-c"), git=trace)
        args = dict(key=result["key"], response=dict(taskId="task_c", dispatchId="ctx_c", followUpOf=task["dispatch"]),
                    link=link, proof=proof)
        self.git("switch", "main")
        self.git("commit", "--allow-empty", "-m", "advance")
        main = self.snapshot["main"] = self.git("rev-parse", "HEAD")
        self.git("switch", "stage")
        self.git("merge", "--no-edit", "main")
        new_tip = self.git("rev-parse", "HEAD")
        self.records["tests"] = passed(new_tip)
        for t in self.tasks.values():
            t["revalidations"] = {main: dict(passed(new_tip), key=t["key"], head=t["head"],
                                             integrated=t["integrated"])}
        self.assertIn(63, preview()["done"])
        pr["base"]["sha"], pr["head"]["sha"] = main, new_tip
        self.ledger.write_text(json.dumps(self.records))
        with self.assertRaises(ValueError):
            self.repair_step("bind", **args)
        saved = board.load(self.leaf)
        for changes in (dict(start=new_tip), dict(previous_tests=passed(start)), dict(key=task["key"])):
            self.leaf.write_text(json.dumps(dict(saved, **changes)))
            with self.assertRaises(ValueError):
                self.repair_step("fail-repair", failure=failure, **args)
        self.leaf.write_text(json.dumps(saved))
        with patch.dict(self.tasks["61"], revalidations={}):
            self.ledger.write_text(json.dumps(self.records))
            with self.assertRaises(ValueError):
                self.repair_step("fail-repair", failure=failure, **args)
        self.ledger.write_text(json.dumps(self.records))
        settled = self.repair_step("fail-repair", failure=failure, **args)
        archive = board.load(self.directory / settled["receipt"])
        self.assertEqual((archive["start"], archive["previous"]["start"], archive["base"]), (tip, start, base))
        self.assertEqual(archive["previous"]["integrated"], tip)
        self.assertEqual(archive["key"], result["key"])
        last = self.repair_step("repair", key=result["key"], evidence="on-new-main")
        self.assertEqual(last["attempt"], 3)
        self.assertEqual(board.load(self.leaf)["start"], new_tip)
        task["integrated"] = new_tip
        self.assertNotIn(63, preview()["done"])
        self.assertIn([main, head, new_tip, new_tip], self.snapshot["git"]["integrated"])

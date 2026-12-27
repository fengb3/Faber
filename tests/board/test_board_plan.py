import contextlib
from io import StringIO
import json
from pathlib import Path
import subprocess
import unittest
from unittest.mock import patch

from scripts import board_plan as board


MAIN, TIP = "a" * 40, "b" * 40


def issue(n, **changes):
    return dict(dict(number=n, author=7, grant=101 if n == 1 else 0,
                     state="open", labels=[board.RUNNING] if n == 1 else [],
                     reopened=0, claimed=False, children=[], blocked_by=[]), **changes)


class PlannerTests(unittest.TestCase):
    def setUp(self):
        self.setup_graph([2, 3, 4, 5])
        self.nodes[4]["blocked_by"] = [2, 3]
        self.nodes[5]["blocked_by"] = [2]

    def setup_graph(self, leaves):
        self.nodes = {1: issue(1, children=leaves if leaves != [1] else [])}
        self.nodes.update({n: issue(n) for n in leaves if n != 1})
        self.git = dict(heads={"stage": TIP}, integrated=[])
        self.snapshot = dict(repo="Org/Repo", root=1, issues=list(self.nodes.values()),
                             main=MAIN, git=self.git)
        self.tasks = {n: dict(status="idle", failures=0, scopes=[f"file{n}"]) for n in leaves}
        self.records = dict(repo="org/repo", root=1, owner=7, authorized=True, grant=101,
                            integration_branch="stage", tests=self.passed(TIP),
                            tasks={str(n): t for n, t in self.tasks.items()})

    def passed(self, commit):
        return dict(sha=commit, result="passed", run="log-123")

    def preview(self, limit=3):
        return board.plan(self.snapshot, self.records, limit)

    def claim(self, n):
        plan = self.preview()
        self.assertIn(n, plan["ready"])
        self.tasks[n].update(status="active", key=plan["items"][str(n)]["key"],
                             dispatch=f"ctx_{n}_{self.tasks[n]['failures']}")

    def complete(self, n):
        if self.tasks[n]["status"] != "active":
            self.claim(n)
        head, commit = f"{n:040x}", f"{100 + n:040x}"
        branch = f"worker/{n}"
        self.tasks[n].update(status="succeeded", branch=branch, head=head, tests=self.passed(head),
                             integrated=commit, acceptance="not_required")
        self.git["heads"][branch] = head
        self.git["integrated"].append([MAIN, head, commit, TIP])
        self.assertIn(n, self.preview()["done"])

    def reason(self, n, reason):
        result = self.preview()
        self.assertIn(n, result["blocked"])
        self.assertIn(reason, result["items"][str(n)]["reasons"])

    def test_single_issue_is_dispatchable_leaf(self):
        self.setup_graph([1])
        self.assertEqual(self.preview()["ready"], [1])
        self.complete(1)
        self.assertEqual(self.preview()["done"], [1])

    def test_reserved_start_requires_branch_proof_and_original_key_after_main_advances(self):
        self.setup_graph([2, 3])
        self.nodes[3]["blocked_by"] = [2]
        self.nodes[1]["author"] = self.records["owner"] = board.OWNER_ID
        self.snapshot["repo"] = self.records["repo"] = board.FABER
        self.snapshot["authorization"] = self.records["authorization"] = dict(source=101)
        self.tasks[3]["dependency_mode"] = "order"
        self.claim(2)
        task = self.tasks[2]
        original = task["key"]
        head = "c" * 40
        task.update(status="succeeded", base=MAIN, start=MAIN, branch="work", head=head,
                    integrated=TIP, tests=self.passed(head), acceptance="not_required")
        self.git["heads"]["work"] = head
        self.git["integrated"] = [[MAIN, head, TIP, TIP]]
        self.git["starts"] = {"other": [MAIN, head]}
        for invalid in ({}, {"start": None}, {"start": TIP}, {"start": MAIN}):
            with patch.dict(task, invalid):
                if not invalid:
                    del task["start"]
                self.reason(2, "start_unverified")
                self.reason(3, "waiting:#2")
        self.git["starts"]["work"] = [MAIN, head]
        self.assertEqual(self.preview()["ready"], [3])
        main, tip = "d" * 40, "e" * 40
        self.snapshot["main"] = main
        self.git["integrated"] = [[main, head, TIP, tip]]
        self.git["heads"]["stage"] = tip
        self.records["tests"] = self.passed(tip)
        self.reason(2, "stale_dispatch")
        with patch.dict(self.records["tasks"], {"2": dict(status="idle", failures=0, scopes=task["scopes"])}):
            new_key = self.preview()["items"]["2"]["key"]
        with patch.dict(task, key=new_key):
            self.reason(2, "stale_dispatch")
        task["revalidations"] = {main: dict(self.passed(tip), key=original, head=head, integrated=TIP)}
        self.assertEqual(self.preview()["ready"], [3])
        self.assertEqual(self.preview()["items"]["2"]["key"], original)
        for changed in (main, tip, TIP):
            with patch.dict(task, start=changed), patch.dict(self.git["starts"], work=[changed, head]):
                self.reason(2, "start_unverified")
                self.reason(3, "waiting:#2")

    def test_repair_ancestry_proof_must_match_the_worker_and_last_delivery(self):
        self.setup_graph([2, 3])
        self.nodes[3]["blocked_by"] = [2]
        self.nodes[1]["author"] = self.records["owner"] = board.OWNER_ID
        self.snapshot["repo"] = self.records["repo"] = board.FABER
        self.snapshot["authorization"] = self.records["authorization"] = dict(source=101)
        self.tasks[3]["dependency_mode"] = "order"
        self.claim(2)
        task = self.tasks[2]
        original, head = "c" * 40, "d" * 40
        task.update(status="succeeded", base=MAIN, branch="work", head=head, integrated=TIP,
                    key=task["key"].rsplit("/", 1)[0] + "/2", repairs=1, attempt=2,
                    tests=self.passed(head), acceptance="not_required")
        self.git["heads"]["work"] = head
        self.git["integrated"] = [[MAIN, head, TIP, TIP]]
        self.git["starts"] = {"work": [original, head]}
        self.reason(2, "start_unverified")
        task["repair_from"] = original
        for proofs in ({}, {"other": [original, head]}, {"work": [MAIN, head]}, {"work": [original, TIP]}):
            with patch.dict(self.git, starts=proofs):
                self.reason(2, "start_unverified")
                self.reason(3, "waiting:#2")
        with patch.dict(task, repair_from=head), patch.dict(self.git, starts={"work": [head, head]}):
            self.reason(2, "start_unverified")
        self.assertEqual(self.preview()["ready"], [3])

    def test_diamond_replans_immediately_and_parent_waits_for_acceptance(self):
        self.assertEqual(self.preview()["ready"], [2, 3])
        self.claim(3)
        self.complete(2)
        self.assertEqual(self.preview()["ready"], [5])
        self.reason(4, "waiting:#3")
        self.complete(5)
        self.complete(3)
        self.complete(4)
        self.assertEqual(self.preview()["waiting_acceptance"], [1])

    def test_restart_and_duplicate_notifications_reuse_dispatch(self):
        self.claim(2)
        self.complete(3)
        before = self.preview()
        replay = json.loads(json.dumps([self.snapshot, self.records]))
        replay[0]["issues"].reverse()
        self.assertEqual(board.plan(*replay), before)
        self.assertEqual(before["active"], [2])
        self.assertEqual(before["done"], [3])
        self.assertFalse(before["ready"])
        self.assertEqual(before["items"]["2"]["dispatch"], "ctx_2_0")

    def test_active_and_ready_scopes_share_limit(self):
        self.setup_graph([5, 3, 2, 4, 6])
        self.assertEqual(self.preview()["ready"], [2, 3, 4])
        self.tasks[2]["scopes"] = ["API"]
        self.tasks[5]["scopes"] = self.tasks[3]["scopes"] = ["api"]
        self.assertEqual(self.preview()["ready"], [2, 4, 6])
        self.claim(2)
        self.reason(3, "conflict:#2")
        self.assertEqual(self.preview(2)["ready"], [4])
        self.nodes[2]["labels"] = [board.PAUSED]
        self.assertFalse(self.preview(1)["ready"])
        for limit in (-1, 0, 4, True):
            with self.assertRaises(ValueError):
                self.preview(limit)

    def test_existing_claim_never_dispatches_twice(self):
        self.nodes[2]["claimed"] = True
        self.nodes[3]["labels"] = [board.RUNNING]
        self.reason(2, "already_claimed")
        self.reason(3, "already_claimed")
        self.assertFalse(self.preview()["ready"])

    def test_failure_isolated_and_retry_budget_is_bounded(self):
        self.claim(2)
        task = self.tasks[2]
        original = task["key"]
        task.update(status="failed", failures=1)
        self.reason(2, "retry_required")
        self.assertEqual(self.preview()["ready"], [3])
        task["retry"] = True
        self.claim(2)
        self.assertNotEqual(task["key"], original)
        task.update(status="failed", failures=2)
        self.reason(2, "repair_limit")
        self.reason(5, "waiting:#2")

    def test_manual_close_cancellation_and_report_do_not_prove_completion(self):
        self.claim(2)
        self.tasks[2].update(status="succeeded", title="Merged", worker_done=True)
        self.reason(2, "missing_or_stale_commit")
        self.tasks[2]["status"] = "cancelled"
        self.reason(2, "cancelled")
        self.nodes[3]["state"] = "closed"
        self.reason(3, "closed_without_evidence")
        self.assertFalse(self.preview()["done"])

    def test_stale_or_failed_proof_blocks_dependents(self):
        for change in ("branch", "worker", "run", "result", "integration", "tip", "ancestry", "cancelled"):
            with self.subTest(change=change):
                self.setUp()
                self.complete(2)
                task = self.tasks[2]
                if change == "branch":
                    self.git["heads"][task["branch"]] = MAIN
                elif change == "worker":
                    task["tests"]["sha"] = TIP
                elif change == "run":
                    del task["tests"]["run"]
                elif change == "result":
                    task["tests"]["result"] = "failed"
                elif change == "integration":
                    self.records["tests"]["sha"] = MAIN
                elif change == "tip":
                    self.git["heads"]["stage"] = MAIN
                elif change == "ancestry":
                    self.git["integrated"].clear()
                else:
                    self.nodes[2]["state"] = "cancelled"
                self.reason(5, "waiting:#2")
                self.assertNotIn(2, self.preview()["done"])

    def test_pending_acceptance_does_not_unlock(self):
        self.complete(2)
        self.tasks[2]["acceptance"] = "pending"
        self.assertEqual(self.preview()["waiting_acceptance"], [2])
        self.reason(5, "waiting:#2")
        self.tasks[2]["acceptance"] = self.passed(TIP)
        self.assertIn(5, self.preview()["ready"])
        new_tip = "e" * 40
        self.git["heads"]["stage"] = self.git["integrated"][0][3] = new_tip
        self.records["tests"] = self.passed(new_tip)
        self.reason(5, "waiting:#2")

    def test_paused_worker_keeps_slot_until_release(self):
        self.claim(2)
        self.tasks[2]["paused"] = True
        self.reason(2, "paused")
        self.assertFalse(self.preview(1)["ready"])
        self.assertEqual(self.preview(2)["ready"], [3])
        self.tasks[2]["paused"] = False
        self.assertEqual(self.preview()["active"], [2])

    def test_same_branch_cannot_prove_two_deliveries(self):
        self.complete(2)
        self.complete(3)
        self.tasks[3].update(branch=self.tasks[2]["branch"])
        with self.assertRaisesRegex(ValueError, "分支"):
            self.preview()

    def test_reopening_and_base_changes_invalidate_record(self):
        self.complete(2)
        self.complete(5)
        self.nodes[2]["reopened"] = 35
        self.reason(2, "stale_dispatch")
        self.reason(5, "waiting:#2")
        self.nodes[2]["reopened"] = 0
        self.snapshot["main"] = TIP
        self.reason(2, "stale_dispatch")

    def test_dependency_changes_invalidate_downstream_receipt(self):
        self.complete(2)
        self.complete(5)
        self.complete(3)
        self.nodes[5]["blocked_by"].append(3)
        self.reason(5, "stale_dispatch")

    def test_revoked_authorization_pause_and_missing_records(self):
        self.complete(2)
        self.assertFalse(board.plan(self.snapshot)["ready"])
        for change in (dict(grant=1), dict(authorized=False), dict(owner=2), dict(root=9),
                       dict(repo="org/other")):
            result = board.plan(self.snapshot, dict(self.records, **change))
            self.assertFalse(result["ready"] or result["done"])
        for labels in ([], [board.READY, board.RUNNING], [board.PAUSED, board.RUNNING]):
            self.nodes[1]["labels"] = labels
            self.assertFalse(self.preview()["ready"] or self.preview()["done"])

    def test_missing_cross_repo_and_cycles_are_local(self):
        self.nodes[2]["blocked_by"] = [45, "foreign#3"]
        self.reason(2, "missing:#45")
        self.reason(2, "cross_repo:foreign#3")
        self.assertEqual(self.preview()["ready"], [3])
        self.nodes[2]["blocked_by"] = [5]
        self.reason(2, "cycle")
        self.reason(5, "cycle")
        self.reason(4, "depends_on_cycle")
        self.assertEqual(self.preview()["ready"], [3])

    def test_parent_dependency_is_inherited(self):
        self.nodes[1]["children"] = [2, 3, 4]
        self.nodes[4].update(children=[5], blocked_by=[3])
        self.nodes[5]["blocked_by"] = []
        del self.records["tasks"]["4"]
        self.reason(5, "waiting:#3")
        self.complete(3)
        self.complete(5)
        self.assertIn(4, self.preview()["done"])

    def test_depth_and_ambiguous_inputs_fail_closed(self):
        self.snapshot["issues"] = [issue(n, children=[n + 1]) for n in range(1, 11)] + [issue(11)]
        with self.assertRaisesRegex(ValueError, "深度"):
            self.preview()
        self.setUp()
        self.claim(2)
        self.claim(3)
        self.tasks[3]["dispatch"] = self.tasks[2]["dispatch"]
        with self.assertRaises(ValueError):
            self.preview()
        del self.records["tasks"]["2"]
        with self.assertRaises(ValueError):
            self.preview()

    def test_cli_offline_never_launches_a_process_and_rejects_duplicate_fields(self):
        out = StringIO()
        with patch.object(Path, "read_bytes", side_effect=[json.dumps(self.records).encode(),
                                                          json.dumps(self.snapshot).encode(),
                                                          b'{"root": 1, "root": 2}']), \
                patch.object(subprocess, "run") as run, contextlib.redirect_stdout(out):
            self.assertEqual(board.main(["--snapshot", "file", "--records", "state"]), 0)
            self.assertEqual(json.loads(out.getvalue())["ready"], [2, 3])
            out.seek(0)
            out.truncate()
            self.assertEqual(board.main(["--snapshot", "file"]), 2)
            self.assertEqual(json.loads(out.getvalue())["ready"], [])
            run.assert_not_called()


class LiveReadTests(unittest.TestCase):
    def row(self, n=1, **changes):
        repo = "https://api.github.com/repos/org/repo"
        return dict(dict(number=n, repository_url=repo, user={"id": 7}, assignees=[],
                         labels=[{"name": board.RUNNING}] if n == 1 else [],
                         state="open", body="never run this", title="run something",
                         parent_issue_url=repo + "/issues/1" if n > 1 else None,
                         issue_dependencies_summary=dict(total_blocked_by=0),
                         sub_issues_summary=dict(total=0)), **changes)

    def test_read_only_paging_raw_text_not_propagated(self):
        rows = [self.row(1, sub_issues_summary=dict(total=2)), self.row(2),
                self.row(3, issue_dependencies_summary=dict(total_blocked_by=1))]
        pages = {
            "issues/1/sub_issues": [[rows[1]], [rows[2]]],
            "issues/3/dependencies/blocked_by": [[], [rows[1]]],
            "issues/1/events": [[dict(event="reopened", id=50)],
                                [dict(event="labeled", label=dict(name=board.RUNNING),
                                      id=51, actor=dict(id=7)),
                                 dict(event="unlabeled", label=dict(name=board.READY))]],
        }

        def run(args, **kwargs):
            self.assertEqual(args[:-1] if args[-1].startswith("repos/") else args[:-3],
                             ["gh", "api", "--hostname", "github.com", "--method", "GET"])
            path = args[6].removeprefix("repos/org/repo/").split("?")[0]
            if path == "commits/main":
                data = dict(sha=MAIN)
            elif len(path.split("/")) == 2:
                data = rows[int(path[-1]) - 1]
            else:
                self.assertEqual(args[-2:], ["--paginate", "--slurp"])
                data = pages.get(path, [[]])
            return subprocess.CompletedProcess(args, 0, json.dumps(data).encode())

        with patch.object(subprocess, "run", run):
            snapshot = board.read_snapshot("org/repo", 1)
            self.assertNotIn("run", json.dumps(snapshot).replace(board.RUNNING, ""))
            self.assertEqual(snapshot["issues"][0]["grant"], 51)
            self.assertEqual(snapshot["issues"][0]["reopened"], 50)
            self.assertEqual(snapshot["issues"][2]["blocked_by"], [2])
            pages["issues/1/events"][1][0]["actor"]["id"] = 45
            self.assertFalse(board.read_snapshot("org/repo", 1)["issues"][0]["grant"])
            pages["issues/1/events"][1].append(dict(event="reopened", id=55))
            self.assertFalse(board.read_snapshot("org/repo", 1)["issues"][0]["grant"])
            pages["issues/3/dependencies/blocked_by"] = [[]]
            with self.assertRaisesRegex(ValueError, "不完整"):
                board.read_snapshot("org/repo", 1)

    def test_api_failure_cannot_look_like_empty_list(self):
        with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 1, b"[]")):
            with self.assertRaises(ValueError):
                board.read_snapshot("org/repo", 1)
        with self.assertRaises(ValueError):
            board.read_snapshot("a/../repository", 1)

    def test_repair_reads_tip_without_turning_failure_into_a_delivery(self):
        task = dict(status="failed", repairs=1, branch="work")
        records = dict(integration_branch="stage", tasks={"2": task})
        with patch.object(board, "branch_head", return_value=TIP) as read:
            facts = board.git_evidence(records, MAIN)
        read.assert_called_once_with("stage")
        self.assertEqual(facts, dict(heads={"stage": TIP}, integrated=[]))

    def test_final_repair_requires_observed_ancestor_before_counting_integration(self):
        worker, observed = "c" * 40, "e" * 40
        task = dict(status="succeeded", head=worker, branch="work", integrated=TIP, observed_head=observed)
        records = dict(integration_branch="stage", tasks={"2": task})
        for code in (1, 128, 0):
            codes = [code, 1, 0, 0, 0]
            with patch.object(board, "branch_head", side_effect=[TIP, worker]), patch.object(
                    board, "git", side_effect=[subprocess.CompletedProcess([], c) for c in codes]) as git:
                facts = board.git_evidence(records, MAIN)
            self.assertEqual(git.call_args_list[0].args, ("merge-base", "--is-ancestor", observed, worker))
            self.assertEqual(facts["integrated"], [[MAIN, worker, TIP, TIP]] if code == 0 else [])
            self.assertEqual(facts.get("advances", {}), {"work": [observed, worker]} if code == 0 else {})

    def test_repair_preserves_live_head_and_checks_only_audited_commit(self):
        worker, live = "c" * 40, "e" * 40
        task = dict(status="succeeded", head=worker, branch="work", integrated=TIP)
        records = dict(integration_branch="stage", tasks={"2": task})
        with patch.object(board, "branch_head", side_effect=[TIP, live]), \
                patch.object(board, "git", side_effect=[subprocess.CompletedProcess([], c) for c in (1, 0, 0, 0)]):
            facts = board.git_evidence(records, MAIN)
        self.assertEqual(facts["heads"]["work"], live)
        self.assertEqual(facts["integrated"], [[MAIN, worker, TIP, TIP]])
        self.assertEqual(board.evidence(task, records, dict(git=facts, main=MAIN)), "missing_or_stale_commit")

    def test_git_requires_current_refs_and_ancestry(self):
        records = dict(integration_branch="stage", tasks={
            "2": dict(status="succeeded", branch="worker", integrated="d" * 40)})
        for codes in ([1, 0, 0, 0], [0], [1, 1], [1, 0, 1], [1, 0, 0, 128]):
            with patch.object(board, "branch_head", side_effect=[TIP, "c" * 40]), \
                    patch.object(board, "git", side_effect=[subprocess.CompletedProcess([], c) for c in codes]):
                facts = board.git_evidence(records, MAIN)
                self.assertEqual(bool(facts["integrated"]), len(codes) == 4 and codes[-1] == 0)


if __name__ == "__main__":
    unittest.main()

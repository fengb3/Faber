"""Run the release-eligibility workflow's PowerShell step against a local gh stub."""

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import textwrap
import unittest


WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/release-eligibility.yml"
REPO = "example/Faber"
BEFORE, AFTER, HEAD, PENULTIMATE = (char * 40 for char in "abcd")
PULLS = f"repos/{REPO}/commits/{AFTER}/pulls?per_page=100"
PROJECT = f"repos/{REPO}/contents/src/Faber.Cli/Faber.Cli.csproj"


def indentation(line):
    return len(line) - len(line.lstrip())


def indented_lines(lines, start, min_indent):
    body = []
    for line in lines[start:]:
        if line.strip() and indentation(line) < min_indent:
            break
        body.append(line)
    return body


def mapping_block(lines, key):
    index, = (i for i, line in enumerate(lines) if line.strip() == key + ":")
    return indented_lines(lines, index + 1, indentation(lines[index]) + 1)


def fields(lines):
    pairs = (line.strip().split(":", 1) for line in lines if ":" in line)
    return {key.strip(): value.strip() for key, value in pairs}


def check_step(lines):
    """Read the literal run block of the step with id 'check'."""
    step, = (i for i, line in enumerate(lines) if fields([line]).get("id") == "check")
    body = indented_lines(lines, step, indentation(lines[step]))
    run, = (i for i, line in enumerate(body) if fields([line]).get("run") == "|")
    script = indented_lines(body, run + 1, indentation(body[run]) + 1)
    return body[:run], textwrap.dedent("\n".join(script))


def merged(sha=AFTER, repository=REPO, branch="main", merged_at="2026-01-01T00:00:00Z",
           commits=1):
    return {
        "merged_at": merged_at,
        "merge_commit_sha": sha,
        "base": {"repo": {"full_name": repository}, "ref": branch},
        "head": {"sha": HEAD},
        "commits": commits,
    }


def project(version):
    return f"<Project>\n<PropertyGroup><Version>{version}</Version></PropertyGroup>\n</Project>"


# gh is a native process so the real step handles its failure exit codes.
GH_STUB = """\
import json
from pathlib import Path
import sys

command, *args = sys.argv[1:]
assert command == "api", sys.argv
endpoint, = (arg for arg in args if arg.startswith("repos/"))
with Path("requests.log").open("a", encoding="utf-8") as log:
    print(endpoint, file=log)
response = json.loads(Path("responses.json").read_text(encoding="utf-8"))[endpoint]
if response is None:
    sys.exit("gh: simulated API failure")
if isinstance(response, list):
    pages = response if "--paginate" in args else response[:1]
    if "--slurp" in args:
        print(json.dumps(pages))
    else:
        print(json.dumps([pull for page in pages for pull in page]))
else:
    assert "Accept: application/vnd.github.raw+json" in args, args
    print(response)
"""


class ReleaseEligibilityTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.temp.cleanup)
        cls.tools = Path(cls.temp.name)
        cls.workflow = WORKFLOW.read_text(encoding="utf-8").splitlines()
        cls.step_header, script = check_step(cls.workflow)
        cls.script = cls.tools / "check.ps1"
        cls.script.write_text(script, encoding="utf-8")
        cls.stub = cls.tools / "gh.py"
        cls.stub.write_text(GH_STUB, encoding="utf-8")
        if os.name == "nt":
            (cls.tools / "gh.cmd").write_text(
                '@echo off\n"%FAKE_GH_PYTHON%" "%FAKE_GH_SCRIPT%" %*\n', encoding="ascii")
        else:
            shim = cls.tools / "gh"
            shim.write_text('#!/bin/sh\nexec "$FAKE_GH_PYTHON" "$FAKE_GH_SCRIPT" "$@"\n',
                            encoding="ascii")
            shim.chmod(0o755)

    def run_step(self, pages, before_xml, after_xml, extra_responses=None):
        responses = {
            PULLS: pages,
            f"{PROJECT}?ref={BEFORE}": before_xml,
            f"{PROJECT}?ref={AFTER}": after_xml,
            **(extra_responses or {}),
        }
        with tempfile.TemporaryDirectory() as work:
            directory = Path(work)
            (directory / "responses.json").write_text(json.dumps(responses), encoding="utf-8")
            output = directory / "output"
            summary = directory / "summary"
            output.touch()
            summary.touch()
            env = {
                **os.environ,
                "PATH": str(self.tools) + os.pathsep + os.environ["PATH"],
                "FAKE_GH_PYTHON": sys.executable,
                "FAKE_GH_SCRIPT": str(self.stub),
                "GH_TOKEN": "test-token",
                "GITHUB_REPOSITORY": REPO,
                "BEFORE": BEFORE,
                "AFTER": AFTER,
                "GITHUB_OUTPUT": str(output),
                "GITHUB_STEP_SUMMARY": str(summary),
            }
            result = subprocess.run(
                ["pwsh", "-NoProfile", "-NonInteractive", "-File", str(self.script)],
                cwd=work, env=env, capture_output=True, text=True, encoding="utf-8",
                errors="replace", timeout=30)
            log = directory / "requests.log"
            requests = log.read_text(encoding="utf-8").splitlines() if log.exists() else []
            outputs = output.read_text(encoding="utf-8").splitlines()
            return result, outputs, requests, summary.read_text(encoding="utf-8")

    def assert_decision(self, previous, current, eligible, pull=None, extra_responses=None):
        pages = [[pull or merged()]]
        result, output, requests, summary = self.run_step(
            pages, project(previous), project(current), extra_responses)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertCountEqual(output, [f"eligible={str(eligible).lower()}", f"version={current}"])
        self.assertCountEqual(requests, [PULLS, f"{PROJECT}?ref={BEFORE}", f"{PROJECT}?ref={AFTER}"])
        self.assertIn(previous, summary)
        self.assertIn(current, summary)

    def test_workflow_uses_read_only_permissions_for_regular_pushes_to_main(self):
        triggers = mapping_block(self.workflow, "on")
        push = fields(mapping_block(triggers, "push"))
        self.assertEqual(push["branches"].replace(" ", ""), "[main]")
        self.assertEqual(fields(mapping_block(self.workflow, "permissions")),
                         {"contents": "read", "pull-requests": "read"})
        check = mapping_block(mapping_block(self.workflow, "jobs"), "check")
        condition = "".join(fields(check)["if"].split())
        self.assertCountEqual(condition.split("&&"),
                              [f"github.event.{flag}==false" for flag in ("created", "deleted", "forced")])

    def test_workflow_supplies_push_boundaries_and_exposes_decision_outputs(self):
        header = fields(self.step_header)
        self.assertEqual(header["shell"], "pwsh")
        for key in ("BEFORE", "AFTER"):
            self.assertEqual("".join(header[key].split()), "${{github.event." + key.lower() + "}}")
        job = mapping_block(mapping_block(self.workflow, "jobs"), "check")
        outputs = fields(mapping_block(job, "outputs"))
        for key in ("eligible", "version"):
            self.assertEqual("".join(outputs[key].split()), "${{steps.check.outputs." + key + "}}")

    def test_accepts_merge_and_squash_commits_with_distinct_pr_heads(self):
        for strategy, count in [("merge", 1), ("squash", 3)]:
            with self.subTest(strategy=strategy):
                self.assert_decision("0.1.0", "0.2.0", True, merged(commits=count))

    def test_rebased_pr_compares_against_the_start_of_the_push(self):
        # The first rebased commit already introduced the target version.
        extra = {f"{PROJECT}?ref={ref}": project("0.2.0") for ref in (PENULTIMATE, AFTER + "^")}
        self.assert_decision("0.1.0", "0.2.0", True, merged(commits=3), extra)

    def test_finds_matching_pr_on_a_later_page(self):
        pages = [[merged(sha=HEAD)] * 100, [merged()]]
        result, output, _, _ = self.run_step(pages, project("0.1.0"), project("0.2.0"))
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertCountEqual(output, ["eligible=true", "version=0.2.0"])

    def test_unrelated_updates_skip_the_version_lookup(self):
        cases = {
            "direct push": [],
            "unmerged PR": [merged(merged_at=None)],
            "other repository": [merged(repository="fork/Faber")],
            "other branch": [merged(branch="release")],
            "case-sensitive branch": [merged(branch="Main")],
            "different merge commit": [merged(sha=HEAD)],
        }
        for name, pulls in cases.items():
            with self.subTest(name=name):
                result, output, requests, summary = self.run_step([pulls], None, None)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(output, ["eligible=false"])
                self.assertEqual(requests, [PULLS])
                self.assertIn("Ineligible", summary)

    def test_semantic_version_precedence(self):
        for previous, current, eligible in [
            ("1.2.9", "1.2.10", True),
            ("1.2.3", "1.2.3", False),
            ("1.2.3", "1.1.9", False),
            ("1.2.3-rc.2", "1.2.3-rc.10", True),
            ("1.2.3-rc.1", "1.2.3", True),
            ("1.2.3", "1.2.3-rc.1", False),
            ("1.2.3+one", "1.2.3+two", False),
        ]:
            with self.subTest(previous=previous, current=current):
                self.assert_decision(previous, current, eligible)

    def test_bad_project_data_fails_without_a_release_decision(self):
        valid = project("1.2.3")
        duplicate = "<Project><PropertyGroup><Version>1.2.3</Version>" \
                    "<Version>1.2.3</Version></PropertyGroup></Project>"
        for name, before_xml, after_xml in [
            ("malformed XML", valid, "<Project>"),
            ("missing Version", valid, "<Project/>"),
            ("duplicate Version", valid, duplicate),
            ("empty Version", valid, project("")),
            ("invalid previous version", project("invalid"), valid),
            ("noncanonical current version", valid, project("1.2")),
        ]:
            with self.subTest(name=name):
                result, output, requests, _ = self.run_step([[merged()]], before_xml, after_xml)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(output, [])
                self.assertIn(f"{PROJECT}?ref={BEFORE}", requests)

    def test_api_failure_at_each_lookup_fails_the_step(self):
        valid = project("1.2.3")
        for name, pages, before_xml, after_xml in [
            ("pull requests", None, valid, valid),
            ("before project", [[merged()]], None, valid),
            ("after project", [[merged()]], valid, None),
        ]:
            with self.subTest(name=name):
                result, output, _, _ = self.run_step(pages, before_xml, after_xml)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("simulated API failure", result.stderr)
                self.assertEqual(output, [])


if __name__ == "__main__":
    unittest.main()

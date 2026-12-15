"""Reject untrusted workflow results before the PyPI job is eligible."""

from copy import deepcopy
import hashlib
from pathlib import Path
import tempfile
import unittest
from zipfile import ZipFile

from scripts import pypi_preview as publish


class PublisherTests(unittest.TestCase):
    def setUp(self):
        self.run = {
            "id": 123, "event": "workflow_dispatch", "workflow_id": 446555044,
            "path": ".github/workflows/driver-bundles.yml", "conclusion": "success",
            "status": "completed", "head_sha": "a" * 40, "run_attempt": 1,
            "head_repository": {"id": 1475297083}, "repository": {"id": 1475297083},
            "actor": {"id": 45181245}, "triggering_actor": {"id": 45181245},
        }
        self.pin = {"run": 123, "revision": "a" * 40}
        self.jobs = [{"name": name, "conclusion": "success"} for name in publish.JOBS]

    def test_reject_untrusted_builds(self):
        publish.require_build(self.pin, self.run, self.jobs)
        for key, value in (("event", "pull_request"), ("head_repository", {"id": 1}),
                           ("workflow_id", 1), ("run_attempt", 2), ("id", 999),
                           ("head_sha", "b" * 40), ("actor", {"id": 1}),
                           ("triggering_actor", {"id": 1}), ("conclusion", "failure")):
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "build"):
                publish.require_build(self.pin, {**self.run, key: value}, self.jobs)

    def test_all_seven_jobs_must_succeed(self):
        for job in self.jobs:
            jobs = deepcopy(self.jobs)
            jobs[self.jobs.index(job)]["conclusion"] = "skipped"
            with self.assertRaisesRegex(ValueError, "jobs"):
                publish.require_build(self.pin, self.run, jobs)
        with self.assertRaisesRegex(ValueError, "jobs"):
            publish.require_build(self.pin, self.run, self.jobs[:-1])

    def test_only_the_reviewed_three_wheels_are_eligible(self):
        hashes = {name: "a" * 64 for name in publish.WHEELS}
        publish.require_wheels(hashes)
        for invalid in ({}, {**hashes, "../other.whl": "b" * 64},
                        {**hashes, next(iter(hashes)): "invalid"}):
            with self.assertRaisesRegex(ValueError, "wheel"):
                publish.require_wheels(invalid)

    def test_wrong_artifact_cannot_be_selected(self):
        pin = {**self.pin, "artifact": 456, "sha256": "a" * 64}
        source = {"id": 123, "head_sha": pin["revision"], "repository_id": 1475297083}
        artifact = {"id": 456, "name": "faber-0.2.0-rc.1", "expired": False,
                    "digest": "sha256:" + pin["sha256"], "workflow_run": source}
        publish.require_artifact(pin, artifact)
        for change in ({"expired": True}, {"id": 111}, {"digest": "sha256:" + "b" * 64},
                       {"workflow_run": {**source, "id": 22}}, {"name": "win-x64"}):
            with self.subTest(change=change), self.assertRaisesRegex(ValueError, "artifact"):
                publish.require_artifact(pin, {**artifact, **change})

    def test_archive_and_each_wheel_are_checked_before_handoff(self):
        with tempfile.TemporaryDirectory() as tmp:
            archive = Path(tmp) / "test.zip"
            with ZipFile(archive, "w") as z:
                for name in publish.WHEELS:
                    z.writestr(name, name.encode())
                z.writestr("unrelated.txt", b"must stay out")
            pin = {"sha256": hashlib.sha256(archive.read_bytes()).hexdigest(),
                   "wheels": {n: hashlib.sha256(n.encode()).hexdigest() for n in publish.WHEELS}}
            with self.assertRaisesRegex(ValueError, "artifact digest"):
                publish.extract_wheels({**pin, "sha256": "0" * 64}, archive, Path(tmp) / "bad")
            alternate = {**pin["wheels"], next(iter(publish.WHEELS)): "0" * 64}
            with self.assertRaisesRegex(ValueError, "Wheel digest"):
                publish.extract_wheels({**pin, "wheels": alternate}, archive, Path(tmp) / "bad-wheel")
            dist = Path(tmp) / "dist"
            publish.extract_wheels(pin, archive, dist)
            self.assertEqual({p.name for p in dist.iterdir()}, publish.WHEELS)

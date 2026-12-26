"""Offline checks for the local release rehearsal."""

import base64
import csv
import hashlib
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from scripts import rehearse_release as release
from scripts import wait_for_artifacts


class RehearsalTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.bundle = self.root / "native"
        for name in (*release.native.CLI_NOTICES, *release.native.RUNTIME_NOTICES,
                     "faber", "plugins/bambu/driver.so", "plugins/moonraker/driver.so"):
            path = self.bundle / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(name.encode())

    def test_platform_wheel_records_all_files_and_licenses(self):
        wheel = release.write_wheel(self.bundle, "0.2.0", "linux_x86_64", self.root)
        self.assertEqual(wheel.name, "faber_cli-0.2.0-py3-none-linux_x86_64.whl")
        with ZipFile(wheel) as archive:
            info = "faber_cli-0.2.0.dist-info"
            self.assertIn(b"Root-Is-Purelib: false", archive.read(f"{info}/WHEEL"))
            metadata = archive.read(f"{info}/METADATA").splitlines()
            self.assertIn(b"License-Expression: AGPL-3.0-only", metadata)
            for name in release.native.CLI_NOTICES + release.native.RUNTIME_NOTICES:
                self.assertIn(f"License-File: {name}".encode(), metadata)
                self.assertEqual(archive.read(f"{info}/licenses/{name}"), name.encode())
            for path in release.files(self.bundle):
                name = path.relative_to(self.bundle).as_posix()
                self.assertEqual(archive.read(f"faber_cli/native/{name}"), path.read_bytes())
            rows = list(csv.reader(archive.read(f"{info}/RECORD").decode().splitlines()))
            self.assertCountEqual([row[0] for row in rows], archive.namelist())
            self.assertEqual(rows[-1], [f"{info}/RECORD", "", ""])
            for name, digest, size in rows[:-1]:
                data = archive.read(name)
                sha = base64.urlsafe_b64encode(hashlib.sha256(data).digest()).decode().rstrip("=")
                self.assertEqual((digest, size), ("sha256=" + sha, str(len(data))))

    def test_local_install_uses_isolated_configuration(self):
        with patch.dict(os.environ, {"NPM_CONFIG_USERCONFIG": "other", "PIP_INDEX_URL": "other"}):
            env = release.packaging_env(self.root)
        self.assertEqual(env["NPM_CONFIG_USERCONFIG"], str(self.root / "user.npmrc"))
        self.assertNotIn("PIP_INDEX_URL", env)
        self.assertEqual(env["PIP_CONFIG_FILE"], os.devnull)

    def test_npm_install_never_walks_up_to_an_existing_parent_project(self):
        parent = self.root / "package.json"
        parent.write_text('{"private": true, "name": "parent"}', encoding="utf-8")
        lock = self.root / "package-lock.json"
        lock.write_bytes(b"preserve")
        work = self.root / "work"
        work.mkdir()
        package = work / "fixture.tgz"
        package.touch()
        with patch.object(release.shutil, "which", return_value="npm"), \
                patch.object(release.subprocess, "run") as invoke:
            modules = release.install_npm_tarballs(work, package)
        cmd = invoke.call_args.args[0]
        project = invoke.call_args.kwargs["cwd"]
        self.assertEqual(project, modules.parent)
        self.assertEqual(project.parent, work.resolve())
        self.assertEqual(json.loads((project / "package.json").read_bytes()), {"private": True})
        self.assertEqual(cmd[cmd.index("--prefix") + 1], project)
        for option in ("--no-save", "--package-lock=false", "--offline", "--ignore-scripts"):
            self.assertIn(option, cmd)
        self.assertEqual(parent.read_text(encoding="utf-8"), '{"private": true, "name": "parent"}')
        self.assertEqual(lock.read_bytes(), b"preserve")

    def test_npm_install_rejects_existing_directory_and_nonlocal_inputs(self):
        archive = self.root / "test.tgz"
        archive.touch()
        with patch.object(release.subprocess, "run") as invoke:
            with self.assertRaises(ValueError):
                release.install_npm_tarballs(self.root, self.root / "missing.tgz")
            (self.root / "node-install").mkdir()
            with self.assertRaises(FileExistsError):
                release.install_npm_tarballs(self.root, archive)
            invoke.assert_not_called()

    def test_npm_manifest_uses_project_license_for_each_platform(self):
        for rid in release.PLATFORMS:
            manifest = release.npm_manifest(rid, "0.2.0")
            self.assertEqual(manifest["license"], "AGPL-3.0-only")
            self.assertIs(manifest["private"], True)

    def test_altered_or_missing_artifacts_cannot_pass_checksum_verification(self):
        paths = [self.bundle / "faber", self.bundle / "LICENSE"]
        release.checksums(self.root, paths)
        paths[0].write_bytes(b"changed")
        with self.assertRaisesRegex(RuntimeError, "Checksum mismatch"):
            release.verify_checksums(self.root, paths)
        (self.root / "SHA256SUMS").write_bytes(b"")
        with self.assertRaisesRegex(RuntimeError, "Missing checksums"):
            release.verify_checksums(self.root, paths)

    def test_combined_checksums_use_case_sensitive_order_even_on_windows(self):
        paths = [self.bundle / name for name in ("faber", "SOURCE.md", "LICENSE")]
        release.checksums(self.root, paths)
        lines = (self.root / "SHA256SUMS").read_bytes().splitlines()
        self.assertEqual([line.split(b"  ")[1] for line in lines],
                         [b"native/LICENSE", b"native/SOURCE.md", b"native/faber"])

    def test_sealed_exchange_waits_for_all_rids_of_the_current_attempt_and_commit(self):
        def listing(attempt="2", sha="current", expired=False):
            records = [{"name": f"cert-{attempt}-{rid}", "expired": expired, "workflow_run": {"head_sha": sha}}
                       for rid in release.native.SUPPORTED]
            return io.StringIO(json.dumps({"artifacts": records}))

        env = {"GITHUB_RUN_ID": "123", "GITHUB_RUN_ATTEMPT": "2", "GITHUB_SHA": "current"}
        responses = [listing("1"), listing(sha="other"), listing(expired=True), listing()]
        with patch.dict(os.environ, env), patch.object(wait_for_artifacts, "urlopen", side_effect=responses) as read, \
                patch.object(wait_for_artifacts.time, "sleep") as retry:
            wait_for_artifacts.wait("cert")
        self.assertEqual(retry.call_count, 3)
        self.assertIn("/runs/123/artifacts?", read.call_args.args[0])

    def test_rehearsal_rejects_existing_files_before_build(self):
        with patch.object(release.native, "build") as build:
            with self.assertRaisesRegex(SystemExit, "empty output"):
                release.rehearse(release.native.current_rid(), self.root)
            build.assert_not_called()

    def test_linux_wheel_needs_a_confirmed_manylinux_tag(self):
        with patch.object(release.subprocess, "check_output", return_value='platform tag: "linux_x86_64"'):
            with self.assertRaisesRegex(RuntimeError, "No confirmed manylinux"):
                release.python_package(self.bundle, "linux-x64", "0.2.0", self.root, self.root)

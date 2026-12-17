"""Exercise release packaging checks without building a native bundle."""

import hashlib
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch
from zipfile import ZipFile

from scripts import publish_bundle


class FixtureSourceTests(unittest.TestCase):
    def test_mac_diagnostics_preserve_the_original_failure_without_retry_or_paths(self):
        failure = subprocess.CalledProcessError(137, ["dotnet"], output="private path")
        with patch.object(subprocess, "check_output", side_effect=failure) as query, \
                patch.object(subprocess, "run", side_effect=OSError("private path")), \
                patch("builtins.print") as log:
            with self.assertRaises(subprocess.CalledProcessError) as caught:
                publish_bundle.fixture_source("osx-arm64")
        self.assertIs(failure, caught.exception)
        query.assert_called_once()
        self.assertIn("exit=137", str(log.call_args_list))
        self.assertNotIn("private path", str(log.call_args_list))

    def test_mac_diagnostics_report_only_numeric_counters_and_keep_the_result(self):
        stats = Mock(stdout="Pages free: 123.\nPages active: no\nprivate path: 91.\n")
        with patch.object(subprocess, "check_output", return_value="global-packages: private path\n") as query, \
                patch.object(subprocess, "run", return_value=stats), patch("builtins.print") as log:
            self.assertEqual(Path("private path").resolve(), publish_bundle.fixture_source("osx-arm64"))
        query.assert_called_once()
        self.assertIn("Pages free=123", str(log.call_args_list))
        self.assertIn("exit=0", str(log.call_args_list))
        self.assertNotIn("private path", str(log.call_args_list))


class LicenseTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.feed = Path(directory.name)
        self.bundle = self.feed / "bundle"
        for name in publish_bundle.CLI_NOTICES + publish_bundle.RUNTIME_NOTICES:
            path = self.bundle / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes((publish_bundle.ROOT / name).read_bytes()
                             if name in publish_bundle.CLI_NOTICES else b"runtime notice")

    def verify(self, expression="AGPL-3.0-only", tool_license=None):
        for package in ("Faber.Cli", "Faber.Cli.linux-x64", "Faber.Sdk"):
            with ZipFile(self.feed / f"{package}.1.0.0.nupkg", "w") as archive:
                license_id = expression if package == "Faber.Sdk" else "AGPL-3.0-only"
                archive.writestr(f"{package}.nuspec",
                                 f'<package xmlns="urn:test"><metadata><license type="expression">'
                                 f'{license_id}</license></metadata></package>')
                for name in publish_bundle.CLI_NOTICES:
                    if package != "Faber.Sdk" or name in publish_bundle.PROJECT_NOTICES:
                        archive.write(self.bundle / name, name)
                if package == "Faber.Cli.linux-x64":
                    for name in publish_bundle.CLI_NOTICES + publish_bundle.RUNTIME_NOTICES:
                        data = (self.bundle / name).read_bytes()
                        if name == "LICENSE" and tool_license is not None:
                            data = tool_license
                        archive.writestr(f"tools/any/linux-x64/{name}", data)
        publish_bundle.verify_licenses(self.feed, "1.0.0", "linux-x64", self.bundle, None)

    def test_matching_bundle_and_packages_pass(self):
        self.verify()

    def test_supercli_notice_covers_both_packages_and_generated_code(self):
        notice = (self.bundle / "licenses/SuperCli-MIT.txt").read_text(encoding="utf-8")
        for component in ("SuperCli 0.2.2", "SuperCli.PluginSdk 0.2.2", "generated code"):
            self.assertIn(component, notice)
        terms = (self.bundle / "licenses/Faber-MIT.txt").read_text(encoding="utf-8").split("\n\n", 2)[2]
        self.assertIn(terms, notice)

    def test_sdk_must_declare_version_three_only(self):
        for expression in ("MIT", "AGPL-3.0-or-later"):
            with self.subTest(expression=expression), self.assertRaisesRegex(
                    RuntimeError, "Faber.Sdk must declare AGPL-3.0-only"):
                self.verify(expression=expression)

    def test_official_agpl_and_historical_mit_are_preserved(self):
        for path, digest in (
            ("LICENSE", "0d96a4ff68ad6d4b6f1f30f713b18d5184912ba8dd389f86aa7710db079abcb0"),
            ("licenses/Faber-MIT.txt", "66bba3372c8c48ba2e1fee2193a62cc63d08589fedfb7d1425d50e2421498fc9"),
        ):
            self.assertEqual(hashlib.sha256((self.bundle / path).read_bytes()).hexdigest(), digest)

    def test_source_notice_identifies_clean_revision_only(self):
        revision = "a" * 40
        with patch.object(publish_bundle, "ROOT", self.feed):
            self.assertIsNone(publish_bundle.clean_revision())
            (self.feed / ".git").touch()
            with patch.object(subprocess, "check_output", side_effect=["", revision + "\n"]):
                self.assertEqual(publish_bundle.clean_revision(), revision)
            with patch.object(subprocess, "check_output", return_value=" M scripts/publish_bundle.py"):
                self.assertIsNone(publish_bundle.clean_revision())
        self.assertIn(f"/archive/{revision}.tar.gz".encode(), publish_bundle.source_notice(revision))
        self.assertIn(b"AGPL-3.0-only", publish_bundle.source_notice(None))
        self.assertNotIn(revision.encode(), publish_bundle.source_notice(None))

    def test_tool_payload_must_match_bundle_even_if_root_license_matches(self):
        with self.assertRaisesRegex(RuntimeError, "does not match bundle: LICENSE"):
            self.verify(tool_license=b"stale")

    def test_empty_runtime_notice_fails_even_when_copies_match(self):
        (self.bundle / "licenses/dotnet/LICENSE.TXT").write_bytes(b"")
        with self.assertRaisesRegex(RuntimeError, "Empty runtime notice"):
            self.verify()


def sharing_violation():
    error = PermissionError("unpacked/faber.exe is still in use")
    error.winerror = 32
    return error


@patch("time.sleep")
class PublishCleanupTests(unittest.TestCase):
    def test_transient_sharing_violation_preserves_build_error_without_rebuilding(self, sleep):
        failure = subprocess.CalledProcessError(1, "dotnet pack")
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        with patch.object(publish_bundle.tempfile, "TemporaryDirectory", return_value=directory), \
                patch.object(directory, "cleanup", side_effect=[sharing_violation(), None]) as cleanup, \
                patch.object(publish_bundle, "run", side_effect=failure) as run:
            with self.assertRaises(subprocess.CalledProcessError) as raised:
                publish_bundle.build(publish_bundle.current_rid(), Path(directory.name), verify=True)
        self.assertIs(raised.exception, failure)
        run.assert_called_once()
        self.assertIn("-p:CopyOutputSymbolsToPublishDirectory=false", run.call_args.args)
        self.assertEqual(cleanup.call_count, 2)
        sleep.assert_called_once()

    def test_cleanup_succeeds_without_a_delay(self, sleep):
        directory = Mock()
        publish_bundle.cleanup_publish_directory(directory)
        directory.cleanup.assert_called_once_with()
        sleep.assert_not_called()

    def test_persistent_sharing_violation_exhausts_short_retries_and_fails(self, sleep):
        directory = Mock()
        failures = [sharing_violation() for _ in range(5)]
        directory.cleanup.side_effect = failures
        with self.assertRaises(PermissionError) as raised:
            publish_bundle.cleanup_publish_directory(directory)
        self.assertIs(raised.exception, failures[-1])
        self.assertEqual(directory.cleanup.call_count, len(failures))
        self.assertAlmostEqual(sum(call.args[0] for call in sleep.call_args_list), 1.5)

    def test_other_permission_errors_are_not_retried(self, sleep):
        denied = PermissionError("access denied")
        denied.winerror = 5
        for failure in (denied, PermissionError(32, "not a Windows sharing violation")):
            with self.subTest(failure=failure):
                directory = Mock()
                directory.cleanup.side_effect = failure
                with self.assertRaises(PermissionError) as raised:
                    publish_bundle.cleanup_publish_directory(directory)
                self.assertIs(raised.exception, failure)
                directory.cleanup.assert_called_once_with()
                sleep.assert_not_called()


if __name__ == "__main__":
    unittest.main()

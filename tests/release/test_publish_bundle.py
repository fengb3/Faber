"""Exercise release packaging checks without building a native bundle."""

from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch
from zipfile import ZipFile

from scripts import publish_bundle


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

    def verify(self, expression="MIT", tool_license=None):
        for package in ("Faber.Cli", "Faber.Cli.linux-x64", "Faber.Sdk"):
            with ZipFile(self.feed / f"{package}.1.0.0.nupkg", "w") as archive:
                license_id = expression if package == "Faber.Sdk" else "MIT"
                archive.writestr(f"{package}.nuspec",
                                 f'<package xmlns="urn:test"><metadata><license type="expression">'
                                 f'{license_id}</license></metadata></package>')
                for name in publish_bundle.CLI_NOTICES:
                    if package != "Faber.Sdk" or name == "LICENSE":
                        archive.write(self.bundle / name, name)
                if package == "Faber.Cli.linux-x64":
                    for name in publish_bundle.CLI_NOTICES + publish_bundle.RUNTIME_NOTICES:
                        data = (self.bundle / name).read_bytes()
                        if name == "LICENSE" and tool_license is not None:
                            data = tool_license
                        archive.writestr(f"tools/any/linux-x64/{name}", data)
        publish_bundle.verify_licenses(self.feed, "1.0.0", "linux-x64", self.bundle)

    def test_matching_bundle_and_packages_pass(self):
        self.verify()

    def test_supercli_notice_covers_both_packages_and_generated_code(self):
        notice = (self.bundle / "licenses/SuperCli-MIT.txt").read_text(encoding="utf-8")
        for component in ("SuperCli 0.2.2", "SuperCli.PluginSdk 0.2.2", "generated code"):
            self.assertIn(component, notice)
        terms = (self.bundle / "LICENSE").read_text(encoding="utf-8").split("\n\n", 2)[2]
        self.assertIn(terms, notice)

    def test_sdk_must_declare_mit(self):
        with self.assertRaisesRegex(RuntimeError, "Faber.Sdk must declare MIT"):
            self.verify(expression="Apache-2.0")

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

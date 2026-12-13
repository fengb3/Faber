"""Exercise temporary publish cleanup without building a native bundle."""

from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch

from scripts import publish_bundle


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

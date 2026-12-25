import io
import socket
import struct
import sys
import unittest
from pathlib import Path
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
from smoke_bundle import HeartbeatRelay, wait_ready


class ReadyTests(unittest.TestCase):
    def test_stage_notifications_do_not_restart_the_deadline(self):
        reader, process = MagicMock(), MagicMock()
        result = reader.submit.return_value.result
        result.side_effect = ["@stage compile\n", "@stage topics\n", TimeoutError()]
        with patch("smoke_bundle.time.monotonic", side_effect=[0, 0, 5, 5, 11, 11]):
            with self.assertRaisesRegex(TimeoutError, "events-a.*topics"):
                wait_ready(reader, process, "events-a")
        self.assertEqual([call.kwargs["timeout"] for call in result.call_args_list], [15, 10, 4])

    def test_only_ready_completes_and_untrusted_output_is_never_logged(self):
        reader, process = MagicMock(), MagicMock()
        result = reader.submit.return_value.result
        for line in ("", "@stage secret", "secret", "subscribed"):
            result.side_effect = ["@stage upgrade\n", line]
            with self.assertRaisesRegex(AssertionError, "events-b.*upgrade") as failure:
                wait_ready(reader, process, "events-b")
            self.assertNotIn("secret", str(failure.exception))
        result.side_effect = ["@stage upgrade\n", "ready\n"]
        wait_ready(reader, process, "events-b")


class RelayTests(unittest.TestCase):
    def exchange(self, outcome):
        relay = HeartbeatRelay.__new__(HeartbeatRelay)
        relay.server = MagicMock(service_port=1)
        relay.connection = MagicMock()
        relay.rfile = io.BytesIO(b"GET /api/v1/events HTTP/1.1\r\n\r\n")
        upstream = MagicMock()
        upstream.recv.side_effect = [outcome]
        with patch("socket.create_connection") as connect, patch("select.select", return_value=([upstream], [], [])):
            connect.return_value.__enter__.return_value = upstream
            relay.handle()
        return relay.connection

    def test_upstream_reset_is_not_converted_into_graceful_eof(self):
        downstream = self.exchange(ConnectionResetError())
        downstream.setsockopt.assert_called_once()
        level, option, linger = downstream.setsockopt.call_args.args
        self.assertEqual((level, option), (socket.SOL_SOCKET, socket.SO_LINGER))
        self.assertEqual(struct.unpack("HH" if sys.platform == "win32" else "ii", linger), (1, 0))
        downstream.close.assert_called_once()

    def test_graceful_eof_remains_graceful(self):
        downstream = self.exchange(b"")
        downstream.setsockopt.assert_not_called()
        downstream.close.assert_not_called()

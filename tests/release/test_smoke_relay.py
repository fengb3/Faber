import io
import socket
import struct
import sys
import unittest
from pathlib import Path
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
from smoke_bundle import HeartbeatRelay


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

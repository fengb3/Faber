"""The media smoke test must detect a real lookup on its isolated PATH."""

import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "plugins"))
from third_party_smoke import install_media_probes


class MediaProbeTests(unittest.TestCase):
    def test_both_tools_leave_evidence_after_calibration(self):
        with tempfile.TemporaryDirectory(prefix="faber probe ") as tmp:
            home = Path(tmp)
            tools = home / "tools"
            tools.mkdir()
            marker = home / "tool-called.log"
            env = dict(os.environ, PATH=str(tools))
            # A renamed POSIX launcher need not implement .NET host tracing.
            if os.name != "nt":
                host = home / "dotnet"
                host.write_text("#!/bin/sh\nexit 1\n", encoding="ascii")
                host.chmod(0o755)
            with patch.dict(os.environ, PATH=str(home) if os.name != "nt" else os.environ["PATH"]):
                install_media_probes(tools, env, marker)
            self.assertFalse(marker.exists())
            for name in ("ffmpeg", "ffplay"):
                tool = tools / (name + ".exe") if os.name == "nt" else name
                subprocess.run([tool, "-version"], cwd=home, env=env, capture_output=True, timeout=10)
                self.assertTrue(marker.read_bytes(), name)
                marker.unlink()

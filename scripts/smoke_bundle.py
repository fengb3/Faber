"""Exercise the installed executable with a disposable home and a loopback printer."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
from urllib.parse import parse_qsl, urlsplit


class Moonraker(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.headers.get("X-Api-Key") != "smoke-key":
            self.send_error(401)
            return
        request = urlsplit(self.path)
        path = request.path
        replies = {
            "/printer/objects/query": {"status": {
                "print_stats": {"state": "printing", "filename": "smoke.gcode",
                                "info": {"current_layer": 12, "total_layer": 24}},
                "display_status": {"progress": self.server.progress}, "heater_bed": {"temperature": 60.0},
                "toolhead": {"extruder": "extruder1"}, "extruder": {"temperature": 210.5},
                "extruder1": {"temperature": 185.0}}},
            "/server/info": {"klippy_state": "ready", "moonraker_version": "test-version",
                             "klippy_connected": True},
            "/printer/objects/list": {"objects": ["print_stats", "display_status", "heater_bed",
                                                   "toolhead", "extruder", "extruder1"]},
        }
        if path not in replies:
            self.send_error(404)
            return
        result = replies[path]
        if path == "/printer/objects/query":
            objects = result["status"]
            result = {"status": {
                obj: {key: value for key, value in objects[obj].items() if not fields or key in fields.split(",")}
                for obj, fields in parse_qsl(request.query, keep_blank_values=True) if obj in objects}}
        data = json.dumps({"result": result}).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        # Tell the client to open a new connection for the toolheads query after the list.
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *_):
        pass


def smoke(cli, home, bundle):
    env = {**os.environ, "FABER_HOME": str(home), "FABER_MOONRAKER_API_KEY": "smoke-key"}
    env.pop("FABER_BAMBU_ACCESS_CODE", None)

    def run(*args, code=0):
        result = subprocess.run([cli, *args], env=env, capture_output=True,
                                encoding="utf-8", errors="replace", timeout=30)
        if result.returncode != code:
            raise AssertionError(f"{args} exited {result.returncode}\n{result.stdout}\n{result.stderr}")
        assert "smoke-key" not in result.stdout + result.stderr
        return result.stdout if code == 0 else result.stderr

    def check_watch_pipe(server):
        args = [cli, "--output", "json", "printer", "watch", "--printerName", "desk"]
        with subprocess.Popen(args, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                              encoding="utf-8", errors="replace") as watch, ThreadPoolExecutor(1) as reader:
            try:
                line = reader.submit(watch.stdout.readline).result(timeout=10)
                assert json.loads(line)["entities"], line
                watch.stdout.close()
                server.progress = 0.6  # Force another frame after the reader disconnects.
                code = watch.wait(timeout=10)
                error = watch.stderr.read()
                assert code == 1 and "监看输出失败" in error, (code, error)
                assert "smoke-key" not in error
            finally:
                if watch.poll() is None:
                    watch.kill()

    def check_camera_help():
        for flags in ((), ("--help",)):
            help_text = run("printer", "camera", *flags)
            assert "snapshot" in help_text and "live" in help_text, help_text
            assert "inspect" in help_text and "--section cameras" in help_text, help_text
            assert not any(line.split()[:1] == ["list"] for line in help_text.splitlines()), help_text
        run("printer", "camera", "list", code=1)
        for action in ("snapshot", "live"):
            help_text = run("printer", "camera", action, "--help")
            assert "H.264 Annex B" in help_text and "--camera" in help_text, help_text
            assert "--printerName" in help_text and "--output" not in help_text, help_text
            if action == "snapshot":
                assert "--save" in help_text and "重定向" in help_text, help_text

    check_camera_help()
    assert "--filament" in run("job", "send", "--help")
    assert "--object-id" in run("job", "skip", "--help")
    assert "printer" in run("--help")
    assert "server-info" in run("moonraker", "--help")
    assert "ams" in run("bambu", "--help")
    assert json.loads(run("printer", "status")) == []
    with ThreadingHTTPServer(("127.0.0.1", 0), Moonraker) as server:
        server.progress = 0.5
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            desk = json.loads(run("printer", "register", "moonraker", "--printerName", "desk", "--host", f"127.0.0.1:{server.server_port}"))
            del env["FABER_MOONRAKER_API_KEY"]
            status = json.loads(run("printer", "status", "--printerName", "desk"))
            assert (status["state"], status["jobName"], status["progressPercent"]) == ("printing", "smoke.gcode", 50)
            assert (status["layer"], status["totalLayers"], status["remainingMinutes"]) == (12, 24, None)
            assert (status["nozzleCelsius"], status["bedCelsius"]) == (210.5, 60)
            assert json.loads(run("printer", "status"))[0]["status"]["printerName"] == "desk"
            assert "不支持打印任务" in run("job", "pause", "--printerName", "desk", code=1)
            inspect = ("printer", "inspect", "--printerName", "desk")
            discovery = json.loads(run(*inspect))
            assert set(discovery) == {"observedAt", "availableSections", "availableSectionsCoverage"}
            assert discovery["availableSections"] == ["status", "toolheads"]
            assert discovery["availableSectionsCoverage"] == "complete"
            details = json.loads(run(*inspect, "--section", "toolheads"))
            assert set(details) == {"observedAt", "sections", "entities", "relations"}
            assert details["sections"] == [{"section": "toolheads", "coverage": "complete"}]
            temperatures = {e["id"]: c["payload"]["celsius"] for e in details["entities"]
                            for c in e["components"] if c["type"] == "faber.temperature"}
            assert temperatures == {"extruder": 210.5, "extruder1": 185.0}
            assert {"from": "toolhead", "kind": "contains", "to": "extruder1"} in details["relations"]
            feeders = json.loads(run(*inspect, "--section", "feeders"))
            assert feeders["sections"] == [{"section": "feeders", "coverage": "unsupported"}]
            cameras = json.loads(run(*inspect, "--section", "cameras"))
            assert cameras["sections"] == [{"section": "cameras", "coverage": "unsupported"}]
            assert cameras["entities"] == [{"id": "printer", "components": []}]
            assert cameras["relations"] == []
            for action in ("snapshot", "live"):
                result = subprocess.run([cli, "printer", "camera", action, "--printerName", "desk"],
                                        env=env, capture_output=True, timeout=30)
                assert result.returncode == 1 and result.stdout == b""
                error = result.stderr.decode("utf-8")
                assert "驱动不支持相机原始数据输出" in error and "smoke-key" not in error, error
            info_args = ("moonraker", "server-info", "--printerName", "desk")
            assert json.loads(run(*info_args)) == {
                "klippyConnected": True, "klippyState": "ready",
                "moonrakerVersion": "test-version", "apiVersion": None}
            markdown = run(*info_args, "--output", "markdown")
            assert markdown.lstrip().startswith("#") and "ready" in markdown, markdown
            assert "test-version" in markdown and "**ApiVersion**: (none)" in markdown, markdown
            if bundle:  # Run against the executable directly so a timeout cannot orphan a launcher's child.
                check_watch_pipe(server)
        finally:
            server.shutdown()
    run("printer", "register", "bambu", "--host", "localhost",
        "--printerName", "other")
    assert "--device-id" in run("printer", "status", "--printerName", "other", code=1)
    for printer, diagnostic in (("desk", "不支持"), ("other", "--device-id")):
        failure = json.loads(run("printer", "set", "--printerName", printer, "--target", "bed",
                                 "--property", "targetCelsius", "--value", "0", code=1))
        assert failure["outcome"] == "notSent" and diagnostic in failure["message"], failure
    assert "--device-id" in run("bambu", "ams", "list", "--printerName", "other", code=1)
    mismatch = run("bambu", "ams", "list", "--printerName", "desk", "--output", "markdown", code=1)
    assert "moonraker/lan" in mismatch and "bambu/lan" in mismatch, mismatch
    if bundle:
        # All changes here are made to the temporary copy of the install.
        moon = bundle / "plugins" / "moonraker"
        user = home / "plugins" / "moonraker"
        user.parent.mkdir()
        shutil.copytree(moon, user)
        conflict = run("--help", code=1)
        assert str(user) in conflict and str(moon) in conflict, conflict
        shutil.rmtree(moon)
        assert "server-info" in run("moonraker", "--help")
        shutil.rmtree(user)
        # Exercise the standalone host as well, with every native driver uninstalled.
        shutil.rmtree(bundle / "plugins" / "bambu")
        check_camera_help()
        assert json.loads(run("printer", "info", "--printerName", "desk"))["name"] == "desk"
        assert "moonraker/lan" in run("printer", "status", "--printerName", "desk", code=1)
        run("printer", "rename", "--printerName", "desk", "--new-name", "old")
        key = desk["id"].replace("-", "")
        credentials = home / "credentials.json"
        assert json.loads(credentials.read_text(encoding="utf-8"))[key] == "smoke-key"
        run("printer", "remove", "--printerName", "old")
        assert [p["name"] for p in json.loads(run("printer", "list"))] == ["other"]
        assert not credentials.exists() or key not in json.loads(credentials.read_text(encoding="utf-8"))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("executable", type=Path)
    parser.add_argument("--bundle", action="store_true",
                        help="also exercise discovery and removal on a private copy of this bundle")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="faber-smoke-") as tmp:
        cli = args.executable.resolve(strict=True)
        # A Windows runner can give Python an 8.3 alias while .NET reports the full path.
        root = Path(tmp).resolve(strict=True)
        bundle = root / "install" if args.bundle else None
        if bundle:
            shutil.copytree(cli.parent, bundle)
            cli = bundle / cli.name
        smoke(cli, root / "home", bundle)
    print("Faber package smoke tests passed.")

"""Exercise the installed executable with a disposable home and a loopback printer."""
import argparse
from concurrent.futures import ThreadPoolExecutor, TimeoutError as FutureTimeout
from http.client import HTTPConnection, RemoteDisconnected
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import select
import shutil
import socketserver
import socket
import struct
import subprocess
import tempfile
import threading
import time
from urllib.parse import parse_qsl, urlsplit


class Moonraker(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.headers.get("X-Api-Key") != "smoke-key":
            self.send_error(401)
            return
        if getattr(self.server, "unreachable", False):
            self.send_error(503)
            return
        request = urlsplit(self.path)
        path = request.path
        if hasattr(self.server, "delay") and path == "/printer/objects/query":
            self.server.waiting.set()
            self.server.delay.wait(timeout=20)
            return
        replies = {
            "/printer/objects/query": {"status": {
                "print_stats": {"state": "printing", "filename": getattr(self.server, "filename", "smoke.gcode"),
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


class HeartbeatRelay(socketserver.StreamRequestHandler):
    """Drop only unsolicited empty client Pongs so they cannot reset Kestrel's idle timer."""
    rbufsize = 0

    def handle(self):
        with socket.create_connection(("127.0.0.1", self.server.service_port), timeout=15) as upstream:
            first = self.rfile.readline(4096)
            upstream.sendall(first)
            events = first.startswith(b"GET /api/v1/events ")
            while True:
                header = self.rfile.readline(4096)
                if not header:
                    return
                upstream.sendall(header)
                if header == b"\r\n":
                    break
            try:
                while True:
                    ready, _, _ = select.select([upstream, self.connection], [], [], 75)
                    if not ready:
                        return
                    for source in ready:
                        if events and source is self.connection:
                            self.forward_frame(upstream)
                        else:
                            try:
                                data = source.recv(16384)
                            except ConnectionResetError:
                                # Preserve an upstream WebSocket abort. Translating it to FIN
                                # can leave the downstream client waiting for a lost FIN on
                                # Windows. Never synthesize a disconnect on a timer.
                                if events and source is upstream:
                                    linger = struct.pack("HH" if os.name == "nt" else "ii", 1, 0)
                                    self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, linger)
                                    self.connection.close()
                                return
                            if not data:
                                return
                            (upstream if source is self.connection else self.connection).sendall(data)
            except ConnectionError:
                pass  # Disconnect and revocation are part of this exercise.

    def forward_frame(self, upstream):
        header = self.read_exact(2)
        size = header[1] & 127
        assert header[1] & 128 and size < 127
        if size == 126:
            extra = self.read_exact(2)
            size = int.from_bytes(extra, "big")
            header += extra
        assert size <= 16384
        body = self.read_exact(size + 4)
        if header[0] == 0x8a:
            if not size:
                return
            self.server.pong.set()
        upstream.sendall(header + body)

    def read_exact(self, size):
        result = bytearray()
        while len(result) < size:
            part = self.rfile.read(size - len(result))
            if not part:
                raise ConnectionResetError()
            result.extend(part)
        return result


def wait_ready(reader, process, name):
    """Keep one 15 s deadline for all stages and never echo unexpected stdout."""
    started = time.monotonic()
    stages = ["wait=0ms"]
    while True:
        elapsed = time.monotonic() - started
        try:
            if elapsed >= 15:
                raise TimeoutError()
            line = reader.submit(process.stdout.readline).result(timeout=15 - elapsed).strip()
        except (FutureTimeout, TimeoutError):
            raise TimeoutError(f"{name} ready timeout at 15s: {', '.join(stages)}") from None
        if line == "ready":
            stages.append(f"ready={round(1000 * (time.monotonic() - started))}ms")
            print(f"{name}: {', '.join(stages)}", flush=True)
            return
        if line not in ("@stage compile", "@stage input", "@stage pair", "@stage topics",
                        "@stage upgrade", "@stage auth", "@stage reply"):
            reason = "unexpected output" if line else "EOF"
            raise AssertionError(f"{name} ready {reason}: {', '.join(stages)}")
        stages.append(f"{line[7:]}={round(1000 * (time.monotonic() - started))}ms")


def check_events(port, env, manage, desk, server):
    """Exercise the X2D acceptance client against two loopback grants when PowerShell is available."""
    if not shutil.which("pwsh"):
        return
    args = ["pwsh", "-NoProfile", "-File", Path(__file__).with_name("serve-check.ps1"),
            "-Server", f"http://127.0.0.1:{port}", "-PrinterId", desk["id"], "-Connection", "-Job", "-TraceReady"]

    def send(process, line):
        process.stdin.write(line + "\n")
        process.stdin.flush()

    def receive(process, expected):
        line = reader.submit(process.stdout.readline).result(timeout=15).strip()
        assert "smoke-key" not in line
        if expected in ("snapshot", "update"):
            event = json.loads(line)
            assert event["type"] == expected, event
            if expected == "snapshot":
                assert event["job"]["result"] is None and event["job"]["jobId"] is None, event
                assert event["connection"] == {"state": "online", "error": None}, event
            elif event["progress"] is None:
                assert event["job"] is None, event
                assert event["connection"] == {"state": "reconnecting", "error": None}, event
            else:
                assert "connection" not in event and "job" not in event
            return event["progress"]
        assert line == expected

    def start(process, name):
        send(process, manage("pair", "--client-name", name)["code"])
        wait_ready(reader, process, name)
        receive(process, "subscribed")
        assert receive(process, "snapshot")["percent"] == 70
        send(process, "h")
        assert json.loads(reader.submit(process.stdout.readline).result(timeout=15)) == {"state": "online", "error": None}

    def exercise(a, b, relay):
        start(a, "events-a")
        start(b, "events-b")
        # The production service sends Ping after 30 s and requires a reply in 10 s.
        started = time.monotonic()
        assert relay.pong.wait(timeout=45), "No solicited Pong while waiting for input"
        time.sleep(max(0, 46 - (time.monotonic() - started)))
        server.progress = 0.75
        send(a, "n")
        send(b, "n")
        progress = receive(a, "update")
        assert progress["percent"] == 75 and receive(b, "update") == progress
        send(a, "u")
        receive(a, "unsubscribed")
        server.progress = 0.8
        send(b, "n")
        assert receive(b, "update")["percent"] == 80
        send(a, "s")
        receive(a, "subscribed")
        assert receive(a, "snapshot")["percent"] == 80
        # Leave an unread update in A's old inbox. It must not survive reconnect.
        server.progress = 0.82
        send(b, "n")
        assert receive(b, "update")["percent"] == 82
        send(a, "d")
        server.progress = 0.85
        send(b, "n")
        assert receive(b, "update")["percent"] == 85
        send(a, "r")
        wait_ready(reader, a, "events-a-reconnect")
        receive(a, "subscribed")
        assert receive(a, "snapshot")["percent"] == 85
        # A failed probe invalidates progress. A recovery snapshot alone cannot
        # satisfy 'n': both clients must keep waiting for the next actual update.
        server.unreachable = True
        for process in (a, b):
            send(process, "f")
            assert receive(process, "update") is None
        server.unreachable = False
        for process in (a, b):
            send(process, "n")
            assert receive(process, "snapshot")["percent"] == 85
        server.progress = 0.88
        for process in (a, b):
            assert receive(process, "update")["percent"] == 88
        client = next(c for c in manage("clients") if c["clientName"] == "events-a")
        assert manage("revoke", "--client-id", client["clientId"])["revoked"]
        assert a.wait(timeout=10) == 1
        error = a.stderr.read()
        assert "验收中断" in error and "smoke-key" not in error
        server.progress = 0.9
        send(b, "n")
        assert receive(b, "update")["percent"] == 90
        send(b, "q")
        assert b.wait(timeout=10) == 0
        print("WebSocket solicited Pong, idle input, recovery, resubscription and revocation passed.")

    options = dict(env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8")
    with socketserver.ThreadingTCPServer(("127.0.0.1", 0), HeartbeatRelay) as relay, ThreadPoolExecutor(1) as reader:
        relay.service_port = port
        relay.pong = threading.Event()
        relay.daemon_threads = True
        threading.Thread(target=relay.serve_forever, daemon=True).start()
        relayed = args.copy()
        relayed[relayed.index("-Server") + 1] = f"http://127.0.0.1:{relay.server_address[1]}"
        with subprocess.Popen(relayed, stderr=subprocess.PIPE, **options) as a, subprocess.Popen(args, **options) as b:
            try:
                exercise(a, b, relay)
            finally:
                for process in (a, b):
                    if process.poll() is None:
                        process.kill()
                relay.shutdown()


def check_service(cli, env, run, desk, server):
    """Run against the native executable on each RID. Never use a proxy or the real registry."""
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]

    def manage(*args):
        started = time.monotonic()
        try:
            return json.loads(run("serve", *args))
        except Exception:
            if args[0] in ("stop", "restart"):
                endpoint = Path(env["FABER_HOME"]) / "serve" / "instance"
                elapsed = round((time.monotonic() - started) * 1000)
                print(f"serve {args[0]} failed after {elapsed}ms, endpoint visible={endpoint.is_file()}", flush=True)
            raise

    def request(path, token=None, body=None, expected=200, method="GET"):
        connection = HTTPConnection("127.0.0.1", port, timeout=12)
        try:
            headers = {"Content-Type": "application/json"}
            if token:
                headers["Authorization"] = "Bearer " + token
            connection.request(method, "/api/v1/" + path, body, headers)
            response = connection.getresponse()
            assert response.getheader("Cache-Control") == "no-store"
            data = response.read().decode()
            assert "smoke-key" not in data and (not token or token not in data)
            assert response.status in (expected if isinstance(expected, tuple) else (expected,)), response.status
            return json.loads(data)
        finally:
            connection.close()

    def exchange(code):
        return request("pair", body=json.dumps({"code": code}), expected=(201, 401), method="POST")

    assert not manage("status")["running"]
    run("serve", "--port", "0", code=1)
    run("serve", "--host", "invalid", code=1)
    # An interrupted previous process can leave a stale endpoint, never authority to signal a PID.
    (Path(env["FABER_HOME"]) / "serve" / "instance").write_bytes(os.urandom(16))
    assert not manage("stop")["running"]
    with subprocess.Popen([cli, "serve", "--foreground", "--port", str(port)], env=env,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE, encoding="utf-8") as foreground:
        try:
            with ThreadPoolExecutor(1) as reader:
                ready = reader.submit(foreground.stdout.readline)
                try:
                    info = json.loads(ready.result(timeout=20))
                except Exception:
                    foreground.kill()
                    raise
            assert info == manage("status") and info["pid"] == foreground.pid
            run("serve", "--port", str(port), code=1)
            assert not manage("stop")["running"]
            assert foreground.wait(timeout=15) == 0
        finally:
            if foreground.poll() is None:
                foreground.kill()

    try:
        info = manage("--host", "127.0.0.1", "--port", str(port))
        assert info == manage("status") and info["port"] == port and info["host"] == "127.0.0.1"
        run("serve", "--foreground", "--port", str(port), code=1)
        assert request("printers", expected=401)["error"]["code"] == "unauthorized"
        assert request("pair", body="{", method="POST", expected=400)["error"]["code"] == "invalid_request"
        code = manage("pair", "--client-name", "phone")["code"]
        with ThreadPoolExecutor(8) as pool:
            responses = list(pool.map(exchange, [code] * 8))
        first, = (item for item in responses if "accessToken" in item)
        assert sum(item.get("error", {}).get("code") == "invalid_pairing_code" for item in responses) == 7
        second = exchange(manage("pair", "--client-name", "tablet")["code"])
        a, b = first["accessToken"], second["accessToken"]
        clients = manage("clients")
        assert clients == [{"clientId": first["clientId"], "clientName": "phone"},
                           {"clientId": second["clientId"], "clientName": "tablet"}]
        assert a != b
        for path in (Path(env["FABER_HOME"]) / "serve").iterdir():
            if path.suffix == ".json":
                data = path.read_text(encoding="utf-8")
                assert not any(value in data for value in (a, b, code, "smoke-key"))
        printer = "printers/" + desk["id"]
        assert request("printers?driver=moonraker", a)["items"] == [desk]
        assert not request("printers?driver=missing", a)["items"]
        assert request(printer, a) == desk
        assert request("printers/desk", a, expected=400)["error"]["code"] == "invalid_request"
        assert request("printers/00000000-0000-0000-0000-000000000000", a,
                       expected=404)["error"]["code"] == "printer_not_found"
        request("printers", a, method="POST", expected=404)
        request("events", a, expected=400)
        request("topics", expected=401)
        request("topics", a, method="POST", expected=404)
        request("topics?printerId=bad", a, expected=400)
        request("topics?printerId=00000000-0000-0000-0000-000000000000", a, expected=404)
        assert request("topics", a) == request("topics?printerId=" + desk["id"], a) == {
            "items": [{"topic": "printer.progress"}, {"topic": "printer.connection"}, {"topic": "printer.job"}, {"topic": "printer.alert"},
                      {"topic": "printer.temperature"}, {"topic": "printer.fans"}, {"topic": "printer.lights"},
                      {"topic": "printer.feeders"}, {"topic": "printer.cameras"}]}
        request(printer + "/connection", expected=401)
        request(printer + "/connection?key=bad", a, expected=400)
        request("printers/00000000-0000-0000-0000-000000000000/connection", a, expected=404)

        def wait_state(path, state, token):
            deadline = time.monotonic() + 12
            while True:
                current = request(path + "/connection", token)
                if current["state"] == state:
                    return current["error"]
                assert time.monotonic() < deadline, (state, current)
                time.sleep(0.1)

        assert wait_state(printer, "online", a) is None
        for key, state in (("wrong-smoke-key", "error"), ("smoke-key", "online")):
            env["FABER_MOONRAKER_API_KEY"] = key
            run("printer", "auth", "set", "--printerName", "desk")
            del env["FABER_MOONRAKER_API_KEY"]
            error = wait_state(printer, state, a)
            if error:
                assert error["code"] == "authenticationFailed"
            else:
                assert state == "online"
        request(printer + "/status", expected=401)
        for percent in (40, 70):
            server.progress = percent / 100
            sample = request(printer + "/status", b)
            assert sample["printerId"] == desk["id"] and sample["progressPercent"] == percent
            assert sample["observedAt"].endswith("Z")
        offline = json.loads(run("printer", "register", "bambu", "--host", "127.0.0.1", "--printerName", "offline"))
        assert offline in request("printers", a)["items"]
        assert wait_state("printers/" + offline["id"], "unconfigured", b) is None
        missing = request("printers/" + offline["id"] + "/status", a, expected=409)
        assert missing["error"]["code"] == "printer_not_configured"
        run("printer", "remove", "--printerName", "offline")
        restarted = manage("restart")
        assert restarted["port"] == port and restarted["pid"] != info["pid"]
        assert request(printer, a) == request(printer, b)
        server.filename = "smoke-key.gcode"
        assert request(printer + "/status", b, expected=503)["error"]["code"] == "printer_unavailable"
        del server.filename
        server.waiting, server.delay = threading.Event(), threading.Event()
        try:
            with ThreadPoolExecutor(1) as pool:
                active = pool.submit(request, printer + "/status", a)
                assert server.waiting.wait(timeout=8)
                assert manage("revoke", "--client-id", first["clientId"])["revoked"]
                try:
                    active.result(timeout=5)
                except (RemoteDisconnected, ConnectionResetError):
                    pass
                else:
                    raise AssertionError("revocation did not interrupt the current request")
            assert request(printer + "/status", b, expected=504)["error"]["code"] == "printer_timeout"
        finally:
            server.delay.set()
            del server.delay
        assert request(printer, a, expected=401)["error"]["code"] == "unauthorized"
        assert request(printer + "/status", b)["progressPercent"] == 70
        assert manage("clients") == clients[1:]
        # Reset the monitor independently of when it happened to see the rejected report and the delay.
        manage("restart")
        assert wait_state(printer, "online", b) is None
        check_events(port, env, manage, desk, server)
        server.shutdown()
        server.server_close()
        assert request("printers", b)["items"] == [desk]
        error = request(printer + "/status", b, expected=503)
        assert error["error"]["code"] == "printer_unavailable" and desk["host"] not in str(error)
    finally:
        assert not manage("stop")["running"]
    assert not manage("status")["running"]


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
                check_service(cli, env, run, desk, server)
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


def smoke_core(cli, home):
    env = {**os.environ, "FABER_HOME": str(home)}
    env.pop("FABER_PLUGIN_SOURCE", None)

    def run(*args, code=0):
        result = subprocess.run([cli, *args], env=env, stdin=subprocess.DEVNULL,
                                capture_output=True, encoding="utf-8", timeout=30)
        assert result.returncode == code, (args, result.returncode, result.stdout, result.stderr)
        return result.stdout

    help_text = run("--help")
    assert "printer" in help_text and "plugin" in help_text
    assert "bambu" not in help_text and "moonraker" not in help_text
    assert json.loads(run("printer", "status")) == []
    assert json.loads(run("plugin", "list", "--output", "json")) == {"action": "list", "plugins": [], "error": None}
    assert json.loads(run("plugin", "search", code=1))["error"]["code"] == "source_required"
    run("printer", "register", "bambu", code=1)
    assert not (home / "plugins").exists()


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("executable", type=Path)
    parser.add_argument("--bundle", action="store_true",
                        help="also exercise discovery and removal on a private copy of this bundle")
    parser.add_argument("--core", action="store_true", help="verify a driver-free installation")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="faber-smoke-") as tmp:
        cli = args.executable.resolve(strict=True)
        # A Windows runner can give Python an 8.3 alias while .NET reports the full path.
        root = Path(tmp).resolve(strict=True)
        bundle = root / "install" if args.bundle else None
        if bundle:
            shutil.copytree(cli.parent, bundle)
            cli = bundle / cli.name
        if args.core:
            smoke_core(cli, root / "home")
        else:
            smoke(cli, root / "home", bundle)
    print("Faber package smoke tests passed.")

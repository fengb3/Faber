"""Check native service isolation and optional pre-probe compatibility on loopback."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import zipfile


class Printer(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        self.server.requests.append(self.headers.get("X-Api-Key") == self.server.expected)
        if self.server.mode == "close":
            self.close_connection = True
            return
        if self.server.mode in ("503", "401"):
            self.send_error(int(self.server.mode))
            return
        self.send_response(200)
        self.end_headers()
        self.wfile.write(b'{"result":{"status":{"print_stats":{"state":"printing"}}}}')


def exercise(archive, foreground, legacy=None, mode=None):
    with ExitStack() as stack:
        root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        bundle = root / "bundle"
        with zipfile.ZipFile(archive) as package:
            package.extractall(bundle)
        if legacy:
            shutil.rmtree(bundle / "plugins" / "moonraker")
            with zipfile.ZipFile(legacy) as package:
                package.extractall(bundle, [p for p in package.namelist() if p.startswith("plugins/moonraker/")])
        cli = bundle / ("faber.exe" if os.name == "nt" else "faber")
        cli.chmod(0o700)
        env = dict(os.environ, FABER_HOME=str(root / "home"))
        key = "FABER_MOONRAKER_API_KEY"
        env.pop(key, None)
        env.pop("FABER_BAMBU_ACCESS_CODE", None)

        def run(*args, credential=None):
            settings = {**env, key: credential} if credential else env
            result = subprocess.run([cli, *args], env=settings, capture_output=True, timeout=20)
            assert result.returncode == 0, args[:2]
            return json.loads(result.stdout)

        def add(name, server, credential=None):
            server.expected = credential
            registration = run("printer", "register", "moonraker", "--printerName", name,
                               "--host", f"127.0.0.1:{server.server_port}", credential=credential)
            return "printers/" + registration["id"]

        def printer():
            server = stack.enter_context(ThreadingHTTPServer(("127.0.0.1", 0), Printer))
            server.requests, server.mode, server.expected = [], "ok", None
            threading.Thread(target=server.serve_forever, daemon=True).start()
            stack.callback(server.shutdown)
            return server

        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        token = None

        def query(path, body=None):
            connection = HTTPConnection("127.0.0.1", port, timeout=12)
            try:
                headers = {"Content-Type": "application/json"}
                if token:
                    headers["Authorization"] = "Bearer " + token
                connection.request("GET" if body is None else "POST", "/api/v1/" + path, body, headers)
                response = connection.getresponse()
                assert response.status in (200, 201), response.status
                return json.loads(response.read())
            finally:
                connection.close()

        def wait(path, expected, timeout=10):
            end = time.monotonic() + timeout
            while True:
                state = query(path + "/connection")["state"]
                if state == expected:
                    return
                assert state != "error" and time.monotonic() < end, (expected, state)
                time.sleep(0.2)

        first, second, third = printer(), printer(), printer()
        if not legacy:
            add("local", second)
            second.expected = "ambient-test"
            run("printer", "status", "--printerName", "local", credential=second.expected)
            assert second.requests and all(second.requests), "explicit CLI fallback"
            run("printer", "remove", "--printerName", "local")
            second.requests.clear()
        path = add("desk", first, "bound-test")
        args = ["serve", "--host", "127.0.0.1", "--port", str(port)]
        if foreground:
            process = stack.enter_context(subprocess.Popen([cli, *args, "--foreground"],
                                          env={**env, key: "ambient-test"}, stdout=subprocess.PIPE,
                                          stderr=subprocess.DEVNULL))
            stack.callback(lambda: process.kill() if process.poll() is None else None)
            with ThreadPoolExecutor(1) as pool:
                try:
                    assert json.loads(pool.submit(process.stdout.readline).result(timeout=20))["port"] == port
                except Exception:
                    process.kill()
                    raise
        else:
            run(*args, credential="ambient-test")
        stack.callback(run, "serve", "stop")
        code = run("serve", "pair", "--client-name", "loopback")["code"]
        token = query("pair", json.dumps({"code": code}))["accessToken"]
        wait(path, "online")
        if legacy:
            first.mode = mode
            initial = len(first.requests)
            wait(path, "reconnecting")
            wait(path, "offline", 35)
            assert len(first.requests) >= initial + 3
            first.mode = "ok"
            wait(path, "online", 36)
        else:
            other = add("guest", second)
            wait(other, "online")
            query(other + "/status")
            assert len(second.requests) >= 2 and all(second.requests), "unbound registration"
            run("printer", "connection", "set", "--printerName", "desk", "--via", "lan",
                "--host", f"127.0.0.1:{third.server_port}")
            wait(path, "online")
            query(path + "/status")
            assert len(third.requests) >= 2 and all(third.requests), "changed endpoint"
            third.expected = "rotated-test"
            run("printer", "auth", "set", "--printerName", "desk", credential=third.expected)
            query(path + "/status")
            assert third.requests[-1], "rotated key"
            # A classified failure must not follow the legacy retry policy.
            second.mode = "401"
            wait(other, "error")
            assert query(other + "/connection")["error"]["code"] == "authenticationFailed"
            count = len(second.requests)
            time.sleep(3)
            assert len(second.requests) == count, "unexpected authentication retry"
            run("printer", "remove", "--printerName", "desk")
            third.requests.clear()
            again = add("desk", third)
            assert again != path
            wait(again, "online")
            query(again + "/status")
            assert len(third.requests) >= 2 and all(third.requests), "new registration"
        assert first.requests and all(first.requests), "bound key"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--legacy", type=Path, help="0.3.1 zip for the same RID")
    options = parser.parse_args()
    with ThreadPoolExecutor(4) as pool:
        checks = {name: pool.submit(exercise, options.archive, foreground)
                  for name, foreground in (("foreground", True), ("background", False))}
        if options.legacy:
            for mode in ("close", "503"):
                checks[mode] = pool.submit(exercise, options.archive, True, options.legacy, mode)
        failures = []
        for name, check in checks.items():
            if check.exception():
                failures.append(check.exception())
            print(name, "FAILED" if check.exception() else "passed", flush=True)
        if failures:
            raise ExceptionGroup("native service checks", failures)

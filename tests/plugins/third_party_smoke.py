"""Exercise a separately packaged driver and its registration command on a published host."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import tempfile
import time

MISSING_STREAM = "当前驱动不支持相机原始数据输出，请更新驱动。"


def key_frame(lens):
    return bytes.fromhex("000000016764ff00000168ce000001658800ff") + bytes([lens])


def verify_pipe(args, options, prefix, stop, code, message=""):
    flags = 0
    if stop == "cancel" and os.name == "nt":
        # CTRL_BREAK can target just this child group. Headless runners may have no console.
        import ctypes
        kernel32 = ctypes.windll.kernel32
        if not kernel32.GetConsoleProcessList((ctypes.c_ulong * 1)(), 1):
            if not kernel32.AllocConsole():
                raise ctypes.WinError()
        flags = subprocess.CREATE_NEW_PROCESS_GROUP

    with subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                          creationflags=flags, **options) as process, ThreadPoolExecutor(1) as reader:
        try:
            actual = reader.submit(process.stdout.read, len(prefix)).result(timeout=15)
            started = time.monotonic()
            assert actual == prefix, (args, stop, actual)
            if stop == "close":
                process.stdout.close()
            elif stop == "cancel":
                process.send_signal(signal.CTRL_BREAK_EVENT if os.name == "nt" else signal.SIGINT)
            # For a stalled or cancelled receiver, leave the pipe open without draining it.
            result = process.wait(timeout=30 if stop == "stall" else 10)
            if stop == "stall":
                # Allow two seconds for scheduling between the start of the write and the prefix read.
                assert time.monotonic() - started >= 18, "Expected the 20-second frame write timeout"
            error = process.stderr.read().decode("utf-8")
            assert result == code, (args, stop, result, error)
            assert (message in error if message else not error), (args, stop, error)
            assert options["env"]["FABER_FIXTURE_KEY"] not in error
            assert "fixture-cleanup-diagnostic" not in error
        finally:
            if process.poll() is None:
                process.kill()


def install_media_probes(tools, env, marker):
    if os.name == "nt":
        env.update(DOTNET_HOST_TRACE="1", DOTNET_HOST_TRACEFILE=str(marker))
    else:
        env["FABER_MEDIA_PROBE_LOG"] = str(marker)
    for name in ("ffmpeg", "ffplay"):
        if os.name == "nt":
            # Windows needs an executable for direct process launches.
            probe = tools / (name + ".exe")
            shutil.copy2(shutil.which("dotnet"), probe)
        else:
            # A renamed dotnet launcher on PATH may not implement .NET 10 tracing.
            probe = tools / name
            probe.write_text('#!/bin/sh\nprintf "%s\\n" "$0" >> "$FABER_MEDIA_PROBE_LOG"\n', encoding="ascii")
            probe.chmod(0o755)
        # Prove that each tool records a launch before checking that Faber never calls it.
        result = subprocess.run([probe], env=env, capture_output=True, timeout=10)
        if not marker.is_file() or not marker.stat().st_size:
            raise RuntimeError(f"{name} probe failed to record startup (exit {result.returncode})")
        marker.unlink()


def verify_camera(cli, home, env, data, legacy):
    tools = home / "tools"
    work = home / "media"
    tools.mkdir()
    work.mkdir()
    marker = home / "tool-called.log"
    options = dict(cwd=work, env=dict(env, PATH=str(tools)))

    def command(name, action, *flags):
        return [cli, "printer", "camera", action, "--printerName", name, *flags]

    def denied(name, action, message, *flags):
        result = subprocess.run(command(name, action, *flags), **options, capture_output=True, timeout=30)
        error = result.stderr.decode("utf-8")
        assert result.returncode == 1 and result.stdout == b"", (name, action, result.returncode)
        assert message in error and env["FABER_FIXTURE_KEY"] not in error, error

    def allowed(name, action, lens=None):
        flags = () if lens is None else ("--camera", f"cameras/{lens}")
        args = command(name, action, *flags)
        expected = key_frame(lens or 4)
        if action == "live":
            expected += bytes.fromhex("000001418002fe000001418003fe")
            verify_pipe(args, options, expected, "close", 0)
        else:
            if name == "large":
                expected = expected.ljust(8 * 1024 * 1024, b"\xff")
            result = subprocess.run(args, **options, capture_output=True, timeout=30)
            assert result.returncode == 0, (name, result.returncode, result.stderr.decode("utf-8"))
            assert result.stdout == expected and result.stderr == b"", (name, len(result.stdout))

    if not legacy:
        for action in ("snapshot", "live"):
            allowed("alpha", action)  # Empty PATH directory, default lens.
            denied("alpha", action, "未找到镜头", "--camera", "cameras/6")
            denied("alpha", action, "完整镜头 ID", "--camera", "Cameras/5")
            denied("alpha", action, "移除 --output", "--output", "json")
        denied("alpha", "snapshot", "重定向", "--save", "capture.jpg")
        data("printer", "register", "fixture", "--printerName", "large", "--host", "large.local")
        allowed("large", "snapshot")
        # 8 MiB cannot fit in the pipe. Close or stop reading during the first frame.
        for action in ("snapshot", "live"):
            verify_pipe(command("large", action), options, key_frame(4), "close", 1, "相机输出失败")
        verify_pipe(command("large", "live"), options, key_frame(4), "cancel", 130)
        verify_pipe(command("large", "live"), options, key_frame(4), "stall", 1, "相机输出写入超时")
        data("printer", "remove", "--printerName", "large")
        # A plugin can report a source failure during disposal if the reader closes before another call.
        data("printer", "register", "fixture", "--printerName", "cleanup", "--host", "cleanup.local")
        verify_pipe(command("cleanup", "live"), options, key_frame(4), "close", 1, "清理资源失败")
        data("printer", "remove", "--printerName", "cleanup")

    install_media_probes(tools, options["env"], marker)
    for action in ("snapshot", "live"):
        if legacy:
            denied("alpha", action, MISSING_STREAM)
        else:
            # A distinct non-current lens catches a dropped explicit selection.
            allowed("alpha", action, lens=5)

    cases = [
        ("office", "no-camera.local", "complete", None, "打印机 office 不支持相机功能。"),
        ("unknown", "unknown.local", "partial", None, "无法确认打印机 unknown 的相机能力"),
        ("closed", "closed.local", "complete", (False, False), "局域网实况已关闭"),
        ("photo", "photo.local", "complete", (True, False), "不支持实况"),
        ("video", "video.local", "complete", (False, True), "不支持截图"),
    ]
    for name, host, coverage, permissions, message in cases:
        data("printer", "register", "fixture", "--printerName", name, "--host", host)
        inspect = ("printer", "inspect", "--printerName", name)
        discovery = data(*inspect)
        assert ("cameras" in discovery["availableSections"]) == (permissions is not None), discovery
        assert discovery["availableSectionsCoverage"] == coverage
        details = data(*inspect, "--section", "cameras")
        assert details["sections"] == [{"section": "cameras", "coverage": coverage}]
        if permissions is None:
            assert details["entities"] == [{"id": "printer", "components": []}]
            assert details["relations"] == []
        else:
            current = next(entity for entity in details["entities"] if entity["id"] == "cameras/4")
            camera = current["components"][0]["payload"]
            expected = (False, False) if legacy else permissions
            assert (camera["snapshot"], camera["live"]) == expected and message in camera["reason"]
            assert (MISSING_STREAM in camera["reason"]) == (legacy and any(permissions))

        for action, permitted in zip(("snapshot", "live"), permissions or (False, False)):
            if legacy:
                denied(name, action, MISSING_STREAM)
            elif permitted:
                allowed(name, action)
            else:
                denied(name, action, message)
        data("printer", "remove", "--printerName", name)
    assert not marker.exists()
    assert not list(work.iterdir())


def verify_jobs(home, data, run, legacy):
    source = home / "parts.sim"
    source.write_text("simulated slice", encoding="utf-8")
    send = ["job", "send", "--file", str(source)]
    mapping = ["--print", "--plate", "2", "--filament", "1=slot-a", "--filament", "2=slot-b"]
    receipt = data(*send, "--printerName", "alpha")
    assert set(receipt) == {"success", "jobId", "deviceTaskId"} and receipt["success"] and receipt["deviceTaskId"] is None
    if legacy:
        result = run(*send, "--printerName", "alpha", *mapping, code=1)
        assert "不支持打印任务" in result.stderr and json.loads(result.stdout)["success"] is False
        return
    data("job", "defaults", "--printerName", "alpha", "--storage", "card", "--option", "mode=b", "--option", "speed=1")
    alpha = data(*send, "--printerName", "alpha", *mapping, "--option", "speed=4")
    beta = data(*send, "--printerName", "beta", *mapping)
    assert alpha["deviceTaskId"] == beta["deviceTaskId"] == "701"
    assert len({alpha["jobId"], beta["jobId"], receipt["jobId"]}) == 3
    denied = run(*send, "--printerName", "alpha", *mapping, code=1)
    assert "文件已存储" in denied.stderr and json.loads(denied.stdout)["success"] is False
    stale = run(*send, "--printerName", "beta", *mapping, "--option", "speed=3", code=1)
    assert "speed" in stale.stderr and "存储目标" not in stale.stderr
    absent = run(*send, "--printerName", "beta", "--storage", "card", code=1)
    assert "未插入" in absent.stderr
    assert "不支持" in run("job", "skip", "--printerName", "alpha", "--object-id", "2", code=1).stderr
    assert "没有正在打印的任务，操作不了" in run("job", "pause", "--printerName", "beta", code=1).stderr


def verify(cli: Path, fixture: Path, legacy=False):
    with tempfile.TemporaryDirectory(prefix="faber-third-party-") as temp:
        home = Path(temp).resolve(strict=True)
        env = dict(os.environ, FABER_HOME=str(home))
        env.pop("FABER_FIXTURE_KEY", None)
        plugin = home / "plugins" / "fixture"

        def run(*args, code=0):
            found = subprocess.run([str(cli), *args], env=env, capture_output=True,
                                   text=True, encoding="utf-8", timeout=30)
            assert found.returncode == code, (args, found.returncode, found.stderr, found.stdout)
            return found

        def data(*args, code=0):
            return json.loads(run(*args, code=code).stdout)

        assert data("printer", "status") == []
        assert "fixture" not in run("printer", "register", "fixture", "--help", code=1).stdout
        shutil.copytree(fixture, plugin)
        manifest = json.loads((plugin / "StatusPlugin.supercli.json").read_text(encoding="utf-8"))
        services = {s["contractId"] for s in manifest["exports"] if s["key"] == "fixture/lan"}
        assert "Faber.Sdk::Faber.Sdk.IPrinterCameraDriver" in services
        assert ("Faber.Sdk::Faber.Sdk.IPrinterCameraStreamDriver" in services) == (not legacy)
        assert ("Faber.Sdk::Faber.Sdk.IPrinterControlDriver" in services) == (not legacy)
        assert "fixture" in run("printer", "register", "--help").stdout
        for name, host in [("beta", "second.local"), ("alpha", "first.local")]:
            data("printer", "register", "fixture",
                 "--printerName", name, "--host", host)
        verify_jobs(home, data, run, legacy)
        fleet = data("printer", "status")
        assert [(r["printerName"], r["status"]["jobName"], r["error"]) for r in fleet] == [
            ("alpha", "first.local", None), ("beta", "second.local", None)]
        data("printer", "register", "fixture",
             "--printerName", "slow", "--host", "timeout.local")
        mixed = data("printer", "status", code=1)
        assert mixed[0]["status"]["jobName"] == "first.local" and mixed[1]["error"] is None
        assert mixed[2]["error"]["code"] == "query_failed"
        assert "取消" not in run("printer", "status", "--printerName", "slow", code=1).stderr
        data("printer", "remove", "--printerName", "slow")
        data("printer", "register", "fixture",
             "--printerName", "broken", "--host", "malformed.local")
        malformed = data("printer", "status", code=1)
        assert malformed[0]["error"] is None and malformed[1]["error"] is None
        assert malformed[2]["error"]["code"] == "query_failed"
        data("printer", "remove", "--printerName", "broken")
        for endpoint in ("cleanup.local", "read-and-cleanup.local"):
            data("printer", "register", "fixture", "--printerName", "cleanup", "--host", endpoint)
            single = run("printer", "status", "--printerName", "cleanup", code=1)
            assert single.stderr.strip() and not single.stdout
            assert "fixture-cleanup-diagnostic" not in single.stderr
            fleet = run("printer", "status", code=1)
            assert "fixture-cleanup-diagnostic" not in fleet.stdout + fleet.stderr
            rows = {r["printerName"]: r for r in json.loads(fleet.stdout)}
            assert rows["cleanup"]["error"]["code"] == "query_failed"
            assert rows["alpha"]["status"]["jobName"] == "first.local"
            assert rows["beta"]["status"]["jobName"] == "second.local"
            data("printer", "remove", "--printerName", "cleanup")
        env["FABER_FIXTURE_KEY"] = "fixture-key-do-not-print"
        data("printer", "register", "fixture",
             "--printerName", "leaky", "--host", "leak.local")
        assert env["FABER_FIXTURE_KEY"] not in run("printer", "status", "--printerName", "leaky", code=1).stderr
        assert env["FABER_FIXTURE_KEY"] not in run("printer", "status", code=1).stdout
        data("printer", "remove", "--printerName", "leaky")
        registry = home / "printers.json"
        rows = json.loads(registry.read_text(encoding="utf-8"))
        rows.append({"id": "de210e0e-b0dc-49b2-9f08-a3ceb32741c1", "name": "gone",
                     "driver": "uninstalled", "via": "lan", "host": "unused.local"})
        registry.write_text(json.dumps(rows), encoding="utf-8")
        partial = data("printer", "status", code=1)
        assert partial[0]["status"]["jobName"] == "first.local"
        assert partial[1]["status"]["jobName"] == "second.local"
        assert partial[2]["printerName"] == "gone" and partial[2]["error"]["code"] == "driver_unavailable"
        data("printer", "remove", "--printerName", "gone")
        inspect = ("printer", "inspect", "--printerName", "alpha")
        discovery = data(*inspect)
        assert set(discovery) == {"observedAt", "availableSections", "availableSectionsCoverage"}
        assert discovery["availableSections"] == ["status", "fixture.channel", "cameras", "storage"] + ([] if legacy else ["print-options"]), discovery
        assert discovery["availableSectionsCoverage"] == "complete"
        details = data(*inspect, "--section", "fixture.channel")
        assert set(details) == {"observedAt", "sections", "entities", "relations"}
        assert details["sections"] == [{"section": "fixture.channel", "coverage": "complete"}]
        vendor, *controls = details["entities"][0]["components"]
        assert vendor == {"type": "fixture.vendor", "schemaVersion": 17, "payload": {"celsius": 33.5}}
        setting = ("printer", "set", "--printerName", "alpha", "--target", "printer",
                   "--property", "level", "--value", "2")
        if legacy:
            assert not controls
            assert json.loads(run(*setting, code=1).stderr)["outcome"] == "notSent"
        else:
            control, = controls
            assert control["type"] == "faber.controls" and control["schemaVersion"] == 1
            assert control["payload"]["properties"][0]["maximum"] == 3
            assert control["payload"]["actions"][0]["argument"] == "count"
            accepted = data(*setting)
            assert accepted["outcome"] == "accepted" and accepted["readback"]["matches"] is True
            assert accepted["readback"]["actual"] == "2"
            denied = run("printer", "invoke", "--printerName", "beta", "--target", "printer",
                         "--action", "pulse", "--arg", "count=1", code=1)
            assert not denied.stdout and env["FABER_FIXTURE_KEY"] not in denied.stderr
            result = json.loads(denied.stderr)
            assert result["outcome"] == "rejected" and result["command"] == "pulse"
            assert result["fields"][0] == {"name": "errno", "value": "-42"}
        cameras = data(*inspect, "--section", "cameras")
        assert cameras["sections"] == [{"section": "cameras", "coverage": "complete"}]
        assert cameras["relations"] == [{"from": "printer", "kind": "contains", "to": f"cameras/{n}"}
                                        for n in (4, 5)]
        assert cameras["entities"][0] == {"id": "printer", "components": []}
        lenses = {lens["id"]: lens["components"] for lens in cameras["entities"][1:]}
        assert set(lenses) == {"cameras/4", "cameras/5"}
        for identifier, components in lenses.items():
            assert components == [{"type": "faber.camera", "schemaVersion": 1, "payload": {
                "name": None, "resolution": None, "current": identifier == "cameras/4",
                "available": True, "snapshot": not legacy, "live": not legacy,
                "reason": MISSING_STREAM if legacy else None}}]
        verify_camera(cli, home, env, data, legacy)

        watch = run("printer", "watch", "--printerName", "beta", "--output", "json", code=1)
        assert "断开" in watch.stderr, watch.stderr
        events = [json.loads(line) for line in watch.stdout.splitlines()]
        assert len(events) == 2, events
        for progress, event in enumerate(events, start=1):
            assert set(event) == {"observedAt", "sections", "entities", "relations"}
            assert event["sections"] == [{"section": "status", "coverage": "complete"},
                                         {"section": "temperatures", "coverage": "unsupported"},
                                         {"section": "errors", "coverage": "unsupported"}]
            root, = event["entities"]
            assert root["id"] == "printer" and not event["relations"]
            component, = root["components"]
            assert component["type"] == "faber.print-status"
            assert component["payload"]["jobName"] == "second.local"
            assert component["payload"]["progressPercent"] == progress

        duplicate = home / "plugins" / "duplicate"
        shutil.copytree(plugin, duplicate)
        error = run("printer", "list", code=1).stderr
        assert "fixture/lan" in error and str(plugin) in error and str(duplicate) in error, error
        shutil.rmtree(duplicate)
        shutil.rmtree(plugin)
        assert "fixture" not in run("printer", "register", "fixture", "--help", code=1).stdout
        result = data("printer", "status", code=1)
        assert all(row["status"] is None and row["error"]["code"] == "driver_unavailable" for row in result)
        data("printer", "rename", "--printerName", "alpha", "--new-name", "old")
        data("printer", "remove", "--printerName", "beta")
        assert [r["name"] for r in data("printer", "list")] == ["old"]
        shutil.copytree(fixture, plugin)
        assert data("printer", "status", "--printerName", "old")["jobName"] == "first.local"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cli", type=Path)
    parser.add_argument("fixture", type=Path)
    parser.add_argument("legacy_fixture", type=Path)
    args = parser.parse_args()
    verify(args.cli.resolve(), args.fixture.resolve())
    print("Raw camera bytes, 8 MiB transport, closed, cancelled and stalled pipes passed.")
    verify(args.cli.resolve(), args.legacy_fixture.resolve(), legacy=True)
    print("Legacy camera service queries and raw media rejection passed.")
    print("Third-party driver installation, scope isolation, conflict, removal and restoration passed.")

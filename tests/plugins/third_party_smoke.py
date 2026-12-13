"""Exercise a separately packaged driver and its registration command on a published host."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile


def verify_camera_limits(home, run, data):
    output = home / "camera-errors"
    output.mkdir()

    def denied(name, action, message, *flags):
        save = ("--save", str(output / "capture.jpg")) if action == "snapshot" else ()
        result = run("printer", "camera", action, "--printerName", name, *save, *flags, code=1)
        assert not result.stdout, result.stdout
        assert message in result.stderr, result.stderr
        assert not list(output.iterdir())

    for action in ("snapshot", "live"):
        denied("alpha", action, "未找到镜头", "--camera", "Cameras/5")

    cases = [
        ("office", "no-camera.local", "complete", None, "打印机 office 不支持相机功能。"),
        ("unknown", "unknown.local", "partial", None, "无法确认打印机 unknown 的相机能力"),
        ("closed", "closed.local", "complete", (False, False), "局域网实况已关闭"),
        ("photo", "photo.local", "complete", (True, False), "不支持实况"),
        ("video", "video.local", "complete", (False, True), "不支持截图"),
    ]
    for name, host, coverage, allowed, message in cases:
        data("printer", "register", "fixture", "--printerName", name, "--host", host)
        inspect = ("printer", "inspect", "--printerName", name)
        discovery = data(*inspect)
        assert ("cameras" in discovery["availableSections"]) == (allowed is not None), discovery
        assert discovery["availableSectionsCoverage"] == coverage
        details = data(*inspect, "--section", "cameras")
        assert details["sections"] == [{"section": "cameras", "coverage": coverage}]
        if allowed is None:
            assert details["entities"] == [{"id": "printer", "components": []}]
            assert details["relations"] == []
        else:
            current = next(entity for entity in details["entities"] if entity["id"] == "cameras/4")
            camera = current["components"][0]["payload"]
            assert (camera["snapshot"], camera["live"]) == allowed and message in camera["reason"]

        for action, permitted in zip(("snapshot", "live"), allowed or (False, False)):
            if not permitted:
                denied(name, action, message)
            elif action == "snapshot":
                photo = home / "permitted.jpg"
                result = data("printer", "camera", action, "--printerName", name, "--save", str(photo))
                assert result["cameraId"] == "cameras/4" and photo.is_file()
            else:
                assert not run("printer", "camera", action, "--printerName", name).stdout
        data("printer", "remove", "--printerName", name)


def verify(cli: Path, fixture: Path):
    with tempfile.TemporaryDirectory(prefix="faber-third-party-") as temp:
        home = Path(temp).resolve(strict=True)
        env = dict(os.environ, FABER_HOME=str(home))
        plugin = home / "plugins" / "fixture"

        def run(*args, code=0):
            found = subprocess.run([str(cli), *args], env=env, capture_output=True,
                                   text=True, encoding="utf-8", timeout=30)
            assert found.returncode == code, (args, found.returncode, found.stderr, found.stdout)
            return found

        def data(*args, code=0):
            return json.loads(run(*args, code=code).stdout)

        assert data("printer", "status") == []
        assert "fixture" not in run("printer", "register", "--help").stdout
        shutil.copytree(fixture, plugin)
        assert "fixture" in run("printer", "register", "--help").stdout
        for name, host in [("beta", "second.local"), ("alpha", "first.local")]:
            data("printer", "register", "fixture",
                 "--printerName", name, "--host", host)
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
        assert discovery["availableSections"] == ["status", "fixture.channel", "cameras"], discovery
        assert discovery["availableSectionsCoverage"] == "complete"
        details = data(*inspect, "--section", "fixture.channel")
        assert set(details) == {"observedAt", "sections", "entities", "relations"}
        assert details["sections"] == [{"section": "fixture.channel", "coverage": "complete"}]
        assert details["entities"][0]["components"] == [
            {"type": "fixture.vendor", "schemaVersion": 17, "payload": {"celsius": 33.5}}]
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
                "available": True, "snapshot": True, "live": True, "reason": None}}]
        # The non-current lens distinguishes an explicit selection from a dropped argument.
        for identifier, flags in (("cameras/4", ()), ("cameras/5", ("--camera", "cameras/5"))):
            photo = home / f"camera-{identifier[-1]}.jpg"
            result = data("printer", "camera", "snapshot", "--printerName", "alpha", "--save", str(photo), *flags)
            assert set(result) == {"cameraId", "observedAt", "save"}
            assert result["cameraId"] == identifier and result["observedAt"] and result["save"] == str(photo)
            assert photo.read_bytes() == bytes.fromhex("ffd8ffe00001ffd9")
        live = ("printer", "camera", "live", "--printerName", "alpha")
        assert not run(*live, "--camera", "cameras/5").stdout
        verify_camera_limits(home, run, data)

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
        assert "fixture" not in run("printer", "register", "--help").stdout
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
    args = parser.parse_args()
    verify(args.cli.resolve(), args.fixture.resolve())
    print("Third-party driver installation, scope isolation, conflict, removal and restoration passed.")

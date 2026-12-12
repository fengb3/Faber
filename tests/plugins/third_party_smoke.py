"""Exercise a separately packaged driver and its registration command on a published host."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile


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
        assert discovery["availableSections"] == ["status", "fixture.channel"]
        assert discovery["availableSectionsCoverage"] == "complete"
        details = data(*inspect, "--section", "fixture.channel")
        assert set(details) == {"observedAt", "sections", "entities", "relations"}
        assert details["sections"] == [{"section": "fixture.channel", "coverage": "complete"}]
        assert details["entities"][0]["components"] == [
            {"type": "fixture.vendor", "schemaVersion": 17, "payload": {"celsius": 33.5}}]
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

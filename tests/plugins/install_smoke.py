"""Exercise local plugin install and migration with the real CLI and synthetic data."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import select
import shutil
import socket
import subprocess
import tempfile
import threading
from zipfile import ZipFile

from scripts.publish_bundle import current_rid
from scripts.smoke_bundle import Moonraker, ThreadingHTTPServer


@contextmanager
def moonraker():
    with ThreadingHTTPServer(("127.0.0.1", 0), Moonraker) as server:
        server.progress = 0.5
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield f"127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            worker.join()


@contextmanager
def foreground_service(command, env, cli):
    with socket.socket() as reserve:
        reserve.bind(("127.0.0.1", 0))
        port = reserve.getsockname()[1]
    with subprocess.Popen([*command, "serve", "--foreground", "--host", "127.0.0.1", "--port", str(port)],
                          env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, encoding="utf-8") as service:
        try:
            with ThreadPoolExecutor(1) as reader:
                ready = reader.submit(service.stdout.readline)
                try:
                    assert json.loads(ready.result(timeout=20))["running"], "Service did not start"
                except Exception:
                    service.kill()
                    raise
            yield
        finally:
            if service.poll() is None:
                try:
                    cli("serve", "stop")
                    service.wait(timeout=10)
                finally:
                    if service.poll() is None:
                        service.kill()


def check_channel(cli, catalog, home, rid, preview):
    """Exercise the actual launcher with a fresh home and the unmodified combined feed."""
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("FABER_")}
    env["FABER_HOME"] = str(home)

    def run(*args, code=0):
        result = subprocess.run([cli, *args], env=env, stdin=subprocess.DEVNULL,
                                capture_output=True, encoding="utf-8", timeout=30)
        assert result.returncode == code, (args, result.returncode, result.stdout, result.stderr)
        return result

    def plugin(action, *args):
        result = run("plugin", action, *args, "--output", "json")
        data = json.loads(result.stdout)
        assert not result.stderr and data == {"action": action, "plugins": data["plugins"], "error": None}
        return data["plugins"]

    assert not plugin("list")
    flags = ["--preview"] if preview else []
    for name in ("bambu", "moonraker"):
        item, = plugin("install", name, "--offline", "--source", str(catalog), *flags)
        assert (item["id"], item["rid"], item["state"]) == (name, rid, "installed")
    assert {p["id"] for p in plugin("list")} == {"bambu", "moonraker"}
    registered = run("printer", "register", "bambu", "--printerName", "bambu", "--host", "127.0.0.1")
    assert json.loads(registered.stdout)["driver"] == "bambu"
    assert "--device-id" in run("printer", "status", "--printerName", "bambu", code=1).stderr
    with moonraker() as endpoint:
        env["FABER_MOONRAKER_API_KEY"] = "smoke-key"
        registered = run("printer", "register", "moonraker", "--printerName", "moon", "--host", endpoint)
        assert json.loads(registered.stdout)["driver"] == "moonraker"
        env.pop("FABER_MOONRAKER_API_KEY")
        assert json.loads(run("printer", "status", "--printerName", "moon").stdout)["progressPercent"] == 50
    for name in ("bambu", "moonraker"):
        removed, = plugin("uninstall", name)
        assert (removed["id"], removed["state"]) == (name, "uninstalled")
    assert not plugin("list")


def run_smoke(command, feed, work, fixture):
    source = work / "feed"
    shutil.copytree(feed, source)
    catalog = source / "catalog.json"
    packages = [p for p in json.loads(catalog.read_text(encoding="utf-8"))["packages"] if p["rid"] == current_rid()]
    preview = any("-rc." in p["version"] for p in packages)
    moon, = [p for p in packages if p["id"] == "moonraker"]
    bambu, = [p for p in packages if p["id"] == "bambu"]
    for package in packages:
        archive = source / package["file"]
        assert hashlib.sha256(archive.read_bytes()).hexdigest() == package["sha256"]
        with ZipFile(archive) as contents:
            assert "LICENSE" in contents.namelist() and "SOURCE.md" in contents.namelist()
            assert ("licenses/MQTTnet.txt" in contents.namelist()) == (package["id"] == "bambu")
            assert len([name for name in contents.namelist() if name.endswith(".supercli.json")]) == 1
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith("FABER_")}
    home = work / "home"
    env["FABER_HOME"] = str(home)
    cwd = work

    def cli(*args, code=0):
        result = subprocess.run([*command, *args], cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                                capture_output=True, encoding="utf-8", timeout=30)
        assert result.returncode == code, (args, result.returncode, result.stdout, result.stderr)
        assert "smoke-key" not in result.stdout + result.stderr
        return result

    def plugin(*args, code=0, error=None, state=None):
        flags = ["--preview"] if preview and args[0] in ("install", "search", "update") else []
        result = cli("plugin", *args, *flags, "--output", "json", code=code)
        assert not result.stderr, result.stderr
        payload = json.loads(result.stdout)
        assert payload["action"] == args[0] and set(payload) == {"action", "plugins", "error"}
        assert (payload["error"]["code"] if payload["error"] else None) == error, payload
        if state:
            assert [p["state"] for p in payload["plugins"]] == [state], payload
        return payload["plugins"]

    def candidate(file, *, version, manifest_change=None, extra_name="release.txt", **overrides):
        old = source / moon["file"]
        path = source / file
        with ZipFile(old) as original, ZipFile(path, "w") as changed:
            for info in original.infolist():
                data = original.read(info)
                if manifest_change and info.filename.endswith(".supercli.json"):
                    data = json.dumps({**json.loads(data), **manifest_change}).encode()
                changed.writestr(info, data)
            changed.writestr(extra_name, "Synthetic package change")
        return {**moon, "version": version, "file": path.name,
                "sha256": hashlib.sha256(path.read_bytes()).hexdigest(), **overrides}

    def write_catalog(*items):
        catalog.write_text(json.dumps({"schemaVersion": 1, "packages": items}), encoding="utf-8")

    assert not plugin("list")
    assert "moonraker" not in cli("--help").stdout
    cli("moonraker", "server-info", code=1)
    assert not home.exists()
    assert "faber plugin search" in cli("printer", "register", "absent", code=1).stderr
    plugin("install", "bambu", "--source", str(catalog), state="installed")
    assert [item["id"] for item in plugin("list")] == ["bambu"]
    assert "ams" in cli("bambu", "--help").stdout
    assert "moonraker" not in cli("--help").stdout
    assert "faber plugin install" in cli("printer", "register", "moonraker", code=1).stderr
    plugin("uninstall", "bambu", state="uninstalled")
    with socket.socket() as unused_source:
        unused_source.bind(("127.0.0.1", 0))
        unused_source.listen()
        env["FABER_HOME"] = str(work / "https-inert-home")
        try:
            url = f"https://127.0.0.1:{unused_source.getsockname()[1]}/catalog.json"
            cli("plugin", "source", url)
            cli("--version")
            assert json.loads(cli("printer", "status").stdout) == []
            cli("job", "pause", "--printerName", "absent", code=1)
            cli("moonraker", "server-info", code=1)
            with foreground_service(command, env, cli):
                assert not select.select([unused_source], [], [], 0)[0]
            assert not select.select([unused_source], [], [], 0)[0]
        finally:
            env["FABER_HOME"] = str(home)
    (cwd / "catalog.json").write_bytes(catalog.read_bytes())
    plugin("search", "--offline", code=1, error="offline")
    assert json.loads(cli("plugin", "source").stdout)["source"]["location"] == "https://github.com/fengb3/Faber/releases"
    available = plugin("search", "--source", str(catalog), "--driver", "moonraker/lan", state="available")
    assert available[0]["id"] == "moonraker"
    configured = json.loads(cli("plugin", "source", "feed/catalog.json", "--output", "json").stdout)
    # On Windows the runner can give Python an 8.3 alias while .NET returns the long name.
    assert Path(configured["source"]["location"]).samefile(catalog)
    cwd = work / "other-directory"
    cwd.mkdir()
    (cwd / "catalog.json").write_text("untrusted current directory", encoding="utf-8")
    assert json.loads(cli("plugin", "source").stdout)["source"] == configured["source"]
    assert {p["id"] for p in plugin("search")} == {p["id"] for p in packages}
    env["FABER_PLUGIN_SOURCE"] = str(catalog)
    assert plugin("search", "--driver", "bambu/lan", state="available")[0]["id"] == "bambu"
    env["FABER_PLUGIN_SOURCE"] = str(work / "absent.json")
    plugin("search", code=1, error="local_io")
    assert plugin("search", "bambu", "--offline", "--source", str(catalog))[0]["id"] == "bambu"
    env.pop("FABER_PLUGIN_SOURCE")
    cli("plugin", "source", "--reset")
    plugin("search", "--offline", code=1, error="offline")
    cli("plugin", "source", str(catalog))
    assert plugin("search", "moonraker", "--offline")[0]["id"] == "moonraker"

    write_catalog(bambu, {**moon, "rid": "wrong-platform"})
    plugin("install", "moonraker", code=1, error="incompatible_platform")
    write_catalog(*packages)
    plugin("install", "moonraker", "--source", str(catalog), "--version", moon["version"], state="installed")
    assert [item["id"] for item in plugin("list")] == ["moonraker"]
    assert "server-info" in cli("moonraker", "--help").stdout
    assert "bambu" not in cli("--help").stdout
    plugin("install", "moonraker", state="unchanged")
    plugin("install", "bambu", state="installed")
    assert [item["id"] for item in plugin("list")] == ["bambu", "moonraker"]
    assert "ams" in cli("bambu", "--help").stdout
    cli("printer", "register", "bambu", "--printerName", "bambu-sample", "--host", "127.0.0.1")
    registration_error = cli("printer", "status", "--printerName", "bambu-sample", code=1).stderr
    assert "--device-id" in registration_error

    with moonraker() as endpoint:
        env["FABER_MOONRAKER_API_KEY"] = "smoke-key"
        cli("printer", "register", "moonraker", "--printerName", "sample", "--host", endpoint)
        env.pop("FABER_MOONRAKER_API_KEY")
        args = ("printer", "status", "--printerName", "sample")
        assert json.loads(cli(*args).stdout)["progressPercent"] == 50
        receipt = home / "plugins/.faber-managed-v1/active/moonraker.json"
        initial = receipt.read_bytes()
        credentials = (home / "credentials.json").read_bytes()
        good = candidate("upgrade.zip", version="9.0.0")
        with ZipFile(source / moon["file"]) as archive:
            manifest, = [json.loads(archive.read(f)) for f in archive.namelist() if f.endswith(".supercli.json")]
        imports = [{**manifest["imports"][0], "fingerprint": "0" * 64}, *manifest["imports"][1:]]
        attempts = (
            (candidate("wrong-sdk.zip", version="9.0.0", manifest_change={"imports": imports}), "incompatible_sdk"),
            (candidate("wrong-export.zip", version="9.0.0", manifest_change={"exports": [
                {**entry, "fingerprint": "0" * 64} for entry in manifest["exports"]]}), "incompatible_sdk"),
            (candidate("not-native.zip", version="9.0.0", manifest_change={"library": "release.txt"}), "incompatible_platform"),
            (candidate("missing-library.zip", version="9.0.0", manifest_change={"library": "absent.dll"}), "invalid_package"),
            (candidate("wrong-driver.zip", version="9.0.0", drivers=["other/lan"]), "invalid_package"),
            (candidate("wrong-id.zip", version="9.0.0", manifest_change={"id": "other"}), "identity_conflict"),
            (candidate("invalid-abi.zip", version="9.0.0", manifest_change={"abiVersion": 2.1}), "incompatible_abi"),
            ({**good, "sha256": "0" * 64}, "checksum_mismatch"),
            (candidate("wrong-abi.zip", version="9.0.0", manifest_change={"abiVersion": 999}), "incompatible_abi"),
            (candidate("wrong-rid.zip", version="9.0.0", manifest_change={"rid": "wrong-platform"}), "incompatible_platform"),
            (candidate("outside.zip", version="9.0.0", extra_name="../escape.txt"), "unsafe_package"),
            (candidate("case.zip", version="9.0.0", extra_name="LICENSES/alternate.txt"), "unsafe_package"),
        )
        for update, error in attempts:
            write_catalog(*packages, update)
            plugin("update", "moonraker", code=1, error=error)
            assert receipt.read_bytes() == initial
            assert json.loads(cli(*args).stdout)["progressPercent"] == 50

        write_catalog(*packages, good)
        with foreground_service(command, env, cli):
            plugin("update", "moonraker", code=1, error="plugin_busy")
        assert plugin("update", "moonraker", state="updated")[0]["version"] == "9.0.0"
        assert json.loads(cli(*args).stdout)["progressPercent"] == 50
        plugin("update", "moonraker", state="unchanged")
        generation = json.loads(receipt.read_bytes())["generation"]
        extra = home / "plugins/.faber-managed-v1/packages" / generation / "release.txt"
        extra.write_text("unexpected local change", encoding="utf-8")
        assert "安装记录不符" in cli(*args, code=1).stderr
        plugin("uninstall", "moonraker", state="uninstalled")
        plugin("uninstall", "moonraker", state="absent")
        assert (home / "credentials.json").read_bytes() == credentials
        assert json.loads(cli("printer", "info", "--printerName", "sample").stdout)["name"] == "sample"
        assert "faber plugin search --driver moonraker/lan" in cli(*args, code=1).stderr

        manual = home / "plugins/manual"
        with ZipFile(source / moon["file"]) as archive:
            archive.extractall(manual)
        plugin("install", "moonraker", "--version", moon["version"], code=1, error="invalid_plugin")
        assert [item["source"] for item in plugin("list") if item["id"] == "moonraker"] == ["unmanaged"]
        plugin("uninstall", "moonraker", state="absent")
        assert json.loads(cli(*args).stdout)["progressPercent"] == 50

    if fixture is not None:
        manifest, = fixture.glob("*.supercli.json")
        data = json.loads(manifest.read_text(encoding="utf-8"))
        artifact = source / "fixture.zip"
        with ZipFile(artifact, "w") as archive:
            archive.write(manifest, manifest.name)
            archive.write(fixture / data["library"], data["library"])
        drivers = sorted(e["key"] for e in data["exports"] if e["contractId"] == "Faber.Sdk::Faber.Sdk.IPrinterDriver")
        write_catalog({"id": "fixture", "version": "1.0.0", "rid": data["rid"], "file": artifact.name,
                       "sha256": hashlib.sha256(artifact.read_bytes()).hexdigest(), "drivers": drivers})
        plugin("install", "fixture", state="installed")
        assert "fixture" in cli("printer", "register", "--help").stdout
        cli("printer", "register", "fixture", "--printerName", "generic", "--host", "fixture.local")
        assert json.loads(cli("printer", "status", "--printerName", "generic").stdout)["jobName"] == "fixture.local"

    print("Plugin install smoke passed.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--feed", type=Path, required=True)
    parser.add_argument("--fixture", type=Path)
    parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    command = args.command[1:] if args.command[:1] == ["--"] else args.command
    with tempfile.TemporaryDirectory(prefix="faber-plugin-smoke-") as tmp:
        run_smoke(command, args.feed, Path(tmp).resolve(), args.fixture)

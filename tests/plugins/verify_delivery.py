"""Build individual projects and exercise managed and pre-split layouts on a local core archive."""

from pathlib import Path
import shutil
import sys
import tempfile
from zipfile import ZipFile

from scripts import publish_bundle as native
from scripts import publish_plugin
from tests.plugins import install_smoke


def verify():
    rid = native.current_rid()
    directory = native.ROOT / "artifacts/rehearsal" / rid
    archive, = directory.glob("faber-*-*.zip" if rid == "win-x64" else "faber-*-*.tar.gz")
    with tempfile.TemporaryDirectory(prefix="faber-delivery-") as tmp:
        work = Path(tmp).resolve()
        feed = work / "catalog"
        for plugin in publish_plugin.projects():
            publish_plugin.publish(plugin, rid, feed)
        core = work / "core"
        shutil.unpack_archive(archive, core)
        check(core, rid, feed, work)


def check(core, rid, feed, work, fixture=None):
    native.check_core_files(core, rid)
    cli = core / ("faber.exe" if rid == "win-x64" else "faber")
    install_smoke.run_smoke([cli], feed, work / "managed", fixture)
    smoke = native.ROOT / "scripts/smoke_bundle.py"
    native.run(sys.executable, "-B", smoke, cli, "--catalog", feed / "catalog.json")
    # Recreate the old executable-relative layout only for this disposable copy.
    for package in feed.glob("*.zip"):
        with ZipFile(package) as payload:
            manifest, = [name for name in payload.namelist() if name.endswith(".supercli.json")]
            name = manifest.removeprefix("Faber.Drivers.").removesuffix(".supercli.json").lower()
            payload.extractall(core / "plugins" / name)
    native.run(sys.executable, "-B", smoke, cli, "--bundle")


if __name__ == "__main__":
    verify()

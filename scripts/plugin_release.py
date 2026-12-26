"""Assemble or verify a flat GitHub Release feed from single-platform driver ZIPs."""

import argparse
import json
from pathlib import Path
import shutil

from scripts import publish_bundle as native, publish_plugin as plugin, rehearse_release as local


def entries(folder, rids, head, *, preview=False, selected=None):
    projects = plugin.projects()
    for key in sorted(selected or projects):
        project = projects[key]
        version = plugin.version_of(project) + ("-rc.1" if preview else "")
        for rid in sorted(rids):
            path = folder / plugin.package_name(key, rid, version)
            yield plugin.describe(path, project, rid, version, head)


def catalog(folder, rids, head, *, preview=False, create=False, selected=None):
    packages = list(entries(folder, rids, head, preview=preview, selected=selected))
    if not packages or len({item["file"] for item in packages}) != len(packages):
        raise ValueError("Missing or duplicate plugin packages")
    expected = {"schemaVersion": 1, "packages": packages}
    path = folder / "catalog.json"
    if create:
        with path.open("x", encoding="utf-8", newline="\n") as stream:
            json.dump(expected, stream, indent=2)
            stream.write("\n")
    if path.is_symlink() or path.stat().st_size > 1024 * 1024 or json.loads(path.read_bytes()) != expected:
        raise ValueError(f"Invalid catalog: {path}")
    return {"catalog.json", *(item["file"] for item in packages)}


def assemble(inputs, output, selected, preview=False):
    """For a driver-only release, consume only selected IDs, never repack existing versions."""
    head = native.clean_revision()
    if not head:
        raise ValueError("Use a clean checkout of the exact plugin commit")
    output.mkdir(parents=True, exist_ok=False)
    for rid in native.SUPPORTED:
        folder = inputs / rid
        for package in entries(folder, [rid], head, selected=selected, preview=preview):
            source = folder / package["file"]
            data = json.loads((folder / "catalog.json").read_bytes())
            if data.get("schemaVersion") != 1 or data["packages"].count(package) != 1:
                raise ValueError(f"Missing or inconsistent catalog entry: {source}")
            shutil.copyfile(source, output / source.name)
    names = catalog(output, native.SUPPORTED, head, preview=preview, create=True, selected=selected)
    (output / "SOURCE.md").write_bytes(native.source_notice(head))
    local.checksums(output, [output / name for name in names | {"SOURCE.md"}])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--inputs", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--plugin", choices=plugin.projects(), action="append", required=True)
    parser.add_argument("--preview", action="store_true")
    args = parser.parse_args()
    assemble(args.inputs, args.output, args.plugin, args.preview)

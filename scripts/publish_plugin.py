"""Build a single driver ZIP and merge its entry into a local offline catalog."""

import argparse
import hashlib
import json
import os
import re
from pathlib import Path
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZIP_DEFLATED, ZipFile

from scripts import publish_bundle as native


def projects():
    result = {}
    for project in sorted((native.ROOT / "src").glob("Faber.Drivers.*/Faber.Drivers.*.csproj")):
        key = project.stem.removeprefix("Faber.Drivers.").lower()
        if not re.fullmatch("[a-z][a-z0-9-]{0,63}", key) or key in result:
            raise ValueError(f"Invalid or duplicate plugin name: {key}")
        result[key] = project
    return result


LIBRARY_EXTENSIONS = {"win-x64": ".dll", "linux-x64": ".so", "osx-arm64": ".dylib"}
DRIVER_CONTRACT = "Faber.Sdk::Faber.Sdk.IPrinterDriver"


def version_of(project):
    version = ET.parse(project).findtext("PropertyGroup/Version")
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}(?:-rc\.[1-9][0-9]*)?", version or ""):
        raise ValueError(f"Invalid Version in {project}")
    return version


def notices(project):
    names = ["LICENSE", "licenses/Faber-MIT.txt", "licenses/SuperCli-MIT.txt", "CORE-NOTICES.md"]
    for notice in ET.parse(project).findall("ItemGroup/FaberPluginNotice"):
        names.extend(notice.attrib["Include"].split(";"))
    return names


RUNTIME = [p for p in native.RUNTIME_NOTICES if not p.startswith("licenses/aspnetcore/")]


def package_name(id, rid, version):
    return f"faber-plugin-{id}-{version}-{rid}.zip"


def describe(path, project, rid, version, revision):
    """Recompute release metadata from the actual ZIP, including the bundled source notice."""
    assembly = project.stem
    id = assembly.removeprefix("Faber.Drivers.").lower()
    manifest = f"{assembly}.supercli.json"
    library = assembly + LIBRARY_EXTENSIONS[rid]
    expected = [manifest, library, "SOURCE.md", *RUNTIME, *notices(project)]
    if path.is_symlink() or path.name != package_name(id, rid, version):
        raise ValueError(f"Unexpected plugin path: {path}")
    with ZipFile(path) as archive:
        if sorted(archive.namelist()) != sorted(expected) or archive.testzip() is not None:
            raise ValueError(f"Unexpected plugin inventory: {path}")
        for name in ["SOURCE.md", *notices(project)]:
            wanted = native.source_notice(revision) if name == "SOURCE.md" else (native.ROOT / name).read_bytes()
            if archive.read(name).replace(b"\r\n", b"\n") != wanted.replace(b"\r\n", b"\n"):
                raise ValueError(f"Wrong notice or revision: {name}")
        if not all(archive.read(name).strip() for name in RUNTIME):
            raise ValueError(f"Missing runtime notices: {path}")
        data = json.loads(archive.read(manifest))
        if (data["library"], data["rid"], data["abiVersion"], data["schemaVersion"]) != (library, rid, 2, 2):
            raise ValueError("Unexpected SuperCli manifest")
        drivers = sorted(export["key"] for export in data["exports"] if export["contractId"] == DRIVER_CONTRACT)
    return {"id": id, "version": version, "rid": rid, "file": path.name,
            "sha256": hashlib.sha256(path.read_bytes()).hexdigest(), "drivers": drivers,
            "sdkVersion": version_of(native.SDK).split("-")[0], "abiVersion": data["abiVersion"]}


def publish(id, rid, output, *, preview=False):
    if rid != native.current_rid():
        raise ValueError(f"Build {rid} on its own platform")
    project = projects()[id]
    assembly = project.stem
    version = version_of(project) + ("-rc.1" if preview else "")
    revision = native.clean_revision()
    output.mkdir(parents=True, exist_ok=True)
    filename = package_name(id, rid, version)
    catalog = output / "catalog.json"
    index = json.loads(catalog.read_text(encoding="utf-8")) if catalog.exists() else {
        "schemaVersion": 1, "packages": []}
    if index.get("schemaVersion") != 1 or not isinstance(index.get("packages"), list):
        raise ValueError("Use a writable local schemaVersion 1 catalog")
    with tempfile.TemporaryDirectory(prefix="plugin-build-", dir=output) as tmp:
        work = Path(tmp)
        payload = work / "payload"
        native.run("dotnet", "publish", project, "-c", "Release", "-r", rid, "-o", payload,
                   "--artifacts-path", native.ROOT / "artifacts" / "plugin-build" / id / rid,
                   *(["-p:Version=" + version] if preview else []),
                   "-p:FaberPluginPackage=true", "-p:DebugType=none", "-p:CopyOutputSymbolsToPublishDirectory=false")
        manifest = f"{assembly}.supercli.json"
        library = assembly + LIBRARY_EXTENSIONS[rid]
        zip_path = work / filename
        with ZipFile(zip_path, "w", compression=ZIP_DEFLATED) as archive:
            for name in (manifest, library, *RUNTIME):
                archive.write(payload / name, name)
            archive.writestr("SOURCE.md", native.source_notice(revision))
            for name in notices(project):
                path = (native.ROOT / name).resolve(strict=True)
                if path.relative_to(native.ROOT).as_posix() != name or not path.is_file():
                    raise ValueError(f"Invalid plugin notice: {name}")
                archive.write(path, name)

        entry = describe(zip_path, project, rid, version, revision)
        entries = [item for item in index["packages"]
                   if (item["id"], item["version"], item["rid"]) != (id, version, rid)]
        index["packages"] = sorted([*entries, entry], key=lambda item: (item["id"], item["version"], item["rid"]))
        next_catalog = work / "catalog.json"
        next_catalog.write_text(json.dumps(index, indent=2) + "\n", encoding="utf-8")
        os.replace(zip_path, output / filename)
        os.replace(next_catalog, catalog)
    print(f"Plugin: {output / filename}\nCatalog: {catalog}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("driver", choices=projects())
    parser.add_argument("--rid", choices=native.SUPPORTED, default=native.current_rid())
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--preview", action="store_true")
    args = parser.parse_args()
    publish(args.driver, args.rid, args.output.resolve(), preview=args.preview)

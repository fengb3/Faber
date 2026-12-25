"""Build a single driver ZIP and merge its entry into a local offline catalog."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZIP_DEFLATED, ZipFile

from scripts import publish_bundle as native


DRIVERS = {"bambu": "Bambu", "moonraker": "Moonraker"}
LIBRARY_EXTENSIONS = {"win-x64": ".dll", "linux-x64": ".so", "osx-arm64": ".dylib"}
DRIVER_CONTRACT = "Faber.Sdk::Faber.Sdk.IPrinterDriver"


def publish(id, rid, output):
    if rid != native.current_rid():
        raise ValueError(f"Build {rid} on its own platform")
    assembly = f"Faber.Drivers.{DRIVERS[id]}"
    project = native.ROOT / "src" / assembly / f"{assembly}.csproj"
    version = ET.parse(project).findtext("PropertyGroup/Version")
    output.mkdir(parents=True, exist_ok=True)
    filename = f"faber-plugin-{id}-{version}-{rid}.zip"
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
                   "-p:FaberPluginPackage=true", "-p:DebugType=none", "-p:CopyOutputSymbolsToPublishDirectory=false")
        manifest = f"{assembly}.supercli.json"
        data = json.loads((payload / manifest).read_text(encoding="utf-8"))
        library = assembly + LIBRARY_EXTENSIONS[rid]
        if (data["library"], data["rid"], data["abiVersion"], data["schemaVersion"]) != (library, rid, 2, 2):
            raise RuntimeError("Unexpected SuperCli manifest")
        drivers = sorted(export["key"] for export in data["exports"] if export["contractId"] == DRIVER_CONTRACT)
        zip_path = work / filename
        with ZipFile(zip_path, "w", compression=ZIP_DEFLATED) as archive:
            for name in (manifest, library, *(p for p in native.RUNTIME_NOTICES if not p.startswith("licenses/aspnetcore/"))):
                archive.write(payload / name, name)
            archive.writestr("SOURCE.md", native.source_notice(native.clean_revision()))
            names = ["LICENSE", "licenses/Faber-MIT.txt", "licenses/SuperCli-MIT.txt", "CORE-NOTICES.md"]
            if id == "bambu":
                names += ["THIRD-PARTY-NOTICES.md", "licenses/BambuStudio-AGPL-3.0.txt", "licenses/MQTTnet.txt"]
            for name in names:
                archive.write(native.ROOT / name, name)

        digest = hashlib.sha256(zip_path.read_bytes()).hexdigest()
        entry = {"id": id, "version": version, "rid": rid, "file": filename, "sha256": digest, "drivers": drivers}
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
    parser.add_argument("driver", choices=DRIVERS)
    parser.add_argument("--rid", choices=native.SUPPORTED, default=native.current_rid())
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    publish(args.driver, args.rid, args.output.resolve())

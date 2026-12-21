"""Build, collect and verify unsigned preview files. Never publish or tag."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import tarfile
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile

from scripts import publish_bundle as native
from scripts import rehearse_release as local


VERSION = "0.3.6-rc.1"
PY_VERSION = "0.3.6rc1"
COMMON_RID = "linux-x64"
MAIN = "@fengb3/faber"
LAUNCHER = """#!/usr/bin/env node
const path = require("node:path");
const { spawnSync } = require("node:child_process");
const pkg = require("./package.json");
const name = "@fengb3/faber-" + process.platform + "-" + process.arch;
let dir;
try {
    if (!Object.hasOwn(pkg.optionalDependencies, name)) throw Error();
    dir = path.dirname(require.resolve(name + "/package.json"));
    if (require(name + "/package.json").version !== pkg.version) throw Error();
} catch {
    console.error("找不到匹配的 Faber 平台包，请检查操作系统、架构和可选依赖。");
    process.exit(1);
}
const exe = path.join(dir, "native", process.platform === "win32" ? "faber.exe" : "faber");
const result = spawnSync(exe, process.argv.slice(2), {stdio: "inherit"});
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;
"""


def manifest(rid=None):
    data = {"name": MAIN, "version": VERSION, "license": native.LICENSE_EXPRESSION,
            "repository": "github:fengb3/Faber", "engines": {"node": ">=22"},
            "publishConfig": {"access": "public", "tag": "rc"}}
    if rid:
        system, cpu, _ = local.PLATFORMS[rid]
        data.update(name=f"{MAIN}-{system}-{cpu}", os=[system], cpu=[cpu])
        if system == "linux":
            data["libc"] = ["glibc"]
    else:
        data.update(bin={"faber": "faber.cjs"},
                    optionalDependencies={manifest(r)["name"]: VERSION for r in native.SUPPORTED})
    return data


def tarball(rid=None):
    return manifest(rid)["name"][1:].replace("/", "-") + f"-{VERSION}.tgz"


def npm_packages(bundle, rid, work, output):
    for target in (None, rid):
        package = work / (target or "main")
        package.mkdir()
        if target:
            shutil.copytree(bundle, package / "native")
        else:
            (package / "faber.cjs").write_text(LAUNCHER, encoding="utf-8", newline="\n")
        for name in native.CLI_NOTICES:
            (package / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(bundle / name, package / name)
        (package / "package.json").write_text(json.dumps(manifest(target)), encoding="utf-8")
        local.run_npm(work, package, "pack", "--silent", "--pack-destination", output)


def install_npm(bundle, rid, work, output):
    # Resolve the exact optional dependency from the local tarball, without a registry.
    modules = local.install_npm_tarballs(work, output / tarball(), output / tarball(rid))
    launcher = modules / ".bin" / ("faber.cmd" if os.name == "nt" else "faber")
    local.verify_install(bundle, modules / manifest(rid)["name"] / "native", launcher)


def archive_name(rid):
    suffix = "zip" if rid == "win-x64" else "tar.gz"
    return f"faber-{VERSION}-{rid}.{suffix}"


def wheel_name(rid, directory):
    tag = {"win-x64": "win_amd64", "linux-x64": r"manylinux_2_\d+_x86_64",
           "osx-arm64": r"macosx_\d+_0_arm64"}[rid]
    pattern = re.compile(r"faber_cli-" + re.escape(PY_VERSION) + "-py3-none-" + tag + r"\.whl")
    matches = [p.name for p in directory.glob("*.whl") if pattern.fullmatch(p.name)]
    if len(matches) != 1:
        raise RuntimeError(f"Expected one compatible {rid} wheel, got {matches}")
    return matches[0]


def filenames(rid, directory):
    return {archive_name(rid), tarball(), tarball(rid), wheel_name(rid, directory),
            f"packages/Faber.Cli.{VERSION}.nupkg", f"packages/Faber.Sdk.{VERSION}.nupkg",
            f"packages/Faber.Cli.{rid}.{VERSION}.nupkg"}


def check_inventory(directory, expected):
    actual = {path.relative_to(directory).as_posix() for path in local.files(directory)}
    if actual != expected | {"SHA256SUMS"} or any(p.is_symlink() for p in directory.rglob("*")):
        raise RuntimeError(f"Unexpected preview inventory in {directory}")
    local.verify_checksums(directory, [directory / name for name in expected])


def delivery_files(rid, directory):
    selected = filenames(rid, directory)
    if rid != COMMON_RID:
        selected -= {tarball(), f"packages/Faber.Cli.{VERSION}.nupkg", f"packages/Faber.Sdk.{VERSION}.nupkg"}
    return selected


def check_native_files(bundle, rid):
    library = {"win-x64": "dll", "linux-x64": "so", "osx-arm64": "dylib"}[rid]
    allowed = set(native.CLI_NOTICES + native.RUNTIME_NOTICES)
    allowed.update({"faber.exe" if rid == "win-x64" else "faber", "Faber.Sdk.xml"})
    for brand in ("Bambu", "Moonraker"):
        prefix = f"plugins/{brand.lower()}/"
        allowed.update({prefix + f"Faber.Drivers.{brand}.{library}",
                        prefix + f"Faber.Drivers.{brand}.supercli.json", prefix + "Faber.Sdk.xml"})
    for path in bundle.rglob("*"):
        relative = path.relative_to(bundle).as_posix()
        if path.is_symlink() or (path.is_file() and relative not in allowed):
            raise RuntimeError(f"Unexpected file in native distribution: {relative}")


def check_packages(directory, rid, revision):
    def notices(read, names, label):
        for path in names:
            expected = native.source_notice(revision) if path == "SOURCE.md" else (native.ROOT / path).read_bytes()
            if read(path).replace(b"\r\n", b"\n") != expected.replace(b"\r\n", b"\n"):
                raise RuntimeError(f"Notice or revision mismatch in {label}: {path}")

    for name in ("Faber.Cli", "Faber.Sdk", f"Faber.Cli.{rid}"):
        with ZipFile(directory / f"packages/{name}.{VERSION}.nupkg") as z:
            metadata = ET.fromstring(z.read(f"{name}.nuspec")).find("{*}metadata")
            if (metadata.findtext("{*}id") != name or metadata.findtext("{*}version") != VERSION
                    or metadata.findtext("{*}license[@type='expression']") != native.LICENSE_EXPRESSION
                    or metadata.find("{*}repository").get("commit") != revision):
                raise RuntimeError(f"Wrong metadata in {name}")
            notices(z.read, native.PROJECT_NOTICES if name == "Faber.Sdk" else native.CLI_NOTICES, name)
            if name == "Faber.Cli":
                settings = ET.fromstring(z.read("tools/any/any/DotnetToolSettings.xml"))
                mappings = sorted((e.get("RuntimeIdentifier"), e.get("Id"))
                                  for e in settings.findall(".//RuntimeIdentifierPackage"))
                if mappings != sorted((r, f"Faber.Cli.{r}") for r in native.SUPPORTED):
                    raise RuntimeError("Tool index does not map all three runtime packages")
    for target in (None, rid):
        with tarfile.open(directory / tarball(target)) as tar:
            data = json.load(tar.extractfile("package/package.json"))
            if data != manifest(target):
                raise RuntimeError(f"Wrong manifest in {tarball(target)}")
            notices(lambda path: tar.extractfile("package/" + path).read(), native.CLI_NOTICES, tarball(target))
            if not target and tar.extractfile("package/faber.cjs").read() != LAUNCHER.encode():
                raise RuntimeError("Wrong npm launcher")
    wheel = wheel_name(rid, directory)
    with ZipFile(directory / wheel) as z:
        info = f"faber_cli-{PY_VERSION}.dist-info"
        lines = z.read(f"{info}/METADATA").decode().splitlines()
        if not {"Name: faber-cli", f"Version: {PY_VERSION}",
                f"License-Expression: {native.LICENSE_EXPRESSION}"}.issubset(lines):
            raise RuntimeError(f"Wrong metadata in {wheel}")
        tag = wheel.removeprefix(f"faber_cli-{PY_VERSION}-").removesuffix(".whl")
        if f"Tag: {tag}" not in z.read(f"{info}/WHEEL").decode().splitlines():
            raise RuntimeError(f"Wrong platform tag in {wheel}")
        notices(lambda path: z.read(f"{info}/licenses/{path}"), native.CLI_NOTICES, wheel)


def empty(directory):
    if directory.exists() and any(directory.iterdir()):
        raise SystemExit(f"Use an empty output directory: {directory}")
    directory.mkdir(parents=True, exist_ok=True)


def revision():
    head = native.clean_revision()
    if not head:
        raise SystemExit("Use a clean Git checkout of the exact preview commit")
    return head


def build(rid, output):
    if rid != native.current_rid():
        raise SystemExit(f"Run on {rid}, not {native.current_rid()}")
    head = revision()
    empty(output)
    archive = native.build(rid, output, verify=True, preview_version=VERSION)
    with tempfile.TemporaryDirectory(prefix="faber-rc-") as tmp:
        work = Path(tmp)
        bundle = work / "bundle"
        shutil.unpack_archive(archive, bundle)
        check_native_files(bundle, rid)
        npm_packages(bundle, rid, work, output)
        install_npm(bundle, rid, work, output)
        local.python_package(bundle, rid, PY_VERSION, work, output)
        check_packages(output, rid, head)
        expected = filenames(rid, output)
        local.checksums(output, [output / name for name in expected])


def copy_selected(chosen, output):
    for name, source in chosen.items():
        (output / name).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, output / name)
    local.checksums(output, [output / name for name in chosen])
    check_inventory(output, set(chosen))


def stage_delivery(source, output):
    rid = native.current_rid()
    empty(output)
    check_inventory(source, filenames(rid, source))
    check_packages(source, rid, revision())
    copy_selected({name: source / name for name in delivery_files(rid, source)}, output)


def collect(inputs, output, *, delivery=False):
    empty(output)
    head = revision()
    chosen = {}
    for rid in native.SUPPORTED:
        folder = inputs / rid
        names = delivery_files(rid, folder) if delivery else filenames(rid, folder)
        check_inventory(folder, names)
        if not delivery:
            check_packages(folder, rid, head)
        for name in names:
            if name not in chosen or rid == COMMON_RID:
                chosen[name] = folder / name
    if len(chosen) != 15:
        raise RuntimeError("Expected 15 unique release files")
    copy_selected(chosen, output)
    for rid in native.SUPPORTED:
        check_packages(output, rid, head)
    print("SHA256SUMS digest:", hashlib.sha256((output / "SHA256SUMS").read_bytes()).hexdigest())


def verify(directory, manifest=None):
    head = revision()
    rid = native.current_rid()
    digest = hashlib.sha256((directory / "SHA256SUMS").read_bytes()).hexdigest()
    if manifest is not None and digest != manifest:
        raise RuntimeError("Combined manifest differs from the collection job")
    names = set().union(*(filenames(r, directory) for r in native.SUPPORTED))
    check_inventory(directory, names)
    print("SHA256SUMS digest:", digest)
    for target in native.SUPPORTED:
        check_packages(directory, target, head)
    with tempfile.TemporaryDirectory(prefix="faber-verify-") as tmp:
        work = Path(tmp)
        bundle = native.verify_archive(directory / archive_name(rid), directory / "packages",
                                       VERSION, rid, head, work, combined=True)
        install_npm(bundle, rid, work, directory)
        local.install_wheel(bundle, directory / wheel_name(rid, directory), work)
    print(f"Verified combined preview on {rid} at {head}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    stage = commands.add_parser("build")
    stage.add_argument("--rid", required=True, choices=native.SUPPORTED)
    stage.add_argument("--output", required=True, type=Path)
    delivery = commands.add_parser("stage-delivery")
    delivery.add_argument("--source", required=True, type=Path)
    delivery.add_argument("--output", required=True, type=Path)
    assemble = commands.add_parser("collect")
    assemble.add_argument("--inputs", required=True, type=Path)
    assemble.add_argument("--output", required=True, type=Path)
    assemble.add_argument("--delivery", action="store_true")
    verify_cmd = commands.add_parser("verify")
    verify_cmd.add_argument("--directory", required=True, type=Path)
    verify_cmd.add_argument("--manifest")
    args = parser.parse_args()
    os.environ["FaberStrictBuild"] = "true"
    if args.command == "build":
        build(args.rid, args.output.resolve())
    elif args.command == "stage-delivery":
        stage_delivery(args.source.resolve(), args.output.resolve())
    elif args.command == "collect":
        collect(args.inputs.resolve(), args.output.resolve(), delivery=args.delivery)
    else:
        verify(args.directory.resolve(), args.manifest)

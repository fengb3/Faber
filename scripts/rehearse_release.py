"""Build one local release candidate per host. No registry or release writes."""

import argparse
import base64
import csv
import hashlib
import io
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZIP_DEFLATED, ZipFile

from scripts import publish_bundle as native


# The names are candidates. Keep npm platform packages private even in staging.
PLATFORMS = {
    "win-x64": ("win32", "x64", "win_amd64"),
    "linux-x64": ("linux", "x64", "linux_x86_64"),
    "osx-arm64": ("darwin", "arm64", "macosx_{}_0_arm64"),
}
NPM_LAUNCHER = """#!/usr/bin/env node
const path = require("node:path");
const { spawnSync } = require("node:child_process");
const exe = path.join(__dirname, "native", process.platform === "win32" ? "faber.exe" : "faber");
const result = spawnSync(exe, process.argv.slice(2), { stdio: "inherit" });
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;
"""
PYTHON_LAUNCHER = """import os
from pathlib import Path
import subprocess
import sys


def main():
    exe = Path(__file__).parent / "native" / ("faber.exe" if os.name == "nt" else "faber")
    args = [str(exe), *sys.argv[1:]]
    if os.name == "nt":
        return subprocess.call(args)
    os.execv(exe, args)
"""


def files(root):
    return sorted(path for path in root.rglob("*") if path.is_file())


def verify_install(bundle, installed, launcher, *, core=False):
    if {p.relative_to(bundle) for p in files(bundle)} != {p.relative_to(installed) for p in files(installed)}:
        raise RuntimeError("Installed native inventory differs from archive")
    for path in files(bundle):
        relative = path.relative_to(bundle)
        if (installed / relative).read_bytes() != path.read_bytes():
            raise RuntimeError(f"Installed file differs from native archive: {relative}")
    native.run(sys.executable, "-B", native.ROOT / "scripts/smoke_bundle.py", launcher, *(("--core",) if core else ()))


def packaging_env(work):
    # Local tarballs and wheels need no registry credentials or user configuration.
    allowed = {"PATH", "PATHEXT", "SYSTEMROOT", "COMSPEC", "WINDIR", "TEMP", "TMP",
               "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE"}
    env = {key: value for key, value in os.environ.items() if key.upper() in allowed}
    env.update(HOME=str(work), USERPROFILE=str(work), PIP_CONFIG_FILE=os.devnull,
               NPM_CONFIG_USERCONFIG=str(work / "user.npmrc"),
               NPM_CONFIG_GLOBALCONFIG=str(work / "global.npmrc"),
               NPM_CONFIG_CACHE=str(work / "npm-cache"))
    return env


def npm_manifest(rid, version):
    system, cpu, _ = PLATFORMS[rid]
    return {"name": f"faber-cli-{system}-{cpu}", "version": version, "private": True,
            "license": native.LICENSE_EXPRESSION, "repository": "github:fengb3/Faber",
            "os": [system], "cpu": [cpu], "bin": {"faber": "faber.cjs"}}


def run_npm(work, project, *args):
    tool = shutil.which("npm.cmd" if os.name == "nt" else "npm")
    if not tool:
        raise RuntimeError("npm is required")
    project = project.resolve(strict=True)
    if project.parent != work.resolve(strict=True) or not (project / "package.json").is_file():
        raise ValueError("npm requires an isolated temporary project")
    subprocess.run([tool, *args, "--prefix", project, "--offline", "--ignore-scripts",
                    "--no-audit", "--no-fund", "--no-update-notifier"],
                   check=True, cwd=project, env=packaging_env(work))


def install_npm_tarballs(work, *archives):
    if not archives or any(p.suffix != ".tgz" or not p.is_file() or p.is_symlink() for p in archives):
        raise ValueError("Expected local npm tarballs")
    consumer = work.resolve(strict=True) / "node-install"
    consumer.mkdir()
    # Anchor npm's project discovery even if a parent of the OS temp directory is a project.
    with (consumer / "package.json").open("x", encoding="utf-8") as marker:
        json.dump({"private": True}, marker)
    run_npm(work, consumer, "install", "--no-save", "--package-lock=false",
            *(p.resolve(strict=True) for p in archives))
    return consumer / "node_modules"


def npm_package(bundle, rid, version, work, output):
    manifest = npm_manifest(rid, version)
    name = manifest["name"]
    package = work / "npm"
    shutil.copytree(bundle, package / "native")
    for filename in native.CORE_NOTICES:
        target = package / filename
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(bundle / filename, target)
    (package / "package.json").write_text(json.dumps(manifest), encoding="utf-8")
    (package / "faber.cjs").write_text(NPM_LAUNCHER, encoding="utf-8", newline="\n")
    run_npm(work, package, "pack", "--silent", "--pack-destination", output)
    tarball = output / f"{name}-{version}.tgz"
    modules = install_npm_tarballs(work, tarball)
    installed = json.loads((modules / name / "package.json").read_text(encoding="utf-8"))
    if installed.get("license") != native.LICENSE_EXPRESSION:
        raise RuntimeError("Installed npm package has an incorrect license")
    for filename in native.CORE_NOTICES:
        if (modules / name / filename).read_bytes() != (bundle / filename).read_bytes():
            raise RuntimeError(f"Installed npm notice differs from bundle: {filename}")
    launcher = modules / ".bin" / ("faber.cmd" if os.name == "nt" else "faber")
    verify_install(bundle, modules / name / "native", launcher, core=True)
    return tarball


def write_wheel(bundle, version, tag, output, *, core=False):
    # Build a platform wheel without rebuilding, patching or downloading native code.
    stem = f"faber_cli-{version}"
    info = f"{stem}.dist-info"
    wheel = output / f"{stem}-py3-none-{tag}.whl"
    record = io.StringIO()
    writer = csv.writer(record, lineterminator="\n")
    notices = (native.CORE_NOTICES if core else native.CLI_NOTICES) + native.RUNTIME_NOTICES
    with ZipFile(wheel, "w", compression=ZIP_DEFLATED) as archive:
        def add(name, data):
            if isinstance(data, Path):
                archive.write(data, name)  # Retain Unix executable permissions.
                content = data.read_bytes()
            else:
                content = data.encode("utf-8")
                archive.writestr(name, content)
            digest = base64.urlsafe_b64encode(hashlib.sha256(content).digest()).rstrip(b"=")
            writer.writerow((name, "sha256=" + digest.decode("ascii"), len(content)))

        add("faber_cli/__init__.py", PYTHON_LAUNCHER)
        for path in files(bundle):
            add("faber_cli/native/" + path.relative_to(bundle).as_posix(), path)
        add(f"{info}/WHEEL", f"Wheel-Version: 1.0\nGenerator: Faber\nRoot-Is-Purelib: false\nTag: py3-none-{tag}\n")
        add(f"{info}/METADATA", "Metadata-Version: 2.4\nName: faber-cli\n"
            f"Version: {version}\nRequires-Python: >=3.9\nLicense-Expression: {native.LICENSE_EXPRESSION}\n"
            "Project-URL: Source, https://github.com/fengb3/Faber\n"
            + "".join(f"License-File: {name}\n" for name in notices))
        for name in notices:
            add(f"{info}/licenses/{name}", bundle / name)
        add(f"{info}/entry_points.txt", "[console_scripts]\nfaber = faber_cli:main\n")
        writer.writerow((f"{info}/RECORD", "", ""))
        archive.writestr(f"{info}/RECORD", record.getvalue())
    return wheel


def python_package(bundle, rid, version, work, output, *, core=False):
    tag = PLATFORMS[rid][2]
    if rid == "osx-arm64":
        # Claim only the tested macOS major or newer.
        tag = tag.format(int(platform.mac_ver()[0].split(".")[0]))
    if rid == "linux-x64":
        probe = write_wheel(bundle, version, tag, work, core=core)
        audit = subprocess.check_output([sys.executable, "-m", "auditwheel", "show", probe], text=True)
        print(audit, flush=True)
        compatible = re.search(r'consistent with the following platform tag: "(manylinux_2_\d+_x86_64)"',
                               " ".join(audit.split()))
        if not compatible:
            raise RuntimeError("No confirmed manylinux tag for this payload")
        tag = compatible.group(1)
    wheel = write_wheel(bundle, version, tag, output, core=core)
    install_wheel(bundle, wheel, work, core=core)
    return wheel


def install_wheel(bundle, wheel, work, *, core=False):
    env = work / "venv"
    native.run(sys.executable, "-m", "venv", env, env=packaging_env(work))
    scripts = env / ("Scripts" if os.name == "nt" else "bin")
    python = scripts / ("python.exe" if os.name == "nt" else "python")
    native.run(python, "-I", "-m", "pip", "--isolated", "install", "--no-index",
               "--no-deps", "--no-cache-dir", "--disable-pip-version-check", wheel,
               env=packaging_env(work))
    install = subprocess.check_output([python, "-I", "-c",
                                       "import sysconfig;print(sysconfig.get_path('platlib'))"], text=True)
    launcher = scripts / ("faber.exe" if os.name == "nt" else "faber")
    verify_install(bundle, Path(install.strip()) / "faber_cli/native", launcher, core=core)
    return launcher


def checksums(output, artifacts):
    manifest = output / "SHA256SUMS"
    with manifest.open("x", encoding="utf-8", newline="\n") as stream:
        for path in sorted(artifacts, key=lambda p: p.relative_to(output).as_posix()):
            name = path.relative_to(output).as_posix()
            stream.write(f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {name}\n")
    verify_checksums(output, artifacts)


def verify_checksums(output, artifacts):
    remaining = {path.relative_to(output).as_posix() for path in artifacts}
    for line in (output / "SHA256SUMS").read_text(encoding="utf-8").splitlines():
        expected, name = line.split("  ", 1)
        if name not in remaining:
            raise RuntimeError(f"Unexpected checksum entry: {name}")
        remaining.remove(name)
        if hashlib.sha256((output / name).read_bytes()).hexdigest() != expected:
            raise RuntimeError(f"Checksum mismatch: {name}")
        print(line, flush=True)
    if remaining:
        raise RuntimeError(f"Missing checksums: {sorted(remaining)}")


def rehearse(rid, output):
    if rid != native.current_rid():
        raise SystemExit(f"Run on {rid}, not {native.current_rid()}")
    if output.exists() and any(output.iterdir()):
        raise SystemExit(f"Use an empty output directory: {output}")
    version = ET.parse(native.CLI).findtext("PropertyGroup/Version")
    archive = native.build(rid, output, verify=True)
    with tempfile.TemporaryDirectory(prefix="faber-rehearsal-") as tmp:
        work = Path(tmp)
        bundle = work / "native"
        shutil.unpack_archive(archive, bundle)
        npm = npm_package(bundle, rid, version, work, output)
        wheel = python_package(bundle, rid, version, work, output, core=True)
        packages = [output / "packages" / f"{name}.{version}.nupkg"
                    for name in ("Faber.Cli", f"Faber.Cli.{rid}", "Faber.Sdk")]
        checksums(output, [archive, npm, wheel, *packages])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", required=True, choices=native.SUPPORTED)
    parser.add_argument("--output", type=Path, help="empty local staging directory")
    args = parser.parse_args()
    rehearse(args.rid, (args.output or native.ROOT / "artifacts/rehearsal" / args.rid).resolve())

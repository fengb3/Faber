"""Build the native CLI bundle, matching .NET tool packages and driver SDK on this platform."""
import argparse
import hashlib
from pathlib import Path
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "src/Faber.Cli/Faber.Cli.csproj"
SDK = ROOT / "src/Faber.Sdk/Faber.Sdk.csproj"
SUPPORTED = ("win-x64", "linux-x64", "osx-arm64")
LICENSE_EXPRESSION = "AGPL-3.0-only"
PROJECT_NOTICES = ("LICENSE", "SOURCE.md", "licenses/Faber-MIT.txt")
CLI_NOTICES = PROJECT_NOTICES + (
    "THIRD-PARTY-NOTICES.md", "licenses/MQTTnet.txt", "licenses/Lit.txt", "licenses/MP4Box.txt",
    "licenses/BambuStudio-AGPL-3.0.txt", "licenses/SuperCli-MIT.txt",
)
CORE_NOTICES = PROJECT_NOTICES + ("CORE-NOTICES.md", "licenses/SuperCli-MIT.txt", "licenses/Lit.txt", "licenses/MP4Box.txt")
RUNTIME_NOTICES = ("licenses/dotnet/LICENSE.TXT", "licenses/dotnet/THIRD-PARTY-NOTICES.TXT",
                   "licenses/aspnetcore/LICENSE.txt", "licenses/aspnetcore/THIRD-PARTY-NOTICES.TXT",
                   "licenses/Microsoft.Extensions/THIRD-PARTY-NOTICES.TXT")


def clean_revision():
    # A local or modified checkout cannot be identified by a published version alone.
    if not (ROOT / ".git").exists():
        return None

    def git(*args):
        return subprocess.check_output(["git", *args], cwd=ROOT, text=True, stderr=subprocess.DEVNULL)

    try:
        if not git("status", "--porcelain", "--untracked-files=normal"):
            return git("rev-parse", "--verify", "HEAD").strip()
    except (FileNotFoundError, subprocess.CalledProcessError):
        pass
    return None


def source_notice(revision):
    data = (ROOT / "SOURCE.md").read_bytes()
    if revision:
        data += (f"\nFaber revision: `{revision}`\n\n"
                 f"Faber source: https://github.com/fengb3/Faber/archive/{revision}.tar.gz\n").encode()
    return data


def verify_licenses(feed, version, rid, unpacked, revision, *, combined=False, core=False):
    def expected(name):
        return source_notice(revision) if name == "SOURCE.md" else (ROOT / name).read_bytes()

    notices = CORE_NOTICES if core else CLI_NOTICES
    for name in notices:
        if (unpacked / name).read_bytes() != expected(name):
            raise RuntimeError(f"Bundle does not match repository: {name}")
    for name in RUNTIME_NOTICES:
        if not (unpacked / name).read_bytes().strip():
            raise RuntimeError(f"Empty runtime notice: {name}")

    for package in ("Faber.Cli", f"Faber.Cli.{rid}", "Faber.Sdk"):
        with ZipFile(feed / f"{package}.{version}.nupkg") as archive:
            spec = ET.fromstring(archive.read(f"{package}.nuspec"))
            if spec.findtext("{*}metadata/{*}license[@type='expression']") != LICENSE_EXPRESSION:
                raise RuntimeError(f"{package} must declare {LICENSE_EXPRESSION} in its nuspec")
            if core:
                for entry in archive.namelist():
                    if any(word in entry.lower() for word in ("bambu", "moonraker", "mqttnet", "/plugins/")):
                        raise RuntimeError(f"Unexpected driver file in {package}: {entry}")
            for name in (PROJECT_NOTICES if package == "Faber.Sdk" else notices):
                # The common index and SDK may come from a checkout with different line endings.
                actual, wanted = archive.read(name), expected(name)
                if combined and package in ("Faber.Cli", "Faber.Sdk"):
                    actual = actual.replace(b"\r\n", b"\n")
                    wanted = wanted.replace(b"\r\n", b"\n")
                if actual != wanted:
                    raise RuntimeError(f"{package} does not match repository: {name}")
            if package == f"Faber.Cli.{rid}":
                for name in notices + RUNTIME_NOTICES:
                    if archive.read(f"tools/any/{rid}/{name}") != (unpacked / name).read_bytes():
                        raise RuntimeError(f"{package} does not match bundle: {name}")


def run(*args, env=None):
    print("+", *args, flush=True)
    subprocess.run(args, cwd=ROOT, env=env, check=True)


def current_rid():
    system = {"Windows": "win", "Linux": "linux", "Darwin": "osx"}.get(platform.system())
    machine = platform.machine().lower()
    arch = {"amd64": "x64", "x86_64": "x64", "aarch64": "arm64"}.get(machine, machine)
    return f"{system}-{arch}"


def mac_counters(stage):
    # Point samples only. A child exit code alone cannot identify memory pressure.
    fields = []
    try:
        fields.append(f"disk_free_bytes={shutil.disk_usage(ROOT).free}")
        stats = subprocess.run(["/usr/bin/vm_stat"], check=True, capture_output=True, text=True, timeout=2)
        for line in stats.stdout.splitlines():
            name, _, value = line.partition(":")
            count = value.strip().removesuffix(".")
            if name in ("Pages free", "Pages active", "Pages occupied by compressor", "Swapouts") and count.isdecimal():
                fields.append(f"{name}={count}")
    except (OSError, subprocess.SubprocessError, UnicodeError):
        fields.append("unavailable")
    print(f"Fixture source {stage}: {', '.join(fields)}", flush=True)


def fixture_source(rid):
    if rid == "osx-arm64":
        mac_counters("before")
    started = time.monotonic()
    try:
        result = subprocess.check_output(["dotnet", "nuget", "locals", "global-packages", "--list",
                                          "--force-english-output"], cwd=ROOT, text=True)
    except subprocess.CalledProcessError as error:
        print(f"Fixture source query exit={error.returncode} after {time.monotonic() - started:.3f}s", flush=True)
        if rid == "osx-arm64":
            mac_counters("failed")
        raise
    print(f"Fixture source query exit=0 after {time.monotonic() - started:.3f}s", flush=True)
    return Path(result.split("global-packages: ", 1)[1].strip()).resolve()


def publish_test_drivers(rid, feed, version, temp):
    # Only the SDK under test comes from the release feed. The native host and both
    # official drivers restored the fixture's upstream dependencies on this machine.
    global_packages = fixture_source(rid)
    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    mapping = ET.SubElement(config, "packageSourceMapping")
    for key, path, pattern in (("release", feed, "Faber.Sdk"), ("upstream", global_packages, "*")):
        ET.SubElement(sources, "add", key=key, value=str(path))
        ET.SubElement(ET.SubElement(mapping, "packageSource", key=key), "package", pattern=pattern)
    config_path = temp / "author.config"
    ET.ElementTree(config).write(config_path, encoding="utf-8", xml_declaration=True)
    cache = temp / "author-cache"
    # Both variants consume this SDK. Only the set of services exported by the driver changes.
    for variant in ("stream", "legacy"):
        run("dotnet", "publish", ROOT / "tests/fixtures/StatusPlugin", "-c", "Release", "-r", rid,
            f"-p:FaberSdkPackageVersion={version}", f"-p:RestoreConfigFile={config_path}",
            f"-p:LegacyCameraOnly={variant == 'legacy'}",
            "--artifacts-path", temp / f"fixture-build-{variant}", "-o", temp / variant,
            env={**os.environ, "NUGET_PACKAGES": str(cache)})
    restored = cache / "faber.sdk" / version / f"faber.sdk.{version}.nupkg"
    built = feed / f"Faber.Sdk.{version}.nupkg"
    if hashlib.sha256(restored.read_bytes()).digest() != hashlib.sha256(built.read_bytes()).digest():
        raise RuntimeError("The third-party driver did not consume the freshly built Faber.Sdk package.")
    return temp / "stream", temp / "legacy"


def cleanup_publish_directory(directory):
    # Windows can briefly keep the executable locked after the smoke process exits.
    for delay in (0.1, 0.2, 0.4, 0.8):
        try:
            directory.cleanup()
            return
        except PermissionError as error:
            if getattr(error, "winerror", None) != 32:
                raise
            time.sleep(delay)
    directory.cleanup()


def verify_archive(archive, feed, version, rid, revision, temp, *, combined=False, core=False):
    framework = ET.parse(CLI).findtext("PropertyGroup/TargetFramework")
    exe = "faber.exe" if rid.startswith("win-") else "faber"
    unpacked = temp / "unpacked"
    if archive.suffix == ".zip":
        shutil.unpack_archive(archive, unpacked)
    else:
        shutil.unpack_archive(archive, unpacked, filter="data")
    verify_licenses(feed, version, rid, unpacked, revision, combined=combined, core=core)
    actual = subprocess.check_output([unpacked / exe, "--version"], text=True,
                                     env={**os.environ, "FABER_HOME": str(temp / "version-home")})
    if actual.strip() != version:
        raise RuntimeError(f"CLI reports {actual.strip()!r}, expected {version}")
    smoke = ROOT / "scripts/smoke_bundle.py"
    run(sys.executable, "-B", smoke, unpacked / exe, "--core" if core else "--bundle")
    tools = temp / "installed-tools"
    config = temp / "NuGet.Config"
    config.write_text("<configuration><packageSources><clear/></packageSources></configuration>",
                      encoding="utf-8")
    # The native RID package uses tools/any. On arm64 macOS .NET 10 otherwise
    # interprets "any" as a legacy framework and tries to fetch an x64 apphost.
    run("dotnet", "tool", "install", "Faber.Cli", "--version", version, "--tool-path", tools,
        "--framework", framework,
        "--configfile", config, "--add-source", feed,
        env={**os.environ, "NUGET_PACKAGES": str(temp / "nuget-cache")})
    # A native .NET 10 tool can be launched through faber.cmd on Windows.
    launcher = shutil.which("faber", path=str(tools))
    if not launcher:
        raise RuntimeError(f"dotnet tool install did not create a faber launcher in {tools}")
    run(sys.executable, "-B", smoke, launcher, *(("--core",) if core else ()))
    installed, = tools.rglob(f"tools/any/{rid}/{exe}")
    for path in unpacked.rglob("*"):
        if path.is_file() and (installed.parent / path.relative_to(unpacked)).read_bytes() != path.read_bytes():
            raise RuntimeError(f"Installed .NET tool differs from bundle: {path.relative_to(unpacked)}")
    fixtures = publish_test_drivers(rid, feed, version, temp)
    run(sys.executable, "-B", ROOT / "tests/plugins/third_party_smoke.py", unpacked / exe, *fixtures)

    return unpacked


def check_core_files(bundle, rid):
    exe = "faber.exe" if rid == "win-x64" else "faber"
    required = set(CORE_NOTICES + RUNTIME_NOTICES) | {exe}
    actual = {p.relative_to(bundle).as_posix() for p in bundle.rglob("*") if p.is_file()}
    optional = {"Faber.Sdk.xml"}
    if rid == "win-x64":
        optional.add("aspnetcorev2_inprocess.dll")  # Included by the ASP.NET Core runtime pack.
    extra = actual - required - optional
    if extra or required - actual or (bundle / "plugins").exists():
        raise RuntimeError(f"Invalid core inventory: extra={sorted(extra)}, missing={sorted(required - actual)}")


def build(rid, output, verify, *, preview_version=None):
    if rid != current_rid():
        raise SystemExit(f"Native AOT release for {rid} must run on that platform (current {current_rid()}).")
    project = ET.parse(CLI)
    version = project.findtext("PropertyGroup/Version")
    if preview_version:
        if preview_version != version + "-rc.1":
            raise ValueError("Preview must be the first release candidate for the project version")
        version = preview_version
    feed = output / "packages"
    feed.mkdir(parents=True, exist_ok=True)
    intermediates = ROOT / "artifacts" / "bundle-build" / rid
    if os.environ.get("FaberStrictBuild", "").lower() == "true":
        intermediates /= "strict"
    if preview_version:
        intermediates /= version
    common = ("-c", "Release", "--artifacts-path", intermediates, "-o", feed)
    if preview_version:
        common += (f"-p:Version={version}", "-p:FaberPreview=true")
    directory = tempfile.TemporaryDirectory(prefix="faber-publish-")
    try:
        temp = Path(directory.name)
        revision = clean_revision()
        if preview_version and not revision:
            raise SystemExit("Preview builds require a clean Git checkout")
        notice = temp / "SOURCE.md"
        notice.write_bytes(source_notice(revision))
        common += (f"-p:FaberSourceNotice={notice}",)
        publish = temp / "bundle"
        # Apple's Native AOT linker can produce a .dSYM directory even with DebugType=none.
        # Exclude it before the SDK packs PublishDir so every wrapper sees the same payload.
        run("dotnet", "pack", CLI, *common, "-r", rid, f"-p:PublishDir={publish}{os.sep}",
            "-p:DebugType=none", "-p:CopyOutputSymbolsToPublishDirectory=false",
            f"-p:FaberBuildPlugins={'true' if preview_version else 'false'}")
        run("dotnet", "pack", CLI, *common, "-p:FaberBuildPlugins=false")
        run("dotnet", "pack", SDK, *common)
        for package in (f"Faber.Cli.{rid}", "Faber.Cli", "Faber.Sdk"):
            if not (feed / f"{package}.{version}.nupkg").is_file():
                raise RuntimeError(f"Missing {package} package")
        if preview_version:
            for brand in ("bambu", "moonraker"):
                if not list((publish / "plugins" / brand).glob("*.supercli.json")):
                    raise RuntimeError(f"Missing {brand} manifest in native publication")
        else:
            check_core_files(publish, rid)
        archive = shutil.make_archive(str(output / f"faber-{version}-{rid}"),
                                      "zip" if rid.startswith("win-") else "gztar", publish)
        print(f"Bundle: {archive}", flush=True)
        if verify:
            verify_archive(Path(archive), feed, version, rid, revision, temp, core=not preview_version)
        return Path(archive)
    finally:
        cleanup_publish_directory(directory)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", choices=SUPPORTED, default=current_rid())
    parser.add_argument("--output", type=Path, help="default: artifacts/release/<rid>")
    parser.add_argument("--verify", action="store_true", help="also run the archive and a fresh tool installation")
    opts = parser.parse_args()
    if opts.rid not in SUPPORTED:
        parser.error(f"No release bundle configured for {opts.rid}")
    build(opts.rid, (opts.output or ROOT / "artifacts/release" / opts.rid).resolve(), opts.verify)

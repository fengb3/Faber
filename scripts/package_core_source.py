"""Stage the independent core build inputs without vendor driver sources or resources."""

import argparse
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

from scripts import publish_bundle as native


FILES = (
    ".editorconfig", "Directory.Build.props", "global.json", "README.md",
    "install.txt", "docs/cli.md", "docs/plugin-install.md", "scripts/Faber.RuntimeNotices.targets",
    "scripts/publish_bundle.py", "scripts/rehearse_release.py", "scripts/smoke_bundle.py",
    "scripts/auditwheel-requirements.txt", "tests/plugins/third_party_smoke.py",
    "src/Faber.Dashboard/index.html", "src/Faber.Dashboard/package.json", "src/Faber.Dashboard/package-lock.json",
    "src/Faber.Dashboard/tsconfig.json", "src/Faber.Dashboard/vite.config.js",
    *native.CORE_NOTICES,
)
TREES = ("src/Faber.Cli", "src/Shared", "src/Faber.Dashboard/src", "src/Faber.Sdk", "tests/fixtures/StatusPlugin")


def package(output):
    root = native.ROOT
    inputs = [root / name for name in FILES]
    for tree in TREES:
        source = root / tree
        inputs.extend(path for path in source.rglob("*") if path.is_file()
                      and not {"bin", "obj", ".git"}.intersection(path.relative_to(source).parts)
                      and path.suffix in (".cs", ".csproj", ".md", ".json", ".ts", ".css"))
    output.parent.mkdir(parents=True, exist_ok=True)
    with ZipFile(output, "x", compression=ZIP_DEFLATED) as archive:
        for path in sorted(inputs):
            if path.is_symlink():
                raise ValueError(f"Source input is a symbolic link: {path}")
            archive.write(path, path.relative_to(root).as_posix())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    package(args.output.resolve())

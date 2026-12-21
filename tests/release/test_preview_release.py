"""The public preview path must stay separate from private local rehearsals."""

from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from scripts import preview_release as preview
from scripts import rehearse_release as rehearsal


class PreviewTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def test_preview_packages_are_scoped_and_pinned(self):
        main = preview.manifest()
        self.assertEqual(main["name"], "@fengb3/faber")
        self.assertEqual(main["bin"], {"faber": "faber.cjs"})
        self.assertEqual(main["optionalDependencies"], {
            "@fengb3/faber-win32-x64": "0.3.6-rc.1",
            "@fengb3/faber-linux-x64": "0.3.6-rc.1",
            "@fengb3/faber-darwin-arm64": "0.3.6-rc.1",
        })
        for rid, (system, cpu, _) in rehearsal.PLATFORMS.items():
            package = preview.manifest(rid)
            self.assertEqual(package["os"], [system])
            self.assertEqual(package["cpu"], [cpu])
            self.assertNotIn("bin", package)
            self.assertIn(package["name"], main["optionalDependencies"])
            for data in (main, package):
                self.assertEqual(data["license"], "AGPL-3.0-only")
                self.assertEqual(data["version"], "0.3.6-rc.1")
                self.assertEqual(data["publishConfig"], {"access": "public", "tag": "rc"})
                self.assertNotIn("scripts", data)
            self.assertTrue(rehearsal.npm_manifest(rid, "0.3.6-rc.1")["private"])

    def test_python_preview_uses_canonical_version_everywhere(self):
        bundle = self.root / "bundle"
        for name in preview.native.CLI_NOTICES + preview.native.RUNTIME_NOTICES:
            path = bundle / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"notice")
        wheel = rehearsal.write_wheel(bundle, preview.PY_VERSION, "win_amd64", self.root)
        self.assertEqual(wheel.name, "faber_cli-0.3.6rc1-py3-none-win_amd64.whl")
        with ZipFile(wheel) as archive:
            lines = archive.read("faber_cli-0.3.6rc1.dist-info/METADATA").splitlines()
            self.assertIn(b"Version: 0.3.6rc1", lines)
            self.assertIn(b"License-Expression: AGPL-3.0-only", lines)

    def test_preview_requires_clean_source_and_native_host(self):
        with patch.object(preview.native, "clean_revision", return_value=None), \
                patch.object(preview.native, "build") as build:
            with self.assertRaisesRegex(SystemExit, "clean"):
                preview.build(preview.native.current_rid(), self.root)
            build.assert_not_called()
        with patch.object(preview.native, "current_rid", return_value="win-x64"):
            with self.assertRaisesRegex(SystemExit, "win-x64"):
                preview.build("osx-arm64", self.root)

    def test_collect_selects_one_common_set_and_three_runtime_packages(self):
        for tag in ("win_amd64", "manylinux_2_34_x86_64", "macosx_15_0_arm64"):
            (self.root / f"faber_cli-0.3.6rc1-py3-none-{tag}.whl").touch()
        files = set()
        for rid in preview.native.SUPPORTED:
            local = preview.filenames(rid, self.root)
            self.assertEqual(len(local), 7)
            files.update(local)
        self.assertEqual(len(files), 15)
        self.assertEqual(len([name for name in files if name.endswith(".nupkg")]), 5)
        self.assertEqual(len([name for name in files if name.endswith(".tgz")]), 4)
        self.assertEqual(len([name for name in files if name.endswith(".whl")]), 3)
        groups = [preview.delivery_files(rid, self.root) for rid in preview.native.SUPPORTED]
        self.assertEqual([len(group) for group in groups], [4, 7, 4])
        self.assertEqual(set.union(*groups), files)
        self.assertIn(preview.tarball(), groups[1])
        self.assertIn("packages/Faber.Sdk.0.3.6-rc.1.nupkg", groups[1])

    def test_unexpected_native_file_must_not_be_distributed(self):
        (self.root / "local.log").touch()
        with self.assertRaisesRegex(RuntimeError, "Unexpected file"):
            preview.check_native_files(self.root, "win-x64")

    def test_windows_preview_rejects_the_iis_hosting_module(self):
        (self.root / "aspnetcorev2_inprocess.dll").touch()
        with self.assertRaisesRegex(RuntimeError, "aspnetcorev2_inprocess.dll"):
            preview.check_native_files(self.root, "win-x64")

    def test_macos_debug_bundle_is_rejected_before_upload(self):
        symbols = self.root / "faber.dSYM/Contents/Info.plist"
        symbols.parent.mkdir(parents=True)
        symbols.touch()
        with self.assertRaisesRegex(RuntimeError, "faber.dSYM/Contents/Info.plist"):
            preview.check_native_files(self.root, "osx-arm64")

    def test_verify_requires_the_manifest_from_collection_before_installing(self):
        (self.root / "SHA256SUMS").write_bytes(b"tampered")
        with patch.object(preview, "revision", return_value="a" * 40), \
                patch.object(preview.native, "verify_archive") as install:
            with self.assertRaisesRegex(RuntimeError, "manifest differs"):
                preview.verify(self.root, "0" * 64)
            install.assert_not_called()

    def test_reject_missing_foreign_or_extra_packages(self):
        for name in ("other.nupkg", "Faber.Sdk.0.2.0.nupkg"):
            (self.root / name).write_bytes(b"not a preview")
        with self.assertRaisesRegex(RuntimeError, "inventory"):
            preview.check_inventory(self.root, {"expected.nupkg"})

    def test_preview_rejects_an_existing_output(self):
        (self.root / "unrelated").touch()
        with self.assertRaisesRegex(SystemExit, "empty"):
            preview.collect(self.root / "inputs", self.root)
        self.assertTrue((self.root / "unrelated").exists())

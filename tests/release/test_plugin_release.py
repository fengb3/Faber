"""Exercise cross-platform release inventory, SDK selection and pinned upstream inputs."""

import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from scripts import plugin_release as release, publish_bundle as native, publish_plugin as plugin


class PluginReleaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.revision = "a" * 40

    def make_input(self, rid, key="moonraker", preview=False):
        folder = self.root / rid
        folder.mkdir()
        project = plugin.projects()[key]
        version = plugin.version_of(project) + ("-rc.1" if preview else "")
        path = folder / plugin.package_name(key, rid, version)
        library = project.stem + plugin.LIBRARY_EXTENSIONS[rid]
        with ZipFile(path, "w") as archive:
            for name in plugin.notices(project):
                archive.write(native.ROOT / name, name)
            for name in plugin.RUNTIME:
                archive.writestr(name, "fixture")
            archive.writestr("SOURCE.md", native.source_notice(self.revision))
            archive.writestr(library, "synthetic library")
            archive.writestr(project.stem + ".supercli.json", json.dumps({
                "schemaVersion": 2, "abiVersion": 2, "rid": rid, "library": library,
                "exports": [{"contractId": plugin.DRIVER_CONTRACT, "key": key + "/lan"}]}))
        release.catalog(folder, [rid], self.revision, preview=preview, selected=[key], create=True)
        return path

    def test_driver_only_release_includes_exactly_one_zip_per_platform_and_source(self):
        for preview in (False, True):
            with self.subTest(preview=preview), patch.object(native, "clean_revision", return_value=self.revision):
                inputs = self.root / str(preview)
                inputs.mkdir()
                with patch.object(self, "root", inputs):
                    files = [self.make_input(rid, preview=preview) for rid in native.SUPPORTED]
                output = inputs / "release"
                release.assemble(inputs, output, ["moonraker"], preview)
                self.assertEqual({p.name for p in output.iterdir()},
                                 {p.name for p in files} | {"catalog.json", "SOURCE.md", "SHA256SUMS"})
                items = json.loads((output / "catalog.json").read_bytes())["packages"]
                self.assertEqual({p["rid"] for p in items}, set(native.SUPPORTED))
                self.assertIn(self.revision.encode(), (output / "SOURCE.md").read_bytes())
                for item in items:
                    self.assertEqual(item["abiVersion"], 2)
                    self.assertEqual(item["sdkVersion"], plugin.version_of(native.SDK))
                    self.assertEqual(item["version"].endswith("-rc.1"), preview)
                    self.assertEqual(item["sha256"], hashlib.sha256((output / item["file"]).read_bytes()).hexdigest())

    def test_mixed_source_and_modified_catalog_fail(self):
        rid = "win-x64"
        folder = self.make_input(rid).parent
        with self.assertRaisesRegex(ValueError, "revision"):
            release.catalog(folder, [rid], "f" * 40, selected=["moonraker"])
        catalog = folder / "catalog.json"
        data = json.loads(catalog.read_bytes())
        data["packages"][0]["abiVersion"] = 999
        catalog.write_text(json.dumps(data), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Invalid catalog"):
            release.catalog(folder, [rid], self.revision, selected=["moonraker"])

    def test_fixed_bambu_inputs_and_license_match_documented_lf_hashes(self):
        hashes = {
            "src/Faber.Drivers.Bambu/BambuModels.g.cs": "be8ae4ca6877f8a0c2e68f9767df756750ca0e33518c5bda1256610fb61169c9",
            "src/Faber.Drivers.Bambu/printer.cer": "36f2bcee347ec7adce719b5fd350099591a4d3d0ec4e039c7019890d78e152a0",
            "licenses/BambuStudio-AGPL-3.0.txt": "57c8ff33c9c0cfc3ef00e650a1cc910d7ee479a8bc509f6c9209a7c2a11399d6",
        }
        notice = (native.ROOT / "THIRD-PARTY-NOTICES.md").read_bytes()
        for name, expected in hashes.items():
            content = (native.ROOT / name).read_bytes().replace(b"\r\n", b"\n")
            self.assertEqual(hashlib.sha256(content).hexdigest(), expected)
            self.assertIn(expected.encode(), notice)
        self.assertTrue({"THIRD-PARTY-NOTICES.md", "licenses/BambuStudio-AGPL-3.0.txt",
                         "scripts/import_bambu_models.py", "licenses/MQTTnet.txt"}.issubset(
                             plugin.notices(plugin.projects()["bambu"])))

"""Exercise the offline Bambu model importer using local printer fixtures."""

import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "scripts/import_bambu_models.py"
REVISION = "0123456789abcdef" * 2 + "01234567"
BASELINE = "00.00.00.00"


def model(model_id="N6", prefix="20P"):
    return {
        BASELINE: {
            "model_id": model_id,
            "printer_type": model_id,
            "sn_prefix": prefix,
            "subseries": [f"{model_id}-V2"],
            "fan": {
                "-1": {"3": "Chamber"},
                "0": {
                    "mode_name": "Studio copy that must stay out of the generated file",
                    "2": "Left(Aux)",
                    "10": {"-1": "Right(Aux)", "1": "Right(Filter)"},
                },
            },
            "print": {"support_chamber": True, "support_chamber_temp_edit": False},
        },
    }


def reverse_keys(value):
    if isinstance(value, dict):
        return {key: reverse_keys(item) for key, item in reversed(value.items())}
    return value


class BambuModelsImporterTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.printers = self.root / "printers"
        self.printers.mkdir()
        self.output = self.root / "BambuModels.g.cs"

    def write_json(self, name, value):
        (self.printers / name).write_text(json.dumps(value), encoding="utf-8")

    def run_import(self):
        return subprocess.run(
            [sys.executable, "-B", str(SCRIPT), str(self.printers),
             "--revision", REVISION, "--output", str(self.output)],
            capture_output=True, text=True, check=False,
        )

    def successful_import(self):
        result = self.run_import()
        self.assertEqual(result.returncode, 0, result.stderr)
        return self.output.read_bytes()

    def test_sorts_models_and_numeric_keys_without_copying_unrelated_inputs(self):
        n6 = model()
        o1c = model("O1C", "31B")
        self.write_json("a.json", o1c)
        self.write_json("z.json", n6)
        original = self.successful_import()
        self.assertLess(original.index(b'"N6"'), original.index(b'"O1C"'))
        self.assertIn(REVISION.encode("ascii"), original)
        self.assertIn(b"BambuFanPosition.Left", original)
        self.assertIn(b"BambuFanPurpose.Filter", original)
        self.assertIn(b"new(-1, 3, null", original)
        self.assertIn(b"new(0, 10, -1", original)
        self.assertNotIn(b"Studio copy", original)

        n6["01.02.03.04"] = {
            "display_name": "Unrelated model description",
            "print": {"support_aux_fan": False},
            "fan": {"0": {"description": "Updated mode description"}},
        }
        self.write_json("a.json", reverse_keys(n6))
        self.write_json("z.json", reverse_keys(o1c))
        self.write_json("filaments_blacklist.json", {"blacklist": ["test"]})
        self.write_json("version.json", {"version": "01.02.03.04"})
        (self.printers / "fixture.gcode").write_text("Unrelated asset", encoding="utf-8")
        self.assertEqual(original, self.successful_import())

    def test_allows_the_known_prefix_collision_without_dropping_either_model(self):
        self.write_json("one.json", model("O1C", "31B"))
        self.write_json("two.json", model("O1C2", "31B"))
        generated = self.successful_import()
        self.assertIn(b'"O1C"', generated)
        self.assertIn(b'"O1C2"', generated)
        self.assertEqual(generated.count(b'"31B"'), 2)

    def test_explicit_non_fdm_model_keeps_identity_but_omits_fdm_capabilities(self):
        config = model("N8", "35F")
        config[BASELINE]["printer_modes"] = ["laser"]
        self.write_json("N8.json", config)
        generated = self.successful_import()
        self.assertIn(b'new("N8", "N8", "35F"', generated)
        self.assertIn(b"false, new(null, null, null)", generated)
        self.assertNotIn(b"BambuFanPurpose", generated)
        self.assertNotIn(b"laser", generated)

    def test_bed_leveling_rejects_unknown_modes_and_firmware_overrides(self):
        config = model()
        config[BASELINE]["print"]["support_bed_leveling"] = 2
        self.write_json("invalid.json", config)
        previous = self.successful_import()
        for mode in (True, -1, 3, "2", None):
            with self.subTest(mode=mode):
                config[BASELINE]["print"]["support_bed_leveling"] = mode
                self.write_json("invalid.json", config)
                self.assert_failed_import("print.support_bed_leveling", previous)
        config[BASELINE]["print"]["support_bed_leveling"] = 2
        config["01.02.03.04"] = {"print": {"support_bed_leveling": 1}}
        self.write_json("invalid.json", config)
        self.assert_failed_import("01.02.03.04.print.support_bed_leveling", previous)

    def test_invalid_inputs_leave_the_previous_table_intact(self):
        self.write_json("base.json", model())
        previous = self.successful_import()
        invalid_cases = (
            (model(), "model_id"),
            ({"01.02.03.04": model()[BASELINE]}, BASELINE),
            ({BASELINE: {"model_id": "invalid"}}, "printer_type"),
            (model("N7") | {"01.02.03.04": {"print": {"support_chamber": False}}},
             "01.02.03.04.print.support_chamber"),
            (model("N7") | {"01.02.03.04": {"fan": {"0": {"10": {"1": "Right(Filter)"}}}}},
             "01.02.03.04.fan.0.10"),
            ({BASELINE: model("N7")[BASELINE] | {"fan": {"0": {"10": {"1": "Right(Unknown)"}}}}},
             "fan.0.10.1"),
        )
        for invalid, field in invalid_cases:
            with self.subTest(field=field):
                self.write_json("invalid.json", invalid)
                self.assert_failed_import(field, previous)

        (self.printers / "invalid.json").write_text('{"broken":', encoding="utf-8")
        self.assert_failed_import("line", previous)

    def test_damaged_model_alongside_a_valid_model_keeps_the_previous_table(self):
        self.write_json("N6.json", model())
        for damaged in ([], {}):
            with self.subTest(damaged=damaged):
                self.write_json("N7.json", model("N7", "22E"))
                previous = self.successful_import()
                self.assertIn(b'"N7"', previous)
                self.write_json("N7.json", damaged)
                result = self.run_import()
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(str(self.printers / "N7.json"), result.stderr)
                self.assertEqual(previous, self.output.read_bytes())

    def test_identifiable_model_without_versioned_baseline_keeps_the_previous_table(self):
        config = model("N7", "22E")
        self.write_json("base.json", model())
        self.write_json("invalid.json", config)
        previous = self.successful_import()
        self.write_json("invalid.json", {
            key: config[BASELINE][key] for key in ("model_id", "printer_type", "sn_prefix")
        })
        self.assert_failed_import(BASELINE, previous)

    def test_duplicate_catalog_keys_cannot_hide_invalid_values_or_remove_entries(self):
        config = model("N7", "22E")
        self.write_json("base.json", model())
        self.write_json("invalid.json", config)
        previous = self.successful_import()
        baseline = json.dumps(config[BASELINE])
        document = json.dumps(config)
        duplicates = (
            ('"2": "Left(Aux)"', '"2": "Right(Unknown)", "2": "Left(Aux)"', "fan.0.2"),
            ('"0": {', '"0": {"3": "Chamber"}, "0": {', "fan.0"),
            ('"1": "Right(Filter)"', '"1": "Right(Unknown)", "1": "Right(Filter)"', "fan.0.10.1"),
            ('"model_id": "N7"', '"model_id": "N6", "model_id": "N7"', "model_id"),
            ('"support_chamber": true', '"support_chamber": false, "support_chamber": true',
             "print.support_chamber"),
            (f'"{BASELINE}": {baseline}', f'"{BASELINE}": {{}}, "{BASELINE}": {baseline}', BASELINE),
        )
        for source, replacement, field in duplicates:
            with self.subTest(field=field):
                invalid = document.replace(source, replacement, 1)
                self.assertNotEqual(document, invalid)
                (self.printers / "invalid.json").write_text(invalid, encoding="utf-8")
                self.assert_failed_import(field, previous)

    def test_ignores_duplicate_keys_in_unused_metadata(self):
        config = model()
        self.write_json("base.json", config)
        previous = self.successful_import()
        document = json.dumps(config).replace('"mode_name":', '"mode_name": "Ignored", "mode_name":')
        (self.printers / "base.json").write_text(document, encoding="utf-8")
        self.assertEqual(previous, self.successful_import())

    def test_ignores_repeated_firmware_containers_with_only_unused_metadata(self):
        self.write_json("base.json", model())
        previous = self.successful_import()
        overlay = (
            '{"print":{"description":"old"},"print":{"description":"new"},'
            '"fan":{"0":{"description":"old"},"0":{"description":"new"}},'
            '"fan":{"0":{"description":"another supported text update"}}}'
        )
        document = json.dumps(model())[:-1] + f', "01.02.03.04": {overlay}}}'
        (self.printers / "base.json").write_text(document, encoding="utf-8")
        self.assertEqual(previous, self.successful_import())

    def test_repeated_firmware_containers_cannot_hide_catalog_overrides(self):
        self.write_json("base.json", model())
        previous = self.successful_import()
        version = "01.02.03.04"
        duplicates = (
            ('{"print":{},"print":{"support_chamber":false},"print":{"description":"new"}}',
             "print.support_chamber"),
            ('{"fan":{"0":{"2":"Left(Aux)"}},"fan":{"0":{"description":"new"}}}',
             "fan.0.2"),
            ('{"fan":{"0":{"2":"Left(Aux)"},"0":{"description":"new"}}}',
             "fan.0.2"),
        )
        for overlay, field in duplicates:
            with self.subTest(overlay=overlay):
                document = json.dumps(model("N7", "22E"))[:-1] + f', "{version}": {overlay}}}'
                (self.printers / "invalid.json").write_text(document, encoding="utf-8")
                self.assert_failed_import(f"{version}.{field}", previous)

    def assert_failed_import(self, field, previous):
        result = self.run_import()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("invalid.json", result.stderr)
        self.assertIn(field, result.stderr)
        self.assertEqual(previous, self.output.read_bytes())

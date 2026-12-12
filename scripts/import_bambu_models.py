"""Generate Faber's offline model catalog from a Bambu Studio printers directory."""

import argparse
from dataclasses import dataclass
import json
from pathlib import Path
import re
import tempfile


BASELINE = "00.00.00.00"
VERSION = re.compile(r"[0-9]{2}(\.[0-9]{2}){3}")
MODEL_TOKEN = re.compile(r"[A-Za-z0-9_-]+")
INTEGER_KEY = re.compile(r"-?[0-9]+")
IDENTITY_FIELDS = ("model_id", "printer_type", "subseries", "sn_prefix", "printer_modes")
CHAMBER_FIELDS = (
    "support_chamber",
    "support_chamber_temp_display",
    "support_chamber_temp_edit",
)
FAN_LABELS = {
    "Left(Aux)": ("Left", "Auxiliary"),
    "Left(Heating)": ("Left", "Heating"),
    "Right(Aux)": ("Right", "Auxiliary"),
    "Right(Filter)": ("Right", "Filter"),
    "Right(Heating)": ("Right", "Heating"),
    "Chamber": (None, "Chamber"),
    "Exhaust": (None, "Exhaust"),
    "Filter": (None, "Filter"),
}


class JsonObject(dict):
    def __init__(self, pairs):
        super().__init__()
        self.duplicates = set()
        for key, value in pairs:
            if key in self:
                self.duplicates.add(key)
            self[key] = value


@dataclass(frozen=True)
class Model:
    id: str
    printer_type: str
    prefix: str
    subseries: list[str]
    supports_fdm: bool | None
    fans: list
    chamber: tuple


def require_object(value, field):
    if not isinstance(value, dict):
        raise ValueError(f"{field}: expected an object")
    return value


def duplicate_key(value, relevant):
    if isinstance(value, JsonObject):
        return next((key for key in sorted(value.duplicates) if relevant(key)), None)
    return None


def reject_duplicate_keys(value, field, relevant):
    key = duplicate_key(value, relevant)
    if key is not None:
        path = f"{field}.{key}" if field else key
        raise ValueError(f"{path}: duplicate JSON key")


def model_token(value, field):
    if not isinstance(value, str) or not MODEL_TOKEN.fullmatch(value):
        raise ValueError(f"{field}: expected a nonempty model identifier")
    return value


def identifier_list(value, field):
    if not isinstance(value, list):
        raise ValueError(f"{field}: expected an array")
    return [model_token(item, f"{field}[{index}]") for index, item in enumerate(value)]


def numeric_entries(value, field, minimum):
    fields = require_object(value, field)
    reject_duplicate_keys(fields, field, INTEGER_KEY.fullmatch)
    entries = {}
    for key, item in fields.items():
        if not INTEGER_KEY.fullmatch(key):
            continue
        number = int(key)
        if not minimum <= number <= 2147483647 or number in entries:
            raise ValueError(f"{field}.{key}: invalid or duplicate numeric key")
        entries[number] = item
    return sorted(entries.items())


def fan_mappings(value):
    for mode, parts in numeric_entries(value, "fan", -1):
        for part, label in numeric_entries(parts, f"fan.{mode}", 0):
            field = f"fan.{mode}.{part}"
            if isinstance(label, dict):
                submodes = numeric_entries(label, field, -1)
                if not submodes:
                    raise ValueError(f"{field}: expected at least one numeric submode")
                for submode, sublabel in submodes:
                    position, purpose = fan_label(sublabel, f"{field}.{submode}")
                    yield mode, part, submode, position, purpose
            else:
                position, purpose = fan_label(label, field)
                yield mode, part, None, position, purpose


def fan_label(label, field):
    if not isinstance(label, str) or label not in FAN_LABELS:
        raise ValueError(f"{field}: unknown fan value {label!r}")
    return FAN_LABELS[label]


def changed_field(overlay):
    for field in IDENTITY_FIELDS:
        if field in overlay:
            return field
    # A repeated container can hide an earlier firmware override.
    repeated_container = duplicate_key(overlay, ("print", "fan").__contains__)
    if repeated_container is not None:
        return repeated_container
    if "print" in overlay:
        capabilities = overlay["print"]
        if not isinstance(capabilities, dict):
            return "print"
        for field in CHAMBER_FIELDS:
            if field in capabilities:
                return f"print.{field}"
    if "fan" in overlay:
        fan = overlay["fan"]
        if not isinstance(fan, dict):
            return "fan"
        repeated_mode = duplicate_key(fan, INTEGER_KEY.fullmatch)
        if repeated_mode is not None:
            return f"fan.{repeated_mode}"
        for mode, parts in fan.items():
            if not INTEGER_KEY.fullmatch(mode):
                continue
            if not isinstance(parts, dict):
                return f"fan.{mode}"
            for part in parts:
                if INTEGER_KEY.fullmatch(part):
                    return f"fan.{mode}.{part}"
    return None


def read_model(document):
    if not isinstance(document, dict):
        return None
    versions = sorted(key for key in document if VERSION.fullmatch(key))
    reject_duplicate_keys(document, "", VERSION.fullmatch)
    if BASELINE not in document:
        has_identity = "model_id" in document or {"printer_type", "sn_prefix"} <= document.keys()
        has_versioned_fields = any(
            isinstance(document[version], dict) and changed_field(document[version])
            for version in versions
        )
        if has_identity or has_versioned_fields:
            raise ValueError(f"{BASELINE}: model is missing its baseline")
        return None

    baseline = require_object(document[BASELINE], BASELINE)
    reject_duplicate_keys(baseline, BASELINE, (IDENTITY_FIELDS + ("print", "fan")).__contains__)
    model_id = model_token(baseline.get("model_id"), "model_id")
    printer_type = model_token(baseline.get("printer_type"), "printer_type")
    prefix = model_token(baseline.get("sn_prefix"), "sn_prefix")
    if not re.fullmatch(r"[A-Z0-9]{3}", prefix):
        raise ValueError("sn_prefix: expected three uppercase alphanumeric characters")
    subseries = identifier_list(baseline.get("subseries", []), "subseries")
    modes = baseline.get("printer_modes")
    supports_fdm = None
    if "printer_modes" in baseline:
        supports_fdm = "fdm" in identifier_list(modes, "printer_modes")

    capabilities = require_object(baseline.get("print", {}), "print")
    reject_duplicate_keys(capabilities, "print", CHAMBER_FIELDS.__contains__)
    for field in CHAMBER_FIELDS:
        if field in capabilities and not isinstance(capabilities[field], bool):
            raise ValueError(f"print.{field}: expected a boolean")
    chamber = tuple(capabilities.get(field) for field in CHAMBER_FIELDS)
    fans = list(fan_mappings(baseline.get("fan", {})))

    for version in versions:
        if version != BASELINE:
            field = changed_field(require_object(document[version], version))
            if field is not None:
                raise ValueError(f"{version}.{field}: firmware override requires review")

    # Keep the identity of an explicitly non-FDM model while excluding its FDM capabilities.
    if supports_fdm is False:
        fans = []
        chamber = (None, None, None)
    return Model(model_id, printer_type, prefix, sorted(set(subseries)), supports_fdm, fans, chamber)


def read_models(directory):
    models = {}
    for path in sorted(directory.iterdir()):
        if not path.is_file() or path.suffix != ".json":
            continue
        try:
            document = json.loads(path.read_bytes(), object_pairs_hook=JsonObject)
            model = read_model(document)
            if model is None:
                continue
            if model.id in models:
                raise ValueError(f"model_id: duplicate model {model.id!r}, first seen in {models[model.id][0].name}")
            models[model.id] = (path, model)
        except (OSError, ValueError) as exc:
            raise ValueError(f"{path}: {exc}") from exc
    if not models:
        raise ValueError(f"{directory}: no printer models found")
    return [models[model_id][1] for model_id in sorted(models)]


def nullable_bool(value):
    if value is None:
        return "null"
    return "true" if value else "false"


def render_model(model):
    subseries = ", ".join(map(json.dumps, model.subseries))
    chamber = ", ".join(map(nullable_bool, model.chamber))
    yield f'        new("{model.id}", "{model.printer_type}", "{model.prefix}", [{subseries}],'
    yield f"            {nullable_bool(model.supports_fdm)}, new({chamber}),"
    if not model.fans:
        yield "            []),"
        return
    yield "            ["
    for mode, part, submode, position, purpose in model.fans:
        submode_text = "null" if submode is None else str(submode)
        position_text = "null" if position is None else f"BambuFanPosition.{position}"
        yield f"                new({mode}, {part}, {submode_text}, {position_text}, BambuFanPurpose.{purpose}),"
    yield "            ]),"


def render_catalog(models, revision):
    source = "https://github.com/bambulab/BambuStudio"
    lines = [
        "// <auto-generated />",
        "// Generated by scripts/import_bambu_models.py.",
        f"// Bambu Studio source: {source}/tree/{revision}/resources/printers",
        f"// Upstream license: GNU AGPL v3 ({source}/blob/{revision}/LICENSE)",
        "",
        "namespace Faber.Drivers.Bambu;",
        "",
        "internal static partial class BambuModels",
        "{",
        "    private static readonly BambuModel[] Models =",
        "    [",
    ]
    for model in models:
        lines.extend(render_model(model))
    lines.extend(["    ];", "}", ""])
    return "\n".join(lines).encode("utf-8")


def write_catalog(path, content):
    output = tempfile.NamedTemporaryFile(dir=path.parent, delete=False)
    temporary = Path(output.name)
    try:
        with output:
            output.write(content)
        temporary.replace(path)
    finally:
        temporary.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("printers", type=Path, help="local Bambu Studio resources/printers directory")
    parser.add_argument("--revision", required=True, help="source Bambu Studio Git commit SHA")
    parser.add_argument("--output", required=True, type=Path, help="generated C# file")
    args = parser.parse_args()
    if not re.fullmatch(r"[0-9a-fA-F]{40}", args.revision):
        parser.error("--revision must be a 40-digit Git commit SHA")
    try:
        models = read_models(args.printers)
        write_catalog(args.output, render_catalog(models, args.revision.lower()))
    except (OSError, ValueError) as exc:
        parser.exit(1, f"{exc}\n")


if __name__ == "__main__":
    main()

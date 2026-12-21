"""Read only the reviewed public release artifact. No publishing or OIDC here."""

import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile
from zipfile import ZipFile


REPO_ID = 1475297083
OWNER_ID = 45181245
JOBS = {"collect"} | {
    f"{job} ({platform})" for job in ("bundle", "verify")
    for platform in ("windows-2025, win-x64", "ubuntu-22.04, linux-x64", "macos-15, osx-arm64")
}
WHEELS = {f"faber_cli-0.3.6rc1-py3-none-{platform}.whl"
          for platform in ("win_amd64", "manylinux_2_34_x86_64", "macosx_15_0_arm64")}
PIN = Path(__file__).resolve().parents[1] / ".github" / "pypi-preview.json"


def require_build(pin, run, jobs):
    if (run["id"] != pin["run"] or run["head_sha"] != pin["revision"]
            or run["workflow_id"] != 446555044 or run["path"] != ".github/workflows/driver-bundles.yml"
            or run["event"] != "workflow_dispatch" or run["run_attempt"] != 1
            or run["repository"]["id"] != REPO_ID or run["head_repository"]["id"] != REPO_ID
            or run["actor"]["id"] != OWNER_ID or run["triggering_actor"]["id"] != OWNER_ID
            or run["status"] != "completed" or run["conclusion"] != "success"):
        raise ValueError("Untrusted or incomplete candidate build")
    if (len(jobs) != len(JOBS) or {j["name"] for j in jobs} != JOBS
            or any(j["conclusion"] != "success" for j in jobs)):
        raise ValueError("Missing or unsuccessful platform jobs")


def require_wheels(hashes):
    if set(hashes) != WHEELS or not all(re.fullmatch("[a-f0-9]{64}", h) for h in hashes.values()):
        raise ValueError("Expected exactly three pinned preview wheels")


def require_artifact(pin, artifact):
    if (artifact["id"] != pin["artifact"] or artifact["name"] != "faber-0.3.6-rc.1"
            or artifact["expired"] or artifact["digest"] != "sha256:" + pin["sha256"]
            or artifact["workflow_run"]["id"] != pin["run"]
            or artifact["workflow_run"]["head_sha"] != pin["revision"]
            or artifact["workflow_run"]["repository_id"] != REPO_ID):
        raise ValueError("Wrong or expired release artifact")


def extract_wheels(pin, archive, output):
    require_wheels(pin["wheels"])
    with archive.open("rb") as file:
        if hashlib.file_digest(file, "sha256").hexdigest() != pin["sha256"]:
            raise ValueError("Release artifact digest mismatch")
    with ZipFile(archive) as z:
        if sorted(n for n in z.namelist() if n.endswith(".whl")) != sorted(WHEELS):
            raise ValueError("Unexpected wheel selection in release artifact")
        output.mkdir()
        for name in sorted(WHEELS):
            data = z.read(name)
            if hashlib.sha256(data).hexdigest() != pin["wheels"][name]:
                raise ValueError(f"Wheel digest mismatch: {name}")
            with (output / name).open("xb") as file:
                file.write(data)
            print(pin["wheels"][name], name)


def prepare():
    pin = json.loads(PIN.read_bytes())
    if not pin["artifact"] or not pin["sha256"] or not pin["wheels"]:
        raise SystemExit("Publication disabled until the combined artifact and all wheel hashes are reviewed")
    require_wheels(pin["wheels"])
    api = ["gh", "api"]
    base = "repos/fengb3/Faber/actions"
    run = f"{base}/runs/{int(pin['run'])}"
    artifact = f"{base}/artifacts/{int(pin['artifact'])}"

    def get(path):
        return json.loads(subprocess.check_output([*api, path]))

    require_build(pin, get(run), get(run + "/jobs?per_page=100")["jobs"])
    require_artifact(pin, get(artifact))
    with tempfile.TemporaryDirectory() as folder:
        archive = Path(folder) / "candidate.zip"
        with archive.open("xb") as file:
            subprocess.run([*api, artifact + "/zip"], stdout=file, check=True)
        extract_wheels(pin, archive, Path("dist"))


if __name__ == "__main__":
    prepare()

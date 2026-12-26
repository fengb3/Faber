"""Wait for sibling matrix jobs without passing tokens or granting actions:read."""

import json
import os
import sys
import time
from urllib.request import urlopen

from scripts.publish_bundle import SUPPORTED


def wait(prefix):
    run = os.environ["GITHUB_RUN_ID"]
    attempt = os.environ["GITHUB_RUN_ATTEMPT"]
    sha = os.environ["GITHUB_SHA"]
    url = f"https://api.github.com/repos/fengb3/Faber/actions/runs/{run}/artifacts?per_page=100"
    expected = {f"{prefix}-{attempt}-{rid}" for rid in SUPPORTED}
    # This public endpoint is only a readiness signal. The pinned download action
    # fetches the immutable artifacts from the current run, never from these URLs.
    for _ in range(40):
        try:
            with urlopen(url, timeout=10) as response:
                artifacts = json.load(response)["artifacts"]
            present = {a["name"] for a in artifacts if not a["expired"] and a["workflow_run"]["head_sha"] == sha}
            if expected <= present:
                return
            print("Waiting for", sorted(expected - present), flush=True)
        except OSError as error:
            print(f"Artifact listing failed ({error}), retrying", flush=True)
        time.sleep(30)
    raise SystemExit("Timed out waiting for this attempt. Start a fresh run of all three platforms.")


if __name__ == "__main__":
    wait(sys.argv[1])

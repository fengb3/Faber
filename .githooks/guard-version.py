"""Keep direct changes to main from changing the Faber CLI version."""

import subprocess
import sys
from xml.etree import ElementTree

PROJECT = "src/Faber.Cli/Faber.Cli.csproj"
MAIN = "refs/heads/main"


def project_at(revision):
    # An empty revision selects the staged blob rather than the working tree.
    return subprocess.check_output(["git", "show", f"{revision}:{PROJECT}"])


def version(project):
    nodes = ElementTree.fromstring(project).findall("./PropertyGroup/Version")
    if len(nodes) != 1 or not (nodes[0].text or "").strip():
        raise ValueError(f"Expected one nonempty Version in {PROJECT}.")
    return nodes[0].text.strip()


def guard(before, after):
    original, proposed = project_at(before), project_at(after)
    if original == proposed:
        return
    old, new = version(original), version(proposed)
    if old != new:
        raise ValueError(f"CLI version {old} -> {new}. Submit version changes to main through a pull request.")


def check_commit():
    head = subprocess.run(["git", "rev-parse", "--verify", "--quiet", "HEAD"], stdout=subprocess.DEVNULL)
    if head.returncode == 1:  # An initial commit has no version to compare.
        return
    head.check_returncode()
    guard("HEAD", "")


def check_push():
    for line in sys.stdin:
        _, proposed, target, current = line.split()
        if target == MAIN and current.strip("0") and proposed.strip("0"):
            guard(current, proposed)


if __name__ == "__main__":
    try:
        if sys.argv[1] == "commit":
            check_commit()
        else:
            check_push()
    except subprocess.CalledProcessError:
        sys.exit("Rejected: could not read the CLI project from Git. For a push, fetch the destination branch and retry.")
    except (ValueError, ElementTree.ParseError) as error:
        sys.exit(f"Rejected: {error}")

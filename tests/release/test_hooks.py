"""Exercise Faber's version guards through real Git commands and local remotes."""

import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


HOOKS = Path(__file__).resolve().parents[2] / ".githooks"
PROJECT = "src/Faber.Cli/Faber.Cli.csproj"


class VersionHookTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.repo = self.root / "work"
        self.remote = self.root / "origin.git"
        self.repo.mkdir()

        # Ignore the caller's Git config, index, worktree and hook environment.
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        self.env.update(
            GIT_CONFIG_GLOBAL=str(self.root / "empty.gitconfig"),
            GIT_CONFIG_NOSYSTEM="1",
            GIT_ALLOW_PROTOCOL="file",
            GIT_TERMINAL_PROMPT="0",
            GIT_AUTHOR_NAME="Hook Test",
            GIT_AUTHOR_EMAIL="hook@example.invalid",
            GIT_COMMITTER_NAME="Hook Test",
            GIT_COMMITTER_EMAIL="hook@example.invalid",
        )
        self.git("init", "--initial-branch=main")
        shutil.copytree(HOOKS, self.repo / ".githooks")
        self.git("config", "--local", "core.hooksPath", ".githooks")
        self.write_project("0.1.0")
        self.git("add", PROJECT)
        self.git("commit", "-m", "Initial CLI version")
        self.base = self.revision()

    def git(self, *args, cwd=None, succeeds=True):
        result = subprocess.run(
            ["git", *args], cwd=cwd or self.repo, env=self.env,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
            encoding="utf-8", errors="replace",
        )
        self.assertEqual(result.returncode == 0, succeeds, f"git {args}\n{result.stdout}")
        return result.stdout.strip()

    def revision(self, ref="HEAD", cwd=None):
        return self.git("rev-parse", "--verify", ref, cwd=cwd)

    def write_project(self, version, framework="net10.0"):
        project = self.repo / PROJECT
        project.parent.mkdir(parents=True, exist_ok=True)
        project.write_text(
            "<Project><PropertyGroup>\n"
            f"  <Version>{version}</Version>\n"
            f"  <TargetFramework>{framework}</TargetFramework>\n"
            "</PropertyGroup></Project>\n",
            encoding="utf-8",
        )

    def stage_project(self, version, framework="net10.0"):
        self.write_project(version, framework)
        self.git("add", PROJECT)

    def create_remote(self):
        self.git("init", "--bare", "--initial-branch=main", str(self.remote))
        self.git("remote", "add", "origin", str(self.remote))
        self.git("push", "origin", "main")

    def commit_release(self, version):
        self.git("switch", "-c", "release")
        self.stage_project(version)
        self.git("commit", "-m", "Set release version")
        return self.revision()

    def test_initial_commit_can_create_remote_main(self):
        self.create_remote()
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.base)

    def test_main_rejects_staged_version_change_even_after_worktree_revert(self):
        self.stage_project("0.2.0")
        self.write_project("0.1.0")
        message = self.git("commit", "-m", "Staged bump", succeeds=False)
        self.assertIn("0.2.0", message)
        self.assertEqual(self.revision(), self.base)

    def test_main_accepts_unrelated_project_edit_with_unstaged_version_bump(self):
        self.stage_project("0.1.0", "net10.0-windows")
        self.write_project("0.2.0", "net10.0-windows")
        self.git("commit", "-m", "Change target framework")
        committed = self.git("show", f"HEAD:{PROJECT}")
        self.assertIn("<Version>0.1.0</Version>", committed)
        self.assertIn("net10.0-windows", committed)

    def test_main_rejects_version_decrease(self):
        self.stage_project("0.0.9")
        self.git("commit", "-m", "Lower version", succeeds=False)
        self.assertEqual(self.revision(), self.base)

    def test_main_rejects_an_unreadable_or_ambiguous_staged_version(self):
        for xml in (
            "<Project>",
            "<Project><PropertyGroup /></Project>",
            "<Project><PropertyGroup><Version> </Version></PropertyGroup></Project>",
            "<Project><PropertyGroup><Version>0.1.0</Version><Version>0.2.0</Version>"
            "</PropertyGroup></Project>",
        ):
            with self.subTest(xml=xml):
                (self.repo / PROJECT).write_text(xml, encoding="utf-8")
                self.git("add", PROJECT)
                self.git("commit", "-m", "Invalid project", succeeds=False)
                self.assertEqual(self.revision(), self.base)

    def test_main_accepts_an_unrelated_file_commit_and_direct_push(self):
        self.create_remote()
        (self.repo / "notes.txt").write_text("Release notes\n", encoding="utf-8")
        self.git("add", "notes.txt")
        self.git("commit", "-m", "Write release notes")
        self.git("push", "origin", "main")
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.revision())

    def test_direct_push_of_project_edit_preserves_version(self):
        self.create_remote()
        self.stage_project("0.1.0", "net10.0-windows")
        self.git("commit", "-m", "Change target framework")
        self.git("push", "origin", "main")
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.revision())

    def test_release_branch_accepts_version_change_and_push(self):
        self.create_remote()
        release = self.commit_release("0.2.0")
        self.git("push", "origin", "release")
        self.assertEqual(self.revision("refs/heads/release", self.remote), release)
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.base)

    def test_pushing_a_tag_with_a_new_version_leaves_main_unchanged(self):
        self.create_remote()
        release = self.commit_release("0.2.0")
        self.git("tag", "v0.2.0")
        self.git("push", "origin", "refs/tags/v0.2.0")
        self.assertEqual(self.revision("refs/tags/v0.2.0", self.remote), release)
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.base)

    def test_push_to_main_detects_an_earlier_bump_and_rejects_all_ref_updates(self):
        self.create_remote()
        self.commit_release("0.2.0")
        self.git("commit", "--allow-empty", "-m", "Finish review")
        message = self.git("push", "origin", "release", "release:main", succeeds=False)
        self.assertIn("0.2.0", message)
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.base)
        self.git("show-ref", "--verify", "--quiet", "refs/heads/release",
                 cwd=self.remote, succeeds=False)

    def test_push_to_main_rejects_version_decrease(self):
        self.create_remote()
        self.commit_release("0.0.9")
        self.git("push", "origin", "release:main", succeeds=False)
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.base)

    def test_fetch_supplies_missing_destination_commit_for_push_retry(self):
        self.create_remote()
        peer = self.root / "peer"
        self.git("clone", str(self.remote), str(peer))
        self.git("commit", "--allow-empty", "-m", "Peer update", cwd=peer)
        self.git("push", "origin", "main", cwd=peer)
        peer_tip = self.revision(cwd=peer)
        self.git("cat-file", "-e", peer_tip, succeeds=False)

        self.git("commit", "--allow-empty", "-m", "Local update")
        message = self.git("push", "--force", "origin", "main", succeeds=False)
        self.assertIn("fetch", message.lower())
        self.assertEqual(self.revision("refs/heads/main", self.remote), peer_tip)
        self.git("fetch", "origin")
        self.git("push", "--force", "origin", "main")
        self.assertEqual(self.revision("refs/heads/main", self.remote), self.revision())

    def test_pre_merge_commit_rejects_a_version_change_on_main(self):
        self.commit_release("0.2.0")
        self.git("switch", "main")
        message = self.git("merge", "--no-ff", "--no-edit", "release", succeeds=False)
        self.assertIn("0.2.0", message)
        self.assertEqual(self.revision(), self.base)

    def test_pre_merge_commit_allows_unchanged_version_on_main(self):
        self.git("switch", "-c", "feature")
        self.stage_project("0.1.0", "net10.0-windows")
        self.git("commit", "-m", "Change target framework")
        feature = self.revision()
        self.git("switch", "main")
        self.git("merge", "--no-ff", "--no-edit", "feature")
        self.assertEqual(self.revision("HEAD^1"), self.base)
        self.assertEqual(self.revision("HEAD^2"), feature)


if __name__ == "__main__":
    unittest.main()

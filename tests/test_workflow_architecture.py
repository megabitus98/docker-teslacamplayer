from pathlib import Path
import re
import subprocess
import unittest


ROOT = Path(__file__).resolve().parents[1]
WORKFLOWS = (
    ROOT / ".github" / "workflows" / "ci.yml",
    ROOT / ".github" / "workflows" / "release.yml",
)


class WorkflowArchitectureTests(unittest.TestCase):
    def test_docker_matrices_use_native_hosted_runners(self):
        for workflow in WORKFLOWS:
            text = workflow.read_text(encoding="utf-8")
            with self.subTest(workflow=workflow.name):
                self.assertIn("runs-on: ${{ matrix.runner }}", text)
                self.assertIn("runner: ubuntu-24.04\n", text)
                self.assertIn("expected_runner_arch: X64", text)
                self.assertIn("runner: ubuntu-24.04-arm", text)
                self.assertIn("expected_runner_arch: ARM64", text)

    def test_docker_jobs_assert_scheduled_runner_architecture(self):
        for workflow in WORKFLOWS:
            text = workflow.read_text(encoding="utf-8")
            with self.subTest(workflow=workflow.name):
                self.assertIn("Verify native runner architecture", text)
                self.assertIn('actual="${{ runner.arch }}"', text)
                self.assertIn('expected="${{ matrix.expected_runner_arch }}"', text)

    def test_docker_workflows_do_not_install_qemu(self):
        for workflow in WORKFLOWS:
            text = workflow.read_text(encoding="utf-8")
            with self.subTest(workflow=workflow.name):
                self.assertNotIn("docker/setup-qemu-action", text)

    def test_a_release_builds_docker_images_only(self):
        # Packages for each system let a release wait hours for a free Mac at GitHub.
        text = WORKFLOWS[1].read_text(encoding="utf-8")
        self.assertNotIn("macos", text)
        self.assertNotIn("windows", text)
        self.assertNotIn("dotnet publish", text)

    def test_ci_runs_the_workflow_contract(self):
        text = WORKFLOWS[0].read_text(encoding="utf-8")
        self.assertIn(
            "python3 -m unittest tests/test_workflow_architecture.py -v",
            text,
        )


class PackagingTests(unittest.TestCase):
    INIT_SCRIPT = "root/etc/s6-overlay/s6-rc.d/init-teslacamplayer-config/run"

    @staticmethod
    def read(name):
        return (ROOT / name).read_text(encoding="utf-8")

    def test_container_start_leaves_the_files_of_the_user_alone(self):
        script = self.read(self.INIT_SCRIPT)
        # Folders in an empty /media would hide that the share is not mounted.
        self.assertNotIn("/media", script)
        # EXPORT_ROOT_PATH may be a share with files of other users.
        self.assertIn('lsiown abc:abc "$EXPORT_ROOT_PATH"', script)

    def test_linux_scripts_keep_their_line_endings_in_a_windows_checkout(self):
        for name in (self.INIT_SCRIPT, "build-linux.sh"):
            with self.subTest(name=name):
                attributes = subprocess.run(
                    ["git", "check-attr", "eol", name], cwd=ROOT, capture_output=True, text=True, check=True)
                self.assertIn("eol: lf", attributes.stdout)

    def test_run_scripts_work_from_any_folder(self):
        self.assertIn('cd "$(dirname "$0")"\n', self.read("build-linux.sh"))
        self.assertIn('cd /d "%~dp0"\n', self.read("build-windows.ps1"))

    def test_a_self_built_app_calls_itself_the_newest_release(self):
        # With a higher version it never reports a new release, with a lower one it reports the one it was built from.
        project = self.read("TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/TeslaCamPlayer.BlazorHosted.Server.csproj")
        released = re.search(r"^## v(\S+)", self.read("RELEASE_NOTES.md"), re.MULTILINE).group(1)
        self.assertIn(f"<AssemblyVersion>{released}.0</AssemblyVersion>", project)

    def test_compose_file_uses_every_value_of_the_example(self):
        for name in re.findall(r"^#? ?([A-Z_]+)=", self.read(".env.example"), re.MULTILINE):
            with self.subTest(name=name):
                self.assertIn("${" + name + ":-", self.read("docker-compose.yaml"))


if __name__ == "__main__":
    unittest.main()

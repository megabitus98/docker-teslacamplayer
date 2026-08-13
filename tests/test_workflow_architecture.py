from pathlib import Path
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

    def test_ci_runs_the_workflow_contract(self):
        text = WORKFLOWS[0].read_text(encoding="utf-8")
        self.assertIn(
            "python3 -m unittest tests/test_workflow_architecture.py -v",
            text,
        )


if __name__ == "__main__":
    unittest.main()

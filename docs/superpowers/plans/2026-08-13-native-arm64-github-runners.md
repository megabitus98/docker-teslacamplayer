# Native Arm64 GitHub Runners Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace QEMU arm64 Docker builds with GitHub-hosted native Arm64 runners in CI and release workflows.

**Architecture:** Select the host runner and expected architecture from each Docker matrix. Enforce the selection statically with a Python workflow-contract test and dynamically with a `runner.arch` assertion inside every Docker build job.

**Tech Stack:** GitHub Actions YAML, Docker Buildx, Python 3 standard-library unittest.

## Global Constraints

- Keep `Dockerfile` for amd64 and `Dockerfile.aarch64` for arm64.
- Keep all existing platforms, cache scopes, release tags, registries, manifests, and dependencies.
- Use `ubuntu-24.04-arm` only for arm64 Docker jobs.
- Do not use QEMU in either Docker workflow.

---

### Task 1: Add a failing workflow contract test

**Files:**
- Create: `tests/test_workflow_architecture.py`

- [ ] Add unittest assertions for native matrix runner labels, expected runner architectures, runtime assertion text, and absence of `docker/setup-qemu-action` in both workflows.
- [ ] Run `python3 -m unittest tests/test_workflow_architecture.py -v` and verify it fails because current workflows use `ubuntu-latest` and QEMU.

### Task 2: Migrate CI and release Docker jobs

**Files:**
- Modify: `.github/workflows/ci.yml`
- Modify: `.github/workflows/release.yml`

- [ ] Add `runner` and `expected_runner_arch` to both Docker matrices.
- [ ] Change both Docker jobs to `runs-on: ${{ matrix.runner }}`.
- [ ] Add a shell assertion comparing `runner.arch` with `matrix.expected_runner_arch`.
- [ ] Remove both QEMU setup steps and update stale CI comments.
- [ ] Add a CI workflow-contract job that invokes the Python test.
- [ ] Run the workflow contract test and `actionlint`; verify both pass.

### Task 3: Push and prove native execution

**Files:**
- No additional source files.

- [ ] Run `git diff --check` and the full project test suite.
- [ ] Commit and push the workflow migration to `main`.
- [ ] Watch the resulting CI run to success.
- [ ] Inspect the arm64 job metadata/log and verify it ran on `ubuntu-24.04-arm`, reported `ARM64`, and completed the full Docker build without QEMU.

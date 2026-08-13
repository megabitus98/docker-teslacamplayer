# Native Arm64 GitHub Runners Design

## Goal

Run arm64 Docker builds on GitHub's native `ubuntu-24.04-arm` hosted runner instead of cross-building through QEMU on `ubuntu-latest`, without changing image contents, tags, caches, release ordering, or supported platforms.

## Design

Both `.github/workflows/ci.yml` and `.github/workflows/release.yml` keep their existing two-entry Docker matrices. Each entry gains a `runner` and `expected_runner_arch` value:

- amd64: `ubuntu-24.04`, expected `X64`
- arm64: `ubuntu-24.04-arm`, expected `ARM64`

The Docker job uses `runs-on: ${{ matrix.runner }}`. Its first post-checkout shell step compares `${{ runner.arch }}` with `${{ matrix.expected_runner_arch }}` and fails immediately on a scheduling/configuration mismatch. QEMU setup is removed because each job now builds its native architecture. Buildx, Dockerfiles, `platforms`, cache scopes, registry tags, and manifest assembly remain unchanged.

## Regression protection

A standard-library Python test reads both workflow files and verifies:

- matrix-selected runners are used;
- amd64 and arm64 map to the expected native labels and runner architectures;
- the runtime architecture assertion is present;
- `docker/setup-qemu-action` is absent.

CI runs this contract test in a small independent job, so future workflow edits cannot silently restore emulation. The real acceptance gate is a pushed GitHub Actions run whose arm64 job reports `runner.arch=ARM64` and successfully builds the full arm64 runtime image.

## Compatibility

GitHub documents `ubuntu-24.04-arm` as a standard 4-vCPU, 16-GB Arm64 hosted runner for public repositories. The repository is public. No application code, release version, registry credential, image tag, or consumer-facing behavior changes.

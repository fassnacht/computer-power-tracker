# Contributing to Computer Power Tracker

Thanks for your interest in contributing!

## How to contribute

1. **Pick an issue** from the [issue tracker](https://github.com/fassnacht/computer-power-tracker/issues). Issues labeled `phase-1` are the current priority; `good first issue` marks beginner-friendly tasks.
2. **Fork / branch** — create a branch from `main` named `<issue-number>-<short-description>` (e.g. `12-yaml-config-system`), then open a **draft PR** against `main` right away — CI runs on drafts, so every push to the branch gets two-OS signal from the first push (see CI below).
3. **Implement & test** — every feature needs tests. Run locally before pushing:
   ```sh
   dotnet build
   dotnet test
   dotnet format --verify-no-changes
   ```
4. **Ready for review** — mark the draft PR ready for review once local verification passes and reference the issue (`Closes #<number>`).

## Development setup

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via `global.json`)
- Any IDE: Rider, VS Code, or Visual Studio

### Project layout

```
src/
  Cpt.Core/           domain models, config, filter pipeline, power estimation
  Cpt.Collectors/     platform hardware collectors (Linux, Windows, fake)
  Cpt.Mqtt/           MQTT publishing (broker connection, states, availability/LWT)
  Cpt.HomeAssistant/  Home Assistant MQTT discovery (rides the Cpt.Mqtt connection seams)
  Cpt.Host/           console host: DI, config loading, sampling loop, --diagnose report
tests/
  Cpt.Tests/          xUnit unit, integration & end-to-end tests
```

## Conventions

- **Nullable reference types** are enabled; keep the build warning-free.
- **Sensor keys** must be normalized and deterministic (stable across reboots) — they map 1:1 to MQTT topics and HA entities. Scheme: `<component>-<index>.<role>` (e.g. `cpu-0.package_power0`), MQTT-topic- and HA-entity-id-safe as-is — see `SensorKeys` in `Cpt.Core`.
- **Config schema changes** must update `config.example.yaml` AND the first-run template (`AppConfigDefaults.DefaultConfigTemplate`) — both carry the user-facing schema. A drift-guarded test (`ConfigExampleCoverageTests`) pins their option coverage and default values against the option POCOs; `SchemaDriftTests` pins the loader's known-key tables against the POCOs.
- **No local persistence** — this project is a telemetry collector, not a database.
- Hardware access goes behind `ISensorCollector` so everything is testable without real hardware (use `fake_hardware: true`).
- Commit style: imperative, concise subject line; reference issues in the body.

## CI

CI runs build + test, a format check (`dotnet format --verify-no-changes`) — ubuntu-only, once, since formatting is OS-independent — and a coverage summary on Ubuntu and Windows — on **every push to `main` and every pull request**, drafts included ([CI workflow](.github/workflows/ci.yml)). Feature branches get no CI on their own; that is why step 2 above opens a **draft PR at branch creation** (ticket #10): PR CI runs on drafts, so every branch push gets two-OS signal via `synchronize`, and the PR is marked ready for review after local verification. Releases are cut automatically from `v*` tags ([release workflow](.github/workflows/release.yml)).

## Release process

Releases are cut automatically from version tags:

1. Make sure `main` is green (CI passes) and contains everything for the release.
2. **Bump the version first** — update `<Version>` in `Directory.Build.props` and merge the bump into `main` BEFORE tagging. This step is load-bearing: the Release workflow takes the version from `Directory.Build.props` (there is no tag injection), so a missed bump ships stale-version binaries — v0.5.0 shipped binaries reporting version 0.4.0 that way, discovered only after publication. (Companion lesson: the E2E suite derives its version expectations from the assembly, commit `8063cb7`, so version pins survive future bumps automatically.)
3. Tag it: `git tag v0.1.0 && git push origin v0.1.0` (semver `v*`; tags with a `-` suffix such as `v0.2.0-alpha.1` are automatically marked as **pre-releases**).
4. The **Release** workflow builds single-file self-contained binaries (`win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`) plus `config.example.yaml`, generates a `SHA256SUMS.txt` over all binaries, and publishes the GitHub Release with auto-generated notes. Every release automatically attaches the repo-root `install.sh` (the Linux curl|bash installer, see [README → Install](README.md#install)) and the `SHA256SUMS.txt` alongside the binaries — no manual asset steps.
5. The **Release Smoke Test** workflow ([smoke.yml](.github/workflows/smoke.yml)) then downloads the published assets, runs each binary on its native platform with fake-hardware config (`collector.fake_hardware: true`, 1 s interval), and asserts: cycles logged, sensor keys present, graceful shutdown (exit 0 on SIGTERM; hard kill on Windows). It also runs manually via *Actions → Release Smoke Test → Run workflow* (enter a tag).
6. Polish the release notes afterwards (highlights, quick start).

Local verification before tagging (optional):

```sh
dotnet publish src/Cpt.Host -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o publish
printf 'collector:\n  interval_seconds: 1\n  fake_hardware: true\n' > cpt-fake.yaml
./publish/Cpt.Host --config cpt-fake.yaml
rm cpt-fake.yaml
```

## License

By contributing you agree that your contributions will be licensed under the [Apache-2.0 License](LICENSE).

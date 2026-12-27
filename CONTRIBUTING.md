# Contributing to Computer Power Tracker

Thanks for your interest in contributing!

## How to contribute

1. **Pick an issue** from the [issue tracker](https://github.com/fassnacht/computer-power-tracker/issues). Issues labeled `phase-1` are the current priority; `good first issue` marks beginner-friendly tasks.
2. **Fork / branch** — create a branch from `main` named `<issue-number>-<short-description>` (e.g. `12-yaml-config-system`).
3. **Implement & test** — every feature needs tests. Run locally before pushing:
   ```sh
   dotnet build
   dotnet test
   ```
4. **Open a pull request** against `main` and reference the issue (`Closes #<number>`).

## Development setup

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (pinned via `global.json`)
- Any IDE: Rider, VS Code, or Visual Studio

### Project layout

```
src/
  Cpt.Core/        domain models, aggregation, estimation
  Cpt.Collectors/  platform hardware collectors (Linux, Windows, fake)
  Cpt.Mqtt/        MQTT publishing + Home Assistant discovery
  Cpt.Host/        console host: DI, config, worker loop
tests/
  Cpt.Tests/       xUnit unit & integration tests
```

## Conventions

- **Nullable reference types** are enabled; keep the build warning-free.
- **Sensor keys** must be normalized and deterministic (stable across reboots) — they map 1:1 to MQTT topics and HA entities. Scheme: `<component>-<index>.<role>` (e.g. `cpu-0.package_power0`), MQTT-topic- and HA-entity-id-safe as-is — see `SensorKeys` in `Cpt.Core`.
- **No local persistence** — this project is a telemetry collector, not a database.
- Hardware access goes behind `ISensorCollector` so everything is testable without real hardware (use `fake_hardware: true`).
- Commit style: imperative, concise subject line; reference issues in the body.

## CI

Every push and PR runs build + test on Ubuntu and Windows ([CI workflow](.github/workflows/ci.yml)). Releases are cut automatically from `v*` tags ([release workflow](.github/workflows/release.yml)).

## License

By contributing you agree that your contributions will be licensed under the [Apache-2.0 License](LICENSE).

# Computer Power Tracker

A lightweight, portable telemetry collector that reads hardware sensor data from the machine it runs on (CPU, GPU, motherboard, …), estimates the overall power draw, and publishes everything via **MQTT** with automatic **Home Assistant discovery**.

- **Single portable executable** — no installation, no runtime dependencies (.NET 10, self-contained)
- **Cross-platform** — Linux and Windows first, macOS planned
- **No local storage** — pure telemetry collector; state lives in your MQTT broker
- **Home Assistant auto-discovery** — sensors appear in HA without manual configuration
- **Fully configurable** — YAML config in your home folder, per-component and per-sensor toggles

## How it works

```
┌─────────────────────────────┐        ┌──────────────┐        ┌─────────────────┐
│ Hardware sensors            │        │              │        │ Home Assistant  │
│  CPU (RAPL/MSR)             │        │              │ MQTT   │  (auto-discover)│
│  GPU (amdgpu/NVML/LHM)      ├──────►│ MQTT broker  ├──────►│  energy dashboard│
│  Motherboard (hwmon/WMI)    │        │              │        │  & more         │
└─────────────────────────────┘        └──────────────┘        └─────────────────┘
           │                                  ▲
           ▼                                  │
┌─────────────────────────────┐        ┌──────────────┐
│ computer-power-tracker      │        │ Any other   │
│  • collect sensor values    ├───────►│ MQTT client │
│  • filter (YAML config)     │        └──────────────┘
│  • estimate total power     │
│    (measured + loss model)  │
└─────────────────────────────┘
```

1. **Collect** — platform-specific collectors read every sensor value they can find (power, temperature, fan speed, voltage) from CPU, GPU, motherboard, memory, and storage.
2. **Filter** — the YAML config lets you enable/disable component groups and individual sensors, rename them, and apply calibration factors.
3. **Estimate** — an overall power estimation combines the deduplicated sum of measured sensors with a configurable loss model (VRM efficiency + fixed watts for components without sensors, e.g. RAM, storage, fans, USB).
4. **Publish** — all values are published to MQTT; Home Assistant discovers them automatically via the MQTT discovery convention.

## Configuration

Config lives in `~/.config/computer-power-tracker/config.yaml` (identical on all OSes; on Windows: `%USERPROFILE%\.config\...`). A default file is written on first run. Override the location with `--config <path>` or the `CPT_CONFIG_PATH` environment variable.

See [config.example.yaml](config.example.yaml) for all options.

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```sh
git clone https://github.com/fassnacht/computer-power-tracker.git
cd computer-power-tracker
dotnet build
dotnet test
```

### Portable single-file publish

```sh
# Linux
dotnet publish src/Cpt.Host -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o publish

# Windows
dotnet publish src/Cpt.Host -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

## Releases

Download prebuilt executables from the [Releases](https://github.com/fassnacht/computer-power-tracker/releases) page. Releases are produced automatically by the CI pipeline when a `v*` tag is pushed, and every published release is **smoke-tested on all three platforms** (the binaries are downloaded and run with fake-hardware config on native Windows/Linux/macOS runners). See [CONTRIBUTING.md](CONTRIBUTING.md#release-process) for the release process.

## Roadmap

- [x] Project scaffold & CI/CD
- [ ] **Phase 0 — First release (v0.1.0):** config system (YAML in home folder, incl. sampling interval), collector framework + fake-hardware mode, stdout logging loop — validates the GitHub release pipeline on all three platforms
- [ ] Phase 1 — Linux collectors: RAPL, hwmon, GPU (v0.2.0)
- [ ] Phase 2 — MQTT publishing layer (v0.3.0)
- [ ] Phase 3 — Home Assistant MQTT discovery (v0.4.0)
- [ ] Phase 4 — Sensor filter pipeline: component toggles, include/exclude, overrides (v0.5.0)
- [ ] Phase 5 — Power estimation, E2E tests & docs — **MVP complete** (v0.6.0)
- [ ] Phase 6 — Windows collectors via LibreHardwareMonitorLib (v0.7.0)
- [ ] Phase 7 — macOS support, service installation & polish (v0.8.0 → v1.0.0)

## MQTT topic layout

| Topic | Payload | Purpose |
|---|---|---|
| `<topic_prefix>/<host>/<sensor-key>/state` | sensor value | individual sensor state |
| `homeassistant/sensor/<host>/<sensor-key>/config` | discovery JSON | Home Assistant auto-discovery (retained) |
| `<topic_prefix>/<host>/availability` | `online`/`offline` | availability / LWT |

Sensor keys follow the scheme `<component>-<index>.<role>` (e.g. `cpu-0.package_power0`, `gpu-0.core_power`) and are single MQTT topic levels by design: `-` and `.` are neither level separators nor wildcards, so a key never breaks the layout above or subscription filters — no sanitization needed.

## Contributing

Contributions are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[Apache-2.0](LICENSE) © Florian Faßnacht

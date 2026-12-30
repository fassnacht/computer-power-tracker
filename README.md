# Computer Power Tracker

A lightweight, portable telemetry collector that reads hardware **power** data (power draw) from the machine it runs on (CPU, GPU, motherboard, storage — plus the whole-system power on macOS), estimates the overall power draw, and publishes everything via **MQTT** with automatic **Home Assistant discovery**.

- **Single portable executable** — no installation, no runtime dependencies (.NET 10, self-contained)
- **Cross-platform** — Linux, Windows and macOS (Apple Silicon)
- **No local storage** — pure telemetry collector; state lives in your MQTT broker
- **Home Assistant auto-discovery** — sensors appear in HA without manual configuration
- **Fully configurable** — YAML config in your home folder, per-component and per-sensor toggles

## How it works

```
┌─────────────────────────────┐        ┌──────────────┐        ┌─────────────────┐
│ Hardware sensors            │        │              │        │ Home Assistant  │
│  CPU (RAPL/MSR)             │        │              │ MQTT   │  (auto-discover)│
│  GPU (amdgpu/NVML/LHM)      ├──────►│ MQTT broker  ├──────►│  energy dashboard│
│  Motherboard (hwmon/LHM)    │        │              │        │  & more         │
└─────────────────────────────┘        └──────────────┘        └─────────────────┘
           │                                  ▲
           ▼                                  │
┌─────────────────────────────┐        ┌──────────────┐
│ computer-power-tracker      │        │ Any other   │
│  • collect sensor values    ├───────►│ MQTT client │
│  • filter (YAML config)     │        └──────────────┘
│  • estimate overall power   │
│    (formula + loss model)   │
└─────────────────────────────┘
```

1. **Collect** — platform-specific collectors read every power sensor they can find (CPU package/core, GPU, motherboard and storage power channels; on macOS additionally the whole-system power — battery discharge / wall input, #118) from CPU, GPU, motherboard, storage and system. The product is power telemetry: temperature/fan/voltage collection was cut (ticket #45) — power is the only collected quantity.
2. **Filter** — the YAML config lets you enable/disable component groups and individual sensors, rename them, and apply calibration factors. Every collected sensor is a **power** sensor. Default dedup rules suppress sensors measuring the same quantity from more than one source (e.g. a motherboard CPU-power channel when RAPL package power is available), so nothing is double-counted.
3. **Estimate** — the overall power draw is a **fixed formula in code**: the ONE sensor you map to each formula part (`aliases` config: `cpu_power`, `gpu_power`) is summed 1:1 (no summing across sensors), divided by the configurable VRM efficiency, plus configurable fixed watts for components without sensors (e.g. RAM, storage, fans, USB). The formula is **cpu-gated** (#116): `cpu_power` is mandatory — until it resolves, no overall is published; an unresolved optional part (`gpu_power`) is excluded from the measured sum (contributes 0 W) and warns once instead of blocking.
4. **Publish** — the `publish` config section decides what reaches the output (default: the aliased hardware sensors + the calculated overall — see [Publish defaults](#publish-defaults) below); everything in the publish set goes to MQTT, and Home Assistant discovers it automatically via the MQTT discovery convention.

## Diagnose: what can this machine monitor?

If the tool "does nothing" on your machine, run the one-shot diagnosis:

```sh
computer-power-tracker --diagnose
```

It reports — per platform and per power source — whether the source **exists**, whether it is
**readable**, and **why not** when it isn't (missing kernel module/driver, permissions,
VM/container, unsupported hardware), which sensor keys the collectors **would publish** from
the readable sources (power sensors only, as a dry run — e.g. `cpu-0.package_power`,
`gpu-0.core_power`), and a **coverage note**: what is measured directly from hardware versus
what the formula estimates (the overall is a fixed formula over the aliased sensors — #87; the
diagnosis is config-free by design, so no estimated values are part of it — `--list-sensors`
shows the full alias view). Known collection gaps are reported as *present, not collected* (e.g. a battery —
present, but on Windows/Linux the product does not collect power-supply sensors; macOS instead
collects the whole-system power sensor from battery/PMU telemetry — #118 overrides #46 for that
source only) instead of silently disappearing; the nouveau/radeon GPU-power gap is a separate,
deliberate case — see [Known limitations](#known-limitations).

The diagnosis is **read-only and config-free**: it never reads or writes the YAML config,
contacts no broker and starts no sampling loop — so it also works when the config is missing
or broken. It checks readability; it reports no sample values. Because it reads no
configuration at all, `collector.fake_hardware` (demo mode) has no effect on it — the
diagnosis always probes **real** hardware capability.

**Exit code:** `0` when at least one readable power source is found, `1` when none is — a
script-friendly signal (the report itself is always written to stdout, so `1` is a verdict
about the machine, not a failure of the diagnosis).

Sources checked:

- **Linux:** RAPL/powercap zones (package domains → `cpu-N.package_power`; sub-domains are
  deliberately not collected — they would double-count), hwmon power inputs (direct
  `powerN_input` and computed `V × I` power), AMD GPUs via sysfs and NVIDIA GPUs via
  `nvidia-smi` (presence and readability are reported separately), battery/power-supply
  presence (informational).
- **Windows:** LibreHardwareMonitor availability (with the reported reason when it cannot
  load — VMs and non-admin accounts are the common cases), per-node power sensors (a node
  whose every power sensor reads exactly 0 W is flagged as a suspect zero-filled reading —
  the known cases are an absent PawnIO driver, or one installed but inaccessible to a
  non-elevated process — instead of being presented as ordinary data,
  #56), and battery presence (informational; the WMI system-info fallback (#36) for the
  LHM-cannot-load case is identity-only — CPU model and OS name, no battery data).
  CPU-side sensors additionally need the PawnIO ring0 driver — see
  [Windows requirements](#windows-cpu-power-sensors-need-the-pawnio-driver).
- **macOS:** SoC power via `powermetrics` (root-gated — the report says whether this process
  can run it, with the remedy when not: an elevated run; the root LaunchDaemon service, #113,
  is unaffected) and whole-system power via unprivileged `ioreg` AppleSmartBattery telemetry
  (#118): battery presence and adapter state (`ExternalConnected`/`IsCharging`), the readability
  of the battery facts and the `PowerTelemetryData` block, the source the collector would select
  right now (wall input vs battery discharge vs neither) and its #53 consistency-check state.
  The system-power source IS collected on macOS (#118 overrides #46 for it — battery sensors
  beyond the system-power computation remain out of scope).

When several one-shot modes are combined, `--help` wins over `--version`, which wins over
`--diagnose`, which wins over `--list-sensors`.

## Known limitations

- **GPU power on the `nouveau`/`radeon` drivers is not collected** (Linux; the deliberate gap
  behind #32 — decision: document, don't extend). The GPU collector covers **amdgpu** (sysfs
  hwmon: `power1_average`/`power1_input`) and **NVIDIA** via `nvidia-smi`. Neither legacy
  driver offers a power source the collector reads:
  - `radeon` (legacy AMD) does register an hwmon chip, but it carries no power channel — its
    attributes are temperature, PWM, frequency and voltage only — so there is nothing to read.
  - `nouveau` (open-source NVIDIA) does expose GPU power in its hwmon chip, but only on cards
    with current-sensing circuitry (iccsense) — a hardware-gated minority that most consumer
    cards lack. The usual NVIDIA route, `nvidia-smi`, needs the proprietary driver, which
    cannot run alongside `nouveau`.

  The gap is deliberate: even an iccsense card's `power1_input` is not read, and readings
  that are missing or unreadable are **skipped, never zero-filled**. The hwmon collector
  skips `nouveau`/`radeon` chips so they never collide with the GPU key space. `--diagnose`
  labels a radeon card by its hwmon chip name ("(radeon)"), reports it not-readable (its chip
  carries no power channel), and surfaces nouveau cards in the GPU section as deliberately
  not collected (#64).
  Workaround: use the `amdgpu` driver (supported AMD cards) or the proprietary NVIDIA
  driver.

## Configuration

The config file lives at:

- **Linux / macOS:** `~/.config/computer-power-tracker/config.yaml`
- **Windows:** `%USERPROFILE%\.config\computer-power-tracker\config.yaml`

A default config file is written on first run if none exists at the default location: it carries the full commented schema (the same schema as [config.example.yaml](config.example.yaml)) with the built-in defaults, and on Unix it is created owner-only (directory `700`, file `600` — the config will hold MQTT credentials). Missing keys fall back to the built-in defaults; unknown keys are ignored with a warning; an invalid value aborts startup with a clear message. To use a different file, pass `--config <path>` or set the `CPT_CONFIG_PATH` environment variable — precedence: `--config` > `CPT_CONFIG_PATH` > default location.

Minimal working example:

```yaml
mqtt:
  host: localhost
  port: 1883

collector:
  interval_seconds: 10      # how often to sample the sensors
  fake_hardware: true       # demo mode: deterministic fake sensors, no hardware access
  components:
    gpu: { enabled: false } # coarse on/off per component group (cpu, gpu, motherboard, storage, system)

logging:
  level: information
```

The annotated [config.example.yaml](config.example.yaml) is the full schema reference: every option with its default, validation range and pitfalls — MQTT auth/TLS, sampling, component toggles, per-sensor filtering & calibration, the power-estimation formula & loss model, the sensor aliases, the publish defaults and logging. A drift-guarded test keeps its option coverage and default values in sync with the code — coverage or default-value drift fails the build.

### MQTT

- **`enabled`** (default `true`) — master switch for publishing. `enabled: false` disables MQTT entirely: no broker contact, no connection attempts (for pure stdout runs). `host` must still be a non-empty value even when disabled — disable publishing with `enabled`, not by clearing the host.
- **`device_name`** — friendly name for THIS device: when set, it replaces the machine hostname in the topic `<host>` segment (and in the default `client_id` below), e.g. `work-laptop` instead of `DESKTOP-ABC123`; it is sanitized like a hostname. Empty (default) = machine hostname. Naming disambiguation: `host` is the **broker** address; `device_name` is **this device's** identity in topics.
- **`client_id`** — empty by default, which derives a per-device id `computer-power-tracker-<device_name or hostname>`: several machines can share one broker without kicking each other off (identical client ids mean broker-side session takeover). Set an explicit `client_id` only when a fixed id is required, e.g. for broker ACLs — note that strictly-conformant MQTT 3.1.1 brokers may cap client ids at 23 bytes (the derived id exceeds that), so such brokers need an explicit short id.
- **`tls` + `ca_certificate`** — `tls: true` validates the broker certificate with the OS trust store. For self-signed or private-CA brokers, point `ca_certificate` at a PEM file containing the CA certificate; a missing, unreadable or invalid file aborts startup (fail fast — a silently ignored CA setting is worse than none). `ca_certificate` requires `tls: true`. Note: the PEM's certificate **replaces** the OS trust store for the connection (it becomes the sole trust anchor) — use the issuing CA certificate (or the self-signed server certificate). Acceptance is decided against this anchor in managed code: a peer certificate that chains to it is trusted even when the platform's TLS stack reports a chain error (Windows' Schannel handshake validation does not consult custom trust stores during the handshake); a hostname mismatch is always rejected.

### Collector & filtering

- **`interval_seconds`** (default `10`, must be ≥ 1) — sampling interval in seconds. The first cycle runs immediately at startup; a config change takes effect on restart (no hot reload).
- **`fake_hardware`** (default `false`) — demo mode: a deterministic set of fake power sensors instead of hardware access, on every platform (see [Demo](#demo-try-it-without-hardware) below).
- **`components`** — coarse on/off per component group (`cpu`, `gpu`, `motherboard`, `storage`, `system`; all enabled by default; groups missing from the config stay enabled). A disabled group is absolute: no sensor-filter override can re-admit its sensors. The `system` group carries the macOS whole-system power sensor (#118 — see the [macOS section](#macos-cpgpu-power-sensors-need-root)).
- **`sensor_filters`** — per-sensor level: `include`/`exclude` globs matched against the sensor key (`*`/`?`, case-sensitive; include beats exclude, a non-empty include list is a whitelist) and per-sensor `overrides` keyed by sensor key (`enabled`, `topic_key`, `name`, `multiplier` calibration). Pipeline order: component toggles → patterns → overrides → default dedup rules (which suppress double-counted sources, e.g. a motherboard CPU-power channel when RAPL package power is available). The full grammar, validation rules and examples live in [config.example.yaml](config.example.yaml).

### Power estimation

The headline number: **`calculated.system.overall`** — one estimate of the machine's total wall draw, published like any other sensor as a **calculated** sensor (state topic `<topic_prefix>/<host>/calculated.system.overall/state`, Home Assistant discovery with `device_class: power`, `state_class: measurement`, unit `W`). The formula is **fixed in code** (#86/#87):

```
overall = (cpu_power + gpu_power) / vrm_efficiency + sum(fixed_watts)
```

- **`enabled`** (default `true`) — master switch; `false` publishes no overall at all (silently — a disabled engine is a decision, not a warning condition).
- **`vrm_efficiency`** (default `0.9`, must be `> 0` and `≤ 1`) — the VRM efficiency of the measured power path: the sensors measure the power the components receive *after* the regulator losses, so the wall draw is the measured draw **divided** by the efficiency (an invalid value is rejected at startup).
- **`fixed_watts`** — watt estimates for components without sensors (`ram`, `storage`, `fans`, `usb_peripherals`; defaults 5/3/4/2 W). Summed as configured; `0` disables a component. These are added **unadjusted** — the knob is specifically the VRM's efficiency.

The two measured parts (`cpu_power`, `gpu_power`) are fed **1:1 by the sensors you map in the `aliases` section** — no summing anywhere: each part takes exactly the ONE sensor you mapped. The formula's input is the **publishable set** (the `collector.sensor_filters` pipeline output minus duplicate-key sensors — the formula must not feed on what the publisher drops). **CPU-gated (#116):** `cpu_power` is the MANDATORY part — until it resolves (a mapping exists AND its key is present among the machine's sensors), NO overall is published. Every other part is OPTIONAL: an unresolved optional part is **excluded from the measured sum** (contributes 0 W — "what isn't mapped is not used" stays true, it just no longer blocks) and warns once instead; the overall publishes without it. Never zero-filled, never fabricated; each unresolved part warns (recurring conditions back off) with the advice matching the variant: unmapped → add an alias (to include it); mapped-but-absent → check hardware/config — and the consequence matching the gating: a mandatory part's warning says the overall is NOT published, an optional part's says the overall is computed WITHOUT it. A non-finite result is suppressed + warned (non-finite values never reach the state payload). The overall is injected as a regular sensor and flows through the same publishing/discovery machinery — an explicit `topic_key` override resolving to `calculated.system.overall` wins over the overall (with a warning), so it is never a duplicate topic/entity.

**Retired in #87 (breaking — no migration):** the sum-all estimator's `motherboard-0.estimated_total_power` is **gone** — this sensor replaces it, and the meaning changed from "sum of ALL power sensors" to "fixed formula over the ONE mapped sensor per part". Existing dashboards/entities must be re-pointed; the old topic is no longer published (a retained old state may linger on the broker until it is cleared or expires).

### Sensor aliases

The `aliases` section maps existing hardware sensors — by **exact sensor key** (no globs, no patterns) — to the formula's fixed parts (`cpu_power`, `gpu_power`), strictly **1:1** in both directions: one key maps to at most one part, one part is fed by at most one key (no summing — you pick the ONE sensor that represents the part; what isn't mapped is not used). Aliases are **additive**: a sensor keeps its own key, MQTT topic and Home Assistant identity — aliasing never renames or removes a sensor.

The mapping is validated at config load (an unknown part name or a part mapped by two keys is a config error — no silent typos); whether a mapped key actually **exists on this machine** is deliberately not a load concern — a config written for one machine can run on another, and an unresolved key is a runtime condition: the formula wire-up warns about it (see above) and `--list-sensors` shows the alias-resolution view. Empty/missing = no aliases configured; every part stays unmapped (no overall published). One caveat on the inspection view: `--list-sensors` resolves aliases against the RAW discovered keys (it bypasses the filter pipeline), while the runtime formula resolves the PUBLISHABLE set (post-filter, `topic_key` overrides folded in) — at an override/filter edge touching a mapped sensor the two views can differ, and the runtime view is the load-bearing one (its failure is loud: a warning — and, for the mandatory `cpu_power` part, no overall (#116)).

### Publish defaults

The `publish` section is the gate between the cycle's sensor set and everything downstream — the stdout table, the per-sensor debug lines, the MQTT state topics and the Home Assistant discovery configs. The **default publish set** is **{aliased hardware sensors} ∪ {calculated sensors}**: the sensors the `aliases` section maps, plus the formula's overall (`calculated.system.overall`). Raw **unaliased** hardware sensors are **off by default** and can be turned back on later:

- **`hardware`** (default `false`) — publish the raw (unaliased) hardware sensors. The toggle governs the RAW sensors ONLY: a sensor the alias map claims is decided by `aliases` alone, so `hardware: true` never double-publishes the aliased ones.
- **`aliases`** (default `true`) — publish the hardware sensors mapped in the `aliases` section (aliasing never renames or removes a sensor; this only decides whether the aliased readings publish).
- **`calculated`** (default `true`) — publish the calculated sensors (the formula's overall).

The practical consequence of these defaults: a fresh install **without aliases** publishes **nothing** — no aliased sensors exist, and the cpu-gated formula (#116) never resolves its mandatory part without them, so there is no overall either.

There is deliberately **no `estimated:` toggle**: the estimated fixed watts feed the formula only — they are never published as individual sensors. The gate is purely **downstream**: the filter pipeline, the plausibility guard and the formula engine all see the pre-gate sets (the formula's input contract is unchanged). When the gate empties a cycle (sensors survived filtering but none publishes), the log says so instead of printing an unexplained empty table. **Breaking change (#88, no migration):** pre-#88, the default config published every collected sensor — with the default publish set now narrower, a config without aliases/calculated consumers should opt the raw sensors in explicitly (`publish: hardware: true`). Flipping the toggles takes a restart (no hot reload) and does NOT delete previously published sensors from Home Assistant: removal is per-run, so the new run never tracks the old entities — their retained discovery configs linger and the entities go unavailable via `expire_after` once the state topics go stale (clear them manually if you want them gone).

Every published sensor also carries its **kind** — the origin taxonomy (`hardware` / `calculated` / `estimated`) — across the surfaces: the aligned table and the `--list-sensors` output gained a KIND column, the per-sensor debug lines name it, the state payload has a `kind` field, and the HA discovery configs carry a `kind` attribute (a CPT-specific extension — HA ignores unknown discovery keys; see [Home Assistant discovery](#home-assistant-discovery) below).

### Logging

- **`level`** (default `information`) — one of `verbose`, `debug`, `information`, `warning`, `error`, `fatal` (case-insensitive). Every sampling cycle logs one Information event — a short summary plus the aligned sensor table; `debug` additionally logs every published sensor as an individual line (key, value, unit, component, kind, name).
- Repeated collector warnings are deduplicated, not spammed (#19): the first occurrence of each distinct condition (a failing collector, duplicate sensor keys) logs immediately; identical repeats are suppressed and re-reported with a repeat count after an exponentially growing backoff; a condition that clears is forgotten, so it re-surfaces with a fresh warning. Filter diagnostics and the formula's STATIC config conditions (an invalid fixed-watt entry, a topic-key collision with the overall key) follow the same once-per-run posture; the formula's recurring RUNTIME conditions (unresolved parts, a non-finite result) use the repeat gate above.

## Demo: try it without hardware

`collector.fake_hardware: true` replaces hardware access with a deterministic set of fake power sensors — the whole pipeline (filtering, the formula engine, MQTT publishing, Home Assistant discovery) runs on top of them. It works on every supported platform: the release smoke tests run the published binaries exactly this way on native Windows/Linux/macOS runners.

A minimal demo config — pure stdout, no broker:

```yaml
mqtt:
  enabled: false        # no broker contact at all
collector:
  fake_hardware: true
  interval_seconds: 1   # a fast cycle for the demo
aliases:
  cpu-0.package_power0: cpu_power   # feed the formula's cpu part ...
  gpu-0.core_power: gpu_power       # ... and its gpu part
```

```sh
computer-power-tracker --config demo.yaml
```

Every second the log shows one cycle: the ALIASED fake sensors (`cpu-0.package_power0`, `gpu-0.core_power` — the `aliases` config above maps them into the formula's parts) plus the calculated overall (`calculated.system.overall`), as an aligned table — the DEFAULT publish set ({aliased hardware} ∪ {calculated}, see [Publish defaults](#publish-defaults)); the other fake sensors (`cpu-0.core_power0`, `storage-0.nvme0_power`, `storage-0.sata0_power`) are raw unaliased readings and stay off the default publish set — add `publish: { hardware: true }` to see them too. Values jitter around fixed base values from a seeded random source — reproducible sequences, no hardware involved. Point `mqtt.host` at a real broker (and drop `enabled: false`) to watch the full path — retained state topics, availability and Home Assistant discovery entities (see [MQTT topic layout](#mqtt-topic-layout)).

## Command-line options

| Option | Purpose |
|---|---|
| `--config <path>` | Load the configuration from `<path>` instead of the default location (precedence: `--config` > `CPT_CONFIG_PATH` > default). |
| `--list-sensors` | Print all currently discovered sensors as a table (key, component group, type, kind, value, unit, name) and exit. Works with `collector.fake_hardware`; a failing collector is warned about and skipped, duplicate keys across collectors are flagged. It bypasses the sampling loop — and with it filtering, the formula wire-up and the publish gate — so it is the quickest "is my hardware visible at all?" check (every discovered sensor is listed, publish defaults or not; the KIND column names each sensor's origin). Below the table, the alias-resolution section (see `aliases:` in `config.example.yaml`) shows which sensor feeds which formula part, which mapped keys are absent on this machine and which sensors exist but are not mapped — display only, no warnings. |
| `--diagnose` | One-shot power-source capability report — see [Diagnose](#diagnose-what-can-this-machine-monitor) above. |
| `--version` | Print `computer-power-tracker <version>` and exit. The version is the host assembly's informational version — the same string the Home Assistant discovery payload reports (local/CI builds carry a `+<source-revision>` suffix). Config-free like `--help` and `--diagnose`: no config load, no broker contact, no sampling loop — works with a missing or broken config. Exit code: 0. |
| `-h`, `--help` | Show usage and exit. |

When several one-shot modes are combined, `--help` wins over `--version`, which wins over `--diagnose`, which wins over `--list-sensors`. Unrecognized arguments are ignored with a warning.

## Install

### Linux — one-liner installer

```sh
curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash
```

Downloads the latest release — no GitHub account or token required — verifies it against the release's `SHA256SUMS.txt`, and installs it into `/usr/local/bin`. If `/usr/local/bin` is not directly writable, the installer may ask for your sudo password to place the binary there; otherwise it falls back to `~/.local/bin`.

- **Upgrade:** run the same command again — it replaces the existing binary in place.
- **Pin a version:** append `-- --version v0.2.0` (or set `CPT_VERSION`):
  `curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash -s -- --version v0.2.0`
- **Custom install directory:** `--prefix <dir>` (or set `CPT_INSTALL_DIR`).
- **Uninstall** (removes the binary only — your configuration is never touched):

```sh
curl -fsSL https://github.com/fassnacht/computer-power-tracker/releases/latest/download/install.sh | bash -s -- --uninstall
```

**Supported platforms:** `linux-x64` and `linux-arm64` (the installer above). Windows x64 and macOS (Apple Silicon, `osx-arm64` — CPU/GPU power needs root, the whole-system power sensor does NOT, see [below](#macos-cpgpu-power-sensors-need-root)) work via manual download from the [Releases](https://github.com/fassnacht/computer-power-tracker/releases) page.

### Manual download

Every release also ships prebuilt binaries plus a `SHA256SUMS.txt` covering all of them. Verify just the asset you downloaded before running it (adjust the asset name to your platform):

```sh
grep computer-power-tracker-linux-x64 SHA256SUMS.txt | sha256sum -c -        # Linux
grep computer-power-tracker-linux-x64 SHA256SUMS.txt | shasum -a 256 -c -   # macOS/BSD
```

### Run as a service

CPT also runs as a background **service** on Linux and Windows (#13) and macOS (#113):

- **Linux:** a systemd **user service** is the documented default — sensor reads are read-only sysfs access that needs no root, and the config resolves from your home folder; boot-time start without login via `loginctl enable-linger`. The unit template ships at [packaging/systemd/computer-power-tracker.service](packaging/systemd/computer-power-tracker.service); a system-service variant is documented for boot-time/root-sensor cases.
- **Windows:** native service support (`Microsoft.Extensions.Hosting.WindowsServices` — context-aware, console runs unaffected); the service runs as **LocalSystem**, which satisfies the PawnIO elevation requirement for CPU power sensors.
- **macOS:** a root **LaunchDaemon** — boot-time, no login needed; it runs the binary as root, which satisfies the powermetrics elevation requirement for CPU/GPU power sensors. The config path is pinned (`CPT_CONFIG_PATH` — a root daemon's `$HOME` is `/var/root`, so the default config path would surprise). The plist template ships at [packaging/launchd/computer-power-tracker.plist](packaging/launchd/computer-power-tracker.plist).

`install.sh` installs the **binary only** — service setup is a separate, deliberate step. Full instructions (install/enable/verify/stop, the user-vs-system decision, troubleshooting): [docs/service-installation.md](docs/service-installation.md).

### Windows: CPU power sensors need the PawnIO driver

The Windows collector reads CPU-side power sensors through **PawnIO** — a ring0 kernel
driver that the bundled LibreHardwareMonitor (≥ 0.9.5) depends on for CPU sensor reads
(AMD Zen MSR/SMN, Intel MSR). CPT deliberately does **not** bundle or install any kernel
driver itself.

Without PawnIO, CPU power readings come back as 0 W (LibreHardwareMonitor zero-fills the
failed reads) or are unavailable — CPT detects this and logs one warning per process.
GPU power is unaffected (it rides the user-mode ADL/NVAPI paths).

**Remedy:** install [PawnIO](https://pawnio.eu) — the official edition is digitally
signed — or run the LibreHardwareMonitor GUI once: it prompts to install PawnIO on
first start.

**Installed is not enough — CPT also needs elevation** (machine-proved, #53): the
PawnIO device's security descriptor denies opens from non-elevated (UAC-filtered)
processes — the same device opens fine elevated. A normally-launched CPT therefore
cannot read CPU-side power through it even with the driver installed and running, and
every layer stays silent: LibreHardwareMonitor's install check is registry-only (it
reports the driver as healthy), its read API zero-fills the failed device opens without
signalling, and CPT cannot distinguish a denied read from a real 0 W. **Run CPT as
administrator** for real CPU-side readings. The Windows service mode (#13) runs
as SYSTEM and is unaffected — see [Run as a service](#run-as-a-service). GPU power is
unaffected either way (user-mode paths).

When the LibreHardwareMonitor monitor cannot open at all (VMs, locked-down systems),
CPT collects no Windows hardware sensors and logs one Information line with the basic
system identity (CPU model, OS name) via a WMI fallback (#36) — identity context only,
no sensors and no fabricated values.

### macOS: CPU/GPU power sensors need root

The macOS collector reads CPU and GPU power through **powermetrics** — Apple's own
sampling tool — which **must be invoked as the superuser**: a non-root run exits with
"powermetrics must be invoked as the superuser" (machine-verified, #12). CPT therefore
collects no CPU/GPU power sensors unless it runs elevated, and logs **one warning per
process** explaining exactly that (the same elevation pattern as the Windows PawnIO case
above — never a fabricated value). The whole-system power sensor below is the exception —
it reads unprivileged sources.

**Remedy:** run `computer-power-tracker` elevated (e.g. `sudo computer-power-tracker`).
The macOS service mode (#113) runs as a root LaunchDaemon and is unaffected — see
[Run as a service](#run-as-a-service).

When elevated, you get `cpu-0.cpu_power` and `gpu-0.gpu_power` (W) — the tool's SoC
energy-model estimates (its man page documents them as estimates, not metrology). Map
them into the overall estimate via `aliases` like on any other platform
(`cpu-0.cpu_power: cpu_power`, `gpu-0.gpu_power: gpu_power`).

#### Whole-system power (no root needed, #118)

On top of the SoC sensors, macOS gets a second hardware sensor: **`system-0.system_power`**
(W) — the machine's TOTAL power draw, the number that answers "how much power is this
machine drawing right now?" (powermetrics' "Combined Power" is SoC-only and misses the
display — typically the dominant consumer on a laptop — plus storage, RAM and
peripherals). It reads the AppleSmartBattery telemetry via `ioreg`, which is
**readable without privileges** — the sensor is collected even when CPT runs
un-elevated. The source follows the power state:

- **On battery:** battery discharge — the battery's voltage × discharge current (the
  current is negative while discharging).
- **On AC:** wall input (`PowerTelemetryData.SystemPowerIn`). **Charging caveat:** while
  the battery charges, the wall reading INCLUDES the charging power — it is still the
  honest wall draw, but not the system's load alone.

When neither source delivers a plausible value (state unreadable, telemetry missing, or
the validation below fails), the cycle produces **no sensor at all** — graceful
degradation, never a fabricated value.

**Semantics caveat:** the wall-input fields are Apple-internal PMU telemetry, NOT
officially documented. CPT validates them empirically — an internal consistency check
(wall voltage × wall current ≈ wall power), plausibility bounds and narrow, defensive
parsing (the telemetry block's layout is version-volatile) — but the fields may change
across macOS versions; the sensor then degrades gracefully (no value) instead of
publishing garbage. This is the #118 decision overriding #46 ("the product does not
collect power-supply sensors"; the Windows/Linux `--diagnose` reports still state the
battery as *present, not collected* there) FOR THIS SOURCE ONLY — battery sensors beyond
the system-power computation remain out of scope. Like any other unaliased hardware
sensor it publishes only with `publish.hardware: true` (or an explicit
alias/topic override) — the formula has no system part (#118 scope). The macOS `--diagnose`
probe reports the battery/adapter state, the fact readability, the currently selected source
and its #53 consistency-check state (see [Diagnose](#diagnose-what-can-this-machine-monitor)
above).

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
- [x] **Phase 0 — First release (v0.1.0):** config system (YAML in home folder, incl. sampling interval), collector framework + fake-hardware mode, stdout logging loop — validated by the GitHub release pipeline + smoke tests on all three platforms
- [x] Phase 1 — Linux collectors: RAPL, hwmon, GPU (v0.2.0)
- [x] Phase 1.5 — Windows collectors via LibreHardwareMonitorLib — moved up right after Phase 1 so Windows testing can start earlier (PR #38, shipped with v0.3.0)
- [x] Phase 2 — MQTT publishing layer (shipped in v0.2.0, ahead of its planned v0.3.0 slot)
- [x] Phase 3 — Home Assistant MQTT discovery (PR #40, ships with v0.4.0)
- [x] Phase 4 — Sensor filter pipeline: component toggles, globs, overrides, dedup (PR #43, ships with v0.4.0; #45 removed the original "types" axis before shipping — the power-only product decision)
- [x] **Power-only MVP (v0.4.0):** full cut to power telemetry (#45), power estimation (#7, pulled forward from Phase 5), the `--diagnose` capability report (#46)
- [x] Phase 5 — E2E tests & docs (#8, #9)
- [x] **v0.6.0 — Sensor aliases, formula engine, publish defaults:** the `aliases` config maps hardware sensors 1:1 into the formula's parts (#83/#85); the fixed formula engine (#86) publishes the calculated overall (`calculated.system.overall`) when every part resolves, replacing the retired sum-all estimation sensor (#87 — breaking, no migration); the `publish` defaults ({aliased} ∪ {calculated}) and the `kind` origin taxonomy across every surface (#88) — PR #90–#95, issues #83–#88, ships with v0.6.0
- [x] **Phase 7 — macOS support, service installation & polish (v0.7.0 → v0.9.0):** macOS collector via powermetrics (#12), service installation (#13 — systemd user unit + Windows service), the unprivileged whole-system power sensor (#118 — `system-0.system_power` from ioreg), macOS `--diagnose` probes (#111), the root LaunchDaemon service mode (#113), config-surface symmetry + stale-reference hygiene (#110/#119)

## MQTT topic layout

| Topic | Payload | Purpose |
|---|---|---|
| `<topic_prefix>/<host>/<sensor-key>/state` | sensor value | individual sensor state |
| `homeassistant/sensor/<host>/<sensor-key>/config` | discovery JSON | Home Assistant auto-discovery (retained; `<host>`/`<sensor-key>` levels sanitized to `[a-zA-Z0-9_-]`, `.` → `_`) |
| `<topic_prefix>/<host>/availability` | `online`/`offline` | availability / LWT |

The `<host>` segment is the sanitized device identity — `mqtt.device_name` when set, else the machine hostname — and the default `client_id` derives from the same value (see [Configuration](#configuration) above), so topics and broker sessions of several machines stay cleanly separated.

Sensor keys follow the scheme `<component>-<index>.<role>` (e.g. `cpu-0.package_power0`, `gpu-0.core_power`) and are single MQTT topic levels by design: `-` and `.` are neither level separators nor wildcards, so a key never breaks the layout above or subscription filters. The state topic uses the raw key — Home Assistant subscribes to the exact topic string carried in the discovery payload. The discovery topic is the exception: HA's discovery topic matcher only accepts `[a-zA-Z0-9_-]` in the host/key levels and silently ignores configs on topics containing anything else, so its `<host>` and `<sensor-key>` levels are sanitized (`.` → `_`): `cpu-0.package_power0` is discovered via `homeassistant/sensor/<host>/cpu-0_package_power0/config` while its state stays on `<topic_prefix>/<host>/cpu-0.package_power0/state`. Entity unique ids (`cpt_<host>_<sensor-key>`) also keep the raw dotted key — they accept any characters and identify the entity stably.

Calculated sensors (ticket #84's second grammar — live since #87 as the formula's overall) follow a deliberately DISJOINT scheme: `calculated.<subsystem>.<name>` — e.g. `calculated.system.overall`. They are derived readings, not hardware instances: no component-index segment, and both segments are lowercase alphanumerics only (no `_`, no `-`). The two grammars can never produce the same key, so state topics (raw keys) and discovery topics (sanitized forms) cannot collide between them; a calculated key rides the SAME layout rules as above — single topic level, discovery topic sanitized `.` → `_` (`calculated.system.overall` is discovered via `homeassistant/sensor/<host>/calculated_system_overall/config`), raw key in the state topic and unique id.

### State payloads

Every state topic carries one JSON object (culture-invariant, camelCase keys):

```json
{
  "value": 62.5,
  "unit": "W",
  "type": "power",
  "kind": "hardware",
  "name": "CPU Package Power",
  "component": "cpu",
  "timestamp": "2026-12-29T09:00:00+00:00"
}
```

- **`value`** — the reading; **`unit`** — fixed per sensor type (`W` for every sensor: the product is power-only, #45).
- **`type`** — the sensor type (physical quantity), lower-cased (today the only value is `power`).
- **`kind`** — the sensor's ORIGIN (the taxonomy: `hardware` / `calculated` / `estimated`), lower-cased like `type` — deliberately a separate field: `type` is the QUANTITY axis, `kind` the ORIGIN axis (the calculated overall publishes `"kind": "calculated"`).
- **`name`** — the resolved display name (a filter `name` override is folded in); **`component`** — the component-group key (`cpu`, `gpu`, `motherboard`, `storage`, `system` — the calculated overall carries `motherboard`, the established home of system-wide derived readings; #88 exposed the origin taxonomy via the `kind` field WITHOUT reshaping the component surface — it stays as documented).
- **`timestamp`** — the cycle's UTC timestamp; all sensors of one sampling cycle share it.

The whole contract — topics, payload shape, availability/LWT semantics, discovery configs — is pinned end-to-end by the integration suite (fake hardware → in-process broker, #8): states, flags and the formula are verified broker-side, and a graceful shutdown is asserted to leave exactly one `online` + one `offline` announcement (no last will).

### Availability, QoS & retain

- **Availability** (`<topic_prefix>/<host>/availability`): `online` is announced (retained) on every successful connect and reconnect. The client registers a **last will**: the broker publishes `offline` (retained) there when the client disconnects **unexpectedly** (crash, network loss, broker-side disconnect). A **graceful stop** works differently: CPT flushes buffered states, explicitly publishes `offline` and disconnects normally — the will never fires for a planned stop. Both cases leave the same retained `offline` payload on the topic, so `offline` alone does not distinguish a planned stop from an unexpected disconnect.
- **QoS / retain**: state messages use `mqtt.qos` (default `1`) and `mqtt.retain` (default `true`). Availability announcements and Home Assistant discovery configs are **always retained** (late subscribers — e.g. HA after a restart — must see them); discovery configs use the configured QoS.
- **Offline buffering**: states collected while the broker is unreachable accumulate in a bounded queue (default 1000 states, oldest dropped first) and are flushed on reconnect; connection attempts retry with exponential backoff + jitter (capped at 30 s). A full queue is warned about once per episode.

### Home Assistant discovery

Every published sensor gets a retained discovery config — sensors appear in HA without manual configuration — and all configs are re-published on every successful (re)connect (the recovery path for configs whose publish failed during a connection loss):

- **Payload**: `name` (resolved display name), `unique_id` `cpt_<host>_<raw-key>` (a stable entity identity — deliberately NOT derived from `topic_prefix`, so changing the state-topic prefix never orphans HA entities), `state_topic` (the raw-key state topic), `value_template` `{{ value_json.value }}`, `unit_of_measurement` `W`, `device_class` `power`, `state_class` `measurement`, `kind` (the sensor's ORIGIN — `hardware`/`calculated`/`estimated`; a CPT-specific extension of the discovery payload: HA's documented posture is that unknown discovery keys are allowed but ignored, so the attribute is safe across HA versions and changes no entity behavior — it exists so the origin taxonomy is visible when inspecting a config), `availability_topic`, `expire_after`, plus `origin`/`device` blocks (project name, device identity, OS + architecture, app version).
- **`expire_after`** = max(3 × `interval_seconds`, 30 s floor) — HA marks the entity unavailable after that long without a state update (two missed cycles still count as available; a 1 s-interval setup must not flap on a single hiccup).
- **Ghost-entity removal**: a sensor that vanishes from the published set (hardware removal, filter/toggle change) has its discovery config removed — an empty retained payload, HA's documented removal mechanism — after **2 consecutive absent cycles** (one cycle is usually a transient glitch). While any collector is failing, absence counting is **frozen** (#42): a whole-collector outage must never remove its entities and destroy HA history; counting resumes on the next complete cycle, retaining pre-outage absence progress. Removal is per-run: retained configs of a PREVIOUS run (e.g. a component toggled off before a restart) are not removed by this mechanism.

## Contributing

Contributions are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md).

## License

[Apache-2.0](LICENSE) © Florian Faßnacht

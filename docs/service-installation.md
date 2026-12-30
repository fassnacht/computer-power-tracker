# Running as a service (Linux, Windows & macOS)

CPT runs as a foreground console application by default. This guide covers running it as a
**background service** — on Linux via **systemd**, on Windows via the **Service Control
Manager (SCM)**, on macOS via a root **LaunchDaemon** — with install, enable, verify and
stop instructions for all three platforms.

**Relationship to `install.sh`:** the installer installs the **binary only** — it never sets
up a service. Service setup is a separate, deliberate step (the right unit, config location
and broker differ per machine), so it is manual on every platform. The Windows and macOS
binaries are manual downloads from the
[Releases](https://github.com/fassnacht/computer-power-tracker/releases) page — there is no
installer script for either.

---

## Linux — systemd

### Decision: user service (default) vs system service

**The documented default is a systemd USER service** (`systemctl --user`). Rationale:

- **Sensor access needs no root.** The Linux collectors read read-only sysfs files —
  RAPL/powercap (`/sys/class/powercap/...`) and hwmon (`/sys/class/hwmon/...`) — which are
  world-readable on mainstream distributions. CPT never writes to sysfs and has no other
  privileged operation. (`--diagnose` reports per-source readability — run it as your user
  to confirm; see [Troubleshooting](#troubleshooting).)
- **The config resolves naturally.** The default config path is
  `~/.config/computer-power-tracker/config.yaml`; a user service runs with your `$HOME`, so
  no path overrides are needed. A system service runs as **root**, whose default config path
  would be `/root/.config/...` — the wrong user's config — unless overridden.
- **Product posture.** CPT is a portable, per-user tool: the installer itself falls back to
  `~/.local/bin` when `/usr/local/bin` is not writable. A user service keeps install AND
  run root-free.

**The trade-off:** a user service runs inside YOUR systemd instance — it starts when you log
in, and (without [linger](#boot-time-start-without-login-linger)) does not run at boot while
you are logged out. A **system service** starts at boot regardless of login state, but
installing it needs root once.

**When to prefer the system service** (section below): you need boot-time start without
linger, or your machine's sensors are only readable with root (check with `--diagnose`).

### User service (recommended)

Prerequisites: the binary is installed (see [README → Install](../README.md#install) —
`/usr/local/bin` or `~/.local/bin`) and the unit template from
[`packaging/systemd/computer-power-tracker.service`](../../packaging/systemd/computer-power-tracker.service).

1. **Give the binary the suffix-less name.** `install.sh` installs it as
   `computer-power-tracker-<rid>` — `computer-power-tracker-linux-x64` on x64,
   `computer-power-tracker-linux-arm64` on ARM — into `/usr/local/bin`, or into
   `~/.local/bin` when that was not writable (it prints the full path at the end). The unit
   template and the commands in this guide use the suffix-less name `computer-power-tracker`;
   create a symlink where the unit's `ExecStart` looks for it:

   ```sh
   mkdir -p ~/.local/bin
   ln -sfn /usr/local/bin/computer-power-tracker-linux-x64 ~/.local/bin/computer-power-tracker
   ```

   Adapt the target to your install — `~/.local/bin/computer-power-tracker-linux-x64` if
   install.sh fell back to the user-local directory, `linux-arm64` on ARM machines.
   (`ln -sfn` replaces an existing link safely — newer install.sh versions create the stable
   entry point automatically, so the step is then a no-op re-run.)

2. **Create the config first.** Run the binary once in a console — the first run writes the
   commented default template to `~/.config/computer-power-tracker/config.yaml`; set
   `mqtt.host` to your broker (the default is `localhost`, which retries forever without a
   broker). Stop it with Ctrl+C:

   ```sh
   computer-power-tracker          # creates the config on first run; Ctrl+C to stop
   ```

3. **Install the unit** (the template's `ExecStart` is `%h/.local/bin/computer-power-tracker`
   — the stable name from step 1; adjust it if the binary lives elsewhere):

   ```sh
   mkdir -p ~/.config/systemd/user
   cp packaging/systemd/computer-power-tracker.service ~/.config/systemd/user/
   systemctl --user daemon-reload
   ```

4. **Enable and start:**

   ```sh
   systemctl --user enable --now computer-power-tracker.service
   ```

5. **Verify:**

   ```sh
   systemctl --user status computer-power-tracker.service     # active (running)
   journalctl --user-unit computer-power-tracker.service -f   # live log (stdout → journal)
   ```

   The application log goes to stdout, which the user journal captures — the cycle tables
   (see the README) appear in `journalctl`. Telemetry health is visible broker-side: the
   retained `<topic_prefix>/<host>/availability` topic and the Home Assistant entities.

6. **Stop semantics:** `systemctl --user stop computer-power-tracker.service` sends SIGTERM —
   the generic host shuts down gracefully (the sampling loop stops, the MQTT publisher
   announces `offline` and disconnects, exit code 0). The unit's `Restart=on-failure`
   retries a failed start (a broken config aborts with a non-zero exit — the journal shows
   the error on every attempt, spaced by `RestartSec=5`); `StartLimitBurst=5` /
   `StartLimitIntervalSec=60` cap the retries, so a permanently broken config stops after
   5 attempts instead of retrying forever.

#### Boot-time start without login (linger)

User services otherwise run only inside your login session. To start the service at boot
(and keep it running while nobody is logged in):

```sh
sudo loginctl enable-linger "$USER"
```

(Disabling: `sudo loginctl disable-linger "$USER"`. Check: `loginctl show-user "$USER" -p Linger`.)

### System service (alternative)

Use this when you need boot-time start without linger, or root-readable sensors. Run it as
**your user** (`User=`), not root — root is only needed if `--diagnose` proves your sensors
are root-only. The config path is pinned explicitly (`CPT_CONFIG_PATH`) so it does not
depend on `$HOME` resolution:

`/etc/systemd/system/computer-power-tracker.service`:

```ini
[Unit]
Description=Computer Power Tracker — hardware power telemetry to MQTT
Documentation=https://github.com/fassnacht/computer-power-tracker
After=network-online.target
Wants=network-online.target
StartLimitIntervalSec=60
StartLimitBurst=5

[Service]
Type=exec
User=YOUR_USERNAME
Environment=CPT_CONFIG_PATH=/home/YOUR_USERNAME/.config/computer-power-tracker/config.yaml
ExecStart=/usr/local/bin/computer-power-tracker
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
```

(The `ExecStart` above assumes the suffix-less binary name — `install.sh` installs
`computer-power-tracker-<rid>`, so create the symlink next to the binary first, or point
`ExecStart` at the RID-suffixed file: `sudo ln -sfn /usr/local/bin/computer-power-tracker-linux-x64
/usr/local/bin/computer-power-tracker`.)

Install and verify (note: system units — no `--user`):

```sh
sudo cp computer-power-tracker.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now computer-power-tracker.service
systemctl status computer-power-tracker.service
journalctl -u computer-power-tracker.service -f
```

---

## Windows — Service Control Manager

### Approach

The binary ships with native service support via
**`Microsoft.Extensions.Hosting.WindowsServices`** (`AddWindowsService()` in the host
builder). The wiring is **context-aware**: it activates only when the process is hosted by
the SCM — a normal console run (double-click, PowerShell, CI) is completely unaffected.
When SCM-hosted, an SCM **stop** drives the same graceful shutdown as SIGTERM on Linux: the
sampling loop stops, the MQTT publisher announces `offline` and disconnects, and the process
exits cleanly (the wait is bounded by the host shutdown timeout — `HostOptions.ShutdownTimeout`,
default 30 s).

The service runs as **LocalSystem** by default — which satisfies the PawnIO elevation
requirement for CPU-side power sensors (the PawnIO device denies non-elevated opens; see the
README's [Windows requirements](../README.md#windows-cpu-power-sensors-need-the-pawnio-driver)).
No log-on account configuration is needed.

### Install

1. **Download the binary** from the
   [Releases](https://github.com/fassnacht/computer-power-tracker/releases) page
   (`computer-power-tracker-win-x64.exe`). Recommended location:
   `C:\ProgramData\computer-power-tracker\` — a space-free path (no `sc.exe` quoting
   minefield) that LocalSystem can read.

2. **Decide where the config lives.** The service runs as LocalSystem, so the DEFAULT config
   path would be the SYSTEM profile —
   `C:\Windows\System32\config\systemprofile\.config\computer-power-tracker\config.yaml` —
   which works but is awkward to find and edit. The recommended setup pins an explicit
   shared location: from an **elevated** console, run the binary once with `--config` (the
   first run creates the directory and the commented template; Ctrl+C to stop), then edit
   `mqtt.host`:

   ```powershell
   C:\ProgramData\computer-power-tracker\computer-power-tracker-win-x64.exe --config C:\ProgramData\computer-power-tracker\config.yaml
   ```

3. **Register the service** (elevated PowerShell):

   ```powershell
   New-Service -Name ComputerPowerTracker -DisplayName "Computer Power Tracker" `
     -BinaryPathName "C:\ProgramData\computer-power-tracker\computer-power-tracker-win-x64.exe --config C:\ProgramData\computer-power-tracker\config.yaml" `
     -StartupType Automatic
   Start-Service ComputerPowerTracker
   ```

   `sc.exe` equivalent (classic syntax — note the MANDATORY space after each `=`; for paths
   with spaces, the whole `binPath` value needs the escaped-quote form shown):

   ```
   sc.exe create ComputerPowerTracker binPath= "C:\ProgramData\computer-power-tracker\computer-power-tracker-win-x64.exe --config C:\ProgramData\computer-power-tracker\config.yaml" start= auto
   sc.exe start ComputerPowerTracker
   ```

   (`start= delayed-auto` delays the start until boot has settled, if you prefer.)

### Verify

- **Service state:** `Get-Service ComputerPowerTracker` / `sc.exe query ComputerPowerTracker`
  (`STATE : 4 RUNNING`), or the Services MMC (`services.msc`).
- **Event log:** Event Viewer → Windows Logs → **System**, source **Service Control Manager**
  — SCM lifecycle events (e.g. Event ID 7036, "The ComputerPowerTracker service entered the
  running state"). Quick check:

  ```powershell
  Get-WinEvent -FilterHashtable @{ LogName = 'System'; ProviderName = 'Service Control Manager' } -MaxEvents 50 |
    Where-Object { $_.Message -like '*ComputerPowerTracker*' } | Format-List TimeCreated, Id, Message
  ```

- **Telemetry health:** the product's own signal — the retained availability topic
  (`online`) and the Home Assistant entities at the broker.

**Logging caveat:** CPT logs through a single Serilog **console** sink (stdout). A Windows
service has no console, so application log lines are **not captured anywhere by default** —
the WindowsServices package's event-log logging provider belongs to the
Microsoft.Extensions.Logging pipeline, which CPT deliberately replaces with the Serilog
sink (a Serilog event-log sink for service mode is a candidate follow-up, not part of
#13). For log output, run the binary in a console (same config via `--config`); use the
checks above for service state. The SCM's own start/stop events ARE in the System event log.

### Stop & uninstall

- **Stop:** `Stop-Service ComputerPowerTracker` / `sc.exe stop ComputerPowerTracker` — the
  SCM stop triggers the graceful shutdown above; the service reports *stopped* once the host
  has shut down.
- **Remove the service:** `sc.exe delete ComputerPowerTracker` (after stopping it). The
  binary and the config are NOT touched — remove them manually if you want them gone (the
  same posture as the Linux installer's uninstall).

---

## macOS — LaunchDaemon (root, boot-time)

### Decision: one mode — the system-side root daemon

Unlike Linux (where the user service is the documented default), macOS has ONE documented
service mode: a **LaunchDaemon** — root, boot-time, no login required. Rationale:

- **The CPU/GPU power source is root-gated.** `powermetrics` must be invoked as the
  superuser (the #12 collector's gate — a non-root run exits with "must be invoked as the
  superuser"). A root daemon makes those sensors automatic without interactive sudo: the
  collector's root check passes at boot, so its one-time elevation warning becomes
  interactive-only. The whole-system power sensor (`system-0.system_power`, #118) is
  unprivileged either way.
- **Boot-time start is native.** LaunchDaemons load at every boot regardless of login —
  no linger equivalent is needed, and the Linux user-vs-system dilemma does not exist
  here (a daemon is always system-side).
- **The config path is pinned.** A root daemon's `$HOME` is `/var/root`, so its DEFAULT
  config path would land in `/var/root/.config/...` — surprising and awkward to find. The
  documented setup pins `CPT_CONFIG_PATH` to the machine-wide location
  `/Library/Application Support/computer-power-tracker/config.yaml` — the macOS analogue
  of Windows' `C:\ProgramData\...` (no user profile involved).
- **The collector runs AS-IS** under the daemon: `powermetrics` is spawned per sampling
  cycle (~1–1.5 s sample window, ~10–15% duty at the default 10 s interval). A resident
  streaming `powermetrics` process would amortize the window but adds process-lifecycle +
  streaming-parse complexity — a future decision if the duty cycle ever matters (#113).

### Install

Prerequisites: the binary (manual download — there is no macOS installer script) and a
repo checkout — the copy commands in steps 2-3 run from its root (step 2 seeds the config
from `config.example.yaml`; step 3 copies the plist template from
[`packaging/launchd/`](../../packaging/launchd/computer-power-tracker.plist)).

1. **Install the binary** under the suffix-less stable name the plist expects
   (adjust the source path to wherever you downloaded the `computer-power-tracker-osx-arm64`
   asset; verify it against `SHA256SUMS.txt` like the README's manual-download section):

   ```sh
   sudo cp ~/Downloads/computer-power-tracker-osx-arm64 /usr/local/bin/computer-power-tracker
   sudo chmod 755 /usr/local/bin/computer-power-tracker
   ```

   (The release binary is not notarized — if Gatekeeper blocks it on first run, remove the
   quarantine attribute once: `sudo xattr -d com.apple.quarantine /usr/local/bin/computer-power-tracker`.)

2. **Create the config first** — seed it from the repo checkout, elevated. (The application
   only writes its commented template at the DEFAULT home-folder path; an explicitly pinned
   path must already exist — running with `--config` at a missing file aborts with exit 1.
   `config.example.yaml` is a fully commented config that loads as-is.)

   ```sh
   sudo mkdir -p "/Library/Application Support/computer-power-tracker"
   sudo cp config.example.yaml "/Library/Application Support/computer-power-tracker/config.yaml"
   sudo vi "/Library/Application Support/computer-power-tracker/config.yaml"
   ```

   In the editor, set `mqtt.host` to your broker — the example/default is `localhost`,
   which retries forever without one. (`vi` ships with macOS; `sudo nano` works too if you
   have it.) The seeded directory and file are root-owned: a normal user can read but not
   write them — edit them elevated (`sudo` / a root editor) when changing them. Only this
   elevated setup step creates the config; the daemon only ever READS it (no local
   persistence — house rule).

3. **Install the plist.** `/Library/LaunchDaemons` enforces strict ownership — the plist
   must be root-owned and not group/world-writable, or `launchctl bootstrap` refuses it:

   ```sh
   sudo cp packaging/launchd/computer-power-tracker.plist /Library/LaunchDaemons/
   sudo chown root:wheel /Library/LaunchDaemons/computer-power-tracker.plist
   sudo chmod 644 /Library/LaunchDaemons/computer-power-tracker.plist
   ```

4. **Load and start** — modern `launchctl` syntax (`bootstrap` loads AND starts it; the
   legacy `load`/`unload` pair still works but is superseded):

   ```sh
   sudo launchctl bootstrap system /Library/LaunchDaemons/computer-power-tracker.plist
   ```

   `RunAtLoad` starts it immediately, and every `/Library/LaunchDaemons` plist loads
   automatically at every boot — **bootstrap IS the enable step** (there is no separate
   enable/disable state unless you use `launchctl disable` — see below).

### Verify

- **Daemon state:**

  ```sh
  sudo launchctl print system/com.github.fassnacht.computer-power-tracker
  ```

  (`state = running`, last exit code 0; `sudo launchctl list` shows it too.)
- **Sensors:** the root-run collector emits `cpu-0.cpu_power` / `gpu-0.gpu_power` — the
  elevation warning does NOT appear (the root check passes under the daemon). A one-shot
  sanity check of the same root gate: `sudo /usr/local/bin/computer-power-tracker --diagnose`
  (the powermetrics probe reports "runs as root"). Telemetry health is visible
  broker-side: the retained `<topic_prefix>/<host>/availability` topic and the Home
  Assistant entities.
- **Logs:** a LaunchDaemon has **no console** — launchd captures the daemon's stdout/stderr
  into the **unified log** by default (the plist deliberately sets no
  `StandardOutPath`/`StandardErrorPath`; a file sink would be ticket #108's territory).
  The cycle tables (see the README) land there, the way `journalctl` does on Linux:

  ```sh
  log show   --last 10m --predicate 'process == "computer-power-tracker"' --info  # history
  log stream --predicate 'process == "computer-power-tracker"' --info            # live
  ```

  (Console.app shows the same stream — search the process name.)

### Stop & uninstall

- **Stop / remove now:**

  ```sh
  sudo launchctl bootout system/com.github.fassnacht.computer-power-tracker
  ```

  `bootout` sends SIGTERM — the generic host shuts down gracefully (the sampling loop
  stops, the MQTT publisher announces `offline` and disconnects), the same path as
  Ctrl+C in a console run.
- **Keep it from starting at the next boot** without removing the file:

  ```sh
  sudo launchctl bootout system/com.github.fassnacht.computer-power-tracker
  sudo launchctl disable system/com.github.fassnacht.computer-power-tracker
  ```

  (Re-enable: `sudo launchctl enable system/com.github.fassnacht.computer-power-tracker`
  + bootstrap again.)
- **Full removal:** bootout, then `sudo rm /Library/LaunchDaemons/computer-power-tracker.plist`.
  The binary and the config are NOT touched — remove them manually if you want them gone
  (the same posture as the other platforms).

**Restart semantics:** `KeepAlive { SuccessfulExit = false }` restarts on a FAILED exit
only — a clean exit 0 (the graceful shutdown) is not restarted; that is the
`Restart=on-failure` analogue. `ThrottleInterval 30` spaces the retries. Difference from
the Linux unit: launchd has **no StartLimitBurst equivalent**, so a permanently broken
config (exit 1 with the error on stderr) retries every 30 s instead of stopping after 5
attempts — the error is visible in the unified log on every attempt.

---

## Troubleshooting

- **Sensors missing under the service?** Run `--diagnose` **as the same identity the service
  runs as**: your own shell for a Linux user service; `sudo -u YOUR_USERNAME computer-power-tracker --diagnose`
  for a system service with `User=`; an elevated console for the Windows service (LocalSystem);
  `sudo computer-power-tracker --diagnose` for the macOS LaunchDaemon (root is the daemon's
  identity — the powermetrics probe reports "runs as root" when the gate passes).
  The report says per source whether it is readable and WHY not (missing kernel module,
  permissions, VM/container). A user-service machine whose sensors are root-only is the case
  for the system-service variant.
- **Unit fails to start (Linux)?** `systemctl --user status` / `journalctl` shows the exit;
  the most common cause is a wrong `ExecStart` path — check with `ls -l` (the suffix-less
  symlink from step 1 must resolve). A broken config aborts with exit 1 and the message on
  **stderr** — systemd captures both streams into the journal.
- **Config not picked up?** Check the path the service actually reads: the user service uses
  `~/.config/computer-power-tracker/config.yaml`; the Windows service uses whatever
  `--config` (or `CPT_CONFIG_PATH`) pins — without an override, LocalSystem reads the SYSTEM
  profile path (see above); the macOS LaunchDaemon always uses the pinned `CPT_CONFIG_PATH`
  (`/Library/Application Support/computer-power-tracker/config.yaml` — never
  `/var/root/.config/...`).
- **Want the logs?** Console-run the binary with the same `--config` — identical behavior
  minus the service wrapper (Linux: `journalctl` already captures the service's stdout;
  macOS: the unified log already captures the daemon's — see the `log show`/`log stream`
  commands above).

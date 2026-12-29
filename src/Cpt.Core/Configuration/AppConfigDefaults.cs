namespace Cpt.Core.Configuration;

/// <summary>
/// Built-in default configuration: the values used when a key is missing from the
/// config file, and the template written to the default location on first run.
/// </summary>
public static class AppConfigDefaults
{
    /// <summary>
    /// Creates the built-in default configuration (equivalent to parsing the template below).
    /// </summary>
    public static AppOptions Create() => new();

    /// <summary>
    /// Default <c>config.yaml</c> content. Matches the schema of config.example.yaml;
    /// written to the default config location on first run when no file exists.
    /// </summary>
    public const string DefaultConfigTemplate = """
        # computer-power-tracker configuration
        #
        # This file was created automatically on first run.
        # Default location (all OSes):
        #   ~/.config/computer-power-tracker/config.yaml
        #   (Windows: %USERPROFILE%\.config\computer-power-tracker\config.yaml)
        #
        # Override the location with --config <path> or the CPT_CONFIG_PATH
        # environment variable (precedence: --config > CPT_CONFIG_PATH > default).
        # Missing keys fall back to the built-in defaults shown below;
        # unknown keys are ignored (a warning is reported).

        mqtt:
          # Master switch: false disables publishing entirely (no broker contact at all —
          # pure stdout runs). mqtt.host must still be a non-empty value.
          enabled: true
          # Broker hostname or address (must not be empty) — the BROKER, not this device
          # (see device_name below).
          host: localhost
          port: 1883 # Broker TCP port (1-65535)
          # Broker authentication (both empty = no authentication; never logged).
          user: ""
          password: ""
          # Connect via TLS (false = plain TCP).
          tls: false
          # CA certificate for TLS broker validation: path to a PEM file with the CA
          # certificate (self-signed / private-CA brokers). Only used with tls: true;
          # a missing/unreadable/invalid file aborts startup. Empty = OS trust store.
          # The PEM REPLACES the OS trust store for the connection (see the README's
          # MQTT section).
          ca_certificate: ""
          # Empty (default) = derived from the device identity:
          #   computer-power-tracker-<device_name or hostname>
          # so several machines can share one broker without session collisions.
          # Set an explicit id only when a fixed id is required (e.g. broker ACLs).
          client_id: ""
          # Friendly name of THIS device in topics (sanitized like a hostname): when
          # set, it replaces the machine hostname in the topic <host> segment below
          # and in the default client_id above. Empty (default) = machine hostname.
          # Note: mqtt.host (above) is the BROKER address, not this device.
          device_name: ""
          # Topic layout: <topic_prefix>/<host>/<sensor-key>/state
          # (an empty value falls back to "cpt").
          topic_prefix: cpt
          # Home Assistant MQTT discovery prefix (an empty value falls back to
          # "homeassistant")
          discovery_prefix: homeassistant
          # QoS level for sensor state messages (0, 1 or 2).
          qos: 1
          # Retain sensor state messages (discovery configs and availability
          # announcements are always retained).
          retain: true

        collector:
          # Sampling interval in seconds (>= 1). The first cycle runs immediately at
          # startup; a config change takes effect on restart (no hot reload).
          interval_seconds: 10
          # Demo/test mode: emits a deterministic set of fake sensors instead of
          # reading hardware (see the README's demo section).
          fake_hardware: false
          # Windows: CPU-side power sensors need the PawnIO ring0 driver — a dependency
          # of the bundled LibreHardwareMonitor (>= 0.9.5) that CPT deliberately does
          # NOT bundle or install itself. Without it, CPU power reads 0 (CPT warns once
          # per process). Install PawnIO from https://pawnio.eu or run the
          # LibreHardwareMonitor GUI once to be prompted; GPU power is unaffected.
          # Elevation: the PawnIO device denies opens from non-elevated processes — even
          # with the driver installed, CPU-side sensors read a silent 0 unless CPT runs
          # elevated (run it as administrator; service mode, future #13, runs as SYSTEM
          # and is unaffected).

          # Level 1: component groups (coarse on/off). Groups missing from the config
          # default to enabled; a disabled group is absolute.
          components:
            cpu:         { enabled: true }
            gpu:         { enabled: true }
            motherboard: { enabled: true }
            storage:     { enabled: true }

          # Level 2: per-sensor filtering. Pipeline order: component toggles (above) →
          # include/exclude patterns → per-sensor overrides → default dedup rules.
          # Each stage narrows the set; an `enabled: true` override re-admits a sensor
          # dropped by the pattern stage (component toggles stay absolute — a disabled
          # group stays off).
          #
          # Patterns are globs matched against the sensor KEY (e.g. "cpu-0.package_power0"):
          # '*' matches any run of characters, '?' matches exactly one character
          # (case-sensitive; no escape syntax — keys never contain '*' or '?'). INCLUDE
          # BEATS EXCLUDE when both match; a non-empty include list acts as a whitelist
          # (sensors matching no include pattern are dropped). Empty/whitespace patterns
          # are ignored with a warning.
          # (Ticket #45: the pre-cut `types:` allow-list key is gone — every collected
          # sensor is power; a stale `types:` key is ignored with a warning.)
          sensor_filters:
            # Exclude patterns (glob)
            exclude: []
            # Include patterns (glob) — takes precedence over exclude when both match
            include: []
            # Per-sensor overrides, keyed by the full normalized sensor key
            # "<component>-<index>.<role>" (e.g. "cpu-0.package_power0"). All fields are
            # optional: `enabled` overrides the pattern result (but never a component
            # toggle — a disabled group stays off); `topic_key` replaces the sensor key in
            # the MQTT topic layout and must be a single valid topic level (no '/', '+'
            # or '#'); `name` sets the display name (e.g. in Home Assistant — any
            # printable text, but no control characters); `multiplier` is a calibration
            # factor applied to the value (finite, > 0, and the calibrated value must
            # stay finite).
            # Unknown or invalid override keys/values produce a warning (once per run)
            # and fall back to the raw values — never fatal.
            #
            # Default dedup (avoid double counting): when a CPU power sensor is present
            # (e.g. RAPL "cpu-0.package_power0"), motherboard power channels that measure
            # CPU power (display name containing "cpu", "core" or "package") are
            # suppressed — the published set is the deduped set (Phase 5's estimation
            # consumes it). An `enabled: true` override re-adds such a sensor when it is
            # a genuinely separate rail. Note: a `name` override does NOT re-admit a
            # suppressed sensor (rule D1 keys off the raw collector name) — use
            # `enabled: true` for that. The rule table lives in the code
            # (Cpt.Core FilterService / SensorDedupRules).
            overrides: {}
            # Example:
            # overrides:
            #   "cpu-0.package_power0":
            #     enabled: true
            #     topic_key: cpu_power        # custom MQTT topic key
            #     name: "CPU Package Power"   # display name in Home Assistant
            #     multiplier: 1.0             # calibration factor

        estimation:
          # Estimated total power — published as a regular power sensor (key
          # motherboard-0.estimated_total_power, device_class power, unit W):
          #
          #   estimate = (sum of the measured power sensors / vrm_efficiency) + sum(fixed_watts)
          #
          # The measured sum is the DEDUPLICATED, post-filter power set (the
          # collector.sensor_filters pipeline output — only power-type sensors enter the
          # sum). Division by the efficiency: the sensors measure the power the
          # components receive AFTER the voltage-regulator losses, so the wall draw is
          # the measured sum DIVIDED by the efficiency (0.9 ≈ 11% VRM loss → the
          # estimate grows). The fixed watts estimate unmeasured component draws and
          # are added afterwards, UNADJUSTED (the knob is specifically the VRM's
          # efficiency).
          #
          # No power sensors available (e.g. no RAPL) → the estimate is the fixed
          # watts only, with a warning log (once per run).
          # Master switch: false publishes no estimate at all (silently).
          enabled: true
          # VRM efficiency: must be > 0 and <= 1 (0 would divide by zero; > 1 is not
          # a loss). Invalid values are rejected at startup; a runtime guard (direct
          # construction) skips the loss adjustment (efficiency 1.0) with a warning.
          vrm_efficiency: 0.9
          # Fixed watt estimates for components without sensors — summed as configured
          # (missing components fall back to the defaults below; 0 disables a
          # component; negative/invalid values are ignored with a warning).
          fixed_watts:
            ram: 5
            storage: 3
            fans: 4
            usb_peripherals: 2

        # Sensor aliases: map existing hardware sensors — by exact sensor key — to fixed
        # formula parts (cpu_power, gpu_power), strictly 1:1 — no summing: one key maps to
        # at most one part, and one part is fed by at most one key. The formula itself is
        # fixed in code; an alias only picks WHICH sensor feeds each part. A key this
        # machine does not have is not a config error (runtime condition). Empty = no
        # aliases configured.
        # Example:
        # aliases:
        #   cpu-0.package_power0: cpu_power
        #   gpu-0.gpu_package_power0: gpu_power
        aliases: {}

        logging:
          # serilog levels (case-insensitive): verbose | debug | information | warning | error | fatal
          level: information
        """;
}

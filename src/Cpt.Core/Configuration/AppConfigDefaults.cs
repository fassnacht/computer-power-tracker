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
          host: localhost
          port: 1883
          user: ""
          password: ""
          # Validate the broker certificate (false = plain TCP).
          tls: false
          # CA certificate for TLS broker validation: path to a PEM file with the CA
          # certificate (self-signed / private-CA brokers). Only used with tls: true;
          # a missing/unreadable/invalid file aborts startup. Empty = OS trust store.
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
          topic_prefix: cpt
          # Home Assistant MQTT discovery prefix
          discovery_prefix: homeassistant
          qos: 1
          retain: true

        collector:
          # Sampling interval in seconds (>= 1)
          interval_seconds: 10
          # Demo/test mode: emits a deterministic set of fake sensors
          fake_hardware: false

          # Level 1: component groups (coarse on/off)
          components:
            cpu:          { enabled: true }
            gpu:          { enabled: true }
            motherboard:  { enabled: true }
            memory:       { enabled: true }
            storage:      { enabled: true }
            fans:         { enabled: true }
            voltages:     { enabled: true }
            temperatures: { enabled: true }

          # Level 2: per-sensor filtering. Pipeline order: component toggles (above) →
          # sensor-type allow-list → include/exclude patterns → per-sensor overrides →
          # default dedup rules. Each stage narrows the set; an `enabled: true` override
          # re-admits a sensor dropped by the type or pattern stage (component toggles
          # stay absolute — a disabled group stays off).
          #
          # Patterns are globs matched against the sensor KEY (e.g. "cpu-0.package_power0"):
          # '*' matches any run of characters, '?' matches exactly one character
          # (case-sensitive; no escape syntax — keys never contain '*' or '?'). INCLUDE
          # BEATS EXCLUDE when both match; a non-empty include list acts as a whitelist
          # (sensors matching no include pattern are dropped). Empty/whitespace patterns
          # are ignored with a warning.
          sensor_filters:
            # Sensor types to publish (case-insensitive enum names: power, temperature,
            # fan, voltage). DEFAULT (key absent): [power] — the product is power
            # telemetry (Phase 5's estimation consumes the power set), so
            # temperature/fan/voltage sensors are opt-in. An explicit empty list means
            # NO type filtering (all types pass — consistent with the empty
            # include/exclude lists); a list containing only invalid names falls back
            # to the default (invalid names are warned about).
            types: [power]
            # Exclude patterns (glob)
            exclude: []
            # Include patterns (glob) — takes precedence over exclude when both match
            include: []
            # Per-sensor overrides, keyed by the full normalized sensor key
            # "<component>-<index>.<role>" (e.g. "cpu-0.package_power0"). All fields are
            # optional: `enabled` overrides the type/pattern result (but never a component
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
          # Estimated total power = deduplicated sum of measured sensors + loss model
          enabled: true
          # Voltage regulator module efficiency (measured power is drawn after losses)
          vrm_efficiency: 0.9
          # Fixed watt estimates for components without sensors
          fixed_watts:
            ram: 5
            storage: 3
            fans: 4
            usb_peripherals: 2

        logging:
          # serilog levels: verbose | debug | information | warning | error | fatal
          level: information
        """;
}

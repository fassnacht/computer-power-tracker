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

          # Level 2: per-sensor filtering (keys are normalized, e.g. "cpu-0.package_power0")
          sensor_filters:
            # Exclude patterns (glob). Include takes precedence when both match.
            exclude: []
            include: []
            # Per-sensor overrides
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

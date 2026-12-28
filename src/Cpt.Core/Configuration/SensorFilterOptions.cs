using Cpt.Core.Sensors;

namespace Cpt.Core.Configuration;

/// <summary>
/// Level 2 filtering: per-sensor include/exclude patterns and overrides
/// (YAML section <c>collector.sensor_filters</c>). Sensor keys are normalized,
/// e.g. <c>cpu-0.package_power0</c>.
/// </summary>
public sealed class SensorFilterOptions
{
    /// <summary>Exclude patterns (glob). Include takes precedence when both match.</summary>
    public List<string> Exclude { get; set; } = [];

    /// <summary>Include patterns (glob). Takes precedence over excludes.</summary>
    public List<string> Include { get; set; } = [];

    /// <summary>
    /// The default type allow-list for a config that does not set <c>types</c> (or
    /// sets it to null): the product is POWER telemetry — the Phase 5 estimation
    /// consumes the power set — so only Power-type sensors are published by
    /// default; temperature/fan/voltage are opt-in. Maintainer decision recorded
    /// with ticket #6 (tested on Linux: temperature/fan/voltage values were
    /// visible and should not be published by default).
    /// </summary>
    public static IReadOnlyList<string> DefaultTypeNames { get; } = ["power"];

    /// <summary>
    /// The sensor-type allow-list (YAML <c>types</c>): names are matched
    /// case-insensitively against <see cref="SensorType"/> (e.g. "power",
    /// "Temperature"). Default (key absent or null): <see cref="DefaultTypeNames"/>
    /// (power only). An EXPLICIT EMPTY list means NO type filtering (all types
    /// pass — consistent with the empty include/exclude lists); a list containing
    /// only invalid names falls back to the default (the invalid names are warned
    /// about — a typo'd list must never silently become unrestricted). Parsing
    /// and validation happen in the filter pipeline
    /// (<c>Cpt.Core.Filtering.FilterService</c>), not the loader: unknown/invalid
    /// entries degrade to a warning, never fatal.
    /// </summary>
    public List<string> Types { get; set; } = [.. DefaultTypeNames];

    /// <summary>Per-sensor overrides keyed by normalized sensor key.</summary>
    public Dictionary<string, SensorOverrideOptions> Overrides { get; set; } = new();
}

/// <summary>
/// Per-sensor overrides (YAML <c>collector.sensor_filters.overrides</c> values).
/// All fields are optional; unset fields keep their built-in behaviour.
/// </summary>
public sealed class SensorOverrideOptions
{
    /// <summary>Force a sensor on or off, overriding the include/exclude result.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Custom MQTT topic key for the sensor.</summary>
    public string? TopicKey { get; set; }

    /// <summary>Display name (e.g. in Home Assistant).</summary>
    public string? Name { get; set; }

    /// <summary>Calibration factor applied to the sensor value; must be &gt; 0.</summary>
    [PositiveNumber(ErrorMessage = "sensor override multiplier must be greater than 0.")]
    public double? Multiplier { get; set; }
}

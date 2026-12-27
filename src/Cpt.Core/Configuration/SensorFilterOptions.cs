namespace Cpt.Core.Configuration;

/// <summary>
/// Level 2 filtering: per-sensor include/exclude patterns and overrides
/// (YAML section <c>collector.sensor_filters</c>). Sensor keys are normalized,
/// e.g. <c>cpu#0/package_power0</c>.
/// </summary>
public sealed class SensorFilterOptions
{
    /// <summary>Exclude patterns (glob). Include takes precedence when both match.</summary>
    public List<string> Exclude { get; set; } = [];

    /// <summary>Include patterns (glob). Takes precedence over excludes.</summary>
    public List<string> Include { get; set; } = [];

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

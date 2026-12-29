namespace Cpt.Core.Sensors;

/// <summary>
/// A single normalized sensor reading.
/// <para>
/// <see cref="Key"/> is the stable, human-readable identifier produced by
/// <see cref="SensorKeys.Build"/> (hardware scheme: <c>&lt;component&gt;-&lt;index&gt;.&lt;role&gt;</c>)
/// or <see cref="SensorKeys.BuildCalculated"/> (calculated scheme:
/// <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c> — ticket #84). Keys become MQTT topics and
/// Home Assistant entity ids later on, so they must be deterministic and stable across runs
/// and reboots — see <see cref="SensorKeys"/> for the full scheme and the rules collectors
/// must follow.
/// </para>
/// </summary>
public sealed record HardwareSensor
{
    /// <summary>
    /// Normalized, stable sensor key (e.g. <c>cpu-0.package_power0</c>, or — calculated
    /// sensors, ticket #84 — <c>calculated.system.overall</c>). Produced by
    /// <see cref="SensorKeys.Build"/> / <see cref="SensorKeys.BuildCalculated"/>; never
    /// derived from volatile information such as enumeration order side effects or timestamps.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>The component group this sensor belongs to.</summary>
    public required ComponentGroup Component { get; init; }

    /// <summary>The physical quantity measured. Ticket #45 (power-only cut): power is
    /// the only remaining quantity — see <see cref="SensorType"/>.</summary>
    public required SensorType Type { get; init; }

    /// <summary>
    /// The ORIGIN of the reading — hardware measurement, formula derivation or the
    /// loss-model estimation (ticket #84; see <see cref="SensorKind"/>). Defaults to
    /// <see cref="SensorKind.Hardware"/>: collector-produced sensors are hardware by
    /// construction. Ticket #88 exposes the kind across the user-facing surfaces (table
    /// / debug lines / state payload / HA discovery).
    /// </summary>
    public SensorKind Kind { get; init; } = SensorKind.Hardware;

    /// <summary>Current value in the unit implied by <see cref="Type"/> (see <see cref="Unit"/>).</summary>
    public required double Value { get; init; }

    /// <summary>Human-readable display name (e.g. "CPU Package Power").</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The unit of measurement, derived from <see cref="Type"/> so type and unit can never
    /// disagree (<c>W</c>, <c>°C</c>, <c>RPM</c>, <c>V</c>).
    /// </summary>
    public string Unit => Type.GetUnit();
}

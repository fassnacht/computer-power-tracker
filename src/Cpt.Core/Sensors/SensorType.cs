namespace Cpt.Core.Sensors;

/// <summary>
/// The physical quantity a sensor measures. The unit is fixed per type (see
/// <see cref="SensorTypeExtensions.GetUnit"/>) so that units can never drift from the type.
/// <para>
/// <b>Power only (ticket #45):</b> the product is POWER telemetry — the temperature/fan/
/// voltage collection was cut entirely, so Power is the only remaining value. The enum
/// (rather than dropping the property) stays because the type is part of the public output
/// contracts that ticket #45 must not change: the MQTT state payload serializes
/// <c>sensor.Type.ToString().ToLowerInvariant()</c> (Cpt.Mqtt) and the CLI table formats
/// <c>sensor.Type.ToString()</c> — both keep working with a single-value enum, publishing
/// <c>"type": "power"</c> as before. If a future ticket ever reintroduces other quantities,
/// new enum values + unit entries are added here; until then every sensor is power.
/// </para>
/// </summary>
public enum SensorType
{
    /// <summary>Electrical power draw, measured in watts (W).</summary>
    Power,
}

/// <summary>
/// Unit mapping for <see cref="SensorType"/>. Units are part of the public output format
/// (CLI table, later MQTT/HA payloads) and therefore must not change casually.
/// </summary>
public static class SensorTypeExtensions
{
    private static readonly Dictionary<SensorType, string> Units = new()
    {
        [SensorType.Power] = "W",
    };

    /// <summary>The unit of the quantity (e.g. <c>W</c>).</summary>
    public static string GetUnit(this SensorType type) => Units[type];
}

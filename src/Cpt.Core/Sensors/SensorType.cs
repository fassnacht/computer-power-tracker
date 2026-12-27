namespace Cpt.Core.Sensors;

/// <summary>
/// The physical quantity a sensor measures. The unit is fixed per type (see
/// <see cref="SensorTypeExtensions.GetUnit"/>) so that units can never drift from the type.
/// </summary>
public enum SensorType
{
    /// <summary>Electrical power draw, measured in watts (W).</summary>
    Power,

    /// <summary>Temperature, measured in degrees Celsius (°C).</summary>
    Temperature,

    /// <summary>Fan speed, measured in revolutions per minute (RPM).</summary>
    Fan,

    /// <summary>Electrical voltage, measured in volts (V).</summary>
    Voltage,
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
        [SensorType.Temperature] = "°C",
        [SensorType.Fan] = "RPM",
        [SensorType.Voltage] = "V",
    };

    /// <summary>The unit of the quantity (e.g. <c>W</c>, <c>°C</c>, <c>RPM</c>, <c>V</c>).</summary>
    public static string GetUnit(this SensorType type) => Units[type];
}

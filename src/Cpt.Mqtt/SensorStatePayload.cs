using System.Text.Json;
using System.Text.Json.Serialization;
using Cpt.Core.Sensors;

namespace Cpt.Mqtt;

/// <summary>
/// Builds the JSON payload published for one sensor state (ticket #4). The shape is stable
/// and culture-invariant (System.Text.Json defaults + camelCase): consumers — Home
/// Assistant MQTT discovery in a later ticket — parse <c>value</c>, <c>unit</c>,
/// <c>type</c>, <c>kind</c>, <c>name</c>, <c>component</c> and <c>timestamp</c>. All
/// sensors of one sampling cycle share the cycle's timestamp.
/// <para>
/// Ticket #88: <c>kind</c> is the sensor's ORIGIN (<see cref="SensorKind"/> —
/// <c>hardware</c>/<c>calculated</c>/<c>estimated</c>, lower-cased like <c>type</c>). The
/// field name deliberately differs from <c>type</c>: <c>type</c> is taken by the physical
/// QUANTITY (<see cref="SensorType"/> — power-only since #45), and the two axes must not
/// collide (the codebase keeps the same distinction: SensorType vs SensorKind).
/// </para>
/// </summary>
public static class SensorStatePayload
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Builds the payload for <paramref name="sensor"/> sampled at <paramref name="timestamp"/>.</summary>
    /// <exception cref="ArgumentException">
    /// The sensor's component has no key (<see cref="ComponentGroup.None"/> — a collector
    /// bug; the sampling loop's per-cycle guard absorbs it).
    /// </exception>
    public static string Build(HardwareSensor sensor, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(sensor);

        return JsonSerializer.Serialize(
            new PayloadModel(
                sensor.Value,
                sensor.Unit,
                sensor.Type.ToString().ToLowerInvariant(),
                sensor.Kind.ToString().ToLowerInvariant(),
                sensor.Name,
                sensor.Component.ToKey(),
                timestamp),
            SerializerOptions);
    }

    private sealed record PayloadModel(
        [property: JsonPropertyName("value")] double Value,
        [property: JsonPropertyName("unit")] string Unit,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("component")] string Component,
        [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp);
}

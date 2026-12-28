namespace Cpt.Mqtt;

/// <summary>
/// One fully prepared sensor state publication: MQTT topic + JSON payload, built once at
/// enqueue time (see <see cref="SensorStatePayload"/>) so the publisher's drain loop only
/// has to hand complete messages to the MQTT client. Queue items while the broker is
/// unreachable; the bounded queue drops the oldest of these when full.
/// </summary>
/// <param name="Topic">The complete state topic (<c>&lt;prefix&gt;/&lt;host&gt;/&lt;sensor-key&gt;/state</c>).</param>
/// <param name="Payload">The JSON payload for the sensor reading.</param>
public sealed record SensorStateMessage(string Topic, string Payload);

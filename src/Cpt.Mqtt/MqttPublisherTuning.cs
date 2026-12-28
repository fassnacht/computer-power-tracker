using System.Net;

namespace Cpt.Mqtt;

/// <summary>
/// Tuning parameters for <see cref="MqttPublisher"/>: production defaults plus the
/// injection seams the integration tests use (short connect/backoff/shutdown timeouts,
/// small queues, pinned hostname) so the whole MQTT suite stays fast and deterministic.
/// Internal by design — the public configuration surface stays <see cref="Cpt.Core.Configuration.MqttOptions"/>.
/// </summary>
internal sealed record MqttPublisherTuning
{
    /// <summary>Production defaults. Fresh instance per call — the backoff holds mutable state.</summary>
    internal static MqttPublisherTuning Default => new();

    /// <summary>Per-attempt TCP/connect timeout (MQTT CONNACK wait).</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>MQTT keep-alive period — broker-side liveness detection for half-open connections.</summary>
    public TimeSpan KeepAlivePeriod { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Maximum idle wait in the publish loop before the connection state is re-checked.
    /// Enqueues and disconnects wake the loop immediately; this is only a safety net so a
    /// missed signal can never stall reconnection.
    /// </summary>
    public TimeSpan IdlePollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Best-effort time budget for the graceful shutdown (drain + offline + clean disconnect).</summary>
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Capacity of the offline state queue (drop-oldest when full). Counts individual sensor
    /// STATES, not cycles: the default 1000 covers roughly 10–20 s of a typical 50–100-sensor
    /// machine at 1 Hz — enough to ride out short broker outages.
    /// </summary>
    public int QueueCapacity { get; init; } = 1000;

    /// <summary>Reconnect backoff: exponential + jitter, capped (see <see cref="ReconnectBackoff"/>).</summary>
    public ReconnectBackoff Backoff { get; init; } = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), 0.2);

    /// <summary>
    /// Test seam: pins the device identity behind the topic host segment (ticket #33 —
    /// production resolves <c>mqtt.device_name</c> when set, else the real
    /// <see cref="Dns.GetHostName"/> result; either way the value is sanitized by
    /// <see cref="MqttTopicLayout.SanitizeHostSegment"/>).
    /// </summary>
    public string HostName { get; init; } = Dns.GetHostName();
}

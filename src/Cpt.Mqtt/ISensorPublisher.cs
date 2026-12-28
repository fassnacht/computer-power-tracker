using Cpt.Core.Sensors;

namespace Cpt.Mqtt;

/// <summary>
/// The publishing target of the sampling loop (ticket #4). The host worker hands each
/// cycle's merged sensor set to the registered publisher; the MQTT implementation
/// (<see cref="MqttPublisher"/>) buffers and publishes it, the disabled configuration
/// registers a no-op so stdout-only runs never contact a broker.
/// <para>
/// <see cref="Enqueue"/> is deliberately synchronous and non-blocking: the sampling loop
/// must never wait on broker I/O. Implementations buffer internally (bounded, drop-oldest)
/// and publish on their own lifecycle.
/// </para>
/// </summary>
public interface ISensorPublisher
{
    /// <summary>
    /// Whether publishing is active. <see cref="MqttPublisher"/> is only registered when
    /// MQTT is configured, so this is always <c>true</c> for it; the no-op registration
    /// for disabled configurations reports <c>false</c>.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Hands one sampling cycle's sensor readings to the publisher. Non-blocking; called
    /// from the sampling loop thread. Implementations decide buffering/dropping.
    /// </summary>
    /// <param name="sensors">
    /// The cycle's sensors, already filtered by the duplicate-key guard (see the sampling
    /// worker's <c>ForPublishing</c>) — duplicate keys never reach the publisher.
    /// </param>
    void Enqueue(IReadOnlyList<HardwareSensor> sensors);
}

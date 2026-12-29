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
    /// <remarks>
    /// Convenience overload for a batch collected WITHOUT collector failures (ticket #42:
    /// equivalent to <see cref="Enqueue(SensorBatch)"/> with empty
    /// <see cref="SensorBatch.FailedCollectorNames"/>). Callers that know about collector
    /// failures (the sampling loop does) should use the <see cref="SensorBatch"/> overload
    /// so downstream consumers can distinguish collector failure from vanished sensors.
    /// </remarks>
    void Enqueue(IReadOnlyList<HardwareSensor> sensors);

    /// <summary>
    /// Hands one sampling cycle's sensor batch — including the collection-completeness
    /// context (which collectors failed, ticket #42) — to the publisher. Non-blocking;
    /// called from the sampling loop thread. Implementations decide buffering/dropping.
    /// </summary>
    /// <param name="batch">
    /// The cycle's batch: the filtered, duplicate-key-guarded sensors plus the names of
    /// the collectors that failed this cycle. The sampling loop is the only production
    /// caller; the MQTT implementation forwards the batch to its sensor-batch observers
    /// (the Home Assistant discovery layer uses the completeness context to suppress
    /// absence-driven entity removal while a collector is failing).
    /// </param>
    void Enqueue(SensorBatch batch);
}

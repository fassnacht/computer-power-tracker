using Cpt.Core.Sensors;

namespace Cpt.Mqtt;

/// <summary>
/// No-op <see cref="ISensorPublisher"/> registered when MQTT publishing is disabled
/// (<c>mqtt.enabled: false</c> — or, direct-API only, an empty host; see
/// <see cref="ServiceCollectionExtensions.AddMqttPublishing"/>).
/// Stdout-only/fake-hardware runs then keep working with NO broker: no connection attempts,
/// no error logs, and <see cref="Enqueue"/> simply discards the readings.
/// </summary>
internal sealed class NullSensorPublisher : ISensorPublisher
{
    /// <inheritdoc />
    public bool IsEnabled => false;

    /// <inheritdoc />
    public void Enqueue(IReadOnlyList<HardwareSensor> sensors)
    {
        // Publishing disabled: readings stay stdout-only (the sampling loop keeps logging them).
    }

    /// <inheritdoc />
    public void Enqueue(SensorBatch batch)
    {
        // Publishing disabled: the batch (including its collection-completeness context)
        // stays stdout-only — there is no observer seam to inform.
    }
}

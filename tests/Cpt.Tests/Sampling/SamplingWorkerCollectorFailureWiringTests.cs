using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Mqtt;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Host wiring of the collection-completeness hand-off (ticket #42): the sampling loop
/// hands every cycle to the publisher as a <see cref="Cpt.Mqtt.SensorBatch"/> — the
/// filtered + estimated sensor set PLUS the names of the collectors that failed this
/// cycle — so the batch observers (Home Assistant discovery) can distinguish a collector
/// failure from vanished sensors. The per-cycle failure WARNING stays the user-facing
/// signal (ticket #14); the batch is the provenance for downstream consumers.
/// </summary>
public class SamplingWorkerCollectorFailureWiringTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    // Ticket #88: the publish config that restores the PRE-#88 visibility posture (every
    // collected sensor reaches the publisher): the raw UNALIASED hardware sensors are
    // OFF by default now, and these tests pin the completeness hand-off's batch CONTENT
    // — so they opt the raw sensor back in explicitly.
    private static PublishOptions PublishRaw() => new() { Hardware = true };

    [Fact]
    public async Task ExecuteAsync_FailingCollector_FailedNamesReachEveryPublisherBatch()
    {
        var failing = new StubSensorCollector("bad", _ => throw new InvalidOperationException("sensor bus exploded"));
        var healthy = new StubSensorCollector("good", CpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([failing, healthy], TimeSpan.FromMilliseconds(30), logger, publisher, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.RecordedBatches.Count >= 2,
            because: "every cycle should hand the batch to the publisher");
        await worker.StopAsync(CancellationToken.None);

        // EVERY cycle's batch carries the failed collector's name (the loop keeps ticking
        // while the collector keeps failing) — and the healthy collector's sensor still
        // makes it into the batch (the failure isolates to its own collector).
        Assert.NotEmpty(publisher.RecordedBatches);
        Assert.All(publisher.RecordedBatches, batch =>
        {
            Assert.Equal(new[] { "bad" }, batch.FailedCollectorNames);
            Assert.False(batch.IsCollectionComplete);
            Assert.Contains(batch.Sensors, s => s.Key == "cpu-0.package_power0");
        });

        // The per-cycle failure WARNING is still the user-facing signal (ticket #14 —
        // unchanged by the hand-off): the failing collector is warned about, by name.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("bad", StringComparison.Ordinal)
            && e.Message.Contains("sensor bus exploded", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_HealthyCycle_FailedCollectorNamesEmpty()
    {
        var collector = new StubSensorCollector("good", CpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), logger, publisher, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.RecordedBatches.Count >= 2,
            because: "every cycle should hand the batch to the publisher");
        await worker.StopAsync(CancellationToken.None);

        // A cycle without failures hands a COMPLETE batch (empty failed-collector names) —
        // the discovery layer's absence counting advances normally on these.
        Assert.NotEmpty(publisher.RecordedBatches);
        Assert.All(publisher.RecordedBatches, batch =>
        {
            Assert.True(batch.IsCollectionComplete);
            Assert.Empty(batch.FailedCollectorNames);
        });
        Assert.Contains(publisher.AllSensors, s => s.Key == "cpu-0.package_power0");
    }
}

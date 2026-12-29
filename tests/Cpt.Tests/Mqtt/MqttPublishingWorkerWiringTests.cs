using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Mqtt;

/// <summary>
/// Host-worker wiring (ticket #4): the sampling loop hands each cycle's sensor set to the
/// registered <see cref="Cpt.Mqtt.ISensorPublisher"/>, applying the duplicate-key guard
/// before publishing (carried over from the --list-sensors TODO). Disabled publishers are
/// never called; the legacy null-publisher seam keeps working.
/// (Ticket #88: a publish gate now narrows the set before the hand-off — the hand-off
/// contract tests opt the raw sensors in explicitly; the gate's own pins live in
/// <c>SamplingWorkerPublishDefaultsTests</c>.)
/// </summary>
public class MqttPublishingWorkerWiringTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly HardwareSensor GpuPower =
        SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 45.0, "GPU Core Power");

    // Ticket #88: the publish config that restores the PRE-#88 visibility posture (every
    // collected sensor reaches the publisher): the raw UNALIASED hardware sensors are
    // OFF by default now, and these tests pin the publisher hand-off contract, NOT the
    // publish gate — so they opt the raw sensors back in explicitly.
    private static PublishOptions PublishRaw() => new() { Hardware = true };

    [Fact]
    public async Task ExecuteAsync_EnabledPublisher_EveryCycleEnqueuesTheSensors()
    {
        var collector = new StubSensorCollector("stub", CpuPower);
        var publisher = new RecordingSensorPublisher();
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), new CapturingLogger(), publisher, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue to the publisher");
        await worker.StopAsync(CancellationToken.None);

        Assert.True(publisher.Batches.Count >= 2);
        Assert.Contains(publisher.AllSensors, s => s.Key == "cpu-0.package_power0");
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateKeys_AreNotPublished()
    {
        var first = new StubSensorCollector("first", CpuPower, GpuPower);
        var second = new StubSensorCollector("second", CpuPower); // claims cpu-0.package_power0 as well
        var publisher = new RecordingSensorPublisher();
        var worker = new SamplingWorker([first, second], TimeSpan.FromMilliseconds(30), new CapturingLogger(), publisher, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 1,
            because: "the cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        // The duplicate-key guard: ambiguous keys are skipped entirely (the cycle warning
        // stays the user-facing signal), unambiguous keys still publish.
        Assert.DoesNotContain(publisher.AllSensors, s => s.Key == "cpu-0.package_power0");
        Assert.Contains(publisher.AllSensors, s => s.Key == "gpu-0.core_power");
    }

    [Fact]
    public async Task ExecuteAsync_AllKeysDuplicate_EnqueuesEmptyBatch()
    {
        var first = new StubSensorCollector("first", CpuPower);
        var second = new StubSensorCollector("second", CpuPower); // the only key is duplicated
        var publisher = new RecordingSensorPublisher();
        var worker = new SamplingWorker([first, second], TimeSpan.FromMilliseconds(30), new CapturingLogger(), publisher);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 1,
            because: "the cycle should still hand over (an empty) batch");
        await worker.StopAsync(CancellationToken.None);

        // Race-free shape: a second cycle may legitimately land between the wait above and
        // StopAsync — every batch must be empty, not necessarily exactly one.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch => Assert.Empty(batch));
    }

    [Fact]
    public async Task ExecuteAsync_DisabledPublisher_IsNeverCalled()
    {
        var collector = new StubSensorCollector("stub", CpuPower);
        var publisher = new RecordingSensorPublisher(isEnabled: false);
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), new CapturingLogger(), publisher);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => collector.ReadCount >= 2,
            because: "cycles run regardless of the publisher");
        await worker.StopAsync(CancellationToken.None);

        Assert.Empty(publisher.Batches); // stdout-only: no broker hand-off at all
    }

    [Fact]
    public async Task ExecuteAsync_LegacyNullPublisherSeam_KeepsWorking()
    {
        // The 3-arg legacy test seam (publisher defaults to null) must keep working.
        var collector = new StubSensorCollector("stub", CpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => logger.Entries.Any(e => e.Level == LogLevel.Information),
            because: "the stdout loop keeps running without a publisher");
        await worker.StopAsync(CancellationToken.None);
    }
}

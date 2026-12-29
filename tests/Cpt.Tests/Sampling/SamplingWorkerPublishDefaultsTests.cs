using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Mqtt;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Host wiring of the publish defaults (ticket #88): the sampling loop narrows the
/// cycle's sensor set — post filter pipeline + overall injection — through
/// <see cref="PublishSelector"/> before the downstream output (stdout table, debug
/// lines, publisher hand-off → state topics + HA discovery). The pins: the DEFAULT
/// publish set ({aliased hardware} ∪ {calculated}) at the loop level, the raw
/// opt-in (<c>publish.hardware: true</c>), the no-double-publish contract (the
/// hardware toggle governs RAW only — <c>aliases: false</c> suppresses the aliased
/// ones even with hardware on), the calculated toggle, and the gate's DOWNSTREAM
/// posture (the formula still resolves on pre-gate sets — an aliased sensor that
/// does not publish still feeds its part). The gate's pure logic is pinned in
/// <c>PublishSelectorTests</c>; the taxonomy's exposure across the log surfaces is
/// pinned in <c>SensorTableFormatterTests</c> / <c>SensorStatePayloadTests</c> /
/// <c>HaDiscoveryConfigBuilderTests</c> and (host-level) below.
/// </summary>
public class SamplingWorkerPublishDefaultsTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly HardwareSensor GpuPower =
        SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 45.0, "GPU Core Power");

    private static readonly HardwareSensor StoragePower =
        SamplingTestDoubles.Sensor("storage-0.nvme0_power", ComponentGroup.Storage, SensorType.Power, 4.2, "NVMe 0 Power");

    private static readonly string OverallKey = SamplingWorker.OverallSensorKey; // calculated.system.overall

    // Both parts mapped 1:1 to the cycle's sensors (the happy-path alias config — the
    // two aliased sensors are the default publish set's hardware half).
    private static Dictionary<string, string> BothPartsMapped() => new(StringComparer.Ordinal)
    {
        ["cpu-0.package_power0"] = "cpu_power",
        ["gpu-0.core_power"] = "gpu_power",
    };

    private static StubSensorCollector Collector() => new StubSensorCollector("stub", CpuPower, GpuPower, StoragePower);

    private static SamplingWorker Worker(
        StubSensorCollector collector,
        RecordingSensorPublisher publisher,
        CapturingLogger logger,
        PublishOptions? publishOptions = null) => new(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: new EstimationOptions(),
            aliases: BothPartsMapped(), publishOptions: publishOptions);

    [Fact]
    public async Task ExecuteAsync_DefaultPublishSet_AliasedHardwareAndOverallPublish_RawSuppressed()
    {
        // THE #88 contract at the loop level (breaking, no migration): with the
        // built-in publish defaults, the cycle publishes {aliased hardware} ∪
        // {calculated} — the two aliased sensors + the formula's overall — and the
        // RAW unaliased sensor (storage) is suppressed. Each key exactly once (the
        // gate is a filter, never a union — no double-publish).
        var collector = Collector();
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = Worker(collector, publisher, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "cpu-0.package_power0");   // aliased hardware
            Assert.Contains(batch, s => s.Key == "gpu-0.core_power");       // aliased hardware
            Assert.Contains(batch, s => s.Key == OverallKey);               // calculated
            Assert.DoesNotContain(batch, s => s.Key == "storage-0.nvme0_power"); // raw, unaliased → off
            Assert.Equal(batch.Count, batch.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count()); // no double-publish
        });

        // ...and the stdout table carries exactly the same set (the gate is shared by
        // every downstream surface — one decision, not three).
        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Contains("cpu-0.package_power0", information.Message, StringComparison.Ordinal);
        Assert.Contains("calculated.system.overall", information.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("storage-0.nvme0_power", information.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_HardwareOptIn_PublishesTheRawUnaliasedSensors()
    {
        // "can be turned on later": publish.hardware: true re-admits the raw sensors
        // (storage) — the aliased ones keep publishing via `aliases` (exactly once —
        // no double-publish), the overall via `calculated`.
        var collector = Collector();
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = Worker(collector, publisher, logger, new PublishOptions { Hardware = true });

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "storage-0.nvme0_power"); // raw → on
            Assert.Contains(batch, s => s.Key == OverallKey);
            Assert.Equal(4, batch.Count); // cpu + gpu + storage + overall — each exactly once
        });
    }

    [Fact]
    public async Task ExecuteAsync_AliasesOff_SuppressesTheAliasedSensors_EvenWithHardwareOn()
    {
        // The no-double-publish contract from the other side: an aliased sensor is
        // decided by `publish.aliases` ALONE — `hardware: true` must NOT re-admit it
        // (that would double-publish a sensor the alias map claims). The raw sensor
        // (hardware on) and the overall (calculated) publish. AND the gate is purely
        // DOWNSTREAM: the formula still resolves on the PRE-gate set — the aliased
        // sensors keep feeding their parts even though they do not publish.
        var collector = Collector();
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = Worker(collector, publisher, logger, new PublishOptions { Hardware = true, Aliases = false });

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.DoesNotContain(batch, s => s.Key == "cpu-0.package_power0"); // aliased, aliases off
            Assert.DoesNotContain(batch, s => s.Key == "gpu-0.core_power");     // aliased, aliases off
            Assert.Contains(batch, s => s.Key == "storage-0.nvme0_power");      // raw, hardware on
            var overall = Assert.Single(batch, s => s.Key == OverallKey);       // calculated — still resolves (pre-gate feed)
            Assert.Equal(107.5 / 0.9 + 14, overall.Value);
        });
    }

    [Fact]
    public async Task ExecuteAsync_CalculatedOff_SuppressesTheOverall()
    {
        // publish.calculated: false — the formula's overall is suppressed (the
        // aliased sensors publish; the raw sensor stays off — the default posture).
        var collector = Collector();
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = Worker(collector, publisher, logger, new PublishOptions { Calculated = false });

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.DoesNotContain(batch, s => s.Key == OverallKey);
            Assert.Contains(batch, s => s.Key == "cpu-0.package_power0");
            Assert.Contains(batch, s => s.Key == "gpu-0.core_power");
            Assert.DoesNotContain(batch, s => s.Key == "storage-0.nvme0_power");
        });
    }

    [Fact]
    public async Task ExecuteAsync_PublishedSensors_CarryTheirKindAcrossTheLogSurfaces()
    {
        // Ticket #88 (taxonomy exposure, host level): every published sensor's debug
        // line names its ORIGIN — the aliased hardware sensors as "hardware", the
        // calculated overall as "calculated" (the estimated kind never reaches the
        // cycle's set — it feeds the formula only).
        var collector = Collector();
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = Worker(collector, publisher, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => logger.Entries.Any(e => e.Level == LogLevel.Debug && e.Message.Contains(OverallKey, StringComparison.Ordinal)),
            because: "the overall's debug line should be logged");
        await worker.StopAsync(CancellationToken.None);

        // The exact line shape "(<component>, <kind>)" — unambiguous (the overall's
        // KEY contains "calculated" too; the parenthesized pair does not).
        var hardwareDebug = logger.Entries.First(
            e => e.Level == LogLevel.Debug && e.Message.Contains("cpu-0.package_power0", StringComparison.Ordinal));
        Assert.Contains("(cpu, hardware)", hardwareDebug.Message, StringComparison.Ordinal);

        var overallDebug = logger.Entries.First(
            e => e.Level == LogLevel.Debug && e.Message.Contains(OverallKey, StringComparison.Ordinal));
        Assert.Contains("(motherboard, calculated)", overallDebug.Message, StringComparison.Ordinal);

        // The cycle table carries the KIND column (the cell values are pinned in
        // SensorTableFormatterTests — the exact column arithmetic lives there).
        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Contains("KIND", information.Message, StringComparison.Ordinal);
    }
}

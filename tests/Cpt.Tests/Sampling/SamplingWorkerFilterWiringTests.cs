using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Mqtt;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Host wiring of the sensor filter pipeline (ticket #6): the sampling loop runs
/// <c>FilterService</c> between collection and everything downstream — the stdout table,
/// the per-sensor debug lines AND the publisher hand-off all see the FILTERED set — and
/// logs the pipeline's diagnostics once per condition key per run.
/// (Ticket #88: a publish gate now narrows the filtered set further before the downstream
/// output — these tests pin the FILTER contract, so they opt the raw sensors in
/// explicitly via <see cref="PublishRaw"/>; the gate's own pins live in
/// <c>SamplingWorkerPublishDefaultsTests</c>.)
/// </summary>
public class SamplingWorkerFilterWiringTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly HardwareSensor StoragePower =
        SamplingTestDoubles.Sensor("storage-0.nvme0_power", ComponentGroup.Storage, SensorType.Power, 4.2, "NVMe 0 Power");

    private static readonly HardwareSensor GpuPower =
        SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 45.0, "GPU Core Power");

    private static readonly HardwareSensor MbCpuPower =
        SamplingTestDoubles.Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 40.0, "CPU Power");

    private static CollectorOptions WithToggles(params (string Group, bool Enabled)[] toggles)
    {
        var options = new CollectorOptions();
        foreach (var (group, enabled) in toggles)
        {
            options.Components[group].Enabled = enabled;
        }

        return options;
    }

    // Ticket #88: the publish config that restores the PRE-#88 visibility posture (every
    // collected sensor reaches the table/publisher): the raw UNALIASED hardware sensors
    // are OFF by default now, and these tests pin the FILTER pipeline's wiring, not the
    // publish gate — so they opt the raw sensors back in explicitly.
    private static PublishOptions PublishRaw() => new() { Hardware = true };

    [Fact]
    public async Task ExecuteAsync_DisabledGroup_FiltersTheTableAndThePublisher()
    {
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher, WithToggles(("gpu", false)),
            publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue the filtered set");
        await worker.StopAsync(CancellationToken.None);

        // The publisher sees the FILTERED set — the disabled group never reaches it.
        Assert.DoesNotContain(publisher.AllSensors, s => s.Key == "gpu-0.core_power");
        Assert.Contains(publisher.AllSensors, s => s.Key == "cpu-0.package_power0");

        // ...and so does the stdout table (the first cycle's table — the loop keeps
        // ticking, so later cycles add further entries).
        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.DoesNotContain("gpu-0.core_power", information.Message, StringComparison.Ordinal);
        Assert.Contains("cpu-0.package_power0", information.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_Overrides_FlowIntoTheTableAndThePublisher()
    {
        // name + topic_key + multiplier all resolve in the pipeline; the publisher and
        // the table see the RESOLVED sensor (the state topic derives from the key).
        var collector = new StubSensorCollector("stub", CpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var options = new CollectorOptions();
        options.SensorFilters.Overrides["cpu-0.package_power0"] = new SensorOverrideOptions
        {
            Name = "Package Power (calibrated)",
            TopicKey = "cpu_power",
            Multiplier = 2.0,
        };
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), logger, publisher, options, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 1,
            because: "the cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        // Every cycle's batch carries the RESOLVED sensor (the loop keeps ticking).
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.AllSensors, s =>
        {
            Assert.Equal("cpu_power", s.Key);
            Assert.Equal("Package Power (calibrated)", s.Name);
            Assert.Equal(125.0, s.Value);
        });

        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Contains("cpu_power", information.Message, StringComparison.Ordinal); // resolved key in the table
        var debug = logger.Entries.First(
            e => e.Level == LogLevel.Debug && e.Message.Contains("cpu_power", StringComparison.Ordinal));
        Assert.Contains("Package Power (calibrated)", debug.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_UnknownOverrideKey_WarnsExactlyOncePerRun()
    {
        // The once-per-condition-key logging policy: the condition recurs every cycle
        // (the override key keeps matching nothing) but reaches the log ONCE.
        var collector = new StubSensorCollector("stub", CpuPower);
        var logger = new CapturingLogger();
        var options = new CollectorOptions();
        options.SensorFilters.Overrides["cpu-9.tmp0"] = new SensorOverrideOptions { Enabled = false };
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), logger, collectorOptions: options);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        Assert.True(collector.ReadCount >= 3, $"expected at least 3 cycles, got {collector.ReadCount}");
        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("cpu-9.tmp0", StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnings); // once per RUN, not once per cycle
    }

    [Fact]
    public async Task ExecuteAsync_DedupSuppression_IsDebugLoggedOncePerRun()
    {
        // Default dedup (rule D1): the motherboard "CPU Power" channel is suppressed
        // because CPU package power is present — a Debug diagnostic, logged once.
        var collector = new StubSensorCollector("stub", CpuPower, MbCpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), logger, collectorOptions: new CollectorOptions(), publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        // Debug, not Warning — and exactly once across all cycles.
        var suppressions = logger.Entries
            .Where(e => e.Message.Contains("Suppressed 'motherboard-0.power1'", StringComparison.Ordinal))
            .ToList();
        Assert.Single(suppressions);
        Assert.Equal(LogLevel.Debug, suppressions[0].Level);

        // The tabled/published set is the DEDUPED set.
        Assert.DoesNotContain(
            logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("motherboard-0.power1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_EverythingFilteredOut_LogsTheFilteredOutCount()
    {
        // Review N2 (ticket #6): "the collectors reported something but the filter
        // dropped everything" must read differently from "the collectors reported
        // nothing" — the count explains WHY nothing was published. (The
        // collectors-reported-nothing branch is pinned by
        // SamplingWorkerTests.ExecuteAsync_NoSensorsReported_LogsCycleWithoutTable.)
        var collector = new StubSensorCollector("stub", CpuPower, StoragePower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var options = new CollectorOptions();
        options.SensorFilters.Exclude.Add("*"); // drop everything
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), logger, publisher, options);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 2, because: "cycles keep running");
        await worker.StopAsync(CancellationToken.None);

        // Every batch is empty (a cycle may legitimately land between wait and stop).
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch => Assert.Empty(batch));
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Information
                && e.Message.Contains("no sensors after filtering (2 filtered out)", StringComparison.Ordinal));
        Assert.DoesNotContain(
            logger.Entries,
            e => e.Message.Contains("no sensors reported", StringComparison.Ordinal)); // the OTHER branch's wording
    }

    [Fact]
    public async Task ExecuteAsync_DefaultPublish_SuppressesTheRawUnaliasedSensors()
    {
        // Ticket #88 (breaking, no migration): the default config no longer publishes
        // every collected sensor — the DEFAULT publish set is {aliased hardware} ∪
        // {calculated}, and with NO aliases configured nothing is aliased, so every raw
        // sensor is suppressed. The filter pipeline still passed them all through (the
        // cycle log names the survived count — the #6 review N2 discipline, extended to
        // the publish set). The opt-in pin (publish.hardware: true) lives in
        // SamplingWorkerPublishDefaultsTests; the filter pass-through itself is pinned by
        // the tests above (they opt the raw sensors in explicitly).
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower, StoragePower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(30), logger, publisher);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => collector.ReadCount >= 2,
            because: "cycles keep running");
        await worker.StopAsync(CancellationToken.None);

        // Every batch is empty: no aliases → nothing is in the default publish set.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch => Assert.Empty(batch));

        // The emptiness is explained, not silent.
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Information
                && e.Message.Contains("nothing to publish (3 sensor(s) survived filtering", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublicConstructor_UsesTheCollectorConfigFromOptions()
    {
        // The DI constructor reads collector.components / collector.sensor_filters from
        // the same IOptions snapshot as the interval — the filtered set proves it.
        // (Ticket #88: the publish section comes from the SAME snapshot — raw sensors
        // opted in here so the filtered set is observable.)
        var options = Options.Create(new AppOptions
        {
            Collector = WithToggles(("gpu", false)),
            Publish = new PublishOptions { Hardware = true },
        });
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], options, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 1, because: "the first cycle should run immediately");
        await worker.StopAsync(CancellationToken.None);

        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.DoesNotContain("gpu-0.core_power", information.Message, StringComparison.Ordinal);
        Assert.Contains("cpu-0.package_power0", information.Message, StringComparison.Ordinal);
    }
}
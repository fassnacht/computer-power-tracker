using Cpt.Core.Configuration;
using Cpt.Core.Estimation;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Mqtt;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Host wiring of the power estimation (ticket #7): the sampling loop runs
/// <see cref="PowerEstimator"/> between the filter pipeline and everything downstream —
/// the estimation sensor joins the cycle's set as a REGULAR sensor (the stdout table,
/// the per-sensor debug lines and the publisher hand-off all see it), the estimator's
/// diagnostics are logged once per condition key per run, and the estimation config
/// flows from the same <see cref="AppOptions"/> snapshot as everything else.
/// <para>
/// The internal worker seam defaults the estimation to DISABLED (the pre-ticket-#7 loop
/// behavior is what the existing wiring tests pin — see the seam constructor's remarks);
/// these tests pass <see cref="EstimationOptions"/> explicitly.
/// </para>
/// </summary>
public class SamplingWorkerEstimationWiringTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly HardwareSensor GpuPower =
        SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 45.0, "GPU Core Power");

    // Default estimation config: efficiency 0.9, fixed watts ram 5 + storage 3 +
    // fans 4 + usb_peripherals 2 = 14 W.
    private static EstimationOptions DefaultEstimation() => new();

    [Fact]
    public async Task ExecuteAsync_InjectsTheEstimationSensor_Everywhere()
    {
        // (62.5 + 45) / 0.9 + 14 — the estimate reaches the publisher AND the stdout
        // table AND the per-sensor debug line, as a regular Power sensor (unit W).
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        // Every cycle's batch carries the measured sensors AND the estimate.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "cpu-0.package_power0");
            Assert.Contains(batch, s => s.Key == "gpu-0.core_power");
            var estimate = Assert.Single(batch, s => s.Key == PowerEstimator.EstimatedTotalPowerKey);
            Assert.Equal(107.5 / 0.9 + 14, estimate.Value); // exact double expression
            Assert.Equal(SensorType.Power, estimate.Type);
            Assert.Equal("W", estimate.Unit); // Type-derived: the HA device-class contract
            Assert.Equal("Estimated Total Power", estimate.Name);
        });

        // ...and so does the stdout table (the first cycle's table — the loop keeps
        // ticking, so later cycles add further entries).
        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Contains(PowerEstimator.EstimatedTotalPowerKey, information.Message, StringComparison.Ordinal);

        // The per-sensor debug line carries the estimate at display precision (2
        // decimals, SensorTableFormatter.FormatValue): 107.5/0.9 + 14 = 133.444...
        var debug = logger.Entries.First(e =>
            e.Level == LogLevel.Debug && e.Message.Contains(PowerEstimator.EstimatedTotalPowerKey, StringComparison.Ordinal));
        Assert.Contains("133.44", debug.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_NoPowerSensors_PublishesFixedWattsOnly_AndWarnsOncePerRun()
    {
        // Ticket #7: no power sensors survive the filter — the cycle's only sensor is
        // dropped by the exclude-glob stage (post-#45 there is no type filter; every
        // sensor is Power) → the estimate is the fixed watts alone (14 W) + a Warning
        // diagnostic — once per RUN, not once per cycle.
        var collector = new StubSensorCollector("stub", GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var options = new CollectorOptions();
        options.SensorFilters.Exclude.Add("gpu-0.core_power"); // the sole sensor is filtered out
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            options, DefaultEstimation());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        // Every cycle publishes the fixed-watts-only estimate — the only sensor.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            var estimate = Assert.Single(batch);
            Assert.Equal(PowerEstimator.EstimatedTotalPowerKey, estimate.Key);
            Assert.Equal(14.0, estimate.Value);
        });

        // The zero-power warning: once per RUN, not once per cycle.
        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("No power sensors", StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnings);

        // The review-N2 message still explains the FILTERED set, and the cycle table
        // carries the estimate alone (the two messages describe different sets).
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Information
                && e.Message.Contains("no sensors after filtering (1 filtered out)", StringComparison.Ordinal));
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Information && e.Message.Contains("1 sensor(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_EstimationDisabled_NoEstimationSensorAndSilent()
    {
        // estimation.enabled: false — no estimate anywhere, and NOT EVEN the
        // zero-power warning (a disabled estimate is a decision, not a condition).
        // The collector reports nothing: with estimation ENABLED this is exactly the
        // zero-power posture (fixed watts only + warning); disabled = silent.
        var collector = new StubSensorCollector("stub");
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: new EstimationOptions { Enabled = false });

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 2, because: "cycles keep running");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch => Assert.Empty(batch));
        Assert.DoesNotContain(
            logger.Entries,
            e => e.Message.Contains(PowerEstimator.EstimatedTotalPowerKey, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateKeys_NotDoubleCountedInTheEstimate()
    {
        // Two collectors claim one key (the registration bug the duplicate-key guard
        // warns about): the publisher drops BOTH copies — and the estimate must not
        // double-count them either (the estimation input is the PUBLISHABLE set):
        // zero power sensors → fixed watts only + the zero-power warning.
        var first = new StubSensorCollector("first", CpuPower);
        var second = new StubSensorCollector("second", CpuPower); // same key claimed twice
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [first, second], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => first.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        Assert.DoesNotContain(publisher.AllSensors, s => s.Key == "cpu-0.package_power0"); // guard drops both
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            var estimate = Assert.Single(batch, s => s.Key == PowerEstimator.EstimatedTotalPowerKey);
            Assert.Equal(14.0, estimate.Value); // neither copy counted
        });
        Assert.Contains(
            logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains("No power sensors", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_TopicKeyCollisionWithTheEstimation_SkipsEstimationAndWarnsOnce()
    {
        // A user topic_key override resolving to the estimation key wins (the
        // established "explicit user intent beats a default rule" posture): the
        // estimate is NOT injected (no duplicate topic/entity) + a Warning diagnostic,
        // once per run.
        var collector = new StubSensorCollector("stub", CpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var options = new CollectorOptions();
        options.SensorFilters.Overrides["cpu-0.package_power0"] = new SensorOverrideOptions
        {
            TopicKey = PowerEstimator.EstimatedTotalPowerKey,
        };
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher, options, DefaultEstimation());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        // The override sensor is published under the estimation key — but the ESTIMATE
        // (its own name) is not: exactly one sensor per batch, no duplicate topic.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.DoesNotContain(batch, s => s.Name == "Estimated Total Power");
            Assert.Contains(batch, s => s.Key == PowerEstimator.EstimatedTotalPowerKey);
        });

        // The collision warning: once per RUN.
        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("estimation key", StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnings);

        // The table carries the override sensor under the estimation key — ONE row.
        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Equal(1, CountOccurrences(information.Message, PowerEstimator.EstimatedTotalPowerKey));
    }

    [Fact]
    public async Task PublicConstructor_UsesTheEstimationConfigFromOptions()
    {
        // The DI constructor reads the estimation section from the SAME IOptions
        // snapshot as the interval and the filter config: a custom efficiency (0.5) and
        // a custom fixed map ({ram: 10}) flow into the published estimate —
        // 62.5 / 0.5 + 10 = 135.
        var estimation = new EstimationOptions
        {
            VrmEfficiency = 0.5,
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal) { ["ram"] = 10 },
        };
        var options = Options.Create(new AppOptions { Estimation = estimation });
        var collector = new StubSensorCollector("stub", CpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], options, logger, publisher);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => publisher.Batches.Count >= 1, because: "the first cycle should run immediately");
        await worker.StopAsync(CancellationToken.None);

        var estimate = Assert.Single(publisher.Batches[0], s => s.Key == PowerEstimator.EstimatedTotalPowerKey);
        Assert.Equal(62.5 / 0.5 + 10, estimate.Value);
    }

    [Fact]
    public async Task SeamConstructor_WithoutEstimationOptions_DoesNotEstimate()
    {
        // Pins the documented seam default: no estimationOptions → the estimation is
        // DISABLED (the pre-ticket-#7 loop behavior the existing wiring tests pin).
        var collector = new StubSensorCollector("stub", CpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions()); // no estimationOptions

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => publisher.Batches.Count >= 1, because: "the cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        Assert.DoesNotContain(publisher.AllSensors, s => s.Key == PowerEstimator.EstimatedTotalPowerKey);
        Assert.DoesNotContain(
            logger.Entries,
            e => e.Message.Contains(PowerEstimator.EstimatedTotalPowerKey, StringComparison.Ordinal));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}
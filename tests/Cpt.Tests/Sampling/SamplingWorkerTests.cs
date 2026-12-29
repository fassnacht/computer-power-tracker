using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cpt.Tests.Sampling;

/// <summary>
/// The sampling loop worker (ticket #14): immediate first cycle, interval pacing, graceful
/// stop, collector-failure and duplicate-key warnings, and the Information/Debug output
/// split. Tests use the internal period seam with sub-second periods so the whole suite
/// stays fast (config validation keeps production intervals ≥ 1 s).
/// </summary>
public class SamplingWorkerTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    // Ticket #88: the publish config that restores the PRE-#88 visibility posture (every
    // collected sensor reaches the table/debug lines): the raw UNALIASED hardware sensors
    // are OFF by default now, and these tests pin sampling-loop behavior (pacing, warnings,
    // output split), NOT the publish gate — so they opt the raw sensors back in explicitly.
    private static PublishOptions PublishRaw() => new() { Hardware = true };

    [Fact]
    public async Task ExecuteAsync_SamplesImmediately_BeforeTheFirstIntervalElapsed()
    {
        // Period far longer than the test: the first cycle must still run right away.
        var collector = new StubSensorCollector("stub", CpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromSeconds(30), logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 1, because: "first cycle should run immediately");
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, collector.ReadCount); // no second cycle within the long period
        var information = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains("Cycle 1", information.Message, StringComparison.Ordinal);
        Assert.Contains("cpu-0.package_power0", information.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RepeatsOnTheConfiguredPeriod()
    {
        var collector = new StubSensorCollector("stub", CpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromMilliseconds(50), logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "the loop should tick every period");
        await worker.StopAsync(CancellationToken.None);

        Assert.True(collector.ReadCount >= 3, $"expected at least 3 cycles, got {collector.ReadCount}");
    }

    [Fact]
    public async Task ExecuteAsync_NoCollectors_WarnsOnce_AndIdlesGracefully()
    {
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([], TimeSpan.FromMilliseconds(50), logger);

        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(250); // long enough for a spamming loop to reveal itself
        await worker.StopAsync(CancellationToken.None);

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains("fake_hardware", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_FailingCollector_ContinuesWithOthers_AndWarns()
    {
        var failing = new StubSensorCollector("bad", _ => throw new InvalidOperationException("sensor bus exploded"));
        var healthy = new StubSensorCollector("good", CpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([failing, healthy], TimeSpan.FromMilliseconds(50), logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains("bad", StringComparison.Ordinal)),
            because: "the failing collector should be warned about");
        await SamplingTestDoubles.WaitUntilAsync(() => healthy.ReadCount >= 2, because: "the loop must continue after a failure");
        await worker.StopAsync(CancellationToken.None);

        // Ticket #19 dedups/backs off repeat warnings (pinned in
        // SamplingWorkerWarningDedupTests) — this test only pins that the first warning's
        // content is emitted.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("bad", StringComparison.Ordinal)
            && e.Message.Contains("sensor bus exploded", StringComparison.Ordinal));
        // The healthy collector's sensor still made it into the cycle output.
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("cpu-0.package_power0", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateKeys_Warns_AndKeepsBothSensors()
    {
        var first = new StubSensorCollector("first", CpuPower);
        var second = new StubSensorCollector("second", CpuPower); // same key space claimed twice
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([first, second], TimeSpan.FromMilliseconds(50), logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => logger.Entries.Any(e => e.Level == LogLevel.Warning),
            because: "duplicate keys should be warned about");
        await worker.StopAsync(CancellationToken.None);

        // Ticket #19 dedups/backs off repeat warnings (pinned in
        // SamplingWorkerWarningDedupTests) — this test only pins that the first warning's
        // content is emitted.
        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("cpu-0.package_power0", StringComparison.Ordinal));

        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Contains("2 sensor(s)", information.Message, StringComparison.Ordinal);
        // Both duplicate rows stay in the table (warn, do not drop).
        Assert.Equal(2, CountOccurrences(information.Message, "cpu-0.package_power0"));
    }

    [Fact]
    public async Task ExecuteAsync_LogsPerSensorDetailAtDebugLevel()
    {
        var collector = new StubSensorCollector("stub", CpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromSeconds(30), logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => logger.Entries.Any(e => e.Level == LogLevel.Debug),
            because: "per-sensor detail should be logged at debug level");
        await worker.StopAsync(CancellationToken.None);

        var debug = Assert.Single(logger.Entries, e => e.Level == LogLevel.Debug);
        Assert.Contains("cpu-0.package_power0", debug.Message, StringComparison.Ordinal);
        Assert.Contains("62.5", debug.Message, StringComparison.Ordinal); // 2-decimal invariant formatting
        Assert.Contains("W", debug.Message, StringComparison.Ordinal);
        Assert.Contains("CPU Package Power", debug.Message, StringComparison.Ordinal);
        Assert.Contains("hardware", debug.Message, StringComparison.Ordinal); // ticket #88: the kind rides the debug line too
    }

    [Fact]
    public async Task ExecuteAsync_NegativeZeroEdgeValue_RendersIdenticallyInTableAndDebug()
    {
        // Review N2: the debug lines share SensorTableFormatter.FormatValue with the table,
        // so the negative-zero edge (-0.004) renders as "0" in BOTH output paths.
        // Ticket #45: the fixture is a power sensor now (every sensor is power — the
        // pre-cut types-list workaround for the power-only default is gone).
        var collector = new StubSensorCollector("stub",
            SamplingTestDoubles.Sensor("cpu-0.power1", ComponentGroup.Cpu, SensorType.Power, -0.004, "Near-zero Power"));
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromSeconds(30), logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => logger.Entries.Any(e => e.Level == LogLevel.Debug),
            because: "per-sensor debug detail expected");
        await worker.StopAsync(CancellationToken.None);

        var debug = Assert.Single(logger.Entries, e => e.Level == LogLevel.Debug);
        Assert.Contains("= 0 W", debug.Message, StringComparison.Ordinal); // not "-0"
        var information = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains(" 0 ", information.Message, StringComparison.Ordinal); // table cell renders 0
    }

    [Fact]
    public async Task ExecuteAsync_CycleFailureThatIsNotCancellation_IsLogged_AndLoopContinues()
    {
        // Review M2: ComponentGroup.None is a valid enum value but has no key mapping, so
        // table formatting throws KeyNotFoundException inside the cycle. Without the
        // per-cycle guard, BackgroundServiceExceptionBehavior.StopHost would stop the host
        // and exit non-zero — one bad cycle must not kill the daemon.
        var broken = new StubSensorCollector("broken",
            SamplingTestDoubles.Sensor("x-0.y", ComponentGroup.None, SensorType.Power, 1.0, "Broken Sensor"));
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([broken], TimeSpan.FromMilliseconds(50), logger, publishOptions: PublishRaw());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => broken.ReadCount >= 2,
            because: "the loop must survive a failed cycle and keep sampling");
        await worker.StopAsync(CancellationToken.None);

        Assert.Contains(logger.Entries, e =>
            e.Level == LogLevel.Error &&
            e.Message.Contains("Sampling cycle 1 failed", StringComparison.Ordinal));
        // The broken cycle produced no output (formatting threw before the table event).
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Information);
    }

    [Fact]
    public async Task ExecuteAsync_NoSensorsReported_LogsCycleWithoutTable()
    {
        var collector = new StubSensorCollector("empty", []);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], TimeSpan.FromSeconds(30), logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => logger.Entries.Any(e => e.Level == LogLevel.Information),
            because: "an empty cycle should still be logged");
        await worker.StopAsync(CancellationToken.None);

        var information = Assert.Single(logger.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains("no sensors reported", information.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_StopWhileReading_ExitsPromptlyWithoutCrash()
    {
        // Shutdown must be observed promptly even mid-read: the collector aborts via the
        // token and the loop exits without surfacing an exception.
        var slow = new StubSensorCollector("slow", async ct =>
        {
            await Task.Delay(5000, ct); // far longer than the test; cancellation ends it
            return [];
        });
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([slow], TimeSpan.FromSeconds(30), logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => slow.ReadCount >= 1, because: "the first read should be in flight");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await worker.StopAsync(CancellationToken.None); // cancels the in-flight read
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 2000, $"shutdown took {stopwatch.ElapsedMilliseconds} ms — stopping token not observed promptly");
    }

    [Fact]
    public async Task PublicConstructor_SamplesWithTheConfiguredIntervalSeconds()
    {
        // DI wiring: interval comes from collector.interval_seconds (here the minimum 1 s);
        // the immediate first cycle proves the options were consumed.
        var options = Options.Create(new AppOptions { Collector = new CollectorOptions { IntervalSeconds = 1 } });
        var collector = new StubSensorCollector("stub", CpuPower);
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], options, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 1, because: "the first cycle should run immediately");
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(1, collector.ReadCount);
    }

    [Fact]
    public void Constructor_NonPositivePeriod_Throws()
    {
        var logger = new CapturingLogger();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SamplingWorker([new StubSensorCollector("stub", CpuPower)], TimeSpan.Zero, logger));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new SamplingWorker([new StubSensorCollector("stub", CpuPower)], TimeSpan.FromSeconds(-1), logger));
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

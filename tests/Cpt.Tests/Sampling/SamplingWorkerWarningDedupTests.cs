using Cpt.Core.Sensors;
using Cpt.Host;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Ticket #19: the sampling loop's merge warnings (failed collectors, duplicate sensor keys)
/// no longer spam the log every cycle. Pinned behavior, per the issue's acceptance criteria:
/// <list type="bullet">
/// <item><description>Repeated identical warnings are deduplicated/backed off: the first
/// occurrence logs immediately, repeats are suppressed and re-reported after
/// <c>FirstRepeatGapCycles</c> (10) cycles with a "(repeated N times)" count — the gap then
/// doubles (exponential backoff, capped).</description></item>
/// <item><description>A problem that changes (different failure message, different
/// duplicate-key set) or clears (collector recovers, keys stop colliding) re-surfaces with a
/// fresh warning — the stale condition's repeat state is reset, no count carried over.</description></item>
/// </list>
/// The backoff counts CYCLES (not wall-clock), so the schedule is deterministic without a
/// time seam: with the existing 50 ms test period the first re-report (cycle 11) lands ≈ 0.6 s
/// in — comfortably inside <see cref="SamplingTestDoubles.WaitUntilAsync"/>'s timeout.
/// </summary>
public class SamplingWorkerWarningDedupTests
{
    private static readonly HardwareSensor CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly TimeSpan Period = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task ExecuteAsync_FailingCollector_RepeatWarningBacksOffWithCount()
    {
        // Permanently failing collector: one plain warning (cycle 1), repeats suppressed
        // until the 10-cycle backoff elapses (cycle 11) — re-reported with the count. The
        // next report would land at cycle 31 (gap doubled to 20), so waiting for cycle 25
        // sees exactly one plain + one counted warning.
        var failing = new StubSensorCollector("bad", _ => throw new InvalidOperationException("sensor bus exploded"));
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([failing], Period, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => failing.ReadCount >= 25,
            because: "enough cycles must run for the first backoff re-report (cycle 11)");
        await worker.StopAsync(CancellationToken.None);

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("sensor bus exploded", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, warnings.Count);
        Assert.DoesNotContain("(repeated", warnings[0].Message, StringComparison.Ordinal);
        Assert.Contains("bad", warnings[0].Message, StringComparison.Ordinal);
        Assert.Contains("(repeated 10 times)", warnings[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateKeys_RepeatWarningBacksOffWithCount()
    {
        // The duplicate-key condition is present every cycle (both stubs claim the key):
        // plain warning at cycle 1, backoff re-report with the count at cycle 11 — same
        // schedule as the failure path, independent gate.
        var first = new StubSensorCollector("first", CpuPower);
        var second = new StubSensorCollector("second", CpuPower); // same key space claimed twice
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([first, second], Period, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => first.ReadCount >= 25,
            because: "enough cycles must run for the first backoff re-report (cycle 11)");
        await worker.StopAsync(CancellationToken.None);

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("Duplicate sensor keys", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, warnings.Count);
        Assert.DoesNotContain("(repeated", warnings[0].Message, StringComparison.Ordinal);
        Assert.Contains("cpu-0.package_power0", warnings[0].Message, StringComparison.Ordinal);
        Assert.Contains("(repeated 10 times)", warnings[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_FailingCollector_RecoveredThenFailingAgain_ResurfacesFresh()
    {
        // Flaky collector: fails cycles 1-3 ("transient"), succeeds cycle 4 (the condition
        // clears — the gate forgets it), fails again from cycle 5 (a NEW condition: a plain
        // warning, NOT a counted re-report carrying the first episode's repeats).
        var reads = 0;
        var flaky = new StubSensorCollector("bad", _ =>
        {
            var read = Interlocked.Increment(ref reads);
            return Task.FromResult<IReadOnlyList<HardwareSensor>>(
                read == 4 ? [CpuPower] : throw new InvalidOperationException("transient"));
        });
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([flaky], Period, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => flaky.ReadCount >= 7,
            because: "cycles 5-7 must run: the fresh episode's first warning plus its first suppressed repeat");
        await worker.StopAsync(CancellationToken.None);

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("transient", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, warnings.Count); // cycle 1 (episode 1) + cycle 5 (episode 2)
        Assert.All(warnings, w => Assert.DoesNotContain("(repeated", w.Message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_FailingCollector_ChangedMessage_ResurfacesAsNewCondition()
    {
        // The failure message changes: "bus timeout" (cycles 1-2), then "permission denied"
        // (cycle 3+). The changed condition is a different key — it warns immediately
        // (plain), and the old condition is forgotten (never re-reported with a count).
        var reads = 0;
        var changing = new StubSensorCollector("bad", _ =>
        {
            var read = Interlocked.Increment(ref reads);
            if (read <= 2)
            {
                throw new InvalidOperationException("bus timeout");
            }

            throw new UnauthorizedAccessException("permission denied");
        });
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([changing], Period, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => changing.ReadCount >= 11,
            because: "both conditions must have settled; cycle 12 is suppressed anyway " +
                     "(CSL 9 < 10), and the earliest cycle that could add a second " +
                     "'denied' warning is 13 — waiting at 11 keeps a ~2-cycle margin");
        await worker.StopAsync(CancellationToken.None);

        var timeout = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("bus timeout", StringComparison.Ordinal))
            .ToList();
        var denied = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("permission denied", StringComparison.Ordinal))
            .ToList();
        Assert.Single(timeout); // cycle 1; cycle 2 suppressed, cleared at cycle 3
        Assert.Single(denied);  // cycle 3; cycles 4-12 suppressed (re-report would be cycle 13)
        Assert.DoesNotContain("(repeated", timeout[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("(repeated", denied[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateKeys_ClearThenReturn_ResurfacesFresh()
    {
        // "second" claims the key on reads 1-3 (duplicate condition present), drops it on
        // reads 4-6 (condition clears — forgotten), claims it again from read 7 (a NEW
        // condition: plain warning, no carried count).
        var reads = 0;
        var first = new StubSensorCollector("first", CpuPower);
        var second = new StubSensorCollector("second", _ =>
        {
            var read = Interlocked.Increment(ref reads);
            IReadOnlyList<HardwareSensor> sensors = read is >= 4 and <= 6 ? [] : [CpuPower];
            return Task.FromResult(sensors);
        });
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([first, second], Period, logger);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => first.ReadCount >= 8,
            because: "cycles 7-8 must run: the returned condition's first warning plus its first suppressed repeat");
        await worker.StopAsync(CancellationToken.None);

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("Duplicate sensor keys", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, warnings.Count); // cycle 1 (first episode) + cycle 7 (second episode)
        Assert.All(warnings, w => Assert.DoesNotContain("(repeated", w.Message, StringComparison.Ordinal));
    }
}

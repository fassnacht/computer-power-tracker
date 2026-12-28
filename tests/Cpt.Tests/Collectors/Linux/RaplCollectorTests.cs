using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// RAPL collector (ticket #3) against fixture sysfs trees: package discovery (flat and nested
/// layouts, sub-domain skipping), the energy→power delta math (first-cycle baselines, counter
/// wrap, counter reset), graceful degradation, the cpu toggle and the debug-once logging policy.
/// Time is injected via <see cref="FakeTimeProvider"/> — no real delays.
/// </summary>
public class RaplCollectorTests
{
    private static (RaplCollector Collector, CapturingLogger<RaplCollector> Logger) Create(
        SysFsFixture fixture,
        FakeTimeProvider time,
        CollectorOptions? options = null)
    {
        var logger = new CapturingLogger<RaplCollector>();
        var collector = new RaplCollector(logger, options ?? new CollectorOptions(), fixture.Reader, time);
        return (collector, logger);
    }

    private static IReadOnlyList<(LogLevel Level, string Message)> DebugEntries(CapturingLogger<RaplCollector> logger) =>
        logger.Entries.Where(entry => entry.Level == LogLevel.Debug).ToList();

    [Fact]
    public async Task ReadAsync_NoPowerCapDirectory_ReturnsEmpty_AndLogsDebugOnce()
    {
        using var fixture = new SysFsFixture(); // no class/powercap at all (container/VM case)
        var time = new FakeTimeProvider();
        var (collector, logger) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync());
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(await collector.ReadAsync());
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(await collector.ReadAsync());

        // Persistent condition: at most one Debug line per process, never warning spam.
        Assert.Single(DebugEntries(logger));
    }

    [ColonNameFact]
    public async Task ReadAsync_FlatLayout_TwoPackages_PowerDeltaFromSecondCycleOn()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "0");
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "100000000"); // 100 J
        var time = new FakeTimeProvider();
        var (collector, logger) = Create(fixture, time);

        // Cycle 1: cumulative counters have no delta yet — baselines only, no sensors.
        Assert.Empty(await collector.ReadAsync());
        Assert.Single(DebugEntries(logger)); // first-cycle note, logged once

        // Cycle 2 after 10 s: pkg0 +50 J → 5 W; pkg1 +3 J → 0.3 W.
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "50000000");
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "103000000");
        var sensors = await collector.ReadAsync();

        Assert.Equal(2, sensors.Count);
        var package0 = Assert.Single(sensors, sensor => sensor.Key == "cpu-0.package_power");
        Assert.Equal(5.0, package0.Value, precision: 9);
        Assert.Equal(ComponentGroup.Cpu, package0.Component);
        Assert.Equal(SensorType.Power, package0.Type);
        Assert.Equal("W", package0.Unit);
        Assert.Equal("CPU Package Power", package0.Name);

        var package1 = Assert.Single(sensors, sensor => sensor.Key == "cpu-1.package_power");
        Assert.Equal(0.3, package1.Value, precision: 9);

        // Cycle 3: unchanged counter → 0 W (delta 0 is a valid reading).
        time.Advance(TimeSpan.FromSeconds(5));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "75000000"); // +25 J over 5 s → 5 W
        var thirdCycle = await collector.ReadAsync();
        Assert.Equal(5.0, Assert.Single(thirdCycle, sensor => sensor.Key == "cpu-0.package_power").Value, precision: 9);
        Assert.Equal(0.0, Assert.Single(thirdCycle, sensor => sensor.Key == "cpu-1.package_power").Value, precision: 9);
    }

    [ColonNameFact]
    public async Task ReadAsync_NestedLayout_SkipsSubDomains()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0/energy_uj", "0");
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0:0/energy_uj", "0"); // core domain
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0:1/energy_uj", "0"); // uncore domain
        var time = new FakeTimeProvider();
        var (collector, _) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baseline
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0/energy_uj", "20000000"); // +20 J → 2 W

        var sensors = await collector.ReadAsync();
        var sensor = Assert.Single(sensors); // sub-domains must not double-count the package
        Assert.Equal("cpu-0.package_power", sensor.Key);
        Assert.Equal(2.0, sensor.Value, precision: 9);
    }

    [ColonNameFact]
    public async Task ReadAsync_CounterWrap_UsesMaxEnergyRange()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "900000000");
        fixture.WriteFile("class/powercap/intel-rapl:0/max_energy_range_uj", "1000000000");
        var time = new FakeTimeProvider();
        var (collector, _) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baseline
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "100000000"); // wrapped past 1e9

        // Wrapped delta = max − previous + current = 200 J over 10 s → 20 W.
        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal(20.0, sensor.Value, precision: 9);
    }

    [ColonNameFact]
    public async Task ReadAsync_CounterReset_SkipsCycle_ThenRecovers()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "1000000000");
        var time = new FakeTimeProvider();
        var (collector, logger) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baseline
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "500000000"); // decrease, no wrap range

        // Unexplainable decrease = counter reset: cycle skipped, baseline replaced.
        Assert.Empty(await collector.ReadAsync());
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("counter reset", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "800000000"); // +300 J over 10 s → 30 W
        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal(30.0, sensor.Value, precision: 9);
    }

    [ColonNameFact]
    public async Task ReadAsync_GarbageEnergyValue_SkipsJustThatDomain()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "not-a-number");
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "0");
        var time = new FakeTimeProvider();
        var (collector, logger) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baselines (pkg0 fails to parse both cycles)
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "15000000"); // +15 J → 1.5 W

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal(1.5, sensor.Value, precision: 9);
        // Instance index follows discovery order, not read success: pkg1 stays cpu-1.
        Assert.Equal("cpu-1.package_power", sensor.Key);
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("missing or unreadable", StringComparison.Ordinal));
    }

    [ColonNameFact]
    public async Task ReadAsync_AmdRapLDirectory_HandledLikeIntel()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/amd_rapl:0/energy_uj", "0");
        var time = new FakeTimeProvider();
        var (collector, _) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baseline
        time.Advance(TimeSpan.FromSeconds(4));
        fixture.WriteFile("class/powercap/amd_rapl:0/energy_uj", "10000000"); // +10 J over 4 s → 2.5 W

        var sensor = Assert.Single(await collector.ReadAsync());
        Assert.Equal("cpu-0.package_power", sensor.Key);
        Assert.Equal(2.5, sensor.Value, precision: 9);
    }

    [ColonNameFact]
    public async Task ReadAsync_CpuToggleDisabled_ReturnsEmpty_Silently()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "0");
        var options = new CollectorOptions();
        options.Components["cpu"].Enabled = false;
        var time = new FakeTimeProvider();
        var (collector, logger) = Create(fixture, time, options);

        Assert.Empty(await collector.ReadAsync());
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "50000000");
        Assert.Empty(await collector.ReadAsync());

        // Disabled groups are skipped without even reading files — and without log noise.
        Assert.Empty(logger.Entries);
    }

    [ColonNameFact]
    public async Task ReadAsync_NonPositiveClockFrequency_SkipsDeltas()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "0");
        var time = new FakeTimeProvider(frequency: 0); // broken provider: ticks/second must be > 0
        var (collector, logger) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baseline
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "50000000");

        // No valid delta interval computable: the cycle is skipped with a dedicated log line.
        Assert.Empty(await collector.ReadAsync());
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("non-positive tick frequency", StringComparison.Ordinal));
    }

    [ColonNameFact]
    public async Task ReadAsync_CounterAtOrAboveMaxRange_InvalidReading_SkipsCycle()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "900"); // stale baseline above the range
        fixture.WriteFile("class/powercap/intel-rapl:0/max_energy_range_uj", "500");
        var time = new FakeTimeProvider();
        var (collector, logger) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baseline
        time.Advance(TimeSpan.FromSeconds(10));
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "600"); // decreased, but still >= max range

        // A decrease whose current value is at/above max_energy_range_uj cannot be a valid
        // wrap → the reading is invalid, the cycle skipped (rapl:out-of-range branch).
        Assert.Empty(await collector.ReadAsync());
        Assert.Contains(DebugEntries(logger), entry => entry.Message.Contains("max_energy_range_uj", StringComparison.Ordinal));
    }

    [ColonNameFact]
    public async Task ReadAsync_ClockNotAdvancing_SkipsCycle_Silently()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "0");
        var time = new FakeTimeProvider(); // never advanced
        var (collector, logger) = Create(fixture, time);

        Assert.Empty(await collector.ReadAsync()); // baseline at t0
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "50000000");
        var entriesAfterFirstCycle = DebugEntries(logger).Count;

        // Same timestamp (clock did not advance): defensive skip — no sensor, no extra log.
        Assert.Empty(await collector.ReadAsync());
        Assert.Equal(entriesAfterFirstCycle, DebugEntries(logger).Count);
    }

    [ColonNameFact]
    public async Task ReadAsync_CanceledToken_Throws()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "0");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => Create(fixture, new FakeTimeProvider()).Collector.ReadAsync(cts.Token));
    }
}

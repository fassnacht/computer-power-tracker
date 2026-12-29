using Cpt.Collectors;
using Cpt.Core.Sensors;

namespace Cpt.Tests.Collectors;

/// <summary>
/// Fake-hardware collector (ticket #2; power-only cut, ticket #45): fixed set of power
/// sensors covering the power-bearing component groups, keys following the normalization
/// scheme, sane values, reproducible jitter.
/// </summary>
public class FakeHardwareCollectorTests
{
    private static async Task<IReadOnlyList<SensorSample>> ReadAllAsync(FakeHardwareCollector collector, int reads = 1)
    {
        var all = new List<SensorSample>();
        for (var i = 0; i < reads; i++)
        {
            all.AddRange(await collector.ReadAsync());
        }

        return all;
    }

    [Fact]
    public void Name_IsFake()
    {
        Assert.Equal("fake", new FakeHardwareCollector().Name);
    }

    [Fact]
    public async Task ReadAsync_ReturnsTheFullFixedSensorSet()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        // The sensor table is fixed; pin the exact count so accidental additions/removals
        // are noticed (n2: exact assert, not a boundary range). The pre-#45 fake had 20
        // sensors; the power-only cut kept 5; ticket #118 added the system-power sensor
        // (system-0.system_power) — 6.
        Assert.Equal(6, sensors.Count);
    }

    [Fact]
    public async Task ReadAsync_CoversThePowerBearingComponentGroups()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        // Ticket #45: the fake mirrors the real product — power sensors only, in the
        // groups that can carry power (cpu, gpu, storage; #118 added system — the fake
        // simulates the whole-system power sensor so the new group flows through
        // filtering/publishing/discovery like any other). The fake emits no motherboard
        // power channels (D1's rule is covered by the filter pipeline's unit tests).
        var groups = sensors.Select(s => s.Component).Distinct().ToList();
        Assert.Equal(
            new[] { ComponentGroup.Cpu, ComponentGroup.Gpu, ComponentGroup.Storage, ComponentGroup.System },
            groups);
    }

    [Fact]
    public async Task ReadAsync_EmitsTheSystemPowerSensor_Ticket118()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        // The fake's whole-system power sensor (a simulated value — a demo constant, not
        // a physical claim; the fake set's values were never physically coherent).
        var system = Assert.Single(sensors, s => s.Component == ComponentGroup.System);
        Assert.Equal("system-0.system_power", system.Key);
        Assert.Equal("System Power", system.Name);
        Assert.Equal(SensorType.Power, system.Type);
        Assert.InRange(system.Value, 40.0, 50.0); // 45 ± 5 — the seeded jitter band
    }

    [Fact]
    public async Task ReadAsync_EmitsPowerSensorsOnly()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        Assert.All(sensors, s => Assert.Equal(SensorType.Power, s.Type));
    }

    [Fact]
    public async Task ReadAsync_KeysFollowNormalizationScheme_AreUniqueAndMatchComponent()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        Assert.Equal(sensors.Count, sensors.Select(s => s.Key).Distinct(StringComparer.Ordinal).Count());
        foreach (var sensor in sensors)
        {
            Assert.Matches("^[a-z0-9]+-[0-9]+\\.[a-z0-9_]+$", sensor.Key);
            Assert.DoesNotContain('#', sensor.Key);
            Assert.DoesNotContain('/', sensor.Key);
            Assert.StartsWith(sensor.Component.ToKey() + "-0.", sensor.Key, StringComparison.Ordinal);
            Assert.Equal(sensor.Key, SensorKeys.Build(sensor.Component, 0, sensor.Key.Split('.')[1]));
        }
    }

    [Fact]
    public async Task ReadAsync_ValuesAreSane_ForPower()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        foreach (var sensor in sensors)
        {
            Assert.False(double.IsNaN(sensor.Value));
            Assert.False(double.IsInfinity(sensor.Value));

            // Power draw cannot be negative; the fake's highest value is the GPU core
            // power (hundreds of watts), so 600 W bounds every sensor.
            Assert.True(sensor.Value >= 0.0, $"{sensor.Key} is negative: {sensor.Value}");
            Assert.True(sensor.Value <= 600.0, $"{sensor.Key}={sensor.Value} exceeds 600");
        }
    }

    [Fact]
    public async Task ReadAsync_ContainsZeroAndHighValueEdgeCases()
    {
        var sensors = await new FakeHardwareCollector().ReadAsync();

        // Edge cases: one zero value (inactive SATA port) and one high value
        // (GPU core power in the hundreds of watts). The pre-#45 negative cold-region
        // temperature edge case is gone with the power-only cut.
        Assert.Contains(sensors, s => s.Value == 0.0);
        Assert.Contains(sensors, s => s.Value >= 200.0);
    }

    [Fact]
    public async Task ReadAsync_ValuesVarySlightlyBetweenReads()
    {
        var collector = new FakeHardwareCollector();

        var first = await collector.ReadAsync();
        var second = await collector.ReadAsync();

        Assert.NotEqual(first.Select(s => s.Value), second.Select(s => s.Value));
    }

    [Fact]
    public async Task ReadAsync_SameSeed_SameValueSequence_Reproducible()
    {
        const int seed = 1234;

        var firstReads = await ReadAllAsync(new FakeHardwareCollector(seed), reads: 3);
        var secondReads = await ReadAllAsync(new FakeHardwareCollector(seed), reads: 3);

        Assert.Equal(firstReads.Select(s => (s.Key, s.Value)), secondReads.Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public async Task ReadAsync_DefaultCtor_UsesDefaultSeed()
    {
        var defaultReads = await new FakeHardwareCollector().ReadAsync();
        var seededReads = await new FakeHardwareCollector(FakeHardwareCollector.DefaultSeed).ReadAsync();

        Assert.Equal(defaultReads.Select(s => (s.Key, s.Value)), seededReads.Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public async Task ReadAsync_DifferentSeed_DifferentValues()
    {
        var a = await new FakeHardwareCollector(seed: 1).ReadAsync();
        var b = await new FakeHardwareCollector(seed: 2).ReadAsync();

        Assert.NotEqual(a.Select(s => s.Value), b.Select(s => s.Value));
    }

    [Fact]
    public async Task ReadAsync_CanceledToken_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => new FakeHardwareCollector().ReadAsync(cts.Token));
    }

    [Fact]
    public async Task ReadAsync_ReturnsIndependentSnapshots()
    {
        var collector = new FakeHardwareCollector();

        var first = await collector.ReadAsync();
        var second = await collector.ReadAsync();

        Assert.NotSame(first, second);
        Assert.Equal(first.Select(s => s.Key), second.Select(s => s.Key));
    }
}
